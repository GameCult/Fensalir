using SharpGen.Runtime;
using Vortice.Direct3D12;

namespace Fensalir.D3D12;

/// <summary>
/// 3-frame-in-flight ring owning per-slot Direct and Compute command allocators,
/// an upload ring slice, and a monotonic fence value.
/// Zero full WaitForIdle() inside normal per-frame execution.
/// </summary>
public sealed class FrameRing : IDisposable
{
    public const int DefaultFrameCount = 3;
    public const int DefaultUploadBytesPerFrame = 4 * 1024 * 1024;

    private readonly ID3D12Device device;
    private readonly BindlessHeap? bindless;
    private readonly TimeSpan fenceWaitTimeout;
    private readonly Action<Result, string>? onDeviceLost;
    private readonly FrameSlot[] slots;
    private readonly ID3D12Fence frameFence;
    private readonly AutoResetEvent frameEvent = new(false);
    private ulong nextFenceValue = 1;
    private ulong totalFramesBegun;
    private bool disposed;

    public FrameRing(
        ID3D12Device device,
        int frameCount = DefaultFrameCount,
        int uploadBytesPerFrame = DefaultUploadBytesPerFrame,
        BindlessHeap? bindless = null,
        TimeSpan? fenceWaitTimeout = null,
        Action<Result, string>? onDeviceLost = null)
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        this.bindless = bindless;
        this.fenceWaitTimeout = fenceWaitTimeout ?? FensalirDevice.DefaultFenceWaitTimeout;
        this.onDeviceLost = onDeviceLost;
        if (this.fenceWaitTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(fenceWaitTimeout),
                fenceWaitTimeout,
                "Fence wait timeout must be positive.");
        }

        if (frameCount < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), "FrameRing requires at least 2 slots.");
        }

        FrameCount = frameCount;
        slots = new FrameSlot[frameCount];
        frameFence = device.CreateFence(0, FenceFlags.None);
        frameFence.Name = "Fensalir.FrameRingFence";

        try
        {
            for (var i = 0; i < frameCount; i++)
            {
                var directAllocator = device.CreateCommandAllocator(CommandListType.Direct);
                directAllocator.Name = $"Fensalir.DirectAllocator[{i}]";

                var computeAllocator = device.CreateCommandAllocator(CommandListType.Compute);
                computeAllocator.Name = $"Fensalir.ComputeAllocator[{i}]";

                var upload = new D3D12UploadRing(device, uploadBytesPerFrame, $"Fensalir.UploadRing[{i}]");
                slots[i] = new FrameSlot(i, directAllocator, computeAllocator, upload);
            }

            bindless?.AttachRetirementOwner();
        }
        catch
        {
            foreach (var slot in slots)
            {
                slot?.Dispose();
            }

            frameFence.Dispose();
            frameEvent.Dispose();
            throw;
        }
    }

    public int FrameCount { get; }

    public int CurrentSlotIndex { get; private set; }

    public ulong CompletedFrameId => frameFence.CompletedValue;

    public FrameSlot CurrentSlot => slots[CurrentSlotIndex];

    /// <summary>
    /// Advances to the next ring slot, waiting ONLY for that specific slot's prior GPU submission
    /// if it is still in flight, then drains completed retirements and resets its allocators and upload ring.
    /// </summary>
    public FrameSlot BeginFrame()
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        CurrentSlotIndex = (int)(totalFramesBegun % (ulong)FrameCount);
        var slot = slots[CurrentSlotIndex];

        if (slot.FenceValue != 0)
        {
            FensalirDevice.WaitForFenceBounded(
                device,
                frameFence,
                slot.FenceValue,
                frameEvent,
                fenceWaitTimeout,
                $"FrameRing.BeginFrame(slot={CurrentSlotIndex}, direct)",
                onDeviceLost);
        }

        if (slot.ComputeFence is not null && slot.ComputeFenceValue != 0)
        {
            FensalirDevice.WaitForFenceBounded(
                device,
                slot.ComputeFence,
                slot.ComputeFenceValue,
                frameEvent,
                fenceWaitTimeout,
                $"FrameRing.BeginFrame(slot={CurrentSlotIndex}, compute)",
                onDeviceLost);
        }

        slot.ComputeFence = null;
        slot.ComputeFenceValue = 0;

        bindless?.DrainCompletedRetirements(frameFence.CompletedValue);

        slot.DirectAllocator.Reset();
        slot.ComputeAllocator.Reset();
        slot.Upload.Reset();
        totalFramesBegun++;
        return slot;
    }

    /// <summary>
    /// Signals the frame fence on the given queue after submitting work for the current slot.
    /// </summary>
    public ulong EndFrame(ID3D12CommandQueue directQueue)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(directQueue);

        var value = nextFenceValue++;
        directQueue.Signal(frameFence, value);
        var slot = slots[CurrentSlotIndex];
        slot.FenceValue = value;
        bindless?.SealPendingRetirements(value, slot.ComputeFence, slot.ComputeFenceValue);
        return value;
    }

    public void WaitForFenceValue(ulong fenceValue)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (fenceValue == 0)
        {
            return;
        }

        FensalirDevice.WaitForFenceBounded(
            device,
            frameFence,
            fenceValue,
            frameEvent,
            fenceWaitTimeout,
            $"FrameRing.WaitForFenceValue({fenceValue})",
            onDeviceLost);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        bindless?.DetachRetirementOwner();

        foreach (var slot in slots)
        {
            slot.Dispose();
        }

        frameFence.Dispose();
        frameEvent.Dispose();
    }

    public sealed class FrameSlot(
        int index,
        ID3D12CommandAllocator directAllocator,
        ID3D12CommandAllocator computeAllocator,
        D3D12UploadRing upload) : IDisposable
    {
        public int Index { get; } = index;

        public ID3D12CommandAllocator DirectAllocator { get; } = directAllocator;

        public ID3D12CommandAllocator ComputeAllocator { get; } = computeAllocator;

        public D3D12UploadRing Upload { get; } = upload;

        public ulong FenceValue { get; internal set; }

        public ulong ComputeFenceValue { get; internal set; }

        internal ID3D12Fence? ComputeFence { get; set; }

        public void RecordComputeSubmission(ID3D12Fence computeFence, ulong fenceValue)
        {
            ComputeFence = computeFence;
            ComputeFenceValue = fenceValue;
        }

        public void Dispose()
        {
            Upload.Dispose();
            ComputeAllocator.Dispose();
            DirectAllocator.Dispose();
        }
    }
}
