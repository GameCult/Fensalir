// SM 6.6 Bindless SVGF Spatiotemporal A-Trous Denoiser for ReSTIR DI
// Entry points: TemporalAccumulate, ATrousFilter, ReModulateAndComposite
// Root constants: 4 DWORDs { ParamsSrv, SrcSrv, DstUav, StepSize }

static const uint INVALID_BINDLESS = 0xFFFFFFFFu;
static const float DEPTH_REJECT_REL = 0.05f;
static const float NORMAL_REJECT_DOT = 0.90f;
static const float MAX_HISTORY_LEN = 16.0f;
static const float MIN_TEMPORAL_ALPHA = 0.08f;

struct DenoiseRootConstants
{
    uint ParamsSrv;
    uint SrcSrv;
    uint DstUav;
    uint StepSize;
};

ConstantBuffer<DenoiseRootConstants> gRoot : register(b0);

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

struct RestirDenoiseParamsGpu
{
    uint DepthSrv;
    uint NormalRoughnessSrv;
    uint AlbedoMetallicSrv;
    uint VelocitySrv;

    uint PrevDepthSrv;
    uint PrevDepthUav;
    uint PrevNormalSrv;
    uint PrevNormalUav;

    uint PrevHistorySrv;
    uint CurrHistoryUav;
    uint PrevMomentsSrv;
    uint CurrMomentsUav;

    uint Width;
    uint Height;
    uint HasHistory;
    uint DemodulateEnabled;

    float ZNear;
    float ZFar;
    uint FrameCameraSrv;
    uint CurrNormalSrv;

    uint FullWidth;
    uint FullHeight;
    uint Scale;
    uint CurrDepthSrv;
};

uint2 DenoiseToFullPx(uint2 px, RestirDenoiseParamsGpu p)
{
    uint scale = max(p.Scale, 1u);
    uint2 maxFull = uint2(max(p.FullWidth, 1u) - 1u, max(p.FullHeight, 1u) - 1u);
    return min(px * scale, maxFull);
}

float3 ReconstructWorldPos(float2 uv, float rawDepth, float2 jitterNdc, row_major float4x4 invViewProj)
{
    float2 ndcPixel = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);
    float4 ndc = float4(ndcPixel - jitterNdc, rawDepth, 1.0f);
    float4 world = mul(ndc, invViewProj);
    return world.xyz / max(world.w, 1e-6f);
}

float LinearizeReverseZ(float rawDepth, float zNear, float zFar)
{
    float denom = zNear + rawDepth * (zFar - zNear);
    return (zNear * zFar) / max(denom, 1e-6f);
}

float Luminance(float3 rgb)
{
    return max(dot(rgb, float3(0.2126f, 0.7152f, 0.0722f)), 0.0f);
}

float3 SanitizeRgb(float3 v)
{
    return all(isfinite(v)) ? clamp(v, 0.0f, 65504.0f) : float3(0.0f, 0.0f, 0.0f);
}

float SafeLumaForMoment2(float luma)
{
    return (isfinite(luma) && luma > 0.0f) ? min(luma, 250.0f) : 0.0f;
}

// ============================================================================
// Entry Point 1: TemporalAccumulate
//   gRoot.SrcSrv = rawTex SRV (demodulated direct irradiance from RestirDiPass)
//   gRoot.DstUav = pingPongTex[0] UAV (.rgb = accum irradiance, .a = variance)
// ============================================================================

