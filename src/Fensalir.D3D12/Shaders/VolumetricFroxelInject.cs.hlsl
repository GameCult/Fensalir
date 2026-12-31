// 160x90x64 exponential-Z froxel injection pass (LOCAL media only: brickmap + height fog +
// PSSM godrays + punctual lights + brickmap self-shadowing).
// Clouds and Hillaire atmosphere are intentionally EXCLUDED here to guarantee zero clear-sky double-counting.

#include "VolumetricCommon.hlsl"

struct FroxelInjectRootConstants
{
    uint ParamsSrv;
    uint FrameCameraSrv;
    uint ShadowDataSrv;
    uint LightBufferSrv;
};

ConstantBuffer<FroxelInjectRootConstants> gRoot : register(b0);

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

struct ShadowDataGpu
{
    row_major float4x4 LightViewProj[4];
    float4 SplitDistances;
    float4 LightDirAndNormalOffset;
    float4 LightColorAndIntensity;
    uint ShadowMapSrv;
    float ShadowMapSize;
    float DepthBias;
    float IblIntensity;
};

struct PunctualLightGpu
{
    float3 Position;
    float Range;
    float3 Color;
    float Intensity;
    float3 Direction;
    float InnerCos;
    float OuterCos;
    uint Type;
    uint Pad0;
    uint Pad1;
};

float Hash3D01(uint3 p, uint frameIndex)
{
    uint h = p.x * 374761393u + p.y * 668265263u + p.z * 2147483647u + frameIndex * 1274126177u;
    h = (h ^ (h >> 13)) * 1274126177u;
    h ^= h >> 16;
    return float(h & 0x00FFFFFFu) * (1.0f / 16777216.0f);
}

bool IsInsideNonEmptyBrick(float3 worldPos, VolumetricFrameParams params)
{
    if (params.BrickEnabled == 0u || params.IndirectionSrv == INVALID_VOL_SRV)
    {
        return false;
    }
    float3 rel = (worldPos - params.BrickOrigin) / max(params.BrickWorldSize, 1e-4f);
    if (any(rel < 0.0f) || any(rel >= float3(BRICK_GRID_X, BRICK_GRID_Y, BRICK_GRID_Z)))
    {
        return false;
    }
    Texture3D<uint> indirection = ResourceDescriptorHeap[params.IndirectionSrv];
    uint brickIdx = indirection.Load(int4(uint3(floor(rel)), 0));
    return brickIdx != INVALID_VOL_SRV && brickIdx < BRICK_MAX_COUNT;
}

float SliceToViewZ(float slice, float zNear, float zFar, float dimZ)
{
    return zNear * pow(zFar / max(zNear, 1e-4f), slice / max(dimZ, 1.0f));
}

float ViewZToSliceUv(float viewZ, float zNear, float zFar)
{
    float z = max(viewZ, zNear);
    return log(z / max(zNear, 1e-4f)) / max(log(zFar / max(zNear, 1e-4f)), 1e-5f);
}

