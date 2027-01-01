using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Fensalir.D3D12;

internal readonly record struct PageIoRequest(int AssetIndex, uint Generation, ushort PageId, ClodAsset Asset);

internal readonly record struct CompletedPage(int AssetIndex, uint Generation, ushort PageId, byte[] Bytes);

/// <summary>
/// Bounded-channel background worker for asynchronous <c>.clod</c> disk/ZLib page decompression.
/// Never touches GPU resources, <see cref="ClusterPagePool"/>, or <see cref="ClusterLodPass"/> tables.
/// </summary>
internal sealed class ClusterPageStreamer : IDisposable
{
    public const int DefaultIoChannelCapacity = 512;

    private readonly Channel<PageIoRequest> channel;
    private readonly CancellationTokenSource cts = new();
    private readonly Task workerTask;
    private readonly ConcurrentQueue<CompletedPage> completed = new();
    private readonly object sync = new();
    private readonly HashSet<(int AssetIndex, uint Generation, ushort PageId)> queued = [];
    private readonly HashSet<(int AssetIndex, uint Generation, ushort PageId)> permanentFailed = [];
    private int pendingIoCount;
    private int failedIoCount;
    private string? lastIoError;
    private bool disposed;

    public ClusterPageStreamer()
    {
        channel = Channel.CreateBounded<PageIoRequest>(new BoundedChannelOptions(DefaultIoChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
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

    public bool TryEnqueue(in PageIoRequest req)
    {
        var key = (req.AssetIndex, req.Generation, req.PageId);
        lock (sync)
        {
            if (disposed || permanentFailed.Contains(key) || !queued.Add(key))
            {
                return false;
            }

            if (!channel.Writer.TryWrite(req))
            {
                queued.Remove(key);
                return false;
            }

            pendingIoCount++;
            return true;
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

    public void ClearQueued(int assetIndex, uint generation, ushort pageId)
    {
        lock (sync)
        {
            queued.Remove((assetIndex, generation, pageId));
        }
    }

    private async Task RunWorkerAsync()
    {
        var ct = cts.Token;
        try
        {
            await foreach (var req in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var key = (req.AssetIndex, req.Generation, req.PageId);
                try
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    var bytes = req.Asset.ReadPage(req.PageId);
                    if (!ct.IsCancellationRequested)
                    {
                        completed.Enqueue(new CompletedPage(req.AssetIndex, req.Generation, req.PageId, bytes));
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (InvalidDataException ex)
                {
                    lock (sync)
                    {
                        permanentFailed.Add(key);
                        failedIoCount++;
                        lastIoError = ex.Message;
                    }
                }
                catch (Exception ex)
                {
                    lock (sync)
                    {
                        failedIoCount++;
                        lastIoError = ex.Message;
                    }
                }
                finally
                {
                    lock (sync)
                    {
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
        try
        {
            workerTask.Wait();
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException))
        {
        }
        cts.Dispose();
    }
}
