// SM 6.6 Patina stack_decode_normal kernel: decodes [0, 1] encoded normal to unit Vec3 (W = 0).
// Mirrors patina/tex/wgsl/stack/stack_decode_normal.wgsl.

#include "PatinaCommon.hlsl"

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    int2 pos = int2(gid.xy);
    Texture2D<float4> encTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    float3 v = encTex.Load(int3(pos, 0)).xyz * 2.0f - float3(1.0f, 1.0f, 1.0f);
    float l2 = dot(v, v);
    float3 n = float3(0.0f, 0.0f, 1.0f);
    if (isfinite(l2) && l2 > 1e-12f)
    {
        n = v * rsqrt(l2);
    }

    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    outTex[pos] = float4(n, 0.0f);
}
