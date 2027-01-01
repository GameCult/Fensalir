namespace Fensalir.D3D12.Capture;

/// <summary>
/// Raw uncompressed pixel formats accepted by <see cref="FfmpegPipeVideoRecorder"/>.
/// </summary>
public enum CapturePixelFormat
{
    /// <summary>4 bytes/pixel, matches <c>DXGI_FORMAT_B8G8R8A8_UNORM</c> (<c>-pix_fmt bgra</c>).</summary>
    Bgra8,

    /// <summary>4 bytes/pixel, matches <c>DXGI_FORMAT_R8G8B8A8_UNORM</c> (<c>-pix_fmt rgba</c>).</summary>
    Rgba8,

    /// <summary>3 bytes/pixel tightly packed RGB (<c>-pix_fmt rgb24</c>).</summary>
    Rgb24,
}

public static class CapturePixelFormatExtensions
{
    public static string ToFfmpegPixFmt(this CapturePixelFormat format) => format switch
    {
        CapturePixelFormat.Bgra8 => "bgra",
        CapturePixelFormat.Rgba8 => "rgba",
        CapturePixelFormat.Rgb24 => "rgb24",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported capture pixel format."),
    };

    public static int BytesPerPixel(this CapturePixelFormat format) => format switch
    {
        CapturePixelFormat.Bgra8 => 4,
        CapturePixelFormat.Rgba8 => 4,
        CapturePixelFormat.Rgb24 => 3,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported capture pixel format."),
    };
}

/// <summary>
/// Per-frame metadata carried across the asynchronous GPU readback ring so delayed
/// slots emit accurate timestamps, time scales, and milestone PNG filenames.
/// </summary>
public readonly record struct CaptureFrameMeta(
    ulong FrameIndex,
    float TimeSec = 0f,
    float SimTimeScale = 1f,
    string? KeyframeFileName = null);

/// <summary>
/// Token returned by <see cref="GpuFrameReadbackRing.TryRecordCapture"/> that must be
/// passed to <see cref="GpuFrameReadbackRing.MarkSubmitted"/> after the command list
/// is executed on the target command queue.
/// </summary>
public readonly record struct ReadbackTicket(int SlotIndex, uint Generation);

/// <summary>
/// Transient view over mapped readback memory. Must never escape the
/// <see cref="CapturedFrameHandler"/> callback because the underlying buffer is
/// unmapped immediately when the handler returns.
/// </summary>
public readonly ref struct CapturedFrame
{
    public CapturedFrame(
        int width,
        int height,
        CapturePixelFormat pixelFormat,
        int rowPitchBytes,
        ReadOnlySpan<byte> pitchedBytes,
        CaptureFrameMeta meta)
    {
        Width = width;
        Height = height;
        PixelFormat = pixelFormat;
        RowPitchBytes = rowPitchBytes;
        PitchedBytes = pitchedBytes;
        Meta = meta;
    }

    public int Width { get; }
    public int Height { get; }
    public CapturePixelFormat PixelFormat { get; }
    public int RowPitchBytes { get; }
    public ReadOnlySpan<byte> PitchedBytes { get; }
    public CaptureFrameMeta Meta { get; }
}

/// <summary>
/// Callback invoked synchronously while a readback slot is mapped for CPU consumption.
/// </summary>
public delegate void CapturedFrameHandler(in CapturedFrame frame);

/// <summary>
/// Validated configuration for <see cref="FfmpegPipeVideoRecorder"/>.
/// </summary>
public sealed record FfmpegVideoOptions
{
    private string _outputPath;
    private int _width;
    private int _height;
    private int _fps;
    private CapturePixelFormat _pixelFormat;
    private int _totalFrames;
    private float _audioSeekSec;
    private string _preset;
    private int _crf;
    private string _audioBitrate;
    private string _ffmpegExecutable;
    private TimeSpan? _finishTimeout;
    private TimeSpan? _stderrDrainTimeout;

