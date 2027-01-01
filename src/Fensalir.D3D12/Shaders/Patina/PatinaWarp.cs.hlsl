// SM 6.6 Patina warp kernel: periodic domain warp by built-in noise, Vec2 field, or height slope.
// Mirrors patina/tex/wgsl/filter/warp.wgsl. Amount arrives in texels (ir.amount * ctx.Size.x).

#include "PatinaCommon.hlsl"

struct PatinaWarpParams
{
    float Amount;
    int Freq;
    int Octaves;
    uint Seed;
    uint HasBy;
    uint HasBySlope;
    uint OutChannels; // 1=Gray, 3=Color
    uint ConstFlags;  // bit0=ConstX, bit1=ConstBy, bit2=ConstBySlope
    float4 ConstX;
    float4 ConstBy;
    float ConstBySlope;
    float Pad0;
    float Pad1;
    float Pad2;
};

float PatinaWarpNoise(uint s, uint2 gid, uint2 size, uint freq, uint octaves, uint axis)
{
    uint sa = hash_seed(s, 0x5741u + axis);
    uint nTex = min(size.x, size.y);
    float acc = 0.0f;
    float total = 0.0f;
    float a = 1.0f;

    for (uint k = 0u; k < octaves; k++)
    {
        uint fk = freq << k;
        float wk = noise_octave_weight(k, fk, nTex, 1.0f);
        if (wk > 0.0f)
        {
            uint sk = hash_seed(sa, k);
            float2 o = noise_lattice_offset(sk);
            float2 c = float2(
                (float(gid.x) + 0.5f) * float(fk) / float(size.x) + o.x,
                (float(gid.y) + 0.5f) * float(fk) / float(size.y) + o.y);
            float n = noise_perlin_at(sk, c, fk) * 1.41421356f;
            acc = acc + (a * wk) * n;
        }
        total = total + a;
        a = a * 0.5f;
    }

    return acc / total;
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
    PatinaWarpParams p = paramsBuf.Load<PatinaWarpParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav0];

    if ((p.ConstFlags & 1u) != 0u)
    {
        if (p.OutChannels == 1u)
        {
            outTex[pos] = gray4(p.ConstX.r);
        }
        else
        {
            outTex[pos] = float4(p.ConstX.rgb, 1.0f);
        }
        return;
    }

    int2 n = int2(ctx.Size);
    float amount = p.Amount;
    float2 d = float2(0.0f, 0.0f);

    if (p.HasBy != 0u)
    {
        float4 v;
        if ((p.ConstFlags & 2u) != 0u)
        {
            v = p.ConstBy;
        }
        else
        {
            Texture2D<float4> byTex = ResourceDescriptorHeap[gRoot.InputSrv1];
            v = byTex.Load(int3(pos, 0));
        }
        d = d + amount * v.xy;
    }

    if (p.HasBySlope != 0u && (p.ConstFlags & 4u) == 0u)
    {
        Texture2D<float4> slopeTex = ResourceDescriptorHeap[gRoot.InputSrv2];
        float gx = (load_wrapped(slopeTex, pos + int2(1, 0), n).r
                    - load_wrapped(slopeTex, pos - int2(1, 0), n).r) * (float(ctx.Size.x) * 0.5f);
        float gy = (load_wrapped(slopeTex, pos + int2(0, 1), n).r
                    - load_wrapped(slopeTex, pos - int2(0, 1), n).r) * (float(ctx.Size.y) * 0.5f);
        float m = max(sqrt(gx * gx + gy * gy), 1.0f);
        d = d + amount * float2(gx / m, gy / m);
    }

    if (p.HasBy == 0u && p.HasBySlope == 0u)
    {
        uint s = hash_seed(ctx.Seed, p.Seed);
        uint f = uint(max(p.Freq, 1));
        uint o = uint(max(p.Octaves, 1));
        d = amount * float2(
            PatinaWarpNoise(s, gid.xy, ctx.Size, f, o, 0u),
            PatinaWarpNoise(s, gid.xy, ctx.Size, f, o, 1u));
    }

    Texture2D<float4> xTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    float2 c = float2(float(gid.x), float(gid.y)) + d;
    float4 sampled = bilinear_wrap_texel(xTex, c);

    if (p.OutChannels == 1u)
    {
        outTex[pos] = gray4(sampled.r);
    }
    else
    {
        outTex[pos] = float4(sampled.rgb, 1.0f);
    }
}
