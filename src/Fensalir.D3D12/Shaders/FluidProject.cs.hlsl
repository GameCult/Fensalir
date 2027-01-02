#include "FluidCommon.hlsl"

struct ProjectRoot
{
    uint ParamsSrv;
    uint BrickMetaSrv;
    uint ActiveListSrv;
    uint PressureSrv;
    uint VelInSrv;
    uint ScalarSrv;
    uint DivSolidSrv;
    uint VelOutUav;
    uint ActivityUav;
    uint VplUav;
    uint VplCountUav;
    uint MaxVpls;
};

ConstantBuffer<ProjectRoot> gRoot : register(b0);

groupshared uint sMaxDensHalf;
groupshared uint sMaxTempHalf;
groupshared uint sBorderMask;

groupshared uint sVplWeightSum;
groupshared uint sVplWeightedX;
groupshared uint sVplWeightedY;
groupshared uint sVplWeightedZ;
groupshared uint sVplMaxTempHalf;

float FetchNeighborPressure(
    FluidBrickMeta meta,
    StructuredBuffer<FluidBrickMeta> metas,
    Texture3D<float> pressureTex,
    int3 atlasOrigin,
    int3 local,
    int3 stepDir,
    uint faceDir,
    bool neighborIsSolid,
    float pC)
{
    if (neighborIsSolid)
    {
        return pC;
    }

    int3 nLocal = local + stepDir;
    if (all(nLocal >= 0) && all(nLocal < 16))
    {
        return pressureTex.Load(int4(atlasOrigin + int3(1, 1, 1) + nLocal, 0));
    }

    uint nSlot = GetBrickNeighborSlot(meta, faceDir);
    if (nSlot == FLUID_EMPTY_SLOT)
    {
        return 0.0f;
    }

    FluidBrickMeta nMeta = metas[nSlot];
    int3 wrapped = nLocal;
    if (wrapped.x < 0) wrapped.x = 15; else if (wrapped.x >= 16) wrapped.x = 0;
    if (wrapped.y < 0) wrapped.y = 15; else if (wrapped.y >= 16) wrapped.y = 0;
    if (wrapped.z < 0) wrapped.z = 15; else if (wrapped.z >= 16) wrapped.z = 0;
    return pressureTex.Load(int4(int3(nMeta.AtlasOriginAndFlags.xyz) + int3(1, 1, 1) + wrapped, 0));
}

