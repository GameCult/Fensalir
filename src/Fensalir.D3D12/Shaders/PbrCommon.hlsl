// Shared SM 6.6 Bindless PBR structures, root constants, and shading/lighting helpers.
// Included by PbrMesh.vs.hlsl, PbrMesh.ps.hlsl, and custom material shaders.

#ifndef FENSALIR_PBR_COMMON_HLSL
#define FENSALIR_PBR_COMMON_HLSL

#include "BrdfCommon.hlsl"

static const uint INVALID_BINDLESS = 0xffffffffu;
static const uint CASCADE_COUNT = 4u;
static const uint PCF_TAPS = 16u;
static const uint TILE_SIZE = 16u;

struct PbrRootConstants
{
    uint FrameCameraSrv;   // 0
    uint FrameLightingSrv; // 1
    uint VertexSrv;        // 2 (direct) or TemplateSrv (indirect)
    uint IndexSrv;         // 3 (direct)
    uint MaterialSrv;      // 4 (direct)
    uint InstanceSrv;      // 5 (PbrInstance for direct, IndirectInstance for indirect)
    uint SamplerIdx;       // 6
    uint ClampSamplerIdx;  // 7
    uint FirstIndex;       // 8 (direct)
    uint BaseInstance;     // 9 (direct or written per-draw by ExecuteIndirect)
    uint IndirectMode;     // 10 (0 = direct, 1 = indirect)
    uint ActiveVerse;      // 11 (0xffffffffu = bypass verse mask filtering)
    uint VerseIdSrv;       // 12
    uint PortalBufferSrv;  // 13
    uint CustomDataSrv;    // 14
    uint CustomDataIndex;  // 15
};

#ifndef FENSALIR_CUSTOM_ROOT_CONSTANTS
ConstantBuffer<PbrRootConstants> gRoot : register(b0);
#endif

struct PortalQuadGpu
{
    float3 Center;
    float HalfWidth;
    float3 Right;
    float HalfHeight;
    float3 Up;
    uint TargetVerse;
    float4 ClipPlane;
};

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
    // Cut 18: SkyVisibilityPass indoor/horizon IBL occlusion + IblTint (16-byte aligned rows).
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

struct PunctualLightGpu
{
    float3 Position;
    float Range;
    float3 Color;
    float Intensity;
    float3 Direction;
    float InnerCos;
    float OuterCos;
    uint Type; // 0 = Point, 1 = Spot
    uint Pad0;
    uint Pad1;
};

struct PbrVertex
{
    float3 Position;
    float3 Normal;
    float2 Uv;
};

struct PbrInstance
{
    row_major float4x4 World;
    row_major float4x4 PrevWorld;
    row_major float4x4 NormalMatrix;
    uint MaterialIndex;
    uint VerseMask;
    uint Pad1;
    uint Pad2;
};

struct MeshDrawTemplateGpu
{
    uint VertexSrv;
    uint IndexSrv;
    uint MaterialSrv;
    uint FirstIndex;
    uint IndexCount;
    uint MaterialIndex;
    uint Pad0;
    uint Pad1;
};

struct IndirectInstanceGpu
{
    row_major float4x4 Model;
    row_major float4x4 PrevModel;
    row_major float4x4 NormalMatrix;
    float3 BoundsCenter;
    float BoundsRadius;
    uint MeshIndex;
    uint MaterialIndex;
    uint VerseMask;
    uint Pad1;
};

struct PbrMaterial
{
    float4 BaseColorFactor;
    float4 EmissiveFactorAndMetallic;
    float RoughnessFactor;
    float NormalScale;
    uint BaseColorSrv;
    uint MetallicRoughnessSrv;
    uint NormalSrv;
    uint EmissiveSrv;
    uint DoubleSided;
    uint AlphaMode;
    float AlphaCutoff;
    uint MaterialFlags;
    uint SheenColorRoughnessPacked;
    float ClothWrapSubsurface;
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

struct PbrVsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float ViewDepth : TEXCOORD3;
    nointerpolation uint MaterialIndex : TEXCOORD4;
    nointerpolation uint MaterialSrv : TEXCOORD5;
    float4 CurrClip : TEXCOORD6;
    float4 PrevClip : TEXCOORD7;
};

