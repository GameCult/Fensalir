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

public sealed class CutP2aPatinaFiltersTests
{
    private const string ScratchIrDir =
        @"C:\Users\Meta\.gemini\antigravity\brain\bce32449-bd3d-45f4-b329-9c277c652fb6\scratch\patina-ir";

    private const string Terrain00ExportDir =
        @"F:\Temp\patina-export\terrain_00_valais_cliff";

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaRootConstants_SizeIs92Bytes_Within128ByteBudget()
    {
        Assert.Equal(92, PatinaMaterialEvaluator.RootConstantsSizeBytes);
        Assert.True(PatinaMaterialEvaluator.RootConstantsSizeBytes <= 128);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaIr_ColorStops_RejectsMalformedAndAcceptsBothForms()
    {
        static string WrapRamp(string stopsJson) => $$"""
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "const_gray", "version": 1, "params": { "value": 0.5 }, "inputs": {} },
                { "id": "n1", "type": "ramp", "version": 1, "params": { "stops": {{stopsJson}}, "interpolation": "linear" }, "inputs": { "x": "n0.out" } }
              ],
              "outputs": { "albedo": "n1.out" }
            }
            """;

        // Valid 4-float stops and 2-element [pos, [r,g,b]] stops.
        var g4 = PatinaGraph.LoadIrJson(WrapRamp("[[0.0, 0.1, 0.2, 0.3], [1.0, 0.8, 0.7, 0.6]]"));
        Assert.Equal(2, g4.Nodes.Count);

        var g2 = PatinaGraph.LoadIrJson(WrapRamp("[[0.0, [0.1, 0.2, 0.3]], [1.0, [0.8, 0.7, 0.6]]]"));
        Assert.Equal(2, g2.Nodes.Count);

        // Reject empty, non-array, malformed, NaN/Inf, out-of-range pos, >16 stops, and float32-overflowing RGB.
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(WrapRamp("[]")));
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(WrapRamp("\"bad\"")));
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(WrapRamp("[[0.0, 0.1, 0.2]]")));
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(WrapRamp("[[0.0, [0.1, 0.2]]]")));
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(WrapRamp("[[\"NaN\", 0.1, 0.2, 0.3]]")));
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(WrapRamp("[[0.0, \"Infinity\", 0.2, 0.3]]")));
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(WrapRamp("[[-0.1, 0.1, 0.2, 0.3]]")));
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(WrapRamp("[[1.1, 0.1, 0.2, 0.3]]")));
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(WrapRamp("[[0.0, 1e39, 0.2, 0.3]]")));

        static string MakeStops(int count) =>
            "[" + string.Join(", ", Enumerable.Range(0, count).Select(i =>
                $"[{((double)i / Math.Max(count - 1, 1)).ToString("F4", System.Globalization.CultureInfo.InvariantCulture)}, 0.2, 0.3, 0.4]")) + "]";

        // 16 stops is valid (matches palette.wgsl score[16] & ColorStops max_len=16); 17 stops must fail loudly.
        var g16 = PatinaGraph.LoadIrJson(WrapRamp(MakeStops(16)));
        Assert.Equal(2, g16.Nodes.Count);
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(WrapRamp(MakeStops(17))));

        var palette17 = $$"""
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "palette", "version": 1, "params": { "colors": {{MakeStops(17)}}, "size": 0.2, "seed": 1 }, "inputs": {} }
              ],
              "outputs": { "albedo": "n0.color" }
            }
            """;
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(palette17));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaIr_OwnNodes_LoadsRealRoofRecipes_AndWgslChangeMutatesNodeKey()
    {
        const string inlineOwnTemplate = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 7,
              "wrap": true,
              "own": {
                "own_test_tile_000000000001": {
                  "inputs": {},
                  "outputs": { "height": "Gray", "id": "Id" },
                  "wgsl": "{{WGSL}}"
                }
              },
              "nodes": [
                { "id": "n0", "type": "own_test_tile_000000000001", "version": 1, "params": { "numbers": [100.0, 0.0], "seed": 3 }, "inputs": {} }
              ],
              "outputs": { "height": "n0.height" }
            }
            """;

        var gA = PatinaGraph.LoadIrJson(inlineOwnTemplate.Replace("{{WGSL}}", "fn f() -> f32 { return 1.0; }"));
        var gB = PatinaGraph.LoadIrJson(inlineOwnTemplate.Replace("{{WGSL}}", "fn f() -> f32 { return 2.0; }"));

        Assert.True(gA.OwnNodes.ContainsKey("own_test_tile_000000000001"));
        Assert.NotEqual(gA.OwnNodes["own_test_tile_000000000001"].WgslSha256, gB.OwnNodes["own_test_tile_000000000001"].WgslSha256);
        Assert.NotEqual(gA.NodeKeys["n0"], gB.NodeKeys["n0"]);

        var planA = PatinaGraphPlanner.BuildPlan(gA, 256);
        Assert.Single(planA.Steps);

        // Empty/whitespace wgsl in "own" must be rejected loudly.
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(inlineOwnTemplate.Replace("{{WGSL}}", "")));
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(inlineOwnTemplate.Replace("{{WGSL}}", "   ")));

        // Real roof IRs (when scratch directory is present).
        var clayPath = Path.Combine(ScratchIrDir, "building_06_clay_roof_tiles.ir.json");
        if (File.Exists(clayPath))
        {
            var clayGraph = PatinaGraph.LoadIrFile(clayPath);
            Assert.True(clayGraph.OwnNodes.ContainsKey("own_clay_tiles_93b1117cbfc8"));
            var clayPlan = PatinaGraphPlanner.BuildPlan(clayGraph, 512);
            Assert.Contains(clayPlan.Steps, s => s.Node.Type == "own_clay_tiles_93b1117cbfc8");
        }

        var slatePath = Path.Combine(ScratchIrDir, "building_07_slate_roof_lauzes.ir.json");
        if (File.Exists(slatePath))
        {
            var slateGraph = PatinaGraph.LoadIrFile(slatePath);
            Assert.True(slateGraph.OwnNodes.ContainsKey("own_slate_lauzes_0915be00325e"));
            var slatePlan = PatinaGraphPlanner.BuildPlan(slateGraph, 512);
            Assert.Contains(slatePlan.Steps, s => s.Node.Type == "own_slate_lauzes_0915be00325e");
        }
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaFiltersMath_MatchesPythonReference_HostTablesAndPlanners()
    {
        // 1. palette: terrain_00_valais_cliff n25 _head_starts parity.
        Vector4[] t00Stops =
        [
            new(0.0f, 0.208636865f, 0.198069319f, 0.174647406f),
            new(0.25f, 0.266355604f, 0.254152089f, 0.223227963f),
            new(0.5f, 0.155926466f, 0.149959788f, 0.135633335f),
            new(0.75f, 0.309468925f, 0.291770637f, 0.254152089f),
            new(1.0f, 0.184474990f, 0.174647406f, 0.152926147f),
        ];
        var palTable = PatinaFiltersMath.BuildPaletteTable(t00Stops, 0.5f);
        double[] expectedHeads =
        [
            0.0006315030623227358,
            -0.021369637921452522,
            0.011039790697395802,
            -0.0010754343820735812,
            0.010773777961730957,
        ];
        Assert.Equal(expectedHeads.Length, palTable.Length);
        for (var i = 0; i < expectedHeads.Length; i++)
        {
            Assert.InRange(Math.Abs(palTable[i].X - (float)expectedHeads[i]), 0.0f, 1e-5f);
        }

        // 2. layout: terrain_04_asphalt n0 table parity (281 rows = 4,496 bytes).
        const string asphaltParts =
            "\ncurve 14 26 24 29 35 25 46 28 57 26 w=0.042 h=0.72\n" +
            "curve 35 25 39 34 37 43 w=0.036 h=0.50\n" +
            "curve 56 68 67 71 78 67 89 72 w=0.040 h=0.65\n" +
            "curve 8 76 17 80 27 77 w=0.036 h=0.52\n";
        var layoutTable = PatinaFiltersMath.BuildLayoutTable(asphaltParts, 100.0f, "both", 0.0f, 512, 512);
        Assert.Equal(281, layoutTable.Length);
        Assert.Equal(4496, layoutTable.Length * 16);
        Assert.Equal(4.0f, layoutTable[0].X);
        Assert.Equal(new Vector4(1.0f, 17.0f, 96.0f, 0.0f), layoutTable[1]);
        Assert.InRange(layoutTable[2].X, 0.7199f, 0.7201f);

        // Also test box, bar, poly, disc, row, cut, copies.
        const string allKindsParts = """
            box 0 0 64 32 h=0.4 c=#8a5b42
            bar 10 10 50 10 50 40 w=6 h=0.6 copies=2 dx=20 dy=0
            poly 80 10 110 10 95 40 h=0.5
            disc 32 80 r=8 p=dome h=0.7
            row 10 100 100 100 step=15 r=2 up=0.12
            cut box 16 16 32 32
            """;
        var allKindsTable = PatinaFiltersMath.BuildLayoutTable(allKindsParts, 128.0f, "none", 0.25f, 256, 256);
        Assert.Equal(7.0f, allKindsTable[0].X);
        Assert.Throws<PatinaIrException>(() => PatinaFiltersMath.BuildLayoutTable("", 128.0f, "none", 0.0f, 256, 256));
        Assert.Throws<PatinaIrException>(() => PatinaFiltersMath.BuildLayoutTable("box 0 0 10", 128.0f, "none", 0.0f, 256, 256));

        // 3. broken_plates.sizes: terrain_00_valais_cliff n0 at 512 (6 levels).
        var bpLevels = PatinaFiltersMath.BrokenPlatesSizes(0.28f, 0.008f, 3.6f, 1.0f, 0.4f, 512);
        Assert.Equal(6, bpLevels.Count);
        Assert.Equal((2, 2u, 1u, 1.0f), (bpLevels[0].Cells, bpLevels[0].Tries, bpLevels[0].First, bpLevels[0].Share));
        Assert.Equal((3, 3u, 9u, 0.8f), (bpLevels[1].Cells, bpLevels[1].Tries, bpLevels[1].First, bpLevels[1].Share));
        Assert.Equal((49, 3u, 2304u, 0.4f), (bpLevels[5].Cells, bpLevels[5].Tries, bpLevels[5].First, bpLevels[5].Share));
        Assert.InRange(bpLevels[5].Thick, 0.0525f, 0.0526f);

        // 4. cast_concrete.ties_at: building_04_board_concrete n0 (3x3 repeat -> 9 entries).
        var ccTies = PatinaFiltersMath.BuildCastConcreteTies([(0.5f, 0.5f)], 3, 3);
        Assert.Equal(9, ccTies.Length);
        Assert.InRange(Math.Abs(ccTies[0].X - 1.0f / 6.0f), 0.0f, 1e-6f);
        Assert.InRange(Math.Abs(ccTies[1].X - 0.5f), 0.0f, 1e-6f);
        Assert.InRange(Math.Abs(ccTies[2].X - 5.0f / 6.0f), 0.0f, 1e-6f);

        // 5. water_stains.plan_numbers: building_04_board_concrete n55 at 512.
        var wsPlan = PatinaFiltersMath.WaterStainsPlan(
            0.055f * 512, 0.26f * 512, 0.012f * 512, 0.5f, 0.5f, 0.5f, 512, 512);
        Assert.Equal(18, wsPlan.F);
        Assert.Equal(3, wsPlan.Ly);
        Assert.Equal(83, wsPlan.G);
        Assert.InRange(wsPlan.SpreadX, 2.347f, 2.348f);
        Assert.InRange(wsPlan.SpreadY, 2.044f, 2.045f);

        // 6. planks.stagger_step + JfaSteps/BoxSteps.
        Assert.Equal(338u, PatinaFiltersMath.PlanksStaggerStep(0.33f));
        Assert.Equal(512u, PatinaFiltersMath.PlanksStaggerStep(0.5f));
        Assert.Equal([1, 256, 128, 64, 32, 16, 8, 4, 2, 1, 2, 1], PatinaMaterialEvaluator.JfaSteps(512));
        Assert.Equal([128, 64, 32, 16, 8, 4, 2, 1, 128, 64, 32, 16, 8, 4, 2, 1], PatinaMaterialEvaluator.BoxSteps(512));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void Dxc_CompilesAllCutP2aPatinaShaders_Sm66_ZeroWarnings()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders", "Patina");
        Assert.True(Directory.Exists(shaderDir), $"Patina shader directory not found at '{shaderDir}'.");

        var expectedEntries = new (string FileName, string[] EntryPoints)[]
        {
            ("PatinaBlur.cs.hlsl", ["BlurAxis", "BlurDown", "BlurUp"]),
            ("PatinaJfa.cs.hlsl", ["JfaInit", "JfaStep"]),
            ("PatinaPieceMark.cs.hlsl", ["MasonryMark", "StoneMark", "MasonryBox"]),
            ("PatinaExposure.cs.hlsl", ["Exposure"]),
            ("PatinaAnisoNoise.cs.hlsl", ["main"]),
            ("PatinaPalette.cs.hlsl", ["main"]),
            ("PatinaCurvatureCavity.cs.hlsl", ["CurvatureCombine", "CavityCombine"]),
            ("PatinaWaterStains.cs.hlsl", ["WaterFall", "WaterStains"]),
            ("PatinaCrackOpen.cs.hlsl", ["CrackSeed", "CrackBend", "CrackOpen"]),
            ("PatinaLayout.cs.hlsl", ["main"]),
            ("PatinaPlanks.cs.hlsl", ["main"]),
            ("PatinaBrokenPlates.cs.hlsl", ["Start", "Size", "Out"]),
            ("PatinaCastConcrete.cs.hlsl", ["main"]),
        };

        // Shared header files consumed by P2a/P2b/P2c must exist as *.hlsl (not *.hlsli).
        Assert.True(File.Exists(Path.Combine(shaderDir, "PatinaDetailExt.hlsl")));
        Assert.True(File.Exists(Path.Combine(shaderDir, "PatinaWater.hlsl")));

        var compiler = new DxcShaderCompiler();
        foreach (var (fileName, entryPoints) in expectedEntries)
        {
            var fullPath = Path.Combine(shaderDir, fileName);
            Assert.True(File.Exists(fullPath), $"Missing Cut P2a shader '{fullPath}'.");
            foreach (var entry in entryPoints)
            {
                var source = File.ReadAllText(fullPath);
                var dxil = compiler.CompileSource(source, fullPath, entry, DxcShaderCompiler.DefaultComputeProfile, shaderDir);
                Assert.True(dxil.Length > 0, $"Empty DXIL for {fileName}:{entry}.");
            }
        }
    }
}

[Collection("D3D12Gpu")]
public sealed class CutP2aPatinaGpuTests
{
    private const string ScratchIrDir =
        @"C:\Users\Meta\.gemini\antigravity\brain\bce32449-bd3d-45f4-b329-9c277c652fb6\scratch\patina-ir";

    private const string Terrain00ExportDir =
        @"F:\Temp\patina-export\terrain_00_valais_cliff";

    private readonly ITestOutputHelper output;

    public CutP2aPatinaGpuTests(ITestOutputHelper output) => this.output = output;

    [Fact]
    [Trait("Category", "Gpu")]
    public void Evaluate_AllCutP2aNodes_BlurAlpha_LargeTableCache_AndUnknownOwnThrows_ZeroGbvErrors()
    {
        const int res = 128;

        // Exercises all 10 Cut P2a nodes in one material graph + palette(id=) + water_stains(source=).
        const string allP2aIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 42,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "aniso_noise", "version": 1, "params": { "scale": [4, 32], "octaves": 3, "gain": 0.5, "seed": 1 }, "inputs": {} },
                { "id": "n1", "type": "planks", "version": 3, "params": { "count": [2, 6], "direction": "y", "stagger": 0.5, "wear": 0.3, "seed": 2 }, "inputs": {} },
                { "id": "n2", "type": "broken_plates", "version": 1, "params": { "size": 0.25, "smallest": 0.02, "seed": 3 }, "inputs": {} },
                { "id": "n3", "type": "cast_concrete", "version": 1, "params": { "size": 0.01, "holes": 0.5, "ties": [[0.5, 0.5]], "repeat": [2, 2], "joints": 1, "seed": 4 }, "inputs": {} },
                { "id": "n4", "type": "layout", "version": 1, "params": { "parts": "box 8 8 56 56 h=0.6\ncurve 10 80 40 90 70 80 110 95 w=4 h=0.5\ndisc 96 32 r=12 h=0.7\nrow 16 110 112 110 step=16 r=2", "units": 128, "wrap": "both", "edge": 0.5, "rim": 0.01 }, "inputs": {} },
                { "id": "n5", "type": "crack_open", "version": 1, "params": { "width": 0.006, "crumb": 0.01, "reach": 0.08, "web": 0.5, "taper": 0.04, "seed": 5 }, "inputs": { "line": "n4.height" } },
                { "id": "n6", "type": "curvature", "version": 1, "params": { "radius": 0.02, "strength": 15.0 }, "inputs": { "height": "n2.height" } },
                { "id": "n7", "type": "cavity", "version": 1, "params": { "radius": 0.02, "strength": 8.0 }, "inputs": { "height": "n2.height" } },
                { "id": "n8", "type": "water_stains", "version": 1, "params": { "length": 0.3, "strength": 0.6, "seed": 6 }, "inputs": { "source": "n3.drips", "surface": "n3.tone" } },
                { "id": "n9", "type": "palette", "version": 1, "params": { "colors": [[0.0, 0.2, 0.15, 0.1], [0.5, 0.5, 0.4, 0.3], [1.0, 0.7, 0.65, 0.6]], "size": 0.2, "seed": 7 }, "inputs": { "id": "n1.id" } },
                { "id": "n10", "type": "palette", "version": 1, "params": { "colors": [[0.0, 0.1, 0.1, 0.1], [1.0, 0.8, 0.8, 0.8]], "size": 0.25, "seed": 8 }, "inputs": {} },
                { "id": "n11", "type": "water_stains", "version": 1, "params": { "length": 0.25, "strength": 0.5, "seed": 9 }, "inputs": {} },
                { "id": "n12", "type": "mix", "version": 1, "params": {}, "inputs": { "a": "n9.color", "b": "n10.color", "t": "n8.out" } },
                { "id": "n13", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n6.convex", "b": "n7.out" } },
                { "id": "n14", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n0.out", "b": "n5.height" } },
                { "id": "n15", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n14.out", "b": "n11.out" } },
                { "id": "n16", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n15.out", "b": "n13.out" } },
                { "id": "n17", "type": "const_gray", "version": 1, "params": { "value": 0.75 }, "inputs": {} },
                { "id": "n18", "type": "surface", "version": 1, "params": {}, "inputs": { "albedo": "n12.out", "roughness": "n17.out", "height": "n16.out" } },
                { "id": "n19", "type": "material", "version": 1, "params": { "relief": 0.02, "wrap": true, "ao_radius": 0.05 }, "inputs": { "stack": "n18.out" } }
              ],
              "outputs": {}
            }
            """;

        var graph = PatinaGraph.LoadIrJson(allP2aIr);
        using var device = FensalirDevice.CreateHeadless((uint)res, (uint)res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);

        Assert.Equal(0, bindless.LiveResourceCount);

        using (var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount))
        {
            int liveDuringEval;
            using (var instance = evaluator.CreateInstance(graph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true))
            {
                var slot0 = frameRing.BeginFrame();
                evaluator.BeginFrame(slot0.Index);
                PatinaEvalStats stats;
                using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot0.DirectAllocator))
                {
                    stats = evaluator.Evaluate(cmd, slot0.Index, instance);
                    var liveBeforeLargeTable = bindless.LiveResourceCount;

                    // Verify LargeTableCache miss allocates +1 SRV and hit reuses it with 0 extra SRVs.
                    var buildCalls = 0;
                    var srv1 = evaluator.GetOrUploadLargeTableForTest(cmd, slot0.Index, instance, "test_large", () =>
                    {
                        buildCalls++;
                        return new Vector4[256];
                    });
                    Assert.Equal(liveBeforeLargeTable + 1, bindless.LiveResourceCount);
                    var srv2 = evaluator.GetOrUploadLargeTableForTest(cmd, slot0.Index, instance, "test_large", () =>
                    {
                        buildCalls++;
                        return new Vector4[256];
                    });
                    Assert.Equal(1, buildCalls);
                    Assert.Equal(srv1.Index, srv2.Index);
                    Assert.Equal(liveBeforeLargeTable + 1, bindless.LiveResourceCount);
                    Assert.Single(instance.LargeTableCache);

                    liveDuringEval = bindless.LiveResourceCount;
                    cmd.Close();
                    device.DirectQueue.ExecuteCommandList(cmd);
                }
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();

                Assert.True(stats.ExecutedSteps > 0);
                var alb = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
                AssertHasVariance(alb, 4, 0, "AllP2a.Albedo.R");
            }

            // instance.Dispose() must free all Outputs + CachedOutputs + LargeTableCache SRVs.
            var liveAfterInstanceDispose = bindless.LiveResourceCount;
            Assert.True(
                liveAfterInstanceDispose < liveDuringEval,
                $"Expected instance.Dispose() to release instance & LargeTableCache descriptors ({liveAfterInstanceDispose} < {liveDuringEval}).");

            // BeginFrame resets frameSlices[0].transientSrvs (ctx + small tables) down to just evaluator's texturePool + ParamsByteSrvs.
            evaluator.BeginFrame(0);
            var liveAfterFrameReset = bindless.LiveResourceCount;
            Assert.True(
                liveAfterFrameReset <= liveAfterInstanceDispose,
                $"Expected BeginFrame(0) to release transient slice SRVs ({liveAfterFrameReset} <= {liveAfterInstanceDispose}).");

            // Verify PatinaBlur outCh=4 preserves alpha != 1.0f without leaking descriptors.
            VerifyBlurPreservesAlpha4(device, frameRing, bindless);
            Assert.Equal(liveAfterFrameReset, bindless.LiveResourceCount);

            // Verify unknown own_* node throws NotSupportedException loudly.
            const string unknownOwnIr = """
                {
                  "patina_ir": 1,
                  "kind": "material",
                  "seed": 1,
                  "wrap": true,
                  "own": {
                    "own_unknown_shader_123456789abc": {
                      "inputs": {},
                      "outputs": { "height": "Gray" },
                      "wgsl": "// unknown"
                    }
                  },
                  "nodes": [
                    { "id": "n0", "type": "own_unknown_shader_123456789abc", "version": 1, "params": { "numbers": [100.0], "seed": 0 }, "inputs": {} }
                  ],
                  "outputs": { "height": "n0.height" }
                }
                """;
            var unknownGraph = PatinaGraph.LoadIrJson(unknownOwnIr);
            using (var unknownInst = evaluator.CreateInstance(unknownGraph, 64))
            {
                var slotU = frameRing.BeginFrame();
                evaluator.BeginFrame(slotU.Index);
                using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slotU.DirectAllocator))
                {
                    Assert.Throws<NotSupportedException>(() => evaluator.Evaluate(cmd, slotU.Index, unknownInst));
                    cmd.Close();
                }
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();
            }

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
        }

        // After evaluator.Dispose() (texturePool + ParamsByteSrvs freed), zero bindless descriptors remain live.
        Assert.Equal(0, bindless.LiveResourceCount);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Evaluate_Terrain00ValaisCliff_LiveGpu_AndParityVsReferenceExport_ZeroGbvErrors()
    {
        var irPath = Path.Combine(ScratchIrDir, "terrain_00_valais_cliff.ir.json");
        if (!File.Exists(irPath))
        {
            return;
        }

        const int res = 1024;
        var graph = PatinaGraph.LoadIrFile(irPath, normalConvention: PatinaNormalConvention.OpenGl);
        using var device = FensalirDevice.CreateHeadless((uint)res, (uint)res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);

        using (var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount))
        using (var instance = evaluator.CreateInstance(graph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true))
        {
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
            var albedo = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
            var normal = ReadbackTextureRgba8(device, frameRing, instance.Outputs.NormalChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
            var normalLast = ReadbackTextureRgba8(device, frameRing, instance.Outputs.NormalChannel.Resource, Format.R8G8B8A8_UNorm, 1u, 1u, instance.Outputs.MipCount - 1u);
            var mr = ReadbackTextureRgba8(device, frameRing, instance.Outputs.MetallicRoughnessChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
            var occ = ReadbackTextureR8(device, frameRing, instance.Outputs.OcclusionChannel.Resource, (uint)res, (uint)res, 0u);
            var height = ReadbackTextureR16(device, frameRing, instance.Outputs.HeightChannel.Resource, (uint)res, (uint)res, 0u);

            AssertHasVariance(albedo, 4, 0, "Terrain00.Albedo");
            AssertHasVariance(normal, 4, 0, "Terrain00.Normal");
            AssertHasVariance(mr, 4, 1, "Terrain00.Roughness");
            AssertHasVariance(occ, 1, 0, "Terrain00.Occlusion");
            AssertHasVariance(height, "Terrain00.Height");

            // ORM.R must match Occlusion within 1 LSB.
            for (var i = 0; i < res * res; i++)
            {
                Assert.InRange(Math.Abs(mr[i * 4 + 0] - occ[i]), 0, 1);
            }

            // Unit-length normal on final mip N-1 (1x1) + OpenGL tangent handedness vs Height gradient.
            var lastNx = normalLast[0] / 255.0f * 2.0f - 1.0f;
            var lastNy = normalLast[1] / 255.0f * 2.0f - 1.0f;
            var lastNz = normalLast[2] / 255.0f * 2.0f - 1.0f;
            var lastLen = MathF.Sqrt(lastNx * lastNx + lastNy * lastNy + lastNz * lastNz);
            Assert.InRange(lastLen, 0.96f, 1.04f);

            var (corrGlX, corrGlY) = MeasureOpenGlNormalHandedness(normal, height, res);
            Assert.True(corrGlX > 0.7f, $"Expected OpenGL tangent normal X vs -dH/dx correlation > 0.7, got {corrGlX:F4}");
            Assert.True(corrGlY > 0.7f, $"Expected OpenGL tangent normal Y (+Y up) vs +dH/dy correlation > 0.7, got {corrGlY:F4}");

            // Periodic X/Y wrap seam check on Albedo and Height.
            var (seamXAlb, seamYAlb, intDxAlb, intDyAlb) = MeasurePeriodicSeamAndInteriorRgba8(albedo, res);
            Assert.True(seamXAlb <= MathF.Max(intDxAlb * 1.5f, 2.0f), $"Albedo X seam too high: {seamXAlb:F2} vs interior {intDxAlb:F2}");
            Assert.True(seamYAlb <= MathF.Max(intDyAlb * 1.5f, 2.0f), $"Albedo Y seam too high: {seamYAlb:F2} vs interior {intDyAlb:F2}");

            var (seamXH, seamYH, intDxH, intDyH) = MeasurePeriodicSeamAndInteriorU16(height, res);
            Assert.True(seamXH <= MathF.Max(intDxH * 1.5f, 1e-4f), $"Height X seam too high: {seamXH:F5} vs interior {intDxH:F5}");
            Assert.True(seamYH <= MathF.Max(intDyH * 1.5f, 1e-4f), $"Height Y seam too high: {seamYH:F5} vs interior {intDyH:F5}");

            var summary = $"terrain_00_valais_cliff @1024 OpenGL handedness=({corrGlX:F3}, {corrGlY:F3}) seamRatioAlb=({seamXAlb / MathF.Max(intDxAlb, 1e-6f):F2}, {seamYAlb / MathF.Max(intDyAlb, 1e-6f):F2}) seamRatioH=({seamXH / MathF.Max(intDxH, 1e-6f):F2}, {seamYH / MathF.Max(intDyH, 1e-6f):F2})";
            output.WriteLine(summary);

            if (Directory.Exists(Terrain00ExportDir))
            {
                var albRef = LoadPngRgba8(Path.Combine(Terrain00ExportDir, "terrain_00_valais_cliff_albedo.png"), res, res);
                var nrmRef = LoadPngRgba8(Path.Combine(Terrain00ExportDir, "terrain_00_valais_cliff_normal.png"), res, res);
                var rghRef = LoadPngRgba8(Path.Combine(Terrain00ExportDir, "terrain_00_valais_cliff_roughness.png"), res, res);
                var metRef = LoadPngRgba8(Path.Combine(Terrain00ExportDir, "terrain_00_valais_cliff_metallic.png"), res, res);
                var occRef = LoadPngRgba8(Path.Combine(Terrain00ExportDir, "terrain_00_valais_cliff_ao.png"), res, res);
                var hgtRef = LoadPngRgba8(Path.Combine(Terrain00ExportDir, "terrain_00_valais_cliff_height.png"), res, res);

                var (maeAlb, corrAlb) = CompareRgb(albedo, albRef);
                var (maeNrm, corrNrm) = CompareRgb(normal, nrmRef);
                var (maeRgh, corrRgh) = CompareChannelVsPngR(mr, stride: 4, channel: 1, rghRef);
                var (maeMet, _) = CompareChannelVsPngR(mr, stride: 4, channel: 2, metRef);
                var (maeOcc, corrOcc) = CompareChannelVsPngR(occ, stride: 1, channel: 0, occRef);
                var (maeHgt, corrHgt) = CompareU16VsPngR(height, hgtRef);

                var parityLine = $"Parity vs patina-export: albedo=(MAE={maeAlb:F4}, corr={corrAlb:F4}) normal=(MAE={maeNrm:F4}, corr={corrNrm:F4}) roughness=(MAE={maeRgh:F4}, corr={corrRgh:F4}) metallic=(MAE={maeMet:F4}) ao=(MAE={maeOcc:F4}, corr={corrOcc:F4}) height=(MAE={maeHgt:F4}, corr={corrHgt:F5})";
                output.WriteLine(parityLine);
                Console.WriteLine(parityLine);

                Assert.True(maeAlb < 0.025f && corrAlb > 0.90f, $"Terrain00 Albedo parity failed: MAE={maeAlb:F4}, corr={corrAlb:F4}");
                Assert.True(maeNrm < 0.025f && corrNrm > 0.98f, $"Terrain00 Normal parity failed: MAE={maeNrm:F4}, corr={corrNrm:F4}");
                Assert.True(maeRgh < 0.025f && corrRgh > 0.93f, $"Terrain00 Roughness parity failed: MAE={maeRgh:F4}, corr={corrRgh:F4}");
                Assert.True(maeMet < 0.005f, $"Terrain00 Metallic parity failed: MAE={maeMet:F4}");
                Assert.True(maeOcc < 0.025f && corrOcc > 0.95f, $"Terrain00 AO parity failed: MAE={maeOcc:F4}, corr={corrOcc:F4}");
                Assert.True(maeHgt < 0.025f && corrHgt > 0.995f, $"Terrain00 Height parity failed: MAE={maeHgt:F4}, corr={corrHgt:F5}");
            }

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
        }

        Assert.Equal(0, bindless.LiveResourceCount);
    }

    private static void VerifyBlurPreservesAlpha4(FensalirDevice device, FrameRing frameRing, BindlessHeap bindless)
    {
        const uint res = 32u;
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders", "Patina");
        var compiler = new DxcShaderCompiler();
        var bytecode = compiler.LoadOrCompile(Path.Combine(shaderDir, "PatinaBlur.cs.hlsl"), "BlurAxis", DxcShaderCompiler.DefaultComputeProfile);
        using var pso = device.Device.CreateComputePipelineState(new ComputePipelineStateDescription
        {
            RootSignature = bindless.RootSignature,
            ComputeShader = bytecode.ToArray(),
        });

        using var srcRes = device.Device.CreateCommittedResource(HeapType.Default, ResourceDescription.Texture2D(Format.R32G32B32A32_Float, res, res, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess), ResourceStates.CopyDest);
        using var dstRes = device.Device.CreateCommittedResource(HeapType.Default, ResourceDescription.Texture2D(Format.R32G32B32A32_Float, res, res, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess), ResourceStates.UnorderedAccess);
        var srcTracked = new D3D12TrackedResource(srcRes, ResourceStates.CopyDest, "PatinaBlur4.Src", ownsResource: false);
        var dstTracked = new D3D12TrackedResource(dstRes, ResourceStates.UnorderedAccess, "PatinaBlur4.Dst", ownsResource: false);

        var rowPitch = ((res * 16u) + 255u) & ~255u;
        var total = (ulong)rowPitch * res;
        using var upload = device.Device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(total), ResourceStates.GenericRead);
        var mapped = upload.Map<byte>(0, (int)total);
        try
        {
            for (var y = 0; y < (int)res; y++)
            {
                var row = MemoryMarshal.Cast<byte, Vector4>(mapped.Slice(y * (int)rowPitch, (int)res * 16));
                for (var x = 0; x < (int)res; x++)
                {
                    row[x] = new Vector4(0.25f, 0.5f, 0.75f, 0.37f);
                }
            }
        }
        finally { upload.Unmap(0, null); }

        var srcSrv = bindless.AllocateSrv(srcRes, new ShaderResourceViewDescription
        {
            Format = Format.R32G32B32A32_Float,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        });
        var dstUav = bindless.AllocateUav(dstRes, null, new UnorderedAccessViewDescription
        {
            Format = Format.R32G32B32A32_Float,
            ViewDimension = UnorderedAccessViewDimension.Texture2D,
            Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
        });
        using var ring = new D3D12UploadRing(device.Device, 4096, "PatinaBlur4.Ring");
        var ctxAlloc = ring.WriteConstant(new PatinaCtxGpu { SizeX = res, SizeY = res, Wrap = 1u });
        var ctxStride = (uint)Marshal.SizeOf<PatinaCtxGpu>();
        var ctxSrv = bindless.AllocateSrv(ring.Resource, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = (ulong)(ctxAlloc.OffsetBytes / ctxStride), NumElements = 1u, StructureByteStride = ctxStride },
        });
        var weightAlloc = ring.WriteArray<float>([1.0f]);
        var tableSrv = bindless.AllocateSrv(ring.Resource, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = (ulong)(weightAlloc.OffsetBytes / 4), NumElements = 1u, StructureByteStride = 4u },
        });
        var paramsAlloc = ring.WriteConstant(new BlurParams4(1, 0, 0, 0, 4u, 0u, 0f, 0f, Vector4.Zero));
        var paramsSrv = bindless.AllocateSrv(ring.Resource, new ShaderResourceViewDescription
        {
            Format = Format.R32_Typeless,
            ViewDimension = ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = (uint)(ring.CapacityBytes / 4), Flags = BufferShaderResourceViewFlags.Raw },
        });

        try
        {
            var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R32G32B32A32_Float, res, res, 1, rowPitch) };
            var slot = frameRing.BeginFrame();
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
            {
                cmd.CopyTextureRegion(new TextureCopyLocation(srcRes, 0), 0, 0, 0, new TextureCopyLocation(upload, fp), null);
                srcTracked.Transition(cmd, ResourceStates.NonPixelShaderResource);
                bindless.Bind(cmd);
                cmd.SetComputeRootSignature(bindless.RootSignature);
                cmd.SetPipelineState(pso);
                var rc = new uint[23];
                rc[0] = ctxSrv.Index;
                rc[1] = paramsSrv.Index;
                rc[2] = (uint)paramsAlloc.OffsetBytes;
                rc[3] = tableSrv.Index;
                rc[4] = srcSrv.Index;
                rc[10] = dstUav.Index;
                for (uint i = 0; i < (uint)rc.Length; i++)
                {
                    cmd.SetComputeRoot32BitConstant(0, rc[i], i);
                }
                cmd.Dispatch(res / 8u, res / 8u, 1u);
                dstTracked.Transition(cmd, ResourceStates.CopySource);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            using var rb = device.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(total), ResourceStates.CopyDest);
            var slotRb = frameRing.BeginFrame();
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slotRb.DirectAllocator))
            {
                cmd.CopyTextureRegion(new TextureCopyLocation(rb, fp), 0, 0, 0, new TextureCopyLocation(dstRes, 0), null);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var span = rb.Map<byte>(0, (int)total);
            try
            {
                var firstRow = MemoryMarshal.Cast<byte, Vector4>(span[..((int)res * 16)]);
                Assert.InRange(firstRow[0].W, 0.369f, 0.371f);
            }
            finally { rb.Unmap(0, null); }
        }
        finally
        {
            bindless.Free(paramsSrv);
            bindless.Free(tableSrv);
            bindless.Free(ctxSrv);
            bindless.Free(dstUav);
            bindless.Free(srcSrv);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct BlurParams4(int Ax, int Ay, int Radius, int Factor, uint OutCh, uint HasConst, float P0, float P1, Vector4 ConstSrc);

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
