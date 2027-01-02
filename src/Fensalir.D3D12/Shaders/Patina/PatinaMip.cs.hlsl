// SM 6.6 Patina Mip Generator compute shaders.
// Supports LinearRgba, SrgbRgba (R8G8B8A8_UNorm_SRgb SRV -> linear 2x2 box -> manual linear_to_srgb -> R8G8B8A8_UNorm UAV),
// NormalRgba (unpack [0,1]->[-1,1], 2x2 average, unit renormalize with (0,0,1) fallback, repack [0,1]),
// and LinearR (R8_UNorm / R16_UNorm / R32_Float scalar 2x2 box).

#define PATINA_CUSTOM_ROOT_CONSTANTS
#include "PatinaCommon.hlsl"

struct PatinaMipRootConstants
{
    uint SrcSrv;
    uint DstUav;
    uint SrcWidth;
    uint SrcHeight;
    uint DstWidth;
    uint DstHeight;
};

ConstantBuffer<PatinaMipRootConstants> gMipRoot : register(b0);

float3 PatinaUnitNormal(float3 v)
{
    float lenSq = dot(v, v);
    if (!isfinite(lenSq) || !(lenSq >= 1e-24f))
    {
        return float3(0.0f, 0.0f, 1.0f);
    }
    return v * rsqrt(lenSq);
}

[numthreads(8, 8, 1)]
void DownsampleLinearRgba(uint3 gid : SV_DispatchThreadID)
{
    if (gid.x >= gMipRoot.DstWidth || gid.y >= gMipRoot.DstHeight)
    {
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gMipRoot.SrcSrv];
    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gMipRoot.DstUav];

    uint maxX = gMipRoot.SrcWidth - 1u;
    uint maxY = gMipRoot.SrcHeight - 1u;
    uint x0 = min(gid.x * 2u, maxX);
    uint y0 = min(gid.y * 2u, maxY);
    uint x1 = min(x0 + 1u, maxX);
    uint y1 = min(y0 + 1u, maxY);

    float4 a = srcTex.Load(int3(int(x0), int(y0), 0));
    float4 b = srcTex.Load(int3(int(x1), int(y0), 0));
    float4 c = srcTex.Load(int3(int(x0), int(y1), 0));
    float4 d = srcTex.Load(int3(int(x1), int(y1), 0));

    dstTex[gid.xy] = (a + b + c + d) * 0.25f;
}

// Contract: SrcSrv is R8G8B8A8_UNorm_SRgb (hardware EOTF on Load -> linear RGB, linear A);
// DstUav is R8G8B8A8_UNorm (manual exact linear_to_srgb encode before UAV store).
[numthreads(8, 8, 1)]
void DownsampleSrgbRgba(uint3 gid : SV_DispatchThreadID)
{
    if (gid.x >= gMipRoot.DstWidth || gid.y >= gMipRoot.DstHeight)
    {
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gMipRoot.SrcSrv];
    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gMipRoot.DstUav];

    uint maxX = gMipRoot.SrcWidth - 1u;
    uint maxY = gMipRoot.SrcHeight - 1u;
    uint x0 = min(gid.x * 2u, maxX);
    uint y0 = min(gid.y * 2u, maxY);
    uint x1 = min(x0 + 1u, maxX);
    uint y1 = min(y0 + 1u, maxY);

    float4 a = srcTex.Load(int3(int(x0), int(y0), 0));
    float4 b = srcTex.Load(int3(int(x1), int(y0), 0));
    float4 c = srcTex.Load(int3(int(x0), int(y1), 0));
    float4 d = srcTex.Load(int3(int(x1), int(y1), 0));

    float4 avg = (a + b + c + d) * 0.25f;
    float3 srgb = linear_to_srgb(clamp(avg.rgb, 0.0f, 1.0f));
    dstTex[gid.xy] = float4(saturate(srgb), saturate(avg.a));
}

[numthreads(8, 8, 1)]
void DownsampleNormalRgba(uint3 gid : SV_DispatchThreadID)
{
    if (gid.x >= gMipRoot.DstWidth || gid.y >= gMipRoot.DstHeight)
    {
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gMipRoot.SrcSrv];
    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gMipRoot.DstUav];

    uint maxX = gMipRoot.SrcWidth - 1u;
    uint maxY = gMipRoot.SrcHeight - 1u;
    uint x0 = min(gid.x * 2u, maxX);
    uint y0 = min(gid.y * 2u, maxY);
    uint x1 = min(x0 + 1u, maxX);
    uint y1 = min(y0 + 1u, maxY);

    float3 a = srcTex.Load(int3(int(x0), int(y0), 0)).xyz * 2.0f - 1.0f;
    float3 b = srcTex.Load(int3(int(x1), int(y0), 0)).xyz * 2.0f - 1.0f;
    float3 c = srcTex.Load(int3(int(x0), int(y1), 0)).xyz * 2.0f - 1.0f;
    float3 d = srcTex.Load(int3(int(x1), int(y1), 0)).xyz * 2.0f - 1.0f;

    float3 avg = (a + b + c + d) * 0.25f;
    float3 n = PatinaUnitNormal(avg);
    dstTex[gid.xy] = float4(n * 0.5f + 0.5f, 1.0f);
}

[numthreads(8, 8, 1)]
void DownsampleLinearR(uint3 gid : SV_DispatchThreadID)
{
    if (gid.x >= gMipRoot.DstWidth || gid.y >= gMipRoot.DstHeight)
    {
        return;
    }

    Texture2D<float> srcTex = ResourceDescriptorHeap[gMipRoot.SrcSrv];
    RWTexture2D<float> dstTex = ResourceDescriptorHeap[gMipRoot.DstUav];

    uint maxX = gMipRoot.SrcWidth - 1u;
    uint maxY = gMipRoot.SrcHeight - 1u;
    uint x0 = min(gid.x * 2u, maxX);
    uint y0 = min(gid.y * 2u, maxY);
    uint x1 = min(x0 + 1u, maxX);
    uint y1 = min(y0 + 1u, maxY);

    float a = srcTex.Load(int3(int(x0), int(y0), 0));
    float b = srcTex.Load(int3(int(x1), int(y0), 0));
    float c = srcTex.Load(int3(int(x0), int(y1), 0));
    float d = srcTex.Load(int3(int(x1), int(y1), 0));

    dstTex[gid.xy] = (a + b + c + d) * 0.25f;
}
