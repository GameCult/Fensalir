// SM 6.6 Bindless Hillaire 2020 Atmosphere LUT Baker
// Entry points: BakeTransmittance, BakeMultiScattering, BakeSkyView
// Root constants (b0, space0, 4 DWORDs): { ParamsSrv, OutUav, Width, Height }.

#include "VolumetricCommon.hlsl"

struct BakeRootConstants
{
    uint ParamsSrv;
    uint OutUav;
    uint Width;
    uint Height;
};

ConstantBuffer<BakeRootConstants> gRoot : register(b0);

[numthreads(8, 8, 1)]
void BakeTransmittance(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= gRoot.Width || dtid.y >= gRoot.Height)
    {
        return;
    }

    StructuredBuffer<AtmosphereParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    AtmosphereParams p = paramsBuf[0];

    float2 uv = (float2(dtid.xy) + 0.5f) / float2(gRoot.Width, gRoot.Height);
    float r, mu;
    RMuFromTransmittanceUv(uv, p.PlanetRadiusM, p.AtmosphereRadiusM, r, mu);

    float3 origin = float3(0.0f, r, 0.0f);
    float3 dir = float3(sqrt(max(1.0f - mu * mu, 0.0f)), mu, 0.0f);

    float tAtmo = RaySphereIntersectNearest(origin, dir, p.AtmosphereRadiusM);
    float tPlanet = RaySphereIntersectNearest(origin, dir, p.PlanetRadiusM);
    float maxDist = tAtmo;
    if (tAtmo < 0.0f)
    {
        maxDist = 0.0f;
    }
    else if (RayHitsPlanet(origin, dir, p.PlanetRadiusM) && tPlanet > 0.0f)
    {
        maxDist = min(maxDist, tPlanet);
    }

    const int kSteps = 40;
    float dt = maxDist / (float)kSteps;
    float3 opticalDepth = 0.0f;
    [loop]
    for (int i = 0; i < kSteps; i++)
    {
        float t = ((float)i + 0.5f) * dt;
        float3 pos = origin + dir * t;
        float alt = length(pos) - p.PlanetRadiusM;
        opticalDepth += EvaluateAtmosphereExtinction(alt, p) * dt;
    }

    float3 transmittance = exp(-opticalDepth);
    transmittance = select(isfinite(transmittance), clamp(transmittance, 0.0f, 1.0f), float3(0.0f, 0.0f, 0.0f));
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutUav];
    outTex[dtid.xy] = float4(transmittance, 1.0f);
}

