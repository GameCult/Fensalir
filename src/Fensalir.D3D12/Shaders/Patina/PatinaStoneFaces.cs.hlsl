// SM 6.6 Patina stone_faces kernels: Crumb, Face, Plane, Out.
// Mirrors patina/tex/wgsl/pattern/{stone_crumb,stone_faces,stone_plane,stone_faces_out}.wgsl.

#include "PatinaDetailExt.hlsl"

struct PatinaStoneFacesParams
{
    float Size;
    float Proud;
    float Uneven;
    float Broken;
    float Rough;
    float Layered;
    float Pitted;
    float Ragged;
    float Worn;
    float Cracks;
    float Joint;
    uint Seed;
    int F;
    int F7;
    uint HasBedding;
    uint HasOut;
    uint ConstFlags; // bit0=bedding, bit1=out
    float ConstBedding;
    float ConstOut;
    float Smallest;
    float Narrowest;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

static const float SF_G = 2.1f;
static const int2 SF_FREE = int2(16384, 16384);

float sf_draw(uint key, uint k)
{
    return u01(hash2(key, k, 77u));
}

float sf_noise(uint key, float2 x, int octaves, float gain, float cell)
{
    float2 c = x;
    float sz = cell;
    float amp = 1.0f;
    float acc = 0.0f;
    float total = 0.0f;
    for (int o = 0; o < octaves; o++)
    {
        float w = clamp(2.0f - 2.0f / sz, 0.0f, 1.0f);
        if (w > 0.0f)
        {
            acc = acc + amp * w * fr_perlin(hash_seed(key, uint(o)), c, SF_FREE);
        }
        total = total + amp;
        amp = amp * gain;
        sz = sz * 0.5f;
        c = float2(1.6f * c.x - 1.2f * c.y, 1.2f * c.x + 1.6f * c.y) + 0.37f;
    }
    return SF_G * acc / total;
}

float2 sf_planes(uint key, float2 x, float tilt, float crisp)
{
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float d1 = 9.0f;
    float d2 = 9.0f;
    float2 a = float2(0.0f, 0.0f);
    float2 b = float2(0.0f, 0.0f);
    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            uint h = hash2(key, uint(wrap_coord(i.x + gx, SF_FREE.x)), uint(wrap_coord(i.y + gy, SF_FREE.y)));
            float2 d = f - float2(float(gx) + u01(hash2(h, 0u, 0u)), float(gy) + u01(hash2(h, 1u, 0u)));
            float r = dot(d, d);
            if (r >= d2)
            {
                continue;
            }
            float2 v = float2(
                u01(hash2(h, 2u, 0u)) - 0.5f + 2.0f * tilt * (d.x * (u01(hash2(h, 3u, 0u)) - 0.5f) + d.y * (u01(hash2(h, 4u, 0u)) - 0.5f)),
                u01(hash2(h, 5u, 0u)) - 0.5f);
            if (r < d1)
            {
                d2 = d1;
                b = a;
                d1 = r;
                a = v;
            }
            else
            {
                d2 = r;
                b = v;
            }
        }
    }
    float t = 0.5f + 0.5f * fr_smooth(0.0f, crisp, sqrt(d2) - sqrt(d1));
    return b + (a - b) * t;
}

