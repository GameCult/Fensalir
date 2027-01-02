// SM 6.6 Patina exposure wear pass.
// Mirrors patina/tex/wgsl/filter/exposure.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaExposureParams
{
    float Strength;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

[numthreads(8, 8, 1)]
void Exposure(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaExposureParams p = paramsBuf.Load<PatinaExposureParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> heightTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> aroundTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> softTex = ResourceDescriptorHeap[gRoot.InputSrv2];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];

    int2 pos = int2(gid.xy);
    float h = heightTex.Load(int3(pos, 0)).r;
    float around = aroundTex.Load(int3(pos, 0)).r;
    float softB = softTex.Load(int3(pos, 0)).b;
    float dst = h - p.Strength * softB * max(h - around, 0.0f);
    outDst[pos] = gray4(dst);
}
