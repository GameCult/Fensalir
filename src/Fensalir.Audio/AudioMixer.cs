using System.Numerics;

namespace Fensalir.Audio;

public readonly record struct AudioVoiceHandle(uint Slot, uint Generation)
{
    public static AudioVoiceHandle Invalid => default;

    public bool IsValid => Generation != 0;
}

public readonly record struct AudioListener(Vector3 Position, Vector3 Forward, Vector3 Up)
{
    public static AudioListener Default => new(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
}

public readonly record struct AudioSpatialParams(
    Vector3 WorldPosition,
    float MinDistance = 1f,
    float MaxDistance = 50f,
    float Rolloff = 1f);

public enum AudioBus
{
    Master,
    Music,
    Sfx,
    Ambient,
    Ui
}

public readonly record struct AudioPlayOptions(
    float Gain = 1f,
    float Pitch = 1f,
    float Pan = 0f,
    bool Loop = false,
    int LoopStartFrame = 0,
    int LoopEndFrame = -1,
    AudioBus Bus = AudioBus.Sfx,
    AudioSpatialParams? Spatial = null)
{
    public AudioPlayOptions()
        : this(1f, 1f, 0f, false, 0, -1, AudioBus.Sfx, null)
    {
    }
}

/// <summary>
/// Thread-safe polyphonic stereo audio mixer with fractional resampling, click-free looping,
/// per-block gain ramping, 3D spatialization, generational handles, and soft limiting.
/// </summary>
public sealed class AudioMixer
{
    private const float MinPitch = 0.01f;
    private const float MaxPitch = 8.0f;
    private const float MaxGain = 16.0f;

    private readonly object sync = new();
    private readonly VoiceSlot[] slots;
    private readonly float[] busGains;
    private readonly SoftLimiter masterLimiter;

    private int sampleRate;
    private float masterGain = 1.0f;
    private AudioListener listener = AudioListener.Default;
    private ulong playSequence;

    public AudioMixer(int sampleRate = 48_000, int maxVoices = 128, SoftLimiter? masterLimiter = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxVoices);

        this.sampleRate = sampleRate;
        this.masterLimiter = masterLimiter ?? new SoftLimiter();
        slots = new VoiceSlot[maxVoices];
        for (var i = 0; i < maxVoices; i++)
        {
            slots[i] = new VoiceSlot();
        }

        busGains = new float[Enum.GetValues<AudioBus>().Length];
        Array.Fill(busGains, 1.0f);
    }

    public int SampleRate
    {
        get
        {
            lock (sync)
            {
                return sampleRate;
            }
        }
    }

    public int ActiveVoiceCount
    {
        get
        {
            lock (sync)
            {
                var count = 0;
                for (var i = 0; i < slots.Length; i++)
                {
                    if (slots[i].Active)
                    {
                        count++;
                    }
                }

                return count;
            }
        }
    }

    public void SetSampleRate(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        lock (sync)
        {
            this.sampleRate = sampleRate;
        }
    }

    public void SetMasterGain(float gain)
    {
        var clamped = SanitizeGain(gain);
        lock (sync)
        {
            masterGain = clamped;
            busGains[(int)AudioBus.Master] = clamped;
        }
    }

    public void SetBusGain(AudioBus bus, float gain)
    {
        var index = (int)bus;
        if ((uint)index >= (uint)busGains.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(bus));
        }

        var clamped = SanitizeGain(gain);
        lock (sync)
        {
            busGains[index] = clamped;
            if (bus == AudioBus.Master)
            {
                masterGain = clamped;
            }
        }
    }

    public void SetListener(AudioListener listener)
    {
        var sanitized = IsFiniteVector(listener.Position)
            ? listener
            : listener with { Position = Vector3.Zero };
        lock (sync)
        {
            this.listener = sanitized;
        }
    }

    public AudioVoiceHandle Play(AudioClip clip, AudioPlayOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (clip.FrameCount == 0)
        {
            return AudioVoiceHandle.Invalid;
        }

        var opt = options ?? new AudioPlayOptions();
        if ((uint)opt.Bus >= (uint)busGains.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid AudioBus value.");
        }

        var loopStart = Math.Clamp(opt.LoopStartFrame, 0, Math.Max(0, clip.FrameCount - 1));
        var loopEnd = opt.LoopEndFrame < 0
            ? clip.FrameCount
            : Math.Clamp(opt.LoopEndFrame, loopStart + 1, clip.FrameCount);

        lock (sync)
        {
            var slotIndex = AllocateSlotLocked();
            var slot = slots[slotIndex];
            slot.Generation = NextGeneration(slot.Generation);
            slot.Active = true;
            slot.PlayOrder = ++playSequence;
            slot.Clip = clip;
            slot.FramePosition = 0.0;
            slot.Gain = SanitizeGain(opt.Gain);
            slot.Pitch = float.IsFinite(opt.Pitch) ? Math.Clamp(opt.Pitch, MinPitch, MaxPitch) : 1.0f;
            slot.Pan = float.IsFinite(opt.Pan) ? Math.Clamp(opt.Pan, -1.0f, 1.0f) : 0.0f;
            slot.Loop = opt.Loop;
            slot.LoopStartFrame = loopStart;
            slot.LoopEndFrame = loopEnd;
            slot.Bus = opt.Bus;
            slot.Spatial = opt.Spatial is { } sp ? SanitizeSpatial(sp) : null;
            slot.UseExplicitStereoGain = false;
            slot.ExplicitLeftGain = 1.0f;
            slot.ExplicitRightGain = 1.0f;

            ComputeTargetGainsLocked(slot, out var targetL, out var targetR);
            slot.CurrentLeftGain = targetL;
            slot.CurrentRightGain = targetR;

            return new AudioVoiceHandle((uint)slotIndex, slot.Generation);
        }
    }

    public AudioVoiceHandle PlayOneShotStereoGain(
        AudioClip clip,
        float leftGain,
        float rightGain,
        AudioBus bus = AudioBus.Sfx)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (clip.FrameCount == 0)
        {
            return AudioVoiceHandle.Invalid;
        }

        if ((uint)bus >= (uint)busGains.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(bus));
        }

        var safeL = SanitizeGain(leftGain);
        var safeR = SanitizeGain(rightGain);

        lock (sync)
        {
            var slotIndex = AllocateSlotLocked();
            var slot = slots[slotIndex];
            slot.Generation = NextGeneration(slot.Generation);
            slot.Active = true;
            slot.PlayOrder = ++playSequence;
            slot.Clip = clip;
            slot.FramePosition = 0.0;
            slot.Gain = 1.0f;
            slot.Pitch = 1.0f;
            slot.Pan = 0.0f;
            slot.Loop = false;
            slot.LoopStartFrame = 0;
            slot.LoopEndFrame = clip.FrameCount;
            slot.Bus = bus;
            slot.Spatial = null;
            slot.UseExplicitStereoGain = true;
            slot.ExplicitLeftGain = safeL;
            slot.ExplicitRightGain = safeR;

            ComputeTargetGainsLocked(slot, out var targetL, out var targetR);
            slot.CurrentLeftGain = targetL;
            slot.CurrentRightGain = targetR;

            return new AudioVoiceHandle((uint)slotIndex, slot.Generation);
        }
    }

    public bool SetGain(AudioVoiceHandle handle, float gain)
    {
        var clamped = SanitizeGain(gain);
        lock (sync)
        {
            if (!TryGetActiveSlotLocked(handle, out var slot))
            {
                return false;
            }

            slot.Gain = clamped;
            return true;
        }
    }

    public bool SetPitch(AudioVoiceHandle handle, float pitch)
    {
        if (!float.IsFinite(pitch))
        {
            return false;
        }

        lock (sync)
        {
            if (!TryGetActiveSlotLocked(handle, out var slot))
            {
                return false;
            }

            slot.Pitch = Math.Clamp(pitch, MinPitch, MaxPitch);
            return true;
        }
    }

    public bool SetPan(AudioVoiceHandle handle, float pan)
    {
        if (!float.IsFinite(pan))
        {
            return false;
        }

        lock (sync)
        {
            if (!TryGetActiveSlotLocked(handle, out var slot))
            {
                return false;
            }

            slot.UseExplicitStereoGain = false;
            slot.Spatial = null;
            slot.Pan = Math.Clamp(pan, -1.0f, 1.0f);
            return true;
        }
    }

    public bool SetPosition(AudioVoiceHandle handle, Vector3 worldPosition)
    {
        if (!IsFiniteVector(worldPosition))
        {
            return false;
        }

        lock (sync)
        {
            if (!TryGetActiveSlotLocked(handle, out var slot))
            {
                return false;
            }

            slot.UseExplicitStereoGain = false;
            slot.Spatial = slot.Spatial is { } existing
                ? SanitizeSpatial(existing with { WorldPosition = worldPosition })
                : new AudioSpatialParams(worldPosition);
            return true;
        }
    }

    public bool SetLooping(AudioVoiceHandle handle, bool loop)
    {
        lock (sync)
        {
            if (!TryGetActiveSlotLocked(handle, out var slot))
            {
                return false;
            }

            slot.Loop = loop;
            return true;
        }
    }

    public bool Stop(AudioVoiceHandle handle)
    {
        lock (sync)
        {
            if (!TryGetActiveSlotLocked(handle, out var slot))
            {
                return false;
            }

            DeactivateSlot(slot);
            return true;
        }
    }

    public bool IsPlaying(AudioVoiceHandle handle)
    {
        lock (sync)
        {
            return TryGetActiveSlotLocked(handle, out _);
        }
    }

    public void StopAll()
    {
        lock (sync)
        {
            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i].Active)
                {
                    DeactivateSlot(slots[i]);
                }
            }
        }
    }

    public void Mix(Span<float> interleavedStereo, int frameCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameCount);
        if (frameCount == 0)
        {
            return;
        }

        var sampleCount = frameCount * 2;
        if (interleavedStereo.Length < sampleCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(interleavedStereo),
                $"Destination buffer length ({interleavedStereo.Length}) is smaller than required stereo samples ({sampleCount}).");
        }

        var output = interleavedStereo[..sampleCount];
        output.Clear();

        lock (sync)
        {
            var outRate = (double)sampleRate;
            for (var i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                if (!slot.Active || slot.Clip is null)
                {
                    continue;
                }

                MixVoiceLocked(slot, output, frameCount, outRate);
            }
        }

        masterLimiter.Process(output);
    }

    private void MixVoiceLocked(VoiceSlot slot, Span<float> output, int frameCount, double outputSampleRate)
    {
        var clip = slot.Clip!;
        var clipSamples = clip.Samples.Span;
        var clipFrames = clip.FrameCount;
        var clipChannels = clip.Channels;
        var step = (clip.SampleRate / outputSampleRate) * slot.Pitch;

        ComputeTargetGainsLocked(slot, out var targetL, out var targetR);
        var curL = slot.CurrentLeftGain;
        var curR = slot.CurrentRightGain;
        var stepL = (targetL - curL) / frameCount;
        var stepR = (targetR - curR) / frameCount;

        var pos = slot.FramePosition;
        var loop = slot.Loop;
        var loopStart = slot.LoopStartFrame;
        var loopEnd = slot.LoopEndFrame;
        var loopLength = loopEnd - loopStart;
        var treatStereoAsDualChannel = clipChannels == 2 && (slot.UseExplicitStereoGain || slot.Spatial is null);

        for (var f = 0; f < frameCount; f++)
        {
            int i0;
            int i1;
            float frac;

            if (loop && loopLength > 0)
            {
                if (pos >= loopEnd)
                {
                    pos = loopStart + ((pos - loopStart) % loopLength);
                }

                i0 = (int)pos;
                frac = (float)(pos - i0);
                i1 = i0 + 1;
                if (i1 >= loopEnd)
                {
                    i1 = loopStart;
                }
            }
            else
            {
                if (pos >= clipFrames)
                {
                    DeactivateSlot(slot);
                    return;
                }

                i0 = (int)pos;
                frac = (float)(pos - i0);
                i1 = i0 + 1 < clipFrames ? i0 + 1 : i0;
            }

            if (clipChannels == 1)
            {
                var s0 = clipSamples[i0];
                var s1 = clipSamples[i1];
                var sample = s0 + (s1 - s0) * frac;
                output[f * 2] += sample * curL;
                output[f * 2 + 1] += sample * curR;
            }
            else
            {
                var base0 = i0 * 2;
                var base1 = i1 * 2;
                var sL = clipSamples[base0] + (clipSamples[base1] - clipSamples[base0]) * frac;
                var sR = clipSamples[base0 + 1] + (clipSamples[base1 + 1] - clipSamples[base0 + 1]) * frac;
                if (treatStereoAsDualChannel)
                {
                    output[f * 2] += sL * curL;
                    output[f * 2 + 1] += sR * curR;
                }
                else
                {
                    var mono = (sL + sR) * 0.5f;
                    output[f * 2] += mono * curL;
                    output[f * 2 + 1] += mono * curR;
                }
            }

            curL += stepL;
            curR += stepR;
            pos += step;

            if (!loop && pos >= clipFrames)
            {
                DeactivateSlot(slot);
                return;
            }
        }

        if (loop && loopLength > 0 && pos >= loopEnd)
        {
            pos = loopStart + ((pos - loopStart) % loopLength);
        }

        slot.FramePosition = pos;
        slot.CurrentLeftGain = targetL;
        slot.CurrentRightGain = targetR;
    }

    private void ComputeTargetGainsLocked(VoiceSlot slot, out float leftGain, out float rightGain)
    {
        var busFactor = slot.Bus == AudioBus.Master
            ? masterGain
            : masterGain * busGains[(int)slot.Bus];

        if (slot.UseExplicitStereoGain)
        {
            leftGain = slot.ExplicitLeftGain * slot.Gain * busFactor;
            rightGain = slot.ExplicitRightGain * slot.Gain * busFactor;
            return;
        }

        var totalGain = slot.Gain * busFactor;
        if (slot.Spatial is { } spatial)
        {
            ComputeSpatialGains(spatial, listener, out var attenuation, out var spatialPan);
            var combinedGain = totalGain * attenuation;
            leftGain = combinedGain * MathF.Sqrt((1.0f - spatialPan) * 0.5f);
            rightGain = combinedGain * MathF.Sqrt((1.0f + spatialPan) * 0.5f);
            return;
        }

        var clipChannels = slot.Clip?.Channels ?? 1;
        if (clipChannels == 2)
        {
            // Stereo clip without spatialization preserves unity at center pan and attenuates opposite side.
            leftGain = totalGain * MathF.Min(1.0f, 1.0f - slot.Pan);
            rightGain = totalGain * MathF.Min(1.0f, 1.0f + slot.Pan);
            return;
        }

        leftGain = totalGain * MathF.Sqrt((1.0f - slot.Pan) * 0.5f);
        rightGain = totalGain * MathF.Sqrt((1.0f + slot.Pan) * 0.5f);
    }

    private static void ComputeSpatialGains(
        AudioSpatialParams spatial,
        AudioListener listener,
        out float attenuation,
        out float pan)
    {
        var safeSpatial = SanitizeSpatial(spatial);
        var listenerPos = IsFiniteVector(listener.Position) ? listener.Position : Vector3.Zero;
        var delta = safeSpatial.WorldPosition - listenerPos;
        var dist = delta.Length();

        var minD = safeSpatial.MinDistance;
        var maxD = safeSpatial.MaxDistance;
        var rolloff = safeSpatial.Rolloff;

        if (!float.IsFinite(dist) || dist >= maxD)
        {
            attenuation = 0.0f;
            pan = 0.0f;
            return;
        }

        if (dist <= minD)
        {
            attenuation = 1.0f;
        }
        else
        {
            var invClamped = minD / (minD + rolloff * (dist - minD));
            var t = (dist - minD) / (maxD - minD);
            var smoothFade = 1.0f - t * t * (3.0f - 2.0f * t);
            attenuation = invClamped * smoothFade;
        }

        if (dist < 1e-5f)
        {
            pan = 0.0f;
            return;
        }

        var forward = NormalizeSafe(listener.Forward, -Vector3.UnitZ);
        var up = NormalizeSafe(listener.Up, Vector3.UnitY);
        var right = NormalizeSafe(Vector3.Cross(forward, up), Vector3.UnitX);
        var dir = delta / dist;
        pan = Math.Clamp(Vector3.Dot(dir, right), -1.0f, 1.0f);
    }

    private static float SanitizeGain(float gain) =>
        float.IsFinite(gain) ? Math.Clamp(gain, 0.0f, MaxGain) : 0.0f;

    private static bool IsFiniteVector(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static AudioSpatialParams SanitizeSpatial(AudioSpatialParams spatial)
    {
        var pos = IsFiniteVector(spatial.WorldPosition) ? spatial.WorldPosition : Vector3.Zero;
        var minDist = float.IsFinite(spatial.MinDistance) ? MathF.Max(0.001f, spatial.MinDistance) : 1.0f;
        var maxDist = float.IsFinite(spatial.MaxDistance)
            ? MathF.Max(minDist + 0.001f, spatial.MaxDistance)
            : MathF.Max(minDist + 0.001f, 50.0f);
        var rolloff = float.IsFinite(spatial.Rolloff) ? MathF.Max(0.0f, spatial.Rolloff) : 1.0f;
        return new AudioSpatialParams(pos, minDist, maxDist, rolloff);
    }

    private static Vector3 NormalizeSafe(Vector3 v, Vector3 fallback)
    {
        var lenSq = v.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq <= 1e-12f)
        {
            return fallback;
        }

        return v / MathF.Sqrt(lenSq);
    }

    private int AllocateSlotLocked()
    {
        for (var i = 0; i < slots.Length; i++)
        {
            if (!slots[i].Active)
            {
                return i;
            }
        }

        // Evict oldest non-looping voice first; fall back to oldest looping voice if all are looping.
        var bestNonLoopIndex = -1;
        var bestNonLoopOrder = ulong.MaxValue;
        var bestAnyIndex = 0;
        var bestAnyOrder = ulong.MaxValue;

        for (var i = 0; i < slots.Length; i++)
        {
            var slot = slots[i];
            if (!slot.Loop && slot.PlayOrder < bestNonLoopOrder)
            {
                bestNonLoopOrder = slot.PlayOrder;
                bestNonLoopIndex = i;
            }

            if (slot.PlayOrder < bestAnyOrder)
            {
                bestAnyOrder = slot.PlayOrder;
                bestAnyIndex = i;
            }
        }

        var victimIndex = bestNonLoopIndex >= 0 ? bestNonLoopIndex : bestAnyIndex;
        DeactivateSlot(slots[victimIndex]);
        return victimIndex;
    }

    private bool TryGetActiveSlotLocked(AudioVoiceHandle handle, out VoiceSlot slot)
    {
        if (handle.IsValid && handle.Slot < (uint)slots.Length)
        {
            var candidate = slots[(int)handle.Slot];
            if (candidate.Active && candidate.Generation == handle.Generation)
            {
                slot = candidate;
                return true;
            }
        }

        slot = null!;
        return false;
    }

    private static void DeactivateSlot(VoiceSlot slot)
    {
        slot.Active = false;
        slot.Clip = null;
    }

    private static uint NextGeneration(uint current)
    {
        var next = unchecked(current + 1);
        return next == 0 ? 1u : next;
    }

    private sealed class VoiceSlot
    {
        public bool Active;
        public uint Generation;
        public ulong PlayOrder;
        public AudioClip? Clip;
        public double FramePosition;
        public float Gain;
        public float Pitch;
        public float Pan;
        public bool Loop;
        public int LoopStartFrame;
        public int LoopEndFrame;
        public AudioBus Bus;
        public AudioSpatialParams? Spatial;
        public bool UseExplicitStereoGain;
        public float ExplicitLeftGain;
        public float ExplicitRightGain;
        public float CurrentLeftGain;
        public float CurrentRightGain;
    }
}
