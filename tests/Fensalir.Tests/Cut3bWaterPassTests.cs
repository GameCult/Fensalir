using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut3bWaterPassTests
{
    private const float NearPlane = 0.25f;
    private const float FarPlane = 100.0f;

    [Fact]
    [Trait("Category", "Cpu")]
    public void GpuLayouts_MatchExactStrideAndOffsets()
    {
        Assert.Equal(48, Marshal.SizeOf<WaterVertexGpu>());
        Assert.Equal(48, Unsafe.SizeOf<WaterVertexGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<WaterVertexGpu>(nameof(WaterVertexGpu.Position)));
        Assert.Equal(12, (int)Marshal.OffsetOf<WaterVertexGpu>(nameof(WaterVertexGpu.SpeedNorm)));
        Assert.Equal(16, (int)Marshal.OffsetOf<WaterVertexGpu>(nameof(WaterVertexGpu.Normal)));
        Assert.Equal(28, (int)Marshal.OffsetOf<WaterVertexGpu>(nameof(WaterVertexGpu.BankMask)));
        Assert.Equal(32, (int)Marshal.OffsetOf<WaterVertexGpu>(nameof(WaterVertexGpu.FlowDir)));
        Assert.Equal(40, (int)Marshal.OffsetOf<WaterVertexGpu>(nameof(WaterVertexGpu.AlphaNorm)));

        Assert.Equal(192, Marshal.SizeOf<WaterDrawGpu>());
        Assert.Equal(192, Unsafe.SizeOf<WaterDrawGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<WaterDrawGpu>(nameof(WaterDrawGpu.World)));
        Assert.Equal(64, (int)Marshal.OffsetOf<WaterDrawGpu>(nameof(WaterDrawGpu.PrevWorld)));
        Assert.Equal(128, (int)Marshal.OffsetOf<WaterDrawGpu>(nameof(WaterDrawGpu.NormalMatrix)));

        Assert.Equal(32, Marshal.SizeOf<WaterWakeGpu>());
        Assert.Equal(32, Unsafe.SizeOf<WaterWakeGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<WaterWakeGpu>(nameof(WaterWakeGpu.WorldPos)));
        Assert.Equal(12, (int)Marshal.OffsetOf<WaterWakeGpu>(nameof(WaterWakeGpu.SpeedMps)));
        Assert.Equal(16, (int)Marshal.OffsetOf<WaterWakeGpu>(nameof(WaterWakeGpu.ForwardXZ)));
        Assert.Equal(24, (int)Marshal.OffsetOf<WaterWakeGpu>(nameof(WaterWakeGpu.Phase)));
        Assert.Equal(28, (int)Marshal.OffsetOf<WaterWakeGpu>(nameof(WaterWakeGpu.HullRadiusM)));

        Assert.Equal(96, Marshal.SizeOf<WaterParamsGpu>());
        Assert.Equal(96, Unsafe.SizeOf<WaterParamsGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<WaterParamsGpu>(nameof(WaterParamsGpu.SunDir)));
        Assert.Equal(12, (int)Marshal.OffsetOf<WaterParamsGpu>(nameof(WaterParamsGpu.TimeSeconds)));
        Assert.Equal(64, (int)Marshal.OffsetOf<WaterParamsGpu>(nameof(WaterParamsGpu.WindDirXZ)));
        Assert.Equal(92, (int)Marshal.OffsetOf<WaterParamsGpu>(nameof(WaterParamsGpu.Flags)));

        var rootBytes = Marshal.SizeOf<WaterRootConstants>();
        Assert.Equal(80, rootBytes);
        Assert.True(rootBytes <= 128);

        var defaults = WaterParamsGpu.AlpineSionDefault(1.5f);
        Assert.Equal(1.5f, defaults.TimeSeconds);
        Assert.InRange(defaults.SunDir.Length(), 0.999f, 1.001f);
        Assert.InRange(defaults.WindDirXZ.Length(), 0.999f, 1.001f);

        var wake = WaterWakeGpu.CreateKelvinWake(new Vector3(1f, 0f, 2f), new Vector2(3f, 4f), 4.2f, 1.8f, 0.5f);
        Assert.InRange(wake.ForwardXZ.Length(), 0.999f, 1.001f);
        Assert.Equal(4.2f, wake.SpeedMps);
        Assert.Equal(1.8f, wake.HullRadiusM);

        var nanWake = WaterWakeGpu.CreateKelvinWake(Vector3.Zero, new Vector2(float.NaN, 0f), float.NaN, float.NaN, float.PositiveInfinity);
        Assert.Equal(0f, nanWake.SpeedMps);
        Assert.Equal(1.4f, nanWake.HullRadiusM);
        Assert.Equal(0f, nanWake.Phase);
        Assert.Equal(Vector2.UnitY, nanWake.ForwardXZ);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void SurfaceAtlas_IsPeriodicLinearAndGeneratesFullMipChain()
    {
        var mips = WaterPass.BuildSurfaceAtlasMips();
        Assert.Equal(WaterPass.AtlasMipCount, mips.Count);

        for (var i = 0; i < mips.Count; i++)
        {
            var expectedDim = WaterPass.AtlasSize >> i;
            Assert.Equal(expectedDim, mips[i].Width);
            Assert.Equal(expectedDim, mips[i].Height);
            Assert.Equal(expectedDim * expectedDim * 4, mips[i].Data.Length);
        }

        var mip0 = mips[0].Data;
        const int n = WaterPass.AtlasSize;

        double sumR = 0, sumG = 0, sumA = 0, sumASq = 0;
        byte minA = 255, maxA = 0;
        for (var i = 0; i < n * n; i++)
        {
            var r = mip0[i * 4 + 0] / 255.0;
            var g = mip0[i * 4 + 1] / 255.0;
            var aByte = mip0[i * 4 + 3];
            var a = aByte / 255.0;
            sumR += r;
            sumG += g;
            sumA += a;
            sumASq += a * a;
            if (aByte < minA) minA = aByte;
            if (aByte > maxA) maxA = aByte;
        }

        var meanR = sumR / (n * n);
        var meanG = sumG / (n * n);
        var meanA = sumA / (n * n);
        var varA = sumASq / (n * n) - meanA * meanA;
        Assert.InRange(meanR, 0.47, 0.53);
        Assert.InRange(meanG, 0.47, 0.53);
        Assert.True(minA < 64 && maxA > 165, $"Expected non-degenerate Voronoi A range, got [{minA}, {maxA}]");
        Assert.True(varA > 0.0025, $"Expected non-degenerate Voronoi A variance, got {varA}");

        // Verify wrap-around periodicity: seam gradient |L-R| and |T-B| matches interior adjacent gradient.
        double seamH = 0, seamV = 0, interiorH = 0, interiorV = 0;
        for (var y = 0; y < n; y++)
        {
            var idxL = (y * n + 0) * 4;
            var idxR = (y * n + (n - 1)) * 4;
            var idxM0 = (y * n + 127) * 4;
            var idxM1 = (y * n + 128) * 4;
            seamH += Math.Abs(mip0[idxL + 2] - mip0[idxR + 2]) + Math.Abs(mip0[idxL + 0] - mip0[idxR + 0]);
            interiorH += Math.Abs(mip0[idxM0 + 2] - mip0[idxM1 + 2]) + Math.Abs(mip0[idxM0 + 0] - mip0[idxM1 + 0]);
        }
        for (var x = 0; x < n; x++)
        {
            var idxT = (0 * n + x) * 4;
            var idxB = ((n - 1) * n + x) * 4;
            var idxM0 = (127 * n + x) * 4;
            var idxM1 = (128 * n + x) * 4;
            seamV += Math.Abs(mip0[idxT + 2] - mip0[idxB + 2]) + Math.Abs(mip0[idxT + 1] - mip0[idxB + 1]);
            interiorV += Math.Abs(mip0[idxM0 + 2] - mip0[idxM1 + 2]) + Math.Abs(mip0[idxM0 + 1] - mip0[idxM1 + 1]);
        }

        seamH /= n;
        interiorH /= n;
        seamV /= n;
        interiorV /= n;
        Assert.True(seamH <= interiorH * 2.5 + 2.0, $"Horizontal wrap seam discontinuity: seam={seamH:F2} vs interior={interiorH:F2}");
        Assert.True(seamV <= interiorV * 2.5 + 2.0, $"Vertical wrap seam discontinuity: seam={seamV:F2} vs interior={interiorV:F2}");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void BeerLambert_AttenuatesRedFasterThanBlue_WithRealHdrBed()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var waterPass = new WaterPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        using var shallowBed = CreateBoxMesh(device, bindless, "ShallowBed", new Vector3(1.1f, 0.5f, 4.0f), Vector3.Zero, new Vector3(0.625f, 0.625f, 0.625f));
        using var deepBed = CreateBoxMesh(device, bindless, "DeepBed", new Vector3(1.5f, 0.5f, 4.0f), Vector3.Zero, new Vector3(0.625f, 0.625f, 0.625f));
        using var waterQuad = WaterMeshGpu.CreatePlanarQuad(device, bindless, 20f, 20f, new Vector2(1f, 0f), speedNorm: 0.45f, bankMask: 0f);

        var camPos = new Vector3(0f, 6.0f, 0.2f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, NearPlane, FarPlane);
        var viewProj = view * proj;

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var rb = CreateReadback(device.Device, hdrBytes);

        {
            var slot = frameRing.BeginFrame();
            waterPass.BeginFrame(slot.Index);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.Record(
                cmd,
                slot.Index,
                viewProj,
                camPos,
                [
                    new PbrMeshPass.DrawItem(shallowBed, Matrix4x4.CreateTranslation(-1.2f, -0.7f, 0f)),
                    new PbrMeshPass.DrawItem(deepBed, Matrix4x4.CreateTranslation(1.8f, -4.0f, 0f)),
                ],
                new Color4(0f, 0f, 0f, 1f),
                clearTargets: true);

            var waterParams = WaterParamsGpu.AlpineSionDefault(0f) with { NormalStrength = 0.1f };
            waterPass.Record(
                cmd,
                slot.Index,
                pbrPass.GetFrameCameraSrv(slot.Index),
                pbrPass.GetFrameLightingSrv(slot.Index),
                pbrPass,
                in waterParams,
                [new WaterDrawItem(waterQuad.VertexSrv, waterQuad.IndexSrv, waterQuad.IndexCount)]);

            CopyTex2D(cmd, pbrPass.HdrColor, rb, hdrFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        device.WaitForIdle();

        var pixels = ReadRgba16F(rb, hdrFp, (int)w, (int)h);
        var shallowCenter = ProjectToPixel(new Vector3(-1.2f, 0f, 0f), viewProj, (int)w, (int)h);
        var deepCenter = ProjectToPixel(new Vector3(1.8f, 0f, 0f), viewProj, (int)w, (int)h);

        var shallowRgb = SamplePatchAverage(pixels, (int)w, (int)h, shallowCenter.X, shallowCenter.Y, radius: 3);
        var deepRgb = SamplePatchAverage(pixels, (int)w, (int)h, deepCenter.X, deepCenter.Y, radius: 3);

        Assert.True(deepRgb.X < deepRgb.Y, $"Expected deep water R ({deepRgb.X:F3}) < G ({deepRgb.Y:F3})");
        Assert.True(deepRgb.X < deepRgb.Z, $"Expected deep water R ({deepRgb.X:F3}) < B ({deepRgb.Z:F3})");
        Assert.True(Luma(deepRgb) < Luma(shallowRgb), $"Expected deep luma ({Luma(deepRgb):F3}) < shallow luma ({Luma(shallowRgb):F3})");
        Assert.True(Luma(shallowRgb) > 0.35f, $"Expected shallow pixel to transmit bright bed (>0.35), got {Luma(shallowRgb):F3}");

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void SnellRefraction_OffsetsSubmergedPattern_AndRejectsForegroundPier()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var waterPass = new WaterPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        using var darkBed = CreateBoxMesh(device, bindless, "DarkBed", new Vector3(5f, 0.25f, 5f), Vector3.Zero, new Vector3(0.03f, 0.03f, 0.03f));
        using var brightStripe = CreateBoxMesh(device, bindless, "Stripe", new Vector3(1.2f, 0.04f, 0.22f), Vector3.Zero, new Vector3(1.8f, 1.8f, 1.8f));
        using var magentaPier = CreateBoxMesh(device, bindless, "MagentaPier", new Vector3(0.35f, 1.75f, 0.35f), Vector3.Zero, new Vector3(3.0f, 0.0f, 3.0f));
        using var waterQuad = WaterMeshGpu.CreatePlanarQuad(device, bindless, 12f, 12f, new Vector2(1f, 0f));

        var camPos = new Vector3(0f, 2.2f, 5.5f);
        var view = Matrix4x4.CreateLookAt(camPos, new Vector3(0f, -0.4f, 0f), Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1f, NearPlane, FarPlane);
        var viewProj = view * proj;

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var ctrlRb = CreateReadback(device.Device, hdrBytes);
        using var waterRb = CreateReadback(device.Device, hdrBytes);

        var sceneDraws = new PbrMeshPass.DrawItem[]
        {
            new(darkBed, Matrix4x4.CreateTranslation(0f, -2.05f, 0f)),
            new(brightStripe, Matrix4x4.CreateTranslation(-0.6f, -1.78f, 0f)),
            new(magentaPier, Matrix4x4.CreateTranslation(1.25f, -0.25f, 0f)),
        };

        void RenderScene(bool includeWater, ID3D12Resource outRb)
        {
            var slot = frameRing.BeginFrame();
            waterPass.BeginFrame(slot.Index);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.Record(cmd, slot.Index, viewProj, camPos, sceneDraws, new Color4(0f, 0f, 0f, 1f), clearTargets: true);
            if (includeWater)
            {
                var waterParams = WaterParamsGpu.AlpineSionDefault(0f) with { NormalStrength = 0.05f };
                waterPass.Record(
                    cmd,
                    slot.Index,
                    pbrPass.GetFrameCameraSrv(slot.Index),
                    pbrPass.GetFrameLightingSrv(slot.Index),
                    pbrPass,
                    in waterParams,
                    [new WaterDrawItem(waterQuad.VertexSrv, waterQuad.IndexSrv, waterQuad.IndexCount)]);
            }

            CopyTex2D(cmd, pbrPass.HdrColor, outRb, hdrFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        RenderScene(includeWater: false, ctrlRb);
        RenderScene(includeWater: true, waterRb);
        device.WaitForIdle();

        var ctrlPx = ReadRgba16F(ctrlRb, hdrFp, (int)w, (int)h);
        var waterPx = ReadRgba16F(waterRb, hdrFp, (int)w, (int)h);

        // Compute Y centroid of the submerged bright stripe in control vs water.
        var stripeProbe = ProjectToPixel(new Vector3(-0.6f, -1.74f, 0f), viewProj, (int)w, (int)h);
        static float ComputeStripeCentroidY(float[] px, int width, int height, int xStart, int xEnd)
        {
            double wSum = 0, ySum = 0;
            for (var y = 8; y < height - 8; y++)
            {
                for (var x = xStart; x <= xEnd; x++)
                {
                    var idx = (y * width + x) * 4;
                    var lum = 0.2126f * px[idx] + 0.7152f * px[idx + 1] + 0.0722f * px[idx + 2];
                    var weight = Math.Max(0.0, lum - 0.12);
                    wSum += weight;
                    ySum += weight * y;
                }
            }
            return wSum > 1e-4 ? (float)(ySum / wSum) : -1f;
        }

        var ctrlCentroidY = ComputeStripeCentroidY(ctrlPx, (int)w, (int)h, Math.Max(4, stripeProbe.X - 4), Math.Min((int)w - 5, stripeProbe.X + 4));
        var waterCentroidY = ComputeStripeCentroidY(waterPx, (int)w, (int)h, Math.Max(4, stripeProbe.X - 4), Math.Min((int)w - 5, stripeProbe.X + 4));
        Assert.True(ctrlCentroidY > 0 && waterCentroidY > 0, $"Failed to locate stripe centroids: ctrl={ctrlCentroidY}, water={waterCentroidY}");
        Assert.True(waterCentroidY < ctrlCentroidY - 1.0f,
            $"Expected Snell refraction to shift submerged stripe upward (shallower apparent depth), ctrlY={ctrlCentroidY:F2}, waterY={waterCentroidY:F2}");

        // Find leftmost magenta pier pixel at pier waterline row and verify adjacent water pixels are NOT magenta-contaminated.
        var pierMid = ProjectToPixel(new Vector3(1.25f, 0.2f, 0f), viewProj, (int)w, (int)h);
        var pierLeftX = -1;
        for (var x = 0; x < (int)w; x++)
        {
            var idx = (pierMid.Y * (int)w + x) * 4;
            if (ctrlPx[idx] > 2.0f && ctrlPx[idx + 2] > 2.0f && ctrlPx[idx + 1] < 0.3f)
            {
                pierLeftX = x;
                break;
            }
        }
        Assert.True(pierLeftX > 8, $"Failed to locate magenta pier edge at row {pierMid.Y}");

        for (var dx = 1; dx <= 5; dx++)
        {
            var x = pierLeftX - dx;
            var idx = (pierMid.Y * (int)w + x) * 4;
            var r = waterPx[idx + 0];
            var g = waterPx[idx + 1];
            var b = waterPx[idx + 2];
            Assert.True(r < 0.8f && (r - g) < 0.3f,
                $"Foreground magenta pier bled into adjacent water pixel ({x},{pierMid.Y}): rgb=({r:F3},{g:F3},{b:F3})");
        }

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Fresnel_GrazingReflectsSky_NadirTransmitsBed()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var waterPass = new WaterPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        using var darkBed = CreateBoxMesh(device, bindless, "DarkBed", new Vector3(50f, 0.5f, 50f), new Vector3(0.02f, 0.02f, 0.02f), new Vector3(0.01f, 0.01f, 0.01f));
        using var waterQuad = WaterMeshGpu.CreatePlanarQuad(device, bindless, 100f, 100f, new Vector2(1f, 0f));

        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1f, NearPlane, FarPlane);
        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var grazingRb = CreateReadback(device.Device, hdrBytes);
        using var nadirRb = CreateReadback(device.Device, hdrBytes);

        void RenderView(Vector3 camPos, Vector3 target, ID3D12Resource outRb)
        {
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            var viewProj = view * proj;
            var slot = frameRing.BeginFrame();
            waterPass.BeginFrame(slot.Index);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.Record(
                cmd,
                slot.Index,
                viewProj,
                camPos,
                [new PbrMeshPass.DrawItem(darkBed, Matrix4x4.CreateTranslation(0f, -2.5f, 0f))],
                new Color4(0f, 0f, 0f, 1f),
                clearTargets: true);

            // Sun behind camera (+Z) so sun-disk spec does not skew grazing reflection vs nadir.
            var waterParams = WaterParamsGpu.AlpineSionDefault(0f) with
            {
                SunDir = Vector3.Normalize(new Vector3(0f, 0.7f, 0.7f)),
                NormalStrength = 0.05f,
            };
            waterPass.Record(
                cmd,
                slot.Index,
                pbrPass.GetFrameCameraSrv(slot.Index),
                pbrPass.GetFrameLightingSrv(slot.Index),
                pbrPass,
                in waterParams,
                [new WaterDrawItem(waterQuad.VertexSrv, waterQuad.IndexSrv, waterQuad.IndexCount)]);

            CopyTex2D(cmd, pbrPass.HdrColor, outRb, hdrFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        RenderView(new Vector3(0f, 0.6f, 4.0f), Vector3.Zero, grazingRb);
        RenderView(new Vector3(0f, 4.0f, 0.35f), Vector3.Zero, nadirRb);
        device.WaitForIdle();

        var grazingPx = ReadRgba16F(grazingRb, hdrFp, (int)w, (int)h);
        var nadirPx = ReadRgba16F(nadirRb, hdrFp, (int)w, (int)h);

        var grazingRgb = SamplePatchAverage(grazingPx, (int)w, (int)h, (int)w / 2, (int)h / 2, radius: 4);
        var nadirRgb = SamplePatchAverage(nadirPx, (int)w, (int)h, (int)w / 2, (int)h / 2, radius: 4);

        Assert.True(grazingRgb.Z > nadirRgb.Z * 1.8f, $"Expected grazing blue ({grazingRgb.Z:F4}) >> nadir blue ({nadirRgb.Z:F4})");
        Assert.True(Luma(grazingRgb) > Luma(nadirRgb) * 1.4f, $"Expected grazing luma ({Luma(grazingRgb):F4}) > nadir luma ({Luma(nadirRgb):F4})");

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void DualPhaseFlow_AnimatesWithoutZeroingContrast()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var waterPass = new WaterPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        using var bed = CreateBoxMesh(device, bindless, "Bed", new Vector3(15f, 0.5f, 15f), new Vector3(0.25f, 0.25f, 0.25f), new Vector3(0.15f, 0.15f, 0.15f));
        using var waterQuad = WaterMeshGpu.CreatePlanarQuad(device, bindless, 20f, 20f, new Vector2(1f, 0f), speedNorm: 0.9f);

        var camPos = new Vector3(0f, 5.0f, 3.0f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1f, NearPlane, FarPlane);
        var viewProj = view * proj;

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var t0Rb = CreateReadback(device.Device, hdrBytes);
        using var tHalfRb = CreateReadback(device.Device, hdrBytes);

        void RenderAtTime(float timeSec, ID3D12Resource outRb)
        {
            var slot = frameRing.BeginFrame();
            waterPass.BeginFrame(slot.Index);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.Record(
                cmd,
                slot.Index,
                viewProj,
                camPos,
                [new PbrMeshPass.DrawItem(bed, Matrix4x4.CreateTranslation(0f, -2.0f, 0f))],
                new Color4(0f, 0f, 0f, 1f),
                clearTargets: true);

            var waterParams = WaterParamsGpu.AlpineSionDefault(timeSec);
            waterPass.Record(
                cmd,
                slot.Index,
                pbrPass.GetFrameCameraSrv(slot.Index),
                pbrPass.GetFrameLightingSrv(slot.Index),
                pbrPass,
                in waterParams,
                [new WaterDrawItem(waterQuad.VertexSrv, waterQuad.IndexSrv, waterQuad.IndexCount)]);

            CopyTex2D(cmd, pbrPass.HdrColor, outRb, hdrFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        RenderAtTime(0.0f, t0Rb);
        RenderAtTime(0.303f, tHalfRb); // 0.303 * 1.65 Hz ~ 0.5 cycle -> k = 0.5 crossfade midpoint
        device.WaitForIdle();

        var px0 = ReadRgba16F(t0Rb, hdrFp, (int)w, (int)h);
        var pxHalf = ReadRgba16F(tHalfRb, hdrFp, (int)w, (int)h);

        double diffSum = 0, sum0 = 0, sum0Sq = 0, sumH = 0, sumHSq = 0;
        var count = 0;
        for (var y = (int)h / 4; y < (int)(h * 3 / 4); y++)
        {
            for (var x = (int)w / 4; x < (int)(w * 3 / 4); x++)
            {
                var idx = (y * (int)w + x) * 4;
                var l0 = Luma(new Vector3(px0[idx], px0[idx + 1], px0[idx + 2]));
                var lH = Luma(new Vector3(pxHalf[idx], pxHalf[idx + 1], pxHalf[idx + 2]));
                diffSum += Math.Abs(l0 - lH);
                sum0 += l0;
                sum0Sq += l0 * l0;
                sumH += lH;
                sumHSq += lH * lH;
                count++;
            }
        }

        var meanDiff = diffSum / count;
        var var0 = sum0Sq / count - (sum0 / count) * (sum0 / count);
        var varH = sumHSq / count - (sumH / count) * (sumH / count);

        Assert.True(meanDiff > 0.002, $"Expected dual-phase flow animation delta > 0.002, got {meanDiff:F5}");
        Assert.True(var0 > 1e-6, $"Expected nonzero spatial contrast at t=0, got {var0:E3}");
        Assert.True(varH >= var0 * 0.60, $"Expected variance-preserving gain at k=0.5: varH={varH:E3} vs 0.60*var0={var0 * 0.60:E3}");

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void KelvinWake_PerturbsHullCollarAndTrailingVWakeOnly()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var waterPass = new WaterPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        using var bed = CreateBoxMesh(device, bindless, "Bed", new Vector3(35f, 0.5f, 35f), new Vector3(0.08f, 0.08f, 0.08f), new Vector3(0.03f, 0.03f, 0.03f));
        using var waterQuad = WaterMeshGpu.CreatePlanarQuad(device, bindless, 60f, 60f, new Vector2(1f, 0f));

        var camPos = new Vector3(0f, 18f, 18f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, NearPlane, FarPlane);
        var viewProj = view * proj;

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var noWakeRb = CreateReadback(device.Device, hdrBytes);
        using var oneWakeRb = CreateReadback(device.Device, hdrBytes);

        var wake = WaterWakeGpu.CreateKelvinWake(new Vector3(-8f, 0f, 0f), new Vector2(1f, 0f), speedMps: 4.0f, hullRadiusM: 1.5f, phase: 0f);

        void RenderWakeScene(ReadOnlySpan<WaterWakeGpu> wakes, ID3D12Resource outRb)
        {
            var slot = frameRing.BeginFrame();
            waterPass.BeginFrame(slot.Index);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.Record(
                cmd,
                slot.Index,
                viewProj,
                camPos,
                [new PbrMeshPass.DrawItem(bed, Matrix4x4.CreateTranslation(0f, -2.5f, 0f))],
                new Color4(0f, 0f, 0f, 1f),
                clearTargets: true);

            var waterParams = WaterParamsGpu.AlpineSionDefault(0.5f);
            waterPass.Record(
                cmd,
                slot.Index,
                pbrPass.GetFrameCameraSrv(slot.Index),
                pbrPass.GetFrameLightingSrv(slot.Index),
                pbrPass,
                in waterParams,
                [new WaterDrawItem(waterQuad.VertexSrv, waterQuad.IndexSrv, waterQuad.IndexCount)],
                wakes);

            CopyTex2D(cmd, pbrPass.HdrColor, outRb, hdrFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        RenderWakeScene(ReadOnlySpan<WaterWakeGpu>.Empty, noWakeRb);
        RenderWakeScene([wake], oneWakeRb);
        device.WaitForIdle();

        var noWakePx = ReadRgba16F(noWakeRb, hdrFp, (int)w, (int)h);
        var oneWakePx = ReadRgba16F(oneWakeRb, hdrFp, (int)w, (int)h);

        var wakeProbe = ProjectToPixel(new Vector3(-9.5f, 0f, 0f), viewProj, (int)w, (int)h);
        var vArmProbe = ProjectToPixel(new Vector3(-11.0f, 0f, 2.0f), viewProj, (int)w, (int)h);
        var farProbe = ProjectToPixel(new Vector3(14.0f, 0f, 0f), viewProj, (int)w, (int)h);

        var wakeMaxDelta = MaxPatchDelta(noWakePx, oneWakePx, (int)w, (int)h, wakeProbe.X, wakeProbe.Y, radius: 4);
        var vArmMaxDelta = MaxPatchDelta(noWakePx, oneWakePx, (int)w, (int)h, vArmProbe.X, vArmProbe.Y, radius: 4);
        var farMaxDelta = MaxPatchDelta(noWakePx, oneWakePx, (int)w, (int)h, farProbe.X, farProbe.Y, radius: 4);

        Assert.True(wakeMaxDelta > 0.05f, $"Expected strong Kelvin wake delta near hull collar, got {wakeMaxDelta:F4}");
        Assert.True(vArmMaxDelta > 0.03f, $"Expected Kelvin V-wake arm delta at trail=3m, got {vArmMaxDelta:F4}");
        Assert.True(farMaxDelta < 1e-4f, $"Expected zero wake delta >20m away, got {farMaxDelta:E3}");

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ShorelineFadeFoamOcclusion_AndZeroGbvErrors()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var waterPass = new WaterPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        // Sloped bed rotated around Z so left is deep (y < 0) and right is dry (y > 0), crossing y=0 at x=0.
        using var slopedBed = CreateBoxMesh(device, bindless, "SlopedBed", new Vector3(6.0f, 0.5f, 5.0f), Vector3.Zero, new Vector3(0.08f, 0.05f, 0.03f));
        using var blockerBox = CreateBoxMesh(device, bindless, "Blocker", new Vector3(0.6f, 0.4f, 1.5f), Vector3.Zero, new Vector3(0.02f, 0.02f, 0.02f));
        using var waterQuad = WaterMeshGpu.CreatePlanarQuad(device, bindless, 10f, 10f, new Vector2(0f, 1f), speedNorm: 0.65f);

        const float slopeAngle = 0.28f;
        // Shift box down along rotated normal by 0.5 so top surface passes through (0, 0, 0).
        var bedWorld = Matrix4x4.CreateTranslation(0f, -0.5f, 0f) * Matrix4x4.CreateRotationZ(slopeAngle);
        var blockerWorld = Matrix4x4.CreateTranslation(-2.4f, 0.6f, 0f);

        var camPos = new Vector3(0f, 4.5f, 4.5f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1f, NearPlane, FarPlane);
        var viewProj = view * proj;

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var ctrlRb = CreateReadback(device.Device, hdrBytes);
        using var waterRb = CreateReadback(device.Device, hdrBytes);

        var sceneDraws = new PbrMeshPass.DrawItem[]
        {
            new(slopedBed, bedWorld),
            new(blockerBox, blockerWorld),
        };

        void RenderScene(bool includeWater, ID3D12Resource outRb)
        {
            var slot = frameRing.BeginFrame();
            waterPass.BeginFrame(slot.Index);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.Record(cmd, slot.Index, viewProj, camPos, sceneDraws, new Color4(0f, 0f, 0f, 1f), clearTargets: true);
            if (includeWater)
            {
                var waterParams = WaterParamsGpu.AlpineSionDefault(0.15f) with
                {
                    SunColor = new Vector3(2.2f, 2.1f, 2.0f),
                };
                waterPass.Record(
                    cmd,
                    slot.Index,
                    pbrPass.GetFrameCameraSrv(slot.Index),
                    pbrPass.GetFrameLightingSrv(slot.Index),
                    pbrPass,
                    in waterParams,
                    [new WaterDrawItem(waterQuad.VertexSrv, waterQuad.IndexSrv, waterQuad.IndexCount)]);
            }

            CopyTex2D(cmd, pbrPass.HdrColor, outRb, hdrFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        RenderScene(includeWater: false, ctrlRb);
        RenderScene(includeWater: true, waterRb);
        device.WaitForIdle();

        var ctrlPx = ReadRgba16F(ctrlRb, hdrFp, (int)w, (int)h);
        var waterPx = ReadRgba16F(waterRb, hdrFp, (int)w, (int)h);

        // 1. Dry pixels above waterline (x = +2.2 -> bed top above water) must match exact control bed color.
        var dryWorld = Vector3.Transform(new Vector3(2.2f, 0.5f, 0f), bedWorld);
        var dryPx = ProjectToPixel(dryWorld, viewProj, (int)w, (int)h);
        var dryDelta = MaxPatchDelta(ctrlPx, waterPx, (int)w, (int)h, dryPx.X, dryPx.Y, radius: 2);
        Assert.True(dryDelta < 1e-3f, $"Expected dry pixels above waterline to remain untouched, maxDelta={dryDelta:E3}");

        // 2. Above-water dark blocker box strictly occludes water.
        var blockerPx = ProjectToPixel(new Vector3(-2.4f, 1.0f, 0f), viewProj, (int)w, (int)h);
        var blockerDelta = MaxPatchDelta(ctrlPx, waterPx, (int)w, (int)h, blockerPx.X, blockerPx.Y, radius: 2);
        Assert.True(blockerDelta < 1e-3f, $"Expected above-water blocker to occlude water, maxDelta={blockerDelta:E3}");

        // 3. Shallow shore band (0.02..0.35m below water) lifts luminance from Voronoi foam over dark bed.
        var shoreCenter = ProjectToPixel(new Vector3(-0.6f, 0f, 0f), viewProj, (int)w, (int)h);
        var shoreMaxLuma = 0f;
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -8; dx <= 8; dx++)
            {
                var px = Math.Clamp(shoreCenter.X + dx, 0, (int)w - 1);
                var py = Math.Clamp(shoreCenter.Y + dy, 0, (int)h - 1);
                var idx = (py * (int)w + px) * 4;
                var luma = Luma(new Vector3(waterPx[idx], waterPx[idx + 1], waterPx[idx + 2]));
                if (luma > shoreMaxLuma) shoreMaxLuma = luma;
            }
        }
        var bedLuma = Luma(SamplePatchAverage(ctrlPx, (int)w, (int)h, shoreCenter.X, shoreCenter.Y, radius: 2));
        Assert.True(shoreMaxLuma > bedLuma + 0.03f,
            $"Expected shallow shore foam band to lift luminance above dark bed ({bedLuma:F4}), got max={shoreMaxLuma:F4}");

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void WriteDepthMode_WritesSurfaceDepthAndVelocity_AndMultiSliceCursorsWork()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var waterPass = new WaterPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        using var bed = CreateBoxMesh(device, bindless, "Bed", new Vector3(15f, 0.5f, 15f), new Vector3(0.2f, 0.2f, 0.2f), new Vector3(0.05f, 0.05f, 0.05f));
        using var patchQuad = WaterMeshGpu.CreatePlanarQuad(device, bindless, 2.5f, 2.5f, new Vector2(1f, 0f));

        var currCamPos = new Vector3(0.5f, 4.0f, 4.0f);
        var prevCamPos = new Vector3(-0.5f, 4.0f, 4.0f);
        var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1f, NearPlane, FarPlane);
        var jitterPx = TaaPass.GetJitterPixels(1);
        var jitterNdc = TaaPass.JitterPixelsToNdc(jitterPx, w, h);
        var projJittered = TaaPass.ApplyProjectionJitter(projUnjittered, jitterPx, w, h);
        var currView = Matrix4x4.CreateLookAt(currCamPos, new Vector3(0.5f, 0f, 0f), Vector3.UnitY);
        var currViewProj = currView * projUnjittered;
        var currViewProjJittered = currView * projJittered;
        var prevViewProj = Matrix4x4.CreateLookAt(prevCamPos, new Vector3(-0.5f, 0f, 0f), Vector3.UnitY) * projUnjittered;

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        var depthFp = GetPlacedFootprint(Format.R32_Float, w, h, out var depthBytes);
        var velFp = GetPlacedFootprint(PbrMeshPass.VelocityFormat, w, h, out var velBytes);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);
        using var depthRb = CreateReadback(device.Device, depthBytes);
        using var velRb = CreateReadback(device.Device, velBytes);

        var leftWorld = Matrix4x4.CreateTranslation(-1.6f, 0f, 0f);
        var rightWorld = Matrix4x4.CreateTranslation(1.6f, 0f, 0f);
        var rightPrevWorld = Matrix4x4.CreateTranslation(1.6f, 0f, -0.5f);

        {
            var slot = frameRing.BeginFrame();
            waterPass.BeginFrame(slot.Index);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.Record(
                cmd,
                slot.Index,
                currViewProj,
                currCamPos,
                [new PbrMeshPass.DrawItem(bed, Matrix4x4.CreateTranslation(0f, -2.5f, 0f))],
                new Color4(0f, 0f, 0f, 1f),
                prevViewProj: prevViewProj,
                viewProjJittered: currViewProjJittered,
                jitterNdc: jitterNdc,
                prevJitterNdc: Vector2.Zero,
                clearTargets: true);

            var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
            var params1 = WaterParamsGpu.AlpineSionDefault(0.1f) with
            {
                HazeColor = new Vector3(0.2f, 0.4f, 0.8f),
                Clarity = 2.0f,
            };
            var params2 = WaterParamsGpu.AlpineSionDefault(0.8f) with
            {
                HazeColor = new Vector3(0.9f, 0.7f, 0.3f),
                Clarity = 0.3f,
            };

            // Sequential Record() calls in the same frame slot exercise multi-slice params & draw cursors,
            // plus nullable frameLightingSrv = null fallback and PrevWorld != World moving water velocity.
            waterPass.Record(
                cmd, slot.Index, camSrv, null, pbrPass, in params1,
                [new WaterDrawItem(patchQuad.VertexSrv, patchQuad.IndexSrv, patchQuad.IndexCount, World: leftWorld)],
                writeWaterDepth: true);
            waterPass.Record(
                cmd, slot.Index, camSrv, pbrPass.GetFrameLightingSrv(slot.Index), pbrPass, in params2,
                [new WaterDrawItem(patchQuad.VertexSrv, patchQuad.IndexSrv, patchQuad.IndexCount, World: rightWorld, PrevWorld: rightPrevWorld)],
                writeWaterDepth: true);

            CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);
            CopyTex2D(cmd, pbrPass.DepthTarget, depthRb, depthFp);
            CopyTex2D(cmd, pbrPass.VelocityTarget, velRb, velFp);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        device.WaitForIdle();

        var hdrPx = ReadRgba16F(hdrRb, hdrFp, (int)w, (int)h);
        var depthPx = ReadR32F(depthRb, depthFp, (int)w, (int)h);
        var velPx = ReadRg16F(velRb, velFp, (int)w, (int)h);

        // Verify left & right water patches both wrote surface Reverse-Z depth (> bed depth at center gap) & camera/object velocity.
        var leftCenterWorld = new Vector3(-1.6f, 0f, 0f);
        var rightCenterWorld = new Vector3(1.6f, 0f, 0f);
        var rightPrevWorldPos = new Vector3(1.6f, 0f, -0.5f);
        var gapWorld = new Vector3(0f, -2.0f, 0f);

        var leftPx = ProjectToPixel(leftCenterWorld, currViewProjJittered, (int)w, (int)h);
        var rightPx = ProjectToPixel(rightCenterWorld, currViewProjJittered, (int)w, (int)h);
        var gapPx = ProjectToPixel(gapWorld, currViewProjJittered, (int)w, (int)h);

        var leftDepth = depthPx[leftPx.Y * (int)w + leftPx.X];
        var rightDepth = depthPx[rightPx.Y * (int)w + rightPx.X];
        var bedGapDepth = depthPx[gapPx.Y * (int)w + gapPx.X];

        var expectedLeftZ = ProjectNdcZ(leftCenterWorld, currViewProjJittered);
        var expectedRightZ = ProjectNdcZ(rightCenterWorld, currViewProjJittered);
        var expectedGapZ = ProjectNdcZ(gapWorld, currViewProjJittered);
        Assert.InRange(leftDepth, expectedLeftZ - 0.002f, expectedLeftZ + 0.002f);
        Assert.InRange(rightDepth, expectedRightZ - 0.002f, expectedRightZ + 0.002f);
        Assert.InRange(bedGapDepth, expectedGapZ - 0.002f, expectedGapZ + 0.002f);
        Assert.True(leftDepth > bedGapDepth + 0.005f, $"Expected Reverse-Z water depth ({leftDepth:F4}) > bed depth ({bedGapDepth:F4})");

        var waterDist = LinearizeReverseZ(leftDepth);
        var bedDist = LinearizeReverseZ(bedGapDepth);
        Assert.True(bedDist - waterDist > 1.0f, $"Expected linearized bedDist ({bedDist:F2}m) - waterDist ({waterDist:F2}m) > 1.0m");

        var expectedVelLeft = ComputeExpectedVelocity(leftCenterWorld, leftCenterWorld, currViewProj, prevViewProj);
        var expectedVelRight = ComputeExpectedVelocity(rightCenterWorld, rightPrevWorldPos, currViewProj, prevViewProj);
        var actualVelLeft = new Vector2(velPx[(leftPx.Y * (int)w + leftPx.X) * 2], velPx[(leftPx.Y * (int)w + leftPx.X) * 2 + 1]);
        var actualVelRight = new Vector2(velPx[(rightPx.Y * (int)w + rightPx.X) * 2], velPx[(rightPx.Y * (int)w + rightPx.X) * 2 + 1]);

        Assert.True(actualVelLeft.Length() > 0.01f, $"Expected nonzero water velocity, got {actualVelLeft}");
        Assert.True(Vector2.Distance(actualVelLeft, expectedVelLeft) < 0.015f,
            $"Left velocity mismatch: actual={actualVelLeft}, expected={expectedVelLeft}");
        Assert.True(Vector2.Distance(actualVelRight, expectedVelRight) < 0.015f,
            $"Right velocity mismatch: actual={actualVelRight}, expected={expectedVelRight}");
        Assert.True(Vector2.Distance(actualVelLeft, actualVelRight) > 0.01f,
            $"Expected PrevWorld != World on right patch to yield distinct velocity from left patch");

        // Verify distinct params1 vs params2 slices produced distinct shading on left vs right patch.
        var leftHdr = SamplePatchAverage(hdrPx, (int)w, (int)h, leftPx.X, leftPx.Y, radius: 2);
        var rightHdr = SamplePatchAverage(hdrPx, (int)w, (int)h, rightPx.X, rightPx.Y, radius: 2);
        Assert.True(Vector3.Distance(leftHdr, rightHdr) > 0.01f,
            $"Expected distinct per-slice WaterParamsGpu to produce distinct HDR shading: left={leftHdr}, right={rightHdr}");

        AssertNoDebugErrors(device);
    }

    private static float LinearizeReverseZ(float ndcZ)
        => (NearPlane * FarPlane) / (NearPlane + ndcZ * (FarPlane - NearPlane));

    private static (int X, int Y) ProjectToPixel(Vector3 worldPos, Matrix4x4 viewProj, int width, int height)
    {
        var clip = Vector4.Transform(new Vector4(worldPos, 1f), viewProj);
        var ndcX = clip.X / clip.W;
        var ndcY = clip.Y / clip.W;
        var u = ndcX * 0.5f + 0.5f;
        var v = 0.5f - ndcY * 0.5f;
        return (Math.Clamp((int)MathF.Floor(u * width), 0, width - 1),
                Math.Clamp((int)MathF.Floor(v * height), 0, height - 1));
    }

    private static float ProjectNdcZ(Vector3 worldPos, Matrix4x4 viewProj)
    {
        var clip = Vector4.Transform(new Vector4(worldPos, 1f), viewProj);
        return clip.Z / clip.W;
    }

    private static Vector2 ComputeExpectedVelocity(Vector3 currWorldPos, Vector3 prevWorldPos, Matrix4x4 currViewProj, Matrix4x4 prevViewProj)
    {
        var curr = Vector4.Transform(new Vector4(currWorldPos, 1f), currViewProj);
        var prev = Vector4.Transform(new Vector4(prevWorldPos, 1f), prevViewProj);
        var currNdc = new Vector2(curr.X / curr.W, curr.Y / curr.W);
        var prevNdc = new Vector2(prev.X / prev.W, prev.Y / prev.W);
        var delta = currNdc - prevNdc;
        return new Vector2(delta.X * 0.5f, delta.Y * -0.5f);
    }

    private static float Luma(Vector3 rgb) => 0.2126f * rgb.X + 0.7152f * rgb.Y + 0.0722f * rgb.Z;

    private static Vector3 SamplePatchAverage(float[] pixels, int width, int height, int cx, int cy, int radius)
    {
        var sum = Vector3.Zero;
        var count = 0;
        for (var dy = -radius; dy <= radius; dy++)
        {
            for (var dx = -radius; dx <= radius; dx++)
            {
                var x = Math.Clamp(cx + dx, 0, width - 1);
                var y = Math.Clamp(cy + dy, 0, height - 1);
                var idx = (y * width + x) * 4;
                sum += new Vector3(pixels[idx], pixels[idx + 1], pixels[idx + 2]);
                count++;
            }
        }
        return sum / Math.Max(1, count);
    }

    private static float MaxPatchDelta(float[] a, float[] b, int width, int height, int cx, int cy, int radius)
    {
        var maxDelta = 0f;
        for (var dy = -radius; dy <= radius; dy++)
        {
            for (var dx = -radius; dx <= radius; dx++)
            {
                var x = Math.Clamp(cx + dx, 0, width - 1);
                var y = Math.Clamp(cy + dy, 0, height - 1);
                var idx = (y * width + x) * 4;
                for (var c = 0; c < 3; c++)
                {
                    var d = MathF.Abs(a[idx + c] - b[idx + c]);
                    if (d > maxDelta) maxDelta = d;
                }
            }
        }
        return maxDelta;
    }

    private static GltfGpuMesh CreateBoxMesh(
        FensalirDevice device,
        BindlessHeap bindless,
        string name,
        Vector3 halfExtents,
        Vector3 baseColor,
        Vector3 emissive)
    {
        var hx = halfExtents.X;
        var hy = halfExtents.Y;
        var hz = halfExtents.Z;

        var vertices = new PbrVertex[]
        {
            new() { Position = new Vector3(-hx, -hy,  hz), Normal = Vector3.UnitZ, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3( hx, -hy,  hz), Normal = Vector3.UnitZ, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3( hx,  hy,  hz), Normal = Vector3.UnitZ, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3(-hx,  hy,  hz), Normal = Vector3.UnitZ, Uv = new Vector2(0, 0) },
            new() { Position = new Vector3( hx, -hy, -hz), Normal = -Vector3.UnitZ, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3(-hx, -hy, -hz), Normal = -Vector3.UnitZ, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3(-hx,  hy, -hz), Normal = -Vector3.UnitZ, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3( hx,  hy, -hz), Normal = -Vector3.UnitZ, Uv = new Vector2(0, 0) },
            new() { Position = new Vector3( hx, -hy,  hz), Normal = Vector3.UnitX, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3( hx, -hy, -hz), Normal = Vector3.UnitX, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3( hx,  hy, -hz), Normal = Vector3.UnitX, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3( hx,  hy,  hz), Normal = Vector3.UnitX, Uv = new Vector2(0, 0) },
            new() { Position = new Vector3(-hx, -hy, -hz), Normal = -Vector3.UnitX, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3(-hx, -hy,  hz), Normal = -Vector3.UnitX, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3(-hx,  hy,  hz), Normal = -Vector3.UnitX, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3(-hx,  hy, -hz), Normal = -Vector3.UnitX, Uv = new Vector2(0, 0) },
            new() { Position = new Vector3(-hx,  hy,  hz), Normal = Vector3.UnitY, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3( hx,  hy,  hz), Normal = Vector3.UnitY, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3( hx,  hy, -hz), Normal = Vector3.UnitY, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3(-hx,  hy, -hz), Normal = Vector3.UnitY, Uv = new Vector2(0, 0) },
            new() { Position = new Vector3(-hx, -hy, -hz), Normal = -Vector3.UnitY, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3( hx, -hy, -hz), Normal = -Vector3.UnitY, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3( hx, -hy,  hz), Normal = -Vector3.UnitY, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3(-hx, -hy,  hz), Normal = -Vector3.UnitY, Uv = new Vector2(0, 0) },
        };

        var indices = new uint[36];
        for (uint f = 0; f < 6; f++)
        {
            var v = f * 4;
            var i = f * 6;
            indices[i + 0] = v + 0;
            indices[i + 1] = v + 1;
            indices[i + 2] = v + 2;
            indices[i + 3] = v + 0;
            indices[i + 4] = v + 2;
            indices[i + 5] = v + 3;
        }

        var mat = new PbrMaterialGpu
        {
            BaseColorFactor = new Vector4(baseColor, 1.0f),
            EmissiveFactorAndMetallic = new Vector4(emissive, 0.0f),
            RoughnessFactor = 0.6f,
            NormalScale = 1.0f,
            BaseColorSrv = uint.MaxValue,
            MetallicRoughnessSrv = uint.MaxValue,
            NormalSrv = uint.MaxValue,
            EmissiveSrv = uint.MaxValue,
            DoubleSided = 0u,
            AlphaMode = 0u,
            AlphaCutoff = 0.5f,
        };

        return GltfMeshLoader.CreateProcedural(device, bindless, name, vertices, indices, mat);
    }

    private static void AssertNoDebugErrors(FensalirDevice device)
    {
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 debug/GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes)
        => device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bpp = format switch
        {
            Format.R16G16B16A16_Float => 8u,
            Format.R16G16_Float => 4u,
            Format.R8G8B8A8_UNorm => 4u,
            Format.R32_Float => 4u,
            _ => throw new NotSupportedException($"Unsupported format {format}"),
        };
        var rowPitch = ((width * bpp) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
    }

    private static void CopyTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource src,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint fp)
    {
        var prevState = src.State;
        src.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, fp),
            0, 0, 0,
            new TextureCopyLocation(src.Resource, 0),
            null);
        src.Transition(cmd, prevState == ResourceStates.CopySource ? ResourceStates.Common : prevState);
    }

    private static float[] ReadRgba16F(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height)
    {
        var result = new float[width * height * 4];
        var pitch = (int)fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, pitch * height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice(y * pitch, width * 8));
                var dstOffset = y * width * 4;
                for (var x = 0; x < width * 4; x++)
                {
                    result[dstOffset + x] = (float)row[x];
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static float[] ReadRg16F(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height)
    {
        var result = new float[width * height * 2];
        var pitch = (int)fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, pitch * height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice(y * pitch, width * 4));
                var dstOffset = y * width * 2;
                for (var x = 0; x < width * 2; x++)
                {
                    result[dstOffset + x] = (float)row[x];
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static float[] ReadR32F(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height)
    {
        var result = new float[width * height];
        var pitch = (int)fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, pitch * height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, float>(span.Slice(y * pitch, width * 4));
                row.CopyTo(result.AsSpan(y * width, width));
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }
}
