using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut9ParticlesTests
{
    private const uint ProofWidth = 1280;
    private const uint ProofHeight = 720;
    private const string SponzaGltfPath = @"F:\Temp\sponza\Models\Sponza\glTF\Sponza.gltf";

    [Fact]
    public void AmbientParticlePass_StatelessGrid_RoofOcclusion_AndCameraContinuity()
    {
        const uint w = 320;
        const uint h = 180;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var ambientPass = new AmbientParticlePass(device, bindless, frameCount: frameRing.FrameCount);

        // 1. Stardust determinism & camera-cell continuity across small shift inside same Spacing cell
        var camBase = new Vector3(0.1f, 3.0f, 12.0f);
        var camShift = new Vector3(0.25f, 3.0f, 12.15f); // same floor(pos / 1.0) cell (0, 12)
        var stardustCount = 32u * 32u * 2u;
        var stardustBytes = (ulong)Unsafe.SizeOf<AmbientParticleGpu>() * stardustCount;
        using var sdRb0 = CreateReadback(device.Device, stardustBytes);
        using var sdRb1 = CreateReadback(device.Device, stardustBytes);

        var sdParams0 = AmbientParticleParamsGpu.CreateStardust(camBase, timeSeconds: 1.5f, intensity: 0.9f, span: 32, layers: 2, spacing: 1.0f);
        var sdParams1 = AmbientParticleParamsGpu.CreateStardust(camShift, timeSeconds: 1.5f, intensity: 0.9f, span: 32, layers: 2, spacing: 1.0f);

        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            ambientPass.RecordCompute(cmd, slot.Index, sdParams0);
            ambientPass.ParticleBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(sdRb0, 0, ambientPass.ParticleBuffer.Resource, 0, stardustBytes);
            ambientPass.ParticleBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            ambientPass.RecordCompute(cmd, slot.Index, sdParams1);
            ambientPass.ParticleBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(sdRb1, 0, ambientPass.ParticleBuffer.Resource, 0, stardustBytes);
            ambientPass.ParticleBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var span0 = sdRb0.Map<AmbientParticleGpu>(0, (int)stardustCount);
        var span1 = sdRb1.Map<AmbientParticleGpu>(0, (int)stardustCount);
        try
        {
            var maxDelta = 0f;
            for (var i = 0; i < (int)stardustCount; i++)
            {
                Assert.True(float.IsFinite(span0[i].Position.X) && float.IsFinite(span0[i].Position.Y) && float.IsFinite(span0[i].Position.Z));
                maxDelta = MathF.Max(maxDelta, Vector3.Distance(span0[i].Position, span1[i].Position));
            }
            Assert.True(maxDelta == 0f, $"Expected exact world-snapped cell continuity inside same cell, got maxDelta={maxDelta:F6}");
        }
        finally
        {
            sdRb0.Unmap(0, null);
            sdRb1.Unmap(0, null);
        }

        // 2. Rain roof occlusion test: left half x < 0 has roofY = 10.0m, right half x >= 0 open sky (-100.0m)
        const uint roofSize = 64;
        const float roofMin = -20f;
        const float roofExtent = 40f;
        var (roofTex, roofSrv, roofUpload) = CreateRoofHeightTex(
            device.Device,
            bindless,
            roofSize,
            (wx, _) => wx < 0f ? 10.0f : -100.0f,
            roofMin,
            roofExtent,
            out var roofFp);
        using var _roofTex = roofTex;
        using var _roofUpload = roofUpload;

        var camPos = new Vector3(0f, 3.5f, 12.0f);
        var target = new Vector3(0f, 3.5f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)w / h, 0.25f, 100f);
        var viewProj = view * proj;

        var rainParams = AmbientParticleParamsGpu.CreateRain(
            camPos,
            timeSeconds: 0.35f,
            intensity: 1.0f,
            span: 64,
            layers: 4,
            spacing: 0.45f,
            windVelocity: Vector3.Zero,
            roofBounds: new Vector4(roofMin, roofMin, roofExtent, 1f / roofExtent));
        rainParams.FloorHeight = -1.0f;
        rainParams.CeilingHeight = 9.0f; // strictly below roofY=10.0m - 0.15m

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);

        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            UploadTex2D(cmd, roofTex, roofUpload, roofFp);
            ambientPass.RecordCompute(cmd, slot.Index, rainParams);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

            ambientPass.RecordDraw(cmd, slot.Index, camSrv, pbrPass, roofSrv);
            CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        bindless.Free(roofSrv);

        // 3. Negative-coordinate & cell-crossing continuity check + Snow/Ash mode smoke
        var negCount = 16u * 16u;
        var negBytes = (ulong)Unsafe.SizeOf<AmbientParticleGpu>() * negCount;
        using var negRb0 = CreateReadback(device.Device, negBytes);
        using var negRb1 = CreateReadback(device.Device, negBytes);
        using var snowRb = CreateReadback(device.Device, negBytes);
        using var ashRb = CreateReadback(device.Device, negBytes);

        var negParams0 = AmbientParticleParamsGpu.CreateStardust(new Vector3(-15.3f, 0f, -22.7f), timeSeconds: 1.0f, intensity: 0.9f, span: 16, layers: 1, spacing: 1.0f);
        var negParams1 = AmbientParticleParamsGpu.CreateStardust(new Vector3(-14.7f, 0f, -22.7f), timeSeconds: 1.0f, intensity: 0.9f, span: 16, layers: 1, spacing: 1.0f);
        var snowParams = AmbientParticleParamsGpu.CreateSnow(new Vector3(-15.3f, 0f, -22.7f), timeSeconds: 0.5f, intensity: 0.8f, span: 16, layers: 1, spacing: 1.0f);
        var ashParams = snowParams;
        ashParams.Mode = (uint)AmbientParticleMode.Ash;

        void RunAmbientComputeCopy(in AmbientParticleParamsGpu p, ID3D12Resource rb)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            ambientPass.RecordCompute(cmd, slot.Index, p);
            ambientPass.ParticleBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(rb, 0, ambientPass.ParticleBuffer.Resource, 0, negBytes);
            ambientPass.ParticleBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        RunAmbientComputeCopy(negParams0, negRb0);
        RunAmbientComputeCopy(negParams1, negRb1);
        RunAmbientComputeCopy(snowParams, snowRb);
        RunAmbientComputeCopy(ashParams, ashRb);
        device.WaitForIdle();

        var n0 = negRb0.Map<AmbientParticleGpu>(0, (int)negCount);
        var n1 = negRb1.Map<AmbientParticleGpu>(0, (int)negCount);
        var sn = snowRb.Map<AmbientParticleGpu>(0, (int)negCount);
        var ash = ashRb.Map<AmbientParticleGpu>(0, (int)negCount);
        try
        {
            // Crossing +1 cell in X: (ix + 1, iz) in negParams0 must equal (ix, iz) in negParams1
            var maxShiftDelta = 0f;
            for (var iz = 0; iz < 16; iz++)
            {
                for (var ix = 0; ix < 15; ix++)
                {
                    var a = n0[iz * 16 + (ix + 1)].Position;
                    var b = n1[iz * 16 + ix].Position;
                    maxShiftDelta = MathF.Max(maxShiftDelta, Vector3.Distance(a, b));
                }
            }
            Assert.True(maxShiftDelta == 0f, $"Expected exact cell-crossing continuity at negative coords, got maxShiftDelta={maxShiftDelta:F6}");

            for (var i = 0; i < (int)negCount; i++)
            {
                Assert.True(float.IsFinite(sn[i].Position.X) && float.IsFinite(sn[i].Position.Y) && float.IsFinite(sn[i].Position.Z));
                Assert.True(float.IsFinite(ash[i].Position.X) && float.IsFinite(ash[i].Position.Y) && float.IsFinite(ash[i].Position.Z));
            }
        }
        finally
        {
            negRb0.Unmap(0, null);
            negRb1.Unmap(0, null);
            snowRb.Unmap(0, null);
            ashRb.Unmap(0, null);
        }

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        var px = ReadRgba16f(hdrRb, hdrFp, w, h);
        var roofNonZero = 0;
        var openNonZero = 0;
        for (var y = 0; y < (int)h; y++)
        {
            for (var x = 0; x < (int)w; x++)
            {
                var p = px[y * (int)w + x];
                var luma = 0.2126f * p.X + 0.7152f * p.Y + 0.0722f * p.Z;
                if (luma > 0.01f)
                {
                    if (x < (int)w / 2 - 2) roofNonZero++;
                    else if (x >= (int)w / 2 + 2) openNonZero++;
                }
            }
        }

        Assert.True(openNonZero > 20, $"Expected visible rain streaks on open right half (> 20), got {openNonZero}");
        Assert.Equal(0, roofNonZero);
    }

    [Fact]
    public void GpuParticlePass_SpawnsSimulatesCompactsIndirect_AndDiesCleanly()
    {
        const uint w = 320;
        const uint h = 180;
        const int spawnCount = 512;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var gpuParticles = new GpuParticlePass(device, bindless, frameCount: frameRing.FrameCount);

        var spawns = new GpuParticleSpawnGpu[spawnCount];
        for (var i = 0; i < spawnCount; i++)
        {
            var angle = (i / (float)spawnCount) * MathF.Tau;
            var dir = new Vector3(MathF.Cos(angle) * 2.5f, 4.0f + (i % 5) * 0.5f, MathF.Sin(angle) * 2.5f);
            var origin = new Vector3(0f, 1.5f, 0f);
            var type = (GpuParticleType)(i % 4);
            spawns[i] = type switch
            {
                GpuParticleType.VelocitySpark => GpuParticleSpawnGpu.CreateSpark(origin, dir, maxLife: 1.0f, widthM: 0.03f, drag: 1.2f, seed: (uint)(i + 1)),
                GpuParticleType.BuoyantEmber => GpuParticleSpawnGpu.CreateEmber(origin, dir * 0.4f, maxLife: 1.0f, widthM: 0.03f, drag: 1.5f, seed: (uint)(i + 101)),
                GpuParticleType.DustMote => GpuParticleSpawnGpu.CreateDustMote(origin, dir * 0.3f, maxLife: 1.0f, widthM: 0.045f, drag: 3.5f, seed: (uint)(i + 201)),
                _ => GpuParticleSpawnGpu.CreateStarburst(origin + new Vector3(0f, 0.3f, 0f), maxLife: 1.0f, widthM: 0.5f, seed: (uint)(i + 301)),
            };
        }

        var camPos = new Vector3(0f, 2.5f, 6.5f);
        var target = new Vector3(0f, 2.0f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)w / h, 0.25f, 100f);
        var viewProj = view * proj;

        var argsSize = (ulong)Unsafe.SizeOf<GpuParticleIndirectArgs>();
        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var argsRbAlive = CreateReadback(device.Device, argsSize);
        using var argsRbDead = CreateReadback(device.Device, argsSize);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);

        // Step 10 frames (dt = 0.02f => t = 0.20s < maxLife 1.0s)
        for (var f = 0; f < 10; f++)
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            var batch = f == 0 ? spawns.AsSpan() : ReadOnlySpan<GpuParticleSpawnGpu>.Empty;
            gpuParticles.RecordStep(cmd, slot.Index, batch, deltaTime: 0.02f, timeSeconds: (f + 1) * 0.02f, groundY: 0.0f);

            if (f == 9)
            {
                gpuParticles.IndirectArgsBuffer.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyBufferRegion(argsRbAlive, 0, gpuParticles.IndirectArgsBuffer.Resource, 0, argsSize);
                gpuParticles.IndirectArgsBuffer.Transition(cmd, ResourceStates.Common);

                pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                gpuParticles.RecordDraw(cmd, camSrv, pbrPass);
                CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Step past maxLife so all 512 particles expire cleanly
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            gpuParticles.RecordStep(cmd, slot.Index, ReadOnlySpan<GpuParticleSpawnGpu>.Empty, deltaTime: 1.5f, timeSeconds: 2.0f, groundY: 0.0f);
            gpuParticles.IndirectArgsBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(argsRbDead, 0, gpuParticles.IndirectArgsBuffer.Resource, 0, argsSize);
            gpuParticles.IndirectArgsBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Ring-buffer wraparound (maxParticles = 64, spawn 200) & floor-bounce assertions
        const uint wrapCap = 64;
        using var wrapParticles = new GpuParticlePass(device, bindless, frameCount: frameRing.FrameCount, maxParticles: wrapCap, maxSpawnsPerFrame: 256);
        var wrapSpawns = new GpuParticleSpawnGpu[200];
        for (var i = 0; i < wrapSpawns.Length; i++)
        {
            wrapSpawns[i] = GpuParticleSpawnGpu.CreateSpark(
                new Vector3(0f, 0.15f, 0f),
                new Vector3(0f, -12.0f, 0f),
                maxLife: 2.0f,
                widthM: 0.03f,
                drag: 0.0f,
                seed: (uint)(i + 500));
        }

        var wrapStateBytes = (ulong)Unsafe.SizeOf<GpuParticleStateGpu>() * wrapCap;
        using var wrapArgsRb = CreateReadback(device.Device, argsSize);
        using var wrapStateRb = CreateReadback(device.Device, wrapStateBytes);
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            wrapParticles.RecordStep(cmd, slot.Index, wrapSpawns, deltaTime: 0.06f, timeSeconds: 0.06f, groundY: 0.0f, restitution: 0.45f);
            wrapParticles.IndirectArgsBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(wrapArgsRb, 0, wrapParticles.IndirectArgsBuffer.Resource, 0, argsSize);
            wrapParticles.IndirectArgsBuffer.Transition(cmd, ResourceStates.Common);
            wrapParticles.StateBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(wrapStateRb, 0, wrapParticles.StateBuffer.Resource, 0, wrapStateBytes);
            wrapParticles.StateBuffer.Transition(cmd, ResourceStates.Common);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        var wrapArgs = ReadIndirectArgs(wrapArgsRb);
        Assert.Equal(wrapCap, wrapArgs.InstanceCount);

        var wrapStates = wrapStateRb.Map<GpuParticleStateGpu>(0, (int)wrapCap);
        try
        {
            var bouncedUp = 0;
            for (var i = 0; i < (int)wrapCap; i++)
            {
                Assert.True(wrapStates[i].Position.Y >= 0.0f, $"Particle {i} tunneled below floor: y={wrapStates[i].Position.Y:F4}");
                if (wrapStates[i].Velocity.Y > 0.0f)
                {
                    bouncedUp++;
                }
            }
            Assert.True(bouncedUp >= 32, $"Expected floor-bounced sparks (vy > 0, >= 32/{wrapCap}), got {bouncedUp}");
        }
        finally
        {
            wrapStateRb.Unmap(0, null);
        }

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        var aliveArgs = ReadIndirectArgs(argsRbAlive);
        var deadArgs = ReadIndirectArgs(argsRbDead);
        Assert.Equal(6u, aliveArgs.VertexCountPerInstance);
        Assert.Equal((uint)spawnCount, aliveArgs.InstanceCount);
        Assert.Equal(0u, deadArgs.InstanceCount);

        var px = ReadRgba16f(hdrRb, hdrFp, w, h);
        var warmSparks = 0;
        foreach (var p in px)
        {
            Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z));
            if (p.X > 0.25f && p.X > p.Z * 1.4f)
            {
                warmSparks++;
            }
        }
        Assert.True(warmSparks > 15, $"Expected warm molten spark pixels (R > B * 1.4), got {warmSparks}");
    }

    [Fact]
    public void Cut9ParticlesShowcase_RainAndSparksProof()
    {
        if (!File.Exists(SponzaGltfPath))
        {
            return;
        }

        var repoRoot = FindRepoRoot();
        var fontPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");
        var irrPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_irradiance.dds");
        var pmremPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_pmrem.dds");
        var outputPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut9", "particles_c9.png");

        using var device = FensalirDevice.CreateHeadless(ProofWidth, ProofHeight, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
        using var shadowPass = new ShadowPass(device, bindless, frameCount: frameRing.FrameCount);
        using var ibl = IblResources.LoadAndBake(device, bindless, irrPath, pmremPath);
        var sunDir = Vector3.Normalize(new Vector3(0.45f, 0.20f, 0.87f)); // twilight low sun
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        using var ambientPass = new AmbientParticlePass(device, bindless, frameCount: frameRing.FrameCount);
        using var gpuParticles = new GpuParticlePass(device, bindless, frameCount: frameRing.FrameCount);
        using var postPass = new PostPass(device, bindless, ProofWidth, ProofHeight);
        using var thingPass = new ThingOverlayPass(device, bindless, ProofWidth, ProofHeight, "fensalir.cut9", fontPath, frameCount: frameRing.FrameCount);
        ConfigureHud(
            thingPass,
            "fensalir.cut9",
            "FENSALIR v2 // CUT 9 PARTICLES",
            "STATELESS RAIN + ROOF MASK | GPU SPARKS | EXECUTE INDIRECT");

        using var sponza = GltfMeshLoader.LoadFromFile(device, bindless, SponzaGltfPath);

        // Synthetic top-down roof heightmap for Sponza:
        // central courtyard is open sky (|z| <= 3.2m, |x| <= 9.0m), covered side colonnades masked (roofY = 12.0m)
        const uint roofSize = 128;
        const float roofMin = -20f;
        const float roofExtent = 40f;
        var (roofTex, roofSrv, roofUpload) = CreateRoofHeightTex(
            device.Device,
            bindless,
            roofSize,
            (wx, wz) => (MathF.Abs(wz) <= 3.2f && MathF.Abs(wx) <= 9.0f) ? -100.0f : 12.0f,
            roofMin,
            roofExtent,
            out var roofFp);
        using var _roofTex = roofTex;
        using var _roofUpload = roofUpload;

        var camPos = new Vector3(-9.5f, 2.3f, 0.0f);
        var target = new Vector3(4.0f, 2.4f, 0.0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(58f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, 0.1f, 120f);
        var viewProj = view * proj;
        Matrix4x4.Invert(viewProj, out var invViewProj);

        var sunColor = new Vector3(0.95f, 0.72f, 0.52f);
        var drawItems = new[] { new PbrMeshPass.DrawItem(sponza, Matrix4x4.Identity) };

        // Two courtyard braziers erupting sparks & buoyant embers
        var brazierA = new Vector3(-2.8f, 1.3f, -1.7f);
        var brazierB = new Vector3(2.8f, 1.3f, 1.7f);

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, ProofWidth, ProofHeight, out var hdrBytes);
        using var hdrBaseRb = CreateReadback(device.Device, hdrBytes);
        using var hdrFinalRb = CreateReadback(device.Device, hdrBytes);

        // Render 8 frames so sparks erupt & rise naturally into the courtyard
        for (var f = 0; f < 8; f++)
        {
            var t = (f + 1) * 0.04f;
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);

            var frameSpawns = new List<GpuParticleSpawnGpu>(96);
            for (var i = 0; i < 32; i++)
            {
                var origin = (i % 2 == 0) ? brazierA : brazierB;
                var a = (f * 37 + i * 19) * 0.17f;
                var jitter = new Vector3(MathF.Cos(a) * 0.25f, 0f, MathF.Sin(a) * 0.25f);
                var vel = new Vector3(MathF.Cos(a) * 1.4f, 3.2f + (i % 4) * 0.9f, MathF.Sin(a) * 1.4f);
                var seed = (uint)(f * 1009 + i * 31 + 1);
                frameSpawns.Add(i % 3 == 0
                    ? GpuParticleSpawnGpu.CreateEmber(origin + jitter, vel * 0.55f, maxLife: 1.5f, widthM: 0.032f, drag: 1.8f, seed: seed)
                    : GpuParticleSpawnGpu.CreateSpark(origin + jitter, vel, maxLife: 1.0f, widthM: 0.026f, drag: 1.3f, seed: seed));
            }
            if (f == 7)
            {
                frameSpawns.Add(GpuParticleSpawnGpu.CreateStarburst(brazierA + new Vector3(0f, 0.25f, 0f), maxLife: 0.35f, widthM: 0.55f, seed: 777u));
                frameSpawns.Add(GpuParticleSpawnGpu.CreateStarburst(brazierB + new Vector3(0f, 0.25f, 0f), maxLife: 0.35f, widthM: 0.55f, seed: 888u));
            }

            var rainParams = AmbientParticleParamsGpu.CreateRain(
                camPos + new Vector3(6.5f, 1.5f, 0f),
                timeSeconds: t,
                intensity: 0.55f,
                span: 64,
                layers: 4,
                spacing: 0.52f,
                windVelocity: new Vector3(1.5f, 0f, 0.4f),
                roofBounds: new Vector4(roofMin, roofMin, roofExtent, 1f / roofExtent));
            rainParams.FloorHeight = 0.0f;
            rainParams.CeilingHeight = 14.0f;
            rainParams.Tint = new Vector3(0.55f, 0.65f, 0.85f);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            if (f == 0)
            {
                UploadTex2D(cmd, roofTex, roofUpload, roofFp);
            }
            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            ambientPass.RecordCompute(cmd, slot.Index, rainParams);
            gpuParticles.RecordStep(cmd, slot.Index, CollectionsMarshal.AsSpan(frameSpawns), deltaTime: 0.04f, timeSeconds: t, groundY: 0.05f);

            var shadowSrv = shadowPass.Record(
                cmd, slot.Index, camPos, target, Vector3.UnitY,
                58f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, 0.1f, 80f,
                sunDir, sunColor, 4.5f, 0.95f, drawItems);

            pbrPass.UpdateFrameLighting(slot.Index, new FrameLightingDataGpu
            {
                IrradianceSrv = ibl.IrradianceSrv.Index,
                PmremSrv = ibl.PmremSrv.Index,
                BrdfLutSrv = ibl.BrdfLutSrv.Index,
                PmremMipCount = ibl.PmremMipCount,
                ShadowDataSrv = shadowSrv.Index,
                AoSrv = BindlessSrv.Invalid.Index,
                ContactShadowSrv = BindlessSrv.Invalid.Index,
                LightBufferSrv = BindlessSrv.Invalid.Index,
                TileLightHeaderSrv = BindlessSrv.Invalid.Index,
                TileLightIndicesSrv = BindlessSrv.Invalid.Index,
                ViewportWidth = ProofWidth,
                ViewportHeight = ProofHeight,
            });

            pbrPass.Record(
                cmd,
                slot.Index,
                viewProj,
                camPos,
                drawItems,
                new Color4(0.03f, 0.04f, 0.07f, 1f),
                ibl: ibl,
                shadowDataSrv: shadowSrv);
            skyPass.Record(cmd, pbrPass, invViewProj, atmospherePass, sunDir, 6.0f, 1.2f, sunColor);

            if (f == 7)
            {
                CopyTex2D(cmd, pbrPass.HdrColor, hdrBaseRb, hdrFp);
            }

            ambientPass.RecordDraw(cmd, slot.Index, camSrv, pbrPass, roofSrv);
            gpuParticles.RecordDraw(cmd, camSrv, pbrPass);

            if (f == 7)
            {
                CopyTex2D(cmd, pbrPass.HdrColor, hdrFinalRb, hdrFp);
            }

            var rtv = device.GetCurrentRtv();
            postPass.Record(cmd, pbrPass.HdrColor, pbrPass.HdrColorSrv, rtv, exposure: 1.45f, bloomIntensity: 0.25f);
            thingPass.StepCompileAndRecord(cmd, slot.Index, nowMs: (long)((f + 1) * 16), frameId: (ulong)(f + 1), completedFrameId: (ulong)f, dstRtv: rtv, scale: 1.0f);

            if (f == 7)
            {
                device.RecordCopyHeadlessToReadback(cmd);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        bindless.Free(roofSrv);

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors in Cut 9 showcase, got {errors.Count}:\n{string.Join("\n", errors)}");

        var basePx = ReadRgba16f(hdrBaseRb, hdrFp, ProofWidth, ProofHeight);
        var finalPx = ReadRgba16f(hdrFinalRb, hdrFp, ProofWidth, ProofHeight);

        double diffSum = 0.0;
        for (var i = 0; i < finalPx.Length; i++)
        {
            Assert.True(float.IsFinite(finalPx[i].X) && float.IsFinite(finalPx[i].Y) && float.IsFinite(finalPx[i].Z));
            diffSum += MathF.Abs(finalPx[i].X - basePx[i].X) + MathF.Abs(finalPx[i].Y - basePx[i].Y) + MathF.Abs(finalPx[i].Z - basePx[i].Z);
        }
        var meanDiff = (float)(diffSum / (finalPx.Length * 3.0));
        Assert.True(meanDiff > 0.005f, $"Expected measurable particle contribution (> 0.005f vs particles-off), got {meanDiff:F5}");

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var bgra = device.ReadHeadlessBgraPixels();
        PngImageWriter.WriteBgra(outputPath, (int)ProofWidth, (int)ProofHeight, bgra);
        AssertHudTextPresent(bgra, (int)ProofWidth, (int)ProofHeight);
    }

    private static (D3D12TrackedResource Texture, BindlessSrv Srv, ID3D12Resource Upload) CreateRoofHeightTex(
        ID3D12Device device,
        BindlessHeap bindless,
        uint size,
        Func<float, float, float> heightFn,
        float minXZ,
        float extent,
        out PlacedSubresourceFootPrint fp)
    {
        var heights = new float[size * size];
        for (uint z = 0; z < size; z++)
        {
            var wz = minXZ + ((z + 0.5f) / size) * extent;
            for (uint x = 0; x < size; x++)
            {
                var wx = minXZ + ((x + 0.5f) / size) * extent;
                heights[z * size + x] = heightFn(wx, wz);
            }
        }

        fp = GetPlacedFootprint(Format.R32_Float, size, size, out var totalBytes);
        var texRes = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R32_Float, size, size, 1, 1, 1, 0, ResourceFlags.None),
            ResourceStates.Common);
        var upload = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(totalBytes),
            ResourceStates.GenericRead);

        var dstSpan = upload.Map<byte>(0, (int)totalBytes);
        for (var y = 0; y < size; y++)
        {
            var rowDst = MemoryMarshal.Cast<byte, float>(dstSpan.Slice((int)(y * fp.Footprint.RowPitch), (int)(size * 4)));
            heights.AsSpan(y * (int)size, (int)size).CopyTo(rowDst);
        }
        upload.Unmap(0, null);

        var srv = bindless.AllocateSrv(texRes, new ShaderResourceViewDescription
        {
            Format = Format.R32_Float,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
        return (new D3D12TrackedResource(texRes, ResourceStates.Common, "Test.RoofHeightTex"), srv, upload);
    }

    private static void UploadTex2D(ID3D12GraphicsCommandList cmd, D3D12TrackedResource tex, ID3D12Resource upload, PlacedSubresourceFootPrint fp)
    {
        tex.Transition(cmd, ResourceStates.CopyDest);
        cmd.CopyTextureRegion(new TextureCopyLocation(tex.Resource, 0), 0, 0, 0, new TextureCopyLocation(upload, fp), null);
        tex.Transition(cmd, ResourceStates.AllShaderResource);
    }

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint w, uint h, out ulong totalBytes)
    {
        var bpp = format switch
        {
            Format.R16G16B16A16_Float => 8u,
            Format.R32_Float => 4u,
            _ => throw new NotSupportedException($"Unsupported format {format}"),
        };
        var rowPitch = (w * bpp + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * h;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint
            {
                Format = format,
                Width = w,
                Height = h,
                Depth = 1,
                RowPitch = rowPitch,
            },
        };
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes) =>
        device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static void CopyTex2D(ID3D12GraphicsCommandList cmd, D3D12TrackedResource src, ID3D12Resource dst, PlacedSubresourceFootPrint fp)
    {
        src.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(dst, fp), 0, 0, 0, new TextureCopyLocation(src.Resource, 0), null);
    }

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

    private static Vector4[] ReadRgba16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint w, uint h)
    {
        var result = new Vector4[w * h];
        var bytes = fp.Footprint.RowPitch * h;
        var span = readback.Map<byte>(0, (int)bytes);
        try
        {
            for (uint y = 0; y < h; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice((int)(y * fp.Footprint.RowPitch), (int)(w * 8)));
                for (uint x = 0; x < w; x++)
                {
                    result[y * w + x] = new Vector4((float)row[(int)(x * 4 + 0)], (float)row[(int)(x * 4 + 1)], (float)row[(int)(x * 4 + 2)], (float)row[(int)(x * 4 + 3)]);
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
            w.Double(0.0); w.Double(0.0); WriteDimAuto(); w.Array(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0); WriteDimAuto(); WriteDimAuto(); w.UInt(0); w.UInt(0);
        }
        void WriteTextNode(string id, string text)
        {
            w.Array(2); w.UInt(1); w.Array(9);
            WriteCommon(id); WriteTextLiteral(text); w.Str("body");
            w.Bool(false); w.Nil(); w.Bool(false); w.Array(0); w.Array(0); w.Nil();
        }
        w.Array(6); w.Str(providerId); w.Str(label); w.Int(version); w.Str(title);
        w.Array(2); w.UInt(0); w.Array(5);
        WriteCommon("hud-card");
        WriteBoxStyle(pad: 14.0, gap: 5.0, margin: 18.0);
        w.Array(4);
        w.Array(2); w.UInt(1); w.Array(2);
        w.Array(2); w.UInt(0); w.Array(4); w.Double(0.0); w.Double(0.0); w.Double(620.0); w.Double(84.0);
        w.Array(2);
        w.Array(2); w.Double(0.0); WriteColorRgba(12, 16, 24, 224);
        w.Array(2); w.Double(1.0); WriteColorRgba(28, 34, 46, 206);
        w.Array(2);
        w.Array(2); w.UInt(0); w.Array(1); WriteColorToken("hud.border"); w.Double(1.5);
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
        public void Int(long v) { if (v >= 0) UInt((ulong)v); else { buf.Add(0xD3); WriteI64(v); } }
        public void Double(double v) { buf.Add(0xCB); Span<byte> t = stackalloc byte[8]; BinaryPrimitives.WriteDoubleBigEndian(t, v); buf.AddRange(t); }
        public void Str(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            if (b.Length <= 31) buf.Add((byte)(0xA0 | b.Length));
            else if (b.Length <= 255) { buf.Add(0xD9); buf.Add((byte)b.Length); }
            else { buf.Add(0xDA); WriteU16((ushort)b.Length); }
            buf.AddRange(b);
        }
        public void Array(int c) { if (c <= 15) buf.Add((byte)(0x90 | c)); else { buf.Add(0xDC); WriteU16((ushort)c); } }
        public byte[] ToArray() => [.. buf];
        private void WriteU16(ushort v) { Span<byte> t = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(t, v); buf.AddRange(t); }
        private void WriteU32(uint v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(t, v); buf.AddRange(t); }
        private void WriteI64(long v) { Span<byte> t = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(t, v); buf.AddRange(t); }
    }

    private static void AssertHudTextPresent(byte[] bgra, int width, int height)
    {
        var bright = 0;
        for (var y = 0; y < Math.Min(height, 64); y++)
        {
            for (var x = 0; x < Math.Min(width, 520); x++)
            {
                var i = (y * width + x) * 4;
                if (bgra[i + 0] > 200 && bgra[i + 1] > 200 && bgra[i + 2] > 200)
                {
                    bright++;
                }
            }
        }
        Assert.True(bright > 80, $"Expected crisp Thing 2.1 HUD text pixels (> 80), got {bright}");
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "Fensalir.sln")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }
        throw new DirectoryNotFoundException("Could not locate Fensalir.sln repo root.");
    }
}
