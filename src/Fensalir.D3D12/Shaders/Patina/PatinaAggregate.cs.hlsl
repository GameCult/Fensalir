// SM 6.6 Patina aggregate kernels: Start, Lay, Out.
// Mirrors patina/tex/wgsl/pattern/aggregate_{start,lay,out}.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaAggregateParams
{
    float Size;
    float Smallest;
    float Radius;
    float Share;
    float Proud;
    float Angular;
    float Rough;
    float Depth;
    int Cells;
    uint First;
    uint Level;
    uint Seed;
    uint HasGone;
    uint HasExpose;
    uint ConstFlags; // bit0=gone, bit1=expose
    float ConstGone;
    float ConstExpose;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

static const float AG_FAR = 1e4f;

struct AggregateStone
{
    float d;
    float2 at;
    float r;
    uint h;
    int2 cell;
    float side;
};

float2 ag_shape(uint h, float2 q0, float r, float angular)
{
    float turn = 6.2831853f * u01(hash2(h, 4u, 0u));
    float elong = 1.0f + 0.42f * u01(hash2(h, 5u, 0u));
    float cs = cos(turn);
    float sn = sin(turn);
    float2 q = float2((cs * q0.x + sn * q0.y) / elong, (cs * q0.y - sn * q0.x) * elong);
    float len = length(q);
    float ball = len - 0.86f * r;
    if (len > 1.5f * r)
    {
        return float2(ball, -1.0f);
    }
    uint k = 5u + (hash2(h, 6u, 0u) % 3u);
    float d = -AG_FAR;
    float side = AG_FAR;
    for (uint m = 0u; m < k; m++)
    {
        float a = 6.2831853f * (float(m) + 0.75f * u01(hash2(h, 10u + m, 0u))) / float(k);
        float e = cos(a) * q.x + sin(a) * q.y - r * (0.66f + 0.34f * u01(hash2(h, 20u + m, 0u)));
        d = max(d, e);
        side = min(side, -e * 0.6f * exp(3.4f * u01(hash2(h, 30u + m, 0u))));
    }
    float dome = 1.15f * r * (1.0f - clamp(len / (0.86f * r), 0.0f, 1.0f));
    return float2(ball + (d - ball) * angular, dome + (side - dome) * angular);
}

[numthreads(8, 8, 1)]
void Start(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    RWTexture2D<float4> outNext = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outNumber = ResourceDescriptorHeap[gRoot.OutputUav1];
    int2 pos = int2(gid.xy);
    outNext[pos] = float4(AG_FAR, AG_FAR, 0.0f, 0.0f);
    outNumber[pos] = uint4(0u, 0u, 0u, 0u);
}

[numthreads(8, 8, 1)]
void Lay(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaAggregateParams p = paramsBuf.Load<PatinaAggregateParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> stateTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<uint4> identTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    RWTexture2D<float4> outNext = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outNumber = ResourceDescriptorHeap[gRoot.OutputUav1];

    int2 pos = int2(gid.xy);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    float2 size = float2(ctx.Size);
    int n = p.Cells;
    uint key = hash_seed(hash_seed(ctx.Seed, p.Seed), 100u + p.Level);
    int f = clamp(n / 2, 2, 1024);
    float2 bend = p.Radius * (0.25f + 0.6f * p.Rough) * float2(
        fr_noise(hash_seed(key, 1u), uv, f, 5, 0.55f, W),
        fr_noise(hash_seed(key, 2u), uv, f, 5, 0.55f, W));
    float2 P = uv * size + bend;
    float2 cell = size / float(n);
    int2 ci = int2(floor(P / cell));

    AggregateStone one;
    one.d = AG_FAR;
    one.at = float2(0.0f, 0.0f);
    one.r = 0.0f;
    one.h = 0u;
    one.cell = int2(0, 0);
    one.side = 0.0f;
    float nxt = AG_FAR;

    for (int gy = -1; gy <= 1; gy++)
    {
        for (int gx = -1; gx <= 1; gx++)
        {
            int2 c = ci + int2(gx, gy);
            int2 w = int2(wrap_coord(c.x, n), wrap_coord(c.y, n));
            uint h = hash2(key, uint(w.x), uint(w.y));
            if (u01(hash2(h, 0u, 0u)) >= p.Share)
            {
                continue;
            }
            float2 mid = (float2(c) + 0.08f + 0.84f * float2(u01(hash2(h, 1u, 0u)), u01(hash2(h, 2u, 0u)))) * cell;
            float room = bilinear_wrap_texel(stateTex, mid - 0.5f).x;
            float r = min(p.Radius * (0.72f + 0.28f * u01(hash2(h, 3u, 0u))), 1.05f * room);
            if (r < 0.55f * p.Radius)
            {
                continue;
            }
            float2 sh = ag_shape(h, P - mid, r, p.Angular);
            if (sh.x < one.d)
            {
                nxt = one.d;
                one.d = sh.x;
                one.at = mid;
                one.r = r;
                one.h = h;
                one.cell = w;
                one.side = sh.y;
            }
            else
            {
                nxt = min(nxt, sh.x);
            }
        }
    }

    float4 old = stateTex.Load(int3(pos, 0));
    if (one.d >= old.x)
    {
        outNext[pos] = float4(old.x, min(old.y, one.d), old.zw);
        outNumber[pos] = identTex.Load(int3(pos, 0));
        return;
    }

    uint hOne = one.h;
    int2 there = int2(floor(one.at));
    float stand = p.Proud;
    if (p.HasExpose == 1u)
    {
        float expVal = p.ConstExpose;
        if ((p.ConstFlags & 2u) == 0u)
        {
            Texture2D<float4> exposeTex = ResourceDescriptorHeap[gRoot.InputSrv3];
            expVal = load_wrapped(exposeTex, there, int2(ctx.Size)).r;
        }
        stand = stand * clamp(expVal, 0.0f, 1.0f);
    }

    float2 q = (P - one.at) / one.r;
    float a = 6.2831853f * u01(hash2(hOne, 40u, 0u));
    float lie = stand * (0.10f + 0.75f * u01(hash2(hOne, 41u, 0u)));
    float z = lie + 0.55f * stand * u01(hash2(hOne, 42u, 0u)) * (cos(a) * q.x + sin(a) * q.y);
    for (uint m = 0u; m < 2u; m++)
    {
        float b = 6.2831853f * u01(hash2(hOne, 43u + m, 0u));
        float steep = 0.5f + 1.3f * u01(hash2(hOne, 45u + m, 0u));
        z = min(z, lie + stand * steep * (0.05f + 0.7f * u01(hash2(hOne, 47u + m, 0u)) - cos(b) * q.x - sin(b) * q.y));
    }
    z = lie + (z - lie) * p.Angular;
    z = min(z * one.r, one.side);
    z = z + 0.22f * p.Rough * one.r * fr_noise(hash_seed(hOne, 3u), uv, clamp(int(W / p.Radius), 2, 1024), 5, 0.7f, W);

    float outR = one.r;
    if (p.HasGone == 1u)
    {
        float gVal = p.ConstGone;
        if ((p.ConstFlags & 1u) == 0u)
        {
            Texture2D<float4> goneTex = ResourceDescriptorHeap[gRoot.InputSrv2];
            gVal = load_wrapped(goneTex, there, int2(ctx.Size)).r;
        }
        if (gVal > 0.03f + 0.85f * u01(hash2(hOne, 50u, 0u)))
        {
            outR = -one.r;
        }
    }

    outNext[pos] = float4(one.d, min(old.x, nxt), z, outR);
    outNumber[pos] = uint4(p.First + uint(one.cell.y * n + one.cell.x), 0u, 0u, 0u);
}

[numthreads(8, 8, 1)]
void Out(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaAggregateParams p = paramsBuf.Load<PatinaAggregateParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> stateTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<uint4> identTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outId = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outStone = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outHole = ResourceDescriptorHeap[gRoot.OutputUav3];

    int2 pos = int2(gid.xy);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    float4 s = stateTex.Load(int3(pos, 0));
    uint key = hash_seed(ctx.Seed, p.Seed);
    float stand = p.Proud;
    if (p.HasExpose == 1u)
    {
        float expVal = p.ConstExpose;
        if ((p.ConstFlags & 2u) == 0u)
        {
            Texture2D<float4> exposeTex = ResourceDescriptorHeap[gRoot.InputSrv3];
            expVal = exposeTex.Load(int3(pos, 0)).r;
        }
        stand = stand * clamp(expVal, 0.0f, 1.0f);
    }
    float g = 0.0f;
    if (p.HasGone == 1u)
    {
        float gVal = p.ConstGone;
        if ((p.ConstFlags & 1u) == 0u)
        {
            Texture2D<float4> goneTex = ResourceDescriptorHeap[gRoot.InputSrv2];
            gVal = goneTex.Load(int3(pos, 0)).r;
        }
        g = clamp(gVal, 0.0f, 1.0f);
    }

    float r = abs(s.w);
    bool kept = s.w > 0.0f;
    float d = max(s.x, 0.06f * r + 0.15f - 0.5f * (s.y - s.x));
    float cover = clamp(0.5f - d, 0.0f, 1.0f);
    float grain = fr_noise(hash_seed(key, 5u), uv, clamp(int(1.2f * W / p.Smallest), 2, 1024), 4, 0.8f, W);
    float lump = fr_noise(hash_seed(key, 6u), uv, clamp(int(0.35f * W / p.Size), 2, 1024), 4, 0.6f, W);
    float fine = min(p.Smallest, 0.5f * p.Size);
    float b = fine * (0.15f + 0.85f * p.Rough) * (0.9f * grain + 0.5f * lump * stand);
    float h = b;
    float stone = 0.0f;
    float hole = 0.0f;
    if (kept)
    {
        float rise = (s.z - lump * 0.35f * stand * r) / (0.10f * r + 0.25f);
        stone = cover * clamp(1.0f + rise, 0.0f, 1.0f);
        h = b + (s.z - b) * stone;
    }
    else if (r > 0.0f)
    {
        float bowl = fr_smooth(0.35f, -0.75f * r, d + 0.5f * r * grain);
        hole = bowl * 0.65f;
        h = b - bowl * p.Depth * r * (1.1f + 0.5f * lump);
    }

    float silt = fr_noise(hash_seed(key, 7u), uv, clamp(int(0.12f * W / p.Size), 2, 1024), 6, 0.72f, W);
    float part = fr_smooth(0.30f + 0.45f * stone, 0.65f + 0.30f * stone, g + 0.4f * silt * (1.0f - stone));
    float floorVal = -p.Depth * p.Size * clamp(0.85f - 1.7f * silt, 0.3f, 1.2f);
    h = h + (floorVal - h) * part;
    hole = max(hole, part * clamp(0.9f - 1.3f * silt, 0.45f, 1.0f));
    stone = stone * (1.0f - part);

    outHeight[pos] = gray4(clamp(0.6f + 0.5f * h / p.Size, 0.0f, 1.0f));
    outStone[pos] = gray4(stone);
    outHole[pos] = gray4(hole);
    outId[pos] = uint4((kept && stone > 0.0f) ? identTex.Load(int3(pos, 0)).r : 0u, 0u, 0u, 0u);
}
