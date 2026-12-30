using System.Runtime.CompilerServices;
using Vortice.Dxc;

namespace Fensalir.D3D12;

/// <summary>
/// Single shader compilation seam (Ruling 2A):
/// loads precompiled .cso DXIL if present and newer than the source .hlsl,
/// otherwise compiles HLSL to SM 6.6 DXIL at runtime via DXC (Vortice.Dxc).
/// Fails loudly with full compiler diagnostics on error.
/// </summary>
public sealed class DxcShaderCompiler
{
    public const string DefaultComputeProfile = "cs_6_6";
    public const string DefaultVertexProfile = "vs_6_6";
    public const string DefaultPixelProfile = "ps_6_6";

    public ReadOnlyMemory<byte> LoadOrCompile(
        string hlslPath,
        string entryPoint,
        string profile,
        string? csoPath = null,
        IReadOnlyList<string>? defines = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hlslPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryPoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);

        var resolvedCso = csoPath ?? Path.ChangeExtension(hlslPath, ".cso");
        if (File.Exists(resolvedCso))
        {
            var csoFresh = !File.Exists(hlslPath) ||
                           File.GetLastWriteTimeUtc(resolvedCso) >= File.GetLastWriteTimeUtc(hlslPath);
            if (csoFresh)
            {
                return File.ReadAllBytes(resolvedCso);
            }
        }

        if (!File.Exists(hlslPath))
        {
            throw new FileNotFoundException($"HLSL shader source not found (and no .cso at '{resolvedCso}'): {hlslPath}", hlslPath);
        }

        var source = File.ReadAllText(hlslPath);
        var includeDir = Path.GetDirectoryName(Path.GetFullPath(hlslPath));
        return CompileSource(source, hlslPath, entryPoint, profile, includeDir, defines);
    }

    public ReadOnlyMemory<byte> CompileSource(
        string hlslSource,
        string sourceName,
        string entryPoint,
        string profile,
        string? includeDirectory = null,
        IReadOnlyList<string>? defines = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hlslSource);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryPoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);

        var args = new List<string>
        {
            "-E", entryPoint,
            "-T", profile,
            "-HV", "2021",
            "-O3",
            "-WX",
            "-Qstrip_debug",
        };

        if (!string.IsNullOrWhiteSpace(includeDirectory))
        {
            args.Add("-I");
            args.Add(includeDirectory);
        }

        if (defines is not null)
        {
            foreach (var define in defines)
            {
                if (!string.IsNullOrWhiteSpace(define))
                {
                    args.Add("-D");
                    args.Add(define);
                }
            }
        }

        using var result = DxcCompiler.Compile(hlslSource, args.ToArray());
        if (result is null)
        {
            throw new InvalidOperationException($"DXC returned null result compiling '{sourceName}' ({entryPoint}, {profile}).");
        }

        var status = result.GetStatus();
        var errors = result.GetErrors();
        if (status.Failure)
        {
            var diagnostics = string.IsNullOrWhiteSpace(errors) ? "(no diagnostics emitted)" : errors.Trim();
            throw new InvalidOperationException(
                $"DXC failed compiling '{sourceName}' (entry '{entryPoint}', profile '{profile}'):\n{diagnostics}");
        }

        using var blob = result.GetOutput(DxcOutKind.Object);
        if (blob is null)
        {
            throw new InvalidOperationException(
                $"DXC produced null DXIL bytecode blob for '{sourceName}' (entry '{entryPoint}', profile '{profile}').");
        }

        var bytes = blob.AsBytes();
        if (bytes.Length == 0)
        {
            throw new InvalidOperationException(
                $"DXC produced empty DXIL bytecode for '{sourceName}' (entry '{entryPoint}', profile '{profile}').");
        }

        return bytes;
    }
}
