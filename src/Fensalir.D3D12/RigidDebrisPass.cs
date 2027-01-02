using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.D3D12;

/// <summary>
/// Standalone GPU DEM + live OBB-colliding rigid-body debris pass.
/// Owns a persistent ring pool of rigid debris boxes, simulates physics + atomic compaction
/// via <c>RigidDebrisStep.cs.hlsl</c>, and renders instanced opaque PBR boxes via <c>ExecuteIndirect</c>
/// directly into <see cref="PbrMeshPass"/>'s 4-RT G-Buffer + Reverse-Z depth buffer.
/// </summary>
public sealed unsafe class RigidDebrisPass : IDisposable
{
    public const uint DefaultMaxDebris = 4_096;
    public const uint DefaultMaxSpawnsPerFrame = 512;
    public const uint DefaultMaxColliders = 64;
    public const uint CubeVertexCount = 36;
    private const uint ThreadGroupSize = 64;
    public const uint MaxDispatchableCapacity = 65_535u * ThreadGroupSize;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? spawnPso;
    private readonly ID3D12PipelineState? stepPso;
    private readonly ID3D12PipelineState? drawPso;
    private readonly ID3D12CommandSignature? commandSignature;
    private BindlessSampler linearClampSampler = BindlessSampler.Invalid;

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
    private readonly ID3D12Resource?[] colliderBuffers;
    private readonly BindlessSrv[] colliderSrvs;

    private readonly int frameCount;
    private readonly uint maxDebris;
    private readonly uint maxSpawnsPerFrame;
    private readonly uint maxColliders;
    private uint writeCursor;
    private bool needsClear = true;
    private bool disposed;

    public D3D12TrackedResource StateBuffer => stateBuffer!;
    public D3D12TrackedResource AliveIndicesBuffer => aliveIndicesBuffer!;
    public D3D12TrackedResource IndirectArgsBuffer => indirectArgsBuffer!;
    public uint MaxDebris => maxDebris;
    public uint MaxSpawnsPerFrame => maxSpawnsPerFrame;
    public uint MaxColliders => maxColliders;

