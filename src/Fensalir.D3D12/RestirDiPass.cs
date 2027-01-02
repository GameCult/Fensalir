using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Resolution scale for <see cref="RestirDiPass"/> and <see cref="RestirDenoiserPass"/>.
/// <see cref="Half"/> traces and denoises at half resolution (4x fewer pixels) and uses
/// depth+normal bilateral upsampling during full-res re-modulation.
/// </summary>
public enum RestirScale : uint
{
    Full = 1,
    Half = 2,
}

/// <summary>
/// Dynamic point/flame-voxel VPL light descriptor for <see cref="RestirDiPass"/> (48 bytes, 16B aligned).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RestirLightGpu
{
    public Vector3 Position;
    public float Range;
    public Vector3 Color;
    public float Intensity;
    public Vector3 Direction;
    public float Radius;

    public static RestirLightGpu CreatePoint(
        Vector3 position,
        float range,
        Vector3 color,
        float intensity,
        float radius = 0.1f) => new()
    {
        Position = position,
        Range = Math.Max(range, 0.01f),
        Color = color,
        Intensity = Math.Max(intensity, 0f),
        Direction = Vector3.Zero,
        Radius = Math.Max(radius, 0.01f),
    };
}

/// <summary>
/// ReSTIR DI reservoir stored in structured GPU buffers (32 bytes, 16B aligned).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RestirReservoirGpu
{
    public uint LightIdx;
    public float WeightSum;
    public float W;
    public uint M;
    public float TargetPdf;
    public uint Pad0;
    public uint Pad1;
    public uint Pad2;
}

/// <summary>
/// SM 6.6 bindless Unbiased Pairwise-MIS ReSTIR DI pass (Bitterli 2022 defensive formulation).
/// Two compute dispatches:
/// 1. <c>InitialAndTemporal</c>: 16 stratified candidates + screen-space visibility + temporal reuse -> intermediate buffer.
/// 2. <c>SpatialAndShade</c>: K=5 spatial disk reuse with exact Pairwise MIS + history snapshot + additive HDR shading.
/// Supports up to 1024 dynamic point/flame-voxel VPLs with zero D3D12 GBV errors.
/// </summary>
public sealed unsafe class RestirDiPass : IDisposable
{
    public const int DefaultMaxLights = 1024;

    private readonly BindlessHeap bindless;
    private readonly int frameCount;
    private readonly int maxLights;
    private readonly BlueNoiseResource? ownedBlueNoise;
    private readonly BlueNoiseResource blueNoise;

    private readonly ID3D12PipelineState? initialTemporalPso;
    private readonly ID3D12PipelineState? spatialShadePso;

