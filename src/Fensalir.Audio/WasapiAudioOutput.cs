using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Fensalir.Audio;

/// <summary>
/// Thin Windows COM WASAPI shared-mode render output pulling interleaved stereo audio from <see cref="AudioMixer"/>.
/// On non-Windows platforms, records <see cref="LastError"/> without throwing or starting a render thread.
/// </summary>
public sealed class WasapiAudioOutput : IDisposable
{
    private readonly AudioMixer mixer;
    private readonly Thread? thread;
    private float[] scratch = [];
    private volatile bool running;
    private volatile bool started;

    public WasapiAudioOutput(AudioMixer mixer)
    {
        ArgumentNullException.ThrowIfNull(mixer);
        this.mixer = mixer;

        if (!OperatingSystem.IsWindows())
        {
            LastError = "WASAPI audio output is only supported on Windows.";
            return;
        }

        running = true;
        thread = new Thread(AudioThread)
        {
            IsBackground = true,
            Name = "Fensalir WASAPI Audio"
        };
        thread.Start();
    }

    public string? LastError { get; private set; }

    public int OutputSampleRate { get; private set; }

    public bool IsRunning => running && started;

    public void Dispose()
    {
        running = false;
        if (thread is not null && started)
        {
            thread.Join(TimeSpan.FromSeconds(2.0));
        }
    }

    [SupportedOSPlatform("windows")]
    private void AudioThread()
    {
        started = true;
        var comInitialized = false;
        IAudioClient? audioClient = null;
        try
        {
            var hr = CoInitializeEx(IntPtr.Zero, CoInit.Multithreaded);
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            comInitialized = true;
            var enumeratorType = Type.GetTypeFromCLSID(MMDeviceEnumeratorClsid, throwOnError: true)
                ?? throw new InvalidOperationException("MMDeviceEnumerator COM type is not available.");
            var deviceEnumerator = (IMMDeviceEnumerator)(Activator.CreateInstance(enumeratorType)
                ?? throw new InvalidOperationException("Failed to create MMDeviceEnumerator."));
            Marshal.ThrowExceptionForHR(deviceEnumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Console, out var device));
            var audioClientId = typeof(IAudioClient).GUID;
            Marshal.ThrowExceptionForHR(device.Activate(ref audioClientId, ClsCtx.All, IntPtr.Zero, out var audioClientObject));
            audioClient = (IAudioClient)audioClientObject;
            Marshal.ThrowExceptionForHR(audioClient.GetMixFormat(out var mixFormatPointer));
            try
            {
                var format = WasapiFormat.FromPointer(mixFormatPointer);
                OutputSampleRate = format.SampleRate;
                mixer.SetSampleRate(format.SampleRate);

                Marshal.ThrowExceptionForHR(audioClient.Initialize(
                    AudioClientShareMode.Shared,
                    AudioClientStreamFlags.NoPersist,
                    0,
                    0,
                    mixFormatPointer,
                    IntPtr.Zero));
                Marshal.ThrowExceptionForHR(audioClient.GetBufferSize(out var bufferFrameCount));
                var renderClientId = typeof(IAudioRenderClient).GUID;
                Marshal.ThrowExceptionForHR(audioClient.GetService(ref renderClientId, out var renderClientObject));
                var renderClient = (IAudioRenderClient)renderClientObject;
                PrimeSilence(renderClient, bufferFrameCount, format);
                Marshal.ThrowExceptionForHR(audioClient.Start());
                Console.WriteLine($"Fensalir WASAPI audio started: {format.SampleRate} Hz, {format.Channels} channels, {format.BitsPerSample}-bit {format.SampleKind}.");

                while (running)
                {
                    Marshal.ThrowExceptionForHR(audioClient.GetCurrentPadding(out var padding));
                    var availableFrames = bufferFrameCount - padding;
                    if (availableFrames > 0)
                    {
                        Marshal.ThrowExceptionForHR(renderClient.GetBuffer(availableFrames, out var buffer));
                        try
                        {
                            FillBuffer(buffer, availableFrames, format);
                        }
                        finally
                        {
                            Marshal.ThrowExceptionForHR(renderClient.ReleaseBuffer(availableFrames, 0));
                        }
                    }

                    Thread.Sleep(4);
                }

                audioClient.Stop();
            }
            finally
            {
                Marshal.FreeCoTaskMem(mixFormatPointer);
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Console.WriteLine($"Fensalir WASAPI audio unavailable: {ex.Message}");
        }
        finally
        {
            audioClient?.Stop();
            if (comInitialized)
            {
                CoUninitialize();
            }
        }
    }

    private void PrimeSilence(IAudioRenderClient renderClient, int frameCount, WasapiFormat format)
    {
        Marshal.ThrowExceptionForHR(renderClient.GetBuffer(frameCount, out var buffer));
        try
        {
            FillSilence(buffer, frameCount, format);
        }
        finally
        {
            Marshal.ThrowExceptionForHR(renderClient.ReleaseBuffer(frameCount, 0));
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

    private static unsafe void FillFloat32(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels)
    {
        var output = (float*)buffer;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var left = mixed[frame * 2];
            var right = mixed[frame * 2 + 1];
            for (var channel = 0; channel < channels; channel++)
            {
                *output++ = SampleForChannel(left, right, channel, channels);
            }
        }
    }

    private static unsafe void FillPcm16(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels)
    {
        var output = (short*)buffer;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var left = mixed[frame * 2];
            var right = mixed[frame * 2 + 1];
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = SampleForChannel(left, right, channel, channels);
                *output++ = (short)Math.Clamp(MathF.Round(sample * short.MaxValue), short.MinValue, short.MaxValue);
            }
        }
    }

    private static unsafe void FillPcm24(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels)
    {
        var output = (byte*)buffer;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var left = mixed[frame * 2];
            var right = mixed[frame * 2 + 1];
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = SampleForChannel(left, right, channel, channels);
                var v = (int)Math.Clamp(Math.Round(sample * 8388607.0), -8388608.0, 8388607.0);
                *output++ = (byte)v;
                *output++ = (byte)(v >> 8);
                *output++ = (byte)(v >> 16);
            }
        }
    }

    private static unsafe void FillPcm32(IntPtr buffer, ReadOnlySpan<float> mixed, int frameCount, int channels)
    {
        var output = (int*)buffer;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var left = mixed[frame * 2];
            var right = mixed[frame * 2 + 1];
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = SampleForChannel(left, right, channel, channels);
                *output++ = (int)Math.Clamp(Math.Round(sample * int.MaxValue), int.MinValue, int.MaxValue);
            }
        }
    }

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
            var tag = Marshal.ReadInt16(pointer, 0);
            var channels = Marshal.ReadInt16(pointer, 2);
            var sampleRate = Marshal.ReadInt32(pointer, 4);
            var blockAlign = Marshal.ReadInt16(pointer, 12);
            var bitsPerSample = Marshal.ReadInt16(pointer, 14);

            WasapiSampleKind kind;
            switch (tag)
            {
                case WaveFormatIeeeFloat when bitsPerSample == 32:
                    kind = WasapiSampleKind.Float32;
                    break;
                case WaveFormatPcm:
                    kind = PcmKindForBits(bitsPerSample);
                    break;
                case WaveFormatExtensible:
                {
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
                    throw new NotSupportedException($"Unsupported WASAPI wave format tag 0x{(ushort)tag:X4} ({bitsPerSample}-bit).");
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
