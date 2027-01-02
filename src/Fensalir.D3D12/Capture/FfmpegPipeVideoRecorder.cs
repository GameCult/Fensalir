using System.Diagnostics;
using System.Globalization;

namespace Fensalir.D3D12.Capture;

/// <summary>
/// Deterministic frame-by-frame raw pixel pipe encoder into <c>ffmpeg</c>
/// (<c>libx264 -preset medium -crf 16 -pix_fmt yuv420p</c>, optional audio mux via <c>aac 320k</c>).
/// Asynchronously drains <c>StandardError</c> into a log file to prevent pipe deadlock,
/// logs progress every 60 frames, and optionally writes milestone PNG keyframes via <see cref="PngImageWriter"/>.
/// </summary>
public sealed class FfmpegPipeVideoRecorder : IDisposable
{
    private static readonly TimeSpan DefaultFinishTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan DefaultStderrDrainTimeout = TimeSpan.FromSeconds(10);

    private readonly FfmpegVideoOptions _options;
    private readonly string _outputPath;
    private readonly string _logPath;
    private readonly string? _keyframesDir;
    private readonly int _bpp;
    private readonly int _rowBytes;
    private readonly int _expectedFrameBytes;
    private readonly bool _leavePipeOpen;
    private readonly Stopwatch _wallClock = new();

    private Process? _process;
    private Stream? _stdin;
    private Task? _stderrDrainTask;
    private byte[]? _rowScratch;
    private int _framesWritten;
    private bool _finished;
    private bool _aborted;
    private bool _disposed;

