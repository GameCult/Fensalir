// SM 6.6 Bindless PBR Metallic-Roughness Pixel Shader
// Hardware sRGB albedo/emissive, alpha-mask cutout, DDS IBL + split-sum GGX BRDF LUT,
// 4-split PSSM cascaded shadows with 16-tap Vogel-disk PCF,
// Async Compute GTAO + specular occlusion, screen-space contact shadows,
// 16x16 tiled dynamic point/spot lights, and jitter-free R16G16_Float motion vectors.

static const float PI = 3.14159265359f;
static const uint INVALID_BINDLESS = 0xffffffffu;
static const uint CASCADE_COUNT = 4u;
static const uint PCF_TAPS = 16u;
static const uint TILE_SIZE = 16u;

struct PbrRootConstants
{
    uint FrameCameraSrv;   // 0
    uint FrameLightingSrv; // 1
    uint VertexSrv;        // 2
    uint IndexSrv;         // 3
    uint MaterialSrv;      // 4
    uint InstanceSrv;      // 5
    uint SamplerIdx;       // 6
    uint ClampSamplerIdx;  // 7
    uint FirstIndex;       // 8
    uint BaseInstance;     // 9
    uint IndirectMode;     // 10
    uint ActiveVerse;      // 11
    uint VerseIdSrv;       // 12
    uint PortalBufferSrv;  // 13
    uint Pad0;             // 14
    uint Pad1;             // 15
};

ConstantBuffer<PbrRootConstants> gRoot : register(b0);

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
    uint Pad0;
    uint Pad1;
    uint Pad2;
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
    float ViewDepth : TEXCOORD3;
    nointerpolation uint MaterialIndex : TEXCOORD4;
    nointerpolation uint MaterialSrv : TEXCOORD5;
    float4 CurrClip : TEXCOORD6;
    float4 PrevClip : TEXCOORD7;
};

struct PsOut
{
    float4 Color : SV_Target0;
    float2 Velocity : SV_Target1;
    float4 NormalRoughness : SV_Target2;
    float4 AlbedoMetallic : SV_Target3;
};

float DistributionGgx(float nDotH, float roughness)
{
    float a = roughness * roughness;
    float a2 = a * a;
    float denom = nDotH * nDotH * (a2 - 1.0f) + 1.0f;
    return a2 / max(PI * denom * denom, 1e-6f);
}

float GeometrySchlickGgx(float nDotV, float roughness)
{
    float r = roughness + 1.0f;
    float k = (r * r) / 8.0f;
    return nDotV / max(nDotV * (1.0f - k) + k, 1e-6f);
}

float GeometrySmith(float nDotV, float nDotL, float roughness)
{
    return GeometrySchlickGgx(nDotV, roughness) * GeometrySchlickGgx(nDotL, roughness);
}

float3 FresnelSchlick(float cosTheta, float3 f0)
{
    return f0 + (1.0f - f0) * pow(saturate(1.0f - cosTheta), 5.0f);
}

float3 FresnelSchlickRoughness(float cosTheta, float3 f0, float roughness)
{
    float invR = 1.0f - roughness;
    return f0 + (max(float3(invR, invR, invR), f0) - f0) * pow(saturate(1.0f - cosTheta), 5.0f);
}

float3 PerturbNormal(float3 worldPos, float3 baseN, float2 uv, float3 mapNormal, float scale)
{
    float3 n = normalize(baseN);
    float3 dp1 = ddx(worldPos);
    float3 dp2 = ddy(worldPos);
    float2 duv1 = ddx(uv);
    float2 duv2 = ddy(uv);

    float det = duv1.x * duv2.y - duv1.y * duv2.x;
    if (abs(det) < 1e-8f)
    {
        return n;
    }

    float invSign = (det < 0.0f) ? -1.0f : 1.0f;
    float3 t = normalize((dp1 * duv2.y - dp2 * duv1.y) * invSign);
    t = normalize(t - n * dot(n, t));
    float3 b = cross(n, t) * invSign;

    float3 tsN = mapNormal * 2.0f - 1.0f;
    tsN.xy *= scale;
    tsN = normalize(tsN);
    return normalize(t * tsN.x + b * tsN.y + n * tsN.z);
}

