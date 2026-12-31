using System.Numerics;
using System.Runtime.InteropServices;

namespace Fensalir.D3D12;

/// <summary>
/// Stage index for <c>SkyVisibilityBake.cs.hlsl</c>, matching Rust to Dust <c>sky_visibility_bake.glsl</c>.
/// </summary>
public enum SkyVisibilityBakeStage : uint
{
    ScatterTile = 0,
    MaxMipDownsample = 1,
    HorizonBake = 2,
}

/// <summary>
/// World-space mapping parameters for <see cref="SkyVisibilityPass"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct SkyVisibilityMapInfo
{
    public readonly float OriginX;
    public readonly float OriginZ;
    public readonly float InvMapSize;
    public readonly float TexelSizeM;

    public SkyVisibilityMapInfo(float originX, float originZ, float mapSizeM, uint resolution)
    {
        OriginX = originX;
        OriginZ = originZ;
        InvMapSize = 1.0f / MathF.Max(mapSizeM, 1e-4f);
        TexelSizeM = mapSizeM / MathF.Max(resolution, 1u);
    }

    public static SkyVisibilityMapInfo Centered(float mapSizeM, uint resolution)
        => new(-mapSizeM * 0.5f, -mapSizeM * 0.5f, mapSizeM, resolution);

    public Vector4 ToVector4() => new(OriginX, OriginZ, InvMapSize, TexelSizeM);
}
