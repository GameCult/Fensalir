// SM 6.6 Patina masonry kernels: Lay, Pick, Face, Bed.
// Mirrors patina/tex/wgsl/pattern/masonry_{lay,pick,face,bed}.wgsl.

#include "PatinaDetailExt.hlsl"

struct PatinaMasonryParams
{
    int2 Count;
    uint Style;
    float Origin;
    float RowOffset;
    float CourseVar;
    float LengthVar;
    float Gap;
    float Rounding;
    float Uneven;
    float Wear;
    float HeightVar;
    uint Seed;
    int F;
    float C;
    uint Given;
    uint HasBack;
    uint HasConstBack;
    float ConstBack;
    float Mortar;
    float HalfGap;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

static const float M_CRACK = 0.045f;
static const float M_BANK = 0.15f;

struct MasonryUnit
{
    uint id;
    float d;
    float small;
    float2 q;
    float2 uv;
    float back;
};

struct MasonrySlot
{
    int i;
    float lo;
    float hi;
    float span;
};

struct MasonrySite
{
    float2 p;
    float w;
    uint id;
};

float m_draw(uint key, uint c)
{
    return u01(hash2(key, c, 77u));
}

float m_border_off(uint s, int k, int n, uint row, float spread)
{
    int safeN = max(n, 1);
    return (u01(hash2(s, uint(wrap_coord(k, safeN)), row)) - 0.5f) * spread;
}

MasonrySlot m_find_slot(float x, int n, uint s, uint row, float spread)
{
    int k0 = int(floor(x));
    float c0 = x - (float(k0) + 0.5f);
    float e0 = m_border_off(s, k0, n, row, spread);
    MasonrySlot res;
    if (c0 >= e0)
    {
        float e1 = m_border_off(s, k0 + 1, n, row, spread);
        res.i = wrap_coord(k0 + 1, n);
        res.lo = c0 - e0;
        res.hi = (1.0f - c0) + e1;
        res.span = 1.0f + (e1 - e0);
        return res;
    }
    float em = m_border_off(s, k0 - 1, n, row, spread);
    res.i = wrap_coord(k0, n);
    res.lo = (c0 + 1.0f) - em;
    res.hi = e0 - c0;
    res.span = 1.0f + (e0 - em);
    return res;
}

float m_sagging(uint s, float2 uv, float uneven, int countY, float W)
{
    int safeCountY = max(countY, 1);
    return 0.32f * uneven / float(safeCountY) * fr_noise2(hash_seed(s, 9u), uv, int2(4, 3), 2, 0.5f, W);
}

MasonryUnit m_coursed(uint s, float2 uv0, PatinaMasonryParams p, uint2 size)
{
    float W = float(size.x);
    float H = float(size.y);
    int cx = max(p.Count.x, 1);
    int cy = max(p.Count.y, 1);
    float sag = m_sagging(s, uv0, p.Uneven, cy, W);
    float2 uv = float2(uv0.x, uv0.y + sag);
    float sw = W / float(cx);
    float sh = H / float(cy);
    float org = p.Origin;
    MasonrySlot r = m_find_slot(uv.y * float(cy) - org + 0.5f, cy, hash_seed(s, 1u), 0u, p.CourseVar);
    float shift = org - 0.5f + p.RowOffset * (float(r.i & 1) - 0.5f);
    MasonrySlot c = m_find_slot(uv.x * float(cx) - shift, cx, hash_seed(s, 2u), uint(r.i), p.LengthVar);
    uint id = 1u + uint(r.i) * uint(cx) + uint(c.i);
    float2 a = float2(0.5f * (c.lo - c.hi) * sw, 0.5f * (r.lo - r.hi) * sh);
    float2 middle = uv0 - a / float2(size);
    a.y = a.y + (m_sagging(s, middle - floor(middle), p.Uneven, cy, W) - sag) * H;
    float2 b = float2(0.5f * c.span * sw, 0.5f * r.span * sh);
    uint k = hash_seed(s, 3u);
    float un = p.Uneven;
    float lim = min(b.x, b.y) * 0.22f * un;
    float l = lim * u01(hash2(k, id, 0u)) * u01(hash2(k, id, 8u));
    float rr = lim * u01(hash2(k, id, 1u)) * u01(hash2(k, id, 9u));
    float t = lim * u01(hash2(k, id, 2u)) * u01(hash2(k, id, 10u));
    float bb = lim * u01(hash2(k, id, 3u)) * u01(hash2(k, id, 11u));
    float ang = (u01(hash2(k, id, 4u)) - 0.5f) * 0.11f * un * min(1.0f, 2.2f * b.y / b.x);
    float2 o = float2(a.x - 0.5f * (l - rr), a.y - 0.5f * (t - bb));
    float2 q = float2(o.x + ang * o.y, o.y - ang * o.x);
    float2 e = float2(b.x - 0.5f * (l + rr), b.y - 0.5f * (t + bb));
    uint corner = 20u + ((q.x > 0.0f) ? 1u : 0u) + ((q.y > 0.0f) ? 2u : 0u);
    float small = min(e.x, e.y);
    float u = u01(hash2(k, id, corner + 4u));
    float rad = min(
        0.5f * p.Gap + p.Rounding * (0.5f + u01(hash2(k, id, corner))) + small * 0.85f * p.Wear * u * u * u * u * u,
        small * 0.9f);
    float2 d = abs(q) - (e - rad);
    float inside = rad - length(max(d, float2(0.0f, 0.0f))) - min(max(d.x, d.y), 0.0f);

    MasonryUnit res;
    res.id = id;
    res.d = inside;
    res.small = small;
    res.q = q / b;
    res.uv = float2(c.lo / c.span, r.lo / r.span);
    res.back = 0.0f;
    return res;
}

MasonryUnit m_given(
    Texture2D<uint4> piecesTex,
    Texture2D<float4> nearTex,
    Texture2D<float4> reachTex,
    uint s,
    int2 at,
    PatinaMasonryParams p,
    uint2 size)
{
    uint id = piecesTex.Load(int3(at, 0)).r;
    float2 c = nearTex.Load(int3(at, 0)).xy;
    int2 n = int2(size);
    float d = float(n.x);
    if (c.x >= 0.0f)
    {
        d = sqrt(float(seed_d2(at, int2(c), n))) + 0.5f;
    }
    if (id == 0u)
    {
        MasonryUnit empty;
        empty.id = 0u;
        empty.d = -d;
        empty.small = 1.0f;
        empty.q = float2(0.0f, 0.0f);
        empty.uv = float2(0.0f, 0.0f);
        empty.back = 0.0f;
        return empty;
    }

    float4 box = reachTex.Load(int3(at, 0));
    float2 boxSize = box.xy + box.zw + 1.0f;
    float2 b = 0.5f * boxSize;
    float2 a = 0.5f * (box.xy - box.zw);
    uint k = hash_seed(s, 3u);
    float un = p.Uneven;
    float lim = min(b.x, b.y) * 0.22f * un;
    float2 lo = lim * float2(u01(hash2(k, id, 0u)) * u01(hash2(k, id, 8u)), u01(hash2(k, id, 2u)) * u01(hash2(k, id, 10u)));
    float2 hi = lim * float2(u01(hash2(k, id, 1u)) * u01(hash2(k, id, 9u)), u01(hash2(k, id, 3u)) * u01(hash2(k, id, 11u)));
    float ang = (u01(hash2(k, id, 4u)) - 0.5f) * 0.11f * un * min(1.0f, 2.2f * b.y / b.x);
    float2 o = a - 0.5f * (lo - hi);
    float2 q = float2(o.x + ang * o.y, o.y - ang * o.x);
    float2 r = b - 0.5f * (lo + hi);
    uint corner = 20u + ((q.x > 0.0f) ? 1u : 0u) + ((q.y > 0.0f) ? 2u : 0u);
    float small = min(r.x, r.y);
    float u = u01(hash2(k, id, corner + 4u));
    float rad = min(
        0.5f * p.Gap + p.Rounding * (0.5f + u01(hash2(k, id, corner))) + small * 0.85f * p.Wear * u * u * u * u * u,
        small * 0.9f);
    float2 e = abs(q) - (r - rad);
    d = min(d, rad - length(max(e, float2(0.0f, 0.0f))) - min(max(e.x, e.y), 0.0f));

    MasonryUnit res;
    res.id = id;
    res.d = d;
    res.small = small;
    res.q = q / b;
    res.uv = (box.xy + 0.5f) / boxSize;
    res.back = 0.0f;
    return res;
}

MasonrySite m_site(uint k, int2 count, int2 cell, int2 g, float2 f, float jit, float lengthVar)
{
    uint wx = uint(wrap_coord(cell.x + g.x, count.x));
    uint wy = uint(wrap_coord(cell.y + g.y, count.y));
    uint h = hash2(k, wx, wy);
    float stag = 0.0f;
    if ((count.y % 2) == 0)
    {
        stag = 0.5f * float((cell.y + g.y) & 1);
    }
    float2 pos = float2(
        float(g.x) + stag + 0.25f + (u01(hash2(h, 0u, 0u)) - 0.5f) * jit - f.x,
        float(g.y) + 0.5f + (u01(hash2(h, 1u, 0u)) - 0.5f) * jit - f.y);
    MasonrySite res;
    res.p = pos;
    res.w = lengthVar * 0.55f * (u01(hash2(h, 2u, 0u)) - 0.35f);
    res.id = 1u + wy * uint(count.x) + wx;
    return res;
}

MasonryUnit m_stones(uint k, float2 uv, int2 count, float roundness, PatinaMasonryParams p, uint2 size)
{
    float2 cell = float2(float(size.x) / float(count.x), float(size.y) / float(count.y));
    float2 x = uv * float2(count);
    float2 ic = floor(x);
    float2 f = x - ic;
    int2 i = int2(ic);
    float jit = 0.62f + 0.3f * p.Uneven;
    MasonrySite best;
    best.p = float2(0.0f, 0.0f);
    best.w = 0.0f;
    best.id = 0u;
    float m0 = 1e9f;
    for (int gy = -2; gy <= 2; gy++)
    {
        for (int gx = -2; gx <= 2; gx++)
        {
            MasonrySite a = m_site(k, count, i, int2(gx, gy), f, jit, p.LengthVar);
            float m = dot(a.p, a.p) - a.w;
            if (m < m0)
            {
                m0 = m;
                best = a;
            }
        }
    }
    float small = 0.42f * min(cell.x, cell.y);
    float kr = p.Rounding + small * roundness;
    float d = 1e6f;
    for (int gy2 = -2; gy2 <= 2; gy2++)
    {
        for (int gx2 = -2; gx2 <= 2; gx2++)
        {
            MasonrySite a = m_site(k, count, i, int2(gx2, gy2), f, jit, p.LengthVar);
            float2 e = a.p - best.p;
            if (dot(e, e) <= 1e-6f)
            {
                continue;
            }
            float dist = 0.5f * ((dot(a.p, a.p) - a.w) - m0) / max(length(e / cell), 1e-6f);
            float h = clamp(0.5f + 0.5f * (d - dist) / kr, 0.0f, 1.0f);
            d = d + (dist - d) * h - kr * h * (1.0f - h);
        }
    }
    d = d + 0.16f * kr;
    float2 q = clamp(-best.p * 1.6f, float2(-1.0f, -1.0f), float2(1.0f, 1.0f));

    MasonryUnit res;
    res.id = best.id;
    res.d = d;
    res.small = small;
    res.q = q;
    res.uv = 0.5f + 0.5f * q;
    res.back = 0.0f;
    return res;
}

MasonryUnit m_rubble(uint s, float2 uv, PatinaMasonryParams p, uint2 size)
{
    float W = float(size.x);
    uint k = hash_seed(s, 4u);
    float2 push = float2(
        fr_noise(hash_seed(s, 10u), uv, max(p.F, 4), 2, 0.4f, W),
        fr_noise(hash_seed(s, 11u), uv, max(p.F, 4), 2, 0.4f, W));
    float2 at = uv + push * (0.15f + 0.30f * p.Uneven) / float(max(p.Count.x, p.Count.y));
    MasonryUnit a = m_stones(k, at, p.Count, 0.55f, p, size);
    if (a.d > 0.5f * p.Gap)
    {
        return a;
    }
    MasonryUnit b = m_stones(hash_seed(s, 12u), at, (p.Count * 5) / 2, 0.3f, p, size);
    b.d = min(b.d, -a.d + 0.2f * p.Gap);
    b.id = b.id + uint(p.Count.x * p.Count.y);
    b.back = 1.0f;
    if (b.d - 0.5f * p.Gap < a.d - 0.5f * p.Gap)
    {
        return a;
    }
    return b;
}

[numthreads(8, 8, 1)]
void Lay(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaMasonryParams p = paramsBuf.Load<PatinaMasonryParams>(gRoot.ParamsByteOffset);

    RWTexture2D<float4> outGeo = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outId = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outUv = ResourceDescriptorHeap[gRoot.OutputUav2];

    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    uint s = hash_seed(ctx.Seed, p.Seed);
    int2 pos = int2(gid.xy);

    MasonryUnit u;
    if (p.Given == 1u)
    {
        Texture2D<uint4> piecesTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        Texture2D<float4> nearTex = ResourceDescriptorHeap[gRoot.InputSrv1];
        Texture2D<float4> reachTex = ResourceDescriptorHeap[gRoot.InputSrv2];
        u = m_given(piecesTex, nearTex, reachTex, s, pos, p, ctx.Size);
    }
    else if (p.Style == 0u)
    {
        u = m_coursed(s, uv, p, ctx.Size);
    }
    else
    {
        u = m_rubble(s, uv, p, ctx.Size);
    }

    uint key = hash_seed(hash_seed(s, 5u), u.id);
    int f = p.F;
    float c = p.C;
    float wear = p.Wear;
    float age = 1.65f * wear;
    float dense = m_draw(key, 14u) * m_draw(key, 14u);
    float along = fr_smooth(-0.10f, 0.25f, fr_noise(hash_seed(key, 42u), uv, f * 2, 2, 0.55f, W));
    float chip = max(
        fr_noise(hash_seed(key, 43u), uv, f * 3, 4, 0.55f, W)
        + 0.34f * (dt_flakes(hash_seed(key, 56u), uv, f * 9, 1.0f, W) - 0.5f)
        - (0.42f - 0.30f * wear - 0.16f * m_draw(key, 18u) * m_draw(key, 18u)),
        0.0f);
    bool stone = p.Style == 1u;
    float bulge = fr_noise(hash_seed(key, 40u), uv, f, 2, 0.55f, W) * (stone ? (0.10f + 0.25f * p.Uneven) : 0.05f);
    float bites = abs(fr_noise(hash_seed(key, 53u), uv, f * 5, 5, 0.55f, W));
    float gone = dt_flakes(hash_seed(key, 54u), uv, f * 6, 7.0f, W);
    float e = (u.d - 0.5f * p.Gap) / c + bulge;
    if (stone)
    {
        e = e
            + (0.06f + 0.16f * age) * fr_noise(hash_seed(key, 41u), uv, f * 6, 8, 0.7f, W)
            - (0.05f + (0.22f + 0.55f * along) * age) * bites
            - 0.4f * (3.0f * chip + age * (0.35f + 1.1f * m_draw(key, 36u)) * (2.0f * gone + 0.40f * dt_flakes(hash_seed(key, 55u), uv, f * 13, 3.0f, W)));
    }
    else
    {
        float ruin = fr_smooth(0.5f, 1.0f, wear);
        float place = fr_noise(hash_seed(key, 57u), uv, f * 2, 2, 0.5f, W) + 0.16f * m_draw(key, 36u) - 0.42f + 0.30f * wear;
        float single = fr_smooth(0.0f, 0.05f, place) * (0.35f + 1.1f * m_draw(key, 37u));
        e = e
            + (0.10f + 0.10f * age) * fr_noise(hash_seed(key, 41u), uv, f * 24, 5, 0.65f, W)
            - single * (0.45f + 1.6f * bites + 2.2f * fr_noise(hash_seed(key, 58u), uv, f * 5, 6, 0.6f, W))
            - ruin * (0.35f * along * bites + 1.0f * chip + 0.8f * gone);
    }

    float mott = fr_noise(hash_seed(key, 3u), uv, f, 5, 0.6f, W);
    float spall = fr_smooth(
        0.0f,
        0.08f,
        fr_noise(hash_seed(key, 44u), uv, f, 6, 0.52f, W) * 1.3f
        + mott * 0.5f
        + (u.q.x * (m_draw(key, 5u) - 0.5f) + u.q.y * (m_draw(key, 6u) - 0.5f)) * 1.1f
        - (0.55f - 0.65f * wear * m_draw(key, 7u)));
    if (m_draw(key, 8u) >= 0.03f + 0.17f * wear)
    {
        spall = 0.0f;
    }
    float deep = 0.0f;
    if (m_draw(key, 19u) < 0.16f)
    {
        deep = 0.5f + m_draw(key, 20u);
    }
    float bare = fr_smooth(
        0.0f,
        0.03f + 0.15f * m_draw(key, 31u),
        fr_noise(hash_seed(key, 60u), uv, f, 6, 0.55f, W)
        + age * 0.36f * m_draw(key, 24u) * m_draw(key, 24u)
        - 0.30f
        + 0.25f * wear * exp(-max(e, 0.0f)));
    float face = p.HeightVar / 0.3f * (-0.28f * m_draw(key, 9u) - 0.32f * deep)
        - bare * (0.05f + 0.12f * m_draw(key, 25u))
        + p.Uneven * 0.22f * ((m_draw(key, 10u) - 0.5f) * u.q.x + (m_draw(key, 11u) - 0.5f) * u.q.y)
        + 0.14f * mott
        - spall * (0.12f + 0.30f * m_draw(key, 12u) + 1.3f * fr_noise(hash_seed(key, 49u), uv, f * 2, 4, 0.6f, W))
        - u.back;
    if (p.HasBack == 1u)
    {
        float behindVal = p.ConstBack;
        if (p.HasConstBack == 0u)
        {
            Texture2D<float4> behindTex = ResourceDescriptorHeap[gRoot.InputSrv3];
            behindVal = behindTex.Load(int3(pos, 0)).r;
        }
        face = face - 5.0f * behindVal;
    }
    if (p.Style == 1u)
    {
        float t = 1.0f - clamp(e * c / (0.75f * u.small * (0.7f + 0.6f * m_draw(key, 17u))), 0.0f, 1.0f);
        face = face - 0.32f * u.small / c * t * t * t;
    }
    float dip = max(fr_noise(hash_seed(key, 45u), uv, f * 2, 3, 0.5f, W) - 0.02f, 0.0f) * (0.4f + wear) * (0.4f + 1.2f * m_draw(key, 22u));
    float a1 = fr_noise(hash_seed(key, 46u), uv, f * 3, 5, 0.5f, W) + 0.72f * wear * m_draw(key, 23u) - 0.25f - 0.28f * max(e, 0.0f);
    float flaked = fr_smooth(0.0f, 0.08f, a1);
    face = face - 1.1f * dip - flaked * (0.05f + min(1.1f * max(a1, 0.0f), 0.45f));
    face = face - (0.05f + 0.14f * along) * (1.0f - fr_smooth(0.0f, 0.08f + 0.27f * along, e));
    float cut = (e > 0.0f) ? face : (face - 1.8f);
    float soft = (0.15f + along) * clamp(
        0.12f + age * (0.5f * dense + 1.6f * fr_noise(hash_seed(key, 50u), uv, f * 2, 3, 0.6f, W)
                       + 0.7f * fr_noise(hash_seed(key, 51u), uv, f * 4, 4, 0.7f, W)),
        0.0f,
        3.0f);
    float broken = clamp(chip * 14.0f + 1.5f * age * gone, 0.0f, 1.0f) * (1.0f - clamp(e, 0.0f, 1.0f));

    outGeo[pos] = float4(cut, e, soft, max(max(broken, flaked), max(spall, bare)));
    outId[pos] = uint4(u.id, 0u, 0u, 0u);
    outUv[pos] = float4(u.uv, 0.0f, 0.0f);
}

[numthreads(8, 8, 1)]
void Pick(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    Texture2D<float4> geoTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];
    int2 pos = int2(gid.xy);
    outDst[pos] = gray4(geoTex.Load(int3(pos, 0)).r);
}

