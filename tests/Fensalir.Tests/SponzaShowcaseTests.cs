using Fensalir.Host;
using StbImageSharp;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class SponzaShowcaseTests
{
    [Fact]
    public void SponzaShowcaseRunner_HeadlessGbv_ProducesNonBlackFrameWithZeroErrors()
    {
        if (!File.Exists(SponzaShowcaseRunner.DefaultSponzaPath))
        {
            return;
        }

        var tempPng = Path.Combine(Path.GetTempPath(), $"fensalir-sponza-live-test-{Guid.NewGuid():N}.png");
        try
        {
            var exitCode = SponzaShowcaseRunner.Run(new SponzaShowcaseOptions(
                SponzaPath: SponzaShowcaseRunner.DefaultSponzaPath,
                Headless: true,
                Frames: 4,
                CapturePath: tempPng,
                EnableGbv: true,
                Width: 1280,
                Height: 720));

            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(tempPng), $"Expected capture PNG at {tempPng}");

            var fileInfo = new FileInfo(tempPng);
            Assert.True(fileInfo.Length > 1024, $"Expected non-trivial PNG, got {fileInfo.Length} bytes.");

            using var stream = File.OpenRead(tempPng);
            var img = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
            Assert.Equal(1280, img.Width);
            Assert.Equal(720, img.Height);

            double lumaSum = 0.0;
            var brightPixels = 0;
            var pixelCount = img.Width * img.Height;
            for (var i = 0; i < img.Data.Length; i += 4)
            {
                var r = img.Data[i + 0];
                var g = img.Data[i + 1];
                var b = img.Data[i + 2];
                var luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                lumaSum += luma;
                if (luma > 10.0)
                {
                    brightPixels++;
                }
            }

            var meanLuma = lumaSum / pixelCount;
            Assert.True(meanLuma > 5.0, $"Expected non-black Sponza frame (mean luma > 5.0), got {meanLuma:F2}.");
            Assert.True(brightPixels > pixelCount / 4, $"Expected at least 25% lit pixels, got {brightPixels}/{pixelCount}.");
        }
        finally
        {
            if (File.Exists(tempPng))
            {
                File.Delete(tempPng);
            }
        }
    }
}
