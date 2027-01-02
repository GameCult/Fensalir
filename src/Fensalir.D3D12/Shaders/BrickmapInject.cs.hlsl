// 3-cascade nested 32x16x32 sparse brickmap indirection clear, coarse fallback,
// and coarse-to-fine (L2 -> L1 -> L0) emitter capsule injection with automatic LOD demotion.
// Each allocated physical brick is 8^3 voxels inside a 64^3 atlas:
// voxels 1..6 are the interior and voxels 0 & 7 form a 1-voxel apron for seamless HW trilinear.

#include "VolumetricCommon.hlsl"

struct InjectRootConstants
{
    uint ParamsSrv;
    uint EmitterSrv;
    uint EmitterCount;
    uint CascadeIndex;
};

ConstantBuffer<InjectRootConstants> gRoot : register(b0);

uint PackBrickEntry(uint cascadeIdx, uint3 brickCoord)
{
    return ((cascadeIdx & 0x3u) << 24)
        | ((brickCoord.x & 0x3Fu) << 16)
        | ((brickCoord.y & 0x1Fu) << 8)
        | (brickCoord.z & 0x3Fu);
}

void UnpackBrickEntry(uint packed, out uint cascadeIdx, out uint3 brickCoord)
{
    cascadeIdx = (packed >> 24) & 0x3u;
    brickCoord = uint3(
        (packed >> 16) & 0x3Fu,
        (packed >> 8) & 0x1Fu,
        packed & 0x3Fu);
}

float ClosestPointOnSegmentT(float3 p, float3 a, float3 b)
{
    float3 ab = b - a;
    float3 ap = p - a;
    float maxComp = max(max(abs(ab.x), abs(ab.y)), abs(ab.z));
    if (!isfinite(maxComp) || maxComp <= 1e-6f)
    {
        return 0.0f;
    }
    if (maxComp > 1e18f)
    {
        ab *= 1e-18f;
        ap *= 1e-18f;
        maxComp *= 1e-18f;
        if (maxComp > 1e18f)
        {
            ab *= 1e-18f;
            ap *= 1e-18f;
        }
    }
    float lenSq = dot(ab, ab);
    if (!isfinite(lenSq) || lenSq <= 1e-12f)
    {
        return 0.0f;
    }
    float t = dot(ap, ab) / lenSq;
    return isfinite(t) ? saturate(t) : 0.0f;
}

float DistanceToAabb(float3 p, float3 boxMin, float3 boxMax)
{
    float3 clamped = clamp(p, boxMin, boxMax);
    return length(p - clamped);
}

bool CapsuleOverlapsAabb(VolumetricEmitter e, float3 boxMin, float3 boxMax, float voxelSize)
{
    if (!all(isfinite(e.PosA)) || !all(isfinite(e.PosB)) ||
        !isfinite(e.RadiusA) || !isfinite(e.RadiusB) ||
        !isfinite(e.Density) || e.Density <= 1e-5f)
    {
        return false;
    }

    float safeRadiusA = clamp(e.RadiusA, 0.0f, 1e5f);
    float safeRadiusB = clamp(e.RadiusB, 0.0f, 1e5f);
    float radiusMul = (e.TypeAndFlags == 6u) ? 1.65f : 1.5f;
    float radiusPad = (e.TypeAndFlags == 6u) ? 0.34f : 0.20f;
    float minR = (e.TypeAndFlags == 6u)
        ? ((voxelSize < 0.10f) ? 0.05f : min(voxelSize, 0.26f))
        : 0.0f;
    float3 center = (boxMin + boxMax) * 0.5f;
    float tCenter = ClosestPointOnSegmentT(center, e.PosA, e.PosB);
    float3 p0 = lerp(e.PosA, e.PosB, tCenter);
    float r0 = max(lerp(safeRadiusA, safeRadiusB, tCenter), minR);
    if (DistanceToAabb(p0, boxMin, boxMax) <= r0 * radiusMul + radiusPad)
    {
        return true;
    }

    // Refine with the closest point on the segment to the AABB-clamped point.
    float3 boxPt = clamp(p0, boxMin, boxMax);
    float tBox = ClosestPointOnSegmentT(boxPt, e.PosA, e.PosB);
    float3 p1 = lerp(e.PosA, e.PosB, tBox);
    float r1 = max(lerp(safeRadiusA, safeRadiusB, tBox), minR);
    return DistanceToAabb(p1, boxMin, boxMax) <= r1 * radiusMul + radiusPad;
}

