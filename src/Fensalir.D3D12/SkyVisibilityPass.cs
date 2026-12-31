using System.Numerics;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// GPU sky-visibility &amp; occluder heightmap pyramid baker.
/// Verbatim port of Rust to Dust <c>sky_visibility_bake.glsl</c>:
/// Stage 0 scatters half2x16 patches into <see cref="HeightOccTex"/> mip 0,
/// Stage 1 builds a 2x2 max-pooled mip pyramid,
/// Stage 2 runs a 4-quadrant 8-ray horizon-angle cone march into <see cref="SkyVisTex"/> (<c>(sin_E, sin_W, sin_S, sin_N)</c>).
/// </summary>
public sealed class SkyVisibilityPass : IDisposable
{
    public const uint DefaultResolution = 256;
    private const uint ThreadGroupSize = 8;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? computePso;
    private readonly D3D12TrackedResource? heightOccTex;
    private readonly D3D12TrackedResource? skyVisTex;
    private readonly BindlessSrv heightOccSrv = BindlessSrv.Invalid;
    private readonly BindlessSrv heightOccMip0Srv = BindlessSrv.Invalid;
    private readonly BindlessUav[] heightOccMipUavs;
    private readonly BindlessSrv skyVisSrv = BindlessSrv.Invalid;
    private readonly BindlessUav skyVisUav = BindlessUav.Invalid;
    private readonly BindlessSampler linearClampSampler = BindlessSampler.Invalid;
    private readonly uint resolution;
    private readonly uint mipCount;
    private bool disposed;

    public D3D12TrackedResource HeightOccTex => heightOccTex!;
    public D3D12TrackedResource SkyVisTex => skyVisTex!;
    public BindlessSrv HeightOccPyramidSrv => heightOccSrv;
    /// <summary>Mip 0 occluder/roof heightmap SRV (feeds directly into <see cref="AmbientParticlePass"/> roof occlusion).</summary>
    public BindlessSrv HeightOccSrv => heightOccMip0Srv;
    public BindlessSrv SkyVisSrv => skyVisSrv;
    public uint Resolution => resolution;
    public uint MipCount => mipCount;

