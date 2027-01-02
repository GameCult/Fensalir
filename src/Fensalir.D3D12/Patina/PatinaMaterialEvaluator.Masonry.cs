using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12.Patina;

public sealed unsafe partial class PatinaMaterialEvaluator
{
    private static readonly string[] MasonryBedOutputs =
        ["height", "units", "mortar", "gap", "damage", "film", "tone", "pits"];

    private static readonly string[] BrickBonds =
        ["running", "third", "flemish", "english", "stack", "common", "wild"];

    private static readonly string[] BricksBedOutputs =
        ["height", "id", "piece", "brick", "tone", "core", "band", "spots", "holes", "chip", "film", "mottle", "speck"];

    private ID3D12PipelineState? masonryLayPso;
    private ID3D12PipelineState? masonryPickPso;
    private ID3D12PipelineState? masonryFacePso;
    private ID3D12PipelineState? masonryBedPso;
    private ID3D12PipelineState? stoneCrumbPso;
    private ID3D12PipelineState? stoneFacePso;
    private ID3D12PipelineState? stonePlanePso;
    private ID3D12PipelineState? stoneOutPso;
    private ID3D12PipelineState? fillJointsFillPso;
    private ID3D12PipelineState? fillJointsPickPso;
    private ID3D12PipelineState? fillJointsOutPso;
    private ID3D12PipelineState? bricksFacePso;
    private ID3D12PipelineState? bricksMaskPso;
    private ID3D12PipelineState? bricksBedPso;
    private ID3D12PipelineState? aggregateStartPso;
    private ID3D12PipelineState? aggregateLayPso;
    private ID3D12PipelineState? aggregateOutPso;

    partial void RegisterMasonryHandlers(DxcShaderCompiler compiler, string dir)
    {
        masonryLayPso = CreatePso(compiler, dir, "PatinaMasonry.cs.hlsl", "Lay", "Patina.MasonryLay");
        masonryPickPso = CreatePso(compiler, dir, "PatinaMasonry.cs.hlsl", "Pick", "Patina.MasonryPick");
        masonryFacePso = CreatePso(compiler, dir, "PatinaMasonry.cs.hlsl", "Face", "Patina.MasonryFace");
        masonryBedPso = CreatePso(compiler, dir, "PatinaMasonry.cs.hlsl", "Bed", "Patina.MasonryBed");

        stoneCrumbPso = CreatePso(compiler, dir, "PatinaStoneFaces.cs.hlsl", "Crumb", "Patina.StoneCrumb");
        stoneFacePso = CreatePso(compiler, dir, "PatinaStoneFaces.cs.hlsl", "Face", "Patina.StoneFace");
        stonePlanePso = CreatePso(compiler, dir, "PatinaStoneFaces.cs.hlsl", "Plane", "Patina.StonePlane");
        stoneOutPso = CreatePso(compiler, dir, "PatinaStoneFaces.cs.hlsl", "Out", "Patina.StoneOut");

        fillJointsFillPso = CreatePso(compiler, dir, "PatinaFillJoints.cs.hlsl", "Fill", "Patina.FillJointsFill");
        fillJointsPickPso = CreatePso(compiler, dir, "PatinaFillJoints.cs.hlsl", "Pick", "Patina.FillJointsPick");
        fillJointsOutPso = CreatePso(compiler, dir, "PatinaFillJoints.cs.hlsl", "Out", "Patina.FillJointsOut");

        bricksFacePso = CreatePso(compiler, dir, "PatinaBricks.cs.hlsl", "Face", "Patina.BricksFace");
        bricksMaskPso = CreatePso(compiler, dir, "PatinaBricks.cs.hlsl", "Mask", "Patina.BricksMask");
        bricksBedPso = CreatePso(compiler, dir, "PatinaBricks.cs.hlsl", "Bed", "Patina.BricksBed");

        aggregateStartPso = CreatePso(compiler, dir, "PatinaAggregate.cs.hlsl", "Start", "Patina.AggregateStart");
        aggregateLayPso = CreatePso(compiler, dir, "PatinaAggregate.cs.hlsl", "Lay", "Patina.AggregateLay");
        aggregateOutPso = CreatePso(compiler, dir, "PatinaAggregate.cs.hlsl", "Out", "Patina.AggregateOut");

        stepHandlers["masonry"] = DispatchMasonry;
        stepHandlers["stone_faces"] = DispatchStoneFaces;
        stepHandlers["fill_joints"] = DispatchFillJoints;
        stepHandlers["bricks"] = DispatchBricks;
        stepHandlers["aggregate"] = DispatchAggregate;
    }

