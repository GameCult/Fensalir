using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12.Patina;

public sealed unsafe partial class PatinaMaterialEvaluator
{
    private ID3D12PipelineState? anisoNoisePso;
    private ID3D12PipelineState? palettePso;
    private ID3D12PipelineState? curvatureCombinePso;
    private ID3D12PipelineState? cavityCombinePso;
    private ID3D12PipelineState? waterFallPso;
    private ID3D12PipelineState? waterStainsPso;
    private ID3D12PipelineState? crackSeedPso;
    private ID3D12PipelineState? crackBendPso;
    private ID3D12PipelineState? crackOpenPso;
    private ID3D12PipelineState? layoutPso;
    private ID3D12PipelineState? planksPso;
    private ID3D12PipelineState? brokenPlatesStartPso;
    private ID3D12PipelineState? brokenPlatesSizePso;
    private ID3D12PipelineState? brokenPlatesOutPso;
    private ID3D12PipelineState? castConcretePso;

    partial void RegisterFiltersHandlers(DxcShaderCompiler compiler, string dir)
    {
        anisoNoisePso = CreatePso(compiler, dir, "PatinaAnisoNoise.cs.hlsl", "main", "Patina.AnisoNoise");
        palettePso = CreatePso(compiler, dir, "PatinaPalette.cs.hlsl", "main", "Patina.Palette");
        curvatureCombinePso = CreatePso(compiler, dir, "PatinaCurvatureCavity.cs.hlsl", "CurvatureCombine", "Patina.CurvatureCombine");
        cavityCombinePso = CreatePso(compiler, dir, "PatinaCurvatureCavity.cs.hlsl", "CavityCombine", "Patina.CavityCombine");
        waterFallPso = CreatePso(compiler, dir, "PatinaWaterStains.cs.hlsl", "WaterFall", "Patina.WaterFall");
        waterStainsPso = CreatePso(compiler, dir, "PatinaWaterStains.cs.hlsl", "WaterStains", "Patina.WaterStains");
        crackSeedPso = CreatePso(compiler, dir, "PatinaCrackOpen.cs.hlsl", "CrackSeed", "Patina.CrackSeed");
        crackBendPso = CreatePso(compiler, dir, "PatinaCrackOpen.cs.hlsl", "CrackBend", "Patina.CrackBend");
        crackOpenPso = CreatePso(compiler, dir, "PatinaCrackOpen.cs.hlsl", "CrackOpen", "Patina.CrackOpen");
        layoutPso = CreatePso(compiler, dir, "PatinaLayout.cs.hlsl", "main", "Patina.Layout");
        planksPso = CreatePso(compiler, dir, "PatinaPlanks.cs.hlsl", "main", "Patina.Planks");
        brokenPlatesStartPso = CreatePso(compiler, dir, "PatinaBrokenPlates.cs.hlsl", "Start", "Patina.BrokenPlatesStart");
        brokenPlatesSizePso = CreatePso(compiler, dir, "PatinaBrokenPlates.cs.hlsl", "Size", "Patina.BrokenPlatesSize");
        brokenPlatesOutPso = CreatePso(compiler, dir, "PatinaBrokenPlates.cs.hlsl", "Out", "Patina.BrokenPlatesOut");
        castConcretePso = CreatePso(compiler, dir, "PatinaCastConcrete.cs.hlsl", "main", "Patina.CastConcrete");

        stepHandlers["aniso_noise"] = DispatchAnisoNoise;
        stepHandlers["palette"] = DispatchPalette;
        stepHandlers["curvature"] = DispatchCurvature;
        stepHandlers["cavity"] = DispatchCavity;
        stepHandlers["water_stains"] = DispatchWaterStains;
        stepHandlers["crack_open"] = DispatchCrackOpen;
        stepHandlers["layout"] = DispatchLayout;
        stepHandlers["planks"] = DispatchPlanks;
        stepHandlers["broken_plates"] = DispatchBrokenPlates;
        stepHandlers["cast_concrete"] = DispatchCastConcrete;
    }

    private void DispatchAnisoNoise(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var out0 = outputs["out"];
        TransitionForWrite(cmd, out0.Resource);

        var (sx, sy) = GetIntVec2(node, "scale", 4, 64);
        var p = new PatinaAnisoNoiseParamsGpu
        {
            ScaleX = sx,
            ScaleY = sy,
            Octaves = GetInt(node, "octaves", 2),
            Gain = GetFloat(node, "gain", 0.5f),
            Seed = GetSeed(node, "seed", 0u),
        };

        DispatchCompute(
            cmd, slice, anisoNoisePso!, plan.Resolution, plan.Resolution, plan.Seed, plan.Wrap, p,
            output0: out0.Uav.Index);
    }

    private void DispatchPalette(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var hasId = inputs.TryGetValue("id", out var inId) && !inId.IsConst;
        if (hasId) TransitionForRead(cmd, inId);

        var outColor = outputs["color"];
        var outPick = outputs["pick"];
        TransitionForWrite(cmd, outColor.Resource);
        TransitionForWrite(cmd, outPick.Resource);

        var res = plan.Resolution;
        var stops = ParseColorStops(node, "colors");
        var blend = GetFloat(node, "blend", 0.5f);
        var detail = GetFloat(node, "detail", 0.9f);
        var sizeTexels = GetFloat(node, "size", 0.15f) * res;
        var grainTexels = GetFloat(node, "grain", 0.0015f) * res;

        var table = PatinaFiltersMath.BuildPaletteTable(stops, blend);
        if (table.Length == 0 || table.Length > 16)
        {
            throw new PatinaIrException(
                $"Node '{node.Id}' (type '{node.Type}'): palette supports 1..16 colors, got {table.Length}.");
        }
        var tableSrv = slice.WriteStructuredTable<Vector4>(table);
        var (gain, norm) = PatinaFiltersMath.PaletteOctaveGain(detail);
        var (grains, single) = PatinaFiltersMath.PaletteGrainCells(grainTexels, res);
        var cells = PatinaFiltersMath.PaletteBaseFrequency(sizeTexels, res);

        var p = new PatinaPaletteParamsGpu
        {
            Pieces = GetFloat(node, "pieces", 0.8f),
            Gain = gain,
            Norm = norm,
            Blend = blend,
            Seed = GetSeed(node, "seed", 0u),
            Cells = cells,
            Grains = grains,
            Single = single,
            Speckle = GetFloat(node, "speckle", 0.25f),
            HasId = hasId ? 1u : 0u,
            TableCount = (uint)table.Length,
        };

        DispatchCompute(
            cmd, slice, palettePso!, res, res, plan.Seed, plan.Wrap, p,
            tableSrv: tableSrv,
            input0: hasId ? inId.Srv.Index : BindlessSrv.InvalidIndex,
            output0: outColor.Uav.Index,
            output1: outPick.Uav.Index);
    }

