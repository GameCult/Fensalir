using System.Numerics;
using Vortice.DXGI;

namespace Fensalir.D3D12.Patina;

public readonly record struct PatinaSlotDesc(
    int SlotIndex,
    PatinaFieldType FieldType,
    Format DxgiFormat);

public readonly record struct PatinaConstantValue(
    PatinaFieldType FieldType,
    Vector4 Value)
{
    public float Scalar => Value.X;
    public Vector3 ColorRgb => new(Value.X, Value.Y, Value.Z);

    public static PatinaConstantValue FromGray(float v) =>
        new(PatinaFieldType.Gray, new Vector4(v, 0.0f, 0.0f, 1.0f));

    public static PatinaConstantValue FromColor(Vector3 rgb) =>
        new(PatinaFieldType.Color, new Vector4(rgb, 1.0f));

    public static PatinaConstantValue FromVec2(Vector2 v) =>
        new(PatinaFieldType.Vec2, new Vector4(v.X, v.Y, 0.0f, 0.0f));

    public static PatinaConstantValue FromVec3(Vector3 v) =>
        new(PatinaFieldType.Vec3, new Vector4(v, 0.0f));
}

public sealed record PatinaStepInput(
    string PortName,
    PatinaNodeRef SourceRef,
    PatinaFieldType FieldType,
    int? SlotIndex,
    PatinaConstantValue? FoldedConstant);

public sealed record PatinaStepOutput(
    string PortName,
    PatinaNodeRef OutputRef,
    PatinaFieldType FieldType,
    int SlotIndex,
    Format DxgiFormat);

public sealed record PatinaScheduledStep(
    int StepIndex,
    PatinaIrNode Node,
    string NodeKey,
    IReadOnlyList<PatinaStepInput> Inputs,
    IReadOnlyList<PatinaStepOutput> Outputs);

public sealed record PatinaOutputBinding(
    string OutputName,
    PatinaNodeRef SourceRef,
    PatinaFieldType FieldType,
    int? SlotIndex,
    Format? DxgiFormat,
    PatinaConstantValue? FoldedConstant);

public sealed class PatinaPlan
{
    internal PatinaPlan(
        int resolution,
        uint seed,
        bool wrap,
        string tile,
        PatinaNormalConvention normalConvention,
        IReadOnlyList<PatinaScheduledStep> steps,
        IReadOnlyList<PatinaSlotDesc> slots,
        IReadOnlyDictionary<PatinaNodeRef, PatinaConstantValue> foldedConstants,
        IReadOnlyDictionary<string, PatinaOutputBinding> outputs,
        IReadOnlyDictionary<string, string> nodeKeys,
        IReadOnlyList<string> prunedNodeIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>> dependentsByNode)
    {
        Resolution = resolution;
        Seed = seed;
        Wrap = wrap;
        Tile = tile;
        NormalConvention = normalConvention;
        Steps = steps;
        Slots = slots;
        FoldedConstants = foldedConstants;
        Outputs = outputs;
        NodeKeys = nodeKeys;
        PrunedNodeIds = prunedNodeIds;
        DependentsByNode = dependentsByNode;
    }

    public int Resolution { get; }
    public uint Seed { get; }
    public bool Wrap { get; }
    public string Tile { get; }
    public PatinaNormalConvention NormalConvention { get; }
    public IReadOnlyList<PatinaScheduledStep> Steps { get; }
    public IReadOnlyList<PatinaSlotDesc> Slots { get; }
    public IReadOnlyDictionary<PatinaNodeRef, PatinaConstantValue> FoldedConstants { get; }
    public IReadOnlyDictionary<string, PatinaOutputBinding> Outputs { get; }
    public IReadOnlyDictionary<string, string> NodeKeys { get; }
    public IReadOnlyList<string> PrunedNodeIds { get; }
    internal IReadOnlyDictionary<string, IReadOnlyList<string>> DependentsByNode { get; }
}

public static class PatinaGraphPlanner
{
    public const int MinResolution = 64;
    public const int MaxResolution = 2048;

    public static Format ToDxgiFormat(PatinaFieldType fieldType) => fieldType switch
    {
        PatinaFieldType.Gray => Format.R32_Float,
        PatinaFieldType.Color => Format.R32G32B32A32_Float,
        PatinaFieldType.Vec2 => Format.R32G32_Float,
        PatinaFieldType.Vec3 => Format.R32G32B32A32_Float,
        PatinaFieldType.Id => Format.R32_UInt,
        _ => throw new ArgumentOutOfRangeException(nameof(fieldType), fieldType, "Unknown PatinaFieldType."),
    };

