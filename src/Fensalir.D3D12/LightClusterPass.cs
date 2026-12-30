using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

[StructLayout(LayoutKind.Sequential)]
public struct PunctualLightGpu
{
    public Vector3 Position;
    public float Range;
    public Vector3 Color;
    public float Intensity;
    public Vector3 Direction;
    public float InnerCos;
    public float OuterCos;
    public uint Type; // 0 = Point, 1 = Spot
    public uint Pad0;
    public uint Pad1;

    public static PunctualLightGpu CreatePoint(Vector3 position, float range, Vector3 color, float intensity) => new()
    {
        Position = position,
        Range = range,
        Color = color,
        Intensity = intensity,
        Direction = Vector3.UnitY,
        InnerCos = 0f,
        OuterCos = 0f,
        Type = 0u,
    };

    public static PunctualLightGpu CreateSpot(
        Vector3 position,
        Vector3 direction,
        float range,
        Vector3 color,
        float intensity,
        float innerAngleDegrees,
        float outerAngleDegrees) => new()
    {
        Position = position,
        Range = range,
        Color = color,
        Intensity = intensity,
        Direction = Vector3.Normalize(direction),
        InnerCos = MathF.Cos(innerAngleDegrees * (MathF.PI / 180.0f)),
        OuterCos = MathF.Cos(outerAngleDegrees * (MathF.PI / 180.0f)),
        Type = 1u,
    };
}

/// <summary>
/// 16x16 tiled dynamic point & spot light culling pass running on AsyncComputeQueue.
/// Reads Reverse-Z depth and produces per-tile light header & index list SRVs.
/// </summary>
public sealed unsafe class LightClusterPass : IDisposable
{
    public const uint TileSize = 16;
    public const uint MaxLightsPerTile = 64;
    public const int MaxLights = 256;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? cullPso;

    private readonly ID3D12Resource?[] lightBuffers;
    private readonly BindlessSrv[] lightBufferSrvs;
    private readonly ID3D12Resource?[] cullParamsBuffers;
    private readonly BindlessSrv[] cullParamsSrvs;

    private D3D12TrackedResource? tileHeaderBuffer;
    private D3D12TrackedResource? tileIndicesBuffer;
    private BindlessSrv tileHeaderSrv = BindlessSrv.Invalid;
    private BindlessUav tileHeaderUav = BindlessUav.Invalid;
    private BindlessSrv tileIndicesSrv = BindlessSrv.Invalid;
    private BindlessUav tileIndicesUav = BindlessUav.Invalid;

    private readonly int frameCount;
    private bool disposed;

