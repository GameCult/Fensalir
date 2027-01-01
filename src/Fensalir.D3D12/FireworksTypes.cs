using System.Numerics;
using System.Runtime.InteropServices;

namespace Fensalir.D3D12;

/// <summary>
/// Pyrotechnic particle subtypes matching Rust to Dust <c>fireworks_compute.glsl</c>
/// and <c>fireworks_draw.gdshader</c> verbatim.
/// </summary>
public enum FireworksSubtype : uint
{
    PrimaryStar = 0,
    TrailGlitter = 1,
    MortarComet = 2,
    StrobeStar = 3,
    DragonEggCrackle = 4,
    GroundMine = 5,
    BurstFlashHalo = 6,
}

/// <summary>
/// 64-byte, 16-byte-aligned GPU fireworks particle record shared by emit upload staging
/// and persistent GPU simulation state.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FireworksParticleGpu
{
    public Vector3 Position;
    public float Age;
    public Vector3 Velocity;
    public float MaxLife;
    public Vector3 Color;
    public float InitTemp;
    public float BaseSizeM;
    public float Drag;
    public uint Subtype;
    public uint PackedSeeds;

    private static float SanitizeFinite(float value, float fallback) =>
        float.IsFinite(value) ? value : fallback;

    /// <summary>
    /// Packs normalized <paramref name="seed01"/> (low 16 bits) and <paramref name="sizeRand"/>
    /// (high 16 bits) into a single 32-bit word with 16-bit precision per channel.
    /// Non-finite inputs fall back to <c>0.5f</c>.
    /// </summary>
    public static uint PackSeeds(float seed01, float sizeRand)
    {
        var safeSeed = SanitizeFinite(seed01, 0.5f);
        var safeSize = SanitizeFinite(sizeRand, 0.5f);
        var lo = (uint)Math.Clamp((int)MathF.Round(Math.Clamp(safeSeed, 0f, 1f) * 65535f), 0, 65535);
        var hi = (uint)Math.Clamp((int)MathF.Round(Math.Clamp(safeSize, 0f, 1f) * 65535f), 0, 65535);
        return lo | (hi << 16);
    }

    public float UnpackSeed01() => (PackedSeeds & 0xFFFFu) / 65535f;

    public float UnpackSizeRand() => ((PackedSeeds >> 16) & 0xFFFFu) / 65535f;

    private static FireworksParticleGpu CreateCommon(
        FireworksSubtype subtype,
        Vector3 position,
        Vector3 velocity,
        Vector3 color,
        float baseSizeM,
        float maxLifeSec,
        float drag,
        float initTemp,
        float seed01,
        float sizeRand)
    {
        var safePos = new Vector3(
            SanitizeFinite(position.X, 0f),
            SanitizeFinite(position.Y, 0f),
            SanitizeFinite(position.Z, 0f));
        var safeVel = new Vector3(
            SanitizeFinite(velocity.X, 0f),
            SanitizeFinite(velocity.Y, 0f),
            SanitizeFinite(velocity.Z, 0f));
        var safeColor = new Vector3(
            SanitizeFinite(color.X, 0f),
            SanitizeFinite(color.Y, 0f),
            SanitizeFinite(color.Z, 0f));

        return new FireworksParticleGpu
        {
            Position = safePos,
            Age = 0f,
            Velocity = safeVel,
            MaxLife = MathF.Max(0.04f, SanitizeFinite(maxLifeSec, 0.04f)),
            Color = safeColor,
            InitTemp = Math.Clamp(SanitizeFinite(initTemp, 1.0f), 0.05f, 1.0f),
            BaseSizeM = MathF.Max(0.05f, SanitizeFinite(baseSizeM, 0.05f)),
            Drag = Math.Clamp(SanitizeFinite(drag, 0f), 0f, 9.5f),
            Subtype = (uint)subtype,
            PackedSeeds = PackSeeds(seed01, sizeRand),
        };
    }

    public static FireworksParticleGpu CreatePrimaryStar(
        Vector3 position,
        Vector3 velocity,
        Vector3? color = null,
        float baseSizeM = 1.45f,
        float maxLifeSec = 2.8f,
        float drag = 1.4f,
        float initTemp = 1.0f,
        float seed01 = 0.5f,
        float sizeRand = 0.5f)
        => CreateCommon(
            FireworksSubtype.PrimaryStar,
            position,
            velocity,
            color ?? new Vector3(1.0f, 0.25f, 0.15f),
            baseSizeM,
            maxLifeSec,
            drag,
            initTemp,
            seed01,
            sizeRand);

    public static FireworksParticleGpu CreateTrailGlitter(
        Vector3 position,
        Vector3 velocity,
        Vector3? color = null,
        float baseSizeM = 0.90f,
        float maxLifeSec = 1.6f,
        float drag = 1.65f,
        float initTemp = 0.95f,
        float seed01 = 0.5f,
        float sizeRand = 0.5f)
        => CreateCommon(
            FireworksSubtype.TrailGlitter,
            position,
            velocity,
            color ?? new Vector3(1.0f, 0.78f, 0.34f),
            baseSizeM,
            maxLifeSec,
            drag,
            initTemp,
            seed01,
            sizeRand);

    public static FireworksParticleGpu CreateMortarComet(
        Vector3 position,
        Vector3 velocity,
        Vector3? color = null,
        float baseSizeM = 1.65f,
        float maxLifeSec = 0.85f,
        float drag = 0.85f,
        float initTemp = 1.0f,
        float seed01 = 0.5f,
        float sizeRand = 0.5f)
        => CreateCommon(
            FireworksSubtype.MortarComet,
            position,
            velocity,
            color ?? new Vector3(1.0f, 0.92f, 0.68f),
            baseSizeM,
            maxLifeSec,
            drag,
            initTemp,
            seed01,
            sizeRand);

    public static FireworksParticleGpu CreateStrobeStar(
        Vector3 position,
        Vector3 velocity,
        Vector3? color = null,
        float baseSizeM = 1.50f,
        float maxLifeSec = 3.0f,
        float drag = 1.65f,
        float initTemp = 1.0f,
        float seed01 = 0.5f,
        float sizeRand = 0.5f)
        => CreateCommon(
            FireworksSubtype.StrobeStar,
            position,
            velocity,
            color ?? new Vector3(0.95f, 0.98f, 1.0f),
            baseSizeM,
            maxLifeSec,
            drag,
            initTemp,
            seed01,
            sizeRand);

    public static FireworksParticleGpu CreateDragonEgg(
        Vector3 position,
        Vector3 velocity,
        Vector3? color = null,
        float baseSizeM = 1.44f,
        float maxLifeSec = 2.4f,
        float drag = 1.6f,
        float initTemp = 1.0f,
        float seed01 = 0.5f,
        float sizeRand = 0.5f)
        => CreateCommon(
            FireworksSubtype.DragonEggCrackle,
            position,
            velocity,
            color ?? new Vector3(1.0f, 0.82f, 0.35f),
            baseSizeM,
            maxLifeSec,
            drag,
            initTemp,
            seed01,
            sizeRand);

    public static FireworksParticleGpu CreateGroundMine(
        Vector3 position,
        Vector3 velocity,
        Vector3? color = null,
        float baseSizeM = 1.55f,
        float maxLifeSec = 1.9f,
        float drag = 1.3f,
        float initTemp = 1.0f,
        float seed01 = 0.5f,
        float sizeRand = 0.5f)
        => CreateCommon(
            FireworksSubtype.GroundMine,
            position,
            velocity,
            color ?? new Vector3(0.25f, 0.92f, 1.0f),
            baseSizeM,
            maxLifeSec,
            drag,
            initTemp,
            seed01,
            sizeRand);

    public static FireworksParticleGpu CreateBurstFlashHalo(
        Vector3 position,
        Vector3? color = null,
        float radiusM = 28.0f,
        float maxLifeSec = 0.14f,
        float initTemp = 1.0f,
        float seed01 = 0.5f,
        float sizeRand = 0.5f)
        => CreateCommon(
            FireworksSubtype.BurstFlashHalo,
            position,
            Vector3.UnitY,
            color ?? new Vector3(1.0f, 0.72f, 0.45f),
            radiusM,
            maxLifeSec,
            drag: 0f,
            initTemp,
            seed01,
            sizeRand);
}

/// <summary>
/// 48-byte, 16-byte-aligned step parameter block for <c>FireworksStep.cs.hlsl</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FireworksStepParamsGpu
{
    public float DeltaTime;
    public float SimTime;
    public float WindX;
    public float WindZ;
    public uint EmitCount;
    public uint RingCursor;
    public uint Capacity;
    public uint ActiveCount;
    public uint ClearCount;
    public uint Pad0;
    public uint Pad1;
    public uint Pad2;
}
