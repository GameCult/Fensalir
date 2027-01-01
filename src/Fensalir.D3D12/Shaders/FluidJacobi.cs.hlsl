#include "FluidCommon.hlsl"

struct JacobiRoot
{
    uint ParamsSrv;
    uint BrickMetaSrv;
    uint ActiveListSrv;
    uint PressureInSrv;
    uint DivSolidSrv;
    uint PressureOutUav;
    uint IterIndex;
    uint WarmStartFlag;
};

ConstantBuffer<JacobiRoot> gRoot : register(b0);

groupshared float sP[10][10][10];

float LoadPressureWithFaceNeighbor(
    FluidBrickMeta meta,
    StructuredBuffer<FluidBrickMeta> metas,
    Texture3D<float> pressureIn,
    int3 atlasOrigin,
    int3 bLocal)
{
    if (all(bLocal >= 0) && all(bLocal < 16))
    {
        return pressureIn.Load(int4(atlasOrigin + int3(1, 1, 1) + bLocal, 0));
    }

    int outCount = 0;
    uint dir = 0u;
    int3 wrapped = bLocal;
    if (bLocal.x < 0) { outCount++; dir = 0u; wrapped.x = 15; }
    else if (bLocal.x >= 16) { outCount++; dir = 1u; wrapped.x = 0; }
    if (bLocal.y < 0) { outCount++; dir = 2u; wrapped.y = 15; }
    else if (bLocal.y >= 16) { outCount++; dir = 3u; wrapped.y = 0; }
    if (bLocal.z < 0) { outCount++; dir = 4u; wrapped.z = 15; }
    else if (bLocal.z >= 16) { outCount++; dir = 5u; wrapped.z = 0; }

    if (outCount != 1)
    {
        return 0.0f;
    }

    uint nSlot = GetBrickNeighborSlot(meta, dir);
    if (nSlot == FLUID_EMPTY_SLOT)
    {
        return 0.0f;
    }

    FluidBrickMeta nMeta = metas[nSlot];
    return pressureIn.Load(int4(int3(nMeta.AtlasOriginAndFlags.xyz) + int3(1, 1, 1) + wrapped, 0));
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

    StructuredBuffer<uint> activeList = ResourceDescriptorHeap[gRoot.ActiveListSrv];
    StructuredBuffer<FluidBrickMeta> metas = ResourceDescriptorHeap[gRoot.BrickMetaSrv];
    Texture3D<float> pressureIn = ResourceDescriptorHeap[gRoot.PressureInSrv];
    Texture3D<float2> divSolidTex = ResourceDescriptorHeap[gRoot.DivSolidSrv];
    RWTexture3D<float> pressureOut = ResourceDescriptorHeap[gRoot.PressureOutUav];

    uint slot = activeList[brickIdx];
    FluidBrickMeta meta = metas[slot];
    float dx = meta.WorldOriginAndVoxelSize.w;
    int3 atlasOrigin = int3(meta.AtlasOriginAndFlags.xyz);

    int3 subOrigin = int3(
        int(gid.x * 8u),
        int(gid.y * 8u),
        int((gid.z & 1u) << 3u));

    float warmScale = (gRoot.WarmStartFlag != 0u) ? p.DemFallbackAndJacobi.y : 1.0f;

    for (uint idx = tid; idx < 1000u; idx += 512u)
    {
        uint sz = idx / 100u;
        uint rem = idx - sz * 100u;
        uint sy = rem / 10u;
        uint sx = rem - sy * 10u;
        int3 bLocal = subOrigin + int3(int(sx) - 1, int(sy) - 1, int(sz) - 1);
        sP[sz][sy][sx] = LoadPressureWithFaceNeighbor(meta, metas, pressureIn, atlasOrigin, bLocal) * warmScale;
    }
    GroupMemoryBarrierWithGroupSync();

    int3 lSub = int3(gtid);
    int3 local = subOrigin + lSub;
    int3 texel = atlasOrigin + int3(1, 1, 1) + local;

    float2 ds = divSolidTex.Load(int4(texel, 0));
    uint mask7 = uint(ds.y + 0.5f);
    if ((mask7 & 64u) != 0u)
    {
        pressureOut[texel] = 0.0f;
        return;
    }

    int sx0 = lSub.x + 1;
    int sy0 = lSub.y + 1;
    int sz0 = lSub.z + 1;
    float pC = sP[sz0][sy0][sx0];

    float pNX = ((mask7 & 1u) != 0u) ? pC : sP[sz0][sy0][sx0 - 1];
    float pPX = ((mask7 & 2u) != 0u) ? pC : sP[sz0][sy0][sx0 + 1];
    float pNY = ((mask7 & 4u) != 0u) ? pC : sP[sz0][sy0 - 1][sx0];
    float pPY = ((mask7 & 8u) != 0u) ? pC : sP[sz0][sy0 + 1][sx0];
    float pNZ = ((mask7 & 16u) != 0u) ? pC : sP[sz0 - 1][sy0][sx0];
    float pPZ = ((mask7 & 32u) != 0u) ? pC : sP[sz0 + 1][sy0][sx0];

    float pNew = (pNX + pPX + pNY + pPY + pNZ + pPZ - ds.x * (dx * dx)) * (1.0f / 6.0f);
    if (isnan(pNew) || isinf(pNew))
    {
        pNew = 0.0f;
    }
    pNew = clamp(pNew, -10000.0f, 10000.0f);

    pressureOut[texel] = pNew;
}
