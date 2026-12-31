using System.Runtime.CompilerServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Stateless environmental particle pass (Stardust, Rain, Snow, Ash, Dust).
/// Zero persistent GPU particle state: each frame deterministically evaluates
/// world-snapped grid cells around the camera using Aetheria's Wang hash + Xorshift32 RNG
/// and Rust to Dust's <c>weather_precip_draw</c> streak/flake shading with optional
/// top-down roof heightmap occlusion gating.
/// </summary>
public sealed unsafe class AmbientParticlePass : IDisposable
{
    public const uint DefaultMaxParticles = 65_536;
    private const uint ThreadGroupSize = 128;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? computePso;
    private readonly ID3D12PipelineState? drawPso;
    private readonly D3D12TrackedResource? particleBuffer;
    private readonly BindlessSrv particleSrv = BindlessSrv.Invalid;
    private readonly BindlessUav particleUav = BindlessUav.Invalid;
    private readonly BindlessSampler pointClampSampler = BindlessSampler.Invalid;
    private readonly ID3D12Resource?[] paramBuffers;
    private readonly BindlessSrv[] paramSrvs;
    private readonly int frameCount;
    private readonly uint maxParticles;
    private uint lastParticleCount;
    private bool disposed;

    public D3D12TrackedResource ParticleBuffer => particleBuffer!;
    public BindlessSrv ParticleSrv => particleSrv;
    public uint MaxParticles => maxParticles;
    public uint LastParticleCount => lastParticleCount;

    public AmbientParticlePass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        int frameCount = FrameRing.DefaultFrameCount,
        uint maxParticles = DefaultMaxParticles)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }
        if (maxParticles < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxParticles), maxParticles, "maxParticles must be >= 1.");
        }

        this.frameCount = frameCount;
        this.maxParticles = maxParticles;
        paramBuffers = new ID3D12Resource?[frameCount];
        paramSrvs = new BindlessSrv[frameCount];
        Array.Fill(paramSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var cs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "AmbientParticle.cs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultComputeProfile);
            var vs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "AmbientParticle.vs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "AmbientParticle.ps.hlsl"),
                "main",
                DxcShaderCompiler.DefaultPixelProfile);

            computePso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = cs.ToArray(),
            });
            computePso.Name = "Fensalir.AmbientParticleComputePso";

            drawPso = device.CreateGraphicsPipelineState(CreateDrawPsoDesc(bindless.RootSignature, vs.ToArray(), ps.ToArray()));
            drawPso.Name = "Fensalir.AmbientParticleDrawPso";

            var stride = (uint)Unsafe.SizeOf<AmbientParticleGpu>();
            var bufferRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer((ulong)stride * maxParticles, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            particleBuffer = new D3D12TrackedResource(bufferRes, ResourceStates.Common, "Fensalir.AmbientParticles");

            particleSrv = bindless.AllocateSrv(bufferRes, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = maxParticles,
                    StructureByteStride = stride,
                },
            });

            particleUav = bindless.AllocateUav(bufferRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView
                {
                    FirstElement = 0,
                    NumElements = maxParticles,
                    StructureByteStride = stride,
                },
            });

            pointClampSampler = bindless.AllocateSampler(SamplerDescription.PointClamp);

            var paramStride = (uint)Unsafe.SizeOf<AmbientParticleParamsGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var buf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(paramStride),
                    ResourceStates.GenericRead);
                buf.Name = $"Fensalir.AmbientParticleParams[{i}]";
                paramBuffers[i] = buf;
                paramSrvs[i] = bindless.AllocateSrv(buf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = 1,
                        StructureByteStride = paramStride,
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
        byte[] psBytecode)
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

    public void RecordCompute(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        in AmbientParticleParamsGpu parameters,
        bool restoreToCommon = true)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var p = parameters;
        var span = Math.Max(1u, p.Span);
        var layers = Math.Max(1u, p.Layers);
        p.Span = span;
        p.Layers = layers;
        p.MaxParticles = maxParticles;

        var total = (uint)Math.Min((ulong)maxParticles, (ulong)span * span * layers);
        lastParticleCount = total;

        var mapped = paramBuffers[frameSlotIndex]!.Map<AmbientParticleParamsGpu>(0, 1);
        mapped[0] = p;
        paramBuffers[frameSlotIndex]!.Unmap(0, null);

        particleBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);

        commandList.SetDescriptorHeaps(2, [bindless.ResourceHeap, bindless.SamplerHeap]);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(computePso!);
        commandList.SetComputeRoot32BitConstant(0, paramSrvs[frameSlotIndex].Index, 0);
        commandList.SetComputeRoot32BitConstant(0, particleUav.Index, 1);

        var groups = (total + ThreadGroupSize - 1u) / ThreadGroupSize;
        if (groups > 0)
        {
            commandList.Dispatch(groups, 1, 1);
        }

        commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(particleBuffer.Resource));
        if (restoreToCommon)
        {
            particleBuffer.Transition(commandList, ResourceStates.Common);
        }
    }

    public void RecordDraw(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        BindlessSrv frameCameraSrv,
        PbrMeshPass pbrPass,
        BindlessSrv? roofTexSrv = null)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        if (lastParticleCount == 0)
        {
            return;
        }

        particleBuffer!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        pbrPass.HdrColor.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthRead);

        commandList.RSSetViewport(0, 0, pbrPass.Width, pbrPass.Height);
        commandList.RSSetScissorRect(new Vortice.RawRect(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.OMSetRenderTargets(pbrPass.HdrRtv, pbrPass.DepthReadOnlyDsv);

        commandList.SetDescriptorHeaps(2, [bindless.ResourceHeap, bindless.SamplerHeap]);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(drawPso!);
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        var roofIdx = (roofTexSrv ?? BindlessSrv.Invalid).Index;
        commandList.SetGraphicsRoot32BitConstant(0, frameCameraSrv.Index, 0);
        commandList.SetGraphicsRoot32BitConstant(0, paramSrvs[frameSlotIndex].Index, 1);
        commandList.SetGraphicsRoot32BitConstant(0, particleSrv.Index, 2);
        commandList.SetGraphicsRoot32BitConstant(0, roofIdx, 3);
        commandList.SetGraphicsRoot32BitConstant(0, pointClampSampler.Index, 4);

        commandList.DrawInstanced(6, lastParticleCount, 0, 0);
        particleBuffer.Transition(commandList, ResourceStates.Common);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (particleSrv.IsValid) bindless.Free(particleSrv);
        if (particleUav.IsValid) bindless.Free(particleUav);
        if (pointClampSampler.IsValid) bindless.Free(pointClampSampler);
        for (var i = 0; i < paramSrvs.Length; i++)
        {
            if (paramSrvs[i].IsValid) bindless.Free(paramSrvs[i]);
            paramBuffers[i]?.Dispose();
            paramBuffers[i] = null;
        }
        particleBuffer?.Dispose();
        drawPso?.Dispose();
        computePso?.Dispose();
    }
}
