using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Async Compute Ground-Truth Ambient Occlusion (GTAO) + separable depth-aware bilateral blur.
/// All outputs are created in <see cref="ResourceStates.Common"/> and leave Compute work in
/// <see cref="ResourceStates.Common"/> for clean DirectQueue consumption.
/// </summary>
public sealed unsafe class GtaoPass : IDisposable
{
    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? gtaoPso;
    private readonly ID3D12PipelineState? blurPso;

    private D3D12TrackedResource? aoRaw;
    private D3D12TrackedResource? aoTemp;
    private D3D12TrackedResource? aoFinal;

    private BindlessSrv aoRawSrv = BindlessSrv.Invalid;
    private BindlessUav aoRawUav = BindlessUav.Invalid;
    private BindlessSrv aoTempSrv = BindlessSrv.Invalid;
    private BindlessUav aoTempUav = BindlessUav.Invalid;
    private BindlessSrv aoFinalSrv = BindlessSrv.Invalid;
    private BindlessUav aoFinalUav = BindlessUav.Invalid;
    private bool disposed;

    public GtaoPass(FensalirDevice fensalirDevice, BindlessHeap bindless, uint width, uint height)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        Width = Math.Max(1u, width);
        Height = Math.Max(1u, height);

        try
        {
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var gtaoCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "Gtao.cs.hlsl"), "main", DxcShaderCompiler.DefaultComputeProfile);
            var blurCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "GtaoBlur.cs.hlsl"), "main", DxcShaderCompiler.DefaultComputeProfile);

            gtaoPso = fensalirDevice.Device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = gtaoCs.ToArray(),
            });
            gtaoPso.Name = "Fensalir.GtaoPso";

            blurPso = fensalirDevice.Device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = blurCs.ToArray(),
            });
            blurPso.Name = "Fensalir.GtaoBlurPso";

            (aoRaw, aoRawSrv, aoRawUav) = CreateAoTarget(fensalirDevice.Device, Width, Height, "Fensalir.GtaoRaw");
            (aoTemp, aoTempSrv, aoTempUav) = CreateAoTarget(fensalirDevice.Device, Width, Height, "Fensalir.GtaoTemp");
            (aoFinal, aoFinalSrv, aoFinalUav) = CreateAoTarget(fensalirDevice.Device, Width, Height, "Fensalir.GtaoFinal");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public uint Width { get; }
    public uint Height { get; }
    public D3D12TrackedResource AoFinal => aoFinal!;
    public BindlessSrv AoSrv => aoFinalSrv;

    /// <summary>
    /// Records GTAO + H/V depth-aware bilateral blur on an AsyncComputeQueue command list.
    /// Assumes <paramref name="depthSrv"/> is already in <see cref="ResourceStates.NonPixelShaderResource"/>.
    /// Transitions internal buffers back to <see cref="ResourceStates.Common"/> before returning.
    /// </summary>
    public void RecordCompute(
        ID3D12GraphicsCommandList computeCmd,
        BindlessSrv depthSrv,
        Matrix4x4 invProj,
        float radius = 1.25f,
        float intensity = 1.0f,
        float power = 1.4f,
        float falloffRange = 2.6f,
        float depthSigma = 0.04f,
        float? zNear = null,
        float? zFar = null)
    {
        var groupsX = (Width + 7u) / 8u;
        var groupsY = (Height + 7u) / 8u;

        // Pass 1: Raw GTAO -> aoRaw
        aoRaw!.Transition(computeCmd, ResourceStates.UnorderedAccess);
        computeCmd.SetPipelineState(gtaoPso!);
        var gtaoRc = new GtaoConstants
        {
            InvProj = invProj,
            DepthSrv = depthSrv.Index,
            OutputUav = aoRawUav.Index,
            Width = Width,
            Height = Height,
            Radius = radius,
            Intensity = intensity,
            Power = power,
            FalloffRange = falloffRange,
        };
        computeCmd.SetComputeRoot32BitConstants(0, 24, &gtaoRc, 0);
        computeCmd.Dispatch(groupsX, groupsY, 1);

        var (derivedNear, derivedFar) = ExtractReverseZPlanes(invProj);
        var resolvedNear = zNear is { } zn && float.IsFinite(zn) && zn > 1e-5f ? zn : derivedNear;
        var resolvedFar = zFar is { } zf && float.IsFinite(zf) && zf > resolvedNear ? zf : MathF.Max(derivedFar, resolvedNear + 1.0f);

        // Pass 2: Horizontal bilateral blur aoRaw -> aoTemp
        aoRaw.Transition(computeCmd, ResourceStates.NonPixelShaderResource);
        aoTemp!.Transition(computeCmd, ResourceStates.UnorderedAccess);
        computeCmd.SetPipelineState(blurPso!);
        var blurH = new GtaoBlurConstants
        {
            InputSrv = aoRawSrv.Index,
            DepthSrv = depthSrv.Index,
            OutputUav = aoTempUav.Index,
            Width = Width,
            Height = Height,
            DirX = 1,
            DirY = 0,
            DepthSigma = depthSigma,
            ZNear = resolvedNear,
            ZFar = resolvedFar,
            Pad0 = 0u,
            Pad1 = 0u,
        };
        computeCmd.SetComputeRoot32BitConstants(0, 12, &blurH, 0);
        computeCmd.Dispatch(groupsX, groupsY, 1);

        // Pass 3: Vertical bilateral blur aoTemp -> aoFinal
        aoTemp.Transition(computeCmd, ResourceStates.NonPixelShaderResource);
        aoFinal!.Transition(computeCmd, ResourceStates.UnorderedAccess);
        var blurV = blurH with
        {
            InputSrv = aoTempSrv.Index,
            OutputUav = aoFinalUav.Index,
            DirX = 0,
            DirY = 1,
        };
        computeCmd.SetComputeRoot32BitConstants(0, 12, &blurV, 0);
        computeCmd.Dispatch(groupsX, groupsY, 1);

        // Return all textures to Common for cross-queue DirectQueue consumption & next-frame reuse.
        aoRaw.Transition(computeCmd, ResourceStates.Common);
        aoTemp.Transition(computeCmd, ResourceStates.Common);
        aoFinal.Transition(computeCmd, ResourceStates.Common);
    }

    private (D3D12TrackedResource Resource, BindlessSrv Srv, BindlessUav Uav) CreateAoTarget(
        ID3D12Device device,
        uint width,
        uint height,
        string name)
    {
        var desc = ResourceDescription.Texture2D(
            Format.R16_Float,
            width,
            height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.AllowUnorderedAccess);
        var res = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.Common);
        var tracked = new D3D12TrackedResource(res, ResourceStates.Common, name);

        var srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
        {
            Format = Format.R16_Float,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
        var uav = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
        {
            Format = Format.R16_Float,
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

        if (aoFinalUav.IsValid) { bindless.Free(aoFinalUav); aoFinalUav = BindlessUav.Invalid; }
        if (aoFinalSrv.IsValid) { bindless.Free(aoFinalSrv); aoFinalSrv = BindlessSrv.Invalid; }
        if (aoTempUav.IsValid) { bindless.Free(aoTempUav); aoTempUav = BindlessUav.Invalid; }
        if (aoTempSrv.IsValid) { bindless.Free(aoTempSrv); aoTempSrv = BindlessSrv.Invalid; }
        if (aoRawUav.IsValid) { bindless.Free(aoRawUav); aoRawUav = BindlessUav.Invalid; }
        if (aoRawSrv.IsValid) { bindless.Free(aoRawSrv); aoRawSrv = BindlessSrv.Invalid; }

        aoFinal?.Dispose();
        aoTemp?.Dispose();
        aoRaw?.Dispose();
        blurPso?.Dispose();
        gtaoPso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GtaoConstants
    {
        public Matrix4x4 InvProj;
        public uint DepthSrv;
        public uint OutputUav;
        public uint Width;
        public uint Height;
        public float Radius;
        public float Intensity;
        public float Power;
        public float FalloffRange;
    }

    internal static (float ZNear, float ZFar) ExtractReverseZPlanes(Matrix4x4 invProj)
    {
        var wNear = invProj.M34 + invProj.M44;
        var wFar = invProj.M44;
        if (MathF.Abs(wNear) > 1e-7f && MathF.Abs(wFar) > 1e-7f)
        {
            var zNear = -(invProj.M33 + invProj.M43) / wNear;
            var zFar = -invProj.M43 / wFar;
            if (float.IsFinite(zNear) && float.IsFinite(zFar) && zNear > 1e-5f && zFar > zNear)
            {
                return (zNear, zFar);
            }
        }
        return (0.25f, 500.0f);
    }

    internal static float LinearizeReverseZ(float rawDepth, float zNear, float zFar)
    {
        if (!float.IsFinite(rawDepth) || !float.IsFinite(zNear) || !float.IsFinite(zFar))
        {
            return zFar;
        }
        var denom = zNear + MathF.Max(rawDepth, 0.0f) * (zFar - zNear);
        var linZ = (zNear * zFar) / MathF.Max(denom, 1e-6f);
        return float.IsFinite(linZ) ? linZ : zFar;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GtaoBlurConstants
    {
        public uint InputSrv;
        public uint DepthSrv;
        public uint OutputUav;
        public uint Width;
        public uint Height;
        public int DirX;
        public int DirY;
        public float DepthSigma;
        public float ZNear;
        public float ZFar;
        public uint Pad0;
        public uint Pad1;
    }
}
