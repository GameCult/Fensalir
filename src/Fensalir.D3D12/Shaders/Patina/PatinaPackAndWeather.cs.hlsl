// SM 6.6 Patina Pack & Live Mesh-Map Weathering kernel.
// Packs evaluated Patina canonical field channels (with folded-constant fallbacks) into:
//   OutputUav0: Albedo (R8G8B8A8_UNorm view of R8G8B8A8_Typeless, manual exact linear_to_srgb)
//   OutputUav1: Normal (R8G8B8A8_UNorm, unit-normalized n * 0.5 + 0.5)
//   OutputUav2: MetallicRoughness (R8G8B8A8_UNorm, R=AO, G=Roughness, B=Metallic, A=1)
//   OutputUav3: Occlusion (R8_UNorm)
//   OutputUav4: Height (R16_UNorm)
// Identity pack when all weathering params <= 0; localized mesh-map weathering when any > 0.

#include "PatinaCommon.hlsl"

static const uint PATINA_INVALID_BINDLESS = 0xffffffffu;

struct PatinaPackParams
{
    uint ConstFlags;          // bit0..5=const(albedo,normal,rough,metal,ao,height), bit6=NormalIsEncoded01
    uint MeshAoSrv;
    uint MeshCurvatureSrv;
    uint MeshObjectNormalSrv;
    uint MeshPositionSrv;
    uint MeshThicknessSrv;
    float Scorch;
    float Rust;
    float Wetness;
    float Snow;
    uint WeatherSeed;
    float ConstRoughness;
    float ConstMetallic;
    float ConstAo;
    float ConstHeight;
    float Pad0;
    float4 ConstAlbedo;
    float4 ConstNormal;
};

