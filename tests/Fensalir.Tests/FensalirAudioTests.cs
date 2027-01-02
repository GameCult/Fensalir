using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Audio;

namespace Fensalir.Tests;

[Trait("Category", "Cpu")]
public sealed class FensalirAudioTests
{
    private const int TestSampleRate = 48_000;

    [Fact]
    public void MixerSumsMultipleVoicesAndAppliesMasterAndBusGains()
    {
        var mixer = new AudioMixer(TestSampleRate, maxVoices: 8, masterLimiter: new SoftLimiter(0.95f, 0.99f));
        var sfxClip = AudioClip.FromMono(Enumerable.Repeat(0.25f, 256).ToArray(), TestSampleRate);
        var musicClip = AudioClip.FromMono(Enumerable.Repeat(0.50f, 256).ToArray(), TestSampleRate);

        mixer.SetMasterGain(0.5f);
        mixer.SetBusGain(AudioBus.Sfx, 0.8f);
        mixer.SetBusGain(AudioBus.Music, 0.4f);

        var hSfx = mixer.PlayOneShotStereoGain(sfxClip, 1.0f, 0.5f, AudioBus.Sfx);
        var hMusic = mixer.PlayOneShotStereoGain(musicClip, 1.0f, 1.0f, AudioBus.Music);
        Assert.Equal(2, mixer.ActiveVoiceCount);
        Assert.True(mixer.IsPlaying(hSfx));
        Assert.True(mixer.IsPlaying(hMusic));

        var buffer = new float[128 * 2];
        mixer.Mix(buffer, 128);

        // SFX: 0.25 * master(0.5) * sfx(0.8) = 0.10 L, 0.05 R
        // Music: 0.50 * master(0.5) * music(0.4) = 0.10 L, 0.10 R
        // Sum: 0.20 L, 0.15 R
        Assert.InRange(buffer[0], 0.199f, 0.201f);
        Assert.InRange(buffer[1], 0.149f, 0.151f);
        Assert.InRange(buffer[254], 0.199f, 0.201f);
        Assert.InRange(buffer[255], 0.149f, 0.151f);

        mixer.StopAll();
        Assert.Equal(0, mixer.ActiveVoiceCount);
        Assert.False(mixer.IsPlaying(hSfx));
        Assert.False(mixer.IsPlaying(hMusic));
    }

    [Fact]
    public void LivePitchResamplingDoublesFrequencyAndHalvesDuration()
    {
        const int frames = 4800; // 0.1s at 48 kHz
        var sine = CreateSineMono(440.0f, TestSampleRate, frames);
        var clip = AudioClip.FromMono(sine, TestSampleRate);

        var mixer = new AudioMixer(TestSampleRate);
        var handle = mixer.Play(clip, new AudioPlayOptions(Gain: 0.5f, Pitch: 2.0f));

        // 2x pitch should finish in exactly 2400 output frames.
        var firstHalf = new float[2399 * 2];
        mixer.Mix(firstHalf, 2399);
        Assert.True(mixer.IsPlaying(handle));

        var finalFrame = new float[1 * 2];
        mixer.Mix(finalFrame, 1);
        Assert.False(mixer.IsPlaying(handle));
        Assert.Equal(0, mixer.ActiveVoiceCount);

        var leftChannel = ExtractChannel(firstHalf, 0);
        var energy880 = GoertzelMagnitude(leftChannel, TestSampleRate, 880.0f);
        var energy440 = GoertzelMagnitude(leftChannel, TestSampleRate, 440.0f);
        Assert.True(energy880 > energy440 * 10.0f, $"Expected 880 Hz dominance, got 880={energy880}, 440={energy440}");
    }

    [Fact]
    public void MidPlaybackPitchAndSampleRateChangesPreservePositionAndGuardNonFinite()
    {
        var sine = CreateSineMono(220.0f, TestSampleRate, 4800);
        var clip = AudioClip.FromMono(sine, TestSampleRate);

        var mixer = new AudioMixer(TestSampleRate);
        var handle = mixer.Play(clip, new AudioPlayOptions(Gain: 0.5f, Pitch: 1.0f));

        var part1 = new float[1200 * 2];
        mixer.Mix(part1, 1200);
        Assert.True(mixer.IsPlaying(handle));

        // Non-finite pitch must be rejected without corrupting playback.
        Assert.False(mixer.SetPitch(handle, float.NaN));
        Assert.False(mixer.SetPitch(handle, float.PositiveInfinity));

        // Remaining 3600 source frames at pitch=2.0 -> 1800 frames at 48kHz,
        // or 3600 frames if output sample rate doubles to 96kHz at the same time.
        Assert.True(mixer.SetPitch(handle, 2.0f));
        mixer.SetSampleRate(96_000);
        Assert.Equal(96_000, mixer.SampleRate);

        var part2 = new float[3599 * 2];
        mixer.Mix(part2, 3599);
        Assert.True(mixer.IsPlaying(handle));

        var endFrame = new float[2];
        mixer.Mix(endFrame, 1);
        Assert.False(mixer.IsPlaying(handle));
    }

