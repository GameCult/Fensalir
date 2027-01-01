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
public sealed class Cut5bFireworksTests
{
    [Fact]
    [Trait("Category", "Cpu")]
    public void GpuLayouts_MatchExactStrideAndOffsets()
    {
        Assert.Equal(64, Marshal.SizeOf<FireworksParticleGpu>());
        Assert.Equal(64, Unsafe.SizeOf<FireworksParticleGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<FireworksParticleGpu>(nameof(FireworksParticleGpu.Position)));
        Assert.Equal(12, (int)Marshal.OffsetOf<FireworksParticleGpu>(nameof(FireworksParticleGpu.Age)));
        Assert.Equal(16, (int)Marshal.OffsetOf<FireworksParticleGpu>(nameof(FireworksParticleGpu.Velocity)));
        Assert.Equal(28, (int)Marshal.OffsetOf<FireworksParticleGpu>(nameof(FireworksParticleGpu.MaxLife)));
        Assert.Equal(32, (int)Marshal.OffsetOf<FireworksParticleGpu>(nameof(FireworksParticleGpu.Color)));
        Assert.Equal(44, (int)Marshal.OffsetOf<FireworksParticleGpu>(nameof(FireworksParticleGpu.InitTemp)));
        Assert.Equal(48, (int)Marshal.OffsetOf<FireworksParticleGpu>(nameof(FireworksParticleGpu.BaseSizeM)));
        Assert.Equal(52, (int)Marshal.OffsetOf<FireworksParticleGpu>(nameof(FireworksParticleGpu.Drag)));
        Assert.Equal(56, (int)Marshal.OffsetOf<FireworksParticleGpu>(nameof(FireworksParticleGpu.Subtype)));
        Assert.Equal(60, (int)Marshal.OffsetOf<FireworksParticleGpu>(nameof(FireworksParticleGpu.PackedSeeds)));

        Assert.Equal(48, Marshal.SizeOf<FireworksStepParamsGpu>());
        Assert.Equal(48, Unsafe.SizeOf<FireworksStepParamsGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<FireworksStepParamsGpu>(nameof(FireworksStepParamsGpu.DeltaTime)));
        Assert.Equal(4, (int)Marshal.OffsetOf<FireworksStepParamsGpu>(nameof(FireworksStepParamsGpu.SimTime)));
        Assert.Equal(8, (int)Marshal.OffsetOf<FireworksStepParamsGpu>(nameof(FireworksStepParamsGpu.WindX)));
        Assert.Equal(12, (int)Marshal.OffsetOf<FireworksStepParamsGpu>(nameof(FireworksStepParamsGpu.WindZ)));
        Assert.Equal(16, (int)Marshal.OffsetOf<FireworksStepParamsGpu>(nameof(FireworksStepParamsGpu.EmitCount)));
        Assert.Equal(20, (int)Marshal.OffsetOf<FireworksStepParamsGpu>(nameof(FireworksStepParamsGpu.RingCursor)));
        Assert.Equal(24, (int)Marshal.OffsetOf<FireworksStepParamsGpu>(nameof(FireworksStepParamsGpu.Capacity)));
        Assert.Equal(28, (int)Marshal.OffsetOf<FireworksStepParamsGpu>(nameof(FireworksStepParamsGpu.ActiveCount)));
        Assert.Equal(32, (int)Marshal.OffsetOf<FireworksStepParamsGpu>(nameof(FireworksStepParamsGpu.ClearCount)));
        Assert.Equal(44, (int)Marshal.OffsetOf<FireworksStepParamsGpu>(nameof(FireworksStepParamsGpu.Pad2)));

        Assert.Equal(16, Marshal.SizeOf<GpuParticleIndirectArgs>());
        Assert.Equal(16, Unsafe.SizeOf<GpuParticleIndirectArgs>());
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PackSeeds_AndAllSevenFactories_PreserveRangesAndSubtypes()
    {
        var p0 = new FireworksParticleGpu { PackedSeeds = FireworksParticleGpu.PackSeeds(0f, 1f) };
        Assert.Equal(0f, p0.UnpackSeed01(), precision: 4);
        Assert.Equal(1f, p0.UnpackSizeRand(), precision: 4);

        var pMid = new FireworksParticleGpu { PackedSeeds = FireworksParticleGpu.PackSeeds(0.25f, 0.75f) };
        Assert.InRange(pMid.UnpackSeed01(), 0.249f, 0.251f);
        Assert.InRange(pMid.UnpackSizeRand(), 0.749f, 0.751f);

        var pClamp = new FireworksParticleGpu { PackedSeeds = FireworksParticleGpu.PackSeeds(-2.5f, 4.2f) };
        Assert.Equal(0f, pClamp.UnpackSeed01(), precision: 4);
        Assert.Equal(1f, pClamp.UnpackSizeRand(), precision: 4);

        var pos = new Vector3(1f, 80f, -3f);
        var vel = new Vector3(10f, 20f, -5f);
        var primary = FireworksParticleGpu.CreatePrimaryStar(pos, vel, initTemp: 2.0f, baseSizeM: 0.001f, maxLifeSec: 0.001f, drag: 20f);
        var trail = FireworksParticleGpu.CreateTrailGlitter(pos, vel);
        var comet = FireworksParticleGpu.CreateMortarComet(pos, vel);
        var strobe = FireworksParticleGpu.CreateStrobeStar(pos, vel);
        var dragon = FireworksParticleGpu.CreateDragonEgg(pos, vel);
        var mine = FireworksParticleGpu.CreateGroundMine(pos, vel);
        var halo = FireworksParticleGpu.CreateBurstFlashHalo(pos);

        Assert.Equal((uint)FireworksSubtype.PrimaryStar, primary.Subtype);
        Assert.Equal(1.0f, primary.InitTemp);
        Assert.Equal(0.05f, primary.BaseSizeM);
        Assert.Equal(0.04f, primary.MaxLife);
        Assert.Equal(9.5f, primary.Drag);
        Assert.Equal(0f, primary.Age);

        Assert.Equal((uint)FireworksSubtype.TrailGlitter, trail.Subtype);
        Assert.Equal((uint)FireworksSubtype.MortarComet, comet.Subtype);
        Assert.Equal((uint)FireworksSubtype.StrobeStar, strobe.Subtype);
        Assert.Equal((uint)FireworksSubtype.DragonEggCrackle, dragon.Subtype);
        Assert.Equal((uint)FireworksSubtype.GroundMine, mine.Subtype);
        Assert.Equal((uint)FireworksSubtype.BurstFlashHalo, halo.Subtype);
        Assert.Equal(Vector3.UnitY, halo.Velocity);
        Assert.Equal(0f, halo.Drag);

        // NaN / Infinity sanitization in PackSeeds and Create* factories
        var pNonFinite = new FireworksParticleGpu
        {
            PackedSeeds = FireworksParticleGpu.PackSeeds(float.NaN, float.PositiveInfinity),
        };
        Assert.True(float.IsFinite(pNonFinite.UnpackSeed01()));
        Assert.True(float.IsFinite(pNonFinite.UnpackSizeRand()));
        Assert.InRange(pNonFinite.UnpackSeed01(), 0f, 1f);
        Assert.InRange(pNonFinite.UnpackSizeRand(), 0f, 1f);

        var nanStar = FireworksParticleGpu.CreatePrimaryStar(
            new Vector3(float.NaN, float.PositiveInfinity, float.NegativeInfinity),
            new Vector3(float.NegativeInfinity, float.NaN, 5f),
            color: new Vector3(float.NaN, 1f, float.PositiveInfinity),
            baseSizeM: float.NaN,
            maxLifeSec: float.PositiveInfinity,
            drag: float.NaN,
            initTemp: float.NegativeInfinity,
            seed01: float.NaN,
            sizeRand: float.PositiveInfinity);
        Assert.True(float.IsFinite(nanStar.Position.X) && float.IsFinite(nanStar.Position.Y) && float.IsFinite(nanStar.Position.Z));
        Assert.True(float.IsFinite(nanStar.Velocity.X) && float.IsFinite(nanStar.Velocity.Y) && float.IsFinite(nanStar.Velocity.Z));
        Assert.True(float.IsFinite(nanStar.Color.X) && float.IsFinite(nanStar.Color.Y) && float.IsFinite(nanStar.Color.Z));
        Assert.True(float.IsFinite(nanStar.MaxLife) && nanStar.MaxLife >= 0.04f);
        Assert.True(float.IsFinite(nanStar.InitTemp) && nanStar.InitTemp >= 0.05f && nanStar.InitTemp <= 1.0f);
        Assert.True(float.IsFinite(nanStar.BaseSizeM) && nanStar.BaseSizeM >= 0.05f);
        Assert.True(float.IsFinite(nanStar.Drag) && nanStar.Drag >= 0f && nanStar.Drag <= 9.5f);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void Constructor_ValidatesBounds()
    {
        Assert.Throws<ArgumentNullException>(() => new FireworksPass(null!, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => FireworksPass.ValidateConstructorArgs(0, 64, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => FireworksPass.ValidateConstructorArgs(1, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => FireworksPass.ValidateConstructorArgs(1, FireworksPass.MaxDispatchableCapacity + 1, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => FireworksPass.ValidateConstructorArgs(1, 64, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FireworksPass.ValidateConstructorArgs(1, 64, 65));
        Assert.Equal(1_048_576u, FireworksPass.MaxCapacity);
        Assert.Equal(262_144u, FireworksPass.RealtimeCapacity);
        Assert.Equal(65_536u, FireworksPass.DefaultMaxEmitsPerFrame);
        Assert.Equal(4_194_240u, FireworksPass.MaxDispatchableCapacity);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Dxc_CompilesAllFireworksShaders_Sm66()
    {
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
        var compiler = new DxcShaderCompiler();

        var clearCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "FireworksStep.cs.hlsl"), "ClearParticles", DxcShaderCompiler.DefaultComputeProfile);
        var emitCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "FireworksStep.cs.hlsl"), "EmitParticles", DxcShaderCompiler.DefaultComputeProfile);
        var stepCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "FireworksStep.cs.hlsl"), "StepAndCompact", DxcShaderCompiler.DefaultComputeProfile);
        var vs = compiler.LoadOrCompile(Path.Combine(shaderDir, "Fireworks.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
        var ps = compiler.LoadOrCompile(Path.Combine(shaderDir, "Fireworks.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

        Assert.True(clearCs.Length > 0);
        Assert.True(emitCs.Length > 0);
        Assert.True(stepCs.Length > 0);
        Assert.True(vs.Length > 0);
        Assert.True(ps.Length > 0);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void FullOneMillionSlot_WaveCompaction_AndExpiry_ZeroGbvErrors()
    {
        const uint w = 128;
        const uint h = 128;
        const int batchCount = (int)FireworksPass.DefaultMaxEmitsPerFrame; // 65,536

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var fireworks = new FireworksPass(
            device,
            bindless,
            frameCount: frameRing.FrameCount,
            maxParticles: FireworksPass.MaxCapacity,
            maxEmitsPerFrame: FireworksPass.DefaultMaxEmitsPerFrame);

        Assert.Throws<ArgumentOutOfRangeException>(() => new FireworksPass(device, bindless, frameCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FireworksPass(device, bindless, maxParticles: 0, maxEmitsPerFrame: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FireworksPass(device, bindless, maxParticles: FireworksPass.MaxDispatchableCapacity + 1, maxEmitsPerFrame: 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FireworksPass(device, bindless, maxParticles: 64, maxEmitsPerFrame: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FireworksPass(device, bindless, maxParticles: 64, maxEmitsPerFrame: 65));

        var spawns = new FireworksParticleGpu[batchCount];
        for (var i = 0; i < batchCount; i++)
        {
            var angle = (i / (float)batchCount) * MathF.Tau;
            var dir = new Vector3(MathF.Cos(angle), 0.35f + ((i % 7) - 3) * 0.1f, MathF.Sin(angle));
            var subtype = (FireworksSubtype)(i % 7);
            var seed = (i % 97) / 96f;
            var sizeR = (i % 53) / 52f;
            spawns[i] = subtype switch
            {
                FireworksSubtype.PrimaryStar => FireworksParticleGpu.CreatePrimaryStar(new Vector3(0f, 80f, 0f), dir * 90f, maxLifeSec: 1.0f, seed01: seed, sizeRand: sizeR),
                FireworksSubtype.TrailGlitter => FireworksParticleGpu.CreateTrailGlitter(new Vector3(0f, 80f, 0f), dir * 60f, maxLifeSec: 1.0f, seed01: seed, sizeRand: sizeR),
                FireworksSubtype.MortarComet => FireworksParticleGpu.CreateMortarComet(new Vector3(0f, 20f, 0f), new Vector3(0f, 80f, 0f), maxLifeSec: 1.0f, seed01: seed, sizeRand: sizeR),
                FireworksSubtype.StrobeStar => FireworksParticleGpu.CreateStrobeStar(new Vector3(0f, 80f, 0f), dir * 75f, maxLifeSec: 1.0f, seed01: seed, sizeRand: sizeR),
                FireworksSubtype.DragonEggCrackle => FireworksParticleGpu.CreateDragonEgg(new Vector3(0f, 80f, 0f), dir * 70f, maxLifeSec: 1.0f, seed01: seed, sizeRand: sizeR),
                FireworksSubtype.GroundMine => FireworksParticleGpu.CreateGroundMine(new Vector3(0f, 2f, 0f), dir * 45f, maxLifeSec: 1.0f, seed01: seed, sizeRand: sizeR),
                _ => FireworksParticleGpu.CreateBurstFlashHalo(new Vector3(0f, 80f, 0f), maxLifeSec: 1.0f, seed01: seed, sizeRand: sizeR),
            };
        }

        var argsSize = (ulong)Unsafe.SizeOf<GpuParticleIndirectArgs>();
        var aliveSampleBytes = (ulong)sizeof(uint) * (ulong)batchCount;
        using var argsRbAlive = CreateReadback(device.Device, argsSize);
        using var argsRbExpired = CreateReadback(device.Device, argsSize);
        using var aliveRb = CreateReadback(device.Device, aliveSampleBytes);

        // Emit 65,536 particles across all 7 subtypes into the 1M-slot pool and step 4 frames (t = 0.08s).
        for (var f = 0; f < 4; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            var batch = f == 0 ? spawns.AsSpan() : ReadOnlySpan<FireworksParticleGpu>.Empty;
            fireworks.RecordStep(cmd, slot.Index, batch, deltaTime: 0.02f, simTime: (f + 1) * 0.02f, windXZ: new Vector2(3.0f, -1.5f));

            if (f == 0)
            {
                var overflow = new FireworksParticleGpu[(int)FireworksPass.DefaultMaxEmitsPerFrame + 1];
                Assert.Throws<ArgumentOutOfRangeException>(() =>
                    fireworks.RecordStep(cmd, slot.Index, overflow, deltaTime: 0.01f, simTime: 0.01f));
            }

            if (f == 3)
            {
                fireworks.IndirectArgsBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(argsRbAlive, 0, fireworks.IndirectArgsBuffer.Resource, 0, argsSize);
                fireworks.IndirectArgsBuffer.Transition(cmd, ResourceStates.Common);

                fireworks.AliveIndicesBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(aliveRb, 0, fireworks.AliveIndicesBuffer.Resource, 0, aliveSampleBytes);
                fireworks.AliveIndicesBuffer.Transition(cmd, ResourceStates.Common);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Step past maxLife (1.0s) so wave compaction drops alive count to 0.
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fireworks.RecordStep(cmd, slot.Index, ReadOnlySpan<FireworksParticleGpu>.Empty, deltaTime: 1.5f, simTime: 2.0f);
            fireworks.IndirectArgsBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(argsRbExpired, 0, fireworks.IndirectArgsBuffer.Resource, 0, argsSize);
            fireworks.IndirectArgsBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var aliveArgs = ReadIndirectArgs(argsRbAlive);
        var expiredArgs = ReadIndirectArgs(argsRbExpired);
        Assert.Equal(6u, aliveArgs.VertexCountPerInstance);
        Assert.Equal((uint)batchCount, aliveArgs.InstanceCount);
        Assert.Equal(0u, expiredArgs.InstanceCount);

        // Verify wave-compacted AliveIndices contains every index in [0, batchCount) once.
        var seen = new bool[batchCount];
        var indices = aliveRb.Map<uint>(0, batchCount);
        try
        {
            for (var i = 0; i < batchCount; i++)
            {
                var poolIdx = indices[i];
                Assert.True(poolIdx < (uint)batchCount, $"Out-of-range compacted index {poolIdx}");
                Assert.False(seen[poolIdx], $"Duplicate compacted index {poolIdx} at slot {i}");
                seen[poolIdx] = true;
            }
        }
        finally
        {
            aliveRb.Unmap(0, null);
        }

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void PhysicsAndRingWrap_MatchRtdSpec()
    {
        const uint w = 64;
        const uint h = 64;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);

        var argsSize = (ulong)Unsafe.SizeOf<GpuParticleIndirectArgs>();

        // 1. Ring wraparound (cap = 64, maxEmits = 64, emit = 100 across two steps of 60 + 40).
        const uint wrapCap = 64;
        using var wrapPass = new FireworksPass(device, bindless, frameCount: frameRing.FrameCount, maxParticles: wrapCap, maxEmitsPerFrame: wrapCap);
        using var wrapArgsRb = CreateReadback(device.Device, argsSize);

        var batchA = new FireworksParticleGpu[60];
        var batchB = new FireworksParticleGpu[40];
        for (var i = 0; i < batchA.Length; i++)
        {
            batchA[i] = FireworksParticleGpu.CreatePrimaryStar(Vector3.Zero, Vector3.UnitY * 10f, maxLifeSec: 2.0f);
        }
        for (var i = 0; i < batchB.Length; i++)
        {
            batchB[i] = FireworksParticleGpu.CreatePrimaryStar(Vector3.UnitX * 5f, Vector3.UnitY * 10f, maxLifeSec: 2.0f);
        }

        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            wrapPass.RecordStep(cmd, slot.Index, batchA, deltaTime: 0.02f, simTime: 0.02f);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            wrapPass.RecordStep(cmd, slot.Index, batchB, deltaTime: 0.02f, simTime: 0.04f);
            wrapPass.IndirectArgsBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(wrapArgsRb, 0, wrapPass.IndirectArgsBuffer.Resource, 0, argsSize);
            wrapPass.IndirectArgsBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 2. Per-subtype physics: wind, gravity ordering (TrailGlitter vs GroundMine), BurstFlashHalo anchor, DragonEgg late crackle, Clear().
        const uint physCap = 16;
        using var physPass = new FireworksPass(device, bindless, frameCount: frameRing.FrameCount, maxParticles: physCap, maxEmitsPerFrame: 16);
        var stateBytes = (ulong)Unsafe.SizeOf<FireworksParticleGpu>() * physCap;
        using var earlyStateRb = CreateReadback(device.Device, stateBytes);
        using var lateStateRb = CreateReadback(device.Device, stateBytes);
        using var clearedStateRb = CreateReadback(device.Device, stateBytes);
        using var clearedArgsRb = CreateReadback(device.Device, argsSize);

        var haloAnchor = new Vector3(10f, 80f, -5f);
        var physSpawns = new[]
        {
            // 0: TrailGlitter (grav = 9.5)
            FireworksParticleGpu.CreateTrailGlitter(new Vector3(0f, 50f, 0f), new Vector3(0f, 20f, 0f), drag: 1.0f, maxLifeSec: 3.0f, seed01: 0.25f),
            // 1: GroundMine (grav = 14.0)
            FireworksParticleGpu.CreateGroundMine(new Vector3(0f, 50f, 0f), new Vector3(0f, 20f, 0f), drag: 1.0f, maxLifeSec: 3.0f, seed01: 0.25f),
            // 2: BurstFlashHalo (anchored)
            FireworksParticleGpu.CreateBurstFlashHalo(haloAnchor, radiusM: 24f, maxLifeSec: 3.0f),
            // 3: DragonEggCrackle A (maxLife = 0.8s; crackle starts after ageNorm > 0.45 => age > 0.36s)
            FireworksParticleGpu.CreateDragonEgg(new Vector3(0f, 50f, 0f), new Vector3(0f, 20f, 0f), drag: 0.5f, maxLifeSec: 0.8f, seed01: 0.15f),
            // 4: DragonEggCrackle B (different seed)
            FireworksParticleGpu.CreateDragonEgg(new Vector3(0f, 50f, 0f), new Vector3(0f, 20f, 0f), drag: 0.5f, maxLifeSec: 0.8f, seed01: 0.85f),
        };

        // Early phase: 4 steps of 0.05s => age = 0.20s (ageNorm = 0.25 <= 0.45 for DragonEgg) with strong wind.
        var wind = new Vector2(18f, -12f);
        for (var f = 0; f < 4; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var batch = f == 0 ? physSpawns.AsSpan() : ReadOnlySpan<FireworksParticleGpu>.Empty;
            physPass.RecordStep(cmd, slot.Index, batch, deltaTime: 0.05f, simTime: (f + 1) * 0.05f, windXZ: wind);
            if (f == 3)
            {
                physPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(earlyStateRb, 0, physPass.StateBuffer.Resource, 0, stateBytes);
                physPass.StateBuffer.Transition(cmd, ResourceStates.Common);
            }
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Late phase: 7 more steps of 0.05s => age = 0.55s (ageNorm = 0.6875 > 0.45 for DragonEgg) with zero wind.
        for (var f = 0; f < 7; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            physPass.RecordStep(cmd, slot.Index, ReadOnlySpan<FireworksParticleGpu>.Empty, deltaTime: 0.05f, simTime: 0.20f + (f + 1) * 0.05f, windXZ: Vector2.Zero);
            if (f == 6)
            {
                physPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(lateStateRb, 0, physPass.StateBuffer.Resource, 0, stateBytes);
                physPass.StateBuffer.Transition(cmd, ResourceStates.Common);
            }
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Clear() zeroes GPU state and resets IndirectArgs.InstanceCount to 0 even with deltaTime == 0f.
        physPass.Clear();
        Assert.Equal(0u, physPass.HighWaterMark);
        Assert.Equal(0u, physPass.WriteCursor);
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            physPass.RecordStep(cmd, slot.Index, ReadOnlySpan<FireworksParticleGpu>.Empty, deltaTime: 0f, simTime: 1.0f);
            physPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(clearedStateRb, 0, physPass.StateBuffer.Resource, 0, stateBytes);
            physPass.StateBuffer.Transition(cmd, ResourceStates.Common);
            physPass.IndirectArgsBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(clearedArgsRb, 0, physPass.IndirectArgsBuffer.Resource, 0, argsSize);
            physPass.IndirectArgsBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var wrapArgs = ReadIndirectArgs(wrapArgsRb);
        Assert.Equal(wrapCap, wrapArgs.InstanceCount);

        var earlyStates = earlyStateRb.Map<FireworksParticleGpu>(0, (int)physCap);
        var lateStates = lateStateRb.Map<FireworksParticleGpu>(0, (int)physCap);
        var clearedStates = clearedStateRb.Map<FireworksParticleGpu>(0, (int)physCap);
        try
        {
            // Wind drifted TrailGlitter in (+X, -Z)
            Assert.True(earlyStates[0].Position.X > 0.1f, $"Expected +X wind drift, got x={earlyStates[0].Position.X}");
            Assert.True(earlyStates[0].Position.Z < -0.05f, $"Expected -Z wind drift, got z={earlyStates[0].Position.Z}");

            // TrailGlitter (grav 9.5) stays higher than GroundMine (grav 14.0)
            Assert.True(
                earlyStates[0].Position.Y > earlyStates[1].Position.Y,
                $"Expected TrailGlitter y ({earlyStates[0].Position.Y}) > GroundMine y ({earlyStates[1].Position.Y})");

            // BurstFlashHalo stays anchored at spawn position
            Assert.Equal(haloAnchor, earlyStates[2].Position);
            Assert.Equal(haloAnchor, lateStates[2].Position);
            Assert.Equal(Vector3.UnitY, lateStates[2].Velocity);

            // DragonEggCrackle A & B diverge laterally after ageNorm > 0.45
            var lateLateralDelta = Vector2.Distance(
                new Vector2(lateStates[3].Velocity.X, lateStates[3].Velocity.Z),
                new Vector2(lateStates[4].Velocity.X, lateStates[4].Velocity.Z));
            Assert.True(lateLateralDelta > 0.1f, $"Expected DragonEgg late crackle divergence > 0.1, got {lateLateralDelta}");

            for (var i = 0; i < (int)physCap; i++)
            {
                Assert.Equal(0f, clearedStates[i].MaxLife);
            }
        }
        finally
        {
            earlyStateRb.Unmap(0, null);
            lateStateRb.Unmap(0, null);
            clearedStateRb.Unmap(0, null);
        }

        var clearedArgs = ReadIndirectArgs(clearedArgsRb);
        Assert.Equal(0u, clearedArgs.InstanceCount);

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void AdditiveHdrDraw_ChrysanthemumCometAndHalo_PreservesAlphaAndHdrRadiance()
    {
        const uint w = 320;
        const uint h = 180;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var fireworks = new FireworksPass(device, bindless, frameCount: frameRing.FrameCount, maxParticles: 4096, maxEmitsPerFrame: 1024);

        var burstCenter = new Vector3(0f, 80f, 0f);
        var stars = new List<FireworksParticleGpu>(200);
        const int starCount = 120;
        for (var i = 0; i < starCount; i++)
        {
            var y = 1f - ((i + 0.5f) / starCount) * 2f;
            var r = MathF.Sqrt(MathF.Max(0f, 1f - y * y));
            var theta = i * 2.39996323f;
            var dir = new Vector3(MathF.Cos(theta) * r, y, MathF.Sin(theta) * r);

            // Outer ring alternating saturated crimson and cyan stars
            var color = (i % 2 == 0)
                ? new Vector3(1.0f, 0.08f, 0.05f)
                : new Vector3(0.05f, 0.85f, 1.0f);
            stars.Add(FireworksParticleGpu.CreatePrimaryStar(
                burstCenter,
                dir * 120f,
                color: color,
                baseSizeM: 1.6f,
                maxLifeSec: 2.5f,
                drag: 1.2f,
                seed01: (i % 31) / 30f,
                sizeRand: (i % 19) / 18f));
        }
        // Ascending gold mortar comet below burst
        stars.Add(FireworksParticleGpu.CreateMortarComet(
            new Vector3(0f, 52f, 0f),
            new Vector3(0f, 55f, 0f),
            color: new Vector3(1.0f, 0.88f, 0.45f),
            baseSizeM: 2.2f,
            maxLifeSec: 0.8f));

        // Frame 2 burst flash halo for peak additive HDR radiance at center
        var haloBatch = new[]
        {
            FireworksParticleGpu.CreateBurstFlashHalo(
                burstCenter,
                color: new Vector3(1.0f, 0.72f, 0.35f),
                radiusM: 28f,
                maxLifeSec: 0.20f),
        };

        var camPos = new Vector3(0f, 65f, 135f);
        var target = new Vector3(0f, 75f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)w / h, 0.25f, 1000f);
        var viewProj = view * proj;

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);

        // Step 3 frames (t = 0.09s) so stars fly well outside the central halo and pass birthFade.
        for (var f = 0; f < 3; f++)
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            var batch = f switch
            {
                0 => CollectionsMarshal.AsSpan(stars),
                2 => haloBatch.AsSpan(),
                _ => ReadOnlySpan<FireworksParticleGpu>.Empty,
            };
            var simTime = (f + 1) * 0.03f;
            fireworks.RecordStep(cmd, slot.Index, batch, deltaTime: 0.03f, simTime: simTime);

            if (f == 2)
            {
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                fireworks.RecordDraw(cmd, camSrv, pbrPass, simTime: simTime);
                CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var pixels = ReadRgba16F(hdrRb, hdrFp, (int)w, (int)h);
        var peakHdr = 0f;
        var crimsonPixels = 0;
        var cyanPixels = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var r = pixels[i + 0];
            var g = pixels[i + 1];
            var b = pixels[i + 2];
            var a = pixels[i + 3];
            Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) && float.IsFinite(a));
            Assert.InRange(a, 0.99f, 1.01f);

            var maxC = MathF.Max(r, MathF.Max(g, b));
            if (maxC > peakHdr)
            {
                peakHdr = maxC;
            }
            if (r > 0.5f && r > b * 2.0f)
            {
                crimsonPixels++;
            }
            if (b > 0.5f && b > r * 2.0f)
            {
                cyanPixels++;
            }
        }

        Assert.True(peakHdr > 10.0f, $"Expected additive HDR burst flash peak > 10.0, got {peakHdr:F3}");
        Assert.True(crimsonPixels > 10, $"Expected saturated crimson outer stars (> 10 px), got {crimsonPixels}");
        Assert.True(cyanPixels > 10, $"Expected saturated cyan outer stars (> 10 px), got {cyanPixels}");

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void PartialFinalWave_RestoreToCommonFalse_AndDepthOcclusion_ZeroGbvErrors()
    {
        const uint w = 128;
        const uint h = 128;
        const int partialCount = 137; // 2 * 64 + 9 (partial final wave on both 32-wide and 64-wide GPUs)

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var fireworks = new FireworksPass(device, bindless, frameCount: frameRing.FrameCount, maxParticles: 256, maxEmitsPerFrame: 256);

        var spawns = new FireworksParticleGpu[partialCount];
        for (var i = 0; i < partialCount; i++)
        {
            var angle = (i / (float)partialCount) * MathF.Tau;
            spawns[i] = FireworksParticleGpu.CreatePrimaryStar(
                new Vector3(0f, 80f, 0f),
                new Vector3(MathF.Cos(angle) * 40f, MathF.Sin(angle) * 40f, 0f),
                color: new Vector3(1.0f, 0.45f, 0.15f),
                baseSizeM: 1.5f,
                maxLifeSec: 2.0f);
        }
        spawns[0] = FireworksParticleGpu.CreateBurstFlashHalo(
            new Vector3(0f, 80f, 0f),
            color: new Vector3(1.0f, 0.85f, 0.55f),
            radiusM: 28f,
            maxLifeSec: 0.5f);

        using var blocker = CreateBoxMesh(
            device,
            bindless,
            "FireworksDepthWall",
            new Vector3(25f, 25f, 1f),
            new Vector3(0.02f, 0.02f, 0.02f),
            Vector3.Zero);

        var camPos = new Vector3(0f, 80f, 135f);
        var target = new Vector3(0f, 80f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1f, 0.25f, 1000f);
        var viewProj = view * proj;

        var argsSize = (ulong)Unsafe.SizeOf<GpuParticleIndirectArgs>();
        var aliveBytes = (ulong)sizeof(uint) * partialCount;
        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var argsRb = CreateReadback(device.Device, argsSize);
        using var aliveRb = CreateReadback(device.Device, aliveBytes);
        using var occludedHdrRb = CreateReadback(device.Device, hdrBytes);

        // Step 1: emit 137 particles with restoreToCommon = true.
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fireworks.RecordStep(cmd, slot.Index, spawns, deltaTime: 0.03f, simTime: 0.03f, restoreToCommon: true);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Step 2: restoreToCommon = false -> RecordDraw behind opaque wall -> verify compaction & occlusion.
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            fireworks.RecordStep(cmd, slot.Index, ReadOnlySpan<FireworksParticleGpu>.Empty, deltaTime: 0.03f, simTime: 0.06f, restoreToCommon: false);

            pbrPass.Record(
                cmd,
                slot.Index,
                viewProj,
                camPos,
                [new PbrMeshPass.DrawItem(blocker, Matrix4x4.CreateTranslation(0f, 80f, 50f))],
                new Color4(0f, 0f, 0f, 1f),
                clearTargets: true);

            var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
            fireworks.RecordDraw(cmd, camSrv, pbrPass, simTime: 0.06f);

            CopyTex2D(cmd, pbrPass.HdrColor, occludedHdrRb, hdrFp);
            fireworks.IndirectArgsBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(argsRb, 0, fireworks.IndirectArgsBuffer.Resource, 0, argsSize);
            fireworks.IndirectArgsBuffer.Transition(cmd, ResourceStates.Common);

            fireworks.AliveIndicesBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(aliveRb, 0, fireworks.AliveIndicesBuffer.Resource, 0, aliveBytes);
            fireworks.AliveIndicesBuffer.Transition(cmd, ResourceStates.Common);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var args = ReadIndirectArgs(argsRb);
        Assert.Equal((uint)partialCount, args.InstanceCount);

        var seen = new bool[partialCount];
        var indices = aliveRb.Map<uint>(0, partialCount);
        try
        {
            for (var i = 0; i < partialCount; i++)
            {
                var poolIdx = indices[i];
                Assert.True(poolIdx < (uint)partialCount, $"Out-of-range index {poolIdx}");
                Assert.False(seen[poolIdx], $"Duplicate index {poolIdx}");
                seen[poolIdx] = true;
            }
        }
        finally
        {
            aliveRb.Unmap(0, null);
        }

        var pixels = ReadRgba16F(occludedHdrRb, hdrFp, (int)w, (int)h);
        var centerIdx = ((int)(h / 2) * (int)w + (int)(w / 2)) * 4;
        Assert.True(pixels[centerIdx + 0] < 0.2f && pixels[centerIdx + 1] < 0.2f && pixels[centerIdx + 2] < 0.2f,
            $"Expected opaque wall to occlude BurstFlashHalo in Reverse-Z, got ({pixels[centerIdx + 0]:F3}, {pixels[centerIdx + 1]:F3}, {pixels[centerIdx + 2]:F3})");
        Assert.InRange(pixels[centerIdx + 3], 0.99f, 1.01f);

        AssertNoDebugErrors(device);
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

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes) =>
        device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static GpuParticleIndirectArgs ReadIndirectArgs(ID3D12Resource readback)
    {
        var span = readback.Map<GpuParticleIndirectArgs>(0, 1);
        try
        {
            return span[0];
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bpp = format switch
        {
            Format.R16G16B16A16_Float => 8u,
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
}
