// SM 6.6 Bindless port of Rust to Dust ground_cover_indirect_frag.glsl.
// Castano mip-preserving ALPHA_MODE_MASK cutout, double-sided XZ-only normal flip (n.y >= 0.14),
// backlit chlorophyll SSS, 4-split PSSM shadows, and wind-swaying motion vectors in SV_Target1.
// Inline fog duplication is omitted (unified VolumetricPass + AtmospherePass owns all fog).

#include "BrdfCommon.hlsl"

static const uint INVALID_BINDLESS = 0xffffffffu;
static const uint CASCADE_COUNT = 4u;
static const uint PCF_TAPS = 16u;

struct GroundCoverRoot
{
    uint FrameCameraSrv;     // 0
    uint FrameLightingSrv;   // 1
    uint GroundCoverFrameSrv;// 2
    uint InstanceSrv;        // 3
    uint VertexSrv;          // 4
    uint IndexSrv;           // 5
    uint LinearClampSampler; // 6
    uint AnisoWrapSampler;   // 7
    uint BaseInstance;       // 8
};

ConstantBuffer<GroundCoverRoot> gRoot : register(b0);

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

struct GroundCoverFrame
{
    row_major float4x4 viewProj;
    float4 frustumPlanes[6];
    float4 camPosTime;
    float4 sunDirEnergy;
    float4 sunColorPrevTime;
    float4 demParams;
    float4 deltaTile0;
    float4 deltaTexParams;
    float4 mapHeightBounds;
    uint4 srvFlags;
};

struct PsIn
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float4 Meta : TEXCOORD3;
    float3 WorldTangent : TEXCOORD4;
    float4 CurrClip : TEXCOORD5;
    float4 PrevClip : TEXCOORD6;
    float ViewDepth : TEXCOORD7;
};

struct PsOut
{
    float4 Color : SV_Target0;
    float2 Velocity : SV_Target1;
    float4 NormalRoughness : SV_Target2;
    float4 AlbedoMetallic : SV_Target3;
};

float hash21(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * 0.1031f);
    p3 += dot(p3, p3.yzx + 33.33f);
    return frac((p3.x + p3.y) * p3.z);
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