    private readonly D3D12TrackedResource?[] reservoirs = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] reservoirSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] reservoirUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private D3D12TrackedResource? spatialReservoirs;
    private BindlessSrv spatialReservoirSrv = BindlessSrv.Invalid;
    private BindlessUav spatialReservoirUav = BindlessUav.Invalid;

    private D3D12TrackedResource? prevDepthTex;
    private BindlessSrv prevDepthSrv = BindlessSrv.Invalid;
    private BindlessUav prevDepthUav = BindlessUav.Invalid;

    private D3D12TrackedResource? prevNormalTex;
    private BindlessSrv prevNormalSrv = BindlessSrv.Invalid;
    private BindlessUav prevNormalUav = BindlessUav.Invalid;

    private readonly ID3D12Resource?[] paramsBuffers;
    private readonly BindlessSrv[] paramsSrvs;
    private readonly ID3D12Resource?[] lightBuffers;
    private readonly BindlessSrv[] lightSrvs;

    private int currIdx;
    private bool hasHistory;
    private bool disposed;

    public RestirDiPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint width,
        uint height,
        BlueNoiseResource? sharedBlueNoise = null,
        int maxLights = DefaultMaxLights,
        int frameCount = FrameRing.DefaultFrameCount,
        RestirScale scale = RestirScale.Full)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (maxLights < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLights), maxLights, "maxLights must be >= 1.");
        }
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }
        if (scale != RestirScale.Full && scale != RestirScale.Half)
        {
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "scale must be Full or Half.");
        }

        Scale = scale;
        var scaleFactor = (uint)scale;
        FullWidth = Math.Max(1u, width);
        FullHeight = Math.Max(1u, height);
        Width = (FullWidth + scaleFactor - 1u) / scaleFactor;
        Height = (FullHeight + scaleFactor - 1u) / scaleFactor;
        this.maxLights = maxLights;
        this.frameCount = frameCount;

        paramsBuffers = new ID3D12Resource?[frameCount];
        paramsSrvs = new BindlessSrv[frameCount];
        lightBuffers = new ID3D12Resource?[frameCount];
        lightSrvs = new BindlessSrv[frameCount];
        Array.Fill(paramsSrvs, BindlessSrv.Invalid);
        Array.Fill(lightSrvs, BindlessSrv.Invalid);

        try
        {
            if (sharedBlueNoise is not null)
            {
                blueNoise = sharedBlueNoise;
            }
            else
            {
                ownedBlueNoise = new BlueNoiseResource(fensalirDevice, bindless);
                blueNoise = ownedBlueNoise;
            }

            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var csPath = Path.Combine(shaderDir, "RestirDi.cs.hlsl");
            var csInit = compiler.LoadOrCompile(csPath, "InitialAndTemporal", DxcShaderCompiler.DefaultComputeProfile);
            var csSpatial = compiler.LoadOrCompile(csPath, "SpatialAndShade", DxcShaderCompiler.DefaultComputeProfile);

            initialTemporalPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = csInit.ToArray(),
            });
            initialTemporalPso.Name = "Fensalir.RestirDi.InitialAndTemporalPso";

            spatialShadePso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = csSpatial.ToArray(),
            });
            spatialShadePso.Name = "Fensalir.RestirDi.SpatialAndShadePso";

            var pixelCount = (ulong)Width * Height;
            var resStride = (uint)Unsafe.SizeOf<RestirReservoirGpu>();
            var resBytes = pixelCount * resStride;

            for (var i = 0; i < 2; i++)
            {
                var buf = device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Buffer(resBytes, ResourceFlags.AllowUnorderedAccess),
                    ResourceStates.Common);
                reservoirs[i] = new D3D12TrackedResource(buf, ResourceStates.Common, $"Fensalir.RestirReservoirs[{i}]");
                reservoirSrvs[i] = bindless.AllocateSrv(buf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = (uint)pixelCount,
                        StructureByteStride = resStride,
                    },
                });
                reservoirUavs[i] = bindless.AllocateUav(buf, null, new UnorderedAccessViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = UnorderedAccessViewDimension.Buffer,
                    Buffer = new BufferUnorderedAccessView
                    {
                        FirstElement = 0,
                        NumElements = (uint)pixelCount,
                        StructureByteStride = resStride,
                    },
                });
            }

            {
                var buf = device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Buffer(resBytes, ResourceFlags.AllowUnorderedAccess),
                    ResourceStates.Common);
                spatialReservoirs = new D3D12TrackedResource(buf, ResourceStates.Common, "Fensalir.RestirSpatialReservoirs");
                spatialReservoirSrv = bindless.AllocateSrv(buf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = (uint)pixelCount,
                        StructureByteStride = resStride,
                    },
                });
                spatialReservoirUav = bindless.AllocateUav(buf, null, new UnorderedAccessViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = UnorderedAccessViewDimension.Buffer,
                    Buffer = new BufferUnorderedAccessView
                    {
                        FirstElement = 0,
                        NumElements = (uint)pixelCount,
                        StructureByteStride = resStride,
                    },
                });
            }

            {
                var res = device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Texture2D(
                        Format.R32_Float, Width, Height, arraySize: 1, mipLevels: 1,
                        sampleCount: 1, sampleQuality: 0, flags: ResourceFlags.AllowUnorderedAccess),
                    ResourceStates.Common);
                prevDepthTex = new D3D12TrackedResource(res, ResourceStates.Common, "Fensalir.RestirPrevDepth");
                prevDepthSrv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
                {
                    Format = Format.R32_Float,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
                });
                prevDepthUav = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
                {
                    Format = Format.R32_Float,
                    ViewDimension = UnorderedAccessViewDimension.Texture2D,
                    Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
                });
            }

            {
                var res = device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Texture2D(
                        Format.R16G16B16A16_Float, Width, Height, arraySize: 1, mipLevels: 1,
                        sampleCount: 1, sampleQuality: 0, flags: ResourceFlags.AllowUnorderedAccess),
                    ResourceStates.Common);
                prevNormalTex = new D3D12TrackedResource(res, ResourceStates.Common, "Fensalir.RestirPrevNormal");
                prevNormalSrv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
                {
                    Format = Format.R16G16B16A16_Float,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
                });
                prevNormalUav = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
                {
                    Format = Format.R16G16B16A16_Float,
                    ViewDimension = UnorderedAccessViewDimension.Texture2D,
                    Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
                });
            }

            var paramsStride = (uint)Unsafe.SizeOf<RestirParamsGpu>();
            var lightStride = (uint)Unsafe.SizeOf<RestirLightGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var pb = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(paramsStride),
                    ResourceStates.GenericRead);
                pb.Name = $"Fensalir.RestirParams[{i}]";
                paramsBuffers[i] = pb;
                paramsSrvs[i] = bindless.AllocateSrv(pb, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = 1,
                        StructureByteStride = paramsStride,
                    },
                });

                var lb = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer((ulong)lightStride * (ulong)maxLights),
                    ResourceStates.GenericRead);
                lb.Name = $"Fensalir.RestirLights[{i}]";
                lightBuffers[i] = lb;
                lightSrvs[i] = bindless.AllocateSrv(lb, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = (uint)maxLights,
                        StructureByteStride = lightStride,
                    },
                });
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public uint Width { get; }
    public uint Height { get; }
    public uint FullWidth { get; }
    public uint FullHeight { get; }
    public uint TraceWidth => Width;
    public uint TraceHeight => Height;
    public RestirScale Scale { get; }
    public int MaxLights => maxLights;
    public BlueNoiseResource BlueNoise => blueNoise;

    public void ResetHistory()
    {
        hasHistory = false;
        currIdx = 0;
    }

    public void Record(
        ID3D12GraphicsCommandList cmd,
        int frameSlotIndex,
        BindlessSrv frameCameraSrv,
        PbrMeshPass pbrPass,
        ReadOnlySpan<RestirLightGpu> lights,
        uint frameIndex,
        float? zNear = null,
        float? zFar = null,
        BindlessUav? outputRadianceUav = null,
        bool demodulateAlbedo = false,
        BindlessSrv? gpuLightBufferSrv = null,
        BindlessSrv? gpuLightCountSrv = null,
        uint gpuLightCapacity = 0u)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var (derivedNear, derivedFar) = pbrPass.GetFrameCameraPlanes(frameSlotIndex, frameCameraSrv);
        var resolvedNear = zNear is { } zn && float.IsFinite(zn) && zn > 1e-5f ? zn : derivedNear;
        var resolvedFar = zFar is { } zf && float.IsFinite(zf) && zf > resolvedNear ? zf : MathF.Max(derivedFar, resolvedNear + 1.0f);

        var useCustomOutput = outputRadianceUav.HasValue;
        var outputMode = !useCustomOutput ? 0u : (demodulateAlbedo ? 2u : 1u);
        var targetUavIndex = useCustomOutput ? outputRadianceUav!.Value.Index : pbrPass.HdrColorUav.Index;

        var lightCount = Math.Min(lights.Length, maxLights);
        if (lightCount > 0)
        {
            var lb = lightBuffers[frameSlotIndex]!;
            var mapped = (byte*)lb.Map<byte>(0);
            try
            {
                MemoryMarshal.AsBytes(lights[..lightCount])
                    .CopyTo(new Span<byte>(mapped, lightCount * Unsafe.SizeOf<RestirLightGpu>()));
            }
            finally
            {
                lb.Unmap(0, null);
            }
        }

        var gpuLightBufIdx = gpuLightBufferSrv is { IsValid: true } glb ? glb.Index : BindlessSrv.InvalidIndex;
        var gpuLightCntIdx = gpuLightCountSrv is { IsValid: true } glc ? glc.Index : BindlessSrv.InvalidIndex;
        var hasGpuLights = gpuLightBufIdx != BindlessSrv.InvalidIndex
            && gpuLightCntIdx != BindlessSrv.InvalidIndex
            && gpuLightCapacity > 0u;

        var prevIdx = 1 - currIdx;
        var p = new RestirParamsGpu
        {
            DepthSrv = pbrPass.DepthSrv.Index,
            NormalRoughnessSrv = pbrPass.NormalRoughnessSrv.Index,
            AlbedoMetallicSrv = pbrPass.AlbedoMetallicSrv.Index,
            VelocitySrv = pbrPass.VelocitySrv.Index,
            BlueNoiseSrv = blueNoise.Srv.IsValid ? blueNoise.Srv.Index : uint.MaxValue,
            PrevDepthSrv = prevDepthSrv.Index,
            PrevDepthUav = prevDepthUav.Index,
            PrevNormalSrv = prevNormalSrv.Index,
            PrevNormalUav = prevNormalUav.Index,
            PrevReservoirSrv = reservoirSrvs[prevIdx].Index,
            SpatialReservoirSrv = spatialReservoirSrv.Index,
            SpatialReservoirUav = spatialReservoirUav.Index,
            CurrReservoirUav = reservoirUavs[currIdx].Index,
            Width = Width,
            Height = Height,
            LightCount = (uint)lightCount,
            FrameIndex = frameIndex,
            HasHistory = hasHistory ? 1u : 0u,
            ZNear = resolvedNear,
            ZFar = resolvedFar,
            OutputMode = outputMode,
            FullWidth = FullWidth,
            FullHeight = FullHeight,
            Scale = (uint)Scale,
            GpuLightBufSrv = hasGpuLights ? gpuLightBufIdx : BindlessSrv.InvalidIndex,
            GpuLightCountSrv = hasGpuLights ? gpuLightCntIdx : BindlessSrv.InvalidIndex,
            GpuLightCapacity = hasGpuLights ? gpuLightCapacity : 0u,
            PadGpuLight = 0u,
        };

        var pb = paramsBuffers[frameSlotIndex]!;
        var pMapped = (byte*)pb.Map<byte>(0);
        try
        {
            *(RestirParamsGpu*)pMapped = p;
        }
        finally
        {
            pb.Unmap(0, null);
        }

        // Transition G-buffer inputs for compute shader reads and HDR target (when adding directly) for UAV writes.
        pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
        pbrPass.NormalRoughnessTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
        pbrPass.AlbedoMetallicTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
        pbrPass.VelocityTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
        if (!useCustomOutput)
        {
            pbrPass.HdrColor.Transition(cmd, ResourceStates.UnorderedAccess);
        }

        // Pass 1: InitialAndTemporal -> spatialReservoirs
        reservoirs[prevIdx]!.Transition(cmd, ResourceStates.NonPixelShaderResource);
        prevDepthTex!.Transition(cmd, ResourceStates.NonPixelShaderResource);
        prevNormalTex!.Transition(cmd, ResourceStates.NonPixelShaderResource);
        spatialReservoirs!.Transition(cmd, ResourceStates.UnorderedAccess);

        bindless.Bind(cmd);
        cmd.SetComputeRootSignature(bindless.RootSignature);

        var rc = new RestirRootConstants
        {
            ParamsSrv = paramsSrvs[frameSlotIndex].Index,
            FrameCameraSrv = frameCameraSrv.Index,
            LightBufSrv = lightSrvs[frameSlotIndex].Index,
            HdrUav = targetUavIndex,
        };

        var groupsX = (Width + 7u) / 8u;
        var groupsY = (Height + 7u) / 8u;

        cmd.SetPipelineState(initialTemporalPso!);
        cmd.SetComputeRoot32BitConstants(0, 4, &rc, 0);
        cmd.Dispatch(groupsX, groupsY, 1);

        // Pass 2: SpatialAndShade reads spatialReservoirs -> writes reservoirs[currIdx], prevDepth, prevNormal, HdrUav
        spatialReservoirs.Transition(cmd, ResourceStates.NonPixelShaderResource);
        prevDepthTex.Transition(cmd, ResourceStates.UnorderedAccess);
        prevNormalTex.Transition(cmd, ResourceStates.UnorderedAccess);
        reservoirs[currIdx]!.Transition(cmd, ResourceStates.UnorderedAccess);

        cmd.SetPipelineState(spatialShadePso!);
        cmd.SetComputeRoot32BitConstants(0, 4, &rc, 0);
        cmd.Dispatch(groupsX, groupsY, 1);

        // Restore internal resources to Common for clean next-frame state transitions.
        reservoirs[currIdx]!.Transition(cmd, ResourceStates.Common);
        reservoirs[prevIdx]!.Transition(cmd, ResourceStates.Common);
        spatialReservoirs.Transition(cmd, ResourceStates.Common);
        prevDepthTex.Transition(cmd, ResourceStates.Common);
        prevNormalTex.Transition(cmd, ResourceStates.Common);

        hasHistory = true;
        currIdx = prevIdx;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        for (var i = 0; i < frameCount; i++)
        {
            if (paramsSrvs[i].IsValid) { bindless.Free(paramsSrvs[i]); paramsSrvs[i] = BindlessSrv.Invalid; }
            paramsBuffers[i]?.Dispose();
            paramsBuffers[i] = null;

            if (lightSrvs[i].IsValid) { bindless.Free(lightSrvs[i]); lightSrvs[i] = BindlessSrv.Invalid; }
            lightBuffers[i]?.Dispose();
            lightBuffers[i] = null;
        }

        for (var i = 0; i < 2; i++)
        {
            if (reservoirUavs[i].IsValid) { bindless.Free(reservoirUavs[i]); reservoirUavs[i] = BindlessUav.Invalid; }
            if (reservoirSrvs[i].IsValid) { bindless.Free(reservoirSrvs[i]); reservoirSrvs[i] = BindlessSrv.Invalid; }
            reservoirs[i]?.Dispose();
            reservoirs[i] = null;
        }

        if (spatialReservoirUav.IsValid) { bindless.Free(spatialReservoirUav); spatialReservoirUav = BindlessUav.Invalid; }
        if (spatialReservoirSrv.IsValid) { bindless.Free(spatialReservoirSrv); spatialReservoirSrv = BindlessSrv.Invalid; }
        spatialReservoirs?.Dispose();
        spatialReservoirs = null;

        if (prevDepthUav.IsValid) { bindless.Free(prevDepthUav); prevDepthUav = BindlessUav.Invalid; }
        if (prevDepthSrv.IsValid) { bindless.Free(prevDepthSrv); prevDepthSrv = BindlessSrv.Invalid; }
        prevDepthTex?.Dispose();
        prevDepthTex = null;

        if (prevNormalUav.IsValid) { bindless.Free(prevNormalUav); prevNormalUav = BindlessUav.Invalid; }
        if (prevNormalSrv.IsValid) { bindless.Free(prevNormalSrv); prevNormalSrv = BindlessSrv.Invalid; }
        prevNormalTex?.Dispose();
        prevNormalTex = null;

        spatialShadePso?.Dispose();
        initialTemporalPso?.Dispose();
        ownedBlueNoise?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RestirRootConstants
    {
        public uint ParamsSrv;
        public uint FrameCameraSrv;
        public uint LightBufSrv;
        public uint HdrUav;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RestirParamsGpu
    {
        public uint DepthSrv;
        public uint NormalRoughnessSrv;
        public uint AlbedoMetallicSrv;
        public uint VelocitySrv;

        public uint BlueNoiseSrv;
        public uint PrevDepthSrv;
        public uint PrevDepthUav;
        public uint PrevNormalSrv;

        public uint PrevNormalUav;
        public uint PrevReservoirSrv;
        public uint SpatialReservoirSrv;
        public uint SpatialReservoirUav;

        public uint CurrReservoirUav;
        public uint Width;
        public uint Height;
        public uint LightCount;

        public uint FrameIndex;
        public uint HasHistory;
        public float ZNear;
        public float ZFar;

        public uint OutputMode;
        public uint FullWidth;
        public uint FullHeight;
        public uint Scale;

        public uint GpuLightBufSrv;
        public uint GpuLightCountSrv;
        public uint GpuLightCapacity;
        public uint PadGpuLight;
    }
}
