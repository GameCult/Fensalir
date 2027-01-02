using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class SaltyS2cVolumetricsHardeningTests
{
    // ========================================================================
    // CPU Tests
    // ========================================================================

    [Fact]
    [Trait("Category", "Cpu")]
    public void SparseFluidBrickManager_ObbMoveAndDespawn_MarksVacatedBricksSolidDirty()
    {
        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var camPos = new Vector3(2f, 6f, 16f);
        const float pixelAngle = 0.001f;
        const float dt = 1f / 60f;

        var injPos = new Vector3(2f, 6f, 2f);
        var inj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                injPos,
                injPos,
                radius: 0.75f,
                velDir: Vector3.UnitY,
                speed: 1f,
                soot: 4f,
                dust: 0f,
                temp: 0f,
                fuel: 0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 180),
        };

        // 1. Place OBB at brick A (2, 6, 2)
        var obbAtA = new[]
        {
            RigidDebrisObbColliderGpu.Create(
                new Vector3(2f, 6f, 2f),
                new Vector3(0.5f, 0.5f, 0.5f),
                Quaternion.Identity,
                new Vector3(4f, 0f, 0f),
                flags: 0u),
        };
        mgr.StepLifecycle(camPos, pixelAngle, dt, inj, ReadOnlySpan<SparseFluidActivityGpu>.Empty, obbAtA);
        Assert.True(mgr.TryGetSlot(0,
            (int)MathF.Floor((injPos.X - SparseFluidConstants.WorldOrigin.X) / SparseFluidConstants.BrickSizes[0]),
            (int)MathF.Floor((injPos.Y - SparseFluidConstants.WorldOrigin.Y) / SparseFluidConstants.BrickSizes[0]),
            (int)MathF.Floor((injPos.Z - SparseFluidConstants.WorldOrigin.Z) / SparseFluidConstants.BrickSizes[0]),
            out var slotA));
        Assert.Contains((uint)slotA, mgr.DirtySolidBrickIds.ToArray());

        // 2. Move OBB to B (far away) WITHOUT invalidatedZones -> vacated brick A must still be marked solidDirty!
        var obbAtB = new[]
        {
            RigidDebrisObbColliderGpu.Create(
                new Vector3(500f, 6f, 500f),
                new Vector3(0.5f, 0.5f, 0.5f),
                Quaternion.Identity,
                Vector3.Zero,
                flags: 0u),
        };
        mgr.StepLifecycle(camPos, pixelAngle, dt, inj, ReadOnlySpan<SparseFluidActivityGpu>.Empty, obbAtB);
        Assert.Contains((uint)slotA, mgr.DirtySolidBrickIds.ToArray());

        // 3. Step again with OBB still at B -> brick A is no longer dirty
        mgr.StepLifecycle(camPos, pixelAngle, dt, inj, ReadOnlySpan<SparseFluidActivityGpu>.Empty, obbAtB);
        Assert.DoesNotContain((uint)slotA, mgr.DirtySolidBrickIds.ToArray());

        // 4. Despawn test: place OBB back at A, then pass empty movingSolids -> vacated brick A marked solidDirty!
        mgr.StepLifecycle(camPos, pixelAngle, dt, inj, ReadOnlySpan<SparseFluidActivityGpu>.Empty, obbAtA);
        Assert.Contains((uint)slotA, mgr.DirtySolidBrickIds.ToArray());

        mgr.StepLifecycle(camPos, pixelAngle, dt, inj, ReadOnlySpan<SparseFluidActivityGpu>.Empty, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty);
        Assert.Contains((uint)slotA, mgr.DirtySolidBrickIds.ToArray());

        mgr.StepLifecycle(camPos, pixelAngle, dt, inj, ReadOnlySpan<SparseFluidActivityGpu>.Empty, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty);
        Assert.DoesNotContain((uint)slotA, mgr.DirtySolidBrickIds.ToArray());
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void SparseFluidBrickManager_StaleActivityReadback_IgnoredOnRecycledSlotViaSlotGeneration()
    {
        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var camPos = new Vector3(2f, 6f, 16f);
        const float pixelAngle = 0.001f;
        const float dt = 1f / 60f;

        var injPos = new Vector3(2f, 6f, 2f);
        var inj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                injPos,
                injPos,
                radius: 0.4f,
                velDir: Vector3.UnitY,
                speed: 1f,
                soot: 4f,
                dust: 0f,
                temp: 0f,
                fuel: 0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 180),
        };

        // Step 1: Allocate brick A at (2, 6, 2) -> get its slot & snapshot slot generations.
        mgr.StepLifecycle(camPos, pixelAngle, dt, inj, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
        Assert.Equal(1, mgr.ActiveBrickCount);
        var slotA = (ushort)mgr.ActiveBrickIds[0];
        var staleGens = mgr.SlotGenerations.ToArray();

        // Evict brick A by shifting the toroidal window far away, then bring camera back & reallocate into same slot.
        mgr.StepLifecycle(new Vector3(800f, 6f, 800f), pixelAngle, dt, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
        Assert.Equal(0, mgr.ActiveBrickCount);

        mgr.StepLifecycle(camPos, pixelAngle, dt, inj, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
        Assert.Equal(1, mgr.ActiveBrickCount);
        var slotB = (ushort)mgr.ActiveBrickIds[0];
        Assert.Equal(slotA, slotB);
        Assert.NotEqual(staleGens[slotB], mgr.SlotGenerations[slotB]);

        // Craft stale activity for slotA requesting 6-neighbor border expansion -> MUST be ignored when staleGens is passed!
        var staleAct = new SparseFluidActivityGpu[mgr.Capacity];
        staleAct[slotA] = new SparseFluidActivityGpu
        {
            PackedMaxDensityTemp = 0x3C003C00u,
            BorderExpandMaskAndFlags = SparseFluidConstants.ActivityNonEmpty | 0x3Fu,
        };

        mgr.StepLifecycle(camPos, pixelAngle, dt, inj, staleAct, activitySlotGens: staleGens);
        Assert.Equal(1, mgr.ActiveBrickCount);

        // Also verify stale empty eviction cannot evict recycled brick B past grace/evict thresholds.
        staleAct[slotA] = new SparseFluidActivityGpu
        {
            PackedMaxDensityTemp = 0u,
            BorderExpandMaskAndFlags = 0u,
        };
        for (var i = 0; i < SparseFluidConstants.EmptyEvictFrames + 4; i++)
        {
            mgr.StepLifecycle(camPos, pixelAngle, 0.2f, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, staleAct, activitySlotGens: staleGens);
        }
        Assert.Equal(1, mgr.ActiveBrickCount);

        // Fresh generation MUST honor expansion when active.
        var freshGens = mgr.SlotGenerations.ToArray();
        staleAct[slotB] = new SparseFluidActivityGpu
        {
            PackedMaxDensityTemp = 0x3C003C00u,
            BorderExpandMaskAndFlags = SparseFluidConstants.ActivityNonEmpty | 0x3Fu,
        };
        mgr.StepLifecycle(camPos, pixelAngle, dt, inj, staleAct, activitySlotGens: freshGens);
        Assert.True(mgr.ActiveBrickCount > 1, $"Expected fresh activity expansion to allocate neighbors, got {mgr.ActiveBrickCount}.");
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void SparseFluidBrickManager_Reconfigure_PreservesMonotonicSlotGeneration()
    {
        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var camPos = new Vector3(2f, 6f, 16f);
        const float pixelAngle = 0.001f;
        const float dt = 1f / 60f;
        var injPos = new Vector3(2f, 6f, 2f);
        var inj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                injPos,
                injPos,
                radius: 0.4f,
                velDir: Vector3.UnitY,
                speed: 1f,
                soot: 4f,
                dust: 0f,
                temp: 0f,
                fuel: 0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 180),
        };

        var maxObservedGen = 0u;
        for (var cycle = 0; cycle < 8; cycle++)
        {
            mgr.StepLifecycle(camPos, pixelAngle, dt, inj, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
            Assert.True(mgr.ActiveBrickCount > 0);
            var slot = (int)mgr.ActiveBrickIds[0];
            maxObservedGen = Math.Max(maxObservedGen, mgr.SlotGenerations[slot]);

            mgr.StepLifecycle(
                new Vector3(800f, 6f, 800f),
                pixelAngle,
                dt,
                ReadOnlySpan<SparseFluidInjectorGpu>.Empty,
                ReadOnlySpan<SparseFluidActivityGpu>.Empty);
            Assert.Equal(0, mgr.ActiveBrickCount);
            maxObservedGen = Math.Max(maxObservedGen, mgr.SlotGenerations[slot]);
        }

        mgr.Reconfigure(SparseFluidQualityTier.Medium);
        Assert.True(mgr.Capacity > 0);
        for (var i = 0; i < mgr.Capacity; i++)
        {
            Assert.True(
                mgr.SlotGenerations[i] > maxObservedGen,
                $"Expected Reconfigure() slotGeneration[{i}]={mgr.SlotGenerations[i]} > oldEvictedGen={maxObservedGen}.");
        }
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void AtmosphereAndVolumetric_SlotIndexingContracts_AndSignatures()
    {
        var atmoType = typeof(AtmospherePass);
        Assert.NotNull(atmoType.GetMethod(nameof(AtmospherePass.GetTransmittanceTex), [typeof(int)]));
        Assert.NotNull(atmoType.GetMethod(nameof(AtmospherePass.GetMultiScatteringTex), [typeof(int)]));
        Assert.NotNull(atmoType.GetMethod(nameof(AtmospherePass.GetSkyViewTex), [typeof(int)]));
        Assert.NotNull(atmoType.GetMethod(nameof(AtmospherePass.GetTransmittanceSrv), [typeof(int)]));
        Assert.NotNull(atmoType.GetMethod(nameof(AtmospherePass.GetMultiScatteringSrv), [typeof(int)]));
        Assert.NotNull(atmoType.GetMethod(nameof(AtmospherePass.GetSkyViewSrv), [typeof(int)]));
        Assert.NotNull(atmoType.GetMethod(nameof(AtmospherePass.GetParams), [typeof(int)]));
        Assert.NotNull(atmoType.GetMethod(nameof(AtmospherePass.IsSlotDirty), [typeof(int)]));

        var recordDirty = atmoType.GetMethod(nameof(AtmospherePass.RecordComputeIfDirty));
        Assert.NotNull(recordDirty);
        var dirtyParams = recordDirty!.GetParameters();
        Assert.Equal(2, dirtyParams.Length);
        Assert.True(dirtyParams[1].HasDefaultValue);
        Assert.Equal(0, dirtyParams[1].DefaultValue);

        var volType = typeof(VolumetricPass);
        Assert.NotNull(volType.GetMethod(nameof(VolumetricPass.Resize), [typeof(uint), typeof(uint)]));
        Assert.NotNull(volType.GetProperty(nameof(VolumetricPass.HasMarchHistory)));
        Assert.NotNull(volType.GetMethod(nameof(VolumetricPass.GetIndirectionGrid), [typeof(int)]));
        Assert.NotNull(volType.GetMethod(nameof(VolumetricPass.GetIndirectionGrid), [typeof(int), typeof(int)]));
        Assert.NotNull(volType.GetMethod(nameof(VolumetricPass.GetCoarseDensityTex), [typeof(int)]));
        Assert.NotNull(volType.GetMethod(nameof(VolumetricPass.GetCoarseColorTex), [typeof(int)]));
        Assert.NotNull(volType.GetMethod(nameof(VolumetricPass.GetBrickAllocCounter), [typeof(int)]));

        var skyRecord = typeof(SkyPass).GetMethod(nameof(SkyPass.Record));
        Assert.NotNull(skyRecord);
        var skyParams = skyRecord!.GetParameters();
        var skySlotParam = skyParams.LastOrDefault();
        Assert.NotNull(skySlotParam);
        Assert.Equal("frameSlotIndex", skySlotParam!.Name);
        Assert.Equal(typeof(int), skySlotParam.ParameterType);
        Assert.True(skySlotParam.HasDefaultValue);
        Assert.Equal(0, skySlotParam.DefaultValue);

        var fluidType = typeof(SparseFluidPass);
        Assert.NotNull(fluidType.GetMethod(nameof(SparseFluidPass.GetActivitySlotGenerations), [typeof(int)]));
        var consumeMethods = fluidType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name == nameof(SparseFluidPass.TryConsumeActivity))
            .ToArray();
        Assert.Equal(2, consumeMethods.Length);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void Dxc_Compiles_SaltyS2cShaders_Sm66_ZeroWarnings()
    {
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
        var compiler = new DxcShaderCompiler();

        (string File, string Entry, string Profile, string[]? Defines)[] targets =
        [
            ("AtmosphereLutBake.cs.hlsl", "BakeTransmittance", DxcShaderCompiler.DefaultComputeProfile, null),
            ("AtmosphereLutBake.cs.hlsl", "BakeMultiScattering", DxcShaderCompiler.DefaultComputeProfile, null),
            ("AtmosphereLutBake.cs.hlsl", "BakeSkyView", DxcShaderCompiler.DefaultComputeProfile, null),
            ("VolumetricMarch.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, ["VOL_ENABLE_BRICKS=0"]),
            ("VolumetricMarch.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, ["VOL_ENABLE_BRICKS=1"]),
            ("VolumetricTemporal.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
            ("VolumetricResolve.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, ["VOL_ENABLE_BRICKS=0"]),
            ("VolumetricResolve.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, ["VOL_ENABLE_BRICKS=1"]),
            ("VolumetricFluidMarch.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
            ("FluidSolidVoxelize.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
            ("FluidProject.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
            ("FluidInject.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
            ("SkyAtmosphere.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("VerseSky.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
        ];

        foreach (var (file, entry, profile, defines) in targets)
        {
            var path = Path.Combine(shaderDir, file);
            var source = File.ReadAllText(path);
            var dxil = compiler.CompileSource(source, path, entry, profile, shaderDir, defines: defines);
            Assert.False(dxil.IsEmpty, $"{file}:{entry} ({profile}) produced empty DXIL");
            if (file == "VolumetricResolve.cs.hlsl" && defines is ["VOL_ENABLE_BRICKS=1"])
            {
                Assert.True(
                    dxil.Length < 52_000,
                    $"Expected VolumetricResolve (VOL_ENABLE_BRICKS=1) DXIL < 52000 bytes (single brick segment loop), got {dxil.Length} bytes.");
            }
        }
    }

    // ========================================================================
    // GPU Tests
    // ========================================================================

    [Fact]
    [Trait("Category", "Gpu")]
    public void VolumetricPass_Resize_PreservesPsos_ResetsHistory_ZeroGbvErrors()
    {
        const uint w1 = 128;
        const uint h1 = 128;
        const uint w2 = 256;
        const uint h2 = 192;

        using var device = FensalirDevice.CreateHeadless(w2, h2, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, FrameRing.DefaultFrameCount, FrameRing.DefaultUploadBytesPerFrame, bindless);
        using var pbrPass1 = new PbrMeshPass(device, bindless, w1, h1, frameCount: frameRing.FrameCount);
        using var pbrPass2 = new PbrMeshPass(device, bindless, w2, h2, frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w1, h1, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount);

        var camPos = new Vector3(0f, 3f, 16f);
        var view = Matrix4x4.CreateLookAt(camPos, new Vector3(0f, 3f, 0f), Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, 0.25f, 200f);
        var viewProj = view * proj;
        Assert.True(Matrix4x4.Invert(viewProj, out var invViewProj));

        var emitters = new[]
        {
            VolumetricEmitterGpu.CreateFireball(new Vector3(0f, 3f, 2f), radius: 1.6f, tempK: 2600f, density: 2.0f, emissiveBoost: 6.0f),
        };
        var clouds = CloudParamsGpu.Cumulus();

        Assert.False(volumetricPass.HasMarchHistory);
        for (var f = 0; f < 2; f++)
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass1.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            pbrPass1.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass1.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass1.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass1.HdrRtv, new Color4(0f, 0f, 0f, 1f));
            skyPass.Record(cmd, pbrPass1, invViewProj, atmospherePass, sunDir, frameSlotIndex: slot.Index);

            pbrPass1.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass1.DepthSrv, atmospherePass,
                HeightFogParamsGpu.FromValleyFog(), clouds, emitters,
                sunDir, sunIntensity: 18f, frameIndex: (uint)f, timeSeconds: 0.2f * (f + 1), cameraPos: camPos);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass1);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        Assert.True(volumetricPass.HasMarchHistory);

        // Resize viewport targets without recreating PSOs or 3D cloud noise.
        volumetricPass.Resize(w2, h2);
        Assert.False(volumetricPass.HasMarchHistory);
        Assert.Equal(w2, volumetricPass.ViewportWidth);
        Assert.Equal(h2, volumetricPass.ViewportHeight);
        Assert.Equal(w2 / 2u, volumetricPass.MarchWidth);
        Assert.Equal(h2 / 2u, volumetricPass.MarchHeight);

        var fp2 = GetPlacedFootprint(PbrMeshPass.HdrFormat, w2, h2, out var bytes2);
        using var rbResized = CreateReadback(device.Device, bytes2);

        var proj2 = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)w2 / h2, 0.25f, 200f);
        var viewProj2 = view * proj2;
        Assert.True(Matrix4x4.Invert(viewProj2, out var invViewProj2));

        for (var f = 0; f < 3; f++)
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass2.UpdateFrameCamera(slot.Index, viewProj2, viewProj2, viewProj2, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            pbrPass2.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass2.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass2.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass2.HdrRtv, new Color4(0f, 0f, 0f, 1f));
            skyPass.Record(cmd, pbrPass2, invViewProj2, atmospherePass, sunDir, frameSlotIndex: slot.Index);

            pbrPass2.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass2.DepthSrv, atmospherePass,
                HeightFogParamsGpu.FromValleyFog(), clouds, emitters,
                sunDir, sunIntensity: 18f, frameIndex: (uint)(f + 2), timeSeconds: 0.6f + 0.1f * f, cameraPos: camPos);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass2);

            if (f == 2)
            {
                CopyTex2D(cmd, pbrPass2.HdrColor, rbResized, fp2);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        Assert.True(volumetricPass.HasMarchHistory);

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var pixels = ReadRgba16fAssertFinite(rbResized, fp2, w2, h2);
        var center = AverageRegion(pixels, w2, w2 / 2 - 8, h2 / 2 - 8, w2 / 2 + 8, h2 / 2 + 8);
        Assert.True(Luma(center) > 0.1f, $"Expected finite non-zero post-resize HDR radiance, got {center}");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void AtmospherePass_OrbitalObserver_BakeSkyView_ProducesFiniteNonZeroRadiance()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);

        var sunDir = Vector3.Normalize(new Vector3(0.55f, 0.72f, -0.42f));
        // 200 km orbital altitude > 100 km atmosphere thickness (AtmosphereRadiusM - PlanetRadiusM)
        var orbitalPreset = AtmospherePreset.ClearSion(sunDir) with { ObserverAltM = 200_000f };
        using var atmospherePass = new AtmospherePass(device, bindless, orbitalPreset, frameCount: frameRing.FrameCount);

        var sFootprint = GetPlacedFootprint(AtmospherePass.LutFormat, AtmospherePass.SkyViewWidth, AtmospherePass.SkyViewHeight, out var sBytes);
        using var sReadback = CreateReadback(device.Device, sBytes);

        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            Assert.True(atmospherePass.RecordComputeIfDirty(cmd, slot.Index));
            CopyTex2D(cmd, atmospherePass.GetSkyViewTex(slot.Index), sReadback, sFootprint);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var pixels = ReadRgba16fAssertFinite(sReadback, sFootprint, AtmospherePass.SkyViewWidth, AtmospherePass.SkyViewHeight);

        var nonZeroLimb = 0;
        var maxRadiance = 0f;
        foreach (var p in pixels)
        {
            Assert.True(p.X >= 0f && p.Y >= 0f && p.Z >= 0f, $"Negative radiance in orbital SkyView: {p}");
            var m = MathF.Max(p.X, MathF.Max(p.Y, p.Z));
            if (m > 1e-4f)
            {
                nonZeroLimb++;
            }
            maxRadiance = MathF.Max(maxRadiance, m);
        }

        Assert.True(nonZeroLimb > 100, $"Expected >100 non-zero limb/planet texels in orbital SkyView, got {nonZeroLimb}");
        Assert.True(maxRadiance > 0.01f && maxRadiance <= 65504f, $"Unexpected orbital maxRadiance={maxRadiance}");

        // Zenith row (y = 0 -> looking away from planet into deep space) must be 0.
        var zenithMax = 0f;
        for (var x = 0; x < (int)AtmospherePass.SkyViewWidth; x++)
        {
            var p = pixels[x];
            zenithMax = MathF.Max(zenithMax, MathF.Max(p.X, MathF.Max(p.Y, p.Z)));
        }
        Assert.True(zenithMax < 1e-5f, $"Expected orbital deep-space zenith to be 0, got {zenithMax}");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void SparseFluid_GhostWallCleared_ProjectSolidAlphaOne_And_LodOverlapNoDoubleCount()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var fluidPass = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Low, frameRing.FrameCount);

        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var actScratch = new SparseFluidActivityGpu[mgr.Capacity];
        var camPos = new Vector3(2f, 6f, 16f);
        const float pixelAngle = 0.001f;
        const float dt = 1f / 60f;

        var inj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                new Vector3(2f, 6f, 2f),
                new Vector3(2f, 6f, 2f),
                radius: 1.5f,
                velDir: Vector3.UnitY,
                speed: 2f,
                soot: 2f,
                dust: 0f,
                temp: 0f,
                fuel: 0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 180),
        };

        var budget = fluidPass.CurrentBudget;
        var rgbaFp = GetPlacedFootprint3D(Format.R16G16B16A16_Float, 8, (uint)budget.AtlasTexelX, (uint)budget.AtlasTexelY, (uint)budget.AtlasTexelZ, out var rgbaBytes);
        var rgFp = GetPlacedFootprint3D(Format.R16G16_Float, 4, (uint)budget.AtlasTexelX, (uint)budget.AtlasTexelY, (uint)budget.AtlasTexelZ, out var rgBytes);

        using var rbVelBefore = CreateReadback(device.Device, rgbaBytes);
        using var rbDivBefore = CreateReadback(device.Device, rgBytes);
        using var rbVelAfter = CreateReadback(device.Device, rgbaBytes);
        using var rbDivAfter = CreateReadback(device.Device, rgBytes);

        var obbCenter = new Vector3(2f, 6f, 2f);
        var obbAtA = new[]
        {
            RigidDebrisObbColliderGpu.Create(obbCenter, new Vector3(0.6f, 0.6f, 0.6f), Quaternion.Identity, new Vector3(5f, 0f, 0f), flags: 0u),
        };

        // Frame 1: OBB present -> solid cells must have divSolid.g >= 63.5 AND FluidProject preserves vel.a == 1.0f!
        {
            var slot = frameRing.BeginFrame();
            mgr.StepLifecycle(camPos, pixelAngle, dt, inj, ReadOnlySpan<SparseFluidActivityGpu>.Empty, obbAtA);
            var fp = SparseFluidParamsGpu.Default(dt, dt);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in fp, inj, obbAtA);
            CopyTexture3DToReadback(cmd, fluidPass.VelocityAtlas, rbVelBefore, rgbaFp);
            CopyTexture3DToReadback(cmd, fluidPass.DivSolidAtlas, rbDivBefore, rgFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Frame 2: Despawn OBB WITHOUT invalidatedZones -> prevSolidBounds auto-marks vacated brick dirty and clears ghost solid!
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            mgr.StepLifecycle(camPos, pixelAngle, 1e-4f, ReadOnlySpan<SparseFluidInjectorGpu>.Empty,
                hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty,
                ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty);
            var fp = SparseFluidParamsGpu.Default(1e-4f, dt + 1e-4f);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in fp, ReadOnlySpan<SparseFluidInjectorGpu>.Empty);
            CopyTexture3DToReadback(cmd, fluidPass.VelocityAtlas, rbVelAfter, rgbaFp);
            CopyTexture3DToReadback(cmd, fluidPass.DivSolidAtlas, rbDivAfter, rgFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var velBefore = ReadRgba16f3D(rbVelBefore, rgbaFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);
        var divBefore = ReadRg16f3D(rbDivBefore, rgFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);
        var velAfter = ReadRgba16f3D(rbVelAfter, rgbaFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);
        var divAfter = ReadRg16f3D(rbDivAfter, rgFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);

        var checkedCells = 0;
        foreach (var s in mgr.ActiveBrickIds)
        {
            var meta = mgr.BrickMetas[(int)s];
            var dx = meta.VoxelSize;
            var origin = new Vector3(meta.WorldOriginX, meta.WorldOriginY, meta.WorldOriginZ);
            for (var lz = 0; lz < 16; lz++)
            {
                for (var ly = 0; ly < 16; ly++)
                {
                    for (var lx = 0; lx < 16; lx++)
                    {
                        var wp = origin + new Vector3(lx + 0.5f, ly + 0.5f, lz + 0.5f) * dx;
                        if (MathF.Abs(wp.X - obbCenter.X) <= 0.4f &&
                            MathF.Abs(wp.Y - obbCenter.Y) <= 0.4f &&
                            MathF.Abs(wp.Z - obbCenter.Z) <= 0.4f)
                        {
                            var tx = (int)meta.AtlasX + 1 + lx;
                            var ty = (int)meta.AtlasY + 1 + ly;
                            var tz = (int)meta.AtlasZ + 1 + lz;
                            var idx = (tz * budget.AtlasTexelY + ty) * budget.AtlasTexelX + tx;

                            Assert.True(divBefore[idx].Y >= 63.5f, "Expected solid bit before despawn.");
                            Assert.True(MathF.Abs(velBefore[idx].W - 1.0f) < 0.02f, $"Expected FluidProject solid vel.a == 1.0f, got {velBefore[idx].W}");
                            Assert.True(velBefore[idx].X > 1.0f, $"Expected wallVel.x > 1.0, got {velBefore[idx]}");

                            Assert.True(divAfter[idx].Y < 1.0f, $"Expected ghost solid cleared after OBB despawn, got {divAfter[idx].Y}");
                            Assert.True(MathF.Abs(velAfter[idx].X) < 0.25f && MathF.Abs(velAfter[idx].W) < 0.02f,
                                $"Expected ghost wall velocity & solid marker cleared, got {velAfter[idx]}");
                            checkedCells++;
                        }
                    }
                }
            }
        }
        Assert.True(checkedCells > 0);

        // Part B: Overlapping LOD0 + LOD1 smoke in same macro cell must NOT double-count density.
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Full, frameCount: frameRing.FrameCount);

        var renderCam = new Vector3(0f, 4f, 16f);
        var view = Matrix4x4.CreateLookAt(renderCam, new Vector3(0f, 4f, 0f), Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, 0.25f, 200f);
        var viewProj = view * proj;
        Assert.True(Matrix4x4.Invert(viewProj, out var invViewProj));

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var rbSingle = CreateReadback(device.Device, hdrBytes);
        using var rbOverlap = CreateReadback(device.Device, hdrBytes);

        var smokeCenter = new Vector3(0f, 4f, 2f);
        var singleLodInj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere, smokeCenter, smokeCenter,
                radius: 2.0f, velDir: Vector3.UnitY, speed: 0f, soot: 4.5f, dust: 0f, temp: 0f, fuel: 0f,
                dustTint: Vector3.One, minLod: 0, maxLod: 0, priority: 180),
        };
        var overlapLodInj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere, smokeCenter, smokeCenter,
                radius: 2.0f, velDir: Vector3.UnitY, speed: 0f, soot: 4.5f, dust: 0f, temp: 0f, fuel: 0f,
                dustTint: Vector3.One, minLod: 0, maxLod: 0, priority: 180),
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere, smokeCenter, smokeCenter,
                radius: 2.0f, velDir: Vector3.UnitY, speed: 0f, soot: 4.5f, dust: 0f, temp: 0f, fuel: 0f,
                dustTint: Vector3.One, minLod: 1, maxLod: 1, priority: 180),
        };

        void RunSmoke(SparseFluidInjectorGpu[] injs, ID3D12Resource rb)
        {
            mgr.Reset();
            volumetricPass.ResetHistory();
            for (var f = 0; f < 3; f++)
            {
                var slot = frameRing.BeginFrame();
                var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
                mgr.StepLifecycle(renderCam, 0.008f, dt, injs, hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty);
                var fp = SparseFluidParamsGpu.Default(dt, (f + 1) * dt);
                var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, renderCam, Vector2.Zero, Vector2.Zero);
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

                atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
                fluidPass.RecordStep(cmd, slot.Index, mgr, in fp, injs);

                if (f == 2)
                {
                    pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
                    pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                    cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
                    cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
                    skyPass.Record(cmd, pbrPass, invViewProj, atmospherePass, sunDir, sunIntensity: 18f, skyExposure: 1.4f, frameSlotIndex: slot.Index);

                    pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
                    volumetricPass.RecordAsyncCompute(
                        cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                        HeightFogParamsGpu.None, CloudParamsGpu.None, [],
                        sunDir, sunIntensity: 18f, frameIndex: (uint)f, timeSeconds: 0.1f, cameraPos: renderCam, fluidPass: fluidPass);
                    volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);
                    CopyTex2D(cmd, pbrPass.HdrColor, rb, hdrFp);
                }

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
            }
        }

        RunSmoke(singleLodInj, rbSingle);
        RunSmoke(overlapLodInj, rbOverlap);

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var singlePx = ReadRgba16fAssertFinite(rbSingle, hdrFp, w, h);
        var overlapPx = ReadRgba16fAssertFinite(rbOverlap, hdrFp, w, h);
        var singleLuma = Luma(AverageRegion(singlePx, w, 58, 58, 70, 70));
        var overlapLuma = Luma(AverageRegion(overlapPx, w, 58, 58, 70, 70));
        Assert.True(
            MathF.Abs(overlapLuma - singleLuma) <= singleLuma * 0.20f + 0.03f,
            $"Expected overlapping LOD0+LOD1 smoke to match single-LOD density (no double-count): single={singleLuma:F4}, overlap={overlapLuma:F4}");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void VolumetricPass_HalfMode_FluidInFrontOfBrickmap_OccludesRearFire()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount);
        using var fluidPass = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Low, frameRing.FrameCount);

        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var actScratch = new SparseFluidActivityGpu[mgr.Capacity];

        var camPos = new Vector3(0f, 4f, 16f);
        var view = Matrix4x4.CreateLookAt(camPos, new Vector3(0f, 4f, 0f), Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, 0.25f, 200f);
        var viewProj = view * proj;
        const float dt = 1f / 60f;
        var brickCfg = new VolumetricBrickmapConfig(new Vector3(-16f, -2f, -16f), 1.0f);

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var rbRearFireUnocc = CreateReadback(device.Device, hdrBytes);
        using var rbFrontSmokeOverRearFire = CreateReadback(device.Device, hdrBytes);
        using var rbFrontFireOverBackSmoke = CreateReadback(device.Device, hdrBytes);

        var rearFire = new[]
        {
            VolumetricEmitterGpu.CreateFireball(new Vector3(0f, 4f, -2f), radius: 1.6f, tempK: 2800f, density: 2.2f, emissiveBoost: 8.0f),
        };
        var frontFire = new[]
        {
            VolumetricEmitterGpu.CreateFireball(new Vector3(0f, 4f, 6f), radius: 1.5f, tempK: 2800f, density: 2.2f, emissiveBoost: 8.0f),
        };
        var frontSmoke = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere, new Vector3(0f, 4f, 6f), new Vector3(0f, 4f, 6f),
                radius: 2.2f, velDir: Vector3.UnitY, speed: 1.0f, soot: 18.0f, dust: 0f, temp: 0f, fuel: 0f,
                dustTint: Vector3.One, minLod: 0, maxLod: 0, priority: 180),
        };
        var backSmoke = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere, new Vector3(0f, 4f, -2f), new Vector3(0f, 4f, -2f),
                radius: 2.2f, velDir: Vector3.UnitY, speed: 1.0f, soot: 16.0f, dust: 0f, temp: 0f, fuel: 0f,
                dustTint: Vector3.One, minLod: 0, maxLod: 0, priority: 180),
        };

        // 1. Rear fire only (no fluid)
        volumetricPass.ResetHistory();
        {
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
                HeightFogParamsGpu.None, CloudParamsGpu.None, rearFire,
                sunDir, sunIntensity: 18f, brickmapConfig: brickCfg, frameIndex: 0u, timeSeconds: 0.5f, cameraPos: camPos, fluidPass: null);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);
            CopyTex2D(cmd, pbrPass.HdrColor, rbRearFireUnocc, hdrFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 2. Front dense fluid smoke over rear analytic fire (Half mode!)
        void RunFluidAndFire(SparseFluidInjectorGpu[] fluidInjs, VolumetricEmitterGpu[] emitters, ID3D12Resource rb)
        {
            mgr.Reset();
            volumetricPass.ResetHistory();
            for (var f = 0; f < 5; f++)
            {
                var slot = frameRing.BeginFrame();
                var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
                mgr.StepLifecycle(camPos, 0.008f, dt, fluidInjs, hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty);
                var fp = SparseFluidParamsGpu.Default(dt, (f + 1) * dt);
                var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                fluidPass.RecordStep(cmd, slot.Index, mgr, in fp, fluidInjs);
                if (f == 4)
                {
                    pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
                    pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                    cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
                    cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
                    pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
                    volumetricPass.RecordAsyncCompute(
                        cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                        HeightFogParamsGpu.None, CloudParamsGpu.None, emitters,
                        sunDir, sunIntensity: 18f, brickmapConfig: brickCfg, frameIndex: (uint)f, timeSeconds: 0.5f, cameraPos: camPos, fluidPass: fluidPass);
                    volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);
                    CopyTex2D(cmd, pbrPass.HdrColor, rb, hdrFp);
                }
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
            }
        }

        RunFluidAndFire(frontSmoke, rearFire, rbFrontSmokeOverRearFire);
        RunFluidAndFire(backSmoke, frontFire, rbFrontFireOverBackSmoke);

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var rearUnoccPx = ReadRgba16fAssertFinite(rbRearFireUnocc, hdrFp, w, h);
        var frontSmokeRearFirePx = ReadRgba16fAssertFinite(rbFrontSmokeOverRearFire, hdrFp, w, h);
        var frontFireBackSmokePx = ReadRgba16fAssertFinite(rbFrontFireOverBackSmoke, hdrFp, w, h);

        var rearUnoccLuma = Luma(AverageRegion(rearUnoccPx, w, 58, 58, 70, 70));
        var frontSmokeRearFireLuma = Luma(AverageRegion(frontSmokeRearFirePx, w, 58, 58, 70, 70));
        var frontFireBackSmokeLuma = Luma(AverageRegion(frontFireBackSmokePx, w, 58, 58, 70, 70));

        Assert.True(rearUnoccLuma > 0.3f, $"Expected bright unoccluded rear fire in Half mode, got {rearUnoccLuma:F4}");
        Assert.True(
            frontSmokeRearFireLuma < rearUnoccLuma * 0.45f,
            $"Expected Half-mode front smoke to occlude rear fire: occluded={frontSmokeRearFireLuma:F4} vs unoccluded={rearUnoccLuma:F4}");
        Assert.True(
            frontFireBackSmokeLuma > frontSmokeRearFireLuma * 2.0f,
            $"Expected Half-mode front fire over back smoke ({frontFireBackSmokeLuma:F4}) >> front smoke over rear fire ({frontSmokeRearFireLuma:F4})");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void SparseFluid_NanInfInjection_SanitizedWithoutPoisoningHdr()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount);
        using var fluidPass = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Low, frameRing.FrameCount);

        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var camPos = new Vector3(0f, 4f, 16f);
        var view = Matrix4x4.CreateLookAt(camPos, new Vector3(0f, 4f, 0f), Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, 0.25f, 200f);
        var viewProj = view * proj;
        const float dt = 1f / 60f;

        var poisonedInj = new[]
        {
            new SparseFluidInjectorGpu
            {
                PosAX = 0f,
                PosAY = 4f,
                PosAZ = 2f,
                Radius = 2.0f,
                PosBX = 0f,
                PosBY = 4f,
                PosBZ = 2f,
                ModeFlags = 0u | (0u << 8) | (0u << 12),
                VelDirX = float.NaN,
                VelDirY = 1f,
                VelDirZ = float.PositiveInfinity,
                Speed = float.PositiveInfinity,
                Soot = float.NaN,
                Dust = float.PositiveInfinity,
                Temp = float.NegativeInfinity,
                Fuel = 1.0f,
                TintR = 1f,
                TintG = 1f,
                TintB = 1f,
                ConeParam = float.NaN,
            },
        };
        var poisonedObb = new[]
        {
            new RigidDebrisObbColliderGpu
            {
                Center = new Vector3(0f, 4f, 2f),
                Restitution = 0.35f,
                Rotation = Quaternion.Identity,
                HalfExtents = new Vector3(0.5f, 0.5f, 0.5f),
                Friction = 0.55f,
                Velocity = new Vector3(float.NaN, float.PositiveInfinity, 1e38f),
                Flags = 0u,
            },
        };
        var finiteHugeVelObb = new[]
        {
            new RigidDebrisObbColliderGpu
            {
                Center = new Vector3(0f, 4f, 2f),
                Restitution = 0.35f,
                Rotation = Quaternion.Identity,
                HalfExtents = new Vector3(0.5f, 0.5f, 0.5f),
                Friction = 0.55f,
                Velocity = new Vector3(0f, 0f, 1e38f),
                Flags = 0u,
            },
        };

        var actScratch = new SparseFluidActivityGpu[mgr.Capacity];
        var slotGensScratch = new uint[mgr.Capacity];
        var budget = fluidPass.CurrentBudget;
        var velFp = GetPlacedFootprint3D(Format.R16G16B16A16_Float, 8, (uint)budget.AtlasTexelX, (uint)budget.AtlasTexelY, (uint)budget.AtlasTexelZ, out var velBytes);
        using var rbVel = CreateReadback(device.Device, velBytes);

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var rbHdr = CreateReadback(device.Device, hdrBytes);

        var totalFrames = frameRing.FrameCount + 1;
        for (var f = 0; f < totalFrames; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, slotGensScratch, out var actCnt);
            if (f == frameRing.FrameCount)
            {
                Assert.True(hasAct && actCnt > 0, "Expected 4-arg TryConsumeActivity to return valid GPU activity & slot generations on slot wrap.");
            }

            mgr.StepLifecycle(
                camPos,
                0.008f,
                dt,
                poisonedInj,
                hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty,
                f == 0 ? poisonedObb : finiteHugeVelObb,
                activitySlotGens: hasAct ? slotGensScratch.AsSpan(0, actCnt) : ReadOnlySpan<uint>.Empty);
            var fp = SparseFluidParamsGpu.Default(dt, (f + 1) * dt);
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in fp, poisonedInj, f == 0 ? poisonedObb : finiteHugeVelObb);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.1f, 0.1f, 0.1f, 1f));
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);

            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                HeightFogParamsGpu.None, CloudParamsGpu.None, [],
                sunDir, sunIntensity: 18f, frameIndex: (uint)f, timeSeconds: 0.1f * (f + 1), cameraPos: camPos, fluidPass: fluidPass);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

            if (f == totalFrames - 1)
            {
                CopyTex2D(cmd, pbrPass.HdrColor, rbHdr, hdrFp);
                CopyTexture3DToReadback(cmd, fluidPass.VelocityAtlas, rbVel, velFp);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var pixels = ReadRgba16fAssertFinite(rbHdr, hdrFp, w, h);
        foreach (var p in pixels)
        {
            Assert.True(p.X <= 65504f && p.Y <= 65504f && p.Z <= 65504f, $"Expected FP16 clamped HDR, got {p}");
        }

        var vel3d = ReadRgba16f3D(rbVel, velFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);
        var clampedSolidCells = 0;
        foreach (var v in vel3d)
        {
            Assert.True(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W),
                $"Expected finite VelocityAtlas texel after 1e38f clamp, got {v}");
            Assert.True(MathF.Abs(v.Z) <= 120.5f, $"Expected finite 1e38f velocity clamped <= 120, got {v}");
            if (v.W >= 0.98f && v.Z >= 119.0f && v.Z <= 120.5f)
            {
                clampedSolidCells++;
            }
        }
        Assert.True(clampedSolidCells > 0, "Expected finite Velocity=(0,0,1e38f) solid cells clamped to ~120.");
    }

    // ========================================================================
    // Helpers
    // ========================================================================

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

    private static Vector2[] ReadRg16f3D(ID3D12Resource rb, PlacedSubresourceFootPrint fp, int width, int height, int depth)
    {
        var result = new Vector2[width * height * depth];
        var sliceBytes = (int)(fp.Footprint.RowPitch * height);
        var mapped = rb.Map<byte>(0, sliceBytes * depth);
        try
        {
            for (var z = 0; z < depth; z++)
            {
                for (var y = 0; y < height; y++)
                {
                    var row = MemoryMarshal.Cast<byte, Half>(mapped.Slice(z * sliceBytes + y * (int)fp.Footprint.RowPitch, width * 4));
                    for (var x = 0; x < width; x++)
                    {
                        result[(z * height + y) * width + x] = new Vector2((float)row[x * 2 + 0], (float)row[x * 2 + 1]);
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