float sf_minerals(uint key, float2 uv, int n, float W)
{
    float acc = 0.0f;
    for (int o = 0; o < 3; o++)
    {
        int m = n >> uint(o);
        float w = clamp(2.0f - 1.3f * float(m) / W, 0.0f, 1.0f);
        uint k = hash_seed(key, uint(o));
        float2 x = uv * float(m) + 0.8f * float2(
            fr_noise(hash_seed(k, 1u), uv, m, 1, 0.5f, W),
            fr_noise(hash_seed(k, 2u), uv, m, 1, 0.5f, W));
        int2 i = int2(floor(x));
        float2 f = x - floor(x);
        float d1 = 9.0f;
        float d2 = 9.0f;
        float a = 0.5f;
        float b = 0.5f;
        for (int gy = -1; gy <= 1; gy++)
        {
            for (int gx = -1; gx <= 1; gx++)
            {
                uint h = hash2(k, uint(wrap_coord(i.x + gx, m)), uint(wrap_coord(i.y + gy, m)));
                float2 d = f - float2(float(gx) + u01(hash2(h, 0u, 0u)), float(gy) + u01(hash2(h, 1u, 0u)));
                float r = dot(d, d);
                if (r >= d2)
                {
                    continue;
                }
                float v = u01(hash2(h, 5u, 0u));
                if (r < d1)
                {
                    d2 = d1;
                    b = a;
                    d1 = r;
                    a = v;
                }
                else
                {
                    d2 = r;
                    b = v;
                }
            }
        }
        float t = 0.5f + 0.5f * fr_smooth(0.0f, 0.25f, sqrt(d2) - sqrt(d1));
        float v2 = b + (a - b) * t - 0.5f;
        acc = acc + w * v2 * (0.5f + 2.0f * v2 * v2) * 1.2f;
    }
    return acc;
}

float sf_ridge(uint key, float2 x, int octaves, float cell)
{
    float2 c = x;
    float sz = cell;
    float amp = 1.0f;
    float acc = 0.0f;
    float total = 0.0f;
    for (int o = 0; o < octaves; o++)
    {
        float w = clamp(2.0f - 2.0f / sz, 0.0f, 1.0f);
        if (w > 0.0f)
        {
            acc = acc + amp * w * (0.6f - 3.0f * abs(fr_perlin(hash_seed(key, uint(o)), c, SF_FREE)));
        }
        total = total + amp;
        amp = amp * 0.5f;
        sz = sz * 0.5f;
        c = float2(1.6f * c.x - 1.2f * c.y, 1.2f * c.x + 1.6f * c.y) + 0.37f;
    }
    return acc / total;
}

