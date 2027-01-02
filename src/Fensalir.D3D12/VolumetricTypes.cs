using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;

namespace Fensalir.D3D12;

/// <summary>
/// Behavior flags for <see cref="HeightFogParamsGpu"/>.
/// </summary>
[Flags]
public enum HeightFogFlags : uint
{
    None = 0u,
    NebulaEmissive = 1u << 0,
    FlowDisplaceY = 1u << 1,
}

/// <summary>
/// Analytic height fog + Aetheria nebula medium parameters (176 bytes, 16-byte aligned).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct HeightFogParamsGpu
{
    public float Density;
    public float BaseY;
    public float HeightFalloff;
    public float MaxDistance;

    public Vector3 Albedo;
    public float PhaseG;

    public float ExtinctionScale;
    public float FillDensity;
    public float FillDistance;
    public float FillExponent;

    public float FillOffset;
    public float PatchDensity;
    public float FloorOffset;
    public float FloorBlend;

    public float PatchBlend;
    public float Luminance;
    public float Extinction;
    public float TintLodExponent;

    public float SafetyDistance;
    public float NoiseScale;
    public float NoiseExponent;
    public float NoiseAmplitude;

    public float NoiseSlopeExponent;
    public float NoiseTime;
    public float FlowCycle;
    public float FlowPeriod;

    public float FlowScale;
    public float FlowAmplitude;
    public float FlowScroll;
    public uint Enabled;

    public Vector4 GridTransform; // scaleX, scaleZ, offsetX, offsetZ

    public uint SurfaceHeightSrv;
    public uint PatchSrv;
    public uint PatchHeightSrv;
    public uint TintSrv;

    public uint Flags;
    public float FlowScrollY;
    public float NoiseSpeed;
    public float NebulaSunScatterScale;

    public static HeightFogParamsGpu None => new()
    {
        Albedo = Vector3.One,
        ExtinctionScale = 1.0f,
        MaxDistance = 0f,
        Enabled = 0u,
        GridTransform = new Vector4(1f, 1f, 0f, 0f),
        SurfaceHeightSrv = BindlessSrv.InvalidIndex,
        PatchSrv = BindlessSrv.InvalidIndex,
        PatchHeightSrv = BindlessSrv.InvalidIndex,
        TintSrv = BindlessSrv.InvalidIndex,
        Flags = 0u,
        FlowScrollY = 0f,
        NoiseSpeed = 0f,
        NebulaSunScatterScale = 0f,
    };

    public static HeightFogParamsGpu FromValleyFog(
        float density = 0.015f,
        float baseY = 0.0f,
        float heightFalloff = 0.14f,
        float maxDistance = 1200.0f,
        Vector3? albedo = null,
        float phaseG = 0.55f,
        float extinctionScale = 1.0f,
        float noiseScale = 0.035f,
        float noiseAmplitude = 0.45f,
        float noiseTime = 0.0f) => new()
    {
        Density = density,
        BaseY = baseY,
        HeightFalloff = heightFalloff,
        MaxDistance = maxDistance,
        Albedo = albedo ?? new Vector3(0.78f, 0.84f, 0.94f),
        PhaseG = phaseG,
        ExtinctionScale = extinctionScale,
        FillDensity = 0f,
        FillDistance = 0f,
        FillExponent = 1f,
        FillOffset = 0f,
        PatchDensity = 0f,
        FloorOffset = 0f,
        FloorBlend = 1f,
        PatchBlend = 1f,
        Luminance = 1f,
        Extinction = 1f,
        TintLodExponent = 1f,
        SafetyDistance = 0f,
        NoiseScale = noiseScale,
        NoiseExponent = 1.3f,
        NoiseAmplitude = noiseAmplitude,
        NoiseSlopeExponent = 1.0f,
        NoiseTime = noiseTime,
        FlowCycle = 6.0f,
        FlowPeriod = 12.0f,
        FlowScale = 0.06f,
        FlowAmplitude = 0.35f,
        FlowScroll = 0.12f,
        Enabled = 1u,
        GridTransform = new Vector4(1f, 1f, 0f, 0f),
        SurfaceHeightSrv = BindlessSrv.InvalidIndex,
        PatchSrv = BindlessSrv.InvalidIndex,
        PatchHeightSrv = BindlessSrv.InvalidIndex,
        TintSrv = BindlessSrv.InvalidIndex,
        Flags = 0u,
        FlowScrollY = 0f,
        NoiseSpeed = 0f,
        NebulaSunScatterScale = 1.0f,
    };

    /// <summary>
    /// Builds an Aetheria volumetric nebula <see cref="HeightFogParamsGpu"/> descriptor.
    /// </summary>
    /// <remarks>
    /// When <see cref="HeightFogFlags.FlowDisplaceY"/> is set in <paramref name="flags"/>,
    /// both <paramref name="noiseScale"/> (Aetheria default <c>414.2167f</c>) and
    /// <paramref name="flowScale"/> (Aetheria default <c>200.0f</c>) are interpreted as world-space
    /// wavelengths in meters rather than inverse frequency multipliers.
    /// Optional bindless SRV indices default to <see cref="BindlessSrv.InvalidIndex"/> when omitted or null
    /// so unbound descriptors never alias slot 0.
    /// </remarks>
    public static HeightFogParamsGpu FromNebula(
        float fillDensity,
        float fillDistance,
        float fillExponent,
        float fillOffset,
        float patchDensity,
        float floorOffset,
        float floorBlend,
        float patchBlend,
        float luminance,
        float extinction,
        float tintLodExponent,
        float safetyDistance,
        float baseY = 0f,
        float heightFalloff = 0.12f,
        float maxDistance = 4000f,
        Vector3? albedo = null,
        float phaseG = 0.45f,
        float noiseScale = 414.2167f,
        float noiseExponent = 1.4f,
        float noiseAmplitude = 0.6f,
        float noiseSlopeExponent = 1.0f,
        float noiseTime = 0f,
        float flowCycle = 8f,
        float flowPeriod = 16f,
        float flowScale = 200.0f,
        float flowAmplitude = 0.4f,
        float flowScroll = 0.1f,
        Vector4? gridTransform = null,
        uint? surfaceHeightSrv = null,
        uint? patchSrv = null,
        uint? patchHeightSrv = null,
        uint? tintSrv = null,
        uint flags = (uint)(HeightFogFlags.NebulaEmissive | HeightFogFlags.FlowDisplaceY),
        float flowScrollY = 0f,
        float noiseSpeed = 0.0025f,
        float nebulaSunScatterScale = 0f) => new()
    {
        Density = 0.0f,
        BaseY = baseY,
        HeightFalloff = heightFalloff,
        MaxDistance = maxDistance,
        Albedo = albedo ?? new Vector3(0.75f, 0.80f, 0.92f),
        PhaseG = phaseG,
        ExtinctionScale = 1.0f,
        FillDensity = fillDensity,
        FillDistance = fillDistance,
        FillExponent = fillExponent,
        FillOffset = fillOffset,
        PatchDensity = patchDensity,
        FloorOffset = floorOffset,
        FloorBlend = floorBlend,
        PatchBlend = patchBlend,
        Luminance = luminance,
        Extinction = extinction,
        TintLodExponent = tintLodExponent,
        SafetyDistance = safetyDistance,
        NoiseScale = noiseScale,
        NoiseExponent = noiseExponent,
        NoiseAmplitude = noiseAmplitude,
        NoiseSlopeExponent = noiseSlopeExponent,
        NoiseTime = noiseTime,
        FlowCycle = flowCycle,
        FlowPeriod = flowPeriod,
        FlowScale = flowScale,
        FlowAmplitude = flowAmplitude,
        FlowScroll = flowScroll,
        Enabled = 1u,
        GridTransform = gridTransform ?? new Vector4(1f, 1f, 0f, 0f),
        SurfaceHeightSrv = surfaceHeightSrv ?? BindlessSrv.InvalidIndex,
        PatchSrv = patchSrv ?? BindlessSrv.InvalidIndex,
        PatchHeightSrv = patchHeightSrv ?? BindlessSrv.InvalidIndex,
        TintSrv = tintSrv ?? BindlessSrv.InvalidIndex,
        Flags = flags,
        FlowScrollY = flowScrollY,
        NoiseSpeed = noiseSpeed,
        NebulaSunScatterScale = nebulaSunScatterScale,
    };
}

