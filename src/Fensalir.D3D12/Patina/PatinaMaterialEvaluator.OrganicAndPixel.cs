using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12.Patina;

public sealed unsafe partial class PatinaMaterialEvaluator
{
    internal const string OwnClayTilesType = "own_clay_tiles_93b1117cbfc8";
    internal const string OwnClayTilesSha256 = "93b1117cbfc8d4fce757feb17a1108f4fb25765d1a3badebe937a2f245e3e619";
    internal const string OwnSlateLauzesType = "own_slate_lauzes_0915be00325e";
    internal const string OwnSlateLauzesSha256 = "0915be00325e7a3d2d79f030ebe2633e075ff9f443f2f104ccfbeb1226b6796d";

    private const int MaxPlantsLayoutCacheEntries = 64;

    private readonly Dictionary<string, (int Cells, int First, int Start)> plantsLayoutCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> plantsLayoutCacheLru = new();
    private readonly Dictionary<string, LinkedListNode<string>> plantsLayoutCacheNodes = new(StringComparer.Ordinal);

    private void TouchPlantsLayoutKey(string key)
    {
        if (plantsLayoutCacheNodes.TryGetValue(key, out var node))
        {
            if (node != plantsLayoutCacheLru.Last)
            {
                plantsLayoutCacheLru.Remove(node);
                plantsLayoutCacheLru.AddLast(node);
            }
            return;
        }

        plantsLayoutCacheNodes[key] = plantsLayoutCacheLru.AddLast(key);
    }

    private void StorePlantsLayout(string key, (int Cells, int First, int Start) layout)
    {
        while (plantsLayoutCache.Count >= MaxPlantsLayoutCacheEntries && plantsLayoutCacheLru.First is { } oldest)
        {
            plantsLayoutCacheLru.RemoveFirst();
            plantsLayoutCacheNodes.Remove(oldest.Value);
            plantsLayoutCache.Remove(oldest.Value);
        }

        plantsLayoutCache[key] = layout;
        TouchPlantsLayoutKey(key);
    }

    private ID3D12PipelineState? rocksPso;
    private ID3D12PipelineState? coloniesCentresPso;
    private ID3D12PipelineState? coloniesFieldPso;
    private ID3D12PipelineState? coloniesPatchEdgePso;
    private ID3D12PipelineState? plantsPso;
    private ID3D12PipelineState? ownClayTilesPso;
    private ID3D12PipelineState? ownSlateLauzesPso;

    partial void RegisterOrganicAndPixelHandlers(DxcShaderCompiler compiler, string dir)
    {
        rocksPso = CreatePso(compiler, dir, "PatinaRocks.cs.hlsl", "main", "Patina.Rocks");
        coloniesCentresPso = CreatePso(compiler, dir, "PatinaColonies.cs.hlsl", "Centres", "Patina.ColoniesCentres");
        coloniesFieldPso = CreatePso(compiler, dir, "PatinaColonies.cs.hlsl", "Field", "Patina.ColoniesField");
        coloniesPatchEdgePso = CreatePso(compiler, dir, "PatinaColonies.cs.hlsl", "PatchEdge", "Patina.ColoniesPatchEdge");
        plantsPso = CreatePso(compiler, dir, "PatinaPlants.cs.hlsl", "main", "Patina.Plants");
        ownClayTilesPso = CreatePso(compiler, dir, "PatinaOwnClayTiles.cs.hlsl", "main", "Patina.OwnClayTiles");
        ownSlateLauzesPso = CreatePso(compiler, dir, "PatinaOwnSlateLauzes.cs.hlsl", "main", "Patina.OwnSlateLauzes");

        stepHandlers["rocks"] = DispatchRocks;
        stepHandlers["colonies"] = DispatchColonies;
        stepHandlers["plants"] = DispatchPlants;
        stepHandlers[OwnClayTilesType] = DispatchOwnClayTiles;
        stepHandlers[OwnSlateLauzesType] = DispatchOwnSlateLauzes;
    }

    private void DispatchRocks(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var hasDensity = inputs.TryGetValue("density", out var inDensity);
        if (hasDensity) TransitionForRead(cmd, inDensity);

        var sizeFrac = GetFloat(node, "size", 0.06f);
        var smallestFrac = GetFloat(node, "smallest", 0.004f);
        var large = GetFloat(node, "large", 0.1f);
        var amount = GetFloat(node, "amount", 0.95f);
        var patchy = GetFloat(node, "patchy", 0.7f);
        var chunky = GetFloat(node, "chunky", 0.45f);
        var rough = GetFloat(node, "rough", 0.5f);
        var rounding = GetFloat(node, "rounding", 0.0f);
        var seed = GetSeed(node, "seed", 0u);

        var rocksSeed = PatinaOrganicMath.HashSeed(plan.Seed, seed);
        var layerCount = PatinaOrganicMath.RocksLayerCount(sizeFrac, smallestFrac);
        var cacheKey = plan.NodeKeys[node.Id] + ":rocks";
        var tableSrv = GetOrUploadLargeTable<Vector4>(cmd, slice, instance, cacheKey, () =>
        {
            var layers = PatinaOrganicMath.RocksPlace(rocksSeed, sizeFrac, smallestFrac, large, amount, patchy);
            return PatinaOrganicMath.RocksBuildTable(layers);
        });

        var outHeight = outputs["height"];
        var outId = outputs["id"];
        var outFace = outputs["face"];
        var outGround = outputs["ground"];
        var outLarge = outputs["large"];
        var outUv = outputs["uv"];

        TransitionForWrite(cmd, outHeight.Resource);
        TransitionForWrite(cmd, outId.Resource);
        TransitionForWrite(cmd, outFace.Resource);
        TransitionForWrite(cmd, outGround.Resource);
        TransitionForWrite(cmd, outLarge.Resource);
        TransitionForWrite(cmd, outUv.Resource);

        var p = new PatinaRocksParamsGpu
        {
            SizeTexels = sizeFrac * res,
            SmallestTexels = smallestFrac * res,
            Chunky = chunky,
            Rough = rough,
            Rounding = rounding,
            Seed = seed,
            Layers = (uint)layerCount,
            HasDensity = hasDensity ? 1u : 0u,
            HasConstDensity = hasDensity && inDensity.IsConst ? 1u : 0u,
            ConstDensity = hasDensity && inDensity.IsConst ? inDensity.ConstValue.Scalar : 0.0f,
        };

        DispatchCompute(
            cmd, slice, rocksPso!, res, res, plan.Seed, plan.Wrap, p,
            tableSrv: tableSrv,
            input0: hasDensity && !inDensity.IsConst ? inDensity.Srv.Index : BindlessSrv.InvalidIndex,
            output0: outHeight.Uav.Index,
            output1: outId.Uav.Index,
            output2: outFace.Uav.Index,
            output3: outGround.Uav.Index,
            output4: outLarge.Uav.Index,
            output5: outUv.Uav.Index);
    }

