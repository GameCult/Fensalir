// SM 6.6 Bindless Procedural Sky Atmosphere Pixel Shader
// Physically motivated Rayleigh sky gradient + Mie solar halo + crisp sun disc.

struct SkyRootConstants
{
    row_major float4x4 InvViewProj;
    float3 SunDir;
    float SunIntensity;
    float3 SunColor;
    float SkyExposure;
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
    float up = saturate(dir.y);
    float mu = dot(dir, sunDir);

    // Rayleigh-inspired azure zenith fading to warm atmospheric horizon haze.
    float3 zenithColor = float3(0.09f, 0.24f, 0.72f);
    float3 midSkyColor = float3(0.24f, 0.50f, 0.92f);
    float3 horizonColor = float3(0.86f, 0.90f, 0.96f);

    float3 sky = lerp(horizonColor, midSkyColor, pow(up, 0.35f));
    sky = lerp(sky, zenithColor, pow(up, 0.85f));

    // Slight warm tint near horizon toward the sun azimuth.
    float horizonFactor = exp(-abs(dir.y) * 5.0f);
    float sunAzimuthGlow = pow(saturate(mu * 0.5f + 0.5f), 4.0f);
    sky += gRoot.SunColor * (horizonFactor * sunAzimuthGlow * 0.42f);

    // Henyey-Greenstein Mie forward scattering halo.
    const float g = 0.78f;
    float g2 = g * g;
    float hg = (1.0f - g2) / max(4.0f * 3.14159265f * pow(max(1.0f + g2 - 2.0f * g * mu, 1e-4f), 1.5f), 1e-4f);
    sky += gRoot.SunColor * hg * 0.14f;

    // Crisp solar disc.
    float sunDisc = smoothstep(0.99935f, 0.99975f, mu);
    sky += gRoot.SunColor * sunDisc * gRoot.SunIntensity;

    // Gentle ground bounce below horizon.
    if (dir.y < 0.0f)
    {
        float groundT = saturate(-dir.y * 4.0f);
        sky = lerp(horizonColor * 0.55f, float3(0.14f, 0.12f, 0.10f), groundT);
    }

    return float4(sky * gRoot.SkyExposure, 1.0f);
}