/// <summary>
/// Nubis spherical-shell cloud + cirrus parameters (80 bytes, 16-byte aligned).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CloudParamsGpu
{
    public float Cover;
    public float LowCover;
    public float HighCover;
    public float CloudType;

    public float PrecipAbs;
    public float BaseAltM;
    public float SlabHeightM;
    public float CirrusAltM;

    public Vector2 WindXZ;
    public float ElapsedTime;
    public float DensityScale;

    public float PlanetRadiusM;
    public float ObserverAltM;
    public uint Enabled;
    public uint Pad0;

    public uint ShapeNoiseSrv;
    public uint DetailNoiseSrv;
    public uint WeatherMapSrv;
    public uint Pad1;

    public static CloudParamsGpu None => new()
    {
        PlanetRadiusM = 6_360_000f,
        ObserverAltM = 490f,
        Enabled = 0u,
        ShapeNoiseSrv = BindlessSrv.Invalid.Index,
        DetailNoiseSrv = BindlessSrv.Invalid.Index,
        WeatherMapSrv = BindlessSrv.Invalid.Index,
    };

    public static CloudParamsGpu Cumulus(
        float cover = 0.52f,
        float lowCover = 0.65f,
        float highCover = 0.25f,
        float cloudType = 0.55f,
        float precipAbs = 0.15f,
        float baseAltM = 1_600f,
        float slabHeightM = 2_400f,
        float cirrusAltM = 8_500f,
        Vector2? windXZ = null,
        float elapsedTime = 0f,
        float densityScale = 0.012f,
        float planetRadiusM = 6_360_000f,
        float observerAltM = 490f) => new()
    {
        Cover = cover,
        LowCover = lowCover,
        HighCover = highCover,
        CloudType = cloudType,
        PrecipAbs = precipAbs,
        BaseAltM = baseAltM,
        SlabHeightM = slabHeightM,
        CirrusAltM = cirrusAltM,
        WindXZ = windXZ ?? new Vector2(18f, 6f),
        ElapsedTime = elapsedTime,
        DensityScale = densityScale,
        PlanetRadiusM = planetRadiusM,
        ObserverAltM = observerAltM,
        Enabled = 1u,
        ShapeNoiseSrv = BindlessSrv.Invalid.Index,
        DetailNoiseSrv = BindlessSrv.Invalid.Index,
        WeatherMapSrv = BindlessSrv.Invalid.Index,
    };
}

