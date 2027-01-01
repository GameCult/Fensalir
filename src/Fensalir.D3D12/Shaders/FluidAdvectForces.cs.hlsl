#include "FluidCommon.hlsl"

struct AdvectForcesRoot
{
    uint ParamsSrv;
    uint BrickMetaSrv;
    uint ActiveListSrv;
    uint ScalarInSrv;
    uint VelInSrv;
    uint IndirSrv0;
    uint IndirSrv1;
    uint IndirSrv2;
    uint IndirSrv3;
    uint DivSolidSrv;
    uint ScalarOutUav;
    uint VelOutUav;
};

ConstantBuffer<AdvectForcesRoot> gRoot : register(b0);

groupshared float sCurlMag[8][8][8];

// Dispatched as (2, 2, activeBrickCount * 2) for 16x16x16 interior voxels.
[numthreads(8, 8, 8)]
void main(uint3 gid : SV_GroupID, uint3 gtid : SV_GroupThreadID)
{
    StructuredBuffer<FluidParams> pBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    FluidParams p = pBuf[0];

    uint brickIdx = gid.z >> 1u;
    if (brickIdx >= p.Counts0.x)
    {
        return;
    }

    StructuredBuffer<uint> activeList = ResourceDescriptorHeap[gRoot.ActiveListSrv];
    StructuredBuffer<FluidBrickMeta> metas = ResourceDescriptorHeap[gRoot.BrickMetaSrv];

    uint slot = activeList[brickIdx];
    FluidBrickMeta meta = metas[slot];
    float3 brickOrigin = meta.WorldOriginAndVoxelSize.xyz;
    float dx = meta.WorldOriginAndVoxelSize.w;
    float invDx = 1.0f / dx;
    uint lod = uint(meta.BrickCoordAndLod.w);

    int3 lSub = int3(gtid);
    int3 local = int3(
        int(gid.x * 8u + gtid.x),
        int(gid.y * 8u + gtid.y),
        int(((gid.z & 1u) << 3u) + gtid.z));
    int3 texel = int3(meta.AtlasOriginAndFlags.xyz) + int3(1, 1, 1) + local;

    Texture3D<float2> divSolidTex = ResourceDescriptorHeap[gRoot.DivSolidSrv];
    Texture3D<float4> scalarIn = ResourceDescriptorHeap[gRoot.ScalarInSrv];
    Texture3D<float4> velIn = ResourceDescriptorHeap[gRoot.VelInSrv];
    RWTexture3D<float4> scalarOut = ResourceDescriptorHeap[gRoot.ScalarOutUav];
    RWTexture3D<float4> velOut = ResourceDescriptorHeap[gRoot.VelOutUav];

    bool isSolid = divSolidTex.Load(int4(texel, 0)).g >= 63.5f;

    // 1. Compute invDx-scaled curl from padded velIn (1-voxel apron guarantees +/-1 in bounds)
    float3 vNX = velIn.Load(int4(texel + int3(-1, 0, 0), 0)).xyz;
    float3 vPX = velIn.Load(int4(texel + int3(1, 0, 0), 0)).xyz;
    float3 vNY = velIn.Load(int4(texel + int3(0, -1, 0), 0)).xyz;
    float3 vPY = velIn.Load(int4(texel + int3(0, 1, 0), 0)).xyz;
    float3 vNZ = velIn.Load(int4(texel + int3(0, 0, -1), 0)).xyz;
    float3 vPZ = velIn.Load(int4(texel + int3(0, 0, 1), 0)).xyz;

    float halfInvDx = 0.5f * invDx;
    float3 omega = float3(
        (vPY.z - vNY.z) - (vPZ.y - vNZ.y),
        (vPZ.x - vNZ.x) - (vPX.z - vNX.z),
        (vPX.y - vNX.y) - (vPY.x - vNY.x)
    ) * halfInvDx;

    sCurlMag[lSub.z][lSub.y][lSub.x] = isSolid ? 0.0f : length(omega);
    GroupMemoryBarrierWithGroupSync();

    if (isSolid)
    {
        float3 wallVel = velIn.Load(int4(texel, 0)).xyz;
        scalarOut[texel] = float4(0.0f, 0.0f, 0.0f, 0.0f);
        velOut[texel] = float4(wallVel, 1.0f);
        return;
    }

    SamplerState linearSamp = SamplerDescriptorHeap[p.LinearClampSampler];
    float dt = clamp(p.SimDtParams.x, 0.0f, 0.05f);
    float3 ambientWind = p.AmbientWindAndDrag.xyz;
    float3 worldP = brickOrigin + (float3(local) + 0.5f) * dx;

    // 2. Fused RK2 midpoint semi-Lagrangian advection with cross-brick fallback
    float3 v0 = velIn.Load(int4(texel, 0)).xyz;
    float3 pMid = worldP - (0.5f * dt) * v0;
    float3 vMid = SampleAtlasCrossBrick(
        p, metas, velIn, linearSamp, lod, meta, pMid, float4(ambientWind, 0.0f),
        gRoot.IndirSrv0, gRoot.IndirSrv1, gRoot.IndirSrv2, gRoot.IndirSrv3).xyz;
    float3 pSrc = worldP - dt * vMid;

    float4 sc = SampleAtlasCrossBrick(
        p, metas, scalarIn, linearSamp, lod, meta, pSrc, float4(0.0f, 0.0f, 0.0f, 0.0f),
        gRoot.IndirSrv0, gRoot.IndirSrv1, gRoot.IndirSrv2, gRoot.IndirSrv3);
    float3 vel = SampleAtlasCrossBrick(
        p, metas, velIn, linearSamp, lod, meta, pSrc, float4(ambientWind, 0.0f),
        gRoot.IndirSrv0, gRoot.IndirSrv1, gRoot.IndirSrv2, gRoot.IndirSrv3).xyz;

    // 3. Fuel combustion, soot generation, and thermal/radiative cooling
    float sootDecay = p.DecayCoolingParams.x;
    float dustDecay = p.DecayCoolingParams.y;
    float tempCool = p.DecayCoolingParams.z;
    float fuelBurnRate = p.DecayCoolingParams.w;

    float fuel = max(0.0f, sc.a);
    float temp = max(0.0f, sc.b);
    if (fuel > 1e-4f && temp > 0.12f)
    {
        float burn = fuel * (1.0f - exp(-fuelBurnRate * dt));
        sc.a = max(0.0f, fuel - burn);
        temp += burn * 3.4f;
        sc.r += burn * 0.72f;
    }
    sc.r = max(0.0f, sc.r * exp(-sootDecay * dt));
    sc.g = max(0.0f, sc.g * exp(-dustDecay * dt));
    temp = max(0.0f, temp * exp(-tempCool * dt) - 0.045f * temp * temp * dt);
    sc.b = temp;
    sc.a = max(0.0f, sc.a * exp(-0.35f * fuelBurnRate * dt));

    // 4. Thermal buoyancy & gentle gravitational settling on heavy dense dust
    float heavyDust = max(0.0f, sc.g - 1.2f);
    float buoyancy = p.SimDtParams.w * sc.b - 0.28f * heavyDust - 0.08f * sc.r;
    vel.y += buoyancy * dt;

    // 4b. Buoyancy-driven Kelvin-Helmholtz curl perturbation on rising hot columns
    if (sc.b > 0.15f)
    {
        float hotFactor = clamp((sc.b - 0.15f) / 1.85f, 0.0f, 1.0f);
        float turbFreq = 0.55f / max(0.25f, dx * 2.0f);
        float3 pTurb = worldP * turbFreq - float3(0.0f, p.WorldOriginAndTime.w * 1.4f, 0.0f);
        float3 khDv = FluidCurlNoise3(pTurb) * (5.5f * hotFactor * dt);
        vel += khDv;
    }

    // 5. invDx-scaled vorticity confinement
    int xm = max(0, lSub.x - 1);
    int xp = min(7, lSub.x + 1);
    int ym = max(0, lSub.y - 1);
    int yp = min(7, lSub.y + 1);
    int zm = max(0, lSub.z - 1);
    int zp = min(7, lSub.z + 1);
    float denomX = float(max(1, xp - xm)) * dx;
    float denomY = float(max(1, yp - ym)) * dx;
    float denomZ = float(max(1, zp - zm)) * dx;
    float3 gradOmega = float3(
        (sCurlMag[lSub.z][lSub.y][xp] - sCurlMag[lSub.z][lSub.y][xm]) / denomX,
        (sCurlMag[lSub.z][yp][lSub.x] - sCurlMag[lSub.z][ym][lSub.x]) / denomY,
        (sCurlMag[zp][lSub.y][lSub.x] - sCurlMag[zm][lSub.y][lSub.x]) / denomZ);
    float gradLen = length(gradOmega);
    if (gradLen > 1e-4f)
    {
        float3 nDir = gradOmega / gradLen;
        float3 fVort = p.SimDtParams.z * dx * cross(nDir, omega);
        float maxDv = 26.0f * dt;
        float3 dv = fVort * dt;
        float dvLen = length(dv);
        if (dvLen > maxDv && dvLen > 1e-6f)
        {
            dv *= maxDv / dvLen;
        }
        vel += dv;
    }

    // 6. Coarse-LOD ambient wind entrainment
    float entrainRate = p.AmbientWindAndDrag.w * (0.40f + 0.35f * float(lod));
    vel = lerp(vel, ambientWind, 1.0f - exp(-entrainRate * dt));

    if (any(isnan(sc)) || any(isinf(sc)))
    {
        sc = float4(0.0f, 0.0f, 0.0f, 0.0f);
    }
    if (any(isnan(vel)) || any(isinf(vel)))
    {
        vel = float3(0.0f, 0.0f, 0.0f);
    }

    float vLen = length(vel);
    if (vLen > 120.0f)
    {
        vel *= 120.0f / vLen;
    }

    scalarOut[texel] = clamp(sc, float4(0.0f, 0.0f, 0.0f, 0.0f), float4(16.0f, 16.0f, 6.0f, 8.0f));
    velOut[texel] = float4(vel, 0.0f);
}