float3 EvalDirectionalLight(float3 n, float3 v, float3 l, float3 radiance, float3 albedo, float metallic, float roughness, float3 f0)
{
    float nDotL = saturate(dot(n, l));
    if (nDotL <= 0.0f)
    {
        return 0.0f;
    }

    float3 h = normalize(v + l);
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

float SampleShadowCascade(ShadowDataGpu sd, float3 worldPos, float3 geomNormal, float viewDepth, float2 screenPos)
{
    if (sd.ShadowMapSrv == INVALID_BINDLESS)
    {
        return 1.0f;
    }

    uint cascade = CASCADE_COUNT - 1u;
    if (viewDepth < sd.SplitDistances.x) { cascade = 0u; }
    else if (viewDepth < sd.SplitDistances.y) { cascade = 1u; }
    else if (viewDepth < sd.SplitDistances.z) { cascade = 2u; }

    float3 lightDir = normalize(sd.LightDirAndNormalOffset.xyz);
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
    SamplerState clampSmp = SamplerDescriptorHeap[gRoot.ClampSamplerIdx];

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

PsOut main(PsIn input, bool isFrontFace : SV_IsFrontFace)
{
    if (gRoot.VerseIdSrv != INVALID_BINDLESS && gRoot.ActiveVerse != INVALID_BINDLESS)
    {
        Texture2D<uint2> verseIdTex = ResourceDescriptorHeap[gRoot.VerseIdSrv];
        uint2 vp = verseIdTex.Load(int3(input.Position.xy, 0));
        if (vp.x != gRoot.ActiveVerse)
        {
            discard;
        }
        if (gRoot.PortalBufferSrv != INVALID_BINDLESS && vp.y >= 1u && vp.y <= 254u)
        {
            StructuredBuffer<PortalQuadGpu> portals = ResourceDescriptorHeap[gRoot.PortalBufferSrv];
            if (dot(float4(input.WorldPos, 1.0f), portals[vp.y - 1u].ClipPlane) < 0.0f)
            {
                discard;
            }
        }
    }

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    StructuredBuffer<PbrMaterial> materials = ResourceDescriptorHeap[input.MaterialSrv];
    PbrMaterial mat = materials[input.MaterialIndex];
    SamplerState smp = SamplerDescriptorHeap[gRoot.SamplerIdx];
    SamplerState clampSmp = SamplerDescriptorHeap[gRoot.ClampSamplerIdx];

    StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
    FrameLightingDataGpu fl = flBuf[0];

    // BaseColor texture is uploaded as R8G8B8A8_UNorm_SRgb (hardware linear filtering).
    float4 baseColor = mat.BaseColorFactor;
    if (mat.BaseColorSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> baseTex = ResourceDescriptorHeap[mat.BaseColorSrv];
        baseColor *= baseTex.Sample(smp, input.Uv);
    }

    if (mat.AlphaMode == 1u && baseColor.a < mat.AlphaCutoff)
    {
        discard;
    }

    float metallic = mat.EmissiveFactorAndMetallic.w;
    float roughness = mat.RoughnessFactor;
    if (mat.MetallicRoughnessSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> mrTex = ResourceDescriptorHeap[mat.MetallicRoughnessSrv];
        float4 mr = mrTex.Sample(smp, input.Uv);
        roughness *= mr.g;
        metallic *= mr.b;
    }
    roughness = clamp(roughness, 0.05f, 1.0f);
    metallic = saturate(metallic);

    float3 geomN = normalize(input.WorldNormal);
    if (mat.DoubleSided != 0u && !isFrontFace)
    {
        geomN = -geomN;
    }

    float3 n = geomN;
    if (mat.NormalSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> normTex = ResourceDescriptorHeap[mat.NormalSrv];
        float3 normSample = normTex.Sample(smp, input.Uv).xyz;
        n = PerturbNormal(input.WorldPos, geomN, input.Uv, normSample, mat.NormalScale);
    }

    float3 emissive = mat.EmissiveFactorAndMetallic.rgb;
    if (mat.EmissiveSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> emTex = ResourceDescriptorHeap[mat.EmissiveSrv];
        emissive *= emTex.Sample(smp, input.Uv).rgb;
    }

    float3 v = normalize(cam.CameraPos - input.WorldPos);
    float nDotV = max(dot(n, v), 1e-4f);
    float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), baseColor.rgb, metallic);

    float3 color = 0.0f;
    float iblIntensity = 1.0f;

    float contactShadow = 1.0f;
    if (fl.ContactShadowSrv != INVALID_BINDLESS)
    {
        Texture2D<float> csTex = ResourceDescriptorHeap[fl.ContactShadowSrv];
        int2 px = int2(input.Position.xy);
        contactShadow = csTex.Load(int3(px, 0));
    }

    if (fl.ShadowDataSrv != INVALID_BINDLESS)
    {
        StructuredBuffer<ShadowDataGpu> shadowDatas = ResourceDescriptorHeap[fl.ShadowDataSrv];
        ShadowDataGpu sd = shadowDatas[0];
        float3 sunDir = normalize(sd.LightDirAndNormalOffset.xyz);
        float3 sunRadiance = sd.LightColorAndIntensity.rgb * sd.LightColorAndIntensity.w;
        float shadow = SampleShadowCascade(sd, input.WorldPos, geomN, input.ViewDepth, input.Position.xy) * contactShadow;
        color += EvalDirectionalLight(n, v, sunDir, sunRadiance, baseColor.rgb, metallic, roughness, f0) * shadow;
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

        color += EvalDirectionalLight(n, v, keyDir, keyRadiance, baseColor.rgb, metallic, roughness, f0);
        color += EvalDirectionalLight(n, v, fillDir, fillRadiance, baseColor.rgb, metallic, roughness, f0);
        color += EvalDirectionalLight(n, v, backDir, backRadiance, baseColor.rgb, metallic, roughness, f0);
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

        uint2 tile = uint2(input.Position.xy) / TILE_SIZE;
        uint tileIdx = tile.y * fl.TileCountX + tile.x;
        uint2 header = tileHeaders[tileIdx];

        for (uint i = 0u; i < header.y; i++)
        {
            uint lightIdx = tileIndices[header.x + i];
            PunctualLightGpu light = lights[lightIdx];
            float3 toLight = light.Position - input.WorldPos;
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
                float cosAngle = dot(-l, normalize(light.Direction));
                float spotFactor = saturate((cosAngle - light.OuterCos) / max(light.InnerCos - light.OuterCos, 1e-4f));
                atten *= spotFactor * spotFactor;
            }

            if (atten > 1e-5f)
            {
                float3 radiance = light.Color * (light.Intensity * atten);
                color += EvalDirectionalLight(n, v, l, radiance, baseColor.rgb, metallic, roughness, f0);
            }
        }
    }

    float ao = 1.0f;
    if (fl.AoSrv != INVALID_BINDLESS)
    {
        Texture2D<float> aoTex = ResourceDescriptorHeap[fl.AoSrv];
        int2 px = int2(input.Position.xy);
        ao = saturate(aoTex.Load(int3(px, 0)));
    }

    float skyVis = 1.0f;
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
                float4 w = float4(max(n.x, 0.15f), max(-n.x, 0.15f), max(n.z, 0.15f), max(-n.z, 0.15f));
                w /= dot(w, 1.0f);
                horizonVis = saturate(1.0f - dot(hSin, w) * 0.85f);
            }

            skyVis = clamp(roofFactor * lerp(0.25f, 1.0f, horizonVis), 0.10f, 1.0f);
        }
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

        float3 f = FresnelSchlickRoughness(nDotV, f0, roughness);
        float3 kD = (1.0f - f) * (1.0f - metallic);
        float3 diffuseIbl = irradiance * baseColor.rgb * kD * ao;
        float specAo = ComputeSpecularOcclusion(nDotV, ao, roughness);
        float3 specularIbl = prefiltered * (f * envBrdf.x + envBrdf.y) * specAo;

        color += (diffuseIbl + specularIbl) * (fl.IblTint * skyVis * iblIntensity);
    }
    else
    {
        float hemi = 0.5f + 0.5f * n.y;
        float3 ambientIrradiance = lerp(float3(0.06f, 0.09f, 0.14f), float3(0.24f, 0.30f, 0.42f), hemi);
        float3 fresnelView = FresnelSchlick(nDotV, f0);
        float3 fallbackIbl =
            baseColor.rgb * ambientIrradiance * (1.0f - metallic * 0.65f) * ao +
            fresnelView * ambientIrradiance * (1.1f - roughness * 0.7f) * ComputeSpecularOcclusion(nDotV, ao, roughness);
        color += fallbackIbl * (fl.IblTint * skyVis * iblIntensity);
    }

    color += emissive * 1.6f;

    // Jitter-free screen-space motion vector in UV delta (currUv - prevUv).
    float2 currNdc = input.CurrClip.xy / max(input.CurrClip.w, 1e-6f);
    float2 prevNdc = input.PrevClip.xy / max(input.PrevClip.w, 1e-6f);
    float2 velocityUv = (currNdc - prevNdc) * float2(0.5f, -0.5f);

    PsOut o;
    o.Color = float4(color, 1.0f);
    o.Velocity = velocityUv;
    o.NormalRoughness = float4(normalize(n), roughness);
    o.AlbedoMetallic = float4(saturate(baseColor.rgb), metallic);
    return o;
}