    [Fact]
    public void LoopingSeamIsContinuousAndSetLoopingFalseAllowsNaturalEnd()
    {
        // 100 Hz at 48 kHz = exact 480-frame period. Loop frames [480..960).
        var sine = CreateSineMono(100.0f, TestSampleRate, 1440);
        var clip = AudioClip.FromMono(sine, TestSampleRate);

        var mixer = new AudioMixer(TestSampleRate);
        var handle = mixer.Play(clip, new AudioPlayOptions(
            Gain: 0.6f,
            Loop: true,
            LoopStartFrame: 480,
            LoopEndFrame: 960));

        // Mix 2400 frames across multiple loop wrap boundaries.
        var looped = new float[2400 * 2];
        mixer.Mix(looped, 2400);
        Assert.True(mixer.IsPlaying(handle));

        var left = ExtractChannel(looped, 0);
        var maxStepDelta = 0.0f;
        for (var i = 1; i < left.Length; i++)
        {
            maxStepDelta = MathF.Max(maxStepDelta, MathF.Abs(left[i] - left[i - 1]));
        }

        // Theoretical max sample-to-sample delta for 100 Hz @ 48 kHz with gain 0.6 * sqrt(0.5) ~= 0.00556
        Assert.True(maxStepDelta < 0.02f, $"Loop seam click detected: maxStepDelta={maxStepDelta}");

        Assert.True(mixer.SetLooping(handle, false));
        var tail = new float[2000 * 2];
        mixer.Mix(tail, 2000);
        Assert.False(mixer.IsPlaying(handle));
    }

    [Fact]
    public void Spatial3DPanningAndAttenuationHandleLeftRightCenterMaxDistAndZeroDist()
    {
        var clip = AudioClip.FromMono(Enumerable.Repeat(0.5f, 512).ToArray(), TestSampleRate);
        var mixer = new AudioMixer(TestSampleRate);
        mixer.SetListener(new AudioListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY));

        // Left (-X)
        var buf = new float[16 * 2];
        var hLeft = mixer.Play(clip, new AudioPlayOptions(Spatial: new AudioSpatialParams(new Vector3(-5f, 0f, 0f), 1f, 50f, 1f)));
        mixer.Mix(buf, 16);
        Assert.True(buf[0] > 0.01f);
        Assert.InRange(buf[1], -1e-5f, 1e-5f);
        mixer.Stop(hLeft);

        // Right (+X) and live SetPosition move to center
        var hRight = mixer.Play(clip, new AudioPlayOptions(Spatial: new AudioSpatialParams(new Vector3(5f, 0f, 0f), 1f, 50f, 1f)));
        mixer.Mix(buf, 16);
        Assert.InRange(buf[0], -1e-5f, 1e-5f);
        Assert.True(buf[1] > 0.01f);

        Assert.True(mixer.SetPosition(hRight, new Vector3(0f, 0f, -5f)));
        mixer.Mix(buf, 16); // per-block gain ramp across transition block
        mixer.Mix(buf, 16); // steady-state centered block
        Assert.InRange(MathF.Abs(buf[0] - buf[1]), 0f, 1e-5f);
        Assert.True(buf[0] > 0.01f);
        mixer.Stop(hRight);

        // Beyond MaxDistance -> 0
        var hFar = mixer.Play(clip, new AudioPlayOptions(Spatial: new AudioSpatialParams(new Vector3(0f, 0f, -60f), 1f, 50f, 1f)));
        mixer.Mix(buf, 16);
        Assert.Equal(0.0f, buf[0]);
        Assert.Equal(0.0f, buf[1]);
        mixer.Stop(hFar);

