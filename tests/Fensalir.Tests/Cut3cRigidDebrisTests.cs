using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut3cRigidDebrisTests
{
    private const float NearPlane = 0.25f;
    private const float FarPlane = 100.0f;

    [Fact]
    [Trait("Category", "Cpu")]
    public void GpuLayouts_MatchExactStrideAndOffsets()
    {
        Assert.Equal(144, Marshal.SizeOf<RigidDebrisStateGpu>());
        Assert.Equal(144, Unsafe.SizeOf<RigidDebrisStateGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.Position)));
        Assert.Equal(12, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.Age)));
        Assert.Equal(16, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.Velocity)));
        Assert.Equal(28, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.MaxLife)));
        Assert.Equal(32, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.Rotation)));
        Assert.Equal(48, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.AngularVelocity)));
        Assert.Equal(60, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.Flags)));
        Assert.Equal(64, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.PrevPosition)));
        Assert.Equal(76, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.HeatGlow)));
        Assert.Equal(80, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.PrevRotation)));
        Assert.Equal(96, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.HalfExtents)));
        Assert.Equal(108, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.PrevAge)));
        Assert.Equal(112, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.Albedo)));
        Assert.Equal(124, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.Metallic)));
        Assert.Equal(128, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.Roughness)));
        Assert.Equal(132, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.Scorch)));
        Assert.Equal(136, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.Restitution)));
        Assert.Equal(140, (int)Marshal.OffsetOf<RigidDebrisStateGpu>(nameof(RigidDebrisStateGpu.Friction)));

        Assert.Equal(64, Marshal.SizeOf<RigidDebrisObbColliderGpu>());
        Assert.Equal(64, Unsafe.SizeOf<RigidDebrisObbColliderGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<RigidDebrisObbColliderGpu>(nameof(RigidDebrisObbColliderGpu.Center)));
        Assert.Equal(12, (int)Marshal.OffsetOf<RigidDebrisObbColliderGpu>(nameof(RigidDebrisObbColliderGpu.Restitution)));
        Assert.Equal(16, (int)Marshal.OffsetOf<RigidDebrisObbColliderGpu>(nameof(RigidDebrisObbColliderGpu.Rotation)));
        Assert.Equal(32, (int)Marshal.OffsetOf<RigidDebrisObbColliderGpu>(nameof(RigidDebrisObbColliderGpu.HalfExtents)));
        Assert.Equal(44, (int)Marshal.OffsetOf<RigidDebrisObbColliderGpu>(nameof(RigidDebrisObbColliderGpu.Friction)));
        Assert.Equal(48, (int)Marshal.OffsetOf<RigidDebrisObbColliderGpu>(nameof(RigidDebrisObbColliderGpu.Velocity)));
        Assert.Equal(60, (int)Marshal.OffsetOf<RigidDebrisObbColliderGpu>(nameof(RigidDebrisObbColliderGpu.Flags)));

        Assert.Equal(112, Marshal.SizeOf<RigidDebrisSpawnGpu>());
        Assert.Equal(112, Unsafe.SizeOf<RigidDebrisSpawnGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.Position)));
        Assert.Equal(12, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.MaxLife)));
        Assert.Equal(16, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.Velocity)));
        Assert.Equal(28, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.HeatGlow)));
        Assert.Equal(32, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.Rotation)));
        Assert.Equal(48, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.AngularVelocity)));
        Assert.Equal(60, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.PoolIndex)));
        Assert.Equal(64, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.HalfExtents)));
        Assert.Equal(76, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.KindAndFlags)));
        Assert.Equal(80, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.Albedo)));
        Assert.Equal(92, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.Metallic)));
        Assert.Equal(96, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.Roughness)));
        Assert.Equal(100, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.Scorch)));
        Assert.Equal(104, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.Restitution)));
        Assert.Equal(108, (int)Marshal.OffsetOf<RigidDebrisSpawnGpu>(nameof(RigidDebrisSpawnGpu.Friction)));

        Assert.Equal(128, Marshal.SizeOf<RigidDebrisStepParamsGpu>());
        Assert.Equal(128, Unsafe.SizeOf<RigidDebrisStepParamsGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<RigidDebrisStepParamsGpu>(nameof(RigidDebrisStepParamsGpu.DeltaTime)));
        Assert.Equal(16, (int)Marshal.OffsetOf<RigidDebrisStepParamsGpu>(nameof(RigidDebrisStepParamsGpu.SpawnCount)));
        Assert.Equal(32, (int)Marshal.OffsetOf<RigidDebrisStepParamsGpu>(nameof(RigidDebrisStepParamsGpu.DeltaHeightSrv)));
        Assert.Equal(48, (int)Marshal.OffsetOf<RigidDebrisStepParamsGpu>(nameof(RigidDebrisStepParamsGpu.DemInfo)));
        Assert.Equal(64, (int)Marshal.OffsetOf<RigidDebrisStepParamsGpu>(nameof(RigidDebrisStepParamsGpu.DeltaTileOriginSizeInner)));
        Assert.Equal(80, (int)Marshal.OffsetOf<RigidDebrisStepParamsGpu>(nameof(RigidDebrisStepParamsGpu.DeltaTexGutterBounds)));
        Assert.Equal(96, (int)Marshal.OffsetOf<RigidDebrisStepParamsGpu>(nameof(RigidDebrisStepParamsGpu.FadeDuration)));
        Assert.Equal(112, (int)Marshal.OffsetOf<RigidDebrisStepParamsGpu>(nameof(RigidDebrisStepParamsGpu.GroundRestitutionScale)));

        Assert.Equal(16, Marshal.SizeOf<RigidDebrisIndirectArgs>());
        Assert.Equal(16, Unsafe.SizeOf<RigidDebrisIndirectArgs>());
        Assert.Equal(0, (int)Marshal.OffsetOf<RigidDebrisIndirectArgs>(nameof(RigidDebrisIndirectArgs.VertexCountPerInstance)));
        Assert.Equal(4, (int)Marshal.OffsetOf<RigidDebrisIndirectArgs>(nameof(RigidDebrisIndirectArgs.InstanceCount)));
        Assert.Equal(8, (int)Marshal.OffsetOf<RigidDebrisIndirectArgs>(nameof(RigidDebrisIndirectArgs.StartVertexLocation)));
        Assert.Equal(12, (int)Marshal.OffsetOf<RigidDebrisIndirectArgs>(nameof(RigidDebrisIndirectArgs.StartInstanceLocation)));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PresetFactories_AndDemConfig_RespectBoundsAndBindlessNullGuard()
    {
        var half = new Vector3(0.25f, 0.15f, 0.20f);
        foreach (var kind in Enum.GetValues<RigidDebrisKind>())
        {
            var sp = RigidDebrisSpawnGpu.CreateFromPreset(
                kind,
                new Vector3(1f, 2f, 3f),
                half,
                new Vector3(0.5f, 1.0f, -0.5f),
                new Vector3(0f, 3f, 0f),
                seed: 42u,
                disableFadeShrink: kind == RigidDebrisKind.Steel);

            Assert.True(float.IsFinite(sp.Albedo.X) && sp.Albedo.X is >= 0f and <= 1f);
            Assert.True(float.IsFinite(sp.Albedo.Y) && sp.Albedo.Y is >= 0f and <= 1f);
            Assert.True(float.IsFinite(sp.Albedo.Z) && sp.Albedo.Z is >= 0f and <= 1f);
            Assert.InRange(sp.Roughness, 0.05f, 1.0f);
            Assert.InRange(sp.Metallic, 0.0f, 1.0f);
            Assert.True(sp.Restitution > 0f);
            Assert.True(sp.Friction > 0f);

            Assert.Equal((uint)kind, (sp.KindAndFlags >> RigidDebrisFlags.KindShift) & 0xFFu);
            Assert.Equal(42u, (sp.KindAndFlags >> RigidDebrisFlags.SeedShift) & 0xFFFFu);
            var hasDisable = (sp.KindAndFlags & RigidDebrisFlags.DisableFadeShrink) != 0u;
            Assert.Equal(kind == RigidDebrisKind.Steel, hasDisable);
        }

        var disabled = RigidDebrisDemConfig.Disabled;
        var defaultCfg = default(RigidDebrisDemConfig);
        Assert.Null(disabled.BaseDemSrv);
        Assert.Null(disabled.DeltaHeightSrv);
        Assert.Null(defaultCfg.BaseDemSrv);
        Assert.Null(defaultCfg.DeltaHeightSrv);

        var raw = RigidDebrisDemConfig.FromRawDem(new BindlessSrv(7u), gridRes: 32f, mapSizeM: 64f);
        Assert.Equal(new BindlessSrv(7u), raw.BaseDemSrv);
        Assert.Null(raw.DeltaHeightSrv);
        Assert.Equal(new Vector4(0f, 0f, 32f, 64f), raw.DemInfo);

        Assert.Throws<ArgumentNullException>(() => new RigidDebrisPass(null!, null!));
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void RigidDebrisPass_GravityDemBounceSleep_AndLiveObbDeflection()
    {
        using var device = FensalirDevice.CreateHeadless(128, 128, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);

        // Constructor capacity guards
        Assert.Throws<ArgumentOutOfRangeException>(() => new RigidDebrisPass(device, bindless, frameCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RigidDebrisPass(device, bindless, maxDebris: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RigidDebrisPass(device, bindless, maxSpawnsPerFrame: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RigidDebrisPass(device, bindless, maxColliders: 0));

        // 1. Synthetic 32x32 R32_Float sloped DEM: h(x, z) = 2.0 + 0.1 * x over 64m map
        const uint demRes = 32;
        const float mapSizeM = 64f;
        var (demTex, demSrv, demUpload, demFp) = CreateRawDemTexture(
            device.Device,
            bindless,
            demRes,
            (x, _) => 2.0f + 0.1f * x,
            mapSizeM);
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

        var demCfg = RigidDebrisDemConfig.FromRawDem(demSrv, demRes, mapSizeM, heightMin: -50f, heightMax: 50f, demNormalStep: 0.5f);
        using var debrisPass = new RigidDebrisPass(device, bindless, frameCount: frameRing.FrameCount, maxDebris: 64, maxSpawnsPerFrame: 64, maxColliders: 16);

        var stateStride = (ulong)Unsafe.SizeOf<RigidDebrisStateGpu>();
        var argsSize = (ulong)Unsafe.SizeOf<RigidDebrisIndirectArgs>();
        const int impactFrames = 65;
        using var traceRb = CreateReadback(device.Device, stateStride * impactFrames);
        using var argsFrame0Rb = CreateReadback(device.Device, argsSize);
        using var settledRb = CreateReadback(device.Device, stateStride);

        var brickHalf = new Vector3(0.25f, 0.15f, 0.20f);
        var dropSpawn = new[]
        {
            RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.Brick,
                new Vector3(0f, 5.0f, 0f),
                brickHalf,
                Vector3.Zero,
                Vector3.Zero,
                maxLife: 8.0f),
        };

        const float dt = 1f / 60f;
        for (var f = 0; f < impactFrames; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var batch = f == 0 ? dropSpawn.AsSpan() : ReadOnlySpan<RigidDebrisSpawnGpu>.Empty;
            debrisPass.RecordStep(cmd, slot.Index, batch, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, dt, (f + 1) * dt, in demCfg);

            debrisPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(traceRb, (ulong)f * stateStride, debrisPass.StateBuffer.Resource, 0, stateStride);
            debrisPass.StateBuffer.Transition(cmd, ResourceStates.Common);

            if (f == 0)
            {
                debrisPass.IndirectArgsBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(argsFrame0Rb, 0, debrisPass.IndirectArgsBuffer.Resource, 0, argsSize);
                debrisPass.IndirectArgsBuffer.Transition(cmd, ResourceStates.Common);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Step out to t = 4.0s (total 240 frames) so piece settles to sleep
        for (var f = impactFrames; f < 241; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            debrisPass.RecordStep(cmd, slot.Index, ReadOnlySpan<RigidDebrisSpawnGpu>.Empty, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, dt, (f + 1) * dt, in demCfg);
            if (f == 240)
            {
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(settledRb, 0, debrisPass.StateBuffer.Resource, 0, stateStride);
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.Common);
            }
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var args0 = ReadStruct<RigidDebrisIndirectArgs>(argsFrame0Rb);
        Assert.Equal(RigidDebrisPass.CubeVertexCount, args0.VertexCountPerInstance);
        Assert.Equal(1u, args0.InstanceCount);

        var traceSpan = traceRb.Map<RigidDebrisStateGpu>(0, impactFrames);
        try
        {
            var frame0 = traceSpan[0];
            Assert.True(frame0.Position.Y < 5.0f, $"Expected downward fall on frame 0, got Y={frame0.Position.Y}");
            Assert.True(frame0.Velocity.Y < 0.0f, $"Expected negative Vel.Y on frame 0, got {frame0.Velocity.Y}");
            Assert.True(frame0.PrevPosition.Y > frame0.Position.Y, $"Expected PrevPosition.Y > Position.Y, got {frame0.PrevPosition.Y} vs {frame0.Position.Y}");

            var maxVy = float.MinValue;
            var nDem = Vector3.Normalize(new Vector3(-0.1f, 1.0f, 0.0f));
            for (var f = 0; f < impactFrames; f++)
            {
                var st = traceSpan[f];
                var demH = 2.0f + 0.1f * st.Position.X;
                var axF = Vector3.Transform(Vector3.UnitX, st.Rotation);
                var ayF = Vector3.Transform(Vector3.UnitY, st.Rotation);
                var azF = Vector3.Transform(Vector3.UnitZ, st.Rotation);
                var supR = brickHalf.X * MathF.Abs(Vector3.Dot(axF, nDem))
                         + brickHalf.Y * MathF.Abs(Vector3.Dot(ayF, nDem))
                         + brickHalf.Z * MathF.Abs(Vector3.Dot(azF, nDem));
                var planeDist = (st.Position.Y - demH) * nDem.Y;
                Assert.True(planeDist >= supR - 0.05f, $"Frame {f} penetrated DEM plane: planeDist={planeDist:F4}, supportR={supR:F4}");
                if (st.Velocity.Y > maxVy)
                {
                    maxVy = st.Velocity.Y;
                }
            }
            Assert.True(maxVy > 0.2f, $"Expected upward DEM bounce (vel.Y > 0.2), got maxVy={maxVy:F4}");
        }
        finally
        {
            traceRb.Unmap(0, null);
        }

        var settled = ReadStruct<RigidDebrisStateGpu>(settledRb);
        Assert.True((settled.Flags & RigidDebrisFlags.Active) != 0u);
        Assert.True((settled.Flags & RigidDebrisFlags.Sleeping) != 0u, $"Expected Sleeping bit set at t=4.0s, flags=0x{settled.Flags:X}");
        Assert.Equal(Vector3.Zero, settled.Velocity);
        Assert.Equal(Vector3.Zero, settled.AngularVelocity);
        Assert.Equal(settled.Position, settled.PrevPosition);
        Assert.Equal(settled.Rotation, settled.PrevRotation);

        var settledDemH = 2.0f + 0.1f * settled.Position.X;
        var demNormal = Vector3.Normalize(new Vector3(-0.1f, 1.0f, 0.0f));
        var ax = Vector3.Transform(Vector3.UnitX, settled.Rotation);
        var ay = Vector3.Transform(Vector3.UnitY, settled.Rotation);
        var az = Vector3.Transform(Vector3.UnitZ, settled.Rotation);
        var supportR = brickHalf.X * MathF.Abs(Vector3.Dot(ax, demNormal))
                     + brickHalf.Y * MathF.Abs(Vector3.Dot(ay, demNormal))
                     + brickHalf.Z * MathF.Abs(Vector3.Dot(az, demNormal));
        var planeHeight = (settled.Position.Y - settledDemH) * demNormal.Y;
        Assert.InRange(planeHeight - supportR, -0.03f, 0.03f);

        // 2. Live OBB deflection: 45-deg yawed static OBB collider
        debrisPass.Clear();
        var staticObbRot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.25f);
        var staticObbHalf = new Vector3(0.80f, 1.50f, 0.80f);
        var staticObbCenter = new Vector3(0f, 2.0f, 0f);
        var staticCollider = new[]
        {
            RigidDebrisObbColliderGpu.Create(
                staticObbCenter,
                staticObbHalf,
                staticObbRot,
                Vector3.Zero,
                restitution: 0.55f,
                friction: 0.65f),
        };
        var shotSpawn = new[]
        {
            RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.Steel,
                new Vector3(-2.0f, 2.0f, 0.35f),
                new Vector3(0.20f, 0.20f, 0.20f),
                new Vector3(10.0f, 0.0f, 0.0f),
                Vector3.Zero,
                maxLife: 5.0f),
        };

        var noDem = RigidDebrisDemConfig.Disabled;
        using var obbDeflectRb = CreateReadback(device.Device, stateStride);
        for (var f = 0; f < 25; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var batch = f == 0 ? shotSpawn.AsSpan() : ReadOnlySpan<RigidDebrisSpawnGpu>.Empty;
            debrisPass.RecordStep(cmd, slot.Index, batch, staticCollider, dt, (f + 1) * dt, in noDem, groundY: -1e5f, gravity: 0f);
            if (f == 24)
            {
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(obbDeflectRb, 0, debrisPass.StateBuffer.Resource, 0, stateStride);
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.Common);
            }
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 3. Moving OBB collider wakes sleeping debris
        debrisPass.Clear();
        var wakeSpawn = new[]
        {
            RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.Concrete,
                new Vector3(0f, 0.22f, 0f),
                new Vector3(0.20f, 0.20f, 0.20f),
                Vector3.Zero,
                Vector3.Zero,
                maxLife: 10.0f),
        };
        using var beforeWakeRb = CreateReadback(device.Device, stateStride);
        using var afterWakeRb = CreateReadback(device.Device, stateStride);
        for (var f = 0; f < 24; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var batch = f == 0 ? wakeSpawn.AsSpan() : ReadOnlySpan<RigidDebrisSpawnGpu>.Empty;
            debrisPass.RecordStep(cmd, slot.Index, batch, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, dt, (f + 1) * dt, in noDem, groundY: 0f, gravity: -20f);
            if (f == 23)
            {
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(beforeWakeRb, 0, debrisPass.StateBuffer.Resource, 0, stateStride);
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.Common);
            }
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        for (var f = 0; f < 6; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var moverCenter = new Vector3(-0.6f + f * (8.0f * dt), 0.20f, 0f);
            var mover = new[]
            {
                RigidDebrisObbColliderGpu.Create(
                    moverCenter,
                    new Vector3(0.35f, 0.50f, 0.50f),
                    Quaternion.Identity,
                    new Vector3(8.0f, 0f, 0f),
                    restitution: 0.4f,
                    friction: 0.5f),
            };
            debrisPass.RecordStep(cmd, slot.Index, ReadOnlySpan<RigidDebrisSpawnGpu>.Empty, mover, dt, (25 + f) * dt, in noDem, groundY: 0f, gravity: -20f);
            if (f == 5)
            {
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(afterWakeRb, 0, debrisPass.StateBuffer.Resource, 0, stateStride);
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.Common);
            }
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 4. Ring wraparound + expiry
        const uint wrapCap = 32;
        using var wrapPass = new RigidDebrisPass(device, bindless, frameCount: frameRing.FrameCount, maxDebris: wrapCap, maxSpawnsPerFrame: 128, maxColliders: 8);
        var wrapSpawns = new RigidDebrisSpawnGpu[80];
        for (var i = 0; i < wrapSpawns.Length; i++)
        {
            wrapSpawns[i] = RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.FortressStone,
                new Vector3(i * 0.1f, 3.0f, 0f),
                new Vector3(0.15f, 0.15f, 0.15f),
                Vector3.Zero,
                Vector3.Zero,
                maxLife: 1.0f,
                seed: (uint)(i + 1));
        }

        using var wrapAliveRb = CreateReadback(device.Device, argsSize);
        using var wrapDeadRb = CreateReadback(device.Device, argsSize);
        using var wrapStatesRb = CreateReadback(device.Device, stateStride * wrapCap);
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            wrapPass.RecordStep(cmd, slot.Index, wrapSpawns, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, 0.02f, 0.02f, in noDem, groundY: 0f);
            wrapPass.IndirectArgsBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(wrapAliveRb, 0, wrapPass.IndirectArgsBuffer.Resource, 0, argsSize);
            wrapPass.IndirectArgsBuffer.Transition(cmd, ResourceStates.Common);
            wrapPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(wrapStatesRb, 0, wrapPass.StateBuffer.Resource, 0, stateStride * wrapCap);
            wrapPass.StateBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            wrapPass.RecordStep(cmd, slot.Index, ReadOnlySpan<RigidDebrisSpawnGpu>.Empty, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, 1.5f, 1.52f, in noDem, groundY: 0f);
            wrapPass.IndirectArgsBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(wrapDeadRb, 0, wrapPass.IndirectArgsBuffer.Resource, 0, argsSize);
            wrapPass.IndirectArgsBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        bindless.Free(demSrv);

        var deflected = ReadStruct<RigidDebrisStateGpu>(obbDeflectRb);
        Assert.True(deflected.Velocity.Z > 1.0f && deflected.Velocity.X < 5.0f,
            $"Expected deflection off 45-deg OBB outward normal, got vel={deflected.Velocity}");
        Assert.True(deflected.AngularVelocity.Length() > 0.5f,
            $"Expected non-zero induced AngularVelocity on oblique OBB hit, got {deflected.AngularVelocity}");
        var localDeflect = Vector3.Transform(deflected.Position - staticObbCenter, Quaternion.Conjugate(staticObbRot));
        var insideObb = MathF.Abs(localDeflect.X) < staticObbHalf.X
                     && MathF.Abs(localDeflect.Y) < staticObbHalf.Y
                     && MathF.Abs(localDeflect.Z) < staticObbHalf.Z;
        Assert.False(insideObb, $"Debris ended inside static OBB: localPos={localDeflect}");

        var beforeWake = ReadStruct<RigidDebrisStateGpu>(beforeWakeRb);
        var afterWake = ReadStruct<RigidDebrisStateGpu>(afterWakeRb);
        Assert.True((beforeWake.Flags & RigidDebrisFlags.Sleeping) != 0u, "Expected debris to sleep before moving OBB arrives");
        Assert.True((afterWake.Flags & RigidDebrisFlags.Sleeping) == 0u, "Expected moving OBB to wake sleeping debris");
        Assert.True(afterWake.Velocity.X > 1.0f, $"Expected woken debris to gain +X velocity, got {afterWake.Velocity}");

        var wrapAlive = ReadStruct<RigidDebrisIndirectArgs>(wrapAliveRb);
        var wrapDead = ReadStruct<RigidDebrisIndirectArgs>(wrapDeadRb);
        Assert.Equal(RigidDebrisPass.CubeVertexCount, wrapAlive.VertexCountPerInstance);
        Assert.Equal(wrapCap, wrapAlive.InstanceCount);
        Assert.Equal(0u, wrapDead.InstanceCount);

        var wrapStates = wrapStatesRb.Map<RigidDebrisStateGpu>(0, (int)wrapCap);
        try
        {
            for (var i = 0; i < (int)wrapCap; i++)
            {
                Assert.True((wrapStates[i].Flags & RigidDebrisFlags.Active) != 0u);
                // Tail slice [48..80) starts at x = 4.8m
                Assert.True(wrapStates[i].Position.X >= 4.79f, $"Expected newest tail slice (X >= 4.8), got {wrapStates[i].Position.X}");
            }
        }
        finally
        {
            wrapStatesRb.Unmap(0, null);
        }

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void RigidDebrisPass_WritesFullGBuffer_ReverseZDepth_AndTaaVelocity()
    {
        const uint w = 256;
        const uint h = 256;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var debrisPass = new RigidDebrisPass(device, bindless, frameCount: frameRing.FrameCount, maxDebris: 64, maxSpawnsPerFrame: 64, maxColliders: 8);
        using var occluderMesh = CreateBoxMesh(device, bindless, "Cut3cOccluder", new Vector3(0.20f, 0.20f, 0.20f), new Vector3(0.05f, 0.90f, 0.15f));

        var camPos = new Vector3(0f, 0f, 10f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(MathF.PI / 3f, (float)w / h, NearPlane, FarPlane);
        var viewProj = view * proj;

        const float dt = 1f / 60f;

        // First settle one sleeping FortressStone piece onto groundY = -3.0f
        var sleepSpawn = new[]
        {
            RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.FortressStone,
                new Vector3(2.5f, -2.35f, 0f),
                new Vector3(0.6f, 0.6f, 0.6f),
                Vector3.Zero,
                Vector3.Zero,
                maxLife: 12f,
                scorch: 0f,
                heatGlow: 0f,
                seed: 10u),
        };
        var noDem = RigidDebrisDemConfig.Disabled;
        for (var f = 0; f < 24; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var batch = f == 0 ? sleepSpawn.AsSpan() : ReadOnlySpan<RigidDebrisSpawnGpu>.Empty;
            debrisPass.RecordStep(cmd, slot.Index, batch, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, dt, (f + 1) * dt, in noDem, groundY: -3.0f, gravity: -20f);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Now spawn Brick (moving +X), Steel (moving -Y), Glass (stationary), and Spinning (vel=0, angVel=(0,6,0))
        var activeSpawns = new[]
        {
            RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.Brick,
                new Vector3(-3.2f, 2.0f, 0f),
                new Vector3(0.6f, 0.6f, 0.6f),
                new Vector3(4.0f, 0f, 0f),
                Vector3.Zero,
                maxLife: 10f,
                scorch: 0f,
                heatGlow: 0f,
                seed: 1u),
            RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.Steel,
                new Vector3(0f, 2.0f, 0f),
                new Vector3(0.6f, 0.6f, 0.6f),
                new Vector3(0f, -3.0f, 0f),
                Vector3.Zero,
                maxLife: 10f,
                scorch: 0f,
                heatGlow: 0f,
                seed: 2u),
            RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.Glass,
                new Vector3(3.0f, 2.0f, 0f),
                new Vector3(0.75f, 0.75f, 0.75f),
                Vector3.Zero,
                Vector3.Zero,
                maxLife: 10f,
                scorch: 0f,
                heatGlow: 0f,
                seed: 3u),
            RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.Concrete,
                new Vector3(-2.5f, -2.0f, 0f),
                new Vector3(0.8f, 0.8f, 0.8f),
                Vector3.Zero,
                new Vector3(0f, 6.0f, 0f),
                maxLife: 10f,
                scorch: 0f,
                heatGlow: 0f,
                seed: 4u),
        };

        var stateStride = (ulong)Unsafe.SizeOf<RigidDebrisStateGpu>();
        using var stateRb = CreateReadback(device.Device, stateStride * 5);

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, 8, w, h, out var hdrBytes);
        var velFp = GetPlacedFootprint(PbrMeshPass.VelocityFormat, 4, w, h, out var velBytes);
        var normFp = GetPlacedFootprint(PbrMeshPass.NormalRoughnessFormat, 8, w, h, out var normBytes);
        var albFp = GetPlacedFootprint(PbrMeshPass.AlbedoMetallicFormat, 4, w, h, out var albBytes);
        var depthFp = GetPlacedFootprint(PbrMeshPass.DepthSrvFormat, 4, w, h, out var depthBytes);

        using var hdrRb = CreateReadback(device.Device, hdrBytes);
        using var velRb = CreateReadback(device.Device, velBytes);
        using var normRb = CreateReadback(device.Device, normBytes);
        using var albRb = CreateReadback(device.Device, albBytes);
        using var depthRb = CreateReadback(device.Device, depthBytes);

        // Place occluder on the ray from camPos (0,0,10) to glassPos (3,2,0) at t=0.7 (z=3.0)
        var occluderWorld = Matrix4x4.CreateTranslation(new Vector3(2.10f, 1.40f, 3.0f));
        var drawItems = new[] { new PbrMeshPass.DrawItem(occluderMesh, occluderWorld) };

        for (var f = 0; f < 6; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var batch = f == 0 ? activeSpawns.AsSpan() : ReadOnlySpan<RigidDebrisSpawnGpu>.Empty;
            debrisPass.RecordStep(cmd, slot.Index, batch, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, dt, (25 + f) * dt, in noDem, groundY: -100f, gravity: 0f);

            if (f == 5)
            {
                pbrPass.Record(cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f));
                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                var flSrv = pbrPass.GetFrameLightingSrv(slot.Index);
                debrisPass.RecordDraw(cmd, camSrv, flSrv, pbrPass);

                debrisPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(stateRb, 0, debrisPass.StateBuffer.Resource, 0, stateStride * 5);
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.Common);

                CopyTarget(cmd, pbrPass.HdrColor, hdrRb, hdrFp);
                CopyTarget(cmd, pbrPass.VelocityTarget, velRb, velFp);
                CopyTarget(cmd, pbrPass.NormalRoughnessTarget, normRb, normFp);
                CopyTarget(cmd, pbrPass.AlbedoMetallicTarget, albRb, albFp);
                CopyTarget(cmd, pbrPass.DepthTarget, depthRb, depthFp);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var states = new RigidDebrisStateGpu[5];
        var stSpan = stateRb.Map<RigidDebrisStateGpu>(0, 5);
        try
        {
            stSpan.CopyTo(states);
        }
        finally
        {
            stateRb.Unmap(0, null);
        }

        var sleepPos = states[0].Position;
        var brickPos = states[1].Position;
        var steelPos = states[2].Position;
        var glassPos = states[3].Position;
        var spinPos = states[4].Position;

        Assert.True((states[0].Flags & RigidDebrisFlags.Sleeping) != 0u);

        var hdrPixels = ReadRgba16f(hdrRb, hdrFp, (int)w, (int)h);
        var velPixels = ReadRg16f(velRb, velFp, (int)w, (int)h);
        var normPixels = ReadRgba16f(normRb, normFp, (int)w, (int)h);
        var albPixels = ReadRgba8Unorm(albRb, albFp, (int)w, (int)h);
        var depthPixels = ReadR32f(depthRb, depthFp, (int)w, (int)h);

        var litDebrisPixels = 0;
        for (var i = 0; i < (int)(w * h); i++)
        {
            var c = hdrPixels[i];
            Assert.True(float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z));
            if (depthPixels[i] > 0f && (c.X + c.Y + c.Z) > 0.005f)
            {
                litDebrisPixels++;
            }
        }
        Assert.True(litDebrisPixels > 50, $"Expected > 50 finite lit pixels, got {litDebrisPixels}");

        // Sample Brick center
        var (bx, by) = ProjectToPixel(brickPos + new Vector3(0f, 0f, 0.6f), viewProj, w, h);
        var bIdx = by * (int)w + bx;
        Assert.InRange(depthPixels[bIdx], 0.001f, 0.999f);
        Assert.InRange(new Vector3(normPixels[bIdx].X, normPixels[bIdx].Y, normPixels[bIdx].Z).Length(), 0.97f, 1.03f);
        Assert.True(normPixels[bIdx].W > 0.70f, $"Expected Brick roughness > 0.70, got {normPixels[bIdx].W}");
        Assert.True(albPixels[bIdx].W < 0.10f, $"Expected Brick metallic < 0.10, got {albPixels[bIdx].W}");
        Assert.True(velPixels[bIdx].X > 0.001f, $"Expected +X UV velocity on +X moving Brick, got {velPixels[bIdx]}");

        // Sample Steel center
        var (sx, sy) = ProjectToPixel(steelPos + new Vector3(0f, 0f, 0.6f), viewProj, w, h);
        var sIdx = sy * (int)w + sx;
        Assert.InRange(depthPixels[sIdx], 0.001f, 0.999f);
        Assert.InRange(new Vector3(normPixels[sIdx].X, normPixels[sIdx].Y, normPixels[sIdx].Z).Length(), 0.97f, 1.03f);
        Assert.True(albPixels[sIdx].W > 0.50f, $"Expected Steel metallic > 0.50, got {albPixels[sIdx].W}");
        Assert.True(velPixels[sIdx].Y > 0.001f, $"Expected +Y UV velocity on -Y world moving Steel, got {velPixels[sIdx]}");

        // Sample Glass unoccluded upper rim vs occluder center along camera ray
        var (gxEdge, gyEdge) = ProjectToPixel(glassPos + new Vector3(0.0f, 0.55f, 0.75f), viewProj, w, h);
        var gEdgeIdx = gyEdge * (int)w + gxEdge;
        Assert.InRange(depthPixels[gEdgeIdx], 0.001f, 0.999f);
        Assert.True(normPixels[gEdgeIdx].W < 0.35f, $"Expected Glass roughness < 0.35, got {normPixels[gEdgeIdx].W}");

        var (occX, occY) = ProjectToPixel(new Vector3(2.10f, 1.40f, 3.20f), viewProj, w, h);
        var occIdx = occY * (int)w + occX;
        Assert.True(depthPixels[occIdx] > depthPixels[gEdgeIdx],
            $"Expected closer occluder Reverse-Z depth ({depthPixels[occIdx]}) > glass debris depth ({depthPixels[gEdgeIdx]})");
        Assert.True(albPixels[occIdx].Y > 0.70f && albPixels[occIdx].X < 0.20f,
            $"Expected green occluder albedo at occluded center, got {albPixels[occIdx]}");

        // Sample spin-in-place Concrete piece across its projected footprint: non-zero tangential velocity on rotating faces
        var (spX, spY) = ProjectToPixel(spinPos, viewProj, w, h);
        var maxSpinSpeed = 0f;
        for (var dy = -12; dy <= 12; dy++)
        {
            for (var dx = -12; dx <= 12; dx++)
            {
                var px = Math.Clamp(spX + dx, 0, (int)w - 1);
                var py = Math.Clamp(spY + dy, 0, (int)h - 1);
                var idx = py * (int)w + px;
                if (depthPixels[idx] > 0f)
                {
                    maxSpinSpeed = MathF.Max(maxSpinSpeed, velPixels[idx].Length());
                }
            }
        }
        Assert.True(maxSpinSpeed > 0.001f, $"Expected non-zero TAA velocity on spin-in-place piece, got max={maxSpinSpeed}");

        // Sample sleeping piece: exact (0, 0) velocity with static camera
        var (slX, slY) = ProjectToPixel(sleepPos + new Vector3(0f, 0f, 0.6f), viewProj, w, h);
        var slIdx = slY * (int)w + slX;
        Assert.True(depthPixels[slIdx] > 0f, "Expected sleeping piece visible in depth buffer");
        Assert.Equal(0f, velPixels[slIdx].X);
        Assert.Equal(0f, velPixels[slIdx].Y);

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void RigidDebrisPass_TiltedRestSleep_DeltaHeightCraterWake_AndEmptyDtZero()
    {
        const uint w = 64;
        const uint h = 64;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var debrisPass = new RigidDebrisPass(device, bindless, frameCount: frameRing.FrameCount, maxDebris: 32, maxSpawnsPerFrame: 32, maxColliders: 8);

        const float dt = 1f / 60f;
        var stateStride = (ulong)Unsafe.SizeOf<RigidDebrisStateGpu>();
        var argsSize = (ulong)Unsafe.SizeOf<RigidDebrisIndirectArgs>();
        var tiltRot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 10f * MathF.PI / 180f);
        var brickHalf = new Vector3(0.25f, 0.15f, 0.20f);

        // 1. Tilted brick (10 deg) on flat floor settles to Sleeping without limit-cycle rocking
        var flatTiltSpawn = new[]
        {
            RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.Brick,
                new Vector3(0f, 0.28f, 0f),
                brickHalf,
                Vector3.Zero,
                Vector3.Zero,
                rot: tiltRot,
                maxLife: 10f),
        };
        var noDem = RigidDebrisDemConfig.Disabled;
        using var flatSettledRb = CreateReadback(device.Device, stateStride);
        for (var f = 0; f < 180; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var batch = f == 0 ? flatTiltSpawn.AsSpan() : ReadOnlySpan<RigidDebrisSpawnGpu>.Empty;
            debrisPass.RecordStep(cmd, slot.Index, batch, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, dt, (f + 1) * dt, in noDem, groundY: 0f, gravity: -20f);
            if (f == 179)
            {
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(flatSettledRb, 0, debrisPass.StateBuffer.Resource, 0, stateStride);
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.Common);
            }
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 2. Tilted brick (10 deg) on sloped raw DEM settles to Sleeping
        const uint demRes = 32;
        const float mapSizeM = 64f;
        var (demTex, demSrv, demUpload, demFp) = CreateRawDemTexture(device.Device, bindless, demRes, (x, _) => 2.0f + 0.1f * x, mapSizeM);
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

        debrisPass.Clear();
        var demCfg = RigidDebrisDemConfig.FromRawDem(demSrv, demRes, mapSizeM, heightMin: -50f, heightMax: 50f, demNormalStep: 0.5f);
        var slopeTiltSpawn = new[]
        {
            RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.Brick,
                new Vector3(0f, 2.30f, 0f),
                brickHalf,
                Vector3.Zero,
                Vector3.Zero,
                rot: tiltRot,
                maxLife: 10f),
        };
        using var slopeSettledRb = CreateReadback(device.Device, stateStride);
        for (var f = 0; f < 180; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var batch = f == 0 ? slopeTiltSpawn.AsSpan() : ReadOnlySpan<RigidDebrisSpawnGpu>.Empty;
            debrisPass.RecordStep(cmd, slot.Index, batch, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, dt, (f + 1) * dt, in demCfg, groundY: -1e5f, gravity: -20f);
            if (f == 179)
            {
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(slopeSettledRb, 0, debrisPass.StateBuffer.Resource, 0, stateStride);
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.Common);
            }
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 3. DeltaHeightSrv-only crater wakes sleeping piece (with BaseDemSrv unset)
        const uint deltaSize = 32;
        var (deltaTex, deltaSrv, deltaUploadZero, deltaFp) = CreateDeltaHeightTexture(device.Device, bindless, deltaSize, 0.0f);
        var deltaUploadCrater = CreateDeltaHeightUpload(device.Device, deltaSize, deltaFp, -1.5f);
        using var _deltaTex = deltaTex;
        using var _deltaUploadZero = deltaUploadZero;
        using var _deltaUploadCrater = deltaUploadCrater;
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            deltaTex.Transition(cmd, ResourceStates.CopyDest);
            cmd.CopyTextureRegion(new TextureCopyLocation(deltaTex.Resource, 0), 0, 0, 0, new TextureCopyLocation(deltaUploadZero, deltaFp), null);
            deltaTex.Transition(cmd, ResourceStates.AllShaderResource);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        debrisPass.Clear();
        var deltaOnlyCfg = new RigidDebrisDemConfig
        {
            BaseDemSrv = null,
            DeltaHeightSrv = deltaSrv,
            DemInfo = new Vector4(0f, 0f, deltaSize, mapSizeM),
            DeltaTileOriginSizeInner = new Vector4(-32f, -32f, mapSizeM, 28f),
            DeltaTexGutterBounds = new Vector4(deltaSize, 2.0f, -50f, 50f),
            DemNormalStep = 0.5f,
        };
        var craterSpawn = new[]
        {
            RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.Concrete,
                new Vector3(0f, 0.22f, 0f),
                new Vector3(0.20f, 0.20f, 0.20f),
                Vector3.Zero,
                Vector3.Zero,
                maxLife: 10f),
        };
        using var beforeCraterRb = CreateReadback(device.Device, stateStride);
        using var afterCraterRb = CreateReadback(device.Device, stateStride);
        for (var f = 0; f < 24; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var batch = f == 0 ? craterSpawn.AsSpan() : ReadOnlySpan<RigidDebrisSpawnGpu>.Empty;
            debrisPass.RecordStep(cmd, slot.Index, batch, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, dt, (f + 1) * dt, in deltaOnlyCfg);
            if (f == 23)
            {
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(beforeCraterRb, 0, debrisPass.StateBuffer.Resource, 0, stateStride);
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.Common);
            }
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Carve 1.5m crater in DeltaHeightSrv underneath sleeping piece
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            deltaTex.Transition(cmd, ResourceStates.CopyDest);
            cmd.CopyTextureRegion(new TextureCopyLocation(deltaTex.Resource, 0), 0, 0, 0, new TextureCopyLocation(deltaUploadCrater, deltaFp), null);
            deltaTex.Transition(cmd, ResourceStates.AllShaderResource);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        for (var f = 0; f < 18; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            debrisPass.RecordStep(cmd, slot.Index, ReadOnlySpan<RigidDebrisSpawnGpu>.Empty, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, dt, (25 + f) * dt, in deltaOnlyCfg);
            if (f == 17)
            {
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(afterCraterRb, 0, debrisPass.StateBuffer.Resource, 0, stateStride);
                debrisPass.StateBuffer.Transition(cmd, ResourceStates.Common);
            }
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 4. Empty pool + dt == 0f + RecordDraw smoke
        debrisPass.Clear();
        var camPos = new Vector3(0f, 0f, 10f);
        var viewProj = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY)
                     * PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(MathF.PI / 3f, 1f, NearPlane, FarPlane);
        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, 8, w, h, out var hdrBytes);
        using var emptyArgsRb = CreateReadback(device.Device, argsSize);
        using var emptyHdrRb = CreateReadback(device.Device, hdrBytes);
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            debrisPass.RecordStep(cmd, slot.Index, ReadOnlySpan<RigidDebrisSpawnGpu>.Empty, ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, 0f, 0f, in noDem);
            pbrPass.Record(cmd, slot.Index, viewProj, camPos, [], new Color4(0f, 0f, 0f, 1f));
            debrisPass.RecordDraw(cmd, pbrPass.GetFrameCameraSrv(slot.Index), pbrPass.GetFrameLightingSrv(slot.Index), pbrPass);

            debrisPass.IndirectArgsBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(emptyArgsRb, 0, debrisPass.IndirectArgsBuffer.Resource, 0, argsSize);
            debrisPass.IndirectArgsBuffer.Transition(cmd, ResourceStates.Common);
            CopyTarget(cmd, pbrPass.HdrColor, emptyHdrRb, hdrFp);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        bindless.Free(demSrv);
        bindless.Free(deltaSrv);

        var flatSettled = ReadStruct<RigidDebrisStateGpu>(flatSettledRb);
        Assert.True((flatSettled.Flags & RigidDebrisFlags.Sleeping) != 0u, $"Expected tilted flat brick to sleep, flags=0x{flatSettled.Flags:X}");
        Assert.Equal(Vector3.Zero, flatSettled.Velocity);
        Assert.Equal(Vector3.Zero, flatSettled.AngularVelocity);

        var slopeSettled = ReadStruct<RigidDebrisStateGpu>(slopeSettledRb);
        Assert.True((slopeSettled.Flags & RigidDebrisFlags.Sleeping) != 0u, $"Expected tilted sloped brick to sleep, flags=0x{slopeSettled.Flags:X}");
        Assert.Equal(Vector3.Zero, slopeSettled.Velocity);
        Assert.Equal(Vector3.Zero, slopeSettled.AngularVelocity);

        var beforeCrater = ReadStruct<RigidDebrisStateGpu>(beforeCraterRb);
        var afterCrater = ReadStruct<RigidDebrisStateGpu>(afterCraterRb);
        Assert.True((beforeCrater.Flags & RigidDebrisFlags.Sleeping) != 0u, "Expected debris to sleep before crater carve");
        Assert.True((afterCrater.Flags & RigidDebrisFlags.Sleeping) == 0u, "Expected DeltaHeightSrv crater to wake sleeping debris");
        Assert.True(afterCrater.Position.Y < 0.0f, $"Expected debris to fall into -1.5m crater, got Y={afterCrater.Position.Y:F4}");

        var emptyArgs = ReadStruct<RigidDebrisIndirectArgs>(emptyArgsRb);
        Assert.Equal(0u, emptyArgs.InstanceCount);
        var emptyHdr = ReadRgba16f(emptyHdrRb, hdrFp, (int)w, (int)h);
        foreach (var px in emptyHdr)
        {
            Assert.True(float.IsFinite(px.X) && float.IsFinite(px.Y) && float.IsFinite(px.Z));
        }

        AssertNoDebugErrors(device);
    }

    private static (D3D12TrackedResource Tex, BindlessSrv Srv, ID3D12Resource Upload, PlacedSubresourceFootPrint Fp)
        CreateDeltaHeightTexture(ID3D12Device device, BindlessHeap bindless, uint size, float deltaMeters)
    {
        var texRes = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(TerrainPass.DeltaHeightFormat, size, size, 1, 1),
            ResourceStates.Common);
        var tex = new D3D12TrackedResource(texRes, ResourceStates.Common, "Fensalir.Cut3cTestDeltaHeight");
        var srv = bindless.AllocateSrv(texRes, new ShaderResourceViewDescription
        {
            Format = TerrainPass.DeltaHeightFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
        var fp = GetPlacedFootprint(TerrainPass.DeltaHeightFormat, 8, size, size, out _);
        var upload = CreateDeltaHeightUpload(device, size, fp, deltaMeters);
        return (tex, srv, upload, fp);
    }

    private static ID3D12Resource CreateDeltaHeightUpload(ID3D12Device device, uint size, PlacedSubresourceFootPrint fp, float deltaMeters)
    {
        var totalBytes = (ulong)fp.Footprint.RowPitch * size;
        var upload = device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(totalBytes), ResourceStates.GenericRead);
        var span = upload.Map<byte>(0, (int)totalBytes);
        try
        {
            var hVal = (Half)deltaMeters;
            var hZero = (Half)0f;
            for (var y = 0; y < (int)size; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice(y * (int)fp.Footprint.RowPitch, (int)size * 8));
                for (var x = 0; x < (int)size; x++)
                {
                    row[x * 4 + 0] = hVal;
                    row[x * 4 + 1] = hZero;
                    row[x * 4 + 2] = hZero;
                    row[x * 4 + 3] = hZero;
                }
            }
        }
        finally
        {
            upload.Unmap(0, null);
        }
        return upload;
    }

    private static (int X, int Y) ProjectToPixel(Vector3 worldPos, Matrix4x4 viewProj, uint width, uint height)
    {
        var clip = Vector4.Transform(new Vector4(worldPos, 1f), viewProj);
        var ndcX = clip.X / clip.W;
        var ndcY = clip.Y / clip.W;
        var px = (int)MathF.Round((ndcX * 0.5f + 0.5f) * width);
        var py = (int)MathF.Round((0.5f - ndcY * 0.5f) * height);
        return (Math.Clamp(px, 0, (int)width - 1), Math.Clamp(py, 0, (int)height - 1));
    }

    private static (D3D12TrackedResource Tex, BindlessSrv Srv, ID3D12Resource Upload, PlacedSubresourceFootPrint Fp)
        CreateRawDemTexture(ID3D12Device device, BindlessHeap bindless, uint size, Func<float, float, float> heightFn, float mapSizeM)
    {
        var texRes = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R32_Float, size, size, 1, 1),
            ResourceStates.Common);
        var tex = new D3D12TrackedResource(texRes, ResourceStates.Common, "Fensalir.Cut3cTestDem");
        var srv = bindless.AllocateSrv(texRes, new ShaderResourceViewDescription
        {
            Format = Format.R32_Float,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });

        var fp = GetPlacedFootprint(Format.R32_Float, 4, size, size, out var totalBytes);
        var upload = device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(totalBytes), ResourceStates.GenericRead);
        var span = upload.Map<byte>(0, (int)totalBytes);
        try
        {
            var halfArena = mapSizeM * 0.5f;
            var maxIdx = (float)(size - 1u);
            for (var y = 0; y < (int)size; y++)
            {
                var wz = -halfArena + (y / maxIdx) * mapSizeM;
                var row = MemoryMarshal.Cast<byte, float>(span.Slice(y * (int)fp.Footprint.RowPitch, (int)size * 4));
                for (var x = 0; x < (int)size; x++)
                {
                    var wx = -halfArena + (x / maxIdx) * mapSizeM;
                    row[x] = heightFn(wx, wz);
                }
            }
        }
        finally
        {
            upload.Unmap(0, null);
        }

        return (tex, srv, upload, fp);
    }

    private static GltfGpuMesh CreateBoxMesh(
        FensalirDevice device,
        BindlessHeap bindless,
        string name,
        Vector3 halfExtents,
        Vector3 baseColor)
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
            EmissiveFactorAndMetallic = Vector4.Zero,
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

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes)
        => device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint bytesPerPixel, uint width, uint height, out ulong totalBytes)
    {
        var rowPitch = ((width * bytesPerPixel) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
    }

    private static void CopyTarget(ID3D12GraphicsCommandList cmd, D3D12TrackedResource src, ID3D12Resource readback, PlacedSubresourceFootPrint fp)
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

    private static Vector4[] ReadRgba16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height)
    {
        var result = new Vector4[width * height];
        var pitch = (int)fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, pitch * height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice(y * pitch, width * 8));
                for (var x = 0; x < width; x++)
                {
                    result[y * width + x] = new Vector4((float)row[x * 4 + 0], (float)row[x * 4 + 1], (float)row[x * 4 + 2], (float)row[x * 4 + 3]);
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static Vector2[] ReadRg16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height)
    {
        var result = new Vector2[width * height];
        var pitch = (int)fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, pitch * height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice(y * pitch, width * 4));
                for (var x = 0; x < width; x++)
                {
                    result[y * width + x] = new Vector2((float)row[x * 2 + 0], (float)row[x * 2 + 1]);
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static Vector4[] ReadRgba8Unorm(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height)
    {
        var result = new Vector4[width * height];
        var pitch = (int)fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, pitch * height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = span.Slice(y * pitch, width * 4);
                for (var x = 0; x < width; x++)
                {
                    result[y * width + x] = new Vector4(
                        row[x * 4 + 0] / 255f,
                        row[x * 4 + 1] / 255f,
                        row[x * 4 + 2] / 255f,
                        row[x * 4 + 3] / 255f);
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static float[] ReadR32f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height)
    {
        var result = new float[width * height];
        var pitch = (int)fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, pitch * height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, float>(span.Slice(y * pitch, width * 4));
                row.CopyTo(result.AsSpan(y * width, width));
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }
}