[numthreads(8, 8, 1)]
void TemporalAccumulate(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    StructuredBuffer<RestirDenoiseParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    RestirDenoiseParamsGpu p = paramsBuf[0];

    uint2 px = dispatchThreadId.xy;
    if (px.x >= p.Width || px.y >= p.Height)
    {
        return;
    }

    uint2 fullPx = DenoiseToFullPx(px, p);
    Texture2D<float> depthTex = ResourceDescriptorHeap[p.DepthSrv];
    Texture2D<float4> normRoughTex = ResourceDescriptorHeap[p.NormalRoughnessSrv];
    RWTexture2D<float> prevDepthOut = ResourceDescriptorHeap[p.PrevDepthUav];
    RWTexture2D<float4> prevNormOut = ResourceDescriptorHeap[p.PrevNormalUav];
    RWTexture2D<float4> currHistOut = ResourceDescriptorHeap[p.CurrHistoryUav];
    RWTexture2D<float2> currMomOut = ResourceDescriptorHeap[p.CurrMomentsUav];
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.DstUav];

    float rawDepth = depthTex.Load(int3(fullPx, 0));
    float4 nr = normRoughTex.Load(int3(fullPx, 0));

    // Snapshot current depth & normal for next frame's temporal rejection.
    prevDepthOut[px] = isfinite(rawDepth) ? rawDepth : 0.0f;
    prevNormOut[px] = all(isfinite(nr)) ? nr : float4(0.0f, 0.0f, 0.0f, 0.0f);

    float nLen2 = dot(nr.xyz, nr.xyz);
    if (!isfinite(rawDepth) || rawDepth <= 1e-6f || !all(isfinite(nr.xyz)) || nLen2 < 1e-6f)
    {
        currHistOut[px] = float4(0.0f, 0.0f, 0.0f, 0.0f);
        currMomOut[px] = float2(0.0f, 0.0f);
        outTex[px] = float4(0.0f, 0.0f, 0.0f, 0.0f);
        return;
    }

    float3 N = nr.xyz * rsqrt(nLen2);
    float linearZ = LinearizeReverseZ(rawDepth, p.ZNear, p.ZFar);

    Texture2D<float4> rawTex = ResourceDescriptorHeap[gRoot.SrcSrv];
    float3 rawRgb = SanitizeRgb(rawTex.Load(int3(px, 0)).rgb);
    float rawLuma = Luminance(rawRgb);
    float safeLuma = SafeLumaForMoment2(rawLuma);

    float3 accumRgb = rawRgb;
    float histLen = 1.0f;
    float m1 = rawLuma;
    float m2 = safeLuma * safeLuma;

    // 3x3 bilateral neighborhood statistics for anti-smear history clamping
    // and fresh/disoccluded variance estimation (computed once).
    float sumW = 1.0f;
    float3 sumRgb = rawRgb;
    float3 sumRgb2 = rawRgb * rawRgb;
    float sumM1 = rawLuma;
    float sumM2 = safeLuma * safeLuma;
    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0)
            {
                continue;
            }
            int2 q = int2(px) + int2(dx, dy);
            if (q.x < 0 || q.x >= int(p.Width) || q.y < 0 || q.y >= int(p.Height))
            {
                continue;
            }
            uint2 qFull = DenoiseToFullPx(uint2(q), p);
            float qRawDepth = depthTex.Load(int3(qFull, 0));
            if (!isfinite(qRawDepth) || qRawDepth <= 1e-6f)
            {
                continue;
            }
            float qZ = LinearizeReverseZ(qRawDepth, p.ZNear, p.ZFar);
            float4 qNr = normRoughTex.Load(int3(qFull, 0));
            float qNLen2 = dot(qNr.xyz, qNr.xyz);
            if (!all(isfinite(qNr.xyz)) || qNLen2 < 1e-6f)
            {
                continue;
            }
            float3 qN = qNr.xyz * rsqrt(qNLen2);
            float nDot = dot(N, qN);
            float wN = nDot > 0.0f ? pow(nDot, 32.0f) : 0.0f;
            float wZ = exp(-abs(linearZ - qZ) / max(linearZ * 0.05f, 0.05f));
            float w = wN * wZ;
            if (w > 1e-4f)
            {
                float3 qRgb = SanitizeRgb(rawTex.Load(int3(q, 0)).rgb);
                float qLuma = Luminance(qRgb);
                float safeQLuma = SafeLumaForMoment2(qLuma);
                sumW += w;
                sumRgb += w * qRgb;
                sumRgb2 += w * (qRgb * qRgb);
                sumM1 += w * qLuma;
                sumM2 += w * safeQLuma * safeQLuma;
            }
        }
    }
    float invW = 1.0f / max(sumW, 1e-5f);
    float3 muRgb = sumRgb * invW;
    float3 varRgb = max(sumRgb2 * invW - muRgb * muRgb, float3(0.0f, 0.0f, 0.0f));
    float3 sigmaRgb = sqrt(varRgb);
    float sM1 = sumM1 * invW;
    float sM2 = sumM2 * invW;
    float spatialVar = max(0.0f, sM2 - sM1 * sM1);

    if (p.HasHistory != 0u)
    {
        Texture2D<float2> velTex = ResourceDescriptorHeap[p.VelocitySrv];
        float2 size = float2(float(p.Width), float(p.Height));
        float2 fullSize = float2(float(p.FullWidth), float(p.FullHeight));
        float2 uv = (float2(fullPx) + 0.5f) / fullSize;
        float2 velocity = velTex.Load(int3(fullPx, 0));
        float2 prevUv = uv - velocity;

        if (all(isfinite(velocity)) && prevUv.x >= 0.0f && prevUv.x < 1.0f && prevUv.y >= 0.0f && prevUv.y < 1.0f)
        {
            // 2x2 bilateral bilinear temporal reprojection aligned to TraceToFullPx (exact identity at velocity=0).
            float2 prevPos = (prevUv * fullSize - 0.5f) / float(max(p.Scale, 1u));
            float2 p0f = floor(prevPos);
            float2 f = prevPos - p0f;
            int2 p0 = int2(p0f);

            float bWeights[4] = {
                (1.0f - f.x) * (1.0f - f.y),
                f.x * (1.0f - f.y),
                (1.0f - f.x) * f.y,
                f.x * f.y
            };
            int2 offsets[4] = {
                int2(0, 0),
                int2(1, 0),
                int2(0, 1),
                int2(1, 1)
            };

            Texture2D<float> prevDepthTex = ResourceDescriptorHeap[p.PrevDepthSrv];
            Texture2D<float4> prevNormTex = ResourceDescriptorHeap[p.PrevNormalSrv];
            Texture2D<float4> prevHistTex = ResourceDescriptorHeap[p.PrevHistorySrv];
            Texture2D<float2> prevMomTex = ResourceDescriptorHeap[p.PrevMomentsSrv];

            float wSum = 0.0f;
            float3 histRgbSum = float3(0.0f, 0.0f, 0.0f);
            float histLenSum = 0.0f;
            float2 momSum = float2(0.0f, 0.0f);

            [unroll]
            for (int t = 0; t < 4; t++)
            {
                int2 tapPx = p0 + offsets[t];
                if (tapPx.x < 0 || tapPx.x >= int(p.Width) || tapPx.y < 0 || tapPx.y >= int(p.Height))
                {
                    continue;
                }

                float bw = bWeights[t];
                if (bw <= 1e-5f)
                {
                    continue;
                }

                float prevRawDepth = prevDepthTex.Load(int3(tapPx, 0));
                float3 prevN = prevNormTex.Load(int3(tapPx, 0)).xyz;
                float prevNLen2 = dot(prevN, prevN);
                if (!isfinite(prevRawDepth) || prevRawDepth <= 1e-6f || !all(isfinite(prevN)) || prevNLen2 <= 1e-6f)
                {
                    continue;
                }

                float prevLinearZ = LinearizeReverseZ(prevRawDepth, p.ZNear, p.ZFar);
                prevN *= rsqrt(prevNLen2);

                bool depthOk = abs(linearZ - prevLinearZ) / max(linearZ, 0.1f) <= DEPTH_REJECT_REL;
                bool normalOk = dot(N, prevN) >= NORMAL_REJECT_DOT;
                if (!depthOk || !normalOk)
                {
                    continue;
                }

                float4 tapHist = prevHistTex.Load(int3(tapPx, 0));
                float2 tapMom = prevMomTex.Load(int3(tapPx, 0));
                if (tapHist.a > 0.0f && all(isfinite(tapHist.rgb)) && all(isfinite(tapMom)))
                {
                    wSum += bw;
                    histRgbSum += bw * SanitizeRgb(tapHist.rgb);
                    histLenSum += bw * tapHist.a;
                    momSum += bw * max(tapMom, float2(0.0f, 0.0f));
                }
            }

            if (wSum > 0.01f)
            {
                float invWSum = 1.0f / wSum;
                float3 prevHistRgb = histRgbSum * invWSum;
                float prevHistLen = histLenSum * invWSum;
                float2 prevMom = momSum * invWSum;

                float motionPx = length(velocity * size);
                float kClamp = lerp(3.0f, 2.0f, saturate(motionPx / 6.0f));
                float3 clampMin = max(muRgb - kClamp * sigmaRgb, float3(0.0f, 0.0f, 0.0f));
                float3 clampMax = muRgb + kClamp * sigmaRgb;
                float3 clampedPrevRgb = clamp(prevHistRgb, clampMin, clampMax);

                float clampDelta = length(clampedPrevRgb - prevHistRgb) / max(length(prevHistRgb), 0.05f);
                float clampedM1 = clamp(prevMom.x, Luminance(clampMin), Luminance(clampMax));
                float clampedM2 = clamp(max(prevMom.y, clampedM1 * clampedM1), 0.0f, 65504.0f);

                float minAlpha = lerp(MIN_TEMPORAL_ALPHA, 0.22f, saturate(motionPx / 12.0f));
                histLen = min(prevHistLen + 1.0f, MAX_HISTORY_LEN);
                if (clampDelta > 0.25f)
                {
                    histLen = min(histLen, lerp(MAX_HISTORY_LEN, 4.0f, saturate(clampDelta)));
                }
                float alpha = max(minAlpha, 1.0f / histLen);

                accumRgb = lerp(clampedPrevRgb, rawRgb, alpha);
                m1 = lerp(clampedM1, rawLuma, alpha);
                m2 = lerp(clampedM2, safeLuma * safeLuma, alpha);
            }
        }
    }

    float variance = max(0.0f, m2 - m1 * m1);

    // Boost variance with the 3x3 bilateral spatial estimate on fresh/disoccluded pixels
    // so edge-stopping A-Trous filtering works cleanly from frame 1.
    if (histLen < 4.0f)
    {
        float blend = saturate((4.0f - histLen) / 3.0f);
        variance = max(variance, spatialVar * blend);
    }

    float3 safeAccum = SanitizeRgb(accumRgb);
    float safeM1 = (isfinite(m1) && m1 > 0.0f) ? min(m1, 65504.0f) : 0.0f;
    float safeM2 = (isfinite(m2) && m2 > 0.0f) ? min(m2, 65504.0f) : 0.0f;
    float safeVar = (isfinite(variance) && variance > 0.0f) ? min(variance, 65504.0f) : 0.0f;

    currHistOut[px] = float4(safeAccum, histLen);
    currMomOut[px] = float2(safeM1, safeM2);
    outTex[px] = float4(safeAccum, safeVar);
}

