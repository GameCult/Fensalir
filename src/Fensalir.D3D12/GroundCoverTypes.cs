using System.Numerics;
using System.Runtime.InteropServices;

namespace Fensalir.D3D12;

/// <summary>
/// 32-byte GPU ground cover instance matching Rust to Dust <c>GroundCoverInstance</c> verbatim.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GroundCoverInstanceGpu
{
    /// <summary>xyz = worldPos, w = scale.</summary>
    public Vector4 PosScale;
    /// <summary>x = yawRad, y = biomeKind, z = rndSeed, w = terrainSunTerm.</summary>
    public Vector4 RotKindColor;
}

/// <summary>
/// Indirect draw command layout for <see cref="GroundCoverPass"/>.
/// Root constant slot 8 receives <see cref="BaseInstance"/> via
/// <c>IndirectArgumentType.Constant</c> because D3D12 <c>SV_InstanceID</c> starts at 0.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GroundCoverIndirectCmdGpu
{
    public uint BaseInstance;
    public uint VertexCountPerInstance;
    public uint InstanceCount;
    public uint StartVertexLocation;
    public uint StartInstanceLocation;
}

[StructLayout(LayoutKind.Sequential)]
public struct GroundCoverVertexGpu
{
    public Vector3 Position;
    public float Tip;
    public Vector3 Normal;
    public float CardPhase;
    public Vector2 Uv;
    public Vector2 Pad0;
}

[StructLayout(LayoutKind.Sequential)]
public struct GroundCoverFrameGpu
{
    public Matrix4x4 ViewProj;
    public Vector4 FrustumPlane0;
    public Vector4 FrustumPlane1;
    public Vector4 FrustumPlane2;
    public Vector4 FrustumPlane3;
    public Vector4 FrustumPlane4;
    public Vector4 FrustumPlane5;
    /// <summary>xyz = cameraPos, w = elapsedTime.</summary>
    public Vector4 CamPosTime;
    /// <summary>xyz = sunDir, w = sunEnergy.</summary>
    public Vector4 SunDirEnergy;
    /// <summary>rgb = sunColor, w = prevElapsedTime.</summary>
    public Vector4 SunColorPrevTime;
    /// <summary>x = demMinY, y = demScaleSpan, z = demGridRes, w = mapSize.</summary>
    public Vector4 DemParams;
    /// <summary>x = tileOriginX, y = tileOriginZ, z = tileSize, w = hasDeltaTex.</summary>
    public Vector4 DeltaTile0;
    /// <summary>x = innerSpan (384), y = texSize (388), z = gutterCenter (2.5), w = isSion.</summary>
    public Vector4 DeltaTexParams;
    /// <summary>x = innerMinY, y = innerMaxY, z = outerMinY, w = outerMaxY.</summary>
    public Vector4 MapHeightBounds;
    /// <summary>x = baseDemSrv, y = deltaHeightSrv, z = shadowDataSrv, w = hasBaseDem.</summary>
    public uint BaseDemSrv;
    public uint DeltaHeightSrv;
    public uint ShadowDataSrv;
    public uint HasBaseDem;
}

[StructLayout(LayoutKind.Sequential)]
public struct GroundCoverCullPushGpu
{
    /// <summary>x = snapOriginX, y = snapOriginZ, z = spacingM, w = minRadiusM.</summary>
    public Vector4 RingBounds;
    /// <summary>x = maxRadiusM, y = bladeScale, z = densityKeep, w = cullRadiusM.</summary>
    public Vector4 RingExtents;
    /// <summary>0 = reset, 1 = cull, 2 = clamp.</summary>
    public uint Stage;
    /// <summary>0 = Ring 1 (grass + scree), 1 = Ring 2 (shrubs), 2 = Ring 3 (far shrubs).</summary>
    public uint RingId;
    public uint GridSide;
    public uint Pad0;
}

public static class GroundCoverLayout
{
    public const uint Cmd0FirstInstance = 0u;
    public const uint Cmd0MaxInstances = 49152u;
    public const uint Cmd1FirstInstance = 49152u;
    public const uint Cmd1MaxInstances = 81920u;
    public const uint Cmd2FirstInstance = 131072u;
    public const uint Cmd2MaxInstances = 8192u;
    public const uint MaxVisibleInstances = 139264u;
}
