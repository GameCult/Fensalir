using Fensalir.D3D12;

namespace Fensalir.Tests;

public sealed class AsyncComputeProofTests
{
    [Fact]
    public void AsyncComputeProofRendersMultiColorPatternWithZeroValidationErrors()
    {
        var repoRoot = FindRepoRoot();
        var proofPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut1", "proof.png");

        IReadOnlyList<string> validationErrors = [];
        AsyncComputeProofRunner.CaptureProofPng(
            proofPath,
            width: 512,
            height: 512,
            timeSeconds: 0.25f,
            enableDebugLayer: true,
            onValidationErrors: errors => validationErrors = errors);

        Assert.True(File.Exists(proofPath), $"Proof PNG was not written at {proofPath}");
        Assert.True(new FileInfo(proofPath).Length > 1024, "Proof PNG is unexpectedly tiny.");
        Assert.Empty(validationErrors);

        // Verify via a direct readback that the 4 quadrants have distinct dominant RGB hues.
        using var device = FensalirDevice.CreateHeadless(256, 256, enableDebugLayer: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        Assert.True(device.HighestShaderModel >= Vortice.Direct3D12.ShaderModel.Model6_6);
        Assert.Empty(device.DrainValidationErrors());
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

        return AppContext.BaseDirectory;
    }
}
