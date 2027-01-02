// Shared Patina v1.1.0 SM 6.6 HLSL prelude for Fensalir.
// Mirrors patina/tex/wgsl/{rng,common}.wgsl and patina/tex/wgsl/lib/{noise,fractal,detail}.wgsl.

#ifndef FENSALIR_PATINA_COMMON_HLSL
#define FENSALIR_PATINA_COMMON_HLSL

struct PatinaCtxGpu
{
    uint2 Size;
    uint Seed;
    uint Wrap;
    float TexelDensity;
    uint HasCoverage;
    uint HasIslandId;
    uint Pad0;
};

// 23 DWORDs <= 32 DWORD bindless root constant budget.
struct PatinaRootConstants
{
    uint CtxSrv;
    uint ParamsByteSrv;
    uint ParamsByteOffset;
    uint TableSrv;
    uint InputSrv0;
    uint InputSrv1;
    uint InputSrv2;
    uint InputSrv3;
    uint InputSrv4;
    uint InputSrv5;
    uint OutputUav0;
    uint OutputUav1;
    uint OutputUav2;
    uint OutputUav3;
    uint OutputUav4;
    uint OutputUav5;
    uint OutputUav6;
    uint OutputUav7;
    uint OutputUav8;
    uint OutputUav9;
    uint OutputUav10;
    uint OutputUav11;
    uint OutputUav12;
};

#ifndef PATINA_CUSTOM_ROOT_CONSTANTS
ConstantBuffer<PatinaRootConstants> gRoot : register(b0);

PatinaCtxGpu PatinaGetCtx()
{
    StructuredBuffer<PatinaCtxGpu> ctxBuf = ResourceDescriptorHeap[gRoot.CtxSrv];
    return ctxBuf[0];
}
#endif

// ---------------------------------------------------------------------------
// PRNG: counter-based lowbias32 hash (Chris Wellons' constants, bit-exact)
// ---------------------------------------------------------------------------

uint lowbias32(uint v)
{
    uint x = v;
    x ^= x >> 16u;
    x *= 0x7feb352du;
    x ^= x >> 15u;
    x *= 0x846ca68bu;
    x ^= x >> 16u;
    return x;
}

uint hash_seed(uint seed, uint nodeSeed)
{
    return lowbias32(seed ^ lowbias32(nodeSeed + 0x9e3779b9u));
}

uint hash2(uint s, uint x, uint y)
{
    return lowbias32(lowbias32(s ^ x) ^ (y * 0x85ebca6bu));
}

uint hash3(uint s, uint x, uint y, uint z)
{
    return lowbias32(hash2(s, x, y) ^ (z * 0xc2b2ae35u));
}

// Top 24 bits to [0, 1). Exact in IEEE-754 float32.
float u01(uint h)
{
    return float(h >> 8u) * (1.0f / 16777216.0f);
}

// ---------------------------------------------------------------------------
// Coordinate wrapping & manual bilinear sampling (no hardware TextureSample)
// ---------------------------------------------------------------------------

int wrap_coord(int p, int n)
{
    int safeP = max(n, 1);
    bool neg = p < 0;
    uint un = uint(safeP);
    uint ap = neg ? uint(-(p + 1)) : uint(p);
    uint q = ap % un;
    return int(neg ? (un - 1u - q) : q);
}

int wrap_delta(int d, int n)
{
    int safeN = max(n, 1);
    int m = wrap_coord(d, safeN);
    return (m > (safeN / 2)) ? (m - safeN) : m;
}

int wrap_coord_y(int p, int n)
{
    return wrap_coord(p, n);
}

int wrap_coord_y_p2(int p, int n)
{
    return p & (n - 1);
}

int wrap_delta_y(int d, int n)
{
    return wrap_delta(d, n);
}

float stamp_home_y(float y, float moved, float n)
{
    return y;
}

float stamp_home_x(float x, float moved, float n)
{
    return x;
}

float2 stamp_home(float2 at, float2 moved, float2 n)
{
    return float2(stamp_home_x(at.x, moved.x, n.x), stamp_home_y(at.y, moved.y, n.y));
}

