// SM 6.6 Patina worley kernel: periodic cellular noise (f1, f2, id, edge, border).
// Mirrors patina/tex/wgsl/noise/worley.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaWorleyParams
{
    int Scale;
    float Jitter;
    uint Metric;  // 0=euclid, 1=manhattan, 2=chebyshev
    uint Seed;
    int Stretch;
    uint Along;   // 0=y, 1=x
    float Bend;
    uint Pad0;
};

float2 worley_point(uint s, int2 ci, int dx, int dy, int2 f, float jitter)
{
    uint wx = uint(wrap_coord(ci.x + dx, f.x));
    uint wy = uint(wrap_coord(ci.y + dy, f.y));
    uint h = hash2(s, wx, wy);
    float jx = u01(h);
    float jy = u01(lowbias32(h));
    return float2(float(dx) + 0.5f + jitter * (jx - 0.5f),
                  float(dy) + 0.5f + jitter * (jy - 0.5f));
}

float worley_border(uint s, float2 c, int2 f, float jitter, uint metric, float2 axy, bool stretched)
{
    float2 ic = floor(c);
    float2 fr = c - ic;
    int2 ci = int2(ic);
    float f1 = 1e9f;
    float2 p1 = float2(0.0f, 0.0f);
    int k1 = 0;
    for (int dy = -2; dy <= 2; dy++)
    {
        for (int dx = -2; dx <= 2; dx++)
        {
            float2 pt = worley_point(s, ci, dx, dy, f, jitter);
            float d = noise_metric(float2(pt.x - fr.x, pt.y - fr.y), metric);
            if (d < f1)
            {
                f1 = d;
                p1 = pt;
                k1 = (dy + 2) * 5 + (dx + 2);
            }
        }
    }
    float b = 1e9f;
    for (int dy2 = -2; dy2 <= 2; dy2++)
    {
        for (int dx2 = -2; dx2 <= 2; dx2++)
        {
            if ((dy2 + 2) * 5 + (dx2 + 2) == k1)
            {
                continue;
            }
            float2 pt = worley_point(s, ci, dx2, dy2, f, jitter);
            float2 e = float2(pt.x - p1.x, pt.y - p1.y);
            float l = sqrt(e.x * e.x + e.y * e.y);
            if (l < 1e-6f)
            {
                continue;
            }
            float ls = l;
            if (stretched)
            {
                float2 se = float2(e.x * axy.x, e.y * axy.y);
                ls = sqrt(se.x * se.x + se.y * se.y);
            }
            float2 m = float2(0.5f * (p1.x + pt.x) - fr.x, 0.5f * (p1.y + pt.y) - fr.y);
            float t = (m.x * e.x + m.y * e.y) / ls;
            b = min(b, t);
        }
    }
    return clamp(b, 0.0f, 1.0f);
}

float3 worley_at2(uint s, float2 c, int2 f, float jitter, uint metric)
{
    float2 ic = floor(c);
    float2 fr = c - ic;
    int2 ci = int2(ic);
    float f1 = 1e9f;
    float f2 = 1e9f;
    float cellId = 0.0f;
    for (int dy = -2; dy <= 2; dy++)
    {
        for (int dx = -2; dx <= 2; dx++)
        {
            uint wx = uint(wrap_coord(ci.x + dx, f.x));
            uint wy = uint(wrap_coord(ci.y + dy, f.y));
            uint h = hash2(s, wx, wy);
            float jx = u01(h);
            float jy = u01(lowbias32(h));
            float px = float(dx) + 0.5f + jitter * (jx - 0.5f);
            float py = float(dy) + 0.5f + jitter * (jy - 0.5f);
            float d = noise_metric(float2(px - fr.x, py - fr.y), metric);
            if (d < f1)
            {
                f2 = f1;
                f1 = d;
                cellId = u01(hash3(s, wx, wy, 0x1du));
            }
            else if (d < f2)
            {
                f2 = d;
            }
        }
    }
    return float3(f1, f2, cellId);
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
    PatinaWorleyParams p = paramsBuf.Load<PatinaWorleyParams>(gRoot.ParamsByteOffset);

    int f = p.Scale;
    uint s = hash_seed(ctx.Seed, p.Seed);
    float2 o = noise_lattice_offset(s);
    int nAlong = max(1, int(round(float(f) / float(max(p.Stretch, 1)))));
    int2 fv = int2(f, f);
    float2 axy = float2(1.0f, 1.0f);
    if (p.Along == 0u)
    {
        fv.y = nAlong;
    }
    else
    {
        fv.x = nAlong;
    }
    bool stretched = (fv.x != fv.y);
    if (stretched)
    {
        float inv = 1.0f / (float(max(fv.x, fv.y)) / float(min(fv.x, fv.y)));
        if (fv.y < fv.x)
        {
            axy.y = inv;
        }
        else
        {
            axy.x = inv;
        }
    }

    float2 c = float2(
        (float(gid.x) + 0.5f) * float(fv.x) / float(ctx.Size.x) + o.x,
        (float(gid.y) + 0.5f) * float(fv.y) / float(ctx.Size.y) + o.y);

    if (p.Bend > 0.0f)
    {
        float2 uv = texel_uv(gid.xy, ctx.Size);
        float W = float(ctx.Size.x);
        float2 d = 0.9f * p.Bend * float2(
            fr_noise(hash_seed(s, 61u), uv, f, 7, 0.55f, W),
            fr_noise(hash_seed(s, 62u), uv, f, 7, 0.55f, W));
        c = c + d * float2(fv) / float(f);
    }

    float3 r = stretched
        ? worley_at2(s, c, fv, p.Jitter, p.Metric)
        : noise_worley_at(s, c, f, p.Jitter, p.Metric);

    int2 pos = int2(gid.xy);
    RWTexture2D<float4> outF1 = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outF2 = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outId = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outEdge = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outBorder = ResourceDescriptorHeap[gRoot.OutputUav4];

    outF1[pos] = gray4(r.x);
    outF2[pos] = gray4(r.y);
    outId[pos] = gray4(r.z);
    outEdge[pos] = gray4(r.y - r.x);
    outBorder[pos] = gray4(worley_border(s, c, fv, p.Jitter, p.Metric, axy, stretched));
}
