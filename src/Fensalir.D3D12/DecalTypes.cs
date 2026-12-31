using System.Numerics;
using System.Runtime.InteropServices;

namespace Fensalir.D3D12;

/// <summary>
/// 80-byte, 16-byte-aligned GPU instance record for <see cref="DecalPass"/>.
/// Matches Rust to Dust <c>decal_pom.gdshader</c> <c>INSTANCE_CUSTOM</c> layout.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DecalInstanceGpu
{
    /// <summary>Row-major local-to-world transform of the unit XY quad (facing +Z).</summary>
    public Matrix4x4 World;

    /// <summary>
    /// x = tile index (0..15 in 4x4 atlas),
    /// y = heat glow (0..1 incandescent rim/core emission on armor hits),
    /// z = opacity (0..1),
    /// w = depth scale (default 0.06 when &lt;= 0.0001).
    /// </summary>
    public Vector4 Custom;

    public static DecalInstanceGpu Create(
        Matrix4x4 world,
        int tileIndex,
        float heatGlow = 0f,
        float opacity = 1f,
        float depthScale = 0.06f)
    {
        return new DecalInstanceGpu
        {
            World = world,
            Custom = new Vector4(tileIndex, heatGlow, opacity, depthScale),
        };
    }
}