int2 wrap_coord2(int2 p, int2 n)
{
    return int2(wrap_coord(p.x, n.x), wrap_coord_y(p.y, n.y));
}

int2 wrap_coord2_p2(int2 p, int2 n)
{
    return int2(p.x & (n.x - 1), wrap_coord_y_p2(p.y, n.y));
}

int2 clamp_coord2(int2 p, int2 n)
{
    return clamp(p, int2(0, 0), n - int2(1, 1));
}

int2 patina_tex_dims(Texture2D<float4> t)
{
    uint w = 0u;
    uint h = 0u;
    t.GetDimensions(w, h);
    return int2(int(w), int(h));
}

float4 load_periodic(Texture2D<float4> t, int2 p, int2 n)
{
    return t.Load(int3(wrap_coord(p.x, n.x), wrap_coord(p.y, n.y), 0));
}

float4 load_wrapped(Texture2D<float4> t, int2 p, int2 n)
{
    return t.Load(int3(wrap_coord2(p, n), 0));
}

float4 load_clamped(Texture2D<float4> t, int2 p, int2 n)
{
    return t.Load(int3(clamp_coord2(p, n), 0));
}

uint4 load_wrapped_u(Texture2D<uint4> t, int2 p, int2 n)
{
    return t.Load(int3(wrap_coord2(p, n), 0));
}

float4 bilinear_wrap(Texture2D<float4> t, float2 uv)
{
    int2 n = patina_tex_dims(t);
    float2 c = uv * float2(n) - 0.5f;
    float2 f = floor(c);
    float2 w = c - f;
    int2 p = int2(f);
    float4 a = load_wrapped(t, p, n);
    float4 b = load_wrapped(t, p + int2(1, 0), n);
    float4 d = load_wrapped(t, p + int2(0, 1), n);
    float4 e = load_wrapped(t, p + int2(1, 1), n);
    return lerp(lerp(a, b, w.x), lerp(d, e, w.x), w.y);
}

float4 bilinear_wrap_texel(Texture2D<float4> t, float2 c)
{
    int2 n = patina_tex_dims(t);
    float2 f = floor(c);
    float2 w = c - f;
    int2 p = int2(f);
    float4 a = load_wrapped(t, p, n);
    float4 b = load_wrapped(t, p + int2(1, 0), n);
    float4 d = load_wrapped(t, p + int2(0, 1), n);
    float4 e = load_wrapped(t, p + int2(1, 1), n);
    return lerp(lerp(a, b, w.x), lerp(d, e, w.x), w.y);
}

float4 sample_off(Texture2D<float4> t, int2 p, float2 o, int2 n)
{
    float2 f = floor(o);
    float2 w = o - f;
    int2 q = p + int2(f);
    float4 a = load_wrapped(t, q, n);
    float4 b = load_wrapped(t, q + int2(1, 0), n);
    float4 c = load_wrapped(t, q + int2(0, 1), n);
    float4 d = load_wrapped(t, q + int2(1, 1), n);
    float4 topRow = a + (b - a) * w.x;
    float4 botRow = c + (d - c) * w.x;
    return topRow + (botRow - topRow) * w.y;
}

float4 sample_off_p2(Texture2D<float4> t, int2 p, float2 o, int2 n)
{
    float2 f = floor(o);
    float2 w = o - f;
    int2 q = p + int2(f);
    float4 a = t.Load(int3(wrap_coord2_p2(q, n), 0));
    float4 b = t.Load(int3(wrap_coord2_p2(q + int2(1, 0), n), 0));
    float4 c = t.Load(int3(wrap_coord2_p2(q + int2(0, 1), n), 0));
    float4 d = t.Load(int3(wrap_coord2_p2(q + int2(1, 1), n), 0));
    float4 topRow = a + (b - a) * w.x;
    float4 botRow = c + (d - c) * w.x;
    return topRow + (botRow - topRow) * w.y;
}

