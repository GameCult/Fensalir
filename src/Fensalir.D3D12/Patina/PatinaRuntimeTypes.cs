using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12.Patina;

[StructLayout(LayoutKind.Sequential)]
public struct PatinaCtxGpu
{
    public uint SizeX;
    public uint SizeY;
    public uint Seed;
    public uint Wrap;
    public float TexelDensity;
    public uint HasCoverage;
    public uint HasIslandId;
    public uint Pad0;
}

public enum PatinaNormalEncoding
{
    Encoded01 = 0,
    SignedUnit = 1,
}

public readonly record struct PatinaMeshMapInputs(
    BindlessSrv? AoSrv = null,
    BindlessSrv? CurvatureSrv = null,
    BindlessSrv? ObjectNormalSrv = null,
    BindlessSrv? PositionSrv = null,
    BindlessSrv? ThicknessSrv = null,
    PatinaNormalEncoding ObjectNormalEncoding = PatinaNormalEncoding.Encoded01)
{
    public static PatinaMeshMapInputs None => default;

    public static uint ResolveSrv(BindlessSrv? srv) =>
        srv is { IsValid: true } s ? s.Index : BindlessSrv.InvalidIndex;
}

public readonly record struct PatinaWeatheringParams
{
    public PatinaWeatheringParams(
        float Scorch = 0.0f,
        float Rust = 0.0f,
        float Wetness = 0.0f,
        float Snow = 0.0f,
        uint Seed = 0u)
    {
        this.Scorch = ValidateChannel(Scorch, nameof(Scorch));
        this.Rust = ValidateChannel(Rust, nameof(Rust));
        this.Wetness = ValidateChannel(Wetness, nameof(Wetness));
        this.Snow = ValidateChannel(Snow, nameof(Snow));
        this.Seed = Seed;
    }

    public float Scorch { get; init; }
    public float Rust { get; init; }
    public float Wetness { get; init; }
    public float Snow { get; init; }
    public uint Seed { get; init; }

    public static PatinaWeatheringParams None => default;

    public bool IsActive => Scorch > 0.0f || Rust > 0.0f || Wetness > 0.0f || Snow > 0.0f;

    public PatinaWeatheringParams Validated() =>
        new(Scorch, Rust, Wetness, Snow, Seed);

    private static float ValidateChannel(float value, string paramName)
    {
        if (!float.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"Weathering parameter '{paramName}' must be finite.");
        }

        return Math.Clamp(value, 0.0f, 1.0f);
    }
}

public sealed class PatinaOverrides
{
    private readonly Dictionary<string, float> scalarOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Vector3> colorOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, uint> seedOverrides = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, float> ScalarOverrides => scalarOverrides;
    public IReadOnlyDictionary<string, Vector3> ColorOverrides => colorOverrides;
    public IReadOnlyDictionary<string, uint> SeedOverrides => seedOverrides;
    public PatinaWeatheringParams Weathering { get; private set; } = PatinaWeatheringParams.None;
    public uint? Seed { get; private set; }

    public PatinaOverrides Set(string paramName, float value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paramName);
        if (!float.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, $"Override '{paramName}' must be finite.");
        }

        colorOverrides.Remove(paramName);
        seedOverrides.Remove(paramName);
        scalarOverrides[paramName] = value;
        return this;
    }

    public PatinaOverrides Set(string paramName, Vector3 color)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paramName);
        if (!float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z))
        {
            throw new ArgumentOutOfRangeException(nameof(color), color, $"Color override '{paramName}' components must be finite.");
        }

        scalarOverrides.Remove(paramName);
        seedOverrides.Remove(paramName);
        colorOverrides[paramName] = color;
        return this;
    }

    public PatinaOverrides SetWeathering(PatinaWeatheringParams weathering)
    {
        Weathering = weathering.Validated();
        return this;
    }

    public PatinaOverrides SetSeed(uint? seed)
    {
        Seed = seed;
        return this;
    }

    public PatinaOverrides SetSeed(string paramName, uint seed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paramName);
        scalarOverrides.Remove(paramName);
        colorOverrides.Remove(paramName);
        seedOverrides[paramName] = seed;
        return this;
    }
}

public readonly record struct PatinaEvalStats(
    int TotalSteps,
    int ExecutedSteps,
    int SkippedCachedSteps,
    int FoldedConstants);

public sealed class PatinaMaterialOutputs : IDisposable
{
    private readonly BindlessHeap bindless;
    private readonly PatinaOutputChannel albedo;
    private readonly PatinaOutputChannel normal;
    private readonly PatinaOutputChannel metallicRoughness;
    private readonly PatinaOutputChannel occlusion;
    private readonly PatinaOutputChannel height;
    private bool disposed;

