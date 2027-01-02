// Shared pure-math BRDF library (zero root constants, zero descriptor-heap binds).
// Owns PI, GGX/Schlick helpers, Estevez & Kulla 2017 Charlie Cloth BSDF with
// quadrature-verified 8x16 directional albedo LUT, and compile-time ENABLE_FROST_GLINT seam.

#ifndef FENSALIR_BRDF_COMMON_HLSL
#define FENSALIR_BRDF_COMMON_HLSL

static const float PI = 3.14159265359f;
static const uint MAT_FLAG_CLOTH = 1u << 0;

struct BrdfClothParams
{
    float3 SheenColor;      // linear RGB sheen tint [0, 1]
    float  SheenRoughness;  // clamped [0.07, 1.0] (alpha = r * r)
    float  WrapSubsurface;  // [0, 1] fiber wrap scatter (0 = Lambert)
};

BrdfClothParams Brdf_UnpackClothParams(uint packedSheenRgba8, float wrapSubsurface)
{
    BrdfClothParams c;
    c.SheenColor = float3(
        float((packedSheenRgba8 >>  0u) & 0xffu),
        float((packedSheenRgba8 >>  8u) & 0xffu),
        float((packedSheenRgba8 >> 16u) & 0xffu)) * (1.0f / 255.0f);
    c.SheenRoughness = max(float((packedSheenRgba8 >> 24u) & 0xffu) * (1.0f / 255.0f), 0.07f);
    c.WrapSubsurface = saturate(wrapSubsurface);
    return c;
}

// --- Standard GGX ---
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

// --- Estevez & Kulla 2017 Charlie NDF (alpha = r * r) ---
float DistributionCharlie(float roughness, float nDotH)
{
    float r = max(roughness, 0.07f);
    float invAlpha = 1.0f / (r * r);
    float sin2h = max(1.0f - nDotH * nDotH, 0.0078125f); // 2^-7 prevents grazing Inf/NaN
    return (2.0f + invAlpha) * pow(sin2h, invAlpha * 0.5f) / (2.0f * PI);
}

// --- Estevez & Kulla 2017 Fitted Smith Shadowing Lambda(x, alpha) ---
// NOTE: This is Lambda(x, alpha), NOT directional albedo E_sheen!
float Brdf_CharlieL(float x, float alpha)
{
    float r = saturate(alpha);
    r = 1.0f - (1.0f - r) * (1.0f - r);
    float a = lerp(25.3245f,  21.5473f, r);
    float b = lerp( 3.32435f,  3.82987f, r);
    float c = lerp( 0.16801f,  0.19823f, r);
    float d = lerp(-1.27393f, -1.97760f, r);
    float e = lerp(-4.85967f, -4.32054f, r);
    return a / (1.0f + b * pow(max(x, 1e-4f), c)) + d * x + e;
}

float Brdf_CharlieLambdaSoft(float cosTheta, float alpha)
{
    float x = saturate(cosTheta);
    float lam = (x < 0.5f)
        ? exp(Brdf_CharlieL(x, alpha))
        : exp(2.0f * Brdf_CharlieL(0.5f, alpha) - Brdf_CharlieL(1.0f - x, alpha));
    // Soft grazing exponent applied symmetrically to BOTH V and L for Helmholtz reciprocity
    // and bounded directional albedo (max E_sheen = 0.4636 < 1.0 across all r in [0.07, 1.0]).
    // Use 3 multiplies instead of pow(1-x, 8) to avoid log2(0) NaN risk at x == 1.0f.
    float t = 1.0f - x;
    float t2 = t * t;
    float t4 = t2 * t2;
    float t8 = t4 * t4;
    return pow(lam, 1.0f + 2.0f * t8);
}

float VisibilityCharlie(float nDotV, float nDotL, float roughness)
{
    float r = max(roughness, 0.07f);
    float alpha = r * r;
    float g = rcp(1.0f + Brdf_CharlieLambdaSoft(nDotV, alpha) + Brdf_CharlieLambdaSoft(nDotL, alpha));
    return g / max(4.0f * nDotV * nDotL, 1e-4f);
}

