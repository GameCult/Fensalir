using Fensalir.Contracts;
using Vortice.Direct3D12;
using static Vortice.Direct3D12.D3D12;

namespace Fensalir.D3D12;

/// <summary>
/// Single shader-visible CBV_SRV_UAV descriptor heap (65,536 slots),
/// single shader-visible Sampler heap (256 slots),
/// and single Root Signature v1.1 with 32-bit root constants ONLY (zero descriptor tables).
/// </summary>
public sealed class BindlessHeap : IDisposable
{
    public const uint MaxResourceDescriptors = 65_536;
    public const uint MaxSamplerDescriptors = 256;
    public const uint RootConstantCount = 32;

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
    private readonly bool[] liveResources = new bool[MaxResourceDescriptors];
    private readonly bool[] liveSamplers = new bool[MaxSamplerDescriptors];
    private readonly object sync = new();
    private uint nextResourceIndex;
    private uint nextSamplerIndex;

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

    public int LiveResourceCount
    {
        get
        {
            lock (sync)
            {
                return (int)nextResourceIndex - freeResources.Count;
            }
        }
    }

    public int LiveSamplerCount
    {
        get
        {
            lock (sync)
            {
                return (int)nextSamplerIndex - freeSamplers.Count;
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
            ReleaseResourceSlot(index);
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
            ReleaseResourceSlot(index);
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
            ReleaseSamplerSlot(index);
            throw;
        }
    }

    public void Free(BindlessSrv srv)
    {
        if (!srv.IsValid)
        {
            return;
        }

        ReleaseResourceSlot(srv.Index);
    }

    public void Free(BindlessUav uav)
    {
        if (!uav.IsValid)
        {
            return;
        }

        ReleaseResourceSlot(uav.Index);
    }

    public void Free(BindlessSampler sampler)
    {
        if (!sampler.IsValid)
        {
            return;
        }

        ReleaseSamplerSlot(sampler.Index);
    }

    public void Bind(ID3D12GraphicsCommandList commandList)
    {
        commandList.SetDescriptorHeaps(2, [resourceHeap, samplerHeap]);
    }

    private uint RentResourceSlot()
    {
        lock (sync)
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

            liveResources[slot] = true;
            return slot;
        }
    }

    private void ReleaseResourceSlot(uint index)
    {
        if (index >= MaxResourceDescriptors)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Resource descriptor index out of bounds.");
        }

        lock (sync)
        {
            if (index >= nextResourceIndex || !liveResources[index])
            {
                throw new InvalidOperationException(
                    $"Cannot free resource descriptor slot {index}: slot is not currently allocated.");
            }

            liveResources[index] = false;
            freeResources.Push(index);
        }
    }

    private uint RentSamplerSlot()
    {
        lock (sync)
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

            liveSamplers[slot] = true;
            return slot;
        }
    }

    private void ReleaseSamplerSlot(uint index)
    {
        if (index >= MaxSamplerDescriptors)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Sampler descriptor index out of bounds.");
        }

        lock (sync)
        {
            if (index >= nextSamplerIndex || !liveSamplers[index])
            {
                throw new InvalidOperationException(
                    $"Cannot free sampler descriptor slot {index}: slot is not currently allocated.");
            }

            liveSamplers[index] = false;
            freeSamplers.Push(index);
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
        RootSignature.Dispose();
        samplerHeap.Dispose();
        resourceHeap.Dispose();
    }
}
