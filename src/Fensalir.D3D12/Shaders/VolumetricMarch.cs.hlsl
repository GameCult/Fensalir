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

void AccumulateNearStep(
    float3 worldPos,
    float viewZStep,
    float3 rayDir,
    float stepWorldLen,
    float coneWidth,
    bool includeBrickmap,
    bool includeFog,
    bool hasShadow,
    ShadowDataGpu sd,
    uint lightBufferSrv,
    VolumetricFrameParams params,
    inout float3 L_near,
    inout float3 T_near)
{
    float sunVis = hasShadow ? SamplePssmShadow(worldPos, viewZStep, sd, params.ClampSamplerIdx) : 1.0f;
    MediumSample m = EvaluateUnifiedMedium(worldPos, rayDir, includeBrickmap, false, includeFog, false, params, sunVis, coneWidth);

    if (any(m.SigmaT > 0.0f) || any(m.Emission > 0.0f))
    {
        // Punctual lights (point & spot) scattering in local media.
        if (params.LightCount > 0u && lightBufferSrv != INVALID_VOL_SRV && any(m.SigmaS > 0.0f))
        {
            StructuredBuffer<PunctualLightGpu> lights = ResourceDescriptorHeap[lightBufferSrv];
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

        IntegrateStep(m, stepWorldLen, L_near, T_near);
    }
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

    // Derive exact vertical pixel cone angle from InvViewProjUnjittered for Gabor-LOD anti-aliasing.
    float4 cTopNear = mul(float4(0.0f, 1.0f, 1.0f, 1.0f), cam.InvViewProjUnjittered);
    float4 cTopFar = mul(float4(0.0f, 1.0f, 0.0f, 1.0f), cam.InvViewProjUnjittered);
    float3 topRayDir = normalize((cTopFar.xyz / max(cTopFar.w, 1e-6f)) - (cTopNear.xyz / max(cTopNear.w, 1e-6f)));
    float tanHalfFovY = length(topRayDir - camFwd * dot(topRayDir, camFwd)) / max(dot(topRayDir, camFwd), 1e-4f);
    float pixelAngle = (2.0f * tanHalfFovY) / max(float(params.MarchHeight), 1.0f);

    bool isSky = rawDepth <= 0.0f;
    float viewZ = isSky ? 50000.0f : max(ReconstructViewZ(ndc, rawDepth, cam, camFwd), params.ZNear);
    float cosFwd = max(dot(rayDir, camFwd), 1e-4f);
    float invCos = 1.0f / cosFwd;

    // Record linear viewZ for depth-aware bilateral upsampling in VolumetricResolve.
    outDepth[dtid.xy] = viewZ;

    float jitter = SampleBlueNoise(dtid.xy, params.FrameIndex, params.BlueNoiseSrv);

    // ========================================================================
    // 1. Near-field unified per-pixel march (brickmap AABB + height fog)
    // ========================================================================
    float3 L_near = 0.0f;
    float3 T_near = 1.0f;

    bool hasFog = params.HeightFog.Enabled != 0u &&
        (params.HeightFog.Density > 0.0f || params.HeightFog.FillDensity > 0.0f || params.HeightFog.PatchDensity > 0.0f);
    bool hasBricks = params.BrickEnabled != 0u && params.IndirectionSrv2 != INVALID_VOL_SRV;

    if (hasFog || hasBricks)
    {
        float dNearStart = params.ZNear * invCos;
        float dNearEnd = min(viewZ, params.ZFar) * invCos;

        bool hasShadow = gRoot.ShadowDataSrv != INVALID_VOL_SRV;
        ShadowDataGpu sd;
        if (hasShadow)
        {
            StructuredBuffer<ShadowDataGpu> sdBuf = ResourceDescriptorHeap[gRoot.ShadowDataSrv];
            sd = sdBuf[0];
        }

        // Intersect ray with the outermost L2 cascade AABB (256 x 128 x 256 m default)
        // so both close L0 hand-torches and distant L2 horizon explosions are marched cleanly.
        float dBrickEnter = 0.0f;
        float dBrickExit = 0.0f;
        bool hitBrickAabb = false;
        if (hasBricks)
        {
            float3 boxMin = params.CascadeOriginSize2.xyz;
            float3 boxMax = boxMin + float3(BRICK_GRID_X, BRICK_GRID_Y, BRICK_GRID_Z) * max(params.CascadeOriginSize2.w, 1e-4f);
            if (RayAabbIntersect(cam.CameraPos, rayDir, boxMin, boxMax, dBrickEnter, dBrickExit))
            {
                dBrickEnter = max(dBrickEnter, dNearStart);
                dBrickExit = min(dBrickExit, dNearEnd);
                hitBrickAabb = dBrickExit > dBrickEnter;
            }
        }

        if (hitBrickAabb)
        {
            // (a) Fog segment before brickmap entry.
            if (hasFog && dBrickEnter > dNearStart && max(T_near.x, max(T_near.y, T_near.z)) >= 0.02f)
            {
                float preLen = dBrickEnter - dNearStart;
                int preSteps = clamp(int(ceil(preLen / 1.5f)), 1, 16);
                float preDs = preLen / float(preSteps);
                for (int i = 0; i < preSteps; i++)
                {
                    float dMid = dNearStart + (float(i) + jitter) * preDs;
                    bool includeFog = params.HeightFog.MaxDistance <= 0.0f || dMid <= params.HeightFog.MaxDistance;
                    if (!includeFog) break;
                    AccumulateNearStep(cam.CameraPos + rayDir * dMid, dMid * cosFwd, rayDir, preDs, dMid * pixelAngle,
                        false, true, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
                    if (max(T_near.x, max(T_near.y, T_near.z)) < 0.02f) break;
                }
            }

            // (b) Adaptive-step march guaranteed to span [dBrickEnter, dBrickExit]:
            // tightens automatically inside L0 (~0.14 m), L1 (~0.35 m), and L2 (~1.2 m).
            if (max(T_near.x, max(T_near.y, T_near.z)) >= 0.02f)
            {
                float3 l0Min = params.CascadeOriginSize0.xyz;
                float3 l0Max = l0Min + float3(BRICK_GRID_X, BRICK_GRID_Y, BRICK_GRID_Z) * max(params.CascadeOriginSize0.w, 1e-4f);
                float3 l1Min = params.CascadeOriginSize1.xyz;
                float3 l1Max = l1Min + float3(BRICK_GRID_X, BRICK_GRID_Y, BRICK_GRID_Z) * max(params.CascadeOriginSize1.w, 1e-4f);

                float l0Step = clamp(params.CascadeOriginSize0.w * 0.12f, 0.04f, 0.08f);
                float l1Step = clamp(params.CascadeOriginSize1.w * 0.175f, 0.20f, 0.50f);
                float l2Step = clamp(params.CascadeOriginSize2.w * 0.15f, 0.75f, 1.50f);

                float dCur = dBrickEnter;
                for (uint i = 0u; i < 384u && dCur < dBrickExit; i++)
                {
                    float3 probePos = cam.CameraPos + rayDir * dCur;
                    float ds;
                    if (all(probePos >= l0Min) && all(probePos <= l0Max))
                    {
                        ds = l0Step;
                    }
                    else if (all(probePos >= l1Min) && all(probePos <= l1Max))
                    {
                        ds = l1Step;
                    }
                    else
                    {
                        ds = l2Step;
                    }

                    // Guarantee remaining steps always cover 100% of [dBrickEnter, dBrickExit] on any diagonal ray.
                    float minCoverStep = (dBrickExit - dCur) / max(float(384u - i), 1.0f);
                    ds = max(ds, minCoverStep);

                    float dNext = min(dCur + ds, dBrickExit);
                    float stepLen = max(dNext - dCur, 1e-4f);
                    float dMid = dCur + jitter * stepLen;
                    bool includeFog = hasFog && (params.HeightFog.MaxDistance <= 0.0f || dMid <= params.HeightFog.MaxDistance);
                    AccumulateNearStep(cam.CameraPos + rayDir * dMid, dMid * cosFwd, rayDir, stepLen, dMid * pixelAngle,
                        true, includeFog, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
                    if (max(T_near.x, max(T_near.y, T_near.z)) < 0.02f) break;
                    dCur = dNext;
                }
            }

            // (c) Remaining fog segment after brickmap exit.
            if (hasFog && dNearEnd > dBrickExit && max(T_near.x, max(T_near.y, T_near.z)) >= 0.02f)
            {
                float postLen = dNearEnd - dBrickExit;
                int postSteps = 12;
                float ratio = pow(max(dNearEnd / max(dBrickExit, 0.25f), 1.0f), 1.0f / float(postSteps));
                float dCur = dBrickExit;
                for (int i = 0; i < postSteps && dCur < dNearEnd; i++)
                {
                    float dNext = (i == postSteps - 1) ? dNearEnd : min(dCur * ratio, dNearEnd);
                    float ds = max(dNext - dCur, 1e-4f);
                    float dMid = dCur + jitter * ds;
                    bool includeFog = params.HeightFog.MaxDistance <= 0.0f || dMid <= params.HeightFog.MaxDistance;
                    if (!includeFog) break;
                    AccumulateNearStep(cam.CameraPos + rayDir * dMid, dMid * cosFwd, rayDir, ds, dMid * pixelAngle,
                        false, true, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
                    if (max(T_near.x, max(T_near.y, T_near.z)) < 0.02f) break;
                    dCur = dNext;
                }
            }
        }
        else if (hasFog)
        {
            // No brickmap overlap: logarithmic steps spanning the full [dNearStart, dNearEnd] range.
            const int fogSteps = 32;
            float ratio = pow(max(dNearEnd / max(dNearStart, 0.05f), 1.0f), 1.0f / float(fogSteps));
            float dCur = dNearStart;
            for (int i = 0; i < fogSteps && dCur < dNearEnd; i++)
            {
                float dNext = (i == fogSteps - 1) ? dNearEnd : min(dCur * ratio, dNearEnd);
                float ds = max(dNext - dCur, 1e-4f);
                float dMid = dCur + jitter * ds;
                bool includeFog = params.HeightFog.MaxDistance <= 0.0f || dMid <= params.HeightFog.MaxDistance;
                if (!includeFog) break;
                AccumulateNearStep(cam.CameraPos + rayDir * dMid, dMid * cosFwd, rayDir, ds, dMid * pixelAngle,
                    false, true, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
                if (max(T_near.x, max(T_near.y, T_near.z)) < 0.02f) break;
                dCur = dNext;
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

    if (isSky && params.Clouds.Enabled != 0u && rayDir.y > 0.015f)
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
        tEnd = min(tEnd, 45000.0f);

        if (tEnd > tStart)
        {
            // Midpoint aerial perspective integral up to cloud entry.
            float entryDist = min(tStart, 12000.0f);
            float3 entryMid = cam.CameraPos + rayDir * (0.5f * entryDist);
            MediumSample atmoM = EvaluateUnifiedMedium(entryMid, rayDir, false, false, false, true, params, 1.0f, (0.5f * entryDist) * pixelAngle);
            IntegrateStep(atmoM, entryDist, L_atmo_to_cloud, T_atmo_to_cloud);

            const int steps = 20;
            float ds = (tEnd - tStart) / float(steps);
            for (int i = 0; i < steps; i++)
            {
                float t = tStart + (float(i) + jitter) * ds;
                float3 wp = cam.CameraPos + rayDir * t;
                MediumSample m = EvaluateUnifiedMedium(wp, rayDir, false, true, false, false, params, 1.0f, t * pixelAngle);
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
            MediumSample fm = EvaluateUnifiedMedium(farMid, rayDir, false, false, true, false, params, 1.0f, (params.ZFar + marchDist * 0.5f) * pixelAngle);
            IntegrateStep(fm, marchDist, L_far, T_far);
        }
        float farT = (T_far.x + T_far.y + T_far.z) * (1.0f / 3.0f);
        float3 L_eff = L_near + L_far * nearT;
        float T_eff = nearT * farT;
        outMarch[dtid.xy] = float4(L_eff, T_eff);
    }
}
