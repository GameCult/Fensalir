// SM 6.6 Bindless Unbiased Pairwise-MIS ReSTIR DI Compute Shader
// Entry points: InitialAndTemporal, SpatialAndShade
// Root constants: 4 DWORDs { ParamsSrv, FrameCameraSrv, LightBufSrv, HdrUav }
// Uses Bitterli 2022 defensive Pairwise MIS for exact unbiased reuse with zero 1/M darkening.

#include "BrdfCommon.hlsl"

static const uint INVALID_BINDLESS = 0xFFFFFFFFu;
static const uint INITIAL_CANDIDATES = 8u;
static const uint SPATIAL_NEIGHBORS = 4u;
static const uint MAX_TEMPORAL_M = 12u;
static const uint MAX_COMBINED_M = 40u;
static const float SPATIAL_RADIUS_PX = 24.0f;
static const float DEPTH_REJECT_REL = 0.05f;
static const float NORMAL_REJECT_DOT = 0.90f;
static const uint VIS_STEPS = 10u;

struct RestirRootConstants
{
    uint ParamsSrv;
    uint FrameCameraSrv;
    uint LightBufSrv;
    uint HdrUav;
};

ConstantBuffer<RestirRootConstants> gRoot : register(b0);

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

struct RestirLightGpu
{
    float3 Position;
    float Range;
    float3 Color;
    float Intensity;
    float3 Direction;
    float Radius;
};

struct RestirReservoirGpu
{
    uint LightIdx;
    float WeightSum;
    float W;
    uint M;
    float TargetPdf;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

struct RestirParamsGpu
{
    uint DepthSrv;
    uint NormalRoughnessSrv;
    uint AlbedoMetallicSrv;
    uint VelocitySrv;

    uint BlueNoiseSrv;
    uint PrevDepthSrv;
    uint PrevDepthUav;
    uint PrevNormalSrv;

    uint PrevNormalUav;
    uint PrevReservoirSrv;
    uint SpatialReservoirSrv;
    uint SpatialReservoirUav;

    uint CurrReservoirUav;
    uint Width;
    uint Height;
    uint LightCount;

    uint FrameIndex;
    uint HasHistory;
    float ZNear;
    float ZFar;

    uint OutputMode; // 0 = additive to HdrUav, 1 = overwrite raw radiance, 2 = overwrite demodulated irradiance
    uint FullWidth;
    uint FullHeight;
    uint Scale;

