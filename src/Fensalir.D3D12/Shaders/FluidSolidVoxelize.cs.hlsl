#include "FluidCommon.hlsl"

struct SolidVoxelizeRoot
{
    uint ParamsSrv;
    uint BrickMetaSrv;
    uint DirtyListSrv;
    uint SolidObbSrv;
    uint BaseDemSrv;
    uint DivSolidUav;
    uint VelUav;
    uint ScalarUav;
};

ConstantBuffer<SolidVoxelizeRoot> gRoot : register(b0);

groupshared uint sObbIdx[128];
groupshared uint sObbCount;

float4 SafeNormalizeQuat(float4 q)
{
    if (any(isnan(q)) || any(isinf(q)))
    {
        return float4(0.0f, 0.0f, 0.0f, 1.0f);
    }
    float lenSq = dot(q, q);
    if (!isfinite(lenSq) || lenSq <= 1e-8f)
    {
        return float4(0.0f, 0.0f, 0.0f, 1.0f);
    }
    return q * rsqrt(lenSq);
}

float4 QuatConj(float4 q)
{
    return float4(-q.xyz, q.w);
}

float3 QuatRotate(float4 q, float3 v)
{
    float3 t = 2.0f * cross(q.xyz, v);
    return v + q.w * t + cross(q.xyz, t);
}