    private void DispatchColonies(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        ValidateColoniesSupported(node);

        var formStr = GetString(node, "form", "patch");

        uint form = formStr switch
        {
            "patch" => 0u,
            "rosette" => 1u,
            _ => throw new PatinaIrException($"Node '{node.Id}' (type '{node.Type}'): invalid form '{formStr}'."),
        };

        var textureStr = GetString(node, "texture", "granular");
        uint textureMode = textureStr switch
        {
            "granular" => 0u,
            "cracked" => 1u,
            "smooth" => 2u,
            "tufted" => 3u,
            _ => throw new PatinaIrException($"Node '{node.Id}' (type '{node.Type}'): invalid texture '{textureStr}'."),
        };

        var dirStr = GetString(node, "direction", "x");
        uint axis = dirStr switch
        {
            "x" => 0u,
            "y" => 1u,
            _ => throw new PatinaIrException($"Node '{node.Id}' (type '{node.Type}'): invalid direction '{dirStr}'."),
        };

        var res = plan.Resolution;
        var hasDensity = inputs.TryGetValue("density", out var inDensity);
        if (hasDensity) TransitionForRead(cmd, inDensity);

        var sizeTexels = GetFloat(node, "size", 0.05f) * res;
        var levels = GetInt(node, "levels", 3);
        var amount = GetFloat(node, "amount", 0.35f);
        var lobes = GetFloat(node, "lobes", 0.5f);
        var edge = GetFloat(node, "edge", 0.6f);
        var follow = GetFloat(node, "follow", 0.5f);
        var rimWidthTexels = GetFloat(node, "rim_width", 0.004f) * res;
        var grainTexels = GetFloat(node, "grain", 0.016f) * res;
        var seed = GetSeed(node, "seed", 0u);
        var stretch = GetInt(node, "stretch", 1);
        var feather = GetFloat(node, "feather", 0.0f);
        var rough = GetFloat(node, "rough", 0.5f);

        var (keep, t0) = PatinaOrganicMath.ColoniesAmountTerms(amount);
        var size = sizeTexels / res;
        var n0 = PatinaOrganicMath.ColoniesBaseCells(sizeTexels, res);
        var nb = PatinaOrganicMath.ColoniesNoiseCells(sizeTexels, res);
        var ng = PatinaOrganicMath.ColoniesGrainCells(grainTexels, res);
        var seedHash = PatinaOrganicMath.HashSeed(plan.Seed, seed);

        PooledTex? centresTex = null;
        PooledTex? fieldTex = null;
        PooledTex? fieldSTex = null;

        try
        {
            fieldTex = texturePool.Acquire(Format.R32_Float, res, res);
            fieldSTex = texturePool.Acquire(Format.R32_Float, res, res);
            if (hasDensity)
            {
                var (cw, ch) = PatinaOrganicMath.ColoniesCentreRows(n0, levels, stretch, (int)axis);
                centresTex = texturePool.Acquire(Format.R32G32B32A32_Float, cw, ch);
                TransitionForWrite(cmd, centresTex.Resource);

                var centreTable = PatinaOrganicMath.ColoniesCentreTable();
                var centreTableSrv = slice.WriteStructuredTable<float>(centreTable);

                var cp = new PatinaColoniesCentresParamsGpu
                {
                    N0 = n0,
                    Levels = levels,
                    SeedHash = seedHash,
                    Size = size,
                    Keep = keep,
                    Spread = 1.0f - t0,
                    Follow = follow,
                    Div = stretch,
                    Axis = axis,
                    Reach = 1.0f,
                    HasConstDensity = inDensity.IsConst ? 1u : 0u,
                    ConstDensity = inDensity.IsConst ? inDensity.ConstValue.Scalar : 0.0f,
                };

                DispatchCompute(
                    cmd, slice, coloniesCentresPso!, cw, ch, plan.Seed, plan.Wrap, cp,
                    tableSrv: centreTableSrv,
                    input0: inDensity.IsConst ? BindlessSrv.InvalidIndex : inDensity.Srv.Index,
                    output0: centresTex.Uav.Index);

                centresTex.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            }

            var outMask = outputs["mask"];
            var outInterior = outputs["interior"];
            var outRim = outputs["rim"];
            var outHeight = outputs["height"];
            var outId = outputs["id"];
            var outRandom = outputs["random"];
            var outRadial = outputs["radial"];

            TransitionForWrite(cmd, fieldTex.Resource);
            TransitionForWrite(cmd, fieldSTex.Resource);
            TransitionForWrite(cmd, outId.Resource);
            TransitionForWrite(cmd, outRandom.Resource);
            TransitionForWrite(cmd, outInterior.Resource);
            TransitionForWrite(cmd, outRadial.Resource);

            var fp = new PatinaColoniesFieldParamsGpu
            {
                N0 = n0,
                Nb = nb,
                Ng = ng,
                Levels = levels,
                Keep = keep,
                T0 = t0,
                Size = size,
                Lobes = lobes,
                Edge = edge,
                Follow = follow,
                Texture = textureMode,
                SeedHash = seedHash,
                HasDensity = hasDensity ? 1u : 0u,
                Div = stretch,
                Axis = axis,
                Form = form,
                Split = 0u,
                Reach = 1.0f,
                Rough = rough,
                HasConstDensity = hasDensity && inDensity.IsConst ? 1u : 0u,
                ConstDensity = hasDensity && inDensity.IsConst ? inDensity.ConstValue.Scalar : 0.0f,
            };

            DispatchCompute(
                cmd, slice, coloniesFieldPso!, res, res, plan.Seed, plan.Wrap, fp,
                input0: hasDensity && !inDensity.IsConst ? inDensity.Srv.Index : BindlessSrv.InvalidIndex,
                input1: centresTex is not null ? centresTex.Srv.Index : BindlessSrv.InvalidIndex,
                output0: fieldTex.Uav.Index,
                output1: fieldSTex.Uav.Index,
                output2: outId.Uav.Index,
                output3: outRandom.Uav.Index,
                output4: outInterior.Uav.Index,
                output5: outRadial.Uav.Index);

            fieldTex.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            fieldSTex.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            outInterior.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            outRadial.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);

            TransitionForWrite(cmd, outMask.Resource);
            TransitionForWrite(cmd, outRim.Resource);
            TransitionForWrite(cmd, outHeight.Resource);

            var ep = new PatinaPatchEdgeParamsGpu
            {
                RimTexels = rimWidthTexels,
                HasInterior = 1u,
                Feather = feather,
            };

            DispatchCompute(
                cmd, slice, coloniesPatchEdgePso!, res, res, plan.Seed, plan.Wrap, ep,
                input0: fieldTex.Srv.Index,
                input1: fieldSTex.Srv.Index,
                input2: outInterior.Srv.Index,
                input3: outRadial.Srv.Index,
                output0: outMask.Uav.Index,
                output1: outRim.Uav.Index,
                output2: outHeight.Uav.Index);
        }
        finally
        {
            ReleaseIfNonNull(fieldSTex);
            ReleaseIfNonNull(fieldTex);
            ReleaseIfNonNull(centresTex);
        }
    }

    private void DispatchPlants(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var hasDensity = inputs.TryGetValue("density", out var inDensity);
        if (hasDensity) TransitionForRead(cmd, inDensity);

        var habit = GetString(node, "habit", "grass");
        var count = GetInt(node, "count", 60);
        var sizeFrac = GetFloat(node, "size", 0.05f);
        var (scaleLo, scaleHi) = GetFloatVec2(node, "scale", 0.4f, 1.0f);
        var leafFrac = GetFloat(node, "leaf", 0.004f);
        var fullness = GetFloat(node, "fullness", 0.5f);
        var upright = GetFloat(node, "upright", 0.35f);
        var dead = GetFloat(node, "dead", 0.3f);
        var leaves = GetFloat(node, "leaves", 1.0f);
        var lean = GetFloat(node, "lean", 0.0f);
        var angle = GetFloat(node, "angle", 270.0f);
        var seed = GetSeed(node, "seed", 0u);

        var plantsSeed = PatinaOrganicMath.HashSeed(plan.Seed, seed);
        var cacheKey = plan.NodeKeys[node.Id] + ":plants";
        (int Cells, int First, int Start) layout;
        BindlessSrv tableSrv;
        if (instance.LargeTableCache.ContainsKey(cacheKey) && plantsLayoutCache.TryGetValue(cacheKey, out layout))
        {
            TouchPlantsLayoutKey(cacheKey);
            tableSrv = GetOrUploadLargeTable<Vector4>(cmd, slice, instance, cacheKey, () => throw new InvalidOperationException("Unreachable on LargeTableCache hit."));
        }
        else
        {
            var (parts, _) = PatinaOrganicMath.PlantsGrow(
                plantsSeed, habit, count, sizeFrac, scaleLo, scaleHi, leafFrac, fullness, upright, leaves, dead, angle, lean);
            var built = PatinaOrganicMath.PlantsBuildTable(parts, leafFrac, 1.0 / res);
            layout = (built.Cells, built.First, built.Start);
            StorePlantsLayout(cacheKey, layout);
            tableSrv = GetOrUploadLargeTable<Vector4>(cmd, slice, instance, cacheKey, () => built.Table);
        }

        var outHeight = outputs["height"];
        var outLeaf = outputs["leaf"];
        var outStem = outputs["stem"];
        var outId = outputs["id"];
        var outPlant = outputs["plant"];
        var outUv = outputs["uv"];
        var outTip = outputs["tip"];
        var outDry = outputs["dry"];

        TransitionForWrite(cmd, outHeight.Resource);
        TransitionForWrite(cmd, outLeaf.Resource);
        TransitionForWrite(cmd, outStem.Resource);
        TransitionForWrite(cmd, outId.Resource);
        TransitionForWrite(cmd, outPlant.Resource);
        TransitionForWrite(cmd, outUv.Resource);
        TransitionForWrite(cmd, outTip.Resource);
        TransitionForWrite(cmd, outDry.Resource);

        var p = new PatinaPlantsParamsGpu
        {
            Cells = (uint)layout.Cells,
            List = (uint)layout.First,
            Parts = (uint)layout.Start,
            HasDensity = hasDensity ? 1u : 0u,
            Unit = leafFrac / sizeFrac,
            HasConstDensity = hasDensity && inDensity.IsConst ? 1u : 0u,
            ConstDensity = hasDensity && inDensity.IsConst ? inDensity.ConstValue.Scalar : 0.0f,
        };

        DispatchCompute(
            cmd, slice, plantsPso!, res, res, plan.Seed, plan.Wrap, p,
            tableSrv: tableSrv,
            input0: hasDensity && !inDensity.IsConst ? inDensity.Srv.Index : BindlessSrv.InvalidIndex,
            output0: outHeight.Uav.Index,
            output1: outLeaf.Uav.Index,
            output2: outStem.Uav.Index,
            output3: outId.Uav.Index,
            output4: outPlant.Uav.Index,
            output5: outUv.Uav.Index,
            output6: outTip.Uav.Index,
            output7: outDry.Uav.Index);
    }

    private void DispatchOwnClayTiles(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        ValidateOwnWgslHash(instance.Graph, node, OwnClayTilesSha256);
        var numbers = GetOwnNumbers(node, 4);
        var tableSrv = slice.WriteStructuredTable<float>(numbers);

        var outHeight = outputs["height"];
        var outId = outputs["id"];
        var outLap = outputs["lap"];
        var outFlute = outputs["flute"];
        var outSeam = outputs["seam"];
        var outTone = outputs["tone"];

        TransitionForWrite(cmd, outHeight.Resource);
        TransitionForWrite(cmd, outId.Resource);
        TransitionForWrite(cmd, outLap.Resource);
        TransitionForWrite(cmd, outFlute.Resource);
        TransitionForWrite(cmd, outSeam.Resource);
        TransitionForWrite(cmd, outTone.Resource);

        var p = new PatinaOwnParamsGpu { Seed = GetSeed(node, "seed", 0u) };
        DispatchCompute(
            cmd, slice, ownClayTilesPso!, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            tableSrv: tableSrv,
            output0: outHeight.Uav.Index,
            output1: outId.Uav.Index,
            output2: outLap.Uav.Index,
            output3: outFlute.Uav.Index,
            output4: outSeam.Uav.Index,
            output5: outTone.Uav.Index);
    }

    private void DispatchOwnSlateLauzes(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        ValidateOwnWgslHash(instance.Graph, node, OwnSlateLauzesSha256);
        var numbers = GetOwnNumbers(node, 4);
        var tableSrv = slice.WriteStructuredTable<float>(numbers);

        var outHeight = outputs["height"];
        var outId = outputs["id"];
        var outLap = outputs["lap"];
        var outEdge = outputs["edge"];
        var outCleavage = outputs["cleavage"];
        var outTone = outputs["tone"];

        TransitionForWrite(cmd, outHeight.Resource);
        TransitionForWrite(cmd, outId.Resource);
        TransitionForWrite(cmd, outLap.Resource);
        TransitionForWrite(cmd, outEdge.Resource);
        TransitionForWrite(cmd, outCleavage.Resource);
        TransitionForWrite(cmd, outTone.Resource);

        var p = new PatinaOwnParamsGpu { Seed = GetSeed(node, "seed", 0u) };
        DispatchCompute(
            cmd, slice, ownSlateLauzesPso!, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            tableSrv: tableSrv,
            output0: outHeight.Uav.Index,
            output1: outId.Uav.Index,
            output2: outLap.Uav.Index,
            output3: outEdge.Uav.Index,
            output4: outCleavage.Uav.Index,
            output5: outTone.Uav.Index);
    }

    internal static void ValidateColoniesSupported(PatinaIrNode node)
    {
        var cover = GetFloat(node, "cover", 0.0f);
        var porosity = GetFloat(node, "porosity", 0.0f);
        var formStr = GetString(node, "form", "patch");
        if (cover > 0.0f || porosity > 0.0f || string.Equals(formStr, "cushion", StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"Node '{node.Id}' (type '{node.Type}'): colonies split_mode (cover > 0, porosity > 0, or form == 'cushion') is not supported yet.");
        }
    }

    internal static void ValidateOwnWgslHash(PatinaGraph graph, PatinaIrNode node, string expectedSha256)
    {
        if (!graph.OwnNodes.TryGetValue(node.Type, out var ownDef) ||
            !string.Equals(ownDef.WgslSha256, expectedSha256, StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"Node '{node.Id}' (type '{node.Type}'): pre-ported HLSL kernel expects WGSL SHA-256 '{expectedSha256}', got '{ownDef?.WgslSha256 ?? "<missing>"}'.");
        }
    }

    private static (float X, float Y) GetFloatVec2(PatinaIrNode node, string name, float defX, float defY)
    {
        if (!node.Params.TryGetValue(name, out var val) || val is not IReadOnlyList<object?> arr || arr.Count != 2)
        {
            return (defX, defY);
        }
        return (
            (float)PatinaGraph.AsFiniteDouble(arr[0], node.Id, node.Type, $"{name}[0]"),
            (float)PatinaGraph.AsFiniteDouble(arr[1], node.Id, node.Type, $"{name}[1]"));
    }

    internal static float[] GetOwnNumbers(PatinaIrNode node, int expectedLength = 4)
    {
        if (!node.Params.TryGetValue("numbers", out var val) ||
            val is not IReadOnlyList<object?> arr ||
            arr.Count != expectedLength)
        {
            throw new PatinaIrException(
                $"Node '{node.Id}' (type '{node.Type}'): 'numbers' must be a float array of length {expectedLength}.");
        }
        var result = new float[arr.Count];
        for (var i = 0; i < arr.Count; i++)
        {
            result[i] = (float)PatinaGraph.AsFiniteDouble(arr[i], node.Id, node.Type, $"numbers[{i}]");
        }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaRocksParamsGpu
    {
        public float SizeTexels;
        public float SmallestTexels;
        public float Chunky;
        public float Rough;
        public float Rounding;
        public uint Seed;
        public uint Layers;
        public uint HasDensity;
        public uint HasConstDensity;
        public float ConstDensity;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaColoniesCentresParamsGpu
    {
        public int N0;
        public int Levels;
        public uint SeedHash;
        public float Size;
        public float Keep;
        public float Spread;
        public float Follow;
        public int Div;
        public uint Axis;
        public float Reach;
        public uint HasConstDensity;
        public float ConstDensity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaColoniesFieldParamsGpu
    {
        public int N0;
        public int Nb;
        public int Ng;
        public int Levels;
        public float Keep;
        public float T0;
        public float Size;
        public float Lobes;
        public float Edge;
        public float Follow;
        public uint Texture;
        public uint SeedHash;
        public uint HasDensity;
        public int Div;
        public uint Axis;
        public uint Form;
        public uint Split;
        public float Reach;
        public float Rough;
        public uint HasConstDensity;
        public float ConstDensity;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaPatchEdgeParamsGpu
    {
        public float RimTexels;
        public uint HasInterior;
        public float Feather;
        public uint Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaPlantsParamsGpu
    {
        public uint Cells;
        public uint List;
        public uint Parts;
        public uint HasDensity;
        public float Unit;
        public uint HasConstDensity;
        public float ConstDensity;
        public uint Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaOwnParamsGpu
    {
        public uint Seed;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }
}

internal static class PatinaOrganicMath
{
    public const int RocksSides = 7;
    public const int RocksTops = 5;
    public const int PlantsCols = 24;
    public const int PlantsLimit = 400_000;
    public const int MaxPlantsCellRefs = 8_000_000;
    public const int PlantsBatch = 64;
    public const int PlantsJoints = 32;

    // -----------------------------------------------------------------------
    // Bit-exact RNG matching patina/tex/reference/rng.py
    // -----------------------------------------------------------------------

    public static uint Lowbias32(uint v)
    {
        unchecked
        {
            uint x = v;
            x ^= x >> 16;
            x *= 0x7FEB352Du;
            x ^= x >> 15;
            x *= 0x846CA68Bu;
            x ^= x >> 16;
            return x;
        }
    }

    public static uint HashSeed(uint seed, uint nodeSeed) =>
        Lowbias32(seed ^ Lowbias32(unchecked(nodeSeed + 0x9E3779B9u)));

    public static uint Hash2(uint s, uint x, uint y) =>
        Lowbias32(Lowbias32(s ^ x) ^ unchecked(y * 0x85EBCA6Bu));

    public static uint Hash3(uint s, uint x, uint y, uint z) =>
        Lowbias32(Hash2(s, x, y) ^ unchecked(z * 0xC2B2AE35u));

    public static float U01(uint h) => (h >> 8) * (1.0f / 16777216.0f);

    // -----------------------------------------------------------------------
    // Fractal noise helpers matching patina/tex/reference/fractal.py
    // -----------------------------------------------------------------------

    private static float FadeQuintic(float t) =>
        t * t * t * (t * (t * 6.0f - 15.0f) + 10.0f);

    private static float FractalSmooth(float lo, float hi, float x)
    {
        float t = Math.Clamp((x - lo) / (hi - lo), 0.0f, 1.0f);
        return t * t * (3.0f - 2.0f * t);
    }

    private static long FloorDiv(long a, long b)
    {
        long q = a / b;
        long r = a - b * q;
        return (r != 0 && ((r < 0) != (b < 0))) ? q - 1 : q;
    }

    private static int WrapMod(long a, int n)
    {
        int r = (int)(a % n);
        return r < 0 ? r + n : r;
    }

    private static (float Ox, float Oy) LatticeOffset(uint s)
    {
        uint so = HashSeed(s, 0x0FF5E7u);
        return (U01(Hash2(so, 0u, 0u)), U01(Hash2(so, 1u, 0u)));
    }

    private static (uint Kx, uint Ky) TiltedKey(long i, long j, int fk, int k)
    {
        long d = 5L * fk;
        long i2;
        long j2;
        if ((k & 1) == 0)
        {
            long a = FloorDiv(2 * i - j, d);
            long b = FloorDiv(i + 2 * j, d);
            i2 = i - a * 2 * fk - b * fk;
            j2 = j + a * fk - b * 2 * fk;
        }
        else
        {
            long a = FloorDiv(2 * i + j, d);
            long b = FloorDiv(2 * j - i, d);
            i2 = i - a * 2 * fk + b * fk;
            j2 = j - a * fk - b * 2 * fk;
        }
        return (unchecked((uint)i2), unchecked((uint)j2));
    }

    private static float PerlinTilted(uint s, float A, float B, int fk, int k)
    {
        float iaF = MathF.Floor(A);
        float ibF = MathF.Floor(B);
        float fx = A - iaF;
        float fy = B - ibF;
        long ia = (long)iaF;
        long ib = (long)ibF;

        float Corner(long ci, long cj, float dx, float dy)
        {
            var (kx, ky) = TiltedKey(ci, cj, fk, k);
            float a = U01(Hash2(s, kx, ky)) * 6.2831853f;
            return MathF.Cos(a) * dx + MathF.Sin(a) * dy;
        }

        float n00 = Corner(ia, ib, fx, fy);
        float n10 = Corner(ia + 1, ib, fx - 1.0f, fy);
        float n01 = Corner(ia, ib + 1, fx, fy - 1.0f);
        float n11 = Corner(ia + 1, ib + 1, fx - 1.0f, fy - 1.0f);
        float sx = FadeQuintic(fx);
        float sy = FadeQuintic(fy);
        float top = n00 + (n10 - n00) * sx;
        float bot = n01 + (n11 - n01) * sx;
        return top + (bot - top) * sy;
    }

    private static float PerlinRegular(uint s, float x, float y, int n)
    {
        float ixF = MathF.Floor(x);
        float iyF = MathF.Floor(y);
        float fx = x - ixF;
        float fy = y - iyF;
        int x0 = WrapMod((long)ixF, n);
        int y0 = WrapMod((long)iyF, n);
        int x1 = (x0 + 1) % n;
        int y1 = (y0 + 1) % n;

        float Corner(int cx, int cy, float dx, float dy)
        {
            float a = U01(Hash2(s, (uint)cx, (uint)cy)) * 6.2831853f;
            return MathF.Cos(a) * dx + MathF.Sin(a) * dy;
        }

        float n00 = Corner(x0, y0, fx, fy);
        float n10 = Corner(x1, y0, fx - 1.0f, fy);
        float n01 = Corner(x0, y1, fx, fy - 1.0f);
        float n11 = Corner(x1, y1, fx - 1.0f, fy - 1.0f);
        float tx = FadeQuintic(fx);
        float ty = FadeQuintic(fy);
        float top = n00 + (n10 - n00) * tx;
        float bot = n01 + (n11 - n01) * tx;
        return top + (bot - top) * ty;
    }

    private static float FractalOctave(uint s, float u, float v, int n, int o)
    {
        if (n < 2)
        {
            float sh = 0.5f * (o + 1) * 0.618f;
            return PerlinRegular(s, u * n + sh, v * n + sh, n);
        }
        int fk = Math.Max((int)Math.Floor(n / 2.236068 + 0.5), 1);
        var (ox, oy) = LatticeOffset(s);
        float U = u * fk;
        float V = v * fk;
        float f = fk;
        float A;
        float B;
        if ((o & 1) == 0)
        {
            A = (2.0f * U + V) + ox;
            B = ((2.0f * V - U) + f) + oy;
        }
        else
        {
            A = ((2.0f * U - V) + f) + ox;
            B = (U + 2.0f * V) + oy;
        }
        return PerlinTilted(s, A, B, fk, o);
    }

    private static float FractalNoise(uint key, float u, float v, int f, float W, int octaves, float gain)
    {
        float acc = 0.0f;
        float amp = 1.0f;
        float total = 0.0f;
        for (int o = 0; o < octaves; o++)
        {
            int n = f << o;
            float w = Math.Clamp(2.0f - n / W * 2.0f, 0.0f, 1.0f);
            if (w > 0.0f)
            {
                uint k = HashSeed(key, (uint)o);
                acc += amp * w * FractalOctave(k, u, v, n, o);
            }
            total += amp;
            amp *= gain;
        }
        return acc / total;
    }

    // -----------------------------------------------------------------------
    // rocks: place() + _rests() + build_table() matching patina/tex/reference/rocks.py
    // -----------------------------------------------------------------------

    public sealed class RockLayer
    {
        public required int N { get; init; }
        public required double Rk { get; init; }
        public required double[] X { get; init; }
        public required double[] Y { get; init; }
        public required double[] Cos { get; init; }
        public required double[] Sin { get; init; }
        public required double[] El { get; init; }
        public required double[] R { get; init; }
        public required double[] Heap { get; init; }
        public required double[] Up { get; init; }
        public required double[] Lx { get; init; }
        public required double[] Ly { get; init; }
    }

    private static double Ellipse(double c, double s, double el, double dx, double dy)
    {
        double d = Math.Sqrt(dx * dx + dy * dy) + 1e-9;
        double a = (dx * c + dy * s) / d;
        double b = (-dx * s + dy * c) / d;
        return 1.0 / Math.Sqrt(a * a / el + b * b * el + 1e-9);
    }

    public static int RocksLayerCount(double sizeRaw, double smallestRaw)
    {
        const double step = 0.8;
        const int more = 2;
        double size = Math.Round(sizeRaw, 7, MidpointRounding.ToEven);
        double smallest = Math.Min(Math.Round(smallestRaw, 7, MidpointRounding.ToEven), size);
        int last = (int)Math.Floor(Math.Log(Math.Max(size / smallest, 1.0)) / -Math.Log(step) + 1e-3);
        return last + 1 + more * 2;
    }

    public static List<RockLayer> RocksPlace(
        uint seed,
        double sizeRaw,
        double smallestRaw,
        double largeRaw,
        double amountRaw,
        double patchyRaw)
    {
        const double step = 0.8;
        const double cell = 1.75;
        const int more = 2;

        double size = Math.Round(sizeRaw, 7, MidpointRounding.ToEven);
        double smallest = Math.Min(Math.Round(smallestRaw, 7, MidpointRounding.ToEven), size);
        double large = Math.Round(largeRaw, 6, MidpointRounding.ToEven);
        double amount = Math.Round(amountRaw, 6, MidpointRounding.ToEven);
        double patchy = Math.Round(patchyRaw, 6, MidpointRounding.ToEven);

        double span = Math.Max(Math.Log(size / smallest), 1e-6);
        int last = (int)Math.Floor(Math.Log(Math.Max(size / smallest, 1.0)) / -Math.Log(step) + 1e-3);

        var sizes = new List<double>(last + 1 + more * 2);
        for (int i = 0; i <= last; i++)
        {
            sizes.Add(size * Math.Pow(step, i));
        }
        int prevIdx = Math.Max(last - 1, 0);
        for (int r = 0; r < more; r++)
        {
            sizes.Add(size * Math.Pow(step, prevIdx));
            sizes.Add(size * Math.Pow(step, last));
        }

        uint seed901 = HashSeed(seed, 901u);
        var layers = new List<RockLayer>(sizes.Count);

        for (int k = 0; k < sizes.Count; k++)
        {
            double rk = sizes[k];
            int n = Math.Max(3 * (int)(1.0 / (3.0 * cell * rk)), 3);
            int nn = n * n;
            uint ks = HashSeed(seed, (uint)(10 + k));

            var x = new double[nn];
            var y = new double[nn];
            var cosA = new double[nn];
            var sinA = new double[nn];
            var el = new double[nn];
            var r = new double[nn];
            var heap = new double[nn];
            var up = new double[nn];
            var lx = new double[nn];
            var ly = new double[nn];

            double small = Math.Log(size / rk) / span;
            double smallScale = Math.Clamp(large + (1.0 - large) * 1.35 * Math.Pow(small, 1.2), 0.0, 1.0);
            double bareCap = Math.Clamp(2.4 - 3.0 * small, 0.0, 1.0);

            var candidates = new List<(int Iy, int Ix, int Idx, double Fit)>();
            for (int iy = 0; iy < n; iy++)
            {
                for (int ix = 0; ix < n; ix++)
                {
                    int idx = iy * n + ix;
                    uint h = Hash2(ks, (uint)ix, (uint)iy);
                    double px = (ix + U01(Hash2(h, 0u, 0u))) / (double)n;
                    double py = (iy + U01(Hash2(h, 1u, 0u))) / (double)n;
                    x[idx] = px;
                    y[idx] = py;

                    double ang = 2.0 * Math.PI * U01(Hash2(h, 4u, 0u));
                    cosA[idx] = Math.Cos(ang);
                    sinA[idx] = Math.Sin(ang);
                    double u5 = U01(Hash2(h, 5u, 0u));
                    el[idx] = 1.0 + 1.3 * u5 * u5;

                    float thin = FractalNoise(seed901, (float)px, (float)py, 4, 4096.0f, 4, 0.55f);
                    double bare = FractalSmooth(-0.04f, 0.12f, thin) * patchy * bareCap;
                    heap[idx] = FractalSmooth(-0.02f, 0.14f, -thin) * patchy;

                    bool want = U01(Hash2(h, 2u, 0u)) < amount * smallScale * (1.0 - bare);
                    if (want)
                    {
                        double fit = rk * (step + (1.0 - step) * U01(Hash2(h, 3u, 0u)));
                        candidates.Add((iy, ix, idx, fit));
                    }
                }
            }

            var layer = new RockLayer
            {
                N = n,
                Rk = rk,
                X = x,
                Y = y,
                Cos = cosA,
                Sin = sinA,
                El = el,
                R = r,
                Heap = heap,
                Up = up,
                Lx = lx,
                Ly = ly,
            };

            double low = 0.55 * rk;

            void Against(RockLayer M, List<(int Iy, int Ix, int Idx, double Fit)> list)
            {
                double ratio = rk / M.Rk;
                double baseTuck = 0.7 * (1.0 - 0.75 * ratio);
                double solid = 0.45 + 0.55 * FractalSmooth(0.12f, 0.5f, (float)ratio);
                int m = M.N;

                for (int ci = 0; ci < list.Count; ci++)
                {
                    var item = list[ci];
                    int idx = item.Idx;
                    double Xv = x[idx];
                    double Yv = y[idx];
                    double cv = cosA[idx];
                    double sv = sinA[idx];
                    double ev = el[idx];
                    double tuck = baseTuck + Math.Max(0.55 - baseTuck, 0.0) * heap[idx];
                    double oneMinusTuck = 1.0 - tuck;
                    double fit = item.Fit;

                    int cy = (int)Math.Floor(Yv * m);
                    int cx = (int)Math.Floor(Xv * m);
                    for (int gy = -2; gy <= 2; gy++)
                    {
                        for (int gx = -2; gx <= 2; gx++)
                        {
                            if (Math.Abs(gx) + Math.Abs(gy) == 4)
                            {
                                continue;
                            }
                            int qy = WrapMod(cy + gy, m);
                            int qx = WrapMod(cx + gx, m);
                            int qIdx = qy * m + qx;
                            double mr = M.R[qIdx];
                            if (mr <= 0.0)
                            {
                                continue;
                            }
                            double dx = M.X[qIdx] - Xv;
                            double dy = M.Y[qIdx] - Yv;
                            dx -= Math.Round(dx, MidpointRounding.ToEven);
                            dy -= Math.Round(dy, MidpointRounding.ToEven);
                            double d = Math.Sqrt(dx * dx + dy * dy) - solid * mr * Ellipse(M.Cos[qIdx], M.Sin[qIdx], M.El[qIdx], dx, dy);
                            double cand = d / oneMinusTuck / Ellipse(cv, sv, ev, dx, dy);
                            if (cand < fit)
                            {
                                fit = cand;
                            }
                        }
                    }

                    list[ci] = (item.Iy, item.Ix, idx, fit);
                }
            }

            foreach (var M in layers)
            {
                Against(M, candidates);
                candidates.RemoveAll(c => c.Fit <= low);
            }

            for (int col = 0; col < 9; col++)
            {
                int my = col / 3;
                int mx = col % 3;
                var sub = new List<(int Iy, int Ix, int Idx, double Fit)>();
                foreach (var c in candidates)
                {
                    if ((c.Iy % 3) == my && (c.Ix % 3) == mx)
                    {
                        sub.Add(c);
                    }
                }
                if (sub.Count > 0)
                {
                    Against(layer, sub);
                    foreach (var c in sub)
                    {
                        if (c.Fit > low)
                        {
                            r[c.Idx] = c.Fit;
                        }
                    }
                }
            }

            layers.Add(layer);
            foreach (var M in layers)
            {
                if (rk > 0.25 * M.Rk)
                {
                    RocksRests(layer, M, size);
                }
            }
        }

        return layers;
    }

    private static void RocksRests(RockLayer L, RockLayer M, double size)
    {
        const double tall = -0.38;
        int n = L.N;
        int m = M.N;
        var below = (double[])M.Up.Clone();

        for (int iy = 0; iy < n; iy++)
        {
            for (int ix = 0; ix < n; ix++)
            {
                int idx = iy * n + ix;
                double lr = L.R[idx];
                if (lr <= 0.0)
                {
                    continue;
                }
                double Xv = L.X[idx];
                double Yv = L.Y[idx];
                double cv = L.Cos[idx];
                double sv = L.Sin[idx];
                double ev = L.El[idx];
                double upBest = L.Up[idx];
                double lxBest = L.Lx[idx];
                double lyBest = L.Ly[idx];

                int cy = (int)Math.Floor(Yv * m);
                int cx = (int)Math.Floor(Xv * m);
                for (int gy = -2; gy <= 2; gy++)
                {
                    for (int gx = -2; gx <= 2; gx++)
                    {
                        int qy = WrapMod(cy + gy, m);
                        int qx = WrapMod(cx + gx, m);
                        int qIdx = qy * m + qx;
                        double mr = M.R[qIdx];
                        if (!(mr > lr))
                        {
                            continue;
                        }
                        double dx = Xv - M.X[qIdx];
                        double dy = Yv - M.Y[qIdx];
                        dx -= Math.Round(dx, MidpointRounding.ToEven);
                        dy -= Math.Round(dy, MidpointRounding.ToEven);
                        double d = Math.Sqrt(dx * dx + dy * dy) + 1e-9;
                        double over = (mr * Ellipse(M.Cos[qIdx], M.Sin[qIdx], M.El[qIdx], dx, dy)
                                     + lr * Ellipse(cv, sv, ev, dx, dy) - d) / lr;
                        double on = Math.Clamp((over - 0.22) / 0.35, 0.0, 1.0)
                                  * Math.Clamp((lr / mr - 0.25) / 0.2, 0.0, 1.0);
                        double h = on * (below[qIdx] + 0.36 * mr * Math.Pow(mr / size, tall));
                        if (h > upBest)
                        {
                            upBest = h;
                            lxBest = on * dx / d;
                            lyBest = on * dy / d;
                        }
                    }
                }

                L.Up[idx] = upBest;
                L.Lx[idx] = lxBest;
                L.Ly[idx] = lyBest;
            }
        }
    }

    public static Vector4[] RocksBuildTable(IReadOnlyList<RockLayer> layers)
    {
        int totalCells = 0;
        for (int k = 0; k < layers.Count; k++)
        {
            totalCells += layers[k].N * layers[k].N;
        }

        var table = new Vector4[layers.Count + totalCells];
        int start = 0;
        for (int k = 0; k < layers.Count; k++)
        {
            var L = layers[k];
            table[k] = new Vector4(L.N, start, (float)L.Rk, start);
            int nn = L.N * L.N;
            for (int i = 0; i < nn; i++)
            {
                table[layers.Count + start + i] = new Vector4(
                    (float)L.R[i],
                    (float)L.Up[i],
                    (float)L.Lx[i],
                    (float)L.Ly[i]);
            }
            start += nn;
        }

        return table;
    }

    // -----------------------------------------------------------------------
    // colonies host math matching patina/tex/reference/colonies.py
    // -----------------------------------------------------------------------

    public static int ColoniesBaseCells(float sizeTexels, int width)
    {
        double s = (double)sizeTexels / width;
        return Math.Max(1, (int)Math.Floor(1.0 / (2.4 * s)));
    }

    public static (int Cx, int Cy) ColoniesLevelCells(int n0, int level, int div, int axis)
    {
        int nL = n0 << level;
        int shortSide = Math.Max(1, nL / div);
        return axis == 0 ? (shortSide, nL) : (nL, shortSide);
    }

    public static (int Width, int Height) ColoniesCentreRows(int n0, int levels, int div = 1, int axis = 0)
    {
        int maxW = 0;
        int sumH = 0;
        for (int l = 0; l < levels; l++)
        {
            var (cx, cy) = ColoniesLevelCells(n0, l, div, axis);
            if (cx > maxW) maxW = cx;
            sumH += cy;
        }
        return (maxW, sumH);
    }

    public static int ColoniesNoiseCells(float sizeTexels, int width)
    {
        float s = sizeTexels / width;
        return Math.Clamp((int)Math.Round(1.0 / s, MidpointRounding.ToEven), 1, 128);
    }

    public static int ColoniesGrainCells(float grainTexels, int width)
    {
        float g = grainTexels / width;
        return Math.Clamp((int)Math.Round(1.0 / g, MidpointRounding.ToEven), 2, 1024);
    }

    public static (float Keep, float T0) ColoniesAmountTerms(float amount)
    {
        float keep = MathF.Min(1.0f, 2.0f * amount);
        float t0 = 0.35f * (1.0f - 0.9f * MathF.Max(0.0f, 2.0f * amount - 1.0f));
        return (keep, t0);
    }

    public static float[] ColoniesCentreTable()
    {
        var table = new float[256 + 64 * 3];
        for (int k = 0; k < 256; k++)
        {
            table[k] = (float)(-Math.Log(1.0 - (k + 0.5) / 256.0));
        }

        double goldenAngle = Math.PI * (3.0 - Math.Sqrt(5.0));
        for (int k = 0; k < 64; k++)
        {
            double r = Math.Sqrt((k + 0.5) / 64.0);
            double a = k * goldenAngle;
            table[256 + 3 * k + 0] = (float)Math.Round(1024.0 * r * Math.Cos(a), MidpointRounding.ToEven);
            table[256 + 3 * k + 1] = (float)Math.Round(1024.0 * r * Math.Sin(a), MidpointRounding.ToEven);
            table[256 + 3 * k + 2] = (float)(1.0 - r);
        }
        return table;
    }

    // -----------------------------------------------------------------------
    // plants: grow() + build_table() matching patina/tex/reference/plants.py
    // -----------------------------------------------------------------------

    private sealed class Dice(uint seed)
    {
        private uint k;

        public uint NextStepSeed()
        {
            k++;
            return HashSeed(seed, k);
        }

        public static double Eval(uint stepSeed, uint i0) =>
            U01(Hash2(stepSeed, i0, 77u));

        public static double Eval2(uint stepSeed, uint i0, uint i1) =>
            U01(Hash2(Hash2(stepSeed, i0, 77u), i1, 77u));
    }

    private static double LieAngle(double a, double way, double lean)
    {
        if (lean <= 0.0)
        {
            return a;
        }
        double twoPi = 2.0 * Math.PI;
        double diff = a - way + Math.PI;
        double mod = diff - twoPi * Math.Floor(diff / twoPi);
        return way + (mod - Math.PI) * (1.0 - lean);
    }

    private static void SetPartRow(
        double[] dst, int rowIdx,
        double p0x, double p0y, double q1x, double q1y, double q2x, double q2y, double w, double kind,
        double z0, double z1, double z2, double roll, double fold, double plant, double tip0, double tip1,
        double dry0, double dry1)
    {
        int o = rowIdx * PlantsCols;
        dst[o + 0] = p0x;
        dst[o + 1] = p0y;
        dst[o + 2] = q1x;
        dst[o + 3] = q1y;
        dst[o + 4] = q2x;
        dst[o + 5] = q2y;
        dst[o + 6] = w;
        dst[o + 7] = kind;
        dst[o + 8] = z0;
        dst[o + 9] = z1;
        dst[o + 10] = z2;
        dst[o + 11] = roll;
        dst[o + 12] = fold;
        dst[o + 14] = plant;
        dst[o + 15] = tip0;
        dst[o + 19] = tip1;
        dst[o + 20] = dry0;
        dst[o + 21] = dry1;
    }

    private static List<double[]> GrowCreeperBatch(
        Dice u, uint[] plant, double[] rootX, double[] rootY, double[] reach,
        double size, double leaf, double fullness, double upright, double leaves, double dead,
        double way, double lean, int remainingBudget = PlantsLimit)
    {
        const double stemKind = 0.0;
        const double leafKind = 2.0;

        int n = (int)Math.Round(6.0 + 8.0 * fullness, MidpointRounding.ToEven);
        int batchLen = plant.Length;
        int candCount = batchLen * n;

        var whoList = new List<int>(candCount);
        var keyList = new List<long>(candCount);

        uint s1 = u.NextStepSeed();
        uint s2 = u.NextStepSeed();
        var uPlant2 = new double[batchLen];
        for (int p = 0; p < batchLen; p++)
        {
            uPlant2[p] = Dice.Eval(s2, plant[p]);
        }

        for (int p = 0; p < batchLen; p++)
        {
            double thresh = 0.35 + 0.65 * uPlant2[p];
            for (int jj = 0; jj < n; jj++)
            {
                long key = (long)plant[p] * 64L + jj;
                if (Dice.Eval(s1, unchecked((uint)key)) < thresh)
                {
                    whoList.Add(p);
                    keyList.Add(key);
                }
            }
        }

        int mCount = whoList.Count;
        var who = whoList.ToArray();
        var curKey = keyList.ToArray();

        uint s3 = u.NextStepSeed();
        uint s4 = u.NextStepSeed();
        uint s5 = u.NextStepSeed();
        uint s6 = u.NextStepSeed();
        uint s7 = u.NextStepSeed();

        var startX = new double[mCount];
        var startY = new double[mCount];
        var angle = new double[mCount];
        var length = new double[mCount];
        var tip0 = new double[mCount];
        var z0 = new double[mCount];

        for (int idx = 0; idx < mCount; idx++)
        {
            int w = who[idx];
            uint k32 = unchecked((uint)curKey[idx]);
            double side = 2.0 * Dice.Eval(s3, k32) - 1.0;
            double away = Math.PI * side * (0.30 + 0.70 * Math.Abs(side));
            angle[idx] = LieAngle(7.0 * Dice.Eval(s4, plant[w]) + away, way, lean);
            length[idx] = reach[w] * (0.18 + 0.82 * Dice.Eval(s5, k32)) * (0.30 + 0.70 * Math.Pow(0.5 + 0.5 * Math.Cos(away), 1.5));
            double radAng = 2.0 * Math.PI * Dice.Eval(s6, k32);
            double radDist = 1.3 * leaf * Math.Sqrt(Dice.Eval(s7, k32));
            startX[idx] = rootX[w] + Math.Cos(radAng) * radDist;
            startY[idx] = rootY[w] + Math.Sin(radAng) * radDist;
            tip0[idx] = 0.0;
            z0[idx] = 0.10 * leaf / size;
        }

        var chunks = new List<double[]>();
        int batchParts = 0;

        for (int level = 0; level < 3; level++)
        {
            int budget = remainingBudget - batchParts;
            if (budget <= 0)
            {
                break;
            }

            int sc = curKey.Length;
            if (sc == 0)
            {
                break;
            }

            var kArr = new int[sc];
            var step = new double[sc];
            int maxK = 0;
            int plannedStemParts = 0;
            int scBudget = 0;
            for (int s = 0; s < sc; s++)
            {
                if (plannedStemParts >= budget)
                {
                    break;
                }
                int kv = Math.Clamp((int)Math.Round(length[s] / (0.80 * leaf), MidpointRounding.ToEven), 2, PlantsJoints);
                int kvAllowed = Math.Min(kv, budget - plannedStemParts);
                kArr[s] = kvAllowed;
                step[s] = length[s] / kv;
                if (kvAllowed > maxK) maxK = kvAllowed;
                plannedStemParts += kvAllowed;
                scBudget++;
            }
            sc = scBudget;
            if (sc == 0)
            {
                break;
            }

            uint sTurn1 = u.NextStepSeed();
            uint sTurn2 = u.NextStepSeed();
            uint sLie = u.NextStepSeed();

            var a = new double[sc * maxK];
            var posX = new double[sc * (maxK + 1)];
            var posY = new double[sc * (maxK + 1)];
            var lie = new double[sc * (maxK + 1)];
            var age = new double[sc * (maxK + 1)];

            int stemPartCount = 0;
            for (int s = 0; s < sc; s++)
            {
                uint k32 = unchecked((uint)curKey[s]);
                double baseTurn = 0.30 * (Dice.Eval(sTurn1, k32) - 0.5);
                double curA = angle[s];
                double px = 0.0;
                double py = 0.0;
                int kv = kArr[s];
                stemPartCount += kv;

                for (int c = 0; c < kv; c++)
                {
                    double turn = baseTurn + 0.42 * (Dice.Eval2(sTurn2, k32, (uint)c) - 0.5);
                    curA += turn;
                    a[s * maxK + c] = curA;
                    px += Math.Cos(curA) * step[s];
                    py += Math.Sin(curA) * step[s];
                    posX[s * (maxK + 1) + c + 1] = px;
                    posY[s * (maxK + 1) + c + 1] = py;
                }

                for (int c = 0; c <= kv; c++)
                {
                    lie[s * (maxK + 1) + c] = z0[s] + leaf / size * (0.35 + 0.5 * upright) * Dice.Eval2(sLie, k32, (uint)c);
                    age[s * (maxK + 1) + c] = tip0[s] + (1.0 - tip0[s]) * c / kv;
                }
            }

            var stemChunk = new double[stemPartCount * PlantsCols];
            int row = 0;
            for (int s = 0; s < sc; s++)
            {
                int kv = kArr[s];
                double pVal = plant[who[s]];
                for (int i = 0; i < kv; i++)
                {
                    int rowBase = s * (maxK + 1);
                    int iPrev = Math.Max(i - 1, 0);
                    double a0x = i == 0 ? posX[rowBase] : 0.5 * (posX[rowBase + i] + posX[rowBase + iPrev]);
                    double a0y = i == 0 ? posY[rowBase] : 0.5 * (posY[rowBase + i] + posY[rowBase + iPrev]);
                    double a1x = posX[rowBase + i];
                    double a1y = posY[rowBase + i];
                    double a2x = (i == kv - 1) ? posX[rowBase + i + 1] : 0.5 * (posX[rowBase + i] + posX[rowBase + i + 1]);
                    double a2y = (i == kv - 1) ? posY[rowBase + i + 1] : 0.5 * (posY[rowBase + i] + posY[rowBase + i + 1]);
                    double ageI = age[rowBase + i];
                    double ageNext = age[rowBase + i + 1];
                    double thick = leaf * 0.085 * (1.25 - 0.8 * ageI) * (1.0 - 0.2 * level);
                    SetPartRow(
                        stemChunk, row++,
                        startX[s] + a0x, startY[s] + a0y,
                        a1x - a0x, a1y - a0y,
                        a2x - a0x, a2y - a0y,
                        thick, stemKind,
                        lie[rowBase + iPrev], lie[rowBase + i], lie[rowBase + i],
                        0.0, thick / size, pVal, ageI, ageNext,
                        (1.0 - ageI) * 0.6, (1.0 - ageNext) * 0.6);
                }
            }
            chunks.Add(stemChunk);
            batchParts += stemPartCount;

            int leafBudget = remainingBudget - batchParts;
            if (leafBudget <= 0)
            {
                break;
            }

            // Leaves at joints 1..k[s]
            uint sLeafKeep = u.NextStepSeed();
            var leafS = new List<int>();
            var leafI = new List<int>();
            var leafSide = new List<double>();
            var leafKk = new List<uint>();

            for (int s = 0; s < sc && leafS.Count < leafBudget; s++)
            {
                int kv = kArr[s];
                int rowBase = s * (maxK + 1);
                for (int i = 1; i <= kv && leafS.Count < leafBudget; i++)
                {
                    double ageI = age[rowBase + i];
                    double keepProb = leaves * Math.Clamp(0.55 + 3.0 * ageI, 0.0, 1.0);
                    for (int sideIdx = 0; sideIdx < 2 && leafS.Count < leafBudget; sideIdx++)
                    {
                        double side = sideIdx == 0 ? -1.0 : 1.0;
                        long kk = curKey[s] * 4096L + i * 2L + (side > 0.0 ? 1L : 0L);
                        uint kk32 = unchecked((uint)kk);
                        if (Dice.Eval(sLeafKeep, kk32) < keepProb)
                        {
                            leafS.Add(s);
                            leafI.Add(i);
                            leafSide.Add(side);
                            leafKk.Add(kk32);
                        }
                    }
                }
            }

            uint sOut = u.NextStepSeed();
            uint sLong = u.NextStepSeed();
            uint sBend = u.NextStepSeed();
            uint sUp = u.NextStepSeed();
            uint sSlope = u.NextStepSeed();
            uint sW = u.NextStepSeed();
            uint sRoll = u.NextStepSeed();
            uint sFold = u.NextStepSeed();
            uint sDry = u.NextStepSeed();

            int lc = leafS.Count;
            if (lc > 0)
            {
                var leafChunk = new double[lc * PlantsCols];
                double unit = leaf / size;
                for (int idx = 0; idx < lc; idx++)
                {
                    int s = leafS[idx];
                    int i = leafI[idx];
                    double side = leafSide[idx];
                    uint kk = leafKk[idx];
                    int rowBase = s * (maxK + 1);
                    double ageI = age[rowBase + i];
                    int aCol = Math.Min(i, kArr[s] - 1);
                    double outAng = a[s * maxK + aCol] + side * ((42.0 + 42.0 * Dice.Eval(sOut, kk)) * (Math.PI / 180.0));
                    double longLen = leaf * (0.62 + 0.38 * Dice.Eval(sLong, kk)) * (1.0 - 0.45 * Math.Pow(ageI, 4.0));
                    double bend = side * longLen * 0.16 * (Dice.Eval(sBend, kk) - 0.3);
                    double q2x = Math.Cos(outAng) * longLen;
                    double q2y = Math.Sin(outAng) * longLen;
                    double q1x = 0.5 * q2x + Math.Cos(outAng + Math.PI * 0.5) * bend;
                    double q1y = 0.5 * q2y + Math.Sin(outAng + Math.PI * 0.5) * bend;
                    double lieVal = lie[rowBase + i];
                    double up = lieVal + unit * (0.15 + 0.55 * Dice.Eval(sUp, kk));
                    double slope = (0.75 * upright + 0.55) * (Dice.Eval(sSlope, kk) - 0.35);
                    double wVal = longLen * (0.29 + 0.09 * Dice.Eval(sW, kk));
                    double rollVal = unit * 0.30 * (Dice.Eval(sRoll, kk) - 0.5);
                    double foldVal = unit * (0.14 * Dice.Eval(sFold, kk) - 0.03);
                    double dryVal = Dice.Eval(sDry, kk) < 0.8 * dead * (1.0 - ageI) ? 1.0 : 0.0;
                    SetPartRow(
                        leafChunk, idx,
                        startX[s] + posX[rowBase + i], startY[s] + posY[rowBase + i],
                        q1x, q1y, q2x, q2y, wVal, leafKind,
                        lieVal, up, up + unit * slope,
                        rollVal, foldVal, plant[who[s]], ageI, ageI, dryVal, dryVal);
                }
                chunks.Add(leafChunk);
                batchParts += lc;
            }

            int branchBudget = remainingBudget - batchParts;
            if (level == 2 || branchBudget <= 0)
            {
                break;
            }

            uint sGrown = u.NextStepSeed();
            double grownProb = (0.22 + 0.30 * fullness) * (1.0 - 0.35 * level);
            int maxBranches = Math.Max(1, branchBudget / 2);
            var nextS = new List<int>();
            var nextI = new List<int>();
            var nextKk = new List<long>();
            for (int s = 0; s < sc && nextS.Count < maxBranches; s++)
            {
                int kv = kArr[s];
                for (int i = 1; i < kv - 2 && nextS.Count < maxBranches; i++)
                {
                    long kk = curKey[s] * 4096L + i;
                    if (Dice.Eval(sGrown, unchecked((uint)kk)) < grownProb)
                    {
                        nextS.Add(s);
                        nextI.Add(i);
                        nextKk.Add(kk);
                    }
                }
            }

            if (nextS.Count == 0)
            {
                break;
            }

            uint sBranchSign = u.NextStepSeed();
            uint sBranchAng = u.NextStepSeed();
            uint sBranchLen = u.NextStepSeed();

            int nc = nextS.Count;
            var nStartX = new double[nc];
            var nStartY = new double[nc];
            var nAngle = new double[nc];
            var nLength = new double[nc];
            var nTip0 = new double[nc];
            var nZ0 = new double[nc];
            var nWho = new int[nc];
            var nKey = new long[nc];

            for (int idx = 0; idx < nc; idx++)
            {
                int s = nextS[idx];
                int i = nextI[idx];
                long kk = nextKk[idx];
                uint kk32 = unchecked((uint)kk);
                int rowBase = s * (maxK + 1);
                nStartX[idx] = startX[s] + posX[rowBase + i];
                nStartY[idx] = startY[s] + posY[rowBase + i];
                double sign = Dice.Eval(sBranchSign, kk32) < 0.5 ? -1.0 : 1.0;
                nAngle[idx] = a[s * maxK + i] + sign * ((28.0 + 30.0 * Dice.Eval(sBranchAng, kk32)) * (Math.PI / 180.0));
                nLength[idx] = (kArr[s] - i) * step[s] * (0.35 + 0.45 * Dice.Eval(sBranchLen, kk32));
                nTip0[idx] = age[rowBase + i];
                nZ0[idx] = lie[rowBase + i];
                nWho[idx] = who[s];
                nKey[idx] = kk % (1L << 31);
            }

            startX = nStartX;
            startY = nStartY;
            angle = nAngle;
            length = nLength;
            tip0 = nTip0;
            z0 = nZ0;
            who = nWho;
            curKey = nKey;
        }

        return chunks;
    }

    private static double[] GrowGrassBatch(
        Dice u, uint[] plant, double[] rootX, double[] rootY, double[] reach,
        double size, double leaf, double fullness, double upright, double leaves, double dead,
        double way, double lean, int remainingBudget = PlantsLimit)
    {
        if (remainingBudget <= 0)
        {
            return [];
        }

        const double bladeKind = 1.0;
        const double footKind = 3.0;

        int n = (int)Math.Round(24.0 + 140.0 * fullness, MidpointRounding.ToEven);
        int batchLen = plant.Length;

        uint sShare = u.NextStepSeed();
        uint sKeep = u.NextStepSeed();
        var share = new double[batchLen];
        var whoList = new List<int>(Math.Min(batchLen * n, remainingBudget));
        var jList = new List<int>(Math.Min(batchLen * n, remainingBudget));
        var keyList = new List<uint>(Math.Min(batchLen * n, remainingBudget));

        for (int p = 0; p < batchLen && whoList.Count < remainingBudget; p++)
        {
            share[p] = (0.30 + 0.70 * Dice.Eval(sShare, plant[p])) * Math.Clamp(reach[p] / size, 0.3, 1.0);
            double maxJ = share[p] * n;
            for (int jj = 0; jj < n && whoList.Count < remainingBudget; jj++)
            {
                uint key = unchecked(plant[p] * 512u + (uint)jj);
                if (jj < maxJ && Dice.Eval(sKeep, key) < leaves)
                {
                    whoList.Add(p);
                    jList.Add(jj);
                    keyList.Add(key);
                }
            }
        }

        // _wave(u, root) consumes 3 draws
        uint sWave0 = u.NextStepSeed();
        uint sWave1 = u.NextStepSeed();
        uint sWave2 = u.NextStepSeed();
        var wave = new double[batchLen];
        for (int k = 0; k < 3; k++)
        {
            double a0 = Dice.Eval(sWave0, (uint)(k + 9000));
            double a1 = Dice.Eval(sWave1, (uint)(k + 9100));
            double a2 = 7.0 * Dice.Eval(sWave2, (uint)(k + 9200));
            int cx = k == 1 ? 0 : 1;
            int cy = k == 0 ? 0 : (k == 1 ? 1 : -1);
            for (int p = 0; p < batchLen; p++)
            {
                double x = 2.0 * Math.PI * rootX[p];
                double y = 2.0 * Math.PI * rootY[p];
                wave[p] += a0 + a1 * Math.Sin(x * cx + y * cy + a2);
            }
        }

        uint sWind = u.NextStepSeed();
        uint sFirm = u.NextStepSeed();
        var wind = new double[batchLen];
        var firm = new double[batchLen];
        for (int p = 0; p < batchLen; p++)
        {
            wind[p] = 2.0 * Math.PI * (wave[p] + 0.35 * (Dice.Eval(sWind, plant[p]) - 0.5));
            firm[p] = 0.25 + 0.75 * Dice.Eval(sFirm, plant[p]);
        }

        int mCount = whoList.Count;
        var shoot = new uint[mCount];
        for (int idx = 0; idx < mCount; idx++)
        {
            int w = whoList[idx];
            int modDen = Math.Max(1 + (int)(share[w] * n / 6.0), 2);
            shoot[idx] = unchecked(plant[w] * 512u + 256u + (uint)(jList[idx] % modDen));
        }

        uint sAtA = u.NextStepSeed();
        uint sAtR = u.NextStepSeed();
        uint sSide = u.NextStepSeed();
        uint sAng = u.NextStepSeed();
        uint sDryKey = u.NextStepSeed();
        uint sDryPlant = u.NextStepSeed();
        uint sLong = u.NextStepSeed();
        uint sUp = u.NextStepSeed();
        uint sW = u.NextStepSeed();
        uint sRoll = u.NextStepSeed();
        uint sFold = u.NextStepSeed();
        uint sSway1 = u.NextStepSeed();
        uint sSway2 = u.NextStepSeed();
        uint sQ1 = u.NextStepSeed();
        uint sZ0 = u.NextStepSeed();
        uint sZ2 = u.NextStepSeed();
        uint sPale = u.NextStepSeed();
        uint sD0 = u.NextStepSeed();
        uint sBent = u.NextStepSeed();
        uint sCut = u.NextStepSeed();
        uint sTurnSign = u.NextStepSeed();
        uint sTurnMag = u.NextStepSeed();
        uint sRest = u.NextStepSeed();

        var dryPlantVal = new double[batchLen];
        for (int p = 0; p < batchLen; p++)
        {
            dryPlantVal[p] = dead * (0.5 + Dice.Eval(sDryPlant, plant[p]));
        }

        var wholeRows = new List<int>();
        var bentRows = new List<int>();
        var bentFlag = new bool[mCount];

        var p0x = new double[mCount];
        var p0y = new double[mCount];
        var q1x = new double[mCount];
        var q1y = new double[mCount];
        var q2x = new double[mCount];
        var q2y = new double[mCount];
        var wArr = new double[mCount];
        var rollArr = new double[mCount];
        var foldArr = new double[mCount];
        var z0Arr = new double[mCount];
        var topArr = new double[mCount];
        var z2Arr = new double[mCount];
        var d0Arr = new double[mCount];
        var d1Arr = new double[mCount];
        var aArr = new double[mCount];
        var flatArr = new double[mCount];
        var cutArr = new double[mCount];
        var turnArr = new double[mCount];
        var restSwayArr = new double[mCount];

        for (int idx = 0; idx < mCount; idx++)
        {
            int w = whoList[idx];
            uint sh = shoot[idx];
            uint k = keyList[idx];

            double atA = 2.0 * Math.PI * Dice.Eval(sAtA, sh);
            double atR = 0.22 * reach[w] * Math.Sqrt(Dice.Eval(sAtR, sh));
            p0x[idx] = rootX[w] + Math.Cos(atA) * atR;
            p0y[idx] = rootY[w] + Math.Sin(atA) * atR;

            double side = 2.0 * Dice.Eval(sSide, sh) - 1.0;
            double aRaw = wind[w] + Math.PI * side * (1.0 - 0.72 * firm[w] * (1.0 - 0.6 * Math.Abs(side))) + 1.1 * (Dice.Eval(sAng, k) - 0.5);
            bool dry = Dice.Eval(sDryKey, k) < dryPlantVal[w];
            double longLen = reach[w] * (0.25 + 0.75 * Math.Pow(Dice.Eval(sLong, k), 1.2)) * (0.80 + 0.20 * Math.Cos(aRaw - wind[w]));
            double a = LieAngle(aRaw, way, lean);
            aArr[idx] = a;

            double up = Math.Clamp(upright + 0.5 * (Dice.Eval(sUp, k) - 0.5), 0.0, 1.0) * (dry ? 0.25 : 1.0);
            double flat = longLen * (1.0 - 0.7 * up);
            double rise = longLen / size;
            flatArr[idx] = flat;

            wArr[idx] = 0.5 * leaf * (0.45 + 0.55 * Dice.Eval(sW, k)) * (dry ? 0.8 : 1.0);
            rollArr[idx] = leaf / size * 0.7 * (Dice.Eval(sRoll, k) - 0.5);
            foldArr[idx] = leaf / size * 0.35 * Dice.Eval(sFold, k);

            double sway = flat * 0.5 * (Dice.Eval(sSway1, k) + Dice.Eval(sSway2, k) - 1.0);
            q2x[idx] = Math.Cos(a) * flat;
            q2y[idx] = Math.Sin(a) * flat;
            double q1Len = flat * (0.40 + 0.25 * Dice.Eval(sQ1, k));
            q1x[idx] = Math.Cos(a) * q1Len + Math.Cos(a + Math.PI * 0.5) * sway;
            q1y[idx] = Math.Sin(a) * q1Len + Math.Sin(a + Math.PI * 0.5) * sway;

            double top = rise * (0.25 + 0.75 * up) * (dry ? 0.4 : 1.0);
            topArr[idx] = top;
            z0Arr[idx] = 0.02 * Dice.Eval(sZ0, k);
            z2Arr[idx] = top * (0.15 + 0.75 * up * Dice.Eval(sZ2, k));

            double pale = Math.Pow(Dice.Eval(sPale, k), 3.0) * 0.8;
            double d0u = Dice.Eval(sD0, k);
            d0Arr[idx] = dry ? (0.75 + 0.25 * d0u) : 0.0;
            d1Arr[idx] = dry ? 1.0 : pale;

            bool bent = Dice.Eval(sBent, k) < (dry ? 0.45 : 0.12);
            int rowsNeeded = bent ? 2 : 1;
            if (wholeRows.Count + bentRows.Count * 2 + rowsNeeded > remainingBudget)
            {
                break;
            }
            bentFlag[idx] = bent;
            cutArr[idx] = 0.35 + 0.4 * Dice.Eval(sCut, k);
            double tSign = Dice.Eval(sTurnSign, k) < 0.5 ? -1.0 : 1.0;
            turnArr[idx] = tSign * (0.5 + 1.4 * Dice.Eval(sTurnMag, k));
            restSwayArr[idx] = 0.15 * flat * (Dice.Eval(sRest, k) - 0.5);

            if (bent) bentRows.Add(idx);
            else wholeRows.Add(idx);
        }

        int totalRows = wholeRows.Count + bentRows.Count * 2;
        var outArr = new double[totalRows * PlantsCols];
        int row = 0;

        foreach (int idx in wholeRows)
        {
            SetPartRow(
                outArr, row++,
                p0x[idx], p0y[idx], q1x[idx], q1y[idx], q2x[idx], q2y[idx], wArr[idx], bladeKind,
                z0Arr[idx], topArr[idx], z2Arr[idx],
                rollArr[idx], foldArr[idx], plant[whoList[idx]], 0.0, 1.0, d0Arr[idx], d1Arr[idx]);
        }

        foreach (int idx in bentRows)
        {
            double cut = cutArr[idx];
            double oneMinusCut = 1.0 - cut;
            double kneeX = 2.0 * cut * oneMinusCut * q1x[idx] + cut * cut * q2x[idx];
            double kneeY = 2.0 * cut * oneMinusCut * q1y[idx] + cut * cut * q2y[idx];
            double zk = 2.0 * cut * oneMinusCut * topArr[idx] + cut * cut * z2Arr[idx];
            double dMid = d0Arr[idx] + cut * (d1Arr[idx] - d0Arr[idx]);

            SetPartRow(
                outArr, row++,
                p0x[idx], p0y[idx], cut * q1x[idx], cut * q1y[idx], kneeX, kneeY, wArr[idx], footKind,
                z0Arr[idx], cut * topArr[idx], zk,
                rollArr[idx], foldArr[idx], plant[whoList[idx]], 0.0, cut, d0Arr[idx], dMid);
        }

        foreach (int idx in bentRows)
        {
            double cut = cutArr[idx];
            double oneMinusCut = 1.0 - cut;
            double kneeX = 2.0 * cut * oneMinusCut * q1x[idx] + cut * cut * q2x[idx];
            double kneeY = 2.0 * cut * oneMinusCut * q1y[idx] + cut * cut * q2y[idx];
            double zk = 2.0 * cut * oneMinusCut * topArr[idx] + cut * cut * z2Arr[idx];
            double dMid = d0Arr[idx] + cut * (d1Arr[idx] - d0Arr[idx]);
            double restAng = aArr[idx] + turnArr[idx];
            double restLen = flatArr[idx] * oneMinusCut * 0.9;
            double restX = Math.Cos(restAng) * restLen;
            double restY = Math.Sin(restAng) * restLen;
            double uq1x = 0.5 * restX + Math.Cos(restAng + Math.PI * 0.5) * restSwayArr[idx];
            double uq1y = 0.5 * restY + Math.Sin(restAng + Math.PI * 0.5) * restSwayArr[idx];

            SetPartRow(
                outArr, row++,
                p0x[idx] + kneeX, p0y[idx] + kneeY, uq1x, uq1y, restX, restY, 0.95 * wArr[idx], bladeKind,
                zk, zk * 0.8, 0.4 * zk,
                -rollArr[idx], foldArr[idx], plant[whoList[idx]], cut, 1.0, dMid, Math.Max(d1Arr[idx], 0.5));
        }

        return outArr;
    }

    private static double[] GrowRosetteBatch(
        Dice u, uint[] plant, double[] rootX, double[] rootY, double[] reach,
        double size, double leaf, double fullness, double upright, double leaves, double dead,
        int remainingBudget = PlantsLimit)
    {
        if (remainingBudget <= 0)
        {
            return [];
        }
        const double leafKind = 2.0;
        int n = (int)Math.Round(6.0 + 12.0 * fullness, MidpointRounding.ToEven);
        int batchLen = plant.Length;
        int totalCand = Math.Min(batchLen * n, remainingBudget);

        uint sPlantAng = u.NextStepSeed();
        uint sAngJit = u.NextStepSeed();
        uint sLong = u.NextStepSeed();
        uint sSway = u.NextStepSeed();
        uint sW = u.NextStepSeed();
        uint sKeep = u.NextStepSeed();
        uint sDrySel = u.NextStepSeed();
        uint sDryVal = u.NextStepSeed();
        uint sZ2 = u.NextStepSeed();
        uint sRoll = u.NextStepSeed();
        uint sFold = u.NextStepSeed();

        double deg1375 = 137.5 * (Math.PI / 180.0);
        var rows = new List<double[]>(totalCand);

        for (int p = 0; p < batchLen && rows.Count < remainingBudget; p++)
        {
            double plantAngBase = 7.0 * Dice.Eval(sPlantAng, plant[p]);
            for (int j = 0; j < n && rows.Count < remainingBudget; j++)
            {
                uint key = unchecked(plant[p] * 64u + (uint)j);
                double young = (j + 0.5) / n;
                double a = j * deg1375 + plantAngBase + 0.5 * (Dice.Eval(sAngJit, key) - 0.5);
                double longLen = reach[p] * (1.0 - 0.65 * young) * (0.8 + 0.2 * Dice.Eval(sLong, key));
                double up = Math.Clamp(0.15 + 0.55 * upright + 0.35 * young, 0.0, 1.0);
                double q2x = Math.Cos(a) * longLen * (1.0 - 0.35 * up);
                double q2y = Math.Sin(a) * longLen * (1.0 - 0.35 * up);
                double swayLen = longLen * 0.3 * (Dice.Eval(sSway, key) - 0.5);
                double q1x = 0.5 * q2x + Math.Cos(a + Math.PI * 0.5) * swayLen;
                double q1y = 0.5 * q2y + Math.Sin(a + Math.PI * 0.5) * swayLen;
                double w = 0.5 * leaf * (1.0 - 0.45 * young) * (0.8 + 0.2 * Dice.Eval(sW, key));
                double top = 0.25 * young + longLen / size * 0.35 * up + 0.02;
                bool keep = Dice.Eval(sKeep, key) < leaves;
                double drySel = Dice.Eval(sDrySel, key);
                double dryVal = Dice.Eval(sDryVal, key);
                double z2Val = 0.18 * young + longLen / size * (0.45 * up - 0.12) * Dice.Eval(sZ2, key);
                double rollVal = leaf / size * 0.5 * (Dice.Eval(sRoll, key) - 0.5);
                double foldVal = leaf / size * (0.05 + 0.25 * Dice.Eval(sFold, key));

                if (keep)
                {
                    double dry = drySel < 1.6 * dead * (1.0 - young) ? 1.0 : 0.5 * dead * dryVal * (1.0 - young);
                    var r = new double[PlantsCols];
                    SetPartRow(
                        r, 0,
                        rootX[p], rootY[p], q1x, q1y, q2x, q2y, w, leafKind,
                        0.12 * young, top, z2Val,
                        rollVal, foldVal, plant[p], 0.0, 1.0, 0.6 * dry, dry);
                    rows.Add(r);
                }
            }
        }

        var outArr = new double[rows.Count * PlantsCols];
        for (int i = 0; i < rows.Count; i++)
        {
            Array.Copy(rows[i], 0, outArr, i * PlantsCols, PlantsCols);
        }
        return outArr;
    }

    private static double[] GrowLitterBatch(
        Dice u, uint[] plant, double[] rootX, double[] rootY, double[] reach,
        double size, double leaf, double fullness, double upright, double leaves,
        double way, double lean, int remainingBudget = PlantsLimit)
    {
        if (remainingBudget <= 0)
        {
            return [];
        }
        const double stemKind = 0.0;
        const double bladeKind = 1.0;
        const double leafKind = 2.0;

        int n = (int)Math.Round(3.0 + 14.0 * fullness, MidpointRounding.ToEven);
        int batchLen = plant.Length;
        int totalCand = Math.Min(batchLen * n, remainingBudget);

        uint sP0Ang = u.NextStepSeed();
        uint sP0Rad = u.NextStepSeed();
        uint sWhat = u.NextStepSeed();
        uint sAng = u.NextStepSeed();
        uint sKeep = u.NextStepSeed();
        uint sLongStem = u.NextStepSeed();
        uint sLongBlade = u.NextStepSeed();
        uint sLongLeaf = u.NextStepSeed();
        uint sQ1 = u.NextStepSeed();
        uint sWStem = u.NextStepSeed();
        uint sWBlade = u.NextStepSeed();
        uint sWLeaf = u.NextStepSeed();
        uint sLie = u.NextStepSeed();
        uint sZ1 = u.NextStepSeed();
        uint sZ2 = u.NextStepSeed();
        uint sFold = u.NextStepSeed();
        uint sOld = u.NextStepSeed();
        uint sRoll = u.NextStepSeed();

        double unit = leaf / size;
        var keptRows = new List<double[]>(totalCand);

        for (int p = 0; p < batchLen && keptRows.Count < remainingBudget; p++)
        {
            for (int j = 0; j < n && keptRows.Count < remainingBudget; j++)
            {
                uint key = unchecked(plant[p] * 64u + (uint)j);
                double p0Ang = 2.0 * Math.PI * Dice.Eval(sP0Ang, key);
                double p0Rad = reach[p] * Math.Pow(Dice.Eval(sP0Rad, key), 0.7);
                double p0x = rootX[p] + Math.Cos(p0Ang) * p0Rad;
                double p0y = rootY[p] + Math.Sin(p0Ang) * p0Rad;

                double what = Dice.Eval(sWhat, key);
                double a = LieAngle(2.0 * Math.PI * Dice.Eval(sAng, key), way, lean);
                double kind = what < 0.5 ? stemKind : (what < 0.8 ? bladeKind : leafKind);
                bool keep = kind == stemKind || Dice.Eval(sKeep, key) < leaves;

                double uLs = Dice.Eval(sLongStem, key);
                double uLb = Dice.Eval(sLongBlade, key);
                double uLl = Dice.Eval(sLongLeaf, key);
                double longLen = leaf * (kind == stemKind
                    ? (4.0 + 16.0 * uLs * uLs)
                    : (kind == bladeKind ? (4.0 + 10.0 * uLb) : (1.2 + 1.3 * uLl)));

                double q2x = Math.Cos(a) * longLen;
                double q2y = Math.Sin(a) * longLen;
                double swayLen = longLen * (kind == stemKind ? 0.10 : 0.5) * (Dice.Eval(sQ1, key) - 0.5);
                double q1x = 0.5 * q2x + Math.Cos(a + Math.PI * 0.5) * swayLen;
                double q1y = 0.5 * q2y + Math.Sin(a + Math.PI * 0.5) * swayLen;

                double w = leaf * (kind == stemKind
                    ? (0.10 + 0.14 * Dice.Eval(sWStem, key))
                    : (kind == bladeKind ? (0.25 + 0.2 * Dice.Eval(sWBlade, key)) : (0.35 + 0.2 * Dice.Eval(sWLeaf, key))));

                double lie = unit * 1.2 * Dice.Eval(sLie, key);
                double z1 = lie + unit * 0.5 * Dice.Eval(sZ1, key);
                double z2 = lie + unit * (0.2 + 1.0 * upright) * Dice.Eval(sZ2, key);
                double foldBase = unit * 0.3 * (Dice.Eval(sFold, key) - 0.3);
                double fold = kind == stemKind ? (w / size) : foldBase;
                double old = 0.6 + 0.4 * Dice.Eval(sOld, key);
                double roll = unit * 0.5 * (Dice.Eval(sRoll, key) - 0.5);

                if (keep)
                {
                    var r = new double[PlantsCols];
                    SetPartRow(
                        r, 0,
                        p0x, p0y, q1x, q1y, q2x, q2y, w, kind,
                        lie, z1, z2, roll, fold, plant[p], 0.0, 1.0, old, old);
                    keptRows.Add(r);
                }
            }
        }

        var outArr = new double[keptRows.Count * PlantsCols];
        for (int i = 0; i < keptRows.Count; i++)
        {
            Array.Copy(keptRows[i], 0, outArr, i * PlantsCols, PlantsCols);
        }
        return outArr;
    }

    public static (float[] Parts, int Done) PlantsGrow(
        uint seed,
        string habit,
        int count,
        double sizeFrac,
        double scaleLoFrac,
        double scaleHiFrac,
        double leafFrac,
        double fullnessRaw,
        double uprightRaw,
        double leavesRaw,
        double deadRaw,
        double angleRaw = 270.0,
        double leanRaw = 0.0)
    {
        double size = Math.Round(sizeFrac, 7, MidpointRounding.ToEven);
        double lo = Math.Round(Math.Min(scaleLoFrac, scaleHiFrac), 7, MidpointRounding.ToEven);
        double hi = Math.Round(Math.Max(scaleLoFrac, scaleHiFrac), 7, MidpointRounding.ToEven);
        double leaf = Math.Round(leafFrac, 7, MidpointRounding.ToEven);
        double fullness = Math.Round(fullnessRaw, 7, MidpointRounding.ToEven);
        double upright = Math.Round(uprightRaw, 7, MidpointRounding.ToEven);
        double leaves = Math.Round(leavesRaw, 7, MidpointRounding.ToEven);
        double dead = Math.Round(deadRaw, 7, MidpointRounding.ToEven);
        double angle = Math.Round(angleRaw, 7, MidpointRounding.ToEven);
        double lean = Math.Round(leanRaw, 7, MidpointRounding.ToEven);

        var baseDice = new Dice(seed);
        uint sRx = baseDice.NextStepSeed();
        uint sRy = baseDice.NextStepSeed();
        uint sReach = baseDice.NextStepSeed();
        uint sKeep = baseDice.NextStepSeed();

        var rootX = new double[count];
        var rootY = new double[count];
        var reach = new double[count];
        var keep = new double[count];

        for (int i = 0; i < count; i++)
        {
            uint ui = (uint)i;
            rootX[i] = Dice.Eval(sRx, ui);
            rootY[i] = Dice.Eval(sRy, ui);
            reach[i] = size * (lo + (hi - lo) * Dice.Eval(sReach, ui));
            keep[i] = Dice.Eval(sKeep, ui);
        }

        uint batchSeed = HashSeed(seed, 5000u);
        double way = -angle * (Math.PI / 180.0);

        var chunks = new List<double[]>();
        int totalParts = 0;
        int done = 0;

        while (done < count && totalParts < PlantsLimit)
        {
            int batchLen = Math.Min(PlantsBatch, count - done);
            var q = new uint[batchLen];
            var qRootX = new double[batchLen];
            var qRootY = new double[batchLen];
            var qReach = new double[batchLen];
            for (int bi = 0; bi < batchLen; bi++)
            {
                int idx = done + bi;
                q[bi] = (uint)idx;
                qRootX[bi] = rootX[idx];
                qRootY[bi] = rootY[idx];
                qReach[bi] = reach[idx];
            }

            var batchDice = new Dice(batchSeed);
            int remainingBudget = PlantsLimit - totalParts;
            switch (habit)
            {
                case "grass":
                {
                    var part = GrowGrassBatch(batchDice, q, qRootX, qRootY, qReach, size, leaf, fullness, upright, leaves, dead, way, lean, remainingBudget);
                    if (part.Length > 0)
                    {
                        StampRootAndKeep(part, rootX, rootY, keep);
                        chunks.Add(part);
                        totalParts += part.Length / PlantsCols;
                    }
                    break;
                }
                case "creeper":
                {
                    var subChunks = GrowCreeperBatch(batchDice, q, qRootX, qRootY, qReach, size, leaf, fullness, upright, leaves, dead, way, lean, remainingBudget);
                    foreach (var part in subChunks)
                    {
                        if (part.Length > 0)
                        {
                            StampRootAndKeep(part, rootX, rootY, keep);
                            chunks.Add(part);
                            totalParts += part.Length / PlantsCols;
                        }
                    }
                    break;
                }
                case "rosette":
                {
                    var part = GrowRosetteBatch(batchDice, q, qRootX, qRootY, qReach, size, leaf, fullness, upright, leaves, dead, remainingBudget);
                    if (part.Length > 0)
                    {
                        StampRootAndKeep(part, rootX, rootY, keep);
                        chunks.Add(part);
                        totalParts += part.Length / PlantsCols;
                    }
                    break;
                }
                case "litter":
                {
                    var part = GrowLitterBatch(batchDice, q, qRootX, qRootY, qReach, size, leaf, fullness, upright, leaves, way, lean, remainingBudget);
                    if (part.Length > 0)
                    {
                        StampRootAndKeep(part, rootX, rootY, keep);
                        chunks.Add(part);
                        totalParts += part.Length / PlantsCols;
                    }
                    break;
                }
                default:
                    throw new PatinaIrException($"Unsupported plants habit '{habit}'.");
            }

            done += batchLen;
        }

        var result = new float[totalParts * PlantsCols];
        int partIdx = 0;
        foreach (var chunk in chunks)
        {
            int countInChunk = chunk.Length / PlantsCols;
            for (int r = 0; r < countInChunk; r++)
            {
                int src = r * PlantsCols;
                int dst = partIdx * PlantsCols;

                double p0x = chunk[src + 0];
                double p0y = chunk[src + 1];
                chunk[src + 0] = p0x - Math.Floor(p0x);
                chunk[src + 1] = p0y - Math.Floor(p0y);
                chunk[src + 13] = partIdx + 1;
                chunk[src + 14] = chunk[src + 14] + 1.0;

                for (int c = 0; c < PlantsCols; c++)
                {
                    result[dst + c] = (float)chunk[src + c];
                }
                partIdx++;
            }
        }

        return (result, done);
    }

    private static void StampRootAndKeep(double[] part, double[] rootX, double[] rootY, double[] keep)
    {
        int n = part.Length / PlantsCols;
        for (int r = 0; r < n; r++)
        {
            int o = r * PlantsCols;
            int w = (int)part[o + 14];
            part[o + 16] = rootX[w];
            part[o + 17] = rootY[w];
            part[o + 18] = keep[w];
        }
    }

    public static (Vector4[] Table, int Cells, int First, int Start) PlantsBuildTable(float[] parts, double leafFrac, double texel)
    {
        int numParts = parts.Length / PlantsCols;
        int g = ((int)Math.Clamp(1.0 / Math.Max(1.5 * leafFrac, 1e-6), 2.0, 256.0)) / 2 * 2;
        int numCells = g * g;
        int headRows = numCells / 2;

        var counts = new int[numCells];
        var partAx = new int[numParts];
        var partAy = new int[numParts];
        var partNx = new int[numParts];
        var partNy = new int[numParts];
        long totalRefs = 0;

        for (int p = 0; p < numParts; p++)
        {
            int o = p * PlantsCols;
            double p0x = parts[o + 0];
            double p0y = parts[o + 1];
            double q1x = parts[o + 2];
            double q1y = parts[o + 3];
            double q2x = parts[o + 4];
            double q2y = parts[o + 5];
            double pad = (double)parts[o + 6] + 0.5 * texel + 1e-5;

            double p1x = p0x + q1x;
            double p1y = p0y + q1y;
            double p2x = p0x + q2x;
            double p2y = p0y + q2y;

            double loX = Math.Min(p0x, Math.Min(p1x, p2x)) - pad;
            double loY = Math.Min(p0y, Math.Min(p1y, p2y)) - pad;
            double hiX = Math.Max(p0x, Math.Max(p1x, p2x)) + pad;
            double hiY = Math.Max(p0y, Math.Max(p1y, p2y)) + pad;

            int ax = (int)Math.Floor(loX * g);
            int ay = (int)Math.Floor(loY * g);
            int bx = (int)Math.Floor(hiX * g);
            int by = (int)Math.Floor(hiY * g);
            int nx = Math.Min(bx - ax + 1, g);
            int ny = Math.Min(by - ay + 1, g);

            long nextTotalRefs = totalRefs + (long)nx * ny;
            if (nextTotalRefs > MaxPlantsCellRefs)
            {
                throw new PatinaIrException(
                    $"Plants cell-reference table exceeds maximum of {MaxPlantsCellRefs} entries (reached {nextTotalRefs} at part {p}/{numParts}).");
            }
            partAx[p] = ax;
            partAy[p] = ay;
            partNx[p] = nx;
            partNy[p] = ny;
            totalRefs = nextTotalRefs;

            for (int dy = 0; dy < ny; dy++)
            {
                int cy = WrapMod(ay + dy, g);
                int rowBase = cy * g;
                for (int dx = 0; dx < nx; dx++)
                {
                    int cx = WrapMod(ax + dx, g);
                    counts[rowBase + cx]++;
                }
            }
        }

        // Prefix sum for head rows + write cursors for bucketed stable sort.
        var cursors = new int[numCells];
        int running = 0;
        for (int c = 0; c < numCells; c++)
        {
            cursors[c] = running;
            running += counts[c];
        }

        var sortedWho = new int[totalRefs];
        for (int p = 0; p < numParts; p++)
        {
            int ax = partAx[p];
            int ay = partAy[p];
            int nx = partNx[p];
            int ny = partNy[p];
            for (int dy = 0; dy < ny; dy++)
            {
                int cy = WrapMod(ay + dy, g);
                int rowBase = cy * g;
                for (int dx = 0; dx < nx; dx++)
                {
                    int cx = WrapMod(ax + dx, g);
                    int cell = rowBase + cx;
                    sortedWho[cursors[cell]++] = p;
                }
            }
        }

        int itemRows = (int)((totalRefs + 3) / 4);
        int partRows = numParts * 6;
        var table = new Vector4[headRows + itemRows + partRows];

        int headStart = 0;
        for (int r = 0; r < headRows; r++)
        {
            int c0 = r * 2;
            int c1 = c0 + 1;
            int s0 = headStart;
            int n0 = counts[c0];
            int s1 = s0 + n0;
            int n1 = counts[c1];
            headStart = s1 + n1;
            table[r] = new Vector4(
                BitConverter.UInt32BitsToSingle((uint)s0),
                BitConverter.UInt32BitsToSingle((uint)n0),
                BitConverter.UInt32BitsToSingle((uint)s1),
                BitConverter.UInt32BitsToSingle((uint)n1));
        }

        for (int r = 0; r < itemRows; r++)
        {
            long baseIdx = (long)r * 4;
            float f0 = baseIdx + 0 < totalRefs ? BitConverter.UInt32BitsToSingle((uint)sortedWho[baseIdx + 0]) : 0.0f;
            float f1 = baseIdx + 1 < totalRefs ? BitConverter.UInt32BitsToSingle((uint)sortedWho[baseIdx + 1]) : 0.0f;
            float f2 = baseIdx + 2 < totalRefs ? BitConverter.UInt32BitsToSingle((uint)sortedWho[baseIdx + 2]) : 0.0f;
            float f3 = baseIdx + 3 < totalRefs ? BitConverter.UInt32BitsToSingle((uint)sortedWho[baseIdx + 3]) : 0.0f;
            table[headRows + r] = new Vector4(f0, f1, f2, f3);
        }

        int partsStart = headRows + itemRows;
        for (int p = 0; p < numParts; p++)
        {
            int po = p * PlantsCols;
            int to = partsStart + p * 6;
            for (int row = 0; row < 6; row++)
            {
                int k = po + row * 4;
                table[to + row] = new Vector4(parts[k + 0], parts[k + 1], parts[k + 2], parts[k + 3]);
            }
        }

        return (table, g, headRows, partsStart);
    }
}
