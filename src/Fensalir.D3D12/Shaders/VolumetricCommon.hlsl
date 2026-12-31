// Shared Hillaire 2020 physically-based sky atmosphere constants, LUT mappings,
// phase functions, and medium evaluation helpers.
// Included by AtmosphereLutBake.cs.hlsl, SkyAtmosphere.ps.hlsl, and (Cut 6b) volumetric passes.

#ifndef FENSALIR_VOLUMETRIC_COMMON_HLSL
#define FENSALIR_VOLUMETRIC_COMMON_HLSL

static const float ATMO_PI = 3.14159265359f;
static const float ATMO_DEFAULT_PLANET_RADIUS_M = 6360000.0f;
static const float ATMO_DEFAULT_ATMO_RADIUS_M = 6460000.0f;
static const float ATMO_DEFAULT_OBSERVER_ALT_M = 490.0f;

struct AtmosphereParams
{
    float3 SunDir;             float PlanetRadiusM;
    float3 SunIlluminance;     float AtmosphereRadiusM;
    float3 RayleighScattering; float RayleighScaleHeightM;
    float3 MieScattering;      float MieScaleHeightM;
    float3 MieAbsorption;      float MieG;
    float3 OzoneAbsorption;    float ObserverAltM;
    float3 GroundAlbedo;       float HorizonElevRad;
    uint TransmittanceSrv;
    uint MultiScatteringSrv;
    uint SkyViewSrv;
    uint ClampSamplerIdx;
};

float2 RaySphereIntersectDistances(float3 origin, float3 dir, float radius)
{
    float b = dot(origin, dir);
    float c = dot(origin, origin) - radius * radius;
    float disc = b * b - c;
    if (disc < 0.0f)
    {
        return float2(-1.0f, -1.0f);
    }

    float sqrtDisc = sqrt(disc);
    return float2(-b - sqrtDisc, -b + sqrtDisc);
}

float RaySphereIntersectNearest(float3 origin, float3 dir, float radius)
{
    float2 hits = RaySphereIntersectDistances(origin, dir, radius);
    if (hits.y < 0.0f)
    {
        return -1.0f;
    }

    return hits.x >= 0.0f ? hits.x : hits.y;
}

bool RayHitsPlanet(float3 origin, float3 dir, float planetRadius)
{
    float2 hits = RaySphereIntersectDistances(origin, dir, planetRadius);
    return hits.x >= 0.0f;
}

void EvaluateAtmosphereDensity(
    float altitudeM,
    AtmosphereParams p,
    out float rayleighD,
    out float mieD,
    out float ozoneD)
{
    float h = max(altitudeM, 0.0f);
    rayleighD = exp(-h / max(p.RayleighScaleHeightM, 1.0f));
    mieD = exp(-h / max(p.MieScaleHeightM, 1.0f));
    // Ozone tent profile centered at 25 km with half-width 15 km.
    ozoneD = max(0.0f, 1.0f - abs(h - 25000.0f) / 15000.0f);
}

float3 EvaluateAtmosphereExtinction(float altitudeM, AtmosphereParams p)
{
    float rayleighD, mieD, ozoneD;
    EvaluateAtmosphereDensity(altitudeM, p, rayleighD, mieD, ozoneD);

    float3 sigmaR = p.RayleighScattering * rayleighD;
    float3 sigmaM = (p.MieScattering + p.MieAbsorption) * mieD;
    float3 sigmaO = p.OzoneAbsorption * ozoneD;
    return sigmaR + sigmaM + sigmaO;
}

float RayleighPhase(float cosTheta)
{
    return (3.0f / (16.0f * ATMO_PI)) * (1.0f + cosTheta * cosTheta);
}

float CornetteShanksMiePhase(float cosTheta, float g)
{
    float g2 = g * g;
    float num = 3.0f * (1.0f - g2) * (1.0f + cosTheta * cosTheta);
    float denom = 8.0f * ATMO_PI * (2.0f + g2) * pow(max(1.0f + g2 - 2.0f * g * cosTheta, 1e-4f), 1.5f);
    return num / max(denom, 1e-6f);
}

// Hillaire 2020 / Bruneton 2017 Transmittance LUT parameterization.
float2 TransmittanceUvFromRMu(float r, float mu, float planetR, float atmoR)
{
    float rSafe = clamp(r, planetR, atmoR);
    float muSafe = clamp(mu, -1.0f, 1.0f);

    float H = sqrt(max(atmoR * atmoR - planetR * planetR, 1e-4f));
    float rho = sqrt(max(rSafe * rSafe - planetR * planetR, 0.0f));

    float disc = rSafe * rSafe * (muSafe * muSafe - 1.0f) + atmoR * atmoR;
    float d = max(0.0f, -rSafe * muSafe + sqrt(max(disc, 0.0f)));

    float dMin = max(atmoR - rSafe, 0.0f);
    float dMax = rho + H;
    float u = (d - dMin) / max(dMax - dMin, 1e-4f);
    float v = rho / max(H, 1e-4f);
    return float2(saturate(u), saturate(v));
}

