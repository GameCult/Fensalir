// SM 6.6 Bindless verbatim port of Rust to Dust tree_bark.gdshader (pixel stage).
// Supports all 5 species_bark_mode variants (0=Default, 1=ScotsPine, 2=LondonPlane,
// 3=SilverBirch, 4=GiantSequoia), root collar AO, char blending, 4-split Standard-Z PSSM,
// IBL ambient, and exact previous-frame wind motion vectors in SV_Target1.

static const uint INVALID_BINDLESS = 0xffffffffu;
static const uint CASCADE_COUNT = 4u;
static const uint PCF_TAPS = 16u;
static const float INV_PI = 0.31830988618f;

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
    float4 TimeAndGust;
    float4 AlbedoColor;
    float4 BacklightAndStrength;
    float4 MaterialParams; // x = normal_strength, y = ao_light_affect, z = roughness, w = specular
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
    float4 WorldTangent : TEXCOORD2;
    float2 Uv : TEXCOORD3;
    float4 VertexColor : TEXCOORD4;
    float4 CurrClip : TEXCOORD5;
    float4 PrevClip : TEXCOORD6;
    float ViewDepth : TEXCOORD7;
    nointerpolation float Charred : TEXCOORD8;
    nointerpolation float InstPhase : TEXCOORD9;
    nointerpolation uint BarkMode : TEXCOORD10;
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

float2 ComputeVelocityUv(float4 currClip, float4 prevClip)
{
    if (currClip.w <= 1e-6f || prevClip.w <= 1e-6f || !all(isfinite(currClip)) || !all(isfinite(prevClip)))
    {
        return float2(0.0f, 0.0f);
    }
    float2 currNdc = currClip.xy / currClip.w;
    float2 prevNdc = prevClip.xy / prevClip.w;
    return (currNdc - prevNdc) * float2(0.5f, -0.5f);
}

float bark_hash21(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * 0.1031f);
    p3 += dot(p3, p3.yzx + 33.33f);
    return frac((p3.x + p3.y) * p3.z);
}

float bark_noise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0f - 2.0f * f);
    return lerp(
        lerp(bark_hash21(i), bark_hash21(i + float2(1.0f, 0.0f)), u.x),
        lerp(bark_hash21(i + float2(0.0f, 1.0f)), bark_hash21(i + float2(1.0f, 1.0f)), u.x),
        u.y);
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

