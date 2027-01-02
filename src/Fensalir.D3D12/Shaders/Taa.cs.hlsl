// SM 6.6 Bindless Temporal Anti-Aliasing (TAA) Compute Shader
// - Closest-depth 3x3 velocity dilation (Reverse-Z: max depth wins)
// - Exact camera reprojection velocity for sky pixels (depth == 0.0)
// - YCoCg 3x3 variance clipping (gamma = 1.15)
// - Karis/luminance weighting to suppress specular fireflies
// - Clean reset on frame 0 or out-of-bounds reprojection, NaN/Inf guarded

static const uint INVALID_BINDLESS = 0xffffffffu;

struct TaaRootConstants
{
    uint FrameCameraSrv;
    uint CurrentHdrSrv;
    uint HistoryHdrSrv;
    uint DepthSrv;
    uint VelocitySrv;
    uint OutputUav;
    uint ClampSamplerIdx;
    uint Width;
    uint Height;
    uint FrameIndex;
    float Alpha;
    float VarianceGamma;
    uint CurrVerseSrv;
    uint PrevVerseSrv;
    uint OutVerseUav;
};

ConstantBuffer<TaaRootConstants> gRoot : register(b0);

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

float3 SanitizeHdr(float3 c)
{
    return all(isfinite(c)) ? clamp(c, 0.0f, 65504.0f) : float3(0.0f, 0.0f, 0.0f);
}

float Luma(float3 rgb)
{
    return dot(rgb, float3(0.2126f, 0.7152f, 0.0722f));
}

float3 RgbToYCoCg(float3 rgb)
{
    float y  =  0.25f * rgb.r + 0.50f * rgb.g + 0.25f * rgb.b;
    float co =  0.50f * rgb.r - 0.50f * rgb.b;
    float cg = -0.25f * rgb.r + 0.50f * rgb.g - 0.25f * rgb.b;
    return float3(y, co, cg);
}

float3 YCoCgToRgb(float3 ycocg)
{
    float y  = ycocg.x;
    float co = ycocg.y;
    float cg = ycocg.z;
    float r = y + co - cg;
    float g = y + cg;
    float b = y - co - cg;
    return max(float3(r, g, b), 0.0f);
}

// 5-tap Catmull-Rom filter for sharper reprojected history sampling.
float3 SampleHistoryCatmullRom(Texture2D<float4> tex, SamplerState smp, float2 uv, float2 texSize, float2 invTexSize)
{
    float2 samplePos = uv * texSize;
    float2 texPos1 = floor(samplePos - 0.5f) + 0.5f;
    float2 f = samplePos - texPos1;

    float2 w0 = f * (-0.5f + f * (1.0f - 0.5f * f));
    float2 w1 = 1.0f + f * f * (-2.5f + 1.5f * f);
    float2 w2 = f * (0.5f + f * (2.0f - 1.5f * f));
    float2 w3 = f * f * (-0.5f + 0.5f * f);

    float2 w12 = w1 + w2;
    float2 offset12 = w2 / max(w12, 1e-5f);

    float2 texPos0 = (texPos1 - 1.0f) * invTexSize;
    float2 texPos3 = (texPos1 + 2.0f) * invTexSize;
    float2 texPos12 = (texPos1 + offset12) * invTexSize;

    float3 result = 0.0f;
    result += SanitizeHdr(tex.SampleLevel(smp, float2(texPos12.x, texPos0.y), 0.0f).rgb) * (w12.x * w0.y);
    result += SanitizeHdr(tex.SampleLevel(smp, float2(texPos0.x, texPos12.y), 0.0f).rgb) * (w0.x * w12.y);
    result += SanitizeHdr(tex.SampleLevel(smp, float2(texPos12.x, texPos12.y), 0.0f).rgb) * (w12.x * w12.y);
    result += SanitizeHdr(tex.SampleLevel(smp, float2(texPos3.x, texPos12.y), 0.0f).rgb) * (w3.x * w12.y);
    result += SanitizeHdr(tex.SampleLevel(smp, float2(texPos12.x, texPos3.y), 0.0f).rgb) * (w12.x * w3.y);

    float weightSum = w12.x * w0.y + w0.x * w12.y + w12.x * w12.y + w3.x * w12.y + w12.x * w3.y;
    return SanitizeHdr(result / max(weightSum, 1e-5f));
}

