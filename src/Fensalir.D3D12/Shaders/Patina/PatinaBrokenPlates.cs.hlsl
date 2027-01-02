// SM 6.6 Patina broken_plates kernels: Start, Size, Out.
// Mirrors patina/tex/wgsl/pattern/{broken_plates_start,broken_plates,broken_plates_out}.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaBrokenPlatesParams
{
    float Radius;
    float Thick;
    float Long;
    float Angle;
    float Stray;
    float Tilt;
    float Share;
    float Patchy;
    float Ragged;
    float Worn;
    float Scars;
    int Cells;
    int Waves;
    uint Tries;
    uint First;
    uint Level;
    uint Seed;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

static const float BP_TAU = 6.2831853f;

float bp_draw(uint h, uint c)
{
    return u01(hash2(h, c, 0u));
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
    RWTexture2D<float4> outRest = ResourceDescriptorHeap[gRoot.OutputUav2];

    int2 pos = int2(gid.xy);
    outNext[pos] = float4(0.0f, 0.0f, 1.0f, 0.0f);
    outNumber[pos] = uint4(0u, 0u, 0u, 0u);
    outRest[pos] = float4(1.0f, 1.0f, 0.0f, 0.0f);
}

[numthreads(8, 8, 1)]
void Size(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaBrokenPlatesParams p = paramsBuf.Load<PatinaBrokenPlatesParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> stateTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<uint4> identTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> depthTex = ResourceDescriptorHeap[gRoot.InputSrv2];
    RWTexture2D<float4> outNext = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outNumber = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outRest = ResourceDescriptorHeap[gRoot.OutputUav2];

    int2 pos = int2(gid.xy);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    float4 was = stateTex.Load(int3(pos, 0));
    uint under = identTex.Load(int3(pos, 0)).r;
    float2 below = depthTex.Load(int3(pos, 0)).rg;
    float stock = below.x;
    float r = p.Radius;
    int n = p.Cells;
    float nf = float(n);
    int f = p.Waves;
    uint s = hash_seed(ctx.Seed, p.Seed);
    uint ks = hash_seed(s, 10u + p.Level);

    float2 bend = float2(
        fr_noise(hash_seed(ks, 80u), uv, 2 * f, 2, 0.5f, W),
        fr_noise(hash_seed(ks, 81u), uv, 2 * f, 2, 0.5f, W));
    float2 fray = float2(
        fr_noise(hash_seed(ks, 82u), uv, 8 * f, 7, 0.5f, W),
        fr_noise(hash_seed(ks, 83u), uv, 8 * f, 7, 0.5f, W));
    float2 at = uv + r * (0.80f * bend + 0.40f * p.Ragged * fray);
    float edge = fr_noise(hash_seed(ks, 84u), uv, 3 * f, 4, 0.55f, W);
    float swell = fr_noise(hash_seed(ks, 85u), uv, f, 4, 0.5f, W);
    float thin = fr_smooth(0.0f, max(2.0f / W, 0.15f * r), was.z);
    float keep = fr_smooth(0.0f, 2.0f / W, below.y);
    int2 cell = int2(floor(at * nf));
    float blunt = 0.10f + 0.4f * p.Worn;

    float up = 0.0f;
    float down = 0.0f;
    float slit = 0.0f;
    uint upId = 0u;
    uint downId = 0u;
    float upLip = 0.0f;
    float downLip = 0.0f;
    float upNext = 0.0f;
    float downNext = 0.0f;
    float upRoom = 0.0f;
    float downRoom = 0.0f;
    float room = was.z;
    float outer = below.y;
    int last = (n < 3) ? 0 : 1;

    for (int gy = -1; gy <= last; gy++)
    {
        for (int gx = -1; gx <= last; gx++)
        {
            int2 c = int2(wrap_coord(cell.x + gx, n), wrap_coord(cell.y + gy, n));
            for (uint k = 0u; k < p.Tries; k++)
            {
                uint h = hash2(hash_seed(ks, 200u + k), uint(c.x), uint(c.y));
                float2 centre = (float2(c) + float2(bp_draw(h, 0u), bp_draw(h, 1u))) / nf;
                float2 d = at - centre;
                d = d - floor(d + 0.5f);
                float a = p.Angle + p.Stray * BP_TAU * (bp_draw(h, 2u) - 0.5f);
                float own = r * (0.65f + 0.35f * bp_draw(h, 3u));
                float e = p.Long * (0.8f + 0.2f * bp_draw(h, 5u));
                float2 q = float2(
                    (d.x * cos(a) - d.y * sin(a)) / own * e,
                    (d.y * cos(a) + d.x * sin(a)) / own / e);
                if (dot(q, q) >= 1.44f)
                {
                    continue;
                }
                float many = p.Share * lerp(
                    1.0f,
                    1.7f * fr_smooth(-0.12f, 0.16f, fr_noise(hash_seed(s, 7u), centre, 3, 4, 0.55f, W)),
                    (p.Level > 0u) ? p.Patchy : 0.0f);
                if (bp_draw(h, 9u) >= many)
                {
                    continue;
                }
                int2 there = min(int2(centre * float2(ctx.Size)), int2(ctx.Size) - int2(1, 1));
                bool scar = bp_draw(h, 8u) < p.Scars;
                if (!scar && identTex.Load(int3(there, 0)).r != under)
                {
                    continue;
                }
                float inside = 9.0f;
                for (uint j = 0u; j < 7u; j++)
                {
                    float th = BP_TAU / 7.0f * (float(j) + 0.7f * (bp_draw(h, 20u + j) - 0.5f));
                    float lineDist = 0.72f + 0.33f * bp_draw(h, 30u + j) - q.x * cos(th) - q.y * sin(th);
                    float nearDist = max(blunt - abs(inside - lineDist), 0.0f) / blunt;
                    inside = min(inside, lineDist) - nearDist * nearDist * blunt * 0.25f;
                }
                float crisp = bp_draw(h, 6u);
                float steep = (1.2f + 14.0f * crisp * crisp) * (1.0f - 0.8f * p.Worn) * clamp(1.0f + 3.5f * edge, 0.2f, 2.5f);
                float drop = min(steep, own * W / (1.5f * e));
                float rise = 1.0f - p.Tilt * (0.5f - 0.5f * clamp(q.x / 0.85f, -1.0f, 1.0f));
                float top = rise * (1.0f + 0.8f * swell);
                float side = drop * inside;
                uint num = p.First + uint(c.y * n + c.x) * p.Tries + k;
                float t = (scar ? keep : thin) * p.Thick * (0.45f + 0.75f * bp_draw(h, 7u));
                if (inside <= 0.0f)
                {
                    room = min(room, -inside * own);
                    if (!scar)
                    {
                        outer = min(outer, -inside * own);
                        slit = max(slit, t * rise * fr_smooth(3.0f, 9.0f, steep) * min(0.05f * own * W, 1.0f)
                                         * fr_smooth(0.0f, 1.5f, -inside * own * W) * (1.0f - fr_smooth(0.0f, 0.05f, -inside)));
                    }
                    continue;
                }
                float m = 0.02f + 0.5f * p.Worn;
                float g = max(m - abs(top - side), 0.0f) / m;
                float z = t * max(min(top, side) - g * g * m * 0.25f, 0.0f);
                if (z <= 0.0f)
                {
                    room = 0.0f;
                    if (!scar)
                    {
                        outer = 0.0f;
                    }
                    continue;
                }
                float lip = fr_smooth(0.0f, 0.25f, top - side);
                if (scar)
                {
                    if (z > down)
                    {
                        downNext = down;
                        down = z;
                        downId = num;
                        downLip = lip;
                        downRoom = inside * own;
                    }
                    else
                    {
                        downNext = max(downNext, z);
                    }
                }
                else if (z > up)
                {
                    upNext = up;
                    up = z;
                    upId = num;
                    upLip = lip;
                    upRoom = inside * own;
                }
                else
                {
                    upNext = max(upNext, z);
                }
            }
        }
    }

    float4 resOut = float4(was.xy, room, was.w);
    down = min(down, 0.9f * stock);
    float safeThick = max(p.Thick, 1e-6f);
    if (p.Thick > 1e-6f)
    {
        slit = slit * (1.0f - fr_smooth(0.0f, 0.08f * p.Thick, up));
    }
    else if (up > 0.0f)
    {
        slit = 0.0f;
    }
    uint id = under;
    float rest = stock;
    if (up > 0.0f)
    {
        float open = (p.Thick > 1e-6f) ? (1.0f - fr_smooth(0.0f, 0.3f * p.Thick, up)) : 0.0f;
        resOut = float4(
            was.x + up - open * (down + 0.35f * slit),
            upLip,
            min(was.z, min(upRoom, (up - upNext) / safeThick * r)),
            0.0f);
        id = upId;
        rest = up;
        outer = 1.0f;
    }
    else
    {
        if (down > 0.0f)
        {
            resOut = float4(
                was.x - down,
                2.0f + downLip,
                min(room, min(downRoom, (down - downNext) / safeThick * r)),
                was.w);
            id = downId;
            rest = stock - down;
        }
        resOut.x = resOut.x - 0.35f * slit;
        resOut.w = max(resOut.w, min(slit * 3.0f, 1.0f));
    }

    outNext[pos] = resOut;
    outNumber[pos] = uint4(id, 0u, 0u, 0u);
    outRest[pos] = float4(rest, outer, 0.0f, 0.0f);
}

[numthreads(8, 8, 1)]
void Out(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    Texture2D<float4> stateTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<uint4> identTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outId = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outLip = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outScar = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outGap = ResourceDescriptorHeap[gRoot.OutputUav4];

    int2 pos = int2(gid.xy);
    float4 s = stateTex.Load(int3(pos, 0));
    outHeight[pos] = gray4(clamp((s.x + 0.6f) / 2.2f, 0.0f, 1.0f));
    outId[pos] = identTex.Load(int3(pos, 0));
    float hollow = (s.y >= 1.5f) ? 1.0f : 0.0f;
    outLip[pos] = gray4(clamp(s.y - 2.0f * hollow, 0.0f, 1.0f));
    outScar[pos] = gray4(hollow);
    outGap[pos] = gray4(clamp(s.w, 0.0f, 1.0f));
}
