using System.Numerics;
using System.Runtime.InteropServices;

namespace Fensalir.D3D12;

/// <summary>
/// Stateless environmental particle mode for <see cref="AmbientParticlePass"/>.
/// </summary>
public enum AmbientParticleMode : uint
{
    Stardust = 0,
    Rain = 1,
    Snow = 2,
    Ash = 3,
    Dust = 4,
}

/// <summary>
/// 48-byte, 16-byte-aligned GPU particle record emitted by <c>AmbientParticle.cs.hlsl</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct AmbientParticleGpu
{
    public Vector3 Position;
    public float Size;
    public Vector3 Velocity;
    public float Alpha;
    public Vector3 Color;
    public float Seed;
}

/// <summary>
/// 112-byte, 16-byte-aligned parameter block for <see cref="AmbientParticlePass"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct AmbientParticleParamsGpu
{
    public Vector3 CameraPos;
    public float Spacing;

    public Vector3 WindVelocity;
    public float TimeSeconds;

    public Vector3 Tint;
    public float Intensity;

    /// <summary>x = minX, y = minZ, z = worldExtent, w = invWorldExtent.</summary>
    public Vector4 RoofBounds;

    public float FloorHeight;
    public float CeilingHeight;
    public float MinSize;
    public float MaxSize;

    public float Period;
    public float Phase;
    public float MaxDistance;
    public float HeightExponent;

    public uint Span;
    public uint Layers;
    public uint Mode;
    public uint MaxParticles;

    public static AmbientParticleParamsGpu CreateRain(
        Vector3 cameraPos,
        float timeSeconds,
        float intensity = 0.90f,
        uint span = 64,
        uint layers = 4,
        float spacing = 0.55f,
        Vector3? windVelocity = null,
        Vector4? roofBounds = null)
    {
        return new AmbientParticleParamsGpu
        {
            CameraPos = cameraPos,
            Spacing = spacing,
            WindVelocity = windVelocity ?? new Vector3(1.8f, 0f, 0.4f),
            TimeSeconds = timeSeconds,
            Tint = new Vector3(0.78f, 0.85f, 0.94f),
            Intensity = intensity,
            RoofBounds = roofBounds ?? new Vector4(-36f, -36f, 72f, 1f / 72f),
            FloorHeight = -2.0f,
            CeilingHeight = 20.0f,
            MinSize = 0.018f,
            MaxSize = 0.032f,
            Period = 1.0f,
            Phase = 0.0f,
            MaxDistance = 42.0f,
            HeightExponent = 1.0f,
            Span = span,
            Layers = layers,
            Mode = (uint)AmbientParticleMode.Rain,
            MaxParticles = AmbientParticlePass.DefaultMaxParticles,
        };
    }

    public static AmbientParticleParamsGpu CreateStardust(
        Vector3 cameraPos,
        float timeSeconds,
        float intensity = 0.85f,
        uint span = 64,
        uint layers = 2,
        float spacing = 0.9f)
    {
        return new AmbientParticleParamsGpu
        {
            CameraPos = cameraPos,
            Spacing = spacing,
            WindVelocity = new Vector3(0.3f, 0.1f, 0.2f),
            TimeSeconds = timeSeconds,
            Tint = new Vector3(0.75f, 0.88f, 1.35f),
            Intensity = intensity,
            RoofBounds = Vector4.Zero,
            FloorHeight = 0.0f,
            CeilingHeight = 16.0f,
            MinSize = 0.03f,
            MaxSize = 0.08f,
            Period = 3.5f,
            Phase = (timeSeconds * 0.18f) % 1.0f,
            MaxDistance = 48.0f,
            HeightExponent = 1.2f,
            Span = span,
            Layers = layers,
            Mode = (uint)AmbientParticleMode.Stardust,
            MaxParticles = AmbientParticlePass.DefaultMaxParticles,
        };
    }

    public static AmbientParticleParamsGpu CreateSnow(
        Vector3 cameraPos,
        float timeSeconds,
        float intensity = 0.85f,
        uint span = 64,
        uint layers = 4,
        float spacing = 0.65f,
        Vector3? windVelocity = null)
    {
        return new AmbientParticleParamsGpu
        {
            CameraPos = cameraPos,
            Spacing = spacing,
            WindVelocity = windVelocity ?? new Vector3(1.2f, 0f, 0.4f),
            TimeSeconds = timeSeconds,
            Tint = new Vector3(0.92f, 0.95f, 1.0f),
            Intensity = intensity,
            RoofBounds = new Vector4(-36f, -36f, 72f, 1f / 72f),
            FloorHeight = -2.0f,
            CeilingHeight = 20.0f,
            MinSize = 0.032f,
            MaxSize = 0.056f,
            Period = 1.0f,
            Phase = 0.0f,
            MaxDistance = 42.0f,
            HeightExponent = 1.0f,
            Span = span,
            Layers = layers,
            Mode = (uint)AmbientParticleMode.Snow,
            MaxParticles = AmbientParticlePass.DefaultMaxParticles,
        };
    }
}