float4 bilinear_clamp(Texture2D<float4> t, float2 uv)
{
    int2 n = patina_tex_dims(t);
    float2 c = uv * float2(n) - 0.5f;
    float2 f = floor(c);
    float2 w = c - f;
    int2 p = int2(f);
    float4 a = load_clamped(t, p, n);
    float4 b = load_clamped(t, p + int2(1, 0), n);
    float4 d = load_clamped(t, p + int2(0, 1), n);
    float4 e = load_clamped(t, p + int2(1, 1), n);
    return lerp(lerp(a, b, w.x), lerp(d, e, w.x), w.y);
}

int seed_d2(int2 p, int2 c, int2 n)
{
    int dx = wrap_delta(p.x - c.x, n.x);
    int dy = wrap_delta_y(p.y - c.y, n.y);
    return dx * dx + dy * dy;
}

float frac1(float x)
{
    return x - floor(x);
}

float fmod_floor(float x, float y)
{
    return x - y * floor(x / y);
}

float2 texel_uv(uint2 gid, uint2 size)
{
    return (float2(gid) + 0.5f) / float2(size);
}

float fade_cubic(float t)
{
    return t * t * (3.0f - 2.0f * t);
}

float fade_quintic(float t)
{
    return t * t * t * (t * (t * 6.0f - 15.0f) + 10.0f);
}

// ---------------------------------------------------------------------------
// Colour & storage helpers
// ---------------------------------------------------------------------------

float3 srgb_to_linear(float3 c)
{
    float3 lo = c / 12.92f;
    float3 hi = pow((max(c, float3(0.0f, 0.0f, 0.0f)) + 0.055f) / 1.055f, float3(2.4f, 2.4f, 2.4f));
    return select(c <= 0.04045f, lo, hi);
}

float3 linear_to_srgb(float3 c)
{
    float3 lo = c * 12.92f;
    float3 hi = 1.055f * pow(max(c, float3(0.0f, 0.0f, 0.0f)), float3(1.0f / 2.4f, 1.0f / 2.4f, 1.0f / 2.4f)) - 0.055f;
    return select(c <= 0.0031308f, lo, hi);
}

float luminance(float3 c)
{
    return dot(c, float3(0.2126f, 0.7152f, 0.0722f));
}

float4 gray4(float v)
{
    return float4(v, 0.0f, 0.0f, 1.0f);
}

float PatinaSmooth(float a, float b, float x)
{
    float span = b - a;
    if (abs(span) <= 1e-6f)
    {
        return (x >= b) ? 1.0f : 0.0f;
    }
    float t = clamp((x - a) / span, 0.0f, 1.0f);
    return t * t * (3.0f - 2.0f * t);
}

// ---------------------------------------------------------------------------
// lib/noise.wgsl
// ---------------------------------------------------------------------------

float2 noise_lattice_offset(uint s)
{
    uint so = hash_seed(s, 0x0ff5e7u);
    return float2(u01(hash2(so, 0u, 0u)), u01(hash2(so, 1u, 0u)));
}

float2 noise_perlin_grad(uint s, uint ix, uint iy)
{
    float a = u01(hash2(s, ix, iy)) * 6.2831853f;
    return float2(cos(a), sin(a));
}

float noise_perlin_at(uint s, float2 c, uint f)
{
    float2 ic = floor(c);
    float fx = c.x - ic.x;
    float fy = c.y - ic.y;
    uint x0 = uint(ic.x) % f;
    uint y0 = uint(ic.y) % f;
    uint x1 = (x0 + 1u) % f;
    uint y1 = (y0 + 1u) % f;
    float n00 = dot(noise_perlin_grad(s, x0, y0), float2(fx, fy));
    float n10 = dot(noise_perlin_grad(s, x1, y0), float2(fx - 1.0f, fy));
    float n01 = dot(noise_perlin_grad(s, x0, y1), float2(fx, fy - 1.0f));
    float n11 = dot(noise_perlin_grad(s, x1, y1), float2(fx - 1.0f, fy - 1.0f));
    float sx = fade_quintic(fx);
    float sy = fade_quintic(fy);
    return lerp(lerp(n00, n10, sx), lerp(n01, n11, sx), sy);
}

