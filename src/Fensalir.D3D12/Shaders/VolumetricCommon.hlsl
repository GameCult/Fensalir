// Shared Hillaire 2020 physically-based sky atmosphere constants, LUT mappings,
// phase functions, and medium evaluation helpers.
// Included by AtmosphereLutBake.cs.hlsl, SkyAtmosphere.ps.hlsl, and (Cut 6b) volumetric passes.

#ifndef FENSALIR_VOLUMETRIC_COMMON_HLSL
#define FENSALIR_VOLUMETRIC_COMMON_HLSL

#include "FluidCommon.hlsl"

static const float ATMO_PI = 3.14159265359f;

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

// ============================================================================
// Unified Volumetric Medium (Cut 6b)
// ============================================================================

static const uint INVALID_VOL_SRV = 0xFFFFFFFFu;
static const uint BRICK_COARSE_LOD_SENTINEL = 0xFFFFFFFEu;
static const uint BRICK_GRID_X = 32u;
static const uint BRICK_GRID_Y = 16u;
static const uint BRICK_GRID_Z = 32u;
static const uint BRICK_MAX_COUNT = 512u;
static const float BRICK_ATLAS_DIM = 64.0f;

struct HeightFogParams
{
    float Density;
    float BaseY;
    float HeightFalloff;
    float MaxDistance;

    float3 Albedo;
    float PhaseG;

    float ExtinctionScale;
    float FillDensity;
    float FillDistance;
    float FillExponent;

    float FillOffset;
    float PatchDensity;
    float FloorOffset;
    float FloorBlend;

    float PatchBlend;
    float Luminance;
    float Extinction;
    float TintLodExponent;

    float SafetyDistance;
    float NoiseScale;
    float NoiseExponent;
    float NoiseAmplitude;

    float NoiseSlopeExponent;
    float NoiseTime;
    float FlowCycle;
    float FlowPeriod;

    float FlowScale;
    float FlowAmplitude;
    float FlowScroll;
    uint Enabled;

    float4 GridTransform; // scaleX, scaleZ, offsetX, offsetZ

    uint SurfaceHeightSrv;
    uint PatchSrv;
    uint PatchHeightSrv;
    uint TintSrv;
};

struct CloudParams
{
    float Cover;
    float LowCover;
    float HighCover;
    float CloudType;

    float PrecipAbs;
    float BaseAltM;
    float SlabHeightM;
    float CirrusAltM;

    float2 WindXZ;
    float ElapsedTime;
    float DensityScale;

    float PlanetRadiusM;
    float ObserverAltM;
    uint Enabled;
    uint Pad0;

    uint ShapeNoiseSrv;
    uint DetailNoiseSrv;
    uint WeatherMapSrv;
    uint Pad1;
};

struct VolumetricEmitter
{
    float3 PosA;
    float RadiusA;

    float3 PosB;
    float TempK;

    float Density;
    float RadiusB;
    float PhaseG;
    uint TypeAndFlags;

    float3 Tint;
    float EmissiveBoost;
};

struct VolumetricFrameParams
{
    HeightFogParams HeightFog;
    CloudParams Clouds;
    AtmosphereParams Atmosphere;

    float4 CascadeOriginSize0;
    float4 CascadeOriginSize1;
    float4 CascadeOriginSize2;

    uint IndirectionSrv0;
    uint IndirectionSrv1;
    uint IndirectionSrv2;
    uint BrickEnabled;

    uint IndirectionUav0;
    uint IndirectionUav1;
    uint IndirectionUav2;
    uint BrickAllocUav;

    uint BrickDensitySrv;
    uint BrickColorSrv;
    uint BrickDensityUav;
    uint BrickColorUav;

    uint CoarseDensitySrv;
    uint CoarseColorSrv;
    uint CoarseDensityUav;
    uint CoarseColorUav;

    uint MarchWidth;
    uint MarchHeight;
    uint MarchScale;
    uint WrapSamplerIdx;

    float ZNear;
    float ZFar;
    uint BlueNoiseSrv;
    uint MarchResultUav;

    uint MarchResultSrv;
    uint MarchDepthUav;
    uint MarchDepthSrv;
    uint DepthSrv;

    uint LightCount;
    uint ViewportWidth;
    uint ViewportHeight;
    uint FrameIndex;

    uint ClampSamplerIdx;
    uint EmitterCount;
    uint BrickAllocListUav;
    uint BrickIndirectArgsUav;

    float3 SunDir;
    float SunIntensity;

    float3 SunColor;
    float TimeSeconds;

    float4 ActiveBoundsMin;
    float4 ActiveBoundsMax;

    uint BrickAllocSrv;
    uint MarchHistorySrv;
    uint MarchHistoryUav;
    uint PrevMarchDepthSrv;

    uint HasMarchHistory;
    uint ResolvedMarchSrv;
    uint ShadowDataSrv;
    uint LightBufferSrv;

    uint FluidParamsSrv;
    uint FluidBrickMetaSrv;
    uint FluidScalarAtlasSrv;
    uint FluidMacroMaskSrv;

    uint FluidIndirSrv0;
    uint FluidIndirSrv1;
    uint FluidIndirSrv2;
    uint FluidIndirSrv3;
};

float SampleBlueNoise(uint2 pixel, uint frameIndex, uint srvIdx)
{
    if (srvIdx == INVALID_VOL_SRV)
    {
        return 0.5f;
    }
    Texture2DArray<float> bnTex = ResourceDescriptorHeap[srvIdx];
    float base = bnTex.Load(int4(pixel & 63u, frameIndex & 15u, 0));
    return frac(base + 0.61803398875f * float(frameIndex / 16u));
}

struct MediumSample
{
    float3 SigmaS;
    float3 SigmaT;
    float3 InScatter;
    float3 Emission;
};

float HenyeyGreensteinPhase(float cosTheta, float g)
{
    float g2 = g * g;
    float denom = max(1.0f + g2 - 2.0f * g * cosTheta, 1e-4f);
    return (1.0f - g2) / (4.0f * ATMO_PI * pow(denom, 1.5f));
}

float DualLobeCloudPhase(float cosTheta)
{
    return lerp(
        HenyeyGreensteinPhase(cosTheta, -0.30f),
        HenyeyGreensteinPhase(cosTheta, 0.72f),
        0.72f);
}

// Analytic Planck approximation mapping Kelvin -> linear RGB HDR emission.
float3 BlackbodyRgb(float tempK)
{
    if (tempK < 650.0f)
    {
        return float3(0.0f, 0.0f, 0.0f);
    }

    float t = clamp(tempK, 650.0f, 12000.0f) / 100.0f;
    float r;
    float g;
    float b;

    if (t <= 66.0f)
    {
        r = 1.0f;
        g = saturate((99.4708025861f * log(max(t, 1.0f)) - 161.1195681661f) / 255.0f);
        if (t <= 19.0f)
        {
            b = 0.0f;
        }
        else
        {
            b = saturate((138.5177312231f * log(max(t - 10.0f, 1.0f)) - 305.0447927307f) / 255.0f);
        }
    }
    else
    {
        r = saturate((329.698727446f * pow(max(t - 60.0f, 1.0f), -0.1332047592f)) / 255.0f);
        g = saturate((288.1221695283f * pow(max(t - 60.0f, 1.0f), -0.0755148492f)) / 255.0f);
        b = 1.0f;
    }

    // Convert approximate sRGB curve to linear and apply Stefan-Boltzmann T^4 intensity ramp.
    float3 lin = pow(max(float3(r, g, b), 0.0f), 2.2f);
    float tNorm = saturate((tempK - 650.0f) / 2750.0f);
    float t2 = tNorm * tNorm;
    float intensity = t2 * t2 * 1.45f; // T^4 curve: warm cohesive golden-orange flame tongues without white blowout
    return lin * intensity;
}

// ============================================================================
// Verbatim Rust to Dust Tri3D Vector Curl, Gabor-LOD triNoise3dLod & blackbodyRamp
// (volumetric_raymarch.glsl:100-170, 285-290, 363-373)
// ============================================================================

float tri(float x)
{
    return abs(frac(x) - 0.5f);
}

float3 tri3(float3 p)
{
    return float3(
        tri(p.z + tri(p.y)),
        tri(p.z + tri(p.x)),
        tri(p.y + tri(p.x)));
}

float triSmooth(float x)
{
    return 0.25f * cos(6.28318530718f * x);
}

float3 tri3Centered(float3 p)
{
    return float3(
        triSmooth(p.z + triSmooth(p.y)),
        triSmooth(p.z + triSmooth(p.x)),
        triSmooth(p.y + triSmooth(p.x)));
}

float3 safeNorm(float3 v)
{
    float l2 = dot(v, v);
    return l2 > 1e-8f ? v * rsqrt(l2) : float3(0.0f, 1.0f, 0.0f);
}

float3 safeNormSmooth(float3 v)
{
    return v * rsqrt(dot(v, v) + 0.04f);
}

float3 Tri3D(float3 P, float3 PGolden)
{
    float3 t1 = safeNormSmooth(tri3Centered(P));
    float3 t2 = safeNormSmooth(tri3Centered(PGolden));
    return cross(t1, t2);
}

float triNoise3dLod(float3 p, float flowTime, float worldFreqPerMeter, float coneWidth)
{
    float z = 1.4f;
    float rz = 0.001f;
    float3 bp = p;
    for (int i = 0; i < 2; i++)
    {
        z *= 1.5f;
        float f_i = worldFreqPerMeter * (i == 0 ? 1.4f : 2.52f);
        float wF = coneWidth * f_i;
        float g_i = exp(-4.934802f * wF * wF);
        float octMean = 0.25f / z;
        if (g_i < 0.04f)
        {
            rz += octMean;
            if (i == 0)
            {
                rz += 0.25f / (z * 1.5f);
                break;
            }
            continue;
        }
        float3 dg = tri3(bp * 2.0f);
        p += dg + flowTime;
        bp *= 1.8f;
        p *= 1.2f;
        float octVal = tri(p.z + tri(p.x + tri(p.y))) / z;
        bp += 0.14f;
        rz += lerp(octMean, octVal, g_i);
    }
    return rz;
}

float3 aetheriaFlow(float3 pos, float flowScale, float scrollSpeed, float time)
{
    float3 field = pos / max(0.5f, flowScale);
    float s1 = time * scrollSpeed;
    float s2 = time * scrollSpeed * 1.61803398875f;
    float3 fl = Tri3D(field - float3(0.0f, s1, 0.0f), field * 1.61803398875f - float3(0.0f, s2, 0.0f));
    fl.y *= 0.5f;
    return fl;
}

float3 blackbodyRamp(float temp)
{
    // Tuned for AgX (TonemapAgxWhite=6.0) + GlowHdrThreshold=1.0: blazing white-gold cores -> molten orange-red edges
    float3 c0 = float3(0.55f, 0.04f, 0.003f);
    float3 c1 = float3(1.85f, 0.28f, 0.015f);
    float3 c2 = float3(3.60f, 0.92f, 0.075f);
    float3 c3 = float3(5.60f, 2.35f, 0.34f);
    float3 c4 = float3(7.60f, 4.45f, 1.35f);
    if (temp < 0.35f) return lerp(c0, c1, smoothstep(0.10f, 0.35f, temp));
    if (temp < 0.72f) return lerp(c1, c2, (temp - 0.35f) / 0.37f);
    if (temp < 1.10f) return lerp(c2, c3, (temp - 0.72f) / 0.38f);
    return lerp(c3, c4, clamp((temp - 1.10f) / 0.50f, 0.0f, 1.0f));
}