[numthreads(8, 8, 1)]
void Crumb(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaStoneFacesParams p = paramsBuf.Load<PatinaStoneFacesParams>(gRoot.ParamsByteOffset);

    Texture2D<uint4> piecesTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> reachTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> nearTex = ResourceDescriptorHeap[gRoot.InputSrv2];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outTidy = ResourceDescriptorHeap[gRoot.OutputUav1];

    int2 pos = int2(gid.xy);
    float4 b = reachTex.Load(int3(pos, 0));
    uint me = piecesTex.Load(int3(pos, 0)).r;
    bool keep = (me == 0u) || (max(b.x + b.z, b.y + b.w) + 1.0f >= p.Smallest && min(b.x + b.z, b.y + b.w) + 1.0f >= p.Narrowest);
    int2 q = int2(nearTex.Load(int3(pos, 0)).rg);
    outDst[pos] = gray4(keep ? 1.0f : 0.0f);
    uint fallbackId = (q.x >= 0) ? piecesTex.Load(int3(q, 0)).r : me;
    outTidy[pos] = uint4((keep || q.x < 0) ? me : fallbackId, 0u, 0u, 0u);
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
    PatinaStoneFacesParams p = paramsBuf.Load<PatinaStoneFacesParams>(gRoot.ParamsByteOffset);

    Texture2D<uint4> piecesTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> nearTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> reachTex = ResourceDescriptorHeap[gRoot.InputSrv2];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outNumber = ResourceDescriptorHeap[gRoot.OutputUav1];

    int2 pos = int2(gid.xy);
    int2 n = int2(ctx.Size);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    float U = p.Size / 11.0f;
    int f8 = p.F;
    uint s = hash_seed(ctx.Seed, p.Seed);

    float w1 = SF_G * fr_noise(hash_seed(s, 1u), uv, f8, 3, 0.5f, W);
    float w2 = SF_G * fr_noise(hash_seed(s, 2u), uv, f8, 3, 0.5f, W);
    float w3 = SF_G * fr_noise(hash_seed(s, 3u), uv, f8 * 5, 4, 0.6f, W);
    float w4 = SF_G * fr_noise(hash_seed(s, 4u), uv, f8 * 5, 4, 0.6f, W);
    float2 push = p.Ragged * U * float2(0.9f * w1 + 0.45f * w3, 0.9f * w2 + 0.45f * w4);
    float2 at = float2(pos) + 0.5f + push;
    int2 t = int2(floor(at));
    int2 q = int2(load_wrapped(nearTex, t, n).rg);
    uint own = load_wrapped_u(piecesTex, t, n).r;
    int2 o = t;
    float bd = 40.0f * U;
    if (q.x >= 0)
    {
        int2 tw = wrap_coord2(t, n);
        float2 dq = float2(float(wrap_delta(tw.x - q.x, n.x)), float(wrap_delta_y(tw.y - q.y, n.y)));
        float away = length(dq + at - float2(t) - 0.5f);
        bd = away + 0.5f;
        if (own == 0u)
        {
            bd = 0.5f - away;
            o = t - int2(dq);
            own = load_wrapped_u(piecesTex, q, n).r;
        }
    }
    bd = (bd - 0.5f * p.Joint) / U;
    if (own == 0u)
    {
        outDst[pos] = float4(-60.0f, 1.0f, 0.0f, -8.0f);
        outNumber[pos] = uint4(0u, 0u, 0u, 0u);
        return;
    }

    float4 box = load_wrapped(reachTex, o, n);
    float2 halfSize = 0.5f * (box.xy + box.zw + 1.0f) / U;
    float2 l = (0.5f * (box.xy - box.zw) + float2(pos - o)) / U;
    uint key = hash_seed(hash_seed(s, 9u), own);

    float lay = fr_smooth(-0.12f, 0.12f, p.Layered * 1.24f - 0.12f - sf_draw(key, 1u)) * (0.65f + 0.35f * sf_draw(key, 2u));
    if (p.HasBedding == 1u)
    {
        float bedVal = p.ConstBedding;
        if ((p.ConstFlags & 1u) == 0u)
        {
            Texture2D<float4> beddingTex = ResourceDescriptorHeap[gRoot.InputSrv3];
            bedVal = beddingTex.Load(int3(pos, 0)).r;
        }
        lay = clamp(bedVal, 0.0f, 1.0f);
    }
    float pit = fr_smooth(-0.12f, 0.12f, p.Pitted * 1.24f - 0.12f - sf_draw(key, 3u)) * (0.5f + 0.5f * sf_draw(key, 4u));
    float hi = 48.0f * p.Proud * (1.0f + 1.1f * p.Uneven * (sf_draw(key, 5u) - 0.5f));
    hi = hi * clamp(0.5f + 0.09f * min(halfSize.x, halfSize.y), 0.5f, 1.0f);
    if (p.HasOut == 1u)
    {
        float standVal = p.ConstOut;
        if ((p.ConstFlags & 2u) == 0u)
        {
            Texture2D<float4> standTex = ResourceDescriptorHeap[gRoot.InputSrv4];
            standVal = standTex.Load(int3(pos, 0)).r;
        }
        hi = 96.0f * p.Proud * standVal;
    }
    float lean = 14.0f * p.Uneven * (l.x / max(halfSize.x, 1.0f) * (sf_draw(key, 6u) - 0.5f) + l.y / max(halfSize.y, 1.0f) * (sf_draw(key, 7u) - 0.5f));
    float turn = 0.9f * (sf_draw(key, 8u) - 0.5f) * (1.0f - 0.75f * lay);
    if (halfSize.y > 1.7f * halfSize.x)
    {
        turn += 1.5707963f;
    }
    float co = cos(turn);
    float si = sin(turn);
    float2 x = float2(co * l.x + si * l.y, co * l.y - si * l.x);

    float q1 = SF_G * fr_noise(hash_seed(key, 11u), uv, p.F7, 4, 0.5f, W);
    float q2 = SF_G * fr_noise(hash_seed(key, 12u), uv, p.F7, 4, 0.5f, W);
    float q3 = 1.5f * fr_noise(hash_seed(key, 13u), uv, f8 * 10, 1, 0.5f, W);
    float q4 = 1.5f * fr_noise(hash_seed(key, 14u), uv, f8 * 10, 1, 0.5f, W);
    float2 q12 = float2(q1, q2);
    float2 q34 = float2(q3, q4);
    float2 flat = float2(1.0f, 1.0f + 1.4f * lay);
    float crisp = 0.04f + 0.22f * fr_smooth(-0.3f, 0.6f, w2 + 0.5f * w3) + 0.3f * p.Worn;
    float2 fa = sf_planes(hash_seed(key, 21u), (x + 2.2f * q12) / 11.0f * flat, 1.0f, crisp);
    float2 fb = sf_planes(hash_seed(key, 22u), (x + 1.2f * q12 + 0.3f * q34) / 4.0f * flat, 1.2f, crisp);
    float2 fc = sf_planes(hash_seed(key, 23u), (x + 0.35f * q34) / 1.3f * flat, 1.3f, 0.10f + crisp);

    float beds = 0.0f;
    float bedShade = 0.0f;
    float slit = 0.0f;
    if (lay > 0.0f)
    {
        float y = x.y * 0.48f + 1.5f * sf_noise(hash_seed(key, 31u), x / float2(11.0f, 8.0f), 4, 0.5f, 8.0f * U)
            + 0.18f * sf_noise(hash_seed(key, 32u), x * float2(0.9f, 2.0f), 1, 0.5f, 0.5f * U);
        float j = floor(y);
        float r = y - j;
        uint ka = hash_seed(key, 33u);
        float la = u01(hash2(ka, uint(wrap_coord(int(j), SF_FREE.x)), 0u));
        float lb = u01(hash2(ka, uint(wrap_coord(int(j) + 1, SF_FREE.x)), 0u));
        float bedStep = la + (lb - la) * fr_smooth(0.80f, 1.0f, r);
        slit = exp(-abs(r - 0.9f) * 18.0f) * fr_smooth(-0.2f, 0.5f, 1.5f * fr_perlin(hash_seed(key, 34u), float2(x.x / 5.0f, j * 3.7f + 0.5f), SF_FREE));
        float fineBed = sf_noise(hash_seed(key, 35u), x * float2(0.476f, 1.15f) + 0.4f * q34, 5, 0.6f, 0.87f * U);
        beds = lay * (19.0f * (bedStep - 0.5f - 0.35f * slit) + 4.0f * fineBed);
        bedShade = lay * (0.42f * (bedStep - 0.5f) * (1.0f - 0.3f * r) + 0.15f * fineBed);
    }

    float md = SF_G * fr_noise(hash_seed(key, 41u), uv, int(float(f8) * 3.64f + 0.5f), 6, 0.6f, W);
    float rd = sf_ridge(hash_seed(key, 42u), x / 5.0f * flat, 4, 5.0f * U / flat.y);
    float fi = 0.75f * dt_pink(hash_seed(key, 43u), uv, f8 * 16, W);
    float mineral = sf_minerals(hash_seed(key, 48u), uv, f8 * 40, W);
    float cr = sf_ridge(hash_seed(key, 44u), x * 2.2f, 3, U / 2.2f);
    float hollow = 0.0f;
    if (pit > 0.0f)
    {
        float z = SF_G * fr_noise(hash_seed(key, 45u), uv, int(float(f8) * 2.8f + 0.5f), 6, 0.62f, W)
            + 0.35f * 1.5f * fr_noise(hash_seed(key, 46u), uv, p.F7, 1, 0.5f, W);
        hollow = pit * fr_smooth(0.12f, 0.70f, z);
    }
    float crack = dt_hairline(hash_seed(key, 47u), uv + 0.35f * U / W * q34, f8, p.Cracks * (0.4f + 0.6f * sf_draw(key, 9u)), 0.09f * U, W);
    float grit = fr_smooth(-0.4f, 0.4f, q2 + 0.8f * fb.y + 0.4f * md);
    grit = p.Rough * 2.0f * max(grit, 0.6f * pit);
    float big = p.Broken * 1.6667f;
    float ownSize = clamp(min(halfSize.x, halfSize.y) / 10.0f, 0.3f, 1.0f);
    float fineScale = 1.0f - 0.6f * p.Worn;

    float faceVal = hi + lean + 7.0f * q1
        + big * ownSize * ((32.0f - 14.0f * lay) * fa.x + (13.0f - 3.0f * lay) * fb.x)
        + (1.5f + (3.0f + 2.0f * pit) * grit) * fc.x
        + (1.5f + 3.5f * grit) * md
        + 2.2f * rd
        + fineScale * (0.7f + 1.5f * grit) * fi
        + beds
        - 11.0f * hollow
        - 7.0f * crack
        + fineScale * (0.5f + 1.2f * grit) * cr;
    float slope = (12.0f + 44.0f * fr_smooth(-0.45f, 0.35f, w1 + 0.8f * q2)) * (1.0f - 0.7f * p.Worn);
    float rim = 5.0f + slope * (bd + 0.3f + min(big, 1.4f) * 0.55f * (fb.x + 0.4f * fc.x)) + 2.0f * md;
    float k = 2.5f + 14.0f * p.Worn;
    float e = max(0.0f, 1.0f - abs(faceVal - rim) / k);
    float height = max(min(faceVal, rim) - 0.25f * k * e * e, -60.0f);
    float shade = 0.94f + 0.20f * q1 + 0.18f * fa.y + 0.27f * fb.y + 0.17f * fc.y + 0.21f * md + 0.25f * fi
        + (0.08f + 0.26f * sf_draw(key, 10u) * sf_draw(key, 10u)) * mineral
        + 0.12f * cr - 0.45f * crack + bedShade - 0.30f * hollow;

    outDst[pos] = float4(height, shade, clamp(max(crack, max(hollow, lay * slit)), 0.0f, 1.0f), bd);
    outNumber[pos] = uint4(own, 0u, 0u, 0u);
}