struct PbrPsOut
{
    float4 Color : SV_Target0;
    float2 Velocity : SV_Target1;
    float4 NormalRoughness : SV_Target2;
    float4 AlbedoMetallic : SV_Target3;
};

float3 Fensalir_SafeNormalize(float3 v, float3 fallback)
{
    float len2 = dot(v, v);
    return (len2 > 1e-12f && isfinite(len2)) ? (v * rsqrt(len2)) : fallback;
}

float3 PerturbNormal(float3 worldPos, float3 baseN, float2 uv, float3 mapNormal, float scale)
{
    float baseNLen2 = dot(baseN, baseN);
    float3 n = (baseNLen2 > 1e-12f && isfinite(baseNLen2)) ? (baseN * rsqrt(baseNLen2)) : float3(0.0f, 1.0f, 0.0f);
    float3 dp1 = ddx(worldPos);
    float3 dp2 = ddy(worldPos);
    float2 duv1 = ddx(uv);
    float2 duv2 = ddy(uv);

    float det = duv1.x * duv2.y - duv1.y * duv2.x;
    if (abs(det) < 1e-8f || !isfinite(det))
    {
        return n;
    }

    float invSign = (det < 0.0f) ? -1.0f : 1.0f;
    float3 rawT = (dp1 * duv2.y - dp2 * duv1.y) * invSign;
    float rawTLen2 = dot(rawT, rawT);
    if (rawTLen2 <= 1e-12f || !isfinite(rawTLen2))
    {
        return n;
    }
    float3 t = rawT * rsqrt(rawTLen2);

    float3 orthoT = t - n * dot(n, t);
    float orthoTLen2 = dot(orthoT, orthoT);
    if (orthoTLen2 <= 1e-12f || !isfinite(orthoTLen2))
    {
        return n;
    }
    t = orthoT * rsqrt(orthoTLen2);
    float3 b = cross(n, t) * invSign;

    float3 tsN = mapNormal * 2.0f - 1.0f;
    tsN.xy *= scale;
    float tsLen2 = dot(tsN, tsN);
    if (tsLen2 <= 1e-12f || !isfinite(tsLen2))
    {
        return n;
    }
    tsN *= rsqrt(tsLen2);
    return Fensalir_SafeNormalize(t * tsN.x + b * tsN.y + n * tsN.z, n);
}

float3 EvalDirectionalLight(float3 n, float3 v, float3 l, float3 radiance, float3 albedo, float metallic, float roughness, float3 f0)
{
    float nDotL = saturate(dot(n, l));
    if (nDotL <= 0.0f)
    {
        return 0.0f;
    }

    float3 hSum = v + l;
    float hLen2 = dot(hSum, hSum);
    float3 h = (hLen2 > 1e-12f && isfinite(hLen2)) ? (hSum * rsqrt(hLen2)) : n;
    float nDotV = max(dot(n, v), 1e-4f);
    float nDotH = saturate(dot(n, h));
    float vDotH = saturate(dot(v, h));

    float d = DistributionGgx(nDotH, roughness);
    float g = GeometrySmith(nDotV, nDotL, roughness);
    float3 f = FresnelSchlick(vDotH, f0);

    float3 numerator = d * g * f;
    float denom = max(4.0f * nDotV * nDotL, 1e-4f);
    float3 specular = numerator / denom;

    float3 kD = (1.0f - f) * (1.0f - metallic);
    float3 diffuse = kD * albedo / PI;

    return (diffuse + specular) * radiance * nDotL;
}

float InterleavedGradientNoise(float2 pixelPos)
{
    return frac(52.9829189f * frac(dot(pixelPos, float2(0.06711056f, 0.00583715f))));
}

float2 VogelDiskSample(uint sampleIndex, uint sampleCount, float phi)
{
    const float goldenAngle = 2.4f;
    float r = sqrt((float(sampleIndex) + 0.5f) / float(sampleCount));
    float theta = float(sampleIndex) * goldenAngle + phi;
    return float2(cos(theta), sin(theta)) * r;
}

