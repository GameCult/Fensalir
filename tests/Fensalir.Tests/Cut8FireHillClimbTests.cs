using System.Numerics;
using Fensalir.D3D12;
using Fensalir.Host;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut8FireHillClimbTests
{
    [Fact]
    public void BrazierCloseup_RendersCrispFlameAnd4FrameMotionSheet()
    {
        if (!File.Exists(SponzaShowcaseRunner.DefaultSponzaPath))
        {
            return;
        }

        const uint width = 1280;
        const uint height = 720;
        const float fovRad = 55f * (MathF.PI / 180f);
        const float zNear = 0.1f;
        const float zFar = 120.0f;

        var repoRoot = FindRepoRoot();
        var outDir = Path.Combine(repoRoot, "artifacts", "fire-climb");
        Directory.CreateDirectory(outDir);
        var closeupPath = Path.Combine(outDir, "brazier_closeup.png");
        var motionPath = Path.Combine(outDir, "brazier_motion_4f.png");

        var irrPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_irradiance.dds");
        var pmremPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_pmrem.dds");
        var brazierGlb = Path.Combine(Path.GetTempPath(), $"fensalir-fire-climb-brazier-{Guid.NewGuid():N}.glb");

        try
        {
            SponzaShowcaseRunner.WriteBrazierBasketGlb(brazierGlb);

            using var device = FensalirDevice.CreateHeadless(width, height, enableDebugLayer: true, enableGpuBasedValidation: false);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var blueNoise = new BlueNoiseResource(device, bindless);

            using var ibl = IblResources.LoadAndBake(device, bindless, irrPath, pmremPath);
            using var shadowPass = new ShadowPass(device, bindless, 2048, frameRing.FrameCount);
            using var skyPass = new SkyPass(device, bindless);
            using var sponza = GltfMeshLoader.LoadFromFile(device, bindless, SponzaShowcaseRunner.DefaultSponzaPath);
            using var brazier = GltfMeshLoader.LoadFromFile(device, bindless, brazierGlb);

            var sunDir = Vector3.Normalize(new Vector3(0.42f, 0.08f, -0.90f));
            var sunColor = new Vector3(0.58f, 0.68f, 1.0f);
            const float sunIntensity = 0.8f;
            const float iblIntensity = 0.25f;
            const float exposure = 1.35f;
            const float bloomIntensity = 0.30f;

            using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.Sunset(sunDir), frameCount: frameRing.FrameCount);
            using var pbrPass = new PbrMeshPass(device, bindless, width, height, frameCount: frameRing.FrameCount);
            using var gtaoPass = new GtaoPass(device, bindless, width, height);
            using var contactShadowPass = new ContactShadowPass(device, bindless, width, height, frameCount: frameRing.FrameCount);
            using var volumetricPass = new VolumetricPass(
                device, bindless, width, height,
                marchScale: VolumetricMarchScale.Half,
                sharedBlueNoise: blueNoise,
                frameCount: frameRing.FrameCount);
            using var restirPass = new RestirDiPass(
                device, bindless, width, height,
                sharedBlueNoise: blueNoise,
                frameCount: frameRing.FrameCount);
            using var taaPass = new TaaPass(device, bindless, width, height);
            using var postPass = new PostPass(device, bindless, width, height);

            var freestandingBrazierBases = new[]
            {
                new Vector3(0.45f, 0.0f, -3.35f),
                new Vector3(0.85f, 0.0f,  2.95f),
            };
            var distantCourtyardBowls = new[]
            {
                new Vector3(3.90f, 1.55f, -1.76f),
                new Vector3(3.90f, 1.55f,  1.15f),
            };

            var brickCfg = VolumetricBrickmapConfig.Default;
            var emitters = SponzaShowcaseRunner.BuildEmitters(freestandingBrazierBases, distantCourtyardBowls);
            var drawItems = new[]
            {
                new PbrMeshPass.DrawItem(sponza, Matrix4x4.Identity),
                new PbrMeshPass.DrawItem(brazier, Matrix4x4.CreateTranslation(freestandingBrazierBases[0])),
                new PbrMeshPass.DrawItem(brazier, Matrix4x4.CreateRotationY(0.85f) * Matrix4x4.CreateTranslation(freestandingBrazierBases[1])),
            };

            // Camera 1.85 m directly in front of the north colonnade brazier, matching close-up inspection angle.
            var camPos = new Vector3(-1.40f, 1.10f, -3.35f);
            var target = new Vector3(0.45f, 1.06f, -3.35f);
            var aspect = (float)width / height;
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(fovRad, aspect, zNear, zFar);
            var viewProj = view * proj;
            Matrix4x4.Invert(proj, out var invProj);
            Matrix4x4.Invert(viewProj, out var invViewProj);

            var heightFog = HeightFogParamsGpu.FromValleyFog(
                density: 0.012f,
                baseY: 0.0f,
                heightFalloff: 0.24f,
                maxDistance: zFar,
                albedo: new Vector3(0.42f, 0.50f, 0.72f),
                phaseG: 0.55f,
                noiseAmplitude: 0.30f);

            var times = new[] { 0.0f, 0.12f, 0.24f, 0.36f };
            var framesBgra = new byte[times.Length][];

            for (var tIdx = 0; tIdx < times.Length; tIdx++)
            {
                var timeSeconds = times[tIdx];
                // Run 2 frames per timestamp so ReSTIR/TAA settle cleanly while keeping motion sharp.
                for (var sub = 0; sub < 2; sub++)
                {
                    var frameIdx = (uint)(tIdx * 2 + sub);
                    var clouds = CloudParamsGpu.Cumulus(cover: 0.45f, lowCover: 0.50f, highCover: 0.30f, elapsedTime: timeSeconds);

                    var slot = frameRing.BeginFrame();
                    using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

                    var shadowSrv = shadowPass.Record(
                        cmd, slot.Index, camPos, target, Vector3.UnitY,
                        fovRad, aspect, zNear, 45.0f,
                        sunDir, sunColor, sunIntensity, iblIntensity,
                        drawItems);
                    pbrPass.RecordDepthPrepass(cmd, slot.Index, viewProj, drawItems, transitionForComputeRead: true);
                    var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);

                    bindless.Bind(cmd);
                    cmd.SetComputeRootSignature(bindless.RootSignature);
                    gtaoPass.RecordCompute(
                        cmd, pbrPass.DepthSrv, invProj,
                        radius: 1.35f, intensity: 1.0f, power: 1.55f, falloffRange: 2.8f, depthSigma: 0.006f);
                    contactShadowPass.RecordComputeScreenSpace(
                        cmd, slot.Index, pbrPass.DepthSrv,
                        view, proj, invProj,
                        sunDir, blueNoiseSrv: blueNoise.Srv, frameIndex: frameIdx);
                    atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
                    volumetricPass.RecordAsyncCompute(
                        cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                        heightFog, clouds, emitters,
                        sunDir, sunIntensity: sunIntensity, sunColor: sunColor,
                        brickmapConfig: brickCfg,
                        shadowDataSrv: shadowSrv,
                        frameIndex: frameIdx,
                        timeSeconds: timeSeconds,
                        cameraPos: camPos);

                    gtaoPass.AoFinal.Transition(cmd, ResourceStates.PixelShaderResource);
                    contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.PixelShaderResource);

                    pbrPass.Record(
                        cmd, slot.Index, viewProj, camPos, drawItems,
                        new Color4(0f, 0f, 0f, 1f), ibl, shadowSrv,
                        usedDepthPrepass: true,
                        aoSrv: gtaoPass.AoSrv,
                        contactShadowSrv: contactShadowPass.ContactShadowSrv,
                        prevViewProj: viewProj,
                        viewProjJittered: viewProj,
                        jitterNdc: Vector2.Zero,
                        prevJitterNdc: Vector2.Zero);

                    skyPass.Record(cmd, pbrPass, invViewProj, atmospherePass, sunDir, sunIntensity, 0.85f, sunColor);

                    var vpls = SponzaShowcaseRunner.BuildBrazierVpls(freestandingBrazierBases, distantCourtyardBowls, timeSeconds);
                    restirPass.Record(cmd, slot.Index, camSrv, pbrPass, vpls, frameIdx, zNear: zNear, zFar: zFar);
                    volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

                    taaPass.Record(
                        cmd, camSrv, pbrPass.HdrColor, pbrPass.HdrColorSrv,
                        pbrPass.DepthTarget, pbrPass.DepthSrv, pbrPass.VelocityTarget, pbrPass.VelocitySrv,
                        frameIdx);

                    gtaoPass.AoFinal.Transition(cmd, ResourceStates.Common);
                    contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.Common);

                    postPass.Record(cmd, taaPass.OutputHdr, taaPass.OutputSrv, device.GetCurrentRtv(), exposure: exposure, bloomIntensity: bloomIntensity);

                    if (sub == 1)
                    {
                        device.RecordCopyHeadlessToReadback(cmd);
                    }

                    cmd.Close();
                    device.DirectQueue.ExecuteCommandList(cmd);
                    frameRing.EndFrame(device.DirectQueue);

                    if (sub == 1)
                    {
                        device.WaitForIdle();
                        framesBgra[tIdx] = device.ReadHeadlessBgraPixels();
                    }
                }
            }

            device.WaitForIdle();
            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

            // Write full-res close-up from t = 0.24s (frame index 2).
            PngImageWriter.WriteBgra(closeupPath, (int)width, (int)height, framesBgra[2]);

            // Compose 2x2 motion contact sheet (1280x720 total, each tile 640x360 box-downsampled).
            const int sheetW = 1280;
            const int sheetH = 720;
            const int tileW = 640;
            const int tileH = 360;
            var sheet = new byte[sheetW * sheetH * 4];
            for (var t = 0; t < 4; t++)
            {
                var tx = (t % 2) * tileW;
                var ty = (t / 2) * tileH;
                var src = framesBgra[t];
                for (var y = 0; y < tileH; y++)
                {
                    var sy = y * 2;
                    for (var x = 0; x < tileW; x++)
                    {
                        var sx = x * 2;
                        var dstIdx = ((ty + y) * sheetW + (tx + x)) * 4;
                        for (var c = 0; c < 4; c++)
                        {
                            var s00 = src[(sy * (int)width + sx) * 4 + c];
                            var s10 = src[(sy * (int)width + sx + 1) * 4 + c];
                            var s01 = src[((sy + 1) * (int)width + sx) * 4 + c];
                            var s11 = src[((sy + 1) * (int)width + sx + 1) * 4 + c];
                            sheet[dstIdx + c] = (byte)((s00 + s10 + s01 + s11 + 2) >> 2);
                        }
                    }
                }
            }
            PngImageWriter.WriteBgra(motionPath, sheetW, sheetH, sheet);

            // Assert flame actually changed between frames (real upward motion, not frozen).
            long motionDiff = 0;
            var f0 = framesBgra[0];
            var f3 = framesBgra[3];
            for (var i = 0; i < f0.Length; i += 4)
            {
                motionDiff += Math.Abs(f0[i] - f3[i]) + Math.Abs(f0[i + 1] - f3[i + 1]) + Math.Abs(f0[i + 2] - f3[i + 2]);
            }
            var meanDiff = motionDiff / (double)(width * height * 3);
            Assert.True(meanDiff > 0.3, $"Expected visible flame motion between t=0.0s and t=0.36s, got meanDiff={meanDiff:F3}");

            // Assert bright warm saturated flame pixels exist.
            var warmPixels = 0;
            var fc = framesBgra[2];
            for (var i = 0; i < fc.Length; i += 4)
            {
                var b = fc[i + 0];
                var g = fc[i + 1];
                var r = fc[i + 2];
                if (r > 200 && g > 70 && r > b * 1.4)
                {
                    warmPixels++;
                }
            }
            Assert.True(warmPixels > 1000, $"Expected >1000 bright warm flame pixels in close-up, got {warmPixels}");
        }
        finally
        {
            if (File.Exists(brazierGlb))
            {
                try { File.Delete(brazierGlb); } catch { }
            }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Fensalir.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return AppContext.BaseDirectory;
    }
}