// Lightweight 2-octave scalar FBM for decoupled coarse height-fog modulation.
float Tri3DFogScalar(float3 p, float spd, float time)
{
    float z = 1.4f;
    float rz = 0.0f;
    float3 bp = p;
    [unroll]
    for (int i = 0; i < 2; i++)
    {
        float3 dg = tri3(bp * 2.0f);
        p += dg + time * spd;
        bp *= 1.8f;
        z *= 1.5f;
        p *= 1.2f;
        rz += tri(p.z + tri(p.x + tri(p.y))) / z;
        bp += 0.14f;
    }
    return rz;
}

float triNoise3d(float3 worldPos, HeightFogParams fog)
{
    // Single 2-octave evaluation for decoupled coarse height fog (scrolled smoothly by NoiseTime).
    float3 p = worldPos * max(fog.NoiseScale, 1e-4f) + float3(fog.NoiseTime * fog.FlowScroll, 0.0f, -fog.NoiseTime * fog.FlowScroll * 0.7f);
    float n = Tri3DFogScalar(p, 0.12f, fog.NoiseTime * 0.25f);
    return pow(saturate(n * 1.45f), max(fog.NoiseExponent, 0.05f));
}

// ============================================================================
// Analytic height fog + Aetheria nebula
// ============================================================================

void EvalHeightFogMedium(
    float3 worldPos,
    float3 viewDir,
    HeightFogParams fog,
    uint clampSamplerIdx,
    float3 sunDir,
    float3 sunColor,
    float sunIntensity,
    float sunVisibility,
    out float3 sigmaS,
    out float3 sigmaT,
    out float3 inScatter,
    out float3 emission)
{
    sigmaS = 0.0f;
    sigmaT = 0.0f;
    inScatter = 0.0f;
    emission = 0.0f;

    if (fog.Enabled == 0u || (fog.Density <= 0.0f && fog.FillDensity <= 0.0f && fog.PatchDensity <= 0.0f))
    {
        return;
    }

    float height = worldPos.y - fog.BaseY;
    float density = 0.0f;
    if (fog.Density > 0.0f)
    {
        float baseExp = exp(-max(height, -8.0f) * max(fog.HeightFalloff, 1e-4f));
        density += fog.Density * baseExp;
    }

    if (fog.FillDensity > 0.0f && fog.FillDistance > 0.0f)
    {
        float distNorm = saturate((height - fog.FillOffset) / max(fog.FillDistance, 1e-3f));
        density += fog.FillDensity * pow(1.0f - distNorm, max(fog.FillExponent, 0.05f));
    }

    float3 tint = fog.Albedo;
    if (fog.PatchSrv != INVALID_VOL_SRV)
    {
        Texture2D<float4> patchTex = ResourceDescriptorHeap[fog.PatchSrv];
        SamplerState samp = SamplerDescriptorHeap[clampSamplerIdx];
        float2 gridUv = saturate(worldPos.xz * fog.GridTransform.xy + fog.GridTransform.zw);
        float patchMask = patchTex.SampleLevel(samp, gridUv, 0.0f).r;
        float floorH = fog.BaseY + fog.FloorOffset;
        if (fog.SurfaceHeightSrv != INVALID_VOL_SRV)
        {
            Texture2D<float4> surfTex = ResourceDescriptorHeap[fog.SurfaceHeightSrv];
            floorH = surfTex.SampleLevel(samp, gridUv, 0.0f).r + fog.FloorOffset;
        }
        float patchH = floorH + 8.0f;
        if (fog.PatchHeightSrv != INVALID_VOL_SRV)
        {
            Texture2D<float4> phTex = ResourceDescriptorHeap[fog.PatchHeightSrv];
            patchH = phTex.SampleLevel(samp, gridUv, 0.0f).r;
        }
        float floorFactor = saturate((worldPos.y - floorH) / max(fog.FloorBlend, 1e-3f));
        float patchFactor = saturate((patchH - worldPos.y) / max(fog.PatchBlend, 1e-3f));
        density += fog.PatchDensity * patchMask * (1.0f - floorFactor) * patchFactor;

        if (fog.TintSrv != INVALID_VOL_SRV)
        {
            Texture2D<float4> tintTex = ResourceDescriptorHeap[fog.TintSrv];
            float mip = max(fog.TintLodExponent, 0.0f);
            tint *= tintTex.SampleLevel(samp, gridUv, mip).rgb;
        }
    }

    if (fog.NoiseAmplitude > 0.0f)
    {
        float n = triNoise3d(worldPos, fog);
        density *= max(0.0f, 1.0f + (n - 0.5f) * 2.0f * fog.NoiseAmplitude);
    }

    density = max(density, 0.0f);
    if (density <= 1e-6f)
    {
        return;
    }

    float extScale = max(fog.ExtinctionScale, 1e-3f) * (fog.Extinction > 0.0f ? fog.Extinction : 1.0f);
    float scatter = density;
    float extinct = density * extScale;
    float cosTheta = dot(viewDir, sunDir);
    float phase = HenyeyGreensteinPhase(cosTheta, clamp(fog.PhaseG, -0.85f, 0.85f));

    sigmaS = tint * scatter;
    sigmaT = float3(extinct, extinct, extinct);

    float3 ambient = float3(0.08f, 0.10f, 0.14f) * max(fog.Luminance, 0.0f);
    inScatter = sigmaS * (sunColor * sunIntensity * sunVisibility * phase * 0.25f + ambient);
}

// ============================================================================
// 3-Cascade Multiresolution Sparse Brickmap (L0 -> L1 -> L2 -> Coarse)
// ============================================================================

void GetCascadeInfo(
    VolumetricFrameParams params,
    uint cascadeIdx,
    out float3 origin,
    out float brickSize,
    out uint indSrv,
    out uint indUav)
{
    if (cascadeIdx == 0u)
    {
        origin = params.CascadeOriginSize0.xyz;
        brickSize = params.CascadeOriginSize0.w;
        indSrv = params.IndirectionSrv0;
        indUav = params.IndirectionUav0;
    }
    else if (cascadeIdx == 1u)
    {
        origin = params.CascadeOriginSize1.xyz;
        brickSize = params.CascadeOriginSize1.w;
        indSrv = params.IndirectionSrv1;
        indUav = params.IndirectionUav1;
    }
    else
    {
        origin = params.CascadeOriginSize2.xyz;
        brickSize = params.CascadeOriginSize2.w;
        indSrv = params.IndirectionSrv2;
        indUav = params.IndirectionUav2;
    }
}

bool TrySampleAtlasBrick(
    float3 worldPos,
    float3 origin,
    float brickSize,
    uint indSrv,
    uint cascadeIdx,
    VolumetricFrameParams params,
    SamplerState clampSamp,
    out float4 dSample,
    out float4 cSample,
    out uint hitCascade)
{
    dSample = float4(0.0f, 0.0f, 1.0f, 2.0f);
    cSample = float4(0.5f, 0.5f, 0.5f, 0.0f);
    hitCascade = INVALID_VOL_SRV;

    if (indSrv == INVALID_VOL_SRV)
    {
        return false;
    }

    float3 rel = (worldPos - origin) / max(brickSize, 1e-4f);
    if (any(rel < 0.0f) || any(rel >= float3(BRICK_GRID_X, BRICK_GRID_Y, BRICK_GRID_Z)))
    {
        return false;
    }

    Texture3D<uint> indirection = ResourceDescriptorHeap[indSrv];
    float3 brickCoordF = floor(rel);
    uint3 brickCoord = uint3(brickCoordF);
    uint brickIdx = indirection.Load(int4(brickCoord, 0));
    if (brickIdx == INVALID_VOL_SRV)
    {
        return false;
    }

    if (brickIdx < BRICK_MAX_COUNT)
    {
        Texture3D<float4> densityAtlas = ResourceDescriptorHeap[params.BrickDensitySrv];
        Texture3D<float4> colorAtlas = ResourceDescriptorHeap[params.BrickColorSrv];

        // Derive brickLocal from the exact same brickCoordF as indirection.Load so IEEE-754
        // rounding at cell faces (e.g. rel.y = 8.0 - eps) can never mismatch floor/frac and wrap 0 <-> 1.
        float3 brickLocal = saturate(rel - brickCoordF);
        uint3 atlasOrigin = uint3(
            (brickIdx & 7u) * 8u,
            ((brickIdx >> 3) & 7u) * 8u,
            ((brickIdx >> 6) & 7u) * 8u);
        // 6^3 interior + 1-voxel apron inside 8^3 physical brick for seamless HW trilinear filtering.
        float3 atlasUv = (float3(atlasOrigin) + (1.0f + brickLocal * 6.0f)) / BRICK_ATLAS_DIM;
        dSample = densityAtlas.SampleLevel(clampSamp, atlasUv, 0.0f);
        cSample = colorAtlas.SampleLevel(clampSamp, atlasUv, 0.0f);
        hitCascade = cascadeIdx;
        return true;
    }

    if (cascadeIdx == 2u && brickIdx == BRICK_COARSE_LOD_SENTINEL &&
        params.CoarseDensitySrv != INVALID_VOL_SRV &&
        params.CoarseColorSrv != INVALID_VOL_SRV)
    {
        Texture3D<float4> coarseDensity = ResourceDescriptorHeap[params.CoarseDensitySrv];
        Texture3D<float4> coarseColor = ResourceDescriptorHeap[params.CoarseColorSrv];
        float3 coarseUv = rel / float3(BRICK_GRID_X, BRICK_GRID_Y, BRICK_GRID_Z);
        dSample = coarseDensity.SampleLevel(clampSamp, coarseUv, 0.0f);
        cSample = coarseColor.SampleLevel(clampSamp, coarseUv, 0.0f);
        hitCascade = 3u;
        return true;
    }

    return false;
}

// Smooth border fade across outer 12.5% per side (~25% of cascade diameter: 4 bricks XZ, 2 bricks Y).
float ComputeCascadeEdgeFade(float3 worldPos, float3 origin, float brickSize)
{
    float3 gridDim = float3(BRICK_GRID_X, BRICK_GRID_Y, BRICK_GRID_Z);
    float3 rel = (worldPos - origin) / max(brickSize, 1e-4f);
    float3 margin = gridDim * 0.125f;
    float3 distToEdge = min(rel, gridDim - rel);
    float3 fadeAxis = saturate(distToEdge / max(margin, 1e-4f));
    float f = min(min(fadeAxis.x, fadeAxis.y), fadeAxis.z);
    return smoothstep(0.0f, 1.0f, f);
}

