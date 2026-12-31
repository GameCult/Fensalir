// Full-res volumetric resolve pass writing PbrMeshPass.HdrColor in-place.
// Samples integrated local froxels (0.25m..500m), marches far-field clouds + aerial perspective
// (500m..50km) with exact anti-double-counting compositing over SkyPass.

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

float2 Hash22Pixel(uint2 p, uint frameIndex)
{
    uint h0 = p.x * 374761393u + p.y * 668265263u + frameIndex * 1274126177u;
    h0 = (h0 ^ (h0 >> 13)) * 1274126177u;
    h0 ^= h0 >> 16;

    uint h1 = p.x * 2246822519u + p.y * 3266489917u + (frameIndex + 17u) * 668265263u;
    h1 = (h1 ^ (h1 >> 13)) * 3266489917u;
    h1 ^= h1 >> 16;

    return float2(h0 & 0x00FFFFFFu, h1 & 0x00FFFFFFu) * (1.0f / 16777216.0f);
}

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

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    Texture2D<float> depthTex = ResourceDescriptorHeap[gRoot.DepthSrv];
    RWTexture2D<float4> hdrTex = ResourceDescriptorHeap[gRoot.HdrUav];

    float rawDepth = depthTex.Load(int3(dtid.xy, 0));
    float2 uv = (float2(dtid.xy) + 0.5f) / float2(params.ViewportWidth, params.ViewportHeight);
    float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);

    float4 nearH = mul(float4(ndc, 1.0f, 1.0f), cam.InvViewProjUnjittered);
    float4 farH = mul(float4(ndc, 0.0f, 1.0f), cam.InvViewProjUnjittered);
    float3 rayDir = normalize((farH.xyz / max(farH.w, 1e-6f)) - (nearH.xyz / max(nearH.w, 1e-6f)));

    float4 cNearH = mul(float4(0.0f, 0.0f, 1.0f, 1.0f), cam.InvViewProjUnjittered);
    float4 cFarH = mul(float4(0.0f, 0.0f, 0.0f, 1.0f), cam.InvViewProjUnjittered);
    float3 camFwd = normalize((cFarH.xyz / max(cFarH.w, 1e-6f)) - (cNearH.xyz / max(cNearH.w, 1e-6f)));

    bool isSky = rawDepth <= 0.0f;
    float viewZ = isSky ? 50000.0f : max(ReconstructViewZ(ndc, rawDepth, cam, camFwd), params.ZNear);

    // 1. Sample near-field integrated local froxels (brickmap + height fog + godrays).
    float froxelZ = min(max(viewZ, params.ZNear), params.ZFar);
    float sliceW = saturate(log(froxelZ / max(params.ZNear, 1e-4f)) / max(log(params.ZFar / max(params.ZNear, 1e-4f)), 1e-5f));

    Texture3D<float4> froxelInt = ResourceDescriptorHeap[params.FroxelIntegratedSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[params.ClampSamplerIdx];
    float2 froxelDither = (Hash22Pixel(dtid.xy, params.FrameIndex) - 0.5f)
        / float2(max(params.FroxelDimX, 1u), max(params.FroxelDimY, 1u)) * 0.75f;
    float2 froxelUv = saturate(uv + froxelDither);
    float4 localFroxel = froxelInt.SampleLevel(clampSamp, float3(froxelUv, sliceW), 0.0f);

    float3 L_froxel = max(localFroxel.rgb, 0.0f);
    float T_froxel = saturate(localFroxel.a);

    float4 hdr = hdrTex[dtid.xy];

    if (!isSky && viewZ <= params.ZFar)
    {
        hdr.rgb = hdr.rgb * T_froxel + L_froxel;
        hdrTex[dtid.xy] = hdr;
        return;
    }

    // 2. Far-field march (Nubis clouds spherical shell + cirrus + aerial perspective).
    float3 L_cloud = 0.0f;
    float3 T_cloud = 1.0f;
    float3 L_atmo_to_cloud = 0.0f;
    float3 T_atmo_to_cloud = 1.0f;

    if (params.Clouds.Enabled != 0u && rayDir.y > 0.015f)
    {
        float3 planetCenter = float3(0.0f, -(params.Clouds.PlanetRadiusM + params.Clouds.ObserverAltM), 0.0f);
        float3 originP = cam.CameraPos - planetCenter;
        float rBot = params.Clouds.PlanetRadiusM + params.Clouds.BaseAltM;
        float rTop = rBot + params.Clouds.SlabHeightM;

        float2 hitBot = RaySphereIntersectDistances(originP, rayDir, rBot);
        float2 hitTop = RaySphereIntersectDistances(originP, rayDir, rTop);

        float obsR = length(originP);
        float tStart;
        float tEnd;
        if (obsR > rTop)
        {
            tStart = hitTop.x > 0.0f ? max(params.ZFar, hitTop.x) : params.ZFar;
            tEnd = hitBot.x > 0.0f ? hitBot.x : (hitTop.y > 0.0f ? hitTop.y : tStart);
        }
        else if (obsR >= rBot)
        {
            tStart = params.ZFar;
            tEnd = hitBot.x > 0.0f ? hitBot.x : (hitTop.y > 0.0f ? hitTop.y : tStart);
        }
        else
        {
            tStart = hitBot.y > 0.0f ? max(params.ZFar, hitBot.y) : params.ZFar;
            tEnd = hitTop.y > 0.0f ? hitTop.y : tStart;
        }
        tEnd = min(tEnd, isSky ? 45000.0f : viewZ);

        if (tEnd > tStart)
        {
            // Midpoint aerial perspective integral up to cloud entry.
            float entryDist = min(tStart, 12000.0f);
            float3 entryMid = cam.CameraPos + rayDir * (0.5f * entryDist);
            MediumSample atmoM = EvaluateUnifiedMedium(entryMid, rayDir, false, false, false, true, params);
            IntegrateStep(atmoM, entryDist, L_atmo_to_cloud, T_atmo_to_cloud);

            const int steps = 20;
            float ds = (tEnd - tStart) / float(steps);
            for (int i = 0; i < steps; i++)
            {
                float t = tStart + (float(i) + 0.5f) * ds;
                float3 wp = cam.CameraPos + rayDir * t;
                MediumSample m = EvaluateUnifiedMedium(wp, rayDir, false, true, false, false, params);
                if (any(m.SigmaT > 0.0f))
                {
                    IntegrateStep(m, ds, L_cloud, T_cloud);
                    if (T_cloud.x < 0.02f)
                    {
                        break;
                    }
                }
            }
        }

        // High-altitude cirrus plane contribution.
        if (params.Clouds.HighCover > 1e-4f)
        {
            float tCirrus = (params.Clouds.CirrusAltM - cam.CameraPos.y) / max(rayDir.y, 0.01f);
            if (tCirrus > params.ZFar && tCirrus < 50000.0f)
            {
                float3 cp = cam.CameraPos + rayDir * tCirrus;
                float cd = SampleCirrusDensity(cp, params.Clouds, params.WrapSamplerIdx);
                if (cd > 1e-5f)
                {
                    float cosTheta = dot(rayDir, normalize(params.SunDir));
                    float phase = DualLobeCloudPhase(cosTheta);
                    MediumSample cm;
                    cm.SigmaS = float3(cd, cd, cd);
                    cm.SigmaT = float3(cd, cd, cd);
                    cm.InScatter = cm.SigmaS * (params.SunColor * params.SunIntensity * phase * 0.35f + float3(0.18f, 0.22f, 0.28f));
                    cm.Emission = 0.0f;
                    IntegrateStep(cm, 350.0f, L_cloud, T_cloud);
                }
            }
        }
    }

    float cloudT = (T_cloud.x + T_cloud.y + T_cloud.z) * (1.0f / 3.0f);

    if (isSky)
    {
        // Exact anti-double-counting composite over SkyPass:
        // When fog=0, clouds=0, emitters=0 -> T_froxel=1, L_froxel=0, cloudT=1, L_cloud=0 -> Hdr untouched!
        hdr.rgb = hdr.rgb * (T_froxel * cloudT)
            + L_froxel
            + (L_cloud * T_atmo_to_cloud + L_atmo_to_cloud * (1.0f - cloudT)) * T_froxel;
    }
    else
    {
        // Distant opaque geometry beyond 500m.
        float3 L_far = 0.0f;
        float3 T_far = 1.0f;
        float farDist = max(viewZ - params.ZFar, 0.0f);
        if (params.HeightFog.Enabled != 0u && farDist > 0.0f &&
            (params.HeightFog.MaxDistance <= 0.0f || params.ZFar < params.HeightFog.MaxDistance))
        {
            float clampedFarDist = params.HeightFog.MaxDistance > 0.0f
                ? min(farDist, params.HeightFog.MaxDistance - params.ZFar)
                : farDist;
            float marchDist = min(clampedFarDist, 2000.0f);
            float3 farMid = cam.CameraPos + rayDir * (params.ZFar + marchDist * 0.5f);
            MediumSample fm = EvaluateUnifiedMedium(farMid, rayDir, false, false, true, false, params);
            IntegrateStep(fm, marchDist, L_far, T_far);
        }
        float farT = (T_far.x + T_far.y + T_far.z) * (1.0f / 3.0f);
        hdr.rgb = hdr.rgb * (T_froxel * farT) + L_froxel + L_far * T_froxel;
    }

    hdrTex[dtid.xy] = hdr;
}
