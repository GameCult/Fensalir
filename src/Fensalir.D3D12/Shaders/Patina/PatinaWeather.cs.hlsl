// SM 6.6 Patina weather & histogram quantile kernels:
// WeatherGeo, WeatherPick, WeatherField, WeatherFall, WeatherMix, WeatherCut,
// HistBlock, HistReduce, HistLevel (reuses HistMinMax & HistMinMaxReduce from PatinaStackHnorm.cs.hlsl).
// Mirrors patina/tex/wgsl/filter/weather_*.wgsl and patina/tex/wgsl/tone/hist_*.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaWeatherPassParams
{
    int Step;
    uint Channel;
    uint Seed;
    int FRun;
    float LengthTexels;
    uint HasId;
    float Settle;
    float Sway;
    float Amount;
    float Wear;
    uint SrcChannels;
    uint HasConstHeight;
    float PLo;
    float PHi;
    float ConstHeight;
    uint Pad0;
};

static const int2 WT_RING[12] =
{
    int2(2, 0), int2(-2, 0), int2(0, 2), int2(0, -2),
    int2(2, 2), int2(-2, 2), int2(2, -2), int2(-2, -2),
    int2(4, 0), int2(-4, 0), int2(0, 4), int2(0, -4)
};

float wt_pit(Texture2D<float4> b1Tex, Texture2D<float4> midTex, Texture2D<float4> lvTex, int2 pos, int2 n, int step)
{
    float lowA = b1Tex.Load(int3(wrap_coord2_p2(pos + int2(0, 4 * step), n), 0)).r;
    float lowB = b1Tex.Load(int3(wrap_coord2_p2(pos + int2(0, 2 * step), n), 0)).r;
    float low = min(lowA, lowB);
    float front = midTex.Load(int3(0, 0, 0)).x;
    float top = max(lvTex.Load(int3(0, 0, 0)).y, 1e-6f);
    float ratio = (front - low) / top;
    if (!isfinite(ratio))
    {
        return 0.0f;
    }
    return fr_smooth(0.20f, 0.50f, ratio);
}

[numthreads(8, 8, 1)]
void WeatherGeo(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaWeatherPassParams p = paramsBuf.Load<PatinaWeatherPassParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    if (p.HasConstHeight != 0u)
    {
        dstTex[pos] = float4(0.0f, 0.0f, 0.0f, 0.0f);
        return;
    }

    Texture2D<float4> hTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> b1Tex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> b2Tex = ResourceDescriptorHeap[gRoot.InputSrv2];

    int2 n = int2(ctx.Size);
    float h = hTex.Load(int3(pos, 0)).r;
    float l = b1Tex.Load(int3(pos, 0)).r;
    float g = b2Tex.Load(int3(pos, 0)).r;
    float above = b1Tex.Load(int3(wrap_coord2_p2(pos - int2(0, p.Step), n), 0)).r;
    float below2 = b1Tex.Load(int3(wrap_coord2_p2(pos + int2(0, 2 * p.Step), n), 0)).r;
    float below4 = b1Tex.Load(int3(wrap_coord2_p2(pos + int2(0, 4 * p.Step), n), 0)).r;
    float below = max(below2, below4);

    dstTex[pos] = float4(l - h, g - l, max(above - max(l, below), 0.0f), abs(h - g));
}

[numthreads(8, 8, 1)]
void WeatherPick(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaWeatherPassParams p = paramsBuf.Load<PatinaWeatherPassParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    float4 v = srcTex.Load(int3(pos, 0));
    float picked = (p.Channel == 0u) ? v.x : ((p.Channel == 1u) ? v.y : ((p.Channel == 2u) ? v.z : v.w));

    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    dstTex[pos] = gray4(picked);
}