float3 PatinaDecodeObjectNormal(float3 raw)
{
    float3 v;
    if (any(raw < -0.001f) || any(raw > 1.001f))
    {
        v = raw;
    }
    else
    {
        float3 unpacked = raw * 2.0f - 1.0f;
        float errDirect = abs(length(raw) - 1.0f);
        float errUnpack = abs(length(unpacked) - 1.0f);
        v = (errUnpack < errDirect) ? unpacked : raw;
    }

    float l2 = dot(v, v);
    if (!(l2 >= 1e-12f))
    {
        return float3(0.0f, 1.0f, 0.0f);
    }
    return v * rsqrt(l2);
}

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaPackParams p = paramsBuf.Load<PatinaPackParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    float2 uv = texel_uv(gid.xy, ctx.Size);

    float3 albedo;
    if ((p.ConstFlags & 1u) != 0u)
    {
        albedo = p.ConstAlbedo.rgb;
    }
    else
    {
        Texture2D<float4> albedoTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        albedo = albedoTex.Load(int3(pos, 0)).rgb;
    }

    float3 nRaw;
    if ((p.ConstFlags & 2u) != 0u)
    {
        nRaw = p.ConstNormal.xyz;
    }
    else
    {
        Texture2D<float4> normTex = ResourceDescriptorHeap[gRoot.InputSrv1];
        nRaw = normTex.Load(int3(pos, 0)).xyz;
        if ((p.ConstFlags & 64u) != 0u)
        {
            nRaw = nRaw * 2.0f - 1.0f;
        }
    }
    float nLenSq = dot(nRaw, nRaw);
    float3 n = (nLenSq >= 1e-12f) ? (nRaw * rsqrt(nLenSq)) : float3(0.0f, 0.0f, 1.0f);

    float roughness;
    if ((p.ConstFlags & 4u) != 0u)
    {
        roughness = p.ConstRoughness;
    }
    else
    {
        Texture2D<float4> roughTex = ResourceDescriptorHeap[gRoot.InputSrv2];
        roughness = roughTex.Load(int3(pos, 0)).r;
    }

    float metallic;
    if ((p.ConstFlags & 8u) != 0u)
    {
        metallic = p.ConstMetallic;
    }
    else
    {
        Texture2D<float4> metalTex = ResourceDescriptorHeap[gRoot.InputSrv3];
        metallic = metalTex.Load(int3(pos, 0)).r;
    }

    float ao;
    if ((p.ConstFlags & 16u) != 0u)
    {
        ao = p.ConstAo;
    }
    else
    {
        Texture2D<float4> aoTex = ResourceDescriptorHeap[gRoot.InputSrv4];
        ao = aoTex.Load(int3(pos, 0)).r;
    }

    float height;
    if ((p.ConstFlags & 32u) != 0u)
    {
        height = p.ConstHeight;
    }
    else
    {
        Texture2D<float4> heightTex = ResourceDescriptorHeap[gRoot.InputSrv5];
        height = heightTex.Load(int3(pos, 0)).r;
    }

    albedo = saturate(albedo);
    roughness = saturate(roughness);
    metallic = saturate(metallic);
    ao = saturate(ao);
    height = saturate(height);

    // Live runtime weathering when any weathering parameter > 0.
    // When all params <= 0, skip this branch completely so identity pack is verbatim.
    if (p.Scorch > 0.0f || p.Rust > 0.0f || p.Wetness > 0.0f || p.Snow > 0.0f)
    {
        float meshAo = ao;
        if (p.MeshAoSrv != PATINA_INVALID_BINDLESS)
        {
            Texture2D<float4> meshAoTex = ResourceDescriptorHeap[p.MeshAoSrv];
            meshAo = saturate(bilinear_clamp(meshAoTex, uv).r);
        }

        float edgeCurv = 0.5f;
        bool hasCurv = (p.MeshCurvatureSrv != PATINA_INVALID_BINDLESS);
        if (hasCurv)
        {
            Texture2D<float4> curvTex = ResourceDescriptorHeap[p.MeshCurvatureSrv];
            edgeCurv = saturate(bilinear_clamp(curvTex, uv).r);
        }

        float3 objN = float3(0.0f, 1.0f, 0.0f);
        bool hasObjN = (p.MeshObjectNormalSrv != PATINA_INVALID_BINDLESS);
        if (hasObjN)
        {
            Texture2D<float4> objNTex = ResourceDescriptorHeap[p.MeshObjectNormalSrv];
            objN = PatinaDecodeObjectNormal(bilinear_clamp(objNTex, uv).xyz);
        }

        float posVar = 0.0f;
        if (p.MeshPositionSrv != PATINA_INVALID_BINDLESS)
        {
            Texture2D<float4> posTex = ResourceDescriptorHeap[p.MeshPositionSrv];
            float3 worldOrObjPos = bilinear_clamp(posTex, uv).xyz;
            if (!any(isnan(worldOrObjPos)) && !any(isinf(worldOrObjPos)))
            {
                posVar = 0.1f * sin(dot(worldOrObjPos, float3(3.1f, 5.7f, 4.3f)));
            }
        }

        float thinEdge = 0.0f;
        if (p.MeshThicknessSrv != PATINA_INVALID_BINDLESS)
        {
            Texture2D<float4> thickTex = ResourceDescriptorHeap[p.MeshThicknessSrv];
            thinEdge = 1.0f - saturate(bilinear_clamp(thickTex, uv).r);
        }

        float W = float(ctx.Size.x);
        float n0 = fr_noise(hash_seed(p.WeatherSeed, 11u), uv, 6, 4, 0.55f, W);
        float n1 = fr_noise(hash_seed(p.WeatherSeed, 23u), uv, 18, 4, 0.60f, W);
        float noise01 = clamp(0.55f + 0.70f * n0 + 0.35f * n1 + posVar, 0.0f, 1.0f);

        if (p.Scorch > 0.0f)
        {
            float curvWeight = hasCurv ? lerp(0.05f, 1.0f, edgeCurv) : 1.0f;
            float aoWeight = (p.MeshAoSrv != PATINA_INVALID_BINDLESS) ? lerp(0.30f, 1.0f, meshAo) : 1.0f;
            float thinBoost = 1.0f + 0.25f * thinEdge;
            float scorchMask = saturate(p.Scorch * curvWeight * aoWeight * thinBoost * lerp(0.65f, 1.15f, noise01));
            albedo = lerp(albedo, float3(0.03f, 0.028f, 0.025f), scorchMask);
            roughness = lerp(roughness, max(roughness, 0.92f), scorchMask);
            metallic = lerp(metallic, 0.0f, scorchMask);
        }

        if (p.Rust > 0.0f)
        {
            float crevice = 1.0f - meshAo;
            float topo = (p.MeshAoSrv != PATINA_INVALID_BINDLESS || hasCurv)
                ? saturate(0.65f * crevice + 0.55f * edgeCurv + 0.30f * (1.0f - height))
                : saturate(0.60f + 0.40f * (1.0f - height));
            float rustMask = saturate(p.Rust * topo * lerp(0.55f, 1.25f, noise01));
            albedo = lerp(albedo, float3(0.28f, 0.09f, 0.03f), rustMask);
            roughness = lerp(roughness, 0.85f, rustMask);
            metallic = lerp(metallic, 0.05f, rustMask);
        }

        if (p.Wetness > 0.0f)
        {
            float upMask = hasObjN ? PatinaSmooth(0.0f, 0.60f, objN.y) : 1.0f;
            float poolMask = saturate(1.15f - height * 0.70f);
            float wetMask = saturate(p.Wetness * upMask * poolMask * lerp(0.75f, 1.15f, noise01));
            albedo = lerp(albedo, albedo * albedo * 0.55f, wetMask * (1.0f - metallic));
            roughness = lerp(roughness, lerp(0.20f, 0.08f, wetMask), wetMask);
        }

        if (p.Snow > 0.0f)
        {
            float snowSlope = PatinaSmooth(0.20f, 0.65f, objN.y);
            float snowOcc = (p.MeshAoSrv != PATINA_INVALID_BINDLESS) ? lerp(0.45f, 1.0f, meshAo) : 1.0f;
            float snowMask = saturate(p.Snow * snowSlope * snowOcc * lerp(0.70f, 1.15f, saturate(noise01 + 0.15f * height)));
            albedo = lerp(albedo, float3(0.86f, 0.90f, 0.95f), snowMask);
            roughness = lerp(roughness, 0.55f, snowMask);
            metallic = lerp(metallic, 0.0f, snowMask);
        }
    }

    RWTexture2D<float4> outAlbedo = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outNormal = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outMr = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float> outOcclusion = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float> outHeight = ResourceDescriptorHeap[gRoot.OutputUav4];

    outAlbedo[pos] = float4(linear_to_srgb(saturate(albedo)), 1.0f);
    outNormal[pos] = float4(saturate(n * 0.5f + 0.5f), 1.0f);
    outMr[pos] = float4(ao, saturate(roughness), saturate(metallic), 1.0f);
    outOcclusion[pos] = ao;
    outHeight[pos] = height;
}
