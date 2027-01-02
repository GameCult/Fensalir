// SM 6.6 Patina crack_open kernels: CrackSeed, CrackBend, CrackOpen.
// Mirrors patina/tex/wgsl/filter/{crack_seed,crack_bend,crack_open}.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaCrackOpenParams
{
    float WidthTexels;
    float ReachTexels;
    float CrumbTexels;
    float Web;
    float Crooked;
    float Rough;
    float SFar;
    uint Seed;
    uint HasWhere;
    uint ConstFlags; // bit0=line, bit1=where
    float ConstLine;
    float ConstWhere;
};

[numthreads(8, 8, 1)]
void CrackSeed(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaCrackOpenParams p = paramsBuf.Load<PatinaCrackOpenParams>(gRoot.ParamsByteOffset);

    RWTexture2D<float4> outWide = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav1];

    int2 pos = int2(gid.xy);
    int2 n = int2(ctx.Size);

    if ((p.ConstFlags & 1u) != 0u)
    {
        float topC = clamp(p.ConstLine, 0.0f, 1.0f);
        float vC = p.ConstLine;
        bool isSeedC = (vC >= 0.08f && vC >= 0.5f * topC);
        outWide[pos] = gray4(topC);
        outDst[pos] = float4(isSeedC ? float2(pos) : float2(-1.0f, -1.0f), 0.0f, 0.0f);
        return;
    }

    Texture2D<float4> lineTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    float top = 0.0f;
    for (int dy = -2; dy <= 2; dy++)
    {
        for (int dx = -2; dx <= 2; dx++)
        {
            top = max(top, load_wrapped(lineTex, pos + int2(dx, dy), n).r);
        }
    }
    top = clamp(top, 0.0f, 1.0f);
    float v = lineTex.Load(int3(pos, 0)).r;
    bool isSeed = (v >= 0.08f && v >= 0.5f * top);
    outWide[pos] = gray4(top);
    outDst[pos] = float4(isSeed ? float2(pos) : float2(-1.0f, -1.0f), 0.0f, 0.0f);
}

float cb_end(Texture2D<float4> farTex, int2 s, int2 n, float sFar)
{
    float2 g = 0.5f * float2(
        load_wrapped(farTex, s + int2(1, 0), n).r - load_wrapped(farTex, s - int2(1, 0), n).r,
        load_wrapped(farTex, s + int2(0, 1), n).r - load_wrapped(farTex, s - int2(0, 1), n).r);
    return clamp(1.25f - 1.6f * length(g) * sFar / max(farTex.Load(int3(s, 0)).r, 1e-6f), 0.0f, 1.0f);
}

[numthreads(8, 8, 1)]
void CrackBend(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaCrackOpenParams p = paramsBuf.Load<PatinaCrackOpenParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> seedsTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> wideTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> farTex = ResourceDescriptorHeap[gRoot.InputSrv2];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];

    int2 n = int2(ctx.Size);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    uint key = hash_seed(ctx.Seed, p.Seed);
    float2 bend = W * 0.085f * p.Crooked * float2(
        fr_noise(hash_seed(key, 1u), uv, 16, 9, 0.54f, W),
        fr_noise(hash_seed(key, 2u), uv, 16, 9, 0.54f, W));
    float2 q = float2(gid.xy) + 0.5f + bend;
    int2 i = int2(floor(q));
    float2 c = load_wrapped(seedsTex, i, n).xy;
    float2 o = float2(1e4f, 0.0f);
    if (c.x >= 0.0f)
    {
        int2 home = wrap_coord2(i, n);
        int2 s = int2(c);
        float2 v = float2(float(wrap_delta(s.x - home.x, n.x)), float(wrap_delta_y(s.y - home.y, n.y))) - (q - float2(i) - 0.5f);
        o = float2(length(v), wideTex.Load(int3(s, 0)).r * cb_end(farTex, s, n, p.SFar));
    }
    outDst[int2(gid.xy)] = float4(o, 0.0f, 0.0f);
}

float2 co_point(uint key, int2 c, int n)
{
    uint h = hash2(key, uint(wrap_coord(c.x, n)), uint(wrap_coord(c.y, n)));
    return float2(c) + 0.5f + 0.86f * (float2(u01(h), u01(lowbias32(h))) - 0.5f);
}