// Procedural botanical blade/twig alpha cutout mask (matches Castano mip-preserving threshold 0.44)
float EvalFoliageAlpha(float2 uv, float biomeKind, float tip, float rndSeed)
{
    bool isShrub = (biomeKind >= 0.5f && biomeKind < 4.5f);
    if (!isShrub)
    {
        // 5 distinct slender arched grass blades per tussock card with per-instance height/lean variation
        float mask = 0.0f;
        [unroll]
        for (int b = 0; b < 5; b++)
        {
            float fb = float(b);
            float var = frac(sin(fb * 12.9898f + rndSeed * 78.233f) * 43758.5453f);
            float baseCenter = 0.14f + fb * 0.18f + (var - 0.5f) * 0.05f;
            float lean = (fb - 2.0f) * 0.095f + (var - 0.5f) * 0.14f;
            float hMax = 0.62f + 0.38f * frac(sin(fb * 27.13f + rndSeed * 19.7f) * 43758.5453f);
            float bladeT = saturate(tip / hMax);
            float center = baseCenter + lean * bladeT * bladeT;
            float halfW = lerp(0.052f, 0.008f, bladeT * bladeT) * step(tip, hMax);
            float d = abs(uv.x - center);
            mask = max(mask, saturate(1.0f - smoothstep(halfW * 0.65f, halfW + 0.012f, d)));
        }
        return mask;
    }
    // Woody shrub multi-lobed leaf cluster silhouette
    float2 p = uv - float2(0.5f, 0.52f);
    float d = length(p * float2(1.18f, 1.08f));
    float lobeA = valueNoise(uv * 9.5f + biomeKind * 3.1f + rndSeed * 4.7f) * 0.28f;
    float lobeB = valueNoise(uv * 21.0f - float2(4.7f, 2.3f)) * 0.16f;
    float gap = smoothstep(0.18f, 0.55f, valueNoise(uv * 15.0f + float2(1.9f, 8.3f)));
    return saturate((1.0f - smoothstep(0.28f, 0.48f, d - lobeA - lobeB)) * lerp(0.35f, 1.0f, gap));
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
    float radius = texel * (1.5f + float(cascade) * 0.45f);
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

// Depth prepass alpha cutout entry point (no color output)
void DepthMaskMain(PsIn input)
{
    float biomeKind = input.Meta.y;
    bool isRock = (biomeKind >= 5.5f);
    if (!isRock)
    {
        StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
        float camDist = length(input.WorldPos - camBuf[0].CameraPos);
        float alpha = EvalFoliageAlpha(input.Uv, biomeKind, input.Meta.x, input.Meta.z);
        float mipBoost = 1.0f + smoothstep(10.0f, 85.0f, camDist) * 0.65f;
        if (alpha * mipBoost < 0.44f)
        {
            discard;
        }
    }
}

PsOut main(PsIn input, bool isFrontFace : SV_IsFrontFace)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
    StructuredBuffer<GroundCoverFrame> frameBuf = ResourceDescriptorHeap[gRoot.GroundCoverFrameSrv];

    PbrFrameCameraGpu cam = camBuf[0];
    FrameLightingDataGpu fl = flBuf[0];
    GroundCoverFrame frame = frameBuf[0];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];

    float tip = input.Meta.x;
    float biomeKind = input.Meta.y;
    float rndSeed = input.Meta.z;
    float terrainSunTerm = input.Meta.w;

    float3 camVec = input.WorldPos - cam.CameraPos;
    float camDist = max(1e-4f, length(camVec));
    float3 viewDir = camVec / camDist;
    bool isRock = (biomeKind >= 5.5f);
    bool isShrub = (biomeKind >= 0.5f && biomeKind < 4.5f);
    bool isWildScrub = (biomeKind >= 0.5f && biomeKind < 2.5f) || (biomeKind >= 3.5f && biomeKind < 4.5f);

    if (!isRock)
    {
        // Castano mip-preserving ALPHA_MODE_MASK cutout
        float alpha = EvalFoliageAlpha(input.Uv, biomeKind, tip, rndSeed);
        float mipBoost = 1.0f + smoothstep(10.0f, 85.0f, camDist) * 0.65f;
        if (alpha * mipBoost < 0.44f)
        {
            discard;
        }
    }

    // Valais Alpine palette matching ground_cover_indirect_frag.glsl verbatim
    float3 baseAlbedo;
    float3 tipAlbedo;
    if (biomeKind < 0.15f)
    {
        baseAlbedo = float3(0.055f, 0.098f, 0.024f);
        tipAlbedo = lerp(float3(0.115f, 0.165f, 0.038f), float3(0.165f, 0.160f, 0.052f), rndSeed);
    }
    else if (biomeKind < 0.5f)
    {
        baseAlbedo = float3(0.048f, 0.068f, 0.022f);
        tipAlbedo = lerp(float3(0.095f, 0.128f, 0.038f), float3(0.185f, 0.168f, 0.062f), rndSeed);
    }
    else if (biomeKind < 1.5f)
    {
        baseAlbedo = float3(0.052f, 0.074f, 0.030f);
        tipAlbedo = lerp(float3(0.082f, 0.114f, 0.042f), float3(0.132f, 0.128f, 0.052f), rndSeed);
    }
    else if (biomeKind < 2.5f)
    {
        baseAlbedo = float3(0.050f, 0.084f, 0.030f);
        tipAlbedo = lerp(float3(0.084f, 0.134f, 0.044f), float3(0.128f, 0.160f, 0.054f), rndSeed);
    }
    else if (biomeKind < 5.5f)
    {
        baseAlbedo = float3(0.22f, 0.15f, 0.07f);
        tipAlbedo = lerp(float3(0.30f, 0.22f, 0.10f), float3(0.38f, 0.28f, 0.13f), rndSeed);
    }
    else if (biomeKind < 6.5f)
    {
        float3 coolSchist = float3(0.145f, 0.148f, 0.152f);
        float3 neutralLime = float3(0.205f, 0.192f, 0.170f);
        float3 stoneCol = lerp(coolSchist, neutralLime, rndSeed);
        float grain = valueNoise(input.WorldPos.xz * 7.5f + float2(input.WorldPos.y * 4.0f, rndSeed * 19.0f));
        stoneCol *= lerp(0.86f, 1.14f, grain);
        baseAlbedo = stoneCol * 0.82f;
        tipAlbedo = stoneCol * 1.08f;
    }
    else
    {
        float3 rockCol = lerp(float3(0.22f, 0.105f, 0.050f), float3(0.35f, 0.185f, 0.082f), rndSeed);
        baseAlbedo = rockCol * 0.82f;
        tipAlbedo = rockCol * 1.06f;
    }
    float3 albedo = lerp(baseAlbedo, tipAlbedo, saturate(tip));

    // Double-sided normal flip: negate XZ only so upward n.y >= 0.14 is preserved
    float3 n = normalize(input.WorldNormal);
    if (!isRock)
    {
        if (!isFrontFace)
        {
            n = float3(-n.x, n.y, -n.z);
        }
        n.y = max(n.y, 0.14f);
        n = normalize(n);
    }
    else
    {
        float3 faceCross = cross(ddx(input.WorldPos), ddy(input.WorldPos));
        float fcLen = length(faceCross);
        if (fcLen > 1e-6f)
        {
            float3 faceN = faceCross / fcLen;
            if (dot(faceN, n) < 0.0f) faceN = -faceN;
            n = normalize(lerp(n, faceN, 0.62f));
        }
        if (dot(n, -viewDir) < 0.0f) n = -n;
    }

    float3 sunDir = normalize(frame.sunDirEnergy.xyz);
    float sunEnergy = frame.sunDirEnergy.w;
    float3 sunColor = frame.sunColorPrevTime.rgb;
    float shadow = 1.0f;
    float iblIntensity = 1.0f;

    if (fl.ShadowDataSrv != INVALID_BINDLESS)
    {
        StructuredBuffer<ShadowDataGpu> sdBuf = ResourceDescriptorHeap[fl.ShadowDataSrv];
        ShadowDataGpu sd = sdBuf[0];
        shadow = SamplePssmShadow(sd, input.WorldPos, n, input.ViewDepth, input.Position.xy);
        sunDir = normalize(sd.LightDirAndNormalOffset.xyz);
        sunColor = sd.LightColorAndIntensity.rgb;
        sunEnergy = sd.LightColorAndIntensity.w;
        iblIntensity = sd.IblIntensity;
    }

    float aoFloor = isRock ? 0.68f : (isShrub ? 0.66f : 0.56f);
    float ao = lerp(aoFloor, 1.0f, smoothstep(0.0f, 0.78f, tip));

    float wrapNdotL = saturate(dot(n, sunDir) * 0.55f + 0.45f);
    float lambert = max(dot(n, sunDir), 0.0f);
    float diffTerm = isRock ? (lambert * 0.65f + 0.35f * wrapNdotL) : wrapNdotL;
    float3 directSun = sunColor * sunEnergy * (diffTerm * max(0.18f, terrainSunTerm) * shadow);
    directSun += Brdf_EvalFrostGlint(input.WorldPos, n, -viewDir, sunDir, sunColor * sunEnergy, isRock ? 0.88f : 0.68f, 1.0f, 1.0f) * shadow;

    // Backlit chlorophyll subsurface translucency (ZERO on scree rocks)
    float3 subsurface = float3(0.0f, 0.0f, 0.0f);
    if (!isRock)
    {
        float backDot = pow(saturate(dot(viewDir, sunDir)), 3.0f);
        float3 sssTint = isWildScrub
            ? float3(0.16f, 0.22f, 0.06f)
            : ((biomeKind < 4.5f) ? float3(0.18f, 0.34f, 0.05f) : float3(0.32f, 0.24f, 0.10f));
        subsurface = sssTint * sunColor * sunEnergy * (backDot * 0.55f + 0.12f * wrapNdotL)
            * (0.35f + 0.65f * tip) * max(0.18f, terrainSunTerm) * shadow;
    }

    float3 skyIbl = float3(0.10f, 0.13f, 0.18f) * iblIntensity;
    if (fl.IrradianceSrv != INVALID_BINDLESS)
    {
        TextureCube<float4> irrTex = ResourceDescriptorHeap[fl.IrradianceSrv];
        skyIbl = irrTex.SampleLevel(clampSamp, normalize(lerp(n, float3(0.0f, 1.0f, 0.0f), 0.65f)), 0.0f).rgb
            * (isShrub ? 0.74f : (isRock ? 0.62f : 0.56f)) * iblIntensity;
    }

    float3 radiance = albedo * (directSun + skyIbl * ao) + subsurface * ao;

    // Exact wind-swaying motion vectors in UV space
    float2 currNdc = input.CurrClip.xy / max(1e-5f, input.CurrClip.w);
    float2 prevNdc = input.PrevClip.xy / max(1e-5f, input.PrevClip.w);
    float2 velocity = (currNdc - prevNdc) * float2(0.5f, -0.5f);

    PsOut output;
    output.Color = float4(max(radiance, 0.0f), 1.0f);
    output.Velocity = velocity;
    output.NormalRoughness = float4(n, isRock ? 0.88f : 0.68f);
    output.AlbedoMetallic = float4(albedo, 0.0f);
    return output;
}