// Fast occupancy query for 3D DDA empty-space skipping in VolumetricMarch.
// Straight-line L0 -> L1 -> L2 checks (avoids unrolled loop + dynamic descriptor early-return).
// When the 512-slot brick pool is NOT saturated, checks ONLY the finest cascade containing worldPos
// so giant L2 bricks (8m) NEVER cause false-positive marching inside empty L0/L1 space.
// When saturated (overflow), falls through to coarser cascades / coarse fallback so no emitter drops.
bool IsBrickOccupied(
    float3 worldPos,
    VolumetricFrameParams params,
    bool poolSaturated,
    out uint hitCascade,
    out float3 cellOrigin,
    out float cellBrickSize)
{
    hitCascade = INVALID_VOL_SRV;
    cellOrigin = params.CascadeOriginSize2.xyz;
    cellBrickSize = max(params.CascadeOriginSize2.w, 1e-4f);

    float3 gridDim = float3(BRICK_GRID_X, BRICK_GRID_Y, BRICK_GRID_Z);

    // L0
    if (params.IndirectionSrv0 != INVALID_VOL_SRV)
    {
        float bs0 = max(params.CascadeOriginSize0.w, 1e-4f);
        float3 rel0 = (worldPos - params.CascadeOriginSize0.xyz) / bs0;
        if (all(rel0 >= 0.0f) && all(rel0 < gridDim))
        {
            hitCascade = 0u;
            cellOrigin = params.CascadeOriginSize0.xyz;
            cellBrickSize = bs0;
            Texture3D<uint> ind0 = ResourceDescriptorHeap[params.IndirectionSrv0];
            uint b0 = ind0.Load(int4(uint3(floor(rel0)), 0));
            if (b0 < BRICK_MAX_COUNT)
            {
                return true;
            }
            if (!poolSaturated)
            {
                return false;
            }
        }
    }

    // L1
    if (params.IndirectionSrv1 != INVALID_VOL_SRV)
    {
        float bs1 = max(params.CascadeOriginSize1.w, 1e-4f);
        float3 rel1 = (worldPos - params.CascadeOriginSize1.xyz) / bs1;
        if (all(rel1 >= 0.0f) && all(rel1 < gridDim))
        {
            if (hitCascade == INVALID_VOL_SRV)
            {
                hitCascade = 1u;
                cellOrigin = params.CascadeOriginSize1.xyz;
                cellBrickSize = bs1;
            }
            Texture3D<uint> ind1 = ResourceDescriptorHeap[params.IndirectionSrv1];
            uint b1 = ind1.Load(int4(uint3(floor(rel1)), 0));
            if (b1 < BRICK_MAX_COUNT)
            {
                hitCascade = 1u;
                cellOrigin = params.CascadeOriginSize1.xyz;
                cellBrickSize = bs1;
                return true;
            }
            if (!poolSaturated)
            {
                return false;
            }
        }
    }

    // L2
    if (params.IndirectionSrv2 != INVALID_VOL_SRV)
    {
        float bs2 = max(params.CascadeOriginSize2.w, 1e-4f);
        float3 rel2 = (worldPos - params.CascadeOriginSize2.xyz) / bs2;
        if (all(rel2 >= 0.0f) && all(rel2 < gridDim))
        {
            if (hitCascade == INVALID_VOL_SRV)
            {
                hitCascade = 2u;
                cellOrigin = params.CascadeOriginSize2.xyz;
                cellBrickSize = bs2;
            }
            Texture3D<uint> ind2 = ResourceDescriptorHeap[params.IndirectionSrv2];
            uint b2 = ind2.Load(int4(uint3(floor(rel2)), 0));
            if (b2 < BRICK_MAX_COUNT || b2 == BRICK_COARSE_LOD_SENTINEL)
            {
                hitCascade = 2u;
                cellOrigin = params.CascadeOriginSize2.xyz;
                cellBrickSize = bs2;
                return true;
            }
        }
    }

    return false;
}

bool SampleMultiresBrickAtlas(
    float3 worldPos,
    VolumetricFrameParams params,
    out float4 dSample,
    out float4 cSample,
    out uint hitCascade)
{
    dSample = float4(0.0f, 0.0f, 1.0f, 2.0f);
    cSample = float4(0.5f, 0.5f, 0.5f, 0.0f);
    hitCascade = INVALID_VOL_SRV;

    if (params.BrickDensitySrv == INVALID_VOL_SRV || params.BrickColorSrv == INVALID_VOL_SRV)
    {
        return false;
    }

    SamplerState clampSamp = SamplerDescriptorHeap[params.ClampSamplerIdx];
    bool poolSaturated = false;
    if (params.BrickAllocSrv != INVALID_VOL_SRV)
    {
        ByteAddressBuffer allocBuf = ResourceDescriptorHeap[params.BrickAllocSrv];
        poolSaturated = allocBuf.Load(0u) >= BRICK_MAX_COUNT;
    }

    float3 gridDim = float3(BRICK_GRID_X, BRICK_GRID_Y, BRICK_GRID_Z);

    [loop]
    for (uint c = 0u; c < 3u; c++)
    {
        float3 orig;
        float bs;
        uint indSrv;
        uint unusedUav;
        GetCascadeInfo(params, c, orig, bs, indSrv, unusedUav);
        if (TrySampleAtlasBrick(worldPos, orig, bs, indSrv, c, params, clampSamp, dSample, cSample, hitCascade))
        {
            if (c < 2u)
            {
                float edgeFade = ComputeCascadeEdgeFade(worldPos, orig, bs);
                if (edgeFade < 0.999f)
                {
                    float3 origN;
                    float bsN;
                    uint indSrvN;
                    GetCascadeInfo(params, c + 1u, origN, bsN, indSrvN, unusedUav);
                    float4 dNext, cNext;
                    uint hNext;
                    if (TrySampleAtlasBrick(worldPos, origN, bsN, indSrvN, c + 1u, params, clampSamp, dNext, cNext, hNext))
                    {
                        float blend = 1.0f - edgeFade;
                        dSample = lerp(dSample, dNext, blend);
                        cSample = lerp(cSample, cNext, blend);
                    }
                }
            }
            return true;
        }

        // Match IsBrickOccupied: when the brick pool is not saturated, do not fall through
        // from an empty fine cascade cell into a giant coarser L1/L2 brick.
        if (!poolSaturated && c < 2u && indSrv != INVALID_VOL_SRV)
        {
            float3 relC = (worldPos - orig) / max(bs, 1e-4f);
            if (all(relC >= 0.0f) && all(relC < gridDim))
            {
                return false;
            }
        }
    }

    return false;
}

bool RayAabbIntersect(float3 origin, float3 dir, float3 boxMin, float3 boxMax, out float tEnter, out float tExit)
{
    float3 invDir = 1.0f / select(abs(dir) > 1e-6f, dir, select(dir >= 0.0f, float3(1e-6f, 1e-6f, 1e-6f), float3(-1e-6f, -1e-6f, -1e-6f)));
    float3 t0 = (boxMin - origin) * invDir;
    float3 t1 = (boxMax - origin) * invDir;
    float3 tMin = min(t0, t1);
    float3 tMax = max(t0, t1);
    tEnter = max(max(tMin.x, tMin.y), tMin.z);
    tExit = min(min(tMax.x, tMax.y), tMax.z);
    return tExit >= max(tEnter, 0.0f);
}

// Compute the distance along ray (origin + dir * t) to the next exit face of the brick cell containing t.
float AdvanceToNextBrickCell(float3 origin, float3 dir, float tCur, float3 cascadeOrigin, float brickSize)
{
    float bs = max(brickSize, 1e-4f);
    float3 pos = origin + dir * tCur;
    float3 rel = (pos - cascadeOrigin) / bs;
    float3 cell = floor(rel);
    float3 cellMin = cascadeOrigin + cell * bs;
    float3 cellMax = cellMin + bs;

    float3 invDir = 1.0f / select(abs(dir) > 1e-6f, dir, select(dir >= 0.0f, float3(1e-6f, 1e-6f, 1e-6f), float3(-1e-6f, -1e-6f, -1e-6f)));
    float3 tTarget = select(dir >= 0.0f, cellMax, cellMin);
    float3 tPlane = (tTarget - origin) * invDir;

    // Ignore axes nearly parallel to the ray to avoid degenerate 0-length jumps.
    tPlane = select(abs(dir) > 1e-6f, tPlane, float3(1e9f, 1e9f, 1e9f));
    float tExit = min(min(tPlane.x, tPlane.y), tPlane.z);
    return max(tExit, tCur) + 0.002f;
}

// Exact antiderivative of smoothstep(0, 1, u) = 3u^2 - 2u^3:
// G(u) = 0 for u <= 0; u^3 - 0.5*u^4 for u in (0,1); 0.5 + (u - 1) for u >= 1.
float SmoothstepAntiderivative(float u)
{
    if (u <= 0.0f) return 0.0f;
    if (u >= 1.0f) return 0.5f + (u - 1.0f);
    float u2 = u * u;
    return u2 * u * (1.0f - 0.5f * u);
}

// Analytic mean of smoothstep(edge0, edge1, s) over linear segment s in [sFront, sBack].
// Works for both increasing (edge1 > edge0) and decreasing (edge0 > edge1) ramps.
float PreIntegratedSmoothstep(float edge0, float edge1, float sFront, float sBack)
{
    float invSpan = 1.0f / (edge1 - edge0);
    float u0 = (sFront - edge0) * invSpan;
    float u1 = (sBack - edge0) * invSpan;
    float du = u1 - u0;
    if (abs(du) < 1e-4f)
    {
        return smoothstep(0.0f, 1.0f, 0.5f * (u0 + u1));
    }
    return (SmoothstepAntiderivative(u1) - SmoothstepAntiderivative(u0)) / du;
}