    public LightClusterPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint width,
        uint height,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }

        this.frameCount = frameCount;
        Width = Math.Max(1u, width);
        Height = Math.Max(1u, height);
        TileCountX = (Width + TileSize - 1u) / TileSize;
        TileCountY = (Height + TileSize - 1u) / TileSize;
        var totalTiles = TileCountX * TileCountY;

        lightBuffers = new ID3D12Resource?[frameCount];
        lightBufferSrvs = new BindlessSrv[frameCount];
        cullParamsBuffers = new ID3D12Resource?[frameCount];
        cullParamsSrvs = new BindlessSrv[frameCount];
        Array.Fill(lightBufferSrvs, BindlessSrv.Invalid);
        Array.Fill(cullParamsSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var cs = compiler.LoadOrCompile(Path.Combine(shaderDir, "LightCull.cs.hlsl"), "main", DxcShaderCompiler.DefaultComputeProfile);

            cullPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = cs.ToArray(),
            });
            cullPso.Name = "Fensalir.LightCullPso";

            var lightStride = (ulong)Unsafe.SizeOf<PunctualLightGpu>();
            var paramsStride = (ulong)Unsafe.SizeOf<LightCullParamsGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var lb = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(lightStride * MaxLights),
                    ResourceStates.GenericRead);
                lb.Name = $"Fensalir.PunctualLights[{i}]";
                lightBuffers[i] = lb;
                lightBufferSrvs[i] = bindless.AllocateSrv(lb, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = MaxLights,
                        StructureByteStride = (uint)lightStride,
                    },
                });

                var pb = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(paramsStride),
                    ResourceStates.GenericRead);
                pb.Name = $"Fensalir.LightCullParams[{i}]";
                cullParamsBuffers[i] = pb;
                cullParamsSrvs[i] = bindless.AllocateSrv(pb, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = 1,
                        StructureByteStride = (uint)paramsStride,
                    },
                });
            }

            // Tile header: uint2 (offset, count) per tile.
            var headerRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(totalTiles * 8UL, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            tileHeaderBuffer = new D3D12TrackedResource(headerRes, ResourceStates.Common, "Fensalir.TileLightHeaders");
            tileHeaderSrv = bindless.AllocateSrv(headerRes, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = totalTiles,
                    StructureByteStride = 8,
                },
            });
            tileHeaderUav = bindless.AllocateUav(headerRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView
                {
                    FirstElement = 0,
                    NumElements = totalTiles,
                    StructureByteStride = 8,
                },
            });

            // Tile indices: uint per slot (MaxLightsPerTile slots per tile).
            var totalIndices = totalTiles * MaxLightsPerTile;
            var idxRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(totalIndices * 4UL, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            tileIndicesBuffer = new D3D12TrackedResource(idxRes, ResourceStates.Common, "Fensalir.TileLightIndices");
            tileIndicesSrv = bindless.AllocateSrv(idxRes, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = totalIndices,
                    StructureByteStride = 4,
                },
            });
            tileIndicesUav = bindless.AllocateUav(idxRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView
                {
                    FirstElement = 0,
                    NumElements = totalIndices,
                    StructureByteStride = 4,
                },
            });
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public uint Width { get; }
    public uint Height { get; }
    public uint TileCountX { get; }
    public uint TileCountY { get; }
    public D3D12TrackedResource TileHeaderBuffer => tileHeaderBuffer!;
    public D3D12TrackedResource TileIndicesBuffer => tileIndicesBuffer!;
    public BindlessSrv TileHeaderSrv => tileHeaderSrv;
    public BindlessSrv TileIndicesSrv => tileIndicesSrv;

    public BindlessSrv GetLightBufferSrv(int frameSlotIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        return lightBufferSrvs[frameSlotIndex];
    }

    public void RecordCompute(
        ID3D12GraphicsCommandList computeCmd,
        int frameSlotIndex,
        BindlessSrv depthSrv,
        Matrix4x4 view,
        Matrix4x4 invProj,
        ReadOnlySpan<PunctualLightGpu> lights)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        if (lights.Length > MaxLights)
        {
            throw new InvalidOperationException($"Light count {lights.Length} exceeds MaxLights {MaxLights}.");
        }

        if (lights.Length > 0)
        {
            var lb = lightBuffers[frameSlotIndex]!;
            var mapped = (byte*)lb.Map<byte>(0);
            try
            {
                MemoryMarshal.AsBytes(lights).CopyTo(new Span<byte>(mapped, lights.Length * Unsafe.SizeOf<PunctualLightGpu>()));
            }
            finally
            {
                lb.Unmap(0, null);
            }
        }

        var cp = new LightCullParamsGpu
        {
            View = view,
            InvProj = invProj,
            DepthSrv = depthSrv.Index,
            LightBufferSrv = lightBufferSrvs[frameSlotIndex].Index,
            TileHeaderUav = tileHeaderUav.Index,
            TileIndicesUav = tileIndicesUav.Index,
            Width = Width,
            Height = Height,
            TileCountX = TileCountX,
            LightCount = (uint)lights.Length,
        };
        var pb = cullParamsBuffers[frameSlotIndex]!;
        var pbMapped = (byte*)pb.Map<byte>(0);
        try
        {
            *(LightCullParamsGpu*)pbMapped = cp;
        }
        finally
        {
            pb.Unmap(0, null);
        }

        tileHeaderBuffer!.Transition(computeCmd, ResourceStates.UnorderedAccess);
        tileIndicesBuffer!.Transition(computeCmd, ResourceStates.UnorderedAccess);

        computeCmd.SetPipelineState(cullPso!);
        var idx = cullParamsSrvs[frameSlotIndex].Index;
        computeCmd.SetComputeRoot32BitConstants(0, 1, &idx, 0);
        computeCmd.Dispatch(TileCountX, TileCountY, 1);

        tileHeaderBuffer.Transition(computeCmd, ResourceStates.Common);
        tileIndicesBuffer.Transition(computeCmd, ResourceStates.Common);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (tileIndicesUav.IsValid) { bindless.Free(tileIndicesUav); tileIndicesUav = BindlessUav.Invalid; }
        if (tileIndicesSrv.IsValid) { bindless.Free(tileIndicesSrv); tileIndicesSrv = BindlessSrv.Invalid; }
        if (tileHeaderUav.IsValid) { bindless.Free(tileHeaderUav); tileHeaderUav = BindlessUav.Invalid; }
        if (tileHeaderSrv.IsValid) { bindless.Free(tileHeaderSrv); tileHeaderSrv = BindlessSrv.Invalid; }
        tileIndicesBuffer?.Dispose();
        tileHeaderBuffer?.Dispose();

        for (var i = 0; i < frameCount; i++)
        {
            if (cullParamsSrvs[i].IsValid) { bindless.Free(cullParamsSrvs[i]); cullParamsSrvs[i] = BindlessSrv.Invalid; }
            cullParamsBuffers[i]?.Dispose();
            cullParamsBuffers[i] = null;

            if (lightBufferSrvs[i].IsValid) { bindless.Free(lightBufferSrvs[i]); lightBufferSrvs[i] = BindlessSrv.Invalid; }
            lightBuffers[i]?.Dispose();
            lightBuffers[i] = null;
        }

        cullPso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LightCullParamsGpu
    {
        public Matrix4x4 View;
        public Matrix4x4 InvProj;
        public uint DepthSrv;
        public uint LightBufferSrv;
        public uint TileHeaderUav;
        public uint TileIndicesUav;
        public uint Width;
        public uint Height;
        public uint TileCountX;
        public uint LightCount;
    }
}
