using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;

namespace Fensalir.D3D12;

/// <summary>
/// Geometry topology kind generated procedurally by <c>VfxPrimitive.vs.hlsl</c>.
/// </summary>
public enum VfxPrimitiveKind : uint
{
    BillboardQuad = 0,
    CapsuleBeam = 1,
    ConeShell = 2,
    CylinderVeil = 3,
    RingDisc = 4,
}

/// <summary>
/// Blend pipeline selection for <see cref="VfxPrimitivePass"/>.
/// </summary>
public enum VfxBlendMode : uint
{
    Additive = 0,
    Alpha = 1,
}

/// <summary>
/// Procedural / textured mask mode evaluated in <c>VfxPrimitive.ps.hlsl</c>.
/// </summary>
public enum VfxShapeMode : uint
{
    SoftDisc = 0,
    PetalStar = 1,
    Ring = 2,
    SolidBeam = 3,
    ShellFresnel = 4,
    Textured = 5,
}

/// <summary>
/// Per-instance behavioral flags for <see cref="VfxPrimitiveInstanceGpu"/>.
/// </summary>
[Flags]
public enum VfxPrimitiveFlags : uint
{
    None = 0,
    NoDepthTest = 1 << 0,
    CameraFaceAxis = 1 << 1,
    DoubleSidedFresnel = 1 << 2,
    InvertFresnel = 1 << 3,
    DisableSoftFade = 1 << 4,
    AdditiveCoreBoost = 1 << 5,
}

/// <summary>
/// 8-DWORD (32-byte) root constants passed to <c>VfxPrimitive.{vs,ps}.hlsl</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VfxRootConstants
{
    public uint FrameCameraSrv;
    public uint InstanceSrv;
    public uint DepthSrv;
    public uint LinearClampSampler;
    public uint BaseInstance;
    public uint ShellSegments;
    public float InvWidth;
    public float InvHeight;
}

