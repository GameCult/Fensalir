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
    private readonly object _stateLock = new();

    private Process? _process;
    private Stream? _stdin;
    private Task? _stderrDrainTask;
    private byte[]? _rowScratch;
    private int _framesWritten;
    private int _activeWrites;
    private bool _finishing;
    private bool _aborting;
    private bool _teardownInProgress;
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
        catch (Exception ex)
        {
            SafeLog(options.OnLog, $"[Capture] Warning: Failed during ffmpeg recorder startup: {ex.Message}");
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

                _process.WaitForExit(1_000);
            }
            catch { }

            if (_stderrDrainTask is not null)
            {
                try { _stderrDrainTask.Wait(1_000); } catch { }
            }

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
        if (tightlyPacked.Length != _expectedFrameBytes)
        {
            throw new ArgumentException(
                $"Expected tightly packed frame of {_expectedFrameBytes} bytes ({Width}x{Height} {PixelFormat}), got {tightlyPacked.Length} bytes.",
                nameof(tightlyPacked));
        }

        Stream stdin;
        string? prematureExitLog = null;
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_finished || _finishing || _aborted || _aborting || HasFailed || _stdin is null)
            {
                return false;
            }

            if (_process is { HasExited: true })
            {
                int exitedCode = _process.ExitCode;
                ExitCode ??= exitedCode;
                HasFailed = true;
                LastError = $"ffmpeg exited prematurely (code {exitedCode}) before frame {_framesWritten}.";
                prematureExitLog = $"[Capture] Error: {LastError}";
                stdin = null!;
            }
            else
            {
                _activeWrites++;
                stdin = _stdin;
            }
        }

        if (prematureExitLog is not null)
        {
            Log(prematureExitLog);
            return false;
        }

        try
        {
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
                stdin.Write(tightlyPacked);
                int writtenCount;
                lock (_stateLock)
                {
                    writtenCount = ++_framesWritten;
                }

                LogProgressIfNeeded(meta, writtenCount);
                return true;
            }
            catch (Exception ex)
            {
                string? errorLog = null;
                lock (_stateLock)
                {
                    if (!_aborted && !_aborting)
                    {
                        HasFailed = true;
                        LastError ??= $"Pipe write failed at frame {_framesWritten}: {ex.Message}";
                        errorLog = $"[Capture] Error: {LastError}";
                    }
                }

                if (errorLog is not null)
                {
                    Log(errorLog);
                }

                return false;
            }
        }
        finally
        {
            lock (_stateLock)
            {
                _activeWrites--;
                if (_activeWrites == 0)
                {
                    Monitor.PulseAll(_stateLock);
                }
            }
        }
    }

    public void WritePitchedFrame(in CapturedFrame frame) =>
        _ = TryWritePitchedFrame(in frame);

    public bool TryWritePitchedFrame(in CapturedFrame frame)
    {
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

        string? prematureExitLog = null;
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_finished || _finishing || _aborted || _aborting || HasFailed || _stdin is null)
            {
                return false;
            }

            if (_process is { HasExited: true })
            {
                int exitedCode = _process.ExitCode;
                ExitCode ??= exitedCode;
                HasFailed = true;
                LastError = $"ffmpeg exited prematurely (code {exitedCode}) before frame {_framesWritten}.";
                prematureExitLog = $"[Capture] Error: {LastError}";
            }
        }

        if (prematureExitLog is not null)
        {
            Log(prematureExitLog);
            return false;
        }

        if (frame.RowPitchBytes == _rowBytes)
        {
            return WriteFrame(frame.PitchedBytes[.._expectedFrameBytes], frame.Meta);
        }

        byte[] scratch = Interlocked.Exchange(ref _rowScratch, null)
            ?? GC.AllocateUninitializedArray<byte>(_expectedFrameBytes);
        try
        {
            PixelRowPacker.UnpadRows(frame.PitchedBytes, frame.RowPitchBytes, Width, Height, _bpp, scratch);
            return WriteFrame(scratch, frame.Meta);
        }
        finally
        {
            Interlocked.CompareExchange(ref _rowScratch, scratch, null);
        }
    }

    public void Abort()
    {
        Stream? stdinToClose;
        Process? processToKill;
        Task? stderrTask;
        bool ownsTeardown;

        lock (_stateLock)
        {
            if (_finished)
            {
                return;
            }

            if (_aborting)
            {
                while (_teardownInProgress || !_finished)
                {
                    Monitor.Wait(_stateLock);
                }

                return;
            }

            _aborting = true;
            _aborted = true;
            HasFailed = true;
            LastError ??= "Capture aborted.";

            stdinToClose = _stdin;
            _stdin = null;
            processToKill = _process;
            stderrTask = _stderrDrainTask;

            ownsTeardown = !_teardownInProgress;
            if (ownsTeardown)
            {
                _teardownInProgress = true;
            }
        }

        // Unblock any blocked pipe write or WaitForExit immediately outside _stateLock.
        if (stdinToClose is not null && !_leavePipeOpen)
        {
            try
            {
                stdinToClose.Dispose();
            }
            catch
            {
                // Ignore pipe close errors during abort.
            }
        }

        if (processToKill is not null)
        {
            try
            {
                if (!processToKill.HasExited)
                {
                    processToKill.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex)
            {
                SafeLog(_options.OnLog, $"[Capture] Warning: Error killing ffmpeg process during abort: {ex.Message}");
            }
        }

        if (!ownsTeardown)
        {
            lock (_stateLock)
            {
                while (_teardownInProgress || !_finished)
                {
                    Monitor.Wait(_stateLock);
                }
            }

            return;
        }

        int? killedExitCode = null;
        try
        {
            if (processToKill is not null)
            {
                try
                {
                    processToKill.WaitForExit(2_000);
                    if (processToKill.HasExited)
                    {
                        killedExitCode = processToKill.ExitCode;
                    }
                }
                catch (Exception ex)
                {
                    SafeLog(_options.OnLog, $"[Capture] Warning: Error waiting for aborted ffmpeg process: {ex.Message}");
                }
            }

            if (stderrTask is not null)
            {
                try
                {
                    stderrTask.Wait(2_000);
                }
                catch
                {
                    // Ignore stderr drain timeout/exceptions during abort.
                }
            }

            _wallClock.Stop();
        }
        finally
        {
            lock (_stateLock)
            {
                ExitCode ??= killedExitCode ?? -1;
                _finished = true;
                _teardownInProgress = false;
                Monitor.PulseAll(_stateLock);
            }
        }
    }

    public int Finish()
    {
        Stream? stdinToClose;
        Process? processToWait;
        Task? stderrTask;
        bool hadFailedBeforeFinish;

        lock (_stateLock)
        {
            if (_finished)
            {
                return ExitCode ?? (HasFailed ? -1 : 0);
            }

            if (_finishing || _aborting || _teardownInProgress)
            {
                while (_teardownInProgress || !_finished)
                {
                    Monitor.Wait(_stateLock);
                }

                return ExitCode ?? (HasFailed ? -1 : 0);
            }

            _finishing = true;
            _teardownInProgress = true;
            while (_activeWrites > 0 && !_aborted && !_aborting)
            {
                Monitor.Wait(_stateLock);
            }

            stdinToClose = _stdin;
            _stdin = null;
            processToWait = _process;
            stderrTask = _stderrDrainTask;
            hadFailedBeforeFinish = HasFailed;
        }

        int exitCode = hadFailedBeforeFinish ? -1 : 0;
        try
        {
            if (stdinToClose is not null)
            {
                try
                {
                    try
                    {
                        stdinToClose.Flush();
                    }
                    catch (Exception ex)
                    {
                        SafeLog(_options.OnLog, $"[Capture] Warning: Error flushing ffmpeg stdin: {ex.Message}");
                    }
                }
                finally
                {
                    if (!_leavePipeOpen)
                    {
                        try
                        {
                            stdinToClose.Dispose();
                        }
                        catch (Exception ex)
                        {
                            SafeLog(_options.OnLog, $"[Capture] Warning: Error disposing ffmpeg stdin: {ex.Message}");
                        }
                    }
                }
            }

            if (processToWait is not null)
            {
                exitCode = -1;
                int finishTimeoutMs = ToPositiveMilliseconds(_options.FinishTimeout ?? DefaultFinishTimeout);
                try
                {
                    if (!processToWait.WaitForExit(finishTimeoutMs))
                    {
                        SafeLog(_options.OnLog, $"[Capture] Error: ffmpeg did not exit within {finishTimeoutMs} ms; killing process.");
                        processToWait.Kill(entireProcessTree: true);
                        processToWait.WaitForExit(5_000);
                    }

                    if (processToWait.HasExited)
                    {
                        exitCode = processToWait.ExitCode;
                    }
                }
                catch (Exception ex)
                {
                    SafeLog(_options.OnLog, $"[Capture] Error waiting for ffmpeg exit: {ex.Message}");
                }
            }

            if (stderrTask is not null)
            {
                int stderrTimeoutMs = ToPositiveMilliseconds(_options.StderrDrainTimeout ?? DefaultStderrDrainTimeout);
                try
                {
                    if (!stderrTask.Wait(stderrTimeoutMs))
                    {
                        SafeLog(_options.OnLog, $"[Capture] Warning: ffmpeg stderr drain did not complete within {stderrTimeoutMs} ms.");
                    }
                }
                catch (Exception ex)
                {
                    SafeLog(_options.OnLog, $"[Capture] Warning: Error awaiting ffmpeg stderr drain: {ex.Message}");
                }
            }

            _wallClock.Stop();
            if (processToWait is not null)
            {
                long sizeBytes = File.Exists(_outputPath) ? new FileInfo(_outputPath).Length : 0L;
                int framesWrittenSnapshot;
                lock (_stateLock)
                {
                    framesWrittenSnapshot = _framesWritten;
                }

                SafeLog(
                    _options.OnLog,
                    $"CAPTURE_RECORDER_FINISHED: exit={exitCode} frames={framesWrittenSnapshot}/{TotalFrames} " +
                    $"size={(sizeBytes / (1024.0 * 1024.0)):F2}MiB wall={_wallClock.Elapsed.TotalSeconds:F1}s " +
                    $"out='{_outputPath}' log='{_logPath}'");
            }
        }
        finally
        {
            lock (_stateLock)
            {
                if (exitCode != 0 && !HasFailed)
                {
                    HasFailed = true;
                    LastError = $"ffmpeg exited with code {exitCode}. Inspect '{_logPath}'.";
                }

                ExitCode ??= exitCode;
                _finished = true;
                _teardownInProgress = false;
                Monitor.PulseAll(_stateLock);
            }
        }

        return ExitCode ?? exitCode;
    }

    public void Dispose()
    {
        bool needAbort;
        bool needFinish;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            needAbort = !_finished && (HasFailed || _aborted || _aborting);
            needFinish = !_finished && !needAbort;
        }

        if (needAbort)
        {
            Abort();
        }
        else if (needFinish)
        {
            Finish();
        }

        Process? processToDispose;
        lock (_stateLock)
        {
            while (_teardownInProgress || _activeWrites > 0)
            {
                Monitor.Wait(_stateLock);
            }

            processToDispose = _process;
            _process = null;
        }

        processToDispose?.Dispose();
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

    private void LogProgressIfNeeded(in CaptureFrameMeta meta, int framesWritten)
    {
        bool isMilestone = (framesWritten % 60 == 0) || (TotalFrames > 0 && framesWritten == TotalFrames);
        if (!isMilestone)
        {
            return;
        }

        double elapsedSec = Math.Max(0.001, _wallClock.Elapsed.TotalSeconds);
        double encFps = framesWritten / elapsedSec;
        if (TotalFrames > 0)
        {
            double etaSec = Math.Max(0.0, (TotalFrames - framesWritten) / Math.Max(0.01, encFps));
            Log(
                $"CAPTURE_PROGRESS: frame={framesWritten}/{TotalFrames} " +
                $"({(100.0 * framesWritten / TotalFrames):F1}%) t={meta.TimeSec:F2}s " +
                $"simScale={meta.SimTimeScale:F3} rate={encFps:F1}fps elapsed={elapsedSec:F1}s eta={etaSec:F1}s");
        }
        else
        {
            Log(
                $"CAPTURE_PROGRESS: frame={framesWritten} t={meta.TimeSec:F2}s " +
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
