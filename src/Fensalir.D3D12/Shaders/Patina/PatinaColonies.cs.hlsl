// SM 6.6 Patina colonies kernels: Centres, Field, PatchEdge.
// Mirrors patina/tex/wgsl/pattern/{colonies_centres,colonies_field,patch_edge}.wgsl.

#include "PatinaGrain.hlsl"

struct PatinaColoniesCentresParams
{
    int N0;
    int Levels;
    uint SeedHash;
    float Size;
    float Keep;
    float Spread;
    float Follow;
    int Div;
    uint Axis;
    float Reach;
    uint HasConstDensity;
    float ConstDensity;
};

struct PatinaColoniesFieldParams
{
    int N0;
    int Nb;
    int Ng;
    int Levels;
    float Keep;
    float T0;
    float Size;
    float Lobes;
    float Edge;
    float Follow;
    uint Texture;
    uint SeedHash;
    uint HasDensity;
    int Div;
    uint Axis;
    uint Form;
    uint Split;
    float Reach;
    float Rough;
    uint HasConstDensity;
    float ConstDensity;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

struct PatinaPatchEdgeParams
{
    float RimTexels;
    uint HasInterior;
    float Feather;
    uint Pad0;
};

static const uint CC_DISC = 64u;
static const float COL_T0 = 0.35f;
static const float COL_GAIN = 0.7f;
static const float COL_SQRT2 = 1.4142135f;
static const uint COL_COARSE = 3u;

float cc_dens(int2 g, int2 span, uint2 dims, uint hasConst, float constDens)
{
    if (hasConst != 0u)
    {
        return clamp(constDens, 0.0f, 1.0f);
    }
    Texture2D<float4> densityTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    uint gx = uint(wrap_coord(g.x, span.x));
    uint gy = uint(wrap_coord(g.y, span.y));
    uint tx = (gx * dims.x) / uint(span.x);
    uint ty = (gy * dims.y) / uint(span.y);
    return clamp(densityTex.Load(int3(int(tx), int(ty), 0)).r, 0.0f, 1.0f);
}

uint2 cc_cells(uint n0, uint L, int div, uint axis)
{
    uint nL = n0 << L;
    uint shortSide = max(1u, nL / uint(div));
    return (axis == 0u) ? uint2(shortSide, nL) : uint2(nL, shortSide);
}

[numthreads(8, 8, 1)]
void Centres(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaColoniesCentresParams p = paramsBuf.Load<PatinaColoniesCentresParams>(gRoot.ParamsByteOffset);
    StructuredBuffer<float> table = ResourceDescriptorHeap[gRoot.TableSrv];
    RWTexture2D<float4> outCentres = ResourceDescriptorHeap[gRoot.OutputUav0];

    int2 pos = int2(gid.xy);
    uint n0 = uint(p.N0);
    uint L = 0u;
    uint y0 = 0u;
    bool found = false;
    for (uint l = 0u; l < uint(p.Levels); l++)
    {
        uint2 nl = cc_cells(n0, l, p.Div, p.Axis);
        if (!found && gid.y >= y0 && gid.y < y0 + nl.y)
        {
            L = l;
            found = true;
        }
        if (!found)
        {
            y0 = y0 + nl.y;
        }
    }

    uint nL = n0 << L;
    uint2 nc = cc_cells(n0, L, p.Div, p.Axis);
    if (!found || gid.x >= nc.x)
    {
        outCentres[pos] = float4(0.0f, 0.0f, 0.0f, 1.0f);
        return;
    }

    uint cx = gid.x;
    uint cy = gid.y - y0;
    uint dimsX = 1u;
    uint dimsY = 1u;
    if (p.HasConstDensity == 0u)
    {
        Texture2D<float4> densityTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        densityTex.GetDimensions(dimsX, dimsY);
    }
    uint2 dims = uint2(dimsX, dimsY);

    int2 span = int2(nc * 256u);
    int2 g0 = int2(int(cx * 256u), int(cy * 256u));
    uint sL = hash_seed(p.SeedHash, 0x51u + L);
    uint sc = hash_seed(sL, 0xC5u);
    uint hh = hash3(sL, cx, cy, 0u);
    uint bx = hh >> 24u;
    uint by = lowbias32(hh) >> 24u;
    float bd = 0.0f;
    float be = 1.0f;
    float tot = 0.0f;

    for (uint j = 0u; j < 256u; j++)
    {
        uint hj = hash3(sc, cx, cy, j);
        uint px = (j % 16u) * 16u + (hj & 15u);
        uint py = (j / 16u) * 16u + ((hj >> 4u) & 15u);
        float e = table[(hj >> 8u) & 255u];
        float d = cc_dens(g0 + int2(int(px), int(py)), span, dims, p.HasConstDensity, p.ConstDensity);
        tot = tot + d;
        if (d * be > bd * e)
        {
            bd = d;
            be = e;
            bx = px;
            by = py;
        }
    }

    float RL = p.Size * (1.0f / float(1u << L));
    float rad = (RL * (0.5f + 0.5f * u01(hash3(sL, cx, cy, 2u)))) * p.Reach;
    int ri = int(floor((p.Spread * rad) * float(nL * 256u)));
    int2 gc = g0 + int2(int(bx), int(by));

    uint hitCount = 0u;
    if (p.Follow * (1.0f - bd) < 1.0f)
    {
        hitCount = 1u;
    }
    for (uint k = 0u; k < CC_DISC; k++)
    {
        int2 o = int2(int(table[256u + 3u * k]), int(table[257u + 3u * k]));
        int2 off = (int2(ri, ri) * (o + int2(1024, 1024))) / int2(1024, 1024) - int2(ri, ri);
        float d = cc_dens(gc + off, span, dims, p.HasConstDensity, p.ConstDensity);
        if (p.Follow * (1.0f - d) < table[258u + 3u * k])
        {
            hitCount = hitCount + 1u;
        }
    }

    float mc = tot * (1.0f / 256.0f);
    float keepR = u01(hash3(sL, cx, cy, 1u));
    float kept = (keepR * float(hitCount) < (p.Keep * mc) * 65.0f) ? 1.0f : 0.0f;
    outCentres[pos] = float4(float(bx), float(by), kept, 1.0f);
}

float col_tilted(uint sk, uint k, float u, float v, uint fk)
{
    float2 o = noise_lattice_offset(sk);
    float U = u * float(fk);
    float V = v * float(fk);
    float f = float(fk);
    float2 c = ((k % 2u) == 0u)
        ? float2((2.0f * U + V) + o.x, ((2.0f * V - U) + f) + o.y)
        : float2(((2.0f * U - V) + f) + o.x, (U + 2.0f * V) + o.y);
    return noise_perlin_tilted(sk, c, fk, k);
}

float2 col_edge_noise2(uint s, float u, float v, uint nb, uint nTex, uint octaves, float rough)
{
    float acc = 0.0f;
    float coarse = 0.0f;
    float full = 0.0f;
    float a = 1.0f;
    uint count = (rough > 0.0f) ? 11u : octaves;
    for (uint k = 0u; k < count; k++)
    {
        if (k == COL_COARSE)
        {
            coarse = acc;
        }
        uint fk = nb << k;
        float wk = noise_octave_weight(k, fk, nTex, 2.236068f);
        if (wk > 0.0f)
        {
            uint sk = (k > 0u) ? hash_seed(s, k) : s;
            float n = col_tilted(sk, k, u, v, fk) * COL_SQRT2;
            float g = (rough > 0.0f && k >= COL_COARSE) ? (a * (1.0f + rough * float(min(k, 5u) - 2u))) : a;
            acc = acc + (g * wk) * n;
        }
        if (k < octaves)
        {
            full = full + a;
        }
        a = a * COL_GAIN;
    }
    if (octaves <= COL_COARSE)
    {
        coarse = acc;
    }
    return float2(acc / full, coarse / full);
}

float col_edge_noise(uint s, float u, float v, uint nb, uint nTex, uint octaves)
{
    return col_edge_noise2(s, u, v, nb, nTex, octaves, 0.0f).x;
}

float col_smooth01(float x)
{
    float t = clamp(x, 0.0f, 1.0f);
    return t * t * (3.0f - 2.0f * t);
}

float col_interior_rough(uint si, float2 uv, int ng, float k, float W, uint textureMode)
{
    float fine = fr_noise(hash_seed(si, 0x91u), uv, 3 * ng, 8, 0.75f, W);
    float broad = fr_noise(hash_seed(si, 0x92u), uv, max(ng / 4, 1), 9, 0.6f, W);
    if (textureMode == 2u)
    {
        return clamp(0.5f + broad + 0.3f * k * fine, 0.0f, 1.0f);
    }
    float2 o = noise_lattice_offset(si);
    float3 g = gr_cell(si, uv * float(ng) + o + gr_bend(si, uv, ng, k, W), ng);
    float m = min(k, 1.0f);
    float pat;
    float mean;
    if (textureMode == 0u)
    {
        float dome = clamp(1.0f - g.x * 1.3f, 0.0f, 1.0f);
        pat = (0.35f * dome + 0.65f * g.y * (0.5f + 0.5f * dome)) * (1.0f - 0.6f * m * (1.0f - fr_smooth(0.0f, 0.25f, g.z)));
        mean = 0.39f - 0.08f * m;
    }
    else if (textureMode == 1u)
    {
        float gap = max(0.035f + 0.25f * k * broad, 0.0f);
        pat = fr_smooth(gap, gap + 0.10f, g.z + 0.12f * k * fine) * (0.55f + 0.45f * g.y);
        mean = 0.565f - 0.03f * m;
    }
    else
    {
        pat = clamp(1.0f - g.x * 1.6f, 0.0f, 1.0f) * (0.55f + 0.45f * g.y);
        mean = 0.27f;
    }
    float loud = (textureMode == 3u) ? 1.8f : 0.9f;
    pat = clamp(pat * (1.0f + loud * k * fine), 0.0f, 1.0f);
    float wgt = clamp(0.5f * (W / float(ng)) - 1.0f, 0.0f, 1.0f);
    float res = mean + (pat - mean) * wgt;
    if (textureMode == 3u)
    {
        res = clamp(res * (1.0f + 1.8f * broad) + 0.5f * broad + 0.1f, 0.0f, 1.0f);
    }
    return res;
}

float col_interior(uint s, float u, float v, uint nTex, int ngParam, float rough, uint textureMode)
{
    uint si = hash_seed(s, 0x1A7u);
    uint ng = uint(ngParam);
    if (rough > 0.0f)
    {
        return col_interior_rough(si, float2(u, v), int(ng), 2.0f * rough, float(nTex), textureMode);
    }
    if (textureMode == 2u)
    {
        return 0.5f + 0.5f * col_edge_noise(si, u, v, max(ng / 4u, 1u), nTex, 3u);
    }
    float2 o = noise_lattice_offset(si);
    float2 c = float2(u * float(ng) + o.x, v * float(ng) + o.y);
    float3 r = noise_worley_at(si, c, int(ng), 0.9f, 0u);
    float pat;
    float mean;
    if (textureMode == 0u)
    {
        float dome = clamp(1.0f - r.x * 1.3f, 0.0f, 1.0f);
        pat = clamp(0.35f * dome + 0.65f * r.z * (0.5f + 0.5f * dome), 0.0f, 1.0f);
        mean = 0.39f;
    }
    else if (textureMode == 1u)
    {
        float plate = col_smooth01(((r.y - r.x) - 0.04f) / 0.16f);
        pat = plate * (0.55f + 0.45f * r.z);
        mean = 0.565f;
    }
    else
    {
        float tip = clamp(1.0f - r.x * 1.6f, 0.0f, 1.0f);
        pat = tip * (0.55f + 0.45f * r.z);
        mean = 0.3f;
    }
    float wgt = clamp(0.5f * (float(nTex) / float(ng)) - 1.0f, 0.0f, 1.0f);
    float res = mean + (pat - mean) * wgt;
    if (textureMode == 3u)
    {
        float lump = col_edge_noise(hash_seed(si, 0x70u), u, v, max(ng / 4u, 1u), nTex, 3u);
        res = clamp(res * (1.0f + 0.9f * lump) + 0.25f * lump + 0.1f, 0.0f, 1.0f);
    }
    return res;
}

[numthreads(8, 8, 1)]
void Field(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaColoniesFieldParams p = paramsBuf.Load<PatinaColoniesFieldParams>(gRoot.ParamsByteOffset);

    RWTexture2D<float4> outField = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outFieldS = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<uint4> outId = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outRandom = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outInterior = ResourceDescriptorHeap[gRoot.OutputUav4];
    RWTexture2D<float4> outRadial = ResourceDescriptorHeap[gRoot.OutputUav5];

    int2 pos = int2(gid.xy);
    uint W = ctx.Size.x;
    uint Hh = ctx.Size.y;
    uint s = p.SeedHash;
    float u = (float(gid.x) + 0.5f) / float(W);
    float v = (float(gid.y) + 0.5f) / float(Hh);
    uint n0 = uint(p.N0);
    uint nb = uint(p.Nb);
    uint sw = hash_seed(s, 0x3Au);
    float lob = (p.Form == 1u) ? (p.Lobes * 0.5f * 0.3f) : (p.Lobes * 0.5f);
    float amp = p.Lobes * 0.45f;
    float prod = 1.0f;
    float best = 0.0f;
    uint ident = 0u;
    float rand = 0.0f;
    uint baseId = 0u;
    uint row0 = 0u;

    for (uint L = 0u; L < uint(p.Levels); L++)
    {
        uint nL = n0 << L;
        uint2 nc = cc_cells(n0, L, p.Div, p.Axis);
        uint sL = hash_seed(s, 0x51u + L);
        float RL = p.Size * (1.0f / float(1u << L));
        uint fw = min(nb << L, 256u);
        uint swL = hash_seed(sw, L);
        float aw = lob * RL;
        float2 bent = float2(0.0f, 0.0f);
        float twist = 0.0f;
        if (p.Rough > 0.0f)
        {
            float2 uv = float2(u, v);
            float k = 2.0f * p.Rough;
            bent = 0.35f * k * RL * float2(
                fr_noise(hash_seed(swL, 2u), uv, 4 * int(fw), 3, 0.6f, float(W)),
                fr_noise(hash_seed(swL, 3u), uv, 4 * int(fw), 3, 0.6f, float(W)));
            twist = 0.9f * k * fr_noise(hash_seed(swL, 4u), uv, 2 * int(fw), 2, 0.5f, float(W));
        }
        float wu = u + aw * (col_tilted(swL, 0u, u, v, fw) * COL_SQRT2);
        float wv = v + aw * (col_tilted(hash_seed(swL, 1u), 1u, u, v, fw) * COL_SQRT2);
        float cu = (wu + bent.x) * float(nc.x);
        float cv = (wv + bent.y) * float(nc.y);
        float iu = floor(cu);
        float iv = floor(cv);
        float fu = cu - iu;
        float fv = cv - iv;
        int2 ci = int2(int(iu), int(iv));

        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                uint cx = uint(wrap_coord(ci.x + dx, int(nc.x)));
                uint cy = uint(wrap_coord(ci.y + dy, int(nc.y)));
                uint qx;
                uint qy;
                bool kept;
                if (p.HasDensity == 1u)
                {
                    Texture2D<float4> centresTex = ResourceDescriptorHeap[gRoot.InputSrv1];
                    float4 cent = centresTex.Load(int3(int(cx), int(row0 + cy), 0));
                    qx = uint(cent.x);
                    qy = uint(cent.y);
                    kept = cent.z > 0.5f;
                }
                else
                {
                    uint hh = hash3(sL, cx, cy, 0u);
                    qx = hh >> 24u;
                    qy = lowbias32(hh) >> 24u;
                    kept = u01(hash3(sL, cx, cy, 1u)) < p.Keep;
                }
                float jx = (float(qx) + 0.5f) / 256.0f;
                float jy = (float(qy) + 0.5f) / 256.0f;
                float rad = (RL * (0.5f + 0.5f * u01(hash3(sL, cx, cy, 2u)))) * p.Reach;
                float c = 0.0f;
                if (kept)
                {
                    float ddx = ((float(dx) + jx) - fu) / float(nL);
                    float ddy = ((float(dy) + jy) - fv) / float(nL);
                    float d = sqrt(ddx * ddx + ddy * ddy);
                    if (p.Form == 1u)
                    {
                        uint hk = hash3(sL, cx, cy, 4u);
                        float kk = 7.0f + float(hk >> 29u);
                        float ph = u01(hash3(sL, cx, cy, 5u)) * 6.2831855f;
                        float ph2 = u01(hk) * 6.2831855f;
                        float ang = atan2(ddy, ddx) + twist;
                        float l1 = abs(cos(0.5f * (kk * ang + ph)));
                        float l2 = abs(cos(0.5f * ((kk + 3.0f) * ang + ph2)));
                        float lobe = 0.65f * l1 + 0.35f * l2;
                        d = d / ((1.0f - amp) + amp * lobe);
                    }
                    c = max(1.0f - d / rad, 0.0f);
                }
                prod = prod * (1.0f - c);
                if (c > best)
                {
                    best = c;
                    ident = (1u + baseId) + cy * nc.x + cx;
                    rand = u01(hash3(sL, cx, cy, 3u));
                }
            }
        }
        baseId = baseId + nc.x * nc.y;
        row0 = row0 + nc.y;
    }

    float F = 1.0f - prod;
    uint nTex = min(W, Hh);
    float fray = (p.Form == 1u) ? (0.4f * p.Rough) : p.Rough;
    float2 N = col_edge_noise2(hash_seed(s, 0xEDu), u, v, nb, nTex, 7u, fray);
    float gate = clamp(F / COL_T0, 0.0f, 1.0f);
    float e = p.Edge * 0.9f;

    outId[pos] = uint4(ident, 0u, 0u, 0u);
    outRandom[pos] = gray4(rand);
    outInterior[pos] = gray4(col_interior(s, u, v, nTex, p.Ng, p.Rough, p.Texture));

    float t = p.T0;
    if (p.HasDensity == 1u)
    {
        float rawDens = p.ConstDensity;
        if (p.HasConstDensity == 0u)
        {
            Texture2D<float4> densityTex = ResourceDescriptorHeap[gRoot.InputSrv0];
            rawDens = densityTex.Load(int3(pos, 0)).r;
        }
        float dp = clamp(rawDens, 0.0f, 1.0f);
        t = p.T0 + p.Follow * (1.0f - dp) * (1.0f - p.T0);
    }

    outField[pos] = gray4((F + e * N.x * gate) - t);
    outFieldS[pos] = gray4((F + e * N.y * gate) - t);
    outRadial[pos] = gray4(clamp((1.0f - F) / max(1.0f - t, 1e-6f), 0.0f, 1.0f));
}

