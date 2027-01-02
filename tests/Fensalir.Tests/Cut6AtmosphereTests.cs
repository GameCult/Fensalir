using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut6AtmosphereTests
{
    [Fact]
    [Trait("Category", "Cpu")]
    public void SafeNormalizeDirection_GuardsZeroAndNonFiniteDirections()
    {
        Assert.Equal(Vector3.UnitY, AtmospherePass.SafeNormalizeDirection(Vector3.Zero));
        Assert.Equal(Vector3.UnitY, AtmospherePass.SafeNormalizeDirection(new Vector3(1e-8f, -1e-8f, 0f)));
        Assert.Equal(Vector3.UnitY, AtmospherePass.SafeNormalizeDirection(new Vector3(float.NaN, 1f, 0f)));
        Assert.Equal(Vector3.UnitY, AtmospherePass.SafeNormalizeDirection(new Vector3(0f, float.PositiveInfinity, 0f)));
        Assert.Equal(Vector3.UnitY, AtmospherePass.SafeNormalizeDirection(new Vector3(0f, 0f, float.NegativeInfinity)));
        Assert.Equal(Vector3.UnitY, AtmospherePass.SafeNormalizeDirection(new Vector3(float.MaxValue, 0f, 0f)));

        var normalized = AtmospherePass.SafeNormalizeDirection(new Vector3(3f, 4f, 0f));
        Assert.InRange(MathF.Abs(normalized.X - 0.6f), 0f, 1e-6f);
        Assert.InRange(MathF.Abs(normalized.Y - 0.8f), 0f, 1e-6f);
        Assert.Equal(0f, normalized.Z);

        Assert.Equal(Vector3.UnitY, AtmospherePreset.ClearSion(Vector3.Zero).SunDir);
        Assert.Equal(Vector3.UnitY, AtmospherePreset.ClearSion(new Vector3(float.NaN, 0f, 1f)).SunDir);
    }

    [Fact]
    public void AtmospherePass_BakesHillaireLuts_AndSkyPassMatchesNoonVsSunset()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(
            w,
            h,
            enableDebugLayer: true,
            enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var asyncCompute = new AsyncComputeQueue(
            device.Device,
            device.ComputeQueue,
            device.DirectQueue,
            frameRing.CurrentSlot.ComputeAllocator);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);

        // Noon ClearSion (~55° sun elevation)
        var noonSunDir = Vector3.Normalize(new Vector3(0.35f, 0.82f, -0.45f));
        var noonPreset = AtmospherePreset.ClearSion(noonSunDir);
        using var atmospherePass = new AtmospherePass(device, bindless, noonPreset, frameCount: frameRing.FrameCount);

        Assert.True(atmospherePass.IsDirty);
        Assert.True(pbrPass.HdrColorUav.IsValid);

        var tFootprint = GetRgba16fFootprint(AtmospherePass.TransmittanceWidth, AtmospherePass.TransmittanceHeight, out var tSize);
        var mFootprint = GetRgba16fFootprint(AtmospherePass.MultiScatteringWidth, AtmospherePass.MultiScatteringHeight, out var mSize);
        var sFootprint = GetRgba16fFootprint(AtmospherePass.SkyViewWidth, AtmospherePass.SkyViewHeight, out var sSize);
        var hdrFootprint = GetRgba16fFootprint(w, h, out var hdrSize);

        using var tReadback = CreateReadbackBuffer(device.Device, tSize);
        using var mReadback = CreateReadbackBuffer(device.Device, mSize);
        using var sNoonReadback = CreateReadbackBuffer(device.Device, sSize);
        using var sSunsetReadback = CreateReadbackBuffer(device.Device, sSize);
        using var hdrSunsetReadback = CreateReadbackBuffer(device.Device, hdrSize);

        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1.0f, 0.1f, 200f);
        var viewNoon = Matrix4x4.CreateLookAt(Vector3.Zero, new Vector3(noonSunDir.X, 0.12f, noonSunDir.Z), Vector3.UnitY);
        var viewProjNoon = viewNoon * proj;
        Assert.True(Matrix4x4.Invert(viewProjNoon, out var invViewProjNoon));

        // 1. Bake noon LUTs, read back all 3, and render noon sky frame into PbrMeshPass.HdrColor.
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct, slot.DirectAllocator);

            Assert.True(atmospherePass.RecordComputeIfDirty(cmd, slot.Index));
            Assert.False(atmospherePass.IsSlotDirty(slot.Index));
            Assert.False(atmospherePass.RecordComputeIfDirty(cmd, slot.Index));

            // Render SkyPass with depth cleared to Reverse-Z far (0.0f) so every pixel shades sky.
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0.0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
            skyPass.Record(cmd, pbrPass, invViewProjNoon, atmospherePass, noonSunDir, sunIntensity: 18f, skyExposure: 1.4f, frameSlotIndex: slot.Index);

            // Copy all 3 LUTs for numeric verification (starting from Common, restoring to Common).
            CopyLut(cmd, atmospherePass.GetTransmittanceTex(slot.Index), tReadback, tFootprint);
            CopyLut(cmd, atmospherePass.GetMultiScatteringTex(slot.Index), mReadback, mFootprint);
            CopyLut(cmd, atmospherePass.GetSkyViewTex(slot.Index), sNoonReadback, sFootprint);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 2. Switch to Sunset (~4° sun elevation) on the SAME AtmospherePass and re-bake on AsyncComputeQueue!
        var sunsetPreset = AtmospherePreset.Sunset();
        atmospherePass.SetPreset(sunsetPreset);
        Assert.True(atmospherePass.IsDirty);

        var sunsetSunDir = sunsetPreset.SunDir;
        // Aim camera directly at the low sunset sun disc so SkyAtmosphere.ps.hlsl evaluates SunColor + Transmittance.
        var viewSunset = Matrix4x4.CreateLookAt(Vector3.Zero, sunsetSunDir, Vector3.UnitY);
        var viewProjSunset = viewSunset * proj;
        Assert.True(Matrix4x4.Invert(viewProjSunset, out var invViewProjSunset));

        {
            var slot = frameRing.BeginFrame();
            var directDone = asyncCompute.SignalFromDirectQueue();
            var bakeToken = asyncCompute.SubmitAfterDirect(slot, bindless, directDone, cmdCompute =>
            {
                Assert.True(atmospherePass.RecordComputeIfDirty(cmdCompute, slot.Index));
                Assert.False(atmospherePass.IsSlotDirty(slot.Index));
            });
            asyncCompute.WaitOnDirectQueue(bakeToken);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct, slot.DirectAllocator);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0.0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
            skyPass.Record(cmd, pbrPass, invViewProjSunset, atmospherePass, sunsetSunDir, sunIntensity: 18f, skyExposure: 1.4f, frameSlotIndex: slot.Index);

            CopyLut(cmd, atmospherePass.GetSkyViewTex(slot.Index), sSunsetReadback, sFootprint);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyTextureRegion(
                new TextureCopyLocation(hdrSunsetReadback, hdrFootprint),
                0, 0, 0,
                new TextureCopyLocation(pbrPass.HdrColor.Resource, 0),
                null);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var validationErrors = device.DrainValidationErrors();
        Assert.True(
            validationErrors.Count == 0,
            $"Expected 0 D3D12 validation errors (GBV enabled), got {validationErrors.Count}:\n{string.Join("\n", validationErrors)}");

        // Verify 0 NaN/Inf across all 3 LUTs + noon/sunset physics.
        var tPixels = ReadRgba16f(tReadback, tFootprint, AtmospherePass.TransmittanceWidth, AtmospherePass.TransmittanceHeight, "Transmittance");
        var mPixels = ReadRgba16f(mReadback, mFootprint, AtmospherePass.MultiScatteringWidth, AtmospherePass.MultiScatteringHeight, "MultiScattering");
        var sNoonPixels = ReadRgba16f(sNoonReadback, sFootprint, AtmospherePass.SkyViewWidth, AtmospherePass.SkyViewHeight, "SkyViewNoon");
        var sSunsetPixels = ReadRgba16f(sSunsetReadback, sFootprint, AtmospherePass.SkyViewWidth, AtmospherePass.SkyViewHeight, "SkyViewSunset");
        var hdrSunsetPixels = ReadRgba16f(hdrSunsetReadback, hdrFootprint, w, h, "HdrSunsetSky");

        // Verify SkyPass HdrColor readback (looking directly at sunset sun disc): finite, non-zero, bounded.
        var hdrMax = 0f;
        var hdrNonZero = 0;
        foreach (var p in hdrSunsetPixels)
        {
            var lum = MathF.Max(p.X, MathF.Max(p.Y, p.Z));
            if (lum > 1e-4f)
            {
                hdrNonZero++;
            }
            hdrMax = MathF.Max(hdrMax, lum);
        }
        Assert.True(
            hdrNonZero == hdrSunsetPixels.Length && hdrMax > 0.05f && hdrMax < 50.0f,
            $"Expected finite non-zero bounded SkyPass HDR output (sun disc view). nonZero={hdrNonZero}/{hdrSunsetPixels.Length}, max={hdrMax:F4}");

        Assert.True(tPixels.Length > 0 && mPixels.Length > 0 && sNoonPixels.Length > 0 && sSunsetPixels.Length > 0);

        // Energy conservation check on MultiScattering LUT (catches 4*PI double-multiplication bug):
        var maxMs = 0f;
        foreach (var p in mPixels)
        {
            maxMs = MathF.Max(maxMs, MathF.Max(p.X, MathF.Max(p.Y, p.Z)));
        }
        Assert.True(
            maxMs > 0f && maxMs < 0.15f,
            $"Expected physically bounded MultiScattering lFms in (0, 0.15), got max={maxMs:F4}");

        // Transmittance at observer ground row (y = 0) per Bruneton/Hillaire 2020 parameterization:
        // u = 0 is shortest path dMin = atmoR - r (zenith), u = 1 is longest path dMax = rho + H (horizon).
        var tZenith = tPixels[1];
        var tHorizon = tPixels[(int)AtmospherePass.TransmittanceWidth - 2];

        Assert.True(
            tZenith.X > tHorizon.X && tZenith.Y > tHorizon.Y && tZenith.Z > tHorizon.Z,
            $"Expected Transmittance(zenith) > Transmittance(horizon) on all RGB channels. Zenith={tZenith}, Horizon={tHorizon}");
        Assert.True(
            tHorizon.X > tHorizon.Z,
            $"Expected Rayleigh blue to attenuate faster than red at horizon. Horizon={tHorizon}");

        // Compare average horizon band (just above horizon: rows ~42%..48% of SkyViewHeight).
        var noonHorizonAvg = AverageBand(sNoonPixels, (int)AtmospherePass.SkyViewWidth, 54, 62);
        var sunsetHorizonAvg = AverageBand(sSunsetPixels, (int)AtmospherePass.SkyViewWidth, 54, 62);

        var noonRbRatio = noonHorizonAvg.X / MathF.Max(noonHorizonAvg.Z, 1e-5f);
        var sunsetRbRatio = sunsetHorizonAvg.X / MathF.Max(sunsetHorizonAvg.Z, 1e-5f);

        Assert.True(
            sunsetRbRatio > noonRbRatio * 1.5f,
            $"Expected sunset horizon R/B ({sunsetRbRatio:F3}, avg={sunsetHorizonAvg}) > 1.5x noon R/B ({noonRbRatio:F3}, avg={noonHorizonAvg})");
    }

    private static void CopyLut(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource tex,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint footprint)
    {
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, footprint),
            0, 0, 0,
            new TextureCopyLocation(tex.Resource, 0),
            null);
        tex.Transition(cmd, ResourceStates.Common);
    }

    private static ID3D12Resource CreateReadbackBuffer(ID3D12Device device, ulong byteSize) =>
        device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(byteSize),
            ResourceStates.CopyDest);

    private static PlacedSubresourceFootPrint GetRgba16fFootprint(uint width, uint height, out ulong totalBytes)
    {
        const uint bytesPerPixel = 8; // 4 x Half
        var rawPitch = width * bytesPerPixel;
        var rowPitch = (rawPitch + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint
            {
                Format = AtmospherePass.LutFormat,
                Width = width,
                Height = height,
                Depth = 1,
                RowPitch = rowPitch,
            },
        };
    }

    private static Vector4[] ReadRgba16f(
        ID3D12Resource readback,
        PlacedSubresourceFootPrint footprint,
        uint width,
        uint height,
        string label)
    {
        var result = new Vector4[width * height];
        var span = readback.Map<byte>(0, (int)(footprint.Footprint.RowPitch * height));
        try
        {
            for (uint y = 0; y < height; y++)
            {
                var rowSpan = MemoryMarshal.Cast<byte, Half>(
                    span.Slice((int)(y * footprint.Footprint.RowPitch), (int)(width * 8)));
                for (uint x = 0; x < width; x++)
                {
                    var r = (float)rowSpan[(int)x * 4 + 0];
                    var g = (float)rowSpan[(int)x * 4 + 1];
                    var b = (float)rowSpan[(int)x * 4 + 2];
                    var a = (float)rowSpan[(int)x * 4 + 3];

                    Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) && float.IsFinite(a),
                        $"Non-finite value in {label} at ({x},{y}): ({r}, {g}, {b}, {a})");

                    result[y * width + x] = new Vector4(r, g, b, a);
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }

        return result;
    }

    private static Vector3 AverageBand(Vector4[] pixels, int width, int yStart, int yEndExclusive)
    {
        var sum = Vector3.Zero;
        var count = 0;
        for (var y = yStart; y < yEndExclusive; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var p = pixels[y * width + x];
                sum += new Vector3(p.X, p.Y, p.Z);
                count++;
            }
        }

        return count > 0 ? sum / count : Vector3.Zero;
    }
}
