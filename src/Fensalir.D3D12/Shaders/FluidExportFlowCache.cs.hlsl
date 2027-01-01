#include "FluidCommon.hlsl"

struct ExportFlowCacheRoot
{
    uint ParamsSrv;
    uint BrickMetaSrv;
    uint VelAtlasSrv;
    uint IndirSrv0;
    uint IndirSrv1;
    uint IndirSrv2;
    uint IndirSrv3;
    uint MacroMaskSrv;
    uint FlowCacheUav;
};

ConstantBuffer<ExportFlowCacheRoot> gRoot : register(b0);

// Dispatched as (8, 6, 8) covering derived 64x24x64 flow cache.
[numthreads(8, 4, 8)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    int3 g = int3(dtid);
    static const int3 gridDim = int3(64, 24, 64);
    if (any(g >= gridDim))
    {
        return;
    }

    StructuredBuffer<FluidParams> pBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    FluidParams p = pBuf[0];

    float voxelSize = p.FlowCacheOriginVoxel.w;
    float3 worldP = p.FlowCacheOriginVoxel.xyz + (float3(g) + 0.5f) * voxelSize;

    float elapsed = p.WorldOriginAndTime.w;
    float3 baseWind = p.AmbientWindAndDrag.xyz;
    float gustAmp = 0.25f + 0.08f * length(baseWind.xz);
    float3 vel = baseWind + float3(
        gustAmp * sin(elapsed * 0.23f),
        0.10f,
        gustAmp * 0.75f * cos(elapsed * 0.19f));
    float shockP = 0.0f;

    int3 macroDim = int3(p.MacroDimAndFrame.xyz);
    int3 macroCoord = int3(floor((worldP - p.WorldOriginAndTime.xyz) / 32.0f));
    if (all(macroCoord >= 0) && all(macroCoord < macroDim))
    {
        Texture3D<uint> macroTex = ResourceDescriptorHeap[gRoot.MacroMaskSrv];
        uint mask = macroTex.Load(int4(macroCoord, 0));
        if (mask != 0u)
        {
            StructuredBuffer<FluidBrickMeta> metas = ResourceDescriptorHeap[gRoot.BrickMetaSrv];
            Texture3D<float4> velAtlas = ResourceDescriptorHeap[gRoot.VelAtlasSrv];
            SamplerState linearSamp = SamplerDescriptorHeap[p.LinearClampSampler];

            for (uint lod = 0u; lod < 4u; lod++)
            {
                if ((mask & (1u << lod)) == 0u)
                {
                    continue;
                }
                float brickSize = 4.0f * float(1u << lod);
                int3 brickCoord = int3(floor((worldP - p.WorldOriginAndTime.xyz) / brickSize));
                uint slot = LookupIndirSlot(
                    p, lod, brickCoord,
                    gRoot.IndirSrv0, gRoot.IndirSrv1, gRoot.IndirSrv2, gRoot.IndirSrv3);
                if (slot != FLUID_EMPTY_SLOT)
                {
                    FluidBrickMeta meta = metas[slot];
                    float invDx = 1.0f / meta.WorldOriginAndVoxelSize.w;
                    float3 localP = clamp((worldP - meta.WorldOriginAndVoxelSize.xyz) * invDx, 0.0f, 16.0f);
                    float3 uv = (float3(meta.AtlasOriginAndFlags.xyz) + 1.0f + localP) * p.AtlasInvTexelDims.xyz;
                    float3 fluidVel = velAtlas.SampleLevel(linearSamp, uv, 0.0f).xyz;
                    vel = fluidVel;
                    shockP = clamp(length(fluidVel - baseWind) * 0.04f, 0.0f, 2.0f);
                    break;
                }
            }
        }
    }

    RWTexture3D<float4> flowCache = ResourceDescriptorHeap[gRoot.FlowCacheUav];
    flowCache[g] = float4(vel, shockP);
}
