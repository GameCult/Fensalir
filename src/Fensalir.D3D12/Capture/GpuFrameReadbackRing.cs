using SharpGen.Runtime;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12.Capture;

/// <summary>
/// Transient view over mapped raw DXGI readback memory (supports LDR and HDR formats such as
/// <see cref="Format.R16G16B16A16_Float"/>). Must never escape the handler callback.
/// </summary>
public delegate void RawCapturedFrameHandler(
    int width,
    int height,
    Format format,
    int rowPitchBytes,
    ReadOnlySpan<byte> pitchedBytes,
    CaptureFrameMeta meta);

/// <summary>
/// Non-stalling, triple-buffered FIFO D3D12 readback ring owning dedicated <c>HeapType.Readback</c>
/// buffers and its own <see cref="ID3D12Fence"/> + <see cref="AutoResetEvent"/>.
/// Avoids <c>WaitForIdle()</c> during capture and preserves per-slot <see cref="CaptureFrameMeta"/>.
/// </summary>
public sealed class GpuFrameReadbackRing : IDisposable
{
    public const int DefaultSlotCount = 3;

    private enum SlotState
    {
        Empty = 0,
        AwaitingSignal = 1,
        Pending = 2,
    }

    private sealed class ReadbackSlot
    {
        public ID3D12Resource? Buffer;
        public SlotState State;
        public uint Generation;
        public ulong FenceValue;
        public CaptureFrameMeta Meta;
    }

    private readonly ID3D12Device _device;
    private readonly ReadbackSlot[] _slots;
    private readonly ID3D12Fence _fence;
    private readonly AutoResetEvent _fenceEvent = new(false);
    private readonly Action<Result, string>? _onDeviceLost;

    private ulong _nextFenceValue = 1;
    private ID3D12CommandQueue? _submittedQueue;
    private int _head;
    private int _tail;
    private int _occupiedCount;
    private int _bufferSizeInt;
    private bool _isMapped;
    private bool _disposed;