void RMuFromTransmittanceUv(float2 uv, float planetR, float atmoR, out float r, out float mu)
{
    float u = saturate(uv.x);
    float v = saturate(uv.y);

    float H = sqrt(max(atmoR * atmoR - planetR * planetR, 1e-4f));
    float rho = H * v;
    r = sqrt(rho * rho + planetR * planetR);

    float dMin = max(atmoR - r, 0.0f);
    float dMax = rho + H;
    float d = dMin + u * (dMax - dMin);
    mu = (d <= 1e-4f)
        ? 1.0f
        : (H * H - rho * rho - d * d) / max(2.0f * r * d, 1e-4f);
    mu = clamp(mu, -1.0f, 1.0f);
}

// Non-linear quadratic horizon mapping around -horizonElevRad.
// World-space azimuth is used so zenith sun positions have no singularity.
float2 SkyViewUvFromDir(float3 viewDir, float horizonElevRad)
{
    float3 d = normalize(viewDir);
    float elev = asin(clamp(d.y, -1.0f, 1.0f));
    float azimuth = atan2(d.z, d.x);
    float u = azimuth / (2.0f * ATMO_PI) + 0.5f;

    float horizonAngle = -horizonElevRad;
    float v;
    if (elev >= horizonAngle)
    {
        float norm = saturate((elev - horizonAngle) / max(0.5f * ATMO_PI - horizonAngle, 1e-4f));
        v = 0.5f - 0.5f * sqrt(norm);
    }
    else
    {
        float norm = saturate((horizonAngle - elev) / max(0.5f * ATMO_PI + horizonAngle, 1e-4f));
        v = 0.5f + 0.5f * sqrt(norm);
    }

    return float2(saturate(u), saturate(v));
}

float3 DirFromSkyViewUv(float2 uv, float horizonElevRad)
{
    float u = saturate(uv.x);
    float v = saturate(uv.y);

    float azimuth = (u - 0.5f) * 2.0f * ATMO_PI;
    float horizonAngle = -horizonElevRad;
    float elev;
    if (v <= 0.5f)
    {
        float t = 1.0f - 2.0f * v;
        elev = horizonAngle + (t * t) * (0.5f * ATMO_PI - horizonAngle);
    }
    else
    {
        float t = 2.0f * v - 1.0f;
        elev = horizonAngle - (t * t) * (0.5f * ATMO_PI + horizonAngle);
    }

    float cosE = cos(elev);
    return float3(cosE * cos(azimuth), sin(elev), cosE * sin(azimuth));
}

float3 SampleTransmittanceLut(
    uint transmittanceSrv,
    uint clampSamplerIdx,
    float r,
    float mu,
    float planetR,
    float atmoR)
{
    Texture2D<float4> lut = ResourceDescriptorHeap[transmittanceSrv];
    SamplerState samp = SamplerDescriptorHeap[clampSamplerIdx];
    float2 uv = TransmittanceUvFromRMu(r, mu, planetR, atmoR);
    return lut.SampleLevel(samp, uv, 0.0f).rgb;
}

float3 SampleMultiScatteringLut(
    uint multiScatteringSrv,
    uint clampSamplerIdx,
    float r,
    float sunCosZenith,
    float planetR,
    float atmoR)
{
    Texture2D<float4> lut = ResourceDescriptorHeap[multiScatteringSrv];
    SamplerState samp = SamplerDescriptorHeap[clampSamplerIdx];
    float u = saturate(sunCosZenith * 0.5f + 0.5f);
    float v = saturate((r - planetR) / max(atmoR - planetR, 1e-4f));
    return lut.SampleLevel(samp, float2(u, v), 0.0f).rgb;
}

float3 SampleSkyViewLut(
    uint skyViewSrv,
    uint clampSamplerIdx,
    float3 viewDir,
    float horizonElevRad)
{
    Texture2D<float4> lut = ResourceDescriptorHeap[skyViewSrv];
    SamplerState samp = SamplerDescriptorHeap[clampSamplerIdx];
    float2 uv = SkyViewUvFromDir(viewDir, horizonElevRad);
    return lut.SampleLevel(samp, uv, 0.0f).rgb;
}

#endif // FENSALIR_VOLUMETRIC_COMMON_HLSL
