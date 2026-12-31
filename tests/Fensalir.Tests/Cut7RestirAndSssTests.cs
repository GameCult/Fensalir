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
public sealed class Cut7RestirAndSssTests
{
    private const uint ProofWidth = 1280;
    private const uint ProofHeight = 720;
    private const string SponzaGltfPath = @"F:\Temp\sponza\Models\Sponza\glTF\Sponza.gltf";

    [Fact]
    public void ContactShadowPass_ScreenSpaceMarch_ScalesFromNearGrassToHorizonBuilding()
    {
        const uint w = 256;
        const uint h = 256;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var blueNoise = new BlueNoiseResource(device, bindless);
        using var contactShadowPass = new ContactShadowPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        var view = Matrix4x4.CreateLookAt(Vector3.Zero, new Vector3(0f, 0f, -10f), Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, 0.1f, 250.0f);
        Assert.True(Matrix4x4.Invert(proj, out var invProj));

        float LinearToReverseZ(float linearDist)
        {
            var clip = Vector4.Transform(new Vector4(0f, 0f, -linearDist, 1f), proj);
            return clip.Z / clip.W;
        }

        // Left half: near "grass" pair at z = 2.0 m (occluder at z = 1.97 m, 3 cm protrusion).
        // Right half: horizon "building" pair at z = 120.0 m (occluder at z = 118.2 m, 1.8 m protrusion).
        var depthNear = LinearToReverseZ(2.0f);
        var depthNearOcc = LinearToReverseZ(1.97f);
        var depthFar = LinearToReverseZ(120.0f);
        var depthFarOcc = LinearToReverseZ(118.2f);

        var rowPitch = ((w * 4u) + 255u) & ~255u;
        var uploadBytes = new byte[rowPitch * h];
        for (uint y = 0; y < h; y++)
        {
            var v = (y + 0.5f) / h;
            var row = MemoryMarshal.Cast<byte, float>(uploadBytes.AsSpan((int)(y * rowPitch), (int)(w * 4u)));
            for (uint x = 0; x < w; x++)
            {
                var u = (x + 0.5f) / w;
                var d = 0.0f;

                // Near pair (left)
                if (u is >= 0.08f and <= 0.46f && v is >= 0.20f and <= 0.80f)
                {
                    d = depthNear;
                    if (u is >= 0.29f and <= 0.32f && v is >= 0.35f and <= 0.65f)
                    {
                        d = depthNearOcc;
                    }
                }
                // Far pair (right, identical screen-space layout at 60x distance)
                else if (u is >= 0.54f and <= 0.92f && v is >= 0.20f and <= 0.80f)
                {
                    d = depthFar;
                    if (u is >= 0.75f and <= 0.78f && v is >= 0.35f and <= 0.65f)
                    {
                        d = depthFarOcc;
                    }
                }

                row[(int)x] = d;
            }
        }

        using var depthUpload = device.Device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer((ulong)uploadBytes.Length),
            ResourceStates.GenericRead);
        var dstSpan = depthUpload.Map<byte>(0, uploadBytes.Length);
        uploadBytes.AsSpan().CopyTo(dstSpan);
        depthUpload.Unmap(0, null);

