// Extended Patina lib/detail.wgsl helpers: dt_flakes, dt_piece.
// Consumed by masonry, bricks, stone_faces in Cut P2b.

#ifndef FENSALIR_PATINA_DETAIL_EXT_HLSL
#define FENSALIR_PATINA_DETAIL_EXT_HLSL

#include "PatinaCommon.hlsl"

float dt_flakes(uint key, float2 uv, int n, float rare, float W)
{
    float2 bend = float2(
        fr_noise(hash_seed(key, 91u), uv, n * 2, 4, 0.6f, W),
        fr_noise(hash_seed(key, 92u), uv, n * 2, 4, 0.6f, W));
    float2 x = uv * float(n) + 0.30f * bend;
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float nearDist = 1e9f;
    float2 at = float2(0.0f, 0.0f);
    uint own = 0u;
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            uint h = hash2(key, uint(wrap_coord(i.x + gx, n)), uint(wrap_coord(i.y + gy, n)));
            float2 d = f - float2(
                float(gx) + 0.1f + 0.8f * u01(hash2(h, 0u, 0u)),
                float(gy) + 0.1f + 0.8f * u01(hash2(h, 1u, 0u)));
            if (dot(d, d) < nearDist)
            {
                nearDist = dot(d, d);
                at = d;
                own = h;
            }
        }
    }
    float ang = 6.2831853f * u01(hash2(own, 2u, 0u));
    float lost = pow(max(u01(hash2(own, 3u, 0u)), 1e-6f), rare);
    return clamp(
        lost * (1.0f + (0.8f + 2.4f * u01(hash2(own, 4u, 0u))) * (cos(ang) * at.x + sin(ang) * at.y)),
        0.0f,
        1.0f);
}

struct DtPiece
{
    float loose;
    uint own;
};

DtPiece dt_piece(uint key, float2 uv, int2 n, float W)
{
    float2 bend = float2(
        fr_noise2(hash_seed(key, 91u), uv, n * 2, 6, 0.62f, W),
        fr_noise2(hash_seed(key, 92u), uv, n * 2, 6, 0.62f, W));
    float2 x = uv * float2(n) + 0.42f * bend;
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float nearDist = 1e9f;
    float2 at = float2(0.0f, 0.0f);
    uint own = 0u;
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            uint h = hash2(key, uint(wrap_coord(i.x + gx, n.x)), uint(wrap_coord(i.y + gy, n.y)));
            float2 d = f - float2(
                float(gx) + 0.1f + 0.8f * u01(hash2(h, 0u, 0u)),
                float(gy) + 0.1f + 0.8f * u01(hash2(h, 1u, 0u)));
            if (dot(d, d) < nearDist)
            {
                nearDist = dot(d, d);
                at = d;
                own = h;
            }
        }
    }
    float ang = 6.2831853f * u01(hash2(own, 2u, 0u));
    DtPiece res;
    res.loose = u01(hash2(own, 3u, 0u)) + 0.7f * (cos(ang) * at.x + sin(ang) * at.y);
    res.own = own;
    return res;
}

#endif // FENSALIR_PATINA_DETAIL_EXT_HLSL
