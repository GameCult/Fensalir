using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Fensalir.D3D12.Patina;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.Tests;

public sealed class CutP1aPatinaCoreTests
{
    private const string ScratchIrPath =
        @"C:\Users\Meta\.gemini\antigravity\brain\62da45b6-80ce-46e3-90a2-5eded3638ce6\scratch\building_00_crepis_plaster.ir.json";

    private static string GetBuilding00CrepisPlasterIrJson()
    {
        if (File.Exists(ScratchIrPath))
        {
            return File.ReadAllText(ScratchIrPath);
        }

        return Building00CrepisPlasterIrJson;
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaIr_LoadsAndExpands_Building00CrepisPlaster()
    {
        var json = GetBuilding00CrepisPlasterIrJson();
        IReadOnlyList<PatinaParamBinding> bindings =
        [
            new("wear", "w.wear", 0.0f, 1.0f),
            new("float_freq", "n0.freq", 1.0f, 256.0f),
            new("patina_opacity", "layer:patina.opacity", 0.0f, 1.0f),
        ];

        var graph = PatinaGraph.LoadIrJson(json, bindings);

        Assert.Equal(PatinaNormalConvention.OpenGl, graph.NormalConvention);
        Assert.NotNull(graph.Material);
        Assert.Single(graph.Layers);
        Assert.Equal("patina", graph.Layers[0].Name);

        // All 6 canonical material channels must be exposed.
        foreach (var ch in PatinaGraph.CanonicalMaterialOutputs)
        {
            Assert.True(graph.Outputs.ContainsKey(ch), $"Missing canonical output '{ch}'.");
        }

        // stack_stats must be skipped in Cut P1a.
        Assert.DoesNotContain(graph.Nodes, n => n.Type == "stack_stats");

        // All 3 binding forms resolved cleanly.
        Assert.Equal("n42", graph.ResolvedBindings["wear"].NodeId);
        Assert.Equal("wear", graph.ResolvedBindings["wear"].ParamName);
        Assert.Equal("n0", graph.ResolvedBindings["float_freq"].NodeId);
        Assert.Equal("freq", graph.ResolvedBindings["float_freq"].ParamName);
        Assert.Equal("n69:h", graph.ResolvedBindings["patina_opacity"].NodeId);
        Assert.Equal("opacity", graph.ResolvedBindings["patina_opacity"].ParamName);

        // Normal convention OpenGl default vs DirectX opt-in.
        var nrmEncGl = graph.Nodes.Single(n => n.Id == "n70:nrm_enc");
        Assert.Equal("gl", nrmEncGl.Params["convention"]);

        var dxGraph = PatinaGraph.LoadIrJson(json, bindings, PatinaNormalConvention.DirectX);
        Assert.Equal(PatinaNormalConvention.DirectX, dxGraph.NormalConvention);
        var nrmEncDx = dxGraph.Nodes.Single(n => n.Id == "n70:nrm_enc");
        Assert.Equal("dx", nrmEncDx.Params["convention"]);
        Assert.NotEqual(graph.NodeKeys["n70:nrm_enc"], dxGraph.NodeKeys["n70:nrm_enc"]);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaGraphPlanner_FoldsConstants_EliminatesDeadNodes_ZeroAliasLiveness_AndDirtyPropagation()
    {
        // Inject an unreachable dead node into a copy of building_00_crepis_plaster to verify pruning.
        var baseJson = GetBuilding00CrepisPlasterIrJson();
        var withDeadJson = baseJson.Replace(
            "\"id\": \"n70\",",
            "\"id\": \"n999\", \"type\": \"fbm\", \"version\": 2, \"params\": { \"basis\": \"perlin\", \"freq\": 3, \"octaves\": 2, \"gain\": 0.5, \"mode\": \"fbm\", \"seed\": 999 }, \"inputs\": {} }, { \"id\": \"n70\",");

        IReadOnlyList<PatinaParamBinding> bindings =
        [
            new("wear", "w.wear", 0.0f, 1.0f),
            new("patina_opacity", "layer:patina.opacity", 0.0f, 1.0f),
        ];

        var graph = PatinaGraph.LoadIrJson(withDeadJson, bindings);
        var planBase = PatinaGraphPlanner.BuildPlan(graph, 512);

        // 1. Dead node elimination.
        Assert.Contains("n999", planBase.PrunedNodeIds);
        Assert.DoesNotContain(planBase.Steps, s => s.Node.Id == "n999");

        // 2. Constant folding: zero const_gray / const_color GPU dispatches remain.
        Assert.DoesNotContain(planBase.Steps, s => s.Node.Type is "const_gray" or "const_color");
        Assert.NotEmpty(planBase.FoldedConstants);

        // Verify folded constants are consumed inline by downstream steps.
        Assert.Contains(planBase.Steps, s => s.Inputs.Any(i => i.FoldedConstant.HasValue));

        // 3. Zero SRV+UAV aliasing across every scheduled step, and no duplicate output slots per step.
        foreach (var step in planBase.Steps)
        {
            var inputSlots = step.Inputs
                .Where(i => i.SlotIndex.HasValue)
                .Select(i => i.SlotIndex!.Value)
                .ToHashSet();

            var outputSlots = new HashSet<int>();
            foreach (var output in step.Outputs)
            {
                Assert.False(
                    inputSlots.Contains(output.SlotIndex),
                    $"Step {step.StepIndex} ({step.Node.Id}) aliased input & output slot {output.SlotIndex}.");
                Assert.True(
                    outputSlots.Add(output.SlotIndex),
                    $"Step {step.StepIndex} ({step.Node.Id}) reused output slot {output.SlotIndex} across ports.");
            }
        }

        // Verify exact 32-bit DXGI formats for all allocated slots.
        foreach (var slot in planBase.Slots)
        {
            var expectedFormat = slot.FieldType switch
            {
                PatinaFieldType.Gray => Format.R32_Float,
                PatinaFieldType.Color => Format.R32G32B32A32_Float,
                PatinaFieldType.Vec2 => Format.R32G32_Float,
                PatinaFieldType.Vec3 => Format.R32G32B32A32_Float,
                PatinaFieldType.Id => Format.R32_UInt,
                _ => throw new InvalidOperationException(),
            };
            Assert.Equal(expectedFormat, slot.DxgiFormat);
        }

        // 4. Dirty-subgraph propagation: overriding 'wear' marks ONLY the dirty suffix downstream of n42.
        var planWorn = PatinaGraphPlanner.BuildPlan(
            graph,
            512,
            scalarOverrides: new Dictionary<string, float> { ["wear"] = 0.65f });

        var dirty = PatinaGraphPlanner.ComputeDirtyNodes(planBase, planWorn);

        Assert.Contains("n42", dirty);
        Assert.Contains("n45", dirty);
        Assert.Contains("n47", dirty);
        Assert.Contains("n60", dirty);
        Assert.Contains("n68", dirty);
        Assert.Contains("n69:h", dirty);
        Assert.Contains("n69:albedo", dirty);
        Assert.Contains("n69:roughness", dirty);

        // Upstream base fbm / warp / fine_detail / base height & normal/ao must stay clean.
        Assert.DoesNotContain("n0", dirty);
        Assert.DoesNotContain("n1", dirty);
        Assert.DoesNotContain("n2", dirty);
        Assert.DoesNotContain("n3", dirty);
        Assert.DoesNotContain("n4", dirty);
        Assert.DoesNotContain("n41", dirty);
        Assert.DoesNotContain("n70:hn", dirty);
        Assert.DoesNotContain("n70:nrm_enc", dirty);
        Assert.DoesNotContain("n70:nrm", dirty);
        Assert.DoesNotContain("n70:ao", dirty);

        // 5. Float32 NodeKey stability: overriding 'wear' to its nominal JSON value (0.15f) yields 0 dirty nodes.
        var planSame = PatinaGraphPlanner.BuildPlan(
            graph,
            512,
            scalarOverrides: new Dictionary<string, float> { ["wear"] = 0.15f });
        var dirtySame = PatinaGraphPlanner.ComputeDirtyNodes(planBase, planSame);
        Assert.Empty(dirtySame);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaIr_AcceptsPresetTrickyNodeParameters()
    {
        const string trickyPresetsJson = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 42,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "scratches", "version": 3, "params": { "count": 400, "fan": 6, "profile": "round", "seed": 1 }, "inputs": {} },
                { "id": "n1", "type": "scatter", "version": 3, "params": { "count": 900, "shape": "disc", "outline": "natural", "seed": 2 }, "inputs": {} },
                { "id": "n2", "type": "points", "version": 2, "params": { "positions": [[0.2, 0.3], [0.7, 0.8]], "shape": "disc", "profile": "dome", "seed": 3 }, "inputs": {} },
                { "id": "n3", "type": "fractures", "version": 4, "params": { "mode": "network", "scale": 8, "strands": 2, "detail": 16, "seed": 4 }, "inputs": {} },
                { "id": "n4", "type": "layout", "version": 1, "params": { "parts": [], "units": 2048, "wrap": "both", "edge": 8.0 }, "inputs": {} },
                { "id": "n5", "type": "rocks", "version": 3, "params": { "size": 0.05, "smallest": 0.0018, "seed": 5 }, "inputs": {} },
                { "id": "n6", "type": "sewn_seam", "version": 1, "params": { "direction": "across", "kind": "felled", "rows": 2, "seed": 6 }, "inputs": {} },
                { "id": "n7", "type": "shape", "version": 1, "params": { "shape": "lozenge", "size": [0.4, 0.2] }, "inputs": {} },
                { "id": "n8", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n0.out", "b": "n1.height" } },
                { "id": "n9", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n2.height", "b": "n3.depth" } },
                { "id": "n10", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n4.height", "b": "n5.height" } },
                { "id": "n11", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n6.height", "b": "n7.mask" } },
                { "id": "n12", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n8.out", "b": "n9.out" } },
                { "id": "n13", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n10.out", "b": "n11.out" } },
                { "id": "n14", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n12.out", "b": "n13.out" } },
                { "id": "n15", "type": "surface", "version": 1, "params": {}, "inputs": { "height": "n14.out" } },
                { "id": "n16", "type": "material", "version": 1, "params": { "relief": 0.02, "wrap": true, "ao_radius": 0.05, "tile_size": [2.0, 2.5] }, "inputs": { "stack": "n15.out" } }
              ],
              "outputs": {}
            }
            """;

        var graph = PatinaGraph.LoadIrJson(trickyPresetsJson);
        Assert.NotNull(graph.Material);
        var nrmEnc = graph.Nodes.Single(n => n.Id == "n16:nrm_enc");
        Assert.Equal(1.25d, Convert.ToDouble(nrmEnc.Params["aspect"]), 5);
        var plan = PatinaGraphPlanner.BuildPlan(graph, 256);
        Assert.NotEmpty(plan.Steps);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaIr_RejectsInvalidGraphsLoudly()
    {
        // 1. Unknown node type names node id and type.
        const string unknownTypeJson = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 0,
              "wrap": true,
              "nodes": [
                { "id": "nBad", "type": "nonexistent_magic_op", "version": 1, "params": {}, "inputs": {} }
              ],
              "outputs": { "albedo": "nBad.out" }
            }
            """;
        var exUnknown = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(unknownTypeJson));
        Assert.Contains("nBad", exUnknown.Message);
        Assert.Contains("nonexistent_magic_op", exUnknown.Message);

        // 2. Cycle detection names node id and type.
        const string cyclicJson = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 0,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n1.out", "b": "n1.out" } },
                { "id": "n1", "type": "neg", "version": 1, "params": {}, "inputs": { "a": "n0.out" } }
              ],
              "outputs": { "height": "n0.out" }
            }
            """;
        var exCycle = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(cyclicJson));
        Assert.Contains("Cyclic", exCycle.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("n0", exCycle.Message);

        // 3. NaN / Inf param value names node id and type.
        const string nanParamJson = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 0,
              "wrap": true,
              "nodes": [
                { "id": "nNan", "type": "const_gray", "version": 1, "params": { "value": "NaN" }, "inputs": {} }
              ],
              "outputs": { "height": "nNan.out" }
            }
            """;
        var exNan = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(nanParamJson));
        Assert.Contains("nNan", exNan.Message);
        Assert.Contains("const_gray", exNan.Message);

        const string infParamJson = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 0,
              "wrap": true,
              "nodes": [
                { "id": "nInf", "type": "const_gray", "version": 1, "params": { "value": 1e999 }, "inputs": {} }
              ],
              "outputs": { "height": "nInf.out" }
            }
            """;
        var exInf = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(infParamJson));
        Assert.Contains("nInf", exInf.Message);
        Assert.Contains("const_gray", exInf.Message);

        // 4. Invalid binding targets fail loudly.
        var validGraphJson = GetBuilding00CrepisPlasterIrJson();
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(
            validGraphJson,
            [new PatinaParamBinding("bad_var", "missing_var.wear")]));
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(
            validGraphJson,
            [new PatinaParamBinding("bad_layer", "layer:missing_layer.opacity")]));
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(
            validGraphJson,
            [new PatinaParamBinding("bad_param", "w.nonexistent_param")]));

        // 5. Non-PoT or out-of-range resolutions fail loudly.
        var validGraph = PatinaGraph.LoadIrJson(validGraphJson, [new PatinaParamBinding("wear", "w.wear", 0.0f, 1.0f)]);
        Assert.Throws<ArgumentOutOfRangeException>(() => PatinaGraphPlanner.BuildPlan(validGraph, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => PatinaGraphPlanner.BuildPlan(validGraph, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => PatinaGraphPlanner.BuildPlan(validGraph, 4096));

        // 6. NaN/Inf/out-of-bounds overrides fail loudly (both scalar and color).
        Assert.Throws<ArgumentOutOfRangeException>(() => PatinaGraphPlanner.BuildPlan(
            validGraph, 256, new Dictionary<string, float> { ["wear"] = float.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PatinaGraphPlanner.BuildPlan(
            validGraph, 256, new Dictionary<string, float> { ["wear"] = 1.5f }));

        var colorGraph = PatinaGraph.LoadIrJson(
            validGraphJson,
            [new PatinaParamBinding("patina_tint", "n63.value", 0.0f, 1.0f)]);
        Assert.Throws<ArgumentOutOfRangeException>(() => PatinaGraphPlanner.BuildPlan(
            colorGraph, 256, colorOverrides: new Dictionary<string, Vector3> { ["patina_tint"] = new(float.NaN, 0.5f, 0.5f) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PatinaGraphPlanner.BuildPlan(
            colorGraph, 256, colorOverrides: new Dictionary<string, Vector3> { ["patina_tint"] = new(1.2f, 0.5f, 0.5f) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PatinaGraphPlanner.BuildPlan(
            colorGraph, 256, colorOverrides: new Dictionary<string, Vector3> { ["patina_tint"] = new(0.5f, -0.1f, 0.5f) }));

        // 7. Unknown material param & invalid tile_size fail loudly.
        const string unknownMatParamJson = """
            {
              "patina_ir": 1, "kind": "material", "seed": 0, "wrap": true,
              "nodes": [
                { "id": "n0", "type": "surface", "version": 1, "params": {}, "inputs": {} },
                { "id": "n1", "type": "material", "version": 1, "params": { "bogus_flag": true }, "inputs": { "stack": "n0.out" } }
              ],
              "outputs": { "albedo": "n1.albedo" }
            }
            """;
        var exMatParam = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(unknownMatParamJson));
        Assert.Contains("n1", exMatParam.Message);
        Assert.Contains("bogus_flag", exMatParam.Message);

        const string badTileSizeRangeJson = """
            {
              "patina_ir": 1, "kind": "material", "seed": 0, "wrap": true,
              "nodes": [
                { "id": "n0", "type": "surface", "version": 1, "params": {}, "inputs": {} },
                { "id": "n1", "type": "material", "version": 1, "params": { "tile_size": 0.0001 }, "inputs": { "stack": "n0.out" } }
              ],
              "outputs": { "albedo": "n1.albedo" }
            }
            """;
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(badTileSizeRangeJson));

        const string badTileSizeAspectJson = """
            {
              "patina_ir": 1, "kind": "material", "seed": 0, "wrap": true,
              "nodes": [
                { "id": "n0", "type": "surface", "version": 1, "params": {}, "inputs": {} },
                { "id": "n1", "type": "material", "version": 1, "params": { "tile_size": [0.1, 20.0] }, "inputs": { "stack": "n0.out" } }
              ],
              "outputs": { "albedo": "n1.albedo" }
            }
            """;
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(badTileSizeAspectJson));

        // 8. Surface channel type mismatches fail loudly (Color->roughness, Gray->albedo).
        const string badSurfaceRoughnessJson = """
            {
              "patina_ir": 1, "kind": "material", "seed": 0, "wrap": true,
              "nodes": [
                { "id": "n0", "type": "const_color", "version": 1, "params": { "value": [0.5, 0.5, 0.5] }, "inputs": {} },
                { "id": "n1", "type": "surface", "version": 1, "params": {}, "inputs": { "roughness": "n0.out" } },
                { "id": "n2", "type": "material", "version": 1, "params": {}, "inputs": { "stack": "n1.out" } }
              ],
              "outputs": { "roughness": "n2.roughness" }
            }
            """;
        var exSurfRough = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(badSurfaceRoughnessJson));
        Assert.Contains("n1", exSurfRough.Message);
        Assert.Contains("roughness", exSurfRough.Message);

        const string badSurfaceAlbedoJson = """
            {
              "patina_ir": 1, "kind": "material", "seed": 0, "wrap": true,
              "nodes": [
                { "id": "n0", "type": "const_gray", "version": 1, "params": { "value": 0.5 }, "inputs": {} },
                { "id": "n1", "type": "surface", "version": 1, "params": {}, "inputs": { "albedo": "n0.out" } },
                { "id": "n2", "type": "material", "version": 1, "params": {}, "inputs": { "stack": "n1.out" } }
              ],
              "outputs": { "albedo": "n2.albedo" }
            }
            """;
        var exSurfAlb = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(badSurfaceAlbedoJson));
        Assert.Contains("n1", exSurfAlb.Message);
        Assert.Contains("albedo", exSurfAlb.Message);

        // 9. Non-string Enum param fails loudly.
        const string badEnumTypeJson = """
            {
              "patina_ir": 1, "kind": "material", "seed": 0, "wrap": true,
              "nodes": [
                { "id": "n0", "type": "fbm", "version": 2, "params": { "basis": 123, "freq": 4, "octaves": 4, "gain": 0.5, "mode": "fbm", "seed": 1 }, "inputs": {} }
              ],
              "outputs": { "height": "n0.out" }
            }
            """;
        var exEnum = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(badEnumTypeJson));
        Assert.Contains("n0", exEnum.Message);
        Assert.Contains("basis", exEnum.Message);

        // 10. Out-of-range layer opacity fails loudly.
        const string badLayerOpacityJson = """
            {
              "patina_ir": 1, "kind": "material", "seed": 0, "wrap": true,
              "nodes": [
                { "id": "n0", "type": "surface", "version": 1, "params": {}, "inputs": {} },
                { "id": "n1", "type": "surface", "version": 1, "params": {}, "inputs": {} },
                { "id": "n2", "type": "layer", "version": 1, "params": { "name": "coat", "height": { "mode": "keep" }, "opacity": 1.5 }, "inputs": { "below": "n0.out", "surface": "n1.out" } },
                { "id": "n3", "type": "material", "version": 1, "params": {}, "inputs": { "stack": "n2.stack" } }
              ],
              "outputs": { "albedo": "n3.albedo" }
            }
            """;
        var exOpacity = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(badLayerOpacityJson));
        Assert.Contains("n2", exOpacity.Message);
        Assert.Contains("opacity", exOpacity.Message);
    }

    private const string Building00CrepisPlasterIrJson = """
{
  "patina_ir": 1,
  "kind": "material",
  "seed": 0,
  "wrap": true,
  "nodes": [
    { "id": "n0", "type": "fbm", "version": 2, "params": { "basis": "perlin", "freq": 4, "octaves": 4, "gain": 0.48, "mode": "fbm", "seed": 701 }, "inputs": {} },
    { "id": "n1", "type": "fbm", "version": 2, "params": { "basis": "perlin", "freq": 11, "octaves": 4, "gain": 0.55, "mode": "fbm", "seed": 702 }, "inputs": {} },
    { "id": "n2", "type": "warp", "version": 1, "params": { "amount": 0.018, "freq": 5, "octaves": 3, "seed": 703 }, "inputs": { "x": "n1.out" } },
    { "id": "n3", "type": "fine_detail", "version": 5, "params": { "size": 0.012, "specks": 0.72, "pits": 0.18, "cracks": 0.05, "bumps": 0.32, "patchy": 0.35, "vary": 0.6, "seed": 704 }, "inputs": {} },
    { "id": "n4", "type": "fbm", "version": 2, "params": { "basis": "perlin", "freq": 64, "octaves": 5, "gain": 0.7, "mode": "fbm", "seed": 705 }, "inputs": {} },
    { "id": "n5", "type": "const_color", "version": 1, "params": { "value": [0.5647115111351013, 0.5149176716804504, 0.43965718150138855] }, "inputs": {} },
    { "id": "n6", "type": "const_color", "version": 1, "params": { "value": [0.6583748459815979, 0.6104955673217773, 0.533276379108429] }, "inputs": {} },
    { "id": "n7", "type": "const_gray", "version": 1, "params": { "value": 0.5 }, "inputs": {} },
    { "id": "n8", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n7.out", "b": "n0.out" } },
    { "id": "n9", "type": "const_gray", "version": 1, "params": { "value": 0.5 }, "inputs": {} },
    { "id": "n10", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n9.out", "b": "n2.out" } },
    { "id": "n11", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n8.out", "b": "n10.out" } },
    { "id": "n12", "type": "mix", "version": 1, "params": {}, "inputs": { "a": "n5.out", "b": "n6.out", "t": "n11.out" } },
    { "id": "n13", "type": "const_gray", "version": 1, "params": { "value": 0.88 }, "inputs": {} },
    { "id": "n14", "type": "const_gray", "version": 1, "params": { "value": 0.24 }, "inputs": {} },
    { "id": "n15", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n14.out", "b": "n3.tone" } },
    { "id": "n16", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n13.out", "b": "n15.out" } },
    { "id": "n17", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n12.out", "b": "n16.out" } },
    { "id": "n18", "type": "const_gray", "version": 1, "params": { "value": 0.94 }, "inputs": {} },
    { "id": "n19", "type": "const_gray", "version": 1, "params": { "value": 0.12 }, "inputs": {} },
    { "id": "n20", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n19.out", "b": "n4.out" } },
    { "id": "n21", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n18.out", "b": "n20.out" } },
    { "id": "n22", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n17.out", "b": "n21.out" } },
    { "id": "n23", "type": "const_color", "version": 1, "params": { "value": [0.34670406579971313, 0.30946892499923706, 0.2541520893573761] }, "inputs": {} },
    { "id": "n24", "type": "const_gray", "version": 1, "params": { "value": 0.28 }, "inputs": {} },
    { "id": "n25", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n3.pits", "b": "n24.out" } },
    { "id": "n26", "type": "mix", "version": 1, "params": {}, "inputs": { "a": "n22.out", "b": "n23.out", "t": "n25.out" } },
    { "id": "n27", "type": "const_color", "version": 1, "params": { "value": [0.7304607629776001, 0.68668532371521, 0.6172065734863281] }, "inputs": {} },
    { "id": "n28", "type": "const_gray", "version": 1, "params": { "value": 0.18 }, "inputs": {} },
    { "id": "n29", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n3.specks", "b": "n28.out" } },
    { "id": "n30", "type": "mix", "version": 1, "params": {}, "inputs": { "a": "n26.out", "b": "n27.out", "t": "n29.out" } },
    { "id": "n31", "type": "const_gray", "version": 1, "params": { "value": 0.28 }, "inputs": {} },
    { "id": "n32", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n31.out", "b": "n0.out" } },
    { "id": "n33", "type": "const_gray", "version": 1, "params": { "value": 0.22 }, "inputs": {} },
    { "id": "n34", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n33.out", "b": "n2.out" } },
    { "id": "n35", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n32.out", "b": "n34.out" } },
    { "id": "n36", "type": "const_gray", "version": 1, "params": { "value": 0.3 }, "inputs": {} },
    { "id": "n37", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n36.out", "b": "n3.height" } },
    { "id": "n38", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n35.out", "b": "n37.out" } },
    { "id": "n39", "type": "const_gray", "version": 1, "params": { "value": 0.2 }, "inputs": {} },
    { "id": "n40", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n39.out", "b": "n4.out" } },
    { "id": "n41", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n38.out", "b": "n40.out" } },
    { "id": "n42", "type": "weather", "version": 5, "params": { "amount": 0.14, "wear": 0.15, "settle": 0.8, "scale": 0.006, "run_length": 0.15, "run_width": 0.004, "gravity": "down", "seed": 706 }, "inputs": { "height": "n41.out" } },
    { "id": "n43", "type": "const_gray", "version": 1, "params": { "value": 0.96 }, "inputs": {} },
    { "id": "n44", "type": "const_gray", "version": 1, "params": { "value": 0.08 }, "inputs": {} },
    { "id": "n45", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n44.out", "b": "n42.drift" } },
    { "id": "n46", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n43.out", "b": "n45.out" } },
    { "id": "n47", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n30.out", "b": "n46.out" } },
    { "id": "n48", "type": "const_gray", "version": 1, "params": { "value": 0.85 }, "inputs": {} },
    { "id": "n49", "type": "const_gray", "version": 1, "params": { "value": 0.08 }, "inputs": {} },
    { "id": "n50", "type": "const_gray", "version": 1, "params": { "value": 0.5 }, "inputs": {} },
    { "id": "n51", "type": "sub", "version": 1, "params": {}, "inputs": { "a": "n3.tone", "b": "n50.out" } },
    { "id": "n52", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n49.out", "b": "n51.out" } },
    { "id": "n53", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n48.out", "b": "n52.out" } },
    { "id": "n54", "type": "const_gray", "version": 1, "params": { "value": 0.04 }, "inputs": {} },
    { "id": "n55", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n54.out", "b": "n3.bumps" } },
    { "id": "n56", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n53.out", "b": "n55.out" } },
    { "id": "n57", "type": "const_gray", "version": 1, "params": { "value": 0.03 }, "inputs": {} },
    { "id": "n58", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n57.out", "b": "n42.grime" } },
    { "id": "n59", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n56.out", "b": "n58.out" } },
    { "id": "n60", "type": "clamp", "version": 1, "params": { "lo": 0.78, "hi": 0.94 }, "inputs": { "x": "n59.out" } },
    { "id": "n61", "type": "const_gray", "version": 1, "params": { "value": 0.0 }, "inputs": {} },
    { "id": "n62", "type": "surface", "version": 1, "params": {}, "inputs": { "albedo": "n47.out", "roughness": "n60.out", "metallic": "n61.out", "height": "n41.out" } },
    { "id": "n63", "type": "const_color", "version": 1, "params": { "value": [0.4793201684951782, 0.43415364623069763, 0.366252601146698] }, "inputs": {} },
    { "id": "n64", "type": "const_gray", "version": 1, "params": { "value": 0.92 }, "inputs": {} },
    { "id": "n65", "type": "const_gray", "version": 1, "params": { "value": 0.0 }, "inputs": {} },
    { "id": "n66", "type": "surface", "version": 1, "params": {}, "inputs": { "albedo": "n63.out", "roughness": "n64.out", "metallic": "n65.out" } },
    { "id": "n67", "type": "const_gray", "version": 1, "params": { "value": 0.16 }, "inputs": {} },
    { "id": "n68", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n42.grime", "b": "n67.out" } },
    { "id": "n69", "type": "layer", "version": 1, "params": { "name": "patina", "height": { "mode": "keep" }, "opacity": 1.0, "blend_albedo": "multiply" }, "inputs": { "below": "n62.out", "surface": "n66.out", "mask": "n68.out" } },
    { "id": "n70", "type": "material", "version": 1, "params": { "relief": 0.0065, "wrap": true, "ao_radius": 0.05, "tile_size": 3.2 }, "inputs": { "stack": "n69.stack" } }
  ],
  "outputs": {
    "albedo": "n70.albedo",
    "roughness": "n70.roughness",
    "metallic": "n70.metallic",
    "height": "n70.height",
    "normal": "n70.normal",
    "ao": "n70.ao",
    "emissive": "n70.emissive",
    "opacity": "n70.opacity"
  },
  "names": {
    "float_swell": "n0.out",
    "trowel_arc": "n2.out",
    "fine_sand": "n3",
    "micro_grit": "n4.out",
    "lime_base": "n30.out",
    "h_plaster": "n41.out",
    "w": "n42",
    "plaster": "n47.out",
    "rough": "n60.out"
  }
}
""";
}

[Collection("D3D12Gpu")]
public sealed class CutP1aPatinaGpuTests
{
    [Fact]
    [Trait("Category", "Gpu")]
    public void Dxc_CompilesAllCutP1aPatinaShaders_Sm66_ZeroWarnings()
    {
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders", "Patina");
        Assert.True(Directory.Exists(shaderDir), $"Patina shader directory not found at '{shaderDir}'.");

        var expectedEntries = new (string FileName, string[] EntryPoints)[]
        {
            ("PatinaMip.cs.hlsl", ["DownsampleLinearRgba", "DownsampleSrgbRgba", "DownsampleNormalRgba", "DownsampleLinearR"]),
            ("PatinaMath.cs.hlsl", ["main"]),
            ("PatinaTone.cs.hlsl", ["SmoothstepMain", "LevelsMain", "MixMain"]),
            ("PatinaRamp.cs.hlsl", ["main"]),
            ("PatinaTileRandom.cs.hlsl", ["main"]),
            ("PatinaFbm.cs.hlsl", ["main"]),
            ("PatinaValueNoise.cs.hlsl", ["main"]),
            ("PatinaWorley.cs.hlsl", ["main"]),
            ("PatinaFineDetail.cs.hlsl", ["main"]),
            ("PatinaStackHeight.cs.hlsl", ["main"]),
            ("PatinaStackMix.cs.hlsl", ["main"]),
            ("PatinaStackOcclude.cs.hlsl", ["main"]),
            ("PatinaStackHnorm.cs.hlsl", ["HistMinMax", "HistMinMaxReduce", "StackHnorm"]),
            ("PatinaStackDecodeNormal.cs.hlsl", ["main"]),
        };

        var actualFiles = Directory.GetFiles(shaderDir, "*.cs.hlsl")
            .Select(p => Path.GetFileName(p)!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var listedFiles = expectedEntries.Select(e => e.FileName).OrderBy(x => x).ToArray();
        foreach (var listed in listedFiles)
        {
            Assert.Contains(listed, actualFiles);
        }

        var compiler = new DxcShaderCompiler();
        foreach (var (fileName, entryPoints) in expectedEntries)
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
    public void PatinaMipGenerator_LinearSrgbNormalAndScalar_ProducesUnitNormalsAndExactBoxMips_ZeroGbvErrors()
    {
        const uint size = 64u;
        var mipCount = PatinaMipGenerator.ComputeMipCount(size, size);
        Assert.Equal(7u, mipCount);

        using var device = FensalirDevice.CreateHeadless(size, size, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var mipGen = new PatinaMipGenerator(device.Device, bindless);

        // 1. sRGB Albedo: R8G8B8A8_Typeless with R8G8B8A8_UNorm_SRgb SRVs & R8G8B8A8_UNorm UAVs.
        // Checkerboard of (255,255,255,255) and (0,0,0,255) -> linear average = 0.5 -> sRGB ~188 (not 128!).
        var srgbInput = new byte[size * size * 4u];
        for (uint y = 0; y < size; y++)
        {
            for (uint x = 0; x < size; x++)
            {
                var idx = (int)((y * size + x) * 4u);
                byte v = ((x + y) & 1u) == 0u ? (byte)255 : (byte)0;
                srgbInput[idx + 0] = v;
                srgbInput[idx + 1] = v;
                srgbInput[idx + 2] = v;
                srgbInput[idx + 3] = 255;
            }
        }

        // 2. Normal: R8G8B8A8_UNorm. Half (+0.8, 0, +0.6) normalized & half (-0.8, 0, +0.6) -> raw avg=(0,0,0.6) -> unit=(0,0,1).
        // Plus verify non-Z tilted normal renormalisation: (+0.6, +0.6, +0.529) & (+0.6, -0.6, +0.529) -> unit norm!
        var normalInput = new byte[size * size * 4u];
        var nA = Vector3.Normalize(new Vector3(0.8f, 0.2f, 0.6f));
        var nB = Vector3.Normalize(new Vector3(-0.8f, 0.2f, 0.6f));
        byte PackByte(float f) => (byte)Math.Clamp((int)MathF.Round(f * 255.0f), 0, 255);
        for (uint y = 0; y < size; y++)
        {
            for (uint x = 0; x < size; x++)
            {
                var idx = (int)((y * size + x) * 4u);
                var n = ((x + y) & 1u) == 0u ? nA : nB;
                normalInput[idx + 0] = PackByte(n.X * 0.5f + 0.5f);
                normalInput[idx + 1] = PackByte(n.Y * 0.5f + 0.5f);
                normalInput[idx + 2] = PackByte(n.Z * 0.5f + 0.5f);
                normalInput[idx + 3] = 255;
            }
        }

        // 3. Linear RGBA: R8G8B8A8_UNorm (linear average of 200 and 100 -> 150).
        var linearInput = new byte[size * size * 4u];
        for (uint y = 0; y < size; y++)
        {
            for (uint x = 0; x < size; x++)
            {
                var idx = (int)((y * size + x) * 4u);
                byte v = ((x + y) & 1u) == 0u ? (byte)200 : (byte)100;
                linearInput[idx + 0] = v;
                linearInput[idx + 1] = 128;
                linearInput[idx + 2] = 64;
                linearInput[idx + 3] = 255;
            }
        }

        // 4. Scalar: R8_UNorm (half 200, half 100 -> mip 6 = 150).
        var scalarInput = new byte[size * size];
        for (uint y = 0; y < size; y++)
        {
            for (uint x = 0; x < size; x++)
            {
                scalarInput[y * size + x] = ((x + y) & 1u) == 0u ? (byte)200 : (byte)100;
            }
        }

        using var srgbTex = CreateMipTexture(
            device, frameRing, bindless, Format.R8G8B8A8_Typeless, Format.R8G8B8A8_UNorm_SRgb, Format.R8G8B8A8_UNorm,
            size, mipCount, srgbInput, 4u, "PatinaTest.Srgb", out var srgbSrvs, out var srgbUavs);

        using var normalTex = CreateMipTexture(
            device, frameRing, bindless, Format.R8G8B8A8_UNorm, Format.R8G8B8A8_UNorm, Format.R8G8B8A8_UNorm,
            size, mipCount, normalInput, 4u, "PatinaTest.Normal", out var normalSrvs, out var normalUavs);

        using var linearTex = CreateMipTexture(
            device, frameRing, bindless, Format.R8G8B8A8_UNorm, Format.R8G8B8A8_UNorm, Format.R8G8B8A8_UNorm,
            size, mipCount, linearInput, 4u, "PatinaTest.LinearRgba", out var linearSrvs, out var linearUavs);

        using var scalarTex = CreateMipTexture(
            device, frameRing, bindless, Format.R8_UNorm, Format.R8_UNorm, Format.R8_UNorm,
            size, mipCount, scalarInput, 1u, "PatinaTest.ScalarR8", out var scalarSrvs, out var scalarUavs);

        var fpRgbaMip0 = GetPlacedFootprint(Format.R8G8B8A8_UNorm, size, size, 4u, out var bytesRgbaMip0);
        var fpRgbaMip6 = GetPlacedFootprint(Format.R8G8B8A8_UNorm, 1u, 1u, 4u, out var bytesRgbaMip6);
        var fpR8Mip0 = GetPlacedFootprint(Format.R8_UNorm, size, size, 1u, out var bytesR8Mip0);
        var fpR8Mip6 = GetPlacedFootprint(Format.R8_UNorm, 1u, 1u, 1u, out var bytesR8Mip6);

        using var rbSrgb0 = CreateReadback(device.Device, bytesRgbaMip0);
        using var rbSrgb6 = CreateReadback(device.Device, bytesRgbaMip6);
        using var rbNorm0 = CreateReadback(device.Device, bytesRgbaMip0);
        using var rbNorm6 = CreateReadback(device.Device, bytesRgbaMip6);
        using var rbLin0 = CreateReadback(device.Device, bytesRgbaMip0);
        using var rbLin6 = CreateReadback(device.Device, bytesRgbaMip6);
        using var rbSca0 = CreateReadback(device.Device, bytesR8Mip0);
        using var rbSca6 = CreateReadback(device.Device, bytesR8Mip6);

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

        // Regression checks: partial mipCount and invalid descriptor handles must throw WITHOUT mutating cmd or texture.State.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            mipGen.RecordGenerateMips(cmd, srgbTex, size, size, mipCount - 1u, PatinaMipMode.SrgbRgba, srgbSrvs, srgbUavs));
        Assert.Equal(ResourceStates.Common, srgbTex.State);

        var savedSrv = srgbSrvs[2];
        srgbSrvs[2] = BindlessSrv.Invalid;
        Assert.Throws<ArgumentException>(() =>
            mipGen.RecordGenerateMips(cmd, srgbTex, size, size, mipCount, PatinaMipMode.SrgbRgba, srgbSrvs, srgbUavs));
        Assert.Equal(ResourceStates.Common, srgbTex.State);
        srgbSrvs[2] = savedSrv;

        mipGen.RecordGenerateMips(cmd, srgbTex, size, size, mipCount, PatinaMipMode.SrgbRgba, srgbSrvs, srgbUavs);
        mipGen.RecordGenerateMips(cmd, normalTex, size, size, mipCount, PatinaMipMode.NormalRgba, normalSrvs, normalUavs);
        mipGen.RecordGenerateMips(cmd, linearTex, size, size, mipCount, PatinaMipMode.LinearRgba, linearSrvs, linearUavs);
        mipGen.RecordGenerateMips(cmd, scalarTex, size, size, mipCount, PatinaMipMode.LinearR, scalarSrvs, scalarUavs);

        CopySubresourceToReadback(cmd, srgbTex, 0u, rbSrgb0, fpRgbaMip0);
        CopySubresourceToReadback(cmd, srgbTex, mipCount - 1u, rbSrgb6, fpRgbaMip6);
        CopySubresourceToReadback(cmd, normalTex, 0u, rbNorm0, fpRgbaMip0);
        CopySubresourceToReadback(cmd, normalTex, mipCount - 1u, rbNorm6, fpRgbaMip6);
        CopySubresourceToReadback(cmd, linearTex, 0u, rbLin0, fpRgbaMip0);
        CopySubresourceToReadback(cmd, linearTex, mipCount - 1u, rbLin6, fpRgbaMip6);
        CopySubresourceToReadback(cmd, scalarTex, 0u, rbSca0, fpR8Mip0);
        CopySubresourceToReadback(cmd, scalarTex, mipCount - 1u, rbSca6, fpR8Mip6);

        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        // Verify sRGB mip 0 intact & mip 6 is linear box average (~188, NOT naive gamma ~128).
        var srgbM0 = ReadBytes(rbSrgb0, 4);
        var srgbM6 = ReadBytes(rbSrgb6, 4);
        Assert.Equal(255, srgbM0[0]);
        Assert.InRange(srgbM6[0], 185, 191);
        Assert.InRange(srgbM6[1], 185, 191);
        Assert.InRange(srgbM6[2], 185, 191);
        Assert.Equal(255, srgbM6[3]);

        // Verify Normal mip 6 is unit-length renormalized (0, ~0.316, ~0.949).
        var normM0 = ReadBytes(rbNorm0, 4);
        var normM6 = ReadBytes(rbNorm6, 4);
        Assert.True(normM0[0] > 180);
        var nx = normM6[0] / 255.0f * 2.0f - 1.0f;
        var ny = normM6[1] / 255.0f * 2.0f - 1.0f;
        var nz = normM6[2] / 255.0f * 2.0f - 1.0f;
        var nLen = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
        Assert.InRange(nLen, 0.97f, 1.03f);
        var expectedN = Vector3.Normalize((nA + nB) * 0.5f);
        Assert.InRange(nx, expectedN.X - 0.03f, expectedN.X + 0.03f);
        Assert.InRange(ny, expectedN.Y - 0.03f, expectedN.Y + 0.03f);
        Assert.InRange(nz, expectedN.Z - 0.03f, expectedN.Z + 0.03f);

        // Verify LinearRgba mip 6 exact box average.
        var linM6 = ReadBytes(rbLin6, 4);
        Assert.InRange(linM6[0], 149, 151);
        Assert.InRange(linM6[1], 127, 129);
        Assert.InRange(linM6[2], 63, 65);
        Assert.Equal(255, linM6[3]);

        // Verify Scalar R8 mip 0 and mip 6 exact box average.
        var scaM0 = ReadBytes(rbSca0, 1);
        var scaM6 = ReadBytes(rbSca6, 1);
        Assert.Equal(200, scaM0[0]);
        Assert.InRange(scaM6[0], 149, 151);

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

        foreach (var s in srgbSrvs) bindless.Free(s);
        foreach (var u in srgbUavs) bindless.Free(u);
        foreach (var s in normalSrvs) bindless.Free(s);
        foreach (var u in normalUavs) bindless.Free(u);
        foreach (var s in linearSrvs) bindless.Free(s);
        foreach (var u in linearUavs) bindless.Free(u);
        foreach (var s in scalarSrvs) bindless.Free(s);
        foreach (var u in scalarUavs) bindless.Free(u);
    }

    private static D3D12TrackedResource CreateMipTexture(
        FensalirDevice device,
        FrameRing frameRing,
        BindlessHeap bindless,
        Format resourceFormat,
        Format srvFormat,
        Format uavFormat,
        uint size,
        uint mipCount,
        ReadOnlySpan<byte> mip0Bytes,
        uint bpp,
        string name,
        out BindlessSrv[] perMipSrvs,
        out BindlessUav[] perMipUavs)
    {
        var desc = ResourceDescription.Texture2D(
            resourceFormat, size, size, 1, (ushort)mipCount, 1, 0, ResourceFlags.AllowUnorderedAccess);
        var res = device.Device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.CopyDest);
        res.Name = name;

        var fp = GetPlacedFootprint(srvFormat, size, size, bpp, out var totalBytes);
        using var upload = device.Device.CreateCommittedResource(
            HeapType.Upload, ResourceDescription.Buffer(totalBytes), ResourceStates.GenericRead);
        var mapped = upload.Map<byte>(0, (int)totalBytes);
        try
        {
            var rowBytes = (int)(size * bpp);
            var pitch = (int)fp.Footprint.RowPitch;
            for (var y = 0; y < (int)size; y++)
            {
                mip0Bytes.Slice(y * rowBytes, rowBytes).CopyTo(mapped.Slice(y * pitch, rowBytes));
            }
        }
        finally
        {
            upload.Unmap(0, null);
        }

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        cmd.CopyTextureRegion(new TextureCopyLocation(res, 0), 0, 0, 0, new TextureCopyLocation(upload, fp), null);
        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(res, ResourceStates.CopyDest, ResourceStates.Common));
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        perMipSrvs = new BindlessSrv[mipCount];
        perMipUavs = new BindlessUav[mipCount];
        for (uint m = 0; m < mipCount; m++)
        {
            perMipSrvs[m] = bindless.AllocateSrv(res, new ShaderResourceViewDescription
            {
                Format = srvFormat,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MostDetailedMip = m, MipLevels = 1 },
            });
            perMipUavs[m] = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
            {
                Format = uavFormat,
                ViewDimension = UnorderedAccessViewDimension.Texture2D,
                Texture2D = new Texture2DUnorderedAccessView { MipSlice = m },
            });
        }

        return new D3D12TrackedResource(res, ResourceStates.Common, name);
    }

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, uint bpp, out ulong totalBytes)
    {
        var rowPitch = ((width * bpp) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes) =>
        device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static void CopySubresourceToReadback(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource tex,
        uint subresource,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint fp)
    {
        var prev = tex.State;
        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(tex.Resource, prev, ResourceStates.CopySource, subresource));
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, fp), 0, 0, 0,
            new TextureCopyLocation(tex.Resource, subresource), null);
        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(tex.Resource, ResourceStates.CopySource, prev, subresource));
    }

    private static byte[] ReadBytes(ID3D12Resource readback, int count)
    {
        var span = readback.Map<byte>(0, count);
        try
        {
            return span.Slice(0, count).ToArray();
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }
}
