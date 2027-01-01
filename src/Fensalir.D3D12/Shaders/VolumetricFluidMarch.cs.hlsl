// Standalone SM 6.6 Sparse Bricked 3D Eulerian Fluid Raymarcher (Cut 4b — Stage 1 of 2).
// Marches at MarchWidth x MarchHeight into R16G16B16A16_Float FluidScatter (L_fluid, T_fluid)
// and R32_Float FluidSpan (first-hit ray distance dFluidFirstHit) so VolumetricMarch.cs.hlsl
// stays lean for D3D12 GBV instrumentation and composites fluid in exact depth order.

#include "VolumetricCommon.hlsl"
#include "FluidCommon.hlsl"

struct FluidMarchRootConstants
{
    uint VolParamsSrv;
    uint FrameCameraSrv;
    uint FluidParamsSrv;
    uint FluidBrickMetaSrv;
    uint FluidScalarAtlasSrv;
    uint FluidMacroMaskSrv;
    uint FluidIndirSrv0;
    uint FluidIndirSrv1;
    uint FluidIndirSrv2;
    uint FluidIndirSrv3;
    uint OutFluidScatterUav;
    uint OutFluidSpanUav;
};

ConstantBuffer<FluidMarchRootConstants> gRoot : register(b0);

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

float ReconstructViewZ(float2 ndc, float rawDepth, PbrFrameCameraGpu cam, float3 camFwd)
{
    float4 worldH = mul(float4(ndc, rawDepth, 1.0f), cam.InvViewProjUnjittered);
    float3 worldPos = worldH.xyz / max(worldH.w, 1e-6f);
    return dot(worldPos - cam.CameraPos, camFwd);
}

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
            gRoot.FluidIndirSrv0, gRoot.FluidIndirSrv1, gRoot.FluidIndirSrv2, gRoot.FluidIndirSrv3);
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
            gRoot.FluidIndirSrv0, gRoot.FluidIndirSrv1, gRoot.FluidIndirSrv2, gRoot.FluidIndirSrv3);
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
    float3 worldP,
    float3 sunDir,
    float baseDx,
    float extScale,
    int shadowSteps)
{
    float tau = 0.0f;
    float stepBase = max(0.5f, baseDx * 2.2f);
    float dist = stepBase * 0.65f;
    [loop]
    for (int s = 0; s < shadowSteps; s++)
    {
        float span = stepBase * exp2(float(s));
        float3 shP = worldP + sunDir * (dist + 0.5f * span);
        if (all(shP >= fp.FluidAabbMin.xyz) && all(shP <= fp.FluidAabbMax.xyz))
        {
            float2 sd = SampleSparseSootDust(fp, brickMetas, scalarAtlas, macroMaskTex, fluidSamp, shP);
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

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    StructuredBuffer<VolumetricFrameParams> paramsBuf = ResourceDescriptorHeap[gRoot.VolParamsSrv];
    VolumetricFrameParams params = paramsBuf[0];

    if (dtid.x >= params.MarchWidth || dtid.y >= params.MarchHeight)
    {
        return;
    }

    RWTexture2D<float4> outScatter = ResourceDescriptorHeap[gRoot.OutFluidScatterUav];
    RWTexture2D<float> outSpan = ResourceDescriptorHeap[gRoot.OutFluidSpanUav];

    if (gRoot.FluidParamsSrv == INVALID_VOL_SRV ||
        gRoot.FluidBrickMetaSrv == INVALID_VOL_SRV ||
        gRoot.FluidScalarAtlasSrv == INVALID_VOL_SRV ||
        gRoot.FluidMacroMaskSrv == INVALID_VOL_SRV ||
        gRoot.FluidIndirSrv0 == INVALID_VOL_SRV ||
        gRoot.FluidIndirSrv1 == INVALID_VOL_SRV ||
        gRoot.FluidIndirSrv2 == INVALID_VOL_SRV ||
        gRoot.FluidIndirSrv3 == INVALID_VOL_SRV)
    {
        outScatter[dtid.xy] = float4(0.0f, 0.0f, 0.0f, 1.0f);
        outSpan[dtid.xy] = 1e30f;
        return;
    }

    StructuredBuffer<FluidParams> fluidParamsBuf = ResourceDescriptorHeap[gRoot.FluidParamsSrv];
    FluidParams fp = fluidParamsBuf[0];
    if (fp.Counts0.x == 0u || fp.FluidAabbMin.w < 0.5f)
    {
        outScatter[dtid.xy] = float4(0.0f, 0.0f, 0.0f, 1.0f);
        outSpan[dtid.xy] = 1e30f;
        return;
    }

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];
    Texture2D<float> depthTex = ResourceDescriptorHeap[params.DepthSrv];

    uint scale = max(params.MarchScale, 1u);
    uint2 maxPx = uint2(max(params.ViewportWidth, 1u) - 1u, max(params.ViewportHeight, 1u) - 1u);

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

    float4 cTopNear = mul(float4(0.0f, 1.0f, 1.0f, 1.0f), cam.InvViewProjUnjittered);
    float4 cTopFar = mul(float4(0.0f, 1.0f, 0.0f, 1.0f), cam.InvViewProjUnjittered);
    float3 topRayDir = normalize((cTopFar.xyz / max(cTopFar.w, 1e-6f)) - (cTopNear.xyz / max(cTopNear.w, 1e-6f)));
    float tanHalfFovY = length(topRayDir - camFwd * dot(topRayDir, camFwd)) / max(dot(topRayDir, camFwd), 1e-4f);
    float pixelAngle = (2.0f * tanHalfFovY) / max(float(params.MarchHeight), 1.0f);

    bool isSky = rawDepth <= 0.0f;
    float viewZ = isSky ? 50000.0f : max(ReconstructViewZ(ndc, rawDepth, cam, camFwd), params.ZNear);
    float cosFwd = max(dot(rayDir, camFwd), 1e-4f);
    float invCos = 1.0f / cosFwd;
    float dNearStart = params.ZNear * invCos;
    float dNearEnd = min(viewZ, params.ZFar) * invCos;

    float3 worldOrigin = fp.WorldOriginAndTime.xyz;
    int3 macroDim = int3(fp.MacroDimAndFrame.xyz);
    float3 domainMin = max(fp.FluidAabbMin.xyz, worldOrigin);
    float3 domainMax = min(fp.FluidAabbMax.xyz, worldOrigin + float3(macroDim) * 32.0f);

    float dFluidEnter = 0.0f;
    float dFluidExit = 0.0f;
    if (!all(domainMax >= domainMin) || !RayAabbIntersect(cam.CameraPos, rayDir, domainMin, domainMax, dFluidEnter, dFluidExit))
    {
        outScatter[dtid.xy] = float4(0.0f, 0.0f, 0.0f, 1.0f);
        outSpan[dtid.xy] = 1e30f;
        return;
    }

    float tEnter = max(dFluidEnter, max(dNearStart, 0.35f));
    float tExit = min(dFluidExit, dNearEnd);
    if (tExit <= tEnter + 1e-4f)
    {
        outScatter[dtid.xy] = float4(0.0f, 0.0f, 0.0f, 1.0f);
        outSpan[dtid.xy] = 1e30f;
        return;
    }

    float jitter = SampleBlueNoise(dtid.xy, params.FrameIndex, params.BlueNoiseSrv);

    StructuredBuffer<FluidBrickMeta> brickMetas = ResourceDescriptorHeap[gRoot.FluidBrickMetaSrv];
    Texture3D<float4> scalarAtlas = ResourceDescriptorHeap[gRoot.FluidScalarAtlasSrv];
    Texture3D<uint> macroMaskTex = ResourceDescriptorHeap[gRoot.FluidMacroMaskSrv];
    uint sampIdx = (fp.LinearClampSampler != INVALID_VOL_SRV) ? fp.LinearClampSampler : params.ClampSamplerIdx;
    SamplerState fluidSamp = SamplerDescriptorHeap[sampIdx];

    float3 ro = cam.CameraPos;
    float3 invRd = float3(
        abs(rayDir.x) > 1e-6f ? 1.0f / rayDir.x : 1e30f,
        abs(rayDir.y) > 1e-6f ? 1.0f / rayDir.y : 1e30f,
        abs(rayDir.z) > 1e-6f ? 1.0f / rayDir.z : 1e30f);

    float3 sunDir = normalize(params.SunDir);
    float cosTheta = dot(rayDir, sunDir);
    float phase = lerp(FluidHgPhase(cosTheta, 0.62f), FluidHgPhase(cosTheta, -0.22f), 0.25f);
    float3 sunRad = params.SunColor * params.SunIntensity;
    float3 ambRad = float3(0.18f, 0.21f, 0.26f);
    float extScale = 1.0f;
    float tierStepScale = clamp(fp.DemFallbackAndJacobi.z, 0.5f, 2.0f);
    int shadowSteps = clamp(int(fp.DemFallbackAndJacobi.w + 0.5f), 2, 4);

    float3 pStart = ro + rayDir * (tEnter + 1e-4f);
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

    float3 L_fluid = float3(0.0f, 0.0f, 0.0f);
    float T_fluid = 1.0f;
    float dFluidFirstHit = 1e30f;
    bool hasFirstHit = false;

    float tCellEnter = tEnter;
    int totalSamples = 0;
    int emptySteps = 0;
    static const int MAX_TOTAL_SAMPLES = 256;
    static const int MAX_EMPTY_STEPS = 512;

    [loop]
    for (int ddaIter = 0;
         ddaIter < 216 && tCellEnter < tExit && T_fluid >= 0.025f &&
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
            while (t < tCellExit && T_fluid >= 0.025f &&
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
                    fp, brickMetas, scalarAtlas, fluidSamp, worldP, mask, sc, dustTint);
                if (!hitAnyBrick)
                {
                    float skipStep = min(emptyStep, tCellExit - t);
                    t += max(skipStep, dsStep);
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
                    if (!hasFirstHit)
                    {
                        dFluidFirstHit = tEval;
                        hasFirstHit = true;
                    }

                    float3 sootAlbedo = float3(0.085f, 0.085f, 0.095f);
                    float3 dustAlbedo = clamp(dustTint, 0.14f, 0.90f) * 0.78f;
                    float3 sigmaS = sigmaSoot * sootAlbedo + sigmaDust * dustAlbedo;

                    float tauSun = EvalFluidSunSelfShadow(
                        fp, brickMetas, scalarAtlas, macroMaskTex, fluidSamp,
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
                    emptySteps++;
                }

                t += dsStep;
            }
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

    if (any(isnan(L_fluid)) || any(isinf(L_fluid)))
    {
        L_fluid = float3(0.0f, 0.0f, 0.0f);
    }
    if (isnan(T_fluid) || isinf(T_fluid))
    {
        T_fluid = 1.0f;
    }
    if (!hasFirstHit || isnan(dFluidFirstHit) || isinf(dFluidFirstHit))
    {
        dFluidFirstHit = 1e30f;
    }

    outScatter[dtid.xy] = float4(clamp(L_fluid, 0.0f, 24.0f), saturate(T_fluid));
    outSpan[dtid.xy] = dFluidFirstHit;
}
