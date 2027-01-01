// Full-res volumetric composite pass writing PbrMeshPass.HdrColor in-place (Cut 6c).
// Full mode (MarchScale == 1): exact 1-tap load from MarchResultTex.
// Half mode (MarchScale == 2): 3x3 depth-aware bilateral upsample using MarchDepthTex
// so thin geometry edges (e.g. Sponza columns) and sky silhouettes never bleed or halo.

#include "VolumetricCommon.hlsl"

struct ResolveRootConstants
{
    uint ParamsSrv;
    uint FrameCameraSrv;
    uint HdrUav;
    uint DepthSrv;
    uint VerseIdSrv;
    uint VerseEnvSrv;
};

ConstantBuffer<ResolveRootConstants> gRoot : register(b0);

struct VerseEnvironmentGpu
{
    float3 SkyTint;
    float SunIntensityScale;
    float3 SkyOverrideColor;
    float SkyOverrideBlend;
    float3 SkyZenithColor;
    float SkyExposureScale;
    float3 FogTint;
    float FogDensityScale;
    float3 FogEmissionColor;
    float FogEmissionBoost;
    uint SkyViewSrv;
    uint TransmittanceSrv;
    uint Pad0;
    uint Pad1;
    float3 IblTint;
    float Pad2;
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

float ReconstructViewZ(float2 ndc, float rawDepth, PbrFrameCameraGpu cam, float3 camFwd)
{
    float4 worldH = mul(float4(ndc, rawDepth, 1.0f), cam.InvViewProjUnjittered);
    float3 worldPos = worldH.xyz / max(worldH.w, 1e-6f);
    return dot(worldPos - cam.CameraPos, camFwd);
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    StructuredBuffer<VolumetricFrameParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    VolumetricFrameParams params = paramsBuf[0];

    if (dtid.x >= params.ViewportWidth || dtid.y >= params.ViewportHeight)
    {
        return;
    }

    Texture2D<float4> marchTex = ResourceDescriptorHeap[params.MarchResultSrv];
    RWTexture2D<float4> hdrTex = ResourceDescriptorHeap[gRoot.HdrUav];

    bool hasVerse = (gRoot.VerseIdSrv != INVALID_VOL_SRV);
    bool hasVerseEnv = (hasVerse && gRoot.VerseEnvSrv != INVALID_VOL_SRV);
    uint vid = 0u;
    if (hasVerse)
    {
        Texture2D<uint2> verseTex = ResourceDescriptorHeap[gRoot.VerseIdSrv];
        vid = verseTex.Load(int3(dtid.xy, 0)).x;
    }

    bool isSky = false;
    float viewZ = 50000.0f;
    if (params.MarchScale > 1u || hasVerseEnv)
    {
        StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
        PbrFrameCameraGpu cam = camBuf[0];
        Texture2D<float> depthTex = ResourceDescriptorHeap[gRoot.DepthSrv];

        float rawDepth = depthTex.Load(int3(dtid.xy, 0));
        float2 uv = (float2(dtid.xy) + 0.5f) / float2(max(params.ViewportWidth, 1u), max(params.ViewportHeight, 1u));
        float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);

        float4 cNearH = mul(float4(0.0f, 0.0f, 1.0f, 1.0f), cam.InvViewProjUnjittered);
        float4 cFarH = mul(float4(0.0f, 0.0f, 0.0f, 1.0f), cam.InvViewProjUnjittered);
        float3 camFwd = normalize((cFarH.xyz / max(cFarH.w, 1e-6f)) - (cNearH.xyz / max(cNearH.w, 1e-6f)));

        isSky = rawDepth <= 0.0f;
        viewZ = isSky ? 50000.0f : max(ReconstructViewZ(ndc, rawDepth, cam, camFwd), params.ZNear);
    }