void SampleBrickmapMediumFromProbe(
    float3 worldPos,
    float4 dProbe,
    float4 cProbe,
    float3 viewDir,
    VolumetricFrameParams params,
    float coneWidth,
    bool hasPrevWarped,
    float prevWarpedDist,
    out float outWarpedDist,
    out bool outHasWarped,
    out float3 sigmaS,
    out float3 sigmaT,
    out float3 emission,
    out float phaseG)
{
    outWarpedDist = 1.5f;
    outHasWarped = false;
    sigmaS = 0.0f;
    sigmaT = 0.0f;
    emission = 0.0f;
    phaseG = 0.45f;

    float elapsed = params.TimeSeconds;
    float emitterRadius = max(dProbe.b, 0.25f);
    bool isWoodFlame = cProbe.a > 0.65f;

    float3 evalPos;
    float heightFrac = 0.0f;

    float3 flameCurl1 = float3(0.0f, 0.0f, 0.0f);
    float3 flameCurl2 = float3(0.0f, 0.0f, 0.0f);
    float3 flameCurl3 = float3(0.0f, 0.0f, 0.0f);
    float3 p1 = worldPos;
    float3 p2 = worldPos;

    float l0Weight = (params.IndirectionSrv0 != INVALID_VOL_SRV)
        ? ComputeCascadeEdgeFade(worldPos, params.CascadeOriginSize0.xyz, params.CascadeOriginSize0.w)
        : 0.0f;
    float distantWeight = 1.0f - l0Weight;

    [branch]
    if (isWoodFlame)
    {
        // Two fixed orthonormal 3D rotation matrices (Euler 37/53/29 deg and -41/23/67 deg)
        // so Tri3D's underlying lattice axes never align with world X/Y/Z.
        static const float3x3 ROT3_A = float3x3(
            0.526359f, 0.033183f, 0.849614f,
            0.291766f, 0.931517f, -0.217139f,
            -0.798636f, 0.362181f, 0.480631f);
        static const float3x3 ROT3_B = float3x3(
            0.359670f, -0.794875f, -0.488683f,
            0.847329f, 0.058924f, 0.527789f,
            -0.390731f, -0.603906f, 0.694714f);

        heightFrac = saturate(cProbe.r);

        // Fast conservative empty-space skip inside allocated bricks before any Tri3D ALU.
        float distApprox = dProbe.a * emitterRadius;
        float baseR = max(emitterRadius, 0.12f);
        float skipPad = baseR * 1.42f + 0.22f;
        if (distApprox > skipPad)
        {
            return;
        }

        // Graceful asymmetric S-curve plume bend anchored at the fuel bed + buoyant sway.
        float swayPhase = elapsed * 1.75f - worldPos.y * 2.0f;
        float2 bulkSway = float2(
            sin(swayPhase) * 0.55f + sin(swayPhase * 1.618f + 1.4f) * 0.45f,
            cos(swayPhase * 1.13f + 0.7f) * 0.55f + sin(swayPhase * 1.91f) * 0.45f);
        float sCurve = sin(heightFrac * 4.4f + 0.35f) * smoothstep(0.06f, 0.42f, heightFrac);

        // Iterative (chained) 3D-rotated Tri3D vector domain warp into smooth SDF.
        // Zero raw Tri3D scalar ever enters density, distance, color, or heat.
        // Octave 1: Macro buoyancy plumes & billowing S-bend forks.
        float whip1 = pow(max(heightFrac, 0.02f), 0.90f);
        float3 q1 = worldPos * float3(2.35f, 1.30f, 2.35f) - float3(0.0f, elapsed * 1.25f, 0.0f);
        flameCurl1 = Tri3D(q1, q1 * 1.61803398875f + float3(2.3f, -elapsed * 0.75f, 1.7f));
        float amp1 = lerp(0.054f, 0.155f, whip1);
        // Smoothly crossfade distant L1/L2 sway across the 6m..8m L0 border so flames stay lively without snapping.
        float swayScale = lerp(1.0f, 0.72f, distantWeight);
        amp1 *= swayScale;
        float3 warp1 = float3(flameCurl1.x, flameCurl1.y * 0.60f, flameCurl1.z) * amp1;
        warp1.xz += bulkSway * (lerp(0.010f, 0.036f, whip1) * swayScale);
        warp1.z += sCurve * (0.072f * swayScale);
        p1 = worldPos - warp1;

        // Octave 2: Crisp curling Kelvin-Helmholtz flame tongues evaluated at already-warped + 3D-rotated coord.
        // Elongated along world Y before rotation so rising tongues curl gracefully upward.
        float wF2 = coneWidth * 4.9f;
        float g2 = exp(-4.934802f * wF2 * wF2);
        p2 = p1;
        if (g2 > 0.06f)
        {
            float3 coord2 = mul(ROT3_A, p1 * float3(4.90f, 2.85f, 4.90f) - float3(0.0f, elapsed * 2.10f, 0.0f));
            float3 rawCurl2 = Tri3D(coord2, coord2 * 1.61803398875f + float3(-1.9f, -elapsed * 1.28f, 3.1f));
            flameCurl2 = mul(rawCurl2, ROT3_A);
            float amp2 = lerp(0.046f, 0.055f, smoothstep(0.20f, 0.48f, heightFrac))
                       * lerp(1.00f, 0.84f, smoothstep(0.55f, 0.94f, heightFrac)) * g2;
            p2 = p1 - float3(flameCurl2.x, flameCurl2.y * 0.62f, flameCurl2.z) * amp2;
        }

        // Octave 3: Fine lacy fuel-bed & mid-body plasma curls.
        // Peak INSIDE the lower-mid belly (dProbe.a < 0.72) for razor-sharp incandescent folds;
        // taper gently at the outer rim so outer tongues stay connected with zero detached slivers or rim hairlines.
        float wF3 = coneWidth * 8.8f;
        float g3 = exp(-4.934802f * wF3 * wF3);
        float3 p3 = p2;
        if (g3 > 0.08f && heightFrac < 0.62f && distApprox < baseR + 0.22f)
        {
            float3 coord3 = mul(ROT3_B, p2 * float3(8.80f, 5.40f, 8.80f) - float3(0.0f, elapsed * 3.10f, 0.0f));
            float3 rawCurl3 = Tri3D(coord3, coord3 * 1.61803398875f + float3(3.7f, -elapsed * 1.80f, -2.1f));
            flameCurl3 = mul(rawCurl3, ROT3_B);
            float heightWeight = smoothstep(0.62f, 0.36f, heightFrac);
            float distWeight = smoothstep(baseR + 0.22f, baseR + 0.02f, distApprox);
            float innerEdgeWeight = lerp(1.14f, 0.42f, smoothstep(0.54f, 0.88f, dProbe.a));
            float amp3 = 0.044f * heightWeight * distWeight * innerEdgeWeight * g3;
            p3 = p2 - float3(flameCurl3.x, flameCurl3.y * 0.60f, flameCurl3.z) * amp3;
        }

        evalPos = p3;
    }
    else
    {
        // Gabor-attenuated verbatim RtD Tri3D vector curl advection scaled by actual emitterRadius.
        float curlW = coneWidth * 0.154f;
        float curlLod = exp(-4.934802f * curlW * curlW);
        float curlScale = clamp(emitterRadius * 0.22f, 0.08f, 0.85f);
        float3 curlOffset = (curlLod < 0.06f)
            ? float3(0.0f, 0.0f, 0.0f)
            : aetheriaFlow(worldPos, max(2.2f, emitterRadius * 2.4f), 0.11f, elapsed) * (curlLod * curlScale);
        evalPos = worldPos - curlOffset;
    }

    float4 dSample;
    float4 cSample;
    uint hitCascade;
    if (!SampleMultiresBrickAtlas(evalPos, params, dSample, cSample, hitCascade))
    {
        return;
    }

    [branch]
    if (isWoodFlame)
    {
        float probeHeight = saturate(cProbe.r);
        float smoothDist = dSample.a;
        bool validFlame = (smoothDist < 1.49f && cSample.a > 0.65f);

        float flameMask = 0.0f;
        float optExt = 0.0f;
        float3 flameEmission = 0.0f;

        if (validFlame)
        {
            heightFrac = saturate(cSample.r);
            float flameBoost = max(cSample.g * 12.0f, 0.5f);

            // Pure warped-SDF geometry ONLY: Tri3D was used strictly as the 3D vector domain warp on evalPos.
            // Zero raw Tri3D/noise scalar values ever enter density, distance, color, or heat.
            float taperBias = lerp(-0.04f, lerp(0.24f, 0.20f, distantWeight), heightFrac * heightFrac);
            float warpedDist = clamp(smoothDist + taperBias, 0.0f, 1.5f);
            outWarpedDist = warpedDist;
            outHasWarped = true;

            // Crisp 0.028 analytic 1D pre-integrated laminar flame front over [prevWarpedDist, warpedDist]
            // (Engel, Kraus & Ertl 2001; Rottger et al. 2000) — silky laminar edges without opaque wax clipping.
            flameMask = hasPrevWarped
                ? PreIntegratedSmoothstep(0.868f, 0.840f, prevWarpedDist, warpedDist)
                : smoothstep(0.868f, 0.840f, warpedDist);
            if (flameMask > 0.005f)
            {
                // Diffusion-flame sheet structure (Nguyen, Fedkiw & Jensen 2002):
                // Outer mantle & upper curling tongues burn saturated translucent fiery orange-red;
                // tight internal fold ridges blaze electric incandescent white-hot yellow while troughs drop into glowing orange-red/amber.
                // Clamp high yellow heat cleanly away from dim upper/grazing pixels so thin flame over stone never reads olive/ochre.
                float maxHeat = lerp(1.0f, 0.48f, pow(max(heightFrac, 0.0f), 0.72f));
                float coreDist = smoothstep(0.865f, 0.240f, warpedDist);
                float innerMantle = smoothstep(0.868f, 0.520f, warpedDist);
                float foldRaw = dProbe.a - dSample.a;
                float crestSharp = smoothstep(-0.010f, 0.072f, foldRaw);
                float foldMod = smoothstep(-0.028f, 0.078f, foldRaw);
                float bedCrest = lerp(0.03f, 1.0f, crestSharp);
                float bedHeat = lerp(0.28f, 0.0f, smoothstep(0.06f, 0.56f, heightFrac)) * bedCrest;
                float edgeClamp = lerp(0.22f, 1.0f, smoothstep(0.18f, 0.76f, flameMask)) * lerp(0.16f, 1.0f, innerMantle);
                float upperHeatGate = lerp(0.44f, 1.0f, smoothstep(0.56f, 0.28f, heightFrac));
                float rawHeat = saturate((coreDist * 0.78f + bedHeat) * lerp(0.12f, 1.56f, foldMod) * edgeClamp * upperHeatGate);
                // Smoothly blend distant L1/L2 golden-amber core heat across the 6m..8m L0 border
                // to avoid uniform salmon-red washout under ACES 2.0 tone mapping.
                float distHeat = coreDist * lerp(0.92f, 0.42f, heightFrac) * smoothstep(0.10f, 0.65f, flameMask);
                rawHeat = lerp(rawHeat, max(rawHeat, distHeat), distantWeight);
                float heat = min(rawHeat, maxHeat);

                // 5-stop ACES 2.0 ramp: saturated fiery orange -> golden-amber -> blazing incandescent white-hot yellow crests ONLY above 0.78.
                float3 emberCol      = float3(1.24f, 0.048f, 0.000f);
                float3 orangeCol     = float3(2.08f, 0.310f, 0.000f);
                float3 goldCol       = float3(2.55f, 1.020f, 0.000f);
                float3 yellowCol     = float3(3.55f, 2.950f, 0.000f);
                float3 coreCol       = float3(5.85f, 5.250f, 0.140f);
                float3 flameRgb;
                if (heat < 0.26f)
                    flameRgb = lerp(emberCol, orangeCol, smoothstep(0.0f, 0.26f, heat));
                else if (heat < 0.54f)
                    flameRgb = lerp(orangeCol, goldCol, smoothstep(0.26f, 0.54f, heat));
                else if (heat < 0.78f)
                    flameRgb = lerp(goldCol, yellowCol, smoothstep(0.54f, 0.78f, heat));
                else
                    flameRgb = lerp(yellowCol, coreCol, smoothstep(0.78f, 0.96f, heat));

                // Translucent luminous plasma optical depth (11.8-13.8 m^-1):
                // lets 2-3 overlapping curled plasma sheets sum luminously into crisp incandescent ridges
                // while outer tongues stay saturated translucent fiery orange (zero opaque red wax).
                float sigmaExt = lerp(13.8f, 11.8f, heightFrac);
                optExt = flameMask * sigmaExt;
                float sheetIntensity = lerp(0.80f, 1.22f, saturate(coreDist * 0.30f + crestSharp * 0.70f));
                sheetIntensity = lerp(sheetIntensity, lerp(0.85f, 1.32f, coreDist), distantWeight);
                float emissionScale = sigmaExt * clamp(dSample.r, 0.92f, 1.08f) * sheetIntensity;
                flameEmission = flameRgb * (emissionScale * flameMask);
            }
        }

        // Subtle, silky warm translucent upper-left wispy smoke ribbon.
        // Smooth Octave 1 (+ gentle Octave 2) warp ONLY — zero Octave 3 curdling, no wide balloon over arch.
        float sExt = 0.0f;
        float3 smokeEm = 0.0f;
        if (flameMask < 0.65f && probeHeight > 0.24f)
        {
            float baseRSmoke = max(emitterRadius, 0.12f);
            float distSmoke = dProbe.a * emitterRadius;
            if (distSmoke > baseRSmoke * 0.62f && distSmoke < baseRSmoke * 1.25f + 0.16f)
            {
                float4 dS1;
                float4 cS1;
                uint hS1;
                float smokeLean = saturate((probeHeight - 0.24f) / 0.58f);
                float wave = sin(probeHeight * 6.2f - elapsed * 1.8f) * 0.050f + cos(probeHeight * 9.5f - elapsed * 2.4f) * 0.022f;
                float3 gentleCurl2 = float3(flameCurl2.x, flameCurl2.y * 0.62f, flameCurl2.z) * lerp(0.025f, 0.055f, smokeLean);
                // Basin 0 views from +X -> -X, so screen-left is +Z; slender shift toward -Z curls smoke gracefully up-left.
                float3 smokePos = p1 - gentleCurl2 + float3(0.01f, -0.04f, -(0.16f * smokeLean + wave));
                if (SampleMultiresBrickAtlas(smokePos, params, dS1, cS1, hS1) && dS1.a < 1.49f && cS1.a > 0.65f)
                {
                    float heightFracS1 = saturate(cS1.r);
                    if (heightFracS1 > 0.28f)
                    {
                        float taperBiasS1 = lerp(-0.01f, 0.12f, heightFracS1 * heightFracS1);
                        float warpedDistS1 = clamp(dS1.a + taperBiasS1, 0.0f, 1.5f);
                        if (warpedDistS1 > 0.78f && warpedDistS1 < 1.24f)
                        {
                            float smokeBand = smoothstep(0.78f, 0.96f, warpedDistS1) * smoothstep(1.24f, 0.98f, warpedDistS1);
                            float smokeHeight = smoothstep(0.28f, 0.48f, heightFracS1) * smoothstep(1.0f, 0.76f, heightFracS1);
                            float smokeMask = smokeBand * smokeHeight * (1.0f - flameMask);
                            if (smokeMask > 0.005f)
                            {
                                float awayFade = saturate((warpedDistS1 - 0.78f) / 0.42f);
                                float3 smokeCol = lerp(float3(1.18f, 0.48f, 0.06f), float3(0.50f, 0.27f, 0.10f), awayFade);
                                sExt = smokeMask * 2.40f;
                                smokeEm = smokeCol * sExt;
                            }
                        }
                    }
                }
            }
        }

        float totalExt = optExt + sExt;
        if (totalExt > 0.005f)
        {
            sigmaT = float3(totalExt, totalExt, totalExt);
            sigmaS = 0.0f;
            emission = flameEmission + smokeEm;
            phaseG = (flameMask > 0.005f) ? 0.25f : 0.35f;
        }
        return;
    }

    float peakDensity = max(dSample.r, 0.0f);
    float smoothDistNorm = dSample.a;
    if (peakDensity <= 1e-5f || smoothDistNorm >= 1.49f)
    {
        return;
    }

    emitterRadius = max(dSample.b, 0.25f);
    float tempK = dSample.g;

    // Exact radius-scaled two-octave Gabor-LOD triNoise3dLod (single-pass RtD displacement).
    float invNoiseScale = 0.32f / max(0.45f, emitterRadius * 0.95f);
    float3 nCoord = evalPos * invNoiseScale;
    float n1 = triNoise3dLod(nCoord, elapsed * 0.32f, invNoiseScale, coneWidth);
    float s2 = invNoiseScale * 3.6f;
    float wFN2 = coneWidth * (s2 * 1.4f);
    float gN2 = exp(-4.934802f * wFN2 * wFN2);
    float n2 = (gN2 < 0.14f) ? 0.20f : triNoise3dLod(nCoord * 3.6f, elapsed * 0.52f, s2, coneWidth);
    float dispAmp = 0.35f + 0.65f * saturate(smoothDistNorm);
    float disp = ((n1 - 0.45f * n2) - 0.11f) * 2.4f * dispAmp;
    float warpedDist = clamp(smoothDistNorm - disp, 0.0f, 1.2f);
    if (warpedDist >= 1.0f)
    {
        return;
    }

    // True SDF displacement, zero attenuation, zero double-cooked noise.
    float rawDens = peakDensity * smoothstep(1.0f, 0.15f, warpedDist);
    if (rawDens <= 0.002f)
    {
        return;
    }

    float3 albedo = max(cSample.rgb, float3(0.24f, 0.23f, 0.22f));
    float emissiveBoost = min(cSample.a, 0.45f) * (12.0f / 0.45f);
    float omega0 = (emissiveBoost > 0.1f) ? 0.50f : 0.72f;
    float stepNoise = saturate((n1 - 0.45f * n2) * 2.5f + 0.25f);
    phaseG = 0.45f;

    // Layer 1 & 2: Verbatim RtD inverse-density velvety charcoal soot contour (volumetric_raymarch.glsl:838-851).
    // Dense interiors stay deep charcoal soot; rimBoost (1.65) applies strictly to thin outer sunlit vapor edges.
    float sootContour = 1.0f / (1.0f + 4.6f * rawDens);
    float rimFactor = 1.0f + 0.65f * smoothstep(0.25f, 0.72f, sootContour);
    float vaporEdgeFade = smoothstep(0.0f, 0.08f, rawDens);
    float3 sootAlbedo = albedo * (sootContour * vaporEdgeFade * rimFactor);

    sigmaT = float3(rawDens, rawDens, rawDens);
    sigmaS = sootAlbedo * (rawDens * omega0);

    // Layer 3: Sharp turbulent core-only combustion peeking through dark soot crevices (volumetric_raymarch.glsl:821, 853-866).
    if (emissiveBoost > 0.0f && tempK > 650.0f)
    {
        float coreRadial = pow(clamp(1.0f - warpedDist, 0.0f, 1.0f), 1.90f);
        float baseTempNorm = saturate((tempK - 650.0f) / 1800.0f) * 1.95f;
        float coreTemp = baseTempNorm * coreRadial;
        float coreSignal = coreTemp * (0.85f + 0.30f * stepNoise);
        float coreGate = smoothstep(0.45f, 0.95f, coreSignal);
        if (coreGate > 0.001f)
        {
            float coreGlow = pow(clamp(rawDens, 0.0f, 1.6f), 1.65f) * coreGate;
            float3 bb = blackbodyRamp(coreTemp);
            emission = bb * (coreGlow * 3.2f) * max(emissiveBoost * 0.25f, 0.55f);
        }
    }
}

