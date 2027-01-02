// SM 6.6 Bindless PBR Metallic-Roughness Pixel Shader
// Hardware sRGB albedo/emissive, alpha-mask cutout, DDS IBL + split-sum GGX BRDF LUT,
// 4-split PSSM cascaded shadows with 16-tap Vogel-disk PCF,
// Async Compute GTAO + specular occlusion, screen-space contact shadows,
// 16x16 tiled dynamic point/spot lights, and jitter-free R16G16_Float motion vectors.

#include "PbrCommon.hlsl"

PbrPsOut main(PbrVsOut input, bool isFrontFace : SV_IsFrontFace)
{
    if (Fensalir_ShouldClipVerseAndPortal(gRoot, input.Position, input.WorldPos))
    {
        discard;
    }

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    StructuredBuffer<PbrMaterial> materials = ResourceDescriptorHeap[NonUniformResourceIndex(input.MaterialSrv)];
    PbrMaterial mat = materials[input.MaterialIndex];

    StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
    FrameLightingDataGpu fl = flBuf[0];

    float4 baseColor;
    float metallic;
    float roughness;
    float3 geomN;
    float3 n;
    float3 emissive;
    Fensalir_SampleStandardMaterial(
        mat,
        input.Uv,
        input.WorldPos,
        input.WorldNormal,
        isFrontFace,
        gRoot.SamplerIdx,
        baseColor,
        metallic,
        roughness,
        geomN,
        n,
        emissive);

    float3 color = Fensalir_EvaluatePbrLightingWithMaterial(
        gRoot,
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
        emissive,
        mat.MaterialFlags,
        mat.SheenColorRoughnessPacked,
        mat.ClothWrapSubsurface);

    PbrPsOut o;
    o.Color = float4(color, 1.0f);
    o.Velocity = Fensalir_ComputeVelocityUv(input.CurrClip, input.PrevClip);
    o.NormalRoughness = float4(Fensalir_SafeNormalize(n, float3(0.0f, 1.0f, 0.0f)), roughness);
    o.AlbedoMetallic = float4(saturate(baseColor.rgb), metallic);
    return o;
}
