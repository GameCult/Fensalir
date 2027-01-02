using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;

namespace Fensalir.D3D12;

/// <summary>
/// Species bark rendering mode matching Rust to Dust <c>tree_bark.gdshader</c> verbatim.
/// </summary>
public enum TreeBarkSpecies : uint
{
    Default = 0,
    ScotsPine = 1,
    LondonPlane = 2,
    SilverBirch = 3,
    GiantSequoia = 4,
}

/// <summary>
/// Procedural cloth flag emblem matching Rust to Dust <c>flag_cloth.gdshader</c> verbatim.
/// </summary>
public enum FlagKind : uint
{
    Valais13Star = 0,
    Sion2Star = 1,
}

/// <summary>
/// 80-byte bindless vertex layout shared by <see cref="FoliageAndClothPass"/> shaders.
/// Color encodes (r = AO / outer_crown, g = flex, b = limb_phase, a = norm_h).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FoliageVertexGpu
{
    public Vector3 Position;
    public float Pad0;
    public Vector3 Normal;
    public float Pad1;
    public Vector4 Tangent;
    public Vector2 Uv;
    public Vector2 Pad2;
    public Vector4 Color;
}

/// <summary>
/// 160-byte bindless per-instance payload shared by <see cref="FoliageAndClothPass"/> shaders.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FoliageInstanceGpu
{
    public Matrix4x4 Model;
    public Matrix4x4 PrevModel;
    /// <summary>x = charred, y = inst_phase, z = species_bark_mode or flag_kind override (&lt;0 uses params.Mode), w = impostor scale override.</summary>
    public Vector4 InstanceCustom;
    /// <summary>rgb = leaf tint or impostor position_offset, w = extra.</summary>
    public Vector4 TintAndOffset;
}

/// <summary>
/// Per-draw parameters matching <c>FoliageParamsGpu</c> in TreeBark/TreeLeaves/TreeImpostor/FlagCloth HLSL shaders.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FoliageParamsGpu
{
    /// <summary>xyz = ambient_wind_dir, w = ambient_wind_speed.</summary>
    public Vector4 WindDirSpeed;
    /// <summary>x = elapsedTime, y = prevElapsedTime, z = gust_scale, w = alpha_scissor_threshold.</summary>
    public Vector4 TimeAndGust;
    /// <summary>rgba = albedo tint.</summary>
    public Vector4 AlbedoColor;
    /// <summary>rgb = backlight color, w = backlight_strength.</summary>
    public Vector4 BacklightAndStrength;
    /// <summary>x = normal_strength / albedo_gain, y = ao_light_affect, z = roughness, w = specular.</summary>
    public Vector4 MaterialParams;
    /// <summary>x = framesX, y = framesY, z = scale, w = unused.</summary>
    public Vector4 ImpostorParams;
    /// <summary>xyz = rtd_flow_origin, w = hasFlowField (0 or 1).</summary>
    public Vector4 FlowOriginAndActive;
    /// <summary>xyz = rtd_flow_inv_extent, w = unused.</summary>
    public Vector4 FlowInvExtent;
    public uint FlowFieldSrv;
    public uint Mode;
    public uint Pad0;
    public uint Pad1;

    public static FoliageParamsGpu DefaultBark(float elapsedTime, float prevElapsedTime, TreeBarkSpecies species = TreeBarkSpecies.Default) => new()
    {
        WindDirSpeed = new Vector4(0.85f, 0.04f, -0.52f, 1.6f),
        TimeAndGust = new Vector4(elapsedTime, prevElapsedTime, 0.045f, 0.45f),
        AlbedoColor = new Vector4(0.70f, 0.62f, 0.52f, 1.0f),
        BacklightAndStrength = Vector4.Zero,
        MaterialParams = new Vector4(1.05f, 0.72f, 0.85f, 0.14f),
        ImpostorParams = Vector4.Zero,
        FlowOriginAndActive = Vector4.Zero,
        FlowInvExtent = Vector4.One,
        FlowFieldSrv = BindlessSrv.Invalid.Index,
        Mode = (uint)species,
    };

    public static FoliageParamsGpu DefaultLeaves(float elapsedTime, float prevElapsedTime, float backlightStrength = 0.85f) => new()
    {
        WindDirSpeed = new Vector4(0.85f, 0.04f, -0.52f, 1.6f),
        TimeAndGust = new Vector4(elapsedTime, prevElapsedTime, 0.045f, 0.45f),
        AlbedoColor = Vector4.One,
        BacklightAndStrength = new Vector4(0.42f, 0.48f, 0.18f, backlightStrength),
        MaterialParams = new Vector4(1.0f, 0.75f, 0.62f, 0.22f),
        ImpostorParams = Vector4.Zero,
        FlowOriginAndActive = Vector4.Zero,
        FlowInvExtent = Vector4.One,
        FlowFieldSrv = BindlessSrv.Invalid.Index,
        Mode = 0u,
    };

    public static FoliageParamsGpu DefaultImpostor(float elapsedTime, float prevElapsedTime, float scale = 3.8f, float backlightStrength = 0.85f) => new()
    {
        WindDirSpeed = new Vector4(0.85f, 0.04f, -0.52f, 1.6f),
        TimeAndGust = new Vector4(elapsedTime, prevElapsedTime, 0.045f, 0.45f),
        AlbedoColor = Vector4.One,
        BacklightAndStrength = new Vector4(0.42f, 0.48f, 0.18f, backlightStrength),
        MaterialParams = new Vector4(1.0f, 0.65f, 0.64f, 0.22f),
        ImpostorParams = new Vector4(6f, 6f, scale, 0f),
        FlowOriginAndActive = Vector4.Zero,
        FlowInvExtent = Vector4.One,
        FlowFieldSrv = BindlessSrv.Invalid.Index,
        Mode = 0u,
    };

    public static FoliageParamsGpu DefaultFlag(float elapsedTime, float prevElapsedTime, FlagKind kind = FlagKind.Valais13Star) => new()
    {
        WindDirSpeed = new Vector4(0.85f, 0.04f, -0.52f, 1.6f),
        TimeAndGust = new Vector4(elapsedTime, prevElapsedTime, 0.045f, 0.45f),
        AlbedoColor = Vector4.One,
        BacklightAndStrength = new Vector4(1f, 1f, 1f, 0.30f),
        MaterialParams = new Vector4(1f, 0f, 0.78f, 0.15f),
        ImpostorParams = Vector4.Zero,
        FlowOriginAndActive = Vector4.Zero,
        FlowInvExtent = Vector4.One,
        FlowFieldSrv = BindlessSrv.Invalid.Index,
        Mode = (uint)kind,
    };
}

