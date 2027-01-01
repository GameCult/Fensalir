// SM 6.6 Patina fbm kernel: periodic fractal noise (perlin/value/worley; fbm/ridged/billow/turbulence).
// Mirrors patina/tex/wgsl/noise/fbm.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaFbmParams
{
    uint Basis;   // 0=perlin, 1=value, 2=worley
    int Freq;
    int Octaves;
    float Gain;
    uint Mode;    // 0=fbm, 1=ridged, 2=billow, 3=turbulence
    uint Seed;
    uint Pad0;
    uint Pad1;
};

float fbm_noise_basis(uint basis, uint sk, uint k, uint2 gid, uint2 size, uint fk)
{
    float2 o = noise_lattice_offset(sk);
    if (basis == 0u)
    {
        float2 t = noise_tilted(k, gid, size, fk, o);
        float p = 0.5f + noise_perlin_tilted(sk, t, fk, k) * 0.70710678f;
        return 2.0f * p - 1.0f;
    }
    if (basis == 1u)
    {
        float2 t = noise_tilted(k, gid, size, fk, o);
        return 2.0f * noise_value_tilted(sk, t, fk, k) - 1.0f;
    }
    float2 c = float2(
        (float(gid.x) + 0.5f) * float(fk) / float(size.x) + o.x,
        (float(gid.y) + 0.5f) * float(fk) / float(size.y) + o.y);
    float3 r = noise_worley_at(sk, c, int(fk), 1.0f, 0u);
    return 2.0f * min(r.x, 1.0f) - 1.0f;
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
    PatinaFbmParams p = paramsBuf.Load<PatinaFbmParams>(gRoot.ParamsByteOffset);

    uint s = hash_seed(ctx.Seed, p.Seed);
    uint freq = uint(p.Freq);
    uint octaves = uint(p.Octaves);
    uint nTex = min(ctx.Size.x, ctx.Size.y);

    float acc = 0.0f;
    float rw = 1.0f;
    float total = 0.0f;
    float full = 0.0f;
    float a = 1.0f;

    for (uint k = 0u; k < octaves; k++)
    {
        uint fk = freq << k;
        float density = (p.Basis != 2u) ? 2.236068f : 1.0f;
        float wk = noise_octave_weight(k, fk, nTex, density);
        if (wk > 0.0f)
        {
            uint sk = (k > 0u) ? hash_seed(s, k) : s;
            float n = fbm_noise_basis(p.Basis, sk, k, gid.xy, ctx.Size, fk);
            float aw = a * wk;
            if (p.Mode == 0u)
            {
                acc = acc + aw * n;
            }
            else if (p.Mode == 3u)
            {
                acc = acc + aw * abs(n);
            }
            else if (p.Mode == 2u)
            {
                float t = abs(n);
                acc = acc + aw * (t * (2.0f - t));
            }
            else
            {
                float r = 1.0f - abs(n);
                r = r * r * rw;
                acc = acc + aw * r;
                rw = clamp(r * 2.0f, 0.0f, 1.0f);
            }
            total = total + aw;
        }
        full = full + a;
        a = a * p.Gain;
    }

    float q = acc / total;
    if (p.Mode == 0u)
    {
        q = 0.5f + 0.5f * (acc / full);
    }

    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    outTex[int2(gid.xy)] = gray4(q);
}
