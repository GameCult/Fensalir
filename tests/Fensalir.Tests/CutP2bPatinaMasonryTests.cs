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

public sealed class CutP2bPatinaMasonryTests
{
    private const string ScratchIrDir =
        @"C:\Users\Meta\.gemini\antigravity\brain\bce32449-bd3d-45f4-b329-9c277c652fb6\scratch\patina-ir";

    private static readonly (string Recipe, string[] ExpectedNodeTypes)[] CutP2bRecipes =
    [
        ("building_01_valais_moellons", ["masonry", "stone_faces", "fill_joints"]),
        ("building_02_limestone_ashlar", ["masonry"]),
        ("building_03_backstein_brick", ["bricks"]),
        ("building_04_board_concrete", ["aggregate"]),
        ("plaza_alpine_granite_slabs", ["masonry"]),
        ("terrain_03_urban_paver", ["masonry"]),
        ("terrain_04_asphalt", ["aggregate"]),
    ];

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaMasonryMath_MatchesPythonReference_PlannersAndSizes()
    {
        // 1. masonry: unit_length & cells.
        var cB01 = PatinaMasonryMath.MasonryUnitLength(6, 8, 0.008f * 512, 512, 512);
        var fB01 = PatinaMasonryMath.MasonryCells(6, 8, 0.008f * 512, 512, 512);
        Assert.InRange(cB01, 4.1787f, 4.1788f);
        Assert.Equal(8, fB01);

        var cB02 = PatinaMasonryMath.MasonryUnitLength(5, 9, 0.0055f * 1024, 1024, 1024);
        var fB02 = PatinaMasonryMath.MasonryCells(5, 9, 0.0055f * 1024, 1024, 1024);
        Assert.InRange(cB02, 6.5662f, 6.5664f);
        Assert.Equal(10, fB02);

        var cT03 = PatinaMasonryMath.MasonryUnitLength(13, 24, 0.0068f * 1024, 1024, 1024);
        var fT03 = PatinaMasonryMath.MasonryCells(13, 24, 0.0068f * 1024, 1024, 1024);
        Assert.InRange(cT03, 4.4485f, 4.4487f);
        Assert.Equal(15, fT03);

        // 2. stone_faces: cells.
        Assert.Equal((25, 29), PatinaMasonryMath.StoneFacesCells(0.055f * 512, 512));
        Assert.Equal((25, 29), PatinaMasonryMath.StoneFacesCells(0.055f * 1024, 1024));

        // 3. fill_joints: plan_numbers.
        var fj512 = PatinaMasonryMath.FillJointsPlanNumbers(0.055f * 512, 0.46f, 0.003f * 512, 512);
        Assert.Equal(13, fj512.F);
        Assert.Equal(333, fj512.Grains);
        Assert.InRange(fj512.Coarse, 9.6095f, 9.6097f);
        Assert.InRange(fj512.Level, 2.5999f, 2.6001f);

        var fj1024 = PatinaMasonryMath.FillJointsPlanNumbers(0.055f * 1024, 0.46f, 0.003f * 1024, 1024);
        Assert.Equal(13, fj1024.F);
        Assert.Equal(333, fj1024.Grains);
        Assert.InRange(fj1024.Coarse, 9.6095f, 9.6097f);
        Assert.InRange(fj1024.Level, 2.5999f, 2.6001f);

        // 4. bricks: course texels & frequency (laid vs id=).
        var brLaidSize = PatinaMasonryMath.BricksCourseTexels(hasId: false, sizeParam: 0.06f, countY: 24, height: 1024);
        Assert.InRange(brLaidSize, 1024.0f / 24.0f - 1e-4f, 1024.0f / 24.0f + 1e-4f);
        Assert.Equal(24, PatinaMasonryMath.BricksFrequency(brLaidSize, 1024));

        var brGivenSize = PatinaMasonryMath.BricksCourseTexels(hasId: true, sizeParam: 0.06f, countY: 24, height: 1024);
        Assert.InRange(brGivenSize, 61.43f, 61.45f);
        Assert.Equal(17, PatinaMasonryMath.BricksFrequency(brGivenSize, 1024));

        // 5. aggregate: sizes() for terrain_04_asphalt (12 @512, 15 @1024) & building_04_board_concrete (12 @1024).
        var agT04At512 = PatinaMasonryMath.AggregateSizes(0.0046f, 0.001104f, 1.0f, 0.32f, 512);
        Assert.Equal(12, agT04At512.Count);
        Assert.InRange(agT04At512[0].Radius, 1.1775f, 1.1777f);
        Assert.InRange(agT04At512[0].Share, 0.3199f, 0.3201f);
        Assert.Equal(242, agT04At512[0].Cells);
        Assert.Equal(1u, agT04At512[0].First);
        Assert.Equal(0u, agT04At512[0].Level);
        Assert.InRange(agT04At512[^1].Radius, 0.4037f, 0.4039f);
        Assert.InRange(agT04At512[^1].Share, 0.8299f, 0.8301f);
        Assert.Equal(704, agT04At512[^1].Cells);
        Assert.Equal(2253147u, agT04At512[^1].First);
        Assert.Equal(11u, agT04At512[^1].Level);

        var agT04At1024 = PatinaMasonryMath.AggregateSizes(0.0046f, 0.001104f, 1.0f, 0.32f, 1024);
        Assert.Equal(15, agT04At1024.Count);
        Assert.InRange(agT04At1024[0].Radius, 2.3551f, 2.3553f);
        Assert.InRange(agT04At1024[^1].Radius, 0.5652f, 0.5653f);
        Assert.InRange(agT04At1024[^1].Share, 0.9999f, 1.0001f);
        Assert.Equal(1006, agT04At1024[^1].Cells);
        Assert.Equal(4772835u, agT04At1024[^1].First);
        Assert.Equal(14u, agT04At1024[^1].Level);

        var agB04At1024 = PatinaMasonryMath.AggregateSizes(0.0055f, 0.0018f, 0.75f, 0.3f, 1024);
        Assert.Equal(12, agB04At1024.Count);
        Assert.InRange(agB04At1024[0].Radius, 2.8159f, 2.8161f);
        Assert.Equal(202, agB04At1024[0].Cells);
        Assert.InRange(agB04At1024[^1].Radius, 0.9215f, 0.9217f);
        Assert.Equal(617, agB04At1024[^1].Cells);
        Assert.Equal(1683213u, agB04At1024[^1].First);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void CutP2b_All7Recipes_LoadAndPlanCleanly()
    {
        if (!Directory.Exists(ScratchIrDir))
        {
            return;
        }

        foreach (var (recipe, expectedTypes) in CutP2bRecipes)
        {
            var irPath = Path.Combine(ScratchIrDir, $"{recipe}.ir.json");
            Assert.True(File.Exists(irPath), $"Missing IR file '{irPath}'.");

            var graph = PatinaGraph.LoadIrFile(irPath, normalConvention: PatinaNormalConvention.OpenGl);
            var plan512 = PatinaGraphPlanner.BuildPlan(graph, 512);
            var plan1024 = PatinaGraphPlanner.BuildPlan(graph, 1024);

            Assert.True(plan512.Steps.Count > 0, $"{recipe} @512 produced 0 steps.");
            Assert.True(plan1024.Steps.Count > 0, $"{recipe} @1024 produced 0 steps.");
            foreach (var expectedType in expectedTypes)
            {
                Assert.Contains(plan1024.Steps, s => s.Node.Type == expectedType);
            }
        }
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void Dxc_Compiles_AllCutP2bPatinaShaders_Sm66_ZeroWarnings()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders", "Patina");
        Assert.True(Directory.Exists(shaderDir), $"Patina shader directory not found at '{shaderDir}'.");

        var expectedEntries = new (string FileName, string[] EntryPoints)[]
        {
            ("PatinaMasonry.cs.hlsl", ["Lay", "Pick", "Face", "Bed"]),
            ("PatinaStoneFaces.cs.hlsl", ["Crumb", "Face", "Plane", "Out"]),
            ("PatinaFillJoints.cs.hlsl", ["Fill", "Pick", "Out"]),
            ("PatinaBricks.cs.hlsl", ["Face", "Mask", "Bed"]),
            ("PatinaAggregate.cs.hlsl", ["Start", "Lay", "Out"]),
        };

        var totalEntries = 0;
        var compiler = new DxcShaderCompiler();
        foreach (var (fileName, entryPoints) in expectedEntries)
        {
            var fullPath = Path.Combine(shaderDir, fileName);
            Assert.True(File.Exists(fullPath), $"Missing Cut P2b shader '{fullPath}'.");
            var source = File.ReadAllText(fullPath);
            foreach (var entry in entryPoints)
            {
                var dxil = compiler.CompileSource(source, fullPath, entry, DxcShaderCompiler.DefaultComputeProfile, shaderDir);
                Assert.True(dxil.Length > 0, $"Empty DXIL for {fileName}:{entry}.");
                totalEntries++;
            }
        }

        Assert.Equal(17, totalEntries);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void CutP2b_OptionalInputVariantsIr_LoadsAndPlansCleanly()
    {
        var baseGraph = PatinaGraph.LoadIrJson(CutP2bPatinaGpuTests.BuildOptionalVariantsIr(includeOptionalGrayInputs: false));
        var optGraph = PatinaGraph.LoadIrJson(CutP2bPatinaGpuTests.BuildOptionalVariantsIr(includeOptionalGrayInputs: true));

        var basePlan = PatinaGraphPlanner.BuildPlan(baseGraph, 128);
        var optPlan = PatinaGraphPlanner.BuildPlan(optGraph, 128);

        Assert.True(basePlan.Steps.Count > 0);
        Assert.True(optPlan.Steps.Count > basePlan.Steps.Count);

        var masonryStep = Assert.Single(optPlan.Steps, s => s.Node.Id == "n3");
        Assert.Contains(masonryStep.Inputs, i => i.PortName == "id");
        Assert.Contains(masonryStep.Inputs, i => i.PortName == "back" && !i.FoldedConstant.HasValue);

        var stoneStep = Assert.Single(optPlan.Steps, s => s.Node.Id == "n4");
        Assert.Contains(stoneStep.Inputs, i => i.PortName == "bedding" && !i.FoldedConstant.HasValue);
        Assert.Contains(stoneStep.Inputs, i => i.PortName == "out" && !i.FoldedConstant.HasValue);

        var aggStep = Assert.Single(optPlan.Steps, s => s.Node.Id == "n7");
        Assert.Contains(aggStep.Inputs, i => i.PortName == "gone" && !i.FoldedConstant.HasValue);
        Assert.Contains(aggStep.Inputs, i => i.PortName == "expose" && !i.FoldedConstant.HasValue);
    }
}

[Collection("D3D12Gpu")]
public sealed class CutP2bPatinaGpuTests
{
    private const string ScratchIrDir =
        @"C:\Users\Meta\.gemini\antigravity\brain\bce32449-bd3d-45f4-b329-9c277c652fb6\scratch\patina-ir";

    private const string ExportRootDir = @"F:\Temp\patina-export";

    private static readonly string[] CutP2bRecipeNames =
    [
        "building_01_valais_moellons",
        "building_02_limestone_ashlar",
        "building_03_backstein_brick",
        "building_04_board_concrete",
        "plaza_alpine_granite_slabs",
        "terrain_03_urban_paver",
        "terrain_04_asphalt",
    ];

    private readonly ITestOutputHelper output;

    public CutP2bPatinaGpuTests(ITestOutputHelper output) => this.output = output;

    internal static string BuildOptionalVariantsIr(bool includeOptionalGrayInputs)
    {
        var masonryInputs = includeOptionalGrayInputs
            ? """{ "id": "n0.id", "back": "nBack.out" }"""
            : """{ "id": "n0.id" }""";
        var stoneInputs = includeOptionalGrayInputs
            ? """{ "id": "n0.id", "bedding": "nBedding.out", "out": "nOut.out" }"""
            : """{ "id": "n0.id" }""";
        var aggInputs = includeOptionalGrayInputs
            ? """{ "gone": "nGone.out", "expose": "nExpose.out" }"""
            : """{}""";

        return $$"""
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 19,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "masonry", "version": 8, "params": { "count": [4, 4], "style": "coursed", "gap": 0.015, "seed": 1 }, "inputs": {} },
                { "id": "nBack", "type": "value_noise", "version": 2, "params": { "freq": 4, "interp": "smooth", "seed": 11 }, "inputs": {} },
                { "id": "nBedding", "type": "value_noise", "version": 2, "params": { "freq": 6, "interp": "smooth", "seed": 12 }, "inputs": {} },
                { "id": "nOut", "type": "value_noise", "version": 2, "params": { "freq": 3, "interp": "smooth", "seed": 13 }, "inputs": {} },
                { "id": "nGone", "type": "value_noise", "version": 2, "params": { "freq": 8, "interp": "smooth", "seed": 14 }, "inputs": {} },
                { "id": "nExpose", "type": "value_noise", "version": 2, "params": { "freq": 5, "interp": "smooth", "seed": 15 }, "inputs": {} },
                { "id": "nConstHalf", "type": "const_gray", "version": 1, "params": { "value": 0.5 }, "inputs": {} },
                { "id": "n3", "type": "masonry", "version": 8, "params": { "count": [4, 4], "style": "coursed", "wear": 0.3, "mortar": 0.5, "seed": 2 }, "inputs": {{masonryInputs}} },
                { "id": "n4", "type": "stone_faces", "version": 1, "params": { "size": 0.12, "seed": 3 }, "inputs": {{stoneInputs}} },
                { "id": "n5", "type": "fill_joints", "version": 1, "params": { "size": 0.12, "seed": 4 }, "inputs": { "height": "n4.height", "id": "n4.id" } },
                { "id": "n6", "type": "bricks", "version": 1, "params": { "count": [4, 8], "size": 0.12, "seed": 5 }, "inputs": { "id": "n0.id" } },
                { "id": "n7", "type": "aggregate", "version": 1, "params": { "size": 0.04, "smallest": 0.015, "seed": 6 }, "inputs": {{aggInputs}} },
                { "id": "n8", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n3.height", "b": "n5.height" } },
                { "id": "n9", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n6.height", "b": "n7.height" } },
                { "id": "n10", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n8.out", "b": "n9.out" } },
                { "id": "nToneMix", "type": "mix", "version": 1, "params": {}, "inputs": { "a": "n6.tone", "b": "n4.tone", "t": "nConstHalf.out" } },
                { "id": "n11", "type": "ramp", "version": 1, "params": { "stops": [[0.0, 0.2, 0.2, 0.2], [1.0, 0.8, 0.75, 0.7]] }, "inputs": { "x": "nToneMix.out" } },
                { "id": "n12", "type": "surface", "version": 1, "params": {}, "inputs": { "albedo": "n11.out", "roughness": "nConstHalf.out", "height": "n10.out" } },
                { "id": "n13", "type": "material", "version": 1, "params": { "relief": 0.02, "wrap": true, "ao_radius": 0.05 }, "inputs": { "stack": "n12.out" } }
              ],
              "outputs": {}
            }
            """;
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Evaluate_AllCutP2bOptionalInputVariants_ZeroGbvErrors()
    {
        const int res = 128;

        // Exercises masonry(id=, back=), stone_faces(id=, bedding=, out=), bricks(id=), fill_joints, aggregate(gone=, expose=).
        var baseGraph = PatinaGraph.LoadIrJson(BuildOptionalVariantsIr(includeOptionalGrayInputs: false));
        var optGraph = PatinaGraph.LoadIrJson(BuildOptionalVariantsIr(includeOptionalGrayInputs: true));
        using var device = FensalirDevice.CreateHeadless((uint)res, (uint)res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);

        using (var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount))
        {
            byte[] baseAlbedo;
            ushort[] baseHeight;
            using (var baseInstance = evaluator.CreateInstance(baseGraph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true))
            {
                var slot = frameRing.BeginFrame();
                evaluator.BeginFrame(slot.Index);
                PatinaEvalStats baseStats;
                using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
                {
                    baseStats = evaluator.Evaluate(cmd, slot.Index, baseInstance);
                    cmd.Close();
                    device.DirectQueue.ExecuteCommandList(cmd);
                }
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();

                Assert.True(baseStats.ExecutedSteps > 0);
                baseAlbedo = ReadbackTextureRgba8(device, frameRing, baseInstance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
                baseHeight = ReadbackTextureR16(device, frameRing, baseInstance.Outputs.HeightChannel.Resource, (uint)res, (uint)res, 0u);
            }

            using (var optInstance = evaluator.CreateInstance(optGraph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true))
            {
                var slot = frameRing.BeginFrame();
                evaluator.BeginFrame(slot.Index);
                PatinaEvalStats optStats;
                using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
                {
                    optStats = evaluator.Evaluate(cmd, slot.Index, optInstance);
                    cmd.Close();
                    device.DirectQueue.ExecuteCommandList(cmd);
                }
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();

                Assert.True(optStats.ExecutedSteps > 0);
                var albedo = ReadbackTextureRgba8(device, frameRing, optInstance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
                var height = ReadbackTextureR16(device, frameRing, optInstance.Outputs.HeightChannel.Resource, (uint)res, (uint)res, 0u);
                AssertHasVariance(albedo, 4, 0, "OptionalVariants.Albedo");
                AssertHasVariance(height, "OptionalVariants.Height");

                var (maeAlbDiff, _) = CompareRgb(albedo, baseAlbedo);
                double sumHDiff = 0;
                for (var i = 0; i < height.Length; i++)
                {
                    sumHDiff += Math.Abs(height[i] - baseHeight[i]) / 65535.0;
                }
                var maeHeightDiff = (float)(sumHDiff / height.Length);
                Assert.True(maeAlbDiff > 1e-3f, $"Expected optional inputs (bedding/out) to affect Albedo, got MAE={maeAlbDiff:F6}.");
                Assert.True(maeHeightDiff > 1e-3f, $"Expected optional inputs (back/bedding/out/gone/expose) to affect Height, got MAE={maeHeightDiff:F6}.");
            }

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
        }

        Assert.Equal(0, bindless.LiveResourceCount);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Evaluate_All7CutP2bRecipes_At1024_ParityVsReferenceExport_ZeroGbvErrors()
    {
        if (!Directory.Exists(ScratchIrDir))
        {
            return;
        }

        const int res = 1024;
        using var device = FensalirDevice.CreateHeadless((uint)res, (uint)res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);

        using (var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount))
        {
            foreach (var recipe in CutP2bRecipeNames)
            {
                var irPath = Path.Combine(ScratchIrDir, $"{recipe}.ir.json");
                Assert.True(File.Exists(irPath), $"Missing IR file '{irPath}'.");

                var graph = PatinaGraph.LoadIrFile(irPath, normalConvention: PatinaNormalConvention.OpenGl);
                using var instance = evaluator.CreateInstance(graph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true);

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

                Assert.True(stats.ExecutedSteps > 0, $"{recipe}: expected ExecutedSteps > 0.");

                var albedo = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
                var normal = ReadbackTextureRgba8(device, frameRing, instance.Outputs.NormalChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
                var normalLast = ReadbackTextureRgba8(device, frameRing, instance.Outputs.NormalChannel.Resource, Format.R8G8B8A8_UNorm, 1u, 1u, instance.Outputs.MipCount - 1u);
                var mr = ReadbackTextureRgba8(device, frameRing, instance.Outputs.MetallicRoughnessChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
                var occ = ReadbackTextureR8(device, frameRing, instance.Outputs.OcclusionChannel.Resource, (uint)res, (uint)res, 0u);
                var height = ReadbackTextureR16(device, frameRing, instance.Outputs.HeightChannel.Resource, (uint)res, (uint)res, 0u);

                AssertHasVariance(albedo, 4, 0, $"{recipe}.Albedo");
                AssertHasVariance(normal, 4, 0, $"{recipe}.Normal");
                AssertHasVariance(mr, 4, 1, $"{recipe}.Roughness");
                AssertHasVariance(occ, 1, 0, $"{recipe}.Occlusion");
                AssertHasVariance(height, $"{recipe}.Height");

                for (var i = 0; i < res * res; i++)
                {
                    Assert.InRange(Math.Abs(mr[i * 4 + 0] - occ[i]), 0, 1);
                }

                var lastNx = normalLast[0] / 255.0f * 2.0f - 1.0f;
                var lastNy = normalLast[1] / 255.0f * 2.0f - 1.0f;
                var lastNz = normalLast[2] / 255.0f * 2.0f - 1.0f;
                var lastLen = MathF.Sqrt(lastNx * lastNx + lastNy * lastNy + lastNz * lastNz);
                Assert.InRange(lastLen, 0.95f, 1.05f);

                var (corrGlX, corrGlY) = MeasureOpenGlNormalHandedness(normal, height, res);
                Assert.True(corrGlX > 0.6f, $"{recipe}: OpenGL tangent normal X vs -dH/dx corr={corrGlX:F4}");
                Assert.True(corrGlY > 0.6f, $"{recipe}: OpenGL tangent normal Y vs +dH/dy corr={corrGlY:F4}");

                var (seamXAlb, seamYAlb, intDxAlb, intDyAlb) = MeasurePeriodicSeamAndInteriorRgba8(albedo, res);
                var (seamXH, seamYH, intDxH, intDyH) = MeasurePeriodicSeamAndInteriorU16(height, res);

                var exportDir = Path.Combine(ExportRootDir, recipe);
                if (Directory.Exists(exportDir))
                {
                    var albRef = LoadPngRgba8(Path.Combine(exportDir, $"{recipe}_albedo.png"), res, res);
                    var nrmRef = LoadPngRgba8(Path.Combine(exportDir, $"{recipe}_normal.png"), res, res);
                    var rghRef = LoadPngRgba8(Path.Combine(exportDir, $"{recipe}_roughness.png"), res, res);
                    var metRef = LoadPngRgba8(Path.Combine(exportDir, $"{recipe}_metallic.png"), res, res);
                    var occRef = LoadPngRgba8(Path.Combine(exportDir, $"{recipe}_ao.png"), res, res);
                    var hgtRef = LoadPngRgba8(Path.Combine(exportDir, $"{recipe}_height.png"), res, res);

                    var (refSeamXAlb, refSeamYAlb, refIntDxAlb, refIntDyAlb) = MeasurePeriodicSeamAndInteriorRgba8(albRef, res);
                    var refRatioXAlb = refSeamXAlb / MathF.Max(refIntDxAlb, 1e-6f);
                    var refRatioYAlb = refSeamYAlb / MathF.Max(refIntDyAlb, 1e-6f);
                    var gpuRatioXAlb = seamXAlb / MathF.Max(intDxAlb, 1e-6f);
                    var gpuRatioYAlb = seamYAlb / MathF.Max(intDyAlb, 1e-6f);
                    Assert.True(
                        seamXAlb <= 3.0f || gpuRatioXAlb <= MathF.Max(1.8f, refRatioXAlb * 1.25f),
                        $"{recipe} Albedo X seam ratio={gpuRatioXAlb:F2}x (seam={seamXAlb:F2}, int={intDxAlb:F2}) exceeds ref={refRatioXAlb:F2}x");
                    Assert.True(
                        seamYAlb <= 3.0f || gpuRatioYAlb <= MathF.Max(1.8f, refRatioYAlb * 1.25f),
                        $"{recipe} Albedo Y seam ratio={gpuRatioYAlb:F2}x (seam={seamYAlb:F2}, int={intDyAlb:F2}) exceeds ref={refRatioYAlb:F2}x");

                    var (refSeamXH, refSeamYH, refIntDxH, refIntDyH) = MeasurePeriodicSeamAndInteriorPngR(hgtRef, res);
                    var refRatioXH = refSeamXH / MathF.Max(refIntDxH, 1e-6f);
                    var refRatioYH = refSeamYH / MathF.Max(refIntDyH, 1e-6f);
                    var gpuRatioXH = seamXH / MathF.Max(intDxH, 1e-6f);
                    var gpuRatioYH = seamYH / MathF.Max(intDyH, 1e-6f);
                    Assert.True(
                        seamXH <= 2e-4f || gpuRatioXH <= MathF.Max(1.8f, refRatioXH * 1.25f),
                        $"{recipe} Height X seam ratio={gpuRatioXH:F2}x (seam={seamXH:F5}, int={intDxH:F5}) exceeds ref={refRatioXH:F2}x");
                    Assert.True(
                        seamYH <= 2e-4f || gpuRatioYH <= MathF.Max(1.8f, refRatioYH * 1.25f),
                        $"{recipe} Height Y seam ratio={gpuRatioYH:F2}x (seam={seamYH:F5}, int={intDyH:F5}) exceeds ref={refRatioYH:F2}x");

                    var (maeAlb, corrAlb) = CompareRgb(albedo, albRef);
                    var (maeNrm, corrNrm) = CompareRgb(normal, nrmRef);
                    var (maeRgh, corrRgh) = CompareChannelVsPngR(mr, stride: 4, channel: 1, rghRef);
                    var (maeMet, corrMet) = CompareChannelVsPngR(mr, stride: 4, channel: 2, metRef);
                    var (maeOcc, corrOcc) = CompareChannelVsPngR(occ, stride: 1, channel: 0, occRef);
                    var (maeHgt, corrHgt) = CompareU16VsPngR(height, hgtRef);

                    var parityLine =
                        $"{recipe} parity vs patina-export: " +
                        $"albedo=(MAE={maeAlb:F4}, corr={corrAlb:F4}) " +
                        $"normal=(MAE={maeNrm:F4}, corr={corrNrm:F4}) " +
                        $"roughness=(MAE={maeRgh:F4}, corr={corrRgh:F4}) " +
                        $"metallic=(MAE={maeMet:F4}, corr={corrMet:F4}) " +
                        $"ao=(MAE={maeOcc:F4}, corr={corrOcc:F4}) " +
                        $"height=(MAE={maeHgt:F4}, corr={corrHgt:F5})";
                    output.WriteLine(parityLine);
                    Console.WriteLine(parityLine);

                    Assert.True(maeAlb < 0.08f && corrAlb > 0.70f, $"{recipe} Albedo parity failed: MAE={maeAlb:F4}, corr={corrAlb:F4}");
                    Assert.True(maeNrm < 0.08f && corrNrm > 0.75f, $"{recipe} Normal parity failed: MAE={maeNrm:F4}, corr={corrNrm:F4}");
                    Assert.True(maeRgh < 0.08f && corrRgh > 0.70f, $"{recipe} Roughness parity failed: MAE={maeRgh:F4}, corr={corrRgh:F4}");
                    Assert.True(maeMet < 0.02f, $"{recipe} Metallic parity failed: MAE={maeMet:F4}");
                    Assert.True(maeOcc < 0.08f && corrOcc > 0.75f, $"{recipe} AO parity failed: MAE={maeOcc:F4}, corr={corrOcc:F4}");
                    Assert.True(maeHgt < 0.06f && corrHgt > 0.90f, $"{recipe} Height parity failed: MAE={maeHgt:F4}, corr={corrHgt:F5}");
                }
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
