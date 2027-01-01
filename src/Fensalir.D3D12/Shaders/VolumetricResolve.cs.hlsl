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
};

ConstantBuffer<ResolveRootConstants> gRoot : register(b0);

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

    Texture2D<float4> marchTex = ResourceDescriptorHeap[params.ResolvedMarchSrv];
    RWTexture2D<float4> hdrTex = ResourceDescriptorHeap[gRoot.HdrUav];

    float4 m;
    if (params.MarchScale <= 1u)
    {
        m = marchTex.Load(int3(dtid.xy, 0));
    }
    else
    {
        StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
        PbrFrameCameraGpu cam = camBuf[0];

        Texture2D<float> depthTex = ResourceDescriptorHeap[gRoot.DepthSrv];
        Texture2D<float> marchDepthTex = ResourceDescriptorHeap[params.MarchDepthSrv];

        float rawDepth = depthTex.Load(int3(dtid.xy, 0));
        float2 uv = (float2(dtid.xy) + 0.5f) / float2(max(params.ViewportWidth, 1u), max(params.ViewportHeight, 1u));
        float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);

        float4 cNearH = mul(float4(0.0f, 0.0f, 1.0f, 1.0f), cam.InvViewProjUnjittered);
        float4 cFarH = mul(float4(0.0f, 0.0f, 0.0f, 1.0f), cam.InvViewProjUnjittered);
        float3 camFwd = normalize((cFarH.xyz / max(cFarH.w, 1e-6f)) - (cNearH.xyz / max(cNearH.w, 1e-6f)));

        bool isSky = rawDepth <= 0.0f;
        float viewZ = isSky ? 50000.0f : max(ReconstructViewZ(ndc, rawDepth, cam, camFwd), params.ZNear);

        float2 halfCoord = (float2(dtid.xy) + 0.5f) / float(params.MarchScale) - 0.5f;
        int2 minCoord = int2(floor(halfCoord));
        float2 fracCoord = saturate(halfCoord - float2(minCoord));
        int2 maxHalf = int2(max(params.MarchWidth, 1u) - 1u, max(params.MarchHeight, 1u) - 1u);

        int2 nearestTap = clamp(int2(round(halfCoord)), int2(0, 0), maxHalf);
        float4 centerSample = marchTex.Load(int3(nearestTap, 0));
        float centerLum = dot(max(centerSample.rgb, 0.0f), float3(0.2126f, 0.7152f, 0.0722f));
        float centerLogLum = log2(1.0f + centerLum);

        float4 accum = 0.0f;
        float totalW = 0.0f;
        float depthSigma = max(viewZ * 0.04f, 0.35f);

        // Sharp 2x2 depth + log-luminance bilateral upsample:
        // preserves crisp curling fire edges and thin geometry silhouettes with 4 taps instead of 9.
        [unroll]
        for (int dy = 0; dy <= 1; dy++)
        {
            [unroll]
            for (int dx = 0; dx <= 1; dx++)
            {
                int2 tap = clamp(minCoord + int2(dx, dy), int2(0, 0), maxHalf);
                float halfZ = marchDepthTex.Load(int3(tap, 0));
                bool halfIsSky = halfZ >= 49000.0f;
                float4 tapSample = marchTex.Load(int3(tap, 0));
                float tapLum = dot(max(tapSample.rgb, 0.0f), float3(0.2126f, 0.7152f, 0.0722f));
                float dLogLum = abs(log2(1.0f + tapLum) - centerLogLum);

                float wX = (dx == 0) ? (1.0f - fracCoord.x) : fracCoord.x;
                float wY = (dy == 0) ? (1.0f - fracCoord.y) : fracCoord.y;
                float wSpatial = max(wX * wY, 0.02f);
                float wDepth = exp(-abs(viewZ - halfZ) / depthSigma);
                float wSky = (isSky == halfIsSky) ? 1.0f : 0.001f;
                // Only engage luminance edge-stopping when high-emissive media (fire) is nearby.
                float lumActive = max(centerLum, tapLum) > 0.25f ? 1.0f : 0.0f;
                float wLum = lerp(1.0f, exp(-dLogLum * dLogLum * 1.45f), lumActive);
                float w = max(wSpatial * wDepth * wSky * wLum, 1e-6f);

                accum += tapSample * w;
                totalW += w;
            }
        }

        m = totalW > 0.0f ? (accum / totalW) : float4(0.0f, 0.0f, 0.0f, 1.0f);
    }

    float3 L_eff = max(m.rgb, 0.0f);
    float T_eff = saturate(m.a);

    float4 hdr = hdrTex[dtid.xy];
    hdr.rgb = hdr.rgb * T_eff + L_eff;
    hdrTex[dtid.xy] = hdr;
}
