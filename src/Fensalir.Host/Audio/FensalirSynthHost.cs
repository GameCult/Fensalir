using AquaSynth.Faust;
using Fensalir.Audio;
using Fensalir.Contracts.Audio;

namespace Fensalir.Host.Audio;

internal sealed class FensalirSynthHost : IDisposable
{
    private const float CompileDebounceSeconds = 0.75f;
    private static readonly bool TraceAudio = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AQUARIUM_AUDIO_TRACE"));

    private readonly Dictionary<string, PatchRuntime> patches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FensalirAudioControlFrame> latestControlFrames = new(StringComparer.Ordinal);
    private readonly FensalirStreamingDspHost streamingDsp = new();
    private readonly IFensalirAudioStemBus audioStemBus;
    private readonly AudioMixer audioMixer = new();
    private readonly WasapiAudioOutput audioOutput;
    private readonly AquaSynthPatchCompiler patchCompiler = new(new AquaSynthNativeOptions(DspSourceDirectory: Path.Combine(AppContext.BaseDirectory, "Synth")));
    private float timeSeconds;

    public FensalirSynthHost(IFensalirAudioStemBus? audioStemBus = null)
    {
        this.audioStemBus = audioStemBus ?? new FensalirAudioStemBus();
        audioOutput = new WasapiAudioOutput(audioMixer);
    }

    public void Update(FensalirSynthDocument synth, FensalirAudioDocument audio, float deltaSeconds)
    {
        timeSeconds += Math.Max(deltaSeconds, 0.0f);
        foreach (var chunk in audio.DrainPcmChunks())
        {
            if (TraceAudio)
            {
                Console.WriteLine(
                    $"Aquarium audio drain: frames={chunk.MonoSamples.Length} sampleRate={chunk.SampleRate} leftGain={chunk.LeftGain:0.###} rightGain={chunk.RightGain:0.###}");
            }

            audioMixer.PlayOneShotStereoGain(
                AudioClip.FromMono(chunk.MonoSamples, chunk.SampleRate),
                chunk.LeftGain,
                chunk.RightGain);
        }

        foreach (var program in audio.DrainStreamingDspPrograms())
        {
            if (streamingDsp.UpsertProgram(program))
            {
                if (TraceAudio)
                {
                    Console.WriteLine(
                        $"Aquarium streaming DSP loaded: profile={program.ProfileId} faust={program.FaustName} revision={program.Revision}");
                }
            }
            else
            {
                Console.WriteLine($"Aquarium streaming DSP `{program.ProfileId}` compile failed: {streamingDsp.LastError}");
            }
        }

        foreach (var controlFrame in audio.DrainControlFrames())
        {
            latestControlFrames[controlFrame.ProfileId] = controlFrame;
            if (!streamingDsp.ApplyControls(controlFrame) && TraceAudio)
            {
                Console.WriteLine($"Aquarium audio control pending: {streamingDsp.LastError}");
            }

            if (TraceAudio)
            {
                Console.WriteLine(
                    $"Aquarium audio control: profile={controlFrame.ProfileId} reference={controlFrame.ReferenceSourceId} refHold={controlFrame.ReferenceHoldbackSamples:0.###} commands={controlFrame.Commands.Count} truncated={controlFrame.TruncatedSourceCount} seq={controlFrame.Sequence}");
            }
        }

        foreach (var block in audio.DrainStreamingAudioBlocks())
        {
            if (!streamingDsp.ProcessBlock(block, out var stemFrame))
            {
                if (TraceAudio)
                {
                    Console.WriteLine($"Aquarium streaming DSP block skipped: {streamingDsp.LastError}");
                }

                continue;
            }

            audioStemBus.Publish(stemFrame);
            PlayMonitorOutputs(block, stemFrame);
        }

        if (!synth.Enabled)
        {
            return;
        }

        foreach (var patch in synth.Patches)
        {
            var runtime = GetRuntime(patch);
            UpdatePatch(runtime, patch);
            PublishStatus(runtime, patch);
            var pendingFireReady = false;
            lock (runtime.Sync)
            {
                pendingFireReady = runtime.PendingFire && runtime.Compiled is not null && runtime.ReadyKey == runtime.DesiredKey;
                if (pendingFireReady)
                {
                    runtime.PendingFire = false;
                }
            }

            if (pendingFireReady)
            {
                Play(runtime, patch, synth.MasterGain);
            }

            if (ShouldTrigger(runtime, patch.Trigger, timeSeconds - deltaSeconds, timeSeconds))
            {
                Play(runtime, patch, synth.MasterGain);
            }
        }
    }