[numthreads(8, 8, 1)]
void Plane(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];
    int2 pos = int2(gid.xy);
    outDst[pos] = gray4(max(srcTex.Load(int3(pos, 0)).r, 0.0f));
}

[numthreads(8, 8, 1)]
void Out(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<uint4> numberTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> tightTex = ResourceDescriptorHeap[gRoot.InputSrv2];
    Texture2D<float4> wideTex = ResourceDescriptorHeap[gRoot.InputSrv3];

    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outId = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outTone = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outHoles = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outEdge = ResourceDescriptorHeap[gRoot.OutputUav4];
    RWTexture2D<uint4> outPiece = ResourceDescriptorHeap[gRoot.OutputUav5];

    int2 pos = int2(gid.xy);
    float4 a = srcTex.Load(int3(pos, 0));
    float h = max(a.x, 0.0f);
    float e1 = clamp(h - tightTex.Load(int3(pos, 0)).r, -5.0f, 6.0f);
    float e2 = clamp(h - wideTex.Load(int3(pos, 0)).r, -14.0f, 14.0f);
    float q = 1.0f + 0.045f * e1 + 0.011f * e2;
    uint4 numVal = numberTex.Load(int3(pos, 0));

    outHeight[pos] = gray4(a.x / 176.0f);
    outId[pos] = uint4((a.w > 0.0f) ? numVal.r : 0u, 0u, 0u, 0u);
    outPiece[pos] = numVal;
    outEdge[pos] = gray4(clamp(1.0f - a.w / 2.75f, 0.0f, 1.0f));
    outTone[pos] = gray4(clamp(max(a.y, 0.25f) * q - 0.5f, 0.0f, 1.0f));
    outHoles[pos] = gray4(a.z);
}
