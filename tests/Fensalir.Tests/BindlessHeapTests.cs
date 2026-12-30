using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class BindlessHeapTests
{
    [Fact]
    public void AllocatorRecyclesResourceAndSamplerSlotsInO1()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: true);
        using var heap = new BindlessHeap(device.Device);

        using var tex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 16, 16, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.Common);

        var uav0 = heap.AllocateUav(tex);
        var srv0 = heap.AllocateSrv(tex);
        var smp0 = heap.AllocateSampler(SamplerDescription.LinearClamp);

        Assert.True(uav0.IsValid);
        Assert.True(srv0.IsValid);
        Assert.NotEqual(uav0.Index, srv0.Index);
        Assert.Equal(2, heap.LiveResourceCount);
        Assert.Equal(1, heap.LiveSamplerCount);

        // Freeing returns slots to the free-list and next allocation reuses them.
        heap.Free(srv0);
        heap.Free(smp0);
        Assert.Equal(1, heap.LiveResourceCount);
        Assert.Equal(0, heap.LiveSamplerCount);

        var srv1 = heap.AllocateSrv(tex);
        var smp1 = heap.AllocateSampler(SamplerDescription.PointClamp);
        Assert.Equal(srv0.Index, srv1.Index);
        Assert.Equal(smp0.Index, smp1.Index);

        heap.Free(uav0);
        heap.Free(srv1);
        heap.Free(smp1);
        Assert.Equal(0, heap.LiveResourceCount);
        Assert.Equal(0, heap.LiveSamplerCount);

        var errors = device.DrainValidationErrors();
        Assert.Empty(errors);
    }

    [Fact]
    public void InvalidHandlesAreIgnoredOnFree()
    {
        using var device = FensalirDevice.CreateHeadless(16, 16, enableDebugLayer: false);
        using var heap = new BindlessHeap(device.Device);

        heap.Free(BindlessSrv.Invalid);
        heap.Free(BindlessUav.Invalid);
        heap.Free(BindlessSampler.Invalid);

        Assert.Equal(0, heap.LiveResourceCount);
        Assert.Equal(0, heap.LiveSamplerCount);
    }

    [Fact]
    public void DoubleFreeAndUnallocatedFreeThrow()
    {
        using var device = FensalirDevice.CreateHeadless(16, 16, enableDebugLayer: false);
        using var heap = new BindlessHeap(device.Device);

        using var tex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 8, 8, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.Common);

        var srv = heap.AllocateSrv(tex);
        var smp = heap.AllocateSampler(SamplerDescription.LinearClamp);
        heap.Free(srv);
        heap.Free(smp);

        // Double-free rejected.
        Assert.Throws<InvalidOperationException>(() => heap.Free(srv));
        Assert.Throws<InvalidOperationException>(() => heap.Free(smp));

        // Fabricated in-bounds unallocated index rejected.
        Assert.Throws<InvalidOperationException>(() => heap.Free(new BindlessSrv(42)));
        Assert.Throws<InvalidOperationException>(() => heap.Free(new BindlessSampler(42)));

        // Out-of-bounds index rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() => heap.Free(new BindlessSrv(BindlessHeap.MaxResourceDescriptors)));
        Assert.Throws<ArgumentOutOfRangeException>(() => heap.Free(new BindlessSampler(BindlessHeap.MaxSamplerDescriptors)));
    }
}
