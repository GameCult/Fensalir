using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using SharpGLTF.Memory;
using SharpGLTF.Schema2;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut10cRestirDenoiserTests
{
    private const uint ProofWidth = 1280;
    private const uint ProofHeight = 720;
    private const string SponzaGltfPath = @"F:\Temp\sponza\Models\Sponza\glTF\Sponza.gltf";

    [Fact]
    public void RestirDenoiserPass_ReducesSpatialVariance_PreservesShadowEdge_AndConservesEnergy()
    {
        const uint w = 256;
        const uint h = 256;

        var tempGlb = Path.Combine(Path.GetTempPath(), $"fensalir-cut10c-wall-pillar-{Guid.NewGuid():N}.glb");
        try
        {
            WriteWallAndPillarGlb(tempGlb);

            using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var blueNoise = new BlueNoiseResource(device, bindless);
            using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
            using var restirRaw = new RestirDiPass(device, bindless, w, h, sharedBlueNoise: blueNoise, frameCount: frameRing.FrameCount);
            using var restirDen = new RestirDiPass(device, bindless, w, h, sharedBlueNoise: blueNoise, frameCount: frameRing.FrameCount);
            using var denoiser = new RestirDenoiserPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
            using var scene = GltfMeshLoader.LoadFromFile(device, bindless, tempGlb);

            var camPos = new Vector3(0f, 0f, 0f);
            var target = new Vector3(0f, 0f, -10f);
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            const float zNear = 0.25f;
            const float zFar = 100.0f;
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, zNear, zFar);
            var viewProj = view * proj;

            var lights = new RestirLightGpu[64];
            for (var i = 0; i < 64; i++)
            {
                var row = i / 8;
                var col = i % 8;
                var x = -1.5f + (col - 3.5f) * 0.22f;
                var y = (row - 3.5f) * 0.20f;
                var z = -3.8f + ((i % 3) - 1) * 0.10f;
                lights[i] = RestirLightGpu.CreatePoint(
                    new Vector3(x, y, z),
                    range: 20.0f,
                    color: new Vector3(1.0f, 0.85f, 0.65f),
                    intensity: 1.8f,
                    radius: 0.15f);
            }

            var drawItems = new[] { new PbrMeshPass.DrawItem(scene, Matrix4x4.Identity) };
            var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
            using var rawReadback = CreateReadback(device.Device, hdrSize);
            using var denoisedReadback = CreateReadback(device.Device, hdrSize);

            // Run 8 frames of RAW (un-denoised) ReSTIR DI.
            restirRaw.ResetHistory();
            for (uint frame = 0; frame < 8; frame++)
            {
                var slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                    CommandListType.Direct, slot.DirectAllocator);

                pbrPass.Record(
                    cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f),
                    ibl: null, shadowDataSrv: null, usedDepthPrepass: false);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                restirRaw.Record(cmd, slot.Index, camSrv, pbrPass, lights, frame, zNear: zNear, zFar: zFar);

                if (frame == 7)
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, rawReadback, hdrFootprint);
                }

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();
            }

            // Run 8 frames of DENOISED ReSTIR DI (demodulated -> temporal + 3x A-Trous -> re-modulated).
            restirDen.ResetHistory();
            denoiser.ResetHistory();
            for (uint frame = 0; frame < 8; frame++)
            {
                var slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                    CommandListType.Direct, slot.DirectAllocator);

                pbrPass.Record(
                    cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f),
                    ibl: null, shadowDataSrv: null, usedDepthPrepass: false);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                denoiser.PrepareRawTarget(cmd);
                restirDen.Record(
                    cmd, slot.Index, camSrv, pbrPass, lights, frame,
                    zNear: zNear, zFar: zFar,
                    outputRadianceUav: denoiser.RawUav,
                    demodulateAlbedo: true);
                denoiser.Record(cmd, slot.Index, pbrPass, zNear: zNear, zFar: zFar, demodulateAlbedo: true);

                if (frame == 7)
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, denoisedReadback, hdrFootprint);
                }

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();
            }

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

            var rawPx = ReadRgba16f(rawReadback, hdrFootprint, w, h);
            var denPx = ReadRgba16f(denoisedReadback, hdrFootprint, w, h);

            foreach (var v in denPx)
            {
                Assert.True(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z), "Non-finite denoised HDR pixel.");
            }

            var (rawMean, rawNoiseVar) = RegionStats(rawPx, w, x0: 68, y0: 100, x1: 112, y1: 156);
            var (denMean, denNoiseVar) = RegionStats(denPx, w, x0: 68, y0: 100, x1: 112, y1: 156);
            var (denShadowMean, _) = RegionStats(denPx, w, x0: 218, y0: 108, x1: 242, y1: 148);

            // 1. High-frequency pixel-to-pixel variance drops by >= 50%.
            Assert.True(
                denNoiseVar <= rawNoiseVar * 0.50f,
                $"Expected denoiser pixel-to-pixel variance <= 50% of raw: rawVar={rawNoiseVar:E4}, denVar={denNoiseVar:E4} ({denNoiseVar / MathF.Max(rawNoiseVar, 1e-12f):P1})");

            // 2. Energy conservation: mean luminance within 15% of raw ReSTIR DI.
            var relEnergyErr = MathF.Abs(denMean - rawMean) / MathF.Max(rawMean, 1e-5f);
            Assert.True(
                relEnergyErr <= 0.15f,
                $"Expected denoiser energy within 15% of raw: rawMean={rawMean:F5}, denMean={denMean:F5}, relErr={relEnergyErr:P1}");

            // 3. Shadow edge preservation: pillar shadow stays < 0.45x lit wall.
            Assert.True(
                denShadowMean < denMean * 0.45f,
                $"Expected denoised pillar shadow < 0.45x lit wall: shadow={denShadowMean:F5}, lit={denMean:F5}");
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
    public void Cut10cSponza_DenoisedRestirBrazierProof()
    {
        if (!File.Exists(SponzaGltfPath))
        {
            return;
        }

        var repoRoot = FindRepoRoot();
        var fontPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");
        var irrPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_irradiance.dds");
        var pmremPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_pmrem.dds");

        Assert.True(File.Exists(fontPath), $"No font found at {fontPath}");
        Assert.True(File.Exists(irrPath) && File.Exists(pmremPath), $"IBL DDS files not found at {irrPath} / {pmremPath}");

        var outPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut10c", "sponza_denoised_c10c.png");
        var brazierGlb = Path.Combine(Path.GetTempPath(), $"fensalir-cut10c-brazier-{Guid.NewGuid():N}.glb");

        try
        {
            WriteBrazierBasketGlb(brazierGlb);

            using var device = FensalirDevice.CreateHeadless(ProofWidth, ProofHeight, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var asyncCompute = new AsyncComputeQueue(
                device.Device, device.ComputeQueue, device.DirectQueue, frameRing.CurrentSlot.ComputeAllocator);
            using var blueNoise = new BlueNoiseResource(device, bindless);

            using var ibl = IblResources.LoadAndBake(device, bindless, irrPath, pmremPath);
            using var shadowPass = new ShadowPass(device, bindless, 2048, frameRing.FrameCount);
            using var pbrPass = new PbrMeshPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
            using var gtaoPass = new GtaoPass(device, bindless, ProofWidth, ProofHeight);
            using var contactShadowPass = new ContactShadowPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);

            var sunDir = Vector3.Normalize(new Vector3(0.42f, 0.08f, -0.90f));
            var sunColor = new Vector3(0.58f, 0.68f, 1.0f);
            const float sunIntensity = 0.8f;
            const float iblIntensity = 0.25f;
            using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.Sunset(sunDir), frameCount: frameRing.FrameCount);
            using var skyPass = new SkyPass(device, bindless);
            using var volumetricPass = new VolumetricPass(
                device, bindless, ProofWidth, ProofHeight,
                marchScale: VolumetricMarchScale.Half,
                sharedBlueNoise: blueNoise,
                frameCount: frameRing.FrameCount);
            using var restirPass = new RestirDiPass(
                device, bindless, ProofWidth, ProofHeight,
                sharedBlueNoise: blueNoise,
                frameCount: frameRing.FrameCount);
            using var restirDenoiser = new RestirDenoiserPass(
                device, bindless, ProofWidth, ProofHeight,
                frameCount: frameRing.FrameCount);
            using var taaPass = new TaaPass(device, bindless, ProofWidth, ProofHeight);
            using var postPass = new PostPass(device, bindless, ProofWidth, ProofHeight);
            using var thingPass = new ThingOverlayPass(device, bindless, ProofWidth, ProofHeight, "fensalir.cut10c", fontPath, frameCount: frameRing.FrameCount);
            using var sponza = GltfMeshLoader.LoadFromFile(device, bindless, SponzaGltfPath);
            using var brazier = GltfMeshLoader.LoadFromFile(device, bindless, brazierGlb);

            ConfigureHud(
                thingPass,
                "fensalir.cut10c",
                "FENSALIR v2 // SPONZA CUT 10c",
                "SVGF SPATIOTEMPORAL A-TROUS DENOISER | DEMODULATED RESTIR DI");

            // Close-up twilight colonnade wrought-iron brazier view highlighting the stone floor & brick grout.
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

            // Unobstructed close-up inside the north twilight colonnade gallery facing the wrought-iron brazier.
            var camPos = new Vector3(-2.15f, 1.55f, -3.65f);
            var target = new Vector3(0.45f, 0.85f, -3.35f);
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            const float zNear = 0.1f;
            const float zFar = 120.0f;
            var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, zNear, zFar);
            var viewProjUnjittered = view * projUnjittered;
            Assert.True(Matrix4x4.Invert(viewProjUnjittered, out var invViewProjUnjittered));

            var heightFog = HeightFogParamsGpu.FromValleyFog(
                density: 0.012f, baseY: 0.0f, heightFalloff: 0.24f, maxDistance: ZFarOrDefault(zFar),
                albedo: new Vector3(0.42f, 0.50f, 0.72f), phaseG: 0.55f, noiseAmplitude: 0.30f);
            var clouds = CloudParamsGpu.Cumulus(cover: 0.45f, lowCover: 0.50f, highCover: 0.30f, elapsedTime: 2.0f);

            var sponzaBrickCfg = VolumetricBrickmapConfig.Default;
            var emitters = new List<VolumetricEmitterGpu>(8);
            foreach (var basePos in freestandingBrazierBases)
            {
                var bowl = basePos + new Vector3(0f, 0.72f, 0f);
                emitters.Add(VolumetricEmitterGpu.CreateBrazierFlame(
                    bowl,
                    bowl + new Vector3(0f, 1.18f, 0f),
                    baseRadius: 0.29f,
                    tipRadius: 0.15f,
                    tempK: 2600f,
                    density: 1.35f,
                    emissiveBoost: 8.0f));
            }
            foreach (var center in distantCourtyardBowls)
            {
                emitters.Add(VolumetricEmitterGpu.CreateBrazierFlame(
                    center + new Vector3(0f, 0.04f, 0f),
                    center + new Vector3(0f, 0.85f, 0f),
                    baseRadius: 0.32f,
                    tipRadius: 0.13f,
                    tempK: 2500f,
                    density: 1.25f,
                    emissiveBoost: 6.5f));
            }

            RestirLightGpu[] BuildBrazierVpls(uint frameIndex)
            {
                var vpls = new RestirLightGpu[64];
                var idx = 0;
                for (var b = 0; b < freestandingBrazierBases.Length; b++)
                {
                    var c = freestandingBrazierBases[b] + new Vector3(0f, 0.88f, 0f);
                    for (var k = 0; k < 24; k++)
                    {
                        var phase = frameIndex * 0.42f + idx * 1.37f;
                        var angle = k * (MathF.Tau / 24.0f) + MathF.Sin(phase) * 0.25f;
                        var r = 0.10f + (k % 3) * 0.10f;
                        var hOff = 0.08f + (k % 4) * 0.16f + MathF.Cos(phase * 1.3f) * 0.05f;
                        var flicker = 0.85f + 0.30f * MathF.Sin(phase * 1.7f);
                        var warmColor = Vector3.Lerp(
                            new Vector3(1.0f, 0.38f, 0.06f),
                            new Vector3(1.0f, 0.76f, 0.28f),
                            (k % 4) / 3.0f);
                        vpls[idx++] = RestirLightGpu.CreatePoint(
                            c + new Vector3(MathF.Cos(angle) * r, hOff, MathF.Sin(angle) * r),
                            range: 16.0f,
                            color: warmColor,
                            intensity: 3.1f * flicker,
                            radius: 0.20f);
                    }
                }
                for (var b = 0; b < distantCourtyardBowls.Length; b++)
                {
                    var c = distantCourtyardBowls[b];
                    for (var k = 0; k < 8; k++)
                    {
                        var phase = frameIndex * 0.38f + idx * 1.21f;
                        var angle = k * (MathF.Tau / 8.0f) + MathF.Sin(phase) * 0.2f;
                        var flicker = 0.85f + 0.30f * MathF.Sin(phase * 1.5f);
                        vpls[idx++] = RestirLightGpu.CreatePoint(
                            c + new Vector3(MathF.Cos(angle) * 0.18f, 0.32f, MathF.Sin(angle) * 0.18f),
                            range: 12.0f,
                            color: new Vector3(1.0f, 0.56f, 0.16f),
                            intensity: 2.8f * flicker,
                            radius: 0.24f);
                    }
                }
                return vpls;
            }

            var drawItems = new[]
            {
                new PbrMeshPass.DrawItem(sponza, Matrix4x4.Identity),
                new PbrMeshPass.DrawItem(brazier, Matrix4x4.CreateTranslation(freestandingBrazierBases[0])),
                new PbrMeshPass.DrawItem(brazier, Matrix4x4.CreateRotationY(0.85f) * Matrix4x4.CreateTranslation(freestandingBrazierBases[1])),
            };

            var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, ProofWidth, ProofHeight, out var hdrSize);
            using var hdrReadback = CreateReadback(device.Device, hdrSize);

            taaPass.ResetHistory();
            restirPass.ResetHistory();
            restirDenoiser.ResetHistory();
            var prevJitterNdc = Vector2.Zero;
            ulong completedFrameId = 0;

            for (uint frameIndex = 0; frameIndex < 8; frameIndex++)
            {
                var frameId = (ulong)(frameIndex + 1);
                var slot = frameRing.BeginFrame();
                if (frameRing.CompletedFrameId > completedFrameId && frameRing.CompletedFrameId < frameId)
                {
                    completedFrameId = frameRing.CompletedFrameId;
                }
                var jitterPx = TaaPass.GetJitterPixels((int)frameIndex);
                var jitterNdc = TaaPass.JitterPixelsToNdc(jitterPx, ProofWidth, ProofHeight);
                var projJittered = TaaPass.ApplyProjectionJitter(projUnjittered, jitterPx, ProofWidth, ProofHeight);
                var viewProjJittered = view * projJittered;
                Assert.True(Matrix4x4.Invert(projJittered, out var invProjJittered));

                using var cmdPre = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                var shadowSrv = shadowPass.Record(cmdPre, slot.Index, camPos, target, Vector3.UnitY, 55f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, zNear, 45f, sunDir, sunColor, sunIntensity, iblIntensity, drawItems);
                pbrPass.RecordDepthPrepass(cmdPre, slot.Index, viewProjJittered, drawItems, transitionForComputeRead: true);
                var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProjUnjittered, viewProjUnjittered, viewProjJittered, camPos, jitterNdc, prevJitterNdc);
                cmdPre.Close();
                device.DirectQueue.ExecuteCommandList(cmdPre);

                var preToken = asyncCompute.SignalFromDirectQueue();
                var computeToken = asyncCompute.SubmitAfterDirect(slot, bindless, preToken, computeCmd =>
                {
                    gtaoPass.RecordCompute(computeCmd, pbrPass.DepthSrv, invProjJittered, radius: 1.35f, intensity: 1.0f, power: 1.55f, falloffRange: 2.8f, depthSigma: 0.006f);
                    contactShadowPass.RecordComputeScreenSpace(computeCmd, slot.Index, pbrPass.DepthSrv, view, projJittered, invProjJittered, sunDir, blueNoiseSrv: blueNoise.Srv, frameIndex: frameIndex);
                    atmospherePass.RecordComputeIfDirty(computeCmd, slot.Index);
                    volumetricPass.RecordAsyncCompute(
                        computeCmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                        heightFog, clouds, emitters.ToArray(),
                        sunDir, sunIntensity: sunIntensity, sunColor: sunColor,
                        brickmapConfig: sponzaBrickCfg,
                        shadowDataSrv: shadowSrv,
                        frameIndex: frameIndex,
                        timeSeconds: frameIndex * 0.04f,
                        cameraPos: camPos);
                });
                asyncCompute.WaitOnDirectQueue(computeToken);

                var vpls = BuildBrazierVpls(frameIndex);

                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                gtaoPass.AoFinal.Transition(cmd, ResourceStates.PixelShaderResource);
                contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.PixelShaderResource);

                pbrPass.Record(
                    cmd, slot.Index, viewProjUnjittered, camPos, drawItems, new Color4(0f, 0f, 0f, 1f), ibl, shadowSrv,
                    usedDepthPrepass: true, aoSrv: gtaoPass.AoSrv, contactShadowSrv: contactShadowPass.ContactShadowSrv,
                    prevViewProj: viewProjUnjittered,
                    viewProjJittered: viewProjJittered,
                    jitterNdc: jitterNdc,
                    prevJitterNdc: prevJitterNdc);
                skyPass.Record(cmd, pbrPass, invViewProjUnjittered, atmospherePass, sunDir, sunIntensity, 0.85f, sunColor);

                // ReSTIR DI -> demodulated raw irradiance -> SVGF spatiotemporal A-Trous denoiser -> re-modulated into HdrColor.
                restirDenoiser.PrepareRawTarget(cmd);
                restirPass.Record(
                    cmd, slot.Index, camSrv, pbrPass, vpls, frameIndex,
                    zNear: zNear, zFar: zFar,
                    outputRadianceUav: restirDenoiser.RawUav,
                    demodulateAlbedo: true);
                restirDenoiser.Record(cmd, slot.Index, pbrPass, zNear: zNear, zFar: zFar, demodulateAlbedo: true);

                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

                if (frameIndex == 7)
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, hdrReadback, hdrFootprint);
                }

                taaPass.Record(
                    cmd, camSrv, pbrPass.HdrColor, pbrPass.HdrColorSrv,
                    pbrPass.DepthTarget, pbrPass.DepthSrv, pbrPass.VelocityTarget, pbrPass.VelocitySrv,
                    frameIndex);

                gtaoPass.AoFinal.Transition(cmd, ResourceStates.Common);
                contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.Common);

                var rtv = device.GetCurrentRtv();
                postPass.Record(cmd, taaPass.OutputHdr, taaPass.OutputSrv, rtv, exposure: 1.35f, bloomIntensity: 0.30f);
                thingPass.StepCompileAndRecord(cmd, slot.Index, nowMs: (long)(frameId * 16), frameId: frameId, completedFrameId: completedFrameId, dstRtv: rtv, scale: 1.0f);

                if (frameIndex == 7)
                {
                    device.RecordCopyHeadlessToReadback(cmd);
                }

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
                prevJitterNdc = jitterNdc;
            }

            device.WaitForIdle();
            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors in Cut 10c Sponza proof, got {errors.Count}:\n{string.Join("\n", errors)}");

            var hdrPx = ReadRgba16f(hdrReadback, hdrFootprint, ProofWidth, ProofHeight);
            for (var i = 0; i < hdrPx.Length; i++)
            {
                Assert.True(
                    float.IsFinite(hdrPx[i].X) && float.IsFinite(hdrPx[i].Y) && float.IsFinite(hdrPx[i].Z),
                    $"Found non-finite HDR pixel at index {i}.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            var bgra = device.ReadHeadlessBgraPixels();
            PngImageWriter.WriteBgra(outPath, (int)ProofWidth, (int)ProofHeight, bgra);
            Assert.True(File.Exists(outPath));
        }
        finally
        {
            if (File.Exists(brazierGlb))
            {
                File.Delete(brazierGlb);
            }
        }
    }

    private static float ZFarOrDefault(float zFar) => zFar > 0f ? zFar : 120f;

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

    private static void WriteWallAndPillarGlb(string path)
    {
        var model = ModelRoot.CreateModel();
        var mat = model.CreateMaterial("DiffuseWall");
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

        // Large diffuse receiver wall at z = -10.0 facing +Z.
        AddQuad(new(-8f, -8f, -10f), new(8f, -8f, -10f), new(8f, 8f, -10f), new(-8f, 8f, -10f), Vector3.UnitZ);
        // Occluding pillar at z = -6.0 (x in [0.15, 1.05], height = 5.0m).
        AddQuad(new(0.15f, -2.5f, -6.0f), new(1.05f, -2.5f, -6.0f), new(1.05f, 2.5f, -6.0f), new(0.15f, 2.5f, -6.0f), Vector3.UnitZ);

        var posBytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(positions)).ToArray();
        var nrmBytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(normals)).ToArray();
        var uvBytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(uvs)).ToArray();
        var idxBytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(indices)).ToArray();

        var mesh = model.CreateMesh("WallAndPillar");
        var prim = mesh.CreatePrimitive();
        prim.Material = mat;

        var posAcc = model.CreateAccessor();
        posAcc.SetData(model.UseBufferView(posBytes), 0, positions.Count, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("POSITION", posAcc);

        var nrmAcc = model.CreateAccessor();
        nrmAcc.SetData(model.UseBufferView(nrmBytes), 0, normals.Count, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("NORMAL", nrmAcc);

        var uvAcc = model.CreateAccessor();
        uvAcc.SetData(model.UseBufferView(uvBytes), 0, uvs.Count, new AttributeFormat(DimensionType.VEC2, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("TEXCOORD_0", uvAcc);

        var idxAcc = model.CreateAccessor();
        idxAcc.SetData(model.UseBufferView(idxBytes), 0, indices.Count, new AttributeFormat(DimensionType.SCALAR, EncodingType.UNSIGNED_INT, false));
        prim.SetIndexAccessor(idxAcc);

        var scene = model.UseScene("Default");
        var node = scene.CreateNode("Root");
        node.Mesh = mesh;
        model.SaveGLB(path);
    }

    private static void WriteBrazierBasketGlb(string path)
    {
        var model = ModelRoot.CreateModel();

        var ironMat = model.CreateMaterial("WroughtIron");
        ironMat.InitializePBRMetallicRoughness();
        var ironBaseColor = ironMat.FindChannel("BaseColor")!.Value;
        ironBaseColor.Color = new Vector4(0.09f, 0.085f, 0.08f, 1.0f);
        var ironMr = ironMat.FindChannel("MetallicRoughness")!.Value;
        ironMr.Parameters[0].Value = 0.85f;
        ironMr.Parameters[1].Value = 0.48f;

        var logMat = model.CreateMaterial("CharredLog");
        logMat.InitializePBRMetallicRoughness();
        var logBaseColor = logMat.FindChannel("BaseColor")!.Value;
        logBaseColor.Color = new Vector4(0.07f, 0.048f, 0.032f, 1.0f);
        var logMr = logMat.FindChannel("MetallicRoughness")!.Value;
        logMr.Parameters[0].Value = 0.0f;
        logMr.Parameters[1].Value = 0.94f;

        var ironPos = new List<Vector3>();
        var ironNrm = new List<Vector3>();
        var ironUv = new List<Vector2>();
        var ironIdx = new List<uint>();

        var logPos = new List<Vector3>();
        var logNrm = new List<Vector3>();
        var logUv = new List<Vector2>();
        var logIdx = new List<uint>();

        static void AddTubeSegment(
            List<Vector3> pos, List<Vector3> nrm, List<Vector2> uv, List<uint> idx,
            Vector3 p0, Vector3 p1, float r0, float r1, int sides, bool capEnds = true)
        {
            var axis = p1 - p0;
            var len = axis.Length();
            if (len < 1e-5f) return;
            var up = axis / len;
            var refVec = MathF.Abs(up.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            var right = Vector3.Normalize(Vector3.Cross(refVec, up));
            var fwd = Vector3.Cross(up, right);

            var baseIdx = (uint)pos.Count;
            for (var s = 0; s <= sides; s++)
            {
                var u = (float)s / sides;
                var ang = u * MathF.Tau;
                var radial = right * MathF.Cos(ang) + fwd * MathF.Sin(ang);
                pos.Add(p0 + radial * r0); nrm.Add(radial); uv.Add(new Vector2(u, 0f));
                pos.Add(p1 + radial * r1); nrm.Add(radial); uv.Add(new Vector2(u, 1f));
            }
            for (var s = 0; s < sides; s++)
            {
                var i0 = baseIdx + (uint)(s * 2);
                idx.Add(i0); idx.Add(i0 + 2); idx.Add(i0 + 1);
                idx.Add(i0 + 1); idx.Add(i0 + 2); idx.Add(i0 + 3);
            }
            if (capEnds)
            {
                var c0 = (uint)pos.Count;
                pos.Add(p0); nrm.Add(-up); uv.Add(new Vector2(0.5f, 0.5f));
                for (var s = 0; s < sides; s++)
                {
                    var ang0 = (float)s / sides * MathF.Tau;
                    var ang1 = (float)(s + 1) / sides * MathF.Tau;
                    var v0 = (uint)pos.Count;
                    pos.Add(p0 + (right * MathF.Cos(ang0) + fwd * MathF.Sin(ang0)) * r0); nrm.Add(-up); uv.Add(Vector2.Zero);
                    pos.Add(p0 + (right * MathF.Cos(ang1) + fwd * MathF.Sin(ang1)) * r0); nrm.Add(-up); uv.Add(Vector2.UnitX);
                    idx.Add(c0); idx.Add(v0); idx.Add(v0 + 1);
                }
                var c1 = (uint)pos.Count;
                pos.Add(p1); nrm.Add(up); uv.Add(new Vector2(0.5f, 0.5f));
                for (var s = 0; s < sides; s++)
                {
                    var ang0 = (float)s / sides * MathF.Tau;
                    var ang1 = (float)(s + 1) / sides * MathF.Tau;
                    var v0 = (uint)pos.Count;
                    pos.Add(p1 + (right * MathF.Cos(ang0) + fwd * MathF.Sin(ang0)) * r1); nrm.Add(up); uv.Add(Vector2.Zero);
                    pos.Add(p1 + (right * MathF.Cos(ang1) + fwd * MathF.Sin(ang1)) * r1); nrm.Add(up); uv.Add(Vector2.UnitX);
                    idx.Add(c1); idx.Add(v0 + 1); idx.Add(v0);
                }
            }
        }

        static void AddTorusRing(
            List<Vector3> pos, List<Vector3> nrm, List<Vector2> uv, List<uint> idx,
            float y, float majorR, float tubeR, int majorSegs, int tubeSegs)
        {
            var baseIdx = (uint)pos.Count;
            for (var i = 0; i <= majorSegs; i++)
            {
                var u = (float)i / majorSegs;
                var theta = u * MathF.Tau;
                var cosT = MathF.Cos(theta);
                var sinT = MathF.Sin(theta);
                var center = new Vector3(cosT * majorR, y, sinT * majorR);
                var radDir = new Vector3(cosT, 0f, sinT);
                for (var j = 0; j <= tubeSegs; j++)
                {
                    var v = (float)j / tubeSegs;
                    var phi = v * MathF.Tau;
                    var n = radDir * MathF.Cos(phi) + Vector3.UnitY * MathF.Sin(phi);
                    pos.Add(center + n * tubeR); nrm.Add(n); uv.Add(new Vector2(u, v));
                }
            }
            var stride = (uint)(tubeSegs + 1);
            for (var i = 0; i < majorSegs; i++)
            {
                for (var j = 0; j < tubeSegs; j++)
                {
                    var a = baseIdx + (uint)i * stride + (uint)j;
                    var b = a + stride;
                    idx.Add(a); idx.Add(b); idx.Add(a + 1);
                    idx.Add(a + 1); idx.Add(b); idx.Add(b + 1);
                }
            }
        }

        AddTorusRing(ironPos, ironNrm, ironUv, ironIdx, y: 0.34f, majorR: 0.16f, tubeR: 0.015f, majorSegs: 24, tubeSegs: 8);
        AddTorusRing(ironPos, ironNrm, ironUv, ironIdx, y: 0.52f, majorR: 0.23f, tubeR: 0.018f, majorSegs: 28, tubeSegs: 8);
        AddTorusRing(ironPos, ironNrm, ironUv, ironIdx, y: 0.96f, majorR: 0.37f, tubeR: 0.020f, majorSegs: 32, tubeSegs: 8);

        for (var g = 0; g < 3; g++)
        {
            var ang = g * (MathF.PI / 3f);
            var dir = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang));
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, -dir * 0.22f + new Vector3(0f, 0.52f, 0f), dir * 0.22f + new Vector3(0f, 0.52f, 0f), 0.012f, 0.012f, 6);
        }

        for (var l = 0; l < 3; l++)
        {
            var ang = l * (MathF.Tau / 3f);
            var dir = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang));
            var pFoot = dir * 0.33f + new Vector3(0f, 0.01f, 0f);
            var pKnee = dir * 0.21f + new Vector3(0f, 0.19f, 0f);
            var pWaist = dir * 0.16f + new Vector3(0f, 0.34f, 0f);
            var pBowl = dir * 0.23f + new Vector3(0f, 0.52f, 0f);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, pFoot, pKnee, 0.022f, 0.020f, 8);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, pKnee, pWaist, 0.020f, 0.020f, 8);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, pWaist, pBowl, 0.020f, 0.019f, 8);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, dir * 0.33f, dir * 0.33f + new Vector3(0f, 0.025f, 0f), 0.036f, 0.030f, 8);
        }

        for (var r = 0; r < 12; r++)
        {
            var ang = r * (MathF.Tau / 12f);
            var dir = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang));
            var p0 = dir * 0.22f + new Vector3(0f, 0.50f, 0f);
            var p1 = dir * 0.27f + new Vector3(0f, 0.65f, 0f);
            var p2 = dir * 0.33f + new Vector3(0f, 0.82f, 0f);
            var p3 = dir * 0.38f + new Vector3(0f, 0.98f, 0f);
            var pTip = dir * 0.43f + new Vector3(0f, 1.03f, 0f);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, p0, p1, 0.013f, 0.013f, 6, capEnds: false);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, p1, p2, 0.013f, 0.012f, 6, capEnds: false);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, p2, p3, 0.012f, 0.011f, 6, capEnds: false);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, p3, pTip, 0.011f, 0.008f, 6, capEnds: true);
        }

        AddTubeSegment(logPos, logNrm, logUv, logIdx, new Vector3(-0.18f, 0.56f, -0.10f), new Vector3(0.20f, 0.86f, 0.08f), 0.055f, 0.044f, 9);
        AddTubeSegment(logPos, logNrm, logUv, logIdx, new Vector3(0.16f, 0.56f, -0.14f), new Vector3(-0.14f, 0.88f, 0.16f), 0.052f, 0.040f, 9);
        AddTubeSegment(logPos, logNrm, logUv, logIdx, new Vector3(-0.04f, 0.57f, 0.19f), new Vector3(0.06f, 0.91f, -0.18f), 0.048f, 0.036f, 9);

        var mesh = model.CreateMesh("BrazierBasket");

        void AddPrimitive(List<Vector3> p, List<Vector3> n, List<Vector2> u, List<uint> i, Material mat)
        {
            var prim = mesh.CreatePrimitive();
            prim.Material = mat;
            var posAcc = model.CreateAccessor();
            posAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(p)).ToArray()), 0, p.Count, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
            prim.SetVertexAccessor("POSITION", posAcc);
            var nrmAcc = model.CreateAccessor();
            nrmAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(n)).ToArray()), 0, n.Count, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
            prim.SetVertexAccessor("NORMAL", nrmAcc);
            var uvAcc = model.CreateAccessor();
            uvAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(u)).ToArray()), 0, u.Count, new AttributeFormat(DimensionType.VEC2, EncodingType.FLOAT, false));
            prim.SetVertexAccessor("TEXCOORD_0", uvAcc);
            var idxAcc = model.CreateAccessor();
            idxAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(i)).ToArray()), 0, i.Count, new AttributeFormat(DimensionType.SCALAR, EncodingType.UNSIGNED_INT, false));
            prim.SetIndexAccessor(idxAcc);
        }

        AddPrimitive(ironPos, ironNrm, ironUv, ironIdx, ironMat);
        AddPrimitive(logPos, logNrm, logUv, logIdx, logMat);

        var scene = model.UseScene("Default");
        var node = scene.CreateNode("Brazier");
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

    private static void ConfigureHud(ThingOverlayPass thingPass, string providerId, string title, string subtitle)
    {
        thingPass.SetThemeColors(
        [
            ("hud.panel", new ThingRgba(14, 18, 26, 210)),
            ("hud.border", new ThingRgba(218, 178, 112, 230)),
            ("hud.text", new ThingRgba(244, 240, 232, 255)),
        ]);

        var payload = BuildHudSurfaceMessagePack(providerId, "hud", 1, title, subtitle);
        thingPass.AdmitAndShowSurface(providerId, $"thing:surface:{providerId}.hud", payload);
    }

    private static byte[] BuildHudSurfaceMessagePack(string providerId, string label, long version, string title, string subtitle)
    {
        var w = new MsgPackWriter();

        void WriteDimPx(double px) { w.Array(2); w.UInt(0); w.Array(1); w.Double(px); }
        void WriteDimAuto() { w.Array(2); w.UInt(3); w.Array(0); }
        void WriteSize2(double width, double height, bool auto)
        {
            w.Array(2);
            if (auto) { WriteDimAuto(); WriteDimAuto(); }
            else { WriteDimPx(width); WriteDimPx(height); }
        }
        void WriteEdgesUniform(double px) { w.Array(4); WriteDimPx(px); WriteDimPx(px); WriteDimPx(px); WriteDimPx(px); }
        void WriteColorToken(string name) { w.Array(2); w.UInt(0); w.Array(1); w.Str(name); }
        void WriteColorRgba(byte r, byte g, byte b, byte a) { w.Array(2); w.UInt(1); w.Array(4); w.UInt(r); w.UInt(g); w.UInt(b); w.UInt(a); }
        void WriteBoolLiteral(bool v) { w.Array(2); w.UInt(0); w.Array(1); w.Bool(v); }
        void WriteTextLiteral(string text) { w.Array(2); w.UInt(0); w.Array(1); w.Str(text); }
        void WriteCommon(string id) { w.Array(3); w.Str(id); WriteBoolLiteral(true); w.Nil(); }

        void WriteBoxStyle(double pad, double gap, double margin = 0.0)
        {
            w.Array(26);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(1); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            WriteSize2(gap, gap, auto: false);
            WriteEdgesUniform(pad);
            WriteEdgesUniform(margin);
            WriteSize2(0, 0, auto: true);
            WriteSize2(0, 0, auto: true);
            WriteSize2(0, 0, auto: true);
            w.Array(2); w.UInt(0); w.Array(0);
            WriteEdgesUniform(0.0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Double(0.0);
            w.Double(0.0);
            WriteDimAuto();
            w.Array(0);
            w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            WriteDimAuto();
            WriteDimAuto();
            w.UInt(0);
            w.UInt(0);
        }

        void WriteTextNode(string id, string text)
        {
            w.Array(2);
            w.UInt(1);
            w.Array(9);
            WriteCommon(id);
            WriteTextLiteral(text);
            w.Str("body");
            w.Bool(false);
            w.Nil();
            w.Bool(false);
            w.Array(0);
            w.Array(0);
            w.Nil();
        }

        w.Array(6);
        w.Str(providerId);
        w.Str(label);
        w.Int(version);
        w.Str(title);

        w.Array(2);
        w.UInt(0);
        w.Array(5);
        WriteCommon("hud-card");
        WriteBoxStyle(pad: 14.0, gap: 5.0, margin: 18.0);

        w.Array(4);
        w.Array(2);
        w.UInt(1);
        w.Array(2);
        w.Array(2); w.UInt(0); w.Array(4); w.Double(0.0); w.Double(0.0); w.Double(620.0); w.Double(84.0);
        w.Array(2);
        w.Array(2); w.Double(0.0); WriteColorRgba(12, 16, 24, 224);
        w.Array(2); w.Double(1.0); WriteColorRgba(28, 34, 46, 206);
        w.Array(2);
        w.Array(2); w.UInt(0); w.Array(1); WriteColorToken("hud.border");
        w.Double(1.5);
        w.Array(4); w.Double(8.0); w.Double(8.0); w.Double(8.0); w.Double(8.0);
        w.Nil();

        w.Array(2); w.UInt(1); w.Array(0);

        w.Array(2);
        WriteTextNode("hud-title", title);
        WriteTextNode("hud-pipe", subtitle);

        w.Array(0);
        return w.ToArray();
    }

    private sealed class MsgPackWriter
    {
        private readonly List<byte> buf = new(512);
        public void Nil() => buf.Add(0xC0);
        public void Bool(bool v) => buf.Add(v ? (byte)0xC3 : (byte)0xC2);
        public void UInt(ulong v)
        {
            if (v <= 0x7F) buf.Add((byte)v);
            else if (v <= 0xFF) { buf.Add(0xCC); buf.Add((byte)v); }
            else if (v <= 0xFFFF) { buf.Add(0xCD); WriteU16((ushort)v); }
            else { buf.Add(0xCE); WriteU32((uint)v); }
        }
        public void Int(long v)
        {
            if (v >= 0) UInt((ulong)v);
            else { buf.Add(0xD3); WriteI64(v); }
        }
        public void Double(double v)
        {
            buf.Add(0xCB);
            Span<byte> tmp = stackalloc byte[8];
            BinaryPrimitives.WriteDoubleBigEndian(tmp, v);
            buf.AddRange(tmp);
        }
        public void Str(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            if (bytes.Length <= 31) buf.Add((byte)(0xA0 | bytes.Length));
            else if (bytes.Length <= 255) { buf.Add(0xD9); buf.Add((byte)bytes.Length); }
            else { buf.Add(0xDA); WriteU16((ushort)bytes.Length); }
            buf.AddRange(bytes);
        }
        public void Array(int count)
        {
            if (count <= 15) buf.Add((byte)(0x90 | count));
            else if (count <= 0xFFFF) { buf.Add(0xDC); WriteU16((ushort)count); }
            else { buf.Add(0xDD); WriteU32((uint)count); }
        }
        private void WriteU16(ushort v) { Span<byte> t = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(t, v); buf.AddRange(t); }
        private void WriteU32(uint v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(t, v); buf.AddRange(t); }
        private void WriteI64(long v) { Span<byte> t = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(t, v); buf.AddRange(t); }
        public byte[] ToArray() => buf.ToArray();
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
        throw new DirectoryNotFoundException("Could not locate Fensalir.sln above " + AppContext.BaseDirectory);
    }
}
