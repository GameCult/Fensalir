// SM 6.6 Bindless port of Rust to Dust terrain_surface.gdshader (Pixel Stage).
// LEADR roughness broadening + AO, combat crater/scorch/rubble scar blending,
// slope-based rock/turf/sand/snow splat & biplanar side walls, 4-split PSSM + IBL +
// GTAO + ContactShadow, outputting to Fensalir v2 4-RT G-Buffer MRT.

#include "BrdfCommon.hlsl"

static const uint INVALID_BINDLESS = 0xffffffffu;
static const uint CASCADE_COUNT = 4u;
static const uint PCF_TAPS = 16u;

struct TerrainRootConstants
{
    uint FrameCameraSrv;      // 0
    uint FrameLightingSrv;    // 1
    uint TerrainParamsSrv;    // 2
    uint VertexBufferSrv;     // 3
    uint IndexBufferSrv;      // 4
    uint AnisoWrapSampler;    // 5
    uint LinearClampSampler;  // 6
    uint Pad0;                // 7
};

ConstantBuffer<TerrainRootConstants> gRoot : register(b0);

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

struct FrameLightingDataGpu
{
    uint IrradianceSrv;
    uint PmremSrv;
    uint BrdfLutSrv;
    uint PmremMipCount;
    uint ShadowDataSrv;
    uint AoSrv;
    uint ContactShadowSrv;
    uint LightBufferSrv;
    uint TileLightHeaderSrv;
    uint TileLightIndicesSrv;
    uint TileCountX;
    uint LightCount;
    uint ViewportWidth;
    uint ViewportHeight;
    uint Pad0;
    uint Pad1;
    uint SkyVisSrv;
    uint HeightOccSrv;
    float2 SkyVisWorldMinXZ;
    float2 SkyVisWorldInvSizeXZ;
    uint PadSkyVis0;
    uint PadSkyVis1;
    float3 IblTint;
    float PadSkyVis;
    uint   ZoneTintSrv;
    float  ZoneLodLow;
    float  ZoneLodHigh;
    float  ZoneSkyBoost;
    float2 ZoneWorldMinXZ;
    float2 ZoneWorldInvSizeXZ;
    float  ZoneIntensity;
    float  ZonePad0;
    float  ZonePad1;
    float  ZonePad2;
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

struct TerrainSurfaceParams
{
    float4 tileOriginSizeInner;
    float4 leafOriginSizeQuads;
    float4 neighborQuads;
    float4 morphTexGutter;
    float4 demInfo;             // x=demMinY, y=demScaleSpan, z=mapSize, w=demGridRes
    float4 boundsAndFlags;
    uint4 srvFlags;             // x=isSion, y=baseDemSrv, z=deltaHeightSrv, w=deltaAlbedoSrv
    uint4 leadrAndShadow;       // x=leadrM1Srv, y=leadrM2Srv, z=shadowDataSrv, w=hasBaseDem
    float4 timeAndSun;
    float4 baseTintAndSnowY;
};

struct PsIn
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 MacroNormal : TEXCOORD1;
    float2 PatchUv : TEXCOORD2;
    float ViewDepth : TEXCOORD3;
    float4 CurrClip : TEXCOORD4;
    float4 PrevClip : TEXCOORD5;
};

struct PsOut
{
    float4 Color : SV_Target0;
    float2 Velocity : SV_Target1;
    float4 NormalRoughness : SV_Target2;
    float4 AlbedoMetallic : SV_Target3;
};

float3 SafeNormalize(float3 v, float3 fallback)
{
    float len2 = dot(v, v);
    return (len2 > 1e-12f && isfinite(len2)) ? (v * rsqrt(len2)) : fallback;
}

float hash21(float2 p)
{
    p = frac(p * float2(123.34f, 456.21f));
    p += dot(p, p + 45.32f);
    return frac(p.x * p.y);
}

float valueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0f - 2.0f * f);
    return lerp(
        lerp(hash21(i), hash21(i + float2(1.0f, 0.0f)), u.x),
        lerp(hash21(i + float2(0.0f, 1.0f)), hash21(i + float2(1.0f, 1.0f)), u.x),
        u.y);
}

float fbm3(float2 p)
{
    float v = 0.55f * valueNoise(p);
    v += 0.30f * valueNoise(p * 2.17f + float2(13.7f, 7.3f));
    v += 0.15f * valueNoise(p * 4.53f + float2(5.1f, 19.4f));
    return v;
}

