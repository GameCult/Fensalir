using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Standalone SM 6.6 bindless 10-pass sparse bricked 3D Eulerian smoke/fire solver + fused GPU Fire VPL emitter:
/// 1. <c>FluidPatchIndirection.cs.hlsl</c> (<c>PatchIndirection</c> + <c>ClearGridUint</c>)
/// 2. <c>FluidClearBrick.cs.hlsl</c>
/// 3. <c>FluidSolidVoxelize.cs.hlsl</c>
/// 4. <c>FluidInject.cs.hlsl</c>
/// 5. <c>FluidAdvectForces.cs.hlsl</c>
/// 6. <c>FluidDivergence.cs.hlsl</c>
/// 7. <c>FluidJacobi.cs.hlsl</c>
/// 8. <c>FluidProject.cs.hlsl</c> (velocity projection + activity reduction + fused Fire VPL extraction)
/// 9. <c>FluidApronSync.cs.hlsl</c>
/// 10. <c>FluidExportFlowCache.cs.hlsl</c>
/// All cross-queue resources start and end in <see cref="ResourceStates.Common"/>.
/// </summary>
public sealed unsafe class SparseFluidPass : IDisposable
{
    public const uint DefaultMaxVpls = 256;
    public const int MaxInjectors = SparseFluidConstants.MaxInjectors;
    private const int MaxIndirPatchUpload = SparseFluidConstants.MaxBrickCap * 4;
    private const int MaxMacroPatchUpload = SparseFluidConstants.MaxBrickCap * 4;

    private readonly ID3D12Device device;
    private readonly BindlessHeap bindless;
    private readonly int frameCount;
    private readonly uint maxVpls;

    private ID3D12PipelineState? patchIndirPso;
    private ID3D12PipelineState? clearGridUintPso;
    private ID3D12PipelineState? clearBrickPso;
    private ID3D12PipelineState? solidVoxelizePso;
    private ID3D12PipelineState? injectPso;
    private ID3D12PipelineState? advectForcesPso;
    private ID3D12PipelineState? divergencePso;
    private ID3D12PipelineState? jacobiPso;
    private ID3D12PipelineState? projectPso;
    private ID3D12PipelineState? apronSyncPso;
    private ID3D12PipelineState? exportFlowCachePso;

    private BindlessSampler linearClampSampler = BindlessSampler.Invalid;

