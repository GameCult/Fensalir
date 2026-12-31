// Bakes periodic 3D Perlin-Worley shape noise (128^3, Mode 0) and
// periodic 3D Worley detail noise (32^3, Mode 1) for Nubis volumetric clouds.

struct BakeRootConstants
{
    uint Mode;
    uint Dim;
    uint OutUav;
    uint Pad;
};

ConstantBuffer<BakeRootConstants> gRoot : register(b0);

float3 Hash33(float3 p)
{
    p = frac(p * float3(0.1031f, 0.1030f, 0.0973f));
    p += dot(p, p.yxz + 33.33f);
    return frac((p.xxy + p.yxx) * p.zyx);
}

float TileableWorley(float3 uvw, float freq)
{
    float3 id = floor(uvw * freq);
    float3 f = frac(uvw * freq);
    float minDist = 1.0f;

    [unroll]
    for (int z = -1; z <= 1; z++)
    {
        [unroll]
        for (int y = -1; y <= 1; y++)
        {
            [unroll]
            for (int x = -1; x <= 1; x++)
            {
                float3 neighbor = float3(x, y, z);
                float3 cell = id + neighbor;
                cell = fmod(fmod(cell, freq) + freq, freq);
                float3 jitter = Hash33(cell);
                float3 diff = neighbor + jitter - f;
                minDist = min(minDist, dot(diff, diff));
            }
        }
    }

    return saturate(1.0f - sqrt(minDist));
}

float3 Grad3(float3 cell)
{
    return normalize(Hash33(cell) * 2.0f - 1.0f + 1e-4f);
}

float TileablePerlin(float3 uvw, float freq)
{
    float3 p = uvw * freq;
    float3 i = floor(p);
    float3 f = frac(p);
    float3 u = f * f * (3.0f - 2.0f * f);

    float3 i000 = fmod(fmod(i + float3(0, 0, 0), freq) + freq, freq);
    float3 i100 = fmod(fmod(i + float3(1, 0, 0), freq) + freq, freq);
    float3 i010 = fmod(fmod(i + float3(0, 1, 0), freq) + freq, freq);
    float3 i110 = fmod(fmod(i + float3(1, 1, 0), freq) + freq, freq);
    float3 i001 = fmod(fmod(i + float3(0, 0, 1), freq) + freq, freq);
    float3 i101 = fmod(fmod(i + float3(1, 0, 1), freq) + freq, freq);
    float3 i011 = fmod(fmod(i + float3(0, 1, 1), freq) + freq, freq);
    float3 i111 = fmod(fmod(i + float3(1, 1, 1), freq) + freq, freq);

    float n000 = dot(Grad3(i000), f - float3(0, 0, 0));
    float n100 = dot(Grad3(i100), f - float3(1, 0, 0));
    float n010 = dot(Grad3(i010), f - float3(0, 1, 0));
    float n110 = dot(Grad3(i110), f - float3(1, 1, 0));
    float n001 = dot(Grad3(i001), f - float3(0, 0, 1));
    float n101 = dot(Grad3(i101), f - float3(1, 0, 1));
    float n011 = dot(Grad3(i011), f - float3(0, 1, 1));
    float n111 = dot(Grad3(i111), f - float3(1, 1, 1));

    float nx00 = lerp(n000, n100, u.x);
    float nx10 = lerp(n010, n110, u.x);
    float nx01 = lerp(n001, n101, u.x);
    float nx11 = lerp(n011, n111, u.x);
    float nxy0 = lerp(nx00, nx10, u.y);
    float nxy1 = lerp(nx01, nx11, u.y);
    return saturate(lerp(nxy0, nxy1, u.z) * 0.5f + 0.5f);
}

float PerlinFbm(float3 uvw)
{
    float v = 0.0f;
    float amp = 0.5f;
    float freq = 4.0f;
    [unroll]
    for (int i = 0; i < 4; i++)
    {
        v += TileablePerlin(uvw, freq) * amp;
        freq *= 2.0f;
        amp *= 0.5f;
    }
    return saturate(v);
}

float Remap(float v, float lo, float hi, float nLo, float nHi)
{
    return nLo + ((v - lo) / max(hi - lo, 1e-5f)) * (nHi - nLo);
}

[numthreads(4, 4, 4)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    if (any(dtid >= gRoot.Dim))
    {
        return;
    }

    float3 uvw = (float3(dtid) + 0.5f) / float(gRoot.Dim);
    RWTexture3D<float4> outTex = ResourceDescriptorHeap[gRoot.OutUav];

    float w0 = TileableWorley(uvw, 4.0f);
    float w1 = TileableWorley(uvw, 8.0f);
    float w2 = TileableWorley(uvw, 16.0f);

    if (gRoot.Mode == 0u)
    {
        float pfbm = PerlinFbm(uvw);
        float worleyFbm = w0 * 0.625f + w1 * 0.25f + w2 * 0.125f;
        float pw = saturate(Remap(pfbm, 0.0f, 1.0f, worleyFbm, 1.0f));
        outTex[dtid] = float4(pw, w0, w1, w2);
    }
    else
    {
        outTex[dtid] = float4(w0, w1, w2, 1.0f);
    }
}
