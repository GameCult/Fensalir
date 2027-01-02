using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Reusable additive and alpha-blended HDR VFX primitive pass rendered directly into
/// <see cref="PbrMeshPass.HdrColor"/> with read-only Reverse-Z depth and optional soft depth fade.
/// Supports procedural billboards, capsule beams, cone shells, cylinder veils, and ring discs
/// with zero vertex/index buffers (SM 6.6 bindless vertex pulling).
/// </summary>
public sealed unsafe class VfxPrimitivePass : IDisposable
{
    public const uint DefaultMaxPrimitives = 4096u;
    public const uint ShellSegments = 48u;
    public const uint QuadVertexCount = 6u;
    public const uint ShellVertexCount = ShellSegments * 6u;

    private const int BucketCount = 8;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? additiveDepthPso;
    private readonly ID3D12PipelineState? alphaDepthPso;
    private readonly ID3D12PipelineState? additiveNoDepthPso;
    private readonly ID3D12PipelineState? alphaNoDepthPso;
    private readonly BindlessSampler linearClampSampler = BindlessSampler.Invalid;
    private readonly ID3D12Resource?[] instanceBuffers;
    private readonly BindlessSrv[] instanceSrvs;
    private readonly uint[] slotWriteCursors;
    private readonly int frameCount;
    private readonly uint maxPrimitives;
    private bool disposed;

    public uint MaxPrimitives => maxPrimitives;

