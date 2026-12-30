using System.Collections.Concurrent;

namespace Fensalir.Contracts.Audio;

public sealed class FensalirAudioDocument
{
    private readonly ConcurrentQueue<FensalirPcmAudioChunk> pcmChunks = new();
    private readonly ConcurrentQueue<FensalirAudioControlFrame> controlFrames = new();
    private readonly ConcurrentQueue<FensalirStreamingDspProgram> streamingDspPrograms = new();
    private readonly ConcurrentQueue<FensalirStreamingAudioBlock> streamingAudioBlocks = new();

    public static FensalirAudioDocument Empty { get; } = new();

    public void EnqueuePcm16Base64(string base64Data, int sampleRate, int channels, float gain = 1.0f, float pan = 0.0f)
    {
        if (string.IsNullOrWhiteSpace(base64Data) || sampleRate <= 0 || channels <= 0)
        {
            return;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64Data);
        }
        catch (FormatException)
        {
            return;
        }

        var frameCount = bytes.Length / Math.Max(1, channels) / 2;
        if (frameCount <= 0)
        {
            return;
        }

        var mono = new float[frameCount];
        var byteIndex = 0;
        var safeGain = Math.Clamp(gain, 0.0f, 4.0f);
        for (var frame = 0; frame < frameCount; frame++)
        {
            var sum = 0.0f;
            for (var channel = 0; channel < channels && byteIndex + 1 < bytes.Length; channel++)
            {
                var sample = (short)(bytes[byteIndex] | (bytes[byteIndex + 1] << 8));
                sum += sample / 32768.0f;
                byteIndex += 2;
            }

            mono[frame] = Math.Clamp(sum / channels, -1.0f, 1.0f);
        }

        var safePan = Math.Clamp(pan, -1.0f, 1.0f);
        var leftGain = safeGain * MathF.Sqrt((1.0f - safePan) * 0.5f);
        var rightGain = safeGain * MathF.Sqrt((1.0f + safePan) * 0.5f);
        pcmChunks.Enqueue(new FensalirPcmAudioChunk(mono, sampleRate, leftGain, rightGain));
    }

    public IReadOnlyList<FensalirPcmAudioChunk> DrainPcmChunks(int maxChunks = 64)
    {
        var drained = new List<FensalirPcmAudioChunk>();
        while (drained.Count < maxChunks && pcmChunks.TryDequeue(out var chunk))
        {
            drained.Add(chunk);
        }

        return drained;
    }

    public void EnqueueControlFrame(FensalirAudioControlFrame frame)
    {
        if (string.IsNullOrWhiteSpace(frame.ProfileId) || frame.Commands.Count == 0)
        {
            return;
        }

        controlFrames.Enqueue(frame);
    }

    public IReadOnlyList<FensalirAudioControlFrame> DrainControlFrames(int maxFrames = 16)
    {
        var drained = new List<FensalirAudioControlFrame>();
        while (drained.Count < maxFrames && controlFrames.TryDequeue(out var frame))
        {
            drained.Add(frame);
        }

        return drained;
    }

    public void EnqueueStreamingDspProgram(FensalirStreamingDspProgram program)
    {
        if (string.IsNullOrWhiteSpace(program.ProfileId) ||
            string.IsNullOrWhiteSpace(program.FaustName) ||
            string.IsNullOrWhiteSpace(program.FaustSource))
        {
            return;
        }

        streamingDspPrograms.Enqueue(program);
    }

    public IReadOnlyList<FensalirStreamingDspProgram> DrainStreamingDspPrograms(int maxPrograms = 4)
    {
        var drained = new List<FensalirStreamingDspProgram>();
        while (drained.Count < maxPrograms && streamingDspPrograms.TryDequeue(out var program))
        {
            drained.Add(program);
        }

        return drained;
    }

    public void EnqueueStreamingAudioBlock(FensalirStreamingAudioBlock block)
    {
        if (string.IsNullOrWhiteSpace(block.ProfileId) || block.FrameCount <= 0 || block.SampleRate <= 0 || block.Channels.Count == 0)
        {
            return;
        }

        streamingAudioBlocks.Enqueue(block);
    }

    public IReadOnlyList<FensalirStreamingAudioBlock> DrainStreamingAudioBlocks(int maxBlocks = 32)
    {
        var drained = new List<FensalirStreamingAudioBlock>();
        while (drained.Count < maxBlocks && streamingAudioBlocks.TryDequeue(out var block))
        {
            drained.Add(block);
        }

        return drained;
    }
}

