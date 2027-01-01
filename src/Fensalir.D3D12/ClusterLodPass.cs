using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.D3D12;

/// <summary>
/// GPU-driven nanite-style cluster LOD &amp; 2-phase Reverse-Z Hi-Z occlusion culling pass.
/// Streams 64 KiB <c>.clod</c> pages into <see cref="ClusterPagePool"/>, evaluates prefix-resident
/// DAG cuts in compute, rasterizes visible clusters into <see cref="PbrMeshPass"/> 4-RT+Depth targets,
/// and eliminates 1-frame disocclusion pops via Phase 2 <c>ExecuteIndirect</c> against current-frame Hi-Z.
/// </summary>
public sealed unsafe class ClusterLodPass : IDisposable
{
    private sealed class RegisteredAsset
    {
        public int Index;
        public uint Generation;
        public ClodAsset Asset = null!;
        public uint MaterialSrv;
        public uint AssetFlags;
        public uint ClusterOffset;
        public uint ClusterCount;
        public uint PageOffset;
        public uint PageCount;
        public uint GroupWordOffset;
        public uint GroupWordCount;
        public uint GroupCount;
        public uint TileBoundsOffset;
        public uint TileBoundsCount;
        public bool GroupBitsetDirty;
    }

    private readonly record struct PendingPageRequest(ClusterAssetHandle Handle, ushort PageId, bool Pinned);

    private readonly ID3D12Device device;
    private readonly BindlessHeap bindless;
    private readonly ClusterLodPassOptions options;
    private readonly int frameCount;

    private readonly ClusterPagePool? pagePool;
    private readonly HiZPyramidPass? hiZ;
    private readonly IClusterRasterBackend? rasterBackend;
    private readonly bool ownsRasterBackend;

    private readonly ID3D12PipelineState? cullPso;
    private readonly ID3D12CommandSignature? dispatchCommandSignature;
    private BindlessSampler anisoWrapSampler = BindlessSampler.Invalid;
    private BindlessSampler linearClampSampler = BindlessSampler.Invalid;

    private readonly D3D12TrackedResource? clusterDescBuffer;
    private readonly BindlessSrv clusterDescSrv = BindlessSrv.Invalid;
    private readonly D3D12TrackedResource? tileBoundsBuffer;
    private readonly BindlessSrv tileBoundsSrv = BindlessSrv.Invalid;
    private readonly D3D12TrackedResource? pageResidentTable;
    private readonly BindlessSrv pageResidentSrv = BindlessSrv.Invalid;
    private readonly D3D12TrackedResource? groupResidentBitset;
    private readonly BindlessSrv groupResidentSrv = BindlessSrv.Invalid;

    private readonly ID3D12Resource?[] instanceBuffers;
    private readonly BindlessSrv[] instanceSrvs;
    private readonly ID3D12Resource?[] cullParamsBuffers;
    private readonly BindlessSrv[] cullParamsSrvs;
    private readonly D3D12UploadRing[] metadataUploadRings;
    private readonly List<ID3D12Resource>[] transientUploads;

    private readonly D3D12TrackedResource? phase1VisibleBuffer;
    private readonly BindlessSrv phase1VisibleSrv = BindlessSrv.Invalid;
    private readonly BindlessUav phase1VisibleUav = BindlessUav.Invalid;

    private readonly D3D12TrackedResource? phase1Counter;
    private readonly BindlessSrv phase1CounterSrv = BindlessSrv.Invalid;
    private readonly BindlessUav phase1CounterUav = BindlessUav.Invalid;

    private readonly D3D12TrackedResource? phase2VisibleBuffer;
    private readonly BindlessSrv phase2VisibleSrv = BindlessSrv.Invalid;
    private readonly BindlessUav phase2VisibleUav = BindlessUav.Invalid;

    private readonly D3D12TrackedResource? phase2Counter;
    private readonly BindlessSrv phase2CounterSrv = BindlessSrv.Invalid;
    private readonly BindlessUav phase2CounterUav = BindlessUav.Invalid;

    private readonly D3D12TrackedResource? candidateList;
    private readonly BindlessUav candidateListUav = BindlessUav.Invalid;

    private readonly D3D12TrackedResource? candidateCounter;
    private readonly BindlessUav candidateCounterUav = BindlessUav.Invalid;

    private readonly D3D12TrackedResource? phase2DispatchArgs;
    private readonly BindlessUav phase2DispatchArgsUav = BindlessUav.Invalid;

    private readonly GpuClodCluster[] clusterDescCpu;
    private readonly ClodTileBoundsGpu[] tileBoundsCpu;
    private readonly uint[] pageResidentCpu;
    private readonly uint[] groupBitsetCpu;

    private readonly List<RegisteredAsset> assets = [];
    private readonly List<PendingPageRequest> pendingPages = [];
    private readonly HashSet<(int AssetIdx, uint Generation, ushort PageId)> pendingPageSet = [];

    private uint allocatedClusters;
    private uint allocatedPages;
    private uint allocatedGroupWords;
    private uint allocatedTileBounds;

    private uint uploadedClusterCount;
    private uint uploadedTileBoundsCount;
    private bool pageTableDirty;
    private bool groupBitsetDirty;

    private Vector3 prevCameraPos;
    private bool hasPrevCameraPos;
    private ulong frameNumber;
    private bool disposed;

    public ClusterLodPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint width,
        uint height,
        ClusterLodPassOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        this.options = options ?? new ClusterLodPassOptions();