// Dispatched as (2, 2, activeBrickCount * 2) for 16x16x16 interior voxels.
[numthreads(8, 8, 8)]
void main(uint3 gid : SV_GroupID, uint3 gtid : SV_GroupThreadID, uint tid : SV_GroupIndex)
{
    StructuredBuffer<FluidParams> pBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    FluidParams p = pBuf[0];

    uint brickIdx = gid.z >> 1u;
    if (brickIdx >= p.Counts0.x)
    {
        return;
    }

    if (tid == 0u)
    {
        sMaxDensHalf = 0u;
        sMaxTempHalf = 0u;
        sBorderMask = 0u;
        sVplWeightSum = 0u;
        sVplWeightedX = 0u;
        sVplWeightedY = 0u;
        sVplWeightedZ = 0u;
        sVplMaxTempHalf = 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    StructuredBuffer<uint> activeList = ResourceDescriptorHeap[gRoot.ActiveListSrv];
    StructuredBuffer<FluidBrickMeta> metas = ResourceDescriptorHeap[gRoot.BrickMetaSrv];
    Texture3D<float> pressureTex = ResourceDescriptorHeap[gRoot.PressureSrv];
    Texture3D<float4> velIn = ResourceDescriptorHeap[gRoot.VelInSrv];
    Texture3D<float4> scalarTex = ResourceDescriptorHeap[gRoot.ScalarSrv];
    Texture3D<float2> divSolidTex = ResourceDescriptorHeap[gRoot.DivSolidSrv];
    RWTexture3D<float4> velOut = ResourceDescriptorHeap[gRoot.VelOutUav];
    RWStructuredBuffer<FluidActivity> activityBuf = ResourceDescriptorHeap[gRoot.ActivityUav];

    uint slot = activeList[brickIdx];
    FluidBrickMeta meta = metas[slot];
    float dx = meta.WorldOriginAndVoxelSize.w;
    float invDx = 1.0f / dx;
    int3 atlasOrigin = int3(meta.AtlasOriginAndFlags.xyz);

    int3 local = int3(
        int(gid.x * 8u + gtid.x),
        int(gid.y * 8u + gtid.y),
        int(((gid.z & 1u) << 3u) + gtid.z));
    int3 texel = atlasOrigin + int3(1, 1, 1) + local;

    float4 vIn = velIn.Load(int4(texel, 0));
    float2 ds = divSolidTex.Load(int4(texel, 0));
    uint mask7 = uint(ds.y + 0.5f);
    bool isSolid = (mask7 & 64u) != 0u;

    if (isSolid)
    {
        float3 solidVel = all(isfinite(vIn.xyz)) ? vIn.xyz : float3(0.0f, 0.0f, 0.0f);
        velOut[texel] = float4(solidVel, 1.0f);
    }
    else
    {
        float pC = pressureTex.Load(int4(texel, 0));
        float pNX = FetchNeighborPressure(meta, metas, pressureTex, atlasOrigin, local, int3(-1, 0, 0), 0u, (mask7 & 1u) != 0u, pC);
        float pPX = FetchNeighborPressure(meta, metas, pressureTex, atlasOrigin, local, int3(1, 0, 0), 1u, (mask7 & 2u) != 0u, pC);
        float pNY = FetchNeighborPressure(meta, metas, pressureTex, atlasOrigin, local, int3(0, -1, 0), 2u, (mask7 & 4u) != 0u, pC);
        float pPY = FetchNeighborPressure(meta, metas, pressureTex, atlasOrigin, local, int3(0, 1, 0), 3u, (mask7 & 8u) != 0u, pC);
        float pNZ = FetchNeighborPressure(meta, metas, pressureTex, atlasOrigin, local, int3(0, 0, -1), 4u, (mask7 & 16u) != 0u, pC);
        float pPZ = FetchNeighborPressure(meta, metas, pressureTex, atlasOrigin, local, int3(0, 0, 1), 5u, (mask7 & 32u) != 0u, pC);

        float3 gradP = 0.5f * invDx * float3(pPX - pNX, pPY - pNY, pPZ - pNZ);
        float3 vProj = vIn.xyz - gradP;

        if (any(isnan(vProj)) || any(isinf(vProj)))
        {
            vProj = float3(0.0f, 0.0f, 0.0f);
        }

        float vLen = length(vProj);
        if (vLen > 120.0f)
        {
            vProj *= 120.0f / vLen;
        }
        velOut[texel] = float4(vProj, 0.0f);

        // Workgroup activity reduction + fused hot-sub-brick VPL centroid accumulation
        float4 sc = scalarTex.Load(int4(texel, 0));
        float dens = max(0.0f, sc.r + sc.g);
        float temp = max(0.0f, sc.b);
        float fuel = max(0.0f, sc.a);

        bool activeVoxel = (dens > 0.015f) || (temp > 0.05f) || (fuel > 0.02f);
        if (activeVoxel)
        {
            uint dHalf = f32tof16(clamp(dens, 0.0f, 65000.0f)) & 0xFFFFu;
            uint tHalf = f32tof16(clamp(temp, 0.0f, 65000.0f)) & 0xFFFFu;
            if (dHalf > 0u) InterlockedMax(sMaxDensHalf, dHalf);
            if (tHalf > 0u) InterlockedMax(sMaxTempHalf, tHalf);

            uint bMask = (1u << 6u); // bit 6 = nonEmpty
            if (local.x < 3) bMask |= (1u << 0u);
            if (local.x >= 13) bMask |= (1u << 1u);
            if (local.y < 3) bMask |= (1u << 2u);
            if (local.y >= 13) bMask |= (1u << 3u);
            if (local.z < 3) bMask |= (1u << 4u);
            if (local.z >= 13) bMask |= (1u << 5u);
            InterlockedOr(sBorderMask, bMask);

            float vplThresh = max(p.VplTempThreshold, 0.05f);
            if (temp >= vplThresh && gRoot.MaxVpls > 0u)
            {
                float hot = temp - vplThresh;
                uint wQ = uint(clamp(round(hot * 256.0f), 1.0f, 65535.0f));
                InterlockedAdd(sVplWeightSum, wQ);
                InterlockedAdd(sVplWeightedX, wQ * gtid.x);
                InterlockedAdd(sVplWeightedY, wQ * gtid.y);
                InterlockedAdd(sVplWeightedZ, wQ * gtid.z);
                if (tHalf > 0u) InterlockedMax(sVplMaxTempHalf, tHalf);
            }
        }
    }

    GroupMemoryBarrierWithGroupSync();

    if (tid == 0u)
    {
        if (sBorderMask != 0u)
        {
            InterlockedOr(activityBuf[slot].BorderExpandMaskAndFlags, sBorderMask);
        }
        if (sMaxDensHalf != 0u || sMaxTempHalf != 0u)
        {
            uint cur = activityBuf[slot].PackedMaxDensityTemp;
            for (int tries = 0; tries < 16; tries++)
            {
                uint nextVal = max(cur & 0xFFFFu, sMaxDensHalf) | (max(cur >> 16u, sMaxTempHalf) << 16u);
                if (nextVal == cur)
                {
                    break;
                }
                uint prev = 0u;
                InterlockedCompareExchange(activityBuf[slot].PackedMaxDensityTemp, cur, nextVal, prev);
                if (prev == cur)
                {
                    break;
                }
                cur = prev;
            }
        }

        if (sVplWeightSum > 0u
            && gRoot.VplUav != FLUID_INVALID_BINDLESS
            && gRoot.VplCountUav != FLUID_INVALID_BINDLESS
            && gRoot.MaxVpls > 0u)
        {
            RWByteAddressBuffer vplCntBuf = ResourceDescriptorHeap[gRoot.VplCountUav];
            uint curCnt = vplCntBuf.Load(0u);
            bool claimed = false;
            uint vplIdx = 0u;

            for (uint attempt = 0u; attempt < 32u; attempt++)
            {
                if (curCnt >= gRoot.MaxVpls)
                {
                    break;
                }
                uint prevCnt = 0u;
                vplCntBuf.InterlockedCompareExchange(0u, curCnt, curCnt + 1u, prevCnt);
                if (prevCnt == curCnt)
                {
                    vplIdx = curCnt;
                    claimed = true;
                    break;
                }
                curCnt = prevCnt;
            }

            if (claimed)
            {
                float invW = 1.0f / float(sVplWeightSum);
                float3 subLocalPos = float3(float(sVplWeightedX), float(sVplWeightedY), float(sVplWeightedZ)) * invW;
                float3 subOrigin = float3(float(gid.x * 8u), float(gid.y * 8u), float((gid.z & 1u) * 8u));
                float3 worldPos = meta.WorldOriginAndVoxelSize.xyz + (subOrigin + subLocalPos + 0.5f) * dx;

                float peakTemp = f16tof32(sVplMaxTempHalf);
                float3 bb = BlackbodyRamp(peakTemp);
                float bbMax = max(bb.x, max(bb.y, max(bb.z, 1e-4f)));
                float3 bbColor = bb / bbMax;

                float sumHot = float(sVplWeightSum) / 256.0f;
                float energyScale = clamp(sumHot * 0.06f, 0.15f, 16.0f) * max(dx, 0.25f);
                float intensity = bbMax * energyScale * max(p.VplIntensityScale, 0.0f);
                float range = clamp(4.0f * dx + sqrt(max(intensity, 0.01f)) * 2.5f, 4.0f, 64.0f);
                float radius = max(0.25f, 2.0f * dx);

                RWStructuredBuffer<RestirLightGpu> vplBuf = ResourceDescriptorHeap[gRoot.VplUav];
                RestirLightGpu light;
                light.Position = worldPos;
                light.Range = range;
                light.Color = bbColor;
                light.Intensity = intensity;
                light.Direction = float3(0.0f, 1.0f, 0.0f);
                light.Radius = radius;
                vplBuf[vplIdx] = light;
            }
        }
    }
}
