using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class SaltyR2cGeomThingHardeningTests
{
    [Fact]
    [Trait("Category", "Cpu")]
    public void ThingSurfaceBuilder_MsgPackWriter_EmitsStr32AndUInt64_WithoutTruncation()
    {
        // 1. 70,000-byte UTF-8 string must emit 0xDB (str 32) + BE uint32 length and round-trip exact length.
        var bigStr = new string('x', 70_000);
        var strWriter = new ThingSurfaceBuilder.MsgPackWriter();
        strWriter.Str(bigStr);
        var strBytes = strWriter.ToArray();
        Assert.Equal(0xDB, strBytes[0]);
        Assert.Equal(70_000u, BinaryPrimitives.ReadUInt32BigEndian(strBytes.AsSpan(1, 4)));
        Assert.Equal(1 + 4 + 70_000, strBytes.Length);
        Assert.Equal(bigStr, Encoding.UTF8.GetString(strBytes, 5, 70_000));

        // Verify BuildSurface also emits 0xDB for a 70,000-byte TextSpec string.
        var root = new ThingSurfaceBuilder.BoxSpec
        {
            Id = "root",
            Children =
            {
                new ThingSurfaceBuilder.TextSpec
                {
                    Id = "long-text",
                    Text = bigStr,
                    StyleToken = "body",
                },
            },
        };
        var surfacePayload = ThingSurfaceBuilder.BuildSurface("test.provider", "hud", 1, "Long Text", root);
        var decodedStr = FindFirstStringOfLength(surfacePayload, 70_000);
        Assert.Equal(bigStr, decodedStr);

        // 2. ulong millisecond timestamp > uint.MaxValue must emit 0xCF (uint 64) + BE uint64.
        const ulong tsMs = 1_800_000_000_000UL;
        var uintWriter = new ThingSurfaceBuilder.MsgPackWriter();
        uintWriter.UInt(tsMs);
        var uintBytes = uintWriter.ToArray();
        Assert.Equal(0xCF, uintBytes[0]);
        Assert.Equal(9, uintBytes.Length);
        Assert.Equal(tsMs, BinaryPrimitives.ReadUInt64BigEndian(uintBytes.AsSpan(1, 8)));

        // Boundary check: uint.MaxValue uses 0xCE (uint 32), uint.MaxValue + 1 uses 0xCF (uint 64).
        var u32Writer = new ThingSurfaceBuilder.MsgPackWriter();
        u32Writer.UInt(uint.MaxValue);
        Assert.Equal(0xCE, u32Writer.ToArray()[0]);

        var u64MinWriter = new ThingSurfaceBuilder.MsgPackWriter();
        u64MinWriter.UInt((ulong)uint.MaxValue + 1UL);
        var u64MinBytes = u64MinWriter.ToArray();
        Assert.Equal(0xCF, u64MinBytes[0]);
        Assert.Equal((ulong)uint.MaxValue + 1UL, BinaryPrimitives.ReadUInt64BigEndian(u64MinBytes.AsSpan(1, 8)));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void ThingSurfaceBuilder_RejectsNonFiniteF64()
    {
        var badNan = new ThingSurfaceBuilder.BoxSpec { Id = "bad", Width = double.NaN };
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ThingSurfaceBuilder.BuildSurface("test.provider", "hud", 1, "Bad", badNan));

        var badInf = new ThingSurfaceBuilder.BoxSpec { Id = "bad", Height = double.PositiveInfinity };
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ThingSurfaceBuilder.BuildSurface("test.provider", "hud", 1, "Bad", badInf));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void ThingOverlayPass_FfiValidators_RejectOobAtlasBitmapBatchAndScissorOverflow()
    {
        // 1. ApplyAtlasDelta chunk validation
        var validChunk = new ThingAtlasChunk
        {
            dst_texel_offset = 10u,
            texel_len = 4u,
            byte_offset = 16u,
            byte_len = 4u * ThingOverlayPass.BytesPerTexel,
        };
        Assert.True(ThingOverlayPass.ValidateAtlasChunk(in validChunk, stagingBytesLen: 256u, hasStagingPtr: true, totalTexels: 64u));

        // OOB staging_bytes_len
        var oobStagingChunk = validChunk with { byte_offset = 240u };
        Assert.False(ThingOverlayPass.ValidateAtlasChunk(in oobStagingChunk, stagingBytesLen: 256u, hasStagingPtr: true, totalTexels: 64u));

        // null staging ptr when byte_len > 0
        Assert.False(ThingOverlayPass.ValidateAtlasChunk(in validChunk, stagingBytesLen: 256u, hasStagingPtr: false, totalTexels: 64u));

        // Mismatched byte_len != texel_len * 16
        var mismatchChunk = validChunk with { byte_len = 32u };
        Assert.False(ThingOverlayPass.ValidateAtlasChunk(in mismatchChunk, stagingBytesLen: 256u, hasStagingPtr: true, totalTexels: 64u));

        // OOB destination atlas bounds
        var oobDstChunk = validChunk with { dst_texel_offset = 62u };
        Assert.False(ThingOverlayPass.ValidateAtlasChunk(in oobDstChunk, stagingBytesLen: 256u, hasStagingPtr: true, totalTexels: 64u));

        // 2. UploadBitmapGlyphs 64-bit pitch & bounds validation (rejects 32-bit overflow width = 0x4000_0000)
        var overflowBitmap = new ThingBitmapGlyphUpload
        {
            bitmap_id = 1u,
            width = 0x4000_0000u,
            height = 1u,
            byte_offset = 0u,
            byte_len = 64u,
        };
        Assert.False(ThingOverlayPass.ValidateBitmapGlyphUpload(
            in overflowBitmap, stagingBytesLen: 1024u, hasStagingPtr: true, out _, out _, out _));

        var tooWideBitmap = overflowBitmap with { width = 16385u, height = 1u, byte_len = 16385u * 4u };
        Assert.False(ThingOverlayPass.ValidateBitmapGlyphUpload(
            in tooWideBitmap, stagingBytesLen: 1_000_000u, hasStagingPtr: true, out _, out _, out _));

        var validBitmap = new ThingBitmapGlyphUpload
        {
            bitmap_id = 2u,
            width = 64u,
            height = 32u,
            byte_offset = 128u,
            byte_len = 64u * 32u * 4u,
        };
        Assert.True(ThingOverlayPass.ValidateBitmapGlyphUpload(
            in validBitmap,
            stagingBytesLen: 128u + 64u * 32u * 4u,
            hasStagingPtr: true,
            out var srcRowBytes,
            out var alignedPitch,
            out var totalUploadBytes));
        Assert.Equal(256UL, srcRowBytes);
        Assert.Equal(256UL, alignedPitch);
        Assert.Equal(256UL * 32UL, totalUploadBytes);

        // 3. Batch start + count 64-bit range check (rejects uint.MaxValue wrap and OOB)
        Assert.True(ThingOverlayPass.IsBatchRangeInBounds(start: 2u, count: 3u, instancesLen: 5u));
        Assert.False(ThingOverlayPass.IsBatchRangeInBounds(start: 3u, count: 3u, instancesLen: 5u));
        Assert.False(ThingOverlayPass.IsBatchRangeInBounds(start: uint.MaxValue - 1u, count: 4u, instancesLen: 10u));

        // 4. Scissor float-to-int clamping (w = 3e9f and +Inf must clamp to [0, width] instead of int.MinValue)
        Assert.True(ThingOverlayPass.TryComputeScissorRect(
            new ThingRect { x = 10f, y = 20f, w = 3e9f, h = 100f },
            scale: 1f,
            targetWidth: 1920u,
            targetHeight: 1080u,
            out var hugeWRect));
        Assert.Equal(10, hugeWRect.Left);
        Assert.Equal(20, hugeWRect.Top);
        Assert.Equal(1910, hugeWRect.Width);
        Assert.Equal(100, hugeWRect.Height);

        Assert.True(ThingOverlayPass.TryComputeScissorRect(
            new ThingRect { x = -50f, y = 0f, w = float.PositiveInfinity, h = float.PositiveInfinity },
            scale: 1f,
            targetWidth: 1920u,
            targetHeight: 1080u,
            out var infRect));
        Assert.Equal(new RectI(0, 0, 1920, 1080), infRect);

        Assert.False(ThingOverlayPass.TryComputeScissorRect(
            new ThingRect { x = float.NaN, y = 0f, w = 100f, h = 100f },
            scale: 1f,
            targetWidth: 1920u,
            targetHeight: 1080u,
            out _));

        Assert.False(ThingOverlayPass.TryComputeScissorRect(
            new ThingRect { x = float.NegativeInfinity, y = 0f, w = float.PositiveInfinity, h = 100f },
            scale: 1f,
            targetWidth: 1920u,
            targetHeight: 1080u,
            out _));

        // 5. ImageSrvResolver BindlessSrv validation
        Assert.False(ThingOverlayPass.IsValidBindlessSrv(BindlessSrv.Invalid));
        Assert.False(ThingOverlayPass.IsValidBindlessSrv(new BindlessSrv(BindlessHeap.MaxResourceDescriptors)));
        Assert.True(ThingOverlayPass.IsValidBindlessSrv(new BindlessSrv(BindlessHeap.MaxResourceDescriptors - 1u)));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void ClusterLodPass_MetadataSlabAllocator_ReusesAndCoalesces_25Cycles_ZeroLeak()
    {
        var alloc = new ClusterLodPass.MetadataSlabAllocator(capacity: 4096u);

        for (var i = 0; i < 25; i++)
        {
            var off = alloc.Allocate(1000u);
            Assert.Equal(0u, off);
            Assert.Equal(1000u, alloc.HighWaterMark);

            alloc.Free(off, 1000u);
            Assert.Equal(0u, alloc.HighWaterMark);
            Assert.Equal(0, alloc.FreeRangeCount);
        }

        // Interleaved allocation + middle hole coalescing + tail shrinking
        var a = alloc.Allocate(1000u);
        var b = alloc.Allocate(1000u);
        var c = alloc.Allocate(1000u);
        var d = alloc.Allocate(1000u);
        Assert.Equal(4000u, alloc.HighWaterMark);

        alloc.Free(b, 1000u); // [1000, 2000)
        alloc.Free(c, 1000u); // coalesces with b -> [1000, 3000)
        Assert.Equal(1, alloc.FreeRangeCount);

        var big = alloc.Allocate(2000u); // first-fit into coalesced [1000, 3000)
        Assert.Equal(1000u, big);
        Assert.Equal(4000u, alloc.HighWaterMark);

        alloc.Free(d, 1000u); // tail shrinks to 3000
        Assert.Equal(3000u, alloc.HighWaterMark);
        alloc.Free(big, 2000u); // tail shrinks to 1000
        Assert.Equal(1000u, alloc.HighWaterMark);
        alloc.Free(a, 1000u); // tail shrinks to 0
        Assert.Equal(0u, alloc.HighWaterMark);
        Assert.Equal(0, alloc.FreeRangeCount);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void ClusterLodOptions_ValidateOptions_RejectsOverflowAndUpperBounds()
    {
        ClusterLodPass.ValidateOptions(new ClusterLodPassOptions
        {
            MaxPages = ClusterLodPass.MaxAllowedPages,
            MaxGroupWords = ClusterLodPass.MaxAllowedGroupWords,
            MaxTileBounds = ClusterLodPass.MaxAllowedTileBounds,
            MaxVisibleClusters = ClusterLodPass.MaxAllowedVisibleClusters,
            MaxCandidates = ClusterLodPass.MaxAllowedCandidates,
        });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClusterLodPass.ValidateOptions(new ClusterLodPassOptions { MaxPages = uint.MaxValue }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClusterLodPass.ValidateOptions(new ClusterLodPassOptions { MaxPages = ClusterLodPass.MaxAllowedPages + 1u }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClusterLodPass.ValidateOptions(new ClusterLodPassOptions { MaxGroupWords = ClusterLodPass.MaxAllowedGroupWords + 1u }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClusterLodPass.ValidateOptions(new ClusterLodPassOptions { MaxTileBounds = ClusterLodPass.MaxAllowedTileBounds + 1u }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClusterLodPass.ValidateOptions(new ClusterLodPassOptions { MaxVisibleClusters = ClusterLodPass.MaxAllowedVisibleClusters + 1u }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClusterLodPass.ValidateOptions(new ClusterLodPassOptions { MaxCandidates = ClusterLodPass.MaxAllowedCandidates + 1u }));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void ClusterPageCachePolicy_NeverEvictsSameFrameAgeZeroSlot_AndSanitizesNaNTransform()
    {
        var slots = new ClusterCacheSlotState[2];
        slots[0] = new ClusterCacheSlotState
        {
            AssetId = 0,
            PageId = 0,
            Occupied = true,
            Pinned = false,
            LastUsedFrame = 20UL, // age == 0 on currentFrame == 20
            WorldCenter = new Vector3(5000f, 0f, 0f),
            WorldRadius = 10f,
        };
        slots[1] = new ClusterCacheSlotState
        {
            AssetId = 0,
            PageId = 1,
            Occupied = true,
            Pinned = false,
            LastUsedFrame = 19UL, // age == 1 (< grace 4)
            WorldCenter = new Vector3(1000f, 0f, 0f),
            WorldRadius = 10f,
        };

        // Even though slot 0 is farther (5000m > 1000m), age == 0 must NEVER be evicted in same frame; picks slot 1.
        Assert.True(ClusterPageCachePolicy.SelectEvictionVictim(
            slots, currentFrame: 20UL, evictionGraceFrames: 4, hasCamera: true, Vector3.Zero, requestedPageDistWorld: 10f, out var victim));
        Assert.Equal(1u, victim);

        // If all non-pinned slots are age == 0, returns false instead of thrashing same-frame uploads.
        slots[1].LastUsedFrame = 20UL;
        Assert.False(ClusterPageCachePolicy.SelectEvictionVictim(
            slots, currentFrame: 20UL, evictionGraceFrames: 4, hasCamera: true, Vector3.Zero, requestedPageDistWorld: 10f, out _));

        // Even when evictionGraceFrames == 0, age == 0 same-frame uploads are protected in Pass 1 and Pass 2,
        // while age == 1 (prior GPU feedback frame) is evictable.
        slots[1].LastUsedFrame = 19UL;
        Assert.True(ClusterPageCachePolicy.SelectEvictionVictim(
            slots, currentFrame: 20UL, evictionGraceFrames: 0, hasCamera: true, Vector3.Zero, requestedPageDistWorld: 10f, out victim));
        Assert.Equal(1u, victim);
        slots[1].LastUsedFrame = 20UL;
        Assert.False(ClusterPageCachePolicy.SelectEvictionVictim(
            slots, currentFrame: 20UL, evictionGraceFrames: 0, hasCamera: true, Vector3.Zero, requestedPageDistWorld: 10f, out _));

        // TransformPageBounds sanitizes NaN model
        var nanMatrix = new Matrix4x4(
            float.NaN, 0f, 0f, 0f,
            0f, 1f, 0f, 0f,
            0f, 0f, 1f, 0f,
            0f, 0f, 0f, 1f);
        var scale = ClusterPageCachePolicy.GetMaxRowScale(in nanMatrix);
        Assert.True(float.IsFinite(scale));
        ClusterPageCachePolicy.TransformPageBounds(
            new ClodPageBounds(new Vector3(1f, 2f, 3f), 5f),
            in nanMatrix,
            scale,
            out var wc,
            out var wr);
        Assert.True(float.IsFinite(wc.X) && float.IsFinite(wc.Y) && float.IsFinite(wc.Z));
        Assert.True(float.IsFinite(wr));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public async Task ClusterPageStreamer_PurgeAsset_And_ClodAsset_ConcurrentReadAndDispose_AreSafe()
    {
        var clodBytes = BuildMultiPageClod(pageCount: 4, compressPages: true, onlyFirstPinned: true);
        var tempPath = Path.Combine(Path.GetTempPath(), $"fensalir_r2c_{Guid.NewGuid():N}.clod");
        File.WriteAllBytes(tempPath, clodBytes);

        try
        {
            // 1. PurgeAsset clears permanentFailed / retryCounts for unregistered (assetIndex, generation).
            using (var asset = ClodAssetLoader.Open(tempPath))
            using (var missingFileAsset = ClodAssetLoader.Open(tempPath))
            {
                File.Delete(tempPath);
                using var streamer = new ClusterPageStreamer();
                var req = new PageIoRequest(AssetIndex: 2, Generation: 5u, PageId: 1, missingFileAsset);
                for (var attempt = 0; attempt < ClusterPageStreamer.MaxRetries; attempt++)
                {
                    Assert.Equal(EnqueueResult.Enqueued, streamer.TryEnqueue(in req));
                    SpinWaitUntil(() => streamer.PendingIoCount == 0, timeoutMs: 2000);
                }

                Assert.Equal(EnqueueResult.AlreadyQueuedOrFailed, streamer.TryEnqueue(in req));
                Assert.Equal((1, 0), streamer.GetFailureCountsForAsset(2, 5u));

                streamer.PurgeAsset(2, 5u);
                Assert.Equal((0, 0), streamer.GetFailureCountsForAsset(2, 5u));
                Assert.Equal(EnqueueResult.Enqueued, streamer.TryEnqueue(in req));
                SpinWaitUntil(() => streamer.PendingIoCount == 0, timeoutMs: 2000);

                // In-flight PurgeAsset while request is queued/running must prevent worker catch blocks from re-inserting stale failures.
                using var gate = new ManualResetEventSlim(false);
                using var gatedStreamer = new ClusterPageStreamer(ClusterPageStreamer.DefaultIoChannelCapacity, gate);
                Assert.Equal(EnqueueResult.Enqueued, gatedStreamer.TryEnqueue(in req));
                gatedStreamer.PurgeAsset(2, 5u);
                gate.Set();
                SpinWaitUntil(() => gatedStreamer.PendingIoCount == 0, timeoutMs: 2000);
                Assert.Equal((0, 0), gatedStreamer.GetFailureCountsForAsset(2, 5u));
            }

            // 2. Concurrent ReadPage + Dispose never crashes or leaks unhandled handle race.
            File.WriteAllBytes(tempPath, clodBytes);
            var raceAsset = ClodAssetLoader.Open(tempPath);
            var expected = raceAsset.GetPinnedPageBytes(0).ToArray();
            var unexpectedErrors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

            using var startGate = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, 8).Select(idx => Task.Run(() =>
            {
                startGate.Wait();
                try
                {
                    for (var k = 0; k < 50; k++)
                    {
                        var bytes = raceAsset.ReadPage((ushort)(1 + (idx % 3)));
                        if (bytes.Length != expected.Length)
                        {
                            unexpectedErrors.Enqueue(new InvalidDataException("Length mismatch"));
                        }
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Expected once Dispose() runs.
                }
                catch (Exception ex)
                {
                    unexpectedErrors.Enqueue(ex);
                }
            })).ToArray();

            var disposer = Task.Run(() =>
            {
                startGate.Wait();
                Thread.Sleep(2);
                raceAsset.Dispose();
            });

            startGate.Set();
            await Task.WhenAll([.. tasks, disposer]);
            Assert.Empty(unexpectedErrors);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void FxPasses_SanitizeHostileInputs_OnCpu()
    {
        // RigidDebrisPass sanitizers
        Assert.Equal(1.2f, RigidDebrisPass.SanitizeFadeDuration(float.NaN));
        Assert.Equal(1.2f, RigidDebrisPass.SanitizeFadeDuration(float.PositiveInfinity));
        Assert.Equal(0f, RigidDebrisPass.SanitizeFadeDuration(-5f));
        Assert.Equal(0.5f, RigidDebrisPass.SanitizeDemNormalStep(float.NaN));
        Assert.Equal(0.5f, RigidDebrisPass.SanitizeDemNormalStep(-1f));
        var safeDem = RigidDebrisPass.SanitizeDemInfo(new Vector4(float.NaN, float.PositiveInfinity, -2f, 0f));
        Assert.Equal(new Vector4(0f, 0f, 1f, 2f), safeDem);
        var badColl = new RigidDebrisObbColliderGpu { Friction = float.NaN, Restitution = 5f };
        var safeColl = RigidDebrisPass.SanitizeCollider(in badColl);
        Assert.Equal(0.55f, safeColl.Friction);
        Assert.Equal(1f, safeColl.Restitution);

        // FireworksPass deltaTime clamp [0, 60]
        Assert.Equal(0f, FireworksPass.SanitizeDeltaTime(float.NaN));
        Assert.Equal(0f, FireworksPass.SanitizeDeltaTime(float.PositiveInfinity));
        Assert.Equal(0f, FireworksPass.SanitizeDeltaTime(-0.5f));
        Assert.Equal(60f, FireworksPass.SanitizeDeltaTime(1e30f));
        Assert.Equal(60f, FireworksPass.SanitizeDeltaTime(100f));
        Assert.Equal(1.5f, FireworksPass.SanitizeDeltaTime(1.5f));
        Assert.Equal(0.016f, FireworksPass.SanitizeDeltaTime(0.016f));

        // VfxPrimitivePass instance sanitizer
        var hostileVfx = new VfxPrimitiveInstanceGpu
        {
            Start = new Vector3(float.NaN, 1f, float.NegativeInfinity),
            End = new Vector3(float.PositiveInfinity, 2f, 3f),
            Color = new Vector4(1f, float.NaN, 0f, float.PositiveInfinity),
            SecondaryColor = new Vector4(float.NaN, float.NaN, float.NaN, float.NaN),
            RadiusStart = float.NaN,
            RadiusEnd = -2f,
            SoftFadeMeters = float.PositiveInfinity,
            AgeNorm = 5f,
            Param0 = float.NaN,
            Param1 = float.NegativeInfinity,
            Phase = float.NaN,
            UvScale = float.PositiveInfinity,
            AlphaScale = float.NaN,
            Kind = 99u,
            BlendMode = 99u,
        };
        var safeVfx = VfxPrimitivePass.SanitizeInstance(in hostileVfx);
        Assert.True(safeVfx.Kind < 5u);
        Assert.True(safeVfx.BlendMode < 2u);
        Assert.Equal(new Vector3(0f, 1f, 0f), safeVfx.Start);
        Assert.Equal(new Vector3(0f, 2f, 3f), safeVfx.End);
        Assert.Equal(0f, safeVfx.RadiusStart);
        Assert.Equal(0f, safeVfx.RadiusEnd);
        Assert.Equal(0f, safeVfx.AlphaScale);
        Assert.Equal(1f, safeVfx.AgeNorm);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ClusterLodPass_RegisterUnregister_1000PageAsset_25Times_NeverLeaks_AndRejectsOversizedPinned()
    {
        const uint w = 64;
        const uint h = 64;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var clusterPass = new ClusterLodPass(device, bindless, w, h, new ClusterLodPassOptions
        {
            FrameCount = frameRing.FrameCount,
            MaxClusters = 4096,
            MaxPages = 4096,
            MaxGroupWords = 512,
            MaxTileBounds = 256,
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 8L * ClusterLodConstants.ClodPageBytes },
        });

        using var asset1000 = ClodAssetLoader.Open(new MemoryStream(BuildMultiPageClod(1000, compressPages: false, onlyFirstPinned: true), writable: false));
        for (var cycle = 0; cycle < 25; cycle++)
        {
            var handle = clusterPass.RegisterAsset(asset1000);
            clusterPass.UnregisterAsset(handle);
        }

        using var tooManyPinned = ClodAssetLoader.Open(new MemoryStream(BuildMultiPageClod(16, compressPages: false, onlyFirstPinned: false), writable: false));
        Assert.Throws<InvalidOperationException>(() => clusterPass.RegisterAsset(tooManyPinned, materialTableSrv: null, enableStreaming: true));

        device.WaitForIdle();
        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ThingOverlayPass_Resize_MutatesViewportWithoutRecreatingHost()
    {
        using var device = FensalirDevice.CreateHeadless(320, 240, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var thingPass = new ThingOverlayPass(device, bindless, 320, 240, clientName: "fensalir.resizetest");

        Assert.Equal(320u, thingPass.Width);
        Assert.Equal(240u, thingPass.Height);
        Assert.Throws<ArgumentOutOfRangeException>(() => thingPass.Resize(0, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => thingPass.Resize(100, -1));

        thingPass.Resize(1280, 720);
        Assert.Equal(1280u, thingPass.Width);
        Assert.Equal(720u, thingPass.Height);

        device.WaitForIdle();
        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void RigidDebris_ClearSkipsDrawBeforeStep_AndFxPassesTolerateHostileInputs()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var debrisPass = new RigidDebrisPass(device, bindless, frameCount: frameRing.FrameCount, maxDebris: 64, maxSpawnsPerFrame: 16, maxColliders: 8);
        using var fireworks = new FireworksPass(device, bindless, frameCount: frameRing.FrameCount, maxParticles: 64, maxEmitsPerFrame: 16);
        using var vfxPass = new VfxPrimitivePass(device, bindless, frameCount: frameRing.FrameCount, maxPrimitives: 64);

        var camPos = new Vector3(0f, 0f, 15f);
        var vp = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY) *
                 PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.1f, 200f);

        // Frame 0: spawn debris, then Clear() and call RecordDraw() without RecordStep() -> must not draw stale debris.
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
            var lightSrv = pbrPass.UpdateFrameLighting(slot.Index, new FrameLightingDataGpu
            {
                IrradianceSrv = uint.MaxValue,
                PmremSrv = uint.MaxValue,
                BrdfLutSrv = uint.MaxValue,
                ShadowDataSrv = uint.MaxValue,
                AoSrv = uint.MaxValue,
                ContactShadowSrv = uint.MaxValue,
                LightBufferSrv = uint.MaxValue,
                TileLightHeaderSrv = uint.MaxValue,
            });
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            var spawn = RigidDebrisSpawnGpu.CreateFromPreset(
                RigidDebrisKind.Concrete,
                Vector3.Zero,
                new Vector3(0.5f),
                Vector3.Zero,
                Vector3.Zero);
            debrisPass.RecordStep(cmd, slot.Index, [spawn], ReadOnlySpan<RigidDebrisObbColliderGpu>.Empty, 0.016f, 0.016f, RigidDebrisDemConfig.Disabled);
            debrisPass.Clear();

            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
            debrisPass.RecordDraw(cmd, camSrv, lightSrv, pbrPass, fadeDuration: float.NaN);

            // Huge velocity fireworks + hostile VFX primitive
            var hugeVelStar = FireworksParticleGpu.CreatePrimaryStar(Vector3.Zero, new Vector3(1e22f, 0f, 0f), Vector3.One, 1f, 1f);
            fireworks.RecordStep(cmd, slot.Index, [hugeVelStar], deltaTime: 5.0f, simTime: 0.016f, restoreToCommon: false);
            fireworks.RecordDraw(cmd, camSrv, pbrPass, simTime: 0.016f);

            var badVfx = new VfxPrimitiveInstanceGpu
            {
                Start = new Vector3(float.NaN, 0f, 0f),
                End = Vector3.UnitY,
                Color = Vector4.One,
                SecondaryColor = Vector4.One,
                RadiusStart = 1f,
                RadiusEnd = 1f,
                AlphaScale = 1f,
                Kind = 99u,
                BlendMode = 99u,
            };
            vfxPass.BeginFrame(slot.Index);
            vfxPass.Record(cmd, slot.Index, camSrv, pbrPass, [badVfx], enableSoftDepthFade: false);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);
    }

    private static string? FindFirstStringOfLength(byte[] msgPack, int targetLen)
    {
        for (var i = 0; i <= msgPack.Length - 5; i++)
        {
            if (msgPack[i] == 0xDB)
            {
                var len = BinaryPrimitives.ReadUInt32BigEndian(msgPack.AsSpan(i + 1, 4));
                if (len == (uint)targetLen && i + 5 + targetLen <= msgPack.Length)
                {
                    return Encoding.UTF8.GetString(msgPack, i + 5, targetLen);
                }
            }
        }
        return null;
    }

    private static void SpinWaitUntil(Func<bool> predicate, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.ElapsedMilliseconds >= timeoutMs)
            {
                throw new TimeoutException($"Condition not met within {timeoutMs} ms.");
            }
            Thread.Sleep(5);
        }
    }

    private static byte[] BuildMultiPageClod(int pageCount, bool compressPages, bool onlyFirstPinned)
    {
        var dummyClusterPayload = new byte[64];
        var clusters = new ClodCluster[pageCount];
        var ranges = new (uint FirstCluster, ushort Count, ushort Flags, uint MaxLod)[pageCount];
        var payloads = new byte[pageCount][];

        for (var p = 0; p < pageCount; p++)
        {
            var isPinned = !onlyFirstPinned || p == 0;
            clusters[p] = isPinned
                ? new ClodCluster(
                    Vector3.Zero, 1.5f, onlyFirstPinned ? 1f : 0f, float.PositiveInfinity, Vector3.Zero, 1.5f,
                    PageId: (ushort)p, PageDataOffset: 0, VertexCount: 3, TriangleCount: 1,
                    LodLevel: onlyFirstPinned ? (byte)1 : (byte)0, MaterialId: 0)
                : new ClodCluster(
                    Vector3.Zero, 1.5f, 0f, 1f, Vector3.Zero, 1.5f,
                    PageId: (ushort)p, PageDataOffset: 0, VertexCount: 3, TriangleCount: 1,
                    LodLevel: 0, MaterialId: 0);
            var flags = (ushort)((isPinned ? ClodAssetLoader.PageFlagPinnedRoot : 0) |
                                 (compressPages ? ClodAssetLoader.PageFlagCompressed : 0));
            ranges[p] = ((uint)p, 1, flags, isPinned && onlyFirstPinned ? 1u : 0u);
            payloads[p] = dummyClusterPayload;
        }

        var encodedPayloads = new byte[pageCount][];
        for (var i = 0; i < pageCount; i++)
        {
            if (compressPages)
            {
                using var ms = new MemoryStream();
                using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                {
                    zs.Write(payloads[i]);
                }
                encodedPayloads[i] = ms.ToArray();
            }
            else
            {
                encodedPayloads[i] = payloads[i];
            }
        }

        var pinnedCount = onlyFirstPinned ? 1u : (uint)pageCount;
        var pageTableOffset = ClodAssetLoader.HeaderBytes;
        var clusterTableOffset = pageTableOffset + pageCount * ClodAssetLoader.PageEntryBytes;
        var payloadStart = clusterTableOffset + clusters.Length * ClodAssetLoader.ClusterEntryBytes;
        var totalBytes = payloadStart;
        var pageFileOffsets = new ulong[pageCount];
        for (var i = 0; i < pageCount; i++)
        {
            pageFileOffsets[i] = (ulong)totalBytes;
            totalBytes += encodedPayloads[i].Length;
        }

        var buf = new byte[totalBytes];
        var s = buf.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0, 4), ClodAssetLoader.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(4, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(8, 4), compressPages ? ClodAssetLoader.FlagZlibPages : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(12, 4), (uint)clusters.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(16, 4), (uint)pageCount);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(20, 4), pinnedCount);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(24, 4), ClusterLodConstants.ClodPageBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(28, 2), ClusterLodConstants.MaxClusterVerts);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(30, 2), ClusterLodConstants.MaxClusterTris);
        WriteVec3(s.Slice(32, 12), new Vector3(-2f, -2f, -2f));
        WriteVec3(s.Slice(44, 12), new Vector3(2f, 2f, 2f));
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(56, 4), onlyFirstPinned ? 1u : (uint)pageCount);
        s[60] = onlyFirstPinned ? (byte)1 : (byte)0;
        s[61] = 16;
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(62, 2), 1);

        for (var i = 0; i < pageCount; i++)
        {
            var ps = s.Slice(pageTableOffset + i * ClodAssetLoader.PageEntryBytes, ClodAssetLoader.PageEntryBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(ps.Slice(0, 8), pageFileOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(ps.Slice(8, 4), (uint)encodedPayloads[i].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(ps.Slice(12, 4), (uint)payloads[i].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(ps.Slice(16, 4), ranges[i].FirstCluster);
            BinaryPrimitives.WriteUInt16LittleEndian(ps.Slice(20, 2), ranges[i].Count);
            BinaryPrimitives.WriteUInt16LittleEndian(ps.Slice(22, 2), ranges[i].Flags);
            BinaryPrimitives.WriteUInt32LittleEndian(ps.Slice(24, 4), ClodAssetLoader.ComputeCrc32(payloads[i]));
            BinaryPrimitives.WriteUInt32LittleEndian(ps.Slice(28, 4), ranges[i].MaxLod);
        }

        for (var i = 0; i < clusters.Length; i++)
        {
            ref readonly var c = ref clusters[i];
            var cs = s.Slice(clusterTableOffset + i * ClodAssetLoader.ClusterEntryBytes, ClodAssetLoader.ClusterEntryBytes);
            WriteVec3(cs.Slice(0, 12), c.SphereCenter);
            BinaryPrimitives.WriteSingleLittleEndian(cs.Slice(12, 4), c.SphereRadius);
            BinaryPrimitives.WriteSingleLittleEndian(cs.Slice(16, 4), c.Error);
            BinaryPrimitives.WriteSingleLittleEndian(cs.Slice(20, 4), c.ParentError);
            WriteVec3(cs.Slice(24, 12), c.ParentSphereCenter);
            BinaryPrimitives.WriteSingleLittleEndian(cs.Slice(36, 4), c.ParentSphereRadius);
            BinaryPrimitives.WriteUInt16LittleEndian(cs.Slice(40, 2), c.PageId);
            BinaryPrimitives.WriteUInt16LittleEndian(cs.Slice(42, 2), c.PageDataOffset);
            cs[44] = c.VertexCount;
            cs[45] = c.TriangleCount;
            cs[46] = c.LodLevel;
            cs[47] = c.MaterialId;
        }

        for (var i = 0; i < pageCount; i++)
        {
            encodedPayloads[i].CopyTo(s.Slice((int)pageFileOffsets[i]));
        }

        return buf;
    }

    private static void WriteVec3(Span<byte> dst, Vector3 v)
    {
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(0, 4), v.X);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(4, 4), v.Y);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(8, 4), v.Z);
    }

    private static void AssertNoDebugErrors(FensalirDevice device)
    {
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 debug/GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
    }
}