[numthreads(8, 8, 1)]
void BakeMultiScattering(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= gRoot.Width || dtid.y >= gRoot.Height)
    {
        return;
    }

    StructuredBuffer<AtmosphereParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    AtmosphereParams p = paramsBuf[0];

    float2 uv = (float2(dtid.xy) + 0.5f) / float2(gRoot.Width, gRoot.Height);
    float sunCosZenith = clamp(uv.x * 2.0f - 1.0f, -1.0f, 1.0f);
    float r = lerp(p.PlanetRadiusM + 10.0f, p.AtmosphereRadiusM - 10.0f, uv.y);

    float3 origin = float3(0.0f, r, 0.0f);
    float3 sunDir = float3(sqrt(max(1.0f - sunCosZenith * sunCosZenith, 0.0f)), sunCosZenith, 0.0f);

    const int kDirs = 64;
    const int kSteps = 20;
    const float kIsotropicPhase = 1.0f / (4.0f * ATMO_PI);
    const float kGoldenAngle = 2.39996322973f;

    float3 lumTotal = 0.0f;
    float3 fmsTotal = 0.0f;

    [loop]
    for (int dIdx = 0; dIdx < kDirs; dIdx++)
    {
        // Uniform Fibonacci sphere sampling.
        float z = 1.0f - 2.0f * (((float)dIdx + 0.5f) / (float)kDirs);
        float radiusXY = sqrt(max(1.0f - z * z, 0.0f));
        float phi = (float)dIdx * kGoldenAngle;
        float3 dir = float3(radiusXY * cos(phi), z, radiusXY * sin(phi));

        float tAtmo = RaySphereIntersectNearest(origin, dir, p.AtmosphereRadiusM);
        float2 planetHits = RaySphereIntersectDistances(origin, dir, p.PlanetRadiusM);
        bool hitGround = planetHits.x >= 0.0f;
        float maxDist = hitGround ? planetHits.x : max(tAtmo, 0.0f);
        if (maxDist <= 0.0f)
        {
            continue;
        }

        float dt = maxDist / (float)kSteps;
        float3 throughput = 1.0f;
        float3 lumDir = 0.0f;
        float3 fmsDir = 0.0f;

        [loop]
        for (int i = 0; i < kSteps; i++)
        {
            float t = ((float)i + 0.5f) * dt;
            float3 pos = origin + dir * t;
            float posR = length(pos);
            float alt = max(posR - p.PlanetRadiusM, 0.0f);

            float rayleighD, mieD, ozoneD;
            EvaluateAtmosphereDensity(alt, p, rayleighD, mieD, ozoneD);

            float3 sigmaS = p.RayleighScattering * rayleighD + p.MieScattering * mieD;
            float3 sigmaT = sigmaS + p.MieAbsorption * mieD + p.OzoneAbsorption * ozoneD;
            float3 stepT = exp(-sigmaT * dt);

            float3 up = pos / max(posR, 1.0f);
            float sunMu = dot(up, sunDir);
            float3 sunT = SampleTransmittanceLut(
                p.TransmittanceSrv, p.ClampSamplerIdx, posR, sunMu, p.PlanetRadiusM, p.AtmosphereRadiusM);
            float planetShadow = RayHitsPlanet(pos, sunDir, p.PlanetRadiusM) ? 0.0f : 1.0f;

            // Analytical integral of constant scattering/transmittance over step dt.
            float3 sInt = (sigmaS - sigmaS * stepT) / max(sigmaT, 1e-6f);
            float3 safeSInt = any(sigmaT <= 1e-6f) ? sigmaS * dt : sInt;

            lumDir += throughput * safeSInt * (kIsotropicPhase * sunT * planetShadow);
            fmsDir += throughput * safeSInt * kIsotropicPhase;
            throughput *= stepT;
        }

        if (hitGround)
        {
            float3 groundPos = origin + dir * planetHits.x;
            float3 groundN = normalize(groundPos);
            float ndl = max(dot(groundN, sunDir), 0.0f);
            if (ndl > 0.0f)
            {
                float3 sunT = SampleTransmittanceLut(
                    p.TransmittanceSrv, p.ClampSamplerIdx, p.PlanetRadiusM, ndl, p.PlanetRadiusM, p.AtmosphereRadiusM);
                lumDir += throughput * (p.GroundAlbedo / ATMO_PI) * sunT * ndl;
            }
        }

        lumTotal += lumDir;
        fmsTotal += fmsDir;
    }

    // lumTotal already includes kIsotropicPhase = 1/(4*PI) at ray-march hits and GroundAlbedo/PI at ground hits.
    // Dividing by kDirs yields the hemisphere/sphere average (== lumTotal * sphereWeight * kIsotropicPhase)
    // per Hillaire 2020 §5.2 without double-multiplying by 4*PI.
    float sphereWeight = (4.0f * ATMO_PI) / (float)kDirs;
    float3 l2nd = lumTotal / (float)kDirs;
    float3 fms = clamp(fmsTotal * sphereWeight, 0.0f, 0.99f);
    float3 lFms = l2nd / max(1.0f - fms, 1e-3f);

    // Guard against FP16 non-finite values.
    lFms = (any(isnan(lFms)) || any(isinf(lFms))) ? float3(0.0f, 0.0f, 0.0f) : clamp(lFms, 0.0f, 65504.0f);
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutUav];
    outTex[dtid.xy] = float4(lFms, 1.0f);
}

