// SM 6.6 Patina bricks kernels: Face, Mask, Bed.
// Mirrors patina/tex/wgsl/pattern/bricks_{face,mask,bed}.wgsl.

#include "PatinaDetailExt.hlsl"

struct PatinaBricksParams
{
    int2 Count;
    uint Bond;
    uint Given;
    float Size;
    float Joint;
    float Variety;
    float Chips;
    float Torn;
    float Creased;
    float Pits;
    float Spots;
    float Spalled;
    float Worn;
    float Recess;
    float Hollow;
    float Smear;
    float Aged;
    uint Seed;
    int F;
    uint Pad0;
    uint Pad1;
};

static const int2 BR_FREE = int2(16384, 16384);

float br_draw(uint key, uint k)
{
    return u01(hash2(key, k, 77u));
}

float br_bn(uint key, uint k, float2 l, float2 size, int octaves, float gain, float U)
{
    uint s = hash_seed(key, k);
    float2 q = l / size;
    float2 c = float2(0.8f * q.x - 0.6f * q.y, 0.6f * q.x + 0.8f * q.y) + 9.0f * float2(br_draw(s, 1u), br_draw(s, 2u));
    float cell = min(size.x, size.y) * U;
    float amp = 1.0f;
    float acc = 0.0f;
    float total = 0.0f;
    for (int o = 0; o < octaves; o++)
    {
        float w = clamp(2.0f - 2.0f / cell, 0.0f, 1.0f);
        if (w <= 0.0f)
        {
            break;
        }
        acc += amp * w * fr_perlin(hash_seed(s, uint(o)), c, BR_FREE);
        total += amp;
        amp *= gain;
        cell *= 0.5f;
        c = float2(1.6f * c.x - 1.2f * c.y, 1.2f * c.x + 1.6f * c.y) + 0.37f;
    }
    return 2.1f * acc / max(total, 1e-6f);
}

float br_scoop(uint key, uint k, float2 l, float2 size)
{
    uint s = hash_seed(key, k);
    float2 x = l / size + 9.0f * float2(br_draw(s, 1u), br_draw(s, 2u));
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float low = 9.0f;
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            uint h = hash2(s, uint(wrap_coord(i.x + gx, BR_FREE.x)), uint(wrap_coord(i.y + gy, BR_FREE.y)));
            float2 d = f - float2(float(gx) + u01(hash2(h, 0u, 0u)), float(gy) + u01(hash2(h, 1u, 0u)));
            low = min(
                low,
                0.9f * u01(hash2(h, 2u, 0u))
                + 1.6f * (d.x * (u01(hash2(h, 3u, 0u)) - 0.5f) + d.y * (u01(hash2(h, 4u, 0u)) - 0.5f))
                + 0.9f * dot(d, d));
        }
    }
    return low;
}

float br_blots(uint key, uint k, float2 l, float big, float share, float rag, float U)
{
    if (share <= 0.0f)
    {
        return 0.0f;
    }
    uint s = hash_seed(key, k);
    float cell = 2.2f * big;
    float2 x = l / cell + 9.0f * float2(br_draw(s, 1u), br_draw(s, 2u));
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float acc = 0.0f;
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            uint h = hash2(s, uint(wrap_coord(i.x + gx, BR_FREE.x)), uint(wrap_coord(i.y + gy, BR_FREE.y)));
            if (u01(hash2(h, 3u, 0u)) >= share)
            {
                continue;
            }
            float c = u01(hash2(h, 2u, 0u));
            float r = big * (0.12f + 0.88f * c * c * c);
            float2 d = (f - float2(float(gx) + u01(hash2(h, 0u, 0u)), float(gy) + u01(hash2(h, 1u, 0u)))) * cell;
            float t = r * (1.0f + 0.75f * rag) - length(d * float2(0.75f + 0.4f * u01(hash2(h, 5u, 0u)), 1.0f));
            float faint = min(1.0f, (r * U) * (r * U));
            acc = max(acc, faint * clamp(t / max(0.12f * r, 0.7f / U) + 0.5f, 0.0f, 1.0f) * (0.8f + 0.2f * u01(hash2(h, 4u, 0u))));
        }
    }
    return acc;
}

