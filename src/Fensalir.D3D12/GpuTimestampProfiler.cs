using Vortice.Direct3D12;

namespace Fensalir.D3D12;

/// <summary>
/// Reusable D3D12 GPU timestamp profiler working on either Direct or Async Compute queues.
/// Allocates one <see cref="ID3D12QueryHeap"/> (Timestamp) and per-slot readback buffers so
/// callers can resolve every frame without CPU stalls and read completed slots when the
/// frame ring rotates back around.
/// </summary>
public sealed unsafe class GpuTimestampProfiler : IDisposable
{
    private readonly ID3D12QueryHeap queryHeap;
    private readonly ID3D12Resource[] readbackBuffers;
    private readonly FrameScopeState[] frameStates;
    private readonly int maxScopes;
    private readonly int frameCount;
    private readonly ulong timestampFrequency;
    private bool disposed;

    public GpuTimestampProfiler(
        ID3D12Device device,
        ID3D12CommandQueue queue,
        int maxScopes = 16,
        int frameCount = FrameRing.DefaultFrameCount,
        string name = "Fensalir.GpuTimestampProfiler")
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(queue);
        if (maxScopes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxScopes), "maxScopes must be at least 1.");
        }

        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), "frameCount must be at least 1.");
        }

        this.maxScopes = maxScopes;
        this.frameCount = frameCount;
        timestampFrequency = queue.GetTimestampFrequency(out var freq).Success ? freq : 0UL;

        var totalQueries = (uint)(maxScopes * 2 * frameCount);
        queryHeap = device.CreateQueryHeap<ID3D12QueryHeap>(new QueryHeapDescription(QueryHeapType.Timestamp, totalQueries));
        queryHeap.Name = $"{name}.QueryHeap";

        var bufferBytes = (ulong)(maxScopes * 2 * sizeof(ulong));
        readbackBuffers = new ID3D12Resource[frameCount];
        frameStates = new FrameScopeState[frameCount];
        for (var i = 0; i < frameCount; i++)
        {
            var rb = device.CreateCommittedResource(
                HeapType.Readback,
                ResourceDescription.Buffer(bufferBytes),
                ResourceStates.CopyDest,
                null);
            rb.Name = $"{name}.Readback[{i}]";
            readbackBuffers[i] = rb;
            frameStates[i] = new FrameScopeState(maxScopes);
        }
    }

    public int MaxScopes => maxScopes;

    public int FrameCount => frameCount;

    public ulong TimestampFrequency => timestampFrequency;

    /// <summary>
    /// Resets the recorded scopes for the specified frame slot.
    /// Call once per frame slot before recording any scopes for that slot.
    /// </summary>
    public void BeginFrame(int slotIndex)
    {
        ValidateSlot(slotIndex);
        activeSlotIndex = slotIndex;
        frameStates[slotIndex].Reset();
    }

    /// <summary>
    /// Records the start timestamp for a named scope on the given command list.
    /// Must be called after <see cref="BeginFrame(int)"/> for the active slot.
    /// </summary>
    public void BeginScope(ID3D12GraphicsCommandList cmd, string name)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (disposed || activeSlotIndex < 0)
        {
            return;
        }

        var state = frameStates[activeSlotIndex];
        if (state.Count >= maxScopes)
        {
            return;
        }

        var scopeIdx = state.Count++;
        var queryIndex = GetSlotBaseQuery(activeSlotIndex) + scopeIdx * 2;
        state.Entries[scopeIdx] = new ScopeEntry(name, queryIndex, queryIndex + 1, ended: false);
        cmd.EndQuery(queryHeap, QueryType.Timestamp, (uint)queryIndex);
    }

    /// <summary>
    /// Records the end timestamp for the most recent matching un-ended scope on the given command list.
    /// </summary>
    public void EndScope(ID3D12GraphicsCommandList cmd, string name)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (disposed || activeSlotIndex < 0)
        {
            return;
        }

        var state = frameStates[activeSlotIndex];
        for (var i = state.Count - 1; i >= 0; i--)
        {
            ref var entry = ref state.Entries[i];
            if (!entry.Ended && string.Equals(entry.Name, name, StringComparison.Ordinal))
            {
                cmd.EndQuery(queryHeap, QueryType.Timestamp, (uint)entry.EndQuery);
                entry.Ended = true;
                return;
            }
        }
    }

    /// <summary>
    /// Resolves all timestamps recorded in the given frame slot into its readback buffer.
    /// Handles 0 scopes cleanly as a no-op.
    /// </summary>
    public void Resolve(ID3D12GraphicsCommandList cmd, int slotIndex)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ValidateSlot(slotIndex);
        if (disposed)
        {
            return;
        }

        var state = frameStates[slotIndex];
        if (state.Count == 0)
        {
            state.Resolved = false;
            return;
        }

        var baseQuery = (uint)GetSlotBaseQuery(slotIndex);
        var queryCount = (uint)(state.Count * 2);
        cmd.ResolveQueryData(
            queryHeap,
            QueryType.Timestamp,
            baseQuery,
            queryCount,
            readbackBuffers[slotIndex],
            0);
        state.Resolved = true;
    }

    /// <summary>
    /// Reads back resolved GPU timings (in milliseconds) for a slot whose GPU work has completed.
    /// Returns false if the slot has no resolved timestamps or if the queue reports zero frequency.
    /// </summary>
    public bool TryReadResults(int completedSlotIndex, out IReadOnlyDictionary<string, double> msByScope)
    {
        ValidateSlot(completedSlotIndex);
        if (disposed || timestampFrequency == 0)
        {
            msByScope = EmptyResults;
            return false;
        }

        var state = frameStates[completedSlotIndex];
        if (!state.Resolved || state.Count == 0)
        {
            msByScope = EmptyResults;
            return false;
        }

        var results = new Dictionary<string, double>(state.Count, StringComparer.Ordinal);
        var rb = readbackBuffers[completedSlotIndex];
        var mapped = (ulong*)rb.Map<ulong>(0);
        try
        {
            var invFreqMs = 1000.0 / timestampFrequency;
            for (var i = 0; i < state.Count; i++)
            {
                var entry = state.Entries[i];
                if (!entry.Ended)
                {
                    continue;
                }

                var beginTs = mapped[i * 2];
                var endTs = mapped[i * 2 + 1];
                var ms = endTs >= beginTs ? (endTs - beginTs) * invFreqMs : 0.0;
                if (double.IsNaN(ms) || double.IsInfinity(ms))
                {
                    ms = 0.0;
                }

                results[entry.Name] = ms;
            }
        }
        finally
        {
            rb.Unmap(0, null);
        }

        msByScope = results;
        return results.Count > 0;
    }

    private int activeSlotIndex = -1;

    private int GetSlotBaseQuery(int slotIndex) => slotIndex * maxScopes * 2;

    private void ValidateSlot(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= frameCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex), $"Slot index {slotIndex} must be in [0, {frameCount - 1}].");
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (var rb in readbackBuffers)
        {
            rb.Dispose();
        }

        queryHeap.Dispose();
    }

    private static readonly IReadOnlyDictionary<string, double> EmptyResults = new Dictionary<string, double>(0);

    private struct ScopeEntry(string name, int beginQuery, int endQuery, bool ended)
    {
        public string Name = name;
        public int BeginQuery = beginQuery;
        public int EndQuery = endQuery;
        public bool Ended = ended;
    }

    private sealed class FrameScopeState(int maxScopes)
    {
        public readonly ScopeEntry[] Entries = new ScopeEntry[maxScopes];
        public int Count;
        public bool Resolved;

        public void Reset()
        {
            Count = 0;
            Resolved = false;
        }
    }
}
