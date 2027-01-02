// SM 6.6 Two-Phase Reverse-Z Hi-Z Cluster Culling & DAG Cut Selection
// Mode 0: Reset Phase1, Phase2, and Candidate counters
// Mode 1: Phase 1 DAG cut + page residency + Reverse-Z frustum + prevHiZ occlusion
// Mode 2: Build Phase 2 DispatchIndirect args from CandidateCounter
// Mode 3: Phase 2 re-test CandidateList against currHiZ

struct ClusterCullRootConstants
{
    uint Mode;
    uint FrameCameraSrv;
    uint CullParamsSrv;
    uint InstanceSrv;
    uint ClusterDescSrv;
    uint PageResidentSrv;
    uint GroupResidentBitsetSrv;
    uint HiZSrv;
    uint Phase1VisibleUav;
    uint Phase1CounterUav;
    uint Phase2VisibleUav;
    uint Phase2CounterUav;
    uint CandidateListUav;
    uint CandidateCounterUav;
    uint Phase2DispatchArgsUav;
    uint FeedbackUav;
    uint FeedbackGroupWordOffset;
    uint FeedbackGroupWordCount;
};

ConstantBuffer<ClusterCullRootConstants> gRoot : register(b0);

struct PbrFrameCameraGpu
{
    row_major float4x4 ViewProjJittered;
    row_major float4x4 ViewProjUnjittered;
    row_major float4x4 PrevViewProjUnjittered;
    row_major float4x4 InvViewProjUnjittered;
    float3 CameraPos;
    float Pad0;
    float2 JitterNdc;
    float2 PrevJitterNdc;
};

struct ClusterCullFrameParamsGpu
{
    float3 PrevCameraPos;
    float NearPlaneM;
    float PxPerMeterAtUnitDist;
    float MaxScreenErrorPx;
    uint HiZWidth;
    uint HiZHeight;
    uint HiZMipCount;
    uint HasPrevHiZ;
    uint InstanceCount;
    uint MaxVisibleClusters;
    uint MaxCandidates;
    uint TotalPageCount;
    uint TotalGroupCount;
    uint MaxClusterTris;
};

struct GpuClodCluster
{
    float3 SphereCenter;
    float SphereRadius;
    float3 ParentCenter;
    float ParentRadius;
    float Error;
    float ParentError;
    uint IsRoot;
    uint PageId;
    uint PageDataOffsetBytes;
    uint ParentGroupIdx;
    uint OwnGroupIdx;
    uint PackedCounts;
};

struct ClusterInstanceGpu
{
    row_major float4x4 Model;
    row_major float4x4 PrevModel;
    row_major float4x4 NormalMatrix;
    float3 BoundsMin;
    uint MaterialSrv;
    float3 BoundsMax;
    uint AssetFlags;
    uint ClusterOffset;
    uint ClusterCount;
    uint PageOffset;
    uint GroupWordOffset;
    uint GroupCount;
    uint TileBoundsOffset;
    uint MaterialBaseIndex;
    uint VerseMask;
};

struct VisibleClusterRecord
{
    uint InstanceIndex;
    uint GlobalClusterIndex;
    uint PoolSlot;
    uint PageDataOffsetBytes;
    uint VertexCount;
    uint TriangleCount;
    uint MaterialOrTileId;
    uint AssetFlags;
};

struct CandidateClusterRef
{
    uint InstanceIndex;
    uint ClusterIndex;
};

float4 NormalizePlane(float4 p)
{
    float len = length(p.xyz);
    return (len > 1e-8f) ? (p / len) : float4(0.0f, 0.0f, 0.0f, 1.0f);
}