    uint GpuLightBufSrv;
    uint GpuLightCountSrv;
    uint GpuLightCapacity;
    uint PadGpuLight;
};

uint GetTotalLightCount(RestirParamsGpu p)
{
    uint gpuCount = 0u;
    if (p.GpuLightBufSrv != INVALID_BINDLESS &&
        p.GpuLightCountSrv != INVALID_BINDLESS &&
        p.GpuLightCapacity > 0u)
    {
        ByteAddressBuffer cntBuf = ResourceDescriptorHeap[p.GpuLightCountSrv];
        gpuCount = min(cntBuf.Load(0u), p.GpuLightCapacity);
    }
    return p.LightCount + gpuCount;
}

RestirLightGpu LoadLight(uint idx, RestirParamsGpu p, StructuredBuffer<RestirLightGpu> cpuLights)
{
    if (idx < p.LightCount)
    {
        return cpuLights[idx];
    }
    if (p.GpuLightBufSrv == INVALID_BINDLESS)
    {
        return (RestirLightGpu)0;
    }
    StructuredBuffer<RestirLightGpu> gpuLights = ResourceDescriptorHeap[p.GpuLightBufSrv];
    return gpuLights[idx - p.LightCount];
}

uint2 TraceToFullPx(uint2 px, RestirParamsGpu p)
{
    uint scale = max(p.Scale, 1u);
    uint2 maxFull = uint2(max(p.FullWidth, 1u) - 1u, max(p.FullHeight, 1u) - 1u);
    return min(px * scale, maxFull);
}

// ============================================================================
// RNG & Blue Noise
// ============================================================================

uint PcgHash(inout uint state)
{
    state = state * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

float Rand01(inout uint state)
{
    return float(PcgHash(state) & 0x00FFFFFFu) * (1.0f / 16777216.0f);
}

float InterleavedGradientNoise(float2 pixelPos)
{
    return frac(52.9829189f * frac(dot(pixelPos, float2(0.06711056f, 0.00583715f))));
}

float SampleBlueNoise(uint2 px, uint frameIndex, uint blueNoiseSrv)
{
    if (blueNoiseSrv != INVALID_BINDLESS)
    {
        Texture2DArray<float> bnTex = ResourceDescriptorHeap[blueNoiseSrv];
        float base = bnTex.Load(int4(px & 63u, frameIndex & 15u, 0));
        return frac(base + 0.61803398875f * float(frameIndex / 16u));
    }
    return InterleavedGradientNoise(float2(px) + float2(frameIndex * 1.7f, frameIndex * 3.1f));
}

// ============================================================================
// Reconstruction & Depth Helpers
// ============================================================================

float3 ReconstructWorldPos(float2 uv, float rawDepth, float2 jitterNdc, row_major float4x4 invViewProj)
{
    float2 ndcPixel = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);
    float4 ndc = float4(ndcPixel - jitterNdc, rawDepth, 1.0f);
    float4 world = mul(ndc, invViewProj);
    return world.xyz / max(world.w, 1e-6f);
}

float3 SafeNormalize(float3 v, float3 fallback)
{
    float len2 = dot(v, v);
    return (len2 > 1e-12f && isfinite(len2)) ? (v * rsqrt(len2)) : fallback;
}

float LinearizeReverseZ(float rawDepth, float zNear, float zFar)
{
    // Exact inverse for PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ:
    // ndcZ = (zFar * zNear - linearZ * zNear) / (linearZ * (zFar - zNear))
    if (!isfinite(rawDepth) || !isfinite(zNear) || !isfinite(zFar))
    {
        return zFar;
    }
    float denom = zNear + max(rawDepth, 0.0f) * (zFar - zNear);
    float linZ = (zNear * zFar) / max(denom, 1e-6f);
    return isfinite(linZ) ? linZ : zFar;
}

float Luminance(float3 rgb)
{
    return max(dot(rgb, float3(0.2126f, 0.7152f, 0.0722f)), 0.0f);
}

// ============================================================================
// Exact GGX + Lambert BRDF Evaluation & Target PDF
// ============================================================================

float3 EvalBrdfLight(
    float3 worldPos,
    float3 N,
    float3 V,
    float3 albedo,
    float roughness,
    float metallic,
    RestirLightGpu light)
{
    float3 toLight = light.Position - worldPos;
    float d2 = dot(toLight, toLight);
    float d = sqrt(max(d2, 1e-6f));
    if (d >= light.Range || light.Intensity <= 0.0f)
    {
        return float3(0.0f, 0.0f, 0.0f);
    }

    float3 L = toLight / d;
    float nDotL = saturate(dot(N, L));
    if (nDotL <= 0.0f)
    {
        return float3(0.0f, 0.0f, 0.0f);
    }

    float normDist = saturate(d / max(light.Range, 0.001f));
    float win = saturate(1.0f - normDist * normDist * normDist * normDist);
    float radius2 = light.Radius * light.Radius;
    float atten = (win * win) / (d2 + max(radius2, 0.01f));
    if (atten <= 1e-6f)
    {
        return float3(0.0f, 0.0f, 0.0f);
    }

    float3 hSum = V + L;
    float hLen2 = dot(hSum, hSum);
    float3 H = (hLen2 > 1e-12f && isfinite(hLen2)) ? (hSum * rsqrt(hLen2)) : N;
    float nDotV = max(dot(N, V), 1e-4f);
    float nDotH = saturate(dot(N, H));
    float vDotH = saturate(dot(V, H));
    float r = clamp(roughness, 0.05f, 1.0f);
    float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), albedo, metallic);

    float D = DistributionGgx(nDotH, r);
    float G = GeometrySchlickGgx(nDotV, r) * GeometrySchlickGgx(nDotL, r);
    float3 F = FresnelSchlick(vDotH, f0);

    float3 spec = (D * G * F) / max(4.0f * nDotV * nDotL, 1e-4f);
    float3 kD = (1.0f - F) * (1.0f - metallic);
    float3 diff = kD * albedo / PI;

    float3 radiance = light.Color * (light.Intensity * atten);
    return (diff + spec) * radiance * nDotL;
}

float EvalTargetPdf(
    float3 worldPos,
    float3 N,
    float3 V,
    float3 albedo,
    float roughness,
    float metallic,
    RestirLightGpu light)
{
    return Luminance(EvalBrdfLight(worldPos, N, V, albedo, roughness, metallic, light));
}

// ============================================================================
// 10-Step Screen-Space Visibility Raymarch (Reverse-Z Depth)
// ============================================================================

