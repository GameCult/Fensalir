// SM 6.6 Patina grain helper library for colonies.
// Mirrors patina/tex/wgsl/lib/grain.wgsl.

#ifndef FENSALIR_PATINA_GRAIN_HLSL
#define FENSALIR_PATINA_GRAIN_HLSL

#include "PatinaCommon.hlsl"

float2 gr_bend(uint key, float2 uv, int n, float k, float W)
{
    return 0.55f * k * float2(
        fr_noise(hash_seed(key, 61u), uv, n, 8, 0.6f, W),
        fr_noise(hash_seed(key, 62u), uv, n, 8, 0.6f, W));
}

float2 gr_point(uint s, int2 ci, int dx, int dy, int n)
{
    uint h = hash2(s, uint(wrap_coord(ci.x + dx, n)), uint(wrap_coord(ci.y + dy, n)));
    return float2(
        float(dx) + 0.5f + 0.9f * (u01(h) - 0.5f),
        float(dy) + 0.5f + 0.9f * (u01(lowbias32(h)) - 0.5f));
}

// The cell around c (cells): returns (cells to grain centre, grain random value, cells to border).
float3 gr_cell(uint s, float2 c, int n)
{
    float2 ic = floor(c);
    float2 fr = c - ic;
    int2 ci = int2(ic);
    float3 o = float3(1e9f, 0.0f, 1e9f);
    float2 p1 = float2(0.0f, 0.0f);
    int2 k1 = int2(9, 9);
    for (int dy = -2; dy <= 2; dy++)
    {
        for (int dx = -2; dx <= 2; dx++)
        {
            float2 p = gr_point(s, ci, dx, dy, n);
            float2 q = p - fr;
            float d = sqrt(q.x * q.x + q.y * q.y);
            if (d < o.x)
            {
                o.x = d;
                p1 = p;
                k1 = int2(dx, dy);
            }
        }
    }
    o.y = u01(hash3(s, uint(wrap_coord(ci.x + k1.x, n)), uint(wrap_coord(ci.y + k1.y, n)), 0x1Du));
    for (int dy2 = -2; dy2 <= 2; dy2++)
    {
        for (int dx2 = -2; dx2 <= 2; dx2++)
        {
            if (dx2 == k1.x && dy2 == k1.y)
            {
                continue;
            }
            float2 p = gr_point(s, ci, dx2, dy2, n);
            float2 e = p - p1;
            float l = sqrt(e.x * e.x + e.y * e.y);
            if (l < 1e-6f)
            {
                continue;
            }
            float2 m = 0.5f * (p1 + p) - fr;
            o.z = min(o.z, (m.x * e.x + m.y * e.y) / l);
        }
    }
    o.z = clamp(o.z, 0.0f, 1.0f);
    return o;
}

#endif // FENSALIR_PATINA_GRAIN_HLSL
