using System.Numerics;
using System.Runtime.CompilerServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Standalone 1M-slot GPU fireworks pass ported from Rust to Dust
/// (<c>fireworks_compute.glsl</c> + <c>fireworks_draw.gdshader</c>) with GPU-side
/// <c>ClearParticles</c> (zero Upload mirror) and uniform wave-aggregated
/// <c>ExecuteIndirect</c> compaction directly into <see cref="PbrMeshPass.HdrColor"/>.
/// </summary>
public sealed unsafe class FireworksPass : IDisposable
{
    public const uint MaxCapacity = 1_048_576u;
    public const uint RealtimeCapacity = 262_144u;
    public const uint DefaultMaxEmitsPerFrame = 65_536u;
    public const uint MaxDispatchableCapacity = 65_535u * ThreadGroupSize; // 4,194,240 (D3D12 1D Dispatch limit)
    private const uint ThreadGroupSize = 64u;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? clearPso;
    private readonly ID3D12PipelineState? emitPso;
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

    private readonly ID3D12Resource?[] paramBuffers;
    private readonly BindlessSrv[] paramSrvs;
    private readonly ID3D12Resource?[] emitBuffers;
    private readonly BindlessSrv[] emitSrvs;
    private readonly ID3D12Resource?[] aliveCountReadbacks;
    private readonly ulong[] readbackEmitGen;
    private readonly bool[] readbackValid;

    private readonly int frameCount;
    private readonly uint maxParticles;
    private readonly uint maxEmitsPerFrame;
    private ulong emitGeneration;
    private uint writeCursor;
    private uint highWaterMark;
    private bool needsClear = true;
    private bool disposed;

    public D3D12TrackedResource StateBuffer => stateBuffer!;
    public D3D12TrackedResource AliveIndicesBuffer => aliveIndicesBuffer!;
    public D3D12TrackedResource IndirectArgsBuffer => indirectArgsBuffer!;
    public uint MaxParticles => maxParticles;
    public uint MaxEmitsPerFrame => maxEmitsPerFrame;
    public uint HighWaterMark => highWaterMark;
    public uint WriteCursor => writeCursor;

