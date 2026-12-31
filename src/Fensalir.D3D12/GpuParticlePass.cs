using System.Runtime.CompilerServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Stateful GPU sparks &amp; microdebris pass ported verbatim from Rust to Dust
/// (<c>gpu_sparks_process.gdshader</c> + <c>gpu_sparks_draw.gdshader</c>).
/// Uses atomic compaction into <see cref="AliveIndicesBuffer"/> and executes draws via
/// <c>ID3D12CommandSignature</c> + <c>ExecuteIndirect</c> (zero CPU readback, zero dead particles drawn).
/// </summary>
public sealed unsafe class GpuParticlePass : IDisposable
{
    public const uint DefaultMaxParticles = 16_384;
    public const uint DefaultMaxSpawnsPerFrame = 2_048;
    private const uint ThreadGroupSize = 64;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? spawnPso;
    private readonly ID3D12PipelineState? stepPso;
    private readonly ID3D12PipelineState? drawPso;
    private readonly ID3D12CommandSignature? commandSignature;

    private readonly D3D12TrackedResource? stateBuffer;
    private readonly BindlessSrv stateSrv = BindlessSrv.Invalid;
    private readonly BindlessUav stateUav = BindlessUav.Invalid;

    private readonly D3D12TrackedResource? aliveIndicesBuffer;
    private readonly BindlessSrv aliveIndicesSrv = BindlessSrv.Invalid;
    private readonly BindlessUav aliveIndicesUav = BindlessUav.Invalid;

    private readonly D3D12TrackedResource? indirectArgsBuffer;
    private readonly BindlessUav indirectArgsUav = BindlessUav.Invalid;
    private readonly ID3D12Resource? resetArgsUpload;
    private readonly ID3D12Resource? zeroStateUpload;

    private readonly ID3D12Resource?[] paramBuffers;
    private readonly BindlessSrv[] paramSrvs;
    private readonly ID3D12Resource?[] spawnBuffers;
    private readonly BindlessSrv[] spawnSrvs;

    private readonly int frameCount;
    private readonly uint maxParticles;
    private readonly uint maxSpawnsPerFrame;
    private uint writeCursor;
    private bool needsClear = true;
    private bool disposed;

    public D3D12TrackedResource StateBuffer => stateBuffer!;
    public D3D12TrackedResource AliveIndicesBuffer => aliveIndicesBuffer!;
    public D3D12TrackedResource IndirectArgsBuffer => indirectArgsBuffer!;
    public uint MaxParticles => maxParticles;

