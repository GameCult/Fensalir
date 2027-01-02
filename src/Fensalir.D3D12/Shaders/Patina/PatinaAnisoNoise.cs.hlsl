// SM 6.6 Patina aniso_noise kernel.
// Mirrors patina/tex/wgsl/noise/aniso_noise.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaAnisoNoiseParams
{
    int2 Scale;
    int Octaves;
    float Gain;
    uint Seed;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

float aniso_row(uint sk, uint sp, float u0, uint j, uint fx)
{
    uint safeFx = max(1u, fx);
    float u = u0 + u01(hash2(sp, j, 0u));
    float iu = floor(u);
    float t = fade_quintic(u - iu);
    uint i0 = uint(iu) % safeFx;
    uint i1 = (i0 + 1u) % safeFx;
    float v0 = u01(hash2(sk, i0, j));
    float v1 = u01(hash2(sk, i1, j));
    return v0 + (v1 - v0) * t;
}

float aniso_streaks_at(uint sk, float2 c, uint fx, uint fy)
{
    uint safeFx = max(1u, fx);
    uint safeFy = max(1u, fy);
    uint sp = hash_seed(sk, 0xa150u);
    float iv = floor(c.y);
    float ty = fade_quintic(c.y - iv);
    uint j0 = uint(iv) % safeFy;
    uint j1 = (j0 + 1u) % safeFy;
    float r0 = aniso_row(sk, sp, c.x, j0, safeFx);
    float r1 = aniso_row(sk, sp, c.x, j1, safeFx);
    return r0 + (r1 - r0) * ty;
}

float aniso_weight(uint k, uint fx, uint fy, uint2 size)
{
    if (k == 0u)
    {
        return 1.0f;
    }
    float c = max(float(fx) / float(size.x), float(fy) / float(size.y));
    return clamp(1.5f - c, 0.0f, 1.0f);
}

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaAnisoNoiseParams p = paramsBuf.Load<PatinaAnisoNoiseParams>(gRoot.ParamsByteOffset);

    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];

    uint s = hash_seed(ctx.Seed, p.Seed);
    uint sx = max(1u, uint(p.Scale.x));
    uint sy = max(1u, uint(p.Scale.y));
    float acc = 0.0f;
    float total = 0.0f;
    float a = 1.0f;
    for (uint k = 0u; k < uint(p.Octaves); k++)
    {
        uint fx = sx << k;
        uint fy = sy << k;
        float wk = aniso_weight(k, fx, fy, ctx.Size);
        if (wk > 0.0f)
        {
            uint sk = (k > 0u) ? hash_seed(s, k) : s;
            float2 o = noise_lattice_offset(sk);
            float2 c = float2(
                (float(gid.x) + 0.5f) * float(fx) / float(ctx.Size.x) + 0.0f,
                (float(gid.y) + 0.5f) * float(fy) / float(ctx.Size.y) + o.y);
            float v = aniso_streaks_at(sk, c, fx, fy);
            float aw = a * wk;
            acc = acc + aw * (v - 0.5f);
        }
        total = total + a;
        a = a * p.Gain;
    }

    outDst[int2(gid.xy)] = gray4(0.5f + acc / max(total, 1e-6f));
}