void EvaluateSmoothEmitterAt(
    float3 worldPos,
    StructuredBuffer<VolumetricEmitter> emitters,
    uint emitterCount,
    float voxelSize,
    out float4 dOut,
    out float4 cOut)
{
    // Smooth noise-free capsule SDF accumulation (single-pass RtD displacement runs at march time).
    // Also track the nearest active emitter across all distances so outer/apron voxels inside
    // an allocated brick never snap emitterRadius to 0.45f or cause an invNoiseScale shear spike.
    float wSum = 0.0f;
    float weightedDensity = 0.0f;
    float weightedTemp = 0.0f;
    float weightedRadius = 0.0f;
    float weightedBoost = 0.0f;
    float weightedFlame = 0.0f;
    float weightedSegT = 0.0f;
    float3 weightedColor = 0.0f;
    float minDistNorm = 1.5f;

    float nearestDistNorm = 1e9f;
    float nearestDensity = 0.0f;
    float nearestTempK = 0.0f;
    float nearestRadius = 1.0f;
    float3 nearestAlbedo = float3(0.5f, 0.5f, 0.5f);
    float nearestBoost = 0.0f;
    float nearestSegT = 0.0f;
    uint nearestType = 0u;

    float minSupportR = (voxelSize < 0.10f) ? 0.05f : min(voxelSize * 0.95f, 0.26f);
    for (uint i = 0u; i < emitterCount; i++)
    {
        VolumetricEmitter e = emitters[i];
        if (!isfinite(e.Density) || e.Density <= 1e-5f ||
            !all(isfinite(e.PosA)) || !all(isfinite(e.PosB)) ||
            !isfinite(e.RadiusA) || !isfinite(e.RadiusB))
        {
            continue;
        }

        float safeRadiusA = clamp(e.RadiusA, 0.0f, 1e5f);
        float safeRadiusB = clamp(e.RadiusB, 0.0f, 1e5f);
        float safeTempK = isfinite(e.TempK) ? clamp(e.TempK, 0.0f, 65504.0f) : 0.0f;
        float safeBoost = isfinite(e.EmissiveBoost) ? clamp(e.EmissiveBoost, 0.0f, 65504.0f) : 0.0f;
        float3 safeTint = select(isfinite(e.Tint), saturate(e.Tint), float3(0.0f, 0.0f, 0.0f));

        float t = ClosestPointOnSegmentT(worldPos, e.PosA, e.PosB);
        float3 segPt = lerp(e.PosA, e.PosB, t);
        float radius = max(lerp(safeRadiusA, safeRadiusB, t), 0.05f);
        // Nyquist voxel-support floor for wood flames so distant L1/L2 capsules never vanish between voxels.
        float effRadius = (e.TypeAndFlags == 6u) ? max(radius, minSupportR) : radius;
        float dist = length(worldPos - segPt);
        float distNorm = dist / effRadius;

        float coreDensity = clamp(e.Density, 0.0f, 65504.0f);
        if (e.TypeAndFlags == 2u) // RetroPlume taper along capsule
        {
            coreDensity *= (1.0f - 0.25f * t);
        }

        // Ignore zero-density emitters before tracking nearest active emitter (Soul Cut 7c note).
        if (coreDensity <= 1e-5f)
        {
            continue;
        }

        float heightT = (e.TypeAndFlags == 6u) ? saturate((worldPos.y - e.PosA.y) / 0.92f) : t;

        if (distNorm < nearestDistNorm)
        {
            nearestDistNorm = distNorm;
            nearestDensity = coreDensity;
            nearestTempK = safeTempK;
            nearestRadius = effRadius;
            nearestAlbedo = safeTint;
            nearestBoost = safeBoost;
            nearestSegT = heightT;
            nearestType = e.TypeAndFlags;
        }

        if (distNorm >= 1.5f)
        {
            continue;
        }

        minDistNorm = min(minDistNorm, distNorm);

        float prox = saturate(1.5f - distNorm);
        float w = coreDensity * prox * prox;
        if (!isfinite(w) || w <= 1e-5f)
        {
            continue;
        }

        wSum += w;
        weightedDensity += coreDensity * w;
        weightedTemp += safeTempK * w;
        weightedRadius += effRadius * w;
        weightedBoost += safeBoost * w;
        weightedFlame += (e.TypeAndFlags == 6u ? w : 0.0f);
        weightedSegT += heightT * w;
        weightedColor += safeTint * w;
    }

    if (wSum > 1e-5f && isfinite(wSum))
    {
        float invW = 1.0f / wSum;
        float outDensity = weightedDensity * invW;
        float outTemp = weightedTemp * invW;
        float outRadius = weightedRadius * invW;
        float outBoost = weightedBoost * invW;
        float outFlame = weightedFlame * invW;
        float outSegT = weightedSegT * invW;
        float3 outColor = weightedColor * invW;

        outDensity = isfinite(outDensity) ? clamp(outDensity, 0.0f, 65504.0f) : 0.0f;
        outTemp = isfinite(outTemp) ? clamp(outTemp, 0.0f, 65504.0f) : 0.0f;
        outRadius = isfinite(outRadius) ? clamp(outRadius, 0.0f, 65504.0f) : 1.0f;
        float normBoost = isfinite(outBoost) ? saturate(outBoost / 12.0f) : 0.0f;
        bool isFlame = isfinite(outFlame) && (outFlame >= 0.5f);
        float safeDist = isfinite(minDistNorm) ? clamp(minDistNorm, 0.0f, 1.5f) : 1.5f;
        dOut = float4(outDensity, outTemp, outRadius, safeDist);
        cOut = isFlame
            ? float4(isfinite(outSegT) ? saturate(outSegT) : 0.0f, normBoost, 0.0f, 1.0f)
            : float4(select(isfinite(outColor), saturate(outColor), float3(0.0f, 0.0f, 0.0f)), normBoost * 0.45f);
    }
    else
    {
        float outDensity = isfinite(nearestDensity) ? clamp(nearestDensity, 0.0f, 65504.0f) : 0.0f;
        float outTemp = isfinite(nearestTempK) ? clamp(nearestTempK, 0.0f, 65504.0f) : 0.0f;
        float outRadius = isfinite(nearestRadius) ? clamp(nearestRadius, 0.0f, 65504.0f) : 1.0f;
        float safeDist = isfinite(nearestDistNorm) ? clamp(nearestDistNorm, 0.0f, 2.0f) : 2.0f;
        float normBoost = isfinite(nearestBoost) ? saturate(nearestBoost / 12.0f) : 0.0f;
        bool isFlame = nearestType == 6u;
        dOut = float4(outDensity, outTemp, outRadius, safeDist);
        cOut = isFlame
            ? float4(isfinite(nearestSegT) ? saturate(nearestSegT) : 0.0f, normBoost, 0.0f, 1.0f)
            : float4(select(isfinite(nearestAlbedo), saturate(nearestAlbedo), float3(0.0f, 0.0f, 0.0f)), normBoost * 0.45f);
    }
}