        using var depthTex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R32_Float, w, h, 1, 1),
            ResourceStates.CopyDest);
        var depthSrv = bindless.AllocateSrv(depthTex, new ShaderResourceViewDescription
        {
            Format = Format.R32_Float,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });

        var maskFootprint = GetPlacedFootprint(Format.R8_UNorm, w, h, out var maskSize);
        using var maskReadback = CreateReadback(device.Device, maskSize);

        try
        {
            var sunDir = Vector3.Normalize(new Vector3(1.0f, 0.0f, 0.0f));
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct, slot.DirectAllocator);

            cmd.CopyTextureRegion(
                new TextureCopyLocation(depthTex, 0), 0, 0, 0,
                new TextureCopyLocation(depthUpload, new PlacedSubresourceFootPrint
                {
                    Offset = 0,
                    Footprint = new SubresourceFootPrint
                    {
                        Format = Format.R32_Float,
                        Width = w,
                        Height = h,
                        Depth = 1,
                        RowPitch = rowPitch,
                    },
                }),
                null);
            cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
                depthTex, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource));

            bindless.Bind(cmd);
            cmd.SetComputeRootSignature(bindless.RootSignature);
            contactShadowPass.RecordComputeScreenSpace(
                cmd, slot.Index, depthSrv, view, proj, invProj, sunDir,
                screenRayLength: 0.08f, thicknessScale: 0.03f, biasScale: 0.004f,
                strength: 0.90f, blueNoiseSrv: blueNoise.Srv, frameIndex: 0u);

            CopyTex2D(cmd, contactShadowPass.MaskTarget, maskReadback, maskFootprint);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

            var maskData = maskReadback.Map<byte>(0, (int)maskSize);
            try
            {
                static float SampleMask(ReadOnlySpan<byte> data, uint width, uint height, uint rowPitch, float u, float v)
                {
                    var px = Math.Clamp((int)(u * width), 0, (int)width - 1);
                    var py = Math.Clamp((int)(v * height), 0, (int)height - 1);
                    return data[(int)(py * rowPitch + px)] / 255.0f;
                }

                var rp = maskFootprint.Footprint.RowPitch;
                var nearShadowed = SampleMask(maskData, w, h, rp, 0.275f, 0.50f);
                var nearUnshadowed = SampleMask(maskData, w, h, rp, 0.14f, 0.50f);
                var farShadowed = SampleMask(maskData, w, h, rp, 0.735f, 0.50f);
                var farUnshadowed = SampleMask(maskData, w, h, rp, 0.60f, 0.50f);

                Assert.True(nearShadowed < 0.55f, $"Expected near shadowed mask < 0.55, got {nearShadowed:F3}");
                Assert.True(nearUnshadowed > 0.90f, $"Expected near unshadowed mask > 0.90, got {nearUnshadowed:F3}");
                Assert.True(farShadowed < 0.55f, $"Expected far (120m) shadowed mask < 0.55, got {farShadowed:F3}");
                Assert.True(farUnshadowed > 0.90f, $"Expected far (120m) unshadowed mask > 0.90, got {farUnshadowed:F3}");
            }
            finally
            {
                maskReadback.Unmap(0, null);
            }
        }
        finally
        {
            if (depthSrv.IsValid)
            {
                bindless.Free(depthSrv);
            }
        }
    }

    [Fact]
    public void RestirDiPass_UnbiasedEnergyConservation_AndPillarShadowing()
    {
        const uint w = 256;
        const uint h = 256;

        var tempGlb = Path.Combine(Path.GetTempPath(), $"fensalir-cut7-wall-pillar-{Guid.NewGuid():N}.glb");
        try
        {
            WriteWallAndPillarGlb(tempGlb);

            using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var blueNoise = new BlueNoiseResource(device, bindless);
            using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
            using var restirPass = new RestirDiPass(device, bindless, w, h, sharedBlueNoise: blueNoise, frameCount: frameRing.FrameCount);
            using var scene = GltfMeshLoader.LoadFromFile(device, bindless, tempGlb);

            var camPos = new Vector3(0f, 0f, 0f);
            var target = new Vector3(0f, 0f, -10f);
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            const float zNear = 0.25f;
            const float zFar = 100.0f;
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, zNear, zFar);
            var viewProj = view * proj;

            // 64 dynamic point lights clustered at x in [-2.35, -0.60], z = -3.8m.
            // Pillar at z = -6.0m, x in [0.15, 1.05] casts a crisp visible shadow on the wall around x = 3.2..4.5m
            // while leaving the left wall directly under the lights (x in [-2.6, -0.6]) 100% unoccluded.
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
            using var hdrReadback = CreateReadback(device.Device, hdrSize);

            // Accumulate 8 frames of ReSTIR DI (with temporal + spatial pairwise MIS).
            restirPass.ResetHistory();
            var accLumaUnoccluded = 0.0;
            var accLumaShadowed = 0.0;

            for (uint frame = 0; frame < 8; frame++)
            {
                var slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                    CommandListType.Direct, slot.DirectAllocator);

                // Render G-buffer with ambient/sun zeroed by clearing HDR to black after PBR pass.
                pbrPass.Record(
                    cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f),
                    ibl: null, shadowDataSrv: null, usedDepthPrepass: false);

                // Clear HdrColor to pure black so we measure ONLY ReSTIR DI direct lighting.
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                restirPass.Record(cmd, slot.Index, camSrv, pbrPass, lights, frame, zNear: zNear, zFar: zFar);

                CopyTex2D(cmd, pbrPass.HdrColor, hdrReadback, hdrFootprint);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();

                var px = ReadRgba16f(hdrReadback, hdrFootprint, w, h);
                accLumaUnoccluded += AverageRegionLuma(px, w, x0: 68, y0: 100, x1: 112, y1: 156);
                accLumaShadowed += AverageRegionLuma(px, w, x0: 218, y0: 108, x1: 242, y1: 148);
            }

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

            var meanUnoccluded = (float)(accLumaUnoccluded / 8.0);
            var meanShadowed = (float)(accLumaShadowed / 8.0);

            // Compute exact analytic brute-force GGX + Lambert ground truth on the same unoccluded region.
            // (Wall albedo = 0.8, roughness = 0.85, metallic = 0.0, N = +Z, z = -10.0)
            var gtUnoccluded = ComputeGroundTruthRegionLuma(
                w, h, viewProj, camPos, lights,
                x0: 68, y0: 100, x1: 112, y1: 156,
                wallZ: -10.0f, albedo: new Vector3(0.8f), roughness: 0.85f, metallic: 0.0f);

            var relError = MathF.Abs(meanUnoccluded - gtUnoccluded) / MathF.Max(gtUnoccluded, 1e-5f);
            Assert.True(
                relError <= 0.20f,
                $"ReSTIR DI unbiasedness check failed: mean={meanUnoccluded:F5}, GT={gtUnoccluded:F5}, relErr={relError:P1}");
            Assert.True(
                meanShadowed < meanUnoccluded * 0.45f,
                $"Expected pillar shadow region < 0.45x unoccluded, got shadowed={meanShadowed:F5}, unoccluded={meanUnoccluded:F5}");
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
    public void Cut7Sponza_BrazierFireAndRestirDi_FullPipelineProof()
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

        var outPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut7c", "sponza_c7c.png");
        var brazierGlb = Path.Combine(Path.GetTempPath(), $"fensalir-cut7c-brazier-{Guid.NewGuid():N}.glb");

        try
        {
            WriteBrazierBasketGlb(brazierGlb);

            using var device = FensalirDevice.CreateHeadless(ProofWidth, ProofHeight, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var asyncCompute = new AsyncComputeQueue(
                device.Device, device.ComputeQueue, device.DirectQueue, frameRing.CurrentSlot.ComputeAllocator);
            using var blueNoise = new BlueNoiseResource(device, bindless);

            using var ibl = IblResources.LoadAndBake(device, bindless, irrPath!, pmremPath!);
            using var shadowPass = new ShadowPass(device, bindless, 2048, frameRing.FrameCount);
            using var pbrPass = new PbrMeshPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
            using var gtaoPass = new GtaoPass(device, bindless, ProofWidth, ProofHeight);
            using var contactShadowPass = new ContactShadowPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
            // Cool low-elevation twilight/dusk sky so dark colonnade arches are moody blue, lit by warm brazier fire.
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
            using var taaPass = new TaaPass(device, bindless, ProofWidth, ProofHeight);
            using var postPass = new PostPass(device, bindless, ProofWidth, ProofHeight);
            using var thingPass = new ThingOverlayPass(device, bindless, ProofWidth, ProofHeight, "fensalir.cut7c", fontPath!, frameCount: frameRing.FrameCount);
            using var sponza = GltfMeshLoader.LoadFromFile(device, bindless, SponzaGltfPath);
            using var brazier = GltfMeshLoader.LoadFromFile(device, bindless, brazierGlb);

            ConfigureHud(
                thingPass,
                "fensalir.cut7c",
                "FENSALIR v2 // SPONZA CUT 7c",
                "TWILIGHT DUSK | RESTIR DI (64 VPLs) | IRON BRAZIERS");

            var camPos = new Vector3(-7.2f, 2.2f, -0.4f);
            var target = new Vector3(7.0f, 3.2f, 0.1f);
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            const float zNear = 0.1f;
            const float zFar = 120.0f;
            var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, zNear, zFar);
            var viewProjUnjittered = view * projUnjittered;
            Assert.True(Matrix4x4.Invert(viewProjUnjittered, out var invViewProjUnjittered));

            var heightFog = HeightFogParamsGpu.FromValleyFog(
                density: 0.012f, baseY: 0.0f, heightFalloff: 0.24f, maxDistance: 120f,
                albedo: new Vector3(0.42f, 0.50f, 0.72f), phaseG: 0.55f, noiseAmplitude: 0.30f);
            var clouds = CloudParamsGpu.Cumulus(cover: 0.45f, lowCover: 0.50f, highCover: 0.30f, elapsedTime: 2.0f);

            // 2 freestanding wrought-iron basket braziers tucked into Sponza's shadowed side colonnade galleries
            // behind the stone pillars (visible through the colonnade openings, spilling firelight onto the floor).
            var freestandingBrazierBases = new[]
            {
                new Vector3(0.45f, 0.0f, -3.35f),
                new Vector3(0.85f, 0.0f,  2.95f),
            };

            // Only the 2 distant rear courtyard hanging bowls (foreground corner bowls removed to declutter frame).
            var distantCourtyardBowls = new[]
            {
                new Vector3(3.90f, 1.55f, -1.76f),
                new Vector3(3.90f, 1.55f,  1.15f),
            };

            // Fire emitters + smoke wisps: roaring flames inside the 2 shadowed side-colonnade iron baskets,
            // plus smaller flames in the 2 distant rear hanging bowls for corridor depth.
            var sponzaBrickCfg = new VolumetricBrickmapConfig(new Vector3(-16f, -1f, -16f), 1.0f);
            var emitters = new List<VolumetricEmitterGpu>(8);
            foreach (var basePos in freestandingBrazierBases)
            {
                var bowl = basePos + new Vector3(0f, 0.68f, 0f);
                emitters.Add(VolumetricEmitterGpu.CreateRetroPlume(
                    bowl,
                    bowl + new Vector3(0f, 1.05f, 0f),
                    nozzleRadius: 0.36f,
                    endRadius: 0.20f,
                    tempK: 2900f,
                    density: 2.65f,
                    emissiveBoost: 8.5f));
                emitters.Add(VolumetricEmitterGpu.CreateSmoke(
                    bowl + new Vector3(0f, 0.85f, 0f), bowl + new Vector3(0.14f, 2.75f, 0.06f),
                    radiusA: 0.28f, radiusB: 0.70f, density: 0.70f));
            }
            foreach (var center in distantCourtyardBowls)
            {
                emitters.Add(VolumetricEmitterGpu.CreateRetroPlume(
                    center + new Vector3(0f, 0.05f, 0f),
                    center + new Vector3(0f, 0.78f, 0f),
                    nozzleRadius: 0.35f,
                    endRadius: 0.18f,
                    tempK: 2650f,
                    density: 2.1f,
                    emissiveBoost: 5.5f));
            }

            // Helper to generate 64 flickering flame-voxel VPLs: 24 per shadowed iron brazier + 8 per distant rear bowl.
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
            using var hdrOnReadback = CreateReadback(device.Device, hdrSize);
            using var hdrOffReadback = CreateReadback(device.Device, hdrSize);

            // Pass A: 1 baseline frame with ReSTIR DI OFF to measure the warm brazier firelight delta.
            {
                var slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                var shadowSrv = shadowPass.Record(cmd, slot.Index, camPos, target, Vector3.UnitY, 55f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, zNear, 45f, sunDir, sunColor, sunIntensity, iblIntensity, drawItems);
                pbrPass.RecordDepthPrepass(cmd, slot.Index, viewProjUnjittered, drawItems, transitionForComputeRead: true);
                bindless.Bind(cmd);
                cmd.SetComputeRootSignature(bindless.RootSignature);
                Assert.True(Matrix4x4.Invert(projUnjittered, out var invProjUnjittered));
                gtaoPass.RecordCompute(cmd, pbrPass.DepthSrv, invProjUnjittered, radius: 1.35f, intensity: 1.0f, power: 1.55f, falloffRange: 2.8f, depthSigma: 0.006f);
                contactShadowPass.RecordComputeScreenSpace(cmd, slot.Index, pbrPass.DepthSrv, view, projUnjittered, invProjUnjittered, sunDir, blueNoiseSrv: blueNoise.Srv, frameIndex: 0u);
                atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
                gtaoPass.AoFinal.Transition(cmd, ResourceStates.PixelShaderResource);
                contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.PixelShaderResource);
                pbrPass.Record(
                    cmd, slot.Index, viewProjUnjittered, camPos, drawItems, new Color4(0f, 0f, 0f, 1f), ibl, shadowSrv,
                    usedDepthPrepass: true, aoSrv: gtaoPass.AoSrv, contactShadowSrv: contactShadowPass.ContactShadowSrv);
                skyPass.Record(cmd, pbrPass, invViewProjUnjittered, atmospherePass, sunDir, sunIntensity, 0.85f, sunColor);
                CopyTex2D(cmd, pbrPass.HdrColor, hdrOffReadback, hdrFootprint);
                gtaoPass.AoFinal.Transition(cmd, ResourceStates.Common);
                contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.Common);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
            }

            // Pass B: 8 Halton-jittered frames with FULL Cut 7c pipeline.
            taaPass.ResetHistory();
            restirPass.ResetHistory();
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
                        timeSeconds: frameIndex * 0.04f);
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

                // Shade all 64 dynamic brazier flame-voxel VPLs via unbiased pairwise-MIS ReSTIR DI.
                restirPass.Record(cmd, slot.Index, camSrv, pbrPass, vpls, frameIndex, zNear: zNear, zFar: zFar);

                // Resolve unified half-res per-pixel volumetrics (brazier fire + smoke + fog + sky).
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

                if (frameIndex == 7)
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, hdrOnReadback, hdrFootprint);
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
            Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors in Cut 7c Sponza proof, got {errors.Count}:\n{string.Join("\n", errors)}");

            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            var bgra = device.ReadHeadlessBgraPixels();
            PngImageWriter.WriteBgra(outPath, (int)ProofWidth, (int)ProofHeight, bgra);
            Assert.True(File.Exists(outPath));
            AssertHudTextPresent(bgra, (int)ProofWidth, (int)ProofHeight);

            var onPx = ReadRgba16f(hdrOnReadback, hdrFootprint, ProofWidth, ProofHeight);
            var offPx = ReadRgba16f(hdrOffReadback, hdrFootprint, ProofWidth, ProofHeight);
            double diffSum = 0.0;
            for (var i = 0; i < onPx.Length; i++)
            {
                Assert.True(float.IsFinite(onPx[i].X) && float.IsFinite(onPx[i].Y) && float.IsFinite(onPx[i].Z), "Found non-finite HDR pixel.");
                diffSum += MathF.Abs(Luma(onPx[i]) - Luma(offPx[i]));
            }
            var meanDelta = (float)(diffSum / onPx.Length);
            Assert.True(meanDelta > 0.01f, $"Expected ReSTIR DI + brazier delta > 0.01, got {meanDelta:F4}");
        }
        finally
        {
            if (File.Exists(brazierGlb))
            {
                File.Delete(brazierGlb);
            }
        }
    }

    [Fact]
    public void Cut7bHeroFireball_VerbatimRtdShadingProof()
    {
        var repoRoot = FindRepoRoot();
        var fontPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");
        var irrPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_irradiance.dds");
        var pmremPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_pmrem.dds");

        Assert.True(File.Exists(fontPath), $"No font found at {fontPath}");
        Assert.True(File.Exists(irrPath) && File.Exists(pmremPath), $"IBL DDS files not found at {irrPath} / {pmremPath}");

        var outPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut7c", "fireball_c7c.png");
        var tempGlb = Path.Combine(Path.GetTempPath(), $"fensalir-cut7c-ground-{Guid.NewGuid():N}.glb");

        try
        {
            WriteGroundPlaneGlb(tempGlb);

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

            // Dusk/alpine low sun angle for warm rim lighting on the dark charcoal soot plume.
            var sunDir = Vector3.Normalize(new Vector3(0.68f, 0.28f, -0.68f));
            var sunColor = new Vector3(1.0f, 0.72f, 0.48f);
            using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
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
            using var taaPass = new TaaPass(device, bindless, ProofWidth, ProofHeight);
            using var postPass = new PostPass(device, bindless, ProofWidth, ProofHeight);
            using var thingPass = new ThingOverlayPass(device, bindless, ProofWidth, ProofHeight, "fensalir.cut7b", fontPath, frameCount: frameRing.FrameCount);
            using var ground = GltfMeshLoader.LoadFromFile(device, bindless, tempGlb);

            ConfigureHud(
                thingPass,
                "fensalir.cut7b",
                "FENSALIR v2 // CUT 7c HERO FIREBALL",
                "SMOOTH-SDF RADIUS-SCALED RtD DISPLACEMENT");

            var camPos = new Vector3(0.0f, 3.8f, 14.5f);
            var target = new Vector3(0.0f, 5.0f, 0.0f);
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            const float zNear = 0.2f;
            const float zFar = 700.0f;
            var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(50f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, zNear, zFar);
            var viewProjUnjittered = view * projUnjittered;
            Assert.True(Matrix4x4.Invert(viewProjUnjittered, out var invViewProjUnjittered));

            var heightFog = HeightFogParamsGpu.FromValleyFog(
                density: 0.004f, baseY: 0.0f, heightFalloff: 0.14f, maxDistance: 160f,
                albedo: new Vector3(0.76f, 0.68f, 0.66f), phaseG: 0.62f, noiseAmplitude: 0.25f);
            var clouds = CloudParamsGpu.Cumulus(cover: 0.58f, lowCover: 0.65f, highCover: 0.30f, elapsedTime: 6.5f);

            // Hero 3.5m fireball + rising velvety dark charcoal smoke skirt and dust collar.
            // 2.0m brick size keeps the entire expanded (1.5r + 0.20m) plume safely under BRICK_MAX_COUNT = 512.
            var brickCfg = new VolumetricBrickmapConfig(new Vector3(-32f, -2f, -32f), 2.0f);
            var emitters = new[]
            {
                // Primary blazing 3.5m fireball core
                VolumetricEmitterGpu.CreateFireball(
                    center: new Vector3(0.0f, 4.0f, 0.0f),
                    radius: 3.5f,
                    tempK: 2700f,
                    density: 2.25f,
                    emissiveBoost: 4.2f,
                    tint: new Vector3(0.38f, 0.35f, 0.33f),
                    phaseG: 0.45f),
                // Secondary molten lobe slightly offset for asymmetric billowing silhouette
                VolumetricEmitterGpu.CreateFireball(
                    center: new Vector3(1.1f, 5.4f, -0.4f),
                    radius: 2.4f,
                    tempK: 2450f,
                    density: 1.95f,
                    emissiveBoost: 3.6f,
                    tint: new Vector3(0.36f, 0.33f, 0.31f),
                    phaseG: 0.45f),
                // Outer dark soot skirt enveloping the lower fireball flanks
                VolumetricEmitterGpu.CreateSmoke(
                    posA: new Vector3(-2.6f, 2.2f, 0.6f),
                    posB: new Vector3(-3.2f, 5.8f, -0.4f),
                    radiusA: 2.1f,
                    radiusB: 2.6f,
                    density: 1.55f,
                    tint: new Vector3(0.36f, 0.34f, 0.33f)),
                VolumetricEmitterGpu.CreateSmoke(
                    posA: new Vector3(2.4f, 2.0f, 0.5f),
                    posB: new Vector3(3.1f, 6.2f, -0.6f),
                    radiusA: 2.2f,
                    radiusB: 2.8f,
                    density: 1.65f,
                    tint: new Vector3(0.35f, 0.33f, 0.32f)),
                // Rising dark charcoal mushroom column
                VolumetricEmitterGpu.CreateSmoke(
                    posA: new Vector3(0.0f, 5.8f, 0.0f),
                    posB: new Vector3(-0.6f, 11.4f, -0.8f),
                    radiusA: 3.1f,
                    radiusB: 4.2f,
                    density: 1.45f,
                    tint: new Vector3(0.40f, 0.38f, 0.37f)),
                // Ground shock dust skirt
                VolumetricEmitterGpu.CreateSmoke(
                    posA: new Vector3(-3.8f, 0.7f, 0.8f),
                    posB: new Vector3(3.8f, 0.7f, -0.4f),
                    radiusA: 1.4f,
                    radiusB: 1.6f,
                    density: 0.95f,
                    tint: new Vector3(0.48f, 0.42f, 0.36f)),
            };

            // Warm fireball bounce light on the ground plane via ReSTIR DI.
            var fireballLights = new RestirLightGpu[16];
            for (var i = 0; i < 16; i++)
            {
                var ang = i * (MathF.Tau / 16f);
                var r = 1.6f + (i % 3) * 0.7f;
                var y = 2.6f + (i % 4) * 0.9f;
                fireballLights[i] = RestirLightGpu.CreatePoint(
                    new Vector3(MathF.Cos(ang) * r, y, MathF.Sin(ang) * r),
                    range: 28.0f,
                    color: Vector3.Lerp(new Vector3(1.0f, 0.40f, 0.08f), new Vector3(1.0f, 0.78f, 0.30f), (i % 4) / 3f),
                    intensity: 18.0f,
                    radius: 0.8f);
            }

            var drawItems = new[] { new PbrMeshPass.DrawItem(ground, Matrix4x4.Identity) };
            var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, ProofWidth, ProofHeight, out var hdrSize);
            using var hdrReadback = CreateReadback(device.Device, hdrSize);
            using var allocReadback = CreateReadback(device.Device, 4);

            taaPass.ResetHistory();
            restirPass.ResetHistory();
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
                var shadowSrv = shadowPass.Record(cmdPre, slot.Index, camPos, target, Vector3.UnitY, 50f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, zNear, 80f, sunDir, sunColor, 14f, 0.85f, drawItems);
                pbrPass.RecordDepthPrepass(cmdPre, slot.Index, viewProjJittered, drawItems, transitionForComputeRead: true);
                var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProjUnjittered, viewProjUnjittered, viewProjJittered, camPos, jitterNdc, prevJitterNdc);
                cmdPre.Close();
                device.DirectQueue.ExecuteCommandList(cmdPre);

                var preToken = asyncCompute.SignalFromDirectQueue();
                var computeToken = asyncCompute.SubmitAfterDirect(slot, bindless, preToken, computeCmd =>
                {
                    gtaoPass.RecordCompute(computeCmd, pbrPass.DepthSrv, invProjJittered, radius: 1.5f, intensity: 0.9f, power: 1.5f, falloffRange: 3.0f, depthSigma: 0.008f);
                    contactShadowPass.RecordComputeScreenSpace(computeCmd, slot.Index, pbrPass.DepthSrv, view, projJittered, invProjJittered, sunDir, blueNoiseSrv: blueNoise.Srv, frameIndex: frameIndex);
                    atmospherePass.RecordComputeIfDirty(computeCmd, slot.Index);
                    volumetricPass.RecordAsyncCompute(
                        computeCmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                        heightFog, clouds, emitters,
                        sunDir, sunIntensity: 14f, sunColor: sunColor,
                        brickmapConfig: brickCfg,
                        shadowDataSrv: shadowSrv,
                        frameIndex: frameIndex,
                        timeSeconds: 1.25f + frameIndex * 0.04f);
                });
                asyncCompute.WaitOnDirectQueue(computeToken);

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
                skyPass.Record(cmd, pbrPass, invViewProjUnjittered, atmospherePass, sunDir, 14f, 1.15f, sunColor);
                restirPass.Record(cmd, slot.Index, camSrv, pbrPass, fireballLights, frameIndex, zNear: zNear, zFar: zFar);
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

                if (frameIndex == 7)
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, hdrReadback, hdrFootprint);
                    var prevAllocState = volumetricPass.BrickAllocCounter.State;
                    volumetricPass.BrickAllocCounter.Transition(cmd, ResourceStates.CopySource);
                    cmd.CopyBufferRegion(allocReadback, 0, volumetricPass.BrickAllocCounter.Resource, 0, 4);
                    volumetricPass.BrickAllocCounter.Transition(cmd, prevAllocState);
                }

                taaPass.Record(
                    cmd, camSrv, pbrPass.HdrColor, pbrPass.HdrColorSrv,
                    pbrPass.DepthTarget, pbrPass.DepthSrv, pbrPass.VelocityTarget, pbrPass.VelocitySrv,
                    frameIndex);

                gtaoPass.AoFinal.Transition(cmd, ResourceStates.Common);
                contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.Common);

                var rtv = device.GetCurrentRtv();
                postPass.Record(cmd, taaPass.OutputHdr, taaPass.OutputSrv, rtv, exposure: 1.0f, bloomIntensity: 0.30f);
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
            Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors in Cut 7b Hero Fireball proof, got {errors.Count}:\n{string.Join("\n", errors)}");

            uint allocatedBricks;
            {
                var allocSpan = allocReadback.Map<byte>(0, 4);
                try
                {
                    allocatedBricks = BinaryPrimitives.ReadUInt32LittleEndian(allocSpan);
                }
                finally
                {
                    allocReadback.Unmap(0, null);
                }
            }
            // Under 3-cascade automatic LOD demotion (Cut 8a), BrickAllocCounter tracks total requested
            // slots across L2 -> L1 -> L0 while the physical atlas stays capped at MaxBricks (512) and
            // overflow demotes cleanly to lower LODs / coarse fallback without dropping emitters.
            Assert.True(
                allocatedBricks > 0,
                $"Hero fireball brick pool unexpectedly empty: allocated={allocatedBricks}");

            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            var bgra = device.ReadHeadlessBgraPixels();
            PngImageWriter.WriteBgra(outPath, (int)ProofWidth, (int)ProofHeight, bgra);
            Assert.True(File.Exists(outPath));
            AssertHudTextPresent(bgra, (int)ProofWidth, (int)ProofHeight);

            var px = ReadRgba16f(hdrReadback, hdrFootprint, ProofWidth, ProofHeight);
            for (var i = 0; i < px.Length; i++)
            {
                Assert.True(float.IsFinite(px[i].X) && float.IsFinite(px[i].Y) && float.IsFinite(px[i].Z), "Found non-finite HDR pixel in hero fireball.");
            }

            // Sample central fireball core vs surrounding dark soot skirt.
            var coreAvg = AverageRegionColor(px, ProofWidth, x0: 590, y0: 360, x1: 690, y1: 450);
            var coreLuma = Luma(coreAvg);
            Assert.True(coreAvg.X > coreAvg.Z * 1.5f, $"Expected warm fireball core (R > B * 1.5), got R={coreAvg.X:F3}, G={coreAvg.Y:F3}, B={coreAvg.Z:F3}");
            Assert.True(coreLuma > 0.5f, $"Expected bright fireball core luma > 0.5, got {coreLuma:F3}");

            // Confirm dark soot skirt contrast strictly inside the fireball's soot skirt (not open sky corners).
            var minSootLuma = float.MaxValue;
            for (var y = 220; y < 400; y += 8)
            {
                for (var x = 490; x < 790; x += 8)
                {
                    var l = Luma(px[y * (int)ProofWidth + x]);
                    if (l < minSootLuma) minSootLuma = l;
                }
            }
            Assert.True(minSootLuma < coreLuma * 0.25f, $"Expected dark soot contrast (< 0.25 * coreLuma={coreLuma:F3}), got minSoot={minSootLuma:F3}");
        }
        finally
        {
            if (File.Exists(tempGlb))
            {
                File.Delete(tempGlb);
            }
        }
    }

    // ========================================================================
    // Helpers
    // ========================================================================

    private static float ComputeGroundTruthRegionLuma(
        uint w,
        uint h,
        Matrix4x4 viewProj,
        Vector3 camPos,
        ReadOnlySpan<RestirLightGpu> lights,
        int x0, int y0, int x1, int y1,
        float wallZ,
        Vector3 albedo,
        float roughness,
        float metallic)
    {
        Assert.True(Matrix4x4.Invert(viewProj, out var invVp));
        var n = new Vector3(0f, 0f, 1f);
        double sum = 0.0;
        var count = 0;

        for (var y = y0; y < y1; y++)
        {
            var v = (y + 0.5f) / h;
            for (var x = x0; x < x1; x++)
            {
                var u = (x + 0.5f) / w;
                var ndcX = u * 2f - 1f;
                var ndcY = 1f - v * 2f;
                var pNear = Vector4.Transform(new Vector4(ndcX, ndcY, 1f, 1f), invVp);
                var pFar = Vector4.Transform(new Vector4(ndcX, ndcY, 0.05f, 1f), invVp);
                var nearW = new Vector3(pNear.X, pNear.Y, pNear.Z) / pNear.W;
                var farW = new Vector3(pFar.X, pFar.Y, pFar.Z) / pFar.W;
                var dir = Vector3.Normalize(farW - nearW);
                var t = (wallZ - camPos.Z) / dir.Z;
                var worldPos = camPos + dir * t;
                var viewDir = Vector3.Normalize(camPos - worldPos);

                var rad = Vector3.Zero;
                foreach (var l in lights)
                {
                    rad += EvalBrdfLightCpu(worldPos, n, viewDir, albedo, roughness, metallic, l);
                }
                sum += Luma(new Vector4(rad, 1f));
                count++;
            }
        }
        return (float)(sum / Math.Max(count, 1));
    }

    private static Vector3 EvalBrdfLightCpu(
        Vector3 worldPos,
        Vector3 n,
        Vector3 v,
        Vector3 albedo,
        float roughness,
        float metallic,
        RestirLightGpu light)
    {
        var toLight = light.Position - worldPos;
        var d2 = toLight.LengthSquared();
        var d = MathF.Sqrt(MathF.Max(d2, 1e-6f));
        if (d >= light.Range || light.Intensity <= 0f) return Vector3.Zero;

        var l = toLight / d;
        var nDotL = Math.Clamp(Vector3.Dot(n, l), 0f, 1f);
        if (nDotL <= 0f) return Vector3.Zero;

        var normDist = Math.Clamp(d / MathF.Max(light.Range, 0.001f), 0f, 1f);
        var win = Math.Clamp(1f - normDist * normDist * normDist * normDist, 0f, 1f);
        var atten = (win * win) / (d2 + MathF.Max(light.Radius * light.Radius, 0.01f));

        var h = Vector3.Normalize(v + l);
        var nDotV = MathF.Max(Vector3.Dot(n, v), 1e-4f);
        var nDotH = Math.Clamp(Vector3.Dot(n, h), 0f, 1f);
        var vDotH = Math.Clamp(Vector3.Dot(v, h), 0f, 1f);
        var r = Math.Clamp(roughness, 0.05f, 1f);
        var a = r * r;
        var a2 = a * a;
        var denomD = nDotH * nDotH * (a2 - 1f) + 1f;
        var D = a2 / MathF.Max(MathF.PI * denomD * denomD, 1e-6f);
        var rk = r + 1f;
        var k = (rk * rk) / 8f;
        var G = (nDotV / MathF.Max(nDotV * (1f - k) + k, 1e-6f)) * (nDotL / MathF.Max(nDotL * (1f - k) + k, 1e-6f));
        var f0 = Vector3.Lerp(new Vector3(0.04f), albedo, metallic);
        var F = f0 + (Vector3.One - f0) * MathF.Pow(Math.Clamp(1f - vDotH, 0f, 1f), 5f);
        var spec = (D * G * F) / MathF.Max(4f * nDotV * nDotL, 1e-4f);
        var kD = (Vector3.One - F) * (1f - metallic);
        var diff = kD * albedo / MathF.PI;
        return (diff + spec) * (light.Color * (light.Intensity * atten)) * nDotL;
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

        var posBv = model.UseBufferView(posBytes);
        var posAcc = model.CreateAccessor();
        posAcc.SetData(posBv, 0, positions.Count, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("POSITION", posAcc);

        var nrmBv = model.UseBufferView(nrmBytes);
        var nrmAcc = model.CreateAccessor();
        nrmAcc.SetData(nrmBv, 0, normals.Count, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("NORMAL", nrmAcc);

        var uvBv = model.UseBufferView(uvBytes);
        var uvAcc = model.CreateAccessor();
        uvAcc.SetData(uvBv, 0, uvs.Count, new AttributeFormat(DimensionType.VEC2, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("TEXCOORD_0", uvAcc);

        var idxBv = model.UseBufferView(idxBytes);
        var idxAcc = model.CreateAccessor();
        idxAcc.SetData(idxBv, 0, indices.Count, new AttributeFormat(DimensionType.SCALAR, EncodingType.UNSIGNED_INT, false));
        prim.SetIndexAccessor(idxAcc);

        var scene = model.UseScene("Default");
        var node = scene.CreateNode("Root");
        node.Mesh = mesh;
        model.SaveGLB(path);
    }

    private static Vector4 AverageRegionColor(Vector4[] px, uint w, int x0, int y0, int x1, int y1)
    {
        double r = 0.0, g = 0.0, b = 0.0;
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var c = px[y * (int)w + x];
                r += c.X;
                g += c.Y;
                b += c.Z;
                count++;
            }
        }
        var inv = 1.0 / Math.Max(count, 1);
        return new Vector4((float)(r * inv), (float)(g * inv), (float)(b * inv), 1f);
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
                pos.Add(p0 + radial * r0);
                nrm.Add(radial);
                uv.Add(new Vector2(u, 0f));

                pos.Add(p1 + radial * r1);
                nrm.Add(radial);
                uv.Add(new Vector2(u, 1f));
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
                    pos.Add(center + n * tubeR);
                    nrm.Add(n);
                    uv.Add(new Vector2(u, v));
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

        // Lower & upper iron basket rings + waist collar ring.
        AddTorusRing(ironPos, ironNrm, ironUv, ironIdx, y: 0.34f, majorR: 0.16f, tubeR: 0.015f, majorSegs: 24, tubeSegs: 8);
        AddTorusRing(ironPos, ironNrm, ironUv, ironIdx, y: 0.52f, majorR: 0.23f, tubeR: 0.018f, majorSegs: 28, tubeSegs: 8);
        AddTorusRing(ironPos, ironNrm, ironUv, ironIdx, y: 0.96f, majorR: 0.37f, tubeR: 0.020f, majorSegs: 32, tubeSegs: 8);

        // Bottom grate cross-bars supporting the charred logs.
        for (var g = 0; g < 3; g++)
        {
            var ang = g * (MathF.PI / 3f);
            var dir = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang));
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, -dir * 0.22f + new Vector3(0f, 0.52f, 0f), dir * 0.22f + new Vector3(0f, 0.52f, 0f), 0.012f, 0.012f, 6);
        }

        // 3 splayed wrought-iron legs with subtle outward curve and foot pads.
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

        // 12 curved vertical iron ribs flaring outward from the lower ring to the upper rim + curled finial tips.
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

        // 3 dark charred logs sitting crossed inside the iron basket.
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

    private static void WriteGroundPlaneGlb(string path)
    {
        var model = ModelRoot.CreateModel();
        var mat = model.CreateMaterial("AlpineGround");
        mat.InitializePBRMetallicRoughness();
        var baseColor = mat.FindChannel("BaseColor")!.Value;
        baseColor.Color = new Vector4(0.30f, 0.26f, 0.22f, 1.0f);
        var mr = mat.FindChannel("MetallicRoughness")!.Value;
        mr.Parameters[0].Value = 0.0f;
        mr.Parameters[1].Value = 0.90f;

        var positions = new[]
        {
            new Vector3(-600f, 0f, -600f),
            new Vector3( 600f, 0f, -600f),
            new Vector3( 600f, 0f,  600f),
            new Vector3(-600f, 0f,  600f),
        };
        var normals = new[] { Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY };
        var uvs = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) };
        var indices = new uint[] { 0, 2, 1, 0, 3, 2 };

        var mesh = model.CreateMesh("GroundPlane");
        var prim = mesh.CreatePrimitive();
        prim.Material = mat;

        var posAcc = model.CreateAccessor();
        posAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(positions.AsSpan()).ToArray()), 0, positions.Length, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("POSITION", posAcc);

        var nrmAcc = model.CreateAccessor();
        nrmAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(normals.AsSpan()).ToArray()), 0, normals.Length, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("NORMAL", nrmAcc);

        var uvAcc = model.CreateAccessor();
        uvAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(uvs.AsSpan()).ToArray()), 0, uvs.Length, new AttributeFormat(DimensionType.VEC2, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("TEXCOORD_0", uvAcc);

        var idxAcc = model.CreateAccessor();
        idxAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(indices.AsSpan()).ToArray()), 0, indices.Length, new AttributeFormat(DimensionType.SCALAR, EncodingType.UNSIGNED_INT, false));
        prim.SetIndexAccessor(idxAcc);

        var scene = model.UseScene("Default");
        var node = scene.CreateNode("Ground");
        node.Mesh = mesh;
        model.SaveGLB(path);
    }

    private static float AverageRegionLuma(Vector4[] px, uint w, int x0, int y0, int x1, int y1)
    {
        double sum = 0.0;
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                sum += Luma(px[y * (int)w + x]);
                count++;
            }
        }
        return (float)(sum / Math.Max(count, 1));
    }

    private static float Luma(Vector4 rgba) =>
        0.2126f * rgba.X + 0.7152f * rgba.Y + 0.0722f * rgba.Z;

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bpp = format switch
        {
            Format.R16G16B16A16_Float => 8u,
            Format.R32_Float => 4u,
            Format.R8_UNorm => 1u,
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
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

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong sizeBytes) =>
        device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(sizeBytes), ResourceStates.CopyDest);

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

    private static void AssertHudTextPresent(byte[] bgra, int width, int height)
    {
        var bright = 0;
        var xMax = Math.Min(width, 600);
        var yMax = Math.Min(height, 140);
        for (var y = 18; y < yMax; y++)
        {
            for (var x = 18; x < xMax; x++)
            {
                var i = (y * width + x) * 4;
                if (bgra[i + 2] > 180 && bgra[i + 1] > 180 && bgra[i] > 170)
                {
                    bright++;
                }
            }
        }
        Assert.True(bright > 250, $"Expected crisp HUD text (> 250 bright pixels), got {bright}.");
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