public enum VolumetricEmitterType : uint
{
    Smoke = 0,
    Fireball = 1,
    RetroPlume = 2,
    PlasmaBurst = 3,
    ThermalPool = 4,
    Dust = 5,
    Flame = 6,
}

/// <summary>
/// Sparse brickmap emitter capsule (64 bytes exact, matching RtD stride).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct VolumetricEmitterGpu
{
    public Vector3 PosA;
    public float RadiusA;

    public Vector3 PosB;
    public float TempK;

    public float Density;
    public float RadiusB;
    public float PhaseG;
    public uint TypeAndFlags;

    public Vector3 Tint;
    public float EmissiveBoost;

    public static VolumetricEmitterGpu CreateSmoke(
        Vector3 posA,
        Vector3 posB,
        float radiusA,
        float radiusB,
        float density = 1.2f,
        Vector3? tint = null,
        float phaseG = 0.45f) => new()
    {
        PosA = posA,
        RadiusA = radiusA,
        PosB = posB,
        TempK = 350f,
        Density = density,
        RadiusB = radiusB,
        PhaseG = phaseG,
        TypeAndFlags = (uint)VolumetricEmitterType.Smoke,
        Tint = tint ?? new Vector3(0.42f, 0.40f, 0.39f),
        EmissiveBoost = 0f,
    };

    public static VolumetricEmitterGpu CreateFireball(
        Vector3 center,
        float radius,
        float tempK = 2600f,
        float density = 2.2f,
        float emissiveBoost = 6.0f,
        Vector3? tint = null,
        float phaseG = 0.3f) => new()
    {
        PosA = center,
        RadiusA = radius,
        PosB = center + new Vector3(0f, radius * 0.45f, 0f),
        TempK = tempK,
        Density = density,
        RadiusB = radius * 0.72f,
        PhaseG = phaseG,
        TypeAndFlags = (uint)VolumetricEmitterType.Fireball,
        Tint = tint ?? new Vector3(0.95f, 0.55f, 0.25f),
        EmissiveBoost = emissiveBoost,
    };

    public static VolumetricEmitterGpu CreateRetroPlume(
        Vector3 nozzlePos,
        Vector3 endPos,
        float nozzleRadius,
        float endRadius,
        float tempK = 2900f,
        float density = 1.8f,
        float emissiveBoost = 8.0f,
        Vector3? tint = null,
        float phaseG = 0.5f) => new()
    {
        PosA = nozzlePos,
        RadiusA = nozzleRadius,
        PosB = endPos,
        TempK = tempK,
        Density = density,
        RadiusB = endRadius,
        PhaseG = phaseG,
        TypeAndFlags = (uint)VolumetricEmitterType.RetroPlume,
        Tint = tint ?? new Vector3(0.90f, 0.72f, 0.52f),
        EmissiveBoost = emissiveBoost,
    };

    public static VolumetricEmitterGpu CreatePlasmaBurst(
        Vector3 center,
        float radius,
        float tempK = 6500f,
        float density = 1.4f,
        float emissiveBoost = 10.0f,
        Vector3? tint = null,
        float phaseG = 0.2f) => new()
    {
        PosA = center,
        RadiusA = radius,
        PosB = center,
        TempK = tempK,
        Density = density,
        RadiusB = radius,
        PhaseG = phaseG,
        TypeAndFlags = (uint)VolumetricEmitterType.PlasmaBurst,
        Tint = tint ?? new Vector3(0.45f, 0.78f, 1.0f),
        EmissiveBoost = emissiveBoost,
    };

    public static VolumetricEmitterGpu CreateThermalPool(
        Vector3 posA,
        Vector3 posB,
        float radius,
        float tempK = 1900f,
        float density = 1.6f,
        float emissiveBoost = 4.5f,
        Vector3? tint = null,
        float phaseG = 0.35f) => new()
    {
        PosA = posA,
        RadiusA = radius,
        PosB = posB,
        TempK = tempK,
        Density = density,
        RadiusB = radius,
        PhaseG = phaseG,
        TypeAndFlags = (uint)VolumetricEmitterType.ThermalPool,
        Tint = tint ?? new Vector3(0.85f, 0.38f, 0.14f),
        EmissiveBoost = emissiveBoost,
    };

    public static VolumetricEmitterGpu CreateDust(
        Vector3 posA,
        Vector3 posB,
        float radiusA,
        float radiusB,
        float density = 0.65f,
        Vector3? tint = null,
        float phaseG = 0.62f) => new()
    {
        PosA = posA,
        RadiusA = radiusA,
        PosB = posB,
        TempK = 300f,
        Density = density,
        RadiusB = radiusB,
        PhaseG = phaseG,
        TypeAndFlags = (uint)VolumetricEmitterType.Dust,
        Tint = tint ?? new Vector3(0.76f, 0.64f, 0.48f),
        EmissiveBoost = 0f,
    };

    public static VolumetricEmitterGpu CreateBrazierFlame(
        Vector3 basePos,
        Vector3 tipPos,
        float baseRadius = 0.34f,
        float tipRadius = 0.14f,
        float tempK = 2600f,
        float density = 1.35f,
        float emissiveBoost = 8.0f,
        Vector3? tint = null,
        float phaseG = 0.25f) => new()
    {
        PosA = basePos,
        RadiusA = baseRadius,
        PosB = tipPos,
        TempK = tempK,
        Density = density,
        RadiusB = tipRadius,
        PhaseG = phaseG,
        TypeAndFlags = (uint)VolumetricEmitterType.Flame,
        Tint = tint ?? new Vector3(1.0f, 0.55f, 0.06f),
        EmissiveBoost = emissiveBoost,
    };
}

