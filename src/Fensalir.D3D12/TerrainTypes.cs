using System.Numerics;
using System.Runtime.InteropServices;

namespace Fensalir.D3D12;

/// <summary>
/// Terrain brush kind matching Rust to Dust <c>terrain_tile_bake.glsl</c>.
/// </summary>
public enum TerrainBrushKind
{
    DuneRidge = 0,
    Mesa = 1,
    SalvagePad = 2,
    Road = 3,
    Crater = 4,
    Track = 5,
    Scorch = 6,
    Rubble = 7,
    GradedTrack = 8,
    Ramp = 9,
}

/// <summary>
/// 48-byte GPU terrain brush descriptor matching Rust to Dust <c>GpuBrush</c> verbatim.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TerrainBrushGpu
{
    /// <summary>x = centerX, y = centerZ, z = cos(rot), w = sin(rot).</summary>
    public Vector4 PosRot;
    /// <summary>x = invRx, y = invRz, z = heightDelta, w = maxRadiusSq.</summary>
    public Vector4 RadDelta;
    /// <summary>x = albedoR, y = albedoG, z = albedoB, w = float(kind) (+ optional grade frac for 8/9).</summary>
    public Vector4 MatColor;

    public static TerrainBrushGpu CreateEllipse(
        float x,
        float z,
        float radiusX,
        float radiusZ,
        float rotationRad,
        float heightDelta,
        Vector3 albedoLinear,
        TerrainBrushKind kind)
    {
        var rx = MathF.Max(0.05f, radiusX);
        var rz = MathF.Max(0.05f, radiusZ);
        var maxR = (kind is TerrainBrushKind.GradedTrack or TerrainBrushKind.Ramp)
            ? rx + rz
            : MathF.Max(rx, rz);
        return new TerrainBrushGpu
        {
            PosRot = new Vector4(x, z, MathF.Cos(rotationRad), MathF.Sin(rotationRad)),
            RadDelta = new Vector4(1.0f / rx, 1.0f / rz, heightDelta, maxR * maxR),
            MatColor = new Vector4(albedoLinear.X, albedoLinear.Y, albedoLinear.Z, (float)kind),
        };
    }

    public static TerrainBrushGpu CreateCrater(float x, float z, float radius, float depthMeters, Vector3? albedoLinear = null)
    {
        var depth = -MathF.Abs(depthMeters);
        var col = albedoLinear ?? new Vector3(0.14f, 0.12f, 0.10f);
        return CreateEllipse(x, z, radius, radius, 0f, depth, col, TerrainBrushKind.Crater);
    }

    public static TerrainBrushGpu CreateScorch(float x, float z, float radius, Vector3? albedoLinear = null)
    {
        var col = albedoLinear ?? new Vector3(0.035f, 0.032f, 0.028f);
        return CreateEllipse(x, z, radius, radius, 0f, 0f, col, TerrainBrushKind.Scorch);
    }

    public static TerrainBrushGpu CreateRubble(float x, float z, float radius, float moundHeight, Vector3? albedoLinear = null)
    {
        var col = albedoLinear ?? new Vector3(0.28f, 0.25f, 0.21f);
        return CreateEllipse(x, z, radius, radius, 0f, moundHeight, col, TerrainBrushKind.Rubble);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct TerrainTileBakeParamsGpu
{
    /// <summary>x = tileMinX, y = tileMinZ, z = tileSize (192), w = innerSpan (384).</summary>
    public Vector4 TileOriginAndSpan;
    /// <summary>rgb = clearAlbedo, w = gutterStart (2.0).</summary>
    public Vector4 BaseColorAndGutter;
    /// <summary>x = demMinY, y = demScaleSpan, z = mapSize (3072), w = demGridRes.</summary>
    public Vector4 DemInfo;
    /// <summary>x = brushStart, y = brushCount, z = texSize (388), w = isSion.</summary>
    public uint BrushStart;
    public uint BrushCount;
    public uint TexSize;
    public uint IsSion;
}

[StructLayout(LayoutKind.Sequential)]
public struct TerrainLeadrBakeParamsGpu
{
    /// <summary>x = demMinY, y = demScaleSpan (0 => raw float DEM), z = domainSizeM, w = demGridRes.</summary>
    public Vector4 DemInfo;
    public uint DstW;
    public uint DstH;
    public uint SrcW;
    public uint SrcH;
    /// <summary>0 = BakeBaseFromDem, 1 = DownsampleMip.</summary>
    public uint Stage;
    public uint SubSamples;
    public uint IsOuterAlps;
    public uint Reserved;
}

[StructLayout(LayoutKind.Sequential)]
public struct TerrainVertexGpu
{
    /// <summary>UV in [0, 1] across the CDLOD patch grid.</summary>
    public Vector2 Uv;
}

[StructLayout(LayoutKind.Sequential)]
public struct TerrainSurfaceParamsGpu
{
    /// <summary>x = tileOriginX, y = tileOriginZ, z = tileSize, w = innerSpan (384).</summary>
    public Vector4 TileOriginSizeInner;
    /// <summary>x = leafOriginX, y = leafOriginZ, z = leafSize, w = leafQuads.</summary>
    public Vector4 LeafOriginSizeQuads;
    /// <summary>(-X, +X, -Z, +Z) neighbor quad counts for 2:1 edge snapping.</summary>
    public Vector4 NeighborQuads;
    /// <summary>x = morphStart, y = morphInvRange, z = texSize (388), w = gutterCenter (2.5).</summary>
    public Vector4 MorphTexGutter;
    /// <summary>x = demMinY, y = demScaleSpan, z = mapSize, w = demGridRes.</summary>
    public Vector4 DemInfo;
    /// <summary>x = heightMin, y = heightMax, z = hasDelta, w = hasLeadr.</summary>
    public Vector4 BoundsAndFlags;
    /// <summary>x = isSion, y = baseDemSrv, z = deltaHeightSrv, w = deltaAlbedoSrv.</summary>
    public uint IsSion;
    public uint BaseDemSrv;
    public uint DeltaHeightSrv;
    public uint DeltaAlbedoSrv;
    /// <summary>x = leadrM1Srv, y = leadrM2Srv, z = shadowDataSrv, w = usePssm.</summary>
    public uint LeadrM1Srv;
    public uint LeadrM2Srv;
    public uint ShadowDataSrv;
    public uint HasBaseDem;
    /// <summary>x = timeSeconds, y = prevTimeSeconds, z = sunIntensity, w = iblIntensity.</summary>
    public Vector4 TimeAndSun;
    /// <summary>xyz = baseAlbedoTint (desert/alpine default), w = snowElevationM.</summary>
    public Vector4 BaseTintAndSnowY;
}