float pe_slope(Texture2D<float4> t, int2 p, int2 n)
{
    float gx = (load_wrapped(t, p + int2(1, 0), n).r - load_wrapped(t, p + int2(-1, 0), n).r) * 0.5f;
    float gy = (load_wrapped(t, p + int2(0, 1), n).r - load_wrapped(t, p + int2(0, -1), n).r) * 0.5f;
    return max(sqrt(gx * gx + gy * gy), 1e-6f);
}

[numthreads(8, 8, 1)]
void PatchEdge(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaPatchEdgeParams p = paramsBuf.Load<PatinaPatchEdgeParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> fieldTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> fieldSTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> interiorTex = ResourceDescriptorHeap[gRoot.InputSrv2];
    Texture2D<float4> radialTex = ResourceDescriptorHeap[gRoot.InputSrv3];

    RWTexture2D<float4> outMask = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outRim = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav2];

    int2 n = int2(ctx.Size);
    int2 pos = int2(gid.xy);
    float h = fieldTex.Load(int3(pos, 0)).r;
    float mask = clamp(0.5f + h / pe_slope(fieldTex, pos, n), 0.0f, 1.0f);
    float D = max(fieldSTex.Load(int3(pos, 0)).r, 0.0f) / pe_slope(fieldSTex, pos, n);
    float r = clamp(D / max(p.RimTexels, 1e-3f), 0.0f, 1.0f);
    float q = 1.0f - r;
    float tone = (p.HasInterior == 1u) ? (0.6f + 0.4f * interiorTex.Load(int3(pos, 0)).r) : 1.0f;
    float sm = r * r * (3.0f - 2.0f * r);
    float mk = mask;
    if (p.Feather > 0.0f)
    {
        float g = (p.HasInterior == 1u) ? interiorTex.Load(int3(pos, 0)).r : 0.5f;
        float t = clamp((1.0f - radialTex.Load(int3(pos, 0)).r) / p.Feather, 0.0f, 1.0f);
        float k = clamp(t + 0.8f * (g - 0.5f) * (1.0f - t), 0.0f, 1.0f);
        mk = mask * (k * k * (3.0f - 2.0f * k));
    }

    outMask[pos] = gray4(mk);
    outRim[pos] = gray4(mask * (q * q));
    outHeight[pos] = gray4(mask * sm * tone);
}