void SampleBrickmapMediumPreInt(
    float3 worldPos,
    float3 viewDir,
    VolumetricFrameParams params,
    float coneWidth,
    bool hasPrevWarped,
    float prevWarpedDist,
    out float outWarpedDist,
    out bool outHasWarped,
    out float3 sigmaS,
    out float3 sigmaT,
    out float3 emission,
    out float phaseG)
{
    outWarpedDist = 1.5f;
    outHasWarped = false;
    sigmaS = 0.0f;
    sigmaT = 0.0f;
    emission = 0.0f;
    phaseG = 0.45f;

    if (params.BrickEnabled == 0u ||
        params.BrickDensitySrv == INVALID_VOL_SRV ||
        params.BrickColorSrv == INVALID_VOL_SRV)
    {
        return;
    }

    float4 dProbe;
    float4 cProbe;
    uint probeCascade;
    if (!SampleMultiresBrickAtlas(worldPos, params, dProbe, cProbe, probeCascade))
    {
        return;
    }

    SampleBrickmapMediumFromProbe(
        worldPos, dProbe, cProbe, viewDir, params, coneWidth,
        hasPrevWarped, prevWarpedDist, outWarpedDist, outHasWarped,
        sigmaS, sigmaT, emission, phaseG);
}

void SampleBrickmapMedium(
    float3 worldPos,
    float3 viewDir,
    VolumetricFrameParams params,
    float coneWidth,
    out float3 sigmaS,
    out float3 sigmaT,
    out float3 emission,
    out float phaseG)
{
    float unusedWarped;
    bool unusedHasWarped;
    SampleBrickmapMediumPreInt(
        worldPos, viewDir, params, coneWidth,
        false, 1.5f, unusedWarped, unusedHasWarped,
        sigmaS, sigmaT, emission, phaseG);
}

// 4-tap Beer-Lambert sun shadow march through the multiresolution sparse brickmap (O(1) empty skip).
float SampleBrickShadow(float3 worldPos, float3 sunDir, VolumetricFrameParams params)
{
    if (params.BrickEnabled == 0u ||
        params.BrickDensitySrv == INVALID_VOL_SRV)
    {
        return 1.0f;
    }

    static const float stepDists[4] = { 0.5f, 1.0f, 2.0f, 4.0f };
    static const float stepLengths[4] = { 0.5f, 0.75f, 1.5f, 2.5f };

    float tau = 0.0f;
    [loop]
    for (int i = 0; i < 4; i++)
    {
        float3 p = worldPos + sunDir * stepDists[i];
        float4 dSample;
        float4 cSample;
        uint hitCascade;
        if (!SampleMultiresBrickAtlas(p, params, dSample, cSample, hitCascade))
        {
            continue;
        }
        if (cSample.a > 0.65f)
        {
            continue; // Clean wood flame emits light without casting charcoal soot shadows.
        }
        float d = max(dSample.r, 0.0f) * smoothstep(1.0f, 0.15f, dSample.a);
        tau += d * stepLengths[i];
    }

    return exp(-tau);
}

// ============================================================================
// Nubis Spherical-Shell Clouds + Cirrus
// ============================================================================

float RemapCloud(float v, float lo, float hi, float nLo, float nHi)
{
    return nLo + ((v - lo) / max(hi - lo, 1e-5f)) * (nHi - nLo);
}

float SampleCloudDensity(float3 worldPos, CloudParams clouds, uint wrapSamplerIdx, bool sampleDetail)
{
    if (clouds.Enabled == 0u ||
        clouds.ShapeNoiseSrv == INVALID_VOL_SRV ||
        clouds.DetailNoiseSrv == INVALID_VOL_SRV ||
        clouds.WeatherMapSrv == INVALID_VOL_SRV)
    {
        return 0.0f;
    }

    float3 planetCenter = float3(0.0f, -(clouds.PlanetRadiusM + clouds.ObserverAltM), 0.0f);
    float altM = length(worldPos - planetCenter) - clouds.PlanetRadiusM;
    float h = (altM - clouds.BaseAltM) / max(clouds.SlabHeightM, 1.0f);
    if (h <= 0.0f || h >= 1.0f)
    {
        return 0.0f;
    }

    Texture2D<float4> weatherTex = ResourceDescriptorHeap[clouds.WeatherMapSrv];
    Texture3D<float4> shapeTex = ResourceDescriptorHeap[clouds.ShapeNoiseSrv];
    Texture3D<float4> detailTex = ResourceDescriptorHeap[clouds.DetailNoiseSrv];
    SamplerState wrapSamp = SamplerDescriptorHeap[wrapSamplerIdx];

    float2 windOffset = clouds.WindXZ * clouds.ElapsedTime;
    float2 weatherUv = (worldPos.xz - windOffset) * 0.000045f;
    float4 weather = weatherTex.SampleLevel(wrapSamp, weatherUv, 0.0f);

    float coverage = saturate(max(weather.r, weather.g) * clouds.Cover + clouds.LowCover * 0.35f - 0.15f);
    if (coverage <= 1e-4f)
    {
        return 0.0f;
    }

    float cloudType = lerp(clouds.CloudType, weather.b, 0.5f);
    float botGrad = smoothstep(0.0f, 0.14f, h);
    float topGrad = smoothstep(1.0f, lerp(0.38f, 0.90f, cloudType), h);
    float heightSignal = botGrad * topGrad;
    if (heightSignal <= 1e-4f)
    {
        return 0.0f;
    }

    float3 shapeUv = (worldPos - float3(windOffset.x, 0.0f, windOffset.y)) * 0.00028f;
    float4 shapeSample = shapeTex.SampleLevel(wrapSamp, shapeUv, 0.0f);
    float lowFreqFbm = shapeSample.g * 0.625f + shapeSample.b * 0.25f + shapeSample.a * 0.125f;
    float baseShape = saturate(RemapCloud(shapeSample.r, -(1.0f - lowFreqFbm), 1.0f, 0.0f, 1.0f));
    float density = saturate(RemapCloud(baseShape * heightSignal, 1.0f - coverage, 1.0f, 0.0f, 1.0f));
    if (density <= 1e-4f)
    {
        return 0.0f;
    }

    if (sampleDetail)
    {
        float3 detailUv = (worldPos - float3(windOffset.x * 1.4f, clouds.ElapsedTime * 2.5f, windOffset.y * 1.4f)) * 0.0018f;
        float4 detailSample = detailTex.SampleLevel(wrapSamp, detailUv, 0.0f);
        float highFreqFbm = detailSample.r * 0.625f + detailSample.g * 0.25f + detailSample.b * 0.125f;
        float erosion = lerp(highFreqFbm, 1.0f - highFreqFbm, saturate(h * 4.0f));
        density = saturate(RemapCloud(density, erosion * 0.22f, 1.0f, 0.0f, 1.0f));
    }

    return density * clouds.DensityScale;
}

float SampleCirrusDensity(float3 worldPos, CloudParams clouds, uint wrapSamplerIdx)
{
    if (clouds.Enabled == 0u || clouds.HighCover <= 1e-4f || clouds.WeatherMapSrv == INVALID_VOL_SRV)
    {
        return 0.0f;
    }

    Texture2D<float4> weatherTex = ResourceDescriptorHeap[clouds.WeatherMapSrv];
    SamplerState wrapSamp = SamplerDescriptorHeap[wrapSamplerIdx];
    float2 uv = (worldPos.xz - clouds.WindXZ * clouds.ElapsedTime * 1.6f) * 0.00003f;
    float w = weatherTex.SampleLevel(wrapSamp, uv, 0.0f).a;
    return max(0.0f, smoothstep(1.0f - clouds.HighCover, 1.0f, w)) * clouds.DensityScale * 0.12f;
}