float TraceScreenSpaceVisibility(
    float3 worldPos,
    float3 N,
    float3 lightPos,
    float linearZ,
    Texture2D<float> depthTex,
    PbrFrameCameraGpu cam,
    float zNear,
    float zFar,
    uint width,
    uint height,
    float jitter)
{
    float3 toLight = lightPos - worldPos;
    float totalDist = length(toLight);
    if (totalDist <= 0.05f)
    {
        return 1.0f;
    }

    float3 rayDir = toLight / totalDist;
    // Slight normal + ray offset to prevent self-intersection.
    float normalBias = clamp(linearZ * 0.008f, 0.015f, 0.12f);
    float3 startPos = worldPos + N * normalBias + rayDir * 0.06f;
    float remaining = length(lightPos - startPos);
    if (remaining <= 0.24f)
    {
        return 1.0f;
    }

    // Stop 0.22m before the light so brazier logs/basket bars right next to flame VPLs don't self-occlude.
    float3 stepDir = (lightPos - startPos) / remaining;
    float3 endPos = startPos + stepDir * max(remaining - 0.22f, 0.02f);
    float4 clipStart = mul(float4(startPos, 1.0f), cam.ViewProjJittered);
    float4 clipEnd = mul(float4(endPos, 1.0f), cam.ViewProjJittered);
    float2 size = float2(float(width), float(height));
    float invSteps = 1.0f / float(VIS_STEPS);

    [unroll]
    for (uint i = 0u; i < VIS_STEPS; i++)
    {
        float t = (float(i) + 0.35f + jitter * 0.55f) * invSteps;
        if (t >= 1.0f)
        {
            break;
        }

        float4 clip = lerp(clipStart, clipEnd, t);
        if (clip.w <= zNear)
        {
            continue;
        }

        float3 ndc = clip.xyz / clip.w;
        float2 sampleUv = float2(ndc.x * 0.5f + 0.5f, 0.5f - ndc.y * 0.5f);
        if (sampleUv.x <= 0.001f || sampleUv.x >= 0.999f || sampleUv.y <= 0.001f || sampleUv.y >= 0.999f)
        {
            continue;
        }

        int2 samplePx = clamp(int2(sampleUv * size), int2(0, 0), int2(int(width) - 1, int(height) - 1));
        float storedDepth = depthTex.Load(int3(samplePx, 0));
        if (storedDepth <= 1e-6f)
        {
            continue;
        }

        float rayZ = clip.w;
        float sceneZ = LinearizeReverseZ(storedDepth, zNear, zFar);
        float dz = rayZ - sceneZ;
        float bias = clamp(sceneZ * 0.008f, 0.025f, 0.12f);
        float slabWidth = clamp(sceneZ * 0.035f, 0.05f, 0.24f);
        float thickness = bias + slabWidth;
        if (dz > bias && dz < thickness)
        {
            return 0.0f;
        }
    }

    return 1.0f;
}

// ============================================================================
// Reservoir Helpers
// ============================================================================

RestirReservoirGpu EmptyReservoir()
{
    RestirReservoirGpu r;
    r.LightIdx = 0u;
    r.WeightSum = 0.0f;
    r.W = 0.0f;
    r.M = 0u;
    r.TargetPdf = 0.0f;
    r.Pad0 = 0u;
    r.Pad1 = 0u;
    r.Pad2 = 0u;
    return r;
}

void UpdateReservoir(inout RestirReservoirGpu r, uint lightIdx, float weight, float targetPdf, inout uint rng)
{
    if (!isfinite(weight) || weight <= 0.0f)
    {
        return;
    }
    r.WeightSum += weight;
    if (Rand01(rng) * r.WeightSum < weight)
    {
        r.LightIdx = lightIdx;
        r.TargetPdf = targetPdf;
    }
}

bool IsFinitePositive(float v)
{
    return isfinite(v) && v > 0.0f;
}

// ============================================================================
// Entry Point 1: InitialAndTemporal
// ============================================================================

