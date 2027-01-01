using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;

namespace Fensalir.D3D12;

public static class ClusterLodConstants
{
    public const int ClodPageBytes = 65_536;
    public const uint ClodMagic = 0x444F4C43u;
    public const ushort MaxClusterVerts = 64;
    public const ushort MaxClusterTris = 124;

    public const uint AssetFlagSourceWindingCcw = 1u << 0;
    public const uint AssetFlagHasTileBounds = 1u << 1;
    public const uint AssetFlagVertex24 = 1u << 2;

    public const uint InvalidIndex = uint.MaxValue;
}

public readonly record struct ClodHeader(
    uint Magic,
    uint Version,
    uint Flags,
    uint ClusterCount,
    uint PageCount,
    uint PinnedPageCount,
    uint PageMaxBytes,
    ushort MaxClusterVerts,
    ushort MaxClusterTris,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    uint RootClusterCount,
    byte MaxLodLevel,
    byte VertexStride,
    ushort MaterialCount)
{
    public bool HasZlibPages => (Flags & ClodAssetLoader.FlagZlibPages) != 0;
    public bool SourceWindingCcw => (Flags & ClodAssetLoader.FlagSourceWindingCcw) != 0;
}

public readonly record struct ClodPageDesc(
    ulong FileOffset,
    uint CompressedBytes,
    uint UncompressedBytes,
    uint FirstClusterIndex,
    ushort ClusterCount,
    ushort Flags,
    uint UncompressedCrc32,
    uint MaxLodInPage)
{
    public bool IsPinnedRoot => (Flags & ClodAssetLoader.PageFlagPinnedRoot) != 0;
    public bool IsCompressed => (Flags & ClodAssetLoader.PageFlagCompressed) != 0;
}

public readonly record struct ClodCluster(
    Vector3 SphereCenter,
    float SphereRadius,
    float Error,
    float ParentError,
    Vector3 ParentSphereCenter,
    float ParentSphereRadius,
    ushort PageId,
    ushort PageDataOffset,
    byte VertexCount,
    byte TriangleCount,
    byte LodLevel,
    byte MaterialId)
{
    public bool IsRoot => float.IsPositiveInfinity(ParentError);
    public int GetVertexBytes(int vertexStride) => VertexCount * vertexStride;
    public int IndexBytes => TriangleCount * 3;
}

public readonly record struct ClodPageBounds(Vector3 SphereCenter, float SphereRadius)
{
    public float DistanceToCamera(Vector3 camPos) =>
        MathF.Max(0f, Vector3.Distance(camPos, SphereCenter) - SphereRadius);
}

public readonly record struct ClodTileBounds(Vector3 BoundsMin, Vector3 BoundsMax);

public readonly record struct ClodDecodedVertex16(
    Vector3 Position,
    Vector3 Normal,
    Vector2 Uv,
    byte Attr0,
    byte Attr1,
    byte Attr2,
    byte Attr3)
{
    public uint AttrRgba => (uint)(Attr0 | (Attr1 << 8) | (Attr2 << 16) | (Attr3 << 24));
}

public readonly record struct ClodDecodedVertex24(
    Vector3 Position,
    Vector3 Normal,
    Vector2 Uv,
    byte ZoneIndex,
    byte PalRaw,
    byte EdgeWearAo,
    byte LocalSlot,
    uint BuildingId,
    ushort PackedRoofRgb555,
    ushort Reserved);

public readonly record struct ClusterAssetHandle(int Index, uint Generation)
{
    public static ClusterAssetHandle Invalid => new(-1, 0u);
    public bool IsValid => Index >= 0 && Generation != 0u;
}

[StructLayout(LayoutKind.Sequential)]
public struct GpuClodCluster
{
    public Vector3 SphereCenter;
    public float SphereRadius;
    public Vector3 ParentCenter;
    public float ParentRadius;
    public float Error;
    public float ParentError;
    public uint IsRoot;
    public uint PageId;
    public uint PageDataOffsetBytes;
    public uint ParentGroupIdx;
    public uint OwnGroupIdx;
    public uint PackedCounts;
}

[StructLayout(LayoutKind.Sequential)]
public struct ClusterInstanceGpu
{
    public Matrix4x4 Model;
    public Matrix4x4 PrevModel;
    public Matrix4x4 NormalMatrix;
    public Vector3 BoundsMin;
    public uint MaterialSrv;
    public Vector3 BoundsMax;
    public uint AssetFlags;
    public uint ClusterOffset;
    public uint ClusterCount;
    public uint PageOffset;
    public uint GroupWordOffset;
    public uint GroupCount;
    public uint TileBoundsOffset;
    public uint MaterialBaseIndex;
    public uint VerseMask;
}

[StructLayout(LayoutKind.Sequential)]
public struct ClodTileBoundsGpu
{
    public Vector3 BoundsMin;
    public float Pad0;
    public Vector3 BoundsMax;
    public float Pad1;
}

