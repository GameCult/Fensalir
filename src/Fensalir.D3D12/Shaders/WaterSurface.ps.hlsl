// SM 6.6 bindless pixel shader for Sierra Water optics.
// Optical absorption / internal surface return polynomial, two-sample inverse-depth ray-bed
// chord Snell refraction over HDR snapshot, receiver-space regularized Jacobian caustics,
// dual-phase flow advection with variance-preserving crossfade, Voronoi cellular foam,
// aerated subsurface bubbles, analytic Kelvin wakes, finite solar disk GGX, and evening sky-arc glint.

#define FENSALIR_CUSTOM_ROOT_CONSTANTS
#include "PbrCommon.hlsl"

struct WaterRootConstants
{
    uint FrameCameraSrv;
    uint FrameLightingSrv;
    uint ParamsSrv;
    uint DrawSrv;
    uint VertexSrv;
    uint IndexSrv;
    uint WakeSrv;
    uint HdrSnapshotSrv;
    uint DepthSrv;
    uint AtlasSrv;
    uint WrapSamplerIdx;
    uint ClampSamplerIdx;
    uint BaseIndex;
    uint DrawIndex;
    uint ParamIndex;
    uint WakeOffset;
    uint WakeCount;
    float InvWidth;
    float InvHeight;
    uint ViewportFlags;
};

ConstantBuffer<WaterRootConstants> gRoot : register(b0);

struct WaterParamsGpu
{
    float3 SunDir;
    float TimeSeconds;
    float3 SunColor;
    float FlowSpeed;
    float3 HazeColor;
    float NormalStrength;
    float3 FoamColor;
    float Clarity;
    float2 WindDirXZ;
    float WindSpeedMps;
    float NightFactor;
    float Overcast;
    float PrecipIntensity;
    float RainWetness;
    uint Flags;
};

struct WaterWakeGpu
{
    float3 WorldPos;
    float SpeedMps;
    float2 ForwardXZ;
    float Phase;
    float HullRadiusM;
};

struct WaterVsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 FlowDir : TEXCOORD2;
    float3 FlowParams : TEXCOORD3; // (SpeedNorm, BankMask, AlphaNorm)
    float4 CurrClip : TEXCOORD4;
    float4 PrevClip : TEXCOORD5;
};

#ifdef WATER_WRITE_VELOCITY
struct WaterPsOut
{
    float4 Color : SV_Target0;
    float2 Velocity : SV_Target1;
};
#endif

float2 Hash22(float2 p)
{
    float3 p3 = frac(float3(p.x, p.y, p.x) * float3(0.1031f, 0.1030f, 0.0973f));
    p3 += dot(p3, p3.yzx + 33.33f);
    return frac((p3.xx + p3.yz) * p3.zy);
}

float FlowGain(float k, float amount)
{
    return 1.0f + amount * (0.861892f * rsqrt(max(0.25f, 1.0f - 2.0f * k * (1.0f - k))) - 1.0f);
}

float FilmFresnel(float ndotv, float path)
{
    float v = saturate(ndotv);
    float t = sqrt(0.43722f + 0.56278f * v * v);
    float rs = (v - 1.333f * t) / max(1e-4f, v + 1.333f * t);
    float rp = (t - 1.333f * v) / max(1e-4f, t + 1.333f * v);
    float f = 0.5f * (rs * rs + rp * rp);
    return f * (0.43f + 0.57f * smoothstep(0.0f, 0.13f, path));
}

float AvailableRefraction(float2 uv, float2 offset)
{
    float2 sgn = float2(offset.x >= 0.0f ? 1.0f : -1.0f, offset.y >= 0.0f ? 1.0f : -1.0f);
    float2 space = max(float2(0.00001f, 0.00001f), 0.5f + (0.5f - uv) * sgn);
    float2 fraction = abs(offset) / space;
    float m = max(fraction.x, fraction.y) / 0.674f;
    return rsqrt(1.0f + m * m);
}

float2 BedIntersection(float first, float last, float w, float dw, float edge)
{
    float top = edge * first * (w + last);
    float gap = w * (first - last) + edge * dw * (w + first) * (w + last) / max(0.001f, w + dw);
    float ee = edge * edge;
    float border = max(0.0f, 1.0f - ee);
    float hi = edge * rsqrt(max(1e-6f, sqrt(0.0625f * ee * ee + border * border)));
    float t = clamp(top / max(0.000003f, gap), 0.04f * edge, 2.0f);
    return float2(min(t, hi), t);
}

float3 UnprojectWorld(float2 uv, float rawDepth, PbrFrameCameraGpu cam)
{
    float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f) - cam.JitterNdc;
    float4 h = mul(float4(ndc, rawDepth, 1.0f), cam.InvViewProjUnjittered);
    float w = abs(h.w) > 1e-6f ? h.w : 1e-6f;
    return h.xyz / w;
}

float SampleViewDepth(Texture2D<float> depthTex, float2 uv, PbrFrameCameraGpu cam, float waterClipW, float2 texSize)
{
    int2 maxCoord = max(int2(0, 0), int2(texSize) - int2(1, 1));
    int2 px = clamp(int2(uv * texSize), int2(0, 0), maxCoord);
    float raw = depthTex.Load(int3(px, 0));
    if (raw <= 0.0f)
    {
        return 12.0f;
    }
    float3 bgWorld = UnprojectWorld(uv, raw, cam);
    float bgClipW = mul(float4(bgWorld, 1.0f), cam.ViewProjUnjittered).w;
    return max(0.0f, bgClipW - waterClipW);
}

float2 FocusProjection(float2 n, float2 r)
{
    return n + r * dot(n, r);
}