    // Tier-sized 3D atlases (ping-ponged scalar/vel/pressure + divSolid)
    private SparseFluidQualityTier currentTier;
    private SparseFluidQualityBudget budget;
    private readonly D3D12TrackedResource?[] scalarTex = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] scalarSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] scalarUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private readonly D3D12TrackedResource?[] velTex = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] velSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] velUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private readonly D3D12TrackedResource?[] pressureTex = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] pressureSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] pressureUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private D3D12TrackedResource? divSolidTex;
    private BindlessSrv divSolidSrv = BindlessSrv.Invalid;
    private BindlessUav divSolidUav = BindlessUav.Invalid;

    private int scalarReadIdx;
    private int pressureReadIdx;

    // 4-LOD indirection grids, macro mask, derived flow cache
    private readonly D3D12TrackedResource?[] indirTex = new D3D12TrackedResource?[SparseFluidConstants.LodCount];
    private readonly BindlessSrv[] indirSrvs = new BindlessSrv[SparseFluidConstants.LodCount];
    private readonly BindlessUav[] indirUavs = new BindlessUav[SparseFluidConstants.LodCount];

    private D3D12TrackedResource? macroMaskTex;
    private BindlessSrv macroMaskSrv = BindlessSrv.Invalid;
    private BindlessUav macroMaskUav = BindlessUav.Invalid;

    private D3D12TrackedResource? flowCacheTex;
    private BindlessSrv flowCacheSrv = BindlessSrv.Invalid;
    private BindlessUav flowCacheUav = BindlessUav.Invalid;

    // Fire VPL output + atomic count
    private D3D12TrackedResource? vplBuffer;
    private BindlessSrv vplSrv = BindlessSrv.Invalid;
    private BindlessUav vplUav = BindlessUav.Invalid;

    private D3D12TrackedResource? vplCountBuffer;
    private BindlessSrv vplCountSrv = BindlessSrv.Invalid;
    private BindlessUav vplCountUav = BindlessUav.Invalid;
    private ID3D12Resource? zeroCountUpload;
    private ID3D12Resource? zeroActivityUpload;

    // Per-frame-slot upload buffers & SRVs
    private readonly ID3D12Resource?[] paramsBuffers;
    private readonly BindlessSrv[] paramsSrvs;
    private readonly ID3D12Resource?[] brickMetaBuffers;
    private readonly BindlessSrv[] brickMetaSrvs;
    private readonly ID3D12Resource?[] activeBrickBuffers;
    private readonly BindlessSrv[] activeBrickSrvs;
    private readonly ID3D12Resource?[] dirtySolidBuffers;
    private readonly BindlessSrv[] dirtySolidSrvs;
    private readonly ID3D12Resource?[] newClearBuffers;
    private readonly BindlessSrv[] newClearSrvs;
    private readonly ID3D12Resource?[] injectorBuffers;
    private readonly BindlessSrv[] injectorSrvs;
    private readonly ID3D12Resource?[] solidObbBuffers;
    private readonly BindlessSrv[] solidObbSrvs;
    private readonly ID3D12Resource?[] indirPatchBuffers;
    private readonly BindlessSrv[] indirPatchSrvs;
    private readonly ID3D12Resource?[] macroPatchBuffers;
    private readonly BindlessSrv[] macroPatchSrvs;

    // Per-frame-slot activity UAV + Readback buffers (aligned with FrameRing slots)
    private readonly D3D12TrackedResource?[] activityBuffers;
    private readonly BindlessUav[] activityUavs;
    private readonly ID3D12Resource?[] activityReadbackBuffers;
    private readonly bool[] activityValidInSlot;
    private readonly int[] activityCountInSlot;
    private readonly uint[][] activitySlotGens;

    private bool needsGpuReset = true;
    private bool hasObservedResetEpoch;
    private uint lastResetEpoch;
    private bool flowCacheHasFluid = true;
    private bool flowCacheNeedsClear = true;
    private uint lastActiveBrickCount;
    private bool disposed;

    public SparseFluidPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        SparseFluidQualityTier tier = SparseFluidQualityTier.High,
        int frameCount = FrameRing.DefaultFrameCount,
        uint maxVpls = DefaultMaxVpls)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxVpls, 1u);

        device = fensalirDevice.Device;
        this.frameCount = frameCount;
        this.maxVpls = maxVpls;

        paramsBuffers = new ID3D12Resource?[frameCount];
        paramsSrvs = new BindlessSrv[frameCount];
        brickMetaBuffers = new ID3D12Resource?[frameCount];
        brickMetaSrvs = new BindlessSrv[frameCount];
        activeBrickBuffers = new ID3D12Resource?[frameCount];
        activeBrickSrvs = new BindlessSrv[frameCount];
        dirtySolidBuffers = new ID3D12Resource?[frameCount];
        dirtySolidSrvs = new BindlessSrv[frameCount];
        newClearBuffers = new ID3D12Resource?[frameCount];
        newClearSrvs = new BindlessSrv[frameCount];
        injectorBuffers = new ID3D12Resource?[frameCount];
        injectorSrvs = new BindlessSrv[frameCount];
        solidObbBuffers = new ID3D12Resource?[frameCount];
        solidObbSrvs = new BindlessSrv[frameCount];
        indirPatchBuffers = new ID3D12Resource?[frameCount];
        indirPatchSrvs = new BindlessSrv[frameCount];
        macroPatchBuffers = new ID3D12Resource?[frameCount];
        macroPatchSrvs = new BindlessSrv[frameCount];

        activityBuffers = new D3D12TrackedResource?[frameCount];
        activityUavs = new BindlessUav[frameCount];
        activityReadbackBuffers = new ID3D12Resource?[frameCount];
        activityValidInSlot = new bool[frameCount];
        activityCountInSlot = new int[frameCount];
        activitySlotGens = new uint[frameCount][];
        for (var i = 0; i < frameCount; i++)
        {
            activitySlotGens[i] = new uint[SparseFluidConstants.MaxBrickCap];
        }

        Array.Fill(paramsSrvs, BindlessSrv.Invalid);
        Array.Fill(brickMetaSrvs, BindlessSrv.Invalid);
        Array.Fill(activeBrickSrvs, BindlessSrv.Invalid);
        Array.Fill(dirtySolidSrvs, BindlessSrv.Invalid);
        Array.Fill(newClearSrvs, BindlessSrv.Invalid);
        Array.Fill(injectorSrvs, BindlessSrv.Invalid);
        Array.Fill(solidObbSrvs, BindlessSrv.Invalid);
        Array.Fill(indirPatchSrvs, BindlessSrv.Invalid);
        Array.Fill(macroPatchSrvs, BindlessSrv.Invalid);
        Array.Fill(activityUavs, BindlessUav.Invalid);
        Array.Fill(indirSrvs, BindlessSrv.Invalid);
        Array.Fill(indirUavs, BindlessUav.Invalid);

        try
        {
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            patchIndirPso = CreateComputePso(compiler, Path.Combine(shaderDir, "FluidPatchIndirection.cs.hlsl"), "PatchIndirection", "Fensalir.FluidPatchIndirectionPso");
            clearGridUintPso = CreateComputePso(compiler, Path.Combine(shaderDir, "FluidPatchIndirection.cs.hlsl"), "ClearGridUint", "Fensalir.FluidClearGridUintPso");
            clearBrickPso = CreateComputePso(compiler, Path.Combine(shaderDir, "FluidClearBrick.cs.hlsl"), "main", "Fensalir.FluidClearBrickPso");
            solidVoxelizePso = CreateComputePso(compiler, Path.Combine(shaderDir, "FluidSolidVoxelize.cs.hlsl"), "main", "Fensalir.FluidSolidVoxelizePso");
            injectPso = CreateComputePso(compiler, Path.Combine(shaderDir, "FluidInject.cs.hlsl"), "main", "Fensalir.FluidInjectPso");
            advectForcesPso = CreateComputePso(compiler, Path.Combine(shaderDir, "FluidAdvectForces.cs.hlsl"), "main", "Fensalir.FluidAdvectForcesPso");
            divergencePso = CreateComputePso(compiler, Path.Combine(shaderDir, "FluidDivergence.cs.hlsl"), "main", "Fensalir.FluidDivergencePso");
            jacobiPso = CreateComputePso(compiler, Path.Combine(shaderDir, "FluidJacobi.cs.hlsl"), "main", "Fensalir.FluidJacobiPso");
            projectPso = CreateComputePso(compiler, Path.Combine(shaderDir, "FluidProject.cs.hlsl"), "main", "Fensalir.FluidProjectPso");
            apronSyncPso = CreateComputePso(compiler, Path.Combine(shaderDir, "FluidApronSync.cs.hlsl"), "main", "Fensalir.FluidApronSyncPso");
            exportFlowCachePso = CreateComputePso(compiler, Path.Combine(shaderDir, "FluidExportFlowCache.cs.hlsl"), "main", "Fensalir.FluidExportFlowCachePso");

            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);

            for (var lod = 0; lod < SparseFluidConstants.LodCount; lod++)
            {
                var dim = SparseFluidConstants.IndirDims[lod];
                (indirTex[lod], indirSrvs[lod], indirUavs[lod]) = CreateTex3D(
                    Format.R16_UInt, (uint)dim.X, (uint)dim.Y, (uint)dim.Z, $"Fensalir.FluidIndir_L{lod}");
            }

            (macroMaskTex, macroMaskSrv, macroMaskUav) = CreateTex3D(
                Format.R8_UInt,
                (uint)SparseFluidConstants.MacroDim.X,
                (uint)SparseFluidConstants.MacroDim.Y,
                (uint)SparseFluidConstants.MacroDim.Z,
                "Fensalir.FluidMacroMask");

            (flowCacheTex, flowCacheSrv, flowCacheUav) = CreateTex3D(
                Format.R16G16B16A16_Float,
                SparseFluidConstants.FlowCacheDimX,
                SparseFluidConstants.FlowCacheDimY,
                SparseFluidConstants.FlowCacheDimZ,
                "Fensalir.FluidFlowCache");

            var vplStride = (uint)Unsafe.SizeOf<RestirLightGpu>();
            var vplBytes = (ulong)vplStride * maxVpls;
            var vplRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(vplBytes, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            vplBuffer = new D3D12TrackedResource(vplRes, ResourceStates.Common, "Fensalir.FluidFireVpls");
            vplSrv = bindless.AllocateSrv(vplRes, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = maxVpls, StructureByteStride = vplStride },
            });
            vplUav = bindless.AllocateUav(vplRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = maxVpls, StructureByteStride = vplStride },
            });

            var vplCntRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(4, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            vplCountBuffer = new D3D12TrackedResource(vplCntRes, ResourceStates.Common, "Fensalir.FluidFireVplCount");
            vplCountSrv = bindless.AllocateSrv(vplCntRes, new ShaderResourceViewDescription
            {
                Format = Format.R32_Typeless,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = 1, Flags = BufferShaderResourceViewFlags.Raw },
            });
            vplCountUav = bindless.AllocateUav(vplCntRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.R32_Typeless,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = 1, Flags = BufferUnorderedAccessViewFlags.Raw },
            });

            zeroCountUpload = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(4),
                ResourceStates.GenericRead);
            zeroCountUpload.Name = "Fensalir.FluidZeroCountUpload";
            zeroCountUpload.Map<uint>(0, 1)[0] = 0u;
            zeroCountUpload.Unmap(0, null);

            var maxActBytes = (ulong)SparseFluidConstants.MaxBrickCap * SparseFluidActivityGpu.StrideBytes;
            zeroActivityUpload = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(maxActBytes),
                ResourceStates.GenericRead);
            zeroActivityUpload.Name = "Fensalir.FluidZeroActivityUpload";
            zeroActivityUpload.Map<byte>(0, (int)maxActBytes).Clear();
            zeroActivityUpload.Unmap(0, null);

            for (var i = 0; i < frameCount; i++)
            {
                (paramsBuffers[i], paramsSrvs[i]) = CreateUploadStructured(1, SparseFluidParamsGpu.StrideBytes, $"Fensalir.FluidParams[{i}]");
                (brickMetaBuffers[i], brickMetaSrvs[i]) = CreateUploadStructured(SparseFluidConstants.MaxBrickCap, SparseFluidBrickMetaGpu.StrideBytes, $"Fensalir.FluidBrickMeta[{i}]");
                (activeBrickBuffers[i], activeBrickSrvs[i]) = CreateUploadStructured(SparseFluidConstants.MaxBrickCap, sizeof(uint), $"Fensalir.FluidActiveBricks[{i}]");
                (dirtySolidBuffers[i], dirtySolidSrvs[i]) = CreateUploadStructured(SparseFluidConstants.MaxBrickCap, sizeof(uint), $"Fensalir.FluidDirtySolidBricks[{i}]");
                (newClearBuffers[i], newClearSrvs[i]) = CreateUploadStructured(SparseFluidConstants.MaxBrickCap, sizeof(uint), $"Fensalir.FluidNewClearBricks[{i}]");
                (injectorBuffers[i], injectorSrvs[i]) = CreateUploadStructured(SparseFluidConstants.MaxInjectors, SparseFluidInjectorGpu.StrideBytes, $"Fensalir.FluidInjectors[{i}]");
                (solidObbBuffers[i], solidObbSrvs[i]) = CreateUploadStructured(SparseFluidConstants.MaxSolidObbs, Unsafe.SizeOf<RigidDebrisObbColliderGpu>(), $"Fensalir.FluidSolidObbs[{i}]");
                (indirPatchBuffers[i], indirPatchSrvs[i]) = CreateUploadStructured(MaxIndirPatchUpload, SparseFluidIndirectionPatchGpu.StrideBytes, $"Fensalir.FluidIndirPatches[{i}]");
                (macroPatchBuffers[i], macroPatchSrvs[i]) = CreateUploadStructured(MaxMacroPatchUpload, SparseFluidMacroPatchGpu.StrideBytes, $"Fensalir.FluidMacroPatches[{i}]");

                var actRes = device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Buffer(maxActBytes, ResourceFlags.AllowUnorderedAccess),
                    ResourceStates.Common);
                activityBuffers[i] = new D3D12TrackedResource(actRes, ResourceStates.Common, $"Fensalir.FluidActivity[{i}]");
                activityUavs[i] = bindless.AllocateUav(actRes, null, new UnorderedAccessViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = UnorderedAccessViewDimension.Buffer,
                    Buffer = new BufferUnorderedAccessView
                    {
                        FirstElement = 0,
                        NumElements = SparseFluidConstants.MaxBrickCap,
                        StructureByteStride = SparseFluidActivityGpu.StrideBytes,
                    },
                });

                var rbRes = device.CreateCommittedResource(
                    HeapType.Readback,
                    ResourceDescription.Buffer(maxActBytes),
                    ResourceStates.CopyDest);
                rbRes.Name = $"Fensalir.FluidActivityReadback[{i}]";
                activityReadbackBuffers[i] = rbRes;
            }

            AllocateTierAtlases(tier);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public SparseFluidQualityTier CurrentTier => currentTier;
    public SparseFluidQualityBudget CurrentBudget => budget;
    public uint MaxVpls => maxVpls;
    public uint ActiveBrickCount => lastActiveBrickCount;

    public D3D12TrackedResource ScalarAtlas => scalarTex[scalarReadIdx]!;
    public D3D12TrackedResource VelocityAtlas => velTex[0]!;
    public D3D12TrackedResource PressureAtlas => pressureTex[pressureReadIdx]!;
    public D3D12TrackedResource DivSolidAtlas => divSolidTex!;
    public D3D12TrackedResource MacroMaskTex => macroMaskTex!;
    public D3D12TrackedResource FlowCacheTex => flowCacheTex!;
    public D3D12TrackedResource VplBuffer => vplBuffer!;
    public D3D12TrackedResource VplCountBuffer => vplCountBuffer!;

    public BindlessSrv ScalarAtlasSrv => scalarSrvs[scalarReadIdx];
    public BindlessSrv VelocityAtlasSrv => velSrvs[0];
    public BindlessSrv MacroMaskSrv => macroMaskSrv;
    public BindlessSrv FlowCacheSrv => flowCacheSrv;
    public BindlessSrv VplBufferSrv => vplSrv;
    public BindlessSrv VplCountSrv => vplCountSrv;
    public BindlessSrv GetIndirSrv(int lod) => indirSrvs[lod];
    public BindlessSrv GetBrickMetaSrv(int frameSlotIndex) => brickMetaSrvs[frameSlotIndex];
    public BindlessSrv GetParamsSrv(int frameSlotIndex) => paramsSrvs[frameSlotIndex];

    public D3D12TrackedResource GetActivityBuffer(int frameSlotIndex) => activityBuffers[frameSlotIndex]!;
    public ID3D12Resource GetActivityReadbackBuffer(int frameSlotIndex) => activityReadbackBuffers[frameSlotIndex]!;
    public ReadOnlySpan<uint> GetActivitySlotGenerations(int frameSlotIndex) => activitySlotGens[frameSlotIndex].AsSpan(0, activityCountInSlot[frameSlotIndex]);

    /// <summary>
    /// Reallocates tier-sized 3D simulation atlases and schedules a clean GPU grid reset.
    /// Caller must ensure no GPU work referencing the old atlases is still in flight.
    /// </summary>
    public void Reconfigure(SparseFluidQualityTier tier)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var sanitized = SparseFluidQualityBudgets.Sanitize(tier);
        RetireTierAtlases();
        AllocateTierAtlases(sanitized);
        Array.Clear(activityValidInSlot);
        Array.Clear(activityCountInSlot);
        lastActiveBrickCount = 0u;
        needsGpuReset = true;
        flowCacheHasFluid = true;
        flowCacheNeedsClear = true;
    }

    /// <summary>
    /// Copies the fence-completed GPU activity readback for <paramref name="frameSlotIndex"/> into
    /// <paramref name="destination"/> at most once per completed GPU submission.
    /// Must be called after <c>FrameRing.BeginFrame()</c> confirms <paramref name="frameSlotIndex"/> is idle.
    /// </summary>
    public bool TryConsumeActivity(int frameSlotIndex, Span<SparseFluidActivityGpu> destination, out int count) =>
        TryConsumeActivity(frameSlotIndex, destination, Span<uint>.Empty, out count);

    /// <summary>
    /// Copies the fence-completed GPU activity readback and snapshotted slot generations for
    /// <paramref name="frameSlotIndex"/> into <paramref name="destination"/> and <paramref name="slotGenerationsOut"/>
    /// at most once per completed GPU submission.
    /// Must be called after <c>FrameRing.BeginFrame()</c> confirms <paramref name="frameSlotIndex"/> is idle.
    /// </summary>
    public bool TryConsumeActivity(
        int frameSlotIndex,
        Span<SparseFluidActivityGpu> destination,
        Span<uint> slotGenerationsOut,
        out int count)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        if (!activityValidInSlot[frameSlotIndex] || activityCountInSlot[frameSlotIndex] <= 0 || destination.IsEmpty)
        {
            count = 0;
            return false;
        }

        var available = activityCountInSlot[frameSlotIndex];
        count = Math.Min(destination.Length, available);
        if (count > 0)
        {
            var rb = activityReadbackBuffers[frameSlotIndex]!;
            var mapped = rb.Map<SparseFluidActivityGpu>(0, available);
            try
            {
                mapped[..count].CopyTo(destination);
            }
            finally
            {
                rb.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
            }

            if (!slotGenerationsOut.IsEmpty)
            {
                var genCount = Math.Min(count, slotGenerationsOut.Length);
                activitySlotGens[frameSlotIndex].AsSpan(0, genCount).CopyTo(slotGenerationsOut);
            }
        }

        activityValidInSlot[frameSlotIndex] = false;
        return count > 0;
    }

    /// <summary>
    /// Transitions fluid scalar atlas, indirection grids, and macro mask to <see cref="ResourceStates.NonPixelShaderResource"/>
    /// for volumetric raymarching.
    /// </summary>
    public void TransitionForVolumeRead(ID3D12GraphicsCommandList commandList)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        scalarTex[scalarReadIdx]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        for (var lod = 0; lod < SparseFluidConstants.LodCount; lod++)
        {
            indirTex[lod]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
        macroMaskTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
    }

    /// <summary>
    /// Restores fluid scalar atlas, indirection grids, and macro mask to <see cref="ResourceStates.Common"/>
    /// after volumetric raymarching.
    /// </summary>
    public void RestoreFromVolumeRead(ID3D12GraphicsCommandList commandList)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        scalarTex[scalarReadIdx]!.Transition(commandList, ResourceStates.Common);
        for (var lod = 0; lod < SparseFluidConstants.LodCount; lod++)
        {
            indirTex[lod]!.Transition(commandList, ResourceStates.Common);
        }
        macroMaskTex!.Transition(commandList, ResourceStates.Common);
    }

    /// <summary>
    /// Transitions Fire VPL buffer and count buffer to <see cref="ResourceStates.NonPixelShaderResource"/>
    /// before <see cref="RestirDiPass"/> reads them.
    /// </summary>
    public void TransitionVplsForRead(ID3D12GraphicsCommandList commandList)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        vplBuffer!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        vplCountBuffer!.Transition(commandList, ResourceStates.NonPixelShaderResource);
    }

    /// <summary>
    /// Restores Fire VPL buffer and count buffer to <see cref="ResourceStates.Common"/> after <see cref="RestirDiPass"/>.
    /// </summary>
    public void RestoreVplsToCommon(ID3D12GraphicsCommandList commandList)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        vplBuffer!.Transition(commandList, ResourceStates.Common);
        vplCountBuffer!.Transition(commandList, ResourceStates.Common);
    }

    /// <summary>
    /// Uploads per-frame fluid tables into <paramref name="frameSlotIndex"/> and records the 10-pass sparse Eulerian
    /// simulation + Fire VPL extraction into <paramref name="commandList"/>.
    /// Every cross-queue resource enters and exits in <see cref="ResourceStates.Common"/>.
    /// </summary>
    public void RecordStep(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        SparseFluidBrickManager manager,
        in SparseFluidParamsGpu fluidParams,
        ReadOnlySpan<SparseFluidInjectorGpu> injectors,
        ReadOnlySpan<RigidDebrisObbColliderGpu> solidObbs = default,
        BindlessSrv? baseDemSrv = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        if (manager.Budget.Tier != currentTier)
        {
            throw new InvalidOperationException(
                $"SparseFluidBrickManager tier ({manager.Budget.Tier}) does not match SparseFluidPass tier ({currentTier}). Call Reconfigure first.");
        }

        if (!hasObservedResetEpoch)
        {
            lastResetEpoch = manager.ResetEpoch;
            hasObservedResetEpoch = true;
            needsGpuReset = true;
            flowCacheNeedsClear = true;
        }
        else if (manager.ResetEpoch != lastResetEpoch)
        {
            lastResetEpoch = manager.ResetEpoch;
            Array.Clear(activityValidInSlot);
            Array.Clear(activityCountInSlot);
            needsGpuReset = true;
            flowCacheHasFluid = true;
            flowCacheNeedsClear = true;
        }

        var indirPatches = manager.IndirectionPatches;
        var macroPatches = manager.MacroPatches;
        var indirUploadCount = Math.Min(indirPatches.Length, MaxIndirPatchUpload);
        var macroUploadCount = Math.Min(macroPatches.Length, MaxMacroPatchUpload);
        var injCount = (uint)Math.Min(injectors.Length, SparseFluidConstants.MaxInjectors);
        var obbCount = (uint)Math.Min(solidObbs.Length, SparseFluidConstants.MaxSolidObbs);

        var localParams = fluidParams;
        manager.PopulateParamsGridState(ref localParams);
        localParams.InjectorCount = injCount;
        localParams.SolidObbCount = obbCount;
        localParams.IndirPatchCount = (uint)indirUploadCount;
        localParams.MacroPatchCount = (uint)macroUploadCount;
        localParams.LinearClampSampler = linearClampSampler.Index;
        if (baseDemSrv is not { IsValid: true })
        {
            localParams.DemGridRes = 0f;
        }
        if (localParams.MaxVpls == 0u || localParams.MaxVpls > maxVpls)
        {
            localParams.MaxVpls = maxVpls;
        }

        // Upload frame-slot buffers
        WriteUploadStruct(paramsBuffers[frameSlotIndex]!, in localParams);
        WriteUploadSpan(brickMetaBuffers[frameSlotIndex]!, manager.BrickMetas);
        WriteUploadSpan(activeBrickBuffers[frameSlotIndex]!, manager.ActiveBrickIds);
        WriteUploadSpan(dirtySolidBuffers[frameSlotIndex]!, manager.DirtySolidBrickIds);
        WriteUploadSpan(newClearBuffers[frameSlotIndex]!, manager.NewClearBrickIds);
        if (injCount > 0u)
        {
            WriteUploadSpan(injectorBuffers[frameSlotIndex]!, injectors[..(int)injCount]);
        }
        if (obbCount > 0u)
        {
            WriteUploadSpan(solidObbBuffers[frameSlotIndex]!, solidObbs[..(int)obbCount]);
        }
        if (indirUploadCount > 0)
        {
            WriteUploadSpan(indirPatchBuffers[frameSlotIndex]!, indirPatches[..indirUploadCount]);
        }
        if (macroUploadCount > 0)
        {
            WriteUploadSpan(macroPatchBuffers[frameSlotIndex]!, macroPatches[..macroUploadCount]);
        }

        var activeBricks = manager.ActiveBrickCount;
        lastActiveBrickCount = (uint)activeBricks;
        var simDt = localParams.SimDt;
        var willSolve = activeBricks > 0 && float.IsFinite(simDt) && simDt > 1e-5f;

        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);

        // Pre-pass: zero VPL count on active solves, empty drains, or resets; preserve on simDt==0 pause
        if (willSolve || activeBricks <= 0 || needsGpuReset)
        {
            vplCountBuffer!.Transition(commandList, ResourceStates.CopyDest);
            commandList.CopyBufferRegion(vplCountBuffer.Resource, 0, zeroCountUpload!, 0, 4);
        }

        if (willSolve)
        {
            activityBuffers[frameSlotIndex]!.Transition(commandList, ResourceStates.CopyDest);
            commandList.CopyBufferRegion(
                activityBuffers[frameSlotIndex]!.Resource,
                0,
                zeroActivityUpload!,
                0,
                (ulong)budget.BrickCap * SparseFluidActivityGpu.StrideBytes);
        }

        // Optional GPU grid clear on initial frame, Reset(), or Reconfigure()
        if (needsGpuReset)
        {
            for (var lod = 0; lod < SparseFluidConstants.LodCount; lod++)
            {
                indirTex[lod]!.Transition(commandList, ResourceStates.UnorderedAccess);
                var dim = SparseFluidConstants.IndirDims[lod];
                DispatchClearGridUint(commandList, indirUavs[lod].Index, (uint)dim.X, (uint)dim.Y, (uint)dim.Z, SparseFluidConstants.EmptyBrickSlot);
                commandList.ResourceBarrierUnorderedAccessView(indirTex[lod]!.Resource);
            }

            macroMaskTex!.Transition(commandList, ResourceStates.UnorderedAccess);
            DispatchClearGridUint(
                commandList,
                macroMaskUav.Index,
                (uint)SparseFluidConstants.MacroDim.X,
                (uint)SparseFluidConstants.MacroDim.Y,
                (uint)SparseFluidConstants.MacroDim.Z,
                0u);
            commandList.ResourceBarrierUnorderedAccessView(macroMaskTex.Resource);

            needsGpuReset = false;
        }

        // Pass 1: FluidPatchIndirection
        var maxPatches = Math.Max(indirUploadCount, macroUploadCount);
        if (maxPatches > 0)
        {
            for (var lod = 0; lod < SparseFluidConstants.LodCount; lod++)
            {
                indirTex[lod]!.Transition(commandList, ResourceStates.UnorderedAccess);
            }
            macroMaskTex!.Transition(commandList, ResourceStates.UnorderedAccess);

            var rc1 = new PatchIndirRootConstants
            {
                Dword0 = paramsSrvs[frameSlotIndex].Index,
                Dword1 = indirPatchSrvs[frameSlotIndex].Index,
                Dword2 = macroPatchSrvs[frameSlotIndex].Index,
                Dword3 = indirUavs[0].Index,
                Dword4 = indirUavs[1].Index,
                IndirUav2 = indirUavs[2].Index,
                IndirUav3 = indirUavs[3].Index,
                MacroMaskUav = macroMaskUav.Index,
            };
            commandList.SetPipelineState(patchIndirPso!);
            commandList.SetComputeRoot32BitConstants(0, 8, &rc1, 0);
            commandList.Dispatch((uint)((maxPatches + 63) / 64), 1, 1);
        }

        for (var lod = 0; lod < SparseFluidConstants.LodCount; lod++)
        {
            indirTex[lod]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
        macroMaskTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);

        // Pass 2: FluidClearBrick
        var clearCount = manager.NewClearBrickIds.Length;
        if (clearCount > 0)
        {
            scalarTex[scalarReadIdx]!.Transition(commandList, ResourceStates.UnorderedAccess);
            velTex[0]!.Transition(commandList, ResourceStates.UnorderedAccess);
            pressureTex[pressureReadIdx]!.Transition(commandList, ResourceStates.UnorderedAccess);
            divSolidTex!.Transition(commandList, ResourceStates.UnorderedAccess);

            var rc2 = new ClearBrickRootConstants
            {
                ParamsSrv = paramsSrvs[frameSlotIndex].Index,
                BrickMetaSrv = brickMetaSrvs[frameSlotIndex].Index,
                ClearListSrv = newClearSrvs[frameSlotIndex].Index,
                ScalarUav = scalarUavs[scalarReadIdx].Index,
                VelUav = velUavs[0].Index,
                PressureUav = pressureUavs[pressureReadIdx].Index,
                DivSolidUav = divSolidUav.Index,
            };
            commandList.SetPipelineState(clearBrickPso!);
            commandList.SetComputeRoot32BitConstants(0, 7, &rc2, 0);
            commandList.Dispatch(3u, 3u, (uint)(clearCount * 3));
        }

        // Early out when empty or paused (simDt <= 1e-5)
        if (!willSolve)
        {
            var shouldFlushFlow = flowCacheNeedsClear
                || (activeBricks <= 0 && flowCacheHasFluid && float.IsFinite(simDt) && simDt > 1e-5f);
            if (shouldFlushFlow)
            {
                RecordExportFlowCache(commandList, frameSlotIndex);
                flowCacheHasFluid = false;
                flowCacheNeedsClear = false;
            }

            RestoreAllToCommon(commandList, frameSlotIndex);
            return;
        }

        // Pass 3: FluidSolidVoxelize
        var dirtySolidCount = manager.DirtySolidBrickIds.Length;
        if (dirtySolidCount > 0)
        {
            if (clearCount > 0)
            {
                commandList.ResourceBarrierUnorderedAccessView(scalarTex[scalarReadIdx]!.Resource);
                commandList.ResourceBarrierUnorderedAccessView(velTex[0]!.Resource);
                commandList.ResourceBarrierUnorderedAccessView(divSolidTex!.Resource);
            }
            else
            {
                divSolidTex!.Transition(commandList, ResourceStates.UnorderedAccess);
                velTex[0]!.Transition(commandList, ResourceStates.UnorderedAccess);
                scalarTex[scalarReadIdx]!.Transition(commandList, ResourceStates.UnorderedAccess);
            }

            var rc3 = new SolidVoxelizeRootConstants
            {
                ParamsSrv = paramsSrvs[frameSlotIndex].Index,
                BrickMetaSrv = brickMetaSrvs[frameSlotIndex].Index,
                DirtyListSrv = dirtySolidSrvs[frameSlotIndex].Index,
                SolidObbSrv = solidObbSrvs[frameSlotIndex].Index,
                BaseDemSrv = baseDemSrv is { IsValid: true } demSrv ? demSrv.Index : BindlessSrv.InvalidIndex,
                DivSolidUav = divSolidUav.Index,
                VelUav = velUavs[0].Index,
                ScalarUav = scalarUavs[scalarReadIdx].Index,
            };
            commandList.SetPipelineState(solidVoxelizePso!);
            commandList.SetComputeRoot32BitConstants(0, 8, &rc3, 0);
            commandList.Dispatch(3u, 3u, (uint)(dirtySolidCount * 3));
        }

        // Pass 4: FluidInject
        if (injCount > 0u)
        {
            if (clearCount > 0 || dirtySolidCount > 0)
            {
                commandList.ResourceBarrierUnorderedAccessView(scalarTex[scalarReadIdx]!.Resource);
                commandList.ResourceBarrierUnorderedAccessView(velTex[0]!.Resource);
            }
            else
            {
                scalarTex[scalarReadIdx]!.Transition(commandList, ResourceStates.UnorderedAccess);
                velTex[0]!.Transition(commandList, ResourceStates.UnorderedAccess);
            }
            divSolidTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);

            var rc4 = new InjectRootConstants
            {
                ParamsSrv = paramsSrvs[frameSlotIndex].Index,
                BrickMetaSrv = brickMetaSrvs[frameSlotIndex].Index,
                ActiveListSrv = activeBrickSrvs[frameSlotIndex].Index,
                InjectorSrv = injectorSrvs[frameSlotIndex].Index,
                DivSolidSrv = divSolidSrv.Index,
                ScalarUav = scalarUavs[scalarReadIdx].Index,
                VelUav = velUavs[0].Index,
            };
            commandList.SetPipelineState(injectPso!);
            commandList.SetComputeRoot32BitConstants(0, 7, &rc4, 0);
            commandList.Dispatch(2u, 2u, (uint)(activeBricks * 2));
        }

        // Pass 5: FluidAdvectForces (reads scalar[read], vel[0] -> writes scalar[1-read], vel[1])
        var nextScalarIdx = 1 - scalarReadIdx;
        scalarTex[scalarReadIdx]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        velTex[0]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        divSolidTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        scalarTex[nextScalarIdx]!.Transition(commandList, ResourceStates.UnorderedAccess);
        velTex[1]!.Transition(commandList, ResourceStates.UnorderedAccess);

        {
            var rc5 = new AdvectForcesRootConstants
            {
                ParamsSrv = paramsSrvs[frameSlotIndex].Index,
                BrickMetaSrv = brickMetaSrvs[frameSlotIndex].Index,
                ActiveListSrv = activeBrickSrvs[frameSlotIndex].Index,
                ScalarInSrv = scalarSrvs[scalarReadIdx].Index,
                VelInSrv = velSrvs[0].Index,
                IndirSrv0 = indirSrvs[0].Index,
                IndirSrv1 = indirSrvs[1].Index,
                IndirSrv2 = indirSrvs[2].Index,
                IndirSrv3 = indirSrvs[3].Index,
                DivSolidSrv = divSolidSrv.Index,
                ScalarOutUav = scalarUavs[nextScalarIdx].Index,
                VelOutUav = velUavs[1].Index,
            };
            commandList.SetPipelineState(advectForcesPso!);
            commandList.SetComputeRoot32BitConstants(0, 12, &rc5, 0);
            commandList.Dispatch(2u, 2u, (uint)(activeBricks * 2));
        }
        scalarReadIdx = nextScalarIdx;

        // Pass 6: FluidDivergence (reads vel[1] -> writes divSolid interior)
        velTex[1]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        divSolidTex.Transition(commandList, ResourceStates.UnorderedAccess);
        {
            var rc6 = new DivergenceRootConstants
            {
                ParamsSrv = paramsSrvs[frameSlotIndex].Index,
                BrickMetaSrv = brickMetaSrvs[frameSlotIndex].Index,
                ActiveListSrv = activeBrickSrvs[frameSlotIndex].Index,
                VelInSrv = velSrvs[1].Index,
                DivSolidUav = divSolidUav.Index,
            };
            commandList.SetPipelineState(divergencePso!);
            commandList.SetComputeRoot32BitConstants(0, 5, &rc6, 0);
            commandList.Dispatch(2u, 2u, (uint)(activeBricks * 2));
        }

        // Pass 7: FluidJacobi (N ping-pong iterations; warm-start 0.85 on iter 0)
        divSolidTex.Transition(commandList, ResourceStates.NonPixelShaderResource);
        var jacobiIters = Math.Max(1, budget.JacobiIterations);
        commandList.SetPipelineState(jacobiPso!);
        for (var iter = 0; iter < jacobiIters; iter++)
        {
            var nextP = 1 - pressureReadIdx;
            pressureTex[pressureReadIdx]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
            pressureTex[nextP]!.Transition(commandList, ResourceStates.UnorderedAccess);

            var rc7 = new JacobiRootConstants
            {
                ParamsSrv = paramsSrvs[frameSlotIndex].Index,
                BrickMetaSrv = brickMetaSrvs[frameSlotIndex].Index,
                ActiveListSrv = activeBrickSrvs[frameSlotIndex].Index,
                PressureInSrv = pressureSrvs[pressureReadIdx].Index,
                DivSolidSrv = divSolidSrv.Index,
                PressureOutUav = pressureUavs[nextP].Index,
                IterIndex = (uint)iter,
                WarmStartFlag = iter == 0 ? 1u : 0u,
            };
            commandList.SetComputeRoot32BitConstants(0, 8, &rc7, 0);
            commandList.Dispatch(2u, 2u, (uint)(activeBricks * 2));
            pressureReadIdx = nextP;
        }

        // Pass 8: FluidProject (gradP projection + activity reduction + fused Fire VPL extraction)
        pressureTex[pressureReadIdx]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        scalarTex[scalarReadIdx]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        velTex[0]!.Transition(commandList, ResourceStates.UnorderedAccess);
        activityBuffers[frameSlotIndex]!.Transition(commandList, ResourceStates.UnorderedAccess);
        vplBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);
        vplCountBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);
        {
            var rc8 = new ProjectRootConstants
            {
                ParamsSrv = paramsSrvs[frameSlotIndex].Index,
                BrickMetaSrv = brickMetaSrvs[frameSlotIndex].Index,
                ActiveListSrv = activeBrickSrvs[frameSlotIndex].Index,
                PressureSrv = pressureSrvs[pressureReadIdx].Index,
                VelInSrv = velSrvs[1].Index,
                ScalarSrv = scalarSrvs[scalarReadIdx].Index,
                DivSolidSrv = divSolidSrv.Index,
                VelOutUav = velUavs[0].Index,
                ActivityUav = activityUavs[frameSlotIndex].Index,
                VplUav = vplUav.Index,
                VplCountUav = vplCountUav.Index,
                MaxVpls = localParams.MaxVpls,
            };
            commandList.SetPipelineState(projectPso!);
            commandList.SetComputeRoot32BitConstants(0, 12, &rc8, 0);
            commandList.Dispatch(2u, 2u, (uint)(activeBricks * 2));
        }

        // Pass 9: FluidApronSync (copies 1-voxel apron for scalar[read] & vel[0])
        commandList.ResourceBarrierUnorderedAccessView(velTex[0]!.Resource);
        scalarTex[scalarReadIdx]!.Transition(commandList, ResourceStates.UnorderedAccess);
        {
            var rc9 = new ApronSyncRootConstants
            {
                ParamsSrv = paramsSrvs[frameSlotIndex].Index,
                BrickMetaSrv = brickMetaSrvs[frameSlotIndex].Index,
                ActiveListSrv = activeBrickSrvs[frameSlotIndex].Index,
                IndirSrv0 = indirSrvs[0].Index,
                IndirSrv1 = indirSrvs[1].Index,
                IndirSrv2 = indirSrvs[2].Index,
                IndirSrv3 = indirSrvs[3].Index,
                ScalarUav = scalarUavs[scalarReadIdx].Index,
                VelUav = velUavs[0].Index,
            };
            commandList.SetPipelineState(apronSyncPso!);
            commandList.SetComputeRoot32BitConstants(0, 9, &rc9, 0);
            commandList.Dispatch(3u, 3u, (uint)(activeBricks * 3));
        }

        // Pass 10: FluidExportFlowCache (projects vel[0] -> 64x24x64 flow cache)
        RecordExportFlowCache(commandList, frameSlotIndex);
        flowCacheHasFluid = true;
        flowCacheNeedsClear = false;

        // Copy activity buffer into this FrameRing slot's readback buffer (non-stalling; consumed on next wrap)
        activityBuffers[frameSlotIndex]!.Transition(commandList, ResourceStates.CopySource);
        commandList.CopyBufferRegion(
            activityReadbackBuffers[frameSlotIndex]!,
            0,
            activityBuffers[frameSlotIndex]!.Resource,
            0,
            (ulong)budget.BrickCap * SparseFluidActivityGpu.StrideBytes);
        activityValidInSlot[frameSlotIndex] = true;
        activityCountInSlot[frameSlotIndex] = budget.BrickCap;
        manager.SnapshotSlotGenerations(activitySlotGens[frameSlotIndex]);

        RestoreAllToCommon(commandList, frameSlotIndex);
    }

    private void DispatchClearGridUint(
        ID3D12GraphicsCommandList commandList,
        uint targetUav,
        uint dimX,
        uint dimY,
        uint dimZ,
        uint fillValue)
    {
        var rc = new PatchIndirRootConstants
        {
            Dword0 = targetUav,
            Dword1 = dimX,
            Dword2 = dimY,
            Dword3 = dimZ,
            Dword4 = fillValue,
        };
        commandList.SetPipelineState(clearGridUintPso!);
        commandList.SetComputeRoot32BitConstants(0, 8, &rc, 0);
        commandList.Dispatch((dimX + 3u) / 4u, (dimY + 3u) / 4u, (dimZ + 3u) / 4u);
    }

    private void RecordExportFlowCache(ID3D12GraphicsCommandList commandList, int frameSlotIndex)
    {
        velTex[0]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        flowCacheTex!.Transition(commandList, ResourceStates.UnorderedAccess);

        var rc10 = new ExportFlowCacheRootConstants
        {
            ParamsSrv = paramsSrvs[frameSlotIndex].Index,
            BrickMetaSrv = brickMetaSrvs[frameSlotIndex].Index,
            VelAtlasSrv = velSrvs[0].Index,
            IndirSrv0 = indirSrvs[0].Index,
            IndirSrv1 = indirSrvs[1].Index,
            IndirSrv2 = indirSrvs[2].Index,
            IndirSrv3 = indirSrvs[3].Index,
            MacroMaskSrv = macroMaskSrv.Index,
            FlowCacheUav = flowCacheUav.Index,
        };
        commandList.SetPipelineState(exportFlowCachePso!);
        commandList.SetComputeRoot32BitConstants(0, 9, &rc10, 0);
        commandList.Dispatch(
            SparseFluidConstants.FlowCacheDimX / 8u,
            SparseFluidConstants.FlowCacheDimY / 4u,
            SparseFluidConstants.FlowCacheDimZ / 8u);
    }

    private void RestoreAllToCommon(ID3D12GraphicsCommandList commandList, int frameSlotIndex)
    {
        scalarTex[0]!.Transition(commandList, ResourceStates.Common);
        scalarTex[1]!.Transition(commandList, ResourceStates.Common);
        velTex[0]!.Transition(commandList, ResourceStates.Common);
        velTex[1]!.Transition(commandList, ResourceStates.Common);
        pressureTex[0]!.Transition(commandList, ResourceStates.Common);
        pressureTex[1]!.Transition(commandList, ResourceStates.Common);
        divSolidTex!.Transition(commandList, ResourceStates.Common);

        for (var lod = 0; lod < SparseFluidConstants.LodCount; lod++)
        {
            indirTex[lod]!.Transition(commandList, ResourceStates.Common);
        }
        macroMaskTex!.Transition(commandList, ResourceStates.Common);
        flowCacheTex!.Transition(commandList, ResourceStates.Common);
        activityBuffers[frameSlotIndex]!.Transition(commandList, ResourceStates.Common);
        vplBuffer!.Transition(commandList, ResourceStates.Common);
        vplCountBuffer!.Transition(commandList, ResourceStates.Common);
    }

    private void AllocateTierAtlases(SparseFluidQualityTier tier)
    {
        currentTier = SparseFluidQualityBudgets.Sanitize(tier);
        budget = SparseFluidQualityBudgets.Get(currentTier);
        var w = (uint)budget.AtlasTexelX;
        var h = (uint)budget.AtlasTexelY;
        var d = (uint)budget.AtlasTexelZ;

        for (var i = 0; i < 2; i++)
        {
            (scalarTex[i], scalarSrvs[i], scalarUavs[i]) = CreateTex3D(
                Format.R16G16B16A16_Float, w, h, d, $"Fensalir.FluidScalar[{i}]");
            (velTex[i], velSrvs[i], velUavs[i]) = CreateTex3D(
                Format.R16G16B16A16_Float, w, h, d, $"Fensalir.FluidVel[{i}]");
            (pressureTex[i], pressureSrvs[i], pressureUavs[i]) = CreateTex3D(
                Format.R16_Float, w, h, d, $"Fensalir.FluidPressure[{i}]");
        }
        (divSolidTex, divSolidSrv, divSolidUav) = CreateTex3D(
            Format.R16G16_Float, w, h, d, "Fensalir.FluidDivSolid");

        scalarReadIdx = 0;
        pressureReadIdx = 0;
    }

    private void RetireTierAtlases()
    {
        for (var i = 0; i < 2; i++)
        {
            RetireTex3D(ref scalarTex[i], ref scalarSrvs[i], ref scalarUavs[i]);
            RetireTex3D(ref velTex[i], ref velSrvs[i], ref velUavs[i]);
            RetireTex3D(ref pressureTex[i], ref pressureSrvs[i], ref pressureUavs[i]);
        }
        RetireTex3D(ref divSolidTex, ref divSolidSrv, ref divSolidUav);
    }

    private ID3D12PipelineState CreateComputePso(
        DxcShaderCompiler compiler,
        string path,
        string entryPoint,
        string name)
    {
        var cs = compiler.LoadOrCompile(path, entryPoint, DxcShaderCompiler.DefaultComputeProfile);
        var pso = device.CreateComputePipelineState(new ComputePipelineStateDescription
        {
            RootSignature = bindless.RootSignature,
            ComputeShader = cs.ToArray(),
        });
        pso.Name = name;
        return pso;
    }

    private (D3D12TrackedResource Tex, BindlessSrv Srv, BindlessUav Uav) CreateTex3D(
        Format format,
        uint width,
        uint height,
        uint depth,
        string name)
    {
        var desc = ResourceDescription.Texture3D(
            format, width, height, (ushort)depth, 1, ResourceFlags.AllowUnorderedAccess);
        var res = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.Common);
        var tracked = new D3D12TrackedResource(res, ResourceStates.Common, name);
        var srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture3D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture3D = new Texture3DShaderResourceView { MipLevels = 1 },
        });
        var uav = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
        {
            Format = format,
            ViewDimension = UnorderedAccessViewDimension.Texture3D,
            Texture3D = new Texture3DUnorderedAccessView { MipSlice = 0, FirstWSlice = 0, WSize = depth },
        });
        return (tracked, srv, uav);
    }

    private (ID3D12Resource Buf, BindlessSrv Srv) CreateUploadStructured(uint numElements, int strideBytes, string name)
    {
        var buf = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer((ulong)strideBytes * numElements),
            ResourceStates.GenericRead);
        buf.Name = name;
        var srv = bindless.AllocateSrv(buf, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView
            {
                FirstElement = 0,
                NumElements = numElements,
                StructureByteStride = (uint)strideBytes,
            },
        });
        return (buf, srv);
    }

    private static void WriteUploadStruct<T>(ID3D12Resource buffer, in T value) where T : unmanaged
    {
        var mapped = buffer.Map<T>(0, 1);
        try
        {
            mapped[0] = value;
        }
        finally
        {
            buffer.Unmap(0, null);
        }
    }

    private static void WriteUploadSpan<T>(ID3D12Resource buffer, ReadOnlySpan<T> data) where T : unmanaged
    {
        if (data.IsEmpty)
        {
            return;
        }
        var mapped = buffer.Map<T>(0, data.Length);
        try
        {
            data.CopyTo(mapped);
        }
        finally
        {
            buffer.Unmap(0, null);
        }
    }

    private void RetireTex3D(ref D3D12TrackedResource? tex, ref BindlessSrv srv, ref BindlessUav uav)
    {
        if (uav.IsValid) { bindless.Retire(uav); uav = BindlessUav.Invalid; }
        if (srv.IsValid) { bindless.Retire(srv); srv = BindlessSrv.Invalid; }
        if (tex is not null) { bindless.RetireResource(tex); tex = null; }
    }

    private void RetireUploadArray(ID3D12Resource?[] bufs, BindlessSrv[] srvs)
    {
        for (var i = 0; i < frameCount; i++)
        {
            if (srvs[i].IsValid) { bindless.Retire(srvs[i]); srvs[i] = BindlessSrv.Invalid; }
            if (bufs[i] is not null) { bindless.RetireResource(bufs[i]); bufs[i] = null; }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        RetireTierAtlases();

        for (var lod = 0; lod < SparseFluidConstants.LodCount; lod++)
        {
            RetireTex3D(ref indirTex[lod], ref indirSrvs[lod], ref indirUavs[lod]);
        }
        RetireTex3D(ref macroMaskTex, ref macroMaskSrv, ref macroMaskUav);
        RetireTex3D(ref flowCacheTex, ref flowCacheSrv, ref flowCacheUav);

        if (vplUav.IsValid) { bindless.Retire(vplUav); vplUav = BindlessUav.Invalid; }
        if (vplSrv.IsValid) { bindless.Retire(vplSrv); vplSrv = BindlessSrv.Invalid; }
        if (vplBuffer is not null) { bindless.RetireResource(vplBuffer); vplBuffer = null; }

        if (vplCountUav.IsValid) { bindless.Retire(vplCountUav); vplCountUav = BindlessUav.Invalid; }
        if (vplCountSrv.IsValid) { bindless.Retire(vplCountSrv); vplCountSrv = BindlessSrv.Invalid; }
        if (vplCountBuffer is not null) { bindless.RetireResource(vplCountBuffer); vplCountBuffer = null; }

        if (zeroCountUpload is not null) { bindless.RetireResource(zeroCountUpload); zeroCountUpload = null; }
        if (zeroActivityUpload is not null) { bindless.RetireResource(zeroActivityUpload); zeroActivityUpload = null; }

        RetireUploadArray(paramsBuffers, paramsSrvs);
        RetireUploadArray(brickMetaBuffers, brickMetaSrvs);
        RetireUploadArray(activeBrickBuffers, activeBrickSrvs);
        RetireUploadArray(dirtySolidBuffers, dirtySolidSrvs);
        RetireUploadArray(newClearBuffers, newClearSrvs);
        RetireUploadArray(injectorBuffers, injectorSrvs);
        RetireUploadArray(solidObbBuffers, solidObbSrvs);
        RetireUploadArray(indirPatchBuffers, indirPatchSrvs);
        RetireUploadArray(macroPatchBuffers, macroPatchSrvs);

        for (var i = 0; i < frameCount; i++)
        {
            if (activityUavs[i].IsValid) { bindless.Retire(activityUavs[i]); activityUavs[i] = BindlessUav.Invalid; }
            if (activityBuffers[i] is not null) { bindless.RetireResource(activityBuffers[i]); activityBuffers[i] = null; }
            if (activityReadbackBuffers[i] is not null) { bindless.RetireResource(activityReadbackBuffers[i]); activityReadbackBuffers[i] = null; }
        }

        if (linearClampSampler.IsValid) { bindless.Retire(linearClampSampler); linearClampSampler = BindlessSampler.Invalid; }

        if (exportFlowCachePso is not null) { bindless.RetireResource(exportFlowCachePso); exportFlowCachePso = null; }
        if (apronSyncPso is not null) { bindless.RetireResource(apronSyncPso); apronSyncPso = null; }
        if (projectPso is not null) { bindless.RetireResource(projectPso); projectPso = null; }
        if (jacobiPso is not null) { bindless.RetireResource(jacobiPso); jacobiPso = null; }
        if (divergencePso is not null) { bindless.RetireResource(divergencePso); divergencePso = null; }
        if (advectForcesPso is not null) { bindless.RetireResource(advectForcesPso); advectForcesPso = null; }
        if (injectPso is not null) { bindless.RetireResource(injectPso); injectPso = null; }
        if (solidVoxelizePso is not null) { bindless.RetireResource(solidVoxelizePso); solidVoxelizePso = null; }
        if (clearBrickPso is not null) { bindless.RetireResource(clearBrickPso); clearBrickPso = null; }
        if (clearGridUintPso is not null) { bindless.RetireResource(clearGridUintPso); clearGridUintPso = null; }
        if (patchIndirPso is not null) { bindless.RetireResource(patchIndirPso); patchIndirPso = null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatchIndirRootConstants
    {
        public uint Dword0;
        public uint Dword1;
        public uint Dword2;
        public uint Dword3;
        public uint Dword4;
        public uint IndirUav2;
        public uint IndirUav3;
        public uint MacroMaskUav;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClearBrickRootConstants
    {
        public uint ParamsSrv;
        public uint BrickMetaSrv;
        public uint ClearListSrv;
        public uint ScalarUav;
        public uint VelUav;
        public uint PressureUav;
        public uint DivSolidUav;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SolidVoxelizeRootConstants
    {
        public uint ParamsSrv;
        public uint BrickMetaSrv;
        public uint DirtyListSrv;
        public uint SolidObbSrv;
        public uint BaseDemSrv;
        public uint DivSolidUav;
        public uint VelUav;
        public uint ScalarUav;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InjectRootConstants
    {
        public uint ParamsSrv;
        public uint BrickMetaSrv;
        public uint ActiveListSrv;
        public uint InjectorSrv;
        public uint DivSolidSrv;
        public uint ScalarUav;
        public uint VelUav;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdvectForcesRootConstants
    {
        public uint ParamsSrv;
        public uint BrickMetaSrv;
        public uint ActiveListSrv;
        public uint ScalarInSrv;
        public uint VelInSrv;
        public uint IndirSrv0;
        public uint IndirSrv1;
        public uint IndirSrv2;
        public uint IndirSrv3;
        public uint DivSolidSrv;
        public uint ScalarOutUav;
        public uint VelOutUav;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DivergenceRootConstants
    {
        public uint ParamsSrv;
        public uint BrickMetaSrv;
        public uint ActiveListSrv;
        public uint VelInSrv;
        public uint DivSolidUav;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JacobiRootConstants
    {
        public uint ParamsSrv;
        public uint BrickMetaSrv;
        public uint ActiveListSrv;
        public uint PressureInSrv;
        public uint DivSolidSrv;
        public uint PressureOutUav;
        public uint IterIndex;
        public uint WarmStartFlag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProjectRootConstants
    {
        public uint ParamsSrv;
        public uint BrickMetaSrv;
        public uint ActiveListSrv;
        public uint PressureSrv;
        public uint VelInSrv;
        public uint ScalarSrv;
        public uint DivSolidSrv;
        public uint VelOutUav;
        public uint ActivityUav;
        public uint VplUav;
        public uint VplCountUav;
        public uint MaxVpls;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ApronSyncRootConstants
    {
        public uint ParamsSrv;
        public uint BrickMetaSrv;
        public uint ActiveListSrv;
        public uint IndirSrv0;
        public uint IndirSrv1;
        public uint IndirSrv2;
        public uint IndirSrv3;
        public uint ScalarUav;
        public uint VelUav;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExportFlowCacheRootConstants
    {
        public uint ParamsSrv;
        public uint BrickMetaSrv;
        public uint VelAtlasSrv;
        public uint IndirSrv0;
        public uint IndirSrv1;
        public uint IndirSrv2;
        public uint IndirSrv3;
        public uint MacroMaskSrv;
        public uint FlowCacheUav;
    }
}