    private void PlayMonitorOutputs(FensalirStreamingAudioBlock block, FensalirAudioStemFrame stemFrame)
    {
        if (block.MonitorLeftChannel < 0 && block.MonitorRightChannel < 0)
        {
            return;
        }

        var outputs = stemFrame.Channels;
        var left = outputs.FirstOrDefault(channel => channel.ChannelIndex == block.MonitorLeftChannel)?.Samples;
        var right = outputs.FirstOrDefault(channel => channel.ChannelIndex == block.MonitorRightChannel)?.Samples;
        if (left is null && block.MonitorLeftChannel >= 0 && block.MonitorLeftChannel < outputs.Count)
        {
            left = outputs[block.MonitorLeftChannel].Samples;
        }

        if (right is null && block.MonitorRightChannel >= 0 && block.MonitorRightChannel < outputs.Count)
        {
            right = outputs[block.MonitorRightChannel].Samples;
        }

        var leftSamples = left;
        var rightSamples = right;
        if (leftSamples is null && rightSamples is null)
        {
            return;
        }

        var frameCount = Math.Min(block.FrameCount, Math.Max(leftSamples?.Length ?? 0, rightSamples?.Length ?? 0));
        var mono = new float[frameCount];
        for (var index = 0; index < frameCount; index++)
        {
            mono[index] = Math.Clamp(((leftSamples?[index] ?? 0.0f) + (rightSamples?[index] ?? 0.0f)) * 0.5f, -1.0f, 1.0f);
        }

        audioMixer.PlayOneShotStereoGain(AudioClip.FromMono(mono, block.SampleRate), 1.0f, 1.0f);
    }

    private PatchRuntime GetRuntime(FensalirSynthPatch patch)
    {
        if (patches.TryGetValue(patch.Id, out var runtime))
        {
            return runtime;
        }

        runtime = new PatchRuntime(patch.Id);
        patches.Add(patch.Id, runtime);
        return runtime;
    }

    private void UpdatePatch(PatchRuntime runtime, FensalirSynthPatch patch)
    {
        var identity = Identity(patch);
        var desiredKey = identity.CompileKey;
        if (runtime.DesiredKey != desiredKey)
        {
            runtime.DesiredKey = desiredKey;
            runtime.FailedKey = "";
            runtime.ScriptChangedAt = timeSeconds;
            runtime.SoundCache.Clear();
            if (runtime.State != FensalirSynthPatchCompileState.Compiling)
            {
                SetStatus(runtime, FensalirSynthPatchCompileState.Queued, "waiting for edit pause", patch.FaustCompileRevision);
            }
        }

        if (runtime.State == FensalirSynthPatchCompileState.Compiling ||
            runtime.ReadyKey == desiredKey ||
            runtime.FailedKey == desiredKey ||
            runtime.DesiredKey != desiredKey ||
            timeSeconds - runtime.ScriptChangedAt < CompileDebounceSeconds)
        {
            return;
        }

        StartCompile(runtime, patch, identity, desiredKey);
    }

    private void StartCompile(
        PatchRuntime runtime,
        FensalirSynthPatch patch,
        AquaSynthCompileIdentity identity,
        string compileKey)
    {
        SetStatus(runtime, FensalirSynthPatchCompileState.Compiling, "compiling AquaSynth DSP", patch.FaustCompileRevision);
        var patchId = patch.Id;
        var revision = patch.FaustCompileRevision;

        runtime.CompileTask = Task.Run(() =>
        {
            try
            {
                if (!patchCompiler.TryCompileScript(identity, out var compiled, out var error))
                {
                    lock (runtime.Sync)
                    {
                        runtime.Compiled?.Dispose();
                        runtime.Compiled = null;
                        runtime.ReadyKey = "";
                        runtime.FailedKey = compileKey;
                        runtime.SoundCache.Clear();
                        runtime.CompileTask = null;
                        runtime.SetStatus(FensalirSynthPatchCompileState.Failed, error ?? "AquaSynth patch compiler unavailable", revision, timeSeconds);
                    }

                    Console.WriteLine($"Aquarium synth patch `{patchId}` AquaSynth compile failed: {error}");
                    return;
                }

                lock (runtime.Sync)
                {
                    runtime.Compiled?.Dispose();
                    runtime.Compiled = compiled;
                    runtime.ReadyKey = compileKey;
                    runtime.FailedKey = "";
                    runtime.SoundCache.Clear();
                    runtime.CompileTask = null;
                    runtime.SetStatus(FensalirSynthPatchCompileState.Ready, $"ready in {compiled!.Manifest.CompileMilliseconds:0} ms", revision, timeSeconds);
                }

                Console.WriteLine($"Aquarium synth patch `{patchId}` compiled by AquaSynth in {compiled!.Manifest.CompileMilliseconds:0} ms.");
            }
            catch (Exception ex)
            {
                lock (runtime.Sync)
                {
                    runtime.Compiled?.Dispose();
                    runtime.Compiled = null;
                    runtime.ReadyKey = "";
                    runtime.FailedKey = compileKey;
                    runtime.SoundCache.Clear();
                    runtime.CompileTask = null;
                    runtime.SetStatus(FensalirSynthPatchCompileState.Failed, ex.Message, revision, timeSeconds);
                }

                Console.WriteLine($"Aquarium synth patch `{patchId}` AquaSynth compile failed: {ex.Message}");
            }
        });
    }