[numthreads(4, 4, 4)]
void ClearIndirection(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= BRICK_GRID_X || dtid.y >= BRICK_GRID_Y || dtid.z >= BRICK_GRID_Z)
    {
        return;
    }

    StructuredBuffer<VolumetricFrameParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    VolumetricFrameParams params = paramsBuf[0];

    RWTexture3D<uint> ind0 = ResourceDescriptorHeap[params.IndirectionUav0];
    RWTexture3D<uint> ind1 = ResourceDescriptorHeap[params.IndirectionUav1];
    RWTexture3D<uint> ind2 = ResourceDescriptorHeap[params.IndirectionUav2];
    ind0[dtid] = INVALID_VOL_SRV;
    ind1[dtid] = INVALID_VOL_SRV;
    ind2[dtid] = INVALID_VOL_SRV;

    RWTexture3D<float4> coarseDensity = ResourceDescriptorHeap[params.CoarseDensityUav];
    RWTexture3D<float4> coarseColor = ResourceDescriptorHeap[params.CoarseColorUav];
    coarseDensity[dtid] = float4(0.0f, 0.0f, 1.0f, 2.0f);
    coarseColor[dtid] = float4(0.5f, 0.5f, 0.5f, 0.0f);
}

// Phase 1: Sparse overlap test & brick allocation (8x4x8 = 256 threadgroups of 4x4x4 threads = 16,384 threads/cascade).
// Dispatched coarse-to-fine (L2 -> L1 -> L0) so L2 always has priority on the 512-slot atlas and writes
// the unconditional coarse fallback volume. Appends allocated entries to BrickAllocList and bumps IndirectDispatchArgs.
[numthreads(4, 4, 4)]
void AllocateBricks(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= BRICK_GRID_X || dtid.y >= BRICK_GRID_Y || dtid.z >= BRICK_GRID_Z)
    {
        return;
    }

    StructuredBuffer<VolumetricFrameParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    VolumetricFrameParams params = paramsBuf[0];

    if (gRoot.EmitterCount == 0u || params.BrickEnabled == 0u)
    {
        return;
    }

    uint cascadeIdx = min(gRoot.CascadeIndex, 2u);
    float3 cascadeOrigin;
    float brickSizeRaw;
    uint indSrv;
    uint indUav;
    GetCascadeInfo(params, cascadeIdx, cascadeOrigin, brickSizeRaw, indSrv, indUav);

    StructuredBuffer<VolumetricEmitter> emitters = ResourceDescriptorHeap[gRoot.EmitterSrv];
    float brickSize = max(brickSizeRaw, 1e-4f);
    float apronWorld = brickSize / 6.0f;
    float3 boxMin = cascadeOrigin + float3(dtid) * brickSize - apronWorld;
    float3 boxMax = boxMin + brickSize + apronWorld * 2.0f;

    bool hasOverlap = false;
    for (uint i = 0u; i < gRoot.EmitterCount; i++)
    {
        VolumetricEmitter e = emitters[i];
        if (!isfinite(e.Density) || e.Density <= 1e-5f)
        {
            continue;
        }
        if (CapsuleOverlapsAabb(e, boxMin, boxMax, apronWorld))
        {
            hasOverlap = true;
            break;
        }
    }

    if (!hasOverlap)
    {
        return;
    }

    // L2 ALWAYS writes the coarse fallback volume unconditionally so zero bricks are ever dropped.
    if (cascadeIdx == 2u)
    {
        float3 cellCenter = cascadeOrigin + (float3(dtid) + 0.5f) * brickSize;
        float4 coarseD;
        float4 coarseC;
        EvaluateSmoothEmitterAt(cellCenter, emitters, gRoot.EmitterCount, 0.0f, coarseD, coarseC);
        // Clamp coarse distance slightly so emitters overlapping a cell edge stay visible.
        if (coarseD.a > 1.25f)
        {
            coarseD.a = 0.90f;
        }
        RWTexture3D<float4> coarseDensity = ResourceDescriptorHeap[params.CoarseDensityUav];
        RWTexture3D<float4> coarseColor = ResourceDescriptorHeap[params.CoarseColorUav];
        coarseDensity[dtid] = coarseD;
        coarseColor[dtid] = coarseC;
    }

    RWByteAddressBuffer allocCounter = ResourceDescriptorHeap[params.BrickAllocUav];
    uint allocated = 0u;
    allocCounter.InterlockedAdd(0u, 1u, allocated);
    if (allocated < BRICK_MAX_COUNT)
    {
        RWTexture3D<uint> indirection = ResourceDescriptorHeap[indUav];
        indirection[dtid] = allocated;

        RWStructuredBuffer<uint2> allocList = ResourceDescriptorHeap[params.BrickAllocListUav];
        allocList[allocated] = uint2(PackBrickEntry(cascadeIdx, dtid), allocated);

        RWByteAddressBuffer indirectArgs = ResourceDescriptorHeap[params.BrickIndirectArgsUav];
        uint prevGroups = 0u;
        indirectArgs.InterlockedAdd(0u, 1u, prevGroups);
    }
    else if (cascadeIdx == 2u)
    {
        // Demote L2 overflow brick to Coarse fallback (NOT dropped).
        RWTexture3D<uint> indirection = ResourceDescriptorHeap[indUav];
        indirection[dtid] = BRICK_COARSE_LOD_SENTINEL;
    }
    // For L1/L0 overflow, indirection remains INVALID_VOL_SRV so raymarch falls through to L2/Coarse.
}