    public static bool IsValidResolution(int resolution) =>
        resolution >= MinResolution &&
        resolution <= MaxResolution &&
        (resolution & (resolution - 1)) == 0;

    public static PatinaPlan Plan(
        PatinaGraph graph,
        int resolution,
        IReadOnlyDictionary<string, float>? scalarOverrides = null,
        IReadOnlyDictionary<string, Vector3>? colorOverrides = null,
        IReadOnlyDictionary<string, uint>? seedOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (!IsValidResolution(resolution))
        {
            throw new ArgumentOutOfRangeException(
                nameof(resolution),
                resolution,
                $"Resolution must be a power of two in [{MinResolution}, {MaxResolution}].");
        }

        var effectiveNodes = ApplyOverrides(graph, scalarOverrides, colorOverrides, seedOverrides);
        PatinaMaterialEvaluator.ValidateGraphSupported(graph, effectiveNodes, checkOwnWgslHash: true);
        return BuildPlanFromEffectiveNodes(graph, resolution, effectiveNodes);
    }

    public static PatinaPlan BuildPlan(
        PatinaGraph graph,
        int resolution,
        IReadOnlyDictionary<string, float>? scalarOverrides = null,
        IReadOnlyDictionary<string, Vector3>? colorOverrides = null,
        IReadOnlyDictionary<string, uint>? seedOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (!IsValidResolution(resolution))
        {
            throw new ArgumentOutOfRangeException(
                nameof(resolution),
                resolution,
                $"Resolution must be a power of two in [{MinResolution}, {MaxResolution}].");
        }

        var effectiveNodes = ApplyOverrides(graph, scalarOverrides, colorOverrides, seedOverrides);
        return BuildPlanFromEffectiveNodes(graph, resolution, effectiveNodes);
    }