[numthreads(8, 8, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 px = dispatchThreadId.xy;
    if (px.x >= gRoot.Width || px.y >= gRoot.Height)
    {
        return;
    }

    Texture2D<float4> currTex = ResourceDescriptorHeap[gRoot.CurrentHdrSrv];
    Texture2D<float4> histTex = ResourceDescriptorHeap[gRoot.HistoryHdrSrv];
    Texture2D<float> depthTex = ResourceDescriptorHeap[gRoot.DepthSrv];
    Texture2D<float2> velTex = ResourceDescriptorHeap[gRoot.VelocitySrv];
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav];
    SamplerState clampSmp = SamplerDescriptorHeap[gRoot.ClampSamplerIdx];

    float2 texSize = float2(gRoot.Width, gRoot.Height);
    float2 invTexSize = 1.0f / texSize;
    float2 currUv = (float2(px) + 0.5f) * invTexSize;
    int2 maxPx = int2(gRoot.Width - 1u, gRoot.Height - 1u);

    float3 currColor = SanitizeHdr(currTex.Load(int3(px, 0)).rgb);

    uint currVid = 0u;
    bool hasVerse = (gRoot.CurrVerseSrv != INVALID_BINDLESS && gRoot.OutVerseUav != INVALID_BINDLESS);
    if (hasVerse)
    {
        Texture2D<uint2> currVerseTex = ResourceDescriptorHeap[gRoot.CurrVerseSrv];
        RWTexture2D<uint> outVerseTex = ResourceDescriptorHeap[gRoot.OutVerseUav];
        currVid = currVerseTex.Load(int3(px, 0)).x;
        outVerseTex[px] = currVid;
    }

    if (gRoot.FrameIndex == 0u)
    {
        outTex[px] = float4(currColor, 1.0f);
        return;
    }

    // Closest-depth 3x3 neighborhood search (Reverse-Z: max depth is closest to camera).
    // Simultaneously gather 3x3 color statistics in YCoCg space.
    float closestDepth = -1.0f;
    int2 closestPx = int2(px);

    float3 m1 = 0.0f;
    float3 m2 = 0.0f;
    float3 nMin = float3(1e9f, 1e9f, 1e9f);
    float3 nMax = float3(-1e9f, -1e9f, -1e9f);

    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            int2 p = clamp(int2(px) + int2(dx, dy), int2(0, 0), maxPx);
            bool sameVerse = true;
            if (hasVerse)
            {
                Texture2D<uint2> currVerseTex = ResourceDescriptorHeap[gRoot.CurrVerseSrv];
                sameVerse = (currVerseTex.Load(int3(p, 0)).x == currVid);
            }

            float d = depthTex.Load(int3(p, 0));
            if (sameVerse && d > closestDepth)
            {
                closestDepth = d;
                closestPx = p;
            }

            float3 s = sameVerse ? SanitizeHdr(currTex.Load(int3(p, 0)).rgb) : currColor;
            float3 ycc = RgbToYCoCg(s);
            m1 += ycc;
            m2 += ycc * ycc;
            nMin = min(nMin, ycc);
            nMax = max(nMax, ycc);
        }
    }

    float2 velocityUv;
    if (closestDepth <= 0.0f)
    {
        // Sky pixel: compute exact camera reprojection velocity so sky never smears.
        StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
        PbrFrameCameraGpu cam = camBuf[0];

        float2 currNdc = float2(currUv.x * 2.0f - 1.0f, 1.0f - currUv.y * 2.0f);
        float4 nearH = mul(float4(currNdc, 0.5f, 1.0f), cam.InvViewProjUnjittered);
        float4 farH = mul(float4(currNdc, 0.05f, 1.0f), cam.InvViewProjUnjittered);
        float3 nearP = nearH.xyz / max(abs(nearH.w), 1e-6f) * (nearH.w < 0.0f ? -1.0f : 1.0f);
        float3 farP = farH.xyz / max(abs(farH.w), 1e-6f) * (farH.w < 0.0f ? -1.0f : 1.0f);
        float3 rayDelta = farP - nearP;
        float rayLen2 = dot(rayDelta, rayDelta);
        float3 rayDir = (rayLen2 > 1e-12f && isfinite(rayLen2)) ? (rayDelta * rsqrt(rayLen2)) : float3(0.0f, 0.0f, 1.0f);
        // Transform pure direction (w = 0) so sky reprojection has zero camera translation parallax.
        float4 prevClip = mul(float4(rayDir, 0.0f), cam.PrevViewProjUnjittered);
        if (!(prevClip.w > 1e-6f))
        {
            outTex[px] = float4(currColor, 1.0f);
            return;
        }
        float2 prevNdc = prevClip.xy / prevClip.w;
        velocityUv = (currNdc - prevNdc) * float2(0.5f, -0.5f);
    }
    else
    {
        velocityUv = velTex.Load(int3(closestPx, 0));
    }

    if (any(isnan(velocityUv)) || any(isinf(velocityUv)))
    {
        velocityUv = float2(0.0f, 0.0f);
    }

    float2 prevUv = currUv - velocityUv;
    if (prevUv.x < 0.0f || prevUv.x > 1.0f || prevUv.y < 0.0f || prevUv.y > 1.0f)
    {
        outTex[px] = float4(currColor, 1.0f);
        return;
    }

    int2 prevPx = clamp(int2(prevUv * texSize), int2(0, 0), maxPx);
    bool useCatmullRom = true;
    if (hasVerse && gRoot.PrevVerseSrv != INVALID_BINDLESS)
    {
        Texture2D<uint> prevVerseTex = ResourceDescriptorHeap[gRoot.PrevVerseSrv];
        uint prevVid = prevVerseTex.Load(int3(prevPx, 0));
        if (currVid != prevVid)
        {
            outTex[px] = float4(currColor, 1.0f);
            return;
        }

        // Guard Catmull-Rom's 5-tap bilinear cross footprint (12 texels around prevUv)
        // so moving portal rims never bleed 1-2px opposite-verse history.
        int2 p1 = int2(floor(prevUv * texSize - 0.5f));
        uint mismatch = 0u;
        [unroll]
        for (int dy = -1; dy <= 2; dy++)
        {
            [unroll]
            for (int dx = -1; dx <= 2; dx++)
            {
                if (!((dx == -1 || dx == 2) && (dy == -1 || dy == 2)))
                {
                    int2 tapPx = clamp(p1 + int2(dx, dy), int2(0, 0), maxPx);
                    mismatch |= (prevVerseTex.Load(int3(tapPx, 0)) != currVid) ? 1u : 0u;
                }
            }
        }
        useCatmullRom = (mismatch == 0u);
    }

    // YCoCg variance clipping.
    const float inv9 = 1.0f / 9.0f;
    float3 mean = m1 * inv9;
    float3 variance = max(m2 * inv9 - mean * mean, 0.0f);
    float3 stddev = sqrt(variance);
    float3 clipMin = max(nMin, mean - gRoot.VarianceGamma * stddev);
    float3 clipMax = min(nMax, mean + gRoot.VarianceGamma * stddev);

    float3 histRgb = useCatmullRom
        ? SampleHistoryCatmullRom(histTex, clampSmp, prevUv, texSize, invTexSize)
        : SanitizeHdr(histTex.Load(int3(prevPx, 0)).rgb);
    float3 histYcc = clamp(RgbToYCoCg(histRgb), clipMin, clipMax);
    float3 clampedHistRgb = SanitizeHdr(YCoCgToRgb(histYcc));

    // Karis/luminance weighting to suppress specular fireflies.
    float alpha = saturate(gRoot.Alpha);
    float wCurr = alpha / (1.0f + Luma(currColor));
    float wHist = (1.0f - alpha) / (1.0f + Luma(clampedHistRgb));
    float3 resolved = (currColor * wCurr + clampedHistRgb * wHist) / max(wCurr + wHist, 1e-5f);

    outTex[px] = float4(SanitizeHdr(resolved), 1.0f);
}
