using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Trait("Category", "Cpu")]
public sealed class SaltyS2aCpuTests
{
    [Fact]
    public void ShadowPass_CameraUpPoleAndZeroSun_ProduceFiniteCascades()
    {
        var poles = new[]
        {
            (Target: Vector3.UnitY, Up: Vector3.UnitY, Label: "StraightUp"),
            (Target: -Vector3.UnitY, Up: Vector3.UnitY, Label: "StraightDown"),
            (Target: Vector3.UnitZ, Up: Vector3.UnitZ, Label: "ForwardParallelUp"),
        };

        foreach (var (target, up, label) in poles)
        {
            var (lightViewProjs, splits, sunDir) = ShadowPass.ComputeCascades(
                cameraPos: Vector3.Zero,
                cameraTarget: target,
                cameraUp: up,
                fovY: 60f * (MathF.PI / 180f),
                aspect: 16f / 9f,
                nearPlane: 0.25f,
                shadowFarPlane: 120f,
                directionToSun: Vector3.Zero);

            Assert.Equal(ShadowPass.CascadeCount, lightViewProjs.Length);
            Assert.Equal(ShadowPass.CascadeCount, splits.Length);
            Assert.True(float.IsFinite(sunDir.X) && float.IsFinite(sunDir.Y) && float.IsFinite(sunDir.Z), $"{label}: non-finite sunDir");
            Assert.InRange(sunDir.Length(), 0.99f, 1.01f);

            for (var c = 0; c < ShadowPass.CascadeCount; c++)
            {
                Assert.True(float.IsFinite(splits[c]) && splits[c] > 0f, $"{label}: invalid split[{c}]={splits[c]}");
                AssertMatrixFinite(lightViewProjs[c], $"{label}.Cascade[{c}]");
            }
        }
    }

    [Fact]
    public void GltfMeshLoader_RejectsNonTrianglePrimitives_AndNonMultipleOf3Indices()
    {
        var tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-s2a-gltf-mode-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // 1. Non-TRIANGLES primitive (mode 3 = LINE_STRIP)
            var lineBin = new byte[40];
            Buffer.BlockCopy(new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }, 0, lineBin, 0, 36);
            Buffer.BlockCopy(new ushort[] { 0, 1 }, 0, lineBin, 36, 4);
            var linePath = Path.Combine(tempDir, "lines.gltf");
            File.WriteAllText(linePath, $$"""
                {
                  "asset": { "version": "2.0" },
                  "scene": 0,
                  "scenes": [{ "nodes": [0] }],
                  "nodes": [{ "mesh": 0 }],
                  "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1, "mode": 3 }] }],
                  "buffers": [{ "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(lineBin)}}", "byteLength": 40 }],
                  "bufferViews": [
                    { "buffer": 0, "byteOffset": 0, "byteLength": 36 },
                    { "buffer": 0, "byteOffset": 36, "byteLength": 4 }
                  ],
                  "accessors": [
                    { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
                    { "bufferView": 1, "componentType": 5123, "count": 2, "type": "SCALAR" }
                  ]
                }
                """, new UTF8Encoding(false));

            var ex = Assert.Throws<NotSupportedException>(() => GltfMeshLoader.DecodeFromFile(linePath));
            Assert.Contains("LINE_STRIP", ex.Message, StringComparison.OrdinalIgnoreCase);

