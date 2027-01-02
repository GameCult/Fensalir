// SM 6.6 Split-Sum GGX BRDF Integration LUT Compute Shader
// Writes (scale, bias) into a 256x256 R16G16_Float UAV indexed by (NdotV, roughness).
// Uses root constants ONLY (zero descriptor tables).

static const float PI = 3.14159265359f;
static const uint SAMPLE_COUNT = 256u;

struct BrdfLutRootConstants
{
    uint OutputUav;
    uint Width;
    uint Height;
    uint Pad0;
};

ConstantBuffer<BrdfLutRootConstants> gRoot : register(b0);

float RadicalInverseVdC(uint bits)
{
    bits = (bits << 16u) | (bits >> 16u);
    bits = ((bits & 0x55555555u) << 1u) | ((bits & 0xAAAAAAAAu) >> 1u);
    bits = ((bits & 0x33333333u) << 2u) | ((bits & 0xCCCCCCCCu) >> 2u);
    bits = ((bits & 0x0F0F0F0Fu) << 4u) | ((bits & 0xF0F0F0F0u) >> 4u);
    bits = ((bits & 0x00FF00FFu) << 8u) | ((bits & 0xFF00FF00u) >> 8u);
    return float(bits) * 2.3283064365386963e-10f;
}

float2 Hammersley(uint i, uint n)
{
    return float2(float(i) / float(n), RadicalInverseVdC(i));
}

float3 ImportanceSampleGgx(float2 xi, float3 n, float roughness)
{
    float a = roughness * roughness;
    float phi = 2.0f * PI * xi.x;
    float cosTheta = sqrt((1.0f - xi.y) / max(1.0f + (a * a - 1.0f) * xi.y, 1e-6f));
    float sinTheta = sqrt(max(1.0f - cosTheta * cosTheta, 0.0f));

    float3 h;
    h.x = cos(phi) * sinTheta;
    h.y = sin(phi) * sinTheta;
    h.z = cosTheta;

    float3 up = abs(n.z) < 0.999f ? float3(0.0f, 0.0f, 1.0f) : float3(1.0f, 0.0f, 0.0f);
    float3 tRaw = cross(up, n);
    float tLen2 = dot(tRaw, tRaw);
    float3 tangent = (tLen2 > 1e-12f && isfinite(tLen2)) ? (tRaw * rsqrt(tLen2)) : float3(1.0f, 0.0f, 0.0f);
    float3 bitangent = cross(n, tangent);

    float3 hRaw = tangent * h.x + bitangent * h.y + n * h.z;
    float hLen2 = dot(hRaw, hRaw);
    return (hLen2 > 1e-12f && isfinite(hLen2)) ? (hRaw * rsqrt(hLen2)) : n;
}

float GeometrySchlickGgxIbl(float nDotV, float roughness)
{
    float a = roughness;
    float k = (a * a) * 0.5f;
    return nDotV / max(nDotV * (1.0f - k) + k, 1e-6f);
}

float GeometrySmithIbl(float nDotV, float nDotL, float roughness)
{
    return GeometrySchlickGgxIbl(nDotV, roughness) * GeometrySchlickGgxIbl(nDotL, roughness);
}

float2 IntegrateBrdf(float nDotV, float roughness)
{
    float3 v;
    v.x = sqrt(max(1.0f - nDotV * nDotV, 0.0f));
    v.y = 0.0f;
    v.z = nDotV;

    float a = 0.0f;
    float b = 0.0f;
    float3 n = float3(0.0f, 0.0f, 1.0f);

    for (uint i = 0u; i < SAMPLE_COUNT; i++)
    {
        float2 xi = Hammersley(i, SAMPLE_COUNT);
        float3 h = ImportanceSampleGgx(xi, n, roughness);
        float3 lRaw = 2.0f * dot(v, h) * h - v;
        float lLen2 = dot(lRaw, lRaw);
        float3 l = (lLen2 > 1e-12f && isfinite(lLen2)) ? (lRaw * rsqrt(lLen2)) : n;

        float nDotL = saturate(l.z);
        float nDotH = saturate(h.z);
        float vDotH = saturate(dot(v, h));

        if (nDotL > 0.0f)
        {
            float g = GeometrySmithIbl(nDotV, nDotL, roughness);
            float gVis = (g * vDotH) / max(nDotH * nDotV, 1e-6f);
            float fc = pow(max(1e-6f, 1.0f - vDotH), 5.0f);

            a += (1.0f - fc) * gVis;
            b += fc * gVis;
        }
    }

    return float2(a, b) / float(SAMPLE_COUNT);
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= gRoot.Width || dtid.y >= gRoot.Height)
    {
        return;
    }

    RWTexture2D<float2> output = ResourceDescriptorHeap[gRoot.OutputUav];
    float nDotV = max((float(dtid.x) + 0.5f) / float(gRoot.Width), 0.001f);
    float roughness = clamp((float(dtid.y) + 0.5f) / float(gRoot.Height), 0.02f, 1.0f);

    output[dtid.xy] = IntegrateBrdf(nDotV, roughness);
}