[numthreads(8, 8, 1)]
void WeatherField(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaWeatherPassParams p = paramsBuf.Load<PatinaWeatherPassParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    int2 n = int2(ctx.Size);
    float2 uv = texel_uv(gid.xy, ctx.Size);

    Texture2D<float4> geoTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> lvTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> b1Tex = ResourceDescriptorHeap[gRoot.InputSrv2];
    Texture2D<float4> midTex = ResourceDescriptorHeap[gRoot.InputSrv3];

    float4 g = geoTex.Load(int3(pos, 0));
    float4 l = lvTex.Load(int3(0, 0, 0));
    float q = max(l.x, 1e-6f);
    float W = float(ctx.Size.x);
    uint s = hash_seed(ctx.Seed, p.Seed);

    float ledge = fr_smooth(0.33f, 0.68f, g.z / (g.z + q)) * (1.0f - wt_pit(b1Tex, midTex, lvTex, pos, n, p.Step));
    float start = fr_smooth(-0.22f, 0.25f, fr_noise(hash_seed(s, 1u), uv, max(p.FRun / 6, 2), 4, 0.8f, W));
    float2 col = float2(uv.x, 0.0f);
    float c = clamp(0.5f + 1.1f * fr_noise(hash_seed(s, 2u), col, max(p.FRun / 4, 2), 4, 0.95f, W), 0.0f, 1.0f);
    float damp = clamp(0.33f + 2.6f * fr_noise(hash_seed(s, 12u), col, max(p.FRun / 16, 3), 5, 0.6f, W), 0.02f, 1.0f);
    float reach = p.LengthTexels * 0.8f;

    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    dstTex[pos] = float4(
        ledge * start,
        1.0f / max(reach * (0.15f + 1.7f * c * c), 0.5f),
        ledge * damp,
        1.0f / max(reach * (0.08f + 0.55f * damp), 0.5f));
}

[numthreads(8, 8, 1)]
void WeatherFall(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaWeatherPassParams p = paramsBuf.Load<PatinaWeatherPassParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    int2 n = int2(ctx.Size);
    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    float4 here = srcTex.Load(int3(pos, 0));
    float2 up = srcTex.Load(int3(wrap_coord2_p2(pos - int2(0, p.Step), n), 0)).rb;

    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    dstTex[pos] = float4(
        max(here.r, up.x * exp(-here.g * float(p.Step))),
        here.g,
        max(here.b, up.y * exp(-here.a * float(p.Step))),
        here.a);
}

[numthreads(8, 8, 1)]
void WeatherMix(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaWeatherPassParams p = paramsBuf.Load<PatinaWeatherPassParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    int2 n = int2(ctx.Size);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);

    Texture2D<float4> geoTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> lvTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> b1Tex = ResourceDescriptorHeap[gRoot.InputSrv2];
    Texture2D<float4> midTex = ResourceDescriptorHeap[gRoot.InputSrv3];
    Texture2D<float4> fallTex = ResourceDescriptorHeap[gRoot.InputSrv4];

    float4 g = geoTex.Load(int3(pos, 0));
    float q = max(lvTex.Load(int3(0, 0, 0)).x, 1e-6f);
    uint s = hash_seed(ctx.Seed, p.Seed);
    float hollow = g.x / (abs(g.x) + q);
    float low = g.y / (abs(g.y) + q);

    float own = 0.5f;
    if (p.HasId != 0u)
    {
        Texture2D<uint> idTex = ResourceDescriptorHeap[gRoot.InputSrv5];
        uint ident = idTex.Load(int3(pos, 0));
        float same = 0.0f;
        for (int k = 0; k < 12; k++)
        {
            int2 o = (WT_RING[k] * p.Step) / 2;
            uint neigh = idTex.Load(int3(wrap_coord2_p2(pos + o, n), 0));
            same = same + ((neigh == ident) ? (1.0f / 12.0f) : 0.0f);
        }
        own = 0.5f + (u01(hash2(hash_seed(s, 9u), ident, 0u)) - 0.5f) * fr_smooth(0.55f, 1.0f, same);
    }

    float2 push = float2(
        fr_noise(hash_seed(s, 3u), uv, 6, 5, 0.62f, W),
        fr_noise(hash_seed(s, 4u), uv, 6, 5, 0.62f, W));
    float patchVal = fr_noise(hash_seed(s, 5u), uv + 0.10f * push, 2, 9, 0.66f, W);
    float speck = fr_noise(hash_seed(s, 6u), uv, 48, 4, 0.8f, W);
    float stretch = fr_noise2(hash_seed(s, 7u), uv, int2(24, 3), 5, 0.7f, W);
    float sway = p.Sway * fr_noise2(hash_seed(s, 8u), uv, int2(max(p.FRun / 6, 3), 9), 5, 0.6f, W);
    float sx = float(pos.x) + sway;
    int x0 = int(floor(sx));
    float fx = sx - floor(sx);
    float2 wet0 = fallTex.Load(int3(wrap_coord(x0, n.x), pos.y, 0)).rb;
    float2 wet1 = fallTex.Load(int3(wrap_coord(x0 + 1, n.x), pos.y, 0)).rb;
    float2 wet = lerp(wet0, wet1, fx);

    float streak = wet.x * clamp(0.75f + 0.9f * stretch + 0.5f * speck, 0.0f, 1.0f);
    float wash = wet.y * clamp(0.50f + 1.1f * stretch + 0.7f * speck, 0.0f, 1.0f);
    float runs = clamp((streak + 0.7f * wash * (1.0f - streak)) * (1.0f - 0.85f * wt_pit(b1Tex, midTex, lvTex, pos, n, p.Step)), 0.0f, 1.0f);

    float here = fr_smooth(-0.14f, 0.18f, fr_noise(hash_seed(s, 13u), uv, 4, 5, 0.6f, W));
    float there = fr_smooth(-0.14f, 0.18f, fr_noise(hash_seed(s, 14u), uv, 5, 5, 0.6f, W));
    float dirt = 1.3f * patchVal + p.Settle * (0.55f * hollow + 0.35f * low) * (0.15f + 0.85f * here)
                 + 0.30f * (own - 0.5f) + 0.25f * runs + 0.22f * speck + 0.10f * stretch;
    float rub = -(0.75f * hollow + 0.5f * low) * (0.10f + 0.90f * there)
                + 1.5f * fr_noise(hash_seed(s, 10u), uv, 6, 7, 0.7f, W) + 0.25f * speck + 0.35f * there;
    float drift = clamp(0.5f + 1.0f * fr_noise(hash_seed(s, 11u), uv + 0.06f * push, 2, 6, 0.55f, W) + 0.12f * stretch, 0.0f, 1.0f);

    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    dstTex[pos] = float4(dirt, rub, runs, drift);
}