    public FireworksPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        int frameCount = FrameRing.DefaultFrameCount,
        uint maxParticles = RealtimeCapacity,
        uint maxEmitsPerFrame = DefaultMaxEmitsPerFrame)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        ValidateConstructorArgs(frameCount, maxParticles, maxEmitsPerFrame);

        this.frameCount = frameCount;
        this.maxParticles = maxParticles;
        this.maxEmitsPerFrame = maxEmitsPerFrame;

        paramBuffers = new ID3D12Resource?[frameCount];
        paramSrvs = new BindlessSrv[frameCount];
        emitBuffers = new ID3D12Resource?[frameCount];
        emitSrvs = new BindlessSrv[frameCount];
        aliveCountReadbacks = new ID3D12Resource?[frameCount];
        readbackEmitGen = new ulong[frameCount];
        readbackValid = new bool[frameCount];
        Array.Fill(paramSrvs, BindlessSrv.Invalid);
        Array.Fill(emitSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var clearCs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "FireworksStep.cs.hlsl"),
                "ClearParticles",
                DxcShaderCompiler.DefaultComputeProfile);
            var emitCs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "FireworksStep.cs.hlsl"),
                "EmitParticles",
                DxcShaderCompiler.DefaultComputeProfile);
            var stepCs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "FireworksStep.cs.hlsl"),
                "StepAndCompact",
                DxcShaderCompiler.DefaultComputeProfile);
            var vs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "Fireworks.vs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "Fireworks.ps.hlsl"),
                "main",
                DxcShaderCompiler.DefaultPixelProfile);

            clearPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = clearCs.ToArray(),
            });
            clearPso.Name = "Fensalir.FireworksClearPso";

            emitPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = emitCs.ToArray(),
            });
            emitPso.Name = "Fensalir.FireworksEmitPso";

            stepPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = stepCs.ToArray(),
            });
            stepPso.Name = "Fensalir.FireworksStepPso";

            drawPso = device.CreateGraphicsPipelineState(CreateDrawPsoDesc(bindless.RootSignature, vs.ToArray(), ps.ToArray()));
            drawPso.Name = "Fensalir.FireworksDrawPso";

            var argStride = (uint)Unsafe.SizeOf<GpuParticleIndirectArgs>();
            var argDescs = new IndirectArgumentDescription[]
            {
                new() { Type = IndirectArgumentType.Draw },
            };
            commandSignature = device.CreateCommandSignature<ID3D12CommandSignature>(
                new CommandSignatureDescription((int)argStride, argDescs),
                null);
            commandSignature.Name = "Fensalir.FireworksCommandSignature";

            // Persistent GPU state buffer (cleared on GPU via ClearParticles CS — 0 B upload mirror).
            var stateStride = (uint)Unsafe.SizeOf<FireworksParticleGpu>();
            var stateBytes = (ulong)stateStride * maxParticles;
            var stateRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(stateBytes, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            stateBuffer = new D3D12TrackedResource(stateRes, ResourceStates.Common, "Fensalir.FireworksState");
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
            aliveIndicesBuffer = new D3D12TrackedResource(aliveRes, ResourceStates.Common, "Fensalir.FireworksAliveIndices");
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
            indirectArgsBuffer = new D3D12TrackedResource(argsRes, ResourceStates.Common, "Fensalir.FireworksIndirectArgs");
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
            resetArgsUpload.Name = "Fensalir.FireworksResetArgsUpload";
            var mappedArgs = resetArgsUpload.Map<GpuParticleIndirectArgs>(0, 1);
            mappedArgs[0] = new GpuParticleIndirectArgs
            {
                VertexCountPerInstance = 6,
                InstanceCount = 0,
                StartVertexLocation = 0,
                StartInstanceLocation = 0,
            };
            resetArgsUpload.Unmap(0, null);

            var paramStride = (uint)Unsafe.SizeOf<FireworksStepParamsGpu>();
            var emitStride = (uint)Unsafe.SizeOf<FireworksParticleGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var pBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(paramStride),
                    ResourceStates.GenericRead);
                pBuf.Name = $"Fensalir.FireworksStepParams[{i}]";
                paramBuffers[i] = pBuf;
                paramSrvs[i] = bindless.AllocateSrv(pBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = 1, StructureByteStride = paramStride },
                });

                var eBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer((ulong)emitStride * maxEmitsPerFrame),
                    ResourceStates.GenericRead);
                eBuf.Name = $"Fensalir.FireworksEmits[{i}]";
                emitBuffers[i] = eBuf;
                emitSrvs[i] = bindless.AllocateSrv(eBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = maxEmitsPerFrame, StructureByteStride = emitStride },
                });

                var rb = device.CreateCommittedResource(
                    HeapType.Readback,
                    ResourceDescription.Buffer(sizeof(uint)),
                    ResourceStates.CopyDest);
                rb.Name = $"Fensalir.FireworksAliveCountReadback[{i}]";
                aliveCountReadbacks[i] = rb;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static void ValidateConstructorArgs(int frameCount, uint maxParticles, uint maxEmitsPerFrame)
    {
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }
        if (maxParticles < 1 || maxParticles > MaxDispatchableCapacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxParticles),
                maxParticles,
                $"maxParticles must be in [1, {MaxDispatchableCapacity}].");
        }
        if (maxEmitsPerFrame < 1 || maxEmitsPerFrame > maxParticles)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxEmitsPerFrame),
                maxEmitsPerFrame,
                $"maxEmitsPerFrame must be in [1, {maxParticles}] (<= maxParticles to prevent single-dispatch UAV write-write races).");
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
            DestinationBlend = Blend.One,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.Zero,
            DestinationBlendAlpha = Blend.One,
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
    /// Marks the persistent fireworks pool to be zero-cleared on the GPU on the next
    /// <see cref="RecordStep"/> and resets the ring cursor and high-water mark.
    /// </summary>
    internal static float SanitizeDeltaTime(float deltaTime) =>
        float.IsFinite(deltaTime) ? Math.Clamp(deltaTime, 0f, 0.1f) : 0f;

    public void Clear()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        emitGeneration++;
        Array.Clear(readbackValid);
        needsClear = true;
        writeCursor = 0;
        highWaterMark = 0;
    }

    /// <summary>
    /// Records GPU particle clear, ring-scatter emit, physics step, and wave-aggregated compaction.
    /// Contract: callers must invoke <see cref="RecordStep"/> at most once per
    /// <paramref name="frameSlotIndex"/> per in-flight frame (before the GPU finishes executing
    /// the previously submitted command list for that slot), as per-slot upload param/emit buffers
    /// are overwritten in place.
    /// </summary>
    public void RecordStep(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        ReadOnlySpan<FireworksParticleGpu> spawns,
        float deltaTime,
        float simTime,
        Vector2 windXZ = default,
        bool restoreToCommon = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        if ((uint)spawns.Length > maxEmitsPerFrame)
        {
            throw new ArgumentOutOfRangeException(
                nameof(spawns),
                spawns.Length,
                $"Emit batch size ({spawns.Length}) exceeds MaxEmitsPerFrame ({maxEmitsPerFrame}).");
        }

        if (readbackValid[frameSlotIndex])
        {
            var rb = aliveCountReadbacks[frameSlotIndex]!;
            var rbMapped = rb.Map<uint>(0, 1);
            uint aliveCount;
            try
            {
                aliveCount = rbMapped[0];
            }
            finally
            {
                rb.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
                readbackValid[frameSlotIndex] = false;
            }

            if (aliveCount == 0u && readbackEmitGen[frameSlotIndex] == emitGeneration)
            {
                highWaterMark = 0u;
                writeCursor = 0u;
            }
        }

        var safeDt = SanitizeDeltaTime(deltaTime);
        var emitCount = (uint)spawns.Length;
        var runClear = needsClear;
        var clearCount = runClear ? maxParticles : 0u;
        needsClear = false;

        var emitStartSlot = writeCursor;
        if (emitCount > 0u)
        {
            emitGeneration++;
            writeCursor = (uint)(((ulong)writeCursor + emitCount) % maxParticles);
            highWaterMark = (uint)Math.Min(maxParticles, (ulong)highWaterMark + emitCount);
        }

        var runEmit = emitCount > 0u;
        var runStep = highWaterMark > 0u && (safeDt > 0f || runEmit || runClear);
        if (!runClear && !runEmit && !runStep)
        {
            return;
        }

        var pMapped = paramBuffers[frameSlotIndex]!.Map<FireworksStepParamsGpu>(0, 1);
        pMapped[0] = new FireworksStepParamsGpu
        {
            DeltaTime = safeDt,
            SimTime = float.IsFinite(simTime) ? simTime : 0f,
            WindX = float.IsFinite(windXZ.X) ? windXZ.X : 0f,
            WindZ = float.IsFinite(windXZ.Y) ? windXZ.Y : 0f,
            EmitCount = emitCount,
            RingCursor = emitStartSlot,
            Capacity = maxParticles,
            ActiveCount = highWaterMark,
            ClearCount = clearCount,
        };
        paramBuffers[frameSlotIndex]!.Unmap(0, null);

        if (runEmit)
        {
            var eMapped = emitBuffers[frameSlotIndex]!.Map<FireworksParticleGpu>(0, (int)emitCount);
            spawns.CopyTo(eMapped);
            emitBuffers[frameSlotIndex]!.Unmap(0, null);
        }

        if (runClear || runStep)
        {
            indirectArgsBuffer!.Transition(commandList, ResourceStates.CopyDest);
            commandList.CopyBufferRegion(
                indirectArgsBuffer.Resource,
                0,
                resetArgsUpload!,
                0,
                (ulong)Unsafe.SizeOf<GpuParticleIndirectArgs>());
        }

        stateBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);
        aliveIndicesBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);
        indirectArgsBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);

        commandList.SetDescriptorHeaps(2, [bindless.ResourceHeap, bindless.SamplerHeap]);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetComputeRoot32BitConstant(0, paramSrvs[frameSlotIndex].Index, 0);
        commandList.SetComputeRoot32BitConstant(0, emitSrvs[frameSlotIndex].Index, 1);
        commandList.SetComputeRoot32BitConstant(0, stateUav.Index, 2);
        commandList.SetComputeRoot32BitConstant(0, aliveIndicesUav.Index, 3);
        commandList.SetComputeRoot32BitConstant(0, indirectArgsUav.Index, 4);

        if (runClear)
        {
            commandList.SetPipelineState(clearPso!);
            var clearGroups = (clearCount + ThreadGroupSize - 1u) / ThreadGroupSize;
            commandList.Dispatch(clearGroups, 1, 1);
            commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(stateBuffer.Resource));
        }

        if (runEmit)
        {
            commandList.SetPipelineState(emitPso!);
            var emitGroups = (emitCount + ThreadGroupSize - 1u) / ThreadGroupSize;
            commandList.Dispatch(emitGroups, 1, 1);
            commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(stateBuffer.Resource));
        }

        if (runStep)
        {
            commandList.SetPipelineState(stepPso!);
            var stepGroups = (highWaterMark + ThreadGroupSize - 1u) / ThreadGroupSize;
            commandList.Dispatch(stepGroups, 1, 1);
            commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(stateBuffer.Resource));
            commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(aliveIndicesBuffer.Resource));
            commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(indirectArgsBuffer.Resource));
        }

        if (runClear || runStep)
        {
            indirectArgsBuffer.Transition(commandList, ResourceStates.CopySource);
            commandList.CopyBufferRegion(
                aliveCountReadbacks[frameSlotIndex]!,
                0ul,
                indirectArgsBuffer.Resource,
                sizeof(uint),
                sizeof(uint));
            readbackEmitGen[frameSlotIndex] = emitGeneration;
            readbackValid[frameSlotIndex] = true;
        }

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
        PbrMeshPass pbrPass,
        float simTime)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);

        if (highWaterMark == 0u)
        {
            return;
        }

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

        var safeSimTime = float.IsFinite(simTime) ? simTime : 0f;
        commandList.SetGraphicsRoot32BitConstant(0, frameCameraSrv.Index, 0);
        commandList.SetGraphicsRoot32BitConstant(0, stateSrv.Index, 1);
        commandList.SetGraphicsRoot32BitConstant(0, aliveIndicesSrv.Index, 2);
        commandList.SetGraphicsRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(safeSimTime), 3);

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

        if (stateSrv.IsValid) bindless.Retire(stateSrv);
        if (stateUav.IsValid) bindless.Retire(stateUav);
        if (aliveIndicesSrv.IsValid) bindless.Retire(aliveIndicesSrv);
        if (aliveIndicesUav.IsValid) bindless.Retire(aliveIndicesUav);
        if (indirectArgsUav.IsValid) bindless.Retire(indirectArgsUav);
        for (var i = 0; i < frameCount; i++)
        {
            bindless.RetireResource(aliveCountReadbacks[i]);
            aliveCountReadbacks[i] = null;

            if (paramSrvs[i].IsValid) bindless.Retire(paramSrvs[i]);
            bindless.RetireResource(paramBuffers[i]);
            paramBuffers[i] = null;

            if (emitSrvs[i].IsValid) bindless.Retire(emitSrvs[i]);
            bindless.RetireResource(emitBuffers[i]);
            emitBuffers[i] = null;
        }

        bindless.RetireResource(resetArgsUpload);
        bindless.RetireResource(indirectArgsBuffer);
        bindless.RetireResource(aliveIndicesBuffer);
        bindless.RetireResource(stateBuffer);
        bindless.RetireResource(commandSignature);
        bindless.RetireResource(drawPso);
        bindless.RetireResource(stepPso);
        bindless.RetireResource(emitPso);
        bindless.RetireResource(clearPso);
    }
}
