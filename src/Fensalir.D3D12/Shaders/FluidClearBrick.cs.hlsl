#include "FluidCommon.hlsl"

struct ClearBrickRoot
{
    uint ParamsSrv;
    uint BrickMetaSrv;
    uint ClearListSrv;
    uint ScalarUav;
    uint VelUav;
    uint PressureUav;
    uint DivSolidUav;
};

ConstantBuffer<ClearBrickRoot> gRoot : register(b0);

// Dispatched as (3, 3, newClearBrickCount * 3) to cover full 18x18x18 padded brick.
[numthreads(6, 6, 6)]
void main(uint3 gid : SV_GroupID, uint3 gtid : SV_GroupThreadID)
{
    StructuredBuffer<FluidParams> pBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    FluidParams p = pBuf[0];

    uint brickIdx = gid.z / 3u;
    if (brickIdx >= p.Counts0.z)
    {
        return;
    }

    StructuredBuffer<uint> clearList = ResourceDescriptorHeap[gRoot.ClearListSrv];
    StructuredBuffer<FluidBrickMeta> metas = ResourceDescriptorHeap[gRoot.BrickMetaSrv];

    uint slot = clearList[brickIdx];
    FluidBrickMeta meta = metas[slot];

    uint zTile = gid.z - brickIdx * 3u;
    int3 local = int3(
        int(gid.x * 6u + gtid.x),
        int(gid.y * 6u + gtid.y),
        int(zTile * 6u + gtid.z));

    int3 texel = int3(meta.AtlasOriginAndFlags.xyz) + local;

    RWTexture3D<float4> scalarTex = ResourceDescriptorHeap[gRoot.ScalarUav];
    RWTexture3D<float4> velTex = ResourceDescriptorHeap[gRoot.VelUav];
    RWTexture3D<float> pressureTex = ResourceDescriptorHeap[gRoot.PressureUav];
    RWTexture3D<float2> divSolidTex = ResourceDescriptorHeap[gRoot.DivSolidUav];

    scalarTex[texel] = float4(0.0f, 0.0f, 0.0f, 0.0f);
    velTex[texel] = float4(0.0f, 0.0f, 0.0f, 0.0f);
    pressureTex[texel] = 0.0f;
    divSolidTex[texel] = float2(0.0f, 0.0f);
}