float2 toBakedUvWorld(float2 worldXz, TerrainSurfaceParams tp)
{
    float2 tileUv = (worldXz - tp.tileOriginSizeInner.xy) / max(1.0f, tp.tileOriginSizeInner.z);
    float2 bakedPx = clamp(
        tileUv * tp.tileOriginSizeInner.w + tp.morphTexGutter.w,
        float2(0.5f, 0.5f),
        float2(tp.morphTexGutter.z - 0.5f, tp.morphTexGutter.z - 0.5f));
    return bakedPx / max(1.0f, tp.morphTexGutter.z);
}

float2 VogelDisk(uint sampleIdx, uint sampleCount, float phi)
{
    float r = sqrt((float(sampleIdx) + 0.5f) / float(sampleCount));
    float theta = float(sampleIdx) * 2.39996323f + phi;
    return float2(cos(theta), sin(theta)) * r;
}

float SamplePssmShadow(ShadowDataGpu sd, float3 worldPos, float3 worldNormal, float viewDepth, float2 screenPos)
{
    if (sd.ShadowMapSrv == INVALID_BINDLESS)
    {
        return 1.0f;
    }

    uint cascade = CASCADE_COUNT - 1u;
    [unroll]
    for (uint c = 0u; c < CASCADE_COUNT; c++)
    {
        if (viewDepth <= sd.SplitDistances[c])
        {
            cascade = c;
            break;
        }
    }

    float3 biasedPos = worldPos + worldNormal * (sd.LightDirAndNormalOffset.w * (1.0f + float(cascade) * 0.5f));
    float4 lClip = mul(float4(biasedPos, 1.0f), sd.LightViewProj[cascade]);
    if (lClip.w <= 1e-5f)
    {
        return 1.0f;
    }
    float3 lNdc = lClip.xyz / lClip.w;
    float2 sUv = lNdc.xy * float2(0.5f, -0.5f) + 0.5f;
    if (sUv.x < 0.0f || sUv.x > 1.0f || sUv.y < 0.0f || sUv.y > 1.0f || lNdc.z < 0.0f || lNdc.z > 1.0f)
    {
        return 1.0f;
    }

    Texture2DArray<float> shadowMap = ResourceDescriptorHeap[sd.ShadowMapSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];
    float mapSize = max(256.0f, sd.ShadowMapSize);
    float texel = 1.0f / mapSize;
    float radius = texel * (1.75f + float(cascade) * 0.5f);
    float phi = frac(sin(dot(screenPos, float2(12.9898f, 78.233f))) * 43758.5453f) * 6.2831853f;
    float receiverZ = lNdc.z - sd.DepthBias * (1.0f + float(cascade) * 0.45f);

    float lit = 0.0f;
    [unroll]
    for (uint i = 0u; i < PCF_TAPS; i++)
    {
        float2 off = VogelDisk(i, PCF_TAPS, phi) * radius;
        float stored = shadowMap.SampleLevel(clampSamp, float3(sUv + off, float(cascade)), 0.0f);
        lit += (receiverZ <= stored) ? 1.0f : 0.0f;
    }
    return lit / float(PCF_TAPS);
}