    public FfmpegVideoOptions(
        string OutputPath,
        int Width,
        int Height,
        int Fps = 60,
        CapturePixelFormat PixelFormat = CapturePixelFormat.Bgra8,
        int TotalFrames = 0,
        string? AudioPath = null,
        float AudioSeekSec = 0f,
        bool RequireAudio = false,
        string Preset = "medium",
        int Crf = 16,
        string AudioBitrate = "320k",
        string? KeyframesDir = null,
        string FfmpegExecutable = "ffmpeg",
        string? LogPath = null,
        TimeSpan? FinishTimeout = null,
        TimeSpan? StderrDrainTimeout = null,
        Action<string>? OnLog = null)
    {
        _outputPath = ValidateNonEmpty(OutputPath, nameof(OutputPath));
        _width = ValidateEvenDimension(Width, nameof(Width));
        _height = ValidateEvenDimension(Height, nameof(Height));
        _fps = ValidateRange(Fps, 1, 240, nameof(Fps));
        _pixelFormat = ValidatePixelFormat(PixelFormat);
        _totalFrames = ValidateNonNegative(TotalFrames, nameof(TotalFrames));
        this.AudioPath = AudioPath;
        _audioSeekSec = ValidateAudioSeek(AudioSeekSec);
        this.RequireAudio = RequireAudio;
        _preset = ValidateNonEmpty(Preset, nameof(Preset));
        _crf = ValidateRange(Crf, 0, 51, nameof(Crf));
        _audioBitrate = ValidateNonEmpty(AudioBitrate, nameof(AudioBitrate));
        this.KeyframesDir = KeyframesDir;
        _ffmpegExecutable = ValidateNonEmpty(FfmpegExecutable, nameof(FfmpegExecutable));
        this.LogPath = LogPath;
        _finishTimeout = ValidatePositiveTimeout(FinishTimeout, nameof(FinishTimeout));
        _stderrDrainTimeout = ValidatePositiveTimeout(StderrDrainTimeout, nameof(StderrDrainTimeout));
        this.OnLog = OnLog;
    }

    public string OutputPath
    {
        get => _outputPath;
        init => _outputPath = ValidateNonEmpty(value, nameof(OutputPath));
    }

    public int Width
    {
        get => _width;
        init => _width = ValidateEvenDimension(value, nameof(Width));
    }

    public int Height
    {
        get => _height;
        init => _height = ValidateEvenDimension(value, nameof(Height));
    }

    public int Fps
    {
        get => _fps;
        init => _fps = ValidateRange(value, 1, 240, nameof(Fps));
    }

    public CapturePixelFormat PixelFormat
    {
        get => _pixelFormat;
        init => _pixelFormat = ValidatePixelFormat(value);
    }

    public int TotalFrames
    {
        get => _totalFrames;
        init => _totalFrames = ValidateNonNegative(value, nameof(TotalFrames));
    }

    public string? AudioPath { get; init; }

    public float AudioSeekSec
    {
        get => _audioSeekSec;
        init => _audioSeekSec = ValidateAudioSeek(value);
    }

    public bool RequireAudio { get; init; }

    public string Preset
    {
        get => _preset;
        init => _preset = ValidateNonEmpty(value, nameof(Preset));
    }

    public int Crf
    {
        get => _crf;
        init => _crf = ValidateRange(value, 0, 51, nameof(Crf));
    }

    public string AudioBitrate
    {
        get => _audioBitrate;
        init => _audioBitrate = ValidateNonEmpty(value, nameof(AudioBitrate));
    }

    public string? KeyframesDir { get; init; }

    public string FfmpegExecutable
    {
        get => _ffmpegExecutable;
        init => _ffmpegExecutable = ValidateNonEmpty(value, nameof(FfmpegExecutable));
    }

    public string? LogPath { get; init; }

    public TimeSpan? FinishTimeout
    {
        get => _finishTimeout;
        init => _finishTimeout = ValidatePositiveTimeout(value, nameof(FinishTimeout));
    }

