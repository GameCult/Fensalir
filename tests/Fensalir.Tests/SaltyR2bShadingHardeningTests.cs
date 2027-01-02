using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Trait("Category", "Cpu")]
public sealed class SaltyR2bCpuTests
{
    [Fact]
    public void BakePmremCubemap_ClampsSolarPeakAndNonFiniteToFp16Range()
    {
        var repoRoot = FindRepoRoot();
        var scriptPath = Path.Combine(repoRoot, "scripts", "bake-pmrem-cubemap.py");
        var source = File.ReadAllText(scriptPath);
        Assert.Contains("65504.0", source);
        Assert.Contains("nan_to_num", source);

        var pythonExe = FindPythonWithNumpy();
        if (pythonExe is null)
        {
            return;
        }

        var tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-r2b-pmrem-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var ddsPath = Path.Combine(tempDir, "clamped.dds");
            var pyCmd =
                "import importlib.util, numpy as np, pathlib; " +
                $"spec = importlib.util.spec_from_file_location('bake', {System.Text.Json.JsonSerializer.Serialize(scriptPath)}); " +
                "m = importlib.util.module_from_spec(spec); spec.loader.exec_module(m); " +
                "faces = []; " +
                "f0 = np.array([[[1e7, float('nan'), float('inf')], [float('-inf'), -5.0, 42.0]], [[65504.0, 1e9, 0.25], [100.0, 200.0, 300.0]]], dtype=np.float32); " +
                "faces = [f0.copy() for _ in range(6)]; " +
                $"m.write_dds(pathlib.Path({System.Text.Json.JsonSerializer.Serialize(ddsPath)}), [faces]); " +
                $"raw = pathlib.Path({System.Text.Json.JsonSerializer.Serialize(ddsPath)}).read_bytes(); " +
                "px = np.frombuffer(raw[148:], dtype=np.float16); " +
                "assert np.all(np.isfinite(px)), 'non-finite fp16'; " +
                "assert float(px.max()) <= 65504.0 and float(px.min()) >= 0.0, f'out of range {px.min()}..{px.max()}'; " +
                "assert float(px[0]) == 65504.0 and float(px[1]) == 0.0 and float(px[2]) == 65504.0 and float(px[4]) == 0.0 and float(px[5]) == 0.0; " +
                "print('OK')";

            var psi = new ProcessStartInfo(pythonExe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-B");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(pyCmd);
            using var proc = Process.Start(psi);
            Assert.NotNull(proc);
            var stdout = proc!.StandardOutput.ReadToEnd().Trim();
            var stderr = proc.StandardError.ReadToEnd().Trim();
            Assert.True(proc.WaitForExit(10_000), $"{pythonExe} timed out");
            Assert.True(proc.ExitCode == 0, $"{pythonExe} failed ({proc.ExitCode}): {stderr}");
            Assert.Equal("OK", stdout);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void GltfMeshLoader_UnindexedMissingNormals_NullDefaultScene_AndColliderParent()
    {
        var tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-r2b-gltf-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // 1. Unindexed TRIANGLES with omitted NORMAL in the XY plane (face normal must be +Z, not UnitY).
            var unindexedBin = new float[]
            {
                0f, 0f, 0f,
                1f, 0f, 0f,
                0f, 1f, 0f,
            };
            var unindexedBytes = new byte[unindexedBin.Length * 4];
            Buffer.BlockCopy(unindexedBin, 0, unindexedBytes, 0, unindexedBytes.Length);
            var unindexedPath = Path.Combine(tempDir, "unindexed_no_normals.gltf");
            File.WriteAllText(unindexedPath, $$"""
                {
                  "asset": { "version": "2.0" },
                  "scene": 0,
                  "scenes": [{ "nodes": [0] }],
                  "nodes": [{ "mesh": 0 }],
                  "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 } }] }],
                  "buffers": [{ "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(unindexedBytes)}}", "byteLength": {{unindexedBytes.Length}} }],
                  "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": {{unindexedBytes.Length}} }],
                  "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }]
                }
                """, new UTF8Encoding(false));

            var unindexed = GltfMeshLoader.DecodeFromFile(unindexedPath);
            Assert.Equal(3, unindexed.Vertices.Count);
            Assert.Equal(3, unindexed.Indices.Count);
            foreach (var v in unindexed.Vertices)
            {
                Assert.True(Vector3.Distance(v.Normal, Vector3.UnitZ) < 1e-4f,
                    $"Expected computed flat +Z face normal when NORMAL is absent, got {v.Normal}");
            }

            // 2. defaultScene == null with parent->child hierarchy AND a "collider" parent node containing a renderable child.
            var triBin = new byte[44];
            Buffer.BlockCopy(new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }, 0, triBin, 0, 36);
            Buffer.BlockCopy(new ushort[] { 0, 1, 2 }, 0, triBin, 36, 6);
            var hierarchyPath = Path.Combine(tempDir, "no_default_scene_collider_parent.gltf");
            File.WriteAllText(hierarchyPath, $$"""
                {
                  "asset": { "version": "2.0" },
                  "scenes": [{ "nodes": [0] }],
                  "nodes": [
                    { "name": "collider", "mesh": 0, "children": [1] },
                    { "name": "RenderableChild", "mesh": 1, "translation": [2, 0, 0] }
                  ],
                  "meshes": [
                    { "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1 }] },
                    { "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1 }] }
                  ],
                  "buffers": [{ "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(triBin)}}", "byteLength": 44 }],
                  "bufferViews": [
                    { "buffer": 0, "byteOffset": 0, "byteLength": 36 },
                    { "buffer": 0, "byteOffset": 36, "byteLength": 6 }
                  ],
                  "accessors": [
                    { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
                    { "bufferView": 1, "componentType": 5123, "count": 3, "type": "SCALAR" }
                  ]
                }
                """, new UTF8Encoding(false));

            var hierarchy = GltfMeshLoader.DecodeFromFile(hierarchyPath);
            // Only the 1 renderable child submesh should be loaded (collider's own mesh skipped, child NOT skipped and NOT duplicated).
            Assert.Single(hierarchy.SubMeshes);
            Assert.Equal(3, hierarchy.Vertices.Count);
            Assert.Equal(3, hierarchy.Indices.Count);
            Assert.InRange(hierarchy.BoundsMin.X, 1.99f, 2.01f);

            // 3. TRIANGLE_STRIP + LINES mixed in same mesh: LINES skipped cleanly, strip triangulated to 2 triangles (6 indices).
            var stripBin = new byte[64];
            Buffer.BlockCopy(new float[]
            {
                0, 0, 0,
                1, 0, 0,
                0, 1, 0,
                1, 1, 0,
            }, 0, stripBin, 0, 48);
            Buffer.BlockCopy(new ushort[] { 0, 1, 2, 3 }, 0, stripBin, 48, 8);
            Buffer.BlockCopy(new ushort[] { 0, 1 }, 0, stripBin, 56, 4);
            var stripPath = Path.Combine(tempDir, "strip_plus_lines.gltf");
            File.WriteAllText(stripPath, $$"""
                {
                  "asset": { "version": "2.0" },
                  "scene": 0,
                  "scenes": [{ "nodes": [0] }],
                  "nodes": [{ "mesh": 0 }],
                  "meshes": [{
                    "primitives": [
                      { "attributes": { "POSITION": 0 }, "indices": 2, "mode": 1 },
                      { "attributes": { "POSITION": 0 }, "indices": 1, "mode": 5 }
                    ]
                  }],
                  "buffers": [{ "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(stripBin)}}", "byteLength": 64 }],
                  "bufferViews": [
                    { "buffer": 0, "byteOffset": 0, "byteLength": 48 },
                    { "buffer": 0, "byteOffset": 48, "byteLength": 8 },
                    { "buffer": 0, "byteOffset": 56, "byteLength": 4 }
                  ],
                  "accessors": [
                    { "bufferView": 0, "componentType": 5126, "count": 4, "type": "VEC3" },
                    { "bufferView": 1, "componentType": 5123, "count": 4, "type": "SCALAR" },
                    { "bufferView": 2, "componentType": 5123, "count": 2, "type": "SCALAR" }
                  ]
                }
                """, new UTF8Encoding(false));

            var stripAsset = GltfMeshLoader.DecodeFromFile(stripPath);
            Assert.Single(stripAsset.SubMeshes);
            Assert.Equal(6, stripAsset.Indices.Count);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TerrainBrushGpu_CapsuleMaxRadiusSq_AccountsForHalfLenPlusRadius()
    {
        var track = TerrainBrushGpu.CreateEllipse(
            0f, 0f, radiusX: 12f, radiusZ: 3f, rotationRad: 0f, heightDelta: 0f,
            albedoLinear: Vector3.One, kind: TerrainBrushKind.GradedTrack);
        Assert.Equal(225f, track.RadDelta.W, precision: 3);

        var ramp = TerrainBrushGpu.CreateEllipse(
            0f, 0f, radiusX: 8f, radiusZ: 4f, rotationRad: 0f, heightDelta: 0f,
            albedoLinear: Vector3.One, kind: TerrainBrushKind.Ramp);
        Assert.Equal(144f, ramp.RadDelta.W, precision: 3);
    }

    [Fact]
    public void PbrMeshPass_ExtractReverseZPlanesFromInvViewProj_HandlesRotatedCamera()
    {
        const float zNear = 0.15f;
        const float zFar = 1200f;
        var camPos = new Vector3(12f, 25f, -40f);
        var view = Matrix4x4.CreateLookAt(camPos, new Vector3(-5f, 3f, 10f), Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 16f / 9f, zNear, zFar);
        Assert.True(Matrix4x4.Invert(view * proj, out var invViewProj));

        var (extractedNear, extractedFar) = PbrMeshPass.ExtractReverseZPlanesFromInvViewProj(invViewProj, camPos);
        Assert.InRange(extractedNear, zNear - 1e-3f, zNear + 1e-3f);
        Assert.InRange(extractedFar, zFar - 0.5f, zFar + 0.5f);
    }

    [Fact]
    public void ModifiedShaders_SatisfyR2bSafetyAndPhysicalInvariants()
    {
        var shaderDir = Path.Combine(FindRepoRoot(), "src", "Fensalir.D3D12", "Shaders");

        // No inverted smoothstep(0.78f, 0.48f, ...) or smoothstep(float3(1...), float3(0.90...), ...)
        Assert.DoesNotContain("smoothstep(0.78f, 0.48f", File.ReadAllText(Path.Combine(shaderDir, "TerrainSurface.ps.hlsl")));
        foreach (var vs in new[] { "TreeLeaves.vs.hlsl", "TreeBark.vs.hlsl", "TreeImpostor.vs.hlsl", "FlagCloth.vs.hlsl" })
        {
            Assert.DoesNotContain("smoothstep(float3(1.0f, 1.0f, 1.0f), float3(0.90f",
                File.ReadAllText(Path.Combine(shaderDir, vs)));
        }

        // FP16 finite clamps + safe luma + finite guards
        var denoise = File.ReadAllText(Path.Combine(shaderDir, "RestirDenoise.cs.hlsl"));
        Assert.Contains("250.0f", denoise);
        Assert.Contains("65504.0f", denoise);
        Assert.Contains("isfinite(rawDepth)", denoise);

        var rcas = File.ReadAllText(Path.Combine(shaderDir, "Rcas.cs.hlsl"));
        var taa = File.ReadAllText(Path.Combine(shaderDir, "Taa.cs.hlsl"));
        var bloom = File.ReadAllText(Path.Combine(shaderDir, "Bloom.cs.hlsl"));
        var water = File.ReadAllText(Path.Combine(shaderDir, "WaterSurface.ps.hlsl"));
        Assert.Contains("65504.0f", rcas);
        Assert.Contains("65504.0f", taa);
        Assert.Contains("65504.0f", bloom);
        Assert.Contains("SanitizeHdr", bloom);
        Assert.Contains("65504.0f", water);
        Assert.Contains("sunDir.y > -0.02f", water);

        var bark = File.ReadAllText(Path.Combine(shaderDir, "TreeBark.ps.hlsl"));
        var impostor = File.ReadAllText(Path.Combine(shaderDir, "TreeImpostor.ps.hlsl"));
        Assert.Contains("INV_PI", bark);
        Assert.Contains("SafeNormalize", bark);
        Assert.Contains("INV_PI", impostor);
        Assert.Contains("SafeNormalize", impostor);

        var tileBake = File.ReadAllText(Path.Combine(shaderDir, "TerrainTileBake.cs.hlsl"));
        Assert.Contains("mapSize <= 1e-6f", tileBake);
    }

    private static string? FindPythonWithNumpy()
    {
        foreach (var candidate in new[] { "python", "python3" })
        {
            try
            {
                var probe = new ProcessStartInfo(candidate)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                probe.ArgumentList.Add("-B");
                probe.ArgumentList.Add("-c");
                probe.ArgumentList.Add("import numpy; print('OK')");
                using var proc = Process.Start(probe);
                if (proc is not null)
                {
                    var outText = proc.StandardOutput.ReadToEnd().Trim();
                    proc.StandardError.ReadToEnd();
                    if (proc.WaitForExit(10_000) && proc.ExitCode == 0 && outText == "OK")
                    {
                        return candidate;
                    }
                }
            }
            catch
            {
                // Interpreter unavailable.
            }
        }
        return null;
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
}

[Collection("D3D12Gpu")]
[Trait("Category", "Gpu")]
public sealed class SaltyR2bGpuTests
{
    [Fact]
    public void ShadowPass_MirroredMeshDetLessThanZero_CastsShadowViaCwPso()
    {
        const uint w = 128;
        const uint h = 128;
        const uint shadowSize = 256;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var shadowPass = new ShadowPass(device, bindless, shadowMapSize: shadowSize, frameCount: frameRing.FrameCount);

        var vertices = new PbrVertex[]
        {
            new() { Position = new Vector3(-2.0f, -2.0f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 1f) },
            new() { Position = new Vector3( 2.0f, -2.0f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(1f, 1f) },
            new() { Position = new Vector3( 2.0f,  2.0f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(1f, 0f) },
            new() { Position = new Vector3(-2.0f,  2.0f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 0f) },
        };
        var indices = new uint[] { 0, 1, 2, 0, 2, 3 };
        var mat = new PbrMaterialGpu
        {
            BaseColorFactor = Vector4.One,
            RoughnessFactor = 0.6f,
            NormalScale = 1.0f,
            BaseColorSrv = uint.MaxValue,
            MetallicRoughnessSrv = uint.MaxValue,
            NormalSrv = uint.MaxValue,
            EmissiveSrv = uint.MaxValue,
            DoubleSided = 0u,
        };
        using var mesh = GltfMeshLoader.CreateProcedural(device, bindless, "MirroredShadowCaster", vertices, indices, mat);

        var negScaleWorld = Matrix4x4.CreateScale(-1f, 1f, 1f);
        Assert.True(negScaleWorld.GetDeterminant() < 0f);

        var rowPitch = ((shadowSize * 4u) + 255u) & ~255u;
        var fp = new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(Format.R32_Float, shadowSize, shadowSize, 1, rowPitch),
        };
        using var rb = device.Device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer((ulong)rowPitch * shadowSize),
            ResourceStates.CopyDest);

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        shadowPass.Record(
            cmd,
            slot.Index,
            cameraPos: new Vector3(0f, 0f, 5f),
            cameraTarget: Vector3.Zero,
            cameraUp: Vector3.UnitY,
            fovY: 60f * (MathF.PI / 180f),
            aspect: 1f,
            nearPlane: 0.25f,
            shadowFarPlane: 40f,
            directionToSun: Vector3.UnitZ,
            sunColor: Vector3.One,
            sunIntensity: 5f,
            iblIntensity: 1f,
            drawItems: [new PbrMeshPass.DrawItem(mesh, negScaleWorld)]);

        shadowPass.ShadowMapArray.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(rb, fp),
            0, 0, 0,
            new TextureCopyLocation(shadowPass.ShadowMapArray.Resource, 0),
            null);
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        var depths = ReadR32f(rb, fp, shadowSize, shadowSize);
        var hits = 0;
        for (var i = 0; i < depths.Length; i++)
        {
            if (depths[i] < 0.999f)
            {
                hits++;
            }
        }
        Assert.True(hits > 0, "Expected mirrored (det < 0) opaque mesh to rasterize into shadow cascade 0 via CW PSO.");
    }

    [Fact]
    public void WaterPass_Resize_SucceedsAndRendersCleanly()
    {
        using var device = FensalirDevice.CreateHeadless(128, 128, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbr1 = new PbrMeshPass(device, bindless, 128, 128, frameCount: frameRing.FrameCount);
        using var pbr2 = new PbrMeshPass(device, bindless, 64, 64, frameCount: frameRing.FrameCount);
        using var waterPass = new WaterPass(device, bindless, 128, 128, frameCount: frameRing.FrameCount);
        using var waterQuad = WaterMeshGpu.CreatePlanarQuad(device, bindless, 20f, 20f);

        Assert.Throws<ArgumentOutOfRangeException>(() => waterPass.Resize(0, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => waterPass.Resize(64, 0));

        var camPos = new Vector3(0f, 5f, 0.5f);
        var viewProj = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY)
            * PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.1f, 100f);
        var waterParams = WaterParamsGpu.AlpineSionDefault(0f);

        // Frame 1 at 128x128
        {
            var slot = frameRing.BeginFrame();
            waterPass.BeginFrame(slot.Index);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            pbr1.Record(cmd, slot.Index, viewProj, camPos, [], new Color4(0.1f, 0.2f, 0.3f, 1f));
            waterPass.Record(cmd, slot.Index, pbr1.GetFrameCameraSrv(slot.Index), pbr1.GetFrameLightingSrv(slot.Index),
                pbr1, in waterParams, [new WaterDrawItem(waterQuad.VertexSrv, waterQuad.IndexSrv, waterQuad.IndexCount)],
                writeWaterDepth: true);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Resize in-flight to 64x64 (retiring old snapshots via BindlessHeap) and render Frame 2.
        waterPass.Resize(64, 64);
        Assert.Equal(64u, waterPass.Width);
        Assert.Equal(64u, waterPass.Height);

        {
            var slot = frameRing.BeginFrame();
            waterPass.BeginFrame(slot.Index);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            pbr2.Record(cmd, slot.Index, viewProj, camPos, [], new Color4(0.1f, 0.2f, 0.3f, 1f));
            waterPass.Record(cmd, slot.Index, pbr2.GetFrameCameraSrv(slot.Index), pbr2.GetFrameLightingSrv(slot.Index),
                pbr2, in waterParams, [new WaterDrawItem(waterQuad.VertexSrv, waterQuad.IndexSrv, waterQuad.IndexCount)],
                writeWaterDepth: true);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
    }

    [Fact]
    public void FoliageAndClothPass_ResolveSliceAndRecordFlagBatch_RejectOutOfBoundsCounts()
    {
        const uint w = 64;
        const uint h = 64;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: false);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var foliage = new FoliageAndClothPass(device, bindless, frameCount: frameRing.FrameCount);

        var verts = new FoliageVertexGpu[]
        {
            new() { Position = Vector3.Zero, Normal = Vector3.UnitZ, Tangent = new Vector4(1, 0, 0, 1), Color = Vector4.One },
            new() { Position = Vector3.UnitX, Normal = Vector3.UnitZ, Tangent = new Vector4(1, 0, 0, 1), Color = Vector4.One },
            new() { Position = Vector3.UnitY, Normal = Vector3.UnitZ, Tangent = new Vector4(1, 0, 0, 1), Color = Vector4.One },
        };
        var indices = new uint[] { 0, 1, 2 };
        var flagMesh = foliage.UploadMesh(verts, indices, "TestFlag");

        var slot = frameRing.BeginFrame();
        foliage.BeginFrame(slot.Index);

        // Before Update*, ResolveSlice must throw ArgumentOutOfRangeException.
        Assert.Throws<ArgumentOutOfRangeException>(() => foliage.ResolveSlice(slot.Index, 0, 1u));

        var barkParams = FoliageParamsGpu.DefaultBark(0f, 0f);
        foliage.UpdateBark(slot.Index, in barkParams, [new FoliageInstanceGpu { Model = Matrix4x4.Identity, PrevModel = Matrix4x4.Identity }]);

        // Exact count succeeds; overrideCount > uploaded count throws ArgumentOutOfRangeException.
        var okSlice = foliage.ResolveSlice(slot.Index, 0, 1u);
        Assert.Equal(1u, okSlice.InstanceCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => foliage.ResolveSlice(slot.Index, 0, 2u));

        // RecordFlagBatch rejects un-updated / out-of-bounds slices without issuing OOB draws.
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            foliage.RecordFlagBatch(cmd, slot.Index, pbrPass, flagMesh, new FoliageBatchSlice(0u, 0u, 1u)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            foliage.RecordFlagBatch(cmd, slot.Index, pbrPass, flagMesh, new FoliageBatchSlice(0u, 255u, 2u)));

        cmd.Close();
        frameRing.EndFrame(device.DirectQueue);
    }

    [Fact]
    public void Dxc_Compiles_AllModifiedR2bShaders()
    {
        var shaderDir = PbrMeshPass.DefaultShaderDirectory;
        var compiler = new DxcShaderCompiler();

        var targets = new (string File, string Entry, string Profile, string[]? Defines)[]
        {
            ("RestirDi.cs.hlsl", "InitialAndTemporal", DxcShaderCompiler.DefaultComputeProfile, null),
            ("RestirDi.cs.hlsl", "SpatialAndShade", DxcShaderCompiler.DefaultComputeProfile, null),
            ("RestirDenoise.cs.hlsl", "TemporalAccumulate", DxcShaderCompiler.DefaultComputeProfile, null),
            ("RestirDenoise.cs.hlsl", "ATrousFilter", DxcShaderCompiler.DefaultComputeProfile, null),
            ("RestirDenoise.cs.hlsl", "ReModulateAndComposite", DxcShaderCompiler.DefaultComputeProfile, null),
            ("Rcas.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
            ("Taa.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
            ("Bloom.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
            ("WaterSurface.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("WaterSurface.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, ["WATER_WRITE_VELOCITY=1"]),
            ("TreeBark.vs.hlsl", "main", DxcShaderCompiler.DefaultVertexProfile, null),
            ("TreeBark.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("TreeLeaves.vs.hlsl", "main", DxcShaderCompiler.DefaultVertexProfile, null),
            ("TreeImpostor.vs.hlsl", "main", DxcShaderCompiler.DefaultVertexProfile, null),
            ("TreeImpostor.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("FlagCloth.vs.hlsl", "main", DxcShaderCompiler.DefaultVertexProfile, null),
            ("ContactShadow.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
            ("TerrainSurface.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("TerrainTileBake.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
        };

        foreach (var (file, entry, profile, defines) in targets)
        {
            var hlslPath = Path.Combine(shaderDir, file);
            var dxil = compiler.CompileSource(
                File.ReadAllText(hlslPath),
                file,
                entry,
                profile,
                includeDirectory: shaderDir,
                defines: defines,
                additionalIncludeDirectories: [shaderDir]);
            Assert.True(dxil.Length > 0, $"Empty DXIL for {file}:{entry}");
        }
    }

    private static float[] ReadR32f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint w, uint h)
    {
        var result = new float[w * h];
        var pitch = (int)fp.Footprint.RowPitch;
        var data = readback.Map<byte>(0, (int)(pitch * h));
        try
        {
            for (var y = 0; y < h; y++)
            {
                var row = MemoryMarshal.Cast<byte, float>(data.Slice(y * pitch, (int)w * 4));
                row.CopyTo(result.AsSpan(y * (int)w, (int)w));
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }
}
