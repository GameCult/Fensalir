// SM 6.6 Bindless Verbatim port of Rust to Dust decal_pom.gdshader (Pixel Shader)
// 4x4 atlas POM raymarch (6 linear steps + 1 secant step), combat heat glow (tiles 12..14),
// and full PBR + 4-split PSSM + IBL direct shading into PbrMeshPass.HdrColor.

static const float PI = 3.14159265359f;
static const uint INVALID_BINDLESS = 0xffffffffu;
static const uint CASCADE_COUNT = 4u;
static const uint PCF_TAPS = 16u;

struct DecalRootConstants
{
    uint FrameCameraSrv;     // 0
    uint FrameLightingSrv;   // 1
    uint InstanceSrv;        // 2
    uint AlbedoSrv;          // 3
    uint NormalSrv;          // 4
    uint OrmhSrv;            // 5
    uint LinearClampSampler; // 6
    float NormalOffset;      // 7
    float NormalDepth;       // 8
    float DefaultDepthScale; // 9
    float HeatEmissionEnergy;// 10
    uint BaseInstance;       // 11
};

ConstantBuffer<DecalRootConstants> gRoot : register(b0);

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

struct VsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float3 WorldTangent : TEXCOORD2;
    float3 WorldBitangent : TEXCOORD3;
    float2 Uv : TEXCOORD4;
    float ViewDepth : TEXCOORD5;
    nointerpolation float4 Custom : TEXCOORD6;
};

float3 SafeNormalize(float3 v, float3 fallback)
{
    float len2 = dot(v, v);
    return (len2 > 1e-12f && isfinite(len2)) ? (v * rsqrt(len2)) : fallback;
}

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
    return f0 + (1.0f - f0) * pow(max(1e-6f, saturate(1.0f - cosTheta)), 5.0f);
}

float3 FresnelSchlickRoughness(float cosTheta, float3 f0, float roughness)
{
    float invR = 1.0f - roughness;
    return f0 + (max(float3(invR, invR, invR), f0) - f0) * pow(max(1e-6f, saturate(1.0f - cosTheta)), 5.0f);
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

    float3 lightDir = SafeNormalize(sd.LightDirAndNormalOffset.xyz, float3(0.0f, 1.0f, 0.0f));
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
    SamplerState clampSmp = SamplerDescriptorHeap[gRoot.LinearClampSampler];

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

    float farEnd = sd.SplitDistances.w;
    float fade = saturate((farEnd - viewDepth) / max(farEnd * 0.12f, 0.001f));
    return lerp(1.0f, lit, fade);
}

float ComputeSpecularOcclusion(float nDotV, float ao, float roughness)
{
    return saturate(pow(max(nDotV + ao, 1e-4f), exp2(-16.0f * roughness - 1.0f)) - 1.0f + ao);
}

