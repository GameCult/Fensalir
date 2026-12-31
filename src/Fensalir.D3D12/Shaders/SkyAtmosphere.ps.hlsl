// SM 6.6 Bindless Hillaire 2020 Sky Atmosphere Pixel Shader
// Samples prebaked SkyView LUT + analytic sun disc attenuated by Transmittance LUT.

#include "VolumetricCommon.hlsl"

struct SkyRootConstants
{
    row_major float4x4 InvViewProj; // 16
    float3 SunDir;                  // 3  (19)
    float SunIntensity;             // 1  (20)
    uint SkyViewSrv;                // 1  (21)
    uint TransmittanceSrv;          // 1  (22)
    uint ClampSamplerIdx;           // 1  (23)
    float HorizonElevRad;           // 1  (24)
    float SkyExposure;              // 1  (25)
    float3 SunColor;                // 3  (28)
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
    float3 sky = SampleSkyViewLut(gRoot.SkyViewSrv, gRoot.ClampSamplerIdx, dir, gRoot.HorizonElevRad);

    // Analytic solar disc attenuated by atmospheric transmittance LUT.
    float sunDot = dot(dir, sunDir);
    float sunDisc = smoothstep(0.99985f, 0.99997f, sunDot);
    if (sunDisc > 0.0f && dir.y > -gRoot.HorizonElevRad)
    {
        float3 sunTrans = SampleTransmittanceLut(
            gRoot.TransmittanceSrv,
            gRoot.ClampSamplerIdx,
            ATMO_DEFAULT_PLANET_RADIUS_M + ATMO_DEFAULT_OBSERVER_ALT_M,
            sunDir.y,
            ATMO_DEFAULT_PLANET_RADIUS_M,
            ATMO_DEFAULT_ATMO_RADIUS_M);
        sky += gRoot.SunColor * sunTrans * (sunDisc * gRoot.SunIntensity);
    }

    return float4(sky * gRoot.SkyExposure, 1.0f);
}