    private void Play(PatchRuntime runtime, FensalirSynthPatch patch, float masterGain)
    {
        CachedSound? sound;
        int sampleRate;
        lock (runtime.Sync)
        {
            if (runtime.Compiled is null || runtime.ReadyKey != runtime.DesiredKey)
            {
                runtime.PendingFire = true;
                return;
            }

            sampleRate = runtime.Compiled.Manifest.SampleRate;
            var gain = patch.Gain * masterGain;
            var soundKey = gain.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            if (!runtime.SoundCache.TryGetValue(soundKey, out sound))
            {
                sound = new CachedSound(AudioClip.FromMono(runtime.Compiled.Render(gain), sampleRate));
                runtime.SoundCache[soundKey] = sound;
            }
        }

        if (sound.Clip.FrameCount == 0)
        {
            return;
        }

        audioMixer.PlayOneShotStereoGain(sound.Clip, 1.0f, 1.0f);
    }

    private void PublishStatus(PatchRuntime runtime, FensalirSynthPatch patch)
    {
        FensalirSynthPatchStatus status;
        lock (runtime.Sync)
        {
            status = runtime.Status;
        }

        patch.StatusSink?.Invoke(status);
    }

    private void SetStatus(PatchRuntime runtime, FensalirSynthPatchCompileState state, string message, int revision)
    {
        lock (runtime.Sync)
        {
            runtime.SetStatus(state, message, revision, timeSeconds);
        }
    }

    private static bool ShouldTrigger(PatchRuntime runtime, FensalirSynthTrigger trigger, float previousTime, float currentTime)
    {
        if (trigger.FireRevision > 0 && trigger.FireRevision != runtime.LastFireRevision)
        {
            runtime.LastFireRevision = trigger.FireRevision;
            return true;
        }

        if (!float.IsFinite(trigger.IntervalSeconds))
        {
            return false;
        }

        var interval = MathF.Max(trigger.IntervalSeconds, 0.001f);
        var previousBeat = MathF.Floor((previousTime - trigger.PhaseSeconds) / interval);
        var currentBeat = MathF.Floor((currentTime - trigger.PhaseSeconds) / interval);
        return currentBeat > previousBeat;
    }

    private static AquaSynthCompileIdentity Identity(FensalirSynthPatch patch) =>
        new(patch.Id, patch.FaustName, patch.Script, patch.FaustCompileRevision);

    public void Dispose()
    {
        var compileTasks = patches.Values
            .Select(runtime => runtime.CompileTask)
            .Where(task => task is not null)
            .Cast<Task>()
            .ToArray();
        if (compileTasks.Length > 0)
        {
            _ = Task.WaitAll(compileTasks, TimeSpan.FromSeconds(10.0));
        }

        foreach (var runtime in patches.Values)
        {
            runtime.Compiled?.Dispose();
        }

        streamingDsp.Dispose();
        audioOutput.Dispose();
        patchCompiler.Dispose();
    }

    private sealed class PatchRuntime(string id)
    {
        public readonly object Sync = new();
        public readonly Dictionary<string, CachedSound> SoundCache = new(StringComparer.Ordinal);
        public string DesiredKey { get; set; } = "";
        public string ReadyKey { get; set; } = "";
        public string FailedKey { get; set; } = "";
        public float ScriptChangedAt { get; set; }
        public AquaSynthCompiledPatch? Compiled { get; set; }
        public Task? CompileTask { get; set; }
        public int LastFireRevision { get; set; }
        public bool PendingFire { get; set; }
        public FensalirSynthPatchCompileState State => Status.State;
        public FensalirSynthPatchStatus Status { get; private set; } = new(id, FensalirSynthPatchCompileState.Idle, "idle", 0, 0.0);

        public void SetStatus(FensalirSynthPatchCompileState state, string message, int revision, double changedAtSeconds)
        {
            Status = new FensalirSynthPatchStatus(id, state, message, revision, changedAtSeconds);
        }
    }

    private sealed record CachedSound(AudioClip Clip);
}
