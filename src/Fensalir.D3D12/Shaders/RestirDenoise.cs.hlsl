// SM 6.6 Bindless SVGF Spatiotemporal A-Trous Denoiser for ReSTIR DI
// Entry points: TemporalAccumulate, ATrousFilter, ReModulateAndComposite
// Root constants: 4 DWORDs { ParamsSrv, SrcSrv, DstUav, StepSize }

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
    uint Pad0;
    uint Pad1;
};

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
    return (all(isfinite(v))) ? max(v, float3(0.0f, 0.0f, 0.0f)) : float3(0.0f, 0.0f, 0.0f);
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

    Texture2D<float> depthTex = ResourceDescriptorHeap[p.DepthSrv];
    Texture2D<float4> normRoughTex = ResourceDescriptorHeap[p.NormalRoughnessSrv];
    RWTexture2D<float> prevDepthOut = ResourceDescriptorHeap[p.PrevDepthUav];
    RWTexture2D<float4> prevNormOut = ResourceDescriptorHeap[p.PrevNormalUav];
    RWTexture2D<float4> currHistOut = ResourceDescriptorHeap[p.CurrHistoryUav];
    RWTexture2D<float2> currMomOut = ResourceDescriptorHeap[p.CurrMomentsUav];
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.DstUav];

    float rawDepth = depthTex.Load(int3(px, 0));
    float4 nr = normRoughTex.Load(int3(px, 0));

    // Snapshot current depth & normal for next frame's temporal rejection.
    prevDepthOut[px] = rawDepth;
    prevNormOut[px] = nr;

    float nLen2 = dot(nr.xyz, nr.xyz);
    if (rawDepth <= 1e-6f || nLen2 < 1e-6f)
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

    float3 accumRgb = rawRgb;
    float histLen = 1.0f;
    float m1 = rawLuma;
    float m2 = rawLuma * rawLuma;

    if (p.HasHistory != 0u)
    {
        Texture2D<float2> velTex = ResourceDescriptorHeap[p.VelocitySrv];
        float2 size = float2(float(p.Width), float(p.Height));
        float2 uv = (float2(px) + 0.5f) / size;
        float2 velocity = velTex.Load(int3(px, 0));
        float2 prevUv = uv - velocity;

        if (prevUv.x >= 0.0f && prevUv.x < 1.0f && prevUv.y >= 0.0f && prevUv.y < 1.0f)
        {
            int2 prevPx = clamp(int2(prevUv * size), int2(0, 0), int2(int(p.Width) - 1, int(p.Height) - 1));
            Texture2D<float> prevDepthTex = ResourceDescriptorHeap[p.PrevDepthSrv];
            Texture2D<float4> prevNormTex = ResourceDescriptorHeap[p.PrevNormalSrv];
            float prevRawDepth = prevDepthTex.Load(int3(prevPx, 0));
            float3 prevN = prevNormTex.Load(int3(prevPx, 0)).xyz;
            float prevNLen2 = dot(prevN, prevN);

            if (prevRawDepth > 1e-6f && prevNLen2 > 1e-6f)
            {
                float prevLinearZ = LinearizeReverseZ(prevRawDepth, p.ZNear, p.ZFar);
                prevN *= rsqrt(prevNLen2);

                bool depthOk = abs(linearZ - prevLinearZ) / max(linearZ, 0.1f) <= DEPTH_REJECT_REL;
                bool normalOk = dot(N, prevN) >= NORMAL_REJECT_DOT;
                if (depthOk && normalOk)
                {
                    Texture2D<float4> prevHistTex = ResourceDescriptorHeap[p.PrevHistorySrv];
                    Texture2D<float2> prevMomTex = ResourceDescriptorHeap[p.PrevMomentsSrv];
                    float4 prevHist = prevHistTex.Load(int3(prevPx, 0));
                    float2 prevMom = prevMomTex.Load(int3(prevPx, 0));
                    if (prevHist.a > 0.0f && all(isfinite(prevHist.rgb)) && all(isfinite(prevMom)))
                    {
                        histLen = min(prevHist.a + 1.0f, MAX_HISTORY_LEN);
                        float alpha = max(MIN_TEMPORAL_ALPHA, 1.0f / histLen);
                        accumRgb = lerp(SanitizeRgb(prevHist.rgb), rawRgb, alpha);
                        m1 = lerp(max(prevMom.x, 0.0f), rawLuma, alpha);
                        m2 = lerp(max(prevMom.y, 0.0f), rawLuma * rawLuma, alpha);
                    }
                }
            }
        }
    }

    float variance = max(0.0f, m2 - m1 * m1);

    // Boost variance with a 3x3 bilateral spatial estimate on fresh/disoccluded pixels
    // so edge-stopping A-Trous filtering works cleanly from frame 1.
    if (histLen < 4.0f)
    {
        float sumW = 1.0f;
        float sumM1 = rawLuma;
        float sumM2 = rawLuma * rawLuma;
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
                float qRawDepth = depthTex.Load(int3(q, 0));
                if (qRawDepth <= 1e-6f)
                {
                    continue;
                }
                float qZ = LinearizeReverseZ(qRawDepth, p.ZNear, p.ZFar);
                float4 qNr = normRoughTex.Load(int3(q, 0));
                float qNLen2 = dot(qNr.xyz, qNr.xyz);
                if (qNLen2 < 1e-6f)
                {
                    continue;
                }
                float3 qN = qNr.xyz * rsqrt(qNLen2);
                float wN = pow(max(dot(N, qN), 0.0f), 32.0f);
                float wZ = exp(-abs(linearZ - qZ) / max(linearZ * 0.05f, 0.05f));
                float w = wN * wZ;
                if (w > 1e-4f)
                {
                    float qLuma = Luminance(SanitizeRgb(rawTex.Load(int3(q, 0)).rgb));
                    sumW += w;
                    sumM1 += w * qLuma;
                    sumM2 += w * qLuma * qLuma;
                }
            }
        }
        float invW = 1.0f / max(sumW, 1e-5f);
        float sM1 = sumM1 * invW;
        float sM2 = sumM2 * invW;
        float spatialVar = max(0.0f, sM2 - sM1 * sM1);
        float blend = saturate((4.0f - histLen) / 3.0f);
        variance = max(variance, spatialVar * blend);
    }

    currHistOut[px] = float4(accumRgb, histLen);
    currMomOut[px] = float2(m1, m2);
    outTex[px] = float4(accumRgb, variance);
}

