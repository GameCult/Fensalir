using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;
using Xunit.Abstractions;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut11bVolumetricsPerfAndQualityTests(ITestOutputHelper output)
{
    [Fact]
    public void SponzaLikeFrame_HalfRes_CompletesUnderBudget_AndPassesGbv()
    {
        const uint w = 1280;
        const uint h = 720;
        const int warmupFrames = 2;
        const int timedFrames = 5;

        // 1. Timing pass (GBV=false so timestamps reflect real GPU execution cost).
        var samplesMs = new double[timedFrames];
        using (var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: false, enableGpuBasedValidation: false))
        using (var bindless = new BindlessHeap(device.Device))
        using (var frameRing = new FrameRing(device.Device))
        using (var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount))
        using (var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f))), frameCount: frameRing.FrameCount))
        using (var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount))
        using (var queryHeap = device.Device.CreateQueryHeap<ID3D12QueryHeap>(new QueryHeapDescription(QueryHeapType.Timestamp, 4)))
        using (var queryReadback = CreateReadback(device.Device, 32))
        {
            var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
            var camPos = new Vector3(0f, 2.2f, 6.0f);
            var view = Matrix4x4.CreateLookAt(camPos, new Vector3(0f, 2.0f, -6.0f), Vector3.UnitY);
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)w / h, 0.25f, 500f);
            var viewProj = view * proj;
            var fog = HeightFogParamsGpu.FromValleyFog(density: 0.012f, baseY: 0f, heightFalloff: 0.16f, maxDistance: 120f, noiseAmplitude: 0.35f);
            var clouds = CloudParamsGpu.Cumulus(cover: 0.45f, lowCover: 0.5f, highCover: 0.2f);
            var emitters = CreateSponzaBraziers();

            device.DirectQueue.GetTimestampFrequency(out var freq).CheckError();
            Assert.True(freq > 0, "GPU timestamp frequency must be > 0.");

            var asyncMs = new double[timedFrames];
            var resolveMs = new double[timedFrames];

            for (var f = 0; f < warmupFrames + timedFrames; f++)
            {
                var slot = frameRing.BeginFrame();
                var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

                atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                // Realistic Sponza courtyard mask: top 30% open sky (Reverse-Z 0.0), bottom 70% opaque geometry (~16.7 m viewZ).
                var opaqueTop = (int)(h * 0.30f);
                cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0.0f, 0, [new Vortice.RawRect(0, 0, (int)w, opaqueTop)]);
                cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0.015f, 0, [new Vortice.RawRect(0, opaqueTop, (int)w, (int)h)]);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.05f, 0.07f, 0.12f, 1f));
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);

                cmd.EndQuery(queryHeap, QueryType.Timestamp, 0);
                volumetricPass.RecordAsyncCompute(
                    cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                    fog, clouds, emitters,
                    sunDir, sunIntensity: 18f,
                    brickmapConfig: VolumetricBrickmapConfig.Default,
                    frameIndex: (uint)f, timeSeconds: 0.5f + f * 0.016f, cameraPos: camPos);
                cmd.EndQuery(queryHeap, QueryType.Timestamp, 1);
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);
                cmd.EndQuery(queryHeap, QueryType.Timestamp, 2);

                cmd.ResolveQueryData(queryHeap, QueryType.Timestamp, 0, 3, queryReadback, 0);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();

                if (f >= warmupFrames)
                {
                    var ts = queryReadback.Map<ulong>(0, 3);
                    var aTicks = ts[1] - ts[0];
                    var rTicks = ts[2] - ts[1];
                    var tTicks = ts[2] - ts[0];
                    queryReadback.Unmap(0, null);
                    asyncMs[f - warmupFrames] = (double)aTicks / freq * 1000.0;
                    resolveMs[f - warmupFrames] = (double)rTicks / freq * 1000.0;
                    samplesMs[f - warmupFrames] = (double)tTicks / freq * 1000.0;
                }
            }
            Array.Sort(asyncMs);
            Array.Sort(resolveMs);
            var breakdownLine = $"Breakdown median: async={asyncMs[asyncMs.Length / 2]:F3} ms, resolve={resolveMs[resolveMs.Length / 2]:F3} ms";
            output.WriteLine(breakdownLine);
            Console.WriteLine(breakdownLine);
        }

        Array.Sort(samplesMs);
        var medianMs = samplesMs[samplesMs.Length / 2];
        var summaryLine = $"VolumetricPass 1280x720 Half (70% opaque / 30% sky, 4 braziers + fog + clouds) median={medianMs:F3} ms, samples=[{string.Join(", ", samplesMs.Select(s => s.ToString("F3")))}]";
        output.WriteLine(summaryLine);
        Console.WriteLine(summaryLine);
        Assert.True(medianMs < 6.0, $"Expected VolumetricPass median < 6.0 ms at 1280x720 Half, got {medianMs:F3} ms.");

        // 2. Correctness pass (GBV=true, 0 D3D12 validation errors).
        using (var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true))
        using (var bindless = new BindlessHeap(device.Device))
        using (var frameRing = new FrameRing(device.Device))
        using (var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount))
        using (var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f))), frameCount: frameRing.FrameCount))
        using (var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount))
        {
            var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
            var camPos = new Vector3(0f, 2.2f, 6.0f);
            var view = Matrix4x4.CreateLookAt(camPos, new Vector3(0f, 2.0f, -6.0f), Vector3.UnitY);
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)w / h, 0.25f, 500f);
            var viewProj = view * proj;
            var fog = HeightFogParamsGpu.FromValleyFog(density: 0.012f, baseY: 0f, heightFalloff: 0.16f, maxDistance: 120f, noiseAmplitude: 0.35f);
            var clouds = CloudParamsGpu.Cumulus(cover: 0.45f, lowCover: 0.5f, highCover: 0.2f);
            var emitters = CreateSponzaBraziers();

            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.05f, 0.07f, 0.12f, 1f));
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);

            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                fog, clouds, emitters,
                sunDir, sunIntensity: 18f,
                brickmapConfig: VolumetricBrickmapConfig.Default,
                frameIndex: 0u, timeSeconds: 0.5f, cameraPos: camPos);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
        }
    }

    [Fact]
    public void BrazierCascadeTransition_2mTo10m_IsSmoothAndContinuous()
    {
        const uint w = 320;
        const uint h = 180;
        float[] distances = [2.0f, 5.0f, 7.5f, 10.0f];
        var peakRadiances = new float[distances.Length];
        var meanWarmRadiances = new float[distances.Length];

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Full, frameCount: frameRing.FrameCount);

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
        using var hdrReadback = CreateReadback(device.Device, hdrSize);

        var camPos = new Vector3(0f, 1.5f, 0f);
        var target = new Vector3(0f, 1.5f, -10f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)w / h, 0.25f, 100f);
        var viewProj = view * proj;

        for (var i = 0; i < distances.Length; i++)
        {
            var d = distances[i];
            var basePos = new Vector3(0f, 1.15f, -d);
            var tipPos = new Vector3(0f, 1.85f, -d);
            var emitters = new[]
            {
                VolumetricEmitterGpu.CreateBrazierFlame(basePos, tipPos, baseRadius: 0.29f, tipRadius: 0.14f, density: 1.5f, emissiveBoost: 8.5f),
            };

            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.01f, 0.01f, 0.02f, 1f));
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);

            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                HeightFogParamsGpu.None, CloudParamsGpu.None, emitters,
                sunDir, sunIntensity: 12f,
                brickmapConfig: VolumetricBrickmapConfig.Default,
                frameIndex: 0u, timeSeconds: 1.0f, cameraPos: camPos);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

            CopyTex2D(cmd, pbrPass.HdrColor, hdrReadback, hdrFootprint);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var px = ReadRgba16f(hdrReadback, hdrFootprint, w, h);
            float peak = 0f;
            double warmSum = 0;
            var warmCount = 0;
            for (var p = 0; p < px.Length; p++)
            {
                var c = px[p];
                Assert.True(float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z), $"Non-finite pixel at dist={d}m");
                var lum = 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;
                if (c.X > c.Z * 2.0f && c.X > 0.25f)
                {
                    warmSum += lum;
                    warmCount++;
                    if (lum > peak) peak = lum;
                }
            }
            peakRadiances[i] = peak;
            meanWarmRadiances[i] = warmCount > 0 ? (float)(warmSum / warmCount) : 0f;
            output.WriteLine($"dist={d:F1}m -> warmPx={warmCount}, peakLum={peakRadiances[i]:F3}, meanLum={meanWarmRadiances[i]:F3}");
        }

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        for (var i = 0; i < distances.Length; i++)
        {
            Assert.True(peakRadiances[i] > 0.5f, $"Expected visible flame at {distances[i]}m, got peakLum={peakRadiances[i]:F3}");
        }

        // Verify no catastrophic drop or spike across the L0 (<=8m) -> L1 (>8m) transition.
        var ratio75To10 = meanWarmRadiances[3] / MathF.Max(meanWarmRadiances[2], 1e-4f);
        output.WriteLine($"L0/L1 transition ratio meanLum(10m)/meanLum(7.5m) = {ratio75To10:F3}");
        Assert.InRange(ratio75To10, 0.35f, 2.5f);
    }

    [Fact]
    public void CloseUpWoodFlame_HasHighContrastTongues_AndNoPeachWashout()
    {
        const uint w = 512;
        const uint h = 512;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Full, frameCount: frameRing.FrameCount);

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
        using var hdrReadback = CreateReadback(device.Device, hdrSize);

        var camPos = new Vector3(0f, 1.45f, 0f);
        var basePos = new Vector3(0f, 1.1f, -1.8f);
        var tipPos = new Vector3(0f, 1.95f, -1.8f);
        var view = Matrix4x4.CreateLookAt(camPos, new Vector3(0f, 1.45f, -1.8f), Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(45f * (MathF.PI / 180f), 1.0f, 0.25f, 50f);
        var viewProj = view * proj;
        var emitters = new[]
        {
            VolumetricEmitterGpu.CreateBrazierFlame(basePos, tipPos, baseRadius: 0.29f, tipRadius: 0.14f, density: 1.5f, emissiveBoost: 8.5f),
        };

        var slot = frameRing.BeginFrame();
        var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

        atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
        pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
        pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
        cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
        cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.01f, 0.01f, 0.02f, 1f));
        pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);

        volumetricPass.RecordAsyncCompute(
            cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
            HeightFogParamsGpu.None, CloudParamsGpu.None, emitters,
            sunDir, sunIntensity: 12f,
            brickmapConfig: VolumetricBrickmapConfig.Default,
            frameIndex: 0u, timeSeconds: 1.35f, cameraPos: camPos);
        volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

        CopyTex2D(cmd, pbrPass.HdrColor, hdrReadback, hdrFootprint);
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        var px = ReadRgba16f(hdrReadback, hdrFootprint, w, h);
        var lums = new List<float>(8192);
        double sumR = 0, sumG = 0, sumB = 0;

        for (var i = 0; i < px.Length; i++)
        {
            var c = px[i];
            Assert.True(float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z));
            if (c.X > 0.25f && c.X > c.Z * 2.0f)
            {
                lums.Add(0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z);
                sumR += c.X;
                sumG += c.Y;
                sumB += c.Z;
            }
        }

        Assert.True(lums.Count > 500, $"Expected substantial close-up flame pixels, got {lums.Count}");
        var meanLum = lums.Average();
        var variance = lums.Sum(l => (l - meanLum) * (l - meanLum)) / lums.Count;
        var stdDev = MathF.Sqrt((float)variance);
        var cv = stdDev / MathF.Max((float)meanLum, 1e-4f);

        var meanR = (float)(sumR / lums.Count);
        var meanG = (float)(sumG / lums.Count);
        var meanB = (float)(sumB / lums.Count);

        output.WriteLine($"Close-up flame: px={lums.Count}, meanLum={meanLum:F3}, stdDev={stdDev:F3}, CV={cv:F3}, meanRGB=({meanR:F3}, {meanG:F3}, {meanB:F3})");

        // Internal contrast (distinct bright tongues & dark clefts, not a flat blurry cone).
        Assert.True(cv > 0.35f, $"Expected high internal luminance contrast (CV > 0.35), got CV={cv:F3}");
        // Saturated fiery palette (R > G > B and strong R/B ratio -> zero peach washout).
        Assert.True(meanR > meanG && meanG > meanB, $"Expected fiery RGB ordering R > G > B, got ({meanR:F3}, {meanG:F3}, {meanB:F3})");
        Assert.True(meanR / MathF.Max(meanB, 1e-4f) > 8.0f, $"Expected saturated flame without peach washout (R/B > 8), got {meanR / MathF.Max(meanB, 1e-4f):F2}");
    }

    private static VolumetricEmitterGpu[] CreateSponzaBraziers() =>
    [
        VolumetricEmitterGpu.CreateBrazierFlame(new Vector3(-4.0f, 1.15f, -3.5f), new Vector3(-4.0f, 1.85f, -3.5f), baseRadius: 0.29f, tipRadius: 0.14f, density: 1.5f, emissiveBoost: 8.5f),
        VolumetricEmitterGpu.CreateBrazierFlame(new Vector3(4.0f, 1.15f, -3.5f), new Vector3(4.0f, 1.85f, -3.5f), baseRadius: 0.29f, tipRadius: 0.14f, density: 1.5f, emissiveBoost: 8.5f),
        VolumetricEmitterGpu.CreateBrazierFlame(new Vector3(-4.0f, 1.15f, -10.5f), new Vector3(-4.0f, 1.85f, -10.5f), baseRadius: 0.29f, tipRadius: 0.14f, density: 1.5f, emissiveBoost: 8.5f),
        VolumetricEmitterGpu.CreateBrazierFlame(new Vector3(4.0f, 1.15f, -10.5f), new Vector3(4.0f, 1.85f, -10.5f), baseRadius: 0.29f, tipRadius: 0.14f, density: 1.5f, emissiveBoost: 8.5f),
    ];

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalSize)
    {
        var bpp = format == Format.R16G16B16A16_Float ? 8u : 4u;
        var rowPitch = ((width * bpp) + 255u) & ~255u;
        totalSize = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint
            {
                Format = format,
                Width = width,
                Height = height,
                Depth = 1,
                RowPitch = rowPitch,
            },
        };
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong sizeBytes) =>
        device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(sizeBytes),
            ResourceStates.CopyDest);

    private static void CopyTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource src,
        ID3D12Resource dst,
        PlacedSubresourceFootPrint footprint)
    {
        var prev = src.State;
        src.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(dst, footprint),
            0, 0, 0,
            new TextureCopyLocation(src.Resource, 0),
            null);
        src.Transition(cmd, prev);
    }

    private static Vector4[] ReadRgba16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint width, uint height)
    {
        var total = (int)(fp.Footprint.RowPitch * height);
        var span = readback.Map<byte>(0, total);
        var outPx = new Vector4[width * height];
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice(y * (int)fp.Footprint.RowPitch, (int)width * 8));
                for (var x = 0; x < width; x++)
                {
                    outPx[y * width + x] = new Vector4(
                        (float)row[x * 4 + 0],
                        (float)row[x * 4 + 1],
                        (float)row[x * 4 + 2],
                        (float)row[x * 4 + 3]);
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return outPx;
    }
}
