using System.Numerics;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// GPU-resident 64 KiB page pool (<see cref="ByteAddressBuffer"/>) with per-frame upload rings,
/// O(1) free-stack slot allocation, pinned root protection, and grace-frame eviction.
/// </summary>
public sealed unsafe class ClusterPagePool : IDisposable
{
    public const long MaxPoolBytes = 512L * 1024L * 1024L;
    public const int DefaultUploadRingBytes = 8 * 1024 * 1024;

    private readonly record struct PendingCopy(uint Slot, int UploadOffsetBytes, int ByteCount);

    private readonly BindlessHeap bindless;
    private readonly D3D12TrackedResource poolBuffer;
    private readonly BindlessSrv poolSrv;
    private readonly D3D12UploadRing[] uploadRings;
    private readonly List<PendingCopy>[] pendingCopies;
    private readonly List<uint>[] pendingReclaims;
    private readonly ClusterCacheSlotState[] slots;
    private readonly Stack<uint> freeSlots;
    private readonly Dictionary<(int AssetId, ushort PageId), uint> residentLookup = new();
    private readonly int frameCount;
    private int activeFrameSlot;
    private ulong currentFrame;
    private bool disposed;

    public ClusterPagePool(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        int frameCount = FrameRing.DefaultFrameCount,
        ClusterPagePoolOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }

