using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Fensalir.D3D12;

internal readonly record struct PageIoRequest(int AssetIndex, uint Generation, ushort PageId, ClodAsset Asset);

internal readonly record struct CompletedPage(int AssetIndex, uint Generation, ushort PageId, byte[] Bytes);

internal enum EnqueueResult
{
    Enqueued,
    AlreadyQueuedOrFailed,
    ChannelFull,
}

/// <summary>
/// Bounded-channel background worker for asynchronous <c>.clod</c> disk/ZLib page decompression.
/// Never touches GPU resources, <see cref="ClusterPagePool"/>, or <see cref="ClusterLodPass"/> tables.
/// </summary>
internal sealed class ClusterPageStreamer : IDisposable
{
    public const int DefaultIoChannelCapacity = 512;
    public const int MaxRetries = 3;

    private readonly Channel<PageIoRequest> channel;
    private readonly CancellationTokenSource cts = new();
    private readonly ManualResetEventSlim? workerGate;
    private readonly Task workerTask;
    private readonly ConcurrentQueue<CompletedPage> completed = new();
    private readonly object sync = new();
    private readonly HashSet<(int AssetIndex, uint Generation, ushort PageId)> queued = [];
    private readonly HashSet<(int AssetIndex, uint Generation, ushort PageId)> purgedInFlight = [];
    private readonly HashSet<(int AssetIndex, uint Generation, ushort PageId)> permanentFailed = [];
    private readonly Dictionary<(int AssetIndex, uint Generation, ushort PageId), int> retryCounts = [];
    private int pendingIoCount;
    private int failedIoCount;
    private string? lastIoError;
    private bool disposed;

    public ClusterPageStreamer()
        : this(DefaultIoChannelCapacity, null)
    {
    }

    internal ClusterPageStreamer(int channelCapacity, ManualResetEventSlim? workerGate = null)
    {
        if (channelCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(channelCapacity), channelCapacity, "channelCapacity must be >= 1.");
        }

        this.workerGate = workerGate;
        channel = Channel.CreateBounded<PageIoRequest>(new BoundedChannelOptions(channelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        workerTask = Task.Run(RunWorkerAsync);
    }

    public int PendingIoCount
    {
        get
        {
            lock (sync)
            {
                return pendingIoCount;
            }
        }
    }

    public int FailedIoCount
    {
        get
        {
            lock (sync)
            {
                return failedIoCount;
            }
        }
    }

    public string? LastIoError
    {
        get
        {
            lock (sync)
            {
                return lastIoError;
            }
        }
    }

    public EnqueueResult TryEnqueue(in PageIoRequest req)
    {
        var key = (req.AssetIndex, req.Generation, req.PageId);
        lock (sync)
        {
            if (disposed || permanentFailed.Contains(key) || !queued.Add(key))
            {
                return EnqueueResult.AlreadyQueuedOrFailed;
            }

            if (!channel.Writer.TryWrite(req))
            {
                queued.Remove(key);
                return EnqueueResult.ChannelFull;
            }

            pendingIoCount++;
            return EnqueueResult.Enqueued;
        }
    }

    public void DrainCompleted(List<CompletedPage> dst)
    {
        ArgumentNullException.ThrowIfNull(dst);
        while (completed.TryDequeue(out var item))
        {
            dst.Add(item);
        }
    }

    public void DiscardCompleted()
    {
        while (completed.TryDequeue(out _))
        {
        }
    }

    public void PurgeAsset(int assetIndex, uint generation)
    {
        lock (sync)
        {
            foreach (var k in queued)
            {
                if (k.AssetIndex == assetIndex && k.Generation == generation)
                {
                    purgedInFlight.Add(k);
                }
            }

            permanentFailed.RemoveWhere(k => k.AssetIndex == assetIndex && k.Generation == generation);
            if (retryCounts.Count > 0)
            {
                List<(int AssetIndex, uint Generation, ushort PageId)>? toRemove = null;
                foreach (var k in retryCounts.Keys)
                {
                    if (k.AssetIndex == assetIndex && k.Generation == generation)
                    {
                        toRemove ??= [];
                        toRemove.Add(k);
                    }
                }

                if (toRemove is not null)
                {
                    for (var i = 0; i < toRemove.Count; i++)
                    {
                        retryCounts.Remove(toRemove[i]);
                    }
                }
            }
        }
    }

    internal (int PermanentFailed, int Retrying) GetFailureCountsForAsset(int assetIndex, uint generation)
    {
        lock (sync)
        {
            var perm = 0;
            foreach (var k in permanentFailed)
            {
                if (k.AssetIndex == assetIndex && k.Generation == generation)
                {
                    perm++;
                }
            }

            var retrying = 0;
            foreach (var k in retryCounts.Keys)
            {
                if (k.AssetIndex == assetIndex && k.Generation == generation)
                {
                    retrying++;
                }
            }

            return (perm, retrying);
        }
    }

    private async Task RunWorkerAsync()
    {
        var ct = cts.Token;
        try
        {
            workerGate?.Wait(ct);
            await foreach (var req in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var key = (req.AssetIndex, req.Generation, req.PageId);
                try
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    bool isPurged;
                    lock (sync)
                    {
                        isPurged = purgedInFlight.Contains(key);
                    }
                    if (isPurged)
                    {
                        continue;
                    }

                    var bytes = req.Asset.ReadPage(req.PageId);
                    lock (sync)
                    {
                        if (!ct.IsCancellationRequested && !purgedInFlight.Contains(key))
                        {
                            completed.Enqueue(new CompletedPage(req.AssetIndex, req.Generation, req.PageId, bytes));
                            retryCounts.Remove(key);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is InvalidDataException or ObjectDisposedException)
                {
                    lock (sync)
                    {
                        if (!purgedInFlight.Contains(key))
                        {
                            permanentFailed.Add(key);
                            retryCounts.Remove(key);
                            failedIoCount++;
                            lastIoError = ex.Message;
                        }
                    }
                }
                catch (Exception ex)
                {
                    lock (sync)
                    {
                        if (!purgedInFlight.Contains(key))
                        {
                            var attempts = retryCounts.GetValueOrDefault(key) + 1;
                            if (attempts >= MaxRetries)
                            {
                                permanentFailed.Add(key);
                                retryCounts.Remove(key);
                            }
                            else
                            {
                                retryCounts[key] = attempts;
                            }
                            failedIoCount++;
                            lastIoError = ex.Message;
                        }
                    }
                }
                finally
                {
                    lock (sync)
                    {
                        purgedInFlight.Remove(key);
                        queued.Remove(key);
                        if (pendingIoCount > 0)
                        {
                            pendingIoCount--;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            channel.Writer.TryComplete();
        }

        cts.Cancel();
        var exited = false;
        try
        {
            exited = workerTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException))
        {
            exited = true;
        }
        if (exited)
        {
            cts.Dispose();
        }
    }
}