float2 br_bowls(uint key, uint k, float2 l, float big, float share, float U)
{
    if (share <= 0.0f)
    {
        return float2(0.0f, 0.0f);
    }
    uint s = hash_seed(key, k);
    float cell = 2.2f * big;
    float2 x = l / cell + 9.0f * float2(br_draw(s, 1u), br_draw(s, 2u));
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float2 acc = float2(0.0f, 0.0f);
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            uint h = hash2(s, uint(wrap_coord(i.x + gx, BR_FREE.x)), uint(wrap_coord(i.y + gy, BR_FREE.y)));
            if (u01(hash2(h, 3u, 0u)) >= share)
            {
                continue;
            }
            float c = u01(hash2(h, 2u, 0u));
            float r = big * (0.15f + 0.85f * c * c);
            float2 d = (f - float2(float(gx) + u01(hash2(h, 0u, 0u)), float(gy) + u01(hash2(h, 1u, 0u)))) * cell;
            float turn = 6.2832f * u01(hash2(h, 5u, 0u));
            float2 e = float2(
                cos(turn) * d.x + sin(turn) * d.y,
                (1.0f + 0.6f * u01(hash2(h, 6u, 0u))) * (cos(turn) * d.y - sin(turn) * d.x)) / r;
            float q = max(1.0f - dot(e, e), 0.0f);
            float faint = min(1.0f, (r * U) * (r * U));
            acc = max(acc, faint * float2(r * (0.10f + 0.32f * u01(hash2(h, 4u, 0u))) * q * (2.0f - q), clamp(1.8f * q, 0.0f, 1.0f)));
        }
    }
    return acc;
}

struct BrickLay
{
    uint id;
    float2 l;
    float2 hw;
    float own;
};

float br_course_line(uint s, int r, int n, float variety)
{
    int safeN = max(n, 1);
    return (u01(hash2(s, uint(wrap_coord(r, safeN)), 5u)) - 0.5f) * 0.09f * variety;
}

float3 br_cut_at(uint s, int row, float x0, int cx, uint b)
{
    float odd = float(row & 1);
    float x = x0;
    float shift = 0.0f;
    bool headers = (b == 3u && (row & 1) == 1) || (b == 5u && (row % 6) == 5);
    if (b == 2u || b == 6u)
    {
        shift = 0.5f * odd;
        if (b == 6u)
        {
            shift = floor(6.0f * u01(hash2(s, uint(row), 9u))) / 6.0f;
        }
        x = x - shift;
        int i = int(floor(x));
        float f = x - floor(x);
        float mid = 2.0f / 3.0f;
        if (b == 6u && u01(hash2(s, uint(wrap_coord(i, cx)), 100u + uint(row))) < 0.5f)
        {
            mid = 1.0f / 3.0f;
        }
        if (f < mid)
        {
            return float3(float(i) + shift, float(i) + mid + shift, float(2 * wrap_coord(i, cx)));
        }
        return float3(float(i) + mid + shift, float(i) + 1.0f + shift, float(2 * wrap_coord(i, cx) + 1));
    }
    if (headers)
    {
        x = 2.0f * x - 0.5f;
        int i = int(floor(x));
        return float3(0.5f * (float(i) + 0.5f), 0.5f * (float(i) + 1.5f), float(wrap_coord(i, 2 * cx)));
    }
    if (b == 0u || b == 3u || b == 5u)
    {
        shift = 0.5f * ((b == 3u) ? 0.0f : odd);
    }
    if (b == 1u)
    {
        shift = float(row % 3) / 3.0f;
    }
    int i2 = int(floor(x - shift));
    return float3(float(i2) + shift, float(i2) + 1.0f + shift, float(wrap_coord(i2, cx)));
}

BrickLay br_laid(uint s, float2 uv, float U, PatinaBricksParams p, uint2 size)
{
    int cx = max(p.Count.x, 1);
    int cy = max(p.Count.y, 1);
    float2 W = float2(size);
    float y = uv.y * float(cy) + 0.05f * p.Variety * fr_noise2(hash_seed(s, 6u), uv, int2(2, 2), 2, 0.5f, W.x);
    int r = int(floor(y));
    if (y < float(r) + br_course_line(s, r, cy, p.Variety))
    {
        r = r - 1;
    }
    else if (y >= float(r + 1) + br_course_line(s, r + 1, cy, p.Variety))
    {
        r = r + 1;
    }
    float top = float(r) + br_course_line(s, r, cy, p.Variety);
    float end = float(r + 1) + br_course_line(s, r + 1, cy, p.Variety);
    int row = wrap_coord(r, cy);
    float x = uv.x * float(cx) + 0.16f * p.Variety * (u01(hash2(s, uint(row), 8u)) - 0.5f);
    float brick = W.x / float(cx) / U;
    float3 c = br_cut_at(s, row, x, cx, p.Bond);
    float amp = 1.5f * p.Variety * p.Variety / brick;
    float2 q = float2(c.x, c.y);
    float sl = (u01(hash2(hash_seed(s, 7u), uint(row), uint(wrap_coord(int(round(q.x * 12.0f)), 12 * cx)))) - 0.5f) * amp;
    float sr = (u01(hash2(hash_seed(s, 7u), uint(row), uint(wrap_coord(int(round(q.y * 12.0f)), 12 * cx)))) - 0.5f) * amp;
    float lo = c.x + sl;
    float hi = c.y + sr;
    if (x < lo)
    {
        c = br_cut_at(s, row, c.x - 0.01f, cx, p.Bond);
        hi = lo;
        lo = c.x + (u01(hash2(hash_seed(s, 7u), uint(row), uint(wrap_coord(int(round(c.x * 12.0f)), 12 * cx)))) - 0.5f) * amp;
    }
    else if (x >= hi)
    {
        c = br_cut_at(s, row, c.y + 0.01f, cx, p.Bond);
        lo = hi;
        hi = c.y + (u01(hash2(hash_seed(s, 7u), uint(row), uint(wrap_coord(int(round(c.y * 12.0f)), 12 * cx)))) - 0.5f) * amp;
    }
    float2 ku = float2(brick, W.y / float(cy) / U);
    BrickLay res;
    res.id = 1u + uint(row) * uint(2 * cx) + uint(c.z);
    res.hw = 0.5f * float2(hi - lo, end - top) * ku;
    res.l = float2(x - 0.5f * (lo + hi), y - 0.5f * (top + end)) * ku;
    res.own = 99.0f;
    return res;
}

