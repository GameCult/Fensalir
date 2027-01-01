#include "FluidCommon.hlsl"

struct DivergenceRoot
{
    uint ParamsSrv;
    uint BrickMetaSrv;
    uint ActiveListSrv;
    uint VelInSrv;
    uint DivSolidUav;
};

ConstantBuffer<DivergenceRoot> gRoot : register(b0);

float3 FetchNeighborVel(
    FluidBrickMeta meta,
    StructuredBuffer<FluidBrickMeta> metas,
    Texture3D<float4> velIn,
    RWTexture3D<float2> divSolidTex,
    int3 atlasOrigin,
    int3 local,
    int3 stepDir,
    uint faceDir,
    float3 selfVel,
    out bool isSolid)
{
    int3 nLocal = local + stepDir;
    if (all(nLocal >= 0) && all(nLocal < 16))
    {
        float4 nv = velIn.Load(int4(atlasOrigin + int3(1, 1, 1) + nLocal, 0));
        isSolid = (nv.a > 0.5f);
        return nv.xyz;
    }

    uint nSlot = GetBrickNeighborSlot(meta, faceDir);
    if (nSlot != FLUID_EMPTY_SLOT)
    {
        FluidBrickMeta nMeta = metas[nSlot];
        int3 wrapped = nLocal;
        if (wrapped.x < 0) wrapped.x = 15; else if (wrapped.x >= 16) wrapped.x = 0;
        if (wrapped.y < 0) wrapped.y = 15; else if (wrapped.y >= 16) wrapped.y = 0;
        if (wrapped.z < 0) wrapped.z = 15; else if (wrapped.z >= 16) wrapped.z = 0;
        float4 nv = velIn.Load(int4(int3(nMeta.AtlasOriginAndFlags.xyz) + int3(1, 1, 1) + wrapped, 0));
        isSolid = (nv.a > 0.5f);
        return nv.xyz;
    }

    // No neighbor brick: check untouched apron texel for external solid (terrain / building wall)
    int3 apronTexel = atlasOrigin + int3(1, 1, 1) + nLocal;
    bool apronSolid = divSolidTex[apronTexel].g >= 63.5f;
    isSolid = apronSolid;
    return apronSolid ? float3(0.0f, 0.0f, 0.0f) : selfVel;
}

// Dispatched as (2, 2, activeBrickCount * 2) for 16x16x16 interior voxels.
[numthreads(8, 8, 8)]
void main(uint3 gid : SV_GroupID, uint3 gtid : SV_GroupThreadID)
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

    uint slot = activeList[brickIdx];
    FluidBrickMeta meta = metas[slot];
    float invDx = 1.0f / meta.WorldOriginAndVoxelSize.w;
    int3 atlasOrigin = int3(meta.AtlasOriginAndFlags.xyz);

    int3 local = int3(
        int(gid.x * 8u + gtid.x),
        int(gid.y * 8u + gtid.y),
        int(((gid.z & 1u) << 3u) + gtid.z));
    int3 texel = atlasOrigin + int3(1, 1, 1) + local;

    Texture3D<float4> velIn = ResourceDescriptorHeap[gRoot.VelInSrv];
    RWTexture3D<float2> divSolidTex = ResourceDescriptorHeap[gRoot.DivSolidUav];

    float4 selfV = velIn.Load(int4(texel, 0));
    bool selfSolid = (selfV.a > 0.5f);
    if (selfSolid)
    {
        divSolidTex[texel] = float2(0.0f, 64.0f);
        return;
    }

    bool sNX, sPX, sNY, sPY, sNZ, sPZ;
    float3 vNX = FetchNeighborVel(meta, metas, velIn, divSolidTex, atlasOrigin, local, int3(-1, 0, 0), 0u, selfV.xyz, sNX);
    float3 vPX = FetchNeighborVel(meta, metas, velIn, divSolidTex, atlasOrigin, local, int3(1, 0, 0), 1u, selfV.xyz, sPX);
    float3 vNY = FetchNeighborVel(meta, metas, velIn, divSolidTex, atlasOrigin, local, int3(0, -1, 0), 2u, selfV.xyz, sNY);
    float3 vPY = FetchNeighborVel(meta, metas, velIn, divSolidTex, atlasOrigin, local, int3(0, 1, 0), 3u, selfV.xyz, sPY);
    float3 vNZ = FetchNeighborVel(meta, metas, velIn, divSolidTex, atlasOrigin, local, int3(0, 0, -1), 4u, selfV.xyz, sNZ);
    float3 vPZ = FetchNeighborVel(meta, metas, velIn, divSolidTex, atlasOrigin, local, int3(0, 0, 1), 5u, selfV.xyz, sPZ);

    uint mask7 = 0u;
    if (sNX) mask7 |= 1u;
    if (sPX) mask7 |= 2u;
    if (sNY) mask7 |= 4u;
    if (sPY) mask7 |= 8u;
    if (sNZ) mask7 |= 16u;
    if (sPZ) mask7 |= 32u;

    float div = 0.5f * invDx * ((vPX.x - vNX.x) + (vPY.y - vNY.y) + (vPZ.z - vNZ.z));
    if (isnan(div) || isinf(div))
    {
        div = 0.0f;
    }
    divSolidTex[texel] = float2(div, float(mask7));
}