    public GpuFrameReadbackRing(
        ID3D12Device device,
        uint width,
        uint height,
        Format format = Format.B8G8R8A8_UNorm,
        int slotCount = DefaultSlotCount,
        Action<Result, string>? onDeviceLost = null)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _onDeviceLost = onDeviceLost;
        if (slotCount < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(slotCount), slotCount, "Readback ring requires at least 2 slots.");
        }

        _slots = new ReadbackSlot[slotCount];
        for (int i = 0; i < slotCount; i++)
        {
            _slots[i] = new ReadbackSlot();
        }

        _fence = _device.CreateFence(0, FenceFlags.None);
        _fence.Name = "Fensalir.ReadbackRingFence";

        try
        {
            ID3D12Resource[] buffers = CreateSlotBuffers(width, height, format, out int bpp, out int rowPitch, out ulong bufferSize);
            CommitAllocatedSlots(width, height, format, bpp, rowPitch, bufferSize, buffers);
        }
        catch
        {
            _fence.Dispose();
            _fenceEvent.Dispose();
            throw;
        }
    }

    public uint Width { get; private set; }
    public uint Height { get; private set; }
    public Format DxgiFormat { get; private set; }
    public CapturePixelFormat? PixelFormat { get; private set; }
    public int BytesPerPixel { get; private set; }
    public int RowPitchBytes { get; private set; }
    public ulong BufferSizeBytes { get; private set; }
    public int SlotCount => _slots.Length;
    public int FreeCount => _slots.Length - _occupiedCount;
    public bool HasFreeSlot => _occupiedCount < _slots.Length;

    public int PendingCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _occupiedCount; i++)
            {
                int idx = (_head + i) % _slots.Length;
                if (_slots[idx].State == SlotState.Pending)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public int AwaitingSignalCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _occupiedCount; i++)
            {
                int idx = (_head + i) % _slots.Length;
                if (_slots[idx].State == SlotState.AwaitingSignal)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public static int GetBytesPerPixel(Format format) => format switch
    {
        Format.B8G8R8A8_UNorm => 4,
        Format.R8G8B8A8_UNorm => 4,
        Format.R16G16B16A16_Float => 8,
        _ => throw new ArgumentException(
            $"Unsupported readback format '{format}'. Supported formats: B8G8R8A8_UNorm, R8G8B8A8_UNorm, R16G16B16A16_Float.",
            nameof(format)),
    };

    public static CapturePixelFormat? TryMapCapturePixelFormat(Format format) => format switch
    {
        Format.B8G8R8A8_UNorm => CapturePixelFormat.Bgra8,
        Format.R8G8B8A8_UNorm => CapturePixelFormat.Rgba8,
        _ => null,
    };

    public static int ComputeAlignedRowPitch(uint width, Format format)
    {
        if (width == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be >= 1.");
        }

        int bpp = GetBytesPerPixel(format);
        ulong aligned = PixelRowPacker.Align256((ulong)width * (ulong)bpp);
        if (aligned > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Aligned row pitch exceeds Int32.MaxValue.");
        }

        return (int)aligned;
    }

    public static int ComputeAlignedRowPitch(int width, CapturePixelFormat format)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be >= 1.");
        }

        int bpp = format.BytesPerPixel();
        ulong aligned = PixelRowPacker.Align256((ulong)width * (ulong)bpp);
        if (aligned > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Aligned row pitch exceeds Int32.MaxValue.");
        }

        return (int)aligned;
    }

    /// <summary>
    /// Records a GPU copy from <paramref name="sourceResource"/> into the next free readback slot
    /// and restores <paramref name="currentState"/>. Returns <c>null</c> without stalling if all
    /// ring slots are currently occupied.
    /// </summary>
    public ReadbackTicket? TryRecordCapture(
        ID3D12GraphicsCommandList commandList,
        ID3D12Resource sourceResource,
        ResourceStates currentState,
        CaptureFrameMeta meta = default)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(sourceResource);

        ResourceDescription desc = sourceResource.Description;
        if (desc.Dimension != ResourceDimension.Texture2D)
        {
            throw new ArgumentException(
                $"Readback source resource must be Texture2D, got {desc.Dimension}.",
                nameof(sourceResource));
        }

        if (desc.Width != Width || desc.Height != Height || desc.Format != DxgiFormat)
        {
            throw new ArgumentException(
                $"Readback source ({desc.Width}x{desc.Height} {desc.Format}) does not match ring ({Width}x{Height} {DxgiFormat}).",
                nameof(sourceResource));
        }

        if (desc.SampleDescription.Count != 1)
        {
            throw new ArgumentException(
                $"Cannot copy MSAA resource (SampleCount={desc.SampleDescription.Count}) directly to readback buffer; resolve first.",
                nameof(sourceResource));
        }

        if (!HasFreeSlot)
        {
            return null;
        }

        int slotIndex = _tail;
        ReadbackSlot slot = _slots[slotIndex];
        if (slot.State != SlotState.Empty || slot.Buffer is null)
        {
            throw new InvalidOperationException($"Internal readback ring state mismatch at slot {slotIndex}.");
        }

        if (currentState != ResourceStates.CopySource)
        {
            commandList.ResourceBarrierTransition(sourceResource, currentState, ResourceStates.CopySource);
        }

        var srcLocation = new TextureCopyLocation(sourceResource, 0);
        var footprint = new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(DxgiFormat, Width, Height, 1, (uint)RowPitchBytes),
        };
        var dstLocation = new TextureCopyLocation(slot.Buffer, footprint);
        commandList.CopyTextureRegion(dstLocation, 0, 0, 0, srcLocation, null);

        if (currentState != ResourceStates.CopySource)
        {
            commandList.ResourceBarrierTransition(sourceResource, ResourceStates.CopySource, currentState);
        }

        slot.Generation++;
        slot.State = SlotState.AwaitingSignal;
        slot.FenceValue = 0;
        slot.Meta = meta;

        _tail = (_tail + 1) % _slots.Length;
        _occupiedCount++;

        return new ReadbackTicket(slotIndex, slot.Generation);
    }

    /// <summary>
    /// Signals the readback ring fence on <paramref name="queue"/> for the given capture ticket.
    /// Must be called immediately after <c>ExecuteCommandList</c> submits the recorded copy.
    /// </summary>
    public void MarkSubmitted(ID3D12CommandQueue queue, ReadbackTicket ticket)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(queue);

        if ((uint)ticket.SlotIndex >= (uint)_slots.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(ticket), ticket, "ReadbackTicket slot index is out of range.");
        }

        ReadbackSlot slot = _slots[ticket.SlotIndex];
        if (slot.Generation != ticket.Generation || slot.State != SlotState.AwaitingSignal)
        {
            throw new InvalidOperationException(
                $"ReadbackTicket (slot={ticket.SlotIndex}, gen={ticket.Generation}) is not awaiting submission (state={slot.State}, currentGen={slot.Generation}).");
        }

        if (_submittedQueue is null)
        {
            _submittedQueue = queue;
        }
        else if (!ReferenceEquals(_submittedQueue, queue))
        {
            throw new InvalidOperationException(
                "GpuFrameReadbackRing cannot be signaled from multiple different ID3D12CommandQueue instances.");
        }

        ulong value = _nextFenceValue++;
        queue.Signal(_fence, value);
        slot.FenceValue = value;
        slot.State = SlotState.Pending;
    }

    /// <summary>
    /// Cancels a recorded but unsubmitted capture ticket, transitioning its slot from
    /// <see cref="SlotState.AwaitingSignal"/> back to <see cref="SlotState.Empty"/> so aborted
    /// command-list recordings never wedge the ring.
    /// </summary>
    public void CancelCapture(ReadbackTicket ticket)
    {
        EnsureReady();

        if ((uint)ticket.SlotIndex >= (uint)_slots.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(ticket), ticket, "ReadbackTicket slot index is out of range.");
        }

        ReadbackSlot slot = _slots[ticket.SlotIndex];
        if (slot.Generation != ticket.Generation || slot.State != SlotState.AwaitingSignal)
        {
            throw new InvalidOperationException(
                $"ReadbackTicket (slot={ticket.SlotIndex}, gen={ticket.Generation}) is not awaiting submission (state={slot.State}, currentGen={slot.Generation}).");
        }

        slot.Generation++;
        slot.State = SlotState.Empty;
        slot.FenceValue = 0;
        slot.Meta = default;

        if (_occupiedCount > 0)
        {
            int lastOccupied = (_tail - 1 + _slots.Length) % _slots.Length;
            if (ticket.SlotIndex == lastOccupied)
            {
                while (_occupiedCount > 0)
                {
                    int prev = (_tail - 1 + _slots.Length) % _slots.Length;
                    if (_slots[prev].State != SlotState.Empty)
                    {
                        break;
                    }

                    _tail = prev;
                    _occupiedCount--;
                }
            }
            else if (ticket.SlotIndex == _head)
            {
                SkipLeadingEmptySlots();
            }
        }
    }

    /// <summary>
    /// Drains all completed readback slots in strict FIFO order without blocking.
    /// </summary>
    public int DrainCompleted(CapturedFrameHandler handler)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(handler);
        CapturePixelFormat fmt = RequireCapturePixelFormat();

        int drained = 0;
        while (_occupiedCount > 0)
        {
            SkipLeadingEmptySlots();
            if (_occupiedCount == 0)
            {
                break;
            }

            ulong completed = _fence.CompletedValue;
            if (completed == ulong.MaxValue)
            {
                Result reason = FensalirDevice.QueryDeviceRemovedReason(_device);
                Result hr = reason.Failure ? reason : Vortice.DXGI.ResultCode.DeviceRemoved;
                _onDeviceLost?.Invoke(hr, "GpuFrameReadbackRing.DrainCompleted");
                throw new FensalirDeviceLostException(hr, reason, "GpuFrameReadbackRing.DrainCompleted");
            }

            ReadbackSlot slot = _slots[_head];
            if (slot.State != SlotState.Pending || completed < slot.FenceValue)
            {
                break;
            }

            DrainHeadSlot(fmt, handler);
            drained++;
        }

        return drained;
    }

    /// <summary>
    /// Drains all completed readback slots (including HDR formats) in strict FIFO order without blocking.
    /// </summary>
    public int DrainCompletedRaw(RawCapturedFrameHandler handler)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(handler);

        int drained = 0;
        while (_occupiedCount > 0)
        {
            SkipLeadingEmptySlots();
            if (_occupiedCount == 0)
            {
                break;
            }

            ulong completed = _fence.CompletedValue;
            if (completed == ulong.MaxValue)
            {
                Result reason = FensalirDevice.QueryDeviceRemovedReason(_device);
                Result hr = reason.Failure ? reason : Vortice.DXGI.ResultCode.DeviceRemoved;
                _onDeviceLost?.Invoke(hr, "GpuFrameReadbackRing.DrainCompletedRaw");
                throw new FensalirDeviceLostException(hr, reason, "GpuFrameReadbackRing.DrainCompletedRaw");
            }

            ReadbackSlot slot = _slots[_head];
            if (slot.State != SlotState.Pending || completed < slot.FenceValue)
            {
                break;
            }

            DrainHeadSlotRaw(handler);
            drained++;
        }

        return drained;
    }

    /// <summary>
    /// Waits on the oldest occupied slot's fence (never <c>WaitForIdle()</c>) and invokes
    /// <paramref name="handler"/> while its readback buffer is mapped. Returns <c>false</c> if empty.
    /// </summary>
    public bool WaitAndDrainOldest(CapturedFrameHandler handler)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(handler);
        CapturePixelFormat fmt = RequireCapturePixelFormat();

        SkipLeadingEmptySlots();
        if (_occupiedCount == 0)
        {
            return false;
        }

        WaitForHeadSlotFence();
        DrainHeadSlot(fmt, handler);
        return true;
    }

    /// <summary>
    /// Raw equivalent of <see cref="WaitAndDrainOldest"/> supporting all ring formats including HDR.
    /// </summary>
    public bool WaitAndDrainOldestRaw(RawCapturedFrameHandler handler)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(handler);

        SkipLeadingEmptySlots();
        if (_occupiedCount == 0)
        {
            return false;
        }

        WaitForHeadSlotFence();
        DrainHeadSlotRaw(handler);
        return true;
    }

    /// <summary>
    /// Drains all remaining submitted slots in strict FIFO order via ring fence waits.
    /// Throws <see cref="InvalidOperationException"/> if any slot is still awaiting <see cref="MarkSubmitted"/>.
    /// </summary>
    public int Flush(CapturedFrameHandler handler)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(handler);
        CapturePixelFormat fmt = RequireCapturePixelFormat();
        EnsureNoAwaitingSignalSlots("flush");

        int drained = 0;
        while (_occupiedCount > 0)
        {
            SkipLeadingEmptySlots();
            if (_occupiedCount == 0)
            {
                break;
            }

            WaitForHeadSlotFence();
            DrainHeadSlot(fmt, handler);
            drained++;
        }

        return drained;
    }

    /// <summary>
    /// Raw equivalent of <see cref="Flush"/> supporting all ring formats including HDR.
    /// </summary>
    public int FlushRaw(RawCapturedFrameHandler handler)
    {
        EnsureReady();
        ArgumentNullException.ThrowIfNull(handler);
        EnsureNoAwaitingSignalSlots("flush");

        int drained = 0;
        while (_occupiedCount > 0)
        {
            SkipLeadingEmptySlots();
            if (_occupiedCount == 0)
            {
                break;
            }

            WaitForHeadSlotFence();
            DrainHeadSlotRaw(handler);
            drained++;
        }

        return drained;
    }

    /// <summary>
    /// Resizes the readback ring after waiting on any in-flight ring fence values.
    /// Throws if any slot is still awaiting <see cref="MarkSubmitted"/>.
    /// </summary>
    public void Resize(uint width, uint height, Format? format = null)
    {
        EnsureReady();
        EnsureNoAwaitingSignalSlots("resize");

        Format targetFormat = format ?? DxgiFormat;
        if (width == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be >= 1.");
        }

        if (height == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be >= 1.");
        }

        _ = GetBytesPerPixel(targetFormat);

        if (width == Width && height == Height && targetFormat == DxgiFormat)
        {
            return;
        }

        // Allocate and validate everything into temporary buffers first so a failed Resize leaves the ring intact.
        ID3D12Resource[] newBuffers = CreateSlotBuffers(width, height, targetFormat, out int bpp, out int rowPitch, out ulong bufferSize);
        try
        {
            WaitForAllPendingFences();
        }
        catch
        {
            DisposeResourceArray(newBuffers);
            throw;
        }

        ResetAndDisposeSlotBuffers();
        CommitAllocatedSlots(width, height, targetFormat, bpp, rowPitch, bufferSize, newBuffers);
    }

    public void Dispose()
    {
        EnsureNotInCallback();
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            WaitForAllPendingFences();
        }
        catch
        {
            // Device may already be lost during teardown.
        }

        ResetAndDisposeSlotBuffers();
        _fence.Dispose();
        _fenceEvent.Dispose();
    }

    private void EnsureReady()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureNotInCallback();
    }

    private void EnsureNotInCallback()
    {
        if (_isMapped)
        {
            throw new InvalidOperationException(
                "GpuFrameReadbackRing cannot be re-entered while a CapturedFrame callback is active.");
        }
    }

    private CapturePixelFormat RequireCapturePixelFormat()
    {
        if (PixelFormat is { } fmt)
        {
            return fmt;
        }

        throw new NotSupportedException(
            $"Readback ring format '{DxgiFormat}' cannot be represented as CapturePixelFormat. Use *Raw methods instead.");
    }

    private ID3D12Resource[] CreateSlotBuffers(
        uint width,
        uint height,
        Format format,
        out int bpp,
        out int rowPitch,
        out ulong bufferSize)
    {
        if (width == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be >= 1.");
        }

        if (height == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be >= 1.");
        }

        bpp = GetBytesPerPixel(format);
        rowPitch = ComputeAlignedRowPitch(width, format);
        bufferSize = checked((ulong)rowPitch * height);
        if (bufferSize > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(height), "Readback buffer byte size exceeds Int32.MaxValue.");
        }

        var buffers = new ID3D12Resource[_slots.Length];
        try
        {
            for (int i = 0; i < buffers.Length; i++)
            {
                ID3D12Resource buffer = _device.CreateCommittedResource(
                    HeapType.Readback,
                    ResourceDescription.Buffer(bufferSize),
                    ResourceStates.CopyDest,
                    null);
                buffer.Name = $"Fensalir.ReadbackSlot[{i}]";
                buffers[i] = buffer;
            }

            return buffers;
        }
        catch
        {
            DisposeResourceArray(buffers);
            throw;
        }
    }

    private void CommitAllocatedSlots(
        uint width,
        uint height,
        Format format,
        int bpp,
        int rowPitch,
        ulong bufferSize,
        ID3D12Resource[] buffers)
    {
        Width = width;
        Height = height;
        DxgiFormat = format;
        PixelFormat = TryMapCapturePixelFormat(format);
        BytesPerPixel = bpp;
        RowPitchBytes = rowPitch;
        BufferSizeBytes = bufferSize;
        _bufferSizeInt = (int)bufferSize;

        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i].Buffer = buffers[i];
            _slots[i].State = SlotState.Empty;
            _slots[i].FenceValue = 0;
            _slots[i].Meta = default;
        }

        _head = 0;
        _tail = 0;
        _occupiedCount = 0;
    }

    private static void DisposeResourceArray(ID3D12Resource?[] buffers)
    {
        for (int i = 0; i < buffers.Length; i++)
        {
            buffers[i]?.Dispose();
            buffers[i] = null;
        }
    }

    private void ResetAndDisposeSlotBuffers()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i].Buffer?.Dispose();
            _slots[i].Buffer = null;
            _slots[i].State = SlotState.Empty;
            _slots[i].FenceValue = 0;
            _slots[i].Meta = default;
        }

        _head = 0;
        _tail = 0;
        _occupiedCount = 0;
    }

    private void EnsureNoAwaitingSignalSlots(string operation)
    {
        for (int i = 0; i < _occupiedCount; i++)
        {
            int idx = (_head + i) % _slots.Length;
            if (_slots[idx].State == SlotState.AwaitingSignal)
            {
                throw new InvalidOperationException(
                    $"Cannot {operation} readback ring while slot {idx} is awaiting MarkSubmitted.");
            }
        }
    }

    private void WaitForHeadSlotFence()
    {
        ReadbackSlot slot = _slots[_head];
        if (slot.State != SlotState.Pending)
        {
            throw new InvalidOperationException(
                $"Cannot wait on oldest readback slot {_head} because it is in state {slot.State} (missing MarkSubmitted?).");
        }

        FensalirDevice.WaitForFenceBounded(
            _device,
            _fence,
            slot.FenceValue,
            _fenceEvent,
            FensalirDevice.DefaultFenceWaitTimeout,
            $"GpuFrameReadbackRing.WaitForHeadSlotFence(slot={_head})",
            _onDeviceLost);
    }

    private void WaitForAllPendingFences()
    {
        ulong maxFence = 0;
        for (int i = 0; i < _occupiedCount; i++)
        {
            int idx = (_head + i) % _slots.Length;
            ReadbackSlot slot = _slots[idx];
            if (slot.State == SlotState.Pending && slot.FenceValue > maxFence)
            {
                maxFence = slot.FenceValue;
            }
        }

        if (maxFence > 0)
        {
            FensalirDevice.WaitForFenceBounded(
                _device,
                _fence,
                maxFence,
                _fenceEvent,
                FensalirDevice.DefaultFenceWaitTimeout,
                "GpuFrameReadbackRing.WaitForAllPendingFences",
                _onDeviceLost);
        }
    }

    private void DrainHeadSlot(CapturePixelFormat pixelFormat, CapturedFrameHandler handler)
    {
        ReadbackSlot slot = _slots[_head];
        ID3D12Resource buffer = slot.Buffer ?? throw new InvalidOperationException($"Readback slot {_head} has no buffer.");
        ReadOnlySpan<byte> span = buffer.Map<byte>(0, _bufferSizeInt);
        _isMapped = true;

        try
        {
            var frame = new CapturedFrame(
                (int)Width,
                (int)Height,
                pixelFormat,
                RowPitchBytes,
                span,
                slot.Meta);
            handler(in frame);
        }
        finally
        {
            _isMapped = false;
            buffer.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
            ReleaseHeadSlot(slot);
        }
    }

    private void DrainHeadSlotRaw(RawCapturedFrameHandler handler)
    {
        ReadbackSlot slot = _slots[_head];
        ID3D12Resource buffer = slot.Buffer ?? throw new InvalidOperationException($"Readback slot {_head} has no buffer.");
        ReadOnlySpan<byte> span = buffer.Map<byte>(0, _bufferSizeInt);
        _isMapped = true;

        try
        {
            handler((int)Width, (int)Height, DxgiFormat, RowPitchBytes, span, slot.Meta);
        }
        finally
        {
            _isMapped = false;
            buffer.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
            ReleaseHeadSlot(slot);
        }
    }

    private void ReleaseHeadSlot(ReadbackSlot slot)
    {
        slot.State = SlotState.Empty;
        slot.FenceValue = 0;
        slot.Meta = default;
        _head = (_head + 1) % _slots.Length;
        _occupiedCount--;
        SkipLeadingEmptySlots();
    }

    private void SkipLeadingEmptySlots()
    {
        while (_occupiedCount > 0 && _slots[_head].State == SlotState.Empty)
        {
            _head = (_head + 1) % _slots.Length;
            _occupiedCount--;
        }
    }
}
