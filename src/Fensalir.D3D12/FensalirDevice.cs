using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.Direct3D12.Debug;
using Vortice.DXGI;
using static Vortice.Direct3D12.D3D12;
using static Vortice.DXGI.DXGI;

namespace Fensalir.D3D12;

public sealed class FensalirDeviceLostException : InvalidOperationException
{
    public FensalirDeviceLostException(
        Result hresultCode,
        Result deviceRemovedReason,
        string operation,
        string? message = null,
        Exception? innerException = null)
        : base(
            message ?? $"D3D12 device lost during '{operation}' (HR={hresultCode}, DeviceRemovedReason={deviceRemovedReason}).",
            innerException)
    {
        HResultCode = hresultCode;
        DeviceRemovedReason = deviceRemovedReason;
        Operation = operation;
        HResult = hresultCode.Code;
    }

    public Result HResultCode { get; }

    public Result DeviceRemovedReason { get; }

    public string Operation { get; }
}

/// <summary>
/// Owns the D3D12 device (SM 6.6 required), Direct + Async Compute queues,
/// and either a windowed DXGI swap chain or a pure headless offscreen target + readback buffer.
/// </summary>
public sealed unsafe class FensalirDevice : IDisposable
{
    public const int SwapChainBufferCount = 3;
    public const Format BackBufferFormat = Format.B8G8R8A8_UNorm;
    public static readonly TimeSpan DefaultFenceWaitTimeout = TimeSpan.FromSeconds(15);

    private static readonly Result DxgiStatusOccluded = new(0x087A0001);
    private static readonly Result WaitTimeoutHResult = new(unchecked((int)0x80070102));
    private static readonly object DeviceCreationLock = new();
    private static bool debugLayerActivated;
    private static bool activeGbvEnabled;
    private static int liveDeviceCount;

    private readonly record struct PendingDeviceLost(Result Reason, string Operation);

    private readonly IDXGIFactory4? factory;
    private readonly IDXGISwapChain3? swapChain;
    private readonly ID3D12InfoQueue? infoQueue;
    private readonly ID3D12DescriptorHeap rtvHeap;
    private readonly uint rtvDescriptorSize;
    private readonly ID3D12Resource?[] swapChainBuffers = new ID3D12Resource?[SwapChainBufferCount];
    private readonly ID3D12Fence idleFence;
    private readonly AutoResetEvent idleEvent = new(false);
    private readonly object idleLock = new();
    private ulong idleFenceValue;

    private volatile bool isDeviceLost;
    private int deviceRemovedReasonCode;
    private int deviceLostRaised;
    private int disposed;

    private D3D12TrackedResource? headlessTarget;
    private ID3D12Resource? readbackBuffer;
    private ulong readbackRowPitch;
    private ulong readbackSizeBytes;

    private ID3D12Resource? captureReadbackBuffer;
    private ulong captureRowPitch;
    private uint captureWidth;
    private uint captureHeight;

