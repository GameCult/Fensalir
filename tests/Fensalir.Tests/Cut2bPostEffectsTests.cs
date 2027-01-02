using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut2bPostEffectsTests
{
    private const uint TestSize = 129;

    [Fact]
    [Trait("Category", "Cpu")]
    public void TonemapConstants_SizeIs64Bytes()
    {
        Assert.Equal(64, Marshal.SizeOf<PostPass.TonemapConstants>());
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PostEffectsParams_NoneAndDefault_BypassAllEffectsAndUseInvalidBlueNoiseIndex()
    {
        var none = PostEffectsParams.None;
        Assert.True(none.FilmGrainIntensity <= 0.001f);
        Assert.True(none.VignetteIntensity <= 0.001f);
        Assert.True(none.ScreenWobbleAmplitude <= 0.001f);
        Assert.Equal(0.5f, none.VignetteSmoothness);
        Assert.Equal(12.0f, none.ScreenWobbleFrequency);
        Assert.Null(none.BlueNoiseSrv);

        PostEffectsParams def = default;
        Assert.True(def.FilmGrainIntensity <= 0.001f);
        Assert.True(def.VignetteIntensity <= 0.001f);
        Assert.True(def.ScreenWobbleAmplitude <= 0.001f);
        Assert.Null(def.BlueNoiseSrv);

        var packedNone = PostPass.BuildTonemapConstants(10u, 11u, 2u, 1.15f, 0.28f, in none);
        var packedDefault = PostPass.BuildTonemapConstants(10u, 11u, 2u, 1.15f, 0.28f, in def);
        Assert.Equal(BindlessSrv.InvalidIndex, packedNone.BlueNoiseSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, packedDefault.BlueNoiseSrv);

        var invalidExplicit = none with { BlueNoiseSrv = BindlessSrv.Invalid };
        var packedInvalid = PostPass.BuildTonemapConstants(10u, 11u, 2u, 1.15f, 0.28f, in invalidExplicit);
        Assert.Equal(BindlessSrv.InvalidIndex, packedInvalid.BlueNoiseSrv);

        var validSrv = none with { BlueNoiseSrv = new BindlessSrv(7u) };
        var packedValid = PostPass.BuildTonemapConstants(10u, 11u, 2u, 1.15f, 0.28f, in validSrv);
        Assert.Equal(7u, packedValid.BlueNoiseSrv);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void BuildTonemapConstants_SanitizesNonFiniteEffectFloats()
    {
        var poisoned = new PostEffectsParams
        {
            FilmGrainIntensity = float.NaN,
            VignetteIntensity = float.PositiveInfinity,
            VignetteSmoothness = float.NegativeInfinity,
            ScreenWobbleAmplitude = float.NaN,
            ScreenWobbleFrequency = float.PositiveInfinity,
            ScreenWobblePhase = float.NegativeInfinity,
            FrameIndex = 42u,
            TimeSeconds = float.NaN,
            BlueNoiseSrv = new BindlessSrv(3u),
        };

        var tc = PostPass.BuildTonemapConstants(1u, 2u, 0u, 1.0f, 0.25f, in poisoned);
        Assert.Equal(0f, tc.FilmGrainIntensity);
        Assert.Equal(0f, tc.VignetteIntensity);
        Assert.Equal(0f, tc.VignetteSmoothness);
        Assert.Equal(0f, tc.ScreenWobbleAmplitude);
        Assert.Equal(0f, tc.ScreenWobbleFrequency);
        Assert.Equal(0f, tc.ScreenWobblePhase);
        Assert.Equal(0f, tc.TimeSeconds);
        Assert.Equal(42u, tc.FrameIndex);
        Assert.Equal(3u, tc.BlueNoiseSrv);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void BuildTonemapConstants_ClampsFiniteEffectParametersToSafeRanges()
    {
        var extreme = new PostEffectsParams
        {
            FilmGrainIntensity = 2.5f,
            VignetteIntensity = 3.0f,
            ScreenWobbleAmplitude = 1.5f,
            ScreenWobbleFrequency = 10_000f,
        };
        var clampedHigh = PostPass.BuildTonemapConstants(1u, 2u, 0u, 1.0f, 0.25f, in extreme);
        Assert.Equal(1.0f, clampedHigh.FilmGrainIntensity);
        Assert.Equal(1.0f, clampedHigh.VignetteIntensity);
        Assert.Equal(0.25f, clampedHigh.ScreenWobbleAmplitude);
        Assert.Equal(256f, clampedHigh.ScreenWobbleFrequency);

        var negative = new PostEffectsParams
        {
            FilmGrainIntensity = -0.5f,
            VignetteIntensity = -0.25f,
            ScreenWobbleAmplitude = -0.1f,
            ScreenWobbleFrequency = -10_000f,
        };
        var clampedLow = PostPass.BuildTonemapConstants(1u, 2u, 0u, 1.0f, 0.25f, in negative);
        Assert.Equal(0f, clampedLow.FilmGrainIntensity);
        Assert.Equal(0f, clampedLow.VignetteIntensity);
        Assert.Equal(0f, clampedLow.ScreenWobbleAmplitude);
        Assert.Equal(-256f, clampedLow.ScreenWobbleFrequency);

        var atBypass = new PostEffectsParams
        {
            FilmGrainIntensity = 0.001f,
            VignetteIntensity = 0.001f,
            ScreenWobbleAmplitude = 0.001f,
        };
        var packedBypass = PostPass.BuildTonemapConstants(1u, 2u, 0u, 1.0f, 0.25f, in atBypass);
        Assert.Equal(0.001f, packedBypass.FilmGrainIntensity);
        Assert.Equal(0.001f, packedBypass.VignetteIntensity);
        Assert.Equal(0.001f, packedBypass.ScreenWobbleAmplitude);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void BuildTonemapConstants_SanitizesNonFiniteAndNonPositiveExposure()
    {
        var none = PostEffectsParams.None;

        Assert.Equal(1.0f, PostPass.BuildTonemapConstants(1u, 2u, 0u, float.NaN, 0.25f, in none).Exposure);
        Assert.Equal(1.0f, PostPass.BuildTonemapConstants(1u, 2u, 0u, float.PositiveInfinity, 0.25f, in none).Exposure);
        Assert.Equal(1.0f, PostPass.BuildTonemapConstants(1u, 2u, 0u, float.NegativeInfinity, 0.25f, in none).Exposure);
        Assert.Equal(1e-4f, PostPass.BuildTonemapConstants(1u, 2u, 0u, -5.0f, 0.25f, in none).Exposure);
        Assert.Equal(1e-4f, PostPass.BuildTonemapConstants(1u, 2u, 0u, 0.0f, 0.25f, in none).Exposure);
        Assert.Equal(1e-4f, PostPass.BuildTonemapConstants(1u, 2u, 0u, 1e-6f, 0.25f, in none).Exposure);
        Assert.Equal(1.75f, PostPass.BuildTonemapConstants(1u, 2u, 0u, 1.75f, 0.25f, in none).Exposure);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Rcas_HdrAboveOne_SharpensPeakWithoutCollapsingLobe()
    {
        const uint w = 64;
        const uint h = 64;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var taaPass = new TaaPass(device, bindless, w, h);

        var rowPitch = ((w * 8u) + 255u) & ~255u;
        var totalBytes = (ulong)rowPitch * h;
        var footprint = new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(Format.R16G16B16A16_Float, w, h, 1, rowPitch),
        };

        using var hdrTexRes = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(PbrMeshPass.HdrFormat, w, h, 1, 1),
            ResourceStates.CopyDest);
        using var hdrTex = new D3D12TrackedResource(hdrTexRes, ResourceStates.CopyDest, "Cut2bTest.RcasHdr");
        using var upload = device.Device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(totalBytes),
            ResourceStates.GenericRead);
        using var readback = device.Device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(totalBytes),
            ResourceStates.CopyDest);

        var dst = upload.Map<byte>(0, (int)totalBytes);
        try
        {
            for (uint y = 0; y < h; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(dst.Slice((int)(y * rowPitch), (int)(w * 8u)));
                for (uint x = 0; x < w; x++)
                {
                    var v = (x == 32u && y == 32u) ? 4.0f : 2.0f;
                    var idx = (int)(x * 4u);
                    row[idx + 0] = (Half)v;
                    row[idx + 1] = (Half)v;
                    row[idx + 2] = (Half)v;
                    row[idx + 3] = (Half)1.0f;
                }
            }
        }
        finally
        {
            upload.Unmap(0, null);
        }

        var hdrSrv = bindless.AllocateSrv(hdrTexRes, new ShaderResourceViewDescription
        {
            Format = PbrMeshPass.HdrFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });

        try
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(
                slot.Index, Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity, Vector3.Zero, Vector2.Zero, Vector2.Zero);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct, slot.DirectAllocator);
            cmd.CopyTextureRegion(
                new TextureCopyLocation(hdrTexRes, 0), 0, 0, 0,
                new TextureCopyLocation(upload, footprint), null);
            hdrTex.Transition(cmd, ResourceStates.NonPixelShaderResource);

            taaPass.Record(
                cmd, camSrv, hdrTex, hdrSrv,
                pbrPass.DepthTarget, pbrPass.DepthSrv,
                pbrPass.VelocityTarget, pbrPass.VelocitySrv,
                frameIndex: 0u, alpha: 1.0f, varianceGamma: 1.15f, rcasSharpness: 1.0f);

            taaPass.OutputHdr.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyTextureRegion(
                new TextureCopyLocation(readback, footprint), 0, 0, 0,
                new TextureCopyLocation(taaPass.OutputHdr.Resource, 0), null);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 GBV errors in RCAS HDR test, got {errors.Count}:\n{string.Join("\n", errors)}");

            var span = readback.Map<byte>(0, (int)totalBytes);
            try
            {
                var centerRow = MemoryMarshal.Cast<byte, Half>(span.Slice((int)(32u * rowPitch), (int)(w * 8u)));
                var centerR = (float)centerRow[32 * 4 + 0];
                var neighborR = (float)centerRow[31 * 4 + 0];

                Assert.True(float.IsFinite(centerR) && float.IsFinite(neighborR));
                Assert.True(centerR > 4.3f, $"Expected RCAS to sharpen HDR > 1.0 peak (4.0 -> ~4.6), got {centerR:F4}");
                Assert.True(neighborR < 1.95f, $"Expected RCAS to darken HDR > 1.0 neighbor (2.0 -> ~1.85), got {neighborR:F4}");
            }
            finally
            {
                readback.Unmap(0, null);
            }
        }
        finally
        {
            bindless.Free(hdrSrv);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void BypassThreshold_LegacyRecordAndThresholdRecord_AreByteForByteEqual()
    {
        using var harness = new PostTestHarness(TestSize, TestSize, (x, y, _, _) =>
        {
            var r = (x / (float)TestSize) * 1.4f + 0.05f;
            var g = (y / (float)TestSize) * 0.9f + 0.05f;
            var b = ((x + y) / (2.0f * TestSize)) * 1.8f + 0.02f;
            return (r, g, b);
        });

        var legacy = harness.RenderLegacy(exposure: 1.15f, bloomIntensity: 0.28f);
        var none = harness.RenderWithEffects(exposure: 1.15f, bloomIntensity: 0.28f, PostEffectsParams.None);
        var atThreshold = harness.RenderWithEffects(
            exposure: 1.15f,
            bloomIntensity: 0.28f,
            new PostEffectsParams
            {
                FilmGrainIntensity = 0.001f,
                VignetteIntensity = 0.001f,
                ScreenWobbleAmplitude = 0.001f,
                FrameIndex = 7u,
                TimeSeconds = 1.25f,
            });

        harness.AssertZeroValidationErrors();
        Assert.True(legacy.AsSpan().SequenceEqual(none), "Legacy Record output diverged from PostEffectsParams.None.");
        Assert.True(legacy.AsSpan().SequenceEqual(atThreshold), "Legacy Record output diverged at 0.001f bypass threshold.");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void FilmGrain_IgnAndBlueNoise_ProduceVarianceAndDifferAcrossFrames()
    {
        using var harness = new PostTestHarness(TestSize, TestSize, (_, _, _, _) => (0.4f, 0.4f, 0.4f));
        using var blueNoise = new BlueNoiseResource(harness.Device, harness.Bindless);

        // 1. ALU IGN fallback (BlueNoiseSrv: null)
        var ignFrame0 = harness.RenderWithEffects(
            exposure: 1.0f,
            bloomIntensity: 0f,
            new PostEffectsParams
            {
                FilmGrainIntensity = 0.18f,
                FrameIndex = 0u,
                TimeSeconds = 0f,
                BlueNoiseSrv = null,
            });
        var ignFrame1 = harness.RenderWithEffects(
            exposure: 1.0f,
            bloomIntensity: 0f,
            new PostEffectsParams
            {
                FilmGrainIntensity = 0.18f,
                FrameIndex = 1u,
                TimeSeconds = 0.016f,
                BlueNoiseSrv = null,
            });

        Assert.True(ComputeLumaVariance(ignFrame0) > 1e-4, "IGN grain frame 0 had near-zero variance.");
        Assert.True(ComputeLumaVariance(ignFrame1) > 1e-4, "IGN grain frame 1 had near-zero variance.");
        Assert.False(ignFrame0.AsSpan().SequenceEqual(ignFrame1), "IGN grain did not vary between FrameIndex 0 and 1.");

        // 2. Blue-noise Texture2DArray path
        var bnFrame0 = harness.RenderWithEffects(
            exposure: 1.0f,
            bloomIntensity: 0f,
            new PostEffectsParams
            {
                FilmGrainIntensity = 0.18f,
                FrameIndex = 0u,
                TimeSeconds = 0f,
                BlueNoiseSrv = blueNoise.Srv,
            });
        var bnFrame1 = harness.RenderWithEffects(
            exposure: 1.0f,
            bloomIntensity: 0f,
            new PostEffectsParams
            {
                FilmGrainIntensity = 0.18f,
                FrameIndex = 1u,
                TimeSeconds = 0.016f,
                BlueNoiseSrv = blueNoise.Srv,
            });

        harness.AssertZeroValidationErrors();
        Assert.True(ComputeLumaVariance(bnFrame0) > 1e-4, "Blue-noise grain frame 0 had near-zero variance.");
        Assert.True(ComputeLumaVariance(bnFrame1) > 1e-4, "Blue-noise grain frame 1 had near-zero variance.");
        Assert.False(bnFrame0.AsSpan().SequenceEqual(bnFrame1), "Blue-noise grain did not vary between FrameIndex 0 and 1.");
        Assert.False(bnFrame0.AsSpan().SequenceEqual(ignFrame0), "Blue-noise grain matched IGN fallback.");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Vignette_DarkensCornersStrictlyBelowCenter_AndPreservesCenterPixel()
    {
        using var harness = new PostTestHarness(TestSize, TestSize, (_, _, _, _) => (0.4f, 0.4f, 0.4f));

        var bypass = harness.RenderWithEffects(exposure: 1.0f, bloomIntensity: 0f, PostEffectsParams.None);
        var vignette = harness.RenderWithEffects(
            exposure: 1.0f,
            bloomIntensity: 0f,
            new PostEffectsParams
            {
                VignetteIntensity = 0.6f,
                VignetteSmoothness = 0.5f,
            });

        harness.AssertZeroValidationErrors();

        var cx = (int)(TestSize / 2);
        var cy = (int)(TestSize / 2);
        var centerLuma = PixelLuma(vignette, cx, cy, (int)TestSize);

        Assert.True(PixelLuma(vignette, 0, 0, (int)TestSize) < centerLuma);
        Assert.True(PixelLuma(vignette, (int)TestSize - 1, 0, (int)TestSize) < centerLuma);
        Assert.True(PixelLuma(vignette, 0, (int)TestSize - 1, (int)TestSize) < centerLuma);
        Assert.True(PixelLuma(vignette, (int)TestSize - 1, (int)TestSize - 1, (int)TestSize) < centerLuma);

        AssertPixelEqual(bypass, vignette, cx, cy, (int)TestSize);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ScreenWobble_ShiftsVerticalStripes_WhileCenterPixelStaysUnchanged()
    {
        using var harness = new PostTestHarness(TestSize, TestSize, (x, _, _, _) =>
        {
            var v = ((x / 4) % 2 == 0) ? 1.5f : 0.05f;
            return (v, v, v);
        });

        var bypass = harness.RenderWithEffects(exposure: 1.0f, bloomIntensity: 0f, PostEffectsParams.None);
        var wobble = harness.RenderWithEffects(
            exposure: 1.0f,
            bloomIntensity: 0f,
            new PostEffectsParams
            {
                ScreenWobbleAmplitude = 0.04f,
                ScreenWobbleFrequency = 12.0f,
                ScreenWobblePhase = 0.5f,
            });

        harness.AssertZeroValidationErrors();

        var diffPixels = CountDifferentPixels(bypass, wobble);
        Assert.True(diffPixels > 1000, $"Expected > 1000 shifted pixels from screen wobble, got {diffPixels}.");

        var cx = (int)(TestSize / 2);
        var cy = (int)(TestSize / 2);
        AssertPixelEqual(bypass, wobble, cx, cy, (int)TestSize);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ScreenWobble_HorizontalGradient_IsMonotonicAcrossCenterAtNonZeroPhase()
    {
        using var harness = new PostTestHarness(TestSize, TestSize, (x, _, w, _) =>
        {
            var v = (x / (float)(w - 1)) * 0.8f + 0.1f;
            return (v, v, v);
        });

        var wobble = harness.RenderWithEffects(
            exposure: 1.0f,
            bloomIntensity: 0f,
            new PostEffectsParams
            {
                ScreenWobbleAmplitude = 0.04f,
                ScreenWobbleFrequency = 12.0f,
                ScreenWobblePhase = 1.57f,
            });

        harness.AssertZeroValidationErrors();

        var cx = (int)(TestSize / 2);
        var cy = (int)(TestSize / 2);
        var lumaLeft = PixelLuma(wobble, cx - 1, cy, (int)TestSize);
        var lumaCenter = PixelLuma(wobble, cx, cy, (int)TestSize);
        var lumaRight = PixelLuma(wobble, cx + 1, cy, (int)TestSize);

        Assert.True(
            lumaLeft <= lumaCenter && lumaCenter <= lumaRight && lumaLeft < lumaRight,
            $"Expected monotonic gradient across center (63,64,65), got ({lumaLeft:F2}, {lumaCenter:F2}, {lumaRight:F2}).");
    }

    private static double ComputeLumaVariance(byte[] bgra)
    {
        var count = bgra.Length / 4;
        double sum = 0;
        double sumSq = 0;
        for (var i = 0; i < bgra.Length; i += 4)
        {
            var luma = 0.2126 * bgra[i + 2] + 0.7152 * bgra[i + 1] + 0.0722 * bgra[i];
            sum += luma;
            sumSq += luma * luma;
        }
        var mean = sum / count;
        return (sumSq / count) - (mean * mean);
    }

    private static double PixelLuma(byte[] bgra, int x, int y, int width)
    {
        var off = (y * width + x) * 4;
        return 0.2126 * bgra[off + 2] + 0.7152 * bgra[off + 1] + 0.0722 * bgra[off];
    }

    private static void AssertPixelEqual(byte[] expected, byte[] actual, int x, int y, int width)
    {
        var off = (y * width + x) * 4;
        Assert.Equal(expected[off], actual[off]);
        Assert.Equal(expected[off + 1], actual[off + 1]);
        Assert.Equal(expected[off + 2], actual[off + 2]);
        Assert.Equal(expected[off + 3], actual[off + 3]);
    }

    private static int CountDifferentPixels(byte[] a, byte[] b)
    {
        var diff = 0;
        for (var i = 0; i < a.Length; i += 4)
        {
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2])
            {
                diff++;
            }
        }
        return diff;
    }

    private sealed class PostTestHarness : IDisposable
    {
        private readonly FrameRing frameRing;
        private readonly PostPass postPass;
        private readonly D3D12TrackedResource hdrTex;
        private readonly BindlessSrv hdrSrv;
        private readonly ID3D12Resource upload;

        public PostTestHarness(uint width, uint height, Func<uint, uint, uint, uint, (float R, float G, float B)> pixelGen)
        {
            Device = FensalirDevice.CreateHeadless(width, height, enableDebugLayer: true, enableGpuBasedValidation: true);
            Bindless = new BindlessHeap(Device.Device);
            frameRing = new FrameRing(Device.Device);
            postPass = new PostPass(Device, Bindless, width, height);

            var rowPitch = (width * 8u + 255u) & ~255u;
            var totalBytes = (ulong)rowPitch * height;
            var footprint = new PlacedSubresourceFootPrint
            {
                Offset = 0,
                Footprint = new SubresourceFootPrint
                {
                    Format = Format.R16G16B16A16_Float,
                    Width = width,
                    Height = height,
                    Depth = 1,
                    RowPitch = rowPitch,
                },
            };

            var texRes = Device.Device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(Format.R16G16B16A16_Float, width, height, 1, 1, 1, 0, ResourceFlags.None),
                ResourceStates.CopyDest);
            hdrTex = new D3D12TrackedResource(texRes, ResourceStates.CopyDest, "Cut2bTest.HdrSource");

            upload = Device.Device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(totalBytes),
                ResourceStates.GenericRead);

            var dst = upload.Map<byte>(0, (int)totalBytes);
            for (uint y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(dst.Slice((int)(y * rowPitch), (int)(width * 8u)));
                for (uint x = 0; x < width; x++)
                {
                    var (r, g, b) = pixelGen(x, y, width, height);
                    var baseIdx = (int)(x * 4u);
                    row[baseIdx] = (Half)r;
                    row[baseIdx + 1] = (Half)g;
                    row[baseIdx + 2] = (Half)b;
                    row[baseIdx + 3] = (Half)1.0f;
                }
            }
            upload.Unmap(0, null);

            hdrSrv = Bindless.AllocateSrv(texRes, new ShaderResourceViewDescription
            {
                Format = Format.R16G16B16A16_Float,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
            });

            var slot = frameRing.BeginFrame();
            using (var cmd = Device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
            {
                cmd.CopyTextureRegion(new TextureCopyLocation(hdrTex.Resource, 0), 0, 0, 0, new TextureCopyLocation(upload, footprint), null);
                hdrTex.Transition(cmd, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
                cmd.Close();
                Device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(Device.DirectQueue);
            Device.WaitForIdle();
        }

        public FensalirDevice Device { get; }
        public BindlessHeap Bindless { get; }

        public byte[] RenderLegacy(float exposure, float bloomIntensity)
        {
            var slot = frameRing.BeginFrame();
            using (var cmd = Device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
            {
                postPass.Record(cmd, hdrTex, hdrSrv, Device.GetCurrentRtv(), exposure, bloomIntensity);
                Device.RecordCopyHeadlessToReadback(cmd);
                cmd.Close();
                Device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(Device.DirectQueue);
            Device.WaitForIdle();
            return Device.ReadHeadlessBgraPixels();
        }

        public byte[] RenderWithEffects(float exposure, float bloomIntensity, in PostEffectsParams effects)
        {
            var slot = frameRing.BeginFrame();
            using (var cmd = Device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
            {
                postPass.Record(cmd, hdrTex, hdrSrv, Device.GetCurrentRtv(), exposure, bloomIntensity, 1.0f, 0.5f, in effects);
                Device.RecordCopyHeadlessToReadback(cmd);
                cmd.Close();
                Device.DirectQueue.ExecuteCommandList(cmd);
            }
            frameRing.EndFrame(Device.DirectQueue);
            Device.WaitForIdle();
            return Device.ReadHeadlessBgraPixels();
        }

        public void AssertZeroValidationErrors()
        {
            var errors = Device.DrainValidationErrors();
            Assert.True(
                errors.Count == 0,
                $"Expected 0 D3D12 validation errors (GBV enabled), got {errors.Count}:\n{string.Join("\n", errors)}");
        }

        public void Dispose()
        {
            Bindless.Free(hdrSrv);
            upload.Dispose();
            hdrTex.Dispose();
            postPass.Dispose();
            frameRing.Dispose();
            Bindless.Dispose();
            Device.Dispose();
        }
    }
}
