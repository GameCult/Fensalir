using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;

namespace Fensalir.D3D12;

public readonly record struct CustomMaterialHandle(uint Slot, uint Generation)
{
    public static CustomMaterialHandle Invalid => default;
    public bool IsValid => Generation != 0u;
}

public enum CustomShaderDepthMode
{
    StandardOpaque,
    StandardMask,
    Custom,
}

public enum CustomShaderShadowMode
{
    StandardOpaque,
    StandardMask,
    None,
    Custom,
}

public readonly record struct ShaderStageSource
{
    private ShaderStageSource(
        string? filePath,
        string? source,
        string sourceName,
        string entryPoint,
        IReadOnlyList<string>? defines)
    {
        FilePath = filePath;
        Source = source;
        SourceName = sourceName;
        EntryPoint = entryPoint;
        Defines = defines;
    }

    public string? FilePath { get; }
    public string? Source { get; }
    public string SourceName { get; }
    public string EntryPoint { get; }
    public IReadOnlyList<string>? Defines { get; }

    public static ShaderStageSource FromFile(
        string filePath,
        string entryPoint = "main",
        IReadOnlyList<string>? defines = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryPoint);
        return new ShaderStageSource(filePath, null, filePath, entryPoint, defines);
    }

    public static ShaderStageSource FromSource(
        string source,
        string sourceName,
        string entryPoint = "main",
        IReadOnlyList<string>? defines = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryPoint);
        return new ShaderStageSource(null, source, sourceName, entryPoint, defines);
    }

    internal void Validate(string stageName)
    {
        var hasFile = !string.IsNullOrWhiteSpace(FilePath);
        var hasSource = !string.IsNullOrWhiteSpace(Source);
        if (hasFile == hasSource)
        {
            throw new ArgumentException(
                $"Shader stage '{stageName}' must specify exactly one of FilePath or Source.",
                stageName);
        }

        if (string.IsNullOrWhiteSpace(EntryPoint))
        {
            throw new ArgumentException(
                $"Shader stage '{stageName}' must specify a non-empty EntryPoint.",
                stageName);
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct CustomRootConstants64
{
    public uint Dword0;
    public uint Dword1;
    public uint Dword2;
    public uint Dword3;
    public uint Dword4;
    public uint Dword5;
    public uint Dword6;
    public uint Dword7;
    public uint Dword8;
    public uint Dword9;
    public uint Dword10;
    public uint Dword11;
    public uint Dword12;
    public uint Dword13;
    public uint Dword14;
    public uint Dword15;

    public static CustomRootConstants64 FromVector4s(
        Vector4 c0,
        Vector4 c1 = default,
        Vector4 c2 = default,
        Vector4 c3 = default) => new()
    {
        Dword0 = BitConverter.SingleToUInt32Bits(c0.X),
        Dword1 = BitConverter.SingleToUInt32Bits(c0.Y),
        Dword2 = BitConverter.SingleToUInt32Bits(c0.Z),
        Dword3 = BitConverter.SingleToUInt32Bits(c0.W),
        Dword4 = BitConverter.SingleToUInt32Bits(c1.X),
        Dword5 = BitConverter.SingleToUInt32Bits(c1.Y),
        Dword6 = BitConverter.SingleToUInt32Bits(c1.Z),
        Dword7 = BitConverter.SingleToUInt32Bits(c1.W),
        Dword8 = BitConverter.SingleToUInt32Bits(c2.X),
        Dword9 = BitConverter.SingleToUInt32Bits(c2.Y),
        Dword10 = BitConverter.SingleToUInt32Bits(c2.Z),
        Dword11 = BitConverter.SingleToUInt32Bits(c2.W),
        Dword12 = BitConverter.SingleToUInt32Bits(c3.X),
        Dword13 = BitConverter.SingleToUInt32Bits(c3.Y),
        Dword14 = BitConverter.SingleToUInt32Bits(c3.Z),
        Dword15 = BitConverter.SingleToUInt32Bits(c3.W),
    };
}

public sealed record CustomShaderDesc(
    string Name,
    ShaderStageSource PixelShader,
    ShaderStageSource? VertexShader = null,
    IReadOnlyList<string>? IncludeDirectories = null,
    CullMode CullMode = CullMode.Back,
    CustomShaderDepthMode DepthMode = CustomShaderDepthMode.StandardOpaque,
    ShaderStageSource? DepthVertexShader = null,
    ShaderStageSource? DepthPixelShader = null,
    CustomShaderShadowMode ShadowMode = CustomShaderShadowMode.StandardOpaque,
    ShaderStageSource? ShadowVertexShader = null,
    ShaderStageSource? ShadowPixelShader = null);
