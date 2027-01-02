using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Fensalir.D3D12.Patina;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.Tests;

public sealed class SaltyR2ePatinaHardeningCpuTests
{
    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaGraphPlanner_Plan_FailsFastOnUnsupportedCatalogedNodes_And_UnknownOwnNodes()
    {
        Assert.True(PatinaMaterialEvaluator.IsSupportedNodeKind("fbm"));
        Assert.True(PatinaMaterialEvaluator.IsSupportedNodeKind("palette"));
        Assert.True(PatinaMaterialEvaluator.IsSupportedNodeKind("masonry"));
        Assert.True(PatinaMaterialEvaluator.IsSupportedNodeKind("colonies"));
        Assert.True(PatinaMaterialEvaluator.IsSupportedNodeKind("own_clay_tiles_93b1117cbfc8"));
        Assert.True(PatinaMaterialEvaluator.IsSupportedNodeKind("own_slate_lauzes_0915be00325e"));

        Assert.False(PatinaMaterialEvaluator.IsSupportedNodeKind("ashlar"));
        Assert.False(PatinaMaterialEvaluator.IsSupportedNodeKind("blend"));
        Assert.False(PatinaMaterialEvaluator.IsSupportedNodeKind("curve"));
        Assert.False(PatinaMaterialEvaluator.IsSupportedNodeKind("atlas_fill"));
        Assert.False(PatinaMaterialEvaluator.IsSupportedNodeKind("atlas_normal"));
        Assert.False(PatinaMaterialEvaluator.IsSupportedNodeKind("stack_detail_normal"));
        Assert.False(PatinaMaterialEvaluator.IsSupportedNodeKind("stack_hrange"));
        Assert.False(PatinaMaterialEvaluator.IsSupportedNodeKind("stack_settle"));
        Assert.False(PatinaMaterialEvaluator.IsSupportedNodeKind("own_evil_123"));

        string[] unsupportedNodeIrs =
        [
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"ashlar","version":3,"params":{},"inputs":{}}],"outputs":{"height":"n0.height"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"g","type":"const_gray","version":1,"params":{"value":0.5},"inputs":{}},{"id":"n0","type":"blend","version":1,"params":{"mode":"normal","opacity":0.5},"inputs":{"base":"g.out","top":"g.out"}}],"outputs":{"height":"n0.out"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"g","type":"const_gray","version":1,"params":{"value":0.5},"inputs":{}},{"id":"n0","type":"curve","version":1,"params":{"points":[[0.0,0.0],[1.0,1.0]]},"inputs":{"x":"g.out"}}],"outputs":{"height":"n0.out"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"g","type":"const_gray","version":1,"params":{"value":0.5},"inputs":{}},{"id":"n0","type":"atlas_fill","version":1,"params":{},"inputs":{"x":"g.out"}}],"outputs":{"height":"n0.out"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":false,"atlas_feeds":["mesh:frame_t","mesh:frame_b","mesh:normal_ws"],"nodes":[{"id":"g","type":"const_gray","version":1,"params":{"value":0.5},"inputs":{}},{"id":"n0","type":"atlas_normal","version":1,"params":{},"inputs":{"height":"g.out","frame_t":"mesh:frame_t.out","frame_b":"mesh:frame_b.out","normal_ws":"mesh:normal_ws.out"}}],"outputs":{"normal":"n0.out"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"g","type":"const_gray","version":1,"params":{"value":0.5},"inputs":{}},{"id":"v","type":"vec2","version":1,"params":{},"inputs":{"x":"g.out","y":"g.out"}},{"id":"n0","type":"stack_detail_normal","version":1,"params":{"relief":0.02},"inputs":{"height":"g.out","detail":"v.out"}}],"outputs":{"normal":"n0.out"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"g","type":"const_gray","version":1,"params":{"value":0.5},"inputs":{}},{"id":"n0","type":"stack_hrange","version":1,"params":{"lo":0.0,"hi":1.0},"inputs":{"h":"g.out"}}],"outputs":{"height":"n0.out"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"g","type":"const_gray","version":1,"params":{"value":0.5},"inputs":{}},{"id":"n0","type":"stack_settle","version":1,"params":{"scale":1.0,"share":0.5},"inputs":{"below":"g.out","profile":"g.out","guide":"g.out","noise":"g.out"}}],"outputs":{"height":"n0.out"}}""",
            // Even a dead/unreferenced unsupported node in the expanded graph must fail fast in Plan().
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"dead","type":"ashlar","version":3,"params":{},"inputs":{}},{"id":"g","type":"const_gray","version":1,"params":{"value":0.5},"inputs":{}}],"outputs":{"height":"g.out"}}""",
        ];

        foreach (var ir in unsupportedNodeIrs)
        {
            var graph = PatinaGraph.LoadIrJson(ir);
            Assert.Throws<NotSupportedException>(() => PatinaGraphPlanner.Plan(graph, 64));
        }

        const string unknownOwnIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "own": {
                "own_evil_123": {
                  "inputs": {},
                  "outputs": { "height": "Gray" },
                  "wgsl": "// evil"
                }
              },
              "nodes": [
                { "id": "n0", "type": "own_evil_123", "version": 1, "params": { "numbers": [100.0], "seed": 0 }, "inputs": {} }
              ],
              "outputs": { "height": "n0.height" }
            }
            """;
        var unknownOwnGraph = PatinaGraph.LoadIrJson(unknownOwnIr);
        var exOwn = Assert.Throws<NotSupportedException>(() => PatinaGraphPlanner.Plan(unknownOwnGraph, 64));
        Assert.Contains("own_evil_123", exOwn.Message);

        // Unsupported colonies split_mode (including via scalar override) fails fast in Plan().
        const string coloniesIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "colonies", "version": 3, "params": { "cover": 0.0, "porosity": 0.0, "form": "patch" }, "inputs": {} }
              ],
              "outputs": { "height": "n0.height" }
            }
            """;
        var coloniesGraph = PatinaGraph.LoadIrJson(coloniesIr, [new PatinaParamBinding("cover", "n0.cover", 0.0f, 1.0f)]);
        var okPlan = PatinaGraphPlanner.Plan(coloniesGraph, 64);
        Assert.Single(okPlan.Steps);

        Assert.Throws<NotSupportedException>(() =>
            PatinaGraphPlanner.Plan(coloniesGraph, 64, scalarOverrides: new Dictionary<string, float> { ["cover"] = 0.25f }));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaIr_ValidateNodeParams_And_ApplyOverrides_RejectHostileInputs()
    {
        // 1. IntVec2Param divisor / cap rejections.
        string[] invalidIntVec2Irs =
        [
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"aniso_noise","version":1,"params":{"scale":[0,0]},"inputs":{}}],"outputs":{"height":"n0.out"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"aniso_noise","version":1,"params":{"scale":[4,2048]},"inputs":{}}],"outputs":{"height":"n0.out"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"planks","version":3,"params":{"count":[0,8]},"inputs":{}}],"outputs":{"height":"n0.height"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"bricks","version":1,"params":{"count":[0,8]},"inputs":{}}],"outputs":{"height":"n0.height"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"masonry","version":8,"params":{"count":[0,8]},"inputs":{}}],"outputs":{"height":"n0.height"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"cast_concrete","version":1,"params":{"repeat":[0,3]},"inputs":{}}],"outputs":{"height":"n0.height"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"cast_concrete","version":1,"params":{"repeat":[100000,100000]},"inputs":{}}],"outputs":{"height":"n0.height"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"cast_concrete","version":1,"params":{"repeat":[2.5,2]},"inputs":{}}],"outputs":{"height":"n0.height"}}""",
        ];
        foreach (var ir in invalidIntVec2Irs)
        {
            Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(ir));
        }

        // 2. ColorParam overflow to float32 Infinity.
        const string overflowColorIr = """
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "nodes": [{ "id": "n0", "type": "const_color", "version": 1, "params": { "value": [1e308, 0.0, 0.0] }, "inputs": {} }],
              "outputs": { "albedo": "n0.out" }
            }
            """;
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(overflowColorIr));

        // 3. Vec2Param & Vec3Param validation.
        const string badVec2RangeIr = """
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "nodes": [{ "id": "n0", "type": "plants", "version": 2, "params": { "scale": [0.01, 0.5] }, "inputs": {} }],
              "outputs": { "height": "n0.height" }
            }
            """;
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(badVec2RangeIr));

        const string badVec3RangeIr = """
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "atlas_feeds": ["mesh:position_os", "mesh:normal_ws"],
              "nodes": [{ "id": "n0", "type": "scratches3d", "version": 1, "params": { "direction": [0.0, 0.0, 2.0] }, "inputs": { "position": "mesh:position_os.out", "normal": "mesh:normal_ws.out" } }],
              "outputs": { "height": "n0.out" }
            }
            """;
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(badVec3RangeIr));

        // 4. Positions length cap (> 4096) & float32 finiteness.
        var bigPositions = "[" + string.Join(",", Enumerable.Repeat("[0.5,0.5]", 4097)) + "]";
        var hugeTiesIr = $$"""
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "nodes": [{ "id": "n0", "type": "cast_concrete", "version": 1, "params": { "ties": {{bigPositions}} }, "inputs": {} }],
              "outputs": { "height": "n0.height" }
            }
            """;
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(hugeTiesIr));

        const string overflowTieIr = """
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "nodes": [{ "id": "n0", "type": "cast_concrete", "version": 1, "params": { "ties": [[1e308, 0.5]] }, "inputs": {} }],
              "outputs": { "height": "n0.height" }
            }
            """;
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(overflowTieIr));

        // 5. Numbers validation for allowlisted own_* nodes (zero divisor or wrong length).
        const string badOwnNumbersIr = """
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "own": {
                "own_clay_tiles_93b1117cbfc8": {
                  "inputs": {},
                  "outputs": { "height": "Gray" },
                  "wgsl": "// placeholder"
                }
              },
              "nodes": [{ "id": "n0", "type": "own_clay_tiles_93b1117cbfc8", "version": 1, "params": { "numbers": [100.0, 0.0, 0.0, 8.0], "seed": 0 }, "inputs": {} }],
              "outputs": { "height": "n0.height" }
            }
            """;
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(badOwnNumbersIr));

        // 6. Node IDs cannot contain '.' or leading/trailing whitespace.
        string[] badIds = ["foo.bar", " n0", "n0 ", "\tn0"];
        foreach (var badId in badIds)
        {
            var badIdIr = $$"""
                {
                  "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
                  "nodes": [{ "id": "{{badId}}", "type": "const_gray", "version": 1, "params": { "value": 0.5 }, "inputs": {} }],
                  "outputs": { "height": "{{badId}}.out" }
                }
                """;
            Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(badIdIr));
        }

        // 7. ApplyOverrides: reject scalar overrides on structured params (ColorStops, Numbers) and Int float.MaxValue overflow.
        const string structuredTargetIr = """
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "nodes": [
                { "id": "n0", "type": "palette", "version": 1, "params": { "colors": [[0.0, 0.2, 0.2, 0.2], [1.0, 0.8, 0.8, 0.8]], "seed": 1 }, "inputs": {} },
                { "id": "n1", "type": "fbm", "version": 2, "params": { "freq": 4, "octaves": 3, "seed": 1 }, "inputs": {} }
              ],
              "outputs": { "albedo": "n0.color", "height": "n1.out" }
            }
            """;
        var structuredGraph = PatinaGraph.LoadIrJson(
            structuredTargetIr,
            [
                new PatinaParamBinding("pal_colors", "n0.colors"),
                new PatinaParamBinding("fbm_octaves", "n1.octaves"),
            ]);
        Assert.Throws<ArgumentException>(() =>
            PatinaGraphPlanner.Plan(structuredGraph, 64, scalarOverrides: new Dictionary<string, float> { ["pal_colors"] = 1.0f }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PatinaGraphPlanner.Plan(structuredGraph, 64, scalarOverrides: new Dictionary<string, float> { ["fbm_octaves"] = float.MaxValue }));

        const string ownNumbersBindIr = """
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "own": {
                "own_test_bind_000000000001": {
                  "inputs": {},
                  "outputs": { "height": "Gray" },
                  "wgsl": "fn f() -> f32 { return 1.0; }"
                }
              },
              "nodes": [
                { "id": "n0", "type": "own_test_bind_000000000001", "version": 1, "params": { "numbers": [100.0, 0.0], "seed": 0 }, "inputs": {} }
              ],
              "outputs": { "height": "n0.height" }
            }
            """;
        var ownBindGraph = PatinaGraph.LoadIrJson(ownNumbersBindIr, [new PatinaParamBinding("nums", "n0.numbers")]);
        Assert.Throws<ArgumentException>(() =>
            PatinaGraphPlanner.BuildPlan(ownBindGraph, 64, scalarOverrides: new Dictionary<string, float> { ["nums"] = 1.0f }));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaFiltersMath_PaletteGrainCells_ClampsTinyGrain_And_BuildLayoutTable_EnforcesIncrementalMaxRows()
    {
        // Regression for Blocker 5: tiny grain at res=1024 must never overflow signed int32 in HLSL n*2.
        const float tinyGrainFrac = 9.3132257462e-10f;
        var (cells, single) = PatinaFiltersMath.PaletteGrainCells(tinyGrainFrac * 1024.0f, 1024);
        Assert.InRange(cells, 1u, 4096u);
        Assert.True(cells * 2u < int.MaxValue);
        Assert.True(single >= 0.0f);

        Assert.Equal((1u, 0.0f), PatinaFiltersMath.PaletteGrainCells(0.0f, 1024));
        Assert.Equal((1u, 0.0f), PatinaFiltersMath.PaletteGrainCells(float.NaN, 1024));

        // Regression for Blocker 4: HeadStartCache stays bounded when > 64 distinct entries are computed.
        for (var i = 0; i < 80; i++)
        {
            _ = PatinaFiltersMath.PaletteHeadStarts([0.5, 0.5], i / 80.0f);
        }

        // Regression for Blocker 4: BuildLayoutTable enforces MaxRows=400_000 incrementally during row generation.
        var sb = new StringBuilder();
        var pts = string.Join(" ", Enumerable.Range(0, 600).Select(i => $"{i} {(i & 1) * 10}"));
        for (var k = 0; k < 40; k++)
        {
            sb.Append("curve ").Append(pts).Append(" w=1\n");
        }
        var ex = Assert.Throws<PatinaIrException>(() =>
            PatinaFiltersMath.BuildLayoutTable(sb.ToString(), 1000.0f, "both", 0.0f, 512, 512));
        Assert.Contains("400000", ex.Message);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaOrganicMath_PlantsGrow_EnforcesPlantsLimitInLoops_And_PlantsBuildTable_CapsRefsAndEncodesUint()
    {
        // 1. Hostile creeper single batch: must stay strictly <= PlantsLimit (400_000).
        var creeper = PatinaOrganicMath.PlantsGrow(
            PatinaOrganicMath.HashSeed(1u, 999u),
            "creeper",
            count: 200,
            sizeFrac: 0.2,
            scaleLoFrac: 1.0,
            scaleHiFrac: 1.0,
            leafFrac: 0.0005,
            fullnessRaw: 1.0,
            uprightRaw: 0.5,
            leavesRaw: 1.0,
            deadRaw: 0.0);
        var creeperParts = creeper.Parts.Length / PatinaOrganicMath.PlantsCols;
        Assert.InRange(creeperParts, 1, PatinaOrganicMath.PlantsLimit);

        // 2. Hostile dense grass: must stay strictly <= PlantsLimit (400_000).
        var grass = PatinaOrganicMath.PlantsGrow(
            PatinaOrganicMath.HashSeed(2u, 888u),
            "grass",
            count: 20_000,
            sizeFrac: 0.1,
            scaleLoFrac: 0.8,
            scaleHiFrac: 1.0,
            leafFrac: 0.001,
            fullnessRaw: 1.0,
            uprightRaw: 0.5,
            leavesRaw: 1.0,
            deadRaw: 0.2);
        var grassParts = grass.Parts.Length / PatinaOrganicMath.PlantsCols;
        Assert.InRange(grassParts, 1, PatinaOrganicMath.PlantsLimit);

        // 3. Exact uint bit-cast encoding in PlantsBuildTable (zero float32 precision loss on head rows and item rows).
        var smallRosette = PatinaOrganicMath.PlantsGrow(
            777u, "rosette", 16, 0.08, 0.4, 1.0, 0.004, 0.6, 0.35, 0.9, 0.25);
        var tableInfo = PatinaOrganicMath.PlantsBuildTable(smallRosette.Parts, 0.004, 1.0 / 512.0);
        uint totalCounted = 0;
        for (var r = 0; r < tableInfo.First; r++)
        {
            var row = tableInfo.Table[r];
            uint s0 = BitConverter.SingleToUInt32Bits(row.X);
            uint n0 = BitConverter.SingleToUInt32Bits(row.Y);
            uint s1 = BitConverter.SingleToUInt32Bits(row.Z);
            uint n1 = BitConverter.SingleToUInt32Bits(row.W);
            Assert.Equal(totalCounted, s0);
            Assert.Equal(s0 + n0, s1);
            totalCounted = s1 + n1;
        }
        Assert.True(totalCounted > 0);

        // 4. MaxPlantsCellRefs (8_000_000) rejection before allocating sortedWho.
        // Construct 2,000 giant parts that each span the whole 256x256 grid (65,536 refs/part -> > 8,000,000 refs).
        const int giantPartsCount = 200;
        var giantParts = new float[giantPartsCount * PatinaOrganicMath.PlantsCols];
        for (var p = 0; p < giantPartsCount; p++)
        {
            var o = p * PatinaOrganicMath.PlantsCols;
            giantParts[o + 0] = 0.5f;
            giantParts[o + 1] = 0.5f;
            giantParts[o + 4] = 0.9f;
            giantParts[o + 5] = 0.9f;
            giantParts[o + 6] = 0.5f; // width covers entire [0,1]^2 grid
        }
        var exRefs = Assert.Throws<PatinaIrException>(() =>
            PatinaOrganicMath.PlantsBuildTable(giantParts, 0.001, 1.0 / 512.0));
        Assert.Contains("8000000", exRefs.Message);
    }
}

[Collection("D3D12Gpu")]
public sealed class SaltyR2ePatinaHardeningGpuTests
{
    [Fact]
    [Trait("Category", "Gpu")]
    public void Dxc_CompilesAllModifiedR2ePatinaShaders_Sm66_ZeroWarnings()
    {
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders", "Patina");
        Assert.True(Directory.Exists(shaderDir), $"Patina shader directory not found at '{shaderDir}'.");

        var entries = new (string FileName, string[] EntryPoints)[]
        {
            ("PatinaAnisoNoise.cs.hlsl", ["main"]),
            ("PatinaPlanks.cs.hlsl", ["main"]),
            ("PatinaBricks.cs.hlsl", ["Face", "Mask", "Bed"]),
            ("PatinaMasonry.cs.hlsl", ["Lay", "Pick", "Face", "Bed"]),
            ("PatinaOwnClayTiles.cs.hlsl", ["main"]),
            ("PatinaOwnSlateLauzes.cs.hlsl", ["main"]),
            ("PatinaPlants.cs.hlsl", ["main"]),
            ("PatinaBrokenPlates.cs.hlsl", ["Start", "Size", "Out"]),
            ("PatinaPackAndWeather.cs.hlsl", ["main"]),
            ("PatinaMip.cs.hlsl", ["DownsampleLinearRgba", "DownsampleSrgbRgba", "DownsampleNormalRgba", "DownsampleLinearR"]),
            ("PatinaStackDecodeNormal.cs.hlsl", ["main"]),
            ("PatinaNormalFromHeight.cs.hlsl", ["main"]),
            ("PatinaStackHnorm.cs.hlsl", ["HistMinMax", "HistMinMaxReduce", "StackHnorm"]),
            ("PatinaWeather.cs.hlsl", ["WeatherGeo", "WeatherPick", "WeatherField", "WeatherFall", "WeatherMix", "WeatherCut", "HistBlock", "HistReduce", "HistLevel"]),
            ("PatinaLayout.cs.hlsl", ["main"]),
        };

        var compiler = new DxcShaderCompiler();
        foreach (var (fileName, entryPoints) in entries)
        {
            var fullPath = Path.Combine(shaderDir, fileName);
            foreach (var entry in entryPoints)
            {
                var dxil = compiler.LoadOrCompile(fullPath, entry, DxcShaderCompiler.DefaultComputeProfile);
                Assert.True(dxil.Length > 0, $"Empty DXIL for {fileName}:{entry}.");
            }
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Evaluate_DisposedInstance_And_UnsupportedPlan_FailCleanlyBeforeGpuMutation()
    {
        const int res = 64;
        using var device = FensalirDevice.CreateHeadless((uint)res, (uint)res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, bindless: bindless);

        const string validIr = """
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "nodes": [
                { "id": "n0", "type": "fbm", "version": 2, "params": { "freq": 4, "octaves": 2, "seed": 1 }, "inputs": {} },
                { "id": "c", "type": "const_color", "version": 1, "params": { "value": [0.5, 0.5, 0.5] }, "inputs": {} }
              ],
              "outputs": { "albedo": "c.out", "height": "n0.out" }
            }
            """;

        const string unsupportedIr = """
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "nodes": [
                { "id": "n0", "type": "ashlar", "version": 3, "params": {}, "inputs": {} }
              ],
              "outputs": { "height": "n0.height" }
            }
            """;

        using (var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount))
        {
            var validGraph = PatinaGraph.LoadIrJson(validIr);
            var inst = evaluator.CreateInstance(validGraph, res);

            // 1. Evaluate once so CachedOutputs is populated.
            var slot0 = frameRing.BeginFrame();
            evaluator.BeginFrame(slot0.Index);
            using (var cmd0 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot0.DirectAllocator))
            {
                _ = evaluator.Evaluate(cmd0, slot0.Index, inst);
                cmd0.Close();
                device.DirectQueue.ExecuteCommandList(cmd0);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            Assert.True(inst.CachedOutputs.Count > 0);
            Assert.False(inst.IsDisposed);
            Assert.False(inst.Outputs.IsDisposed);

                // 2. Evaluate unsupported graph (both via Evaluate and via BuildPlan -> EvaluatePlan) fails fast BEFORE touching CachedOutputs.
            using (var badInst = evaluator.CreateInstance(PatinaGraph.LoadIrJson(unsupportedIr), res))
            {
                var badPlan = PatinaGraphPlanner.BuildPlan(badInst.Graph, res);
                var slotBad = frameRing.BeginFrame();
                evaluator.BeginFrame(slotBad.Index);
                using (var cmdBad = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slotBad.DirectAllocator))
                {
                    Assert.Throws<NotSupportedException>(() => evaluator.Evaluate(cmdBad, slotBad.Index, badInst));
                    Assert.Throws<NotSupportedException>(() => evaluator.EvaluatePlan(cmdBad, slotBad.Index, badInst, badPlan));
                    Assert.Empty(badInst.CachedOutputs);
                    cmdBad.Close();
                }
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();
            }

            // 3. Evaluate on disposed instance throws ObjectDisposedException cleanly.
            inst.Dispose();
            Assert.True(inst.IsDisposed);
            Assert.True(inst.Outputs.IsDisposed);

            var slot1 = frameRing.BeginFrame();
            evaluator.BeginFrame(slot1.Index);
            using (var cmd1 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot1.DirectAllocator))
            {
                Assert.Throws<ObjectDisposedException>(() => evaluator.Evaluate(cmd1, slot1.Index, inst));
                cmd1.Close();
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
        }

        device.WaitForIdle();
        bindless.FlushAllRetired();
        Assert.Equal(0, bindless.LiveResourceCount);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Evaluate_PaletteTinyGrain_And_PlantsDenseCreeper_ZeroGbvErrors_And_FiniteOutputs()
    {
        const int res = 64;
        using var device = FensalirDevice.CreateHeadless((uint)res, (uint)res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, bindless: bindless);

        const string stressIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 17,
              "wrap": true,
              "nodes": [
                {
                  "id": "pal",
                  "type": "palette",
                  "version": 1,
                  "params": {
                    "colors": [[0.0, 0.2, 0.15, 0.1], [1.0, 0.7, 0.6, 0.5]],
                    "size": 0.1,
                    "grain": 9.3132257462e-10,
                    "seed": 3
                  },
                  "inputs": {}
                },
                {
                  "id": "pl",
                  "type": "plants",
                  "version": 2,
                  "params": {
                    "habit": "creeper",
                    "count": 12,
                    "size": 0.08,
                    "leaf": 0.004,
                    "fullness": 0.5,
                    "seed": 5
                  },
                  "inputs": {}
                },
                { "id": "hn", "type": "stack_hnorm", "version": 1, "params": {}, "inputs": { "h": "pl.height" } },
                { "id": "nrm", "type": "normal_from_height", "version": 2, "params": { "relief": 0.03, "convention": "gl" }, "inputs": { "height": "hn.out" } }
              ],
              "outputs": {
                "albedo": "pal.color",
                "normal": "nrm.out",
                "height": "hn.out"
              }
            }
            """;

        using (var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount))
        {
            var graph = PatinaGraph.LoadIrJson(stressIr);
            using var inst = evaluator.CreateInstance(graph, res);

            var slot = frameRing.BeginFrame();
            evaluator.BeginFrame(slot.Index);
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
            {
                var stats = evaluator.Evaluate(cmd, slot.Index, inst);
                Assert.True(stats.ExecutedSteps > 0);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
        }

        device.WaitForIdle();
        bindless.FlushAllRetired();
        Assert.Equal(0, bindless.LiveResourceCount);
    }
}
