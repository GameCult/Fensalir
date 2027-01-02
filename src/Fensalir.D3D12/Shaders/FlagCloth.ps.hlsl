// SM 6.6 Bindless verbatim port of Rust to Dust flag_cloth.gdshader (pixel stage).
// Procedural sd_star5 Valais 13-star (flag_kind == 0) and Sion 2-star (flag_kind == 1) flags,
// fold_shade, double-sided SV_IsFrontFace normal flip, backlit SSS, 4-split PSSM + IBL,
// and exact cloth-wave motion vectors in SV_Target1.

#include "BrdfCommon.hlsl"

static const uint INVALID_BINDLESS = 0xffffffffu;
static const uint CASCADE_COUNT = 4u;
static const uint PCF_TAPS = 16u;

struct FoliageRoot
{
    uint FrameCameraSrv;     // 0
    uint FrameLightingSrv;   // 1
    uint ParamsSrv;          // 2
    uint InstanceSrv;        // 3
    uint VertexSrv;          // 4
    uint IndexSrv;           // 5
    uint AlbedoTexSrv;       // 6
    uint NormalTexSrv;       // 7
    uint LinearClampSampler; // 8
    uint LinearWrapSampler;  // 9
    uint BaseInstance;       // 10
    uint DrawIndex;          // 11
    uint ParamsIndex;        // 12
};

ConstantBuffer<FoliageRoot> gRoot : register(b0);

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

struct PsIn
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float WaveSlope : TEXCOORD3;
    float4 CurrClip : TEXCOORD4;
    float4 PrevClip : TEXCOORD5;
    float ViewDepth : TEXCOORD6;
    nointerpolation uint FlagKind : TEXCOORD7;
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

