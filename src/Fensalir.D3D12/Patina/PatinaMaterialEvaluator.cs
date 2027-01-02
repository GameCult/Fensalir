using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12.Patina;

/// <summary>
/// Runtime SM 6.6 GPU evaluator for Patina v1.1.0 IR graphs.
/// Compiles fixed node-type compute PSOs once (zero per-recipe shader compile),
/// caches clean subgraphs per material instance, packs PBR outputs into mip-chained
/// D3D12 textures, and applies optional localized mesh-map weathering.
/// </summary>
public sealed unsafe partial class PatinaMaterialEvaluator : IDisposable
{
    private const int DefaultUploadRingBytes = 4 * 1024 * 1024;

    private static readonly HashSet<string> SupportedNodeKinds = new(StringComparer.Ordinal)
    {
        // Math / core
        "const_gray", "const_color", "add", "sub", "mul", "div", "neg", "min", "max", "abs", "clamp",
        "split_vec2", "smoothstep", "levels", "mix", "ramp", "tile_random", "fbm", "value_noise", "worley", "fine_detail",
        "stack_height", "stack_mix", "stack_occlude", "stack_hnorm", "stack_decode_normal",
        "blur", "warp", "normal_from_height", "ao", "weather",
        // Filters
        "aniso_noise", "palette", "curvature", "cavity", "water_stains", "crack_open", "layout", "planks", "broken_plates", "cast_concrete",
        // Masonry
        "masonry", "stone_faces", "fill_joints", "bricks", "aggregate",
        // Organic & allowlisted pre-ported pixel nodes
        "rocks", "colonies", "plants", OwnClayTilesType, OwnSlateLauzesType,
    };

    public static bool IsSupportedNodeKind(string kind) =>
        !string.IsNullOrEmpty(kind) && SupportedNodeKinds.Contains(kind);

    public static bool IsSupportedOwnNodeKind(string kind) =>
        kind is OwnClayTilesType or OwnSlateLauzesType;

