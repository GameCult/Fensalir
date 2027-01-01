using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;

namespace Fensalir.D3D12;

/// <summary>
/// Material class for GPU rigid-body debris, matching Rust to Dust
/// (<c>BuildingPbrLibrary</c>, <c>ArenaRenderer</c>, <c>fortress_breach_stone.gdshader</c>) linear PBR presets.
/// </summary>
public enum RigidDebrisKind : byte
{
    FortressStone = 0,
    Concrete = 1,
    Brick = 2,
    Steel = 3,
    Slate = 4,
    Timber = 5,
    Glass = 6,
    Rebar = 7,
}

/// <summary>
/// Bitfield flags and packing constants for <see cref="RigidDebrisStateGpu.Flags"/>
/// and <see cref="RigidDebrisSpawnGpu.KindAndFlags"/>.
/// </summary>
public static class RigidDebrisFlags
{
    public const uint Active = 1u << 0;
    public const uint Sleeping = 1u << 1;
    public const uint DisableFadeShrink = 1u << 2;

    public const int SleepFramesShift = 4;
    public const uint SleepFramesMask = 0xFu << SleepFramesShift;

    public const int KindShift = 8;
    public const uint KindMask = 0xFFu << KindShift;

    public const int SeedShift = 16;
    public const uint SeedMask = 0xFFFFu << SeedShift;

    public static uint PackKindAndFlags(RigidDebrisKind kind, uint seed = 1u, bool disableFadeShrink = false)
    {
        uint flags = disableFadeShrink ? DisableFadeShrink : 0u;
        flags |= ((uint)kind & 0xFFu) << KindShift;
        flags |= (seed & 0xFFFFu) << SeedShift;
        return flags;
    }
}

/// <summary>
/// 144-byte (9 x 16 B), 16-byte-aligned persistent GPU rigid debris state.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RigidDebrisStateGpu
{
    public Vector3 Position;
    public float Age;

    public Vector3 Velocity;
    public float MaxLife;

    public Quaternion Rotation;

    public Vector3 AngularVelocity;
    public uint Flags;

    public Vector3 PrevPosition;
    public float HeatGlow;

    public Quaternion PrevRotation;

    public Vector3 HalfExtents;
    public float PrevAge;

    public Vector3 Albedo;
    public float Metallic;

    public float Roughness;
    public float Scorch;
    public float Restitution;
    public float Friction;
}

/// <summary>
/// 64-byte (4 x 16 B) live world-space oriented bounding box collider for rigid debris deflection and sleep waking.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RigidDebrisObbColliderGpu
{
    public Vector3 Center;
    public float Restitution;

    public Quaternion Rotation;

    public Vector3 HalfExtents;
    public float Friction;

    public Vector3 Velocity;
    public uint Flags;

    public static RigidDebrisObbColliderGpu Create(
        Vector3 center,
        Vector3 halfExtents,
        Quaternion? rotation = null,
        Vector3? velocity = null,
        float restitution = 0.35f,
        float friction = 0.55f,
        uint flags = 0u)
    {
        var q = rotation ?? Quaternion.Identity;
        if (q.LengthSquared() > 1e-8f)
        {
            q = Quaternion.Normalize(q);
        }
        else
        {
            q = Quaternion.Identity;
        }

        return new RigidDebrisObbColliderGpu
        {
            Center = center,
            Restitution = restitution,
            Rotation = q,
            HalfExtents = Vector3.Max(halfExtents, new Vector3(1e-3f)),
            Friction = friction,
            Velocity = velocity ?? Vector3.Zero,
            Flags = flags,
        };
    }
}

