using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Fensalir.Audio;

/// <summary>
/// Thin Windows COM WASAPI shared-mode render output pulling interleaved stereo audio from <see cref="AudioMixer"/>.
/// On non-Windows platforms, records <see cref="LastError"/> without throwing or starting a render thread.
/// </summary>
public sealed class WasapiAudioOutput : IDisposable
{
    internal const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
    internal const int AudclntEResourcesInvalidated = unchecked((int)0x88890026);
    internal const int AudclntEServiceNotRunning = unchecked((int)0x88890010);
    internal const int AudclntEEndpointCreateFailed = unchecked((int)0x8889000F);
    internal const int AudclntEDeviceInUse = unchecked((int)0x8889000A);
    internal const int AudclntEUnsupportedFormat = unchecked((int)0x88890008);
    internal const int ErrorNotFound = unchecked((int)0x80070490);
    internal const int RpcSServerUnavailable = unchecked((int)0x800706BA);
    internal const int RpcEDisconnected = unchecked((int)0x80010108);
    internal const uint AudclntBufferFlagsSilent = 0x2u;

    private const int InitialRetryDelayMs = 50;
    private const int MaxRetryDelayMs = 2000;

    private readonly AudioMixer mixer;
    private readonly Thread? thread;
    private readonly ManualResetEvent? stopEvent;
    private readonly AutoResetEvent? deviceChangedEvent;
    private readonly object deviceChangedSync = new();
    private bool deviceChangedDisposed;
    private float[] scratch = [];
    private string? lastError;
    private int outputSampleRate;
    private int defaultDeviceChangePending;
    private string? activeDeviceId;
    private volatile bool running;
    private volatile bool loopActive;
    private int disposed;

    public WasapiAudioOutput(AudioMixer mixer)
    {
        ArgumentNullException.ThrowIfNull(mixer);
        this.mixer = mixer;

        if (!OperatingSystem.IsWindows())
        {
            LastError = "WASAPI audio output is only supported on Windows.";
            return;
        }

        stopEvent = new ManualResetEvent(false);
        deviceChangedEvent = new AutoResetEvent(false);
        running = true;
        loopActive = true;
        thread = new Thread(AudioThread)
        {
            IsBackground = true,
            Name = "Fensalir WASAPI Audio"
        };
        thread.Start();
    }

    public string? LastError
    {
        get => Volatile.Read(ref lastError);
        private set => Volatile.Write(ref lastError, value);
    }

    public int OutputSampleRate
    {
        get => Volatile.Read(ref outputSampleRate);
        private set => Volatile.Write(ref outputSampleRate, value);
    }

    public bool IsRunning => running && loopActive;

    internal static bool IsRecoverableAudioError(int hr) => hr is
        AudclntEDeviceInvalidated or
        AudclntEResourcesInvalidated or
        AudclntEServiceNotRunning or
        AudclntEEndpointCreateFailed or
        AudclntEDeviceInUse or
        AudclntEUnsupportedFormat or
        ErrorNotFound or
        RpcSServerUnavailable or
        RpcEDisconnected;

