// SM 6.6 Bindless verbatim port of Rust to Dust tree_impostor.gdshader (pixel stage).
// 3-frame barycentric hemi-octahedral atlas albedo & normal blending, ALPHA_SCISSOR_THRESHOLD cutout
// (both DepthMaskMain and main), char blending, backlit SSS, 4-split PSSM + IBL, and exact motion vectors.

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
    float4 TimeAndGust;          // w = alpha_scissor_threshold
    float4 AlbedoColor;
    float4 BacklightAndStrength; // rgb = backlight, w = backlight_strength
    float4 MaterialParams;       // x = albedo_gain, y = ao_light_affect, z = roughness, w = specular
    float4 ImpostorParams;       // x = framesX, y = framesY, z = scale, w = unused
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
    float2 UvA : TEXCOORD1;
    float2 UvB : TEXCOORD2;
    float2 UvC : TEXCOORD3;
    float3 WorldTangent : TEXCOORD4;
    float3 WorldBinormal : TEXCOORD5;
    float4 CurrClip : TEXCOORD6;
    float4 PrevClip : TEXCOORD7;
    float ViewDepth : TEXCOORD8;
    float CrownY : TEXCOORD9;
    nointerpolation float2 FrameA : TEXCOORD10;
    nointerpolation float2 FrameB : TEXCOORD11;
    nointerpolation float2 FrameC : TEXCOORD12;
    nointerpolation float3 NormalA : TEXCOORD13;
    nointerpolation float3 NormalB : TEXCOORD14;
    nointerpolation float3 NormalC : TEXCOORD15;
    nointerpolation float3 Weights : TEXCOORD16;
    nointerpolation float Charred : TEXCOORD17;
    nointerpolation float InstPhase : TEXCOORD18;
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

float2 atlas_uv(float2 uv, float2 frame, float2 frameSize)
{
    return clamp(frameSize * (frame + clamp(uv, 0.0f, 1.0f)), 0.0f, 1.0f);
}

float3 unpack_normal(float4 tex, float3 tangent, float3 binormal, float3 normal)
{
    float3 n = SafeNormalize(tex.xyz * 2.0f - 1.0f, float3(0.0f, 0.0f, 1.0f));
    return SafeNormalize(tangent * n.x + binormal * n.y + normal * n.z, SafeNormalize(normal, float3(0.0f, 1.0f, 0.0f)));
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

void DepthMaskMain(PsIn input)
{
    StructuredBuffer<FoliageParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];
    FoliageParamsGpu p = paramsBuf[gRoot.ParamsIndex];

    if (gRoot.AlbedoTexSrv == INVALID_BINDLESS)
    {
        return;
    }
    Texture2D<float4> albedoTex = ResourceDescriptorHeap[gRoot.AlbedoTexSrv];
    float2 frameSize = 1.0f / max(float2(2.0f, 2.0f), p.ImpostorParams.xy);
    float alpha = albedoTex.Sample(clampSamp, atlas_uv(input.UvA, input.FrameA, frameSize)).a * input.Weights.x
                + albedoTex.Sample(clampSamp, atlas_uv(input.UvB, input.FrameB, frameSize)).a * input.Weights.y
                + albedoTex.Sample(clampSamp, atlas_uv(input.UvC, input.FrameC, frameSize)).a * input.Weights.z;
    if (alpha < p.TimeAndGust.w)
    {
        discard;
    }
}

