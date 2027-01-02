using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using Fensalir.Audio;
using Fensalir.Contracts.Input;
using Fensalir.D3D12;
using Fensalir.D3D12.Capture;
using Fensalir.D3D12.Platform;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.Tests;

[Trait("Category", "Cpu")]
public sealed class SaltyR2aCoreHardeningCpuTests
{
    [Fact]
    public void WasapiComInterfaces_AllMethodsHavePreserveSig()
    {
        var comInterfaces = typeof(WasapiAudioOutput)
            .GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)
            .Where(t => t.IsInterface && t.GetCustomAttribute<ComImportAttribute>() is not null)
            .ToArray();

        var expectedNames = new[]
        {
            "IMMDeviceEnumerator",
            "IMMDevice",
            "IAudioClient",
            "IAudioRenderClient",
            "IMMNotificationClient",
        };

        foreach (var expectedName in expectedNames)
        {
            Assert.Contains(comInterfaces, t => t.Name == expectedName);
        }

        int totalMethods = 0;
        foreach (var iface in comInterfaces)
        {
            var methods = iface.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            Assert.NotEmpty(methods);
            foreach (var method in methods)
            {
                totalMethods++;
                Assert.True(
                    (method.MethodImplementationFlags & MethodImplAttributes.PreserveSig) != 0,
                    $"{iface.Name}.{method.Name} is missing [PreserveSig] (MethodImplementationFlags={method.MethodImplementationFlags}).");
            }
        }

