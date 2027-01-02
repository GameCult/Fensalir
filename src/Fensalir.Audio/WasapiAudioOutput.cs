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
    internal const uint AudclntBufferFlagsSilent = 0x2u;

    private readonly AudioMixer mixer;
    private readonly Thread? thread;
    private readonly ManualResetEvent? stopEvent;
    private float[] scratch = [];
    private string? lastError;
    private int outputSampleRate;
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
        AudclntEEndpointCreateFailed;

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

            while (running)
            {
                var shouldRetry = false;
                var audioStarted = false;
                IMMDeviceEnumerator? deviceEnumerator = null;
                IMMDevice? device = null;
                IAudioClient? audioClient = null;
                IAudioRenderClient? renderClient = null;
                AutoResetEvent? bufferReadyEvent = null;

                try
                {
                    deviceEnumerator = (IMMDeviceEnumerator)(Activator.CreateInstance(enumeratorType)
                        ?? throw new InvalidOperationException("Failed to create MMDeviceEnumerator."));
                    Marshal.ThrowExceptionForHR(deviceEnumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Console, out device));
                    var audioClientId = typeof(IAudioClient).GUID;
                    Marshal.ThrowExceptionForHR(device.Activate(ref audioClientId, ClsCtx.All, IntPtr.Zero, out var audioClientObject));
                    audioClient = (IAudioClient)audioClientObject;
                    Marshal.ThrowExceptionForHR(audioClient.GetMixFormat(out var mixFormatPointer));
                    try
                    {
                        var format = WasapiFormat.FromPointer(mixFormatPointer);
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
                                ReleaseComObject(audioClient);
                                audioClient = null;
                                Marshal.ThrowExceptionForHR(device.Activate(ref audioClientId, ClsCtx.All, IntPtr.Zero, out audioClientObject));
                                audioClient = (IAudioClient)audioClientObject;
                                initHr = -1;
                            }
                        }

                        if (initHr < 0)
                        {
                            if (IsRecoverableAudioError(initHr))
                            {
                                Marshal.ThrowExceptionForHR(initHr);
                            }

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
                        LastError = null;
                        Console.WriteLine($"Fensalir WASAPI audio started: {format.SampleRate} Hz, {format.Channels} channels, {format.BitsPerSample}-bit {format.SampleKind} ({(eventDriven ? "event-driven" : "polled")}).");

                        WaitHandle[]? waitHandles = eventDriven && bufferReadyEvent is not null && stopEvent is not null
                            ? [bufferReadyEvent, stopEvent]
                            : null;

                        while (running)
                        {
                            Marshal.ThrowExceptionForHR(audioClient.GetCurrentPadding(out var padding));
                            var availableFrames = bufferFrameCount - padding;
                            if (availableFrames > 0)
                            {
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

                            if (waitHandles is not null)
                            {
                                WaitHandle.WaitAny(waitHandles, 20);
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
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    Console.WriteLine($"Fensalir WASAPI audio unavailable: {ex.Message}");
                    break;
                }
                finally
                {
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
                    stopEvent?.WaitOne(250);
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
                FillFloat32(buffer, mixed, frameCount, format.Channels);
                break;
            case WasapiSampleKind.Pcm16:
                FillPcm16(buffer, mixed, frameCount, format.Channels);
                break;
            case WasapiSampleKind.Pcm24:
                FillPcm24(buffer, mixed, frameCount, format.Channels);
                break;
            case WasapiSampleKind.Pcm32:
                FillPcm32(buffer, mixed, frameCount, format.Channels);
                break;
            default:
                FillSilence(buffer, frameCount, format);
                break;
        }
    }

    internal static unsafe void FillFloat32(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels)
    {
        var output = (float*)buffer;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var left = mixed[frame * 2];
            var right = mixed[frame * 2 + 1];
            for (var channel = 0; channel < channels; channel++)
            {
                *output++ = SanitizeOutputSample(SampleForChannel(left, right, channel, channels));
            }
        }
    }

    internal static unsafe void FillPcm16(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels)
    {
        var output = (short*)buffer;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var left = mixed[frame * 2];
            var right = mixed[frame * 2 + 1];
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = SanitizeOutputSample(SampleForChannel(left, right, channel, channels));
                *output++ = (short)Math.Clamp(Math.Round(sample * 32767.0), short.MinValue, short.MaxValue);
            }
        }
    }

    internal static unsafe void FillPcm24(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels)
    {
        var output = (byte*)buffer;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var left = mixed[frame * 2];
            var right = mixed[frame * 2 + 1];
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = SanitizeOutputSample(SampleForChannel(left, right, channel, channels));
                var v = (int)Math.Clamp(Math.Round(sample * 8388607.0), -8388608.0, 8388607.0);
                *output++ = (byte)v;
                *output++ = (byte)(v >> 8);
                *output++ = (byte)(v >> 16);
            }
        }
    }

    internal static unsafe void FillPcm32(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels)
    {
        var output = (int*)buffer;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var left = mixed[frame * 2];
            var right = mixed[frame * 2 + 1];
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = SanitizeOutputSample(SampleForChannel(left, right, channel, channels));
                *output++ = (int)Math.Clamp(Math.Round(sample * (double)int.MaxValue), int.MinValue, int.MaxValue);
            }
        }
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

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IntPtr devices);

        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice endpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, ClsCtx clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object interfaceObject);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        int Initialize(AudioClientShareMode shareMode, AudioClientStreamFlags streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);

        int GetBufferSize(out int bufferFrameCount);

        int GetStreamLatency(out long latency);

        int GetCurrentPadding(out int paddingFrameCount);

        int IsFormatSupported(AudioClientShareMode shareMode, IntPtr format, out IntPtr closestMatch);

        int GetMixFormat(out IntPtr deviceFormat);

        int GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);

        int Start();

        int Stop();

        int Reset();

        int SetEventHandle(IntPtr eventHandle);

        int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object serviceInterface);
    }

    [ComImport]
    [Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        int GetBuffer(int numFramesRequested, out IntPtr dataBuffer);

        int ReleaseBuffer(int numFramesWritten, uint flags);
    }
}
