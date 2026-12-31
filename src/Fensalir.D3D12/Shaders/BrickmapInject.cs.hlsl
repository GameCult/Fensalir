// Sparse 32x16x32 brickmap indirection clear & emitter capsule injection.
// Each allocated physical brick is 8^3 voxels inside a 64^3 atlas:
// voxels 1..6 are the interior and voxels 0 & 7 form a 1-voxel apron for seamless HW trilinear.

#include "VolumetricCommon.hlsl"

struct InjectRootConstants
{
    uint ParamsSrv;
    uint EmitterSrv;
    uint EmitterCount;
    uint Pad;
};

ConstantBuffer<InjectRootConstants> gRoot : register(b0);

groupshared uint gHasOverlap;
groupshared uint gBrickIdx;

float ClosestPointOnSegmentT(float3 p, float3 a, float3 b)
{
    float3 ab = b - a;
    float lenSq = dot(ab, ab);
    if (lenSq <= 1e-6f)
    {
        return 0.0f;
    }
    return saturate(dot(p - a, ab) / lenSq);
}

float DistanceToAabb(float3 p, float3 boxMin, float3 boxMax)
{
    float3 clamped = clamp(p, boxMin, boxMax);
    return length(p - clamped);
}

bool CapsuleOverlapsAabb(VolumetricEmitter e, float3 boxMin, float3 boxMax)
{
    float3 center = (boxMin + boxMax) * 0.5f;
    float tCenter = ClosestPointOnSegmentT(center, e.PosA, e.PosB);
    float3 p0 = lerp(e.PosA, e.PosB, tCenter);
    float r0 = lerp(e.RadiusA, e.RadiusB, tCenter);
    if (DistanceToAabb(p0, boxMin, boxMax) <= r0 * 1.5f + 0.20f)
    {
        return true;
    }

    // Refine with the closest point on the segment to the AABB-clamped point.
    float3 boxPt = clamp(p0, boxMin, boxMax);
    float tBox = ClosestPointOnSegmentT(boxPt, e.PosA, e.PosB);
    float3 p1 = lerp(e.PosA, e.PosB, tBox);
    float r1 = lerp(e.RadiusA, e.RadiusB, tBox);
    return DistanceToAabb(p1, boxMin, boxMax) <= r1 * 1.5f + 0.20f;
}

[numthreads(4, 4, 4)]
void ClearIndirection(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= BRICK_GRID_X || dtid.y >= BRICK_GRID_Y || dtid.z >= BRICK_GRID_Z)
    {
        return;
    }

    StructuredBuffer<VolumetricFrameParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    VolumetricFrameParams params = paramsBuf[0];
    RWTexture3D<uint> indirection = ResourceDescriptorHeap[params.IndirectionUav];
    indirection[dtid] = INVALID_VOL_SRV;
}

