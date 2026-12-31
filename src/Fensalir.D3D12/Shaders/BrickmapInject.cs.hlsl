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

float Hash31(float3 p)
{
    p = frac(p * 0.1031f);
    p += dot(p, p.yzx + 33.33f);
    return frac((p.x + p.y) * p.z);
}

float ValueNoise3D(float3 p)
{
    float3 i = floor(p);
    float3 f = frac(p);
    float3 u = f * f * (3.0f - 2.0f * f);

    float n000 = Hash31(i + float3(0, 0, 0));
    float n100 = Hash31(i + float3(1, 0, 0));
    float n010 = Hash31(i + float3(0, 1, 0));
    float n110 = Hash31(i + float3(1, 1, 0));
    float n001 = Hash31(i + float3(0, 0, 1));
    float n101 = Hash31(i + float3(1, 0, 1));
    float n011 = Hash31(i + float3(0, 1, 1));
    float n111 = Hash31(i + float3(1, 1, 1));

    float nx00 = lerp(n000, n100, u.x);
    float nx10 = lerp(n010, n110, u.x);
    float nx01 = lerp(n001, n101, u.x);
    float nx11 = lerp(n011, n111, u.x);
    return lerp(lerp(nx00, nx10, u.y), lerp(nx01, nx11, u.y), u.z);
}

float Turbulence(float3 p, float time)
{
    float3 q = p * 0.85f + float3(0.0f, -time * 0.7f, time * 0.2f);
    float n = ValueNoise3D(q) * 0.55f
        + ValueNoise3D(q * 2.13f + 7.1f) * 0.30f
        + ValueNoise3D(q * 4.27f + 13.7f) * 0.15f;
    return n;
}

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
    float3 halfExt = (boxMax - boxMin) * 0.5f;
    float maxR = max(e.RadiusA, e.RadiusB) + length(halfExt);

    float t = ClosestPointOnSegmentT(center, e.PosA, e.PosB);
    float3 segPt = lerp(e.PosA, e.PosB, t);
    float segR = lerp(e.RadiusA, e.RadiusB, t);
    return DistanceToAabb(segPt, boxMin, boxMax) <= segR * 1.15f ||
        length(segPt - center) <= maxR;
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

        float3 center = (boxMin + boxMax) * 0.5f;
        float halfDiag = length(boxMax - boxMin) * 0.5f;
        for (uint i = 0u; i < gRoot.EmitterCount; i++)
        {
            VolumetricEmitter e = emitters[i];
            float t = ClosestPointOnSegmentT(center, e.PosA, e.PosB);
            float3 segPt = lerp(e.PosA, e.PosB, t);
            float segR = lerp(e.RadiusA, e.RadiusB, t);
            if (DistanceToAabb(segPt, boxMin, boxMax) <= segR + 0.15f &&
                length(segPt - center) <= segR + halfDiag + 0.15f)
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

    float totalDensity = 0.0f;
    float weightedTemp = 0.0f;
    float weightedPhaseG = 0.0f;
    float weightedBoost = 0.0f;
    float3 weightedColor = 0.0f;
    float weightedOmega = 0.0f;

    float turb = Turbulence(worldPos, params.TimeSeconds);

    for (uint i = 0u; i < gRoot.EmitterCount; i++)
    {
        VolumetricEmitter e = emitters[i];
        float t = ClosestPointOnSegmentT(worldPos, e.PosA, e.PosB);
        float3 segPt = lerp(e.PosA, e.PosB, t);
        float radius = max(lerp(e.RadiusA, e.RadiusB, t), 0.05f);
        float dist = length(worldPos - segPt);
        if (dist >= radius)
        {
            continue;
        }

        float norm = dist / radius;
        float falloff = saturate(1.0f - norm * norm);
        falloff = falloff * falloff;

        // Type-specific noise shaping.
        float shape = 1.0f;
        float omega0 = 0.85f;
        if (e.TypeAndFlags == 0u) // Smoke
        {
            shape = lerp(0.55f, 1.35f, turb);
            omega0 = 0.72f;
        }
        else if (e.TypeAndFlags == 1u) // Fireball
        {
            shape = lerp(0.65f, 1.45f, turb);
            omega0 = 0.45f;
        }
        else if (e.TypeAndFlags == 2u) // RetroPlume
        {
            shape = lerp(0.75f, 1.30f, turb) * (1.0f - 0.35f * t);
            omega0 = 0.65f;
        }
        else if (e.TypeAndFlags == 3u) // PlasmaBurst
        {
            shape = lerp(0.8f, 1.25f, turb);
            omega0 = 0.55f;
        }
        else if (e.TypeAndFlags == 4u) // ThermalPool
        {
            shape = lerp(0.6f, 1.2f, turb);
            omega0 = 0.50f;
        }
        else // Dust
        {
            shape = lerp(0.5f, 1.3f, turb);
            omega0 = 0.82f;
        }

        float d = max(e.Density, 0.0f) * falloff * shape;
        if (d <= 1e-5f)
        {
            continue;
        }

        totalDensity += d;
        weightedTemp += e.TempK * d;
        weightedPhaseG += e.PhaseG * d;
        weightedBoost += e.EmissiveBoost * d;
        weightedColor += e.Tint * d;
        weightedOmega += omega0 * d;
    }

    uint3 atlasOrigin = uint3(
        (gBrickIdx & 7u) * 8u,
        ((gBrickIdx >> 3) & 7u) * 8u,
        ((gBrickIdx >> 6) & 7u) * 8u);
    uint3 dst = atlasOrigin + gtId;

    RWTexture3D<float4> densityAtlas = ResourceDescriptorHeap[params.BrickDensityUav];
    RWTexture3D<float4> colorAtlas = ResourceDescriptorHeap[params.BrickColorUav];

    if (totalDensity > 1e-5f)
    {
        float invD = 1.0f / totalDensity;
        densityAtlas[dst] = float4(
            totalDensity,
            weightedTemp * invD,
            weightedPhaseG * invD,
            weightedBoost * invD);
        colorAtlas[dst] = float4(
            saturate(weightedColor * invD),
            saturate(weightedOmega * invD));
    }
    else
    {
        densityAtlas[dst] = float4(0.0f, 0.0f, 0.45f, 0.0f);
        colorAtlas[dst] = float4(0.5f, 0.5f, 0.5f, 0.8f);
    }
}