    public FfmpegPipeVideoRecorder(FfmpegVideoOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _outputPath = Path.GetFullPath(options.OutputPath);
        _logPath = string.IsNullOrWhiteSpace(options.LogPath)
            ? _outputPath + ".ffmpeg.log"
            : Path.GetFullPath(options.LogPath);
        _keyframesDir = string.IsNullOrWhiteSpace(options.KeyframesDir)
            ? null
            : Path.GetFullPath(options.KeyframesDir);
        _bpp = options.PixelFormat.BytesPerPixel();
        _rowBytes = checked(options.Width * _bpp);
        _expectedFrameBytes = checked(_rowBytes * options.Height);
        _leavePipeOpen = false;

        bool hasAudio = ResolveAudioAvailability(options);
        IReadOnlyList<string> args = BuildFfmpegArguments(options, hasAudio);

        CreateDirectoryForFile(_outputPath);
        CreateDirectoryForFile(_logPath);
        if (!string.IsNullOrWhiteSpace(_keyframesDir))
        {
            Directory.CreateDirectory(_keyframesDir);
        }

        var psi = new ProcessStartInfo
        {
            FileName = options.FfmpegExecutable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        _process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{options.FfmpegExecutable}'. Ensure ffmpeg is on PATH.");

        try
        {
            _stdin = _process.StandardInput.BaseStream;

            Stream stderrStream = _process.StandardError.BaseStream;
            string logPath = _logPath;
            Action<string>? onLog = _options.OnLog;
            _stderrDrainTask = Task.Run(() => DrainStderrAsync(stderrStream, logPath, onLog));

            _wallClock.Start();
            Log(
                $"CAPTURE_RECORDER_STARTED: out='{_outputPath}' {Width}x{Height}@{Fps}fps " +
                $"pixFmt={PixelFormat.ToFfmpegPixFmt()} totalFrames={TotalFrames} " +
                $"audio={(hasAudio ? options.AudioPath : "none")} log='{_logPath}'");
        }
        catch
        {
            if (_stdin is not null)
            {
                try { _stdin.Dispose(); } catch { }
                _stdin = null;
            }

            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch { }

            try { _process.Dispose(); } catch { }
            _process = null;
            throw;
        }
    }

    internal FfmpegPipeVideoRecorder(FfmpegVideoOptions options, Stream pipeStream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(pipeStream);
        if (!pipeStream.CanWrite)
        {
            throw new ArgumentException("Pipe stream must be writable.", nameof(pipeStream));
        }

        _options = options;
        _outputPath = Path.GetFullPath(options.OutputPath);
        _logPath = string.IsNullOrWhiteSpace(options.LogPath)
            ? _outputPath + ".ffmpeg.log"
            : Path.GetFullPath(options.LogPath);
        _keyframesDir = string.IsNullOrWhiteSpace(options.KeyframesDir)
            ? null
            : Path.GetFullPath(options.KeyframesDir);
        _bpp = options.PixelFormat.BytesPerPixel();
        _rowBytes = checked(options.Width * _bpp);
        _expectedFrameBytes = checked(_rowBytes * options.Height);
        _leavePipeOpen = leaveOpen;
        _stdin = pipeStream;

        if (!string.IsNullOrWhiteSpace(_keyframesDir))
        {
            Directory.CreateDirectory(_keyframesDir);
        }

        _wallClock.Start();
    }

    public int Width => _options.Width;
    public int Height => _options.Height;
    public int Fps => _options.Fps;
    public CapturePixelFormat PixelFormat => _options.PixelFormat;
    public int TotalFrames => _options.TotalFrames;
    public int FramesWritten => _framesWritten;
    public string OutputPath => _outputPath;
    public string LogPath => _logPath;
    public bool HasFailed { get; private set; }
    public string? LastError { get; private set; }
    public int? ExitCode { get; private set; }

    public static IReadOnlyList<string> BuildFfmpegArguments(FfmpegVideoOptions options, bool includeAudio)
    {
        ArgumentNullException.ThrowIfNull(options);

        var args = new List<string>(28)
        {
            "-y",
            "-f", "rawvideo",
            "-pix_fmt", options.PixelFormat.ToFfmpegPixFmt(),
            "-s", $"{options.Width}x{options.Height}",
            "-r", options.Fps.ToString(CultureInfo.InvariantCulture),
            "-i", "pipe:0",
        };

        if (includeAudio)
        {
            if (string.IsNullOrWhiteSpace(options.AudioPath))
            {
                throw new ArgumentException("AudioPath must be specified when includeAudio is true.", nameof(options));
            }

            if (options.AudioSeekSec > 0.001f)
            {
                args.Add("-ss");
                args.Add(options.AudioSeekSec.ToString("F4", CultureInfo.InvariantCulture));
            }

            args.Add("-i");
            args.Add(Path.GetFullPath(options.AudioPath));
        }

        args.Add("-c:v");
        args.Add("libx264");
        args.Add("-preset");
        args.Add(options.Preset);
        args.Add("-crf");
        args.Add(options.Crf.ToString(CultureInfo.InvariantCulture));
        args.Add("-pix_fmt");
        args.Add("yuv420p");

        if (includeAudio)
        {
            args.Add("-c:a");
            args.Add("aac");
            args.Add("-b:a");
            args.Add(options.AudioBitrate);
            args.Add("-shortest");
        }

        args.Add("-movflags");
        args.Add("+faststart");
        args.Add(Path.GetFullPath(options.OutputPath));

        return args;
    }

    public bool WriteFrame(ReadOnlySpan<byte> tightlyPacked, CaptureFrameMeta meta = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (tightlyPacked.Length != _expectedFrameBytes)
        {
            throw new ArgumentException(
                $"Expected tightly packed frame of {_expectedFrameBytes} bytes ({Width}x{Height} {PixelFormat}), got {tightlyPacked.Length} bytes.",
                nameof(tightlyPacked));
        }

        if (_finished || _aborted || HasFailed || _stdin is null)
        {
            return false;
        }

        if (_process is { HasExited: true })
        {
            int exitedCode = _process.ExitCode;
            ExitCode ??= exitedCode;
            HasFailed = true;
            LastError = $"ffmpeg exited prematurely (code {exitedCode}) before frame {_framesWritten}.";
            Log($"[Capture] Error: {LastError}");
            return false;
        }

        string? kfPath = null;
        if (!string.IsNullOrWhiteSpace(meta.KeyframeFileName) && !string.IsNullOrWhiteSpace(_keyframesDir))
        {
            kfPath = ResolveSafeKeyframePath(_keyframesDir, meta.KeyframeFileName);
        }

        if (kfPath is not null)
        {
            try
            {
                SaveKeyframePng(kfPath, tightlyPacked, meta);
            }
            catch (Exception ex)
            {
                Log($"[Capture] Warning: Failed to save milestone PNG keyframe '{kfPath}': {ex.Message}");
            }
        }

        try
        {
            _stdin.Write(tightlyPacked);
            _framesWritten++;
            LogProgressIfNeeded(meta);
            return true;
        }
        catch (Exception ex)
        {
            HasFailed = true;
            LastError = $"Pipe write failed at frame {_framesWritten}: {ex.Message}";
            Log($"[Capture] Error: {LastError}");
            return false;
        }
    }

    public void WritePitchedFrame(in CapturedFrame frame) =>
        _ = TryWritePitchedFrame(in frame);

    public bool TryWritePitchedFrame(in CapturedFrame frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (frame.Width != Width || frame.Height != Height)
        {
            throw new ArgumentException(
                $"Captured frame dimensions ({frame.Width}x{frame.Height}) do not match recorder dimensions ({Width}x{Height}).",
                nameof(frame));
        }

        if (frame.PixelFormat != PixelFormat)
        {
            throw new ArgumentException(
                $"Captured frame pixel format ({frame.PixelFormat}) does not match recorder format ({PixelFormat}).",
                nameof(frame));
        }

        if (frame.RowPitchBytes < _rowBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frame),
                frame.RowPitchBytes,
                $"Captured frame row pitch ({frame.RowPitchBytes}) is smaller than packed row bytes ({_rowBytes}).");
        }