    internal PatinaMaterialOutputs(ID3D12Device device, BindlessHeap bindless, int resolution)
    {
        ArgumentNullException.ThrowIfNull(device);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (!PatinaGraphPlanner.IsValidResolution(resolution))
        {
            throw new ArgumentOutOfRangeException(
                nameof(resolution),
                resolution,
                $"Resolution must be a power of two in [{PatinaGraphPlanner.MinResolution}, {PatinaGraphPlanner.MaxResolution}].");
        }

        Resolution = resolution;
        var res = (uint)resolution;
        MipCount = PatinaMipGenerator.ComputeMipCount(res, res);

        try
        {
            // Critical D3D12 rule: R8G8B8A8_UNorm_SRgb cannot have UAVs; use Typeless + UNorm UAVs + UNorm_SRgb SRVs.
            albedo = PatinaOutputChannel.Create(
                device, bindless, res, MipCount,
                Format.R8G8B8A8_Typeless, Format.R8G8B8A8_UNorm_SRgb, Format.R8G8B8A8_UNorm,
                "Fensalir.Patina.Albedo");
            normal = PatinaOutputChannel.Create(
                device, bindless, res, MipCount,
                Format.R8G8B8A8_UNorm, Format.R8G8B8A8_UNorm, Format.R8G8B8A8_UNorm,
                "Fensalir.Patina.Normal");
            metallicRoughness = PatinaOutputChannel.Create(
                device, bindless, res, MipCount,
                Format.R8G8B8A8_UNorm, Format.R8G8B8A8_UNorm, Format.R8G8B8A8_UNorm,
                "Fensalir.Patina.MetallicRoughness");
            occlusion = PatinaOutputChannel.Create(
                device, bindless, res, MipCount,
                Format.R8_UNorm, Format.R8_UNorm, Format.R8_UNorm,
                "Fensalir.Patina.Occlusion");
            height = PatinaOutputChannel.Create(
                device, bindless, res, MipCount,
                Format.R16_UNorm, Format.R16_UNorm, Format.R16_UNorm,
                "Fensalir.Patina.Height");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public BindlessSrv AlbedoSrv => albedo.FullSrv;
    public BindlessSrv NormalSrv => normal.FullSrv;
    public BindlessSrv MetallicRoughnessSrv => metallicRoughness.FullSrv;
    public BindlessSrv OcclusionSrv => occlusion.FullSrv;
    public BindlessSrv HeightSrv => height.FullSrv;

    public int Resolution { get; }
    public uint MipCount { get; }
    public ulong Version { get; internal set; }
    public bool IsDisposed => disposed;

    internal PatinaOutputChannel AlbedoChannel => albedo;
    internal PatinaOutputChannel NormalChannel => normal;
    internal PatinaOutputChannel MetallicRoughnessChannel => metallicRoughness;
    internal PatinaOutputChannel OcclusionChannel => occlusion;
    internal PatinaOutputChannel HeightChannel => height;

    public PbrMaterialGpu ToPbrMaterialGpu(
        Vector4? baseColorFactor = null,
        float normalScale = 1.0f,
        float metallicFactor = 1.0f,
        float roughnessFactor = 1.0f) =>
        new()
        {
            BaseColorFactor = baseColorFactor ?? Vector4.One,
            EmissiveFactorAndMetallic = new Vector4(0.0f, 0.0f, 0.0f, metallicFactor),
            RoughnessFactor = roughnessFactor,
            NormalScale = normalScale,
            BaseColorSrv = AlbedoSrv.Index,
            MetallicRoughnessSrv = MetallicRoughnessSrv.Index,
            NormalSrv = NormalSrv.Index,
            EmissiveSrv = BindlessSrv.InvalidIndex,
            DoubleSided = 0u,
            AlphaMode = 0u,
            AlphaCutoff = 0.5f,
            MaterialFlags = 0u,
            SheenColorRoughnessPacked = 0u,
            ClothWrapSubsurface = 0.0f,
        };

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        height?.Dispose(bindless);
        occlusion?.Dispose(bindless);
        metallicRoughness?.Dispose(bindless);
        normal?.Dispose(bindless);
        albedo?.Dispose(bindless);
    }
}

internal sealed class PatinaOutputChannel
{
    public required D3D12TrackedResource Resource { get; init; }
    public required BindlessSrv FullSrv { get; init; }
    public required BindlessSrv[] PerMipSrvs { get; init; }
    public required BindlessUav[] PerMipUavs { get; init; }

