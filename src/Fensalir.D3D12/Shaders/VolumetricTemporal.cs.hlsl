// Half-resolution volumetric temporal AA pass (Cut 17 Option A).
// Eliminates 1-spp blue-noise sand-grain stipple across curling flame sheets with
// 4x effective temporal supersampling, bilinear history reprojection via PrevViewProjUnjittered,
// depth-disocclusion rejection, and 3x3 neighborhood RGB+T clamping so flames/cameras never ghost.

#include "VolumetricCommon.hlsl"

struct TemporalRootConstants
{
    uint ParamsSrv;
    uint FrameCameraSrv;
    uint Pad0;
    uint Pad1;
};

ConstantBuffer<TemporalRootConstants> gRoot : register(b0);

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

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    StructuredBuffer<VolumetricFrameParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    VolumetricFrameParams params = paramsBuf[0];

    if (dtid.x >= params.MarchWidth || dtid.y >= params.MarchHeight)
    {
        return;
    }

    Texture2D<float4> currTex = ResourceDescriptorHeap[params.MarchResultSrv];
    RWTexture2D<float4> outHistory = ResourceDescriptorHeap[params.MarchHistoryUav];

    float4 curr = SanitizeVolumetricRgba(currTex.Load(int3(dtid.xy, 0)));
    if (params.HasMarchHistory == 0u)
    {
        outHistory[dtid.xy] = curr;
        return;
    }

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    Texture2D<float4> prevHistoryTex = ResourceDescriptorHeap[params.MarchHistorySrv];
    Texture2D<float> currDepthTex = ResourceDescriptorHeap[params.MarchDepthSrv];
    Texture2D<float> prevDepthTex = ResourceDescriptorHeap[params.PrevMarchDepthSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[params.ClampSamplerIdx];

    float currViewZ = currDepthTex.Load(int3(dtid.xy, 0));
    bool isSky = currViewZ >= 49000.0f;

    float2 marchDim = float2(max(params.MarchWidth, 1u), max(params.MarchHeight, 1u));
    float2 uv = (float2(dtid.xy) + 0.5f) / marchDim;
    float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);

    float4 nearH = mul(float4(ndc, 1.0f, 1.0f), cam.InvViewProjUnjittered);
    float4 farH = mul(float4(ndc, 0.0f, 1.0f), cam.InvViewProjUnjittered);
    float3 rayDir = normalize((farH.xyz / max(farH.w, 1e-6f)) - (nearH.xyz / max(nearH.w, 1e-6f)));

    float4 cNearH = mul(float4(0.0f, 0.0f, 1.0f, 1.0f), cam.InvViewProjUnjittered);
    float4 cFarH = mul(float4(0.0f, 0.0f, 0.0f, 1.0f), cam.InvViewProjUnjittered);
    float3 camFwd = normalize((cFarH.xyz / max(cFarH.w, 1e-6f)) - (cNearH.xyz / max(cNearH.w, 1e-6f)));
    float cosFwd = max(dot(rayDir, camFwd), 1e-4f);

    float3 worldPos = isSky
        ? (cam.CameraPos + rayDir * 1000.0f)
        : (cam.CameraPos + rayDir * (currViewZ / cosFwd));

    float4 prevClip = mul(float4(worldPos, 1.0f), cam.PrevViewProjUnjittered);
    if (prevClip.w <= 1e-5f)
    {
        outHistory[dtid.xy] = curr;
        return;
    }

    float2 prevNdc = prevClip.xy / prevClip.w;
    float2 prevUv = float2(prevNdc.x * 0.5f + 0.5f, 0.5f - prevNdc.y * 0.5f);
    if (any(prevUv < 0.0f) || any(prevUv > 1.0f))
    {
        outHistory[dtid.xy] = curr;
        return;
    }

    float prevViewZ = prevDepthTex.SampleLevel(clampSamp, prevUv, 0.0f);
    bool prevIsSky = prevViewZ >= 49000.0f;
    if (isSky != prevIsSky || (!isSky && abs(currViewZ - prevViewZ) > max(currViewZ * 0.20f, 0.65f)))
    {
        outHistory[dtid.xy] = curr;
        return;
    }

    float4 prevSample = SanitizeVolumetricRgba(prevHistoryTex.SampleLevel(clampSamp, prevUv, 0.0f));

    // 3x3 neighborhood RGB+T clamping so moving flames and cameras never ghost.
    int2 maxCoord = int2(max(params.MarchWidth, 1u) - 1u, max(params.MarchHeight, 1u) - 1u);
    float4 min3 = curr;
    float4 max3 = curr;
    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0)
            {
                continue;
            }
            int2 p = clamp(int2(dtid.xy) + int2(dx, dy), int2(0, 0), maxCoord);
            float4 n = SanitizeVolumetricRgba(currTex.Load(int3(p, 0)));
            min3 = min(min3, n);
            max3 = max(max3, n);
        }
    }

    float4 clampedPrev = clamp(prevSample, min3, max3);
    float4 blended = SanitizeVolumetricRgba(lerp(clampedPrev, curr, 0.35f));
    outHistory[dtid.xy] = blended;
}
