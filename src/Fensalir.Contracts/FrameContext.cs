namespace Fensalir.Contracts;

/// <summary>
/// Per-frame context passed from the D3D12 host to an <see cref="IFensalirClient"/>.
/// Contains zero Vortice types so clients stay decoupled from the graphics API.
/// </summary>
public readonly record struct FrameContext(
    ulong FrameIndex,
    int SlotIndex,
    uint Width,
    uint Height,
    float TimeSeconds,
    float DeltaSeconds,
    bool Headless);

/// <summary>
/// Minimal client-facing encoder seam for submitting work within a frame.
/// </summary>
public interface IFrameEncoder
{
    FrameContext Context { get; }

    /// <summary>
    /// Enqueue a GPU-side wait on the direct queue for a compute token before subsequent graphics work.
    /// </summary>
    void WaitForCompute(ComputeToken token);

    /// <summary>
    /// Clears the current frame's render target to the specified RGBA color.
    /// </summary>
    void ClearColor(float r, float g, float b, float a = 1.0f);
}
