// Unified per-pixel volumetric raymarcher (Cut 6c — replaces 160x90x64 froxels).
// Dispatched at MarchWidth x MarchHeight (Full = 1:1, Half = 1:2 per axis).
// Uses shared bindless 64x64x16 blue-noise jitter, per-pixel curl wisps inside sparse brickmap
// bricks, PSSM godrays, punctual lights, Nubis spherical-shell clouds + cirrus, far height fog,
// and Hillaire aerial perspective with exact zero clear-sky double-counting.

#include "VolumetricCommon.hlsl"

struct MarchRootConstants
{
    uint ParamsSrv;
    uint FrameCameraSrv;
    uint ShadowDataSrv;
    uint LightBufferSrv;
};

ConstantBuffer<MarchRootConstants> gRoot : register(b0);

struct PbrFrameCameraGpu
{
    row_major float4x4 ViewProjJittered;
    row_major float4x4 ViewProjUnjittered;
    row_major float4x4 PrevViewProjUnjittered;
    row_major float4x4 InvViewProjUnjittered;
    float3 CameraPos;
    float Pad0;
    float2 JitterNdc;
    float2 PrevJitterNdc;
};

struct ShadowDataGpu
{
    row_major float4x4 LightViewProj[4];
    float4 SplitDistances;
    float4 LightDirAndNormalOffset;
    float4 LightColorAndIntensity;
    uint ShadowMapSrv;
    float ShadowMapSize;
    float DepthBias;
    float IblIntensity;
};

struct PunctualLightGpu
{
    float3 Position;
    float Range;
    float3 Color;
    float Intensity;
    float3 Direction;
    float InnerCos;
    float OuterCos;
    uint Type;
    uint Pad0;
    uint Pad1;
};

float ReconstructViewZ(float2 ndc, float rawDepth, PbrFrameCameraGpu cam, float3 camFwd)
{
    float4 worldH = mul(float4(ndc, rawDepth, 1.0f), cam.InvViewProjUnjittered);
    float3 worldPos = worldH.xyz / max(worldH.w, 1e-6f);
    return dot(worldPos - cam.CameraPos, camFwd);
}

