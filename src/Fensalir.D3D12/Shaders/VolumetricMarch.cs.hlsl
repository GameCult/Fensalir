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

MediumSample EvaluateBrickOnlyStep(
    float3 worldPos,
    float4 dProbe,
    float4 cProbe,
    float viewZStep,
    float3 rayDir,
    float coneWidth,
    bool hasPrevWarped,
    float prevWarpedDist,
    out float outWarpedDist,
    out bool outHasWarped,
    bool hasShadow,
    ShadowDataGpu sd,
    uint lightBufferSrv,
    VolumetricFrameParams params)
{
    MediumSample m;
    m.SigmaS = 0.0f;
    m.SigmaT = 0.0f;
    m.InScatter = 0.0f;
    m.Emission = 0.0f;

    float3 bS, bT, bE;
    float bG;
    SampleBrickmapMediumFromProbe(
        worldPos, dProbe, cProbe, rayDir, params, coneWidth,
        hasPrevWarped, prevWarpedDist, outWarpedDist, outHasWarped,
        bS, bT, bE, bG);
    if (any(bT > 0.0f) || any(bE > 0.0f))
    {
        m.SigmaS = bS;
        m.SigmaT = bT;
        m.Emission = bE;
        if (any(bS > 0.0f))
        {
            float3 sunDir = normalize(params.SunDir);
            float pssmVis = hasShadow ? SamplePssmShadow(worldPos, viewZStep, sd, params.ClampSamplerIdx) : 1.0f;
            float brickSunT = SampleBrickShadow(worldPos, sunDir, params) * pssmVis;
            float phase = HenyeyGreensteinPhase(dot(rayDir, sunDir), bG);
            float3 sunL = params.SunColor * params.SunIntensity * brickSunT;
            float3 ambient = float3(0.18f, 0.21f, 0.26f);
            m.InScatter = bS * (sunL * phase + ambient);

            if (params.LightCount > 0u && lightBufferSrv != INVALID_VOL_SRV)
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

                    float lPhase = HenyeyGreensteinPhase(dot(rayDir, lDir), 0.35f);
                    localScatter += light.Color * (light.Intensity * atten * lPhase);
                }
                m.InScatter += bS * localScatter;
            }
        }
    }
    return m;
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
    MediumSample m;
    m.SigmaS = 0.0f;
    m.SigmaT = 0.0f;
    m.InScatter = 0.0f;
    m.Emission = 0.0f;

    if (includeBrickmap && !includeFog)
    {
        // Fast brickmap-only path: pure emissive flames (bS == 0) skip BOTH SamplePssmShadow and SampleBrickShadow.
        // Shadowed smoke/dust (bS > 0) keeps its sky ambient fill intact (sunVis multiplies sunL only).
        float3 bS, bT, bE;
        float bG;
        SampleBrickmapMedium(worldPos, rayDir, params, coneWidth, bS, bT, bE, bG);
        if (any(bT > 0.0f) || any(bE > 0.0f))
        {
            m.SigmaS = bS;
            m.SigmaT = bT;
            m.Emission = bE;
            if (any(bS > 0.0f))
            {
                float3 sunDir = normalize(params.SunDir);
                float pssmVis = hasShadow ? SamplePssmShadow(worldPos, viewZStep, sd, params.ClampSamplerIdx) : 1.0f;
                float brickSunT = SampleBrickShadow(worldPos, sunDir, params) * pssmVis;
                float phase = HenyeyGreensteinPhase(dot(rayDir, sunDir), bG);
                float3 sunL = params.SunColor * params.SunIntensity * brickSunT;
                float3 ambient = float3(0.18f, 0.21f, 0.26f);
                m.InScatter = bS * (sunL * phase + ambient);
            }
        }
    }
    else
    {
        float sunVis = (hasShadow && includeFog)
            ? SamplePssmShadow(worldPos, viewZStep, sd, params.ClampSamplerIdx)
            : 1.0f;
        m = EvaluateUnifiedMedium(worldPos, rayDir, includeBrickmap, false, includeFog, false, params, sunVis, coneWidth);
    }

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