float SamplePssmShadow(float3 worldPos, float viewZ, ShadowDataGpu sd, uint clampSamplerIdx)
{
    if (sd.ShadowMapSrv == INVALID_VOL_SRV)
    {
        return 1.0f;
    }

    uint cascade = 3u;
    if (viewZ < sd.SplitDistances.x) cascade = 0u;
    else if (viewZ < sd.SplitDistances.y) cascade = 1u;
    else if (viewZ < sd.SplitDistances.z) cascade = 2u;

    float4 ls = mul(float4(worldPos, 1.0f), sd.LightViewProj[cascade]);
    float3 ndc = ls.xyz / max(ls.w, 1e-5f);
    float2 uv = float2(ndc.x * 0.5f + 0.5f, 0.5f - ndc.y * 0.5f);
    if (any(uv < 0.0f) || any(uv > 1.0f) || ndc.z < 0.0f || ndc.z > 1.0f)
    {
        return 1.0f;
    }

    Texture2DArray<float> shadowMap = ResourceDescriptorHeap[sd.ShadowMapSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[clampSamplerIdx];
    float mapDepth = shadowMap.SampleLevel(clampSamp, float3(uv, float(cascade)), 0.0f);
    return (ndc.z <= mapDepth + max(sd.DepthBias, 0.002f)) ? 1.0f : 0.0f;
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    StructuredBuffer<VolumetricFrameParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    VolumetricFrameParams params = paramsBuf[0];

    if (dtid.x >= params.FroxelDimX || dtid.y >= params.FroxelDimY || dtid.z >= params.FroxelDimZ)
    {
        return;
    }

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    float2 uv = (float2(dtid.xy) + 0.5f) / float2(params.FroxelDimX, params.FroxelDimY);
    float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);

    // 3D-decorrelated slice jitter so adjacent Z-slices never shift in lockstep.
    float jitter = Hash3D01(dtid, params.FrameIndex);
    float viewZ = SliceToViewZ(float(dtid.z) + jitter, params.ZNear, params.ZFar, float(params.FroxelDimZ));

    // Reconstruct world ray from unjittered inverse ViewProj.
    float4 nearH = mul(float4(ndc, 1.0f, 1.0f), cam.InvViewProjUnjittered);
    float4 farH = mul(float4(ndc, 0.0f, 1.0f), cam.InvViewProjUnjittered);
    float3 nearW = nearH.xyz / max(nearH.w, 1e-6f);
    float3 farW = farH.xyz / max(farH.w, 1e-6f);
    float3 rayDir = normalize(farW - nearW);

    // Compute camera forward axis from center screen ray so viewZ maps to linear eye depth.
    float4 cNearH = mul(float4(0.0f, 0.0f, 1.0f, 1.0f), cam.InvViewProjUnjittered);
    float4 cFarH = mul(float4(0.0f, 0.0f, 0.0f, 1.0f), cam.InvViewProjUnjittered);
    float3 camFwd = normalize((cFarH.xyz / max(cFarH.w, 1e-6f)) - (cNearH.xyz / max(cNearH.w, 1e-6f)));
    float invCos = 1.0f / max(dot(rayDir, camFwd), 1e-4f);
    float rayLen = viewZ * invCos;
    float3 worldPos = cam.CameraPos + rayDir * rayLen;

    // Local media ONLY: no clouds, no atmosphere (prevents clear-sky double-counting).
    bool includeFog = params.HeightFog.MaxDistance <= 0.0f || rayLen <= params.HeightFog.MaxDistance;
    MediumSample m;
    if (IsInsideNonEmptyBrick(worldPos, params))
    {
        // 2-tap stratified Z sub-sampling inside active brickmap voxels to eliminate slice aliasing.
        float z0 = SliceToViewZ(float(dtid.z) + jitter * 0.5f, params.ZNear, params.ZFar, float(params.FroxelDimZ));
        float z1 = SliceToViewZ(float(dtid.z) + 0.5f + jitter * 0.5f, params.ZNear, params.ZFar, float(params.FroxelDimZ));
        float3 wp0 = cam.CameraPos + rayDir * (z0 * invCos);
        float3 wp1 = cam.CameraPos + rayDir * (z1 * invCos);
        MediumSample m0 = EvaluateUnifiedMedium(wp0, rayDir, true, false, includeFog, false, params);
        MediumSample m1 = EvaluateUnifiedMedium(wp1, rayDir, true, false, includeFog, false, params);
        m.SigmaS = 0.5f * (m0.SigmaS + m1.SigmaS);
        m.SigmaT = 0.5f * (m0.SigmaT + m1.SigmaT);
        m.InScatter = 0.5f * (m0.InScatter + m1.InScatter);
        m.Emission = 0.5f * (m0.Emission + m1.Emission);
    }
    else
    {
        m = EvaluateUnifiedMedium(worldPos, rayDir, true, false, includeFog, false, params);
    }

    // Apply PSSM directional godrays to height fog/brickmap scattering.
    if (gRoot.ShadowDataSrv != INVALID_VOL_SRV && any(m.SigmaS > 0.0f))
    {
        StructuredBuffer<ShadowDataGpu> sdBuf = ResourceDescriptorHeap[gRoot.ShadowDataSrv];
        ShadowDataGpu sd = sdBuf[0];
        float pssm = SamplePssmShadow(worldPos, viewZ, sd, params.ClampSamplerIdx);
        // Modulate direct scatter contribution gently by PSSM visibility so godrays carve shadows cleanly.
        m.InScatter *= lerp(0.18f, 1.0f, pssm);
    }

    // Punctual lights (point & spot) scattering in local media.
    if (params.LightCount > 0u && gRoot.LightBufferSrv != INVALID_VOL_SRV && any(m.SigmaS > 0.0f))
    {
        StructuredBuffer<PunctualLightGpu> lights = ResourceDescriptorHeap[gRoot.LightBufferSrv];
        float3 localScatter = 0.0f;
        uint count = min(params.LightCount, 64u);
        for (uint i = 0u; i < count; i++)
        {
            PunctualLightGpu light = lights[i];
            float3 toLight = light.Position - worldPos;
            float distSq = dot(toLight, toLight);
            float rangeSq = light.Range * light.Range;
            if (distSq >= rangeSq)
            {
                continue;
            }
            float dist = sqrt(max(distSq, 1e-4f));
            float3 lDir = toLight / dist;
            float atten = saturate(1.0f - distSq / max(rangeSq, 1e-4f));
            atten *= atten / (distSq + 1.0f);

            if (light.Type == 1u)
            {
                float spotCos = dot(-lDir, normalize(light.Direction));
                atten *= saturate((spotCos - light.OuterCos) / max(light.InnerCos - light.OuterCos, 1e-4f));
            }

            float phase = HenyeyGreensteinPhase(dot(rayDir, lDir), 0.35f);
            localScatter += light.Color * (light.Intensity * atten * phase);
        }
        m.InScatter += m.SigmaS * localScatter;
    }

    float3 outL = m.InScatter + m.Emission;
    float outSigmaT = (m.SigmaT.x + m.SigmaT.y + m.SigmaT.z) * (1.0f / 3.0f);

    // Temporal reprojection using PrevViewProjUnjittered (prevClip.w = RH Reverse-Z linear eye depth).
    float alpha = 1.0f;
    float4 curr = float4(outL, outSigmaT);
    if (params.HasHistory != 0u && params.FroxelPrevSrv != INVALID_VOL_SRV)
    {
        float4 prevClip = mul(float4(worldPos, 1.0f), cam.PrevViewProjUnjittered);
        float prevZ = prevClip.w;
        if (prevZ >= params.ZNear && prevZ <= params.ZFar)
        {
            float2 prevNdc = prevClip.xy / prevZ;
            float2 prevUv = float2(prevNdc.x * 0.5f + 0.5f, 0.5f - prevNdc.y * 0.5f);
            float prevSlice = ViewZToSliceUv(prevZ, params.ZNear, params.ZFar);
            float3 prevUvw = float3(prevUv, prevSlice);
            if (all(prevUvw >= 0.0f) && all(prevUvw <= 1.0f))
            {
                Texture3D<float4> prevTex = ResourceDescriptorHeap[params.FroxelPrevSrv];
                SamplerState clampSamp = SamplerDescriptorHeap[params.ClampSamplerIdx];
                float4 history = prevTex.SampleLevel(clampSamp, prevUvw, 0.0f);
                alpha = 0.12f;
                curr = lerp(history, curr, alpha);
            }
        }
    }

    RWTexture3D<float4> outTex = ResourceDescriptorHeap[params.FroxelScatterUav];
    outTex[dtid] = curr;
}