PsOut main(PsIn input)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
    StructuredBuffer<FoliageParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];

    PbrFrameCameraGpu cam = camBuf[0];
    FrameLightingDataGpu fl = flBuf[0];
    FoliageParamsGpu p = paramsBuf[gRoot.ParamsIndex];

    float2 frameSize = 1.0f / max(float2(2.0f, 2.0f), p.ImpostorParams.xy);
    float2 atlasA = atlas_uv(input.UvA, input.FrameA, frameSize);
    float2 atlasB = atlas_uv(input.UvB, input.FrameB, frameSize);
    float2 atlasC = atlas_uv(input.UvC, input.FrameC, frameSize);

    float4 color = float4(0.14f, 0.22f, 0.08f, 1.0f);
    if (gRoot.AlbedoTexSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> albedoTex = ResourceDescriptorHeap[gRoot.AlbedoTexSrv];
        color = albedoTex.Sample(clampSamp, atlasA) * input.Weights.x
              + albedoTex.Sample(clampSamp, atlasB) * input.Weights.y
              + albedoTex.Sample(clampSamp, atlasC) * input.Weights.z;
    }

    if (color.a < p.TimeAndGust.w)
    {
        discard;
    }

    float4 texA = float4(0.5f, 0.5f, 1.0f, 1.0f);
    float4 texB = float4(0.5f, 0.5f, 1.0f, 1.0f);
    float4 texC = float4(0.5f, 0.5f, 1.0f, 1.0f);
    if (gRoot.NormalTexSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> normalTex = ResourceDescriptorHeap[gRoot.NormalTexSrv];
        texA = normalTex.Sample(clampSamp, atlasA);
        texB = normalTex.Sample(clampSamp, atlasB);
        texC = normalTex.Sample(clampSamp, atlasC);
    }

    float3 n = SafeNormalize(
        unpack_normal(texA, input.WorldTangent, input.WorldBinormal, input.NormalA) * input.Weights.x +
        unpack_normal(texB, input.WorldTangent, input.WorldBinormal, input.NormalB) * input.Weights.y +
        unpack_normal(texC, input.WorldTangent, input.WorldBinormal, input.NormalC) * input.Weights.z,
        float3(0.0f, 1.0f, 0.0f));

    float leafAlpha = texA.a * input.Weights.x + texB.a * input.Weights.y + texC.a * input.Weights.z;
    float crownAo = lerp(0.60f, 1.04f, input.CrownY);
    float3 coolOlive = float3(0.86f, 0.94f, 0.88f);
    float3 warmOlive = float3(1.12f, 0.98f, 0.72f);
    float3 instVar = lerp(coolOlive, warmOlive, frac(input.InstPhase * 7.31f));
    float albedoGain = p.MaterialParams.x;
    float3 baseCol = clamp(color.rgb * albedoGain * crownAo * instVar, 0.0f, 0.32f);
    float3 charCol = float3(dot(color.rgb, float3(0.25f, 0.25f, 0.25f)) * 0.22f,
                            dot(color.rgb, float3(0.25f, 0.25f, 0.25f)) * 0.22f,
                            dot(color.rgb, float3(0.25f, 0.25f, 0.25f)) * 0.22f);
    float isCharred = saturate(input.Charred);
    float3 albedo = lerp(baseCol, charCol, isCharred);

    float ao = lerp(0.58f, 1.0f, input.CrownY);
    float roughness = p.MaterialParams.z;
    float3 backlight = lerp(albedo * p.BacklightAndStrength.rgb * lerp(0.55f, 1.25f, input.CrownY), float3(0.0f, 0.0f, 0.0f), isCharred)
        * leafAlpha * p.BacklightAndStrength.w;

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

    float3 viewDir = SafeNormalize(input.WorldPos - cam.CameraPos, float3(0.0f, 0.0f, -1.0f));
    float wrapNdotL = saturate(dot(n, sunDir) * 0.55f + 0.45f);
    float directAo = lerp(1.0f, ao, 0.65f);
    float3 directSun = sunColor * sunEnergy * (albedo * (wrapNdotL * INV_PI)) * directAo * shadow;

    float backDot = pow(saturate(dot(viewDir, sunDir)), 3.0f);
    float3 sss = backlight * sunColor * sunEnergy * (backDot * 0.65f + 0.15f * wrapNdotL) * shadow;

    float3 skyIbl = float3(0.10f, 0.13f, 0.18f) * iblIntensity;
    if (fl.IrradianceSrv != INVALID_BINDLESS)
    {
        TextureCube<float4> irrTex = ResourceDescriptorHeap[fl.IrradianceSrv];
        skyIbl = irrTex.SampleLevel(clampSamp, SafeNormalize(lerp(n, float3(0.0f, 1.0f, 0.0f), 0.5f), float3(0.0f, 1.0f, 0.0f)), 0.0f).rgb * iblIntensity;
    }

    float3 radiance = directSun + sss + albedo * skyIbl * ao;

    float2 velocity = ComputeVelocityUv(input.CurrClip, input.PrevClip);
    float3 safeRad = all(isfinite(radiance)) ? clamp(radiance, 0.0f, 65504.0f) : float3(0.0f, 0.0f, 0.0f);

    PsOut o;
    o.Color = float4(safeRad, 1.0f);
    o.Velocity = velocity;
    o.NormalRoughness = float4(n, roughness);
    o.AlbedoMetallic = float4(albedo, 0.0f);
    return o;
}