// ============================================================================
// Entry Point 2: ATrousFilter (3x3 binomial/tent wavelet, called with StepSize = 1, 2, 4, 8)
//   gRoot.SrcSrv   = pingPongTex[src] SRV
//   gRoot.DstUav   = pingPongTex[dst] UAV
//   gRoot.StepSize = wavelet step stride (1, 2, 4, 8)
// ============================================================================

static const float kATrousWeights[3] = { 0.25f, 0.5f, 0.25f };

[numthreads(8, 8, 1)]
void ATrousFilter(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    StructuredBuffer<RestirDenoiseParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    RestirDenoiseParamsGpu p = paramsBuf[0];

    uint2 px = dispatchThreadId.xy;
    if (px.x >= p.Width || px.y >= p.Height)
    {
        return;
    }

    Texture2D<float> depthTex = ResourceDescriptorHeap[p.CurrDepthSrv];
    Texture2D<float4> normRoughTex = ResourceDescriptorHeap[p.CurrNormalSrv];
    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.SrcSrv];
    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.DstUav];

    float rawDepth = depthTex.Load(int3(px, 0));
    float4 nr = normRoughTex.Load(int3(px, 0));
    float nLen2 = dot(nr.xyz, nr.xyz);
    if (!isfinite(rawDepth) || rawDepth <= 1e-6f || !all(isfinite(nr.xyz)) || nLen2 < 1e-6f)
    {
        dstTex[px] = float4(0.0f, 0.0f, 0.0f, 0.0f);
        return;
    }

    float3 nCenter = nr.xyz * rsqrt(nLen2);
    float zCenter = LinearizeReverseZ(rawDepth, p.ZNear, p.ZFar);
    float4 centerVal = srcTex.Load(int3(px, 0));
    float3 rgbCenter = SanitizeRgb(centerVal.rgb);
    float lumaCenter = Luminance(rgbCenter);

    int2 maxPx = int2(int(p.Width) - 1, int(p.Height) - 1);
    int step = int(max(gRoot.StepSize, 1u));

    // Standard SVGF 2017 min-slope screen-space depth gradient (0 mat4x4 multiplies in loop).
    // Guard against sky neighbors and clamp slope so 1px thin bars never bleed across depth silhouettes.
    float rawL = depthTex.Load(int3(clamp(int2(px) + int2(-1, 0), int2(0, 0), maxPx), 0));
    float rawR = depthTex.Load(int3(clamp(int2(px) + int2( 1, 0), int2(0, 0), maxPx), 0));
    float rawU = depthTex.Load(int3(clamp(int2(px) + int2( 0,-1), int2(0, 0), maxPx), 0));
    float rawD = depthTex.Load(int3(clamp(int2(px) + int2( 0, 1), int2(0, 0), maxPx), 0));
    bool validL = isfinite(rawL) && rawL > 1e-6f;
    bool validR = isfinite(rawR) && rawR > 1e-6f;
    bool validU = isfinite(rawU) && rawU > 1e-6f;
    bool validD = isfinite(rawD) && rawD > 1e-6f;
    float dzDx = 0.0f;
    if (validL && validR)
    {
        float zL = LinearizeReverseZ(rawL, p.ZNear, p.ZFar);
        float zR = LinearizeReverseZ(rawR, p.ZNear, p.ZFar);
        dzDx = (abs(zR - zCenter) < abs(zCenter - zL)) ? (zR - zCenter) : (zCenter - zL);
    }
    else if (validR)
    {
        dzDx = LinearizeReverseZ(rawR, p.ZNear, p.ZFar) - zCenter;
    }
    else if (validL)
    {
        dzDx = zCenter - LinearizeReverseZ(rawL, p.ZNear, p.ZFar);
    }
    float dzDy = 0.0f;
    if (validU && validD)
    {
        float zU = LinearizeReverseZ(rawU, p.ZNear, p.ZFar);
        float zD = LinearizeReverseZ(rawD, p.ZNear, p.ZFar);
        dzDy = (abs(zD - zCenter) < abs(zCenter - zU)) ? (zD - zCenter) : (zCenter - zU);
    }
    else if (validD)
    {
        dzDy = LinearizeReverseZ(rawD, p.ZNear, p.ZFar) - zCenter;
    }
    else if (validU)
    {
        dzDy = zCenter - LinearizeReverseZ(rawU, p.ZNear, p.ZFar);
    }
    float maxSlope = max(zCenter * 0.05f, 0.05f);
    dzDx = clamp(dzDx, -maxSlope, maxSlope);
    dzDy = clamp(dzDy, -maxSlope, maxSlope);

    // 3x3 Gaussian pre-filter of variance only on pass 0 (step == 1);
    // passes 2, 4, 8 already carry spatially filtered variance in centerVal.a.
    float varCenter = max(centerVal.a, 0.0f);
    if (step == 1)
    {
        float varSum = 0.0f;
        float varWSum = 0.0f;
        static const float kGauss[3] = { 0.25f, 0.5f, 0.25f };
        [unroll]
        for (int gy = -1; gy <= 1; gy++)
        {
            [unroll]
            for (int gx = -1; gx <= 1; gx++)
            {
                int2 q = clamp(int2(px) + int2(gx, gy), int2(0, 0), maxPx);
                float gw = kGauss[gx + 1] * kGauss[gy + 1];
                float qVar = srcTex.Load(int3(q, 0)).a;
                if (isfinite(qVar) && qVar >= 0.0f)
                {
                    varSum += gw * qVar;
                    varWSum += gw;
                }
            }
        }
        varCenter = (varWSum > 1e-6f) ? (varSum / varWSum) : varCenter;
    }

    float sigmaLuma = max(4.0f * sqrt(max(varCenter, 1e-5f)) + 1e-4f, 1e-4f);
    float stepF = float(step);
    float baseSigmaZ = zCenter * 0.015f * stepF;

    float3 sumRgb = float3(0.0f, 0.0f, 0.0f);
    float sumVar = 0.0f;
    float sumW = 0.0f;

    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            int2 q = int2(px) + int2(dx, dy) * step;
            if (q.x < 0 || q.x >= int(p.Width) || q.y < 0 || q.y >= int(p.Height))
            {
                continue;
            }

            float kW = kATrousWeights[dx + 1] * kATrousWeights[dy + 1];
            if (dx == 0 && dy == 0)
            {
                sumRgb += rgbCenter * kW;
                sumVar += kW * kW * max(centerVal.a, 0.0f);
                sumW += kW;
                continue;
            }

            float qRawDepth = depthTex.Load(int3(q, 0));
            if (!isfinite(qRawDepth) || qRawDepth <= 1e-6f)
            {
                continue;
            }
            float qZ = LinearizeReverseZ(qRawDepth, p.ZNear, p.ZFar);
            float4 qNr = normRoughTex.Load(int3(q, 0));
            float qNLen2 = dot(qNr.xyz, qNr.xyz);
            if (!all(isfinite(qNr.xyz)) || qNLen2 < 1e-6f)
            {
                continue;
            }
            float3 qN = qNr.xyz * rsqrt(qNLen2);

            float4 qVal = srcTex.Load(int3(q, 0));
            float3 qRgb = SanitizeRgb(qVal.rgb);
            float qLuma = Luminance(qRgb);

            float nDot = dot(nCenter, qN);
            float wN = nDot > 0.0f ? pow(nDot, 64.0f) : 0.0f;
            float dzStep = (dzDx * float(dx) + dzDy * float(dy)) * stepF;
            float expectedZ = zCenter + dzStep;
            float planeErr = abs(qZ - expectedZ);
            float wZ = exp(-planeErr / max(baseSigmaZ + abs(dzStep) * 0.5f, 0.015f));
            float wL = exp(-abs(lumaCenter - qLuma) / sigmaLuma);
            float w = kW * wN * wZ * wL;
            if (w > 1e-6f)
            {
                sumRgb += qRgb * w;
                float qVar = (isfinite(qVal.a) && qVal.a >= 0.0f) ? qVal.a : 0.0f;
                sumVar += w * w * qVar;
                sumW += w;
            }
        }
    }

    float3 filteredRgb = rgbCenter;
    float filteredVar = max(centerVal.a, 0.0f);
    if (sumW > 1e-6f)
    {
        float invW = 1.0f / sumW;
        filteredRgb = sumRgb * invW;
        filteredVar = sumVar * invW * invW;
    }

    filteredRgb = SanitizeRgb(filteredRgb);
    filteredVar = (isfinite(filteredVar) && filteredVar > 0.0f) ? min(filteredVar, 65504.0f) : 0.0f;
    dstTex[px] = float4(filteredRgb, filteredVar);

    // Standard SVGF 2017: feed back the 1st A-Trous pass (step == 1) into temporal history
    // so disoccluded regions converge in 1-2 frames instead of staying noisy for 16 frames.
    if (step == 1)
    {
        RWTexture2D<float4> currHistOut = ResourceDescriptorHeap[p.CurrHistoryUav];
        float prevHistLen = currHistOut[px].a;
        currHistOut[px] = float4(filteredRgb, prevHistLen);
    }
}

