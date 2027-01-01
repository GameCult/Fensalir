using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.D3D12;

namespace Fensalir.Tests;

[Trait("Category", "Cpu")]
public sealed class CustomShaderDxcTests
{
    [Fact]
    public void CustomMaterialHandle_DefaultAndZeroGenerationAreInvalid()
    {
        Assert.Equal(default, CustomMaterialHandle.Invalid);
        Assert.False(CustomMaterialHandle.Invalid.IsValid);
        Assert.False(new CustomMaterialHandle(3u, 0u).IsValid);
        Assert.True(new CustomMaterialHandle(0u, 1u).IsValid);
        Assert.True(new CustomMaterialHandle(7u, 42u).IsValid);
    }

    [Fact]
    public void ShaderStageSource_ValidatesPathAndSourceFactories()
    {
        var fromFile = ShaderStageSource.FromFile("foo.ps.hlsl", "PsMain", ["FOO=1"]);
        Assert.Equal("foo.ps.hlsl", fromFile.FilePath);
        Assert.Null(fromFile.Source);
        Assert.Equal("PsMain", fromFile.EntryPoint);
        Assert.Equal(["FOO=1"], fromFile.Defines);

        var fromSource = ShaderStageSource.FromSource("float4 main() : SV_Target0 { return 1; }", "inline.ps.hlsl");
        Assert.Null(fromSource.FilePath);
        Assert.NotNull(fromSource.Source);
        Assert.Equal("inline.ps.hlsl", fromSource.SourceName);
        Assert.Equal("main", fromSource.EntryPoint);

        Assert.Throws<ArgumentException>(() => ShaderStageSource.FromFile(""));
        Assert.Throws<ArgumentException>(() => ShaderStageSource.FromFile("foo.hlsl", ""));
        Assert.Throws<ArgumentException>(() => ShaderStageSource.FromSource("", "name.hlsl"));
        Assert.Throws<ArgumentException>(() => ShaderStageSource.FromSource("code", ""));
        Assert.Throws<ArgumentException>(() => ShaderStageSource.FromSource("code", "name.hlsl", " "));
    }

    [Fact]
    public void RootConstantStructs_HaveExactGpuSizesAndBaseInstanceOffset()
    {
        Assert.Equal(64, Marshal.SizeOf<CustomRootConstants64>());
        Assert.Equal(64, Marshal.SizeOf<PbrMeshPass.PbrRootConstants>());
        Assert.Equal(128, Marshal.SizeOf<PbrMeshPass.PbrCustomRootConstants32>());
        Assert.Equal(
            (nint)(IndirectDrawPass.BaseInstanceRootConstantOffset * 4),
            Marshal.OffsetOf<PbrMeshPass.PbrRootConstants>(nameof(PbrMeshPass.PbrRootConstants.BaseInstance)));

        var c0 = new Vector4(1.25f, -0.5f, 3.5f, 0.75f);
        var c1 = new Vector4(10f, 20f, 30f, 40f);
        var rc64 = CustomRootConstants64.FromVector4s(c0, c1);
        Assert.Equal(BitConverter.SingleToUInt32Bits(c0.X), rc64.Dword0);
        Assert.Equal(BitConverter.SingleToUInt32Bits(c0.Y), rc64.Dword1);
        Assert.Equal(BitConverter.SingleToUInt32Bits(c0.Z), rc64.Dword2);
        Assert.Equal(BitConverter.SingleToUInt32Bits(c0.W), rc64.Dword3);
        Assert.Equal(BitConverter.SingleToUInt32Bits(c1.X), rc64.Dword4);
        Assert.Equal(BitConverter.SingleToUInt32Bits(c1.W), rc64.Dword7);
        Assert.Equal(0u, rc64.Dword8);
        Assert.Equal(0u, rc64.Dword15);
    }

