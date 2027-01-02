// SM 6.6 Patina rocks kernel.
// Mirrors patina/tex/wgsl/pattern/rocks.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaRocksParams
{
    float SizeTexels;
    float SmallestTexels;
    float Chunky;
    float Rough;
    float Rounding;
    uint Seed;
    uint Layers;
    uint HasDensity;
    uint HasConstDensity;
    float ConstDensity;
    uint Pad0;
    uint Pad1;
};

static const float ROCKS_TAU = 6.2831853f;
static const float ROCKS_REACH2 = 3.0625f;
static const float ROCKS_BEND = 0.30f;
static const float ROCKS_FRAY = 0.05f;
static const float ROCKS_BREAK = 0.025f;
static const float ROCKS_CURVE = 0.20f;
static const float ROCKS_CHIP = 0.10f;
static const float ROCKS_HACKLE = 0.75f;
static const float ROCKS_TALL = -0.38f;

float rocks_draw(uint h, uint c)
{
    return u01(hash2(h, c, 0u));
}

float rocks_smin(float a, float b, float k)
{
    float h = max(k - abs(a - b), 0.0f) / k;
    return min(a, b) - h * h * k * 0.25f;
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
    PatinaRocksParams p = paramsBuf.Load<PatinaRocksParams>(gRoot.ParamsByteOffset);
    StructuredBuffer<float4> table = ResourceDescriptorHeap[gRoot.TableSrv];

    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outId = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<uint4> outFace = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outGround = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outLarge = ResourceDescriptorHeap[gRoot.OutputUav4];
    RWTexture2D<float4> outUv = ResourceDescriptorHeap[gRoot.OutputUav5];

    int2 pos = int2(gid.xy);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    uint s = hash_seed(ctx.Seed, p.Seed);
    float size = p.SizeTexels / W;
    float smallest = min(p.SmallestTexels, p.SizeTexels) / W;
    float chunky = 0.15f + 0.60f * p.Chunky;
    float rough = 0.30f * p.Rough;
    float blunt = 0.03f + 0.6f * p.Rounding;
    float worn = fr_smooth(0.0f, 0.8f, p.Rounding);
    uint kg = hash_seed(s, 900u);
    int grit = int(floor(0.5f / smallest + 0.5f));
    float best = size * 0.07f * fr_noise(kg, uv, 3, 6, 0.5f, W)
               + smallest * 0.5f
               + smallest * 1.1f * fr_noise(hash_seed(s, 902u), uv, grit, 6, 0.65f, W);
    uint ident = 0u;
    uint facet = 0u;
    float radius = 0.0f;
    float2 localUv = float2(0.5f, 0.5f);

    for (uint k = 0u; k < p.Layers; k++)
    {
        float4 head = table[k];
        int n = int(head.x);
        float nf = head.x;
        uint ks = hash_seed(s, 10u + k);
        float2 bend = float2(
            fr_noise(hash_seed(ks, 80u), uv, n * 2, 2, 0.5f, W),
            fr_noise(hash_seed(ks, 81u), uv, n * 2, 2, 0.5f, W));
        float2 fray = float2(
            fr_noise(hash_seed(ks, 82u), uv, n * 6, 5, 0.6f, W),
            fr_noise(hash_seed(ks, 83u), uv, n * 6, 5, 0.6f, W));
        float2 at = uv + head.z * (ROCKS_BEND * bend + ROCKS_FRAY * p.Rough * fray);
        float melt = blunt + ROCKS_BREAK * fr_smooth(-0.08f, 0.22f, fr_noise(hash_seed(ks, 84u), uv, n * 3, 3, 0.5f, W));
        int2 cell = int2(floor(at * nf));

        for (int gy = -1; gy <= 1; gy++)
        {
            for (int gx = -1; gx <= 1; gx++)
            {
                int2 c = int2(wrap_coord(cell.x + gx, n), wrap_coord(cell.y + gy, n));
                uint idx = uint(head.y) + uint(c.y * n + c.x);
                float4 stone = table[p.Layers + idx];
                float r = stone.x;
                if (r <= 0.0f)
                {
                    continue;
                }
                uint h = hash2(ks, uint(c.x), uint(c.y));
                float2 centre = (float2(c) + float2(rocks_draw(h, 0u), rocks_draw(h, 1u))) / nf;
                float2 d = at - centre;
                float2 turns = floor(d + 0.5f);
                d = (d - turns) / r;
                if (dot(d, d) >= ROCKS_REACH2)
                {
                    continue;
                }
                if (p.HasDensity == 1u)
                {
                    float densVal = p.ConstDensity;
                    if (p.HasConstDensity == 0u)
                    {
                        Texture2D<float4> densityTex = ResourceDescriptorHeap[gRoot.InputSrv0];
                        int2 there = min(int2(stamp_home(centre * float2(ctx.Size), turns, float2(ctx.Size))), int2(ctx.Size) - int2(1, 1));
                        densVal = densityTex.Load(int3(there, 0)).r;
                    }
                    if (rocks_draw(h, 9u) >= densVal)
                    {
                        continue;
                    }
                }
                float a = ROCKS_TAU * rocks_draw(h, 4u);
                float el = sqrt(1.0f + 1.3f * rocks_draw(h, 5u) * rocks_draw(h, 5u));
                float2 q = float2((d.x * cos(a) + d.y * sin(a)) / el, (d.y * cos(a) - d.x * sin(a)) * el);

                float sides = 0.0f;
                uint face = 0u;
                float lowest = 1e9f;
                for (uint j = 0u; j < 7u; j++)
                {
                    float th = ROCKS_TAU / 7.0f * (float(j) + 0.85f * (rocks_draw(h, 20u + j) - 0.5f));
                    float o = rocks_draw(h, 40u + j);
                    float rawSteep = (o < 0.15f) ? (0.7f + 4.0f * o) : (4.0f + 10.0f * o);
                    float steep = lerp(rawSteep, 1.4f + 0.8f * o, worn);
                    float t = q.y * cos(th) - q.x * sin(th);
                    float zSide = steep * (0.92f + 0.16f * worn + 0.26f * rocks_draw(h, 30u + j)
                                - q.x * cos(th) - q.y * sin(th)
                                - (ROCKS_CURVE * rocks_draw(h, 90u + j) - 0.3f * ROCKS_CURVE) * t * t) - 0.04f;
                    sides = (j == 0u) ? zSide : rocks_smin(sides, zSide, melt);
                    if (zSide < lowest)
                    {
                        lowest = zSide;
                        face = j;
                    }
                }

                float low = size * 0.07f * fr_noise(kg, centre, 3, 6, 0.5f, W) + chunky * 1.45f * stone.y;
                if (low + r * (sides + 0.85f * rough) <= best)
                {
                    continue;
                }

                float rel = r / size;
                float tilt = (0.45f - 0.12f * rel) * rocks_draw(h, 80u);
                float ta = ROCKS_TAU * rocks_draw(h, 81u);
                float2 slope = tilt * float2(cos(ta), sin(ta))
                             + 0.5f * float2(stone.z * cos(a) + stone.w * sin(a), stone.w * cos(a) - stone.z * sin(a));
                float lift = 0.20f * (0.55f + 0.9f * rocks_draw(h, 6u)) + 0.78f * sqrt(dot(slope, slope)) + 0.45f * worn;
                float lean = dot(q, slope);
                float turn = rocks_draw(h, 82u);
                float tall = chunky * 1.45f * pow(rel, ROCKS_TALL);

                float top = 0.0f;
                for (uint j2 = 0u; j2 < 5u; j2++)
                {
                    float th = ROCKS_TAU * (turn + (float(j2) + 0.8f * (rocks_draw(h, 50u + j2) - 0.5f)) / 5.0f);
                    float o = rocks_draw(h, 60u + j2);
                    float m = (j2 == 0u) ? (0.04f + 0.14f * o) : (0.22f + 0.80f * o * o);
                    float ridge = (j2 == 0u) ? 0.0f : (0.04f + 0.56f * rocks_draw(h, 110u + j2));
                    float zTop = lift + m * ridge - lean - m * (q.x * cos(th) + q.y * sin(th))
                               - (1.4f * ROCKS_CURVE * rocks_draw(h, 100u + j2) - 0.45f * ROCKS_CURVE) * dot(q, q);
                    top = (j2 == 0u) ? zTop : rocks_smin(top, zTop, melt);
                    if (zTop * tall < lowest)
                    {
                        lowest = zTop * tall;
                        face = 7u + j2;
                    }
                }

                top = top * tall;
                float z = rocks_smin(sides, top, melt);
                float arris = max(1.0f - abs(sides - top) / 0.4f, 0.0f);
                if (low + r * (z + 0.85f * rough) <= best)
                {
                    continue;
                }

                uint num = uint(head.w) + 1u + uint(c.y * n + c.x);
                uint key = hash_seed(hash_seed(s, 5u), num);
                float n1 = fr_noise(key, uv, n, 10, 0.55f, W);
                float n2 = fr_noise(hash_seed(key, 1u), uv, n * 2, 7, 0.55f, W);
                float n3 = fr_noise(hash_seed(key, 2u), uv, n * 4, 8, 0.62f, W);
                z = low + r * (z + rough * (
                    n1
                    - 0.17f * fr_smooth(0.0f, 0.10f, n2 - 0.05f)
                    - 0.17f * fr_smooth(0.0f, 0.08f, n1 - 0.08f)
                    - ROCKS_CHIP * arris * fr_smooth(-0.02f, 0.10f, n2)
                    + ROCKS_HACKLE * (0.25f + 0.75f * rocks_draw(h, 83u)) * (0.10f - abs(n3))));

                if (z > best)
                {
                    best = z;
                    ident = num;
                    facet = num * 16u + face;
                    radius = r;
                    localUv = float2(0.5f, 0.5f) + 0.3f * q;
                }
            }
        }
    }

    bool there = ident > 0u;
    float relSize = clamp(1.0f - log(size / max(radius, 1e-9f)) / max(log(size / smallest), 1e-3f), 0.0f, 1.0f);
    outHeight[pos] = gray4(clamp(0.25f + best / size, 0.0f, 1.0f));
    outId[pos] = uint4(ident, 0u, 0u, 0u);
    outFace[pos] = uint4(facet, 0u, 0u, 0u);
    outGround[pos] = gray4(there ? 0.0f : 1.0f);
    outLarge[pos] = gray4(there ? relSize : 0.0f);
    outUv[pos] = float4(clamp(localUv, float2(0.0f, 0.0f), float2(1.0f, 1.0f)), 0.0f, 0.0f);
}