float sd_star5(float2 p, float r, float rf)
{
    const float2 k1 = float2(0.809016994375f, -0.587785252292f);
    const float2 k2 = float2(-k1.x, k1.y);
    p.x = abs(p.x);
    p -= 2.0f * max(dot(k1, p), 0.0f) * k1;
    p -= 2.0f * max(dot(k2, p), 0.0f) * k2;
    p.x = abs(p.x);
    p.y -= r;
    float2 ba = rf * float2(-k1.y, k1.x) - float2(0.0f, 1.0f);
    float h = clamp(dot(p, ba) / dot(ba, ba), 0.0f, r);
    return length(p - ba * h) * sign(p.y * ba.x - p.x * ba.y);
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

PsOut main(PsIn input, bool isFrontFace : SV_IsFrontFace)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];

    PbrFrameCameraGpu cam = camBuf[0];
    FrameLightingDataGpu fl = flBuf[0];

    float3 whiteCol = float3(0.91f, 0.91f, 0.89f);
    float3 redCol = float3(0.68f, 0.015f, 0.022f);
    float3 col;

    if (input.FlagKind == 0u)
    {
        // Canonical Canton Valais 13-Star Flag: white hoist / red fly + 4 (red) + 5 (split) + 4 (white) = 13 stars
        bool onRight = input.Uv.x >= 0.5f;
        col = onRight ? redCol : whiteCol;
        float aspect = 1.5f;
        float2 pAspect = float2(input.Uv.x * aspect, input.Uv.y);
        float starR = 0.066f;

        float d = 10.0f;
        [unroll]
        for (int i = 0; i < 4; i++)
        {
            float sy = 0.20f + float(i) * 0.20f;
            d = min(d, sd_star5(pAspect - float2(0.24f * aspect, sy), starR, 0.42f));
            d = min(d, sd_star5(pAspect - float2(0.76f * aspect, sy), starR, 0.42f));
        }
        [unroll]
        for (int j = 0; j < 5; j++)
        {
            float sy = 0.14f + float(j) * 0.18f;
            d = min(d, sd_star5(pAspect - float2(0.50f * aspect, sy), starR, 0.42f));
        }

        if (d < 0.0f)
        {
            col = onRight ? whiteCol : redCol;
        }
    }
    else
    {
        // Sion 2-Star Flag: white upper chief with 2 red stars, red lower field
        bool inChief = input.Uv.y >= 0.55f;
        col = inChief ? whiteCol : redCol;
        if (inChief)
        {
            float aspect = 1.5f;
            float2 pAspect = float2(input.Uv.x * aspect, input.Uv.y);
            float d = min(
                sd_star5(pAspect - float2(0.33f * aspect, 0.775f), 0.11f, 0.42f),
                sd_star5(pAspect - float2(0.67f * aspect, 0.775f), 0.11f, 0.42f));
            if (d < 0.0f)
            {
                col = redCol;
            }
        }
    }

    float foldShade = 1.0f + input.WaveSlope * 0.12f;
    float3 albedo = clamp(col * foldShade, 0.0f, 1.0f);
    float3 n = SafeNormalize(input.WorldNormal, float3(0.0f, 1.0f, 0.0f));
    n = isFrontFace ? n : -n;

    float roughness = 0.78f;
    float3 backlight = albedo * 0.30f;

    float3 sunDir = normalize(float3(0.45f, 0.65f, -0.55f));
    float3 sunColor = float3(1.0f, 0.95f, 0.85f);
    float sunEnergy = 4.0f;
    float shadow = 1.0f;
    float iblIntensity = 1.0f;

    if (fl.ShadowDataSrv != INVALID_BINDLESS)
    {
        StructuredBuffer<ShadowDataGpu> sdBuf = ResourceDescriptorHeap[fl.ShadowDataSrv];
        ShadowDataGpu sd = sdBuf[0];
        shadow = SamplePssmShadow(sd, input.WorldPos, n, input.ViewDepth, input.Position.xy);
        sunDir = SafeNormalize(sd.LightDirAndNormalOffset.xyz, sunDir);
        sunColor = sd.LightColorAndIntensity.rgb;
        sunEnergy = sd.LightColorAndIntensity.w;
        iblIntensity = sd.IblIntensity;
    }

    float3 viewDir = SafeNormalize(input.WorldPos - cam.CameraPos, float3(0.0f, 0.0f, -1.0f)); // away from camera (for backlit SSS)
    float3 v = -viewDir;                                        // toward camera (for Charlie BSDF)
    float nDotV = max(dot(n, v), 1e-4f);
    float3 f0 = float3(0.04f, 0.04f, 0.04f);
    BrdfClothParams cloth;
    cloth.SheenColor = float3(0.50f, 0.48f, 0.46f);
    cloth.SheenRoughness = 0.45f;
    cloth.WrapSubsurface = 0.35f;

    float3 sunRadiance = sunColor * sunEnergy;
    float3 directSun = Brdf_EvalDirectCloth(n, v, sunDir, sunRadiance, albedo, 0.0f, roughness, f0, cloth) * shadow;

    float backDot = pow(max(1e-6f, saturate(dot(viewDir, sunDir))), 2.5f);
    float3 sss = backlight * sunRadiance * (backDot * 0.65f + 0.10f) * shadow;

    float3 skyIbl = float3(0.10f, 0.13f, 0.18f);
    if (fl.IrradianceSrv != INVALID_BINDLESS)
    {
        TextureCube<float4> irrTex = ResourceDescriptorHeap[fl.IrradianceSrv];
        skyIbl = irrTex.SampleLevel(clampSamp, n, 0.0f).rgb;
    }

    float3 prefilteredSheen = skyIbl;
    if (fl.PmremSrv != INVALID_BINDLESS)
    {
        TextureCube<float4> pmremTex = ResourceDescriptorHeap[fl.PmremSrv];
        float3 r = reflect(-v, n);
        float maxMip = max(float(fl.PmremMipCount) - 1.0f, 0.0f);
        prefilteredSheen = pmremTex.SampleLevel(clampSamp, r, cloth.SheenRoughness * maxMip).rgb;
    }

    float3 clothIbl = Brdf_EvalIblCloth(
        skyIbl, skyIbl, prefilteredSheen, float2(1.0f, 0.0f),
        albedo, 0.0f, roughness, f0, nDotV, 1.0f, 1.0f, cloth) * (fl.IblTint * iblIntensity);

    float3 radiance = directSun + sss + clothIbl;

    float2 velocity = float2(0.0f, 0.0f);
    if (input.CurrClip.w > 1e-6f && input.PrevClip.w > 1e-6f && all(isfinite(input.CurrClip)) && all(isfinite(input.PrevClip)))
    {
        float2 currNdc = input.CurrClip.xy / input.CurrClip.w;
        float2 prevNdc = input.PrevClip.xy / input.PrevClip.w;
        velocity = (currNdc - prevNdc) * float2(0.5f, -0.5f);
    }

    PsOut o;
    o.Color = float4(max(radiance, 0.0f), 1.0f);
    o.Velocity = velocity;
    o.NormalRoughness = float4(n, roughness);
    o.AlbedoMetallic = float4(albedo, 0.0f);
    return o;
}