    public static PatinaOutputChannel Create(
        ID3D12Device device,
        BindlessHeap bindless,
        uint size,
        uint mipCount,
        Format resourceFormat,
        Format srvFormat,
        Format uavFormat,
        string name)
    {
        var desc = ResourceDescription.Texture2D(
            resourceFormat,
            size,
            size,
            1,
            (ushort)mipCount,
            1,
            0,
            ResourceFlags.AllowUnorderedAccess);
        var res = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.Common, null);
        var tracked = new D3D12TrackedResource(res, ResourceStates.Common, name);
        var fullSrv = BindlessSrv.Invalid;
        var perMipSrvs = new BindlessSrv[mipCount];
        var perMipUavs = new BindlessUav[mipCount];
        Array.Fill(perMipSrvs, BindlessSrv.Invalid);
        Array.Fill(perMipUavs, BindlessUav.Invalid);

        try
        {
            fullSrv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
            {
                Format = srvFormat,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = mipCount },
            });

            for (uint m = 0; m < mipCount; m++)
            {
                perMipSrvs[m] = bindless.AllocateSrv(res, new ShaderResourceViewDescription
                {
                    Format = srvFormat,
                    ViewDimension = ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView { MostDetailedMip = m, MipLevels = 1 },
                });

                perMipUavs[m] = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
                {
                    Format = uavFormat,
                    ViewDimension = UnorderedAccessViewDimension.Texture2D,
                    Texture2D = new Texture2DUnorderedAccessView { MipSlice = m },
                });
            }

            return new PatinaOutputChannel
            {
                Resource = tracked,
                FullSrv = fullSrv,
                PerMipSrvs = perMipSrvs,
                PerMipUavs = perMipUavs,
            };
        }
        catch
        {
            bindless.Free(fullSrv);
            foreach (var s in perMipSrvs) bindless.Free(s);
            foreach (var u in perMipUavs) bindless.Free(u);
            tracked.Dispose();
            throw;
        }
    }

    public void Dispose(BindlessHeap bindless)
    {
        bindless.Retire(FullSrv);
        foreach (var s in PerMipSrvs) bindless.Retire(s);
        foreach (var u in PerMipUavs) bindless.Retire(u);
        bindless.RetireResource(Resource);
    }
}

public sealed class PatinaMaterialInstance : IDisposable
{
    internal const int MaxLargeTableCacheEntries = 64;

    private readonly BindlessHeap bindless;
    internal readonly Dictionary<PatinaNodeRef, CachedSlot> CachedOutputs = new();
    internal readonly Dictionary<string, CachedLargeTable> LargeTableCache = new(StringComparer.Ordinal);
    internal readonly LinkedList<string> LargeTableCacheLru = new();
    internal readonly Dictionary<string, LinkedListNode<string>> LargeTableCacheNodes = new(StringComparer.Ordinal);
    private bool disposed;

    internal sealed class CachedSlot
    {
        public required D3D12TrackedResource Resource { get; init; }
        public required BindlessSrv Srv { get; init; }
        public required BindlessUav Uav { get; init; }
        public required Format Format { get; init; }
        public string? NodeKey { get; set; }
    }

    internal sealed class CachedLargeTable
    {
        public required ID3D12Resource Resource { get; init; }
        public required BindlessSrv Srv { get; init; }
        public required long ByteSize { get; init; }
    }

    internal PatinaMaterialInstance(
        ID3D12Device device,
        BindlessHeap bindless,
        PatinaGraph graph,
        int resolution,
        PatinaNormalConvention normalConvention,
        PatinaMeshMapInputs defaultMeshMaps,
        bool enableDirtySubgraphCache)
    {
        this.bindless = bindless;
        Graph = graph;
        Resolution = resolution;
        NormalConvention = normalConvention;
        DefaultMeshMaps = defaultMeshMaps;
        EnableDirtySubgraphCache = enableDirtySubgraphCache;
        Outputs = new PatinaMaterialOutputs(device, bindless, resolution);
    }

    public PatinaGraph Graph { get; }
    public int Resolution { get; }
    public PatinaNormalConvention NormalConvention { get; }
    public PatinaMeshMapInputs DefaultMeshMaps { get; }
    public bool EnableDirtySubgraphCache { get; }
    public PatinaMaterialOutputs Outputs { get; }
    public bool IsDisposed => disposed;

    internal PatinaPlan? LastPlan { get; set; }
    internal uint? LastEffectiveSeed { get; set; }

    internal void TouchLargeTableKey(string key)
    {
        if (LargeTableCacheNodes.TryGetValue(key, out var node))
        {
            if (node != LargeTableCacheLru.Last)
            {
                LargeTableCacheLru.Remove(node);
                LargeTableCacheLru.AddLast(node);
            }
            return;
        }

        var added = LargeTableCacheLru.AddLast(key);
        LargeTableCacheNodes[key] = added;
    }

    internal void EvictLargeTableOverflow(BindlessHeap heap)
    {
        while (LargeTableCache.Count >= MaxLargeTableCacheEntries && LargeTableCacheLru.First is { } oldest)
        {
            var oldKey = oldest.Value;
            LargeTableCacheLru.RemoveFirst();
            LargeTableCacheNodes.Remove(oldKey);
            if (LargeTableCache.Remove(oldKey, out var evicted))
            {
                heap.Retire(evicted.Srv);
                heap.RetireResource(evicted.Resource);
            }
        }
    }