/// <summary>
/// 112-byte (7 x 16 B) spawn request uploaded to <see cref="RigidDebrisPass"/>.
/// <see cref="PoolIndex"/> is populated by <see cref="RigidDebrisPass"/>'s ring allocator.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RigidDebrisSpawnGpu
{
    public Vector3 Position;
    public float MaxLife;

    public Vector3 Velocity;
    public float HeatGlow;

    public Quaternion Rotation;

    public Vector3 AngularVelocity;
    public uint PoolIndex;

    public Vector3 HalfExtents;
    public uint KindAndFlags;

    public Vector3 Albedo;
    public float Metallic;

    public float Roughness;
    public float Scorch;
    public float Restitution;
    public float Friction;

    public static void GetMaterialPreset(
        RigidDebrisKind kind,
        out Vector3 albedoLinear,
        out float roughness,
        out float metallic,
        out float restitution,
        out float friction)
    {
        switch (kind)
        {
            case RigidDebrisKind.FortressStone:
                albedoLinear = new Vector3(0.170f, 0.150f, 0.120f);
                roughness = 0.88f;
                metallic = 0.00f;
                restitution = 0.32f;
                friction = 0.62f;
                break;
            case RigidDebrisKind.Concrete:
                albedoLinear = new Vector3(0.260f, 0.250f, 0.250f);
                roughness = 0.85f;
                metallic = 0.03f;
                restitution = 0.32f;
                friction = 0.62f;
                break;
            case RigidDebrisKind.Brick:
                albedoLinear = new Vector3(0.360f, 0.140f, 0.080f);
                roughness = 0.86f;
                metallic = 0.01f;
                restitution = 0.32f;
                friction = 0.62f;
                break;
            case RigidDebrisKind.Steel:
                albedoLinear = new Vector3(0.220f, 0.240f, 0.270f);
                roughness = 0.52f;
                metallic = 0.68f;
                restitution = 0.38f;
                friction = 0.45f;
                break;
            case RigidDebrisKind.Slate:
                albedoLinear = new Vector3(0.055f, 0.068f, 0.082f);
                roughness = 0.80f;
                metallic = 0.00f;
                restitution = 0.32f;
                friction = 0.62f;
                break;
            case RigidDebrisKind.Timber:
                albedoLinear = new Vector3(0.240f, 0.190f, 0.140f);
                roughness = 0.78f;
                metallic = 0.01f;
                restitution = 0.35f;
                friction = 0.58f;
                break;
            case RigidDebrisKind.Glass:
                albedoLinear = new Vector3(0.065f, 0.087f, 0.111f);
                roughness = 0.12f;
                metallic = 0.12f;
                restitution = 0.18f;
                friction = 0.40f;
                break;
            case RigidDebrisKind.Rebar:
                albedoLinear = new Vector3(0.190f, 0.165f, 0.150f);
                roughness = 0.46f;
                metallic = 0.84f;
                restitution = 0.38f;
                friction = 0.45f;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown RigidDebrisKind.");
        }
    }

    public static RigidDebrisSpawnGpu CreateFromPreset(
        RigidDebrisKind kind,
        Vector3 pos,
        Vector3 halfExtents,
        Vector3 vel,
        Vector3 angVel,
        Quaternion? rot = null,
        float maxLife = 4.5f,
        float scorch = 0.25f,
        float heatGlow = 0f,
        uint seed = 1u,
        bool disableFadeShrink = false)
    {
        GetMaterialPreset(kind, out var albedo, out var roughness, out var metallic, out var restitution, out var friction);

        var q = rot ?? Quaternion.Identity;
        if (q.LengthSquared() > 1e-8f)
        {
            q = Quaternion.Normalize(q);
        }
        else
        {
            q = Quaternion.Identity;
        }

        return new RigidDebrisSpawnGpu
        {
            Position = pos,
            MaxLife = MathF.Max(0.01f, maxLife),
            Velocity = vel,
            HeatGlow = MathF.Max(0f, heatGlow),
            Rotation = q,
            AngularVelocity = angVel,
            PoolIndex = 0u,
            HalfExtents = Vector3.Max(halfExtents, new Vector3(1e-3f)),
            KindAndFlags = RigidDebrisFlags.PackKindAndFlags(kind, seed, disableFadeShrink),
            Albedo = albedo,
            Metallic = metallic,
            Roughness = roughness,
            Scorch = Math.Clamp(scorch, 0f, 1f),
            Restitution = restitution,
            Friction = friction,
        };
    }
}

/// <summary>
/// 16-byte D3D12 indirect draw arguments matching <c>D3D12_DRAW_ARGUMENTS</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RigidDebrisIndirectArgs
{
    public uint VertexCountPerInstance;
    public uint InstanceCount;
    public uint StartVertexLocation;
    public uint StartInstanceLocation;
}

