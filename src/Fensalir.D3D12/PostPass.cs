using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.D3D12;

/// <summary>
/// Transforms HDR <see cref="Format.R16G16B16A16_Float"/> scene color through separable Gaussian bloom
/// and OpenColorIO ACES 2.0 tonemapping into the <see cref="Format.B8G8R8A8_UNorm"/> backbuffer.
/// </summary>
public sealed unsafe class PostPass : IDisposable
{
    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? bloomPso;
    private readonly ID3D12PipelineState? tonemapPso;
    private BindlessSampler linearClampSampler = BindlessSampler.Invalid;

    private readonly uint width;
    private readonly uint height;
    private readonly uint bloomWidth;
    private readonly uint bloomHeight;

    private readonly D3D12TrackedResource? bloomA;
    private readonly D3D12TrackedResource? bloomB;
    private BindlessSrv bloomASrv = BindlessSrv.Invalid;
    private BindlessUav bloomAUav = BindlessUav.Invalid;
    private BindlessSrv bloomBSrv = BindlessSrv.Invalid;
    private BindlessUav bloomBUav = BindlessUav.Invalid;

    public PostPass(FensalirDevice fensalirDevice, BindlessHeap bindless, uint width, uint height)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        this.width = Math.Max(1u, width);
        this.height = Math.Max(1u, height);
        bloomWidth = Math.Max(1u, this.width / 2u);
        bloomHeight = Math.Max(1u, this.height / 2u);

