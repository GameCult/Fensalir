// SM 6.6 Bindless PBR Metallic-Roughness Pixel Shader
// GGX specular + directional key light + cool rim/fill light + hemisphere ambient + emissive.

static const float PI = 3.14159265359f;
static const uint INVALID_BINDLESS = 0xffffffffu;

struct PbrRootConstants
{
    row_major float4x4 ViewProj;
    float3 CameraPos;
    uint VertexSrv;
    uint IndexSrv;
    uint MaterialSrv;
    uint InstanceSrv;
    uint SamplerIdx;
    uint FirstIndex;
    uint BaseInstance;
    uint Pad0;
    uint Pad1;
};

ConstantBuffer<PbrRootConstants> gRoot : register(b0);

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
    uint Pad0;
};

struct PsIn
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    nointerpolation uint MaterialIndex : TEXCOORD3;
};

float3 SrgbToLinear(float3 c)
{
    float3 lo = c / 12.92f;
    float3 hi = pow(max((c + 0.055f) / 1.055f, 0.0f), 2.4f);
    return lerp(lo, hi, step(0.04045f, c));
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
    return f0 + (1.0f - f0) * pow(saturate(1.0f - cosTheta), 5.0f);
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

float4 main(PsIn input, bool isFrontFace : SV_IsFrontFace) : SV_Target0
{
    StructuredBuffer<PbrMaterial> materials = ResourceDescriptorHeap[gRoot.MaterialSrv];
    PbrMaterial mat = materials[input.MaterialIndex];
    SamplerState smp = SamplerDescriptorHeap[gRoot.SamplerIdx];

    float4 baseColor = mat.BaseColorFactor;
    if (mat.BaseColorSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> baseTex = ResourceDescriptorHeap[mat.BaseColorSrv];
        float4 sampled = baseTex.Sample(smp, input.Uv);
        baseColor.rgb *= SrgbToLinear(sampled.rgb);
        baseColor.a *= sampled.a;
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
    roughness = clamp(roughness, 0.06f, 1.0f);
    metallic = saturate(metallic);

    float3 n = normalize(input.WorldNormal);
    if (mat.DoubleSided != 0u && !isFrontFace)
    {
        n = -n;
    }
    if (mat.NormalSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> normTex = ResourceDescriptorHeap[mat.NormalSrv];
        float3 normSample = normTex.Sample(smp, input.Uv).xyz;
        n = PerturbNormal(input.WorldPos, n, input.Uv, normSample, mat.NormalScale);
    }

    float3 emissive = mat.EmissiveFactorAndMetallic.rgb;
    if (mat.EmissiveSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> emTex = ResourceDescriptorHeap[mat.EmissiveSrv];
        emissive *= SrgbToLinear(emTex.Sample(smp, input.Uv).rgb);
    }

    float3 v = normalize(gRoot.CameraPos - input.WorldPos);
    float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), baseColor.rgb, metallic);

    // Key light: crisp warm-white orbital sun.
    float3 keyDir = normalize(float3(0.58f, 0.68f, 0.45f));
    float3 keyRadiance = float3(4.2f, 3.85f, 3.4f);

    // Cool rim/fill light for silhouette separation against deep space.
    float3 fillDir = normalize(float3(-0.72f, -0.25f, -0.65f));
    float3 fillRadiance = float3(1.1f, 1.55f, 2.35f);

    // Secondary soft top-right bounce for panel readability.
    float3 backDir = normalize(float3(-0.2f, 0.85f, -0.5f));
    float3 backRadiance = float3(0.55f, 0.65f, 0.85f);

    float3 color = 0.0f;
    color += EvalDirectionalLight(n, v, keyDir, keyRadiance, baseColor.rgb, metallic, roughness, f0);
    color += EvalDirectionalLight(n, v, fillDir, fillRadiance, baseColor.rgb, metallic, roughness, f0);
    color += EvalDirectionalLight(n, v, backDir, backRadiance, baseColor.rgb, metallic, roughness, f0);

    // Hemisphere ambient approximation + grazing Fresnel rim lift.
    float hemi = 0.5f + 0.5f * n.y;
    float3 ambientIrradiance = lerp(float3(0.06f, 0.09f, 0.14f), float3(0.24f, 0.30f, 0.42f), hemi);
    float3 fresnelView = FresnelSchlick(saturate(dot(n, v)), f0);
    color += baseColor.rgb * ambientIrradiance * (1.0f - metallic * 0.65f);
    color += fresnelView * ambientIrradiance * (1.1f - roughness * 0.7f);

    color += emissive * 1.6f;

    return float4(color, 1.0f);
}
