using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Per-vertex attributes for Sierra Water chunks and planar water quads (48 bytes, 3x16B).
/// Matches <c>SionWaterChunkData</c> 1:1.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct WaterVertexGpu
{
    public Vector3 Position;
    public float SpeedNorm;
    public Vector3 Normal;
    public float BankMask;
    public Vector2 FlowDir;
    public float AlphaNorm;
    public float Pad0;
}

/// <summary>
/// Per-draw transform data for a water chunk or planar quad (192 bytes, 3xMatrix4x4).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct WaterDrawGpu
{
    public Matrix4x4 World;
    public Matrix4x4 PrevWorld;
    public Matrix4x4 NormalMatrix;
}

/// <summary>
/// Stateless per-frame analytic Kelvin wake slot (32 bytes, 2x16B).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct WaterWakeGpu
{
    public Vector3 WorldPos;
    public float SpeedMps;
    public Vector2 ForwardXZ;
    public float Phase;
    public float HullRadiusM;

    public static WaterWakeGpu CreateKelvinWake(
        Vector3 worldPos,
        Vector2 forwardXz,
        float speedMps,
        float hullRadiusM = 1.4f,
        float phase = 0f)
    {
        var lenSq = forwardXz.LengthSquared();
        var dir = float.IsFinite(lenSq) && lenSq > 1e-8f ? forwardXz / MathF.Sqrt(lenSq) : Vector2.UnitY;
        return new WaterWakeGpu
        {
            WorldPos = worldPos,
            SpeedMps = float.IsFinite(speedMps) ? MathF.Max(0f, speedMps) : 0f,
            ForwardXZ = dir,
            Phase = float.IsFinite(phase) ? phase : 0f,
            HullRadiusM = float.IsFinite(hullRadiusM) ? MathF.Max(0.25f, hullRadiusM) : 1.4f,
        };
    }
}

/// <summary>
/// Explicit weather, optics, and lighting parameters for <see cref="WaterPass"/> (96 bytes, 6x16B).
/// Replaces Godot global weather/lighting uniforms.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct WaterParamsGpu
{
    public Vector3 SunDir;
    public float TimeSeconds;
    public Vector3 SunColor;
    public float FlowSpeed;
    public Vector3 HazeColor;
    public float NormalStrength;
    public Vector3 FoamColor;
    public float Clarity;
    public Vector2 WindDirXZ;
    public float WindSpeedMps;
    public float NightFactor;
    public float Overcast;
    public float PrecipIntensity;
    public float RainWetness;
    public uint Flags;

    public static WaterParamsGpu AlpineSionDefault(float timeSeconds = 0f) => new()
    {
        SunDir = Vector3.Normalize(new Vector3(0.41f, 0.59f, 0.69f)),
        TimeSeconds = timeSeconds,
        SunColor = new Vector3(1.0f, 0.96f, 0.90f),
        FlowSpeed = 1.15f,
        HazeColor = new Vector3(0.55f, 0.62f, 0.72f),
        NormalStrength = 0.88f,
        FoamColor = new Vector3(0.84f, 0.90f, 0.91f),
        Clarity = 1.05f,
        WindDirXZ = Vector2.Normalize(new Vector2(0.7f, -0.7f)),
        WindSpeedMps = 3.5f,
        NightFactor = 0f,
        Overcast = 1.0f,
        PrecipIntensity = 0f,
        RainWetness = 0f,
        Flags = 0u,
    };
}

/// <summary>
/// Root constants for <see cref="WaterPass"/> (80 bytes = 20 DWORDs &lt;= 32 DWORD limit).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct WaterRootConstants
{
    public uint FrameCameraSrv;
    public uint FrameLightingSrv;
    public uint ParamsSrv;
    public uint DrawSrv;
    public uint VertexSrv;
    public uint IndexSrv;
    public uint WakeSrv;
    public uint HdrSnapshotSrv;
    public uint DepthSrv;
    public uint AtlasSrv;
    public uint WrapSamplerIdx;
    public uint ClampSamplerIdx;
    public uint BaseIndex;
    public uint DrawIndex;
    public uint ParamIndex;
    public uint WakeOffset;
    public uint WakeCount;
    public float InvWidth;
    public float InvHeight;
    public uint ViewportFlags;
}

