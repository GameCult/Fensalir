using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Owns DDS-loaded IBL cubemaps (diffuse irradiance + prefiltered PMREM specular)
/// and the compute-baked 256x256 R16G16_Float Split-Sum GGX BRDF LUT in <see cref="BindlessHeap"/>.
/// </summary>
public sealed unsafe class IblResources : IDisposable
{
    public const uint BrdfLutSize = 256;

    private const uint DdsMagic = 0x20534444; // "DDS "
    private const uint Dx10FourCc = 0x30315844; // "DX10"
    private const uint DdsResourceMiscTextureCube = 0x4;
    private const uint D3D12DimensionTexture2D = 3;

    private readonly BindlessHeap bindless;
    private readonly ID3D12Resource irradianceResource;
    private readonly ID3D12Resource pmremResource;
    private readonly ID3D12Resource brdfLutResource;
    private bool disposed;

    private IblResources(
        BindlessHeap bindless,
        ID3D12Resource irradianceResource,
        BindlessSrv irradianceSrv,
        ID3D12Resource pmremResource,
        BindlessSrv pmremSrv,
        uint pmremMipCount,
        ID3D12Resource brdfLutResource,
        BindlessSrv brdfLutSrv)
    {
        this.bindless = bindless;
        this.irradianceResource = irradianceResource;
        IrradianceSrv = irradianceSrv;
        this.pmremResource = pmremResource;
        PmremSrv = pmremSrv;
        PmremMipCount = pmremMipCount;
        this.brdfLutResource = brdfLutResource;
        BrdfLutSrv = brdfLutSrv;
    }

    public BindlessSrv IrradianceSrv { get; }
    public BindlessSrv PmremSrv { get; }
    public uint PmremMipCount { get; }
    public BindlessSrv BrdfLutSrv { get; }

    public static IblResources LoadAndBake(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        string irradianceDdsPath,
        string pmremDdsPath)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        ArgumentNullException.ThrowIfNull(bindless);

        var device = fensalirDevice.Device;
        var uploadResources = new List<ID3D12Resource>();
        ID3D12Resource? irrRes = null;
        ID3D12Resource? pmremRes = null;
        ID3D12Resource? lutRes = null;
        BindlessSrv irrSrv = BindlessSrv.Invalid;
        BindlessSrv pmremSrv = BindlessSrv.Invalid;
        BindlessSrv lutSrv = BindlessSrv.Invalid;
        BindlessUav lutUav = BindlessUav.Invalid;
        ID3D12PipelineState? brdfPso = null;