// Phase 2: Indirect dispatch of ONLY allocated bricks (N <= 512 threadgroups of 8x8x8 threads).
[numthreads(8, 8, 8)]
void FillAllocatedBricks(
    uint3 groupId : SV_GroupID,
    uint3 gtId : SV_GroupThreadID)
{
    StructuredBuffer<VolumetricFrameParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    VolumetricFrameParams params = paramsBuf[0];

    if (gRoot.EmitterCount == 0u || params.BrickEnabled == 0u)
    {
        return;
    }

    RWStructuredBuffer<uint2> allocList = ResourceDescriptorHeap[params.BrickAllocListUav];
    uint2 entry = allocList[groupId.x];
    uint cascadeIdx;
    uint3 brickCoord;
    UnpackBrickEntry(entry.x, cascadeIdx, brickCoord);
    uint brickIdx = entry.y;
    if (brickIdx >= BRICK_MAX_COUNT)
    {
        return;
    }

    float3 cascadeOrigin;
    float brickSizeRaw;
    uint indSrv;
    uint indUav;
    GetCascadeInfo(params, cascadeIdx, cascadeOrigin, brickSizeRaw, indSrv, indUav);
    float brickSize = max(brickSizeRaw, 1e-4f);

    StructuredBuffer<VolumetricEmitter> emitters = ResourceDescriptorHeap[gRoot.EmitterSrv];

    // Exact 1-voxel apron mapping: v=0 -> -1/12, v=1 -> +1/12, v=6 -> 11/12, v=7 -> 13/12.
    float3 brickLocal = (float3(gtId) - 0.5f) / 6.0f;
    float3 worldPos = cascadeOrigin + (float3(brickCoord) + brickLocal) * brickSize;

    float4 dOut;
    float4 cOut;
    float voxelSize = brickSize / 6.0f;
    EvaluateSmoothEmitterAt(worldPos, emitters, gRoot.EmitterCount, voxelSize, dOut, cOut);

    uint3 atlasOrigin = uint3(
        (brickIdx & 7u) * 8u,
        ((brickIdx >> 3) & 7u) * 8u,
        ((brickIdx >> 6) & 7u) * 8u);
    uint3 dst = atlasOrigin + gtId;

    RWTexture3D<float4> densityAtlas = ResourceDescriptorHeap[params.BrickDensityUav];
    RWTexture3D<float4> colorAtlas = ResourceDescriptorHeap[params.BrickColorUav];

    densityAtlas[dst] = dOut;
    colorAtlas[dst] = cOut;
}