    private void DispatchMasonry(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var hasId = inputs.TryGetValue("id", out var inId) && !inId.IsConst;
        var hasBack = inputs.TryGetValue("back", out var inBack);

        if (hasId) TransitionForRead(cmd, inId);
        if (hasBack) TransitionForRead(cmd, inBack);

        var (countX, countY) = GetIntVec2(node, "count", 6, 14);
        var style = GetString(node, "style", "coursed") == "rubble" ? 1u : 0u;
        var origin = GetString(node, "align", "center") == "edge" ? 0.0f : 0.5f;
        var wear = GetFloat(node, "wear", 0.45f);
        var mortar = GetFloat(node, "mortar", 0.55f);
        var uneven = GetFloat(node, "uneven", 0.4f);
        var gapTexels = GetFloat(node, "gap", 0.008f) * res;
        var roundingTexels = GetFloat(node, "rounding", 0.002f) * res;
        var courseVar = GetFloat(node, "course_var", 0.0f);
        var lengthVar = GetFloat(node, "length_var", 0.08f);
        var rowOffset = GetFloat(node, "row_offset", 0.5f);
        var heightVar = GetFloat(node, "height_var", 0.3f);
        var seed = GetSeed(node, "seed", 0u);

        var c = PatinaMasonryMath.MasonryUnitLength(countX, countY, gapTexels, res, res);
        var f = PatinaMasonryMath.MasonryCells(countX, countY, gapTexels, res, res);

        var p = new PatinaMasonryParamsGpu
        {
            CountX = countX,
            CountY = countY,
            Style = style,
            Origin = origin,
            RowOffset = rowOffset,
            CourseVar = courseVar,
            LengthVar = lengthVar,
            Gap = gapTexels,
            Rounding = roundingTexels,
            Uneven = uneven,
            Wear = wear,
            HeightVar = heightVar,
            Seed = seed,
            F = f,
            C = c,
            Given = hasId ? 1u : 0u,
            HasBack = hasBack ? 1u : 0u,
            HasConstBack = hasBack && inBack.IsConst ? 1u : 0u,
            ConstBack = hasBack && inBack.IsConst ? inBack.ConstValue.Scalar : 0.0f,
            Mortar = mortar,
            HalfGap = 0.5f * gapTexels / c,
        };

        PooledTex? near = null;
        PooledTex? reach = null;
        PooledTex? worn = null;
        PooledTex? geo = null;
        PooledTex? h = null;
        PooledTex? face = null;
        PooledTex? wide = null;
        PooledTex? tight = null;

        try
        {
            geo = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            h = texturePool.Acquire(Format.R32_Float, res, res);
            face = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            wide = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            tight = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            if (hasId)
            {
                (near, reach) = EmitMeasure(cmd, slice, plan.Seed, plan.Wrap, res, inId.Resource!, inId.Srv);
                near.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                reach.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            }

            var outId = outputs["id"];
            var outUv = outputs["uv"];
            TransitionForWrite(cmd, geo.Resource);
            TransitionForWrite(cmd, outId.Resource);
            TransitionForWrite(cmd, outUv.Resource);

            DispatchCompute(
                cmd, slice, masonryLayPso!, res, res, plan.Seed, plan.Wrap, p,
                input0: hasId ? inId.Srv.Index : BindlessSrv.InvalidIndex,
                input1: near is not null ? near.Srv.Index : BindlessSrv.InvalidIndex,
                input2: reach is not null ? reach.Srv.Index : BindlessSrv.InvalidIndex,
                input3: hasBack && !inBack.IsConst ? inBack.Srv.Index : BindlessSrv.InvalidIndex,
                output0: geo.Uav.Index,
                output1: outId.Uav.Index,
                output2: outUv.Uav.Index);

            geo.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, h.Resource);
            DispatchCompute(
                cmd, slice, masonryPickPso!, res, res, plan.Seed, plan.Wrap, 0u,
                input0: geo.Srv.Index,
                output0: h.Uav.Index);

            Span<(float SigmaTexels, float Strength)> exposureSteps = stackalloc (float, float)[10];
            for (var roundIdx = 0; roundIdx < 5; roundIdx++)
            {
                exposureSteps[roundIdx * 2] = (0.4f * c, 0.08f);
                exposureSteps[roundIdx * 2 + 1] = (0.15f * c, 0.30f);
            }
            worn = EmitExposure(cmd, slice, plan.Seed, plan.Wrap, res, h.Resource, h.Srv, geo.Resource, geo.Srv, exposureSteps);

            worn.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            geo.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            outId.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, face.Resource);

            DispatchCompute(
                cmd, slice, masonryFacePso!, res, res, plan.Seed, plan.Wrap, p,
                input0: worn.Srv.Index,
                input1: geo.Srv.Index,
                input2: outId.Srv.Index,
                output0: face.Uav.Index);