    private void DispatchCurvature(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var inH = inputs["height"];
        TransitionForRead(cmd, inH);

        var radiusTexels = GetFloat(node, "radius", 0.01f) * res;
        PooledTex? b0 = null;
        PooledTex? b1 = null;
        PooledTex? b2 = null;
        try
        {
            b0 = texturePool.Acquire(Format.R32_Float, res, res);
            b1 = texturePool.Acquire(Format.R32_Float, res, res);
            b2 = texturePool.Acquire(Format.R32_Float, res, res);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, inH, b0.Resource, b0.Uav, Format.R32_Float, 1u, radiusTexels);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, inH, b1.Resource, b1.Uav, Format.R32_Float, 1u, radiusTexels * 0.5f);
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, inH, b2.Resource, b2.Uav, Format.R32_Float, 1u, radiusTexels * 0.25f);

            b0.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            b1.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            b2.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);

            var outConvex = outputs["convex"];
            var outConcave = outputs["concave"];
            var outSigned = outputs["signed"];
            TransitionForWrite(cmd, outConvex.Resource);
            TransitionForWrite(cmd, outConcave.Resource);
            TransitionForWrite(cmd, outSigned.Resource);

            var p = new PatinaCurvatureCavityParamsGpu
            {
                Strength = GetFloat(node, "strength", 20.0f),
                ConstH = inH.IsConst ? inH.ConstValue.Scalar : 0.0f,
                HasConstH = inH.IsConst ? 1u : 0u,
            };

            DispatchCompute(
                cmd, slice, curvatureCombinePso!, res, res, plan.Seed, plan.Wrap, p,
                input0: inH.IsConst ? BindlessSrv.InvalidIndex : inH.Srv.Index,
                input1: b0.Srv.Index,
                input2: b1.Srv.Index,
                input3: b2.Srv.Index,
                output0: outConvex.Uav.Index,
                output1: outConcave.Uav.Index,
                output2: outSigned.Uav.Index);
        }
        finally
        {
            ReleaseIfNonNull(b2);
            ReleaseIfNonNull(b1);
            ReleaseIfNonNull(b0);
        }
    }

    private void DispatchCavity(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var inH = inputs["height"];
        TransitionForRead(cmd, inH);

        var radiusTexels = GetFloat(node, "radius", 0.01f) * res;
        var b = texturePool.Acquire(Format.R32_Float, res, res);
        try
        {
            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, inH, b.Resource, b.Uav, Format.R32_Float, 1u, radiusTexels);
            b.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);

            var out0 = outputs["out"];
            TransitionForWrite(cmd, out0.Resource);

            var p = new PatinaCurvatureCavityParamsGpu
            {
                Strength = GetFloat(node, "strength", 10.0f),
                ConstH = inH.IsConst ? inH.ConstValue.Scalar : 0.0f,
                HasConstH = inH.IsConst ? 1u : 0u,
            };

            DispatchCompute(
                cmd, slice, cavityCombinePso!, res, res, plan.Seed, plan.Wrap, p,
                input0: inH.IsConst ? BindlessSrv.InvalidIndex : inH.Srv.Index,
                input1: b.Srv.Index,
                output0: out0.Uav.Index);
        }
        finally
        {
            texturePool.Release(b);
        }
    }

    private void DispatchWaterStains(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var hasSource = inputs.TryGetValue("source", out var inSource);
        var hasAmount = inputs.TryGetValue("amount", out var inAmount);
        var hasSurface = inputs.TryGetValue("surface", out var inSurface);

        if (hasSource) TransitionForRead(cmd, inSource);
        if (hasAmount) TransitionForRead(cmd, inAmount);
        if (hasSurface) TransitionForRead(cmd, inSurface);

        var lengthTexels = GetFloat(node, "length", 0.35f) * res;
        var widthTexels = GetFloat(node, "width", 0.055f) * res;
        var speckTexels = GetFloat(node, "speck", 0.012f) * res;
        var strength = GetFloat(node, "strength", 0.7f);
        var streaky = GetFloat(node, "streaky", 0.5f);
        var uneven = GetFloat(node, "uneven", 0.5f);
        var grain = GetFloat(node, "grain", 0.5f);
        var wander = GetFloat(node, "wander", 0.3f);
        var seed = GetSeed(node, "seed", 0u);

        var num = PatinaFiltersMath.WaterStainsPlan(
            widthTexels, lengthTexels, speckTexels, streaky, uneven, grain, res, res);

        uint constFlags = 0u;
        if (hasSource && inSource.IsConst) constFlags |= 1u;
        if (hasAmount && inAmount.IsConst) constFlags |= 2u;
        if (hasSurface && inSurface.IsConst) constFlags |= 4u;

        PooledTex? fallA = null;
        PooledTex? fallB = null;
        try
        {
            if (hasSource)
            {
                fallA = texturePool.Acquire(Format.R32_Float, res, res);
                fallB = texturePool.Acquire(Format.R32_Float, res, res);

                var step = 0;
                while (step < res)
                {
                    var dst = fallB!;
                    TransitionForWrite(cmd, dst.Resource);

                    var fallP = new PatinaWaterStainsParamsGpu
                    {
                        SpreadX = num.SpreadX,
                        SpreadY = num.SpreadY,
                        LengthTexels = lengthTexels,
                        WidthTexels = widthTexels,
                        SpeckTexels = speckTexels,
                        Strength = strength,
                        Streaky = streaky,
                        Uneven = uneven,
                        Grain = grain,
                        Wander = wander,
                        Step = step,
                        F = num.F,
                        Ly = num.Ly,
                        G = num.G,
                        Seed = seed,
                        HasSource = 1u,
                        ConstFlags = constFlags,
                        ConstSrc = inSource.IsConst ? inSource.ConstValue.Scalar : 0.0f,
                    };

                    var srcSrv = step == 0
                        ? (inSource.IsConst ? BindlessSrv.InvalidIndex : inSource.Srv.Index)
                        : fallA!.Srv.Index;
                    if (step > 0)
                    {
                        fallA!.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                    }

                    DispatchCompute(
                        cmd, slice, waterFallPso!, res, res, plan.Seed, plan.Wrap, fallP,
                        input0: srcSrv,
                        output0: dst.Uav.Index);

                    (fallA, fallB) = (fallB, fallA);
                    step = step == 0 ? 1 : step * 2;
                }

                fallA!.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            }

            var outOut = outputs["out"];
            var outGrowth = outputs["growth"];
            var outWet = outputs["wet"];
            TransitionForWrite(cmd, outOut.Resource);
            TransitionForWrite(cmd, outGrowth.Resource);
            TransitionForWrite(cmd, outWet.Resource);

            var stainP = new PatinaWaterStainsParamsGpu
            {
                SpreadX = num.SpreadX,
                SpreadY = num.SpreadY,
                LengthTexels = lengthTexels,
                WidthTexels = widthTexels,
                SpeckTexels = speckTexels,
                Strength = strength,
                Streaky = streaky,
                Uneven = uneven,
                Grain = grain,
                Wander = wander,
                Step = 0,
                F = num.F,
                Ly = num.Ly,
                G = num.G,
                Seed = seed,
                HasSource = hasSource ? 1u : 0u,
                HasAmount = hasAmount ? 1u : 0u,
                HasSurface = hasSurface ? 1u : 0u,
                ConstFlags = constFlags,
                ConstAmount = hasAmount && inAmount.IsConst ? inAmount.ConstValue.Scalar : 0.0f,
                ConstSurface = hasSurface && inSurface.IsConst ? inSurface.ConstValue.Scalar : 0.0f,
            };

            DispatchCompute(
                cmd, slice, waterStainsPso!, res, res, plan.Seed, plan.Wrap, stainP,
                input0: hasSource ? fallA!.Srv.Index : BindlessSrv.InvalidIndex,
                input1: hasAmount && !inAmount.IsConst ? inAmount.Srv.Index : BindlessSrv.InvalidIndex,
                input2: hasSurface && !inSurface.IsConst ? inSurface.Srv.Index : BindlessSrv.InvalidIndex,
                output0: outOut.Uav.Index,
                output1: outGrowth.Uav.Index,
                output2: outWet.Uav.Index);
        }
        finally
        {
            if (fallB is not null) texturePool.Release(fallB);
            if (fallA is not null) texturePool.Release(fallA);
        }
    }

    private void DispatchCrackOpen(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var inLine = inputs["line"];
        var hasWhere = inputs.TryGetValue("where", out var inWhere);

        TransitionForRead(cmd, inLine);
        if (hasWhere) TransitionForRead(cmd, inWhere);

        var widthTexels = GetFloat(node, "width", 0.004f) * res;
        var crumbTexels = GetFloat(node, "crumb", 0.006f) * res;
        var reachTexels = GetFloat(node, "reach", 0.06f) * res;
        var taperTexels = GetFloat(node, "taper", 0.04f) * res;
        var sFar = MathF.Max(0.5f * taperTexels, 1.0f);

        uint constFlags = 0u;
        if (inLine.IsConst) constFlags |= 1u;
        if (hasWhere && inWhere.IsConst) constFlags |= 2u;

        var p = new PatinaCrackOpenParamsGpu
        {
            WidthTexels = widthTexels,
            ReachTexels = reachTexels,
            CrumbTexels = crumbTexels,
            Web = GetFloat(node, "web", 0.5f),
            Crooked = GetFloat(node, "crooked", 0.5f),
            Rough = GetFloat(node, "rough", 0.5f),
            SFar = sFar,
            Seed = GetSeed(node, "seed", 0u),
            HasWhere = hasWhere ? 1u : 0u,
            ConstFlags = constFlags,
            ConstLine = inLine.IsConst ? inLine.ConstValue.Scalar : 0.0f,
            ConstWhere = hasWhere && inWhere.IsConst ? inWhere.ConstValue.Scalar : 0.0f,
        };

        PooledTex? wide = null;
        PooledTex? far = null;
        PooledTex? a = null;
        PooledTex? b = null;
        PooledTex? bent = null;

        try
        {
            wide = texturePool.Acquire(Format.R32_Float, res, res);
            far = texturePool.Acquire(Format.R32_Float, res, res);
            a = texturePool.Acquire(Format.R32G32_Float, res, res);
            b = texturePool.Acquire(Format.R32G32_Float, res, res);
            bent = texturePool.Acquire(Format.R32G32_Float, res, res);
            TransitionForWrite(cmd, wide.Resource);
            TransitionForWrite(cmd, a.Resource);
            DispatchCompute(
                cmd, slice, crackSeedPso!, res, res, plan.Seed, plan.Wrap, p,
                input0: inLine.IsConst ? BindlessSrv.InvalidIndex : inLine.Srv.Index,
                output0: wide.Uav.Index,
                output1: a.Uav.Index);

            foreach (var step in JfaSteps(res))
            {
                a.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                TransitionForWrite(cmd, b.Resource);
                var jfaP = new PatinaJfaParamsGpu { Step = step };
                DispatchCompute(
                    cmd, slice, jfaStepPso, res, res, plan.Seed, plan.Wrap, jfaP,
                    input0: a.Srv.Index,
                    output0: b.Uav.Index);
                (a, b) = (b, a);
            }

            EmitBlur(cmd, slice, plan.Seed, plan.Wrap, res, inLine, far.Resource, far.Uav, Format.R32_Float, 1u, sFar);

            a.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            wide.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            far.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            TransitionForWrite(cmd, bent.Resource);
            DispatchCompute(
                cmd, slice, crackBendPso!, res, res, plan.Seed, plan.Wrap, p,
                input0: a.Srv.Index,
                input1: wide.Srv.Index,
                input2: far.Srv.Index,
                output0: bent.Uav.Index);

            bent.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            var outOpen = outputs["open"];
            var outChip = outputs["chip"];
            var outGone = outputs["gone"];
            var outHeight = outputs["height"];
            var outDist = outputs["dist"];
            TransitionForWrite(cmd, outOpen.Resource);
            TransitionForWrite(cmd, outChip.Resource);
            TransitionForWrite(cmd, outGone.Resource);
            TransitionForWrite(cmd, outHeight.Resource);
            TransitionForWrite(cmd, outDist.Resource);

            DispatchCompute(
                cmd, slice, crackOpenPso!, res, res, plan.Seed, plan.Wrap, p,
                input0: bent.Srv.Index,
                input1: hasWhere && !inWhere.IsConst ? inWhere.Srv.Index : BindlessSrv.InvalidIndex,
                output0: outOpen.Uav.Index,
                output1: outChip.Uav.Index,
                output2: outGone.Uav.Index,
                output3: outHeight.Uav.Index,
                output4: outDist.Uav.Index);
        }
        finally
        {
            ReleaseIfNonNull(bent);
            ReleaseIfNonNull(b);
            ReleaseIfNonNull(a);
            ReleaseIfNonNull(far);
            ReleaseIfNonNull(wide);
        }
    }

    private void DispatchLayout(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        if (!node.Params.TryGetValue("parts", out var partsObj) || partsObj is not string partsText)
        {
            throw new PatinaIrException($"Node '{node.Id}' (type 'layout'): parameter 'parts' must be a layout string.");
        }

        var units = GetFloat(node, "units", 256.0f);
        var wrapMode = GetString(node, "wrap", "none");
        var edge = GetFloat(node, "edge", 0.25f);
        var rimTexels = GetFloat(node, "rim", 0.004f) * res;

        var table = PatinaFiltersMath.BuildLayoutTable(partsText, units, wrapMode, edge, res, res);
        var tableSrv = table.Length * sizeof(float) * 4 <= 256 * 1024
            ? slice.WriteStructuredTable<Vector4>(table)
            : GetOrUploadLargeTable(cmd, slice, instance, $"{plan.NodeKeys[node.Id]}:layout", () => table);

        var outHeight = outputs["height"];
        var outMask = outputs["mask"];
        var outId = outputs["id"];
        var outEdge = outputs["edge"];
        var outDots = outputs["dots"];
        var outUv = outputs["uv"];
        var outColor = outputs["color"];

        TransitionForWrite(cmd, outHeight.Resource);
        TransitionForWrite(cmd, outMask.Resource);
        TransitionForWrite(cmd, outId.Resource);
        TransitionForWrite(cmd, outEdge.Resource);
        TransitionForWrite(cmd, outDots.Resource);
        TransitionForWrite(cmd, outUv.Resource);
        TransitionForWrite(cmd, outColor.Resource);

        var p = new PatinaLayoutParamsGpu { RimTexels = rimTexels };
        DispatchCompute(
            cmd, slice, layoutPso!, res, res, plan.Seed, plan.Wrap, p,
            tableSrv: tableSrv,
            output0: outHeight.Uav.Index,
            output1: outMask.Uav.Index,
            output2: outId.Uav.Index,
            output3: outEdge.Uav.Index,
            output4: outDots.Uav.Index,
            output5: outUv.Uav.Index,
            output6: outColor.Uav.Index);
    }

    private void DispatchPlanks(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var (cx, cy) = GetIntVec2(node, "count", 2, 8);
        var up = GetString(node, "direction", "x") == "y";
        if (up)
        {
            (cx, cy) = (cy, cx);
        }

        var outHeight = outputs["height"];
        var outId = outputs["id"];
        var outEdge = outputs["edge"];
        var outGap = outputs["gap"];
        var outUv = outputs["uv"];
        var outParity = outputs["parity"];

        TransitionForWrite(cmd, outHeight.Resource);
        TransitionForWrite(cmd, outId.Resource);
        TransitionForWrite(cmd, outEdge.Resource);
        TransitionForWrite(cmd, outGap.Resource);
        TransitionForWrite(cmd, outUv.Resource);
        TransitionForWrite(cmd, outParity.Resource);

        var p = new PatinaPlanksParamsGpu
        {
            CountX = cx,
            CountY = cy,
            LengthVar = GetFloat(node, "length_var", 0.7f),
            WidthVar = GetFloat(node, "width_var", 0.0f),
            StaggerStep = PatinaFiltersMath.PlanksStaggerStep(GetFloat(node, "stagger", 0.0f)),
            Joints = GetBool(node, "joints", true) ? 1u : 0u,
            GapTexels = GetFloat(node, "gap", 0.004f) * res,
            BevelTexels = GetFloat(node, "bevel", 0.006f) * res,
            HeightVar = GetFloat(node, "height_var", 0.25f),
            Seed = GetSeed(node, "seed", 0u),
            Transpose = up ? 1u : 0u,
            Wear = GetFloat(node, "wear", 0.5f),
        };

        DispatchCompute(
            cmd, slice, planksPso!, res, res, plan.Seed, plan.Wrap, p,
            output0: outHeight.Uav.Index,
            output1: outId.Uav.Index,
            output2: outEdge.Uav.Index,
            output3: outGap.Uav.Index,
            output4: outUv.Uav.Index,
            output5: outParity.Uav.Index);
    }

    private void DispatchBrokenPlates(
        ID3D12GraphicsCommandList cmd,
        FrameSlice slice,
        PatinaMaterialInstance instance,
        PatinaPlan plan,
        PatinaIrNode node,
        Dictionary<string, ResolvedInput> inputs,
        Dictionary<string, ResolvedOutput> outputs)
    {
        var res = plan.Resolution;
        var sizeFrac = GetFloat(node, "size", 0.25f);
        var smallestFrac = GetFloat(node, "smallest", 0.008f);
        var stretch = GetFloat(node, "stretch", 2.5f);
        var amount = GetFloat(node, "amount", 0.7f);
        var small = GetFloat(node, "small", 0.5f);

        var levels = PatinaFiltersMath.BrokenPlatesSizes(sizeFrac, smallestFrac, stretch, amount, small, res);
        var angleRad = GetFloat(node, "angle", 270.0f) * (MathF.PI / 180.0f);
        var stray = GetFloat(node, "stray", 0.15f);
        var tilt = GetFloat(node, "tilt", 1.0f);
        var patchy = GetFloat(node, "patchy", 0.7f);
        var ragged = GetFloat(node, "ragged", 0.5f);
        var worn = GetFloat(node, "worn", 0.3f);
        var scars = GetFloat(node, "scars", 0.3f);
        var seed = GetSeed(node, "seed", 0u);

        PooledTex? stateA = null;
        PooledTex? identA = null;
        PooledTex? stateB = null;
        PooledTex? identB = null;
        PooledTex? depthA = null;
        PooledTex? depthB = null;

        try
        {
            stateA = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            identA = texturePool.Acquire(Format.R32_UInt, res, res);
            depthA = texturePool.Acquire(Format.R32G32_Float, res, res);
            stateB = texturePool.Acquire(Format.R32G32B32A32_Float, res, res);
            identB = texturePool.Acquire(Format.R32_UInt, res, res);
            depthB = texturePool.Acquire(Format.R32G32_Float, res, res);
            TransitionForWrite(cmd, stateA.Resource);
            TransitionForWrite(cmd, identA.Resource);
            TransitionForWrite(cmd, depthA.Resource);
            uint dummy = 0u;
            DispatchCompute(
                cmd, slice, brokenPlatesStartPso!, res, res, plan.Seed, plan.Wrap, dummy,
                output0: stateA.Uav.Index,
                output1: identA.Uav.Index,
                output2: depthA.Uav.Index);

            foreach (var lvl in levels)
            {
                stateA.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                identA.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                depthA.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
                TransitionForWrite(cmd, stateB.Resource);
                TransitionForWrite(cmd, identB.Resource);
                TransitionForWrite(cmd, depthB.Resource);

                var sp = new PatinaBrokenPlatesParamsGpu
                {
                    Radius = lvl.Radius,
                    Thick = lvl.Thick,
                    Long = lvl.Long,
                    Angle = angleRad,
                    Stray = stray,
                    Tilt = tilt,
                    Share = lvl.Share,
                    Patchy = patchy,
                    Ragged = ragged,
                    Worn = worn,
                    Scars = lvl.Level != 0u ? scars : 0.0f,
                    Cells = lvl.Cells,
                    Waves = lvl.Waves,
                    Tries = lvl.Tries,
                    First = lvl.First,
                    Level = lvl.Level,
                    Seed = seed,
                };

                DispatchCompute(
                    cmd, slice, brokenPlatesSizePso!, res, res, plan.Seed, plan.Wrap, sp,
                    input0: stateA.Srv.Index,
                    input1: identA.Srv.Index,
                    input2: depthA.Srv.Index,
                    output0: stateB.Uav.Index,
                    output1: identB.Uav.Index,
                    output2: depthB.Uav.Index);

                (stateA, stateB) = (stateB, stateA);
                (identA, identB) = (identB, identA);
                (depthA, depthB) = (depthB, depthA);
            }

            stateA.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);
            identA.Resource.Transition(cmd, ResourceStates.NonPixelShaderResource);

            var outHeight = outputs["height"];
            var outId = outputs["id"];
            var outLip = outputs["lip"];
            var outScar = outputs["scar"];
            var outGap = outputs["gap"];
            TransitionForWrite(cmd, outHeight.Resource);
            TransitionForWrite(cmd, outId.Resource);
            TransitionForWrite(cmd, outLip.Resource);
            TransitionForWrite(cmd, outScar.Resource);
            TransitionForWrite(cmd, outGap.Resource);

            DispatchCompute(
                cmd, slice, brokenPlatesOutPso!, res, res, plan.Seed, plan.Wrap, dummy,
                input0: stateA.Srv.Index,
                input1: identA.Srv.Index,
                output0: outHeight.Uav.Index,
                output1: outId.Uav.Index,
                output2: outLip.Uav.Index,
                output3: outScar.Uav.Index,
                output4: outGap.Uav.Index);
        }
        finally
        {
            ReleaseIfNonNull(depthB);
            ReleaseIfNonNull(identB);
            ReleaseIfNonNull(stateB);
            ReleaseIfNonNull(depthA);
            ReleaseIfNonNull(identA);
            ReleaseIfNonNull(stateA);
        }
    }

    private void DispatchCastConcrete(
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
        var hasBroken = inputs.TryGetValue("broken", out var inBroken);
        if (hasDensity) TransitionForRead(cmd, inDensity);
        if (hasBroken) TransitionForRead(cmd, inBroken);

        var (rx, ry) = GetIntVec2(node, "repeat", 3, 3);
        var ties = GetPositions(node, "ties", [(0.5f, 0.5f)]);
        var table = PatinaFiltersMath.BuildCastConcreteTies(ties, rx, ry);
        var tableSrv = slice.WriteStructuredTable<Vector4>(table);

        uint constFlags = 0u;
        if (hasDensity && inDensity.IsConst) constFlags |= 1u;
        if (hasBroken && inBroken.IsConst) constFlags |= 2u;

        var outHeight = outputs["height"];
        var outTone = outputs["tone"];
        var outHoles = outputs["holes"];
        var outTies = outputs["ties"];
        var outDrips = outputs["drips"];
        var outSand = outputs["sand"];
        TransitionForWrite(cmd, outHeight.Resource);
        TransitionForWrite(cmd, outTone.Resource);
        TransitionForWrite(cmd, outHoles.Resource);
        TransitionForWrite(cmd, outTies.Resource);
        TransitionForWrite(cmd, outDrips.Resource);
        TransitionForWrite(cmd, outSand.Resource);

        var p = new PatinaCastConcreteParamsGpu
        {
            SizeTexels = GetFloat(node, "size", 0.0075f) * res,
            Holes = GetFloat(node, "holes", 0.5f),
            Patchy = GetFloat(node, "patchy", 0.5f),
            TieSizeTexels = GetFloat(node, "tie_size", 0.015f) * res,
            JointAt = GetFloat(node, "joint_at", 0.35f),
            Crumbled = GetFloat(node, "crumbled", 0.4f),
            Sandy = GetFloat(node, "sandy", 0.4f),
            Rough = GetFloat(node, "rough", 0.5f),
            Uneven = GetFloat(node, "uneven", 0.5f),
            Cloudy = GetFloat(node, "cloudy", 0.4f),
            Joints = GetInt(node, "joints", 1),
            Seed = GetSeed(node, "seed", 0u),
            HasDensity = hasDensity ? 1u : 0u,
            HasBroken = hasBroken ? 1u : 0u,
            TableCount = (uint)table.Length,
            ConstFlags = constFlags,
            ConstDensity = hasDensity && inDensity.IsConst ? inDensity.ConstValue.Scalar : 0.0f,
            ConstBroken = hasBroken && inBroken.IsConst ? inBroken.ConstValue.Scalar : 0.0f,
        };

        DispatchCompute(
            cmd, slice, castConcretePso!, res, res, plan.Seed, plan.Wrap, p,
            tableSrv: tableSrv,
            input0: hasDensity && !inDensity.IsConst ? inDensity.Srv.Index : BindlessSrv.InvalidIndex,
            input1: hasBroken && !inBroken.IsConst ? inBroken.Srv.Index : BindlessSrv.InvalidIndex,
            output0: outHeight.Uav.Index,
            output1: outTone.Uav.Index,
            output2: outHoles.Uav.Index,
            output3: outTies.Uav.Index,
            output4: outDrips.Uav.Index,
            output5: outSand.Uav.Index);
    }

    private static (int X, int Y) GetIntVec2(PatinaIrNode node, string name, int defX, int defY)
    {
        if (!node.Params.TryGetValue(name, out var val) || val is not IReadOnlyList<object?> arr || arr.Count != 2)
        {
            return (defX, defY);
        }
        return (Convert.ToInt32(arr[0], CultureInfo.InvariantCulture), Convert.ToInt32(arr[1], CultureInfo.InvariantCulture));
    }

    private static bool GetBool(PatinaIrNode node, string name, bool def)
    {
        if (!node.Params.TryGetValue(name, out var val) || val is null)
        {
            return def;
        }
        return val switch
        {
            bool b => b,
            long l => l != 0,
            int i => i != 0,
            _ => def,
        };
    }

    private static IReadOnlyList<(float X, float Y)> GetPositions(
        PatinaIrNode node,
        string name,
        IReadOnlyList<(float X, float Y)> def)
    {
        if (!node.Params.TryGetValue(name, out var val) || val is not IReadOnlyList<object?> list || list.Count == 0)
        {
            return def;
        }

        var result = new List<(float X, float Y)>(list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not IReadOnlyList<object?> pair || pair.Count != 2)
            {
                throw new PatinaIrException($"Node '{node.Id}' (type '{node.Type}'): '{name}[{i}]' must be a 2-element position.");
            }
            var x = (float)PatinaGraph.AsFiniteDouble(pair[0], node.Id, node.Type, $"{name}[{i}][0]");
            var y = (float)PatinaGraph.AsFiniteDouble(pair[1], node.Id, node.Type, $"{name}[{i}][1]");
            result.Add((x, y));
        }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaAnisoNoiseParamsGpu
    {
        public int ScaleX;
        public int ScaleY;
        public int Octaves;
        public float Gain;
        public uint Seed;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaPaletteParamsGpu
    {
        public float Pieces;
        public float Gain;
        public float Norm;
        public float Blend;
        public uint Seed;
        public uint Cells;
        public uint Grains;
        public float Single;
        public float Speckle;
        public uint HasId;
        public uint TableCount;
        public uint Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaCurvatureCavityParamsGpu
    {
        public float Strength;
        public float ConstH;
        public uint HasConstH;
        public uint Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaWaterStainsParamsGpu
    {
        public float SpreadX;
        public float SpreadY;
        public float LengthTexels;
        public float WidthTexels;
        public float SpeckTexels;
        public float Strength;
        public float Streaky;
        public float Uneven;
        public float Grain;
        public float Wander;
        public int Step;
        public int F;
        public int Ly;
        public int G;
        public uint Seed;
        public uint HasSource;
        public uint HasAmount;
        public uint HasSurface;
        public uint ConstFlags;
        public float ConstSrc;
        public float ConstAmount;
        public float ConstSurface;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaCrackOpenParamsGpu
    {
        public float WidthTexels;
        public float ReachTexels;
        public float CrumbTexels;
        public float Web;
        public float Crooked;
        public float Rough;
        public float SFar;
        public uint Seed;
        public uint HasWhere;
        public uint ConstFlags;
        public float ConstLine;
        public float ConstWhere;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaLayoutParamsGpu
    {
        public float RimTexels;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaPlanksParamsGpu
    {
        public int CountX;
        public int CountY;
        public float LengthVar;
        public float WidthVar;
        public uint StaggerStep;
        public uint Joints;
        public float GapTexels;
        public float BevelTexels;
        public float HeightVar;
        public uint Seed;
        public uint Transpose;
        public float Wear;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaBrokenPlatesParamsGpu
    {
        public float Radius;
        public float Thick;
        public float Long;
        public float Angle;
        public float Stray;
        public float Tilt;
        public float Share;
        public float Patchy;
        public float Ragged;
        public float Worn;
        public float Scars;
        public int Cells;
        public int Waves;
        public uint Tries;
        public uint First;
        public uint Level;
        public uint Seed;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaCastConcreteParamsGpu
    {
        public float SizeTexels;
        public float Holes;
        public float Patchy;
        public float TieSizeTexels;
        public float JointAt;
        public float Crumbled;
        public float Sandy;
        public float Rough;
        public float Uneven;
        public float Cloudy;
        public int Joints;
        public uint Seed;
        public uint HasDensity;
        public uint HasBroken;
        public uint TableCount;
        public uint ConstFlags;
        public float ConstDensity;
        public float ConstBroken;
        public uint Pad0;
        public uint Pad1;
    }
}

internal readonly record struct WaterStainsPlanNumbers(int F, int Ly, int G, float SpreadX, float SpreadY);

internal readonly record struct BrokenPlateLevel(
    float Radius,
    float Thick,
    float Long,
    int Cells,
    int Waves,
    uint Tries,
    uint First,
    uint Level,
    float Share);

internal static partial class PatinaFiltersMath
{
    private const int MaxHeadStartCacheEntries = 64;
    private static readonly object HeadStartCacheLock = new();
    private static readonly Dictionary<string, double[]> HeadStartCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> HeadStartCacheLru = new();
    private static readonly Dictionary<string, LinkedListNode<string>> HeadStartCacheNodes = new(StringComparer.Ordinal);

    private static uint Lowbias32(uint v)
    {
        uint x = v;
        x ^= x >> 16;
        x *= 0x7feb352du;
        x ^= x >> 15;
        x *= 0x846ca68bu;
        x ^= x >> 16;
        return x;
    }

    private static uint Hash2(uint s, uint x, uint y) =>
        Lowbias32(Lowbias32(s ^ x) ^ (y * 0x85ebca6bu));

    private static float U01(uint h) => (h >> 8) * (1.0f / 16777216.0f);

    public static double[] PaletteSharesOf(ReadOnlySpan<Vector4> stops)
    {
        var n = stops.Length;
        var shares = new double[n];
        if (n == 1)
        {
            shares[0] = 1.0;
            return shares;
        }

        var even = true;
        for (var i = 0; i < n; i++)
        {
            if (Math.Abs(stops[i].X - i / (double)(n - 1)) > 1e-6)
            {
                even = false;
                break;
            }
        }

        if (even)
        {
            Array.Fill(shares, 1.0 / n);
            return shares;
        }

        var denom = Math.Max(1.0 - stops[0].X, 1e-4);
        for (var i = 0; i < n; i++)
        {
            var nextPos = i + 1 < n ? stops[i + 1].X : 1.0;
            shares[i] = Math.Max(nextPos - stops[i].X, 1e-4) / denom;
        }
        return shares;
    }

    public static double[] PaletteHeadStarts(double[] shares, float blend)
    {
        var roundedBlend = Math.Round((double)blend, 6);
        var key = string.Join(",", shares.Select(s => s.ToString("R", CultureInfo.InvariantCulture))) + "|" +
                  roundedBlend.ToString("R", CultureInfo.InvariantCulture);
        lock (HeadStartCacheLock)
        {
            if (HeadStartCache.TryGetValue(key, out var cached))
            {
                if (HeadStartCacheNodes.TryGetValue(key, out var lruNode) && lruNode != HeadStartCacheLru.Last)
                {
                    HeadStartCacheLru.Remove(lruNode);
                    HeadStartCacheLru.AddLast(lruNode);
                }
                return cached;
            }
        }

        var n = shares.Length;
        const int Samples = 4096;
        var z = new double[Samples * n];
        for (var i = 0; i < Samples; i++)
        {
            for (var k = 0; k < n; k++)
            {
                var d0 = Math.Max((double)U01(Hash2(77u, (uint)i, (uint)(2 * k))), 1e-7);
                var d1 = Math.Max((double)U01(Hash2(77u, (uint)i, (uint)(2 * k + 1))), 1e-7);
                z[i * n + k] = Math.Sqrt(-2.0 * Math.Log(d0)) * Math.Cos(2.0 * Math.PI * d1);
            }
        }

        var warmth = 0.04 + 0.60 * roundedBlend;
        var b = new double[n];
        for (var k = 0; k < n; k++)
        {
            b[k] = Math.Log(shares[k]) * 0.5;
        }

        var w = new double[n];
        var got = new double[n];
        for (var iter = 0; iter < 80; iter++)
        {
            Array.Clear(got);
            for (var i = 0; i < Samples; i++)
            {
                var maxE = double.NegativeInfinity;
                for (var k = 0; k < n; k++)
                {
                    var e = (z[i * n + k] + b[k]) / warmth;
                    w[k] = e;
                    if (e > maxE) maxE = e;
                }

                var sumW = 0.0;
                for (var k = 0; k < n; k++)
                {
                    w[k] = Math.Exp(w[k] - maxE);
                    sumW += w[k];
                }

                for (var k = 0; k < n; k++)
                {
                    got[k] += w[k] / sumW;
                }
            }

            var meanB = 0.0;
            for (var k = 0; k < n; k++)
            {
                var meanGot = got[k] / Samples;
                b[k] += 0.5 * (Math.Log(shares[k]) - Math.Log(Math.Max(meanGot, 1e-6)));
                meanB += b[k];
            }

            meanB /= n;
            for (var k = 0; k < n; k++)
            {
                b[k] -= meanB;
            }
        }

        lock (HeadStartCacheLock)
        {
            if (HeadStartCache.TryGetValue(key, out var existing))
            {
                return existing;
            }
            while (HeadStartCache.Count >= MaxHeadStartCacheEntries && HeadStartCacheLru.First is { } oldest)
            {
                HeadStartCacheLru.RemoveFirst();
                HeadStartCacheNodes.Remove(oldest.Value);
                HeadStartCache.Remove(oldest.Value);
            }
            HeadStartCache[key] = b;
            HeadStartCacheNodes[key] = HeadStartCacheLru.AddLast(key);
        }
        return b;
    }

    public static Vector4[] BuildPaletteTable(ReadOnlySpan<Vector4> stops, float blend)
    {
        var shares = PaletteSharesOf(stops);
        var headStarts = PaletteHeadStarts(shares, blend);
        var table = new Vector4[stops.Length];
        for (var i = 0; i < stops.Length; i++)
        {
            table[i] = new Vector4((float)headStarts[i], stops[i].Y, stops[i].Z, stops[i].W);
        }
        return table;
    }

    public static (float Gain, float Norm) PaletteOctaveGain(float detail)
    {
        var gain = 0.55 + 0.40 * detail;
        var sum = 0.0;
        for (var o = 0; o < 9; o++)
        {
            sum += Math.Pow(gain, 2 * o);
        }
        const double Sigma = 0.2155;
        return ((float)gain, (float)(1.0 / (Sigma * Math.Sqrt(sum))));
    }

    public static (uint Cells, float Single) PaletteGrainCells(float grainTexels, int width)
    {
        if (!float.IsFinite(grainTexels) || grainTexels <= 0.0f || width <= 0)
        {
            return (1u, 0.0f);
        }
        var maxCells = Math.Max(1.0, (double)width * 4.0);
        var cells = Math.Clamp(Math.Floor(width / (double)grainTexels + 0.5), 1.0, maxCells);
        return ((uint)cells, Math.Min(grainTexels, 1.0f));
    }

    public static uint PaletteBaseFrequency(float sizeTexels, int width)
    {
        if (!float.IsFinite(sizeTexels) || sizeTexels <= 0.0f || width <= 0)
        {
            return 1u;
        }
        var maxCells = Math.Max(1.0, (double)width * 4.0);
        var cells = Math.Clamp(Math.Floor(width / ((double)sizeTexels * 2.236068) + 0.5), 1.0, maxCells);
        return (uint)cells;
    }

    public static WaterStainsPlanNumbers WaterStainsPlan(
        float widthTexels,
        float lengthTexels,
        float speckTexels,
        float streaky,
        float uneven,
        float grain,
        int width,
        int height)
    {
        var f = Math.Clamp((int)Math.Floor(width / Math.Max((double)widthTexels, 1e-6) + 0.5), 3, 400);
        var ly = Math.Clamp((int)Math.Floor(0.8 * height / Math.Max((double)lengthTexels, 1e-6) + 0.5), 1, 64);
        var g = Math.Clamp((int)Math.Floor(width / Math.Max((double)speckTexels, 1e-6) + 0.5), 4, 1024);
        var runs = Math.Pow(2.0 * streaky, 2.0) * (0.6 + 0.4 * uneven * uneven);
        var gr = Math.Pow(2.0 * grain, 2.0);
        var sx = (float)Math.Sqrt(4.4 + runs + 0.18 + 0.23 * gr);
        var sy = (float)Math.Sqrt(2.0 + runs + 0.18 + 1.3 * gr);
        return new WaterStainsPlanNumbers(f, ly, g, sx, sy);
    }

    public static uint PlanksStaggerStep(float stagger)
    {
        const int Steps = 1024;
        var s = (int)Math.Round((double)stagger * Steps);
        return (uint)(((s % Steps) + Steps) % Steps);
    }

    public static List<BrokenPlateLevel> BrokenPlatesSizes(
        float sizeFrac,
        float smallestFrac,
        float stretch,
        float amount,
        float small,
        int width)
    {
        var levels = new List<BrokenPlateLevel>();
        uint first = 1u;
        double r = sizeFrac;
        uint k = 0u;
        while (k == 0u || (r >= 0.999 * smallestFrac && r * width > 1.5))
        {
            var lon = Math.Min(Math.Sqrt(stretch), 0.42 / r);
            var n = Math.Max((int)(1.0 / (1.22 * r * lon)), 2);
            var tries = (uint)Math.Clamp((int)Math.Round(1.5 / (n * n * 2.6 * r * r)), 1, 16);
            var fade = Math.Clamp((r * width - 1.5) / 2.5, 0.0, 1.0);
            var thick = fade * Math.Pow(r / sizeFrac, 0.85);
            var waves = Math.Max((int)Math.Round(0.35 / r), 1);
            var share = amount * (1.0 - (1.0 - small) * Math.Min(k / 3.0, 1.0));
            levels.Add(new BrokenPlateLevel(
                Radius: (float)r,
                Thick: (float)thick,
                Long: (float)lon,
                Cells: n,
                Waves: waves,
                Tries: tries,
                First: first,
                Level: k,
                Share: (float)share));
            first += (uint)(n * n) * tries;
            r *= 0.5;
            k++;
        }
        return levels;
    }

    public static Vector4[] BuildCastConcreteTies(IReadOnlyList<(float X, float Y)> ties, int nx, int ny)
    {
        if (nx < 1 || ny < 1 || ties.Count == 0)
        {
            throw new PatinaIrException($"cast_concrete repeat [{nx}, {ny}] and ties count ({ties.Count}) must be >= 1.");
        }
        var total = (long)nx * ny * ties.Count;
        if (total > 262_144)
        {
            throw new PatinaIrException($"cast_concrete ties table ({total} entries) exceeds maximum 262144.");
        }
        var result = new Vector4[total];
        var idx = 0;
        for (var j = 0; j < ny; j++)
        {
            for (var i = 0; i < nx; i++)
            {
                foreach (var (x, y) in ties)
                {
                    result[idx++] = new Vector4((x + i) / nx, (y + j) / ny, 0.0f, 0.0f);
                }
            }
        }
        return result;
    }

    private sealed record LayoutPart(string Kind, List<(double X, double Y)> Pts, int Line, bool Cut, Dictionary<string, double> NumOpt, string? Profile, int? ColorRgb);

    [GeneratedRegex("(?<!=)#.*")]
    private static partial Regex LayoutCommentRegex();

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex LayoutHexColorRegex();

    public static Vector4[] BuildLayoutTable(
        string partsText,
        float units,
        string wrapMode,
        float edge,
        int width,
        int height)
    {
        const int CurveSteps = 8;
        const int HeadRows = 4;
        const int MaxParts = 10000;
        const int MaxRows = 400000;
        const int MaxPoints = 4000;

        static string MapKind(string k) => k switch
        {
            "line" or "stroke" => "bar",
            "path" => "curve",
            "rect" => "box",
            "circle" => "disc",
            "polygon" => "poly",
            _ => k,
        };

        static double ParseNum(string word, int line, string what)
        {
            if (!double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
                !double.IsFinite(x) ||
                Math.Abs(x) > 1e5)
            {
                throw new PatinaIrException($"Layout line {line}: {what} invalid number '{word}'.");
            }
            return x;
        }

        var parts = new List<LayoutPart>();
        var rawLines = partsText.Replace("\r\n", "\n").Split('\n');
        for (var lineIdx = 0; lineIdx < rawLines.Length; lineIdx++)
        {
            var lineNo = lineIdx + 1;
            var cleaned = LayoutCommentRegex().Replace(rawLines[lineIdx], "").Replace(',', ' ');
            var words = cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                continue;
            }

            var wi = 0;
            var cut = false;
            if (words[0] == "cut")
            {
                cut = true;
                wi = 1;
            }
            if (wi >= words.Length)
            {
                throw new PatinaIrException($"Layout line {lineNo}: missing part kind after 'cut'.");
            }

            var kind = MapKind(words[wi++]);
            if (kind is not ("box" or "bar" or "curve" or "poly" or "disc" or "row"))
            {
                throw new PatinaIrException($"Layout line {lineNo}: unknown part kind '{kind}'.");
            }

            var nums = new List<double>();
            var numOpt = new Dictionary<string, double>(StringComparer.Ordinal);
            string? profile = null;
            int? colorRgb = null;

            for (; wi < words.Length; wi++)
            {
                var w = words[wi];
                var eq = w.IndexOf('=');
                if (eq < 0)
                {
                    if (numOpt.Count > 0 || profile is not null || colorRgb is not null)
                    {
                        throw new PatinaIrException($"Layout line {lineNo}: positional value '{w}' cannot follow options.");
                    }
                    nums.Add(ParseNum(w, lineNo, $"{kind} pos"));
                    continue;
                }

                var key = w[..eq];
                var val = w[(eq + 1)..];
                var allowed = kind switch
                {
                    "bar" or "curve" => key is "w" or "w2" or "o" or "h" or "up" or "e" or "p" or "c" or "copies" or "dx" or "dy",
                    "disc" => key is "r" or "h" or "up" or "e" or "p" or "c" or "copies" or "dx" or "dy",
                    "row" => key is "r" or "n" or "step" or "h" or "up" or "e" or "p" or "c" or "copies" or "dx" or "dy",
                    _ => key is "h" or "up" or "e" or "p" or "c" or "copies" or "dx" or "dy",
                };
                if (!allowed)
                {
                    throw new PatinaIrException($"Layout line {lineNo}: {kind} has no option '{key}'.");
                }

                if (key == "p")
                {
                    if (val is not ("flat" or "round" or "dome"))
                    {
                        throw new PatinaIrException($"Layout line {lineNo}: invalid profile p={val}.");
                    }
                    profile = val;
                }
                else if (key == "c")
                {
                    if (!LayoutHexColorRegex().IsMatch(val))
                    {
                        throw new PatinaIrException($"Layout line {lineNo}: invalid hex color c={val}.");
                    }
                    colorRgb = int.Parse(val[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                }
                else
                {
                    numOpt[key] = ParseNum(val, lineNo, $"{kind}.{key}");
                }
            }

            var (minNums, maxNums) = kind switch
            {
                "box" => (4, 4),
                "disc" => (2, 2),
                "row" => (4, 4),
                "bar" or "curve" => (4, 2 * MaxPoints),
                "poly" => (6, 2 * MaxPoints),
                _ => (0, 0),
            };
            if (nums.Count % 2 != 0 || nums.Count < minNums || nums.Count > maxNums)
            {
                throw new PatinaIrException($"Layout line {lineNo}: {kind} got invalid coordinate count {nums.Count}.");
            }

            if (kind is "bar" or "curve" && (!numOpt.TryGetValue("w", out var wVal) || wVal <= 0))
            {
                throw new PatinaIrException($"Layout line {lineNo}: {kind} requires w > 0.");
            }
            if (kind is "disc" or "row" && (!numOpt.TryGetValue("r", out var rVal) || rVal <= 0))
            {
                throw new PatinaIrException($"Layout line {lineNo}: {kind} requires r > 0.");
            }
            if (kind == "row")
            {
                var hasN = numOpt.ContainsKey("n");
                var hasStep = numOpt.ContainsKey("step");
                if (hasN == hasStep ||
                    (hasN && numOpt["n"] < 1) ||
                    (hasStep && numOpt["step"] <= 0))
                {
                    throw new PatinaIrException($"Layout line {lineNo}: row requires exactly one of n >= 1 or step > 0.");
                }
            }
            if (numOpt.ContainsKey("h") && numOpt.ContainsKey("up"))
            {
                throw new PatinaIrException($"Layout line {lineNo}: cannot specify both h= and up=.");
            }
            if ((numOpt.TryGetValue("h", out var hv) && (hv < -1.0 || hv > 1.0)) ||
                (numOpt.TryGetValue("up", out var uv) && (uv < -1.0 || uv > 1.0)))
            {
                throw new PatinaIrException($"Layout line {lineNo}: h/up must be in [-1, 1].");
            }

            var pts = new List<(double X, double Y)>(nums.Count / 2);
            for (var i = 0; i < nums.Count; i += 2)
            {
                pts.Add((nums[i], nums[i + 1]));
            }

            var copies = numOpt.TryGetValue("copies", out var cpVal) ? (int)cpVal : 1;
            numOpt.Remove("copies");
            var dx = numOpt.TryGetValue("dx", out var dxVal) ? dxVal : 0.0;
            numOpt.Remove("dx");
            var dy = numOpt.TryGetValue("dy", out var dyVal) ? dyVal : 0.0;
            numOpt.Remove("dy");
            if (copies < 1 || copies > 500 || (copies > 1 && dx == 0.0 && dy == 0.0))
            {
                throw new PatinaIrException($"Layout line {lineNo}: invalid copies/dx/dy.");
            }

            for (var c = 0; c < copies; c++)
            {
                var cPts = pts.Select(pt => (pt.X + c * dx, pt.Y + c * dy)).ToList();
                parts.Add(new LayoutPart(kind, cPts, lineNo, cut, new Dictionary<string, double>(numOpt, StringComparer.Ordinal), profile, colorRgb));
                if (parts.Count > MaxParts)
                {
                    throw new PatinaIrException($"Layout line {lineNo}: exceeds maximum {MaxParts} parts.");
                }
            }
        }

        if (parts.Count == 0)
        {
            throw new PatinaIrException("Layout has no parts.");
        }

        static List<(double X, double Y)> SmoothCurve(List<(double X, double Y)> pts)
        {
            if (pts.Count < 3)
            {
                return pts;
            }
            var p = new List<(double X, double Y)>(pts.Count + 2)
            {
                (2 * pts[0].X - pts[1].X, 2 * pts[0].Y - pts[1].Y),
            };
            p.AddRange(pts);
            p.Add((2 * pts[^1].X - pts[^2].X, 2 * pts[^1].Y - pts[^2].Y));

            var outPts = new List<(double X, double Y)>((p.Count - 3) * CurveSteps + 1);
            for (var i = 1; i < p.Count - 2; i++)
            {
                for (var k = 0; k < CurveSteps; k++)
                {
                    var t = k / (double)CurveSteps;
                    var t2 = t * t;
                    var t3 = t2 * t;
                    var x = 0.5 * (2 * p[i].X
                                   + (p[i + 1].X - p[i - 1].X) * t
                                   + (2 * p[i - 1].X - 5 * p[i].X + 4 * p[i + 1].X - p[i + 2].X) * t2
                                   + (3 * p[i].X - p[i - 1].X - 3 * p[i + 1].X + p[i + 2].X) * t3);
                    var y = 0.5 * (2 * p[i].Y
                                   + (p[i + 1].Y - p[i - 1].Y) * t
                                   + (2 * p[i - 1].Y - 5 * p[i].Y + 4 * p[i + 1].Y - p[i + 2].Y) * t2
                                   + (3 * p[i].Y - p[i - 1].Y - 3 * p[i + 1].Y + p[i + 2].Y) * t3);
                    outPts.Add((x, y));
                }
            }
            outPts.Add(pts[^1]);
            return outPts;
        }

        static List<(double X0, double Y0, double X1, double Y1, double? Ja, double? Jb)> BuildLine(List<(double X, double Y)> pts, double off)
        {
            var seg = new List<(double X0, double Y0, double X1, double Y1, double Tx, double Ty)>();
            for (var i = 0; i + 1 < pts.Count; i++)
            {
                var (x0, y0) = pts[i];
                var (x1, y1) = pts[i + 1];
                var ln = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
                if (ln > 1e-6)
                {
                    seg.Add((x0, y0, x1, y1, (x1 - x0) / ln, (y1 - y0) / ln));
                }
            }
            if (seg.Count == 0)
            {
                return [];
            }

            var joint = new List<double>(Math.Max(seg.Count - 1, 0));
            for (var i = 0; i + 1 < seg.Count; i++)
            {
                var a = seg[i];
                var b = seg[i + 1];
                var turn = Math.Atan2(a.Tx * b.Ty - a.Ty * b.Tx, a.Tx * b.Tx + a.Ty * b.Ty);
                joint.Add(Math.Tan(Math.Clamp(turn / 2.0, -1.33, 1.33)));
            }

            var res = new List<(double, double, double, double, double?, double?)>(seg.Count);
            for (var i = 0; i < seg.Count; i++)
            {
                var (x0, y0, x1, y1, tx, ty) = seg[i];
                var a = i > 0 ? joint[i - 1] : 0.0;
                var b = i < joint.Count ? joint[i] : 0.0;
                var nx = -ty;
                var ny = tx;
                res.Add((
                    x0 + nx * off + tx * a * off,
                    y0 + ny * off + ty * a * off,
                    x1 + nx * off - tx * b * off,
                    y1 + ny * off - ty * b * off,
                    i > 0 ? a : null,
                    i < joint.Count ? b : null));
            }
            return res;
        }

        var s = width / (double)units;
        var (wrapX, wrapY) = wrapMode switch
        {
            "none" => (0, 0),
            "x" => (1, 0),
            "y" => (0, 1),
            "both" => (1, 1),
            _ => throw new PatinaIrException($"Layout invalid wrap '{wrapMode}'."),
        };

        var heads = new List<(Vector4 R0, Vector4 R1, Vector4 R2, Vector4 R3)>();
        var geo = new List<Vector4>();
        var number = 0;

        foreach (var part in parts)
        {
            var o = part.NumOpt;
            var flag = 0;
            var rows = new List<Vector4>();
            var reach = 0.0;
            var xs = part.Pts.Select(pt => pt.X).ToList();
            var ys = part.Pts.Select(pt => pt.Y).ToList();
            int kindId;

            if (part.Kind == "box")
            {
                kindId = 0;
                double x0 = xs.Min(), x1 = xs.Max(), y0 = ys.Min(), y1 = ys.Max();
                rows.Add(new Vector4((float)(x0 * s), (float)(y0 * s), (float)(x1 * s), (float)(y1 * s)));
            }
            else if (part.Kind is "bar" or "curve")
            {
                kindId = 1;
                var linePts = part.Kind == "curve" ? SmoothCurve(part.Pts) : part.Pts;
                var line = BuildLine(linePts, o.GetValueOrDefault("o", 0.0));
                if (line.Count == 0)
                {
                    throw new PatinaIrException($"Layout line {part.Line}: {part.Kind} points lie on one spot.");
                }
                var w0 = o["w"];
                var w1 = o.GetValueOrDefault("w2", w0);
                if (w1 <= 0)
                {
                    throw new PatinaIrException($"Layout line {part.Line}: {part.Kind} w2 must be > 0.");
                }
                var total = line.Sum(seg => Math.Sqrt((seg.X1 - seg.X0) * (seg.X1 - seg.X0) + (seg.Y1 - seg.Y0) * (seg.Y1 - seg.Y0)));
                var run = 0.0;
                xs = new List<double>(line.Count * 2);
                ys = new List<double>(line.Count * 2);
                foreach (var (a, b, c, d, ja, jb) in line)
                {
                    if (1L + HeadRows * (long)heads.Count + geo.Count + rows.Count + 3 > MaxRows)
                    {
                        throw new PatinaIrException($"Layout too large (exceeded max {MaxRows} rows).");
                    }
                    var ln = Math.Sqrt((c - a) * (c - a) + (d - b) * (d - b));
                    var h0 = 0.5 * s * (w0 + (w1 - w0) * run / total);
                    var h1 = 0.5 * s * (w0 + (w1 - w0) * (run + ln) / total);
                    rows.Add(new Vector4((float)(a * s), (float)(b * s), (float)(c * s), (float)(d * s)));
                    rows.Add(new Vector4((float)h0, (float)h1, (float)(run / total), (float)((run + ln) / total)));
                    rows.Add(new Vector4((float)(ja ?? 0.0), (float)(jb ?? 0.0), ja.HasValue ? 0.0f : 1.0f, jb.HasValue ? 0.0f : 1.0f));
                    run += ln;
                    xs.Add(a); xs.Add(c);
                    ys.Add(b); ys.Add(d);
                }
                reach = 0.5 * Math.Max(w0, w1) * 4.2;
            }
            else if (part.Kind == "poly")
            {
                kindId = 2;
                for (var i = 0; i < part.Pts.Count; i++)
                {
                    if (1L + HeadRows * (long)heads.Count + geo.Count + rows.Count + 1 > MaxRows)
                    {
                        throw new PatinaIrException($"Layout too large (exceeded max {MaxRows} rows).");
                    }
                    var (a, b) = part.Pts[i];
                    var (c, d) = part.Pts[(i + 1) % part.Pts.Count];
                    rows.Add(new Vector4((float)(a * s), (float)(b * s), (float)(c * s), (float)(d * s)));
                }
            }
            else
            {
                kindId = 3;
                flag = part.Kind == "disc" ? 0 : 1;
                var (ax, ay) = part.Pts[0];
                var (bx, by) = part.Pts[^1];
                var ln = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
                var n = part.Kind == "disc"
                    ? 1
                    : (o.TryGetValue("n", out var nVal)
                        ? (int)nVal
                        : (int)Math.Floor(ln / o["step"] + 1e-4) + 1);
                if (o.TryGetValue("step", out var stepVal) && ln > 0)
                {
                    bx = ax + (bx - ax) / ln * stepVal * (n - 1);
                    by = ay + (by - ay) / ln * stepVal * (n - 1);
                }
                rows.Add(new Vector4((float)(ax * s), (float)(ay * s), (float)(bx * s), (float)(by * s)));
                rows.Add(new Vector4(n, (float)(o["r"] * s), 0.0f, 0.0f));
                reach = o["r"];
            }

            var up = o.ContainsKey("up") || (part.Kind == "row" && !o.ContainsKey("h"));
            var level = up ? o.GetValueOrDefault("up", 0.12) : o.GetValueOrDefault("h", part.Cut ? 0.0 : 0.5);
            var profName = part.Profile ?? (part.Kind == "row" ? "dome" : "flat");
            var prof = profName switch
            {
                "flat" => 0,
                "round" => 1,
                _ => 2,
            };
            var pieces = kindId == 3 ? (int)rows[1].X : 1;
            var box0 = (xs.Min() - reach) * s - 1.0;
            var box1 = (ys.Min() - reach) * s - 1.0;
            var box2 = (xs.Max() + reach) * s + 1.0;
            var box3 = (ys.Max() + reach) * s + 1.0;

            for (var ky = -wrapY; ky <= wrapY; ky++)
            {
                for (var kx = -wrapX; kx <= wrapX; kx++)
                {
                    var ox = (double)(kx * width);
                    var oy = (double)(ky * height);
                    if (box2 + ox < 0 || box0 + ox > width || box3 + oy < 0 || box1 + oy > height)
                    {
                        continue;
                    }
                    heads.Add((
                        new Vector4(kindId, geo.Count, rows.Count, number),
                        new Vector4((float)level, up ? 1.0f : 0.0f, (float)(Math.Max(o.GetValueOrDefault("e", edge), 0.0) * s), prof),
                        new Vector4(part.Cut ? -1.0f : (part.ColorRgb ?? 0xffffff), flag, (float)ox, (float)oy),
                        new Vector4((float)(box0 + ox), (float)(box1 + oy), (float)(box2 + ox), (float)(box3 + oy))));
                }
            }

            geo.AddRange(rows);
            if (1L + HeadRows * (long)heads.Count + geo.Count > MaxRows)
            {
                throw new PatinaIrException($"Layout too large ({1L + HeadRows * (long)heads.Count + geo.Count} rows, max {MaxRows}).");
            }
            number += pieces;
        }

        var first = 1 + HeadRows * heads.Count;
        if (first + geo.Count > MaxRows)
        {
            throw new PatinaIrException($"Layout too large ({first + geo.Count} rows, max {MaxRows}).");
        }

        var table = new Vector4[first + geo.Count];
        table[0] = new Vector4(heads.Count, 0.0f, 0.0f, 0.0f);
        for (var i = 0; i < heads.Count; i++)
        {
            var h = heads[i];
            table[1 + HeadRows * i + 0] = new Vector4(h.R0.X, h.R0.Y + first, h.R0.Z, h.R0.W);
            table[1 + HeadRows * i + 1] = h.R1;
            table[1 + HeadRows * i + 2] = h.R2;
            table[1 + HeadRows * i + 3] = h.R3;
        }
        geo.CopyTo(table, first);
        return table;
    }
}