/// <summary>
/// Configuration for the 3-cascade nested 32x16x32 sparse brickmap volume
/// (L0 fine, L1 mid, L2 far) sharing a single 512-slot 8^3 physical brick atlas
/// (6^3 interior + 1-voxel apron inside a 64^3 atlas) plus a 32x16x32 coarse fallback
/// covering the full L2 span unconditionally.
/// </summary>
public readonly record struct VolumetricBrickmapConfig(
    Vector3 Origin,
    float BrickWorldSize,
    bool SnapToCamera = true,
    float L0BrickSizeOverride = 0f,
    float L2BrickSizeOverride = 0f)
{
    public const int CascadeCount = 3;
    public const uint GridX = 32;
    public const uint GridY = 16;
    public const uint GridZ = 32;
    public const uint MaxBricks = 512;
    public const uint BrickPhysicalSize = 8;
    public const uint BrickInteriorSize = 6;
    public const uint AtlasDim = 64;
    public const uint EmptyBrick = 0xFFFFFFFFu;
    public const uint CoarseLodSentinel = 0xFFFFFFFEu;

    public const float DefaultL0BrickSize = 0.5f;
    public const float DefaultL1BrickSize = 1.5f;
    public const float DefaultL2BrickSize = 8.0f;

    /// <summary>
    /// Backward-compatible constructor mapping L1 = <paramref name="brickWorldSize"/>,
    /// L0 = <paramref name="brickWorldSize"/> * 0.25f, and L2 = <paramref name="brickWorldSize"/> * 4.0f
    /// anchored deterministically on the same volume center (<see cref="SnapToCamera"/> = false).
    /// </summary>
    public VolumetricBrickmapConfig(Vector3 origin, float brickWorldSize)
        : this(origin, brickWorldSize, SnapToCamera: false)
    {
    }

    public float L0BrickSize => L0BrickSizeOverride > 0f ? L0BrickSizeOverride : BrickWorldSize * 0.25f;
    public float L1BrickSize => BrickWorldSize;
    public float L2BrickSize => L2BrickSizeOverride > 0f ? L2BrickSizeOverride : BrickWorldSize * 4.0f;

    public float GetCascadeBrickSize(int cascade) => cascade switch
    {
        0 => L0BrickSize,
        1 => L1BrickSize,
        2 => L2BrickSize,
        _ => throw new ArgumentOutOfRangeException(nameof(cascade), cascade, "Cascade must be 0, 1, or 2."),
    };

    public Vector3 Center => Origin + new Vector3(
        GridX * 0.5f * BrickWorldSize,
        GridY * 0.5f * BrickWorldSize,
        GridZ * 0.5f * BrickWorldSize);

    public Vector4 GetCascadeOriginSize(int cascade, Vector3? cameraPos = null)
    {
        var brickSize = GetCascadeBrickSize(cascade);
        var halfSpan = new Vector3(
            GridX * 0.5f * brickSize,
            GridY * 0.5f * brickSize,
            GridZ * 0.5f * brickSize);

        Vector3 center;
        if (SnapToCamera && cameraPos.HasValue)
        {
            var c = cameraPos.Value;
            if (!float.IsFinite(c.X) || !float.IsFinite(c.Y) || !float.IsFinite(c.Z))
            {
                c = Vector3.Zero;
            }
            center = new Vector3(
                MathF.Floor(c.X / brickSize + 0.5f) * brickSize,
                MathF.Floor(c.Y / brickSize + 0.5f) * brickSize,
                MathF.Floor(c.Z / brickSize + 0.5f) * brickSize);
            if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z))
            {
                center = Vector3.Zero;
            }
        }
        else
        {
            center = Center;
        }

        var origin = center - halfSpan;
        return new Vector4(origin, brickSize);
    }

    public static VolumetricBrickmapConfig Default => new(
        new Vector3(-32f, -4f, -32f),
        DefaultL1BrickSize,
        SnapToCamera: true,
        L0BrickSizeOverride: DefaultL0BrickSize,
        L2BrickSizeOverride: DefaultL2BrickSize);
}

