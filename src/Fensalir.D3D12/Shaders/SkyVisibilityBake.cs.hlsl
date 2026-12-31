// SM 6.6 Bindless Verbatim port of Rust to Dust sky_visibility_bake.glsl
// Stage 0: ScatterTile      (unpackHalf2x16 patch -> H_occ mip 0)
// Stage 1: MaxMipDownsample (2x2 max-pool mip m-1 -> mip m)
// Stage 2: HorizonBake      (4-quadrant 8-ray horizon-angle cone march -> RGBA8 SkyVisTex)

static const uint INVALID_BINDLESS = 0xffffffffu;

struct SkyVisRootConstants
{
    uint DstHOccUav;         // 0
    uint SrcHOccUav;         // 1
    uint DstSkyVisUav;       // 2
    uint HOccSrv;            // 3
    uint BaseDemSrv;         // 4
    uint TilePatchSrv;       // 5
    uint LinearClampSampler; // 6
    float MapOriginX;        // 7
    float MapOriginZ;        // 8
    float InvMapSize;        // 9
    float TexelSizeM;        // 10
    int RectMinX;            // 11
    int RectMinZ;            // 12
    int RectW;               // 13
    int RectH;               // 14
    uint Stage;              // 15 (0=ScatterTile, 1=MaxMipDownsample, 2=HorizonBake)
    uint FullW;              // 16
    uint SrcW;               // 17
    uint SrcH;               // 18
};

ConstantBuffer<SkyVisRootConstants> gRoot : register(b0);

float MarchRay(float2 wpXz, float hRef, float2 dir)
{
    static const float RADII[7] = { 3.0f, 6.0f, 12.0f, 22.0f, 36.0f, 56.0f, 80.0f };
    static const float MIPS[7]  = { 0.0f, 0.5f,  1.5f,  2.5f,  3.0f,  3.5f,  4.0f };

    Texture2D<float> hOccTex = ResourceDescriptorHeap[gRoot.HOccSrv];
    SamplerState clampSmp = SamplerDescriptorHeap[gRoot.LinearClampSampler];

    float maxSin = 0.0f;
    [unroll]
    for (int i = 0; i < 7; i++)
    {
        float r = RADII[i];
        float2 uv = (wpXz + dir * r - float2(gRoot.MapOriginX, gRoot.MapOriginZ)) * gRoot.InvMapSize;
        float hS = hOccTex.SampleLevel(clampSmp, saturate(uv), MIPS[i]);
        float dh = max(0.0f, hS - hRef);
        maxSin = max(maxSin, dh * rsqrt(dh * dh + r * r));
    }
    return maxSin;
}

[numthreads(8, 8, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    int2 local = int2(dispatchThreadId.xy);
    if (local.x >= gRoot.RectW || local.y >= gRoot.RectH)
    {
        return;
    }

    int2 gid = int2(gRoot.RectMinX, gRoot.RectMinZ) + local;

    if (gRoot.Stage == 0u)
    {
        // Stage 0: Scatter half2x16 tile patch from StructuredBuffer<uint> into H_occ mip 0.
        StructuredBuffer<uint> patchBuf = ResourceDescriptorHeap[gRoot.TilePatchSrv];
        RWTexture2D<float> dstHOcc = ResourceDescriptorHeap[gRoot.DstHOccUav];

        uint idx = uint(local.y * gRoot.RectW + local.x);
        uint packed = patchBuf[idx >> 1u];
        uint halfBits = ((idx & 1u) == 0u) ? (packed & 0xffffu) : (packed >> 16u);
        dstHOcc[gid] = f16tof32(halfBits);
        return;
    }

    if (gRoot.Stage == 1u)
    {
        // Stage 1: 2x2 max-pooled mip downsample (mip m-1 -> mip m).
        RWTexture2D<float> srcHOcc = ResourceDescriptorHeap[gRoot.SrcHOccUav];
        RWTexture2D<float> dstHOcc = ResourceDescriptorHeap[gRoot.DstHOccUav];

        int2 srcMax = int2(int(gRoot.SrcW) - 1, int(gRoot.SrcH) - 1);
        int2 b = gid * 2;
        float h00 = srcHOcc[clamp(b, int2(0, 0), srcMax)];
        float h10 = srcHOcc[clamp(b + int2(1, 0), int2(0, 0), srcMax)];
        float h01 = srcHOcc[clamp(b + int2(0, 1), int2(0, 0), srcMax)];
        float h11 = srcHOcc[clamp(b + int2(1, 1), int2(0, 0), srcMax)];
        dstHOcc[gid] = max(max(h00, h10), max(h01, h11));
        return;
    }

    // Stage 2: 4-quadrant 8-ray horizon-angle cone marching over H_occ mip pyramid.
    float2 wpXz = float2(gRoot.MapOriginX, gRoot.MapOriginZ) + (float2(gid) + 0.5f) * gRoot.TexelSizeM;
    float hRef = 1.5f;
    if (gRoot.BaseDemSrv != INVALID_BINDLESS)
    {
        Texture2D<float> baseDem = ResourceDescriptorHeap[gRoot.BaseDemSrv];
        SamplerState clampSmp = SamplerDescriptorHeap[gRoot.LinearClampSampler];
        float2 selfUv = (float2(gid) + 0.5f) / float(gRoot.FullW);
        hRef = baseDem.SampleLevel(clampSmp, selfUv, 0.0f) + 1.5f;
    }

    static const float C225 = 0.92387953f; // cos(22.5 deg)
    static const float S225 = 0.38268343f; // sin(22.5 deg)

    float e0 = MarchRay(wpXz, hRef, float2( C225, -S225));
    float e1 = MarchRay(wpXz, hRef, float2( C225,  S225));
    float w0 = MarchRay(wpXz, hRef, float2(-C225, -S225));
    float w1 = MarchRay(wpXz, hRef, float2(-C225,  S225));
    float s0 = MarchRay(wpXz, hRef, float2(-S225,  C225));
    float s1 = MarchRay(wpXz, hRef, float2( S225,  C225));
    float n0 = MarchRay(wpXz, hRef, float2(-S225, -C225));
    float n1 = MarchRay(wpXz, hRef, float2( S225, -C225));

    float sinE = sqrt(0.5f * (e0 * e0 + e1 * e1));
    float sinW = sqrt(0.5f * (w0 * w0 + w1 * w1));
    float sinS = sqrt(0.5f * (s0 * s0 + s1 * s1));
    float sinN = sqrt(0.5f * (n0 * n0 + n1 * n1));

    RWTexture2D<float4> dstSkyVis = ResourceDescriptorHeap[gRoot.DstSkyVisUav];
    dstSkyVis[gid] = float4(sinE, sinW, sinS, sinN);
}
