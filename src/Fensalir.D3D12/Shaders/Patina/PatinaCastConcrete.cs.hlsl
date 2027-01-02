// SM 6.6 Patina cast_concrete kernel.
// Mirrors patina/tex/wgsl/pattern/cast_concrete.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaCastConcreteParams
{
    float SizeTexels;
    float Holes;
    float Patchy;
    float TieSizeTexels;
    float JointAt;
    float Crumbled;
    float Sandy;
    float Rough;
    float Uneven;
    float Cloudy;
    int Joints;
    uint Seed;
    uint HasDensity;
    uint HasBroken;
    uint TableCount;
    uint ConstFlags; // bit0=density, bit1=broken
    float ConstDensity;
    float ConstBroken;
    uint Pad0;
    uint Pad1;
};

float cc_draw(uint h, uint k)
{
    return u01(hash2(h, k, 0u));
}

int cc_cells(float c, float sizeTexels, float W)
{
    return clamp(int(W * 15.0f / (sizeTexels * c) + 0.5f), 2, 4096);
}

float cc_along(uint key, float x, float c, float sizeTexels, float W)
{
    return 4.7f * fr_noise2(key, float2(x, 0.37f), int2(max(cc_cells(c, sizeTexels, W), 3), 1), 1, 1.0f, W);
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
    PatinaCastConcreteParams p = paramsBuf.Load<PatinaCastConcreteParams>(gRoot.ParamsByteOffset);

    StructuredBuffer<float4> table = ResourceDescriptorHeap[gRoot.TableSrv];
    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outTone = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outHoles = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outTies = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outDrips = ResourceDescriptorHeap[gRoot.OutputUav4];
    RWTexture2D<float4> outSand = ResourceDescriptorHeap[gRoot.OutputUav5];

    int2 pos = int2(gid.xy);
    int2 n = int2(ctx.Size);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(n.x);
    float H = float(n.y);
    float U = p.SizeTexels / 15.0f;
    float2 at = float2(pos) + 0.5f;
    uint s = hash_seed(ctx.Seed, p.Seed);

    float cloud = 7.2f * fr_noise(hash_seed(s, 1u), uv, cc_cells(500.0f, p.SizeTexels, W), 3, 0.5f, W);
    float mid = 7.9f * fr_noise(hash_seed(s, 2u), uv, cc_cells(95.0f, p.SizeTexels, W), 5, 0.52f, W);
    float fine = 8.8f * fr_noise(hash_seed(s, 3u), uv, cc_cells(15.0f, p.SizeTexels, W), 4, 0.7f, W);
    float pix = 6.5f * fr_noise(hash_seed(s, 4u), uv, cc_cells(3.0f, p.SizeTexels, W), 2, 1.0f, W);
    float e1 = 7.2f * fr_noise(hash_seed(s, 5u), uv, cc_cells(24.0f, p.SizeTexels, W), 3, 0.5f, W);
    float e2 = 7.2f * fr_noise(hash_seed(s, 6u), uv, cc_cells(24.0f, p.SizeTexels, W), 3, 0.5f, W);
    float zone = 8.2f * fr_noise(hash_seed(s, 7u), uv, cc_cells(300.0f, p.SizeTexels, W), 5, 0.55f, W);
    float sand = p.Sandy * 2.0f * fr_smooth(0.1f, 1.5f, zone + 0.35f * fine - 0.4f + 0.6f * p.Sandy);
    float grains = 6.5f * fr_noise(hash_seed(s, 8u), uv, cc_cells(4.5f, p.SizeTexels, W), 2, 0.7f, W);
    float ply = fr_smooth(-0.2f, 1.8f, 7.2f * fr_noise(hash_seed(s, 9u), uv, cc_cells(300.0f, p.SizeTexels, W), 3, 0.5f, W));
    float grain = 4.7f * fr_noise2(hash_seed(s, 10u), uv, int2(cc_cells(5.0f, p.SizeTexels, W), cc_cells(300.0f, p.SizeTexels, W)), 1, 1.0f, W);

    float h = 1.5f * p.Uneven * cloud + 0.4f * p.Uneven * mid
            + p.Rough * (0.13f * fine + 0.07f * pix) + 0.04f * grain * ply
            + p.Rough * sand * (1.6f * fr_smooth(0.8f, 2.2f, grains) - 0.7f - 0.8f * max(fine, -1.0f) - 0.6f * abs(pix));
    float hole = 0.0f;
    float dirt = 0.0f;
    float tie = 0.0f;
    float drip = 0.0f;

    float close = 0.0f;
    float upper = 0.0f;
    if (p.Joints > 0)
    {
        float gap = H / float(p.Joints);
        float jm = cc_along(hash_seed(s, 21u), uv.x, 45.0f, p.SizeTexels, W);
        float jf = cc_along(hash_seed(s, 22u), uv.x, 10.0f, p.SizeTexels, W);
        float linePos = (p.JointAt - floor(p.JointAt * float(p.Joints)) / float(p.Joints)) * H
                      + U * (1.6f * cc_along(hash_seed(s, 23u), uv.x, 160.0f, p.SizeTexels, W) + 0.8f * jf + 0.56f * e2);
        float turns = (at.y - linePos) / gap;
        float t = turns - floor(turns);
        float y = ((t > 0.5f) ? (t - 1.0f) : t) * gap / U;
        float broke = p.Crumbled * 1.6f * fr_smooth(0.5f, 1.3f, cc_along(hash_seed(s, 24u), uv.x, 260.0f, p.SizeTexels, W) + 0.4f * jm);
        if (p.HasBroken == 1u)
        {
            if ((p.ConstFlags & 2u) != 0u)
            {
                broke = p.ConstBroken;
            }
            else
            {
                Texture2D<float4> brokenTex = ResourceDescriptorHeap[gRoot.InputSrv1];
                broke = brokenTex.Load(int3(pos, 0)).r;
            }
        }
        float w = clamp(0.75f + 0.9f * clamp(jm, -1.2f, 2.0f) + broke * (7.5f + 3.0f * jm + 1.9f * e1 + 1.4f * mid + 1.6f * fine), 0.0f, 24.0f);
        float w1 = max(w, max(0.1f, 0.8f / U));
        float w2 = max(w, max(0.6f, 0.6f / U));
        hole = min(w / w1, 1.0f) * pow(clamp(1.0f - abs(y) / w1, 0.0f, 1.0f), 0.6f)
             * (1.6f + 0.75f * w) * (1.0f + 0.3f * min(broke, 1.0f) * clamp(fine, -1.5f, 1.5f)) * fr_smooth(0.2f, 0.8f, w);
        dirt = max(w, 0.6f) / w2 * (1.0f - fr_smooth(0.55f, 1.25f, abs(y) / w2))
             * (0.30f + 0.70f * fr_smooth(0.0f, 0.5f, broke)) * fr_smooth(0.3f, 1.4f, w);
        drip = 0.6f * min(broke, 1.0f) * (1.0f - fr_smooth(0.5f, 1.0f, abs(y) / w2))
             * fr_smooth(-0.6f, 1.4f, cc_along(hash_seed(s, 25u), uv.x, 30.0f, p.SizeTexels, W));
        float over = 1.0f - fr_smooth(-1.5f, 1.5f, y);
        upper = (y < 0.0f) ? (t * over) : (t + (1.0f - t) * over);
        h = h + 1.1f * upper - 1.3f * exp(-abs(y + 4.0f) / 9.0f) * fr_smooth(0.4f, 1.6f, e1 + 0.8f * jm);
        h = h + 0.8f * exp(-max(y, 0.0f) / 30.0f) * fr_smooth(-1.5f, 1.5f, y) * fr_smooth(0.6f, 1.6f, mid);
        close = 1.6f * exp(-abs(y) / 60.0f) + 22.0f * broke * exp(-abs(y) / 15.0f);
    }

    float dens = 0.08f * p.Holes * exp(0.9f * 7.2f * fr_noise(hash_seed(s, 30u), uv, cc_cells(300.0f, p.SizeTexels, W), 3, 0.5f, W) * p.Patchy * 2.0f - 0.4f) * (1.0f + close);
    if (p.HasDensity == 1u)
    {
        float dVal = p.ConstDensity;
        if ((p.ConstFlags & 1u) == 0u)
        {
            Texture2D<float4> densityTex = ResourceDescriptorHeap[gRoot.InputSrv0];
            dVal = densityTex.Load(int3(pos, 0)).r;
        }
        dens = dens * 2.0f * dVal;
    }

    float big = 7.5f * U;
    int m = clamp(int(W / (4.0f * big) + 0.5f), 3, 4096);
    for (int o = 0; o < 8; o++)
    {
        if (big < 0.6f || m > 4096)
        {
            break;
        }
        uint k = hash_seed(s, uint(31 + o));
        float2 x = uv * float(m);
        int2 ic = int2(floor(x));
        for (int gy = -1; gy <= 1; gy++)
        {
            for (int gx = -1; gx <= 1; gx++)
            {
                uint c = hash2(k, uint(wrap_coord(ic.x + gx, m)), uint(wrap_coord(ic.y + gy, m)));
                float there = 1.0f - cc_draw(c, 0u) / max(dens, 1e-6f);
                if (there <= 0.0f)
                {
                    continue;
                }
                float r = big * exp2(-cc_draw(c, 1u)) * min(1.0f, sqrt(there / 0.2f));
                float2 d = (x - float2(ic + int2(gx, gy)) - float2(cc_draw(c, 2u), cc_draw(c, 3u))) * W / float(m);
                if (dot(d, d) > 4.0f * r * r)
                {
                    continue;
                }
                float a = 3.1415927f * cc_draw(c, 4u);
                float2 q = float2(cos(a) * d.x + sin(a) * d.y, (cos(a) * d.y - sin(a) * d.x) / (0.65f + 0.35f * cc_draw(c, 5u)));
                float e = length(q) / r + 0.2f * e1;
                hole = max(hole, sqrt(max(1.0f - e * e, 0.0f)) * r / U * (0.5f + 0.45f * cc_draw(c, 6u)));
                dirt = max(dirt, (1.0f - fr_smooth(0.2f, 1.0f, e)) * min(1.0f, 0.35f + 0.09f * r / U) * (0.5f + 0.5f * cc_draw(c, 7u)));
            }
        }
        big = big * 0.5f;
        m = m * 2;
    }

    float T = 0.5f * p.TieSizeTexels / 15.5f;
    if (T > 0.0f)
    {
        for (int ti = 0; ti < int(p.TableCount); ti++)
        {
            uint c = hash2(hash_seed(s, 41u), uint(ti), 0u);
            float2 midOf = table[ti].xy * float2(n) + 0.12f * p.TieSizeTexels * (float2(cc_draw(c, 0u), cc_draw(c, 1u)) - 0.5f);
            float2 d = float2(
                fmod_floor(at.x - midOf.x + 0.5f * W, W) - 0.5f * W,
                fmod_floor(at.y - midOf.y + 0.5f * H, H) - 0.5f * H) / T;
            if (dot(d, d) > 900.0f)
            {
                continue;
            }
            float r = 14.7f + 1.6f * cc_draw(c, 2u);
            float a = length(d) + 0.56f * e1 + 0.4f * mid;
            float chip = (1.0f - fr_smooth(0.0f, 6.0f, a - r - 3.0f * clamp(e2, -1.0f, 1.5f))) * fr_smooth(-0.2f, 1.2f, e2) * 2.2f;
            float deep = chip;
            float b = length(d - 3.0f * (float2(cc_draw(c, 3u), cc_draw(c, 4u)) - 0.5f)) + 0.24f * e1;
            if (a < r)
            {
                deep = max(chip, clamp((r - a) / 4.0f, 0.0f, 1.0f) * 15.0f + fine * clamp(r - 4.0f - a, 0.0f, 1.0f) + clamp((5.5f - b) / 1.5f, 0.0f, 1.0f) * 12.0f);
            }
            hole = max(hole, deep * T / U);
            tie = max(tie, 1.0f - fr_smooth(r - 4.0f, r + 1.0f, a));
            dirt = max(dirt, max((1.0f - fr_smooth(r - 4.0f, r + 1.0f, a)) * (0.68f + 0.12f * clamp(mid, -1.0f, 1.0f) + 0.08f * fine), 1.0f - fr_smooth(4.5f, 6.5f, b)));
            drip = max(drip, (1.0f - fr_smooth(0.2f * r, r, length(d))) * cc_draw(c, 5u));
        }
    }

    float cloudy = p.Cloudy * 2.0f;
    float whereVal = fr_smooth(0.1f, 1.3f, 7.2f * fr_noise(hash_seed(s, 51u), uv, cc_cells(420.0f, p.SizeTexels, W), 2, 0.5f, W) + 0.3f * mid);
    float mark = 7.5f * fr_noise(hash_seed(s, 52u), uv, cc_cells(250.0f, p.SizeTexels, W), 6, 0.52f, W);
    float speck = 7.2f * fr_noise(hash_seed(s, 53u), uv, cc_cells(9.0f, p.SizeTexels, W), 2, 0.5f, W);
    float v = 3.2f * fine + 2.8f * pix
            + cloudy * (2.0f * cloud + whereVal * (3.4f * mid + 2.0f * e1) + 4.5f * fr_smooth(1.0f, 1.2f, mark + 0.08f * fine) - 4.5f * fr_smooth(1.2f, 1.4f, 0.08f * fine - mark))
            + 1.3f * grain * ply + 1.6f * upper - 24.0f * fr_smooth(2.1f, 3.2f, speck) + sand * (5.5f * fr_smooth(1.2f, 2.2f, grains) - 4.5f);

    outHeight[pos] = gray4((h - hole) / 15.0f);
    outTone[pos] = gray4(clamp(0.5f + 0.0135f * v, 0.0f, 1.0f));
    outHoles[pos] = gray4(clamp(dirt, 0.0f, 1.0f));
    outTies[pos] = gray4(tie);
    outDrips[pos] = gray4(drip);
    outSand[pos] = gray4(clamp(sand, 0.0f, 1.0f));
}
