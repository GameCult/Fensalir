using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace Fensalir.D3D12;

/// <summary>
/// Concrete <see cref="IFrameEncoder"/> owning a single reusable direct graphics command list
/// per frame loop, managing backbuffer Present/RenderTarget transitions and compute waits.
/// </summary>
public sealed class D3D12FrameEncoder : IFrameEncoder, IDisposable
{
    private readonly ID3D12GraphicsCommandList directCommandList;
    private FrameRing.FrameSlot? currentSlot;
    private ID3D12Resource? backBuffer;
    private CpuDescriptorHandle backBufferRtv;
    private FrameContext context;
    private bool inFrame;
    private bool disposed;

    public D3D12FrameEncoder(
        FensalirDevice device,
        BindlessHeap bindless,
        AsyncComputeQueue asyncCompute,
        ID3D12CommandAllocator initialDirectAllocator)
    {
        Device = device ?? throw new ArgumentNullException(nameof(device));
        Bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        AsyncCompute = asyncCompute ?? throw new ArgumentNullException(nameof(asyncCompute));
        ArgumentNullException.ThrowIfNull(initialDirectAllocator);

        directCommandList = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Direct,
            initialDirectAllocator);
        directCommandList.Name = "Fensalir.DirectFrameCommandList";
        directCommandList.Close();
    }

    public FensalirDevice Device { get; }

    public BindlessHeap Bindless { get; }

    public AsyncComputeQueue AsyncCompute { get; }

    public FrameRing.FrameSlot Slot =>
        currentSlot ?? throw new InvalidOperationException("D3D12FrameEncoder.Slot is only valid between BeginFrame and EndFrame.");

    public ID3D12GraphicsCommandList DirectCommandList =>
        inFrame ? directCommandList : throw new InvalidOperationException("D3D12FrameEncoder.DirectCommandList is only valid between BeginFrame and EndFrame.");

    public ID3D12Resource BackBuffer =>
        backBuffer ?? throw new InvalidOperationException("D3D12FrameEncoder.BackBuffer is only valid between BeginFrame and EndFrame.");

    public CpuDescriptorHandle BackBufferRtv =>
        inFrame ? backBufferRtv : throw new InvalidOperationException("D3D12FrameEncoder.BackBufferRtv is only valid between BeginFrame and EndFrame.");

    public FrameContext Context => context;

    public void BeginFrame(FrameRing.FrameSlot slot, FrameContext frameContext)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(slot);
        if (inFrame)
        {
            throw new InvalidOperationException("BeginFrame cannot be called while a frame is already open.");
        }

        currentSlot = slot;
        context = frameContext;
        backBuffer = Device.GetCurrentRenderTargetResource();
        backBufferRtv = Device.GetCurrentRtv();
        inFrame = true;

        directCommandList.Reset(slot.DirectAllocator, null);
        Bindless.Bind(directCommandList);
        directCommandList.SetGraphicsRootSignature(Bindless.RootSignature);

        if (!Device.IsHeadless)
        {
            directCommandList.ResourceBarrierTransition(backBuffer, ResourceStates.Present, ResourceStates.RenderTarget);
        }

        directCommandList.ClearRenderTargetView(backBufferRtv, new Color4(0f, 0f, 0f, 1f));
    }

    public void FlushDirectCommandList()
    {
        EnsureInFrame();
        directCommandList.Close();
        Device.DirectQueue.ExecuteCommandList(directCommandList);

        directCommandList.Reset(currentSlot!.DirectAllocator, null);
        Bindless.Bind(directCommandList);
        directCommandList.SetGraphicsRootSignature(Bindless.RootSignature);
    }

    public void WaitForCompute(ComputeToken token)
    {
        EnsureInFrame();
        if (!token.IsValid)
        {
            return;
        }

        FlushDirectCommandList();
        AsyncCompute.WaitOnDirectQueue(token);
    }

    public void ClearColor(float r, float g, float b, float a = 1.0f)
    {
        EnsureInFrame();
        directCommandList.ClearRenderTargetView(backBufferRtv, new Color4(r, g, b, a));
    }

    public void EndFrame(Action<ID3D12GraphicsCommandList>? beforeClose = null)
    {
        EnsureInFrame();
        try
        {
            beforeClose?.Invoke(directCommandList);

            if (!Device.IsHeadless)
            {
                directCommandList.ResourceBarrierTransition(backBuffer!, ResourceStates.RenderTarget, ResourceStates.Present);
            }

            directCommandList.Close();
            Device.DirectQueue.ExecuteCommandList(directCommandList);
        }
        finally
        {
            inFrame = false;
            currentSlot = null;
            backBuffer = null;
            backBufferRtv = default;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        inFrame = false;
        currentSlot = null;
        backBuffer = null;
        directCommandList.Dispose();
    }

    private void EnsureInFrame()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!inFrame)
        {
            throw new InvalidOperationException("Operation requires an active frame between BeginFrame and EndFrame.");
        }
    }
}
