// SM 6.6 Bindless verbatim port of Rust to Dust tree_leaves.gdshader (pixel stage).
// Manual mip calculation, ALPHA_SCISSOR_THRESHOLD cutout (both DepthMaskMain and main),
// SV_IsFrontFace normal flip, crown_ao, per-instance tint, backlit SSS, 4-split PSSM + IBL,
// and exact wind/flutter motion vectors in SV_Target1.

static const float PI = 3.14159265359f;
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

struct FoliageParamsGpu
{
    float4 WindDirSpeed;
    float4 TimeAndGust;          // w = alpha_scissor_threshold
    float4 AlbedoColor;
    float4 BacklightAndStrength; // rgb = backlight, w = backlight_strength
    float4 MaterialParams;       // x = leaf_albedo_gain, y = ao_light_affect, z = roughness, w = specular
    float4 ImpostorParams;
    float4 FlowOriginAndActive;
    float4 FlowInvExtent;
    uint FlowFieldSrv;
    uint Mode;
    uint Pad0;
    uint Pad1;
};

struct PsIn
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float4 VertexColor : TEXCOORD3;
    float4 CurrClip : TEXCOORD4;
    float4 PrevClip : TEXCOORD5;
    float ViewDepth : TEXCOORD6;
    nointerpolation float InstPhase : TEXCOORD7;
    nointerpolation float3 InstTint : TEXCOORD8;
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

float4 SampleLeafManualMip(float2 uv, SamplerState clampSamp)
{
    if (gRoot.AlbedoTexSrv == INVALID_BINDLESS)
    {
        return float4(0.14f, 0.22f, 0.07f, 1.0f);
    }
    Texture2D<float4> albedoTex = ResourceDescriptorHeap[gRoot.AlbedoTexSrv];
    uint texW = 0, texH = 0, numLevels = 1;
    albedoTex.GetDimensions(0, texW, texH, numLevels);
    float2 texSize = float2(max(1u, texW), max(1u, texH));
    float2 texel = uv * texSize;
    float2 ddxT = ddx(texel);
    float2 ddyT = ddy(texel);
    float mip = 0.5f * log2(max(1e-6f, max(dot(ddxT, ddxT), dot(ddyT, ddyT))));
    float maxMip = max(0.0f, min(log2(min(texSize.x, texSize.y)) - 3.0f, float(numLevels - 1u)));
    return albedoTex.SampleLevel(clampSamp, uv, clamp(mip, 0.0f, maxMip));
}

void DepthMaskMain(PsIn input)
{
    StructuredBuffer<FoliageParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];
    FoliageParamsGpu p = paramsBuf[gRoot.ParamsIndex];

    float4 tex = SampleLeafManualMip(input.Uv, clampSamp);
    float alpha = p.AlbedoColor.a * tex.a;
    if (alpha < p.TimeAndGust.w)
    {
        discard;
    }
}

PsOut main(PsIn input, bool isFrontFace : SV_IsFrontFace)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
    StructuredBuffer<FoliageParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];

    PbrFrameCameraGpu cam = camBuf[0];
    FrameLightingDataGpu fl = flBuf[0];
    FoliageParamsGpu p = paramsBuf[gRoot.ParamsIndex];

    float4 tex = SampleLeafManualMip(input.Uv, clampSamp);
    float alpha = p.AlbedoColor.a * tex.a;
    if (alpha < p.TimeAndGust.w)
    {
        discard;
    }

    float normH = saturate(input.VertexColor.a);
    float outerCrown = clamp(input.VertexColor.r, 0.18f, 1.0f);
    float heightAo = lerp(0.60f, 1.04f, normH);
    float crownAo = lerp(0.38f, 1.06f, outerCrown * 0.70f + normH * 0.30f) * heightAo;

    // Late-summer Valais olive-emerald <-> subtle warm sun-gold instance scatter
    float3 coolOlive = float3(0.86f, 0.94f, 0.88f);
    float3 warmOlive = float3(1.12f, 0.98f, 0.72f);
    float3 instVar = lerp(coolOlive, warmOlive, frac(input.InstPhase * 7.31f));
    float leafAlbedoGain = p.MaterialParams.x;
    float3 leafCol = p.AlbedoColor.rgb * input.InstTint * tex.rgb * leafAlbedoGain * crownAo * instVar;
    float3 albedo = clamp(leafCol, 0.0f, 0.32f);

    float3 n = SafeNormalize(input.WorldNormal, float3(0.0f, 1.0f, 0.0f));
    n = isFrontFace ? n : -n;

    float ao = outerCrown;
    float aoLightAffect = p.MaterialParams.y;
    float roughness = lerp(0.54f, 0.74f, 1.0f - outerCrown);
    float3 backlight = albedo * p.BacklightAndStrength.rgb * p.BacklightAndStrength.w *
        lerp(0.55f, 1.25f, outerCrown) * lerp(0.60f, 1.12f, normH);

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

    float3 viewDir = SafeNormalize(input.WorldPos - cam.CameraPos, float3(0.0f, 0.0f, -1.0f));
    float wrapNdotL = saturate(dot(n, sunDir) * 0.55f + 0.45f);
    float directAo = lerp(1.0f, ao, aoLightAffect);
    float3 directSun = sunColor * sunEnergy * (albedo / PI) * wrapNdotL * directAo * shadow;

    float backDot = pow(max(1e-6f, saturate(dot(viewDir, sunDir))), 3.0f);
    float3 sss = backlight * sunColor * sunEnergy * (backDot * 0.65f + 0.15f * wrapNdotL) * shadow;

    float3 skyIbl = float3(0.10f, 0.13f, 0.18f) * iblIntensity;
    if (fl.IrradianceSrv != INVALID_BINDLESS)
    {
        TextureCube<float4> irrTex = ResourceDescriptorHeap[fl.IrradianceSrv];
        skyIbl = irrTex.SampleLevel(clampSamp, SafeNormalize(lerp(n, float3(0.0f, 1.0f, 0.0f), 0.5f), float3(0.0f, 1.0f, 0.0f)), 0.0f).rgb * iblIntensity;
    }

    float3 radiance = directSun + sss + albedo * skyIbl * ao;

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
