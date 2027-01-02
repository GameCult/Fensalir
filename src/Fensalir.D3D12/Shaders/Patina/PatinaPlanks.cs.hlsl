// SM 6.6 Patina planks kernel.
// Mirrors patina/tex/wgsl/pattern/planks.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaPlanksParams
{
    int2 Count;
    float LengthVar;
    float WidthVar;
    uint StaggerStep;
    uint Joints;
    float GapTexels;
    float BevelTexels;
    float HeightVar;
    uint Seed;
    uint Transpose;
    float Wear;
};

static const float PLANKS_TAU = 6.2831853f;

float border_off(uint s, int k, int n, uint row, float spread)
{
    int safeN = max(n, 1);
    float hh = u01(hash2(s, uint(wrap_coord(k, safeN)), row));
    return (hh - 0.5f) * spread;
}

struct PlankSlot
{
    int i;
    float lo;
    float hi;
    float span;
};

PlankSlot find_slot(float x, int n, uint s, uint row, float spread)
{
    int k0 = int(floor(x));
    float c0 = x - (float(k0) + 0.5f);
    float e0 = border_off(s, k0, n, row, spread);
    PlankSlot res;
    if (c0 >= e0)
    {
        float e1 = border_off(s, k0 + 1, n, row, spread);
        res.i = wrap_coord(k0 + 1, n);
        res.lo = c0 - e0;
        res.hi = (1.0f - c0) + e1;
        res.span = 1.0f + (e1 - e0);
        return res;
    }
    float em = border_off(s, k0 - 1, n, row, spread);
    res.i = wrap_coord(k0, n);
    res.lo = (c0 + 1.0f) - em;
    res.hi = e0 - c0;
    res.span = 1.0f + (e0 - em);
    return res;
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
    PatinaPlanksParams p = paramsBuf.Load<PatinaPlanksParams>(gRoot.ParamsByteOffset);

    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outId = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outEdge = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outGap = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outUv = ResourceDescriptorHeap[gRoot.OutputUav4];
    RWTexture2D<float4> outParity = ResourceDescriptorHeap[gRoot.OutputUav5];

    uint2 gxy = (p.Transpose == 1u) ? gid.yx : gid.xy;
    float2 uv = texel_uv(gxy, ctx.Size);
    int cx = max(p.Count.x, 1);
    int cy = max(p.Count.y, 1);
    float sw = float(ctx.Size.x) / float(cx);
    float sh = float(ctx.Size.y) / float(cy);
    uint s = hash_seed(ctx.Seed, p.Seed);

    int j = 0;
    float fy = 0.0f;
    float dy = 0.0f;
    float2 sides = float2(0.0f, 0.0f);
    float2 ends = float2(1e9f, 1e9f);
    if (p.WidthVar > 0.0f)
    {
        PlankSlot r = find_slot(uv.y * float(cy), cy, hash_seed(s, 5u), 0u, p.WidthVar);
        j = r.i;
        fy = r.lo / max(r.span, 1e-4f);
        dy = min(r.lo, r.hi) * sh;
        sides = float2(r.lo, r.hi) * sh;
    }
    else
    {
        float yr = uv.y * float(cy) + 0.5f;
        float jr = floor(yr);
        fy = yr - jr;
        j = wrap_coord(int(jr), cy);
        dy = min(fy, 1.0f - fy) * sh;
        sides = float2(fy, 1.0f - fy) * sh;
    }

    int i = 0;
    float fx = uv.x;
    float d = dy;
    float hm = 0.5f * (1.0f - p.WidthVar) * sh;
    if (p.Joints == 1u)
    {
        float shift = float((uint(j) * p.StaggerStep) % 1024u) / 1024.0f;
        PlankSlot b = find_slot(uv.x * float(cx) - shift, cx, hash_seed(s, 1u), uint(j), p.LengthVar);
        i = b.i;
        fx = b.lo / max(b.span, 1e-4f);
        d = min(min(b.lo, b.hi) * sw, dy);
        ends = float2(b.lo, b.hi) * sw;
        hm = 0.5f * min((1.0f - p.LengthVar) * sw, (1.0f - p.WidthVar) * sh);
    }

    float g = 0.5f * p.GapTexels;
    float kw = 2.0f * p.Wear;
    float W = float(ctx.Size.x);
    uint key = hash2(hash_seed(s, 9u), uint(i), uint(j));
    float bevel = p.BevelTexels;
    float face = 0.0f;
    if (kw > 0.0f)
    {
        float loss = kw * 0.012f * sh;
        int fc = clamp(cy * 9, 8, 256);
        float sliver = fr_smooth(0.07f, 0.2f, fr_noise2(hash_seed(key, 1u), uv, int2(max(fc / 14, 1), fc), 6, 0.6f, W));
        float2 run = float2(
            fr_noise(hash_seed(key, 2u), float2(uv.x, 0.37f), 5, 9, 0.6f, W),
            fr_noise(hash_seed(key, 3u), float2(uv.x, 0.37f), 5, 9, 0.6f, W));
        float2 side = sides - loss * max(0.35f + 1.6f * run, float2(0.0f, 0.0f));
        float2 cut = float2(
            fr_noise(hash_seed(key, 4u), float2(0.37f, uv.y), 2 * fc, 7, 0.75f, W),
            fr_noise(hash_seed(key, 5u), float2(0.37f, uv.y), 2 * fc, 7, 0.75f, W));
        float2 skew = (fy - 0.5f) * 2.0f * (float2(u01(hash2(key, 6u, 0u)), u01(hash2(key, 7u, 0u))) - 0.5f);
        float2 end = ends - loss * max(0.5f + 1.4f * cut + skew, float2(0.0f, 0.0f));
        d = min(min(side.x, side.y), min(end.x, end.y)) - 2.2f * loss * sliver * (1.0f - fr_smooth(0.0f, 9.0f * loss + 1.0f, d));
        float blunt = fr_noise2(hash_seed(key, 8u), uv, int2(max(fc / 9, 1), max(fc / 6, 1)), 5, 0.6f, W);
        bevel = max(bevel * (1.0f + 2.4f * min(kw, 1.0f) * blunt), 0.3f * bevel) + 0.5f * loss * (0.5f + blunt);
        float x = 2.0f * fy - 1.0f;
        float cup = 2.0f * u01(hash2(key, 9u, 0u)) - 1.0f;
        float twist = 2.0f * u01(hash2(key, 10u, 0u)) - 1.0f;
        float cupShape = (cup > 0.0f) ? (x * x) : (1.0f - x * x);
        face = kw * (0.10f * abs(cup) * cupShape
                   + 0.04f * (1.0f + twist * x * sin(PLANKS_TAU * (uv.x + u01(hash2(key, 11u, 0u)))))
                   + 0.10f * (0.5f + fr_noise2(hash_seed(key, 12u), uv, int2(3, max(2 * cy, 3)), 4, 0.5f, W)));
    }

    float din = d - g;
    float be = max(min(max(bevel, 1.0f), hm - g), 1e-4f);
    float k = clamp(din / be, 0.0f, 1.0f);
    float prof = k * k * (3.0f - 2.0f * k);
    float top = 1.0f - p.HeightVar * u01(hash2(s, uint(i), uint(j)));
    float gap = clamp(min(g, d + 0.5f) - max(-g, d - 0.5f), 0.0f, 1.0f);
    if (kw > 0.0f)
    {
        gap = clamp(g + 0.5f - d, 0.0f, 1.0f);
    }

    int2 pos = int2(gid.xy);
    uint id = uint(1 + j * cx + i);
    float2 tuv = float2(fx, fy);
    if (p.Transpose == 1u)
    {
        id = uint(1 + i * cy + j);
        tuv = tuv.yx;
    }

    outHeight[pos] = gray4(prof * top * (1.0f - face));
    outId[pos] = uint4(id, 0u, 0u, 0u);
    outEdge[pos] = gray4(1.0f - prof);
    outGap[pos] = gray4(gap);
    outUv[pos] = float4(tuv, 0.0f, 0.0f);
    outParity[pos] = gray4(float(uint(i + j) % 2u));
}
