using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Fensalir.D3D12.Patina;
using StbImageSharp;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Xunit.Abstractions;

namespace Fensalir.Tests;

public sealed class CutP2cPatinaParityTests
{
    private const string ScratchIrDir =
        @"C:\Users\Meta\.gemini\antigravity\brain\bce32449-bd3d-45f4-b329-9c277c652fb6\scratch\patina-ir";

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaOrganicMath_RocksPlaceAndBuildTable_MatchesPythonReference()
    {
        // 1. terrain_02_scree_rubble n0 rocks (seed=0, node.seed=301).
        var seed02 = PatinaOrganicMath.HashSeed(0u, 301u);
        var layers02 = PatinaOrganicMath.RocksPlace(seed02, 0.044, 0.0022, 0.42, 0.96, 0.65);
        var table02 = PatinaOrganicMath.RocksBuildTable(layers02);

        Assert.Equal(18, layers02.Count);
        Assert.Equal(18, PatinaOrganicMath.RocksLayerCount(0.044, 0.0022));
        Assert.Equal(12, layers02[0].N);
        Assert.Equal(234, layers02[^1].N);
        Assert.Equal(329_409, table02.Length);
        Assert.Equal(5_270_544L, (long)table02.Length * 16L);
        Assert.Equal(12.0f, table02[0].X);
        Assert.Equal(0.0f, table02[0].Y);
        Assert.InRange(Math.Abs(table02[0].Z - 0.044f), 0.0f, 1e-6f);
        Assert.InRange(Math.Abs(table02[18].X - 0.04398631f), 0.0f, 1e-5f);

        // Determinism check.
        var table02B = PatinaOrganicMath.RocksBuildTable(
            PatinaOrganicMath.RocksPlace(seed02, 0.044, 0.0022, 0.42, 0.96, 0.65));
        Assert.Equal(table02, table02B);

        // 2. terrain_01_alpine_turf n47 rocks (seed=0, node.seed=233).
        var seed01 = PatinaOrganicMath.HashSeed(0u, 233u);
        var layers01 = PatinaOrganicMath.RocksPlace(seed01, 0.014, 0.002, 0.18, 0.55, 0.75);
        var table01 = PatinaOrganicMath.RocksBuildTable(layers01);

        Assert.Equal(13, layers01.Count);
        Assert.Equal(13, PatinaOrganicMath.RocksLayerCount(0.014, 0.002));
        Assert.Equal(39, layers01[0].N);
        Assert.Equal(243, layers01[^1].N);
        Assert.Equal(350_266, table01.Length);
        Assert.Equal(5_604_256L, (long)table01.Length * 16L);
        Assert.Equal(39.0f, table01[0].X);
        Assert.InRange(Math.Abs(table01[0].Z - 0.014f), 0.0f, 1e-6f);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaOrganicMath_PlantsGrowAndBuildTable_MatchesPythonReference_AllHabits()
    {
        // terrain_01_alpine_turf 4 plants nodes @512 (total 77,360,288 bytes = ~77.36 MB).
        var n28 = PatinaOrganicMath.PlantsGrow(
            PatinaOrganicMath.HashSeed(0u, 210u), "litter", 4200, 0.01584, 0.4, 1.0, 0.0010199999999999999,
            0.88, 0.35, 1.0, 1.0, 270.0, 0.0);
        Assert.Equal(4200, n28.Done);
        Assert.Equal(63_000, n28.Parts.Length / PatinaOrganicMath.PlantsCols);
        Assert.InRange(Math.Abs(n28.Parts[0] - 0.13281904f), 0.0f, 1e-5f);
        Assert.InRange(Math.Abs(n28.Parts[1] - 0.117775016f), 0.0f, 1e-5f);
        Assert.Equal(1.0f, n28.Parts[7]);
        var t28 = PatinaOrganicMath.PlantsBuildTable(n28.Parts, 0.0010199999999999999, 1.0 / 512.0);
        Assert.Equal((256, 32_768, 171_659, 549_659), (t28.Cells, t28.First, t28.Start, t28.Table.Length));
        Assert.Equal(8_794_544L, (long)t28.Table.Length * 16L);

        var n29 = PatinaOrganicMath.PlantsGrow(
            PatinaOrganicMath.HashSeed(0u, 211u), "grass", 4500, 0.022, 0.45, 1.0, 0.0012,
            0.38, 0.05, 1.0, 0.45, 227.0, 0.3375);
        Assert.Equal(4500, n29.Done);
        Assert.Equal(210_167, n29.Parts.Length / PatinaOrganicMath.PlantsCols);
        Assert.InRange(Math.Abs(n29.Parts[0] - 0.38112989f), 0.0f, 1e-5f);
        var t29 = PatinaOrganicMath.PlantsBuildTable(n29.Parts, 0.0012, 1.0 / 512.0);
        Assert.Equal((256, 32_768, 450_122, 1_711_124), (t29.Cells, t29.First, t29.Start, t29.Table.Length));
        Assert.Equal(27_377_984L, (long)t29.Table.Length * 16L);

        var n30 = PatinaOrganicMath.PlantsGrow(
            PatinaOrganicMath.HashSeed(0u, 212u), "grass", 4500, 0.022, 0.4, 1.0, 0.0012,
            0.32, 0.22, 1.0, 0.32, 52.0, 0.45);
        Assert.Equal(4500, n30.Done);
        Assert.Equal(176_040, n30.Parts.Length / PatinaOrganicMath.PlantsCols);
        var t30 = PatinaOrganicMath.PlantsBuildTable(n30.Parts, 0.0012, 1.0 / 512.0);
        Assert.Equal((256, 32_768, 364_820, 1_421_060), (t30.Cells, t30.First, t30.Start, t30.Table.Length));
        Assert.Equal(22_736_960L, (long)t30.Table.Length * 16L);

        var n36 = PatinaOrganicMath.PlantsGrow(
            PatinaOrganicMath.HashSeed(0u, 213u), "grass", 4200, 0.025959999999999997, 0.4, 1.0, 0.0012,
            0.25, 0.22, 1.0, 0.22, 72.0, 0.45);
        Assert.Equal(4200, n36.Done);
        Assert.Equal(137_174, n36.Parts.Length / PatinaOrganicMath.PlantsCols);
        var t36 = PatinaOrganicMath.PlantsBuildTable(n36.Parts, 0.0012, 1.0 / 512.0);
        Assert.Equal((256, 32_768, 330_131, 1_153_175), (t36.Cells, t36.First, t36.Start, t36.Table.Length));
        Assert.Equal(18_450_800L, (long)t36.Table.Length * 16L);

        long total512Bytes = (long)(t28.Table.Length + t29.Table.Length + t30.Table.Length + t36.Table.Length) * 16L;
        Assert.Equal(77_360_288L, total512Bytes);

        // Also check @1024 layout for n28.
        var t28At1024 = PatinaOrganicMath.PlantsBuildTable(n28.Parts, 0.0010199999999999999, 1.0 / 1024.0);
        Assert.Equal((256, 32_768, 149_438, 527_438), (t28At1024.Cells, t28At1024.First, t28At1024.Start, t28At1024.Table.Length));

        // Check creeper & rosette habits vs Python reference.
        var s777 = PatinaOrganicMath.HashSeed(0u, 777u);
        var creeper = PatinaOrganicMath.PlantsGrow(s777, "creeper", 80, 0.08, 0.4, 1.0, 0.004, 0.6, 0.35, 0.9, 0.25, 270.0, 0.2);
        Assert.Equal(80, creeper.Done);
        Assert.Equal(26_195, creeper.Parts.Length / PatinaOrganicMath.PlantsCols);
        Assert.InRange(Math.Abs(creeper.Parts[0] - 0.13598609f), 0.0f, 1e-5f);
        var tCreeper = PatinaOrganicMath.PlantsBuildTable(creeper.Parts, 0.004, 1.0 / 512.0);
        Assert.Equal((166, 13_778, 36_090, 193_260), (tCreeper.Cells, tCreeper.First, tCreeper.Start, tCreeper.Table.Length));

        var rosette = PatinaOrganicMath.PlantsGrow(s777, "rosette", 60, 0.08, 0.4, 1.0, 0.004, 0.6, 0.35, 0.9, 0.25, 270.0, 0.2);
        Assert.Equal(60, rosette.Done);
        Assert.Equal(714, rosette.Parts.Length / PatinaOrganicMath.PlantsCols);
        Assert.InRange(Math.Abs(rosette.Parts[0] - 0.13809967f), 0.0f, 1e-5f);
        var tRosette = PatinaOrganicMath.PlantsBuildTable(rosette.Parts, 0.004, 1.0 / 512.0);
        Assert.Equal((166, 13_778, 17_706, 21_990), (tRosette.Cells, tRosette.First, tRosette.Start, tRosette.Table.Length));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaOrganicMath_ColoniesHelpers_MatchPythonReference()
    {
        // building_07_slate_roof_lauzes n42 colonies: size=0.018, levels=3, grain=0.016, stretch=1, direction='x'.
        var n0 = PatinaOrganicMath.ColoniesBaseCells(0.018f * 1024f, 1024);
        var nb = PatinaOrganicMath.ColoniesNoiseCells(0.018f * 1024f, 1024);
        var ng = PatinaOrganicMath.ColoniesGrainCells(0.016f * 1024f, 1024);
        var centreRows = PatinaOrganicMath.ColoniesCentreRows(n0, 3, 1, 0);
        var table = PatinaOrganicMath.ColoniesCentreTable();

        Assert.Equal(23, n0);
        Assert.Equal(56, nb);
        Assert.Equal(62, ng);
        Assert.Equal((92, 161), centreRows);
        Assert.Equal(448, table.Length);
        Assert.Equal(1792, table.Length * 4);
        Assert.InRange(Math.Abs(table[0] - (float)(-Math.Log(1.0 - 0.5 / 256.0))), 0.0f, 1e-6f);
        Assert.InRange(Math.Abs(table[255] - (float)(-Math.Log(1.0 - 255.5 / 256.0))), 0.0f, 1e-5f);

        var (keep035, t0035) = PatinaOrganicMath.ColoniesAmountTerms(0.35f);
        Assert.InRange(Math.Abs(keep035 - 0.7f), 0.0f, 1e-6f);
        Assert.InRange(Math.Abs(t0035 - 0.35f), 0.0f, 1e-6f);

        var (keep080, t0080) = PatinaOrganicMath.ColoniesAmountTerms(0.8f);
        Assert.Equal(1.0f, keep080);
        Assert.InRange(Math.Abs(t0080 - 0.35f * (1.0f - 0.9f * 0.6f)), 0.0f, 1e-6f);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaOrganicAndPixel_UnsupportedColoniesSplitMode_AndMutatedOwnHash_ThrowNotSupported()
    {
        var splitCoverNode = new PatinaIrNode(
            "n0", "colonies", 3,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["cover"] = 0.4,
                ["porosity"] = 0.0,
                ["form"] = "patch",
            },
            new Dictionary<string, PatinaNodeRef>(StringComparer.Ordinal));
        Assert.Throws<NotSupportedException>(() => PatinaMaterialEvaluator.ValidateColoniesSupported(splitCoverNode));

        var splitPorosityNode = splitCoverNode with
        {
            Params = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["cover"] = 0.0,
                ["porosity"] = 0.2,
                ["form"] = "patch",
            },
        };
        Assert.Throws<NotSupportedException>(() => PatinaMaterialEvaluator.ValidateColoniesSupported(splitPorosityNode));

        var splitCushionNode = splitCoverNode with
        {
            Params = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["cover"] = 0.0,
                ["porosity"] = 0.0,
                ["form"] = "cushion",
            },
        };
        Assert.Throws<NotSupportedException>(() => PatinaMaterialEvaluator.ValidateColoniesSupported(splitCushionNode));

        const string mutatedClayIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 0,
              "wrap": true,
              "own": {
                "own_clay_tiles_93b1117cbfc8": {
                  "inputs": {},
                  "outputs": { "height": "Gray", "id": "Id", "lap": "Gray", "flute": "Gray", "seam": "Gray", "tone": "Gray" },
                  "wgsl": "// mutated wgsl"
                }
              },
              "nodes": [
                { "id": "n0", "type": "own_clay_tiles_93b1117cbfc8", "version": 1, "params": { "numbers": [100.0, 0.0, 10.0, 8.0], "seed": 0 }, "inputs": {} }
              ],
              "outputs": { "height": "n0.height" }
            }
            """;
        var mutatedGraph = PatinaGraph.LoadIrJson(mutatedClayIr);
        var mutatedPlan = PatinaGraphPlanner.BuildPlan(mutatedGraph, 64);
        Assert.Throws<NotSupportedException>(() =>
            PatinaMaterialEvaluator.ValidateOwnWgslHash(mutatedGraph, mutatedPlan.Steps[0].Node, PatinaMaterialEvaluator.OwnClayTilesSha256));

        var shortNumbersNode = new PatinaIrNode(
            "n0", PatinaMaterialEvaluator.OwnClayTilesType, 1,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["numbers"] = new object?[] { 100.0, 0.0, 10.0 },
                ["seed"] = 0,
            },
            new Dictionary<string, PatinaNodeRef>(StringComparer.Ordinal));
        Assert.Throws<PatinaIrException>(() => PatinaMaterialEvaluator.GetOwnNumbers(shortNumbersNode, 4));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void Dxc_Compiles_AllCutP2cPatinaShaders_Sm66_ZeroWarnings()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders", "Patina");
        Assert.True(Directory.Exists(shaderDir), $"Patina shader directory not found at '{shaderDir}'.");

        // Shared helper headers must exist as *.hlsl (not *.hlsli).
        Assert.True(File.Exists(Path.Combine(shaderDir, "PatinaGrain.hlsl")));
        Assert.True(File.Exists(Path.Combine(shaderDir, "PatinaPixelLib.hlsl")));

        var expectedEntries = new (string FileName, string[] EntryPoints)[]
        {
            ("PatinaRocks.cs.hlsl", ["main"]),
            ("PatinaColonies.cs.hlsl", ["Centres", "Field", "PatchEdge"]),
            ("PatinaPlants.cs.hlsl", ["main"]),
            ("PatinaOwnClayTiles.cs.hlsl", ["main"]),
            ("PatinaOwnSlateLauzes.cs.hlsl", ["main"]),
        };

        var compiler = new DxcShaderCompiler();
        var compiledEntryPoints = 0;
        foreach (var (fileName, entryPoints) in expectedEntries)
        {
            var fullPath = Path.Combine(shaderDir, fileName);
            Assert.True(File.Exists(fullPath), $"Missing Cut P2c shader '{fullPath}'.");
            var source = File.ReadAllText(fullPath);
            foreach (var entry in entryPoints)
            {
                var dxil = compiler.CompileSource(source, fullPath, entry, DxcShaderCompiler.DefaultComputeProfile, shaderDir);
                Assert.True(dxil.Length > 0, $"Empty DXIL for {fileName}:{entry}.");
                compiledEntryPoints++;
            }
        }
        Assert.Equal(7, compiledEntryPoints);
    }
}

[Collection("D3D12Gpu")]
public sealed class CutP2cPatinaGpuParityTests
{
    private const string ScratchIrDir =
        @"C:\Users\Meta\.gemini\antigravity\brain\bce32449-bd3d-45f4-b329-9c277c652fb6\scratch\patina-ir";

    private const string ExportRootDir = @"F:\Temp\patina-export";

    private readonly ITestOutputHelper output;

    public CutP2cPatinaGpuParityTests(ITestOutputHelper output) => this.output = output;

    [Fact]
    [Trait("Category", "Gpu")]
    public void Evaluate_All4CutP2cRecipes_1024_OpenGl_Parity_CacheReuse_AndNegativeChecks_ZeroGbvErrors()
    {
        const int compareRes = 1024;
        string[] recipes =
        [
            "building_06_clay_roof_tiles",
            "building_07_slate_roof_lauzes",
            "terrain_01_alpine_turf",
            "terrain_02_scree_rubble",
        ];

        using var device = FensalirDevice.CreateHeadless(2048u, 2048u, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);

        Assert.Equal(0, bindless.LiveResourceCount);

        using (var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount))
        {
            foreach (var recipe in recipes)
            {
                var irPath = Path.Combine(ScratchIrDir, $"{recipe}.ir.json");
                if (!File.Exists(irPath))
                {
                    continue;
                }

                // patina-export uses supersample: 2 (2048 -> 1024); evaluate terrain_01_alpine_turf at 2048 and read back mip-1 (1024).
                var isSupersampled = recipe == "terrain_01_alpine_turf";
                var evalRes = isSupersampled ? 2048 : compareRes;
                var readbackMip = isSupersampled ? 1u : 0u;

                IReadOnlyList<PatinaParamBinding>? bindings = isSupersampled
                    ? [new PatinaParamBinding("top_roughness", "n343.value", 0.0f, 1.0f)]
                    : null;

                var graph = PatinaGraph.LoadIrFile(irPath, bindings, PatinaNormalConvention.OpenGl);
                using var instance = evaluator.CreateInstance(graph, evalRes, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true);

                var slot = frameRing.BeginFrame();
                evaluator.BeginFrame(slot.Index);
                PatinaEvalStats stats;
                using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
                {
                    stats = evaluator.Evaluate(cmd, slot.Index, instance);
                    cmd.Close();
                    device.DirectQueue.ExecuteCommandList(cmd);
                }
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();

                Assert.True(stats.ExecutedSteps > 0);

                var albedo = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)compareRes, (uint)compareRes, readbackMip);
                var normal = ReadbackTextureRgba8(device, frameRing, instance.Outputs.NormalChannel.Resource, Format.R8G8B8A8_UNorm, (uint)compareRes, (uint)compareRes, readbackMip);
                var normalLast = ReadbackTextureRgba8(device, frameRing, instance.Outputs.NormalChannel.Resource, Format.R8G8B8A8_UNorm, 1u, 1u, instance.Outputs.MipCount - 1u);
                var mr = ReadbackTextureRgba8(device, frameRing, instance.Outputs.MetallicRoughnessChannel.Resource, Format.R8G8B8A8_UNorm, (uint)compareRes, (uint)compareRes, readbackMip);
                var occ = ReadbackTextureR8(device, frameRing, instance.Outputs.OcclusionChannel.Resource, (uint)compareRes, (uint)compareRes, readbackMip);
                var height = ReadbackTextureR16(device, frameRing, instance.Outputs.HeightChannel.Resource, (uint)compareRes, (uint)compareRes, readbackMip);

                AssertHasVariance(albedo, 4, 0, $"{recipe}.Albedo");
                AssertHasVariance(normal, 4, 0, $"{recipe}.Normal");
                AssertHasVariance(mr, 4, 1, $"{recipe}.Roughness");
                AssertHasVariance(occ, 1, 0, $"{recipe}.Occlusion");
                AssertHasVariance(height, $"{recipe}.Height");

                // ORM.R must match Occlusion within 1 LSB.
                for (var i = 0; i < compareRes * compareRes; i++)
                {
                    Assert.InRange(Math.Abs(mr[i * 4 + 0] - occ[i]), 0, 1);
                }

                // Unit-length normal on final mip N-1 (1x1) + OpenGL tangent handedness vs Height gradient.
                var lastNx = normalLast[0] / 255.0f * 2.0f - 1.0f;
                var lastNy = normalLast[1] / 255.0f * 2.0f - 1.0f;
                var lastNz = normalLast[2] / 255.0f * 2.0f - 1.0f;
                var lastLen = MathF.Sqrt(lastNx * lastNx + lastNy * lastNy + lastNz * lastNz);
                Assert.InRange(lastLen, 0.95f, 1.05f);

                var (corrGlX, corrGlY) = MeasureOpenGlNormalHandedness(normal, height, compareRes);
                Assert.True(corrGlX > 0.65f, $"{recipe}: OpenGL tangent normal X vs -dH/dx corr={corrGlX:F4}");
                Assert.True(corrGlY > 0.65f, $"{recipe}: OpenGL tangent normal Y vs +dH/dy corr={corrGlY:F4}");

                var (seamXAlb, seamYAlb, intDxAlb, intDyAlb) = MeasurePeriodicSeamAndInteriorRgba8(albedo, compareRes);
                var (seamXH, seamYH, intDxH, intDyH) = MeasurePeriodicSeamAndInteriorU16(height, compareRes);
                var gpuAlbRatioX = seamXAlb / MathF.Max(intDxAlb, 1e-6f);
                var gpuAlbRatioY = seamYAlb / MathF.Max(intDyAlb, 1e-6f);
                var gpuHRatioX = seamXH / MathF.Max(intDxH, 1e-6f);
                var gpuHRatioY = seamYH / MathF.Max(intDyH, 1e-6f);

                var exportDir = Path.Combine(ExportRootDir, recipe);
                if (Directory.Exists(exportDir))
                {
                    var albRef = LoadPngRgba8(Path.Combine(exportDir, $"{recipe}_albedo.png"), compareRes, compareRes);
                    var nrmRef = LoadPngRgba8(Path.Combine(exportDir, $"{recipe}_normal.png"), compareRes, compareRes);
                    var rghRef = LoadPngRgba8(Path.Combine(exportDir, $"{recipe}_roughness.png"), compareRes, compareRes);
                    var metRef = LoadPngRgba8(Path.Combine(exportDir, $"{recipe}_metallic.png"), compareRes, compareRes);
                    var occRef = LoadPngRgba8(Path.Combine(exportDir, $"{recipe}_ao.png"), compareRes, compareRes);
                    var hgtRef = LoadPngRgba8(Path.Combine(exportDir, $"{recipe}_height.png"), compareRes, compareRes);

                    // Compare GPU periodic seam ratio against reference PNG's own seam ratio (handles tiled-course roof butt laps).
                    var (refSeamXAlb, refSeamYAlb, refIntDxAlb, refIntDyAlb) = MeasurePeriodicSeamAndInteriorRgba8(albRef, compareRes);
                    var (refSeamXH, refSeamYH, refIntDxH, refIntDyH) = MeasurePeriodicSeamAndInteriorPngR(hgtRef, compareRes);
                    var refAlbRatioX = refSeamXAlb / MathF.Max(refIntDxAlb, 1e-6f);
                    var refAlbRatioY = refSeamYAlb / MathF.Max(refIntDyAlb, 1e-6f);
                    var refHRatioX = refSeamXH / MathF.Max(refIntDxH, 1e-6f);
                    var refHRatioY = refSeamYH / MathF.Max(refIntDyH, 1e-6f);

                    Assert.True(gpuAlbRatioX <= MathF.Max(1.8f, refAlbRatioX * 1.25f), $"{recipe} Albedo X seam ratio: gpu={gpuAlbRatioX:F2} vs ref={refAlbRatioX:F2}");
                    Assert.True(gpuAlbRatioY <= MathF.Max(1.8f, refAlbRatioY * 1.25f), $"{recipe} Albedo Y seam ratio: gpu={gpuAlbRatioY:F2} vs ref={refAlbRatioY:F2}");
                    Assert.True(gpuHRatioX <= MathF.Max(1.8f, refHRatioX * 1.25f), $"{recipe} Height X seam ratio: gpu={gpuHRatioX:F2} vs ref={refHRatioX:F2}");
                    Assert.True(gpuHRatioY <= MathF.Max(1.8f, refHRatioY * 1.25f), $"{recipe} Height Y seam ratio: gpu={gpuHRatioY:F2} vs ref={refHRatioY:F2}");

                    var (maeAlb, corrAlb) = CompareRgb(albedo, albRef);
                    var (maeNrm, corrNrm) = CompareRgb(normal, nrmRef);
                    var (maeRgh, corrRgh) = CompareChannelVsPngR(mr, 4, 1, rghRef);
                    var (maeMet, _) = CompareChannelVsPngR(mr, 4, 2, metRef);
                    var (maeOcc, corrOcc) = CompareChannelVsPngR(occ, 1, 0, occRef);
                    var (maeHgt, corrHgt) = CompareU16VsPngR(height, hgtRef);

                    var parityLine = $"{recipe} @{evalRes}(mip{readbackMip}) parity vs patina-export: albedo=(MAE={maeAlb:F4}, corr={corrAlb:F5}) normal=(MAE={maeNrm:F4}, corr={corrNrm:F5}) roughness=(MAE={maeRgh:F4}, corr={corrRgh:F4}) metallic=(MAE={maeMet:F4}) ao=(MAE={maeOcc:F4}, corr={corrOcc:F5}) height=(MAE={maeHgt:F5}, corr={corrHgt:F6})";
                    output.WriteLine(parityLine);
                    Console.WriteLine(parityLine);

                    if (isSupersampled)
                    {
                        Assert.True(maeAlb < 0.01f && corrAlb > 0.99f, $"{recipe} Albedo parity failed: MAE={maeAlb:F4}, corr={corrAlb:F5}");
                        Assert.True(maeNrm < 0.01f && corrNrm > 0.99f, $"{recipe} Normal parity failed: MAE={maeNrm:F4}, corr={corrNrm:F5}");
                        Assert.True(maeRgh < 0.05f && corrRgh > 0.85f, $"{recipe} Roughness parity failed: MAE={maeRgh:F4}, corr={corrRgh:F4}");
                        Assert.True(maeMet < 0.005f, $"{recipe} Metallic parity failed: MAE={maeMet:F4}");
                        Assert.True(maeOcc < 0.01f && corrOcc > 0.99f, $"{recipe} AO parity failed: MAE={maeOcc:F4}, corr={corrOcc:F5}");
                        Assert.True(maeHgt < 0.01f && corrHgt > 0.999f, $"{recipe} Height parity failed: MAE={maeHgt:F5}, corr={corrHgt:F6}");
                    }
                    else
                    {
                        Assert.True(maeAlb < 0.04f && corrAlb > 0.85f, $"{recipe} Albedo parity failed: MAE={maeAlb:F4}, corr={corrAlb:F4}");
                        Assert.True(maeNrm < 0.045f && corrNrm > 0.90f, $"{recipe} Normal parity failed: MAE={maeNrm:F4}, corr={corrNrm:F4}");
                        Assert.True(maeRgh < 0.04f && corrRgh > 0.85f, $"{recipe} Roughness parity failed: MAE={maeRgh:F4}, corr={corrRgh:F4}");
                        Assert.True(maeMet < 0.005f, $"{recipe} Metallic parity failed: MAE={maeMet:F4}");
                        Assert.True(maeOcc < 0.04f && corrOcc > 0.90f, $"{recipe} AO parity failed: MAE={maeOcc:F4}, corr={corrOcc:F4}");
                        Assert.True(maeHgt < 0.035f && corrHgt > 0.97f, $"{recipe} Height parity failed: MAE={maeHgt:F4}, corr={corrHgt:F5}");
                    }
                }
                else
                {
                    Assert.True(gpuAlbRatioX <= 1.8f && gpuAlbRatioY <= 1.8f, $"{recipe} Albedo seam ratio too high: ({gpuAlbRatioX:F2}, {gpuAlbRatioY:F2})");
                    Assert.True(gpuHRatioX <= 1.8f && gpuHRatioY <= 1.8f, $"{recipe} Height seam ratio too high: ({gpuHRatioX:F2}, {gpuHRatioY:F2})");
                }

                // terrain_01_alpine_turf: verify 5 large tables cached & dirty-downstream re-eval does NOT re-upload LargeTableCache.
                if (recipe == "terrain_01_alpine_turf")
                {
                    Assert.Equal(5, instance.LargeTableCache.Count);
                    var snapshot = instance.LargeTableCache.ToDictionary(
                        kv => kv.Key,
                        kv => (kv.Value.Srv.Index, kv.Value.ByteSize),
                        StringComparer.Ordinal);

                    var overrides = new PatinaOverrides().Set("top_roughness", 0.82f);
                    var slot2 = frameRing.BeginFrame();
                    evaluator.BeginFrame(slot2.Index);
                    PatinaEvalStats stats2;
                    using (var cmd2 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot2.DirectAllocator))
                    {
                        stats2 = evaluator.Evaluate(cmd2, slot2.Index, instance, overrides);
                        cmd2.Close();
                        device.DirectQueue.ExecuteCommandList(cmd2);
                    }
                    frameRing.EndFrame(device.DirectQueue);
                    device.WaitForIdle();

                    Assert.Equal(1, stats2.ExecutedSteps);
                    Assert.Equal(stats2.TotalSteps - 1, stats2.SkippedCachedSteps);
                    Assert.Equal(5, instance.LargeTableCache.Count);
                    foreach (var (k, v) in snapshot)
                    {
                        Assert.Equal(v.Index, instance.LargeTableCache[k].Srv.Index);
                        Assert.Equal(v.ByteSize, instance.LargeTableCache[k].ByteSize);
                    }

                    // Even after InvalidateCache() forces full step re-execution, LargeTableCache SRVs must remain reused.
                    instance.InvalidateCache();
                    var slot3 = frameRing.BeginFrame();
                    evaluator.BeginFrame(slot3.Index);
                    PatinaEvalStats stats3;
                    using (var cmd3 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot3.DirectAllocator))
                    {
                        stats3 = evaluator.Evaluate(cmd3, slot3.Index, instance, overrides);
                        cmd3.Close();
                        device.DirectQueue.ExecuteCommandList(cmd3);
                    }
                    frameRing.EndFrame(device.DirectQueue);
                    device.WaitForIdle();

                    Assert.Equal(stats3.TotalSteps, stats3.ExecutedSteps);
                    Assert.Equal(5, instance.LargeTableCache.Count);
                    foreach (var (k, v) in snapshot)
                    {
                        Assert.Equal(v.Index, instance.LargeTableCache[k].Srv.Index);
                    }
                }
            }

            // Negative GPU dispatch checks: colonies split_mode and mutated own_clay_tiles_* hash throw NotSupportedException cleanly.
            const string splitColoniesIr = """
                {
                  "patina_ir": 1,
                  "kind": "material",
                  "seed": 1,
                  "wrap": true,
                  "nodes": [
                    { "id": "n0", "type": "colonies", "version": 3, "params": { "size": 0.05, "levels": 2, "amount": 0.4, "lobes": 0.5, "edge": 0.5, "follow": 0.5, "rim_width": 0.004, "grain": 0.016, "texture": "granular", "seed": 1, "form": "patch", "porosity": 0.0, "stretch": 1, "direction": "x", "cover": 0.5, "feather": 0.0, "rough": 0.5 }, "inputs": {} }
                  ],
                  "outputs": { "height": "n0.height" }
                }
                """;
            using (var splitInst = evaluator.CreateInstance(PatinaGraph.LoadIrJson(splitColoniesIr), 64))
            {
                var slotS = frameRing.BeginFrame();
                evaluator.BeginFrame(slotS.Index);
                using var cmdS = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slotS.DirectAllocator);
                Assert.Throws<NotSupportedException>(() => evaluator.Evaluate(cmdS, slotS.Index, splitInst));
                cmdS.Close();
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();
            }

            const string mutatedOwnIr = """
                {
                  "patina_ir": 1,
                  "kind": "material",
                  "seed": 0,
                  "wrap": true,
                  "own": {
                    "own_clay_tiles_93b1117cbfc8": {
                      "inputs": {},
                      "outputs": { "height": "Gray", "id": "Id", "lap": "Gray", "flute": "Gray", "seam": "Gray", "tone": "Gray" },
                      "wgsl": "// tampered"
                    }
                  },
                  "nodes": [
                    { "id": "n0", "type": "own_clay_tiles_93b1117cbfc8", "version": 1, "params": { "numbers": [100.0, 0.0, 10.0, 8.0], "seed": 0 }, "inputs": {} }
                  ],
                  "outputs": { "height": "n0.height" }
                }
                """;
            using (var ownInst = evaluator.CreateInstance(PatinaGraph.LoadIrJson(mutatedOwnIr), 64))
            {
                var slotO = frameRing.BeginFrame();
                evaluator.BeginFrame(slotO.Index);
                using var cmdO = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slotO.DirectAllocator);
                Assert.Throws<NotSupportedException>(() => evaluator.Evaluate(cmdO, slotO.Index, ownInst));
                cmdO.Close();
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();
            }

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
        }

        Assert.Equal(0, bindless.LiveResourceCount);
    }

    private static byte[] LoadPngRgba8(string path, int w, int h)
    {
        using var fs = File.OpenRead(path);
        var img = ImageResult.FromStream(fs, ColorComponents.RedGreenBlueAlpha);
        Assert.Equal(w, img.Width);
        Assert.Equal(h, img.Height);
        return img.Data;
    }

    private static (float Mae, float Corr) CompareRgb(byte[] a, byte[] b)
    {
        var n = a.Length / 4;
        double sumAbs = 0;
        double sumA = 0, sumB = 0, sumAA = 0, sumBB = 0, sumAB = 0;
        var count = n * 3;
        for (var i = 0; i < n; i++)
        {
            var idx = i * 4;
            for (var c = 0; c < 3; c++)
            {
                var va = a[idx + c] / 255.0;
                var vb = b[idx + c] / 255.0;
                sumAbs += Math.Abs(va - vb);
                sumA += va;
                sumB += vb;
                sumAA += va * va;
                sumBB += vb * vb;
                sumAB += va * vb;
            }
        }
        return ((float)(sumAbs / count), ComputePearsonFromSums(count, sumA, sumB, sumAA, sumBB, sumAB));
    }

    private static (float Mae, float Corr) CompareChannelVsPngR(byte[] data, int stride, int channel, byte[] pngRgba)
    {
        var count = data.Length / stride;
        double sumAbs = 0;
        double sumA = 0, sumB = 0, sumAA = 0, sumBB = 0, sumAB = 0;
        for (var i = 0; i < count; i++)
        {
            var va = data[i * stride + channel] / 255.0;
            var vb = pngRgba[i * 4] / 255.0;
            sumAbs += Math.Abs(va - vb);
            sumA += va;
            sumB += vb;
            sumAA += va * va;
            sumBB += vb * vb;
            sumAB += va * vb;
        }
        return ((float)(sumAbs / count), ComputePearsonFromSums(count, sumA, sumB, sumAA, sumBB, sumAB));
    }

    private static (float Mae, float Corr) CompareU16VsPngR(ushort[] data, byte[] pngRgba)
    {
        var count = data.Length;
        double sumAbs = 0;
        double sumA = 0, sumB = 0, sumAA = 0, sumBB = 0, sumAB = 0;
        for (var i = 0; i < count; i++)
        {
            var va = data[i] / 65535.0;
            var vb = pngRgba[i * 4] / 255.0;
            sumAbs += Math.Abs(va - vb);
            sumA += va;
            sumB += vb;
            sumAA += va * va;
            sumBB += vb * vb;
            sumAB += va * vb;
        }
        return ((float)(sumAbs / count), ComputePearsonFromSums(count, sumA, sumB, sumAA, sumBB, sumAB));
    }

    private static float ComputePearsonFromSums(int count, double sumA, double sumB, double sumAA, double sumBB, double sumAB)
    {
        var num = count * sumAB - sumA * sumB;
        var varA = count * sumAA - sumA * sumA;
        var varB = count * sumBB - sumB * sumB;
        var denom = Math.Sqrt(Math.Max(varA, 0.0) * Math.Max(varB, 0.0));
        return denom > 1e-12 ? (float)(num / denom) : 1.0f;
    }

    private static (float CorrX, float CorrY) MeasureOpenGlNormalHandedness(byte[] normalRgba, ushort[] heightU16, int res)
    {
        var count = res * res;
        double sumNx = 0, sumDhx = 0, sumNx2 = 0, sumDhx2 = 0, sumNxDhx = 0;
        double sumNy = 0, sumDhy = 0, sumNy2 = 0, sumDhy2 = 0, sumNyDhy = 0;
        for (var y = 0; y < res; y++)
        {
            var ym = (y - 1 + res) % res;
            var yp = (y + 1) % res;
            for (var x = 0; x < res; x++)
            {
                var xm = (x - 1 + res) % res;
                var xp = (x + 1) % res;
                var idx = (y * res + x) * 4;
                var nx = normalRgba[idx + 0] / 255.0 * 2.0 - 1.0;
                var ny = normalRgba[idx + 1] / 255.0 * 2.0 - 1.0;
                var negDhDx = -(heightU16[y * res + xp] - heightU16[y * res + xm]) / 65535.0;
                var posDhDy = (heightU16[yp * res + x] - heightU16[ym * res + x]) / 65535.0;
                sumNx += nx; sumDhx += negDhDx; sumNx2 += nx * nx; sumDhx2 += negDhDx * negDhDx; sumNxDhx += nx * negDhDx;
                sumNy += ny; sumDhy += posDhDy; sumNy2 += ny * ny; sumDhy2 += posDhDy * posDhDy; sumNyDhy += ny * posDhDy;
            }
        }
        return (
            ComputePearsonFromSums(count, sumNx, sumDhx, sumNx2, sumDhx2, sumNxDhx),
            ComputePearsonFromSums(count, sumNy, sumDhy, sumNy2, sumDhy2, sumNyDhy));
    }

    private static (float SeamX, float SeamY, float InteriorDx, float InteriorDy) MeasurePeriodicSeamAndInteriorRgba8(byte[] data, int res)
    {
        double seamX = 0, seamY = 0, intDx = 0, intDy = 0;
        for (var i = 0; i < res; i++)
        {
            var left = (i * res + 0) * 4;
            var right = (i * res + (res - 1)) * 4;
            seamX += Math.Abs(data[left] - data[right]) + Math.Abs(data[left + 1] - data[right + 1]) + Math.Abs(data[left + 2] - data[right + 2]);
            var top = (0 * res + i) * 4;
            var bot = ((res - 1) * res + i) * 4;
            seamY += Math.Abs(data[top] - data[bot]) + Math.Abs(data[top + 1] - data[bot + 1]) + Math.Abs(data[top + 2] - data[bot + 2]);
        }
        for (var y = 0; y < res; y++)
        {
            for (var x = 0; x < res - 1; x++)
            {
                var a = (y * res + x) * 4;
                var b = (y * res + x + 1) * 4;
                intDx += Math.Abs(data[a] - data[b]) + Math.Abs(data[a + 1] - data[b + 1]) + Math.Abs(data[a + 2] - data[b + 2]);
            }
        }
        for (var y = 0; y < res - 1; y++)
        {
            for (var x = 0; x < res; x++)
            {
                var a = (y * res + x) * 4;
                var b = ((y + 1) * res + x) * 4;
                intDy += Math.Abs(data[a] - data[b]) + Math.Abs(data[a + 1] - data[b + 1]) + Math.Abs(data[a + 2] - data[b + 2]);
            }
        }
        var interiorCount = (double)res * (res - 1) * 3.0;
        return ((float)(seamX / (res * 3)), (float)(seamY / (res * 3)), (float)(intDx / interiorCount), (float)(intDy / interiorCount));
    }

    private static (float SeamX, float SeamY, float InteriorDx, float InteriorDy) MeasurePeriodicSeamAndInteriorPngR(byte[] pngRgba, int res)
    {
        double seamX = 0, seamY = 0, intDx = 0, intDy = 0;
        for (var i = 0; i < res; i++)
        {
            seamX += Math.Abs(pngRgba[(i * res + 0) * 4] - pngRgba[(i * res + (res - 1)) * 4]) / 255.0;
            seamY += Math.Abs(pngRgba[(0 * res + i) * 4] - pngRgba[((res - 1) * res + i) * 4]) / 255.0;
        }
        for (var y = 0; y < res; y++)
        {
            for (var x = 0; x < res - 1; x++)
            {
                intDx += Math.Abs(pngRgba[(y * res + x) * 4] - pngRgba[(y * res + x + 1) * 4]) / 255.0;
            }
        }
        for (var y = 0; y < res - 1; y++)
        {
            for (var x = 0; x < res; x++)
            {
                intDy += Math.Abs(pngRgba[(y * res + x) * 4] - pngRgba[((y + 1) * res + x) * 4]) / 255.0;
            }
        }
        var interiorCount = (double)res * (res - 1);
        return ((float)(seamX / res), (float)(seamY / res), (float)(intDx / interiorCount), (float)(intDy / interiorCount));
    }

    private static (float SeamX, float SeamY, float InteriorDx, float InteriorDy) MeasurePeriodicSeamAndInteriorU16(ushort[] data, int res)
    {
        double seamX = 0, seamY = 0, intDx = 0, intDy = 0;
        for (var i = 0; i < res; i++)
        {
            seamX += Math.Abs(data[i * res + 0] - data[i * res + (res - 1)]) / 65535.0;
            seamY += Math.Abs(data[0 * res + i] - data[(res - 1) * res + i]) / 65535.0;
        }
        for (var y = 0; y < res; y++)
        {
            for (var x = 0; x < res - 1; x++)
            {
                intDx += Math.Abs(data[y * res + x] - data[y * res + x + 1]) / 65535.0;
            }
        }
        for (var y = 0; y < res - 1; y++)
        {
            for (var x = 0; x < res; x++)
            {
                intDy += Math.Abs(data[y * res + x] - data[(y + 1) * res + x]) / 65535.0;
            }
        }
        var interiorCount = (double)res * (res - 1);
        return ((float)(seamX / res), (float)(seamY / res), (float)(intDx / interiorCount), (float)(intDy / interiorCount));
    }

    private static byte[] ReadbackTextureRgba8(FensalirDevice device, FrameRing frameRing, D3D12TrackedResource tex, Format fmt, uint w, uint h, uint mip)
    {
        var rowPitch = ((w * 4u) + 255u) & ~255u;
        var total = (ulong)rowPitch * h;
        using var rb = device.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(total), ResourceStates.CopyDest);
        var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(fmt, w, h, 1, rowPitch) };

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(rb, fp), 0, 0, 0, new TextureCopyLocation(tex.Resource, mip), null);
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var result = new byte[w * h * 4u];
        var span = rb.Map<byte>(0, (int)total);
        try
        {
            for (var y = 0; y < (int)h; y++)
            {
                span.Slice(y * (int)rowPitch, (int)w * 4).CopyTo(result.AsSpan(y * (int)w * 4, (int)w * 4));
            }
        }
        finally { rb.Unmap(0, null); }
        return result;
    }

    private static byte[] ReadbackTextureR8(FensalirDevice device, FrameRing frameRing, D3D12TrackedResource tex, uint w, uint h, uint mip)
    {
        var rowPitch = (w + 255u) & ~255u;
        var total = (ulong)rowPitch * h;
        using var rb = device.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(total), ResourceStates.CopyDest);
        var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R8_UNorm, w, h, 1, rowPitch) };

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(rb, fp), 0, 0, 0, new TextureCopyLocation(tex.Resource, mip), null);
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var result = new byte[w * h];
        var span = rb.Map<byte>(0, (int)total);
        try
        {
            for (var y = 0; y < (int)h; y++)
            {
                span.Slice(y * (int)rowPitch, (int)w).CopyTo(result.AsSpan(y * (int)w, (int)w));
            }
        }
        finally { rb.Unmap(0, null); }
        return result;
    }

    private static ushort[] ReadbackTextureR16(FensalirDevice device, FrameRing frameRing, D3D12TrackedResource tex, uint w, uint h, uint mip)
    {
        var rowPitch = ((w * 2u) + 255u) & ~255u;
        var total = (ulong)rowPitch * h;
        using var rb = device.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(total), ResourceStates.CopyDest);
        var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R16_UNorm, w, h, 1, rowPitch) };

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(rb, fp), 0, 0, 0, new TextureCopyLocation(tex.Resource, mip), null);
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var result = new ushort[w * h];
        var span = rb.Map<byte>(0, (int)total);
        try
        {
            for (var y = 0; y < (int)h; y++)
            {
                MemoryMarshal.Cast<byte, ushort>(span.Slice(y * (int)rowPitch, (int)w * 2)).CopyTo(result.AsSpan(y * (int)w, (int)w));
            }
        }
        finally { rb.Unmap(0, null); }
        return result;
    }

    private static void AssertHasVariance(byte[] data, int stride, int channel, string name)
    {
        byte min = 255;
        byte max = 0;
        for (var i = channel; i < data.Length; i += stride)
        {
            if (data[i] < min) min = data[i];
            if (data[i] > max) max = data[i];
        }
        Assert.True(max > min, $"Expected non-constant {name} channel (min={min}, max={max}).");
    }

    private static void AssertHasVariance(ushort[] data, string name)
    {
        ushort min = ushort.MaxValue;
        ushort max = 0;
        foreach (var v in data)
        {
            if (v < min) min = v;
            if (v > max) max = v;
        }
        Assert.True(max > min, $"Expected non-constant {name} channel (min={min}, max={max}).");
    }
}
