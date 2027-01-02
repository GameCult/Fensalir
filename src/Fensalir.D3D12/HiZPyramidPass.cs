using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Ping-pong Reverse-Z conservative min-depth Hi-Z pyramid with per-subresource barrier tracking.
/// Mip 0 uses conservative box-min cover from source depth to <c>PrevPoT(W) x PrevPoT(H)</c>;
/// mips <c>1..N-1</c> use exact 2x2 min downsampling.
/// </summary>
public sealed unsafe class HiZPyramidPass : IDisposable
{
    private readonly ID3D12Device device;
    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? buildPso;

    private readonly ID3D12Resource?[] textures = new ID3D12Resource?[2];
    private readonly BindlessSrv[] fullChainSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessSrv[][] perMipSrvs = [[], []];
    private readonly BindlessUav[][] perMipUavs = [[], []];
    private readonly ResourceStates[][] mipStates = [[], []];

    private ID3D12Resource? cachedDepthResource;
    private BindlessSrv cachedDepthSrv = BindlessSrv.Invalid;

    private int currIndex;
    private bool disposed;

    public HiZPyramidPass(FensalirDevice fensalirDevice, BindlessHeap bindless, uint width, uint height)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        device = fensalirDevice.Device;

        try
        {
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var buildCs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "HiZBuild.cs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultComputeProfile);

            buildPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = buildCs.ToArray(),
            });
            buildPso.Name = "Fensalir.HiZBuildPso";

            AllocateTargets(Math.Max(1u, width), Math.Max(1u, height));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public BindlessSrv PrevHiZSrv => fullChainSrvs[1 - currIndex];
    public BindlessSrv CurrHiZSrv => fullChainSrvs[currIndex];
    public bool HasValidHistory { get; private set; }
    public uint HiZWidth { get; private set; }
    public uint HiZHeight { get; private set; }
    public uint MipCount { get; private set; }
    public uint SourceWidth { get; private set; }
    public uint SourceHeight { get; private set; }

    public static uint PrevPoT(uint value) =>
        value <= 1u ? 1u : (1u << BitOperations.Log2(value));

    public void Resize(uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var w = Math.Max(1u, width);
        var h = Math.Max(1u, height);
        if (w == SourceWidth && h == SourceHeight)
        {
            return;
        }

        ReleaseTargets();
        AllocateTargets(w, h);
        HasValidHistory = false;
        currIndex = 0;
    }

    public void ResetHistory()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        HasValidHistory = false;
    }

    public void SwapAndAdvanceHistory()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        currIndex = 1 - currIndex;
        HasValidHistory = true;
    }

    public void EnsurePrevReadable(ID3D12GraphicsCommandList cmd)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(cmd);
        var prevIdx = 1 - currIndex;
        for (var m = 0; m < (int)MipCount; m++)
        {
            TransitionMip(cmd, prevIdx, m, ResourceStates.NonPixelShaderResource);
        }
    }

    public void Build(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource depthTarget,
        uint depthWidth,
        uint depthHeight)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(depthTarget);

        var w = Math.Max(1u, depthWidth);
        var h = Math.Max(1u, depthHeight);
        if (w != SourceWidth || h != SourceHeight)
        {
            Resize(w, h);
        }

        var depthSrv = GetOrAllocateDepthSrv(depthTarget.Resource);
        depthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);

        bindless.Bind(cmd);
        cmd.SetComputeRootSignature(bindless.RootSignature);
        cmd.SetPipelineState(buildPso!);

        // Mip 0: conservative box-min cover from source depth buffer.
        TransitionMip(cmd, currIndex, 0, ResourceStates.UnorderedAccess);
        var rc0 = new HiZBuildRootConstants
        {
            SrcSrv = depthSrv.Index,
            DstUav = perMipUavs[currIndex][0].Index,
            SrcWidth = w,
            SrcHeight = h,
            DstWidth = HiZWidth,
            DstHeight = HiZHeight,
            Mode = 0u,
            Pad0 = 0u,
        };
        cmd.SetComputeRoot32BitConstants(0, 8, &rc0, 0);
        cmd.Dispatch((HiZWidth + 7u) / 8u, (HiZHeight + 7u) / 8u, 1u);
        TransitionMip(cmd, currIndex, 0, ResourceStates.NonPixelShaderResource);

        // Mips 1..N-1: exact 2x2 min reduction.
        var prevW = HiZWidth;
        var prevH = HiZHeight;
        for (var mip = 1; mip < (int)MipCount; mip++)
        {
            var dstW = Math.Max(1u, prevW >> 1);
            var dstH = Math.Max(1u, prevH >> 1);

            TransitionMip(cmd, currIndex, mip, ResourceStates.UnorderedAccess);
            var rc = new HiZBuildRootConstants
            {
                SrcSrv = perMipSrvs[currIndex][mip - 1].Index,
                DstUav = perMipUavs[currIndex][mip].Index,
                SrcWidth = prevW,
                SrcHeight = prevH,
                DstWidth = dstW,
                DstHeight = dstH,
                Mode = 1u,
                Pad0 = 0u,
            };
            cmd.SetComputeRoot32BitConstants(0, 8, &rc, 0);
            cmd.Dispatch((dstW + 7u) / 8u, (dstH + 7u) / 8u, 1u);
            TransitionMip(cmd, currIndex, mip, ResourceStates.NonPixelShaderResource);

            prevW = dstW;
            prevH = dstH;
        }
    }

    private BindlessSrv GetOrAllocateDepthSrv(ID3D12Resource depthRes)
    {
        if (ReferenceEquals(cachedDepthResource, depthRes) && cachedDepthSrv.IsValid)
        {
            return cachedDepthSrv;
        }

        if (cachedDepthSrv.IsValid)
        {
            bindless.Retire(cachedDepthSrv);
            cachedDepthSrv = BindlessSrv.Invalid;
        }

        cachedDepthResource = depthRes;
        cachedDepthSrv = bindless.AllocateSrv(depthRes, new ShaderResourceViewDescription
        {
            Format = Format.R32_Float,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView
            {
                MostDetailedMip = 0,
                MipLevels = 1,
            },
        });
        return cachedDepthSrv;
    }

    private void TransitionMip(ID3D12GraphicsCommandList cmd, int texIdx, int mip, ResourceStates nextState)
    {
        var cur = mipStates[texIdx][mip];
        if (cur == nextState)
        {
            return;
        }

        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(textures[texIdx]!, cur, nextState, (uint)mip));
        mipStates[texIdx][mip] = nextState;
    }

    private void AllocateTargets(uint sourceW, uint sourceH)
    {
        SourceWidth = sourceW;
        SourceHeight = sourceH;
        HiZWidth = PrevPoT(sourceW);
        HiZHeight = PrevPoT(sourceH);
        MipCount = 1u + (uint)BitOperations.Log2(Math.Max(HiZWidth, HiZHeight));

        for (var t = 0; t < 2; t++)
        {
            var desc = ResourceDescription.Texture2D(
                Format.R32_Float,
                HiZWidth,
                HiZHeight,
                arraySize: 1,
                mipLevels: (ushort)MipCount,
                sampleCount: 1,
                sampleQuality: 0,
                flags: ResourceFlags.AllowUnorderedAccess);

            var res = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.Common);
            res.Name = $"Fensalir.HiZPyramid[{t}]";
            textures[t] = res;

            fullChainSrvs[t] = bindless.AllocateSrv(res, new ShaderResourceViewDescription
            {
                Format = Format.R32_Float,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView
                {
                    MostDetailedMip = 0,
                    MipLevels = MipCount,
                },
            });

            perMipSrvs[t] = new BindlessSrv[MipCount];
            perMipUavs[t] = new BindlessUav[MipCount];
            mipStates[t] = new ResourceStates[MipCount];
            Array.Fill(mipStates[t], ResourceStates.Common);

            for (var m = 0; m < (int)MipCount; m++)
            {
                perMipSrvs[t][m] = bindless.AllocateSrv(res, new ShaderResourceViewDescription
                {
                    Format = Format.R32_Float,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView
                    {
                        MostDetailedMip = (uint)m,
                        MipLevels = 1,
                    },
                });

                perMipUavs[t][m] = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
                {
                    Format = Format.R32_Float,
                    ViewDimension = UnorderedAccessViewDimension.Texture2D,
                    Texture2D = new Texture2DUnorderedAccessView
                    {
                        MipSlice = (uint)m,
                    },
                });
            }
        }
    }

    private void ReleaseTargets()
    {
        for (var t = 0; t < 2; t++)
        {
            for (var m = 0; m < perMipUavs[t].Length; m++)
            {
                if (perMipUavs[t][m].IsValid)
                {
                    bindless.Retire(perMipUavs[t][m]);
                }
            }
            perMipUavs[t] = [];

            for (var m = 0; m < perMipSrvs[t].Length; m++)
            {
                if (perMipSrvs[t][m].IsValid)
                {
                    bindless.Retire(perMipSrvs[t][m]);
                }
            }
            perMipSrvs[t] = [];
            mipStates[t] = [];

            if (fullChainSrvs[t].IsValid)
            {
                bindless.Retire(fullChainSrvs[t]);
                fullChainSrvs[t] = BindlessSrv.Invalid;
            }

            if (textures[t] is not null)
            {
                bindless.RetireResource(textures[t]);
                textures[t] = null;
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (cachedDepthSrv.IsValid)
        {
            bindless.Retire(cachedDepthSrv);
            cachedDepthSrv = BindlessSrv.Invalid;
        }
        cachedDepthResource = null;

        ReleaseTargets();
        buildPso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HiZBuildRootConstants
    {
        public uint SrcSrv;
        public uint DstUav;
        public uint SrcWidth;
        public uint SrcHeight;
        public uint DstWidth;
        public uint DstHeight;
        public uint Mode;
        public uint Pad0;
    }
}
