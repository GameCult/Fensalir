using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Fensalir.D3D12.Patina;
using StbImageSharp;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.Tests;

public sealed class CutP1bPatinaCoreTests
{
    [Fact]
    [Trait("Category", "Cpu")]
    public void PatinaRuntimeTypes_AoTableAndWeatheringValidation()
    {
        // 1. PatinaCtxGpu exact 32-byte layout matching PatinaCommon.hlsl.
        Assert.Equal(32, Marshal.SizeOf<PatinaCtxGpu>());

        // 2. PatinaWeatheringParams validation: finite/clamp [0,1] + NaN/Inf rejection.
        Assert.False(PatinaWeatheringParams.None.IsActive);

        var clamped = new PatinaWeatheringParams(Scorch: 1.5f, Rust: -0.25f, Wetness: 0.8f, Snow: 0.0f, Seed: 7u);
        Assert.True(clamped.IsActive);
        Assert.Equal(1.0f, clamped.Scorch);
        Assert.Equal(0.0f, clamped.Rust);
        Assert.Equal(0.8f, clamped.Wetness);
        Assert.Equal(0.0f, clamped.Snow);
        Assert.Equal(7u, clamped.Seed);

        Assert.Throws<ArgumentOutOfRangeException>(() => new PatinaWeatheringParams(Scorch: float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PatinaWeatheringParams(Rust: float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PatinaWeatheringParams(Wetness: float.NegativeInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PatinaWeatheringParams(Snow: float.NaN));

        var mutated = PatinaWeatheringParams.None with { Scorch = float.NaN };
        Assert.Throws<ArgumentOutOfRangeException>(() => mutated.Validated());

        var overrides = new PatinaOverrides();
        Assert.Throws<ArgumentOutOfRangeException>(() => overrides.Set("wear", float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => overrides.Set("tint", new Vector3(0.5f, float.PositiveInfinity, 0.5f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => overrides.SetWeathering(mutated));

        // 3. PatinaMeshMapInputs: nullable BindlessSrv? MUST resolve to InvalidIndex (never 0!).
        var emptyMaps = PatinaMeshMapInputs.None;
        Assert.Null(emptyMaps.AoSrv);
        Assert.Null(emptyMaps.CurvatureSrv);
        Assert.Null(emptyMaps.ObjectNormalSrv);
        Assert.Null(emptyMaps.PositionSrv);
        Assert.Null(emptyMaps.ThicknessSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, PatinaMeshMapInputs.ResolveSrv(emptyMaps.AoSrv));
        Assert.Equal(BindlessSrv.InvalidIndex, PatinaMeshMapInputs.ResolveSrv(emptyMaps.CurvatureSrv));
        Assert.Equal(BindlessSrv.InvalidIndex, PatinaMeshMapInputs.ResolveSrv(emptyMaps.ObjectNormalSrv));
        Assert.Equal(BindlessSrv.InvalidIndex, PatinaMeshMapInputs.ResolveSrv(emptyMaps.PositionSrv));
        Assert.Equal(BindlessSrv.InvalidIndex, PatinaMeshMapInputs.ResolveSrv(emptyMaps.ThicknessSrv));
        Assert.Equal(BindlessSrv.InvalidIndex, PatinaMeshMapInputs.ResolveSrv(BindlessSrv.Invalid));
        Assert.Equal(0u, PatinaMeshMapInputs.ResolveSrv(new BindlessSrv(0u)));
        Assert.Equal(42u, PatinaMeshMapInputs.ResolveSrv(new BindlessSrv(42u)));

        // 4. PatinaAoTable horizon table parity with Patina ao.py.
        var steps = PatinaAoTable.BuildSteps(12.8f);
        Assert.Equal(1.0f, steps[0]);
        Assert.Equal(12.8f, steps[^1]);
        for (var i = 1; i < steps.Length; i++)
        {
            Assert.True(steps[i] > steps[i - 1]);
            Assert.True(float.IsFinite(steps[i]));
        }

        var table = PatinaAoTable.BuildHorizonTable(12.8f, aspect: 2.0f);
        Assert.Equal(PatinaAoTable.Directions * steps.Length, table.Length);
        foreach (var row in table)
        {
            Assert.True(float.IsFinite(row.X) && float.IsFinite(row.Y) && float.IsFinite(row.Z));
            Assert.True(row.Z > 0.0f && row.Z <= 12.8f);
            Assert.Equal(0.0f, row.W);
        }
        // Direction 2 (pi/2): ox ~ 0, oy = dist / aspect.
        var dir2First = table[2 * steps.Length];
        Assert.InRange(MathF.Abs(dir2First.X), 0.0f, 1e-5f);
        Assert.InRange(dir2First.Y, 0.499f, 0.501f);

        Assert.Throws<ArgumentOutOfRangeException>(() => PatinaAoTable.BuildHorizonTable(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => PatinaAoTable.BuildHorizonTable(4.0f, aspect: 0.0f));

        // 5. PatinaBlurMath & PatinaWeatherMath sanity.
        var (factorDirect, sigmaDirect) = PatinaBlurMath.PlanBlur(4.0f, 256);
        Assert.Equal(1, factorDirect);
        Assert.Equal(4.0f, sigmaDirect);

        var (factorDec, sigmaLow) = PatinaBlurMath.PlanBlur(24.0f, 256);
        Assert.Equal(4, factorDec);
        Assert.True(sigmaLow > 0.0f && float.IsFinite(sigmaLow));

        var weights = PatinaBlurMath.GaussianWeights(sigmaDirect);
        Assert.Equal(1, weights.Length % 2);
        Assert.InRange(weights.Sum(), 0.9999f, 1.0001f);

        Assert.Equal(175, PatinaWeatherMath.RunCells(0.004f * 256, 256));
        Assert.Equal([1, 2, 4, 8, 16, 32, 64], PatinaWeatherMath.FallSteps(0.15f * 256));
        var (cLo, cHi) = PatinaWeatherMath.Cuts(0.14f);
        Assert.InRange(cLo, 0.81f, 0.812f);
        Assert.InRange(cHi, 0.908f, 0.91f);
    }
}

[Collection("D3D12Gpu")]
public sealed class CutP1bPatinaGpuTests
{
    private const string ScratchIrPath =
        @"C:\Users\Meta\.gemini\antigravity\brain\62da45b6-80ce-46e3-90a2-5eded3638ce6\scratch\building_00_crepis_plaster.ir.json";

    private const string ReferenceAlbedoPngPath =
        @"F:\Temp\patina-export\building_00_crepis_plaster\building_00_crepis_plaster_albedo.png";

    [Fact]
    [Trait("Category", "Gpu")]
    public void Dxc_CompilesAllCutP1bPatinaShaders_Sm66_ZeroWarnings()
    {
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders", "Patina");
        Assert.True(Directory.Exists(shaderDir), $"Patina shader directory not found at '{shaderDir}'.");

        var expectedCutP1bEntries = new (string FileName, string[] EntryPoints)[]
        {
            ("PatinaBlur.cs.hlsl", ["BlurAxis", "BlurDown", "BlurUp"]),
            ("PatinaWarp.cs.hlsl", ["main"]),
            ("PatinaNormalFromHeight.cs.hlsl", ["main"]),
            ("PatinaAo.cs.hlsl", ["main"]),
            ("PatinaWeather.cs.hlsl", ["WeatherGeo", "WeatherPick", "WeatherField", "WeatherFall", "WeatherMix", "WeatherCut", "HistBlock", "HistReduce", "HistLevel"]),
            ("PatinaPackAndWeather.cs.hlsl", ["main"]),
        };

        // Exact directory inventory across Cut P1a + Cut P1b: zero orphaned .cs.hlsl files.
        string[] allExpectedPatinaShaders =
        [
            "PatinaAo.cs.hlsl",
            "PatinaBlur.cs.hlsl",
            "PatinaFbm.cs.hlsl",
            "PatinaFineDetail.cs.hlsl",
            "PatinaMath.cs.hlsl",
            "PatinaMip.cs.hlsl",
            "PatinaNormalFromHeight.cs.hlsl",
            "PatinaPackAndWeather.cs.hlsl",
            "PatinaRamp.cs.hlsl",
            "PatinaStackDecodeNormal.cs.hlsl",
            "PatinaStackHeight.cs.hlsl",
            "PatinaStackHnorm.cs.hlsl",
            "PatinaStackMix.cs.hlsl",
            "PatinaStackOcclude.cs.hlsl",
            "PatinaTileRandom.cs.hlsl",
            "PatinaTone.cs.hlsl",
            "PatinaValueNoise.cs.hlsl",
            "PatinaWarp.cs.hlsl",
            "PatinaWeather.cs.hlsl",
            "PatinaWorley.cs.hlsl",
        ];
        var actualFiles = Directory.GetFiles(shaderDir, "*.cs.hlsl")
            .Select(p => Path.GetFileName(p)!)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(allExpectedPatinaShaders, actualFiles);

        var compiler = new DxcShaderCompiler();
        foreach (var (fileName, entryPoints) in expectedCutP1bEntries)
        {
            var fullPath = Path.Combine(shaderDir, fileName);
            Assert.True(File.Exists(fullPath), $"Missing Cut P1b shader '{fullPath}'.");
            foreach (var entry in entryPoints)
            {
                var dxil = compiler.LoadOrCompile(fullPath, entry, DxcShaderCompiler.DefaultComputeProfile);
                Assert.True(dxil.Length > 0, $"Empty DXIL for {fileName}:{entry}.");
            }
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Evaluate_Building00CrepisPlaster_PeriodicWrap_MipChain_AndDirtySubgraphRebake_ZeroGbvErrors()
    {
        const int res = 256;
        var json = GetBuilding00CrepisPlasterIrJson();
        var graph = PatinaGraph.LoadIrJson(
            json,
            [new PatinaParamBinding("wear", "w.wear", 0.0f, 1.0f)]);

        using var device = FensalirDevice.CreateHeadless((uint)res, (uint)res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount);
        using var instance = evaluator.CreateInstance(graph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true);

        // 1. Cold evaluation.
        var slot0 = frameRing.BeginFrame();
        evaluator.BeginFrame(slot0.Index);
        PatinaEvalStats statsCold;
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot0.DirectAllocator))
        {
            statsCold = evaluator.Evaluate(cmd, slot0.Index, instance);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        Assert.True(statsCold.TotalSteps > 0);
        Assert.Equal(statsCold.TotalSteps, statsCold.ExecutedSteps);
        Assert.Equal(0, statsCold.SkippedCachedSteps);
        Assert.True(statsCold.FoldedConstants > 0);
        Assert.Equal(1ul, instance.Outputs.Version);

        // Readback mip 0 for all 5 outputs + mip N-1 for Normal.
        var albedo0 = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
        var normal0 = ReadbackTextureRgba8(device, frameRing, instance.Outputs.NormalChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
        var normalLast = ReadbackTextureRgba8(device, frameRing, instance.Outputs.NormalChannel.Resource, Format.R8G8B8A8_UNorm, 1u, 1u, instance.Outputs.MipCount - 1u);
        var mr0 = ReadbackTextureRgba8(device, frameRing, instance.Outputs.MetallicRoughnessChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
        var occ0 = ReadbackTextureR8(device, frameRing, instance.Outputs.OcclusionChannel.Resource, (uint)res, (uint)res, 0u);
        var height0 = ReadbackTextureR16(device, frameRing, instance.Outputs.HeightChannel.Resource, (uint)res, (uint)res, 0u);

        // Verify non-constant textures and expected ranges.
        AssertHasVariance(albedo0, 4, 0, "Albedo");
        AssertHasVariance(normal0, 4, 0, "Normal.X");
        AssertHasVariance(mr0, 4, 1, "Roughness");
        AssertHasVariance(occ0, 1, 0, "Occlusion");
        AssertHasVariance(height0, "Height");

        // Metallic is constant 0 in building_00_crepis_plaster, and ORM R matches Occlusion.
        for (var i = 0; i < res * res; i++)
        {
            Assert.Equal(0, mr0[i * 4 + 2]);
            Assert.InRange(Math.Abs(mr0[i * 4 + 0] - occ0[i]), 0, 1);
        }

        // Unit-length normal on final mip N-1 (1x1).
        var nx = normalLast[0] / 255.0f * 2.0f - 1.0f;
        var ny = normalLast[1] / 255.0f * 2.0f - 1.0f;
        var nz = normalLast[2] / 255.0f * 2.0f - 1.0f;
        var nLen = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
        Assert.InRange(nLen, 0.96f, 1.04f);

        // Periodic seamless wrap across X and Y seams on Albedo & Height (relative to interior texel step).
        var (seamXAlb, seamYAlb, interiorDxAlb, interiorDyAlb) = MeasurePeriodicSeamAndInteriorRgba8(albedo0, res);
        Assert.True(
            seamXAlb <= MathF.Max(interiorDxAlb * 1.5f, 2.0f),
            $"Albedo X seam discontinuity exceeds 1.5x interior step: seamX={seamXAlb:F2}, interiorDx={interiorDxAlb:F2}");
        Assert.True(
            seamYAlb <= MathF.Max(interiorDyAlb * 1.5f, 2.0f),
            $"Albedo Y seam discontinuity exceeds 1.5x interior step: seamY={seamYAlb:F2}, interiorDy={interiorDyAlb:F2}");

        var (seamXH, seamYH, interiorDxH, interiorDyH) = MeasurePeriodicSeamAndInteriorU16(height0, res);
        Assert.True(
            seamXH <= MathF.Max(interiorDxH * 1.5f, 1e-4f),
            $"Height X seam discontinuity exceeds 1.5x interior step: seamX={seamXH:F5}, interiorDx={interiorDxH:F5}");
        Assert.True(
            seamYH <= MathF.Max(interiorDyH * 1.5f, 1e-4f),
            $"Height Y seam discontinuity exceeds 1.5x interior step: seamY={seamYH:F5}, interiorDy={interiorDyH:F5}");

        // Optional parity check vs pre-baked patina.exe PNG on disk.
        if (File.Exists(ReferenceAlbedoPngPath))
        {
            using var fs = File.OpenRead(ReferenceAlbedoPngPath);
            var refImg = ImageResult.FromStream(fs, ColorComponents.RedGreenBlueAlpha);
            var evalLum = ComputeMeanLinearLuminance(albedo0);
            var refLum = ComputeMeanLinearLuminance(refImg.Data);
            Assert.InRange(MathF.Abs(evalLum - refLum), 0.0f, 0.06f);
        }

        // 2. Dynamic parameter override ('wear' = 0.55f) -> dirty-subgraph cache skips clean upstream nodes!
        var overridesWorn = new PatinaOverrides().Set("wear", 0.55f);
        var slot1 = frameRing.BeginFrame();
        evaluator.BeginFrame(slot1.Index);
        PatinaEvalStats statsWorn;
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot1.DirectAllocator))
        {
            statsWorn = evaluator.Evaluate(cmd, slot1.Index, instance, overridesWorn);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        Assert.True(statsWorn.SkippedCachedSteps > 0, "Expected dirty-subgraph cache to skip clean upstream nodes.");
        Assert.True(statsWorn.ExecutedSteps < statsWorn.TotalSteps, $"Expected ExecutedSteps ({statsWorn.ExecutedSteps}) < TotalSteps ({statsWorn.TotalSteps}).");
        Assert.Equal(2ul, instance.Outputs.Version);

        var albedoWorn = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
        var wornDelta = ComputeMeanAbsDiffRgba(albedo0, albedoWorn);
        Assert.True(wornDelta > 0.01f, $"Expected wear override to change output pixels, delta={wornDelta:F5}");

        // 3. Live weathering with patterned mesh maps (top half high curvature + upward normal; bottom half zero curvature + downward normal).
        var curvBytes = new byte[res * res * 4];
        var aoBytes = new byte[res * res * 4];
        var objNBytes = new byte[res * res * 4];
        for (var y = 0; y < res; y++)
        {
            var topHalf = y < res / 2;
            byte curv = topHalf ? (byte)255 : (byte)0;
            byte ao = topHalf ? (byte)255 : (byte)51;
            byte nyByte = topHalf ? (byte)255 : (byte)0; // (0, 1, 0) vs (0, -1, 0)
            for (var x = 0; x < res; x++)
            {
                var idx = (y * res + x) * 4;
                curvBytes[idx + 0] = curv;
                curvBytes[idx + 1] = curv;
                curvBytes[idx + 2] = curv;
                curvBytes[idx + 3] = 255;

                aoBytes[idx + 0] = ao;
                aoBytes[idx + 1] = ao;
                aoBytes[idx + 2] = ao;
                aoBytes[idx + 3] = 255;

                objNBytes[idx + 0] = 128;
                objNBytes[idx + 1] = nyByte;
                objNBytes[idx + 2] = 128;
                objNBytes[idx + 3] = 255;
            }
        }

        using var curvTex = UploadRgba8Texture(device, frameRing, bindless, curvBytes, (uint)res, "PatinaTest.MeshCurv", out var curvSrv);
        using var aoTex = UploadRgba8Texture(device, frameRing, bindless, aoBytes, (uint)res, "PatinaTest.MeshAo", out var aoSrv);
        using var objNTex = UploadRgba8Texture(device, frameRing, bindless, objNBytes, (uint)res, "PatinaTest.MeshObjN", out var objNSrv);

        try
        {
            var meshMaps = new PatinaMeshMapInputs(AoSrv: aoSrv, CurvatureSrv: curvSrv, ObjectNormalSrv: objNSrv);
            var weatheredOverrides = new PatinaOverrides()
                .Set("wear", 0.55f)
                .SetWeathering(new PatinaWeatheringParams(Scorch: 0.7f, Wetness: 0.8f, Seed: 13u));

            var slot2 = frameRing.BeginFrame();
            evaluator.BeginFrame(slot2.Index);
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot2.DirectAllocator))
            {
                _ = evaluator.Evaluate(cmd, slot2.Index, instance, weatheredOverrides, meshMaps);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var albedoWeathered = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
            var maskedDelta = ComputeHalfMeanAbsDiffRgba(albedoWorn, albedoWeathered, res, topHalf: true);
            var unmaskedDelta = ComputeHalfMeanAbsDiffRgba(albedoWorn, albedoWeathered, res, topHalf: false);
            Assert.True(
                maskedDelta > unmaskedDelta * 2.0f,
                $"Expected localized weathering on masked half (maskedDelta={maskedDelta:F2}, unmaskedDelta={unmaskedDelta:F2}).");
        }
        finally
        {
            bindless.Free(curvSrv);
            bindless.Free(aoSrv);
            bindless.Free(objNSrv);
        }

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Evaluate_BlurPyramid_WarpBy_WeatherId_SplitVec2_AndAllWeatheringChannels_ZeroGbvErrors()
    {
        const int res = 256;

        // Exercises:
        // - blur with sigma=0.08 at 256 (factor=4 -> BlurDown + BlurUp)
        // - stack_hnorm + split_vec2 consuming stack_hnorm.range
        // - tile_random consuming worley.id
        // - warp with BOTH by (Vec2) and by_slope (Gray)
        const string graphIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 17,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "fbm", "version": 2, "params": { "basis": "perlin", "freq": 4, "octaves": 4, "gain": 0.5, "mode": "fbm", "seed": 10 }, "inputs": {} },
                { "id": "n1", "type": "worley", "version": 4, "params": { "scale": 4, "jitter": 0.8, "metric": "euclid", "seed": 20 }, "inputs": {} },
                { "id": "n2", "type": "tile_random", "version": 2, "params": { "seed": 30 }, "inputs": { "id": "n1.id" } },
                { "id": "n3", "type": "blur", "version": 1, "params": { "sigma": 0.08 }, "inputs": { "x": "n1.f1" } },
                { "id": "n4", "type": "stack_hnorm", "version": 1, "params": {}, "inputs": { "h": "n3.out" } },
                { "id": "n5", "type": "split_vec2", "version": 1, "params": {}, "inputs": { "v": "n4.range" } },
                { "id": "n6", "type": "warp", "version": 1, "params": { "amount": 0.04, "freq": 4, "octaves": 2, "seed": 40 }, "inputs": { "x": "n2.color", "by": "n4.range", "by_slope": "n0.out" } },
                { "id": "n7", "type": "sub", "version": 1, "params": {}, "inputs": { "a": "n5.y", "b": "n5.x" } },
                { "id": "n8", "type": "const_gray", "version": 1, "params": { "value": 0.1 }, "inputs": {} },
                { "id": "n9", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n7.out", "b": "n8.out" } },
                { "id": "n10", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n4.out", "b": "n9.out" } },
                { "id": "n11", "type": "clamp", "version": 1, "params": { "lo": 0.0, "hi": 1.0 }, "inputs": { "x": "n10.out" } },
                { "id": "n12", "type": "const_gray", "version": 1, "params": { "value": 0.6 }, "inputs": {} },
                { "id": "n13", "type": "const_gray", "version": 1, "params": { "value": 0.4 }, "inputs": {} },
                { "id": "n14", "type": "surface", "version": 1, "params": {}, "inputs": { "albedo": "n6.out", "roughness": "n12.out", "metallic": "n13.out", "height": "n11.out" } },
                { "id": "n15", "type": "material", "version": 1, "params": { "relief": 0.04, "wrap": true, "ao_radius": 0.05 }, "inputs": { "stack": "n14.out" } }
              ],
              "outputs": {}
            }
            """;

        var graph = PatinaGraph.LoadIrJson(graphIr);
        using var device = FensalirDevice.CreateHeadless((uint)res, (uint)res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount);
        using var instance = evaluator.CreateInstance(graph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true);

        // 1. Baseline identity pack.
        var slot0 = frameRing.BeginFrame();
        evaluator.BeginFrame(slot0.Index);
        PatinaEvalStats stats;
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot0.DirectAllocator))
        {
            stats = evaluator.Evaluate(cmd, slot0.Index, instance);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        Assert.True(stats.ExecutedSteps > 0);
        var baseAlb = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
        var baseMr = ReadbackTextureRgba8(device, frameRing, instance.Outputs.MetallicRoughnessChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
        var baseH = ReadbackTextureR16(device, frameRing, instance.Outputs.HeightChannel.Resource, (uint)res, (uint)res, 0u);
        AssertHasVariance(baseAlb, 4, 0, "WarpedTileColor.R");
        AssertHasVariance(baseH, "SplitVec2BlurHeight");

        // 2. All 5 mesh-map SRVs + Scorch/Rust/Wetness.
        var uniformBytes = new byte[res * res * 4];
        var downNormBytes = new byte[res * res * 4];
        for (var i = 0; i < res * res; i++)
        {
            var idx = i * 4;
            uniformBytes[idx + 0] = 200;
            uniformBytes[idx + 1] = 160;
            uniformBytes[idx + 2] = 120;
            uniformBytes[idx + 3] = 255;

            // Downward normal (0, -1, 0) packed [0, 1] -> (128, 0, 128).
            downNormBytes[idx + 0] = 128;
            downNormBytes[idx + 1] = 0;
            downNormBytes[idx + 2] = 128;
            downNormBytes[idx + 3] = 255;
        }

        using var meshAo = UploadRgba8Texture(device, frameRing, bindless, uniformBytes, (uint)res, "PatinaP1b.MeshAo", out var meshAoSrv);
        using var meshCurv = UploadRgba8Texture(device, frameRing, bindless, uniformBytes, (uint)res, "PatinaP1b.MeshCurv", out var meshCurvSrv);
        using var meshPos = UploadRgba8Texture(device, frameRing, bindless, uniformBytes, (uint)res, "PatinaP1b.MeshPos", out var meshPosSrv);
        using var meshThick = UploadRgba8Texture(device, frameRing, bindless, uniformBytes, (uint)res, "PatinaP1b.MeshThick", out var meshThickSrv);
        using var meshObjDown = UploadRgba8Texture(device, frameRing, bindless, downNormBytes, (uint)res, "PatinaP1b.MeshObjDown", out var meshObjDownSrv);

        try
        {
            var allMaps = new PatinaMeshMapInputs(
                AoSrv: meshAoSrv,
                CurvatureSrv: meshCurvSrv,
                ObjectNormalSrv: meshObjDownSrv,
                PositionSrv: meshPosSrv,
                ThicknessSrv: meshThickSrv);

            var srwOverrides = new PatinaOverrides()
                .SetWeathering(new PatinaWeatheringParams(Scorch: 0.5f, Rust: 0.6f, Wetness: 0.7f, Snow: 0.0f, Seed: 42u));

            var slot1 = frameRing.BeginFrame();
            evaluator.BeginFrame(slot1.Index);
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot1.DirectAllocator))
            {
                _ = evaluator.Evaluate(cmd, slot1.Index, instance, srwOverrides, allMaps);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var srwAlb = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
            var srwMr = ReadbackTextureRgba8(device, frameRing, instance.Outputs.MetallicRoughnessChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
            Assert.True(ComputeMeanAbsDiffRgba(baseAlb, srwAlb) > 0.02f, "Expected Scorch+Rust+Wetness to alter albedo.");
            Assert.True(ComputeMeanAbsDiffRgba(baseMr, srwMr) > 0.02f, "Expected Scorch+Rust+Wetness to alter ORM.");

            // 3. Snow with ObjectNormalSrv = null (defaults upward (0,1,0)) vs downward ObjectNormalSrv = (0,-1,0).
            var snowUpOverrides = new PatinaOverrides()
                .SetWeathering(new PatinaWeatheringParams(Snow: 0.9f, Seed: 99u));
            var slot2 = frameRing.BeginFrame();
            evaluator.BeginFrame(slot2.Index);
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot2.DirectAllocator))
            {
                _ = evaluator.Evaluate(cmd, slot2.Index, instance, snowUpOverrides, PatinaMeshMapInputs.None);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();
            var snowUpAlb = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);

            var downOnlyMaps = new PatinaMeshMapInputs(ObjectNormalSrv: meshObjDownSrv);
            var slot3 = frameRing.BeginFrame();
            evaluator.BeginFrame(slot3.Index);
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot3.DirectAllocator))
            {
                _ = evaluator.Evaluate(cmd, slot3.Index, instance, snowUpOverrides, downOnlyMaps);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();
            var snowDownAlb = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);

            var lumBase = ComputeMeanLinearLuminance(baseAlb);
            var lumSnowUp = ComputeMeanLinearLuminance(snowUpAlb);
            var lumSnowDown = ComputeMeanLinearLuminance(snowDownAlb);
            Assert.True(lumSnowUp > lumBase + 0.15f, $"Expected Snow with null ObjectNormalSrv to accumulate bright snow (base={lumBase:F3}, snowUp={lumSnowUp:F3}).");
            Assert.True(lumSnowUp > lumSnowDown + 0.15f, $"Expected downward ObjectNormalSrv to suppress snow (snowUp={lumSnowUp:F3}, snowDown={lumSnowDown:F3}).");
            Assert.InRange(MathF.Abs(lumSnowDown - lumBase), 0.0f, 0.005f);
        }
        finally
        {
            bindless.Free(meshAoSrv);
            bindless.Free(meshCurvSrv);
            bindless.Free(meshPosSrv);
            bindless.Free(meshThickSrv);
            bindless.Free(meshObjDownSrv);
        }

        // 4. Weather node with an explicit R32_UInt (Texture2D<uint>) id field (exercising WeatherMix HasId=1 path).
        var idData = new uint[res * res];
        for (var y = 0; y < res; y++)
        {
            for (var x = 0; x < res; x++)
            {
                idData[y * res + x] = (uint)((y / 64) * 4 + (x / 64) + 1);
            }
        }

        const string weatherBaseIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 5,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "fbm", "version": 2, "params": { "basis": "perlin", "freq": 6, "octaves": 4, "gain": 0.5, "mode": "fbm", "seed": 7 }, "inputs": {} }
              ],
              "outputs": { "height": "n0.out" }
            }
            """;
        var weatherBaseGraph = PatinaGraph.LoadIrJson(weatherBaseIr);
        using var weatherIdInstance = evaluator.CreateInstance(weatherBaseGraph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true);

        var idTexRes = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R32_UInt, (uint)res, (uint)res, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.CopyDest);
        var idTracked = new D3D12TrackedResource(idTexRes, ResourceStates.CopyDest, "PatinaTest.WeatherIdU32");
        var idRowPitch = ((uint)res * 4u + 255u) & ~255u;
        var idTotalBytes = (ulong)idRowPitch * (uint)res;
        using var idUpload = device.Device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(idTotalBytes), ResourceStates.GenericRead);
        var idMapped = idUpload.Map<byte>(0, (int)idTotalBytes);
        try
        {
            for (var y = 0; y < res; y++)
            {
                MemoryMarshal.AsBytes(idData.AsSpan(y * res, res)).CopyTo(idMapped.Slice(y * (int)idRowPitch, res * 4));
            }
        }
        finally { idUpload.Unmap(0, null); }

        var idFp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R32_UInt, (uint)res, (uint)res, 1, idRowPitch) };
        var slotUp = frameRing.BeginFrame();
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slotUp.DirectAllocator))
        {
            cmd.CopyTextureRegion(new TextureCopyLocation(idTexRes, 0), 0, 0, 0, new TextureCopyLocation(idUpload, idFp), null);
            idTracked.Transition(cmd, ResourceStates.NonPixelShaderResource);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var idSrv = bindless.AllocateSrv(idTexRes, new ShaderResourceViewDescription
        {
            Format = Format.R32_UInt,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        });
        var idUav = bindless.AllocateUav(idTexRes, null, new UnorderedAccessViewDescription
        {
            Format = Format.R32_UInt,
            ViewDimension = UnorderedAccessViewDimension.Texture2D,
            Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
        });

        var idRef = new PatinaNodeRef("id_src", "id");
        weatherIdInstance.CachedOutputs[idRef] = new PatinaMaterialInstance.CachedSlot
        {
            Resource = idTracked,
            Srv = idSrv,
            Uav = idUav,
            Format = Format.R32_UInt,
            NodeKey = "id-src-fixed",
        };

        var fbmNode = weatherBaseGraph.Nodes[0];
        var weatherNode = new PatinaIrNode(
            "w_id",
            "weather",
            5,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["amount"] = 0.35d,
                ["wear"] = 0.40d,
                ["settle"] = 1.0d,
                ["scale"] = 0.008d,
                ["run_length"] = 0.15d,
                ["run_width"] = 0.004d,
                ["gravity"] = "down",
                ["seed"] = 77L,
            },
            new Dictionary<string, PatinaNodeRef>(StringComparer.Ordinal)
            {
                ["height"] = new("n0", "out"),
                ["id"] = idRef,
            });

        var weatherPlan = new PatinaPlan(
            res,
            5u,
            true,
            "xy",
            PatinaNormalConvention.OpenGl,
            [
                new PatinaScheduledStep(
                    0,
                    fbmNode,
                    "fbm-step",
                    [],
                    [new PatinaStepOutput("out", new("n0", "out"), PatinaFieldType.Gray, 0, Format.R32_Float)]),
                new PatinaScheduledStep(
                    1,
                    weatherNode,
                    "weather-id-step",
                    [
                        new PatinaStepInput("height", new("n0", "out"), PatinaFieldType.Gray, 0, null),
                        new PatinaStepInput("id", idRef, PatinaFieldType.Id, 1, null),
                    ],
                    [
                        new PatinaStepOutput("grime", new("w_id", "grime"), PatinaFieldType.Gray, 2, Format.R32_Float),
                        new PatinaStepOutput("runs", new("w_id", "runs"), PatinaFieldType.Gray, 3, Format.R32_Float),
                        new PatinaStepOutput("worn", new("w_id", "worn"), PatinaFieldType.Gray, 4, Format.R32_Float),
                        new PatinaStepOutput("drift", new("w_id", "drift"), PatinaFieldType.Gray, 5, Format.R32_Float),
                    ]),
            ],
            [],
            new Dictionary<PatinaNodeRef, PatinaConstantValue>(),
            new Dictionary<string, PatinaOutputBinding>(StringComparer.Ordinal)
            {
                ["height"] = new("height", new("w_id", "grime"), PatinaFieldType.Gray, 2, Format.R32_Float, null),
                ["roughness"] = new("roughness", new("w_id", "runs"), PatinaFieldType.Gray, 3, Format.R32_Float, null),
                ["ao"] = new("ao", new("w_id", "worn"), PatinaFieldType.Gray, 4, Format.R32_Float, null),
            },
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["n0"] = "fbm-step",
                ["w_id"] = "weather-id-step",
            },
            [],
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));

        var slot4 = frameRing.BeginFrame();
        evaluator.BeginFrame(slot4.Index);
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot4.DirectAllocator))
        {
            var weatherStats = evaluator.EvaluatePlan(cmd, slot4.Index, weatherIdInstance, weatherPlan);
            Assert.Equal(2, weatherStats.ExecutedSteps);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var grimeHeight = ReadbackTextureR16(device, frameRing, weatherIdInstance.Outputs.HeightChannel.Resource, (uint)res, (uint)res, 0u);
        var wornAo = ReadbackTextureR8(device, frameRing, weatherIdInstance.Outputs.OcclusionChannel.Resource, (uint)res, (uint)res, 0u);
        AssertHasVariance(grimeHeight, "WeatherIdGrime");
        AssertHasVariance(wornAo, 1, 0, "WeatherIdWorn");

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void PbrMeshPass_DirectionalLitDome_VerifiesOpenGlNormalHandedness_ZeroGbvErrors()
    {
        const int matRes = 256;
        const uint renderSize = 256;

        var domeSeed = FindCenteredWorleySeed();
        var domeIr = $$"""
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 0,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "worley", "version": 1, "params": { "scale": 1, "jitter": 0.0, "metric": "euclid", "seed": {{domeSeed}} }, "inputs": {} },
                { "id": "n1", "type": "smoothstep", "version": 2, "params": { "lo": 0.42, "hi": 0.0 }, "inputs": { "x": "n0.f1" } },
                { "id": "n2", "type": "blur", "version": 1, "params": { "sigma": 0.02 }, "inputs": { "x": "n1.out" } },
                { "id": "n3", "type": "const_color", "version": 1, "params": { "value": [0.8, 0.8, 0.8] }, "inputs": {} },
                { "id": "n4", "type": "const_gray", "version": 1, "params": { "value": 0.9 }, "inputs": {} },
                { "id": "n5", "type": "const_gray", "version": 1, "params": { "value": 0.0 }, "inputs": {} },
                { "id": "n6", "type": "surface", "version": 1, "params": {}, "inputs": { "albedo": "n3.out", "roughness": "n4.out", "metallic": "n5.out", "height": "n2.out" } },
                { "id": "n7", "type": "material", "version": 1, "params": { "relief": 0.14, "wrap": true, "ao_radius": 0.05 }, "inputs": { "stack": "n6.out" } }
              ],
              "outputs": {}
            }
            """;

        var graph = PatinaGraph.LoadIrJson(domeIr, normalConvention: PatinaNormalConvention.OpenGl);

        using var device = FensalirDevice.CreateHeadless(renderSize, renderSize, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount);
        using var instance = evaluator.CreateInstance(graph, matRes, PatinaNormalConvention.OpenGl);
        using var pbrPass = new PbrMeshPass(device, bindless, renderSize, renderSize, frameCount: frameRing.FrameCount);

        var slot0 = frameRing.BeginFrame();
        evaluator.BeginFrame(slot0.Index);
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot0.DirectAllocator))
        {
            evaluator.Evaluate(cmd, slot0.Index, instance);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        // Direct normal-map orientation check on the dome slopes.
        var normalBytes = ReadbackTextureRgba8(device, frameRing, instance.Outputs.NormalChannel.Resource, Format.R8G8B8A8_UNorm, (uint)matRes, (uint)matRes, 0u);
        Vector3 ReadNormal(int px, int py)
        {
            var idx = (py * matRes + px) * 4;
            return new Vector3(
                normalBytes[idx + 0] / 255.0f * 2.0f - 1.0f,
                normalBytes[idx + 1] / 255.0f * 2.0f - 1.0f,
                normalBytes[idx + 2] / 255.0f * 2.0f - 1.0f);
        }

        var leftSlopeN = ReadNormal((int)(matRes * 0.30f), matRes / 2);
        var rightSlopeN = ReadNormal((int)(matRes * 0.70f), matRes / 2);
        var topSlopeN = ReadNormal(matRes / 2, (int)(matRes * 0.30f));   // v = 0.30 -> +Y side of dome
        var bottomSlopeN = ReadNormal(matRes / 2, (int)(matRes * 0.70f)); // v = 0.70 -> -Y side of dome
        Assert.True(leftSlopeN.X < -0.1f && rightSlopeN.X > 0.1f, $"Expected dome X normal tilt, got left={leftSlopeN}, right={rightSlopeN}");
        Assert.True(topSlopeN.Y > 0.1f && bottomSlopeN.Y < -0.1f, $"Expected OpenGL +Y up normal tilt, got top={topSlopeN}, bottom={bottomSlopeN}");

        // Render flat quad in XY plane with ToPbrMaterialGpu() and +X/+Y directional sun.
        var pbrMat = instance.Outputs.ToPbrMaterialGpu();
        using var quadMesh = CreateQuadMesh(device, frameRing, bindless, pbrMat);

        var sunDir = Vector3.Normalize(new Vector3(0.70f, 0.70f, 0.25f));
        var shadowData = new ShadowDataGpu
        {
            LightViewProj0 = Matrix4x4.Identity,
            LightViewProj1 = Matrix4x4.Identity,
            LightViewProj2 = Matrix4x4.Identity,
            LightViewProj3 = Matrix4x4.Identity,
            SplitDistances = new Vector4(10f, 30f, 80f, 200f),
            LightDirAndNormalOffset = new Vector4(sunDir, 0.0f),
            LightColorAndIntensity = new Vector4(1.0f, 1.0f, 1.0f, 6.0f),
            ShadowMapSrv = BindlessSrv.InvalidIndex,
            ShadowMapSize = 1024.0f,
            DepthBias = 0.001f,
            IblIntensity = 0.0f,
        };
        using var shadowUpload = CreateStructuredUploadResource(device.Device, bindless, shadowData, out var shadowSrv);

        try
        {
            var camPos = new Vector3(0.0f, 0.0f, 2.4f);
            var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(MathF.PI / 3.0f, 1.0f, 0.1f, 50.0f);
            var viewProj = view * proj;

            var slot1 = frameRing.BeginFrame();
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot1.DirectAllocator))
            {
                pbrPass.Record(
                    cmd,
                    slot1.Index,
                    viewProj,
                    camPos,
                    [new PbrMeshPass.DrawItem(quadMesh, Matrix4x4.Identity)],
                    new Color4(0.0f, 0.0f, 0.0f, 1.0f),
                    shadowDataSrv: shadowSrv);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var hdr = ReadbackTextureRgba16F(device, frameRing, pbrPass.HdrColor, renderSize, renderSize);

            float SampleHdrLum(int px, int py)
            {
                var idx = (py * (int)renderSize + px) * 4;
                return hdr[idx + 0] * 0.2126f + hdr[idx + 1] * 0.7152f + hdr[idx + 2] * 0.0722f;
            }

            // On screen, the quad fills ~[-1, +1] around center; sample horizontal & vertical midlines of dome slopes.
            // Screen Y=0 is top (+Y world), screen Y=renderSize-1 is bottom (-Y world).
            var rightLit = SampleHdrLum((int)(renderSize * 0.60f), (int)(renderSize * 0.50f));
            var leftLit = SampleHdrLum((int)(renderSize * 0.40f), (int)(renderSize * 0.50f));
            var topLit = SampleHdrLum((int)(renderSize * 0.50f), (int)(renderSize * 0.40f));
            var bottomLit = SampleHdrLum((int)(renderSize * 0.50f), (int)(renderSize * 0.60f));

            Assert.True(rightLit > leftLit * 1.3f, $"Expected +X sun-facing dome slope brighter than -X shadow slope (right={rightLit:F4}, left={leftLit:F4}).");
            Assert.True(topLit > bottomLit * 1.3f, $"Expected +Y sun-facing dome slope brighter than -Y shadow slope (top={topLit:F4}, bottom={bottomLit:F4}).");
        }
        finally
        {
            bindless.Free(shadowSrv);
        }

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Evaluate_BlurPyramid_WarpBy_WeatherId_SplitVec2_AndAllWeatheringChannels_ZeroGbvErrors()
    {
        const int res = 256;

        // Exercises:
        // - blur with sigma=0.08 at 256 (factor=4 -> BlurDown + BlurUp)
        // - stack_hnorm + split_vec2 consuming stack_hnorm.range
        // - tile_random consuming worley.id
        // - warp with BOTH by (Vec2) and by_slope (Gray)
        const string graphIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 17,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "fbm", "version": 2, "params": { "basis": "perlin", "freq": 4, "octaves": 4, "gain": 0.5, "mode": "fbm", "seed": 10 }, "inputs": {} },
                { "id": "n1", "type": "worley", "version": 4, "params": { "scale": 4, "jitter": 0.8, "metric": "euclid", "seed": 20 }, "inputs": {} },
                { "id": "n2", "type": "tile_random", "version": 2, "params": { "seed": 30 }, "inputs": { "id": "n1.id" } },
                { "id": "n3", "type": "blur", "version": 1, "params": { "sigma": 0.08 }, "inputs": { "x": "n1.f1" } },
                { "id": "n4", "type": "stack_hnorm", "version": 1, "params": {}, "inputs": { "h": "n3.out" } },
                { "id": "n5", "type": "split_vec2", "version": 1, "params": {}, "inputs": { "v": "n4.range" } },
                { "id": "n6", "type": "warp", "version": 1, "params": { "amount": 0.04, "freq": 4, "octaves": 2, "seed": 40 }, "inputs": { "x": "n2.color", "by": "n4.range", "by_slope": "n0.out" } },
                { "id": "n7", "type": "sub", "version": 1, "params": {}, "inputs": { "a": "n5.y", "b": "n5.x" } },
                { "id": "n8", "type": "const_gray", "version": 1, "params": { "value": 0.1 }, "inputs": {} },
                { "id": "n9", "type": "mul", "version": 1, "params": {}, "inputs": { "a": "n7.out", "b": "n8.out" } },
                { "id": "n10", "type": "add", "version": 1, "params": {}, "inputs": { "a": "n4.out", "b": "n9.out" } },
                { "id": "n11", "type": "clamp", "version": 1, "params": { "lo": 0.0, "hi": 1.0 }, "inputs": { "x": "n10.out" } },
                { "id": "n12", "type": "const_gray", "version": 1, "params": { "value": 0.6 }, "inputs": {} },
                { "id": "n13", "type": "const_gray", "version": 1, "params": { "value": 0.4 }, "inputs": {} },
                { "id": "n14", "type": "surface", "version": 1, "params": {}, "inputs": { "albedo": "n6.out", "roughness": "n12.out", "metallic": "n13.out", "height": "n11.out" } },
                { "id": "n15", "type": "material", "version": 1, "params": { "relief": 0.04, "wrap": true, "ao_radius": 0.05 }, "inputs": { "stack": "n14.out" } }
              ],
              "outputs": {}
            }
            """;

        var graph = PatinaGraph.LoadIrJson(graphIr);
        using var device = FensalirDevice.CreateHeadless((uint)res, (uint)res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var evaluator = new PatinaMaterialEvaluator(device, bindless, frameCount: frameRing.FrameCount);
        using var instance = evaluator.CreateInstance(graph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true);

        // 1. Baseline identity pack.
        var slot0 = frameRing.BeginFrame();
        evaluator.BeginFrame(slot0.Index);
        PatinaEvalStats stats;
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot0.DirectAllocator))
        {
            stats = evaluator.Evaluate(cmd, slot0.Index, instance);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        Assert.True(stats.ExecutedSteps > 0);
        var baseAlb = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
        var baseMr = ReadbackTextureRgba8(device, frameRing, instance.Outputs.MetallicRoughnessChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
        var baseH = ReadbackTextureR16(device, frameRing, instance.Outputs.HeightChannel.Resource, (uint)res, (uint)res, 0u);
        AssertHasVariance(baseAlb, 4, 0, "WarpedTileColor.R");
        AssertHasVariance(baseH, "SplitVec2BlurHeight");

        // 2. All 5 mesh-map SRVs + Scorch/Rust/Wetness.
        var uniformBytes = new byte[res * res * 4];
        var downNormBytes = new byte[res * res * 4];
        for (var i = 0; i < res * res; i++)
        {
            var idx = i * 4;
            uniformBytes[idx + 0] = 200;
            uniformBytes[idx + 1] = 160;
            uniformBytes[idx + 2] = 120;
            uniformBytes[idx + 3] = 255;

            // Downward normal (0, -1, 0) packed [0, 1] -> (128, 0, 128).
            downNormBytes[idx + 0] = 128;
            downNormBytes[idx + 1] = 0;
            downNormBytes[idx + 2] = 128;
            downNormBytes[idx + 3] = 255;
        }

        using var meshAo = UploadRgba8Texture(device, frameRing, bindless, uniformBytes, (uint)res, "PatinaP1b.MeshAo", out var meshAoSrv);
        using var meshCurv = UploadRgba8Texture(device, frameRing, bindless, uniformBytes, (uint)res, "PatinaP1b.MeshCurv", out var meshCurvSrv);
        using var meshPos = UploadRgba8Texture(device, frameRing, bindless, uniformBytes, (uint)res, "PatinaP1b.MeshPos", out var meshPosSrv);
        using var meshThick = UploadRgba8Texture(device, frameRing, bindless, uniformBytes, (uint)res, "PatinaP1b.MeshThick", out var meshThickSrv);
        using var meshObjDown = UploadRgba8Texture(device, frameRing, bindless, downNormBytes, (uint)res, "PatinaP1b.MeshObjDown", out var meshObjDownSrv);

        try
        {
            var allMaps = new PatinaMeshMapInputs(
                AoSrv: meshAoSrv,
                CurvatureSrv: meshCurvSrv,
                ObjectNormalSrv: meshObjDownSrv,
                PositionSrv: meshPosSrv,
                ThicknessSrv: meshThickSrv);

            var srwOverrides = new PatinaOverrides()
                .SetWeathering(new PatinaWeatheringParams(Scorch: 0.5f, Rust: 0.6f, Wetness: 0.7f, Snow: 0.0f, Seed: 42u));

            var slot1 = frameRing.BeginFrame();
            evaluator.BeginFrame(slot1.Index);
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot1.DirectAllocator))
            {
                _ = evaluator.Evaluate(cmd, slot1.Index, instance, srwOverrides, allMaps);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var srwAlb = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
            var srwMr = ReadbackTextureRgba8(device, frameRing, instance.Outputs.MetallicRoughnessChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);
            Assert.True(ComputeMeanAbsDiffRgba(baseAlb, srwAlb) > 0.02f, "Expected Scorch+Rust+Wetness to alter albedo.");
            Assert.True(ComputeMeanAbsDiffRgba(baseMr, srwMr) > 0.02f, "Expected Scorch+Rust+Wetness to alter ORM.");

            // 3. Snow with ObjectNormalSrv = null (defaults upward (0,1,0)) vs downward ObjectNormalSrv = (0,-1,0).
            var snowUpOverrides = new PatinaOverrides()
                .SetWeathering(new PatinaWeatheringParams(Snow: 0.9f, Seed: 99u));
            var slot2 = frameRing.BeginFrame();
            evaluator.BeginFrame(slot2.Index);
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot2.DirectAllocator))
            {
                _ = evaluator.Evaluate(cmd, slot2.Index, instance, snowUpOverrides, PatinaMeshMapInputs.None);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();
            var snowUpAlb = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);

            var downOnlyMaps = new PatinaMeshMapInputs(ObjectNormalSrv: meshObjDownSrv);
            var slot3 = frameRing.BeginFrame();
            evaluator.BeginFrame(slot3.Index);
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot3.DirectAllocator))
            {
                _ = evaluator.Evaluate(cmd, slot3.Index, instance, snowUpOverrides, downOnlyMaps);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();
            var snowDownAlb = ReadbackTextureRgba8(device, frameRing, instance.Outputs.AlbedoChannel.Resource, Format.R8G8B8A8_UNorm, (uint)res, (uint)res, 0u);

            var lumBase = ComputeMeanLinearLuminance(baseAlb);
            var lumSnowUp = ComputeMeanLinearLuminance(snowUpAlb);
            var lumSnowDown = ComputeMeanLinearLuminance(snowDownAlb);
            Assert.True(lumSnowUp > lumBase + 0.15f, $"Expected Snow with null ObjectNormalSrv to accumulate bright snow (base={lumBase:F3}, snowUp={lumSnowUp:F3}).");
            Assert.True(lumSnowUp > lumSnowDown + 0.15f, $"Expected downward ObjectNormalSrv to suppress snow (snowUp={lumSnowUp:F3}, snowDown={lumSnowDown:F3}).");
            Assert.InRange(MathF.Abs(lumSnowDown - lumBase), 0.0f, 0.005f);
        }
        finally
        {
            bindless.Free(meshAoSrv);
            bindless.Free(meshCurvSrv);
            bindless.Free(meshPosSrv);
            bindless.Free(meshThickSrv);
            bindless.Free(meshObjDownSrv);
        }

        // 4. Weather node with an explicit R32_UInt (Texture2D<uint>) id field (exercising WeatherMix HasId=1 path).
        var idData = new uint[res * res];
        for (var y = 0; y < res; y++)
        {
            for (var x = 0; x < res; x++)
            {
                idData[y * res + x] = (uint)((y / 64) * 4 + (x / 64) + 1);
            }
        }

        const string weatherBaseIr = """
            {
              "patina_ir": 1,
              "kind": "material",
              "seed": 5,
              "wrap": true,
              "nodes": [
                { "id": "n0", "type": "fbm", "version": 2, "params": { "basis": "perlin", "freq": 6, "octaves": 4, "gain": 0.5, "mode": "fbm", "seed": 7 }, "inputs": {} }
              ],
              "outputs": { "height": "n0.out" }
            }
            """;
        var weatherBaseGraph = PatinaGraph.LoadIrJson(weatherBaseIr);
        using var weatherIdInstance = evaluator.CreateInstance(weatherBaseGraph, res, PatinaNormalConvention.OpenGl, enableDirtySubgraphCache: true);

        var idTexRes = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R32_UInt, (uint)res, (uint)res, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.CopyDest);
        var idTracked = new D3D12TrackedResource(idTexRes, ResourceStates.CopyDest, "PatinaTest.WeatherIdU32");
        var idRowPitch = ((uint)res * 4u + 255u) & ~255u;
        var idTotalBytes = (ulong)idRowPitch * (uint)res;
        using var idUpload = device.Device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(idTotalBytes), ResourceStates.GenericRead);
        var idMapped = idUpload.Map<byte>(0, (int)idTotalBytes);
        try
        {
            for (var y = 0; y < res; y++)
            {
                MemoryMarshal.AsBytes(idData.AsSpan(y * res, res)).CopyTo(idMapped.Slice(y * (int)idRowPitch, res * 4));
            }
        }
        finally { idUpload.Unmap(0, null); }

        var idFp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R32_UInt, (uint)res, (uint)res, 1, idRowPitch) };
        var slotUp = frameRing.BeginFrame();
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slotUp.DirectAllocator))
        {
            cmd.CopyTextureRegion(new TextureCopyLocation(idTexRes, 0), 0, 0, 0, new TextureCopyLocation(idUpload, idFp), null);
            idTracked.Transition(cmd, ResourceStates.NonPixelShaderResource);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var idSrv = bindless.AllocateSrv(idTexRes, new ShaderResourceViewDescription
        {
            Format = Format.R32_UInt,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        });
        var idUav = bindless.AllocateUav(idTexRes, null, new UnorderedAccessViewDescription
        {
            Format = Format.R32_UInt,
            ViewDimension = UnorderedAccessViewDimension.Texture2D,
            Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
        });

        var idRef = new PatinaNodeRef("id_src", "id");
        weatherIdInstance.CachedOutputs[idRef] = new PatinaMaterialInstance.CachedSlot
        {
            Resource = idTracked,
            Srv = idSrv,
            Uav = idUav,
            Format = Format.R32_UInt,
            NodeKey = "id-src-fixed",
        };

        var fbmNode = weatherBaseGraph.Nodes[0];
        var weatherNode = new PatinaIrNode(
            "w_id",
            "weather",
            5,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["amount"] = 0.35d,
                ["wear"] = 0.40d,
                ["settle"] = 1.0d,
                ["scale"] = 0.008d,
                ["run_length"] = 0.15d,
                ["run_width"] = 0.004d,
                ["gravity"] = "down",
                ["seed"] = 77L,
            },
            new Dictionary<string, PatinaNodeRef>(StringComparer.Ordinal)
            {
                ["height"] = new("n0", "out"),
                ["id"] = idRef,
            });

        var weatherPlan = new PatinaPlan(
            res,
            5u,
            true,
            "xy",
            PatinaNormalConvention.OpenGl,
            [
                new PatinaScheduledStep(
                    0,
                    fbmNode,
                    "fbm-step",
                    [],
                    [new PatinaStepOutput("out", new("n0", "out"), PatinaFieldType.Gray, 0, Format.R32_Float)]),
                new PatinaScheduledStep(
                    1,
                    weatherNode,
                    "weather-id-step",
                    [
                        new PatinaStepInput("height", new("n0", "out"), PatinaFieldType.Gray, 0, null),
                        new PatinaStepInput("id", idRef, PatinaFieldType.Id, 1, null),
                    ],
                    [
                        new PatinaStepOutput("grime", new("w_id", "grime"), PatinaFieldType.Gray, 2, Format.R32_Float),
                        new PatinaStepOutput("runs", new("w_id", "runs"), PatinaFieldType.Gray, 3, Format.R32_Float),
                        new PatinaStepOutput("worn", new("w_id", "worn"), PatinaFieldType.Gray, 4, Format.R32_Float),
                        new PatinaStepOutput("drift", new("w_id", "drift"), PatinaFieldType.Gray, 5, Format.R32_Float),
                    ]),
            ],
            [],
            new Dictionary<PatinaNodeRef, PatinaConstantValue>(),
            new Dictionary<string, PatinaOutputBinding>(StringComparer.Ordinal)
            {
                ["height"] = new("height", new("w_id", "grime"), PatinaFieldType.Gray, 2, Format.R32_Float, null),
                ["roughness"] = new("roughness", new("w_id", "runs"), PatinaFieldType.Gray, 3, Format.R32_Float, null),
                ["ao"] = new("ao", new("w_id", "worn"), PatinaFieldType.Gray, 4, Format.R32_Float, null),
            },
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["n0"] = "fbm-step",
                ["w_id"] = "weather-id-step",
            },
            [],
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));

        var slot4 = frameRing.BeginFrame();
        evaluator.BeginFrame(slot4.Index);
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot4.DirectAllocator))
        {
            var weatherStats = evaluator.EvaluatePlan(cmd, slot4.Index, weatherIdInstance, weatherPlan);
            Assert.Equal(2, weatherStats.ExecutedSteps);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var grimeHeight = ReadbackTextureR16(device, frameRing, weatherIdInstance.Outputs.HeightChannel.Resource, (uint)res, (uint)res, 0u);
        var wornAo = ReadbackTextureR8(device, frameRing, weatherIdInstance.Outputs.OcclusionChannel.Resource, (uint)res, (uint)res, 0u);
        AssertHasVariance(grimeHeight, "WeatherIdGrime");
        AssertHasVariance(wornAo, 1, 0, "WeatherIdWorn");

        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
    }

    private static uint FindCenteredWorleySeed()
    {
        static uint Lowbias32(uint v)
        {
            var x = v;
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }
        static uint HashSeed(uint s, uint ns) => Lowbias32(s ^ Lowbias32(ns + 0x9e3779b9u));
        static uint Hash2(uint s, uint x, uint y) => Lowbias32(Lowbias32(s ^ x) ^ (y * 0x85ebca6bu));
        static float U01(uint h) => (h >> 8) * (1.0f / 16777216.0f);

        for (uint seed = 0; seed < 10_000; seed++)
        {
            var s = HashSeed(0u, seed);
            var so = HashSeed(s, 0x0ff5e7u);
            var ox = U01(Hash2(so, 0u, 0u));
            var oy = U01(Hash2(so, 1u, 0u));
            // Cell (0,0) center is at c=(0.5, 0.5) => uv = (0.5 - o) mod 1.
            // When ox and oy are near 0 (or near 1), peak UV is right at (0.5, 0.5).
            var dx = MathF.Min(ox, 1.0f - ox);
            var dy = MathF.Min(oy, 1.0f - oy);
            if (dx < 0.03f && dy < 0.03f)
            {
                return seed;
            }
        }
        throw new InvalidOperationException("Failed to find centered Worley seed.");
    }

    private static GltfGpuMesh CreateQuadMesh(
        FensalirDevice fensalirDevice,
        FrameRing frameRing,
        BindlessHeap bindless,
        in PbrMaterialGpu material)
    {
        var vertices = new PbrVertex[]
        {
            new() { Position = new(-1f, -1f, 0f), Normal = Vector3.UnitZ, Uv = new(0f, 1f) },
            new() { Position = new( 1f, -1f, 0f), Normal = Vector3.UnitZ, Uv = new(1f, 1f) },
            new() { Position = new( 1f,  1f, 0f), Normal = Vector3.UnitZ, Uv = new(1f, 0f) },
            new() { Position = new(-1f,  1f, 0f), Normal = Vector3.UnitZ, Uv = new(0f, 0f) },
        };
        var indices = new uint[] { 0u, 1u, 2u, 0u, 2u, 3u };
        var materials = new[] { material };

        var resources = new List<ID3D12Resource>();
        var srvs = new List<BindlessSrv>();
        var uploads = new List<ID3D12Resource>();

        var slot = frameRing.BeginFrame();
        using var cmd = fensalirDevice.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

        BindlessSrv UploadBuf<T>(ReadOnlySpan<T> data, string name) where T : unmanaged
        {
            var byteSize = (ulong)(Unsafe.SizeOf<T>() * data.Length);
            var def = fensalirDevice.Device.CreateCommittedResource(HeapType.Default, ResourceDescription.Buffer(byteSize), ResourceStates.CopyDest);
            def.Name = name;
            var up = fensalirDevice.Device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(byteSize), ResourceStates.GenericRead);
            var map = up.Map<byte>(0, (int)byteSize);
            try { MemoryMarshal.AsBytes(data).CopyTo(map); } finally { up.Unmap(0, null); }
            cmd.CopyBufferRegion(def, 0, up, 0, byteSize);
            cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(def, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource));
            var srv = bindless.AllocateSrv(def, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = (uint)data.Length, StructureByteStride = (uint)Unsafe.SizeOf<T>() },
            });
            resources.Add(def);
            uploads.Add(up);
            srvs.Add(srv);
            return srv;
        }

        var vSrv = UploadBuf<PbrVertex>(vertices, "PatinaQuad.VB");
        var iSrv = UploadBuf<uint>(indices, "PatinaQuad.IB");
        var mSrv = UploadBuf<PbrMaterialGpu>(materials, "PatinaQuad.Mat");
        cmd.Close();
        fensalirDevice.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(fensalirDevice.DirectQueue);
        fensalirDevice.WaitForIdle();
        foreach (var u in uploads) u.Dispose();

        return new GltfGpuMesh(
            bindless,
            "PatinaDomeQuad",
            vSrv,
            iSrv,
            mSrv,
            [new PbrSubMesh(0u, 6u, 0u, Matrix4x4.Identity, DoubleSided: false, AlphaMode: 0u)],
            new(-1f, -1f, 0f),
            new(1f, 1f, 0f),
            resources,
            srvs);
    }

    private static ID3D12Resource CreateStructuredUploadResource<T>(
        ID3D12Device device,
        BindlessHeap bindless,
        in T value,
        out BindlessSrv srv)
        where T : unmanaged
    {
        var byteSize = (ulong)Unsafe.SizeOf<T>();
        var res = device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(byteSize), ResourceStates.GenericRead);
        var map = res.Map<byte>(0, (int)byteSize);
        try { MemoryMarshal.Write(map, in value); } finally { res.Unmap(0, null); }
        srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = 1, StructureByteStride = (uint)byteSize },
        });
        return res;
    }

    private static D3D12TrackedResource UploadRgba8Texture(
        FensalirDevice device,
        FrameRing frameRing,
        BindlessHeap bindless,
        ReadOnlySpan<byte> rgba,
        uint size,
        string name,
        out BindlessSrv srv)
    {
        var res = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, size, size, 1, 1),
            ResourceStates.CopyDest);
        res.Name = name;
        var rowPitch = ((size * 4u) + 255u) & ~255u;
        var totalBytes = (ulong)rowPitch * size;
        using var upload = device.Device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(totalBytes), ResourceStates.GenericRead);
        var mapped = upload.Map<byte>(0, (int)totalBytes);
        try
        {
            for (var y = 0; y < (int)size; y++)
            {
                rgba.Slice(y * (int)size * 4, (int)size * 4).CopyTo(mapped.Slice(y * (int)rowPitch, (int)size * 4));
            }
        }
        finally
        {
            upload.Unmap(0, null);
        }

        var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R8G8B8A8_UNorm, size, size, 1, rowPitch) };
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
            Format = Format.R8G8B8A8_UNorm,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        });
        return new D3D12TrackedResource(res, ResourceStates.NonPixelShaderResource, name);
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
        finally { rb.Unmap(0, null); }
        return result;
    }

    private static byte[] ReadbackTextureR8(
        FensalirDevice device, FrameRing frameRing, D3D12TrackedResource tex, uint w, uint h, uint mip)
    {
        var rowPitch = (w + 255u) & ~255u;
        var total = (ulong)rowPitch * h;
        using var rb = device.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(total), ResourceStates.CopyDest);
        var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R8_UNorm, w, h, 1, rowPitch) };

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

    private static ushort[] ReadbackTextureR16(
        FensalirDevice device, FrameRing frameRing, D3D12TrackedResource tex, uint w, uint h, uint mip)
    {
        var rowPitch = ((w * 2u) + 255u) & ~255u;
        var total = (ulong)rowPitch * h;
        using var rb = device.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(total), ResourceStates.CopyDest);
        var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R16_UNorm, w, h, 1, rowPitch) };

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

        var result = new ushort[w * h];
        var span = rb.Map<byte>(0, (int)total);
        try
        {
            for (var y = 0; y < (int)h; y++)
            {
                var row = MemoryMarshal.Cast<byte, ushort>(span.Slice(y * (int)rowPitch, (int)w * 2));
                row.CopyTo(result.AsSpan(y * (int)w, (int)w));
            }
        }
        finally { rb.Unmap(0, null); }
        return result;
    }

    private static float[] ReadbackTextureRgba16F(
        FensalirDevice device, FrameRing frameRing, D3D12TrackedResource tex, uint w, uint h)
    {
        var rowPitch = ((w * 8u) + 255u) & ~255u;
        var total = (ulong)rowPitch * h;
        using var rb = device.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(total), ResourceStates.CopyDest);
        var fp = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(Format.R16G16B16A16_Float, w, h, 1, rowPitch) };

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(rb, fp), 0, 0, 0, new TextureCopyLocation(tex.Resource, 0), null);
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
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice(y * (int)rowPitch, (int)w * 8));
                var dstOff = y * (int)w * 4;
                for (var i = 0; i < (int)w * 4; i++)
                {
                    result[dstOff + i] = (float)row[i];
                }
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

    private static (float SeamX, float SeamY, float InteriorDx, float InteriorDy) MeasurePeriodicSeamAndInteriorRgba8(byte[] data, int res)
    {
        double seamX = 0;
        double seamY = 0;
        double intDx = 0;
        double intDy = 0;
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
        double seamX = 0;
        double seamY = 0;
        double intDx = 0;
        double intDy = 0;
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

    private static float ComputeMeanAbsDiffRgba(byte[] a, byte[] b)
    {
        double sum = 0;
        var count = a.Length / 4;
        for (var i = 0; i < count; i++)
        {
            var idx = i * 4;
            sum += (Math.Abs(a[idx] - b[idx]) + Math.Abs(a[idx + 1] - b[idx + 1]) + Math.Abs(a[idx + 2] - b[idx + 2])) / (255.0 * 3.0);
        }
        return (float)(sum / count);
    }

    private static float ComputeHalfMeanAbsDiffRgba(byte[] a, byte[] b, int res, bool topHalf)
    {
        double sum = 0;
        var yStart = topHalf ? 0 : res / 2;
        var yEnd = topHalf ? res / 2 : res;
        var count = (yEnd - yStart) * res;
        for (var y = yStart; y < yEnd; y++)
        {
            for (var x = 0; x < res; x++)
            {
                var idx = (y * res + x) * 4;
                sum += Math.Abs(a[idx] - b[idx]) + Math.Abs(a[idx + 1] - b[idx + 1]) + Math.Abs(a[idx + 2] - b[idx + 2]);
            }
        }
        return (float)(sum / (count * 3.0));
    }

    private static float ComputeMeanLinearLuminance(byte[] srgbRgba)
    {
        static float SrgbToLin(byte b)
        {
            var c = b / 255.0f;
            return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }

        double sum = 0;
        var count = srgbRgba.Length / 4;
        for (var i = 0; i < count; i++)
        {
            var idx = i * 4;
            var r = SrgbToLin(srgbRgba[idx + 0]);
            var g = SrgbToLin(srgbRgba[idx + 1]);
            var b = SrgbToLin(srgbRgba[idx + 2]);
            sum += r * 0.2126f + g * 0.7152f + b * 0.0722f;
        }
        return (float)(sum / count);
    }

    private static string GetBuilding00CrepisPlasterIrJson()
    {
        if (File.Exists(ScratchIrPath))
        {
            return File.ReadAllText(ScratchIrPath);
        }

        return FallbackBuilding00CrepisPlasterIrJson;
    }

    private const string FallbackBuilding00CrepisPlasterIrJson = """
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