/// <summary>
/// Resolution scale for the unified per-pixel volumetric raymarcher.
/// </summary>
public enum VolumetricMarchScale
{
    Full = 1,
    Half = 2,
}

/// <summary>
/// Per-frame GPU parameter block shared by BrickmapInject, VolumetricMarch, and VolumetricResolve.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct VolumetricFrameParamsGpu
{
    public HeightFogParamsGpu HeightFog;
    public CloudParamsGpu Clouds;
    public AtmosphereParamsGpu Atmosphere;

    public Vector4 CascadeOriginSize0;
    public Vector4 CascadeOriginSize1;
    public Vector4 CascadeOriginSize2;

    public uint IndirectionSrv0;
    public uint IndirectionSrv1;
    public uint IndirectionSrv2;
    public uint BrickEnabled;

    public uint IndirectionUav0;
    public uint IndirectionUav1;
    public uint IndirectionUav2;
    public uint BrickAllocUav;

    public uint BrickDensitySrv;
    public uint BrickColorSrv;
    public uint BrickDensityUav;
    public uint BrickColorUav;

    public uint CoarseDensitySrv;
    public uint CoarseColorSrv;
    public uint CoarseDensityUav;
    public uint CoarseColorUav;

    public uint MarchWidth;
    public uint MarchHeight;
    public uint MarchScale;
    public uint WrapSamplerIdx;

    public float ZNear;
    public float ZFar;
    public uint BlueNoiseSrv;
    public uint MarchResultUav;

    public uint MarchResultSrv;
    public uint MarchDepthUav;
    public uint MarchDepthSrv;
    public uint DepthSrv;

    public uint LightCount;
    public uint ViewportWidth;
    public uint ViewportHeight;
    public uint FrameIndex;

    public uint ClampSamplerIdx;
    public uint EmitterCount;
    public uint BrickAllocListUav;
    public uint BrickIndirectArgsUav;

    public Vector3 SunDir;
    public float SunIntensity;

    public Vector3 SunColor;
    public float TimeSeconds;

    public Vector4 ActiveBoundsMin;
    public Vector4 ActiveBoundsMax;

    public uint BrickAllocSrv;
    public uint MarchHistorySrv;
    public uint MarchHistoryUav;
    public uint PrevMarchDepthSrv;

    public uint HasMarchHistory;
    public uint ResolvedMarchSrv;
    public uint ShadowDataSrv;
    public uint LightBufferSrv;

    public uint FluidScatterSrv;
    public uint FluidSpanSrv;
    public uint FluidPad0;
    public uint FluidPad1;

    public VolumetricFrameParamsGpu()
    {
        FluidScatterSrv = BindlessSrv.InvalidIndex;
        FluidSpanSrv = BindlessSrv.InvalidIndex;
        FluidPad0 = BindlessSrv.InvalidIndex;
        FluidPad1 = BindlessSrv.InvalidIndex;
    }
}