PsOut main(PsIn input)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
    StructuredBuffer<FoliageParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    SamplerState wrapSamp = SamplerDescriptorHeap[gRoot.LinearWrapSampler];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];

    PbrFrameCameraGpu cam = camBuf[0];
    FrameLightingDataGpu fl = flBuf[0];
    FoliageParamsGpu p = paramsBuf[gRoot.ParamsIndex];

    float3 tex = float3(0.7f, 0.65f, 0.58f);
    if (gRoot.AlbedoTexSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> albedoTex = ResourceDescriptorHeap[gRoot.AlbedoTexSrv];
        tex = albedoTex.Sample(wrapSamp, input.Uv).rgb;
    }

    float3 nrmSample = float3(0.5f, 0.5f, 1.0f);
    if (gRoot.NormalTexSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> normalTex = ResourceDescriptorHeap[gRoot.NormalTexSrv];
        nrmSample = normalTex.Sample(wrapSamp, input.Uv).rgb;
    }

    float furrowH = smoothstep(0.04f, 0.48f, dot(tex, float3(0.299f, 0.587f, 0.114f)));
    float isCharred = saturate(input.Charred);
    float normH = input.VertexColor.a;

    // Subtle per-instance warmth variation + species bark character (verbatim tree_bark.gdshader)
    float instV = frac(input.InstPhase * 5.17f);
    float3 baseCol = p.AlbedoColor.rgb * tex * lerp(float3(0.92f, 0.93f, 0.95f), float3(1.08f, 1.02f, 0.95f), instV);

    if (input.BarkMode == 1u)
    {
        // Scots Pine (PinusSylvestris): warm peeling terracotta upper trunk bark above dark fissured lower trunk
        float upperT = smoothstep(0.30f, 0.62f, normH);
        float3 pineUpper = float3(0.32f, 0.13f, 0.065f) * lerp(0.75f, 1.25f, furrowH);
        baseCol = lerp(baseCol * float3(0.78f, 0.72f, 0.68f), pineUpper, upperT * 0.68f);
    }
    else if (input.BarkMode == 2u)
    {
        // London Plane (Platanus): mottled exfoliating olive-grey / pale cream bark plates
        float mottle = bark_noise(input.Uv * float2(1.4f, 0.9f) + float2(input.InstPhase * 11.0f, 3.7f));
        float plateMask = smoothstep(0.42f, 0.68f, mottle) * smoothstep(0.06f, 0.22f, normH);
        float3 palePlate = float3(0.28f, 0.26f, 0.20f) * lerp(0.82f, 1.12f, furrowH);
        float3 darkScale = baseCol * float3(0.68f, 0.72f, 0.64f);
        baseCol = lerp(darkScale, palePlate, plateMask * 0.62f);
    }
    else if (input.BarkMode == 3u)
    {
        // Silver Birch (BetulaPendula): chalky white bark with dark horizontal lenticel bands & fissured collar
        float lowerFissure = 1.0f - smoothstep(0.05f, 0.18f, normH);
        float lenticelN = bark_noise(float2(input.Uv.x * 1.8f, input.Uv.y * 16.0f) + float2(input.InstPhase * 7.0f, 0.0f));
        float lenticel = smoothstep(0.70f, 0.86f, lenticelN);
        float3 chalk = float3(0.46f, 0.44f, 0.40f) * lerp(0.84f, 1.08f, furrowH);
        float3 birchCol = lerp(chalk, float3(0.065f, 0.060f, 0.055f), lenticel * 0.72f);
        baseCol = lerp(birchCol, baseCol * 0.42f, lowerFissure * 0.82f);
    }
    else if (input.BarkMode == 4u)
    {
        // Giant Sequoia: deep cinnamon-red fibrous ridges
        baseCol *= lerp(float3(0.78f, 0.56f, 0.48f), float3(1.18f, 0.88f, 0.72f), furrowH);
    }

    // Grounded root-flare contact AO & subtle mossy soil collar
    float rootAo = smoothstep(0.0f, 0.085f, saturate(normH));
    float3 collarCol = baseCol * float3(0.46f, 0.50f, 0.40f);
    baseCol = lerp(collarCol, baseCol, rootAo);

    float3 charCol = float3(0.055f, 0.048f, 0.044f) + baseCol * 0.14f;
    float3 albedo = lerp(baseCol, charCol, isCharred);

    // Tangent-space normal perturbation
    float normalStrength = p.MaterialParams.x * lerp(1.0f, 0.65f, isCharred);
    float3 nGeom = SafeNormalize(input.WorldNormal, float3(0.0f, 1.0f, 0.0f));
    float3 tVec = SafeNormalize(input.WorldTangent.xyz - nGeom * dot(input.WorldTangent.xyz, nGeom), float3(1.0f, 0.0f, 0.0f));
    float3 bVec = SafeNormalize(cross(nGeom, tVec), float3(0.0f, 0.0f, 1.0f)) * input.WorldTangent.w;
    float3 nTs = nrmSample * 2.0f - 1.0f;
    nTs.xy *= normalStrength;
    float3 n = SafeNormalize(tVec * nTs.x + bVec * nTs.y + nGeom * max(0.001f, nTs.z), nGeom);

    float ao = clamp(input.VertexColor.r, 0.15f, 1.0f) * lerp(0.48f, 1.0f, rootAo) * lerp(0.76f, 1.0f, furrowH);
    float aoLightAffect = p.MaterialParams.y;
    float roughness = lerp(clamp(0.74f + (1.0f - furrowH) * 0.22f, 0.70f, 0.96f), 0.98f, isCharred);

    float3 sunDir = SafeNormalize(float3(0.45f, 0.65f, -0.55f), float3(0.0f, 1.0f, 0.0f));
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

    float nDotL = max(dot(n, sunDir), 0.0f);
    float3 viewDir = SafeNormalize(cam.CameraPos - input.WorldPos, float3(0.0f, 0.0f, 1.0f));
    float3 halfVec = SafeNormalize(sunDir + viewDir, n);
    float specPow = lerp(8.0f, 48.0f, 1.0f - roughness);
    float spec = (nDotL > 0.0f)
        ? (pow(max(dot(n, halfVec), 0.0f), specPow) * 0.14f * (1.0f - roughness))
        : 0.0f;
    float directAo = lerp(1.0f, ao, aoLightAffect);

    float3 directSun = sunColor * sunEnergy * (albedo * (nDotL * INV_PI) + spec) * directAo * shadow;

    float3 skyIbl = float3(0.10f, 0.13f, 0.18f) * iblIntensity;
    if (fl.IrradianceSrv != INVALID_BINDLESS)
    {
        TextureCube<float4> irrTex = ResourceDescriptorHeap[fl.IrradianceSrv];
        skyIbl = irrTex.SampleLevel(clampSamp, n, 0.0f).rgb * iblIntensity;
    }

    float3 radiance = directSun + albedo * skyIbl * ao;

    float2 velocity = ComputeVelocityUv(input.CurrClip, input.PrevClip);
    float3 safeRad = all(isfinite(radiance)) ? clamp(radiance, 0.0f, 65504.0f) : float3(0.0f, 0.0f, 0.0f);

    PsOut o;
    o.Color = float4(safeRad, 1.0f);
    o.Velocity = velocity;
    o.NormalRoughness = float4(n, roughness);
    o.AlbedoMetallic = float4(albedo, 0.0f);
    return o;
}
