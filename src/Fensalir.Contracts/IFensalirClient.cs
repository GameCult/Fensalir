using Fensalir.Contracts.Audio;
using Fensalir.Contracts.Input;

namespace Fensalir.Contracts;

public interface IFensalirClient : IDisposable
{
    FensalirRuntimeOptions Options { get; }

    FensalirAudioDocument Audio { get; }

    FensalirSynthDocument Synth { get; }

    bool WantsPointerLock => false;

    void Start();

    void Update(float deltaSeconds, InputState input);

    void EncodeFrame(IFrameEncoder encoder);

    void FlushState();
}

public interface IFensalirClientFactory
{
    IFensalirClient Create(FensalirRuntimeOptions options);
}

public readonly record struct FensalirRuntimeOptions(
    bool Headless,
    string? CapturePath = null);
