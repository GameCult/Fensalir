using Fensalir.D3D12;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class AsyncComputeProofTests
{
    [Fact]
    public void AsyncComputeProofRendersMultiColorPatternWithZeroValidationErrors()
    {
        const int width = 512;
        const int height = 512;
        var repoRoot = FindRepoRoot();
        var proofPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut1", "proof.png");

        IReadOnlyList<string> validationErrors = [];
        var bgra = AsyncComputeProofRunner.CaptureProofPng(
            proofPath,
            width: width,
            height: height,
            timeSeconds: 0.25f,
            enableDebugLayer: true,
            enableGpuBasedValidation: true,
            onValidationErrors: errors => validationErrors = errors);

        Assert.True(File.Exists(proofPath), $"Proof PNG was not written at {proofPath}");
        Assert.True(new FileInfo(proofPath).Length > 1024, "Proof PNG is unexpectedly tiny.");
        Assert.Empty(validationErrors);
        Assert.Equal(width * height * 4, bgra.Length);

        // Verify all 4 quadrants carry distinct dominant hues from ProofCompute.cs.hlsl.
        var (q00R, q00G, q00B) = SampleRgb(bgra, width, width / 4, height / 4);         // top-left: coral red
        var (q10R, q10G, q10B) = SampleRgb(bgra, width, width * 3 / 4, height / 4);     // top-right: emerald green
        var (q01R, q01G, q01B) = SampleRgb(bgra, width, width / 4, height * 3 / 4);     // bottom-left: cobalt blue
        var (q11R, q11G, q11B) = SampleRgb(bgra, width, width * 3 / 4, height * 3 / 4); // bottom-right: amber gold

        Assert.True(q00R > q00G && q00R > q00B, $"Top-left should be red-dominant, got RGB({q00R},{q00G},{q00B}).");
        Assert.True(q10G > q10R && q10G > q10B, $"Top-right should be green-dominant, got RGB({q10R},{q10G},{q10B}).");
        Assert.True(q01B > q01R && q01B > q01G, $"Bottom-left should be blue-dominant, got RGB({q01R},{q01G},{q01B}).");
        Assert.True(q11R > q11B && q11G > q11B, $"Bottom-right should be amber-dominant, got RGB({q11R},{q11G},{q11B}).");
    }

    private static (byte R, byte G, byte B) SampleRgb(byte[] bgra, int width, int x, int y)
    {
        var offset = (y * width + x) * 4;
        return (bgra[offset + 2], bgra[offset + 1], bgra[offset + 0]);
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
