// SM 6.6 Patina @pixel shader helper library.
// Mirrors patina/lang/pixel.py LIB preamble.

#ifndef FENSALIR_PATINA_PIXEL_LIB_HLSL
#define FENSALIR_PATINA_PIXEL_LIB_HLSL

#include "PatinaCommon.hlsl"

static float px_texel;
static float px_units;
static float px_tall;
static uint px_seed;
static float px_zero;

float px_rnd(float i, float j, float s)
{
    return u01(hash2(
        hash_seed(px_seed, asuint(int(floor(s)))),
        asuint(int(floor(i))),
        asuint(int(floor(j)))));
}

int px_floordiv(int a, int b)
{
    if (b == 0)
    {
        return 0;
    }
    int q = a / b;
    int r = a - b * q;
    return q - ((r != 0 && ((r < 0) != (b < 0))) ? 1 : 0);
}

float px_grad(int i, int j, uint k, float x, float y)
{
    float a = u01(hash2(k, asuint(i), asuint(j))) * 6.2831853f;
    return cos(a) * x + sin(a) * y;
}

int2 px_corner(int i, int j, int2 a, int2 b)
{
    int det = a.x * b.y - a.y * b.x;
    if (det == 0)
    {
        return int2(0, 0);
    }
    int s = px_floordiv(i * b.y - j * b.x, det);
    int t = px_floordiv(j * a.x - i * a.y, det);
    return int2(i, j) - s * a - t * b;
}

float px_lat(float2 p, int2 a, int2 b, uint k)
{
    float2 f = floor(p);
    int i = int(f.x);
    int j = int(f.y);
    float u = p.x - f.x;
    float v = p.y - f.y;
    int2 c0 = px_corner(i, j, a, b);
    int2 c1 = px_corner(i + 1, j, a, b);
    int2 c2 = px_corner(i, j + 1, a, b);
    int2 c3 = px_corner(i + 1, j + 1, a, b);
    return lerp(
        lerp(px_grad(c0.x, c0.y, k, u, v), px_grad(c1.x, c1.y, k, u - 1.0f, v), fade_quintic(u)),
        lerp(px_grad(c2.x, c2.y, k, u, v - 1.0f), px_grad(c3.x, c3.y, k, u - 1.0f, v - 1.0f), fade_quintic(u)),
        fade_quintic(v));
}

float px_noise1(float x, float y, float sx, float sy, float seed, bool odd)
{
    float safeUnits = max(px_units, 1e-4f);
    float safeTall = max(px_tall, 1e-4f);
    float w = safeUnits / max(sx, 1e-4f);
    float h = safeTall / max(sy, 1e-4f);
    uint key = hash_seed(px_seed, asuint(int(floor(seed))) + 7919u);
    int k = int(floor(w / 2.236068f + 0.5f));
    int m = int(floor(h / 2.236068f + 0.5f));
    bool turned = k >= 1 && m >= 1;
    int s = odd ? -1 : 1;
    if (!turned)
    {
        k = int(max(floor(w + 0.5f), 1.0f));
        m = int(max(floor(h + 0.5f), 1.0f));
    }
    float u = x / safeUnits * float(k);
    float v = y / safeTall * float(m);
    float t = float(s);
    float2 p = turned
        ? float2(2.0f * u - t * v + 0.23f, t * u + 2.0f * v + 0.71f)
        : float2(u + 0.37f, v + 0.61f);
    int2 stepA = turned ? int2(2 * k, s * k) : int2(k, 0);
    int2 stepB = turned ? int2(-s * m, 2 * m) : int2(0, m);
    return 1.5f * px_lat(p, stepA, stepB, key);
}

float px_fade(float sx, float sy)
{
    if (px_texel <= 0.0f)
    {
        return 0.0f;
    }
    return clamp(min(sx, sy) / px_texel - 1.0f, 0.0f, 1.0f);
}

float px_noise(float x, float y, float sx, float sy, float seed)
{
    return px_noise1(x, y, sx, sy, seed, false) * px_fade(sx, sy);
}

float px_fbm(float x, float y, float sx, float sy, float seed, float octaves, float gain)
{
    if (px_texel <= 0.0f)
    {
        return 0.0f;
    }
    float a = 1.0f;
    float t = 0.0f;
    float n = 0.0f;
    float bx = sx;
    float by = sy;
    int many = clamp(int(octaves + px_zero), 0, 16);
    for (int o = 0; o < many; o++)
    {
        float f = px_fade(bx, by);
        if (f <= 0.0f)
        {
            break;
        }
        t += a * f * px_noise1(x, y, bx, by, seed + float(o) * 17.0f, (o & 1) != 0);
        n += a;
        a *= gain;
        bx *= 0.5f;
        by *= 0.5f;
    }
    return t / max(n, 1e-6f) * 1.4f;
}

float px_smoothstep(float x, float a, float b)
{
    float denom = (abs(b - a) < 1e-6f) ? 1e-6f : (b - a);
    float t = clamp((x - a) / denom, 0.0f, 1.0f);
    return t * t * (3.0f - 2.0f * t);
}

float px_pow(float a, float b)
{
    return pow(max(a, 0.0f), b);
}

float px_sq(float a)
{
    return a * a;
}

float px_hypot(float a, float b)
{
    return sqrt(a * a + b * b);
}

float px_asin(float a)
{
    return asin(clamp(a, -1.0f, 1.0f));
}

float px_acos(float a)
{
    return acos(clamp(a, -1.0f, 1.0f));
}

float px_round(float a)
{
    return floor(a + 0.5f);
}

float px_div(float a, float b)
{
    if (abs(b) < 1e-12f)
    {
        return 0.0f;
    }
    float q = floor(a / b);
    float r = (a - b * q) * sign(b);
    return q + ((r >= abs(b)) ? 1.0f : 0.0f) - ((r < 0.0f) ? 1.0f : 0.0f);
}

float px_mod(float a, float b)
{
    if (abs(b) < 1e-12f)
    {
        return a;
    }
    return a - b * px_div(a, b);
}

float px_exp(float a)
{
    return exp(min(a, 80.0f));
}

float px_log(float a)
{
    return log(max(a, 1e-30f));
}

float px_sqrt(float a)
{
    return sqrt(max(a, 0.0f));
}

float3 px_lin(float3 c)
{
    return srgb_to_linear(clamp(c / 255.0f, float3(0.0f, 0.0f, 0.0f), float3(1.0f, 1.0f, 1.0f)));
}

float3 px_byte(float3 c)
{
    float3 v = clamp(c, float3(0.0f, 0.0f, 0.0f), float3(1.0f, 1.0f, 1.0f));
    float3 lo = 12.92f * v;
    float3 hi = 1.055f * pow(v, float3(1.0f / 2.4f, 1.0f / 2.4f, 1.0f / 2.4f)) - 0.055f;
    return 255.0f * select(v <= 0.0031308f, lo, hi);
}

#endif // FENSALIR_PATINA_PIXEL_LIB_HLSL
