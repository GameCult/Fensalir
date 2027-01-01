using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut20ClothBrdfTests
{
    [Fact]
    public void PbrMaterialGpu_SizeIs80Bytes_AndPackClothSheenRoundTrips()
    {
        Assert.Equal(80, Marshal.SizeOf<PbrMaterialGpu>());

        var packed = PbrMaterialGpu.PackClothSheen(new Vector3(0.55f, 0.25f, 0.80f), 0.42f);
        var r = (packed & 0xffu) / 255f;
        var g = ((packed >> 8) & 0xffu) / 255f;
        var b = ((packed >> 16) & 0xffu) / 255f;
        var rough = ((packed >> 24) & 0xffu) / 255f;

        Assert.InRange(MathF.Abs(r - 0.55f), 0f, 1f / 255f);
        Assert.InRange(MathF.Abs(g - 0.25f), 0f, 1f / 255f);
        Assert.InRange(MathF.Abs(b - 0.80f), 0f, 1f / 255f);
        Assert.InRange(MathF.Abs(rough - 0.42f), 0f, 1f / 255f);

        // Roughness clamps to [0.07, 1.0].
        var clampedLow = (PbrMaterialGpu.PackClothSheen(Vector3.One, 0.0f) >> 24) / 255f;
        var clampedHigh = (PbrMaterialGpu.PackClothSheen(Vector3.One, 2.5f) >> 24) / 255f;
        Assert.InRange(clampedLow, 0.068f, 0.075f);
        Assert.Equal(1.0f, clampedHigh, precision: 3);
    }

    [Fact]
    public void BrdfCommon_AllAffectedShadersCompileWithAndWithoutFrostGlint_ZeroWarnings()
    {
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
        var compiler = new DxcShaderCompiler();

        var targets = new (string File, string Entry, string Profile)[]
        {
            ("PbrMesh.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile),
            ("FlagCloth.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile),
            ("TerrainSurface.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile),
            ("GroundCover.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile),
            ("RestirDi.cs.hlsl", "InitialAndTemporal", DxcShaderCompiler.DefaultComputeProfile),
            ("RestirDi.cs.hlsl", "SpatialAndShade", DxcShaderCompiler.DefaultComputeProfile),
            ("Gtao.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile),
        };

        foreach (var (file, entry, profile) in targets)
        {
            var path = Path.Combine(shaderDir, file);
            Assert.True(File.Exists(path), $"Missing shader: {path}");

            var src = File.ReadAllText(path);
            var defaultBin = compiler.CompileSource(src, path, entry, profile, shaderDir);
            Assert.True(defaultBin.Length > 0, $"Empty DXIL for {file}:{entry} (default)");

            var frostBin = compiler.CompileSource(
                src, path, entry, profile, shaderDir,
                defines: ["ENABLE_FROST_GLINT"]);
            Assert.True(frostBin.Length > 0, $"Empty DXIL for {file}:{entry} (ENABLE_FROST_GLINT)");
        }
    }

    [Fact]
    public void BrdfCommon_CharlieSheenSafetyAndMetalEnergyConservation_OnGpu()
    {
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
        var compiler = new DxcShaderCompiler();

        const string testHlsl = """
            #include "BrdfCommon.hlsl"

            struct TestRoot { uint OutUav; };
            ConstantBuffer<TestRoot> gRoot : register(b0);

            [numthreads(1, 1, 1)]
            void main()
            {
                RWStructuredBuffer<float> outBuf = ResourceDescriptorHeap[gRoot.OutUav];
                float maxE = 0.0f;
                float minE = 10.0f;
                float badCount = 0.0f;

                // 1. Verify E_sheen LUT bounds and zero NaN/Inf across grazing to normal incidence.
                for (uint ri = 0u; ri < 8u; ri++)
                {
                    float r = lerp(0.07f, 1.0f, ri / 7.0f);
                    for (uint vi = 0u; vi < 16u; vi++)
                    {
                        float ndv = (vi == 0u) ? 1e-4f : lerp(0.01f, 1.0f, vi / 15.0f);
                        float e = Brdf_SheenDirectionalAlbedo(ndv, r);
                        if (!isfinite(e)) badCount += 1.0f;
                        maxE = max(maxE, e);
                        minE = min(minE, e);
                    }
                }

                // 2. Verify zero NaN/Inf at v == -l and grazing nDotV = 1e-4.
                BrdfClothParams cloth;
                cloth.SheenColor = float3(0.7f, 0.7f, 0.7f);
                cloth.SheenRoughness = 0.07f;
                cloth.WrapSubsurface = 0.35f;

                float3 n = float3(0.0f, 1.0f, 0.0f);
                float3 vOpp = float3(1.0f, 0.0001f, 0.0f);
                vOpp = normalize(vOpp);
                float3 lOpp = -vOpp;
                float3 dOpp = Brdf_EvalDirectCloth(n, vOpp, lOpp, float3(10, 10, 10), float3(0.2, 0.3, 0.7), 0.0f, 0.4f, float3(0.04, 0.04, 0.04), cloth);
                if (!all(isfinite(dOpp))) badCount += 100.0f;

                // Verify x == 1.0f in Brdf_CharlieLambdaSoft (no pow(0, 8) NaN).
                float lamAtOne = Brdf_CharlieLambdaSoft(1.0f, 0.07f * 0.07f);
                if (!isfinite(lamAtOne)) badCount += 1000.0f;

                // 3. Verify metallic = 1.0 matches pure GGX conductor (zero sheen, zero eScale).
                float3 v = normalize(float3(0.3f, 0.6f, 0.7f));
                float3 l = normalize(float3(-0.4f, 0.8f, 0.2f));
                float3 h = normalize(v + l);
                float ndl = saturate(dot(n, l));
                float ndv = max(dot(n, v), 1e-4f);
                float ndh = saturate(dot(n, h));
                float vdh = saturate(dot(v, h));
                float3 f0Gold = float3(1.0f, 0.78f, 0.34f);
                float rough = 0.28f;
                float3 rad = float3(5.0f, 4.8f, 4.5f);

                float3 metalCloth = Brdf_EvalDirectCloth(n, v, l, rad, f0Gold, 1.0f, rough, f0Gold, cloth);
                float dG = DistributionGgx(ndh, rough);
                float gG = GeometrySmith(ndv, ndl, rough);
                float3 fG = FresnelSchlick(vdh, f0Gold);
                float3 pureGgx = ((dG * gG * fG) / max(4.0f * ndv * ndl, 1e-4f)) * rad * ndl;
                float directMetalDiff = length(metalCloth - pureGgx);

                float3 iblCloth = Brdf_EvalIblCloth(
                    float3(0.5, 0.5, 0.5), float3(1.2, 1.1, 1.0), float3(9.0, 9.0, 9.0),
                    float2(0.85, 0.05), f0Gold, 1.0f, rough, f0Gold, ndv, 0.9f, 0.8f, cloth);
                float3 fIbl = FresnelSchlickRoughness(ndv, f0Gold, rough);
                float3 pureMetalIbl = float3(1.2, 1.1, 1.0) * (fIbl * 0.85 + 0.05) * 0.8f;
                float iblMetalDiff = length(iblCloth - pureMetalIbl);

                outBuf[0] = minE;
                outBuf[1] = maxE;
                outBuf[2] = badCount;
                outBuf[3] = directMetalDiff;
                outBuf[4] = iblMetalDiff;
            }
            """;

        var cs = compiler.CompileSource(testHlsl, "Cut20BrdfTest.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile, shaderDir);

        using var device = FensalirDevice.CreateHeadless(16, 16, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pso = device.Device.CreateComputePipelineState(new ComputePipelineStateDescription
        {
            RootSignature = bindless.RootSignature,
            ComputeShader = cs.ToArray(),
        });

        const int count = 5;
        var byteSize = (ulong)(count * sizeof(float));
        using var outBuf = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Buffer(byteSize, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.Common);
        using var readback = device.Device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(byteSize),
            ResourceStates.CopyDest);

        var uav = bindless.AllocateUav(outBuf, null, new UnorderedAccessViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = UnorderedAccessViewDimension.Buffer,
            Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = count, StructureByteStride = sizeof(float) },
        });

        var slot = frameRing.BeginFrame();
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
        {
            cmd.SetDescriptorHeaps(2, [bindless.ResourceHeap, bindless.SamplerHeap]);
            cmd.SetComputeRootSignature(bindless.RootSignature);
            cmd.SetPipelineState(pso);
            cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(outBuf, ResourceStates.Common, ResourceStates.UnorderedAccess));
            cmd.SetComputeRoot32BitConstant(0, uav.Index, 0);
            cmd.Dispatch(1, 1, 1);
            cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(outBuf, ResourceStates.UnorderedAccess, ResourceStates.CopySource));
            cmd.CopyBufferRegion(readback, 0, outBuf, 0, byteSize);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();
        bindless.Free(uav);

        var results = new float[count];
        var mapped = readback.Map<float>(0, count);
        mapped.CopyTo(results);
        readback.Unmap(0, new Vortice.Direct3D12.Range(0, 0));

        float minE = results[0], maxE = results[1], badCount = results[2], directDiff = results[3], iblDiff = results[4];

        var errors = device.DrainValidationErrors();
        Assert.Empty(errors);
        Assert.Equal(0f, badCount);
        Assert.True(minE >= 0f && maxE <= 0.50f, $"E_sheen out of bounds: [{minE}, {maxE}]");
        Assert.True(directDiff < 1e-5f, $"Metallic direct cloth diverged from pure GGX: {directDiff}");
        Assert.True(iblDiff < 1e-5f, $"Metallic IBL cloth diverged from pure GGX: {iblDiff}");
    }

    [Fact]
    public void SkyVisibilityPass_BuildOccluderHeightGrid_ExcludesClothAndRasterizesVerticalEdgeAsLine()
    {
        // Build an asset with:
        // - mat 0: flat ground floor covering [-10, 10] x [-10, 10] at Y = 0
        // - mat 1 (excluded cloth): high horizontal canopy at Y = 8m over [2, 6] x [2, 6]
        // - mat 2 (included thin vertical diagonal wall): from (-6, 0, -6) to (0, 6, 0)
        var verts = new List<PbrVertex>
        {
            // floor (mat 0)
            new() { Position = new(-10, 0, -10), Normal = Vector3.UnitY },
            new() { Position = new( 10, 0, -10), Normal = Vector3.UnitY },
            new() { Position = new( 10, 0,  10), Normal = Vector3.UnitY },
            new() { Position = new(-10, 0,  10), Normal = Vector3.UnitY },
            // excluded canopy (mat 1)
            new() { Position = new(2, 8, 2), Normal = Vector3.UnitY },
            new() { Position = new(6, 8, 2), Normal = Vector3.UnitY },
            new() { Position = new(6, 8, 6), Normal = Vector3.UnitY },
            new() { Position = new(2, 8, 6), Normal = Vector3.UnitY },
            // diagonal thin vertical wall (mat 2): zero XZ area
            new() { Position = new(-6, 0, -6), Normal = Vector3.UnitX },
            new() { Position = new( 0, 0,  0), Normal = Vector3.UnitX },
            new() { Position = new(-3, 6, -3), Normal = Vector3.UnitX },
        };
        var indices = new List<uint>
        {
            0, 1, 2, 0, 2, 3,
            4, 5, 6, 4, 6, 7,
            8, 9, 10,
        };
        var mats = new List<PbrMaterialGpu>
        {
            new() { MaterialFlags = 0u },
            new() { MaterialFlags = (uint)PbrMaterialFlags.Cloth },
            new() { MaterialFlags = 0u },
        };
        var subs = new List<PbrSubMesh>
        {
            new(0, 6, 0, Matrix4x4.Identity),
            new(6, 6, 1, Matrix4x4.Identity),
            new(12, 3, 2, Matrix4x4.Identity),
        };
        var asset = new DecodedGltfAsset("test", verts, indices, mats, subs, [], new(-10, 0, -10), new(10, 8, 10));

        const uint res = 64;
        var grid = SkyVisibilityPass.BuildOccluderHeightGrid(
            asset, res, out var minXZ, out var sizeXZ,
            excludeMaterial: m => (asset.Materials[(int)m].MaterialFlags & (uint)PbrMaterialFlags.Cloth) != 0u);

        float Sample(float wx, float wz)
        {
            var ix = Math.Clamp((int)((wx - minXZ.X) / sizeXZ.X * res), 0, (int)res - 1);
            var iz = Math.Clamp((int)((wz - minXZ.Y) / sizeXZ.Y * res), 0, (int)res - 1);
            return grid[iz * (int)res + ix];
        }

        // Excluded cloth canopy at (4, 4) must NOT raise the height grid.
        Assert.Equal(0f, Sample(4f, 4f));

        // Vertical diagonal wall MUST occlude along its diagonal midpoint (-3, -3),
        // and MUST NOT flood the off-diagonal corner (-5.5, -0.5) of its XZ AABB.
        Assert.True(Sample(-3f, -3f) >= 5.9f, $"Expected vertical wall line cell to be raised, got {Sample(-3f, -3f)}");
        Assert.Equal(0f, Sample(-5.5f, -0.5f));
    }

    [Fact]
    public void GltfMeshLoader_ParsesKhrMaterialsSheen_AndSponzaPredicateMatchesExactClothSet()
    {
        // 1. Real KHR_materials_sheen glTF round-trip.
        var tempDir = Path.Combine(Path.GetTempPath(), $"fensalir_sheen_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Minimal single triangle (36 bytes pos + 6 bytes uint16 indices = 42 bytes -> pad to 44).
            var bin = new byte[44];
            var verts = new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 };
            Buffer.BlockCopy(verts, 0, bin, 0, 36);
            var idx = new ushort[] { 0, 1, 2 };
            Buffer.BlockCopy(idx, 0, bin, 36, 6);
            var binB64 = Convert.ToBase64String(bin);

            var gltfJson = $$"""
                {
                  "asset": { "version": "2.0" },
                  "extensionsUsed": ["KHR_materials_sheen"],
                  "scene": 0,
                  "scenes": [{ "nodes": [0] }],
                  "nodes": [{ "mesh": 0 }],
                  "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1, "material": 0 }] }],
                  "materials": [{
                    "name": "VelvetSheen",
                    "pbrMetallicRoughness": { "baseColorFactor": [0.1, 0.2, 0.8, 1.0], "metallicFactor": 0.0, "roughnessFactor": 0.85 },
                    "extensions": {
                      "KHR_materials_sheen": {
                        "sheenColorFactor": [0.8, 0.6, 0.4],
                        "sheenRoughnessFactor": 0.35
                      }
                    }
                  }],
                  "buffers": [{ "uri": "data:application/octet-stream;base64,{{binB64}}", "byteLength": 44 }],
                  "bufferViews": [
                    { "buffer": 0, "byteOffset": 0, "byteLength": 36 },
                    { "buffer": 0, "byteOffset": 36, "byteLength": 6 }
                  ],
                  "accessors": [
                    { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0,0,0], "max": [1,1,0] },
                    { "bufferView": 1, "componentType": 5123, "count": 3, "type": "SCALAR" }
                  ]
                }
                """;
            var gltfPath = Path.Combine(tempDir, "sheen.gltf");
            File.WriteAllText(gltfPath, gltfJson, new UTF8Encoding(false));

            var asset = GltfMeshLoader.DecodeFromFile(gltfPath);
            Assert.Single(asset.Materials);
            var m = asset.Materials[0];
            Assert.True((m.MaterialFlags & (uint)PbrMaterialFlags.Cloth) != 0u, "Expected KHR_materials_sheen to set Cloth flag.");
            var sr = ((m.SheenColorRoughnessPacked >> 24) & 0xffu) / 255f;
            var scR = (m.SheenColorRoughnessPacked & 0xffu) / 255f;
            Assert.InRange(MathF.Abs(scR - 0.8f), 0f, 1f / 255f);
            Assert.InRange(MathF.Abs(sr - 0.35f), 0f, 1f / 255f);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }

        // 2. Sponza cloth predicate check (exact set {14..19} when Sponza.gltf is present).
        const string sponzaPath = @"F:\Temp\sponza\Models\Sponza\glTF\Sponza.gltf";
        if (!File.Exists(sponzaPath))
        {
            return;
        }

        var sponza = GltfMeshLoader.DecodeFromFile(sponzaPath, static (in GltfMaterialInfo info, ref PbrMaterialGpu mat) =>
        {
            if (info.AlphaMode == 0u && info.MetallicHighFraction is > 0.01f and < 0.25f && info.RoughnessMean > 0.55f)
            {
                mat.MaterialFlags |= (uint)PbrMaterialFlags.Cloth;
            }
        });

        var clothIndices = new List<int>();
        for (var i = 0; i < sponza.Materials.Count; i++)
        {
            if ((sponza.Materials[i].MaterialFlags & (uint)PbrMaterialFlags.Cloth) != 0u)
            {
                clothIndices.Add(i);
            }
        }

        Assert.Equal([14, 15, 16, 17, 18, 19], clothIndices);
    }
}