/// <summary>
/// 112-byte (7 x 16-byte rows), 16-byte-aligned GPU instance record for <see cref="VfxPrimitivePass"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct VfxPrimitiveInstanceGpu
{
    public Vector3 Start;
    public float RadiusStart;

    public Vector3 End;
    public float RadiusEnd;

    public Vector4 Color;
    public Vector4 SecondaryColor;

    public float SoftFadeMeters;
    public float AgeNorm;
    public float Param0;
    public float Param1;

    public float Phase;
    public float UvScale;
    public float AlphaScale;
    public uint TextureSrv;

    public uint Kind;
    public uint BlendMode;
    public uint ShapeMode;
    public uint Flags;

    private static uint ResolveTextureSrv(BindlessSrv? textureSrv)
        => textureSrv is { IsValid: true } s ? s.Index : BindlessSrv.InvalidIndex;

    public static VfxPrimitiveInstanceGpu CreateBillboardQuad(
        Vector3 position,
        float radius,
        Vector4 color,
        VfxBlendMode blendMode = VfxBlendMode.Additive,
        VfxShapeMode shapeMode = VfxShapeMode.SoftDisc,
        Vector4? secondaryColor = null,
        float softFadeMeters = 0.25f,
        float ageNorm = 0f,
        float param0 = 1.25f,
        float param1 = 0f,
        float phase = 0f,
        float uvScale = 1f,
        float alphaScale = 1f,
        VfxPrimitiveFlags flags = VfxPrimitiveFlags.None,
        BindlessSrv? textureSrv = null,
        Vector3? alignAxis = null)
    {
        if (alignAxis.HasValue)
        {
            flags |= VfxPrimitiveFlags.CameraFaceAxis;
        }

        return new VfxPrimitiveInstanceGpu
        {
            Start = position,
            RadiusStart = radius,
            End = alignAxis ?? Vector3.Zero,
            RadiusEnd = radius,
            Color = color,
            SecondaryColor = secondaryColor ?? color,
            SoftFadeMeters = softFadeMeters,
            AgeNorm = ageNorm,
            Param0 = param0,
            Param1 = param1,
            Phase = phase,
            UvScale = uvScale,
            AlphaScale = alphaScale,
            TextureSrv = ResolveTextureSrv(textureSrv),
            Kind = (uint)VfxPrimitiveKind.BillboardQuad,
            BlendMode = (uint)blendMode,
            ShapeMode = (uint)shapeMode,
            Flags = (uint)flags,
        };
    }

    public static VfxPrimitiveInstanceGpu CreateMuzzlePetal(
        Vector3 position,
        float radius,
        Vector4 color,
        int petalCount = 6,
        float coreRadius = 0.35f,
        Vector3? alignAxis = null,
        Vector4? secondaryColor = null,
        float softFadeMeters = 0.15f,
        float ageNorm = 0f,
        float phase = 0f,
        float alphaScale = 1f,
        VfxBlendMode blendMode = VfxBlendMode.Additive,
        VfxPrimitiveFlags flags = VfxPrimitiveFlags.AdditiveCoreBoost,
        BindlessSrv? textureSrv = null)
    {
        if (alignAxis.HasValue)
        {
            flags |= VfxPrimitiveFlags.CameraFaceAxis;
        }

        return new VfxPrimitiveInstanceGpu
        {
            Start = position,
            RadiusStart = radius,
            End = alignAxis ?? Vector3.Zero,
            RadiusEnd = radius,
            Color = color,
            SecondaryColor = secondaryColor ?? color,
            SoftFadeMeters = softFadeMeters,
            AgeNorm = ageNorm,
            Param0 = Math.Max(1, petalCount),
            Param1 = coreRadius,
            Phase = phase,
            UvScale = 1f,
            AlphaScale = alphaScale,
            TextureSrv = ResolveTextureSrv(textureSrv),
            Kind = (uint)VfxPrimitiveKind.BillboardQuad,
            BlendMode = (uint)blendMode,
            ShapeMode = (uint)VfxShapeMode.PetalStar,
            Flags = (uint)flags,
        };
    }

    public static VfxPrimitiveInstanceGpu CreateCapsuleBeam(
        Vector3 start,
        Vector3 end,
        float radius,
        Vector4 color,
        Vector4? secondaryColor = null,
        float radiusEnd = -1f,
        float softFadeMeters = 0.25f,
        float ageNorm = 0f,
        float corePower = 2.0f,
        float scrollSpeed = 0f,
        float phase = 0f,
        float uvScale = 1f,
        float alphaScale = 1f,
        VfxBlendMode blendMode = VfxBlendMode.Additive,
        VfxShapeMode shapeMode = VfxShapeMode.SolidBeam,
        VfxPrimitiveFlags flags = VfxPrimitiveFlags.AdditiveCoreBoost,
        BindlessSrv? textureSrv = null)
    {
        return new VfxPrimitiveInstanceGpu
        {
            Start = start,
            RadiusStart = radius,
            End = end,
            RadiusEnd = radiusEnd >= 0f ? radiusEnd : radius,
            Color = color,
            SecondaryColor = secondaryColor ?? color,
            SoftFadeMeters = softFadeMeters,
            AgeNorm = ageNorm,
            Param0 = corePower,
            Param1 = scrollSpeed,
            Phase = phase,
            UvScale = uvScale,
            AlphaScale = alphaScale,
            TextureSrv = ResolveTextureSrv(textureSrv),
            Kind = (uint)VfxPrimitiveKind.CapsuleBeam,
            BlendMode = (uint)blendMode,
            ShapeMode = (uint)shapeMode,
            Flags = (uint)flags,
        };
    }

    public static VfxPrimitiveInstanceGpu CreateConeShell(
        Vector3 start,
        Vector3 end,
        float radiusStart,
        float radiusEnd,
        Vector4 color,
        Vector4? secondaryColor = null,
        float softFadeMeters = 0.35f,
        float ageNorm = 0f,
        float fresnelPower = 2.0f,
        float scrollSpeed = 0f,
        float phase = 0f,
        float uvScale = 1f,
        float alphaScale = 1f,
        VfxBlendMode blendMode = VfxBlendMode.Additive,
        VfxShapeMode shapeMode = VfxShapeMode.ShellFresnel,
        VfxPrimitiveFlags flags = VfxPrimitiveFlags.DoubleSidedFresnel,
        BindlessSrv? textureSrv = null)
    {
        return new VfxPrimitiveInstanceGpu
        {
            Start = start,
            RadiusStart = radiusStart,
            End = end,
            RadiusEnd = radiusEnd,
            Color = color,
            SecondaryColor = secondaryColor ?? color,
            SoftFadeMeters = softFadeMeters,
            AgeNorm = ageNorm,
            Param0 = fresnelPower,
            Param1 = scrollSpeed,
            Phase = phase,
            UvScale = uvScale,
            AlphaScale = alphaScale,
            TextureSrv = ResolveTextureSrv(textureSrv),
            Kind = (uint)VfxPrimitiveKind.ConeShell,
            BlendMode = (uint)blendMode,
            ShapeMode = (uint)shapeMode,
            Flags = (uint)flags,
        };
    }

    public static VfxPrimitiveInstanceGpu CreateCylinderVeil(
        Vector3 start,
        Vector3 end,
        float radius,
        Vector4 color,
        Vector4? secondaryColor = null,
        float softFadeMeters = 0.35f,
        float ageNorm = 0f,
        float fresnelPower = 2.0f,
        float scrollSpeed = 0f,
        float phase = 0f,
        float uvScale = 1f,
        float alphaScale = 1f,
        VfxBlendMode blendMode = VfxBlendMode.Alpha,
        VfxShapeMode shapeMode = VfxShapeMode.ShellFresnel,
        VfxPrimitiveFlags flags = VfxPrimitiveFlags.DoubleSidedFresnel,
        BindlessSrv? textureSrv = null)
    {
        return new VfxPrimitiveInstanceGpu
        {
            Start = start,
            RadiusStart = radius,
            End = end,
            RadiusEnd = radius,
            Color = color,
            SecondaryColor = secondaryColor ?? color,
            SoftFadeMeters = softFadeMeters,
            AgeNorm = ageNorm,
            Param0 = fresnelPower,
            Param1 = scrollSpeed,
            Phase = phase,
            UvScale = uvScale,
            AlphaScale = alphaScale,
            TextureSrv = ResolveTextureSrv(textureSrv),
            Kind = (uint)VfxPrimitiveKind.CylinderVeil,
            BlendMode = (uint)blendMode,
            ShapeMode = (uint)shapeMode,
            Flags = (uint)flags,
        };
    }

    public static VfxPrimitiveInstanceGpu CreateRingDisc(
        Vector3 center,
        Vector3 normal,
        float innerRadius,
        float outerRadius,
        Vector4 color,
        Vector4? secondaryColor = null,
        float softFadeMeters = 0.25f,
        float ageNorm = 0f,
        float ringSharpness = 2.0f,
        float feather = 0.2f,
        float phase = 0f,
        float uvScale = 1f,
        float alphaScale = 1f,
        VfxBlendMode blendMode = VfxBlendMode.Additive,
        VfxShapeMode shapeMode = VfxShapeMode.Ring,
        VfxPrimitiveFlags flags = VfxPrimitiveFlags.None,
        BindlessSrv? textureSrv = null)
    {
        return new VfxPrimitiveInstanceGpu
        {
            Start = center,
            RadiusStart = innerRadius,
            End = center + normal,
            RadiusEnd = outerRadius,
            Color = color,
            SecondaryColor = secondaryColor ?? color,
            SoftFadeMeters = softFadeMeters,
            AgeNorm = ageNorm,
            Param0 = ringSharpness,
            Param1 = feather,
            Phase = phase,
            UvScale = uvScale,
            AlphaScale = alphaScale,
            TextureSrv = ResolveTextureSrv(textureSrv),
            Kind = (uint)VfxPrimitiveKind.RingDisc,
            BlendMode = (uint)blendMode,
            ShapeMode = (uint)shapeMode,
            Flags = (uint)flags,
        };
    }
}
