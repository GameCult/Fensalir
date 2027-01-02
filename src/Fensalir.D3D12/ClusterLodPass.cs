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
    public const uint MaxDispatchableClusters = 65_535u * 64u;
    public const uint MaxAllowedClusters = 1u << 24;
    public const uint MaxAllowedPages = 1u << 22;
    public const uint MaxAllowedGroupWords = 1u << 20;
    public const uint MaxAllowedTileBounds = 1u << 22;
    public const uint MaxAllowedVisibleClusters = 1u << 22;
    public const uint MaxAllowedCandidates = 1u << 23;

    internal sealed class MetadataSlabAllocator
    {
        private readonly record struct SlabRange(uint Offset, uint Length)
        {
            public uint End => Offset + Length;
        }

        private readonly uint capacity;
        private readonly List<SlabRange> freeRanges = [];

        public MetadataSlabAllocator(uint capacity)
        {
            this.capacity = capacity;
        }

        public uint Capacity => capacity;
        public uint HighWaterMark { get; private set; }
        internal int FreeRangeCount => freeRanges.Count;

        public bool CanAllocate(uint count)
        {
            if (count == 0u)
            {
                return true;
            }

            for (var i = 0; i < freeRanges.Count; i++)
            {
                if (freeRanges[i].Length >= count)
                {
                    return true;
                }
            }

            return (ulong)HighWaterMark + count <= capacity;
        }

        public uint Allocate(uint count)
        {
            if (count == 0u)
            {
                return 0u;
            }

            for (var i = 0; i < freeRanges.Count; i++)
            {
                var r = freeRanges[i];
                if (r.Length >= count)
                {
                    var off = r.Offset;
                    if (r.Length == count)
                    {
                        freeRanges.RemoveAt(i);
                    }
                    else
                    {
                        freeRanges[i] = new SlabRange(r.Offset + count, r.Length - count);
                    }
                    return off;
                }
            }

            if ((ulong)HighWaterMark + count > capacity)
            {
                throw new InvalidOperationException(
                    $"Metadata slab capacity exceeded ({HighWaterMark} + {count} > {capacity}).");
            }

            var tailOff = HighWaterMark;
            HighWaterMark += count;
            return tailOff;
        }

        public void Free(uint offset, uint count)
        {
            if (count == 0u)
            {
                return;
            }

            if ((ulong)offset + count > HighWaterMark)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(count),
                    $"Freed slab [{offset}, {(ulong)offset + count}) exceeds HighWaterMark ({HighWaterMark}).");
            }

            var idx = 0;
            while (idx < freeRanges.Count && freeRanges[idx].Offset < offset)
            {
                idx++;
            }

            if (idx > 0 && freeRanges[idx - 1].End > offset)
            {
                throw new InvalidOperationException("Double free or overlapping slab free (left).");
            }
            if (idx < freeRanges.Count && (ulong)offset + count > freeRanges[idx].Offset)
            {
                throw new InvalidOperationException("Double free or overlapping slab free (right).");
            }

            var mergedOff = offset;
            var mergedLen = count;

            if (idx > 0 && freeRanges[idx - 1].End == mergedOff)
            {
                mergedOff = freeRanges[idx - 1].Offset;
                mergedLen += freeRanges[idx - 1].Length;
                idx--;
                freeRanges.RemoveAt(idx);
            }

            if (idx < freeRanges.Count && mergedOff + mergedLen == freeRanges[idx].Offset)
            {
                mergedLen += freeRanges[idx].Length;
                freeRanges.RemoveAt(idx);
            }

            if (mergedOff + mergedLen == HighWaterMark)
            {
                HighWaterMark = mergedOff;
            }
            else
            {
                freeRanges.Insert(idx, new SlabRange(mergedOff, mergedLen));
            }
        }

        public void Reset()
        {
            freeRanges.Clear();
            HighWaterMark = 0u;
        }
    }

    private sealed class RegisteredAsset
    {
        public int Index;
        public uint Generation;
        public bool IsRegistered;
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
        public bool StreamingEnabled;
        public Matrix4x4 NearestModel = Matrix4x4.Identity;
        public Matrix4x4 PrevUpdatedSlotModel = Matrix4x4.Identity;
        public float NearestMaxScale = 1f;
        public float NearestInstanceDistSq;
        public bool HasInstanceTransform;
        public bool HasSlotBoundsModel;
    }

    private readonly record struct PendingPageRequest(
        ClusterAssetHandle Handle,
        ushort PageId,
        bool Pinned,
        byte[]? CachedBytes = null);
    private readonly record struct DeferredUploadCandidate(
        CompletedPage Page,
        float WorldDistance,
        Vector3 WorldCenter,
        float WorldRadius);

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
    private readonly Stack<int> freeAssetSlots = new();
    private readonly List<PendingPageRequest> pendingPages = [];
    private readonly HashSet<(int AssetIdx, uint Generation, ushort PageId)> pendingPageSet = [];

    private readonly uint feedbackGroupWordOffset;
    private readonly uint feedbackGroupWordCount;
    private readonly uint feedbackTotalWords;
    private readonly ulong feedbackByteCount;
    private readonly ID3D12Resource?[] feedbackReadbackBuffers;
    private readonly bool[] feedbackSlotHasCopy;
    private readonly ID3D12Resource?[] candidateCounterReadbackBuffers;
    private readonly bool[] candidateCounterSlotHasCopy;
    private D3D12TrackedResource? feedbackBuffer;
    private BindlessUav feedbackUav = BindlessUav.Invalid;
    private ClusterPageStreamer? streamer;
    private bool hasStreamingAssets;

    private readonly List<CompletedPage> deferredUploads = [];
    private readonly HashSet<(int AssetIdx, uint Generation, ushort PageId)> deferredUploadSet = [];
    private readonly List<DeferredUploadCandidate> sortedDeferredScratch = [];
    private readonly List<CompletedPage> drainScratch = [];
    private readonly List<ushort> missingPagesScratch = [];
    private uint[] pageMaskScratch = [];
    private uint[] expandedMaskScratch = [];
    private bool[] pageBoolScratch = [];

    private readonly MetadataSlabAllocator clusterAllocator;
    private readonly MetadataSlabAllocator pageAllocator;
    private readonly MetadataSlabAllocator groupWordAllocator;
    private readonly MetadataSlabAllocator tileBoundsAllocator;
    private readonly List<(uint Offset, uint Count)> dirtyClusterRanges = [];
    private readonly List<(uint Offset, uint Count)> dirtyTileBoundsRanges = [];
    private bool pageTableDirty;
    private bool groupBitsetDirty;

    private Vector3 prevCameraPos;
    private bool hasPrevCameraPos;
    private Vector3 lastCameraPos;
    private bool hasLastCameraPos;
    private ulong frameNumber;
    private int evictionCount;
    private long uploadedPagesTotal;
    private int failedPageReadCount;
    private long candidateOverflowCount;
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
        ValidateOptions(this.options);

        device = fensalirDevice.Device;
        frameCount = this.options.FrameCount;

        feedbackGroupWordOffset = (this.options.MaxPages + 31u) >> 5;
        feedbackGroupWordCount = this.options.MaxGroupWords;
        feedbackTotalWords = feedbackGroupWordOffset + feedbackGroupWordCount;
        feedbackByteCount = (ulong)feedbackTotalWords * sizeof(uint);
        feedbackReadbackBuffers = new ID3D12Resource?[frameCount];
        feedbackSlotHasCopy = new bool[frameCount];
        candidateCounterReadbackBuffers = new ID3D12Resource?[frameCount];
        candidateCounterSlotHasCopy = new bool[frameCount];

        clusterDescCpu = new GpuClodCluster[this.options.MaxClusters];
        tileBoundsCpu = new ClodTileBoundsGpu[Math.Max(1u, this.options.MaxTileBounds)];
        pageResidentCpu = new uint[this.options.MaxPages];
        Array.Fill(pageResidentCpu, ClusterLodConstants.InvalidIndex);
        groupBitsetCpu = new uint[this.options.MaxGroupWords];

        clusterAllocator = new MetadataSlabAllocator(this.options.MaxClusters);
        pageAllocator = new MetadataSlabAllocator(this.options.MaxPages);
        groupWordAllocator = new MetadataSlabAllocator(this.options.MaxGroupWords);
        tileBoundsAllocator = new MetadataSlabAllocator(this.options.MaxTileBounds);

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

                var ccRb = device.CreateCommittedResource(
                    HeapType.Readback,
                    ResourceDescription.Buffer(sizeof(uint)),
                    ResourceStates.CopyDest);
                ccRb.Name = $"Fensalir.ClusterCandidateCounterReadback[{i}]";
                candidateCounterReadbackBuffers[i] = ccRb;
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

    internal static void ValidateOptions(ClusterLodPassOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.FrameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "FrameCount must be >= 1.");
        }
        var maxClustersLimit = Math.Min(MaxDispatchableClusters, MaxAllowedClusters);
        if (options.MaxClusters == 0 || options.MaxClusters > maxClustersLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxClusters,
                $"MaxClusters must be in [1, {maxClustersLimit}] (D3D12 1D Dispatch limit).");
        }
        if (options.MaxPages == 0 || options.MaxPages > MaxAllowedPages)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxPages,
                $"MaxPages must be in [1, {MaxAllowedPages}].");
        }
        if (options.MaxGroupWords == 0 || options.MaxGroupWords > MaxAllowedGroupWords)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxGroupWords,
                $"MaxGroupWords must be in [1, {MaxAllowedGroupWords}].");
        }
        if (options.MaxTileBounds > MaxAllowedTileBounds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxTileBounds,
                $"MaxTileBounds must be in [0, {MaxAllowedTileBounds}].");
        }
        if (options.MaxInstances == 0 || options.MaxInstances > 65_535u)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxInstances must be in [1, 65535] (D3D12 Dispatch Y limit).");
        }
        if (options.MaxVisibleClusters == 0 || options.MaxVisibleClusters > MaxAllowedVisibleClusters)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxVisibleClusters,
                $"MaxVisibleClusters must be in [1, {MaxAllowedVisibleClusters}].");
        }
        if (options.MaxCandidates == 0 || options.MaxCandidates > MaxAllowedCandidates)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxCandidates,
                $"MaxCandidates must be in [1, {MaxAllowedCandidates}].");
        }
        if (options.MaxClusterTris == 0 || options.MaxClusterTris > ClusterLodConstants.MaxClusterTris)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"MaxClusterTris must be in [1, {ClusterLodConstants.MaxClusterTris}].");
        }
        if (options.MaxUploadsPerFrame < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxUploadsPerFrame must be >= 1.");
        }
        if (options.EvictionGraceFrames < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "EvictionGraceFrames must be >= 0.");
        }
    }

    internal ClusterPagePool PagePool => pagePool!;
    public HiZPyramidPass HiZ => hiZ!;
    public D3D12TrackedResource Phase1CounterBuffer => phase1Counter!;
    public D3D12TrackedResource Phase2CounterBuffer => phase2Counter!;
    public D3D12TrackedResource CandidateCounterBuffer => candidateCounter!;
    public D3D12TrackedResource Phase1VisibleBuffer => phase1VisibleBuffer!;
    public D3D12TrackedResource Phase2VisibleBuffer => phase2VisibleBuffer!;
    public D3D12TrackedResource CandidateListBuffer => candidateList!;
    public int PoolSlotCount => pagePool!.SlotCount;
    public int ResidentSlotCount => pagePool!.OccupiedSlotCount;
    public int FreeSlotCount => pagePool!.FreeSlotCount;
    public int PinnedSlotCount => pagePool!.PinnedSlotCount;
    public int PendingReclaimSlotCount => pagePool!.PendingReclaimSlotCount;
    public int PendingIoCount => streamer?.PendingIoCount ?? 0;
    public int DeferredUploadCount => deferredUploads.Count;
    public int FailedIoCount => streamer?.FailedIoCount ?? 0;
    /// <summary>
    /// Total synchronous page reads/uploads dropped due to I/O, corrupt data, disposal, or a 100%-pinned un-evictable pool.
    /// </summary>
    public int FailedPageReadCount => failedPageReadCount;
    public long CandidateOverflowCount => candidateOverflowCount;
    public int EvictionCount => evictionCount;
    public long UploadedPagesTotal => uploadedPagesTotal;

    public ClusterAssetHandle RegisterAsset(ClodAsset asset, BindlessSrv? materialTableSrv = null)
        => RegisterAsset(asset, materialTableSrv, enableStreaming: false);

    public ClusterAssetHandle RegisterAsset(ClodAsset asset, BindlessSrv? materialTableSrv, bool enableStreaming)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(asset);

        if (enableStreaming && asset.PinnedPageCount > pagePool!.SlotCount)
        {
            throw new InvalidOperationException(
                $"ClodAsset '{asset.SourcePath ?? "<stream>"}' requires {asset.PinnedPageCount} pinned pages, exceeding PagePool capacity ({pagePool.SlotCount} slots).");
        }

        if (enableStreaming && !asset.CanReadPages && asset.PageCount > asset.PinnedPageCount)
        {
            throw new InvalidOperationException(
                $"Streaming requires ClodAsset '{asset.SourcePath ?? "<stream>"}' to retain bytes or originate from a file path (open with retainBytesForPaging: true).");
        }

        var cCount = (uint)asset.ClusterCount;
        var pCount = (uint)asset.PageCount;
        var gwCount = (uint)asset.GroupBitsetWordCount;
        var tbCount = (uint)asset.TileBounds.Length;

        if (!clusterAllocator.CanAllocate(cCount))
        {
            throw new InvalidOperationException(
                $"ClusterDescBuffer capacity exceeded (highWater={clusterAllocator.HighWaterMark}, requested={cCount}, max={options.MaxClusters}).");
        }
        if (!pageAllocator.CanAllocate(pCount))
        {
            throw new InvalidOperationException(
                $"PageResidentTable capacity exceeded (highWater={pageAllocator.HighWaterMark}, requested={pCount}, max={options.MaxPages}).");
        }
        if (!groupWordAllocator.CanAllocate(gwCount))
        {
            throw new InvalidOperationException(
                $"GroupResidentBitset capacity exceeded (highWater={groupWordAllocator.HighWaterMark}, requested={gwCount}, max={options.MaxGroupWords}).");
        }
        if (!tileBoundsAllocator.CanAllocate(tbCount))
        {
            throw new InvalidOperationException(
                $"TileBoundsBuffer capacity exceeded (highWater={tileBoundsAllocator.HighWaterMark}, requested={tbCount}, max={options.MaxTileBounds}).");
        }

        if (enableStreaming)
        {
            EnsureStreamingInfrastructure();
        }

        var cOff = clusterAllocator.Allocate(cCount);
        var pOff = pageAllocator.Allocate(pCount);
        var gwOff = groupWordAllocator.Allocate(gwCount);
        var tbOff = tileBoundsAllocator.Allocate(tbCount);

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
        if (cCount > 0u)
        {
            dirtyClusterRanges.Add((cOff, cCount));
        }
        if (tbCount > 0u)
        {
            dirtyTileBoundsRanges.Add((tbOff, tbCount));
        }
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
        int idx;
        uint generation;
        if (freeAssetSlots.Count > 0)
        {
            idx = freeAssetSlots.Pop();
            generation = assets[idx].Generation;
        }
        else
        {
            idx = assets.Count;
            generation = 1u;
        }

        var record = new RegisteredAsset
        {
            Index = idx,
            Generation = generation,
            IsRegistered = true,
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
            StreamingEnabled = enableStreaming,
        };
        if (idx < assets.Count)
        {
            assets[idx] = record;
        }
        else
        {
            assets.Add(record);
        }

        var handle = new ClusterAssetHandle(idx, record.Generation);
        if (enableStreaming)
        {
            hasStreamingAssets = true;
            for (var p = 0; p < asset.PinnedPageCount; p++)
            {
                QueuePageUpload(handle, (ushort)p, pinned: true);
            }
        }

        return handle;
    }

    public void UnregisterAsset(ClusterAssetHandle handle)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var rec = ValidateAssetHandle(handle);

        var oldGen = rec.Generation;
        rec.Generation = oldGen + 1u == 0u ? 1u : oldGen + 1u;
        rec.IsRegistered = false;
        rec.Asset = null!;
        rec.GroupBitsetDirty = false;
        rec.StreamingEnabled = false;
        rec.HasInstanceTransform = false;
        rec.HasSlotBoundsModel = false;

        pagePool!.ReleaseAssetPages(handle.Index);
        streamer?.PurgeAsset(handle.Index, oldGen);

        clusterAllocator.Free(rec.ClusterOffset, rec.ClusterCount);
        pageAllocator.Free(rec.PageOffset, rec.PageCount);
        groupWordAllocator.Free(rec.GroupWordOffset, rec.GroupWordCount);
        tileBoundsAllocator.Free(rec.TileBoundsOffset, rec.TileBoundsCount);

        RemoveRangeFromDirtyList(dirtyClusterRanges, rec.ClusterOffset, rec.ClusterCount);
        RemoveRangeFromDirtyList(dirtyTileBoundsRanges, rec.TileBoundsOffset, rec.TileBoundsCount);

        if (rec.PageCount > 0u)
        {
            Array.Fill(pageResidentCpu, ClusterLodConstants.InvalidIndex, (int)rec.PageOffset, (int)rec.PageCount);
            pageTableDirty = true;
        }
        if (rec.GroupWordCount > 0u)
        {
            Array.Clear(groupBitsetCpu, (int)rec.GroupWordOffset, (int)rec.GroupWordCount);
            groupBitsetDirty = true;
        }

        for (var i = pendingPages.Count - 1; i >= 0; i--)
        {
            var req = pendingPages[i];
            if (req.Handle.Index == handle.Index && req.Handle.Generation == oldGen)
            {
                pendingPageSet.Remove((req.Handle.Index, req.Handle.Generation, req.PageId));
                pendingPages.RemoveAt(i);
            }
        }

        for (var i = deferredUploads.Count - 1; i >= 0; i--)
        {
            var cp = deferredUploads[i];
            if (cp.AssetIndex == handle.Index && cp.Generation == oldGen)
            {
                deferredUploadSet.Remove((cp.AssetIndex, cp.Generation, cp.PageId));
                deferredUploads.RemoveAt(i);
            }
        }

        freeAssetSlots.Push(handle.Index);

        hasStreamingAssets = false;
        for (var i = 0; i < assets.Count; i++)
        {
            if (assets[i].IsRegistered && assets[i].StreamingEnabled)
            {
                hasStreamingAssets = true;
                break;
            }
        }

        if (!hasStreamingAssets && streamer is not null)
        {
            streamer.DiscardCompleted();
        }
    }

    public void ResetAssets()
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        freeAssetSlots.Clear();
        for (var i = assets.Count - 1; i >= 0; i--)
        {
            var rec = assets[i];
            if (rec.IsRegistered)
            {
                var oldGen = rec.Generation;
                rec.Generation = oldGen + 1u == 0u ? 1u : oldGen + 1u;
                rec.IsRegistered = false;
                rec.Asset = null!;
                rec.GroupBitsetDirty = false;
                rec.StreamingEnabled = false;
                rec.HasInstanceTransform = false;
                rec.HasSlotBoundsModel = false;
                pagePool!.ReleaseAssetPages(rec.Index);
                streamer?.PurgeAsset(rec.Index, oldGen);
            }
            freeAssetSlots.Push(i);
        }

        pendingPages.Clear();
        pendingPageSet.Clear();
        deferredUploads.Clear();
        deferredUploadSet.Clear();
        streamer?.DiscardCompleted();
        Array.Clear(feedbackSlotHasCopy);
        Array.Clear(candidateCounterSlotHasCopy, 0, candidateCounterSlotHasCopy.Length);
        candidateOverflowCount = 0;

        clusterAllocator.Reset();
        pageAllocator.Reset();
        groupWordAllocator.Reset();
        tileBoundsAllocator.Reset();
        dirtyClusterRanges.Clear();
        dirtyTileBoundsRanges.Clear();
        Array.Fill(pageResidentCpu, ClusterLodConstants.InvalidIndex);
        Array.Clear(groupBitsetCpu);
        pageTableDirty = false;
        groupBitsetDirty = false;
        hasStreamingAssets = false;
    }

    private static void RemoveRangeFromDirtyList(List<(uint Offset, uint Count)> ranges, uint freedOffset, uint freedCount)
    {
        if (freedCount == 0u || ranges.Count == 0)
        {
            return;
        }

        var freedEnd = (ulong)freedOffset + freedCount;
        for (var i = ranges.Count - 1; i >= 0; i--)
        {
            var r = ranges[i];
            var rEnd = (ulong)r.Offset + r.Count;
            if (r.Offset >= freedOffset && rEnd <= freedEnd)
            {
                ranges.RemoveAt(i);
            }
        }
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
        evictionCount++;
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

        if (feedbackSlotHasCopy[frameSlot])
        {
            if (hasStreamingAssets)
            {
                var rb = feedbackReadbackBuffers[frameSlot]!;
                var fbBytes = rb.Map<byte>(0, (int)feedbackByteCount);
                try
                {
                    var fbWords = MemoryMarshal.Cast<byte, uint>(fbBytes);
                    var usedPageWords = fbWords.Slice(0, (int)feedbackGroupWordOffset);
                    var requestedGroupWords = fbWords.Slice((int)feedbackGroupWordOffset, (int)feedbackGroupWordCount);
                    ProcessFeedbackReadback(usedPageWords, requestedGroupWords);
                }
                finally
                {
                    rb.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
                    feedbackSlotHasCopy[frameSlot] = false;
                }
            }
            else
            {
                feedbackSlotHasCopy[frameSlot] = false;
            }
        }

        if (candidateCounterSlotHasCopy[frameSlot])
        {
            var ccRb = candidateCounterReadbackBuffers[frameSlot]!;
            var ccMapped = ccRb.Map<uint>(0, 1);
            try
            {
                var count = ccMapped[0];
                if (count > options.MaxCandidates)
                {
                    candidateOverflowCount += count - options.MaxCandidates;
                }
            }
            finally
            {
                ccRb.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
                candidateCounterSlotHasCopy[frameSlot] = false;
            }
        }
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
        if (frameSlot != pagePool!.ActiveFrameSlot)
        {
            throw new InvalidOperationException(
                $"ClusterLodPass.RecordFrame frameSlot ({frameSlot}) does not match active BeginFrame slot ({pagePool.ActiveFrameSlot}).");
        }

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

        // Step 2: Update per-asset nearest instance transforms, flush pending/streamed pages & metadata.
        UpdateAssetInstanceTransforms(instances, frameParams.CameraPos);
        FlushPendingPagesAndMetadata(cmd, frameSlot, frameParams.CameraPos);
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

        // Step 3: Mode 0 counter + feedback reset (sync prior UAV reads across consecutive RecordFrame calls).
        phase1Counter!.Transition(cmd, ResourceStates.UnorderedAccess);
        phase2Counter!.Transition(cmd, ResourceStates.UnorderedAccess);
        candidateCounter!.Transition(cmd, ResourceStates.UnorderedAccess);
        candidateList!.Transition(cmd, ResourceStates.UnorderedAccess);
        if (hasStreamingAssets)
        {
            feedbackBuffer!.Transition(cmd, ResourceStates.UnorderedAccess);
            cmd.ResourceBarrier(
            [
                ResourceBarrier.BarrierUnorderedAccessView(phase1Counter.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(phase2Counter.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(candidateCounter.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(candidateList.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(feedbackBuffer.Resource),
            ]);
        }
        else
        {
            cmd.ResourceBarrier(
            [
                ResourceBarrier.BarrierUnorderedAccessView(phase1Counter.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(phase2Counter.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(candidateCounter.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(candidateList.Resource),
            ]);
        }

        bindless.Bind(cmd);
        cmd.SetComputeRootSignature(bindless.RootSignature);
        cmd.SetPipelineState(cullPso!);

        var resetRc = BuildCullRootConstants(mode: 0u, frameSlot, frameCameraSrv, BindlessSrv.Invalid, enableFeedback: hasStreamingAssets);
        cmd.SetComputeRoot32BitConstants(0, 18, &resetRc, 0);
        var mode0Groups = hasStreamingAssets
            ? Math.Max(1u, Math.Min(1024u, (feedbackTotalWords + 63u) / 64u))
            : 1u;
        cmd.Dispatch(mode0Groups, 1u, 1u);

        if (hasStreamingAssets)
        {
            cmd.ResourceBarrier(
            [
                ResourceBarrier.BarrierUnorderedAccessView(phase1Counter.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(phase2Counter.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(candidateCounter.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(feedbackBuffer!.Resource),
            ]);
        }
        else
        {
            cmd.ResourceBarrier(
            [
                ResourceBarrier.BarrierUnorderedAccessView(phase1Counter.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(phase2Counter.Resource),
                ResourceBarrier.BarrierUnorderedAccessView(candidateCounter.Resource),
            ]);
        }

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
                usePrevHiZ ? hiZ.PrevHiZSrv : BindlessSrv.Invalid,
                enableFeedback: hasStreamingAssets);
            cmd.SetComputeRoot32BitConstants(0, 18, &p1Rc, 0);
            cmd.Dispatch((maxClustersInFrame + 63u) / 64u, (uint)instances.Length, 1u);
        }

        if (hasStreamingAssets)
        {
            feedbackBuffer!.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(
                feedbackReadbackBuffers[frameSlot]!,
                0ul,
                feedbackBuffer.Resource,
                0ul,
                feedbackByteCount);
            feedbackSlotHasCopy[frameSlot] = true;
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

            var argsRc = BuildCullRootConstants(mode: 2u, frameSlot, frameCameraSrv, BindlessSrv.Invalid, enableFeedback: false);
            cmd.SetComputeRoot32BitConstants(0, 18, &argsRc, 0);
            cmd.Dispatch(1u, 1u, 1u);

            phase2DispatchArgs.Transition(cmd, ResourceStates.IndirectArgument);
            phase2VisibleBuffer!.Transition(cmd, ResourceStates.UnorderedAccess);
            phase2Counter.Transition(cmd, ResourceStates.UnorderedAccess);

            var p2Rc = BuildCullRootConstants(mode: 3u, frameSlot, frameCameraSrv, hiZ.CurrHiZSrv, enableFeedback: false);
            cmd.SetComputeRoot32BitConstants(0, 18, &p2Rc, 0);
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

            candidateCounter.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(
                candidateCounterReadbackBuffers[frameSlot]!,
                0ul,
                candidateCounter.Resource,
                0ul,
                sizeof(uint));
            candidateCounterSlotHasCopy[frameSlot] = true;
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
        lastCameraPos = frameParams.CameraPos;
        hasLastCameraPos = true;
    }

    private void EnsureStreamingInfrastructure()
    {
        if (feedbackBuffer is null)
        {
            (feedbackBuffer, _, feedbackUav) = CreateUavSrvBuffer(
                feedbackTotalWords,
                sizeof(uint),
                "Fensalir.ClusterFeedback",
                allocateSrv: false);
        }

        for (var i = 0; i < frameCount; i++)
        {
            if (feedbackReadbackBuffers[i] is null)
            {
                var rb = device.CreateCommittedResource(
                    HeapType.Readback,
                    ResourceDescription.Buffer(feedbackByteCount),
                    ResourceStates.CopyDest);
                rb.Name = $"Fensalir.ClusterFeedbackReadback[{i}]";
                feedbackReadbackBuffers[i] = rb;
            }
        }

        streamer ??= new ClusterPageStreamer();
    }

    private void EnsureScratchCapacity(int pageCount, int pageBitsetWordCount)
    {
        if (pageMaskScratch.Length < pageBitsetWordCount)
        {
            pageMaskScratch = new uint[pageBitsetWordCount];
        }
        if (expandedMaskScratch.Length < pageBitsetWordCount)
        {
            expandedMaskScratch = new uint[pageBitsetWordCount];
        }
        if (pageBoolScratch.Length < pageCount)
        {
            pageBoolScratch = new bool[pageCount];
        }
    }

    private void UpdateAssetInstanceTransforms(ReadOnlySpan<ClusterInstanceDesc> instances, Vector3 camPosWorld)
    {
        for (var i = 0; i < assets.Count; i++)
        {
            assets[i].HasInstanceTransform = false;
        }

        var camFinite = IsFiniteVector3(camPosWorld);
        for (var i = 0; i < instances.Length; i++)
        {
            ref readonly var desc = ref instances[i];
            var rec = ValidateAssetHandle(desc.Asset);
            var model = desc.Model;
            if (!IsFiniteMatrix(in model))
            {
                continue;
            }
            var localCenter = (rec.Asset.Header.BoundsMin + rec.Asset.Header.BoundsMax) * 0.5f;
            var worldCenter = Vector3.Transform(localCenter, desc.Model);
            var rawDistSq = camFinite ? Vector3.DistanceSquared(worldCenter, camPosWorld) : float.MaxValue;
            var distSq = float.IsFinite(rawDistSq) ? rawDistSq : float.MaxValue;
            if (!rec.HasInstanceTransform || distSq < rec.NearestInstanceDistSq)
            {
                rec.HasInstanceTransform = true;
                rec.NearestInstanceDistSq = distSq;
                rec.NearestModel = desc.Model;
                rec.NearestMaxScale = ClusterPageCachePolicy.GetMaxRowScale(desc.Model);
            }
        }

        if (!hasStreamingAssets)
        {
            return;
        }

        for (var i = 0; i < assets.Count; i++)
        {
            var rec = assets[i];
            if (!rec.IsRegistered || !rec.StreamingEnabled || !rec.HasInstanceTransform)
            {
                continue;
            }
            if (rec.HasSlotBoundsModel && rec.NearestModel == rec.PrevUpdatedSlotModel)
            {
                continue;
            }

            rec.PrevUpdatedSlotModel = rec.NearestModel;
            rec.HasSlotBoundsModel = true;

            var pageBounds = rec.Asset.PageBounds;
            for (var p = 0; p < (int)rec.PageCount; p++)
            {
                var slot = pageResidentCpu[rec.PageOffset + (uint)p];
                if (slot == ClusterLodConstants.InvalidIndex)
                {
                    continue;
                }
                ClusterPageCachePolicy.TransformPageBounds(
                    in pageBounds[p],
                    in rec.NearestModel,
                    rec.NearestMaxScale,
                    out var wCenter,
                    out var wRadius);
                pagePool!.UpdateSlotBounds(slot, wCenter, wRadius);
            }
        }
    }

    private void ProcessFeedbackReadback(ReadOnlySpan<uint> usedPageWords, ReadOnlySpan<uint> requestedGroupWords)
    {
        ulong feedbackFrame = frameNumber > 1 ? frameNumber - 1 : 0;
        var channelFull = false;
        for (var i = 0; i < assets.Count; i++)
        {
            var rec = assets[i];
            if (!rec.IsRegistered || !rec.StreamingEnabled)
            {
                continue;
            }

            var pageWordCount = rec.Asset.PageBitsetWordCount;
            var pageCount = (int)rec.PageCount;
            EnsureScratchCapacity(pageCount, pageWordCount);

            var pageMask = pageMaskScratch.AsSpan(0, pageWordCount);
            var expandedMask = expandedMaskScratch.AsSpan(0, pageWordCount);
            CopyBitRange(usedPageWords, rec.PageOffset, rec.PageCount, pageMask);
            rec.Asset.ExpandUsedPagesWithAncestors(pageMask, expandedMask);

            for (var w = 0; w < pageWordCount; w++)
            {
                var bits = expandedMask[w];
                while (bits != 0u)
                {
                    var bit = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1u;
                    var p = (w << 5) | bit;
                    if (p >= pageCount)
                    {
                        break;
                    }
                    var slot = pageResidentCpu[rec.PageOffset + (uint)p];
                    if (slot != ClusterLodConstants.InvalidIndex)
                    {
                        pagePool!.TouchSlot(slot, feedbackFrame);
                    }
                }
            }

            if (channelFull)
            {
                continue;
            }

            var pageBool = pageBoolScratch.AsSpan(0, pageCount);
            for (var p = 0; p < pageCount; p++)
            {
                pageBool[p] = pageResidentCpu[rec.PageOffset + (uint)p] != ClusterLodConstants.InvalidIndex;
            }

            var reqGroupSlice = requestedGroupWords.Slice((int)rec.GroupWordOffset, (int)rec.GroupWordCount);
            rec.Asset.CollectMissingPagesForRequestedGroups(reqGroupSlice, pageBool, missingPagesScratch);

            if (missingPagesScratch.Count == 0)
            {
                continue;
            }

            if (hasLastCameraPos)
            {
                var camLocal = rec.HasInstanceTransform && Matrix4x4.Invert(rec.NearestModel, out var invModel)
                    ? Vector3.Transform(lastCameraPos, invModel)
                    : lastCameraPos;
                ClusterPageCachePolicy.SortPagesByCameraDistance(missingPagesScratch, rec.Asset.PageBounds, camLocal);
            }

            for (var mi = 0; mi < missingPagesScratch.Count; mi++)
            {
                var pid = missingPagesScratch[mi];
                var key = (rec.Index, rec.Generation, pid);
                if (pendingPageSet.Contains(key) || deferredUploadSet.Contains(key))
                {
                    continue;
                }
                if (streamer!.TryEnqueue(new PageIoRequest(rec.Index, rec.Generation, pid, rec.Asset)) == EnqueueResult.ChannelFull)
                {
                    channelFull = true;
                    break;
                }
            }
        }
    }

    private static void CopyBitRange(ReadOnlySpan<uint> srcBits, uint bitOffset, uint bitCount, Span<uint> dstBits)
    {
        dstBits.Clear();
        if (bitCount == 0u)
        {
            return;
        }

        var wordOffset = (int)(bitOffset >> 5);
        var shift = (int)(bitOffset & 31u);
        var dstWords = (int)((bitCount + 31u) >> 5);

        for (var w = 0; w < dstWords; w++)
        {
            var sIdx = wordOffset + w;
            if ((uint)sIdx >= (uint)srcBits.Length)
            {
                break;
            }

            var val = srcBits[sIdx] >> shift;
            if (shift != 0 && (uint)(sIdx + 1) < (uint)srcBits.Length)
            {
                val |= srcBits[sIdx + 1] << (32 - shift);
            }

            dstBits[w] = val;
        }

        var remBits = (int)(bitCount & 31u);
        if (remBits != 0)
        {
            dstBits[dstWords - 1] &= (1u << remBits) - 1u;
        }
    }

    private void FlushPendingPagesAndMetadata(ID3D12GraphicsCommandList cmd, int frameSlot, Vector3 camPosWorld)
    {
        if (pendingPages.Count > 0)
        {
            var remaining = new List<PendingPageRequest>();
            for (var i = 0; i < pendingPages.Count; i++)
            {
                var req = pendingPages[i];
                if (!req.Handle.IsValid || req.Handle.Index >= assets.Count)
                {
                    continue;
                }
                var rec = assets[req.Handle.Index];
                if (!rec.IsRegistered || rec.Generation != req.Handle.Generation)
                {
                    continue;
                }

                if (!req.Pinned && rec.StreamingEnabled)
                {
                    EnsureStreamingInfrastructure();
                    var enq = streamer!.TryEnqueue(new PageIoRequest(rec.Index, rec.Generation, req.PageId, rec.Asset));
                    if (enq == EnqueueResult.ChannelFull)
                    {
                        remaining.Add(req);
                    }
                    continue;
                }

                ReadOnlySpan<byte> rawSpan;
                byte[]? ownedBytes = req.CachedBytes;
                if (ownedBytes is not null)
                {
                    rawSpan = ownedBytes;
                }
                else if (req.PageId < rec.Asset.PinnedPageCount)
                {
                    rawSpan = rec.Asset.GetPinnedPageBytes(req.PageId);
                }
                else
                {
                    try
                    {
                        ownedBytes = rec.Asset.ReadPage(req.PageId);
                        rawSpan = ownedBytes;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
                    {
                        failedPageReadCount++;
                        continue;
                    }
                }

                ref readonly var localBounds = ref rec.Asset.GetPageBounds(req.PageId);
                var model = rec.HasInstanceTransform ? rec.NearestModel : Matrix4x4.Identity;
                var maxScale = rec.HasInstanceTransform ? rec.NearestMaxScale : 1f;
                ClusterPageCachePolicy.TransformPageBounds(in localBounds, in model, maxScale, out var wCenter, out var wRadius);

                var wasAlreadyResident = pagePool!.IsPageResident(req.Handle.Index, req.PageId);
                if (pagePool.TryAllocateAndStagePage(req.Handle.Index, req.PageId, rawSpan, req.Pinned, wCenter, wRadius, out var slot))
                {
                    pagePool.TouchSlot(slot, frameNumber);
                    pageResidentCpu[rec.PageOffset + req.PageId] = slot;
                    pageTableDirty = true;
                    rec.GroupBitsetDirty = true;
                    if (!wasAlreadyResident)
                    {
                        uploadedPagesTotal++;
                    }
                }
                else if (pagePool.FreeSlotCount == 0)
                {
                    var remainingPendingNeed = pendingPages.Count - i;
                    var pendingCap = Math.Max(1, Math.Min(options.MaxUploadsPerFrame, remainingPendingNeed));
                    if (pagePool.PendingReclaimSlotCount < pendingCap)
                    {
                        var wDist = MathF.Max(0f, Vector3.Distance(camPosWorld, wCenter) - wRadius);
                        if (pagePool.TryEvictBestCandidate(
                                frameNumber,
                                options.EvictionGraceFrames,
                                hasCamera: true,
                                camPosWorld,
                                wDist,
                                out var evictedAssetId,
                                out var evictedPageId))
                        {
                            var evictedRec = assets[evictedAssetId];
                            pageResidentCpu[evictedRec.PageOffset + evictedPageId] = ClusterLodConstants.InvalidIndex;
                            pageTableDirty = true;
                            evictedRec.GroupBitsetDirty = true;
                            evictionCount++;
                            remaining.Add(req with { CachedBytes = ownedBytes });
                        }
                        else if (pagePool.PendingReclaimSlotCount > 0 || pagePool.DynamicSlotCount > 0)
                        {
                            remaining.Add(req with { CachedBytes = ownedBytes });
                        }
                        else
                        {
                            failedPageReadCount++;
                        }
                    }
                    else
                    {
                        remaining.Add(req with { CachedBytes = ownedBytes });
                    }
                }
                else
                {
                    remaining.Add(req with { CachedBytes = ownedBytes });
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

        if (hasStreamingAssets)
        {
            DrainAndUploadStreamedPages(camPosWorld);
        }

        for (var i = 0; i < assets.Count; i++)
        {
            var rec = assets[i];
            if (!rec.IsRegistered || !rec.GroupBitsetDirty)
            {
                continue;
            }

            var pageCount = (int)rec.PageCount;
            EnsureScratchCapacity(pageCount, rec.Asset.PageBitsetWordCount);
            var pageBool = pageBoolScratch.AsSpan(0, pageCount);
            for (var p = 0; p < pageCount; p++)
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

        if (dirtyClusterRanges.Count > 0)
        {
            var stride = (ulong)Unsafe.SizeOf<GpuClodCluster>();
            for (var i = 0; i < dirtyClusterRanges.Count; i++)
            {
                var (offset, count) = dirtyClusterRanges[i];
                if (count == 0u)
                {
                    continue;
                }
                var slice = clusterDescCpu.AsSpan((int)offset, (int)count);
                StageAndCopyMetadata(
                    cmd,
                    frameSlot,
                    ring,
                    clusterDescBuffer!,
                    checked((ulong)offset * stride),
                    slice);
                anyMetaCopies = true;
            }
            dirtyClusterRanges.Clear();
        }

        if (dirtyTileBoundsRanges.Count > 0)
        {
            var stride = (ulong)Unsafe.SizeOf<ClodTileBoundsGpu>();
            for (var i = 0; i < dirtyTileBoundsRanges.Count; i++)
            {
                var (offset, count) = dirtyTileBoundsRanges[i];
                if (count == 0u)
                {
                    continue;
                }
                var slice = tileBoundsCpu.AsSpan((int)offset, (int)count);
                StageAndCopyMetadata(
                    cmd,
                    frameSlot,
                    ring,
                    tileBoundsBuffer!,
                    checked((ulong)offset * stride),
                    slice);
                anyMetaCopies = true;
            }
            dirtyTileBoundsRanges.Clear();
        }

        if (pageTableDirty)
        {
            if (pageAllocator.HighWaterMark > 0u)
            {
                var slice = pageResidentCpu.AsSpan(0, (int)pageAllocator.HighWaterMark);
                StageAndCopyMetadata(cmd, frameSlot, ring, pageResidentTable!, 0ul, slice);
                anyMetaCopies = true;
            }
            pageTableDirty = false;
        }

        if (groupBitsetDirty)
        {
            if (groupWordAllocator.HighWaterMark > 0u)
            {
                var slice = groupBitsetCpu.AsSpan(0, (int)groupWordAllocator.HighWaterMark);
                StageAndCopyMetadata(cmd, frameSlot, ring, groupResidentBitset!, 0ul, slice);
                anyMetaCopies = true;
            }
            groupBitsetDirty = false;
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

    private void DrainAndUploadStreamedPages(Vector3 camPosWorld)
    {
        if (streamer is null)
        {
            return;
        }

        streamer.DrainCompleted(drainScratch);
        for (var i = 0; i < drainScratch.Count; i++)
        {
            var cp = drainScratch[i];
            if ((uint)cp.AssetIndex >= (uint)assets.Count)
            {
                continue;
            }
            var rec = assets[cp.AssetIndex];
            if (!rec.IsRegistered || rec.Generation != cp.Generation || !rec.StreamingEnabled || cp.PageId >= rec.PageCount)
            {
                continue;
            }
            if (pageResidentCpu[rec.PageOffset + cp.PageId] != ClusterLodConstants.InvalidIndex)
            {
                continue;
            }
            var key = (cp.AssetIndex, cp.Generation, cp.PageId);
            if (pendingPageSet.Contains(key))
            {
                continue;
            }
            if (deferredUploadSet.Add(key))
            {
                deferredUploads.Add(cp);
            }
        }
        drainScratch.Clear();

        if (deferredUploads.Count == 0)
        {
            return;
        }

        sortedDeferredScratch.Clear();
        for (var i = 0; i < deferredUploads.Count; i++)
        {
            var cp = deferredUploads[i];
            var rec = assets[cp.AssetIndex];
            if (!rec.IsRegistered ||
                rec.Generation != cp.Generation ||
                !rec.StreamingEnabled ||
                pageResidentCpu[rec.PageOffset + cp.PageId] != ClusterLodConstants.InvalidIndex)
            {
                deferredUploadSet.Remove((cp.AssetIndex, cp.Generation, cp.PageId));
                continue;
            }

            ref readonly var localBounds = ref rec.Asset.GetPageBounds(cp.PageId);
            var model = rec.HasInstanceTransform ? rec.NearestModel : Matrix4x4.Identity;
            var maxScale = rec.HasInstanceTransform ? rec.NearestMaxScale : 1f;
            ClusterPageCachePolicy.TransformPageBounds(in localBounds, in model, maxScale, out var wCenter, out var wRadius);
            var wDist = MathF.Max(0f, Vector3.Distance(camPosWorld, wCenter) - wRadius);
            sortedDeferredScratch.Add(new DeferredUploadCandidate(cp, wDist, wCenter, wRadius));
        }

        deferredUploads.Clear();
        if (sortedDeferredScratch.Count == 0)
        {
            return;
        }

        sortedDeferredScratch.Sort(static (a, b) =>
        {
            var cmp = a.WorldDistance.CompareTo(b.WorldDistance);
            if (cmp != 0)
            {
                return cmp;
            }
            cmp = a.Page.AssetIndex.CompareTo(b.Page.AssetIndex);
            return cmp != 0 ? cmp : a.Page.PageId.CompareTo(b.Page.PageId);
        });

        var maxDeferred = Math.Max(options.MaxUploadsPerFrame * 8, 256);
        if (sortedDeferredScratch.Count > maxDeferred)
        {
            for (var d = maxDeferred; d < sortedDeferredScratch.Count; d++)
            {
                var dropped = sortedDeferredScratch[d].Page;
                deferredUploadSet.Remove((dropped.AssetIndex, dropped.Generation, dropped.PageId));
            }
            sortedDeferredScratch.RemoveRange(maxDeferred, sortedDeferredScratch.Count - maxDeferred);
        }

        var uploadsThisFrame = 0;
        var dynamicSlots = pagePool!.DynamicSlotCount;
        var pendingCap = Math.Min(options.MaxUploadsPerFrame, Math.Max(1, dynamicSlots / 2));
        var uploadBudgetExhausted = false;

        for (var i = 0; i < sortedDeferredScratch.Count; i++)
        {
            var item = sortedDeferredScratch[i];
            var cp = item.Page;
            var rec = assets[cp.AssetIndex];
            var key = (cp.AssetIndex, cp.Generation, cp.PageId);

            if (uploadBudgetExhausted)
            {
                deferredUploads.Add(cp);
                continue;
            }

            if (pagePool.FreeSlotCount == 0)
            {
                var remainingDeferred = sortedDeferredScratch.Count - i;
                for (var k = 0; k < remainingDeferred; k++)
                {
                    if (pagePool.PendingReclaimSlotCount >= pendingCap ||
                        pagePool.FreeSlotCount + pagePool.PendingReclaimSlotCount >= remainingDeferred)
                    {
                        break;
                    }

                    if (!pagePool.TryEvictBestCandidate(
                            frameNumber,
                            options.EvictionGraceFrames,
                            hasCamera: true,
                            camPosWorld,
                            sortedDeferredScratch[i + k].WorldDistance,
                            out var evictedAssetId,
                            out var evictedPageId))
                    {
                        break;
                    }

                    var evictedRec = assets[evictedAssetId];
                    pageResidentCpu[evictedRec.PageOffset + evictedPageId] = ClusterLodConstants.InvalidIndex;
                    pageTableDirty = true;
                    evictedRec.GroupBitsetDirty = true;
                    evictionCount++;
                }

                uploadBudgetExhausted = true;
                deferredUploads.Add(cp);
                continue;
            }

            if (!pagePool.TryAllocateAndStagePage(
                    cp.AssetIndex,
                    cp.PageId,
                    cp.Bytes,
                    pinned: false,
                    item.WorldCenter,
                    item.WorldRadius,
                    out var slot))
            {
                uploadBudgetExhausted = true;
                deferredUploads.Add(cp);
                continue;
            }

            pagePool.TouchSlot(slot, frameNumber);
            pageResidentCpu[rec.PageOffset + cp.PageId] = slot;
            pageTableDirty = true;
            rec.GroupBitsetDirty = true;
            uploadedPagesTotal++;
            deferredUploadSet.Remove(key);

            uploadsThisFrame++;
            if (uploadsThisFrame >= options.MaxUploadsPerFrame)
            {
                uploadBudgetExhausted = true;
            }
        }

        sortedDeferredScratch.Clear();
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

        var byteCount = checked(Unsafe.SizeOf<T>() * data.Length);
        var alignedBytes = checked((byteCount + 255) & ~255);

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
        var stride = Unsafe.SizeOf<ClusterInstanceGpu>();
        var byteCount = stride * instances.Length;
        var buf = instanceBuffers[frameSlot]!;
        var mapped = (byte*)buf.Map<byte>(0);
        try
        {
            var dst = new Span<ClusterInstanceGpu>(mapped, instances.Length);
            for (var i = 0; i < instances.Length; i++)
            {
                ref readonly var desc = ref instances[i];
                var rec = ValidateAssetHandle(desc.Asset);
                var rawModel = desc.Model;
                var safeModel = IsFiniteMatrix(in rawModel) ? rawModel : Matrix4x4.Identity;
                var rawPrev = desc.PrevModel ?? safeModel;
                var prevModel = IsFiniteMatrix(in rawPrev) ? rawPrev : safeModel;
                var normalMat = Matrix4x4.Invert(safeModel, out var inv) && IsFiniteMatrix(in inv)
                    ? Matrix4x4.Transpose(inv)
                    : Matrix4x4.Identity;
                var matSrv = desc.MaterialSrvOverride is { IsValid: true } ms
                    ? ms.Index
                    : rec.MaterialSrv;

                dst[i] = new ClusterInstanceGpu
                {
                    Model = safeModel,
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
        }
        finally
        {
            buf.Unmap(0, new Vortice.Direct3D12.Range(0, (nuint)byteCount));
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
        var safeNear = float.IsFinite(frameParams.NearPlaneM) ? MathF.Max(1e-4f, frameParams.NearPlaneM) : 0.1f;
        var safePxPerM = float.IsFinite(frameParams.PxPerMeterAtUnitDist)
            ? MathF.Max(0f, frameParams.PxPerMeterAtUnitDist)
            : 0f;
        var safeMaxErr = float.IsFinite(frameParams.MaxScreenErrorPx)
            ? MathF.Max(0f, frameParams.MaxScreenErrorPx)
            : 1f;

        var safePrevCam = IsFiniteVector3(resolvedPrevCamPos) ? resolvedPrevCamPos : Vector3.Zero;
        var gpuParams = new ClusterCullFrameParamsGpu
        {
            PrevCameraPos = safePrevCam,
            NearPlaneM = safeNear,
            PxPerMeterAtUnitDist = safePxPerM,
            MaxScreenErrorPx = safeMaxErr,
            HiZWidth = hiZ!.HiZWidth,
            HiZHeight = hiZ.HiZHeight,
            HiZMipCount = hiZ.MipCount,
            HasPrevHiZ = usePrevHiZ ? 1u : 0u,
            InstanceCount = instanceCount,
            MaxVisibleClusters = options.MaxVisibleClusters,
            MaxCandidates = options.MaxCandidates,
            TotalPageCount = pageAllocator.HighWaterMark,
            TotalGroupCount = groupWordAllocator.HighWaterMark * 32u,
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
        BindlessSrv hiZSrv,
        bool enableFeedback) => new()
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
            FeedbackUav = enableFeedback && feedbackUav.IsValid ? feedbackUav.Index : BindlessUav.InvalidIndex,
            FeedbackGroupWordOffset = feedbackGroupWordOffset,
            FeedbackGroupWordCount = feedbackGroupWordCount,
        };

    private RegisteredAsset ValidateAssetHandle(ClusterAssetHandle handle)
    {
        if (!handle.IsValid || handle.Index < 0 || handle.Index >= assets.Count)
        {
            throw new ArgumentException($"Invalid ClusterAssetHandle ({handle.Index}, gen {handle.Generation}).", nameof(handle));
        }
        var rec = assets[handle.Index];
        if (!rec.IsRegistered || rec.Generation != handle.Generation)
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

    private static bool IsFiniteVector3(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsFiniteMatrix(in Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
        float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
        float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
        float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        streamer?.Dispose();

        if (feedbackUav.IsValid) { bindless.Retire(feedbackUav); feedbackUav = BindlessUav.Invalid; }
        bindless.RetireResource(feedbackBuffer);
        feedbackBuffer = null;
        if (feedbackReadbackBuffers is not null)
        {
            for (var i = 0; i < feedbackReadbackBuffers.Length; i++)
            {
                bindless.RetireResource(feedbackReadbackBuffers[i]);
                feedbackReadbackBuffers[i] = null;
            }
        }

        if (phase2DispatchArgsUav.IsValid) bindless.Retire(phase2DispatchArgsUav);
        bindless.RetireResource(phase2DispatchArgs);

        if (candidateCounterUav.IsValid) bindless.Retire(candidateCounterUav);
        bindless.RetireResource(candidateCounter);

        if (candidateListUav.IsValid) bindless.Retire(candidateListUav);
        bindless.RetireResource(candidateList);

        if (phase2CounterUav.IsValid) bindless.Retire(phase2CounterUav);
        if (phase2CounterSrv.IsValid) bindless.Retire(phase2CounterSrv);
        bindless.RetireResource(phase2Counter);

        if (phase2VisibleUav.IsValid) bindless.Retire(phase2VisibleUav);
        if (phase2VisibleSrv.IsValid) bindless.Retire(phase2VisibleSrv);
        bindless.RetireResource(phase2VisibleBuffer);

        if (phase1CounterUav.IsValid) bindless.Retire(phase1CounterUav);
        if (phase1CounterSrv.IsValid) bindless.Retire(phase1CounterSrv);
        bindless.RetireResource(phase1Counter);

        if (phase1VisibleUav.IsValid) bindless.Retire(phase1VisibleUav);
        if (phase1VisibleSrv.IsValid) bindless.Retire(phase1VisibleSrv);
        bindless.RetireResource(phase1VisibleBuffer);

        for (var i = 0; i < frameCount; i++)
        {
            var transients = transientUploads[i];
            if (transients is not null)
            {
                for (var t = 0; t < transients.Count; t++)
                {
                    bindless.RetireResource(transients[t]);
                }
                transients.Clear();
            }
            bindless.RetireResource(metadataUploadRings[i]);
            bindless.RetireResource(candidateCounterReadbackBuffers[i]);
            if (cullParamsSrvs[i].IsValid) { bindless.Retire(cullParamsSrvs[i]); cullParamsSrvs[i] = BindlessSrv.Invalid; }
            bindless.RetireResource(cullParamsBuffers[i]);
            cullParamsBuffers[i] = null;
            if (instanceSrvs[i].IsValid) { bindless.Retire(instanceSrvs[i]); instanceSrvs[i] = BindlessSrv.Invalid; }
            bindless.RetireResource(instanceBuffers[i]);
            instanceBuffers[i] = null;
        }

        if (groupResidentSrv.IsValid) bindless.Retire(groupResidentSrv);
        bindless.RetireResource(groupResidentBitset);

        if (pageResidentSrv.IsValid) bindless.Retire(pageResidentSrv);
        bindless.RetireResource(pageResidentTable);

        if (tileBoundsSrv.IsValid) bindless.Retire(tileBoundsSrv);
        bindless.RetireResource(tileBoundsBuffer);

        if (clusterDescSrv.IsValid) bindless.Retire(clusterDescSrv);
        bindless.RetireResource(clusterDescBuffer);

        if (linearClampSampler.IsValid) { bindless.Retire(linearClampSampler); linearClampSampler = BindlessSampler.Invalid; }
        if (anisoWrapSampler.IsValid) { bindless.Retire(anisoWrapSampler); anisoWrapSampler = BindlessSampler.Invalid; }

        bindless.RetireResource(dispatchCommandSignature);
        bindless.RetireResource(cullPso);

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
        public uint FeedbackUav;
        public uint FeedbackGroupWordOffset;
        public uint FeedbackGroupWordCount;
    }
}