    private FensalirDevice(
        ID3D12Device device,
        ID3D12CommandQueue directQueue,
        ID3D12CommandQueue computeQueue,
        ShaderModel highestShaderModel,
        string adapterDescription,
        bool debugLayerEnabled,
        bool gpuBasedValidationEnabled,
        ID3D12InfoQueue? infoQueue,
        IDXGIFactory4? factory,
        IDXGISwapChain3? swapChain,
        uint width,
        uint height)
    {
        Device = device;
        DirectQueue = directQueue;
        ComputeQueue = computeQueue;
        HighestShaderModel = highestShaderModel;
        AdapterDescription = adapterDescription;
        DebugLayerEnabled = debugLayerEnabled;
        GpuBasedValidationEnabled = gpuBasedValidationEnabled;
        this.infoQueue = infoQueue;
        this.factory = factory;
        this.swapChain = swapChain;
        Width = Math.Max(1u, width);
        Height = Math.Max(1u, height);
        IsHeadless = swapChain is null;

        try
        {
            rtvHeap = device.CreateDescriptorHeap(new DescriptorHeapDescription(
                DescriptorHeapType.RenderTargetView,
                IsHeadless ? 1u : (uint)SwapChainBufferCount,
                DescriptorHeapFlags.None));
            rtvHeap.Name = "Fensalir.RtvHeap";
            rtvDescriptorSize = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);

            idleFence = device.CreateFence(0, FenceFlags.None);
            idleFence.Name = "Fensalir.IdleFence";

            if (IsHeadless)
            {
                CreateHeadlessResources(Width, Height);
            }
            else
            {
                AcquireSwapChainBuffers();
            }

            Interlocked.Increment(ref liveDeviceCount);
        }
        catch
        {
            headlessTarget?.Dispose();
            readbackBuffer?.Dispose();
            for (var i = 0; i < swapChainBuffers.Length; i++)
            {
                swapChainBuffers[i]?.Dispose();
                swapChainBuffers[i] = null;
            }
            idleFence?.Dispose();
            idleEvent.Dispose();
            rtvHeap?.Dispose();
            throw;
        }
    }

    public ID3D12Device Device { get; }

    public ID3D12CommandQueue DirectQueue { get; }

    public ID3D12CommandQueue ComputeQueue { get; }

    public ShaderModel HighestShaderModel { get; }

    public string AdapterDescription { get; }

    public bool DebugLayerEnabled { get; }

    public bool GpuBasedValidationEnabled { get; }

    public bool IsHeadless { get; }

    public bool IsDeviceLost => isDeviceLost;

    public Result DeviceRemovedReason => new(Volatile.Read(ref deviceRemovedReasonCode));

    public event Action<Result, string>? DeviceLost;

    internal Action<Result, string> DeviceLostCallback => LatchDeviceLost;

    public uint Width { get; private set; }

    public uint Height { get; private set; }

    public int CurrentBackBufferIndex => swapChain is null ? 0 : (int)swapChain.CurrentBackBufferIndex;

    public static FensalirDevice CreateHeadless(
        uint width,
        uint height,
        bool enableDebugLayer = false,
        bool enableGpuBasedValidation = false) =>
        CreateInternal(IntPtr.Zero, width, height, enableDebugLayer, enableGpuBasedValidation);

    public static FensalirDevice CreateWindowed(
        IntPtr hwnd,
        uint width,
        uint height,
        bool enableDebugLayer = false,
        bool enableGpuBasedValidation = false)
    {
        if (hwnd == IntPtr.Zero)
        {
            throw new ArgumentException("Window handle cannot be zero for windowed mode.", nameof(hwnd));
        }

        return CreateInternal(hwnd, width, height, enableDebugLayer, enableGpuBasedValidation);
    }

    private static FensalirDevice CreateInternal(
        IntPtr hwnd,
        uint width,
        uint height,
        bool enableDebugLayer,
        bool enableGpuBasedValidation)
    {
        lock (DeviceCreationLock)
        {
            return CreateInternalLocked(hwnd, width, height, enableDebugLayer, enableGpuBasedValidation);
        }
    }

    private static FensalirDevice CreateInternalLocked(
        IntPtr hwnd,
        uint width,
        uint height,
        bool enableDebugLayer,
        bool enableGpuBasedValidation)
    {
        if (enableGpuBasedValidation && !enableDebugLayer)
        {
            throw new InvalidOperationException(
                "GPU-Based Validation requires the D3D12 debug layer (enableDebugLayer must be true).");
        }

        var debugEnabled = false;
        var gbvEnabled = false;
        if (enableDebugLayer)
        {
            if (enableGpuBasedValidation && !activeGbvEnabled && Volatile.Read(ref liveDeviceCount) > 0)
            {
                throw new InvalidOperationException(
                    "Cannot enable GPU-Based Validation while another ID3D12Device is live in-process without GBV.");
            }

            if (!debugLayerActivated || (enableGpuBasedValidation && !activeGbvEnabled))
            {
                if (D3D12GetDebugInterface(out ID3D12Debug? debug).Success && debug is not null)
                {
                    using (debug)
                    {
                        if (!debugLayerActivated)
                        {
                            debug.EnableDebugLayer();
                            debugLayerActivated = true;
                        }

                        if (enableGpuBasedValidation && !activeGbvEnabled)
                        {
                            using var debug1 = debug.QueryInterfaceOrNull<ID3D12Debug1>();
                            if (debug1 is null)
                            {
                                throw new InvalidOperationException(
                                    "ID3D12Debug1 is unavailable; cannot enable GPU-Based Validation.");
                            }

                            debug1.SetEnableGPUBasedValidation(true);
                            activeGbvEnabled = true;
                        }
                    }
                }
                else if (enableGpuBasedValidation && !activeGbvEnabled)
                {
                    throw new InvalidOperationException(
                        "ID3D12Debug is unavailable; cannot enable GPU-Based Validation.");
                }
            }

            debugEnabled = debugLayerActivated;
            gbvEnabled = activeGbvEnabled;
        }

        using var factoryBase = CreateDXGIFactory2<IDXGIFactory4>(debugEnabled);
        if (factoryBase is null)
        {
            throw new InvalidOperationException("Failed to create IDXGIFactory4.");
        }

        ID3D12Device? device = null;
        ID3D12InfoQueue? infoQueue = null;
        ID3D12CommandQueue? directQueue = null;
        ID3D12CommandQueue? computeQueue = null;
        IDXGIFactory4? retainedFactory = null;
        IDXGISwapChain3? swapChain = null;

        try
        {
            var adapterDescription = "Unknown";
            var highestShaderModel = ShaderModel.Model6_6;
            string? rejectReason = null;

            static bool TryCreateSm66Device(
                IDXGIAdapter1 adapter,
                bool allowSoftware,
                out ID3D12Device? createdDevice,
                out ShaderModel highestSm,
                out string? failureReason)
            {
                createdDevice = null;
                highestSm = default;
                failureReason = null;

                var desc = adapter.Description1;
                if (!allowSoftware && (desc.Flags & AdapterFlags.Software) != 0)
                {
                    return false;
                }

                if (!D3D12CreateDevice(adapter, FeatureLevel.Level_12_0, out ID3D12Device? candidate).Success ||
                    candidate is null)
                {
                    return false;
                }

                var smData = new FeatureDataShaderModel { HighestShaderModel = ShaderModel.Model6_6 };
                var smSupported = candidate.CheckFeatureSupport(Vortice.Direct3D12.Feature.ShaderModel, ref smData);
                if (!smSupported || smData.HighestShaderModel < ShaderModel.Model6_6)
                {
                    failureReason =
                        $"Adapter '{desc.Description}' CheckFeatureSupport={smSupported}, HighestShaderModel={smData.HighestShaderModel}.";
                    candidate.Dispose();
                    return false;
                }

                createdDevice = candidate;
                highestSm = smData.HighestShaderModel;
                return true;
            }

            // Prefer HighPerformance GPU ordering via IDXGIFactory6 when available, falling back to EnumAdapters1.
            using var factory6 = factoryBase.QueryInterfaceOrNull<IDXGIFactory6>();
            if (factory6 is not null)
            {
                for (uint i = 0; factory6.EnumAdapterByGpuPreference(i, GpuPreference.HighPerformance, out IDXGIAdapter1? adapter).Success; i++)
                {
                    if (adapter is null)
                    {
                        continue;
                    }

                    using (adapter)
                    {
                        if (TryCreateSm66Device(adapter, allowSoftware: false, out device, out highestShaderModel, out var reason))
                        {
                            adapterDescription = adapter.Description1.Description;
                            break;
                        }

                        if (reason is not null)
                        {
                            rejectReason ??= reason;
                        }
                    }
                }
            }
            else
            {
                for (uint i = 0; factoryBase.EnumAdapters1(i, out var adapter).Success; i++)
                {
                    if (adapter is null)
                    {
                        continue;
                    }

                    using (adapter)
                    {
                        if (TryCreateSm66Device(adapter, allowSoftware: false, out device, out highestShaderModel, out var reason))
                        {
                            adapterDescription = adapter.Description1.Description;
                            break;
                        }

                        if (reason is not null)
                        {
                            rejectReason ??= reason;
                        }
                    }
                }
            }

            // Fallback to WARP software adapter if no hardware SM 6.6+ D3D12 adapter is available.
            if (device is null)
            {
                if (factoryBase.EnumWarpAdapter(out IDXGIAdapter1? warpAdapter).Success && warpAdapter is not null)
                {
                    using (warpAdapter)
                    {
                        if (TryCreateSm66Device(warpAdapter, allowSoftware: true, out device, out highestShaderModel, out var reason))
                        {
                            adapterDescription = warpAdapter.Description1.Description + " (WARP)";
                        }
                        else if (reason is not null)
                        {
                            rejectReason ??= reason;
                        }
                    }
                }
            }

            if (device is null)
            {
                throw new NotSupportedException(
                    rejectReason is not null
                        ? $"Fensalir v2 requires Shader Model 6.6+ for bindless descriptor heaps. {rejectReason}"
                        : "No D3D12 adapter supporting FeatureLevel 12.0 and Shader Model 6.6+ was found.");
            }

            if (debugEnabled)
            {
                infoQueue = device.QueryInterfaceOrNull<ID3D12InfoQueue>();
            }

            directQueue = device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct));
            directQueue.Name = "Fensalir.DirectQueue";

            computeQueue = device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Compute));
            computeQueue.Name = "Fensalir.ComputeQueue";

            if (hwnd != IntPtr.Zero)
            {
                retainedFactory = factoryBase.QueryInterface<IDXGIFactory4>();
                var swapDesc = new SwapChainDescription1
                {
                    Width = Math.Max(1u, width),
                    Height = Math.Max(1u, height),
                    Format = BackBufferFormat,
                    Stereo = false,
                    SampleDescription = new SampleDescription(1, 0),
                    BufferUsage = Usage.RenderTargetOutput,
                    BufferCount = SwapChainBufferCount,
                    SwapEffect = SwapEffect.FlipDiscard,
                    Scaling = Scaling.Stretch,
                    AlphaMode = AlphaMode.Ignore,
                    Flags = SwapChainFlags.None,
                };

                using var swapChain1 = retainedFactory.CreateSwapChainForHwnd(directQueue, hwnd, swapDesc);
                retainedFactory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAltEnter);
                swapChain = swapChain1.QueryInterface<IDXGISwapChain3>();
            }

            return new FensalirDevice(
                device,
                directQueue,
                computeQueue,
                highestShaderModel,
                adapterDescription,
                debugEnabled,
                gbvEnabled,
                infoQueue,
                retainedFactory,
                swapChain,
                width,
                height);
        }
        catch
        {
            swapChain?.Dispose();
            retainedFactory?.Dispose();
            computeQueue?.Dispose();
            directQueue?.Dispose();
            infoQueue?.Dispose();
            device?.Dispose();
            throw;
        }
    }

    public CpuDescriptorHandle GetCurrentRtv()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var handle = rtvHeap.GetCPUDescriptorHandleForHeapStart();
        return handle + CurrentBackBufferIndex * (int)rtvDescriptorSize;
    }

    public ID3D12Resource GetCurrentRenderTargetResource()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (IsHeadless)
        {
            return headlessTarget?.Resource
                ?? throw new InvalidOperationException("Headless render target is not available.");
        }

        return swapChainBuffers[CurrentBackBufferIndex]
            ?? throw new InvalidOperationException("Swap chain back buffer is not available (device lost or resize failed).");
    }

    public D3D12TrackedResource GetHeadlessTarget()
    {
        if (!IsHeadless || headlessTarget is null)
        {
            throw new InvalidOperationException("Headless target is only available in headless mode.");
        }

        return headlessTarget;
    }

    public void RecordCopyHeadlessToReadback(ID3D12GraphicsCommandList commandList)
    {
        if (!IsHeadless || headlessTarget is null || readbackBuffer is null)
        {
            throw new InvalidOperationException("Readback is only available in headless mode.");
        }

        headlessTarget.Transition(commandList, ResourceStates.CopySource);

        var srcLocation = new TextureCopyLocation(headlessTarget.Resource, 0);
        var footprint = new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(BackBufferFormat, Width, Height, 1, (uint)readbackRowPitch),
        };
        var dstLocation = new TextureCopyLocation(readbackBuffer, footprint);
        commandList.CopyTextureRegion(dstLocation, 0, 0, 0, srcLocation, null);
        headlessTarget.Transition(commandList, ResourceStates.RenderTarget);
    }

    /// <summary>
    /// Reads back the tightly packed BGRA pixel bytes from the headless readback buffer.
    /// Caller must ensure the GPU copy command has completed (via <see cref="WaitForIdle"/>).
    /// </summary>
    public byte[] ReadHeadlessBgraPixels()
    {
        if (!IsHeadless || readbackBuffer is null)
        {
            throw new InvalidOperationException("Readback is only available in headless mode.");
        }

        var rowBytes = (int)(Width * 4);
        var pixels = new byte[rowBytes * Height];
        var mapped = (byte*)readbackBuffer.Map<byte>(0);
        try
        {
            for (var y = 0; y < Height; y++)
            {
                new ReadOnlySpan<byte>(mapped + y * (int)readbackRowPitch, rowBytes)
                    .CopyTo(pixels.AsSpan(y * rowBytes, rowBytes));
            }
        }
        finally
        {
            readbackBuffer.Unmap(0, null);
        }

        return pixels;
    }

    /// <summary>
    /// Copies the given render target (e.g. windowed swapchain backbuffer or headless target)
    /// into a reusable CPU-readable readback buffer, restoring its original resource state.
    /// </summary>
    public void RecordCopyRenderTargetToReadback(
        ID3D12GraphicsCommandList commandList,
        ID3D12Resource renderTarget,
        ResourceStates currentState = ResourceStates.RenderTarget)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(renderTarget);

        EnsureCaptureReadbackBuffer();

        if (currentState != ResourceStates.CopySource)
        {
            commandList.ResourceBarrierTransition(renderTarget, currentState, ResourceStates.CopySource);
        }

        var srcLocation = new TextureCopyLocation(renderTarget, 0);
        var footprint = new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(BackBufferFormat, Width, Height, 1, (uint)captureRowPitch),
        };
        var dstLocation = new TextureCopyLocation(captureReadbackBuffer!, footprint);
        commandList.CopyTextureRegion(dstLocation, 0, 0, 0, srcLocation, null);

        if (currentState != ResourceStates.CopySource)
        {
            commandList.ResourceBarrierTransition(renderTarget, ResourceStates.CopySource, currentState);
        }
    }

    /// <summary>
    /// Reads back tightly packed BGRA pixels from the reusable capture readback buffer.
    /// Caller must ensure the GPU copy command has completed (via <see cref="WaitForIdle"/>).
    /// </summary>
    public byte[] ReadCaptureBgraPixels()
    {
        if (captureReadbackBuffer is null)
        {
            throw new InvalidOperationException("Capture readback buffer has not been recorded yet.");
        }

        var rowBytes = (int)(captureWidth * 4);
        var pixels = new byte[rowBytes * captureHeight];
        var mapped = (byte*)captureReadbackBuffer.Map<byte>(0);
        try
        {
            for (var y = 0; y < captureHeight; y++)
            {
                new ReadOnlySpan<byte>(mapped + y * (int)captureRowPitch, rowBytes)
                    .CopyTo(pixels.AsSpan(y * rowBytes, rowBytes));
            }
        }
        finally
        {
            captureReadbackBuffer.Unmap(0, null);
        }

        return pixels;
    }

    private void EnsureCaptureReadbackBuffer()
    {
        if (captureReadbackBuffer is not null && captureWidth == Width && captureHeight == Height)
        {
            return;
        }

        captureReadbackBuffer?.Dispose();
        captureWidth = Width;
        captureHeight = Height;
        var unalignedRowPitch = (ulong)Width * 4UL;
        captureRowPitch = (unalignedRowPitch + 255UL) & ~255UL;
        var sizeBytes = captureRowPitch * Height;
        captureReadbackBuffer = Device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(sizeBytes),
            ResourceStates.CopyDest,
            null);
        captureReadbackBuffer.Name = "Fensalir.CaptureReadback";
    }

    public void Present(uint syncInterval = 1)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (swapChain is null)
        {
            return;
        }

        Result hr = swapChain.Present(syncInterval, PresentFlags.None);
        if (hr == DxgiStatusOccluded || hr.Success)
        {
            return;
        }

        if (IsDeviceLostHResult(hr))
        {
            Result reason = QueryDeviceRemovedReason(Device);
            LatchDeviceLost(reason.Failure ? reason : hr, "FensalirDevice.Present");
            throw new FensalirDeviceLostException(hr, reason, "FensalirDevice.Present");
        }

        hr.CheckError();
    }

    public void Resize(uint width, uint height)
    {
        width = Math.Max(1u, width);
        height = Math.Max(1u, height);

        ExecuteUnderIdleLock(onDeviceLost =>
        {
            if (width == Width && height == Height)
            {
                return;
            }

            WaitForIdleLocked(onDeviceLost);

            captureReadbackBuffer?.Dispose();
            captureReadbackBuffer = null;
            captureWidth = 0;
            captureHeight = 0;

            if (IsHeadless)
            {
                CreateHeadlessResources(width, height);
                Width = width;
                Height = height;
                return;
            }

            for (var i = 0; i < swapChainBuffers.Length; i++)
            {
                swapChainBuffers[i]?.Dispose();
                swapChainBuffers[i] = null;
            }

            Result hr = swapChain!.ResizeBuffers(SwapChainBufferCount, width, height, BackBufferFormat, SwapChainFlags.None);
            if (hr.Failure)
            {
                if (IsDeviceLostHResult(hr))
                {
                    Result reason = QueryDeviceRemovedReason(Device);
                    Result latchedHr = reason.Failure ? reason : hr;
                    onDeviceLost(latchedHr, "FensalirDevice.Resize");
                    throw new FensalirDeviceLostException(hr, reason, "FensalirDevice.Resize");
                }

                try
                {
                    AcquireSwapChainBuffers();
                }
                catch
                {
                    // Leave buffers null if re-acquisition fails; GetCurrentRenderTargetResource guards against null.
                }

                hr.CheckError();
            }

            Width = width;
            Height = height;
            AcquireSwapChainBuffers();
        });
    }

    /// <summary>
    /// Full GPU idle barrier. Allowed ONLY on shutdown, resize, or explicit headless readback.
    /// </summary>
    public void WaitForIdle() =>
        ExecuteUnderIdleLock(WaitForIdleLocked);

    internal void ExecuteUnderIdleLock(Action<Action<Result, string>> action)
    {
        PendingDeviceLost? pendingDeviceLost = null;
        try
        {
            lock (idleLock)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                action((reason, op) => pendingDeviceLost ??= TryLatchDeviceLostState(reason, op));
            }
        }
        finally
        {
            InvokePendingDeviceLost(pendingDeviceLost);
        }
    }

    private void WaitForIdleLocked(Action<Result, string> onDeviceLost)
    {
        WaitQueueIdleLocked(DirectQueue, onDeviceLost);
        WaitQueueIdleLocked(ComputeQueue, onDeviceLost);
    }

    private void WaitQueueIdleLocked(ID3D12CommandQueue queue, Action<Result, string> onDeviceLost)
    {
        var value = ++idleFenceValue;
        queue.Signal(idleFence, value);
        WaitForFenceBounded(
            Device,
            idleFence,
            value,
            idleEvent,
            DefaultFenceWaitTimeout,
            "FensalirDevice.WaitQueueIdle",
            onDeviceLost);
    }

    internal static void WaitForFenceBounded(
        ID3D12Device? device,
        ID3D12Fence fence,
        ulong targetValue,
        AutoResetEvent fenceEvent,
        string operation,
        Action<Result, string>? onDeviceLost = null,
        TimeSpan? timeout = null) =>
        WaitForFenceBounded(device, fence, targetValue, fenceEvent, timeout, operation, onDeviceLost);

    internal static void WaitForFenceBounded(
        ID3D12Device? device,
        ID3D12Fence fence,
        ulong targetValue,
        AutoResetEvent fenceEvent,
        TimeSpan? timeout,
        string operation,
        Action<Result, string>? onDeviceLost = null)
    {
        ArgumentNullException.ThrowIfNull(fence);
        ArgumentNullException.ThrowIfNull(fenceEvent);

        WaitForFenceBoundedCore(
            () => fence.CompletedValue,
            (val, handle) => fence.SetEventOnCompletion(val, handle),
            () => QueryDeviceRemovedReason(device),
            targetValue,
            fenceEvent,
            timeout,
            operation,
            onDeviceLost);
    }

    internal static void WaitForFenceBoundedCore(
        Func<ulong> getCompletedValue,
        Action<ulong, IntPtr> setEventOnCompletion,
        Func<Result> queryDeviceRemovedReason,
        ulong targetValue,
        AutoResetEvent fenceEvent,
        TimeSpan? timeout,
        string operation,
        Action<Result, string>? onDeviceLost = null)
    {
        ArgumentNullException.ThrowIfNull(getCompletedValue);
        ArgumentNullException.ThrowIfNull(setEventOnCompletion);
        ArgumentNullException.ThrowIfNull(queryDeviceRemovedReason);
        ArgumentNullException.ThrowIfNull(fenceEvent);

        TimeSpan effectiveTimeout = timeout ?? DefaultFenceWaitTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Fence wait timeout must be positive.");
        }

        ulong completed = getCompletedValue();
        if (completed == ulong.MaxValue)
        {
            Result reason = queryDeviceRemovedReason();
            Result hr = reason.Failure ? reason : Vortice.DXGI.ResultCode.DeviceRemoved;
            onDeviceLost?.Invoke(hr, operation);
            throw new FensalirDeviceLostException(hr, reason, operation);
        }

        if (completed >= targetValue)
        {
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            TimeSpan remaining = effectiveTimeout - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            SafeWaitHandle waitHandle = fenceEvent.SafeWaitHandle;
            bool addedRef = false;
            try
            {
                waitHandle.DangerousAddRef(ref addedRef);
                setEventOnCompletion(targetValue, waitHandle.DangerousGetHandle());
            }
            catch (SharpGenException ex) when (IsDeviceLostHResult(ex.ResultCode) || getCompletedValue() == ulong.MaxValue)
            {
                Result reason = queryDeviceRemovedReason();
                Result hr = reason.Failure ? reason : ex.ResultCode;
                onDeviceLost?.Invoke(hr, operation);
                throw new FensalirDeviceLostException(hr, reason, operation, innerException: ex);
            }
            finally
            {
                if (addedRef)
                {
                    waitHandle.DangerousRelease();
                }
            }

            int waitMs = (int)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1.0, int.MaxValue);
            bool signaled = fenceEvent.WaitOne(waitMs);
            completed = getCompletedValue();
            if (completed == ulong.MaxValue)
            {
                Result reason = queryDeviceRemovedReason();
                Result hr = reason.Failure ? reason : Vortice.DXGI.ResultCode.DeviceRemoved;
                onDeviceLost?.Invoke(hr, operation);
                throw new FensalirDeviceLostException(hr, reason, operation);
            }

            if (completed >= targetValue)
            {
                return;
            }

            if (!signaled && stopwatch.Elapsed >= effectiveTimeout)
            {
                break;
            }
        }

        // Final re-check after deadline expiration to close any completion race.
        completed = getCompletedValue();
        if (completed != ulong.MaxValue && completed >= targetValue)
        {
            return;
        }

        {
            Result reason = queryDeviceRemovedReason();
            Result hr = reason.Failure
                ? reason
                : (completed == ulong.MaxValue ? Vortice.DXGI.ResultCode.DeviceRemoved : WaitTimeoutHResult);
            onDeviceLost?.Invoke(hr, operation);
            string detail = completed == ulong.MaxValue
                ? $"Fence wait failed (completed={completed}, target={targetValue}) during '{operation}' (DeviceRemovedReason={reason})."
                : $"Timed out after {effectiveTimeout.TotalMilliseconds:0.###} ms waiting for fence value {targetValue} (completed={completed}) during '{operation}' (DeviceRemovedReason={reason}).";
            throw new FensalirDeviceLostException(hr, reason, operation, detail);
        }
    }

    internal static Result QueryDeviceRemovedReason(ID3D12Device? device)
    {
        if (device is null)
        {
            return Vortice.DXGI.ResultCode.DeviceRemoved;
        }

        try
        {
            return device.DeviceRemovedReason;
        }
        catch (SharpGenException ex)
        {
            return ex.ResultCode;
        }
        catch
        {
            return Vortice.DXGI.ResultCode.DeviceRemoved;
        }
    }

    private static bool IsDeviceLostHResult(Result hr) =>
        hr == Vortice.DXGI.ResultCode.DeviceRemoved ||
        hr == Vortice.DXGI.ResultCode.DeviceReset ||
        hr == Vortice.DXGI.ResultCode.DeviceHung ||
        hr == Vortice.DXGI.ResultCode.DriverInternalError;

    private PendingDeviceLost? TryLatchDeviceLostState(Result reason, string operation)
    {
        if (Interlocked.Exchange(ref deviceLostRaised, 1) == 0)
        {
            Volatile.Write(ref deviceRemovedReasonCode, reason.Code);
            isDeviceLost = true;
            return new PendingDeviceLost(reason, operation);
        }

        var spinner = new SpinWait();
        while (!isDeviceLost)
        {
            spinner.SpinOnce();
        }

        return null;
    }

    private void InvokePendingDeviceLost(PendingDeviceLost? pending)
    {
        if (pending is { } latched)
        {
            DeviceLost?.Invoke(latched.Reason, latched.Operation);
        }
    }

    private void LatchDeviceLost(Result reason, string operation) =>
        InvokePendingDeviceLost(TryLatchDeviceLostState(reason, operation));

    /// <summary>
    /// Drains any D3D12 debug layer validation errors/corruption messages recorded since the last call.
    /// </summary>
    public IReadOnlyList<string> DrainValidationErrors()
    {
        if (infoQueue is null)
        {
            return [];
        }

        var errors = new List<string>();
        var count = infoQueue.NumStoredMessagesAllowedByRetrievalFilter;
        for (ulong i = 0; i < count; i++)
        {
            var msg = infoQueue.GetMessage(i);
            if (msg.Severity is MessageSeverity.Error or MessageSeverity.Corruption)
            {
                errors.Add($"[{msg.Severity}] {msg.Description}");
            }
        }

        infoQueue.ClearStoredMessages();
        return errors;
    }

    private void CreateHeadlessResources(uint width, uint height)
    {
        var texDesc = ResourceDescription.Texture2D(
            BackBufferFormat,
            width,
            height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.AllowRenderTarget);
        var clearValue = new ClearValue(BackBufferFormat, new Vortice.Mathematics.Color4(0f, 0f, 0f, 1f));
        var targetResource = Device.CreateCommittedResource(
            HeapType.Default,
            texDesc,
            ResourceStates.RenderTarget,
            clearValue);
        var newTarget = new D3D12TrackedResource(targetResource, ResourceStates.RenderTarget, "Fensalir.HeadlessTarget");

        var unalignedRowPitch = (ulong)width * 4UL;
        var newReadbackRowPitch = (unalignedRowPitch + 255UL) & ~255UL;
        var newReadbackSizeBytes = newReadbackRowPitch * height;
        ID3D12Resource? newReadback = null;
        try
        {
            newReadback = Device.CreateCommittedResource(
                HeapType.Readback,
                ResourceDescription.Buffer(newReadbackSizeBytes),
                ResourceStates.CopyDest,
                null);
            newReadback.Name = "Fensalir.HeadlessReadback";
        }
        catch
        {
            newReadback?.Dispose();
            newTarget.Dispose();
            throw;
        }

        headlessTarget?.Dispose();
        readbackBuffer?.Dispose();
        headlessTarget = newTarget;
        readbackBuffer = newReadback;
        readbackRowPitch = newReadbackRowPitch;
        readbackSizeBytes = newReadbackSizeBytes;
        Device.CreateRenderTargetView(targetResource, null, rtvHeap.GetCPUDescriptorHandleForHeapStart());
    }

    private void AcquireSwapChainBuffers()
    {
        var rtvHandle = rtvHeap.GetCPUDescriptorHandleForHeapStart();
        for (var i = 0; i < SwapChainBufferCount; i++)
        {
            var buffer = swapChain!.GetBuffer<ID3D12Resource>((uint)i);
            buffer.Name = $"Fensalir.BackBuffer[{i}]";
            swapChainBuffers[i] = buffer;
            Device.CreateRenderTargetView(buffer, null, rtvHandle);
            rtvHandle += (int)rtvDescriptorSize;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        PendingDeviceLost? pendingDeviceLost = null;
        try
        {
            lock (idleLock)
            {
                try
                {
                    WaitForIdleLocked((reason, op) => pendingDeviceLost ??= TryLatchDeviceLostState(reason, op));
                }
                catch
                {
                    // Device may already be lost during teardown.
                }

                headlessTarget?.Dispose();
                headlessTarget = null;
                readbackBuffer?.Dispose();
                readbackBuffer = null;
                captureReadbackBuffer?.Dispose();
                captureReadbackBuffer = null;
                for (var i = 0; i < swapChainBuffers.Length; i++)
                {
                    swapChainBuffers[i]?.Dispose();
                    swapChainBuffers[i] = null;
                }

                idleFence.Dispose();
                idleEvent.Dispose();
                rtvHeap.Dispose();
                swapChain?.Dispose();
                factory?.Dispose();
                infoQueue?.Dispose();
                ComputeQueue.Dispose();
                DirectQueue.Dispose();
                Device.Dispose();
            }
        }
        finally
        {
            InvokePendingDeviceLost(pendingDeviceLost);
            Interlocked.Decrement(ref liveDeviceCount);
        }
    }
}