float4 noise_bspline_w(float t)
{
    float sixth = 1.0f / 6.0f;
    float t2 = t * t;
    float t3 = t2 * t;
    float u = 1.0f - t;
    return float4(
        u * u * u * sixth,
        (3.0f * t3 - 6.0f * t2 + 4.0f) * sixth,
        ((-3.0f * t3 + 3.0f * t2) + (3.0f * t + 1.0f)) * sixth,
        t3 * sixth);
}

float noise_value_bspline(uint s, float2 c, uint2 f)
{
    float2 ic = floor(c);
    float4 wx = noise_bspline_w(c.x - ic.x);
    float4 wy = noise_bspline_w(c.y - ic.y);
    int2 p = int2(ic);
    int2 fi = int2(f);
    float acc = 0.0f;
    for (int j = 0; j < 4; j++)
    {
        uint yj = uint(wrap_coord(p.y + j - 1, fi.y));
        float row = 0.0f;
        for (int i = 0; i < 4; i++)
        {
            uint xi = uint(wrap_coord(p.x + i - 1, fi.x));
            row = row + wx[i] * u01(hash2(s, xi, yj));
        }
        acc = acc + wy[j] * row;
    }
    return acc;
}

float noise_value_at(uint s, float2 c, uint2 f, uint interp)
{
    if (interp == 0u)
    {
        return noise_value_bspline(s, c, f);
    }
    float2 ic = floor(c);
    float2 t = c - ic;
    uint x0 = uint(ic.x) % f.x;
    uint y0 = uint(ic.y) % f.y;
    uint x1 = (x0 + 1u) % f.x;
    uint y1 = (y0 + 1u) % f.y;
    if (interp == 2u)
    {
        t = float2(fade_quintic(t.x), fade_quintic(t.y));
    }
    float v00 = u01(hash2(s, x0, y0));
    float v10 = u01(hash2(s, x1, y0));
    float v01 = u01(hash2(s, x0, y1));
    float v11 = u01(hash2(s, x1, y1));
    float topRow = v00 + (v10 - v00) * t.x;
    float botRow = v01 + (v11 - v01) * t.x;
    return topRow + (botRow - topRow) * t.y;
}

float noise_metric(float2 d, uint metric)
{
    if (metric == 0u)
    {
        return sqrt(d.x * d.x + d.y * d.y);
    }
    if (metric == 1u)
    {
        return (abs(d.x) + abs(d.y)) * 0.75f;
    }
    return max(abs(d.x), abs(d.y));
}

float3 noise_worley_at(uint s, float2 c, int f, float jitter, uint metric)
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
            uint wx = uint(wrap_coord(ci.x + dx, f));
            uint wy = uint(wrap_coord(ci.y + dy, f));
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

float noise_octave_weight(uint k, uint fk, uint n, float density)
{
    if (k == 0u)
    {
        return 1.0f;
    }
    return clamp(1.5f - float(fk) * density / float(n), 0.0f, 1.0f);
}

float2 noise_tilted(uint k, uint2 gid, uint2 size, uint fk, float2 o)
{
    float u = (float(gid.x) + 0.5f) * float(fk) / float(size.x);
    float v = (float(gid.y) + 0.5f) * float(fk) / float(size.y);
    float f = float(fk);
    if ((k & 1u) == 0u)
    {
        return float2((2.0f * u + v) + o.x, ((2.0f * v - u) + f) + o.y);
    }
    return float2(((2.0f * u - v) + f) + o.x, (u + 2.0f * v) + o.y);
}

int noise_floordiv(int q, int d)
{
    if (q >= 0)
    {
        return q / d;
    }
    return -((-q + d - 1) / d);
}

int noise_fd_step(int q0, int r0, int e, int d)
{
    int r = r0 + e;
    return q0 + (r >= d ? 1 : 0) - (r < 0 ? 1 : 0);
}