    public GpuParticlePass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        int frameCount = FrameRing.DefaultFrameCount,
        uint maxParticles = DefaultMaxParticles,
        uint maxSpawnsPerFrame = DefaultMaxSpawnsPerFrame)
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
        if (maxSpawnsPerFrame < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSpawnsPerFrame), maxSpawnsPerFrame, "maxSpawnsPerFrame must be >= 1.");
        }

        this.frameCount = frameCount;
        this.maxParticles = maxParticles;
        this.maxSpawnsPerFrame = maxSpawnsPerFrame;

        paramBuffers = new ID3D12Resource?[frameCount];
        paramSrvs = new BindlessSrv[frameCount];
        spawnBuffers = new ID3D12Resource?[frameCount];
        spawnSrvs = new BindlessSrv[frameCount];
        Array.Fill(paramSrvs, BindlessSrv.Invalid);
        Array.Fill(spawnSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var spawnCs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "GpuParticleStep.cs.hlsl"),
                "SpawnParticles",
                DxcShaderCompiler.DefaultComputeProfile);
            var stepCs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "GpuParticleStep.cs.hlsl"),
                "StepAndCompact",
                DxcShaderCompiler.DefaultComputeProfile);
            var vs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "GpuParticle.vs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "GpuParticle.ps.hlsl"),
                "main",
                DxcShaderCompiler.DefaultPixelProfile);

            spawnPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = spawnCs.ToArray(),
            });
            spawnPso.Name = "Fensalir.GpuParticleSpawnPso";

            stepPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = stepCs.ToArray(),
            });
            stepPso.Name = "Fensalir.GpuParticleStepPso";

            drawPso = device.CreateGraphicsPipelineState(CreateDrawPsoDesc(bindless.RootSignature, vs.ToArray(), ps.ToArray()));
            drawPso.Name = "Fensalir.GpuParticleDrawPso";

            var argStride = (uint)Unsafe.SizeOf<GpuParticleIndirectArgs>();
            var argDescs = new IndirectArgumentDescription[]
            {
                new() { Type = IndirectArgumentType.Draw },
            };
            commandSignature = device.CreateCommandSignature<ID3D12CommandSignature>(
                new CommandSignatureDescription((int)argStride, argDescs),
                null);
            commandSignature.Name = "Fensalir.GpuParticleCommandSignature";

            // Persistent state buffer
            var stateStride = (uint)Unsafe.SizeOf<GpuParticleStateGpu>();
            var stateBytes = (ulong)stateStride * maxParticles;
            var stateRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(stateBytes, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            stateBuffer = new D3D12TrackedResource(stateRes, ResourceStates.Common, "Fensalir.GpuParticleState");
            stateSrv = bindless.AllocateSrv(stateRes, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = maxParticles, StructureByteStride = stateStride },
            });
            stateUav = bindless.AllocateUav(stateRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = maxParticles, StructureByteStride = stateStride },
            });

            // Alive index compaction buffer
            var aliveBytes = (ulong)sizeof(uint) * maxParticles;
            var aliveRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(aliveBytes, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            aliveIndicesBuffer = new D3D12TrackedResource(aliveRes, ResourceStates.Common, "Fensalir.GpuParticleAliveIndices");
            aliveIndicesSrv = bindless.AllocateSrv(aliveRes, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = maxParticles, StructureByteStride = sizeof(uint) },
            });
            aliveIndicesUav = bindless.AllocateUav(aliveRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = maxParticles, StructureByteStride = sizeof(uint) },
            });

            // Indirect draw args (16 B: VertexCount=6, InstanceCount=0, StartVertex=0, StartInstance=0)
            var argsRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(argStride, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            indirectArgsBuffer = new D3D12TrackedResource(argsRes, ResourceStates.Common, "Fensalir.GpuParticleIndirectArgs");
            indirectArgsUav = bindless.AllocateUav(argsRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = 4, StructureByteStride = sizeof(uint) },
            });

            resetArgsUpload = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(argStride),
                ResourceStates.GenericRead);
            resetArgsUpload.Name = "Fensalir.GpuParticleResetArgsUpload";
            var mappedArgs = resetArgsUpload.Map<GpuParticleIndirectArgs>(0, 1);
            mappedArgs[0] = new GpuParticleIndirectArgs
            {
                VertexCountPerInstance = 6,
                InstanceCount = 0,
                StartVertexLocation = 0,
                StartInstanceLocation = 0,
            };
            resetArgsUpload.Unmap(0, null);

            zeroStateUpload = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(stateBytes),
                ResourceStates.GenericRead);
            zeroStateUpload.Name = "Fensalir.GpuParticleZeroStateUpload";
            var mappedZero = zeroStateUpload.Map<byte>(0, (int)stateBytes);
            mappedZero.Clear();
            zeroStateUpload.Unmap(0, null);

            var paramStride = (uint)Unsafe.SizeOf<GpuParticleStepParamsGpu>();
            var spawnStride = (uint)Unsafe.SizeOf<GpuParticleSpawnGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var pBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(paramStride),
                    ResourceStates.GenericRead);
                pBuf.Name = $"Fensalir.GpuParticleStepParams[{i}]";
                paramBuffers[i] = pBuf;
                paramSrvs[i] = bindless.AllocateSrv(pBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = 1, StructureByteStride = paramStride },
                });

                var sBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer((ulong)spawnStride * maxSpawnsPerFrame),
                    ResourceStates.GenericRead);
                sBuf.Name = $"Fensalir.GpuParticleSpawns[{i}]";
                spawnBuffers[i] = sBuf;
                spawnSrvs[i] = bindless.AllocateSrv(sBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = maxSpawnsPerFrame, StructureByteStride = spawnStride },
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

    /// <summary>
    /// Marks the persistent particle pool to be zero-cleared on the next <see cref="RecordStep"/>.
    /// </summary>
    public void Clear()
    {
        needsClear = true;
        writeCursor = 0;
    }

    public void RecordStep(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        ReadOnlySpan<GpuParticleSpawnGpu> spawns,
        float deltaTime,
        float timeSeconds,
        float groundY = -1e5f,
        float restitution = 0.45f,
        bool restoreToCommon = true)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var spawnCount = (uint)Math.Min(spawns.Length, (int)maxSpawnsPerFrame);
        if (needsClear && zeroStateUpload is not null)
        {
            stateBuffer!.Transition(commandList, ResourceStates.CopyDest);
            commandList.CopyBufferRegion(
                stateBuffer.Resource,
                0,
                zeroStateUpload,
                0,
                (ulong)Unsafe.SizeOf<GpuParticleStateGpu>() * maxParticles);
            needsClear = false;
        }

        // Upload step params
        var pMapped = paramBuffers[frameSlotIndex]!.Map<GpuParticleStepParamsGpu>(0, 1);
        pMapped[0] = new GpuParticleStepParamsGpu
        {
            DeltaTime = deltaTime,
            TimeSeconds = timeSeconds,
            GroundY = groundY,
            Restitution = restitution,
            SpawnCount = spawnCount,
            MaxParticles = maxParticles,
        };
        paramBuffers[frameSlotIndex]!.Unmap(0, null);

        // Upload ring-buffered spawns
        if (spawnCount > 0)
        {
            var sMapped = spawnBuffers[frameSlotIndex]!.Map<GpuParticleSpawnGpu>(0, (int)spawnCount);
            for (var i = 0; i < (int)spawnCount; i++)
            {
                var sp = spawns[i];
                sp.PoolIndex = writeCursor;
                writeCursor = (writeCursor + 1u) % maxParticles;
                sMapped[i] = sp;
            }
            spawnBuffers[frameSlotIndex]!.Unmap(0, null);
        }

        // Reset IndirectDrawArgs to { 6, 0, 0, 0 }
        indirectArgsBuffer!.Transition(commandList, ResourceStates.CopyDest);
        commandList.CopyBufferRegion(
            indirectArgsBuffer.Resource,
            0,
            resetArgsUpload!,
            0,
            (ulong)Unsafe.SizeOf<GpuParticleIndirectArgs>());

        stateBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);
        aliveIndicesBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);
        indirectArgsBuffer.Transition(commandList, ResourceStates.UnorderedAccess);

        commandList.SetDescriptorHeaps(2, [bindless.ResourceHeap, bindless.SamplerHeap]);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetComputeRoot32BitConstant(0, paramSrvs[frameSlotIndex].Index, 0);
        commandList.SetComputeRoot32BitConstant(0, spawnSrvs[frameSlotIndex].Index, 1);
        commandList.SetComputeRoot32BitConstant(0, stateUav.Index, 2);
        commandList.SetComputeRoot32BitConstant(0, aliveIndicesUav.Index, 3);
        commandList.SetComputeRoot32BitConstant(0, indirectArgsUav.Index, 4);

        if (spawnCount > 0)
        {
            commandList.SetPipelineState(spawnPso!);
            var spawnGroups = (spawnCount + ThreadGroupSize - 1u) / ThreadGroupSize;
            commandList.Dispatch(spawnGroups, 1, 1);
            commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(stateBuffer.Resource));
        }

        commandList.SetPipelineState(stepPso!);
        var stepGroups = (maxParticles + ThreadGroupSize - 1u) / ThreadGroupSize;
        commandList.Dispatch(stepGroups, 1, 1);

        commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(stateBuffer.Resource));
        commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(aliveIndicesBuffer.Resource));
        commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(indirectArgsBuffer.Resource));

        if (restoreToCommon)
        {
            stateBuffer.Transition(commandList, ResourceStates.Common);
            aliveIndicesBuffer.Transition(commandList, ResourceStates.Common);
            indirectArgsBuffer.Transition(commandList, ResourceStates.Common);
        }
    }

    public void RecordDraw(
        ID3D12GraphicsCommandList commandList,
        BindlessSrv frameCameraSrv,
        PbrMeshPass pbrPass)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);

        stateBuffer!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        aliveIndicesBuffer!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        indirectArgsBuffer!.Transition(commandList, ResourceStates.IndirectArgument);

        pbrPass.HdrColor.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthRead);

        commandList.RSSetViewport(0, 0, pbrPass.Width, pbrPass.Height);
        commandList.RSSetScissorRect(new Vortice.RawRect(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.OMSetRenderTargets(pbrPass.HdrRtv, pbrPass.DepthReadOnlyDsv);

        commandList.SetDescriptorHeaps(2, [bindless.ResourceHeap, bindless.SamplerHeap]);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(drawPso!);
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        commandList.SetGraphicsRoot32BitConstant(0, frameCameraSrv.Index, 0);
        commandList.SetGraphicsRoot32BitConstant(0, stateSrv.Index, 1);
        commandList.SetGraphicsRoot32BitConstant(0, aliveIndicesSrv.Index, 2);

        commandList.ExecuteIndirect(commandSignature!, 1, indirectArgsBuffer.Resource, 0, null, 0);
        stateBuffer.Transition(commandList, ResourceStates.Common);
        aliveIndicesBuffer.Transition(commandList, ResourceStates.Common);
        indirectArgsBuffer.Transition(commandList, ResourceStates.Common);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (stateSrv.IsValid) bindless.Free(stateSrv);
        if (stateUav.IsValid) bindless.Free(stateUav);
        if (aliveIndicesSrv.IsValid) bindless.Free(aliveIndicesSrv);
        if (aliveIndicesUav.IsValid) bindless.Free(aliveIndicesUav);
        if (indirectArgsUav.IsValid) bindless.Free(indirectArgsUav);
        for (var i = 0; i < frameCount; i++)
        {
            if (paramSrvs[i].IsValid) bindless.Free(paramSrvs[i]);
            paramBuffers[i]?.Dispose();
            paramBuffers[i] = null;

            if (spawnSrvs[i].IsValid) bindless.Free(spawnSrvs[i]);
            spawnBuffers[i]?.Dispose();
            spawnBuffers[i] = null;
        }

        zeroStateUpload?.Dispose();
        resetArgsUpload?.Dispose();
        indirectArgsBuffer?.Dispose();
        aliveIndicesBuffer?.Dispose();
        stateBuffer?.Dispose();
        commandSignature?.Dispose();
        drawPso?.Dispose();
        stepPso?.Dispose();
        spawnPso?.Dispose();
    }
}