        // Distance == 0 -> finite equal power center
        var hZero = mixer.Play(clip, new AudioPlayOptions(Spatial: new AudioSpatialParams(Vector3.Zero, 1f, 50f, 1f)));
        mixer.Mix(buf, 16);
        Assert.True(float.IsFinite(buf[0]) && float.IsFinite(buf[1]));
        Assert.InRange(MathF.Abs(buf[0] - buf[1]), 0f, 1e-5f);
        Assert.True(buf[0] > 0.3f);
    }

    [Fact]
    public void GenerationalHandlesRejectStaleAccessAndEvictionPrefersNonLoopingVoices()
    {
        var clip = AudioClip.FromMono(Enumerable.Repeat(0.25f, 2048).ToArray(), TestSampleRate);
        var mixer = new AudioMixer(TestSampleRate, maxVoices: 2);

        var hLoop = mixer.Play(clip, new AudioPlayOptions(Loop: true));
        var hOneShot = mixer.Play(clip, new AudioPlayOptions(Loop: false));
        Assert.Equal(2, mixer.ActiveVoiceCount);

        // Evicts hOneShot (oldest non-looping) rather than older looping voice hLoop.
        var hReplacement = mixer.Play(clip, new AudioPlayOptions(Gain: 0.75f));
        Assert.True(mixer.IsPlaying(hLoop));
        Assert.False(mixer.IsPlaying(hOneShot));
        Assert.True(mixer.IsPlaying(hReplacement));
        Assert.Equal(hOneShot.Slot, hReplacement.Slot);
        Assert.NotEqual(hOneShot.Generation, hReplacement.Generation);

        // Stale handle must be rejected without mutating or stopping the replacement voice.
        Assert.False(mixer.SetGain(hOneShot, 0.0f));
        Assert.False(mixer.SetPitch(hOneShot, 4.0f));
        Assert.False(mixer.SetPan(hOneShot, -1.0f));
        Assert.False(mixer.SetLooping(hOneShot, true));
        Assert.False(mixer.Stop(hOneShot));
        Assert.True(mixer.IsPlaying(hReplacement));
    }

    [Fact]
    public void SoftLimiterPreservesBelowKneeCapsBelowCeilingAndZeroesNonFinite()
    {
        var limiter = new SoftLimiter(0.80f, 0.99f);

        // Strict identity below/at knee
        foreach (var v in new[] { 0.0f, -0.0f, 0.25f, -0.5f, 0.80f, -0.80f })
        {
            Assert.Equal(v, limiter.Process(v));
        }

        // Compressed strictly below Ceiling above knee, monotonically non-decreasing up to huge amplitudes
        var prev = 0.80f;
        foreach (var v in new[] { 0.85f, 1.0f, 2.5f, 20.0f, 10_000.0f })
        {
            var limited = limiter.Process(v);
            Assert.True(limited >= prev && limited < limiter.Ceiling, $"v={v} limited={limited} prev={prev}");
            Assert.True(limiter.Process(-v) <= -prev && limiter.Process(-v) > -limiter.Ceiling);
            prev = limited;
        }
        Assert.True(limiter.Process(1.0f) > limiter.Process(0.85f));

        // Non-finite inputs -> 0
        Assert.Equal(0.0f, limiter.Process(float.NaN));
        Assert.Equal(0.0f, limiter.Process(float.PositiveInfinity));
        Assert.Equal(0.0f, limiter.Process(float.NegativeInfinity));
    }

    [Fact]
    public void DecodeWavHandlesAllSupportedFormatsJunkChunksAndRejectsInvalid()
    {
        const int sr = 44_100;
        var expected = new[] { 0.0f, 0.5f, -0.5f, 0.25f, -0.25f };

        // PCM 8-bit
        var wav8 = BuildWav(1, sr, 8, isFloat: false, extensible: false, includeJunkAndInfo: true, expected);
        var clip8 = AudioDecoder.DecodeWav(wav8);
        Assert.Equal(sr, clip8.SampleRate);
        Assert.Equal(1, clip8.Channels);
        AssertSpanNear(expected, clip8.Samples.Span, 0.02f);

        // PCM 16-bit
        var wav16 = BuildWav(1, sr, 16, isFloat: false, extensible: false, includeJunkAndInfo: true, expected);
        var clip16 = AudioDecoder.DecodeWav(wav16);
        AssertSpanNear(expected, clip16.Samples.Span, 0.0005f);

        // PCM 24-bit
        var wav24 = BuildWav(1, sr, 24, isFloat: false, extensible: false, includeJunkAndInfo: false, expected);
        var clip24 = AudioDecoder.DecodeWav(wav24);
        AssertSpanNear(expected, clip24.Samples.Span, 0.00005f);

        // PCM 32-bit
        var wav32 = BuildWav(1, sr, 32, isFloat: false, extensible: false, includeJunkAndInfo: false, expected);
        var clip32 = AudioDecoder.DecodeWav(wav32);
        AssertSpanNear(expected, clip32.Samples.Span, 0.00001f);

        // IEEE Float32
        var wavF32 = BuildWav(1, sr, 32, isFloat: true, extensible: false, includeJunkAndInfo: true, expected);
        var clipF32 = AudioDecoder.DecodeWav(wavF32);
        AssertSpanNear(expected, clipF32.Samples.Span, 1e-6f);

        // WAVE_FORMAT_EXTENSIBLE PCM24 and Float32
        var wavExtPcm = BuildWav(1, sr, 24, isFloat: false, extensible: true, includeJunkAndInfo: true, expected);
        AssertSpanNear(expected, AudioDecoder.DecodeWav(wavExtPcm).Samples.Span, 0.00005f);

        var wavExtFloat = BuildWav(1, sr, 32, isFloat: true, extensible: true, includeJunkAndInfo: false, expected);
        AssertSpanNear(expected, AudioDecoder.DecodeWav(wavExtFloat).Samples.Span, 1e-6f);

        // Truncated WAV
        Assert.Throws<InvalidDataException>(() => AudioDecoder.DecodeWav(wav16.AsSpan(0, wav16.Length - 3)));

        // Unsupported compressed format tag (ADPCM = 2)
        var badFormat = (byte[])wav16.Clone();
        var fmtOffset = FindChunkPayloadOffset(badFormat, "fmt "u8);
        BinaryPrimitives.WriteUInt16LittleEndian(badFormat.AsSpan(fmtOffset, 2), 2);
        Assert.Throws<InvalidDataException>(() => AudioDecoder.DecodeWav(badFormat));

        // Bad RIFF signature
        Assert.Throws<InvalidDataException>(() => AudioDecoder.DecodeWav("NOT_A_WAV_HEADER"u8));
    }

    [Theory]
    [InlineData("sine440.ogg", AudioFormat.Ogg)]
    [InlineData("sine440.mp3", AudioFormat.Mp3)]
    public void DecodeOggAndMp3FixturesProduce440HzAudio(string fileName, AudioFormat explicitFormat)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Audio", fileName);
        Assert.True(File.Exists(path), $"Missing test fixture at {path}");

        var viaFile = AudioDecoder.LoadFile(path);
        AssertDecodedSine440(viaFile);

        using var autoStream = File.OpenRead(path);
        var viaAuto = AudioDecoder.Decode(autoStream, AudioFormat.Auto);
        AssertDecodedSine440(viaAuto);

        using var explicitStream = File.OpenRead(path);
        var viaSpecific = explicitFormat == AudioFormat.Ogg
            ? AudioDecoder.DecodeOgg(explicitStream)
            : AudioDecoder.DecodeMp3(explicitStream);
        AssertDecodedSine440(viaSpecific);
    }

    [Fact]
    public void WasapiFormatAndNonWindowsGuardBehaveSafely()
    {
        // Verify WAVE_FORMAT_EXTENSIBLE inspects SubFormat GUID rather than assuming 32-bit == Float32.
        var bytes = new byte[40];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(0, 2), -2); // WAVE_FORMAT_EXTENSIBLE
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(2, 2), 2);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), 48_000);
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(12, 2), 8);
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(14, 2), 32);
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(16, 2), 22);

        var ptr = Marshal.AllocHGlobal(40);
        try
        {
            new Guid("00000001-0000-0010-8000-00aa00389b71").TryWriteBytes(span.Slice(24, 16));
            Marshal.Copy(bytes, 0, ptr, 40);
            var pcm32Format = WasapiAudioOutput.WasapiFormat.FromPointer(ptr);
            Assert.Equal(WasapiAudioOutput.WasapiSampleKind.Pcm32, pcm32Format.SampleKind);

            new Guid("00000003-0000-0010-8000-00aa00389b71").TryWriteBytes(span.Slice(24, 16));
            Marshal.Copy(bytes, 0, ptr, 40);
            var float32Format = WasapiAudioOutput.WasapiFormat.FromPointer(ptr);
            Assert.Equal(WasapiAudioOutput.WasapiSampleKind.Float32, float32Format.SampleKind);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }

        if (!OperatingSystem.IsWindows())
        {
            using var output = new WasapiAudioOutput(new AudioMixer());
            Assert.False(output.IsRunning);
            Assert.False(string.IsNullOrWhiteSpace(output.LastError));
        }
    }

    [Fact]
    public void SpatialParams_NaN_DoesNotPoisonOtherVoices()
    {
        var clip = AudioClip.FromMono(Enumerable.Repeat(0.25f, 256).ToArray(), TestSampleRate);
        var mixer = new AudioMixer(TestSampleRate, masterLimiter: new SoftLimiter(0.95f, 0.99f));

        mixer.SetListener(new AudioListener(
            new Vector3(float.NaN, 0f, 0f),
            new Vector3(float.NaN, 0f, -1f),
            Vector3.UnitY));

        var hBad = mixer.Play(clip, new AudioPlayOptions(
            Gain: 0.5f,
            Spatial: new AudioSpatialParams(
                new Vector3(float.NaN, float.PositiveInfinity, 0f),
                MinDistance: float.NaN,
                MaxDistance: float.PositiveInfinity,
                Rolloff: float.NaN)));

        Assert.False(mixer.SetPosition(hBad, new Vector3(0f, float.NaN, 0f)));

        var hClean = mixer.PlayOneShotStereoGain(clip, 1.0f, 1.0f);
        Assert.True(mixer.IsPlaying(hClean));

        var buf = new float[64 * 2];
        mixer.Mix(buf, 64);

        foreach (var s in buf)
        {
            Assert.True(float.IsFinite(s));
        }

        Assert.True(buf[0] >= 0.24f && buf[1] >= 0.24f);
    }

    [Fact]
    public void HugeGains_AreClampedAndNeverPoisonMix()
    {
        var clip = AudioClip.FromMono(Enumerable.Repeat(0.5f, 256).ToArray(), TestSampleRate);
        var mixer = new AudioMixer(TestSampleRate);

        mixer.SetMasterGain(1e38f);
        mixer.SetBusGain(AudioBus.Sfx, 1e38f);
        var h1 = mixer.Play(clip, new AudioPlayOptions(Gain: 1e38f));
        var h2 = mixer.PlayOneShotStereoGain(clip, float.PositiveInfinity, 1e38f);

        var buf = new float[32 * 2];
        mixer.Mix(buf, 32);

        // Ramp down after SetGain(NaN) and SetMasterGain(NaN) -> must not produce +Inf + -Inf = NaN.
        mixer.SetGain(h1, float.NaN);
        mixer.SetMasterGain(float.PositiveInfinity);
        mixer.Mix(buf, 32);
        mixer.SetMasterGain(float.NaN);
        mixer.Mix(buf, 32);

        Assert.True(mixer.IsPlaying(h1));
        Assert.True(mixer.IsPlaying(h2));
        foreach (var s in buf)
        {
            Assert.True(float.IsFinite(s));
            Assert.InRange(MathF.Abs(s), 0.0f, 0.99f);
        }
    }

    [Fact]
    public void PlayOneShotStereoGain_ThenSetGainPanPosition_UpdatesOutput()
    {
        var clip = AudioClip.FromMono(Enumerable.Repeat(0.5f, 512).ToArray(), TestSampleRate);
        var mixer = new AudioMixer(TestSampleRate, masterLimiter: new SoftLimiter(0.95f, 0.99f));

        var h = mixer.PlayOneShotStereoGain(clip, 0.8f, 0.4f);
        var buf = new float[16 * 2];
        mixer.Mix(buf, 16);
        Assert.InRange(buf[0], 0.399f, 0.401f);
        Assert.InRange(buf[1], 0.199f, 0.201f);

        // SetGain scales explicit stereo gains without losing left/right ratio.
        Assert.True(mixer.SetGain(h, 0.5f));
        mixer.Mix(buf, 16); // transition ramp
        mixer.Mix(buf, 16); // steady state
        Assert.InRange(buf[0], 0.199f, 0.201f);
        Assert.InRange(buf[1], 0.099f, 0.101f);

        // SetPan clears explicit stereo gain mode and uses standard Gain + Pan.
        Assert.True(mixer.SetPan(h, -1.0f));
        mixer.Mix(buf, 16);
        mixer.Mix(buf, 16);
        Assert.InRange(buf[0], 0.249f, 0.251f);
        Assert.InRange(buf[1], -1e-5f, 1e-5f);

        // SetPosition clears explicit stereo gain mode and enables 3D spatialization.
        var h2 = mixer.PlayOneShotStereoGain(clip, 0.8f, 0.4f);
        Assert.True(mixer.SetPosition(h2, new Vector3(5f, 0f, 0f)));
        mixer.Stop(h);
        mixer.Mix(buf, 16);
        mixer.Mix(buf, 16);
        Assert.InRange(buf[0], -1e-5f, 1e-5f);
        Assert.True(buf[1] > 0.05f);
    }

    [Fact]
    public void AudioDecoder_ExtensibleCbSizeTooSmall_Throws_And_MultichannelFoldDoesNotClip()
    {
        var badExt = BuildWav(1, 44_100, 32, isFloat: true, extensible: true, includeJunkAndInfo: false, [0.25f]);
        var fmtOffset = FindChunkPayloadOffset(badExt, "fmt "u8);
        BinaryPrimitives.WriteUInt16LittleEndian(badExt.AsSpan(fmtOffset + 16, 2), 16); // cbSize < 22
        Assert.Throws<InvalidDataException>(() => AudioDecoder.DecodeWav(badExt));

        // 5.1 full-scale correlated input must stay <= 1.0f on both stereo channels.
        var clip51 = AudioDecoder.BuildClipWithChannelFold([1f, 1f, 1f, 1f, 1f, 1f], 48_000, 6);
        Assert.Equal(2, clip51.Channels);
        Assert.InRange(clip51.Samples.Span[0], 0.99f, 1.0f);
        Assert.InRange(clip51.Samples.Span[1], 0.99f, 1.0f);

        // 5.1 isolated LFE (channel 3) folds equally to L and R.
        var clipLfe = AudioDecoder.BuildClipWithChannelFold([0f, 0f, 0f, 1f, 0f, 0f], 48_000, 6);
        Assert.True(clipLfe.Samples.Span[0] > 0.1f);
        Assert.InRange(MathF.Abs(clipLfe.Samples.Span[0] - clipLfe.Samples.Span[1]), 0f, 1e-6f);

        // General 4ch full-scale correlated input stays <= 1.0f.
        var clip4 = AudioDecoder.BuildClipWithChannelFold([1f, 1f, 1f, 1f], 48_000, 4);
        Assert.InRange(clip4.Samples.Span[0], 0.99f, 1.0f);
        Assert.InRange(clip4.Samples.Span[1], 0.99f, 1.0f);
    }

    [Fact]
    public void WasapiFormat_And_FillPcm_ConversionSanity()
    {
        Assert.Throws<ArgumentException>(() => WasapiAudioOutput.WasapiFormat.FromPointer(IntPtr.Zero));

        var fmtBytes = new byte[40];
        var fmtSpan = fmtBytes.AsSpan();
        BinaryPrimitives.WriteInt16LittleEndian(fmtSpan.Slice(0, 2), -2);
        BinaryPrimitives.WriteInt16LittleEndian(fmtSpan.Slice(2, 2), 2);
        BinaryPrimitives.WriteInt32LittleEndian(fmtSpan.Slice(4, 4), 48_000);
        BinaryPrimitives.WriteInt16LittleEndian(fmtSpan.Slice(12, 2), 8);
        BinaryPrimitives.WriteInt16LittleEndian(fmtSpan.Slice(14, 2), 32);
        BinaryPrimitives.WriteInt16LittleEndian(fmtSpan.Slice(16, 2), 4); // cbSize < 22
        new Guid("00000003-0000-0010-8000-00aa00389b71").TryWriteBytes(fmtSpan.Slice(24, 16));

        var fmtPtr = Marshal.AllocHGlobal(40);
        try
        {
            Marshal.Copy(fmtBytes, 0, fmtPtr, 40);
            Assert.Throws<NotSupportedException>(() => WasapiAudioOutput.WasapiFormat.FromPointer(fmtPtr));

            BinaryPrimitives.WriteInt16LittleEndian(fmtSpan.Slice(16, 2), 22);
            BinaryPrimitives.WriteInt16LittleEndian(fmtSpan.Slice(2, 2), 0); // 0 channels
            Marshal.Copy(fmtBytes, 0, fmtPtr, 40);
            Assert.Throws<NotSupportedException>(() => WasapiAudioOutput.WasapiFormat.FromPointer(fmtPtr));
        }
        finally
        {
            Marshal.FreeHGlobal(fmtPtr);
        }

        // Fill* conversion sanity for NaN, -2, -1, 0, +1, +2 (3 stereo frames).
        var input = new[] { float.NaN, -2.0f, -1.0f, 0.0f, 1.0f, 2.0f };
        var outPtr = Marshal.AllocHGlobal(6 * 4);
        try
        {
            WasapiAudioOutput.FillFloat32(outPtr, input, 3, 2);
            var f32 = new float[6];
            Marshal.Copy(outPtr, f32, 0, 6);
            Assert.Equal(new[] { 0.0f, -1.0f, -1.0f, 0.0f, 1.0f, 1.0f }, f32);

            WasapiAudioOutput.FillPcm16(outPtr, input, 3, 2);
            var i16 = new short[6];
            Marshal.Copy(outPtr, i16, 0, 6);
            Assert.Equal(new short[] { 0, -32767, -32767, 0, 32767, 32767 }, i16);

            WasapiAudioOutput.FillPcm24(outPtr, input, 3, 2);
            var b24 = new byte[18];
            Marshal.Copy(outPtr, b24, 0, 18);
            Assert.Equal(0, ReadSigned24(b24.AsSpan(0, 3)));
            Assert.Equal(-8388607, ReadSigned24(b24.AsSpan(3, 3)));
            Assert.Equal(8388607, ReadSigned24(b24.AsSpan(12, 3)));
            Assert.Equal(8388607, ReadSigned24(b24.AsSpan(15, 3)));

            WasapiAudioOutput.FillPcm32(outPtr, input, 3, 2);
            var i32 = new int[6];
            Marshal.Copy(outPtr, i32, 0, 6);
            Assert.Equal(0, i32[0]);
            Assert.Equal(-int.MaxValue, i32[1]);
            Assert.Equal(-int.MaxValue, i32[2]);
            Assert.Equal(0, i32[3]);
            Assert.Equal(int.MaxValue, i32[4]);
            Assert.Equal(int.MaxValue, i32[5]);
        }
        finally
        {
            Marshal.FreeHGlobal(outPtr);
        }
    }

    [Fact]
    public void WasapiRecoveryAndReleaseFlagsHelpersMatchContract()
    {
        Assert.True(WasapiAudioOutput.IsRecoverableAudioError(unchecked((int)0x88890004))); // AUDCLNT_E_DEVICE_INVALIDATED
        Assert.True(WasapiAudioOutput.IsRecoverableAudioError(unchecked((int)0x88890026))); // AUDCLNT_E_RESOURCES_INVALIDATED
        Assert.True(WasapiAudioOutput.IsRecoverableAudioError(unchecked((int)0x88890010))); // AUDCLNT_E_SERVICE_NOT_RUNNING (AUDCLNT_ERR(0x010))
        Assert.True(WasapiAudioOutput.IsRecoverableAudioError(unchecked((int)0x8889000F))); // AUDCLNT_E_ENDPOINT_CREATE_FAILED

        Assert.False(WasapiAudioOutput.IsRecoverableAudioError(0));
        Assert.False(WasapiAudioOutput.IsRecoverableAudioError(unchecked((int)0x8889000E))); // AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED (non-recoverable)
        Assert.False(WasapiAudioOutput.IsRecoverableAudioError(unchecked((int)0x80004005))); // E_FAIL
        Assert.False(WasapiAudioOutput.IsRecoverableAudioError(unchecked((int)0x80070057))); // E_INVALIDARG
        Assert.False(WasapiAudioOutput.IsRecoverableAudioError(unchecked((int)0x88890001))); // AUDCLNT_E_NOT_INITIALIZED

        Assert.Equal(0u, WasapiAudioOutput.ResolveReleaseFlags(filled: true));
        Assert.Equal(0x2u, WasapiAudioOutput.ResolveReleaseFlags(filled: false));

        // Repeat Dispose() must be idempotent and never throw ObjectDisposedException.
        var mixer = new AudioMixer();
        var output = new WasapiAudioOutput(mixer);
        output.Dispose();
        output.Dispose();
    }

    private static int ReadSigned24(ReadOnlySpan<byte> b)
    {
        var v = b[0] | (b[1] << 8) | (b[2] << 16);
        if ((v & 0x800000) != 0)
        {
            v |= unchecked((int)0xFF000000);
        }

        return v;
    }

    private static void AssertDecodedSine440(AudioClip clip)
    {
        Assert.Equal(44_100, clip.SampleRate);
        Assert.InRange(clip.Channels, 1, 2);
        Assert.True(clip.FrameCount >= 3000, $"Expected ~0.1s clip, got {clip.FrameCount} frames");

        var samples = clip.Samples.Span;
        var mono = new float[clip.FrameCount];
        var sumSq = 0.0;
        for (var f = 0; f < clip.FrameCount; f++)
        {
            var s = clip.Channels == 1
                ? samples[f]
                : (samples[f * 2] + samples[f * 2 + 1]) * 0.5f;
            Assert.True(float.IsFinite(s));
            mono[f] = s;
            sumSq += s * s;
        }

        var rms = MathF.Sqrt((float)(sumSq / clip.FrameCount));
        Assert.True(rms > 0.05f, $"Expected non-silent RMS, got {rms}");

        var mag440 = GoertzelMagnitude(mono, clip.SampleRate, 440.0f);
        var mag220 = GoertzelMagnitude(mono, clip.SampleRate, 220.0f);
        var mag880 = GoertzelMagnitude(mono, clip.SampleRate, 880.0f);
        Assert.True(mag440 > mag220 * 5.0f && mag440 > mag880 * 5.0f,
            $"Expected 440 Hz peak, got 440={mag440}, 220={mag220}, 880={mag880}");
    }

    private static float[] CreateSineMono(float freqHz, int sampleRate, int frameCount)
    {
        var samples = new float[frameCount];
        var phaseInc = 2.0 * Math.PI * freqHz / sampleRate;
        for (var i = 0; i < frameCount; i++)
        {
            samples[i] = MathF.Sin((float)(i * phaseInc));
        }

        return samples;
    }

    private static float[] ExtractChannel(ReadOnlySpan<float> interleavedStereo, int channel)
    {
        var frames = interleavedStereo.Length / 2;
        var result = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            result[i] = interleavedStereo[i * 2 + channel];
        }

        return result;
    }

    private static float GoertzelMagnitude(ReadOnlySpan<float> samples, int sampleRate, float targetHz)
    {
        var omega = 2.0 * Math.PI * targetHz / sampleRate;
        var coeff = 2.0 * Math.Cos(omega);
        double q0 = 0, q1 = 0, q2 = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            q0 = coeff * q1 - q2 + samples[i];
            q2 = q1;
            q1 = q0;
        }

        var magSq = q1 * q1 + q2 * q2 - q1 * q2 * coeff;
        return MathF.Sqrt((float)Math.Max(0.0, magSq)) / samples.Length;
    }

    private static void AssertSpanNear(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual, float tolerance)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.InRange(MathF.Abs(expected[i] - actual[i]), 0.0f, tolerance);
        }
    }

    private static byte[] BuildWav(
        ushort channels,
        int sampleRate,
        ushort bitsPerSample,
        bool isFloat,
        bool extensible,
        bool includeJunkAndInfo,
        ReadOnlySpan<float> samples)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write("RIFF"u8);
        bw.Write(0u); // patched later
        bw.Write("WAVE"u8);

        if (includeJunkAndInfo)
        {
            // Odd-sized JUNK chunk tests word-alignment padding in chunk walker.
            bw.Write("JUNK"u8);
            bw.Write(5u);
            bw.Write(new byte[] { 1, 2, 3, 4, 5, 0 }); // 5 bytes + 1 pad byte

            bw.Write("bext"u8);
            bw.Write(4u);
            bw.Write(0x12345678u);
        }

        var blockAlign = (ushort)(channels * (bitsPerSample / 8));
        var byteRate = (uint)(sampleRate * blockAlign);

        bw.Write("fmt "u8);
        bw.Write(extensible ? 40u : 16u);
        bw.Write(extensible ? (ushort)0xFFFE : (isFloat ? (ushort)3 : (ushort)1));
        bw.Write(channels);
        bw.Write((uint)sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        if (extensible)
        {
            bw.Write((ushort)22);
            bw.Write(bitsPerSample);
            bw.Write(0u);
            var guid = isFloat
                ? new Guid("00000003-0000-0010-8000-00aa00389b71")
                : new Guid("00000001-0000-0010-8000-00aa00389b71");
            bw.Write(guid.ToByteArray());
        }

        if (includeJunkAndInfo)
        {
            bw.Write("LIST"u8);
            bw.Write(4u);
            bw.Write("INFO"u8);
        }

        bw.Write("data"u8);
        bw.Write((uint)(samples.Length * (bitsPerSample / 8)));
        for (var i = 0; i < samples.Length; i++)
        {
            var s = samples[i];
            if (isFloat)
            {
                bw.Write(s);
            }
            else
            {
                switch (bitsPerSample)
                {
                    case 8:
                        bw.Write((byte)Math.Clamp(MathF.Round(s * 128.0f + 128.0f), 0f, 255f));
                        break;
                    case 16:
                        bw.Write((short)Math.Clamp(MathF.Round(s * 32767.0f), short.MinValue, short.MaxValue));
                        break;
                    case 24:
                    {
                        var v = (int)Math.Clamp(Math.Round(s * 8388607.0), -8388608.0, 8388607.0);
                        bw.Write((byte)v);
                        bw.Write((byte)(v >> 8));
                        bw.Write((byte)(v >> 16));
                        break;
                    }
                    case 32:
                        bw.Write((int)Math.Clamp(Math.Round(s * 2147483647.0), int.MinValue, int.MaxValue));
                        break;
                }
            }
        }

        bw.Flush();
        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)(bytes.Length - 8));
        return bytes;
    }

    private static int FindChunkPayloadOffset(ReadOnlySpan<byte> wav, ReadOnlySpan<byte> targetId)
    {
        var offset = 12;
        while (offset + 8 <= wav.Length)
        {
            var id = wav.Slice(offset, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(wav.Slice(offset + 4, 4));
            if (id.SequenceEqual(targetId))
            {
                return offset + 8;
            }

            offset += 8 + (int)size + (int)(size & 1u);
        }

        throw new InvalidOperationException("Chunk not found.");
    }
}
