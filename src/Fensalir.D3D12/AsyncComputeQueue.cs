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
    private readonly ID3D12GraphicsCommandList commandList;
    private ulong nextFenceValue = 1;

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

        commandList = device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Compute,
            initialAllocator);
        commandList.Name = "Fensalir.AsyncComputeCommandList";
        commandList.Close();
    }

    public ulong CompletedFenceValue => computeToDirectFence.CompletedValue;

    /// <summary>
    /// Records compute work on CommandListType.Compute, executes it on ComputeQueue,
    /// signals computeToDirectFence, and returns a typed <see cref="ComputeToken"/>.
    /// </summary>
    public ComputeToken Submit(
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
        computeToDirectFence.Dispose();
    }
}