BrickLay br_given(
    Texture2D<uint4> piecesTex,
    Texture2D<float4> nearTex,
    Texture2D<float4> reachTex,
    int2 pos,
    float U,
    uint2 size)
{
    int2 n = int2(size);
    uint own = piecesTex.Load(int3(pos, 0)).r;
    int2 o = pos;
    float2 q = nearTex.Load(int3(pos, 0)).rg;
    float side = 99.0f;
    if (q.x >= 0.0f)
    {
        side = sqrt(float(seed_d2(pos, int2(q), n))) / U;
    }
    if (own == 0u)
    {
        if (q.x < 0.0f)
        {
            BrickLay empty;
            empty.id = 0u;
            empty.l = float2(0.0f, 0.0f);
            empty.hw = float2(1.0f, 1.0f);
            empty.own = 0.0f;
            return empty;
        }
        int2 qi = int2(q);
        o = pos - int2(wrap_delta(pos.x - qi.x, n.x), wrap_delta_y(pos.y - qi.y, n.y));
        own = piecesTex.Load(int3(qi, 0)).r;
        side = -side;
    }
    float4 box = load_wrapped(reachTex, o, n);
    BrickLay res;
    res.id = own;
    res.l = (0.5f * (box.xy - box.zw) + float2(pos - o)) / U;
    res.hw = 0.5f * (box.xy + box.zw + 1.0f) / U;
    res.own = side;
    return res;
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
    PatinaBricksParams p = paramsBuf.Load<PatinaBricksParams>(gRoot.ParamsByteOffset);

    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outMore = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outGrain = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<uint4> outNumber = ResourceDescriptorHeap[gRoot.OutputUav3];

    int2 pos = int2(gid.xy);
    float U = p.Size / 7.0f;
    uint s = hash_seed(ctx.Seed, p.Seed);
    BrickLay b;
    if (p.Given == 1u)
    {
        Texture2D<uint4> piecesTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        Texture2D<float4> nearTex = ResourceDescriptorHeap[gRoot.InputSrv1];
        Texture2D<float4> reachTex = ResourceDescriptorHeap[gRoot.InputSrv2];
        b = br_given(piecesTex, nearTex, reachTex, pos, U, ctx.Size);
    }
    else
    {
        b = br_laid(s, texel_uv(gid.xy, ctx.Size), U, p, ctx.Size);
    }

    if (b.id == 0u)
    {
        outDst[pos] = float4(-3.0f, -9.0f, 1.0f, 0.0f);
        outMore[pos] = float4(0.0f, 0.0f, 0.0f, 0.0f);
        outGrain[pos] = float4(0.5f, 0.5f, 0.0f, 0.0f);
        outNumber[pos] = uint4(0u, 0u, 0u, 0u);
        return;
    }

    uint me = hash_seed(hash_seed(s, 9u), b.id);
    float v = p.Variety;

    float d1 = br_draw(me, 1u);
    float wild = d1 * d1 * d1;
    float d2 = br_draw(me, 2u);
    float hurt = d2 * d2 * d2;
    float odd = 1.0f - fr_smooth(0.0f, 0.004f, br_draw(me, 3u) - 0.09f * v);
    float ownRough = lerp(1.0f, 0.35f + 2.2f * wild, v) + 0.6f * odd;

    float halfJoint = 0.5f * p.Joint / U;
    float2 a = float2(br_draw(me, 4u) * br_draw(me, 5u), br_draw(me, 6u) * br_draw(me, 7u)) * float2(1.1f, 0.75f) * v + 0.22f * odd;
    float2 c = float2(br_draw(me, 8u) * br_draw(me, 9u), br_draw(me, 10u) * br_draw(me, 11u)) * float2(1.1f, 0.75f) * v + 0.22f * odd;
    float2 gone = float2(halfJoint, halfJoint);
    float shrink = (p.Given == 1u) ? 0.0f : 0.7f;
    float2 hw = max(b.hw - gone - 0.5f * shrink * (a + c), float2(0.4f, 0.4f));
    float2 at = b.l - 0.5f * shrink * (a - c);
    float lean = 0.030f * v * (br_draw(me, 12u) - 0.5f) * min(1.0f, 9.0f / max(hw.x, hw.y));
    float2 l = float2(at.x + lean * at.y, at.y - lean * at.x);
    bool turned = hw.y > 1.3f * hw.x;
    float2 x = turned ? float2(l.y, -l.x) : l;
    float2 hl = turned ? hw.yx : hw;

    uint corner = 20u + ((l.x > 0.0f) ? 1u : 0u) + ((l.y > 0.0f) ? 2u : 0u);
    float dc = br_draw(me, corner);
    float roundC = min(0.18f + (0.25f + 1.1f * v * v) * dc * dc + 2.2f * p.Worn * (0.4f + dc), 0.45f * min(hw.x, hw.y));
    float2 e = abs(l) - (hw - roundC);
    float side = roundC - length(max(e, float2(0.0f, 0.0f))) - min(max(e.x, e.y), 0.0f);
    if (p.Given == 1u)
    {
        side = min(side, b.own - halfJoint) + 0.22f * (1.0f - clamp(2.2f * p.Recess, 0.0f, 1.0f));
    }
    float crumb = br_bn(me, 21u, x, float2(0.45f, 0.45f), 4, 0.6f, U);
    side += (0.04f + 0.34f * v * v + 0.10f * odd + 0.5f * p.Worn) * br_bn(me, 20u, x, float2(3.2f, 2.2f), 5, 0.55f, U)
        + (0.025f + 0.06f * p.Torn + 0.12f * p.Worn) * crumb * min(ownRough, 1.6f);

    float fine = br_bn(me, 27u, x, float2(0.5f, 0.4f), 6, 0.78f, U);
    float bow = br_bn(me, 25u, x, float2(9.0f, 5.0f), 2, 0.5f, U);
    float cloud = br_bn(me, 50u, x, float2(6.0f, 3.2f), 5, 0.55f, U);
    float d31 = br_draw(me, 31u);
    float back = max(v * v * (0.22f * (br_draw(me, 30u) - 0.5f) - 0.3f * pow(max(d31, 0.0f), 9.0f)), 0.06f - max(p.Recess, 0.0f));
    float d34 = br_draw(me, 34u);
    float faceVal = back
        + v * v * (0.12f * (br_draw(me, 32u) - 0.5f) * x.x / hl.x + 0.10f * (br_draw(me, 33u) - 0.5f) * x.y / hl.y)
        + (0.05f + 0.14f * v * d34 * d34 + 0.3f * odd) * bow
        + 0.05f * v * cloud
        + 0.045f * (0.45f + 0.55f * ownRough) * fine;

    float drag = br_bn(me, 26u, x + float2(0.0f, 0.03f * (br_draw(me, 35u) - 0.5f) * x.x), float2(5.0f, 0.42f), 4, 0.6f, U);
    faceVal += 0.022f * ownRough * drag * fr_smooth(-0.3f, 0.6f, bow + cloud);

    float whereT = fr_smooth(-0.55f, 0.25f, br_bn(me, 36u, x, float2(6.0f, 3.0f), 3, 0.5f, U) + 1.6f * (br_draw(me, 37u) - 0.35f) * v);
    float tear = p.Torn * whereT * lerp(1.0f, ownRough, 0.6f);
    float scab = 0.0f;
    if (tear > 0.0f)
    {
        float2 warp = float2(0.40f, 0.30f) * float2(
            br_bn(me, 38u, x, float2(0.9f, 0.9f), 5, 0.65f, U),
            br_bn(me, 39u, x, float2(0.9f, 0.9f), 5, 0.65f, U));
        float2 along = float2(3.6f, 1.5f) * (0.7f + 0.6f * br_draw(me, 49u));
        float t1 = 2.0f * br_bn(me, 40u, x + warp, along, 5, 0.55f, U);
        float t2 = 1.8f * br_bn(me, 41u, x + warp, 0.38f * along, 4, 0.6f, U);
        float s1 = floor(t1) + fr_smooth(0.0f, 0.22f, t1 - floor(t1)) - 0.35f * (t1 - floor(t1));
        float s2 = floor(t2) + fr_smooth(0.0f, 0.3f, t2 - floor(t2)) - 0.35f * (t2 - floor(t2));
        scab = 0.17f * s1 + 0.06f * s2;
        faceVal += tear * scab;
    }

    float fold = 0.0f;
    if (p.Creased > 0.0f)
    {
        float f = br_bn(me, 42u, float2(x.x, 1.5f * x.y + 0.5f * x.x * (br_draw(me, 43u) - 0.5f)), float2(4.5f, 1.8f), 4, 0.5f, U);
        for (int k = 0; k < 3; k++)
        {
            float lap = f - 0.42f + 0.36f * float(k) + 0.03f * fine;
            float open = fr_smooth(
                0.05f,
                0.4f,
                br_bn(me, 44u + uint(k), x, float2(3.2f, 2.0f), 3, 0.5f, U)
                + 0.9f * (p.Creased - 0.55f)
                + 0.5f * v * (br_draw(me, 47u + uint(k)) - 0.5f));
            float lip = open * fr_smooth(-0.03f, 0.0f, lap);
            faceVal -= lip * exp(-max(lap, 0.0f) / 0.14f) * (0.12f + 0.22f * br_draw(me, 51u + uint(k))) * min(ownRough, 1.8f);
            fold = max(fold, lip * (1.0f - fr_smooth(0.01f, 0.07f, lap)));
        }
    }

    float d54 = br_draw(me, 54u);
    float pitted = p.Pits * lerp(0.35f, 2.4f * pow(max(d54, 0.0f), 2.5f) + 0.1f, v);
    float rag = br_bn(me, 55u, x, float2(0.35f, 0.35f), 5, 0.65f, U);
    float grit = br_bn(me, 59u, x, float2(0.4f, 0.4f), 5, 0.75f, U);
    float ragged = br_bn(me, 22u, x, float2(1.2f, 1.2f), 5, 0.6f, U);
    float herd = clamp(0.55f + 1.5f * br_bn(me, 24u, x, float2(5.0f, 3.5f), 2, 0.5f, U), 0.05f, 1.6f);
    float2 wob = x + float2(0.09f, 0.07f) * (float2(rag, grit) + 1.4f * ragged);
    float2 bowl = max(br_bowls(me, 56u, wob, 0.55f, 0.8f * pitted * herd, U), br_bowls(me, 48u, wob, 0.20f, 1.1f * pitted * herd, U));
    float pit = bowl.y;
    faceVal -= bowl.x;

    float rock = br_scoop(me, 58u, x, float2(1.5f, 1.0f));
    float cut = 9.0f;
    float damage = p.Chips * lerp(0.45f, 0.12f + 2.3f * hurt, v);
    for (uint k2 = 0u; k2 < 7u; k2++)
    {
        uint key = hash_seed(me, 100u + k2);
        if (br_draw(key, 0u) >= 0.85f * damage)
        {
            continue;
        }
        float big = br_draw(key, 1u);
        float r = min((0.18f + 0.5f * big + 2.2f * pow(max(big, 0.0f), 9.0f)) * (0.35f + 0.9f * min(damage, 1.6f)), 0.65f * min(hw.x, hw.y));
        float2 m = float2(sign(br_draw(key, 2u) - 0.5f), sign(br_draw(key, 3u) - 0.5f));
        if (k2 >= 2u)
        {
            if (br_draw(key, 4u) * (hw.x + hw.y) < hw.x)
            {
                m.x = 2.0f * br_draw(key, 5u) - 1.0f;
            }
            else
            {
                m.y = 2.0f * br_draw(key, 5u) - 1.0f;
            }
        }
        float2 d = l - m * hw;
        float2 stretch = (abs(m.x) == 1.0f && abs(m.y) < 1.0f) ? float2(1.0f, 0.62f) : float2(0.62f, 1.0f);
        float2 ray = d * stretch;
        float2 maskDir = (k2 >= 2u)
            ? float2(step(0.999f, abs(m.x)), step(0.999f, abs(m.y)))
            : float2(1.0f, 1.0f);
        float flat = dot(ray, -normalize(m * maskDir + float2(0.5f * (br_draw(key, 7u) - 0.5f), 0.5f * (br_draw(key, 8u) - 0.5f))));
        float far = max(length(ray) - 1.35f * r, lerp(length(ray), flat * 1.25f, 0.35f + 0.6f * br_draw(key, 9u)) - r)
            + 0.28f * min(r, 1.0f) * ragged;
        cut = min(cut, max(0.08f + (0.35f + 0.45f * br_draw(key, 6u)) * far, -0.30f - 0.6f * br_draw(key, 10u)));
    }

    float blown = 0.0f;
    if (br_draw(me, 60u) < p.Spalled)
    {
        blown = fr_smooth(0.0f, 0.06f, br_bn(me, 61u, x, float2(8.0f, 4.5f), 6, 0.58f, U) + 1.2f * br_draw(me, 62u) - 0.62f);
        faceVal -= blown * (0.25f + 0.5f * br_draw(me, 63u) * fr_smooth(0.0f, 1.2f, side) + 0.28f * rock + 0.07f * grit);
    }
    float broken = 0.8f * blown;
    float lost = 0.0f;
    if (cut < 3.0f)
    {
        float floorVal = back + cut + 0.36f * (rock - 0.45f) + 0.05f * grit;
        lost = fr_smooth(0.0f, 0.12f, faceVal - floorVal);
        broken = max(broken, fr_smooth(0.0f, 0.05f, faceVal - floorVal));
        faceVal = min(faceVal, floorVal);
    }

    float soft = (0.20f + 0.16f * fr_smooth(-0.3f, 0.6f, br_bn(me, 64u, x, float2(3.0f, 3.0f), 2, 0.5f, U)) + 0.9f * p.Worn)
        * lerp(1.0f, 0.6f + 0.8f * br_draw(me, 65u), v);
    float z = 1.0f - clamp(side / soft, 0.0f, 1.0f);
    faceVal -= soft * (1.0f - sqrt(max(1.0f - z * z, 0.0f)));
    float height = max(faceVal + 1.6f * min(side, 0.0f), -3.0f);

    float2 qNorm = x / hl;
    float ax = abs(qNorm.x + 0.35f * (br_draw(me, 70u) - 0.5f));
    float ay = abs(qNorm.y + 0.5f * (br_draw(me, 71u) - 0.5f));
    float sumCubes = ax * ax * ax + ay * ay * ay;
    float farVal = (sumCubes > 0.0f) ? pow(sumCubes, 1.0f / 3.0f) : 0.0f;
    float edgeC = 0.30f + 0.55f * br_draw(me, 72u);
    float mottle = br_bn(me, 83u, x + 0.5f * float2(rag, ragged), float2(3.0f, 1.7f), 6, 0.66f, U);
    float core = (1.0f - fr_smooth(edgeC - 0.22f, edgeC + 0.16f, farVal + 0.26f * cloud + 0.34f * mottle + 0.10f * grit))
        * fr_smooth(0.20f, 0.8f, br_draw(me, 73u));
    float band = 0.0f;
    float one = 1.7f * (br_draw(me, 74u) - 0.5f);
    float wide = 0.10f + 0.32f * br_draw(me, 75u);
    float rim = 0.03f + 0.10f * br_draw(me, 76u);
    if (br_draw(me, 77u) < 0.55f)
    {
        band = (1.0f - fr_smooth(wide - rim, wide + rim, abs(qNorm.x - one + 0.05f * cloud + 0.05f * mottle)))
            * (0.4f + 0.6f * br_draw(me, 78u)) * (0.75f + 0.35f * cloud);
    }
    float d79 = br_draw(me, 79u);
    float iron = d79 * d79;
    float flock = fr_smooth(-0.5f, 0.5f, br_bn(me, 80u, x, float2(4.0f, 2.5f), 3, 0.5f, U));
    float2 run = x + 0.55f * float2(rag + 0.8f * ragged, 0.8f * rag);
    float spots = max(
        br_blots(me, 81u, run, 0.9f, p.Spots * (0.35f + 0.9f * iron) * (0.4f + core) * (0.3f + flock), 0.9f * grit, U),
        br_blots(me, 82u, run, 0.22f, p.Spots * (0.35f + 0.9f * iron), 0.8f * grit, U));
    float speck = 0.5f + 0.5f * (br_blots(me, 84u, x, 0.13f, 0.5f, rag, U) - br_blots(me, 85u, x, 0.16f, 0.45f, rag, U)) + 0.10f * fine;
    float patchVal = 0.5f + 0.5f * clamp(1.7f * mottle + 0.35f * fine * abs(mottle), -1.0f, 1.0f);
    float shade = (1.0f + 0.10f * cloud + 0.05f * drag + 0.16f * fine + 0.06f * rag + 0.10f * grit * broken)
        * (1.0f - 0.35f * pit) * (1.0f - 0.40f * fold) * (1.0f + 0.5f * clamp(tear * scab, -0.25f, 0.15f));

    outDst[pos] = float4(height, side, shade, broken);
    outMore[pos] = float4(core, clamp(band, 0.0f, 1.0f), spots, max(pit, fold));
    outGrain[pos] = float4(patchVal, clamp(speck, 0.0f, 1.0f), tear * scab, lost);
    outNumber[pos] = uint4(b.id, 0u, 0u, 0u);
}

