using System.Collections.Concurrent;
using Fensalir.Contracts.Audio;

namespace Fensalir.Host.Audio;

internal sealed class FensalirAudioStemBus : IFensalirAudioStemBus
{
    private readonly ConcurrentQueue<FensalirAudioStemFrame> publishedFrames = new();
    private readonly ConcurrentDictionary<string, FensalirAudioStemFrame> latestFrames = new(StringComparer.Ordinal);

    public void Publish(FensalirAudioStemFrame frame)
    {
        if (string.IsNullOrWhiteSpace(frame.ProfileId) ||
            frame.FrameCount <= 0 ||
            frame.SampleRate <= 0 ||
            frame.Channels.Count == 0)
        {
            return;
        }

        publishedFrames.Enqueue(frame);
        latestFrames[frame.ProfileId] = frame;
    }

    public IReadOnlyList<FensalirAudioStemFrame> DrainPublishedFrames(int maxFrames = 64)
    {
        var drained = new List<FensalirAudioStemFrame>();
        var count = Math.Max(0, maxFrames);
        while (drained.Count < count && publishedFrames.TryDequeue(out var frame))
        {
            drained.Add(frame);
        }

        return drained;
    }

    public FensalirAudioStemFrame? LatestFrame(string profileId)
    {
        return latestFrames.TryGetValue(profileId, out var frame) ? frame : null;
    }
}