float BedFocus(
    Texture2D<float4> atlasTex,
    SamplerState wrapSmp,
    float2 p,
    float h,
    float force,
    float3 L,
    float direct,
    float camDist,
    float timeSeconds)
{
    // Hoist derivatives above divergent early returns so quad helper lanes stay defined.
    float2 dpdx = ddx(p);
    float2 dpdy = ddy(p);

    if (direct < 0.015f || force <= 0.001f || h < 0.025f || h > 3.2f || camDist > 68.0f)
    {
        return 1.0f;
    }

    float distFade = 1.0f - smoothstep(32.0f, 68.0f, camDist);
    float ly = max(0.14f, L.y);
    float invCos = 0.7502f * rsqrt(0.43720f + 0.56280f * ly * ly);
    float2 r = L.xz * invCos;

    const float invPeriod = 1.0f / 5.2f;
    float2 px = dpdx * invPeriod;
    float2 pz = dpdy * invPeriod;
    float pixel = max(dot(px, px), dot(pz, pz));
    float lod = max(0.0f, 0.5f * log2(max(0.001f, 256.0f * 256.0f * pixel)));

    float visible = direct * distFade
        * smoothstep(0.023f, 0.24f, h)
        * (1.0f - smoothstep(1.4f, 3.1f, h))
        * (1.0f - smoothstep(0.6f, 3.0f, lod));
    if (visible < 0.005f)
    {
        return 1.0f;
    }

    float2 still = p + r * h;
    float strength = 0.62f * force;
    float travel = strength * min(h, 1.63f) * (1.0f - ly * invCos);

    float2 drift = float2(timeSeconds * 0.11f, -timeSeconds * 0.18f);
    float2 q = (still + drift) * invPeriod;
    float span = 0.055f + 0.014f * min(2.0f, h);
    float2 e = float2(span * invPeriod, 0.0f);

    float2 n0 = atlasTex.SampleLevel(wrapSmp, q, lod).rg - 0.5f;
    float2 x = atlasTex.SampleLevel(wrapSmp, q + e, lod).rg - atlasTex.SampleLevel(wrapSmp, q - e, lod).rg;
    float2 z = atlasTex.SampleLevel(wrapSmp, q + e.yx, lod).rg - atlasTex.SampleLevel(wrapSmp, q - e.yx, lod).rg;

    float power = 0.65f * travel / max(0.02f, span);
    float2 a = power * FocusProjection(x, r);
    float2 b = power * FocusProjection(z, r);

    float2 N = 0.48f * strength * n0;
    a -= r * N.x;
    b -= r * N.y;

    float trace = a.x + b.y;
    float J = 1.0f - trace + a.x * b.y - a.y * b.x;
    float flux = 1.0f + clamp(dot(N, L.xz) / max(0.25f, ly), -0.35f, 0.48f);
    float strain = dot(a, a) + dot(b, b);
    float stretch = 2.0f - 2.0f * trace + strain;

    float scatter = 0.176f + 0.055f * lod;
    float variance = scatter * scatter;
    float fold = variance / (variance * (stretch + variance + 0.42f) + J * J)
               - variance / (variance * (2.42f + variance) + 1.0f);
    float diffuse = trace * rsqrt(1.0f + trace * trace);
    float local = 1.0f + 0.58f * diffuse + 2.65f * fold;
    return lerp(1.0f, max(0.48f, flux * local), visible);
}

float3 AlpineScatter(
    float path,
    float drop,
    float3 bottom,
    float sediment,
    float agitation,
    float sunLit,
    float nightF,
    float overcast,
    float3 N,
    float3 V,
    float3 sunDir,
    WaterParamsGpu params)
{
    float clarity = max(0.25f, params.Clarity);
    float clearBasin = smoothstep(0.95f, 3.8f, drop) * (1.0f - sediment) * smoothstep(0.35f, 1.1f, params.Clarity);

    float3 dissolvedExt = float3(1.28f, 0.56f, 0.46f);
    float3 siltExt = float3(0.42f, 0.72f, 0.88f) * sediment;
    float3 extinction = dissolvedExt + siltExt - float3(0.05f, 0.04f, 0.08f) * clearBasin;

    float ly = max(0.15f, sunDir.y);
    float downPath = min(drop * lerp(1.193f, 1.0f / max(0.35f, sqrt(0.43722f + 0.56278f * ly * ly)), sunLit), path * 1.95f);
    float L = path + downPath;

    float3 lakeAbs = float3(0.298f, 0.058f, 0.044f);
    float3 tauClear = lakeAbs * L + 0.22f * path + 0.03f * drop;
    float3 transmission = exp(-lerp(extinction * L, tauClear, clearBasin * 0.42f) / clarity);

    float3 viewTrans = exp(-extinction * path / clarity);
    float3 veil = 1.0f - viewTrans;

    float3 tauRet = max(float3(0.0f, 0.0f, 0.0f), drop * (lakeAbs + 0.03f));
    float3 poly = 1.0f + tauRet * (5.8254f + tauRet * (2.6168f + 29.6214f * tauRet));
    float retW = smoothstep(0.04f, 0.40f, drop) * (1.0f - sediment * 0.55f);
    float3 bedRet = bottom * (poly / max(float3(0.25f, 0.25f, 0.25f), poly - 0.47459f * retW * min(bottom, float3(0.81f, 0.81f, 0.81f))));

    float3 glacialBase = float3(0.011f, 0.056f, 0.072f) + float3(0.032f, 0.128f, 0.122f) * exp(-0.68f * drop);
    float3 siltCol = float3(0.062f, 0.142f, 0.156f);
    float3 source = lerp(glacialBase, siltCol, sediment * (0.50f + 0.50f * overcast));
    float3 lightTint = lerp(
        float3(0.145f, 0.231f, 0.297f),
        lerp(float3(0.92f, 1.05f, 1.02f), params.SunColor * 1.08f, 0.38f),
        sunLit * (1.0f - nightF * 0.85f));
    source *= lightTint * (0.85f + 0.30f * agitation);

    float escape = smoothstep(0.105f, 0.78f, dot(V, N));
    float sunward = clamp(0.66f + 1.4f * dot(N.xz, sunDir.xz), 0.28f, 1.18f);
    float3 skyReturn = params.HazeColor * (0.028f + 0.018f * sunLit * sunward) * (1.0f - nightF * 0.72f);
    source += skyReturn * (0.28f + 0.72f * escape) * smoothstep(0.25f, 1.6f, drop);

    float emerge = lerp(0.93359f, 0.89f, sunLit);
    float3 refracted = bedRet * float3(1.02f, 1.015f, 0.955f) * lerp(viewTrans, transmission, 0.30f) * emerge;
    return source * veil + refracted;
}

