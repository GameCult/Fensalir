using System.Numerics;
using Fensalir.D3D12;
using Fensalir.Host;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut11aProfilerAndUxTests
{
    [Fact]
    public void GpuTimestampProfiler_RecordsFinitePositiveMsOnDirectQueue_WithGbvAndZeroErrors()
    {
        using var device = FensalirDevice.CreateHeadless(512, 512, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var frameRing = new FrameRing(device.Device);
        using var profiler = new GpuTimestampProfiler(device.Device, device.DirectQueue, maxScopes: 8, frameCount: frameRing.FrameCount);

        var slot = frameRing.BeginFrame();
        profiler.BeginFrame(slot.Index);

        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
        {
            profiler.BeginScope(cmd, "ClearWork");
            var rtv = device.GetCurrentRtv();
            // Do enough clear passes to produce a measurable GPU timestamp delta on hardware or WARP.
            for (var i = 0; i < 64; i++)
            {
                cmd.ClearRenderTargetView(rtv, new Color4((i & 1) * 0.25f, 0.1f, 0.2f, 1.0f));
            }
            profiler.EndScope(cmd, "ClearWork");
            profiler.Resolve(cmd, slot.Index);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }

        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var ok = profiler.TryReadResults(slot.Index, out var msByScope);
        Assert.True(ok, "Expected TryReadResults to succeed after GPU idle.");
        Assert.True(msByScope.TryGetValue("ClearWork", out var clearMs));
        Assert.True(double.IsFinite(clearMs), $"Expected finite GPU ms, got {clearMs}.");
        Assert.True(clearMs > 0.0, $"Expected strictly positive GPU ms (> 0), got {clearMs}.");

        var errors = device.DrainValidationErrors();
        Assert.Empty(errors);
    }

    [Fact]
    public void GpuTimestampProfiler_RecordsOnComputeQueue_AndHandlesZeroScopesCleanly()
    {
        using var device = FensalirDevice.CreateHeadless(128, 128, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var frameRing = new FrameRing(device.Device);
        using var bindless = new BindlessHeap(device.Device);
        using var asyncCompute = new AsyncComputeQueue(
            device.Device, device.ComputeQueue, device.DirectQueue, frameRing.CurrentSlot.ComputeAllocator);
        using var profiler = new GpuTimestampProfiler(device.Device, device.ComputeQueue, maxScopes: 8, frameCount: frameRing.FrameCount);

        // 0 scopes must be a clean no-op.
        var slot0 = frameRing.BeginFrame();
        profiler.BeginFrame(slot0.Index);
        var token0 = asyncCompute.Submit(slot0, bindless, cmd =>
        {
            profiler.Resolve(cmd, slot0.Index);
        });
        asyncCompute.WaitOnDirectQueue(token0);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        Assert.False(profiler.TryReadResults(slot0.Index, out var emptyResults));
        Assert.Empty(emptyResults);

        // Real compute scope on Async ComputeQueue with a buffer copy workload.
        using var srcBuf = device.Device.CreateCommittedResource(
            HeapType.Default, ResourceDescription.Buffer(4 * 1024 * 1024), ResourceStates.Common, null);
        using var dstBuf = device.Device.CreateCommittedResource(
            HeapType.Default, ResourceDescription.Buffer(4 * 1024 * 1024), ResourceStates.Common, null);

        var slot1 = frameRing.BeginFrame();
        profiler.BeginFrame(slot1.Index);
        var token1 = asyncCompute.Submit(slot1, bindless, cmd =>
        {
            profiler.BeginScope(cmd, "ComputeCopy");
            cmd.CopyResource(dstBuf, srcBuf);
            profiler.EndScope(cmd, "ComputeCopy");
            profiler.Resolve(cmd, slot1.Index);
        });
        asyncCompute.WaitOnDirectQueue(token1);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        Assert.True(profiler.TryReadResults(slot1.Index, out var computeResults));
        Assert.True(computeResults.TryGetValue("ComputeCopy", out var copyMs));
        Assert.True(double.IsFinite(copyMs) && copyMs > 0.0, $"Expected finite positive compute ms, got {copyMs}.");

        var errors = device.DrainValidationErrors();
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, true, false, false, true)]
    [InlineData(false, false, true, false, true)]
    [InlineData(false, false, false, true, true)]
    [InlineData(true, false, true, true, true)]
    public void ShouldIgnoreMovementInput_BlocksMovementWhenAnyModifierHeld(
        bool lWin, bool rWin, bool alt, bool ctrl, bool expectedIgnored)
    {
        Assert.Equal(expectedIgnored, SponzaShowcaseRunner.ShouldIgnoreMovementInput(lWin, rWin, alt, ctrl));
    }

    [Fact]
    public void HangingCourtyardBowlEmitters_SitInsideActualSponzaBowlBounds()
    {
        // Actual Sponza.gltf mesh[0] prim[74] & prim[80] (node scale 0.008) bowl cavity bounds (excluding upper canopy):
        //   minY = 0.7894, maxY (top rim) = 1.0975
        //   prim[74] center XZ = (3.901, -1.765)
        //   prim[80] center XZ = (3.901,  1.154)
        const float bowlMinY = 0.7894f;
        const float bowlRimY = 1.0975f;

        var bowls = SponzaShowcaseRunner.DefaultDistantCourtyardBowls;
        Assert.Equal(2, bowls.Length);

        var expectedCenters = new[]
        {
            new Vector2(3.901f, -1.765f),
            new Vector2(3.901f,  1.154f),
        };

        for (var i = 0; i < bowls.Length; i++)
        {
            Assert.InRange(bowls[i].X, expectedCenters[i].X - 0.05f, expectedCenters[i].X + 0.05f);
            Assert.InRange(bowls[i].Z, expectedCenters[i].Y - 0.05f, expectedCenters[i].Y + 0.05f);
            // Emitter base in BuildEmitters is center.Y + 0.08f; must sit cleanly inside the bowl rim (no under-bowl spill).
            var flameBaseY = bowls[i].Y + 0.08f;
            Assert.InRange(flameBaseY, bowlMinY, bowlRimY);
        }
    }

    [Fact]
    public void CornerBasinEmittersAndVpls_SitInsideActualSponzaPrim95Bounds()
    {
        // Actual Sponza.gltf mesh[0] prim[95] (node scale 0.008) 4 carved octagonal stone corner basins:
        //   rim top Y = 1.0641, inner lip radius = 0.4345
        //   NW=(-9.6176, -3.5922), SW=(-9.6176, 3.2303), NE=(8.9576, -3.5922), SE=(8.9576, 3.2303)
        const float basinRimY = 1.0641f;
        const float innerLipRadius = 0.4345f;

        var basins = SponzaShowcaseRunner.DefaultCornerBasins;
        var bowls = SponzaShowcaseRunner.DefaultDistantCourtyardBowls;
        Assert.Equal(4, basins.Length);

        var expectedCenters = new[]
        {
            new Vector2(-9.6176f, -3.5922f),
            new Vector2(-9.6176f,  3.2303f),
            new Vector2( 8.9576f, -3.5922f),
            new Vector2( 8.9576f,  3.2303f),
        };

        var emitters = SponzaShowcaseRunner.BuildEmitters(basins, bowls);
        Assert.Equal(basins.Length * 5 + bowls.Length, emitters.Length);

        for (var i = 0; i < basins.Length; i++)
        {
            Assert.InRange(basins[i].X, expectedCenters[i].X - 0.02f, expectedCenters[i].X + 0.02f);
            Assert.InRange(basins[i].Z, expectedCenters[i].Y - 0.02f, expectedCenters[i].Y + 0.02f);
            Assert.InRange(basins[i].Y, basinRimY - 0.01f, basinRimY + 0.01f);

            // Every capsule in the 5-capsule hearth cluster must start near/below the stone rim
            // and sit inside the inner lip radius (base center + radius <= inner lip).
            var basinCenterXZ = new Vector2(basins[i].X, basins[i].Z);
            for (var k = 0; k < 5; k++)
            {
                var e = emitters[i * 5 + k];
                Assert.InRange(e.PosA.Y, basinRimY - 0.12f, basinRimY);
                var radialOffset = Vector2.Distance(new Vector2(e.PosA.X, e.PosA.Z), basinCenterXZ);
                Assert.True(radialOffset + e.RadiusA < innerLipRadius,
                    $"Basin {i} tongue {k} clips inner lip: offset={radialOffset:F3} + r={e.RadiusA:F3} >= {innerLipRadius:F3}");
            }
        }

        var vpls = SponzaShowcaseRunner.BuildBrazierVpls(basins, bowls, timeSeconds: 2.0f);
        Assert.Equal(64, vpls.Length);
    }
}
