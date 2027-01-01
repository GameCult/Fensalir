// SM 6.6 Patina value_noise kernel: periodic lattice value noise (smooth B-spline / linear / quintic).
// Mirrors patina/tex/wgsl/noise/value_noise.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaValueNoiseParams
{
    int Freq;
    uint Interp; // 0=smooth (B-spline), 1=linear, 2=quintic
    uint Seed;
    uint Pad0;
};

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaValueNoiseParams p = paramsBuf.Load<PatinaValueNoiseParams>(gRoot.ParamsByteOffset);

    uint f = uint(p.Freq);
    uint s = hash_seed(ctx.Seed, p.Seed);
    float2 o = noise_lattice_offset(s);
    float2 c = float2(
        (float(gid.x) + 0.5f) * float(f) / float(ctx.Size.x) + o.x,
        (float(gid.y) + 0.5f) * float(f) / float(ctx.Size.y) + o.y);
    float v = noise_value_at(s, c, uint2(f, f), p.Interp);

    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    outTex[int2(gid.xy)] = gray4(v);
}
