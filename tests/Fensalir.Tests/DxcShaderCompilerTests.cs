using Fensalir.D3D12;

namespace Fensalir.Tests;

public sealed class DxcShaderCompilerTests
{
    [Fact]
    public void CompilesProofShadersToSm66Dxil()
    {
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
        var compiler = new DxcShaderCompiler();

        var cs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ProofCompute.cs.hlsl"), "main", DxcShaderCompiler.DefaultComputeProfile);
        var vs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ProofPresent.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
        var ps = compiler.LoadOrCompile(Path.Combine(shaderDir, "ProofPresent.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

        Assert.True(cs.Length > 0);
        Assert.True(vs.Length > 0);
        Assert.True(ps.Length > 0);
    }

    [Fact]
    public void InvalidHlslFailsLoudlyWithDiagnostics()
    {
        var compiler = new DxcShaderCompiler();
        const string broken = """
            [numthreads(1, 1, 1)]
            void main()
            {
                this_is_not_valid_hlsl(123);
            }
            """;

        var ex = Assert.Throws<InvalidOperationException>(() =>
            compiler.CompileSource(broken, "broken.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile));

        Assert.Contains("DXC failed", ex.Message);
        Assert.Contains("this_is_not_valid_hlsl", ex.Message);
    }

    [Fact]
    public void LoadOrCompilePrefersFreshPrecompiledCso()
    {
        var tempDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fensalir-cso-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var hlslPath = Path.Combine(tempDir, "dummy.hlsl");
            var csoPath = Path.Combine(tempDir, "dummy.cso");
            var fakeDxil = new byte[] { 0x44, 0x58, 0x42, 0x43, 1, 2, 3, 4 };

            File.WriteAllText(hlslPath, "not even compiled when cso is fresh");
            File.WriteAllBytes(csoPath, fakeDxil);
            File.SetLastWriteTimeUtc(hlslPath, DateTime.UtcNow.AddMinutes(-5));
            File.SetLastWriteTimeUtc(csoPath, DateTime.UtcNow);

            var compiler = new DxcShaderCompiler();
            var loaded = compiler.LoadOrCompile(hlslPath, "main", DxcShaderCompiler.DefaultComputeProfile, csoPath);

            Assert.Equal(fakeDxil, loaded.ToArray());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