    public RigidDebrisPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        int frameCount = FrameRing.DefaultFrameCount,
        uint maxDebris = DefaultMaxDebris,
        uint maxSpawnsPerFrame = DefaultMaxSpawnsPerFrame,
        uint maxColliders = DefaultMaxColliders)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        ValidateConstructorArgs(frameCount, maxDebris, maxSpawnsPerFrame, maxColliders);

        this.frameCount = frameCount;
        this.maxDebris = maxDebris;
        this.maxSpawnsPerFrame = maxSpawnsPerFrame;
        this.maxColliders = maxColliders;

        paramBuffers = new ID3D12Resource?[frameCount];
        paramSrvs = new BindlessSrv[frameCount];
        spawnBuffers = new ID3D12Resource?[frameCount];
        spawnSrvs = new BindlessSrv[frameCount];
        colliderBuffers = new ID3D12Resource?[frameCount];
        colliderSrvs = new BindlessSrv[frameCount];
        Array.Fill(paramSrvs, BindlessSrv.Invalid);
        Array.Fill(spawnSrvs, BindlessSrv.Invalid);
        Array.Fill(colliderSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var spawnCs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "RigidDebrisStep.cs.hlsl"),
                "SpawnDebris",
                DxcShaderCompiler.DefaultComputeProfile);
            var stepCs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "RigidDebrisStep.cs.hlsl"),
                "StepAndCompact",
                DxcShaderCompiler.DefaultComputeProfile);
            var vs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "RigidDebris.vs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "RigidDebris.ps.hlsl"),
                "main",
                DxcShaderCompiler.DefaultPixelProfile);

            spawnPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = spawnCs.ToArray(),
            });
            spawnPso.Name = "Fensalir.RigidDebrisSpawnPso";

            stepPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = stepCs.ToArray(),
            });
            stepPso.Name = "Fensalir.RigidDebrisStepPso";

            drawPso = device.CreateGraphicsPipelineState(CreateDrawPsoDesc(bindless.RootSignature, vs.ToArray(), ps.ToArray()));
            drawPso.Name = "Fensalir.RigidDebrisDrawPso";

            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);

            var argStride = (uint)Unsafe.SizeOf<RigidDebrisIndirectArgs>();
            var argDescs = new IndirectArgumentDescription[]
            {
                new() { Type = IndirectArgumentType.Draw },
            };
            commandSignature = device.CreateCommandSignature<ID3D12CommandSignature>(
                new CommandSignatureDescription((int)argStride, argDescs),
                null);
            commandSignature.Name = "Fensalir.RigidDebrisCommandSignature";

            var stateStride = (uint)Unsafe.SizeOf<RigidDebrisStateGpu>();
            var stateBytes = (ulong)stateStride * maxDebris;
            if (stateBytes > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxDebris),
                    maxDebris,
                    $"State buffer size ({stateBytes} bytes) exceeds maximum single-upload limit ({int.MaxValue} bytes).");
            }
            var stateRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(stateBytes, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            stateBuffer = new D3D12TrackedResource(stateRes, ResourceStates.Common, "Fensalir.RigidDebrisState");
            stateSrv = bindless.AllocateSrv(stateRes, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = maxDebris, StructureByteStride = stateStride },
            });
            stateUav = bindless.AllocateUav(stateRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = maxDebris, StructureByteStride = stateStride },
            });

            var aliveBytes = (ulong)sizeof(uint) * maxDebris;
            var aliveRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(aliveBytes, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            aliveIndicesBuffer = new D3D12TrackedResource(aliveRes, ResourceStates.Common, "Fensalir.RigidDebrisAliveIndices");
            aliveIndicesSrv = bindless.AllocateSrv(aliveRes, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = maxDebris, StructureByteStride = sizeof(uint) },
            });
            aliveIndicesUav = bindless.AllocateUav(aliveRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = maxDebris, StructureByteStride = sizeof(uint) },
            });

            var argsRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(argStride, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            indirectArgsBuffer = new D3D12TrackedResource(argsRes, ResourceStates.Common, "Fensalir.RigidDebrisIndirectArgs");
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
            resetArgsUpload.Name = "Fensalir.RigidDebrisResetArgsUpload";
            var mappedArgs = resetArgsUpload.Map<RigidDebrisIndirectArgs>(0, 1);
            mappedArgs[0] = new RigidDebrisIndirectArgs
            {
                VertexCountPerInstance = CubeVertexCount,
                InstanceCount = 0,
                StartVertexLocation = 0,
                StartInstanceLocation = 0,
            };
            resetArgsUpload.Unmap(0, null);

            zeroStateUpload = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(stateBytes),
                ResourceStates.GenericRead);
            zeroStateUpload.Name = "Fensalir.RigidDebrisZeroStateUpload";
            var mappedZero = zeroStateUpload.Map<byte>(0, (int)stateBytes);
            mappedZero.Clear();
            zeroStateUpload.Unmap(0, null);

            var paramStride = (uint)Unsafe.SizeOf<RigidDebrisStepParamsGpu>();
            var spawnStride = (uint)Unsafe.SizeOf<RigidDebrisSpawnGpu>();
            var colliderStride = (uint)Unsafe.SizeOf<RigidDebrisObbColliderGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var pBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(paramStride),
                    ResourceStates.GenericRead);
                pBuf.Name = $"Fensalir.RigidDebrisStepParams[{i}]";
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
                sBuf.Name = $"Fensalir.RigidDebrisSpawns[{i}]";
                spawnBuffers[i] = sBuf;
                spawnSrvs[i] = bindless.AllocateSrv(sBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = maxSpawnsPerFrame, StructureByteStride = spawnStride },
                });

                var cBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer((ulong)colliderStride * maxColliders),
                    ResourceStates.GenericRead);
                cBuf.Name = $"Fensalir.RigidDebrisColliders[{i}]";
                colliderBuffers[i] = cBuf;
                colliderSrvs[i] = bindless.AllocateSrv(cBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = maxColliders, StructureByteStride = colliderStride },
                });
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static void ValidateConstructorArgs(
        int frameCount,
        uint maxDebris,
        uint maxSpawnsPerFrame,
        uint maxColliders)
    {
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }
        if (maxDebris < 1 || maxDebris > MaxDispatchableCapacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxDebris),
                maxDebris,
                $"maxDebris must be in [1, {MaxDispatchableCapacity}].");
        }
        if (maxSpawnsPerFrame < 1 || maxSpawnsPerFrame > MaxDispatchableCapacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxSpawnsPerFrame),
                maxSpawnsPerFrame,
                $"maxSpawnsPerFrame must be in [1, {MaxDispatchableCapacity}].");
        }
        if (maxColliders < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxColliders), maxColliders, "maxColliders must be >= 1.");
        }
        var stateBytes = (ulong)Unsafe.SizeOf<RigidDebrisStateGpu>() * maxDebris;
        if (stateBytes > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxDebris),
                maxDebris,
                $"State buffer size ({stateBytes} bytes) exceeds maximum single-upload limit ({int.MaxValue} bytes).");
        }
    }

    private static GraphicsPipelineStateDescription CreateDrawPsoDesc(
        ID3D12RootSignature rootSignature,
        byte[] vsBytecode,
        byte[] psBytecode)
    {
        var depth = DepthStencilDescription.Default;
        depth.DepthEnable = true;
        depth.DepthWriteMask = DepthWriteMask.All;
        depth.DepthFunc = ComparisonFunction.GreaterEqual;

        return new GraphicsPipelineStateDescription
        {
            RootSignature = rootSignature,
            VertexShader = vsBytecode,
            PixelShader = psBytecode,
            BlendState = BlendDescription.Opaque,
            SampleMask = uint.MaxValue,
            RasterizerState = new RasterizerDescription
            {
                FillMode = FillMode.Solid,
                CullMode = CullMode.Back,
                FrontCounterClockwise = true,
                DepthClipEnable = true,
            },
            DepthStencilState = depth,
            InputLayout = new InputLayoutDescription([]),
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats =
            [
                PbrMeshPass.HdrFormat,
                PbrMeshPass.VelocityFormat,
                PbrMeshPass.NormalRoughnessFormat,
                PbrMeshPass.AlbedoMetallicFormat,
            ],
            DepthStencilFormat = PbrMeshPass.DepthFormat,
            SampleDescription = new SampleDescription(1, 0),
        };
    }

    internal static float SanitizeFadeDuration(float fadeDuration) =>
        float.IsFinite(fadeDuration) ? MathF.Max(0f, fadeDuration) : 1.2f;

    internal static float SanitizeDemNormalStep(float demNormalStep) =>
        float.IsFinite(demNormalStep) && demNormalStep > 0f ? demNormalStep : 0.5f;

    internal static System.Numerics.Vector4 SanitizeDemInfo(System.Numerics.Vector4 demInfo) =>
        new(
            float.IsFinite(demInfo.X) ? demInfo.X : 0f,
            float.IsFinite(demInfo.Y) ? demInfo.Y : 0f,
            float.IsFinite(demInfo.Z) && demInfo.Z > 0f ? demInfo.Z : 1f,
            float.IsFinite(demInfo.W) && demInfo.W >= 2f ? demInfo.W : 2f);

    internal static System.Numerics.Vector4 SanitizeVec4(
        System.Numerics.Vector4 v,
        System.Numerics.Vector4 fallback) =>
        new(
            float.IsFinite(v.X) ? v.X : fallback.X,
            float.IsFinite(v.Y) ? v.Y : fallback.Y,
            float.IsFinite(v.Z) ? v.Z : fallback.Z,
            float.IsFinite(v.W) ? v.W : fallback.W);

    internal static RigidDebrisObbColliderGpu SanitizeCollider(in RigidDebrisObbColliderGpu coll)
    {
        var copy = coll;
        copy.Restitution = float.IsFinite(coll.Restitution) ? Math.Clamp(coll.Restitution, 0f, 1f) : 0.35f;
        copy.Friction = float.IsFinite(coll.Friction) ? Math.Clamp(coll.Friction, 0f, 10f) : 0.55f;
        return copy;
    }
    /// <summary>
    /// Marks the persistent debris pool to be zero-cleared on the next <see cref="RecordStep"/>,
    /// and prevents <see cref="RecordDraw"/> from rendering stale debris before the next step runs.
    /// </summary>
    public void Clear()
    {
        needsClear = true;
        writeCursor = 0;
    }

    /// <summary>
    /// Advances the GPU rigid debris simulation by <paramref name="deltaTime"/> and compacts live indices.
    /// Uploads into <paramref name="frameSlotIndex"/>'s per-slot parameter, spawn, and collider buffers;
    /// callers must issue at most one <see cref="RecordStep"/> per <paramref name="frameSlotIndex"/> per in-flight frame.
    /// </summary>
    public void RecordStep(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        ReadOnlySpan<RigidDebrisSpawnGpu> spawns,
        ReadOnlySpan<RigidDebrisObbColliderGpu> colliders,
        float deltaTime,
        float timeSeconds,
        in RigidDebrisDemConfig dem,
        float groundY = -1e5f,
        float gravity = -20f,
        float fadeDuration = 1.2f,
        bool restoreToCommon = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var activeSpawns = spawns.Length > (int)maxSpawnsPerFrame
            ? spawns[..(int)maxSpawnsPerFrame]
            : spawns;
        if (activeSpawns.Length > (int)maxDebris)
        {
            var skipped = (uint)(activeSpawns.Length - (int)maxDebris);
            writeCursor = (writeCursor + skipped) % maxDebris;
            activeSpawns = activeSpawns[(int)skipped..];
        }
        var spawnCount = (uint)activeSpawns.Length;
        var colliderCount = (uint)Math.Min(colliders.Length, (int)maxColliders);

        if (needsClear && zeroStateUpload is not null)
        {
            stateBuffer!.Transition(commandList, ResourceStates.CopyDest);
            commandList.CopyBufferRegion(
                stateBuffer.Resource,
                0,
                zeroStateUpload,
                0,
                (ulong)Unsafe.SizeOf<RigidDebrisStateGpu>() * maxDebris);
            needsClear = false;
        }

        var bounds = SanitizeVec4(dem.DeltaTexGutterBounds, new System.Numerics.Vector4(0f, 0f, -1e4f, 1e4f));
        if (bounds == System.Numerics.Vector4.Zero)
        {
            bounds = new System.Numerics.Vector4(0f, 0f, -1e4f, 1e4f);
        }

        var safeDt = float.IsFinite(deltaTime) ? Math.Clamp(deltaTime, 0f, 0.1f) : 0f;
        var safeTime = float.IsFinite(timeSeconds) ? timeSeconds : 0f;
        var safeGravity = float.IsFinite(gravity) ? gravity : -20f;
        var safeGroundY = float.IsFinite(groundY) ? groundY : -1e5f;
        var safeFade = SanitizeFadeDuration(fadeDuration);
        var safeDemInfo = SanitizeDemInfo(dem.DemInfo);
        var safeTileOriginSizeInner = SanitizeVec4(dem.DeltaTileOriginSizeInner, System.Numerics.Vector4.Zero);
        var safeDemNormalStep = SanitizeDemNormalStep(dem.DemNormalStep);

        var pMapped = paramBuffers[frameSlotIndex]!.Map<RigidDebrisStepParamsGpu>(0, 1);
        pMapped[0] = new RigidDebrisStepParamsGpu
        {
            DeltaTime = safeDt,
            TimeSeconds = safeTime,
            Gravity = safeGravity,
            GroundY = safeGroundY,
            SpawnCount = spawnCount,
            MaxDebris = maxDebris,
            ColliderCount = colliderCount,
            BaseDemSrv = dem.BaseDemSrv is { IsValid: true } b ? b.Index : BindlessSrv.InvalidIndex,
            DeltaHeightSrv = dem.DeltaHeightSrv is { IsValid: true } dh ? dh.Index : BindlessSrv.InvalidIndex,
            LinearClampSampler = linearClampSampler.Index,
            LinearDrag = 0.08f,
            AngularDrag = 0.12f,
            DemInfo = safeDemInfo,
            DeltaTileOriginSizeInner = safeTileOriginSizeInner,
            DeltaTexGutterBounds = bounds,
            FadeDuration = safeFade,
            SleepLinSpeed = 0.35f,
            SleepAngSpeed = 0.55f,
            SleepFrameThreshold = 12u,
            GroundRestitutionScale = 1.0f,
            GroundFriction = 0.62f,
            DemNormalStep = safeDemNormalStep,
            BounceMinSpeed = 1.4f,
        };
        paramBuffers[frameSlotIndex]!.Unmap(0, null);

        if (spawnCount > 0)
        {
            var sMapped = spawnBuffers[frameSlotIndex]!.Map<RigidDebrisSpawnGpu>(0, (int)spawnCount);
            for (var i = 0; i < (int)spawnCount; i++)
            {
                var sp = activeSpawns[i];
                sp.PoolIndex = writeCursor;
                writeCursor = (writeCursor + 1u) % maxDebris;
                sMapped[i] = sp;
            }
            spawnBuffers[frameSlotIndex]!.Unmap(0, null);
        }

        if (colliderCount > 0)
        {
            var cMapped = colliderBuffers[frameSlotIndex]!.Map<RigidDebrisObbColliderGpu>(0, (int)colliderCount);
            for (var i = 0; i < (int)colliderCount; i++)
            {
                cMapped[i] = SanitizeCollider(in colliders[i]);
            }
            colliderBuffers[frameSlotIndex]!.Unmap(0, null);
        }

        indirectArgsBuffer!.Transition(commandList, ResourceStates.CopyDest);
        commandList.CopyBufferRegion(
            indirectArgsBuffer.Resource,
            0,
            resetArgsUpload!,
            0,
            (ulong)Unsafe.SizeOf<RigidDebrisIndirectArgs>());

        stateBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);
        aliveIndicesBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);
        indirectArgsBuffer.Transition(commandList, ResourceStates.UnorderedAccess);

        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);

        var rc = new StepRootConstants
        {
            ParamsSrv = paramSrvs[frameSlotIndex].Index,
            SpawnSrv = spawnSrvs[frameSlotIndex].Index,
            ColliderSrv = colliderSrvs[frameSlotIndex].Index,
            StateUav = stateUav.Index,
            AliveIndicesUav = aliveIndicesUav.Index,
            IndirectArgsUav = indirectArgsUav.Index,
        };
        commandList.SetComputeRoot32BitConstants(0, 6, &rc, 0);

        if (spawnCount > 0)
        {
            commandList.SetPipelineState(spawnPso!);
            var spawnGroups = (spawnCount + ThreadGroupSize - 1u) / ThreadGroupSize;
            commandList.Dispatch(spawnGroups, 1, 1);
            commandList.ResourceBarrierUnorderedAccessView(stateBuffer.Resource);
        }

        commandList.SetPipelineState(stepPso!);
        var stepGroups = (maxDebris + ThreadGroupSize - 1u) / ThreadGroupSize;
        commandList.Dispatch(stepGroups, 1, 1);

        commandList.ResourceBarrierUnorderedAccessView(stateBuffer.Resource);
        commandList.ResourceBarrierUnorderedAccessView(aliveIndicesBuffer.Resource);
        commandList.ResourceBarrierUnorderedAccessView(indirectArgsBuffer.Resource);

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
        BindlessSrv frameLightingSrv,
        PbrMeshPass pbrPass,
        float fadeDuration = 1.2f,
        uint activeVerse = uint.MaxValue,
        BindlessSrv? verseIdSrv = null,
        BindlessSrv? portalBufferSrv = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);

        if (needsClear)
        {
            return;
        }

        var safeFade = SanitizeFadeDuration(fadeDuration);

        stateBuffer!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        aliveIndicesBuffer!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        indirectArgsBuffer!.Transition(commandList, ResourceStates.IndirectArgument);

        pbrPass.HdrColor.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.VelocityTarget.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.NormalRoughnessTarget.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.AlbedoMetallicTarget.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthWrite);

        var rtvs = new[]
        {
            pbrPass.HdrRtv,
            pbrPass.VelocityRtv,
            pbrPass.NormalRoughnessRtv,
            pbrPass.AlbedoMetallicRtv,
        };
        commandList.OMSetRenderTargets(rtvs, pbrPass.DepthDsv);
        commandList.RSSetViewport(new Viewport(0, 0, pbrPass.Width, pbrPass.Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(drawPso!);

        var rc = new DrawRootConstants
        {
            FrameCameraSrv = frameCameraSrv.Index,
            FrameLightingSrv = frameLightingSrv.Index,
            StateSrv = stateSrv.Index,
            AliveIndicesSrv = aliveIndicesSrv.Index,
            ClampSamplerIdx = linearClampSampler.Index,
            ActiveVerse = activeVerse,
            VerseIdSrv = verseIdSrv is { IsValid: true } v ? v.Index : BindlessSrv.InvalidIndex,
            PortalBufferSrv = portalBufferSrv is { IsValid: true } p ? p.Index : BindlessSrv.InvalidIndex,
            FadeDurationBits = BitConverter.SingleToUInt32Bits(safeFade),
        };
        commandList.SetGraphicsRoot32BitConstants(0, 9, &rc, 0);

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

        if (linearClampSampler.IsValid) bindless.Retire(linearClampSampler);
        linearClampSampler = BindlessSampler.Invalid;

        if (stateSrv.IsValid) bindless.Retire(stateSrv);
        if (stateUav.IsValid) bindless.Retire(stateUav);
        if (aliveIndicesSrv.IsValid) bindless.Retire(aliveIndicesSrv);
        if (aliveIndicesUav.IsValid) bindless.Retire(aliveIndicesUav);
        if (indirectArgsUav.IsValid) bindless.Retire(indirectArgsUav);

        for (var i = 0; i < frameCount; i++)
        {
            if (paramSrvs[i].IsValid) bindless.Retire(paramSrvs[i]);
            paramSrvs[i] = BindlessSrv.Invalid;
            bindless.RetireResource(paramBuffers[i]);
            paramBuffers[i] = null;

            if (spawnSrvs[i].IsValid) bindless.Retire(spawnSrvs[i]);
            spawnSrvs[i] = BindlessSrv.Invalid;
            bindless.RetireResource(spawnBuffers[i]);
            spawnBuffers[i] = null;

            if (colliderSrvs[i].IsValid) bindless.Retire(colliderSrvs[i]);
            colliderSrvs[i] = BindlessSrv.Invalid;
            bindless.RetireResource(colliderBuffers[i]);
            colliderBuffers[i] = null;
        }

        bindless.RetireResource(zeroStateUpload);
        bindless.RetireResource(resetArgsUpload);
        bindless.RetireResource(indirectArgsBuffer);
        bindless.RetireResource(aliveIndicesBuffer);
        bindless.RetireResource(stateBuffer);
        bindless.RetireResource(commandSignature);
        bindless.RetireResource(drawPso);
        bindless.RetireResource(stepPso);
        bindless.RetireResource(spawnPso);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StepRootConstants
    {
        public uint ParamsSrv;
        public uint SpawnSrv;
        public uint ColliderSrv;
        public uint StateUav;
        public uint AliveIndicesUav;
        public uint IndirectArgsUav;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DrawRootConstants
    {
        public uint FrameCameraSrv;
        public uint FrameLightingSrv;
        public uint StateSrv;
        public uint AliveIndicesSrv;
        public uint ClampSamplerIdx;
        public uint ActiveVerse;
        public uint VerseIdSrv;
        public uint PortalBufferSrv;
        public uint FadeDurationBits;
    }
}