// ============================================================================
// Entry Point 2: ATrousFilter (5x5 B3-spline wavelet, called with StepSize = 1, 2, 4)
//   gRoot.SrcSrv   = pingPongTex[src] SRV
//   gRoot.DstUav   = pingPongTex[dst] UAV
//   gRoot.StepSize = wavelet step stride (1, 2, 4)
// ============================================================================

static const float kATrousWeights[5] = { 1.0f / 16.0f, 4.0f / 16.0f, 6.0f / 16.0f, 4.0f / 16.0f, 1.0f / 16.0f };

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

    Texture2D<float> depthTex = ResourceDescriptorHeap[p.DepthSrv];
    Texture2D<float4> normRoughTex = ResourceDescriptorHeap[p.NormalRoughnessSrv];
    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.SrcSrv];
    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.DstUav];

    float rawDepth = depthTex.Load(int3(px, 0));
    float4 nr = normRoughTex.Load(int3(px, 0));
    float nLen2 = dot(nr.xyz, nr.xyz);
    if (rawDepth <= 1e-6f || nLen2 < 1e-6f)
    {
        dstTex[px] = float4(0.0f, 0.0f, 0.0f, 0.0f);
        return;
    }

    float3 nCenter = nr.xyz * rsqrt(nLen2);
    float zCenter = LinearizeReverseZ(rawDepth, p.ZNear, p.ZFar);
    float4 centerVal = srcTex.Load(int3(px, 0));
    float3 rgbCenter = SanitizeRgb(centerVal.rgb);
    float lumaCenter = Luminance(rgbCenter);

    // 3x3 Gaussian pre-filter of variance for stable luminance edge-stopping weight.
    float varSum = 0.0f;
    float varWSum = 0.0f;
    static const float kGauss[3] = { 0.25f, 0.5f, 0.25f };
    [unroll]
    for (int gy = -1; gy <= 1; gy++)
    {
        [unroll]
        for (int gx = -1; gx <= 1; gx++)
        {
            int2 q = clamp(int2(px) + int2(gx, gy), int2(0, 0), int2(int(p.Width) - 1, int(p.Height) - 1));
            float gw = kGauss[gx + 1] * kGauss[gy + 1];
            float qVar = srcTex.Load(int3(q, 0)).a;
            if (isfinite(qVar) && qVar >= 0.0f)
            {
                varSum += gw * qVar;
                varWSum += gw;
            }
        }
    }
    float varCenter = (varWSum > 1e-6f) ? (varSum / varWSum) : max(centerVal.a, 0.0f);
    float sigmaLuma = max(4.0f * sqrt(max(varCenter, 1e-5f)) + 1e-4f, 1e-4f);
    float sigmaZ = max(zCenter * 0.02f * float(max(gRoot.StepSize, 1u)), 0.02f);

    float3 sumRgb = float3(0.0f, 0.0f, 0.0f);
    float sumVar = 0.0f;
    float sumW = 0.0f;
    int step = int(max(gRoot.StepSize, 1u));

    [unroll]
    for (int dy = -2; dy <= 2; dy++)
    {
        [unroll]
        for (int dx = -2; dx <= 2; dx++)
        {
            int2 q = int2(px) + int2(dx, dy) * step;
            if (q.x < 0 || q.x >= int(p.Width) || q.y < 0 || q.y >= int(p.Height))
            {
                continue;
            }

            float kW = kATrousWeights[dx + 2] * kATrousWeights[dy + 2];
            if (dx == 0 && dy == 0)
            {
                sumRgb += rgbCenter * kW;
                sumVar += kW * kW * max(centerVal.a, 0.0f);
                sumW += kW;
                continue;
            }

            float qRawDepth = depthTex.Load(int3(q, 0));
            if (qRawDepth <= 1e-6f)
            {
                continue;
            }
            float qZ = LinearizeReverseZ(qRawDepth, p.ZNear, p.ZFar);
            float4 qNr = normRoughTex.Load(int3(q, 0));
            float qNLen2 = dot(qNr.xyz, qNr.xyz);
            if (qNLen2 < 1e-6f)
            {
                continue;
            }
            float3 qN = qNr.xyz * rsqrt(qNLen2);

            float4 qVal = srcTex.Load(int3(q, 0));
            float3 qRgb = SanitizeRgb(qVal.rgb);
            float qLuma = Luminance(qRgb);

            float wN = pow(max(dot(nCenter, qN), 0.0f), 64.0f);
            float wZ = exp(-abs(zCenter - qZ) / sigmaZ);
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

    if (sumW > 1e-6f)
    {
        float invW = 1.0f / sumW;
        dstTex[px] = float4(sumRgb * invW, sumVar * invW * invW);
    }
    else
    {
        dstTex[px] = float4(rgbCenter, max(centerVal.a, 0.0f));
    }
}

// ============================================================================
// Entry Point 3: ReModulateAndComposite
//   gRoot.SrcSrv = final filtered irradiance SRV (pingPongTex[1])
//   gRoot.DstUav = PbrMeshPass.HdrColorUav
// ============================================================================

[numthreads(8, 8, 1)]
void ReModulateAndComposite(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    StructuredBuffer<RestirDenoiseParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    RestirDenoiseParamsGpu p = paramsBuf[0];

    uint2 px = dispatchThreadId.xy;
    if (px.x >= p.Width || px.y >= p.Height)
    {
        return;
    }

    Texture2D<float> depthTex = ResourceDescriptorHeap[p.DepthSrv];
    float rawDepth = depthTex.Load(int3(px, 0));
    if (rawDepth <= 1e-6f)
    {
        return;
    }

    Texture2D<float4> normRoughTex = ResourceDescriptorHeap[p.NormalRoughnessSrv];
    float3 n = normRoughTex.Load(int3(px, 0)).xyz;
    if (dot(n, n) < 1e-6f)
    {
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.SrcSrv];
    float3 filteredRgb = SanitizeRgb(srcTex.Load(int3(px, 0)).rgb);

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
        hdrUav[px] = float4(prev.rgb + directRgb, prev.a);
    }
}
