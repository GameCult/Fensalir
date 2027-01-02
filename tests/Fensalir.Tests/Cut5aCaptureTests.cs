using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using Fensalir.D3D12;
using Fensalir.D3D12.Capture;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut5aCaptureTests
{
    [Fact]
    [Trait("Category", "Cpu")]
    public void BuildFfmpegArguments_ProducesExpectedCliMatrix()
    {
        string outPath = Path.Combine(Path.GetTempPath(), "cut5a-args", "out.mp4");
        string audioPath = Path.Combine(Path.GetTempPath(), "cut5a-args", "track.ogg");

        foreach (var (fmt, expectedPixFmt) in new[]
        {
            (CapturePixelFormat.Bgra8, "bgra"),
            (CapturePixelFormat.Rgba8, "rgba"),
            (CapturePixelFormat.Rgb24, "rgb24"),
        })
        {
            var opts = new FfmpegVideoOptions(
                OutputPath: outPath,
                Width: 322,
                Height: 180,
                Fps: 60,
                PixelFormat: fmt,
                TotalFrames: 120);

            IReadOnlyList<string> noAudioArgs = FfmpegPipeVideoRecorder.BuildFfmpegArguments(opts, includeAudio: false);
            Assert.Contains("-pix_fmt", noAudioArgs);
            AssertSequence(noAudioArgs, "-f", "rawvideo");
            AssertSequence(noAudioArgs, "-pix_fmt", expectedPixFmt);
            AssertSequence(noAudioArgs, "-s", "322x180");
            AssertSequence(noAudioArgs, "-r", "60");
            AssertSequence(noAudioArgs, "-i", "pipe:0");
            AssertSequence(noAudioArgs, "-c:v", "libx264");
            AssertSequence(noAudioArgs, "-preset", "medium");
            AssertSequence(noAudioArgs, "-crf", "16");
            AssertSequence(noAudioArgs, "-pix_fmt", "yuv420p");
            AssertSequence(noAudioArgs, "-movflags", "+faststart");
            Assert.Equal(Path.GetFullPath(outPath), noAudioArgs[^1]);
            Assert.DoesNotContain("-ss", noAudioArgs);
            Assert.DoesNotContain("-c:a", noAudioArgs);
            Assert.DoesNotContain("-shortest", noAudioArgs);
        }

        var audioNoSeekOpts = new FfmpegVideoOptions(
            OutputPath: outPath,
            Width: 640,
            Height: 360,
            Fps: 30,
            PixelFormat: CapturePixelFormat.Bgra8,
            AudioPath: audioPath,
            AudioSeekSec: 0f);
        IReadOnlyList<string> audioNoSeekArgs = FfmpegPipeVideoRecorder.BuildFfmpegArguments(audioNoSeekOpts, includeAudio: true);
        Assert.DoesNotContain("-ss", audioNoSeekArgs);
        AssertSequence(audioNoSeekArgs, "-i", Path.GetFullPath(audioPath));
        AssertSequence(audioNoSeekArgs, "-c:a", "aac");
        AssertSequence(audioNoSeekArgs, "-b:a", "320k");
        Assert.Contains("-shortest", audioNoSeekArgs);

        var audioSeekOpts = audioNoSeekOpts with { AudioSeekSec = 12.5f, Crf = 18, Preset = "slow" };
        IReadOnlyList<string> audioSeekArgs = FfmpegPipeVideoRecorder.BuildFfmpegArguments(audioSeekOpts, includeAudio: true);
        AssertSequence(audioSeekArgs, "-ss", "12.5000");
        AssertSequence(audioSeekArgs, "-i", Path.GetFullPath(audioPath));
        AssertSequence(audioSeekArgs, "-preset", "slow");
        AssertSequence(audioSeekArgs, "-crf", "18");
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void FfmpegVideoOptions_RejectsInvalidDimensionsFpsCrfAndMissingRequiredAudio()
    {
        string outPath = Path.Combine(Path.GetTempPath(), "cut5a-validate", "out.mp4");

        Assert.Throws<ArgumentException>(() => new FfmpegVideoOptions("", 320, 180));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FfmpegVideoOptions(outPath, 321, 180));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FfmpegVideoOptions(outPath, 320, 181));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FfmpegVideoOptions(outPath, 14, 180));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FfmpegVideoOptions(outPath, 320, 14));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FfmpegVideoOptions(outPath, 320, 180, Fps: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FfmpegVideoOptions(outPath, 320, 180, Fps: 241));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FfmpegVideoOptions(outPath, 320, 180, Crf: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FfmpegVideoOptions(outPath, 320, 180, Crf: 52));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FfmpegVideoOptions(outPath, 320, 180, AudioSeekSec: -0.1f));

        var valid = new FfmpegVideoOptions(outPath, 320, 180, Fps: 60);
        Assert.Throws<ArgumentOutOfRangeException>(() => valid with { Width = 319 });
        Assert.Throws<ArgumentOutOfRangeException>(() => valid with { Height = 12 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new FfmpegVideoOptions(outPath, 320, 180, FinishTimeout: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FfmpegVideoOptions(outPath, 320, 180, StderrDrainTimeout: TimeSpan.FromMilliseconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => valid with { FinishTimeout = TimeSpan.FromTicks(-1) });
        Assert.Throws<ArgumentOutOfRangeException>(() => valid with { StderrDrainTimeout = TimeSpan.Zero });

        string missingAudioRoot = Path.Combine(Path.GetTempPath(), "cut5a-missing-audio-" + Guid.NewGuid().ToString("N"));
        try
        {
            var missingRequiredAudio = new FfmpegVideoOptions(
                OutputPath: Path.Combine(missingAudioRoot, "out", "video.mp4"),
                Width: 320,
                Height: 180,
                Fps: 60,
                AudioPath: Path.Combine(Path.GetTempPath(), $"does-not-exist-{Guid.NewGuid():N}.ogg"),
                RequireAudio: true,
                KeyframesDir: Path.Combine(missingAudioRoot, "kf"),
                LogPath: Path.Combine(missingAudioRoot, "logs", "ffmpeg.log"));
            Assert.Throws<FileNotFoundException>(() => new FfmpegPipeVideoRecorder(missingRequiredAudio));
            Assert.False(Directory.Exists(missingAudioRoot));
        }
        finally
        {
            if (Directory.Exists(missingAudioRoot))
            {
                Directory.Delete(missingAudioRoot, recursive: true);
            }
        }

        var nullRequiredAudio = valid with { AudioPath = null, RequireAudio = true };
        Assert.Throws<ArgumentException>(() => new FfmpegPipeVideoRecorder(nullRequiredAudio));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PixelRowPacker_UnpadRows_HandlesAlignedFastPathAndUnalignedPaddingSentinels()
    {
        Assert.Equal(256UL, PixelRowPacker.Align256(72UL));
        Assert.Equal(256UL, PixelRowPacker.Align256(256UL));
        Assert.Equal(1536UL, PixelRowPacker.Align256(322UL * 4UL));

        // 1. Unaligned width: 18 px * 4 bpp = 72 B/row -> aligned pitch = 256 B
        const int w = 18;
        const int h = 5;
        const int bpp = 4;
        const int rowBytes = w * bpp;
        const int pitch = 256;
        byte[] pitched = new byte[pitch * h];
        Array.Fill(pitched, (byte)0xAA); // sentinel padding must never leak

        byte[] expected = new byte[rowBytes * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < rowBytes; x++)
            {
                byte value = (byte)((y * 37 + x * 13 + 7) & 0xFF);
                if (value == 0xAA)
                {
                    value = 0xAB;
                }

                pitched[y * pitch + x] = value;
                expected[y * rowBytes + x] = value;
            }
        }

        byte[] actual = new byte[rowBytes * h];
        PixelRowPacker.UnpadRows(pitched, pitch, w, h, bpp, actual);
        Assert.Equal(expected, actual);
        Assert.DoesNotContain((byte)0xAA, actual);

        // 2. Exact-pitch fast path: 64 px * 4 bpp = 256 B/row
        const int fastW = 64;
        const int fastH = 4;
        byte[] fastSrc = new byte[fastW * bpp * fastH];
        for (int i = 0; i < fastSrc.Length; i++)
        {
            fastSrc[i] = (byte)((i * 29 + 3) & 0xFF);
        }

        byte[] fastDst = new byte[fastSrc.Length];
        PixelRowPacker.UnpadRows(fastSrc, fastW * bpp, fastW, fastH, bpp, fastDst);
        Assert.Equal(fastSrc, fastDst);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void FfmpegPipeVideoRecorder_MockStream_WritesExactFramesSavesPngKeyframesAndLatchesIoFailure()
    {
        string tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-cut5a-mock-" + Guid.NewGuid().ToString("N"))).FullName;

        try
        {
            string keyframesDir = Path.Combine(tempDir, "keyframes");
            var logs = new ConcurrentQueue<string>();
            var opts = new FfmpegVideoOptions(
                OutputPath: Path.Combine(tempDir, "mock.mp4"),
                Width: 18,
                Height: 16,
                Fps: 60,
                PixelFormat: CapturePixelFormat.Bgra8,
                TotalFrames: 2,
                KeyframesDir: keyframesDir,
                OnLog: logs.Enqueue);

            const int bpp = 4;
            int rowBytes = opts.Width * bpp;
            int frameBytes = rowBytes * opts.Height;
            int rowPitch = (int)PixelRowPacker.Align256((ulong)rowBytes);

            byte[] frame0 = new byte[frameBytes];
            for (int i = 0; i < frame0.Length; i += 4)
            {
                frame0[i + 0] = 0x10; // B
                frame0[i + 1] = 0x20; // G
                frame0[i + 2] = 0xF0; // R
                frame0[i + 3] = 0xFF; // A
            }

            byte[] frame1Pitched = new byte[rowPitch * opts.Height];
            Array.Fill(frame1Pitched, (byte)0xDE);
            byte[] frame1PackedExpected = new byte[frameBytes];
            for (int y = 0; y < opts.Height; y++)
            {
                for (int x = 0; x < opts.Width; x++)
                {
                    int packedOffset = (y * opts.Width + x) * bpp;
                    int pitchedOffset = y * rowPitch + x * bpp;
                    byte b = (byte)(x * 9);
                    byte g = (byte)(y * 11);
                    byte r = (byte)((x + y) * 5);
                    frame1Pitched[pitchedOffset + 0] = b;
                    frame1Pitched[pitchedOffset + 1] = g;
                    frame1Pitched[pitchedOffset + 2] = r;
                    frame1Pitched[pitchedOffset + 3] = 255;

                    frame1PackedExpected[packedOffset + 0] = b;
                    frame1PackedExpected[packedOffset + 1] = g;
                    frame1PackedExpected[packedOffset + 2] = r;
                    frame1PackedExpected[packedOffset + 3] = 255;
                }
            }

            using var pipe = new MemoryStream();
            using (var recorder = new FfmpegPipeVideoRecorder(opts, pipe, leaveOpen: true))
            {
                Assert.True(recorder.WriteFrame(frame0, new CaptureFrameMeta(0, 0.0f, 1.0f)));

                var badSize = new byte[frameBytes - 4];
                Assert.Throws<ArgumentException>(() => recorder.WriteFrame(badSize));

                Assert.Throws<ArgumentException>(() =>
                {
                    var wrongDims = new CapturedFrame(
                        opts.Width + 2,
                        opts.Height,
                        CapturePixelFormat.Bgra8,
                        rowPitch,
                        frame1Pitched,
                        new CaptureFrameMeta(1));
                    recorder.WritePitchedFrame(in wrongDims);
                });

                Assert.Throws<ArgumentException>(() =>
                {
                    var wrongFmt = new CapturedFrame(
                        opts.Width,
                        opts.Height,
                        CapturePixelFormat.Rgba8,
                        rowPitch,
                        frame1Pitched,
                        new CaptureFrameMeta(1));
                    recorder.WritePitchedFrame(in wrongFmt);
                });

                var frame1 = new CapturedFrame(
                    opts.Width,
                    opts.Height,
                    CapturePixelFormat.Bgra8,
                    rowPitch,
                    frame1Pitched,
                    new CaptureFrameMeta(1, 0.0167f, 1.0f, "kf_0001.png"));
                recorder.WritePitchedFrame(in frame1);

                Assert.Equal(2, recorder.FramesWritten);
                Assert.Equal(0, recorder.Finish());
                Assert.Equal(0, recorder.Finish()); // idempotent
                Assert.False(recorder.HasFailed);
            }

            byte[] written = pipe.ToArray();
            Assert.Equal(frameBytes * 2, written.Length);
            Assert.Equal(frame0, written[..frameBytes]);
            Assert.Equal(frame1PackedExpected, written[frameBytes..]);

            string kfPath = Path.Combine(keyframesDir, "kf_0001.png");
            Assert.True(File.Exists(kfPath));
            byte[] png = File.ReadAllBytes(kfPath);
            Assert.True(png.Length > 32);
            Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
            Assert.Equal(opts.Width, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)));
            Assert.Equal(opts.Height, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
            Assert.Contains(logs, l => l.Contains("CAPTURE_PROGRESS: frame=2/2"));

            // Keyframe PNG write failure logs warning without failing encode, and path traversal is rejected loudly
            string dirAsFile = Path.Combine(keyframesDir, "existing_subdir");
            Directory.CreateDirectory(dirAsFile);
            string escapedTarget = Path.Combine(tempDir, "escaped.png");
            var kfLogs = new ConcurrentQueue<string>();
            using (var kfPipe = new MemoryStream())
            using (var kfRecorder = new FfmpegPipeVideoRecorder(
                opts with { TotalFrames = 1, OnLog = kfLogs.Enqueue },
                kfPipe,
                leaveOpen: true))
            {
                Assert.Throws<ArgumentException>(() => kfRecorder.WriteFrame(frame0, new CaptureFrameMeta(0, KeyframeFileName: "../escaped.png")));
                Assert.Throws<ArgumentException>(() => kfRecorder.WriteFrame(frame0, new CaptureFrameMeta(0, KeyframeFileName: escapedTarget)));
                Assert.False(File.Exists(escapedTarget));

                Assert.True(kfRecorder.WriteFrame(frame0, new CaptureFrameMeta(0, KeyframeFileName: "existing_subdir")));
                Assert.False(kfRecorder.HasFailed);
                Assert.Equal(1, kfRecorder.FramesWritten);
                Assert.Equal(0, kfRecorder.Finish());
                Assert.Equal(frameBytes, kfPipe.ToArray().Length);
                Assert.Contains(kfLogs, l => l.Contains("Warning: Failed to save milestone PNG keyframe"));
            }

            // Finish() still disposes stdin even when Flush() throws
            using (var flushThrowStream = new ThrowingFlushStream())
            {
                using (var flushThrowRecorder = new FfmpegPipeVideoRecorder(opts with { KeyframesDir = null }, flushThrowStream))
                {
                    Assert.True(flushThrowRecorder.WriteFrame(frame0));
                    Assert.Equal(0, flushThrowRecorder.Finish());
                }

                Assert.True(flushThrowStream.WasDisposed);
            }

            // Broken pipe latches HasFailed + LastError cleanly
            using var brokenStream = new ThrowingWriteStream();
            using var brokenRecorder = new FfmpegPipeVideoRecorder(opts with { KeyframesDir = null }, brokenStream);
            Assert.False(brokenRecorder.WriteFrame(frame0));
            Assert.True(brokenRecorder.HasFailed);
            Assert.False(string.IsNullOrWhiteSpace(brokenRecorder.LastError));
            Assert.Equal(-1, brokenRecorder.Finish());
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
    [Trait("Category", "Cpu")]
    public async Task DrainStderrAsync_WithUnwritableLogPath_DrainsPipeToNullWithoutDeadlock()
    {
        string tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-cut5a-unwritable-" + Guid.NewGuid().ToString("N"))).FullName;

        try
        {
            var logs = new ConcurrentQueue<string>();
            using var pipeServer = new AnonymousPipeServerStream(PipeDirection.Out);
            using var pipeClient = new AnonymousPipeClientStream(PipeDirection.In, pipeServer.ClientSafePipeHandle);

            // Passing an existing directory as logPath forces FileStream creation to fail.
            Task drainTask = FfmpegPipeVideoRecorder.DrainStderrAsync(pipeClient, tempDir, logs.Enqueue);

            // Write 512 KiB (far exceeding OS pipe buffer capacity) to verify drain prevents writer deadlock.
            byte[] payload = new byte[512 * 1024];
            Array.Fill(payload, (byte)'E');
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

            Assert.Contains(logs, l => l.Contains("ffmpeg stderr log drain error"));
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
    [Trait("Category", "Gpu")]
    public void GpuFrameReadbackRing_TripleBufferedNonStallingFifo_UnpaddedPixelsAndValidation()
    {
        const uint w = 322; // non-256-aligned: 322 * 4 = 1288 -> aligned pitch 1536
        const uint h = 180;
        const int totalFrames = 6;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var frameRing = new FrameRing(device.Device);
        using var readback = new GpuFrameReadbackRing(device.Device, w, h, Format.B8G8R8A8_UNorm, slotCount: 3);

        Assert.Equal(1536, readback.RowPitchBytes);
        Assert.Equal(3, readback.SlotCount);
        Assert.Equal(3, readback.FreeCount);
        Assert.True(readback.HasFreeSlot);
        Assert.Equal(CapturePixelFormat.Bgra8, readback.PixelFormat);

        // One Texture2D source per ring slot prevents cross-submission write-after-read hazards when 3 frames are in flight.
        var sources = new D3D12TrackedResource[frameRing.FrameCount];
        var uploads = new ID3D12Resource[totalFrames];
        try
        {
            for (int i = 0; i < sources.Length; i++)
            {
                ID3D12Resource tex = device.Device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Texture2D(Format.B8G8R8A8_UNorm, w, h, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget),
                    ResourceStates.Common);
                tex.Name = $"Test.CaptureSrc[{i}]";
                sources[i] = new D3D12TrackedResource(tex, ResourceStates.Common, tex.Name);
            }

            var fp = new PlacedSubresourceFootPrint
            {
                Offset = 0,
                Footprint = new SubresourceFootPrint(Format.B8G8R8A8_UNorm, w, h, 1, (uint)readback.RowPitchBytes),
            };
            ulong uploadBytes = readback.BufferSizeBytes;
            for (int f = 0; f < totalFrames; f++)
            {
                uploads[f] = device.Device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(uploadBytes),
                    ResourceStates.GenericRead);
                Span<byte> dst = uploads[f].Map<byte>(0, (int)uploadBytes);
                FillPatternFrame(dst, (int)w, (int)h, readback.RowPitchBytes, f);
                uploads[f].Unmap(0, null);
            }

            var receivedIndices = new List<ulong>();
            byte[] unpacked = new byte[w * h * 4];
            byte[] expected = new byte[w * h * 4];

            void VerifyCapturedFrame(in CapturedFrame frame)
            {
                int frameIdx = (int)frame.Meta.FrameIndex;
                Assert.Equal((int)w, frame.Width);
                Assert.Equal((int)h, frame.Height);
                Assert.Equal(CapturePixelFormat.Bgra8, frame.PixelFormat);
                Assert.Equal(readback.RowPitchBytes, frame.RowPitchBytes);

                PixelRowPacker.UnpadRows(frame.PitchedBytes, frame.RowPitchBytes, frame.Width, frame.Height, 4, unpacked);
                FillPatternFrame(expected, (int)w, (int)h, (int)w * 4, frameIdx);
                Assert.Equal(expected, unpacked);
                receivedIndices.Add(frame.Meta.FrameIndex);
            }

            // Phase A: Submit 3 frames without draining -> ring becomes full and 4th TryRecordCapture returns null without stalling.
            for (int f = 0; f < 3; f++)
            {
                FrameRing.FrameSlot slot = frameRing.BeginFrame();
                D3D12TrackedResource src = sources[slot.Index];
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                UploadFrame(cmd, src, uploads[f], fp);
                src.Transition(cmd, ResourceStates.RenderTarget);

                ReadbackTicket? ticket = readback.TryRecordCapture(
                    cmd,
                    src.Resource,
                    ResourceStates.RenderTarget,
                    new CaptureFrameMeta((ulong)f, f / 60f, 1.0f));
                Assert.NotNull(ticket);
                src.Transition(cmd, ResourceStates.Common);
                cmd.Close();

                device.DirectQueue.ExecuteCommandList(cmd);
                readback.MarkSubmitted(device.DirectQueue, ticket!.Value);
                frameRing.EndFrame(device.DirectQueue);
            }

            Assert.False(readback.HasFreeSlot);
            Assert.Equal(0, readback.FreeCount);
            Assert.Equal(3, readback.PendingCount);

            // Attempt 4th capture while full -> returns null without stalling
            {
                FrameRing.FrameSlot probeSlot = frameRing.BeginFrame();
                using var probeCmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, probeSlot.DirectAllocator);
                ReadbackTicket? nullTicket = readback.TryRecordCapture(
                    probeCmd,
                    sources[probeSlot.Index].Resource,
                    ResourceStates.Common,
                    new CaptureFrameMeta(99));
                Assert.Null(nullTicket);
                probeCmd.Close();
                device.DirectQueue.ExecuteCommandList(probeCmd);
                frameRing.EndFrame(device.DirectQueue);
            }

            // Phase B: Drain oldest and continue frames 3..5
            Assert.True(readback.WaitAndDrainOldest(VerifyCapturedFrame));
            Assert.True(readback.HasFreeSlot);

            for (int f = 3; f < totalFrames; f++)
            {
                if (!readback.HasFreeSlot)
                {
                    Assert.True(readback.WaitAndDrainOldest(VerifyCapturedFrame));
                }

                FrameRing.FrameSlot slot = frameRing.BeginFrame();
                D3D12TrackedResource src = sources[slot.Index];
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                UploadFrame(cmd, src, uploads[f], fp);
                src.Transition(cmd, ResourceStates.RenderTarget);

                ReadbackTicket? ticket = readback.TryRecordCapture(
                    cmd,
                    src.Resource,
                    ResourceStates.RenderTarget,
                    new CaptureFrameMeta((ulong)f, f / 60f, 1.0f));
                Assert.NotNull(ticket);
                src.Transition(cmd, ResourceStates.Common);
                cmd.Close();

                device.DirectQueue.ExecuteCommandList(cmd);
                readback.MarkSubmitted(device.DirectQueue, ticket!.Value);
                frameRing.EndFrame(device.DirectQueue);

                readback.DrainCompleted(VerifyCapturedFrame);
            }

            readback.Flush(VerifyCapturedFrame);
            Assert.Equal(new ulong[] { 0, 1, 2, 3, 4, 5 }, receivedIndices);
            Assert.Equal(0, readback.PendingCount);
            Assert.Equal(3, readback.FreeCount);

            // Phase C: AwaitingSignal guard on Flush & Resize + mismatch validation + Resize
            {
                FrameRing.FrameSlot slot = frameRing.BeginFrame();
                D3D12TrackedResource src = sources[slot.Index];
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                ReadbackTicket? unsubmitted = readback.TryRecordCapture(cmd, src.Resource, src.State, new CaptureFrameMeta(42));
                Assert.NotNull(unsubmitted);
                Assert.Equal(1, readback.AwaitingSignalCount);

                Assert.Throws<InvalidOperationException>(() => readback.Flush(VerifyCapturedFrame));
                Assert.Throws<InvalidOperationException>(() => readback.Resize(320, 180));

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                readback.MarkSubmitted(device.DirectQueue, unsubmitted!.Value);
                frameRing.EndFrame(device.DirectQueue);
                Assert.Equal(1, readback.Flush((in CapturedFrame frame) => Assert.Equal(42UL, frame.Meta.FrameIndex)));
            }

            // Mismatch rejection
            using (ID3D12Resource wrongSizeTex = device.Device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(Format.B8G8R8A8_UNorm, 64, 64, 1, 1, 1, 0, ResourceFlags.None),
                ResourceStates.Common))
            {
                FrameRing.FrameSlot slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                Assert.Throws<ArgumentException>(() => readback.TryRecordCapture(cmd, wrongSizeTex, ResourceStates.Common));
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
            }

            readback.Resize(320, 180, Format.R8G8B8A8_UNorm);
            Assert.Equal(320u, readback.Width);
            Assert.Equal(180u, readback.Height);
            Assert.Equal(1280, readback.RowPitchBytes);
            Assert.Equal(CapturePixelFormat.Rgba8, readback.PixelFormat);
            Assert.Equal(3, readback.FreeCount);

            // Strong exception safety: overflowing Resize throws and leaves ring intact at 320x180 Rgba8
            Assert.Throws<ArgumentOutOfRangeException>(() => readback.Resize(1_000_000, 1_000_000));
            Assert.Equal(320u, readback.Width);
            Assert.Equal(180u, readback.Height);
            Assert.Equal(1280, readback.RowPitchBytes);
            Assert.Equal(CapturePixelFormat.Rgba8, readback.PixelFormat);
            Assert.Equal(3, readback.FreeCount);

            // Verify CopySource direct capture + cross-queue MarkSubmitted rejection + throwing callback unmaps/releases + re-entrancy guard
            using (ID3D12Resource rgbaTex = device.Device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 320, 180, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget),
                ResourceStates.CopySource))
            using (ID3D12CommandQueue secondQueue = device.Device.CreateCommandQueue(CommandListType.Direct))
            {
                FrameRing.FrameSlot slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                ReadbackTicket? ticket = readback.TryRecordCapture(cmd, rgbaTex, ResourceStates.CopySource, new CaptureFrameMeta(77));
                Assert.NotNull(ticket);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);

                Assert.Throws<InvalidOperationException>(() => readback.MarkSubmitted(secondQueue, ticket!.Value));
                readback.MarkSubmitted(device.DirectQueue, ticket!.Value);
                frameRing.EndFrame(device.DirectQueue);

                var cbEx = Assert.Throws<InvalidOperationException>(() => readback.Flush((in CapturedFrame _) =>
                {
                    var reentrantEx = Assert.Throws<InvalidOperationException>(() => readback.Resize(64, 64));
                    Assert.Contains("re-entered", reentrantEx.Message);
                    throw new InvalidOperationException("Callback failure");
                }));
                Assert.Equal("Callback failure", cbEx.Message);
                Assert.Equal(3, readback.FreeCount);
                Assert.Equal(0, readback.PendingCount);
            }

            device.WaitForIdle();
            Assert.Empty(device.DrainValidationErrors());
        }
        finally
        {
            foreach (ID3D12Resource? upload in uploads)
            {
                upload?.Dispose();
            }

            foreach (D3D12TrackedResource? src in sources)
            {
                src?.Dispose();
            }
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void GpuFrameReadbackRing_WithFfmpegPipeVideoRecorder_EncodesValidMp4()
    {
        const uint w = 322;
        const uint h = 180;
        const int totalFrames = 6;

        string tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "fensalir-cut5a-ffmpeg-" + Guid.NewGuid().ToString("N"))).FullName;

        try
        {
            string outMp4 = Path.Combine(tempDir, "capture.mp4");
            string keyframesDir = Path.Combine(tempDir, "keyframes");
            var logs = new ConcurrentQueue<string>();

            var opts = new FfmpegVideoOptions(
                OutputPath: outMp4,
                Width: (int)w,
                Height: (int)h,
                Fps: 60,
                PixelFormat: CapturePixelFormat.Bgra8,
                TotalFrames: totalFrames,
                KeyframesDir: keyframesDir,
                OnLog: logs.Enqueue);

            using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var frameRing = new FrameRing(device.Device);
            using var readback = new GpuFrameReadbackRing(device.Device, w, h, Format.B8G8R8A8_UNorm, slotCount: 3);
            using var recorder = new FfmpegPipeVideoRecorder(opts);

            var sources = new D3D12TrackedResource[frameRing.FrameCount];
            var uploads = new ID3D12Resource[totalFrames];
            try
            {
                for (int i = 0; i < sources.Length; i++)
                {
                    ID3D12Resource tex = device.Device.CreateCommittedResource(
                        HeapType.Default,
                        ResourceDescription.Texture2D(Format.B8G8R8A8_UNorm, w, h, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget),
                        ResourceStates.Common);
                    sources[i] = new D3D12TrackedResource(tex, ResourceStates.Common, $"Test.FfmpegSrc[{i}]");
                }

                var fp = new PlacedSubresourceFootPrint
                {
                    Offset = 0,
                    Footprint = new SubresourceFootPrint(Format.B8G8R8A8_UNorm, w, h, 1, (uint)readback.RowPitchBytes),
                };

                for (int f = 0; f < totalFrames; f++)
                {
                    uploads[f] = device.Device.CreateCommittedResource(
                        HeapType.Upload,
                        ResourceDescription.Buffer(readback.BufferSizeBytes),
                        ResourceStates.GenericRead);
                    Span<byte> dst = uploads[f].Map<byte>(0, (int)readback.BufferSizeBytes);
                    FillPatternFrame(dst, (int)w, (int)h, readback.RowPitchBytes, f);
                    uploads[f].Unmap(0, null);
                }

                for (int f = 0; f < totalFrames && !recorder.HasFailed; f++)
                {
                    if (!readback.HasFreeSlot)
                    {
                        readback.WaitAndDrainOldest(recorder.WritePitchedFrame);
                    }

                    FrameRing.FrameSlot slot = frameRing.BeginFrame();
                    D3D12TrackedResource src = sources[slot.Index];
                    using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                    UploadFrame(cmd, src, uploads[f], fp);
                    src.Transition(cmd, ResourceStates.RenderTarget);

                    string? kf = (f == 0 || f == totalFrames - 1) ? $"frame_{f:D4}.png" : null;
                    ReadbackTicket? ticket = readback.TryRecordCapture(
                        cmd,
                        src.Resource,
                        ResourceStates.RenderTarget,
                        new CaptureFrameMeta((ulong)f, f / 60f, 1.0f, kf));
                    Assert.NotNull(ticket);

                    src.Transition(cmd, ResourceStates.Common);
                    cmd.Close();

                    device.DirectQueue.ExecuteCommandList(cmd);
                    readback.MarkSubmitted(device.DirectQueue, ticket!.Value);
                    frameRing.EndFrame(device.DirectQueue);

                    readback.DrainCompleted(recorder.WritePitchedFrame);
                }

                readback.Flush(recorder.WritePitchedFrame);
                int exitCode = recorder.Finish();
                Assert.Equal(0, exitCode);
                Assert.False(recorder.HasFailed, recorder.LastError ?? "ffmpeg failed");
                Assert.Equal(totalFrames, recorder.FramesWritten);

                Assert.True(File.Exists(outMp4));
                Assert.True(new FileInfo(outMp4).Length > 0);
                Assert.True(File.Exists(recorder.LogPath));
                Assert.True(File.Exists(Path.Combine(keyframesDir, "frame_0000.png")));
                Assert.True(File.Exists(Path.Combine(keyframesDir, "frame_0005.png")));

                device.WaitForIdle();
                Assert.Empty(device.DrainValidationErrors());
            }
            finally
            {
                foreach (ID3D12Resource? upload in uploads)
                {
                    upload?.Dispose();
                }

                foreach (D3D12TrackedResource? src in sources)
                {
                    src?.Dispose();
                }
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

    private static void UploadFrame(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource dstTex,
        ID3D12Resource uploadBuffer,
        PlacedSubresourceFootPrint footprint)
    {
        dstTex.Transition(cmd, ResourceStates.CopyDest);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(dstTex.Resource, 0),
            0, 0, 0,
            new TextureCopyLocation(uploadBuffer, footprint),
            null);
    }

    private static void FillPatternFrame(Span<byte> buffer, int width, int height, int rowPitchBytes, int frameIndex)
    {
        buffer.Clear();
        for (int y = 0; y < height; y++)
        {
            int rowStart = y * rowPitchBytes;
            for (int x = 0; x < width; x++)
            {
                int px = rowStart + x * 4;
                buffer[px + 0] = (byte)((x * 3 + frameIndex * 41) & 0xFF);        // B
                buffer[px + 1] = (byte)((y * 5 + frameIndex * 23) & 0xFF);        // G
                buffer[px + 2] = (byte)(((x + y) * 2 + frameIndex * 59) & 0xFF); // R
                buffer[px + 3] = 255;                                             // A
            }
        }
    }

    private static void AssertSequence(IReadOnlyList<string> args, string flag, string value)
    {
        for (int i = 0; i < args.Count - 1; i++)
        {
            if (args[i] == flag && args[i + 1] == value)
            {
                return;
            }
        }

        Assert.Fail($"Expected consecutive arguments '{flag} {value}' in [{string.Join(' ', args)}].");
    }

    private sealed class ThrowingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Simulated broken pipe.");
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("Simulated broken pipe.");
    }

    private sealed class ThrowingFlushStream : Stream
    {
        public bool WasDisposed { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() => throw new IOException("Simulated flush error.");
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override void Write(ReadOnlySpan<byte> buffer) { }
        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void GpuFrameReadbackRing_HdrR16G16B16A16Float_RawReadbackPreservesPayload()
    {
        const uint w = 66; // 66 * 8 = 528 -> aligned pitch 768
        const uint h = 32;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var frameRing = new FrameRing(device.Device);
        using var readback = new GpuFrameReadbackRing(device.Device, w, h, Format.R16G16B16A16_Float, slotCount: 2);

        Assert.Null(readback.PixelFormat);
        Assert.Equal(8, readback.BytesPerPixel);
        Assert.Equal(768, readback.RowPitchBytes);
        Assert.Throws<NotSupportedException>(() => readback.DrainCompleted((in CapturedFrame _) => { }));

        ID3D12Resource? hdrTexResource = null;
        D3D12TrackedResource? hdrTex = null;
        ID3D12Resource? upload = null;
        try
        {
            hdrTexResource = device.Device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(Format.R16G16B16A16_Float, w, h, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget),
                ResourceStates.Common);
            hdrTex = new D3D12TrackedResource(hdrTexResource, ResourceStates.Common, "Test.HdrSrc");

            upload = device.Device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(readback.BufferSizeBytes),
                ResourceStates.GenericRead);

            byte[] expectedPacked = new byte[w * h * 8];
            Span<byte> uploadSpan = upload.Map<byte>(0, (int)readback.BufferSizeBytes);
            uploadSpan.Clear();
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w * 8; x++)
                {
                    byte val = (byte)((y * 31 + x * 17 + 5) & 0xFF);
                    uploadSpan[y * readback.RowPitchBytes + x] = val;
                    expectedPacked[y * ((int)w * 8) + x] = val;
                }
            }
            upload.Unmap(0, null);

            var fp = new PlacedSubresourceFootPrint
            {
                Offset = 0,
                Footprint = new SubresourceFootPrint(Format.R16G16B16A16_Float, w, h, 1, (uint)readback.RowPitchBytes),
            };

            FrameRing.FrameSlot slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            UploadFrame(cmd, hdrTex, upload, fp);
            ReadbackTicket? ticket = readback.TryRecordCapture(cmd, hdrTex.Resource, hdrTex.State, new CaptureFrameMeta(9));
            Assert.NotNull(ticket);
            hdrTex.Transition(cmd, ResourceStates.Common);
            cmd.Close();

            device.DirectQueue.ExecuteCommandList(cmd);
            readback.MarkSubmitted(device.DirectQueue, ticket!.Value);
            frameRing.EndFrame(device.DirectQueue);

            byte[] actualPacked = new byte[expectedPacked.Length];
            int drained = readback.FlushRaw((int width, int height, Format format, int rowPitchBytes, ReadOnlySpan<byte> pitched, CaptureFrameMeta meta) =>
            {
                Assert.Equal((int)w, width);
                Assert.Equal((int)h, height);
                Assert.Equal(Format.R16G16B16A16_Float, format);
                Assert.Equal(768, rowPitchBytes);
                Assert.Equal(9UL, meta.FrameIndex);
                PixelRowPacker.UnpadRows(pitched, rowPitchBytes, width, height, 8, actualPacked);
            });

            Assert.Equal(1, drained);
            Assert.Equal(expectedPacked, actualPacked);

            device.WaitForIdle();
            Assert.Empty(device.DrainValidationErrors());
        }
        finally
        {
            upload?.Dispose();
            hdrTex?.Dispose();
        }
    }
}
