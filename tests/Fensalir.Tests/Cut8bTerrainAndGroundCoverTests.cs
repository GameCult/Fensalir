using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Trait("Category", "Cpu")]
public sealed class TerrainMultiSliceCpuTests
{
    [Fact]
    public void TerrainSurfaceParamsGpu_SizeIs160Bytes()
    {
        Assert.Equal(160, Marshal.SizeOf<TerrainSurfaceParamsGpu>());
        Assert.Equal(160, Unsafe.SizeOf<TerrainSurfaceParamsGpu>());
    }
}

[Collection("D3D12Gpu")]
public sealed class Cut8bTerrainAndGroundCoverTests
{
    private const uint ProofWidth = 1280;
    private const uint ProofHeight = 720;
    private const float TileSize = 192f;
    private const uint DemSize = 256;

    [Fact]
    public void TerrainPass_TileBakeCraterAndLeadrPsdInvariants()
    {
        using var device = FensalirDevice.CreateHeadless(128, 128, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var terrainPass = new TerrainPass(device, bindless, frameCount: frameRing.FrameCount);

        var (demTex, demSrv, demUpload) = CreateSyntheticDem(device.Device, bindless, DemSize, TileSize, out var demFp);
        using var _demTex = demTex;
        using var _demUpload = demUpload;

        var brushes = new[]
        {
            TerrainBrushGpu.CreateCrater(0f, 0f, radius: 12f, depthMeters: 3.5f),
            TerrainBrushGpu.CreateScorch(0f, 0f, radius: 8f),
        };

        var dhFp = GetPlacedFootprint(TerrainPass.DeltaHeightFormat, terrainPass.DeltaTexSize, terrainPass.DeltaTexSize, out var dhSize);
        var m1Mip0Fp = GetPlacedFootprint(TerrainPass.LeadrM1Format, terrainPass.LeadrSize, terrainPass.LeadrSize, out var m1Mip0Size);
        var m2Mip0Fp = GetPlacedFootprint(TerrainPass.LeadrM2Format, terrainPass.LeadrSize, terrainPass.LeadrSize, out var m2Mip0Size);
        const uint mip4 = 4;
        var mip4Size = terrainPass.LeadrSize >> (int)mip4;
        var m1Mip4Fp = GetPlacedFootprint(TerrainPass.LeadrM1Format, mip4Size, mip4Size, out var m1Mip4Bytes);
        var m2Mip4Fp = GetPlacedFootprint(TerrainPass.LeadrM2Format, mip4Size, mip4Size, out var m2Mip4Bytes);

        using var dhReadback = CreateReadback(device.Device, dhSize);
        using var m1Mip0Rb = CreateReadback(device.Device, m1Mip0Size);
        using var m2Mip0Rb = CreateReadback(device.Device, m2Mip0Size);
        using var m1Mip4Rb = CreateReadback(device.Device, m1Mip4Bytes);
        using var m2Mip4Rb = CreateReadback(device.Device, m2Mip4Bytes);

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

        UploadDemOnCmd(cmd, demTex, demUpload, demFp);
        var demInfo = new Vector4(0f, 0f, TileSize, DemSize);

        terrainPass.RecordTileBake(
            cmd, slot.Index,
            tileOriginXz: new Vector2(-TileSize * 0.5f, -TileSize * 0.5f),
            tileSize: TileSize,
            brushes: brushes,
            clearAlbedoLinear: new Vector3(0.08f, 0.11f, 0.05f),
            isSion: true,
            baseDemSrv: demSrv,
            demInfo: demInfo);

        terrainPass.RecordLeadrBake(cmd, slot.Index, demSrv, demInfo, subSamples: 2, isOuterAlps: false);

        CopyTex2DSub(cmd, terrainPass.DeltaHeightTexture, 0, dhReadback, dhFp);
        CopyTex2DSub(cmd, terrainPass.LeadrM1Texture, 0, m1Mip0Rb, m1Mip0Fp);
        CopyTex2DSub(cmd, terrainPass.LeadrM2Texture, 0, m2Mip0Rb, m2Mip0Fp);
        CopyTex2DSub(cmd, terrainPass.LeadrM1Texture, mip4, m1Mip4Rb, m1Mip4Fp);
        CopyTex2DSub(cmd, terrainPass.LeadrM2Texture, mip4, m2Mip4Rb, m2Mip4Fp);

        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        bindless.Free(demSrv);
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        // 1. Crater & scorch checks on deltaHeight (388x388 covering [-96, 96]m with gutterStart=2.0)
        var dh = ReadRgba16f(dhReadback, dhFp, terrainPass.DeltaTexSize, terrainPass.DeltaTexSize);
        var centerIdx = (int)(TerrainPass.DefaultInnerSpan / 2 + TerrainPass.DefaultGutterStart);
        var center = dh[centerIdx * (int)terrainPass.DeltaTexSize + centerIdx];
        Assert.True(center.X < -2.0f, $"Expected crater center dh < -2.0 m, got {center.X:F3}");
        Assert.True(center.Z > 0.5f, $"Expected crater center scorch > 0.5, got {center.Z:F3}");

        // Sample rim at ~0.775 * radius = ~9.3m -> 18.6 texels from center (step = 0.5m/texel)
        var rimMaxDh = float.MinValue;
        for (var dx = 14; dx <= 22; dx++)
        {
            rimMaxDh = MathF.Max(rimMaxDh, dh[centerIdx * (int)terrainPass.DeltaTexSize + (centerIdx + dx)].X);
        }
        Assert.True(rimMaxDh > 0.2f, $"Expected crater rim ejecta dh > 0.2 m, got {rimMaxDh:F3}");

        // 2. LEADR PSD covariance invariant on mip 0 and mip 4
        AssertLeadrPsdInvariant(m1Mip0Rb, m1Mip0Fp, m2Mip0Rb, m2Mip0Fp, terrainPass.LeadrSize, "mip0");
        AssertLeadrPsdInvariant(m1Mip4Rb, m1Mip4Fp, m2Mip4Rb, m2Mip4Fp, mip4Size, "mip4");
    }

    [Fact]
    public void GroundCoverPass_CullsOnGpu_ExcludesCraters_AndWritesWindMotionVectors()
    {
        const uint w = 320;
        const uint h = 180;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var terrainPass = new TerrainPass(device, bindless, frameCount: frameRing.FrameCount);
        using var groundCoverPass = new GroundCoverPass(device, bindless, frameCount: frameRing.FrameCount);

        var (demTex, demSrv, demUpload) = CreateSyntheticDem(device.Device, bindless, DemSize, TileSize, out var demFp);
        using var _demTex = demTex;
        using var _demUpload = demUpload;

        var craterCenter = new Vector2(0f, 0f);
        const float craterRadius = 12f;
        var brushes = new[]
        {
            TerrainBrushGpu.CreateCrater(craterCenter.X, craterCenter.Y, craterRadius, depthMeters: 3.5f),
            TerrainBrushGpu.CreateScorch(craterCenter.X, craterCenter.Y, radius: 9f),
        };

        var camPos = new Vector3(0f, 6.5f, 34f);
        var target = new Vector3(0f, 1.5f, -10f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)w / h, 0.25f, 500f);
        var viewProj = view * proj;
        var sunDir = Vector3.Normalize(new Vector3(0.45f, 0.65f, -0.55f));
        var demInfo = new Vector4(0f, 0f, TileSize, DemSize);

        var argBytes = (ulong)(Unsafe.SizeOf<GroundCoverIndirectCmdGpu>() * 3);
        var instStride = (ulong)Unsafe.SizeOf<GroundCoverInstanceGpu>();
        var instBytes = instStride * GroundCoverLayout.MaxVisibleInstances;
        var velFp = GetPlacedFootprint(PbrMeshPass.VelocityFormat, w, h, out var velBytes);

        using var argRb = CreateReadback(device.Device, argBytes);
        using var instRb = CreateReadback(device.Device, instBytes);
        using var velRb = CreateReadback(device.Device, velBytes);

        GroundCoverFrameGpu BuildGcFrame(float t, float prevT)
        {
            GroundCoverPass.ExtractFrustumPlanes(viewProj, out var p0, out var p1, out var p2, out var p3, out var p4, out var p5);
            return new GroundCoverFrameGpu
            {
                ViewProj = viewProj,
                FrustumPlane0 = p0,
                FrustumPlane1 = p1,
                FrustumPlane2 = p2,
                FrustumPlane3 = p3,
                FrustumPlane4 = p4,
                FrustumPlane5 = p5,
                CamPosTime = new Vector4(camPos, t),
                SunDirEnergy = new Vector4(sunDir, 6f),
                SunColorPrevTime = new Vector4(1f, 0.95f, 0.85f, prevT),
                DemParams = new Vector4(0f, 0f, DemSize, TileSize),
                DeltaTile0 = new Vector4(-TileSize * 0.5f, -TileSize * 0.5f, TileSize, 1f),
                DeltaTexParams = new Vector4(TerrainPass.DefaultInnerSpan, TerrainPass.DefaultDeltaTexSize, TerrainPass.DefaultGutterCenter, 1f),
                MapHeightBounds = new Vector4(-20f, 40f, -20f, 40f),
                BaseDemSrv = demSrv.Index,
                DeltaHeightSrv = terrainPass.DeltaHeightSrv.Index,
                ShadowDataSrv = BindlessSrv.Invalid.Index,
                HasBaseDem = 1u,
            };
        }

        var terrainParams = new TerrainSurfaceParamsGpu
        {
            TileOriginSizeInner = new Vector4(-TileSize * 0.5f, -TileSize * 0.5f, TileSize, TerrainPass.DefaultInnerSpan),
            LeafOriginSizeQuads = new Vector4(-TileSize * 0.5f, -TileSize * 0.5f, TileSize, terrainPass.PatchQuads),
            NeighborQuads = new Vector4(terrainPass.PatchQuads),
            MorphTexGutter = new Vector4(0f, 0f, TerrainPass.DefaultDeltaTexSize, TerrainPass.DefaultGutterCenter),
            DemInfo = new Vector4(0f, 0f, TileSize, DemSize),
            BoundsAndFlags = new Vector4(-20f, 40f, 1f, 1f),
            IsSion = 1u,
            BaseDemSrv = demSrv.Index,
            DeltaHeightSrv = terrainPass.DeltaHeightSrv.Index,
            DeltaAlbedoSrv = terrainPass.DeltaAlbedoSrv.Index,
            LeadrM1Srv = terrainPass.LeadrM1Srv.Index,
            LeadrM2Srv = terrainPass.LeadrM2Srv.Index,
            ShadowDataSrv = BindlessSrv.Invalid.Index,
            HasBaseDem = 1u,
            TimeAndSun = new Vector4(0f, 0f, 6f, 0.8f),
            BaseTintAndSnowY = new Vector4(0.08f, 0.11f, 0.05f, 18f),
        };

        var emptyLighting = new FrameLightingDataGpu
        {
            IrradianceSrv = BindlessSrv.Invalid.Index,
            PmremSrv = BindlessSrv.Invalid.Index,
            BrdfLutSrv = BindlessSrv.Invalid.Index,
            ShadowDataSrv = BindlessSrv.Invalid.Index,
            AoSrv = BindlessSrv.Invalid.Index,
            ContactShadowSrv = BindlessSrv.Invalid.Index,
            LightBufferSrv = BindlessSrv.Invalid.Index,
            TileLightHeaderSrv = BindlessSrv.Invalid.Index,
            TileLightIndicesSrv = BindlessSrv.Invalid.Index,
            ViewportWidth = w,
            ViewportHeight = h,
        };

        // Frame 0: bake terrain + LEADR + cull + render at t=0.0
        {
            var slot = frameRing.BeginFrame();
            pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            pbrPass.UpdateFrameLighting(slot.Index, emptyLighting);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            UploadDemOnCmd(cmd, demTex, demUpload, demFp);
            terrainPass.RecordTileBake(cmd, slot.Index, new Vector2(-TileSize * 0.5f, -TileSize * 0.5f), TileSize, brushes, new Vector3(0.08f, 0.11f, 0.05f), true, demSrv, demInfo);
            terrainPass.RecordLeadrBake(cmd, slot.Index, demSrv, demInfo, subSamples: 2);
            groundCoverPass.RecordCull(cmd, slot.Index, BuildGcFrame(0f, 0f), ring1Radius: 55f, ring1Spacing: 1.25f, ring2Radius: 95f, ring2Spacing: 4.0f);

            terrainPass.Record(cmd, slot.Index, pbrPass, terrainParams, useDepthPrepassReadOnly: false, clearRenderTargets: true);
            groundCoverPass.Record(cmd, slot.Index, pbrPass, useDepthPrepassReadOnly: false);

            // Copy indirect args + instance buffer for CPU verification
            groundCoverPass.IndirectArgBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(argRb, 0, groundCoverPass.IndirectArgBuffer.Resource, 0, argBytes);
            groundCoverPass.IndirectArgBuffer.Transition(cmd, ResourceStates.IndirectArgument);

            groundCoverPass.InstanceBuffer.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyBufferRegion(instRb, 0, groundCoverPass.InstanceBuffer.Resource, 0, instBytes);
            groundCoverPass.InstanceBuffer.Transition(cmd, ResourceStates.AllShaderResource);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Frame 1: advance wind time by 0.25 s (static camera) and capture velocity buffer
        {
            var slot = frameRing.BeginFrame();
            pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            pbrPass.UpdateFrameLighting(slot.Index, emptyLighting);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            groundCoverPass.RecordCull(cmd, slot.Index, BuildGcFrame(0.25f, 0.0f), ring1Radius: 55f, ring1Spacing: 1.25f, ring2Radius: 95f, ring2Spacing: 4.0f);
            terrainPass.Record(cmd, slot.Index, pbrPass, terrainParams, useDepthPrepassReadOnly: false, clearRenderTargets: true);
            groundCoverPass.Record(cmd, slot.Index, pbrPass, useDepthPrepassReadOnly: false);
            CopyTex2DSub(cmd, pbrPass.VelocityTarget, 0, velRb, velFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        bindless.Free(demSrv);
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        // Verify indirect counts
        var argSpan = argRb.Map<GroundCoverIndirectCmdGpu>(0, 3);
        var c0 = argSpan[0].InstanceCount;
        var c1 = argSpan[1].InstanceCount;
        var c2 = argSpan[2].InstanceCount;
        argRb.Unmap(0, null);
        var total = c0 + c1 + c2;
        Assert.True(total > 100 && total < GroundCoverLayout.MaxVisibleInstances,
            $"Expected 100 < totalInstances < {GroundCoverLayout.MaxVisibleInstances}, got c0={c0}, c1={c1}, c2={c2} (total={total})");

        // Verify zero instances survive inside the crater pit (radius < 7.0m where pit dh < -0.15m)
        var instSpan = instRb.Map<GroundCoverInstanceGpu>(0, (int)GroundCoverLayout.MaxVisibleInstances);
        try
        {
            for (var i = 0; i < (int)c0; i++)
            {
                var p = instSpan[(int)GroundCoverLayout.Cmd0FirstInstance + i].PosScale;
                var d = Vector2.Distance(new Vector2(p.X, p.Z), craterCenter);
                Assert.True(d > 7.0f, $"Grass instance leaked inside crater at ({p.X:F2}, {p.Z:F2}), d={d:F2}");
            }
            for (var i = 0; i < (int)c1; i++)
            {
                var p = instSpan[(int)GroundCoverLayout.Cmd1FirstInstance + i].PosScale;
                var d = Vector2.Distance(new Vector2(p.X, p.Z), craterCenter);
                Assert.True(d > 7.0f, $"Shrub instance leaked inside crater at ({p.X:F2}, {p.Z:F2}), d={d:F2}");
            }
        }
        finally
        {
            instRb.Unmap(0, null);
        }

        // Verify non-zero wind motion vectors exist on foliage while static terrain stays near 0
        var vel = ReadRg16f(velRb, velFp, w, h);
        var maxVel = 0f;
        var staticZeroCount = 0;
        foreach (var v in vel)
        {
            var mag = v.Length();
            if (mag > maxVel) maxVel = mag;
            if (mag < 1e-4f) staticZeroCount++;
        }
        Assert.True(maxVel > 1e-4f, $"Expected non-zero wind motion vectors (> 1e-4), got maxVel={maxVel:E3}");
        Assert.True(staticZeroCount > vel.Length / 4, $"Expected static terrain pixels to have near-zero velocity, got only {staticZeroCount}/{vel.Length}");
    }

    [Fact]
    public void Cut8bOutdoorTerrainAndFoliage_FullPipelineProof()
    {
        var repoRoot = FindRepoRoot();
        var fontPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");
        var irrPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_irradiance.dds");
        var pmremPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_pmrem.dds");
        var outputPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut8b", "terrain_foliage_c8b.png");

        using var device = FensalirDevice.CreateHeadless(ProofWidth, ProofHeight, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
        using var ibl = IblResources.LoadAndBake(device, bindless, irrPath, pmremPath);
        using var shadowPass = new ShadowPass(device, bindless, frameCount: frameRing.FrameCount);
        using var terrainPass = new TerrainPass(device, bindless, frameCount: frameRing.FrameCount);
        using var groundCoverPass = new GroundCoverPass(device, bindless, frameCount: frameRing.FrameCount);

        var sunDir = Vector3.Normalize(new Vector3(0.55f, 0.28f, -0.78f));
        var sunColor = new Vector3(1.0f, 0.86f, 0.66f);
        var preset = AtmospherePreset.ClearSion(sunDir);
        using var atmospherePass = new AtmospherePass(device, bindless, preset, frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        using var contactShadowPass = new ContactShadowPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
        using var taaPass = new TaaPass(device, bindless, ProofWidth, ProofHeight);
        using var postPass = new PostPass(device, bindless, ProofWidth, ProofHeight);
        using var thingPass = new ThingOverlayPass(device, bindless, ProofWidth, ProofHeight, "fensalir.cut8b", fontPath, frameCount: frameRing.FrameCount);

        ConfigureHud(
            thingPass,
            "fensalir.cut8b",
            "FENSALIR v2 // CUT 8b TERRAIN & FOLIAGE",
            "CDLOD + LEADR + CRATERS | INDIRECT GRASS | WIND MV | VOLUMETRIC PLUME");

        var (demTex, demSrv, demUpload) = CreateSyntheticDem(device.Device, bindless, DemSize, TileSize, out var demFp);
        using var _demTex = demTex;
        using var _demUpload = demUpload;

        var craterCenter = new Vector2(-4f, -12f);
        var brushes = new[]
        {
            TerrainBrushGpu.CreateCrater(craterCenter.X, craterCenter.Y, radius: 11f, depthMeters: 3.4f),
            TerrainBrushGpu.CreateScorch(craterCenter.X, craterCenter.Y, radius: 14f),
            TerrainBrushGpu.CreateRubble(craterCenter.X + 7f, craterCenter.Y + 4f, radius: 5.5f, moundHeight: 1.2f),
        };

        var camPos = new Vector3(8f, 6.5f, 26f);
        var target = new Vector3(-2f, 2.8f, -18f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(52f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, 0.25f, 600f);
        var viewProjUnjittered = view * projUnjittered;
        Assert.True(Matrix4x4.Invert(viewProjUnjittered, out var invViewProjUnjittered));

        var demInfo = new Vector4(0f, 0f, TileSize, DemSize);
        var emitters = new[]
        {
            VolumetricEmitterGpu.CreateFireball(new Vector3(craterCenter.X, 1.8f, craterCenter.Y), radius: 3.8f, tempK: 2650f, density: 2.6f, emissiveBoost: 8.5f),
            VolumetricEmitterGpu.CreateSmoke(
                new Vector3(craterCenter.X, 2.5f, craterCenter.Y),
                new Vector3(craterCenter.X + 3.5f, 16.0f, craterCenter.Y - 2.0f),
                radiusA: 3.2f,
                radiusB: 7.5f,
                density: 1.5f),
        };
        var clouds = CloudParamsGpu.Cumulus(cover: 0.48f);
        var heightFog = HeightFogParamsGpu.FromValleyFog(
            density: 0.0022f,
            baseY: 0f,
            heightFalloff: 0.06f,
            maxDistance: 260f,
            albedo: new Vector3(0.75f, 0.78f, 0.85f),
            phaseG: 0.45f);

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, ProofWidth, ProofHeight, out var hdrBytes);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);

        // Bake terrain delta + LEADR once on frame 0
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            UploadDemOnCmd(cmd, demTex, demUpload, demFp);
            terrainPass.RecordTileBake(cmd, slot.Index, new Vector2(-TileSize * 0.5f, -TileSize * 0.5f), TileSize, brushes, new Vector3(0.08f, 0.11f, 0.05f), true, demSrv, demInfo);
            terrainPass.RecordLeadrBake(cmd, slot.Index, demSrv, demInfo, subSamples: 2);
            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        taaPass.ResetHistory();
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

            var t = frameIndex * 0.032f;
            var prevT = frameIndex == 0 ? 0f : (frameIndex - 1) * 0.032f;
            var jitterPx = TaaPass.GetJitterPixels((int)frameIndex);
            var jitterNdc = TaaPass.JitterPixelsToNdc(jitterPx, ProofWidth, ProofHeight);
            var projJittered = TaaPass.ApplyProjectionJitter(projUnjittered, jitterPx, ProofWidth, ProofHeight);
            var viewProjJittered = view * projJittered;
            Assert.True(Matrix4x4.Invert(projJittered, out var invProjJittered));

            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProjUnjittered, viewProjUnjittered, viewProjJittered, camPos, jitterNdc, prevJitterNdc);
            GroundCoverPass.ExtractFrustumPlanes(viewProjUnjittered, out var p0, out var p1, out var p2, out var p3, out var p4, out var p5);
            var gcFrame = new GroundCoverFrameGpu
            {
                ViewProj = viewProjUnjittered,
                FrustumPlane0 = p0,
                FrustumPlane1 = p1,
                FrustumPlane2 = p2,
                FrustumPlane3 = p3,
                FrustumPlane4 = p4,
                FrustumPlane5 = p5,
                CamPosTime = new Vector4(camPos, t),
                SunDirEnergy = new Vector4(sunDir, 6.5f),
                SunColorPrevTime = new Vector4(sunColor, prevT),
                DemParams = new Vector4(0f, 0f, DemSize, TileSize),
                DeltaTile0 = new Vector4(-TileSize * 0.5f, -TileSize * 0.5f, TileSize, 1f),
                DeltaTexParams = new Vector4(TerrainPass.DefaultInnerSpan, TerrainPass.DefaultDeltaTexSize, TerrainPass.DefaultGutterCenter, 1f),
                MapHeightBounds = new Vector4(-20f, 40f, -20f, 40f),
                BaseDemSrv = demSrv.Index,
                DeltaHeightSrv = terrainPass.DeltaHeightSrv.Index,
                ShadowDataSrv = BindlessSrv.Invalid.Index,
                HasBaseDem = 1u,
            };

            var terrainParams = new TerrainSurfaceParamsGpu
            {
                TileOriginSizeInner = new Vector4(-TileSize * 0.5f, -TileSize * 0.5f, TileSize, TerrainPass.DefaultInnerSpan),
                LeafOriginSizeQuads = new Vector4(-TileSize * 0.5f, -TileSize * 0.5f, TileSize, terrainPass.PatchQuads),
                NeighborQuads = new Vector4(terrainPass.PatchQuads),
                MorphTexGutter = new Vector4(0f, 0f, TerrainPass.DefaultDeltaTexSize, TerrainPass.DefaultGutterCenter),
                DemInfo = new Vector4(0f, 0f, TileSize, DemSize),
                BoundsAndFlags = new Vector4(-20f, 40f, 1f, 1f),
                IsSion = 1u,
                BaseDemSrv = demSrv.Index,
                DeltaHeightSrv = terrainPass.DeltaHeightSrv.Index,
                DeltaAlbedoSrv = terrainPass.DeltaAlbedoSrv.Index,
                LeadrM1Srv = terrainPass.LeadrM1Srv.Index,
                LeadrM2Srv = terrainPass.LeadrM2Srv.Index,
                ShadowDataSrv = BindlessSrv.Invalid.Index,
                HasBaseDem = 1u,
                TimeAndSun = new Vector4(t, prevT, 6.5f, 1.0f),
                BaseTintAndSnowY = new Vector4(0.08f, 0.11f, 0.05f, 14f),
            };

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            // 1. GPU cull ground cover
            groundCoverPass.RecordCull(cmd, slot.Index, gcFrame, ring1Radius: 68f, ring1Spacing: 1.15f, ring2Radius: 110f, ring2Spacing: 3.8f);

            // 2. Depth prepass (Terrain + alpha-masked GroundCover)
            terrainPass.RecordDepthPrepass(cmd, slot.Index, pbrPass, terrainParams, clearDepth: true);
            groundCoverPass.RecordDepthPrepass(cmd, slot.Index, pbrPass);

            // 3. Contact shadows + Volumetrics reading Reverse-Z depth
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            contactShadowPass.RecordCompute(cmd, slot.Index, pbrPass.DepthSrv, view, projJittered, invProjJittered, sunDir, rayLength: 1.5f, thickness: 0.25f, bias: 0.02f, strength: 0.75f);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                heightFog, clouds, emitters,
                sunDir, sunIntensity: 18f, sunColor: sunColor,
                brickmapConfig: VolumetricBrickmapConfig.Default,
                frameIndex: frameIndex, timeSeconds: t, cameraPos: camPos);

            // 4. Shade Terrain + GroundCover into 4-RT G-Buffer MRT with live 4-split PSSM + IBL
            var shadowSrv = shadowPass.Record(
                cmd, slot.Index, camPos, target, Vector3.UnitY,
                52f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, 0.25f, 180f,
                sunDir, sunColor, 10.5f, 0.95f, []);
            pbrPass.UpdateFrameLighting(slot.Index, new FrameLightingDataGpu
            {
                IrradianceSrv = ibl.IrradianceSrv.Index,
                PmremSrv = ibl.PmremSrv.Index,
                BrdfLutSrv = ibl.BrdfLutSrv.Index,
                PmremMipCount = ibl.PmremMipCount,
                ShadowDataSrv = shadowSrv.Index,
                AoSrv = BindlessSrv.Invalid.Index,
                ContactShadowSrv = contactShadowPass.ContactShadowSrv.Index,
                LightBufferSrv = BindlessSrv.Invalid.Index,
                TileLightHeaderSrv = BindlessSrv.Invalid.Index,
                TileLightIndicesSrv = BindlessSrv.Invalid.Index,
                ViewportWidth = ProofWidth,
                ViewportHeight = ProofHeight,
            });
            contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.PixelShaderResource);
            terrainPass.Record(cmd, slot.Index, pbrPass, terrainParams, useDepthPrepassReadOnly: true, clearRenderTargets: true);
            groundCoverPass.Record(cmd, slot.Index, pbrPass, useDepthPrepassReadOnly: true);

            // 5. Sky + Volumetric Resolve + TAA/RCAS + Post/ACES + Thing 2.1 HUD
            skyPass.Record(cmd, pbrPass, invViewProjUnjittered, atmospherePass, sunDir, 18f, 1.45f, sunColor);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

            if (frameIndex == 7)
            {
                CopyTex2DSub(cmd, pbrPass.HdrColor, 0, hdrRb, hdrFp);
            }

            taaPass.Record(
                cmd, camSrv, pbrPass.HdrColor, pbrPass.HdrColorSrv,
                pbrPass.DepthTarget, pbrPass.DepthSrv, pbrPass.VelocityTarget, pbrPass.VelocitySrv,
                frameIndex);

            contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.Common);

            var rtv = device.GetCurrentRtv();
            postPass.Record(cmd, taaPass.OutputHdr, taaPass.OutputSrv, rtv, exposure: 1.25f, bloomIntensity: 0.22f);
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
        bindless.Free(demSrv);
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors in Cut 8b proof, got {errors.Count}:\n{string.Join("\n", errors)}");

        var hdrPx = ReadRgba16f(hdrRb, hdrFp, ProofWidth, ProofHeight);
        var nonBlack = 0;
        double lumaSum = 0;
        foreach (var p in hdrPx)
        {
            var luma = 0.2126f * p.X + 0.7152f * p.Y + 0.0722f * p.Z;
            lumaSum += luma;
            if (luma > 0.01f) nonBlack++;
        }
        var meanLuma = (float)(lumaSum / hdrPx.Length);
        Assert.True(nonBlack > hdrPx.Length / 2, $"Expected mostly non-black terrain/foliage/sky pixels, got {nonBlack}/{hdrPx.Length}");
        // Guard against inverted PSSM shadow comparison (which leaves 100% of terrain/foliage in shadow, meanLuma < 0.12)
        Assert.True(meanLuma > 0.15f, $"Expected sunlit terrain + sky meanLuma > 0.15 (PSSM Standard-Z guard), got {meanLuma:F4}");

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var bgra = device.ReadHeadlessBgraPixels();
        PngImageWriter.WriteBgra(outputPath, (int)ProofWidth, (int)ProofHeight, bgra);
        AssertHudTextPresent(bgra, (int)ProofWidth, (int)ProofHeight);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void TerrainPass_MultiTileSlices_DoNotClobberInSingleCommandList()
    {
        const uint w = 256;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var terrainPass = new TerrainPass(device, bindless, frameCount: frameRing.FrameCount, maxSurfaceSlicesPerFrame: 4);

        var camPos = new Vector3(0f, 30f, 0.01f);
        var target = new Vector3(0f, 0f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, -Vector3.UnitZ);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), (float)w / h, 0.25f, 200f);
        var viewProj = view * proj;

