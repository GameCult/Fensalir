// SM 6.6 Patina water_stains kernels: WaterFall, WaterStains.
// Mirrors patina/tex/wgsl/filter/{water_fall,water_stains}.wgsl.

#include "PatinaWater.hlsl"

struct PatinaWaterStainsParams
{
    float2 Spread;
    float LengthTexels;
    float WidthTexels;
    float SpeckTexels;
    float Strength;
    float Streaky;
    float Uneven;
    float Grain;
    float Wander;
    int Step;
    int F;
    int Ly;
    int G;
    uint Seed;
    uint HasSource;
    uint HasAmount;
    uint HasSurface;
    uint ConstFlags; // bit0=src, bit1=amount, bit2=surface
    float ConstSrc;
    float ConstAmount;
    float ConstSurface;
};

float water_probit(float p)
{
    return 4.91f * (pow(p, 0.14f) - pow(1.0f - p, 0.14f));
}

float water_streak(uint key, float2 uv, int2 n, float W)
{
    return 4.7f * fr_noise2(key, uv, n, 1, 1.0f, W);
}

[numthreads(8, 8, 1)]
void WaterFall(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaWaterStainsParams p = paramsBuf.Load<PatinaWaterStainsParams>(gRoot.ParamsByteOffset);

    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];
    int2 pos = int2(gid.xy);
    int2 n = int2(ctx.Size);

    if (p.Step == 0)
    {
        if ((p.ConstFlags & 1u) != 0u)
        {
            float hc = p.ConstSrc;
            float fc = clamp(hc, 0.0f, 1.0f);
            outDst[pos] = gray4((hc > 0.02f) ? (min(hc, 1.0f) * (0.25f + 0.75f * fc)) : -8.0f);
            return;
        }
        Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        float here = srcTex.Load(int3(pos, 0)).r;
        float full = 0.0f;
        for (int i = -4; i <= 4; i++)
        {
            full = full + clamp(sample_off(srcTex, pos, float2(float(i) * p.WidthTexels / 24.0f, 0.0f), n).r, 0.0f, 1.0f) / 9.0f;
        }
        outDst[pos] = gray4((here > 0.02f) ? (min(here, 1.0f) * (0.25f + 0.75f * full)) : -8.0f);
        return;
    }

    Texture2D<float4> prevTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    float here2 = prevTex.Load(int3(pos, 0)).r;
    uint s = hash_seed(ctx.Seed, p.Seed);
    float reach = p.LengthTexels * wt_column(s, (float(pos.x) + 0.5f) / float(n.x), p.F, p.Uneven, float(n.x)).x;
    float above = load_wrapped(prevTex, pos - int2(0, p.Step), n).r - float(p.Step) / reach;
    outDst[pos] = gray4(max(here2, above));
}

[numthreads(8, 8, 1)]
void WaterStains(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaWaterStainsParams p = paramsBuf.Load<PatinaWaterStainsParams>(gRoot.ParamsByteOffset);

    RWTexture2D<float4> outOut = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outGrowth = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outWet = ResourceDescriptorHeap[gRoot.OutputUav2];

    int2 pos = int2(gid.xy);
    int2 n = int2(ctx.Size);
    float W = float(n.x);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    int f = p.F;
    int ly = p.Ly;
    int g = p.G;
    uint s = hash_seed(ctx.Seed, p.Seed);
    float gr = 2.0f * p.Grain;

    float mid = 8.7f * fr_noise(hash_seed(s, 11u), uv, max(g / 7, 2), 5, 0.6f, W);
    float fine = 9.0f * fr_noise(hash_seed(s, 12u), uv, g, 4, 0.75f, W);
    float pix = 2.7f * dt_pink(hash_seed(s, 13u), uv, g * 5, W);
    float spots = 9.0f * fr_noise(hash_seed(s, 14u), uv, max(g / 2, 2), 4, 0.6f, W);
    float flecks = 7.2f * fr_noise(hash_seed(s, 15u), uv, g * 2, 3, 0.5f, W);
    float cloud = 7.2f * fr_noise(hash_seed(s, 16u), uv, max(f / 3, 2), 3, 0.5f, W);

    float side = p.Wander * 0.13f * p.WidthTexels * water_streak(hash_seed(s, 21u), uv, int2(max(f / 2, 2), ly * 3), W)
               + 0.03f * gr * p.SpeckTexels * fine;
    float x = uv.x + side / W;
    float2 at = float2(x, uv.y);
    float2 col = wt_column(s, x, f, p.Uneven, W);
    float wet = 1.0f - (float(pos.y) + 0.5f) / (p.LengthTexels * col.x);
    if (p.HasSource == 1u)
    {
        Texture2D<float4> fallTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        wet = sample_off(fallTex, pos, float2(side, 0.0f), n).r;
    }

    float jag = p.Uneven * (0.14f * water_streak(hash_seed(s, 22u), uv, int2(f * 4, ly), W)
                          + 0.07f * water_streak(hash_seed(s, 23u), uv, int2(f * 13, ly * 2), W))
              + 0.02f * gr * mid;
    wet = clamp(wet + jag * clamp(1.0f - wet, 0.0f, 1.0f), 0.0f, 1.0f);

    float want = p.Strength * wet;
    if (p.HasAmount == 1u)
    {
        if ((p.ConstFlags & 2u) != 0u)
        {
            want = p.ConstAmount;
        }
        else
        {
            Texture2D<float4> amountTex = ResourceDescriptorHeap[gRoot.InputSrv1];
            want = 0.0f;
            for (int i = -3; i <= 3; i++)
            {
                want = want + sample_off(amountTex, pos, float2(side, p.LengthTexels * (0.4f * jag + 0.045f * float(i))), n).r * float(4 - abs(i)) / 16.0f;
            }
        }
    }
    want = clamp(want, 0.0f, 1.0f);

    float st = 0.40f * water_streak(hash_seed(s, 31u), at, int2(f * 20, ly * 2), W)
             + 0.45f * water_streak(hash_seed(s, 32u), at, int2(f * 7, ly), W)
             + 0.38f * water_streak(hash_seed(s, 33u), at, int2(f * 5 / 2, ly), W)
             + 0.30f * water_streak(hash_seed(s, 34u), at, int2(f, ly), W);
    float runs = p.Streaky * 2.0f * (st + 2.2f * p.Uneven * col.y);

    float dirt = 0.0f;
    if (p.HasSurface == 1u)
    {
        float surfVal = p.ConstSurface;
        if ((p.ConstFlags & 4u) == 0u)
        {
            Texture2D<float4> surfaceTex = ResourceDescriptorHeap[gRoot.InputSrv2];
            surfVal = surfaceTex.Load(int3(pos, 0)).r;
        }
        dirt = 4.0f * (0.5f - surfVal);
    }

    float q = water_probit(want);
    float a = runs + 0.42f * cloud + gr * (0.40f * mid + 0.20f * fine + 0.16f * pix) + 0.5f * dirt;
    float b = runs + 0.42f * cloud + gr * (0.42f * mid + 0.62f * fine + 0.50f * pix + 0.55f * spots
                                           - 1.5f * fr_smooth(1.2f, 2.4f, spots) + 1.6f * fr_smooth(1.3f, 2.4f, flecks)) + dirt;
    float film = fr_smooth(-4.5f, 4.9f, a + 0.2f + p.Spread.x * q);
    float growth = fr_smooth(-3.0f, 3.3f, b + 0.15f + p.Spread.y * q);

    outOut[pos] = gray4(lerp(film, growth, 0.4f));
    outGrowth[pos] = gray4(growth);
    outWet[pos] = gray4(wet);
}