// ============================================================================
// Single Unified Medium Evaluator
// ============================================================================

MediumSample EvaluateUnifiedMedium(
    float3 worldPos,
    float3 viewDir,
    bool includeBrickmap,
    bool includeClouds,
    bool includeHeightFog,
    bool includeAtmosphere,
    VolumetricFrameParams params,
    float sunVisibility,
    float coneWidth)
{
    MediumSample result;
    result.SigmaS = 0.0f;
    result.SigmaT = 0.0f;
    result.InScatter = 0.0f;
    result.Emission = 0.0f;

    float3 sunDir = normalize(params.SunDir);
    float cosTheta = dot(viewDir, sunDir);

    if (includeBrickmap)
    {
        float3 bS, bT, bE;
        float bG;
        SampleBrickmapMedium(worldPos, viewDir, params, coneWidth, bS, bT, bE, bG);
        if (any(bT > 0.0f) || any(bE > 0.0f))
        {
            result.SigmaS += bS;
            result.SigmaT += bT;
            result.Emission += bE;
            if (any(bS > 0.0f))
            {
                float brickSunT = SampleBrickShadow(worldPos, sunDir, params) * sunVisibility;
                float phase = HenyeyGreensteinPhase(cosTheta, bG);
                float3 sunL = params.SunColor * params.SunIntensity * brickSunT;
                float3 ambient = float3(0.18f, 0.21f, 0.26f);
                result.InScatter += bS * (sunL * phase + ambient);
            }
        }
    }

    if (includeHeightFog)
    {
        float3 fS, fT, fL, fE;
        EvalHeightFogMedium(
            worldPos,
            viewDir,
            params.HeightFog,
            params.ClampSamplerIdx,
            sunDir,
            params.SunColor,
            params.SunIntensity,
            sunVisibility,
            fS, fT, fL, fE);
        result.SigmaS += fS;
        result.SigmaT += fT;
        result.InScatter += fL;
        result.Emission += fE;
    }

    if (includeClouds)
    {
        float cD = SampleCloudDensity(worldPos, params.Clouds, params.WrapSamplerIdx, true);
        if (cD > 1e-5f)
        {
            // Cheap 2-tap Beer-Powder sun lighting inside cloud layer (skip detail 3D noise on shadow taps).
            float d0 = SampleCloudDensity(worldPos + sunDir * 180.0f, params.Clouds, params.WrapSamplerIdx, false);
            float d1 = SampleCloudDensity(worldPos + sunDir * 520.0f, params.Clouds, params.WrapSamplerIdx, false);
            float optDepth = d0 * 180.0f + d1 * 340.0f;
            float beer = exp(-optDepth * (1.0f + params.Clouds.PrecipAbs * 2.0f));
            float powder = 1.0f - exp(-optDepth * 2.0f);
            float energy = lerp(beer, beer * powder * 2.0f, 0.5f);

            float phase = DualLobeCloudPhase(cosTheta);
            float3 planetCenter = float3(0.0f, -(params.Atmosphere.PlanetRadiusM + params.Atmosphere.ObserverAltM), 0.0f);
            float r = clamp(length(worldPos - planetCenter), params.Atmosphere.PlanetRadiusM, params.Atmosphere.AtmosphereRadiusM);
            float3 tSun = SampleTransmittanceLut(
                params.Atmosphere.TransmittanceSrv,
                params.Atmosphere.ClampSamplerIdx,
                r, sunDir.y,
                params.Atmosphere.PlanetRadiusM,
                params.Atmosphere.AtmosphereRadiusM);
            float3 skyAmbient = SampleSkyViewLut(
                params.Atmosphere.SkyViewSrv,
                params.Atmosphere.ClampSamplerIdx,
                float3(viewDir.x, max(viewDir.y, 0.25f), viewDir.z),
                params.Atmosphere.HorizonElevRad) * max(params.SunIntensity * 0.12f, 0.015f);

            float3 sigma = float3(cD, cD, cD);
            result.SigmaS += sigma;
            result.SigmaT += sigma;
            result.InScatter += sigma * (params.SunColor * params.SunIntensity * tSun * energy * phase + skyAmbient);
        }
    }

    if (includeAtmosphere)
    {
        float3 planetCenter = float3(0.0f, -(params.Atmosphere.PlanetRadiusM + params.Atmosphere.ObserverAltM), 0.0f);
        float altM = max(length(worldPos - planetCenter) - params.Atmosphere.PlanetRadiusM, 0.0f);
        float rayleighD, mieD, ozoneD;
        EvaluateAtmosphereDensity(altM, params.Atmosphere, rayleighD, mieD, ozoneD);

        float3 sigmaSR = params.Atmosphere.RayleighScattering * rayleighD;
        float3 sigmaSM = params.Atmosphere.MieScattering * mieD;
        float3 sigmaT = sigmaSR + (params.Atmosphere.MieScattering + params.Atmosphere.MieAbsorption) * mieD
            + params.Atmosphere.OzoneAbsorption * ozoneD;

        float r = params.Atmosphere.PlanetRadiusM + altM;
        float3 tSun = SampleTransmittanceLut(
            params.Atmosphere.TransmittanceSrv,
            params.Atmosphere.ClampSamplerIdx,
            r, sunDir.y,
            params.Atmosphere.PlanetRadiusM,
            params.Atmosphere.AtmosphereRadiusM);
        float3 multiScat = SampleMultiScatteringLut(
            params.Atmosphere.MultiScatteringSrv,
            params.Atmosphere.ClampSamplerIdx,
            r, sunDir.y,
            params.Atmosphere.PlanetRadiusM,
            params.Atmosphere.AtmosphereRadiusM);

        float phaseR = RayleighPhase(cosTheta);
        float phaseM = CornetteShanksMiePhase(cosTheta, params.Atmosphere.MieG);
        float3 sunL = params.Atmosphere.SunIlluminance * params.SunIntensity;

        result.SigmaS += sigmaSR + sigmaSM;
        result.SigmaT += sigmaT;
        result.InScatter += (sigmaSR * phaseR + sigmaSM * phaseM) * tSun * sunL
            + (sigmaSR + sigmaSM) * multiScat * sunL;
    }

    return result;
}

// Frostbite / Hillaire energy-conserving analytical step integral.
void IntegrateStep(MediumSample m, float ds, inout float3 L, inout float3 T)
{
    float3 S = m.InScatter + m.Emission;
    float3 sigmaT = max(m.SigmaT, 0.0f);
    float3 stepT = exp(-sigmaT * ds);
    float3 safeSigmaT = max(sigmaT, 1e-6f);
    float3 intS = (S * (1.0f - stepT)) / safeSigmaT;

    // Linear fallback for near-zero extinction to avoid precision cancellation.
    bool3 smallExt = sigmaT < 1e-6f;
    intS = select(smallExt, S * ds, intS);

    L += T * intS;
    T *= stepT;
}

// Piecewise-linear trapezoidal volumetric segment integration (Hillaire 2015/2016; Rottger et al. 2000).
void IntegrateSegmentLinear(MediumSample mFront, MediumSample mBack, float ds, inout float3 L, inout float3 T)
{
    float3 sigmaAvg = 0.5f * (max(mFront.SigmaT, 0.0f) + max(mBack.SigmaT, 0.0f));
    float3 sAvg = 0.5f * ((mFront.InScatter + mFront.Emission) + (mBack.InScatter + mBack.Emission));
    float3 stepT = exp(-sigmaAvg * ds);
    float3 safeSigma = max(sigmaAvg, 1e-5f);
    float3 intS = select(sigmaAvg < 1e-5f, sAvg * ds, sAvg * (1.0f - stepT) / safeSigma);

    L += T * intS;
    T *= stepT;
}

// ============================================================================
// Sparse Bricked 3D Eulerian Fluid Raymarch (Cut 4b — RtD Parity)
// ============================================================================

float3 UnpackFluidTintRgb8(uint packed)
{
    return float3(
        float(packed & 0xFFu),
        float((packed >> 8u) & 0xFFu),
        float((packed >> 16u) & 0xFFu)) * (1.0f / 255.0f);
}

bool SampleSparseFluid(
    FluidParams fp,
    StructuredBuffer<FluidBrickMeta> brickMetas,
    Texture3D<float4> scalarAtlas,
    SamplerState fluidSamp,
    VolumetricFrameParams params,
    float3 worldP,
    uint mask,
    out float4 scalarSum,
    out float3 dustTintAvg)
{
    scalarSum = float4(0.0f, 0.0f, 0.0f, 0.0f);
    float3 tintAccum = float3(0.0f, 0.0f, 0.0f);
    float dustWeight = 0.0f;
    float3 worldOrigin = fp.WorldOriginAndTime.xyz;
    bool hitAnyBrick = false;

    uint m = mask & 0xFu;
    while (m != 0u)
    {
        uint lod = firstbitlow(m);
        m &= (m - 1u);

        float brickSize = 4.0f * exp2(float(lod));
        int3 brickCoord = int3(floor((worldP - worldOrigin) / brickSize));
        uint slot = LookupIndirSlot(
            fp, lod, brickCoord,
            params.FluidIndirSrv0, params.FluidIndirSrv1, params.FluidIndirSrv2, params.FluidIndirSrv3);
        if (slot == FLUID_EMPTY_SLOT)
        {
            continue;
        }
        hitAnyBrick = true;

        FluidBrickMeta meta = brickMetas[slot];
        float invDx = 1.0f / max(meta.WorldOriginAndVoxelSize.w, 1e-5f);
        float3 localP = clamp((worldP - meta.WorldOriginAndVoxelSize.xyz) * invDx, 0.0f, 16.0f);
        float3 uv = (float3(meta.AtlasOriginAndFlags.xyz) + 1.0f + localP) * fp.AtlasInvTexelDims.xyz;
        float4 sc = max(scalarAtlas.SampleLevel(fluidSamp, uv, 0.0f), 0.0f);
        scalarSum += sc;

        if (sc.g > 1e-4f)
        {
            float3 brickTint = UnpackFluidTintRgb8(meta.NeighborsAndTint.w);
            tintAccum += brickTint * sc.g;
            dustWeight += sc.g;
        }
    }

    dustTintAvg = (dustWeight > 1e-4f) ? (tintAccum / dustWeight) : float3(0.56f, 0.50f, 0.43f);
    return hitAnyBrick;
}

float2 SampleSparseSootDust(
    FluidParams fp,
    StructuredBuffer<FluidBrickMeta> brickMetas,
    Texture3D<float4> scalarAtlas,
    Texture3D<uint> macroMaskTex,
    SamplerState fluidSamp,
    VolumetricFrameParams params,
    float3 worldP)
{
    float3 worldOrigin = fp.WorldOriginAndTime.xyz;
    int3 macroDim = int3(fp.MacroDimAndFrame.xyz);
    int3 macroCoord = int3(floor((worldP - worldOrigin) / 32.0f));
    if (any(macroCoord < 0) || any(macroCoord >= macroDim))
    {
        return float2(0.0f, 0.0f);
    }
    uint mask = macroMaskTex.Load(int4(macroCoord, 0)) & 0xFu;
    if (mask == 0u)
    {
        return float2(0.0f, 0.0f);
    }

    float2 sootDust = float2(0.0f, 0.0f);
    while (mask != 0u)
    {
        uint lod = firstbitlow(mask);
        mask &= (mask - 1u);

        float brickSize = 4.0f * exp2(float(lod));
        int3 brickCoord = int3(floor((worldP - worldOrigin) / brickSize));
        uint slot = LookupIndirSlot(
            fp, lod, brickCoord,
            params.FluidIndirSrv0, params.FluidIndirSrv1, params.FluidIndirSrv2, params.FluidIndirSrv3);
        if (slot == FLUID_EMPTY_SLOT)
        {
            continue;
        }

        FluidBrickMeta meta = brickMetas[slot];
        float invDx = 1.0f / max(meta.WorldOriginAndVoxelSize.w, 1e-5f);
        float3 localP = clamp((worldP - meta.WorldOriginAndVoxelSize.xyz) * invDx, 0.0f, 16.0f);
        float3 uv = (float3(meta.AtlasOriginAndFlags.xyz) + 1.0f + localP) * fp.AtlasInvTexelDims.xyz;
        float2 sd = max(scalarAtlas.SampleLevel(fluidSamp, uv, 0.0f).rg, 0.0f);
        sootDust += sd;
    }
    return sootDust;
}

