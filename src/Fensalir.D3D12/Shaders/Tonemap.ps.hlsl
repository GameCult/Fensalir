// SM 6.6 Bindless HDR Bloom Composite + ACES 2.0 Tonemap Pixel Shader

#include "D3D12Aces2.hlsl"

struct TonemapConstants
{
    uint HdrSrv;
    uint BloomSrv;
    uint SamplerIdx;
    float Exposure;
    float BloomIntensity;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

ConstantBuffer<TonemapConstants> gTonemap : register(b0);

struct PsIn
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

float4 main(PsIn input) : SV_Target0
{
    Texture2D<float4> hdrTex = ResourceDescriptorHeap[gTonemap.HdrSrv];
    Texture2D<float4> bloomTex = ResourceDescriptorHeap[gTonemap.BloomSrv];
    SamplerState smp = SamplerDescriptorHeap[gTonemap.SamplerIdx];

    float3 hdr = hdrTex.SampleLevel(smp, input.Uv, 0.0f).rgb;
    float3 bloom = bloomTex.SampleLevel(smp, input.Uv, 0.0f).rgb;
    float3 combined = max((hdr + bloom * gTonemap.BloomIntensity) * gTonemap.Exposure, 0.0f);

    float4 srgb = OcioAces2(float4(combined, 1.0f));
    return float4(saturate(srgb.rgb), 1.0f);
}
