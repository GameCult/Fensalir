// SM 6.6 Bindless Cluster Rasterization Pixel Shader
// Emits 4-RT PBR + Velocity + NormalRoughness + AlbedoMetallic G-Buffer via PbrCommon.hlsl.

#define FENSALIR_CUSTOM_ROOT_CONSTANTS
#include "PbrCommon.hlsl"

struct ClusterRasterRootConstants
{
    PbrRootConstants Base;
    uint PagePoolSrv;
    uint VisibleClusterListSrv;
    uint TileBoundsSrv;
    uint PadActive;
    uint4 PadTail[3];
};

ConstantBuffer<ClusterRasterRootConstants> gRoot : register(b0);

PbrPsOut main(PbrVsOut input, bool isFrontFace : SV_IsFrontFace)
{
    if (Fensalir_ShouldClipVerseAndPortal(gRoot.Base, input.Position, input.WorldPos))
    {
        discard;
    }

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.Base.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.Base.FrameLightingSrv];
    FrameLightingDataGpu fl = flBuf[0];

    float4 baseColor = float4(0.72f, 0.72f, 0.72f, 1.0f);
    float metallic = 0.0f;
    float roughness = 0.65f;
    float wnLen = length(input.WorldNormal);
    float3 geomN = (isfinite(wnLen) && wnLen > 1e-6f) ? (input.WorldNormal / wnLen) : float3(0.0f, 1.0f, 0.0f);
    if (!isFrontFace)
    {
        geomN = -geomN;
    }
    float3 n = geomN;
    float3 emissive = 0.0f;

    if (input.MaterialSrv != INVALID_BINDLESS)
    {
        StructuredBuffer<PbrMaterial> materials = ResourceDescriptorHeap[NonUniformResourceIndex(input.MaterialSrv)];
        PbrMaterial mat = materials[input.MaterialIndex];
        Fensalir_SampleStandardMaterial(
            mat,
            input.Uv,
            input.WorldPos,
            geomN,
            isFrontFace,
            gRoot.Base.SamplerIdx,
            baseColor,
            metallic,
            roughness,
            geomN,
            n,
            emissive);
    }

    float3 color = Fensalir_EvaluatePbrLighting(
        gRoot.Base,
        cam,
        fl,
        input.Position,
        input.WorldPos,
        geomN,
        n,
        input.ViewDepth,
        baseColor.rgb,
        metallic,
        roughness,
        emissive);

    PbrPsOut o = (PbrPsOut)0;
    o.Color = float4(color, 1.0f);
    o.Velocity = Fensalir_ComputeVelocityUv(input.CurrClip, input.PrevClip);
    o.NormalRoughness = float4(Fensalir_SafeNormalize(n, float3(0.0f, 1.0f, 0.0f)), roughness);
    o.AlbedoMetallic = float4(saturate(baseColor.rgb), metallic);
    return o;
}