[numthreads(8, 8, 1)]
void Face(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaMasonryParams p = paramsBuf.Load<PatinaMasonryParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> wornTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> geoTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<uint4> idTex = ResourceDescriptorHeap[gRoot.InputSrv2];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];

    int2 pos = int2(gid.xy);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    int f = p.F;
    uint key = hash_seed(hash_seed(hash_seed(ctx.Seed, p.Seed), 5u), idTex.Load(int3(pos, 0)).r);
    float dense = m_draw(key, 14u) * m_draw(key, 14u);
    float mott = fr_noise(hash_seed(key, 3u), uv, f, 5, 0.6f, W);
    float wear = p.Wear;
    float4 geoVal = geoTex.Load(int3(pos, 0));
    float e = geoVal.g;
    float along = fr_smooth(-0.10f, 0.25f, fr_noise(hash_seed(key, 42u), uv, f * 2, 2, 0.55f, W));
    float many = clamp((0.25f + 0.45f * wear) * dense + 0.5f * max(mott, 0.0f), 0.0f, 1.0f);
    float rough = clamp(0.30f + 1.25f * dense + 1.5f * mott, 0.2f, 1.6f) * (0.55f + 0.95f * geoVal.a)
        + 1.5f * 1.65f * wear * along * exp(-max(e, 0.0f) * 2.5f);
    float2 d1 = dt_holes(hash_seed(key, 20u), uv, f * 12, 0.13f * many, W);
    float2 d2 = dt_holes(hash_seed(key, 21u), uv, f * 45, 0.35f * many, W);
    float crack = dt_hairline(hash_seed(key, 22u), uv, f, (0.25f + 0.75f * wear) * m_draw(key, 21u) * m_draw(key, 21u), M_CRACK * p.C, W);

    float part = fr_smooth(-0.06f, 0.14f, fr_noise(hash_seed(key, 52u), uv, f * 3, 4, 0.55f, W) + 0.24f * (m_draw(key, 27u) - 0.5f));
    float spotted = (p.Style == 1u ? 0.25f : 1.0f) * (0.06f + 0.94f * m_draw(key, 26u) * m_draw(key, 26u)) * part;
    float pocked = fr_smooth(0.70f, 0.90f, m_draw(key, 33u)) * part;
    float torn = fr_smooth(0.62f, 0.95f, m_draw(key, 28u)) * part;
    float dragged = (p.Style == 1u) ? 0.0f : fr_smooth(0.60f, 0.90f, m_draw(key, 29u));
    float plain = 1.0f - 0.65f * fr_smooth(0.65f, 0.75f, m_draw(key, 30u));
    float2 d3 = dt_holes(hash_seed(key, 23u), uv, f * 13, 0.70f * pocked, W);
    float2 d4 = dt_bumps(hash_seed(key, 24u), uv, f * 11, 0.85f * spotted, W);
    float2 d5 = dt_bumps(hash_seed(key, 25u), uv, f * 28, 0.75f * spotted, W);
    float2 d6 = dt_holes(hash_seed(key, 26u), uv, f * 5, 0.30f * 1.65f * wear * m_draw(key, 32u), W);
    float h = wornTex.Load(int3(pos, 0)).r
        - 6.5f * (d1.x * d1.y / 12.0f + d2.x / 45.0f)
        - 0.12f * crack
        - 0.60f * d3.x * d3.y
        + 0.60f * d4.x
        + 0.28f * d5.x
        - 0.35f * d6.x * d6.y * d6.y * (3.0f - 2.0f * d6.y)
        + 0.12f * rough * plain * fr_noise(hash_seed(key, 30u), uv, f * 22, 7, 0.68f, W)
        + 0.75f * torn * abs(fr_noise(hash_seed(key, 31u), uv, f * 6, 7, 0.62f, W))
        + 0.07f * dragged * fr_noise2(hash_seed(key, 32u), uv, int2(max(f / 2, 1), f * 12), 4, 0.7f, W);
    float on = (e > 0.0f) ? 1.0f : 0.0f;
    float holed = max(max(d1.y, d2.y), max(d3.y, crack));
    float burnt = max(d4.y, d5.y);
    outDst[pos] = float4(h * on, on, h, (burnt > holed) ? -burnt : holed);
}

