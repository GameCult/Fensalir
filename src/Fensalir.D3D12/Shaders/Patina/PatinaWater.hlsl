// Patina lib/water.wgsl helper: wt_column.
// Mirror: patina/tex/reference/water_stains.py.

#ifndef FENSALIR_PATINA_WATER_HLSL
#define FENSALIR_PATINA_WATER_HLSL

#include "PatinaCommon.hlsl"

float2 wt_column(uint s, float x, int f, float uneven, float W)
{
    float2 at = float2(x, 0.37f);
    float a = 4.7f * fr_noise2(hash_seed(s, 1u), at, int2(f, 1), 1, 1.0f, W);
    float b = 4.7f * fr_noise2(hash_seed(s, 2u), at, int2(f * 4, 1), 1, 1.0f, W);
    float heavy = fr_smooth(0.9f, 2.0f, 4.7f * fr_noise2(hash_seed(s, 3u), at, int2(f * 2, 1), 1, 1.0f, W));
    return float2(exp(uneven * (0.55f * a + 0.35f * b)) * (1.0f + 0.6f * uneven * heavy), heavy);
}

#endif // FENSALIR_PATINA_WATER_HLSL
