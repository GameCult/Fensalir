using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;

namespace Fensalir.D3D12.Patina;

public enum PatinaMipMode
{
    LinearRgba = 0,
    SrgbRgba = 1,
    NormalRgba = 2,
    LinearR = 3,
}

/// <summary>
/// Generates full SM 6.6 compute mip chains on D3D12 textures using per-subresource
/// resource barriers (zero whole-resource aliasing between mip m-1 SRV reads and mip m UAV writes).
/// Leaves all subresources 0..mipCount-1 in <see cref="ResourceStates.NonPixelShaderResource"/> |
/// <see cref="ResourceStates.PixelShaderResource"/>.
/// </summary>
public sealed class PatinaMipGenerator : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PatinaMipRootConstants
    {
        public uint SrcSrv;
        public uint DstUav;
        public uint SrcWidth;
        public uint SrcHeight;
        public uint DstWidth;
        public uint DstHeight;
    }

    public const ResourceStates FinalMipState =
        ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState linearRgbaPso;
    private readonly ID3D12PipelineState srgbRgbaPso;
    private readonly ID3D12PipelineState normalRgbaPso;
    private readonly ID3D12PipelineState linearRPso;
    private bool disposed;

    public PatinaMipGenerator(
        ID3D12Device device,
        BindlessHeap bindless,
        DxcShaderCompiler? compiler = null,
        string? shaderDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));

        compiler ??= new DxcShaderCompiler();
        var dir = string.IsNullOrWhiteSpace(shaderDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "Shaders", "Patina")
            : shaderDirectory;
        var shaderPath = Path.Combine(dir, "PatinaMip.cs.hlsl");

        linearRgbaPso = CreatePso(device, bindless.RootSignature, compiler, shaderPath, "DownsampleLinearRgba", "PatinaMip.LinearRgba");
        srgbRgbaPso = CreatePso(device, bindless.RootSignature, compiler, shaderPath, "DownsampleSrgbRgba", "PatinaMip.SrgbRgba");
        normalRgbaPso = CreatePso(device, bindless.RootSignature, compiler, shaderPath, "DownsampleNormalRgba", "PatinaMip.NormalRgba");
        linearRPso = CreatePso(device, bindless.RootSignature, compiler, shaderPath, "DownsampleLinearR", "PatinaMip.LinearR");
    }

    public static uint ComputeMipCount(uint width, uint height)
    {
        if (width == 0u)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be >= 1.");
        }
        if (height == 0u)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be >= 1.");
        }

        return 1u + (uint)BitOperations.Log2(Math.Max(width, height));
    }

    /// <summary>
    /// Records mip generation for mips 1..mipCount-1 from mip 0 using per-subresource barriers.
    /// <paramref name="perMipSrvs"/> and <paramref name="perMipUavs"/> are indexed by mip level 0..mipCount-1
    /// (reading <c>perMipSrvs[m - 1]</c> and writing <c>perMipUavs[m]</c> for m in 1..mipCount-1).
    /// For <see cref="PatinaMipMode.SrgbRgba"/> on <c>R8G8B8A8_Typeless</c>, <paramref name="perMipSrvs"/> must use
    /// <c>R8G8B8A8_UNorm_SRgb</c> and <paramref name="perMipUavs"/> must use <c>R8G8B8A8_UNorm</c>.
    /// Leaves all mips in <see cref="FinalMipState"/> (<c>NonPixelShaderResource | PixelShaderResource</c>).
    /// </summary>
    public unsafe void RecordGenerateMips(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource texture,
        uint baseWidth,
        uint baseHeight,
        uint mipCount,
        PatinaMipMode mode,
        ReadOnlySpan<BindlessSrv> perMipSrvs,
        ReadOnlySpan<BindlessUav> perMipUavs)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(texture);

        if (baseWidth == 0u || baseHeight == 0u)
        {
            throw new ArgumentOutOfRangeException(nameof(baseWidth), "Base dimensions must be >= 1.");
        }
        if (mipCount == 0u)
        {
            throw new ArgumentOutOfRangeException(nameof(mipCount), mipCount, "Mip count must be >= 1.");
        }

        var resourceMipLevels = texture.Resource.Description.MipLevels;
        if (mipCount != resourceMipLevels)
        {
            throw new ArgumentOutOfRangeException(
                nameof(mipCount),
                mipCount,
                $"mipCount ({mipCount}) must equal texture MipLevels ({resourceMipLevels}) because D3D12TrackedResource tracks whole-resource state.");
        }

        if (perMipSrvs.Length < (int)mipCount)
        {
            throw new ArgumentException($"Expected at least {mipCount} per-mip SRVs, got {perMipSrvs.Length}.", nameof(perMipSrvs));
        }
        if (perMipUavs.Length < (int)mipCount)
        {
            throw new ArgumentException($"Expected at least {mipCount} per-mip UAVs, got {perMipUavs.Length}.", nameof(perMipUavs));
        }

        for (var mip = 1u; mip < mipCount; mip++)
        {
            if (!perMipSrvs[(int)(mip - 1u)].IsValid)
            {
                throw new ArgumentException($"perMipSrvs[{mip - 1u}] is invalid.", nameof(perMipSrvs));
            }
            if (!perMipUavs[(int)mip].IsValid)
            {
                throw new ArgumentException($"perMipUavs[{mip}] is invalid.", nameof(perMipUavs));
            }
        }

        var initialState = texture.State;
        if (mipCount == 1u)
        {
            texture.Transition(cmd, FinalMipState);
            return;
        }

        var pso = mode switch
        {
            PatinaMipMode.LinearRgba => linearRgbaPso,
            PatinaMipMode.SrgbRgba => srgbRgbaPso,
            PatinaMipMode.NormalRgba => normalRgbaPso,
            PatinaMipMode.LinearR => linearRPso,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown PatinaMipMode."),
        };

        bindless.Bind(cmd);
        cmd.SetComputeRootSignature(bindless.RootSignature);
        cmd.SetPipelineState(pso);

        // Transition mip 0 (subresource 0) so mip 1 can sample/load it.
        if (initialState != FinalMipState)
        {
            cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(texture.Resource, initialState, FinalMipState, 0u));
        }

        var prevW = baseWidth;
        var prevH = baseHeight;
        for (var mip = 1u; mip < mipCount; mip++)
        {
            var srcSrv = perMipSrvs[(int)(mip - 1u)];
            var dstUav = perMipUavs[(int)mip];

            var dstW = Math.Max(1u, prevW >> 1);
            var dstH = Math.Max(1u, prevH >> 1);

            if (initialState != ResourceStates.UnorderedAccess)
            {
                cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
                    texture.Resource, initialState, ResourceStates.UnorderedAccess, mip));
            }

            var rc = new PatinaMipRootConstants
            {
                SrcSrv = srcSrv.Index,
                DstUav = dstUav.Index,
                SrcWidth = prevW,
                SrcHeight = prevH,
                DstWidth = dstW,
                DstHeight = dstH,
            };

            cmd.SetComputeRoot32BitConstants(0, 6, &rc, 0);
            cmd.Dispatch((dstW + 7u) / 8u, (dstH + 7u) / 8u, 1u);

            cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
                texture.Resource, ResourceStates.UnorderedAccess, FinalMipState, mip));

            prevW = dstW;
            prevH = dstH;
        }

        texture.MarkState(FinalMipState);
    }

    private static ID3D12PipelineState CreatePso(
        ID3D12Device device,
        ID3D12RootSignature rootSignature,
        DxcShaderCompiler compiler,
        string path,
        string entryPoint,
        string debugName)
    {
        var bytecode = compiler.LoadOrCompile(path, entryPoint, DxcShaderCompiler.DefaultComputeProfile);
        var pso = device.CreateComputePipelineState(new ComputePipelineStateDescription
        {
            RootSignature = rootSignature,
            ComputeShader = bytecode.ToArray(),
        });
        pso.Name = debugName;
        return pso;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        bindless.RetireResource(linearRPso);
        bindless.RetireResource(normalRgbaPso);
        bindless.RetireResource(srgbRgbaPso);
        bindless.RetireResource(linearRgbaPso);
    }
}
