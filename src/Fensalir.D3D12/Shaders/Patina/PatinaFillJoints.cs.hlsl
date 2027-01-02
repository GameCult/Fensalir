// SM 6.6 Patina fill_joints kernels: Fill, Pick, Out.
// Mirrors patina/tex/wgsl/pattern/{fill_joints,fill_joints_pick,fill_joints_out}.wgsl.

#include "PatinaDetailExt.hlsl"

struct PatinaFillJointsParams
{
    float Size;
    float Smear;
    float Shrunk;
    float Sandy;
    float Cracks;
    float Film;
    float Sag;
    float Level;
    float Coarse;
    int F;
    int Grains;
    uint Seed;
    uint HasConstStones;
    float ConstStones;
    uint Pad0;
    uint Pad1;
};

static const float FJ_G = 2.1f;

float2 fj_sand(uint key, float2 x, int n)
{
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float2 best = float2(0.0f, 0.5f);
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            uint h = hash2(key, uint(wrap_coord(i.x + gx, n)), uint(wrap_coord(i.y + gy, n)));
            float r = 0.25f + 0.55f * u01(hash2(h, 2u, 0u)) * u01(hash2(h, 6u, 0u));
            float2 d = f - float2(float(gx) + u01(hash2(h, 0u, 0u)), float(gy) + u01(hash2(h, 1u, 0u)));
            float q = 1.0f - dot(d, d) / (r * r);
            if (q <= 0.0f)
            {
                continue;
            }
            float z = sqrt(q) * r * 1.4f;
            if (z > best.x)
            {
                best = float2(z, u01(hash2(h, 5u, 0u)));
            }
        }
    }
    return best;
}

float fj_net(uint key, float2 x, int n)
{
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float d1 = 9.0f;
    float d2 = 9.0f;
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            uint h = hash2(key, uint(wrap_coord(i.x + gx, n)), uint(wrap_coord(i.y + gy, n)));
            float r = length(f - float2(float(gx) + u01(hash2(h, 0u, 0u)), float(gy) + u01(hash2(h, 1u, 0u))));
            if (r < d1)
            {
                d2 = d1;
                d1 = r;
            }
            else
            {
                d2 = min(d2, r);
            }
        }
    }
    return d2 - d1;
}

