// Full-res volumetric resolve + full-res brickmap fire raymarcher (Cut 17 Full-Res).
// Full mode (MarchScale == 1): exact 1-tap load from MarchResultTex (brickmap already marched at 1:1).
// Half mode (MarchScale == 2):
//   1. 2x2 depth + log-luminance bilateral upsample of Half-res fog/clouds/aerial perspective.
//   2. 1:1 full-resolution 3D DDA + SDF-guided adaptive brickmap march ONLY for rays hitting
//      ActiveBoundsMin..Max (95%+ of pixels skip via a single RayAabbIntersect in ~0.00 ms).
//      Zero random frame-to-frame jitter, zero half-res fire blur, zero temporal smearing.

#include "VolumetricCommon.hlsl"

struct ResolveRootConstants
{
    uint ParamsSrv;
    uint FrameCameraSrv;
    uint HdrUav;
    uint DepthSrv;
    uint VerseIdSrv;
    uint VerseEnvSrv;
    uint SrcHdrSrv;
};

ConstantBuffer<ResolveRootConstants> gRoot : register(b0);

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

#if VOL_ENABLE_BRICKS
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

MediumSample EvaluateBrickSample(
    float3 worldPos,
    float viewZStep,
    float3 rayDir,
    float3 bS,
    float3 bT,
    float3 bE,
    float bG,
    VolumetricFrameParams params)
{
    MediumSample m;
    m.SigmaS = bS;
    m.SigmaT = bT;
    m.Emission = bE;
    m.InScatter = 0.0f;

    if (!any(bT > 0.0f) && !any(bE > 0.0f))
    {
        return m;
    }

    // Pure emissive wood flames (bS == 0) skip shadow and punctual light evaluations completely.
    // ShadowDataGpu is loaded only inside this cold non-flame branch to prevent VGPR bloat on Pascal.
    [branch]
    if (any(bS > 0.0f))
    {
        float3 sunDir = normalize(params.SunDir);
        float pssmVis = 1.0f;
        if (params.ShadowDataSrv != INVALID_VOL_SRV)
        {
            StructuredBuffer<ShadowDataGpu> sdBuf = ResourceDescriptorHeap[params.ShadowDataSrv];
            pssmVis = SamplePssmShadow(worldPos, viewZStep, sdBuf[0], params.ClampSamplerIdx);
        }
        float brickSunT = SampleBrickShadow(worldPos, sunDir, params) * pssmVis;
        float phase = HenyeyGreensteinPhase(dot(rayDir, sunDir), bG);
        float3 sunL = params.SunColor * params.SunIntensity * brickSunT;
        float3 ambient = float3(0.18f, 0.21f, 0.26f);
        m.InScatter = bS * (sunL * phase + ambient);

        if (params.LightCount > 0u && params.LightBufferSrv != INVALID_VOL_SRV)
        {
            StructuredBuffer<PunctualLightGpu> lights = ResourceDescriptorHeap[params.LightBufferSrv];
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

    return m;
}

void MarchFullResBricksSegment(
    float3 camPos,
    float3 rayDir,
    float cosFwd,
    float pixelAngle,
    float dBrickEnter,
    float dBrickExit,
    bool poolSaturated,
    VolumetricFrameParams params,
    out float3 L_brick,
    out float3 T_brick)
{
    L_brick = 0.0f;
    T_brick = 1.0f;
    if (dBrickExit <= dBrickEnter + 1e-4f)
    {
        return;
    }

    float l1Step = clamp(params.CascadeOriginSize1.w * 0.16f, 0.15f, 0.25f);
    float l2Step = clamp(params.CascadeOriginSize2.w * 0.14f, 0.75f, 1.25f);

    MediumSample prevSample;
    prevSample.SigmaS = 0.0f;
    prevSample.SigmaT = 0.0f;
    prevSample.InScatter = 0.0f;
    prevSample.Emission = 0.0f;
    float dPrev = dBrickEnter;
    float prevWarpedDist = 1.5f;
    bool hasPrev = false;
    bool hasPrevWarped = false;
    uint prevCascade = INVALID_VOL_SRV;

    float dCur = dBrickEnter;
    [loop]
    for (uint i = 0u; i < 200u && dCur < dBrickExit; i++)
    {
        float3 pos = camPos + rayDir * dCur;
        uint hitCascade;
        float3 cellOrigin;
        float cellBrickSize;
        if (!IsBrickOccupied(pos, params, poolSaturated, hitCascade, cellOrigin, cellBrickSize))
        {
            hasPrev = false;
            hasPrevWarped = false;
            dCur = min(AdvanceToNextBrickCell(camPos, rayDir, dCur, cellOrigin, cellBrickSize), dBrickExit);
            continue;
        }

        // Single unified atlas probe + medium evaluation + shading path (keeps DXIL compact for GBV & icache).
        float defaultDs = (hitCascade == 0u) ? 0.044f : ((hitCascade == 1u) ? l1Step : l2Step);
        if (hitCascade == 0u && !hasPrev)
        {
            // Keep all L0 skip/entry points on a single camera-centered harmonic radial lattice (k * 0.066m)
            // so skipping across horizontal brick faces never scrambles step phase between adjacent rows.
            dCur = ceil(dCur * (1.0f / 0.066f)) * 0.066f;
            if (dCur >= dBrickExit)
            {
                break;
            }
            pos = camPos + rayDir * dCur;
        }
        float4 dProbe;
        float4 cProbe;
        uint probeCascade;
        if (!SampleMultiresBrickAtlas(pos, params, dProbe, cProbe, probeCascade))
        {
            hasPrev = false;
            hasPrevWarped = false;
            dCur = min(dCur + defaultDs, dBrickExit);
            continue;
        }

        bool isCoarseSkip = false;
        float ds = defaultDs;
        if (hitCascade == 0u)
        {
            if (cProbe.a > 0.65f)
            {
                float emitterRadius = max(dProbe.b, 0.25f);
                float hProbe = saturate(cProbe.r);
                float skipPad = emitterRadius * 1.42f + 0.22f;
                if (dProbe.a * emitterRadius > skipPad)
                {
                    // Fast empty-air skip inside occupied L0 flame brick (zero Tri3D ALU, harmonic 3x step).
                    hasPrev = false;
                    hasPrevWarped = false;
                    dCur = min(dCur + 0.066f, dBrickExit);
                    continue;
                }

                // Adaptive height-aware harmonic stepping (exact multiples of 0.022m):
                // 0.066m outside warp reach, 0.022m active step inside flame shell (zero row-phase aliasing).
                bool untouched = max(T_brick.x, max(T_brick.y, T_brick.z)) > 0.999f;
                float distM = dProbe.a * emitterRadius;
                float warpReach = emitterRadius + lerp(0.14f, 0.24f, hProbe);
                isCoarseSkip = (distM > warpReach && untouched && hProbe <= 0.24f);
                ds = isCoarseSkip ? 0.066f : (untouched ? ((distM > warpReach) ? 0.066f : 0.022f) : 0.022f);
            }
            else
            {
                ds = 0.022f;
            }
        }
        else if (hitCascade == 1u && cProbe.a > 0.65f)
        {
            // Keep distant L1 wood flames crisp (~6-10 steps across the flame instead of skipping via l1Step=0.24m).
            float emitterRadius = max(dProbe.b, 0.25f);
            float skipPad = emitterRadius * 1.42f + 0.22f;
            if (dProbe.a * emitterRadius > skipPad)
            {
                hasPrev = false;
                hasPrevWarped = false;
                dCur = min(dCur + 0.132f, dBrickExit);
                continue;
            }
            ds = 0.066f;
        }

        if (hitCascade != prevCascade)
        {
            hasPrev = false;
            hasPrevWarped = false;
        }

        float dNext = min(dCur + ds, dBrickExit);
        if (isCoarseSkip)
        {
            hasPrev = false;
            hasPrevWarped = false;
            dCur = dNext;
            continue;
        }

        float curWarpedDist;
        bool curHasWarped;
        float3 bS, bT, bE;
        float bG;
        SampleBrickmapMediumFromProbe(
            pos, dProbe, cProbe, rayDir, params, dCur * pixelAngle,
            hasPrevWarped, prevWarpedDist, curWarpedDist, curHasWarped,
            bS, bT, bE, bG);
        MediumSample curSample = EvaluateBrickSample(pos, dCur * cosFwd, rayDir, bS, bT, bE, bG, params);

        if (hasPrev)
        {
            float segDs = max(dCur - dPrev, 1e-4f);
            IntegrateSegmentLinear(prevSample, curSample, segDs, L_brick, T_brick);
        }

        prevSample = curSample;
        dPrev = dCur;
        prevCascade = hitCascade;
        hasPrev = true;
        prevWarpedDist = curWarpedDist;
        hasPrevWarped = curHasWarped;

        if (max(T_brick.x, max(T_brick.y, T_brick.z)) < 0.060f)
        {
            break;
        }
        dCur = dNext;
    }
}

void MarchFullResBricks(
    PbrFrameCameraGpu cam,
    float2 ndc,
    float3 camFwd,
    float viewZ,
    bool hasFluidSample,
    float dFluidHit,
    float4 fluidSample,
    VolumetricFrameParams params,
    out float3 L_out,
    out float3 T_out)
{
    L_out = 0.0f;
    T_out = 1.0f;

    bool hasBrickPool = params.BrickEnabled != 0u &&
        params.IndirectionSrv2 != INVALID_VOL_SRV &&
        all(params.ActiveBoundsMax.xyz >= params.ActiveBoundsMin.xyz);

    if (!hasBrickPool)
    {
        if (hasFluidSample)
        {
            L_out = max(fluidSample.rgb, 0.0f);
            T_out = saturate(fluidSample.a);
        }
        return;
    }

    float4 nearH = mul(float4(ndc, 1.0f, 1.0f), cam.InvViewProjUnjittered);
    float4 farH = mul(float4(ndc, 0.0f, 1.0f), cam.InvViewProjUnjittered);
    float3 rayDir = normalize((farH.xyz / max(farH.w, 1e-6f)) - (nearH.xyz / max(nearH.w, 1e-6f)));

    float3 l2Min = params.CascadeOriginSize2.xyz;
    float3 l2Max = l2Min + float3(BRICK_GRID_X, BRICK_GRID_Y, BRICK_GRID_Z) * max(params.CascadeOriginSize2.w, 1e-4f);
    float3 boxMin = max(params.ActiveBoundsMin.xyz, l2Min);
    float3 boxMax = min(params.ActiveBoundsMax.xyz, l2Max);

    float cosFwd = max(dot(rayDir, camFwd), 1e-4f);
    float invCos = 1.0f / cosFwd;
    float dNearStart = params.ZNear * invCos;
    float dNearEnd = min(viewZ, params.ZFar) * invCos;

    float dBrickEnter = 0.0f;
    float dBrickExit = 0.0f;
    bool hitBrickAabb = all(boxMax >= boxMin) && RayAabbIntersect(cam.CameraPos, rayDir, boxMin, boxMax, dBrickEnter, dBrickExit);
    if (hitBrickAabb)
    {
        dBrickEnter = max(dBrickEnter, dNearStart);
        dBrickExit = min(dBrickExit, dNearEnd);
        hitBrickAabb = dBrickExit > dBrickEnter;
    }

    if (!hitBrickAabb)
    {
        if (hasFluidSample)
        {
            L_out = max(fluidSample.rgb, 0.0f);
            T_out = saturate(fluidSample.a);
        }
        return;
    }

    // Exact full-res vertical pixel cone angle for crisp Gabor-LOD vortex sheets.
    float4 cTopNear = mul(float4(0.0f, 1.0f, 1.0f, 1.0f), cam.InvViewProjUnjittered);
    float4 cTopFar = mul(float4(0.0f, 1.0f, 0.0f, 1.0f), cam.InvViewProjUnjittered);
    float3 topRayDir = normalize((cTopFar.xyz / max(cTopFar.w, 1e-6f)) - (cTopNear.xyz / max(cTopNear.w, 1e-6f)));
    float tanHalfFovY = length(topRayDir - camFwd * dot(topRayDir, camFwd)) / max(dot(topRayDir, camFwd), 1e-4f);
    float pixelAngle = (2.0f * tanHalfFovY) / max(float(params.ViewportHeight), 1.0f);

    bool poolSaturated = false;
    if (params.BrickAllocSrv != INVALID_VOL_SRV)
    {
        ByteAddressBuffer allocBuf = ResourceDescriptorHeap[params.BrickAllocSrv];
        poolSaturated = allocBuf.Load(0u) >= BRICK_MAX_COUNT;
    }

    // Fast path when no valid fluid sample precedes viewZ (dFluidHit >= 1e29f).
    bool validFluid = hasFluidSample && dFluidHit < 1e29f;
    if (validFluid && dFluidHit <= dBrickEnter)
    {
        L_out = max(fluidSample.rgb, 0.0f);
        T_out = saturate(fluidSample.a);
    }

    bool splitFluid = validFluid && (dFluidHit > dBrickEnter) && (dFluidHit < dBrickExit);
    float dSplit = splitFluid ? dFluidHit : dBrickExit;
    uint passCount = splitFluid ? 2u : 1u;

    // Single brickmarch segment loop (mirrors VolumetricMarch.cs.hlsl) so DXC emits only one inlined raymarch body.
    [loop]
    for (uint passIdx = 0u; passIdx < passCount; ++passIdx)
    {
        float segEnter = (passIdx == 0u) ? dBrickEnter : dSplit;
        float segExit = (passIdx == 0u) ? dSplit : dBrickExit;

        if (segExit > segEnter + 1e-4f && max(T_out.x, max(T_out.y, T_out.z)) >= 0.02f)
        {
            float3 L_seg;
            float3 T_seg;
            MarchFullResBricksSegment(
                cam.CameraPos, rayDir, cosFwd, pixelAngle,
                segEnter, segExit, poolSaturated, params, L_seg, T_seg);
            L_out += T_out * L_seg;
            T_out *= T_seg;
        }

        if (passIdx == 0u && splitFluid)
        {
            L_out += T_out * max(fluidSample.rgb, 0.0f);
            T_out *= saturate(fluidSample.a);
        }
    }

    if (validFluid && dFluidHit >= dBrickExit)
    {
        L_out += T_out * max(fluidSample.rgb, 0.0f);
        T_out *= saturate(fluidSample.a);
    }
}
#endif

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    StructuredBuffer<VolumetricFrameParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    VolumetricFrameParams params = paramsBuf[0];

    if (dtid.x >= params.ViewportWidth || dtid.y >= params.ViewportHeight)
    {
        return;
    }

    Texture2D<float4> marchTex = ResourceDescriptorHeap[params.ResolvedMarchSrv];
    RWTexture2D<float4> hdrTex = ResourceDescriptorHeap[gRoot.HdrUav];

    bool hasVerse = (gRoot.VerseIdSrv != INVALID_VOL_SRV);
    bool hasVerseEnv = (hasVerse && gRoot.VerseEnvSrv != INVALID_VOL_SRV);
    uint vid = 0u;
    if (hasVerse)
    {
        Texture2D<uint2> verseTex = ResourceDescriptorHeap[gRoot.VerseIdSrv];
        vid = verseTex.Load(int3(dtid.xy, 0)).x;
    }

    bool isSky = false;
    float viewZ = 50000.0f;
    PbrFrameCameraGpu cam = (PbrFrameCameraGpu)0;
    float2 ndc = 0.0f;
    float3 camFwd = float3(0.0f, 0.0f, 1.0f);
    if (params.MarchScale > 1u || hasVerseEnv)
    {
        StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
        cam = camBuf[0];
        Texture2D<float> depthTex = ResourceDescriptorHeap[gRoot.DepthSrv];

        float rawDepth = depthTex.Load(int3(dtid.xy, 0));
        float2 uv = (float2(dtid.xy) + 0.5f) / float2(max(params.ViewportWidth, 1u), max(params.ViewportHeight, 1u));
        ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);

        float4 cNearH = mul(float4(0.0f, 0.0f, 1.0f, 1.0f), cam.InvViewProjUnjittered);
        float4 cFarH = mul(float4(0.0f, 0.0f, 0.0f, 1.0f), cam.InvViewProjUnjittered);
        camFwd = normalize((cFarH.xyz / max(cFarH.w, 1e-6f)) - (cNearH.xyz / max(cNearH.w, 1e-6f)));

        isSky = rawDepth <= 0.0f;
        viewZ = isSky ? 50000.0f : max(ReconstructViewZ(ndc, rawDepth, cam, camFwd), params.ZNear);
    }

    float3 L_eff;
    float T_eff;
    if (params.MarchScale <= 1u)
    {
        float4 m = SanitizeVolumetricRgba(marchTex.Load(int3(dtid.xy, 0)));
        L_eff = m.rgb;
        T_eff = m.a;
    }
    else
    {
        Texture2D<float> depthTex = ResourceDescriptorHeap[gRoot.DepthSrv];
        Texture2D<float> marchDepthTex = ResourceDescriptorHeap[params.MarchDepthSrv];

        float2 halfCoord = (float2(dtid.xy) + 0.5f) / float(params.MarchScale) - 0.5f;
        int2 minCoord = int2(floor(halfCoord));
        float2 fracCoord = saturate(halfCoord - float2(minCoord));
        int2 maxHalf = int2(max(params.MarchWidth, 1u) - 1u, max(params.MarchHeight, 1u) - 1u);
        uint2 maxFullPx = uint2(max(params.ViewportWidth, 1u) - 1u, max(params.ViewportHeight, 1u) - 1u);

        int2 nearestTap = clamp(int2(round(halfCoord)), int2(0, 0), maxHalf);
        float4 centerSample = SanitizeVolumetricRgba(marchTex.Load(int3(nearestTap, 0)));
        float centerLum = dot(centerSample.rgb, float3(0.2126f, 0.7152f, 0.0722f));
        float centerLogLum = log2(1.0f + centerLum);

        bool hasFluid = (params.FluidScatterSrv != INVALID_VOL_SRV && params.FluidSpanSrv != INVALID_VOL_SRV);
        float dNearEndCheck = 1e30f;
        if (hasFluid)
        {
            float4 nearH = mul(float4(ndc, 1.0f, 1.0f), cam.InvViewProjUnjittered);
            float4 farH = mul(float4(ndc, 0.0f, 1.0f), cam.InvViewProjUnjittered);
            float3 fluidRayDir = normalize((farH.xyz / max(farH.w, 1e-6f)) - (nearH.xyz / max(nearH.w, 1e-6f)));
            float fluidCosFwd = max(dot(fluidRayDir, camFwd), 1e-4f);
            dNearEndCheck = min(viewZ, params.ZFar) / fluidCosFwd;
        }

        float4 accum = 0.0f;
        float totalW = 0.0f;
        float matchedVerseW = 0.0f;
        float depthSigma = max(viewZ * 0.04f, 0.35f);

        float4 fluidAccum = 0.0f;
        float fluidTotalW = 0.0f;
        float bestFluidHitW = 0.0f;
        float dFluidHit = 1e30f;

        // 2x2 depth + log-luminance bilateral upsample for Half-res fog/clouds/aerial perspective.
        [unroll]
        for (int dy = 0; dy <= 1; dy++)
        {
            [unroll]
            for (int dx = 0; dx <= 1; dx++)
            {
                int2 tap = clamp(minCoord + int2(dx, dy), int2(0, 0), maxHalf);
                float halfZ = marchDepthTex.Load(int3(tap, 0));
                bool halfIsSky = halfZ >= 49000.0f;
                float4 tapSample = SanitizeVolumetricRgba(marchTex.Load(int3(tap, 0)));
                float tapLum = dot(tapSample.rgb, float3(0.2126f, 0.7152f, 0.0722f));
                float dLogLum = abs(log2(1.0f + tapLum) - centerLogLum);

                float wX = (dx == 0) ? (1.0f - fracCoord.x) : fracCoord.x;
                float wY = (dy == 0) ? (1.0f - fracCoord.y) : fracCoord.y;
                float wSpatial = max(wX * wY, 0.02f);
                float wDepth = exp(-abs(viewZ - halfZ) / depthSigma);
                float wSky = (isSky == halfIsSky) ? 1.0f : 0.001f;
                float lumActive = max(centerLum, tapLum) > 0.25f ? 1.0f : 0.0f;
                float wLum = lerp(1.0f, exp(-dLogLum * dLogLum * 1.45f), lumActive);

                float wVerse = 1.0f;
                bool verseMatches = true;
                if (hasVerse)
                {
                    Texture2D<uint2> verseTex = ResourceDescriptorHeap[gRoot.VerseIdSrv];
                    uint2 basePx = uint2(tap) * params.MarchScale;
                    uint2 p00 = min(basePx + uint2(0u, 0u), maxFullPx);
                    uint2 p10 = min(basePx + uint2(1u, 0u), maxFullPx);
                    uint2 p01 = min(basePx + uint2(0u, 1u), maxFullPx);
                    uint2 p11 = min(basePx + uint2(1u, 1u), maxFullPx);

                    float d00 = depthTex.Load(int3(p00, 0));
                    float d10 = depthTex.Load(int3(p10, 0));
                    float d01 = depthTex.Load(int3(p01, 0));
                    float d11 = depthTex.Load(int3(p11, 0));
                    uint2 tapFullPx = p00;
                    float maxTapD = d00;
                    if (d10 > maxTapD) { maxTapD = d10; tapFullPx = p10; }
                    if (d01 > maxTapD) { maxTapD = d01; tapFullPx = p01; }
                    if (d11 > maxTapD) { maxTapD = d11; tapFullPx = p11; }

                    uint halfVid = verseTex.Load(int3(tapFullPx, 0)).x;
                    verseMatches = (halfVid == vid);
                    if (verseMatches)
                    {
                        matchedVerseW += wSpatial * wDepth * wSky;
                    }
                    else
                    {
                        wVerse = 0.001f;
                    }
                }

                float w = max(wSpatial * wDepth * wSky * wLum * wVerse, 1e-6f);

                accum += tapSample * w;
                totalW += w;

                if (hasFluid && verseMatches)
                {
                    Texture2D<float4> fluidScatterTex = ResourceDescriptorHeap[params.FluidScatterSrv];
                    Texture2D<float> fluidSpanTex = ResourceDescriptorHeap[params.FluidSpanSrv];
                    float4 fTap = SanitizeVolumetricRgba(fluidScatterTex.Load(int3(tap, 0)));
                    float fSpan = fluidSpanTex.Load(int3(tap, 0));
                    float wFluid = max(wSpatial * wDepth * wSky * wVerse, 1e-6f);
                    fluidAccum += fTap * wFluid;
                    fluidTotalW += wFluid;
                    if (isfinite(fSpan) && fSpan < 1e29f && fSpan < dNearEndCheck && (wDepth * wSky) > 0.05f && wFluid > bestFluidHitW)
                    {
                        bestFluidHitW = wFluid;
                        dFluidHit = fSpan;
                    }
                }
            }
        }

        float4 fogCloud;
        if (hasVerse && matchedVerseW <= 0.0f)
        {
            fogCloud = float4(0.0f, 0.0f, 0.0f, 1.0f);
        }
        else
        {
            fogCloud = totalW > 0.0f ? (accum / totalW) : float4(0.0f, 0.0f, 0.0f, 1.0f);
        }
        float3 L_fog = max(fogCloud.rgb, 0.0f);
        float T_fog = saturate(fogCloud.a);

        float4 fluidSample = float4(0.0f, 0.0f, 0.0f, 1.0f);
        bool hasFluidSample = false;
        if (hasFluid && !(hasVerse && matchedVerseW <= 0.0f) && bestFluidHitW > 0.0f && fluidTotalW > 0.0f)
        {
            fluidSample = SanitizeVolumetricRgba(fluidAccum / fluidTotalW);
            hasFluidSample = isfinite(dFluidHit) && (dFluidHit < 1e29f) && (dFluidHit < dNearEndCheck) && (fluidSample.a < 0.9999f || any(fluidSample.rgb > 1e-6f));
            if (!hasFluidSample)
            {
                fluidSample = float4(0.0f, 0.0f, 0.0f, 1.0f);
            }
        }

#if VOL_ENABLE_BRICKS
        // 1:1 full-resolution sparse brickmap fire/emitter composite (zero half-res blur, zero temporal smear),
        // split around dFluidHit when SparseFluidPass has a valid sample in front of viewZ.
        float3 L_brick;
        float3 T_brick;
        MarchFullResBricks(cam, ndc, camFwd, viewZ, hasFluidSample, dFluidHit, fluidSample, params, L_brick, T_brick);

        float brickT = saturate((T_brick.x + T_brick.y + T_brick.z) * (1.0f / 3.0f));
        L_eff = max(L_brick, 0.0f) + L_fog * brickT;
        T_eff = brickT * T_fog;
#else
        if (hasFluidSample)
        {
            float fluidT = saturate(fluidSample.a);
            L_eff = max(fluidSample.rgb, 0.0f) + L_fog * fluidT;
            T_eff = fluidT * T_fog;
        }
        else
        {
            L_eff = L_fog;
            T_eff = T_fog;
        }
#endif
    }

    if (hasVerseEnv)
    {
        StructuredBuffer<VerseEnvironmentGpu> envs = ResourceDescriptorHeap[gRoot.VerseEnvSrv];
        VerseEnvironmentGpu env = envs[min(vid, 31u)];
        L_eff *= env.FogTint;
        T_eff = pow(max(T_eff, 1e-4f), max(env.FogDensityScale, 0.0f));
        if (env.FogEmissionBoost > 0.0f)
        {
            float distFactor = 1.0f - exp(-max(viewZ, 0.0f) * env.FogEmissionBoost);
            L_eff += env.FogEmissionColor * distFactor;
        }
    }

    L_eff = SanitizeFp16Rgb(L_eff);
    T_eff = isfinite(T_eff) ? saturate(T_eff) : 1.0f;

    float4 hdr;
    if (gRoot.SrcHdrSrv != INVALID_VOL_SRV)
    {
        Texture2D<float4> srcHdrTex = ResourceDescriptorHeap[gRoot.SrcHdrSrv];
        hdr = srcHdrTex.Load(int3(dtid.xy, 0));
    }
    else
    {
        hdr = hdrTex[dtid.xy];
    }
    hdr.rgb = SanitizeFp16Rgb(SanitizeFp16Rgb(hdr.rgb) * T_eff + L_eff);
    hdrTex[dtid.xy] = hdr;
}
