using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Vortice.Dxc;

namespace Fensalir.D3D12;

/// <summary>
/// Single shader compilation seam (Ruling 2A):
/// loads precompiled .cso DXIL if no defines are passed and the .cso is up-to-date
/// relative to the source .hlsl and all recursively included local files,
/// otherwise compiles HLSL to SM 6.6 DXIL at runtime via DXC (Vortice.Dxc).
/// Fails loudly with full compiler diagnostics on error.
/// </summary>
public sealed partial class DxcShaderCompiler
{
    public const string DefaultComputeProfile = "cs_6_6";
    public const string DefaultVertexProfile = "vs_6_6";
    public const string DefaultPixelProfile = "ps_6_6";

    internal static string ResolveCsoPath(string hlslPath, string entryPoint, string profile, string? csoPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hlslPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryPoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);

        return csoPath ?? $"{Path.ChangeExtension(hlslPath, null)}.{entryPoint}.{profile}.cso";
    }

    public ReadOnlyMemory<byte> LoadOrCompile(
        string hlslPath,
        string entryPoint,
        string profile,
        string? csoPath = null,
        IReadOnlyList<string>? defines = null,
        IReadOnlyList<string>? additionalIncludeDirectories = null)
    {
        var resolvedCso = ResolveCsoPath(hlslPath, entryPoint, profile, csoPath);
        var hasDefines = defines is not null && defines.Any(d => !string.IsNullOrWhiteSpace(d));
        if (!hasDefines && File.Exists(resolvedCso))
        {
            if (!File.Exists(hlslPath))
            {
                return File.ReadAllBytes(resolvedCso);
            }

            var csoTime = File.GetLastWriteTimeUtc(resolvedCso);
            if (IsCsoFresh(hlslPath, csoTime, additionalIncludeDirectories))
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
        return CompileSource(source, hlslPath, entryPoint, profile, includeDir, defines, additionalIncludeDirectories);
    }

    private static bool IsCsoFresh(
        string hlslPath,
        DateTime csoTimeUtc,
        IReadOnlyList<string>? additionalIncludeDirectories)
    {
        var visited = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        return AreSourcesOlderOrEqual(Path.GetFullPath(hlslPath), csoTimeUtc, visited, additionalIncludeDirectories);
    }

    private static bool AreSourcesOlderOrEqual(
        string filePath,
        DateTime csoTimeUtc,
        HashSet<string> visited,
        IReadOnlyList<string>? additionalIncludeDirectories)
    {
        if (!visited.Add(filePath))
        {
            return true;
        }

        if (!File.Exists(filePath))
        {
            return false;
        }

        if (File.GetLastWriteTimeUtc(filePath) > csoTimeUtc)
        {
            return false;
        }

        var dir = Path.GetDirectoryName(filePath);
        foreach (var match in LocalIncludeRegex().Matches(File.ReadAllText(filePath)).Cast<Match>())
        {
            var includeRelative = match.Groups[1].Value;
            var resolvedInclude = ResolveIncludePath(dir, includeRelative, additionalIncludeDirectories);
            if (resolvedInclude is null || !AreSourcesOlderOrEqual(resolvedInclude, csoTimeUtc, visited, additionalIncludeDirectories))
            {
                return false;
            }
        }

        return true;
    }

    private static string? ResolveIncludePath(
        string? localDir,
        string includeRelative,
        IReadOnlyList<string>? additionalIncludeDirectories)
    {
        if (!string.IsNullOrWhiteSpace(localDir))
        {
            var localCandidate = Path.GetFullPath(Path.Combine(localDir, includeRelative));
            if (File.Exists(localCandidate))
            {
                return localCandidate;
            }
        }

        if (additionalIncludeDirectories is not null)
        {
            foreach (var extraDir in additionalIncludeDirectories)
            {
                if (string.IsNullOrWhiteSpace(extraDir))
                {
                    continue;
                }

                var extraCandidate = Path.GetFullPath(Path.Combine(extraDir, includeRelative));
                if (File.Exists(extraCandidate))
                {
                    return extraCandidate;
                }
            }
        }

        return null;
    }

    [GeneratedRegex(@"^\s*#\s*include\s*[""<]([^"">]+)["">]", RegexOptions.Multiline)]
    private static partial Regex LocalIncludeRegex();

    public ReadOnlyMemory<byte> CompileSource(
        string hlslSource,
        string sourceName,
        string entryPoint,
        string profile,
        string? includeDirectory = null,
        IReadOnlyList<string>? defines = null,
        IReadOnlyList<string>? additionalIncludeDirectories = null,
        IReadOnlyList<string>? extraArgs = null)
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

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seenIncludeDirs = new HashSet<string>(pathComparer);
        void AddIncludeDirectory(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                return;
            }

            var fullDir = Path.GetFullPath(dir);
            if (seenIncludeDirs.Add(fullDir))
            {
                args.Add("-I");
                args.Add(fullDir);
            }
        }

        AddIncludeDirectory(includeDirectory);
        if (additionalIncludeDirectories is not null)
        {
            foreach (var dir in additionalIncludeDirectories)
            {
                AddIncludeDirectory(dir);
            }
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

        if (extraArgs is not null)
        {
            foreach (var arg in extraArgs)
            {
                if (!string.IsNullOrWhiteSpace(arg))
                {
                    args.Add(arg);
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
