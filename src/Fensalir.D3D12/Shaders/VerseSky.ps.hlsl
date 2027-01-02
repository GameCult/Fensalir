// SM 6.6 Per-Verse Sky Atmosphere / Override Gradient Pixel Shader
// Fullscreen Reverse-Z z = 0.0f pass reading per-pixel VerseId from R8G8_UInt and VerseEnvironmentGpu[32].

#include "VolumetricCommon.hlsl"

struct VerseSkyRootConstants
{
    row_major float4x4 InvViewProj; // 0..15
    uint BaseParamsSrv;             // 16
    uint VerseIdSrv;                // 17
    uint VerseEnvSrv;               // 18
};

ConstantBuffer<VerseSkyRootConstants> gRoot : register(b0);

struct SkyFrameParamsGpu
{
    float3 SunDir;
    float SunIntensity;
    float3 SunColor;
    float SkyExposure;
    uint SkyViewSrv;
    uint TransmittanceSrv;
    uint ClampSamplerIdx;
    uint SkyViewSamplerIdx;
    float PlanetRadiusM;
    float AtmosphereRadiusM;
    float ObserverAltM;
    float HorizonElevRad;
};

struct VerseEnvironmentGpu
{
    float3 SkyTint;
    float SunIntensityScale;
    float3 SkyOverrideColor;
    float SkyOverrideBlend;
    float3 SkyZenithColor;
    float SkyExposureScale;
    float3 FogTint;
    float FogDensityScale;
    float3 FogEmissionColor;
    float FogEmissionBoost;
    uint SkyViewSrv;
    uint TransmittanceSrv;
    uint Pad0;
    uint Pad1;
    float3 IblTint;
    float Pad2;
};

struct PsIn
{
    float4 Position : SV_Position;
    float2 Ndc : TEXCOORD0;
};

struct PsOut
{
    float4 Color : SV_Target0;
    float2 Velocity : SV_Target1;
    float4 NormalRoughness : SV_Target2;
    float4 AlbedoMetallic : SV_Target3;
};

PsOut main(PsIn input)
{
    float4 pNear = mul(float4(input.Ndc, 1.0f, 1.0f), gRoot.InvViewProj);
    float4 pFar = mul(float4(input.Ndc, 0.01f, 1.0f), gRoot.InvViewProj);
    float3 dirRaw = (pFar.xyz / max(pFar.w, 1e-6f)) - (pNear.xyz / max(pNear.w, 1e-6f));
    float dirLen2 = dot(dirRaw, dirRaw);
    float3 dir = (dirLen2 > 1e-12f && isfinite(dirLen2)) ? (dirRaw * rsqrt(dirLen2)) : float3(0.0f, 1.0f, 0.0f);

    StructuredBuffer<SkyFrameParamsGpu> baseBuf = ResourceDescriptorHeap[gRoot.BaseParamsSrv];
    SkyFrameParamsGpu bp = baseBuf[0];

    uint vid = 0u;
    if (gRoot.VerseIdSrv != INVALID_VOL_SRV)
    {
        Texture2D<uint2> verseTex = ResourceDescriptorHeap[gRoot.VerseIdSrv];
        vid = min(verseTex.Load(int3(input.Position.xy, 0)).x, 31u);
    }

    VerseEnvironmentGpu env;
    if (gRoot.VerseEnvSrv != INVALID_VOL_SRV)
    {
        StructuredBuffer<VerseEnvironmentGpu> envs = ResourceDescriptorHeap[gRoot.VerseEnvSrv];
        env = envs[vid];
    }
    else
    {
        env.SkyTint = float3(1.0f, 1.0f, 1.0f);
        env.SunIntensityScale = 1.0f;
        env.SkyOverrideColor = float3(0.0f, 0.0f, 0.0f);
        env.SkyOverrideBlend = 0.0f;
        env.SkyZenithColor = float3(0.0f, 0.0f, 0.0f);
        env.SkyExposureScale = 1.0f;
        env.SkyViewSrv = INVALID_VOL_SRV;
        env.TransmittanceSrv = INVALID_VOL_SRV;
    }

    uint skyViewSrv = (env.SkyViewSrv != INVALID_VOL_SRV) ? env.SkyViewSrv : bp.SkyViewSrv;
    uint transSrv = (env.TransmittanceSrv != INVALID_VOL_SRV) ? env.TransmittanceSrv : bp.TransmittanceSrv;

    float3 sky = 0.0f;
    if (skyViewSrv != INVALID_VOL_SRV)
    {
        sky = SampleSkyViewLut(skyViewSrv, bp.SkyViewSamplerIdx, dir, bp.HorizonElevRad);

        float sunLen2 = dot(bp.SunDir, bp.SunDir);
        float3 sunDir = (sunLen2 > 1e-12f && isfinite(sunLen2)) ? (bp.SunDir * rsqrt(sunLen2)) : float3(0.0f, 1.0f, 0.0f);
        float sunDot = dot(dir, sunDir);
        float sunDisc = smoothstep(0.99985f, 0.99997f, sunDot);
        if (sunDisc > 0.0f && dir.y > -sin(bp.HorizonElevRad) && transSrv != INVALID_VOL_SRV)
        {
            float3 sunTrans = SampleTransmittanceLut(
                transSrv,
                bp.ClampSamplerIdx,
                bp.PlanetRadiusM + max(bp.ObserverAltM, 1.0f),
                sunDir.y,
                bp.PlanetRadiusM,
                bp.AtmosphereRadiusM);
            sky += bp.SunColor * sunTrans * (sunDisc * bp.SunIntensity * env.SunIntensityScale);
        }
    }

    sky *= env.SkyTint;

    if (env.SkyOverrideBlend > 0.0f)
    {
        float zenithT = saturate(dir.y);
        float3 overrideSky = lerp(env.SkyOverrideColor, env.SkyZenithColor, pow(max(1e-6f, zenithT), 0.85f));
        sky = lerp(sky, overrideSky, saturate(env.SkyOverrideBlend));
    }

    PsOut o;
    o.Color = float4(SanitizeFp16Rgb(sky * (bp.SkyExposure * env.SkyExposureScale)), 1.0f);
    o.Velocity = float2(0.0f, 0.0f);
    o.NormalRoughness = float4(0.0f, 0.0f, 0.0f, 0.0f);
    o.AlbedoMetallic = float4(0.0f, 0.0f, 0.0f, 0.0f);
    return o;
}
