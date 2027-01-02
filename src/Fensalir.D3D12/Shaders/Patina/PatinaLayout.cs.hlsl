// SM 6.6 Patina layout kernel.
// Mirrors patina/tex/wgsl/pattern/layout.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaLayoutParams
{
    float RimTexels;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

static const float LAYOUT_CAP = 0.93f;
static const float LAYOUT_CAP0 = 0.36755952f;

struct LayoutHit
{
    float d;
    float across;
    float2 uv;
    float piece;
};

LayoutHit ly_box(float4 b, float2 P)
{
    float far = max(max(b.x - P.x, P.x - b.z), max(b.y - P.y, P.y - b.w));
    float2 size = b.zw - b.xy;
    float2 uv = (P - b.xy) / max(size, float2(1e-3f, 1e-3f));
    if (size.x < size.y)
    {
        uv = uv.yx;
    }
    LayoutHit hit;
    hit.d = far;
    hit.across = uv.y * 2.0f - 1.0f;
    hit.uv = uv;
    hit.piece = 0.0f;
    return hit;
}

LayoutHit ly_segments(StructuredBuffer<float4> table, uint a, uint n, float2 P)
{
    LayoutHit h;
    h.d = 1e9f;
    h.across = 0.0f;
    h.uv = float2(0.0f, 0.0f);
    h.piece = 0.0f;

    for (uint k = 0u; k < n; k += 3u)
    {
        float4 g = table[a + k];
        float4 r = table[a + k + 1u];
        float4 e = table[a + k + 2u];
        float ln = max(length(g.zw - g.xy), 1e-6f);
        float2 t = (g.zw - g.xy) / ln;
        float2 q = P - g.xy;
        float u = dot(q, t);
        float v = -q.x * t.y + q.y * t.x;
        float f = clamp(u / ln, 0.0f, 1.0f);
        float halfW = max(r.x + (r.y - r.x) * f, 1e-6f);
        float d = abs(v) - halfW;
        if (e.z > 0.5f)
        {
            d = max(d, -u);
        }
        else if (u < v * e.x)
        {
            continue;
        }
        if (e.w > 0.5f)
        {
            d = max(d, u - ln);
        }
        else if (u > ln - v * e.y)
        {
            continue;
        }
        if (d < h.d)
        {
            h.d = d;
            h.across = v / halfW;
            h.uv = float2(r.z + (r.w - r.z) * f, 0.5f + 0.5f * v / halfW);
            h.piece = 0.0f;
        }
    }
    return h;
}

LayoutHit ly_poly(StructuredBuffer<float4> table, uint a, uint n, float2 P)
{
    float best = 1e18f;
    bool inside = false;
    float2 lo = float2(1e9f, 1e9f);
    float2 hi = float2(-1e9f, -1e9f);
    for (uint k = 0u; k < n; k++)
    {
        float4 g = table[a + k];
        lo = min(lo, g.xy);
        hi = max(hi, g.xy);
        float2 e = g.zw - g.xy;
        float2 q = P - g.xy;
        float2 o = q - e * clamp(dot(q, e) / max(dot(e, e), 1e-9f), 0.0f, 1.0f);
        best = min(best, dot(o, o));
        if (((P.y >= g.y) != (P.y >= g.w)) && ((e.x * q.y - e.y * q.x > 0.0f) == (g.w > g.y)))
        {
            inside = !inside;
        }
    }
    float2 uv = (P - lo) / max(hi - lo, float2(1e-3f, 1e-3f));
    LayoutHit hit;
    hit.d = sqrt(best) * (inside ? -1.0f : 1.0f);
    hit.across = uv.y * 2.0f - 1.0f;
    hit.uv = uv;
    hit.piece = 0.0f;
    return hit;
}

LayoutHit ly_dots(StructuredBuffer<float4> table, uint a, float2 P)
{
    float4 g = table[a];
    float4 c = table[a + 1u];
    float2 e = g.zw - g.xy;
    float k = floor(clamp(dot(P - g.xy, e) / max(dot(e, e), 1e-9f), 0.0f, 1.0f) * (c.x - 1.0f) + 0.5f);
    float2 q = P - (g.xy + e * (k / max(c.x - 1.0f, 1.0f)));
    float r = length(q);
    float dotR = max(c.y, 1e-6f);
    LayoutHit hit;
    hit.d = r - c.y;
    hit.across = r / dotR;
    hit.uv = 0.5f + 0.5f * q / dotR;
    hit.piece = k;
    return hit;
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
    PatinaLayoutParams p = paramsBuf.Load<PatinaLayoutParams>(gRoot.ParamsByteOffset);

    StructuredBuffer<float4> table = ResourceDescriptorHeap[gRoot.TableSrv];
    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outMask = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<uint4> outId = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outEdge = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outDots = ResourceDescriptorHeap[gRoot.OutputUav4];
    RWTexture2D<float4> outUv = ResourceDescriptorHeap[gRoot.OutputUav5];
    RWTexture2D<float4> outColor = ResourceDescriptorHeap[gRoot.OutputUav6];

    float2 P = float2(gid.xy) + 0.5f;
    float height = 0.0f;
    float mask = 0.0f;
    float edge = 0.0f;
    float dots = 0.0f;
    uint id = 0u;
    float2 uv = float2(0.0f, 0.0f);
    float3 paint = float3(1.0f, 1.0f, 1.0f);
    float rim = max(p.RimTexels, 1.0f);
    uint count = uint(table[0].x);

    for (uint i = 0u; i < count; i++)
    {
        float4 bb = table[4u + 4u * i];
        if (P.x < bb.x - 1.0f || P.y < bb.y - 1.0f || P.x > bb.z + 1.0f || P.y > bb.w + 1.0f)
        {
            continue;
        }
        float4 a = table[1u + 4u * i];
        float4 b = table[2u + 4u * i];
        float4 c = table[3u + 4u * i];
        float2 Q = P - c.zw;
        uint first = uint(a.y);
        LayoutHit h;
        uint kind = uint(a.x);
        if (kind == 0u)
        {
            h = ly_box(table[first], Q);
        }
        else if (kind == 1u)
        {
            h = ly_segments(table, first, uint(a.z), Q);
        }
        else if (kind == 2u)
        {
            h = ly_poly(table, first, uint(a.z), Q);
        }
        else
        {
            h = ly_dots(table, first, Q);
        }

        float cover = clamp(0.5f - h.d, 0.0f, 1.0f);
        if (cover <= 0.0f)
        {
            continue;
        }

        bool cuts = c.x < 0.0f;
        uint rgb = cuts ? 0xffffffu : uint(max(c.x, 0.0f));
        float3 v = float3(float((rgb >> 16u) & 255u), float((rgb >> 8u) & 255u), float(rgb & 255u)) / 255.0f;
        if (cover > 0.02f)
        {
            paint = srgb_to_linear(v);
        }

        float top = (b.y > 0.5f) ? (height + b.x) : b.x;
        if (b.w < 0.5f)
        {
            if (b.z > 0.0f)
            {
                float q = clamp(1.0f + h.d / b.z, 0.0f, 1.0f);
                top -= (top - height) * q * q / 3.0f;
            }
        }
        else
        {
            float q = clamp(abs(h.across), 0.0f, 1.0f);
            float f = sqrt(max(1.0f - q * q, 0.0f));
            if (b.w > 1.5f)
            {
                f = (sqrt(max(1.0f - (LAYOUT_CAP * q) * (LAYOUT_CAP * q), 0.0f)) - LAYOUT_CAP0) / (1.0f - LAYOUT_CAP0);
            }
            top = height + (top - height) * f;
        }

        height += (clamp(top, 0.0f, 1.0f) - height) * cover;
        mask = cuts ? (mask * (1.0f - cover)) : (mask + (1.0f - mask) * cover);
        edge += (clamp(1.0f + h.d / rim, 0.0f, 1.0f) - edge) * cover;
        dots += (c.y - dots) * cover;
        if (cover >= 0.4995f)
        {
            id = cuts ? 0u : (1u + uint(a.w) + uint(h.piece));
            uv = clamp(h.uv, float2(0.0f, 0.0f), float2(1.0f, 1.0f));
        }
    }

    int2 pos = int2(gid.xy);
    outHeight[pos] = gray4(height);
    outMask[pos] = gray4(mask);
    outId[pos] = uint4(id, 0u, 0u, 0u);
    outEdge[pos] = gray4(edge * mask);
    outDots[pos] = gray4(dots);
    outUv[pos] = float4(uv, 0.0f, 0.0f);
    outColor[pos] = float4(paint, 1.0f);
}