float4 m_level01(float h)
{
    return gray4(clamp(0.8f + 0.2f * h, 0.0f, 1.0f));
}

[numthreads(8, 8, 1)]
void Bed(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaMasonryParams p = paramsBuf.Load<PatinaMasonryParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> faceTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> wideTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> tightTex = ResourceDescriptorHeap[gRoot.InputSrv2];
    Texture2D<float4> geoTex = ResourceDescriptorHeap[gRoot.InputSrv3];
    Texture2D<uint4> idTex = ResourceDescriptorHeap[gRoot.InputSrv4];

    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outUnits = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outMortar = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outGap = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outDamage = ResourceDescriptorHeap[gRoot.OutputUav4];
    RWTexture2D<float4> outFilm = ResourceDescriptorHeap[gRoot.OutputUav5];
    RWTexture2D<float4> outTone = ResourceDescriptorHeap[gRoot.OutputUav6];
    RWTexture2D<float4> outPits = ResourceDescriptorHeap[gRoot.OutputUav7];

    int2 pos = int2(gid.xy);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    int f = p.F;
    uint s = hash_seed(ctx.Seed, p.Seed);
    uint km = hash_seed(s, 6u);
    uint key = hash_seed(hash_seed(s, 5u), idTex.Load(int3(pos, 0)).r);
    float4 g = geoTex.Load(int3(pos, 0));
    float4 unit = faceTex.Load(int3(pos, 0));
    float e = g.g;
    float hu = unit.b;
    float4 a = wideTex.Load(int3(pos, 0));
    float4 b = tightTex.Load(int3(pos, 0));
    float far = a.r / max(a.g, 0.05f);
    float nearVal = (b.r + 0.02f * far) / (b.g + 0.02f);
    float inside = max(e, 0.0f);
    float drift = fr_noise(hash_seed(km, 1u), uv, 5, 4, 0.55f, W);
    float lump = fr_noise(hash_seed(km, 2u), uv, f * 3, 4, 0.65f, W);
    float swipe = fr_noise2(hash_seed(km, 3u), uv, int2(max((f * 3) / 8, 2), max((f * 5) / 8, 3)), 4, 0.6f, W);
    float rub = fr_noise2(hash_seed(km, 4u), uv, int2(max((f * 3) / 2, 2), min(f * 5, 256)), 3, 0.7f, W);
    float sand = fr_noise(hash_seed(km, 5u), uv, f * 4, 9, 0.62f, W);
    float speck = fr_noise(hash_seed(km, 6u), uv, f * 40, 4, 0.7f, W);
    float fine = fr_noise(hash_seed(km, 20u), uv, f * 18, 5, 0.72f, W);
    float grit = fr_smooth(0.18f, 0.34f, fr_noise(hash_seed(km, 7u), uv, min(f * 13, 256), 1, 0.5f, W));
    float sunk = 1.0f - fr_smooth(-max(p.HalfGap, 0.35f), 0.32f, e);
    float smear = max(swipe - 0.66f * (1.0f - p.Mortar), 0.0f);
    float level = 1.2f * (p.Mortar - 0.70f) + 0.45f * max(far - nearVal, 0.0f);
    float depth = (0.03f + 0.38f * (1.0f - p.Mortar)) * clamp(1.0f + 2.2f * fr_noise(hash_seed(km, 8u), uv, f * 2, 3, 0.6f, W), 0.2f, 2.2f);
    float eaten = fr_smooth(-0.02f, 0.035f, fr_noise(hash_seed(km, 12u), uv, max(f, 3), 8, 0.62f, W) + 0.5f * p.Wear - 0.225f) * min(8.0f * p.Wear, 1.0f);
    float laps = fr_smooth(0.0f, 0.02f, fr_noise2(hash_seed(km, 13u), uv, int2(max(f / 2, 2), max(f, 3)), 7, 0.55f, W) - 0.03f);
    float raked = fr_smooth(0.18f, 0.40f, fr_noise2(hash_seed(km, 14u), uv, int2(max((f * 3) / 4, 2), max((f * 3) / 2, 3)), 5, 0.6f, W) + 0.12f * p.Wear);
    float fell = dt_holes(hash_seed(km, 15u), uv, max(f * 3, 4), 0.02f + 0.10f * p.Wear, W).x;
    float stones = dt_bumps(hash_seed(km, 16u), uv, f * 28, 0.05f + 0.25f * eaten, W).x;
    float grain = abs(fr_noise(hash_seed(km, 18u), uv, f * 14, 6, 0.62f, W));
    float bed = nearVal + level - sunk * (depth + 0.45f * raked) + 0.15f * drift + 1.6f * smear + 0.10f * laps - 0.12f * eaten
        - 0.9f * fell + 0.40f * stones + 0.30f * (0.5f + eaten) * grain + 0.14f * lump
        - (0.12f * inside + 0.32f * min(inside, 0.6f)) * (1.0f - 0.8f * fr_smooth(0.0f, 0.10f, smear))
        + 0.45f * (0.30f + 0.80f * eaten) * sand + 0.30f * fine + 0.05f * speck + 0.05f * grit + 0.05f * rub * (1.0f - eaten);

    int2 n = int2(ctx.Size);
    int r = max(int(round(0.35f * p.C)), 1);
    float up = clamp(0.22f + 2.4f * (load_wrapped(tightTex, pos - int2(0, r), n).g - load_wrapped(tightTex, pos + int2(0, r), n).g), 0.03f, 1.0f);
    float split = up * fr_smooth(0.0f, 0.30f, fr_noise(hash_seed(key, 62u), uv, f * 4, 3, 0.45f, W) + 0.35f * p.Wear - 0.29f + 0.24f * (m_draw(key, 34u) - 0.5f))
        * min(4.0f * p.Wear, 1.0f) * ((p.Style == 1u) ? 0.4f : 1.0f) * (1.0f - fr_smooth(0.0f, 0.10f, smear));
    float gone = m_draw(key, 35u);
    bed = bed - split * 0.22f * fr_smooth(-0.90f, -0.05f, e)
        - split * (0.25f + 1.1f * gone * gone)
          * (1.0f - fr_smooth(0.5f, 1.0f, -(e + 0.22f * sand + 0.55f * lump)
                              / ((0.03f + 0.55f * split) * clamp(1.25f + 5.0f * fr_noise(hash_seed(key, 63u), uv, f * 9, 2, 0.6f, W), 0.1f, 3.0f))));

    float lim = 0.14f + 0.9f * fr_smooth(0.26f, 0.42f, swipe);
    float full = bed - hu;
    float lap = (full > 0.0f)
        ? lerp(full, lim * (1.0f - exp(-max(full, 0.0f) / lim)), fr_smooth(0.0f, 2.5f, e))
        : full;
    bed = hu + lap;
    float q = max(M_BANK - abs(lap), 0.0f) / M_BANK;
    float thick = max(lap, 0.0f) + q * q * M_BANK * 0.25f;
    float feather = ((p.Style == 1u) ? 0.5f : 0.15f) * fr_smooth(-0.05f, 0.25f, fr_noise(hash_seed(km, 19u), uv, f * 2, 3, 0.55f, W));
    float cover = fr_smooth(
        -0.13f - 0.3f * feather,
        -0.08f + feather,
        lap
        + ((p.Style == 1u) ? 0.20f : 0.08f) * fr_noise(hash_seed(km, 11u), uv, f * ((p.Style == 1u) ? 6 : 20), (p.Style == 1u) ? 8 : 5, 0.72f, W)
        + 0.40f * min(inside, 1.0f) * fr_noise(hash_seed(km, 17u), uv, f * 2, 5, 0.6f, W));
    float rim = exp(-inside * (0.5f + 2.0f * m_draw(key, 16u)));
    float dirty = m_draw(key, 15u) * m_draw(key, 15u);
    float stain = fr_noise(hash_seed(km, 9u), uv, max(f, 4), 8, 0.66f, W) + 0.9f * max(swipe - 0.05f, 0.0f);
    float film = max(
        fr_smooth(0.14f, 0.50f, 0.60f * rim + 0.8f * stain + 0.60f * dirty),
        0.85f * fr_smooth(0.0f, 0.05f, fr_noise(hash_seed(key, 33u), uv, f * 3, 8, 0.66f, W) + 0.5f * stain - 0.09f + 0.20f * dirty));
    float lost = clamp((g.r - hu) * 2.0f, 0.0f, 1.0f) * unit.g;
    float mott = fr_noise(hash_seed(key, 3u), uv, f, 5, 0.6f, W);
    float tone = clamp(
        0.5f + 0.5f * (m_draw(key, 13u) - 0.5f)
        + 0.15f * fr_noise(hash_seed(km, 10u), uv, 4, 3, 0.6f, W)
        + 1.1f * mott
        + 0.5f * fr_noise(hash_seed(key, 4u), uv, f * 10, 3, 0.8f, W)
        - 0.55f * max(-unit.a, 0.0f),
        0.0f,
        1.0f);

    outHeight[pos] = m_level01(hu + thick);
    outUnits[pos] = m_level01(hu);
    outMortar[pos] = m_level01(bed);
    outGap[pos] = gray4(cover);
    outDamage[pos] = gray4(max(g.a, lost) * (1.0f - cover) + eaten * cover);
    outPits[pos] = gray4(max(unit.a, 0.0f) * unit.g * (1.0f - cover));
    outFilm[pos] = gray4(film);
    outTone[pos] = gray4(tone);
}
