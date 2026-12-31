using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Shared immutable bindless 64x64x16 R8_UNorm blue-noise Texture2DArray (64 KiB VRAM).
/// Generated deterministically on CPU (&lt; 10 ms) via iterative toroidal high-pass rank filtering,
/// with 16 slices populated via R2/golden-ratio Cranley-Patterson shifts for temporal decorrelation.
/// Intended to be shared across VolumetricPass, GtaoPass, ContactShadowPass, and ShadowPass.
/// </summary>
public sealed unsafe class BlueNoiseResource : IDisposable
{
    public const int DefaultSize = 64;
    public const int DefaultSliceCount = 16;
    private const double GoldenRatioConj = 0.6180339887498949;
    private const double R2A = 0.7548776662466927;
    private const double R2B = 0.5698402909980532;

    private readonly BindlessHeap bindless;
    private ID3D12Resource? texture;
    private BindlessSrv srv = BindlessSrv.Invalid;
    private bool disposed;

    public BlueNoiseResource(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        int size = DefaultSize,
        int sliceCount = DefaultSliceCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (size != DefaultSize)
        {
            throw new ArgumentOutOfRangeException(nameof(size), $"BlueNoiseResource requires size == {DefaultSize}.");
        }
        if (sliceCount != DefaultSliceCount)
        {
            throw new ArgumentOutOfRangeException(nameof(sliceCount), $"BlueNoiseResource requires sliceCount == {DefaultSliceCount}.");
        }

        Size = size;
        SliceCount = sliceCount;

        ID3D12Resource? upload = null;
        try
        {
            var device = fensalirDevice.Device;
            var slices = GenerateBlueNoiseSlices(size, sliceCount);

            var desc = ResourceDescription.Texture2D(
                Format.R8_UNorm,
                (uint)size,
                (uint)size,
                arraySize: (ushort)sliceCount,
                mipLevels: 1,
                sampleCount: 1,
                sampleQuality: 0,
                flags: ResourceFlags.None);

            texture = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.CopyDest);
            texture.Name = "Fensalir.BlueNoise64x64x16";

            // D3D12 requires 256-byte row pitch and 512-byte slice alignment for placed footprints.
            const uint rowPitch = 256u; // >= 64 bytes, 256-byte aligned
            const uint sliceSize = rowPitch * DefaultSize; // 16384 bytes, 512-byte aligned
            var totalUploadSize = (ulong)sliceSize * (ulong)sliceCount;

            upload = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(totalUploadSize),
                ResourceStates.GenericRead);
            upload.Name = "Fensalir.BlueNoiseUpload";

            void* mapped = null;
            upload.Map(0, null, &mapped);
            var dst = new Span<byte>(mapped, (int)totalUploadSize);
            dst.Clear();

            for (var s = 0; s < sliceCount; s++)
            {
                var sliceBase = s * (int)sliceSize;
                for (var y = 0; y < size; y++)
                {
                    var srcRow = slices.AsSpan((s * size + y) * size, size);
                    srcRow.CopyTo(dst.Slice(sliceBase + y * (int)rowPitch, size));
                }
            }
            upload.Unmap(0);