float SampleShadowCascade(ShadowDataGpu sd, float3 worldPos, float3 geomNormal, float viewDepth, float2 screenPos, uint clampSamplerIdx)
{
    if (sd.ShadowMapSrv == INVALID_BINDLESS)
    {
        return 1.0f;
    }

    uint cascade = CASCADE_COUNT - 1u;
    if (viewDepth < sd.SplitDistances.x) { cascade = 0u; }
    else if (viewDepth < sd.SplitDistances.y) { cascade = 1u; }
    else if (viewDepth < sd.SplitDistances.z) { cascade = 2u; }

    float3 lightDir = Fensalir_SafeNormalize(sd.LightDirAndNormalOffset.xyz, float3(0.0f, 1.0f, 0.0f));
    float nDotL = saturate(dot(geomNormal, lightDir));
    float normalOffset = sd.LightDirAndNormalOffset.w * (1.0f + float(cascade) * 0.6f);
    float3 offsetPos = worldPos + geomNormal * (normalOffset * (1.0f - nDotL * 0.5f));

    float4 lightClip = mul(float4(offsetPos, 1.0f), sd.LightViewProj[cascade]);
    if (lightClip.w <= 0.0f)
    {
        return 1.0f;
    }

    float3 ndc = lightClip.xyz / lightClip.w;
    float2 uv = float2(ndc.x * 0.5f + 0.5f, 0.5f - ndc.y * 0.5f);
    if (uv.x <= 0.0f || uv.x >= 1.0f || uv.y <= 0.0f || uv.y >= 1.0f || ndc.z <= 0.0f || ndc.z >= 1.0f)
    {
        return 1.0f;
    }

    Texture2DArray<float> shadowMap = ResourceDescriptorHeap[sd.ShadowMapSrv];
    SamplerState clampSmp = SamplerDescriptorHeap[clampSamplerIdx];

    float bias = sd.DepthBias * (1.0f + (1.0f - nDotL) * 2.0f);
    float receiverDepth = ndc.z - bias;
    float invSize = 1.0f / max(sd.ShadowMapSize, 1.0f);
    float filterRadius = (1.8f + float(cascade) * 0.35f) * invSize;
    float phi = InterleavedGradientNoise(screenPos) * 2.0f * PI;

    float lit = 0.0f;
    [unroll]
    for (uint i = 0u; i < PCF_TAPS; i++)
    {
        float2 offset = VogelDiskSample(i, PCF_TAPS, phi) * filterRadius;
        float storedDepth = shadowMap.SampleLevel(clampSmp, float3(uv + offset, float(cascade)), 0.0f);
        lit += (receiverDepth <= storedDepth) ? 1.0f : 0.0f;
    }
    lit /= float(PCF_TAPS);

    // Smoothly fade shadows out near the end of the last cascade.
    float farEnd = sd.SplitDistances.w;
    float fade = saturate((farEnd - viewDepth) / max(farEnd * 0.12f, 0.001f));
    return lerp(1.0f, lit, fade);
}

float ComputeSpecularOcclusion(float nDotV, float ao, float roughness)
{
    return saturate(pow(max(nDotV + ao, 1e-4f), exp2(-16.0f * roughness - 1.0f)) - 1.0f + ao);
}

bool Fensalir_ShouldClipVerseAndPortal(PbrRootConstants root, float4 svPosition, float3 worldPos)
{
    if (root.VerseIdSrv != INVALID_BINDLESS && root.ActiveVerse != INVALID_BINDLESS)
    {
        Texture2D<uint2> verseIdTex = ResourceDescriptorHeap[root.VerseIdSrv];
        uint2 vp = verseIdTex.Load(int3(svPosition.xy, 0));
        if (vp.x != root.ActiveVerse)
        {
            return true;
        }
        if (root.PortalBufferSrv != INVALID_BINDLESS && vp.y >= 1u && vp.y <= 254u)
        {
            StructuredBuffer<PortalQuadGpu> portals = ResourceDescriptorHeap[root.PortalBufferSrv];
            if (dot(float4(worldPos, 1.0f), portals[vp.y - 1u].ClipPlane) < 0.0f)
            {
                return true;
            }
        }
    }
    return false;
}