    internal static uint ResolveReleaseFlags(bool filled) =>
        filled ? 0u : AudclntBufferFlagsSilent;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        running = false;
        stopEvent?.Set();
        var joined = thread is null || thread.Join(TimeSpan.FromSeconds(2.0));
        loopActive = false;
        if (joined)
        {
            stopEvent?.Dispose();
            lock (deviceChangedSync)
            {
                deviceChangedDisposed = true;
                deviceChangedEvent?.Dispose();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private void AudioThread()
    {
        var comInitialized = false;
        try
        {
            if (!running)
            {
                return;
            }

            var hr = CoInitializeEx(IntPtr.Zero, CoInit.Multithreaded);
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            comInitialized = true;
            var enumeratorType = Type.GetTypeFromCLSID(MMDeviceEnumeratorClsid, throwOnError: true)
                ?? throw new InvalidOperationException("MMDeviceEnumerator COM type is not available.");
            var notificationClient = new EndpointNotificationClient(this);
            var retryDelayMs = InitialRetryDelayMs;

            while (running)
            {
                var shouldRetry = false;
                var immediateReconnect = false;
                var audioStarted = false;
                var notificationRegistered = false;
                IMMDeviceEnumerator? deviceEnumerator = null;
                IMMDevice? device = null;
                IAudioClient? audioClient = null;
                IAudioRenderClient? renderClient = null;
                AutoResetEvent? bufferReadyEvent = null;

                try
                {
                    deviceEnumerator = (IMMDeviceEnumerator)(Activator.CreateInstance(enumeratorType)
                        ?? throw new InvalidOperationException("Failed to create MMDeviceEnumerator."));
                    if (deviceEnumerator.RegisterEndpointNotificationCallback(notificationClient) >= 0)
                    {
                        notificationRegistered = true;
                    }

                    Volatile.Write(ref defaultDeviceChangePending, 0);
                    Marshal.ThrowExceptionForHR(deviceEnumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Console, out device));
                    Volatile.Write(ref activeDeviceId, TryGetDeviceId(device));

                    var audioClientId = typeof(IAudioClient).GUID;
                    Marshal.ThrowExceptionForHR(device.Activate(ref audioClientId, ClsCtx.All, IntPtr.Zero, out var audioClientObject));
                    audioClient = (IAudioClient)audioClientObject;
                    Marshal.ThrowExceptionForHR(audioClient.GetMixFormat(out var mixFormatPointer));
                    try
                    {
                        var format = WasapiFormat.FromPointer(mixFormatPointer);
                        if (!running)
                        {
                            break;
                        }

                        OutputSampleRate = format.SampleRate;
                        mixer.SetSampleRate(format.SampleRate);

                        if (!running)
                        {
                            break;
                        }

                        var eventDriven = false;
                        var initHr = audioClient.Initialize(
                            AudioClientShareMode.Shared,
                            AudioClientStreamFlags.NoPersist | AudioClientStreamFlags.EventCallback,
                            0,
                            0,
                            mixFormatPointer,
                            IntPtr.Zero);
                        if (initHr >= 0)
                        {
                            bufferReadyEvent = new AutoResetEvent(false);
                            var setEventHr = audioClient.SetEventHandle(bufferReadyEvent.SafeWaitHandle.DangerousGetHandle());
                            if (setEventHr >= 0)
                            {
                                eventDriven = true;
                            }
                            else
                            {
                                bufferReadyEvent.Dispose();
                                bufferReadyEvent = null;
                                initHr = setEventHr;
                            }
                        }

                        if (initHr < 0)
                        {
                            if (IsRecoverableAudioError(initHr))
                            {
                                Marshal.ThrowExceptionForHR(initHr);
                            }

                            // Release and re-activate a fresh IAudioClient before falling back to polled Initialize,
                            // because calling Initialize twice on the same IAudioClient is forbidden by WASAPI.
                            ReleaseComObject(audioClient);
                            audioClient = null;
                            Marshal.ThrowExceptionForHR(device.Activate(ref audioClientId, ClsCtx.All, IntPtr.Zero, out audioClientObject));
                            audioClient = (IAudioClient)audioClientObject;

                            Marshal.ThrowExceptionForHR(audioClient.Initialize(
                                AudioClientShareMode.Shared,
                                AudioClientStreamFlags.NoPersist,
                                0,
                                0,
                                mixFormatPointer,
                                IntPtr.Zero));
                        }

                        Marshal.ThrowExceptionForHR(audioClient.GetBufferSize(out var bufferFrameCount));
                        var renderClientId = typeof(IAudioRenderClient).GUID;
                        Marshal.ThrowExceptionForHR(audioClient.GetService(ref renderClientId, out var renderClientObject));
                        renderClient = (IAudioRenderClient)renderClientObject;
                        PrimeSilence(renderClient, bufferFrameCount, format);

                        if (!running)
                        {
                            break;
                        }

                        Marshal.ThrowExceptionForHR(audioClient.Start());
                        audioStarted = true;
                        retryDelayMs = InitialRetryDelayMs;
                        LastError = null;
                        Console.WriteLine($"Fensalir WASAPI audio started: {format.SampleRate} Hz, {format.Channels} channels, {format.BitsPerSample}-bit {format.SampleKind} ({(eventDriven ? "event-driven" : "polled")}).");

                        WaitHandle[]? eventWaitHandles = eventDriven && bufferReadyEvent is not null && stopEvent is not null
                            ? (deviceChangedEvent is not null
                                ? [bufferReadyEvent, stopEvent, deviceChangedEvent]
                                : [bufferReadyEvent, stopEvent])
                            : null;
                        WaitHandle[]? polledWaitHandles = eventWaitHandles is null && stopEvent is not null && deviceChangedEvent is not null
                            ? [stopEvent, deviceChangedEvent]
                            : null;

                        while (running)
                        {
                            if (Volatile.Read(ref defaultDeviceChangePending) != 0)
                            {
                                shouldRetry = running;
                                immediateReconnect = true;
                                break;
                            }

                            Marshal.ThrowExceptionForHR(audioClient.GetCurrentPadding(out var padding));
                            var availableFrames = bufferFrameCount - padding;
                            if (availableFrames > 0)
                            {
                                if (!running)
                                {
                                    break;
                                }

                                Marshal.ThrowExceptionForHR(renderClient.GetBuffer(availableFrames, out var buffer));
                                var filled = false;
                                try
                                {
                                    FillBuffer(buffer, availableFrames, format);
                                    filled = true;
                                }
                                finally
                                {
                                    var releaseHr = renderClient.ReleaseBuffer(availableFrames, ResolveReleaseFlags(filled));
                                    if (releaseHr < 0 && filled)
                                    {
                                        Marshal.ThrowExceptionForHR(releaseHr);
                                    }
                                }
                            }

                            if (eventWaitHandles is not null)
                            {
                                WaitHandle.WaitAny(eventWaitHandles, 20);
                            }
                            else if (polledWaitHandles is not null)
                            {
                                WaitHandle.WaitAny(polledWaitHandles, 4);
                            }
                            else if (stopEvent is not null)
                            {
                                stopEvent.WaitOne(4);
                            }
                            else
                            {
                                Thread.Sleep(4);
                            }
                        }

                        if (audioStarted)
                        {
                            audioClient.Stop();
                            audioStarted = false;
                        }
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(mixFormatPointer);
                    }
                }
                catch (Exception ex) when (IsRecoverableAudioError(ex.HResult))
                {
                    LastError = ex.Message;
                    Console.WriteLine($"Fensalir WASAPI audio device lost (0x{ex.HResult:X8}), retrying: {ex.Message}");
                    shouldRetry = running;
                }
                catch (NotSupportedException ex)
                {
                    LastError = ex.Message;
                    Console.WriteLine($"Fensalir WASAPI mix format transiently unsupported, retrying: {ex.Message}");
                    shouldRetry = running;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    Console.WriteLine($"Fensalir WASAPI audio unavailable: {ex.Message}");
                    break;
                }
                finally
                {
                    Volatile.Write(ref activeDeviceId, null);

                    if (notificationRegistered && deviceEnumerator is not null)
                    {
                        try
                        {
                            deviceEnumerator.UnregisterEndpointNotificationCallback(notificationClient);
                        }
                        catch
                        {
                            // Ignore unregistration failures during teardown.
                        }
                    }

                    if (audioStarted && audioClient is not null)
                    {
                        try
                        {
                            audioClient.Stop();
                        }
                        catch
                        {
                            // Ignore stop failures during teardown.
                        }

                        audioStarted = false;
                    }

                    ReleaseComObject(renderClient);
                    ReleaseComObject(audioClient);
                    ReleaseComObject(device);
                    ReleaseComObject(deviceEnumerator);
                    bufferReadyEvent?.Dispose();
                }

                if (shouldRetry && running)
                {
                    if (immediateReconnect)
                    {
                        retryDelayMs = InitialRetryDelayMs;
                    }
                    else
                    {
                        stopEvent?.WaitOne(retryDelayMs);
                        retryDelayMs = Math.Min(MaxRetryDelayMs, retryDelayMs * 2);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Console.WriteLine($"Fensalir WASAPI audio unavailable: {ex.Message}");
        }
        finally
        {
            loopActive = false;
            if (comInitialized)
            {
                CoUninitialize();
            }
        }
    }

    private static string? TryGetDeviceId(IMMDevice device)
    {
        if (device.GetId(out var idPointer) < 0 || idPointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(idPointer);
        }
        finally
        {
            Marshal.FreeCoTaskMem(idPointer);
        }
    }

    private void OnDefaultDeviceChanged(EDataFlow flow, ERole role, IntPtr defaultDeviceIdPointer)
    {
        if (!running || flow != EDataFlow.Render || role != ERole.Console)
        {
            return;
        }

        var nextId = defaultDeviceIdPointer != IntPtr.Zero
            ? Marshal.PtrToStringUni(defaultDeviceIdPointer)
            : null;
        var currentId = Volatile.Read(ref activeDeviceId);
        if (currentId is not null && nextId is not null &&
            string.Equals(currentId, nextId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Volatile.Write(ref defaultDeviceChangePending, 1);
        lock (deviceChangedSync)
        {
            if (!deviceChangedDisposed)
            {
                try
                {
                    deviceChangedEvent?.Set();
                }
                catch (ObjectDisposedException)
                {
                    // Belt-and-suspenders: never let an exception escape across the COM callback boundary.
                }
            }
        }
    }

    private static void ReleaseComObject(object? comObject)
    {
        if (comObject is not null && OperatingSystem.IsWindows() && Marshal.IsComObject(comObject))
        {
            Marshal.ReleaseComObject(comObject);
        }
    }

    private static void PrimeSilence(IAudioRenderClient renderClient, int frameCount, WasapiFormat format)
    {
        Marshal.ThrowExceptionForHR(renderClient.GetBuffer(frameCount, out var buffer));
        var filled = false;
        try
        {
            FillSilence(buffer, frameCount, format);
            filled = true;
        }
        finally
        {
            var releaseHr = renderClient.ReleaseBuffer(frameCount, ResolveReleaseFlags(filled));
            if (releaseHr < 0 && filled)
            {
                Marshal.ThrowExceptionForHR(releaseHr);
            }
        }
    }

    private void FillBuffer(IntPtr buffer, int frameCount, WasapiFormat format)
    {
        if (!running)
        {
            FillSilence(buffer, frameCount, format);
            return;
        }

        var needed = frameCount * 2;
        if (scratch.Length < needed)
        {
            scratch = new float[needed];
        }

        var mixed = scratch.AsSpan(0, needed);
        mixer.Mix(mixed, frameCount);

        switch (format.SampleKind)
        {
            case WasapiSampleKind.Float32:
                FillFloat32(buffer, mixed, frameCount, format.Channels, format.BlockAlign);
                break;
            case WasapiSampleKind.Pcm16:
                FillPcm16(buffer, mixed, frameCount, format.Channels, format.BlockAlign);
                break;
            case WasapiSampleKind.Pcm24:
                FillPcm24(buffer, mixed, frameCount, format.Channels, format.BlockAlign);
                break;
            case WasapiSampleKind.Pcm32:
                FillPcm32(buffer, mixed, frameCount, format.Channels, format.BlockAlign);
                break;
            default:
                FillSilence(buffer, frameCount, format);
                break;
        }
    }

    internal static void FillFloat32(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels) =>
        FillFloat32(buffer, mixed, frameCount, channels, channels * sizeof(float));

    internal static unsafe void FillFloat32(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels, int blockAlign)
    {
        var writtenBytes = ValidateFrameStride(channels, sizeof(float), blockAlign);
        var paddingBytes = blockAlign - writtenBytes;
        var framePtr = (byte*)buffer;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var left = mixed[frame * 2];
            var right = mixed[frame * 2 + 1];
            var output = (float*)framePtr;
            for (var channel = 0; channel < channels; channel++)
            {
                output[channel] = SanitizeOutputSample(SampleForChannel(left, right, channel, channels));
            }

            if (paddingBytes > 0)
            {
                new Span<byte>(framePtr + writtenBytes, paddingBytes).Clear();
            }

            framePtr += blockAlign;
        }
    }

    internal static void FillPcm16(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels) =>
        FillPcm16(buffer, mixed, frameCount, channels, channels * sizeof(short));

    internal static unsafe void FillPcm16(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels, int blockAlign)
    {
        var writtenBytes = ValidateFrameStride(channels, sizeof(short), blockAlign);
        var paddingBytes = blockAlign - writtenBytes;
        var framePtr = (byte*)buffer;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var left = mixed[frame * 2];
            var right = mixed[frame * 2 + 1];
            var output = (short*)framePtr;
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = SanitizeOutputSample(SampleForChannel(left, right, channel, channels));
                output[channel] = (short)Math.Clamp(Math.Round(sample * 32767.0), short.MinValue, short.MaxValue);
            }

            if (paddingBytes > 0)
            {
                new Span<byte>(framePtr + writtenBytes, paddingBytes).Clear();
            }

            framePtr += blockAlign;
        }
    }

    internal static void FillPcm24(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels) =>
        FillPcm24(buffer, mixed, frameCount, channels, channels * 3);

    internal static unsafe void FillPcm24(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels, int blockAlign)
    {
        var writtenBytes = ValidateFrameStride(channels, 3, blockAlign);
        var paddingBytes = blockAlign - writtenBytes;
        var framePtr = (byte*)buffer;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var left = mixed[frame * 2];
            var right = mixed[frame * 2 + 1];
            var output = framePtr;
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = SanitizeOutputSample(SampleForChannel(left, right, channel, channels));
                var v = (int)Math.Clamp(Math.Round(sample * 8388607.0), -8388608.0, 8388607.0);
                *output++ = (byte)v;
                *output++ = (byte)(v >> 8);
                *output++ = (byte)(v >> 16);
            }

            if (paddingBytes > 0)
            {
                new Span<byte>(framePtr + writtenBytes, paddingBytes).Clear();
            }

            framePtr += blockAlign;
        }
    }

    internal static void FillPcm32(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels) =>
        FillPcm32(buffer, mixed, frameCount, channels, channels * sizeof(int));

    internal static unsafe void FillPcm32(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels, int blockAlign)
    {
        var writtenBytes = ValidateFrameStride(channels, sizeof(int), blockAlign);
        var paddingBytes = blockAlign - writtenBytes;
        var framePtr = (byte*)buffer;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var left = mixed[frame * 2];
            var right = mixed[frame * 2 + 1];
            var output = (int*)framePtr;
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = SanitizeOutputSample(SampleForChannel(left, right, channel, channels));
                output[channel] = (int)Math.Clamp(Math.Round(sample * (double)int.MaxValue), int.MinValue, int.MaxValue);
            }

            if (paddingBytes > 0)
            {
                new Span<byte>(framePtr + writtenBytes, paddingBytes).Clear();
            }

            framePtr += blockAlign;
        }
    }

    private static int ValidateFrameStride(int channels, int bytesPerSample, int blockAlign)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        var writtenBytes = checked(channels * bytesPerSample);
        if (blockAlign < writtenBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(blockAlign),
                blockAlign,
                $"BlockAlign ({blockAlign}) cannot be smaller than frame sample bytes ({writtenBytes}).");
        }

        return writtenBytes;
    }

    private static float SanitizeOutputSample(float s) =>
        float.IsFinite(s) ? Math.Clamp(s, -1.0f, 1.0f) : 0.0f;

    private static unsafe void FillSilence(IntPtr buffer, int frameCount, WasapiFormat format)
    {
        var bytes = frameCount * format.BlockAlign;
        new Span<byte>((void*)buffer, bytes).Clear();
    }

    private static float SampleForChannel(float left, float right, int channel, int channelCount)
    {
        if (channelCount == 1)
        {
            return (left + right) * 0.5f;
        }

        return channel switch
        {
            0 => left,
            1 => right,
            _ => 0.0f
        };
    }

    internal readonly record struct WasapiFormat(int Channels, int SampleRate, int BitsPerSample, int BlockAlign, WasapiSampleKind SampleKind)
    {
        public static unsafe WasapiFormat FromPointer(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero)
            {
                throw new ArgumentException("WASAPI mix format pointer is null.", nameof(pointer));
            }

            var tag = (ushort)Marshal.ReadInt16(pointer, 0);
            var channels = (ushort)Marshal.ReadInt16(pointer, 2);
            var sampleRate = Marshal.ReadInt32(pointer, 4);
            var blockAlign = (ushort)Marshal.ReadInt16(pointer, 12);
            var bitsPerSample = (ushort)Marshal.ReadInt16(pointer, 14);

            if (channels == 0)
            {
                throw new NotSupportedException("WASAPI mix format has 0 channels.");
            }

            if (sampleRate <= 0)
            {
                throw new NotSupportedException($"WASAPI mix format has invalid sample rate: {sampleRate}.");
            }

            if (bitsPerSample == 0 || bitsPerSample % 8 != 0)
            {
                throw new NotSupportedException($"Unsupported WASAPI bitsPerSample: {bitsPerSample}.");
            }

            if (blockAlign < channels * (bitsPerSample / 8))
            {
                throw new NotSupportedException($"Invalid WASAPI blockAlign {blockAlign} for {channels}ch at {bitsPerSample}-bit.");
            }

            WasapiSampleKind kind;
            switch (tag)
            {
                case (ushort)WaveFormatIeeeFloat when bitsPerSample == 32:
                    kind = WasapiSampleKind.Float32;
                    break;
                case (ushort)WaveFormatPcm:
                    kind = PcmKindForBits(bitsPerSample);
                    break;
                case unchecked((ushort)WaveFormatExtensible):
                {
                    var cbSize = (ushort)Marshal.ReadInt16(pointer, 16);
                    if (cbSize < 22)
                    {
                        throw new NotSupportedException($"WAVE_FORMAT_EXTENSIBLE cbSize ({cbSize}) must be at least 22.");
                    }

                    var subFormat = new Guid(new ReadOnlySpan<byte>((void*)(pointer + 24), 16));
                    if (subFormat == SubTypeIeeeFloat && bitsPerSample == 32)
                    {
                        kind = WasapiSampleKind.Float32;
                    }
                    else if (subFormat == SubTypePcm)
                    {
                        kind = PcmKindForBits(bitsPerSample);
                    }
                    else
                    {
                        throw new NotSupportedException($"Unsupported WAVE_FORMAT_EXTENSIBLE SubFormat {subFormat} ({bitsPerSample}-bit).");
                    }

                    break;
                }
                default:
                    throw new NotSupportedException($"Unsupported WASAPI wave format tag 0x{tag:X4} ({bitsPerSample}-bit).");
            }

            return new WasapiFormat(channels, sampleRate, bitsPerSample, blockAlign, kind);
        }

        private static WasapiSampleKind PcmKindForBits(int bitsPerSample) => bitsPerSample switch
        {
            16 => WasapiSampleKind.Pcm16,
            24 => WasapiSampleKind.Pcm24,
            32 => WasapiSampleKind.Pcm32,
            _ => throw new NotSupportedException($"Unsupported PCM bit depth: {bitsPerSample}.")
        };
    }

    internal enum WasapiSampleKind
    {
        Float32,
        Pcm16,
        Pcm24,
        Pcm32
    }

    private const short WaveFormatPcm = 1;
    private const short WaveFormatIeeeFloat = 3;
    private const short WaveFormatExtensible = -2;

    private static readonly Guid SubTypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubTypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, CoInit dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [Flags]
    private enum CoInit : uint
    {
        Multithreaded = 0x0
    }

    [Flags]
    private enum ClsCtx : uint
    {
        All = 23
    }

    private enum EDataFlow
    {
        Render,
        Capture,
        All
    }

    private enum ERole
    {
        Console,
        Multimedia,
        Communications
    }

    private enum AudioClientShareMode
    {
        Shared,
        Exclusive
    }

    [Flags]
    private enum AudioClientStreamFlags : uint
    {
        EventCallback = 0x00040000,
        NoPersist = 0x00080000
    }

    private static readonly Guid MMDeviceEnumeratorClsid = new("BCDE0395-E52F-467C-8E3D-C4579291692E");

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    private sealed class EndpointNotificationClient(WasapiAudioOutput owner) : IMMNotificationClient
    {
        private readonly WeakReference<WasapiAudioOutput> ownerRef = new(owner);

        public int OnDeviceStateChanged(IntPtr deviceId, uint newState) => 0;

        public int OnDeviceAdded(IntPtr deviceId) => 0;

        public int OnDeviceRemoved(IntPtr deviceId) => 0;

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, IntPtr defaultDeviceId)
        {
            if (ownerRef.TryGetTarget(out var target))
            {
                target.OnDefaultDeviceChanged(flow, role, defaultDeviceId);
            }

            return 0;
        }

        public int OnPropertyValueChanged(IntPtr deviceId, PropertyKey key) => 0;
    }

    [ComImport]
    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        [PreserveSig]
        int OnDeviceStateChanged(IntPtr deviceId, uint newState);

        [PreserveSig]
        int OnDeviceAdded(IntPtr deviceId);

        [PreserveSig]
        int OnDeviceRemoved(IntPtr deviceId);

        [PreserveSig]
        int OnDefaultDeviceChanged(EDataFlow flow, ERole role, IntPtr defaultDeviceId);

        [PreserveSig]
        int OnPropertyValueChanged(IntPtr deviceId, PropertyKey key);
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IntPtr devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice endpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IMMNotificationClient client);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, ClsCtx clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object interfaceObject);

        [PreserveSig]
        int OpenPropertyStore(uint stgmAccess, out IntPtr properties);

        [PreserveSig]
        int GetId(out IntPtr idPointer);

        [PreserveSig]
        int GetState(out uint state);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(AudioClientShareMode shareMode, AudioClientStreamFlags streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out int bufferFrameCount);

        [PreserveSig]
        int GetStreamLatency(out long latency);

        [PreserveSig]
        int GetCurrentPadding(out int paddingFrameCount);

        [PreserveSig]
        int IsFormatSupported(AudioClientShareMode shareMode, IntPtr format, out IntPtr closestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr deviceFormat);

        [PreserveSig]
        int GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object serviceInterface);
    }

    [ComImport]
    [Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig]
        int GetBuffer(int numFramesRequested, out IntPtr dataBuffer);

        [PreserveSig]
        int ReleaseBuffer(int numFramesWritten, uint flags);
    }
}
