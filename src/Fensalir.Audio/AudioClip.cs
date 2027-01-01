namespace Fensalir.Audio;

/// <summary>
/// Immutable decoded PCM audio buffer in interleaved 32-bit float format (mono or stereo).
/// </summary>
public sealed class AudioClip
{
    private readonly float[] samples;

    internal AudioClip(float[] ownedSamples, int sampleRate, int channels)
    {
        ArgumentNullException.ThrowIfNull(ownedSamples);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (channels is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "AudioClip supports 1 (mono) or 2 (stereo) channels.");
        }

        if (ownedSamples.Length % channels != 0)
        {
            throw new ArgumentException($"Sample length ({ownedSamples.Length}) must be divisible by channel count ({channels}).", nameof(ownedSamples));
        }

        samples = ownedSamples;
        SampleRate = sampleRate;
        Channels = channels;
        FrameCount = ownedSamples.Length / channels;
    }

    public int SampleRate { get; }

    public int Channels { get; }

    public int FrameCount { get; }

    public float DurationSeconds => FrameCount / (float)SampleRate;

    public ReadOnlyMemory<float> Samples => samples;

    public static AudioClip FromMono(ReadOnlySpan<float> samples, int sampleRate) =>
        new(samples.ToArray(), sampleRate, 1);

    public static AudioClip FromStereo(ReadOnlySpan<float> interleavedSamples, int sampleRate) =>
        new(interleavedSamples.ToArray(), sampleRate, 2);
}