            using (var allocator = device.CreateCommandAllocator(CommandListType.Direct))
            using (var cmd = device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, allocator))
            {
                cmd.Name = "Fensalir.BlueNoiseUploadCmd";

                for (var s = 0; s < sliceCount; s++)
                {
                    var srcFootprint = new PlacedSubresourceFootPrint
                    {
                        Offset = (ulong)s * sliceSize,
                        Footprint = new SubresourceFootPrint
                        {
                            Format = Format.R8_UNorm,
                            Width = (uint)size,
                            Height = (uint)size,
                            Depth = 1,
                            RowPitch = rowPitch,
                        },
                    };

                    cmd.CopyTextureRegion(
                        new TextureCopyLocation(texture, (uint)s),
                        0, 0, 0,
                        new TextureCopyLocation(upload, srcFootprint),
                        null);
                }

                // Transition to Common so both DirectQueue and AsyncComputeQueue can promote to NonPixelShaderResource.
                cmd.ResourceBarrierTransition(texture, ResourceStates.CopyDest, ResourceStates.Common);
                cmd.Close();
                fensalirDevice.DirectQueue.ExecuteCommandList(cmd);
                fensalirDevice.WaitForIdle();
            }

            upload.Dispose();
            upload = null;

            srv = bindless.AllocateSrv(texture, new ShaderResourceViewDescription
            {
                Format = Format.R8_UNorm,
                ViewDimension = ShaderResourceViewDimension.Texture2DArray,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2DArray = new Texture2DArrayShaderResourceView
                {
                    MostDetailedMip = 0,
                    MipLevels = 1,
                    FirstArraySlice = 0,
                    ArraySize = (uint)sliceCount,
                    PlaneSlice = 0,
                    ResourceMinLODClamp = 0f,
                },
            });
        }
        catch
        {
            upload?.Dispose();
            Dispose();
            throw;
        }
    }

    public BindlessSrv Srv => srv;
    public uint SrvIndex => srv.Index;
    public int Size { get; }
    public int SliceCount { get; }

    /// <summary>
    /// Deterministic fast CPU generator for a 64x64 blue-noise base tile plus R2/golden-ratio shifted slices.
    /// </summary>
    private static byte[] GenerateBlueNoiseSlices(int size, int sliceCount)
    {
        var count = size * size;
        var mask = size - 1;
        var field = new float[count];
        var temp = new float[count];
        var blur = new float[count];
        var order = new int[count];
        var rankKeys = new float[count];

        // Deterministic SplitMix32 seed.
        uint state = 0x9E3779B9u;
        for (var i = 0; i < count; i++)
        {
            state += 0x9E3779B9u;
            var z = state;
            z = (z ^ (z >> 16)) * 0x85EBCA6Bu;
            z = (z ^ (z >> 13)) * 0xC2B2AE35u;
            z ^= z >> 16;
            field[i] = (z & 0x00FFFFFFu) / 16777216.0f;
            order[i] = i;
        }

        // Precompute separable toroidal Gaussian kernel (sigma = 1.6, radius = 4).
        const int radius = 4;
        const float sigma = 1.6f;
        var kernel = new float[radius * 2 + 1];
        var kSum = 0f;
        for (var k = -radius; k <= radius; k++)
        {
            var w = MathF.Exp(-(k * k) / (2f * sigma * sigma));
            kernel[k + radius] = w;
            kSum += w;
        }
        for (var k = 0; k < kernel.Length; k++)
        {
            kernel[k] /= kSum;
        }

        // 5 iterations of toroidal high-pass filtering + exact uniform rank equalization.
        for (var iter = 0; iter < 5; iter++)
        {
            // Horizontal pass.
            for (var y = 0; y < size; y++)
            {
                var row = y * size;
                for (var x = 0; x < size; x++)
                {
                    var acc = 0f;
                    for (var k = -radius; k <= radius; k++)
                    {
                        acc += field[row + ((x + k) & mask)] * kernel[k + radius];
                    }
                    temp[row + x] = acc;
                }
            }

            // Vertical pass + high-pass subtraction.
            for (var y = 0; y < size; y++)
            {
                var row = y * size;
                for (var x = 0; x < size; x++)
                {
                    var acc = 0f;
                    for (var k = -radius; k <= radius; k++)
                    {
                        acc += temp[((y + k) & mask) * size + x] * kernel[k + radius];
                    }
                    blur[row + x] = field[row + x] - acc;
                    order[row + x] = row + x;
                    rankKeys[row + x] = blur[row + x];
                }
            }

            Array.Sort(rankKeys, order);
            var invCount = 1.0f / count;
            for (var r = 0; r < count; r++)
            {
                field[order[r]] = (r + 0.5f) * invCount;
            }
        }

        // Populate slices with spatial toroidal R2 shift + golden-ratio value Cranley-Patterson rotation.
        var output = new byte[count * sliceCount];
        for (var s = 0; s < sliceCount; s++)
        {
            var shiftX = (int)Math.Floor(Frac(s * R2A) * size) & mask;
            var shiftY = (int)Math.Floor(Frac(s * R2B) * size) & mask;
            var valueShift = (float)Frac(s * GoldenRatioConj);
            var sliceOffset = s * count;

            for (var y = 0; y < size; y++)
            {
                var sy = (y + shiftY) & mask;
                var dstRow = sliceOffset + y * size;
                var srcRow = sy * size;
                for (var x = 0; x < size; x++)
                {
                    var sx = (x + shiftX) & mask;
                    var v = field[srcRow + sx] + valueShift;
                    if (v >= 1.0f)
                    {
                        v -= 1.0f;
                    }
                    output[dstRow + x] = (byte)Math.Clamp((int)(v * 255.0f + 0.5f), 0, 255);
                }
            }
        }

        return output;
    }

    private static double Frac(double x) => x - Math.Floor(x);

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (srv.IsValid)
        {
            bindless.Free(srv);
            srv = BindlessSrv.Invalid;
        }
        texture?.Dispose();
        texture = null;
    }
}
