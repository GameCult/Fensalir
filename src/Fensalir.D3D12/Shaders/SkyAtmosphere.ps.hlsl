// SM 6.6 Bindless Hillaire 2020 Sky Atmosphere Pixel Shader
// Samples prebaked SkyView LUT (WrapU/ClampV) + analytic sun disc attenuated by Transmittance LUT.

#include "VolumetricCommon.hlsl"

struct SkyRootConstants
{
    row_major float4x4 InvViewProj; // Offset   0 (0..15)
    float3 SunDir;                  // Offset  64 (16..18)
    float SunIntensity;             // Offset  76 (19)
    uint SkyViewSrv;                // Offset  80 (20)
    uint TransmittanceSrv;          // Offset  84 (21)
    uint ClampSamplerIdx;           // Offset  88 (22)
    uint SkyViewSamplerIdx;         // Offset  92 (23)
    float3 SunColor;                // Offset  96 (24..26)
    float PlanetRadiusM;            // Offset 108 (27)
    float HorizonElevRad;           // Offset 112 (28)
    float SkyExposure;              // Offset 116 (29)
    float AtmosphereRadiusM;        // Offset 120 (30)
    float ObserverAltM;             // Offset 124 (31)
};

ConstantBuffer<SkyRootConstants> gRoot : register(b0);

struct PsIn
{
    float4 Position : SV_Position;
    float2 Ndc : TEXCOORD0;
};

float4 main(PsIn input) : SV_Target0
{
    // Reconstruct world-space ray direction from NDC at Reverse-Z near (z = 1.0f) and far (z = 0.01f).
    float4 pNear = mul(float4(input.Ndc, 1.0f, 1.0f), gRoot.InvViewProj);
    float4 pFar = mul(float4(input.Ndc, 0.01f, 1.0f), gRoot.InvViewProj);
    float3 dir = normalize((pFar.xyz / max(pFar.w, 1e-6f)) - (pNear.xyz / max(pNear.w, 1e-6f)));

    float3 sunDir = normalize(gRoot.SunDir);
    float3 sky = SampleSkyViewLut(gRoot.SkyViewSrv, gRoot.SkyViewSamplerIdx, dir, gRoot.HorizonElevRad);

    // Analytic solar disc attenuated by atmospheric transmittance LUT.
    float sunDot = dot(dir, sunDir);
    float sunDisc = smoothstep(0.99985f, 0.99997f, sunDot);
    if (sunDisc > 0.0f && dir.y > -sin(gRoot.HorizonElevRad))
    {
        float3 sunTrans = SampleTransmittanceLut(
            gRoot.TransmittanceSrv,
            gRoot.ClampSamplerIdx,
            gRoot.PlanetRadiusM + max(gRoot.ObserverAltM, 1.0f),
            sunDir.y,
            gRoot.PlanetRadiusM,
            gRoot.AtmosphereRadiusM);
        sky += gRoot.SunColor * sunTrans * (sunDisc * gRoot.SunIntensity);
    }

    return float4(SanitizeFp16Rgb(sky * gRoot.SkyExposure), 1.0f);
}
