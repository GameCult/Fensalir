using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;
using Xunit.Abstractions;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class CutA2aNebulaVolumetricsTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Cpu")]
    public void HeightFogParamsGpu_And_VolumetricFrameParamsGpu_Layout_Factories_And_ZFarValidation()
    {
        Assert.Equal(176, Marshal.SizeOf<HeightFogParamsGpu>());
        Assert.Equal(176, Unsafe.SizeOf<HeightFogParamsGpu>());
        Assert.Equal(0, Marshal.SizeOf<HeightFogParamsGpu>() % 16);
        Assert.Equal(160, (int)Marshal.OffsetOf<HeightFogParamsGpu>(nameof(HeightFogParamsGpu.Flags)));
        Assert.Equal(164, (int)Marshal.OffsetOf<HeightFogParamsGpu>(nameof(HeightFogParamsGpu.FlowScrollY)));
        Assert.Equal(168, (int)Marshal.OffsetOf<HeightFogParamsGpu>(nameof(HeightFogParamsGpu.NoiseSpeed)));
        Assert.Equal(172, (int)Marshal.OffsetOf<HeightFogParamsGpu>(nameof(HeightFogParamsGpu.NebulaSunScatterScale)));

        Assert.Equal(688, Marshal.SizeOf<VolumetricFrameParamsGpu>());
        Assert.Equal(688, Unsafe.SizeOf<VolumetricFrameParamsGpu>());
        Assert.Equal(0, Marshal.SizeOf<VolumetricFrameParamsGpu>() % 16);
        Assert.Equal(672, (int)Marshal.OffsetOf<VolumetricFrameParamsGpu>(nameof(VolumetricFrameParamsGpu.FluidScatterSrv)));
        Assert.Equal(676, (int)Marshal.OffsetOf<VolumetricFrameParamsGpu>(nameof(VolumetricFrameParamsGpu.FluidSpanSrv)));
        Assert.Equal(680, (int)Marshal.OffsetOf<VolumetricFrameParamsGpu>(nameof(VolumetricFrameParamsGpu.FluidPad0)));
        Assert.Equal(684, (int)Marshal.OffsetOf<VolumetricFrameParamsGpu>(nameof(VolumetricFrameParamsGpu.FluidPad1)));

        var valley = HeightFogParamsGpu.FromValleyFog();
        Assert.Equal(0u, valley.Flags);
        Assert.Equal(0f, valley.FlowScrollY);
        Assert.Equal(0f, valley.NoiseSpeed);
        Assert.Equal(1.0f, valley.NebulaSunScatterScale);
        Assert.Equal(BindlessSrv.InvalidIndex, valley.SurfaceHeightSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, valley.PatchSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, valley.PatchHeightSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, valley.TintSrv);

        var nebula = HeightFogParamsGpu.FromNebula(
            fillDensity: 0.02f,
            fillDistance: 120f,
            fillExponent: 1.2f,
            fillOffset: 0f,
            patchDensity: 0.04f,
            floorOffset: 0f,
            floorBlend: 2f,
            patchBlend: 4f,
            luminance: 1.0f,
            extinction: 1.0f,
            tintLodExponent: -0.45f,
            safetyDistance: 10f);
        Assert.Equal((uint)(HeightFogFlags.NebulaEmissive | HeightFogFlags.FlowDisplaceY), nebula.Flags);
        Assert.Equal(414.2167f, nebula.NoiseScale);
        Assert.Equal(200.0f, nebula.FlowScale);
        Assert.Equal(0f, nebula.FlowScrollY);
        Assert.Equal(0.0025f, nebula.NoiseSpeed);
        Assert.Equal(0f, nebula.NebulaSunScatterScale);
        Assert.Equal(BindlessSrv.InvalidIndex, nebula.SurfaceHeightSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, nebula.PatchSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, nebula.PatchHeightSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, nebula.TintSrv);

        Assert.Throws<ArgumentOutOfRangeException>(() => VolumetricPass.ValidateAndClampZFar(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => VolumetricPass.ValidateAndClampZFar(float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => VolumetricPass.ValidateAndClampZFar(float.NegativeInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => VolumetricPass.ValidateAndClampZFar(VolumetricPass.DefaultZNear));
        Assert.Throws<ArgumentOutOfRangeException>(() => VolumetricPass.ValidateAndClampZFar(0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => VolumetricPass.ValidateAndClampZFar(-5f));

        Assert.Equal(VolumetricPass.DefaultZNear + 1.0f, VolumetricPass.ValidateAndClampZFar(0.5f));
        Assert.Equal(VolumetricPass.DefaultZFar, VolumetricPass.ValidateAndClampZFar(VolumetricPass.DefaultZFar));
        Assert.Equal(1800.0f, VolumetricPass.ValidateAndClampZFar(1800.0f));
        Assert.Equal(VolumetricPass.MaxZFar, VolumetricPass.ValidateAndClampZFar(9000.0f));
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void NebulaVolumetrics_G1NegativeTintMip_G3ZFar1800_G4FlowDisplaceY_AndValleyParity_ZeroGbvErrors()
    {
        const uint w = 64;
        const uint h = 64;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Full, frameCount: frameRing.FrameCount);

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var rbG1High = CreateReadback(device.Device, hdrBytes);
        using var rbG1Low = CreateReadback(device.Device, hdrBytes);
        using var rbG1NebulaLuma = CreateReadback(device.Device, hdrBytes);
        using var rbG1ValleyLuma = CreateReadback(device.Device, hdrBytes);
        using var rbG3DefaultZFar = CreateReadback(device.Device, hdrBytes);
        using var rbG3ZFar1800 = CreateReadback(device.Device, hdrBytes);
        using var rbG4NoAmp = CreateReadback(device.Device, hdrBytes);
        using var rbG4Cycle0 = CreateReadback(device.Device, hdrBytes);
        using var rbG4CycleQuarter = CreateReadback(device.Device, hdrBytes);
        using var rbValleySanity = CreateReadback(device.Device, hdrBytes);

        // Upload test textures once:
        // 1) 6-mip 32x32 TintSrv (mip 0..1 = Red, mip 2 = Purple, mips 3..5 = Blue)
        // 2) 4x64 PatchSrv slab for G3 (v in [0.25, 0.75] = 255, outside [0.1875, 0.8125] = 0)
        // 3) 1x1 white PatchSrv for G4
        using var tintTex = UploadSolidMipTexture2D(
            device, frameRing, bindless, 32, 32,
            [
                (255, 0, 0, 255),
                (255, 0, 0, 255),
                (128, 0, 128, 255),
                (0, 0, 255, 255),
                (0, 0, 255, 255),
                (0, 0, 255, 255),
            ],
            "Fensalir.Test.NebulaTint6Mip",
            out var tintSrv);

        var slabRows = new byte[4 * 64 * 4];
        for (var y = 0; y < 64; y++)
        {
            byte val = (y >= 16 && y <= 47) ? (byte)255 : (byte)0;
            for (var x = 0; x < 4; x++)
            {
                var idx = (y * 4 + x) * 4;
                slabRows[idx + 0] = val;
                slabRows[idx + 1] = val;
                slabRows[idx + 2] = val;
                slabRows[idx + 3] = val;
            }
        }
        using var slabPatchTex = UploadTexture2D(
            device, frameRing, bindless, 4, 64, slabRows, "Fensalir.Test.NebulaSlabPatch", out var slabPatchSrv);

        using var whitePatchTex = UploadTexture2D(
            device, frameRing, bindless, 1, 1, [255, 255, 255, 255], "Fensalir.Test.NebulaWhitePatch", out var whitePatchSrv);

        try
        {
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, 0.25f, 4000f);

            // ================================================================
            // G1: Decoupled 6-mip TintSrv (PatchSrv = null), negative TintLodExponent, luminous ambient vs valley
            // ================================================================
            var g1CamPos = Vector3.Zero;
            var g1View = Matrix4x4.CreateLookAt(g1CamPos, new Vector3(0f, 0f, -10f), Vector3.UnitY);
            var g1Vp = g1View * proj;

            var g1HighNebula = HeightFogParamsGpu.FromNebula(
                fillDensity: 2.0f,
                fillDistance: 100_000f,
                fillExponent: 1.0f,
                fillOffset: 0f,
                patchDensity: 0f,
                floorOffset: 0f,
                floorBlend: 1f,
                patchBlend: 1f,
                luminance: 1.0f,
                extinction: 1.0f,
                tintLodExponent: -0.45f,
                safetyDistance: 0f,
                albedo: Vector3.One,
                noiseAmplitude: 0f,
                flowAmplitude: 0f,
                patchSrv: null,
                tintSrv: tintSrv.Index);

            var g1LowNebula = HeightFogParamsGpu.FromNebula(
                fillDensity: 0.02f,
                fillDistance: 100_000f,
                fillExponent: 1.0f,
                fillOffset: 0f,
                patchDensity: 0f,
                floorOffset: 0f,
                floorBlend: 1f,
                patchBlend: 1f,
                luminance: 1.0f,
                extinction: 1.0f,
                tintLodExponent: -0.45f,
                safetyDistance: 0f,
                albedo: Vector3.One,
                noiseAmplitude: 0f,
                flowAmplitude: 0f,
                patchSrv: null,
                tintSrv: tintSrv.Index);

            var g1NeutralNebula = HeightFogParamsGpu.FromNebula(
                fillDensity: 2.0f,
                fillDistance: 100_000f,
                fillExponent: 1.0f,
                fillOffset: 0f,
                patchDensity: 0f,
                floorOffset: 0f,
                floorBlend: 1f,
                patchBlend: 1f,
                luminance: 1.0f,
                extinction: 1.0f,
                tintLodExponent: -0.45f,
                safetyDistance: 0f,
                albedo: Vector3.One,
                noiseAmplitude: 0f,
                flowAmplitude: 0f,
                patchSrv: null,
                tintSrv: null);

            var g1Valley = HeightFogParamsGpu.FromValleyFog(
                density: 2.0f,
                maxDistance: 500f,
                albedo: Vector3.One,
                noiseAmplitude: 0f);

            RenderVolumetricSkyFrame(device, frameRing, pbrPass, atmospherePass, volumetricPass, g1Vp, g1CamPos, g1HighNebula, sunDir, sunIntensity: 0f, frameIndex: 0u, rbG1High, hdrFootprint, bakeAtmosphere: true);
            volumetricPass.ResetHistory();
            RenderVolumetricSkyFrame(device, frameRing, pbrPass, atmospherePass, volumetricPass, g1Vp, g1CamPos, g1LowNebula, sunDir, sunIntensity: 0f, frameIndex: 1u, rbG1Low, hdrFootprint);
            volumetricPass.ResetHistory();
            RenderVolumetricSkyFrame(device, frameRing, pbrPass, atmospherePass, volumetricPass, g1Vp, g1CamPos, g1NeutralNebula, sunDir, sunIntensity: 0f, frameIndex: 2u, rbG1NebulaLuma, hdrFootprint);
            volumetricPass.ResetHistory();
            RenderVolumetricSkyFrame(device, frameRing, pbrPass, atmospherePass, volumetricPass, g1Vp, g1CamPos, g1Valley, sunDir, sunIntensity: 0f, frameIndex: 3u, rbG1ValleyLuma, hdrFootprint);

            // ================================================================
            // G3: Configurable zFar (500m vs 1800m) + ArgumentOutOfRangeException validation
            // ================================================================
            {
                var slot = frameRing.BeginFrame();
                var camSrv = pbrPass.UpdateFrameCamera(slot.Index, g1Vp, g1Vp, g1Vp, g1CamPos, Vector2.Zero, Vector2.Zero);
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                Assert.Throws<ArgumentOutOfRangeException>(() => volumetricPass.RecordAsyncCompute(
                    cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                    HeightFogParamsGpu.None, CloudParamsGpu.None, [], sunDir, 0f, zFar: float.NaN));
                Assert.Throws<ArgumentOutOfRangeException>(() => volumetricPass.RecordAsyncCompute(
                    cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                    HeightFogParamsGpu.None, CloudParamsGpu.None, [], sunDir, 0f, zFar: 0.1f));
                cmd.Close();
                frameRing.EndFrame(device.DirectQueue);
            }

            // Camera looking along +Z so slab at Z in [900, 1200]m lies strictly beyond default zFar=500m.
            var g3CamPos = Vector3.Zero;
            var g3View = Matrix4x4.CreateLookAt(g3CamPos, new Vector3(0f, 0f, 10f), Vector3.UnitY);
            var g3Vp = g3View * proj;
            var g3SlabNebula = HeightFogParamsGpu.FromNebula(
                fillDensity: 0f,
                fillDistance: 0f,
                fillExponent: 1f,
                fillOffset: 0f,
                patchDensity: 0.02f,
                floorOffset: 100f,
                floorBlend: 1f,
                patchBlend: 1f,
                luminance: 1.5f,
                extinction: 1.0f,
                tintLodExponent: 0f,
                safetyDistance: 0f,
                maxDistance: 4000f,
                albedo: Vector3.One,
                noiseAmplitude: 0f,
                flowAmplitude: 0f,
                gridTransform: new Vector4(0f, 1.0f / 600.0f, 0.5f, -1.25f),
                patchSrv: slabPatchSrv.Index);

            volumetricPass.ResetHistory();
            RenderVolumetricSkyFrame(device, frameRing, pbrPass, atmospherePass, volumetricPass, g3Vp, g3CamPos, g3SlabNebula, sunDir, sunIntensity: 0f, frameIndex: 4u, rbG3DefaultZFar, hdrFootprint);
            volumetricPass.ResetHistory();
            RenderVolumetricSkyFrame(device, frameRing, pbrPass, atmospherePass, volumetricPass, g3Vp, g3CamPos, g3SlabNebula, sunDir, sunIntensity: 0f, frameIndex: 5u, rbG3ZFar1800, hdrFootprint, zFar: 1800f);

            // ================================================================
            // G4: Dual-phase FlowDisplaceY with negative NoiseAmplitude=-36.17 & NoiseExponent=-0.25 + Valley sanity
            // ================================================================
            var g4CamPos = new Vector3(0f, 20f, 0f);
            var g4View = Matrix4x4.CreateLookAt(g4CamPos, new Vector3(0f, 20f, 10f), Vector3.UnitY);
            var g4Vp = g4View * proj;

            var g4NoAmp = HeightFogParamsGpu.FromNebula(
                fillDensity: 0f,
                fillDistance: 0f,
                fillExponent: 1f,
                fillOffset: 0f,
                patchDensity: 0.05f,
                floorOffset: 20f,
                floorBlend: 200f,
                patchBlend: 200f,
                luminance: 1.5f,
                extinction: 1.0f,
                tintLodExponent: 0f,
                safetyDistance: 80f,
                albedo: Vector3.One,
                noiseExponent: -0.25f,
                noiseAmplitude: 0f,
                flowCycle: 0.0f,
                flowPeriod: 16f,
                flowScale: 20f,
                flowAmplitude: 20f,
                flowScroll: 0.1f,
                patchSrv: whitePatchSrv.Index,
                flowScrollY: 0.25f,
                noiseSpeed: 0.0025f);

            var g4Cycle0 = g4NoAmp with { NoiseAmplitude = -36.17f, FlowCycle = 0.0f };
            var g4CycleQuarter = g4NoAmp with { NoiseAmplitude = -36.17f, FlowCycle = 0.25f };
            var valleySanity = HeightFogParamsGpu.FromValleyFog(density: 0.015f, maxDistance: 400f);

            volumetricPass.ResetHistory();
            RenderVolumetricSkyFrame(device, frameRing, pbrPass, atmospherePass, volumetricPass, g4Vp, g4CamPos, g4NoAmp, sunDir, sunIntensity: 0f, frameIndex: 6u, rbG4NoAmp, hdrFootprint);
            volumetricPass.ResetHistory();
            RenderVolumetricSkyFrame(device, frameRing, pbrPass, atmospherePass, volumetricPass, g4Vp, g4CamPos, g4Cycle0, sunDir, sunIntensity: 0f, frameIndex: 7u, rbG4Cycle0, hdrFootprint);
            volumetricPass.ResetHistory();
            RenderVolumetricSkyFrame(device, frameRing, pbrPass, atmospherePass, volumetricPass, g4Vp, g4CamPos, g4CycleQuarter, sunDir, sunIntensity: 0f, frameIndex: 8u, rbG4CycleQuarter, hdrFootprint);
            volumetricPass.ResetHistory();
            RenderVolumetricSkyFrame(device, frameRing, pbrPass, atmospherePass, volumetricPass, g4Vp, g4CamPos, valleySanity, sunDir, sunIntensity: 18f, frameIndex: 9u, rbValleySanity, hdrFootprint);

            device.WaitForIdle();
            AssertNoDebugErrors(device);

            // Readbacks & assertions
            var g1HighPx = ReadRgba16fAssertFinite(rbG1High, hdrFootprint, w, h);
            var g1LowPx = ReadRgba16fAssertFinite(rbG1Low, hdrFootprint, w, h);
            var g1NebLumaPx = ReadRgba16fAssertFinite(rbG1NebulaLuma, hdrFootprint, w, h);
            var g1ValLumaPx = ReadRgba16fAssertFinite(rbG1ValleyLuma, hdrFootprint, w, h);
            var g3DefaultPx = ReadRgba16fAssertFinite(rbG3DefaultZFar, hdrFootprint, w, h);
            var g3Z1800Px = ReadRgba16fAssertFinite(rbG3ZFar1800, hdrFootprint, w, h);
            var g4NoAmpPx = ReadRgba16fAssertFinite(rbG4NoAmp, hdrFootprint, w, h);
            var g4Cycle0Px = ReadRgba16fAssertFinite(rbG4Cycle0, hdrFootprint, w, h);
            var g4CycleQPX = ReadRgba16fAssertFinite(rbG4CycleQuarter, hdrFootprint, w, h);
            var valleySanityPx = ReadRgba16fAssertFinite(rbValleySanity, hdrFootprint, w, h);

            var cHigh = AverageCenter(g1HighPx, w, h);
            var cLow = AverageCenter(g1LowPx, w, h);
            var cNebLuma = Luma(AverageCenter(g1NebLumaPx, w, h));
            var cValLuma = Luma(AverageCenter(g1ValLumaPx, w, h));

            Assert.True(cHigh.X > cHigh.Z * 2.0f, $"G1 high-density nebula should sample mip 0 Red (R > 2*B), got ({cHigh.X:F4},{cHigh.Y:F4},{cHigh.Z:F4})");
            Assert.True(cLow.Z > cLow.X * 2.0f, $"G1 low-density nebula should sample mips 3..5 Blue (B > 2*R), got ({cLow.X:F4},{cLow.Y:F4},{cLow.Z:F4})");
            Assert.True(cNebLuma > 0.4f, $"G1 nebula luminous ambient expected luma > 0.4, got {cNebLuma:F4}");
            Assert.True(cValLuma < 0.1f, $"G1 valley mode with same Luminance=1 expected luma < 0.1, got {cValLuma:F4}");

            var cG3Default = AverageCenter(g3DefaultPx, w, h);
            var cG3Z1800 = AverageCenter(g3Z1800Px, w, h);
            Assert.True(cG3Default.X < 1e-4f && cG3Default.Y < 1e-4f && cG3Default.Z < 1e-4f,
                $"G3 omitted zFar=500m should miss 900..1200m slab (< 1e-4), got ({cG3Default.X:F6},{cG3Default.Y:F6},{cG3Default.Z:F6})");
            Assert.True(Luma(cG3Z1800) > 0.05f,
                $"G3 zFar=1800m should capture 900..1200m slab (luma > 0.05), got luma={Luma(cG3Z1800):F4}");

            var deltaVsNoAmp = MeanAbsRgbDelta(g4Cycle0Px, g4NoAmpPx);
            var deltaFlowCycle = MeanAbsRgbDelta(g4CycleQPX, g4Cycle0Px);
            var cValleySanity = AverageCenter(valleySanityPx, w, h);

            Assert.True(deltaVsNoAmp > 1e-3f, $"G4 NoiseAmplitude=-36.17 should differ from 0, delta={deltaVsNoAmp:F6}");
            Assert.True(deltaFlowCycle > 1e-4f, $"G4 FlowCycle 0.0 -> 0.25 should produce billow delta, delta={deltaFlowCycle:F6}");
            Assert.True(Luma(cValleySanity) > 1e-4f, $"Valley fog sanity expected non-zero radiance, got luma={Luma(cValleySanity):F6}");
        }
        finally
        {
            bindless.Free(tintSrv);
            bindless.Free(slabPatchSrv);
            bindless.Free(whitePatchSrv);
        }
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void Dxc_Compiles_VolumetricMarchSpecializations_AndShrinksNoBricksDxil()
    {
        var shaderPath = Path.Combine(AppContext.BaseDirectory, "Shaders", "VolumetricMarch.cs.hlsl");
        var compiler = new DxcShaderCompiler();

        var noBricks = compiler.LoadOrCompile(
            shaderPath, "main", DxcShaderCompiler.DefaultComputeProfile, defines: ["VOL_ENABLE_BRICKS=0"]);
        var withBricks = compiler.LoadOrCompile(
            shaderPath, "main", DxcShaderCompiler.DefaultComputeProfile, defines: ["VOL_ENABLE_BRICKS=1"]);

        var resolvePath = Path.Combine(AppContext.BaseDirectory, "Shaders", "VolumetricResolve.cs.hlsl");
        var resolveNoBricks = compiler.LoadOrCompile(
            resolvePath, "main", DxcShaderCompiler.DefaultComputeProfile, defines: ["VOL_ENABLE_BRICKS=0"]);
        var resolveWithBricks = compiler.LoadOrCompile(
            resolvePath, "main", DxcShaderCompiler.DefaultComputeProfile, defines: ["VOL_ENABLE_BRICKS=1"]);

        output.WriteLine($"VolumetricMarch.cs.hlsl DXIL sizes: VOL_ENABLE_BRICKS=0 -> {noBricks.Length} bytes, VOL_ENABLE_BRICKS=1 -> {withBricks.Length} bytes");
        output.WriteLine($"VolumetricResolve.cs.hlsl DXIL sizes: VOL_ENABLE_BRICKS=0 -> {resolveNoBricks.Length} bytes, VOL_ENABLE_BRICKS=1 -> {resolveWithBricks.Length} bytes");

        Assert.True(noBricks.Length > 0);
        Assert.True(withBricks.Length > 0);
        Assert.True(
            noBricks.Length < withBricks.Length,
            $"Expected VolumetricMarch VOL_ENABLE_BRICKS=0 ({noBricks.Length} B) < VOL_ENABLE_BRICKS=1 ({withBricks.Length} B).");
        Assert.True(
            resolveNoBricks.Length < resolveWithBricks.Length,
            $"Expected VolumetricResolve VOL_ENABLE_BRICKS=0 ({resolveNoBricks.Length} B) < VOL_ENABLE_BRICKS=1 ({resolveWithBricks.Length} B).");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void TwoSequentialDevices_NebulaVolumetric_NoGbvStall_ZeroErrors()
    {
        (double CtorSeconds, double MarchSeconds, float CenterLuma) RunDeviceNebulaSession(
            uint width,
            uint height,
            bool simulateResize)
        {
            var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
            var nebula = HeightFogParamsGpu.FromNebula(
                fillDensity: 0.04f,
                fillDistance: 200f,
                fillExponent: 1.0f,
                fillOffset: 0f,
                patchDensity: 0f,
                floorOffset: 0f,
                floorBlend: 1f,
                patchBlend: 1f,
                luminance: 1.2f,
                extinction: 1.0f,
                tintLodExponent: 0f,
                safetyDistance: 0f,
                albedo: new Vector3(0.6f, 0.8f, 1.0f),
                noiseAmplitude: 0f,
                flowAmplitude: 0f);

            var swCtor = Stopwatch.StartNew();
            using var device = FensalirDevice.CreateHeadless(width, height, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            var pbrPass = new PbrMeshPass(device, bindless, width, height, frameCount: frameRing.FrameCount);
            using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
            var volumetricPass = new VolumetricPass(device, bindless, width, height, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount);
            swCtor.Stop();

            try
            {
                if (simulateResize)
                {
                    volumetricPass.Dispose();
                    pbrPass.Dispose();
                    width += 32u;
                    height += 16u;
                    device.Resize(width, height);
                    pbrPass = new PbrMeshPass(device, bindless, width, height, frameCount: frameRing.FrameCount);
                    volumetricPass = new VolumetricPass(device, bindless, width, height, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount);
                }

                var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)width / height, 0.25f, 4000f);
                var camPos = Vector3.Zero;
                var view = Matrix4x4.CreateLookAt(camPos, new Vector3(0f, 0f, -10f), Vector3.UnitY);
                var vp = view * proj;

                var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, width, height, out var hdrBytes);
                using var rb = CreateReadback(device.Device, hdrBytes);

                var swMarch = Stopwatch.StartNew();
                var slot = frameRing.BeginFrame();
                var camSrv = pbrPass.UpdateFrameCamera(slot.Index, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

                var t0 = Stopwatch.GetTimestamp();
                atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
                var t1 = Stopwatch.GetTimestamp();
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
                volumetricPass.RecordAsyncCompute(
                    cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                    nebula, CloudParamsGpu.None, [],
                    sunDir, sunIntensity: 0f, frameIndex: 0u, cameraPos: camPos);
                var t2 = Stopwatch.GetTimestamp();
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);
                var t3 = Stopwatch.GetTimestamp();
                CopyTex2D(cmd, pbrPass.HdrColor, rb, hdrFootprint);
                cmd.Close();
                var t4 = Stopwatch.GetTimestamp();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();
                var t5 = Stopwatch.GetTimestamp();
                swMarch.Stop();

                double Secs(long a, long b) => (double)(b - a) / Stopwatch.Frequency;
                output.WriteLine($"  Breakdown (resize={simulateResize}): atm={Secs(t0, t1):F3}s, async={Secs(t1, t2):F3}s, resolve={Secs(t2, t3):F3}s, close={Secs(t3, t4):F3}s, exec+idle={Secs(t4, t5):F3}s");

                AssertNoDebugErrors(device);
                var px = ReadRgba16fAssertFinite(rb, hdrFootprint, width, height);
                var centerLuma = Luma(AverageCenter(px, width, height));
                Assert.True(centerLuma > 0.05f, $"Expected non-zero nebula output, got luma={centerLuma:F6}");

                return (swCtor.Elapsed.TotalSeconds, swMarch.Elapsed.TotalSeconds, centerLuma);
            }
            finally
            {
                volumetricPass.Dispose();
                pbrPass.Dispose();
            }
        }

        var d1 = RunDeviceNebulaSession(64, 64, simulateResize: false);
        var d2 = RunDeviceNebulaSession(64, 64, simulateResize: true);

        output.WriteLine($"Device 1 (GBV=true): ctor={d1.CtorSeconds:F3}s, march+resolve={d1.MarchSeconds:F3}s, luma={d1.CenterLuma:F4}");
        output.WriteLine($"Device 2 (GBV=true, resized): ctor={d2.CtorSeconds:F3}s, march+resolve={d2.MarchSeconds:F3}s, luma={d2.CenterLuma:F4}");

        Assert.True(d1.MarchSeconds < 90.0, $"Device 1 march stalled under GBV: {d1.MarchSeconds:F2}s");
        Assert.True(d2.MarchSeconds < 90.0, $"Device 2 march stalled under GBV: {d2.MarchSeconds:F2}s");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void RecordResolve_ValidatesExternalSourceArguments()
    {
        const uint w = 32;
        const uint h = 32;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: false);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount);

        var dummyTex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(PbrMeshPass.HdrFormat, w, h, 1, 1),
            ResourceStates.Common);
        using var trackedDummy = new D3D12TrackedResource(dummyTex, ResourceStates.Common, "Cut17.DummySrcHdr");
        var validSrv = bindless.AllocateSrv(dummyTex, new ShaderResourceViewDescription
        {
            Format = PbrMeshPass.HdrFormat,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });

        try
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity, Vector3.Zero, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            // 1. Half-specified: srcHdrResource only
            Assert.Throws<ArgumentException>(() =>
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass, srcHdrResource: trackedDummy, srcHdrSrv: null));

            // 2. Half-specified: srcHdrSrv only
            Assert.Throws<ArgumentException>(() =>
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass, srcHdrResource: null, srcHdrSrv: validSrv));

            // 3. Invalid srcHdrSrv with non-null srcHdrResource
            Assert.Throws<ArgumentException>(() =>
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass, srcHdrResource: trackedDummy, srcHdrSrv: BindlessSrv.Invalid));

            // 4. Aliased pbrPass.HdrColor (same tracked wrapper)
            Assert.Throws<ArgumentException>(() =>
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass, srcHdrResource: pbrPass.HdrColor, srcHdrSrv: pbrPass.HdrColorSrv));

            // 5. Aliased pbrPass.HdrColor via distinct RCW / D3D12TrackedResource sharing NativePointer
            using var aliasRc = pbrPass.HdrColor.Resource.QueryInterface<ID3D12Resource>();
            using var aliasTracked = new D3D12TrackedResource(aliasRc, pbrPass.HdrColor.State, "Cut17.AliasNativePtr", ownsResource: true);
            Assert.False(ReferenceEquals(aliasRc, pbrPass.HdrColor.Resource));
            Assert.Equal(pbrPass.HdrColor.Resource.NativePointer, aliasRc.NativePointer);
            Assert.Throws<ArgumentException>(() =>
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass, srcHdrResource: aliasTracked, srcHdrSrv: validSrv));

            // 6. Aliased pbrPass.HdrColorSrv with a distinct srcHdrResource
            Assert.Throws<ArgumentException>(() =>
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass, srcHdrResource: trackedDummy, srcHdrSrv: pbrPass.HdrColorSrv));

            cmd.Close();
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();
            AssertNoDebugErrors(device);
        }
        finally
        {
            bindless.Free(validSrv);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void RecordResolve_ExternalSource_WritesCompositedOutputToHdrColor_LeavesSourceUnmodified_ZeroGbvErrors()
    {
        const uint w = 64;
        const uint h = 64;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount);

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var rbDst = CreateReadback(device.Device, hdrBytes);
        using var rbSrc = CreateReadback(device.Device, hdrBytes);

        // Initialize a separate R16G16B16A16_Float source HDR texture to (0.25, 0.50, 0.75, 1.0).
        var srcTex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(PbrMeshPass.HdrFormat, w, h, 1, 1),
            ResourceStates.CopyDest);
        using var srcTracked = new D3D12TrackedResource(srcTex, ResourceStates.CopyDest, "Cut17.ExternalSrcHdr");

        using var srcUpload = device.Device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(hdrBytes),
            ResourceStates.GenericRead);

        var mapped = srcUpload.Map<byte>(0, (int)hdrBytes);
        try
        {
            var rH = (Half)0.25f;
            var gH = (Half)0.50f;
            var bH = (Half)0.75f;
            var aH = (Half)1.00f;
            for (var y = 0; y < (int)h; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(mapped.Slice(y * (int)hdrFootprint.Footprint.RowPitch, (int)(w * 8u)));
                for (var x = 0; x < (int)w; x++)
                {
                    row[x * 4 + 0] = rH;
                    row[x * 4 + 1] = gH;
                    row[x * 4 + 2] = bH;
                    row[x * 4 + 3] = aH;
                }
            }
        }
        finally
        {
            srcUpload.Unmap(0, null);
        }

        var srcSrv = bindless.AllocateSrv(srcTex, new ShaderResourceViewDescription
        {
            Format = PbrMeshPass.HdrFormat,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });

        try
        {
            var initSlot = frameRing.BeginFrame();
            using (var initCmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, initSlot.DirectAllocator))
            {
                initCmd.CopyTextureRegion(new TextureCopyLocation(srcTex, 0), 0, 0, 0, new TextureCopyLocation(srcUpload, hdrFootprint), null);
                srcTracked.Transition(initCmd, ResourceStates.Common);
                initCmd.Close();
                device.DirectQueue.ExecuteCommandList(initCmd);
            }
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, 0.25f, 4000f);
            var camPos = Vector3.Zero;
            var view = Matrix4x4.CreateLookAt(camPos, new Vector3(0f, 0f, -10f), Vector3.UnitY);
            var vp = view * proj;

            var fog = HeightFogParamsGpu.FromNebula(
                fillDensity: 0.05f,
                fillDistance: 200f,
                fillExponent: 1.0f,
                fillOffset: 0f,
                patchDensity: 0f,
                floorOffset: 0f,
                floorBlend: 1f,
                patchBlend: 1f,
                luminance: 1.5f,
                extinction: 1.0f,
                tintLodExponent: 0f,
                safetyDistance: 0f,
                albedo: new Vector3(1.0f, 0.2f, 0.1f),
                noiseAmplitude: 0f,
                flowAmplitude: 0f);

            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                fog, CloudParamsGpu.None, [], sunDir, sunIntensity: 0f, frameIndex: 0u, cameraPos: camPos);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass, srcTracked, srcSrv);

            CopyTex2D(cmd, pbrPass.HdrColor, rbDst, hdrFootprint);
            CopyTex2D(cmd, srcTracked, rbSrc, hdrFootprint);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            AssertNoDebugErrors(device);

            var dstPx = ReadRgba16fAssertFinite(rbDst, hdrFootprint, w, h);
            var srcPx = ReadRgba16fAssertFinite(rbSrc, hdrFootprint, w, h);

            var srcAvg = AverageCenter(srcPx, w, h);
            var dstAvg = AverageCenter(dstPx, w, h);

            // External source stays strictly unmodified (0.25, 0.50, 0.75, 1.0).
            Assert.InRange(MathF.Abs(srcAvg.X - 0.25f), 0f, 1e-3f);
            Assert.InRange(MathF.Abs(srcAvg.Y - 0.50f), 0f, 1e-3f);
            Assert.InRange(MathF.Abs(srcAvg.Z - 0.75f), 0f, 1e-3f);
            Assert.InRange(MathF.Abs(srcAvg.W - 1.00f), 0f, 1e-3f);

            // HdrColor has composited output: attenuated source + reddish nebula inscatter (R > src.R, B < src.B).
            Assert.True(dstAvg.X > 0.25f, $"Expected composited R > source 0.25 due to reddish nebula, got {dstAvg.X:F4}");
            Assert.True(dstAvg.Z < 0.75f && dstAvg.Z > 0.01f, $"Expected composited B attenuated from 0.75, got {dstAvg.Z:F4}");
        }
        finally
        {
            bindless.Free(srcSrv);
        }
    }

    private static void RenderVolumetricSkyFrame(
        FensalirDevice device,
        FrameRing frameRing,
        PbrMeshPass pbrPass,
        AtmospherePass atmospherePass,
        VolumetricPass volumetricPass,
        Matrix4x4 viewProj,
        Vector3 camPos,
        HeightFogParamsGpu heightFog,
        Vector3 sunDir,
        float sunIntensity,
        uint frameIndex,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint hdrFootprint,
        bool bakeAtmosphere = false,
        float zFar = VolumetricPass.DefaultZFar)
    {
        var slot = frameRing.BeginFrame();
        var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

        if (bakeAtmosphere)
        {
            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
        }

        pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
        pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
        cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
        cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

        pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
        volumetricPass.RecordAsyncCompute(
            cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
            heightFog, CloudParamsGpu.None, [],
            sunDir, sunIntensity, frameIndex: frameIndex, cameraPos: camPos, zFar: zFar);
        volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

        CopyTex2D(cmd, pbrPass.HdrColor, readback, hdrFootprint);
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
    }

    private static ID3D12Resource UploadSolidMipTexture2D(
        FensalirDevice device,
        FrameRing frameRing,
        BindlessHeap bindless,
        uint width,
        uint height,
        (byte R, byte G, byte B, byte A)[] mipColors,
        string name,
        out BindlessSrv srv)
    {
        var mipCount = (ushort)mipColors.Length;
        var texDesc = ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, width, height, 1, mipCount);
        var tex = device.Device.CreateCommittedResource(HeapType.Default, texDesc, ResourceStates.CopyDest);
        tex.Name = name;

        var footprints = new PlacedSubresourceFootPrint[mipCount];
        ulong cursor = 0;
        for (var m = 0; m < mipCount; m++)
        {
            var mw = Math.Max(1u, width >> m);
            var mh = Math.Max(1u, height >> m);
            var rowBytes = (ulong)mw * 4UL;
            var pitch = (rowBytes + 255UL) & ~255UL;
            cursor = (cursor + 511UL) & ~511UL;
            footprints[m] = new PlacedSubresourceFootPrint
            {
                Offset = cursor,
                Footprint = new SubresourceFootPrint(Format.R8G8B8A8_UNorm, mw, mh, 1, (uint)pitch),
            };
            cursor += pitch * mh;
        }

        using var upload = device.Device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(cursor), ResourceStates.GenericRead);
        var mapped = upload.Map<byte>(0, (int)cursor);
        try
        {
            for (var m = 0; m < mipCount; m++)
            {
                var fp = footprints[m];
                var mw = (int)fp.Footprint.Width;
                var mh = (int)fp.Footprint.Height;
                var pitch = (int)fp.Footprint.RowPitch;
                var offset = (int)fp.Offset;
                var (r, g, b, a) = mipColors[m];
                for (var y = 0; y < mh; y++)
                {
                    var rowSpan = mapped.Slice(offset + y * pitch, mw * 4);
                    for (var x = 0; x < mw; x++)
                    {
                        rowSpan[x * 4 + 0] = r;
                        rowSpan[x * 4 + 1] = g;
                        rowSpan[x * 4 + 2] = b;
                        rowSpan[x * 4 + 3] = a;
                    }
                }
            }
        }
        finally
        {
            upload.Unmap(0, null);
        }

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        for (uint m = 0; m < mipCount; m++)
        {
            cmd.CopyTextureRegion(new TextureCopyLocation(tex, m), 0, 0, 0, new TextureCopyLocation(upload, footprints[m]), null);
        }
        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(tex, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource));
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        srv = bindless.AllocateSrv(tex, new ShaderResourceViewDescription
        {
            Format = Format.R8G8B8A8_UNorm,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = mipCount },
        });
        return tex;
    }

    private static ID3D12Resource UploadTexture2D(
        FensalirDevice device,
        FrameRing frameRing,
        BindlessHeap bindless,
        uint width,
        uint height,
        ReadOnlySpan<byte> rgbaBytes,
        string name,
        out BindlessSrv srv)
    {
        var texDesc = ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, width, height, 1, 1);
        var tex = device.Device.CreateCommittedResource(HeapType.Default, texDesc, ResourceStates.CopyDest);
        tex.Name = name;

        var fp = GetPlacedFootprint(Format.R8G8B8A8_UNorm, width, height, out var totalBytes);
        using var upload = device.Device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(totalBytes), ResourceStates.GenericRead);
        var mapped = upload.Map<byte>(0, (int)totalBytes);
        try
        {
            var rowBytes = (int)(width * 4u);
            var pitch = (int)fp.Footprint.RowPitch;
            for (var y = 0; y < (int)height; y++)
            {
                rgbaBytes.Slice(y * rowBytes, rowBytes).CopyTo(mapped.Slice(y * pitch, rowBytes));
            }
        }
        finally
        {
            upload.Unmap(0, null);
        }

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        cmd.CopyTextureRegion(new TextureCopyLocation(tex, 0), 0, 0, 0, new TextureCopyLocation(upload, fp), null);
        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(tex, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource));
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        srv = bindless.AllocateSrv(tex, new ShaderResourceViewDescription
        {
            Format = Format.R8G8B8A8_UNorm,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
        return tex;
    }

    private static Vector4 AverageCenter(Vector4[] px, uint w, uint h)
    {
        var x0 = (int)(w / 4);
        var x1 = (int)(3 * w / 4);
        var y0 = (int)(h / 4);
        var y1 = (int)(3 * h / 4);
        var sum = Vector4.Zero;
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                sum += px[y * (int)w + x];
                count++;
            }
        }
        return count > 0 ? sum / count : Vector4.Zero;
    }

    private static float MeanAbsRgbDelta(Vector4[] a, Vector4[] b)
    {
        double sum = 0;
        for (var i = 0; i < a.Length; i++)
        {
            sum += Math.Abs(a[i].X - b[i].X) + Math.Abs(a[i].Y - b[i].Y) + Math.Abs(a[i].Z - b[i].Z);
        }
        return (float)(sum / (a.Length * 3.0));
    }

    private static float Luma(Vector4 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

    private static void AssertNoDebugErrors(FensalirDevice device)
    {
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 debug/GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes)
        => device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bpp = format switch
        {
            Format.R16G16B16A16_Float => 8u,
            Format.R8G8B8A8_UNorm => 4u,
            _ => throw new NotSupportedException($"Unsupported format {format}"),
        };
        var rowPitch = ((width * bpp) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
    }

    private static void CopyTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource tex,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint footprint)
    {
        var prevState = tex.State;
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, footprint), 0, 0, 0,
            new TextureCopyLocation(tex.Resource, 0), null);
        tex.Transition(cmd, prevState);
    }

    private static Vector4[] ReadRgba16fAssertFinite(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint width, uint height)
    {
        var result = new Vector4[width * height];
        var span = readback.Map<byte>(0, (int)(fp.Footprint.RowPitch * height));
        try
        {
            for (uint y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice((int)(y * fp.Footprint.RowPitch), (int)(width * 8u)));
                for (uint x = 0; x < width; x++)
                {
                    var r = (float)row[(int)(x * 4 + 0)];
                    var g = (float)row[(int)(x * 4 + 1)];
                    var b = (float)row[(int)(x * 4 + 2)];
                    var a = (float)row[(int)(x * 4 + 3)];
                    Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) && float.IsFinite(a),
                        $"Non-finite HDR pixel at ({x},{y}): ({r},{g},{b},{a})");
                    result[y * width + x] = new Vector4(r, g, b, a);
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }
}