        var emptyLighting = new FrameLightingDataGpu
        {
            IrradianceSrv = BindlessSrv.Invalid.Index,
            PmremSrv = BindlessSrv.Invalid.Index,
            BrdfLutSrv = BindlessSrv.Invalid.Index,
            ShadowDataSrv = BindlessSrv.Invalid.Index,
            AoSrv = BindlessSrv.Invalid.Index,
            ContactShadowSrv = BindlessSrv.Invalid.Index,
            LightBufferSrv = BindlessSrv.Invalid.Index,
            TileLightHeaderSrv = BindlessSrv.Invalid.Index,
            TileLightIndicesSrv = BindlessSrv.Invalid.Index,
            ViewportWidth = w,
            ViewportHeight = h,
        };

        TerrainSurfaceParamsGpu MakeFlatTile(float originX, float heightM, bool isSion) => new()
        {
            TileOriginSizeInner = new Vector4(originX, -10f, 20f, TerrainPass.DefaultInnerSpan),
            LeafOriginSizeQuads = new Vector4(originX, -10f, 20f, terrainPass.PatchQuads),
            NeighborQuads = new Vector4(terrainPass.PatchQuads),
            MorphTexGutter = new Vector4(0f, 0f, TerrainPass.DefaultDeltaTexSize, TerrainPass.DefaultGutterCenter),
            DemInfo = new Vector4(0f, 0f, 40f, 2f),
            BoundsAndFlags = new Vector4(heightM, heightM, 0f, 0f),
            IsSion = isSion ? 1u : 0u,
            BaseDemSrv = BindlessSrv.Invalid.Index,
            DeltaHeightSrv = BindlessSrv.Invalid.Index,
            DeltaAlbedoSrv = BindlessSrv.Invalid.Index,
            LeadrM1Srv = BindlessSrv.Invalid.Index,
            LeadrM2Srv = BindlessSrv.Invalid.Index,
            ShadowDataSrv = BindlessSrv.Invalid.Index,
            HasBaseDem = 0u,
            TimeAndSun = new Vector4(0f, 0f, 6f, 1.0f),
            BaseTintAndSnowY = new Vector4(0.08f, 0.11f, 0.05f, 100f),
        };