bool SphereInFrustumReverseZ(float4x4 vp, float3 center, float radius)
{
    float4 col0 = float4(vp._11, vp._21, vp._31, vp._41);
    float4 col1 = float4(vp._12, vp._22, vp._32, vp._42);
    float4 col2 = float4(vp._13, vp._23, vp._33, vp._43);
    float4 col3 = float4(vp._14, vp._24, vp._34, vp._44);

    float4 planes[6];
    planes[0] = NormalizePlane(col3 + col0); // Left
    planes[1] = NormalizePlane(col3 - col0); // Right
    planes[2] = NormalizePlane(col3 + col1); // Bottom
    planes[3] = NormalizePlane(col3 - col1); // Top
    planes[4] = NormalizePlane(col2);        // Far (z >= 0)
    planes[5] = NormalizePlane(col3 - col2); // Near (z <= w)

    [unroll]
    for (uint i = 0u; i < 6u; i++)
    {
        float dist = dot(planes[i].xyz, center) + planes[i].w;
        if (dist < -radius)
        {
            return false;
        }
    }
    return true;
}

float ProjectErrorPx(float3 center, float radius, float err, float3 camPos, float pxPerM, float nearM)
{
    if (!isfinite(pxPerM) || pxPerM <= 0.0f)
    {
        return 0.0f;
    }
    if (err <= 0.0f)
    {
        return 0.0f;
    }
    if (err >= 1e30f)
    {
        return 1e30f;
    }
    float dist = distance(camPos, center) - radius;
    float denom = max(dist, nearM);
    return (err / denom) * pxPerM;
}

bool IsGroupResident(StructuredBuffer<uint> groupBitset, ClusterInstanceGpu inst, uint localGroupIdx)
{
    if (localGroupIdx == 0xffffffffu || localGroupIdx >= inst.GroupCount)
    {
        return false;
    }
    uint wordIdx = inst.GroupWordOffset + (localGroupIdx >> 5u);
    uint word = groupBitset[wordIdx];
    return ((word >> (localGroupIdx & 31u)) & 1u) != 0u;
}

float GetMaxRowScale(float4x4 m)
{
    float s0 = length(m[0].xyz);
    float s1 = length(m[1].xyz);
    float s2 = length(m[2].xyz);
    return max(s0, max(s1, s2));
}

bool IsHiZOccluded(
    uint hiZSrv,
    float4x4 vp,
    float3 camPos,
    float nearPlaneM,
    uint hiZWidth,
    uint hiZHeight,
    uint hiZMipCount,
    float3 sphereCenter,
    float sphereRadius)
{
    if (hiZSrv == 0xffffffffu || hiZWidth == 0u || hiZHeight == 0u || hiZMipCount == 0u)
    {
        return false;
    }

    if (distance(camPos, sphereCenter) <= sphereRadius + nearPlaneM * 2.0f)
    {
        return false;
    }

    float3 boxMin = sphereCenter - float3(sphereRadius, sphereRadius, sphereRadius);
    float3 boxMax = sphereCenter + float3(sphereRadius, sphereRadius, sphereRadius);

    float2 minUv = float2(1.0f, 1.0f);
    float2 maxUv = float2(0.0f, 0.0f);
    float maxZ = 0.0f;

    [unroll]
    for (uint cornerIdx = 0u; cornerIdx < 8u; cornerIdx++)
    {
        float3 corner = float3(
            ((cornerIdx & 1u) != 0u) ? boxMax.x : boxMin.x,
            ((cornerIdx & 2u) != 0u) ? boxMax.y : boxMin.y,
            ((cornerIdx & 4u) != 0u) ? boxMax.z : boxMin.z);

        float4 clipPos = mul(float4(corner, 1.0f), vp);
        if (any(isnan(clipPos)) || any(isinf(clipPos)) || clipPos.w <= 1e-4f)
        {
            return false;
        }

        float3 ndc = clipPos.xyz / clipPos.w;
        float2 uv = float2(ndc.x * 0.5f + 0.5f, 0.5f - ndc.y * 0.5f);
        minUv = min(minUv, uv);
        maxUv = max(maxUv, uv);
        maxZ = max(maxZ, ndc.z);
    }

    if (isnan(maxZ) || isinf(maxZ))
    {
        return false;
    }

    if (maxUv.x < 0.0f || minUv.x > 1.0f || maxUv.y < 0.0f || minUv.y > 1.0f || maxZ <= 0.0f)
    {
        return false;
    }

    float2 hiZSize = float2(float(hiZWidth), float(hiZHeight));
    float2 margin = 0.5f / hiZSize;
    minUv = saturate(minUv - margin);
    maxUv = saturate(maxUv + margin);

    float2 rectPx = max(float2(0.0f, 0.0f), (maxUv - minUv) * hiZSize);
    float maxDim = max(rectPx.x, rectPx.y);
    uint mip = 0u;
    if (maxDim > 1.0f)
    {
        mip = min(hiZMipCount - 1u, (uint)ceil(log2(maxDim)));
    }

    uint mipW = max(1u, hiZWidth >> mip);
    uint mipH = max(1u, hiZHeight >> mip);
    int2 maxCoord = int2(int(mipW) - 1, int(mipH) - 1);
    int2 p0 = clamp(int2(floor(minUv * float2(float(mipW), float(mipH)))), int2(0, 0), maxCoord);
    int2 p1 = clamp(int2(floor(maxUv * float2(float(mipW), float(mipH)))), int2(0, 0), maxCoord);

    Texture2D<float> hiZ = ResourceDescriptorHeap[hiZSrv];
    float d00 = hiZ.Load(int3(p0.x, p0.y, int(mip)));
    float d10 = hiZ.Load(int3(p1.x, p0.y, int(mip)));
    float d01 = hiZ.Load(int3(p0.x, p1.y, int(mip)));
    float d11 = hiZ.Load(int3(p1.x, p1.y, int(mip)));
    float minDepth = min(min(d00, d10), min(d01, d11));

    return maxZ < minDepth;
}