float SamplePssmShadow(float3 worldPos, float viewZ, ShadowDataGpu sd, uint clampSamplerIdx)
{
    if (sd.ShadowMapSrv == INVALID_VOL_SRV)
    {
        return 1.0f;
    }

    uint cascade = 3u;
    if (viewZ < sd.SplitDistances.x) cascade = 0u;
    else if (viewZ < sd.SplitDistances.y) cascade = 1u;
    else if (viewZ < sd.SplitDistances.z) cascade = 2u;

    float4 ls = mul(float4(worldPos, 1.0f), sd.LightViewProj[cascade]);
    float3 ndc = ls.xyz / max(ls.w, 1e-5f);
    float2 uv = float2(ndc.x * 0.5f + 0.5f, 0.5f - ndc.y * 0.5f);
    if (any(uv < 0.0f) || any(uv > 1.0f) || ndc.z < 0.0f || ndc.z > 1.0f)
    {
        return 1.0f;
    }

    Texture2DArray<float> shadowMap = ResourceDescriptorHeap[sd.ShadowMapSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[clampSamplerIdx];
    float mapDepth = shadowMap.SampleLevel(clampSamp, float3(uv, float(cascade)), 0.0f);
    return (ndc.z <= mapDepth + max(sd.DepthBias, 0.002f)) ? 1.0f : 0.0f;
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    StructuredBuffer<VolumetricFrameParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    VolumetricFrameParams params = paramsBuf[0];

    if (dtid.x >= params.MarchWidth || dtid.y >= params.MarchHeight)
    {
        return;
    }

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    Texture2D<float> depthTex = ResourceDescriptorHeap[params.DepthSrv];
    RWTexture2D<float4> outMarch = ResourceDescriptorHeap[params.MarchResultUav];
    RWTexture2D<float> outDepth = ResourceDescriptorHeap[params.MarchDepthUav];

    uint scale = max(params.MarchScale, 1u);
    uint2 maxPx = uint2(max(params.ViewportWidth, 1u) - 1u, max(params.ViewportHeight, 1u) - 1u);

    // Pick closest (max Reverse-Z) depth in the 2x2 block when marching at Half resolution.
    float rawDepth;
    uint2 chosenPx;
    if (scale == 1u)
    {
        chosenPx = min(dtid.xy, maxPx);
        rawDepth = depthTex.Load(int3(chosenPx, 0));
    }
    else
    {
        uint2 basePx = dtid.xy * scale;
        uint2 p00 = min(basePx + uint2(0u, 0u), maxPx);
        uint2 p10 = min(basePx + uint2(1u, 0u), maxPx);
        uint2 p01 = min(basePx + uint2(0u, 1u), maxPx);
        uint2 p11 = min(basePx + uint2(1u, 1u), maxPx);

        float d00 = depthTex.Load(int3(p00, 0));
        float d10 = depthTex.Load(int3(p10, 0));
        float d01 = depthTex.Load(int3(p01, 0));
        float d11 = depthTex.Load(int3(p11, 0));

        rawDepth = d00;
        chosenPx = p00;
        if (d10 > rawDepth) { rawDepth = d10; chosenPx = p10; }
        if (d01 > rawDepth) { rawDepth = d01; chosenPx = p01; }
        if (d11 > rawDepth) { rawDepth = d11; chosenPx = p11; }
    }

    float2 uv = (float2(chosenPx) + 0.5f) / float2(max(params.ViewportWidth, 1u), max(params.ViewportHeight, 1u));
    float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);

    float4 nearH = mul(float4(ndc, 1.0f, 1.0f), cam.InvViewProjUnjittered);
    float4 farH = mul(float4(ndc, 0.0f, 1.0f), cam.InvViewProjUnjittered);
    float3 rayDir = normalize((farH.xyz / max(farH.w, 1e-6f)) - (nearH.xyz / max(nearH.w, 1e-6f)));

    float4 cNearH = mul(float4(0.0f, 0.0f, 1.0f, 1.0f), cam.InvViewProjUnjittered);
    float4 cFarH = mul(float4(0.0f, 0.0f, 0.0f, 1.0f), cam.InvViewProjUnjittered);
    float3 camFwd = normalize((cFarH.xyz / max(cFarH.w, 1e-6f)) - (cNearH.xyz / max(cNearH.w, 1e-6f)));

    bool isSky = rawDepth <= 0.0f;
    float viewZ = isSky ? 50000.0f : max(ReconstructViewZ(ndc, rawDepth, cam, camFwd), params.ZNear);
    float invCos = 1.0f / max(dot(rayDir, camFwd), 1e-4f);

    // Record linear viewZ for depth-aware bilateral upsampling in VolumetricResolve.
    outDepth[dtid.xy] = viewZ;

    float jitter = SampleBlueNoise(dtid.xy, params.FrameIndex, params.BlueNoiseSrv);

    // ========================================================================
    // 1. Near-field unified per-pixel march (brickmap curl wisps + height fog)
    // ========================================================================
    float3 L_near = 0.0f;
    float3 T_near = 1.0f;

    bool hasFog = params.HeightFog.Enabled != 0u &&
        (params.HeightFog.Density > 0.0f || params.HeightFog.FillDensity > 0.0f || params.HeightFog.PatchDensity > 0.0f);
    bool hasBricks = params.BrickEnabled != 0u && params.IndirectionSrv != INVALID_VOL_SRV;

    if (hasFog || hasBricks)
    {
        float tNearEnd = min(viewZ, params.ZFar);
        float ds0 = 0.32f + 0.015f * params.ZNear;
        float t = params.ZNear + jitter * ds0;

        bool hasShadow = gRoot.ShadowDataSrv != INVALID_VOL_SRV;
        ShadowDataGpu sd;
        if (hasShadow)
        {
            StructuredBuffer<ShadowDataGpu> sdBuf = ResourceDescriptorHeap[gRoot.ShadowDataSrv];
            sd = sdBuf[0];
        }

        const int maxNearSteps = 64;
        for (int i = 0; i < maxNearSteps && t < tNearEnd; i++)
        {
            float ds = 0.32f + 0.015f * t;
            float tNext = min(t + ds, tNearEnd);
            float stepLen = max(tNext - t, 1e-4f);
            float tMid = t + 0.5f * stepLen;

            float rayLen = tMid * invCos;
            float3 worldPos = cam.CameraPos + rayDir * rayLen;
            bool includeFog = hasFog && (params.HeightFog.MaxDistance <= 0.0f || rayLen <= params.HeightFog.MaxDistance);

            MediumSample m = EvaluateUnifiedMedium(worldPos, rayDir, hasBricks, false, includeFog, false, params);

            if (any(m.SigmaT > 0.0f) || any(m.Emission > 0.0f))
            {
                // Modulate direct sun scatter cleanly by PSSM visibility (preserving ambient readability).
                if (hasShadow && any(m.SigmaS > 0.0f))
                {
                    float pssm = SamplePssmShadow(worldPos, tMid, sd, params.ClampSamplerIdx);
                    m.InScatter *= lerp(0.22f, 1.0f, pssm);
                }

                // Punctual lights (point & spot) scattering in local media.
                if (params.LightCount > 0u && gRoot.LightBufferSrv != INVALID_VOL_SRV && any(m.SigmaS > 0.0f))
                {
                    StructuredBuffer<PunctualLightGpu> lights = ResourceDescriptorHeap[gRoot.LightBufferSrv];
                    float3 localScatter = 0.0f;
                    uint count = min(params.LightCount, 64u);
                    for (uint li = 0u; li < count; li++)
                    {
                        PunctualLightGpu light = lights[li];
                        float3 toLight = light.Position - worldPos;
                        float distSq = dot(toLight, toLight);
                        float rangeSq = light.Range * light.Range;
                        if (distSq >= rangeSq)
                        {
                            continue;
                        }
                        float dist = sqrt(max(distSq, 1e-4f));
                        float3 lDir = toLight / dist;
                        float atten = saturate(1.0f - distSq / max(rangeSq, 1e-4f));
                        atten *= atten / (distSq + 1.0f);

                        if (light.Type == 1u)
                        {
                            float spotCos = dot(-lDir, normalize(light.Direction));
                            atten *= saturate((spotCos - light.OuterCos) / max(light.InnerCos - light.OuterCos, 1e-4f));
                        }

                        float phase = HenyeyGreensteinPhase(dot(rayDir, lDir), 0.35f);
                        localScatter += light.Color * (light.Intensity * atten * phase);
                    }
                    m.InScatter += m.SigmaS * localScatter;
                }

                IntegrateStep(m, stepLen * invCos, L_near, T_near);
                if (max(T_near.x, max(T_near.y, T_near.z)) < 0.02f)
                {
                    break;
                }
            }

            t = tNext;
        }

        // If the logarithmic lattice ended before tNearEnd (e.g. distant fog/sky), bridge remaining fog tail.
        if (hasFog && t < tNearEnd && max(T_near.x, max(T_near.y, T_near.z)) >= 0.02f)
        {
            const int tailSteps = 8;
            float tailLen = tNearEnd - t;
            float tailDs = tailLen / float(tailSteps);
            for (int ti = 0; ti < tailSteps; ti++)
            {
                float tMid = t + (float(ti) + jitter) * tailDs;
                float rayLen = tMid * invCos;
                if (params.HeightFog.MaxDistance > 0.0f && rayLen > params.HeightFog.MaxDistance)
                {
                    break;
                }
                float3 worldPos = cam.CameraPos + rayDir * rayLen;
                MediumSample m = EvaluateUnifiedMedium(worldPos, rayDir, false, false, true, false, params);
                if (any(m.SigmaT > 0.0f))
                {
                    IntegrateStep(m, tailDs * invCos, L_near, T_near);
                }
            }
        }
    }

    float nearT = (T_near.x + T_near.y + T_near.z) * (1.0f / 3.0f);

    if (!isSky && viewZ <= params.ZFar)
    {
        outMarch[dtid.xy] = float4(L_near, nearT);
        return;
    }

    // ========================================================================
    // 2. Far-field unified continuation (Nubis clouds + cirrus + aerial persp)
    // ========================================================================
    float3 L_cloud = 0.0f;
    float3 T_cloud = 1.0f;
    float3 L_atmo_to_cloud = 0.0f;
    float3 T_atmo_to_cloud = 1.0f;

    if (params.Clouds.Enabled != 0u && rayDir.y > 0.015f)
    {
        float3 planetCenter = float3(0.0f, -(params.Clouds.PlanetRadiusM + params.Clouds.ObserverAltM), 0.0f);
        float3 originP = cam.CameraPos - planetCenter;
        float rBot = params.Clouds.PlanetRadiusM + params.Clouds.BaseAltM;
        float rTop = rBot + params.Clouds.SlabHeightM;

        float2 hitBot = RaySphereIntersectDistances(originP, rayDir, rBot);
        float2 hitTop = RaySphereIntersectDistances(originP, rayDir, rTop);

        float obsR = length(originP);
        float tStart;
        float tEnd;
        if (obsR > rTop)
        {
            tStart = hitTop.x > 0.0f ? max(params.ZFar, hitTop.x) : params.ZFar;
            tEnd = hitBot.x > 0.0f ? hitBot.x : (hitTop.y > 0.0f ? hitTop.y : tStart);
        }
        else if (obsR >= rBot)
        {
            tStart = params.ZFar;
            tEnd = hitBot.x > 0.0f ? hitBot.x : (hitTop.y > 0.0f ? hitTop.y : tStart);
        }
        else
        {
            tStart = hitBot.y > 0.0f ? max(params.ZFar, hitBot.y) : params.ZFar;
            tEnd = hitTop.y > 0.0f ? hitTop.y : tStart;
        }
        tEnd = min(tEnd, isSky ? 45000.0f : viewZ);

        if (tEnd > tStart)
        {
            // Midpoint aerial perspective integral up to cloud entry.
            float entryDist = min(tStart, 12000.0f);
            float3 entryMid = cam.CameraPos + rayDir * (0.5f * entryDist);
            MediumSample atmoM = EvaluateUnifiedMedium(entryMid, rayDir, false, false, false, true, params);
            IntegrateStep(atmoM, entryDist, L_atmo_to_cloud, T_atmo_to_cloud);

            const int steps = 20;
            float ds = (tEnd - tStart) / float(steps);
            for (int i = 0; i < steps; i++)
            {
                float t = tStart + (float(i) + jitter) * ds;
                float3 wp = cam.CameraPos + rayDir * t;
                MediumSample m = EvaluateUnifiedMedium(wp, rayDir, false, true, false, false, params);
                if (any(m.SigmaT > 0.0f))
                {
                    IntegrateStep(m, ds, L_cloud, T_cloud);
                    if (T_cloud.x < 0.02f)
                    {
                        break;
                    }
                }
            }
        }

        // High-altitude cirrus plane contribution.
        if (params.Clouds.HighCover > 1e-4f)
        {
            float tCirrus = (params.Clouds.CirrusAltM - cam.CameraPos.y) / max(rayDir.y, 0.01f);
            if (tCirrus > params.ZFar && tCirrus < 50000.0f)
            {
                float3 cp = cam.CameraPos + rayDir * tCirrus;
                float cd = SampleCirrusDensity(cp, params.Clouds, params.WrapSamplerIdx);
                if (cd > 1e-5f)
                {
                    float cosTheta = dot(rayDir, normalize(params.SunDir));
                    float phase = DualLobeCloudPhase(cosTheta);
                    MediumSample cm;
                    cm.SigmaS = float3(cd, cd, cd);
                    cm.SigmaT = float3(cd, cd, cd);
                    cm.InScatter = cm.SigmaS * (params.SunColor * params.SunIntensity * phase * 0.35f + float3(0.18f, 0.22f, 0.28f));
                    cm.Emission = 0.0f;
                    IntegrateStep(cm, 350.0f, L_cloud, T_cloud);
                }
            }
        }
    }

    float cloudT = (T_cloud.x + T_cloud.y + T_cloud.z) * (1.0f / 3.0f);

    if (isSky)
    {
        // Exact anti-double-counting composite over SkyPass:
        // Clear sky (fog=0, clouds=0, emitters=0) -> L_eff = 0, T_eff = 1.
        float3 L_eff = L_near + (L_cloud * T_atmo_to_cloud + L_atmo_to_cloud * (1.0f - cloudT)) * nearT;
        float T_eff = nearT * cloudT;
        outMarch[dtid.xy] = float4(L_eff, T_eff);
    }
    else
    {
        // Distant opaque geometry beyond ZFar.
        float3 L_far = 0.0f;
        float3 T_far = 1.0f;
        float farDist = max(viewZ - params.ZFar, 0.0f);
        if (hasFog && farDist > 0.0f &&
            (params.HeightFog.MaxDistance <= 0.0f || params.ZFar < params.HeightFog.MaxDistance))
        {
            float clampedFarDist = params.HeightFog.MaxDistance > 0.0f
                ? min(farDist, params.HeightFog.MaxDistance - params.ZFar)
                : farDist;
            float marchDist = min(clampedFarDist, 2000.0f);
            float3 farMid = cam.CameraPos + rayDir * (params.ZFar + marchDist * 0.5f);
            MediumSample fm = EvaluateUnifiedMedium(farMid, rayDir, false, false, true, false, params);
            IntegrateStep(fm, marchDist, L_far, T_far);
        }
        float farT = (T_far.x + T_far.y + T_far.z) * (1.0f / 3.0f);
        float3 L_eff = L_near + L_far * nearT;
        float T_eff = nearT * farT;
        outMarch[dtid.xy] = float4(L_eff, T_eff);
    }
}
