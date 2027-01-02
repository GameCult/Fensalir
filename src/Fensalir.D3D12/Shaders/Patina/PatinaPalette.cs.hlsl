// SM 6.6 Patina palette kernel.
// Mirrors patina/tex/wgsl/colour/palette.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaPaletteParams
{
    float Pieces;
    float Gain;
    float Norm;
    float Blend;
    uint Seed;
    uint Cells;
    uint Grains;
    float Single;
    float Speckle;
    uint HasId;
    uint TableCount;
    uint Pad0;
};

static const float PALETTE_TONE = 0.5f;
static const float PALETTE_BEND = 0.35f;
static const float PALETTE_UNEVEN = 1.1f;

float palette_field(uint key, uint octaves, float gain, float2 uv, uint finest, uint baseCells)
{
    float total = 0.0f;
    float amp = 1.0f;
    for (uint o = 0u; o < octaves; o++)
    {
        uint f = baseCells << o;
        float w = noise_octave_weight(o, f, finest, 2.236068f);
        if (w <= 0.0f)
        {
            break;
        }
        uint sk = hash_seed(key, o);
        float2 q = uv * float(f);
        float2 at = ((o % 2u) == 0u)
            ? float2(2.0f * q.x + q.y, 2.0f * q.y - q.x + float(f))
            : float2(2.0f * q.x - q.y + float(f), q.x + 2.0f * q.y);
        total += amp * w * noise_perlin_tilted(sk, at + noise_lattice_offset(sk), f, o);
        amp *= gain;
    }
    return total;
}

float4 palette_grain_draw(uint key, float2 uv, int n, float W)
{
    float2 bend = float2(
        fr_noise(hash_seed(key, 91u), uv, n * 2, 2, 0.5f, W),
        fr_noise(hash_seed(key, 92u), uv, n * 2, 2, 0.5f, W));
    float2 x = uv * float(n) + PALETTE_BEND * bend;
    int2 i = int2(floor(x));
    float2 f = x - floor(x);
    float nearDist = 1e9f;
    float4 res = float4(0.0f, 0.0f, 0.0f, 0.0f);
    for (int gy = -2; gy <= 2; gy++)
    {
        for (int gx = -2; gx <= 2; gx++)
        {
            uint h = hash2(key, uint(wrap_coord(i.x + gx, n)), uint(wrap_coord(i.y + gy, n)));
            float2 d = float2(
                float(gx) + u01(hash2(h, 0u, 0u)) - f.x,
                float(gy) + u01(hash2(h, 1u, 0u)) - f.y);
            float reach = 0.55f + 0.9f * u01(hash2(h, 4u, 0u));
            float far = dot(d, d) / (reach * reach);
            if (far < nearDist)
            {
                nearDist = far;
                float2 c = (x + d) / float(n);
                res = float4(u01(hash2(h, 2u, 0u)), u01(hash2(h, 3u, 0u)), c - floor(c));
            }
        }
    }
    return res;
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
    PatinaPaletteParams p = paramsBuf.Load<PatinaPaletteParams>(gRoot.ParamsByteOffset);

    StructuredBuffer<float4> table = ResourceDescriptorHeap[gRoot.TableSrv];
    RWTexture2D<float4> outColor = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outPick = ResourceDescriptorHeap[gRoot.OutputUav1];

    int2 pos = int2(gid.xy);
    uint n = p.TableCount;
    uint s = hash_seed(ctx.Seed, p.Seed);
    uint ident = 0u;
    float pieces = 0.0f;
    if (p.HasId == 1u)
    {
        Texture2D<uint4> idTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        ident = idTex.Load(int3(pos, 0)).r;
        pieces = p.Pieces;
    }

    float gain = p.Gain;
    float norm = p.Norm;
    float2 uv = (float2(gid.xy) + 0.5f) / float2(ctx.Size);
    uint finest = ctx.Size.x;
    float4 grain = float4(0.0f, 0.0f, 0.0f, 0.0f);
    if (p.Single > 0.0f)
    {
        grain = palette_grain_draw(hash2(hash_seed(s, 51u), ident, 3u), uv, int(p.Grains), float(ctx.Size.x));
        if (p.Single >= 1.0f)
        {
            uv = grain.zw;
            finest = p.Grains;
        }
    }

    float score[16];
    float best = -1e9f;
    uint pick = 0u;
    for (uint k = 0u; k < n; k++)
    {
        uint key = hash2(hash_seed(s, k), ident, 3u);
        float total = palette_field(key, 13u, gain, uv, finest, p.Cells);
        float liking = 2.0f * (u01(hash2(key, 91u, 0u)) + u01(hash2(key, 92u, 0u)) + u01(hash2(key, 93u, 0u)) - 1.5f);
        float sc = table[k].x + sqrt(1.0f - pieces) * norm * total + sqrt(pieces) * liking;
        score[k] = sc;
        if (sc > best)
        {
            best = sc;
            pick = k + 1u;
        }
    }

    float soft = (0.04f + 0.60f * p.Blend) * exp(
        PALETTE_UNEVEN * sqrt(1.0f - pieces) * norm *
        palette_field(hash2(hash_seed(s, 50u), ident, 3u), 4u, gain, uv, finest, p.Cells));

    float3 colour = float3(0.0f, 0.0f, 0.0f);
    float sum = 0.0f;
    for (uint k2 = 0u; k2 < n; k2++)
    {
        float w = exp((score[k2] - best) / soft);
        score[k2] = w;
        colour += w * table[k2].yzw;
        sum += w;
    }
    colour /= sum;

    if (p.Single > 0.0f)
    {
        float draw = sum * grain.x;
        uint own = n - 1u;
        float upto = 0.0f;
        float3 one = table[0].yzw;
        for (uint k3 = 0u; k3 + 1u < n; k3++)
        {
            upto += score[k3];
            if (upto > draw && own == n - 1u)
            {
                own = k3;
            }
            one += (table[k3 + 1u].yzw - table[k3].yzw) * clamp((draw - upto) / (0.05f * sum) + 0.5f, 0.0f, 1.0f);
        }
        colour += p.Single * p.Speckle * (one * (1.0f + PALETTE_TONE * (grain.y - 0.5f)) - colour);
        if (p.Single * p.Speckle >= 0.5f)
        {
            pick = own + 1u;
        }
    }

    outColor[pos] = float4(colour, 1.0f);
    outPick[pos] = uint4(pick, 0u, 0u, 0u);
}