/// <summary>
/// 128-byte (8 x 16 B) GPU compute step parameter block for <c>RigidDebrisStep.cs.hlsl</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RigidDebrisStepParamsGpu
{
    public float DeltaTime;
    public float TimeSeconds;
    public float Gravity;
    public float GroundY;

    public uint SpawnCount;
    public uint MaxDebris;
    public uint ColliderCount;
    public uint BaseDemSrv;

    public uint DeltaHeightSrv;
    public uint LinearClampSampler;
    public float LinearDrag;
    public float AngularDrag;

    /// <summary>x = demMinY, y = demScaleSpan (&lt;= 0 => raw float DEM), z = demGridRes, w = mapSize.</summary>
    public Vector4 DemInfo;

    /// <summary>x = tileOriginX, y = tileOriginZ, z = tileSize, w = innerSpan.</summary>
    public Vector4 DeltaTileOriginSizeInner;

    /// <summary>x = texSize, y = gutterCenter, z = heightMin, w = heightMax.</summary>
    public Vector4 DeltaTexGutterBounds;

    public float FadeDuration;
    public float SleepLinSpeed;
    public float SleepAngSpeed;
    public uint SleepFrameThreshold;

    public float GroundRestitutionScale;
    public float GroundFriction;
    public float DemNormalStep;
    public float BounceMinSpeed;
}

/// <summary>
/// Caller-friendly terrain DEM + optional delta-height tile configuration for <see cref="RigidDebrisPass.RecordStep"/>.
/// Uses nullable <see cref="BindlessSrv"/> so <c>default(RigidDebrisDemConfig)</c> safely resolves to
/// <see cref="BindlessSrv.InvalidIndex"/> rather than slot 0.
/// </summary>
public readonly struct RigidDebrisDemConfig
{
    public BindlessSrv? BaseDemSrv { get; init; }
    public BindlessSrv? DeltaHeightSrv { get; init; }
    public Vector4 DemInfo { get; init; }
    public Vector4 DeltaTileOriginSizeInner { get; init; }
    public Vector4 DeltaTexGutterBounds { get; init; }
    public float DemNormalStep { get; init; }

    public static RigidDebrisDemConfig Disabled => new()
    {
        BaseDemSrv = null,
        DeltaHeightSrv = null,
        DemInfo = Vector4.Zero,
        DeltaTileOriginSizeInner = Vector4.Zero,
        DeltaTexGutterBounds = new Vector4(0f, 0f, -1e4f, 1e4f),
        DemNormalStep = 0.5f,
    };

    public static RigidDebrisDemConfig FromRawDem(
        BindlessSrv baseDemSrv,
        float gridRes,
        float mapSizeM,
        float heightMin = -1e4f,
        float heightMax = 1e4f,
        float demNormalStep = 0.5f,
        BindlessSrv? deltaHeightSrv = null,
        Vector2 tileOriginXz = default,
        float tileSize = 192f,
        uint innerSpan = TerrainPass.DefaultInnerSpan,
        uint deltaTexSize = TerrainPass.DefaultDeltaTexSize,
        float gutterCenter = TerrainPass.DefaultGutterCenter) =>
        new()
        {
            BaseDemSrv = baseDemSrv,
            DeltaHeightSrv = deltaHeightSrv,
            DemInfo = new Vector4(0f, 0f, gridRes, mapSizeM),
            DeltaTileOriginSizeInner = new Vector4(tileOriginXz.X, tileOriginXz.Y, tileSize, innerSpan),
            DeltaTexGutterBounds = new Vector4(deltaTexSize, gutterCenter, heightMin, heightMax),
            DemNormalStep = demNormalStep,
        };

    public static RigidDebrisDemConfig FromTerrainPass(
        BindlessSrv baseDemSrv,
        Vector4 demInfo,
        Vector2 tileOriginXz,
        float tileSize,
        TerrainPass terrainPass,
        float heightMin = -1e4f,
        float heightMax = 1e4f,
        uint innerSpan = TerrainPass.DefaultInnerSpan,
        float gutterCenter = TerrainPass.DefaultGutterCenter,
        float demNormalStep = 0.5f)
    {
        ArgumentNullException.ThrowIfNull(terrainPass);
        return new RigidDebrisDemConfig
        {
            BaseDemSrv = baseDemSrv,
            DeltaHeightSrv = terrainPass.DeltaHeightSrv,
            DemInfo = demInfo,
            DeltaTileOriginSizeInner = new Vector4(tileOriginXz.X, tileOriginXz.Y, tileSize, innerSpan),
            DeltaTexGutterBounds = new Vector4(terrainPass.DeltaTexSize, gutterCenter, heightMin, heightMax),
            DemNormalStep = demNormalStep,
        };
    }
}
