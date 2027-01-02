using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Async Compute true screen-space contact shadows raymarched in UV space along the projected
/// directional sun vector against Reverse-Z depth. Outputs an <see cref="Format.R8_UNorm"/>
/// visibility mask SRV with zero per-step projection multiplies and no distance fadeout.
/// </summary>
public sealed unsafe class ContactShadowPass : IDisposable
{
    public const float DefaultScreenRayLength = 0.08f;
    public const float DefaultThicknessScale = 0.03f;
    public const float DefaultBiasScale = 0.004f;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? pso;
    private readonly ID3D12Resource?[] paramsBuffers;
    private readonly BindlessSrv[] paramsSrvs;
    private readonly int frameCount;
    private D3D12TrackedResource? maskTarget;
    private BindlessSrv maskSrv = BindlessSrv.Invalid;
    private BindlessUav maskUav = BindlessUav.Invalid;
    private bool disposed;

    public ContactShadowPass(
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
        paramsBuffers = new ID3D12Resource?[frameCount];
        paramsSrvs = new BindlessSrv[frameCount];
        Array.Fill(paramsSrvs, BindlessSrv.Invalid);

        try
        {
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var cs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ContactShadow.cs.hlsl"), "main", DxcShaderCompiler.DefaultComputeProfile);

            pso = fensalirDevice.Device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = cs.ToArray(),
            });
            pso.Name = "Fensalir.ContactShadowPso";

            var desc = ResourceDescription.Texture2D(
                Format.R8_UNorm,
                Width,
                Height,
                arraySize: 1,
                mipLevels: 1,
                sampleCount: 1,
                sampleQuality: 0,
                flags: ResourceFlags.AllowUnorderedAccess);
            var res = fensalirDevice.Device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.Common);
            maskTarget = new D3D12TrackedResource(res, ResourceStates.Common, "Fensalir.ContactShadowMask");

            maskSrv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
            {
                Format = Format.R8_UNorm,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
            });
            maskUav = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
            {
                Format = Format.R8_UNorm,
                ViewDimension = UnorderedAccessViewDimension.Texture2D,
                Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
            });

            var stride = (ulong)Unsafe.SizeOf<ContactShadowParamsGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var pb = fensalirDevice.Device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(stride),
                    ResourceStates.GenericRead);
                pb.Name = $"Fensalir.ContactShadowParams[{i}]";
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
                        StructureByteStride = (uint)stride,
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
    public D3D12TrackedResource MaskTarget => maskTarget!;
    public BindlessSrv ContactShadowSrv => maskSrv;

    /// <summary>
    /// Backward-compatible overload used by Cut 4/5/6 tests; forwards to the true screen-space
    /// UV marcher using sensible depth-proportional defaults.
    /// </summary>
    public void RecordCompute(
        ID3D12GraphicsCommandList computeCmd,
        int frameSlotIndex,
        BindlessSrv depthSrv,
        Matrix4x4 view,
        Matrix4x4 proj,
        Matrix4x4 invProj,
        Vector3 directionToSunWorld,
        float rayLength,
        float thickness,
        float bias,
        float strength = 0.85f)
    {
        _ = rayLength;
        _ = thickness;
        _ = bias;
        RecordComputeScreenSpace(
            computeCmd,
            frameSlotIndex,
            depthSrv,
            view,
            proj,
            invProj,
            directionToSunWorld,
            screenRayLength: DefaultScreenRayLength,
            thicknessScale: DefaultThicknessScale,
            biasScale: DefaultBiasScale,
            strength: strength,
            blueNoiseSrv: null,
            frameIndex: 0u);
    }

    public void RecordComputeScreenSpace(
        ID3D12GraphicsCommandList computeCmd,
        int frameSlotIndex,
        BindlessSrv depthSrv,
        Matrix4x4 view,
        Matrix4x4 proj,
        Matrix4x4 invProj,
        Vector3 directionToSunWorld,
        float screenRayLength = DefaultScreenRayLength,
        float thicknessScale = DefaultThicknessScale,
        float biasScale = DefaultBiasScale,
        float strength = 0.85f,
        BindlessSrv? blueNoiseSrv = null,
        uint frameIndex = 0u)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var sunWorldLen2 = directionToSunWorld.LengthSquared();
        var sunDirWorld = float.IsFinite(sunWorldLen2) && sunWorldLen2 > 1e-12f
            ? Vector3.Normalize(directionToSunWorld)
            : Vector3.UnitY;
        var sunDirViewRaw = Vector3.TransformNormal(sunDirWorld, view);
        var sunViewLen2 = sunDirViewRaw.LengthSquared();
        var sunDirView = float.IsFinite(sunViewLen2) && sunViewLen2 > 1e-12f
            ? Vector3.Normalize(sunDirViewRaw)
            : Vector3.UnitY;

        var p = new ContactShadowParamsGpu
        {
            InvProj = invProj,
            Proj = proj,
            SunDirView = sunDirView,
            ScreenRayLength = screenRayLength,
            DepthSrv = depthSrv.Index,
            OutputUav = maskUav.Index,
            Width = Width,
            Height = Height,
            ThicknessScale = thicknessScale,
            BiasScale = biasScale,
            Strength = strength,
            BlueNoiseSrv = blueNoiseSrv is { IsValid: true } bn ? bn.Index : uint.MaxValue,
            FrameIndex = frameIndex,
        };
        var pb = paramsBuffers[frameSlotIndex]!;
        var mapped = (byte*)pb.Map<byte>(0);
        try
        {
            *(ContactShadowParamsGpu*)mapped = p;
        }
        finally
        {
            pb.Unmap(0, null);
        }

        maskTarget!.Transition(computeCmd, ResourceStates.UnorderedAccess);
        computeCmd.SetPipelineState(pso!);
        var idx = paramsSrvs[frameSlotIndex].Index;
        computeCmd.SetComputeRoot32BitConstants(0, 1, &idx, 0);
        computeCmd.Dispatch((Width + 7u) / 8u, (Height + 7u) / 8u, 1);
        maskTarget.Transition(computeCmd, ResourceStates.Common);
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

        if (maskUav.IsValid) { bindless.Free(maskUav); maskUav = BindlessUav.Invalid; }
        if (maskSrv.IsValid) { bindless.Free(maskSrv); maskSrv = BindlessSrv.Invalid; }
        maskTarget?.Dispose();
        pso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ContactShadowParamsGpu
    {
        public Matrix4x4 InvProj;
        public Matrix4x4 Proj;
        public Vector3 SunDirView;
        public float ScreenRayLength;
        public uint DepthSrv;
        public uint OutputUav;
        public uint Width;
        public uint Height;
        public float ThicknessScale;
        public float BiasScale;
        public float Strength;
        public uint BlueNoiseSrv;
        public uint FrameIndex;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }
}