        Assert.True(totalMethods >= 17, $"Expected at least 17 COM methods, saw {totalMethods}.");
    }

    [Fact]
    public void WasapiIsRecoverableAudioError_IncludesTransientAndDeviceLostHResults()
    {
        int[] recoverable =
        [
            unchecked((int)0x88890004), // AUDCLNT_E_DEVICE_INVALIDATED
            unchecked((int)0x88890026), // AUDCLNT_E_RESOURCES_INVALIDATED
            unchecked((int)0x88890010), // AUDCLNT_E_SERVICE_NOT_RUNNING
            unchecked((int)0x8889000F), // AUDCLNT_E_ENDPOINT_CREATE_FAILED
            unchecked((int)0x80070490), // E_NOTFOUND
            unchecked((int)0x8889000A), // AUDCLNT_E_DEVICE_IN_USE
            unchecked((int)0x88890008), // AUDCLNT_E_UNSUPPORTED_FORMAT
            unchecked((int)0x800706BA), // RPC_S_SERVER_UNAVAILABLE
            unchecked((int)0x80010108), // RPC_E_DISCONNECTED
        ];

        foreach (int hr in recoverable)
        {
            Assert.True(WasapiAudioOutput.IsRecoverableAudioError(hr), $"Expected 0x{hr:X8} to be recoverable.");
        }

        Assert.False(WasapiAudioOutput.IsRecoverableAudioError(0));
        Assert.False(WasapiAudioOutput.IsRecoverableAudioError(unchecked((int)0x80004005))); // E_FAIL
        Assert.False(WasapiAudioOutput.IsRecoverableAudioError(unchecked((int)0x80070057))); // E_INVALIDARG
        Assert.False(WasapiAudioOutput.IsRecoverableAudioError(unchecked((int)0x8889000E))); // AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED
    }

    [Fact]
    public void WasapiFillMethods_HonorBlockAlignStrideAndZeroTrailingPadding()
    {
        float[] input = [0.5f, -0.5f, 0.25f, -0.25f, 1.0f, -1.0f];

        // Float32: 2ch * 4B = 8B active, BlockAlign = 16B (8B trailing padding per frame)
        const int floatBlockAlign = 16;
        IntPtr floatPtr = Marshal.AllocHGlobal(3 * floatBlockAlign);
        try
        {
            byte[] sentinel = Enumerable.Repeat((byte)0xAA, 3 * floatBlockAlign).ToArray();
            Marshal.Copy(sentinel, 0, floatPtr, sentinel.Length);

            WasapiAudioOutput.FillFloat32(floatPtr, input, 3, 2, floatBlockAlign);

            byte[] outBytes = new byte[3 * floatBlockAlign];
            Marshal.Copy(floatPtr, outBytes, 0, outBytes.Length);
            for (int f = 0; f < 3; f++)
            {
                int frameBase = f * floatBlockAlign;
                float l = BitConverter.ToSingle(outBytes, frameBase);
                float r = BitConverter.ToSingle(outBytes, frameBase + 4);
                Assert.Equal(input[f * 2], l);
                Assert.Equal(input[f * 2 + 1], r);
                for (int pad = 8; pad < floatBlockAlign; pad++)
                {
                    Assert.Equal((byte)0, outBytes[frameBase + pad]);
                }
            }

            Assert.Throws<ArgumentOutOfRangeException>(() => WasapiAudioOutput.FillFloat32(floatPtr, input, 3, 2, 4));
        }
        finally
        {
            Marshal.FreeHGlobal(floatPtr);
        }

        // Pcm16: 2ch * 2B = 4B active, BlockAlign = 8B (4B trailing padding per frame)
        const int pcm16BlockAlign = 8;
        IntPtr pcm16Ptr = Marshal.AllocHGlobal(3 * pcm16BlockAlign);
        try
        {
            byte[] sentinel = Enumerable.Repeat((byte)0x55, 3 * pcm16BlockAlign).ToArray();
            Marshal.Copy(sentinel, 0, pcm16Ptr, sentinel.Length);

            WasapiAudioOutput.FillPcm16(pcm16Ptr, input, 3, 2, pcm16BlockAlign);

            byte[] outBytes = new byte[3 * pcm16BlockAlign];
            Marshal.Copy(pcm16Ptr, outBytes, 0, outBytes.Length);
            for (int f = 0; f < 3; f++)
            {
                int frameBase = f * pcm16BlockAlign;
                short l = BitConverter.ToInt16(outBytes, frameBase);
                short r = BitConverter.ToInt16(outBytes, frameBase + 2);
                Assert.Equal((short)Math.Round(input[f * 2] * 32767.0), l);
                Assert.Equal((short)Math.Round(input[f * 2 + 1] * 32767.0), r);
                for (int pad = 4; pad < pcm16BlockAlign; pad++)
                {
                    Assert.Equal((byte)0, outBytes[frameBase + pad]);
                }
            }

            Assert.Throws<ArgumentOutOfRangeException>(() => WasapiAudioOutput.FillPcm16(pcm16Ptr, input, 3, 2, 2));
        }
        finally
        {
            Marshal.FreeHGlobal(pcm16Ptr);
        }
    }

    [Fact]
    public async Task FfmpegPipeVideoRecorder_DrainStderrAsync_ThrowingOnLog_StillDrainsPipeWithoutDeadlock()
    {
        string tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-r2a-logthrow-" + Guid.NewGuid().ToString("N"))).FullName;

        try
        {
            using var pipeServer = new AnonymousPipeServerStream(PipeDirection.Out);
            using var pipeClient = new AnonymousPipeClientStream(PipeDirection.In, pipeServer.ClientSafePipeHandle);

            Action<string> throwingLog = _ => throw new InvalidOperationException("Simulated OnLog exception");

            // Directory path forces FileStream creation to fail AND OnLog throws on every warning.
            Task drainTask = FfmpegPipeVideoRecorder.DrainStderrAsync(pipeClient, tempDir, throwingLog);

            byte[] payload = new byte[512 * 1024];
            Array.Fill(payload, (byte)'X');
            Task writeTask = Task.Run(() =>
            {
                pipeServer.Write(payload, 0, payload.Length);
                pipeServer.Flush();
                pipeServer.Dispose();
            });

            Task both = Task.WhenAll(writeTask, drainTask);
            Task completed = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(both, completed);
            await both;
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void FfmpegPipeVideoRecorder_AbortAndDisposeAfterFailure_TerminateFast()
    {
        string tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-r2a-abort-" + Guid.NewGuid().ToString("N"))).FullName;

        try
        {
            var opts = new FfmpegVideoOptions(
                OutputPath: Path.Combine(tempDir, "aborted.mp4"),
                Width: 64,
                Height: 64,
                Fps: 30,
                PixelFormat: CapturePixelFormat.Bgra8,
                FinishTimeout: TimeSpan.FromSeconds(120));

            using (var recorder = new FfmpegPipeVideoRecorder(opts))
            {
                var sw = Stopwatch.StartNew();
                recorder.Abort();
                recorder.Abort(); // idempotent
                sw.Stop();

                Assert.True(recorder.HasFailed);
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Abort took too long: {sw.Elapsed}");
                Assert.False(recorder.WriteFrame(new byte[64 * 64 * 4]));
            }

            // Dispose() after failure must fast-abort rather than waiting 120s in Finish().
            var optsDispose = opts with { OutputPath = Path.Combine(tempDir, "failed-dispose.mp4") };
            var recorder2 = new FfmpegPipeVideoRecorder(optsDispose);
            var swDispose = Stopwatch.StartNew();
            recorder2.Abort();
            recorder2.Dispose();
            swDispose.Stop();
            Assert.True(swDispose.Elapsed < TimeSpan.FromSeconds(3), $"Dispose after Abort took too long: {swDispose.Elapsed}");

            // Simulate failed stream state (HasFailed == true without prior Abort/Finish) -> Dispose() fast-aborts.
            using var throwingStream = new ThrowingWriteStream();
            var mockRecorder = new FfmpegPipeVideoRecorder(opts with { FinishTimeout = TimeSpan.FromSeconds(120) }, throwingStream);
            Assert.False(mockRecorder.WriteFrame(new byte[64 * 64 * 4]));
            Assert.True(mockRecorder.HasFailed);
            var swMockDispose = Stopwatch.StartNew();
            mockRecorder.Dispose();
            swMockDispose.Stop();
            Assert.True(swMockDispose.Elapsed < TimeSpan.FromSeconds(2));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task FfmpegPipeVideoRecorder_ConcurrentWriteFrameAbortAndDispose_ZeroNullRefOrObjectDisposed()
    {
        string tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-r2a-concurrent-" + Guid.NewGuid().ToString("N"))).FullName;

        try
        {
            byte[] frame = new byte[64 * 64 * 4];
            var opts = new FfmpegVideoOptions(
                OutputPath: Path.Combine(tempDir, "concurrent.mp4"),
                Width: 64,
                Height: 64,
                Fps: 30,
                PixelFormat: CapturePixelFormat.Bgra8,
                FinishTimeout: TimeSpan.FromSeconds(120));

            for (int iter = 0; iter < 5; iter++)
            {
                using var pipeServer = new AnonymousPipeServerStream(PipeDirection.Out);
                using var pipeClient = new AnonymousPipeClientStream(PipeDirection.In, pipeServer.ClientSafePipeHandle);
                using var drainCts = new CancellationTokenSource();
                Task readerTask = Task.Run(async () =>
                {
                    byte[] buf = new byte[8192];
                    try
                    {
                        while (await pipeClient.ReadAsync(buf, drainCts.Token) > 0) { }
                    }
                    catch (OperationCanceledException) { }
                    catch (IOException) { }
                });

                var recorder = new FfmpegPipeVideoRecorder(opts with { OutputPath = Path.Combine(tempDir, $"c_{iter}.mp4") }, pipeServer);
                using var startGate = new ManualResetEventSlim(false);
                Task writerTask = Task.Run(() =>
                {
                    startGate.Wait();
                    for (int f = 0; f < 200; f++)
                    {
                        if (!recorder.WriteFrame(frame))
                        {
                            break;
                        }
                    }
                });

                Task abortTask = Task.Run(async () =>
                {
                    startGate.Wait();
                    await Task.Delay(2);
                    recorder.Abort();
                });

                startGate.Set();
                await Task.WhenAll(writerTask, abortTask);

                // Concurrent Abort + Finish + Dispose must not race or throw NRE/ODE.
                Task t1 = Task.Run(() => recorder.Abort());
                Task t2 = Task.Run(() => recorder.Finish());
                Task t3 = Task.Run(() => recorder.Dispose());
                await Task.WhenAll(t1, t2, t3);

                drainCts.Cancel();
                await readerTask;
                Assert.True(recorder.HasFailed);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Win32Window_DisposeLastWindow_AllowsSubsequentWindowPumpWithoutStaleWmQuit_AndSetsIsClosed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var input1 = new InputState();
        var w1 = Win32Window.Create("SaltyR2a Window 1", 320, 240, input1, visible: false, borderlessFullscreen: false);
        Assert.False(w1.IsClosed);
        w1.Dispose();
        Assert.True(w1.IsClosed);

        var input2 = new InputState();
        using var w2 = Win32Window.Create("SaltyR2a Window 2", 400, 300, input2, visible: false, borderlessFullscreen: false);
        Assert.False(w2.IsClosed);
        Assert.True(w2.PumpMessages());
        int initialClientW = w2.ClientWidth;
        int initialClientH = w2.ClientHeight;
        Assert.True(initialClientW > 100);
        Assert.True(initialClientH > 100);

        // Minimizing must not overwrite ClientWidth/ClientHeight with 1x1 during PumpMessages.
        ShowWindow(w2.Handle, SW_MINIMIZE);
        Assert.True(w2.PumpMessages());
        Assert.True(w2.IsMinimized);
        Assert.Equal(initialClientW, w2.ClientWidth);
        Assert.Equal(initialClientH, w2.ClientHeight);
    }

    private const int SW_MINIMIZE = 6;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private sealed class ThrowingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() => throw new IOException("Broken pipe");
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Broken pipe");
    }
}

[Collection("D3D12Gpu")]
public sealed class SaltyR2aCoreHardeningTests
{
    [Fact]
    [Trait("Category", "Gpu")]
    public async Task WaitForFenceBounded_HandlesSpuriousWakeup_CompletionAtTimeoutRace_AndTrueTimeout()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: false);
        using var fence = device.Device.CreateFence(0, FenceFlags.None);
        using var fenceEvent = new AutoResetEvent(false);

        // 1. Spurious / early wakeup before fence reaches targetValue must loop and succeed without DeviceLost.
        fenceEvent.Set();
        int deviceLostCallbacks = 0;
        Task signalTask = Task.Run(async () =>
        {
            await Task.Delay(25);
            fence.Signal(1);
        });

        FensalirDevice.WaitForFenceBounded(
            device.Device,
            fence,
            targetValue: 1,
            fenceEvent,
            TimeSpan.FromSeconds(2),
            "SpuriousWakeupTest",
            (_, _) => deviceLostCallbacks++);

        await signalTask;
        Assert.Equal(0, deviceLostCallbacks);

        // 2. Completion right at timeout race (WaitOne returns false on timeout, re-check sees targetValue completed) succeeds.
        int reads = 0;
        using var neverSignaledEvent = new AutoResetEvent(false);
        FensalirDevice.WaitForFenceBoundedCore(
            getCompletedValue: () => Interlocked.Increment(ref reads) >= 3 ? 5UL : 0UL,
            setEventOnCompletion: (_, _) => { },
            queryDeviceRemovedReason: () => SharpGen.Runtime.Result.Ok,
            targetValue: 5UL,
            neverSignaledEvent,
            TimeSpan.FromMilliseconds(10),
            "TimeoutRaceTest",
            (_, _) => deviceLostCallbacks++);
        Assert.Equal(0, deviceLostCallbacks);

        // 3. True timeout fires FensalirDeviceLostException cleanly and invokes callback once.
        var ex = Assert.Throws<FensalirDeviceLostException>(() =>
            FensalirDevice.WaitForFenceBounded(
                device.Device,
                fence,
                targetValue: 99,
                fenceEvent,
                TimeSpan.FromMilliseconds(20),
                "TrueTimeoutTest",
                (_, _) => deviceLostCallbacks++));
        Assert.Equal("TrueTimeoutTest", ex.Operation);
        Assert.Equal(1, deviceLostCallbacks);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public async Task FensalirDevice_ConcurrentWaitForIdleAndResize_AndDisposedGuards()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: true);

        var workers = new Task[4];
        for (int i = 0; i < workers.Length; i++)
        {
            workers[i] = Task.Run(() =>
            {
                for (int iter = 0; iter < 5; iter++)
                {
                    device.WaitForIdle();
                }
            });
        }

        device.Resize(128, 128);
        await Task.WhenAll(workers);
        Assert.Equal(128u, device.Width);
        Assert.Equal(128u, device.Height);
        Assert.Empty(device.DrainValidationErrors());

        device.Dispose();
        Assert.Throws<ObjectDisposedException>(() => device.Resize(64, 64));
        Assert.Throws<ObjectDisposedException>(() => device.WaitForIdle());
        Assert.Throws<ObjectDisposedException>(() => device.GetCurrentRtv());
        Assert.Throws<ObjectDisposedException>(() => device.GetCurrentRenderTargetResource());
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void FensalirDevice_DeviceLostSubscriberCallingWaitForIdleAndDispose_DoesNotDeadlock()
    {
        var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: false);
        using var unsignaledFence = device.Device.CreateFence(0, FenceFlags.None);
        using var fenceEvent = new AutoResetEvent(false);

        int subscriberEntered = 0;
        int subscriberCompleted = 0;
        device.DeviceLost += (_, _) =>
        {
            Interlocked.Increment(ref subscriberEntered);

            // Re-entering WaitForIdle and calling Dispose from another thread MUST NOT deadlock on idleLock.
            Task waitTask = Task.Run(() => device.WaitForIdle());
            Assert.True(waitTask.Wait(TimeSpan.FromSeconds(3)), "WaitForIdle inside DeviceLost subscriber deadlocked!");

            Task disposeTask = Task.Run(() => device.Dispose());
            Assert.True(disposeTask.Wait(TimeSpan.FromSeconds(3)), "Dispose inside DeviceLost subscriber deadlocked!");

            Interlocked.Increment(ref subscriberCompleted);
        };

        var ex = Assert.Throws<FensalirDeviceLostException>(() =>
            device.ExecuteUnderIdleLock(onLost =>
                FensalirDevice.WaitForFenceBounded(
                    device.Device,
                    unsignaledFence,
                    targetValue: 1,
                    fenceEvent,
                    TimeSpan.FromMilliseconds(15),
                    "SubscriberDeadlockProbe",
                    onLost)));

        Assert.Equal("SubscriberDeadlockProbe", ex.Operation);
        Assert.Equal(1, subscriberEntered);
        Assert.Equal(1, subscriberCompleted);
        Assert.True(device.IsDeviceLost);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void BindlessHeap_ImmediateRetireWithoutFrameRing_ReattachSecondFrameRing_AndPostDisposeSafety()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: true);
        using var tex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 16, 16, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
            ResourceStates.Common);

        using var heap = new BindlessHeap(device.Device);
        Assert.False(heap.IsDeferredRetirementActive);

        // 1. Retire() + RetireResource() with NO attached FrameRing frees/disposes immediately (0 leak).
        var srv = heap.AllocateSrv(tex);
        var uav = heap.AllocateUav(tex);
        var smp = heap.AllocateSampler(SamplerDescription.LinearClamp);
        var immediateObj = new TrackingDisposable();

        heap.Retire(srv);
        heap.Retire(uav);
        heap.Retire(smp);
        heap.RetireResource(immediateObj);

        Assert.True(immediateObj.Disposed);
        Assert.Equal(0, heap.LiveResourceCount);
        Assert.Equal(0, heap.LiveSamplerCount);
        Assert.Equal(0, heap.PendingResourceRetirementCount);
        Assert.Equal(0, heap.PendingSamplerRetirementCount);
        Assert.Equal(0, heap.PendingObjectRetirementCount);

        // Re-allocating immediately reuses freed slots.
        var reusedSrv = heap.AllocateSrv(tex);
        var reusedSmp = heap.AllocateSampler(SamplerDescription.PointClamp);
        Assert.True(reusedSrv.Index == srv.Index || reusedSrv.Index == uav.Index);
        Assert.Equal(smp.Index, reusedSmp.Index);
        heap.Free(reusedSrv);
        heap.Free(reusedSmp);

        // 2. FrameRing with unsealed BeginFrame retirements -> Dispose -> second FrameRing attaches cleanly.
        var unsealedObj = new TrackingDisposable();
        using (var firstRing = new FrameRing(device.Device, frameCount: 3, bindless: heap))
        {
            _ = firstRing.BeginFrame();
            var s = heap.AllocateSrv(tex);
            heap.Retire(s);
            heap.RetireResource(unsealedObj);
            // Intentionally dispose firstRing without EndFrame().
        }

        Assert.False(heap.IsDeferredRetirementActive);
        Assert.True(unsealedObj.Disposed);
        Assert.Equal(0, heap.PendingResourceRetirementCount);
        Assert.Equal(0, heap.PendingObjectRetirementCount);

        using (var secondRing = new FrameRing(device.Device, frameCount: 3, bindless: heap))
        {
            Assert.True(heap.IsDeferredRetirementActive);
            _ = secondRing.BeginFrame();
            secondRing.EndFrame(device.DirectQueue);
        }

        // 3. Allocate* throws ObjectDisposedException after Dispose(); RetireResource disposes immediately instead of leaking.
        heap.Dispose();
        Assert.Throws<ObjectDisposedException>(() => heap.AllocateSrv(tex));
        Assert.Throws<ObjectDisposedException>(() => heap.AllocateUav(tex));
        Assert.Throws<ObjectDisposedException>(() => heap.AllocateSampler(SamplerDescription.LinearClamp));

        var postDisposeObj = new TrackingDisposable();
        heap.RetireResource(postDisposeObj);
        Assert.True(postDisposeObj.Disposed);
        Assert.Equal(0, heap.PendingObjectRetirementCount);

        Assert.Empty(device.DrainValidationErrors());
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void D3D12UploadRing_RejectsInvalidCapacitiesAndOverflows()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: true);

        Assert.Throws<ArgumentOutOfRangeException>(() => new D3D12UploadRing(device.Device, 0, "Zero"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new D3D12UploadRing(device.Device, -256, "Negative"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new D3D12UploadRing(device.Device, int.MaxValue, "OverflowMax"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new D3D12UploadRing(device.Device, int.MaxValue - 10, "OverflowAlign"));

        var ring = new D3D12UploadRing(device.Device, 512, "Valid");
        Assert.Equal(512, ring.CapacityBytes);

        var huge = new byte[1024];
        Assert.Throws<InvalidOperationException>(() => ring.WriteArray<byte>(huge));

        ring.Dispose();
        ring.Dispose(); // idempotent
        Assert.Throws<ObjectDisposedException>(() => ring.Reset());
        Assert.Throws<ObjectDisposedException>(() => ring.WriteConstant(42));
        Assert.Empty(device.DrainValidationErrors());
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void GpuFrameReadbackRing_CancelCapture_FreesAwaitingSignalSlotAndKeepsRingUsable()
    {
        const uint w = 64;
        const uint h = 64;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var frameRing = new FrameRing(device.Device);
        using var readback = new GpuFrameReadbackRing(device.Device, w, h, Format.B8G8R8A8_UNorm, slotCount: 2);
        using var tex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.B8G8R8A8_UNorm, w, h, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget),
            ResourceStates.Common);

        var slot = frameRing.BeginFrame();
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
        {
            ReadbackTicket? ticket = readback.TryRecordCapture(cmd, tex, ResourceStates.Common, new CaptureFrameMeta(1));
            Assert.NotNull(ticket);
            Assert.Equal(1, readback.AwaitingSignalCount);
            Assert.Equal(1, readback.FreeCount);

            // Simulate aborted command-list recording -> CancelCapture frees the slot cleanly.
            readback.CancelCapture(ticket!.Value);
            Assert.Equal(0, readback.AwaitingSignalCount);
            Assert.Equal(2, readback.FreeCount);

            // Double-cancel and stale MarkSubmitted must be rejected.
            Assert.Throws<InvalidOperationException>(() => readback.CancelCapture(ticket.Value));
            Assert.Throws<InvalidOperationException>(() => readback.MarkSubmitted(device.DirectQueue, ticket.Value));

            cmd.Close();
        }
        frameRing.EndFrame(device.DirectQueue);

        // Ring remains completely usable: Flush and Resize succeed without wedging.
        Assert.Equal(0, readback.Flush((in CapturedFrame _) => { }));
        readback.Resize(128, 128);
        Assert.Equal(128u, readback.Width);
        Assert.Equal(2, readback.FreeCount);

        device.WaitForIdle();
        Assert.Empty(device.DrainValidationErrors());
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void GpuFrameReadbackRing_CancelCapture_HeadWithTail_Middle_AndTailWithHead_Scenarios()
    {
        const uint w = 64;
        const uint h = 64;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var frameRing = new FrameRing(device.Device);
        using var readback = new GpuFrameReadbackRing(device.Device, w, h, Format.B8G8R8A8_UNorm, slotCount: 3);
        using var tex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.B8G8R8A8_UNorm, w, h, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget),
            ResourceStates.Common);

        // 1. Head-with-tail: single AwaitingSignal slot (head == tail-1) cancelled immediately restores full capacity.
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            ReadbackTicket? t0 = readback.TryRecordCapture(cmd, tex, ResourceStates.Common, new CaptureFrameMeta(10));
            Assert.NotNull(t0);
            readback.CancelCapture(t0!.Value);
            Assert.Equal(3, readback.FreeCount);
            Assert.Equal(0, readback.AwaitingSignalCount);
            Assert.Equal(0, readback.PendingCount);
            cmd.Close();
            frameRing.EndFrame(device.DirectQueue);
        }

        // 2. Tail-with-head: slot 0 Pending at head, slot 1 AwaitingSignal at tail cancelled -> Pending drains cleanly.
        {
            var s0 = frameRing.BeginFrame();
            using var cmd0 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, s0.DirectAllocator);
            ReadbackTicket? t0 = readback.TryRecordCapture(cmd0, tex, ResourceStates.Common, new CaptureFrameMeta(20));
            Assert.NotNull(t0);
            cmd0.Close();
            device.DirectQueue.ExecuteCommandList(cmd0);
            readback.MarkSubmitted(device.DirectQueue, t0!.Value);
            frameRing.EndFrame(device.DirectQueue);

            var s1 = frameRing.BeginFrame();
            using var cmd1 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, s1.DirectAllocator);
            ReadbackTicket? t1 = readback.TryRecordCapture(cmd1, tex, ResourceStates.Common, new CaptureFrameMeta(21));
            Assert.NotNull(t1);
            readback.CancelCapture(t1!.Value);
            Assert.Equal(2, readback.FreeCount);
            Assert.Equal(1, readback.PendingCount);
            Assert.Equal(0, readback.AwaitingSignalCount);
            cmd1.Close();
            frameRing.EndFrame(device.DirectQueue);

            var drained = new List<ulong>();
            Assert.Equal(1, readback.Flush((in CapturedFrame f) => drained.Add(f.Meta.FrameIndex)));
            Assert.Equal(new ulong[] { 20 }, drained);
            Assert.Equal(3, readback.FreeCount);
        }

        // 3. Middle slot cancelled: Pending(30), AwaitingSignal(31 cancelled), Pending(32) -> Flush drains [30, 32] and frees all 3.
        {
            var s0 = frameRing.BeginFrame();
            using var cmd0 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, s0.DirectAllocator);
            ReadbackTicket? t0 = readback.TryRecordCapture(cmd0, tex, ResourceStates.Common, new CaptureFrameMeta(30));
            cmd0.Close();
            device.DirectQueue.ExecuteCommandList(cmd0);
            readback.MarkSubmitted(device.DirectQueue, t0!.Value);
            frameRing.EndFrame(device.DirectQueue);

            var s1 = frameRing.BeginFrame();
            using var cmd1 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, s1.DirectAllocator);
            ReadbackTicket? t1 = readback.TryRecordCapture(cmd1, tex, ResourceStates.Common, new CaptureFrameMeta(31));
            cmd1.Close();
            frameRing.EndFrame(device.DirectQueue);

            var s2 = frameRing.BeginFrame();
            using var cmd2 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, s2.DirectAllocator);
            ReadbackTicket? t2 = readback.TryRecordCapture(cmd2, tex, ResourceStates.Common, new CaptureFrameMeta(32));
            cmd2.Close();
            device.DirectQueue.ExecuteCommandList(cmd2);
            readback.MarkSubmitted(device.DirectQueue, t2!.Value);
            frameRing.EndFrame(device.DirectQueue);

            readback.CancelCapture(t1!.Value);
            Assert.Equal(0, readback.AwaitingSignalCount);
            Assert.Equal(2, readback.PendingCount);

            var drained = new List<ulong>();
            Assert.Equal(2, readback.Flush((in CapturedFrame f) => drained.Add(f.Meta.FrameIndex)));
            Assert.Equal(new ulong[] { 30, 32 }, drained);
            Assert.Equal(3, readback.FreeCount);
        }

        // 4. Head slot cancelled while second AwaitingSignal slot exists: head advances cleanly and second slot submits & flushes.
        {
            var s0 = frameRing.BeginFrame();
            using var cmd0 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, s0.DirectAllocator);
            ReadbackTicket? t0 = readback.TryRecordCapture(cmd0, tex, ResourceStates.Common, new CaptureFrameMeta(40));
            cmd0.Close();
            frameRing.EndFrame(device.DirectQueue);

            var s1 = frameRing.BeginFrame();
            using var cmd1 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, s1.DirectAllocator);
            ReadbackTicket? t1 = readback.TryRecordCapture(cmd1, tex, ResourceStates.Common, new CaptureFrameMeta(41));
            cmd1.Close();

            readback.CancelCapture(t0!.Value);
            Assert.Equal(2, readback.FreeCount);
            Assert.Equal(1, readback.AwaitingSignalCount);

            device.DirectQueue.ExecuteCommandList(cmd1);
            readback.MarkSubmitted(device.DirectQueue, t1!.Value);
            frameRing.EndFrame(device.DirectQueue);

            var drained = new List<ulong>();
            Assert.Equal(1, readback.Flush((in CapturedFrame f) => drained.Add(f.Meta.FrameIndex)));
            Assert.Equal(new ulong[] { 41 }, drained);
            Assert.Equal(3, readback.FreeCount);
        }

        readback.Resize(96, 96);
        Assert.Equal(96u, readback.Width);
        device.WaitForIdle();
        Assert.Empty(device.DrainValidationErrors());
    }

    private sealed class TrackingDisposable : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }
}