[numthreads(8, 8, 1)]
void WeatherCut(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaWeatherPassParams p = paramsBuf.Load<PatinaWeatherPassParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> glTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> wlTex = ResourceDescriptorHeap[gRoot.InputSrv2];

    float4 f = srcTex.Load(int3(pos, 0));
    float2 a = glTex.Load(int3(0, 0, 0)).xy;
    float2 b = wlTex.Load(int3(0, 0, 0)).xy;

    float grime = 0.0f;
    float worn = 0.0f;
    if (p.Amount > 0.0f)
    {
        grime = fr_smooth(a.x, max(a.y, a.x + 1e-4f), f.x);
    }
    if (p.Wear > 0.0f)
    {
        worn = fr_smooth(b.x, max(b.y, b.x + 1e-4f), f.y);
    }

    RWTexture2D<float4> outGrime = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outRuns = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outWorn = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outDrift = ResourceDescriptorHeap[gRoot.OutputUav3];

    outGrime[pos] = gray4(grime);
    outRuns[pos] = gray4(f.z);
    outWorn[pos] = gray4(worn);
    outDrift[pos] = gray4(f.w);
}

groupshared uint sHist[256];

[numthreads(8, 8, 1)]
void HistBlock(
    uint3 groupId : SV_GroupID,
    uint3 localId : SV_GroupThreadID,
    uint groupIndex : SV_GroupIndex)
{
    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaWeatherPassParams p = paramsBuf.Load<PatinaWeatherPassParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> mmTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    RWTexture2D<uint> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];

    uint tid = groupIndex;
    [unroll]
    for (uint c = 0u; c < 4u; c++)
    {
        sHist[tid + c * 64u] = 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    int2 n = patina_tex_dims(srcTex);
    float4 m = mmTex.Load(int3(0, 0, 0));
    float spread = m.y - m.x;
    float scale = (isfinite(spread) && spread > 1e-6f) ? (256.0f / spread) : 0.0f;

    int2 blockBase = int2(groupId.xy) * 16;
    int2 threadBase = blockBase + int2(localId.xy) * 2;
    [unroll]
    for (int j = 0; j < 2; j++)
    {
        [unroll]
        for (int i = 0; i < 2; i++)
        {
            int2 q = threadBase + int2(i, j);
            if (q.x < n.x && q.y < n.y)
            {
                float4 v = srcTex.Load(int3(q, 0));
                if (p.SrcChannels >= 1u)
                {
                    float s0 = (v.x - m.x) * scale;
                    uint b0 = (s0 >= 0.0f) ? min(uint(floor(s0)), 255u) : 0u;
                    InterlockedAdd(sHist[b0], 1u);
                }
                if (p.SrcChannels >= 2u)
                {
                    float s1 = (v.y - m.x) * scale;
                    uint b1 = (s1 >= 0.0f) ? min(uint(floor(s1)), 255u) : 0u;
                    InterlockedAdd(sHist[b1], 1u);
                }
                if (p.SrcChannels >= 3u)
                {
                    float s2 = (v.z - m.x) * scale;
                    uint b2 = (s2 >= 0.0f) ? min(uint(floor(s2)), 255u) : 0u;
                    InterlockedAdd(sHist[b2], 1u);
                }
                if (p.SrcChannels >= 4u)
                {
                    float s3 = (v.w - m.x) * scale;
                    uint b3 = (s3 >= 0.0f) ? min(uint(floor(s3)), 255u) : 0u;
                    InterlockedAdd(sHist[b3], 1u);
                }
            }
        }
    }

    GroupMemoryBarrierWithGroupSync();

    [unroll]
    for (uint k = 0u; k < 4u; k++)
    {
        uint bin = tid + k * 64u;
        int2 t = blockBase + int2(int(bin % 16u), int(bin / 16u));
        dstTex[t] = sHist[bin];
    }
}