    [Fact]
    public void Dxc_CompilesStockPbrMeshShadersWithPbrCommonInclude()
    {
        var shaderDir = PbrMeshPass.DefaultShaderDirectory;
        var compiler = new DxcShaderCompiler();

        TryCompileWithDxcGuard(() =>
        {
            var vs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "PbrMesh.vs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "PbrMesh.ps.hlsl"),
                "main",
                DxcShaderCompiler.DefaultPixelProfile);

            Assert.True(vs.Length > 0);
            Assert.True(ps.Length > 0);
        });
    }

    [Fact]
    public void Dxc_CompilesMechPaintAndSionBuildingFromExternalTempDir_AndChecksIncludeFreshness()
    {
        var tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-custom-dxc-" + Guid.NewGuid().ToString("N"))).FullName;
        var extraIncDir = Directory.CreateDirectory(Path.Combine(tempDir, "extra_inc")).FullName;

        try
        {
            var extraHeaderPath = Path.Combine(extraIncDir, "MechPalette.hlsli");
            File.WriteAllText(extraHeaderPath, "static const float kMechSpecBoost = 1.15f;\n");

            const string mechPaintPs = """
                #define FENSALIR_CUSTOM_ROOT_CONSTANTS
                #include "PbrCommon.hlsl"
                #include "MechPalette.hlsli"

                struct MechRootConstants
                {
                    PbrRootConstants Base;
                    uint4 CustomInline[4];
                };

                ConstantBuffer<MechRootConstants> gCustomRoot : register(b0);

                PbrPsOut main(PbrVsOut input, bool isFrontFace : SV_IsFrontFace)
                {
                    if (Fensalir_ShouldClipVerseAndPortal(gCustomRoot.Base, input.Position, input.WorldPos))
                    {
                        discard;
                    }

                    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gCustomRoot.Base.FrameCameraSrv];
                    PbrFrameCameraGpu cam = camBuf[0];

                    StructuredBuffer<PbrMaterial> materials = ResourceDescriptorHeap[input.MaterialSrv];
                    PbrMaterial mat = materials[input.MaterialIndex];

                    StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gCustomRoot.Base.FrameLightingSrv];
                    FrameLightingDataGpu fl = flBuf[0];

                    float4 baseColor;
                    float metallic;
                    float roughness;
                    float3 geomN;
                    float3 n;
                    float3 emissive;
                    Fensalir_SampleStandardMaterial(
                        mat,
                        input.Uv,
                        input.WorldPos,
                        input.WorldNormal,
                        isFrontFace,
                        gCustomRoot.Base.SamplerIdx,
                        baseColor,
                        metallic,
                        roughness,
                        geomN,
                        n,
                        emissive);

                    float4 inlineTint = asfloat(gCustomRoot.CustomInline[0]);
                    baseColor.rgb *= inlineTint.rgb;
                    if (gCustomRoot.Base.CustomDataSrv != INVALID_BINDLESS)
                    {
                        StructuredBuffer<float4> mechBuf = ResourceDescriptorHeap[gCustomRoot.Base.CustomDataSrv];
                        baseColor.rgb *= mechBuf[gCustomRoot.Base.CustomDataIndex].rgb * kMechSpecBoost;
                    }

                    float3 color = Fensalir_EvaluatePbrLighting(
                        gCustomRoot.Base,
                        cam,
                        fl,
                        input.Position,
                        input.WorldPos,
                        geomN,
                        n,
                        input.ViewDepth,
                        baseColor.rgb,
                        metallic,
                        roughness,
                        emissive);

                    PbrPsOut o;
                    o.Color = float4(color, 1.0f);
                    o.Velocity = Fensalir_ComputeVelocityUv(input.CurrClip, input.PrevClip);
                    o.NormalRoughness = float4(normalize(n), roughness);
                    o.AlbedoMetallic = float4(saturate(baseColor.rgb), metallic);
                    return o;
                }
                """;

            const string sionBuildingVs = """
                #include "PbrCommon.hlsl"

                PbrVsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
                {
                    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
                    PbrFrameCameraGpu cam = camBuf[0];

                    StructuredBuffer<PbrInstance> instances = ResourceDescriptorHeap[gRoot.InstanceSrv];
                    PbrInstance inst = instances[gRoot.BaseInstance + instanceId];

                    if (gRoot.ActiveVerse != INVALID_BINDLESS && (inst.VerseMask & (1u << (gRoot.ActiveVerse & 31u))) == 0u)
                    {
                        PbrVsOut emptyOut = (PbrVsOut)0;
                        emptyOut.Position = float4(2.0f, 2.0f, 2.0f, 1.0f);
                        return emptyOut;
                    }

                    StructuredBuffer<uint> indices = ResourceDescriptorHeap[gRoot.IndexSrv];
                    StructuredBuffer<PbrVertex> vertices = ResourceDescriptorHeap[gRoot.VertexSrv];

                    uint idx = indices[gRoot.FirstIndex + vertexId];
                    PbrVertex v = vertices[idx];

                    float3 localPos = v.Position;
                    localPos.y += sin(localPos.x * 2.0f) * 0.05f;

                    float4 worldPos = mul(float4(localPos, 1.0f), inst.World);
                    float4 prevWorldPos = mul(float4(localPos, 1.0f), inst.PrevWorld);
                    float3 worldNormal = normalize(mul(float4(v.Normal, 0.0f), inst.NormalMatrix).xyz);

                    float4 clipPosJittered = mul(worldPos, cam.ViewProjJittered);
                    float4 currClipUnjittered = mul(worldPos, cam.ViewProjUnjittered);
                    float4 prevClipUnjittered = mul(prevWorldPos, cam.PrevViewProjUnjittered);

                    PbrVsOut o;
                    o.Position = clipPosJittered;
                    o.WorldPos = worldPos.xyz;
                    o.WorldNormal = worldNormal;
                    o.Uv = v.Uv;
                    o.ViewDepth = currClipUnjittered.w;
                    o.MaterialIndex = inst.MaterialIndex;
                    o.MaterialSrv = gRoot.MaterialSrv;
                    o.CurrClip = currClipUnjittered;
                    o.PrevClip = prevClipUnjittered;
                    return o;
                }
                """;

            const string sionBuildingPs = """
                #include "PbrCommon.hlsl"

                PbrPsOut main(PbrVsOut input, bool isFrontFace : SV_IsFrontFace)
                {
                    if (Fensalir_ShouldClipVerseAndPortal(gRoot, input.Position, input.WorldPos))
                    {
                        discard;
                    }

                    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
                    PbrFrameCameraGpu cam = camBuf[0];

                    StructuredBuffer<PbrMaterial> materials = ResourceDescriptorHeap[input.MaterialSrv];
                    PbrMaterial mat = materials[input.MaterialIndex];

                    StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
                    FrameLightingDataGpu fl = flBuf[0];

                    float4 baseColor;
                    float metallic;
                    float roughness;
                    float3 geomN;
                    float3 n;
                    float3 emissive;
                    Fensalir_SampleStandardMaterial(
                        mat,
                        input.Uv,
                        input.WorldPos,
                        input.WorldNormal,
                        isFrontFace,
                        gRoot.SamplerIdx,
                        baseColor,
                        metallic,
                        roughness,
                        geomN,
                        n,
                        emissive);

                    float3 color = Fensalir_EvaluatePbrLighting(
                        gRoot,
                        cam,
                        fl,
                        input.Position,
                        input.WorldPos,
                        geomN,
                        n,
                        input.ViewDepth,
                        baseColor.rgb,
                        metallic,
                        roughness,
                        emissive);

                    PbrPsOut o;
                    o.Color = float4(color, 1.0f);
                    o.Velocity = Fensalir_ComputeVelocityUv(input.CurrClip, input.PrevClip);
                    o.NormalRoughness = float4(normalize(n), roughness);
                    o.AlbedoMetallic = float4(saturate(baseColor.rgb), metallic);
                    return o;
                }
                """;

            var mechPsPath = Path.Combine(tempDir, "mech_paint.ps.hlsl");
            var mechCsoPath = Path.Combine(tempDir, "mech_paint.ps.cso");
            var sionVsPath = Path.Combine(tempDir, "sion_building.vs.hlsl");
            var sionPsPath = Path.Combine(tempDir, "sion_building.ps.hlsl");

            File.WriteAllText(mechPsPath, mechPaintPs);
            File.WriteAllText(sionVsPath, sionBuildingVs);
            File.WriteAllText(sionPsPath, sionBuildingPs);

            var compiler = new DxcShaderCompiler();
            var includeDirs = new[] { extraIncDir, PbrMeshPass.DefaultShaderDirectory };

            TryCompileWithDxcGuard(() =>
            {
                var mechDxil = compiler.LoadOrCompile(
                    mechPsPath,
                    "main",
                    DxcShaderCompiler.DefaultPixelProfile,
                    additionalIncludeDirectories: includeDirs);
                var sionVsDxil = compiler.LoadOrCompile(
                    sionVsPath,
                    "main",
                    DxcShaderCompiler.DefaultVertexProfile,
                    additionalIncludeDirectories: includeDirs);
                var sionPsDxil = compiler.LoadOrCompile(
                    sionPsPath,
                    "main",
                    DxcShaderCompiler.DefaultPixelProfile,
                    additionalIncludeDirectories: includeDirs);

                Assert.True(mechDxil.Length > 0);
                Assert.True(sionVsDxil.Length > 0);
                Assert.True(sionPsDxil.Length > 0);

                // Verify CSO freshness checks resolve headers across additionalIncludeDirectories.
                var fakeCso = new byte[] { 1, 2, 3, 4 };
                File.WriteAllBytes(mechCsoPath, fakeCso);
                var now = DateTime.UtcNow;
                var baseTime = now.AddMinutes(-10);
                File.SetLastWriteTimeUtc(mechPsPath, baseTime);
                File.SetLastWriteTimeUtc(extraHeaderPath, baseTime);
                File.SetLastWriteTimeUtc(mechCsoPath, now);

                var fromFreshCso = compiler.LoadOrCompile(
                    mechPsPath,
                    "main",
                    DxcShaderCompiler.DefaultPixelProfile,
                    mechCsoPath,
                    additionalIncludeDirectories: includeDirs);
                Assert.Equal(fakeCso, fromFreshCso.ToArray());

                // Touch header in additionalIncludeDirectories -> must invalidate CSO and recompile via DXC.
                File.SetLastWriteTimeUtc(extraHeaderPath, now.AddMinutes(5));
                var recompiled = compiler.LoadOrCompile(
                    mechPsPath,
                    "main",
                    DxcShaderCompiler.DefaultPixelProfile,
                    mechCsoPath,
                    additionalIncludeDirectories: includeDirs);
                Assert.NotEqual(fakeCso, recompiled.ToArray());
                Assert.True(recompiled.Length > fakeCso.Length);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void TryCompileWithDxcGuard(Action compileAction)
    {
        try
        {
            compileAction();
        }
        catch (DllNotFoundException) when (!OperatingSystem.IsWindows())
        {
            // Native libdxcompiler.so unavailable on this Linux host; compilation still verified when present.
        }
    }
}
