using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// SM 6.6 bindless SVGF spatiotemporal À-Trous denoiser for <see cref="RestirDiPass"/>.
/// Smooths 1-spp visibility noise in demodulated direct irradiance space while preserving
/// sharp contact/pillar shadow edges, depth silhouettes, and full-frequency albedo detail.
/// Three compute dispatches:
/// 1. <c>TemporalAccumulate</c>: 2×2 bilateral bilinear reprojection + 3×3 neighborhood clamping + moments/variance tracking + history snapshot.
/// 2. <c>ATrousFilter</c>: 4× 5×5 B3-spline wavelet passes (step = 1, 2, 4, 8) with plane-distance/normal/luminance-variance edge stopping and 1st-pass history feedback.
/// 3. <c>ReModulateAndComposite</c>: re-multiplies by <c>max(lerp(albedo, 1, metallic), 0.05)</c> and adds into <see cref="PbrMeshPass.HdrColorUav"/>.
/// </summary>
public sealed unsafe class RestirDenoiserPass : IDisposable
{
    private readonly BindlessHeap bindless;
    private readonly int frameCount;

    private readonly ID3D12PipelineState? temporalPso;
    private readonly ID3D12PipelineState? aTrousPso;
    private readonly ID3D12PipelineState? compositePso;

    private D3D12TrackedResource? rawTex;
    private BindlessSrv rawSrv = BindlessSrv.Invalid;
    private BindlessUav rawUav = BindlessUav.Invalid;

