using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;

namespace Fensalir.D3D12;

public sealed unsafe class D3D12UploadRing : IDisposable
{
    private readonly ID3D12Resource resource;
    private readonly byte* mapped;
    private int cursor;
    private bool disposed;

    public D3D12UploadRing(ID3D12Device device, int capacityBytes, string name)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityBytes);
        if (capacityBytes > int.MaxValue - 255)
        {
            throw new ArgumentOutOfRangeException(
                nameof(capacityBytes),
                capacityBytes,
                "Upload ring capacity must align to 256 bytes within Int32.MaxValue.");
        }

        CapacityBytes = Align256(capacityBytes);
        Name = name;
        resource = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer((ulong)CapacityBytes),
            ResourceStates.GenericRead,
            null);
        try
        {
            resource.Name = name;
            mapped = (byte*)resource.Map<byte>(0);
        }
        catch
        {
            resource.Dispose();
            throw;
        }
    }

    public int CapacityBytes { get; }

    public int UsedBytes => cursor;

    public string Name { get; }

    public ulong GpuVirtualAddress
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return resource.GPUVirtualAddress;
        }
    }

    public ID3D12Resource Resource
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return resource;
        }
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cursor = 0;
    }

    public D3D12UploadAllocation WriteConstant<T>(in T value)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var size = Align256(Unsafe.SizeOf<T>());
        if ((long)cursor + size > CapacityBytes)
        {
            throw new InvalidOperationException(
                $"D3D12 upload ring '{Name}' exhausted ({cursor}/{CapacityBytes} bytes used, requested {size} bytes).");
        }

        var offset = cursor;
        Unsafe.Write(mapped + offset, value);
        cursor += size;
        return new D3D12UploadAllocation(GpuVirtualAddress + (ulong)offset, (uint)size, offset, Unsafe.SizeOf<T>());
    }

    public D3D12UploadAllocation WriteArray<T>(ReadOnlySpan<T> values)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        long byteCountLong = (long)Unsafe.SizeOf<T>() * values.Length;
        long alignedSizeLong = (byteCountLong + 255L) & ~255L;
        if ((long)cursor + alignedSizeLong > CapacityBytes)
        {
            throw new InvalidOperationException(
                $"D3D12 upload ring '{Name}' exhausted ({cursor}/{CapacityBytes} bytes used, requested {alignedSizeLong} bytes).");
        }

        int byteCount = (int)byteCountLong;
        int size = (int)alignedSizeLong;
        var offset = cursor;
        if (byteCount > 0)
        {
            MemoryMarshal.AsBytes(values).CopyTo(new Span<byte>(mapped + offset, byteCount));
        }

        cursor += size;
        return new D3D12UploadAllocation(GpuVirtualAddress + (ulong)offset, (uint)size, offset, byteCount);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        resource.Unmap(0, null);
        resource.Dispose();
    }

    private static int Align256(int value) => checked((value + 255) & ~255);
}

public readonly record struct D3D12UploadAllocation(
    ulong GpuVirtualAddress,
    uint SizeInBytes,
    int OffsetBytes = 0,
    int DataBytes = 0);