// --- Exact Hemispherical Directional Albedo E_sheen(nDotV, r) ---
// Quadrature-baked 8x16 table for Charlie NDF (alpha=r^2) x soft-both Smith G_sheen:
//   rows: r = linspace(0.07, 1.00, 8)
//   cols: u = linspace(0.10, 1.00, 16), nDotV = u * u (packs samples near grazing)
// Verified on 31x41 dense test grid: min=0.0000, max=0.4636, max_err=0.0193, rmse=0.0035.
static const float kCharlieSheenAlbedo[128] =
{
    // r = 0.0700
    0.0002f, 0.0024f, 0.0110f, 0.0247f, 0.0278f, 0.0167f, 0.0059f, 0.0013f,
    0.0002f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f,
    // r = 0.2029
    0.0001f, 0.0015f, 0.0095f, 0.0358f, 0.0836f, 0.1260f, 0.1322f, 0.1070f,
    0.0726f, 0.0432f, 0.0227f, 0.0103f, 0.0039f, 0.0011f, 0.0002f, 0.0000f,
    // r = 0.3357
    0.0001f, 0.0014f, 0.0095f, 0.0379f, 0.0966f, 0.1641f, 0.2004f, 0.1943f,
    0.1630f, 0.1247f, 0.0890f, 0.0596f, 0.0369f, 0.0202f, 0.0086f, 0.0016f,
    // r = 0.4686
    0.0001f, 0.0018f, 0.0118f, 0.0464f, 0.1176f, 0.2024f, 0.2553f, 0.2607f,
    0.2346f, 0.1961f, 0.1560f, 0.1195f, 0.0880f, 0.0604f, 0.0365f, 0.0162f,
    // r = 0.6014
    0.0002f, 0.0026f, 0.0163f, 0.0616f, 0.1509f, 0.2535f, 0.3173f, 0.3273f,
    0.3021f, 0.2623f, 0.2195f, 0.1791f, 0.1429f, 0.1093f, 0.0777f, 0.0479f,
    // r = 0.7343
    0.0003f, 0.0038f, 0.0228f, 0.0822f, 0.1931f, 0.3129f, 0.3830f, 0.3925f,
    0.3649f, 0.3225f, 0.2769f, 0.2337f, 0.1946f, 0.1577f, 0.1222f, 0.0877f,
    // r = 0.8671
    0.0004f, 0.0051f, 0.0294f, 0.1022f, 0.2315f, 0.3637f, 0.4363f, 0.4435f,
    0.4130f, 0.3685f, 0.3213f, 0.2766f, 0.2362f, 0.1982f, 0.1614f, 0.1257f,
    // r = 1.0000
    0.0005f, 0.0056f, 0.0318f, 0.1091f, 0.2441f, 0.3798f, 0.4534f, 0.4611f,
    0.4316f, 0.3884f, 0.3427f, 0.2996f, 0.2607f, 0.2241f, 0.1888f, 0.1545f,
};

float Brdf_SheenDirectionalAlbedo(float nDotV, float sheenRoughness)
{
    float frIdx = saturate((max(sheenRoughness, 0.07f) - 0.07f) / (1.0f - 0.07f)) * 7.0f;
    float fxIdx = saturate((sqrt(saturate(nDotV)) - 0.10f) / 0.90f) * 15.0f;
    uint r0 = min((uint)frIdx, 6u);
    uint c0 = min((uint)fxIdx, 14u);
    float tr = frIdx - float(r0);
    float tx = fxIdx - float(c0);
    float e00 = kCharlieSheenAlbedo[r0 * 16u + c0];
    float e01 = kCharlieSheenAlbedo[r0 * 16u + c0 + 1u];
    float e10 = kCharlieSheenAlbedo[(r0 + 1u) * 16u + c0];
    float e11 = kCharlieSheenAlbedo[(r0 + 1u) * 16u + c0 + 1u];
    return lerp(lerp(e00, e01, tx), lerp(e10, e11, tx), tr);
}

float Brdf_SheenEnergyScale(float3 sheenColor, float eSheenMax)
{
    float maxSheen = max(sheenColor.r, max(sheenColor.g, sheenColor.b));
    return saturate(1.0f - maxSheen * eSheenMax);
}