        if (this.options.FrameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "FrameCount must be >= 1.");
        }
        if (this.options.MaxClusters == 0 || this.options.MaxPages == 0 || this.options.MaxGroupWords == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxClusters, MaxPages, and MaxGroupWords must be >= 1.");
        }
        if (this.options.MaxInstances == 0 || this.options.MaxInstances > 65_535u)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxInstances must be in [1, 65535] (D3D12 Dispatch Y limit).");
        }
        if (this.options.MaxVisibleClusters == 0 || this.options.MaxCandidates == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxVisibleClusters and MaxCandidates must be >= 1.");
        }
        if (this.options.MaxClusterTris == 0 || this.options.MaxClusterTris > ClusterLodConstants.MaxClusterTris)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"MaxClusterTris must be in [1, {ClusterLodConstants.MaxClusterTris}].");
        }

        device = fensalirDevice.Device;
        frameCount = this.options.FrameCount;

        clusterDescCpu = new GpuClodCluster[this.options.MaxClusters];
        tileBoundsCpu = new ClodTileBoundsGpu[Math.Max(1u, this.options.MaxTileBounds)];
        pageResidentCpu = new uint[this.options.MaxPages];
        Array.Fill(pageResidentCpu, ClusterLodConstants.InvalidIndex);
        groupBitsetCpu = new uint[this.options.MaxGroupWords];

        instanceBuffers = new ID3D12Resource?[frameCount];
        instanceSrvs = new BindlessSrv[frameCount];
        cullParamsBuffers = new ID3D12Resource?[frameCount];
        cullParamsSrvs = new BindlessSrv[frameCount];
        metadataUploadRings = new D3D12UploadRing[frameCount];
        transientUploads = new List<ID3D12Resource>[frameCount];
        for (var i = 0; i < frameCount; i++)
        {
            transientUploads[i] = [];
        }
        Array.Fill(instanceSrvs, BindlessSrv.Invalid);
        Array.Fill(cullParamsSrvs, BindlessSrv.Invalid);

        try
        {
            pagePool = new ClusterPagePool(fensalirDevice, bindless, frameCount, this.options.PagePoolOptions);
            hiZ = new HiZPyramidPass(fensalirDevice, bindless, width, height);

            if (this.options.RasterBackend is not null)
            {
                rasterBackend = this.options.RasterBackend;
                ownsRasterBackend = false;
            }
            else
            {
                rasterBackend = new ExecuteIndirectClusterRasterBackend(fensalirDevice, bindless);
                ownsRasterBackend = true;
            }

            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var cullCs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "ClusterCull.cs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultComputeProfile);

            cullPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = cullCs.ToArray(),
            });
            cullPso.Name = "Fensalir.ClusterCullPso";

            var dispatchStride = Unsafe.SizeOf<ClusterDispatchArgsGpu>();
            dispatchCommandSignature = device.CreateCommandSignature<ID3D12CommandSignature>(
                new CommandSignatureDescription(
                    dispatchStride,
                    [new IndirectArgumentDescription { Type = IndirectArgumentType.Dispatch }]),
                null);
            dispatchCommandSignature.Name = "Fensalir.ClusterDispatchCommandSignature";

            anisoWrapSampler = bindless.AllocateSampler(new SamplerDescription
            {
                Filter = Filter.Anisotropic,
                AddressU = TextureAddressMode.Wrap,
                AddressV = TextureAddressMode.Wrap,
                AddressW = TextureAddressMode.Wrap,
                MaxAnisotropy = 8,
                MinLOD = 0f,
                MaxLOD = float.MaxValue,
            });
            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);

            // Default-heap metadata buffers
            (clusterDescBuffer, clusterDescSrv) = CreateDefaultStructuredSrv(
                this.options.MaxClusters,
                (uint)Unsafe.SizeOf<GpuClodCluster>(),
                "Fensalir.ClusterDescBuffer");

            var tileCapacity = Math.Max(1u, this.options.MaxTileBounds);
            (tileBoundsBuffer, tileBoundsSrv) = CreateDefaultStructuredSrv(
                tileCapacity,
                (uint)Unsafe.SizeOf<ClodTileBoundsGpu>(),
                "Fensalir.TileBoundsBuffer");

            (pageResidentTable, pageResidentSrv) = CreateDefaultStructuredSrv(
                this.options.MaxPages,
                sizeof(uint),
                "Fensalir.PageResidentTable");

            (groupResidentBitset, groupResidentSrv) = CreateDefaultStructuredSrv(
                this.options.MaxGroupWords,
                sizeof(uint),
                "Fensalir.GroupResidentBitset");

            // Per-frame upload buffers
            var instStride = (uint)Unsafe.SizeOf<ClusterInstanceGpu>();
            var paramsStride = (uint)Unsafe.SizeOf<ClusterCullFrameParamsGpu>();
            var metaRingBytes = (int)Math.Clamp(
                (long)this.options.MaxClusters * Unsafe.SizeOf<GpuClodCluster>() + 1024L * 1024L,
                1024L * 1024L,
                8L * 1024L * 1024L);

            for (var i = 0; i < frameCount; i++)
            {
                var instBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer((ulong)instStride * this.options.MaxInstances),
                    ResourceStates.GenericRead);
                instBuf.Name = $"Fensalir.ClusterInstances[{i}]";
                instanceBuffers[i] = instBuf;
                instanceSrvs[i] = bindless.AllocateSrv(instBuf, StructuredSrvDesc(this.options.MaxInstances, instStride));

                var pBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(paramsStride),
                    ResourceStates.GenericRead);
                pBuf.Name = $"Fensalir.ClusterCullParams[{i}]";
                cullParamsBuffers[i] = pBuf;
                cullParamsSrvs[i] = bindless.AllocateSrv(pBuf, StructuredSrvDesc(1u, paramsStride));

                metadataUploadRings[i] = new D3D12UploadRing(device, metaRingBytes, $"Fensalir.ClusterMetaUpload[{i}]");
            }

            // Visible & Candidate UAV/SRV buffers
            var visStride = (uint)Unsafe.SizeOf<VisibleClusterRecordGpu>();
            (phase1VisibleBuffer, phase1VisibleSrv, phase1VisibleUav) = CreateUavSrvBuffer(
                this.options.MaxVisibleClusters, visStride, "Fensalir.Phase1VisibleList");
            (phase1Counter, phase1CounterSrv, phase1CounterUav) = CreateUavSrvBuffer(
                1u, sizeof(uint), "Fensalir.Phase1Counter");

            (phase2VisibleBuffer, phase2VisibleSrv, phase2VisibleUav) = CreateUavSrvBuffer(
                this.options.MaxVisibleClusters, visStride, "Fensalir.Phase2VisibleList");
            (phase2Counter, phase2CounterSrv, phase2CounterUav) = CreateUavSrvBuffer(
                1u, sizeof(uint), "Fensalir.Phase2Counter");

            (candidateList, _, candidateListUav) = CreateUavSrvBuffer(
                this.options.MaxCandidates, (uint)Unsafe.SizeOf<CandidateClusterRefGpu>(), "Fensalir.CandidateList", allocateSrv: false);
            (candidateCounter, _, candidateCounterUav) = CreateUavSrvBuffer(
                1u, sizeof(uint), "Fensalir.CandidateCounter", allocateSrv: false);

            (phase2DispatchArgs, _, phase2DispatchArgsUav) = CreateUavSrvBuffer(
                3u, sizeof(uint), "Fensalir.Phase2DispatchArgs", allocateSrv: false);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public ClusterPagePool PagePool => pagePool!;
    public HiZPyramidPass HiZ => hiZ!;
    public D3D12TrackedResource Phase1CounterBuffer => phase1Counter!;
    public D3D12TrackedResource Phase2CounterBuffer => phase2Counter!;
    public D3D12TrackedResource CandidateCounterBuffer => candidateCounter!;
    public D3D12TrackedResource Phase1VisibleBuffer => phase1VisibleBuffer!;
    public D3D12TrackedResource Phase2VisibleBuffer => phase2VisibleBuffer!;
    public D3D12TrackedResource CandidateListBuffer => candidateList!;

    public ClusterAssetHandle RegisterAsset(ClodAsset asset, BindlessSrv? materialTableSrv = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(asset);

        var cCount = (uint)asset.ClusterCount;
        var pCount = (uint)asset.PageCount;
        var gwCount = (uint)asset.GroupBitsetWordCount;
        var tbCount = (uint)asset.TileBounds.Length;

        if (allocatedClusters + cCount > options.MaxClusters)
        {
            throw new InvalidOperationException(
                $"ClusterDescBuffer capacity exceeded ({allocatedClusters} + {cCount} > {options.MaxClusters}).");
        }
        if (allocatedPages + pCount > options.MaxPages)
        {
            throw new InvalidOperationException(
                $"PageResidentTable capacity exceeded ({allocatedPages} + {pCount} > {options.MaxPages}).");
        }
        if (allocatedGroupWords + gwCount > options.MaxGroupWords)
        {
            throw new InvalidOperationException(
                $"GroupResidentBitset capacity exceeded ({allocatedGroupWords} + {gwCount} > {options.MaxGroupWords}).");
        }
        if (allocatedTileBounds + tbCount > options.MaxTileBounds)
        {
            throw new InvalidOperationException(
                $"TileBoundsBuffer capacity exceeded ({allocatedTileBounds} + {tbCount} > {options.MaxTileBounds}).");
        }

        var cOff = allocatedClusters;
        var pOff = allocatedPages;
        var gwOff = allocatedGroupWords;
        var tbOff = allocatedTileBounds;

        allocatedClusters += cCount;
        allocatedPages += pCount;
        allocatedGroupWords += gwCount;
        allocatedTileBounds += tbCount;

        var clusters = asset.Clusters;
        var parentGroupIndices = asset.ClusterParentGroupIndices;
        var ownGroupIndices = asset.ClusterOwnGroupIndices;

        for (var i = 0; i < clusters.Length; i++)
        {
            ref readonly var c = ref clusters[i];
            var isRoot = c.IsRoot;
            clusterDescCpu[cOff + (uint)i] = new GpuClodCluster
            {
                SphereCenter = c.SphereCenter,
                SphereRadius = c.SphereRadius,
                ParentCenter = c.ParentSphereCenter,
                ParentRadius = c.ParentSphereRadius,
                Error = c.Error,
                ParentError = isRoot ? 1e35f : c.ParentError,
                IsRoot = isRoot ? 1u : 0u,
                PageId = c.PageId,
                PageDataOffsetBytes = c.PageDataOffset,
                ParentGroupIdx = parentGroupIndices[i],
                OwnGroupIdx = ownGroupIndices[i],
                PackedCounts = (uint)c.VertexCount |
                               ((uint)c.TriangleCount << 8) |
                               ((uint)c.LodLevel << 16) |
                               ((uint)c.MaterialId << 24),
            };
        }

        var tileBounds = asset.TileBounds;
        for (var i = 0; i < tileBounds.Length; i++)
        {
            tileBoundsCpu[tbOff + (uint)i] = new ClodTileBoundsGpu
            {
                BoundsMin = tileBounds[i].BoundsMin,
                Pad0 = 0f,
                BoundsMax = tileBounds[i].BoundsMax,
                Pad1 = 0f,
            };
        }

        Array.Fill(pageResidentCpu, ClusterLodConstants.InvalidIndex, (int)pOff, (int)pCount);
        Array.Clear(groupBitsetCpu, (int)gwOff, (int)gwCount);
        pageTableDirty = true;
        groupBitsetDirty = true;

        var assetFlags = 0u;
        if (asset.Header.SourceWindingCcw)
        {
            assetFlags |= ClusterLodConstants.AssetFlagSourceWindingCcw;
        }
        if (asset.Header.Version == ClodAssetLoader.FormatVersion3)
        {
            assetFlags |= ClusterLodConstants.AssetFlagHasTileBounds;
        }
        if (asset.Header.VertexStride == ClodAssetLoader.Vertex24Stride)
        {
            assetFlags |= ClusterLodConstants.AssetFlagVertex24;
        }

        var matSrv = materialTableSrv is { IsValid: true } ms ? ms.Index : BindlessSrv.InvalidIndex;
        var idx = assets.Count;
        var record = new RegisteredAsset
        {
            Index = idx,
            Generation = 1u,
            Asset = asset,
            MaterialSrv = matSrv,
            AssetFlags = assetFlags,
            ClusterOffset = cOff,
            ClusterCount = cCount,
            PageOffset = pOff,
            PageCount = pCount,
            GroupWordOffset = gwOff,
            GroupWordCount = gwCount,
            GroupCount = (uint)asset.DagGroupCount,
            TileBoundsOffset = tbOff,
            TileBoundsCount = tbCount,
            GroupBitsetDirty = false,
        };
        assets.Add(record);

        return new ClusterAssetHandle(idx, record.Generation);
    }

    public void QueuePageUpload(ClusterAssetHandle handle, ushort pageId, bool pinned = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var rec = ValidateAssetHandle(handle);
        if (pageId >= rec.PageCount)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), pageId, $"PageId must be < {rec.PageCount}.");
        }

        if (pendingPageSet.Add((handle.Index, handle.Generation, pageId)))
        {
            pendingPages.Add(new PendingPageRequest(handle, pageId, pinned));
        }
        else if (pinned)
        {
            for (var i = 0; i < pendingPages.Count; i++)
            {
                var item = pendingPages[i];
                if (item.Handle == handle && item.PageId == pageId && !item.Pinned)
                {
                    pendingPages[i] = item with { Pinned = true };
                    break;
                }
            }
        }
    }

    public void QueueAllPages(ClusterAssetHandle handle)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var rec = ValidateAssetHandle(handle);
        var pinnedCount = rec.Asset.PinnedPageCount;

        for (var p = 0; p < pinnedCount; p++)
        {
            QueuePageUpload(handle, (ushort)p, pinned: true);
        }
        for (var p = pinnedCount; p < rec.PageCount; p++)
        {
            QueuePageUpload(handle, (ushort)p, pinned: false);
        }
    }

    /// <summary>
    /// Attempts to evict a non-pinned page from the pool.
    /// Grace-frame eviction tracks the upload/touch frame counter.
    /// </summary>
    public bool EvictPage(ClusterAssetHandle handle, ushort pageId, ulong? currentFrame = null, int graceFrames = 0)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var rec = ValidateAssetHandle(handle);
        if (pageId >= rec.PageCount)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), pageId, $"PageId must be < {rec.PageCount}.");
        }

        if (!pagePool!.TryGetSlot(handle.Index, pageId, out var slot))
        {
            return false;
        }

        var effectiveFrame = currentFrame ?? frameNumber;
        if (!pagePool.TryEvict(slot, effectiveFrame, graceFrames))
        {
            return false;
        }

        pageResidentCpu[rec.PageOffset + pageId] = ClusterLodConstants.InvalidIndex;
        pageTableDirty = true;
        rec.GroupBitsetDirty = true;
        return true;
    }

    public void BeginFrame(int frameSlot)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlot, frameCount);

        frameNumber++;
        metadataUploadRings[frameSlot].Reset();
        var transients = transientUploads[frameSlot];
        for (var i = 0; i < transients.Count; i++)
        {
            transients[i].Dispose();
        }
        transients.Clear();
        pagePool!.BeginFrame(frameSlot, frameNumber);
    }

    public void ResetHistory()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        hiZ!.ResetHistory();
        hasPrevCameraPos = false;
    }

    public void RecordFrame(
        ID3D12GraphicsCommandList cmd,
        int frameSlot,
        PbrMeshPass pbrPass,
        in ClusterFrameParams frameParams,
        ReadOnlySpan<ClusterInstanceDesc> instances,
        Vector4 clearColor,
        bool clearTargets = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlot, frameCount);

        if ((uint)instances.Length > options.MaxInstances)
        {
            throw new InvalidOperationException(
                $"ClusterLodPass instance count {instances.Length} exceeds MaxInstances ({options.MaxInstances}).");
        }

        // Step 1: Validate Hi-Z dimensions against PbrMeshPass targets.
        if (hiZ!.SourceWidth != pbrPass.Width || hiZ.SourceHeight != pbrPass.Height)
        {
            hiZ.Resize(pbrPass.Width, pbrPass.Height);
            hasPrevCameraPos = false;
        }

        // Step 2: Flush pending page + metadata table uploads & per-frame instance/param buffers.
        FlushPendingPagesAndMetadata(cmd, frameSlot);
        var maxClustersInFrame = UploadFrameInstances(frameSlot, instances);

        var usePrevHiZ = !frameParams.ForceDisableHiZ && hiZ.HasValidHistory && hasPrevCameraPos;
        var resolvedPrevCamPos = frameParams.PrevCameraPosOverride
            ?? (hasPrevCameraPos ? prevCameraPos : frameParams.CameraPos);

        UploadCullParams(
            frameSlot,
            resolvedPrevCamPos,
            in frameParams,
            (uint)instances.Length,
            usePrevHiZ);

        var frameCameraSrv = frameParams.FrameCameraSrv is { IsValid: true } fcs
            ? fcs
            : pbrPass.GetFrameCameraSrv(frameSlot);
        var frameLightingSrv = frameParams.FrameLightingSrv is { IsValid: true } fls
            ? fls
            : pbrPass.GetFrameLightingSrv(frameSlot);
        var verseIdSrv = frameParams.VerseIdSrv is { IsValid: true } vs ? vs : BindlessSrv.Invalid;
        var portalSrv = frameParams.PortalBufferSrv is { IsValid: true } ps ? ps : BindlessSrv.Invalid;

        // Step 3: Mode 0 counter reset (sync prior UAV reads across consecutive RecordFrame calls on one cmd list).
        phase1Counter!.Transition(cmd, ResourceStates.UnorderedAccess);
        phase2Counter!.Transition(cmd, ResourceStates.UnorderedAccess);
        candidateCounter!.Transition(cmd, ResourceStates.UnorderedAccess);
        candidateList!.Transition(cmd, ResourceStates.UnorderedAccess);
        cmd.ResourceBarrier(
        [
            ResourceBarrier.BarrierUnorderedAccessView(candidateCounter.Resource),
            ResourceBarrier.BarrierUnorderedAccessView(candidateList.Resource),
        ]);

        bindless.Bind(cmd);
        cmd.SetComputeRootSignature(bindless.RootSignature);
        cmd.SetPipelineState(cullPso!);

        var resetRc = BuildCullRootConstants(mode: 0u, frameSlot, frameCameraSrv, BindlessSrv.Invalid);
        cmd.SetComputeRoot32BitConstants(0, 16, &resetRc, 0);
        cmd.Dispatch(1u, 1u, 1u);

        cmd.ResourceBarrier(
        [
            ResourceBarrier.BarrierUnorderedAccessView(phase1Counter.Resource),
            ResourceBarrier.BarrierUnorderedAccessView(phase2Counter.Resource),
            ResourceBarrier.BarrierUnorderedAccessView(candidateCounter.Resource),
        ]);

        // Step 4: Mode 1 Phase 1 cull vs prevHiZ.
        phase1VisibleBuffer!.Transition(cmd, ResourceStates.UnorderedAccess);
        if (usePrevHiZ)
        {
            hiZ.EnsurePrevReadable(cmd);
        }

        if (instances.Length > 0 && maxClustersInFrame > 0u)
        {
            var p1Rc = BuildCullRootConstants(
                mode: 1u,
                frameSlot,
                frameCameraSrv,
                usePrevHiZ ? hiZ.PrevHiZSrv : BindlessSrv.Invalid);
            cmd.SetComputeRoot32BitConstants(0, 16, &p1Rc, 0);
            cmd.Dispatch((maxClustersInFrame + 63u) / 64u, (uint)instances.Length, 1u);
        }

        // Step 5: Phase 1 raster draw into PbrMeshPass 4-RT + Depth.
        PreparePbrRenderTargets(cmd, pbrPass, clearColor, clearTargets);

        phase1VisibleBuffer.Transition(cmd, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
        phase1Counter.Transition(cmd, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);

        var phase1Batch = new ClusterRasterBatch(
            FrameCameraSrv: frameCameraSrv,
            FrameLightingSrv: frameLightingSrv,
            PagePoolSrv: pagePool!.PoolSrv,
            VisibleClusterList: phase1VisibleSrv,
            VisibleClusterCounter: phase1CounterSrv,
            ClusterInstanceSrv: instanceSrvs[frameSlot],
            TileBoundsSrv: tileBoundsSrv,
            MaxVisibleClusters: options.MaxVisibleClusters,
            MaxClusterTris: options.MaxClusterTris,
            ActiveVerse: frameParams.ActiveVerse,
            VerseIdSrv: verseIdSrv,
            PortalBufferSrv: portalSrv,
            SamplerIdx: anisoWrapSampler,
            ClampSamplerIdx: linearClampSampler);

        rasterBackend!.RecordDraw(cmd, in phase1Batch);

        // Step 6: Build current-frame Hi-Z pyramid from Phase 1 depth.
        hiZ.Build(cmd, pbrPass.DepthTarget, pbrPass.Width, pbrPass.Height);

        // Step 7: Phase 2 re-test of occluded candidates against current-frame Hi-Z (zero 1-frame pop).
        if (usePrevHiZ)
        {
            phase2DispatchArgs!.Transition(cmd, ResourceStates.UnorderedAccess);
            cmd.ResourceBarrier(
            [
                ResourceBarrier.BarrierUnorderedAccessView(candidateCounter.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(candidateList.Resource),
            ]);

            bindless.Bind(cmd);
            cmd.SetComputeRootSignature(bindless.RootSignature);
            cmd.SetPipelineState(cullPso!);

            var argsRc = BuildCullRootConstants(mode: 2u, frameSlot, frameCameraSrv, BindlessSrv.Invalid);
            cmd.SetComputeRoot32BitConstants(0, 16, &argsRc, 0);
            cmd.Dispatch(1u, 1u, 1u);

            phase2DispatchArgs.Transition(cmd, ResourceStates.IndirectArgument);
            phase2VisibleBuffer!.Transition(cmd, ResourceStates.UnorderedAccess);
            phase2Counter.Transition(cmd, ResourceStates.UnorderedAccess);

            var p2Rc = BuildCullRootConstants(mode: 3u, frameSlot, frameCameraSrv, hiZ.CurrHiZSrv);
            cmd.SetComputeRoot32BitConstants(0, 16, &p2Rc, 0);
            cmd.ExecuteIndirect(dispatchCommandSignature!, 1u, phase2DispatchArgs.Resource, 0u, null, 0u);

            // Phase 2 raster draw without clears.
            PreparePbrRenderTargets(cmd, pbrPass, clearColor, clearTargets: false);

            phase2VisibleBuffer.Transition(cmd, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
            phase2Counter.Transition(cmd, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);

            var phase2Batch = phase1Batch with
            {
                VisibleClusterList = phase2VisibleSrv,
                VisibleClusterCounter = phase2CounterSrv,
            };
            rasterBackend.RecordDraw(cmd, in phase2Batch);
        }
        else
        {
            // Keep DepthTarget exit state consistent across Phase 1-only and 2-phase frames.
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
        }

        // Step 8: Advance Hi-Z ping-pong history and camera position.
        hiZ.SwapAndAdvanceHistory();
        prevCameraPos = frameParams.CameraPos;
        hasPrevCameraPos = true;
    }

    private void FlushPendingPagesAndMetadata(ID3D12GraphicsCommandList cmd, int frameSlot)
    {
        if (pendingPages.Count > 0)
        {
            var remaining = new List<PendingPageRequest>();
            for (var i = 0; i < pendingPages.Count; i++)
            {
                var req = pendingPages[i];
                var rec = ValidateAssetHandle(req.Handle);
                var rawBytes = req.PageId < rec.Asset.PinnedPageCount
                    ? rec.Asset.GetPinnedPageBytes(req.PageId)
                    : rec.Asset.ReadPage(req.PageId);

                if (pagePool!.TryAllocateAndStagePage(req.Handle.Index, req.PageId, rawBytes, req.Pinned, out var slot))
                {
                    pagePool.TouchSlot(slot, frameNumber);
                    pageResidentCpu[rec.PageOffset + req.PageId] = slot;
                    pageTableDirty = true;
                    rec.GroupBitsetDirty = true;
                }
                else
                {
                    remaining.Add(req);
                }
            }

            pendingPages.Clear();
            pendingPageSet.Clear();
            for (var i = 0; i < remaining.Count; i++)
            {
                var r = remaining[i];
                if (pendingPageSet.Add((r.Handle.Index, r.Handle.Generation, r.PageId)))
                {
                    pendingPages.Add(r);
                }
            }
        }

        for (var i = 0; i < assets.Count; i++)
        {
            var rec = assets[i];
            if (!rec.GroupBitsetDirty)
            {
                continue;
            }

            var pageBool = new bool[rec.PageCount];
            for (var p = 0; p < (int)rec.PageCount; p++)
            {
                pageBool[p] = pageResidentCpu[rec.PageOffset + (uint)p] != ClusterLodConstants.InvalidIndex;
            }

            rec.Asset.ComputePrefixResidentGroups(
                pageBool,
                groupBitsetCpu.AsSpan((int)rec.GroupWordOffset, (int)rec.GroupWordCount));
            rec.GroupBitsetDirty = false;
            groupBitsetDirty = true;
        }

        var ring = metadataUploadRings[frameSlot];
        var anyMetaCopies = false;

        if (allocatedClusters > uploadedClusterCount)
        {
            var count = allocatedClusters - uploadedClusterCount;
            var slice = clusterDescCpu.AsSpan((int)uploadedClusterCount, (int)count);
            StageAndCopyMetadata(
                cmd,
                frameSlot,
                ring,
                clusterDescBuffer!,
                (ulong)uploadedClusterCount * (ulong)Unsafe.SizeOf<GpuClodCluster>(),
                slice);
            uploadedClusterCount = allocatedClusters;
            anyMetaCopies = true;
        }

        if (allocatedTileBounds > uploadedTileBoundsCount)
        {
            var count = allocatedTileBounds - uploadedTileBoundsCount;
            var slice = tileBoundsCpu.AsSpan((int)uploadedTileBoundsCount, (int)count);
            StageAndCopyMetadata(
                cmd,
                frameSlot,
                ring,
                tileBoundsBuffer!,
                (ulong)uploadedTileBoundsCount * (ulong)Unsafe.SizeOf<ClodTileBoundsGpu>(),
                slice);
            uploadedTileBoundsCount = allocatedTileBounds;
            anyMetaCopies = true;
        }

        if (pageTableDirty && allocatedPages > 0u)
        {
            var slice = pageResidentCpu.AsSpan(0, (int)allocatedPages);
            StageAndCopyMetadata(cmd, frameSlot, ring, pageResidentTable!, 0ul, slice);
            pageTableDirty = false;
            anyMetaCopies = true;
        }

        if (groupBitsetDirty && allocatedGroupWords > 0u)
        {
            var slice = groupBitsetCpu.AsSpan(0, (int)allocatedGroupWords);
            StageAndCopyMetadata(cmd, frameSlot, ring, groupResidentBitset!, 0ul, slice);
            groupBitsetDirty = false;
            anyMetaCopies = true;
        }

        if (anyMetaCopies)
        {
            clusterDescBuffer!.Transition(cmd, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
            tileBoundsBuffer!.Transition(cmd, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
            pageResidentTable!.Transition(cmd, ResourceStates.NonPixelShaderResource);
            groupResidentBitset!.Transition(cmd, ResourceStates.NonPixelShaderResource);
        }

        pagePool!.FlushUploads(cmd, frameSlot);
    }

    private void StageAndCopyMetadata<T>(
        ID3D12GraphicsCommandList cmd,
        int frameSlot,
        D3D12UploadRing ring,
        D3D12TrackedResource dst,
        ulong dstByteOffset,
        ReadOnlySpan<T> data)
        where T : unmanaged
    {
        if (data.IsEmpty)
        {
            return;
        }

        var byteCount = Unsafe.SizeOf<T>() * data.Length;
        var alignedBytes = (byteCount + 255) & ~255;

        dst.Transition(cmd, ResourceStates.CopyDest);

        if (ring.UsedBytes + alignedBytes <= ring.CapacityBytes)
        {
            var alloc = ring.WriteArray(data);
            cmd.CopyBufferRegion(
                dst.Resource,
                dstByteOffset,
                ring.Resource,
                (ulong)alloc.OffsetBytes,
                (ulong)alloc.DataBytes);
            return;
        }

        var transientBuf = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer((ulong)byteCount),
            ResourceStates.GenericRead);
        transientBuf.Name = $"Fensalir.ClusterMetaTransient[{frameSlot}]";
        var mapped = (byte*)transientBuf.Map<byte>(0);
        try
        {
            MemoryMarshal.AsBytes(data).CopyTo(new Span<byte>(mapped, byteCount));
        }
        finally
        {
            transientBuf.Unmap(0, null);
        }

        transientUploads[frameSlot].Add(transientBuf);
        cmd.CopyBufferRegion(dst.Resource, dstByteOffset, transientBuf, 0ul, (ulong)byteCount);
    }

    private uint UploadFrameInstances(int frameSlot, ReadOnlySpan<ClusterInstanceDesc> instances)
    {
        if (instances.IsEmpty)
        {
            return 0u;
        }

        var maxClustersInFrame = 0u;
        var gpuInstances = new ClusterInstanceGpu[instances.Length];

        for (var i = 0; i < instances.Length; i++)
        {
            ref readonly var desc = ref instances[i];
            var rec = ValidateAssetHandle(desc.Asset);
            var prevModel = desc.PrevModel ?? desc.Model;
            var normalMat = Matrix4x4.Invert(desc.Model, out var inv)
                ? Matrix4x4.Transpose(inv)
                : Matrix4x4.Identity;
            var matSrv = desc.MaterialSrvOverride is { IsValid: true } ms
                ? ms.Index
                : rec.MaterialSrv;

            gpuInstances[i] = new ClusterInstanceGpu
            {
                Model = desc.Model,
                PrevModel = prevModel,
                NormalMatrix = normalMat,
                BoundsMin = rec.Asset.Header.BoundsMin,
                MaterialSrv = matSrv,
                BoundsMax = rec.Asset.Header.BoundsMax,
                AssetFlags = rec.AssetFlags,
                ClusterOffset = rec.ClusterOffset,
                ClusterCount = rec.ClusterCount,
                PageOffset = rec.PageOffset,
                GroupWordOffset = rec.GroupWordOffset,
                GroupCount = rec.GroupCount,
                TileBoundsOffset = rec.TileBoundsOffset,
                MaterialBaseIndex = desc.MaterialBaseIndex,
                VerseMask = desc.VerseMask,
            };

            if (rec.ClusterCount > maxClustersInFrame)
            {
                maxClustersInFrame = rec.ClusterCount;
            }
        }

        var buf = instanceBuffers[frameSlot]!;
        var mapped = (byte*)buf.Map<byte>(0);
        try
        {
            var bytes = MemoryMarshal.AsBytes(gpuInstances.AsSpan());
            bytes.CopyTo(new Span<byte>(mapped, bytes.Length));
        }
        finally
        {
            buf.Unmap(0, null);
        }

        return maxClustersInFrame;
    }

    private void UploadCullParams(
        int frameSlot,
        Vector3 resolvedPrevCamPos,
        in ClusterFrameParams frameParams,
        uint instanceCount,
        bool usePrevHiZ)
    {
        var gpuParams = new ClusterCullFrameParamsGpu
        {
            PrevCameraPos = resolvedPrevCamPos,
            NearPlaneM = MathF.Max(1e-4f, frameParams.NearPlaneM),
            PxPerMeterAtUnitDist = frameParams.PxPerMeterAtUnitDist,
            MaxScreenErrorPx = frameParams.MaxScreenErrorPx,
            HiZWidth = hiZ!.HiZWidth,
            HiZHeight = hiZ.HiZHeight,
            HiZMipCount = hiZ.MipCount,
            HasPrevHiZ = usePrevHiZ ? 1u : 0u,
            InstanceCount = instanceCount,
            MaxVisibleClusters = options.MaxVisibleClusters,
            MaxCandidates = options.MaxCandidates,
            TotalPageCount = allocatedPages,
            TotalGroupCount = allocatedGroupWords * 32u,
            MaxClusterTris = options.MaxClusterTris,
        };

        var buf = cullParamsBuffers[frameSlot]!;
        var mapped = (byte*)buf.Map<byte>(0);
        try
        {
            *(ClusterCullFrameParamsGpu*)mapped = gpuParams;
        }
        finally
        {
            buf.Unmap(0, null);
        }
    }

    private void PreparePbrRenderTargets(
        ID3D12GraphicsCommandList cmd,
        PbrMeshPass pbrPass,
        Vector4 clearColor,
        bool clearTargets)
    {
        pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
        pbrPass.VelocityTarget.Transition(cmd, ResourceStates.RenderTarget);
        pbrPass.NormalRoughnessTarget.Transition(cmd, ResourceStates.RenderTarget);
        pbrPass.AlbedoMetallicTarget.Transition(cmd, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);

        var hdrRtv = pbrPass.HdrRtv;
        var velRtv = pbrPass.VelocityRtv;
        var normRtv = pbrPass.NormalRoughnessRtv;
        var albRtv = pbrPass.AlbedoMetallicRtv;
        var dsv = pbrPass.DepthDsv;

        cmd.OMSetRenderTargets([hdrRtv, velRtv, normRtv, albRtv], dsv);

        if (clearTargets)
        {
            cmd.ClearDepthStencilView(dsv, ClearFlags.Depth, 0.0f, 0);
            cmd.ClearRenderTargetView(hdrRtv, new Color4(clearColor.X, clearColor.Y, clearColor.Z, clearColor.W));
            cmd.ClearRenderTargetView(velRtv, new Color4(0f, 0f, 0f, 0f));
            cmd.ClearRenderTargetView(normRtv, new Color4(0f, 0f, 0f, 0f));
            cmd.ClearRenderTargetView(albRtv, new Color4(0f, 0f, 0f, 0f));
        }

        cmd.RSSetViewport(new Viewport(0f, 0f, pbrPass.Width, pbrPass.Height, 0f, 1f));
        cmd.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        cmd.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
    }

    private ClusterCullRootConstants BuildCullRootConstants(
        uint mode,
        int frameSlot,
        BindlessSrv frameCameraSrv,
        BindlessSrv hiZSrv) => new()
        {
            Mode = mode,
            FrameCameraSrv = frameCameraSrv.Index,
            CullParamsSrv = cullParamsSrvs[frameSlot].Index,
            InstanceSrv = instanceSrvs[frameSlot].Index,
            ClusterDescSrv = clusterDescSrv.Index,
            PageResidentSrv = pageResidentSrv.Index,
            GroupResidentBitsetSrv = groupResidentSrv.Index,
            HiZSrv = hiZSrv.IsValid ? hiZSrv.Index : BindlessSrv.InvalidIndex,
            Phase1VisibleUav = phase1VisibleUav.Index,
            Phase1CounterUav = phase1CounterUav.Index,
            Phase2VisibleUav = phase2VisibleUav.Index,
            Phase2CounterUav = phase2CounterUav.Index,
            CandidateListUav = candidateListUav.Index,
            CandidateCounterUav = candidateCounterUav.Index,
            Phase2DispatchArgsUav = phase2DispatchArgsUav.Index,
            Pad0 = 0u,
        };

    private RegisteredAsset ValidateAssetHandle(ClusterAssetHandle handle)
    {
        if (!handle.IsValid || handle.Index < 0 || handle.Index >= assets.Count)
        {
            throw new ArgumentException($"Invalid ClusterAssetHandle ({handle.Index}, gen {handle.Generation}).", nameof(handle));
        }
        var rec = assets[handle.Index];
        if (rec.Generation != handle.Generation)
        {
            throw new InvalidOperationException($"Stale ClusterAssetHandle ({handle.Index}, gen {handle.Generation}).");
        }
        return rec;
    }

    private (D3D12TrackedResource Resource, BindlessSrv Srv) CreateDefaultStructuredSrv(
        uint numElements,
        uint stride,
        string name)
    {
        var res = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Buffer((ulong)numElements * stride),
            ResourceStates.Common);
        var tracked = new D3D12TrackedResource(res, ResourceStates.Common, name);
        var srv = bindless.AllocateSrv(res, StructuredSrvDesc(numElements, stride));
        return (tracked, srv);
    }

    private (D3D12TrackedResource Resource, BindlessSrv Srv, BindlessUav Uav) CreateUavSrvBuffer(
        uint numElements,
        uint stride,
        string name,
        bool allocateSrv = true)
    {
        var res = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Buffer((ulong)numElements * stride, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.Common);
        var tracked = new D3D12TrackedResource(res, ResourceStates.Common, name);
        var srv = allocateSrv
            ? bindless.AllocateSrv(res, StructuredSrvDesc(numElements, stride))
            : BindlessSrv.Invalid;
        var uav = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = UnorderedAccessViewDimension.Buffer,
            Buffer = new BufferUnorderedAccessView
            {
                FirstElement = 0,
                NumElements = numElements,
                StructureByteStride = stride,
            },
        });
        return (tracked, srv, uav);
    }

    private static ShaderResourceViewDescription StructuredSrvDesc(uint numElements, uint stride) => new()
    {
        Format = Format.Unknown,
        ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
        Shader4ComponentMapping = ShaderComponentMapping.Default,
        Buffer = new BufferShaderResourceView
        {
            FirstElement = 0,
            NumElements = numElements,
            StructureByteStride = stride,
        },
    };

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (phase2DispatchArgsUav.IsValid) bindless.Free(phase2DispatchArgsUav);
        phase2DispatchArgs?.Dispose();

        if (candidateCounterUav.IsValid) bindless.Free(candidateCounterUav);
        candidateCounter?.Dispose();

        if (candidateListUav.IsValid) bindless.Free(candidateListUav);
        candidateList?.Dispose();

        if (phase2CounterUav.IsValid) bindless.Free(phase2CounterUav);
        if (phase2CounterSrv.IsValid) bindless.Free(phase2CounterSrv);
        phase2Counter?.Dispose();

        if (phase2VisibleUav.IsValid) bindless.Free(phase2VisibleUav);
        if (phase2VisibleSrv.IsValid) bindless.Free(phase2VisibleSrv);
        phase2VisibleBuffer?.Dispose();

        if (phase1CounterUav.IsValid) bindless.Free(phase1CounterUav);
        if (phase1CounterSrv.IsValid) bindless.Free(phase1CounterSrv);
        phase1Counter?.Dispose();

        if (phase1VisibleUav.IsValid) bindless.Free(phase1VisibleUav);
        if (phase1VisibleSrv.IsValid) bindless.Free(phase1VisibleSrv);
        phase1VisibleBuffer?.Dispose();

        for (var i = 0; i < frameCount; i++)
        {
            var transients = transientUploads[i];
            if (transients is not null)
            {
                for (var t = 0; t < transients.Count; t++)
                {
                    transients[t].Dispose();
                }
                transients.Clear();
            }
            metadataUploadRings[i]?.Dispose();
            if (cullParamsSrvs[i].IsValid) bindless.Free(cullParamsSrvs[i]);
            cullParamsBuffers[i]?.Dispose();
            if (instanceSrvs[i].IsValid) bindless.Free(instanceSrvs[i]);
            instanceBuffers[i]?.Dispose();
        }

        if (groupResidentSrv.IsValid) bindless.Free(groupResidentSrv);
        groupResidentBitset?.Dispose();

        if (pageResidentSrv.IsValid) bindless.Free(pageResidentSrv);
        pageResidentTable?.Dispose();

        if (tileBoundsSrv.IsValid) bindless.Free(tileBoundsSrv);
        tileBoundsBuffer?.Dispose();

        if (clusterDescSrv.IsValid) bindless.Free(clusterDescSrv);
        clusterDescBuffer?.Dispose();

        if (linearClampSampler.IsValid) bindless.Free(linearClampSampler);
        if (anisoWrapSampler.IsValid) bindless.Free(anisoWrapSampler);

        dispatchCommandSignature?.Dispose();
        cullPso?.Dispose();

        if (ownsRasterBackend)
        {
            rasterBackend?.Dispose();
        }
        hiZ?.Dispose();
        pagePool?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClusterCullRootConstants
    {
        public uint Mode;
        public uint FrameCameraSrv;
        public uint CullParamsSrv;
        public uint InstanceSrv;
        public uint ClusterDescSrv;
        public uint PageResidentSrv;
        public uint GroupResidentBitsetSrv;
        public uint HiZSrv;
        public uint Phase1VisibleUav;
        public uint Phase1CounterUav;
        public uint Phase2VisibleUav;
        public uint Phase2CounterUav;
        public uint CandidateListUav;
        public uint CandidateCounterUav;
        public uint Phase2DispatchArgsUav;
        public uint Pad0;
    }
}