[StructLayout(LayoutKind.Sequential)]
public struct VisibleClusterRecordGpu
{
    public uint InstanceIndex;
    public uint GlobalClusterIndex;
    public uint PoolSlot;
    public uint PageDataOffsetBytes;
    public uint VertexCount;
    public uint TriangleCount;
    public uint MaterialOrTileId;
    public uint AssetFlags;
}

[StructLayout(LayoutKind.Sequential)]
public struct CandidateClusterRefGpu
{
    public uint InstanceIndex;
    public uint ClusterIndex;
}

[StructLayout(LayoutKind.Sequential)]
public struct ClusterCullFrameParamsGpu
{
    public Vector3 PrevCameraPos;
    public float NearPlaneM;
    public float PxPerMeterAtUnitDist;
    public float MaxScreenErrorPx;
    public uint HiZWidth;
    public uint HiZHeight;
    public uint HiZMipCount;
    public uint HasPrevHiZ;
    public uint InstanceCount;
    public uint MaxVisibleClusters;
    public uint MaxCandidates;
    public uint TotalPageCount;
    public uint TotalGroupCount;
    public uint MaxClusterTris;
}

[StructLayout(LayoutKind.Sequential)]
public struct ClusterDrawArgsGpu
{
    public uint VertexCountPerInstance;
    public uint InstanceCount;
    public uint StartVertexLocation;
    public uint StartInstanceLocation;
}

[StructLayout(LayoutKind.Sequential)]
public struct ClusterDispatchArgsGpu
{
    public uint ThreadGroupCountX;
    public uint ThreadGroupCountY;
    public uint ThreadGroupCountZ;
}

public readonly record struct ClusterRasterBatch(
    BindlessSrv FrameCameraSrv,
    BindlessSrv FrameLightingSrv,
    BindlessSrv PagePoolSrv,
    BindlessSrv VisibleClusterList,
    BindlessSrv VisibleClusterCounter,
    BindlessSrv ClusterInstanceSrv,
    BindlessSrv TileBoundsSrv,
    uint MaxVisibleClusters,
    uint MaxClusterTris,
    uint ActiveVerse,
    BindlessSrv VerseIdSrv,
    BindlessSrv PortalBufferSrv,
    BindlessSampler SamplerIdx,
    BindlessSampler ClampSamplerIdx);

public interface IClusterRasterBackend : IDisposable
{
    void RecordDraw(ID3D12GraphicsCommandList cmd, in ClusterRasterBatch batch);
}

public sealed record ClusterPagePoolOptions
{
    public long PoolBytes { get; init; } = 256L * 1024L * 1024L;
    public int? UploadRingBytes { get; init; }
}

public sealed record ClusterLodPassOptions
{
    public int FrameCount { get; init; } = FrameRing.DefaultFrameCount;
    public uint MaxClusters { get; init; } = 655_360u;
    public uint MaxPages { get; init; } = 16_384u;
    public uint MaxGroupWords { get; init; } = 65_536u;
    public uint MaxTileBounds { get; init; } = 1_024u;
    public uint MaxInstances { get; init; } = 4_096u;
    public uint MaxVisibleClusters { get; init; } = 65_536u;
    public uint MaxCandidates { get; init; } = 65_536u;
    public uint MaxClusterTris { get; init; } = ClusterLodConstants.MaxClusterTris;
    public int MaxUploadsPerFrame { get; init; } = 32;
    public int EvictionGraceFrames { get; init; } = 4;
    public ClusterPagePoolOptions PagePoolOptions { get; init; } = new();
    public IClusterRasterBackend? RasterBackend { get; init; }
}

public readonly record struct ClusterFrameParams(
    Vector3 CameraPos,
    float NearPlaneM = 0.1f,
    float PxPerMeterAtUnitDist = 720f,
    float MaxScreenErrorPx = 1.0f,
    Vector3? PrevCameraPosOverride = null,
    bool ForceDisableHiZ = false,
    uint ActiveVerse = 0u,
    BindlessSrv? VerseIdSrv = null,
    BindlessSrv? PortalBufferSrv = null,
    BindlessSrv? FrameCameraSrv = null,
    BindlessSrv? FrameLightingSrv = null);

/// <summary>
/// Per-instance descriptor for <see cref="ClusterLodPass.RecordFrame"/>.
/// Note: <paramref name="Model"/> and <paramref name="PrevModel"/> assume rigid/TRS transforms
/// with uniform or positive scale (sphere error/radius scaling uses max row vector length).
/// </summary>
public readonly record struct ClusterInstanceDesc(
    ClusterAssetHandle Asset,
    Matrix4x4 Model,
    Matrix4x4? PrevModel = null,
    uint MaterialBaseIndex = 0u,
    uint VerseMask = uint.MaxValue,
    BindlessSrv? MaterialSrvOverride = null);