    public void InvalidateCache()
    {
        LastPlan = null;
        LastEffectiveSeed = null;
        foreach (var slot in CachedOutputs.Values)
        {
            slot.NodeKey = null;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (var slot in CachedOutputs.Values)
        {
            bindless.Retire(slot.Srv);
            bindless.Retire(slot.Uav);
            bindless.RetireResource(slot.Resource);
        }
        CachedOutputs.Clear();
        foreach (var table in LargeTableCache.Values)
        {
            bindless.Retire(table.Srv);
            bindless.RetireResource(table.Resource);
        }
        LargeTableCache.Clear();
        LargeTableCacheLru.Clear();
        LargeTableCacheNodes.Clear();
        Outputs.Dispose();
    }
}

public static class PatinaAoTable
{
    public const int Directions = 8;
    public const float GrowthFactor = 1.15f;

    public static float[] BuildSteps(float radiusTexels)
    {
        if (!float.IsFinite(radiusTexels))
        {
            throw new ArgumentOutOfRangeException(nameof(radiusTexels), radiusTexels, "AO radius must be finite.");
        }

        var clamped = MathF.Max(radiusTexels, 1e-3f);
        var steps = new List<float>();
        var t = 1.0f;
        while (t < clamped)
        {
            steps.Add(t);
            t = MathF.Max(t + 1.0f, t * GrowthFactor);
        }
        steps.Add(clamped);
        return steps.ToArray();
    }

    public static Vector4[] BuildHorizonTable(float radiusTexels, float aspect = 1.0f)
    {
        if (!float.IsFinite(aspect) || aspect <= 0.0f)
        {
            throw new ArgumentOutOfRangeException(nameof(aspect), aspect, "AO aspect must be finite and > 0.");
        }

        var steps = BuildSteps(radiusTexels);
        var table = new Vector4[Directions * steps.Length];
        var idx = 0;
        for (var d = 0; d < Directions; d++)
        {
            var angle = 2.0f * MathF.PI * d / Directions;
            var c = MathF.Cos(angle);
            var s = MathF.Sin(angle);
            foreach (var dist in steps)
            {
                table[idx++] = new Vector4(c * dist, s * dist / aspect, dist, 0.0f);
            }
        }
        return table;
    }
}

internal static class PatinaBlurMath
{
    public const float DecimateAboveTexels = 8.0f;
    public const int MinLowSize = 8;

    public static (int Factor, float SigmaLow) PlanBlur(float sigmaTexels, int size)
    {
        if (sigmaTexels <= DecimateAboveTexels)
        {
            return (1, sigmaTexels);
        }

        var f = 1 << (int)MathF.Ceiling(MathF.Log2(sigmaTexels / DecimateAboveTexels));
        while (f > 1 && size / f < MinLowSize)
        {
            f >>= 1;
        }

        if (f <= 1)
        {
            return (1, sigmaTexels);
        }

        var variance = sigmaTexels * sigmaTexels - (f * f - 1.0f) / 12.0f - (f * f) / 6.0f;
        return (f, MathF.Sqrt(MathF.Max(variance, 0.0f)) / f);
    }

    public static float[] GaussianWeights(float sigmaTexels)
    {
        if (sigmaTexels < 1e-3f)
        {
            return [1.0f];
        }

        var r = Math.Max(1, (int)MathF.Ceiling(3.0f * sigmaTexels));
        var len = 2 * r + 1;
        var w = new double[len];
        double sum = 0.0;
        for (var i = 0; i < len; i++)
        {
            var k = i - r;
            var v = Math.Exp(-0.5 * (k / (double)sigmaTexels) * (k / (double)sigmaTexels));
            w[i] = v;
            sum += v;
        }

        var result = new float[len];
        for (var i = 0; i < len; i++)
        {
            result[i] = (float)(w[i] / sum);
        }
        return result;
    }
}

internal static class PatinaWeatherMath
{
    public static int RunCells(float widthTexels, int width) =>
        Math.Clamp((int)MathF.Round(0.7f * width / MathF.Max(widthTexels, 1.0f)), 4, 256);

    public static int[] FallSteps(float lengthTexels)
    {
        var n = Math.Max((int)MathF.Ceiling(MathF.Log2(MathF.Max(2.5f * lengthTexels, 2.0f))), 1);
        var steps = new int[n];
        for (var k = 0; k < n; k++)
        {
            steps[k] = 1 << k;
        }
        return steps;
    }

    public static (float Lo, float Hi) Cuts(float share)
    {
        var half = 0.35f * MathF.Min(share, 1.0f - share);
        return (1.0f - share - half, 1.0f - share + half);
    }
}