    private static PatinaPlan BuildPlanFromEffectiveNodes(
        PatinaGraph graph,
        int resolution,
        IReadOnlyList<PatinaIrNode> effectiveNodes)
    {
        var effectiveDoc = graph.ExpandedDocument with { Nodes = effectiveNodes };

        // 1. Dead-node elimination: backward reachability from graph.Outputs.
        var byId = effectiveNodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var liveIds = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        foreach (var outRef in effectiveDoc.Outputs.Values)
        {
            if (liveIds.Add(outRef.NodeId))
            {
                stack.Push(outRef.NodeId);
            }
        }

        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!byId.TryGetValue(id, out var node))
            {
                continue;
            }
            foreach (var inRef in node.Inputs.Values)
            {
                if (liveIds.Add(inRef.NodeId))
                {
                    stack.Push(inRef.NodeId);
                }
            }
        }

        var prunedNodeIds = new List<string>();
        var liveNodes = new List<PatinaIrNode>(liveIds.Count);
        foreach (var node in effectiveNodes)
        {
            if (liveIds.Contains(node.Id))
            {
                liveNodes.Add(node);
            }
            else
            {
                prunedNodeIds.Add(node.Id);
            }
        }

        // 2. Compute Merkle NodeKeys for all live nodes (at this resolution + overrides).
        var liveDoc = effectiveDoc with { Nodes = liveNodes };
        var nodeKeys = PatinaGraph.ComputeNodeKeys(liveDoc, resolution);

        // Build reverse adjacency for dirty propagation.
        var dependents = new Dictionary<string, List<string>>(liveNodes.Count, StringComparer.Ordinal);
        foreach (var node in liveNodes)
        {
            dependents[node.Id] = [];
        }
        foreach (var node in liveNodes)
        {
            foreach (var inRef in node.Inputs.Values)
            {
                if (dependents.TryGetValue(inRef.NodeId, out var list) && !list.Contains(node.Id))
                {
                    list.Add(node.Id);
                }
            }
        }
        var roDependents = dependents.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<string>)kv.Value,
            StringComparer.Ordinal);

        // 3. Constant folding/hoisting (const_gray, const_color, and pure constant-only math).
        var foldedConstants = new Dictionary<PatinaNodeRef, PatinaConstantValue>();
        var scheduledNodes = new List<PatinaIrNode>(liveNodes.Count);

        foreach (var node in liveNodes)
        {
            if (TryFoldNode(node, graph, foldedConstants, out var foldedValue))
            {
                foldedConstants[new PatinaNodeRef(node.Id, "out")] = foldedValue;
            }
            else
            {
                scheduledNodes.Add(node);
            }
        }

        // 4. Liveness-interval transient slot assignment keyed by DXGI_FORMAT (zero SRV+UAV aliasing).
        var lastUseByRef = new Dictionary<PatinaNodeRef, int>();
        for (var i = 0; i < scheduledNodes.Count; i++)
        {
            foreach (var inRef in scheduledNodes[i].Inputs.Values)
            {
                if (!foldedConstants.ContainsKey(inRef))
                {
                    lastUseByRef[inRef] = i;
                }
            }
        }

        foreach (var outRef in effectiveDoc.Outputs.Values)
        {
            if (!foldedConstants.ContainsKey(outRef))
            {
                lastUseByRef[outRef] = int.MaxValue;
            }
        }

        var slots = new List<PatinaSlotDesc>();
        var freeByFormat = new Dictionary<Format, SortedSet<int>>();
        var activeRefToSlot = new Dictionary<PatinaNodeRef, int>();
        var scheduledSteps = new List<PatinaScheduledStep>(scheduledNodes.Count);

        int RentSlot(PatinaFieldType fieldType)
        {
            var fmt = ToDxgiFormat(fieldType);
            if (freeByFormat.TryGetValue(fmt, out var freeSet) && freeSet.Count > 0)
            {
                var idx = freeSet.Min;
                freeSet.Remove(idx);
                return idx;
            }

            var newIndex = slots.Count;
            slots.Add(new PatinaSlotDesc(newIndex, fieldType, fmt));
            return newIndex;
        }

        void ReturnSlot(int slotIndex)
        {
            var fmt = slots[slotIndex].DxgiFormat;
            if (!freeByFormat.TryGetValue(fmt, out var freeSet))
            {
                freeSet = [];
                freeByFormat[fmt] = freeSet;
            }
            freeSet.Add(slotIndex);
        }

        for (var stepIdx = 0; stepIdx < scheduledNodes.Count; stepIdx++)
        {
            var node = scheduledNodes[stepIdx];
            var decl = PatinaNodeCatalog.GetDecl(node.Type, graph.OwnNodes);

            // Capture inputs first (do NOT release dead inputs yet!).
            var stepInputs = new List<PatinaStepInput>(node.Inputs.Count);
            var inputSlotSet = new HashSet<int>();
            var inputsToRelease = new List<(PatinaNodeRef Ref, int Slot)>();

            foreach (var (portName, inRef) in node.Inputs)
            {
                var fieldType = graph.GetOutputType(inRef);
                if (foldedConstants.TryGetValue(inRef, out var constVal))
                {
                    stepInputs.Add(new PatinaStepInput(portName, inRef, fieldType, null, constVal));
                }
                else
                {
                    if (!activeRefToSlot.TryGetValue(inRef, out var inSlot))
                    {
                        throw new InvalidOperationException(
                            $"Internal planner error at step {stepIdx} ('{node.Id}'): input '{inRef}' has no active slot.");
                    }
                    inputSlotSet.Add(inSlot);
                    stepInputs.Add(new PatinaStepInput(portName, inRef, fieldType, inSlot, null));

                    if (lastUseByRef.TryGetValue(inRef, out var lu) && lu == stepIdx)
                    {
                        inputsToRelease.Add((inRef, inSlot));
                    }
                }
            }

            // Allocate distinct output slots BEFORE freeing any inputs -> zero SRV+UAV aliasing guaranteed.
            var stepOutputs = new List<PatinaStepOutput>(decl.Outputs.Count);
            var unusedOutputsToRelease = new List<int>();
            foreach (var portName in decl.Outputs.Keys)
            {
                var outRef = new PatinaNodeRef(node.Id, portName);
                var fieldType = graph.GetOutputType(outRef);
                var outSlot = RentSlot(fieldType);
                if (inputSlotSet.Contains(outSlot))
                {
                    throw new InvalidOperationException(
                        $"Internal planner error: output slot {outSlot} aliased input slot at step {stepIdx} ('{node.Id}').");
                }

                var fmt = ToDxgiFormat(fieldType);
                stepOutputs.Add(new PatinaStepOutput(portName, outRef, fieldType, outSlot, fmt));

                if (lastUseByRef.ContainsKey(outRef))
                {
                    activeRefToSlot[outRef] = outSlot;
                }
                else
                {
                    unusedOutputsToRelease.Add(outSlot);
                }
            }

            // Now release inputs whose last use was this step, plus any dead outputs of this step.
            foreach (var (inRef, inSlot) in inputsToRelease)
            {
                activeRefToSlot.Remove(inRef);
                ReturnSlot(inSlot);
            }
            foreach (var deadOutSlot in unusedOutputsToRelease)
            {
                ReturnSlot(deadOutSlot);
            }

            scheduledSteps.Add(new PatinaScheduledStep(
                stepIdx,
                node,
                nodeKeys[node.Id],
                stepInputs,
                stepOutputs));
        }

        // 5. Bind final graph outputs.
        var outputBindings = new Dictionary<string, PatinaOutputBinding>(StringComparer.Ordinal);
        foreach (var (outName, outRef) in effectiveDoc.Outputs)
        {
            var fieldType = graph.GetOutputType(outRef);
            if (foldedConstants.TryGetValue(outRef, out var constVal))
            {
                outputBindings[outName] = new PatinaOutputBinding(
                    outName, outRef, fieldType, null, null, constVal);
            }
            else
            {
                var slotIdx = activeRefToSlot[outRef];
                outputBindings[outName] = new PatinaOutputBinding(
                    outName, outRef, fieldType, slotIdx, ToDxgiFormat(fieldType), null);
            }
        }

        return new PatinaPlan(
            resolution,
            effectiveDoc.Seed,
            effectiveDoc.Wrap,
            effectiveDoc.Tile,
            graph.NormalConvention,
            scheduledSteps,
            slots,
            foldedConstants,
            outputBindings,
            nodeKeys,
            prunedNodeIds,
            roDependents);
    }

    public static IReadOnlySet<string> ComputeDirtyNodes(PatinaPlan previous, PatinaPlan next)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(next);

        var dirty = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();

        foreach (var (nodeId, nextKey) in next.NodeKeys)
        {
            if (!previous.NodeKeys.TryGetValue(nodeId, out var prevKey) ||
                !string.Equals(prevKey, nextKey, StringComparison.Ordinal))
            {
                if (dirty.Add(nodeId))
                {
                    queue.Enqueue(nodeId);
                }
            }
        }

        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!next.DependentsByNode.TryGetValue(id, out var deps))
            {
                continue;
            }
            foreach (var depId in deps)
            {
                if (dirty.Add(depId))
                {
                    queue.Enqueue(depId);
                }
            }
        }

        return dirty;
    }

    private static IReadOnlyList<PatinaIrNode> ApplyOverrides(
        PatinaGraph graph,
        IReadOnlyDictionary<string, float>? scalarOverrides,
        IReadOnlyDictionary<string, Vector3>? colorOverrides,
        IReadOnlyDictionary<string, uint>? seedOverrides)
    {
        var hasScalar = scalarOverrides is not null && scalarOverrides.Count > 0;
        var hasColor = colorOverrides is not null && colorOverrides.Count > 0;
        var hasSeed = seedOverrides is not null && seedOverrides.Count > 0;
        if (!hasScalar && !hasColor && !hasSeed)
        {
            return graph.Nodes;
        }

        var available = graph.ResolvedBindings.Count > 0
            ? string.Join(", ", graph.ResolvedBindings.Keys.OrderBy(k => k, StringComparer.Ordinal))
            : "<none>";

        var patchesByNode = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);

        if (hasScalar)
        {
            foreach (var (name, val) in scalarOverrides!)
            {
                if (colorOverrides is not null && colorOverrides.ContainsKey(name))
                {
                    throw new ArgumentException($"Override '{name}' cannot be supplied in both scalarOverrides and colorOverrides.");
                }
                if (seedOverrides is not null && seedOverrides.ContainsKey(name))
                {
                    throw new ArgumentException($"Override '{name}' cannot be supplied in both scalarOverrides and seedOverrides.");
                }
                if (!float.IsFinite(val))
                {
                    throw new ArgumentOutOfRangeException(nameof(scalarOverrides), val, $"Scalar override '{name}' must be finite.");
                }
                if (!graph.ResolvedBindings.TryGetValue(name, out var resolved))
                {
                    throw new KeyNotFoundException(
                        $"Unknown scalar override '{name}'. Available bound parameters: {available}.");
                }
                if (resolved.ParamType == "Seed")
                {
                    throw new ArgumentException(
                        $"Binding '{name}' targets Seed parameter '{resolved.ParamName}', which must use seedOverrides / SetSeed(paramName, uint) instead of float scalarOverrides.");
                }
                if (resolved.ParamType is not ("Float" or "Length" or "Int"))
                {
                    throw new ArgumentException(
                        $"Binding '{name}' targets parameter '{resolved.ParamName}' of type '{resolved.ParamType}', which cannot take a scalar float override.");
                }

                if (resolved.Binding.Min.HasValue && val < resolved.Binding.Min.Value)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(scalarOverrides),
                        val,
                        $"Scalar override '{name}' = {val} is below binding Min ({resolved.Binding.Min.Value}).");
                }
                if (resolved.Binding.Max.HasValue && val > resolved.Binding.Max.Value)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(scalarOverrides),
                        val,
                        $"Scalar override '{name}' = {val} is above binding Max ({resolved.Binding.Max.Value}).");
                }

                var nodeDecl = PatinaNodeCatalog.GetDecl(
                    graph.Nodes.First(n => n.Id == resolved.NodeId).Type,
                    graph.OwnNodes);
                var pDecl = nodeDecl.ParamsByName[resolved.ParamName];

                object boxed;
                if (resolved.ParamType == "Int")
                {
                    var roundedDouble = Math.Round((double)val);
                    if ((pDecl.Min.HasValue && roundedDouble < pDecl.Min.Value) ||
                        (pDecl.Max.HasValue && roundedDouble > pDecl.Max.Value))
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(scalarOverrides),
                            val,
                            $"Override '{name}' = {roundedDouble} is outside parameter '{pDecl.Name}' range [{pDecl.Min}, {pDecl.Max}].");
                    }
                    if (roundedDouble < int.MinValue || roundedDouble > int.MaxValue)
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(scalarOverrides),
                            val,
                            $"Override '{name}' = {roundedDouble} overflows 32-bit integer range.");
                    }
                    boxed = (long)roundedDouble;
                }
                else
                {
                    double dv = val;
                    if ((pDecl.Min.HasValue && dv < pDecl.Min.Value) ||
                        (pDecl.Max.HasValue && dv > pDecl.Max.Value))
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(scalarOverrides),
                            val,
                            $"Override '{name}' = {dv} is outside parameter '{pDecl.Name}' range [{pDecl.Min}, {pDecl.Max}].");
                    }
                    boxed = (double)val;
                }

                if (!patchesByNode.TryGetValue(resolved.NodeId, out var nodePatch))
                {
                    nodePatch = new Dictionary<string, object?>(StringComparer.Ordinal);
                    patchesByNode[resolved.NodeId] = nodePatch;
                }
                nodePatch[resolved.ParamName] = boxed;
            }
        }

        if (hasColor)
        {
            foreach (var (name, vec) in colorOverrides!)
            {
                if (!float.IsFinite(vec.X) || !float.IsFinite(vec.Y) || !float.IsFinite(vec.Z))
                {
                    throw new ArgumentOutOfRangeException(nameof(colorOverrides), vec, $"Color override '{name}' components must be finite.");
                }
                if (!graph.ResolvedBindings.TryGetValue(name, out var resolved))
                {
                    throw new KeyNotFoundException(
                        $"Unknown color override '{name}'. Available bound parameters: {available}.");
                }
                if (resolved.ParamType is not ("ColorParam" or "Vec3Param"))
                {
                    throw new ArgumentException(
                        $"Binding '{name}' targets parameter '{resolved.ParamName}' of type '{resolved.ParamType}', which cannot take a Vector3 color override.");
                }

                var nodeDecl = PatinaNodeCatalog.GetDecl(
                    graph.Nodes.First(n => n.Id == resolved.NodeId).Type,
                    graph.OwnNodes);
                var pDecl = nodeDecl.ParamsByName[resolved.ParamName];

                void CheckComponent(string axis, float c)
                {
                    if (resolved.Binding.Min.HasValue && c < resolved.Binding.Min.Value)
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(colorOverrides),
                            vec,
                            $"Color override '{name}.{axis}' = {c} is below binding Min ({resolved.Binding.Min.Value}).");
                    }
                    if (resolved.Binding.Max.HasValue && c > resolved.Binding.Max.Value)
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(colorOverrides),
                            vec,
                            $"Color override '{name}.{axis}' = {c} is above binding Max ({resolved.Binding.Max.Value}).");
                    }
                    if ((pDecl.Min.HasValue && c < pDecl.Min.Value) ||
                        (pDecl.Max.HasValue && c > pDecl.Max.Value))
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(colorOverrides),
                            vec,
                            $"Color override '{name}.{axis}' = {c} is outside parameter '{pDecl.Name}' range [{pDecl.Min}, {pDecl.Max}].");
                    }
                }

                CheckComponent("X", vec.X);
                CheckComponent("Y", vec.Y);
                CheckComponent("Z", vec.Z);

                if (!patchesByNode.TryGetValue(resolved.NodeId, out var nodePatch))
                {
                    nodePatch = new Dictionary<string, object?>(StringComparer.Ordinal);
                    patchesByNode[resolved.NodeId] = nodePatch;
                }
                nodePatch[resolved.ParamName] = new List<object?> { (double)vec.X, (double)vec.Y, (double)vec.Z };
            }
        }

        if (hasSeed)
        {
            foreach (var (name, seedVal) in seedOverrides!)
            {
                if (colorOverrides is not null && colorOverrides.ContainsKey(name))
                {
                    throw new ArgumentException($"Override '{name}' cannot be supplied in both seedOverrides and colorOverrides.");
                }
                if (!graph.ResolvedBindings.TryGetValue(name, out var resolved))
                {
                    throw new KeyNotFoundException(
                        $"Unknown seed override '{name}'. Available bound parameters: {available}.");
                }
                if (resolved.ParamType != "Seed")
                {
                    throw new ArgumentException(
                        $"Binding '{name}' targets parameter '{resolved.ParamName}' of type '{resolved.ParamType}', which cannot take a uint seed override.");
                }

                double dSeed = seedVal;
                if (resolved.Binding.Min.HasValue && dSeed < resolved.Binding.Min.Value)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(seedOverrides),
                        seedVal,
                        $"Seed override '{name}' = {seedVal} is below binding Min ({resolved.Binding.Min.Value}).");
                }
                if (resolved.Binding.Max.HasValue && dSeed > resolved.Binding.Max.Value)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(seedOverrides),
                        seedVal,
                        $"Seed override '{name}' = {seedVal} is above binding Max ({resolved.Binding.Max.Value}).");
                }

                var nodeDecl = PatinaNodeCatalog.GetDecl(
                    graph.Nodes.First(n => n.Id == resolved.NodeId).Type,
                    graph.OwnNodes);
                var pDecl = nodeDecl.ParamsByName[resolved.ParamName];
                if ((pDecl.Min.HasValue && dSeed < pDecl.Min.Value) ||
                    (pDecl.Max.HasValue && dSeed > pDecl.Max.Value))
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(seedOverrides),
                        seedVal,
                        $"Override '{name}' = {seedVal} is outside parameter '{pDecl.Name}' range [{pDecl.Min}, {pDecl.Max}].");
                }

                if (!patchesByNode.TryGetValue(resolved.NodeId, out var nodePatch))
                {
                    nodePatch = new Dictionary<string, object?>(StringComparer.Ordinal);
                    patchesByNode[resolved.NodeId] = nodePatch;
                }
                nodePatch[resolved.ParamName] = (long)seedVal;
            }
        }

        var result = new List<PatinaIrNode>(graph.Nodes.Count);
        foreach (var node in graph.Nodes)
        {
            if (patchesByNode.TryGetValue(node.Id, out var patch))
            {
                var merged = new Dictionary<string, object?>(node.Params, StringComparer.Ordinal);
                foreach (var (k, v) in patch)
                {
                    merged[k] = v;
                }
                result.Add(node with { Params = merged });
            }
            else
            {
                result.Add(node);
            }
        }

        return result;
    }

    private static bool TryFoldNode(
        PatinaIrNode node,
        PatinaGraph graph,
        Dictionary<PatinaNodeRef, PatinaConstantValue> folded,
        out PatinaConstantValue value)
    {
        value = default;

        if (node.Type == "const_gray")
        {
            var v = PatinaGraph.AsFiniteFloat(
                node.Params.GetValueOrDefault("value", 0.0d),
                node.Id,
                node.Type,
                "value");
            value = PatinaConstantValue.FromGray(v);
            return true;
        }

        if (node.Type == "const_color")
        {
            var arr = (IReadOnlyList<object?>)node.Params["value"]!;
            var r = PatinaGraph.AsFiniteFloat(arr[0], node.Id, node.Type, "value[0]");
            var g = PatinaGraph.AsFiniteFloat(arr[1], node.Id, node.Type, "value[1]");
            var b = PatinaGraph.AsFiniteFloat(arr[2], node.Id, node.Type, "value[2]");
            value = PatinaConstantValue.FromColor(new Vector3(r, g, b));
            return true;
        }

        if (node.Type is "add" or "sub" or "mul" or "div" or "min" or "max" or "neg" or "abs" or "clamp")
        {
            foreach (var inRef in node.Inputs.Values)
            {
                if (!folded.ContainsKey(inRef))
                {
                    return false;
                }
            }

            var outType = graph.GetOutputType(new PatinaNodeRef(node.Id, "out"));
            Vector4 Widen(PatinaConstantValue cv)
            {
                if (cv.FieldType == PatinaFieldType.Gray && outType != PatinaFieldType.Gray)
                {
                    return outType == PatinaFieldType.Vec2
                        ? new Vector4(cv.Scalar, cv.Scalar, 0.0f, 0.0f)
                        : new Vector4(cv.Scalar, cv.Scalar, cv.Scalar, 1.0f);
                }
                return cv.Value;
            }

            if (node.Type is "neg" or "abs" or "clamp")
            {
                var key = node.Inputs.ContainsKey("a") ? "a" : "x";
                var v = Widen(folded[node.Inputs[key]]);
                var res = node.Type switch
                {
                    "neg" => -v,
                    "abs" => Vector4.Abs(v),
                    "clamp" => Vector4.Min(
                        Vector4.Max(
                            v,
                            new Vector4((float)PatinaGraph.AsFiniteDouble(node.Params.GetValueOrDefault("lo", 0.0d), node.Id, node.Type, "lo"))),
                        new Vector4((float)PatinaGraph.AsFiniteDouble(node.Params.GetValueOrDefault("hi", 1.0d), node.Id, node.Type, "hi"))),
                    _ => v,
                };
                if (!float.IsFinite(res.X) || !float.IsFinite(res.Y) || !float.IsFinite(res.Z) || !float.IsFinite(res.W))
                {
                    throw new PatinaIrException(
                        $"Node '{node.Id}' (type '{node.Type}'): constant-folded arithmetic produced a non-finite value.");
                }
                value = new PatinaConstantValue(outType, NormalizeVector(outType, res));
                return true;
            }

            var a = Widen(folded[node.Inputs["a"]]);
            var b = Widen(folded[node.Inputs["b"]]);
            var bin = node.Type switch
            {
                "add" => a + b,
                "sub" => a - b,
                "mul" => a * b,
                "div" => new Vector4(
                    a.X / SafeDiv(b.X),
                    a.Y / SafeDiv(b.Y),
                    a.Z / SafeDiv(b.Z),
                    a.W / SafeDiv(b.W)),
                "min" => Vector4.Min(a, b),
                "max" => Vector4.Max(a, b),
                _ => a,
            };

            if (!float.IsFinite(bin.X) || !float.IsFinite(bin.Y) || !float.IsFinite(bin.Z) || !float.IsFinite(bin.W))
            {
                throw new PatinaIrException(
                    $"Node '{node.Id}' (type '{node.Type}'): constant-folded arithmetic produced a non-finite value.");
            }
            value = new PatinaConstantValue(outType, NormalizeVector(outType, bin));
            return true;
        }

        return false;
    }

    private static float SafeDiv(float b)
    {
        if (MathF.Abs(b) < 1e-6f)
        {
            return b < 0.0f ? -1e-6f : 1e-6f;
        }
        return b;
    }

    private static Vector4 NormalizeVector(PatinaFieldType t, Vector4 v) => t switch
    {
        PatinaFieldType.Gray => new Vector4(v.X, 0.0f, 0.0f, 1.0f),
        PatinaFieldType.Vec2 => new Vector4(v.X, v.Y, 0.0f, 0.0f),
        PatinaFieldType.Color => new Vector4(v.X, v.Y, v.Z, 1.0f),
        PatinaFieldType.Vec3 => new Vector4(v.X, v.Y, v.Z, 0.0f),
        _ => v,
    };
}
