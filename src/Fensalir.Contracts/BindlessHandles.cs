namespace Fensalir.Contracts;

/// <summary>
/// Typed index into the single shader-visible CBV_SRV_UAV descriptor heap (SM 6.6 ResourceDescriptorHeap).
/// Default-initialized values are invalid by construction (<see cref="IsValid"/> is <c>false</c>).
/// </summary>
public readonly record struct BindlessSrv
{
    public const uint InvalidIndex = uint.MaxValue;
    private readonly uint rawIndexPlusOne;

    public BindlessSrv(uint index)
    {
        rawIndexPlusOne = unchecked(index + 1u);
    }

    public static BindlessSrv Invalid => default;

    public uint Index => unchecked(rawIndexPlusOne - 1u);

    public bool IsValid => rawIndexPlusOne != 0u;

    public void Deconstruct(out uint index) => index = Index;

    public override string ToString() => IsValid ? $"BindlessSrv({Index})" : "BindlessSrv(Invalid)";
}

/// <summary>
/// Typed index into the single shader-visible CBV_SRV_UAV descriptor heap for unordered access (SM 6.6 ResourceDescriptorHeap).
/// Default-initialized values are invalid by construction (<see cref="IsValid"/> is <c>false</c>).
/// </summary>
public readonly record struct BindlessUav
{
    public const uint InvalidIndex = uint.MaxValue;
    private readonly uint rawIndexPlusOne;

    public BindlessUav(uint index)
    {
        rawIndexPlusOne = unchecked(index + 1u);
    }

    public static BindlessUav Invalid => default;

    public uint Index => unchecked(rawIndexPlusOne - 1u);

    public bool IsValid => rawIndexPlusOne != 0u;

    public void Deconstruct(out uint index) => index = Index;

    public override string ToString() => IsValid ? $"BindlessUav({Index})" : "BindlessUav(Invalid)";
}

/// <summary>
/// Typed index into the single shader-visible Sampler descriptor heap (SM 6.6 SamplerDescriptorHeap).
/// Default-initialized values are invalid by construction (<see cref="IsValid"/> is <c>false</c>).
/// </summary>
public readonly record struct BindlessSampler
{
    public const uint InvalidIndex = uint.MaxValue;
    private readonly uint rawIndexPlusOne;

    public BindlessSampler(uint index)
    {
        rawIndexPlusOne = unchecked(index + 1u);
    }

    public static BindlessSampler Invalid => default;

    public uint Index => unchecked(rawIndexPlusOne - 1u);

    public bool IsValid => rawIndexPlusOne != 0u;

    public void Deconstruct(out uint index) => index = Index;

    public override string ToString() => IsValid ? $"BindlessSampler({Index})" : "BindlessSampler(Invalid)";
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
