using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Fensalir.D3D12.Patina;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.Tests;

public sealed class SaltyS2dPatinaHardeningCpuTests
{
    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaIr_RejectsColonInUserNodeId()
    {
        const string colonIdIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "layer0:albedo", "type": "const_color", "version": 1, "params": { "value": [0.5, 0.5, 0.5] }, "inputs": {} }
              ],
              "outputs": { "albedo": "layer0:albedo.out" }
            }
            """;

        var ex = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(colonIdIr));
        Assert.Contains("layer0:albedo", ex.Message);
        Assert.Contains(":", ex.Message);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaIr_RejectsIdAndMismatchedCanonicalMaterialOutputs()
    {
        const string idToAlbedoIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "tiles", "version": 4, "params": {}, "inputs": {} }
              ],
              "outputs": { "albedo": "n0.id" }
            }
            """;
        var exAlbedo = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(idToAlbedoIr));
        Assert.Contains("albedo", exAlbedo.Message);
        Assert.Contains("Id", exAlbedo.Message);

        const string idToCustomMaterialOutIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "tiles", "version": 4, "params": {}, "inputs": {} }
              ],
              "outputs": { "custom_id": "n0.id" }
            }
            """;
        var exCustom = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(idToCustomMaterialOutIr));
        Assert.Contains("custom_id", exCustom.Message);
        Assert.Contains("Id", exCustom.Message);

        const string grayToEmissiveIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "const_gray", "version": 1, "params": { "value": 0.5 }, "inputs": {} }
              ],
              "outputs": { "emissive": "n0.out" }
            }
            """;
        var exEmissive = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(grayToEmissiveIr));
        Assert.Contains("emissive", exEmissive.Message);
        Assert.Contains("Gray", exEmissive.Message);

        const string grayToNormalIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "const_gray", "version": 1, "params": { "value": 0.5 }, "inputs": {} }
              ],
              "outputs": { "normal": "n0.out" }
            }
            """;
        var exNormal = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(grayToNormalIr));
        Assert.Contains("normal", exNormal.Message);
        Assert.Contains("Gray", exNormal.Message);

        const string colorToHeightIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "const_color", "version": 1, "params": { "value": [0.5, 0.5, 0.5] }, "inputs": {} }
              ],
              "outputs": { "height": "n0.out" }
            }
            """;
        var exHeight = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(colorToHeightIr));
        Assert.Contains("height", exHeight.Message);
        Assert.Contains("Color", exHeight.Message);

        // Both Color (normal_from_height) and Vec3 (stack_decode_normal) are valid for normal.
        const string validNormalsIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "const_gray", "version": 1, "params": { "value": 0.5 }, "inputs": {} },
                { "id": "n1", "type": "normal_from_height", "version": 2, "params": { "relief": 0.02, "convention": "gl" }, "inputs": { "height": "n0.out" } },
                { "id": "n2", "type": "stack_decode_normal", "version": 1, "params": {}, "inputs": { "enc": "n1.out" } }
              ],
              "outputs": { "normal": "n1.out" }
            }
            """;
        var gColorNrm = PatinaGraph.LoadIrJson(validNormalsIr);
        Assert.Equal(PatinaFieldType.Color, gColorNrm.GetOutputType(gColorNrm.Outputs["normal"]));
        var gVec3Nrm = PatinaGraph.LoadIrJson(validNormalsIr.Replace("\"normal\": \"n1.out\"", "\"normal\": \"n2.out\""));
        Assert.Equal(PatinaFieldType.Vec3, gVec3Nrm.GetOutputType(gVec3Nrm.Outputs["normal"]));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaIr_RejectsCycleBeforeStackExpand_AndToposortsSourceNodesBeforeExpand()
    {
        // Cycle involving bundle/non-bundle nodes must be caught on sourceDoc before PatinaStackExpander.Expand runs.
        const string cycleIntoSurfaceIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "s0", "type": "surface", "version": 1, "params": {}, "inputs": { "height": "a0.out" } },
                { "id": "m0", "type": "material", "version": 1, "params": {}, "inputs": { "stack": "s0.out" } },
                { "id": "a0", "type": "add", "version": 1, "params": {}, "inputs": { "a": "a1.out", "b": "a1.out" } },
                { "id": "a1", "type": "neg", "version": 1, "params": {}, "inputs": { "a": "a0.out" } }
              ],
              "outputs": {}
            }
            """;
        var ex = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(cycleIntoSurfaceIr));
        Assert.Contains("Cyclic", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Reverse-ordered bundle nodes (material before layer before surface) succeed because sourceDoc is toposorted before Expand.
        const string reverseBundleOrderIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "m0", "type": "material", "version": 1, "params": {}, "inputs": { "stack": "l0.stack" } },
                { "id": "l0", "type": "layer", "version": 1, "params": { "name": "coat", "height": { "mode": "keep" } }, "inputs": { "below": "s0.out", "surface": "s1.out" } },
                { "id": "s1", "type": "surface", "version": 1, "params": {}, "inputs": { "roughness": "g0.out" } },
                { "id": "s0", "type": "surface", "version": 1, "params": {}, "inputs": { "height": "g0.out" } },
                { "id": "g0", "type": "const_gray", "version": 1, "params": { "value": 0.4 }, "inputs": {} }
              ],
              "outputs": {}
            }
            """;
        var graph = PatinaGraph.LoadIrJson(reverseBundleOrderIr);
        Assert.NotNull(graph.Material);
        Assert.Single(graph.Layers);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaIr_10000NodeDeepChain_ParsesToposortsAndPlansWithoutStackOverflow()
    {
        const int chainLength = 10_000;
        var sb = new StringBuilder(chainLength * 110);
        sb.Append("""
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 42,
              "wrap": true,
              "nodes": [
            """);

        // Emit in reverse order (n9999 -> n9998 -> ... -> n0) so iterative DFS traverses full 10,000-node depth.
        for (var i = chainLength - 1; i >= 1; i--)
        {
            sb.Append("    { \"id\": \"n").Append(i)
              .Append("\", \"type\": \"neg\", \"version\": 1, \"params\": {}, \"inputs\": { \"a\": \"n")
              .Append(i - 1).Append(".out\" } },\n");
        }
        sb.Append("    { \"id\": \"n0\", \"type\": \"fbm\", \"version\": 2, \"params\": { \"freq\": 4, \"octaves\": 2, \"seed\": 1 }, \"inputs\": {} }\n");
        sb.Append("  ],\n");
        sb.Append("  \"outputs\": { \"height\": \"n").Append(chainLength - 1).Append(".out\" }\n");
        sb.Append('}');

        var graph = PatinaGraph.LoadIrJson(sb.ToString());
        Assert.Equal(chainLength, graph.Nodes.Count);
        Assert.Equal("n0", graph.Nodes[0].Id);
        Assert.Equal($"n{chainLength - 1}", graph.Nodes[^1].Id);

        var plan = PatinaGraphPlanner.BuildPlan(graph, 64);
        Assert.Equal(chainLength, plan.Steps.Count);
        Assert.Equal("n0", plan.Steps[0].Node.Id);
        Assert.Equal($"n{chainLength - 1}", plan.Steps[^1].Node.Id);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaIr_AtlasFeeds_PopulatesMeshPortTypes_AndValidatesTypes()
    {
        const string atlasIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 3,
              "wrap": false,
              "atlas_feeds": [
                "mesh:frame_t",
                "mesh:frame_b",
                "mesh:normal_ws",
                "mesh:coverage",
                "mesh:ao",
                "mesh:curvature",
                "mesh:thickness",
                "mesh:position_os"
              ],
              "nodes": [
                { "id": "nPos", "type": "fbm3d", "version": 1, "params": { "scale": 4.0, "seed": 5 }, "inputs": { "position": "mesh:position_os.out" } },
                { "id": "nEdge", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "mesh:curvature.out", "b": "mesh:thickness.out" } },
                { "id": "nMix", "type": "add", "version": 1, "params": {}, "inputs": { "a": "nPos.out", "b": "nEdge.out" } },
                { "id": "nSurf", "type": "surface", "version": 1, "params": {}, "inputs": { "height": "nMix.out" } },
                { "id": "nMat", "type": "material", "version": 1, "params": { "wrap": false }, "inputs": { "stack": "nSurf.out" } }
              ],
              "outputs": {}
            }
            """;

        var graph = PatinaGraph.LoadIrJson(atlasIr);
        Assert.Equal(PatinaFieldType.Vec3, graph.GetOutputType(new PatinaNodeRef("mesh:frame_t", "out")));
        Assert.Equal(PatinaFieldType.Vec3, graph.GetOutputType(new PatinaNodeRef("mesh:frame_b", "out")));
        Assert.Equal(PatinaFieldType.Vec3, graph.GetOutputType(new PatinaNodeRef("mesh:normal_ws", "out")));
        Assert.Equal(PatinaFieldType.Vec3, graph.GetOutputType(new PatinaNodeRef("mesh:position_os", "out")));
        Assert.Equal(PatinaFieldType.Gray, graph.GetOutputType(new PatinaNodeRef("mesh:coverage", "out")));
        Assert.Equal(PatinaFieldType.Gray, graph.GetOutputType(new PatinaNodeRef("mesh:ao", "out")));
        Assert.Equal(PatinaFieldType.Gray, graph.GetOutputType(new PatinaNodeRef("mesh:curvature", "out")));
        Assert.Equal(PatinaFieldType.Gray, graph.GetOutputType(new PatinaNodeRef("mesh:thickness", "out")));

        // Type mismatch against mesh:* must still fail loudly (Vec3 position_os passed to Gray-only ao.height).
        const string badMeshFeedTypeIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 3,
              "wrap": false,
              "atlas_feeds": ["mesh:position_os"],
              "nodes": [
                { "id": "n0", "type": "ao", "version": 2, "params": {}, "inputs": { "height": "mesh:position_os.out" } }
              ],
              "outputs": { "ao": "n0.out" }
            }
            """;
        var ex = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(badMeshFeedTypeIr));
        Assert.Contains("Vec3", ex.Message);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaIr_VersionAndRequiredParams_Validated()
    {
        // version == 0 and version > decl.Version reject; version <= decl.Version accepts.
        const string ver0Ir = """
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "nodes": [{ "id": "n0", "type": "fbm", "version": 0, "params": {}, "inputs": {} }],
              "outputs": { "height": "n0.out" }
            }
            """;
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(ver0Ir));

        const string verTooHighIr = """
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "nodes": [{ "id": "n0", "type": "fbm", "version": 99, "params": {}, "inputs": {} }],
              "outputs": { "height": "n0.out" }
            }
            """;
        Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(verTooHighIr));

        const string verOlderIr = """
            {
              "patina_ir": 1, "kind": "material", "seed": 1, "wrap": true,
              "nodes": [{ "id": "n0", "type": "fbm", "version": 1, "params": {}, "inputs": {} }],
              "outputs": { "height": "n0.out" }
            }
            """;
        Assert.Single(PatinaGraph.LoadIrJson(verOlderIr).Nodes);

        // Missing required params on const_color, const_gray, ramp, palette, layout reject loudly.
        string[] missingRequiredCases =
        [
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"const_color","version":1,"params":{},"inputs":{}}],"outputs":{"albedo":"n0.out"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"const_gray","version":1,"params":{},"inputs":{}}],"outputs":{"height":"n0.out"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"g","type":"const_gray","version":1,"params":{"value":0.5},"inputs":{}},{"id":"n0","type":"ramp","version":1,"params":{},"inputs":{"x":"g.out"}}],"outputs":{"albedo":"n0.out"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"palette","version":1,"params":{},"inputs":{}}],"outputs":{"albedo":"n0.color"}}""",
            """{"patina_ir":1,"kind":"material","seed":1,"wrap":true,"nodes":[{"id":"n0","type":"layout","version":1,"params":{},"inputs":{}}],"outputs":{"height":"n0.height"}}""",
        ];

        foreach (var ir in missingRequiredCases)
        {
            var ex = Assert.Throws<PatinaIrException>(() => PatinaGraph.LoadIrJson(ir));
            Assert.Contains("missing required parameter", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaGraphPlanner_SeedOverrides_PreservesExactUint32AndRejectsFloatScalarOverride()
    {
        const string ir = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "fbm", "version": 2, "params": { "freq": 4, "octaves": 3, "gain": 0.5, "seed": 7 }, "inputs": {} }
              ],
              "outputs": { "height": "n0.out" }
            }
            """;

        var graph = PatinaGraph.LoadIrJson(
            ir,
            [
                new PatinaParamBinding("noise_seed", "n0.seed"),
                new PatinaParamBinding("noise_gain", "n0.gain", 0.0f, 1.0f),
            ]);

        // 0xDEAD_BEEFu (3,735,928,559) exceeds 2^24 and cannot be represented exactly in float32.
        const uint exactSeed = 0xDEAD_BEEFu;
        var overrides = new PatinaOverrides().SetSeed("noise_seed", exactSeed);
        var plan = PatinaGraphPlanner.BuildPlan(graph, 64, seedOverrides: overrides.SeedOverrides);
        Assert.Equal((long)exactSeed, Convert.ToInt64(plan.Steps[0].Node.Params["seed"], CultureInfo.InvariantCulture));

        // Adjacent 32-bit seeds above 2^24 (16_777_217 vs 16_777_218) must produce distinct NodeKeys.
        var planA = PatinaGraphPlanner.BuildPlan(graph, 64, seedOverrides: new PatinaOverrides().SetSeed("noise_seed", 16_777_217u).SeedOverrides);
        var planB = PatinaGraphPlanner.BuildPlan(graph, 64, seedOverrides: new PatinaOverrides().SetSeed("noise_seed", 16_777_218u).SeedOverrides);
        Assert.NotEqual(planA.NodeKeys["n0"], planB.NodeKeys["n0"]);

        // Routing a Seed param through float scalarOverrides must fail loudly.
        Assert.Throws<ArgumentException>(() =>
            PatinaGraphPlanner.BuildPlan(graph, 64, scalarOverrides: new Dictionary<string, float> { ["noise_seed"] = 1234.0f }));

        // Routing a non-Seed param through seedOverrides must fail loudly.
        Assert.Throws<ArgumentException>(() =>
            PatinaGraphPlanner.BuildPlan(graph, 64, seedOverrides: new Dictionary<string, uint> { ["noise_gain"] = 42u }));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaEvaluator_ResolveOutputAndFrameSliceRollback_LeaksZeroDescriptors()
    {
        var liveSrvs = new HashSet<int>();
        var liveUavs = new HashSet<int>();
        var liveResources = new HashSet<int>();
        var retiredSlots = new List<string>();
        var nextHandle = 1;

        var key = new PatinaNodeRef("n0", "out");
        var initialRes = nextHandle++;
        var initialSrv = nextHandle++;
        var initialUav = nextHandle++;
        liveResources.Add(initialRes);
        liveSrvs.Add(initialSrv);
        liveUavs.Add(initialUav);

        var existing = new FakeSlot("old", initialRes, initialSrv, initialUav);
        var cache = new Dictionary<PatinaNodeRef, FakeSlot> { [key] = existing };

        // 1. Throw inside AllocateSrv -> resource disposed, 0 new descriptors leaked, existing slot NOT retired.
        Assert.Throws<InvalidOperationException>(() =>
            PatinaMaterialEvaluator.AllocateAndReplaceCachedSlot<FakeSlot, int, int, int>(
                cache,
                key,
                existing,
                () =>
                {
                    var r = nextHandle++;
                    liveResources.Add(r);
                    return r;
                },
                _ => throw new InvalidOperationException("srv boom"),
                _ => throw new InvalidOperationException("unreachable"),
                srv => Assert.True(liveSrvs.Remove(srv)),
                uav => Assert.True(liveUavs.Remove(uav)),
                res => Assert.True(liveResources.Remove(res)),
                old => retiredSlots.Add(old.Tag),
                (res, srv, uav) => new FakeSlot("new", res, srv, uav)));

        Assert.Single(liveResources);
        Assert.Single(liveSrvs);
        Assert.Single(liveUavs);
        Assert.Empty(retiredSlots);
        Assert.Same(existing, cache[key]);

        // 2. Throw inside AllocateUav after AllocateSrv succeeded -> SRV freed, resource disposed, existing NOT retired.
        Assert.Throws<InvalidOperationException>(() =>
            PatinaMaterialEvaluator.AllocateAndReplaceCachedSlot<FakeSlot, int, int, int>(
                cache,
                key,
                existing,
                () =>
                {
                    var r = nextHandle++;
                    liveResources.Add(r);
                    return r;
                },
                _ =>
                {
                    var s = nextHandle++;
                    liveSrvs.Add(s);
                    return s;
                },
                _ => throw new InvalidOperationException("uav boom"),
                srv => Assert.True(liveSrvs.Remove(srv)),
                uav => Assert.True(liveUavs.Remove(uav)),
                res => Assert.True(liveResources.Remove(res)),
                old => retiredSlots.Add(old.Tag),
                (res, srv, uav) => new FakeSlot("new", res, srv, uav)));

        Assert.Single(liveResources);
        Assert.Single(liveSrvs);
        Assert.Single(liveUavs);
        Assert.Empty(retiredSlots);
        Assert.Same(existing, cache[key]);

        // 3. Valid replacement retires existing ONLY after new slot succeeded.
        var replaced = PatinaMaterialEvaluator.AllocateAndReplaceCachedSlot(
            cache,
            key,
            existing,
            () =>
            {
                var r = nextHandle++;
                liveResources.Add(r);
                return r;
            },
            _ =>
            {
                var s = nextHandle++;
                liveSrvs.Add(s);
                return s;
            },
            _ =>
            {
                var u = nextHandle++;
                liveUavs.Add(u);
                return u;
            },
            srv => Assert.True(liveSrvs.Remove(srv)),
            uav => Assert.True(liveUavs.Remove(uav)),
            res => Assert.True(liveResources.Remove(res)),
            old =>
            {
                retiredSlots.Add(old.Tag);
                Assert.True(liveSrvs.Remove(old.Srv));
                Assert.True(liveUavs.Remove(old.Uav));
                Assert.True(liveResources.Remove(old.Res));
            },
            (res, srv, uav) => new FakeSlot("new", res, srv, uav));

        Assert.Equal("new", replaced.Tag);
        Assert.Same(replaced, cache[key]);
        Assert.Equal(["old"], retiredSlots);
        Assert.Single(liveResources);
        Assert.Single(liveSrvs);
        Assert.Single(liveUavs);

        // 4. FrameSlice ctor rollback disposes UploadRing if AllocateSrv throws.
        var liveRings = 0;
        Assert.Throws<InvalidOperationException>(() =>
            PatinaMaterialEvaluator.CreateFrameSliceWithRollback<int, int>(
                () =>
                {
                    liveRings++;
                    return liveRings;
                },
                _ => throw new InvalidOperationException("params srv boom"),
                _ => liveRings--));
        Assert.Equal(0, liveRings);
    }

    private sealed record FakeSlot(string Tag, int Res, int Srv, int Uav);
}

[Collection("D3D12Gpu")]
public sealed class SaltyS2dPatinaHardeningGpuTests
{
    [Fact]
    [Trait("Category", "Gpu")]
    public void Dxc_CompilesAllModifiedS2dPatinaShaders_Sm66_ZeroWarnings()
    {
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders", "Patina");
        Assert.True(Directory.Exists(shaderDir), $"Patina shader directory not found at '{shaderDir}'.");

        var modifiedEntries = new (string FileName, string[] EntryPoints)[]
        {
            ("PatinaStackHnorm.cs.hlsl", ["HistMinMax", "HistMinMaxReduce", "StackHnorm"]),
            ("PatinaPackAndWeather.cs.hlsl", ["main"]),
            ("PatinaWeather.cs.hlsl", [
                "WeatherGeo", "WeatherPick", "WeatherField", "WeatherFall",
                "WeatherMix", "WeatherCut", "HistBlock", "HistReduce", "HistLevel",
            ]),
        };

        var compiler = new DxcShaderCompiler();
        foreach (var (fileName, entryPoints) in modifiedEntries)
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
    public void StackHnorm_RangeOutput_FillsAllTexelsAtFullResolution_ConstAndNonConst()
    {
        const int res = 64;
        using var device = FensalirDevice.CreateHeadless((uint)res, (uint)res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, bindless: bindless);

        // Non-const height -> stack_hnorm -> split_vec2(range) -> roughness/metallic.
        const string nonConstIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 7,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "fbm", "version": 2, "params": { "basis": "perlin", "freq": 4, "octaves": 3, "gain": 0.5, "mode": "fbm", "seed": 11 }, "inputs": {} },
                { "id": "n1", "type": "stack_hnorm", "version": 1, "params": {}, "inputs": { "h": "n0.out" } },
                { "id": "n2", "type": "split_vec2", "version": 1, "params": {}, "inputs": { "v": "n1.range" } },
                { "id": "n3", "type": "const_color", "version": 1, "params": { "value": [0.5, 0.5, 0.5] }, "inputs": {} },
                { "id": "n4", "type": "const_gray", "version": 1, "params": { "value": 1.0 }, "inputs": {} }
              ],
              "outputs": {
                "albedo": "n3.out",
                "roughness": "n2.x",
                "metallic": "n2.y",
                "ao": "n4.out",
                "height": "n1.out"
              }
            }
            """;

        // Const height -> stack_hnorm -> split_vec2(range).
        const string constIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 7,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "const_gray", "version": 1, "params": { "value": 0.37 }, "inputs": {} },
                { "id": "n1", "type": "stack_hnorm", "version": 1, "params": {}, "inputs": { "h": "n0.out" } },
                { "id": "n2", "type": "split_vec2", "version": 1, "params": {}, "inputs": { "v": "n1.range" } },
                { "id": "n3", "type": "const_color", "version": 1, "params": { "value": [0.5, 0.5, 0.5] }, "inputs": {} },
                { "id": "n4", "type": "const_gray", "version": 1, "params": { "value": 1.0 }, "inputs": {} }
              ],
              "outputs": {
                "albedo": "n3.out",
                "roughness": "n2.x",
                "metallic": "n2.y",
                "ao": "n4.out",
                "height": "n1.out"
              }
            }
            """;

        using (var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount))
        {
            // 1. Non-const path: every texel (0,0), corners, and interior of n1.range must equal (min, max).
            var nonConstGraph = PatinaGraph.LoadIrJson(nonConstIr);
            using (var inst = evaluator.CreateInstance(nonConstGraph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true))
            {
                var slot = frameRing.BeginFrame();
                evaluator.BeginFrame(slot.Index);
                using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
                {
                    _ = evaluator.Evaluate(cmd, slot.Index, inst);
                    cmd.Close();
                    device.DirectQueue.ExecuteCommandList(cmd);
                }
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();

                var rangeSlot = inst.CachedOutputs[new PatinaNodeRef("n1", "range")];
                var rangeRg = ReadbackTextureRg32F(device, frameRing, rangeSlot.Resource, (uint)res, (uint)res);
                var min0 = rangeRg[0];
                var max0 = rangeRg[1];
                Assert.True(max0 > min0 + 0.05f, $"Expected non-trivial fbm range, got [{min0}, {max0}].");

                for (var i = 0; i < res * res; i++)
                {
                    Assert.Equal(min0, rangeRg[i * 2 + 0]);
                    Assert.Equal(max0, rangeRg[i * 2 + 1]);
                }
            }

            // 2. Const path: every texel (0,0), corners, and interior of n1.range must equal (0.37, 0.37).
            var constGraph = PatinaGraph.LoadIrJson(constIr);
            using (var instConst = evaluator.CreateInstance(constGraph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true))
            {
                var slot = frameRing.BeginFrame();
                evaluator.BeginFrame(slot.Index);
                using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
                {
                    _ = evaluator.Evaluate(cmd, slot.Index, instConst);
                    cmd.Close();
                    device.DirectQueue.ExecuteCommandList(cmd);
                }
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();

                var rangeSlot = instConst.CachedOutputs[new PatinaNodeRef("n1", "range")];
                var rangeRg = ReadbackTextureRg32F(device, frameRing, rangeSlot.Resource, (uint)res, (uint)res);
                for (var i = 0; i < res * res; i++)
                {
                    Assert.InRange(MathF.Abs(rangeRg[i * 2 + 0] - 0.37f), 0.0f, 1e-5f);
                    Assert.InRange(MathF.Abs(rangeRg[i * 2 + 1] - 0.37f), 0.0f, 1e-5f);
                }
            }
        }

        device.WaitForIdle();
        bindless.FlushAllRetired();
        Assert.Equal(0, bindless.LiveResourceCount);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void DecodeObjectNormal_ExplicitEncoding_NoHeuristicSeamFlip()
    {
        const int res = 64;
        using var device = FensalirDevice.CreateHeadless((uint)res, (uint)res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, bindless: bindless);

        const string flatIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 1,
              "wrap": true,
              "nodes": [
                { "id": "c", "type": "const_color", "version": 1, "params": { "value": [0.18, 0.15, 0.12] }, "inputs": {} },
                { "id": "r", "type": "const_gray", "version": 1, "params": { "value": 0.7 }, "inputs": {} },
                { "id": "m", "type": "const_gray", "version": 1, "params": { "value": 0.0 }, "inputs": {} },
                { "id": "h", "type": "const_gray", "version": 1, "params": { "value": 0.5 }, "inputs": {} },
                { "id": "s", "type": "surface", "version": 1, "params": {}, "inputs": { "albedo": "c.out", "roughness": "r.out", "metallic": "m.out", "height": "h.out" } },
                { "id": "mat", "type": "material", "version": 1, "params": {}, "inputs": { "stack": "s.out" } }
              ],
              "outputs": {}
            }
            """;

        var graph = PatinaGraph.LoadIrJson(flatIr);

        // Texture A: uniform (0.5, 0.5, 0.0, 1.0) in [0,1].
        // - Encoded01 decodes (0.5, 0.5, 0.0) -> (0, 0, -1) -> objN.y = 0 -> snowSlope = 0 (no snow).
        // - SignedUnit keeps (0.5, 0.5, 0.0) -> normalized (0.707, 0.707, 0) -> objN.y = 0.707 -> snowSlope = 1 (bright snow).
        var ambiguousPixels = new Vector4[res * res];
        Array.Fill(ambiguousPixels, new Vector4(0.5f, 0.5f, 0.0f, 1.0f));

        // Texture B: horizontal SignedUnit ramp from (1, 0, 0) at x=0 to (0, 1, 0) at x=res-1.
        // Midpoint x=res/2 passes directly through ~(0.5, 0.5, 0.0), where the old heuristic flipped to (0, 0, -1)!
        var rampPixels = new Vector4[res * res];
        for (var y = 0; y < res; y++)
        {
            for (var x = 0; x < res; x++)
            {
                var t = x / (float)(res - 1);
                var v = Vector3.Normalize(new Vector3(1.0f - t, t, 0.0f));
                rampPixels[y * res + x] = new Vector4(v, 1.0f);
            }
        }

        using var ambiguousTex = UploadRgba32FTexture(device, frameRing, bindless, ambiguousPixels, (uint)res, "S2d.ObjNormAmbiguous", out var ambiguousSrv);
        using var rampTex = UploadRgba32FTexture(device, frameRing, bindless, rampPixels, (uint)res, "S2d.ObjNormRamp", out var rampSrv);

        try
        {
            using var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount);
            using var instance = evaluator.CreateInstance(graph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true);

            byte[] EvalSnow(PatinaOverrides ov, PatinaMeshMapInputs maps)
            {
                var slot = frameRing.BeginFrame();
                evaluator.BeginFrame(slot.Index);
                using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
                {
                    _ = evaluator.Evaluate(cmd, slot.Index, instance, ov, maps);
                    cmd.Close();
                    device.DirectQueue.ExecuteCommandList(cmd);
                }
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();
                return ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
            }

            var baseAlb = EvalSnow(new PatinaOverrides(), PatinaMeshMapInputs.None);
            var snowOv = new PatinaOverrides().SetWeathering(new PatinaWeatheringParams(Snow: 0.95f, Seed: 17u));

            var encoded01Alb = EvalSnow(snowOv, new PatinaMeshMapInputs(ObjectNormalSrv: ambiguousSrv, ObjectNormalEncoding: PatinaNormalEncoding.Encoded01));
            var signedUnitAlb = EvalSnow(snowOv, new PatinaMeshMapInputs(ObjectNormalSrv: ambiguousSrv, ObjectNormalEncoding: PatinaNormalEncoding.SignedUnit));

            var lumBase = ComputeMeanLinearLuminance(baseAlb);
            var lumEncoded01 = ComputeMeanLinearLuminance(encoded01Alb);
            var lumSignedUnit = ComputeMeanLinearLuminance(signedUnitAlb);

            Assert.InRange(MathF.Abs(lumEncoded01 - lumBase), 0.0f, 0.005f);
            Assert.True(lumSignedUnit > lumBase + 0.25f, $"Expected SignedUnit (0.5,0.5,0) to accumulate snow (base={lumBase:F3}, signed={lumSignedUnit:F3}).");

            // Check ramp under SignedUnit: snow luminance at x=res/2 (n=(0.707,0.707,0)) must remain monotonic & snowy (no seam flip!).
            var rampAlb = EvalSnow(snowOv, new PatinaMeshMapInputs(ObjectNormalSrv: rampSrv, ObjectNormalEncoding: PatinaNormalEncoding.SignedUnit));
            var lumLeft = ComputeColumnLuminance(rampAlb, res, 0);
            var lumMid = ComputeColumnLuminance(rampAlb, res, res / 2);
            var lumRight = ComputeColumnLuminance(rampAlb, res, res - 1);
            Assert.InRange(MathF.Abs(lumLeft - lumBase), 0.0f, 0.005f);
            Assert.True(lumMid > lumBase + 0.25f, $"Expected monotonic snow across SignedUnit midpoint (base={lumBase:F3}, mid={lumMid:F3}).");
            Assert.True(lumRight > lumBase + 0.25f, $"Expected snow at SignedUnit +Y end (base={lumBase:F3}, right={lumRight:F3}).");
        }
        finally
        {
            bindless.Retire(ambiguousSrv);
            bindless.Retire(rampSrv);
        }

        device.WaitForIdle();
        bindless.FlushAllRetired();
        Assert.Equal(0, bindless.LiveResourceCount);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void HistBlock_Groupshared_MatchesReferenceHistogramAndLevels()
    {
        const int res = 128; // 8x8 blocks of 16x16
        using var device = FensalirDevice.CreateHeadless((uint)res, (uint)res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, bindless: bindless);

        // Build deterministic non-uniform float data spanning [-1.5, 4.25].
        var srcValues = new float[res * res];
        var minVal = float.MaxValue;
        var maxVal = float.MinValue;
        for (var y = 0; y < res; y++)
        {
            for (var x = 0; x < res; x++)
            {
                var u = (x + 0.5f) / res;
                var v = (y + 0.5f) / res;
                var val = -1.5f + 5.75f * (0.6f * u * u + 0.4f * MathF.Sin(v * MathF.PI));
                srcValues[y * res + x] = val;
                minVal = MathF.Min(minVal, val);
                maxVal = MathF.Max(maxVal, val);
            }
        }

        // Compute exact CPU reference matching HistMinMax + HistBlock + HistReduce + HistLevel.
        const float pLo = 0.15f;
        const float pHi = 0.85f;
        var spread = maxVal - minVal;
        var scale = spread > 0.0f ? 256.0f / spread : 0.0f;
        var refHist = new uint[256];
        foreach (var v in srcValues)
        {
            var s = (v - minVal) * scale;
            var bin = s >= 0.0f ? Math.Min((uint)MathF.Floor(s), 255u) : 0u;
            refHist[bin]++;
        }

        static float RefQuantile(uint[] hist, float q, float total, float lo, float binWidth)
        {
            var goal = q * total;
            var cum = 0.0f;
            var last = 0u;
            for (var b = 0u; b < 256u; b++)
            {
                var c = (float)hist[b];
                if (c > 0.0f)
                {
                    if (cum + c >= goal)
                    {
                        var frac = Math.Clamp((goal - cum) / c, 0.0f, 1.0f);
                        return lo + (b + frac) * binWidth;
                    }
                    last = b;
                }
                cum += c;
            }
            return lo + (last + 1u) * binWidth;
        }

        var refTotal = (float)(res * res);
        var refBinW = (maxVal - minVal) / 256.0f;
        var refQLo = RefQuantile(refHist, pLo, refTotal, minVal, refBinW);
        var refQHi = RefQuantile(refHist, pHi, refTotal, minVal, refBinW);

        using var srcTex = UploadR32FTexture(device, frameRing, bindless, srcValues, (uint)res, "S2d.HistSrc", out var srcSrv);
        using var dstTracked = new D3D12TrackedResource(
            device.Device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(Format.R32G32B32A32_Float, 1u, 1u, 1, 1),
                ResourceStates.Common),
            ResourceStates.Common,
            "S2d.HistDst1x1");

        try
        {
            using var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount);
            var slot = frameRing.BeginFrame();
            evaluator.BeginFrame(slot.Index);
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
            {
                evaluator.RunHistogramLevelsForTest(cmd, slot.Index, res, srcTex, srcSrv, dstTracked, 1u, pLo, pHi);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var gpuLevels = ReadbackTextureRgba32F(device, frameRing, dstTracked, 1u, 1u);
            Assert.InRange(MathF.Abs(gpuLevels[0] - refQLo), 0.0f, 1e-4f);
            Assert.InRange(MathF.Abs(gpuLevels[1] - refQHi), 0.0f, 1e-4f);
            Assert.InRange(MathF.Abs(gpuLevels[2] - minVal), 0.0f, 1e-5f);
            Assert.InRange(MathF.Abs(gpuLevels[3] - maxVal), 0.0f, 1e-5f);
        }
        finally
        {
            bindless.Retire(srcSrv);
        }

        device.WaitForIdle();
        bindless.FlushAllRetired();
        Assert.Equal(0, bindless.LiveResourceCount);
    }

    private static D3D12TrackedResource UploadR32FTexture(
        FensalirDevice device,
        FrameRing frameRing,
        BindlessHeap bindless,
        ReadOnlySpan<float> values,
        uint size,
        string name,
        out BindlessSrv srv)
    {
        var res = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R32_Float, size, size, 1, 1),
            ResourceStates.CopyDest);
        res.Name = name;
        var rowPitch = ((size * 4u) + 255u) & ~255u;
        var totalBytes = (ulong)rowPitch * size;
        using var upload = device.Device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(totalBytes), ResourceStates.GenericRead);
        var mapped = upload.Map<byte>(0, (int)totalBytes);
        try
        {
            var rawBytes = MemoryMarshal.AsBytes(values);
            for (var y = 0; y < (int)size; y++)
            {
                rawBytes.Slice(y * (int)size * 4, (int)size * 4).CopyTo(mapped.Slice(y * (int)rowPitch, (int)size * 4));
            }
        }
        finally
        {
            upload.Unmap(0, null);
        }

        var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R32_Float, size, size, 1, rowPitch) };
        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        cmd.CopyTextureRegion(new TextureCopyLocation(res, 0), 0, 0, 0, new TextureCopyLocation(upload, fp), null);
        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(res, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource));
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
        {
            Format = Format.R32_Float,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        });
        return new D3D12TrackedResource(res, ResourceStates.NonPixelShaderResource, name);
    }

    private static D3D12TrackedResource UploadRgba32FTexture(
        FensalirDevice device,
        FrameRing frameRing,
        BindlessHeap bindless,
        ReadOnlySpan<Vector4> pixels,
        uint size,
        string name,
        out BindlessSrv srv)
    {
        var res = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R32G32B32A32_Float, size, size, 1, 1),
            ResourceStates.CopyDest);
        res.Name = name;
        var rowPitch = ((size * 16u) + 255u) & ~255u;
        var totalBytes = (ulong)rowPitch * size;
        using var upload = device.Device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(totalBytes), ResourceStates.GenericRead);
        var mapped = upload.Map<byte>(0, (int)totalBytes);
        try
        {
            var rawBytes = MemoryMarshal.AsBytes(pixels);
            for (var y = 0; y < (int)size; y++)
            {
                rawBytes.Slice(y * (int)size * 16, (int)size * 16).CopyTo(mapped.Slice(y * (int)rowPitch, (int)size * 16));
            }
        }
        finally
        {
            upload.Unmap(0, null);
        }

        var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R32G32B32A32_Float, size, size, 1, rowPitch) };
        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        cmd.CopyTextureRegion(new TextureCopyLocation(res, 0), 0, 0, 0, new TextureCopyLocation(upload, fp), null);
        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(res, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource));
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
        {
            Format = Format.R32G32B32A32_Float,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        });
        return new D3D12TrackedResource(res, ResourceStates.NonPixelShaderResource, name);
    }

    private static float[] ReadbackTextureRg32F(
        FensalirDevice device, FrameRing frameRing, D3D12TrackedResource tex, uint w, uint h)
    {
        var rowPitch = ((w * 8u) + 255u) & ~255u;
        var total = (ulong)rowPitch * h;
        using var rb = device.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(total), ResourceStates.CopyDest);
        var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R32G32_Float, w, h, 1, rowPitch) };

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        var prev = tex.State;
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(rb, fp), 0, 0, 0, new TextureCopyLocation(tex.Resource, 0), null);
        tex.Transition(cmd, prev);
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var result = new float[w * h * 2u];
        var span = rb.Map<byte>(0, (int)total);
        try
        {
            for (var y = 0; y < (int)h; y++)
            {
                var row = MemoryMarshal.Cast<byte, float>(span.Slice(y * (int)rowPitch, (int)w * 8));
                row.CopyTo(result.AsSpan(y * (int)w * 2, (int)w * 2));
            }
        }
        finally
        {
            rb.Unmap(0, null);
        }
        return result;
    }

    private static float[] ReadbackTextureRgba32F(
        FensalirDevice device, FrameRing frameRing, D3D12TrackedResource tex, uint w, uint h)
    {
        var rowPitch = ((w * 16u) + 255u) & ~255u;
        var total = (ulong)rowPitch * h;
        using var rb = device.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(total), ResourceStates.CopyDest);
        var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R32G32B32A32_Float, w, h, 1, rowPitch) };

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        var prev = tex.State;
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(rb, fp), 0, 0, 0, new TextureCopyLocation(tex.Resource, 0), null);
        tex.Transition(cmd, prev);
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var result = new float[w * h * 4u];
        var span = rb.Map<byte>(0, (int)total);
        try
        {
            for (var y = 0; y < (int)h; y++)
            {
                var row = MemoryMarshal.Cast<byte, float>(span.Slice(y * (int)rowPitch, (int)w * 16));
                row.CopyTo(result.AsSpan(y * (int)w * 4, (int)w * 4));
            }
        }
        finally
        {
            rb.Unmap(0, null);
        }
        return result;
    }

    private static byte[] ReadbackTextureRgba8(
        FensalirDevice device, FrameRing frameRing, D3D12TrackedResource tex, Format fpFormat, uint w, uint h, uint mip)
    {
        var rowPitch = ((w * 4u) + 255u) & ~255u;
        var total = (ulong)rowPitch * h;
        using var rb = device.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(total), ResourceStates.CopyDest);
        var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(fpFormat, w, h, 1, rowPitch) };

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        var prev = tex.State;
        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(tex.Resource, prev, ResourceStates.CopySource, mip));
        cmd.CopyTextureRegion(new TextureCopyLocation(rb, fp), 0, 0, 0, new TextureCopyLocation(tex.Resource, mip), null);
        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(tex.Resource, ResourceStates.CopySource, prev, mip));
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
        finally
        {
            rb.Unmap(0, null);
        }
        return result;
    }

    private static float SrgbToLinear(byte b)
    {
        var c = b / 255.0f;
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    private static float ComputeMeanLinearLuminance(byte[] srgbRgba)
    {
        double sum = 0;
        var count = srgbRgba.Length / 4;
        for (var i = 0; i < count; i++)
        {
            var idx = i * 4;
            sum += SrgbToLinear(srgbRgba[idx + 0]) * 0.2126f
                 + SrgbToLinear(srgbRgba[idx + 1]) * 0.7152f
                 + SrgbToLinear(srgbRgba[idx + 2]) * 0.0722f;
        }
        return (float)(sum / count);
    }

    private static float ComputeColumnLuminance(byte[] srgbRgba, int res, int x)
    {
        double sum = 0;
        for (var y = 0; y < res; y++)
        {
            var idx = (y * res + x) * 4;
            sum += SrgbToLinear(srgbRgba[idx + 0]) * 0.2126f
                 + SrgbToLinear(srgbRgba[idx + 1]) * 0.7152f
                 + SrgbToLinear(srgbRgba[idx + 2]) * 0.0722f;
        }
        return (float)(sum / res);
    }
}