public sealed record FensalirPcmAudioChunk(float[] MonoSamples, int SampleRate, float LeftGain = 1.0f, float RightGain = 1.0f);

public sealed record FensalirAudioControlFrame(
    string ProfileId,
    string ReferenceSourceId,
    double ReferenceHoldbackSamples,
    IReadOnlyList<FensalirAudioControlCommand> Commands,
    int TruncatedSourceCount,
    long Sequence);

public sealed record FensalirAudioControlCommand(
    string SourceId,
    double TargetDelaySamples,
    double ResampleRatio,
    double Confidence,
    IReadOnlyDictionary<string, float> Controls);

public sealed record FensalirStreamingDspProgram(
    string ProfileId,
    string FaustName,
    string FaustSource,
    int Revision,
    float ProbeDurationSeconds = 0.05f,
    IReadOnlyList<FensalirStreamingDspOutputStem>? OutputStems = null);

public sealed record FensalirStreamingDspOutputStem(
    int ChannelIndex,
    string StemId,
    string DisplayName = "",
    string SourceId = "");

public sealed record FensalirStreamingAudioBlock(
    string ProfileId,
    IReadOnlyList<FensalirStreamingAudioChannel> Channels,
    int FrameCount,
    int SampleRate,
    long Sequence,
    int MonitorLeftChannel = -1,
    int MonitorRightChannel = -1);

public sealed record FensalirStreamingAudioChannel(
    int ChannelIndex,
    string SourceId,
    float[] Samples);

public sealed record FensalirAudioStemFrame(
    string ProfileId,
    IReadOnlyList<FensalirAudioStemChannel> Channels,
    int FrameCount,
    int SampleRate,
    long Sequence);

public sealed record FensalirAudioStemChannel(
    int ChannelIndex,
    string StemId,
    string DisplayName,
    string SourceId,
    float[] Samples);

public interface IFensalirAudioStemBus
{
    void Publish(FensalirAudioStemFrame frame);

    IReadOnlyList<FensalirAudioStemFrame> DrainPublishedFrames(int maxFrames = 64);

    FensalirAudioStemFrame? LatestFrame(string profileId);
}

public sealed class FensalirSynthDocument
{
    private readonly List<FensalirSynthPatch> patches = [];

    public static FensalirSynthDocument Empty { get; } = new();

    public bool Enabled { get; init; } = true;

    public float MasterGain { get; init; } = 0.55f;

    public IReadOnlyList<FensalirSynthPatch> Patches => patches;

    public static FensalirSynthDocument Combine(params FensalirSynthDocument[] documents)
    {
        var combined = new FensalirSynthDocument
        {
            Enabled = documents.Any(document => document.Enabled),
            MasterGain = documents.Length == 0 ? 1.0f : documents.Max(document => document.MasterGain)
        };
        foreach (var document in documents)
        {
            if (!document.Enabled)
            {
                continue;
            }

            foreach (var patch in document.Patches)
            {
                combined.patches.Add(patch);
            }
        }

        return combined;
    }

    public FensalirSynthDocument Patch(
        string id,
        string script,
        FensalirSynthTrigger trigger,
        float gain = 1.0f,
        int faustCompileRevision = 0,
        string? faustName = null,
        Action<FensalirSynthPatchStatus>? statusSink = null)
    {
        patches.Add(new FensalirSynthPatch(id, script, trigger, gain, faustCompileRevision, faustName ?? id, statusSink));
        return this;
    }
}

public sealed record FensalirSynthPatch(
    string Id,
    string Script,
    FensalirSynthTrigger Trigger,
    float Gain = 1.0f,
    int FaustCompileRevision = 0,
    string FaustName = "fensalir_patch",
    Action<FensalirSynthPatchStatus>? StatusSink = null);

public sealed record FensalirSynthPatchStatus(
    string Id,
    FensalirSynthPatchCompileState State,
    string Message,
    int Revision,
    double ChangedAtSeconds);

public enum FensalirSynthPatchCompileState
{
    Idle,
    Queued,
    Compiling,
    Ready,
    Failed
}

public readonly record struct FensalirSynthTrigger(float IntervalSeconds, float PhaseSeconds = 0.0f, int FireRevision = 0)
{
    public static FensalirSynthTrigger Repeat(float intervalSeconds, float phaseSeconds = 0.0f) =>
        new(MathF.Max(0.001f, intervalSeconds), phaseSeconds);

    public static FensalirSynthTrigger Manual(int fireRevision) =>
        new(float.PositiveInfinity, 0.0f, fireRevision);
}