void MarchCoarseFogSegment(
    float3 camPos,
    float3 rayDir,
    float cosFwd,
    float pixelAngle,
    float jitter,
    float dStart,
    float dEnd,
    int maxSteps,
    bool hasShadow,
    ShadowDataGpu sd,
    uint lightBufferSrv,
    VolumetricFrameParams params,
    inout float3 L_near,
    inout float3 T_near)
{
    if (dEnd <= dStart || maxSteps <= 0 || max(T_near.x, max(T_near.y, T_near.z)) < 0.02f)
    {
        return;
    }

    float clampedEnd = params.HeightFog.MaxDistance > 0.0f
        ? min(dEnd, params.HeightFog.MaxDistance)
        : dEnd;
    if (clampedEnd <= dStart)
    {
        return;
    }

    float safeStart = max(dStart, 0.05f);
    float ratio = pow(max(clampedEnd / safeStart, 1.0f), 1.0f / float(maxSteps));
    float dCur = dStart;
    for (int i = 0; i < maxSteps && dCur < clampedEnd; i++)
    {
        float dNext = (i == maxSteps - 1) ? clampedEnd : min(max(dCur, safeStart) * ratio, clampedEnd);
        float ds = max(dNext - dCur, 1e-4f);
        float dMid = dCur + jitter * ds;
        AccumulateNearStep(camPos + rayDir * dMid, dMid * cosFwd, rayDir, ds, dMid * pixelAngle,
            false, true, hasShadow, sd, lightBufferSrv, params, L_near, T_near);
        if (max(T_near.x, max(T_near.y, T_near.z)) < 0.02f)
        {
            break;
        }
        dCur = dNext;
    }
}

