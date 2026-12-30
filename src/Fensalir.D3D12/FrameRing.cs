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

    private readonly FrameSlot[] slots;
    private readonly ID3D12Fence frameFence;
    private readonly AutoResetEvent frameEvent = new(false);
    private ulong nextFenceValue = 1;
    private ulong totalFramesBegun;

    public FrameRing(
        ID3D12Device device,
        int frameCount = DefaultFrameCount,
        int uploadBytesPerFrame = DefaultUploadBytesPerFrame)
    {
        if (frameCount < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), "FrameRing requires at least 2 slots.");
        }

        FrameCount = frameCount;
        slots = new FrameSlot[frameCount];
        frameFence = device.CreateFence(0, FenceFlags.None);
        frameFence.Name = "Fensalir.FrameRingFence";

        for (var i = 0; i < frameCount; i++)
        {
            var directAllocator = device.CreateCommandAllocator(CommandListType.Direct);
            directAllocator.Name = $"Fensalir.DirectAllocator[{i}]";

            var computeAllocator = device.CreateCommandAllocator(CommandListType.Compute);
            computeAllocator.Name = $"Fensalir.ComputeAllocator[{i}]";

            var upload = new D3D12UploadRing(device, uploadBytesPerFrame, $"Fensalir.UploadRing[{i}]");
            slots[i] = new FrameSlot(i, directAllocator, computeAllocator, upload);
        }
    }

    public int FrameCount { get; }

    public int CurrentSlotIndex { get; private set; }

    public ulong CompletedFrameId => frameFence.CompletedValue;

    public FrameSlot CurrentSlot => slots[CurrentSlotIndex];

    /// <summary>
    /// Advances to the next ring slot, waiting ONLY for that specific slot's prior GPU submission
    /// if it is still in flight, then resets its allocators and upload ring.
    /// </summary>
    public FrameSlot BeginFrame()
    {
        CurrentSlotIndex = (int)(totalFramesBegun % (ulong)FrameCount);
        var slot = slots[CurrentSlotIndex];

        if (slot.FenceValue != 0 && frameFence.CompletedValue < slot.FenceValue)
        {
            frameFence.SetEventOnCompletion(slot.FenceValue, frameEvent);
            frameEvent.WaitOne();
        }

        if (slot.ComputeFence is not null &&
            slot.ComputeFenceValue != 0 &&
            slot.ComputeFence.CompletedValue < slot.ComputeFenceValue)
        {
            slot.ComputeFence.SetEventOnCompletion(slot.ComputeFenceValue, frameEvent);
            frameEvent.WaitOne();
        }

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
        var value = nextFenceValue++;
        directQueue.Signal(frameFence, value);
        slots[CurrentSlotIndex].FenceValue = value;
        return value;
    }

    public void WaitForFenceValue(ulong fenceValue)
    {
        if (fenceValue == 0 || frameFence.CompletedValue >= fenceValue)
        {
            return;
        }

        frameFence.SetEventOnCompletion(fenceValue, frameEvent);
        frameEvent.WaitOne();
    }

    public void Dispose()
    {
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