    internal static void ValidateGraphSupported(
        PatinaGraph graph,
        IReadOnlyList<PatinaIrNode>? effectiveNodes = null,
        bool checkOwnWgslHash = true)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var nodes = effectiveNodes ?? graph.Nodes;
        for (var i = 0; i < nodes.Count; i++)
        {
            ValidateNodeSupported(graph, nodes[i], checkOwnWgslHash);
        }
    }

    internal static void ValidateNodeSupported(PatinaGraph graph, PatinaIrNode node, bool checkOwnWgslHash = true)
    {
        if (!IsSupportedNodeKind(node.Type))
        {
            if (node.Type.StartsWith("own_", StringComparison.Ordinal))
            {
                throw new NotSupportedException(
                    $"PatinaMaterialEvaluator does not support custom 'own_*' node '{node.Type}' (node '{node.Id}'); only allowlisted pre-ported own nodes [{OwnClayTilesType}, {OwnSlateLauzesType}] are supported.");
            }

            throw new NotSupportedException(
                $"PatinaMaterialEvaluator does not yet implement node type '{node.Type}' (node '{node.Id}').");
        }

        if (node.Type == "colonies")
        {
            ValidateColoniesSupported(node);
        }
        else if (checkOwnWgslHash && node.Type == OwnClayTilesType)
        {
            ValidateOwnWgslHash(graph, node, OwnClayTilesSha256);
        }
        else if (checkOwnWgslHash && node.Type == OwnSlateLauzesType)
        {
            ValidateOwnWgslHash(graph, node, OwnSlateLauzesSha256);
        }
    }

    private void ReleaseIfNonNull(PooledTex? tex)
    {
        if (tex is not null)
        {
            texturePool.Release(tex);
        }
    }

    private delegate void PatinaStepHandler(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs);

    private readonly ID3D12Device device;
    private readonly BindlessHeap bindless;
    private readonly PatinaMipGenerator mipGenerator;
    private readonly FrameSlice[] frameSlices;
    private readonly PatinaTexturePool texturePool;
    private readonly List<ID3D12PipelineState> psos = [];
    private readonly Dictionary<string, PatinaStepHandler> stepHandlers = new(StringComparer.Ordinal);

    internal static int RootConstantsSizeBytes => Unsafe.SizeOf<PatinaRootConstantsGpu>();

    private readonly ID3D12PipelineState mathPso;
    private readonly ID3D12PipelineState smoothstepPso;
    private readonly ID3D12PipelineState levelsPso;
    private readonly ID3D12PipelineState mixPso;
    private readonly ID3D12PipelineState rampPso;
    private readonly ID3D12PipelineState tileRandomPso;
    private readonly ID3D12PipelineState fbmPso;
    private readonly ID3D12PipelineState valueNoisePso;
    private readonly ID3D12PipelineState worleyPso;
    private readonly ID3D12PipelineState fineDetailPso;
    private readonly ID3D12PipelineState stackHeightPso;
    private readonly ID3D12PipelineState stackMixPso;
    private readonly ID3D12PipelineState stackOccludePso;
    private readonly ID3D12PipelineState histMinMaxPso;
    private readonly ID3D12PipelineState histMinMaxReducePso;
    private readonly ID3D12PipelineState stackHnormPso;
    private readonly ID3D12PipelineState stackDecodeNormalPso;
    private readonly ID3D12PipelineState blurAxisPso;
    private readonly ID3D12PipelineState blurDownPso;
    private readonly ID3D12PipelineState blurUpPso;
    private readonly ID3D12PipelineState warpPso;
    private readonly ID3D12PipelineState normalFromHeightPso;
    private readonly ID3D12PipelineState aoPso;
    private readonly ID3D12PipelineState weatherGeoPso;
    private readonly ID3D12PipelineState weatherPickPso;
    private readonly ID3D12PipelineState weatherFieldPso;
    private readonly ID3D12PipelineState weatherFallPso;
    private readonly ID3D12PipelineState weatherMixPso;
    private readonly ID3D12PipelineState weatherCutPso;
    private readonly ID3D12PipelineState histBlockPso;
    private readonly ID3D12PipelineState histReducePso;
    private readonly ID3D12PipelineState histLevelPso;
    private readonly ID3D12PipelineState packAndWeatherPso;
    private readonly ID3D12PipelineState jfaInitPso;
    private readonly ID3D12PipelineState jfaStepPso;
    private readonly ID3D12PipelineState masonryMarkPso;
    private readonly ID3D12PipelineState stoneMarkPso;
    private readonly ID3D12PipelineState masonryBoxPso;
    private readonly ID3D12PipelineState exposurePso;

    private bool disposed;

    public PatinaMaterialEvaluator(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        int frameCount = FrameRing.DefaultFrameCount,
        DxcShaderCompiler? compiler = null,
        string? shaderDirectory = null)
        : this(
            (fensalirDevice ?? throw new ArgumentNullException(nameof(fensalirDevice))).Device,
            bindless,
            frameCount,
            compiler,
            shaderDirectory)
    {
    }

    public PatinaMaterialEvaluator(
        ID3D12Device device,
        BindlessHeap bindless,
        int frameCount = FrameRing.DefaultFrameCount,
        DxcShaderCompiler? compiler = null,
        string? shaderDirectory = null)
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }

        compiler ??= new DxcShaderCompiler();
        var dir = string.IsNullOrWhiteSpace(shaderDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "Shaders", "Patina")
            : shaderDirectory;

        frameSlices = new FrameSlice[frameCount];
        texturePool = new PatinaTexturePool(device, bindless);

        try
        {
            mipGenerator = new PatinaMipGenerator(device, bindless, compiler, dir);
            for (var i = 0; i < frameCount; i++)
            {
                frameSlices[i] = new FrameSlice(device, bindless, DefaultUploadRingBytes, $"Fensalir.Patina.Upload.{i}");
            }

            mathPso = CreatePso(compiler, dir, "PatinaMath.cs.hlsl", "main", "Patina.Math");
            smoothstepPso = CreatePso(compiler, dir, "PatinaTone.cs.hlsl", "SmoothstepMain", "Patina.Smoothstep");
            levelsPso = CreatePso(compiler, dir, "PatinaTone.cs.hlsl", "LevelsMain", "Patina.Levels");
            mixPso = CreatePso(compiler, dir, "PatinaTone.cs.hlsl", "MixMain", "Patina.Mix");
            rampPso = CreatePso(compiler, dir, "PatinaRamp.cs.hlsl", "main", "Patina.Ramp");
            tileRandomPso = CreatePso(compiler, dir, "PatinaTileRandom.cs.hlsl", "main", "Patina.TileRandom");
            fbmPso = CreatePso(compiler, dir, "PatinaFbm.cs.hlsl", "main", "Patina.Fbm");
            valueNoisePso = CreatePso(compiler, dir, "PatinaValueNoise.cs.hlsl", "main", "Patina.ValueNoise");
            worleyPso = CreatePso(compiler, dir, "PatinaWorley.cs.hlsl", "main", "Patina.Worley");
            fineDetailPso = CreatePso(compiler, dir, "PatinaFineDetail.cs.hlsl", "main", "Patina.FineDetail");
            stackHeightPso = CreatePso(compiler, dir, "PatinaStackHeight.cs.hlsl", "main", "Patina.StackHeight");
            stackMixPso = CreatePso(compiler, dir, "PatinaStackMix.cs.hlsl", "main", "Patina.StackMix");
            stackOccludePso = CreatePso(compiler, dir, "PatinaStackOcclude.cs.hlsl", "main", "Patina.StackOcclude");
            histMinMaxPso = CreatePso(compiler, dir, "PatinaStackHnorm.cs.hlsl", "HistMinMax", "Patina.HistMinMax");
            histMinMaxReducePso = CreatePso(compiler, dir, "PatinaStackHnorm.cs.hlsl", "HistMinMaxReduce", "Patina.HistMinMaxReduce");
            stackHnormPso = CreatePso(compiler, dir, "PatinaStackHnorm.cs.hlsl", "StackHnorm", "Patina.StackHnorm");
            stackDecodeNormalPso = CreatePso(compiler, dir, "PatinaStackDecodeNormal.cs.hlsl", "main", "Patina.StackDecodeNormal");

            blurAxisPso = CreatePso(compiler, dir, "PatinaBlur.cs.hlsl", "BlurAxis", "Patina.BlurAxis");
            blurDownPso = CreatePso(compiler, dir, "PatinaBlur.cs.hlsl", "BlurDown", "Patina.BlurDown");
            blurUpPso = CreatePso(compiler, dir, "PatinaBlur.cs.hlsl", "BlurUp", "Patina.BlurUp");
            warpPso = CreatePso(compiler, dir, "PatinaWarp.cs.hlsl", "main", "Patina.Warp");
            normalFromHeightPso = CreatePso(compiler, dir, "PatinaNormalFromHeight.cs.hlsl", "main", "Patina.NormalFromHeight");
            aoPso = CreatePso(compiler, dir, "PatinaAo.cs.hlsl", "main", "Patina.Ao");

            weatherGeoPso = CreatePso(compiler, dir, "PatinaWeather.cs.hlsl", "WeatherGeo", "Patina.WeatherGeo");
            weatherPickPso = CreatePso(compiler, dir, "PatinaWeather.cs.hlsl", "WeatherPick", "Patina.WeatherPick");
            weatherFieldPso = CreatePso(compiler, dir, "PatinaWeather.cs.hlsl", "WeatherField", "Patina.WeatherField");
            weatherFallPso = CreatePso(compiler, dir, "PatinaWeather.cs.hlsl", "WeatherFall", "Patina.WeatherFall");
            weatherMixPso = CreatePso(compiler, dir, "PatinaWeather.cs.hlsl", "WeatherMix", "Patina.WeatherMix");
            weatherCutPso = CreatePso(compiler, dir, "PatinaWeather.cs.hlsl", "WeatherCut", "Patina.WeatherCut");
            histBlockPso = CreatePso(compiler, dir, "PatinaWeather.cs.hlsl", "HistBlock", "Patina.HistBlock");
            histReducePso = CreatePso(compiler, dir, "PatinaWeather.cs.hlsl", "HistReduce", "Patina.HistReduce");
            histLevelPso = CreatePso(compiler, dir, "PatinaWeather.cs.hlsl", "HistLevel", "Patina.HistLevel");
            packAndWeatherPso = CreatePso(compiler, dir, "PatinaPackAndWeather.cs.hlsl", "main", "Patina.PackAndWeather");

            jfaInitPso = CreatePso(compiler, dir, "PatinaJfa.cs.hlsl", "JfaInit", "Patina.JfaInit");
            jfaStepPso = CreatePso(compiler, dir, "PatinaJfa.cs.hlsl", "JfaStep", "Patina.JfaStep");
            masonryMarkPso = CreatePso(compiler, dir, "PatinaPieceMark.cs.hlsl", "MasonryMark", "Patina.MasonryMark");
            stoneMarkPso = CreatePso(compiler, dir, "PatinaPieceMark.cs.hlsl", "StoneMark", "Patina.StoneMark");
            masonryBoxPso = CreatePso(compiler, dir, "PatinaPieceMark.cs.hlsl", "MasonryBox", "Patina.MasonryBox");
            exposurePso = CreatePso(compiler, dir, "PatinaExposure.cs.hlsl", "Exposure", "Patina.Exposure");

            RegisterFiltersHandlers(compiler, dir);
            RegisterMasonryHandlers(compiler, dir);
            RegisterOrganicAndPixelHandlers(compiler, dir);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    partial void RegisterFiltersHandlers(DxcShaderCompiler compiler, string dir);
    partial void RegisterMasonryHandlers(DxcShaderCompiler compiler, string dir);
    partial void RegisterOrganicAndPixelHandlers(DxcShaderCompiler compiler, string dir);

    public void BeginFrame(int frameSlotIndex)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidateFrameSlot(frameSlotIndex);
        frameSlices[frameSlotIndex].Reset(bindless);
    }

    public PatinaMaterialInstance CreateInstance(
        PatinaGraph graph,
        int resolution = 512,
        PatinaNormalConvention normalConvention = PatinaNormalConvention.OpenGl,
        PatinaMeshMapInputs? meshMaps = null,
        bool enableDirtySubgraphCache = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(graph);
        return new PatinaMaterialInstance(
            device,
            bindless,
            graph,
            resolution,
            normalConvention,
            meshMaps ?? PatinaMeshMapInputs.None,
            enableDirtySubgraphCache);
    }

    public PatinaEvalStats Evaluate(
        ID3D12GraphicsCommandList cmd,
        int frameSlotIndex,
        PatinaMaterialInstance instance,
        PatinaOverrides? overrides = null,
        PatinaMeshMapInputs? meshMapsOverride = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(instance);
        ObjectDisposedException.ThrowIf(instance.IsDisposed, instance);
        ObjectDisposedException.ThrowIf(instance.Outputs.IsDisposed, instance.Outputs);
        ValidateFrameSlot(frameSlotIndex);

        var slice = frameSlices[frameSlotIndex];
        var effectiveGraph = PrepareEffectiveGraph(instance.Graph, instance.NormalConvention, overrides?.Seed);
        var plan = PatinaGraphPlanner.Plan(
            effectiveGraph,
            instance.Resolution,
            overrides?.ScalarOverrides,
            overrides?.ColorOverrides,
            overrides?.SeedOverrides);

        return EvaluatePlan(
            cmd,
            frameSlotIndex,
            instance,
            plan,
            overrides?.Weathering ?? PatinaWeatheringParams.None,
            meshMapsOverride ?? instance.DefaultMeshMaps);
    }

    internal PatinaEvalStats EvaluatePlan(
        ID3D12GraphicsCommandList cmd,
        int frameSlotIndex,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaWeatheringParams weatheringParams = default,
        PatinaMeshMapInputs? meshMapsOverride = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(instance);
        ObjectDisposedException.ThrowIf(instance.IsDisposed, instance);
        ObjectDisposedException.ThrowIf(instance.Outputs.IsDisposed, instance.Outputs);
        ArgumentNullException.ThrowIfNull(plan);
        ValidateFrameSlot(frameSlotIndex);

        ValidateGraphSupported(instance.Graph, checkOwnWgslHash: true);
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            ValidateNodeSupported(instance.Graph, plan.Steps[i].Node, checkOwnWgslHash: true);
        }

        var weathering = weatheringParams.Validated();

        var slice = frameSlices[frameSlotIndex];
        var effectiveSeed = plan.Seed;
        IReadOnlySet<string>? dirtyNodes = null;
        if (instance.EnableDirtySubgraphCache &&
            instance.LastPlan is not null &&
            instance.LastEffectiveSeed == effectiveSeed)
        {
            dirtyNodes = PatinaGraphPlanner.ComputeDirtyNodes(instance.LastPlan, plan);
        }

        bindless.Bind(cmd);
        cmd.SetComputeRootSignature(bindless.RootSignature);

        var transientSlots = instance.EnableDirtySubgraphCache
            ? null
            : new PooledTex[plan.Slots.Count];

        var executedSteps = 0;
        var skippedCachedSteps = 0;

        try
        {
            if (transientSlots is not null)
            {
                for (var i = 0; i < plan.Slots.Count; i++)
                {
                    transientSlots[i] = texturePool.Acquire(plan.Slots[i].DxgiFormat, plan.Resolution, plan.Resolution);
                }
            }

            foreach (var step in plan.Steps)
            {
                if (instance.EnableDirtySubgraphCache &&
                    dirtyNodes is not null &&
                    !dirtyNodes.Contains(step.Node.Id) &&
                    AreAllOutputsCached(instance, step))
                {
                    skippedCachedSteps++;
                    continue;
                }

                executedSteps++;
                ExecuteStep(cmd, slice, instance, plan, step, transientSlots);

                if (instance.EnableDirtySubgraphCache)
                {
                    foreach (var o in step.Outputs)
                    {
                        instance.CachedOutputs[o.OutputRef].NodeKey = step.NodeKey;
                    }
                }
            }

            // Pack canonical material channels + optional live mesh-map weathering into mip 0 of all 5 outputs.
            var meshMaps = meshMapsOverride ?? instance.DefaultMeshMaps;
            ExecutePackAndWeather(cmd, slice, instance, plan, transientSlots, meshMaps, weathering);
        }
        finally
        {
            if (transientSlots is not null)
            {
                for (var i = 0; i < transientSlots.Length; i++)
                {
                    ReleaseIfNonNull(transientSlots[i]);
                }
            }
        }

        // Generate full mip chains across all 5 output textures -> FinalMipState (NonPixelShaderResource | PixelShaderResource).
        var outputs = instance.Outputs;
        var res = (uint)instance.Resolution;
        var mipCount = outputs.MipCount;
        mipGenerator.RecordGenerateMips(
            cmd, outputs.AlbedoChannel.Resource, res, res, mipCount, PatinaMipMode.SrgbRgba,
            outputs.AlbedoChannel.PerMipSrvs, outputs.AlbedoChannel.PerMipUavs);
        mipGenerator.RecordGenerateMips(
            cmd, outputs.NormalChannel.Resource, res, res, mipCount, PatinaMipMode.NormalRgba,
            outputs.NormalChannel.PerMipSrvs, outputs.NormalChannel.PerMipUavs);
        mipGenerator.RecordGenerateMips(
            cmd, outputs.MetallicRoughnessChannel.Resource, res, res, mipCount, PatinaMipMode.LinearRgba,
            outputs.MetallicRoughnessChannel.PerMipSrvs, outputs.MetallicRoughnessChannel.PerMipUavs);
        mipGenerator.RecordGenerateMips(
            cmd, outputs.OcclusionChannel.Resource, res, res, mipCount, PatinaMipMode.LinearR,
            outputs.OcclusionChannel.PerMipSrvs, outputs.OcclusionChannel.PerMipUavs);
        mipGenerator.RecordGenerateMips(
            cmd, outputs.HeightChannel.Resource, res, res, mipCount, PatinaMipMode.LinearR,
            outputs.HeightChannel.PerMipSrvs, outputs.HeightChannel.PerMipUavs);

        instance.LastPlan = plan;
        instance.LastEffectiveSeed = effectiveSeed;
        outputs.Version++;

        return new PatinaEvalStats(
            TotalSteps: plan.Steps.Count,
            ExecutedSteps: executedSteps,
            SkippedCachedSteps: skippedCachedSteps,
            FoldedConstants: plan.FoldedConstants.Count);
    }

    private static PatinaGraph PrepareEffectiveGraph(
        PatinaGraph graph,
        PatinaNormalConvention convention,
        uint? seedOverride)
    {
        var needSeed = seedOverride.HasValue && seedOverride.Value != graph.ExpandedDocument.Seed;
        var needConv = convention != graph.NormalConvention;
        if (!needSeed && !needConv)
        {
            return graph;
        }

        var doc = graph.ExpandedDocument;
        if (needSeed)
        {
            doc = doc with { Seed = seedOverride!.Value };
        }

        if (needConv)
        {
            var convStr = convention == PatinaNormalConvention.DirectX ? "dx" : "gl";
            var updatedNodes = new List<PatinaIrNode>(doc.Nodes.Count);
            foreach (var n in doc.Nodes)
            {
                if (n.Type == "normal_from_height" &&
                    n.Id.EndsWith(":nrm_enc", StringComparison.Ordinal))
                {
                    var mp = new Dictionary<string, object?>(n.Params, StringComparer.Ordinal)
                    {
                        ["convention"] = convStr,
                    };
                    updatedNodes.Add(n with { Params = mp });
                }
                else
                {
                    updatedNodes.Add(n);
                }
            }
            doc = doc with { Nodes = updatedNodes };
        }

        var nodeKeys = PatinaGraph.ComputeNodeKeys(doc, resolution: 0);
        return new PatinaGraph(
            graph.SourceDocument,
            doc,
            convention,
            graph.OutputPortTypes,
            nodeKeys,
            graph.Material,
            graph.Layers,
            graph.ResolvedBindings);
    }

    private static bool AreAllOutputsCached(PatinaMaterialInstance instance, PatinaScheduledStep step)
    {
        foreach (var o in step.Outputs)
        {
            if (!instance.CachedOutputs.TryGetValue(o.OutputRef, out var cached) ||
                cached.Format != o.DxgiFormat ||
                !string.Equals(cached.NodeKey, step.NodeKey, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private void ExecuteStep(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaScheduledStep step,
        PooledTex[]? transientSlots)
    {
        var node = step.Node;
        var res = plan.Resolution;
        var inputsByPort = new Dictionary<string, ResolvedInput>(step.Inputs.Count, StringComparer.Ordinal);
        foreach (var inp in step.Inputs)
        {
            inputsByPort[inp.PortName] = ResolveInput(instance, transientSlots, inp);
        }

        var outputsByPort = new Dictionary<string, ResolvedOutput>(step.Outputs.Count, StringComparer.Ordinal);
        foreach (var outp in step.Outputs)
        {
            outputsByPort[outp.PortName] = ResolveOutput(instance, transientSlots, res, outp);
        }

        if (stepHandlers.TryGetValue(node.Type, out var handler))
        {
            handler(cmd, slice, instance, plan, node, inputsByPort, outputsByPort);
            return;
        }

        switch (node.Type)
        {
            case "const_gray":
            case "const_color":
            case "add":
            case "sub":
            case "mul":
            case "div":
            case "neg":
            case "min":
            case "max":
            case "abs":
            case "clamp":
                DispatchMath(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            case "split_vec2":
                DispatchSplitVec2(cmd, slice, plan, inputsByPort, outputsByPort);
                break;

            case "smoothstep":
                DispatchSmoothstep(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            case "levels":
                DispatchLevels(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            case "mix":
                DispatchMix(cmd, slice, plan, inputsByPort, outputsByPort);
                break;

            case "ramp":
                DispatchRamp(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            case "tile_random":
                DispatchTileRandom(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            case "fbm":
                DispatchFbm(cmd, slice, plan, node, outputsByPort);
                break;

            case "value_noise":
                DispatchValueNoise(cmd, slice, plan, node, outputsByPort);
                break;

            case "worley":
                DispatchWorley(cmd, slice, plan, node, outputsByPort);
                break;

            case "fine_detail":
                DispatchFineDetail(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            case "stack_height":
                DispatchStackHeight(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            case "stack_mix":
                DispatchStackMix(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            case "stack_occlude":
                DispatchStackOcclude(cmd, slice, plan, inputsByPort, outputsByPort);
                break;

            case "stack_hnorm":
                DispatchStackHnorm(cmd, slice, plan, inputsByPort, outputsByPort);
                break;

            case "stack_decode_normal":
                DispatchStackDecodeNormal(cmd, slice, plan, inputsByPort, outputsByPort);
                break;

            case "blur":
                DispatchBlur(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            case "warp":
                DispatchWarp(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            case "normal_from_height":
                DispatchNormalFromHeight(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            case "ao":
                DispatchAo(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            case "weather":
                DispatchWeather(cmd, slice, plan, node, inputsByPort, outputsByPort);
                break;

            default:
                throw new NotSupportedException(
                    $"PatinaMaterialEvaluator does not yet implement node type '{node.Type}' (node '{node.Id}').");
        }
    }

    private static uint FieldChannels(PatinaFieldType ft) => ft switch
    {
        PatinaFieldType.Gray => 1u,
        PatinaFieldType.Vec2 => 2u,
        PatinaFieldType.Color => 3u,
        PatinaFieldType.Vec3 => 4u,
        _ => 1u,
    };

    private static uint GetDispatchGroups(int dim) => ((uint)dim + 7u) / 8u;

    private static void TransitionForRead(ID3D12GraphicsCommandList cmd, in ResolvedInput inp)
    {
        if (!inp.IsConst && inp.Resource is not null)
        {
            inp.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
        }
    }

    private static void TransitionForWrite(ID3D12GraphicsCommandList cmd, D3D12TrackedResource res)
    {
        if (res.State == ResourceStates.UnorderedAccess)
        {
            cmd.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(res.Resource));
        }
        else
        {
            res.Transition(cmd, ResourceStates.UnorderedAccess);
        }
    }

    private static void DispatchCompute<TParams>(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        ID3D12PipelineState pso,
        int width,
        int height,
        uint seed,
        bool wrap,
        in TParams paramData,
        BindlessSrv? tableSrv = null,
        uint input0 = BindlessSrv.InvalidIndex,
        uint input1 = BindlessSrv.InvalidIndex,
        uint input2 = BindlessSrv.InvalidIndex,
        uint input3 = BindlessSrv.InvalidIndex,
        uint input4 = BindlessSrv.InvalidIndex,
        uint input5 = BindlessSrv.InvalidIndex,
        uint output0 = BindlessUav.InvalidIndex,
        uint output1 = BindlessUav.InvalidIndex,
        uint output2 = BindlessUav.InvalidIndex,
        uint output3 = BindlessUav.InvalidIndex,
        uint output4 = BindlessUav.InvalidIndex,
        uint output5 = BindlessUav.InvalidIndex,
        uint output6 = BindlessUav.InvalidIndex,
        uint output7 = BindlessUav.InvalidIndex,
        uint output8 = BindlessUav.InvalidIndex,
        uint output9 = BindlessUav.InvalidIndex,
        uint output10 = BindlessUav.InvalidIndex,
        uint output11 = BindlessUav.InvalidIndex,
        uint output12 = BindlessUav.InvalidIndex)
        where TParams : unmanaged
    {
        var ctxSrv = slice.GetOrWriteCtx((uint)width, (uint)height, seed, wrap);
        var paramAlloc = slice.UploadRing.WriteConstant(paramData);

        var rc = new PatinaRootConstantsGpu
        {
            CtxSrv = ctxSrv.Index,
            ParamsByteSrv = slice.ParamsByteSrv.Index,
            ParamsByteOffset = (uint)paramAlloc.OffsetBytes,
            TableSrv = tableSrv is { IsValid: true } ts ? ts.Index : BindlessSrv.InvalidIndex,
            InputSrv0 = input0,
            InputSrv1 = input1,
            InputSrv2 = input2,
            InputSrv3 = input3,
            InputSrv4 = input4,
            InputSrv5 = input5,
            OutputUav0 = output0,
            OutputUav1 = output1,
            OutputUav2 = output2,
            OutputUav3 = output3,
            OutputUav4 = output4,
            OutputUav5 = output5,
            OutputUav6 = output6,
            OutputUav7 = output7,
            OutputUav8 = output8,
            OutputUav9 = output9,
            OutputUav10 = output10,
            OutputUav11 = output11,
            OutputUav12 = output12,
        };

        cmd.SetPipelineState(pso);
        cmd.SetComputeRoot32BitConstants(0, 23, &rc, 0);
        cmd.Dispatch(GetDispatchGroups(width), GetDispatchGroups(height), 1u);
    }

    private void DispatchMath(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var out0 = outputs["out"];
        TransitionForWrite(cmd, out0.Resource);

        uint op = node.Type switch
        {
            "const_gray" => 0u,
            "const_color" => 1u,
            "add" => 2u,
            "sub" => 3u,
            "mul" => 4u,
            "div" => 5u,
            "neg" => 6u,
            "min" => 7u,
            "max" => 8u,
            "abs" => 9u,
            "clamp" => 10u,
            _ => throw new NotSupportedException(node.Type),
        };

        var hasA = inputs.TryGetValue("a", out var inA) || inputs.TryGetValue("x", out inA);
        var hasB = inputs.TryGetValue("b", out var inB);
        if (hasA) TransitionForRead(cmd, inA);
        if (hasB) TransitionForRead(cmd, inB);

        var p = new PatinaMathParamsGpu
        {
            Op = op,
            OutChannels = FieldChannels(out0.FieldType),
            InputAChannels = hasA ? FieldChannels(inA.FieldType) : 1u,
            InputBChannels = hasB ? FieldChannels(inB.FieldType) : 1u,
            HasConstA = hasA && inA.IsConst ? 1u : 0u,
            HasConstB = hasB && inB.IsConst ? 1u : 0u,
            Lo = GetFloat(node, "lo", 0.0f),
            Hi = GetFloat(node, "hi", 1.0f),
            ConstA = hasA && inA.IsConst ? inA.ConstValue.Value : Vector4.Zero,
            ConstB = hasB && inB.IsConst ? inB.ConstValue.Value : Vector4.Zero,
        };

        if (node.Type == "const_gray")
        {
            p.HasConstA = 1u;
            p.ConstA = new Vector4(GetFloat(node, "value", 0.0f), 0.0f, 0.0f, 1.0f);
        }
        else if (node.Type == "const_color")
        {
            p.HasConstA = 1u;
            p.ConstA = new Vector4(GetColor(node, "value", new Vector3(0.5f)), 1.0f);
        }

        DispatchCompute(
            cmd, slice, mathPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            input0: hasA && !inA.IsConst ? inA.Srv.Index : BindlessSrv.InvalidIndex,
            input1: hasB && !inB.IsConst ? inB.Srv.Index : BindlessSrv.InvalidIndex,
            output0: out0.Uav.Index);
    }

    private void DispatchSplitVec2(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inV = inputs["v"];
        TransitionForRead(cmd, inV);

        PooledTex? scratchX = null;
        PooledTex? scratchY = null;
        try
        {
            D3D12TrackedResource resX;
            BindlessUav uavX;
            if (outputs.TryGetValue("x", out var outX))
            {
                resX = outX.Resource;
                uavX = outX.Uav;
            }
            else
            {
                scratchX = texturePool.Acquire(Format.R32_Float, plan.Resolution, plan.Resolution);
                resX = scratchX.Resource;
                uavX = scratchX.Uav;
            }

            D3D12TrackedResource resY;
            BindlessUav uavY;
            if (outputs.TryGetValue("y", out var outY))
            {
                resY = outY.Resource;
                uavY = outY.Uav;
            }
            else
            {
                scratchY = texturePool.Acquire(Format.R32_Float, plan.Resolution, plan.Resolution);
                resY = scratchY.Resource;
                uavY = scratchY.Uav;
            }

            TransitionForWrite(cmd, resX);
            TransitionForWrite(cmd, resY);

            var p = new PatinaMathParamsGpu
            {
                Op = 11u,
                OutChannels = 1u,
                InputAChannels = 2u,
                InputBChannels = 1u,
                HasConstA = inV.IsConst ? 1u : 0u,
                ConstA = inV.IsConst ? inV.ConstValue.Value : Vector4.Zero,
            };

            DispatchCompute(
                cmd, slice, mathPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
                input0: inV.IsConst ? BindlessSrv.InvalidIndex : inV.Srv.Index,
                output0: uavX.Index,
                output1: uavY.Index);
        }
        finally
        {
            if (scratchY is not null) texturePool.Release(scratchY);
            if (scratchX is not null) texturePool.Release(scratchX);
        }
    }

    private void DispatchSmoothstep(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inX = inputs["x"];
        var out0 = outputs["out"];
        TransitionForRead(cmd, inX);
        TransitionForWrite(cmd, out0.Resource);

        var p = new PatinaSmoothstepParamsGpu
        {
            Lo = GetFloat(node, "lo", 0.0f),
            Hi = GetFloat(node, "hi", 1.0f),
            Channels = out0.FieldType == PatinaFieldType.Gray ? 1u : 3u,
            HasConstX = inX.IsConst ? 1u : 0u,
            ConstX = inX.IsConst ? inX.ConstValue.Value : Vector4.Zero,
        };

        DispatchCompute(
            cmd, slice, smoothstepPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            input0: inX.IsConst ? BindlessSrv.InvalidIndex : inX.Srv.Index,
            output0: out0.Uav.Index);
    }

    private void DispatchLevels(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inX = inputs["x"];
        var out0 = outputs["out"];
        TransitionForRead(cmd, inX);
        TransitionForWrite(cmd, out0.Resource);

        var p = new PatinaLevelsParamsGpu
        {
            InLo = GetFloat(node, "in_lo", 0.0f),
            InHi = GetFloat(node, "in_hi", 1.0f),
            Gamma = GetFloat(node, "gamma", 1.0f),
            OutLo = GetFloat(node, "out_lo", 0.0f),
            OutHi = GetFloat(node, "out_hi", 1.0f),
            Channels = out0.FieldType == PatinaFieldType.Gray ? 1u : 3u,
            HasConstX = inX.IsConst ? 1u : 0u,
            ConstX = inX.IsConst ? inX.ConstValue.Value : Vector4.Zero,
        };

        DispatchCompute(
            cmd, slice, levelsPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            input0: inX.IsConst ? BindlessSrv.InvalidIndex : inX.Srv.Index,
            output0: out0.Uav.Index);
    }

    private void DispatchMix(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inA = inputs["a"];
        var inB = inputs["b"];
        var inT = inputs["t"];
        var out0 = outputs["out"];

        TransitionForRead(cmd, inA);
        TransitionForRead(cmd, inB);
        TransitionForRead(cmd, inT);
        TransitionForWrite(cmd, out0.Resource);

        var p = new PatinaMixParamsGpu
        {
            OutChannels = out0.FieldType == PatinaFieldType.Gray ? 1u : 3u,
            InputAChannels = inA.FieldType == PatinaFieldType.Gray ? 1u : 3u,
            InputBChannels = inB.FieldType == PatinaFieldType.Gray ? 1u : 3u,
            HasConstA = inA.IsConst ? 1u : 0u,
            HasConstB = inB.IsConst ? 1u : 0u,
            HasConstT = inT.IsConst ? 1u : 0u,
            ConstT = inT.IsConst ? inT.ConstValue.Scalar : 0.0f,
            ConstA = inA.IsConst ? inA.ConstValue.Value : Vector4.Zero,
            ConstB = inB.IsConst ? inB.ConstValue.Value : Vector4.Zero,
        };

        DispatchCompute(
            cmd, slice, mixPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            input0: inA.IsConst ? BindlessSrv.InvalidIndex : inA.Srv.Index,
            input1: inB.IsConst ? BindlessSrv.InvalidIndex : inB.Srv.Index,
            input2: inT.IsConst ? BindlessSrv.InvalidIndex : inT.Srv.Index,
            output0: out0.Uav.Index);
    }

    private void DispatchRamp(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inX = inputs["x"];
        var out0 = outputs["out"];
        TransitionForRead(cmd, inX);
        TransitionForWrite(cmd, out0.Resource);

        var interpStr = GetString(node, "interpolation", "linear");
        uint interp = interpStr switch
        {
            "smooth" => 1u,
            "constant" => 2u,
            _ => 0u,
        };

        var stops = ParseColorStops(node);
        var tableSrv = slice.WriteStructuredTable<Vector4>(stops);

        var p = new PatinaRampParamsGpu
        {
            Interpolation = interp,
            StopCount = (uint)stops.Length,
            HasConstX = inX.IsConst ? 1u : 0u,
            ConstX = inX.IsConst ? inX.ConstValue.Scalar : 0.0f,
        };

        DispatchCompute(
            cmd, slice, rampPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            tableSrv: tableSrv,
            input0: inX.IsConst ? BindlessSrv.InvalidIndex : inX.Srv.Index,
            output0: out0.Uav.Index);
    }

    private void DispatchTileRandom(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inId = inputs["id"];
        var outVal = outputs["value"];
        var outCol = outputs["color"];
        TransitionForRead(cmd, inId);
        TransitionForWrite(cmd, outVal.Resource);
        TransitionForWrite(cmd, outCol.Resource);

        var p = new PatinaTileRandomParamsGpu
        {
            Seed = GetSeed(node, "seed", 0u),
            IsIdField = inId.FieldType == PatinaFieldType.Id ? 1u : 0u,
            HasConstId = inId.IsConst ? 1u : 0u,
            ConstGrayId = inId.IsConst ? inId.ConstValue.Scalar : 0.0f,
        };

        DispatchCompute(
            cmd, slice, tileRandomPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            input0: inId.IsConst ? BindlessSrv.InvalidIndex : inId.Srv.Index,
            output0: outVal.Uav.Index,
            output1: outCol.Uav.Index);
    }

    private void DispatchFbm(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var out0 = outputs["out"];
        TransitionForWrite(cmd, out0.Resource);

        uint basis = GetString(node, "basis", "perlin") switch
        {
            "value" => 1u,
            "worley" => 2u,
            _ => 0u,
        };
        uint mode = GetString(node, "mode", "fbm") switch
        {
            "ridged" => 1u,
            "billow" => 2u,
            "turbulence" => 3u,
            _ => 0u,
        };

        var p = new PatinaFbmParamsGpu
        {
            Basis = basis,
            Freq = GetInt(node, "freq", 2),
            Octaves = GetInt(node, "octaves", 5),
            Gain = GetFloat(node, "gain", 0.5f),
            Mode = mode,
            Seed = GetSeed(node, "seed", 0u),
        };

        DispatchCompute(
            cmd, slice, fbmPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            output0: out0.Uav.Index);
    }

    private void DispatchValueNoise(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var out0 = outputs["out"];
        TransitionForWrite(cmd, out0.Resource);

        uint interp = GetString(node, "interp", "smooth") switch
        {
            "linear" => 1u,
            "quintic" => 2u,
            _ => 0u,
        };

        var p = new PatinaValueNoiseParamsGpu
        {
            Freq = GetInt(node, "freq", 8),
            Interp = interp,
            Seed = GetSeed(node, "seed", 0u),
        };

        DispatchCompute(
            cmd, slice, valueNoisePso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            output0: out0.Uav.Index);
    }

    private void DispatchWorley(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var outF1 = outputs["f1"];
        var outF2 = outputs["f2"];
        var outId = outputs["id"];
        var outEdge = outputs["edge"];
        var outBorder = outputs["border"];
        TransitionForWrite(cmd, outF1.Resource);
        TransitionForWrite(cmd, outF2.Resource);
        TransitionForWrite(cmd, outId.Resource);
        TransitionForWrite(cmd, outEdge.Resource);
        TransitionForWrite(cmd, outBorder.Resource);

        uint metric = GetString(node, "metric", "euclid") switch
        {
            "manhattan" => 1u,
            "chebyshev" => 2u,
            _ => 0u,
        };
        uint along = GetString(node, "along", "y") == "x" ? 1u : 0u;

        var p = new PatinaWorleyParamsGpu
        {
            Scale = GetInt(node, "scale", 8),
            Jitter = GetFloat(node, "jitter", 1.0f),
            Metric = metric,
            Seed = GetSeed(node, "seed", 0u),
            Stretch = GetInt(node, "stretch", 1),
            Along = along,
            Bend = GetFloat(node, "bend", 0.0f),
        };

        DispatchCompute(
            cmd, slice, worleyPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            output0: outF1.Uav.Index,
            output1: outF2.Uav.Index,
            output2: outId.Uav.Index,
            output3: outEdge.Uav.Index,
            output4: outBorder.Uav.Index);
    }

    private void DispatchFineDetail(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var hasId = inputs.TryGetValue("id", out var inId) && !inId.IsConst;
        if (hasId) TransitionForRead(cmd, inId);

        var outTone = outputs["tone"];
        var outTint = outputs["tint"];
        var outHeight = outputs["height"];
        var outSpecks = outputs["specks"];
        var outPits = outputs["pits"];
        var outCracks = outputs["cracks"];
        var outBumps = outputs["bumps"];

        TransitionForWrite(cmd, outTone.Resource);
        TransitionForWrite(cmd, outTint.Resource);
        TransitionForWrite(cmd, outHeight.Resource);
        TransitionForWrite(cmd, outSpecks.Resource);
        TransitionForWrite(cmd, outPits.Resource);
        TransitionForWrite(cmd, outCracks.Resource);
        TransitionForWrite(cmd, outBumps.Resource);

        var p = new PatinaFineDetailParamsGpu
        {
            SizeTexels = GetFloat(node, "size", 0.03f) * plan.Resolution,
            Specks = GetFloat(node, "specks", 0.3f),
            Pits = GetFloat(node, "pits", 0.1f),
            Cracks = GetFloat(node, "cracks", 0.1f),
            Bumps = GetFloat(node, "bumps", 0.0f),
            Patchy = GetFloat(node, "patchy", 0.5f),
            Vary = GetFloat(node, "vary", 0.6f),
            Seed = GetSeed(node, "seed", 0u),
            HasId = hasId ? 1u : 0u,
        };

        DispatchCompute(
            cmd, slice, fineDetailPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            input0: hasId ? inId.Srv.Index : BindlessSrv.InvalidIndex,
            output0: outTone.Uav.Index,
            output1: outTint.Uav.Index,
            output2: outHeight.Uav.Index,
            output3: outSpecks.Uav.Index,
            output4: outPits.Uav.Index,
            output5: outCracks.Uav.Index,
            output6: outBumps.Uav.Index);
    }

    private void DispatchStackHeight(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inBelow = inputs["below"];
        var hasMask = inputs.TryGetValue("mask", out var inMask);
        var hasProfile = inputs.TryGetValue("profile", out var inProfile);
        var hasGuide = inputs.TryGetValue("guide", out var inGuide);

        TransitionForRead(cmd, inBelow);
        if (hasMask) TransitionForRead(cmd, inMask);
        if (hasProfile) TransitionForRead(cmd, inProfile);
        if (hasGuide) TransitionForRead(cmd, inGuide);

        var outH = outputs["height"];
        var outA = outputs["alpha"];
        var outM = outputs["mask"];
        TransitionForWrite(cmd, outH.Resource);
        TransitionForWrite(cmd, outA.Resource);
        TransitionForWrite(cmd, outM.Resource);

        uint mode = GetString(node, "mode", "keep") switch
        {
            "add" => 0u,
            "subtract" => 1u,
            "height_max" => 2u,
            "height_min" => 3u,
            "height_blend" => 4u,
            "replace" => 5u,
            _ => 6u,
        };

        uint constFlags = 0u;
        if (inBelow.IsConst) constFlags |= 1u;
        if (hasMask && inMask.IsConst) constFlags |= 2u;
        if (hasProfile && inProfile.IsConst) constFlags |= 4u;
        if (hasGuide && inGuide.IsConst) constFlags |= 8u;

        var p = new PatinaStackHeightParamsGpu
        {
            Mode = mode,
            Amount = GetFloat(node, "amount", 1.0f),
            Level = GetFloat(node, "level", 0.0f),
            Scale = GetFloat(node, "scale", 1.0f),
            Range = GetFloat(node, "range", 1.0f),
            Softness = GetFloat(node, "softness", 0.0f),
            Opacity = GetFloat(node, "opacity", 1.0f),
            Fillet = GetFloat(node, "fillet", 0.0f),
            HasMask = hasMask ? 1u : 0u,
            HasProfile = hasProfile ? 1u : 0u,
            HasGuide = hasGuide ? 1u : 0u,
            ConstFlags = constFlags,
            ConstBelow = inBelow.IsConst ? inBelow.ConstValue.Scalar : 0.0f,
            ConstMask = hasMask && inMask.IsConst ? inMask.ConstValue.Scalar : 0.0f,
            ConstProfile = hasProfile && inProfile.IsConst ? inProfile.ConstValue.Scalar : 0.0f,
            ConstGuide = hasGuide && inGuide.IsConst ? inGuide.ConstValue.Scalar : 0.0f,
        };

        DispatchCompute(
            cmd, slice, stackHeightPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            input0: !inBelow.IsConst ? inBelow.Srv.Index : BindlessSrv.InvalidIndex,
            input1: hasMask && !inMask.IsConst ? inMask.Srv.Index : BindlessSrv.InvalidIndex,
            input2: hasProfile && !inProfile.IsConst ? inProfile.Srv.Index : BindlessSrv.InvalidIndex,
            input3: hasGuide && !inGuide.IsConst ? inGuide.Srv.Index : BindlessSrv.InvalidIndex,
            output0: outH.Uav.Index,
            output1: outA.Uav.Index,
            output2: outM.Uav.Index);
    }

    private void DispatchStackMix(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inBelow = inputs["below"];
        var inTop = inputs["top"];
        var inAlpha = inputs["alpha"];
        var out0 = outputs["out"];

        TransitionForRead(cmd, inBelow);
        TransitionForRead(cmd, inTop);
        TransitionForRead(cmd, inAlpha);
        TransitionForWrite(cmd, out0.Resource);

        var mode = GetString(node, "mode", "normal") == "multiply" ? 1u : 0u;
        var p = new PatinaStackMixParamsGpu
        {
            Weight = GetFloat(node, "weight", 1.0f),
            Mode = mode,
            OutChannels = out0.FieldType == PatinaFieldType.Gray ? 1u : 3u,
            BelowChannels = inBelow.FieldType == PatinaFieldType.Gray ? 1u : 3u,
            TopChannels = inTop.FieldType == PatinaFieldType.Gray ? 1u : 3u,
            HasConstBelow = inBelow.IsConst ? 1u : 0u,
            HasConstTop = inTop.IsConst ? 1u : 0u,
            HasConstAlpha = inAlpha.IsConst ? 1u : 0u,
            ConstBelow = inBelow.IsConst ? inBelow.ConstValue.Value : Vector4.Zero,
            ConstTop = inTop.IsConst ? inTop.ConstValue.Value : Vector4.Zero,
            ConstAlpha = inAlpha.IsConst ? inAlpha.ConstValue.Scalar : 0.0f,
        };

        DispatchCompute(
            cmd, slice, stackMixPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            input0: inBelow.IsConst ? BindlessSrv.InvalidIndex : inBelow.Srv.Index,
            input1: inTop.IsConst ? BindlessSrv.InvalidIndex : inTop.Srv.Index,
            input2: inAlpha.IsConst ? BindlessSrv.InvalidIndex : inAlpha.Srv.Index,
            output0: out0.Uav.Index);
    }

    private void DispatchStackOcclude(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inA = inputs["a"];
        var inB = inputs["b"];
        var out0 = outputs["out"];

        TransitionForRead(cmd, inA);
        TransitionForRead(cmd, inB);
        TransitionForWrite(cmd, out0.Resource);

        var p = new PatinaStackOccludeParamsGpu
        {
            HasConstA = inA.IsConst ? 1u : 0u,
            HasConstB = inB.IsConst ? 1u : 0u,
            ConstA = inA.IsConst ? inA.ConstValue.Scalar : 0.0f,
            ConstB = inB.IsConst ? inB.ConstValue.Scalar : 0.0f,
        };

        DispatchCompute(
            cmd, slice, stackOccludePso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            input0: inA.IsConst ? BindlessSrv.InvalidIndex : inA.Srv.Index,
            input1: inB.IsConst ? BindlessSrv.InvalidIndex : inB.Srv.Index,
            output0: out0.Uav.Index);
    }

    private void DispatchStackHnorm(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inH = inputs["h"];
        var outH = outputs["out"];
        var hasRange = outputs.TryGetValue("range", out var outRange);

        if (inH.IsConst)
        {
            TransitionForWrite(cmd, outH.Resource);
            if (hasRange)
            {
                TransitionForWrite(cmd, outRange.Resource);
            }

            var p = new PatinaStackHnormParamsGpu
            {
                HasConstH = 1u,
                ConstH = inH.ConstValue.Scalar,
            };
            DispatchCompute(
                cmd, slice, stackHnormPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
                output0: outH.Uav.Index,
                output1: hasRange ? outRange.Uav.Index : BindlessUav.InvalidIndex);
            return;
        }

        TransitionForRead(cmd, inH);
        var mm = ReduceMinMax(cmd, slice, plan, inH.Resource!, inH.Srv, 1u);
        try
        {
            mm.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, outH.Resource);
            if (hasRange)
            {
                TransitionForWrite(cmd, outRange.Resource);
            }

            var p = new PatinaStackHnormParamsGpu
            {
                HasConstH = 0u,
                ConstH = 0.0f,
            };

            DispatchCompute(
                cmd, slice, stackHnormPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
                input0: inH.Srv.Index,
                input1: mm.Srv.Index,
                output0: outH.Uav.Index,
                output1: hasRange ? outRange.Uav.Index : BindlessUav.InvalidIndex);
        }
        finally
        {
            texturePool.Release(mm);
        }
    }

    private void DispatchStackDecodeNormal(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inEnc = inputs["enc"];
        var out0 = outputs["out"];

        if (inEnc.IsConst)
        {
            TransitionForWrite(cmd, out0.Resource);
            var raw = new Vector3(
                inEnc.ConstValue.Value.X * 2.0f - 1.0f,
                inEnc.ConstValue.Value.Y * 2.0f - 1.0f,
                inEnc.ConstValue.Value.Z * 2.0f - 1.0f);
            var nrm = raw.LengthSquared() > 1e-12f ? Vector3.Normalize(raw) : Vector3.UnitZ;
            var fillP = new PatinaMathParamsGpu
            {
                Op = 1u,
                OutChannels = 4u,
                ConstA = new Vector4(nrm, 0.0f),
            };
            DispatchCompute(
                cmd, slice, mathPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, fillP,
                output0: out0.Uav.Index);
            return;
        }

        TransitionForRead(cmd, inEnc);
        TransitionForWrite(cmd, out0.Resource);

        uint dummy = 0u;
        DispatchCompute(
            cmd, slice, stackDecodeNormalPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, dummy,
            input0: inEnc.Srv.Index,
            output0: out0.Uav.Index);
    }

    private void DispatchBlur(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inX = inputs["x"];
        var out0 = outputs["out"];
        var sigmaTexels = GetFloat(node, "sigma", 0.01f) * plan.Resolution;
        var outCh = out0.FieldType == PatinaFieldType.Gray ? 1u : 3u;

        EmitBlur(cmd, slice, plan.Seed, plan.Wrap, plan.Resolution, inX, out0.Resource, out0.Uav, out0.DxgiFormat, outCh, sigmaTexels);
    }

    private void EmitBlur(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        uint seed,
        bool wrap,
        int resolution,
        in ResolvedInput src,
        D3D12TrackedResource dstResource,
        BindlessUav dstUav,
        Format fmt,
        uint outCh,
        float sigmaTexels)
    {
        if (src.IsConst)
        {
            TransitionForWrite(cmd, dstResource);
            var p = new PatinaBlurParamsGpu
            {
                OutChannels = outCh,
                HasConstSrc = 1u,
                ConstSrc = src.ConstValue.Value,
            };
            DispatchCompute(
                cmd, slice, blurAxisPso, resolution, resolution, seed, wrap, p,
                output0: dstUav.Index);
            return;
        }

        TransitionForRead(cmd, src);
        var (factor, sigmaLow) = PatinaBlurMath.PlanBlur(sigmaTexels, resolution);
        var weights = PatinaBlurMath.GaussianWeights(sigmaLow);
        var radius = (weights.Length - 1) / 2;
        var weightTableSrv = slice.WriteStructuredTable<float>(weights);

        if (factor > 1)
        {
            var low = resolution / factor;
            PooledTex? a = null;
            PooledTex? b = null;

            try
            {
                a = texturePool.Acquire(fmt, low, low);
                b = texturePool.Acquire(fmt, low, low);
                TransitionForWrite(cmd, a.Resource);
                var downP = new PatinaBlurParamsGpu
                {
                    Factor = factor,
                    OutChannels = outCh,
                };
                DispatchCompute(
                    cmd, slice, blurDownPso, low, low, seed, wrap, downP,
                    input0: src.Srv.Index,
                    output0: a.Uav.Index);

                a.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                TransitionForWrite(cmd, b.Resource);
                var xP = new PatinaBlurParamsGpu
                {
                    AxisX = 1,
                    AxisY = 0,
                    Radius = radius,
                    OutChannels = outCh,
                };
                DispatchCompute(
                    cmd, slice, blurAxisPso, low, low, seed, wrap, xP,
                    tableSrv: weightTableSrv,
                    input0: a.Srv.Index,
                    output0: b.Uav.Index);

                b.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                TransitionForWrite(cmd, a.Resource);
                var yP = new PatinaBlurParamsGpu
                {
                    AxisX = 0,
                    AxisY = 1,
                    Radius = radius,
                    OutChannels = outCh,
                };
                DispatchCompute(
                    cmd, slice, blurAxisPso, low, low, seed, wrap, yP,
                    tableSrv: weightTableSrv,
                    input0: b.Srv.Index,
                    output0: a.Uav.Index);

                a.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                TransitionForWrite(cmd, dstResource);
                var upP = new PatinaBlurParamsGpu
                {
                    Factor = factor,
                    OutChannels = outCh,
                };
                DispatchCompute(
                    cmd, slice, blurUpPso, resolution, resolution, seed, wrap, upP,
                    input0: a.Srv.Index,
                    output0: dstUav.Index);
            }
            finally
            {
                ReleaseIfNonNull(b);
                ReleaseIfNonNull(a);
            }
        }
        else
        {
            PooledTex? tmp = null;
            try
            {
                tmp = texturePool.Acquire(fmt, resolution, resolution);
                TransitionForWrite(cmd, tmp.Resource);
                var xP = new PatinaBlurParamsGpu
                {
                    AxisX = 1,
                    AxisY = 0,
                    Radius = radius,
                    OutChannels = outCh,
                };
                DispatchCompute(
                    cmd, slice, blurAxisPso, resolution, resolution, seed, wrap, xP,
                    tableSrv: weightTableSrv,
                    input0: src.Srv.Index,
                    output0: tmp.Uav.Index);

                tmp.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                TransitionForWrite(cmd, dstResource);
                var yP = new PatinaBlurParamsGpu
                {
                    AxisX = 0,
                    AxisY = 1,
                    Radius = radius,
                    OutChannels = outCh,
                };
                DispatchCompute(
                    cmd, slice, blurAxisPso, resolution, resolution, seed, wrap, yP,
                    tableSrv: weightTableSrv,
                    input0: tmp.Srv.Index,
                    output0: dstUav.Index);
            }
            finally
            {
                ReleaseIfNonNull(tmp);
            }
        }
    }

    private void DispatchWarp(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inX = inputs["x"];
        var hasBy = inputs.TryGetValue("by", out var inBy);
        var hasSlope = inputs.TryGetValue("by_slope", out var inSlope);
        var out0 = outputs["out"];

        TransitionForRead(cmd, inX);
        if (hasBy) TransitionForRead(cmd, inBy);
        if (hasSlope) TransitionForRead(cmd, inSlope);
        TransitionForWrite(cmd, out0.Resource);

        uint constFlags = 0u;
        if (inX.IsConst) constFlags |= 1u;
        if (hasBy && inBy.IsConst) constFlags |= 2u;
        if (hasSlope && inSlope.IsConst) constFlags |= 4u;

        var p = new PatinaWarpParamsGpu
        {
            Amount = GetFloat(node, "amount", 0.03f) * plan.Resolution,
            Freq = GetInt(node, "freq", 4),
            Octaves = GetInt(node, "octaves", 2),
            Seed = GetSeed(node, "seed", 0u),
            HasBy = hasBy ? 1u : 0u,
            HasBySlope = hasSlope ? 1u : 0u,
            OutChannels = out0.FieldType == PatinaFieldType.Gray ? 1u : 3u,
            ConstFlags = constFlags,
            ConstX = inX.IsConst ? inX.ConstValue.Value : Vector4.Zero,
            ConstBy = hasBy && inBy.IsConst ? inBy.ConstValue.Value : Vector4.Zero,
            ConstBySlope = hasSlope && inSlope.IsConst ? inSlope.ConstValue.Scalar : 0.0f,
        };

        DispatchCompute(
            cmd, slice, warpPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            input0: inX.IsConst ? BindlessSrv.InvalidIndex : inX.Srv.Index,
            input1: hasBy && !inBy.IsConst ? inBy.Srv.Index : BindlessSrv.InvalidIndex,
            input2: hasSlope && !inSlope.IsConst ? inSlope.Srv.Index : BindlessSrv.InvalidIndex,
            output0: out0.Uav.Index);
    }

    private void DispatchNormalFromHeight(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inH = inputs["height"];
        var out0 = outputs["out"];
        TransitionForRead(cmd, inH);
        TransitionForWrite(cmd, out0.Resource);

        var convStr = GetString(node, "convention", "gl");
        var conv = convStr == "dx" ? 1u : 0u;
        var p = new PatinaNormalFromHeightParamsGpu
        {
            Relief = GetFloat(node, "relief", 0.02f),
            Convention = conv,
            Aspect = GetFloat(node, "aspect", 1.0f),
            HasConstHeight = inH.IsConst ? 1u : 0u,
        };

        DispatchCompute(
            cmd, slice, normalFromHeightPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            input0: inH.IsConst ? BindlessSrv.InvalidIndex : inH.Srv.Index,
            output0: out0.Uav.Index);
    }

    private void DispatchAo(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var inH = inputs["height"];
        var out0 = outputs["out"];
        TransitionForRead(cmd, inH);
        TransitionForWrite(cmd, out0.Resource);

        var radiusTexels = GetFloat(node, "radius", 0.05f) * plan.Resolution;
        var aspect = GetFloat(node, "aspect", 1.0f);
        var rows = PatinaAoTable.BuildHorizonTable(radiusTexels, aspect);
        var tableSrv = slice.WriteStructuredTable<Vector4>(rows);

        var p = new PatinaAoParamsGpu
        {
            Relief = GetFloat(node, "relief", 0.02f),
            Steps = (uint)(rows.Length / PatinaAoTable.Directions),
            HasConstHeight = inH.IsConst ? 1u : 0u,
        };

        DispatchCompute(
            cmd, slice, aoPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            tableSrv: tableSrv,
            input0: inH.IsConst ? BindlessSrv.InvalidIndex : inH.Srv.Index,
            output0: out0.Uav.Index);
    }

    private void DispatchWeather(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var inH = inputs["height"];
        var hasId = inputs.TryGetValue("id", out var inId) && !inId.IsConst;

        PooledTex? constHTex = null;
        PooledTex? b1 = null;
        PooledTex? b2 = null;
        PooledTex? geo = null;
        PooledTex? a = null;
        PooledTex? b = null;
        PooledTex? f = null;
        PooledTex? lv = null;
        PooledTex? mid = null;
        PooledTex? gl = null;
        PooledTex? wl = null;

        try
        {
            if (inH.IsConst)
            {
                constHTex = texturePool.Acquire(Format.R32_Float, res, res);
                TransitionForWrite(cmd, constHTex.Resource);
                var fillP = new PatinaMathParamsGpu
                {
                    Op = 0u,
                    OutChannels = 1u,
                    ConstA = new Vector4(inH.ConstValue.Scalar, 0.0f, 0.0f, 1.0f),
                };
                DispatchCompute(
                    cmd, slice, mathPso, res, res, plan.Seed, plan.Wrap, fillP,
                    output0: constHTex.Uav.Index);
                inH = new ResolvedInput(false, default, constHTex.Resource, constHTex.Srv, PatinaFieldType.Gray);
            }

            TransitionForRead(cmd, inH);
            if (hasId) TransitionForRead(cmd, inId);

            var amount = GetFloat(node, "amount", 0.35f);
            var wear = GetFloat(node, "wear", 0.4f);
            var settle = GetFloat(node, "settle", 1.0f);
            var scaleTexels = GetFloat(node, "scale", 0.008f) * res;
            var runLengthTexels = GetFloat(node, "run_length", 0.15f) * res;
            var runWidthTexels = GetFloat(node, "run_width", 0.004f) * res;
            var gravityDown = GetString(node, "gravity", "down") == "down";
            var seed = GetSeed(node, "seed", 0u);

            b1 = texturePool.Acquire(Format.R32_Float, res, res);
            b2 = texturePool.Acquire(Format.R32_Float, res, res);
            geo = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            a = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            b = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            f = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, inH, b1.Resource, b1.Uav, Format.R32_Float, 1u, 0.35f * scaleTexels);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, inH, b2.Resource, b2.Uav, Format.R32_Float, 1u, 1.6f * scaleTexels);

            var step = Math.Max((int)MathF.Floor(0.6f * scaleTexels + 0.5f), 1);

            b1.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            b2.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, geo.Resource);
            var geoP = new PatinaWeatherPassParamsGpu
            {
                Step = step,
            };
            DispatchCompute(
                cmd, slice, weatherGeoPso, res, res, plan.Seed, plan.Wrap, geoP,
                input0: inH.Srv.Index,
                input1: b1.Srv.Index,
                input2: b2.Srv.Index,
                output0: geo.Uav.Index);

            lv = WeatherQuantiles(cmd, slice, plan, geo, 3u, 0.7f, 0.98f);
            mid = RecordHistogramLevels(cmd, slice, plan, inH.Resource!, inH.Srv, res, res, 1u, 0.5f, 0.5f);

            var fRun = PatinaWeatherMath.RunCells(runWidthTexels, res);
            geo.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            lv.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            mid.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, a.Resource);

            var fieldP = new PatinaWeatherPassParamsGpu
            {
                Seed = seed,
                FRun = fRun,
                LengthTexels = runLengthTexels,
                Step = step,
            };
            DispatchCompute(
                cmd, slice, weatherFieldPso, res, res, plan.Seed, plan.Wrap, fieldP,
                input0: geo.Srv.Index,
                input1: lv.Srv.Index,
                input2: b1.Srv.Index,
                input3: mid.Srv.Index,
                output0: a.Uav.Index);

            if (gravityDown)
            {
                foreach (var jump in PatinaWeatherMath.FallSteps(runLengthTexels))
                {
                    a.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                    TransitionForWrite(cmd, b.Resource);
                    var fallP = new PatinaWeatherPassParamsGpu { Step = jump };
                    DispatchCompute(
                        cmd, slice, weatherFallPso, res, res, plan.Seed, plan.Wrap, fallP,
                        input0: a.Srv.Index,
                        output0: b.Uav.Index);
                    (a, b) = (b, a);
                }
            }

            a.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, f.Resource);
            var mixP = new PatinaWeatherPassParamsGpu
            {
                Seed = seed,
                HasId = hasId ? 1u : 0u,
                Settle = settle,
                Sway = 5.0f * runWidthTexels,
                FRun = fRun,
                Step = step,
            };
            DispatchCompute(
                cmd, slice, weatherMixPso, res, res, plan.Seed, plan.Wrap, mixP,
                input0: geo.Srv.Index,
                input1: lv.Srv.Index,
                input2: b1.Srv.Index,
                input3: mid.Srv.Index,
                input4: a.Srv.Index,
                input5: hasId ? inId.Srv.Index : BindlessSrv.InvalidIndex,
                output0: f.Uav.Index);

            var (gLo, gHi) = PatinaWeatherMath.Cuts(amount);
            var (wLo, wHi) = PatinaWeatherMath.Cuts(0.3f * wear);
            gl = WeatherQuantiles(cmd, slice, plan, f, 0u, gLo, gHi);
            wl = WeatherQuantiles(cmd, slice, plan, f, 1u, wLo, wHi);

            var outGrime = outputs["grime"];
            var outRuns = outputs["runs"];
            var outWorn = outputs["worn"];
            var outDrift = outputs["drift"];

            f.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            gl.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            wl.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, outGrime.Resource);
            TransitionForWrite(cmd, outRuns.Resource);
            TransitionForWrite(cmd, outWorn.Resource);
            TransitionForWrite(cmd, outDrift.Resource);

            var cutP = new PatinaWeatherPassParamsGpu
            {
                Amount = amount,
                Wear = wear,
            };
            DispatchCompute(
                cmd, slice, weatherCutPso, res, res, plan.Seed, plan.Wrap, cutP,
                input0: f.Srv.Index,
                input1: gl.Srv.Index,
                input2: wl.Srv.Index,
                output0: outGrime.Uav.Index,
                output1: outRuns.Uav.Index,
                output2: outWorn.Uav.Index,
                output3: outDrift.Uav.Index);
        }
        finally
        {
            ReleaseIfNonNull(constHTex);
            ReleaseIfNonNull(wl);
            ReleaseIfNonNull(gl);
            ReleaseIfNonNull(mid);
            ReleaseIfNonNull(lv);
            ReleaseIfNonNull(f);
            ReleaseIfNonNull(b);
            ReleaseIfNonNull(a);
            ReleaseIfNonNull(geo);
            ReleaseIfNonNull(b2);
            ReleaseIfNonNull(b1);
        }
    }

    private PooledTex WeatherQuantiles(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        PooledTex colorSrc,
        uint channel,
        float lo,
        float hi)
    {
        var res = plan.Resolution;
        var one = texturePool.Acquire(Format.R32_Float, res, res);
        try
        {
            colorSrc.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, one.Resource);
            var pickP = new PatinaWeatherPassParamsGpu { Channel = channel };
            DispatchCompute(
                cmd, slice, weatherPickPso, res, res, plan.Seed, plan.Wrap, pickP,
                input0: colorSrc.Srv.Index,
                output0: one.Uav.Index);

            return RecordHistogramLevels(cmd, slice, plan, one.Resource, one.Srv, res, res, 1u, lo, hi);
        }
        finally
        {
            texturePool.Release(one);
        }
    }

    private PooledTex ReduceMinMax(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        D3D12TrackedResource srcRes,
        BindlessSrv srcSrv,
        uint srcChannels)
    {
        srcRes.Transition(cmd, ResourceStates.NonPixelShaderResource);
        var nbX = (plan.Resolution + 15) / 16;
        var nbY = (plan.Resolution + 15) / 16;
        var mm = texturePool.Acquire(Format.R32G32_Float, nbX, nbY);
        try
        {
            TransitionForWrite(cmd, mm.Resource);

            var mmP = new PatinaHistMinMaxParamsGpu { SrcChannels = srcChannels };
            DispatchCompute(
                cmd, slice, histMinMaxPso, nbX, nbY, plan.Seed, plan.Wrap, mmP,
                input0: srcSrv.Index,
                output0: mm.Uav.Index);

            while (mm.Width != 1 || mm.Height != 1)
            {
                var nx = (mm.Width + 1) / 2;
                var ny = (mm.Height + 1) / 2;
                var nxt = texturePool.Acquire(Format.R32G32_Float, nx, ny);
                try
                {
                    mm.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                    TransitionForWrite(cmd, nxt.Resource);

                    uint dummy = 0u;
                    DispatchCompute(
                        cmd, slice, histMinMaxReducePso, nx, ny, plan.Seed, plan.Wrap, dummy,
                        input0: mm.Srv.Index,
                        output0: nxt.Uav.Index);

                    texturePool.Release(mm);
                    mm = nxt;
                    nxt = null;
                }
                finally
                {
                    if (nxt is not null)
                    {
                        texturePool.Release(nxt);
                    }
                }
            }

            var result = mm;
            mm = null;
            return result;
        }
        finally
        {
            if (mm is not null)
            {
                texturePool.Release(mm);
            }
        }
    }

    private PooledTex RecordHistogramLevels(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaPlan plan,
        D3D12TrackedResource srcRes,
        BindlessSrv srcSrv,
        int width,
        int height,
        uint srcChannels,
        float pLo,
        float pHi)
    {
        var mm = ReduceMinMax(cmd, slice, plan, srcRes, srcSrv, srcChannels);
        var nbX = (width + 15) / 16;
        var nbY = (height + 15) / 16;
        PooledTex? hist = null;

        try
        {
            hist = texturePool.Acquire(Format.R32_UInt, nbX * 16, nbY * 16);
            srcRes.Transition(cmd, ResourceStates.NonPixelShaderResource);
            mm.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, hist.Resource);

            var blockP = new PatinaWeatherPassParamsGpu { SrcChannels = srcChannels };
            DispatchCompute(
                cmd, slice, histBlockPso, nbX * 8, nbY * 8, plan.Seed, plan.Wrap, blockP,
                input0: srcSrv.Index,
                input1: mm.Srv.Index,
                output0: hist.Uav.Index);

            var bx = nbX;
            var by = nbY;
            while (bx != 1 || by != 1)
            {
                bx = (bx + 1) / 2;
                by = (by + 1) / 2;
                var nxt = texturePool.Acquire(Format.R32_UInt, bx * 16, by * 16);
                try
                {
                    hist.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                    TransitionForWrite(cmd, nxt.Resource);

                    uint dummy = 0u;
                    DispatchCompute(
                        cmd, slice, histReducePso, bx * 16, by * 16, plan.Seed, plan.Wrap, dummy,
                        input0: hist.Srv.Index,
                        output0: nxt.Uav.Index);

                    texturePool.Release(hist);
                    hist = nxt;
                    nxt = null;
                }
                finally
                {
                    if (nxt is not null)
                    {
                        texturePool.Release(nxt);
                    }
                }
            }

            var lv = texturePool.Acquire(Format.R32G32B32A32_Float, 1, 1);
            try
            {
                hist.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                mm.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                TransitionForWrite(cmd, lv.Resource);

                var lvlP = new PatinaWeatherPassParamsGpu { PLo = pLo, PHi = pHi };
                DispatchCompute(
                    cmd, slice, histLevelPso, 1, 1, plan.Seed, plan.Wrap, lvlP,
                    input0: hist.Srv.Index,
                    input1: mm.Srv.Index,
                    output0: lv.Uav.Index);

                var result = lv;
                lv = null;
                return result;
            }
            finally
            {
                if (lv is not null)
                {
                    texturePool.Release(lv);
                }
            }
        }
        finally
        {
            if (hist is not null)
            {
                texturePool.Release(hist);
            }
            texturePool.Release(mm);
        }
    }

    private void ExecutePackAndWeather(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PooledTex[]? transientSlots,
        in PatinaMeshMapInputs meshMaps,
        in PatinaWeatheringParams weathering)
    {
        ResolvedInput ResolveOutputChannel(string name, PatinaConstantValue fallback)
        {
            if (!plan.Outputs.TryGetValue(name, out var binding))
            {
                return new ResolvedInput(true, fallback, null, BindlessSrv.Invalid, fallback.FieldType);
            }

            if (binding.FoldedConstant.HasValue)
            {
                return new ResolvedInput(true, binding.FoldedConstant.Value, null, BindlessSrv.Invalid, binding.FieldType);
            }

            if (instance.EnableDirtySubgraphCache)
            {
                var slot = instance.CachedOutputs[binding.SourceRef];
                return new ResolvedInput(false, default, slot.Resource, slot.Srv, binding.FieldType);
            }

            var pooled = transientSlots![binding.SlotIndex!.Value];
            return new ResolvedInput(false, default, pooled.Resource, pooled.Srv, binding.FieldType);
        }

        var inAlbedo = ResolveOutputChannel("albedo", PatinaConstantValue.FromColor(new Vector3(0.5f, 0.5f, 0.5f)));
        var inNormal = ResolveOutputChannel("normal", PatinaConstantValue.FromVec3(Vector3.UnitZ));
        var inRough = ResolveOutputChannel("roughness", PatinaConstantValue.FromGray(0.5f));
        var inMetal = ResolveOutputChannel("metallic", PatinaConstantValue.FromGray(0.0f));
        var inAo = ResolveOutputChannel("ao", PatinaConstantValue.FromGray(1.0f));
        var inHeight = ResolveOutputChannel("height", PatinaConstantValue.FromGray(0.5f));

        TransitionForRead(cmd, inAlbedo);
        TransitionForRead(cmd, inNormal);
        TransitionForRead(cmd, inRough);
        TransitionForRead(cmd, inMetal);
        TransitionForRead(cmd, inAo);
        TransitionForRead(cmd, inHeight);

        var outs = instance.Outputs;
        outs.AlbedoChannel.Resource.Transition(cmd, ResourceStates.UnorderedAccess);
        outs.NormalChannel.Resource.Transition(cmd, ResourceStates.UnorderedAccess);
        outs.MetallicRoughnessChannel.Resource.Transition(cmd, ResourceStates.UnorderedAccess);
        outs.OcclusionChannel.Resource.Transition(cmd, ResourceStates.UnorderedAccess);
        outs.HeightChannel.Resource.Transition(cmd, ResourceStates.UnorderedAccess);

        uint constFlags = 0u;
        if (inAlbedo.IsConst) constFlags |= 1u;
        if (inNormal.IsConst) constFlags |= 2u;
        if (inRough.IsConst) constFlags |= 4u;
        if (inMetal.IsConst) constFlags |= 8u;
        if (inAo.IsConst) constFlags |= 16u;
        if (inHeight.IsConst) constFlags |= 32u;
        if (!inNormal.IsConst && inNormal.FieldType == PatinaFieldType.Color) constFlags |= 64u;
        if (meshMaps.ObjectNormalEncoding == PatinaNormalEncoding.Encoded01) constFlags |= 128u;

        var constNormalVec = new Vector4(0.0f, 0.0f, 1.0f, 0.0f);
        if (inNormal.IsConst)
        {
            constNormalVec = inNormal.FieldType == PatinaFieldType.Color
                ? new Vector4(
                    inNormal.ConstValue.Value.X * 2.0f - 1.0f,
                    inNormal.ConstValue.Value.Y * 2.0f - 1.0f,
                    inNormal.ConstValue.Value.Z * 2.0f - 1.0f,
                    0.0f)
                : inNormal.ConstValue.Value;
        }

        var packP = new PatinaPackParamsGpu
        {
            ConstFlags = constFlags,
            MeshAoSrv = PatinaMeshMapInputs.ResolveSrv(meshMaps.AoSrv),
            MeshCurvatureSrv = PatinaMeshMapInputs.ResolveSrv(meshMaps.CurvatureSrv),
            MeshObjectNormalSrv = PatinaMeshMapInputs.ResolveSrv(meshMaps.ObjectNormalSrv),
            MeshPositionSrv = PatinaMeshMapInputs.ResolveSrv(meshMaps.PositionSrv),
            MeshThicknessSrv = PatinaMeshMapInputs.ResolveSrv(meshMaps.ThicknessSrv),
            Scorch = weathering.Scorch,
            Rust = weathering.Rust,
            Wetness = weathering.Wetness,
            Snow = weathering.Snow,
            WeatherSeed = weathering.Seed,
            ConstRoughness = inRough.IsConst ? inRough.ConstValue.Scalar : 0.5f,
            ConstMetallic = inMetal.IsConst ? inMetal.ConstValue.Scalar : 0.0f,
            ConstAo = inAo.IsConst ? inAo.ConstValue.Scalar : 1.0f,
            ConstHeight = inHeight.IsConst ? inHeight.ConstValue.Scalar : 0.5f,
            ConstAlbedo = inAlbedo.IsConst ? inAlbedo.ConstValue.Value : new Vector4(0.5f, 0.5f, 0.5f, 1.0f),
            ConstNormal = constNormalVec,
        };

        DispatchCompute(
            cmd, slice, packAndWeatherPso, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, packP,
            input0: inAlbedo.IsConst ? BindlessSrv.InvalidIndex : inAlbedo.Srv.Index,
            input1: inNormal.IsConst ? BindlessSrv.InvalidIndex : inNormal.Srv.Index,
            input2: inRough.IsConst ? BindlessSrv.InvalidIndex : inRough.Srv.Index,
            input3: inMetal.IsConst ? BindlessSrv.InvalidIndex : inMetal.Srv.Index,
            input4: inAo.IsConst ? BindlessSrv.InvalidIndex : inAo.Srv.Index,
            input5: inHeight.IsConst ? BindlessSrv.InvalidIndex : inHeight.Srv.Index,
            output0: outs.AlbedoChannel.PerMipUavs[0].Index,
            output1: outs.NormalChannel.PerMipUavs[0].Index,
            output2: outs.MetallicRoughnessChannel.PerMipUavs[0].Index,
            output3: outs.OcclusionChannel.PerMipUavs[0].Index,
            output4: outs.HeightChannel.PerMipUavs[0].Index);
    }

    private ResolvedInput ResolveInput(
        PatinaMaterialInstance instance,
        PooledTex[]? transientSlots,
        PatinaStepInput inp)
    {
        if (inp.FoldedConstant.HasValue)
        {
            return new ResolvedInput(true, inp.FoldedConstant.Value, null, BindlessSrv.Invalid, inp.FieldType);
        }

        if (instance.EnableDirtySubgraphCache)
        {
            var slot = instance.CachedOutputs[inp.SourceRef];
            return new ResolvedInput(false, default, slot.Resource, slot.Srv, inp.FieldType);
        }

        var pooled = transientSlots![inp.SlotIndex!.Value];
        return new ResolvedInput(false, default, pooled.Resource, pooled.Srv, inp.FieldType);
    }

    private ResolvedOutput ResolveOutput(
        PatinaMaterialInstance instance,
        PooledTex[]? transientSlots,
        int resolution,
        PatinaStepOutput outp)
    {
        if (instance.EnableDirtySubgraphCache)
        {
            if (!instance.CachedOutputs.TryGetValue(outp.OutputRef, out var cached) ||
                cached.Format != outp.DxgiFormat)
            {
                cached = AllocateAndReplaceCachedSlot(
                    instance.CachedOutputs,
                    outp.OutputRef,
                    cached,
                    () =>
                    {
                        var res = device.CreateCommittedResource(
                            HeapType.Default,
                            ResourceDescription.Texture2D(
                                outp.DxgiFormat,
                                (uint)resolution,
                                (uint)resolution,
                                1,
                                1,
                                1,
                                0,
                                ResourceFlags.AllowUnorderedAccess),
                            ResourceStates.Common,
                            null);
                        return new D3D12TrackedResource(res, ResourceStates.Common, $"Fensalir.Patina.Cache.{outp.OutputRef}");
                    },
                    tracked => bindless.AllocateSrv(tracked.Resource, new ShaderResourceViewDescription
                    {
                        Format = outp.DxgiFormat,
                        ViewDimension = ShaderResourceViewDimension.Texture2D,
                        Shader4ComponentMapping = ShaderComponentMapping.Default,
                        Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
                    }),
                    tracked => bindless.AllocateUav(tracked.Resource, null, new UnorderedAccessViewDescription
                    {
                        Format = outp.DxgiFormat,
                        ViewDimension = UnorderedAccessViewDimension.Texture2D,
                        Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
                    }),
                    srv => bindless.Free(srv),
                    uav => bindless.Free(uav),
                    tracked => tracked.Dispose(),
                    old =>
                    {
                        bindless.Retire(old.Srv);
                        bindless.Retire(old.Uav);
                        bindless.RetireResource(old.Resource);
                    },
                    (tracked, srv, uav) => new PatinaMaterialInstance.CachedSlot
                    {
                        Resource = tracked,
                        Srv = srv,
                        Uav = uav,
                        Format = outp.DxgiFormat,
                    });
            }

            return new ResolvedOutput(cached.Resource, cached.Uav, cached.Srv, outp.FieldType, outp.DxgiFormat);
        }

        var pooled = transientSlots![outp.SlotIndex];
        return new ResolvedOutput(pooled.Resource, pooled.Uav, pooled.Srv, outp.FieldType, outp.DxgiFormat);
    }

    internal static TSlot AllocateAndReplaceCachedSlot<TSlot, TRes, TSrv, TUav>(
        IDictionary<PatinaNodeRef, TSlot> cache,
        PatinaNodeRef key,
        TSlot? existing,
        Func<TRes> createResource,
        Func<TRes, TSrv> allocateSrv,
        Func<TRes, TUav> allocateUav,
        Action<TSrv> freeSrv,
        Action<TUav> freeUav,
        Action<TRes> disposeResource,
        Action<TSlot> retireExisting,
        Func<TRes, TSrv, TUav, TSlot> makeSlot)
        where TSlot : class
    {
        var tracked = createResource();
        TSrv srv = default!;
        TUav uav = default!;
        var hasSrv = false;
        var hasUav = false;
        try
        {
            srv = allocateSrv(tracked);
            hasSrv = true;
            uav = allocateUav(tracked);
            hasUav = true;
        }
        catch
        {
            if (hasUav) freeUav(uav);
            if (hasSrv) freeSrv(srv);
            disposeResource(tracked);
            throw;
        }

        if (existing is not null)
        {
            retireExisting(existing);
        }

        var created = makeSlot(tracked, srv, uav);
        cache[key] = created;
        return created;
    }

    internal static (TRing Ring, TSrv Srv) CreateFrameSliceWithRollback<TRing, TSrv>(
        Func<TRing> createRing,
        Func<TRing, TSrv> allocateSrv,
        Action<TRing> disposeRing)
    {
        var ring = createRing();
        try
        {
            var srv = allocateSrv(ring);
            return (ring, srv);
        }
        catch
        {
            disposeRing(ring);
            throw;
        }
    }

    private ID3D12PipelineState CreatePso(
        DxcShaderCompiler compiler,
        string dir,
        string fileName,
        string entryPoint,
        string debugName)
    {
        var bytecode = compiler.LoadOrCompile(
            Path.Combine(dir, fileName),
            entryPoint,
            DxcShaderCompiler.DefaultComputeProfile);
        var pso = device.CreateComputePipelineState(new ComputePipelineStateDescription
        {
            RootSignature = bindless.RootSignature,
            ComputeShader = bytecode.ToArray(),
        });
        pso.Name = debugName;
        psos.Add(pso);
        return pso;
    }

    private void ValidateFrameSlot(int frameSlotIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameSlices.Length);
    }

    private static float GetFloat(PatinaIrNode node, string name, float def) =>
        node.Params.TryGetValue(name, out var val) && val is not null
            ? (float)PatinaGraph.AsFiniteDouble(val, node.Id, node.Type, name)
            : def;

    private static int GetInt(PatinaIrNode node, string name, int def) =>
        node.Params.TryGetValue(name, out var val) && val is not null
            ? Convert.ToInt32(val)
            : def;

    private static uint GetSeed(PatinaIrNode node, string name, uint def) =>
        node.Params.TryGetValue(name, out var val) && val is not null
            ? Convert.ToUInt32(val)
            : def;

    private static string GetString(PatinaIrNode node, string name, string def) =>
        node.Params.TryGetValue(name, out var val) && val is string s
            ? s
            : def;

    private static Vector3 GetColor(PatinaIrNode node, string name, Vector3 def)
    {
        if (!node.Params.TryGetValue(name, out var val) || val is not IReadOnlyList<object?> arr || arr.Count != 3)
        {
            return def;
        }
        return new Vector3(
            (float)PatinaGraph.AsFiniteDouble(arr[0], node.Id, node.Type, $"{name}[0]"),
            (float)PatinaGraph.AsFiniteDouble(arr[1], node.Id, node.Type, $"{name}[1]"),
            (float)PatinaGraph.AsFiniteDouble(arr[2], node.Id, node.Type, $"{name}[2]"));
    }

    private static Vector4[] ParseColorStops(PatinaIrNode node, string paramName = "stops")
    {
        if (!node.Params.TryGetValue(paramName, out var raw) || raw is not IReadOnlyList<object?> list || list.Count == 0)
        {
            throw new PatinaIrException(
                $"Node '{node.Id}' (type '{node.Type}'): '{paramName}' must be a non-empty array of color stops.");
        }

        var stops = new List<Vector4>(list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not IReadOnlyList<object?> arr)
            {
                throw new PatinaIrException(
                    $"Node '{node.Id}' (type '{node.Type}'): '{paramName}[{i}]' must be an array.");
            }

            if (arr.Count == 4)
            {
                stops.Add(new Vector4(
                    (float)PatinaGraph.AsFiniteDouble(arr[0], node.Id, node.Type, $"{paramName}[{i}].pos"),
                    (float)PatinaGraph.AsFiniteDouble(arr[1], node.Id, node.Type, $"{paramName}[{i}].r"),
                    (float)PatinaGraph.AsFiniteDouble(arr[2], node.Id, node.Type, $"{paramName}[{i}].g"),
                    (float)PatinaGraph.AsFiniteDouble(arr[3], node.Id, node.Type, $"{paramName}[{i}].b")));
            }
            else if (arr.Count == 2 && arr[1] is IReadOnlyList<object?> rgb && rgb.Count == 3)
            {
                stops.Add(new Vector4(
                    (float)PatinaGraph.AsFiniteDouble(arr[0], node.Id, node.Type, $"{paramName}[{i}].pos"),
                    (float)PatinaGraph.AsFiniteDouble(rgb[0], node.Id, node.Type, $"{paramName}[{i}].r"),
                    (float)PatinaGraph.AsFiniteDouble(rgb[1], node.Id, node.Type, $"{paramName}[{i}].g"),
                    (float)PatinaGraph.AsFiniteDouble(rgb[2], node.Id, node.Type, $"{paramName}[{i}].b")));
            }
            else
            {
                throw new PatinaIrException(
                    $"Node '{node.Id}' (type '{node.Type}'): '{paramName}[{i}]' must be [pos, r, g, b] or [pos, [r, g, b]].");
            }
        }

        stops.Sort((a, b) => a.X.CompareTo(b.X));
        return stops.ToArray();
    }

    internal static int[] JfaSteps(int n)
    {
        var steps = new List<int> { 1 };
        for (var s = n / 2; s >= 1; s /= 2)
        {
            steps.Add(s);
        }
        if (n >= 4)
        {
            steps.Add(2);
            steps.Add(1);
        }
        return steps.ToArray();
    }

    internal static int[] BoxSteps(int n)
    {
        var down = new List<int>();
        var limit = Math.Max(n / 4, 1);
        for (var k = 14; k >= 0; k--)
        {
            var s = 1 << k;
            if (s <= limit)
            {
                down.Add(s);
            }
        }
        var result = new int[down.Count * 2];
        down.CopyTo(result, 0);
        down.CopyTo(result, down.Count);
        return result;
    }

    private PooledTex EmitJfa(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        uint seed,
        bool wrap,
        int resolution,
        D3D12TrackedResource maskRes,
        BindlessSrv maskSrv,
        bool seedOff)
    {
        maskRes.Transition(cmd, ResourceStates.NonPixelShaderResource);
        PooledTex? a = null;
        PooledTex? b = null;
        try
        {
            a = texturePool.Acquire(Format.R32G32_Float, resolution, resolution);
            b = texturePool.Acquire(Format.R32G32_Float, resolution, resolution);
            TransitionForWrite(cmd, a.Resource);
            var initP = new PatinaJfaParamsGpu { SeedOff = seedOff ? 1u : 0u };
            DispatchCompute(
                cmd, slice, jfaInitPso, resolution, resolution, seed, wrap, initP,
                input0: maskSrv.Index,
                output0: a.Uav.Index);

            foreach (var step in JfaSteps(resolution))
            {
                a.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                TransitionForWrite(cmd, b.Resource);
                var stepP = new PatinaJfaParamsGpu { Step = step };
                DispatchCompute(
                    cmd, slice, jfaStepPso, resolution, resolution, seed, wrap, stepP,
                    input0: a.Srv.Index,
                    output0: b.Uav.Index);
                (a, b) = (b, a);
            }

            var result = a;
            a = null;
            return result;
        }
        finally
        {
            ReleaseIfNonNull(a);
            ReleaseIfNonNull(b);
        }
    }

    private (PooledTex Near, PooledTex Reach) EmitNear(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        uint seed,
        bool wrap,
        int resolution,
        D3D12TrackedResource piecesRes,
        BindlessSrv piecesSrv,
        bool box = true) =>
        EmitMarkBoxAndJfa(cmd, slice, seed, wrap, resolution, piecesRes, piecesSrv, stoneMarkPso, box);

    private (PooledTex Near, PooledTex Reach) EmitMeasure(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        uint seed,
        bool wrap,
        int resolution,
        D3D12TrackedResource piecesRes,
        BindlessSrv piecesSrv) =>
        EmitMarkBoxAndJfa(cmd, slice, seed, wrap, resolution, piecesRes, piecesSrv, masonryMarkPso, box: true);

    private (PooledTex Near, PooledTex Reach) EmitMarkBoxAndJfa(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        uint seed,
        bool wrap,
        int resolution,
        D3D12TrackedResource piecesRes,
        BindlessSrv piecesSrv,
        ID3D12PipelineState markPso,
        bool box)
    {
        piecesRes.Transition(cmd, ResourceStates.NonPixelShaderResource);
        PooledTex? mask = null;
        PooledTex? a = null;
        PooledTex? b = null;
        PooledTex? near = null;
        try
        {
            mask = texturePool.Acquire(Format.R32_Float, resolution, resolution);
            a = texturePool.Acquire(Format.R32G32B32A32_Float, resolution, resolution);
            b = texturePool.Acquire(Format.R32G32B32A32_Float, resolution, resolution);
            TransitionForWrite(cmd, mask.Resource);
            TransitionForWrite(cmd, a.Resource);
            uint dummy = 0u;
            DispatchCompute(
                cmd, slice, markPso, resolution, resolution, seed, wrap, dummy,
                input0: piecesSrv.Index,
                output0: mask.Uav.Index,
                output1: a.Uav.Index);

            if (box)
            {
                foreach (var step in BoxSteps(resolution))
                {
                    a.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                    TransitionForWrite(cmd, b.Resource);
                    var boxP = new PatinaPieceBoxParamsGpu { Step = step };
                    DispatchCompute(
                        cmd, slice, masonryBoxPso, resolution, resolution, seed, wrap, boxP,
                        input0: piecesSrv.Index,
                        input1: a.Srv.Index,
                        output0: b.Uav.Index);
                    (a, b) = (b, a);
                }
            }

            near = EmitJfa(cmd, slice, seed, wrap, resolution, mask.Resource, mask.Srv, seedOff: false);
            var nearRes = near;
            var reachRes = a;
            near = null;
            a = null;
            return (nearRes, reachRes);
        }
        finally
        {
            ReleaseIfNonNull(near);
            ReleaseIfNonNull(a);
            ReleaseIfNonNull(b);
            ReleaseIfNonNull(mask);
        }
    }

    private PooledTex EmitExposure(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        uint seed,
        bool wrap,
        int resolution,
        D3D12TrackedResource inHeightRes,
        BindlessSrv inHeightSrv,
        D3D12TrackedResource softRes,
        BindlessSrv softSrv,
        ReadOnlySpan<(float SigmaTexels, float Strength)> steps)
    {
        if (steps.IsEmpty)
        {
            throw new ArgumentException("EmitExposure requires at least one step.", nameof(steps));
        }

        PooledTex? around = null;
        PooledTex? cur = null;
        PooledTex? spare = null;
        try
        {
            around = texturePool.Acquire(Format.R32_Float, resolution, resolution);
            cur = texturePool.Acquire(Format.R32_Float, resolution, resolution);
            spare = texturePool.Acquire(Format.R32_Float, resolution, resolution);
            softRes.Transition(cmd, ResourceStates.NonPixelShaderResource);
            var srcRes = inHeightRes;
            var srcSrv = inHeightSrv;

            for (var i = 0; i < steps.Length; i++)
            {
                var (sigmaTexels, strength) = steps[i];
                var srcInput = new ResolvedInput(false, default, srcRes, srcSrv, PatinaFieldType.Gray);
                EmitBlur(cmd, slice, seed, wrap, resolution, srcInput, around.Resource, around.Uav, Format.R32_Float, 1u, sigmaTexels);

                srcRes.Transition(cmd, ResourceStates.NonPixelShaderResource);
                around.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                var dstTex = i == 0 ? cur : spare;
                TransitionForWrite(cmd, dstTex.Resource);

                var expP = new PatinaExposureParamsGpu { Strength = strength };
                DispatchCompute(
                    cmd, slice, exposurePso, resolution, resolution, seed, wrap, expP,
                    input0: srcSrv.Index,
                    input1: around.Srv.Index,
                    input2: softSrv.Index,
                    output0: dstTex.Uav.Index);

                if (i > 0)
                {
                    (cur, spare) = (spare, cur);
                }
                srcRes = cur.Resource;
                srcSrv = cur.Srv;
            }

            var result = cur;
            cur = null;
            return result;
        }
        finally
        {
            ReleaseIfNonNull(around);
            ReleaseIfNonNull(cur);
            ReleaseIfNonNull(spare);
        }
    }

    internal void RunHistogramLevelsForTest(
        ID3D12GraphicsCommandList cmd,
        int frameSlotIndex,
        int resolution,
        D3D12TrackedResource srcRes,
        BindlessSrv srcSrv,
        D3D12TrackedResource dst1x1Res,
        uint srcChannels,
        float pLo,
        float pHi)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidateFrameSlot(frameSlotIndex);
        bindless.Bind(cmd);
        cmd.SetComputeRootSignature(bindless.RootSignature);

        var dummyDoc = new PatinaIrDocument(
            1,
            "material",
            0u,
            true,
            "xy",
            [],
            new Dictionary<string, PatinaNodeRef>(),
            new Dictionary<string, PatinaNodeRef>());
        var dummyPlan = new PatinaPlan(
            resolution,
            0u,
            true,
            "xy",
            PatinaNormalConvention.OpenGl,
            [],
            [],
            new Dictionary<PatinaNodeRef, PatinaConstantValue>(),
            new Dictionary<string, PatinaOutputBinding>(),
            new Dictionary<string, string>(),
            [],
            new Dictionary<string, IReadOnlyList<string>>());
        _ = dummyDoc;

        var lv = RecordHistogramLevels(
            cmd, frameSlices[frameSlotIndex], dummyPlan, srcRes, srcSrv, resolution, resolution, srcChannels, pLo, pHi);
        try
        {
            lv.Resource.Transition(cmd, ResourceStates.CopySource);
            dst1x1Res.Transition(cmd, ResourceStates.CopyDest);
            cmd.CopyResource(dst1x1Res.Resource, lv.Resource.Resource);
        }
        finally
        {
            texturePool.Release(lv);
        }
    }

    internal BindlessSrv GetOrUploadLargeTableForTest<T>(
        ID3D12GraphicsCommandList cmd,
        int frameSlotIndex,
        PatinaMaterialInstance instance,
        string cacheKey,
        Func<T[]> buildData)
        where T : unmanaged =>
        GetOrUploadLargeTable(cmd, frameSlices[frameSlotIndex], instance, cacheKey, buildData);

    private BindlessSrv GetOrUploadLargeTable<T>(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        string cacheKey,
        Func<T[]> buildData)
        where T : unmanaged
    {
        if (instance.LargeTableCache.TryGetValue(cacheKey, out var cached))
        {
            instance.TouchLargeTableKey(cacheKey);
            return cached.Srv;
        }

        instance.EvictLargeTableOverflow(bindless);

        var data = buildData();
        if (data.Length == 0)
        {
            throw new InvalidOperationException($"Large table '{cacheKey}' cannot be empty.");
        }

        var stride = Unsafe.SizeOf<T>();
        var byteSize = (long)data.Length * stride;
        var uploadBytes = (ulong)byteSize;

        var defaultRes = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Buffer(uploadBytes),
            ResourceStates.Common,
            null);
        defaultRes.Name = $"Fensalir.Patina.LargeTable.{cacheKey}";

        ID3D12Resource? staging = null;
        BindlessSrv srv = BindlessSrv.Invalid;
        try
        {
            staging = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(uploadBytes),
                ResourceStates.GenericRead,
                null);
            staging.Name = $"Fensalir.Patina.LargeTableStage.{cacheKey}";

            var mapped = staging.Map<byte>(0);
            MemoryMarshal.AsBytes(data.AsSpan()).CopyTo(new Span<byte>(mapped, (int)byteSize));
            staging.Unmap(0, null);

            cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
                defaultRes,
                ResourceStates.Common,
                ResourceStates.CopyDest));
            cmd.CopyBufferRegion(defaultRes, 0, staging, 0, uploadBytes);
            cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
                defaultRes,
                ResourceStates.CopyDest,
                ResourceStates.NonPixelShaderResource));

            srv = bindless.AllocateSrv(defaultRes, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = (uint)data.Length,
                    StructureByteStride = (uint)stride,
                },
            });

            slice.TrackTransient(staging);
            staging = null;

            instance.LargeTableCache[cacheKey] = new PatinaMaterialInstance.CachedLargeTable
            {
                Resource = defaultRes,
                Srv = srv,
                ByteSize = byteSize,
            };
            instance.TouchLargeTableKey(cacheKey);
            return srv;
        }
        catch
        {
            bindless.Free(srv);
            staging?.Dispose();
            defaultRes.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (var pso in psos)
        {
            bindless.RetireResource(pso);
        }
        psos.Clear();

        foreach (var slice in frameSlices)
        {
            slice?.Dispose(bindless);
        }

        texturePool.Dispose();
        mipGenerator?.Dispose();
    }

    private readonly record struct ResolvedInput(
        bool IsConst,
        PatinaConstantValue ConstValue,
        D3D12TrackedResource? Resource,
        BindlessSrv Srv,
        PatinaFieldType FieldType);

    private readonly record struct ResolvedOutput(
        D3D12TrackedResource Resource,
        BindlessUav Uav,
        BindlessSrv Srv,
        PatinaFieldType FieldType,
        Format DxgiFormat);

    private sealed class PooledTex
    {
        public required D3D12TrackedResource Resource { get; init; }
        public required BindlessSrv Srv { get; init; }
        public required BindlessUav Uav { get; init; }
        public required Format Format { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
    }

    private sealed class PatinaTexturePool(ID3D12Device device, BindlessHeap bindless) : IDisposable
    {
        private readonly Dictionary<(Format Format, int Width, int Height), Stack<PooledTex>> free = new();
        private readonly List<PooledTex> all = [];

        public PooledTex Acquire(Format format, int width, int height)
        {
            var key = (format, width, height);
            if (free.TryGetValue(key, out var stack) && stack.Count > 0)
            {
                return stack.Pop();
            }

            var res = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(
                    format,
                    (uint)width,
                    (uint)height,
                    1,
                    1,
                    1,
                    0,
                    ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common,
                null);
            var tracked = new D3D12TrackedResource(res, ResourceStates.Common, $"Fensalir.Patina.Pool.{format}.{width}x{height}");
            BindlessSrv srv = BindlessSrv.Invalid;
            BindlessUav uav = BindlessUav.Invalid;

            try
            {
                srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
                {
                    Format = format,
                    ViewDimension = ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
                });
                uav = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
                {
                    Format = format,
                    ViewDimension = UnorderedAccessViewDimension.Texture2D,
                    Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
                });
            }
            catch
            {
                bindless.Free(srv);
                bindless.Free(uav);
                tracked.Dispose();
                throw;
            }

            var tex = new PooledTex
            {
                Resource = tracked,
                Srv = srv,
                Uav = uav,
                Format = format,
                Width = width,
                Height = height,
            };
            all.Add(tex);
            return tex;
        }

        public void Release(PooledTex tex)
        {
            var key = (tex.Format, tex.Width, tex.Height);
            if (!free.TryGetValue(key, out var stack))
            {
                stack = new Stack<PooledTex>();
                free[key] = stack;
            }
            stack.Push(tex);
        }

        public void Dispose()
        {
            foreach (var tex in all)
            {
                bindless.Retire(tex.Srv);
                bindless.Retire(tex.Uav);
                bindless.RetireResource(tex.Resource);
            }
            all.Clear();
            free.Clear();
        }
    }

    private sealed class FrameSlice
    {
        private readonly BindlessHeap bindless;
        private readonly Dictionary<(uint W, uint H, uint Seed, uint Wrap), BindlessSrv> ctxCache = new();
        private readonly List<BindlessSrv> transientSrvs = [];
        private readonly List<ID3D12Resource> transientResources = [];

        public FrameSlice(ID3D12Device device, BindlessHeap bindless, int capacityBytes, string name)
        {
            this.bindless = bindless;
            (UploadRing, ParamsByteSrv) = CreateFrameSliceWithRollback(
                () => new D3D12UploadRing(device, capacityBytes, name),
                ring => bindless.AllocateSrv(ring.Resource, new ShaderResourceViewDescription
                {
                    Format = Format.R32_Typeless,
                    ViewDimension = ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = (uint)(ring.CapacityBytes / 4),
                        Flags = BufferShaderResourceViewFlags.Raw,
                    },
                }),
                ring => ring.Dispose());
        }

        public D3D12UploadRing UploadRing { get; }
        public BindlessSrv ParamsByteSrv { get; }

        public BindlessSrv GetOrWriteCtx(uint width, uint height, uint seed, bool wrap)
        {
            var key = (width, height, seed, wrap ? 1u : 0u);
            if (ctxCache.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var ctx = new PatinaCtxGpu
            {
                SizeX = width,
                SizeY = height,
                Seed = seed,
                Wrap = wrap ? 1u : 0u,
                TexelDensity = 0.0f,
                HasCoverage = 0u,
                HasIslandId = 0u,
                Pad0 = 0u,
            };

            var alloc = UploadRing.WriteConstant(ctx);
            var stride = (uint)Unsafe.SizeOf<PatinaCtxGpu>();
            var srv = bindless.AllocateSrv(UploadRing.Resource, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = (ulong)(alloc.OffsetBytes / stride),
                    NumElements = 1u,
                    StructureByteStride = stride,
                },
            });
            transientSrvs.Add(srv);
            ctxCache[key] = srv;
            return srv;
        }

        public BindlessSrv WriteStructuredTable<T>(ReadOnlySpan<T> data)
            where T : unmanaged
        {
            var alloc = UploadRing.WriteArray(data);
            var stride = (uint)Unsafe.SizeOf<T>();
            var srv = bindless.AllocateSrv(UploadRing.Resource, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = (ulong)(alloc.OffsetBytes / stride),
                    NumElements = (uint)data.Length,
                    StructureByteStride = stride,
                },
            });
            transientSrvs.Add(srv);
            return srv;
        }

        public void TrackTransient(ID3D12Resource resource)
        {
            ArgumentNullException.ThrowIfNull(resource);
            transientResources.Add(resource);
        }

        public void Reset(BindlessHeap heap)
        {
            foreach (var srv in transientSrvs)
            {
                heap.Retire(srv);
            }
            transientSrvs.Clear();
            foreach (var res in transientResources)
            {
                heap.RetireResource(res);
            }
            transientResources.Clear();
            ctxCache.Clear();
            UploadRing.Reset();
        }

        public void Dispose(BindlessHeap heap)
        {
            Reset(heap);
            heap.Retire(ParamsByteSrv);
            heap.RetireResource(UploadRing);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaRootConstantsGpu
    {
        public uint CtxSrv;
        public uint ParamsByteSrv;
        public uint ParamsByteOffset;
        public uint TableSrv;
        public uint InputSrv0;
        public uint InputSrv1;
        public uint InputSrv2;
        public uint InputSrv3;
        public uint InputSrv4;
        public uint InputSrv5;
        public uint OutputUav0;
        public uint OutputUav1;
        public uint OutputUav2;
        public uint OutputUav3;
        public uint OutputUav4;
        public uint OutputUav5;
        public uint OutputUav6;
        public uint OutputUav7;
        public uint OutputUav8;
        public uint OutputUav9;
        public uint OutputUav10;
        public uint OutputUav11;
        public uint OutputUav12;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaJfaParamsGpu
    {
        public uint SeedOff;
        public int Step;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaPieceBoxParamsGpu
    {
        public int Step;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaExposureParamsGpu
    {
        public float Strength;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaMathParamsGpu
    {
        public uint Op;
        public uint OutChannels;
        public uint InputAChannels;
        public uint InputBChannels;
        public uint HasConstA;
        public uint HasConstB;
        public float Lo;
        public float Hi;
        public Vector4 ConstA;
        public Vector4 ConstB;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaSmoothstepParamsGpu
    {
        public float Lo;
        public float Hi;
        public uint Channels;
        public uint HasConstX;
        public Vector4 ConstX;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaLevelsParamsGpu
    {
        public float InLo;
        public float InHi;
        public float Gamma;
        public float OutLo;
        public float OutHi;
        public uint Channels;
        public uint HasConstX;
        public uint Pad0;
        public Vector4 ConstX;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaMixParamsGpu
    {
        public uint OutChannels;
        public uint InputAChannels;
        public uint InputBChannels;
        public uint HasConstA;
        public uint HasConstB;
        public uint HasConstT;
        public float ConstT;
        public float Pad0;
        public Vector4 ConstA;
        public Vector4 ConstB;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaRampParamsGpu
    {
        public uint Interpolation;
        public uint StopCount;
        public uint HasConstX;
        public float ConstX;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaTileRandomParamsGpu
    {
        public uint Seed;
        public uint IsIdField;
        public uint HasConstId;
        public float ConstGrayId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaFbmParamsGpu
    {
        public uint Basis;
        public int Freq;
        public int Octaves;
        public float Gain;
        public uint Mode;
        public uint Seed;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaValueNoiseParamsGpu
    {
        public int Freq;
        public uint Interp;
        public uint Seed;
        public uint Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaWorleyParamsGpu
    {
        public int Scale;
        public float Jitter;
        public uint Metric;
        public uint Seed;
        public int Stretch;
        public uint Along;
        public float Bend;
        public uint Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaFineDetailParamsGpu
    {
        public float SizeTexels;
        public float Specks;
        public float Pits;
        public float Cracks;
        public float Bumps;
        public float Patchy;
        public float Vary;
        public uint Seed;
        public uint HasId;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaStackHeightParamsGpu
    {
        public uint Mode;
        public float Amount;
        public float Level;
        public float Scale;
        public float Range;
        public float Softness;
        public float Opacity;
        public float Fillet;
        public uint HasMask;
        public uint HasProfile;
        public uint HasGuide;
        public uint ConstFlags;
        public float ConstBelow;
        public float ConstMask;
        public float ConstProfile;
        public float ConstGuide;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaStackMixParamsGpu
    {
        public float Weight;
        public uint Mode;
        public uint OutChannels;
        public uint BelowChannels;
        public uint TopChannels;
        public uint HasConstBelow;
        public uint HasConstTop;
        public uint HasConstAlpha;
        public Vector4 ConstBelow;
        public Vector4 ConstTop;
        public float ConstAlpha;
        public float Pad0;
        public float Pad1;
        public float Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaStackOccludeParamsGpu
    {
        public uint HasConstA;
        public uint HasConstB;
        public float ConstA;
        public float ConstB;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaHistMinMaxParamsGpu
    {
        public uint SrcChannels;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaStackHnormParamsGpu
    {
        public uint HasConstH;
        public float ConstH;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaBlurParamsGpu
    {
        public int AxisX;
        public int AxisY;
        public int Radius;
        public int Factor;
        public uint OutChannels;
        public uint HasConstSrc;
        public float Pad0;
        public float Pad1;
        public Vector4 ConstSrc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaWarpParamsGpu
    {
        public float Amount;
        public int Freq;
        public int Octaves;
        public uint Seed;
        public uint HasBy;
        public uint HasBySlope;
        public uint OutChannels;
        public uint ConstFlags;
        public Vector4 ConstX;
        public Vector4 ConstBy;
        public float ConstBySlope;
        public float Pad0;
        public float Pad1;
        public float Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaNormalFromHeightParamsGpu
    {
        public float Relief;
        public uint Convention;
        public float Aspect;
        public uint HasConstHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaAoParamsGpu
    {
        public float Relief;
        public uint Steps;
        public uint HasConstHeight;
        public uint Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaWeatherPassParamsGpu
    {
        public int Step;
        public uint Channel;
        public uint Seed;
        public int FRun;
        public float LengthTexels;
        public uint HasId;
        public float Settle;
        public float Sway;
        public float Amount;
        public float Wear;
        public uint SrcChannels;
        public uint HasConstHeight;
        public float PLo;
        public float PHi;
        public float ConstHeight;
        public uint Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaPackParamsGpu
    {
        public uint ConstFlags;
        public uint MeshAoSrv;
        public uint MeshCurvatureSrv;
        public uint MeshObjectNormalSrv;
        public uint MeshPositionSrv;
        public uint MeshThicknessSrv;
        public float Scorch;
        public float Rust;
        public float Wetness;
        public float Snow;
        public uint WeatherSeed;
        public float ConstRoughness;
        public float ConstMetallic;
        public float ConstAo;
        public float ConstHeight;
        public float Pad0;
        public Vector4 ConstAlbedo;
        public Vector4 ConstNormal;
    }
}
