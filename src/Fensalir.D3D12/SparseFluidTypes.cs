using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;

namespace Fensalir.D3D12;

/// <summary>
/// Integer 3D grid coordinate used for brick indices, toroidal window origins,
/// indirection dimensions, and macro-mask cell coordinates.
/// </summary>
public readonly record struct FluidInt3(int X, int Y, int Z)
{
    public static readonly FluidInt3 Zero = new(0, 0, 0);

    public static FluidInt3 operator +(FluidInt3 a, FluidInt3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static FluidInt3 operator -(FluidInt3 a, FluidInt3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
}

/// <summary>
/// Axis-aligned 3D world-space bounds for fluid solid invalidation and active fluid queries.
/// </summary>
public readonly record struct FluidBounds3D(Vector3 Min, Vector3 Max)
{
    public bool Intersects(Vector3 otherMin, Vector3 otherMax) =>
        Min.X <= otherMax.X && Max.X >= otherMin.X &&
        Min.Y <= otherMax.Y && Max.Y >= otherMin.Y &&
        Min.Z <= otherMax.Z && Max.Z >= otherMin.Z;
}

/// <summary>
/// Quality tier controlling sparse fluid brick pool capacity, 3D atlas dimensions,
/// Jacobi iterations, and raymarch budgets.
/// </summary>
public enum SparseFluidQualityTier
{
    Low = 0,
    Medium = 1,
    High = 2,
    Ultra = 3,
    Cinema = 4,
}

/// <summary>
/// Bitfield flags for <see cref="RigidDebrisObbColliderGpu.Flags"/> when passed to <see cref="SparseFluidPass"/>.
/// </summary>
public static class SparseFluidObbFlags
{
    /// <summary>
    /// Skip this OBB during fluid solid voxelization and solid-dirty checks (mirrors RtD KindHeroChunk skip).
    /// </summary>
    public const uint IgnoreFluid = 1u << 0;
}

/// <summary>
/// Shared constants for the 4-level power-of-2 sparse bricked 3D Eulerian fluid cascade.
/// </summary>
public static class SparseFluidConstants
{
    public const int BrickInteriorDim = 16;
    public const int BrickApronDim = 1;
    public const int BrickPaddedDim = 18;
    public const int LodCount = 4;
    public const uint EmptyBrickSlot = 0xFFFFu;
    public const ushort EmptyBrickSlotU16 = 0xFFFF;

    public const int MaxBrickCap = 2048;
    public const int MaxInjectors = 256;
    public const int MaxSolidObbs = 1024;
    public const int EmptyEvictFrames = 8;
    public const float EmptyEvictSimSec = 0.85f;
    public const float MinBrickGraceSimSec = 0.40f;
    public const int BorderExpandMarginVoxels = 3;

    public const int FlowCacheDimX = 64;
    public const int FlowCacheDimY = 24;
    public const int FlowCacheDimZ = 64;
    public const float FlowCacheVoxelSizeMeters = 3.0f;

    public static readonly Vector3 WorldOrigin = new(-1536f, -16f, -1536f);
    public static readonly Vector3 WorldSize = new(3072f, 512f, 3072f);

    public static readonly float[] VoxelSizes = [0.25f, 0.50f, 1.00f, 2.00f];
    public static readonly float[] BrickSizes = [4.0f, 8.0f, 16.0f, 32.0f];

    public static readonly FluidInt3[] IndirDims =
    [
        new(64, 32, 64),   // LOD 0: 256 x 128 x 256 m toroidal
        new(64, 32, 64),   // LOD 1: 512 x 256 x 512 m toroidal
        new(128, 32, 128), // LOD 2: 2048 x 512 x 2048 m toroidal
        new(96, 16, 96),   // LOD 3: 3072 x 512 x 3072 m static
    ];

    public static readonly FluidInt3[] WorldBrickDims =
    [
        new(768, 128, 768),
        new(384, 64, 384),
        new(192, 32, 192),
        new(96, 16, 96),
    ];

    public static readonly FluidInt3 MacroDim = new(96, 16, 96);
    public const int MacroCellCount = 96 * 16 * 96;
    public const float MacroCellSizeMeters = 32.0f;

    // SparseFluidBrickMetaGpu.Flags bit masks
    public const uint BrickFlagSolidDirty = 1u << 0;
    public const uint BrickFlagNewlyAllocated = 1u << 1;

    // SparseFluidActivityGpu.BorderExpandMaskAndFlags bit masks
    public const uint ActivityExpandNegX = 1u << 0;
    public const uint ActivityExpandPosX = 1u << 1;
    public const uint ActivityExpandNegY = 1u << 2;
    public const uint ActivityExpandPosY = 1u << 3;
    public const uint ActivityExpandNegZ = 1u << 4;
    public const uint ActivityExpandPosZ = 1u << 5;
    public const uint ActivityNonEmpty = 1u << 6;

    // Neighbor direction offsets matching Neighbor01/23/45 ordering: -X, +X, -Y, +Y, -Z, +Z
    public static readonly FluidInt3[] NeighborOffsets =
    [
        new(-1, 0, 0),
        new(1, 0, 0),
        new(0, -1, 0),
        new(0, 1, 0),
        new(0, 0, -1),
        new(0, 0, 1),
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FloorMod(int value, int modulus)
    {
        var r = value % modulus;
        return r < 0 ? r + modulus : r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint PackRgba8(float r, float g, float b, float a = 1f)
    {
        var br = (uint)Math.Clamp((int)MathF.Round(r * 255f), 0, 255);
        var bg = (uint)Math.Clamp((int)MathF.Round(g * 255f), 0, 255);
        var bb = (uint)Math.Clamp((int)MathF.Round(b * 255f), 0, 255);
        var ba = (uint)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
        return br | (bg << 8) | (bb << 16) | (ba << 24);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint PackTwoU16(ushort lo, ushort hi) => lo | ((uint)hi << 16);
}

/// <summary>
/// Per-tier sparse brick atlas and solver budget mapped from <see cref="SparseFluidQualityTier"/>.
/// </summary>
public readonly record struct SparseFluidQualityBudget(
    SparseFluidQualityTier Tier,
    int BrickCap,
    int AtlasBricksX,
    int AtlasBricksY,
    int AtlasBricksZ,
    int JacobiIterations,
    int SunShadowSteps,
    float RaymarchStepScale)
{
    public int AtlasTexelX => AtlasBricksX * SparseFluidConstants.BrickPaddedDim;
    public int AtlasTexelY => AtlasBricksY * SparseFluidConstants.BrickPaddedDim;
    public int AtlasTexelZ => AtlasBricksZ * SparseFluidConstants.BrickPaddedDim;
}

public static class SparseFluidQualityBudgets
{
    public static SparseFluidQualityTier Sanitize(SparseFluidQualityTier tier) =>
        tier switch
        {
            SparseFluidQualityTier.Low => SparseFluidQualityTier.Low,
            SparseFluidQualityTier.Medium => SparseFluidQualityTier.Medium,
            SparseFluidQualityTier.High => SparseFluidQualityTier.High,
            SparseFluidQualityTier.Ultra => SparseFluidQualityTier.Ultra,
            SparseFluidQualityTier.Cinema => SparseFluidQualityTier.Cinema,
            _ => SparseFluidQualityTier.High,
        };

    public static SparseFluidQualityBudget Get(SparseFluidQualityTier tier) => Sanitize(tier) switch
    {
        SparseFluidQualityTier.Low => new SparseFluidQualityBudget(
            Tier: SparseFluidQualityTier.Low,
            BrickCap: 128,
            AtlasBricksX: 8,
            AtlasBricksY: 4,
            AtlasBricksZ: 4,
            JacobiIterations: 4,
            SunShadowSteps: 2,
            RaymarchStepScale: 1.50f),

        SparseFluidQualityTier.Medium => new SparseFluidQualityBudget(
            Tier: SparseFluidQualityTier.Medium,
            BrickCap: 256,
            AtlasBricksX: 8,
            AtlasBricksY: 8,
            AtlasBricksZ: 4,
            JacobiIterations: 4,
            SunShadowSteps: 3,
            RaymarchStepScale: 1.25f),

        SparseFluidQualityTier.Ultra => new SparseFluidQualityBudget(
            Tier: SparseFluidQualityTier.Ultra,
            BrickCap: 768,
            AtlasBricksX: 12,
            AtlasBricksY: 8,
            AtlasBricksZ: 8,
            JacobiIterations: 6,
            SunShadowSteps: 4,
            RaymarchStepScale: 0.85f),

        SparseFluidQualityTier.Cinema => new SparseFluidQualityBudget(
            Tier: SparseFluidQualityTier.Cinema,
            BrickCap: 2048,
            AtlasBricksX: 16,
            AtlasBricksY: 16,
            AtlasBricksZ: 8,
            JacobiIterations: 8,
            SunShadowSteps: 4,
            RaymarchStepScale: 0.75f),

        _ => new SparseFluidQualityBudget(
            Tier: SparseFluidQualityTier.High,
            BrickCap: 512,
            AtlasBricksX: 8,
            AtlasBricksY: 8,
            AtlasBricksZ: 8,
            JacobiIterations: 5,
            SunShadowSteps: 3,
            RaymarchStepScale: 1.00f),
    };
}

public enum SparseFluidInjectorMode : byte
{
    Sphere = 0,
    Capsule = 1,
    ConeJet = 2,
    ShockShell = 3,
    GroundDustRing = 4,
}

/// <summary>
/// 80-byte (5 x float4) GPU fluid injector descriptor matching <c>FluidInject.cs.hlsl</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct SparseFluidInjectorGpu
{
    public const int StrideBytes = 80;

    // 0: float4 PosARadius
    public float PosAX;
    public float PosAY;
    public float PosAZ;
    public float Radius;

    // 16: float4 PosBModeFlags (w is bit-cast uint: mode|minLod|maxLod|priority|flags)
    public float PosBX;
    public float PosBY;
    public float PosBZ;
    public uint ModeFlags;

    // 32: float4 VelDirSpeed
    public float VelDirX;
    public float VelDirY;
    public float VelDirZ;
    public float Speed;

    // 48: float4 SootDustTempFuel
    public float Soot;
    public float Dust;
    public float Temp;
    public float Fuel;

    // 64: float4 TintAndConeParams
    public float TintR;
    public float TintG;
    public float TintB;
    public float ConeParam;

    public readonly Vector3 PosA => new(PosAX, PosAY, PosAZ);
    public readonly Vector3 PosB => new(PosBX, PosBY, PosBZ);
    public readonly Vector3 VelDir => new(VelDirX, VelDirY, VelDirZ);
    public readonly Vector3 Tint => new(TintR, TintG, TintB);
    public readonly SparseFluidInjectorMode Mode => (SparseFluidInjectorMode)(ModeFlags & 0xFFu);
    public readonly int MinLod => (int)((ModeFlags >> 8) & 0x0Fu);
    public readonly int MaxLod => (int)((ModeFlags >> 12) & 0x0Fu);
    public readonly byte Priority => (byte)((ModeFlags >> 16) & 0xFFu);
    public readonly byte Flags => (byte)((ModeFlags >> 24) & 0xFFu);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint PackModeFlags(
        SparseFluidInjectorMode mode,
        int minLod = 0,
        int maxLod = 3,
        byte priority = 128,
        byte flags = 0)
    {
        var m = (uint)mode & 0xFFu;
        var mn = (uint)Math.Clamp(minLod, 0, SparseFluidConstants.LodCount - 1) & 0x0Fu;
        var mx = (uint)Math.Clamp(maxLod, (int)mn, SparseFluidConstants.LodCount - 1) & 0x0Fu;
        return m | (mn << 8) | (mx << 12) | ((uint)priority << 16) | ((uint)flags << 24);
    }

    public static SparseFluidInjectorGpu Create(
        SparseFluidInjectorMode mode,
        Vector3 posA,
        Vector3 posB,
        float radius,
        Vector3 velDir,
        float speed,
        float soot,
        float dust,
        float temp,
        float fuel,
        Vector3 dustTint,
        float coneParam = 0.5f,
        int minLod = 0,
        int maxLod = 3,
        byte priority = 128,
        byte flags = 0)
    {
        var dir = SafeNormalizeDirection(velDir);
        var safeRadius = (float.IsFinite(radius) && radius > 0f)
            ? Math.Clamp(radius, 0.15f, 256.0f)
            : 0f;
        return new SparseFluidInjectorGpu
        {
            PosAX = FiniteOrZero(posA.X),
            PosAY = FiniteOrZero(posA.Y),
            PosAZ = FiniteOrZero(posA.Z),
            Radius = safeRadius,
            PosBX = FiniteOrZero(posB.X),
            PosBY = FiniteOrZero(posB.Y),
            PosBZ = FiniteOrZero(posB.Z),
            ModeFlags = PackModeFlags(mode, minLod, maxLod, priority, flags),
            VelDirX = dir.X,
            VelDirY = dir.Y,
            VelDirZ = dir.Z,
            Speed = FiniteOrZero(speed),
            Soot = MathF.Max(0f, FiniteOrZero(soot)),
            Dust = MathF.Max(0f, FiniteOrZero(dust)),
            Temp = MathF.Max(0f, FiniteOrZero(temp)),
            Fuel = MathF.Max(0f, FiniteOrZero(fuel)),
            TintR = Math.Clamp(FiniteOrZero(dustTint.X), 0f, 1f),
            TintG = Math.Clamp(FiniteOrZero(dustTint.Y), 0f, 1f),
            TintB = Math.Clamp(FiniteOrZero(dustTint.Z), 0f, 1f),
            ConeParam = MathF.Max(0f, FiniteOrZero(coneParam)),
        };
    }

    private static float FiniteOrZero(float v) => float.IsFinite(v) ? v : 0f;

    private static Vector3 SafeNormalizeDirection(Vector3 v)
    {
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z))
        {
            return Vector3.Zero;
        }
        var maxComp = MathF.Max(MathF.Abs(v.X), MathF.Max(MathF.Abs(v.Y), MathF.Abs(v.Z)));
        if (maxComp <= 0f)
        {
            return Vector3.Zero;
        }
        var scaled = v / maxComp;
        var lenSq = scaled.LengthSquared();
        return (lenSq > 1e-12f && float.IsFinite(lenSq)) ? (scaled / MathF.Sqrt(lenSq)) : Vector3.Zero;
    }
}

/// <summary>
/// 64-byte (4 x float4/uint4) per-slot brick metadata table entry indexed by pool slot <c>[0 .. BrickCap - 1]</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct SparseFluidBrickMetaGpu
{
    public const int StrideBytes = 64;

    // 0: float4 WorldOriginAndVoxelSize
    public float WorldOriginX;
    public float WorldOriginY;
    public float WorldOriginZ;
    public float VoxelSize;

    // 16: int4 BrickCoordAndLod
    public int BrickX;
    public int BrickY;
    public int BrickZ;
    public uint Lod;

    // 32: uint4 AtlasOriginAndFlags (xyz in texels; w: bit0=solidDirty, bit1=newlyAllocated)
    public uint AtlasX;
    public uint AtlasY;
    public uint AtlasZ;
    public uint Flags;

    // 48: uint4 NeighborsAndTint (Neighbor01=-X|+X, Neighbor23=-Y|+Y, Neighbor45=-Z|+Z, w=RGBA8 dustTint)
    public uint Neighbor01;
    public uint Neighbor23;
    public uint Neighbor45;
    public uint PackedDustTint;

    public readonly ushort GetNeighbor(int dir) => dir switch
    {
        0 => (ushort)(Neighbor01 & 0xFFFFu),
        1 => (ushort)(Neighbor01 >> 16),
        2 => (ushort)(Neighbor23 & 0xFFFFu),
        3 => (ushort)(Neighbor23 >> 16),
        4 => (ushort)(Neighbor45 & 0xFFFFu),
        5 => (ushort)(Neighbor45 >> 16),
        _ => SparseFluidConstants.EmptyBrickSlotU16,
    };
}

/// <summary>
/// 8-byte per-slot GPU activity feedback written atomically by <c>FluidProject.cs.hlsl</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct SparseFluidActivityGpu
{
    public const int StrideBytes = 8;

    // lo16 = half16 maxDensity (soot + dust), hi16 = half16 maxTemp
    public uint PackedMaxDensityTemp;

    // bits 0..5 = -X,+X,-Y,+Y,-Z,+Z expand request; bit 6 = nonEmpty
    public uint BorderExpandMaskAndFlags;

    public readonly bool IsNonEmpty => (BorderExpandMaskAndFlags & SparseFluidConstants.ActivityNonEmpty) != 0u;
    public readonly uint BorderExpandMask => BorderExpandMaskAndFlags & 0x3Fu;

    public readonly float UnpackMaxDensity() =>
        (float)BitConverter.UInt16BitsToHalf((ushort)(PackedMaxDensityTemp & 0xFFFFu));

    public readonly float UnpackMaxTemp() =>
        (float)BitConverter.UInt16BitsToHalf((ushort)(PackedMaxDensityTemp >> 16));

    public static SparseFluidActivityGpu Pack(float maxDensity, float maxTemp, uint borderExpandMask, bool nonEmpty)
    {
        var dBits = BitConverter.HalfToUInt16Bits((Half)Math.Clamp(maxDensity, 0f, 65000f));
        var tBits = BitConverter.HalfToUInt16Bits((Half)Math.Clamp(maxTemp, 0f, 65000f));
        var flags = (borderExpandMask & 0x3Fu) | (nonEmpty ? SparseFluidConstants.ActivityNonEmpty : 0u);
        return new SparseFluidActivityGpu
        {
            PackedMaxDensityTemp = dBits | ((uint)tBits << 16),
            BorderExpandMaskAndFlags = flags,
        };
    }
}

/// <summary>
/// 16-byte sparse indirection texture patch applied by <c>FluidPatchIndirection.cs.hlsl</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct SparseFluidIndirectionPatchGpu
{
    public const int StrideBytes = 16;

    public int Tx;
    public int Ty;
    public int Tz;
    public uint LodAndSlot; // lo16 = slot (0..cap-1 or 0xFFFF), hi16 = lod (0..3)

    public readonly int Lod => (int)(LodAndSlot >> 16);
    public readonly ushort Slot => (ushort)(LodAndSlot & 0xFFFFu);

    public static SparseFluidIndirectionPatchGpu Create(int lod, int tx, int ty, int tz, ushort slot) =>
        new()
        {
            Tx = tx,
            Ty = ty,
            Tz = tz,
            LodAndSlot = ((uint)lod << 16) | slot,
        };
}

/// <summary>
/// 16-byte macro-mask patch applied by <c>FluidPatchIndirection.cs.hlsl</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct SparseFluidMacroPatchGpu
{
    public const int StrideBytes = 16;

    public int Mx;
    public int My;
    public int Mz;
    public uint Mask; // bits 0..3 = LOD 0..3 occupied

    public static SparseFluidMacroPatchGpu Create(int mx, int my, int mz, byte mask) =>
        new()
        {
            Mx = mx,
            My = my,
            Mz = mz,
            Mask = mask,
        };
}

/// <summary>
/// Optional DEM terrain heightfield configuration for <see cref="SparseFluidPass"/> solid voxelization.
/// </summary>
public readonly record struct SparseFluidDemConfig(
    BindlessSrv? BaseDemSrv,
    float DemMinY,
    float DemScaleSpan,
    float DemMapSize,
    float DemGridRes,
    float FallbackGroundY)
{
    public static SparseFluidDemConfig Disabled => new(null, 0f, 0f, 0f, 0f, -1e5f);

    public static SparseFluidDemConfig FromRawDem(
        BindlessSrv? baseDemSrv,
        float gridRes,
        float mapSizeM,
        float fallbackGroundY = -1e5f) =>
        new(baseDemSrv, 0f, 0f, mapSizeM, gridRes, fallbackGroundY);

    public static SparseFluidDemConfig FromNormalizedDem(
        BindlessSrv? baseDemSrv,
        float minY,
        float scaleSpan,
        float mapSizeM,
        float gridRes,
        float fallbackGroundY = -1e5f) =>
        new(baseDemSrv, minY, scaleSpan, mapSizeM, gridRes, fallbackGroundY);
}

/// <summary>
/// 16-byte-aligned 368-byte (23 x float4/int4/uint4) parameter buffer shared across all 10 fluid compute passes
/// and downstream volume/VPL readers. Offsets 0..351 match RtD <c>GpuFluidParamsUbo</c>; 352..367 carry Fensalir sampler + VPL config.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct SparseFluidParamsGpu
{
    public const int StrideBytes = 368;

    // 0: int4 WinMinLod0 (xyz = toroidal min brick coord, w = 0)
    public int WinMin0X, WinMin0Y, WinMin0Z, WinMin0Pad;
    // 16: int4 WinMinLod1
    public int WinMin1X, WinMin1Y, WinMin1Z, WinMin1Pad;
    // 32: int4 WinMinLod2
    public int WinMin2X, WinMin2Y, WinMin2Z, WinMin2Pad;
    // 48: int4 WinMinLod3 (always 0,0,0)
    public int WinMin3X, WinMin3Y, WinMin3Z, WinMin3Pad;

    // 64: int4 IndirDimLod0 (64, 32, 64, 0)
    public int IndirDim0X, IndirDim0Y, IndirDim0Z, IndirDim0Pad;
    // 80: int4 IndirDimLod1 (64, 32, 64, 0)
    public int IndirDim1X, IndirDim1Y, IndirDim1Z, IndirDim1Pad;
    // 96: int4 IndirDimLod2 (128, 32, 128, 0)
    public int IndirDim2X, IndirDim2Y, IndirDim2Z, IndirDim2Pad;
    // 112: int4 IndirDimLod3 (96, 16, 96, 0)
    public int IndirDim3X, IndirDim3Y, IndirDim3Z, IndirDim3Pad;

    // 128: float4 WorldOriginAndTime (xyz = (-1536, -16, -1536), w = elapsedSec)
    public float WorldOriginX, WorldOriginY, WorldOriginZ, ElapsedSec;

    // 144: float4 SimDtParams (x = simDt, y = invSimDt, z = vorticityEps, w = buoyancyScale)
    public float SimDt, InvSimDt, VorticityEps, BuoyancyScale;

    // 160: float4 AmbientWindAndDrag (xyz = wind m/s, w = coarseWindEntrainRate)
    public float WindX, WindY, WindZ, CoarseWindEntrainRate;

    // 176: float4 DecayCoolingParams (x = sootDecay, y = dustDecay, z = tempCool, w = fuelBurnRate)
    public float SootDecayRate, DustDecayRate, TempCoolRate, FuelBurnRate;

    // 192: float4 DemParams (x = demMinY, y = demScaleSpan, z = mapSize, w = demGridRes)
    public float DemMinY, DemScaleSpan, DemMapSize, DemGridRes;

    // 208: float4 DemFallbackAndJacobi (x = fallbackGroundY, y = jacobiWarmStart, z = raymarchStepScale, w = sunShadowSteps)
    public float FallbackGroundY, JacobiWarmStart, RaymarchStepScale, SunShadowSteps;

    // 224: float4 FlowCacheOriginVoxel (xyz = worldOrigin, w = voxelSize 3.0)
    public float FlowCacheOriginX, FlowCacheOriginY, FlowCacheOriginZ, FlowCacheVoxelSize;

    // 240: float4 FluidAabbMin (xyz, w = hasActiveFluid ? 1 : 0)
    public float FluidAabbMinX, FluidAabbMinY, FluidAabbMinZ, HasActiveFluid;

    // 256: float4 FluidAabbMax (xyz, w = 0)
    public float FluidAabbMaxX, FluidAabbMaxY, FluidAabbMaxZ, FluidAabbMaxPad;

    // 272: uint4 AtlasTexelDimsAndCap (x, y, z = texel dims, w = brickCap)
    public uint AtlasTexelX, AtlasTexelY, AtlasTexelZ, BrickCap;

    // 288: uint4 Counts0 (x = activeBricks, y = dirtySolidBricks, z = newClearBricks, w = injectorCount)
    public uint ActiveBrickCount, DirtySolidBrickCount, NewClearBrickCount, InjectorCount;

    // 304: uint4 Counts1 (x = solidObbCount, y = indirPatchCount, z = macroPatchCount, w = jacobiIterations)
    public uint SolidObbCount, IndirPatchCount, MacroPatchCount, JacobiIterations;

    // 320: uint4 MacroDimAndFrame (x = 96, y = 16, z = 96, w = frameIndex)
    public uint MacroDimX, MacroDimY, MacroDimZ, FrameIndex;

    // 336: float4 AtlasInvTexelDims (x = 1/ax, y = 1/ay, z = 1/az, w = 0)
    public float AtlasInvTexelX, AtlasInvTexelY, AtlasInvTexelZ, AtlasInvTexelPad;

    // 352: uint LinearClampSampler, float VplTempThreshold, float VplIntensityScale, uint MaxVpls
    public uint LinearClampSampler;
    public float VplTempThreshold;
    public float VplIntensityScale;
    public uint MaxVpls;

    public static Vector3 ComputeFlowCacheOrigin(Vector3 cameraPos)
    {
        var vox = SparseFluidConstants.FlowCacheVoxelSizeMeters;
        var ox = MathF.Floor((cameraPos.X - 96f) / vox) * vox;
        var oy = MathF.Floor((cameraPos.Y - 24f) / vox) * vox;
        var oz = MathF.Floor((cameraPos.Z - 96f) / vox) * vox;
        return new Vector3(ox, oy, oz);
    }

    public static SparseFluidParamsGpu Default(
        float simDt,
        float elapsedSec,
        Vector3? wind = null,
        SparseFluidDemConfig? dem = null,
        Vector3? flowCacheCameraPos = null,
        float vplTempThreshold = 0.35f,
        float vplIntensityScale = 1.8f,
        uint maxVpls = 256u)
    {
        var w = wind ?? Vector3.Zero;
        var d = dem ?? SparseFluidDemConfig.Disabled;
        var flowOrigin = ComputeFlowCacheOrigin(flowCacheCameraPos ?? Vector3.Zero);
        var safeDt = float.IsFinite(simDt) && simDt > 0f ? simDt : 0f;

        return new SparseFluidParamsGpu
        {
            ElapsedSec = float.IsFinite(elapsedSec) ? elapsedSec : 0f,
            SimDt = safeDt,
            InvSimDt = safeDt > 1e-5f ? (1f / safeDt) : 0f,
            VorticityEps = 6.2f,
            BuoyancyScale = 8.5f,
            WindX = w.X,
            WindY = w.Y,
            WindZ = w.Z,
            CoarseWindEntrainRate = 0.35f,
            SootDecayRate = 0.14f,
            DustDecayRate = 0.065f,
            TempCoolRate = 2.45f,
            FuelBurnRate = 2.20f,
            DemMinY = d.DemMinY,
            DemScaleSpan = d.DemScaleSpan,
            DemMapSize = d.DemMapSize,
            DemGridRes = d.BaseDemSrv is { IsValid: true } ? d.DemGridRes : 0f,
            FallbackGroundY = d.FallbackGroundY,
            JacobiWarmStart = 0.85f,
            FlowCacheOriginX = flowOrigin.X,
            FlowCacheOriginY = flowOrigin.Y,
            FlowCacheOriginZ = flowOrigin.Z,
            FlowCacheVoxelSize = SparseFluidConstants.FlowCacheVoxelSizeMeters,
            LinearClampSampler = BindlessSrv.InvalidIndex,
            VplTempThreshold = vplTempThreshold,
            VplIntensityScale = vplIntensityScale,
            MaxVpls = maxVpls,
        };
    }
}