/// <summary>
/// Single draw submission to <see cref="WaterPass.Record"/>.
/// </summary>
public readonly record struct WaterDrawItem(
    BindlessSrv VertexSrv,
    BindlessSrv IndexSrv,
    uint IndexCount,
    uint FirstIndex = 0u,
    Matrix4x4? World = null,
    Matrix4x4? PrevWorld = null);

/// <summary>
/// GPU-resident water mesh holding default-heap <see cref="WaterVertexGpu"/> and <c>uint32</c> index buffers
/// registered in <see cref="BindlessHeap"/>.
/// </summary>
public sealed unsafe class WaterMeshGpu : IDisposable
{
    private readonly BindlessHeap bindless;
    private readonly ID3D12Resource vertexBuffer;
    private readonly ID3D12Resource indexBuffer;
    private bool disposed;

    private WaterMeshGpu(
        BindlessHeap bindless,
        string name,
        ID3D12Resource vertexBuffer,
        ID3D12Resource indexBuffer,
        BindlessSrv vertexSrv,
        BindlessSrv indexSrv,
        uint vertexCount,
        uint indexCount)
    {
        this.bindless = bindless;
        Name = name;
        this.vertexBuffer = vertexBuffer;
        this.indexBuffer = indexBuffer;
        VertexSrv = vertexSrv;
        IndexSrv = indexSrv;
        VertexCount = vertexCount;
        IndexCount = indexCount;
    }

    public string Name { get; }
    public BindlessSrv VertexSrv { get; }
    public BindlessSrv IndexSrv { get; }
    public uint VertexCount { get; }
    public uint IndexCount { get; }

    public static WaterMeshGpu Create(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        string name,
        ReadOnlySpan<WaterVertexGpu> vertices,
        ReadOnlySpan<uint> indices)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        ArgumentNullException.ThrowIfNull(bindless);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (vertices.IsEmpty)
        {
            throw new ArgumentException("Water mesh must contain at least one vertex.", nameof(vertices));
        }
        if (indices.IsEmpty)
        {
            throw new ArgumentException("Water mesh must contain at least one index.", nameof(indices));
        }