        options ??= new ClusterPagePoolOptions();
        var poolBytes = options.PoolBytes;
        if (poolBytes <= 0 || (poolBytes % ClusterLodConstants.ClodPageBytes) != 0 || poolBytes > MaxPoolBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                poolBytes,
                $"PoolBytes must be a positive multiple of {ClusterLodConstants.ClodPageBytes} and <= {MaxPoolBytes}.");
        }

        var uploadRingBytes = options.UploadRingBytes ?? (int)Math.Min(poolBytes, DefaultUploadRingBytes);
        if (uploadRingBytes < ClusterLodConstants.ClodPageBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                uploadRingBytes,
                $"UploadRingBytes must be >= {ClusterLodConstants.ClodPageBytes}.");
        }

        this.frameCount = frameCount;
        SlotCount = (int)(poolBytes / ClusterLodConstants.ClodPageBytes);
        slots = new ClusterCacheSlotState[SlotCount];
        freeSlots = new Stack<uint>(SlotCount);
        for (var i = SlotCount - 1; i >= 0; i--)
        {
            freeSlots.Push((uint)i);
        }

        uploadRings = new D3D12UploadRing[frameCount];
        pendingCopies = new List<PendingCopy>[frameCount];
        pendingReclaims = new List<uint>[frameCount];
        poolSrv = BindlessSrv.Invalid;

        try
        {
            var device = fensalirDevice.Device;
            var res = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer((ulong)poolBytes),
                ResourceStates.Common);
            poolBuffer = new D3D12TrackedResource(res, ResourceStates.Common, "Fensalir.ClusterPagePool");

            poolSrv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
            {
                Format = Format.R32_Typeless,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = (uint)(poolBytes / 4L),
                    Flags = BufferShaderResourceViewFlags.Raw,
                },
            });

            for (var i = 0; i < frameCount; i++)
            {
                uploadRings[i] = new D3D12UploadRing(device, uploadRingBytes, $"Fensalir.ClusterPagePoolUpload[{i}]");
                pendingCopies[i] = [];
                pendingReclaims[i] = [];
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public D3D12TrackedResource PoolBuffer => poolBuffer;
    public BindlessSrv PoolSrv => poolSrv;
    public int SlotCount { get; }
    public int OccupiedSlotCount { get; private set; }
    public int PinnedSlotCount { get; private set; }
    public int PendingReclaimSlotCount { get; private set; }
    public int FreeSlotCount => freeSlots.Count;
    public int DynamicSlotCount => SlotCount - PinnedSlotCount;
    public int ActiveFrameSlot => activeFrameSlot;
    public bool HasBegunFrame { get; private set; }
    public ulong CurrentFrame => currentFrame;

    /// <summary>
    /// Reclaims fenced-out quarantined slots for <paramref name="frameSlot"/> and resets its upload ring.
    /// Grace-frame eviction (<see cref="TryEvict"/>) tracks the upload/touch frame counter.
    /// </summary>
    public void BeginFrame(int frameSlot, ulong? frameNumberOverride = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlot, frameCount);

        activeFrameSlot = frameSlot;
        HasBegunFrame = true;
        currentFrame = frameNumberOverride ?? (currentFrame + 1ul);

        var reclaim = pendingReclaims[frameSlot];
        for (var i = 0; i < reclaim.Count; i++)
        {
            var slot = reclaim[i];
            slots[slot] = default;
            freeSlots.Push(slot);
        }
        PendingReclaimSlotCount -= reclaim.Count;
        reclaim.Clear();

        uploadRings[frameSlot].Reset();
        pendingCopies[frameSlot].Clear();
    }

    public bool IsPageResident(int assetId, ushort pageId)
        => residentLookup.ContainsKey((assetId, pageId));

    public bool TryGetSlot(int assetId, ushort pageId, out uint slot)
        => residentLookup.TryGetValue((assetId, pageId), out slot);

    public void TouchSlot(uint slot, ulong frame)
    {
        if (slot < (uint)SlotCount && slots[slot].Occupied)
        {
            slots[slot].LastUsedFrame = frame;
        }
    }

    public void UpdateSlotBounds(uint slot, Vector3 worldCenter, float worldRadius)
    {
        if (slot < (uint)SlotCount && slots[slot].Occupied)
        {
            slots[slot].WorldCenter = worldCenter;
            slots[slot].WorldRadius = worldRadius;
        }
    }

    public bool TryAllocateAndStagePage(
        int assetId,
        ushort pageId,
        ReadOnlySpan<byte> rawPage,
        bool pinned,
        out uint slot)
        => TryAllocateAndStagePage(assetId, pageId, rawPage, pinned, default, 0f, out slot);

    public bool TryAllocateAndStagePage(
        int assetId,
        ushort pageId,
        ReadOnlySpan<byte> rawPage,
        bool pinned,
        Vector3 worldCenter,
        float worldRadius,
        out uint slot)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (rawPage.IsEmpty || rawPage.Length > ClusterLodConstants.ClodPageBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rawPage),
                rawPage.Length,
                $"Page payload length must be in [1, {ClusterLodConstants.ClodPageBytes}].");
        }

        var key = (assetId, pageId);
        if (residentLookup.TryGetValue(key, out slot))
        {
            ref var existing = ref slots[slot];
            if (pinned && !existing.Pinned)
            {
                existing.Pinned = true;
                PinnedSlotCount++;
            }
            existing.LastUsedFrame = currentFrame;
            existing.WorldCenter = worldCenter;
            existing.WorldRadius = worldRadius;
            return true;
        }

        if (freeSlots.Count == 0)
        {
            slot = ClusterLodConstants.InvalidIndex;
            return false;
        }

        var ring = uploadRings[activeFrameSlot];
        var alignedBytes = (rawPage.Length + 255) & ~255;
        if (ring.UsedBytes + alignedBytes > ring.CapacityBytes)
        {
            slot = ClusterLodConstants.InvalidIndex;
            return false;
        }

        slot = freeSlots.Pop();
        var alloc = ring.WriteArray(rawPage);
        pendingCopies[activeFrameSlot].Add(new PendingCopy(slot, alloc.OffsetBytes, rawPage.Length));

        slots[slot] = new ClusterCacheSlotState
        {
            AssetId = assetId,
            PageId = pageId,
            Occupied = true,
            Pinned = pinned,
            PendingReclaim = false,
            LastUsedFrame = currentFrame,
            WorldCenter = worldCenter,
            WorldRadius = worldRadius,
        };
        residentLookup[key] = slot;
        OccupiedSlotCount++;
        if (pinned)
        {
            PinnedSlotCount++;
        }

        return true;
    }

    public void FlushUploads(ID3D12GraphicsCommandList cmd, int frameSlot)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlot, frameCount);
        if (HasBegunFrame && frameSlot != activeFrameSlot)
        {
            throw new InvalidOperationException(
                $"ClusterPagePool.FlushUploads frameSlot ({frameSlot}) does not match active BeginFrame slot ({activeFrameSlot}).");
        }

        var copies = pendingCopies[frameSlot];
        if (copies.Count == 0)
        {
            return;
        }

        var ringResource = uploadRings[frameSlot].Resource;
        poolBuffer.Transition(cmd, ResourceStates.CopyDest);

        for (var i = 0; i < copies.Count; i++)
        {
            var copy = copies[i];
            var dstOffset = (ulong)copy.Slot * (ulong)ClusterLodConstants.ClodPageBytes;
            cmd.CopyBufferRegion(
                poolBuffer.Resource,
                dstOffset,
                ringResource,
                (ulong)copy.UploadOffsetBytes,
                (ulong)copy.ByteCount);
        }

        copies.Clear();
        poolBuffer.Transition(cmd, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
    }

    public bool TryEvict(uint slot, ulong currentFrame, int graceFrames)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (slot >= (uint)SlotCount)
        {
            return false;
        }

        ref var entry = ref slots[slot];
        if (!entry.Occupied || entry.Pinned || entry.PendingReclaim)
        {
            return false;
        }

        if (graceFrames > 0 && currentFrame < entry.LastUsedFrame + (ulong)graceFrames)
        {
            return false;
        }

        QuarantineSlot(slot);
        return true;
    }

    public bool TryEvictBestCandidate(
        ulong currentFrame,
        int evictionGraceFrames,
        bool hasCamera,
        Vector3 camPosWorld,
        float requestedPageDistWorld,
        out int evictedAssetId,
        out ushort evictedPageId)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!ClusterPageCachePolicy.SelectEvictionVictim(
                slots,
                currentFrame,
                evictionGraceFrames,
                hasCamera,
                camPosWorld,
                requestedPageDistWorld,
                out var victimSlot))
        {
            evictedAssetId = -1;
            evictedPageId = 0;
            return false;
        }

        ref readonly var entry = ref slots[victimSlot];
        evictedAssetId = entry.AssetId;
        evictedPageId = entry.PageId;
        QuarantineSlot(victimSlot);
        return true;
    }

    public void ReleaseAssetPages(int assetId)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        for (uint i = 0; i < (uint)SlotCount; i++)
        {
            ref var entry = ref slots[i];
            if (!entry.Occupied || entry.AssetId != assetId)
            {
                continue;
            }

            QuarantineSlot(i);
        }
    }

    private void QuarantineSlot(uint slot)
    {
        ref var entry = ref slots[slot];
        residentLookup.Remove((entry.AssetId, entry.PageId));
        if (entry.Pinned)
        {
            PinnedSlotCount--;
        }
        OccupiedSlotCount--;
        entry = new ClusterCacheSlotState { PendingReclaim = true };
        pendingReclaims[activeFrameSlot].Add(slot);
        PendingReclaimSlotCount++;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (uploadRings is not null)
        {
            for (var i = 0; i < uploadRings.Length; i++)
            {
                uploadRings[i]?.Dispose();
            }
        }

        if (poolSrv.IsValid)
        {
            bindless.Free(poolSrv);
        }
        poolBuffer?.Dispose();
    }
}
