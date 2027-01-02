using System.Runtime.ExceptionServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using static Vortice.Direct3D12.D3D12;

namespace Fensalir.D3D12;

/// <summary>
/// Single shader-visible CBV_SRV_UAV descriptor heap (65,536 slots),
/// single shader-visible Sampler heap (256 slots),
/// and single Root Signature v1.1 with 32-bit root constants ONLY (zero descriptor tables).
/// Supports fence-deferred descriptor and resource retirement owned by a single <see cref="FrameRing"/>.
/// </summary>
public sealed class BindlessHeap : IDisposable
{
    public const uint MaxResourceDescriptors = 65_536;
    public const uint MaxSamplerDescriptors = 256;
    public const uint RootConstantCount = 32;

    private enum SlotState : byte
    {
        Free = 0,
        Live = 1,
        Retired = 2,
    }

    private sealed class PendingRetirementLists
    {
        public readonly List<uint> ResourceSlots = [];
        public readonly List<uint> SamplerSlots = [];
        public readonly List<IDisposable> Objects = [];

        public bool IsEmpty => ResourceSlots.Count == 0 && SamplerSlots.Count == 0 && Objects.Count == 0;

        public void Clear()
        {
            ResourceSlots.Clear();
            SamplerSlots.Clear();
            Objects.Clear();
        }
    }

    private readonly record struct RetiredBatch(
        ulong DirectFenceValue,
        ID3D12Fence? ComputeFence,
        ulong ComputeFenceValue,
        uint[] ResourceSlots,
        uint[] SamplerSlots,
        IDisposable[] Objects);

    private readonly ID3D12Device device;
    private readonly ID3D12DescriptorHeap resourceHeap;
    private readonly ID3D12DescriptorHeap samplerHeap;
    private readonly uint resourceIncrementSize;
    private readonly uint samplerIncrementSize;
    private readonly CpuDescriptorHandle resourceCpuStart;
    private readonly GpuDescriptorHandle resourceGpuStart;
    private readonly CpuDescriptorHandle samplerCpuStart;

    private readonly Stack<uint> freeResources = new();
    private readonly Stack<uint> freeSamplers = new();
    private readonly SlotState[] resourceStates = new SlotState[MaxResourceDescriptors];
    private readonly SlotState[] samplerStates = new SlotState[MaxSamplerDescriptors];
    private readonly PendingRetirementLists pendingCurrentFrame = new();
    private readonly Queue<RetiredBatch> retiredBatches = new();
    private readonly object syncLock = new();

    private uint nextResourceIndex;
    private uint nextSamplerIndex;
    private int liveResourceCount;
    private int liveSamplerCount;
    private int pendingResourceRetirementCount;
    private int pendingSamplerRetirementCount;
    private int pendingObjectRetirementCount;
    private bool frameEpochActive;
    private bool disposed;