        using var allocator = device.CreateCommandAllocator(CommandListType.Direct);
        using var cmd = device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, allocator);
        cmd.Name = "Fensalir.IblInit";
        var cmdClosed = false;

        try
        {
            var (iRes, iSrv, _) = UploadDdsCubemap(device, cmd, bindless, irradianceDdsPath, uploadResources, "Fensalir.IblIrradiance");
            irrRes = iRes;
            irrSrv = iSrv;

            var (pRes, pSrv, pMips) = UploadDdsCubemap(device, cmd, bindless, pmremDdsPath, uploadResources, "Fensalir.IblPmrem");
            pmremRes = pRes;
            pmremSrv = pSrv;

            // Create BRDF LUT texture (256x256 R16G16_Float, UAV + SRV).
            var lutDesc = ResourceDescription.Texture2D(
                Format.R16G16_Float,
                BrdfLutSize,
                BrdfLutSize,
                arraySize: 1,
                mipLevels: 1,
                sampleCount: 1,
                sampleQuality: 0,
                flags: ResourceFlags.AllowUnorderedAccess);
            lutRes = device.CreateCommittedResource(HeapType.Default, lutDesc, ResourceStates.UnorderedAccess);
            lutRes.Name = "Fensalir.BrdfLut";

            lutUav = bindless.AllocateUav(lutRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.R16G16_Float,
                ViewDimension = UnorderedAccessViewDimension.Texture2D,
                Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0, PlaneSlice = 0 },
            });

            lutSrv = bindless.AllocateSrv(lutRes, new ShaderResourceViewDescription
            {
                Format = Format.R16G16_Float,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
            });

            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var cs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "BrdfLut.cs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultComputeProfile);

            brdfPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = cs.ToArray(),
            });
            brdfPso.Name = "Fensalir.BrdfLutPso";

            bindless.Bind(cmd);
            cmd.SetComputeRootSignature(bindless.RootSignature);
            cmd.SetPipelineState(brdfPso);

            var rc = new BrdfLutRootConstants
            {
                OutputUav = lutUav.Index,
                Width = BrdfLutSize,
                Height = BrdfLutSize,
            };
            cmd.SetComputeRoot32BitConstants(0, 4, &rc, 0);
            cmd.Dispatch((BrdfLutSize + 7) / 8, (BrdfLutSize + 7) / 8, 1);

            cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
                lutRes,
                ResourceStates.UnorderedAccess,
                ResourceStates.PixelShaderResource));

            cmd.Close();
            cmdClosed = true;
            fensalirDevice.DirectQueue.ExecuteCommandList(cmd);
            fensalirDevice.WaitForIdle();

            bindless.Free(lutUav);
            lutUav = BindlessUav.Invalid;
            brdfPso.Dispose();
            brdfPso = null;

            foreach (var up in uploadResources)
            {
                up.Dispose();
            }
            uploadResources.Clear();

            return new IblResources(bindless, irrRes, irrSrv, pmremRes, pmremSrv, pMips, lutRes, lutSrv);
        }
        catch
        {
            if (!cmdClosed)
            {
                try { cmd.Close(); } catch { }
            }

            brdfPso?.Dispose();
            if (lutUav.IsValid) bindless.Free(lutUav);
            if (lutSrv.IsValid) bindless.Free(lutSrv);
            if (pmremSrv.IsValid) bindless.Free(pmremSrv);
            if (irrSrv.IsValid) bindless.Free(irrSrv);
            lutRes?.Dispose();
            pmremRes?.Dispose();
            irrRes?.Dispose();
            foreach (var up in uploadResources)
            {
                up.Dispose();
            }
            throw;
        }
    }

    private static (ID3D12Resource Resource, BindlessSrv Srv, uint MipCount) UploadDdsCubemap(
        ID3D12Device device,
        ID3D12GraphicsCommandList cmd,
        BindlessHeap bindless,
        string ddsPath,
        List<ID3D12Resource> uploadResources,
        string debugName)
    {
        if (!File.Exists(ddsPath))
        {
            throw new FileNotFoundException($"DDS cubemap not found: {ddsPath}", ddsPath);
        }

        var bytes = File.ReadAllBytes(ddsPath);
        if (bytes.Length < 148)
        {
            throw new InvalidDataException($"DDS file '{ddsPath}' is too small ({bytes.Length} bytes).");
        }

        var magic = BitConverter.ToUInt32(bytes, 0);
        var headerSize = BitConverter.ToUInt32(bytes, 4);
        var height = BitConverter.ToUInt32(bytes, 12);
        var width = BitConverter.ToUInt32(bytes, 16);
        var mipCount = Math.Max(1u, BitConverter.ToUInt32(bytes, 28));
        var fourCc = BitConverter.ToUInt32(bytes, 84);

        if (magic != DdsMagic || headerSize != 124 || fourCc != Dx10FourCc)
        {
            throw new NotSupportedException($"DDS cubemap '{ddsPath}' must have a valid DX10 header.");
        }

        var dxgiFormat = (Format)BitConverter.ToUInt32(bytes, 128);
        var resourceDim = BitConverter.ToUInt32(bytes, 132);
        var miscFlag = BitConverter.ToUInt32(bytes, 136);
        var arraySize = BitConverter.ToUInt32(bytes, 140);

        if (resourceDim != D3D12DimensionTexture2D || (miscFlag & DdsResourceMiscTextureCube) == 0 || arraySize != 1)
        {
            throw new NotSupportedException(
                $"DDS file '{ddsPath}' must be a single 2D cubemap (dim={resourceDim}, misc=0x{miscFlag:X}, array={arraySize}).");
        }

        var bytesPerPixel = dxgiFormat switch
        {
            Format.R16G16B16A16_Float => 8u,
            Format.R32G32B32A32_Float => 16u,
            Format.R8G8B8A8_UNorm or Format.R8G8B8A8_UNorm_SRgb => 4u,
            _ => throw new NotSupportedException($"Unsupported DDS cubemap format {dxgiFormat} in '{ddsPath}'."),
        };

        var texDesc = ResourceDescription.Texture2D(
            dxgiFormat,
            width,
            height,
            arraySize: 6,
            mipLevels: (ushort)mipCount,
            sampleCount: 1,
            sampleQuality: 0);

        var texResource = device.CreateCommittedResource(HeapType.Default, texDesc, ResourceStates.CopyDest);
        texResource.Name = debugName;
        try
        {
            // Compute placed footprints (512-byte offset alignment, 256-byte row pitch alignment).
            var subresourceCount = (int)(6u * mipCount);
            var footprints = new PlacedSubresourceFootPrint[subresourceCount];
            var srcOffsets = new int[subresourceCount];
            var srcRowBytes = new int[subresourceCount];
            var srcHeights = new int[subresourceCount];

            ulong uploadCursor = 0;
            var dataCursor = 148;

            for (uint face = 0; face < 6; face++)
            {
                for (uint mip = 0; mip < mipCount; mip++)
                {
                    var subIdx = (int)(face * mipCount + mip);
                    var mw = Math.Max(1u, width >> (int)mip);
                    var mh = Math.Max(1u, height >> (int)mip);
                    var rowBytes = (ulong)mw * bytesPerPixel;
                    var alignedRowPitch = (rowBytes + 255UL) & ~255UL;

                    // 512-byte placement alignment required by D3D12_TEXTURE_DATA_PLACEMENT_ALIGNMENT.
                    uploadCursor = (uploadCursor + 511UL) & ~511UL;

                    footprints[subIdx] = new PlacedSubresourceFootPrint
                    {
                        Offset = uploadCursor,
                        Footprint = new SubresourceFootPrint(dxgiFormat, mw, mh, 1, (uint)alignedRowPitch),
                    };
                    srcOffsets[subIdx] = dataCursor;
                    srcRowBytes[subIdx] = (int)rowBytes;
                    srcHeights[subIdx] = (int)mh;

                    uploadCursor += alignedRowPitch * mh;
                    dataCursor += (int)(rowBytes * mh);
                }
            }

            if (dataCursor > bytes.Length)
            {
                throw new InvalidDataException($"DDS cubemap '{ddsPath}' is truncated: expected {dataCursor} bytes, got {bytes.Length}.");
            }

            var uploadBuf = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(uploadCursor),
                ResourceStates.GenericRead);
            uploadResources.Add(uploadBuf);

            var mapped = (byte*)uploadBuf.Map<byte>(0);
            try
            {
                var srcSpan = bytes.AsSpan();
                for (var subIdx = 0; subIdx < subresourceCount; subIdx++)
                {
                    var fp = footprints[subIdx];
                    var rowLen = srcRowBytes[subIdx];
                    var h = srcHeights[subIdx];
                    var dstBase = mapped + fp.Offset;
                    var srcBase = srcOffsets[subIdx];
                    var pitch = (int)fp.Footprint.RowPitch;

                    for (var y = 0; y < h; y++)
                    {
                        srcSpan.Slice(srcBase + y * rowLen, rowLen)
                            .CopyTo(new Span<byte>(dstBase + y * pitch, rowLen));
                    }
                }
            }
            finally
            {
                uploadBuf.Unmap(0, null);
            }

            for (uint subIdx = 0; subIdx < (uint)subresourceCount; subIdx++)
            {
                var srcLoc = new TextureCopyLocation(uploadBuf, footprints[subIdx]);
                var dstLoc = new TextureCopyLocation(texResource, subIdx);
                cmd.CopyTextureRegion(dstLoc, 0, 0, 0, srcLoc, null);
            }

            cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
                texResource,
                ResourceStates.CopyDest,
                ResourceStates.PixelShaderResource));

            var srv = bindless.AllocateSrv(texResource, new ShaderResourceViewDescription
            {
                Format = dxgiFormat,
                ViewDimension = ShaderResourceViewDimension.TextureCube,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                TextureCube = new TextureCubeShaderResourceView
                {
                    MostDetailedMip = 0,
                    MipLevels = mipCount,
                    ResourceMinLODClamp = 0.0f,
                },
            });

            return (texResource, srv, mipCount);
        }
        catch
        {
            texResource.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        bindless.Free(BrdfLutSrv);
        bindless.Free(PmremSrv);
        bindless.Free(IrradianceSrv);
        brdfLutResource.Dispose();
        pmremResource.Dispose();
        irradianceResource.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BrdfLutRootConstants
    {
        public uint OutputUav;
        public uint Width;
        public uint Height;
        public uint Pad0;
    }
}