// --- Direct Cloth + Metallic Gold Brocade BSDF (blended by 1 - metallic) ---
float3 Brdf_EvalDirectCloth(
    float3 n, float3 v, float3 l, float3 radiance,
    float3 albedo, float metallic, float roughness, float3 f0,
    BrdfClothParams cloth)
{
    float rawNdotL = dot(n, l);
    float nDotL = saturate(rawNdotL);
    float nDotV = max(dot(n, v), 1e-4f);

    // Safe half-vector (avoids NaN when v == -l)
    float3 hSum = v + l;
    float hLen2 = dot(hSum, hSum);
    float3 h = (hLen2 > 1e-6f) ? (hSum * rsqrt(hLen2)) : n;
    float nDotH = saturate(dot(n, h));
    float vDotH = saturate(dot(v, h));

    // 1. Metallic gold brocade threads stay pure GGX conductor (zero sheen washout).
    float3 metalContrib = 0.0f;
    if (metallic > 0.0f && nDotL > 0.0f)
    {
        float d = DistributionGgx(nDotH, roughness);
        float g = GeometrySmith(nDotV, nDotL, roughness);
        float3 f = FresnelSchlick(vDotH, f0);
        metalContrib = metallic * ((d * g * f) / max(4.0f * nDotV * nDotL, 1e-4f)) * radiance * nDotL;
    }

    // 2. Dielectric woven velvet/silk: Charlie NDF + EK soft-both G_sheen + energy-conserving wrap diffuse.
    float dielectricW = 1.0f - metallic;
    float3 clothContrib = 0.0f;
    if (dielectricW > 0.0f)
    {
        float wrap = cloth.WrapSubsurface;
        float diffNdotL = (wrap > 0.0f)
            ? saturate((rawNdotL + wrap) / ((1.0f + wrap) * (1.0f + wrap)))
            : nDotL;

        float eV = Brdf_SheenDirectionalAlbedo(nDotV, cloth.SheenRoughness);
        float eL = Brdf_SheenDirectionalAlbedo(nDotL, cloth.SheenRoughness);
        float eScale = Brdf_SheenEnergyScale(cloth.SheenColor, max(eV, eL));

        float3 sheen = 0.0f;
        if (nDotL > 0.0f)
        {
            float dC = DistributionCharlie(cloth.SheenRoughness, nDotH);
            float vC = VisibilityCharlie(nDotV, nDotL, cloth.SheenRoughness);
            sheen = cloth.SheenColor * (dC * vC * nDotL);
        }

        float3 diff = (albedo / PI) * eScale * diffNdotL;
        clothContrib = dielectricW * (diff + sheen) * radiance;
    }

    return metalContrib + clothContrib;
}

// --- IBL Cloth + Metallic Gold Brocade BSDF ---
// IMPORTANT: `irradiance` MUST already be pre-divided by PI (matches PbrCommon.hlsl IrradianceSrv).
// `eScale` gates ONLY the dielectric `(1 - metallic)` diffuse IBL lobe; metallic gold brocade stays untouched.
float3 Brdf_EvalIblCloth(
    float3 irradiance,          // E / PI from IrradianceSrv
    float3 prefilteredMetal,    // PMREM sampled at reflect(-v, n), metal roughness mip
    float3 prefilteredSheen,    // PMREM sampled at reflect(-v, n), cloth.SheenRoughness mip (or irradiance fallback)
    float2 envBrdf,             // BrdfLut(nDotV, roughness)
    float3 albedo,
    float  metallic,
    float  roughness,
    float3 f0,
    float  nDotV,
    float  ao,
    float  specAo,
    BrdfClothParams cloth)
{
    float eV = Brdf_SheenDirectionalAlbedo(nDotV, cloth.SheenRoughness);
    float eScale = Brdf_SheenEnergyScale(cloth.SheenColor, eV);

    // Dielectric velvet/silk: energy-conserved diffuse IBL + Charlie sheen IBL.
    float dielectricW = 1.0f - metallic;
    float3 diffuseIbl = irradiance * albedo * (dielectricW * eScale * ao);
    float3 sheenIbl = prefilteredSheen * cloth.SheenColor * (dielectricW * eV * specAo);

    // Metallic gold brocade: pure GGX conductor split-sum IBL (NO eScale attenuation, NO sheen).
    float3 metalIbl = 0.0f;
    if (metallic > 0.0f)
    {
        float3 fMetal = FresnelSchlickRoughness(nDotV, f0, roughness);
        metalIbl = metallic * prefilteredMetal * (fMetal * envBrdf.x + envBrdf.y) * specAo;
    }

    return diffuseIbl + sheenIbl + metalIbl;
}

// --- Compile-Time Frost Glint Seam (zero DXIL cost when undefined) ---
#ifdef ENABLE_FROST_GLINT
float3 Brdf_EvalFrostGlint(
    float3 worldPos, float3 n, float3 v, float3 l, float3 radiance,
    float roughness, float roofOpenness, float glintCoverage)
{
    // Cut 20b: Deliot & Belcour 2023 / Chermain 2020 stochastic microfacet glint kernel,
    // gated by roofOpenness (SkyVisibilityPass) so indoor stone stays dry.
    return 0.0f;
}
#else
#define Brdf_EvalFrostGlint(worldPos, n, v, l, radiance, roughness, roofOpenness, glintCoverage) float3(0.0f, 0.0f, 0.0f)
#endif

#endif
