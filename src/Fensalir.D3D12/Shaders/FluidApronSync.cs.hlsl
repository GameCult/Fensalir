#include "FluidCommon.hlsl"

struct ApronSyncRoot
{
    uint ParamsSrv;
    uint BrickMetaSrv;
    uint ActiveListSrv;
    uint IndirSrv0;
    uint IndirSrv1;
    uint IndirSrv2;
    uint IndirSrv3;
    uint ScalarUav;
    uint VelUav;
};

ConstantBuffer<ApronSyncRoot> gRoot : register(b0);

// Dispatched as (3, 3, activeBrickCount * 3) over 18x18x18 padded bricks.
// Copies 1-voxel apron shell strictly from 26 same-LOD neighbor interior texels (race-free in-place).
[numthreads(6, 6, 6)]
void main(uint3 gid : SV_GroupID, uint3 gtid : SV_GroupThreadID)
{
    StructuredBuffer<FluidParams> pBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    FluidParams p = pBuf[0];

    uint brickIdx = gid.z / 3u;
    if (brickIdx >= p.Counts0.x)
    {
        return;
    }

    uint zTile = gid.z - brickIdx * 3u;
    int3 local = int3(
        int(gid.x * 6u + gtid.x),
        int(gid.y * 6u + gtid.y),
        int(zTile * 6u + gtid.z));

    // Interior texels [1..16]^3 are never modified here
    if (all(local > 0) && all(local < 17))
    {
        return;
    }

    StructuredBuffer<uint> activeList = ResourceDescriptorHeap[gRoot.ActiveListSrv];
    StructuredBuffer<FluidBrickMeta> metas = ResourceDescriptorHeap[gRoot.BrickMetaSrv];
    RWTexture3D<float4> scalarTex = ResourceDescriptorHeap[gRoot.ScalarUav];
    RWTexture3D<float4> velTex = ResourceDescriptorHeap[gRoot.VelUav];

    uint slot = activeList[brickIdx];
    FluidBrickMeta meta = metas[slot];
    int3 atlasOrigin = int3(meta.AtlasOriginAndFlags.xyz);
    int3 brickCoord = meta.BrickCoordAndLod.xyz;
    uint lod = uint(meta.BrickCoordAndLod.w);

    int3 rel = local - 1;
    int3 brickOffset = int3(
        rel.x < 0 ? -1 : (rel.x >= 16 ? 1 : 0),
        rel.y < 0 ? -1 : (rel.y >= 16 ? 1 : 0),
        rel.z < 0 ? -1 : (rel.z >= 16 ? 1 : 0));

    int3 nLocal = int3(
        rel.x < 0 ? 15 : (rel.x >= 16 ? 0 : rel.x),
        rel.y < 0 ? 15 : (rel.y >= 16 ? 0 : rel.y),
        rel.z < 0 ? 15 : (rel.z >= 16 ? 0 : rel.z));

    uint nSlot = LookupIndirSlot(
        p, lod, brickCoord + brickOffset,
        gRoot.IndirSrv0, gRoot.IndirSrv1, gRoot.IndirSrv2, gRoot.IndirSrv3);

    float4 sc;
    float4 vel;
    if (nSlot != FLUID_EMPTY_SLOT)
    {
        FluidBrickMeta nMeta = metas[nSlot];
        int3 srcTexel = int3(nMeta.AtlasOriginAndFlags.xyz) + int3(1, 1, 1) + nLocal;
        sc = scalarTex[srcTexel];
        vel = velTex[srcTexel];
    }
    else
    {
        sc = float4(0.0f, 0.0f, 0.0f, 0.0f);
        int3 clampLocal = clamp(rel, int3(0, 0, 0), int3(15, 15, 15));
        vel = velTex[atlasOrigin + int3(1, 1, 1) + clampLocal];
    }

    scalarTex[atlasOrigin + local] = sc;
    velTex[atlasOrigin + local] = vel;
}
