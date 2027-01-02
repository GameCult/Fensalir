using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using SharpGen.Runtime;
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

    [Fact]
    [Trait("Category", "Cpu")]
    public void BindlessHandles_DefaultIsInvalid_ZeroIsValid_MaxIsInvalid_AndSizeIs4Bytes()
    {
        Assert.Equal(4, Unsafe.SizeOf<BindlessSrv>());
        Assert.Equal(4, Unsafe.SizeOf<BindlessUav>());
        Assert.Equal(4, Unsafe.SizeOf<BindlessSampler>());

        BindlessSrv defaultSrv = default;
        Assert.False(defaultSrv.IsValid);
        Assert.Equal(BindlessSrv.InvalidIndex, defaultSrv.Index);
        Assert.Equal(BindlessSrv.Invalid, defaultSrv);
        Assert.Equal(new BindlessSrv(uint.MaxValue), defaultSrv);
        Assert.Equal("BindlessSrv(Invalid)", defaultSrv.ToString());

        var zeroSrv = new BindlessSrv(0u);
        Assert.True(zeroSrv.IsValid);
        Assert.Equal(0u, zeroSrv.Index);
        zeroSrv.Deconstruct(out var srvIdx);
        Assert.Equal(0u, srvIdx);
        Assert.Equal("BindlessSrv(0)", zeroSrv.ToString());

        BindlessUav defaultUav = default;
        Assert.False(defaultUav.IsValid);
        Assert.Equal(BindlessUav.InvalidIndex, defaultUav.Index);
        Assert.Equal(BindlessUav.Invalid, defaultUav);
        Assert.Equal(new BindlessUav(uint.MaxValue), defaultUav);
        Assert.Equal("BindlessUav(Invalid)", defaultUav.ToString());

        var zeroUav = new BindlessUav(0u);
        Assert.True(zeroUav.IsValid);
        Assert.Equal(0u, zeroUav.Index);
        zeroUav.Deconstruct(out var uavIdx);
        Assert.Equal(0u, uavIdx);
        Assert.Equal("BindlessUav(0)", zeroUav.ToString());

        BindlessSampler defaultSampler = default;
        Assert.False(defaultSampler.IsValid);
        Assert.Equal(BindlessSampler.InvalidIndex, defaultSampler.Index);
        Assert.Equal(BindlessSampler.Invalid, defaultSampler);
        Assert.Equal(new BindlessSampler(uint.MaxValue), defaultSampler);
        Assert.Equal("BindlessSampler(Invalid)", defaultSampler.ToString());

        var zeroSampler = new BindlessSampler(0u);
        Assert.True(zeroSampler.IsValid);
        Assert.Equal(0u, zeroSampler.Index);
        zeroSampler.Deconstruct(out var smpIdx);
        Assert.Equal(0u, smpIdx);
        Assert.Equal("BindlessSampler(0)", zeroSampler.ToString());
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void FrameLightingDataGpu_DefaultConstructor_InitializesAll12SrvsToInvalid()
    {
        Assert.Equal(160, Unsafe.SizeOf<FrameLightingDataGpu>());
        Assert.Equal(160, Marshal.SizeOf<FrameLightingDataGpu>());

        var fl = new FrameLightingDataGpu();
        Assert.Equal(BindlessSrv.InvalidIndex, fl.IrradianceSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, fl.PmremSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, fl.BrdfLutSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, fl.ShadowDataSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, fl.AoSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, fl.ContactShadowSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, fl.LightBufferSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, fl.TileLightHeaderSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, fl.TileLightIndicesSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, fl.SkyVisSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, fl.HeightOccSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, fl.ZoneTintSrv);
        Assert.Equal(1.0f, fl.ZoneSkyBoost);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void BindlessHeap_DeferredRetirement_HoldsSlotsUntilDrain_RejectsDoubleRetire_AndFlushesOnDispose()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: true, enableGpuBasedValidation: true);
        Assert.True(device.GpuBasedValidationEnabled);
        using var tex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 16, 16, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.Common);

        var trackerOnDrain = new TrackingDisposable();
        var trackerOnDispose = new TrackingDisposable();

        using (var heap = new BindlessHeap(device.Device))
        {
            Assert.False(heap.IsDeferredRetirementActive);

            using (var frameRing = new FrameRing(device.Device, frameCount: 3, bindless: heap))
            {
                Assert.True(heap.IsDeferredRetirementActive);
                Assert.Throws<InvalidOperationException>(() => new FrameRing(device.Device, frameCount: 3, bindless: heap));

                var srv = heap.AllocateSrv(tex);
                var uav = heap.AllocateUav(tex);
                var smp = heap.AllocateSampler(SamplerDescription.LinearClamp);
                Assert.Equal(2, heap.LiveResourceCount);
                Assert.Equal(1, heap.LiveSamplerCount);

                // Frame 0: retire slots & object via both Free() and Retire().
                _ = frameRing.BeginFrame();
                heap.Free(srv);
                heap.Retire(uav);
                heap.Free(smp);
                heap.RetireResource(trackerOnDrain);

                Assert.Equal(0, heap.LiveResourceCount);
                Assert.Equal(0, heap.LiveSamplerCount);
                Assert.Equal(2, heap.PendingResourceRetirementCount);
                Assert.Equal(1, heap.PendingSamplerRetirementCount);
                Assert.Equal(1, heap.PendingObjectRetirementCount);
                Assert.False(trackerOnDrain.Disposed);

                // Double-retire and double-free must throw synchronously.
                Assert.Throws<InvalidOperationException>(() => heap.Retire(srv));
                Assert.Throws<InvalidOperationException>(() => heap.Free(uav));
                Assert.Throws<InvalidOperationException>(() => heap.Retire(smp));

                // Next allocations must NOT reuse retired slots while still pending.
                var freshSrv = heap.AllocateSrv(tex);
                var freshSmp = heap.AllocateSampler(SamplerDescription.PointClamp);
                Assert.NotEqual(srv.Index, freshSrv.Index);
                Assert.NotEqual(uav.Index, freshSrv.Index);
                Assert.NotEqual(smp.Index, freshSmp.Index);

                frameRing.EndFrame(device.DirectQueue);

                // Frames 1 and 2 advance without draining slot 0 yet.
                _ = frameRing.BeginFrame();
                frameRing.EndFrame(device.DirectQueue);

                _ = frameRing.BeginFrame();
                frameRing.EndFrame(device.DirectQueue);

                // Frame 3 wraps back to slot 0, waits on frame 0's fence, and drains completed retirements.
                _ = frameRing.BeginFrame();
                Assert.Equal(0, heap.PendingResourceRetirementCount);
                Assert.Equal(0, heap.PendingSamplerRetirementCount);
                Assert.Equal(0, heap.PendingObjectRetirementCount);
                Assert.True(trackerOnDrain.Disposed);

                // Now the drained slots are back on the free-list and reused.
                var reusedSrv = heap.AllocateSrv(tex);
                var reusedSmp = heap.AllocateSampler(SamplerDescription.LinearClamp);
                Assert.True(reusedSrv.Index == srv.Index || reusedSrv.Index == uav.Index);
                Assert.Equal(smp.Index, reusedSmp.Index);

                // Retire one more object without ending/draining to verify BindlessHeap.Dispose flushes all remaining.
                heap.Retire(freshSrv);
                heap.Retire(reusedSrv);
                heap.Retire(freshSmp);
                heap.Retire(reusedSmp);
                heap.RetireResource(trackerOnDispose);
                Assert.False(trackerOnDispose.Disposed);
                frameRing.EndFrame(device.DirectQueue);
            }

            // FrameRing.Dispose detaches owner without flushing uncompleted retirements.
            Assert.False(heap.IsDeferredRetirementActive);
            Assert.False(trackerOnDispose.Disposed);

            device.WaitForIdle();
        }

        // BindlessHeap.Dispose flushes all pending/sealed retirements.
        Assert.True(trackerOnDispose.Disposed);
        Assert.Empty(device.DrainValidationErrors());
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void HiZPyramidPass_MidFrameResize_DefersRetirementAndPassesGbv()
    {
        using var device = FensalirDevice.CreateHeadless(128, 128, enableDebugLayer: true, enableGpuBasedValidation: true);
        Assert.True(device.GpuBasedValidationEnabled);
        using var heap = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, frameCount: 3, bindless: heap);
        using var hiZ = new HiZPyramidPass(device, heap, 128, 128);

        var depthDesc128 = ResourceDescription.Texture2D(Format.R32_Float, 128, 128, 1, 1);
        using var depthTex128 = new D3D12TrackedResource(
            device.Device.CreateCommittedResource(HeapType.Default, depthDesc128, ResourceStates.NonPixelShaderResource),
            ResourceStates.NonPixelShaderResource,
            "TestDepth128");

        var depthDesc64 = ResourceDescription.Texture2D(Format.R32_Float, 64, 64, 1, 1);
        using var depthTex64 = new D3D12TrackedResource(
            device.Device.CreateCommittedResource(HeapType.Default, depthDesc64, ResourceStates.NonPixelShaderResource),
            ResourceStates.NonPixelShaderResource,
            "TestDepth64");

        var slot0 = frameRing.BeginFrame();
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot0.DirectAllocator))
        {
            hiZ.Build(cmd, depthTex128, 128, 128);
            // Mid-frame resize on the same command list before ExecuteCommandList: old Hi-Z textures & descriptors MUST be deferred!
            hiZ.Resize(64, 64);
            Assert.True(heap.PendingResourceRetirementCount > 0);
            Assert.True(heap.PendingObjectRetirementCount >= 2);

            hiZ.Build(cmd, depthTex64, 64, 64);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }
        frameRing.EndFrame(device.DirectQueue);

        // Advance 3 frames to exercise fence-gated drain without WaitForIdle().
        for (var f = 0; f < 3; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            hiZ.Build(cmd, depthTex64, 64, 64);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        Assert.Equal(0, heap.PendingResourceRetirementCount);
        Assert.Equal(0, heap.PendingObjectRetirementCount);

        device.WaitForIdle();
        Assert.Empty(device.DrainValidationErrors());
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void WaitForFenceBounded_ThrowsDeviceLostOnTimeout()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: false);
        using var fence = device.Device.CreateFence(0, FenceFlags.None);
        using var fenceEvent = new AutoResetEvent(false);

        var callbackCount = 0;
        var ex = Assert.Throws<FensalirDeviceLostException>(() =>
            FensalirDevice.WaitForFenceBounded(
                device.Device,
                fence,
                targetValue: 1,
                fenceEvent,
                TimeSpan.FromMilliseconds(15),
                "TimeoutTestOp",
                (_, _) => callbackCount++));

        Assert.Equal("TimeoutTestOp", ex.Operation);
        Assert.Equal(1, callbackCount);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void BindlessHeap_DisposedBeforeFrameRing_FlushesRetirementsAndAllowsFrameRingDispose()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: true);
        using var tex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 16, 16, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.Common);

        var tracker = new TrackingDisposable();
        var heap = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, frameCount: 3, bindless: heap);

        _ = frameRing.BeginFrame();
        var srv = heap.AllocateSrv(tex);
        heap.Retire(srv);
        heap.RetireResource(tracker);
        frameRing.EndFrame(device.DirectQueue);

        device.WaitForIdle();

        // Dispose BindlessHeap BEFORE FrameRing (reverse disposal order).
        heap.Dispose();
        Assert.True(tracker.Disposed);
        Assert.False(heap.IsDeferredRetirementActive);

        // Subsequent FrameRing operations and Dispose must safely no-op on the disposed BindlessHeap.
        _ = frameRing.BeginFrame();
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();
        frameRing.Dispose();

        Assert.Empty(device.DrainValidationErrors());
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void BindlessHeap_Dispose_WhenRetiredObjectThrows_StillCleansUpHeap()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: true);
        using var tex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 16, 16, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.Common);

        var throwing = new ThrowingDisposable();
        var trackerAfterThrow = new TrackingDisposable();
        var heap = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, frameCount: 3, bindless: heap);

        _ = frameRing.BeginFrame();
        var srv = heap.AllocateSrv(tex);
        heap.Retire(srv);
        heap.RetireResource(throwing);
        heap.RetireResource(trackerAfterThrow);
        frameRing.EndFrame(device.DirectQueue);

        device.WaitForIdle();

        Assert.Throws<InvalidOperationException>(() => heap.Dispose());
        Assert.True(throwing.DisposeCalled);
        Assert.True(trackerAfterThrow.Disposed);
        Assert.Equal(0, heap.PendingResourceRetirementCount);
        Assert.Equal(0, heap.PendingObjectRetirementCount);
        Assert.False(heap.IsDeferredRetirementActive);

        // Idempotent second Dispose should be a clean no-op.
        heap.Dispose();
        frameRing.Dispose();

        Assert.Empty(device.DrainValidationErrors());
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void BindlessHeap_AttachRetirementOwner_RejectsNonEmptyRetiredBatches()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: true);
        using var tex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 16, 16, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.Common);

        using var heap = new BindlessHeap(device.Device);
        var tracker = new TrackingDisposable();

        using (var frameRing = new FrameRing(device.Device, frameCount: 3, bindless: heap))
        {
            _ = frameRing.BeginFrame();
            var srv = heap.AllocateSrv(tex);
            heap.Retire(srv);
            heap.RetireResource(tracker);
            frameRing.EndFrame(device.DirectQueue);
        }

        Assert.False(heap.IsDeferredRetirementActive);
        Assert.False(tracker.Disposed);

        Assert.Throws<InvalidOperationException>(() => new FrameRing(device.Device, frameCount: 3, bindless: heap));
        Assert.False(heap.IsDeferredRetirementActive);

        device.WaitForIdle();
        heap.FlushAllRetired();
        Assert.True(tracker.Disposed);

        using (var reattachedRing = new FrameRing(device.Device, frameCount: 3, bindless: heap))
        {
            Assert.True(heap.IsDeferredRetirementActive);
        }

        Assert.Empty(device.DrainValidationErrors());
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void BindlessHeap_DrainCompletedRetirements_WaitsForComputeFenceBeforeReclaiming()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: true);
        using var tex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 16, 16, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.Common);

        using var heap = new BindlessHeap(device.Device);
        using var computeFence = device.Device.CreateFence(0, FenceFlags.None);
        var tracker = new TrackingDisposable();

        heap.AttachRetirementOwner();
        var srv = heap.AllocateSrv(tex);
        heap.Retire(srv);
        heap.RetireResource(tracker);
        heap.SealPendingRetirements(directFenceValue: 1, computeFence: computeFence, computeFenceValue: 1);

        // Direct fence completed, but compute fence has not yet reached 1: batch must remain pending.
        heap.DrainCompletedRetirements(completedDirectFenceValue: 1);
        Assert.False(tracker.Disposed);
        Assert.Equal(1, heap.PendingResourceRetirementCount);
        Assert.Equal(1, heap.PendingObjectRetirementCount);

        device.ComputeQueue.Signal(computeFence, 1);
        device.WaitForIdle();

        // Both direct and compute fences are now complete: batch reclaims.
        heap.DrainCompletedRetirements(completedDirectFenceValue: 1);
        Assert.True(tracker.Disposed);
        Assert.Equal(0, heap.PendingResourceRetirementCount);
        Assert.Equal(0, heap.PendingObjectRetirementCount);

        heap.DetachRetirementOwner();
        Assert.Empty(device.DrainValidationErrors());
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void FrameRing_Timeout_InvokesOnDeviceLostAndLatchesDeviceLost()
    {
        using (var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: false))
        {
            using var frameRing = new FrameRing(
                device.Device,
                frameCount: 2,
                fenceWaitTimeout: TimeSpan.FromMilliseconds(15),
                onDeviceLost: device.DeviceLostCallback);

            Result callbackReason = default;
            string? callbackOperation = null;
            var eventCount = 0;
            device.DeviceLost += (reason, op) =>
            {
                callbackReason = reason;
                callbackOperation = op;
                eventCount++;
            };

            var ex = Assert.Throws<FensalirDeviceLostException>(() => frameRing.WaitForFenceValue(1));
            Assert.Equal("FrameRing.WaitForFenceValue(1)", ex.Operation);
            Assert.True(device.IsDeviceLost);
            Assert.Equal(ex.HResultCode, device.DeviceRemovedReason);
            Assert.Equal(1, eventCount);
            Assert.Equal(ex.HResultCode, callbackReason);
            Assert.Equal("FrameRing.WaitForFenceValue(1)", callbackOperation);
        }

        using (var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: false))
        {
            using var frameRing = new FrameRing(
                device.Device,
                frameCount: 2,
                fenceWaitTimeout: TimeSpan.FromMilliseconds(15),
                onDeviceLost: device.DeviceLostCallback);
            using var unsignaledComputeFence = device.Device.CreateFence(0, FenceFlags.None);

            var slot0 = frameRing.BeginFrame();
            slot0.RecordComputeSubmission(unsignaledComputeFence, 1);
            frameRing.EndFrame(device.DirectQueue);

            _ = frameRing.BeginFrame();
            frameRing.EndFrame(device.DirectQueue);

            var ex = Assert.Throws<FensalirDeviceLostException>(() => frameRing.BeginFrame());
            Assert.Contains("compute", ex.Operation, StringComparison.Ordinal);
            Assert.True(device.IsDeviceLost);
            Assert.Equal(ex.HResultCode, device.DeviceRemovedReason);
        }
    }

    private sealed class TrackingDisposable : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class ThrowingDisposable : IDisposable
    {
        public bool DisposeCalled { get; private set; }

        public void Dispose()
        {
            DisposeCalled = true;
            throw new InvalidOperationException("Simulated retirement disposal failure.");
        }
    }
}