        var tileLeftSion = MakeFlatTile(-20f, 2f, isSion: true);
        var tileRightSand = MakeFlatTile(0f, 8f, isSion: false);

        var albFp = GetPlacedFootprint(PbrMeshPass.AlbedoMetallicFormat, w, h, out var albBytes);
        using var albRbBatched = CreateReadback(device.Device, albBytes);
        using var albRbExplicit = CreateReadback(device.Device, albBytes);

        // 1. Batched BeginFrame + RecordDepthPrepassTiles + RecordTiles(useDepthPrepassReadOnly: true) in ONE command list
        int firstSlotIndex;
        {
            var slot = frameRing.BeginFrame();
            firstSlotIndex = slot.Index;
            pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            pbrPass.UpdateFrameLighting(slot.Index, emptyLighting);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            terrainPass.BeginFrame(slot.Index);
            var tiles = new[] { tileLeftSion, tileRightSand };

            // Empty spans should be no-ops when clear* is false and consume 0 slices
            terrainPass.RecordDepthPrepassTiles(cmd, slot.Index, pbrPass, ReadOnlySpan<TerrainSurfaceParamsGpu>.Empty, clearDepth: false);
            terrainPass.RecordTiles(cmd, slot.Index, pbrPass, ReadOnlySpan<TerrainSurfaceParamsGpu>.Empty, clearRenderTargets: false);

            terrainPass.RecordDepthPrepassTiles(cmd, slot.Index, pbrPass, tiles, clearDepth: true);
            terrainPass.RecordTiles(cmd, slot.Index, pbrPass, tiles, useDepthPrepassReadOnly: true, clearRenderTargets: true);
            CopyTex2DSub(cmd, pbrPass.AlbedoMetallicTarget, 0, albRbBatched, albFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        AssertLeftSionRightSand(albRbBatched, albFp, w, h, "batched RecordDepthPrepassTiles + RecordTiles");

        // 2. Slice exhaustion throws InvalidOperationException, BeginFrame resets cursor, and explicit tileSlice 0/1 works in ONE command list
        {
            var slot = frameRing.BeginFrame();
            pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            pbrPass.UpdateFrameLighting(slot.Index, emptyLighting);
            pbrPass.UpdateFrameCamera(firstSlotIndex, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            pbrPass.UpdateFrameLighting(firstSlotIndex, emptyLighting);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            // firstSlotIndex has 4/4 slices consumed from pass 1
            Assert.Throws<InvalidOperationException>(() =>
                terrainPass.RecordTiles(cmd, firstSlotIndex, pbrPass, new[] { tileLeftSion }));
            Assert.Throws<InvalidOperationException>(() =>
                terrainPass.RecordDepthPrepassTiles(cmd, firstSlotIndex, pbrPass, new[] { tileLeftSion }));

            // BeginFrame resets cursor so batched recording succeeds again on firstSlotIndex
            terrainPass.BeginFrame(firstSlotIndex);
            terrainPass.RecordDepthPrepassTiles(cmd, firstSlotIndex, pbrPass, new[] { tileLeftSion, tileRightSand }, clearDepth: true);

            // Explicit tileSlice 0 and 1 in ONE command list on slot.Index
            terrainPass.Record(cmd, slot.Index, pbrPass, tileLeftSion, useDepthPrepassReadOnly: false, clearRenderTargets: true, tileSlice: 0);
            terrainPass.Record(cmd, slot.Index, pbrPass, tileRightSand, useDepthPrepassReadOnly: false, clearRenderTargets: false, tileSlice: 1);
            CopyTex2DSub(cmd, pbrPass.AlbedoMetallicTarget, 0, albRbExplicit, albFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
        AssertLeftSionRightSand(albRbExplicit, albFp, w, h, "explicit tileSlice 0/1");
    }

    private static void AssertLeftSionRightSand(
        ID3D12Resource readback,
        PlacedSubresourceFootPrint fp,
        uint width,
        uint height,
        string label)
    {
        var pixels = ReadRgba8Unorm(readback, fp, width, height);
        for (var y = 60; y <= 68; y++)
        {
            for (var x = 84; x <= 92; x++)
            {
                var p = pixels[y * (int)width + x];
                Assert.True(p.Y > p.X + 0.01f && p.Y > 0.05f,
                    $"[{label}] Expected green Sion turf (G > R) at left pixel ({x},{y}), got {p}");
            }
            for (var x = 174; x <= 182; x++)
            {
                var p = pixels[y * (int)width + x];
                Assert.True(p.X > p.Y + 0.10f && p.X > 0.30f,
                    $"[{label}] Expected desert sand (R > G) at right pixel ({x},{y}), got {p}");
            }
        }
    }

    private static void UploadDemOnCmd(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource demTex,
        ID3D12Resource upload,
        PlacedSubresourceFootPrint fp)
    {
        demTex.Transition(cmd, ResourceStates.CopyDest);
        cmd.CopyTextureRegion(new TextureCopyLocation(demTex.Resource, 0), 0, 0, 0, new TextureCopyLocation(upload, fp), null);
        demTex.Transition(cmd, ResourceStates.AllShaderResource);
    }

    private static (D3D12TrackedResource Texture, BindlessSrv Srv, ID3D12Resource Upload) CreateSyntheticDem(
        ID3D12Device device, BindlessHeap bindless, uint size, float worldSize, out PlacedSubresourceFootPrint fp)
    {
        var heights = new float[size * size];
        for (uint z = 0; z < size; z++)
        {
            var wz = ((float)z / (size - 1) - 0.5f) * worldSize;
            for (uint x = 0; x < size; x++)
            {
                var wx = ((float)x / (size - 1) - 0.5f) * worldSize;
                // Gentle Alpine valley floor with surrounding ridges
                var ridge = MathF.Max(0f, (MathF.Abs(wx) - 24f) * 0.14f) + MathF.Max(0f, (-wz - 28f) * 0.28f);
                var rolling = MathF.Sin(wx * 0.08f) * MathF.Cos(wz * 0.07f) * 1.4f + MathF.Sin(wx * 0.22f + wz * 0.18f) * 0.35f;
                heights[z * size + x] = rolling + ridge;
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
            var row = MemoryMarshal.Cast<byte, float>(dstSpan.Slice(y * (int)fp.Footprint.RowPitch, (int)(size * 4)));
            heights.AsSpan(y * (int)size, (int)size).CopyTo(row);
        }
        upload.Unmap(0, null);

        var srv = bindless.AllocateSrv(texRes, new ShaderResourceViewDescription
        {
            Format = Format.R32_Float,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 },
        });
        var tracked = new D3D12TrackedResource(texRes, ResourceStates.Common, "Test.SyntheticDem");
        return (tracked, srv, upload);
    }

    private static void AssertLeadrPsdInvariant(
        ID3D12Resource m1Rb, PlacedSubresourceFootPrint m1Fp,
        ID3D12Resource m2Rb, PlacedSubresourceFootPrint m2Fp,
        uint size, string label)
    {
        var m1 = ReadRg16f(m1Rb, m1Fp, size, size);
        var m2 = ReadRgba16f(m2Rb, m2Fp, size, size);
        var nonZeroSlopes = 0;
        for (var i = 0; i < m1.Length; i++)
        {
            var eSx = m1[i].X;
            var eSy = m1[i].Y;
            var eSx2 = m2[i].X;
            var eSy2 = m2[i].Y;
            var eSxsy = m2[i].Z;
            Assert.True(float.IsFinite(eSx) && float.IsFinite(eSy) && float.IsFinite(eSx2) && float.IsFinite(eSy2) && float.IsFinite(eSxsy),
                $"Non-finite LEADR moment at {label}[{i}]");
            if (MathF.Abs(eSx) > 1e-3f || MathF.Abs(eSy) > 1e-3f) nonZeroSlopes++;

            Assert.True(eSx2 >= eSx * eSx - 1e-3f, $"PSD violation (m2.x < m1.x^2) at {label}[{i}]: {eSx2} < {eSx * eSx}");
            Assert.True(eSy2 >= eSy * eSy - 1e-3f, $"PSD violation (m2.y < m1.y^2) at {label}[{i}]: {eSy2} < {eSy * eSy}");
            var vx = MathF.Max(0f, eSx2 - eSx * eSx);
            var vy = MathF.Max(0f, eSy2 - eSy * eSy);
            var cxy = eSxsy - eSx * eSy;
            Assert.True(MathF.Abs(cxy) <= MathF.Sqrt(vx * vy) + 2e-3f,
                $"PSD violation (|cxy| > sqrt(vx*vy)) at {label}[{i}]: |{cxy}| > {MathF.Sqrt(vx * vy)}");
        }
        Assert.True(nonZeroSlopes > m1.Length / 4, $"Expected non-zero slopes in {label}, got {nonZeroSlopes}/{m1.Length}");
    }

    private static void CopyTex2DSub(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource tex,
        uint subresource,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint footprint)
    {
        var prev = tex.State;
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, footprint),
            0, 0, 0,
            new TextureCopyLocation(tex.Resource, subresource),
            null);
        tex.Transition(cmd, prev);
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong byteSize) =>
        device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(byteSize), ResourceStates.CopyDest);

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bpp = format switch
        {
            Format.R16G16B16A16_Float => 8u,
            Format.R16G16_Float => 4u,
            Format.R32_Float => 4u,
            Format.R8G8B8A8_UNorm => 4u,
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

    private static Vector4[] ReadRgba16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint width, uint height)
    {
        var result = new Vector4[width * height];
        var span = readback.Map<byte>(0, (int)(fp.Footprint.RowPitch * height));
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice(y * (int)fp.Footprint.RowPitch, (int)(width * 8)));
                for (var x = 0; x < width; x++)
                {
                    var r = (float)row[x * 4 + 0];
                    var g = (float)row[x * 4 + 1];
                    var b = (float)row[x * 4 + 2];
                    var a = (float)row[x * 4 + 3];
                    Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) && float.IsFinite(a),
                        $"Non-finite HDR pixel at ({x},{y})");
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