        long minRequiredBytes = (long)frame.RowPitchBytes * (Height - 1) + _rowBytes;
        if (frame.PitchedBytes.Length < minRequiredBytes)
        {
            throw new ArgumentException(
                $"Captured frame buffer length ({frame.PitchedBytes.Length}) is smaller than required ({minRequiredBytes}).",
                nameof(frame));
        }

        if (_finished || _aborted || HasFailed || _stdin is null)
        {
            return false;
        }

        if (_process is { HasExited: true })
        {
            int exitedCode = _process.ExitCode;
            ExitCode ??= exitedCode;
            HasFailed = true;
            LastError = $"ffmpeg exited prematurely (code {exitedCode}) before frame {_framesWritten}.";
            Log($"[Capture] Error: {LastError}");
            return false;
        }

        if (frame.RowPitchBytes == _rowBytes)
        {
            return WriteFrame(frame.PitchedBytes[.._expectedFrameBytes], frame.Meta);
        }

        _rowScratch ??= GC.AllocateUninitializedArray<byte>(_expectedFrameBytes);
        PixelRowPacker.UnpadRows(frame.PitchedBytes, frame.RowPitchBytes, Width, Height, _bpp, _rowScratch);
        return WriteFrame(_rowScratch, frame.Meta);
    }

    public void Abort()
    {
        if (_aborted)
        {
            return;
        }

        _aborted = true;
        _finished = true;
        HasFailed = true;
        LastError ??= "Capture aborted.";

        if (_stdin is not null)
        {
            if (!_leavePipeOpen)
            {
                try
                {
                    _stdin.Dispose();
                }
                catch
                {
                    // Ignore pipe close errors during abort.
                }
            }

            _stdin = null;
        }

        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }

                _process.WaitForExit(2_000);
                if (_process.HasExited)
                {
                    ExitCode ??= _process.ExitCode;
                }
            }
            catch (Exception ex)
            {
                SafeLog(_options.OnLog, $"[Capture] Warning: Error aborting ffmpeg process: {ex.Message}");
            }
        }

        ExitCode ??= -1;

        if (_stderrDrainTask is not null)
        {
            try
            {
                _stderrDrainTask.Wait(2_000);
            }
            catch
            {
                // Ignore stderr drain timeout/exceptions during abort.
            }
        }

        _wallClock.Stop();
    }

    public int Finish()
    {
        if (_finished)
        {
            return ExitCode ?? (HasFailed ? -1 : 0);
        }

        _finished = true;

        if (_stdin is not null)
        {
            try
            {
                try
                {
                    _stdin.Flush();
                }
                catch (Exception ex)
                {
                    Log($"[Capture] Warning: Error flushing ffmpeg stdin: {ex.Message}");
                }
            }
            finally
            {
                if (!_leavePipeOpen)
                {
                    try
                    {
                        _stdin.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Log($"[Capture] Warning: Error disposing ffmpeg stdin: {ex.Message}");
                    }
                }

                _stdin = null;
            }
        }

        int exitCode = HasFailed ? -1 : 0;
        if (_process is not null)
        {
            exitCode = -1;
            int finishTimeoutMs = ToPositiveMilliseconds(_options.FinishTimeout ?? DefaultFinishTimeout);
            try
            {
                if (!_process.WaitForExit(finishTimeoutMs))
                {
                    Log($"[Capture] Error: ffmpeg did not exit within {finishTimeoutMs} ms; killing process.");
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(5_000);
                }

                exitCode = _process.ExitCode;
            }
            catch (Exception ex)
            {
                Log($"[Capture] Error waiting for ffmpeg exit: {ex.Message}");
            }
        }

        if (_stderrDrainTask is not null)
        {
            int stderrTimeoutMs = ToPositiveMilliseconds(_options.StderrDrainTimeout ?? DefaultStderrDrainTimeout);
            try
            {
                if (!_stderrDrainTask.Wait(stderrTimeoutMs))
                {
                    Log($"[Capture] Warning: ffmpeg stderr drain did not complete within {stderrTimeoutMs} ms.");
                }
            }
            catch (Exception ex)
            {
                Log($"[Capture] Warning: Error awaiting ffmpeg stderr drain: {ex.Message}");
            }
        }

        _wallClock.Stop();
        if (_process is not null)
        {
            long sizeBytes = File.Exists(_outputPath) ? new FileInfo(_outputPath).Length : 0L;
            Log(
                $"CAPTURE_RECORDER_FINISHED: exit={exitCode} frames={_framesWritten}/{TotalFrames} " +
                $"size={(sizeBytes / (1024.0 * 1024.0)):F2}MiB wall={_wallClock.Elapsed.TotalSeconds:F1}s " +
                $"out='{_outputPath}' log='{_logPath}'");
        }

        if (exitCode != 0 && !HasFailed)
        {
            HasFailed = true;
            LastError = $"ffmpeg exited with code {exitCode}. Inspect '{_logPath}'.";
        }

        ExitCode = exitCode;
        return exitCode;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (!_finished)
        {
            if (HasFailed || _aborted)
            {
                Abort();
            }
            else
            {
                Finish();
            }
        }

        _disposed = true;
        _process?.Dispose();
        _process = null;
    }

    private bool ResolveAudioAvailability(FfmpegVideoOptions options)
    {
        bool hasAudioPath = !string.IsNullOrWhiteSpace(options.AudioPath);
        if (!hasAudioPath)
        {
            if (options.RequireAudio)
            {
                throw new ArgumentException("RequireAudio is true, but AudioPath was not provided.", nameof(options));
            }

            return false;
        }

        if (File.Exists(options.AudioPath))
        {
            return true;
        }

        if (options.RequireAudio)
        {
            throw new FileNotFoundException($"Required audio file not found: '{options.AudioPath}'.", options.AudioPath);
        }

        Log($"[Capture] Warning: Audio file '{options.AudioPath}' not found; encoding video without audio track.");
        return false;
    }

    private void SaveKeyframePng(string kfPath, ReadOnlySpan<byte> tightlyPacked, in CaptureFrameMeta meta)
    {
        switch (PixelFormat)
        {
            case CapturePixelFormat.Bgra8:
                PngImageWriter.WriteBgra(kfPath, Width, Height, tightlyPacked);
                break;
            case CapturePixelFormat.Rgba8:
                PngImageWriter.WriteRgba(kfPath, Width, Height, tightlyPacked);
                break;
            case CapturePixelFormat.Rgb24:
                Log($"[Capture] Warning: Skipping milestone PNG keyframe '{kfPath}' because PngImageWriter supports 4-channel Bgra8/Rgba8 only.");
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(PixelFormat), PixelFormat, "Unsupported pixel format.");
        }

        Log($"CAPTURE_KEYFRAME: frame={meta.FrameIndex} t={meta.TimeSec:F2}s scale={meta.SimTimeScale:F3} path='{kfPath}'");
    }

    private void LogProgressIfNeeded(in CaptureFrameMeta meta)
    {
        bool isMilestone = (_framesWritten % 60 == 0) || (TotalFrames > 0 && _framesWritten == TotalFrames);
        if (!isMilestone)
        {
            return;
        }

        double elapsedSec = Math.Max(0.001, _wallClock.Elapsed.TotalSeconds);
        double encFps = _framesWritten / elapsedSec;
        if (TotalFrames > 0)
        {
            double etaSec = Math.Max(0.0, (TotalFrames - _framesWritten) / Math.Max(0.01, encFps));
            Log(
                $"CAPTURE_PROGRESS: frame={_framesWritten}/{TotalFrames} " +
                $"({(100.0 * _framesWritten / TotalFrames):F1}%) t={meta.TimeSec:F2}s " +
                $"simScale={meta.SimTimeScale:F3} rate={encFps:F1}fps elapsed={elapsedSec:F1}s eta={etaSec:F1}s");
        }
        else
        {
            Log(
                $"CAPTURE_PROGRESS: frame={_framesWritten} t={meta.TimeSec:F2}s " +
                $"simScale={meta.SimTimeScale:F3} rate={encFps:F1}fps elapsed={elapsedSec:F1}s");
        }
    }

    internal static async Task DrainStderrAsync(Stream stderrStream, string logPath, Action<string>? log)
    {
        FileStream? logFile = null;
        try
        {
            try
            {
                logFile = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            }
            catch (Exception ex)
            {
                SafeLog(log, $"[Capture] Warning: ffmpeg stderr log drain error: {ex.Message}");
            }

            byte[] buffer = new byte[8192];
            while (true)
            {
                int bytesRead;
                try
                {
                    bytesRead = await stderrStream.ReadAsync(buffer).ConfigureAwait(false);
                }
                catch (Exception readEx)
                {
                    SafeLog(log, $"[Capture] Warning: ffmpeg stderr read error: {readEx.Message}");
                    break;
                }

                if (bytesRead <= 0)
                {
                    break;
                }

                if (logFile is not null)
                {
                    try
                    {
                        await logFile.WriteAsync(buffer.AsMemory(0, bytesRead)).ConfigureAwait(false);
                    }
                    catch (Exception writeEx)
                    {
                        SafeLog(log, $"[Capture] Warning: ffmpeg stderr log drain error: {writeEx.Message}");
                        try
                        {
                            await logFile.DisposeAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                            // Ignore dispose errors on broken log stream.
                        }

                        logFile = null;
                    }
                }
            }

            if (logFile is not null)
            {
                try
                {
                    await logFile.FlushAsync().ConfigureAwait(false);
                }
                catch (Exception flushEx)
                {
                    SafeLog(log, $"[Capture] Warning: ffmpeg stderr log drain error: {flushEx.Message}");
                }
            }
        }
        finally
        {
            if (logFile is not null)
            {
                try
                {
                    await logFile.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Ignore dispose errors on stderr log file.
                }
            }
        }
    }

    private static void SafeLog(Action<string>? log, string message)
    {
        if (log is null)
        {
            return;
        }

        try
        {
            log(message);
        }
        catch
        {
            // Never let log callback failures deadlock or crash stderr draining / abort.
        }
    }

    private void Log(string message) => _options.OnLog?.Invoke(message);

    private static string ResolveSafeKeyframePath(string keyframesDir, string keyframeFileName)
    {
        if (Path.IsPathRooted(keyframeFileName))
        {
            throw new ArgumentException(
                $"KeyframeFileName must be relative to KeyframesDir, got rooted path '{keyframeFileName}'.",
                nameof(keyframeFileName));
        }

        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(keyframesDir))
            + Path.DirectorySeparatorChar;
        string fullPath = Path.GetFullPath(Path.Combine(keyframesDir, keyframeFileName));
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!fullPath.StartsWith(normalizedRoot, comparison))
        {
            throw new ArgumentException(
                $"KeyframeFileName '{keyframeFileName}' escapes KeyframesDir.",
                nameof(keyframeFileName));
        }

        return fullPath;
    }

    private static void CreateDirectoryForFile(string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    private static int ToPositiveMilliseconds(TimeSpan timeout)
    {
        double ms = timeout.TotalMilliseconds;
        if (ms <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout must be > TimeSpan.Zero.");
        }

        return ms >= int.MaxValue ? int.MaxValue : (int)Math.Ceiling(ms);
    }
}