float SampleGroundHeight(float2 xz, FluidParams p)
{
    float gridRes = p.DemParams.w;
    if (gRoot.BaseDemSrv == FLUID_INVALID_BINDLESS || gridRes <= 1.0f)
    {
        return p.DemFallbackAndJacobi.x;
    }

    Texture2D<float> baseDem = ResourceDescriptorHeap[gRoot.BaseDemSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[p.LinearClampSampler];

    float mapSize = max(1.0f, p.DemParams.z);
    float halfMap = mapSize * 0.5f;
    float2 clampedXz = clamp(xz, float2(-halfMap, -halfMap), float2(halfMap, halfMap));
    float2 demUv = ((clampedXz + halfMap) / mapSize * (gridRes - 1.0f) + 0.5f) / gridRes;
    float raw = baseDem.SampleLevel(clampSamp, demUv, 0.0f);
    return (p.DemParams.y > 0.0f) ? (p.DemParams.x + raw * p.DemParams.y) : raw;
}

float3 SanitizeObbVelocity(float3 v)
{
    if (!all(isfinite(v)))
    {
        return float3(0.0f, 0.0f, 0.0f);
    }
    float maxComp = max(abs(v.x), max(abs(v.y), abs(v.z)));
    if (maxComp <= 0.0f)
    {
        return float3(0.0f, 0.0f, 0.0f);
    }
    if (maxComp > 120.0f)
    {
        // Pre-scale extreme values (> 1e18) before dividing by maxComp so DXC's rcp(maxComp)
        // never underflows into float32 denormals (< 1.175e-38) and flushes to zero under D3D12 FTZ.
        if (maxComp > 1e18f)
        {
            v *= 1e-18f;
            maxComp *= 1e-18f;
        }
        if (maxComp > 1e18f)
        {
            v *= 1e-18f;
            maxComp *= 1e-18f;
        }
        float3 scaled = v / maxComp;
        float len = length(scaled);
        v = (len > 1e-6f) ? (scaled * (120.0f / len)) : float3(0.0f, 0.0f, 0.0f);
    }
    else
    {
        float vLen = length(v);
        if (vLen > 120.0f)
        {
            v *= 120.0f / vLen;
        }
    }
    return all(isfinite(v)) ? v : float3(0.0f, 0.0f, 0.0f);
}

// Dispatched as (3, 3, dirtySolidBrickCount * 3) to voxelize the full 18x18x18 padded brick.
[numthreads(6, 6, 6)]
void main(uint3 gid : SV_GroupID, uint3 gtid : SV_GroupThreadID, uint tid : SV_GroupIndex)
{
    StructuredBuffer<FluidParams> pBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    FluidParams p = pBuf[0];

    uint brickIdx = gid.z / 3u;
    if (brickIdx >= p.Counts0.y)
    {
        return;
    }

    StructuredBuffer<uint> dirtyList = ResourceDescriptorHeap[gRoot.DirtyListSrv];
    StructuredBuffer<FluidBrickMeta> metas = ResourceDescriptorHeap[gRoot.BrickMetaSrv];
    StructuredBuffer<FluidObbCollider> obbs = ResourceDescriptorHeap[gRoot.SolidObbSrv];

    uint slot = dirtyList[brickIdx];
    FluidBrickMeta meta = metas[slot];
    float3 brickOrigin = meta.WorldOriginAndVoxelSize.xyz;
    float dx = meta.WorldOriginAndVoxelSize.w;
    float brickSpan = dx * 16.0f;

    float3 bMin = brickOrigin - dx;
    float3 bMax = brickOrigin + (brickSpan + dx);

    if (tid == 0u)
    {
        sObbCount = 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    uint obbTotal = min(p.Counts1.x, 1024u);
    for (uint i = tid; i < obbTotal; i += 216u)
    {
        FluidObbCollider obb = obbs[i];
        if ((obb.Flags & FLUID_OBB_FLAG_IGNORE_FLUID) != 0u)
        {
            continue;
        }

        float r = length(obb.HalfExtents) + 0.5f * dx;
        float3 c = obb.Center;
        if (all(c + r >= bMin) && all(c - r <= bMax))
        {
            uint dst = 0u;
            InterlockedAdd(sObbCount, 1u, dst);
            if (dst < 128u)
            {
                sObbIdx[dst] = i;
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();

    uint zTile = gid.z - brickIdx * 3u;
    int3 local = int3(
        int(gid.x * 6u + gtid.x),
        int(gid.y * 6u + gtid.y),
        int(zTile * 6u + gtid.z));

    float3 worldP = brickOrigin + (float3(local) - 0.5f) * dx;

    bool isSolid = false;
    float3 wallVel = float3(0.0f, 0.0f, 0.0f);

    float groundY = SampleGroundHeight(worldP.xz, p);
    if (worldP.y <= groundY + 0.15f * dx)
    {
        isSolid = true;
        wallVel = float3(0.0f, 0.0f, 0.0f);
    }

    if (!isSolid)
    {
        uint nCount = min(sObbCount, 128u);
        float3 pad = float3(0.25f * dx, 0.25f * dx, 0.25f * dx);
        for (uint k = 0u; k < nCount; k++)
        {
            FluidObbCollider obb = obbs[sObbIdx[k]];
            float3 d = worldP - obb.Center;
            float4 q = SafeNormalizeQuat(obb.Rotation);
            float3 localP = QuatRotate(QuatConj(q), d);
            if (all(abs(localP) <= obb.HalfExtents + pad))
            {
                isSolid = true;
                wallVel = SanitizeObbVelocity(obb.Velocity);
                break;
            }
        }
    }

    int3 texel = int3(meta.AtlasOriginAndFlags.xyz) + local;

    RWTexture3D<float2> divSolidTex = ResourceDescriptorHeap[gRoot.DivSolidUav];
    bool wasSolid = divSolidTex[texel].g >= 63.5f;
    divSolidTex[texel] = float2(0.0f, isSolid ? 64.0f : 0.0f);

    if (isSolid)
    {
        RWTexture3D<float4> velTex = ResourceDescriptorHeap[gRoot.VelUav];
        RWTexture3D<float4> scalarTex = ResourceDescriptorHeap[gRoot.ScalarUav];
        velTex[texel] = float4(wallVel, 1.0f);
        scalarTex[texel] = float4(0.0f, 0.0f, 0.0f, 0.0f);
    }
    else if (wasSolid)
    {
        RWTexture3D<float4> velTex = ResourceDescriptorHeap[gRoot.VelUav];
        velTex[texel] = float4(0.0f, 0.0f, 0.0f, 0.0f);
    }
}