uint2 noise_tilted_key_ab(int2 p, int fk, uint k, int a, int b)
{
    int i2;
    int j2;
    if ((k & 1u) == 0u)
    {
        i2 = p.x - a * 2 * fk - b * fk;
        j2 = p.y + a * fk - b * 2 * fk;
    }
    else
    {
        i2 = p.x - a * 2 * fk + b * fk;
        j2 = p.y - a * fk - b * 2 * fk;
    }
    return uint2(asuint(i2), asuint(j2));
}

uint4 noise_tilted_hash4(uint s, int2 p, int fk, uint k)
{
    int d = 5 * fk;
    bool even = (k & 1u) == 0u;
    int qa = even ? (2 * p.x - p.y) : (2 * p.x + p.y);
    int qb = even ? (p.x + 2 * p.y) : (2 * p.y - p.x);
    int a0 = noise_floordiv(qa, d);
    int b0 = noise_floordiv(qb, d);
    int ra = qa - a0 * d;
    int rb = qb - b0 * d;
    int3 ea = even ? int3(2, -1, 1) : int3(2, 1, 3);
    int3 eb = even ? int3(1, 2, 3) : int3(-1, 2, 1);
    uint2 k00 = noise_tilted_key_ab(p, fk, k, a0, b0);
    uint2 k10 = noise_tilted_key_ab(p + int2(1, 0), fk, k,
                                    noise_fd_step(a0, ra, ea.x, d), noise_fd_step(b0, rb, eb.x, d));
    uint2 k01 = noise_tilted_key_ab(p + int2(0, 1), fk, k,
                                    noise_fd_step(a0, ra, ea.y, d), noise_fd_step(b0, rb, eb.y, d));
    uint2 k11 = noise_tilted_key_ab(p + int2(1, 1), fk, k,
                                    noise_fd_step(a0, ra, ea.z, d), noise_fd_step(b0, rb, eb.z, d));
    return uint4(hash2(s, k00.x, k00.y), hash2(s, k10.x, k10.y),
                 hash2(s, k01.x, k01.y), hash2(s, k11.x, k11.y));
}

float noise_perlin_tilted(uint s, float2 c, uint fk, uint k)
{
    float2 ic = floor(c);
    float fx = c.x - ic.x;
    float fy = c.y - ic.y;
    int2 p = int2(ic);
    int f = int(fk);
    uint4 h = noise_tilted_hash4(s, p, f, k);
    float a00 = u01(h.x) * 6.2831853f;
    float a10 = u01(h.y) * 6.2831853f;
    float a01 = u01(h.z) * 6.2831853f;
    float a11 = u01(h.w) * 6.2831853f;
    float n00 = dot(float2(cos(a00), sin(a00)), float2(fx, fy));
    float n10 = dot(float2(cos(a10), sin(a10)), float2(fx - 1.0f, fy));
    float n01 = dot(float2(cos(a01), sin(a01)), float2(fx, fy - 1.0f));
    float n11 = dot(float2(cos(a11), sin(a11)), float2(fx - 1.0f, fy - 1.0f));
    float sx = fade_quintic(fx);
    float sy = fade_quintic(fy);
    return lerp(lerp(n00, n10, sx), lerp(n01, n11, sx), sy);
}

float noise_value_tilted(uint s, float2 c, uint fk, uint k)
{
    float2 ic = floor(c);
    float2 t = float2(fade_cubic(c.x - ic.x), fade_cubic(c.y - ic.y));
    int2 p = int2(ic);
    int f = int(fk);
    uint4 h = noise_tilted_hash4(s, p, f, k);
    float v00 = u01(h.x);
    float v10 = u01(h.y);
    float v01 = u01(h.z);
    float v11 = u01(h.w);
    float topRow = v00 + (v10 - v00) * t.x;
    float botRow = v01 + (v11 - v01) * t.x;
    return topRow + (botRow - topRow) * t.y;
}

// ---------------------------------------------------------------------------
// lib/fractal.wgsl
// ---------------------------------------------------------------------------

float fr_smooth(float lo, float hi, float x)
{
    float span = hi - lo;
    if (abs(span) <= 1e-6f)
    {
        return (x >= hi) ? 1.0f : 0.0f;
    }
    float t = clamp((x - lo) / span, 0.0f, 1.0f);
    return t * t * (3.0f - 2.0f * t);
}