[numthreads(8, 8, 1)]
void HistReduce(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    Texture2D<uint> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    uint sw = 0u;
    uint sh = 0u;
    srcTex.GetDimensions(sw, sh);
    int2 nb = int2(int(sw), int(sh)) / 16;

    int2 pos = int2(gid.xy);
    int2 block = pos / 16;
    int2 inner = pos % 16;
    uint sum = 0u;
    for (int j = 0; j < 2; j++)
    {
        for (int i = 0; i < 2; i++)
        {
            int2 child = block * 2 + int2(i, j);
            if (child.x < nb.x && child.y < nb.y)
            {
                sum = sum + srcTex.Load(int3(child * 16 + inner, 0));
            }
        }
    }

    RWTexture2D<uint> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    dstTex[pos] = sum;
}

float hist_quantile(Texture2D<uint> histTex, float q, float total, float lo, float w)
{
    if (!isfinite(total) || total <= 0.0f || !isfinite(w) || w <= 0.0f)
    {
        return isfinite(lo) ? lo : 0.0f;
    }
    float goal = q * total;
    float cum = 0.0f;
    uint last = 0u;
    for (uint b = 0u; b < 256u; b++)
    {
        float c = float(histTex.Load(int3(int(b % 16u), int(b / 16u), 0)));
        if (c > 0.0f)
        {
            if (cum + c >= goal)
            {
                float frac = clamp((goal - cum) / c, 0.0f, 1.0f);
                return lo + (float(b) + frac) * w;
            }
            last = b;
        }
        cum = cum + c;
    }
    return lo + float(last + 1u) * w;
}

[numthreads(8, 8, 1)]
void HistLevel(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaWeatherPassParams p = paramsBuf.Load<PatinaWeatherPassParams>(gRoot.ParamsByteOffset);

    Texture2D<uint> histTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> mmTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    float4 m = mmTex.Load(int3(0, 0, 0));

    float total = 0.0f;
    for (uint b = 0u; b < 256u; b++)
    {
        total = total + float(histTex.Load(int3(int(b % 16u), int(b / 16u), 0)));
    }

    float spread = m.y - m.x;
    float w = (isfinite(spread) && spread > 1e-6f) ? (spread / 256.0f) : 0.0f;
    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    dstTex[int2(0, 0)] = float4(
        hist_quantile(histTex, p.PLo, total, m.x, w),
        hist_quantile(histTex, p.PHi, total, m.x, w),
        m.x,
        m.y);
}
