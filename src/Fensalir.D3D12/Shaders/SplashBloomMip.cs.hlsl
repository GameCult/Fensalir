// SM 6.6 Bindless Karis-Weighted 13-Tap Dual-Filter Downsample for Splash Cathedral Pyramid
// Generates a 6-level R16G16B16A16_Float linear HDR radiance pyramid (width/2 x height/2 .. 1/64).
// - Level 0 reads sRGB B8G8R8A8_UNorm cathedralTex and converts to linear HDR.
// - Levels 1..5 read the previous linear mip via SampleLevel(smp, uv, SrcMip).
// Run once whenever cathedralDirty is true (0.00 ms per subsequent frame).

struct SplashBloomMipConstants
{
    uint SrcSrv;
    uint DstUav;
    uint SamplerIdx;
    uint DstWidth;
    uint DstHeight;
    uint SrcWidth;
    uint SrcHeight;
    uint IsLevelZero;
    float SrcMip;
};

ConstantBuffer<SplashBloomMipConstants> gMip : register(b0);

float3 SrgbToLinear(float3 c)
{
    float3 lo = c / 12.92f;
    float3 hi = pow(max((c + 0.055f) / 1.055f, 0.0f), 2.4f);
    return lerp(lo, hi, step(0.04045f, c));
}

float Luma(float3 c)
{
    return dot(c, float3(0.2126f, 0.7152f, 0.0722f));
}

float3 SampleSrc(Texture2D<float4> src, SamplerState smp, float2 uv)
{
    float2 cUv = clamp(uv, float2(0.0f, 0.0f), float2(1.0f, 1.0f));
    float3 rgb = src.SampleLevel(smp, cUv, gMip.SrcMip).rgb;
    if (gMip.IsLevelZero != 0u)
    {
        rgb = SrgbToLinear(rgb);
    }
    return max(rgb, 0.0f);
}

// Gentle Karis weight: tames isolated 1px firefly spikes without dimming normal/thin lines.
float KarisWeight(float3 c)
{
    return 1.0f / (1.0f + Luma(c) * 0.25f);
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= gMip.DstWidth || dtid.y >= gMip.DstHeight)
    {
        return;
    }

    Texture2D<float4> src = ResourceDescriptorHeap[gMip.SrcSrv];
    RWTexture2D<float4> dst = ResourceDescriptorHeap[gMip.DstUav];
    SamplerState smp = SamplerDescriptorHeap[gMip.SamplerIdx];

    float2 invDst = 1.0f / float2(max(gMip.DstWidth, 1u), max(gMip.DstHeight, 1u));
    float2 srcTexel = 1.0f / float2(max(gMip.SrcWidth, 1u), max(gMip.SrcHeight, 1u));
    float2 uv = (float2(dtid.xy) + 0.5f) * invDst;

    // Jimenez (2014) Call of Duty: Advanced Warfare 13-tap overlapping box downsample
    float3 a = SampleSrc(src, smp, uv + srcTexel * float2(-2.0f, -2.0f));
    float3 b = SampleSrc(src, smp, uv + srcTexel * float2( 0.0f, -2.0f));
    float3 c = SampleSrc(src, smp, uv + srcTexel * float2( 2.0f, -2.0f));

    float3 d = SampleSrc(src, smp, uv + srcTexel * float2(-1.0f, -1.0f));
    float3 e = SampleSrc(src, smp, uv + srcTexel * float2( 1.0f, -1.0f));

    float3 f = SampleSrc(src, smp, uv + srcTexel * float2(-2.0f,  0.0f));
    float3 g = SampleSrc(src, smp, uv);
    float3 h = SampleSrc(src, smp, uv + srcTexel * float2( 2.0f,  0.0f));

    float3 i = SampleSrc(src, smp, uv + srcTexel * float2(-1.0f,  1.0f));
    float3 j = SampleSrc(src, smp, uv + srcTexel * float2( 1.0f,  1.0f));

    float3 k = SampleSrc(src, smp, uv + srcTexel * float2(-2.0f,  2.0f));
    float3 l = SampleSrc(src, smp, uv + srcTexel * float2( 0.0f,  2.0f));
    float3 m = SampleSrc(src, smp, uv + srcTexel * float2( 2.0f,  2.0f));

    float3 g0 = (d + e + i + j) * 0.25f;
    float3 g1 = (a + b + f + g) * 0.25f;
    float3 g2 = (b + c + g + h) * 0.25f;
    float3 g3 = (f + g + k + l) * 0.25f;
    float3 g4 = (g + h + l + m) * 0.25f;

    float3 result;
    if (gMip.IsLevelZero != 0u)
    {
        // Normalized Karis weighting on first mip preserves flat luminance & suppresses 1px spikes.
        float w0 = KarisWeight(g0) * 0.500f;
        float w1 = KarisWeight(g1) * 0.125f;
        float w2 = KarisWeight(g2) * 0.125f;
        float w3 = KarisWeight(g3) * 0.125f;
        float w4 = KarisWeight(g4) * 0.125f;
        result = (g0 * w0 + g1 * w1 + g2 * w2 + g3 * w3 + g4 * w4) / max(w0 + w1 + w2 + w3 + w4, 1e-5f);
    }
    else
    {
        result = g0 * 0.500f + (g1 + g2 + g3 + g4) * 0.125f;
    }

    dst[dtid.xy] = float4(result, 1.0f);
}
