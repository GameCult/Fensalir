using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class SaltyR2dVolumetricsPortalHardeningTests
{
    // ========================================================================
    // CPU Tests
    // ========================================================================

    [Fact]
    [Trait("Category", "Cpu")]
    public void VolumetricPass_SanitizeEmitters_DropsHostileAndClampsValues_PreservesValidBounds()
    {
        var validFlame = VolumetricEmitterGpu.CreateBrazierFlame(
            new Vector3(1f, 0f, -2f),
            new Vector3(1f, 1.5f, -2f),
            baseRadius: 0.4f,
            tipRadius: 0.2f,
            tempK: 1e9f,
            density: 1e9f,
            emissiveBoost: float.PositiveInfinity);

        var emitters = new VolumetricEmitterGpu[]
        {
            VolumetricEmitterGpu.CreateBrazierFlame(Vector3.Zero, Vector3.UnitY, density: float.NaN),
            VolumetricEmitterGpu.CreateBrazierFlame(new Vector3(float.NaN, 0f, 0f), Vector3.UnitY, density: 2.0f),
            VolumetricEmitterGpu.CreateBrazierFlame(Vector3.Zero, new Vector3(0f, float.PositiveInfinity, 0f), density: 2.0f),
            VolumetricEmitterGpu.CreateBrazierFlame(Vector3.Zero, Vector3.UnitY, baseRadius: float.NaN, density: 2.0f),
            VolumetricEmitterGpu.CreateBrazierFlame(Vector3.Zero, Vector3.UnitY, density: 0f),
            validFlame,
        };

        var dst = new VolumetricEmitterGpu[emitters.Length];
        VolumetricPass.SanitizeEmittersAndComputeBounds(emitters, dst, out var validCount, out var activeMin, out var activeMax);

        Assert.Equal(1, validCount);
        Assert.Equal(65504f, dst[0].Density);
        Assert.Equal(65504f, dst[0].TempK);
        Assert.Equal(0f, dst[0].EmissiveBoost);
        Assert.True(IsFiniteVec3(activeMin) && IsFiniteVec3(activeMax));
        Assert.True(activeMax.X > activeMin.X && activeMax.Y > activeMin.Y && activeMax.Z > activeMin.Z);
        Assert.True(activeMin.X <= 1f && activeMax.X >= 1f);

        // Only hostile emitters -> empty bounds (activeMin > activeMax) and validCount == 0.
        VolumetricPass.SanitizeEmittersAndComputeBounds(emitters.AsSpan(0, 5), dst, out var noneCount, out var emptyMin, out var emptyMax);
        Assert.Equal(0, noneCount);
        Assert.True(emptyMax.X < emptyMin.X);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void SparseFluidBrickManager_HostileInputs_AndInjectorCap_PreserveLiveBricks()
    {
        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var camPos = new Vector3(2f, 6f, 16f);
        const float pixelAngle = 0.001f;
        const float dt = 1f / 60f;

        // 1. SelectLod(+Inf) and NaN must return maxLod, not 0.
        Assert.Equal(3, SparseFluidBrickManager.SelectLod(new Vector3(1e38f, 0f, 0f), 1f, Vector3.Zero, 0.01f, 0, 3));
        Assert.Equal(3, SparseFluidBrickManager.SelectLod(new Vector3(float.NaN, 0f, 0f), 1f, Vector3.Zero, 0.01f, 0, 3));

        // 2. SparseFluidInjectorGpu.Create sanitizes hostile velDir and non-positive/NaN radius.
        var badInj = SparseFluidInjectorGpu.Create(
            SparseFluidInjectorMode.Sphere,
            Vector3.Zero,
            Vector3.Zero,
            radius: float.NaN,
            velDir: new Vector3(1e35f, 0f, 0f),
            speed: 10f,
            soot: 1f,
            dust: 1f,
            temp: 1f,
            fuel: 1f,
            dustTint: Vector3.One);
        Assert.Equal(0f, badInj.Radius);
        Assert.Equal(1f, badInj.VelDirX, precision: 5);
        Assert.Equal(0f, badInj.VelDirY, precision: 5);

        var zeroRadInj = SparseFluidInjectorGpu.Create(
            SparseFluidInjectorMode.Sphere,
            Vector3.Zero,
            Vector3.Zero,
            radius: -2f,
            velDir: new Vector3(float.NaN, 1f, 0f),
            speed: 1f,
            soot: 1f,
            dust: 0f,
            temp: 0f,
            fuel: 0f,
            dustTint: Vector3.One);
        Assert.Equal(0f, zeroRadInj.Radius);
        Assert.Equal(Vector3.Zero, zeroRadInj.VelDir);

        // 3. Hostile inj.Tint = NaN and cameraPos = NaN retain finite DustTint and existing toroidal window.
        var nanTintInj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                new Vector3(2f, 6f, 2f),
                new Vector3(2f, 6f, 2f),
                radius: 0.75f,
                velDir: Vector3.UnitY,
                speed: 1f,
                soot: 2f,
                dust: 2f,
                temp: 2f,
                fuel: 0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 180) with
            {
                TintR = float.NaN,
                TintG = 5.0f,
                TintB = -2.0f,
            },
        };

        mgr.StepLifecycle(camPos, pixelAngle, dt, nanTintInj, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
        var countAfterValidCam = mgr.ActiveBrickCount;
        Assert.True(countAfterValidCam > 0);
        var slot0 = (int)mgr.ActiveBrickIds[0];
        var meta0 = mgr.BrickMetas[slot0];
        Assert.Equal(0u, meta0.PackedDustTint & 0xFFu);
        Assert.Equal(0xFFu, (meta0.PackedDustTint >> 8) & 0xFFu);
        Assert.Equal(0u, (meta0.PackedDustTint >> 16) & 0xFFu);

        // Step again with cameraPos = NaN -> window must NOT snap to (0,0,0) or evict bricks far from origin!
        var farCam = new Vector3(120f, 10f, 120f);
        var farInj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                new Vector3(120f, 10f, 115f),
                new Vector3(120f, 10f, 115f),
                radius: 0.75f,
                velDir: Vector3.UnitY,
                speed: 1f,
                soot: 2f,
                dust: 2f,
                temp: 2f,
                fuel: 0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 210),
        };
        mgr.StepLifecycle(farCam, pixelAngle, dt, farInj, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
        var farCount = mgr.ActiveBrickCount;
        Assert.True(farCount > 0);

        mgr.StepLifecycle(new Vector3(float.NaN, 0f, 0f), pixelAngle, dt, farInj, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
        Assert.Equal(farCount, mgr.ActiveBrickCount);

        // 4. > 256 injectors: injector at index 256+ must be truncated matching GPU upload so it cannot evict live bricks.
        var mgrCap = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var manyInjectors = new SparseFluidInjectorGpu[SparseFluidPass.MaxInjectors + 8];
        for (var i = 0; i < SparseFluidPass.MaxInjectors; i++)
        {
            manyInjectors[i] = SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                new Vector3(2f, 6f, 2f),
                new Vector3(2f, 6f, 2f),
                radius: 0.5f,
                velDir: Vector3.UnitY,
                speed: 1f,
                soot: 1f,
                dust: 0f,
                temp: 0f,
                fuel: 0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 128);
        }
        // Extra injectors beyond 256 placed elsewhere with high priority 255 -> must be ignored.
        for (var i = SparseFluidPass.MaxInjectors; i < manyInjectors.Length; i++)
        {
            manyInjectors[i] = SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                new Vector3(12f, 6f, 12f),
                new Vector3(12f, 6f, 12f),
                radius: 0.5f,
                velDir: Vector3.UnitY,
                speed: 1f,
                soot: 1f,
                dust: 0f,
                temp: 2f,
                fuel: 0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 255);
        }
        mgrCap.StepLifecycle(camPos, pixelAngle, dt, manyInjectors, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
        var outOfRangeBx = (int)MathF.Floor((12f - SparseFluidConstants.WorldOrigin.X) / SparseFluidConstants.BrickSizes[0]);
        var outOfRangeBz = (int)MathF.Floor((12f - SparseFluidConstants.WorldOrigin.Z) / SparseFluidConstants.BrickSizes[0]);
        var inRangeBy = (int)MathF.Floor((6f - SparseFluidConstants.WorldOrigin.Y) / SparseFluidConstants.BrickSizes[0]);
        Assert.False(mgrCap.TryGetSlot(0, outOfRangeBx, inRangeBy, outOfRangeBz, out _));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void AtmospherePreset_AndCascadeOriginSize_SanitizeHostileValues()
    {
        var hostile = AtmospherePreset.ClearSion(new Vector3(float.NaN, 0f, 0f)) with
        {
            MieG = 1.5f,
            PlanetRadiusM = 6_360_000f,
            AtmosphereRadiusM = 6_360_005f,
            SunIlluminance = new Vector3(-1f, float.NaN, 2f),
            RayleighScaleHeightM = -100f,
            MieScaleHeightM = float.NaN,
        };

        var sanitized = AtmospherePass.SanitizePreset(hostile);
        Assert.Equal(0.999f, sanitized.MieG);
        Assert.True(sanitized.AtmosphereRadiusM >= sanitized.PlanetRadiusM + 100f);
        Assert.Equal(new Vector3(0f, 0f, 2f), sanitized.SunIlluminance);
        Assert.Equal(0f, sanitized.RayleighScaleHeightM);
        Assert.Equal(0f, sanitized.MieScaleHeightM);
        Assert.Equal(Vector3.UnitY, sanitized.SunDir);

        var negMieG = AtmospherePass.SanitizePreset(hostile with { MieG = -2.0f });
        Assert.Equal(-0.999f, negMieG.MieG);

        var cfg = VolumetricBrickmapConfig.Default;
        var zeroOrigin = cfg.GetCascadeOriginSize(0, Vector3.Zero);
        var nanOrigin = cfg.GetCascadeOriginSize(0, new Vector3(float.NaN, 5f, float.PositiveInfinity));
        Assert.Equal(zeroOrigin, nanOrigin);
    }

    // ========================================================================
    // GPU Tests
    // ========================================================================

    [Fact]
    [Trait("Category", "Gpu")]
    public void VolumetricPass_HostileEmitterAlongsideValid_RendersFiniteRadiance_ZeroGbvErrors()
    {
        const uint w = 64;
        const uint h = 64;
        var camPos = new Vector3(0f, 0.5f, 4.0f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.25f, 200f);
        var viewProj = view * proj;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, bindless: bindless);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.3f, 0.7f, -0.6f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount);

        var emitters = new[]
        {
            VolumetricEmitterGpu.CreateBrazierFlame(Vector3.Zero, Vector3.UnitY, density: float.NaN),
            VolumetricEmitterGpu.CreateBrazierFlame(new Vector3(float.NaN, 0f, 0f), Vector3.UnitY, density: 2.0f),
            VolumetricEmitterGpu.CreateBrazierFlame(
                new Vector3(0f, -0.5f, 0f),
                new Vector3(0f, 1.5f, 0f),
                baseRadius: 0.55f,
                tipRadius: 0.35f,
                tempK: 1e9f,
                density: 1e9f,
                emissiveBoost: 12f),
        };

        var fp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var bytes);
        using var rb = CreateReadback(device.Device, bytes);

        var slot = frameRing.BeginFrame();
        var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

        atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
        pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
        pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
        cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
        cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
        pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);

        volumetricPass.RecordAsyncCompute(
            cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
            HeightFogParamsGpu.None, CloudParamsGpu.None, emitters,
            sunDir, sunIntensity: 18f, frameIndex: 0u, timeSeconds: 0.25f, cameraPos: camPos);
        volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);
        CopyTex2D(cmd, pbrPass.HdrColor, rb, fp);

        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        AssertNoDebugErrors(device);
        var pixels = ReadRgba16fAssertFinite(rb, fp, w, h);
        var center = AverageRegion(pixels, w, 24, 24, 40, 40);
        Assert.True(Luma(center) > 0.05f, $"Expected valid flame radiance despite hostile neighbor emitters, got {center}");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void PortalAperturePass_Resize_ExtentValidation_ErrorIntegrity_OverrideSky_And_NearCapClip()
    {
        const uint w1 = 64;
        const uint h1 = 64;
        const uint w2 = 96;
        const uint h2 = 96;
        const float nearPlane = 0.25f;

        using var device = FensalirDevice.CreateHeadless(w1, h1, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, bindless: bindless);
        using var pbr64 = new PbrMeshPass(device, bindless, w1, h1, frameCount: frameRing.FrameCount);
        using var pbr96 = new PbrMeshPass(device, bindless, w2, h2, frameCount: frameRing.FrameCount);
        using var portalPass = new PortalAperturePass(device, bindless, w1, h1, frameCount: frameRing.FrameCount);

        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.45f, -0.82f));
        using var baseAtmo = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var overrideAtmo = new AtmospherePass(device, bindless, AtmospherePreset.ClearDesert(sunDir), frameCount: frameRing.FrameCount);

        using var blockerMesh = CreateBoxMesh(
            device, bindless, "Verse1FrontBlocker",
            new Vector3(2.0f, 2.0f, 0.05f),
            new Vector3(0.95f, 0.95f, 0.05f),
            new Vector3(3.0f, 3.0f, 0.05f));

        var portal = new PortalQuad
        {
            Center = Vector3.Zero,
            Right = Vector3.UnitX,
            Up = Vector3.UnitY,
            HalfWidth = 2.0f,
            HalfHeight = 2.0f,
            VerseA = 0u,
            VerseB = 1u,
        };

        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1.0f, nearPlane, 100f);
        var camPos = new Vector3(0f, 0f, 0.10f); // straddling portal at z=0
        var view = Matrix4x4.CreateLookAt(camPos, new Vector3(0f, 0f, -5f), Vector3.UnitY);
        var viewProj = view * proj;
        Assert.True(Matrix4x4.Invert(viewProj, out var invViewProj));

        // 1. Mismatched PbrMeshPass dimensions throw InvalidOperationException naming Resize(...).
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            var exMask = Assert.Throws<InvalidOperationException>(() =>
                portalPass.RecordMaskAndResetDepth(cmd, slot.Index, pbr96, 0u, viewProj, camPos, nearPlane, [portal]));
            Assert.Contains("Resize", exMask.Message);

            var exSky = Assert.Throws<InvalidOperationException>(() =>
                portalPass.RecordVerseSky(cmd, slot.Index, pbr96, invViewProj, baseAtmo, sunDir));
            Assert.Contains("Resize", exSky.Message);

            // 2. > MaxPortals throws InvalidOperationException WITHOUT desyncing VerseIdTex state.
            var tooMany = new PortalQuad[PortalAperturePass.MaxPortals + 2];
            Array.Fill(tooMany, portal);
            var stateBefore = portalPass.GetVerseIdTex(slot.Index).State;
            Assert.Throws<InvalidOperationException>(() =>
                portalPass.RecordMaskAndResetDepth(cmd, slot.Index, pbr64, 0u, viewProj, camPos, nearPlane, tooMany));
            Assert.Equal(stateBefore, portalPass.GetVerseIdTex(slot.Index).State);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 3. Resize(96, 96) + RecordVerseSky with overrideAtmospheres + NearCapPs ClipPlane clipping active.
        portalPass.Resize((int)w2, (int)h2);
        Assert.Equal(w2, portalPass.Width);
        Assert.Equal(h2, portalPass.Height);

        var envs = new VerseEnvironmentGpu[PortalAperturePass.MaxVerses];
        Array.Fill(envs, VerseEnvironmentGpu.Default);

        var items = new List<PbrMeshPass.DrawItem>
        {
            // Placed at z = +0.02 (in front of portal plane z = 0, between camera/near plane and portal plane):
            // With NearCapPs preserving PortalSlot = 1, ClipPlane must clip this blocker in PBR!
            new(blockerMesh, Matrix4x4.CreateTranslation(0f, 0f, 0.02f), VerseMask: 1u << 1),
        };

        var hdrFp96 = GetPlacedFootprint(PbrMeshPass.HdrFormat, w2, h2, out var hdrBytes96);
        using var hdrRb96 = CreateReadback(device.Device, hdrBytes96);

        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            baseAtmo.RecordComputeIfDirty(cmd, slot.Index);
            overrideAtmo.RecordComputeIfDirty(cmd, slot.Index);

            envs[1] = VerseEnvironmentGpu.Default with
            {
                SkyViewSrv = overrideAtmo.GetSkyViewSrv(slot.Index).Index,
                TransmittanceSrv = overrideAtmo.GetTransmittanceSrv(slot.Index).Index,
            };

            pbr96.Record(cmd, slot.Index, viewProj, camPos, items, new Color4(0f, 0f, 0f, 1f), activeVerse: 0u, clearTargets: true);
            var visible = portalPass.RecordMaskAndResetDepth(cmd, slot.Index, pbr96, 0u, viewProj, camPos, nearPlane, [portal], envs);
            Assert.Equal([1u], visible);

            pbr96.Record(
                cmd, slot.Index, viewProj, camPos, items, new Color4(0f, 0f, 0f, 1f),
                activeVerse: 1u,
                verseIdSrv: portalPass.GetVerseIdSrv(slot.Index),
                portalBufferSrv: portalPass.GetPortalBufferSrv(slot.Index),
                clearTargets: false);

            portalPass.RecordVerseSky(
                cmd, slot.Index, pbr96, invViewProj, baseAtmo, sunDir,
                overrideAtmospheres: [overrideAtmo, null]);

            // Override LUTs must be restored to Common.
            Assert.Equal(ResourceStates.Common, overrideAtmo.GetSkyViewTex(slot.Index).State);
            Assert.Equal(ResourceStates.Common, overrideAtmo.GetTransmittanceTex(slot.Index).State);

            CopyTex2D(cmd, pbr96.HdrColor, hdrRb96, hdrFp96);
            portalPass.RestoreVerseIdToCommon(cmd, slot.Index);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 4. Resize again to 48x48 and verify RecordNestedMaskAndResetDepth dimension check too.
        portalPass.Resize(48, 48);
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            Assert.Throws<InvalidOperationException>(() =>
                portalPass.RecordNestedMaskAndResetDepth(cmd, slot.Index, pbr96, viewProj, camPos, [portal]));
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var pixels96 = ReadRgba16fAssertFinite(hdrRb96, hdrFp96, w2, h2);
        var center = AverageRegion(pixels96, w2, 40, 40, 56, 56);
        // Blocker at z=0.02 has yellow emissive (3,3,0.05) -> if clipped properly, center shows sky (blue/cyan < 2.0, not emissive yellow > 2.5).
        Assert.True(center.X < 2.0f && center.Y < 2.0f && Luma(center) > 0.01f,
            $"Expected clipped blocker and override sky at straddling center, got {center}");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void VolumetricResize_AtmosphereHostilePreset_And_FluidPausedReset_ZeroGbvErrors()
    {
        const uint w1 = 64;
        const uint h1 = 64;
        const uint w2 = 96;
        const uint h2 = 96;

        using var device = FensalirDevice.CreateHeadless(w1, h1, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, bindless: bindless);
        using var pbr1 = new PbrMeshPass(device, bindless, w1, h1, frameCount: frameRing.FrameCount);
        using var pbr2 = new PbrMeshPass(device, bindless, w2, h2, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.2f, 0.8f, -0.5f));
        using var atmo = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var vol = new VolumetricPass(device, bindless, w1, h1, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount);
        using var fluid = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Low, frameCount: frameRing.FrameCount);
        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);

        // 1. Hostile SetPreset clamped cleanly + baked with 0 GBV errors.
        atmo.SetPreset(AtmospherePreset.ClearSion(sunDir) with
        {
            MieG = 2.5f,
            AtmosphereRadiusM = 6_360_001f,
            SunIlluminance = new Vector3(-1f, float.NaN, 1f),
        });
        Assert.Equal(0.999f, atmo.Preset.MieG);
        Assert.True(atmo.Preset.AtmosphereRadiusM >= atmo.Preset.PlanetRadiusM + 100f);

        // 2. Resize VolumetricPass then call RecordResolve directly (before RecordAsyncCompute) -> must not read uninitialized targets.
        vol.Resize(w2, h2);
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbr2.UpdateFrameCamera(slot.Index, Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity, Vector3.Zero, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            atmo.RecordComputeIfDirty(cmd, slot.Index);
            pbr2.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearRenderTargetView(pbr2.HdrRtv, new Color4(0.1f, 0.2f, 0.3f, 1f));
            vol.RecordResolve(cmd, slot.Index, camSrv, pbr2);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 3. Fluid Reconfigure + Reset followed by paused RecordStep (simDt = 0f) clears FlowCacheTex.
        var camPos = new Vector3(2f, 6f, 16f);
        var inj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                new Vector3(2f, 6f, 2f),
                new Vector3(2f, 6f, 2f),
                radius: 0.75f,
                velDir: Vector3.UnitY,
                speed: 25f,
                soot: 4f,
                dust: 0f,
                temp: 4f,
                fuel: 2f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 210),
        };
        var fluidParams = SparseFluidParamsGpu.Default(1f / 60f, 0.1f);

        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            mgr.StepLifecycle(camPos, 0.001f, 1f / 60f, inj, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
            fluid.RecordStep(cmd, slot.Index, mgr, in fluidParams, inj);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        fluid.Reconfigure(SparseFluidQualityTier.Low);
        mgr.Reset();
        var pausedParams = SparseFluidParamsGpu.Default(0f, 0.2f);
        var flowFp = GetPlacedFootprint3D(
            Format.R16G16B16A16_Float,
            8u,
            SparseFluidConstants.FlowCacheDimX,
            SparseFluidConstants.FlowCacheDimY,
            SparseFluidConstants.FlowCacheDimZ,
            out var flowBytes);
        using var flowRb = CreateReadback(device.Device, flowBytes);

        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            mgr.StepLifecycle(camPos, 0.001f, 0f, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
            fluid.RecordStep(cmd, slot.Index, mgr, in pausedParams, ReadOnlySpan<SparseFluidInjectorGpu>.Empty);
            CopyTexture3DToReadback(cmd, fluid.FlowCacheTex, flowRb, flowFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var flowData = ReadRgba16f3D(
            flowRb, flowFp,
            (int)SparseFluidConstants.FlowCacheDimX,
            (int)SparseFluidConstants.FlowCacheDimY,
            (int)SparseFluidConstants.FlowCacheDimZ);
        foreach (var v in flowData)
        {
            Assert.True(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W));
            // FluidExportFlowCache writes ambient wind + gentle gust (up to ~0.35 m/s) and shockP == 0
            // when indirTex is cleared; verify the pre-reset high-velocity jet is gone and shockP is 0.
            Assert.InRange(v.X - pausedParams.AmbientWindX, -0.5f, 0.5f);
            Assert.InRange(v.Y - pausedParams.AmbientWindY, -0.5f, 0.5f);
            Assert.InRange(v.Z - pausedParams.AmbientWindZ, -0.5f, 0.5f);
            Assert.Equal(0f, v.W, 3);
        }
    }

    // ========================================================================
    // Helpers
    // ========================================================================

    private static bool IsFiniteVec3(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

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

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bpp = format == Format.R16G16B16A16_Float ? 8u : 4u;
        var rowPitch = ((width * bpp) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
    }

    private static PlacedSubresourceFootPrint GetPlacedFootprint3D(
        Format format,
        uint bytesPerPixel,
        uint width,
        uint height,
        uint depth,
        out ulong totalBytes)
    {
        var rowPitch = ((width * bytesPerPixel) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height * depth;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, depth, rowPitch),
        };
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes) =>
        device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static void CopyTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource tex,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint fp)
    {
        var prev = tex.State;
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(readback, fp), 0, 0, 0, new TextureCopyLocation(tex.Resource, 0), null);
        tex.Transition(cmd, prev);
    }

    private static void CopyTexture3DToReadback(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource tex,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint fp)
    {
        var prev = tex.State;
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(readback, fp), 0, 0, 0, new TextureCopyLocation(tex.Resource, 0), null);
        tex.Transition(cmd, prev);
    }

    private static Vector4[] ReadRgba16fAssertFinite(ID3D12Resource rb, PlacedSubresourceFootPrint fp, uint width, uint height)
    {
        var result = new Vector4[width * height];
        var mapped = rb.Map<byte>(0, (int)((ulong)fp.Footprint.RowPitch * height));
        try
        {
            for (var y = 0u; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(mapped.Slice((int)(y * fp.Footprint.RowPitch), (int)(width * 8)));
                for (var x = 0u; x < width; x++)
                {
                    var r = (float)row[(int)(x * 4 + 0)];
                    var g = (float)row[(int)(x * 4 + 1)];
                    var b = (float)row[(int)(x * 4 + 2)];
                    var a = (float)row[(int)(x * 4 + 3)];
                    Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) && float.IsFinite(a),
                        $"Non-finite RGBA16F pixel at ({x},{y}): ({r},{g},{b},{a})");
                    result[y * width + x] = new Vector4(r, g, b, a);
                }
            }
        }
        finally
        {
            rb.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
        }
        return result;
    }

    private static Vector4[] ReadRgba16f3D(ID3D12Resource rb, PlacedSubresourceFootPrint fp, int width, int height, int depth)
    {
        var result = new Vector4[width * height * depth];
        var sliceBytes = (int)(fp.Footprint.RowPitch * height);
        var mapped = rb.Map<byte>(0, sliceBytes * depth);
        try
        {
            for (var z = 0; z < depth; z++)
            {
                for (var y = 0; y < height; y++)
                {
                    var row = MemoryMarshal.Cast<byte, Half>(mapped.Slice(z * sliceBytes + y * (int)fp.Footprint.RowPitch, width * 8));
                    for (var x = 0; x < width; x++)
                    {
                        result[(z * height + y) * width + x] = new Vector4(
                            (float)row[x * 4 + 0],
                            (float)row[x * 4 + 1],
                            (float)row[x * 4 + 2],
                            (float)row[x * 4 + 3]);
                    }
                }
            }
        }
        finally
        {
            rb.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
        }
        return result;
    }

    private static Vector4 AverageRegion(Vector4[] pixels, uint width, uint x0, uint y0, uint x1, uint y1)
    {
        var sum = Vector4.Zero;
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                sum += pixels[y * width + x];
                count++;
            }
        }
        return count > 0 ? sum / count : Vector4.Zero;
    }

    private static float Luma(Vector4 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

    private static void AssertNoDebugErrors(FensalirDevice device)
    {
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 validation errors (GBV enabled), got {errors.Count}:\n{string.Join("\n", errors)}");
    }
}