        try
        {
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var bloomCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "Bloom.cs.hlsl"), "main", DxcShaderCompiler.DefaultComputeProfile);
            var fullscreenVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ProofPresent.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var tonemapPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "Tonemap.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

            bloomPso = fensalirDevice.Device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = bloomCs.ToArray(),
            });
            bloomPso.Name = "Fensalir.BloomPso";

            tonemapPso = fensalirDevice.Device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = fullscreenVs.ToArray(),
                PixelShader = tonemapPs.ToArray(),
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = DepthStencilDescription.None,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [FensalirDevice.BackBufferFormat],
                SampleDescription = new SampleDescription(1, 0),
            });
            tonemapPso.Name = "Fensalir.TonemapAces2Pso";

            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);

            (bloomA, bloomASrv, bloomAUav) = CreateBloomTarget(fensalirDevice.Device, bloomWidth, bloomHeight, "Fensalir.BloomA");
            (bloomB, bloomBSrv, bloomBUav) = CreateBloomTarget(fensalirDevice.Device, bloomWidth, bloomHeight, "Fensalir.BloomB");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Record(
        ID3D12GraphicsCommandList commandList,
        D3D12TrackedResource hdrSource,
        BindlessSrv hdrSrv,
        CpuDescriptorHandle dstRtv,
        float exposure = 1.15f,
        float bloomIntensity = 0.28f,
        float bloomThreshold = 1.0f,
        float bloomKnee = 0.5f)
        => Record(commandList, hdrSource, hdrSrv, dstRtv, exposure, bloomIntensity, bloomThreshold, bloomKnee, PostEffectsParams.None);

    public void Record(
        ID3D12GraphicsCommandList commandList,
        D3D12TrackedResource hdrSource,
        BindlessSrv hdrSrv,
        CpuDescriptorHandle dstRtv,
        float exposure,
        float bloomIntensity,
        float bloomThreshold,
        float bloomKnee,
        in PostEffectsParams effects)
    {
        bindless.Bind(commandList);

        // Transition HDR scene color for compute + pixel sampling.
        hdrSource.Transition(commandList, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);

        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(bloomPso!);

        var groupsX = (bloomWidth + 7u) / 8u;
        var groupsY = (bloomHeight + 7u) / 8u;

        // Pass 1: threshold + downsample hdr -> bloomA
        // Convert bloom threshold/knee into pre-exposure HDR space so bloom stays exposure-invariant.
        var safeExposure = SanitizeExposure(exposure);
        var invExp = 1.0f / safeExposure;
        var safeThreshold = Math.Max(SanitizeFinite(bloomThreshold), 0f);
        var safeKnee = Math.Max(SanitizeFinite(bloomKnee), 0f);
        bloomA!.Transition(commandList, ResourceStates.UnorderedAccess);
        var c0 = new BloomConstants
        {
            InputSrv = hdrSrv.Index,
            OutputUav = bloomAUav.Index,
            SamplerIdx = linearClampSampler.Index,
            OutWidth = bloomWidth,
            OutHeight = bloomHeight,
            Mode = 0,
            Threshold = safeThreshold * invExp,
            Knee = safeKnee * invExp,
        };
        commandList.SetComputeRoot32BitConstants(0, 8, &c0, 0);
        commandList.Dispatch(groupsX, groupsY, 1);

        // Pass 2: horizontal blur bloomA -> bloomB
        bloomA.Transition(commandList, ResourceStates.NonPixelShaderResource);
        bloomB!.Transition(commandList, ResourceStates.UnorderedAccess);
        var c1 = c0 with { InputSrv = bloomASrv.Index, OutputUav = bloomBUav.Index, Mode = 1 };
        commandList.SetComputeRoot32BitConstants(0, 8, &c1, 0);
        commandList.Dispatch(groupsX, groupsY, 1);

        // Pass 3: vertical blur bloomB -> bloomA
        bloomB.Transition(commandList, ResourceStates.NonPixelShaderResource);
        bloomA.Transition(commandList, ResourceStates.UnorderedAccess);
        var c2 = c0 with { InputSrv = bloomBSrv.Index, OutputUav = bloomAUav.Index, Mode = 2 };
        commandList.SetComputeRoot32BitConstants(0, 8, &c2, 0);
        commandList.Dispatch(groupsX, groupsY, 1);

        // Composite bloom + ACES 2.0 tonemap onto backbuffer
        bloomA.Transition(commandList, ResourceStates.PixelShaderResource);

        commandList.OMSetRenderTargets(dstRtv);
        commandList.RSSetViewport(new Viewport(0, 0, width, height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)width, (int)height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(tonemapPso!);

        var tc = BuildTonemapConstants(
            hdrSrv.Index,
            bloomASrv.Index,
            linearClampSampler.Index,
            safeExposure,
            bloomIntensity,
            in effects);
        commandList.SetGraphicsRoot32BitConstants(0, 16, &tc, 0);
        commandList.DrawInstanced(3, 1, 0, 0);
    }

    internal static TonemapConstants BuildTonemapConstants(
        uint hdrSrv,
        uint bloomSrv,
        uint samplerIdx,
        float exposure,
        float bloomIntensity,
        in PostEffectsParams effects)
    {
        var blueNoiseIdx = effects.BlueNoiseSrv is { IsValid: true } srv
            ? srv.Index
            : BindlessSrv.InvalidIndex;

        return new TonemapConstants
        {
            HdrSrv = hdrSrv,
            BloomSrv = bloomSrv,
            SamplerIdx = samplerIdx,
            Exposure = SanitizeExposure(exposure),
            BloomIntensity = bloomIntensity,
            FilmGrainIntensity = Math.Clamp(SanitizeFinite(effects.FilmGrainIntensity), 0f, 1f),
            VignetteIntensity = Math.Clamp(SanitizeFinite(effects.VignetteIntensity), 0f, 1f),
            VignetteSmoothness = SanitizeFinite(effects.VignetteSmoothness),
            ScreenWobbleAmplitude = Math.Clamp(SanitizeFinite(effects.ScreenWobbleAmplitude), 0f, 0.25f),
            ScreenWobbleFrequency = Math.Clamp(SanitizeFinite(effects.ScreenWobbleFrequency), -256f, 256f),
            ScreenWobblePhase = SanitizeFinite(effects.ScreenWobblePhase),
            FrameIndex = effects.FrameIndex,
            TimeSeconds = SanitizeFinite(effects.TimeSeconds),
            BlueNoiseSrv = blueNoiseIdx,
            Pad0 = 0u,
            Pad1 = 0u,
        };
    }

    private static float SanitizeFinite(float value) => float.IsFinite(value) ? value : 0f;

    internal static float SanitizeExposure(float exposure) =>
        float.IsFinite(exposure) ? Math.Max(exposure, 1e-4f) : 1.0f;

    private (D3D12TrackedResource Resource, BindlessSrv Srv, BindlessUav Uav) CreateBloomTarget(
        ID3D12Device device,
        uint w,
        uint h,
        string name)
    {
        var desc = ResourceDescription.Texture2D(
            Format.R16G16B16A16_Float,
            w,
            h,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.AllowUnorderedAccess);
        var res = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.UnorderedAccess);
        var tracked = new D3D12TrackedResource(res, ResourceStates.UnorderedAccess, name);
        var srv = BindlessSrv.Invalid;
        var uav = BindlessUav.Invalid;
        try
        {
            srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
            {
                Format = Format.R16G16B16A16_Float,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
            });
            uav = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
            {
                Format = Format.R16G16B16A16_Float,
                ViewDimension = UnorderedAccessViewDimension.Texture2D,
                Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
            });
            return (tracked, srv, uav);
        }
        catch
        {
            if (uav.IsValid) bindless.Free(uav);
            if (srv.IsValid) bindless.Free(srv);
            tracked.Dispose();
            throw;
        }
    }

    private bool disposed;

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        if (bloomASrv.IsValid)
        {
            bindless.Free(bloomASrv);
            bloomASrv = BindlessSrv.Invalid;
        }
        if (bloomAUav.IsValid)
        {
            bindless.Free(bloomAUav);
            bloomAUav = BindlessUav.Invalid;
        }
        if (bloomBSrv.IsValid)
        {
            bindless.Free(bloomBSrv);
            bloomBSrv = BindlessSrv.Invalid;
        }
        if (bloomBUav.IsValid)
        {
            bindless.Free(bloomBUav);
            bloomBUav = BindlessUav.Invalid;
        }
        bloomA?.Dispose();
        bloomB?.Dispose();
        if (linearClampSampler.IsValid)
        {
            bindless.Free(linearClampSampler);
            linearClampSampler = BindlessSampler.Invalid;
        }
        tonemapPso?.Dispose();
        bloomPso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct BloomConstants(
        uint InputSrv,
        uint OutputUav,
        uint SamplerIdx,
        uint OutWidth,
        uint OutHeight,
        uint Mode,
        float Threshold,
        float Knee);

    [StructLayout(LayoutKind.Sequential)]
    internal struct TonemapConstants
    {
        public uint HdrSrv;
        public uint BloomSrv;
        public uint SamplerIdx;
        public float Exposure;
        public float BloomIntensity;
        public float FilmGrainIntensity;
        public float VignetteIntensity;
        public float VignetteSmoothness;
        public float ScreenWobbleAmplitude;
        public float ScreenWobbleFrequency;
        public float ScreenWobblePhase;
        public uint FrameIndex;
        public float TimeSeconds;
        public uint BlueNoiseSrv;
        public uint Pad0;
        public uint Pad1;
    }
}

/// <summary>
/// Optional post-processing effect controls packed into <see cref="PostPass"/> tonemap constants.
/// Intensities/amplitudes &lt;= 0.001f bypass their corresponding shader branch cleanly.
/// </summary>
public readonly record struct PostEffectsParams
{
    public float FilmGrainIntensity { get; init; } = 0f;
    public float VignetteIntensity { get; init; } = 0f;
    public float VignetteSmoothness { get; init; } = 0.5f;
    public float ScreenWobbleAmplitude { get; init; } = 0f;
    public float ScreenWobbleFrequency { get; init; } = 12.0f;
    public float ScreenWobblePhase { get; init; } = 0f;
    public uint FrameIndex { get; init; } = 0u;
    public float TimeSeconds { get; init; } = 0f;
    public BindlessSrv? BlueNoiseSrv { get; init; } = null;

    public PostEffectsParams()
    {
    }

    public static PostEffectsParams None => new();
}
