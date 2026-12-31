using System.Numerics;
using System.Runtime.InteropServices;

namespace Fensalir.D3D12;

/// <summary>
/// Stateful GPU particle type matching Rust to Dust <c>gpu_sparks_process.gdshader</c> verbatim.
/// </summary>
public enum GpuParticleType : uint
{
    VelocitySpark = 0,
    BuoyantEmber = 1,
    DustMote = 2,
    MuzzleStarburst = 3,
}

/// <summary>
/// 64-byte, 16-byte-aligned persistent GPU particle state.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticleStateGpu
{
    public Vector3 Position;
    public float WidthM;
    public Vector3 Velocity;
    public float Age;
    public Vector3 Color;
    public float MaxLife;
    public float Drag;
    public uint Type;
    public uint Active;
    public uint Seed;
}

/// <summary>
/// 64-byte, 16-byte-aligned spawn request uploaded to <see cref="GpuParticlePass"/>.
/// <see cref="PoolIndex"/> is populated by <see cref="GpuParticlePass"/>'s ring allocator.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticleSpawnGpu
{
    public Vector3 Position;
    public float WidthM;
    public Vector3 Velocity;
    public float MaxLife;
    public Vector3 Color;
    public float Drag;
    public uint Type;
    public uint PoolIndex;
    public uint Seed;
    public uint Pad0;

    public static GpuParticleSpawnGpu CreateSpark(
        Vector3 position,
        Vector3 velocity,
        float maxLife = 0.85f,
        float widthM = 0.024f,
        float drag = 1.6f,
        Vector3? color = null,
        uint seed = 1u)
    {
        return new GpuParticleSpawnGpu
        {
            Position = position,
            WidthM = widthM,
            Velocity = velocity,
            MaxLife = maxLife,
            Color = color ?? new Vector3(5.5f, 3.0f, 0.8f),
            Drag = drag,
            Type = (uint)GpuParticleType.VelocitySpark,
            Seed = seed,
        };
    }

    public static GpuParticleSpawnGpu CreateEmber(
        Vector3 position,
        Vector3 velocity,
        float maxLife = 1.4f,
        float widthM = 0.028f,
        float drag = 2.0f,
        Vector3? color = null,
        uint seed = 1u)
    {
        return new GpuParticleSpawnGpu
        {
            Position = position,
            WidthM = widthM,
            Velocity = velocity,
            MaxLife = maxLife,
            Color = color ?? new Vector3(4.8f, 1.9f, 0.35f),
            Drag = drag,
            Type = (uint)GpuParticleType.BuoyantEmber,
            Seed = seed,
        };
    }

    public static GpuParticleSpawnGpu CreateDustMote(
        Vector3 position,
        Vector3 velocity,
        float maxLife = 1.2f,
        float widthM = 0.04f,
        float drag = 3.5f,
        Vector3? color = null,
        uint seed = 1u)
    {
        return new GpuParticleSpawnGpu
        {
            Position = position,
            WidthM = widthM,
            Velocity = velocity,
            MaxLife = maxLife,
            Color = color ?? new Vector3(0.55f, 0.45f, 0.35f),
            Drag = drag,
            Type = (uint)GpuParticleType.DustMote,
            Seed = seed,
        };
    }

    public static GpuParticleSpawnGpu CreateStarburst(
        Vector3 position,
        float maxLife = 0.25f,
        float widthM = 0.45f,
        Vector3? color = null,
        uint seed = 1u)
    {
        return new GpuParticleSpawnGpu
        {
            Position = position,
            WidthM = widthM,
            Velocity = Vector3.Zero,
            MaxLife = maxLife,
            Color = color ?? new Vector3(6.5f, 4.4f, 1.9f),
            Drag = 0f,
            Type = (uint)GpuParticleType.MuzzleStarburst,
            Seed = seed,
        };
    }
}

/// <summary>
/// 16-byte D3D12 indirect draw arguments matching <c>D3D12_DRAW_ARGUMENTS</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticleIndirectArgs
{
    public uint VertexCountPerInstance;
    public uint InstanceCount;
    public uint StartVertexLocation;
    public uint StartInstanceLocation;
}

/// <summary>
/// 32-byte, 16-byte-aligned step parameter block for <c>GpuParticleStep.cs.hlsl</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticleStepParamsGpu
{
    public float DeltaTime;
    public float TimeSeconds;
    public float GroundY;
    public float Restitution;
    public uint SpawnCount;
    public uint MaxParticles;
    public uint Pad0;
    public uint Pad1;
}
