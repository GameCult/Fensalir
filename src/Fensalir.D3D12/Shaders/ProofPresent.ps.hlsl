// SM 6.6 Bindless Fullscreen Present Pixel Shader
// Samples ResourceDescriptorHeap[InSrv] with SamplerDescriptorHeap[SamplerIdx] using root constants ONLY.

struct ProofPresentConstants
{
    uint InSrv;
    uint SamplerIdx;
    uint Pad0;
    uint Pad1;
};

ConstantBuffer<ProofPresentConstants> gConstants : register(b0);

struct PsIn
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

float4 main(PsIn input) : SV_Target0
{
    Texture2D<float4> tex = ResourceDescriptorHeap[gConstants.InSrv];
    SamplerState smp = SamplerDescriptorHeap[gConstants.SamplerIdx];
    return tex.SampleLevel(smp, input.Uv, 0.0f);
}