    private static Vector4[] ReadRgba8Unorm(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint width, uint height)
    {
        var result = new Vector4[width * height];
        var span = readback.Map<byte>(0, (int)(fp.Footprint.RowPitch * height));
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = span.Slice(y * (int)fp.Footprint.RowPitch, (int)(width * 4));
                for (var x = 0; x < width; x++)
                {
                    result[y * (int)width + x] = new Vector4(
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

    private static Vector2[] ReadRg16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint width, uint height)
    {
        var result = new Vector2[width * height];
        var span = readback.Map<byte>(0, (int)(fp.Footprint.RowPitch * height));
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice(y * (int)fp.Footprint.RowPitch, (int)(width * 4)));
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

    private static void ConfigureHud(ThingOverlayPass thingPass, string providerId, string title, string subtitle)
    {
        thingPass.SetThemeColors(
        [
            ("hud.panel", new ThingRgba(14, 18, 26, 210)),
            ("hud.border", new ThingRgba(218, 178, 112, 230)),
            ("hud.text", new ThingRgba(244, 240, 232, 255)),
        ]);
        var payload = ThingSurfaceBuilder.BuildHudSurface(
            providerId,
            "hud",
            1,
            title,
            [title, subtitle],
            cardWidth: 620.0,
            cardHeight: 84.0,
            margin: 18.0,
            padding: 14.0,
            gap: 5.0,
            borderWidth: 1.5,
            cornerRadius: 8.0,
            gradStart: new ThingRgba(12, 16, 24, 224),
            gradEnd: new ThingRgba(28, 34, 46, 206));
        thingPass.AdmitAndShowSurface(providerId, $"thing:surface:{providerId}.hud", payload);
    }

    private static void AssertHudTextPresent(byte[] bgra, int width, int height)
    {
        var brightTextPixels = 0;
        for (var y = 26; y < Math.Min(height, 84); y++)
        {
            for (var x = 28; x < Math.Min(width, 540); x++)
            {
                var idx = (y * width + x) * 4;
                if (bgra[idx + 2] > 180 && bgra[idx + 1] > 170 && bgra[idx + 0] > 150)
                {
                    brightTextPixels++;
                }
            }
        }
        Assert.True(brightTextPixels > 80, $"Expected visible Thing 2.1 HUD text glyphs, found only {brightTextPixels} bright pixels.");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Fensalir.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Fensalir.sln");
    }
}