            var faceIn = new ResolvedInput(false, default, face.Resource, face.Srv, PatinaFieldType.Color);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, faceIn, wide.Resource, wide.Uav, Format.R32G32B32A32_Float, 4u, 6.0f * c);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, faceIn, tight.Resource, tight.Uav, Format.R32G32B32A32_Float, 4u, 1.0f * c);

            face.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            wide.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            tight.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);

            var bedOutUavs = new uint[MasonryBedOutputs.Length];
            for (var i = 0; i < MasonryBedOutputs.Length; i++)
            {
                var o = outputs[MasonryBedOutputs[i]];
                TransitionForWrite(cmd, o.Resource);
                bedOutUavs[i] = o.Uav.Index;
            }

            DispatchCompute(
                cmd, slice, masonryBedPso!, res, res, plan.Seed, plan.Wrap, p,
                input0: face.Srv.Index,
                input1: wide.Srv.Index,
                input2: tight.Srv.Index,
                input3: geo.Srv.Index,
                input4: outId.Srv.Index,
                output0: bedOutUavs[0],
                output1: bedOutUavs[1],
                output2: bedOutUavs[2],
                output3: bedOutUavs[3],
                output4: bedOutUavs[4],
                output5: bedOutUavs[5],
                output6: bedOutUavs[6],
                output7: bedOutUavs[7]);
        }
        finally
        {
            ReleaseIfNonNull(worn);
            ReleaseIfNonNull(reach);
            ReleaseIfNonNull(near);
            ReleaseIfNonNull(tight);
            ReleaseIfNonNull(wide);
            ReleaseIfNonNull(face);
            ReleaseIfNonNull(h);
            ReleaseIfNonNull(geo);
        }
    }

    private void DispatchStoneFaces(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var inId = inputs["id"];
        TransitionForRead(cmd, inId);

        var hasBedding = inputs.TryGetValue("bedding", out var inBedding);
        var hasOut = inputs.TryGetValue("out", out var inOut);
        if (hasBedding) TransitionForRead(cmd, inBedding);
        if (hasOut) TransitionForRead(cmd, inOut);

        var sizeTexels = GetFloat(node, "size", 0.085f) * res;
        var jointTexels = GetFloat(node, "joint", 0.0f) * res;
        var (f, f7) = PatinaMasonryMath.StoneFacesCells(sizeTexels, res);

        uint constFlags = 0u;
        if (hasBedding && inBedding.IsConst) constFlags |= 1u;
        if (hasOut && inOut.IsConst) constFlags |= 2u;

        var p = new PatinaStoneFacesParamsGpu
        {
            Size = sizeTexels,
            Proud = GetFloat(node, "proud", 0.5f),
            Uneven = GetFloat(node, "uneven", 0.5f),
            Broken = GetFloat(node, "broken", 0.6f),
            Rough = GetFloat(node, "rough", 0.5f),
            Layered = GetFloat(node, "layered", 0.3f),
            Pitted = GetFloat(node, "pitted", 0.3f),
            Ragged = GetFloat(node, "ragged", 1.0f),
            Worn = GetFloat(node, "worn", 0.0f),
            Cracks = GetFloat(node, "cracks", 0.3f),
            Joint = jointTexels,
            Seed = GetSeed(node, "seed", 0u),
            F = f,
            F7 = f7,
            HasBedding = hasBedding ? 1u : 0u,
            HasOut = hasOut ? 1u : 0u,
            ConstFlags = constFlags,
            ConstBedding = hasBedding && inBedding.IsConst ? inBedding.ConstValue.Scalar : 0.0f,
            ConstOut = hasOut && inOut.IsConst ? inOut.ConstValue.Scalar : 0.0f,
            Smallest = PatinaMasonryMath.StoneCrumbSize * sizeTexels,
            Narrowest = 0.0f,
        };

        PooledTex? near1 = null;
        PooledTex? reach1 = null;
        PooledTex? realNear = null;
        PooledTex? near2 = null;
        PooledTex? reach2 = null;
        PooledTex? keep = null;
        PooledTex? unusedTidy = null;
        PooledTex? unusedKeep = null;
        PooledTex? tidy = null;
        PooledTex? raw = null;
        PooledTex? number = null;
        PooledTex? flat = null;
        PooledTex? tight = null;
        PooledTex? wide = null;

        try
        {
            keep = texturePool.Acquire(Format.R32_Float, res, res);
            unusedTidy = texturePool.Acquire(Format.R32_UInt, res, res);
            unusedKeep = texturePool.Acquire(Format.R32_Float, res, res);
            tidy = texturePool.Acquire(Format.R32_UInt, res, res);
            raw = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            number = texturePool.Acquire(Format.R32_UInt, res, res);
            flat = texturePool.Acquire(Format.R32_Float, res, res);
            tight = texturePool.Acquire(Format.R32_Float, res, res);
            wide = texturePool.Acquire(Format.R32_Float, res, res);
            (near1, reach1) = EmitNear(cmd, slice, plan.Seed, plan.Wrap, res, inId.Resource!, inId.Srv, box: true);
            near1.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            reach1.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);

            TransitionForWrite(cmd, keep.Resource);
            TransitionForWrite(cmd, unusedTidy.Resource);
            DispatchCompute(
                cmd, slice, stoneCrumbPso!, res, res, plan.Seed, plan.Wrap, p,
                input0: inId.Srv.Index,
                input1: reach1.Srv.Index,
                input2: near1.Srv.Index,
                output0: keep.Uav.Index,
                output1: unusedTidy.Uav.Index);

            realNear = EmitJfa(cmd, slice, plan.Seed, plan.Wrap, res, keep.Resource, keep.Srv, seedOff: false);
            realNear.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, unusedKeep.Resource);
            TransitionForWrite(cmd, tidy.Resource);
            DispatchCompute(
                cmd, slice, stoneCrumbPso!, res, res, plan.Seed, plan.Wrap, p,
                input0: inId.Srv.Index,
                input1: reach1.Srv.Index,
                input2: realNear.Srv.Index,
                output0: unusedKeep.Uav.Index,
                output1: tidy.Uav.Index);

            (near2, reach2) = EmitNear(cmd, slice, plan.Seed, plan.Wrap, res, tidy.Resource, tidy.Srv, box: true);
            tidy.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            near2.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            reach2.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, raw.Resource);
            TransitionForWrite(cmd, number.Resource);

            DispatchCompute(
                cmd, slice, stoneFacePso!, res, res, plan.Seed, plan.Wrap, p,
                input0: tidy.Srv.Index,
                input1: near2.Srv.Index,
                input2: reach2.Srv.Index,
                input3: hasBedding && !inBedding.IsConst ? inBedding.Srv.Index : BindlessSrv.InvalidIndex,
                input4: hasOut && !inOut.IsConst ? inOut.Srv.Index : BindlessSrv.InvalidIndex,
                output0: raw.Uav.Index,
                output1: number.Uav.Index);

            raw.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, flat.Resource);
            DispatchCompute(
                cmd, slice, stonePlanePso!, res, res, plan.Seed, plan.Wrap, 0u,
                input0: raw.Srv.Index,
                output0: flat.Uav.Index);

            var flatIn = new ResolvedInput(false, default, flat.Resource, flat.Srv, PatinaFieldType.Gray);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, flatIn, tight.Resource, tight.Uav, Format.R32_Float, 1u, sizeTexels / 88.0f);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, flatIn, wide.Resource, wide.Uav, Format.R32_Float, 1u, sizeTexels / 13.5f);

            raw.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            number.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            tight.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            wide.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);

            var outH = outputs["height"];
            var outId = outputs["id"];
            var outTone = outputs["tone"];
            var outHoles = outputs["holes"];
            var outEdge = outputs["edge"];
            var outPiece = outputs["piece"];
            TransitionForWrite(cmd, outH.Resource);
            TransitionForWrite(cmd, outId.Resource);
            TransitionForWrite(cmd, outTone.Resource);
            TransitionForWrite(cmd, outHoles.Resource);
            TransitionForWrite(cmd, outEdge.Resource);
            TransitionForWrite(cmd, outPiece.Resource);

            DispatchCompute(
                cmd, slice, stoneOutPso!, res, res, plan.Seed, plan.Wrap, 0u,
                input0: raw.Srv.Index,
                input1: number.Srv.Index,
                input2: tight.Srv.Index,
                input3: wide.Srv.Index,
                output0: outH.Uav.Index,
                output1: outId.Uav.Index,
                output2: outTone.Uav.Index,
                output3: outHoles.Uav.Index,
                output4: outEdge.Uav.Index,
                output5: outPiece.Uav.Index);
        }
        finally
        {
            ReleaseIfNonNull(reach2);
            ReleaseIfNonNull(near2);
            ReleaseIfNonNull(realNear);
            ReleaseIfNonNull(reach1);
            ReleaseIfNonNull(near1);
            ReleaseIfNonNull(wide);
            ReleaseIfNonNull(tight);
            ReleaseIfNonNull(flat);
            ReleaseIfNonNull(number);
            ReleaseIfNonNull(raw);
            ReleaseIfNonNull(tidy);
            ReleaseIfNonNull(unusedKeep);
            ReleaseIfNonNull(unusedTidy);
            ReleaseIfNonNull(keep);
        }
    }

    private void DispatchFillJoints(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var inStones = inputs["height"];
        var inPieces = inputs["id"];
        TransitionForRead(cmd, inStones);
        TransitionForRead(cmd, inPieces);

        var sizeTexels = GetFloat(node, "size", 0.085f) * res;
        var fill = GetFloat(node, "fill", 0.5f);
        var smear = GetFloat(node, "smear", 0.4f);
        var shrunk = GetFloat(node, "shrunk", 0.3f);
        var sandy = GetFloat(node, "sandy", 0.5f);
        var grainTexels = GetFloat(node, "grain", 0.003f) * res;
        var cracks = GetFloat(node, "cracks", 0.4f);
        var film = GetFloat(node, "film", 0.5f);
        var sag = GetFloat(node, "sag", 0.0f);
        var seed = GetSeed(node, "seed", 0u);

        var num = PatinaMasonryMath.FillJointsPlanNumbers(sizeTexels, fill, grainTexels, res);
        var p = new PatinaFillJointsParamsGpu
        {
            Size = sizeTexels,
            Smear = smear,
            Shrunk = shrunk,
            Sandy = sandy,
            Cracks = cracks,
            Film = film,
            Sag = sag,
            Level = num.Level,
            Coarse = num.Coarse,
            F = num.F,
            Grains = num.Grains,
            Seed = seed,
            HasConstStones = inStones.IsConst ? 1u : 0u,
            ConstStones = inStones.IsConst ? inStones.ConstValue.Scalar : 0.0f,
        };

        PooledTex? near = null;
        PooledTex? reach = null;
        PooledTex? soft = null;
        PooledTex? dst = null;
        PooledTex? more = null;
        PooledTex? one = null;
        PooledTex? tight = null;
        PooledTex? wide = null;

        try
        {
            soft = texturePool.Acquire(Format.R32_Float, res, res);
            dst = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            more = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            one = texturePool.Acquire(Format.R32_Float, res, res);
            tight = texturePool.Acquire(Format.R32_Float, res, res);
            wide = texturePool.Acquire(Format.R32_Float, res, res);
            (near, reach) = EmitNear(cmd, slice, plan.Seed, plan.Wrap, res, inPieces.Resource!, inPieces.Srv, box: false);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, inStones, soft.Resource, soft.Uav, Format.R32_Float, 1u, sizeTexels / 14.0f);

            if (!inStones.IsConst) inStones.Resource!.Transition(cmd, ResourceStates.NonPixelShaderResource);
            inPieces.Resource!.Transition(cmd, ResourceStates.NonPixelShaderResource);
            near.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            soft.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, dst.Resource);
            TransitionForWrite(cmd, more.Resource);

            DispatchCompute(
                cmd, slice, fillJointsFillPso!, res, res, plan.Seed, plan.Wrap, p,
                input0: inStones.IsConst ? BindlessSrv.InvalidIndex : inStones.Srv.Index,
                input1: inPieces.Srv.Index,
                input2: near.Srv.Index,
                input3: soft.Srv.Index,
                output0: dst.Uav.Index,
                output1: more.Uav.Index);

            dst.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, one.Resource);
            DispatchCompute(
                cmd, slice, fillJointsPickPso!, res, res, plan.Seed, plan.Wrap, 0u,
                input0: dst.Srv.Index,
                output0: one.Uav.Index);

            var oneIn = new ResolvedInput(false, default, one.Resource, one.Srv, PatinaFieldType.Gray);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, oneIn, tight.Resource, tight.Uav, Format.R32_Float, 1u, sizeTexels / 88.0f);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, oneIn, wide.Resource, wide.Uav, Format.R32_Float, 1u, sizeTexels / 13.5f);

            dst.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            more.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            tight.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            wide.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);

            var outH = outputs["height"];
            var outStone = outputs["stone"];
            var outTone = outputs["tone"];
            var outFilm = outputs["film"];
            var outHoles = outputs["holes"];
            var outFill = outputs["fill"];
            TransitionForWrite(cmd, outH.Resource);
            TransitionForWrite(cmd, outStone.Resource);
            TransitionForWrite(cmd, outTone.Resource);
            TransitionForWrite(cmd, outFilm.Resource);
            TransitionForWrite(cmd, outHoles.Resource);
            TransitionForWrite(cmd, outFill.Resource);

            DispatchCompute(
                cmd, slice, fillJointsOutPso!, res, res, plan.Seed, plan.Wrap, 0u,
                input0: dst.Srv.Index,
                input1: more.Srv.Index,
                input2: tight.Srv.Index,
                input3: wide.Srv.Index,
                output0: outH.Uav.Index,
                output1: outStone.Uav.Index,
                output2: outTone.Uav.Index,
                output3: outFilm.Uav.Index,
                output4: outHoles.Uav.Index,
                output5: outFill.Uav.Index);
        }
        finally
        {
            ReleaseIfNonNull(reach);
            ReleaseIfNonNull(near);
            ReleaseIfNonNull(wide);
            ReleaseIfNonNull(tight);
            ReleaseIfNonNull(one);
            ReleaseIfNonNull(more);
            ReleaseIfNonNull(dst);
            ReleaseIfNonNull(soft);
        }
    }

    private void DispatchBricks(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var hasId = inputs.TryGetValue("id", out var inId) && !inId.IsConst;
        if (hasId) TransitionForRead(cmd, inId);

        var (countX, countY) = GetIntVec2(node, "count", 8, 24);
        var bondName = GetString(node, "bond", "running");
        var bondIdx = Array.IndexOf(BrickBonds, bondName);
        if (bondIdx < 0)
        {
            throw new PatinaIrException($"Node '{node.Id}' (type '{node.Type}'): unknown bond '{bondName}'.");
        }

        var sizeParam = GetFloat(node, "size", 0.06f);
        var sizeTexels = PatinaMasonryMath.BricksCourseTexels(hasId, sizeParam, countY, res);
        var f = PatinaMasonryMath.BricksFrequency(sizeTexels, res);

        var p = new PatinaBricksParamsGpu
        {
            CountX = countX,
            CountY = countY,
            Bond = (uint)bondIdx,
            Given = hasId ? 1u : 0u,
            Size = sizeTexels,
            Joint = GetFloat(node, "joint", 0.006f) * res,
            Variety = GetFloat(node, "variety", 0.6f),
            Chips = GetFloat(node, "chips", 0.35f),
            Torn = GetFloat(node, "torn", 0.0f),
            Creased = GetFloat(node, "creased", 0.0f),
            Pits = GetFloat(node, "pits", 0.3f),
            Spots = GetFloat(node, "spots", 0.0f),
            Spalled = GetFloat(node, "spalled", 0.0f),
            Worn = GetFloat(node, "worn", 0.05f),
            Recess = GetFloat(node, "recess", 0.35f),
            Hollow = GetFloat(node, "hollow", 0.4f),
            Smear = GetFloat(node, "smear", 0.1f),
            Aged = GetFloat(node, "aged", 0.3f),
            Seed = GetSeed(node, "seed", 0u),
            F = f,
        };

        PooledTex? near = null;
        PooledTex? reach = null;
        PooledTex? raw = null;
        PooledTex? more = null;
        PooledTex? grain = null;
        PooledTex? number = null;
        PooledTex? mask = null;
        PooledTex? wide = null;
        PooledTex? tight = null;

        try
        {
            raw = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            more = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            grain = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            number = texturePool.Acquire(Format.R32_UInt, res, res);
            mask = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            wide = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            tight = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            if (hasId)
            {
                (near, reach) = EmitNear(cmd, slice, plan.Seed, plan.Wrap, res, inId.Resource!, inId.Srv, box: true);
                near.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                reach.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            }

            TransitionForWrite(cmd, raw.Resource);
            TransitionForWrite(cmd, more.Resource);
            TransitionForWrite(cmd, grain.Resource);
            TransitionForWrite(cmd, number.Resource);

            DispatchCompute(
                cmd, slice, bricksFacePso!, res, res, plan.Seed, plan.Wrap, p,
                input0: hasId ? inId.Srv.Index : BindlessSrv.InvalidIndex,
                input1: near is not null ? near.Srv.Index : BindlessSrv.InvalidIndex,
                input2: reach is not null ? reach.Srv.Index : BindlessSrv.InvalidIndex,
                output0: raw.Uav.Index,
                output1: more.Uav.Index,
                output2: grain.Uav.Index,
                output3: number.Uav.Index);

            raw.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, mask.Resource);
            DispatchCompute(
                cmd, slice, bricksMaskPso!, res, res, plan.Seed, plan.Wrap, p,
                input0: raw.Srv.Index,
                output0: mask.Uav.Index);

            var maskIn = new ResolvedInput(false, default, mask.Resource, mask.Srv, PatinaFieldType.Color);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, maskIn, wide.Resource, wide.Uav, Format.R32G32B32A32_Float, 4u, 0.32f * sizeTexels / 7.0f);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, maskIn, tight.Resource, tight.Uav, Format.R32G32B32A32_Float, 4u, 0.12f * sizeTexels / 7.0f);

            raw.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            more.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            grain.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            number.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            wide.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            tight.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);

            var outUavs = new uint[BricksBedOutputs.Length];
            for (var i = 0; i < BricksBedOutputs.Length; i++)
            {
                var o = outputs[BricksBedOutputs[i]];
                TransitionForWrite(cmd, o.Resource);
                outUavs[i] = o.Uav.Index;
            }

            DispatchCompute(
                cmd, slice, bricksBedPso!, res, res, plan.Seed, plan.Wrap, p,
                input0: raw.Srv.Index,
                input1: more.Srv.Index,
                input2: grain.Srv.Index,
                input3: number.Srv.Index,
                input4: wide.Srv.Index,
                input5: tight.Srv.Index,
                output0: outUavs[0],
                output1: outUavs[1],
                output2: outUavs[2],
                output3: outUavs[3],
                output4: outUavs[4],
                output5: outUavs[5],
                output6: outUavs[6],
                output7: outUavs[7],
                output8: outUavs[8],
                output9: outUavs[9],
                output10: outUavs[10],
                output11: outUavs[11],
                output12: outUavs[12]);
        }
        finally
        {
            ReleaseIfNonNull(reach);
            ReleaseIfNonNull(near);
            ReleaseIfNonNull(tight);
            ReleaseIfNonNull(wide);
            ReleaseIfNonNull(mask);
            ReleaseIfNonNull(number);
            ReleaseIfNonNull(grain);
            ReleaseIfNonNull(more);
            ReleaseIfNonNull(raw);
        }
    }

    private void DispatchAggregate(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var hasGone = inputs.TryGetValue("gone", out var inGone);
        var hasExpose = inputs.TryGetValue("expose", out var inExpose);
        if (hasGone) TransitionForRead(cmd, inGone);
        if (hasExpose) TransitionForRead(cmd, inExpose);

        var sizeFrac = GetFloat(node, "size", 0.012f);
        var smallestFrac = GetFloat(node, "smallest", 0.004f);
        var amount = GetFloat(node, "amount", 0.9f);
        var large = GetFloat(node, "large", 0.5f);
        var proud = GetFloat(node, "proud", 0.4f);
        var angular = GetFloat(node, "angular", 1.0f);
        var rough = GetFloat(node, "rough", 0.5f);
        var depth = GetFloat(node, "depth", 1.0f);
        var seed = GetSeed(node, "seed", 0u);

        uint constFlags = 0u;
        if (hasGone && inGone.IsConst) constFlags |= 1u;
        if (hasExpose && inExpose.IsConst) constFlags |= 2u;

        var goneSrv = hasGone && !inGone.IsConst ? inGone.Srv.Index : BindlessSrv.InvalidIndex;
        var exposeSrv = hasExpose && !inExpose.IsConst ? inExpose.Srv.Index : BindlessSrv.InvalidIndex;

        var levels = PatinaMasonryMath.AggregateSizes(sizeFrac, smallestFrac, amount, large, res);

        PooledTex? stateA = null;
        PooledTex? identA = null;
        PooledTex? stateB = null;
        PooledTex? identB = null;

        try
        {
            stateA = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            identA = texturePool.Acquire(Format.R32_UInt, res, res);
            stateB = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            identB = texturePool.Acquire(Format.R32_UInt, res, res);
            TransitionForWrite(cmd, stateA.Resource);
            TransitionForWrite(cmd, identA.Resource);
            DispatchCompute(
                cmd, slice, aggregateStartPso!, res, res, plan.Seed, plan.Wrap, 0u,
                output0: stateA.Uav.Index,
                output1: identA.Uav.Index);

            foreach (var lv in levels)
            {
                stateA.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                identA.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                TransitionForWrite(cmd, stateB.Resource);
                TransitionForWrite(cmd, identB.Resource);

                var layP = new PatinaAggregateParamsGpu
                {
                    Size = sizeFrac * res,
                    Smallest = smallestFrac * res,
                    Radius = lv.Radius,
                    Share = lv.Share,
                    Proud = proud,
                    Angular = angular,
                    Rough = rough,
                    Depth = depth,
                    Cells = lv.Cells,
                    First = lv.First,
                    Level = lv.Level,
                    Seed = seed,
                    HasGone = hasGone ? 1u : 0u,
                    HasExpose = hasExpose ? 1u : 0u,
                    ConstFlags = constFlags,
                    ConstGone = hasGone && inGone.IsConst ? inGone.ConstValue.Scalar : 0.0f,
                    ConstExpose = hasExpose && inExpose.IsConst ? inExpose.ConstValue.Scalar : 0.0f,
                };

                DispatchCompute(
                    cmd, slice, aggregateLayPso!, res, res, plan.Seed, plan.Wrap, layP,
                    input0: stateA.Srv.Index,
                    input1: identA.Srv.Index,
                    input2: goneSrv,
                    input3: exposeSrv,
                    output0: stateB.Uav.Index,
                    output1: identB.Uav.Index);

                (stateA, stateB) = (stateB, stateA);
                (identA, identB) = (identB, identA);
            }

            stateA.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            identA.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);

            var outH = outputs["height"];
            var outId = outputs["id"];
            var outStone = outputs["stone"];
            var outHole = outputs["hole"];
            TransitionForWrite(cmd, outH.Resource);
            TransitionForWrite(cmd, outId.Resource);
            TransitionForWrite(cmd, outStone.Resource);
            TransitionForWrite(cmd, outHole.Resource);

            var outP = new PatinaAggregateParamsGpu
            {
                Size = sizeFrac * res,
                Smallest = smallestFrac * res,
                Proud = proud,
                Angular = angular,
                Rough = rough,
                Depth = depth,
                Seed = seed,
                HasGone = hasGone ? 1u : 0u,
                HasExpose = hasExpose ? 1u : 0u,
                ConstFlags = constFlags,
                ConstGone = hasGone && inGone.IsConst ? inGone.ConstValue.Scalar : 0.0f,
                ConstExpose = hasExpose && inExpose.IsConst ? inExpose.ConstValue.Scalar : 0.0f,
            };

            DispatchCompute(
                cmd, slice, aggregateOutPso!, res, res, plan.Seed, plan.Wrap, outP,
                input0: stateA.Srv.Index,
                input1: identA.Srv.Index,
                input2: goneSrv,
                input3: exposeSrv,
                output0: outH.Uav.Index,
                output1: outId.Uav.Index,
                output2: outStone.Uav.Index,
                output3: outHole.Uav.Index);
        }
        finally
        {
            ReleaseIfNonNull(identB);
            ReleaseIfNonNull(stateB);
            ReleaseIfNonNull(identA);
            ReleaseIfNonNull(stateA);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaMasonryParamsGpu
    {
        public int CountX;
        public int CountY;
        public uint Style;
        public float Origin;
        public float RowOffset;
        public float CourseVar;
        public float LengthVar;
        public float Gap;
        public float Rounding;
        public float Uneven;
        public float Wear;
        public float HeightVar;
        public uint Seed;
        public int F;
        public float C;
        public uint Given;
        public uint HasBack;
        public uint HasConstBack;
        public float ConstBack;
        public float Mortar;
        public float HalfGap;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaStoneFacesParamsGpu
    {
        public float Size;
        public float Proud;
        public float Uneven;
        public float Broken;
        public float Rough;
        public float Layered;
        public float Pitted;
        public float Ragged;
        public float Worn;
        public float Cracks;
        public float Joint;
        public uint Seed;
        public int F;
        public int F7;
        public uint HasBedding;
        public uint HasOut;
        public uint ConstFlags;
        public float ConstBedding;
        public float ConstOut;
        public float Smallest;
        public float Narrowest;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaFillJointsParamsGpu
    {
        public float Size;
        public float Smear;
        public float Shrunk;
        public float Sandy;
        public float Cracks;
        public float Film;
        public float Sag;
        public float Level;
        public float Coarse;
        public int F;
        public int Grains;
        public uint Seed;
        public uint HasConstStones;
        public float ConstStones;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaBricksParamsGpu
    {
        public int CountX;
        public int CountY;
        public uint Bond;
        public uint Given;
        public float Size;
        public float Joint;
        public float Variety;
        public float Chips;
        public float Torn;
        public float Creased;
        public float Pits;
        public float Spots;
        public float Spalled;
        public float Worn;
        public float Recess;
        public float Hollow;
        public float Smear;
        public float Aged;
        public uint Seed;
        public int F;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaAggregateParamsGpu
    {
        public float Size;
        public float Smallest;
        public float Radius;
        public float Share;
        public float Proud;
        public float Angular;
        public float Rough;
        public float Depth;
        public int Cells;
        public uint First;
        public uint Level;
        public uint Seed;
        public uint HasGone;
        public uint HasExpose;
        public uint ConstFlags;
        public float ConstGone;
        public float ConstExpose;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }
}

internal readonly record struct FillJointsPlanNumbers(int F, int Grains, float Coarse, float Level);

internal readonly record struct AggregateLevel(float Radius, float Share, int Cells, uint First, uint Level);

internal static class PatinaMasonryMath
{
    public const float StoneCrumbSize = 0.2f;

    public static float MasonryUnitLength(int countX, int countY, float gapTexels, int width, int height)
    {
        var small = 0.5 * Math.Min((double)width / countX, (double)height / countY);
        return (float)(0.365 * Math.Sqrt(small * Math.Min(Math.Max(gapTexels, 0.1 * small), 0.6 * small)));
    }

    public static int MasonryCells(int countX, int countY, float gapTexels, int width, int height)
    {
        var c = MasonryUnitLength(countX, countY, gapTexels, width, height);
        return Math.Clamp((int)Math.Round(width / (15.4 * c)), 2, 64);
    }

    public static (int F, int F7) StoneFacesCells(float sizeTexels, int width)
    {
        var u = Math.Max((double)sizeTexels, 1e-3) / 11.0;
        var f = Math.Clamp((int)(width / (8.0 * u) + 0.5), 2, 256);
        var f7 = Math.Clamp((int)(width / (7.0 * u) + 0.5), 2, 256);
        return (f, f7);
    }

    public static FillJointsPlanNumbers FillJointsPlanNumbers(float sizeTexels, float fill, float grainTexels, int width)
    {
        var u = Math.Max((double)sizeTexels, 1e-3) / 11.0;
        var grains = Math.Clamp((int)(width / Math.Max((double)grainTexels, 1e-6) + 0.5), 8, 1024);
        var f = Math.Clamp((int)(width / (16.0 * u) + 0.5), 1, 64);
        var coarse = (float)(width / (double)grains / u * 16.0);
        var level = 5.0f + 60.0f * (fill - 0.5f);
        return new FillJointsPlanNumbers(f, grains, coarse, level);
    }

    public static float BricksCourseTexels(bool hasId, float sizeParam, int countY, int height) =>
        hasId ? sizeParam * height : height / (float)countY;

    public static int BricksFrequency(float sizeTexels, int width) =>
        Math.Max((int)Math.Round(width / (double)sizeTexels), 1);

    public static List<AggregateLevel> AggregateSizes(
        float sizeFrac,
        float smallestFrac,
        float amount,
        float large,
        int width)
    {
        const double Step = 0.72;
        const double Cell = 1.8;
        const int Tries = 3;

        var small = Math.Min((double)smallestFrac, sizeFrac);
        var last = Math.Max((int)Math.Floor(Math.Log(sizeFrac / small) / -Math.Log(Step) + 0.5), 0);
        var levels = new List<AggregateLevel>();
        uint first = 1u;

        for (var k = 0; k <= last; k++)
        {
            var radius = 0.5 * sizeFrac * Math.Pow(small / sizeFrac, k / (double)Math.Max(last, 1));
            var share = amount * (large + (1.0 - large) * (last > 0 ? k / (double)last : 1.0));
            var cells = Math.Clamp((int)Math.Round(1.0 / (Cell * radius)), 3, 2048);
            for (var t = 0; t < Tries; t++)
            {
                if (radius * width >= 0.35)
                {
                    levels.Add(new AggregateLevel(
                        Radius: (float)(radius * width),
                        Share: (float)share,
                        Cells: cells,
                        First: first,
                        Level: (uint)(k * Tries + t)));
                }
                first += (uint)(cells * cells);
            }
        }

        return levels;
    }
}