        var device = fensalirDevice.Device;
        using var uploadAllocator = device.CreateCommandAllocator(CommandListType.Direct);
        using var uploadCmd = device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Direct,
            uploadAllocator);
        uploadCmd.Name = $"Fensalir.WaterMeshUpload.{name}";

        ID3D12Resource? vertexBuf = null;
        ID3D12Resource? indexBuf = null;
        ID3D12Resource? vertexUpload = null;
        ID3D12Resource? indexUpload = null;
        var vertexSrv = BindlessSrv.Invalid;
        var indexSrv = BindlessSrv.Invalid;
        var cmdClosed = false;

        try
        {
            (vertexBuf, vertexUpload, vertexSrv) = CreateStructuredBuffer(
                device, uploadCmd, bindless, vertices, $"Fensalir.WaterVB.{name}");
            (indexBuf, indexUpload, indexSrv) = CreateStructuredBuffer(
                device, uploadCmd, bindless, indices, $"Fensalir.WaterIB.{name}");

            uploadCmd.Close();
            cmdClosed = true;
            fensalirDevice.DirectQueue.ExecuteCommandList(uploadCmd);
            fensalirDevice.WaitForIdle();

            return new WaterMeshGpu(
                bindless,
                name,
                vertexBuf,
                indexBuf,
                vertexSrv,
                indexSrv,
                (uint)vertices.Length,
                (uint)indices.Length);
        }
        catch
        {
            if (!cmdClosed)
            {
                try { uploadCmd.Close(); } catch { }
            }

            if (indexSrv.IsValid) bindless.Free(indexSrv);
            if (vertexSrv.IsValid) bindless.Free(vertexSrv);
            indexBuf?.Dispose();
            vertexBuf?.Dispose();
            throw;
        }
        finally
        {
            indexUpload?.Dispose();
            vertexUpload?.Dispose();
        }
    }

    /// <summary>
    /// Creates a subdivided horizontal planar quad in the XZ plane at <c>y = 0</c> with CCW winding from above (+Y normal).
    /// </summary>
    public static WaterMeshGpu CreatePlanarQuad(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        float width,
        float length,
        Vector2? flowDir = null,
        float speedNorm = 0.45f,
        float bankMask = 0f,
        float alphaNorm = 1f,
        int subdivisionsX = 1,
        int subdivisionsZ = 1,
        string name = "WaterPlanarQuad")
    {
        if (width <= 0f || !float.IsFinite(width))
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "width must be positive and finite.");
        }
        if (length <= 0f || !float.IsFinite(length))
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "length must be positive and finite.");
        }
        if (subdivisionsX < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(subdivisionsX), subdivisionsX, "subdivisionsX must be >= 1.");
        }
        if (subdivisionsZ < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(subdivisionsZ), subdivisionsZ, "subdivisionsZ must be >= 1.");
        }

        var dir = flowDir ?? new Vector2(1f, 0f);
        var lenSq = dir.LengthSquared();
        dir = lenSq > 1e-8f ? dir / MathF.Sqrt(lenSq) : new Vector2(1f, 0f);

        var cols = subdivisionsX + 1;
        var rows = subdivisionsZ + 1;
        var vertices = new WaterVertexGpu[cols * rows];
        var halfW = width * 0.5f;
        var halfL = length * 0.5f;

        for (var iz = 0; iz < rows; iz++)
        {
            var tz = (float)iz / subdivisionsZ;
            var z = -halfL + tz * length;
            for (var ix = 0; ix < cols; ix++)
            {
                var tx = (float)ix / subdivisionsX;
                var x = -halfW + tx * width;
                vertices[iz * cols + ix] = new WaterVertexGpu
                {
                    Position = new Vector3(x, 0f, z),
                    SpeedNorm = speedNorm,
                    Normal = Vector3.UnitY,
                    BankMask = bankMask,
                    FlowDir = dir,
                    AlphaNorm = alphaNorm,
                    Pad0 = 0f,
                };
            }
        }

        var indices = new uint[subdivisionsX * subdivisionsZ * 6];
        var cursor = 0;
        for (var iz = 0; iz < subdivisionsZ; iz++)
        {
            var row0 = iz * cols;
            var row1 = (iz + 1) * cols;
            for (var ix = 0; ix < subdivisionsX; ix++)
            {
                var v00 = (uint)(row0 + ix);
                var v10 = (uint)(row0 + ix + 1);
                var v01 = (uint)(row1 + ix);
                var v11 = (uint)(row1 + ix + 1);

                // Canonical CCW from above (+Y normal) matching FrontCounterClockwise = true.
                indices[cursor++] = v00;
                indices[cursor++] = v11;
                indices[cursor++] = v10;

                indices[cursor++] = v00;
                indices[cursor++] = v01;
                indices[cursor++] = v11;
            }
        }

        return Create(fensalirDevice, bindless, name, vertices, indices);
    }

    private static (ID3D12Resource Buffer, ID3D12Resource UploadBuffer, BindlessSrv Srv) CreateStructuredBuffer<T>(
        ID3D12Device device,
        ID3D12GraphicsCommandList uploadCmd,
        BindlessHeap bindless,
        ReadOnlySpan<T> data,
        string name)
        where T : unmanaged
    {
        var stride = Unsafe.SizeOf<T>();
        var byteSize = (ulong)(stride * data.Length);

        var defaultBuf = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Buffer(byteSize),
            ResourceStates.CopyDest);
        defaultBuf.Name = name;

        ID3D12Resource? uploadBuf = null;
        var srv = BindlessSrv.Invalid;
        try
        {
            uploadBuf = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(byteSize),
                ResourceStates.GenericRead);
            uploadBuf.Name = $"{name}.Upload";

            var mapped = (byte*)uploadBuf.Map<byte>(0);
            try
            {
                MemoryMarshal.AsBytes(data).CopyTo(new Span<byte>(mapped, (int)byteSize));
            }
            finally
            {
                uploadBuf.Unmap(0, null);
            }

            uploadCmd.CopyBufferRegion(defaultBuf, 0, uploadBuf, 0, byteSize);
            uploadCmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
                defaultBuf,
                ResourceStates.CopyDest,
                ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource));

            srv = bindless.AllocateSrv(defaultBuf, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = (uint)data.Length,
                    StructureByteStride = (uint)stride,
                },
            });

            return (defaultBuf, uploadBuf, srv);
        }
        catch
        {
            if (srv.IsValid) bindless.Free(srv);
            uploadBuf?.Dispose();
            defaultBuf.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (IndexSrv.IsValid) bindless.Retire(IndexSrv);
        if (VertexSrv.IsValid) bindless.Retire(VertexSrv);
        bindless.RetireResource(indexBuffer);
        bindless.RetireResource(vertexBuffer);
    }
}
