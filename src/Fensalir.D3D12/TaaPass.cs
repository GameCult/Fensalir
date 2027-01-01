using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Halton-jittered Temporal Anti-Aliasing (TAA) with closest-depth 3x3 velocity dilation,
/// sky camera reprojection, YCoCg 3x3 variance clipping, ping-pong HDR history, and
/// lightweight FidelityFX-style RCAS sharpening before <see cref="PostPass"/>.
/// </summary>
public sealed unsafe class TaaPass : IDisposable
{
    public const int HaltonSequenceLength = 16;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? taaPso;
    private readonly ID3D12PipelineState? rcasPso;
    private BindlessSampler linearClampSampler = BindlessSampler.Invalid;

    private readonly D3D12TrackedResource?[] historyTargets = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] historySrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] historyUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private readonly D3D12TrackedResource?[] verseIdHistory = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] verseIdHistorySrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] verseIdHistoryUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private D3D12TrackedResource? rcasOutput;
    private BindlessSrv rcasOutputSrv = BindlessSrv.Invalid;
    private BindlessUav rcasOutputUav = BindlessUav.Invalid;

    private int activeHistoryIndex;
    private bool hasHistory;
    private bool disposed;

    /// <summary>
    /// Computes a deterministic 16-sample Halton (2, 3) sub-pixel jitter offset in [-0.5, 0.5] pixels.
    /// </summary>
    public static Vector2 GetJitterPixels(int frameIndex)
    {
        var idx = ((frameIndex % HaltonSequenceLength) + HaltonSequenceLength) % HaltonSequenceLength + 1;
        var jx = Halton(idx, 2) - 0.5f;
        var jy = Halton(idx, 3) - 0.5f;
        return new Vector2(jx, jy);
    }

    /// <summary>
    /// Converts a sub-pixel jitter offset to NDC space (top-left origin, Y flipped).
    /// </summary>
    public static Vector2 JitterPixelsToNdc(Vector2 jitterPixels, uint width, uint height)
    {
        var w = Math.Max(1u, width);
        var h = Math.Max(1u, height);
        return new Vector2(
            (jitterPixels.X * 2.0f) / w,
            (-jitterPixels.Y * 2.0f) / h);
    }

    /// <summary>
    /// Applies a sub-pixel jitter offset to a row-vector perspective projection matrix.
    /// Works with Reverse-Z right-handed perspective (<c>M34 == -1</c>).
    /// </summary>
    public static Matrix4x4 ApplyProjectionJitter(Matrix4x4 proj, Vector2 jitterPixels, uint width, uint height)
    {
        var jitterNdc = JitterPixelsToNdc(jitterPixels, width, height);
        var jittered = proj;
        jittered.M31 += jitterNdc.X * proj.M34;
        jittered.M32 += jitterNdc.Y * proj.M34;
        return jittered;
    }

    public TaaPass(FensalirDevice fensalirDevice, BindlessHeap bindless, uint width, uint height)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        Width = Math.Max(1u, width);
        Height = Math.Max(1u, height);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var taaCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "Taa.cs.hlsl"), "main", DxcShaderCompiler.DefaultComputeProfile);
            var rcasCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "Rcas.cs.hlsl"), "main", DxcShaderCompiler.DefaultComputeProfile);

            taaPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = taaCs.ToArray(),
            });
            taaPso.Name = "Fensalir.TaaPso";

            rcasPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = rcasCs.ToArray(),
            });
            rcasPso.Name = "Fensalir.RcasPso";

            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);

            (historyTargets[0], historySrvs[0], historyUavs[0]) = CreateHdrTarget(device, Width, Height, "Fensalir.TaaHistory[0]");
            (historyTargets[1], historySrvs[1], historyUavs[1]) = CreateHdrTarget(device, Width, Height, "Fensalir.TaaHistory[1]");
            (verseIdHistory[0], verseIdHistorySrvs[0], verseIdHistoryUavs[0]) = CreateTexture2DTarget(device, Format.R8_UInt, Width, Height, "Fensalir.TaaVerseHistory[0]");
            (verseIdHistory[1], verseIdHistorySrvs[1], verseIdHistoryUavs[1]) = CreateTexture2DTarget(device, Format.R8_UInt, Width, Height, "Fensalir.TaaVerseHistory[1]");
            (rcasOutput, rcasOutputSrv, rcasOutputUav) = CreateHdrTarget(device, Width, Height, "Fensalir.TaaRcasOutput");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public uint Width { get; }
    public uint Height { get; }
    public D3D12TrackedResource ResolvedHdr => historyTargets[activeHistoryIndex]!;
    public BindlessSrv ResolvedHdrSrv => historySrvs[activeHistoryIndex];
    public D3D12TrackedResource OutputHdr => rcasOutput!;
    public BindlessSrv OutputSrv => rcasOutputSrv;

    public void ResetHistory()
    {
        hasHistory = false;
    }

    /// <summary>
    /// Runs TAA resolve (ping-pong history) followed by RCAS sharpening.
    /// Outputs are left ready for <see cref="PostPass"/> sampling.
    /// </summary>
    public void Record(
        ID3D12GraphicsCommandList commandList,
        BindlessSrv frameCameraSrv,
        D3D12TrackedResource currentHdr,
        BindlessSrv currentHdrSrv,
        D3D12TrackedResource depthTarget,
        BindlessSrv depthSrv,
        D3D12TrackedResource velocityTarget,
        BindlessSrv velocitySrv,
        uint frameIndex,
        float alpha = 0.10f,
        float varianceGamma = 1.15f,
        float rcasSharpness = 0.30f,
        BindlessSrv? verseIdSrv = null)
    {
        var prevIndex = activeHistoryIndex;
        var nextIndex = 1 - prevIndex;
        activeHistoryIndex = nextIndex;

        var effectiveFrameIndex = hasHistory ? Math.Max(1u, frameIndex) : 0u;
        hasHistory = true;

        var prevHistory = historyTargets[prevIndex]!;
        var nextHistory = historyTargets[nextIndex]!;
        var prevHistorySrv = historySrvs[prevIndex];
        var nextHistoryUav = historyUavs[nextIndex];
        var nextHistorySrv = historySrvs[nextIndex];

        var hasVerse = verseIdSrv is { IsValid: true };
        var prevVerse = verseIdHistory[prevIndex]!;
        var nextVerse = verseIdHistory[nextIndex]!;
        if (hasVerse)
        {
            prevVerse.Transition(commandList, ResourceStates.NonPixelShaderResource);
            nextVerse.Transition(commandList, ResourceStates.UnorderedAccess);
        }

        currentHdr.Transition(commandList, ResourceStates.NonPixelShaderResource);
        depthTarget.Transition(commandList, ResourceStates.NonPixelShaderResource);
        velocityTarget.Transition(commandList, ResourceStates.NonPixelShaderResource);
        prevHistory.Transition(commandList, ResourceStates.NonPixelShaderResource);
        nextHistory.Transition(commandList, ResourceStates.UnorderedAccess);

        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(taaPso!);

        var groupsX = (Width + 7u) / 8u;
        var groupsY = (Height + 7u) / 8u;

        var taaRc = new TaaRootConstants
        {
            FrameCameraSrv = frameCameraSrv.Index,
            CurrentHdrSrv = currentHdrSrv.Index,
            HistoryHdrSrv = prevHistorySrv.Index,
            DepthSrv = depthSrv.Index,
            VelocitySrv = velocitySrv.Index,
            OutputUav = nextHistoryUav.Index,
            ClampSamplerIdx = linearClampSampler.Index,
            Width = Width,
            Height = Height,
            FrameIndex = effectiveFrameIndex,
            Alpha = alpha,
            VarianceGamma = varianceGamma,
            CurrVerseSrv = hasVerse ? verseIdSrv!.Value.Index : uint.MaxValue,
            PrevVerseSrv = hasVerse ? verseIdHistorySrvs[prevIndex].Index : uint.MaxValue,
            OutVerseUav = hasVerse ? verseIdHistoryUavs[nextIndex].Index : uint.MaxValue,
        };
        commandList.SetComputeRoot32BitConstants(0, 15, &taaRc, 0);
        commandList.Dispatch(groupsX, groupsY, 1);

        // RCAS sharpening: nextHistory -> rcasOutput
        nextHistory.Transition(commandList, ResourceStates.NonPixelShaderResource);
        rcasOutput!.Transition(commandList, ResourceStates.UnorderedAccess);

        commandList.SetPipelineState(rcasPso!);
        var rcasRc = new RcasRootConstants
        {
            InputSrv = nextHistorySrv.Index,
            OutputUav = rcasOutputUav.Index,
            Width = Width,
            Height = Height,
            Sharpness = rcasSharpness,
        };
        commandList.SetComputeRoot32BitConstants(0, 8, &rcasRc, 0);
        commandList.Dispatch(groupsX, groupsY, 1);

        rcasOutput.Transition(commandList, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
    }

    private (D3D12TrackedResource Resource, BindlessSrv Srv, BindlessUav Uav) CreateHdrTarget(
        ID3D12Device device,
        uint w,
        uint h,
        string name) =>
        CreateTexture2DTarget(device, PbrMeshPass.HdrFormat, w, h, name);

    private (D3D12TrackedResource Resource, BindlessSrv Srv, BindlessUav Uav) CreateTexture2DTarget(
        ID3D12Device device,
        Format format,
        uint w,
        uint h,
        string name)
    {
        var desc = ResourceDescription.Texture2D(
            format,
            w,
            h,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.AllowUnorderedAccess);
        var res = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.NonPixelShaderResource);
        var tracked = new D3D12TrackedResource(res, ResourceStates.NonPixelShaderResource, name);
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

    private static float Halton(int index, int radix)
    {
        var f = 1.0f;
        var r = 0.0f;
        var i = index;
        while (i > 0)
        {
            f /= radix;
            r += f * (i % radix);
            i /= radix;
        }
        return r;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (rcasOutputSrv.IsValid)
        {
            bindless.Free(rcasOutputSrv);
            rcasOutputSrv = BindlessSrv.Invalid;
        }
        if (rcasOutputUav.IsValid)
        {
            bindless.Free(rcasOutputUav);
            rcasOutputUav = BindlessUav.Invalid;
        }
        rcasOutput?.Dispose();
        rcasOutput = null;

        for (var i = 0; i < 2; i++)
        {
            if (verseIdHistorySrvs[i].IsValid)
            {
                bindless.Free(verseIdHistorySrvs[i]);
                verseIdHistorySrvs[i] = BindlessSrv.Invalid;
            }
            if (verseIdHistoryUavs[i].IsValid)
            {
                bindless.Free(verseIdHistoryUavs[i]);
                verseIdHistoryUavs[i] = BindlessUav.Invalid;
            }
            verseIdHistory[i]?.Dispose();
            verseIdHistory[i] = null;

            if (historySrvs[i].IsValid)
            {
                bindless.Free(historySrvs[i]);
                historySrvs[i] = BindlessSrv.Invalid;
            }
            if (historyUavs[i].IsValid)
            {
                bindless.Free(historyUavs[i]);
                historyUavs[i] = BindlessUav.Invalid;
            }
            historyTargets[i]?.Dispose();
            historyTargets[i] = null;
        }

        if (linearClampSampler.IsValid)
        {
            bindless.Free(linearClampSampler);
            linearClampSampler = BindlessSampler.Invalid;
        }

        rcasPso?.Dispose();
        taaPso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TaaRootConstants
    {
        public uint FrameCameraSrv;
        public uint CurrentHdrSrv;
        public uint HistoryHdrSrv;
        public uint DepthSrv;
        public uint VelocitySrv;
        public uint OutputUav;
        public uint ClampSamplerIdx;
        public uint Width;
        public uint Height;
        public uint FrameIndex;
        public float Alpha;
        public float VarianceGamma;
        public uint CurrVerseSrv;
        public uint PrevVerseSrv;
        public uint OutVerseUav;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RcasRootConstants
    {
        public uint InputSrv;
        public uint OutputUav;
        public uint Width;
        public uint Height;
        public float Sharpness;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }
}