[StructLayout(LayoutKind.Sequential)]
internal struct FoliageRootConstants
{
    public uint FrameCameraSrv;
    public uint FrameLightingSrv;
    public uint ParamsSrv;
    public uint InstanceSrv;
    public uint VertexSrv;
    public uint IndexSrv;
    public uint AlbedoTexSrv;
    public uint NormalTexSrv;
    public uint LinearClampSampler;
    public uint LinearWrapSampler;
    public uint BaseInstance;
    public uint DrawIndex;
    public uint ParamsIndex;
}

/// <summary>
/// Non-aliasing slice descriptor returned by <see cref="FoliageAndClothPass"/> <c>Update*</c> calls
/// so multiple draws per category can coexist in the same frame slot without overwriting offset 0.
/// </summary>
public readonly record struct FoliageBatchSlice(uint ParamsIndex, uint BaseInstance, uint InstanceCount);

/// <summary>
/// Uploaded bindless mesh handle owned by <see cref="FoliageAndClothPass"/> or a caller.
/// </summary>
public sealed class FoliageMeshHandle : IDisposable
{
    private readonly BindlessHeap bindless;
    private bool disposed;

    internal FoliageMeshHandle(
        BindlessHeap bindless,
        ID3D12Resource vertexBuffer,
        BindlessSrv vertexSrv,
        ID3D12Resource indexBuffer,
        BindlessSrv indexSrv,
        uint indexCount)
    {
        this.bindless = bindless;
        VertexBuffer = vertexBuffer;
        VertexSrv = vertexSrv;
        IndexBuffer = indexBuffer;
        IndexSrv = indexSrv;
        IndexCount = indexCount;
    }

    public ID3D12Resource VertexBuffer { get; }
    public BindlessSrv VertexSrv { get; }
    public ID3D12Resource IndexBuffer { get; }
    public BindlessSrv IndexSrv { get; }
    public uint IndexCount { get; }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        if (VertexSrv.IsValid) bindless.Retire(VertexSrv);
        if (IndexSrv.IsValid) bindless.Retire(IndexSrv);
        bindless.RetireResource(VertexBuffer);
        bindless.RetireResource(IndexBuffer);
    }
}