float3 AeratedSubsurface(float3 water, float airLevel, float path, float3 N, float3 sunDir, float lit, float3 breakup)
{
    if (airLevel <= 0.015f)
    {
        return water;
    }
    float depth = clamp(path, 0.0f, 0.38f);
    float body = saturate(airLevel + 0.26f * dot(breakup - 0.5f, float3(0.48f, 0.52f, 0.62f)));
    float thick = max(0.0f, body - 0.22f);
    float tau = 42.0f * thick * thick * depth;
    float alpha = tau / (1.0f + tau);
    float face = clamp(0.63f + 0.78f * max(0.0f, dot(N, sunDir)), 0.32f, 1.42f);
    float3 mint = lerp(float3(0.014f, 0.056f, 0.058f), float3(0.065f, 0.185f, 0.162f), lit);
    float3 pearl = lerp(float3(0.115f, 0.175f, 0.185f), float3(0.39f, 0.54f, 0.50f), lit);
    float3 bounce = lerp(mint, pearl, 0.80f * smoothstep(0.42f, 0.92f, body));
    return lerp(water, bounce * face, alpha * 0.80f);
}

#ifdef WATER_WRITE_VELOCITY
WaterPsOut main(WaterVsOut input)
#else
float4 main(WaterVsOut input) : SV_Target0
#endif
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    StructuredBuffer<WaterParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    WaterParamsGpu params = paramsBuf[gRoot.ParamIndex];

    Texture2D<float4> hdrSnapshot = ResourceDescriptorHeap[gRoot.HdrSnapshotSrv];
    Texture2D<float> depthTex = ResourceDescriptorHeap[gRoot.DepthSrv];
    Texture2D<float4> atlasTex = ResourceDescriptorHeap[gRoot.AtlasSrv];

    SamplerState wrapSmp = SamplerDescriptorHeap[gRoot.WrapSamplerIdx];
    SamplerState clampSmp = SamplerDescriptorHeap[gRoot.ClampSamplerIdx];

    float2 invSize = float2(gRoot.InvWidth, gRoot.InvHeight);
    uint texW = 0u;
    uint texH = 0u;
    hdrSnapshot.GetDimensions(texW, texH);
    float2 texSize = (texW > 0u && texH > 0u)
        ? float2(float(texW), float(texH))
        : round(float2(1.0f / max(invSize.x, 1e-6f), 1.0f / max(invSize.y, 1e-6f)));
    int2 px = int2(input.Position.xy);
    float2 screenUv = input.Position.xy * invSize;

    float3 unrefractedRaw = hdrSnapshot.Load(int3(px, 0)).rgb;
    float3 unrefractedHdr = (any(isnan(unrefractedRaw)) || any(isinf(unrefractedRaw)))
        ? float3(0.0f, 0.0f, 0.0f)
        : max(unrefractedRaw, 0.0f);

    float rawDepth = depthTex.Load(int3(px, 0));
    float opticalDepth = 4.5f;
    float vertDepth = 4.5f;
    if (rawDepth > 0.0f)
    {
        float3 bgWorld = UnprojectWorld(screenUv, rawDepth, cam);
        opticalDepth = length(bgWorld - cam.CameraPos) - length(input.WorldPos - cam.CameraPos);
        vertDepth = input.WorldPos.y - bgWorld.y;
    }

    bool shouldDiscard = (opticalDepth <= 0.002f || vertDepth <= 0.001f);
    float safeOpticalDepth = max(opticalDepth, 0.002f);
    float safeVertDepth = max(vertDepth, 0.001f);
    float waterDepth = min(safeOpticalDepth, safeVertDepth);

    float3 camDelta = cam.CameraPos - input.WorldPos;
    float camDist = length(camDelta);
    float3 V_world = camDelta / max(0.001f, camDist);
    float detailFade = 1.0f - smoothstep(80.0f, 320.0f, camDist);
    float dualW = 1.0f - smoothstep(65.0f, 125.0f, camDist);

    float t = params.TimeSeconds;
    float vFlowSpeed = input.FlowParams.x;
    float vBankMask = input.FlowParams.y;
    float nightF = saturate(params.NightFactor);
    float overcast = clamp(params.Overcast, 0.15f, 1.0f);
    float windSpd = clamp(params.WindSpeedMps, 0.0f, 18.0f);
    float windForce = clamp(0.60f + windSpd * 0.095f, 0.50f, 1.45f);

    // Dual-phase flow advection at 1.65 Hz with spatial sinusoidal phase warp.
    float2 flowDir = input.FlowDir;
    float flenSq = dot(flowDir, flowDir);
    flowDir = (flenSq > 1e-8f) ? (flowDir * rsqrt(flenSq)) : float2(-0.59f, 0.81f);
    float flowRate = lerp(0.55f, 1.55f, vFlowSpeed) * params.FlowSpeed;
    float2 skin = flowDir * flowRate;

    const float rate = 1.65f;
    const float2 spanA = float2(0.19f, 0.09f);
    const float2 spanB = float2(-0.071f, 0.17f);
    float2 st = input.WorldPos.xz;
    // Continuous world-space derivatives hoisted before frac() and divergent branches.
    float2 stDx = ddx(st);
    float2 stDy = ddy(st);
    const float2 waveScale = float2(0.088f, 0.132f);
    const float2 swirlScale = float2(0.185f, 0.118f);
    float2 waveDx = stDx * waveScale;
    float2 waveDy = stDy * waveScale;
    float2 swirlDx = stDx * swirlScale;
    float2 swirlDy = stDy * swirlScale;
    float2 rotDx = float2(0.83f * stDx.x + 0.56f * stDx.y, -0.56f * stDx.x + 0.83f * stDx.y) * 0.26f;
    float2 rotDy = float2(0.83f * stDy.x + 0.56f * stDy.y, -0.56f * stDy.x + 0.83f * stDy.y) * 0.26f;
    float2 microDx = stDx * 0.58f;
    float2 microDy = stDy * 0.58f;

    float2 wavePhase = float2(dot(st, spanA), dot(st, spanB));
    float pOff = 0.112f * sin(wavePhase.x) + 0.063f * sin(wavePhase.y);
    float phase = frac(t * rate + 0.365f + pOff);
    float phaseB = frac(phase + 0.5f);
    float k = smoothstep(0.0f, 1.0f, abs(2.0f * phase - 1.0f));

    float2 drift = flowDir * 0.65f;
    float2 origin = st - drift * t;
    float2 travel = (skin - drift) / rate;
    float2 advA = origin - travel * (phase - 0.5f);
    float2 advB = origin - travel * (phaseB - 0.5f);

    float contrast = 0.72f * smoothstep(0.04f, 0.48f, vFlowSpeed) * smoothstep(0.02f, 0.40f, dot(travel, travel));
    float gain = FlowGain(k, contrast);

    float4 waveA = atlasTex.SampleGrad(wrapSmp, advA * waveScale, waveDx, waveDy);
    float4 waves = waveA;
    if (dualW > 0.005f)
    {
        float4 waveB = atlasTex.SampleGrad(wrapSmp, advB * waveScale, waveDx, waveDy);
        waves = lerp(waveA, waveB, k * dualW);
    }
    waves.rgb = 0.5f + (waves.rgb - 0.5f) * lerp(1.0f, gain, dualW);

    // Quarter-phase fine capillary/foam layer.
    float windLenSq = dot(params.WindDirXZ, params.WindDirXZ);
    float2 windDir = (windLenSq > 0.01f) ? (params.WindDirXZ * rsqrt(windLenSq)) : float2(0.7f, -0.7f);
    float2 rotSt = float2(0.83f * st.x + 0.56f * st.y, -0.56f * st.x + 0.83f * st.y);
    float pFine = frac(phase + 0.25f);
    float2 advFa = origin - travel * (pFine - 0.5f);
    float2 swirlUvA = advFa * swirlScale + (waves.rg - 0.5f) * 0.08f;
    float4 swirlA = atlasTex.SampleGrad(wrapSmp, swirlUvA, swirlDx, swirlDy);
    float4 swirls = swirlA;
    if (dualW > 0.005f)
    {
        float2 advFb = origin - travel * (frac(pFine + 0.5f) - 0.5f);
        float kFine = smoothstep(0.0f, 1.0f, abs(2.0f * pFine - 1.0f));
        float gainFine = FlowGain(kFine, contrast);
        float4 swirlB = atlasTex.SampleGrad(wrapSmp, advFb * swirlScale + (waves.rg - 0.5f) * 0.08f, swirlDx, swirlDy);
        swirls = lerp(swirlA, swirlB, kFine * dualW);
        swirls.rgb = 0.5f + (swirls.rgb - 0.5f) * lerp(1.0f, gainFine, dualW);
    }

    float2 slopeWorld = float2(0.0f, 0.0f);
    float crestVal = waves.b * 0.56f + swirls.b * 0.44f;
    float bubbleEdge = swirls.a;
    float4 windRip = float4(0.5f, 0.5f, 0.5f, 0.5f);

    if (detailFade > 0.01f)
    {
        windRip = atlasTex.SampleGrad(wrapSmp, rotSt * 0.26f - (flowDir * flowRate * 0.40f + windDir * windSpd * 0.08f) * t, rotDx, rotDy);
        float2 capSlope = (waves.rg - 0.5f) * 1.15f + (swirls.rg - 0.5f) * 0.95f + (windRip.rg - 0.5f) * (0.72f * windForce);
        if (camDist < 48.0f)
        {
            float4 micro = atlasTex.SampleGrad(wrapSmp, st * 0.58f + float2(t * 0.09f, -t * 0.16f) + (swirls.rg - 0.5f) * 0.06f, microDx, microDy);
            float mFade = 1.0f - smoothstep(18.0f, 48.0f, camDist);
            capSlope += (micro.rg - 0.5f) * (0.68f * windForce * mFade);
            bubbleEdge = lerp(swirls.a, micro.a, 0.40f * mFade);
        }
        slopeWorld = capSlope * (params.NormalStrength * lerp(0.26f, 1.0f, detailFade) * lerp(1.0f, 0.65f, vBankMask));

        float precip = saturate(params.PrecipIntensity);
        float rainWet = saturate(params.RainWetness);
        if (precip > 0.02f && rainWet > 0.05f && camDist < 42.0f)
        {
            float rainFade = precip * (1.0f - smoothstep(18.0f, 42.0f, camDist));
            float2 rp = st * 1.15f;
            float2 ri = floor(rp);
            float2 rf = frac(rp) - 0.5f;
            float2 rh = Hash22(ri);
            float2 dvec = rf - (rh - 0.5f) * 0.55f;
            float d = length(dvec);
            float age = frac(t * 2.1f + rh.x * 3.17f + rh.y * 5.41f);
            float radius = age * 0.48f;
            float ringT = (d - radius) / 0.06f;
            float ring = exp(-(ringT * ringT)) * (1.0f - age);
            float2 rdir = (d > 1e-4f) ? (dvec / d) : float2(0.0f, 0.0f);
            slopeWorld += rdir * (sin((d - radius) * 42.0f) * ring * 0.24f * rainFade);
        }
    }
    else
    {
        slopeWorld = (waves.rg - 0.5f) * (params.NormalStrength * 0.42f);
    }

    // Analytic Kelvin V-wake + frothy hull collar.
    float wakeFoam = 0.0f;
    float wakeAir = 0.0f;
    float2 wakeSlope = float2(0.0f, 0.0f);
    if (gRoot.WakeCount > 0u && camDist < 145.0f)
    {
        StructuredBuffer<WaterWakeGpu> wakeBuf = ResourceDescriptorHeap[gRoot.WakeSrv];
        for (uint wi = 0u; wi < gRoot.WakeCount; wi++)
        {
            WaterWakeGpu wk = wakeBuf[gRoot.WakeOffset + wi];
            float spd = wk.SpeedMps;
            if (!(spd > 0.0f))
            {
                continue;
            }
            float2 rel = st - wk.WorldPos.xz;
            if (abs(rel.x) > 16.5f || abs(rel.y) > 16.5f)
            {
                continue;
            }
            float d2 = dot(rel, rel);
            if (d2 > 272.25f || d2 < 0.005f)
            {
                continue;
            }

            float2 fwd = wk.ForwardXZ;
            float fwdLenSq = dot(fwd, fwd);
            fwd = (fwdLenSq > 1e-8f) ? (fwd * rsqrt(fwdLenSq)) : float2(0.0f, 1.0f);
            float2 right = float2(-fwd.y, fwd.x);
            float hullR = max(1.1f, wk.HullRadiusM);
            float dHull = sqrt(d2);
            float farFade = 1.0f - smoothstep(9.0f, 16.0f, dHull);

            float collarT = (dHull - hullR) / 0.62f;
            float collar = exp(-(collarT * collarT)) * 0.78f * farFade;
            float radEnv = exp(-dHull * 0.46f)
                * smoothstep(hullR * 0.45f, hullR * 1.1f, dHull)
                * farFade;
            float radPhase = dHull * 5.2f - t * 4.6f + wk.Phase;
            float2 radDir = rel / dHull;
            wakeSlope += radDir * (cos(radPhase) * radEnv * 0.14f);
            float collarLace = smoothstep(0.16f, 0.74f, (1.0f - bubbleEdge) * 0.72f + crestVal * 0.52f);
            wakeFoam = max(wakeFoam, collar * (0.40f + 0.60f * collarLace) + max(0.0f, sin(radPhase)) * radEnv * 0.18f);
            wakeAir = max(wakeAir, collar * 0.70f + radEnv * 0.28f);

            float along = dot(rel, fwd);
            if (spd > 0.35f && along < 0.5f)
            {
                float sideSigned = dot(rel, right);
                float side = abs(sideSigned);
                float trail = max(0.0f, -along);
                float vHalf = hullR * 0.55f + trail * 0.39f + (waves.r - 0.5f) * (0.18f + trail * 0.08f);
                float armD = side - vHalf;
                float armWidth = 1.65f / (1.0f + trail * 0.09f);
                float armEnv = exp(-armD * armD * armWidth)
                    * exp(-trail * 0.155f)
                    * smoothstep(0.35f, 2.8f, spd)
                    * smoothstep(0.0f, 1.1f, trail)
                    * farFade;
                float vPhase = abs(armD) * 4.2f - t * 5.0f - trail * 1.4f;
                float sgn = (sideSigned >= 0.0f) ? 1.0f : -1.0f;
                float2 armRaw = right * sgn - fwd * 0.40f;
                float2 armN = armRaw * rsqrt(max(1e-6f, dot(armRaw, armRaw)));
                wakeSlope += armN * clamp(cos(vPhase) * armEnv * 0.24f, -0.24f, 0.24f);

                float churnLace = smoothstep(0.16f, 0.74f, (1.0f - bubbleEdge) * 0.78f + waves.b * 0.52f + (windRip.b - 0.5f) * 0.32f);
                float centerWash = exp(-side * side / max(0.5f, vHalf * vHalf * 0.70f))
                    * exp(-trail * 0.19f) * farFade * smoothstep(0.35f, 2.8f, spd);
                wakeFoam = max(wakeFoam, armEnv * (0.24f + 0.76f * churnLace) * (0.52f + 0.48f * max(0.0f, sin(vPhase))));
                wakeAir = max(wakeAir, max(armEnv * 0.85f, centerWash * 0.65f));
            }
        }
    }

    float geomNLenSq = dot(input.WorldNormal, input.WorldNormal);
    float3 geomN = (geomNLenSq > 1e-8f) ? (input.WorldNormal * rsqrt(geomNLenSq)) : float3(0.0f, 1.0f, 0.0f);
    float3 wnRaw = geomN + float3(-slopeWorld.x - wakeSlope.x, 0.0f, -slopeWorld.y - wakeSlope.y);
    float3 waterWn = wnRaw * rsqrt(max(1e-6f, dot(wnRaw, wnRaw)));

    // Unconditional subpixel normal variance evaluation before any discard/branch.
    float3 nx = ddx(waterWn);
    float3 ny = ddy(waterWn);
    float normVar = clamp(dot(nx, nx) + dot(ny, ny), 0.0f, 0.12f);

    // Two-sample inverse-depth ray-bed chord refraction over HDR snapshot.
    float3 refrRay = refract(-V_world, waterWn, 0.7502f);
    if (dot(refrRay, refrRay) < 1e-6f)
    {
        refrRay = -V_world;
    }

    float waterClipW = mul(float4(input.WorldPos, 1.0f), cam.ViewProjUnjittered).w;
    float refrPath = min(safeOpticalDepth, 4.5f);
    float2 refrUv = screenUv;
    float chordW = 1.0f - smoothstep(60.0f, 95.0f, camDist);
    if (chordW > 0.005f)
    {
        float rayDist = min(waterDepth, 4.5f) / max(0.52f, -refrRay.y);
        float3 projWorld = input.WorldPos + refrRay * rayDist;
        float4 baseClip = mul(float4(input.WorldPos, 1.0f), cam.ViewProjJittered);
        float4 projClip = mul(float4(projWorld, 1.0f), cam.ViewProjJittered);
        float2 projNdc = projClip.xy / max(0.001f, projClip.w);
        float2 projUv = float2(projNdc.x * 0.5f + 0.5f, 0.5f - projNdc.y * 0.5f);
        float2 toBed = projUv - screenUv;
        float edgeMask = AvailableRefraction(screenUv, toBed);
        float2 probeUv = clamp(screenUv + toBed * edgeMask, 0.5f * invSize, 1.0f - 0.5f * invSize);
        float closestT = SampleViewDepth(depthTex, probeUv, cam, waterClipW, texSize);
        float behindMask = step(0.001f, projClip.w);
        float valid = smoothstep(0.009f, 0.12f, closestT) * behindMask;
        float dw = projClip.w - baseClip.w;
        float2 hit = BedIntersection(safeOpticalDepth, closestT, baseClip.w, dw, edgeMask);
        float stepLen = hit.y * baseClip.w / max(0.001f, baseClip.w + (1.0f - hit.y) * dw);
        float chordPath = lerp(min(rayDist, safeOpticalDepth), rayDist * min(1.75f, stepLen), valid * smoothstep(0.045f, 0.64f, edgeMask));
        refrPath = lerp(refrPath, chordPath, chordW);
        float stepClamp = saturate(hit.x);
        refrUv = clamp(screenUv + toBed * edgeMask * stepClamp * chordW * behindMask, 0.5f * invSize, 1.0f - 0.5f * invSize);
    }
    float refrDrop = clamp(refrPath * max(0.52f, -refrRay.y), 0.0f, 10.0f);

    // Resolve lighting & PSSM shadow from FrameLightingDataGpu (or fallback params).
    float3 sunDirRaw = params.SunDir;
    float3 sunDir = (dot(sunDirRaw, sunDirRaw) > 1e-6f) ? normalize(sunDirRaw) : normalize(float3(0.41f, 0.59f, 0.69f));
    float3 sunRadiance = params.SunColor;
    float shadow = 1.0f;
    float iblIntensity = 1.0f;
    float3 iblTint = float3(1.0f, 1.0f, 1.0f);
    uint pmremSrv = INVALID_BINDLESS;
    uint irradianceSrv = INVALID_BINDLESS;
    uint pmremMipCount = 0u;
    float skyVis = 1.0f;

    if (gRoot.FrameLightingSrv != INVALID_BINDLESS)
    {
        StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
        FrameLightingDataGpu fl = flBuf[0];
        iblTint = fl.IblTint;
        pmremSrv = fl.PmremSrv;
        irradianceSrv = fl.IrradianceSrv;
        pmremMipCount = fl.PmremMipCount;

        if (fl.ShadowDataSrv != INVALID_BINDLESS)
        {
            StructuredBuffer<ShadowDataGpu> sdBuf = ResourceDescriptorHeap[fl.ShadowDataSrv];
            ShadowDataGpu sd = sdBuf[0];
            float3 sdDir = sd.LightDirAndNormalOffset.xyz;
            if (sd.LightColorAndIntensity.w > 0.0f)
            {
                sunRadiance = sd.LightColorAndIntensity.rgb * sd.LightColorAndIntensity.w;
            }
            if (dot(sdDir, sdDir) > 1e-6f)
            {
                sunDir = normalize(sdDir);
                shadow = SampleShadowCascade(sd, input.WorldPos, geomN, waterClipW, input.Position.xy, gRoot.ClampSamplerIdx);
            }
            iblIntensity = sd.IblIntensity;
        }

        if (fl.HeightOccSrv != INVALID_BINDLESS || fl.SkyVisSrv != INVALID_BINDLESS)
        {
            float2 skyUv = (input.WorldPos.xz - fl.SkyVisWorldMinXZ) * fl.SkyVisWorldInvSizeXZ;
            if (all(skyUv >= 0.0f) && all(skyUv <= 1.0f))
            {
                float roofFactor = 1.0f;
                if (fl.HeightOccSrv != INVALID_BINDLESS)
                {
                    Texture2D<float> heightOccTex = ResourceDescriptorHeap[fl.HeightOccSrv];
                    float roofY = heightOccTex.SampleLevel(clampSmp, skyUv, 0.0f);
                    if (roofY > input.WorldPos.y + 0.50f)
                    {
                        roofFactor = lerp(1.0f, 0.14f, smoothstep(0.50f, 2.20f, roofY - input.WorldPos.y));
                    }
                }

                float horizonVis = 1.0f;
                if (fl.SkyVisSrv != INVALID_BINDLESS)
                {
                    Texture2D<float4> skyVisTex = ResourceDescriptorHeap[fl.SkyVisSrv];
                    float4 hSin = skyVisTex.SampleLevel(clampSmp, skyUv, 0.0f);
                    float4 w = float4(max(waterWn.x, 0.15f), max(-waterWn.x, 0.15f), max(waterWn.z, 0.15f), max(-waterWn.z, 0.15f));
                    w /= dot(w, 1.0f);
                    horizonVis = saturate(1.0f - dot(hSin, w) * 0.85f);
                }

                skyVis = clamp(roofFactor * lerp(0.25f, 1.0f, horizonVis), 0.10f, 1.0f);
            }
        }
    }

    // Receiver-space regularized Jacobian caustics (ddx/ddy hoisted inside BedFocus above any discard).
    float sunElevLit = smoothstep(-0.02f, 0.14f, sunDir.y) * (1.0f - nightF * 0.90f) * (0.35f + 0.65f * overcast);
    float3 bedPt = input.WorldPos + refrRay * min(refrPath, 3.5f);
    float caustic = BedFocus(
        atlasTex,
        wrapSmp,
        bedPt.xz,
        refrDrop,
        windForce * (0.70f + 0.30f * vFlowSpeed),
        sunDir,
        sunElevLit * shadow,
        camDist,
        t);

    // All ddx/ddy derivatives have now been evaluated unconditionally; safe to discard dry/occluded pixels.
    if (shouldDiscard)
    {
        discard;
    }

    // Foreground-blocker-safe HDR Snell refraction sample.
    int2 maxCoord = max(int2(0, 0), int2(texSize) - int2(1, 1));
    int2 refrPx = clamp(int2(refrUv * texSize), int2(0, 0), maxCoord);
    float rawZRefr = depthTex.Load(int3(refrPx, 0));
    bool validRefr = false;
    if (rawZRefr > 0.0f)
    {
        float3 refrWorld = UnprojectWorld(refrUv, rawZRefr, cam);
        float refrOpticalDepth = length(refrWorld - cam.CameraPos) - length(input.WorldPos - cam.CameraPos);
        float refrVertDepth = input.WorldPos.y - refrWorld.y;
        validRefr = (refrOpticalDepth > 0.002f && refrVertDepth > 0.001f);
    }

    // Point-load refrPx matching the exact depth texel validated above to avoid bilinear bleed across foreground silhouettes.
    float3 refrSampleRaw = validRefr ? hdrSnapshot.Load(int3(refrPx, 0)).rgb : unrefractedHdr;
    float3 bottomHdr = (any(isnan(refrSampleRaw)) || any(isinf(refrSampleRaw)))
        ? unrefractedHdr
        : max(refrSampleRaw, 0.0f);

    // Three-band glacial absorption + internal surface return polynomial + caustics.
    float sediment = clamp(0.16f + 0.24f * vFlowSpeed + 0.16f * (1.0f - overcast), 0.0f, 0.56f);
    float agitation = clamp(vFlowSpeed * 0.85f + wakeAir, 0.0f, 1.0f);
    float3 causticTint = max(0.0f, caustic - 1.0f) * params.SunColor * (0.32f * exp(-0.62f * refrDrop));
    float3 waterBody = AlpineScatter(
        refrPath,
        refrDrop,
        bottomHdr,
        sediment,
        agitation,
        sunElevLit,
        nightF,
        overcast,
        waterWn,
        V_world,
        sunDir,
        params) + causticTint;

    // Aerated subsurface bubbles.
    float shoreBand = (1.0f - smoothstep(0.015f, 0.42f, waterDepth)) * smoothstep(0.002f, 0.022f, waterDepth);
    float airLevel = max(wakeAir, max(shoreBand * 0.72f, smoothstep(0.50f, 0.95f, vFlowSpeed) * 0.40f * crestVal));
    waterBody = AeratedSubsurface(waterBody, airLevel, refrPath, waterWn, sunDir, sunElevLit * 0.82f, float3(waves.b, swirls.b, windRip.b));

    // Pier / bank / boulder contact darkening meniscus.
    float contactShade = 0.24f * (1.0f - smoothstep(0.01f, 0.16f, safeOpticalDepth)) * (1.0f - wakeFoam * 0.65f);
    waterBody *= 1.0f - contactShade * float3(0.96f, 0.88f, 0.78f);

    // Lacy Voronoi cellular foam along piers, banks, rapids, and wakes.
    float weave = (swirls.b - 0.5f) * 0.62f + (waves.b - 0.5f) * 0.48f + (windRip.b - 0.5f) * 0.25f;
    float voronoiWeb = 1.0f - smoothstep(0.08f, 0.48f, bubbleEdge);
    float shoreLace = smoothstep(0.30f, 0.82f, voronoiWeb * 0.74f + weave + shoreBand * 0.46f);
    float shoreFoam = shoreBand * shoreLace * 0.68f;
    float rapidMask = smoothstep(0.45f, 0.95f, vFlowSpeed) * detailFade;
    float rapidFoam = rapidMask * smoothstep(0.48f, 0.88f, crestVal + voronoiWeb * 0.40f - 0.14f) * 0.44f;
    float foam = saturate(max(shoreFoam + rapidFoam, wakeFoam));

    // Exact dielectric Fresnel for water (n = 1.333).
    float ndotv = saturate(dot(waterWn, V_world));
    float fresnel = FilmFresnel(ndotv, refrPath);

    float shoreAlpha = smoothstep(0.0f, 0.055f, waterDepth);
    float apronFade = 1.0f - smoothstep(0.80f, 1.0f, vBankMask) * (1.0f - smoothstep(0.04f, 0.16f, waterDepth));
    float blendAlpha = saturate(shoreAlpha * apronFade);
    if (blendAlpha < 0.005f)
    {
        discard;
    }

    float baseRough = lerp(0.065f, 0.14f, saturate(camDist / 240.0f));
    float3 reflRaw = reflect(-V_world, waterWn);
    float3 reflDir = normalize(float3(reflRaw.x, max(reflRaw.y, 0.02f), reflRaw.z));

    float3 skyRefl;
    float3 skyAmbient;
    if (pmremSrv != INVALID_BINDLESS)
    {
        TextureCube<float4> pmremTex = ResourceDescriptorHeap[NonUniformResourceIndex(pmremSrv)];
        float maxMip = max(float(pmremMipCount) - 1.0f, 0.0f);
        skyRefl = pmremTex.SampleLevel(clampSmp, reflDir, baseRough * maxMip).rgb * (iblTint * skyVis * iblIntensity);
        if (irradianceSrv != INVALID_BINDLESS)
        {
            TextureCube<float4> irrTex = ResourceDescriptorHeap[NonUniformResourceIndex(irradianceSrv)];
            skyAmbient = irrTex.SampleLevel(clampSmp, waterWn, 0.0f).rgb * (iblTint * skyVis * iblIntensity);
        }
        else
        {
            skyAmbient = pmremTex.SampleLevel(clampSmp, waterWn, maxMip).rgb * (iblTint * skyVis * iblIntensity);
        }
    }
    else
    {
        float skyMix = smoothstep(-0.05f, 0.65f, reflDir.y);
        float3 horizonCol = lerp(float3(0.18f, 0.28f, 0.42f), params.HazeColor * 0.85f, 0.5f);
        float3 zenithCol = float3(0.14f, 0.32f, 0.68f);
        skyRefl = lerp(horizonCol, zenithCol, skyMix) * (1.0f - nightF * 0.82f) * (iblTint * skyVis * iblIntensity);
        float hemi = 0.5f + 0.5f * waterWn.y;
        skyAmbient = lerp(float3(0.06f, 0.09f, 0.14f), float3(0.24f, 0.30f, 0.42f), hemi) * (1.0f - nightF * 0.82f) * (iblTint * skyVis * iblIntensity);
    }

    float3 waterCol = lerp(waterBody, skyRefl, fresnel);

    float ndl = max(dot(waterWn, sunDir), 0.0f);
    float3 foamLit = params.FoamColor * (sunRadiance * (ndl * shadow * sunElevLit / PI) + skyAmbient);
    waterCol = lerp(waterCol, foamLit, foam);

    // Finite solar disk GGX + 4-lobe evening solar sky-arc glint.
    float waterMask = saturate(1.0f - foam);
    if (waterMask > 0.001f)
    {
        float nv = max(dot(waterWn, V_world), 0.001f);
        float3 R = 2.0f * nv * waterWn - V_world;
        float ldotr = saturate(dot(R, sunDir));
        float3 toRay = R - sunDir * ldotr;
        const float sunRad = 0.00465f;
        float3 closestRaw = sunDir + toRay * min(1.0f, sunRad * rsqrt(max(1e-6f, dot(toRay, toRay))));
        float3 closest = closestRaw * rsqrt(max(1e-6f, dot(closestRaw, closestRaw)));
        float3 hSum = V_world + closest;
        float3 H = hSum * rsqrt(max(1e-6f, dot(hSum, hSum)));
        float nh = max(dot(waterWn, H), 0.0f);
        float hv = max(dot(H, V_world), 0.0f);
        float f1 = saturate(1.0f - hv);
        float f2 = f1 * f1;
        float specFresnel = 0.0204f + 0.9796f * (f2 * f2 * f1);

        float roughness = lerp(baseRough, 0.88f, foam);
        float a = 0.018f + 0.048f * roughness;
        float aa = a * a + min(0.0055f, 0.075f * normVar);
        float denom = nh * nh * (aa - 1.0f) + 1.0f;
        float D = aa / max(1e-5f, PI * denom * denom);
        float specMask = smoothstep(0.001f, 0.08f, ndl) * smoothstep(0.0f, 0.045f, nv);
        float spec = min(14.0f, D * specFresnel * 0.24f / max(0.18f, nv)) * specMask * shadow;

        float spread = (1.0f - smoothstep(0.18f, 0.44f, sunDir.y)) * sunElevLit;
        float hazeArc = 0.0f;
        if (sunDir.y > -0.02f && spread > 0.001f && R.y > -0.02f)
        {
            float2 rXz = R.xz + float2(1e-5f, 1e-5f);
            float2 sXz = sunDir.xz + float2(1e-5f, 1e-5f);
            rXz *= rsqrt(max(1e-10f, dot(rXz, rXz)));
            sXz *= rsqrt(max(1e-10f, dot(sXz, sXz)));
            float phi = saturate(dot(rXz, sXz));
            float elev = R.y - 0.62f * sunDir.y;
            float logPhi = log2(max(1e-6f, phi));
            float e2 = -1.442695f * elev * elev;
            float4 hl = exp2(float4(15.0f, 56.0f, 68.0f, 128.0f) * logPhi + float4(48.0f, 1100.0f, 16.0f, 320.0f) * e2);
            float penumbra = 0.42f + 0.58f * shadow;
            hazeArc = dot(hl, float4(0.055f, 0.36f, 0.22f, 0.28f)) * (specFresnel * 1.65f + 0.02f) * spread * penumbra;
            hazeArc = min(3.0f, hazeArc);
        }

        waterCol += sunRadiance * (spec + hazeArc) * waterMask;
    }

    float3 finalRgb = lerp(unrefractedHdr, waterCol, blendAlpha);
    if (!all(isfinite(finalRgb)))
    {
        finalRgb = all(isfinite(unrefractedHdr)) ? unrefractedHdr : float3(0.0f, 0.0f, 0.0f);
    }
    finalRgb = clamp(finalRgb, 0.0f, 65504.0f);

#ifdef WATER_WRITE_VELOCITY
    WaterPsOut o;
    o.Color = float4(finalRgb, 1.0f);
    o.Velocity = Fensalir_ComputeVelocityUv(input.CurrClip, input.PrevClip);
    return o;
#else
    return float4(finalRgb, 1.0f);
#endif
}
