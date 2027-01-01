// SM 6.6 Bindless HDR Bloom Composite + ACES 2.0 Tonemap Pixel Shader

#include "D3D12Aces2.hlsl"

struct TonemapConstants
{
    uint HdrSrv;
    uint BloomSrv;
    uint SamplerIdx;
    float Exposure;
    float BloomIntensity;
    float FilmGrainIntensity;
    float VignetteIntensity;
    float VignetteSmoothness;
    float ScreenWobbleAmplitude;
    float ScreenWobbleFrequency;
    float ScreenWobblePhase;
    uint FrameIndex;
    float TimeSeconds;
    uint BlueNoiseSrv;
    uint Pad0;
    uint Pad1;
};

ConstantBuffer<TonemapConstants> gTonemap : register(b0);

struct PsIn
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

float4 main(PsIn input) : SV_Target0
{
    float2 uv = input.Uv;
    if (gTonemap.ScreenWobbleAmplitude > 0.001f)
    {
        float2 c = uv * 2.0f - 1.0f;
        float r = length(c);
        float wave = sin(r * gTonemap.ScreenWobbleFrequency - gTonemap.ScreenWobblePhase);
        uv = saturate(uv + c * (wave * gTonemap.ScreenWobbleAmplitude));
    }

    Texture2D<float4> hdrTex = ResourceDescriptorHeap[gTonemap.HdrSrv];
    Texture2D<float4> bloomTex = ResourceDescriptorHeap[gTonemap.BloomSrv];
    SamplerState smp = SamplerDescriptorHeap[gTonemap.SamplerIdx];

    float3 hdr = hdrTex.SampleLevel(smp, uv, 0.0f).rgb;
    float3 bloom = bloomTex.SampleLevel(smp, uv, 0.0f).rgb;
    float3 combined = max((hdr + bloom * gTonemap.BloomIntensity) * gTonemap.Exposure, 0.0f);

    float3 color = saturate(OcioAces2(float4(combined, 1.0f)).rgb);

    if (gTonemap.VignetteIntensity > 0.001f)
    {
        float2 v = (input.Uv - 0.5f) * 2.0f;
        float dist = length(v) * 0.70710678f;
        float sm = clamp(gTonemap.VignetteSmoothness, 0.001f, 1.0f);
        float mask = smoothstep(1.0f - sm, 1.0f, dist);
        color *= saturate(1.0f - saturate(gTonemap.VignetteIntensity) * mask);
    }

    if (gTonemap.FilmGrainIntensity > 0.001f)
    {
        uint2 px = uint2(input.Position.xy);
        float noise;
        if (gTonemap.BlueNoiseSrv != 0xffffffffu)
        {
            Texture2DArray<float> bnTex = ResourceDescriptorHeap[gTonemap.BlueNoiseSrv];
            float bnBase = bnTex.Load(int4(int(px.x & 63u), int(px.y & 63u), int(gTonemap.FrameIndex & 15u), 0));
            noise = frac(bnBase + 0.61803398875f * float(gTonemap.FrameIndex >> 4u)) - 0.5f;
        }
        else
        {
            float2 seed = float2(px) + float2(
                float(gTonemap.FrameIndex & 1023u) * 1.7f + frac(gTonemap.TimeSeconds) * 23.17f,
                float(gTonemap.FrameIndex & 1023u) * 3.1f + frac(gTonemap.TimeSeconds) * 17.53f);
            float ign = frac(52.9829189f * frac(dot(seed, float2(0.06711056f, 0.00583715f))));
            noise = ign - 0.5f;
        }
        color = saturate(color + noise * gTonemap.FilmGrainIntensity);
    }

    return float4(color, 1.0f);
}