    public TimeSpan? StderrDrainTimeout
    {
        get => _stderrDrainTimeout;
        init => _stderrDrainTimeout = ValidatePositiveTimeout(value, nameof(StderrDrainTimeout));
    }

    /// <summary>
    /// Optional diagnostic log callback. Note: may be invoked concurrently from the background
    /// ffmpeg stderr drain thread, so callers must provide a thread-safe delegate.
    /// </summary>
    public Action<string>? OnLog { get; init; }

    private static string ValidateNonEmpty(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{paramName} cannot be null or whitespace.", paramName);
        }

        return value;
    }

    private static int ValidateEvenDimension(int value, string paramName)
    {
        if (value < 16 || (value & 1) != 0)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value,
                $"{paramName} must be an even integer >= 16 for YUV420p encoding.");
        }

        return value;
    }

    private static int ValidateRange(int value, int min, int max, string paramName)
    {
        if (value < min || value > max)
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} must be in [{min}, {max}].");
        }

        return value;
    }

    private static int ValidateNonNegative(int value, string paramName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} cannot be negative.");
        }

        return value;
    }

    private static float ValidateAudioSeek(float value)
    {
        if (!float.IsFinite(value) || value < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(AudioSeekSec), value, "AudioSeekSec must be finite and >= 0.");
        }

        return value;
    }

    private static CapturePixelFormat ValidatePixelFormat(CapturePixelFormat value)
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(nameof(PixelFormat), value, "Unsupported capture pixel format.");
        }

        return value;
    }

    private static TimeSpan? ValidatePositiveTimeout(TimeSpan? value, string paramName)
    {
        if (value is { } ts && ts <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} must be greater than TimeSpan.Zero.");
        }

        return value;
    }
}

/// <summary>
/// Helpers for D3D12 256-byte row-pitch alignment and stripping row padding into tightly packed frames.
/// </summary>
public static class PixelRowPacker
{
    public const ulong D3D12TextureDataPitchAlignment = 256UL;

    public static ulong Align256(ulong bytes) => (bytes + 255UL) & ~255UL;

    public static void UnpadRows(
        ReadOnlySpan<byte> pitched,
        int rowPitchBytes,
        int width,
        int height,
        int bpp,
        Span<byte> dst)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
        }

        if (bpp <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bpp), bpp, "Bytes per pixel must be positive.");
        }

        long rowBytesLong = (long)width * bpp;
        if (rowBytesLong > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Row byte size exceeds Int32.MaxValue.");
        }

        int rowBytes = (int)rowBytesLong;
        if (rowPitchBytes < rowBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rowPitchBytes),
                rowPitchBytes,
                $"Row pitch ({rowPitchBytes}) must be >= unpadded row byte size ({rowBytes}).");
        }

        long requiredSrcLong = (long)rowPitchBytes * (height - 1) + rowBytesLong;
        if (requiredSrcLong > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(rowPitchBytes), "Pitched frame size exceeds Int32.MaxValue.");
        }

        long requiredDstLong = rowBytesLong * height;
        if (requiredDstLong > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(height), "Destination frame size exceeds Int32.MaxValue.");
        }

        if (pitched.Length < (int)requiredSrcLong)
        {
            throw new ArgumentException(
                $"Pitched buffer length ({pitched.Length}) is smaller than required ({requiredSrcLong}).",
                nameof(pitched));
        }

        if (dst.Length < (int)requiredDstLong)
        {
            throw new ArgumentException(
                $"Destination buffer length ({dst.Length}) is smaller than required ({requiredDstLong}).",
                nameof(dst));
        }

        if (rowPitchBytes == rowBytes)
        {
            pitched[..(int)requiredDstLong].CopyTo(dst);
            return;
        }

        for (int y = 0; y < height; y++)
        {
            pitched.Slice(y * rowPitchBytes, rowBytes).CopyTo(dst.Slice(y * rowBytes, rowBytes));
        }
    }
}