[numthreads(8, 8, 1)]
void Mask(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaBricksParams p = paramsBuf.Load<PatinaBricksParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];
    int2 pos = int2(gid.xy);
    float4 a = srcTex.Load(int3(pos, 0));
    float U = p.Size / 7.0f;
    outDst[pos] = float4(clamp(a.g * U + 0.5f, 0.0f, 1.0f), max(a.r, -0.6f), 0.0f, 0.0f);
}

float2 br_sand_at(uint key, float2 uv, int n, float W)
{
    float seen = clamp(1.6f - 2.0f * float(n) / W, 0.0f, 1.0f);
    if (seen <= 0.0f)
    {
        return float2(0.0f, 0.5f);
    }
    float2 x = uv * float(n);
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float top = -1.0f;
    float own = 0.5f;
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            uint h = hash2(key, uint(wrap_coord(i.x + gx, n)), uint(wrap_coord(i.y + gy, n)));
            float2 d = f - float2(float(gx) + u01(hash2(h, 0u, 0u)), float(gy) + u01(hash2(h, 1u, 0u)));
            float big = u01(hash2(h, 2u, 0u));
            float z = 0.35f + 0.65f * big - dot(d, d) * (2.6f - 1.4f * big);
            if (z > top)
            {
                top = z;
                own = u01(hash2(h, 3u, 0u));
            }
        }
    }
    return float2(seen * (max(top, -0.2f) - 0.45f), lerp(0.5f, own, seen));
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
    PatinaBricksParams p = paramsBuf.Load<PatinaBricksParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> moreTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> grainTex = ResourceDescriptorHeap[gRoot.InputSrv2];
    Texture2D<uint4> numberTex = ResourceDescriptorHeap[gRoot.InputSrv3];
    Texture2D<float4> wideTex = ResourceDescriptorHeap[gRoot.InputSrv4];
    Texture2D<float4> tightTex = ResourceDescriptorHeap[gRoot.InputSrv5];

    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outId = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<uint4> outPiece = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outBrick = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outTone = ResourceDescriptorHeap[gRoot.OutputUav4];
    RWTexture2D<float4> outCore = ResourceDescriptorHeap[gRoot.OutputUav5];
    RWTexture2D<float4> outBand = ResourceDescriptorHeap[gRoot.OutputUav6];
    RWTexture2D<float4> outSpots = ResourceDescriptorHeap[gRoot.OutputUav7];
    RWTexture2D<float4> outHoles = ResourceDescriptorHeap[gRoot.OutputUav8];
    RWTexture2D<float4> outChip = ResourceDescriptorHeap[gRoot.OutputUav9];
    RWTexture2D<float4> outFilm = ResourceDescriptorHeap[gRoot.OutputUav10];
    RWTexture2D<float4> outMottle = ResourceDescriptorHeap[gRoot.OutputUav11];
    RWTexture2D<float4> outSpeck = ResourceDescriptorHeap[gRoot.OutputUav12];

    int2 pos = int2(gid.xy);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    float U = p.Size / 7.0f;
    uint s = hash_seed(hash_seed(ctx.Seed, p.Seed), 31u);
    float4 a = srcTex.Load(int3(pos, 0));
    float4 m = moreTex.Load(int3(pos, 0));
    float4 g = grainTex.Load(int3(pos, 0));
    float4 w = wideTex.Load(int3(pos, 0));
    float4 t = tightTex.Load(int3(pos, 0));
    int f = p.F;

    float area = fr_noise(hash_seed(s, 10u), uv, max(f / 7, 1), 3, 0.6f, W);
    float slow = fr_noise(hash_seed(s, 1u), uv, max(f / 2, 2), 3, 0.5f, W);
    float mid = fr_noise(hash_seed(s, 2u), uv, f * 2, 5, 0.6f, W);
    float lump = fr_noise(hash_seed(s, 3u), uv, f * 9, 6, 0.75f, W);
    float2 g1 = br_sand_at(hash_seed(s, 4u), uv, f * 46, W);
    float2 g2 = br_sand_at(hash_seed(s, 9u), uv, f * 95, W);
    float bare = fr_smooth(-0.25f, 0.45f, slow + mid + 0.6f * lump);
    float sand = (0.012f + 0.05f * bare) * g1.x + 0.03f * g2.x + 0.11f * lump;
    float2 hole = dt_holes(hash_seed(s, 5u), uv, f * 11, 0.03f + 0.25f * p.Aged, W);

    float outVal = max(-a.g, 0.0f);
    float sink = fr_smooth(-0.25f, 0.55f, outVal + 0.10f * mid);
    float lip = clamp(2.0f * w.r, 0.0f, 1.0f);
    float bed = -p.Recess * lerp(0.45f, 1.0f, sink)
        - (1.0f - lip * lip) * (0.08f + 0.45f * p.Hollow)
        + (0.15f + 0.35f * p.Aged) * (slow + 0.5f * area)
        + (0.10f + 0.35f * p.Aged) * mid
        + sand;

    float over = fr_smooth(
        0.62f - 0.75f * p.Smear,
        0.80f - 0.60f * p.Smear,
        0.5f + 0.8f * fr_noise(hash_seed(s, 6u), uv, f, 6, 0.6f, W) + 0.35f * mid + 0.7f * area);
    float reach = 1.0f - fr_smooth(0.0f, 0.30f + 2.6f * p.Smear, max(a.g, 0.0f) + (0.25f + 1.2f * p.Smear) * (mid + 0.5f * lump));
    float skim = over * reach * step(0.001f, p.Smear);
    bed = lerp(bed, max(bed, t.g + 0.10f * skim + 0.8f * sand), skim * step(-0.4f, a.g));
    bed -= 3.0f * fr_smooth(0.05f, 0.6f + 0.4f * a.a, a.g + 0.15f * mid) * (1.0f - fr_smooth(0.0f, 0.4f, skim)) * (1.0f - g.a);

    float k = 0.7f / U + 0.05f;
    float stone = fr_smooth(-k, k, a.r - bed) * (1.0f - fr_smooth(0.35f, 0.7f, outVal));
    bed -= 0.45f * hole.x;

    float looseArg = (a.g + 0.05f) / max(0.06f, 0.8f / U);
    float loose = fr_smooth(0.22f, 0.34f, fr_noise(hash_seed(s, 7u), uv, f, 4, 0.55f, W) + 0.30f * p.Aged - 0.12f)
        * exp(-(looseArg * looseArg))
        * (1.0f - skim);
    bed -= 0.35f * loose;

    float soft = 0.10f;
    float q = max(soft - abs(a.r - bed), 0.0f) / soft;
    float height = max(a.r, bed) + 0.25f * soft * q * q;
    float hollow = clamp(0.55f * (a.r - t.g) + 0.22f * (a.r - w.g), -0.30f, 0.16f) * fr_smooth(0.0f, 0.5f, a.g);
    float clay = clamp(a.b * (1.0f + hollow) - 0.5f + 0.10f * area, 0.0f, 1.0f);
    float rim = exp(-outVal / 0.22f) * (1.0f - skim);
    float lime = clamp(
        0.5f + 0.10f * area + 0.10f * slow + 0.16f * mid + 0.20f * lump
        + (0.04f + 0.12f * bare) * g1.x
        + 0.10f * (g1.y - 0.5f) * (0.3f + bare)
        + 0.07f * (g2.y - 0.5f)
        + 0.06f * g2.x
        - 0.13f * hole.y
        - 0.4f * loose
        - 0.10f * rim,
        0.0f,
        1.0f);
    float nearDist = exp(-max(a.g, 0.0f) / (0.30f + 1.2f * p.Smear));
    float field = -0.02f + 0.45f * p.Smear + 0.12f * p.Aged
        + 0.85f * fr_noise(hash_seed(s, 8u), uv, f, 9, 0.72f, W)
        + 0.35f * area + (0.30f + 0.35f * p.Smear) * nearDist + 0.34f * m.a - 1.8f * hollow;
    float film = clamp(0.85f * fr_smooth(0.44f, 0.60f, field) + 0.15f * fr_smooth(0.1f, 0.7f, field), 0.0f, 1.0f);
    uint id = numberTex.Load(int3(pos, 0)).r;

    outHeight[pos] = gray4(height / 7.0f);
    outId[pos] = uint4((stone > 0.5f) ? id : 0u, 0u, 0u, 0u);
    outPiece[pos] = uint4(id, 0u, 0u, 0u);
    outBrick[pos] = gray4(stone);
    outTone[pos] = gray4(lerp(lime, clay, stone));
    outCore[pos] = gray4(m.r);
    outBand[pos] = gray4(m.g);
    outSpots[pos] = gray4(m.b);
    outHoles[pos] = gray4(lerp(max(hole.y, clamp(loose, 0.0f, 1.0f)), m.a, stone));
    outChip[pos] = gray4(a.a * stone);
    outFilm[pos] = gray4(film);
    outMottle[pos] = gray4(lerp(clamp(0.5f + 0.8f * mid, 0.0f, 1.0f), g.r, stone));
    outSpeck[pos] = gray4(lerp(g1.y, g.g, stone));
}
