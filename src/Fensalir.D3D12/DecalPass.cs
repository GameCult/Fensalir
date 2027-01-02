using System.Runtime.CompilerServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Instanced Parallax Occlusion Mapping (POM) decal pass.
/// Verbatim port of Rust to Dust <c>decal_pom.gdshader</c> using bindless vertex pulling
/// (<c>DrawInstanced(6, count, 0, 0)</c>, zero VB/IB).
/// </summary>
public sealed unsafe class DecalPass : IDisposable
{
    public const uint DefaultMaxDecals = 4096;
    public const float DefaultNormalOffset = 0.004f;
    public const float DefaultNormalDepth = 1.15f;
    public const float DefaultDepthScale = 0.06f;
    public const float DefaultHeatEmissionEnergy = 2.6f;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? drawPso;
    private readonly ID3D12PipelineState? drawCwPso;
    private readonly BindlessSampler linearClampSampler = BindlessSampler.Invalid;
    private readonly ID3D12Resource?[] instanceBuffers;
    private readonly BindlessSrv[] instanceSrvs;
    private readonly uint[] slotWriteCursors;
    private readonly int frameCount;
    private readonly uint maxDecals;
    private bool disposed;

    public uint MaxDecals => maxDecals;

    public DecalPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        int frameCount = FrameRing.DefaultFrameCount,
        uint maxDecals = DefaultMaxDecals)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }
        if (maxDecals < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDecals), maxDecals, "maxDecals must be >= 1.");
        }

        this.frameCount = frameCount;
        this.maxDecals = maxDecals;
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
                Path.Combine(shaderDir, "DecalPom.vs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "DecalPom.ps.hlsl"),
                "main",
                DxcShaderCompiler.DefaultPixelProfile);

            drawPso = device.CreateGraphicsPipelineState(CreateDrawPsoDesc(bindless.RootSignature, vs.ToArray(), ps.ToArray(), frontCounterClockwise: true));
            drawPso.Name = "Fensalir.DecalPomPso";

            drawCwPso = device.CreateGraphicsPipelineState(CreateDrawPsoDesc(bindless.RootSignature, vs.ToArray(), ps.ToArray(), frontCounterClockwise: false));
            drawCwPso.Name = "Fensalir.DecalPomCwPso";

            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);

            var stride = (uint)Unsafe.SizeOf<DecalInstanceGpu>();
            var bufferBytes = (ulong)stride * maxDecals;
            for (var i = 0; i < frameCount; i++)
            {
                var buf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(bufferBytes),
                    ResourceStates.GenericRead);
                buf.Name = $"Fensalir.DecalInstances[{i}]";
                instanceBuffers[i] = buf;
                instanceSrvs[i] = bindless.AllocateSrv(buf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = maxDecals,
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

    private static GraphicsPipelineStateDescription CreateDrawPsoDesc(
        ID3D12RootSignature rootSignature,
        byte[] vsBytecode,
        byte[] psBytecode,
        bool frontCounterClockwise = true)
    {
        var blend = BlendDescription.Opaque;
        blend.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            LogicOpEnable = false,
            SourceBlend = Blend.SourceAlpha,
            DestinationBlend = Blend.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.InverseSourceAlpha,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };

        var depth = DepthStencilDescription.Default;
        depth.DepthEnable = true;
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
                CullMode = CullMode.Back,
                FrontCounterClockwise = frontCounterClockwise,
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

    public void RecordDraw(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        BindlessSrv frameCameraSrv,
        BindlessSrv frameLightingSrv,
        PbrMeshPass pbrPass,
        ReadOnlySpan<DecalInstanceGpu> instances,
        BindlessSrv albedoSrv,
        BindlessSrv normalSrv,
        BindlessSrv ormhSrv,
        float normalOffset = DefaultNormalOffset,
        float normalDepth = DefaultNormalDepth,
        float defaultDepthScale = DefaultDepthScale,
        float heatEmissionEnergy = DefaultHeatEmissionEnergy)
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

        var baseInstance = slotWriteCursors[frameSlotIndex];
        var remaining = baseInstance < maxDecals ? maxDecals - baseInstance : 0u;
        var count = Math.Min((uint)instances.Length, remaining);
        if (count == 0)
        {
            return;
        }

        var stride = Unsafe.SizeOf<DecalInstanceGpu>();
        var ccwCount = 0u;
        var cwCount = 0u;
        for (var i = 0; i < (int)count; i++)
        {
            if (instances[i].World.GetDeterminant() < 0f)
            {
                cwCount++;
            }
            else
            {
                ccwCount++;
            }
        }

        var buf = instanceBuffers[frameSlotIndex]!;
        var mapped = buf.Map<byte>(0, (int)maxDecals * stride);
        try
        {
            var dst = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, DecalInstanceGpu>(
                mapped.Slice((int)baseInstance * stride, (int)count * stride));
            if (ccwCount == 0u || cwCount == 0u)
            {
                instances[..(int)count].CopyTo(dst);
            }
            else
            {
                var ccwCursor = 0;
                var cwCursor = (int)ccwCount;
                for (var i = 0; i < (int)count; i++)
                {
                    if (instances[i].World.GetDeterminant() < 0f)
                    {
                        dst[cwCursor++] = instances[i];
                    }
                    else
                    {
                        dst[ccwCursor++] = instances[i];
                    }
                }
            }
        }
        finally
        {
            buf.Unmap(0, null);
        }
        slotWriteCursors[frameSlotIndex] = baseInstance + count;

        pbrPass.HdrColor.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthRead);

        commandList.RSSetViewport(0, 0, pbrPass.Width, pbrPass.Height);
        commandList.RSSetScissorRect(new Vortice.RawRect(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.OMSetRenderTargets(pbrPass.HdrRtv, pbrPass.DepthReadOnlyDsv);

        commandList.SetDescriptorHeaps(2, [bindless.ResourceHeap, bindless.SamplerHeap]);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        commandList.SetGraphicsRoot32BitConstant(0, frameCameraSrv.Index, 0);
        commandList.SetGraphicsRoot32BitConstant(0, frameLightingSrv.Index, 1);
        commandList.SetGraphicsRoot32BitConstant(0, instanceSrvs[frameSlotIndex].Index, 2);
        commandList.SetGraphicsRoot32BitConstant(0, albedoSrv.Index, 3);
        commandList.SetGraphicsRoot32BitConstant(0, normalSrv.Index, 4);
        commandList.SetGraphicsRoot32BitConstant(0, ormhSrv.Index, 5);
        commandList.SetGraphicsRoot32BitConstant(0, linearClampSampler.Index, 6);
        commandList.SetGraphicsRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(normalOffset), 7);
        commandList.SetGraphicsRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(normalDepth), 8);
        commandList.SetGraphicsRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(defaultDepthScale), 9);
        commandList.SetGraphicsRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(heatEmissionEnergy), 10);

        if (ccwCount > 0u)
        {
            commandList.SetPipelineState(drawPso!);
            commandList.SetGraphicsRoot32BitConstant(0, baseInstance, 11);
            commandList.DrawInstanced(6, ccwCount, 0, 0);
        }

        if (cwCount > 0u)
        {
            commandList.SetPipelineState(drawCwPso!);
            commandList.SetGraphicsRoot32BitConstant(0, baseInstance + ccwCount, 11);
            commandList.DrawInstanced(6, cwCount, 0, 0);
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (linearClampSampler.IsValid)
        {
            bindless.Retire(linearClampSampler);
        }
        for (var i = 0; i < instanceSrvs.Length; i++)
        {
            if (instanceSrvs[i].IsValid)
            {
                bindless.Retire(instanceSrvs[i]);
                instanceSrvs[i] = BindlessSrv.Invalid;
            }
            bindless.RetireResource(instanceBuffers[i]);
            instanceBuffers[i] = null;
        }
        bindless.RetireResource(drawCwPso);
        bindless.RetireResource(drawPso);
    }
}