void MarchNearBrickmapSegment(
    float3 camPos,
    float3 rayDir,
    float cosFwd,
    float pixelAngle,
    float jitter,
    float dBrickEnter,
    float dBrickExit,
    bool hasFog,
    bool hasShadow,
    ShadowDataGpu sd,
    uint lightBufferSrv,
    VolumetricFrameParams params,
    inout float3 L_near,
    inout float3 T_near)
{
    if (max(T_near.x, max(T_near.y, T_near.z)) < 0.02f)
    {
        return;
    }

    float l0Step = clamp(params.CascadeOriginSize0.w * 0.056f, 0.026f, 0.032f);
    float l1Step = clamp(params.CascadeOriginSize1.w * 0.16f, 0.15f, 0.25f);
    float l2Step = clamp(params.CascadeOriginSize2.w * 0.14f, 0.75f, 1.25f);

    // Hoist pool saturation check once per ray instead of per DDA iteration.
    bool poolSaturated = false;
    if (params.BrickAllocSrv != INVALID_VOL_SRV)
    {
        ByteAddressBuffer allocBuf = ResourceDescriptorHeap[params.BrickAllocSrv];
        poolSaturated = allocBuf.Load(0u) >= BRICK_MAX_COUNT;
    }

    float dFogPrev = dBrickEnter;
    float fogStride = max((dBrickExit - dBrickEnter) / 6.0f, 1.5f);
    bool wasOccupied = false;

    MediumSample prevBrickSample;
    prevBrickSample.SigmaS = 0.0f;
    prevBrickSample.SigmaT = 0.0f;
    prevBrickSample.InScatter = 0.0f;
    prevBrickSample.Emission = 0.0f;
    float dPrevBrick = dBrickEnter;
    float prevWarpedDist = 1.5f;
    bool hasPrevBrick = false;
    bool hasPrevWarped = false;
    uint prevBrickCascade = INVALID_VOL_SRV;

    float dCur = dBrickEnter;
    for (uint i = 0u; i < 192u && dCur < dBrickExit; i++)
    {
        float3 probePos = camPos + rayDir * dCur;
        uint hitCascade;
        float3 cellOrigin;
        float cellBrickSize;
        bool occupied = IsBrickOccupied(probePos, params, poolSaturated, hitCascade, cellOrigin, cellBrickSize);

        if (!occupied)
        {
            wasOccupied = false;
            hasPrevBrick = false;
            hasPrevWarped = false;
            float dJump = min(AdvanceToNextBrickCell(camPos, rayDir, dCur, cellOrigin, cellBrickSize), dBrickExit);
            if (hasFog && (dJump - dFogPrev) >= fogStride)
            {
                float fogDs = dJump - dFogPrev;
                float dFogMid = dFogPrev + jitter * fogDs;
                bool fogInRange = params.HeightFog.MaxDistance <= 0.0f || dFogMid <= params.HeightFog.MaxDistance;
                if (fogInRange)
                {
                    AccumulateNearStep(camPos + rayDir * dFogMid, dFogMid * cosFwd, rayDir, fogDs, dFogMid * pixelAngle,
                        false, true, hasShadow, sd, lightBufferSrv, params, L_near, T_near);
                }
                dFogPrev = dJump;
                if (max(T_near.x, max(T_near.y, T_near.z)) < 0.02f)
                {
                    break;
                }
            }
            dCur = dJump;
            continue;
        }

        // Flush foreground fog only on entry into an occupied span, or once fogStride has elapsed.
        if (hasFog && (!wasOccupied ? (dCur > dFogPrev + 1e-3f) : ((dCur - dFogPrev) >= fogStride)))
        {
            float fogDs = dCur - dFogPrev;
            float dFogMid = dFogPrev + jitter * fogDs;
            bool fogInRange = params.HeightFog.MaxDistance <= 0.0f || dFogMid <= params.HeightFog.MaxDistance;
            if (fogInRange)
            {
                AccumulateNearStep(camPos + rayDir * dFogMid, dFogMid * cosFwd, rayDir, fogDs, dFogMid * pixelAngle,
                    false, true, hasShadow, sd, lightBufferSrv, params, L_near, T_near);
            }
            dFogPrev = dCur;
            if (max(T_near.x, max(T_near.y, T_near.z)) < 0.02f)
            {
                break;
            }
        }

        if (hitCascade != prevBrickCascade)
        {
            hasPrevBrick = false;
            hasPrevWarped = false;
        }

        wasOccupied = true;
        float ds = (hitCascade == 0u) ? l0Step : ((hitCascade == 1u) ? l1Step : l2Step);
        float4 dProbe;
        float4 cProbe;
        uint probeCascade;
        if (!SampleMultiresBrickAtlas(probePos, params, dProbe, cProbe, probeCascade))
        {
            hasPrevBrick = false;
            hasPrevWarped = false;
            dCur = min(dCur + ds, dBrickExit);
            continue;
        }

        if (hitCascade == 1u && cProbe.a > 0.65f)
        {
            // Mirror VolumetricResolve L1 wood-flame harmonic stepping (0.132m skip, 0.066m active step)
            // so VOL: FULL and VOL: HALF match at distant L1 basins.
            float emitterRadius = max(dProbe.b, 0.25f);
            float skipPad = emitterRadius * 1.42f + 0.22f;
            if (dProbe.a * emitterRadius > skipPad)
            {
                hasPrevBrick = false;
                hasPrevWarped = false;
                dCur = min(dCur + 0.132f, dBrickExit);
                continue;
            }
            ds = 0.066f;
        }

        float dNext = min(dCur + ds, dBrickExit);
        float curWarpedDist;
        bool curHasWarped;
        MediumSample curBrickSample = EvaluateBrickOnlyStep(
            probePos, dProbe, cProbe, dCur * cosFwd, rayDir, dCur * pixelAngle,
            hasPrevWarped, prevWarpedDist, curWarpedDist, curHasWarped,
            hasShadow, sd, lightBufferSrv, params);

        if (hasPrevBrick)
        {
            float segDs = max(dCur - dPrevBrick, 1e-4f);
            IntegrateSegmentLinear(prevBrickSample, curBrickSample, segDs, L_near, T_near);
        }

        prevBrickSample = curBrickSample;
        dPrevBrick = dCur;
        prevBrickCascade = hitCascade;
        hasPrevBrick = true;
        prevWarpedDist = curWarpedDist;
        hasPrevWarped = curHasWarped;

        if (max(T_near.x, max(T_near.y, T_near.z)) < 0.035f)
        {
            break;
        }
        dCur = dNext;
    }

    // Flush trailing background fog inside [dFogPrev, dBrickExit].
    if (hasFog && dBrickExit > dFogPrev + 1e-3f && max(T_near.x, max(T_near.y, T_near.z)) >= 0.02f)
    {
        float fogDs = dBrickExit - dFogPrev;
        float dFogMid = dFogPrev + jitter * fogDs;
        bool fogInRange = params.HeightFog.MaxDistance <= 0.0f || dFogMid <= params.HeightFog.MaxDistance;
        if (fogInRange)
        {
            AccumulateNearStep(camPos + rayDir * dFogMid, dFogMid * cosFwd, rayDir, fogDs, dFogMid * pixelAngle,
                false, true, hasShadow, sd, lightBufferSrv, params, L_near, T_near);
        }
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
    // Half-res mode skips brickmap here so VolumetricResolve marches fire/bricks at 1:1 full resolution.
    bool hasBricks = (params.MarchScale <= 1u) && params.BrickEnabled != 0u && params.IndirectionSrv2 != INVALID_VOL_SRV;
    bool hasFluid = params.FluidParamsSrv != INVALID_VOL_SRV &&
        params.FluidBrickMetaSrv != INVALID_VOL_SRV &&
        params.FluidScalarAtlasSrv != INVALID_VOL_SRV &&
        params.FluidMacroMaskSrv != INVALID_VOL_SRV &&
        params.FluidIndirSrv0 != INVALID_VOL_SRV &&
        params.FluidIndirSrv1 != INVALID_VOL_SRV &&
        params.FluidIndirSrv2 != INVALID_VOL_SRV &&
        params.FluidIndirSrv3 != INVALID_VOL_SRV;

    if (hasFog || hasBricks || hasFluid)
    {
        float dNearStart = params.ZNear * invCos;
        float dNearEnd = min(viewZ, params.ZFar) * invCos;

        bool hasShadow = gRoot.ShadowDataSrv != INVALID_VOL_SRV;
        ShadowDataGpu sd = (ShadowDataGpu)0;
        if (hasShadow)
        {
            StructuredBuffer<ShadowDataGpu> sdBuf = ResourceDescriptorHeap[gRoot.ShadowDataSrv];
            sd = sdBuf[0];
        }

        // Intersect ray with tight ActiveBoundsMin..Max clamped to L2 cascade AABB.
        // Pixels whose ray misses all active emitters do ZERO brickmap steps.
        float dBrickEnter = 0.0f;
        float dBrickExit = 0.0f;
        bool hitBrickAabb = false;
        if (hasBricks && all(params.ActiveBoundsMax.xyz >= params.ActiveBoundsMin.xyz))
        {
            float3 l2Min = params.CascadeOriginSize2.xyz;
            float3 l2Max = l2Min + float3(BRICK_GRID_X, BRICK_GRID_Y, BRICK_GRID_Z) * max(params.CascadeOriginSize2.w, 1e-4f);
            float3 boxMin = max(params.ActiveBoundsMin.xyz, l2Min);
            float3 boxMax = min(params.ActiveBoundsMax.xyz, l2Max);
            if (all(boxMax >= boxMin) && RayAabbIntersect(cam.CameraPos, rayDir, boxMin, boxMax, dBrickEnter, dBrickExit))
            {
                dBrickEnter = max(dBrickEnter, dNearStart);
                dBrickExit = min(dBrickExit, dNearEnd);
                hitBrickAabb = dBrickExit > dBrickEnter;
            }
        }

        // Intersect ray with sparse fluid AABB clamped to world domain.
        float dFluidEnter = 0.0f;
        float dFluidExit = 0.0f;
        bool hitFluidAabb = false;
        if (hasFluid)
        {
            StructuredBuffer<FluidParams> fpBuf = ResourceDescriptorHeap[params.FluidParamsSrv];
            FluidParams fp = fpBuf[0];
            if (fp.Counts0.x > 0u && fp.FluidAabbMin.w >= 0.5f)
            {
                float3 fWorldOrigin = fp.WorldOriginAndTime.xyz;
                float3 fWorldMax = fWorldOrigin + float3(fp.MacroDimAndFrame.xyz) * 32.0f;
                float3 fBoxMin = max(fp.FluidAabbMin.xyz, fWorldOrigin);
                float3 fBoxMax = min(fp.FluidAabbMax.xyz, fWorldMax);
                if (all(fBoxMax >= fBoxMin) && RayAabbIntersect(cam.CameraPos, rayDir, fBoxMin, fBoxMax, dFluidEnter, dFluidExit))
                {
                    dFluidEnter = max(dFluidEnter, max(dNearStart, 0.35f));
                    dFluidExit = min(dFluidExit, dNearEnd);
                    hitFluidAabb = dFluidExit > dFluidEnter + 1e-4f;
                }
            }
        }

        if (hitBrickAabb && !hitFluidAabb)
        {
            // (a) Coarse height fog + PSSM godrays BEFORE active emitter bounds (<= 3 steps).
            if (hasFog && dBrickEnter > dNearStart)
            {
                MarchCoarseFogSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                    dNearStart, dBrickEnter, 3, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
            }

            // (b) Single monotonic front-to-back march across [dBrickEnter, dBrickExit].
            MarchNearBrickmapSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                dBrickEnter, dBrickExit, hasFog, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);

            // (c) Coarse height fog + PSSM godrays AFTER active emitter bounds (<= 3 steps).
            if (hasFog && dNearEnd > dBrickExit)
            {
                MarchCoarseFogSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                    dBrickExit, dNearEnd, 3, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
            }
        }
        else if (!hitBrickAabb && hitFluidAabb)
        {
            if (hasFog && dFluidEnter > dNearStart)
            {
                MarchCoarseFogSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                    dNearStart, dFluidEnter, 3, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
            }

            MarchSparseFluid(cam.CameraPos, rayDir, dFluidEnter, dFluidExit, jitter, pixelAngle, params, L_near, T_near);

            if (hasFog && dNearEnd > dFluidExit)
            {
                MarchCoarseFogSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                    dFluidExit, dNearEnd, 3, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
            }
        }
        else if (hitBrickAabb && hitFluidAabb)
        {
            float dFirstEnter = min(dBrickEnter, dFluidEnter);
            float dLastExit = max(dBrickExit, dFluidExit);
            if (hasFog && dFirstEnter > dNearStart)
            {
                MarchCoarseFogSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                    dNearStart, dFirstEnter, 3, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
            }

            if (dFluidExit <= dBrickEnter)
            {
                MarchSparseFluid(cam.CameraPos, rayDir, dFluidEnter, dFluidExit, jitter, pixelAngle, params, L_near, T_near);
                if (hasFog && dBrickEnter > dFluidExit)
                {
                    MarchCoarseFogSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                        dFluidExit, dBrickEnter, 3, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
                }
                MarchNearBrickmapSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                    dBrickEnter, dBrickExit, hasFog, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
            }
            else if (dBrickExit <= dFluidEnter)
            {
                MarchNearBrickmapSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                    dBrickEnter, dBrickExit, hasFog, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
                if (hasFog && dFluidEnter > dBrickExit)
                {
                    MarchCoarseFogSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                        dBrickExit, dFluidEnter, 3, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
                }
                MarchSparseFluid(cam.CameraPos, rayDir, dFluidEnter, dFluidExit, jitter, pixelAngle, params, L_near, T_near);
            }
            else if (dFluidEnter < dBrickEnter)
            {
                MarchSparseFluid(cam.CameraPos, rayDir, dFluidEnter, dFluidExit, jitter, pixelAngle, params, L_near, T_near);
                MarchNearBrickmapSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                    dBrickEnter, dBrickExit, hasFog, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
            }
            else
            {
                MarchNearBrickmapSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                    dBrickEnter, dBrickExit, hasFog, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
                MarchSparseFluid(cam.CameraPos, rayDir, dFluidEnter, dFluidExit, jitter, pixelAngle, params, L_near, T_near);
            }

            if (hasFog && dNearEnd > dLastExit)
            {
                MarchCoarseFogSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                    dLastExit, dNearEnd, 3, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
            }
        }
        else if (hasFog)
        {
            // No active brickmap/fluid overlap: fast 8-step logarithmic coarse height fog + PSSM godray march.
            MarchCoarseFogSegment(cam.CameraPos, rayDir, cosFwd, pixelAngle, jitter,
                dNearStart, dNearEnd, 8, hasShadow, sd, gRoot.LightBufferSrv, params, L_near, T_near);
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

            const int steps = 8;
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
