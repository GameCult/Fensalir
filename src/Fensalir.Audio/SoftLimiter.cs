namespace Fensalir.Audio;

/// <summary>
/// Memoryless soft-knee tanh limiter that preserves signals below <see cref="Threshold"/>
/// bit-identically and bounds finite peaks strictly below <see cref="Ceiling"/>.
/// </summary>
public readonly record struct SoftLimiter
{
    public float Threshold { get; }

    public float Ceiling { get; }

    public SoftLimiter() : this(0.80f, 0.99f)
    {
    }

    public SoftLimiter(float Threshold = 0.80f, float Ceiling = 0.99f)
    {
        if (!float.IsFinite(Threshold) || Threshold < 0.0f)
        {
            throw new ArgumentOutOfRangeException(nameof(Threshold), Threshold, "Threshold must be finite and non-negative.");
        }

        if (!float.IsFinite(Ceiling) || Ceiling <= Threshold)
        {
            throw new ArgumentOutOfRangeException(nameof(Ceiling), Ceiling, "Ceiling must be finite and strictly greater than Threshold.");
        }

        this.Threshold = Threshold;
        this.Ceiling = Ceiling;
    }

    public float Process(float sample)
    {
        if (!float.IsFinite(sample))
        {
            return 0.0f;
        }

        var abs = MathF.Abs(sample);
        if (abs <= Threshold)
        {
            return sample;
        }

        var headroom = Ceiling - Threshold;
        if (headroom <= 0.0f)
        {
            return 0.0f;
        }

        var shaped = Threshold + headroom * MathF.Tanh((abs - Threshold) / headroom);
        if (shaped >= Ceiling)
        {
            shaped = MathF.BitDecrement(Ceiling);
        }

        return MathF.CopySign(shaped, sample);
    }

    public void Process(Span<float> samples)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = Process(samples[i]);
        }
    }
}