[numthreads(8, 8, 1)]
void Fill(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaFillJointsParams p = paramsBuf.Load<PatinaFillJointsParams>(gRoot.ParamsByteOffset);

    Texture2D<uint4> piecesTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> nearTex = ResourceDescriptorHeap[gRoot.InputSrv2];
    Texture2D<float4> softTex = ResourceDescriptorHeap[gRoot.InputSrv3];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outMore = ResourceDescriptorHeap[gRoot.OutputUav1];

    int2 pos = int2(gid.xy);
    int2 n = int2(ctx.Size);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    float U = p.Size / 11.0f;
    int f = p.F;
    uint s = hash_seed(ctx.Seed, p.Seed);

    float stoneRaw = p.ConstStones;
    if (p.HasConstStones == 0u)
    {
        Texture2D<float4> stonesTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        stoneRaw = stonesTex.Load(int3(pos, 0)).r;
    }
    float stone = 176.0f * stoneRaw;
    float softCoat = 176.0f * softTex.Load(int3(pos, 0)).r;

    int2 q = int2(nearTex.Load(int3(pos, 0)).rg);
    float bd = -40.0f;
    if (q.x >= 0)
    {
        float away = sqrt(float(seed_d2(pos, q, n)));
        bd = ((piecesTex.Load(int3(pos, 0)).r != 0u) ? (away + 0.5f) : (0.5f - away)) / U;
    }

    float w1 = FJ_G * fr_noise(hash_seed(s, 1u), uv, f * 2, 3, 0.5f, W);
    float w2 = FJ_G * fr_noise(hash_seed(s, 2u), uv, f * 2, 3, 0.5f, W);
    float w3 = FJ_G * fr_noise(hash_seed(s, 3u), uv, f * 10, 4, 0.6f, W);
    float w4 = FJ_G * fr_noise(hash_seed(s, 4u), uv, f * 10, 4, 0.6f, W);
    float ml = FJ_G * fr_noise(hash_seed(s, 5u), uv, f, 3, 0.5f, W);
    float mt = FJ_G * fr_noise(hash_seed(s, 6u), uv, f * 3, 4, 0.5f, W);
    float mf = FJ_G * fr_noise(hash_seed(s, 7u), uv, f * 8, 6, 0.62f, W);
    float trowel = FJ_G * fr_noise2(hash_seed(s, 8u), uv, int2(f * 3, f * 9), 5, 0.6f, W);
    float mg = dt_pink(hash_seed(s, 9u), uv, p.Grains, W);
    float bare = p.Sandy * 2.0f * fr_smooth(-0.35f, 0.45f, FJ_G * fr_noise(hash_seed(s, 10u), uv, f * 2, 4, 0.5f, W) + 0.3f * mf);
    float2 jig = float2(
        fr_noise(hash_seed(s, 11u), uv, p.Grains * 2, 2, 0.5f, W),
        fr_noise(hash_seed(s, 12u), uv, p.Grains * 2, 2, 0.5f, W));
    float2 g1 = fj_sand(hash_seed(s, 13u), uv * float(p.Grains) + 0.5f * jig, p.Grains);
    int m2 = int(float(p.Grains) * 2.7f);
    float2 g2 = fj_sand(hash_seed(s, 14u), uv * float(m2) + 0.5f * jig, m2);

    int nc = f * 2;
    float net = fj_net(hash_seed(s, 15u), uv * float(nc) + float2(0.16f * w1 + 0.06f * w3, 0.16f * w2 + 0.06f * w4), nc);
    float crack = max(0.0f, 1.0f - net * (38.0f + 26.0f * w4))
        * fr_smooth(0.75f - 0.95f * p.Cracks, 1.15f - 0.95f * p.Cracks, 1.5f * fr_noise(hash_seed(s, 16u), uv, max(int(float(f) * 1.25f), 1), 2, 0.5f, W) + 0.35f);
    float pit = fr_smooth(0.42f, 0.75f, FJ_G * fr_noise(hash_seed(s, 17u), uv, int(float(f) * 24.0f), 3, 0.5f, W)) * (0.35f + 0.65f * min(bare, 1.0f));
    float gs = 0.4f * p.Coarse;

    float bed = p.Level + 7.0f * ml + 5.0f * mt + (2.2f + 2.0f * bare) * mf + 2.5f * trowel
        + gs * (bare * g1.x + (0.3f + 0.35f * bare) * g2.x) + 1.3f * mg - 5.0f * crack - 6.0f * pit;
    float along = w1 + 0.7f * mt;
    float gone = fr_smooth(0.0f, 0.6f, along - 0.5f + 0.4f * p.Shrunk);
    bed = bed - (3.5f * (0.4f + w3) + 16.0f * p.Shrunk * gone) * exp(-max(0.0f, -bd) / 1.3f);
    bed = bed - 16.0f * p.Sag * (1.0f - exp(-max(0.0f, -bd) / 1.4f)) * (1.0f + 0.5f * w2);
    float lap = fr_smooth(0.0f, 0.6f, 1.7f * p.Smear - 0.9f - along + 0.35f * mf);
    bed = bed - 9.0f * clamp(bd - 0.8f - 2.5f * lap, 0.0f, 6.0f);
    bed = max(bed, softCoat + 4.0f + 2.0f * mf + 0.8f * mg - 4.5f * max(bd, 0.0f) - 40.0f * (1.0f - lap));
    float on = fr_smooth(-1.2f, 1.2f, stone - bed + 1.5f * w3);
    float height = max(stone, bed);
    float shade = 0.965f + 0.15f * mt + 0.16f * ml + 0.17f * mf + 0.13f * trowel - 0.22f * pit - 0.30f * crack - 0.05f * bare + 0.12f * mg
        + bare * 0.28f * (g1.y - 0.6f) * fr_smooth(0.05f, 0.2f, g1.x)
        + (0.16f + 0.1f * bare) * (g2.y - 0.5f) * fr_smooth(0.05f, 0.2f, g2.x);
    if (g1.y > 0.90f)
    {
        shade = shade * (1.0f - 0.32f * fr_smooth(0.15f, 0.27f, g1.x) * (0.5f + 0.5f * fr_smooth(-0.3f, 0.3f, mf)));
    }
    float film = fr_smooth(
        0.25f,
        0.95f,
        0.75f * FJ_G * fr_noise(hash_seed(s, 18u), uv, int(float(f) * 5.33f), 6, 0.62f, W)
        + 0.45f * exp(-max(0.0f, bd) / 2.5f)
        - 0.03f * (stone - 24.0f)
        - 0.35f
        + 0.7f * p.Film);

    outDst[pos] = float4(height, bed, shade, on);
    outMore[pos] = float4(film * p.Film * 1.2f, max(crack, pit), bd, 0.0f);
}

[numthreads(8, 8, 1)]
void Pick(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];
    int2 pos = int2(gid.xy);
    outDst[pos] = gray4(srcTex.Load(int3(pos, 0)).r);
}

[numthreads(8, 8, 1)]
void Out(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> moreTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> tightTex = ResourceDescriptorHeap[gRoot.InputSrv2];
    Texture2D<float4> wideTex = ResourceDescriptorHeap[gRoot.InputSrv3];

    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outStone = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outTone = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outFilm = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outHoles = ResourceDescriptorHeap[gRoot.OutputUav4];
    RWTexture2D<float4> outFill = ResourceDescriptorHeap[gRoot.OutputUav5];

    int2 pos = int2(gid.xy);
    float4 a = srcTex.Load(int3(pos, 0));
    float4 b = moreTex.Load(int3(pos, 0));
    float e1 = clamp(a.x - tightTex.Load(int3(pos, 0)).r, -3.0f, 5.0f);
    float e2 = clamp(a.x - wideTex.Load(int3(pos, 0)).r, -12.0f, 6.0f);
    float q = 1.0f + 0.022f * e1 + 0.005f * e2;

    outHeight[pos] = gray4(a.x / 176.0f);
    outFill[pos] = gray4(a.y / 176.0f);
    outStone[pos] = gray4(a.w);
    outTone[pos] = gray4(clamp(max(a.z, 0.25f) * q - 0.5f, 0.0f, 1.0f));
    outFilm[pos] = gray4(clamp(b.x, 0.0f, 1.0f) * a.w);
    outHoles[pos] = gray4(clamp(b.y, 0.0f, 1.0f) * (1.0f - a.w));
}
