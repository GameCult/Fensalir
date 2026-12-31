using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.Direct3D12.Debug;
using Vortice.DXGI;
using static Vortice.Direct3D12.D3D12;
using static Vortice.DXGI.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Owns the D3D12 device (SM 6.6 required), Direct + Async Compute queues,
/// and either a windowed DXGI swap chain or a pure headless offscreen target + readback buffer.
/// </summary>
public sealed unsafe class FensalirDevice : IDisposable
{
    public const int SwapChainBufferCount = 3;
    public const Format BackBufferFormat = Format.B8G8R8A8_UNorm;

    private static readonly object DeviceCreationLock = new();

    private readonly IDXGIFactory4? factory;
    private readonly IDXGISwapChain3? swapChain;
    private readonly ID3D12InfoQueue? infoQueue;
    private readonly ID3D12DescriptorHeap rtvHeap;
    private readonly uint rtvDescriptorSize;
    private readonly ID3D12Resource?[] swapChainBuffers = new ID3D12Resource?[SwapChainBufferCount];
    private readonly ID3D12Fence idleFence;
    private readonly AutoResetEvent idleEvent = new(false);
    private ulong idleFenceValue;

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
    }

    public ID3D12Device Device { get; }

    public ID3D12CommandQueue DirectQueue { get; }

    public ID3D12CommandQueue ComputeQueue { get; }

    public ShaderModel HighestShaderModel { get; }

    public string AdapterDescription { get; }

    public bool DebugLayerEnabled { get; }

    public bool GpuBasedValidationEnabled { get; }

    public bool IsHeadless { get; }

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
        var debugEnabled = false;
        var gbvEnabled = false;
        if (enableDebugLayer)
        {
            if (D3D12GetDebugInterface(out ID3D12Debug? debug).Success && debug is not null)
            {
                using (debug)
                {
                    debug.EnableDebugLayer();
                    debugEnabled = true;

                    using var debug1 = debug.QueryInterfaceOrNull<ID3D12Debug1>();
                    if (debug1 is not null)
                    {
                        debug1.SetEnableGPUBasedValidation(enableGpuBasedValidation);
                        gbvEnabled = enableGpuBasedValidation;
                    }
                }
            }
        }

        using var factoryBase = CreateDXGIFactory2<IDXGIFactory4>(debugEnabled);
        if (factoryBase is null)
        {
            throw new InvalidOperationException("Failed to create IDXGIFactory4.");
        }

        ID3D12Device? device = null;
        var adapterDescription = "Unknown";

        // Prefer first hardware adapter supporting D3D_FEATURE_LEVEL_12_0.
        for (uint i = 0; factoryBase.EnumAdapters1(i, out var adapter).Success; i++)
        {
            using (adapter)
            {
                var desc = adapter.Description1;
                if ((desc.Flags & AdapterFlags.Software) != 0)
                {
                    continue;
                }

                if (D3D12CreateDevice(adapter, FeatureLevel.Level_12_0, out ID3D12Device? candidate).Success && candidate is not null)
                {
                    device = candidate;
                    adapterDescription = desc.Description;
                    break;
                }
            }
        }

        // Fallback to WARP software adapter if no hardware D3D12 adapter is available.
        if (device is null)
        {
            if (factoryBase.EnumWarpAdapter(out IDXGIAdapter1? warpAdapter).Success && warpAdapter is not null)
            {
                using (warpAdapter)
                {
                    if (D3D12CreateDevice(warpAdapter, FeatureLevel.Level_12_0, out ID3D12Device? candidate).Success && candidate is not null)
                    {
                        device = candidate;
                        adapterDescription = warpAdapter.Description1.Description + " (WARP)";
                    }
                }
            }
        }

        if (device is null)
        {
            throw new NotSupportedException("No D3D12 adapter supporting FeatureLevel 12.0 was found.");
        }

        // Enforce Shader Model 6.6 minimum (required for ResourceDescriptorHeap / SamplerDescriptorHeap).
        var smData = new FeatureDataShaderModel { HighestShaderModel = ShaderModel.Model6_6 };
        var smSupported = device.CheckFeatureSupport(Vortice.Direct3D12.Feature.ShaderModel, ref smData);
        if (!smSupported || smData.HighestShaderModel < ShaderModel.Model6_6)
        {
            var found = smData.HighestShaderModel;
            device.Dispose();
            throw new NotSupportedException(
                $"Fensalir v2 requires Shader Model 6.6+ for bindless descriptor heaps. " +
                $"Adapter '{adapterDescription}' CheckFeatureSupport={smSupported}, HighestShaderModel={found}.");
        }

        ID3D12InfoQueue? infoQueue = null;
        if (debugEnabled)
        {
            infoQueue = device.QueryInterfaceOrNull<ID3D12InfoQueue>();
        }

        var directQueue = device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct));
        directQueue.Name = "Fensalir.DirectQueue";

        var computeQueue = device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Compute));
        computeQueue.Name = "Fensalir.ComputeQueue";

        IDXGIFactory4? retainedFactory = null;
        IDXGISwapChain3? swapChain = null;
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
            smData.HighestShaderModel,
            adapterDescription,
            debugEnabled,
            gbvEnabled,
            infoQueue,
            retainedFactory,
            swapChain,
            width,
            height);
    }

    public CpuDescriptorHandle GetCurrentRtv()
    {
        var handle = rtvHeap.GetCPUDescriptorHandleForHeapStart();
        return handle + CurrentBackBufferIndex * (int)rtvDescriptorSize;
    }

    public ID3D12Resource GetCurrentRenderTargetResource()
    {
        if (IsHeadless)
        {
            return headlessTarget!.Resource;
        }

        return swapChainBuffers[CurrentBackBufferIndex]!;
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
        swapChain?.Present(syncInterval, PresentFlags.None);
    }

    public void Resize(uint width, uint height)
    {
        width = Math.Max(1u, width);
        height = Math.Max(1u, height);
        if (width == Width && height == Height)
        {
            return;
        }

        WaitForIdle();
        Width = width;
        Height = height;

        captureReadbackBuffer?.Dispose();
        captureReadbackBuffer = null;
        captureWidth = 0;
        captureHeight = 0;

        if (IsHeadless)
        {
            headlessTarget?.Dispose();
            headlessTarget = null;
            readbackBuffer?.Dispose();
            readbackBuffer = null;
            CreateHeadlessResources(width, height);
            return;
        }

        for (var i = 0; i < swapChainBuffers.Length; i++)
        {
            swapChainBuffers[i]?.Dispose();
            swapChainBuffers[i] = null;
        }

        swapChain!.ResizeBuffers(SwapChainBufferCount, width, height, BackBufferFormat, SwapChainFlags.None);
        AcquireSwapChainBuffers();
    }

    /// <summary>
    /// Full GPU idle barrier. Allowed ONLY on shutdown, resize, or explicit headless readback.
    /// </summary>
    public void WaitForIdle()
    {
        WaitQueueIdle(DirectQueue);
        WaitQueueIdle(ComputeQueue);
    }

    private void WaitQueueIdle(ID3D12CommandQueue queue)
    {
        var value = ++idleFenceValue;
        queue.Signal(idleFence, value);
        if (idleFence.CompletedValue < value)
        {
            idleFence.SetEventOnCompletion(value, idleEvent);
            idleEvent.WaitOne();
        }
    }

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
        headlessTarget = new D3D12TrackedResource(targetResource, ResourceStates.RenderTarget, "Fensalir.HeadlessTarget");
        Device.CreateRenderTargetView(targetResource, null, rtvHeap.GetCPUDescriptorHandleForHeapStart());

        var unalignedRowPitch = (ulong)width * 4UL;
        readbackRowPitch = (unalignedRowPitch + 255UL) & ~255UL;
        readbackSizeBytes = readbackRowPitch * height;
        readbackBuffer = Device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(readbackSizeBytes),
            ResourceStates.CopyDest,
            null);
        readbackBuffer.Name = "Fensalir.HeadlessReadback";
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
        try
        {
            WaitForIdle();
        }
        catch
        {
            // Device may already be lost during teardown.
        }

        headlessTarget?.Dispose();
        readbackBuffer?.Dispose();
        captureReadbackBuffer?.Dispose();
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