float fr_perlin(uint s, float2 c, int2 n)
{
    float2 ic = floor(c);
    float2 f = c - ic;
    int x0 = wrap_coord(int(ic.x), n.x);
    int y0 = wrap_coord(int(ic.y), n.y);
    int x1 = wrap_coord(x0 + 1, n.x);
    int y1 = wrap_coord(y0 + 1, n.y);
    float a = dot(noise_perlin_grad(s, uint(x0), uint(y0)), f);
    float b = dot(noise_perlin_grad(s, uint(x1), uint(y0)), float2(f.x - 1.0f, f.y));
    float e = dot(noise_perlin_grad(s, uint(x0), uint(y1)), float2(f.x, f.y - 1.0f));
    float d = dot(noise_perlin_grad(s, uint(x1), uint(y1)), float2(f.x - 1.0f, f.y - 1.0f));
    float tx = fade_quintic(f.x);
    float topRow = a + (b - a) * tx;
    float botRow = e + (d - e) * tx;
    return topRow + (botRow - topRow) * fade_quintic(f.y);
}

float fr_octave(uint s, float2 uv, int n, int o)
{
    if (n < 2)
    {
        return fr_perlin(s, uv * float(n) + 0.5f * float(o + 1) * 0.618f, int2(n, n));
    }
    int fk = max(int(floor(float(n) / 2.236068f + 0.5f)), 1);
    float2 q = uv * float(fk);
    float2 c = ((o % 2) == 0)
        ? float2(2.0f * q.x + q.y, 2.0f * q.y - q.x + float(fk))
        : float2(2.0f * q.x - q.y + float(fk), q.x + 2.0f * q.y);
    return noise_perlin_tilted(s, c + noise_lattice_offset(s), uint(fk), uint(o));
}

float fr_noise2(uint key, float2 uv, int2 f, int octaves, float gain, float W)
{
    float acc = 0.0f;
    float amp = 1.0f;
    float total = 0.0f;
    for (int o = 0; o < octaves; o++)
    {
        int2 n = int2(f.x << uint(o), f.y << uint(o));
        float w = clamp(2.0f - float(max(n.x, n.y)) / W * 2.0f, 0.0f, 1.0f);
        if (w > 0.0f)
        {
            uint k = hash_seed(key, uint(o));
            float v = (n.x == n.y)
                ? fr_octave(k, uv, n.x, o)
                : fr_perlin(k, uv * float2(n) + 0.5f * float(o + 1) * 0.618f, n);
            acc = acc + amp * w * v;
        }
        total = total + amp;
        amp = amp * gain;
    }
    return acc / total;
}

float fr_noise(uint key, float2 uv, int f, int octaves, float gain, float W)
{
    return fr_noise2(key, uv, int2(f, f), octaves, gain, W);
}

// ---------------------------------------------------------------------------
// lib/detail.wgsl
// ---------------------------------------------------------------------------

float2 dt_holes(uint key, float2 uv, int n, float share, float W)
{
    if (share <= 0.0f)
    {
        return float2(0.0f, 0.0f);
    }
    float2 bend = float2(
        fr_noise(hash_seed(key, 91u), uv, n * 2, 5, 0.55f, W),
        fr_noise(hash_seed(key, 92u), uv, n * 2, 5, 0.55f, W));
    float2 x = uv * float(n) + 0.35f * bend;
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float2 acc = float2(0.0f, 0.0f);
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            uint h = hash2(key, uint(wrap_coord(i.x + gx, n)), uint(wrap_coord(i.y + gy, n)));
            if (u01(hash2(h, 3u, 0u)) >= share)
            {
                continue;
            }
            float c = u01(hash2(h, 2u, 0u));
            float rad = 0.08f + 0.38f * c * c * c * c;
            float2 d = float2(float(gx) + u01(hash2(h, 0u, 0u)) - f.x,
                              float(gy) + u01(hash2(h, 1u, 0u)) - f.y);
            float turn = 3.1415927f * u01(hash2(h, 4u, 0u));
            float elong = u01(hash2(h, 5u, 0u));
            float2 p = float2((cos(turn) * d.x + sin(turn) * d.y) / (1.0f + 0.9f * elong * elong),
                              cos(turn) * d.y - sin(turn) * d.x);
            float r = length(p);
            if (r >= 1.48f * rad)
            {
                continue;
            }
            float ph = 0.0f;
            if (r > 0.0f)
            {
                ph = atan2(p.y, p.x);
            }
            ph += 6.2831853f * u01(hash2(h, 6u, 0u));
            float lobes = 1.0f + 0.22f * sin(2.0f * ph + 1.0f) + 0.16f * sin(3.0f * ph) + 0.10f * sin(5.0f * ph + 2.0f);
            float t = clamp((1.0f - r / (rad * lobes)) * 2.2f, 0.0f, 1.0f);
            acc = max(acc, float2(t * (0.7f + 0.3f * clamp(p.x / rad, -1.0f, 1.0f)) * rad, clamp(t * 2.0f, 0.0f, 1.0f)));
        }
    }
    return acc;
}