float3 FluidHash33(float3 p)
{
    p = frac(p * float3(0.1031f, 0.1030f, 0.0973f));
    p += dot(p, p.yxz + 33.33f);
    return frac((p.xxy + p.yxx) * p.zyx);
}

float FluidValNoise3(float3 p)
{
    float3 i = floor(p);
    float3 f = frac(p);
    float3 u = f * f * (3.0f - 2.0f * f);

    float n000 = FluidHash31(i + float3(0.0f, 0.0f, 0.0f));
    float n100 = FluidHash31(i + float3(1.0f, 0.0f, 0.0f));
    float n010 = FluidHash31(i + float3(0.0f, 1.0f, 0.0f));
    float n110 = FluidHash31(i + float3(1.0f, 1.0f, 0.0f));
    float n001 = FluidHash31(i + float3(0.0f, 0.0f, 1.0f));
    float n101 = FluidHash31(i + float3(1.0f, 0.0f, 1.0f));
    float n011 = FluidHash31(i + float3(0.0f, 1.0f, 1.0f));
    float n111 = FluidHash31(i + float3(1.0f, 1.0f, 1.0f));

    float nx00 = lerp(n000, n100, u.x);
    float nx10 = lerp(n010, n110, u.x);
    float nx01 = lerp(n001, n101, u.x);
    float nx11 = lerp(n011, n111, u.x);
    float nxy0 = lerp(nx00, nx10, u.y);
    float nxy1 = lerp(nx01, nx11, u.y);
    return lerp(nxy0, nxy1, u.z);
}

float3 FluidValNoise33(float3 p)
{
    float3 i = floor(p);
    float3 f = frac(p);
    float3 u = f * f * (3.0f - 2.0f * f);

    float3 n000 = FluidHash33(i + float3(0.0f, 0.0f, 0.0f));
    float3 n100 = FluidHash33(i + float3(1.0f, 0.0f, 0.0f));
    float3 n010 = FluidHash33(i + float3(0.0f, 1.0f, 0.0f));
    float3 n110 = FluidHash33(i + float3(1.0f, 1.0f, 0.0f));
    float3 n001 = FluidHash33(i + float3(0.0f, 0.0f, 1.0f));
    float3 n101 = FluidHash33(i + float3(1.0f, 0.0f, 1.0f));
    float3 n011 = FluidHash33(i + float3(0.0f, 1.0f, 1.0f));
    float3 n111 = FluidHash33(i + float3(1.0f, 1.0f, 1.0f));

    float3 nx00 = lerp(n000, n100, u.x);
    float3 nx10 = lerp(n010, n110, u.x);
    float3 nx01 = lerp(n001, n101, u.x);
    float3 nx11 = lerp(n011, n111, u.x);
    float3 nxy0 = lerp(nx00, nx10, u.y);
    float3 nxy1 = lerp(nx01, nx11, u.y);
    return (lerp(nxy0, nxy1, u.z) - 0.5f) * 3.4f;
}

float3 EvalFluidFlowNoiseDetail(float3 worldP, float totalDens, float temp, float pxFootprint, FluidParams fp)
{
    float w0 = 1.0f - smoothstep(0.55f, 1.45f, pxFootprint);
    if (w0 <= 0.01f)
    {
        return float3(1.0f, 1.0f, 0.0f);
    }
    float w1 = 1.0f - smoothstep(0.18f, 0.50f, pxFootprint);
    float w2 = 1.0f - smoothstep(0.08f, 0.22f, pxFootprint);

    float tSim = fp.WorldOriginAndTime.w;
    float3 flowDrift = (fp.AmbientWindAndDrag.xyz * 0.65f + float3(0.0f, 1.35f, 0.0f)) * tSim;

    float3 warp = FluidValNoise33((worldP - flowDrift * 0.85f) * 0.35f);
    float3 pFine = (worldP - flowDrift) * 1.15f + warp * 1.45f;

    float c0 = smoothstep(0.16f, 0.84f, FluidValNoise3(pFine * 0.478f));
    float c1 = (w1 > 0.01f)
        ? smoothstep(0.16f, 0.84f, FluidValNoise3(pFine * 1.174f + float3(11.7f, -5.3f, 19.1f)))
        : 0.5f;
    float c2 = (w2 > 0.01f)
        ? smoothstep(0.16f, 0.84f, FluidValNoise3(pFine * 2.565f + float3(-17.3f, 23.9f, -9.4f)))
        : 0.5f;

    float c1Lod = lerp(0.5f, c1, w1);
    float c2Lod = lerp(0.5f, c2, w2);

    float r0 = 1.0f - abs(c0 * 2.0f - 1.0f);
    float r1Lod = lerp(0.5f, 1.0f - abs(c1 * 2.0f - 1.0f), w1);
    float r2Lod = lerp(0.5f, 1.0f - abs(c2 * 2.0f - 1.0f), w2);

    float billow = c0 * 0.50f + c1Lod * 0.32f + c2Lod * 0.18f;
    float ridged = r0 * 0.42f + r1Lod * 0.36f + r2Lod * 0.22f;

    float wispField = billow * 0.66f + (r1Lod * 0.64f + r2Lod * 0.36f) * 0.34f;
    float skirtW = 1.0f - smoothstep(0.12f, 1.35f, totalDens);
    float shellW = 1.0f - smoothstep(0.95f, 3.65f, totalDens);

    float erosionCut = lerp(0.24f, 0.56f, skirtW);
    float skirtEroded = smoothstep(erosionCut, erosionCut + 0.34f, wispField) * 1.36f;
    float billowSculpt = lerp(
        0.62f + 0.62f * wispField,
        smoothstep(0.14f, 0.86f, wispField) * 1.32f + 0.14f,
        shellW);
    float smokeMul = lerp(1.0f, lerp(billowSculpt, skirtEroded, skirtW), w0);

    float tempMul = 1.0f;
    float sootVein = 0.0f;
    if (temp > 0.08f)
    {
        float fireField = ridged * 0.58f + billow * 0.42f;
        float rimW = 1.0f - smoothstep(0.20f, 1.85f, temp);
        float coreW = 1.0f - smoothstep(1.40f, 4.40f, temp);

        float fireCut = lerp(0.26f, 0.54f, rimW);
        float rimTongues = smoothstep(fireCut, fireCut + 0.30f, fireField) * 1.42f;

        float coreFissures = lerp(
            0.10f + 1.32f * smoothstep(0.24f, 0.80f, fireField),
            0.04f + 1.38f * smoothstep(0.26f, 0.78f, fireField),
            coreW);

        float fireDetail = lerp(coreFissures, rimTongues, rimW);
        tempMul = lerp(1.0f, fireDetail, w0);

        float firePresence = smoothstep(0.30f, 1.10f, temp);
        float creviceMask = 1.0f - smoothstep(0.18f, 0.48f, fireField);
        sootVein = firePresence * creviceMask * w0;
    }

    return float3(smokeMul, tempMul, sootVein);
}

float FluidHgPhase(float cosTheta, float g)
{
    float g2 = g * g;
    float denom = max(0.05f, 1.0f + g2 - 2.0f * g * cosTheta);
    return (1.0f - g2) / (12.5663706f * pow(denom, 1.5f));
}

float EvalFluidSunSelfShadow(
    FluidParams fp,
    StructuredBuffer<FluidBrickMeta> brickMetas,
    Texture3D<float4> scalarAtlas,
    Texture3D<uint> macroMaskTex,
    SamplerState fluidSamp,
    VolumetricFrameParams params,
    float3 worldP,
    float3 sunDir,
    float baseDx,
    float extScale,
    int shadowSteps)
{
    float tau = 0.0f;
    float stepBase = max(0.5f, baseDx * 2.2f);
    float dist = stepBase * 0.65f;
    for (int s = 0; s < shadowSteps; s++)
    {
        float span = stepBase * exp2(float(s));
        float3 shP = worldP + sunDir * (dist + 0.5f * span);
        if (all(shP >= fp.FluidAabbMin.xyz) && all(shP <= fp.FluidAabbMax.xyz))
        {
            float2 sd = SampleSparseSootDust(
                fp, brickMetas, scalarAtlas, macroMaskTex, fluidSamp, params, shP);
            tau += (sd.x * 1.45f + sd.y * 1.05f) * extScale * span;
            if (tau > 5.5f)
            {
                break;
            }
        }
        dist += span;
    }
    return tau;
}

void FlushFluidSpanFog(
    float3 ro,
    float3 rayDir,
    float dStart,
    float dEnd,
    float jitter,
    VolumetricFrameParams params,
    float3 sunDir,
    inout float3 L_fluid,
    inout float3 T_fluid)
{
    float ds = dEnd - dStart;
    if (ds <= 1e-4f || max(T_fluid.x, max(T_fluid.y, T_fluid.z)) < 0.02f)
    {
        return;
    }
    float dMid = dStart + jitter * ds;
    if (params.HeightFog.MaxDistance > 0.0f && dMid > params.HeightFog.MaxDistance)
    {
        return;
    }
    float3 fS, fT, fL, fE;
    EvalHeightFogMedium(
        ro + rayDir * dMid,
        rayDir,
        params.HeightFog,
        params.ClampSamplerIdx,
        sunDir,
        params.SunColor,
        params.SunIntensity,
        1.0f,
        fS, fT, fL, fE);
    MediumSample fm;
    fm.SigmaS = fS;
    fm.SigmaT = fT;
    fm.InScatter = fL;
    fm.Emission = fE;
    IntegrateStep(fm, ds, L_fluid, T_fluid);
}