float3 co_net(uint key, float2 x, int n, float share)
{
    int2 c = int2(floor(x));
    float best = 1e9f;
    int2 mine = int2(0, 0);
    float2 at = float2(0.0f, 0.0f);
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            float2 q = co_point(key, c + int2(gx, gy), n);
            float d = dot(q - x, q - x);
            if (d < best)
            {
                best = d;
                at = q;
                mine = c + int2(gx, gy);
            }
        }
    }
    uint a = uint(wrap_coord(mine.y, n) * n + wrap_coord(mine.x, n));
    float3 o = float3(9.0f, 0.0f, float(a));
    for (int gy2 = -2; gy2 <= 2; gy2++)
    {
        for (int gx2 = -2; gx2 <= 2; gx2++)
        {
            if (gx2 == 0 && gy2 == 0)
            {
                continue;
            }
            int2 k = mine + int2(gx2, gy2);
            float2 q = co_point(key, k, n);
            float2 e = q - at;
            float d = dot(0.5f * (at + q) - x, e) / max(length(e), 1e-6f);
            if (d >= o.x)
            {
                continue;
            }
            uint b = uint(wrap_coord(k.y, n) * n + wrap_coord(k.x, n));
            float u = u01(hash3(key, min(a, b), max(a, b), 7u));
            if (u < share)
            {
                o.x = d;
                o.y = u / share;
            }
        }
    }
    return o;
}

float co_crumb(Texture2D<float4> bentTex, uint2 size, uint key, float2 uv, float sizeTexels, float eager, float widthTexels, float W)
{
    int n = clamp(int(W / sizeTexels + 0.5f), 4, 2048);
    float2 x = uv * float(n) + 0.55f * float2(
        fr_noise(hash_seed(key, 1u), uv, n, 6, 0.65f, W),
        fr_noise(hash_seed(key, 2u), uv, n, 6, 0.65f, W));
    int2 c = int2(floor(x));
    float best = 1e9f;
    float2 at = float2(0.0f, 0.0f);
    uint own = 0u;
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            float2 q = co_point(key, c + int2(gx, gy), n);
            float d = dot(q - x, q - x);
            if (d < best)
            {
                best = d;
                at = q;
                own = hash3(key, uint(wrap_coord(c.x + gx, n)), uint(wrap_coord(c.y + gy, n)), 3u);
            }
        }
    }
    float2 near = load_wrapped(bentTex, int2(floor(at / float(n) * float2(size))), int2(size)).xy;
    float u = u01(own);
    float far = sizeTexels * near.y * (0.15f + 1.9f * eager * u * u);
    if (near.x - 0.5f - 0.5f * widthTexels * near.y >= far)
    {
        return 0.0f;
    }
    float a = 6.2831853f * u01(hash2(own, 1u, 0u));
    float slant = cos(a) * (x.x - at.x) + sin(a) * (x.y - at.y);
    return clamp(0.25f + 0.55f * u01(hash2(own, 2u, 0u)) + 0.7f * slant, 0.08f, 1.0f);
}

float co_line(float d, float hw)
{
    return clamp(max(hw, 0.5f) + 0.5f - d, 0.0f, 1.0f) * clamp(2.0f * hw, 0.0f, 1.0f);
}

