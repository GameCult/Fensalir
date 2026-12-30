using Fensalir.Contracts;
using Vortice.Direct3D12;

namespace Fensalir.D3D12;

/// <summary>
/// Owns a compute-only command list and cross-queue fence bridging the Async ComputeQueue
/// to the DirectQueue with zero CPU stall.
/// </summary>
public sealed class AsyncComputeQueue : IDisposable
{
    private readonly ID3D12CommandQueue computeQueue;
    private readonly ID3D12CommandQueue directQueue;
    private readonly ID3D12Fence computeToDirectFence;
    private readonly ID3D12Fence directToComputeFence;
    private readonly ID3D12GraphicsCommandList commandList;
    private ulong nextFenceValue = 1;
    private ulong nextDirectToComputeFenceValue = 1;

    public AsyncComputeQueue(
        ID3D12Device device,
        ID3D12CommandQueue computeQueue,
        ID3D12CommandQueue directQueue,
        ID3D12CommandAllocator initialAllocator)
    {
        this.computeQueue = computeQueue;
        this.directQueue = directQueue;

        computeToDirectFence = device.CreateFence(0, FenceFlags.None);
        computeToDirectFence.Name = "Fensalir.ComputeToDirectFence";

        directToComputeFence = device.CreateFence(0, FenceFlags.None);
        directToComputeFence.Name = "Fensalir.DirectToComputeFence";

        commandList = device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Compute,
            initialAllocator);
        commandList.Name = "Fensalir.AsyncComputeCommandList";
        commandList.Close();
    }

    public ulong CompletedFenceValue => computeToDirectFence.CompletedValue;

    public ID3D12Fence Fence => computeToDirectFence;

    /// <summary>
    /// Signals a GPU fence on DirectQueue so AsyncComputeQueue can wait for DirectQueue work
    /// (e.g. depth prepass) without any CPU stall.
    /// </summary>
    public ComputeToken SignalFromDirectQueue()
    {
        var tokenValue = nextDirectToComputeFenceValue++;
        directQueue.Signal(directToComputeFence, tokenValue);
        return new ComputeToken(tokenValue);
    }

    /// <summary>
    /// Records compute work on CommandListType.Compute after waiting on the GPU for a DirectQueue token,
    /// executes it on ComputeQueue, signals computeToDirectFence, and tracks the fence value on the slot.
    /// Performs ZERO CPU blocking.
    /// </summary>
    public ComputeToken SubmitAfterDirect(
        FrameRing.FrameSlot slot,
        BindlessHeap bindlessHeap,
        ComputeToken directWaitToken,
        Action<ID3D12GraphicsCommandList> record)
    {
        ArgumentNullException.ThrowIfNull(slot);
        if (directWaitToken.IsValid)
        {
            computeQueue.Wait(directToComputeFence, directWaitToken.FenceValue);
        }

        return Submit(slot, bindlessHeap, record);
    }

    /// <summary>
    /// Records compute work on CommandListType.Compute using the given <see cref="FrameRing.FrameSlot"/>,
    /// executes it on ComputeQueue, signals computeToDirectFence, records the compute fence value on the slot
    /// so <see cref="FrameRing.BeginFrame"/> cannot reset an in-flight compute allocator, and returns a typed <see cref="ComputeToken"/>.
    /// </summary>
    public ComputeToken Submit(
        FrameRing.FrameSlot slot,
        BindlessHeap bindlessHeap,
        Action<ID3D12GraphicsCommandList> record)
    {
        ArgumentNullException.ThrowIfNull(slot);
        var token = Submit(slot.ComputeAllocator, bindlessHeap, record);
        slot.RecordComputeSubmission(computeToDirectFence, token.FenceValue);
        return token;
    }

    /// <summary>
    /// Records compute work on CommandListType.Compute, executes it on ComputeQueue,
    /// signals computeToDirectFence, and returns a typed <see cref="ComputeToken"/>.
    /// </summary>
    internal ComputeToken Submit(
        ID3D12CommandAllocator computeAllocator,
        BindlessHeap bindlessHeap,
        Action<ID3D12GraphicsCommandList> record)
    {
        ArgumentNullException.ThrowIfNull(record);

        commandList.Reset(computeAllocator, null);
        bindlessHeap.Bind(commandList);
        commandList.SetComputeRootSignature(bindlessHeap.RootSignature);
        record(commandList);
        commandList.Close();

        computeQueue.ExecuteCommandList(commandList);
        var tokenValue = nextFenceValue++;
        computeQueue.Signal(computeToDirectFence, tokenValue);
        return new ComputeToken(tokenValue);
    }

    /// <summary>
    /// Instructs DirectQueue to wait on the GPU for the compute token before executing subsequent commands.
    /// Performs ZERO CPU blocking.
    /// </summary>
    public void WaitOnDirectQueue(ComputeToken token)
    {
        if (!token.IsValid)
        {
            return;
        }

        directQueue.Wait(computeToDirectFence, token.FenceValue);
    }

    public void Dispose()
    {
        commandList.Dispose();
        directToComputeFence.Dispose();
        computeToDirectFence.Dispose();
    }
}