// ============================================================================
// Entry Point 3: ReModulateAndComposite
//   gRoot.SrcSrv = final filtered irradiance SRV (pingPongTex[0])
//   gRoot.DstUav = PbrMeshPass.HdrColorUav
// ============================================================================

[numthreads(8, 8, 1)]
void ReModulateAndComposite(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    StructuredBuffer<RestirDenoiseParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    RestirDenoiseParamsGpu p = paramsBuf[0];

    uint2 px = dispatchThreadId.xy;
    if (px.x >= p.FullWidth || px.y >= p.FullHeight)
    {
        return;
    }

    Texture2D<float> depthTex = ResourceDescriptorHeap[p.DepthSrv];
    float rawDepth = depthTex.Load(int3(px, 0));
    if (!isfinite(rawDepth) || rawDepth <= 1e-6f)
    {
        return;
    }

    Texture2D<float4> normRoughTex = ResourceDescriptorHeap[p.NormalRoughnessSrv];
    float3 fullNRaw = normRoughTex.Load(int3(px, 0)).xyz;
    float fullNLen2 = dot(fullNRaw, fullNRaw);
    if (!all(isfinite(fullNRaw)) || fullNLen2 < 1e-6f)
    {
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.SrcSrv];
    float3 filteredRgb;
    if (p.Scale <= 1u)
    {
        filteredRgb = SanitizeRgb(srcTex.Load(int3(px, 0)).rgb);
    }
    else
    {
        float3 fullN = fullNRaw * rsqrt(fullNLen2);
        float fullZ = LinearizeReverseZ(rawDepth, p.ZNear, p.ZFar);

        Texture2D<float> halfDepthTex = ResourceDescriptorHeap[p.CurrDepthSrv];
        Texture2D<float4> halfNormTex = ResourceDescriptorHeap[p.CurrNormalSrv];

        float scaleF = float(p.Scale);
        float2 halfPos = float2(px) / scaleF;
        float2 h0f = floor(halfPos);
        float2 f = halfPos - h0f;
        int2 h0 = int2(h0f);
        int2 maxHalf = int2(int(p.Width) - 1, int(p.Height) - 1);

        float bWeights[4] = {
            (1.0f - f.x) * (1.0f - f.y),
            f.x * (1.0f - f.y),
            (1.0f - f.x) * f.y,
            f.x * f.y
        };
        int2 offsets[4] = {
            int2(0, 0),
            int2(1, 0),
            int2(0, 1),
            int2(1, 1)
        };

        float3 rgbSum = float3(0.0f, 0.0f, 0.0f);
        float wSum = 0.0f;
        float bestGeomW = -1.0f;
        float3 bestRgb = float3(0.0f, 0.0f, 0.0f);
        float invSigmaZ = 1.0f / max(fullZ * 0.04f, 0.04f);

        [unroll]
        for (int t = 0; t < 4; t++)
        {
            int2 tapPx = clamp(h0 + offsets[t], int2(0, 0), maxHalf);
            float tapRawDepth = halfDepthTex.Load(int3(tapPx, 0));
            float3 tapNRaw = halfNormTex.Load(int3(tapPx, 0)).xyz;
            float tapNLen2 = dot(tapNRaw, tapNRaw);
            if (!isfinite(tapRawDepth) || tapRawDepth <= 1e-6f || !all(isfinite(tapNRaw)) || tapNLen2 < 1e-6f)
            {
                continue;
            }

            float tapZ = LinearizeReverseZ(tapRawDepth, p.ZNear, p.ZFar);
            float3 tapN = tapNRaw * rsqrt(tapNLen2);
            float3 tapRgb = SanitizeRgb(srcTex.Load(int3(tapPx, 0)).rgb);

            float wZ = exp(-abs(fullZ - tapZ) * invSigmaZ);
            float nDot = dot(fullN, tapN);
            float wN = nDot > 0.0f ? pow(nDot, 32.0f) : 0.0f;
            float geomW = wZ * wN;
            if (geomW > bestGeomW)
            {
                bestGeomW = geomW;
                bestRgb = tapRgb;
            }

            float w = bWeights[t] * geomW;
            rgbSum += tapRgb * w;
            wSum += w;
        }

        filteredRgb = (wSum > 1e-5f) ? (rgbSum / wSum) : bestRgb;
    }

    float3 directRgb = filteredRgb;
    if (p.DemodulateEnabled != 0u)
    {
        Texture2D<float4> albMetTex = ResourceDescriptorHeap[p.AlbedoMetallicSrv];
        float4 am = albMetTex.Load(int3(px, 0));
        float3 albedo = am.rgb;
        float metallic = saturate(am.a);
        float3 remodFactor = max(lerp(albedo, float3(1.0f, 1.0f, 1.0f), metallic), float3(0.05f, 0.05f, 0.05f));
        directRgb = filteredRgb * remodFactor;
    }

    if (all(isfinite(directRgb)))
    {
        RWTexture2D<float4> hdrUav = ResourceDescriptorHeap[gRoot.DstUav];
        float4 prev = hdrUav[px];
        float3 sumRgb = prev.rgb + directRgb;
        float3 safeRgb = all(isfinite(sumRgb)) ? clamp(sumRgb, 0.0f, 65504.0f) : float3(0.0f, 0.0f, 0.0f);
        hdrUav[px] = float4(safeRgb, prev.a);
    }
}