void MarchSparseFluid(
    float3 ro,
    float3 rayDir,
    float tEnter,
    float tExit,
    float jitter,
    float pixelAngle,
    bool includeFog,
    VolumetricFrameParams params,
    inout float3 L_near,
    inout float3 T_near)
{
    if (tExit <= tEnter + 1e-4f || max(T_near.x, max(T_near.y, T_near.z)) < 0.02f)
    {
        return;
    }

    float3 sunDir = normalize(params.SunDir);
    float3 L_fluid = float3(0.0f, 0.0f, 0.0f);
    float3 T_fluid = float3(1.0f, 1.0f, 1.0f);

    if (params.FluidParamsSrv == INVALID_VOL_SRV ||
        params.FluidBrickMetaSrv == INVALID_VOL_SRV ||
        params.FluidScalarAtlasSrv == INVALID_VOL_SRV ||
        params.FluidMacroMaskSrv == INVALID_VOL_SRV ||
        params.FluidIndirSrv0 == INVALID_VOL_SRV ||
        params.FluidIndirSrv1 == INVALID_VOL_SRV ||
        params.FluidIndirSrv2 == INVALID_VOL_SRV ||
        params.FluidIndirSrv3 == INVALID_VOL_SRV)
    {
        if (includeFog)
        {
            FlushFluidSpanFog(ro, rayDir, tEnter, tExit, jitter, params, sunDir, L_fluid, T_fluid);
            L_near += T_near * L_fluid;
            T_near *= T_fluid;
        }
        return;
    }

    StructuredBuffer<FluidParams> fluidParamsBuf = ResourceDescriptorHeap[params.FluidParamsSrv];
    FluidParams fp = fluidParamsBuf[0];
    if (fp.Counts0.x == 0u || fp.FluidAabbMin.w < 0.5f)
    {
        if (includeFog)
        {
            FlushFluidSpanFog(ro, rayDir, tEnter, tExit, jitter, params, sunDir, L_fluid, T_fluid);
            L_near += T_near * L_fluid;
            T_near *= T_fluid;
        }
        return;
    }

    float dFogPrev = tEnter;
    float fogStride = max((tExit - tEnter) / 6.0f, 1.5f);
    float clampedEnter = max(tEnter, 0.35f);
    if (tExit > clampedEnter + 1e-4f)
    {
        StructuredBuffer<FluidBrickMeta> brickMetas = ResourceDescriptorHeap[params.FluidBrickMetaSrv];
        Texture3D<float4> scalarAtlas = ResourceDescriptorHeap[params.FluidScalarAtlasSrv];
        Texture3D<uint> macroMaskTex = ResourceDescriptorHeap[params.FluidMacroMaskSrv];
        uint sampIdx = (fp.LinearClampSampler != INVALID_VOL_SRV) ? fp.LinearClampSampler : params.ClampSamplerIdx;
        SamplerState fluidSamp = SamplerDescriptorHeap[sampIdx];

        float3 invRd = float3(
            abs(rayDir.x) > 1e-6f ? 1.0f / rayDir.x : 1e30f,
            abs(rayDir.y) > 1e-6f ? 1.0f / rayDir.y : 1e30f,
            abs(rayDir.z) > 1e-6f ? 1.0f / rayDir.z : 1e30f);

        float3 worldOrigin = fp.WorldOriginAndTime.xyz;
        int3 macroDim = int3(fp.MacroDimAndFrame.xyz);

        float cosTheta = dot(rayDir, sunDir);
        float phase = lerp(FluidHgPhase(cosTheta, 0.62f), FluidHgPhase(cosTheta, -0.22f), 0.25f);
        float3 sunRad = params.SunColor * params.SunIntensity;
        float3 ambRad = float3(0.18f, 0.21f, 0.26f);
        float extScale = 1.0f;
        float tierStepScale = clamp(fp.DemFallbackAndJacobi.z, 0.5f, 2.0f);
        int shadowSteps = clamp(int(fp.DemFallbackAndJacobi.w + 0.5f), 2, 4);

        float3 pStart = ro + rayDir * (clampedEnter + 1e-4f);
        int3 cell = clamp(int3(floor((pStart - worldOrigin) / 32.0f)), int3(0, 0, 0), macroDim - int3(1, 1, 1));
        int3 stepDir = int3(rayDir.x >= 0.0f ? 1 : -1, rayDir.y >= 0.0f ? 1 : -1, rayDir.z >= 0.0f ? 1 : -1);
        float3 tDelta = float3(
            abs(rayDir.x) > 1e-6f ? abs(32.0f * invRd.x) : 1e30f,
            abs(rayDir.y) > 1e-6f ? abs(32.0f * invRd.y) : 1e30f,
            abs(rayDir.z) > 1e-6f ? abs(32.0f * invRd.z) : 1e30f);

        float3 nextWall = worldOrigin + float3(
            float(cell.x + (stepDir.x > 0 ? 1 : 0)),
            float(cell.y + (stepDir.y > 0 ? 1 : 0)),
            float(cell.z + (stepDir.z > 0 ? 1 : 0))) * 32.0f;

        float3 tMax = float3(
            abs(rayDir.x) > 1e-6f ? (nextWall.x - ro.x) * invRd.x : 1e30f,
            abs(rayDir.y) > 1e-6f ? (nextWall.y - ro.y) * invRd.y : 1e30f,
            abs(rayDir.z) > 1e-6f ? (nextWall.z - ro.z) * invRd.z : 1e30f);

        float tCellEnter = clampedEnter;
        int totalSamples = 0;
        int emptySteps = 0;
        bool wasInFluid = false;
        static const int MAX_TOTAL_SAMPLES = 256;
        static const int MAX_EMPTY_STEPS = 512;

        [loop]
        for (int ddaIter = 0;
             ddaIter < 216 && tCellEnter < tExit && max(T_fluid.x, max(T_fluid.y, T_fluid.z)) >= 0.025f &&
             totalSamples < MAX_TOTAL_SAMPLES && emptySteps < MAX_EMPTY_STEPS;
             ddaIter++)
        {
            float tNextBoundary = min(tMax.x, min(tMax.y, tMax.z));
            float tCellExit = min(tExit, tNextBoundary);

            uint mask = macroMaskTex.Load(int4(cell, 0)) & 0xFu;
            if (mask != 0u && tCellExit > tCellEnter + 1e-4f)
            {
                uint finestLod = firstbitlow(mask);
                float finestDx = 0.25f * exp2(float(finestLod));
                float finestBrickSize = finestDx * 16.0f;
                float baseStep = max(finestDx * tierStepScale, tCellEnter * pixelAngle * 1.15f);
                baseStep = clamp(baseStep, 0.16f, 4.5f);
                float emptyStep = max(baseStep * 4.0f, finestBrickSize * 0.5f);

                float t = tCellEnter;
                [loop]
                while (t < tCellExit && max(T_fluid.x, max(T_fluid.y, T_fluid.z)) >= 0.025f &&
                       totalSamples < MAX_TOTAL_SAMPLES && emptySteps < MAX_EMPTY_STEPS)
                {
                    float dsStep = min(baseStep, tCellExit - t);
                    if (dsStep <= 1e-4f)
                    {
                        break;
                    }

                    float tEval = t + jitter * dsStep;
                    float3 worldP = ro + rayDir * tEval;

                    float4 sc;
                    float3 dustTint;
                    bool hitAnyBrick = SampleSparseFluid(
                        fp, brickMetas, scalarAtlas, fluidSamp, params, worldP, mask, sc, dustTint);
                    if (!hitAnyBrick)
                    {
                        wasInFluid = false;
                        float skipStep = min(emptyStep, tCellExit - t);
                        float tJump = min(t + max(skipStep, dsStep), tCellExit);
                        if (includeFog && (tJump - dFogPrev) >= fogStride)
                        {
                            FlushFluidSpanFog(ro, rayDir, dFogPrev, tJump, jitter, params, sunDir, L_fluid, T_fluid);
                            dFogPrev = tJump;
                        }
                        t = tJump;
                        emptySteps++;
                        continue;
                    }

                    float nearFade = smoothstep(0.40f, 1.85f, tEval);
                    float soot = sc.r * nearFade;
                    float dust = sc.g * nearFade;
                    float temp = sc.b * nearFade;

                    float totalDens = soot + dust;
                    if (totalDens > 1e-4f || temp > 0.08f)
                    {
                        float3 flowDetail = EvalFluidFlowNoiseDetail(worldP, totalDens, temp, tEval * pixelAngle, fp);
                        float sootMul = lerp(flowDetail.x, max(flowDetail.x, 1.32f), flowDetail.z);
                        soot *= sootMul;
                        dust *= flowDetail.x;
                        temp *= flowDetail.y;
                    }

                    float sigmaSoot = soot * 1.45f * extScale;
                    float sigmaDust = dust * 1.05f * extScale;
                    float sigmaT = sigmaSoot + sigmaDust;

                    if (sigmaT > 1e-4f || temp > 0.10f)
                    {
                        if (includeFog && (!wasInFluid ? (t > dFogPrev + 1e-3f) : ((t - dFogPrev) >= fogStride)))
                        {
                            FlushFluidSpanFog(ro, rayDir, dFogPrev, t, jitter, params, sunDir, L_fluid, T_fluid);
                            dFogPrev = t;
                        }
                        wasInFluid = true;

                        float3 sootAlbedo = float3(0.085f, 0.085f, 0.095f);
                        float3 dustAlbedo = clamp(dustTint, 0.14f, 0.90f) * 0.78f;
                        float3 sigmaS = sigmaSoot * sootAlbedo + sigmaDust * dustAlbedo;

                        float tauSun = EvalFluidSunSelfShadow(
                            fp, brickMetas, scalarAtlas, macroMaskTex, fluidSamp, params,
                            worldP, sunDir, finestDx, extScale, shadowSteps);
                        float directSunT = exp(-tauSun);
                        float multiSunT = 0.42f * exp(-tauSun * 0.28f);
                        float ambOcc = 0.42f + 0.58f * exp(-tauSun * 0.65f);

                        float3 fireEmit = float3(0.0f, 0.0f, 0.0f);
                        if (temp > 0.12f)
                        {
                            float fireGate = smoothstep(0.12f, 0.48f, temp);
                            float tComp = (temp * 3.2f) / (temp + 2.2f);
                            float emitIntensity = fireGate * (1.25f + 0.65f * tComp);
                            fireEmit = BlackbodyRamp(tComp) * emitIntensity;
                        }

                        float3 inScatter = sigmaS * (sunRad * (directSunT * phase + multiSunT * 0.25f) + ambRad * ambOcc) + fireEmit;

                        float stepT = exp(-sigmaT * dsStep);
                        float3 stepL = (sigmaT > 1e-5f)
                            ? (inScatter * (1.0f - stepT) / sigmaT)
                            : (inScatter * dsStep);

                        if (all(isfinite(stepL)) && isfinite(stepT))
                        {
                            L_fluid += T_fluid * max(stepL, 0.0f);
                            T_fluid *= saturate(stepT);
                        }
                        totalSamples++;
                    }
                    else
                    {
                        wasInFluid = false;
                        if (includeFog && ((t + dsStep) - dFogPrev) >= fogStride)
                        {
                            FlushFluidSpanFog(ro, rayDir, dFogPrev, t + dsStep, jitter, params, sunDir, L_fluid, T_fluid);
                            dFogPrev = t + dsStep;
                        }
                        emptySteps++;
                    }

                    t += dsStep;
                }
            }
            else if (includeFog && (tCellExit - dFogPrev) >= fogStride)
            {
                wasInFluid = false;
                FlushFluidSpanFog(ro, rayDir, dFogPrev, tCellExit, jitter, params, sunDir, L_fluid, T_fluid);
                dFogPrev = tCellExit;
            }

            tCellEnter = max(tCellEnter, tCellExit);
            if (tMax.x <= tMax.y && tMax.x <= tMax.z)
            {
                cell.x += stepDir.x;
                tMax.x += tDelta.x;
            }
            else if (tMax.y <= tMax.z)
            {
                cell.y += stepDir.y;
                tMax.y += tDelta.y;
            }
            else
            {
                cell.z += stepDir.z;
                tMax.z += tDelta.z;
            }

            if (any(cell < 0) || any(cell >= macroDim))
            {
                break;
            }
        }
    }

    if (includeFog && tExit > dFogPrev + 1e-3f && max(T_fluid.x, max(T_fluid.y, T_fluid.z)) >= 0.02f)
    {
        FlushFluidSpanFog(ro, rayDir, dFogPrev, tExit, jitter, params, sunDir, L_fluid, T_fluid);
    }

    if (any(isnan(L_fluid)) || any(isinf(L_fluid)))
    {
        L_fluid = float3(0.0f, 0.0f, 0.0f);
    }
    if (any(isnan(T_fluid)) || any(isinf(T_fluid)))
    {
        T_fluid = float3(1.0f, 1.0f, 1.0f);
    }
    L_fluid = clamp(L_fluid, 0.0f, 24.0f);
    T_fluid = saturate(T_fluid);

    L_near += T_near * L_fluid;
    T_near *= T_fluid;
}

#endif // FENSALIR_VOLUMETRIC_COMMON_HLSL