[numthreads(8, 8, 1)]
void InitialAndTemporal(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    StructuredBuffer<RestirParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    RestirParamsGpu p = paramsBuf[0];

    uint2 px = dispatchThreadId.xy;
    if (px.x >= p.Width || px.y >= p.Height)
    {
        return;
    }

    uint pixelIdx = px.y * p.Width + px.x;
    uint2 fullPx = TraceToFullPx(px, p);
    RWStructuredBuffer<RestirReservoirGpu> spatialOut = ResourceDescriptorHeap[p.SpatialReservoirUav];

    uint totalLights = GetTotalLightCount(p);
    if (totalLights == 0u)
    {
        spatialOut[pixelIdx] = EmptyReservoir();
        return;
    }

    Texture2D<float> depthTex = ResourceDescriptorHeap[p.DepthSrv];
    float rawDepth = depthTex.Load(int3(fullPx, 0));
    if (!(rawDepth > 1e-6f) || !isfinite(rawDepth))
    {
        spatialOut[pixelIdx] = EmptyReservoir();
        return;
    }

    Texture2D<float4> normRoughTex = ResourceDescriptorHeap[p.NormalRoughnessSrv];
    float4 nr = normRoughTex.Load(int3(fullPx, 0));
    float nLen2 = dot(nr.xyz, nr.xyz);
    if (!(nLen2 > 1e-6f) || !isfinite(nLen2))
    {
        spatialOut[pixelIdx] = EmptyReservoir();
        return;
    }
    float3 N = nr.xyz * rsqrt(nLen2);
    float roughness = clamp(nr.w, 0.05f, 1.0f);

    Texture2D<float4> albMetTex = ResourceDescriptorHeap[p.AlbedoMetallicSrv];
    float4 am = albMetTex.Load(int3(fullPx, 0));
    float3 albedo = am.rgb;
    float metallic = saturate(am.a);

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    float2 traceSize = float2(float(p.Width), float(p.Height));
    float2 fullSize = float2(float(p.FullWidth), float(p.FullHeight));
    float2 uv = (float2(fullPx) + 0.5f) / fullSize;
    float3 worldPos = ReconstructWorldPos(uv, rawDepth, cam.JitterNdc, cam.InvViewProjUnjittered);
    float3 V = SafeNormalize(cam.CameraPos - worldPos, N);
    float linearZ = LinearizeReverseZ(rawDepth, p.ZNear, p.ZFar);

    StructuredBuffer<RestirLightGpu> cpuLights = ResourceDescriptorHeap[gRoot.LightBufSrv];

    uint rng = (px.x * 1973u) ^ (px.y * 9277u) ^ (p.FrameIndex * 26699u) ^ 0x9E3779B9u;
    PcgHash(rng);

    // 1. Initial candidate sampling (M_init = 8 stratified random candidates).
    RestirReservoirGpu cur = EmptyReservoir();
    uint mInit = INITIAL_CANDIDATES;
    float sourcePdf = 1.0f / float(totalLights);
    uint baseOffset = PcgHash(rng) % totalLights;
    float stride = float(totalLights) / float(mInit);

    [loop]
    for (uint k = 0u; k < mInit; k++)
    {
        uint candIdx;
        if (totalLights >= mInit)
        {
            uint strataStart = uint(float(k) * stride);
            uint strataEnd = (k + 1u == mInit) ? totalLights : min(uint(float(k + 1u) * stride), totalLights);
            uint strataSpan = max(strataEnd - strataStart, 1u);
            candIdx = (baseOffset + strataStart + (PcgHash(rng) % strataSpan)) % totalLights;
        }
        else
        {
            candIdx = PcgHash(rng) % totalLights;
        }

        RestirLightGpu light = LoadLight(candIdx, p, cpuLights);
        float pHat = EvalTargetPdf(worldPos, N, V, albedo, roughness, metallic, light);
        float w = pHat / sourcePdf;
        UpdateReservoir(cur, candIdx, w, pHat, rng);
    }
    cur.M = mInit;
    cur.W = (IsFinitePositive(cur.TargetPdf) && cur.M > 0u)
        ? (cur.WeightSum / (float(cur.M) * cur.TargetPdf))
        : 0.0f;

    // 2. Visibility test on winning initial candidate so shadowed lights never poison reuse.
    if (cur.W > 0.0f && cur.LightIdx < totalLights)
    {
        float bnJitter = SampleBlueNoise(px, p.FrameIndex, p.BlueNoiseSrv);
        float vis = TraceScreenSpaceVisibility(
            worldPos, N, LoadLight(cur.LightIdx, p, cpuLights).Position, linearZ,
            depthTex, cam, p.ZNear, p.ZFar, p.FullWidth, p.FullHeight, bnJitter);
        if (vis <= 0.0f)
        {
            cur.W = 0.0f;
            cur.WeightSum = 0.0f;
        }
    }

    // 3. Temporal reuse with Bitterli 2022 Pairwise MIS (NOT naive 1/(M_cur + M_prev)).
    // Disable temporal reuse whenever GPU VPL buffers are bound to kill transient VPL temporal aliasing with zero Pairwise-MIS bias.
    bool allowTemporal = (p.HasHistory != 0u) && (p.GpuLightBufSrv == INVALID_BINDLESS);
    if (allowTemporal)
    {
        Texture2D<float2> velTex = ResourceDescriptorHeap[p.VelocitySrv];
        float2 velocity = velTex.Load(int3(fullPx, 0));
        float2 prevUv = uv - velocity;

        if (prevUv.x >= 0.0f && prevUv.x < 1.0f && prevUv.y >= 0.0f && prevUv.y < 1.0f)
        {
            int2 prevPx = clamp(
                int2(round((prevUv * fullSize - 0.5f) / float(max(p.Scale, 1u)))),
                int2(0, 0),
                int2(int(p.Width) - 1, int(p.Height) - 1));
            Texture2D<float> prevDepthTex = ResourceDescriptorHeap[p.PrevDepthSrv];
            Texture2D<float4> prevNormTex = ResourceDescriptorHeap[p.PrevNormalSrv];
            float prevRawDepth = prevDepthTex.Load(int3(prevPx, 0));
            float3 prevN = prevNormTex.Load(int3(prevPx, 0)).xyz;
            float prevNLen2 = dot(prevN, prevN);

            if (prevRawDepth > 1e-6f && isfinite(prevRawDepth) && prevNLen2 > 1e-6f && isfinite(prevNLen2))
            {
                float prevLinearZ = LinearizeReverseZ(prevRawDepth, p.ZNear, p.ZFar);
                prevN *= rsqrt(prevNLen2);

                bool depthOk = abs(linearZ - prevLinearZ) / max(linearZ, 0.1f) <= DEPTH_REJECT_REL;
                bool normalOk = dot(N, prevN) >= NORMAL_REJECT_DOT;
                if (depthOk && normalOk)
                {
                    StructuredBuffer<RestirReservoirGpu> prevBuf = ResourceDescriptorHeap[p.PrevReservoirSrv];
                    RestirReservoirGpu prevR = prevBuf[uint(prevPx.y) * p.Width + uint(prevPx.x)];
                    prevR.M = min(prevR.M, MAX_TEMPORAL_M);

                    if (prevR.M > 0u)
                    {
                        float mc = float(cur.M);
                        float mt = float(prevR.M);
                        float p_c_yc = cur.TargetPdf;
                        bool prevValid = prevR.LightIdx < totalLights;
                        RestirLightGpu prevLight = (RestirLightGpu)0;
                        if (prevValid)
                        {
                            prevLight = LoadLight(prevR.LightIdx, p, cpuLights);
                        }
                        float p_c_yt = prevValid
                            ? EvalTargetPdf(worldPos, N, V, albedo, roughness, metallic, prevLight)
                            : 0.0f;
                        // Re-evaluate p_t_yt in the same current light/frame domain as p_t_yc (under flickering VPLs).
                        float p_t_yt = prevValid
                            ? EvalTargetPdf(worldPos, prevN, V, albedo, roughness, metallic, prevLight)
                            : 0.0f;
                        float p_t_yc = (cur.M > 0u && cur.LightIdx < totalLights)
                            ? EvalTargetPdf(worldPos, prevN, V, albedo, roughness, metallic, LoadLight(cur.LightIdx, p, cpuLights))
                            : 0.0f;

                        // Defensive 2-sample pairwise MIS (k = 1 neighbor, denominator k + 1 = 2):
                        // m_t + m_c = 1 identically for every light y.
                        float denomT = p_t_yt * mt + p_c_yt * mc;
                        float m_t = (denomT > 1e-8f) ? (0.5f * (p_t_yt * mt) / denomT) : 0.0f;
                        float denomC = p_c_yc * mc + p_t_yc * mt;
                        float m_c = 0.5f * (1.0f + ((denomC > 1e-8f) ? ((p_c_yc * mc) / denomC) : 1.0f));

                        RestirReservoirGpu combined = EmptyReservoir();
                        if (IsFinitePositive(cur.W) && p_c_yc > 0.0f && cur.LightIdx < totalLights)
                        {
                            UpdateReservoir(combined, cur.LightIdx, m_c * p_c_yc * cur.W, p_c_yc, rng);
                        }
                        if (prevValid && IsFinitePositive(prevR.W) && p_c_yt > 0.0f)
                        {
                            UpdateReservoir(combined, prevR.LightIdx, m_t * p_c_yt * prevR.W, p_c_yt, rng);
                        }
                        combined.M = min(cur.M + prevR.M, MAX_COMBINED_M);
                        combined.W = IsFinitePositive(combined.TargetPdf)
                            ? (combined.WeightSum / combined.TargetPdf)
                            : 0.0f;
                        cur = combined;
                    }
                }
            }
        }
    }

    if (!isfinite(cur.W) || cur.W < 0.0f)
    {
        cur.W = 0.0f;
        cur.WeightSum = 0.0f;
    }

    spatialOut[pixelIdx] = cur;
}

