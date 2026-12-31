// Bakes 256x256 RGBA8_UNorm wind-advected Nubis weather map:
// R = low coverage, G = high coverage, B = cloud type, A = cirrus coverage.

#include "VolumetricCommon.hlsl"

struct WeatherRootConstants
{
    uint ParamsSrv;
    uint OutUav;
};

ConstantBuffer<WeatherRootConstants> gRoot : register(b0);

float Hash21(float2 p)
{
    p = frac(p * float2(123.34f, 456.21f));
    p += dot(p, p + 45.32f);
    return frac(p.x * p.y);
}

float ValueNoise2D(float2 uv, float freq)
{
    float2 p = uv * freq;
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0f - 2.0f * f);

    float2 i00 = fmod(fmod(i + float2(0, 0), freq) + freq, freq);
    float2 i10 = fmod(fmod(i + float2(1, 0), freq) + freq, freq);
    float2 i01 = fmod(fmod(i + float2(0, 1), freq) + freq, freq);
    float2 i11 = fmod(fmod(i + float2(1, 1), freq) + freq, freq);

    float a = Hash21(i00);
    float b = Hash21(i10);
    float c = Hash21(i01);
    float d = Hash21(i11);
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

float Fbm2D(float2 uv, float baseFreq)
{
    float v = 0.0f;
    float amp = 0.5f;
    float freq = baseFreq;
    [unroll]
    for (int i = 0; i < 4; i++)
    {
        v += ValueNoise2D(uv, freq) * amp;
        freq *= 2.0f;
        amp *= 0.5f;
    }
    return saturate(v);
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= 256u || dtid.y >= 256u)
    {
        return;
    }

    StructuredBuffer<VolumetricFrameParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    VolumetricFrameParams params = paramsBuf[0];
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutUav];

    float2 uv = (float2(dtid.xy) + 0.5f) / 256.0f;
    float2 wind = params.Clouds.WindXZ * (params.Clouds.ElapsedTime * 0.00015f);

    float lowCov = Fbm2D(uv + wind, 4.0f);
    float highCov = Fbm2D(uv + wind * 0.6f + float2(0.37f, 0.71f), 6.0f);
    float cloudType = Fbm2D(uv + wind * 0.35f + float2(0.19f, 0.53f), 3.0f);
    float cirrus = Fbm2D(uv + wind * 1.3f + float2(0.61f, 0.13f), 5.0f);

    lowCov = saturate(smoothstep(0.22f, 0.85f, lowCov) * 0.9f + params.Clouds.LowCover * 0.25f);
    highCov = saturate(smoothstep(0.35f, 0.92f, highCov));
    cloudType = saturate(lerp(cloudType, params.Clouds.CloudType, 0.45f));
    cirrus = saturate(smoothstep(0.30f, 0.90f, cirrus));

    outTex[dtid.xy] = float4(lowCov, highCov, cloudType, cirrus);
}