float2 Fensalir_ComputeVelocityUv(float4 currClip, float4 prevClip)
{
    // Jitter-free screen-space motion vector in UV delta (currUv - prevUv).
    if (currClip.w <= 1e-6f || prevClip.w <= 1e-6f || !all(isfinite(currClip)) || !all(isfinite(prevClip)))
    {
        return float2(0.0f, 0.0f);
    }
    float2 currNdc = currClip.xy / currClip.w;
    float2 prevNdc = prevClip.xy / prevClip.w;
    return (currNdc - prevNdc) * float2(0.5f, -0.5f);
}

void Fensalir_SampleStandardMaterial(
    PbrMaterial mat,
    float2 uv,
    float3 worldPos,
    float3 worldNormal,
    bool isFrontFace,
    uint samplerIdx,
    out float4 baseColor,
    out float metallic,
    out float roughness,
    out float3 geomN,
    out float3 n,
    out float3 emissive)
{
    SamplerState smp = SamplerDescriptorHeap[samplerIdx];

    // BaseColor texture is uploaded as R8G8B8A8_UNorm_SRgb (hardware linear filtering).
    baseColor = mat.BaseColorFactor;
    if (mat.BaseColorSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> baseTex = ResourceDescriptorHeap[NonUniformResourceIndex(mat.BaseColorSrv)];
        baseColor *= baseTex.Sample(smp, uv);
    }

    if (mat.AlphaMode == 1u && baseColor.a < mat.AlphaCutoff)
    {
        discard;
    }

    metallic = mat.EmissiveFactorAndMetallic.w;
    roughness = mat.RoughnessFactor;
    if (mat.MetallicRoughnessSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> mrTex = ResourceDescriptorHeap[NonUniformResourceIndex(mat.MetallicRoughnessSrv)];
        float4 mr = mrTex.Sample(smp, uv);
        roughness *= mr.g;
        metallic *= mr.b;
    }
    roughness = clamp(roughness, 0.05f, 1.0f);
    metallic = saturate(metallic);

    geomN = Fensalir_SafeNormalize(worldNormal, float3(0.0f, 1.0f, 0.0f));
    if (mat.DoubleSided != 0u && !isFrontFace)
    {
        geomN = -geomN;
    }

    n = geomN;
    if (mat.NormalSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> normTex = ResourceDescriptorHeap[NonUniformResourceIndex(mat.NormalSrv)];
        float3 normSample = normTex.Sample(smp, uv).xyz;
        n = PerturbNormal(worldPos, geomN, uv, normSample, mat.NormalScale);
    }

    emissive = mat.EmissiveFactorAndMetallic.rgb;
    if (mat.EmissiveSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> emTex = ResourceDescriptorHeap[NonUniformResourceIndex(mat.EmissiveSrv)];
        emissive *= emTex.Sample(smp, uv).rgb;
    }
}

