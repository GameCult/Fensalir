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

    [Fact]
    public void StaleCsoAndDefinesBypassPrecompiledBytecode()
    {
        var tempDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fensalir-cso-stale-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var incPath = Path.Combine(tempDir, "common.hlsli");
            var hlslPath = Path.Combine(tempDir, "test.cs.hlsl");
            var csoPath = Path.Combine(tempDir, "test.cs.cso");
            var fakeDxil = new byte[] { 1, 2, 3, 4 };

            File.WriteAllText(incPath, "static const uint kVal = 1u;\n");
            File.WriteAllText(hlslPath, "#include \"common.hlsli\"\n[numthreads(1,1,1)] void main() { uint x = kVal; }\n");
            File.WriteAllBytes(csoPath, fakeDxil);

            var baseTime = DateTime.UtcNow.AddMinutes(-10);
            File.SetLastWriteTimeUtc(hlslPath, baseTime);
            File.SetLastWriteTimeUtc(incPath, baseTime);
            File.SetLastWriteTimeUtc(csoPath, baseTime.AddMinutes(1));

            var compiler = new DxcShaderCompiler();

            // 1. Fresh .cso with no defines is returned verbatim.
            Assert.Equal(fakeDxil, compiler.LoadOrCompile(hlslPath, "main", DxcShaderCompiler.DefaultComputeProfile, csoPath).ToArray());

            // 2. Passing defines bypasses fresh .cso and compiles via DXC.
            var withDefines = compiler.LoadOrCompile(hlslPath, "main", DxcShaderCompiler.DefaultComputeProfile, csoPath, defines: ["FOO=1"]);
            Assert.NotEqual(fakeDxil, withDefines.ToArray());
            Assert.True(withDefines.Length > fakeDxil.Length);

            // 3. Updating an #include'd header invalidates the .cso.
            File.SetLastWriteTimeUtc(incPath, baseTime.AddMinutes(5));
            var afterIncludeTouch = compiler.LoadOrCompile(hlslPath, "main", DxcShaderCompiler.DefaultComputeProfile, csoPath);
            Assert.NotEqual(fakeDxil, afterIncludeTouch.ToArray());
            Assert.True(afterIncludeTouch.Length > fakeDxil.Length);

            // 4. Updating the .hlsl itself invalidates the .cso.
            File.SetLastWriteTimeUtc(incPath, baseTime);
            File.SetLastWriteTimeUtc(hlslPath, baseTime.AddMinutes(5));
            var afterHlslTouch = compiler.LoadOrCompile(hlslPath, "main", DxcShaderCompiler.DefaultComputeProfile, csoPath);
            Assert.NotEqual(fakeDxil, afterHlslTouch.ToArray());
            Assert.True(afterHlslTouch.Length > fakeDxil.Length);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void DefaultCsoPathIsolatesEntryPointAndProfileAndKeepsExplicitVerbatim()
    {
        var tempDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fensalir-cso-iso-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var multiEntryHlsl = Path.Combine(tempDir, "MultiEntry.cs.hlsl");
            var multiProfileHlsl = Path.Combine(tempDir, "SharedShader.hlsl");

            var csoA = DxcShaderCompiler.ResolveCsoPath(multiEntryHlsl, "BakeTransmittance", DxcShaderCompiler.DefaultComputeProfile);
            var csoB = DxcShaderCompiler.ResolveCsoPath(multiEntryHlsl, "BakeSkyView", DxcShaderCompiler.DefaultComputeProfile);
            Assert.NotEqual(csoA, csoB);
            Assert.Equal(Path.Combine(tempDir, "MultiEntry.cs.BakeTransmittance.cs_6_6.cso"), csoA);
            Assert.Equal(Path.Combine(tempDir, "MultiEntry.cs.BakeSkyView.cs_6_6.cso"), csoB);

            var csoVs = DxcShaderCompiler.ResolveCsoPath(multiProfileHlsl, "main", DxcShaderCompiler.DefaultVertexProfile);
            var csoPs = DxcShaderCompiler.ResolveCsoPath(multiProfileHlsl, "main", DxcShaderCompiler.DefaultPixelProfile);
            Assert.NotEqual(csoVs, csoPs);
            Assert.Equal(Path.Combine(tempDir, "SharedShader.main.vs_6_6.cso"), csoVs);
            Assert.Equal(Path.Combine(tempDir, "SharedShader.main.ps_6_6.cso"), csoPs);

            var explicitCso = Path.Combine(tempDir, "custom_override.bin");
            Assert.Equal(explicitCso, DxcShaderCompiler.ResolveCsoPath(multiEntryHlsl, "BakeTransmittance", DxcShaderCompiler.DefaultComputeProfile, explicitCso));

            // End-to-end LoadOrCompile with csoPath=null loads distinct per-entry/profile .cso files cleanly.
            var bytesA = new byte[] { 0x44, 0x58, 0x42, 0x43, 0x0A };
            var bytesB = new byte[] { 0x44, 0x58, 0x42, 0x43, 0x0B };
            var bytesVs = new byte[] { 0x44, 0x58, 0x42, 0x43, 0x0C };
            var bytesPs = new byte[] { 0x44, 0x58, 0x42, 0x43, 0x0D };

            File.WriteAllText(multiEntryHlsl, "// dummy");
            File.WriteAllText(multiProfileHlsl, "// dummy");
            var past = DateTime.UtcNow.AddMinutes(-5);
            File.SetLastWriteTimeUtc(multiEntryHlsl, past);
            File.SetLastWriteTimeUtc(multiProfileHlsl, past);

            File.WriteAllBytes(csoA, bytesA);
            File.WriteAllBytes(csoB, bytesB);
            File.WriteAllBytes(csoVs, bytesVs);
            File.WriteAllBytes(csoPs, bytesPs);

            var compiler = new DxcShaderCompiler();
            Assert.Equal(bytesA, compiler.LoadOrCompile(multiEntryHlsl, "BakeTransmittance", DxcShaderCompiler.DefaultComputeProfile).ToArray());
            Assert.Equal(bytesB, compiler.LoadOrCompile(multiEntryHlsl, "BakeSkyView", DxcShaderCompiler.DefaultComputeProfile).ToArray());
            Assert.Equal(bytesVs, compiler.LoadOrCompile(multiProfileHlsl, "main", DxcShaderCompiler.DefaultVertexProfile).ToArray());
            Assert.Equal(bytesPs, compiler.LoadOrCompile(multiProfileHlsl, "main", DxcShaderCompiler.DefaultPixelProfile).ToArray());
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
