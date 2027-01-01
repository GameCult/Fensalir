using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut4aSparseFluidTests
{
    [Fact]
    [Trait("Category", "Cpu")]
    public void GpuStructs_HaveExactSizesOffsets_AndAll11ShadersExist()
    {
        Assert.Equal(80, Marshal.SizeOf<SparseFluidInjectorGpu>());
        Assert.Equal(80, Unsafe.SizeOf<SparseFluidInjectorGpu>());
        Assert.Equal(SparseFluidInjectorGpu.StrideBytes, Marshal.SizeOf<SparseFluidInjectorGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<SparseFluidInjectorGpu>(nameof(SparseFluidInjectorGpu.PosAX)));
        Assert.Equal(16, (int)Marshal.OffsetOf<SparseFluidInjectorGpu>(nameof(SparseFluidInjectorGpu.PosBX)));
        Assert.Equal(28, (int)Marshal.OffsetOf<SparseFluidInjectorGpu>(nameof(SparseFluidInjectorGpu.ModeFlags)));
        Assert.Equal(32, (int)Marshal.OffsetOf<SparseFluidInjectorGpu>(nameof(SparseFluidInjectorGpu.VelDirX)));
        Assert.Equal(48, (int)Marshal.OffsetOf<SparseFluidInjectorGpu>(nameof(SparseFluidInjectorGpu.Soot)));
        Assert.Equal(64, (int)Marshal.OffsetOf<SparseFluidInjectorGpu>(nameof(SparseFluidInjectorGpu.TintR)));

        Assert.Equal(64, Marshal.SizeOf<SparseFluidBrickMetaGpu>());
        Assert.Equal(64, Unsafe.SizeOf<SparseFluidBrickMetaGpu>());
        Assert.Equal(SparseFluidBrickMetaGpu.StrideBytes, Marshal.SizeOf<SparseFluidBrickMetaGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<SparseFluidBrickMetaGpu>(nameof(SparseFluidBrickMetaGpu.WorldOriginX)));
        Assert.Equal(16, (int)Marshal.OffsetOf<SparseFluidBrickMetaGpu>(nameof(SparseFluidBrickMetaGpu.BrickX)));
        Assert.Equal(32, (int)Marshal.OffsetOf<SparseFluidBrickMetaGpu>(nameof(SparseFluidBrickMetaGpu.AtlasX)));
        Assert.Equal(48, (int)Marshal.OffsetOf<SparseFluidBrickMetaGpu>(nameof(SparseFluidBrickMetaGpu.Neighbor01)));

        Assert.Equal(8, Marshal.SizeOf<SparseFluidActivityGpu>());
        Assert.Equal(8, Unsafe.SizeOf<SparseFluidActivityGpu>());
        Assert.Equal(SparseFluidActivityGpu.StrideBytes, Marshal.SizeOf<SparseFluidActivityGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<SparseFluidActivityGpu>(nameof(SparseFluidActivityGpu.PackedMaxDensityTemp)));
        Assert.Equal(4, (int)Marshal.OffsetOf<SparseFluidActivityGpu>(nameof(SparseFluidActivityGpu.BorderExpandMaskAndFlags)));

        Assert.Equal(16, Marshal.SizeOf<SparseFluidIndirectionPatchGpu>());
        Assert.Equal(16, Unsafe.SizeOf<SparseFluidIndirectionPatchGpu>());
        Assert.Equal(SparseFluidIndirectionPatchGpu.StrideBytes, Marshal.SizeOf<SparseFluidIndirectionPatchGpu>());

        Assert.Equal(16, Marshal.SizeOf<SparseFluidMacroPatchGpu>());
        Assert.Equal(16, Unsafe.SizeOf<SparseFluidMacroPatchGpu>());
        Assert.Equal(SparseFluidMacroPatchGpu.StrideBytes, Marshal.SizeOf<SparseFluidMacroPatchGpu>());

        Assert.Equal(368, Marshal.SizeOf<SparseFluidParamsGpu>());
        Assert.Equal(368, Unsafe.SizeOf<SparseFluidParamsGpu>());
        Assert.Equal(SparseFluidParamsGpu.StrideBytes, Marshal.SizeOf<SparseFluidParamsGpu>());
        Assert.Equal(0, Marshal.SizeOf<SparseFluidParamsGpu>() % 16);
        Assert.Equal(352, (int)Marshal.OffsetOf<SparseFluidParamsGpu>(nameof(SparseFluidParamsGpu.LinearClampSampler)));
        Assert.Equal(356, (int)Marshal.OffsetOf<SparseFluidParamsGpu>(nameof(SparseFluidParamsGpu.VplTempThreshold)));
        Assert.Equal(360, (int)Marshal.OffsetOf<SparseFluidParamsGpu>(nameof(SparseFluidParamsGpu.VplIntensityScale)));
        Assert.Equal(364, (int)Marshal.OffsetOf<SparseFluidParamsGpu>(nameof(SparseFluidParamsGpu.MaxVpls)));

        Assert.Equal(64, Marshal.SizeOf<RigidDebrisObbColliderGpu>());
        Assert.Equal(48, Marshal.SizeOf<RestirLightGpu>());
        Assert.Equal(1u, SparseFluidObbFlags.IgnoreFluid);

        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
        string[] expectedShaders =
        [
            "FluidCommon.hlsl",
            "FluidPatchIndirection.cs.hlsl",
            "FluidClearBrick.cs.hlsl",
            "FluidSolidVoxelize.cs.hlsl",
            "FluidInject.cs.hlsl",
            "FluidAdvectForces.cs.hlsl",
            "FluidDivergence.cs.hlsl",
            "FluidJacobi.cs.hlsl",
            "FluidProject.cs.hlsl",
            "FluidApronSync.cs.hlsl",
            "FluidExportFlowCache.cs.hlsl",
        ];

        foreach (var file in expectedShaders)
        {
            var fullPath = Path.Combine(shaderDir, file);
            Assert.True(File.Exists(fullPath), $"Missing shader '{fullPath}'.");
        }

        Assert.Contains("groupshared float sP[10][10][10];", File.ReadAllText(Path.Combine(shaderDir, "FluidJacobi.cs.hlsl")));
        Assert.Contains("InterlockedCompareExchange", File.ReadAllText(Path.Combine(shaderDir, "FluidProject.cs.hlsl")));
        Assert.Contains("BlackbodyRamp", File.ReadAllText(Path.Combine(shaderDir, "FluidCommon.hlsl")));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void QualityBudgets_AndMultiLodSelection_MatchCascadeSpec()
    {
        var low = SparseFluidQualityBudgets.Get(SparseFluidQualityTier.Low);
        var med = SparseFluidQualityBudgets.Get(SparseFluidQualityTier.Medium);
        var high = SparseFluidQualityBudgets.Get(SparseFluidQualityTier.High);
        var ultra = SparseFluidQualityBudgets.Get(SparseFluidQualityTier.Ultra);
        var cinema = SparseFluidQualityBudgets.Get(SparseFluidQualityTier.Cinema);

        Assert.Equal((128, 8, 4, 4, 4, 2, 1.50f), (low.BrickCap, low.AtlasBricksX, low.AtlasBricksY, low.AtlasBricksZ, low.JacobiIterations, low.SunShadowSteps, low.RaymarchStepScale));
        Assert.Equal((256, 8, 8, 4, 4, 3, 1.25f), (med.BrickCap, med.AtlasBricksX, med.AtlasBricksY, med.AtlasBricksZ, med.JacobiIterations, med.SunShadowSteps, med.RaymarchStepScale));
        Assert.Equal((512, 8, 8, 8, 5, 3, 1.00f), (high.BrickCap, high.AtlasBricksX, high.AtlasBricksY, high.AtlasBricksZ, high.JacobiIterations, high.SunShadowSteps, high.RaymarchStepScale));
        Assert.Equal((768, 12, 8, 8, 6, 4, 0.85f), (ultra.BrickCap, ultra.AtlasBricksX, ultra.AtlasBricksY, ultra.AtlasBricksZ, ultra.JacobiIterations, ultra.SunShadowSteps, ultra.RaymarchStepScale));
        Assert.Equal((2048, 16, 16, 8, 8, 4, 0.75f), (cinema.BrickCap, cinema.AtlasBricksX, cinema.AtlasBricksY, cinema.AtlasBricksZ, cinema.JacobiIterations, cinema.SunShadowSteps, cinema.RaymarchStepScale));
        Assert.Equal((288, 288, 144), (cinema.AtlasTexelX, cinema.AtlasTexelY, cinema.AtlasTexelZ));
        Assert.Equal(2048, SparseFluidConstants.MaxBrickCap);

        var cam = new Vector3(0f, 10f, 0f);
        const float pixelAngle = 0.001f;

        Assert.Equal(0, SparseFluidBrickManager.SelectLod(new Vector3(10f, 10f, 0f), 1.0f, cam, pixelAngle));
        Assert.Equal(2, SparseFluidBrickManager.SelectLod(new Vector3(30f, 12f, 0f), 8.0f, cam, pixelAngle));
        Assert.Equal(3, SparseFluidBrickManager.SelectLod(new Vector3(1000f, 20f, 0f), 8.0f, cam, pixelAngle));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void ToroidalWindowPan500m_HasZeroCollisions_EmitsCleanEvictions_AndExactMacroMaskTransitions()
    {
        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.High);
        const float pixelAngle = 0.001f;
        const float dt = 1f / 60f;

        var camStart = new Vector3(0f, 10f, 0f);
        Span<SparseFluidInjectorGpu> injSpan = stackalloc SparseFluidInjectorGpu[1];
        injSpan[0] = SparseFluidInjectorGpu.Create(
            SparseFluidInjectorMode.Sphere,
            new Vector3(6f, 10f, 6f),
            new Vector3(6f, 10f, 6f),
            radius: 1.5f,
            velDir: Vector3.UnitY,
            speed: 4f,
            soot: 1f, dust: 0.5f, temp: 1.2f, fuel: 0.4f,
            dustTint: new Vector3(0.7f, 0.6f, 0.5f),
            minLod: 0, maxLod: 0, priority: 180);

        mgr.StepLifecycle(camStart, pixelAngle, dt, injSpan, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
        Assert.True(mgr.ActiveBrickCount > 0);
        Assert.True(mgr.HasActiveFluid);

        var initialMacroCells = new HashSet<(int mx, int my, int mz)>();
        var initialToroidalTexels = new HashSet<(int lod, int tx, int ty, int tz)>();
        foreach (var slot in mgr.ActiveBrickIds)
        {
            var meta = mgr.BrickMetas[(int)slot];
            Assert.Equal(0u, meta.Lod);
            var dim = SparseFluidConstants.IndirDims[0];
            var tx = SparseFluidConstants.FloorMod(meta.BrickX, dim.X);
            var ty = SparseFluidConstants.FloorMod(meta.BrickY, dim.Y);
            var tz = SparseFluidConstants.FloorMod(meta.BrickZ, dim.Z);
            Assert.True(initialToroidalTexels.Add((0, tx, ty, tz)), "Duplicate toroidal texel at start.");

            var mx = meta.BrickX >> 3;
            var my = meta.BrickY >> 3;
            var mz = meta.BrickZ >> 3;
            initialMacroCells.Add((mx, my, mz));
            Assert.Equal(1, mgr.GetMacroMask(mx, my, mz) & 1);
        }
        Assert.NotEmpty(initialMacroCells);

        var activity = new SparseFluidActivityGpu[mgr.Capacity];
        var sawEvictionPatch = false;
        var seenActiveTexels = new HashSet<(int lod, int tx, int ty, int tz)>();

        for (var step = 1; step <= 10; step++)
        {
            var cam = new Vector3(step * 50f, 10f, 0f);
            Array.Clear(activity, 0, activity.Length);
            foreach (var s in mgr.ActiveBrickIds)
            {
                activity[s] = SparseFluidActivityGpu.Pack(1.0f, 0.5f, 0u, nonEmpty: true);
            }

            injSpan[0] = SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                cam + new Vector3(4f, 0f, 0f),
                cam + new Vector3(4f, 0f, 0f),
                radius: 1.2f,
                velDir: Vector3.UnitY,
                speed: 3f,
                soot: 1f, dust: 0f, temp: 1f, fuel: 0f,
                dustTint: Vector3.One,
                minLod: 0, maxLod: 0, priority: 180);

            mgr.StepLifecycle(cam, pixelAngle, dt, injSpan, activity);

            seenActiveTexels.Clear();
            foreach (var s in mgr.ActiveBrickIds)
            {
                var meta = mgr.BrickMetas[(int)s];
                var dim = SparseFluidConstants.IndirDims[(int)meta.Lod];
                var tx = SparseFluidConstants.FloorMod(meta.BrickX, dim.X);
                var ty = SparseFluidConstants.FloorMod(meta.BrickY, dim.Y);
                var tz = SparseFluidConstants.FloorMod(meta.BrickZ, dim.Z);
                Assert.True(seenActiveTexels.Add(((int)meta.Lod, tx, ty, tz)),
                    $"Toroidal collision at step {step}: lod={meta.Lod} texel=({tx},{ty},{tz})");
            }

            var patchSet = new HashSet<(int lod, int tx, int ty, int tz)>();
            foreach (var p in mgr.IndirectionPatches)
            {
                Assert.True(patchSet.Add((p.Lod, p.Tx, p.Ty, p.Tz)), "Duplicate GPU indirection patch in same frame.");
                if (p.Slot == SparseFluidConstants.EmptyBrickSlotU16)
                {
                    sawEvictionPatch = true;
                }
            }
        }

        Assert.True(sawEvictionPatch, "Expected out-of-window bricks to emit 0xFFFF indirection eviction patches during 500m pan.");

        foreach (var (mx, my, mz) in initialMacroCells)
        {
            Assert.Equal(0, mgr.GetMacroMask(mx, my, mz) & 1);
        }
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void NeighborExpansion_BidirectionalLinks_EmptyEviction_SaturationEviction_Halo_IgnoreFluid_AndResetEpoch()
    {
        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low); // cap = 128
        const float pixelAngle = 0.001f;
        const float dt = 1f / 60f;
        var cam = new Vector3(0f, 10f, 0f);

        // 1. Neighbor expansion + bidirectional NeighborSlot[0..5]
        Span<SparseFluidInjectorGpu> singleInj = stackalloc SparseFluidInjectorGpu[1];
        singleInj[0] = SparseFluidInjectorGpu.Create(
            SparseFluidInjectorMode.Sphere,
            new Vector3(2f, 10f, 2f),
            new Vector3(2f, 10f, 2f),
            radius: 0.4f,
            velDir: Vector3.Zero,
            speed: 0f,
            soot: 1f, dust: 0f, temp: 1f, fuel: 0f,
            dustTint: Vector3.One,
            minLod: 0, maxLod: 0, priority: 200);

        mgr.StepLifecycle(cam, pixelAngle, dt, singleInj, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
        Assert.Equal(1, mgr.ActiveBrickCount);
        var rootSlot = (ushort)mgr.ActiveBrickIds[0];
        var rootMeta = mgr.BrickMetas[rootSlot];

        var activity = new SparseFluidActivityGpu[mgr.Capacity];
        activity[rootSlot] = SparseFluidActivityGpu.Pack(
            maxDensity: 1.5f,
            maxTemp: 1.2f,
            borderExpandMask: SparseFluidConstants.ActivityExpandPosX | SparseFluidConstants.ActivityExpandPosY,
            nonEmpty: true);

        mgr.StepLifecycle(cam, pixelAngle, dt, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, activity);
        Assert.Equal(3, mgr.ActiveBrickCount);
        Assert.True(mgr.TryGetSlot(0, rootMeta.BrickX + 1, rootMeta.BrickY, rootMeta.BrickZ, out var posXSlot));
        Assert.True(mgr.TryGetSlot(0, rootMeta.BrickX, rootMeta.BrickY + 1, rootMeta.BrickZ, out var posYSlot));

        Assert.Equal(posXSlot, mgr.BrickMetas[rootSlot].GetNeighbor(1));
        Assert.Equal(rootSlot, mgr.BrickMetas[posXSlot].GetNeighbor(0));
        Assert.Equal(posYSlot, mgr.BrickMetas[rootSlot].GetNeighbor(3));
        Assert.Equal(rootSlot, mgr.BrickMetas[posYSlot].GetNeighbor(2));

        // 2. sim_dt == 0 freeze across 100 steps
        Array.Clear(activity, 0, activity.Length);
        var countBeforeFreeze = mgr.ActiveBrickCount;
        var aabbMinBefore = mgr.FluidAabbMin;
        var aabbMaxBefore = mgr.FluidAabbMax;
        for (var i = 0; i < 100; i++)
        {
            mgr.StepLifecycle(cam, pixelAngle, simDt: 0f, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, activity);
            Assert.Equal(countBeforeFreeze, mgr.ActiveBrickCount);
            Assert.Empty(mgr.IndirectionPatches.ToArray());
            Assert.Empty(mgr.MacroPatches.ToArray());
            Assert.Equal(aabbMinBefore, mgr.FluidAabbMin);
            Assert.Equal(aabbMaxBefore, mgr.FluidAabbMax);
        }

        // 3a. Slow-mo empty frames must NOT evict before MinBrickGraceSimSec + EmptyEvictSimSec
        var slowDt = dt * 0.15f;
        for (var f = 0; f < 32; f++)
        {
            mgr.StepLifecycle(cam, pixelAngle, slowDt, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, activity);
            Assert.Equal(3, mgr.ActiveBrickCount);
        }

        // 3b. Missing readbacks must NOT advance EmptySimSec or evict
        for (var f = 0; f < 120; f++)
        {
            mgr.StepLifecycle(cam, pixelAngle, dt, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
            Assert.Equal(3, mgr.ActiveBrickCount);
        }

        // 3c. Fresh empty readbacks past grace + EmptyEvictSimSec reclaim to 0
        var maxNormalFrames = (int)MathF.Ceiling((SparseFluidConstants.MinBrickGraceSimSec + SparseFluidConstants.EmptyEvictSimSec) / dt) + 4;
        for (var f = 0; f < maxNormalFrames && mgr.ActiveBrickCount > 0; f++)
        {
            mgr.StepLifecycle(cam, pixelAngle, dt, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, activity);
        }
        Assert.Equal(0, mgr.ActiveBrickCount);
        Assert.False(mgr.HasActiveFluid);
        Assert.Equal(mgr.Capacity, mgr.FreeSlotCount);

        // 4. Proactive 3x3x3 halo, IgnoreFluid OBB skip, and hot fireball protection under cap saturation
        var firePos = new Vector3(2f, 10f, 2f);
        var coreBx = (int)MathF.Floor((firePos.X - SparseFluidConstants.WorldOrigin.X) / 4f);
        var coreBy = (int)MathF.Floor((firePos.Y - SparseFluidConstants.WorldOrigin.Y) / 4f);
        var coreBz = (int)MathF.Floor((firePos.Z - SparseFluidConstants.WorldOrigin.Z) / 4f);

        singleInj[0] = SparseFluidInjectorGpu.Create(
            SparseFluidInjectorMode.Sphere,
            firePos,
            firePos,
            radius: 0.4f,
            velDir: Vector3.UnitY,
            speed: 12f,
            soot: 3.5f, dust: 0.5f, temp: 4.5f, fuel: 4.0f,
            dustTint: Vector3.One,
            minLod: 0, maxLod: 0, priority: 245);

        mgr.StepLifecycle(cam, pixelAngle, dt, singleInj, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
        Assert.Equal(27, mgr.ActiveBrickCount);
        Assert.True(mgr.TryGetSlot(0, coreBx, coreBy, coreBz, out var coreSlot));

        for (var dz = -1; dz <= 1; dz++)
        {
            for (var dy = -1; dy <= 1; dy++)
            {
                for (var dx = -1; dx <= 1; dx++)
                {
                    Assert.True(mgr.TryGetSlot(0, coreBx + dx, coreBy + dy, coreBz + dz, out _),
                        $"Expected proactive 3x3x3 halo brick at ({dx},{dy},{dz}).");
                }
            }
        }

        // IgnoreFluid OBB must NOT mark fireball bricks SolidDirty
        foreach (var s in mgr.ActiveBrickIds)
        {
            activity[s] = SparseFluidActivityGpu.Pack(1.5f, s == coreSlot ? 3.5f : 0.4f, 0u, nonEmpty: true);
        }
        Span<RigidDebrisObbColliderGpu> ignoredObb = stackalloc RigidDebrisObbColliderGpu[1];
        ignoredObb[0] = RigidDebrisObbColliderGpu.Create(
            firePos, new Vector3(1.5f, 1.5f, 1.5f), Quaternion.Identity, Vector3.Zero,
            flags: SparseFluidObbFlags.IgnoreFluid);

        mgr.StepLifecycle(cam, pixelAngle, dt, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, activity, ignoredObb);
        Assert.Empty(mgr.DirtySolidBrickIds.ToArray());

        // Solid OBB (Flags = 0) DOES mark overlapping brick SolidDirty
        Span<RigidDebrisObbColliderGpu> solidObb = stackalloc RigidDebrisObbColliderGpu[1];
        solidObb[0] = RigidDebrisObbColliderGpu.Create(
            firePos, new Vector3(1.5f, 1.5f, 1.5f), Quaternion.Identity, Vector3.Zero,
            flags: 0u);
        mgr.StepLifecycle(cam, pixelAngle, dt, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, activity, solidObb);
        Assert.True(mgr.DirtySolidBrickIds.Length > 0);

        // Flood pool with 200 low-priority smoke injectors (prio 55..150): hot fireball (prio >= 200) must survive!
        var smokeInjectors = new List<SparseFluidInjectorGpu>();
        for (var i = 0; i < 200; i++)
        {
            var gx = i % 10;
            var gy = (i / 10) % 4;
            var gz = (i / 40) % 5;
            var p = new Vector3(-80f + gx * 16f, 20f + gy * 12f, -80f + gz * 16f);
            var prio = (i & 1) == 0 ? (byte)55 : (byte)150;
            smokeInjectors.Add(SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere, p, p, radius: 0.4f,
                Vector3.UnitX, 2f, soot: 0.5f, dust: 1.0f, temp: 0.05f, fuel: 0f,
                Vector3.One, minLod: 0, maxLod: 0, priority: prio));
        }

        for (var f = 0; f < 4; f++)
        {
            Array.Clear(activity, 0, activity.Length);
            foreach (var s in mgr.ActiveBrickIds)
            {
                activity[s] = SparseFluidActivityGpu.Pack(1.0f, s == coreSlot ? 2.5f : 0.25f, 0u, nonEmpty: true);
            }
            mgr.StepLifecycle(cam, pixelAngle, dt, CollectionsMarshal.AsSpan(smokeInjectors), activity);
        }

        Assert.Equal(mgr.Capacity, mgr.ActiveBrickCount);
        Assert.True(mgr.TryGetSlot(0, coreBx, coreBy, coreBz, out var survivingCore));
        Assert.Equal(coreSlot, survivingCore);

        // 5. ResetEpoch increments monotonically on Reset() and Reconfigure()
        var e0 = mgr.ResetEpoch;
        mgr.Reset();
        var e1 = mgr.ResetEpoch;
        Assert.True(e1 > e0);
        mgr.Reconfigure(SparseFluidQualityTier.High);
        var e2 = mgr.ResetEpoch;
        Assert.True(e2 > e1);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void SparseFluidPass_BuoyancyRiseAndFuelCombustion()
    {
        using var device = FensalirDevice.CreateHeadless(128, 128, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var fluidPass = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Low, frameRing.FrameCount);

        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var actScratch = new SparseFluidActivityGpu[mgr.Capacity];
        var camPos = new Vector3(2f, 2f, 12f);
        const float pixelAngle = 0.001f;
        const float dt = 1f / 60f;

        // Place hot sphere near bottom of LOD 0 brick (brick origin (0, 0, 0)..(4, 4, 4) -> sphere at (2, 1.0, 2))
        var injPos = new Vector3(2.0f, 1.0f, 2.0f);
        var hotInj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                injPos,
                injPos,
                radius: 0.7f,
                velDir: Vector3.Zero,
                speed: 0f,
                soot: 1.0f,
                dust: 0f,
                temp: 3.0f,
                fuel: 2.0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 220),
        };

        var budget = fluidPass.CurrentBudget;
        var atlasFp = GetPlacedFootprint3D(
            Format.R16G16B16A16_Float, 8,
            (uint)budget.AtlasTexelX, (uint)budget.AtlasTexelY, (uint)budget.AtlasTexelZ,
            out var atlasBytes);
        using var scalarInitRb = CreateReadback(device.Device, atlasBytes);
        using var scalarEndRb = CreateReadback(device.Device, atlasBytes);
        using var velEndRb = CreateReadback(device.Device, atlasBytes);

        SparseFluidBrickMetaGpu targetMeta = default;

        for (var f = 0; f < 12; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;

            var frameInj = f == 0 ? hotInj.AsSpan() : ReadOnlySpan<SparseFluidInjectorGpu>.Empty;
            mgr.StepLifecycle(camPos, pixelAngle, dt, frameInj, activeAct);

            var p = SparseFluidParamsGpu.Default(dt, (f + 1) * dt);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, frameInj);

            if (f == 0)
            {
                Assert.True(mgr.TryGetSlot(0,
                    (int)MathF.Floor((injPos.X - SparseFluidConstants.WorldOrigin.X) / 4f),
                    (int)MathF.Floor((injPos.Y - SparseFluidConstants.WorldOrigin.Y) / 4f),
                    (int)MathF.Floor((injPos.Z - SparseFluidConstants.WorldOrigin.Z) / 4f),
                    out var s0));
                targetMeta = mgr.BrickMetas[s0];
                CopyTexture3DToReadback(cmd, fluidPass.ScalarAtlas, scalarInitRb, atlasFp);
            }
            else if (f == 11)
            {
                CopyTexture3DToReadback(cmd, fluidPass.ScalarAtlas, scalarEndRb, atlasFp);
                CopyTexture3DToReadback(cmd, fluidPass.VelocityAtlas, velEndRb, atlasFp);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var initScalar = ReadRgba16f3D(scalarInitRb, atlasFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);
        var endScalar = ReadRgba16f3D(scalarEndRb, atlasFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);
        var endVel = ReadRgba16f3D(velEndRb, atlasFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);

        // Compute scalar center-of-mass Y, total fuel, and total soot across all active bricks at f=0 vs f=11
        var (initComY, initSoot, initFuel, initMaxVy) = MeasureScalarStats(initScalar, endVel, budget, mgr, targetMeta);
        var (endComY, endSoot, endFuel, endMaxVy) = MeasureScalarStats(endScalar, endVel, budget, mgr, targetMeta);
        _ = initMaxVy;

        Assert.True(initSoot > 0.1f && initFuel > 0.1f, $"Expected initial soot & fuel > 0.1, got soot={initSoot}, fuel={initFuel}");
        Assert.True(endComY > initComY + 0.05f, $"Expected buoyancy to raise scalar COM Y: init={initComY:F4}, end={endComY:F4}");
        Assert.True(endMaxVy > 0.25f, $"Expected positive upward velocity vel.y > 0.25, got {endMaxVy:F4}");
        Assert.True(endFuel < initFuel * 0.85f, $"Expected fuel combustion to consume fuel: init={initFuel:F4}, end={endFuel:F4}");
        Assert.True(endSoot > 0.5f, $"Expected soot to persist after combustion, got {endSoot:F4}");

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void SparseFluidPass_DemAndObbDeflection_AndIgnoreFluidFlag()
    {
        using var device = FensalirDevice.CreateHeadless(128, 128, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var fluidPass = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Low, frameRing.FrameCount);

        // Normalized R32_Float DEM: h(x, z) = 2.0 + 0.1 * x, stored normalized in [minY=-5, span=20]
        const uint demRes = 32;
        const float mapSizeM = 64f;
        const float demMinY = -5f;
        const float demSpan = 20f;
        var (demTex, demSrv, demUpload, demFp) = CreateRawDemTexture(
            device.Device, bindless, demRes, (x, _) => ((2.0f + 0.1f * x) - demMinY) / demSpan, mapSizeM);
        using var _demTex = demTex;
        using var _demUpload = demUpload;

        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            demTex.Transition(cmd, ResourceStates.CopyDest);
            cmd.CopyTextureRegion(new TextureCopyLocation(demTex.Resource, 0), 0, 0, 0, new TextureCopyLocation(demUpload, demFp), null);
            demTex.Transition(cmd, ResourceStates.AllShaderResource);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        device.WaitForIdle();

        var demCfg = SparseFluidDemConfig.FromNormalizedDem(demSrv, demMinY, demSpan, mapSizeM, demRes, fallbackGroundY: -10f);
        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var actScratch = new SparseFluidActivityGpu[mgr.Capacity];
        var camPos = new Vector3(2f, 4f, 16f);
        const float pixelAngle = 0.001f;
        const float dt = 1f / 60f;

        // Directional Capsule jet along +Z (zero isotropic curl noise, so baseline |vel.x| is minimal)
        var injectors = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Capsule,
                new Vector3(2.0f, 3.2f, 0.8f),
                new Vector3(2.0f, 3.2f, 2.0f),
                radius: 0.7f,
                velDir: Vector3.UnitZ,
                speed: 16f,
                soot: 2.0f,
                dust: 0f,
                temp: 0.1f,
                fuel: 0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 210),
        };

        var budget = fluidPass.CurrentBudget;
        var rgbaFp = GetPlacedFootprint3D(
            Format.R16G16B16A16_Float, 8,
            (uint)budget.AtlasTexelX, (uint)budget.AtlasTexelY, (uint)budget.AtlasTexelZ,
            out var rgbaBytes);
        var rgFp = GetPlacedFootprint3D(
            Format.R16G16_Float, 4,
            (uint)budget.AtlasTexelX, (uint)budget.AtlasTexelY, (uint)budget.AtlasTexelZ,
            out var rgBytes);

        using var baseVelRb = CreateReadback(device.Device, rgbaBytes);
        using var scalarRb = CreateReadback(device.Device, rgbaBytes);
        using var velRb = CreateReadback(device.Device, rgbaBytes);
        using var divSolidRb = CreateReadback(device.Device, rgBytes);

        // 1. No-OBB baseline run
        for (var f = 0; f < 10; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;

            mgr.StepLifecycle(camPos, pixelAngle, dt, injectors, activeAct);
            var p = SparseFluidParamsGpu.Default(dt, (f + 1) * dt, dem: demCfg);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, injectors, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, demSrv);
            if (f == 9)
            {
                CopyTexture3DToReadback(cmd, fluidPass.VelocityAtlas, baseVelRb, rgbaFp);
            }
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        device.WaitForIdle();

        var baseVels = ReadRgba16f3D(baseVelRb, rgbaFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);
        var noWallMaxSidewaysVx = 0f;
        var noWallDownwindVzSum = 0f;
        var noWallDownwindCount = 0;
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
                        var tx = (int)meta.AtlasX + 1 + lx;
                        var ty = (int)meta.AtlasY + 1 + ly;
                        var tz = (int)meta.AtlasZ + 1 + lz;
                        var idx = (tz * budget.AtlasTexelY + ty) * budget.AtlasTexelX + tx;
                        var worldP = origin + new Vector3(lx + 0.5f, ly + 0.5f, lz + 0.5f) * dx;
                        var v = baseVels[idx];

                        if (worldP.Z is >= 1.6f and <= 2.3f && MathF.Abs(worldP.Y - 3.2f) <= 0.8f && MathF.Abs(worldP.X - 2.0f) <= 1.2f)
                        {
                            noWallMaxSidewaysVx = MathF.Max(noWallMaxSidewaysVx, MathF.Abs(v.X));
                        }
                        if (worldP.Z is >= 3.1f and <= 3.7f && MathF.Abs(worldP.Y - 3.2f) <= 0.5f && MathF.Abs(worldP.X - 2.0f) <= 0.5f)
                        {
                            noWallDownwindVzSum += v.Z;
                            noWallDownwindCount++;
                        }
                    }
                }
            }
        }
        var noWallDownwindMeanVz = noWallDownwindVzSum / Math.Max(1, noWallDownwindCount);

        // 2. Rotated blocking wall OBB (20 deg yaw around Y) + IgnoreFluid OBB
        mgr.Reset();
        var wallCenter = new Vector3(2.0f, 3.2f, 2.65f);
        var wallHalf = new Vector3(1.5f, 1.0f, 0.35f);
        var wallRot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.35f);
        var obbs = new[]
        {
            RigidDebrisObbColliderGpu.Create(
                wallCenter,
                wallHalf,
                wallRot,
                Vector3.Zero,
                flags: 0u),
            RigidDebrisObbColliderGpu.Create(
                new Vector3(2.0f, 3.2f, 1.0f),
                new Vector3(0.45f, 0.45f, 0.45f),
                Quaternion.Identity,
                Vector3.Zero,
                flags: SparseFluidObbFlags.IgnoreFluid),
        };

        for (var f = 0; f < 10; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;

            mgr.StepLifecycle(camPos, pixelAngle, dt, injectors, activeAct, obbs);
            var p = SparseFluidParamsGpu.Default(dt, (f + 1) * dt, dem: demCfg);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, injectors, obbs, demSrv);

            if (f == 9)
            {
                CopyTexture3DToReadback(cmd, fluidPass.ScalarAtlas, scalarRb, rgbaFp);
                CopyTexture3DToReadback(cmd, fluidPass.VelocityAtlas, velRb, rgbaFp);
                CopyTexture3DToReadback(cmd, fluidPass.DivSolidAtlas, divSolidRb, rgFp);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        bindless.Free(demSrv);

        var scalars = ReadRgba16f3D(scalarRb, rgbaFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);
        var vels = ReadRgba16f3D(velRb, rgbaFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);
        var divSolids = ReadRg16f3D(divSolidRb, rgFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);

        var blockingWallSolids = 0;
        var blockingWallNonZeroScalar = 0;
        var demGroundSolids = 0;
        var ignoreObbSolids = 0;
        var ignoreObbNonZeroScalar = 0;
        var wallMaxSidewaysVx = 0f;
        var wallDownwindVzSum = 0f;
        var wallDownwindCount = 0;
        var invWallRot = Quaternion.Conjugate(wallRot);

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
                        var tx = (int)meta.AtlasX + 1 + lx;
                        var ty = (int)meta.AtlasY + 1 + ly;
                        var tz = (int)meta.AtlasZ + 1 + lz;
                        var idx = (tz * budget.AtlasTexelY + ty) * budget.AtlasTexelX + tx;

                        var worldP = origin + new Vector3(lx + 0.5f, ly + 0.5f, lz + 0.5f) * dx;
                        var sc = scalars[idx];
                        var v = vels[idx];
                        var ds = divSolids[idx];

                        var localWall = Vector3.Transform(worldP - wallCenter, invWallRot);
                        var insideBlockingWall =
                            MathF.Abs(localWall.X) <= wallHalf.X - 0.15f &&
                            MathF.Abs(localWall.Y) <= wallHalf.Y - 0.15f &&
                            MathF.Abs(localWall.Z) <= wallHalf.Z - 0.1f;

                        if (insideBlockingWall)
                        {
                            if (ds.Y >= 63.5f) blockingWallSolids++;
                            if (sc.X + sc.Y + sc.Z + sc.W > 1e-4f) blockingWallNonZeroScalar++;
                        }

                        var groundY = 2.0f + 0.1f * worldP.X;
                        if (worldP.Y <= groundY - 0.25f)
                        {
                            if (ds.Y >= 63.5f) demGroundSolids++;
                            Assert.Equal(0f, sc.X + sc.Y + sc.Z + sc.W, 3);
                        }

                        var insideIgnoreObb =
                            MathF.Abs(worldP.X - 2.0f) <= 0.35f &&
                            MathF.Abs(worldP.Y - 3.2f) <= 0.35f &&
                            MathF.Abs(worldP.Z - 1.0f) <= 0.35f;

                        if (insideIgnoreObb)
                        {
                            if (ds.Y >= 63.5f) ignoreObbSolids++;
                            if (sc.X > 0.05f) ignoreObbNonZeroScalar++;
                        }

                        if (ds.Y < 63.5f && worldP.Z is >= 1.6f and <= 2.3f && MathF.Abs(worldP.Y - 3.2f) <= 0.8f && MathF.Abs(worldP.X - 2.0f) <= 1.2f)
                        {
                            wallMaxSidewaysVx = MathF.Max(wallMaxSidewaysVx, MathF.Abs(v.X));
                        }
                        if (ds.Y < 63.5f && worldP.Z is >= 3.1f and <= 3.7f && MathF.Abs(worldP.Y - 3.2f) <= 0.5f && MathF.Abs(worldP.X - 2.0f) <= 0.5f)
                        {
                            wallDownwindVzSum += v.Z;
                            wallDownwindCount++;
                        }
                    }
                }
            }
        }
        var wallDownwindMeanVz = wallDownwindVzSum / Math.Max(1, wallDownwindCount);

        Assert.True(blockingWallSolids > 0, "Expected rotated blocking OBB interior cells to have divSolid.g >= 63.5.");
        Assert.Equal(0, blockingWallNonZeroScalar);
        Assert.True(demGroundSolids > 0, "Expected normalized sloped DEM terrain cells below h(x,z) to be voxelized solid.");
        Assert.Equal(0, ignoreObbSolids);
        Assert.True(ignoreObbNonZeroScalar > 0, "Expected IgnoreFluid OBB not to erase overlapping fluid scalars.");
        Assert.True(wallMaxSidewaysVx > noWallMaxSidewaysVx + 0.5f,
            $"Expected rotated blocking OBB to deflect fluid sideways vs no-wall baseline (wall={wallMaxSidewaysVx:F4}, baseline={noWallMaxSidewaysVx:F4}).");
        Assert.True(noWallDownwindMeanVz > 1.0f && wallDownwindMeanVz < noWallDownwindMeanVz * 0.5f,
            $"Expected blocking OBB to attenuate downwind jet velocity (wall={wallDownwindMeanVz:F4}, baseline={noWallDownwindMeanVz:F4}).");

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void SparseFluidPass_BrickActivation_ApronContinuity_AndDormancyReclaim()
    {
        using var device = FensalirDevice.CreateHeadless(128, 128, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var fluidPass = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Low, frameRing.FrameCount);

        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var actScratch = new SparseFluidActivityGpu[mgr.Capacity];
        var camPos = new Vector3(4f, 10f, 4f);
        const float pixelAngle = 0.001f;
        const float dt = 1f / 60f;

        // Place injector inside brick (bx0) near its +X boundary (brick boundary at x = 4.0m)
        // Brick 0 spans x in [0, 4). Placing sphere center at x = 3.55, r = 0.22 stays inside [0, 4) brick initially,
        // within 3 voxels (0.75m) of +X face so Pass 8 triggers ActivityExpandPosX!
        var injPos = new Vector3(3.55f, 10.0f, 2.0f);
        var inj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                injPos,
                injPos,
                radius: 0.22f,
                velDir: Vector3.UnitX,
                speed: 6.0f,
                soot: 2.0f,
                dust: 0f,
                temp: 2.5f,
                fuel: 1.0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 180),
        };

        var sawExpand = false;
        var sawNeighborLink = false;
        var totalElapsed = 0f;

        for (var f = 0; f < 10; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            if (hasAct)
            {
                foreach (var s in mgr.ActiveBrickIds)
                {
                    if (actScratch[s].IsNonEmpty && (actScratch[s].BorderExpandMask & SparseFluidConstants.ActivityExpandPosX) != 0u)
                    {
                        sawExpand = true;
                    }
                }
            }

            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
            var frameInj = f < 5 ? inj.AsSpan() : ReadOnlySpan<SparseFluidInjectorGpu>.Empty;
            mgr.StepLifecycle(camPos, pixelAngle, dt, frameInj, activeAct);

            if (mgr.ActiveBrickCount > 1)
            {
                sawNeighborLink = true;
            }

            totalElapsed += dt;
            var p = SparseFluidParamsGpu.Default(dt, totalElapsed);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, frameInj);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        Assert.True(sawExpand, "Expected Pass 8 activity readback to report IsNonEmpty & ActivityExpandPosX.");
        Assert.True(sawNeighborLink, "Expected neighbor brick allocation from GPU border expand request.");

        // Snapshot scalar atlas to verify apron texels match neighbor interior texels (< 1e-3)
        var budget = fluidPass.CurrentBudget;
        var atlasFp = GetPlacedFootprint3D(
            Format.R16G16B16A16_Float, 8,
            (uint)budget.AtlasTexelX, (uint)budget.AtlasTexelY, (uint)budget.AtlasTexelZ,
            out var atlasBytes);
        using var apronCheckRb = CreateReadback(device.Device, atlasBytes);

        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
            mgr.StepLifecycle(camPos, pixelAngle, dt, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, activeAct);

            totalElapsed += dt;
            var p = SparseFluidParamsGpu.Default(dt, totalElapsed);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, ReadOnlySpan<SparseFluidInjectorGpu>.Empty);
            CopyTexture3DToReadback(cmd, fluidPass.ScalarAtlas, apronCheckRb, atlasFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        device.WaitForIdle();

        var scalarSnapshot = ReadRgba16f3D(apronCheckRb, atlasFp, budget.AtlasTexelX, budget.AtlasTexelY, budget.AtlasTexelZ);
        var checkedApronPairs = 0;
        var maxApronDiff = 0f;
        foreach (var s in mgr.ActiveBrickIds)
        {
            var meta = mgr.BrickMetas[(int)s];
            var posXNeighbor = meta.GetNeighbor(1);
            if (posXNeighbor == SparseFluidConstants.EmptyBrickSlotU16)
            {
                continue;
            }
            var nMeta = mgr.BrickMetas[posXNeighbor];
            for (var lz = 0; lz < 16; lz++)
            {
                for (var ly = 0; ly < 16; ly++)
                {
                    var apronIdx = (((int)meta.AtlasZ + 1 + lz) * budget.AtlasTexelY + ((int)meta.AtlasY + 1 + ly)) * budget.AtlasTexelX + ((int)meta.AtlasX + 17);
                    var srcIdx = (((int)nMeta.AtlasZ + 1 + lz) * budget.AtlasTexelY + ((int)nMeta.AtlasY + 1 + ly)) * budget.AtlasTexelX + ((int)nMeta.AtlasX + 1);
                    var diff = Vector4.Abs(scalarSnapshot[apronIdx] - scalarSnapshot[srcIdx]);
                    maxApronDiff = MathF.Max(maxApronDiff, MathF.Max(MathF.Max(diff.X, diff.Y), MathF.Max(diff.Z, diff.W)));
                    checkedApronPairs++;
                }
            }
        }
        Assert.True(checkedApronPairs > 0, "Expected at least one +X neighbor pair to verify apron continuity.");
        Assert.True(maxApronDiff < 1e-3f, $"Expected apron texels to match neighbor interior (< 1e-3), got max diff {maxApronDiff}");

        // Now advance with empty injectors and fast decay so fluid dissipates and all bricks reclaim to 0
        var emptyWind = new Vector3(1.5f, 0f, -0.5f);
        const float reclaimDt = 0.05f;
        for (var f = 0; f < 60 && (mgr.ActiveBrickCount > 0 || f < 6); f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
            mgr.StepLifecycle(camPos, pixelAngle, reclaimDt, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, activeAct);

            totalElapsed += reclaimDt;
            var p = SparseFluidParamsGpu.Default(reclaimDt, totalElapsed, wind: emptyWind);
            p.SootDecayRate = 12f;
            p.DustDecayRate = 12f;
            p.TempCoolRate = 12f;
            p.FuelBurnRate = 12f;

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, ReadOnlySpan<SparseFluidInjectorGpu>.Empty);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        Assert.Equal(0, mgr.ActiveBrickCount);
        Assert.Equal(mgr.Capacity, mgr.FreeSlotCount);

        // One more step with activeBricks == 0 to verify vplCount == 0 and flowCache flushes back to ambient wind
        var flowFp = GetPlacedFootprint3D(
            Format.R16G16B16A16_Float, 8,
            SparseFluidConstants.FlowCacheDimX, SparseFluidConstants.FlowCacheDimY, SparseFluidConstants.FlowCacheDimZ,
            out var flowBytes);
        using var flowRb = CreateReadback(device.Device, flowBytes);
        using var vplCntRb = CreateReadback(device.Device, 4);

        {
            var slot = frameRing.BeginFrame();
            mgr.StepLifecycle(camPos, pixelAngle, reclaimDt, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
            totalElapsed += reclaimDt;
            var p = SparseFluidParamsGpu.Default(reclaimDt, totalElapsed, wind: emptyWind);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, ReadOnlySpan<SparseFluidInjectorGpu>.Empty);
            CopyTexture3DToReadback(cmd, fluidPass.FlowCacheTex, flowRb, flowFp);
            fluidPass.VplCountBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(vplCntRb, 0, fluidPass.VplCountBuffer.Resource, 0, 4);
            fluidPass.VplCountBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        device.WaitForIdle();

        var vplCntAfterReclaim = ReadStruct<uint>(vplCntRb);
        Assert.Equal(0u, vplCntAfterReclaim);

        var flowData = ReadRgba16f3D(flowRb, flowFp, SparseFluidConstants.FlowCacheDimX, SparseFluidConstants.FlowCacheDimY, SparseFluidConstants.FlowCacheDimZ);
        var centerFlow = flowData[(12 * SparseFluidConstants.FlowCacheDimY + 12) * SparseFluidConstants.FlowCacheDimX + 32];
        Assert.InRange(centerFlow.X - emptyWind.X, -0.5f, 0.5f);
        Assert.InRange(centerFlow.Z - emptyWind.Z, -0.5f, 0.5f);
        Assert.Equal(0f, centerFlow.W, 3);

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void SparseFluidPass_FireVplEmission_HotEmitsWarmOrangeVpls_ColdSmokeEmitsZero()
    {
        using var device = FensalirDevice.CreateHeadless(128, 128, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var fluidPass = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Low, frameRing.FrameCount, maxVpls: 256);

        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var actScratch = new SparseFluidActivityGpu[mgr.Capacity];
        var camPos = new Vector3(2f, 6f, 14f);
        const float pixelAngle = 0.001f;
        const float dt = 1f / 60f;

        // 1. Hot fire injection -> expect vplCount > 0 with valid positions inside AABB and BlackbodyRamp color (R > B)
        var fireInj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                new Vector3(2f, 6f, 2f),
                new Vector3(2f, 6f, 2f),
                radius: 1.0f,
                velDir: Vector3.UnitY,
                speed: 4f,
                soot: 1.5f,
                dust: 0f,
                temp: 3.5f,
                fuel: 2.0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 220),
        };

        using var hotCountRb = CreateReadback(device.Device, 4);
        using var hotVplsRb = CreateReadback(device.Device, (ulong)Unsafe.SizeOf<RestirLightGpu>() * 256);
        using var coldCountRb = CreateReadback(device.Device, 4);

        for (var f = 0; f < 4; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
            mgr.StepLifecycle(camPos, pixelAngle, dt, fireInj, activeAct);

            var p = SparseFluidParamsGpu.Default(dt, (f + 1) * dt);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, fireInj);

            if (f == 3)
            {
                fluidPass.VplCountBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(hotCountRb, 0, fluidPass.VplCountBuffer.Resource, 0, 4);
                fluidPass.VplCountBuffer.Transition(cmd, ResourceStates.Common);

                fluidPass.VplBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(hotVplsRb, 0, fluidPass.VplBuffer.Resource, 0, (ulong)Unsafe.SizeOf<RestirLightGpu>() * 256);
                fluidPass.VplBuffer.Transition(cmd, ResourceStates.Common);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var hotCount = ReadStruct<uint>(hotCountRb);
        Assert.InRange(hotCount, 1u, 256u);

        var aabbMin = mgr.FluidAabbMin;
        var aabbMax = mgr.FluidAabbMax;
        var vplSpan = hotVplsRb.Map<RestirLightGpu>(0, (int)hotCount);
        try
        {
            for (var i = 0; i < (int)hotCount; i++)
            {
                var l = vplSpan[i];
                Assert.True(float.IsFinite(l.Position.X) && float.IsFinite(l.Position.Y) && float.IsFinite(l.Position.Z));
                Assert.True(float.IsFinite(l.Color.X) && float.IsFinite(l.Color.Y) && float.IsFinite(l.Color.Z));
                Assert.True(float.IsFinite(l.Direction.X) && float.IsFinite(l.Direction.Y) && float.IsFinite(l.Direction.Z));
                Assert.True(float.IsFinite(l.Intensity) && float.IsFinite(l.Range) && float.IsFinite(l.Radius));
                Assert.InRange(l.Position.X, aabbMin.X - 0.01f, aabbMax.X + 0.01f);
                Assert.InRange(l.Position.Y, aabbMin.Y - 0.01f, aabbMax.Y + 0.01f);
                Assert.InRange(l.Position.Z, aabbMin.Z - 0.01f, aabbMax.Z + 0.01f);
                Assert.True(l.Color.X > l.Color.Z, $"Expected warm blackbody VPL color (R > B), got {l.Color}");
                Assert.True(l.Intensity > 0f, $"Expected positive VPL intensity, got {l.Intensity}");
                Assert.True(l.Range > 0f, $"Expected positive VPL range, got {l.Range}");
            }
        }
        finally
        {
            hotVplsRb.Unmap(0, null);
        }

        // 2. Cold smoke-only injection after Reset -> expect vplCount == 0
        mgr.Reset();
        var coldInj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                new Vector3(2f, 6f, 2f),
                new Vector3(2f, 6f, 2f),
                radius: 1.0f,
                velDir: Vector3.UnitY,
                speed: 4f,
                soot: 2.5f,
                dust: 1.0f,
                temp: 0.0f,
                fuel: 0.0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 180),
        };

        for (var f = 0; f < 3; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
            mgr.StepLifecycle(camPos, pixelAngle, dt, coldInj, activeAct);

            var p = SparseFluidParamsGpu.Default(dt, (f + 1) * dt);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, coldInj);

            if (f == 2)
            {
                fluidPass.VplCountBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(coldCountRb, 0, fluidPass.VplCountBuffer.Resource, 0, 4);
                fluidPass.VplCountBuffer.Transition(cmd, ResourceStates.Common);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var coldCount = ReadStruct<uint>(coldCountRb);
        Assert.Equal(0u, coldCount);

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void SparseFluidPass_PauseVpls_ResetActivity_MovingObbClear_Reconfigure_AndVplCap()
    {
        using var device = FensalirDevice.CreateHeadless(128, 128, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var fluidPass = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Medium, frameRing.FrameCount, maxVpls: 2);

        var mgr = new SparseFluidBrickManager(SparseFluidQualityTier.Medium);
        var actScratch = new SparseFluidActivityGpu[mgr.Capacity];
        var camPos = new Vector3(2f, 6f, 16f);
        const float pixelAngle = 0.001f;
        const float dt = 1f / 60f;

        // Large hot fire overlapping multiple 8^3 sub-bricks (> 2) to test MaxVpls=2 cap
        var fireInj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                new Vector3(2f, 6f, 2f),
                new Vector3(2f, 6f, 2f),
                radius: 1.5f,
                velDir: Vector3.UnitY,
                speed: 4f,
                soot: 1.5f,
                dust: 0f,
                temp: 4.0f,
                fuel: 2.0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 220),
        };

        using var capCountRb = CreateReadback(device.Device, 4);
        using var pausedCountRb = CreateReadback(device.Device, 4);
        using var capVplsRb = CreateReadback(device.Device, (ulong)Unsafe.SizeOf<RestirLightGpu>() * 2);

        var lastSolvedSlot = 0;
        for (var f = 0; f < 4; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
            mgr.StepLifecycle(camPos, pixelAngle, dt, fireInj, activeAct);

            var p = SparseFluidParamsGpu.Default(dt, (f + 1) * dt, maxVpls: 2u);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, fireInj);
            lastSolvedSlot = slot.Index;

            if (f == 3)
            {
                fluidPass.VplCountBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(capCountRb, 0, fluidPass.VplCountBuffer.Resource, 0, 4);
                fluidPass.VplCountBuffer.Transition(cmd, ResourceStates.Common);

                fluidPass.VplBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(capVplsRb, 0, fluidPass.VplBuffer.Resource, 0, (ulong)Unsafe.SizeOf<RestirLightGpu>() * 2);
                fluidPass.VplBuffer.Transition(cmd, ResourceStates.Common);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // (a) simDt == 0f paused frame preserves active fire VPLs
        {
            var slot = frameRing.BeginFrame();
            mgr.StepLifecycle(camPos, pixelAngle, simDt: 0f, fireInj, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
            var p = SparseFluidParamsGpu.Default(simDt: 0f, elapsedSec: 4f * dt, maxVpls: 2u);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, fireInj);
            fluidPass.VplCountBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(pausedCountRb, 0, fluidPass.VplCountBuffer.Resource, 0, 4);
            fluidPass.VplCountBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        device.WaitForIdle();

        // (e) MaxVpls=2 cap + finiteness + (a) paused preservation
        Assert.Equal(2u, ReadStruct<uint>(capCountRb));
        Assert.Equal(2u, ReadStruct<uint>(pausedCountRb));
        var cappedVpls = capVplsRb.Map<RestirLightGpu>(0, 2);
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var l = cappedVpls[i];
                Assert.True(float.IsFinite(l.Position.X) && float.IsFinite(l.Position.Y) && float.IsFinite(l.Position.Z));
                Assert.True(float.IsFinite(l.Color.X) && float.IsFinite(l.Color.Y) && float.IsFinite(l.Color.Z));
                Assert.True(float.IsFinite(l.Intensity) && float.IsFinite(l.Range) && float.IsFinite(l.Radius));
                Assert.True(l.Color.X > l.Color.Z);
                Assert.True(l.Intensity > 0f && l.Range > 0f);
            }
        }
        finally
        {
            capVplsRb.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
        }

        // Verify TryConsumeActivity with empty destination does NOT discard the valid slot
        Assert.False(fluidPass.TryConsumeActivity(lastSolvedSlot, Span<SparseFluidActivityGpu>.Empty, out var emptyDstCnt));
        Assert.Equal(0, emptyDstCnt);
        Assert.True(fluidPass.TryConsumeActivity(lastSolvedSlot, actScratch, out var keptCnt) && keptCnt > 0);

        // (b) manager.Reset() invalidates any remaining unconsumed pre-reset activity slots on next RecordStep
        var otherUnconsumedSlot = (lastSolvedSlot + 1) % frameRing.FrameCount;
        mgr.Reset();
        {
            var slot = frameRing.BeginFrame();
            mgr.StepLifecycle(camPos, pixelAngle, dt, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
            var p = SparseFluidParamsGpu.Default(dt, 5f * dt, maxVpls: 2u);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, ReadOnlySpan<SparseFluidInjectorGpu>.Empty);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        device.WaitForIdle();
        Assert.False(fluidPass.TryConsumeActivity(otherUnconsumedSlot, actScratch, out var postResetCnt));
        Assert.Equal(0, postResetCnt);

        // (c) Moving an OBB away clears vacated voxels (divSolid.g < 1 AND vel == 0)
        // Reconfigure to Low first for compact readback, verifying (d) Reconfigure as well
        mgr.Reconfigure(SparseFluidQualityTier.Low);
        fluidPass.Reconfigure(SparseFluidQualityTier.Low);
        Assert.Equal(SparseFluidQualityTier.Low, fluidPass.CurrentTier);
        Assert.Equal(0u, fluidPass.ActiveBrickCount);
        Assert.Equal(0, mgr.ActiveBrickCount);

        var lowBudget = fluidPass.CurrentBudget;
        var rgbaFp = GetPlacedFootprint3D(
            Format.R16G16B16A16_Float, 8,
            (uint)lowBudget.AtlasTexelX, (uint)lowBudget.AtlasTexelY, (uint)lowBudget.AtlasTexelZ,
            out var rgbaBytes);
        var rgFp = GetPlacedFootprint3D(
            Format.R16G16_Float, 4,
            (uint)lowBudget.AtlasTexelX, (uint)lowBudget.AtlasTexelY, (uint)lowBudget.AtlasTexelZ,
            out var rgBytes);

        using var beforeMoveVelRb = CreateReadback(device.Device, rgbaBytes);
        using var beforeMoveDivRb = CreateReadback(device.Device, rgBytes);
        using var afterMoveVelRb = CreateReadback(device.Device, rgbaBytes);
        using var afterMoveDivRb = CreateReadback(device.Device, rgBytes);

        var moverCenter = new Vector3(2.0f, 6.0f, 2.0f);
        var moverHalf = new Vector3(0.6f, 0.6f, 0.6f);
        var moverVel = new Vector3(5.0f, 0.0f, 0.0f);
        var movingObbPresent = new[]
        {
            RigidDebrisObbColliderGpu.Create(moverCenter, moverHalf, Quaternion.Identity, moverVel, flags: 0u),
        };
        var movingObbGone = new[]
        {
            RigidDebrisObbColliderGpu.Create(new Vector3(500f, 6f, 500f), moverHalf, Quaternion.Identity, Vector3.Zero, flags: 0u),
        };

        // Step with moving OBB present (use simDt=0.001 so advection is minimal while solid voxelize stamps wallVel)
        {
            var slot = frameRing.BeginFrame();
            mgr.StepLifecycle(camPos, pixelAngle, dt, fireInj, ReadOnlySpan<SparseFluidActivityGpu>.Empty, movingObbPresent);
            var p = SparseFluidParamsGpu.Default(dt, 6f * dt, maxVpls: 2u);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, fireInj, movingObbPresent);
            CopyTexture3DToReadback(cmd, fluidPass.VelocityAtlas, beforeMoveVelRb, rgbaFp);
            CopyTexture3DToReadback(cmd, fluidPass.DivSolidAtlas, beforeMoveDivRb, rgFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Now move OBB far away and mark zone invalidated; step with empty injectors & simDt=1e-4?
        // Wait: SolidVoxelize runs before AdvectForces, and with simDt=1e-4 + no injectors, AdvectForces writes velOut.a=0,
        // and Project writes vel[0] = velOut. Checking immediately after RecordStep verifies vacated cells are cleared!
        var invalidated = new[] { new FluidBounds3D(new Vector3(-10f, -10f, -10f), new Vector3(20f, 20f, 20f)) };
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
            mgr.StepLifecycle(camPos, pixelAngle, 1e-4f, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, activeAct, movingObbGone, invalidated);
            var p = SparseFluidParamsGpu.Default(1e-4f, 6.0001f * dt, maxVpls: 2u);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fluidPass.RecordStep(cmd, slot.Index, mgr, in p, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, movingObbGone);
            CopyTexture3DToReadback(cmd, fluidPass.VelocityAtlas, afterMoveVelRb, rgbaFp);
            CopyTexture3DToReadback(cmd, fluidPass.DivSolidAtlas, afterMoveDivRb, rgFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        device.WaitForIdle();

        var beforeVels = ReadRgba16f3D(beforeMoveVelRb, rgbaFp, lowBudget.AtlasTexelX, lowBudget.AtlasTexelY, lowBudget.AtlasTexelZ);
        var beforeDivs = ReadRg16f3D(beforeMoveDivRb, rgFp, lowBudget.AtlasTexelX, lowBudget.AtlasTexelY, lowBudget.AtlasTexelZ);
        var afterVels = ReadRgba16f3D(afterMoveVelRb, rgbaFp, lowBudget.AtlasTexelX, lowBudget.AtlasTexelY, lowBudget.AtlasTexelZ);
        var afterDivs = ReadRg16f3D(afterMoveDivRb, rgFp, lowBudget.AtlasTexelX, lowBudget.AtlasTexelY, lowBudget.AtlasTexelZ);

        var checkedVacated = 0;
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
                        var worldP = origin + new Vector3(lx + 0.5f, ly + 0.5f, lz + 0.5f) * dx;
                        if (MathF.Abs(worldP.X - moverCenter.X) <= 0.4f &&
                            MathF.Abs(worldP.Y - moverCenter.Y) <= 0.4f &&
                            MathF.Abs(worldP.Z - moverCenter.Z) <= 0.4f)
                        {
                            var tx = (int)meta.AtlasX + 1 + lx;
                            var ty = (int)meta.AtlasY + 1 + ly;
                            var tz = (int)meta.AtlasZ + 1 + lz;
                            var idx = (tz * lowBudget.AtlasTexelY + ty) * lowBudget.AtlasTexelX + tx;

                            Assert.True(beforeDivs[idx].Y >= 63.5f, "Expected OBB interior solid before moving away.");
                            Assert.True(beforeVels[idx].X > 1.0f, $"Expected wallVel.x > 1.0 before moving away, got {beforeVels[idx]}");

                            Assert.True(afterDivs[idx].Y < 1.0f, $"Expected vacated cell divSolid.g < 1 after OBB moved away, got {afterDivs[idx].Y}");
                            Assert.True(MathF.Abs(afterVels[idx].X) < 0.25f && MathF.Abs(afterVels[idx].W) < 0.01f,
                                $"Expected vacated cell ghost wallVel & solidAlpha cleared, got {afterVels[idx]}");
                            checkedVacated++;
                        }
                    }
                }
            }
        }
        Assert.True(checkedVacated > 0, "Expected at least one vacated OBB cell checked.");

        AssertNoDebugErrors(device);
    }

    private static (float ComY, float TotalSoot, float TotalFuel, float MaxVy) MeasureScalarStats(
        Vector4[] scalarAtlas,
        Vector4[] velAtlas,
        SparseFluidQualityBudget budget,
        SparseFluidBrickManager mgr,
        SparseFluidBrickMetaGpu fallbackMeta)
    {
        var weightedY = 0f;
        var weightSum = 0f;
        var totalSoot = 0f;
        var totalFuel = 0f;
        var maxVy = float.NegativeInfinity;

        var activeIds = mgr.ActiveBrickIds;
        if (activeIds.IsEmpty)
        {
            return (0f, 0f, 0f, 0f);
        }

        foreach (var s in activeIds)
        {
            var meta = mgr.BrickMetas[(int)s];
            var dx = meta.VoxelSize > 0f ? meta.VoxelSize : fallbackMeta.VoxelSize;
            for (var lz = 0; lz < 16; lz++)
            {
                for (var ly = 0; ly < 16; ly++)
                {
                    for (var lx = 0; lx < 16; lx++)
                    {
                        var tx = (int)meta.AtlasX + 1 + lx;
                        var ty = (int)meta.AtlasY + 1 + ly;
                        var tz = (int)meta.AtlasZ + 1 + lz;
                        var idx = (tz * budget.AtlasTexelY + ty) * budget.AtlasTexelX + tx;
                        var sc = scalarAtlas[idx];
                        var v = velAtlas[idx];

                        Assert.True(float.IsFinite(sc.X) && float.IsFinite(sc.Y) && float.IsFinite(sc.Z) && float.IsFinite(sc.W));
                        Assert.True(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z));

                        var worldY = meta.WorldOriginY + (ly + 0.5f) * dx;
                        var mass = MathF.Max(0f, sc.X + sc.Y + sc.Z + sc.W);
                        weightedY += mass * worldY;
                        weightSum += mass;
                        totalSoot += sc.X;
                        totalFuel += sc.W;
                        if (v.Y > maxVy)
                        {
                            maxVy = v.Y;
                        }
                    }
                }
            }
        }

        return (weightSum > 1e-6f ? weightedY / weightSum : 0f, totalSoot, totalFuel, maxVy);
    }

    private static (D3D12TrackedResource Tex, BindlessSrv Srv, ID3D12Resource Upload, PlacedSubresourceFootPrint Fp) CreateRawDemTexture(
        ID3D12Device device,
        BindlessHeap bindless,
        uint res,
        Func<float, float, float> heightFn,
        float mapSizeM)
    {
        var desc = ResourceDescription.Texture2D(Format.R32_Float, res, res, 1, 1);
        var tex = new D3D12TrackedResource(
            device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.Common),
            ResourceStates.Common,
            "TestFluidDem");
        var srv = bindless.AllocateSrv(tex.Resource, new ShaderResourceViewDescription
        {
            Format = Format.R32_Float,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });

        var rowPitch = ((res * 4u) + 255u) & ~255u;
        var upload = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer((ulong)rowPitch * res),
            ResourceStates.GenericRead);

        var half = mapSizeM * 0.5f;
        var span = upload.Map<byte>(0, (int)(rowPitch * res));
        try
        {
            for (var z = 0u; z < res; z++)
            {
                var wz = -half + (z / (float)(res - 1u)) * mapSizeM;
                var row = MemoryMarshal.Cast<byte, float>(span.Slice((int)(z * rowPitch), (int)(res * 4)));
                for (var x = 0u; x < res; x++)
                {
                    var wx = -half + (x / (float)(res - 1u)) * mapSizeM;
                    row[(int)x] = heightFn(wx, wz);
                }
            }
        }
        finally
        {
            upload.Unmap(0, null);
        }

        var fp = new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(Format.R32_Float, res, res, 1, rowPitch),
        };
        return (tex, srv, upload, fp);
    }

    private static void AssertNoDebugErrors(FensalirDevice device)
    {
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 debug/GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes)
        => device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static PlacedSubresourceFootPrint GetPlacedFootprint3D(
        Format format,
        uint bytesPerTexel,
        uint width,
        uint height,
        uint depth,
        out ulong totalBytes)
    {
        var rowPitch = ((width * bytesPerTexel) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height * depth;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, depth, rowPitch),
        };
    }

    private static void CopyTexture3DToReadback(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource src,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint fp)
    {
        var prevState = src.State;
        src.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(readback, fp), 0, 0, 0, new TextureCopyLocation(src.Resource, 0), null);
        src.Transition(cmd, prevState == ResourceStates.CopySource ? ResourceStates.Common : prevState);
    }

    private static T ReadStruct<T>(ID3D12Resource readback) where T : unmanaged
    {
        var span = readback.Map<T>(0, 1);
        try
        {
            return span[0];
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static Vector4[] ReadRgba16f3D(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height, int depth)
    {
        var result = new Vector4[width * height * depth];
        var pitch = (int)fp.Footprint.RowPitch;
        var sliceBytes = pitch * height;
        var span = readback.Map<byte>(0, sliceBytes * depth);
        try
        {
            for (var z = 0; z < depth; z++)
            {
                for (var y = 0; y < height; y++)
                {
                    var row = MemoryMarshal.Cast<byte, Half>(span.Slice(z * sliceBytes + y * pitch, width * 8));
                    var dstBase = (z * height + y) * width;
                    for (var x = 0; x < width; x++)
                    {
                        result[dstBase + x] = new Vector4(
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
            readback.Unmap(0, null);
        }
        return result;
    }

    private static Vector2[] ReadRg16f3D(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height, int depth)
    {
        var result = new Vector2[width * height * depth];
        var pitch = (int)fp.Footprint.RowPitch;
        var sliceBytes = pitch * height;
        var span = readback.Map<byte>(0, sliceBytes * depth);
        try
        {
            for (var z = 0; z < depth; z++)
            {
                for (var y = 0; y < height; y++)
                {
                    var row = MemoryMarshal.Cast<byte, Half>(span.Slice(z * sliceBytes + y * pitch, width * 4));
                    var dstBase = (z * height + y) * width;
                    for (var x = 0; x < width; x++)
                    {
                        result[dstBase + x] = new Vector2((float)row[x * 2 + 0], (float)row[x * 2 + 1]);
                    }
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
