using Fensalir.Contracts;
using Fensalir.Contracts.Audio;
using Fensalir.Contracts.Input;

namespace Fensalir.Sample.Minimal;

public sealed class MinimalClient : IFensalirClient
{
    private float timeSeconds;

    public FensalirRuntimeOptions Options { get; private set; }

    public FensalirAudioDocument Audio { get; } = new();

    public FensalirSynthDocument Synth { get; } = FensalirSynthDocument.Empty;

    public void Start()
    {
        Console.WriteLine("Minimal Fensalir v2 client booted.");
    }

    public void Update(float deltaSeconds, InputState input)
    {
        timeSeconds += MathF.Max(deltaSeconds, 0.0f);
    }

    public void EncodeFrame(IFrameEncoder encoder)
    {
        _ = timeSeconds;
    }

    public void FlushState()
    {
    }

    public void Dispose()
    {
    }

    internal void SetOptions(FensalirRuntimeOptions options) => Options = options;
}

public sealed class MinimalClientFactory : IFensalirClientFactory
{
    public IFensalirClient Create(FensalirRuntimeOptions options)
    {
        var client = new MinimalClient();
        client.SetOptions(options);
        return client;
    }
}