PsOut main(PsIn input)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
    StructuredBuffer<TerrainSurfaceParams> tpBuf = ResourceDescriptorHeap[gRoot.TerrainParamsSrv];

    PbrFrameCameraGpu cam = camBuf[0];
    FrameLightingDataGpu fl = flBuf[0];
    TerrainSurfaceParams tp = tpBuf[0];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];

    float3 wp = input.WorldPos;
    float3 camVec = cam.CameraPos - wp;
    float camLen2 = dot(camVec, camVec);
    float camDist = (camLen2 > 1e-12f && isfinite(camLen2)) ? sqrt(camLen2) : 0.0f;
    float3 viewDir = SafeNormalize(camVec, float3(0.0f, 1.0f, 0.0f));

    float3 worldNormal = SafeNormalize(input.MacroNormal, float3(0.0f, 1.0f, 0.0f));
    bool isSion = (tp.srvFlags.x != 0u);
    bool hasDelta = (tp.boundsAndFlags.z > 0.5f) && (tp.srvFlags.z != INVALID_BINDLESS);

    float4 mat = float4(0.0f, 0.88f, 0.0f, 0.0f);
    float3 deltaAlb = float3(0.434f, 0.214f, 0.078f);
    if (hasDelta)
    {
        float2 tileUv = (wp.xz - tp.tileOriginSizeInner.xy) / max(1.0f, tp.tileOriginSizeInner.z);
        if (tileUv.x >= 0.0f && tileUv.x <= 1.0f && tileUv.y >= 0.0f && tileUv.y <= 1.0f)
        {
            float2 bakedUv = toBakedUvWorld(wp.xz, tp);
            Texture2D<float4> deltaH = ResourceDescriptorHeap[tp.srvFlags.z];
            mat = deltaH.SampleLevel(clampSamp, bakedUv, 0.0f);
            if (tp.srvFlags.w != INVALID_BINDLESS)
            {
                Texture2D<float4> deltaA = ResourceDescriptorHeap[tp.srvFlags.w];
                deltaAlb = deltaA.SampleLevel(clampSamp, bakedUv, 0.0f).rgb;
            }

            // Refine macro normal with fine delta height gradient
            if (abs(mat.r) > 0.005f && camDist < 150.0f)
            {
                float stepM = 0.5f;
                float dR = deltaH.SampleLevel(clampSamp, toBakedUvWorld(wp.xz + float2(stepM, 0.0f), tp), 0.0f).r;
                float dU = deltaH.SampleLevel(clampSamp, toBakedUvWorld(wp.xz + float2(0.0f, stepM), tp), 0.0f).r;
                float3 dGrad = float3((dR - mat.r) / stepM, 0.0f, (dU - mat.r) / stepM);
                worldNormal = SafeNormalize(worldNormal - (dGrad - worldNormal * dot(worldNormal, dGrad)), worldNormal);
            }
        }
    }

    float scorch = saturate(mat.b);
    float deltaMask = saturate(mat.a);
    float craterW = 1.0f - smoothstep(-0.35f, -0.08f, mat.r);

    // LEADR slope moments: roughness broadening + micro-shadow AO
    float leadrAo = 1.0f;
    float slopeVar = 0.0f;
    bool hasLeadr = (tp.boundsAndFlags.w > 0.5f)
        && (tp.leadrAndShadow.x != INVALID_BINDLESS)
        && (tp.leadrAndShadow.y != INVALID_BINDLESS);
    if (hasLeadr)
    {
        float mapSize = max(1.0f, tp.demInfo.z);
        float halfArena = mapSize * 0.5f;
        float2 leadrUv = saturate((wp.xz + halfArena) / mapSize);
        Texture2D<float2> leadrM1 = ResourceDescriptorHeap[tp.leadrAndShadow.x];
        Texture2D<float4> leadrM2 = ResourceDescriptorHeap[tp.leadrAndShadow.y];
        float2 m1 = leadrM1.Sample(clampSamp, leadrUv);
        float4 m2 = leadrM2.Sample(clampSamp, leadrUv);
        float validG = saturate(m2.w);
        if (validG > 0.02f)
        {
            float3 nLeadr = SafeNormalize(float3(-m1.x, 1.0f, -m1.y), float3(0.0f, 1.0f, 0.0f));
            float vx = max(0.0f, m2.x - m1.x * m1.x);
            float vy = max(0.0f, m2.y - m1.y * m1.y);
            float scarKeep = 1.0f - smoothstep(0.06f, 0.16f, deltaMask);
            slopeVar = (vx + vy) * validG * scarKeep;
            float nWeight = validG * scarKeep * smoothstep(18.0f, 75.0f, camDist);
            worldNormal = SafeNormalize(lerp(worldNormal, nLeadr, nWeight * 0.65f), worldNormal);
            leadrAo = 1.0f / (1.0f + 0.72f * sqrt(slopeVar));
        }
    }

    // Procedural biplanar rock / turf / sand / snow splat matching RtD palette
    float slopeSteep = saturate(1.0f - worldNormal.y);
    float sideW = 1.0f - smoothstep(0.48f, 0.78f, worldNormal.y);
    float macroN = fbm3(wp.xz * 0.045f);
    float detailN = fbm3(wp.xz * 0.55f);
    float microGrit = valueNoise(wp.xz * 3.8f);
    float sideStrata = fbm3(float2((abs(worldNormal.x) > abs(worldNormal.z) ? wp.z : wp.x) * 0.18f, wp.y * 0.45f));

    float3 alb;
    float baseRough = 0.86f;
    if (isSion)
    {
        float3 turfDark = float3(0.068f, 0.098f, 0.038f);
        float3 turfWarm = float3(0.128f, 0.148f, 0.056f);
        float3 turfCol = lerp(turfDark, turfWarm, macroN * 0.65f + detailN * 0.35f);

        float3 rockTop = lerp(float3(0.20f, 0.195f, 0.19f), float3(0.33f, 0.31f, 0.28f), detailN);
        float3 rockSide = lerp(float3(0.16f, 0.165f, 0.175f), float3(0.31f, 0.29f, 0.27f), sideStrata);
        float3 rockCol = lerp(rockTop, rockSide, sideW);

        float rockW = smoothstep(0.14f, 0.36f, slopeSteep);
        alb = lerp(turfCol, rockCol, rockW);

        float snowY = tp.baseTintAndSnowY.w;
        float snowW = smoothstep(snowY - 6.0f, snowY + 8.0f, wp.y) * smoothstep(0.45f, 0.78f, worldNormal.y);
        float3 snowCol = lerp(float3(0.76f, 0.82f, 0.90f), float3(0.92f, 0.95f, 0.99f), detailN);
        alb = lerp(alb, snowCol, snowW * 0.92f);
        baseRough = lerp(lerp(0.84f, 0.88f, rockW), 0.56f, snowW);
    }
    else
    {
        float3 sandLo = float3(0.395f, 0.190f, 0.068f);
        float3 sandHi = float3(0.475f, 0.238f, 0.090f);
        float3 sandCol = lerp(sandLo, sandHi, macroN * 0.7f + detailN * 0.3f);
        float3 mesaCol = lerp(float3(0.185f, 0.048f, 0.023f), float3(0.265f, 0.088f, 0.044f), sideStrata);
        alb = lerp(sandCol, mesaCol, smoothstep(0.16f, 0.42f, slopeSteep));
        baseRough = 0.89f;
    }

    alb *= lerp(0.88f, 1.12f, microGrit);

    // Blend combat craters, scorch marks, and rubble talus scars
    if (deltaMask > 0.002f)
    {
        float3 scarred = deltaAlb * lerp(0.78f, 1.22f, detailN);
        alb = lerp(alb, scarred, deltaMask);
    }
    alb *= (1.0f - 0.34f * scorch);

    // Subtle micro-normal perturbation from terrain grit/strata
    float nX = valueNoise(wp.xz * 2.2f + float2(0.15f, 0.0f)) - valueNoise(wp.xz * 2.2f - float2(0.15f, 0.0f));
    float nZ = valueNoise(wp.xz * 2.2f + float2(0.0f, 0.15f)) - valueNoise(wp.xz * 2.2f - float2(0.0f, 0.15f));
    float microFade = 1.0f - smoothstep(35.0f, 120.0f, camDist);
    worldNormal = SafeNormalize(worldNormal + float3(-nX, 0.0f, -nZ) * (0.28f * microFade), worldNormal);

    // LEADR roughness broadening (prevents distant specular sparkle on rough cliffs/scree)
    float rough = sqrt(clamp(baseRough * baseRough + 0.42f * slopeVar, 0.04f, 0.96f));
    rough = lerp(rough, clamp(mat.g, 0.35f, 1.0f), deltaMask * 0.40f);
    rough = lerp(rough, 0.94f, saturate(craterW + scorch * 0.5f));
    float metal = 0.02f;

    // Optional screen-space GTAO + Contact Shadow
    float gtao = 1.0f;
    float contactShadow = 1.0f;
    float2 screenUv = (input.Position.xy) / max(float2(1.0f, 1.0f), float2(fl.ViewportWidth, fl.ViewportHeight));
    if (fl.AoSrv != INVALID_BINDLESS)
    {
        Texture2D<float> aoTex = ResourceDescriptorHeap[fl.AoSrv];
        gtao = saturate(aoTex.SampleLevel(clampSamp, screenUv, 0.0f));
    }
    if (fl.ContactShadowSrv != INVALID_BINDLESS)
    {
        Texture2D<float> csTex = ResourceDescriptorHeap[fl.ContactShadowSrv];
        contactShadow = saturate(csTex.SampleLevel(clampSamp, screenUv, 0.0f));
    }

    float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), alb, metal);
    float3 direct = float3(0.0f, 0.0f, 0.0f);
    float iblIntensity = tp.timeAndSun.w;

    if (fl.ShadowDataSrv != INVALID_BINDLESS)
    {
        StructuredBuffer<ShadowDataGpu> sdBuf = ResourceDescriptorHeap[fl.ShadowDataSrv];
        ShadowDataGpu sd = sdBuf[0];
        float3 lightDir = SafeNormalize(sd.LightDirAndNormalOffset.xyz, float3(0.0f, 1.0f, 0.0f));
        float3 lightCol = sd.LightColorAndIntensity.rgb * sd.LightColorAndIntensity.w;
        float nDotL = saturate(dot(worldNormal, lightDir));
        if (nDotL > 0.0f)
        {
            float shadow = SamplePssmShadow(sd, wp, worldNormal, input.ViewDepth, input.Position.xy);
            float nDotV = max(1e-4f, saturate(dot(worldNormal, viewDir)));
            float3 hSum = lightDir + viewDir;
            float hLen2 = dot(hSum, hSum);
            float3 h = (hLen2 > 1e-12f && isfinite(hLen2)) ? (hSum * rsqrt(hLen2)) : worldNormal;
            float nDotH = saturate(dot(worldNormal, h));
            float vDotH = saturate(dot(viewDir, h));

            float d = DistributionGgx(nDotH, rough);
            float g = GeometrySchlickGgx(nDotV, rough) * GeometrySchlickGgx(nDotL, rough);
            float3 f = f0 + (1.0f - f0) * pow(max(1e-6f, saturate(1.0f - vDotH)), 5.0f);
            float3 spec = (d * g * f) / max(4.0f * nDotV * nDotL, 1e-4f);
            float3 kD = (1.0f - f) * (1.0f - metal);
            direct = (kD * alb / PI + spec) * lightCol * nDotL * shadow * contactShadow;
            direct += Brdf_EvalFrostGlint(wp, worldNormal, viewDir, lightDir, lightCol, rough, 1.0f, 1.0f) * shadow * contactShadow;
        }
        iblIntensity = sd.IblIntensity;
    }

    // IBL diffuse + specular
    float3 ambient = alb * float3(0.08f, 0.10f, 0.14f) * iblIntensity;
    if (fl.IrradianceSrv != INVALID_BINDLESS && fl.PmremSrv != INVALID_BINDLESS && fl.BrdfLutSrv != INVALID_BINDLESS)
    {
        TextureCube<float4> irrTex = ResourceDescriptorHeap[fl.IrradianceSrv];
        TextureCube<float4> pmremTex = ResourceDescriptorHeap[fl.PmremSrv];
        Texture2D<float2> brdfTex = ResourceDescriptorHeap[fl.BrdfLutSrv];
        float nDotV = max(1e-4f, saturate(dot(worldNormal, viewDir)));
        float3 r = reflect(-viewDir, worldNormal);
        float3 f = FresnelSchlickRoughness(nDotV, f0, rough);
        float3 kD = (1.0f - f) * (1.0f - metal);
        float3 irradiance = irrTex.SampleLevel(clampSamp, worldNormal, 0.0f).rgb;
        float mip = rough * max(0.0f, float(fl.PmremMipCount) - 1.0f);
        float3 prefiltered = pmremTex.SampleLevel(clampSamp, r, mip).rgb;
        float2 brdf = brdfTex.SampleLevel(clampSamp, float2(nDotV, rough), 0.0f);
        ambient = (kD * irradiance * alb + prefiltered * (f * brdf.x + brdf.y)) * iblIntensity;
    }

    float combinedAo = clamp(min(leadrAo, gtao), 0.18f, 1.0f);
    float3 color = direct + ambient * combinedAo;

    // Jitter-free velocity in UV space
    float2 velocity = float2(0.0f, 0.0f);
    if (input.CurrClip.w > 1e-6f && input.PrevClip.w > 1e-6f && all(isfinite(input.CurrClip)) && all(isfinite(input.PrevClip)))
    {
        float2 currNdc = input.CurrClip.xy / input.CurrClip.w;
        float2 prevNdc = input.PrevClip.xy / input.PrevClip.w;
        velocity = (currNdc - prevNdc) * float2(0.5f, -0.5f);
    }

    PsOut output;
    output.Color = float4(max(color, 0.0f), 1.0f);
    output.Velocity = velocity;
    output.NormalRoughness = float4(worldNormal, rough);
    output.AlbedoMetallic = float4(alb, metal);
    return output;
}
