using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.D3D12;
using SharpGLTF.Memory;
using SharpGLTF.Schema2;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut11cRestirMotionTests
{
    [Fact]
    public void CameraMotion16Frames_ZeroNans_LowNoise_AndNoGhostTrailBehindOccluder()
    {
        const uint w = 256;
        const uint h = 256;
        const int frames = 16;

        var tempGlb = Path.Combine(Path.GetTempPath(), $"fensalir-cut11c-motion-{Guid.NewGuid():N}.glb");
        try
        {
            WriteWallAndMovingOccluderScene(tempGlb);

            using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var blueNoise = new BlueNoiseResource(device, bindless);
            using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
            using var restirPass = new RestirDiPass(device, bindless, w, h, sharedBlueNoise: blueNoise, frameCount: frameRing.FrameCount);
            using var denoiser = new RestirDenoiserPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
            using var scene = GltfMeshLoader.LoadFromFile(device, bindless, tempGlb);

            const float zNear = 0.25f;
            const float zFar = 100.0f;
            var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(
                55f * (MathF.PI / 180f), 1.0f, zNear, zFar);

            var lights = new RestirLightGpu[32];
            for (var i = 0; i < lights.Length; i++)
            {
                var row = i / 8;
                var col = i % 8;
                lights[i] = RestirLightGpu.CreatePoint(
                    new Vector3(-1.2f + col * 0.18f, -0.4f + row * 0.25f, -4.0f),
                    range: 20.0f,
                    color: new Vector3(1.0f, 0.82f, 0.60f),
                    intensity: 3.2f,
                    radius: 0.12f);
            }

            var drawItems = new[] { new PbrMeshPass.DrawItem(scene, Matrix4x4.Identity) };
            var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
            using var hdrReadback = CreateReadback(device.Device, hdrSize);

            var prevViewProj = Matrix4x4.Identity;
            var prevJitterNdc = Vector2.Zero;
            var frameMeans = new float[frames];
            Vector4[]? lastFramePx = null;

            restirPass.ResetHistory();
            denoiser.ResetHistory();

            for (uint frame = 0; frame < frames; frame++)
            {
                var t = frame / (float)(frames - 1);
                // Smooth lateral camera sweep past the sharp occluder so the wall behind it disoccludes.
                var camX = -0.9f + t * 1.8f;
                var camPos = new Vector3(camX, 0.2f, 0.0f);
                var target = new Vector3(camX * 0.25f, 0.0f, -10.0f);
                var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
                var viewProjUnjittered = view * projUnjittered;

                var jitterPx = TaaPass.GetJitterPixels((int)frame);
                var jitterNdc = TaaPass.JitterPixelsToNdc(jitterPx, w, h);
                var projJittered = TaaPass.ApplyProjectionJitter(projUnjittered, jitterPx, w, h);
                var viewProjJittered = view * projJittered;

                if (frame == 0)
                {
                    prevViewProj = viewProjUnjittered;
                }

                var slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                    CommandListType.Direct, slot.DirectAllocator);

                pbrPass.Record(
                    cmd, slot.Index, viewProjUnjittered, camPos, drawItems, new Color4(0f, 0f, 0f, 1f),
                    ibl: null, shadowDataSrv: null, usedDepthPrepass: false,
                    prevViewProj: prevViewProj,
                    viewProjJittered: viewProjJittered,
                    jitterNdc: jitterNdc,
                    prevJitterNdc: prevJitterNdc);

                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                denoiser.PrepareRawTarget(cmd);
                restirPass.Record(
                    cmd, slot.Index, camSrv, pbrPass, lights, frame,
                    zNear: zNear, zFar: zFar,
                    outputRadianceUav: denoiser.RawUav,
                    demodulateAlbedo: true);
                denoiser.Record(
                    cmd, slot.Index, pbrPass,
                    zNear: zNear, zFar: zFar,
                    demodulateAlbedo: true,
                    frameCameraSrv: camSrv);

                CopyTex2D(cmd, pbrPass.HdrColor, hdrReadback, hdrFootprint);

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();

                var px = ReadRgba16f(hdrReadback, hdrFootprint, w, h);
                for (var i = 0; i < px.Length; i++)
                {
                    Assert.True(
                        float.IsFinite(px[i].X) && float.IsFinite(px[i].Y) && float.IsFinite(px[i].Z),
                        $"Non-finite HDR pixel at frame {frame}, index {i}: {px[i]}");
                }

                var (litMean, _) = RegionStats(px, w, x0: 40, y0: 96, x1: 88, y1: 160);
                frameMeans[frame] = litMean;
                lastFramePx = px;

                prevViewProj = viewProjUnjittered;
                prevJitterNdc = jitterNdc;
            }

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 GBV errors in Cut 11c motion test, got {errors.Count}:\n{string.Join("\n", errors)}");

            Assert.NotNull(lastFramePx);
            var (finalLitMean, finalLitNoiseVar) = RegionStats(lastFramePx!, w, x0: 40, y0: 96, x1: 88, y1: 160);
            Assert.True(finalLitMean > 0.05f, $"Expected lit wall brightness > 0.05, got {finalLitMean:F5}");

            // Relative noise (sqrt(var)/mean) on the swept wall should stay low thanks to 4-pass A-Trous + 1st-pass feedback.
            var relNoise = MathF.Sqrt(MathF.Max(finalLitNoiseVar, 0f)) / MathF.Max(finalLitMean, 1e-5f);
            Assert.True(relNoise < 0.25f, $"Expected relative spatial noise < 0.25 under motion, got {relNoise:F4} (var={finalLitNoiseVar:E4}, mean={finalLitMean:F5})");

            // Frame-to-frame convergence: settled frames (10..15) should not swing wildly.
            var minLate = float.MaxValue;
            var maxLate = float.MinValue;
            for (var f = 10; f < frames; f++)
            {
                minLate = MathF.Min(minLate, frameMeans[f]);
                maxLate = MathF.Max(maxLate, frameMeans[f]);
            }
            var lateSwing = (maxLate - minLate) / MathF.Max(finalLitMean, 1e-5f);
            Assert.True(lateSwing < 0.45f, $"Expected smooth late-frame luminance convergence (<45% swing), got {lateSwing:P1} (min={minLate:F4}, max={maxLate:F4})");

            // Anti-ghosting check: a freshly disoccluded wall strip directly to the right of the occluder
            // must be bright (not dragged down by a stale dark occluder ghost trail).
            var (disoccludedMean, _) = RegionStats(lastFramePx!, w, x0: 148, y0: 100, x1: 172, y1: 156);
            Assert.True(
                disoccludedMean > finalLitMean * 0.25f,
                $"Expected disoccluded region to recover quickly without a dark ghost trail: disoccluded={disoccludedMean:F5}, lit={finalLitMean:F5}");
        }
        finally
        {
            if (File.Exists(tempGlb))
            {
                File.Delete(tempGlb);
            }
        }
    }

    [Fact]
    public void ThinOccluder3cmBar_DoesNotCastGiant45cmBlobOnFloor()
    {
        const uint w = 256;
        const uint h = 256;

        var tempGlb = Path.Combine(Path.GetTempPath(), $"fensalir-cut11c-thinbar-{Guid.NewGuid():N}.glb");
        try
        {
            WriteFloorAndThinBarScene(tempGlb);

            using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var blueNoise = new BlueNoiseResource(device, bindless);
            using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
            using var restirPass = new RestirDiPass(device, bindless, w, h, sharedBlueNoise: blueNoise, frameCount: frameRing.FrameCount);
            using var denoiser = new RestirDenoiserPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
            using var scene = GltfMeshLoader.LoadFromFile(device, bindless, tempGlb);

            // Camera looks slightly down at the floor behind a thin 3cm vertical wrought-iron bar.
            var camPos = new Vector3(0.0f, 1.35f, 0.0f);
            var target = new Vector3(0.0f, 0.20f, -3.5f);
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            const float zNear = 0.1f;
            const float zFar = 100.0f;
            var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(
                50f * (MathF.PI / 180f), 1.0f, zNear, zFar);
            var viewProjUnjittered = view * projUnjittered;

            // Close brazier VPL cluster above the floor just behind the thin bar.
            var lights = new RestirLightGpu[16];
            for (var i = 0; i < lights.Length; i++)
            {
                var ang = i * (MathF.Tau / lights.Length);
                lights[i] = RestirLightGpu.CreatePoint(
                    new Vector3(MathF.Cos(ang) * 0.12f, 0.72f + (i % 3) * 0.08f, -2.55f + MathF.Sin(ang) * 0.12f),
                    range: 14.0f,
                    color: new Vector3(1.0f, 0.78f, 0.50f),
                    intensity: 3.5f,
                    radius: 0.15f);
            }

            var drawItems = new[] { new PbrMeshPass.DrawItem(scene, Matrix4x4.Identity) };
            var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
            using var hdrReadback = CreateReadback(device.Device, hdrSize);

            restirPass.ResetHistory();
            denoiser.ResetHistory();

            for (uint frame = 0; frame < 8; frame++)
            {
                var jitterPx = TaaPass.GetJitterPixels((int)frame);
                var jitterNdc = TaaPass.JitterPixelsToNdc(jitterPx, w, h);
                var projJittered = TaaPass.ApplyProjectionJitter(projUnjittered, jitterPx, w, h);
                var viewProjJittered = view * projJittered;

                var slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                    CommandListType.Direct, slot.DirectAllocator);

                pbrPass.Record(
                    cmd, slot.Index, viewProjUnjittered, camPos, drawItems, new Color4(0f, 0f, 0f, 1f),
                    ibl: null, shadowDataSrv: null, usedDepthPrepass: false,
                    prevViewProj: viewProjUnjittered,
                    viewProjJittered: viewProjJittered,
                    jitterNdc: jitterNdc,
                    prevJitterNdc: jitterNdc);

                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                denoiser.PrepareRawTarget(cmd);
                restirPass.Record(
                    cmd, slot.Index, camSrv, pbrPass, lights, frame,
                    zNear: zNear, zFar: zFar,
                    outputRadianceUav: denoiser.RawUav,
                    demodulateAlbedo: true);
                denoiser.Record(
                    cmd, slot.Index, pbrPass,
                    zNear: zNear, zFar: zFar,
                    demodulateAlbedo: true,
                    frameCameraSrv: camSrv);

                if (frame == 7)
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, hdrReadback, hdrFootprint);
                }

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();
            }

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 GBV errors in Cut 11c thin-bar test, got {errors.Count}:\n{string.Join("\n", errors)}");

            var px = ReadRgba16f(hdrReadback, hdrFootprint, w, h);
            for (var i = 0; i < px.Length; i++)
            {
                Assert.True(
                    float.IsFinite(px[i].X) && float.IsFinite(px[i].Y) && float.IsFinite(px[i].Z),
                    $"Non-finite HDR pixel at index {i}: {px[i]}");
            }

            // Lit reference floor on the left/right away from the thin bar.
            var (leftLit, _) = RegionStats(px, w, x0: 48, y0: 145, x1: 88, y1: 185);
            var (rightLit, _) = RegionStats(px, w, x0: 168, y0: 145, x1: 208, y1: 185);
            var refLit = 0.5f * (leftLit + rightLit);

            // Floor strip ~20–35cm behind the thin 3cm bar (where the old 45cm solid slab created a giant dark blob).
            var (behindBarMean, _) = RegionStats(px, w, x0: 112, y0: 140, x1: 144, y1: 175);
            Assert.True(refLit > 0.05f, $"Expected lit reference floor > 0.05, got {refLit:F5}");
            Assert.True(
                behindBarMean > refLit * 0.55f,
                $"Thin 3cm bar cast an overly wide/dark shadow blob behind it: behindBar={behindBarMean:F5}, refLit={refLit:F5} ({behindBarMean / MathF.Max(refLit, 1e-5f):P1})");
        }
        finally
        {
            if (File.Exists(tempGlb))
            {
                File.Delete(tempGlb);
            }
        }
    }

    [Fact]
    public void FarOccluderAt18m_CastsRealShadow_SlabDoesNotCollapse()
    {
        const uint w = 256;
        const uint h = 256;

        var tempGlb = Path.Combine(Path.GetTempPath(), $"fensalir-cut11c-farshadow-{Guid.NewGuid():N}.glb");
        try
        {
            WriteFarWallAnd18mOccluderScene(tempGlb);

            using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var blueNoise = new BlueNoiseResource(device, bindless);
            using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
            using var restirPass = new RestirDiPass(device, bindless, w, h, sharedBlueNoise: blueNoise, frameCount: frameRing.FrameCount);
            using var denoiser = new RestirDenoiserPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
            using var scene = GltfMeshLoader.LoadFromFile(device, bindless, tempGlb);

            var camPos = new Vector3(0.0f, 0.0f, 0.0f);
            var target = new Vector3(0.0f, 0.0f, -24.0f);
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            const float zNear = 0.25f;
            const float zFar = 100.0f;
            var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(
                55f * (MathF.PI / 180f), 1.0f, zNear, zFar);
            var viewProjUnjittered = view * projUnjittered;

            // Compact light cluster at (-1.5, y, -15.0) casting a clean shadow from the pillar at z = -18m onto the wall at z = -24m.
            var lights = new RestirLightGpu[16];
            for (var i = 0; i < lights.Length; i++)
            {
                var row = i / 4;
                var col = i % 4;
                lights[i] = RestirLightGpu.CreatePoint(
                    new Vector3(-1.5f + (col - 1.5f) * 0.12f, (row - 1.5f) * 0.18f, -15.0f),
                    range: 40.0f,
                    color: new Vector3(1.0f, 0.85f, 0.70f),
                    intensity: 18.0f,
                    radius: 0.10f);
            }

            var drawItems = new[] { new PbrMeshPass.DrawItem(scene, Matrix4x4.Identity) };
            var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
            using var hdrReadback = CreateReadback(device.Device, hdrSize);

            restirPass.ResetHistory();
            denoiser.ResetHistory();

            for (uint frame = 0; frame < 8; frame++)
            {
                var jitterPx = TaaPass.GetJitterPixels((int)frame);
                var jitterNdc = TaaPass.JitterPixelsToNdc(jitterPx, w, h);
                var projJittered = TaaPass.ApplyProjectionJitter(projUnjittered, jitterPx, w, h);
                var viewProjJittered = view * projJittered;

                var slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                    CommandListType.Direct, slot.DirectAllocator);

                pbrPass.Record(
                    cmd, slot.Index, viewProjUnjittered, camPos, drawItems, new Color4(0f, 0f, 0f, 1f),
                    ibl: null, shadowDataSrv: null, usedDepthPrepass: false,
                    prevViewProj: viewProjUnjittered,
                    viewProjJittered: viewProjJittered,
                    jitterNdc: jitterNdc,
                    prevJitterNdc: jitterNdc);

                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                denoiser.PrepareRawTarget(cmd);
                restirPass.Record(
                    cmd, slot.Index, camSrv, pbrPass, lights, frame,
                    zNear: zNear, zFar: zFar,
                    outputRadianceUav: denoiser.RawUav,
                    demodulateAlbedo: true);
                denoiser.Record(
                    cmd, slot.Index, pbrPass,
                    zNear: zNear, zFar: zFar,
                    demodulateAlbedo: true,
                    frameCameraSrv: camSrv);

                if (frame == 7)
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, hdrReadback, hdrFootprint);
                }

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();
            }

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 GBV errors in Cut 11c far-shadow test, got {errors.Count}:\n{string.Join("\n", errors)}");

            var px = ReadRgba16f(hdrReadback, hdrFootprint, w, h);
            for (var i = 0; i < px.Length; i++)
            {
                Assert.True(
                    float.IsFinite(px[i].X) && float.IsFinite(px[i].Y) && float.IsFinite(px[i].Z),
                    $"Non-finite HDR pixel at index {i}: {px[i]}");
            }

            var (litMean, _) = RegionStats(px, w, x0: 48, y0: 96, x1: 96, y1: 160);
            var (shadowMean, _) = RegionStats(px, w, x0: 184, y0: 104, x1: 216, y1: 152);
            Assert.True(litMean > 0.03f, $"Expected lit wall brightness > 0.03, got {litMean:F5}");
            Assert.True(
                shadowMean < litMean * 0.35f,
                $"Expected real occluder at 18m to cast a dark shadow (<35% of lit): shadow={shadowMean:F5}, lit={litMean:F5} ({shadowMean / MathF.Max(litMean, 1e-5f):P1})");
        }
        finally
        {
            if (File.Exists(tempGlb))
            {
                File.Delete(tempGlb);
            }
        }
    }

    private static (float Mean, float PixelToPixelVariance) RegionStats(
        Vector4[] pixels, uint width, int x0, int y0, int x1, int y1)
    {
        double sum = 0.0;
        var count = 0;
        double diffSqSum = 0.0;
        var diffCount = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var p = pixels[y * width + x];
                var l = MathF.Max(0f, 0.2126f * p.X + 0.7152f * p.Y + 0.0722f * p.Z);
                sum += l;
                count++;

                if (x + 1 < x1)
                {
                    var px = pixels[y * width + (x + 1)];
                    var lx = MathF.Max(0f, 0.2126f * px.X + 0.7152f * px.Y + 0.0722f * px.Z);
                    var d = lx - l;
                    diffSqSum += d * d;
                    diffCount++;
                }
                if (y + 1 < y1)
                {
                    var py = pixels[(y + 1) * width + x];
                    var ly = MathF.Max(0f, 0.2126f * py.X + 0.7152f * py.Y + 0.0722f * py.Z);
                    var d = ly - l;
                    diffSqSum += d * d;
                    diffCount++;
                }
            }
        }
        if (count == 0)
        {
            return (0f, 0f);
        }
        var mean = sum / count;
        var pixelToPixelVar = diffCount > 0 ? 0.5 * (diffSqSum / diffCount) : 0.0;
        return ((float)mean, (float)pixelToPixelVar);
    }

    private static void WriteWallAndMovingOccluderScene(string path)
    {
        var model = ModelRoot.CreateModel();
        var mat = model.CreateMaterial("DiffuseStone");
        mat.InitializePBRMetallicRoughness();
        var baseColor = mat.FindChannel("BaseColor")!.Value;
        baseColor.Color = new Vector4(0.8f, 0.78f, 0.75f, 1.0f);
        var mr = mat.FindChannel("MetallicRoughness")!.Value;
        mr.Parameters[0].Value = 0.0f;
        mr.Parameters[1].Value = 0.85f;

        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<uint>();

        void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n)
        {
            var baseIdx = (uint)positions.Count;
            positions.Add(a); positions.Add(b); positions.Add(c); positions.Add(d);
            normals.Add(n); normals.Add(n); normals.Add(n); normals.Add(n);
            uvs.Add(new(0, 0)); uvs.Add(new(1, 0)); uvs.Add(new(1, 1)); uvs.Add(new(0, 1));
            indices.Add(baseIdx); indices.Add(baseIdx + 1); indices.Add(baseIdx + 2);
            indices.Add(baseIdx); indices.Add(baseIdx + 2); indices.Add(baseIdx + 3);
        }

        // Back wall at z = -10.
        AddQuad(new(-8f, -6f, -10f), new(8f, -6f, -10f), new(8f, 6f, -10f), new(-8f, 6f, -10f), Vector3.UnitZ);
        // Sharp vertical occluder pillar closer to camera.
        AddQuad(new(-0.35f, -3f, -5.5f), new(0.25f, -3f, -5.5f), new(0.25f, 3f, -5.5f), new(-0.35f, 3f, -5.5f), Vector3.UnitZ);

        SaveSingleMeshGlb(model, mat, "MotionWallAndOccluder", positions, normals, uvs, indices, path);
    }

    private static void WriteFloorAndThinBarScene(string path)
    {
        var model = ModelRoot.CreateModel();
        var mat = model.CreateMaterial("FloorAndThinBar");
        mat.InitializePBRMetallicRoughness();
        var baseColor = mat.FindChannel("BaseColor")!.Value;
        baseColor.Color = new Vector4(0.75f, 0.72f, 0.68f, 1.0f);
        var mr = mat.FindChannel("MetallicRoughness")!.Value;
        mr.Parameters[0].Value = 0.0f;
        mr.Parameters[1].Value = 0.80f;

        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<uint>();

        void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n)
        {
            var baseIdx = (uint)positions.Count;
            positions.Add(a); positions.Add(b); positions.Add(c); positions.Add(d);
            normals.Add(n); normals.Add(n); normals.Add(n); normals.Add(n);
            uvs.Add(new(0, 0)); uvs.Add(new(1, 0)); uvs.Add(new(1, 1)); uvs.Add(new(0, 1));
            indices.Add(baseIdx); indices.Add(baseIdx + 1); indices.Add(baseIdx + 2);
            indices.Add(baseIdx); indices.Add(baseIdx + 2); indices.Add(baseIdx + 3);
        }

        // Flat stone floor at y = 0 (CCW winding facing +Y).
        AddQuad(new(-6f, 0f, 1f), new(6f, 0f, 1f), new(6f, 0f, -8f), new(-6f, 0f, -8f), Vector3.UnitY);
        // Thin 3 cm wide wrought-iron vertical bar at z = -2.15 standing on the floor.
        AddQuad(new(-0.015f, 0f, -2.15f), new(0.015f, 0f, -2.15f), new(0.015f, 1.1f, -2.15f), new(-0.015f, 1.1f, -2.15f), Vector3.UnitZ);

        SaveSingleMeshGlb(model, mat, "FloorAndThinBar", positions, normals, uvs, indices, path);
    }

    private static void WriteFarWallAnd18mOccluderScene(string path)
    {
        var model = ModelRoot.CreateModel();
        var mat = model.CreateMaterial("FarWallAndPillar");
        mat.InitializePBRMetallicRoughness();
        var baseColor = mat.FindChannel("BaseColor")!.Value;
        baseColor.Color = new Vector4(0.8f, 0.8f, 0.8f, 1.0f);
        var mr = mat.FindChannel("MetallicRoughness")!.Value;
        mr.Parameters[0].Value = 0.0f;
        mr.Parameters[1].Value = 0.85f;

        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<uint>();

        void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n)
        {
            var baseIdx = (uint)positions.Count;
            positions.Add(a); positions.Add(b); positions.Add(c); positions.Add(d);
            normals.Add(n); normals.Add(n); normals.Add(n); normals.Add(n);
            uvs.Add(new(0, 0)); uvs.Add(new(1, 0)); uvs.Add(new(1, 1)); uvs.Add(new(0, 1));
            indices.Add(baseIdx); indices.Add(baseIdx + 1); indices.Add(baseIdx + 2);
            indices.Add(baseIdx); indices.Add(baseIdx + 2); indices.Add(baseIdx + 3);
        }

        // Far receiver wall at z = -24m facing +Z.
        AddQuad(new(-18f, -14f, -24f), new(18f, -14f, -24f), new(18f, 14f, -24f), new(-18f, 14f, -24f), Vector3.UnitZ);
        // Solid occluder pillar at z = -18m (sceneZ >= 16m where old bias > thickness collapsed shadows).
        AddQuad(new(0.4f, -6f, -18f), new(2.2f, -6f, -18f), new(2.2f, 6f, -18f), new(0.4f, 6f, -18f), Vector3.UnitZ);

        SaveSingleMeshGlb(model, mat, "FarWallAnd18mPillar", positions, normals, uvs, indices, path);
    }

    private static void SaveSingleMeshGlb(
        ModelRoot model,
        Material mat,
        string name,
        List<Vector3> positions,
        List<Vector3> normals,
        List<Vector2> uvs,
        List<uint> indices,
        string path)
    {
        var mesh = model.CreateMesh(name);
        var prim = mesh.CreatePrimitive();
        prim.Material = mat;

        var posAcc = model.CreateAccessor();
        posAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(positions)).ToArray()), 0, positions.Count, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("POSITION", posAcc);

        var nrmAcc = model.CreateAccessor();
        nrmAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(normals)).ToArray()), 0, normals.Count, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("NORMAL", nrmAcc);

        var uvAcc = model.CreateAccessor();
        uvAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(uvs)).ToArray()), 0, uvs.Count, new AttributeFormat(DimensionType.VEC2, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("TEXCOORD_0", uvAcc);

        var idxAcc = model.CreateAccessor();
        idxAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(indices)).ToArray()), 0, indices.Count, new AttributeFormat(DimensionType.SCALAR, EncodingType.UNSIGNED_INT, false));
        prim.SetIndexAccessor(idxAcc);

        var scene = model.UseScene("Default");
        var node = scene.CreateNode("Root");
        node.Mesh = mesh;
        model.SaveGLB(path);
    }

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bpp = format switch
        {
            Format.R8_UNorm => 1u,
            Format.R16G16B16A16_Float => 8u,
            _ => 4u,
        };
        var rowPitch = ((width * bpp) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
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

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes) =>
        device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static void CopyTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource src,
        ID3D12Resource dstReadback,
        PlacedSubresourceFootPrint footprint)
    {
        var prev = src.State;
        src.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(dstReadback, footprint), 0, 0, 0,
            new TextureCopyLocation(src.Resource, 0), null);
        src.Transition(cmd, prev);
    }

    private static Vector4[] ReadRgba16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint width, uint height)
    {
        var result = new Vector4[width * height];
        var total = (int)(fp.Footprint.RowPitch * height);
        var span = readback.Map<byte>(0, total);
        try
        {
            for (uint y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice((int)(y * fp.Footprint.RowPitch), (int)(width * 8u)));
                for (uint x = 0; x < width; x++)
                {
                    result[y * width + x] = new Vector4(
                        (float)row[(int)(x * 4 + 0)],
                        (float)row[(int)(x * 4 + 1)],
                        (float)row[(int)(x * 4 + 2)],
                        (float)row[(int)(x * 4 + 3)]);
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }
}