[numthreads(8, 8, 8)]
void InjectEmitters(
    uint3 groupId : SV_GroupID,
    uint3 gtId : SV_GroupThreadID,
    uint gIdx : SV_GroupIndex)
{
    StructuredBuffer<VolumetricFrameParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    VolumetricFrameParams params = paramsBuf[0];

    if (gRoot.EmitterCount == 0u || params.BrickEnabled == 0u)
    {
        return;
    }

    StructuredBuffer<VolumetricEmitter> emitters = ResourceDescriptorHeap[gRoot.EmitterSrv];
    float brickSize = max(params.BrickWorldSize, 1e-4f);
    float apronWorld = brickSize / 6.0f;
    float3 boxMin = params.BrickOrigin + float3(groupId) * brickSize - apronWorld;
    float3 boxMax = boxMin + brickSize + apronWorld * 2.0f;

    if (gIdx == 0u)
    {
        gHasOverlap = 0u;
        gBrickIdx = INVALID_VOL_SRV;

        for (uint i = 0u; i < gRoot.EmitterCount; i++)
        {
            if (CapsuleOverlapsAabb(emitters[i], boxMin, boxMax))
            {
                gHasOverlap = 1u;
                break;
            }
        }

        if (gHasOverlap != 0u)
        {
            RWByteAddressBuffer allocCounter = ResourceDescriptorHeap[params.BrickAllocUav];
            uint allocated = 0u;
            allocCounter.InterlockedAdd(0u, 1u, allocated);
            if (allocated < BRICK_MAX_COUNT)
            {
                gBrickIdx = allocated;
                RWTexture3D<uint> indirection = ResourceDescriptorHeap[params.IndirectionUav];
                indirection[groupId] = allocated;
            }
            else
            {
                gHasOverlap = 0u;
            }
        }
    }

    GroupMemoryBarrierWithGroupSync();

    if (gHasOverlap == 0u || gBrickIdx >= BRICK_MAX_COUNT)
    {
        return;
    }

    // Exact 1-voxel apron mapping: v=0 -> -1/12, v=1 -> +1/12, v=6 -> 11/12, v=7 -> 13/12.
    float3 brickLocal = (float3(gtId) - 0.5f) / 6.0f;
    float3 worldPos = params.BrickOrigin + (float3(groupId) + brickLocal) * brickSize;

    // Smooth noise-free capsule SDF accumulation (single-pass RtD displacement runs at march time).
    // Also track the nearest active emitter across all distances so outer/apron voxels inside
    // an allocated brick never snap emitterRadius to 0.45f or cause an invNoiseScale shear spike.
    float wSum = 0.0f;
    float weightedDensity = 0.0f;
    float weightedTemp = 0.0f;
    float weightedRadius = 0.0f;
    float weightedBoost = 0.0f;
    float3 weightedColor = 0.0f;
    float minDistNorm = 1.5f;

    float nearestDistNorm = 1e9f;
    float nearestDensity = 0.0f;
    float nearestTempK = 0.0f;
    float nearestRadius = 1.0f;
    float3 nearestAlbedo = float3(0.5f, 0.5f, 0.5f);
    float nearestBoost = 0.0f;

    for (uint i = 0u; i < gRoot.EmitterCount; i++)
    {
        VolumetricEmitter e = emitters[i];
        float t = ClosestPointOnSegmentT(worldPos, e.PosA, e.PosB);
        float3 segPt = lerp(e.PosA, e.PosB, t);
        float radius = max(lerp(e.RadiusA, e.RadiusB, t), 0.05f);
        float dist = length(worldPos - segPt);
        float distNorm = dist / radius;

        float coreDensity = max(e.Density, 0.0f);
        if (e.TypeAndFlags == 2u) // RetroPlume taper along capsule
        {
            coreDensity *= (1.0f - 0.25f * t);
        }

        if (distNorm < nearestDistNorm)
        {
            nearestDistNorm = distNorm;
            nearestDensity = coreDensity;
            nearestTempK = e.TempK;
            nearestRadius = radius;
            nearestAlbedo = saturate(e.Tint);
            nearestBoost = e.EmissiveBoost;
        }

        if (distNorm >= 1.5f)
        {
            continue;
        }

        minDistNorm = min(minDistNorm, distNorm);

        if (coreDensity <= 1e-5f)
        {
            continue;
        }

        float prox = saturate(1.5f - distNorm);
        float w = coreDensity * prox * prox;
        if (w <= 1e-5f)
        {
            continue;
        }

        wSum += w;
        weightedDensity += coreDensity * w;
        weightedTemp += e.TempK * w;
        weightedRadius += radius * w;
        weightedBoost += e.EmissiveBoost * w;
        weightedColor += e.Tint * w;
    }

    uint3 atlasOrigin = uint3(
        (gBrickIdx & 7u) * 8u,
        ((gBrickIdx >> 3) & 7u) * 8u,
        ((gBrickIdx >> 6) & 7u) * 8u);
    uint3 dst = atlasOrigin + gtId;

    RWTexture3D<float4> densityAtlas = ResourceDescriptorHeap[params.BrickDensityUav];
    RWTexture3D<float4> colorAtlas = ResourceDescriptorHeap[params.BrickColorUav];

    if (wSum > 1e-5f)
    {
        float invW = 1.0f / wSum;
        densityAtlas[dst] = float4(
            weightedDensity * invW,
            weightedTemp * invW,
            weightedRadius * invW,
            min(1.5f, minDistNorm));
        colorAtlas[dst] = float4(
            saturate(weightedColor * invW),
            saturate((weightedBoost * invW) / 12.0f));
    }
    else
    {
        densityAtlas[dst] = float4(
            nearestDensity,
            nearestTempK,
            nearestRadius,
            min(2.0f, nearestDistNorm));
        colorAtlas[dst] = float4(
            nearestAlbedo,
            saturate(nearestBoost / 12.0f));
    }
}