[numthreads(8, 8, 1)]
void BakeSkyView(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= gRoot.Width || dtid.y >= gRoot.Height)
    {
        return;
    }

    StructuredBuffer<AtmosphereParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    AtmosphereParams p = paramsBuf[0];

    float2 uv = (float2(dtid.xy) + 0.5f) / float2(gRoot.Width, gRoot.Height);
    float3 dir = DirFromSkyViewUv(uv, p.HorizonElevRad);
    float3 sunDir = normalize(p.SunDir);

    float observerR = p.PlanetRadiusM + max(p.ObserverAltM, 1.0f);
    float3 origin = float3(0.0f, observerR, 0.0f);

    float2 atmoHits = RaySphereIntersectDistances(origin, dir, p.AtmosphereRadiusM);
    if (atmoHits.y <= 0.0f)
    {
        RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutUav];
        outTex[dtid.xy] = float4(0.0f, 0.0f, 0.0f, 1.0f);
        return;
    }

    float2 planetHits = RaySphereIntersectDistances(origin, dir, p.PlanetRadiusM);
    bool hitGround = planetHits.x >= 0.0f;
    float tStart = max(atmoHits.x, 0.0f);
    float tEnd = max(hitGround ? planetHits.x : atmoHits.y, tStart);

    float cosTheta = dot(dir, sunDir);
    float phaseR = RayleighPhase(cosTheta);
    float phaseM = CornetteShanksMiePhase(cosTheta, p.MieG);

    const int kSteps = 32;
    float3 throughput = 1.0f;
    float3 luminance = 0.0f;

    [loop]
    for (int i = 0; i < kSteps; i++)
    {
        // Quadratic distribution packs more samples near entry/observer for crisp horizon scattering.
        float t0 = (float)i / (float)kSteps;
        float t1 = (float)(i + 1) / (float)kSteps;
        float s0 = lerp(tStart, tEnd, t0 * t0);
        float s1 = lerp(tStart, tEnd, t1 * t1);
        float dt = s1 - s0;
        float sMid = 0.5f * (s0 + s1);

        float3 pos = origin + dir * sMid;
        float posR = length(pos);
        float alt = max(posR - p.PlanetRadiusM, 0.0f);

        float rayleighD, mieD, ozoneD;
        EvaluateAtmosphereDensity(alt, p, rayleighD, mieD, ozoneD);

        float3 sigmaSR = p.RayleighScattering * rayleighD;
        float3 sigmaSM = p.MieScattering * mieD;
        float3 sigmaS = sigmaSR + sigmaSM;
        float3 sigmaT = sigmaS + p.MieAbsorption * mieD + p.OzoneAbsorption * ozoneD;
        float3 stepT = exp(-sigmaT * dt);

        float3 up = pos / max(posR, 1.0f);
        float sunMu = dot(up, sunDir);
        float3 sunT = SampleTransmittanceLut(
            p.TransmittanceSrv, p.ClampSamplerIdx, posR, sunMu, p.PlanetRadiusM, p.AtmosphereRadiusM);
        float planetShadow = RayHitsPlanet(pos, sunDir, p.PlanetRadiusM) ? 0.0f : 1.0f;
        float3 multiScat = SampleMultiScatteringLut(
            p.MultiScatteringSrv, p.ClampSamplerIdx, posR, sunMu, p.PlanetRadiusM, p.AtmosphereRadiusM);

        float3 singleScat = (sigmaSR * phaseR + sigmaSM * phaseM) * sunT * planetShadow;
        float3 inScatter = singleScat + multiScat * sigmaS;

        float3 safeT = max(sigmaT, 1e-6f);
        float3 sInt = (inScatter - inScatter * stepT) / safeT;
        float3 contrib = any(sigmaT <= 1e-6f) ? inScatter * dt : sInt;

        luminance += throughput * contrib;
        throughput *= stepT;
    }

    if (hitGround)
    {
        float3 groundPos = origin + dir * planetHits.x;
        float3 groundN = normalize(groundPos);
        float ndl = max(dot(groundN, sunDir), 0.0f);
        float3 sunT = SampleTransmittanceLut(
            p.TransmittanceSrv, p.ClampSamplerIdx, p.PlanetRadiusM, ndl, p.PlanetRadiusM, p.AtmosphereRadiusM);
        float3 ambientGround = p.GroundAlbedo * float3(0.06f, 0.07f, 0.09f);
        luminance += throughput * ((p.GroundAlbedo / ATMO_PI) * sunT * ndl + ambientGround);
    }

    luminance = luminance * p.SunIlluminance;
    luminance = (any(isnan(luminance)) || any(isinf(luminance))) ? float3(0.0f, 0.0f, 0.0f) : clamp(luminance, 0.0f, 65504.0f);
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutUav];
    outTex[dtid.xy] = float4(luminance, 1.0f);
}
