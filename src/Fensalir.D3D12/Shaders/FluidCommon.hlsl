#ifndef FENSALIR_FLUID_COMMON_HLSL
#define FENSALIR_FLUID_COMMON_HLSL

static const uint FLUID_EMPTY_SLOT = 0xFFFFu;
static const uint FLUID_INVALID_BINDLESS = 0xFFFFFFFFu;
static const uint FLUID_OBB_FLAG_IGNORE_FLUID = 1u << 0u;

struct FluidParams
{
    int4 WinMinLod0;
    int4 WinMinLod1;
    int4 WinMinLod2;
    int4 WinMinLod3;

    int4 IndirDimLod0;
    int4 IndirDimLod1;
    int4 IndirDimLod2;
    int4 IndirDimLod3;

    float4 WorldOriginAndTime;
    float4 SimDtParams;
    float4 AmbientWindAndDrag;
    float4 DecayCoolingParams;
    float4 DemParams;
    float4 DemFallbackAndJacobi;
    float4 FlowCacheOriginVoxel;
    float4 FluidAabbMin;
    float4 FluidAabbMax;

    uint4 AtlasTexelDimsAndCap;
    uint4 Counts0;
    uint4 Counts1;
    uint4 MacroDimAndFrame;
    float4 AtlasInvTexelDims;

    uint LinearClampSampler;
    float VplTempThreshold;
    float VplIntensityScale;
    uint MaxVpls;
};

struct FluidBrickMeta
{
    float4 WorldOriginAndVoxelSize;
    int4 BrickCoordAndLod;
    uint4 AtlasOriginAndFlags;
    uint4 NeighborsAndTint;
};

struct FluidInjector
{
    float4 PosARadius;
    float4 PosBModeFlags;
    float4 VelDirSpeed;
    float4 SootDustTempFuel;
    float4 TintAndConeParams;
};

struct FluidObbCollider
{
    float3 Center;
    float Restitution;
    float4 Rotation;
    float3 HalfExtents;
    float Friction;
    float3 Velocity;
    uint Flags;
};

struct FluidActivity
{
    uint PackedMaxDensityTemp;
    uint BorderExpandMaskAndFlags;
};

struct FluidIndirPatch
{
    int Tx;
    int Ty;
    int Tz;
    uint LodAndSlot;
};

struct FluidMacroPatch
{
    int Mx;
    int My;
    int Mz;
    uint Mask;
};

struct RestirLightGpu
{
    float3 Position;
    float Range;
    float3 Color;
    float Intensity;
    float3 Direction;
    float Radius;
};

int3 FluidGetWinMin(FluidParams p, uint lod)
{
    if (lod == 0u) return p.WinMinLod0.xyz;
    if (lod == 1u) return p.WinMinLod1.xyz;
    if (lod == 2u) return p.WinMinLod2.xyz;
    return p.WinMinLod3.xyz;
}

int3 FluidGetIndirDim(FluidParams p, uint lod)
{
    if (lod == 0u) return p.IndirDimLod0.xyz;
    if (lod == 1u) return p.IndirDimLod1.xyz;
    if (lod == 2u) return p.IndirDimLod2.xyz;
    return p.IndirDimLod3.xyz;
}

uint LookupIndirSlot(
    FluidParams p,
    uint lod,
    int3 brickCoord,
    uint indirSrv0,
    uint indirSrv1,
    uint indirSrv2,
    uint indirSrv3)
{
    int3 wMin = FluidGetWinMin(p, lod);
    int3 dim = FluidGetIndirDim(p, lod);
    if (any(brickCoord < wMin) || any(brickCoord >= wMin + dim))
    {
        return FLUID_EMPTY_SLOT;
    }

    int3 t = ((brickCoord % dim) + dim) % dim;
    if (lod == 0u)
    {
        Texture3D<uint> tex = ResourceDescriptorHeap[indirSrv0];
        return tex.Load(int4(t, 0));
    }
    if (lod == 1u)
    {
        Texture3D<uint> tex = ResourceDescriptorHeap[indirSrv1];
        return tex.Load(int4(t, 0));
    }
    if (lod == 2u)
    {
        Texture3D<uint> tex = ResourceDescriptorHeap[indirSrv2];
        return tex.Load(int4(t, 0));
    }
    Texture3D<uint> tex = ResourceDescriptorHeap[indirSrv3];
    return tex.Load(int4(t, 0));
}

uint GetBrickNeighborSlot(FluidBrickMeta meta, uint dir)
{
    if (dir == 0u) return meta.NeighborsAndTint.x & 0xFFFFu;
    if (dir == 1u) return meta.NeighborsAndTint.x >> 16u;
    if (dir == 2u) return meta.NeighborsAndTint.y & 0xFFFFu;
    if (dir == 3u) return meta.NeighborsAndTint.y >> 16u;
    if (dir == 4u) return meta.NeighborsAndTint.z & 0xFFFFu;
    return meta.NeighborsAndTint.z >> 16u;
}