            // 2. TRIANGLES primitive with 4 indices (4 % 3 != 0)
            var badIdxBin = new byte[44];
            Buffer.BlockCopy(new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }, 0, badIdxBin, 0, 36);
            Buffer.BlockCopy(new ushort[] { 0, 1, 2, 0 }, 0, badIdxBin, 36, 8);
            var badIdxPath = Path.Combine(tempDir, "bad_indices.gltf");
            File.WriteAllText(badIdxPath, $$"""
                {
                  "asset": { "version": "2.0" },
                  "scene": 0,
                  "scenes": [{ "nodes": [0] }],
                  "nodes": [{ "mesh": 0 }],
                  "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1, "mode": 4 }] }],
                  "buffers": [{ "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(badIdxBin)}}", "byteLength": 44 }],
                  "bufferViews": [
                    { "buffer": 0, "byteOffset": 0, "byteLength": 36 },
                    { "buffer": 0, "byteOffset": 36, "byteLength": 8 }
                  ],
                  "accessors": [
                    { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
                    { "bufferView": 1, "componentType": 5123, "count": 4, "type": "SCALAR" }
                  ]
                }
                """, new UTF8Encoding(false));

            var idxEx = Assert.ThrowsAny<Exception>(() => GltfMeshLoader.DecodeFromFile(badIdxPath));
            Assert.True(
                idxEx is InvalidDataException or SharpGLTF.Validation.SchemaException,
                $"Expected InvalidDataException or SchemaException for non-multiple-of-3 triangle indices, got {idxEx.GetType().FullName}");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void GltfMeshLoader_DeduplicatesByImageSrgbAndNormalFlag_AndUsesSpecDefaults()
    {
        var tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-s2a-gltf-tex-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // Non-uniform 2x2 RGBA texture so linear box-filter mip1 differs from unit-normalized normal-map mip1.
            var pngPath = Path.Combine(tempDir, "shared.png");
            var rgba = new byte[]
            {
                255, 128, 255, 255,
                0,   128, 255, 255,
                128, 255, 255, 255,
                128, 0,   255, 255,
            };
            PngImageWriter.WriteRgba(pngPath, 2, 2, rgba);
            var pngB64 = Convert.ToBase64String(File.ReadAllBytes(pngPath));

            var bin = new byte[44];
            Buffer.BlockCopy(new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }, 0, bin, 0, 36);
            Buffer.BlockCopy(new ushort[] { 0, 1, 2 }, 0, bin, 36, 6);
            var binB64 = Convert.ToBase64String(bin);

            var gltfPath = Path.Combine(tempDir, "shared_tex.gltf");
            File.WriteAllText(gltfPath, $$"""
                {
                  "asset": { "version": "2.0" },
                  "scene": 0,
                  "scenes": [{ "nodes": [0, 1, 2] }],
                  "nodes": [{ "mesh": 0 }, { "mesh": 1 }, { "mesh": 2 }],
                  "meshes": [
                    { "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1, "material": 0 }] },
                    { "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1, "material": 1 }] },
                    { "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1, "material": 2 }] }
                  ],
                  "images": [{ "uri": "data:image/png;base64,{{pngB64}}" }],
                  "textures": [{ "source": 0 }],
                  "materials": [
                    {
                      "name": "MatA_SharesImageForMrAndNormal",
                      "pbrMetallicRoughness": {
                        "metallicRoughnessTexture": { "index": 0 }
                      },
                      "normalTexture": { "index": 0 }
                    },
                    {
                      "name": "MatB_ReusesSameMrAndNormal",
                      "pbrMetallicRoughness": {
                        "metallicRoughnessTexture": { "index": 0 }
                      },
                      "normalTexture": { "index": 0 }
                    },
                    {
                      "name": "MatC_OmittedMrAndBlend",
                      "alphaMode": "BLEND"
                    }
                  ],
                  "buffers": [{ "uri": "data:application/octet-stream;base64,{{binB64}}", "byteLength": 44 }],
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

            var asset = GltfMeshLoader.DecodeFromFile(gltfPath);
            Assert.Equal(3, asset.Materials.Count);

            var matA = asset.Materials[0];
            var matB = asset.Materials[1];
            var matC = asset.Materials[2];

            // MR (false, false) and Normal (false, true) must NOT alias each other,
            // while MatB must deduplicate to the same 2 decoded textures.
            Assert.Equal(2, asset.Textures.Count);
            Assert.NotEqual(matA.MetallicRoughnessSrv, matA.NormalSrv);
            Assert.Equal(matA.MetallicRoughnessSrv, matB.MetallicRoughnessSrv);
            Assert.Equal(matA.NormalSrv, matB.NormalSrv);

            // glTF 2.0 spec defaults when pbrMetallicRoughness factors are omitted: metallic=1.0, roughness=1.0.
            Assert.Equal(1.0f, matA.EmissiveFactorAndMetallic.W);
            Assert.Equal(1.0f, matA.RoughnessFactor);
            Assert.Equal(1.0f, matC.EmissiveFactorAndMetallic.W);
            Assert.Equal(1.0f, matC.RoughnessFactor);
            Assert.Equal(2u, matC.AlphaMode);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RestirDenoiserPass_ScaleOrDimensionMismatch_ThrowsInvalidOperationException()
    {
        // Matching Full/Full passes
        RestirDenoiserPass.ValidateCompatibility(
            RestirScale.Full, 1280, 720, 1280, 720,
            expectedScale: RestirScale.Full,
            sourceScale: RestirScale.Full, sourceWidth: 1280, sourceHeight: 720, sourceFullWidth: 1280, sourceFullHeight: 720);

        // Expected scale mismatch
        Assert.Throws<InvalidOperationException>(() =>
            RestirDenoiserPass.ValidateCompatibility(
                RestirScale.Full, 1280, 720, 1280, 720,
                expectedScale: RestirScale.Half));

        // Source RestirDiPass scale mismatch
        Assert.Throws<InvalidOperationException>(() =>
            RestirDenoiserPass.ValidateCompatibility(
                RestirScale.Full, 1280, 720, 1280, 720,
                expectedScale: null,
                sourceScale: RestirScale.Half, sourceWidth: 640, sourceHeight: 360, sourceFullWidth: 1280, sourceFullHeight: 720));

        // Dimension mismatch even with same scale
        Assert.Throws<InvalidOperationException>(() =>
            RestirDenoiserPass.ValidateCompatibility(
                RestirScale.Half, 640, 360, 1280, 720,
                expectedScale: null,
                sourceScale: RestirScale.Half, sourceWidth: 960, sourceHeight: 540, sourceFullWidth: 1920, sourceFullHeight: 1080));
    }

    [Fact]
    public void TerrainSurfaceParamsGpu_DemInfo_HasUnifiedMinYScaleSpanMapSizeGridResLayout()
    {
        Assert.Equal(160, Marshal.SizeOf<TerrainSurfaceParamsGpu>());
        Assert.Equal(160, Unsafe.SizeOf<TerrainSurfaceParamsGpu>());
        Assert.Equal(64, (int)Marshal.OffsetOf<TerrainSurfaceParamsGpu>(nameof(TerrainSurfaceParamsGpu.DemInfo)));

        var repoRoot = FindRepoRoot();
        var vsSource = File.ReadAllText(Path.Combine(repoRoot, "src", "Fensalir.D3D12", "Shaders", "TerrainSurface.vs.hlsl"));
        var psSource = File.ReadAllText(Path.Combine(repoRoot, "src", "Fensalir.D3D12", "Shaders", "TerrainSurface.ps.hlsl"));
        Assert.Contains("tp.demInfo.z", vsSource);
        Assert.Contains("tp.demInfo.w", vsSource);
        Assert.Contains("tp.demInfo.z", psSource);
    }

    [Fact]
    public void RigidDebrisDemConfig_DemInfo_MatchesTerrainSurfaceMinYScaleSpanMapSizeGridResLayout()
    {
        Assert.Equal(48, (int)Marshal.OffsetOf<RigidDebrisStepParamsGpu>(nameof(RigidDebrisStepParamsGpu.DemInfo)));

        const float minY = -12.5f;
        const float scaleSpan = 120.0f;
        const float mapSizeM = 3072.0f;
        const float gridRes = 513.0f;

        var terrainParams = new TerrainSurfaceParamsGpu
        {
            DemInfo = new Vector4(minY, scaleSpan, mapSizeM, gridRes),
        };

        var fromRaw = RigidDebrisDemConfig.FromRawDem(new BindlessSrv(7u), gridRes: gridRes, mapSizeM: mapSizeM);
        Assert.Equal(mapSizeM, fromRaw.DemInfo.Z);
        Assert.Equal(gridRes, fromRaw.DemInfo.W);
        Assert.Equal(new Vector4(0f, 0f, terrainParams.DemInfo.Z, terrainParams.DemInfo.W), fromRaw.DemInfo);

        var terrainStub = (TerrainPass)RuntimeHelpers.GetUninitializedObject(typeof(TerrainPass));
        var fromTerrain = RigidDebrisDemConfig.FromTerrainPass(
            new BindlessSrv(7u),
            terrainParams.DemInfo,
            new Vector2(-1536f, -1536f),
            192f,
            terrainStub);
        Assert.Equal(terrainParams.DemInfo, fromTerrain.DemInfo);
        Assert.Equal(mapSizeM, fromTerrain.DemInfo.Z);
        Assert.Equal(gridRes, fromTerrain.DemInfo.W);

        var repoRoot = FindRepoRoot();
        var debrisStepSource = File.ReadAllText(Path.Combine(repoRoot, "src", "Fensalir.D3D12", "Shaders", "RigidDebrisStep.cs.hlsl"));
        Assert.Contains("float mapSize = max(1.0f, p.DemInfo.z);", debrisStepSource);
        Assert.Contains("float gridRes = max(2.0f, p.DemInfo.w);", debrisStepSource);
    }

    [Fact]
    public void GltfMeshLoader_AllowsDegenerateUvAndCollinearTriangle_WithUnitNormals()
    {
        var tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-s2a-degen-cpu-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var gltfPath = WriteDegenerateUvCollinearGltf(tempDir, unitNormals: true);
            var asset = GltfMeshLoader.DecodeFromFile(gltfPath);
            Assert.Equal(7, asset.Vertices.Count);
            Assert.Equal(9, asset.Indices.Count);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void GtaoBlurConstants_LayoutAndReverseZLinearDepthMath_AreExact()
    {
        Assert.Equal(48, Marshal.SizeOf<GtaoPass.GtaoBlurConstants>());
        Assert.Equal(48, Unsafe.SizeOf<GtaoPass.GtaoBlurConstants>());
        Assert.Equal(32, (int)Marshal.OffsetOf<GtaoPass.GtaoBlurConstants>(nameof(GtaoPass.GtaoBlurConstants.ZNear)));
        Assert.Equal(36, (int)Marshal.OffsetOf<GtaoPass.GtaoBlurConstants>(nameof(GtaoPass.GtaoBlurConstants.ZFar)));

        const float zNear = 0.25f;
        const float zFar = 500.0f;
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 16f / 9f, zNear, zFar);
        var jittered = TaaPass.ApplyProjectionJitter(proj, new Vector2(0.35f, -0.25f), 1280, 720);
        Assert.True(Matrix4x4.Invert(jittered, out var invProj));

        var (extractedNear, extractedFar) = GtaoPass.ExtractReverseZPlanes(invProj);
        Assert.InRange(extractedNear, zNear - 1e-4f, zNear + 1e-4f);
        Assert.InRange(extractedFar, zFar - 1e-2f, zFar + 1e-2f);

        Assert.InRange(GtaoPass.LinearizeReverseZ(1.0f, zNear, zFar), zNear - 1e-4f, zNear + 1e-4f);
        Assert.InRange(GtaoPass.LinearizeReverseZ(0.0f, zNear, zFar), zFar - 1e-3f, zFar + 1e-3f);
        Assert.Equal(zFar, GtaoPass.LinearizeReverseZ(float.NaN, zNear, zFar));

        // Verify round-trip for a 100m view-space depth and relative bilateral edge-stopping weight.
        var clip100 = Vector4.Transform(new Vector4(0f, 0f, -100f, 1f), proj);
        var raw100 = clip100.Z / clip100.W;
        var lin100 = GtaoPass.LinearizeReverseZ(raw100, zNear, zFar);
        Assert.InRange(lin100, 99.9f, 100.1f);

        var wCliff = MathF.Exp(-MathF.Abs(180f - lin100) / (MathF.Max(lin100, 0.1f) * 0.04f));
        var wSameSurface = MathF.Exp(-MathF.Abs(101f - lin100) / (MathF.Max(lin100, 0.1f) * 0.04f));
        Assert.True(wCliff < 1e-5f, $"Expected cliff weight < 1e-5, got {wCliff}");
        Assert.True(wSameSurface > 0.75f, $"Expected smooth surface weight > 0.75, got {wSameSurface}");
    }

    [Fact]
    public void BakePmremCubemap_IrradianceUsesOneOverNNormalization()
    {
        var repoRoot = FindRepoRoot();
        var scriptPath = Path.Combine(repoRoot, "scripts", "bake-pmrem-cubemap.py");
        var source = File.ReadAllText(scriptPath);
        Assert.Contains("return result / sample_count", source);
        Assert.DoesNotContain("math.pi / sample_count", source);

        // Verify irradiance_face on a constant unit-radiance environment returns ~1.0 (E / PI), not PI.
        string? pythonExe = null;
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
                using var probeProc = Process.Start(probe);
                if (probeProc is not null)
                {
                    var probeOut = probeProc.StandardOutput.ReadToEnd().Trim();
                    probeProc.StandardError.ReadToEnd();
                    if (probeProc.WaitForExit(10_000) && probeProc.ExitCode == 0 && probeOut == "OK")
                    {
                        pythonExe = candidate;
                        break;
                    }
                }
            }
            catch
            {
                // Candidate interpreter not present on this host; try next.
            }
        }

        if (pythonExe is not null)
        {
            var psi = new ProcessStartInfo(pythonExe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-B");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(
                "import importlib.util, numpy as np; " +
                $"spec = importlib.util.spec_from_file_location('bake', {System.Text.Json.JsonSerializer.Serialize(scriptPath)}); " +
                "m = importlib.util.module_from_spec(spec); spec.loader.exec_module(m); " +
                "env = np.ones((8, 16, 3), dtype=np.float32); " +
                "out = m.irradiance_face(env, 0, 4, 32); " +
                "print(f'{out.mean():.6f}')");
            using var proc = Process.Start(psi);
            Assert.NotNull(proc);
            var stdout = proc!.StandardOutput.ReadToEnd().Trim();
            var stderr = proc.StandardError.ReadToEnd().Trim();
            Assert.True(proc.WaitForExit(10_000), $"{pythonExe} timed out running bake-pmrem-cubemap.py");
            Assert.True(proc.ExitCode == 0, $"{pythonExe} failed (exit {proc.ExitCode}): {stderr}");
            Assert.True(
                float.TryParse(stdout, System.Globalization.CultureInfo.InvariantCulture, out var mean),
                $"Expected numeric irradiance mean from {pythonExe}, got '{stdout}'");
            Assert.InRange(mean, 0.99f, 1.01f);
        }
    }

    internal static string WriteDegenerateUvCollinearGltf(string tempDir, bool unitNormals)
    {
        var pngPath = Path.Combine(tempDir, "norm.png");
        PngImageWriter.WriteRgba(pngPath, 2, 2, [128, 128, 255, 255, 200, 128, 255, 255, 128, 200, 255, 255, 64, 64, 255, 255]);
        var pngB64 = Convert.ToBase64String(File.ReadAllBytes(pngPath));

        var pos = new float[]
        {
            -1f, -1f, 0f,  1f, -1f, 0f,  1f, 1f, 0f,  -1f, 1f, 0f,
            -0.5f, 0f, 0.1f,  0.0f, 0f, 0.1f,  0.5f, 0f, 0.1f,
        };
        var nrm = new float[pos.Length];
        if (unitNormals)
        {
            for (var i = 0; i < nrm.Length; i += 3)
            {
                nrm[i + 2] = 1.0f;
            }
        }
        var uv = new float[]
        {
            0.5f, 0.5f,  0.5f, 0.5f,  0.5f, 0.5f,  0.5f, 0.5f,
            0f, 0f,  0f, 0f,  0f, 0f,
        };
        var idx = new ushort[] { 0, 1, 2, 0, 2, 3, 4, 5, 6 };
        var bin = new byte[pos.Length * 4 + nrm.Length * 4 + uv.Length * 4 + idx.Length * 2 + 2];
        var off0 = 0;
        var off1 = pos.Length * 4;
        var off2 = off1 + nrm.Length * 4;
        var off3 = off2 + uv.Length * 4;
        Buffer.BlockCopy(pos, 0, bin, off0, pos.Length * 4);
        Buffer.BlockCopy(nrm, 0, bin, off1, nrm.Length * 4);
        Buffer.BlockCopy(uv, 0, bin, off2, uv.Length * 4);
        Buffer.BlockCopy(idx, 0, bin, off3, idx.Length * 2);

        var gltfPath = Path.Combine(tempDir, "degen.gltf");
        File.WriteAllText(gltfPath, $$"""
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [0] }],
              "nodes": [{ "mesh": 0 }],
              "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2 }, "indices": 3, "material": 0 }] }],
              "images": [{ "uri": "data:image/png;base64,{{pngB64}}" }],
              "textures": [{ "source": 0 }],
              "materials": [{
                "pbrMetallicRoughness": { "baseColorFactor": [0.8, 0.4, 0.2, 1.0], "metallicFactor": 0.5, "roughnessFactor": 0.0 },
                "normalTexture": { "index": 0 }
              }],
              "buffers": [{ "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(bin)}}", "byteLength": {{bin.Length}} }],
              "bufferViews": [
                { "buffer": 0, "byteOffset": {{off0}}, "byteLength": {{pos.Length * 4}} },
                { "buffer": 0, "byteOffset": {{off1}}, "byteLength": {{nrm.Length * 4}} },
                { "buffer": 0, "byteOffset": {{off2}}, "byteLength": {{uv.Length * 4}} },
                { "buffer": 0, "byteOffset": {{off3}}, "byteLength": {{idx.Length * 2}} }
              ],
              "accessors": [
                { "bufferView": 0, "componentType": 5126, "count": 7, "type": "VEC3" },
                { "bufferView": 1, "componentType": 5126, "count": 7, "type": "VEC3" },
                { "bufferView": 2, "componentType": 5126, "count": 7, "type": "VEC2" },
                { "bufferView": 3, "componentType": 5123, "count": 9, "type": "SCALAR" }
              ]
            }
            """, new UTF8Encoding(false));
        return gltfPath;
    }

    private static void AssertMatrixFinite(Matrix4x4 m, string label)
    {
        Assert.True(
            float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
            float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
            float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
            float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44),
            $"{label} contains non-finite entries: {m}");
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
public sealed class SaltyS2aGpuTests
{
    [Fact]
    public void NegativeScaleMesh_DetLessThanZero_RendersOutwardFacingViaCwPso()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        var vertices = new PbrVertex[]
        {
            new() { Position = new Vector3(-0.8f, -0.8f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 1f) },
            new() { Position = new Vector3( 0.8f, -0.8f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(1f, 1f) },
            new() { Position = new Vector3( 0.8f,  0.8f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(1f, 0f) },
            new() { Position = new Vector3(-0.8f,  0.8f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 0f) },
        };
        var indices = new uint[] { 0, 1, 2, 0, 2, 3 };
        var opaqueMat = new PbrMaterialGpu
        {
            BaseColorFactor = new Vector4(0.2f, 0.85f, 0.3f, 1.0f),
            EmissiveFactorAndMetallic = new Vector4(0f, 0f, 0f, 0.0f),
            RoughnessFactor = 0.6f,
            NormalScale = 1.0f,
            BaseColorSrv = uint.MaxValue,
            MetallicRoughnessSrv = uint.MaxValue,
            NormalSrv = uint.MaxValue,
            EmissiveSrv = uint.MaxValue,
            DoubleSided = 0u,
        };
        var doubleSidedMat = opaqueMat with { DoubleSided = 1u };

        using var opaqueMesh = GltfMeshLoader.CreateProcedural(device, bindless, "NegScaleOpaque", vertices, indices, opaqueMat, doubleSided: false);
        using var dsMesh = GltfMeshLoader.CreateProcedural(device, bindless, "NegScaleDoubleSided", vertices, indices, doubleSidedMat, doubleSided: true);

        var camPos = new Vector3(0f, 0f, 3.0f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1.0f, 0.1f, 50f);
        var viewProj = view * proj;
        var negScaleWorld = Matrix4x4.CreateScale(-1f, 1f, 1f);
        Assert.True(negScaleWorld.GetDeterminant() < 0f);

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        var normFp = GetPlacedFootprint(PbrMeshPass.NormalRoughnessFormat, w, h, out var normBytes);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);
        using var normRb = CreateReadback(device.Device, normBytes);
        using var dsNormRb = CreateReadback(device.Device, normBytes);

        // Pass 1: Depth prepass + prepass-shaded opaque negative-scale mesh
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var items = new[] { new PbrMeshPass.DrawItem(opaqueMesh, negScaleWorld) };
            pbrPass.RecordDepthPrepass(cmd, slot.Index, viewProj, items, transitionForComputeRead: false);
            pbrPass.Record(cmd, slot.Index, viewProj, camPos, items, new Color4(0f, 0f, 0f, 1f), usedDepthPrepass: true);
            CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);
            CopyTex2D(cmd, pbrPass.NormalRoughnessTarget, normRb, normFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();
        }

        // Pass 2: Double-sided negative-scale mesh (SV_IsFrontFace must not flip +Z normal to -Z)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            var items = new[] { new PbrMeshPass.DrawItem(dsMesh, negScaleWorld) };
            pbrPass.Record(cmd, slot.Index, viewProj, camPos, items, new Color4(0f, 0f, 0f, 1f), usedDepthPrepass: false);
            CopyTex2D(cmd, pbrPass.NormalRoughnessTarget, dsNormRb, normFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();
        }

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        var hdr = ReadRgba16f(hdrRb, hdrFp, w, h);
        var norm = ReadRgba16f(normRb, normFp, w, h);
        var dsNorm = ReadRgba16f(dsNormRb, normFp, w, h);

        var center = (int)(h / 2 * w + w / 2);
        Assert.True(hdr[center].Y > 0.01f, $"Expected negative-scale opaque quad to render green pixel at center, got {hdr[center]}");
        Assert.True(norm[center].Z > 0.8f, $"Expected outward +Z normal on negative-scale opaque quad, got {norm[center]}");
        Assert.True(dsNorm[center].Z > 0.8f, $"Expected outward +Z normal on negative-scale double-sided quad, got {dsNorm[center]}");
    }

    [Fact]
    public void DegenerateUvAndCollinearTriangle_ProducesFinitePbrOutput()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        // Feed zero normals + constant degenerate UVs + a normal texture + collinear triangle directly
        // via CreateProcedural (bypassing SharpGLTF schema validation which forbids zero normals)
        // so PerturbNormal's zero-normal / zero-tangent / collinear NaN guards run on real GPU.
        var normPixels = new byte[] { 128, 128, 255, 255, 200, 128, 255, 255, 128, 200, 255, 255, 64, 64, 255, 255 };
        using var normTex = CreateUploadedTex2D(device, Format.R8G8B8A8_UNorm, 2, 2, normPixels, 4);
        var normSrv = bindless.AllocateSrv(normTex.Resource, new ShaderResourceViewDescription
        {
            Format = Format.R8G8B8A8_UNorm,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
        try
        {
            var vertices = new PbrVertex[]
            {
                new() { Position = new Vector3(-1f, -1f, 0f), Normal = Vector3.Zero, Uv = new Vector2(0.5f, 0.5f) },
                new() { Position = new Vector3( 1f, -1f, 0f), Normal = Vector3.Zero, Uv = new Vector2(0.5f, 0.5f) },
                new() { Position = new Vector3( 1f,  1f, 0f), Normal = Vector3.Zero, Uv = new Vector2(0.5f, 0.5f) },
                new() { Position = new Vector3(-1f,  1f, 0f), Normal = Vector3.Zero, Uv = new Vector2(0.5f, 0.5f) },
                new() { Position = new Vector3(-0.5f, 0f, 0.1f), Normal = Vector3.Zero, Uv = Vector2.Zero },
                new() { Position = new Vector3( 0.0f, 0f, 0.1f), Normal = Vector3.Zero, Uv = Vector2.Zero },
                new() { Position = new Vector3( 0.5f, 0f, 0.1f), Normal = Vector3.Zero, Uv = Vector2.Zero },
            };
            var indices = new uint[] { 0, 1, 2, 0, 2, 3, 4, 5, 6 };
            var mat = new PbrMaterialGpu
            {
                BaseColorFactor = new Vector4(0.8f, 0.4f, 0.2f, 1.0f),
                EmissiveFactorAndMetallic = new Vector4(0f, 0f, 0f, 0.5f),
                RoughnessFactor = 0.0f,
                NormalScale = 1.0f,
                BaseColorSrv = uint.MaxValue,
                MetallicRoughnessSrv = uint.MaxValue,
                NormalSrv = normSrv.Index,
                EmissiveSrv = uint.MaxValue,
                DoubleSided = 0u,
            };

            using var mesh = GltfMeshLoader.CreateProcedural(device, bindless, "DegenZeroNormal", vertices, indices, mat);
            AssertFinitePbrOutputForMesh(device, frameRing, pbrPass, mesh, w, h);
        }
        finally
        {
            bindless.Free(normSrv);
        }
    }

    [Fact]
    public void GltfDegenerateUvAndCollinearTriangle_WithUnitNormals_ProducesFinitePbrOutput()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        var tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-s2a-degen-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var gltfPath = SaltyS2aCpuTests.WriteDegenerateUvCollinearGltf(tempDir, unitNormals: true);
            using var mesh = GltfMeshLoader.LoadFromFile(device, bindless, gltfPath);
            AssertFinitePbrOutputForMesh(device, frameRing, pbrPass, mesh, w, h);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RestirDenoiserPass_Record_MismatchedScaleOrSourcePass_ThrowsInvalidOperationException()
    {
        const uint w = 64;
        const uint h = 64;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: false);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var restirHalf = new RestirDiPass(device, bindless, w, h, frameCount: frameRing.FrameCount, scale: RestirScale.Half);
        using var denoiserFull = new RestirDenoiserPass(device, bindless, w, h, frameCount: frameRing.FrameCount, scale: RestirScale.Full);

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

        Assert.Throws<InvalidOperationException>(() =>
            denoiserFull.Record(cmd, slot.Index, pbrPass, expectedScale: RestirScale.Half));

        Assert.Throws<InvalidOperationException>(() =>
            denoiserFull.Record(cmd, slot.Index, pbrPass, sourcePass: restirHalf));

        cmd.Close();
        frameRing.EndFrame(device.DirectQueue);
    }

    private static void AssertFinitePbrOutputForMesh(
        FensalirDevice device,
        FrameRing frameRing,
        PbrMeshPass pbrPass,
        GltfGpuMesh mesh,
        uint w,
        uint h)
    {
        var camPos = new Vector3(0f, 0f, 3.0f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1.0f, 0.1f, 50f);
        var viewProj = view * proj;
        // Place previous transform behind the camera (prevClip.w < 0) to trigger velocity guard.
        var prevWorldBehindCam = Matrix4x4.CreateTranslation(0f, 0f, 20.0f);

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        var velFp = GetPlacedFootprint(PbrMeshPass.VelocityFormat, w, h, out var velBytes);
        var normFp = GetPlacedFootprint(PbrMeshPass.NormalRoughnessFormat, w, h, out var normBytes);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);
        using var velRb = CreateReadback(device.Device, velBytes);
        using var normRb = CreateReadback(device.Device, normBytes);

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        pbrPass.Record(
            cmd, slot.Index, viewProj, camPos,
            [new PbrMeshPass.DrawItem(mesh, Matrix4x4.Identity, prevWorldBehindCam)],
            new Color4(0f, 0f, 0f, 1f));
        CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);
        CopyTex2D(cmd, pbrPass.VelocityTarget, velRb, velFp);
        CopyTex2D(cmd, pbrPass.NormalRoughnessTarget, normRb, normFp);
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        var hdr = ReadRgba16f(hdrRb, hdrFp, w, h);
        var vel = ReadRg16f(velRb, velFp, w, h);
        var norm = ReadRgba16f(normRb, normFp, w, h);

        for (var i = 0; i < hdr.Length; i++)
        {
            Assert.True(float.IsFinite(hdr[i].X) && float.IsFinite(hdr[i].Y) && float.IsFinite(hdr[i].Z), $"Non-finite HDR at {i}");
            Assert.True(float.IsFinite(vel[i].X) && float.IsFinite(vel[i].Y), $"Non-finite velocity at {i}");
            Assert.True(float.IsFinite(norm[i].X) && float.IsFinite(norm[i].Y) && float.IsFinite(norm[i].Z), $"Non-finite normal at {i}");
        }

        var center = (int)(h / 2 * w + w / 2);
        Assert.Equal(0f, vel[center].X);
        Assert.Equal(0f, vel[center].Y);
    }

    [Fact]
    public void RecordIndirect_RespectsNonZeroPassSlice()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var indirectPass = new IndirectDrawPass(device, bindless, maxInstances: 8, maxTemplates: 2, frameCount: frameRing.FrameCount);

        var vertices = new PbrVertex[]
        {
            new() { Position = new Vector3(-0.6f, -0.6f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 1f) },
            new() { Position = new Vector3( 0.6f, -0.6f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(1f, 1f) },
            new() { Position = new Vector3( 0.6f,  0.6f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(1f, 0f) },
            new() { Position = new Vector3(-0.6f,  0.6f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 0f) },
        };
        var indices = new uint[] { 0, 1, 2, 0, 2, 3 };
        var matDirect = new PbrMaterialGpu
        {
            BaseColorFactor = new Vector4(0.1f, 0.2f, 0.9f, 1.0f),
            EmissiveFactorAndMetallic = Vector4.Zero,
            RoughnessFactor = 0.6f,
            NormalScale = 1.0f,
            BaseColorSrv = uint.MaxValue,
            MetallicRoughnessSrv = uint.MaxValue,
            NormalSrv = uint.MaxValue,
            EmissiveSrv = uint.MaxValue,
        };
        var matIndirect = matDirect with { BaseColorFactor = new Vector4(0.95f, 0.15f, 0.15f, 1.0f) };
        using var directMesh = GltfMeshLoader.CreateProcedural(device, bindless, "DirectSlice0", vertices, indices, matDirect);
        using var indirectMesh = GltfMeshLoader.CreateProcedural(device, bindless, "IndirectSlice1", vertices, indices, matIndirect);

        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1.0f, 0.1f, 50f);
        // Camera 0 looks at x=-4 (left slice), Camera 1 looks at x=+4 (right slice).
        var camPos0 = new Vector3(-4f, 0f, 4f);
        var viewProj0 = Matrix4x4.CreateLookAt(camPos0, new Vector3(-4f, 0f, 0f), Vector3.UnitY) * proj;
        var camPos1 = new Vector3(4f, 0f, 4f);
        var viewProj1 = Matrix4x4.CreateLookAt(camPos1, new Vector3(4f, 0f, 0f), Vector3.UnitY) * proj;

        var templates = new[]
        {
            new MeshDrawTemplateGpu
            {
                VertexSrv = indirectMesh.VertexSrv.Index,
                IndexSrv = indirectMesh.IndexSrv.Index,
                MaterialSrv = indirectMesh.MaterialSrv.Index,
                FirstIndex = 0u,
                IndexCount = (uint)indices.Length,
                MaterialIndex = 0u,
            },
        };
        // Place indirect quad at x=+4, z=0: visible ONLY under Camera 1 (slice 1), offscreen under Camera 0 (slice 0).
        var indModel = Matrix4x4.CreateTranslation(4f, 0f, 0f);
        var instances = new[]
        {
            new IndirectInstanceGpu
            {
                Model = indModel,
                PrevModel = indModel,
                NormalMatrix = Matrix4x4.Identity,
                BoundsCenter = new Vector3(4f, 0f, 0f),
                BoundsRadius = 1.0f,
                MeshIndex = 0u,
                MaterialIndex = 0u,
                VerseMask = uint.MaxValue,
            },
        };

        var albFp = GetPlacedFootprint(PbrMeshPass.AlbedoMetallicFormat, w, h, out var albBytes);
        using var albRb = CreateReadback(device.Device, albBytes);

        var slot = frameRing.BeginFrame();
        var cam1Srv = pbrPass.UpdateFrameCamera(slot.Index, viewProj1, viewProj1, viewProj1, camPos1, Vector2.Zero, Vector2.Zero, passSlice: 1);

        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        // Slice 0: direct draw at x=-4
        pbrPass.Record(
            cmd, slot.Index, viewProj0, camPos0,
            [new PbrMeshPass.DrawItem(directMesh, Matrix4x4.CreateTranslation(-4f, 0f, 0f))],
            new Color4(0f, 0f, 0f, 1f),
            clearTargets: true);

        // Slice 1: indirect draw at x=+4 using slice 1 camera
        indirectPass.RecordCull(cmd, slot.Index, cam1Srv, instances, templates);
        pbrPass.RecordIndirect(cmd, slot.Index, indirectPass, 1, new Color4(0f, 0f, 0f, 1f), clearTargets: false);

        CopyTex2D(cmd, pbrPass.AlbedoMetallicTarget, albRb, albFp);
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        var alb = ReadRgba8Unorm(albRb, albFp, w, h);
        var center = (int)(h / 2 * w + w / 2);
        // Indirect red quad must appear at screen center via slice 1 camera (if slice 0 was used, x=+4 would be offscreen).
        Assert.True(alb[center].X > 0.7f && alb[center].Z < 0.3f, $"Expected red indirect quad via passSlice=1, got {alb[center]}");
    }

    [Fact]
    public void GtaoBlur_PreservesDepthDiscontinuityAcrossDistantObjects()
    {
        const uint w = 128;
        const uint h = 64;
        const float zNear = 0.25f;
        const float zFar = 500.0f;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);

        var compiler = new DxcShaderCompiler();
        var blurCs = compiler.LoadOrCompile(
            Path.Combine(PbrMeshPass.DefaultShaderDirectory, "GtaoBlur.cs.hlsl"),
            "main",
            DxcShaderCompiler.DefaultComputeProfile);
        using var blurPso = device.Device.CreateComputePipelineState(new ComputePipelineStateDescription
        {
            RootSignature = bindless.RootSignature,
            ComputeShader = blurCs.ToArray(),
        });

        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)w / h, zNear, zFar);
        var c100 = Vector4.Transform(new Vector4(0f, 0f, -100f, 1f), proj);
        var c180 = Vector4.Transform(new Vector4(0f, 0f, -180f, 1f), proj);
        var raw100 = c100.Z / c100.W;
        var raw180 = c180.Z / c180.W;

        var depthData = new float[w * h];
        var aoInData = new Half[w * h];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var left = x < w / 2;
                depthData[y * w + x] = left ? raw100 : raw180;
                aoInData[y * w + x] = (Half)(left ? 0.15f : 0.95f);
            }
        }

        using var depthTex = CreateUploadedTex2D(device, Format.R32_Float, w, h, MemoryMarshal.AsBytes(depthData.AsSpan()), 4);
        using var aoInTex = CreateUploadedTex2D(device, Format.R16_Float, w, h, MemoryMarshal.AsBytes(aoInData.AsSpan()), 2);
        using var aoOutRes = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R16_Float, w, h, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.UnorderedAccess);
        var aoOutTex = new D3D12TrackedResource(aoOutRes, ResourceStates.UnorderedAccess, "Test.GtaoBlurOut");

        var depthSrv = bindless.AllocateSrv(depthTex.Resource, new ShaderResourceViewDescription
        {
            Format = Format.R32_Float,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
        var aoInSrv = bindless.AllocateSrv(aoInTex.Resource, new ShaderResourceViewDescription
        {
            Format = Format.R16_Float,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
        var aoOutUav = bindless.AllocateUav(aoOutTex.Resource, null, new UnorderedAccessViewDescription
        {
            Format = Format.R16_Float,
            ViewDimension = UnorderedAccessViewDimension.Texture2D,
            Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
        });

        var outFp = GetPlacedFootprint(Format.R16_Float, w, h, out var outBytes);
        using var outRb = CreateReadback(device.Device, outBytes);

        try
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            bindless.Bind(cmd);
            cmd.SetComputeRootSignature(bindless.RootSignature);
            cmd.SetPipelineState(blurPso);

            var rc = new GtaoPass.GtaoBlurConstants
            {
                InputSrv = aoInSrv.Index,
                DepthSrv = depthSrv.Index,
                OutputUav = aoOutUav.Index,
                Width = w,
                Height = h,
                DirX = 1,
                DirY = 0,
                DepthSigma = 0.04f,
                ZNear = zNear,
                ZFar = zFar,
            };
            var rcHandle = GCHandle.Alloc(rc, GCHandleType.Pinned);
            try
            {
                cmd.SetComputeRoot32BitConstants(0, 12, rcHandle.AddrOfPinnedObject(), 0);
            }
            finally
            {
                rcHandle.Free();
            }
            cmd.Dispatch((w + 7u) / 8u, (h + 7u) / 8u, 1);

            CopyTex2D(cmd, aoOutTex, outRb, outFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

            var blurred = ReadR16f(outRb, outFp, w, h);
            var leftEdge = blurred[(int)(h / 2 * w + (w / 2 - 1))];
            var rightEdge = blurred[(int)(h / 2 * w + (w / 2))];
            Assert.True(leftEdge < 0.22f, $"Expected left side at 100m to stay dark across 100m/180m cliff, got {leftEdge}");
            Assert.True(rightEdge > 0.88f, $"Expected right side at 180m to stay bright across 100m/180m cliff, got {rightEdge}");
        }
        finally
        {
            bindless.Free(aoOutUav);
            bindless.Free(aoInSrv);
            bindless.Free(depthSrv);
        }
    }

    [Fact]
    public void Dxc_Compiles_AllModifiedS2aShaders()
    {
        var shaderDir = PbrMeshPass.DefaultShaderDirectory;
        var compiler = new DxcShaderCompiler();

        var targets = new (string File, string Entry, string Profile, string[]? Defines)[]
        {
            ("ClusterRaster.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("VfxPrimitive.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("PbrMesh.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("PbrMesh.vs.hlsl", "main", DxcShaderCompiler.DefaultVertexProfile, null),
            ("ShadowDepth.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("WaterSurface.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("WaterSurface.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, ["WATER_WRITE_VELOCITY=1"]),
            ("RestirDi.cs.hlsl", "InitialAndTemporal", DxcShaderCompiler.DefaultComputeProfile, null),
            ("RestirDi.cs.hlsl", "SpatialAndShade", DxcShaderCompiler.DefaultComputeProfile, null),
            ("TerrainSurface.vs.hlsl", "main", DxcShaderCompiler.DefaultVertexProfile, null),
            ("TerrainSurface.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("DecalPom.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("FlagCloth.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("TreeLeaves.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
            ("TreeLeaves.ps.hlsl", "DepthMaskMain", DxcShaderCompiler.DefaultPixelProfile, null),
            ("Gtao.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
            ("GtaoBlur.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
            ("BrdfLut.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, null),
            ("VerseSky.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile, null),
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

    private static D3D12TrackedResource CreateUploadedTex2D(
        FensalirDevice fensalirDevice,
        Format format,
        uint width,
        uint height,
        ReadOnlySpan<byte> bytes,
        int bytesPerPixel)
    {
        var device = fensalirDevice.Device;
        var tex = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(format, width, height, 1, 1, 1, 0, ResourceFlags.None),
            ResourceStates.CopyDest);
        var fp = GetPlacedFootprint(format, width, height, out var totalBytes);
        using var upload = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(totalBytes),
            ResourceStates.GenericRead);
        var mapped = upload.Map<byte>(0, (int)totalBytes);
        var srcRowBytes = (int)width * bytesPerPixel;
        for (var y = 0; y < height; y++)
        {
            bytes.Slice(y * srcRowBytes, srcRowBytes).CopyTo(mapped.Slice(y * (int)fp.Footprint.RowPitch, srcRowBytes));
        }
        upload.Unmap(0, null);

        using var alloc = device.CreateCommandAllocator(CommandListType.Direct);
        using var cmd = device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, alloc);
        cmd.CopyTextureRegion(new TextureCopyLocation(tex, 0), 0, 0, 0, new TextureCopyLocation(upload, fp), null);
        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(tex, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource));
        cmd.Close();
        fensalirDevice.DirectQueue.ExecuteCommandList(cmd);
        fensalirDevice.WaitForIdle();
        return new D3D12TrackedResource(tex, ResourceStates.NonPixelShaderResource, "Test.UploadedTex2D");
    }

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bytesPerPixel = format switch
        {
            Format.R16G16B16A16_Float => 8u,
            Format.R16_Float => 2u,
            _ => 4u,
        };
        var rowPitch = ((width * bytesPerPixel) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong size) =>
        device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(size), ResourceStates.CopyDest);

    private static void CopyTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource src,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint footprint)
    {
        src.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, footprint),
            0, 0, 0,
            new TextureCopyLocation(src.Resource, 0),
            null);
    }

    private static Vector4[] ReadRgba16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint w, uint h)
    {
        var result = new Vector4[w * h];
        var pitch = (int)fp.Footprint.RowPitch;
        var data = readback.Map<byte>(0, (int)(pitch * h));
        try
        {
            for (var y = 0; y < h; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(data.Slice(y * pitch, (int)w * 8));
                for (var x = 0; x < w; x++)
                {
                    result[y * (int)w + x] = new Vector4((float)row[x * 4], (float)row[x * 4 + 1], (float)row[x * 4 + 2], (float)row[x * 4 + 3]);
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static Vector2[] ReadRg16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint w, uint h)
    {
        var result = new Vector2[w * h];
        var pitch = (int)fp.Footprint.RowPitch;
        var data = readback.Map<byte>(0, (int)(pitch * h));
        try
        {
            for (var y = 0; y < h; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(data.Slice(y * pitch, (int)w * 4));
                for (var x = 0; x < w; x++)
                {
                    result[y * (int)w + x] = new Vector2((float)row[x * 2], (float)row[x * 2 + 1]);
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static float[] ReadR16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint w, uint h)
    {
        var result = new float[w * h];
        var pitch = (int)fp.Footprint.RowPitch;
        var data = readback.Map<byte>(0, (int)(pitch * h));
        try
        {
            for (var y = 0; y < h; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(data.Slice(y * pitch, (int)w * 2));
                for (var x = 0; x < w; x++)
                {
                    result[y * (int)w + x] = (float)row[x];
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static Vector4[] ReadRgba8Unorm(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint w, uint h)
    {
        var result = new Vector4[w * h];
        var pitch = (int)fp.Footprint.RowPitch;
        var data = readback.Map<byte>(0, (int)(pitch * h));
        try
        {
            for (var y = 0; y < h; y++)
            {
                var row = data.Slice(y * pitch, (int)w * 4);
                for (var x = 0; x < w; x++)
                {
                    result[y * (int)w + x] = new Vector4(
                        row[x * 4] / 255f,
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
}