VisibleClusterRecord MakeVisibleRecord(
    uint instIdx,
    uint globalClusterIdx,
    uint poolSlot,
    ClusterInstanceGpu inst,
    GpuClodCluster c)
{
    VisibleClusterRecord rec = (VisibleClusterRecord)0;
    rec.InstanceIndex = instIdx;
    rec.GlobalClusterIndex = globalClusterIdx;
    rec.PoolSlot = poolSlot;
    rec.PageDataOffsetBytes = c.PageDataOffsetBytes;
    rec.VertexCount = c.PackedCounts & 0xffu;
    rec.TriangleCount = (c.PackedCounts >> 8u) & 0xffu;
    rec.MaterialOrTileId = (c.PackedCounts >> 24u) & 0xffu;
    rec.AssetFlags = inst.AssetFlags;
    return rec;
}

[numthreads(64, 1, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    if (gRoot.Mode == 0u)
    {
        if (dispatchThreadId.x == 0u)
        {
            RWStructuredBuffer<uint> phase1Counter = ResourceDescriptorHeap[gRoot.Phase1CounterUav];
            RWStructuredBuffer<uint> phase2Counter = ResourceDescriptorHeap[gRoot.Phase2CounterUav];
            RWStructuredBuffer<uint> candCounter = ResourceDescriptorHeap[gRoot.CandidateCounterUav];
            phase1Counter[0] = 0u;
            phase2Counter[0] = 0u;
            candCounter[0] = 0u;
        }
        if (gRoot.FeedbackUav != 0xffffffffu)
        {
            uint totalWords = gRoot.FeedbackGroupWordOffset + gRoot.FeedbackGroupWordCount;
            RWStructuredBuffer<uint> fb = ResourceDescriptorHeap[gRoot.FeedbackUav];
            for (uint w = dispatchThreadId.x; w < totalWords; w += 64u * 1024u)
            {
                fb[w] = 0u;
            }
        }
        return;
    }

    StructuredBuffer<ClusterCullFrameParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.CullParamsSrv];
    ClusterCullFrameParamsGpu p = paramsBuf[0];

    if (gRoot.Mode == 2u)
    {
        if (dispatchThreadId.x == 0u)
        {
            RWStructuredBuffer<uint> candCounter = ResourceDescriptorHeap[gRoot.CandidateCounterUav];
            RWStructuredBuffer<uint> args = ResourceDescriptorHeap[gRoot.Phase2DispatchArgsUav];
            uint count = min(candCounter[0], p.MaxCandidates);
            args[0] = (count + 63u) / 64u;
            args[1] = 1u;
            args[2] = 1u;
        }
        return;
    }

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];
    StructuredBuffer<ClusterInstanceGpu> instances = ResourceDescriptorHeap[gRoot.InstanceSrv];
    StructuredBuffer<GpuClodCluster> clusters = ResourceDescriptorHeap[gRoot.ClusterDescSrv];
    StructuredBuffer<uint> pageResident = ResourceDescriptorHeap[gRoot.PageResidentSrv];

    if (gRoot.Mode == 1u)
    {
        uint instIdx = dispatchThreadId.y;
        uint localClusterIdx = dispatchThreadId.x;
        if (instIdx >= p.InstanceCount)
        {
            return;
        }

        ClusterInstanceGpu inst = instances[instIdx];
        if (localClusterIdx >= inst.ClusterCount)
        {
            return;
        }

        uint globalClusterIdx = inst.ClusterOffset + localClusterIdx;
        GpuClodCluster c = clusters[globalClusterIdx];

        uint globalPageId = inst.PageOffset + c.PageId;
        if (globalPageId >= p.TotalPageCount)
        {
            return;
        }
        uint poolSlot = pageResident[globalPageId];
        if (poolSlot == 0xffffffffu)
        {
            return;
        }

        StructuredBuffer<uint> groupBitset = ResourceDescriptorHeap[gRoot.GroupResidentBitsetSrv];
        if (c.IsRoot == 0u)
        {
            if (!IsGroupResident(groupBitset, inst, c.ParentGroupIdx))
            {
                return;
            }
        }

        float maxScale = GetMaxRowScale(inst.Model);
        float3 worldCenter = mul(float4(c.SphereCenter, 1.0f), inst.Model).xyz;
        float worldRadius = c.SphereRadius * maxScale;
        float worldError = c.Error * maxScale;

        if (c.IsRoot == 0u)
        {
            float3 parentWorldCenter = mul(float4(c.ParentCenter, 1.0f), inst.Model).xyz;
            float parentWorldRadius = c.ParentRadius * maxScale;
            float parentWorldError = c.ParentError * maxScale;
            float parentErrPx = ProjectErrorPx(
                parentWorldCenter,
                parentWorldRadius,
                parentWorldError,
                cam.CameraPos,
                p.PxPerMeterAtUnitDist,
                p.NearPlaneM);
            if (parentErrPx <= p.MaxScreenErrorPx)
            {
                return;
            }
        }

        float selfErrPx = ProjectErrorPx(
            worldCenter,
            worldRadius,
            worldError,
            cam.CameraPos,
            p.PxPerMeterAtUnitDist,
            p.NearPlaneM);
        bool canRefineSelf = (c.OwnGroupIdx != 0xffffffffu) && IsGroupResident(groupBitset, inst, c.OwnGroupIdx);
        if (selfErrPx > p.MaxScreenErrorPx && canRefineSelf)
        {
            return;
        }

        if (!SphereInFrustumReverseZ(cam.ViewProjUnjittered, worldCenter, worldRadius))
        {
            return;
        }

        if (gRoot.FeedbackUav != 0xffffffffu)
        {
            RWStructuredBuffer<uint> fb = ResourceDescriptorHeap[gRoot.FeedbackUav];
            uint pWord = globalPageId >> 5u;
            if (pWord < gRoot.FeedbackGroupWordOffset)
            {
                InterlockedOr(fb[pWord], 1u << (globalPageId & 31u));
            }
            if (selfErrPx > p.MaxScreenErrorPx && c.OwnGroupIdx != 0xffffffffu && !canRefineSelf && c.OwnGroupIdx < inst.GroupCount)
            {
                uint gWord = inst.GroupWordOffset + (c.OwnGroupIdx >> 5u);
                if (gWord < gRoot.FeedbackGroupWordCount)
                {
                    InterlockedOr(fb[gRoot.FeedbackGroupWordOffset + gWord], 1u << (c.OwnGroupIdx & 31u));
                }
            }
        }

        bool occluded = false;
        if (p.HasPrevHiZ != 0u)
        {
            float prevScale = GetMaxRowScale(inst.PrevModel);
            float3 prevWorldCenter = mul(float4(c.SphereCenter, 1.0f), inst.PrevModel).xyz;
            float prevWorldRadius = c.SphereRadius * prevScale;
            occluded = IsHiZOccluded(
                gRoot.HiZSrv,
                cam.PrevViewProjUnjittered,
                p.PrevCameraPos,
                p.NearPlaneM,
                p.HiZWidth,
                p.HiZHeight,
                p.HiZMipCount,
                prevWorldCenter,
                prevWorldRadius);
        }

        if (occluded)
        {
            RWStructuredBuffer<uint> candCounter = ResourceDescriptorHeap[gRoot.CandidateCounterUav];
            uint cSlot = 0u;
            InterlockedAdd(candCounter[0], 1u, cSlot);
            if (cSlot < p.MaxCandidates)
            {
                RWStructuredBuffer<CandidateClusterRef> candList = ResourceDescriptorHeap[gRoot.CandidateListUav];
                CandidateClusterRef cand;
                cand.InstanceIndex = instIdx;
                cand.ClusterIndex = globalClusterIdx;
                candList[cSlot] = cand;
            }
            return;
        }

        RWStructuredBuffer<uint> phase1Counter = ResourceDescriptorHeap[gRoot.Phase1CounterUav];
        uint vSlot = 0u;
        InterlockedAdd(phase1Counter[0], 1u, vSlot);
        if (vSlot < p.MaxVisibleClusters)
        {
            RWStructuredBuffer<VisibleClusterRecord> phase1Visible = ResourceDescriptorHeap[gRoot.Phase1VisibleUav];
            phase1Visible[vSlot] = MakeVisibleRecord(instIdx, globalClusterIdx, poolSlot, inst, c);
        }
        return;
    }

    if (gRoot.Mode == 3u)
    {
        RWStructuredBuffer<uint> candCounter = ResourceDescriptorHeap[gRoot.CandidateCounterUav];
        uint totalCands = min(candCounter[0], p.MaxCandidates);
        uint idx = dispatchThreadId.x;
        if (idx >= totalCands)
        {
            return;
        }

        RWStructuredBuffer<CandidateClusterRef> candList = ResourceDescriptorHeap[gRoot.CandidateListUav];
        CandidateClusterRef cand = candList[idx];
        if (cand.InstanceIndex >= p.InstanceCount)
        {
            return;
        }

        ClusterInstanceGpu inst = instances[cand.InstanceIndex];
        GpuClodCluster c = clusters[cand.ClusterIndex];
        uint globalPageId = inst.PageOffset + c.PageId;
        if (globalPageId >= p.TotalPageCount)
        {
            return;
        }
        uint poolSlot = pageResident[globalPageId];
        if (poolSlot == 0xffffffffu)
        {
            return;
        }

        float maxScale = GetMaxRowScale(inst.Model);
        float3 worldCenter = mul(float4(c.SphereCenter, 1.0f), inst.Model).xyz;
        float worldRadius = c.SphereRadius * maxScale;

        bool occluded = IsHiZOccluded(
            gRoot.HiZSrv,
            cam.ViewProjUnjittered,
            cam.CameraPos,
            p.NearPlaneM,
            p.HiZWidth,
            p.HiZHeight,
            p.HiZMipCount,
            worldCenter,
            worldRadius);

        if (!occluded)
        {
            RWStructuredBuffer<uint> phase2Counter = ResourceDescriptorHeap[gRoot.Phase2CounterUav];
            uint vSlot = 0u;
            InterlockedAdd(phase2Counter[0], 1u, vSlot);
            if (vSlot < p.MaxVisibleClusters)
            {
                RWStructuredBuffer<VisibleClusterRecord> phase2Visible = ResourceDescriptorHeap[gRoot.Phase2VisibleUav];
                phase2Visible[vSlot] = MakeVisibleRecord(cand.InstanceIndex, cand.ClusterIndex, poolSlot, inst, c);
            }
        }
    }
}
