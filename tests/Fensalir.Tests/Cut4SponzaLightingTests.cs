using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut4SponzaLightingTests
{
    private const uint Width = 1280;
    private const uint Height = 720;

    private const string SponzaGltfPath = @"F:\Temp\sponza\Models\Sponza\glTF\Sponza.gltf";

    [Fact]
    public void LightClusterPass_SmallRangePointLights_InwardFrustumPlanes_CullAndAdmitAccurately()
    {
        const uint w = 128;
        const uint h = 128; // 8x8 tiles of 16x16
        const uint tilesX = w / LightClusterPass.TileSize;
        const uint tilesY = h / LightClusterPass.TileSize;
        const uint totalTiles = tilesX * tilesY;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var asyncCompute = new AsyncComputeQueue(
            device.Device,
            device.ComputeQueue,
            device.DirectQueue,
            frameRing.CurrentSlot.ComputeAllocator);
        using var lightCluster = new LightClusterPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        var view = Matrix4x4.CreateLookAt(Vector3.Zero, new Vector3(0f, 0f, -10f), Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1.0f, 0.1f, 100.0f);
        Assert.True(Matrix4x4.Invert(proj, out var invProj));

        // Reverse-Z depth for viewZ = -10.0m.
        var clipZ = Vector4.Transform(new Vector4(0f, 0f, -10f, 1f), proj);
        var reverseZAt10 = clipZ.Z / clipZ.W;

        // Upload a uniform depth texture at z = -10.0m.
        var rowPitch = ((w * 4u) + 255u) & ~255u;
        var uploadBytes = new byte[rowPitch * h];
        for (uint y = 0; y < h; y++)
        {
            var row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(
                uploadBytes.AsSpan((int)(y * rowPitch), (int)(w * 4u)));
            row.Fill(reverseZAt10);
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

        try
        {
            Vector3 WorldAtUvAndDepth(float u, float v, float linearDist)
            {
                var ndcX = u * 2.0f - 1.0f;
                var ndcY = 1.0f - v * 2.0f;
                var ray = Vector4.Transform(new Vector4(ndcX, ndcY, 0.5f, 1.0f), invProj);
                var dir = new Vector3(ray.X / ray.W, ray.Y / ray.W, ray.Z / ray.W);
                var scale = linearDist / MathF.Abs(dir.Z);
                return dir * scale;
            }

            // (a) Small-range light (0.35m < ~0.69m tile half-width) dead-center in tile (2, 3).
            var light0Pos = WorldAtUvAndDepth(2.5f / tilesX, 3.5f / tilesY, 10.0f);
            // (b) Small-range light (0.5m < ~1.32m tile width) on the edge between tiles (5, 2) and (6, 2).
            var light1Pos = WorldAtUvAndDepth(6.0f / tilesX, 2.5f / tilesY, 10.0f);

            var lights = new[]
            {
                PunctualLightGpu.CreatePoint(light0Pos, range: 0.35f, color: Vector3.One, intensity: 10f),
                PunctualLightGpu.CreatePoint(light1Pos, range: 0.5f, color: Vector3.One, intensity: 10f),
            };

            var headerSize = (ulong)totalTiles * 8UL;
            var indicesSize = (ulong)totalTiles * LightClusterPass.MaxLightsPerTile * 4UL;
            using var headerReadback = device.Device.CreateCommittedResource(
                HeapType.Readback,
                ResourceDescription.Buffer(headerSize),
                ResourceStates.CopyDest);
            using var indicesReadback = device.Device.CreateCommittedResource(
                HeapType.Readback,
                ResourceDescription.Buffer(indicesSize),
                ResourceStates.CopyDest);

            var slot = frameRing.BeginFrame();
            using var cmdInit = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct,
                slot.DirectAllocator);
            cmdInit.CopyTextureRegion(
                new TextureCopyLocation(depthTex, 0),
                0, 0, 0,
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
            cmdInit.ResourceBarrier(ResourceBarrier.BarrierTransition(
                depthTex, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource));
            cmdInit.Close();
            device.DirectQueue.ExecuteCommandList(cmdInit);
            var directToken = asyncCompute.SignalFromDirectQueue();

            var computeToken = asyncCompute.SubmitAfterDirect(slot, bindless, directToken, computeCmd =>
            {
                lightCluster.RecordCompute(computeCmd, slot.Index, depthSrv, view, invProj, lights);
            });
            asyncCompute.WaitOnDirectQueue(computeToken);

            using var cmdRead = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct,
                slot.DirectAllocator);
            lightCluster.TileHeaderBuffer.Transition(cmdRead, ResourceStates.CopySource);
            lightCluster.TileIndicesBuffer.Transition(cmdRead, ResourceStates.CopySource);
            cmdRead.CopyResource(headerReadback, lightCluster.TileHeaderBuffer.Resource);
            cmdRead.CopyResource(indicesReadback, lightCluster.TileIndicesBuffer.Resource);
            lightCluster.TileHeaderBuffer.Transition(cmdRead, ResourceStates.Common);
            lightCluster.TileIndicesBuffer.Transition(cmdRead, ResourceStates.Common);
            cmdRead.Close();
            device.DirectQueue.ExecuteCommandList(cmdRead);
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

            var headerSpan = headerReadback.Map<byte>(0, (int)headerSize);
            var indicesSpan = indicesReadback.Map<byte>(0, (int)indicesSize);
            try
            {
                var headers = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(headerSpan).ToArray();
                var indices = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(indicesSpan).ToArray();

                uint[] GetTileLights(uint tx, uint ty)
                {
                    var tid = ty * tilesX + tx;
                    var offset = headers[(int)(tid * 2)];
                    var count = headers[(int)(tid * 2 + 1)];
                    var result = new uint[count];
                    for (uint i = 0; i < count; i++)
                    {
                        result[i] = indices[(int)(offset + i)];
                    }
                    return result;
                }

                // (a) Light 0 (range 0.8m) must be in center tile (2, 3), excluded from distant tile (6, 6).
                Assert.Contains(0u, GetTileLights(2, 3));
                Assert.DoesNotContain(0u, GetTileLights(6, 6));

                // (b) Light 1 (range 1.5m) on edge between (5, 2) and (6, 2) must be in BOTH adjacent tiles, excluded from distant (0, 7).
                Assert.Contains(1u, GetTileLights(5, 2));
                Assert.Contains(1u, GetTileLights(6, 2));
                Assert.DoesNotContain(1u, GetTileLights(0, 7));
            }
            finally
            {
                indicesReadback.Unmap(0, null);
                headerReadback.Unmap(0, null);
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
    public void Cut4_RenderSponzaAtrium_PrepassAsyncGtaoContactShadowsTiledLightsSky_ZeroValidationErrors()
    {
        if (!File.Exists(SponzaGltfPath))
        {
            return;
        }

        var repoRoot = FindRepoRoot();
        var fontPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");
        var irrPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_irradiance.dds");
        var pmremPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_pmrem.dds");
        Assert.True(File.Exists(fontPath), $"Missing font asset: {fontPath}");
        Assert.True(File.Exists(irrPath), $"Missing irradiance DDS: {irrPath}");
        Assert.True(File.Exists(pmremPath), $"Missing PMREM DDS: {pmremPath}");

        var outputPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut4", "sponza_c4.png");

        using var device = FensalirDevice.CreateHeadless(
            Width,
            Height,
            enableDebugLayer: true,
            enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var asyncCompute = new AsyncComputeQueue(
            device.Device,
            device.ComputeQueue,
            device.DirectQueue,
            frameRing.CurrentSlot.ComputeAllocator);

        using var ibl = IblResources.LoadAndBake(device, bindless, irrPath, pmremPath);
        using var shadowPass = new ShadowPass(device, bindless, shadowMapSize: 2048, frameCount: frameRing.FrameCount);
        using var pbrPass = new PbrMeshPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);
        using var gtaoPass = new GtaoPass(device, bindless, Width, Height);
        using var contactShadowPass = new ContactShadowPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);
        using var lightClusterPass = new LightClusterPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(Vector3.Normalize(new Vector3(0.18f, 0.96f, 0.16f))), frameCount: frameRing.FrameCount);
        using var postPass = new PostPass(device, bindless, Width, Height);
        using var thingPass = new ThingOverlayPass(
            device,
            bindless,
            Width,
            Height,
            clientName: "fensalir.cut4",
            fontPath: fontPath,
            frameCount: frameRing.FrameCount);

        using var sponza = GltfMeshLoader.LoadFromFile(device, bindless, SponzaGltfPath);
        Assert.True(sponza.SubMeshes.Count >= 50, $"Expected Sponza to contain >= 50 submeshes, got {sponza.SubMeshes.Count}");

        thingPass.SetThemeColors(
        [
            ("hud.panel", new ThingRgba(14, 18, 26, 210)),
            ("hud.border", new ThingRgba(218, 178, 112, 230)),
            ("hud.text", new ThingRgba(244, 240, 232, 255)),
        ]);

        var surfacePayload = BuildHudSurfaceMessagePack(
            providerId: "fensalir.cut4",
            label: "hud",
            version: 1,
            title: "Fensalir v2 Sponza");
        thingPass.AdmitAndShowSurface(
            providerId: "fensalir.cut4",
            surfaceKey: "thing:surface:fensalir.cut4.hud",
            messagePackPayload: surfacePayload);

        // Classic Sponza Atrium courtyard view down the colonnade.
        var cameraPos = new Vector3(-7.2f, 2.2f, -0.4f);
        var target = new Vector3(7.0f, 3.6f, 0.2f);
        var up = Vector3.UnitY;
        var fovY = 55.0f * (MathF.PI / 180.0f);
        var aspect = (float)Width / Height;
        var nearPlane = 0.1f;
        var farPlane = 120.0f;
        var shadowFarPlane = 45.0f;

        var view = Matrix4x4.CreateLookAt(cameraPos, target, up);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(fovY, aspect, nearPlane, farPlane);
        var viewProj = view * proj;
        Assert.True(Matrix4x4.Invert(proj, out var invProj));
        Assert.True(Matrix4x4.Invert(viewProj, out var invViewProj));

        // High overhead sun angled slightly through the open atrium roof well onto the floor and arches.
        var sunDir = Vector3.Normalize(new Vector3(0.18f, 0.96f, 0.16f));
        var sunColor = new Vector3(1.0f, 0.94f, 0.84f);
        var sunIntensity = 18.0f;
        var iblIntensity = 1.05f;
        var clearBlack = new Color4(0.0f, 0.0f, 0.0f, 1.0f);

        // 6 warm courtyard brazier point lights along left & right shaded arcades + 1 warm spot light on far-wall lion relief.
        var punctualLights = new[]
        {
            PunctualLightGpu.CreatePoint(new Vector3(-5.0f, 1.9f, -4.6f), range: 11.0f, color: new Vector3(1.0f, 0.56f, 0.22f), intensity: 22.0f),
            PunctualLightGpu.CreatePoint(new Vector3( 0.5f, 1.9f, -4.6f), range: 11.0f, color: new Vector3(1.0f, 0.54f, 0.20f), intensity: 22.0f),
            PunctualLightGpu.CreatePoint(new Vector3( 6.0f, 1.9f, -4.6f), range: 11.0f, color: new Vector3(1.0f, 0.58f, 0.24f), intensity: 22.0f),
            PunctualLightGpu.CreatePoint(new Vector3(-5.0f, 1.9f,  4.6f), range: 11.0f, color: new Vector3(1.0f, 0.56f, 0.22f), intensity: 22.0f),
            PunctualLightGpu.CreatePoint(new Vector3( 0.5f, 1.9f,  4.6f), range: 11.0f, color: new Vector3(1.0f, 0.54f, 0.20f), intensity: 22.0f),
            PunctualLightGpu.CreatePoint(new Vector3( 6.0f, 1.9f,  4.6f), range: 11.0f, color: new Vector3(1.0f, 0.58f, 0.24f), intensity: 22.0f),
            PunctualLightGpu.CreateSpot(
                position: new Vector3(7.4f, 4.8f, 0.0f),
                direction: new Vector3(1.0f, -0.55f, 0.0f),
                range: 16.0f,
                color: new Vector3(1.0f, 0.72f, 0.42f),
                intensity: 55.0f,
                innerAngleDegrees: 18.0f,
                outerAngleDegrees: 34.0f),
        };

        // Readback buffers for verifying real GTAO darkening & contact shadow mask contrast on frame 3.
        var aoFootprint = GetPlacedFootprint(device.Device, Format.R16_Float, Width, Height, out var aoReadbackSize);
        var csFootprint = GetPlacedFootprint(device.Device, Format.R8_UNorm, Width, Height, out var csReadbackSize);
        using var aoReadback = device.Device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(aoReadbackSize),
            ResourceStates.CopyDest);
        using var csReadback = device.Device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(csReadbackSize),
            ResourceStates.CopyDest);

        var drawItems = new[] { new PbrMeshPass.DrawItem(sponza, Matrix4x4.Identity) };
        ulong completedFrameId = 0;

        for (ulong frameId = 1; frameId <= 3; frameId++)
        {
            var slot = frameRing.BeginFrame();
            var ringDone = frameRing.CompletedFrameId;
            if (ringDone > completedFrameId && ringDone < frameId)
            {
                completedFrameId = ringDone;
            }

            // Need a second command allocator/list split for prepass vs main so DirectQueue can execute prepass
            // and signal DirectToComputeFence BEFORE AsyncComputeQueue begins reading depth.
            using var cmdPre = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct,
                slot.DirectAllocator);
            cmdPre.Name = $"Fensalir.Cut4Prepass[{frameId}]";

            // 1. 4-split PSSM cascaded shadows
            var shadowDataSrv = shadowPass.Record(
                cmdPre,
                slot.Index,
                cameraPos,
                target,
                up,
                fovY,
                aspect,
                nearPlane,
                shadowFarPlane,
                sunDir,
                sunColor,
                sunIntensity,
                iblIntensity,
                drawItems,
                lambda: 0.75f,
                normalOffset: 0.045f,
                depthBias: 0.0010f);

            // 2. Reverse-Z Depth Prepass -> transitioned to NonPixelShaderResource for AsyncComputeQueue
            pbrPass.RecordDepthPrepass(cmdPre, slot.Index, viewProj, drawItems, transitionForComputeRead: true);

            cmdPre.Close();
            device.DirectQueue.ExecuteCommandList(cmdPre);
            var directPrepassToken = asyncCompute.SignalFromDirectQueue();

            // 3. Async Compute Queue: GTAO + bilateral blur, Contact Shadows, Tiled Light Culling
            var computeToken = asyncCompute.SubmitAfterDirect(slot, bindless, directPrepassToken, computeCmd =>
            {
                gtaoPass.RecordCompute(
                    computeCmd,
                    pbrPass.DepthSrv,
                    invProj,
                    radius: 1.35f,
                    intensity: 1.0f,
                    power: 1.55f,
                    falloffRange: 2.8f,
                    depthSigma: 0.006f);

                contactShadowPass.RecordCompute(
                    computeCmd,
                    slot.Index,
                    pbrPass.DepthSrv,
                    view,
                    proj,
                    invProj,
                    sunDir,
                    rayLength: 1.15f,
                    thickness: 0.16f,
                    bias: 0.015f,
                    strength: 0.85f);

                lightClusterPass.RecordCompute(
                    computeCmd,
                    slot.Index,
                    pbrPass.DepthSrv,
                    view,
                    invProj,
                    punctualLights);
            });

            // 4. DirectQueue waits on GPU for AsyncComputeQueue (zero CPU stall!)
            asyncCompute.WaitOnDirectQueue(computeToken);

            using var cmdMain = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct,
                slot.DirectAllocator);
            cmdMain.Name = $"Fensalir.Cut4Main[{frameId}]";

            // Transition async compute outputs from Common -> PixelShaderResource for PBR shading.
            gtaoPass.AoFinal.Transition(cmdMain, ResourceStates.PixelShaderResource);
            contactShadowPass.MaskTarget.Transition(cmdMain, ResourceStates.PixelShaderResource);
            lightClusterPass.TileHeaderBuffer.Transition(cmdMain, ResourceStates.PixelShaderResource);
            lightClusterPass.TileIndicesBuffer.Transition(cmdMain, ResourceStates.PixelShaderResource);

            // 5. PBR main shading pass (read-only Reverse-Z depth, zero overdraw!)
            pbrPass.Record(
                cmdMain,
                slot.Index,
                viewProj,
                cameraPos,
                drawItems,
                clearBlack,
                ibl,
                shadowDataSrv,
                usedDepthPrepass: true,
                aoSrv: gtaoPass.AoSrv,
                contactShadowSrv: contactShadowPass.ContactShadowSrv,
                lightBufferSrv: lightClusterPass.GetLightBufferSrv(slot.Index),
                tileLightHeaderSrv: lightClusterPass.TileHeaderSrv,
                tileLightIndicesSrv: lightClusterPass.TileIndicesSrv,
                tileCountX: lightClusterPass.TileCountX,
                lightCount: (uint)punctualLights.Length);

            // 6. Hillaire 2020 LUT-backed sky atmosphere at Reverse-Z depth == 0.0f
            atmospherePass.SetSunDirection(sunDir);
            atmospherePass.RecordComputeIfDirty(cmdMain, slot.Index);
            skyPass.Record(cmdMain, pbrPass, invViewProj, atmospherePass, sunDir, sunIntensity: 18.0f, skyExposure: 1.55f, sunColor: sunColor);

            // Copy AO & ContactShadow masks for numeric verification on final frame.
            if (frameId == 3)
            {
                gtaoPass.AoFinal.Transition(cmdMain, ResourceStates.CopySource);
                contactShadowPass.MaskTarget.Transition(cmdMain, ResourceStates.CopySource);

                cmdMain.CopyTextureRegion(
                    new TextureCopyLocation(aoReadback, aoFootprint),
                    0, 0, 0,
                    new TextureCopyLocation(gtaoPass.AoFinal.Resource, 0),
                    null);
                cmdMain.CopyTextureRegion(
                    new TextureCopyLocation(csReadback, csFootprint),
                    0, 0, 0,
                    new TextureCopyLocation(contactShadowPass.MaskTarget.Resource, 0),
                    null);
            }

            // Return cross-queue compute resources to Common so next frame starts cleanly.
            gtaoPass.AoFinal.Transition(cmdMain, ResourceStates.Common);
            contactShadowPass.MaskTarget.Transition(cmdMain, ResourceStates.Common);
            lightClusterPass.TileHeaderBuffer.Transition(cmdMain, ResourceStates.Common);
            lightClusterPass.TileIndicesBuffer.Transition(cmdMain, ResourceStates.Common);

            // 7. Bloom + ACES 2.0 tonemap HDR -> B8G8R8A8_UNorm backbuffer
            var rtv = device.GetCurrentRtv();
            postPass.Record(cmdMain, pbrPass.HdrColor, pbrPass.HdrColorSrv, rtv, exposure: 1.35f, bloomIntensity: 0.24f);

            // 8. Thing 2.1 GPU ABI v2 overlay
            thingPass.StepCompileAndRecord(
                cmdMain,
                slot.Index,
                nowMs: (long)(frameId * 16),
                frameId: frameId,
                completedFrameId: completedFrameId,
                dstRtv: rtv,
                scale: 1.0f);

            if (frameId == 3)
            {
                device.RecordCopyHeadlessToReadback(cmdMain);
            }

            cmdMain.Close();
            device.DirectQueue.ExecuteCommandList(cmdMain);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var validationErrors = device.DrainValidationErrors();
        Assert.True(
            validationErrors.Count == 0,
            $"Expected 0 D3D12 validation errors (GBV enabled), got {validationErrors.Count}:\n{string.Join("\n", validationErrors)}");

        var bgra = device.ReadHeadlessBgraPixels();
        PngImageWriter.WriteBgra(outputPath, (int)Width, (int)Height, bgra);
        Assert.True(File.Exists(outputPath), $"Sponza Cut 4 output PNG was not written: {outputPath}");

        // Verify real GTAO darkening (geometry pixels mean < 0.95 & > 0.25).
        var aoMean = ComputeR16FloatMean(aoReadback, aoFootprint);
        Assert.True(aoMean < 0.95f && aoMean > 0.25f, $"Expected real GTAO darkening (0.25 < mean < 0.95), got {aoMean:F4}");

        // Verify real contact shadow contrast.
        var (csOccluded, csLit) = CountContactShadowContrast(csReadback, csFootprint);
        Assert.True(csOccluded > 2000, $"Expected contact shadow occluded pixels (>2000), got {csOccluded}");
        Assert.True(csLit > 10000, $"Expected contact shadow lit pixels (>10000), got {csLit}");

        // Verify real lighting contrast in atrium interior.
        var (brightPixels, darkPixels) = CountBrightAndDarkPixels(bgra, x0: 120, y0: 180, x1: 1160, y1: 700, brightMin: 155, darkMax: 75);
        Assert.True(brightPixels > 5000, $"Expected sunlit/brazier bright atrium pixels, got {brightPixels}");
        Assert.True(darkPixels > 5000, $"Expected shaded darker atrium pixels, got {darkPixels}");

        // Verify blue procedural sky pixels visible through the open courtyard roof.
        var skyPixels = CountBlueSkyPixels(bgra, x0: 250, y0: 0, x1: 1050, y1: 220);
        Assert.True(skyPixels > 2000, $"Expected blue procedural sky pixels in open roof (>2000), got {skyPixels}");

        // Verify Thing 2.1 HUD/text pixels in top-left.
        var hudBrightPixels = CountPixelsAbove(bgra, x0: 0, y0: 0, x1: 600, y1: 160, minLuma: 140);
        Assert.True(hudBrightPixels > 300, $"Expected visible Thing 2.1 HUD/text pixels, got {hudBrightPixels}");
    }

    private static PlacedSubresourceFootPrint GetPlacedFootprint(
        ID3D12Device device,
        Format format,
        uint width,
        uint height,
        out ulong totalBytes)
    {
        var desc = ResourceDescription.Texture2D(format, width, height, 1, 1);
        var bytesPerPixel = format == Format.R16_Float ? 2u : 1u;
        var rowPitch = ((width * bytesPerPixel) + 255u) & ~255u;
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

    private static float ComputeR16FloatMean(ID3D12Resource readback, PlacedSubresourceFootPrint fp)
    {
        var span = readback.Map<byte>(0, (int)(fp.Offset + fp.Footprint.RowPitch * fp.Footprint.Height));
        try
        {
            double sum = 0.0;
            long count = 0;
            for (uint y = 0; y < fp.Footprint.Height; y++)
            {
                var rowStart = (int)(fp.Offset + y * fp.Footprint.RowPitch);
                var row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(
                    span.Slice(rowStart, (int)fp.Footprint.Width * 2));
                for (int x = 0; x < row.Length; x++)
                {
                    var v = (float)row[x];
                    if (float.IsFinite(v))
                    {
                        sum += v;
                        count++;
                    }
                }
            }
            return count > 0 ? (float)(sum / count) : 1.0f;
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static (int Occluded, int Lit) CountContactShadowContrast(ID3D12Resource readback, PlacedSubresourceFootPrint fp)
    {
        var span = readback.Map<byte>(0, (int)(fp.Offset + fp.Footprint.RowPitch * fp.Footprint.Height));
        try
        {
            var occluded = 0;
            var lit = 0;
            for (uint y = 0; y < fp.Footprint.Height; y++)
            {
                var rowStart = (int)(fp.Offset + y * fp.Footprint.RowPitch);
                for (uint x = 0; x < fp.Footprint.Width; x++)
                {
                    var v = span[rowStart + (int)x];
                    if (v < 210) occluded++;
                    else if (v >= 250) lit++;
                }
            }
            return (occluded, lit);
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static int CountBlueSkyPixels(byte[] bgra, int x0, int y0, int x1, int y1)
    {
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = y * (int)Width * 4;
            for (var x = x0; x < x1; x++)
            {
                var off = row + x * 4;
                var b = bgra[off];
                var r = bgra[off + 2];
                if (b > 90 && b > r + 15)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static (int Bright, int Dark) CountBrightAndDarkPixels(
        byte[] bgra,
        int x0,
        int y0,
        int x1,
        int y1,
        int brightMin,
        int darkMax)
    {
        var bright = 0;
        var dark = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = y * (int)Width * 4;
            for (var x = x0; x < x1; x++)
            {
                var off = row + x * 4;
                var luma = (bgra[off + 2] * 77 + bgra[off + 1] * 150 + bgra[off] * 29) >> 8;
                if (luma >= brightMin) bright++;
                else if (luma <= darkMax) dark++;
            }
        }
        return (bright, dark);
    }

    private static int CountPixelsAbove(byte[] bgra, int x0, int y0, int x1, int y1, int minLuma)
    {
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = y * (int)Width * 4;
            for (var x = x0; x < x1; x++)
            {
                var off = row + x * 4;
                var luma = (bgra[off + 2] * 77 + bgra[off + 1] * 150 + bgra[off] * 29) >> 8;
                if (luma >= minLuma) count++;
            }
        }
        return count;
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
        throw new DirectoryNotFoundException("Could not locate Fensalir.sln above test output directory.");
    }

    private static byte[] BuildHudSurfaceMessagePack(string providerId, string label, long version, string title)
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
        w.Array(2); w.UInt(0); w.Array(4); w.Double(0.0); w.Double(0.0); w.Double(520.0); w.Double(84.0);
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
        WriteTextNode("hud-title", "FENSALIR v2 // SPONZA CUT 4");
        WriteTextNode("hud-pipe", "ASYNC GTAO | CONTACT SHADOWS | TILED LIGHTS | SKY");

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
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteDoubleBigEndian(b, v);
            buf.AddRange(b);
        }
        public void Array(int count)
        {
            if (count < 16) buf.Add((byte)(0x90 | count));
            else { buf.Add(0xDC); WriteU16((ushort)count); }
        }
        public void Str(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            if (bytes.Length < 32) buf.Add((byte)(0xA0 | bytes.Length));
            else { buf.Add(0xD9); buf.Add((byte)bytes.Length); }
            buf.AddRange(bytes);
        }
        private void WriteU16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); buf.AddRange(b); }
        private void WriteU32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); buf.AddRange(b); }
        private void WriteI64(long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); buf.AddRange(b); }
        public byte[] ToArray() => buf.ToArray();
    }
}
