using System.Numerics;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut10bTreesAndClothTests
{
    private const uint ProofWidth = 1280;
    private const uint ProofHeight = 720;

    [Fact]
    public void FlagCloth_WavesAndWritesExactMotionVectors_AndRendersValaisSionStars()
    {
        const uint w = 640;
        const uint h = 360;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var foliagePass = new FoliageAndClothPass(device, bindless, frameCount: frameRing.FrameCount);

        var (flagVerts, flagIdx) = FoliageAndClothPass.BuildClothFlagMesh(width: 3.0f, height: 2.0f, segX: 16, segY: 10);
        var flagMesh = foliagePass.UploadMesh(flagVerts, flagIdx, "TestFlag");

        var camPos = new Vector3(0f, 0f, 7.5f);
        var target = new Vector3(0f, 0f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(45f * (MathF.PI / 180f), (float)w / h, 0.25f, 100f);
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

        // Left: Valais 13-star flag (kind = 0), Right: Sion 2-star flag (kind = 1)
        var valaisModel = Matrix4x4.CreateTranslation(-3.6f, 0f, 0f);
        var sionModel = Matrix4x4.CreateTranslation(0.6f, 0f, 0f);
        var instances = new[]
        {
            new FoliageInstanceGpu
            {
                Model = valaisModel,
                PrevModel = valaisModel,
                InstanceCustom = new Vector4(0f, 0.0f, (float)FlagKind.Valais13Star, 1f),
                TintAndOffset = Vector4.Zero,
            },
            new FoliageInstanceGpu
            {
                Model = sionModel,
                PrevModel = sionModel,
                InstanceCustom = new Vector4(0f, 0.25f, (float)FlagKind.Sion2Star, 1f),
                TintAndOffset = Vector4.Zero,
            },
        };

        var velFp = GetPlacedFootprint(device.Device, PbrMeshPass.VelocityFormat, w, h, out var velBytes);
        var albFp = GetPlacedFootprint(device.Device, PbrMeshPass.AlbedoMetallicFormat, w, h, out var albBytes);
        using var velRb = CreateReadback(device.Device, velBytes);
        using var albRb = CreateReadback(device.Device, albBytes);

        // Render 2 frames advancing ElapsedTime by 0.15 s (static camera)
        for (var f = 0; f < 2; f++)
        {
            var slot = frameRing.BeginFrame();
            var t = f == 0 ? 0.0f : 0.15f;
            var prevT = f == 0 ? 0.0f : 0.0f;

            pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            pbrPass.UpdateFrameLighting(slot.Index, emptyLighting);
            foliagePass.BeginFrame(slot.Index);
            foliagePass.UpdateFlags(slot.Index, FoliageParamsGpu.DefaultFlag(t, prevT, FlagKind.Valais13Star), instances);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            ClearGbuffer(cmd, pbrPass);

            foliagePass.RecordDepthPrepass(cmd, slot.Index, pbrPass, null, 0, null, 0, null, 0, flagMesh, (uint)instances.Length);
            foliagePass.RecordMainPass(cmd, slot.Index, pbrPass, null, 0, null, 0, null, 0, flagMesh, (uint)instances.Length, useDepthPrepassReadOnly: true);

            if (f == 1)
            {
                CopyTex2DSub(cmd, pbrPass.VelocityTarget, 0, velRb, velFp);
                CopyTex2DSub(cmd, pbrPass.AlbedoMetallicTarget, 0, albRb, albFp);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        var vel = ReadRg16f(velRb, velFp, w, h);
        var alb = ReadRgba8(albRb, albFp, w, h);

        int whitePixels = 0;
        int redPixels = 0;
        int nanCount = 0;
        for (var i = 0; i < vel.Length; i++)
        {
            if (!float.IsFinite(vel[i].X) || !float.IsFinite(vel[i].Y)) nanCount++;
            var r = alb[i * 4 + 0] / 255f;
            var g = alb[i * 4 + 1] / 255f;
            var b = alb[i * 4 + 2] / 255f;
            if (r > 0.3f && g > 0.3f && b > 0.3f) whitePixels++;
            if (r > g * 2.5f && r > 0.25f) redPixels++;
        }

        Assert.Equal(0, nanCount);
        Assert.True(whitePixels > 500, $"Expected white flag pixels > 500, got {whitePixels}");
        Assert.True(redPixels > 500, $"Expected red flag pixels > 500, got {redPixels}");

        // Sample hoist (uv.x ~ 0) vs fly end (uv.x ~ 1) on Valais flag (x = -3.6 to -0.6)
        Vector2 ProjectToPx(Vector3 p)
        {
            var c = Vector4.Transform(new Vector4(p, 1f), viewProj);
            var ndc = new Vector2(c.X / c.W, c.Y / c.W);
            return new Vector2((ndc.X * 0.5f + 0.5f) * w, (-ndc.Y * 0.5f + 0.5f) * h);
        }

        var hoistPx = ProjectToPx(new Vector3(-3.55f, 0f, 0f));
        var flyPx = ProjectToPx(new Vector3(-0.75f, 0f, 0f));

        float SampleMaxVel(Vector2 center, int radius)
        {
            var maxV = 0f;
            for (var dy = -radius; dy <= radius; dy++)
            {
                for (var dx = -radius; dx <= radius; dx++)
                {
                    var x = Math.Clamp((int)center.X + dx, 0, (int)w - 1);
                    var y = Math.Clamp((int)center.Y + dy, 0, (int)h - 1);
                    var v = vel[y * (int)w + x];
                    maxV = MathF.Max(maxV, v.Length());
                }
            }
            return maxV;
        }

        var hoistVel = SampleMaxVel(hoistPx, 2);
        var flyVel = SampleMaxVel(flyPx, 10);

        Assert.True(hoistVel < 1e-4f, $"Expected pinned hoist edge velocity < 1e-4, got {hoistVel:E3}");
        Assert.True(flyVel > 1e-4f, $"Expected waving fly end velocity > 1e-4, got {flyVel:E3}");
    }

    [Fact]
    public void TreesAndImpostors_BarkSpeciesLeavesAndOctahedralImpostor_RenderCleanly()
    {
        var repoRoot = FindRepoRoot();
        var irrPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_irradiance.dds");
        var pmremPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_pmrem.dds");
        var proofPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut10b", "trees_cloth_c10b.png");

        using var device = FensalirDevice.CreateHeadless(ProofWidth, ProofHeight, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, ProofWidth, ProofHeight, frameCount: frameRing.FrameCount);
        using var foliagePass = new FoliageAndClothPass(device, bindless, frameCount: frameRing.FrameCount);
        using var ibl = IblResources.LoadAndBake(device, bindless, irrPath, pmremPath);
        using var shadowPass = new ShadowPass(device, bindless, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.45f, 0.58f, 0.68f));
        var sunColor = new Vector3(1.0f, 0.94f, 0.82f);
        var preset = AtmospherePreset.ClearSion(sunDir);
        using var atmospherePass = new AtmospherePass(device, bindless, preset, frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        using var postPass = new PostPass(device, bindless, ProofWidth, ProofHeight);

        var (barkV, barkI, leafV, leafI) = FoliageAndClothPass.BuildStylizedTreeMesh(height: 8.5f, baseRadius: 0.36f, seed: 42);
        var barkMesh = foliagePass.UploadMesh(barkV, barkI, "TreeBark");
        var leafMesh = foliagePass.UploadMesh(leafV, leafI, "TreeLeaves");
        var (impV, impI) = FoliageAndClothPass.BuildImpostorQuadMesh();
        var impostorMesh = foliagePass.UploadMesh(impV, impI, "TreeImpostor");
        var (flagV, flagI) = FoliageAndClothPass.BuildClothFlagMesh(width: 3.0f, height: 2.0f, segX: 16, segY: 10);
        var flagMesh = foliagePass.UploadMesh(flagV, flagI, "ClothFlag");

        var camPos = new Vector3(0f, 5.2f, 20.5f);
        var target = new Vector3(0f, 3.8f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(48f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, 0.25f, 400f);
        var viewProj = view * proj;
        Assert.True(Matrix4x4.Invert(viewProj, out var invViewProj));

        // 2 real trees (Silver Birch mode=3, Scots Pine mode=1) + 1 hemi-octahedral impostor + 2 flags (Valais & Sion)
        var birchMat = Matrix4x4.CreateTranslation(-7.0f, 0f, -2.0f);
        var pineMat = Matrix4x4.CreateTranslation(7.0f, 0f, -2.5f);
        var barkInstances = new[]
        {
            new FoliageInstanceGpu { Model = birchMat, PrevModel = birchMat, InstanceCustom = new Vector4(0f, 0.1f, (float)TreeBarkSpecies.SilverBirch, 1f), TintAndOffset = Vector4.One },
            new FoliageInstanceGpu { Model = pineMat, PrevModel = pineMat, InstanceCustom = new Vector4(0f, 0.4f, (float)TreeBarkSpecies.ScotsPine, 1f), TintAndOffset = Vector4.One },
        };
        var leafInstances = new[]
        {
            new FoliageInstanceGpu { Model = birchMat, PrevModel = birchMat, InstanceCustom = new Vector4(0f, 0.1f, 0f, 1f), TintAndOffset = new Vector4(0.95f, 1.05f, 0.85f, 1f) },
            new FoliageInstanceGpu { Model = pineMat, PrevModel = pineMat, InstanceCustom = new Vector4(0f, 0.4f, 0f, 1f), TintAndOffset = new Vector4(0.76f, 0.96f, 0.72f, 1f) },
        };
        var impostorMat = Matrix4x4.CreateTranslation(0.0f, 4.2f, -11.5f);
        var impostorInstances = new[]
        {
            new FoliageInstanceGpu { Model = impostorMat, PrevModel = impostorMat, InstanceCustom = new Vector4(0f, 0.2f, 0f, 4.2f), TintAndOffset = Vector4.Zero },
        };
        var valaisMat = Matrix4x4.CreateTranslation(-4.0f, 3.8f, 3.2f);
        var sionMat = Matrix4x4.CreateTranslation(1.2f, 3.8f, 3.2f);
        var flagInstances = new[]
        {
            new FoliageInstanceGpu { Model = valaisMat, PrevModel = valaisMat, InstanceCustom = new Vector4(0f, 0.0f, (float)FlagKind.Valais13Star, 1f), TintAndOffset = Vector4.Zero },
            new FoliageInstanceGpu { Model = sionMat, PrevModel = sionMat, InstanceCustom = new Vector4(0f, 0.3f, (float)FlagKind.Sion2Star, 1f), TintAndOffset = Vector4.Zero },
        };

        var velFp = GetPlacedFootprint(device.Device, PbrMeshPass.VelocityFormat, ProofWidth, ProofHeight, out var velBytes);
        var hdrFp = GetPlacedFootprint(device.Device, PbrMeshPass.HdrFormat, ProofWidth, ProofHeight, out var hdrBytes);
        using var velRb = CreateReadback(device.Device, velBytes);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);

        // Precompute atmosphere LUTs once
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Render 2 frames advancing ElapsedTime by 0.18 s
        for (var f = 0; f < 2; f++)
        {
            var slot = frameRing.BeginFrame();
            var t = f == 0 ? 0.0f : 0.18f;
            var prevT = f == 0 ? 0.0f : 0.0f;

            pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            foliagePass.BeginFrame(slot.Index);
            foliagePass.UpdateBark(slot.Index, FoliageParamsGpu.DefaultBark(t, prevT, TreeBarkSpecies.Default), barkInstances);
            foliagePass.UpdateLeaves(slot.Index, FoliageParamsGpu.DefaultLeaves(t, prevT, backlightStrength: 0.85f), leafInstances);
            foliagePass.UpdateImpostors(slot.Index, FoliageParamsGpu.DefaultImpostor(t, prevT, scale: 4.2f, backlightStrength: 0.85f), impostorInstances);
            foliagePass.UpdateFlags(slot.Index, FoliageParamsGpu.DefaultFlag(t, prevT, FlagKind.Valais13Star), flagInstances);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            // Live 4-split Standard-Z PSSM shadow data
            var shadowSrv = shadowPass.Record(
                cmd, slot.Index, camPos, target, Vector3.UnitY,
                48f * (MathF.PI / 180f), (float)ProofWidth / ProofHeight, 0.25f, 120f,
                sunDir, sunColor, 5.5f, 0.75f, []);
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

            ClearGbuffer(cmd, pbrPass);

            foliagePass.RecordDepthPrepass(
                cmd, slot.Index, pbrPass,
                barkMesh, (uint)barkInstances.Length,
                leafMesh, (uint)leafInstances.Length,
                impostorMesh, (uint)impostorInstances.Length,
                flagMesh, (uint)flagInstances.Length);

            foliagePass.RecordMainPass(
                cmd, slot.Index, pbrPass,
                barkMesh, (uint)barkInstances.Length,
                leafMesh, (uint)leafInstances.Length,
                impostorMesh, (uint)impostorInstances.Length,
                flagMesh, (uint)flagInstances.Length,
                useDepthPrepassReadOnly: true);

            // Hillaire sky behind foliage & flags
            skyPass.Record(cmd, pbrPass, invViewProj, atmospherePass, sunDir, 18f, 1.35f, sunColor);

            if (f == 1)
            {
                CopyTex2DSub(cmd, pbrPass.VelocityTarget, 0, velRb, velFp);
                CopyTex2DSub(cmd, pbrPass.HdrColor, 0, hdrRb, hdrFp);
            }

            var rtv = device.GetCurrentRtv();
            postPass.Record(cmd, pbrPass.HdrColor, pbrPass.HdrColorSrv, rtv, exposure: 0.65f, bloomIntensity: 0.04f);

            if (f == 1)
            {
                device.RecordCopyHeadlessToReadback(cmd);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        var hdr = ReadRgba16f(hdrRb, hdrFp, ProofWidth, ProofHeight);
        var vel = ReadRg16f(velRb, velFp, ProofWidth, ProofHeight);

        int nonBlack = 0;
        int nanCount = 0;
        int movingPixels = 0;
        for (var i = 0; i < hdr.Length; i++)
        {
            var p = hdr[i];
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) nanCount++;
            var luma = 0.2126f * p.X + 0.7152f * p.Y + 0.0722f * p.Z;
            if (luma > 0.01f) nonBlack++;

            var v = vel[i];
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y)) nanCount++;
            if (v.Length() > 1e-4f) movingPixels++;
        }

        Assert.Equal(0, nanCount);
        Assert.True(nonBlack > hdr.Length / 2, $"Expected mostly non-black rendered frame, got {nonBlack}/{hdr.Length}");
        Assert.True(movingPixels > 500, $"Expected non-zero wind motion vectors on foliage/impostor/flags, got {movingPixels} pixels");

        Directory.CreateDirectory(Path.GetDirectoryName(proofPath)!);
        var bgra = device.ReadHeadlessBgraPixels();
        PngImageWriter.WriteBgra(proofPath, (int)ProofWidth, (int)ProofHeight, bgra);
        Assert.True(File.Exists(proofPath) && new FileInfo(proofPath).Length > 10_000);
    }

    [Fact]
    public void FlagCloth_MultipleDrawsPerFrameSlot_DoNotClobber()
    {
        const uint w = 640;
        const uint h = 360;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var foliagePass = new FoliageAndClothPass(device, bindless, frameCount: frameRing.FrameCount);

        var (flagVerts, flagIdx) = FoliageAndClothPass.BuildClothFlagMesh(width: 3.0f, height: 2.0f, segX: 16, segY: 10);
        var flagMesh = foliagePass.UploadMesh(flagVerts, flagIdx, "MultiDrawFlag");

        var camPos = new Vector3(0f, 0f, 7.5f);
        var target = new Vector3(0f, 0f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(45f * (MathF.PI / 180f), (float)w / h, 0.25f, 100f);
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

        var valaisModel = Matrix4x4.CreateTranslation(-3.6f, 0f, 0f);
        var sionModel = Matrix4x4.CreateTranslation(0.6f, 0f, 0f);
        // InstanceCustom.z = -1f forces shader to read paramsBuf[gRoot.ParamsIndex].Mode!
        var valaisInst = new[]
        {
            new FoliageInstanceGpu
            {
                Model = valaisModel,
                PrevModel = valaisModel,
                InstanceCustom = new Vector4(0f, 0.0f, -1f, 1f),
                TintAndOffset = Vector4.Zero,
            },
        };
        var sionInst = new[]
        {
            new FoliageInstanceGpu
            {
                Model = sionModel,
                PrevModel = sionModel,
                InstanceCustom = new Vector4(0f, 0.25f, -1f, 1f),
                TintAndOffset = Vector4.Zero,
            },
        };

        var albFp = GetPlacedFootprint(device.Device, PbrMeshPass.AlbedoMetallicFormat, w, h, out var albBytes);
        using var albRb = CreateReadback(device.Device, albBytes);

        var slot = frameRing.BeginFrame();
        pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
        pbrPass.UpdateFrameLighting(slot.Index, emptyLighting);

        foliagePass.BeginFrame(slot.Index);
        var valaisSlice = foliagePass.UpdateFlags(slot.Index, FoliageParamsGpu.DefaultFlag(0.15f, 0.0f, FlagKind.Valais13Star), valaisInst);
        var sionSlice = foliagePass.UpdateFlags(slot.Index, FoliageParamsGpu.DefaultFlag(0.15f, 0.0f, FlagKind.Sion2Star), sionInst);

        Assert.Equal(0u, valaisSlice.ParamsIndex);
        Assert.Equal(1u, sionSlice.ParamsIndex);
        Assert.Equal(0u, valaisSlice.BaseInstance);
        Assert.Equal(1u, sionSlice.BaseInstance);

        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        ClearGbuffer(cmd, pbrPass);

        foliagePass.RecordFlagBatch(cmd, slot.Index, pbrPass, flagMesh, valaisSlice, depthPrepassOnly: true);
        foliagePass.RecordFlagBatch(cmd, slot.Index, pbrPass, flagMesh, sionSlice, depthPrepassOnly: true);

        foliagePass.RecordFlagBatch(cmd, slot.Index, pbrPass, flagMesh, valaisSlice, useDepthPrepassReadOnly: true);
        foliagePass.RecordFlagBatch(cmd, slot.Index, pbrPass, flagMesh, sionSlice, useDepthPrepassReadOnly: true);

        CopyTex2DSub(cmd, pbrPass.AlbedoMetallicTarget, 0, albRb, albFp);
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        var alb = ReadRgba8(albRb, albFp, w, h);

        bool IsWhite(int px, int py)
        {
            var i = (py * (int)w + px) * 4;
            return alb[i] > 100 && alb[i + 1] > 100 && alb[i + 2] > 100;
        }
        bool IsRed(int px, int py)
        {
            var i = (py * (int)w + px) * 4;
            return alb[i] > 90 && alb[i] > alb[i + 1] * 2;
        }

        // Valais (left flag, white hoist / red fly): bottom-left quadrant must be mostly WHITE, bottom-right mostly RED
        int leftWhite = 0, leftRed = 0;
        for (var y = (int)(h * 0.62); y < (int)(h * 0.70); y++)
        {
            for (var x = (int)(w * 0.14); x < (int)(w * 0.28); x++)
            {
                if (IsWhite(x, y)) leftWhite++;
                if (IsRed(x, y)) leftRed++;
            }
        }
        Assert.True(leftWhite > leftRed * 2 && leftWhite > 100,
            $"Expected Valais hoist bottom-left to be white (batch 1 must not be clobbered into Sion red bottom!), got white={leftWhite}, red={leftRed}");

        // Sion (right flag, white upper chief / red lower field): bottom-left of right flag must be RED, top-center WHITE
        int rightBotRed = 0, rightBotWhite = 0;
        for (var y = (int)(h * 0.62); y < (int)(h * 0.70); y++)
        {
            for (var x = (int)(w * 0.58); x < (int)(w * 0.72); x++)
            {
                if (IsRed(x, y)) rightBotRed++;
                if (IsWhite(x, y)) rightBotWhite++;
            }
        }
        Assert.True(rightBotRed > rightBotWhite * 2 && rightBotRed > 100,
            $"Expected Sion lower field bottom-left to be red (batch 2 must read paramsBuf[1]), got red={rightBotRed}, white={rightBotWhite}");
    }

    private static void ClearGbuffer(ID3D12GraphicsCommandList cmd, PbrMeshPass pbrPass)
    {
        pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
        pbrPass.VelocityTarget.Transition(cmd, ResourceStates.RenderTarget);
        pbrPass.NormalRoughnessTarget.Transition(cmd, ResourceStates.RenderTarget);
        pbrPass.AlbedoMetallicTarget.Transition(cmd, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);

        cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
        cmd.ClearRenderTargetView(pbrPass.VelocityRtv, new Color4(0f, 0f, 0f, 0f));
        cmd.ClearRenderTargetView(pbrPass.NormalRoughnessRtv, new Color4(0f, 0f, 0f, 0f));
        cmd.ClearRenderTargetView(pbrPass.AlbedoMetallicRtv, new Color4(0f, 0f, 0f, 0f));
        cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
    }

    private static PlacedSubresourceFootPrint GetPlacedFootprint(
        ID3D12Device device, Format format, uint width, uint height, out ulong totalBytes)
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

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes)
        => device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static void CopyTex2DSub(
        ID3D12GraphicsCommandList cmd, D3D12TrackedResource src, uint subresource, ID3D12Resource readback, PlacedSubresourceFootPrint fp)
    {
        var prev = src.State;
        src.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(readback, fp), 0, 0, 0, new TextureCopyLocation(src.Resource, subresource), null);
        src.Transition(cmd, prev);
    }

    private static Vector2[] ReadRg16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint width, uint height)
    {
        var result = new Vector2[width * height];
        var pitch = fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, (int)(pitch * height));
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * pitch;
            for (var x = 0; x < width; x++)
            {
                var off = (int)(rowStart + x * 4);
                var hx = BitConverter.ToHalf(span.Slice(off, 2));
                var hy = BitConverter.ToHalf(span.Slice(off + 2, 2));
                result[y * width + x] = new Vector2((float)hx, (float)hy);
            }
        }
        readback.Unmap(0, null);
        return result;
    }

    private static Vector4[] ReadRgba16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint width, uint height)
    {
        var result = new Vector4[width * height];
        var pitch = fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, (int)(pitch * height));
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * pitch;
            for (var x = 0; x < width; x++)
            {
                var off = (int)(rowStart + x * 8);
                var hr = BitConverter.ToHalf(span.Slice(off, 2));
                var hg = BitConverter.ToHalf(span.Slice(off + 2, 2));
                var hb = BitConverter.ToHalf(span.Slice(off + 4, 2));
                var ha = BitConverter.ToHalf(span.Slice(off + 6, 2));
                result[y * width + x] = new Vector4((float)hr, (float)hg, (float)hb, (float)ha);
            }
        }
        readback.Unmap(0, null);
        return result;
    }

    private static byte[] ReadRgba8(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint width, uint height)
    {
        var result = new byte[width * height * 4];
        var pitch = fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, (int)(pitch * height));
        var rowBytes = (int)(width * 4);
        for (var y = 0; y < height; y++)
        {
            span.Slice((int)(y * pitch), rowBytes).CopyTo(result.AsSpan(y * rowBytes, rowBytes));
        }
        readback.Unmap(0, null);
        return result;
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