[numthreads(8, 8, 1)]
void CrackOpen(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaCrackOpenParams p = paramsBuf.Load<PatinaCrackOpenParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> bentTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    RWTexture2D<float4> outOpen = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outChip = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outGone = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outDist = ResourceDescriptorHeap[gRoot.OutputUav4];

    int2 pos = int2(gid.xy);
    int2 n = int2(ctx.Size);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    uint key = hash_seed(ctx.Seed, p.Seed);
    float k = 2.0f * p.Rough;
    float2 a = bentTex.Load(int3(pos, 0)).xy;

    float2 g = 0.5f * float2(
        load_wrapped(bentTex, pos + int2(1, 0), n).x - load_wrapped(bentTex, pos - int2(1, 0), n).x,
        load_wrapped(bentTex, pos + int2(0, 1), n).x - load_wrapped(bentTex, pos - int2(0, 1), n).x);
    float d0 = max(a.x - 0.5f, 0.0f) / (1.0f + (clamp(length(g), 0.4f, 2.0f) - 1.0f) * clamp(2.0f - a.x / (2.0f * p.WidthTexels + 2.0f), 0.0f, 1.0f));
    float gape = max(1.0f + 2.6f * k * fr_noise(hash_seed(key, 3u), uv, clamp(int(0.06f * W / max(p.WidthTexels, 1.0f)), 6, 256), 6, 0.7f, W), 0.12f);
    float hw = 0.5f * p.WidthTexels * a.y * gape;
    float open = co_line(d0, hw);
    float deep = open * clamp(0.35f + 0.65f * (hw + 0.5f - d0) / max(0.35f * p.WidthTexels, 0.5f), 0.0f, 1.0f);
    float worn = fr_noise(hash_seed(key, 4u), uv, 24, 5, 0.65f, W);
    float chip = 0.0f;
    if (p.CrumbTexels > 0.5f && k > 0.0f && a.y > 0.0f)
    {
        float eager = k * max(0.4f + 1.6f * worn, 0.0f);
        chip = max(
            co_crumb(bentTex, ctx.Size, hash_seed(key, 7u), uv, p.CrumbTexels, eager, p.WidthTexels, W),
            0.6f * co_crumb(bentTex, ctx.Size, hash_seed(key, 8u), uv, max(0.4f * p.CrumbTexels, 1.0f), eager, p.WidthTexels, W));
    }

    float dist = d0 - hw;
    float tired = p.Web;
    if (p.HasWhere == 1u)
    {
        float wVal = p.ConstWhere;
        if ((p.ConstFlags & 2u) == 0u)
        {
            Texture2D<float4> whereTex = ResourceDescriptorHeap[gRoot.InputSrv1];
            wVal = whereTex.Load(int3(pos, 0)).r;
        }
        tired = tired * clamp(wVal, 0.0f, 1.0f);
    }

    if (tired > 0.0f)
    {
        int n1 = clamp(int(0.62f * W / p.ReachTexels + 0.5f), 3, 128);
        int n2 = 3 * n1;
        float far = a.x / p.ReachTexels;
        float gate = clamp(1.15f - far * (2.0f - 1.1f * tired) + 1.5f * worn - 0.9f * (1.0f - tired), 0.0f, 1.0f);
        float2 kink = float2(
            fr_noise(hash_seed(key, 9u), uv, 2 * n1, 7, 0.52f, W),
            fr_noise(hash_seed(key, 10u), uv, 2 * n1, 7, 0.52f, W)) * (0.18f + 0.54f * p.Crooked);
        float3 one = co_net(hash_seed(key, 11u), uv * float(n1) + kink, n1, 0.62f);
        float3 two = co_net(hash_seed(hash_seed(key, 12u), uint(one.z)), uv * float(n2) + 2.2f * kink, n2, 0.15f + 0.4f * tired);
        float w1 = 0.5f * p.WidthTexels * (0.35f + 0.75f * one.y) * gate * gape;
        float w2 = 0.5f * p.WidthTexels * (0.25f + 0.50f * two.y) * clamp(1.6f * gate - 0.6f, 0.0f, 1.0f) * gape;
        float d1 = one.x * W / float(n1);
        float d2 = two.x * W / float(n2);
        float side = max(co_line(d1, w1), co_line(d2, w2));
        open = max(open, side);
        deep = max(deep, 0.6f * side);
        dist = min(dist, min(d1, d2) + 0.5f * p.ReachTexels * (1.0f - gate) / max(gate, 1e-3f));
    }

    dist = max(dist, 0.0f);
    float edge = p.CrumbTexels + p.WidthTexels;
    float loose = clamp((0.95f * exp(-dist / (0.7f * edge + 0.5f)) + 0.45f * exp(-dist / (3.0f * edge + 0.5f)) * clamp(0.3f + 3.0f * worn, 0.0f, 1.0f)) * min(k, 1.5f), 0.0f, 1.0f)
                * clamp(a.y * 4.0f, 0.0f, 1.0f);
    float grit = fr_noise(hash_seed(key, 13u), uv, clamp(int(W / max(p.CrumbTexels, 4.0f)), 4, 512), 7, 0.75f, W);
    float top = 0.85f - 0.04f * exp(-dist / (0.6f * edge + 0.5f));
    float bed = top - 0.28f * chip * (0.8f + 1.2f * k * grit);
    float bottom = clamp(0.10f + 0.5f * k * grit, 0.0f, 0.4f);

    outOpen[pos] = gray4(open);
    outChip[pos] = gray4(chip);
    outGone[pos] = gray4(max(min(2.5f * open, 1.0f), 0.5f * loose));
    outHeight[pos] = gray4(clamp(bed + (min(bottom, bed) - bed) * deep, 0.0f, 1.0f));
    outDist[pos] = gray4(clamp(dist / W, 0.0f, 0.5f));
}
