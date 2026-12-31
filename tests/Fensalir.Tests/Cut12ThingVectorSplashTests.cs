using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut12ThingVectorSplashTests
{
    private const uint Width = 1280;
    private const uint Height = 720;
    private const string ProofPath = @"F:\Temp\fensalir-proofs\fensalir_splash_thing21.png";

    [Fact]
    public void ThingNative_PrefersLiveThing21Dll()
    {
        var resolved = ThingNative.ResolveDllPath();
        Assert.NotNull(resolved);
        Assert.True(File.Exists(resolved));
        Assert.Contains(@"Thing\target\release\thing_ffi.dll", resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Cut12_FensalirSplashScreen_RendersThing21VectorArt_ZeroDiagnosticsZeroGbvErrors()
    {
        var repoRoot = FindRepoRoot();
        var fontPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");
        Assert.True(File.Exists(fontPath), $"Missing font asset: {fontPath}");

        using var device = FensalirDevice.CreateHeadless(
            Width,
            Height,
            enableDebugLayer: true,
            enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var thingPass = new ThingOverlayPass(
            device,
            bindless,
            Width,
            Height,
            clientName: FensalirSplashScreen.ProviderId,
            fontPath: fontPath,
            frameCount: frameRing.FrameCount);

        FensalirSplashScreen.ApplyTo(
            thingPass,
            version: 1,
            statusText: "Initializing D3D12 Bindless Pipeline...");

        var slot = frameRing.BeginFrame();
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Direct,
            slot.DirectAllocator))
        {
            var rtv = device.GetCurrentRtv();
            cmd.ClearRenderTargetView(rtv, new Color4(0.008f, 0.012f, 0.032f, 1.0f));
            thingPass.StepCompileAndRecord(
                cmd,
                slot.Index,
                nowMs: 16,
                frameId: 1,
                completedFrameId: 0,
                dstRtv: rtv,
                scale: 1.0f);
            device.RecordCopyHeadlessToReadback(cmd);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }

        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var validationErrors = device.DrainValidationErrors();
        Assert.True(
            validationErrors.Count == 0,
            $"Expected 0 D3D12 GBV validation errors, got {validationErrors.Count}:\n{string.Join("\n", validationErrors)}");

        Assert.True(
            thingPass.LastDiagnostics.Count == 0,
            $"Expected 0 Thing diagnostics, got {thingPass.LastDiagnostics.Count}: {string.Join(" | ", thingPass.LastDiagnostics)}");

        Assert.True(thingPass.LastBatchCount >= 2, $"Expected >= 2 Thing batches, got {thingPass.LastBatchCount}");
        Assert.True(thingPass.LastInstanceCount >= 30, $"Expected rich vector splash with >= 30 instances, got {thingPass.LastInstanceCount}");

        var bgra = device.ReadHeadlessBgraPixels();
        Directory.CreateDirectory(Path.GetDirectoryName(ProofPath)!);
        PngImageWriter.WriteBgra(ProofPath, (int)Width, (int)Height, bgra);
        Assert.True(File.Exists(ProofPath));

        // 1. Central crystalline spire must be bright cyan (B & G clearly higher than R).
        var cyanSpirePixels = CountMatching(bgra, 560, 120, 720, 540, (r, g, b) => b >= 140 && g >= 120 && b > r + 40);
        Assert.True(cyanSpirePixels > 500, $"Expected bright cyan central spire pixels, got {cyanSpirePixels}");

        // 2. Outer flanks near horizon must glow magenta-rose (R & B > G).
        var magentaFlankPixels = CountMatching(bgra, 240, 440, 440, 580, (r, g, b) => r >= 80 && b >= 60 && r > g + 20)
            + CountMatching(bgra, 840, 440, 1040, 580, (r, g, b) => r >= 80 && b >= 60 && r > g + 20);
        Assert.True(magentaFlankPixels > 400, $"Expected magenta-rose outer flank pixels, got {magentaFlankPixels}");

        // 3. Upper-left night sky must stay dark obsidian.
        var darkSkyPixels = CountMatching(bgra, 0, 0, 220, 220, (r, g, b) => r < 24 && g < 24 && b < 40);
        Assert.True(darkSkyPixels > 40_000, $"Expected dark obsidian night sky in upper-left corner, got {darkSkyPixels}");

        // 4. Marsh water reflection under the central spire must have bright cyan ripple pixels.
        var reflectionPixels = CountMatching(bgra, 560, 560, 720, 660, (r, g, b) => b >= 90 && g >= 70);
        Assert.True(reflectionPixels > 120, $"Expected shimmering marsh water reflections beneath spire, got {reflectionPixels}");
    }

    [Theory]
    [InlineData(1280u, 720u)]
    [InlineData(1920u, 1080u)]
    [InlineData(2560u, 1440u)]
    public void Cut12_FensalirSplashScreen_ResponsiveScaling_ZeroDiagnostics(uint width, uint height)
    {
        var repoRoot = FindRepoRoot();
        var fontPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");

        using var device = FensalirDevice.CreateHeadless(width, height, enableDebugLayer: true, enableGpuBasedValidation: false);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var thingPass = new ThingOverlayPass(
            device, bindless, width, height, FensalirSplashScreen.ProviderId, fontPath, frameCount: frameRing.FrameCount);

        FensalirSplashScreen.ApplyTo(thingPass, version: 1, statusText: $"Scaling {width}x{height}...");

        var slot = frameRing.BeginFrame();
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
        {
            var rtv = device.GetCurrentRtv();
            cmd.ClearRenderTargetView(rtv, new Color4(0.008f, 0.012f, 0.032f, 1.0f));
            thingPass.StepCompileAndRecord(cmd, slot.Index, nowMs: 16, frameId: 1, completedFrameId: 0, dstRtv: rtv, scale: 1.0f);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }

        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        Assert.True(thingPass.LastDiagnostics.Count == 0, $"[{width}x{height}] Diagnostics: {string.Join(" | ", thingPass.LastDiagnostics)}");
        Assert.True(thingPass.LastBatchCount >= 2, $"[{width}x{height}] Expected >= 2 batches, got {thingPass.LastBatchCount}");
        Assert.True(thingPass.LastInstanceCount >= 30, $"[{width}x{height}] Expected >= 30 instances, got {thingPass.LastInstanceCount}");
        Assert.Empty(device.DrainValidationErrors());
    }

    private static int CountMatching(byte[] bgra, int x0, int y0, int x1, int y1, Func<int, int, int, bool> predicate)
    {
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = y * (int)Width * 4;
            for (var x = x0; x < x1; x++)
            {
                var off = row + x * 4;
                if (predicate(bgra[off + 2], bgra[off + 1], bgra[off]))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Fensalir.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Fensalir.sln above test output directory.");
    }
}
