// SM 6.6 Bindless Rigid Debris Pixel Shader (4-RT G-Buffer + PbrCommon lighting + TAA velocity).

#define FENSALIR_CUSTOM_ROOT_CONSTANTS
#include "PbrCommon.hlsl"

struct RigidDebrisDrawRoot
{
    uint FrameCameraSrv;    // 0
    uint FrameLightingSrv;  // 1
    uint StateSrv;          // 2
    uint AliveIndicesSrv;   // 3
    uint ClampSamplerIdx;   // 4
    uint ActiveVerse;       // 5
    uint VerseIdSrv;        // 6
    uint PortalBufferSrv;   // 7
    uint FadeDurationBits;  // 8
};

ConstantBuffer<RigidDebrisDrawRoot> gRoot : register(b0);

struct RigidDebrisVsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float ViewDepth : TEXCOORD3;
    float4 CurrClip : TEXCOORD4;
    float4 PrevClip : TEXCOORD5;
    nointerpolation float4 MatParams : TEXCOORD6; // x=Metallic, y=Roughness, z=HeatGlow, w=Scorch
    nointerpolation float3 Albedo : TEXCOORD7;
    nointerpolation uint Seed : TEXCOORD8;
};

PbrPsOut main(RigidDebrisVsOut input)
{
    PbrRootConstants pbrRoot = (PbrRootConstants)0;
    pbrRoot.FrameCameraSrv = gRoot.FrameCameraSrv;
    pbrRoot.FrameLightingSrv = gRoot.FrameLightingSrv;
    pbrRoot.VertexSrv = INVALID_BINDLESS;
    pbrRoot.IndexSrv = INVALID_BINDLESS;
    pbrRoot.MaterialSrv = INVALID_BINDLESS;
    pbrRoot.InstanceSrv = INVALID_BINDLESS;
    pbrRoot.SamplerIdx = gRoot.ClampSamplerIdx;
    pbrRoot.ClampSamplerIdx = gRoot.ClampSamplerIdx;
    pbrRoot.ActiveVerse = gRoot.ActiveVerse;
    pbrRoot.VerseIdSrv = gRoot.VerseIdSrv;
    pbrRoot.PortalBufferSrv = gRoot.PortalBufferSrv;
    pbrRoot.CustomDataSrv = INVALID_BINDLESS;

    if (Fensalir_ShouldClipVerseAndPortal(pbrRoot, input.Position, input.WorldPos))
    {
        discard;
    }

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
    FrameLightingDataGpu fl = flBuf[0];

    float nLenSq = dot(input.WorldNormal, input.WorldNormal);
    float3 n = (nLenSq > 1e-8f && !any(isnan(input.WorldNormal)) && !any(isinf(input.WorldNormal)))
        ? input.WorldNormal * rsqrt(nLenSq)
        : float3(0.0f, 1.0f, 0.0f);

    float seedNorm = float(input.Seed & 0xFFFFu) / 65535.0f;
    float seedScale = lerp(0.90f, 1.08f, frac(seedNorm * 5.71f));
    float scorch = saturate(input.MatParams.w);
    float3 albedo = saturate(input.Albedo * seedScale) * lerp(1.0f, 0.35f, scorch);
    float roughness = clamp(lerp(input.MatParams.y, 0.94f, saturate(scorch * 0.55f)), 0.05f, 1.0f);
    float metallic = saturate(input.MatParams.x);
    float heatGlow = (isnan(input.MatParams.z) || isinf(input.MatParams.z)) ? 0.0f : max(0.0f, input.MatParams.z);
    float3 emissive = float3(2.4f, 0.85f, 0.16f) * heatGlow;

    float3 color = Fensalir_EvaluatePbrLighting(
        pbrRoot,
        cam,
        fl,
        input.Position,
        input.WorldPos,
        n,
        n,
        input.ViewDepth,
        albedo,
        metallic,
        roughness,
        emissive);

    float3 safeColor = (any(isnan(color)) || any(isinf(color)))
        ? float3(0.0f, 0.0f, 0.0f)
        : max(color, 0.0f);

    PbrPsOut o;
    o.Color = float4(safeColor, 1.0f);
    float2 vel = Fensalir_ComputeVelocityUv(input.CurrClip, input.PrevClip);
    o.Velocity = all(isfinite(vel)) ? vel : float2(0.0f, 0.0f);
    o.NormalRoughness = float4(n, roughness);
    o.AlbedoMetallic = float4(saturate(albedo), metallic);
    return o;
}