    public VfxPrimitivePass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        int frameCount = FrameRing.DefaultFrameCount,
        uint maxPrimitives = DefaultMaxPrimitives)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        ValidateConstructorArgs(frameCount, maxPrimitives);

        this.frameCount = frameCount;
        this.maxPrimitives = maxPrimitives;
        instanceBuffers = new ID3D12Resource?[frameCount];
        instanceSrvs = new BindlessSrv[frameCount];
        slotWriteCursors = new uint[frameCount];
        Array.Fill(instanceSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var vs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "VfxPrimitive.vs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultVertexProfile).ToArray();
            var ps = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "VfxPrimitive.ps.hlsl"),
                "main",
                DxcShaderCompiler.DefaultPixelProfile).ToArray();

            additiveDepthPso = device.CreateGraphicsPipelineState(
                CreatePsoDesc(bindless.RootSignature, vs, ps, VfxBlendMode.Additive, depthEnable: true));
            additiveDepthPso.Name = "Fensalir.VfxPrimitiveAdditiveDepthPso";

            alphaDepthPso = device.CreateGraphicsPipelineState(
                CreatePsoDesc(bindless.RootSignature, vs, ps, VfxBlendMode.Alpha, depthEnable: true));
            alphaDepthPso.Name = "Fensalir.VfxPrimitiveAlphaDepthPso";

            additiveNoDepthPso = device.CreateGraphicsPipelineState(
                CreatePsoDesc(bindless.RootSignature, vs, ps, VfxBlendMode.Additive, depthEnable: false));
            additiveNoDepthPso.Name = "Fensalir.VfxPrimitiveAdditiveNoDepthPso";

            alphaNoDepthPso = device.CreateGraphicsPipelineState(
                CreatePsoDesc(bindless.RootSignature, vs, ps, VfxBlendMode.Alpha, depthEnable: false));
            alphaNoDepthPso.Name = "Fensalir.VfxPrimitiveAlphaNoDepthPso";

            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);

            var stride = (uint)Unsafe.SizeOf<VfxPrimitiveInstanceGpu>();
            var bufferBytes = (ulong)stride * maxPrimitives;
            for (var i = 0; i < frameCount; i++)
            {
                var buf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(bufferBytes),
                    ResourceStates.GenericRead);
                buf.Name = $"Fensalir.VfxPrimitives[{i}]";
                instanceBuffers[i] = buf;
                instanceSrvs[i] = bindless.AllocateSrv(buf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = maxPrimitives,
                        StructureByteStride = stride,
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

    internal static void ValidateConstructorArgs(int frameCount, uint maxPrimitives)
    {
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }
        if (maxPrimitives < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPrimitives), maxPrimitives, "maxPrimitives must be >= 1.");
        }

        var stride = (uint)Unsafe.SizeOf<VfxPrimitiveInstanceGpu>();
        if (maxPrimitives > int.MaxValue / stride)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxPrimitives),
                maxPrimitives,
                $"maxPrimitives ({maxPrimitives}) * stride ({stride}) exceeds {int.MaxValue}.");
        }
    }

    private static GraphicsPipelineStateDescription CreatePsoDesc(
        ID3D12RootSignature rootSignature,
        byte[] vsBytecode,
        byte[] psBytecode,
        VfxBlendMode blendMode,
        bool depthEnable)
    {
        var blend = BlendDescription.Opaque;
        blend.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            LogicOpEnable = false,
            SourceBlend = Blend.SourceAlpha,
            DestinationBlend = blendMode == VfxBlendMode.Additive ? Blend.One : Blend.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.Zero,
            DestinationBlendAlpha = Blend.One,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };

        var depth = DepthStencilDescription.Default;
        depth.DepthEnable = depthEnable;
        depth.DepthWriteMask = DepthWriteMask.Zero;
        depth.DepthFunc = ComparisonFunction.GreaterEqual;

        return new GraphicsPipelineStateDescription
        {
            RootSignature = rootSignature,
            VertexShader = vsBytecode,
            PixelShader = psBytecode,
            BlendState = blend,
            SampleMask = uint.MaxValue,
            RasterizerState = new RasterizerDescription
            {
                FillMode = FillMode.Solid,
                CullMode = CullMode.None,
                FrontCounterClockwise = true,
                DepthClipEnable = true,
            },
            DepthStencilState = depth,
            InputLayout = new InputLayoutDescription([]),
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [PbrMeshPass.HdrFormat],
            DepthStencilFormat = PbrMeshPass.DepthFormat,
            SampleDescription = new SampleDescription(1, 0),
        };
    }

    public void BeginFrame(int frameSlotIndex)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        slotWriteCursors[frameSlotIndex] = 0;
    }

    public void Record(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        BindlessSrv frameCameraSrv,
        PbrMeshPass pbrPass,
        ReadOnlySpan<VfxPrimitiveInstanceGpu> instances,
        bool enableSoftDepthFade = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        if (instances.IsEmpty)
        {
            return;
        }

        var baseOffset = slotWriteCursors[frameSlotIndex];
        if ((ulong)baseOffset + (ulong)instances.Length > maxPrimitives)
        {
            throw new InvalidOperationException(
                $"Exceeded VfxPrimitivePass MaxPrimitives ({maxPrimitives}) for frame {frameSlotIndex} " +
                $"(used={baseOffset}, requested={instances.Length}). Call BeginFrame(frameSlotIndex) at the start of each frame.");
        }

        Span<uint> bucketCounts = stackalloc uint[BucketCount];
        bucketCounts.Clear();
        for (var i = 0; i < instances.Length; i++)
        {
            var sanitized = SanitizeInstance(in instances[i]);
            bucketCounts[GetBucketIndex(in sanitized)]++;
        }

        Span<uint> bucketStarts = stackalloc uint[BucketCount];
        Span<uint> bucketCursors = stackalloc uint[BucketCount];
        uint running = 0;
        for (var b = 0; b < BucketCount; b++)
        {
            bucketStarts[b] = running;
            bucketCursors[b] = running;
            running += bucketCounts[b];
        }

        var stride = Unsafe.SizeOf<VfxPrimitiveInstanceGpu>();
        var byteOffset = (nuint)baseOffset * (nuint)stride;
        var byteLength = (nuint)instances.Length * (nuint)stride;
        var buf = instanceBuffers[frameSlotIndex]!;
        void* mappedPtr = null;
        buf.Map(0, new Vortice.Direct3D12.Range(0, 0), &mappedPtr);
        var mapped = (byte*)mappedPtr;
        try
        {
            var dst = new Span<VfxPrimitiveInstanceGpu>(mapped + byteOffset, instances.Length);
            for (var i = 0; i < instances.Length; i++)
            {
                var sanitized = SanitizeInstance(in instances[i]);
                var bucket = GetBucketIndex(in sanitized);
                var writeIdx = (int)bucketCursors[bucket]++;
                dst[writeIdx] = sanitized;
            }
        }
        finally
        {
            buf.Unmap(0, new Vortice.Direct3D12.Range(byteOffset, byteOffset + byteLength));
        }

        slotWriteCursors[frameSlotIndex] = baseOffset + (uint)instances.Length;

        pbrPass.HdrColor.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(
            commandList,
            enableSoftDepthFade
                ? (ResourceStates.DepthRead | ResourceStates.PixelShaderResource)
                : ResourceStates.DepthRead);

        commandList.RSSetViewport(0, 0, pbrPass.Width, pbrPass.Height);
        commandList.RSSetScissorRect(new Vortice.RawRect(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.OMSetRenderTargets(pbrPass.HdrRtv, pbrPass.DepthReadOnlyDsv);

        commandList.SetDescriptorHeaps(2, [bindless.ResourceHeap, bindless.SamplerHeap]);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        var root = new VfxRootConstants
        {
            FrameCameraSrv = frameCameraSrv.Index,
            InstanceSrv = instanceSrvs[frameSlotIndex].Index,
            DepthSrv = enableSoftDepthFade ? pbrPass.DepthSrv.Index : BindlessSrv.InvalidIndex,
            LinearClampSampler = linearClampSampler.Index,
            BaseInstance = baseOffset,
            ShellSegments = ShellSegments,
            InvWidth = 1.0f / pbrPass.Width,
            InvHeight = 1.0f / pbrPass.Height,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 8, &root, 0);

        // Draw order: Alpha+Depth (quads, shells), Additive+Depth (quads, shells),
        // Alpha+NoDepth (quads, shells), Additive+NoDepth (quads, shells).
        ID3D12PipelineState? activePso = null;
        for (var b = 0; b < BucketCount; b++)
        {
            var count = bucketCounts[b];
            if (count == 0)
            {
                continue;
            }

            var pso = GetPsoForBucket(b);
            if (!ReferenceEquals(activePso, pso))
            {
                commandList.SetPipelineState(pso);
                activePso = pso;
            }

            commandList.SetGraphicsRoot32BitConstant(0, baseOffset + bucketStarts[b], 4);
            var vertexCount = (b & 1) != 0 ? ShellVertexCount : QuadVertexCount;
            commandList.DrawInstanced(vertexCount, count, 0, 0);
        }
    }

    internal static VfxPrimitiveInstanceGpu SanitizeInstance(in VfxPrimitiveInstanceGpu inst)
    {
        var copy = inst;
        copy.Start = SanitizeVec3(inst.Start);
        copy.End = SanitizeVec3(inst.End);
        copy.Color = SanitizeVec4(inst.Color);
        copy.SecondaryColor = SanitizeVec4(inst.SecondaryColor);
        copy.RadiusStart = float.IsFinite(inst.RadiusStart) ? MathF.Max(0f, inst.RadiusStart) : 0f;
        copy.RadiusEnd = float.IsFinite(inst.RadiusEnd) ? MathF.Max(0f, inst.RadiusEnd) : 0f;
        copy.SoftFadeMeters = float.IsFinite(inst.SoftFadeMeters) ? MathF.Max(0f, inst.SoftFadeMeters) : 0f;
        copy.AgeNorm = float.IsFinite(inst.AgeNorm) ? Math.Clamp(inst.AgeNorm, 0f, 1f) : 0f;
        copy.Param0 = float.IsFinite(inst.Param0) ? inst.Param0 : 1f;
        copy.Param1 = float.IsFinite(inst.Param1) ? inst.Param1 : 0f;
        copy.Phase = float.IsFinite(inst.Phase) ? inst.Phase : 0f;
        copy.UvScale = float.IsFinite(inst.UvScale) ? inst.UvScale : 1f;
        copy.AlphaScale = float.IsFinite(inst.AlphaScale) ? MathF.Max(0f, inst.AlphaScale) : 0f;
        copy.Kind = inst.Kind < 5u ? inst.Kind : (uint)VfxPrimitiveKind.BillboardQuad;
        copy.BlendMode = inst.BlendMode < 2u ? inst.BlendMode : (uint)VfxBlendMode.Alpha;
        return copy;
    }

    private static System.Numerics.Vector3 SanitizeVec3(System.Numerics.Vector3 v) =>
        new(
            float.IsFinite(v.X) ? v.X : 0f,
            float.IsFinite(v.Y) ? v.Y : 0f,
            float.IsFinite(v.Z) ? v.Z : 0f);

    private static System.Numerics.Vector4 SanitizeVec4(System.Numerics.Vector4 v) =>
        new(
            float.IsFinite(v.X) ? v.X : 0f,
            float.IsFinite(v.Y) ? v.Y : 0f,
            float.IsFinite(v.Z) ? v.Z : 0f,
            float.IsFinite(v.W) ? v.W : 0f);

    private static int GetBucketIndex(in VfxPrimitiveInstanceGpu instance)
    {
        var noDepth = (instance.Flags & (uint)VfxPrimitiveFlags.NoDepthTest) != 0u ? 1 : 0;
        var isAdditive = instance.BlendMode == (uint)VfxBlendMode.Additive ? 1 : 0;
        var isShell = instance.Kind >= (uint)VfxPrimitiveKind.ConeShell ? 1 : 0;
        // Pair order: 0=Alpha+Depth, 1=Additive+Depth, 2=Alpha+NoDepth, 3=Additive+NoDepth
        return (noDepth << 2) | (isAdditive << 1) | isShell;
    }

    private ID3D12PipelineState GetPsoForBucket(int bucket)
    {
        return (bucket >> 1) switch
        {
            0 => alphaDepthPso!,
            1 => additiveDepthPso!,
            2 => alphaNoDepthPso!,
            3 => additiveNoDepthPso!,
            _ => throw new ArgumentOutOfRangeException(nameof(bucket)),
        };
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (linearClampSampler.IsValid) bindless.Retire(linearClampSampler);
        for (var i = 0; i < instanceSrvs.Length; i++)
        {
            if (instanceSrvs[i].IsValid) { bindless.Retire(instanceSrvs[i]); instanceSrvs[i] = BindlessSrv.Invalid; }
            bindless.RetireResource(instanceBuffers[i]);
            instanceBuffers[i] = null;
        }

        bindless.RetireResource(additiveDepthPso);
        bindless.RetireResource(alphaDepthPso);
        bindless.RetireResource(additiveNoDepthPso);
        bindless.RetireResource(alphaNoDepthPso);
    }
}