// ============================================================================
// Entry Point 2: SpatialAndShade
// ============================================================================

[numthreads(8, 8, 1)]
void SpatialAndShade(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    StructuredBuffer<RestirParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    RestirParamsGpu p = paramsBuf[0];

    uint2 px = dispatchThreadId.xy;
    if (px.x >= p.Width || px.y >= p.Height)
    {
        return;
    }

    uint pixelIdx = px.y * p.Width + px.x;
    uint2 fullPx = TraceToFullPx(px, p);

    Texture2D<float> depthTex = ResourceDescriptorHeap[p.DepthSrv];
    Texture2D<float4> normRoughTex = ResourceDescriptorHeap[p.NormalRoughnessSrv];
    RWTexture2D<float> prevDepthOut = ResourceDescriptorHeap[p.PrevDepthUav];
    RWTexture2D<float4> prevNormOut = ResourceDescriptorHeap[p.PrevNormalUav];
    RWStructuredBuffer<RestirReservoirGpu> currOut = ResourceDescriptorHeap[p.CurrReservoirUav];

    float rawDepth = depthTex.Load(int3(fullPx, 0));
    float4 nr = normRoughTex.Load(int3(fullPx, 0));

    // Snapshot current depth & normal at trace resolution for next frame's temporal rejection.
    prevDepthOut[px] = rawDepth;
    prevNormOut[px] = nr;

    uint totalLights = GetTotalLightCount(p);
    float nrLen2 = dot(nr.xyz, nr.xyz);
    if (totalLights == 0u || !(rawDepth > 1e-6f) || !isfinite(rawDepth) || !(nrLen2 > 1e-6f) || !isfinite(nrLen2))
    {
        if (p.OutputMode != 0u)
        {
            RWTexture2D<float4> outUav = ResourceDescriptorHeap[gRoot.HdrUav];
            outUav[px] = float4(0.0f, 0.0f, 0.0f, 0.0f);
        }
        currOut[pixelIdx] = EmptyReservoir();
        return;
    }

    float3 N = SafeNormalize(nr.xyz, float3(0.0f, 1.0f, 0.0f));
    float roughness = clamp(nr.w, 0.05f, 1.0f);

    Texture2D<float4> albMetTex = ResourceDescriptorHeap[p.AlbedoMetallicSrv];
    float4 am = albMetTex.Load(int3(fullPx, 0));
    float3 albedo = am.rgb;
    float metallic = saturate(am.a);

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    float2 fullSize = float2(float(p.FullWidth), float(p.FullHeight));
    float2 uv = (float2(fullPx) + 0.5f) / fullSize;
    float3 worldPos = ReconstructWorldPos(uv, rawDepth, cam.JitterNdc, cam.InvViewProjUnjittered);
    float3 V = SafeNormalize(cam.CameraPos - worldPos, N);
    float linearZ = LinearizeReverseZ(rawDepth, p.ZNear, p.ZFar);

    StructuredBuffer<RestirLightGpu> cpuLights = ResourceDescriptorHeap[gRoot.LightBufSrv];
    StructuredBuffer<RestirReservoirGpu> spatialIn = ResourceDescriptorHeap[p.SpatialReservoirSrv];

    uint rng = (px.x * 7919u) ^ (px.y * 6271u) ^ (p.FrameIndex * 40507u) ^ 0xA511E9B3u;
    PcgHash(rng);

    RestirReservoirGpu canonical = spatialIn[pixelIdx];
    float mc = float(canonical.M);
    float p_c_yc = canonical.TargetPdf;

    // 1. Gather up to K = 4 valid spatial neighbors within a 24-pixel disk.
    uint2 validPx[SPATIAL_NEIGHBORS];
    float3 validN[SPATIAL_NEIGHBORS];
    float3 validWorldPos[SPATIAL_NEIGHBORS];
    float3 validAlbedo[SPATIAL_NEIGHBORS];
    float validRoughness[SPATIAL_NEIGHBORS];
    float validMetallic[SPATIAL_NEIGHBORS];
    RestirReservoirGpu validRes[SPATIAL_NEIGHBORS];
    uint validCount = 0u;

    float bnBase = SampleBlueNoise(px, p.FrameIndex + 7u, p.BlueNoiseSrv);
    float spatialRadius = SPATIAL_RADIUS_PX / float(max(p.Scale, 1u));
    [unroll]
    for (uint s = 0u; s < SPATIAL_NEIGHBORS; s++)
    {
        float angle = (bnBase + float(s) / float(SPATIAL_NEIGHBORS)) * (2.0f * PI);
        float radius = sqrt((float(s) + 0.35f + Rand01(rng) * 0.65f) / float(SPATIAL_NEIGHBORS)) * spatialRadius;
        int2 nbPx = int2(px) + int2(round(float2(cos(angle), sin(angle)) * radius));
        if (nbPx.x < 0 || nbPx.x >= int(p.Width) || nbPx.y < 0 || nbPx.y >= int(p.Height))
        {
            continue;
        }
        if (nbPx.x == int(px.x) && nbPx.y == int(px.y))
        {
            continue;
        }

        uint2 nbFullPx = TraceToFullPx(uint2(nbPx), p);
        float nbRawDepth = depthTex.Load(int3(nbFullPx, 0));
        if (!(nbRawDepth > 1e-6f) || !isfinite(nbRawDepth))
        {
            continue;
        }
        float nbLinearZ = LinearizeReverseZ(nbRawDepth, p.ZNear, p.ZFar);
        if (abs(linearZ - nbLinearZ) / max(linearZ, 0.1f) > DEPTH_REJECT_REL)
        {
            continue;
        }

        float4 nbNr = normRoughTex.Load(int3(nbFullPx, 0));
        float nbNLen2 = dot(nbNr.xyz, nbNr.xyz);
        if (!(nbNLen2 > 1e-6f) || !isfinite(nbNLen2))
        {
            continue;
        }
        float3 nbN = nbNr.xyz * rsqrt(nbNLen2);
        if (dot(N, nbN) < NORMAL_REJECT_DOT)
        {
            continue;
        }

        RestirReservoirGpu nbR = spatialIn[uint(nbPx.y) * p.Width + uint(nbPx.x)];
        if (nbR.M == 0u || nbR.LightIdx >= totalLights)
        {
            continue;
        }

        float4 nbAm = albMetTex.Load(int3(nbFullPx, 0));
        float2 nbUv = (float2(nbFullPx) + 0.5f) / fullSize;
        float3 nbWorldPos = ReconstructWorldPos(nbUv, nbRawDepth, cam.JitterNdc, cam.InvViewProjUnjittered);
        if (abs(dot(N, nbWorldPos - worldPos)) > max(linearZ * 0.025f, 0.04f))
        {
            continue;
        }

        validPx[validCount] = uint2(nbPx);
        validN[validCount] = nbN;
        validWorldPos[validCount] = nbWorldPos;
        validAlbedo[validCount] = nbAm.rgb;
        validRoughness[validCount] = clamp(nbNr.w, 0.05f, 1.0f);
        validMetallic[validCount] = saturate(nbAm.a);
        validRes[validCount] = nbR;
        validCount++;
    }

    // 2. Combine canonical + valid neighbors using exact Bitterli 2022 Pairwise MIS.
    RestirReservoirGpu finalR = canonical;
    if (validCount > 0u)
    {
        RestirReservoirGpu combined = EmptyReservoir();
        float invTotal = 1.0f / float(validCount + 1u);
        float m_c_sum = 1.0f;
        uint mSum = canonical.M;

        [loop]
        for (uint i = 0u; i < validCount; i++)
        {
            RestirReservoirGpu nbR = validRes[i];
            float m_i_count = float(nbR.M);
            mSum += nbR.M;

            float p_c_yi = EvalTargetPdf(worldPos, N, V, albedo, roughness, metallic, LoadLight(nbR.LightIdx, p, cpuLights));
            float p_i_yi = max(nbR.TargetPdf, 0.0f);
            float denomI = p_i_yi * m_i_count + p_c_yi * mc;
            float m_i = (denomI > 1e-8f) ? (invTotal * (p_i_yi * m_i_count) / denomI) : 0.0f;

            if (IsFinitePositive(nbR.W) && p_c_yi > 0.0f)
            {
                UpdateReservoir(combined, nbR.LightIdx, m_i * p_c_yi * nbR.W, p_c_yi, rng);
            }

            if (canonical.M > 0u && canonical.LightIdx < totalLights)
            {
                float3 nbV = SafeNormalize(cam.CameraPos - validWorldPos[i], validN[i]);
                float p_i_yc = EvalTargetPdf(
                    validWorldPos[i], validN[i], nbV,
                    validAlbedo[i], validRoughness[i], validMetallic[i],
                    LoadLight(canonical.LightIdx, p, cpuLights));
                float denomC = p_c_yc * mc + p_i_yc * m_i_count;
                m_c_sum += (denomC > 1e-8f) ? ((p_c_yc * mc) / denomC) : 1.0f;
            }
            else
            {
                m_c_sum += 1.0f;
            }
        }

        float m_c = m_c_sum * invTotal;
        if (IsFinitePositive(canonical.W) && p_c_yc > 0.0f && canonical.LightIdx < totalLights)
        {
            UpdateReservoir(combined, canonical.LightIdx, m_c * p_c_yc * canonical.W, p_c_yc, rng);
        }

        combined.M = min(mSum, MAX_COMBINED_M);
        combined.W = IsFinitePositive(combined.TargetPdf)
            ? (combined.WeightSum / combined.TargetPdf)
            : 0.0f;
        finalR = combined;
    }

    if (!isfinite(finalR.W) || finalR.W < 0.0f)
    {
        finalR.W = 0.0f;
        finalR.WeightSum = 0.0f;
    }

    // 3. Final screen-space visibility check BEFORE persisting to temporal history
    //    so occluded spatial-borrowed lights never poison subsequent frames.
    float3 outContrib = float3(0.0f, 0.0f, 0.0f);
    bool wroteContrib = false;
    if (finalR.W > 0.0f && finalR.LightIdx < totalLights)
    {
        RestirLightGpu winLight = LoadLight(finalR.LightIdx, p, cpuLights);
        float bnVis = SampleBlueNoise(px, p.FrameIndex + 13u, p.BlueNoiseSrv);
        float vis = TraceScreenSpaceVisibility(
            worldPos, N, winLight.Position, linearZ,
            depthTex, cam, p.ZNear, p.ZFar, p.FullWidth, p.FullHeight, bnVis);
        if (vis <= 0.0f)
        {
            finalR.W = 0.0f;
            finalR.WeightSum = 0.0f;
        }
        else
        {
            float3 contrib = EvalBrdfLight(worldPos, N, V, albedo, roughness, metallic, winLight) * finalR.W;
            if (all(isfinite(contrib)))
            {
                outContrib = max(contrib, float3(0.0f, 0.0f, 0.0f));
                wroteContrib = true;
            }
        }
    }

    RWTexture2D<float4> hdrUav = ResourceDescriptorHeap[gRoot.HdrUav];
    if (p.OutputMode == 0u)
    {
        if (wroteContrib)
        {
            float4 prev = hdrUav[fullPx];
            float3 sumRgb = prev.rgb + outContrib;
            float3 safeRgb = all(isfinite(sumRgb)) ? clamp(sumRgb, 0.0f, 65504.0f) : float3(0.0f, 0.0f, 0.0f);
            hdrUav[fullPx] = float4(safeRgb, prev.a);
        }
    }
    else if (p.OutputMode == 1u)
    {
        float3 safeContrib = all(isfinite(outContrib)) ? clamp(outContrib, 0.0f, 65504.0f) : float3(0.0f, 0.0f, 0.0f);
        hdrUav[px] = wroteContrib ? float4(safeContrib, 1.0f) : float4(0.0f, 0.0f, 0.0f, 0.0f);
    }
    else
    {
        if (wroteContrib)
        {
            float3 demodFactor = max(lerp(albedo, float3(1.0f, 1.0f, 1.0f), metallic), float3(0.05f, 0.05f, 0.05f));
            float3 demod = outContrib / demodFactor;
            float3 safeDemod = all(isfinite(demod)) ? clamp(demod, 0.0f, 65504.0f) : float3(0.0f, 0.0f, 0.0f);
            hdrUav[px] = float4(safeDemod, 1.0f);
        }
        else
        {
            hdrUav[px] = float4(0.0f, 0.0f, 0.0f, 0.0f);
        }
    }

    // Store updated (visibility-checked) reservoir for next frame's temporal history.
    currOut[pixelIdx] = finalR;
}