    public BindlessHeap(ID3D12Device device)
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));

        resourceHeap = device.CreateDescriptorHeap(new DescriptorHeapDescription(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView,
            MaxResourceDescriptors,
            DescriptorHeapFlags.ShaderVisible));
        resourceHeap.Name = "Fensalir.BindlessResourceHeap";
        resourceIncrementSize = device.GetDescriptorHandleIncrementSize(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        resourceCpuStart = resourceHeap.GetCPUDescriptorHandleForHeapStart();
        resourceGpuStart = resourceHeap.GetGPUDescriptorHandleForHeapStart();

        samplerHeap = device.CreateDescriptorHeap(new DescriptorHeapDescription(
            DescriptorHeapType.Sampler,
            MaxSamplerDescriptors,
            DescriptorHeapFlags.ShaderVisible));
        samplerHeap.Name = "Fensalir.BindlessSamplerHeap";
        samplerIncrementSize = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.Sampler);
        samplerCpuStart = samplerHeap.GetCPUDescriptorHandleForHeapStart();

        RootSignature = CreateBindlessRootSignature(device);
    }

    public ID3D12DescriptorHeap ResourceHeap => resourceHeap;

    public ID3D12DescriptorHeap SamplerHeap => samplerHeap;

    public ID3D12RootSignature RootSignature { get; }

    public bool IsDeferredRetirementActive
    {
        get
        {
            lock (syncLock)
            {
                return frameEpochActive;
            }
        }
    }

    public int LiveResourceCount
    {
        get
        {
            lock (syncLock)
            {
                return liveResourceCount;
            }
        }
    }

    public int LiveSamplerCount
    {
        get
        {
            lock (syncLock)
            {
                return liveSamplerCount;
            }
        }
    }

    public int PendingResourceRetirementCount
    {
        get
        {
            lock (syncLock)
            {
                return pendingResourceRetirementCount;
            }
        }
    }

    public int PendingSamplerRetirementCount
    {
        get
        {
            lock (syncLock)
            {
                return pendingSamplerRetirementCount;
            }
        }
    }

    public int PendingObjectRetirementCount
    {
        get
        {
            lock (syncLock)
            {
                return pendingObjectRetirementCount;
            }
        }
    }

    public BindlessSrv AllocateSrv(ID3D12Resource resource, ShaderResourceViewDescription? desc = null)
    {
        var index = RentResourceSlot();
        try
        {
            device.CreateShaderResourceView(resource, desc, GetResourceCpuHandle(index));
            return new BindlessSrv(index);
        }
        catch
        {
            ReleaseResourceSlotImmediate(index);
            throw;
        }
    }

    public BindlessUav AllocateUav(ID3D12Resource resource, ID3D12Resource? counterResource = null, UnorderedAccessViewDescription? desc = null)
    {
        var index = RentResourceSlot();
        try
        {
            device.CreateUnorderedAccessView(resource, counterResource, desc, GetResourceCpuHandle(index));
            return new BindlessUav(index);
        }
        catch
        {
            ReleaseResourceSlotImmediate(index);
            throw;
        }
    }

    public BindlessSampler AllocateSampler(SamplerDescription desc)
    {
        var index = RentSamplerSlot();
        try
        {
            device.CreateSampler(ref desc, GetSamplerCpuHandle(index));
            return new BindlessSampler(index);
        }
        catch
        {
            ReleaseSamplerSlotImmediate(index);
            throw;
        }
    }

    public void Retire(BindlessSrv srv)
    {
        if (!srv.IsValid)
        {
            return;
        }

        RetireResourceSlot(srv.Index);
    }

    public void Retire(BindlessUav uav)
    {
        if (!uav.IsValid)
        {
            return;
        }

        RetireResourceSlot(uav.Index);
    }

    public void Retire(BindlessSampler sampler)
    {
        if (!sampler.IsValid)
        {
            return;
        }

        RetireSamplerSlot(sampler.Index);
    }

    public void RetireResource(IDisposable? resource)
    {
        if (resource is null)
        {
            return;
        }

        lock (syncLock)
        {
            pendingCurrentFrame.Objects.Add(resource);
            pendingObjectRetirementCount++;
        }
    }

    public void Free(BindlessSrv srv)
    {
        if (!srv.IsValid)
        {
            return;
        }

        FreeOrRetireResourceSlot(srv.Index);
    }

    public void Free(BindlessUav uav)
    {
        if (!uav.IsValid)
        {
            return;
        }

        FreeOrRetireResourceSlot(uav.Index);
    }

    public void Free(BindlessSampler sampler)
    {
        if (!sampler.IsValid)
        {
            return;
        }

        FreeOrRetireSamplerSlot(sampler.Index);
    }

    public void FlushAllRetired()
    {
        List<IDisposable>? objectsToDispose = null;
        lock (syncLock)
        {
            while (retiredBatches.TryDequeue(out var batch))
            {
                ReclaimBatchLocked(in batch, ref objectsToDispose);
            }

            if (!pendingCurrentFrame.IsEmpty)
            {
                foreach (var slot in pendingCurrentFrame.ResourceSlots)
                {
                    ReturnRetiredResourceSlotLocked(slot);
                }

                foreach (var slot in pendingCurrentFrame.SamplerSlots)
                {
                    ReturnRetiredSamplerSlotLocked(slot);
                }

                if (pendingCurrentFrame.Objects.Count > 0)
                {
                    objectsToDispose ??= [];
                    objectsToDispose.AddRange(pendingCurrentFrame.Objects);
                    pendingObjectRetirementCount -= pendingCurrentFrame.Objects.Count;
                }

                pendingCurrentFrame.Clear();
            }
        }

        DisposeObjects(objectsToDispose);
    }

    public void Bind(ID3D12GraphicsCommandList commandList)
    {
        commandList.SetDescriptorHeaps(2, [resourceHeap, samplerHeap]);
    }

    internal void AttachRetirementOwner()
    {
        lock (syncLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            if (frameEpochActive)
            {
                throw new InvalidOperationException(
                    "BindlessHeap already has an active FrameRing retirement owner.");
            }

            if (retiredBatches.Count > 0)
            {
                throw new InvalidOperationException(
                    "Cannot attach a FrameRing retirement owner while BindlessHeap still has un-drained retired batches; call FlushAllRetired() first.");
            }

            frameEpochActive = true;
        }
    }

    internal void DetachRetirementOwner()
    {
        lock (syncLock)
        {
            frameEpochActive = false;
        }
    }

    internal void SealPendingRetirements(ulong directFenceValue, ID3D12Fence? computeFence, ulong computeFenceValue)
    {
        lock (syncLock)
        {
            if (disposed || pendingCurrentFrame.IsEmpty)
            {
                return;
            }

            retiredBatches.Enqueue(new RetiredBatch(
                directFenceValue,
                computeFence,
                computeFenceValue,
                pendingCurrentFrame.ResourceSlots.ToArray(),
                pendingCurrentFrame.SamplerSlots.ToArray(),
                pendingCurrentFrame.Objects.ToArray()));
            pendingCurrentFrame.Clear();
        }
    }

    internal void DrainCompletedRetirements(ulong completedDirectFenceValue)
    {
        if (completedDirectFenceValue == ulong.MaxValue)
        {
            return;
        }

        List<IDisposable>? objectsToDispose = null;
        lock (syncLock)
        {
            if (disposed)
            {
                return;
            }

            while (retiredBatches.TryPeek(out var batch))
            {
                if (batch.DirectFenceValue > completedDirectFenceValue)
                {
                    break;
                }

                if (batch.ComputeFence is not null && batch.ComputeFenceValue != 0)
                {
                    var computeCompleted = batch.ComputeFence.CompletedValue;
                    if (computeCompleted == ulong.MaxValue || computeCompleted < batch.ComputeFenceValue)
                    {
                        break;
                    }
                }

                retiredBatches.Dequeue();
                ReclaimBatchLocked(in batch, ref objectsToDispose);
            }
        }

        DisposeObjects(objectsToDispose);
    }

    private uint RentResourceSlot()
    {
        lock (syncLock)
        {
            uint slot;
            if (freeResources.TryPop(out var recycled))
            {
                slot = recycled;
            }
            else
            {
                if (nextResourceIndex >= MaxResourceDescriptors)
                {
                    throw new InvalidOperationException(
                        $"Bindless resource heap exhausted ({MaxResourceDescriptors} descriptors).");
                }

                slot = nextResourceIndex++;
            }

            resourceStates[slot] = SlotState.Live;
            liveResourceCount++;
            return slot;
        }
    }

    private void ReleaseResourceSlotImmediate(uint index)
    {
        if (index >= MaxResourceDescriptors)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Resource descriptor index out of bounds.");
        }

        lock (syncLock)
        {
            ReleaseResourceSlotImmediateLocked(index);
        }
    }

    private void FreeOrRetireResourceSlot(uint index)
    {
        if (index >= MaxResourceDescriptors)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Resource descriptor index out of bounds.");
        }

        lock (syncLock)
        {
            if (frameEpochActive)
            {
                RetireResourceSlotLocked(index);
            }
            else
            {
                ReleaseResourceSlotImmediateLocked(index);
            }
        }
    }

    private void RetireResourceSlot(uint index)
    {
        if (index >= MaxResourceDescriptors)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Resource descriptor index out of bounds.");
        }

        lock (syncLock)
        {
            RetireResourceSlotLocked(index);
        }
    }

    private void ReleaseResourceSlotImmediateLocked(uint index)
    {
        if (index >= nextResourceIndex || resourceStates[index] != SlotState.Live)
        {
            throw new InvalidOperationException(
                $"Cannot free resource descriptor slot {index}: slot is not currently allocated.");
        }

        resourceStates[index] = SlotState.Free;
        liveResourceCount--;
        freeResources.Push(index);
    }

    private void RetireResourceSlotLocked(uint index)
    {
        if (index >= nextResourceIndex || resourceStates[index] != SlotState.Live)
        {
            throw new InvalidOperationException(
                $"Cannot retire resource descriptor slot {index}: slot is not currently allocated (state={resourceStates[index]}).");
        }

        resourceStates[index] = SlotState.Retired;
        liveResourceCount--;
        pendingResourceRetirementCount++;
        pendingCurrentFrame.ResourceSlots.Add(index);
    }

    private void ReturnRetiredResourceSlotLocked(uint index)
    {
        if (resourceStates[index] == SlotState.Retired)
        {
            resourceStates[index] = SlotState.Free;
            pendingResourceRetirementCount--;
            freeResources.Push(index);
        }
    }

    private uint RentSamplerSlot()
    {
        lock (syncLock)
        {
            uint slot;
            if (freeSamplers.TryPop(out var recycled))
            {
                slot = recycled;
            }
            else
            {
                if (nextSamplerIndex >= MaxSamplerDescriptors)
                {
                    throw new InvalidOperationException(
                        $"Bindless sampler heap exhausted ({MaxSamplerDescriptors} descriptors).");
                }

                slot = nextSamplerIndex++;
            }

            samplerStates[slot] = SlotState.Live;
            liveSamplerCount++;
            return slot;
        }
    }

    private void ReleaseSamplerSlotImmediate(uint index)
    {
        if (index >= MaxSamplerDescriptors)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Sampler descriptor index out of bounds.");
        }

        lock (syncLock)
        {
            ReleaseSamplerSlotImmediateLocked(index);
        }
    }

    private void FreeOrRetireSamplerSlot(uint index)
    {
        if (index >= MaxSamplerDescriptors)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Sampler descriptor index out of bounds.");
        }

        lock (syncLock)
        {
            if (frameEpochActive)
            {
                RetireSamplerSlotLocked(index);
            }
            else
            {
                ReleaseSamplerSlotImmediateLocked(index);
            }
        }
    }

    private void RetireSamplerSlot(uint index)
    {
        if (index >= MaxSamplerDescriptors)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Sampler descriptor index out of bounds.");
        }

        lock (syncLock)
        {
            RetireSamplerSlotLocked(index);
        }
    }

    private void ReleaseSamplerSlotImmediateLocked(uint index)
    {
        if (index >= nextSamplerIndex || samplerStates[index] != SlotState.Live)
        {
            throw new InvalidOperationException(
                $"Cannot free sampler descriptor slot {index}: slot is not currently allocated.");
        }

        samplerStates[index] = SlotState.Free;
        liveSamplerCount--;
        freeSamplers.Push(index);
    }

    private void RetireSamplerSlotLocked(uint index)
    {
        if (index >= nextSamplerIndex || samplerStates[index] != SlotState.Live)
        {
            throw new InvalidOperationException(
                $"Cannot retire sampler descriptor slot {index}: slot is not currently allocated (state={samplerStates[index]}).");
        }

        samplerStates[index] = SlotState.Retired;
        liveSamplerCount--;
        pendingSamplerRetirementCount++;
        pendingCurrentFrame.SamplerSlots.Add(index);
    }

    private void ReturnRetiredSamplerSlotLocked(uint index)
    {
        if (samplerStates[index] == SlotState.Retired)
        {
            samplerStates[index] = SlotState.Free;
            pendingSamplerRetirementCount--;
            freeSamplers.Push(index);
        }
    }

    private void ReclaimBatchLocked(in RetiredBatch batch, ref List<IDisposable>? objectsToDispose)
    {
        foreach (var slot in batch.ResourceSlots)
        {
            ReturnRetiredResourceSlotLocked(slot);
        }

        foreach (var slot in batch.SamplerSlots)
        {
            ReturnRetiredSamplerSlotLocked(slot);
        }

        if (batch.Objects.Length > 0)
        {
            objectsToDispose ??= [];
            objectsToDispose.AddRange(batch.Objects);
            pendingObjectRetirementCount -= batch.Objects.Length;
        }
    }

    private static void DisposeObjects(List<IDisposable>? objects)
    {
        if (objects is null || objects.Count == 0)
        {
            return;
        }

        Exception? firstException = null;
        foreach (var obj in objects)
        {
            try
            {
                obj.Dispose();
            }
            catch (Exception ex)
            {
                firstException ??= ex;
            }
        }

        if (firstException is not null)
        {
            ExceptionDispatchInfo.Throw(firstException);
        }
    }

    internal GpuDescriptorHandle GetResourceGpuHandle(uint index)
    {
        if (index >= MaxResourceDescriptors)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Resource descriptor index out of bounds.");
        }

        return resourceGpuStart + (int)(index * resourceIncrementSize);
    }

    private CpuDescriptorHandle GetResourceCpuHandle(uint index) =>
        resourceCpuStart + (int)(index * resourceIncrementSize);

    private CpuDescriptorHandle GetSamplerCpuHandle(uint index) =>
        samplerCpuStart + (int)(index * samplerIncrementSize);

    private static ID3D12RootSignature CreateBindlessRootSignature(ID3D12Device device)
    {
        // One root parameter: 32 x 32-bit root constants at register(b0, space0).
        // Zero descriptor tables — shaders index ResourceDescriptorHeap[] / SamplerDescriptorHeap[] directly.
        var parameters = new[]
        {
            new RootParameter1(new RootConstants(shaderRegister: 0, registerSpace: 0, num32BitValues: RootConstantCount), ShaderVisibility.All),
        };

        var flags = RootSignatureFlags.ConstantBufferViewShaderResourceViewUnorderedAccessViewHeapDirectlyIndexed |
                    RootSignatureFlags.SamplerHeapDirectlyIndexed;

        var versionedDesc = new VersionedRootSignatureDescription(
            new RootSignatureDescription1(flags, parameters, []));

        var rootSignature = device.CreateRootSignature(0, versionedDesc);
        rootSignature.Name = "Fensalir.BindlessRootSignatureV1_1";
        return rootSignature;
    }

    public void Dispose()
    {
        lock (syncLock)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            frameEpochActive = false;
        }

        try
        {
            FlushAllRetired();
        }
        finally
        {
            RootSignature.Dispose();
            samplerHeap.Dispose();
            resourceHeap.Dispose();
        }
    }
}