float2 dt_bumps(uint key, float2 uv, int n, float share, float W)
{
    float2 bend = float2(
        fr_noise(hash_seed(key, 91u), uv, n * 2, 2, 0.5f, W),
        fr_noise(hash_seed(key, 92u), uv, n * 2, 2, 0.5f, W));
    float2 x = uv * float(n) + 0.2f * bend;
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float2 acc = float2(0.0f, 0.0f);
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            uint h = hash2(key, uint(wrap_coord(i.x + gx, n)), uint(wrap_coord(i.y + gy, n)));
            if (u01(hash2(h, 3u, 0u)) >= share)
            {
                continue;
            }
            float c = u01(hash2(h, 2u, 0u));
            float realRad = 0.12f + 0.40f * c * c * c;
            float rad = max(realRad, float(n) / W);
            float faint = (realRad / rad) * (realRad / rad);
            float2 d = float2(float(gx) + u01(hash2(h, 0u, 0u)) - f.x,
                              float(gy) + u01(hash2(h, 1u, 0u)) - f.y);
            float turn = 6.2831853f * u01(hash2(h, 5u, 0u));
            float elong = u01(hash2(h, 6u, 0u));
            float2 q = float2((cos(turn) * d.x + sin(turn) * d.y) / (1.0f + 0.7f * elong),
                              cos(turn) * d.y - sin(turn) * d.x);
            float ph = 0.0f;
            if (dot(q, q) > 0.0f)
            {
                ph = atan2(q.y, q.x) + turn;
            }
            float reach = rad * (1.0f + 0.16f * sin(2.0f * ph + 1.0f) + 0.13f * sin(3.0f * ph) + 0.08f * sin(5.0f * ph + 2.0f));
            float t = max(1.0f - dot(q, q) / (reach * reach), 0.0f);
            acc = max(acc, faint * float2(t * t * (2.0f - t) * realRad,
                                          clamp(t * 1.8f, 0.0f, 1.0f) * (0.35f + 0.65f * u01(hash2(h, 4u, 0u)))));
        }
    }
    return acc;
}

float dt_kink(uint h, uint c, float t, int n, float cell)
{
    float acc = 0.0f;
    float a = 1.0f;
    for (int o = 0; o < 6; o++)
    {
        int m = n << uint(o);
        if (float(m) > 0.5f * cell)
        {
            break;
        }
        uint k = hash2(h, c + uint(o), 0u);
        float x = t * float(m);
        float i = floor(x);
        float p = u01(hash2(k, uint(int(i)), 5u));
        float q = u01(hash2(k, uint(int(i) + 1), 5u));
        acc = acc + a * (p + (q - p) * (x - i) - 0.5f);
        a = a * 0.55f;
    }
    return acc;
}

static const float DT_BEND = 0.22f;

