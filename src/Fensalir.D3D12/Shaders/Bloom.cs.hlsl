// SM 6.6 Bindless Bloom Compute Shader
// Mode 0: Threshold + downsample (InputSrv -> OutputUav at half resolution)
// Mode 1: Horizontal 9-tap Gaussian blur (InputSrv -> OutputUav)
// Mode 2: Vertical 9-tap Gaussian blur (InputSrv -> OutputUav)

struct BloomConstants
{
    uint InputSrv;
    uint OutputUav;
    uint SamplerIdx;
    uint OutWidth;
    uint OutHeight;
    uint Mode;
    float Threshold;
    float Knee;
};

ConstantBuffer<BloomConstants> gBloom : register(b0);

static const float kWeights[5] = { 0.227027f, 0.1945946f, 0.1216216f, 0.054054f, 0.016216f };

float3 SanitizeHdr(float3 c)
{
    return all(isfinite(c)) ? clamp(c, 0.0f, 65504.0f) : float3(0.0f, 0.0f, 0.0f);
}

float3 SoftThreshold(float3 color, float threshold, float knee)
{
    color = SanitizeHdr(color);
    float safeThreshold = (isfinite(threshold) && threshold >= 0.0f) ? threshold : 0.0f;
    float safeKnee = (isfinite(knee) && knee >= 0.0f) ? knee : 0.0f;
    float brightness = max(color.r, max(color.g, color.b));
    float soft = clamp(brightness - safeThreshold + safeKnee, 0.0f, 2.0f * safeKnee);
    soft = (soft * soft) / max(4.0f * safeKnee, 1e-5f);
    float contrib = max(soft, brightness - safeThreshold) / max(brightness, 1e-5f);
    return SanitizeHdr(color * max(contrib, 0.0f));
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= gBloom.OutWidth || dtid.y >= gBloom.OutHeight)
    {
        return;
    }

    Texture2D<float4> src = ResourceDescriptorHeap[gBloom.InputSrv];
    RWTexture2D<float4> dst = ResourceDescriptorHeap[gBloom.OutputUav];
    SamplerState smp = SamplerDescriptorHeap[gBloom.SamplerIdx];

    float2 invSize = 1.0f / float2(max(gBloom.OutWidth, 1u), max(gBloom.OutHeight, 1u));
    float2 uv = (float2(dtid.xy) + 0.5f) * invSize;

    float3 result = 0.0f;
    if (gBloom.Mode == 0u)
    {
        float2 texel = invSize * 0.5f;
        float3 s = 0.0f;
        s += SanitizeHdr(src.SampleLevel(smp, uv + float2(-texel.x, -texel.y), 0.0f).rgb);
        s += SanitizeHdr(src.SampleLevel(smp, uv + float2( texel.x, -texel.y), 0.0f).rgb);
        s += SanitizeHdr(src.SampleLevel(smp, uv + float2(-texel.x,  texel.y), 0.0f).rgb);
        s += SanitizeHdr(src.SampleLevel(smp, uv + float2( texel.x,  texel.y), 0.0f).rgb);
        result = SoftThreshold(s * 0.25f, gBloom.Threshold, gBloom.Knee);
    }
    else if (gBloom.Mode == 1u)
    {
        result = SanitizeHdr(src.SampleLevel(smp, uv, 0.0f).rgb) * kWeights[0];
        [unroll]
        for (int i = 1; i < 5; i++)
        {
            float2 off = float2(invSize.x * (float)i * 1.5f, 0.0f);
            result += SanitizeHdr(src.SampleLevel(smp, uv + off, 0.0f).rgb) * kWeights[i];
            result += SanitizeHdr(src.SampleLevel(smp, uv - off, 0.0f).rgb) * kWeights[i];
        }
    }
    else
    {
        result = SanitizeHdr(src.SampleLevel(smp, uv, 0.0f).rgb) * kWeights[0];
        [unroll]
        for (int i = 1; i < 5; i++)
        {
            float2 off = float2(0.0f, invSize.y * (float)i * 1.5f);
            result += SanitizeHdr(src.SampleLevel(smp, uv + off, 0.0f).rgb) * kWeights[i];
            result += SanitizeHdr(src.SampleLevel(smp, uv - off, 0.0f).rgb) * kWeights[i];
        }
    }

    dst[dtid.xy] = float4(SanitizeHdr(result), 1.0f);
}