float4 main(VsOut input) : SV_Target0
{
    const int POM_STEPS = 6;
    const float CELL_SIZE = 0.25f;

    float tile_idx = floor(clamp(input.Custom.x + 0.5f, 0.0f, 15.0f));
    float heat_glow = saturate(input.Custom.y);
    float opacity = saturate(input.Custom.z);
    float depth_scale = input.Custom.w > 0.0001f ? input.Custom.w : gRoot.DefaultDepthScale;

    float col_idx = fmod(tile_idx, 4.0f);
    float row_idx = floor(tile_idx * 0.25f);
    float2 cell_origin = float2(col_idx, row_idx) * CELL_SIZE;

    // Hoist screen-space derivatives above any non-uniform control flow / discard.
    float2 d_uv_dx = ddx(input.Uv * CELL_SIZE);
    float2 d_uv_dy = ddy(input.Uv * CELL_SIZE);

    // Soft outer edge fade on local quad UV (descending smoothsteps inverted for HLSL safety).
    float edge_fade = smoothstep(0.0f, 0.04f, input.Uv.x)
        * (1.0f - smoothstep(0.96f, 1.0f, input.Uv.x))
        * smoothstep(0.0f, 0.04f, input.Uv.y)
        * (1.0f - smoothstep(0.96f, 1.0f, input.Uv.y));

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    float3 v = SafeNormalize(cam.CameraPos - input.WorldPos, float3(0.0f, 0.0f, 1.0f));
    float3 n_dir = SafeNormalize(input.WorldNormal, float3(0.0f, 1.0f, 0.0f));
    float3 t_dir = SafeNormalize(input.WorldTangent, float3(1.0f, 0.0f, 0.0f));
    float3 b_dir = SafeNormalize(input.WorldBitangent, cross(n_dir, t_dir));
    float3 view_ts = SafeNormalize(float3(dot(v, t_dir), dot(v, b_dir), dot(v, n_dir)), float3(0.0f, 0.0f, 1.0f));

    // Clamp grazing Z so oblique rays stay well-behaved without sliding out of the tile.
    float vz = max(view_ts.z, 0.22f);
    float2 p_dir = -(view_ts.xy / vz) * depth_scale;

    Texture2D<float4> albedoTex = ResourceDescriptorHeap[gRoot.AlbedoSrv];
    Texture2D<float4> normalTex = ResourceDescriptorHeap[gRoot.NormalSrv];
    Texture2D<float4> ormhTex = ResourceDescriptorHeap[gRoot.OrmhSrv];
    SamplerState clampSmp = SamplerDescriptorHeap[gRoot.LinearClampSampler];

    // 6 linear POM steps from surface (layer_depth=0, height=1) into recess (layer_depth=1, height=0).
    float step_size = 1.0f / float(POM_STEPS);
    float2 delta_uv = p_dir * step_size;

    float2 cur_uv = input.Uv;
    float cur_layer_depth = 0.0f;
    float cur_tex_depth = 1.0f - ormhTex.SampleLevel(clampSmp, cell_origin + clamp(cur_uv, 0.002f, 0.998f) * CELL_SIZE, 0.0f).a;

    float2 prev_uv = cur_uv;
    float prev_layer_depth = cur_layer_depth;
    float prev_tex_depth = cur_tex_depth;

    [loop]
    for (int i = 0; i < POM_STEPS; i++)
    {
        if (cur_layer_depth >= cur_tex_depth)
        {
            break;
        }
        prev_uv = cur_uv;
        prev_layer_depth = cur_layer_depth;
        prev_tex_depth = cur_tex_depth;

        cur_uv += delta_uv;
        cur_layer_depth += step_size;
        cur_tex_depth = 1.0f - ormhTex.SampleLevel(clampSmp, cell_origin + clamp(cur_uv, 0.002f, 0.998f) * CELL_SIZE, 0.0f).a;
    }

    // 1 secant interpolation step.
    float after_d = cur_tex_depth - cur_layer_depth;
    float before_d = prev_tex_depth - prev_layer_depth;
    float denom = after_d - before_d;
    float weight = abs(denom) > 1e-5f ? saturate(after_d / denom) : 0.0f;
    float2 final_uv = lerp(cur_uv, prev_uv, weight);

    // Discard cleanly outside tile bounds so adjacent atlas cells never bleed.
    if (final_uv.x < 0.002f || final_uv.x > 0.998f || final_uv.y < 0.002f || final_uv.y > 0.998f)
    {
        discard;
    }

    float2 atlas_uv = cell_origin + final_uv * CELL_SIZE;
    float4 alb = albedoTex.SampleGrad(clampSmp, atlas_uv, d_uv_dx, d_uv_dy);
    float3 nrm_sample = normalTex.SampleGrad(clampSmp, atlas_uv, d_uv_dx, d_uv_dy).rgb;
    float4 ormh = ormhTex.SampleGrad(clampSmp, atlas_uv, d_uv_dx, d_uv_dy);

    float out_alpha = alb.a * edge_fade * opacity;
    if (out_alpha < 0.015f)
    {
        discard;
    }

    // Emissive rim & molten crater mask strictly for metallic armor hits (tiles 12..14 with metallic > 0.35).
    float is_combat = step(11.5f, tile_idx) * step(tile_idx, 14.5f);
    float metal_gate = smoothstep(0.35f, 0.75f, ormh.b);
    float rim_band = (1.0f - smoothstep(0.50f, 0.94f, ormh.a)) * smoothstep(0.08f, 0.55f, ormh.b);
    float bore_inner_ring = (1.0f - smoothstep(0.10f, 0.35f, ormh.a)) * smoothstep(0.01f, 0.16f, ormh.a);
    float hot_mask = saturate((rim_band * 1.15f + bore_inner_ring * 0.45f) * is_combat * metal_gate);
    float hot_intensity = heat_glow * hot_mask;
    float3 hot_col = lerp(float3(0.95f, 0.18f, 0.02f), float3(1.0f, 0.58f, 0.14f), smoothstep(0.25f, 0.90f, hot_intensity));
    float3 emission = hot_col * (hot_intensity * gRoot.HeatEmissionEnergy);

    // Tangent-space normal perturbation.
    float3 tsN = nrm_sample * 2.0f - 1.0f;
    tsN.xy *= gRoot.NormalDepth;
    tsN = SafeNormalize(tsN, float3(0.0f, 0.0f, 1.0f));
    float3 n = SafeNormalize(t_dir * tsN.x + b_dir * tsN.y + n_dir * tsN.z, n_dir);

    float ao = lerp(1.0f, saturate(ormh.r), 0.85f);
    float roughness = clamp(ormh.g, 0.12f, 0.98f);
    float metallic = saturate(ormh.b);
    float3 baseColor = alb.rgb;

    float nDotV = max(dot(n, v), 1e-4f);
    float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), baseColor, metallic);

    float3 color = 0.0f;
    float iblIntensity = 1.0f;

    if (gRoot.FrameLightingSrv != INVALID_BINDLESS)
    {
        StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
        FrameLightingDataGpu fl = flBuf[0];

        if (fl.ShadowDataSrv != INVALID_BINDLESS)
        {
            StructuredBuffer<ShadowDataGpu> shadowDatas = ResourceDescriptorHeap[fl.ShadowDataSrv];
            ShadowDataGpu sd = shadowDatas[0];
            float3 sunDir = SafeNormalize(sd.LightDirAndNormalOffset.xyz, float3(0.0f, 1.0f, 0.0f));
            float3 sunRadiance = sd.LightColorAndIntensity.rgb * sd.LightColorAndIntensity.w;
            float shadow = SampleShadowCascade(sd, input.WorldPos, n_dir, input.ViewDepth, input.Position.xy);
            color += EvalDirectionalLight(n, v, sunDir, sunRadiance, baseColor, metallic, roughness, f0) * shadow;
            iblIntensity = sd.IblIntensity;
        }
        else
        {
            float3 keyDir = normalize(float3(0.58f, 0.68f, 0.45f));
            float3 keyRadiance = float3(4.2f, 3.85f, 3.4f);
            float3 fillDir = normalize(float3(-0.72f, -0.25f, -0.65f));
            float3 fillRadiance = float3(1.1f, 1.55f, 2.35f);
            float3 backDir = normalize(float3(-0.2f, 0.85f, -0.5f));
            float3 backRadiance = float3(0.55f, 0.65f, 0.85f);

            color += EvalDirectionalLight(n, v, keyDir, keyRadiance, baseColor, metallic, roughness, f0);
            color += EvalDirectionalLight(n, v, fillDir, fillRadiance, baseColor, metallic, roughness, f0);
            color += EvalDirectionalLight(n, v, backDir, backRadiance, baseColor, metallic, roughness, f0);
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
            float3 diffuseIbl = irradiance * baseColor * kD * ao;
            float specAo = ComputeSpecularOcclusion(nDotV, ao, roughness);
            float3 specularIbl = prefiltered * (f * envBrdf.x + envBrdf.y) * specAo;

            color += (diffuseIbl + specularIbl) * iblIntensity;
        }
        else
        {
            float hemi = 0.5f + 0.5f * n.y;
            float3 ambientIrradiance = lerp(float3(0.06f, 0.09f, 0.14f), float3(0.24f, 0.30f, 0.42f), hemi);
            float3 fresnelView = FresnelSchlick(nDotV, f0);
            color += baseColor * ambientIrradiance * (1.0f - metallic * 0.65f) * ao;
            color += fresnelView * ambientIrradiance * (1.1f - roughness * 0.7f) * ComputeSpecularOcclusion(nDotV, ao, roughness);
        }
    }
    else
    {
        float3 keyDir = normalize(float3(0.58f, 0.68f, 0.45f));
        float3 keyRadiance = float3(4.2f, 3.85f, 3.4f);
        float3 fillDir = normalize(float3(-0.72f, -0.25f, -0.65f));
        float3 fillRadiance = float3(1.1f, 1.55f, 2.35f);
        color += EvalDirectionalLight(n, v, keyDir, keyRadiance, baseColor, metallic, roughness, f0);
        color += EvalDirectionalLight(n, v, fillDir, fillRadiance, baseColor, metallic, roughness, f0);

        float hemi = 0.5f + 0.5f * n.y;
        float3 ambientIrradiance = lerp(float3(0.06f, 0.09f, 0.14f), float3(0.24f, 0.30f, 0.42f), hemi);
        float3 fresnelView = FresnelSchlick(nDotV, f0);
        color += baseColor * ambientIrradiance * (1.0f - metallic * 0.65f) * ao;
        color += fresnelView * ambientIrradiance * (1.1f - roughness * 0.7f) * ComputeSpecularOcclusion(nDotV, ao, roughness);
    }

    color += emission;
    return float4(color, out_alpha);
}
