using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut6UnifiedVolumetricsTests
{
    private const uint ProofWidth = 1280;
    private const uint ProofHeight = 720;
    private const string SponzaGltfPath = @"F:\Temp\sponza\Models\Sponza\glTF\Sponza.gltf";

    [Fact]
    public void SparseBrickmap_SkipsEmptyBricks_BlackbodyEmission_AndBeerLambertAttenuation()
    {
        const uint w = 256;
        const uint h = 256;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        var camPos = new Vector3(0f, 3f, 18f);
        var target = new Vector3(0f, 3f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, 0.25f, 200f);
        var viewProj = view * proj;
        Assert.True(Matrix4x4.Invert(viewProj, out var invViewProj));

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
        var indFootprint = GetPlacedFootprint(Format.R32_UInt, VolumetricBrickmapConfig.GridX, VolumetricBrickmapConfig.GridY, out var indRowSlice);
        indFootprint.Footprint.Depth = VolumetricBrickmapConfig.GridZ;
        var indTotalSize = (ulong)indFootprint.Footprint.RowPitch * VolumetricBrickmapConfig.GridY * VolumetricBrickmapConfig.GridZ;

        using var hdrSkyOnly = CreateReadback(device.Device, hdrSize);
        using var hdrZeroVol = CreateReadback(device.Device, hdrSize);
        using var hdrEmitters = CreateReadback(device.Device, hdrSize);
        using var counterReadback = CreateReadback(device.Device, 4);
        using var indReadback0 = CreateReadback(device.Device, indTotalSize);
        using var indReadback1 = CreateReadback(device.Device, indTotalSize);
        using var indReadback2 = CreateReadback(device.Device, indTotalSize);

        // 1. Clear-sky zero double-counting check: HeightFog.None + Clouds.None + 0 emitters.
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
            skyPass.Record(cmd, pbrPass, invViewProj, atmospherePass, sunDir, sunIntensity: 18f, skyExposure: 1.4f);

            CopyTex2D(cmd, pbrPass.HdrColor, hdrSkyOnly, hdrFootprint);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                HeightFogParamsGpu.None, CloudParamsGpu.None, [],
                sunDir, sunIntensity: 18f, frameIndex: 0u);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

            CopyTex2D(cmd, pbrPass.HdrColor, hdrZeroVol, hdrFootprint);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 2. Sparse brickmap emitter test: Fireball (left), Smoke plume (right), Dust cloud (top-right).
        var emitters = new[]
        {
            VolumetricEmitterGpu.CreateFireball(new Vector3(-4.0f, 3.0f, 2.0f), radius: 2.2f, tempK: 2600f, density: 2.0f, emissiveBoost: 6.0f),
            VolumetricEmitterGpu.CreateSmoke(new Vector3(4.0f, 1.5f, 2.0f), new Vector3(4.0f, 5.5f, 2.0f), radiusA: 2.4f, radiusB: 2.0f, density: 1.5f),
            VolumetricEmitterGpu.CreateDust(new Vector3(0.0f, 0.2f, 4.0f), new Vector3(2.5f, 0.8f, 4.0f), radiusA: 1.4f, radiusB: 1.2f, density: 0.7f),
        };

        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.35f, 0.45f, 0.58f, 1f));

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                HeightFogParamsGpu.None, CloudParamsGpu.None, emitters,
                sunDir, sunIntensity: 18f, frameIndex: 1u, timeSeconds: 0.5f);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

            CopyTex2D(cmd, pbrPass.HdrColor, hdrEmitters, hdrFootprint);

            volumetricPass.BrickAllocCounter.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(counterReadback, 0, volumetricPass.BrickAllocCounter.Resource, 0, 4);
            volumetricPass.BrickAllocCounter.Transition(cmd, ResourceStates.Common);

            var readbacks = new[] { indReadback0, indReadback1, indReadback2 };
            for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
            {
                var grid = volumetricPass.GetIndirectionGrid(c);
                grid.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyTextureRegion(
                    new TextureCopyLocation(readbacks[c], indFootprint),
                    0, 0, 0,
                    new TextureCopyLocation(grid.Resource, 0),
                    null);
                grid.Transition(cmd, ResourceStates.Common);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Verify FromNebula does not double-count base exponential Density with FillDensity.
        var nebula = HeightFogParamsGpu.FromNebula(
            fillDensity: 0.025f, fillDistance: 120f, fillExponent: 1.5f, fillOffset: 0f,
            patchDensity: 0.04f, floorOffset: 0f, floorBlend: 2f, patchBlend: 4f,
            luminance: 1.0f, extinction: 1.2f, tintLodExponent: 1.0f, safetyDistance: 0.5f);
        Assert.Equal(0.0f, nebula.Density);
        Assert.Equal(0.025f, nebula.FillDensity);

        // 3. Moving-camera check: shifted camera must stay finite with 0 GBV errors.
        var movedCamPos = camPos + new Vector3(1.5f, 0.25f, -1.2f);
        var movedView = Matrix4x4.CreateLookAt(movedCamPos, target, Vector3.UnitY);
        var movedViewProj = movedView * proj;
        using var hdrMoved = CreateReadback(device.Device, hdrSize);
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, movedViewProj, movedViewProj, viewProj, movedCamPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.35f, 0.45f, 0.58f, 1f));

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                HeightFogParamsGpu.FromValleyFog(density: 0.015f, maxDistance: 150f),
                CloudParamsGpu.None, emitters,
                sunDir, sunIntensity: 18f, frameIndex: 2u, timeSeconds: 0.52f);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);
            CopyTex2D(cmd, pbrPass.HdrColor, hdrMoved, hdrFootprint);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 4. Full vs Half march-scale agreement check (shared BlueNoiseResource, 0 GBV errors),
        //    plus post-dispose sharedBlueNoise survival check.
        using var hdrFull = CreateReadback(device.Device, hdrSize);
        using (var fullVolPass = new VolumetricPass(
            device, bindless, w, h,
            marchScale: VolumetricMarchScale.Full,
            sharedBlueNoise: volumetricPass.BlueNoise,
            frameCount: frameRing.FrameCount))
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.35f, 0.45f, 0.58f, 1f));

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            fullVolPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                HeightFogParamsGpu.None, CloudParamsGpu.None, emitters,
                sunDir, sunIntensity: 18f, frameIndex: 1u, timeSeconds: 0.5f);
            fullVolPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);
            CopyTex2D(cmd, pbrPass.HdrColor, hdrFull, hdrFootprint);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Wait before disposing fullVolPass while GPU work references it, then render again with volumetricPass
        // to prove sharedBlueNoise was NOT disposed by the borrower.
        device.WaitForIdle();

        // 5. Distant brickmap emitter (~45 m from camera, beyond old 34.65 m cutoff) inside brickmap AABB.
        var farFirePos = new Vector3(0f, 3f, -27f); // 45 m ahead of camPos=(0,3,18)
        var farCfg = new VolumetricBrickmapConfig(new Vector3(-32f, -4f, -48f), 2.0f);
        var farEmitters = new[]
        {
            VolumetricEmitterGpu.CreateFireball(farFirePos, radius: 3.0f, tempK: 2800f, density: 2.4f, emissiveBoost: 8.0f),
        };
        using var hdrFarEmitter = CreateReadback(device.Device, hdrSize);
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.10f, 0.14f, 0.22f, 1f));

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                HeightFogParamsGpu.None, CloudParamsGpu.None, farEmitters,
                sunDir, sunIntensity: 18f, brickmapConfig: farCfg, frameIndex: 3u, timeSeconds: 0.6f);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);
            CopyTex2D(cmd, pbrPass.HdrColor, hdrFarEmitter, hdrFootprint);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 6. Odd viewport dimension (255x127) Half-res sanity check with 0 GBV errors.
        using (var oddDevice = FensalirDevice.CreateHeadless(255, 127, enableDebugLayer: true, enableGpuBasedValidation: true))
        using (var oddBindless = new BindlessHeap(oddDevice.Device))
        using (var oddRing = new FrameRing(oddDevice.Device))
        using (var oddPbr = new PbrMeshPass(oddDevice, oddBindless, 255, 127, frameCount: oddRing.FrameCount))
        using (var oddAtmo = new AtmospherePass(oddDevice, oddBindless, AtmospherePreset.ClearSion(sunDir), frameCount: oddRing.FrameCount))
        using (var oddVol = new VolumetricPass(oddDevice, oddBindless, 255, 127, VolumetricMarchScale.Half, frameCount: oddRing.FrameCount))
        {
            Assert.Equal(128u, oddVol.MarchWidth);
            Assert.Equal(64u, oddVol.MarchHeight);
            var oddProj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 255f / 127f, 0.25f, 200f);
            var oddVp = view * oddProj;
            var slot = oddRing.BeginFrame();
            var camSrv = oddPbr.UpdateFrameCamera(slot.Index, oddVp, oddVp, oddVp, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = oddDevice.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            oddAtmo.RecordComputeIfDirty(cmd, slot.Index);
            oddPbr.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            oddPbr.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(oddPbr.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(oddPbr.HdrRtv, new Color4(0.2f, 0.3f, 0.4f, 1f));
            oddPbr.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            oddVol.RecordAsyncCompute(
                cmd, slot.Index, camSrv, oddPbr.DepthSrv, oddAtmo,
                HeightFogParamsGpu.FromValleyFog(density: 0.01f, maxDistance: 120f),
                CloudParamsGpu.None, emitters, sunDir, 18f, frameIndex: 0u);
            oddVol.RecordResolve(cmd, slot.Index, camSrv, oddPbr);
            cmd.Close();
            oddDevice.DirectQueue.ExecuteCommandList(cmd);
            oddRing.EndFrame(oddDevice.DirectQueue);
            oddDevice.WaitForIdle();
            var oddErrors = oddDevice.DrainValidationErrors();
            Assert.True(oddErrors.Count == 0, $"Expected 0 GBV errors on odd 255x127 viewport, got {oddErrors.Count}:\n{string.Join("\n", oddErrors)}");
        }

        device.WaitForIdle();

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        // Read back moved-camera HDR frame (asserts finite, non-NaN).
        _ = ReadRgba16f(hdrMoved, hdrFootprint, w, h);
        var fullPx = ReadRgba16f(hdrFull, hdrFootprint, w, h);
        var farEmitterPx = ReadRgba16f(hdrFarEmitter, hdrFootprint, w, h);

        // Verify clear-sky zero double-counting.
        var skyOnlyPx = ReadRgba16f(hdrSkyOnly, hdrFootprint, w, h);
        var zeroVolPx = ReadRgba16f(hdrZeroVol, hdrFootprint, w, h);
        var maxAbsDiff = 0f;
        for (var i = 0; i < skyOnlyPx.Length; i++)
        {
            maxAbsDiff = MathF.Max(maxAbsDiff, MathF.Abs(skyOnlyPx[i].X - zeroVolPx[i].X));
            maxAbsDiff = MathF.Max(maxAbsDiff, MathF.Abs(skyOnlyPx[i].Y - zeroVolPx[i].Y));
            maxAbsDiff = MathF.Max(maxAbsDiff, MathF.Abs(skyOnlyPx[i].Z - zeroVolPx[i].Z));
        }
        Assert.True(maxAbsDiff < 1e-3f, $"Expected clear-sky zero double-counting (maxAbsDiff < 1e-3), got {maxAbsDiff:F6}");

        // Verify sparse brickmap empty-skip ratio.
        var counterSpan = counterReadback.Map<uint>(0, 1);
        var allocatedBricks = counterSpan[0];
        counterReadback.Unmap(0, null);
        Assert.True(
            allocatedBricks > 0 && allocatedBricks < 1638,
            $"Expected 0 < allocatedBricks < 1638 (<10% of 16,384), got {allocatedBricks}");

        var readbackArr = new[] { indReadback0, indReadback1, indReadback2 };
        var totalNonEmptyBricks = 0;
        var emptyBricksL1 = 0;
        var slicePitch = (int)(indFootprint.Footprint.RowPitch * VolumetricBrickmapConfig.GridY);
        for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
        {
            var indSpan = readbackArr[c].Map<byte>(0, (int)indTotalSize);
            try
            {
                for (uint z = 0; z < VolumetricBrickmapConfig.GridZ; z++)
                {
                    for (uint y = 0; y < VolumetricBrickmapConfig.GridY; y++)
                    {
                        var row = MemoryMarshal.Cast<byte, uint>(
                            indSpan.Slice((int)(z * slicePitch + y * indFootprint.Footprint.RowPitch), (int)(VolumetricBrickmapConfig.GridX * 4)));
                        for (var x = 0; x < VolumetricBrickmapConfig.GridX; x++)
                        {
                            if (row[x] == VolumetricBrickmapConfig.EmptyBrick)
                            {
                                if (c == 1) emptyBricksL1++;
                            }
                            else
                            {
                                totalNonEmptyBricks++;
                            }
                        }
                    }
                }
            }
            finally
            {
                readbackArr[c].Unmap(0, null);
            }
        }
        Assert.True(totalNonEmptyBricks == (int)allocatedBricks, $"Indirection non-empty count {totalNonEmptyBricks} != alloc counter {allocatedBricks}");
        Assert.True(emptyBricksL1 > 14746, $"Expected >90% exact 0xFFFFFFFF empty skip on L1 (>14746), got {emptyBricksL1}");

        // Verify fireball warm blackbody emission & smoke Beer-Lambert attenuation.
        var emPx = ReadRgba16f(hdrEmitters, hdrFootprint, w, h);
        var fireballPos = ProjectToPixel(new Vector3(-4.0f, 3.3f, 2.0f), viewProj, w, h);
        var smokePos = ProjectToPixel(new Vector3(4.0f, 3.5f, 2.0f), viewProj, w, h);
        var emptyPos = (X: (int)(w / 2), Y: (int)(h / 5));

        var fireAvg = SampleBoxAvg(emPx, (int)w, (int)h, fireballPos.X, fireballPos.Y, 6);
        var smokeAvg = SampleBoxAvg(emPx, (int)w, (int)h, smokePos.X, smokePos.Y, 8);
        var emptyAvg = SampleBoxAvg(emPx, (int)w, (int)h, emptyPos.X, emptyPos.Y, 8);

        var fireLuma = Luma(fireAvg);
        var smokeLuma = Luma(smokeAvg);
        var emptyLuma = Luma(emptyAvg);

        Assert.True(
            fireAvg.X > fireAvg.Z * 1.3f,
            $"Expected warm fireball emission (R > 1.3*B), got {fireAvg}");
        Assert.True(
            fireLuma > emptyLuma * 1.5f,
            $"Expected fireball luma ({fireLuma:F3}) > 1.5x background ({emptyLuma:F3})");
        Assert.True(
            smokeLuma < emptyLuma * 0.85f,
            $"Expected smoke Beer-Lambert attenuation (smokeLuma={smokeLuma:F3} < 0.85 * emptyLuma={emptyLuma:F3})");

        // Verify Half and Full march scales agree on mean scene luminance.
        double halfMeanLuma = 0.0;
        double fullMeanLuma = 0.0;
        for (var i = 0; i < emPx.Length; i++)
        {
            halfMeanLuma += Luma(emPx[i]);
            fullMeanLuma += Luma(fullPx[i]);
        }
        halfMeanLuma /= emPx.Length;
        fullMeanLuma /= fullPx.Length;
        Assert.True(halfMeanLuma > 0.1 && fullMeanLuma > 0.1);
        var relScaleDiff = Math.Abs(halfMeanLuma - fullMeanLuma) / Math.Max(fullMeanLuma, 1e-4);
        Assert.True(
            relScaleDiff < 0.15,
            $"Expected Half ({halfMeanLuma:F4}) and Full ({fullMeanLuma:F4}) mean luminance within 15%, got {relScaleDiff:P2}");

        // Verify distant brickmap emitter at ~45 m (beyond old 34.65 m cutoff) is actually rendered.
        var farCenter = ProjectToPixel(farFirePos + new Vector3(0f, 0.5f, 0f), viewProj, w, h);
        var farCenterAvg = SampleBoxAvg(farEmitterPx, (int)w, (int)h, farCenter.X, farCenter.Y, 6);
        var farBgAvg = SampleBoxAvg(farEmitterPx, (int)w, (int)h, (int)(w / 5), (int)(h / 5), 6);
        Assert.True(
            Luma(farCenterAvg) > Luma(farBgAvg) * 2.0f && farCenterAvg.X > farCenterAvg.Z * 1.3f,
            $"Expected distant 45m fireball to render warmly (center={farCenterAvg}, bg={farBgAvg})");
    }

    [Fact]
    public void UnifiedMarcher_SponzaAndOutdoorProof_AllMediaActive()
    {
        if (!File.Exists(SponzaGltfPath))
        {
            throw new FileNotFoundException($"Missing Khronos Sponza glTF at {SponzaGltfPath}");
        }

        var repoRoot = FindRepoRoot();
        var fontPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");
        Assert.True(File.Exists(fontPath), $"Missing font asset: {fontPath}");
        var irrPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_irradiance.dds");
        var pmremPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_pmrem.dds");

        var sponzaOutPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut6c", "sponza_c6c.png");
        var outdoorOutPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut6c", "volumetrics_c6c.png");

        // Proof 1: Sponza with all media active vs baseline (fog/clouds/emitters off)
        var (sponzaMeanLuma, sponzaVolOffMeanDiff) = RenderSponzaProof(fontPath, irrPath, pmremPath, sponzaOutPath);
        Assert.True(sponzaMeanLuma > 0.05f, $"Expected Sponza meanLuma > 0.05, got {sponzaMeanLuma:F4}");
        Assert.True(sponzaVolOffMeanDiff > 0.005f, $"Expected measurable volumetric delta vs off baseline, got {sponzaVolOffMeanDiff:F5}");
        Assert.True(File.Exists(sponzaOutPath));

        // Proof 2: Outdoor Sunset + Nubis cumulus clouds + basin height fog + smoke/fireball/retro-plume + Thing 2.1 HUD
        var outdoorMeanLuma = RenderOutdoorProof(fontPath, outdoorOutPath);
        Assert.True(outdoorMeanLuma > 0.03f, $"Expected outdoor meanLuma > 0.03, got {outdoorMeanLuma:F4}");
        Assert.True(File.Exists(outdoorOutPath));
    }

    private static (float MeanLuma, float MeanDeltaVsOff) RenderSponzaProof(
        string fontPath,
        string irrPath,
        string pmremPath,
        string outputPath)
    {
        using var device = FensalirDevice.CreateHeadless(ProofWidth, ProofHeight, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var asyncCompute = new AsyncComputeQueue(
            device.Device, device.ComputeQueue, device.DirectQueue, frameRing.CurrentSlot.ComputeAllocator);

        using var ibl = IblResources.LoadAndBake(device, bindless, irrPath, pmremPath);
        using var shadowPass = new ShadowPass(device, bindless, 2048, frameRing.FrameCount);
        using var pbrPass = new PbrMeshPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
        using var gtaoPass = new GtaoPass(device, bindless, ProofWidth, ProofHeight);
        using var contactShadowPass = new ContactShadowPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
        using var lightClusterPass = new LightClusterPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.22f, 0.94f, 0.24f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        using var volumetricPass = new VolumetricPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
        using var taaPass = new TaaPass(device, bindless, ProofWidth, ProofHeight);
        using var postPass = new PostPass(device, bindless, ProofWidth, ProofHeight);
        using var thingPass = new ThingOverlayPass(device, bindless, ProofWidth, ProofHeight, "fensalir.cut6", fontPath, frameCount: frameRing.FrameCount);
        using var sponza = GltfMeshLoader.LoadFromFile(device, bindless, SponzaGltfPath);

        ConfigureHud(thingPass, "fensalir.cut6", "SPONZA CUT 6c // PER-PIXEL HALF-RES", "BLUE-NOISE MARCH | BILATERAL UPSAMPLE | CURL WISPS");

        var camPos = new Vector3(-7.2f, 2.2f, -0.4f);
        var target = new Vector3(7.0f, 3.6f, 0.2f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, 0.1f, 120f);
        var viewProjUnjittered = view * projUnjittered;
        Assert.True(Matrix4x4.Invert(viewProjUnjittered, out var invViewProjUnjittered));

        var sunColor = new Vector3(1.0f, 0.94f, 0.84f);
        var lights = new[]
        {
            PunctualLightGpu.CreatePoint(new Vector3(-5.0f, 1.9f, -4.6f), 11f, new Vector3(1.0f, 0.56f, 0.22f), 22f),
            PunctualLightGpu.CreatePoint(new Vector3( 0.5f, 1.9f, -4.6f), 11f, new Vector3(1.0f, 0.54f, 0.20f), 22f),
            PunctualLightGpu.CreatePoint(new Vector3( 6.0f, 1.9f, -4.6f), 11f, new Vector3(1.0f, 0.58f, 0.24f), 22f),
            PunctualLightGpu.CreatePoint(new Vector3(-5.0f, 1.9f,  4.6f), 11f, new Vector3(1.0f, 0.56f, 0.22f), 22f),
            PunctualLightGpu.CreatePoint(new Vector3( 0.5f, 1.9f,  4.6f), 11f, new Vector3(1.0f, 0.54f, 0.20f), 22f),
            PunctualLightGpu.CreatePoint(new Vector3( 6.0f, 1.9f,  4.6f), 11f, new Vector3(1.0f, 0.58f, 0.24f), 22f),
        };

        var heightFog = HeightFogParamsGpu.FromValleyFog(
            density: 0.022f, baseY: 0.0f, heightFalloff: 0.22f, maxDistance: 120f,
            albedo: new Vector3(0.84f, 0.86f, 0.92f), phaseG: 0.55f, noiseAmplitude: 0.4f);
        var clouds = CloudParamsGpu.Cumulus(cover: 0.55f, lowCover: 0.62f, highCover: 0.25f, elapsedTime: 2.0f);
        var emitters = new[]
        {
            VolumetricEmitterGpu.CreateFireball(new Vector3(1.2f, 1.6f, 0.0f), 1.35f, tempK: 2500f, density: 1.8f, emissiveBoost: 5.5f),
            VolumetricEmitterGpu.CreateSmoke(new Vector3(1.2f, 2.3f, 0.0f), new Vector3(1.6f, 7.2f, 0.4f), 1.0f, 1.9f, density: 1.1f),
            VolumetricEmitterGpu.CreateDust(new Vector3(-2.5f, 0.7f, -1.8f), new Vector3(4.5f, 1.1f, 1.8f), 1.2f, 1.4f, density: 0.45f),
        };

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, ProofWidth, ProofHeight, out var hdrSize);
        using var hdrOnReadback = CreateReadback(device.Device, hdrSize);
        using var hdrOffReadback = CreateReadback(device.Device, hdrSize);

        var drawItems = new[] { new PbrMeshPass.DrawItem(sponza, Matrix4x4.Identity) };
        var prevJitterNdc = Vector2.Zero;
        ulong completedFrameId = 0;

        // Pass A: 1 baseline frame with volumetrics off for delta check.
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var shadowSrv = shadowPass.Record(cmd, slot.Index, camPos, target, Vector3.UnitY, 55f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, 0.1f, 45f, sunDir, sunColor, 18f, 1.05f, drawItems);
            pbrPass.RecordDepthPrepass(cmd, slot.Index, viewProjUnjittered, drawItems, transitionForComputeRead: true);
            bindless.Bind(cmd);
            cmd.SetComputeRootSignature(bindless.RootSignature);
            Assert.True(Matrix4x4.Invert(projUnjittered, out var invProjUnjittered));
            gtaoPass.RecordCompute(cmd, pbrPass.DepthSrv, invProjUnjittered, radius: 1.35f, intensity: 1.0f, power: 1.55f, falloffRange: 2.8f, depthSigma: 0.006f);
            contactShadowPass.RecordCompute(cmd, slot.Index, pbrPass.DepthSrv, view, projUnjittered, invProjUnjittered, sunDir, rayLength: 1.15f, thickness: 0.16f, bias: 0.015f, strength: 0.85f);
            lightClusterPass.RecordCompute(cmd, slot.Index, pbrPass.DepthSrv, view, invViewProjUnjittered, lights);
            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            gtaoPass.AoFinal.Transition(cmd, ResourceStates.PixelShaderResource);
            contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.PixelShaderResource);
            lightClusterPass.TileHeaderBuffer.Transition(cmd, ResourceStates.PixelShaderResource);
            lightClusterPass.TileIndicesBuffer.Transition(cmd, ResourceStates.PixelShaderResource);
            pbrPass.Record(
                cmd, slot.Index, viewProjUnjittered, camPos, drawItems, new Color4(0f, 0f, 0f, 1f), ibl, shadowSrv,
                usedDepthPrepass: true, aoSrv: gtaoPass.AoSrv, contactShadowSrv: contactShadowPass.ContactShadowSrv,
                lightBufferSrv: lightClusterPass.GetLightBufferSrv(slot.Index),
                tileLightHeaderSrv: lightClusterPass.TileHeaderSrv,
                tileLightIndicesSrv: lightClusterPass.TileIndicesSrv,
                tileCountX: lightClusterPass.TileCountX,
                lightCount: (uint)lights.Length);
            skyPass.Record(cmd, pbrPass, invViewProjUnjittered, atmospherePass, sunDir, 18f, 1.45f, sunColor);
            CopyTex2D(cmd, pbrPass.HdrColor, hdrOffReadback, hdrFootprint);
            gtaoPass.AoFinal.Transition(cmd, ResourceStates.Common);
            contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.Common);
            lightClusterPass.TileHeaderBuffer.Transition(cmd, ResourceStates.Common);
            lightClusterPass.TileIndicesBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Pass B: 8 Halton-jittered frames with FULL Cut 4+5+6c pipeline.
        taaPass.ResetHistory();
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
            var shadowSrv = shadowPass.Record(cmdPre, slot.Index, camPos, target, Vector3.UnitY, 55f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, 0.1f, 45f, sunDir, sunColor, 18f, 1.05f, drawItems);
            pbrPass.RecordDepthPrepass(cmdPre, slot.Index, viewProjJittered, drawItems, transitionForComputeRead: true);
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProjJittered, viewProjUnjittered, viewProjUnjittered, camPos, jitterNdc, prevJitterNdc);
            cmdPre.Close();
            device.DirectQueue.ExecuteCommandList(cmdPre);

            var preToken = asyncCompute.SignalFromDirectQueue();
            var computeToken = asyncCompute.SubmitAfterDirect(slot, bindless, preToken, computeCmd =>
            {
                gtaoPass.RecordCompute(computeCmd, pbrPass.DepthSrv, invProjJittered, radius: 1.35f, intensity: 1.0f, power: 1.55f, falloffRange: 2.8f, depthSigma: 0.006f);
                contactShadowPass.RecordCompute(computeCmd, slot.Index, pbrPass.DepthSrv, view, projJittered, invProjJittered, sunDir, rayLength: 1.15f, thickness: 0.16f, bias: 0.015f, strength: 0.85f);
                lightClusterPass.RecordCompute(computeCmd, slot.Index, pbrPass.DepthSrv, view, invProjJittered, lights);
                atmospherePass.RecordComputeIfDirty(computeCmd, slot.Index);
                volumetricPass.RecordAsyncCompute(
                    computeCmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                    heightFog, clouds, emitters,
                    sunDir, sunIntensity: 18f, sunColor: sunColor,
                    shadowDataSrv: shadowSrv,
                    lightBufferSrv: lightClusterPass.GetLightBufferSrv(slot.Index),
                    lightCount: (uint)lights.Length,
                    frameIndex: frameIndex,
                    timeSeconds: frameIndex * 0.016f);
            });
            asyncCompute.WaitOnDirectQueue(computeToken);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            gtaoPass.AoFinal.Transition(cmd, ResourceStates.PixelShaderResource);
            contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.PixelShaderResource);
            lightClusterPass.TileHeaderBuffer.Transition(cmd, ResourceStates.PixelShaderResource);
            lightClusterPass.TileIndicesBuffer.Transition(cmd, ResourceStates.PixelShaderResource);
            pbrPass.Record(
                cmd, slot.Index, viewProjUnjittered, camPos, drawItems, new Color4(0f, 0f, 0f, 1f), ibl, shadowSrv,
                usedDepthPrepass: true, aoSrv: gtaoPass.AoSrv, contactShadowSrv: contactShadowPass.ContactShadowSrv,
                lightBufferSrv: lightClusterPass.GetLightBufferSrv(slot.Index),
                tileLightHeaderSrv: lightClusterPass.TileHeaderSrv,
                tileLightIndicesSrv: lightClusterPass.TileIndicesSrv,
                tileCountX: lightClusterPass.TileCountX,
                lightCount: (uint)lights.Length,
                prevViewProj: viewProjUnjittered,
                viewProjJittered: viewProjJittered,
                jitterNdc: jitterNdc,
                prevJitterNdc: prevJitterNdc);
            skyPass.Record(cmd, pbrPass, invViewProjUnjittered, atmospherePass, sunDir, 18f, 1.45f, sunColor);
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
            lightClusterPass.TileHeaderBuffer.Transition(cmd, ResourceStates.Common);
            lightClusterPass.TileIndicesBuffer.Transition(cmd, ResourceStates.Common);

            var rtv = device.GetCurrentRtv();
            postPass.Record(cmd, taaPass.OutputHdr, taaPass.OutputSrv, rtv, exposure: 1.25f, bloomIntensity: 0.24f);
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
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors in Sponza Cut 6c proof, got {errors.Count}:\n{string.Join("\n", errors)}");

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var bgra = device.ReadHeadlessBgraPixels();
        PngImageWriter.WriteBgra(outputPath, (int)ProofWidth, (int)ProofHeight, bgra);
        AssertHudTextPresent(bgra, (int)ProofWidth, (int)ProofHeight);

        var onPx = ReadRgba16f(hdrOnReadback, hdrFootprint, ProofWidth, ProofHeight);
        var offPx = ReadRgba16f(hdrOffReadback, hdrFootprint, ProofWidth, ProofHeight);
        double lumaSum = 0.0;
        double diffSum = 0.0;
        for (var i = 0; i < onPx.Length; i++)
        {
            lumaSum += Luma(onPx[i]);
            diffSum += MathF.Abs(Luma(onPx[i]) - Luma(offPx[i]));
        }
        return ((float)(lumaSum / onPx.Length), (float)(diffSum / onPx.Length));
    }

    private static float RenderOutdoorProof(string fontPath, string outputPath)
    {
        using var device = FensalirDevice.CreateHeadless(ProofWidth, ProofHeight, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var asyncCompute = new AsyncComputeQueue(
            device.Device, device.ComputeQueue, device.DirectQueue, frameRing.CurrentSlot.ComputeAllocator);

        using var pbrPass = new PbrMeshPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
        var sunsetPreset = AtmospherePreset.Sunset();
        using var atmospherePass = new AtmospherePass(device, bindless, sunsetPreset, frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        using var volumetricPass = new VolumetricPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
        using var taaPass = new TaaPass(device, bindless, ProofWidth, ProofHeight);
        using var postPass = new PostPass(device, bindless, ProofWidth, ProofHeight);
        using var thingPass = new ThingOverlayPass(device, bindless, ProofWidth, ProofHeight, "fensalir.cut6.outdoor", fontPath, frameCount: frameRing.FrameCount);

        ConfigureHud(thingPass, "fensalir.cut6.outdoor", "SUNSET CUT 6c // PER-PIXEL WISPS", "HILLAIRE SKY | NUBIS CLOUDS | BASIN FOG | CURL PLUMES");

        var camPos = new Vector3(0f, 3.2f, 22f);
        var target = new Vector3(4.0f, 7.2f, -20.0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, 0.25f, 50000f);
        var viewProjUnjittered = view * projUnjittered;
        Assert.True(Matrix4x4.Invert(viewProjUnjittered, out var invViewProjUnjittered));

        var sunDir = sunsetPreset.SunDir;
        var sunColor = new Vector3(1.0f, 0.78f, 0.56f);
        var heightFog = HeightFogParamsGpu.FromValleyFog(
            density: 0.014f, baseY: 0.0f, heightFalloff: 0.16f, maxDistance: 2500f,
            albedo: new Vector3(0.88f, 0.72f, 0.62f), phaseG: 0.62f, noiseAmplitude: 0.5f);
        var clouds = CloudParamsGpu.Cumulus(cover: 0.58f, lowCover: 0.65f, highCover: 0.35f, elapsedTime: 5.0f, densityScale: 0.016f);
        var emitters = new[]
        {
            VolumetricEmitterGpu.CreateFireball(new Vector3(-4.0f, 3.0f, 4.0f), 2.2f, tempK: 2600f, density: 2.2f, emissiveBoost: 6.5f),
            VolumetricEmitterGpu.CreateSmoke(new Vector3(-4.0f, 4.5f, 4.0f), new Vector3(-2.5f, 13.5f, 3.0f), 1.8f, 3.6f, density: 1.4f),
            VolumetricEmitterGpu.CreateRetroPlume(new Vector3(4.5f, 8.5f, 5.0f), new Vector3(4.5f, 0.8f, 5.0f), 0.7f, 2.2f, tempK: 2900f, density: 1.9f, emissiveBoost: 8.5f),
            VolumetricEmitterGpu.CreateDust(new Vector3(2.0f, 0.5f, 5.0f), new Vector3(8.5f, 1.8f, 5.5f), 2.2f, 2.6f, density: 0.85f),
        };

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, ProofWidth, ProofHeight, out var hdrSize);
        using var hdrReadback = CreateReadback(device.Device, hdrSize);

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
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProjJittered, viewProjUnjittered, viewProjUnjittered, camPos, jitterNdc, prevJitterNdc);

            using (var cmdPre = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
            {
                pbrPass.DepthTarget.Transition(cmdPre, ResourceStates.DepthWrite);
                cmdPre.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
                pbrPass.DepthTarget.Transition(cmdPre, ResourceStates.NonPixelShaderResource);
                cmdPre.Close();
                device.DirectQueue.ExecuteCommandList(cmdPre);
            }

            var directDone = asyncCompute.SignalFromDirectQueue();
            var computeToken = asyncCompute.SubmitAfterDirect(slot, bindless, directDone, computeCmd =>
            {
                atmospherePass.RecordComputeIfDirty(computeCmd, slot.Index);
                volumetricPass.RecordAsyncCompute(
                    computeCmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                    heightFog, clouds, emitters,
                    sunDir, sunIntensity: 20f, sunColor: sunColor,
                    frameIndex: frameIndex,
                    timeSeconds: frameIndex * 0.016f);
            });
            asyncCompute.WaitOnDirectQueue(computeToken);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            pbrPass.VelocityTarget.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
            cmd.ClearRenderTargetView(pbrPass.VelocityRtv, new Color4(0f, 0f, 0f, 0f));

            skyPass.Record(cmd, pbrPass, invViewProjUnjittered, atmospherePass, sunDir, 20f, 1.45f, sunColor);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

            if (frameIndex == 7)
            {
                CopyTex2D(cmd, pbrPass.HdrColor, hdrReadback, hdrFootprint);
            }

            taaPass.Record(
                cmd, camSrv, pbrPass.HdrColor, pbrPass.HdrColorSrv,
                pbrPass.DepthTarget, pbrPass.DepthSrv, pbrPass.VelocityTarget, pbrPass.VelocitySrv,
                frameIndex);
            var rtv = device.GetCurrentRtv();
            postPass.Record(cmd, taaPass.OutputHdr, taaPass.OutputSrv, rtv, exposure: 1.0f, bloomIntensity: 0.25f);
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
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors in outdoor Cut 6c proof, got {errors.Count}:\n{string.Join("\n", errors)}");

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var bgra = device.ReadHeadlessBgraPixels();
        PngImageWriter.WriteBgra(outputPath, (int)ProofWidth, (int)ProofHeight, bgra);
        AssertHudTextPresent(bgra, (int)ProofWidth, (int)ProofHeight);

        var px = ReadRgba16f(hdrReadback, hdrFootprint, ProofWidth, ProofHeight);
        double lumaSum = 0.0;
        for (var i = 0; i < px.Length; i++)
        {
            lumaSum += Luma(px[i]);
        }
        return (float)(lumaSum / px.Length);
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
        w.Array(2); w.UInt(0); w.Array(4); w.Double(0.0); w.Double(0.0); w.Double(580.0); w.Double(84.0);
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
            else { buf.Add(0xDC); WriteU16((ushort)count); }
        }
        public byte[] ToArray() => [.. buf];
        private void WriteU16(ushort v) { Span<byte> t = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(t, v); buf.AddRange(t); }
        private void WriteU32(uint v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(t, v); buf.AddRange(t); }
        private void WriteI64(long v) { Span<byte> t = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(t, v); buf.AddRange(t); }
    }

    private static (int X, int Y) ProjectToPixel(Vector3 worldPos, Matrix4x4 viewProj, uint width, uint height)
    {
        var clip = Vector4.Transform(new Vector4(worldPos, 1f), viewProj);
        var ndc = new Vector2(clip.X / clip.W, clip.Y / clip.W);
        return ((int)((ndc.X * 0.5f + 0.5f) * width), (int)((0.5f - ndc.Y * 0.5f) * height));
    }

    private static Vector4 SampleBoxAvg(Vector4[] pixels, int w, int h, int cx, int cy, int half)
    {
        var sum = Vector4.Zero;
        var count = 0;
        for (var y = Math.Max(0, cy - half); y <= Math.Min(h - 1, cy + half); y++)
        {
            for (var x = Math.Max(0, cx - half); x <= Math.Min(w - 1, cx + half); x++)
            {
                sum += pixels[y * w + x];
                count++;
            }
        }
        return count > 0 ? sum / count : Vector4.Zero;
    }

    private static float Luma(Vector4 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

    private static void AssertHudTextPresent(byte[] bgra, int width, int height)
    {
        var brightTextPixels = 0;
        for (var y = 26; y < Math.Min(height, 84); y++)
        {
            for (var x = 28; x < Math.Min(width, 520); x++)
            {
                var idx = (y * width + x) * 4;
                var b = bgra[idx + 0];
                var g = bgra[idx + 1];
                var r = bgra[idx + 2];
                if (r > 180 && g > 170 && b > 150)
                {
                    brightTextPixels++;
                }
            }
        }
        Assert.True(brightTextPixels > 80, $"Expected visible Thing 2.1 HUD text glyphs inside HUD card, found only {brightTextPixels} bright pixels.");
    }

    private static void CopyTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource tex,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint footprint)
    {
        var prevState = tex.State;
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, footprint),
            0, 0, 0,
            new TextureCopyLocation(tex.Resource, 0),
            null);
        tex.Transition(cmd, prevState);
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong byteSize) =>
        device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(byteSize), ResourceStates.CopyDest);

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        uint bpp = format switch
        {
            Format.R16G16B16A16_Float => 8u,
            Format.R8G8B8A8_UNorm => 4u,
            Format.R32_UInt => 4u,
            _ => throw new NotSupportedException($"Unsupported format {format}"),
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

    private static Vector4[] ReadRgba16f(
        ID3D12Resource readback,
        PlacedSubresourceFootPrint footprint,
        uint width,
        uint height)
    {
        var result = new Vector4[width * height];
        var span = readback.Map<byte>(0, (int)(footprint.Footprint.RowPitch * height));
        try
        {
            for (uint y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(
                    span.Slice((int)(y * footprint.Footprint.RowPitch), (int)(width * 8u)));
                for (uint x = 0; x < width; x++)
                {
                    var r = (float)row[(int)(x * 4 + 0)];
                    var g = (float)row[(int)(x * 4 + 1)];
                    var b = (float)row[(int)(x * 4 + 2)];
                    var a = (float)row[(int)(x * 4 + 3)];
                    Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) && float.IsFinite(a),
                        $"Non-finite HDR pixel at ({x},{y}): ({r},{g},{b},{a})");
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
        throw new DirectoryNotFoundException("Could not locate Fensalir.sln");
    }
}