float4 SampleAtlasCrossBrick(
    FluidParams p,
    StructuredBuffer<FluidBrickMeta> metas,
    Texture3D<float4> atlasTex,
    SamplerState linearSamp,
    uint lod,
    FluidBrickMeta curMeta,
    float3 worldP,
    float4 fallbackVal,
    uint indirSrv0,
    uint indirSrv1,
    uint indirSrv2,
    uint indirSrv3)
{
    float dx = curMeta.WorldOriginAndVoxelSize.w;
    float invDx = 1.0f / dx;
    float3 localP = (worldP - curMeta.WorldOriginAndVoxelSize.xyz) * invDx;
    if (all(localP >= 0.0f) && all(localP <= 16.0f))
    {
        float3 uv = (float3(curMeta.AtlasOriginAndFlags.xyz) + 1.0f + localP) * p.AtlasInvTexelDims.xyz;
        return atlasTex.SampleLevel(linearSamp, uv, 0.0f);
    }

    float brickSize = dx * 16.0f;
    int3 targetBrick = int3(floor((worldP - p.WorldOriginAndTime.xyz) / brickSize));
    uint nSlot = LookupIndirSlot(p, lod, targetBrick, indirSrv0, indirSrv1, indirSrv2, indirSrv3);
    if (nSlot == FLUID_EMPTY_SLOT)
    {
        return fallbackVal;
    }

    FluidBrickMeta nMeta = metas[nSlot];
    float3 nLocal = clamp((worldP - nMeta.WorldOriginAndVoxelSize.xyz) * invDx, 0.0f, 16.0f);
    float3 nUv = (float3(nMeta.AtlasOriginAndFlags.xyz) + 1.0f + nLocal) * p.AtlasInvTexelDims.xyz;
    return atlasTex.SampleLevel(linearSamp, nUv, 0.0f);
}

float FluidHash31(float3 p)
{
    p = frac(p * 0.1031f);
    p += dot(p, p.yzx + 33.33f);
    return frac((p.x + p.y) * p.z);
}

float4 FluidValNoise3Grad(float3 p)
{
    float3 i = floor(p);
    float3 f = frac(p);
    float3 u = f * f * (3.0f - 2.0f * f);
    float3 du = 6.0f * f * (1.0f - f);

    float a = FluidHash31(i + float3(0.0f, 0.0f, 0.0f));
    float b = FluidHash31(i + float3(1.0f, 0.0f, 0.0f));
    float c = FluidHash31(i + float3(0.0f, 1.0f, 0.0f));
    float d = FluidHash31(i + float3(1.0f, 1.0f, 0.0f));
    float e = FluidHash31(i + float3(0.0f, 0.0f, 1.0f));
    float g = FluidHash31(i + float3(1.0f, 0.0f, 1.0f));
    float h = FluidHash31(i + float3(0.0f, 1.0f, 1.0f));
    float k = FluidHash31(i + float3(1.0f, 1.0f, 1.0f));

    float k0 = a;
    float k1 = b - a;
    float k2 = c - a;
    float k3 = e - a;
    float k4 = a - b - c + d;
    float k5 = a - c - e + h;
    float k6 = a - b - e + g;
    float k7 = -a + b + c - d + e - g - h + k;

    float v = k0 + k1 * u.x + k2 * u.y + k3 * u.z
            + k4 * u.x * u.y + k5 * u.y * u.z + k6 * u.z * u.x
            + k7 * u.x * u.y * u.z;
    float3 grad = du * float3(
        k1 + k4 * u.y + k6 * u.z + k7 * u.y * u.z,
        k2 + k5 * u.z + k4 * u.x + k7 * u.z * u.x,
        k3 + k6 * u.x + k5 * u.y + k7 * u.x * u.y);
    return float4(v, grad);
}

float FluidFbm2(float3 p)
{
    float a = FluidValNoise3Grad(p).x;
    float b = FluidValNoise3Grad(p * 2.07f + float3(13.7f, -7.3f, 5.1f)).x;
    return (a * 0.67f + b * 0.33f) * 2.0f - 1.0f;
}

float3 FluidCurlNoise3(float3 p)
{
    float3 gx = FluidValNoise3Grad(p).yzw;
    float3 gy = FluidValNoise3Grad(p + float3(31.4f, 17.2f, 53.8f)).yzw;
    float3 gz = FluidValNoise3Grad(p + float3(-23.1f, 41.7f, -11.9f)).yzw;
    return float3(gz.y - gy.z, gx.z - gz.x, gy.x - gx.y);
}

float3 FluidSanitizeVelocity(float3 v)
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
        v = (len > 1e-6f && isfinite(len)) ? (scaled * (120.0f / len)) : float3(0.0f, 0.0f, 0.0f);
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

float3 BlackbodyRamp(float temp)
{
    float3 c0 = float3(0.45f, 0.022f, 0.002f);
    float3 c1 = float3(1.65f, 0.18f, 0.008f);
    float3 c2 = float3(3.35f, 0.72f, 0.040f);
    float3 c3 = float3(4.85f, 1.85f, 0.18f);
    float3 c4 = float3(6.20f, 3.85f, 1.25f);
    if (temp < 0.65f) return lerp(c0, c1, smoothstep(0.12f, 0.65f, temp));
    if (temp < 1.55f) return lerp(c1, c2, (temp - 0.65f) / 0.90f);
    if (temp < 2.85f) return lerp(c2, c3, (temp - 1.55f) / 1.30f);
    return lerp(c3, c4, clamp((temp - 2.85f) / 1.95f, 0.0f, 1.0f));
}

#endif