float3 Fensalir_EvaluatePbrLightingWithMaterial(
    PbrRootConstants root,
    PbrFrameCameraGpu cam,
    FrameLightingDataGpu fl,
    float4 svPosition,
    float3 worldPos,
    float3 geomN,
    float3 n,
    float viewDepth,
    float3 baseColorRgb,
    float metallic,
    float roughness,
    float3 emissive,
    uint materialFlags,
    uint sheenColorRoughnessPacked,
    float clothWrapSubsurface)
{
    SamplerState clampSmp = SamplerDescriptorHeap[root.ClampSamplerIdx];

    float3 v = Fensalir_SafeNormalize(cam.CameraPos - worldPos, float3(0.0f, 0.0f, 1.0f));
    float nDotV = max(dot(n, v), 1e-4f);
    float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), baseColorRgb, metallic);
    bool isCloth = (materialFlags & MAT_FLAG_CLOTH) != 0u;
    BrdfClothParams cloth = Brdf_UnpackClothParams(sheenColorRoughnessPacked, clothWrapSubsurface);

    float skyVis = 1.0f;
    if (fl.HeightOccSrv != INVALID_BINDLESS || fl.SkyVisSrv != INVALID_BINDLESS)
    {
        float2 skyUv = (worldPos.xz - fl.SkyVisWorldMinXZ) * fl.SkyVisWorldInvSizeXZ;
        if (all(skyUv >= 0.0f) && all(skyUv <= 1.0f))
        {
            float roofFactor = 1.0f;
            if (fl.HeightOccSrv != INVALID_BINDLESS)
            {
                Texture2D<float> heightOccTex = ResourceDescriptorHeap[fl.HeightOccSrv];
                float roofY = heightOccTex.SampleLevel(clampSmp, skyUv, 0.0f);
                if (roofY > worldPos.y + 0.50f)
                {
                    roofFactor = lerp(1.0f, 0.14f, smoothstep(0.50f, 2.20f, roofY - worldPos.y));
                }
            }

            float horizonVis = 1.0f;
            if (fl.SkyVisSrv != INVALID_BINDLESS)
            {
                Texture2D<float4> skyVisTex = ResourceDescriptorHeap[fl.SkyVisSrv];
                float4 hSin = skyVisTex.SampleLevel(clampSmp, skyUv, 0.0f);
                float4 w = float4(max(n.x, 0.15f), max(-n.x, 0.15f), max(n.z, 0.15f), max(-n.z, 0.15f));
                w /= dot(w, 1.0f);
                horizonVis = saturate(1.0f - dot(hSin, w) * 0.85f);
            }

            skyVis = clamp(roofFactor * lerp(0.25f, 1.0f, horizonVis), 0.10f, 1.0f);
        }
    }

    float3 color = 0.0f;
    float iblIntensity = 1.0f;

    float contactShadow = 1.0f;
    if (fl.ContactShadowSrv != INVALID_BINDLESS)
    {
        Texture2D<float> csTex = ResourceDescriptorHeap[fl.ContactShadowSrv];
        int2 px = int2(svPosition.xy);
        contactShadow = csTex.Load(int3(px, 0));
    }

    if (fl.ShadowDataSrv != INVALID_BINDLESS)
    {
        StructuredBuffer<ShadowDataGpu> shadowDatas = ResourceDescriptorHeap[fl.ShadowDataSrv];
        ShadowDataGpu sd = shadowDatas[0];
        float3 sunDir = Fensalir_SafeNormalize(sd.LightDirAndNormalOffset.xyz, float3(0.0f, 1.0f, 0.0f));
        float3 sunRadiance = sd.LightColorAndIntensity.rgb * sd.LightColorAndIntensity.w;
        float shadow = SampleShadowCascade(sd, worldPos, geomN, viewDepth, svPosition.xy, root.ClampSamplerIdx) * contactShadow;
        [branch]
        if (isCloth)
        {
            color += Brdf_EvalDirectCloth(n, v, sunDir, sunRadiance, baseColorRgb, metallic, roughness, f0, cloth) * shadow;
        }
        else
        {
            color += EvalDirectionalLight(n, v, sunDir, sunRadiance, baseColorRgb, metallic, roughness, f0) * shadow;
            color += Brdf_EvalFrostGlint(worldPos, n, v, sunDir, sunRadiance, roughness, skyVis, 1.0f) * shadow;
        }
        iblIntensity = sd.IblIntensity;
    }
    else
    {
        // Legacy fallback lighting when no shadow pass is bound (e.g. Cut 2 test).
        float3 keyDir = normalize(float3(0.58f, 0.68f, 0.45f));
        float3 keyRadiance = float3(4.2f, 3.85f, 3.4f);
        float3 fillDir = normalize(float3(-0.72f, -0.25f, -0.65f));
        float3 fillRadiance = float3(1.1f, 1.55f, 2.35f);
        float3 backDir = normalize(float3(-0.2f, 0.85f, -0.5f));
        float3 backRadiance = float3(0.55f, 0.65f, 0.85f);

        [branch]
        if (isCloth)
        {
            color += Brdf_EvalDirectCloth(n, v, keyDir, keyRadiance, baseColorRgb, metallic, roughness, f0, cloth);
            color += Brdf_EvalDirectCloth(n, v, fillDir, fillRadiance, baseColorRgb, metallic, roughness, f0, cloth);
            color += Brdf_EvalDirectCloth(n, v, backDir, backRadiance, baseColorRgb, metallic, roughness, f0, cloth);
        }
        else
        {
            color += EvalDirectionalLight(n, v, keyDir, keyRadiance, baseColorRgb, metallic, roughness, f0);
            color += EvalDirectionalLight(n, v, fillDir, fillRadiance, baseColorRgb, metallic, roughness, f0);
            color += EvalDirectionalLight(n, v, backDir, backRadiance, baseColorRgb, metallic, roughness, f0);
        }
    }

    // Tiled dynamic point & spot lights.
    if (fl.LightBufferSrv != INVALID_BINDLESS &&
        fl.TileLightHeaderSrv != INVALID_BINDLESS &&
        fl.TileLightIndicesSrv != INVALID_BINDLESS &&
        fl.LightCount > 0u &&
        fl.TileCountX > 0u)
    {
        StructuredBuffer<PunctualLightGpu> lights = ResourceDescriptorHeap[fl.LightBufferSrv];
        StructuredBuffer<uint2> tileHeaders = ResourceDescriptorHeap[fl.TileLightHeaderSrv];
        StructuredBuffer<uint> tileIndices = ResourceDescriptorHeap[fl.TileLightIndicesSrv];

        uint2 tile = uint2(svPosition.xy) / TILE_SIZE;
        uint tileIdx = tile.y * fl.TileCountX + tile.x;
        uint2 header = tileHeaders[tileIdx];

        for (uint i = 0u; i < header.y; i++)
        {
            uint lightIdx = tileIndices[header.x + i];
            PunctualLightGpu light = lights[lightIdx];
            float3 toLight = light.Position - worldPos;
            float d2 = dot(toLight, toLight);
            float d = sqrt(max(d2, 1e-6f));
            if (d >= light.Range)
            {
                continue;
            }

            float3 l = toLight / d;
            float normDist = saturate(d / max(light.Range, 0.001f));
            float win = saturate(1.0f - normDist * normDist * normDist * normDist);
            float atten = (win * win) / (d2 + 0.01f);

            if (light.Type == 1u)
            {
                float cosAngle = dot(-l, Fensalir_SafeNormalize(light.Direction, float3(0.0f, -1.0f, 0.0f)));
                float spotFactor = saturate((cosAngle - light.OuterCos) / max(light.InnerCos - light.OuterCos, 1e-4f));
                atten *= spotFactor * spotFactor;
            }

            if (atten > 1e-5f)
            {
                float3 radiance = light.Color * (light.Intensity * atten);
                [branch]
                if (isCloth)
                {
                    color += Brdf_EvalDirectCloth(n, v, l, radiance, baseColorRgb, metallic, roughness, f0, cloth);
                }
                else
                {
                    color += EvalDirectionalLight(n, v, l, radiance, baseColorRgb, metallic, roughness, f0);
                }
            }
        }
    }

    float ao = 1.0f;
    if (fl.AoSrv != INVALID_BINDLESS)
    {
        Texture2D<float> aoTex = ResourceDescriptorHeap[fl.AoSrv];
        int2 px = int2(svPosition.xy);
        ao = saturate(aoTex.Load(int3(px, 0)));
    }

    if (fl.IrradianceSrv != INVALID_BINDLESS &&
        fl.PmremSrv != INVALID_BINDLESS &&
        fl.BrdfLutSrv != INVALID_BINDLESS)
    {
        TextureCube<float4> irradianceTex = ResourceDescriptorHeap[fl.IrradianceSrv];
        TextureCube<float4> pmremTex = ResourceDescriptorHeap[fl.PmremSrv];
        Texture2D<float2> brdfLutTex = ResourceDescriptorHeap[fl.BrdfLutSrv];

        float3 r = reflect(-v, n);
        float maxMip = max(float(fl.PmremMipCount) - 1.0f, 0.0f);
        float3 irradiance = irradianceTex.SampleLevel(clampSmp, n, 0.0f).rgb;
        float3 prefiltered = pmremTex.SampleLevel(clampSmp, r, roughness * maxMip).rgb;
        float2 envBrdf = brdfLutTex.SampleLevel(clampSmp, float2(nDotV, roughness), 0.0f);
        float specAo = ComputeSpecularOcclusion(nDotV, ao, roughness);

        [branch]
        if (isCloth)
        {
            float3 prefilteredSheen = pmremTex.SampleLevel(clampSmp, r, cloth.SheenRoughness * maxMip).rgb;
            float3 clothIbl = Brdf_EvalIblCloth(
                irradiance, prefiltered, prefilteredSheen, envBrdf,
                baseColorRgb, metallic, roughness, f0, nDotV, ao, specAo, cloth);
            color += clothIbl * (fl.IblTint * skyVis * iblIntensity);
        }
        else
        {
            float3 f = FresnelSchlickRoughness(nDotV, f0, roughness);
            float3 kD = (1.0f - f) * (1.0f - metallic);
            float3 diffuseIbl = irradiance * baseColorRgb * kD * ao;
            float3 specularIbl = prefiltered * (f * envBrdf.x + envBrdf.y) * specAo;
            color += (diffuseIbl + specularIbl) * (fl.IblTint * skyVis * iblIntensity);
        }
    }
    else
    {
        float hemi = 0.5f + 0.5f * n.y;
        float3 ambientIrradiance = lerp(float3(0.06f, 0.09f, 0.14f), float3(0.24f, 0.30f, 0.42f), hemi);
        float specAo = ComputeSpecularOcclusion(nDotV, ao, roughness);
        [branch]
        if (isCloth)
        {
            float2 fallbackBrdf = float2(1.0f - roughness * 0.5f, 0.04f);
            float3 clothFallback = Brdf_EvalIblCloth(
                ambientIrradiance, ambientIrradiance, ambientIrradiance, fallbackBrdf,
                baseColorRgb, metallic, roughness, f0, nDotV, ao, specAo, cloth);
            color += clothFallback * (fl.IblTint * skyVis * iblIntensity);
        }
        else
        {
            float3 fresnelView = FresnelSchlick(nDotV, f0);
            float3 fallbackIbl =
                baseColorRgb * ambientIrradiance * (1.0f - metallic * 0.65f) * ao +
                fresnelView * ambientIrradiance * (1.1f - roughness * 0.7f) * specAo;
            color += fallbackIbl * (fl.IblTint * skyVis * iblIntensity);
        }
    }

    if (fl.ZoneTintSrv != INVALID_BINDLESS && fl.ZoneIntensity > 0.0f && any(fl.ZoneWorldInvSizeXZ != 0.0f))
    {
        float2 zoneUv = saturate((worldPos.xz - fl.ZoneWorldMinXZ) * fl.ZoneWorldInvSizeXZ);
        Texture2D<float4> zoneTex = ResourceDescriptorHeap[fl.ZoneTintSrv];
        float3 zLow = zoneTex.SampleLevel(clampSmp, zoneUv, fl.ZoneLodLow).rgb;
        float3 zHigh = zoneTex.SampleLevel(clampSmp, zoneUv, fl.ZoneLodHigh).rgb * fl.ZoneSkyBoost;
        float upT = sqrt(saturate((n.y + 1.0f) * 0.5f));
        float3 zoneLight = lerp(zLow, zHigh, upT) * fl.ZoneIntensity;
        float specAoZone = ComputeSpecularOcclusion(nDotV, ao, roughness);
        float3 fresnelView = FresnelSchlick(nDotV, f0);
        color += zoneLight * (
            baseColorRgb * (1.0f - metallic * 0.65f) * ao +
            fresnelView * (1.1f - roughness * 0.7f) * specAoZone);
    }

    color += emissive * 1.6f;
    return color;
}

// Public Cut 0d ABI (12-arg non-cloth wrapper preserving custom material shaders & tests).
float3 Fensalir_EvaluatePbrLighting(
    PbrRootConstants root,
    PbrFrameCameraGpu cam,
    FrameLightingDataGpu fl,
    float4 svPosition,
    float3 worldPos,
    float3 geomN,
    float3 n,
    float viewDepth,
    float3 baseColorRgb,
    float metallic,
    float roughness,
    float3 emissive)
{
    return Fensalir_EvaluatePbrLightingWithMaterial(
        root, cam, fl, svPosition, worldPos, geomN, n, viewDepth,
        baseColorRgb, metallic, roughness, emissive,
        0u, 0u, 0.0f);
}

#endif