    private readonly D3D12TrackedResource?[] historyTex = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] historySrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] historyUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private readonly D3D12TrackedResource?[] momentsTex = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] momentsSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] momentsUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private readonly D3D12TrackedResource?[] pingPongTex = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] pingPongSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] pingPongUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private readonly D3D12TrackedResource?[] prevDepthTex = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] prevDepthSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] prevDepthUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private readonly D3D12TrackedResource?[] prevNormalTex = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] prevNormalSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] prevNormalUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private readonly ID3D12Resource?[] paramsBuffers;
    private readonly BindlessSrv[] paramsSrvs;

    private int currIdx;
    private bool hasHistory;
    private bool disposed;

    public RestirDenoiserPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint width,
        uint height,
        int frameCount = FrameRing.DefaultFrameCount,
        RestirScale scale = RestirScale.Full)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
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
        this.frameCount = frameCount;

        paramsBuffers = new ID3D12Resource?[frameCount];
        paramsSrvs = new BindlessSrv[frameCount];
        Array.Fill(paramsSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var csPath = Path.Combine(shaderDir, "RestirDenoise.cs.hlsl");

            var csTemporal = compiler.LoadOrCompile(csPath, "TemporalAccumulate", DxcShaderCompiler.DefaultComputeProfile);
            var csATrous = compiler.LoadOrCompile(csPath, "ATrousFilter", DxcShaderCompiler.DefaultComputeProfile);
            var csComposite = compiler.LoadOrCompile(csPath, "ReModulateAndComposite", DxcShaderCompiler.DefaultComputeProfile);

            temporalPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = csTemporal.ToArray(),
            });
            temporalPso.Name = "Fensalir.RestirDenoiser.TemporalAccumulatePso";

            aTrousPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = csATrous.ToArray(),
            });
            aTrousPso.Name = "Fensalir.RestirDenoiser.ATrousFilterPso";

            compositePso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = csComposite.ToArray(),
            });
            compositePso.Name = "Fensalir.RestirDenoiser.ReModulateAndCompositePso";

            (rawTex, rawSrv, rawUav) = CreateTex2D(device, Format.R16G16B16A16_Float, "Fensalir.RestirDenoise.Raw");

            for (var i = 0; i < 2; i++)
            {
                (historyTex[i], historySrvs[i], historyUavs[i]) = CreateTex2D(
                    device, Format.R16G16B16A16_Float, $"Fensalir.RestirDenoise.History[{i}]");
                (momentsTex[i], momentsSrvs[i], momentsUavs[i]) = CreateTex2D(
                    device, Format.R16G16_Float, $"Fensalir.RestirDenoise.Moments[{i}]");
                (pingPongTex[i], pingPongSrvs[i], pingPongUavs[i]) = CreateTex2D(
                    device, Format.R16G16B16A16_Float, $"Fensalir.RestirDenoise.PingPong[{i}]");
                (prevDepthTex[i], prevDepthSrvs[i], prevDepthUavs[i]) = CreateTex2D(
                    device, Format.R32_Float, $"Fensalir.RestirDenoise.PrevDepth[{i}]");
                (prevNormalTex[i], prevNormalSrvs[i], prevNormalUavs[i]) = CreateTex2D(
                    device, Format.R16G16B16A16_Float, $"Fensalir.RestirDenoise.PrevNormal[{i}]");
            }

            var paramsStride = (uint)Unsafe.SizeOf<RestirDenoiseParamsGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var pb = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(paramsStride),
                    ResourceStates.GenericRead);
                pb.Name = $"Fensalir.RestirDenoise.Params[{i}]";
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
    public uint DenoiseWidth => Width;
    public uint DenoiseHeight => Height;
    public RestirScale Scale { get; }

    public D3D12TrackedResource RawTarget => rawTex!;
    public BindlessSrv RawSrv => rawSrv;
    public BindlessUav RawUav => rawUav;

    public void ResetHistory()
    {
        hasHistory = false;
        currIdx = 0;
    }

    /// <summary>
    /// Transitions the internal raw irradiance target to <see cref="ResourceStates.UnorderedAccess"/>
    /// so <see cref="RestirDiPass.Record"/> can write directly into <see cref="RawUav"/>.
    /// </summary>
    public void PrepareRawTarget(ID3D12GraphicsCommandList cmd)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        rawTex!.Transition(cmd, ResourceStates.UnorderedAccess);
    }

    /// <summary>
    /// Runs temporal accumulation, 4× À-Trous wavelet passes (step = 1, 2, 4, 8) with 1st-pass history feedback,
    /// and re-modulated additive composite into <see cref="PbrMeshPass.HdrColorUav"/>.
    /// Leaves <see cref="PbrMeshPass.HdrColor"/> in <see cref="ResourceStates.UnorderedAccess"/>
    /// ready for <see cref="VolumetricPass.RecordResolve"/> or <see cref="TaaPass.Record"/>.
    /// </summary>
    public void Record(
        ID3D12GraphicsCommandList cmd,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        float? zNear = null,
        float? zFar = null,
        bool demodulateAlbedo = true,
        BindlessSrv? frameCameraSrv = null,
        RestirDiPass? sourcePass = null,
        RestirScale? expectedScale = null)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        ValidateScale(sourcePass, expectedScale);

        var resolvedCamSrv = frameCameraSrv ?? pbrPass.GetFrameCameraSrv(frameSlotIndex);
        var (derivedNear, derivedFar) = pbrPass.GetFrameCameraPlanes(frameSlotIndex, resolvedCamSrv);
        var resolvedNear = zNear is { } zn && float.IsFinite(zn) && zn > 1e-5f ? zn : derivedNear;
        var resolvedFar = zFar is { } zf && float.IsFinite(zf) && zf > resolvedNear ? zf : MathF.Max(derivedFar, resolvedNear + 1.0f);
        var prevIdx = 1 - currIdx;
        var p = new RestirDenoiseParamsGpu
        {
            DepthSrv = pbrPass.DepthSrv.Index,
            NormalRoughnessSrv = pbrPass.NormalRoughnessSrv.Index,
            AlbedoMetallicSrv = pbrPass.AlbedoMetallicSrv.Index,
            VelocitySrv = pbrPass.VelocitySrv.Index,
            PrevDepthSrv = prevDepthSrvs[prevIdx].Index,
            PrevDepthUav = prevDepthUavs[currIdx].Index,
            PrevNormalSrv = prevNormalSrvs[prevIdx].Index,
            PrevNormalUav = prevNormalUavs[currIdx].Index,
            PrevHistorySrv = historySrvs[prevIdx].Index,
            CurrHistoryUav = historyUavs[currIdx].Index,
            PrevMomentsSrv = momentsSrvs[prevIdx].Index,
            CurrMomentsUav = momentsUavs[currIdx].Index,
            Width = Width,
            Height = Height,
            HasHistory = hasHistory ? 1u : 0u,
            DemodulateEnabled = demodulateAlbedo ? 1u : 0u,
            ZNear = resolvedNear,
            ZFar = resolvedFar,
            FrameCameraSrv = resolvedCamSrv.IsValid ? resolvedCamSrv.Index : uint.MaxValue,
            CurrNormalSrv = prevNormalSrvs[currIdx].Index,
            FullWidth = FullWidth,
            FullHeight = FullHeight,
            Scale = (uint)Scale,
            CurrDepthSrv = prevDepthSrvs[currIdx].Index,
        };

        var pb = paramsBuffers[frameSlotIndex]!;
        var pMapped = (byte*)pb.Map<byte>(0);
        try
        {
            *(RestirDenoiseParamsGpu*)pMapped = p;
        }
        finally
        {
            pb.Unmap(0, null);
        }

        var paramsSrvIdx = paramsSrvs[frameSlotIndex].Index;
        var groupsX = (Width + 7u) / 8u;
        var groupsY = (Height + 7u) / 8u;

        // Ensure G-buffer inputs and raw irradiance are readable by compute.
        pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
        pbrPass.NormalRoughnessTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
        pbrPass.AlbedoMetallicTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
        pbrPass.VelocityTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
        rawTex!.Transition(cmd, ResourceStates.NonPixelShaderResource);

        // Pass 1: TemporalAccumulate (rawTex -> pingPong[0], updates history[currIdx] & moments[currIdx], snapshots depth/normal)
        historyTex[prevIdx]!.Transition(cmd, ResourceStates.NonPixelShaderResource);
        momentsTex[prevIdx]!.Transition(cmd, ResourceStates.NonPixelShaderResource);
        prevDepthTex[prevIdx]!.Transition(cmd, ResourceStates.NonPixelShaderResource);
        prevNormalTex[prevIdx]!.Transition(cmd, ResourceStates.NonPixelShaderResource);
        historyTex[currIdx]!.Transition(cmd, ResourceStates.UnorderedAccess);
        momentsTex[currIdx]!.Transition(cmd, ResourceStates.UnorderedAccess);
        prevDepthTex[currIdx]!.Transition(cmd, ResourceStates.UnorderedAccess);
        prevNormalTex[currIdx]!.Transition(cmd, ResourceStates.UnorderedAccess);
        pingPongTex[0]!.Transition(cmd, ResourceStates.UnorderedAccess);

        bindless.Bind(cmd);
        cmd.SetComputeRootSignature(bindless.RootSignature);
        cmd.SetPipelineState(temporalPso!);

        var rc = new DenoiseRootConstants
        {
            ParamsSrv = paramsSrvIdx,
            SrcSrv = rawSrv.Index,
            DstUav = pingPongUavs[0].Index,
            StepSize = 1u,
        };
        cmd.SetComputeRoot32BitConstants(0, 4, &rc, 0);
        cmd.Dispatch(groupsX, groupsY, 1);

        // Pass 2: ATrousFilter
        // Full-res: 4 passes (step = 1, 2, 4, 8 -> +/-16 full-res px).
        // Half-res: 3 passes (step = 1, 2, 4 -> +/-16 full-res px at 4x fewer pixels).
        // Transition currIdx depth/normal to SRV so ATrousFilter & bilateral upsample read coalesced denoise-res buffers.
        prevDepthTex[currIdx]!.Transition(cmd, ResourceStates.NonPixelShaderResource);
        prevNormalTex[currIdx]!.Transition(cmd, ResourceStates.NonPixelShaderResource);
        cmd.ResourceBarrierUnorderedAccessView(historyTex[currIdx]!.Resource);
        cmd.SetPipelineState(aTrousPso!);
        uint aTrousPasses = Scale == RestirScale.Half ? 3u : 4u;
        int src = 0;
        int dst = 1;
        for (uint iter = 0; iter < aTrousPasses; iter++)
        {
            uint step = 1u << (int)iter;
            pingPongTex[src]!.Transition(cmd, ResourceStates.NonPixelShaderResource);
            pingPongTex[dst]!.Transition(cmd, ResourceStates.UnorderedAccess);

            rc = new DenoiseRootConstants
            {
                ParamsSrv = paramsSrvIdx,
                SrcSrv = pingPongSrvs[src].Index,
                DstUav = pingPongUavs[dst].Index,
                StepSize = step,
            };
            cmd.SetComputeRoot32BitConstants(0, 4, &rc, 0);
            cmd.Dispatch(groupsX, groupsY, 1);

            (src, dst) = (dst, src);
        }

        // After aTrousPasses iterations, final filtered irradiance is in pingPongTex[src].
        pingPongTex[src]!.Transition(cmd, ResourceStates.NonPixelShaderResource);

        if (pbrPass.HdrColor.State == ResourceStates.UnorderedAccess)
        {
            cmd.ResourceBarrierUnorderedAccessView(pbrPass.HdrColor.Resource);
        }
        else
        {
            pbrPass.HdrColor.Transition(cmd, ResourceStates.UnorderedAccess);
        }

        // Pass 3: ReModulateAndComposite at full resolution (bilateral 2x2 upsample when Scale == Half).
        var fullGroupsX = (FullWidth + 7u) / 8u;
        var fullGroupsY = (FullHeight + 7u) / 8u;
        cmd.SetPipelineState(compositePso!);
        rc = new DenoiseRootConstants
        {
            ParamsSrv = paramsSrvIdx,
            SrcSrv = pingPongSrvs[src].Index,
            DstUav = pbrPass.HdrColorUav.Index,
            StepSize = 0u,
        };
        cmd.SetComputeRoot32BitConstants(0, 4, &rc, 0);
        cmd.Dispatch(fullGroupsX, fullGroupsY, 1);

        // Restore internal resources to Common.
        rawTex.Transition(cmd, ResourceStates.Common);
        historyTex[0]!.Transition(cmd, ResourceStates.Common);
        historyTex[1]!.Transition(cmd, ResourceStates.Common);
        momentsTex[0]!.Transition(cmd, ResourceStates.Common);
        momentsTex[1]!.Transition(cmd, ResourceStates.Common);
        pingPongTex[0]!.Transition(cmd, ResourceStates.Common);
        pingPongTex[1]!.Transition(cmd, ResourceStates.Common);
        prevDepthTex[0]!.Transition(cmd, ResourceStates.Common);
        prevDepthTex[1]!.Transition(cmd, ResourceStates.Common);
        prevNormalTex[0]!.Transition(cmd, ResourceStates.Common);
        prevNormalTex[1]!.Transition(cmd, ResourceStates.Common);

        hasHistory = true;
        currIdx = prevIdx;
    }

    internal void ValidateScale(RestirDiPass? sourcePass, RestirScale? expectedScale) =>
        ValidateCompatibility(
            Scale, Width, Height, FullWidth, FullHeight,
            expectedScale,
            sourcePass?.Scale, sourcePass?.Width, sourcePass?.Height, sourcePass?.FullWidth, sourcePass?.FullHeight);

    internal static void ValidateCompatibility(
        RestirScale denoiserScale,
        uint denoiserWidth,
        uint denoiserHeight,
        uint denoiserFullWidth,
        uint denoiserFullHeight,
        RestirScale? expectedScale,
        RestirScale? sourceScale = null,
        uint? sourceWidth = null,
        uint? sourceHeight = null,
        uint? sourceFullWidth = null,
        uint? sourceFullHeight = null)
    {
        if (expectedScale.HasValue && expectedScale.Value != denoiserScale)
        {
            throw new InvalidOperationException(
                $"RestirDenoiserPass scale mismatch: denoiser scale is {denoiserScale} ({denoiserWidth}x{denoiserHeight}), expected {expectedScale.Value}.");
        }
        if (sourceScale.HasValue &&
            (sourceScale.Value != denoiserScale ||
             sourceWidth != denoiserWidth ||
             sourceHeight != denoiserHeight ||
             sourceFullWidth != denoiserFullWidth ||
             sourceFullHeight != denoiserFullHeight))
        {
            throw new InvalidOperationException(
                $"RestirDenoiserPass mismatch with RestirDiPass: denoiser is {denoiserScale} ({denoiserWidth}x{denoiserHeight}, full {denoiserFullWidth}x{denoiserFullHeight}), " +
                $"but RestirDiPass is {sourceScale} ({sourceWidth}x{sourceHeight}, full {sourceFullWidth}x{sourceFullHeight}).");
        }
    }

    private (D3D12TrackedResource Tex, BindlessSrv Srv, BindlessUav Uav) CreateTex2D(
        ID3D12Device device, Format format, string name)
    {
        var res = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(
                format, Width, Height, arraySize: 1, mipLevels: 1,
                sampleCount: 1, sampleQuality: 0, flags: ResourceFlags.AllowUnorderedAccess),
            ResourceStates.Common);
        var tracked = new D3D12TrackedResource(res, ResourceStates.Common, name);
        var srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
        var uav = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
        {
            Format = format,
            ViewDimension = UnorderedAccessViewDimension.Texture2D,
            Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
        });
        return (tracked, srv, uav);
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
        }

        if (rawUav.IsValid) { bindless.Free(rawUav); rawUav = BindlessUav.Invalid; }
        if (rawSrv.IsValid) { bindless.Free(rawSrv); rawSrv = BindlessSrv.Invalid; }
        rawTex?.Dispose();
        rawTex = null;

        for (var i = 0; i < 2; i++)
        {
            if (historyUavs[i].IsValid) { bindless.Free(historyUavs[i]); historyUavs[i] = BindlessUav.Invalid; }
            if (historySrvs[i].IsValid) { bindless.Free(historySrvs[i]); historySrvs[i] = BindlessSrv.Invalid; }
            historyTex[i]?.Dispose();
            historyTex[i] = null;

            if (momentsUavs[i].IsValid) { bindless.Free(momentsUavs[i]); momentsUavs[i] = BindlessUav.Invalid; }
            if (momentsSrvs[i].IsValid) { bindless.Free(momentsSrvs[i]); momentsSrvs[i] = BindlessSrv.Invalid; }
            momentsTex[i]?.Dispose();
            momentsTex[i] = null;

            if (pingPongUavs[i].IsValid) { bindless.Free(pingPongUavs[i]); pingPongUavs[i] = BindlessUav.Invalid; }
            if (pingPongSrvs[i].IsValid) { bindless.Free(pingPongSrvs[i]); pingPongSrvs[i] = BindlessSrv.Invalid; }
            pingPongTex[i]?.Dispose();
            pingPongTex[i] = null;

            if (prevDepthUavs[i].IsValid) { bindless.Free(prevDepthUavs[i]); prevDepthUavs[i] = BindlessUav.Invalid; }
            if (prevDepthSrvs[i].IsValid) { bindless.Free(prevDepthSrvs[i]); prevDepthSrvs[i] = BindlessSrv.Invalid; }
            prevDepthTex[i]?.Dispose();
            prevDepthTex[i] = null;

            if (prevNormalUavs[i].IsValid) { bindless.Free(prevNormalUavs[i]); prevNormalUavs[i] = BindlessUav.Invalid; }
            if (prevNormalSrvs[i].IsValid) { bindless.Free(prevNormalSrvs[i]); prevNormalSrvs[i] = BindlessSrv.Invalid; }
            prevNormalTex[i]?.Dispose();
            prevNormalTex[i] = null;
        }

        compositePso?.Dispose();
        aTrousPso?.Dispose();
        temporalPso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DenoiseRootConstants
    {
        public uint ParamsSrv;
        public uint SrcSrv;
        public uint DstUav;
        public uint StepSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RestirDenoiseParamsGpu
    {
        public uint DepthSrv;
        public uint NormalRoughnessSrv;
        public uint AlbedoMetallicSrv;
        public uint VelocitySrv;

        public uint PrevDepthSrv;
        public uint PrevDepthUav;
        public uint PrevNormalSrv;
        public uint PrevNormalUav;

        public uint PrevHistorySrv;
        public uint CurrHistoryUav;
        public uint PrevMomentsSrv;
        public uint CurrMomentsUav;

        public uint Width;
        public uint Height;
        public uint HasHistory;
        public uint DemodulateEnabled;

        public float ZNear;
        public float ZFar;
        public uint FrameCameraSrv;
        public uint CurrNormalSrv;

        public uint FullWidth;
        public uint FullHeight;
        public uint Scale;
        public uint CurrDepthSrv;
    }
}