    float4 m;
    if (params.MarchScale <= 1u)
    {
        m = marchTex.Load(int3(dtid.xy, 0));
    }
    else
    {
        Texture2D<float> depthTex = ResourceDescriptorHeap[gRoot.DepthSrv];
        Texture2D<float> marchDepthTex = ResourceDescriptorHeap[params.MarchDepthSrv];

        float2 halfCoord = (float2(dtid.xy) + 0.5f) / float(params.MarchScale) - 0.5f;
        int2 baseCoord = int2(round(halfCoord));
        int2 maxHalf = int2(max(params.MarchWidth, 1u) - 1u, max(params.MarchHeight, 1u) - 1u);
        uint2 maxFullPx = uint2(max(params.ViewportWidth, 1u) - 1u, max(params.ViewportHeight, 1u) - 1u);

        float4 accum = 0.0f;
        float totalW = 0.0f;
        float matchedVerseW = 0.0f;
        float depthSigma = max(viewZ * 0.04f, 0.35f);

        [unroll]
        for (int dy = -1; dy <= 1; dy++)
        {
            [unroll]
            for (int dx = -1; dx <= 1; dx++)
            {
                int2 tap = clamp(baseCoord + int2(dx, dy), int2(0, 0), maxHalf);
                float halfZ = marchDepthTex.Load(int3(tap, 0));
                bool halfIsSky = halfZ >= 49000.0f;

                float2 dPos = float2(tap) - halfCoord;
                float wSpatial = exp(-dot(dPos, dPos) * 1.1f);
                float wDepth = exp(-abs(viewZ - halfZ) / depthSigma);
                float wSky = (isSky == halfIsSky) ? 1.0f : 0.001f;

                float wVerse = 1.0f;
                if (hasVerse)
                {
                    Texture2D<uint2> verseTex = ResourceDescriptorHeap[gRoot.VerseIdSrv];
                    uint2 basePx = uint2(tap) * params.MarchScale;
                    uint2 p00 = min(basePx + uint2(0u, 0u), maxFullPx);
                    uint2 p10 = min(basePx + uint2(1u, 0u), maxFullPx);
                    uint2 p01 = min(basePx + uint2(0u, 1u), maxFullPx);
                    uint2 p11 = min(basePx + uint2(1u, 1u), maxFullPx);

                    float d00 = depthTex.Load(int3(p00, 0));
                    float d10 = depthTex.Load(int3(p10, 0));
                    float d01 = depthTex.Load(int3(p01, 0));
                    float d11 = depthTex.Load(int3(p11, 0));
                    uint2 tapFullPx = p00;
                    float maxTapD = d00;
                    if (d10 > maxTapD) { maxTapD = d10; tapFullPx = p10; }
                    if (d01 > maxTapD) { maxTapD = d01; tapFullPx = p01; }
                    if (d11 > maxTapD) { maxTapD = d11; tapFullPx = p11; }

                    uint halfVid = verseTex.Load(int3(tapFullPx, 0)).x;
                    if (halfVid == vid)
                    {
                        matchedVerseW += wSpatial * wDepth * wSky;
                    }
                    else
                    {
                        wVerse = 0.001f;
                    }
                }

                float w = max(wSpatial * wDepth * wSky * wVerse, 1e-6f);

                accum += marchTex.Load(int3(tap, 0)) * w;
                totalW += w;
            }
        }

        if (hasVerse && matchedVerseW <= 0.0f && isSky)
        {
            m = float4(0.0f, 0.0f, 0.0f, 1.0f);
        }
        else
        {
            m = totalW > 0.0f ? (accum / totalW) : float4(0.0f, 0.0f, 0.0f, 1.0f);
        }
    }

    float3 L_eff = max(m.rgb, 0.0f);
    float T_eff = saturate(m.a);

    if (hasVerseEnv)
    {
        StructuredBuffer<VerseEnvironmentGpu> envs = ResourceDescriptorHeap[gRoot.VerseEnvSrv];
        VerseEnvironmentGpu env = envs[min(vid, 31u)];
        L_eff *= env.FogTint;
        T_eff = pow(max(T_eff, 1e-4f), max(env.FogDensityScale, 0.0f));
        if (env.FogEmissionBoost > 0.0f)
        {
            float distFactor = 1.0f - exp(-max(viewZ, 0.0f) * env.FogEmissionBoost);
            L_eff += env.FogEmissionColor * distFactor;
        }
    }

    float4 hdr = hdrTex[dtid.xy];
    hdr.rgb = hdr.rgb * T_eff + L_eff;
    hdrTex[dtid.xy] = hdr;
}