float dt_line(uint h, uint c, float2 at, float ang, float runLen, float startBend, float width, float cell)
{
    float t = cos(ang) * at.x + sin(ang) * at.y;
    float v = cos(ang) * at.y - sin(ang) * at.x;
    if (t <= 0.0f || t >= runLen || abs(v) > 3.0f * DT_BEND + width / cell)
    {
        return 0.0f;
    }
    float z = dt_kink(h, c, t, 5, cell);
    float g = DT_BEND * (dt_kink(h, c, t + 1.0f / cell, 5, cell) - z) * cell;
    float d = abs(v - DT_BEND * (z - startBend)) / sqrt(1.0f + min(g * g, 9.0f)) * cell;
    float q = clamp(t / runLen, 0.0f, 1.0f);
    float w = width * sqrt(1.0f - q) * min(q * 8.0f + 0.3f, 1.0f) * (1.0f + 1.1f * dt_kink(h, c + 50u, t, 9, cell));
    if (w <= 0.0f)
    {
        return 0.0f;
    }
    float thin = min(w, 1.0f);
    return clamp(0.5f * w + 0.5f - d, 0.0f, 1.0f) * 4.0f * thin / ((thin + 1.0f) * (thin + 1.0f));
}

float dt_hairline(uint key, float2 uv, int cells, float share, float width, float W)
{
    if (share <= 0.0f)
    {
        return 0.0f;
    }
    int n = max(cells, 3);
    float2 x = uv * float(n);
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float cell = W / float(n);
    float best = 0.0f;
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            uint h = hash2(key, uint(wrap_coord(i.x + gx, n)), uint(wrap_coord(i.y + gy, n)));
            if (u01(hash2(h, 0u, 0u)) >= share)
            {
                continue;
            }
            float2 o = f - float2(float(gx), float(gy)) - float2(u01(hash2(h, 1u, 0u)), u01(hash2(h, 2u, 0u)));
            float ang = 6.2831853f * u01(hash2(h, 3u, 0u));
            float l = u01(hash2(h, 4u, 0u));
            float runLen = 0.35f + 0.5f * l * l;
            float wide = width * (0.45f + 0.9f * u01(hash2(h, 40u, 0u)));
            best = max(best, dt_line(h, 10u, o, ang, runLen, 0.0f, wide, cell));
            if (u01(hash2(h, 9u, 0u)) >= 0.65f)
            {
                continue;
            }
            float at = runLen * (0.25f + 0.4f * u01(hash2(h, 5u, 0u)));
            float off = DT_BEND * dt_kink(h, 10u, at, 5, cell);
            float2 o2 = o - float2(cos(ang) * at - sin(ang) * off, sin(ang) * at + cos(ang) * off);
            float ang2 = ang + ((u01(hash2(h, 6u, 0u)) < 0.5f) ? -1.0f : 1.0f) * (0.45f + 0.6f * u01(hash2(h, 7u, 0u)));
            best = max(best, dt_line(h, 30u, o2, ang2, (runLen - at) * (0.3f + 0.6f * u01(hash2(h, 8u, 0u))),
                                     dt_kink(h, 30u, 0.0f, 5, cell), 0.7f * wide, cell));
        }
    }
    return best;
}

float dt_pink(uint key, float2 uv, int f, float W)
{
    float acc = 0.0f;
    for (int o = 0; o < 14; o++)
    {
        int n = f << uint(o);
        float w = clamp(2.0f - float(n) / W * 2.0f, 0.0f, 1.0f);
        if (w <= 0.0f)
        {
            break;
        }
        acc = acc + w * fr_octave(hash_seed(key, uint(o)), uv, n, o);
    }
    return acc;
}

// ---------------------------------------------------------------------------
// lib/slope.wgsl helper (explicit texture argument for bindless SM 6.6)
// ---------------------------------------------------------------------------

float2 height_slope(Texture2D<float4> heightTex, int2 p, int2 n)
{
    return float2(
        load_wrapped(heightTex, p + int2(1, 0), n).r - load_wrapped(heightTex, p - int2(1, 0), n).r,
        load_wrapped(heightTex, p + int2(0, 1), n).r - load_wrapped(heightTex, p - int2(0, 1), n).r) * 0.5f;
}

#endif // FENSALIR_PATINA_COMMON_HLSL
