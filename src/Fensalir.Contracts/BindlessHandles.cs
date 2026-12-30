namespace Fensalir.Contracts;

/// <summary>
/// Typed index into the single shader-visible CBV_SRV_UAV descriptor heap (SM 6.6 ResourceDescriptorHeap).
/// </summary>
public readonly record struct BindlessSrv(uint Index)
{
    public const uint InvalidIndex = uint.MaxValue;
    public static BindlessSrv Invalid => new(InvalidIndex);
    public bool IsValid => Index != InvalidIndex;
}

/// <summary>
/// Typed index into the single shader-visible CBV_SRV_UAV descriptor heap for unordered access (SM 6.6 ResourceDescriptorHeap).
/// </summary>
public readonly record struct BindlessUav(uint Index)
{
    public const uint InvalidIndex = uint.MaxValue;
    public static BindlessUav Invalid => new(InvalidIndex);
    public bool IsValid => Index != InvalidIndex;
}

/// <summary>
/// Typed index into the single shader-visible Sampler descriptor heap (SM 6.6 SamplerDescriptorHeap).
/// </summary>
public readonly record struct BindlessSampler(uint Index)
{
    public const uint InvalidIndex = uint.MaxValue;
    public static BindlessSampler Invalid => new(InvalidIndex);
    public bool IsValid => Index != InvalidIndex;
}

/// <summary>
/// Monotonic fence token returned by the async compute queue.
/// Pass to the direct queue to enforce GPU-side ordering without stalling the CPU.
/// </summary>
public readonly record struct ComputeToken(ulong FenceValue)
{
    public static ComputeToken None => new(0);
    public bool IsValid => FenceValue != 0;
}