    public SkyVisibilityPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint resolution = DefaultResolution)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (resolution < 8 || !BitOperations.IsPow2(resolution))
        {
            throw new ArgumentOutOfRangeException(nameof(resolution), resolution, "resolution must be a power of 2 and >= 8.");
        }

        this.resolution = resolution;
        mipCount = (uint)(BitOperations.Log2(resolution) + 1);
        heightOccMipUavs = new BindlessUav[mipCount];
        Array.Fill(heightOccMipUavs, BindlessUav.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var cs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "SkyVisibilityBake.cs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultComputeProfile);

            computePso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = cs.ToArray(),
            });
            computePso.Name = "Fensalir.SkyVisibilityBakePso";

            var hOccDesc = ResourceDescription.Texture2D(
                Format.R16_Float,
                resolution,
                resolution,
                arraySize: 1,
                mipLevels: (ushort)mipCount,
                flags: ResourceFlags.AllowUnorderedAccess);
            var hOccRes = device.CreateCommittedResource(HeapType.Default, hOccDesc, ResourceStates.Common);
            heightOccTex = new D3D12TrackedResource(hOccRes, ResourceStates.Common, "Fensalir.SkyVisHeightOcc");

            heightOccSrv = bindless.AllocateSrv(hOccRes, new ShaderResourceViewDescription
            {
                Format = Format.R16_Float,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView
                {
                    MostDetailedMip = 0,
                    MipLevels = mipCount,
                },
            });

            heightOccMip0Srv = bindless.AllocateSrv(hOccRes, new ShaderResourceViewDescription
            {
                Format = Format.R16_Float,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView
                {
                    MostDetailedMip = 0,
                    MipLevels = 1,
                },
            });

            for (uint m = 0; m < mipCount; m++)
            {
                heightOccMipUavs[m] = bindless.AllocateUav(hOccRes, null, new UnorderedAccessViewDescription
                {
                    Format = Format.R16_Float,
                    ViewDimension = UnorderedAccessViewDimension.Texture2D,
                    Texture2D = new Texture2DUnorderedAccessView
                    {
                        MipSlice = m,
                    },
                });
            }

            var skyVisDesc = ResourceDescription.Texture2D(
                Format.R8G8B8A8_UNorm,
                resolution,
                resolution,
                arraySize: 1,
                mipLevels: 1,
                flags: ResourceFlags.AllowUnorderedAccess);
            var skyVisRes = device.CreateCommittedResource(HeapType.Default, skyVisDesc, ResourceStates.Common);
            skyVisTex = new D3D12TrackedResource(skyVisRes, ResourceStates.Common, "Fensalir.SkyVisTex");

            skyVisSrv = bindless.AllocateSrv(skyVisRes, new ShaderResourceViewDescription
            {
                Format = Format.R8G8B8A8_UNorm,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView
                {
                    MostDetailedMip = 0,
                    MipLevels = 1,
                },
            });

            skyVisUav = bindless.AllocateUav(skyVisRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.R8G8B8A8_UNorm,
                ViewDimension = UnorderedAccessViewDimension.Texture2D,
                Texture2D = new Texture2DUnorderedAccessView
                {
                    MipSlice = 0,
                },
            });

            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void RecordScatterTile(
        ID3D12GraphicsCommandList commandList,
        BindlessSrv tilePatchSrv,
        int rectMinX,
        int rectMinZ,
        int rectW,
        int rectH,
        in SkyVisibilityMapInfo mapInfo,
        bool restoreToCommon = true)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        if (rectW <= 0 || rectH <= 0)
        {
            return;
        }

        heightOccTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        BindCommonState(commandList);

        SetRootConstants(
            commandList,
            dstHOccUav: heightOccMipUavs[0].Index,
            srcHOccUav: BindlessUav.Invalid.Index,
            dstSkyVisUav: BindlessUav.Invalid.Index,
            hOccSrv: BindlessSrv.Invalid.Index,
            baseDemSrv: BindlessSrv.Invalid.Index,
            tilePatchSrv: tilePatchSrv.Index,
            mapInfo: mapInfo,
            rectMinX: rectMinX,
            rectMinZ: rectMinZ,
            rectW: rectW,
            rectH: rectH,
            stage: SkyVisibilityBakeStage.ScatterTile,
            srcW: resolution,
            srcH: resolution);

        commandList.Dispatch(DivRoundUp((uint)rectW, ThreadGroupSize), DivRoundUp((uint)rectH, ThreadGroupSize), 1);
        commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(heightOccTex.Resource));

        if (restoreToCommon)
        {
            heightOccTex.Transition(commandList, ResourceStates.Common);
        }
    }

    public void RecordBuildMaxMips(
        ID3D12GraphicsCommandList commandList,
        in SkyVisibilityMapInfo mapInfo,
        bool restoreToCommon = true)
    {
        ArgumentNullException.ThrowIfNull(commandList);

        heightOccTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        BindCommonState(commandList);

        var srcW = resolution;
        var srcH = resolution;
        for (uint m = 1; m < mipCount; m++)
        {
            var dstW = Math.Max(1u, srcW >> 1);
            var dstH = Math.Max(1u, srcH >> 1);

            SetRootConstants(
                commandList,
                dstHOccUav: heightOccMipUavs[m].Index,
                srcHOccUav: heightOccMipUavs[m - 1].Index,
                dstSkyVisUav: BindlessUav.Invalid.Index,
                hOccSrv: BindlessSrv.Invalid.Index,
                baseDemSrv: BindlessSrv.Invalid.Index,
                tilePatchSrv: BindlessSrv.Invalid.Index,
                mapInfo: mapInfo,
                rectMinX: 0,
                rectMinZ: 0,
                rectW: (int)dstW,
                rectH: (int)dstH,
                stage: SkyVisibilityBakeStage.MaxMipDownsample,
                srcW: srcW,
                srcH: srcH);

            commandList.Dispatch(DivRoundUp(dstW, ThreadGroupSize), DivRoundUp(dstH, ThreadGroupSize), 1);
            commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(heightOccTex.Resource));

            srcW = dstW;
            srcH = dstH;
        }

        if (restoreToCommon)
        {
            heightOccTex.Transition(commandList, ResourceStates.Common);
        }
    }

    public void RecordHorizonBake(
        ID3D12GraphicsCommandList commandList,
        in SkyVisibilityMapInfo mapInfo,
        BindlessSrv? baseDemSrv = null,
        int rectMinX = 0,
        int rectMinZ = 0,
        int rectW = -1,
        int rectH = -1,
        bool restoreToCommon = true)
    {
        ArgumentNullException.ThrowIfNull(commandList);

        var w = rectW < 0 ? (int)resolution : rectW;
        var h = rectH < 0 ? (int)resolution : rectH;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        heightOccTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        skyVisTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        BindCommonState(commandList);

        SetRootConstants(
            commandList,
            dstHOccUav: BindlessUav.Invalid.Index,
            srcHOccUav: BindlessUav.Invalid.Index,
            dstSkyVisUav: skyVisUav.Index,
            hOccSrv: heightOccSrv.Index,
            baseDemSrv: (baseDemSrv ?? BindlessSrv.Invalid).Index,
            tilePatchSrv: BindlessSrv.Invalid.Index,
            mapInfo: mapInfo,
            rectMinX: rectMinX,
            rectMinZ: rectMinZ,
            rectW: w,
            rectH: h,
            stage: SkyVisibilityBakeStage.HorizonBake,
            srcW: resolution,
            srcH: resolution);

        commandList.Dispatch(DivRoundUp((uint)w, ThreadGroupSize), DivRoundUp((uint)h, ThreadGroupSize), 1);
        commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(skyVisTex.Resource));

        if (restoreToCommon)
        {
            heightOccTex.Transition(commandList, ResourceStates.Common);
            skyVisTex.Transition(commandList, ResourceStates.Common);
        }
    }

    private void BindCommonState(ID3D12GraphicsCommandList commandList)
    {
        commandList.SetDescriptorHeaps(2, [bindless.ResourceHeap, bindless.SamplerHeap]);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(computePso!);
    }

    private void SetRootConstants(
        ID3D12GraphicsCommandList commandList,
        uint dstHOccUav,
        uint srcHOccUav,
        uint dstSkyVisUav,
        uint hOccSrv,
        uint baseDemSrv,
        uint tilePatchSrv,
        in SkyVisibilityMapInfo mapInfo,
        int rectMinX,
        int rectMinZ,
        int rectW,
        int rectH,
        SkyVisibilityBakeStage stage,
        uint srcW,
        uint srcH)
    {
        commandList.SetComputeRoot32BitConstant(0, dstHOccUav, 0);
        commandList.SetComputeRoot32BitConstant(0, srcHOccUav, 1);
        commandList.SetComputeRoot32BitConstant(0, dstSkyVisUav, 2);
        commandList.SetComputeRoot32BitConstant(0, hOccSrv, 3);
        commandList.SetComputeRoot32BitConstant(0, baseDemSrv, 4);
        commandList.SetComputeRoot32BitConstant(0, tilePatchSrv, 5);
        commandList.SetComputeRoot32BitConstant(0, linearClampSampler.Index, 6);
        commandList.SetComputeRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(mapInfo.OriginX), 7);
        commandList.SetComputeRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(mapInfo.OriginZ), 8);
        commandList.SetComputeRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(mapInfo.InvMapSize), 9);
        commandList.SetComputeRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(mapInfo.TexelSizeM), 10);
        commandList.SetComputeRoot32BitConstant(0, unchecked((uint)rectMinX), 11);
        commandList.SetComputeRoot32BitConstant(0, unchecked((uint)rectMinZ), 12);
        commandList.SetComputeRoot32BitConstant(0, unchecked((uint)rectW), 13);
        commandList.SetComputeRoot32BitConstant(0, unchecked((uint)rectH), 14);
        commandList.SetComputeRoot32BitConstant(0, (uint)stage, 15);
        commandList.SetComputeRoot32BitConstant(0, resolution, 16);
        commandList.SetComputeRoot32BitConstant(0, srcW, 17);
        commandList.SetComputeRoot32BitConstant(0, srcH, 18);
    }

    private static uint DivRoundUp(uint n, uint d) => (n + d - 1u) / d;

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (heightOccSrv.IsValid) bindless.Free(heightOccSrv);
        if (heightOccMip0Srv.IsValid) bindless.Free(heightOccMip0Srv);
        for (var i = 0; i < heightOccMipUavs.Length; i++)
        {
            if (heightOccMipUavs[i].IsValid) bindless.Free(heightOccMipUavs[i]);
        }
        if (skyVisSrv.IsValid) bindless.Free(skyVisSrv);
        if (skyVisUav.IsValid) bindless.Free(skyVisUav);
        if (linearClampSampler.IsValid) bindless.Free(linearClampSampler);
        heightOccTex?.Dispose();
        skyVisTex?.Dispose();
        computePso?.Dispose();
    }
}
