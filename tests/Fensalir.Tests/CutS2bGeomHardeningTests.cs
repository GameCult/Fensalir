using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class CutS2bGeomHardeningTests
{
    [Fact]
    [Trait("Category", "Cpu")]
    public void ClodAssetLoader_RejectsOverflowBounds_AndTileBounds()
    {
        var overflowMin = new Vector3(-3e38f, -3e38f, -3e38f);
        var overflowMax = new Vector3(3e38f, 3e38f, 3e38f);

        // 1. Header BoundsMax - BoundsMin overflows float32 to +Inf
        var badHeaderBounds = BuildSingleClusterClod(
            version: 1,
            headerMin: overflowMin,
            headerMax: overflowMax,
            tileBounds: []);
        Assert.Throws<InvalidDataException>(() =>
            ClodAssetLoader.Open(new MemoryStream(badHeaderBounds, writable: false)));

        // 2. v3 TileBoundsMax - TileBoundsMin overflows float32 to +Inf while header bounds stay finite
        var finiteMin = new Vector3(-10f, -10f, -10f);
        var finiteMax = new Vector3(10f, 10f, 10f);
        var badTileBounds = BuildSingleClusterClod(
            version: 3,
            headerMin: finiteMin,
            headerMax: finiteMax,
            tileBounds: [new ClodTileBounds(overflowMin, overflowMax)]);
        Assert.Throws<InvalidDataException>(() =>
            ClodAssetLoader.Open(new MemoryStream(badTileBounds, writable: false)));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void ClodAssetLoader_RejectsCompressedBytesOverIntMaxValue()
    {
        var clodBytes = BuildSingleClusterClod(
            version: 1,
            headerMin: new Vector3(-2f, -2f, -2f),
            headerMax: new Vector3(2f, 2f, 2f),
            tileBounds: []);
        // Patch PageTable[0].CompressedBytes (HeaderBytes(64) + 8 = 72) to > int.MaxValue
        BinaryPrimitives.WriteUInt32LittleEndian(clodBytes.AsSpan(ClodAssetLoader.HeaderBytes + 8, 4), (uint)int.MaxValue + 1u);

        Assert.Throws<InvalidDataException>(() =>
            ClodAssetLoader.Open(new MemoryStream(clodBytes, writable: false)));

        var craftedPage = new ClodPageDesc(64ul, (uint)int.MaxValue + 1u, 64u, 0u, 1, ClodAssetLoader.PageFlagCompressed, 0u, 0u);
        Assert.Throws<InvalidDataException>(() =>
            ClodAssetLoader.ReadAndVerifyPage(ReadOnlySpan<byte>.Empty, in craftedPage, 0, "crafted.clod"));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void ClodAsset_RandomAccessRead_ConcurrentMultiThreadPageReads()
    {
        const int pageCount = 8;
        var clodBytes = BuildMultiPageClod(pageCount, compressPages: true, onlyFirstPinned: true);
        var tempPath = Path.Combine(Path.GetTempPath(), $"fensalir_s2b_{Guid.NewGuid():N}.clod");
        File.WriteAllBytes(tempPath, clodBytes);

        try
        {
            using var asset = ClodAssetLoader.Open(tempPath);
            Assert.Equal(pageCount, asset.PageCount);
            Assert.Equal(1, asset.PinnedPageCount);

            var expectedPinned = asset.GetPinnedPageBytes(0).ToArray();
            var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

            Parallel.For(0, 64, i =>
            {
                try
                {
                    var pageId = (ushort)(1 + (i % (pageCount - 1)));
                    var bytes = asset.ReadPage(pageId);
                    Assert.Equal(expectedPinned.Length, bytes.Length);
                    Assert.True(bytes.AsSpan().SequenceEqual(expectedPinned));
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                }
            });

            Assert.Empty(failures);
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
    public void ClusterPageStreamer_BoundedRetry_StopsAfterThreeAttempts_AndDisposeReturnsWithinBound()
    {
        var clodBytes = BuildMultiPageClod(pageCount: 2, compressPages: false, onlyFirstPinned: true);
        var tempPath = Path.Combine(Path.GetTempPath(), $"fensalir_s2b_io_{Guid.NewGuid():N}.clod");
        File.WriteAllBytes(tempPath, clodBytes);

        using var asset = ClodAssetLoader.Open(tempPath);
        File.Delete(tempPath); // Triggers FileNotFoundException (IOException) on non-pinned ReadPage(1)

        using (var streamer = new ClusterPageStreamer())
        {
            var req = new PageIoRequest(0, 1u, 1, asset);
            var completed = new List<CompletedPage>();

            for (var attempt = 1; attempt <= ClusterPageStreamer.MaxRetries; attempt++)
            {
                Assert.Equal(EnqueueResult.Enqueued, streamer.TryEnqueue(in req));
                SpinWaitUntil(() => streamer.PendingIoCount == 0, timeoutMs: 2000);
                Assert.Equal(0, streamer.PendingIoCount);
                Assert.Equal(attempt, streamer.FailedIoCount);
                streamer.DrainCompleted(completed);
                Assert.Empty(completed);
            }

            // 4th attempt must be rejected as permanentFailed after MaxRetries=3
            Assert.Equal(EnqueueResult.AlreadyQueuedOrFailed, streamer.TryEnqueue(in req));
            Assert.Equal(ClusterPageStreamer.MaxRetries, streamer.FailedIoCount);
        }

        // Verify Dispose() cancels and returns promptly even with a gated worker
        using var gate = new ManualResetEventSlim(false);
        var gatedStreamer = new ClusterPageStreamer(ClusterPageStreamer.DefaultIoChannelCapacity, gate);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        gatedStreamer.Dispose();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Dispose took {sw.Elapsed}");
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void PassValidation_RejectsOverflowAndDispatchCaps()
    {
        ClusterLodPass.ValidateOptions(new ClusterLodPassOptions
        {
            MaxClusters = ClusterLodPass.MaxDispatchableClusters,
        });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClusterLodPass.ValidateOptions(new ClusterLodPassOptions
            {
                MaxClusters = ClusterLodPass.MaxDispatchableClusters + 1u,
            }));

        RigidDebrisPass.ValidateConstructorArgs(
            1,
            RigidDebrisPass.MaxDispatchableCapacity,
            RigidDebrisPass.MaxDispatchableCapacity,
            1u);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RigidDebrisPass.ValidateConstructorArgs(1, RigidDebrisPass.MaxDispatchableCapacity + 1u, 64u, 1u));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RigidDebrisPass.ValidateConstructorArgs(1, 64u, RigidDebrisPass.MaxDispatchableCapacity + 1u, 1u));

        var maxValidVfx = (uint)(int.MaxValue / Unsafe.SizeOf<VfxPrimitiveInstanceGpu>());
        VfxPrimitivePass.ValidateConstructorArgs(1, maxValidVfx);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VfxPrimitivePass.ValidateConstructorArgs(1, maxValidVfx + 1u));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void Dxc_Compiles_CutS2bShaders_Sm66_ZeroWarnings()
    {
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
        var compiler = new DxcShaderCompiler();

        (string File, string Entry, string Profile)[] targets =
        [
            ("ClusterCull.cs.hlsl", "main", DxcShaderCompiler.DefaultComputeProfile),
            ("RigidDebrisStep.cs.hlsl", "SpawnDebris", DxcShaderCompiler.DefaultComputeProfile),
            ("RigidDebrisStep.cs.hlsl", "StepAndCompact", DxcShaderCompiler.DefaultComputeProfile),
            ("RigidDebris.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile),
            ("FireworksStep.cs.hlsl", "ClearParticles", DxcShaderCompiler.DefaultComputeProfile),
            ("FireworksStep.cs.hlsl", "EmitParticles", DxcShaderCompiler.DefaultComputeProfile),
            ("FireworksStep.cs.hlsl", "StepAndCompact", DxcShaderCompiler.DefaultComputeProfile),
            ("Fireworks.vs.hlsl", "main", DxcShaderCompiler.DefaultVertexProfile),
            ("Fireworks.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile),
        ];

        foreach (var (file, entry, profile) in targets)
        {
            var path = Path.Combine(shaderDir, file);
            var source = File.ReadAllText(path);
            var dxil = compiler.CompileSource(source, path, entry, profile, shaderDir);
            Assert.False(dxil.IsEmpty, $"{file}:{entry} ({profile}) produced empty DXIL");
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ClusterLodPass_UnregisterAsset_ReclaimsSlots_BumpsGeneration_AndResetAssetsReclaimsArenas()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var clusterPass = new ClusterLodPass(device, bindless, w, h, new ClusterLodPassOptions
        {
            FrameCount = frameRing.FrameCount,
            MaxClusters = 8,
            MaxPages = 8,
            MaxGroupWords = 8,
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 8L * ClusterLodConstants.ClodPageBytes },
        });

        using var asset1 = ClodAssetLoader.Open(new MemoryStream(BuildMultiPageClod(4, compressPages: false, onlyFirstPinned: false), writable: false));
        var h1 = clusterPass.RegisterAsset(asset1);
        clusterPass.QueueAllPages(h1);

        var camPos = new Vector3(0f, 0f, 4f);
        var vp = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY) *
                 PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.1f, 100f);
        var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

        RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM, [new ClusterInstanceDesc(h1, Matrix4x4.Identity)]);
        Assert.Equal(4, clusterPass.ResidentSlotCount);
        Assert.Equal(4, clusterPass.FreeSlotCount);

        clusterPass.UnregisterAsset(h1);
        Assert.Throws<InvalidOperationException>(() => clusterPass.QueuePageUpload(h1, 0));

        // Pump FrameCount frames so quarantined slots finish GPU fence and return to free list
        for (var i = 0; i < frameRing.FrameCount; i++)
        {
            RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM, ReadOnlySpan<ClusterInstanceDesc>.Empty);
        }

        Assert.Equal(0, clusterPass.ResidentSlotCount);
        Assert.Equal(clusterPass.PoolSlotCount, clusterPass.FreeSlotCount);

        // Reuse freed asset slot with bumped generation; old handle remains stale
        var h2 = clusterPass.RegisterAsset(asset1);
        Assert.Equal(h1.Index, h2.Index);
        Assert.NotEqual(h1.Generation, h2.Generation);
        Assert.Throws<InvalidOperationException>(() => clusterPass.QueuePageUpload(h1, 0));

        // ResetAssets reclaims linear arenas so full-capacity asset can register again
        clusterPass.ResetAssets();
        Assert.Throws<InvalidOperationException>(() => clusterPass.QueuePageUpload(h2, 0));

        using var fullAsset = ClodAssetLoader.Open(new MemoryStream(BuildMultiPageClod(8, compressPages: false, onlyFirstPinned: false), writable: false));
        var h3 = clusterPass.RegisterAsset(fullAsset);
        clusterPass.QueueAllPages(h3);
        RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM, [new ClusterInstanceDesc(h3, Matrix4x4.Identity)]);
        Assert.Equal(8, clusterPass.ResidentSlotCount);

        device.WaitForIdle();
        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ClusterLodPass_MaxCandidatesOverflow_DoesNotDropForegroundUnoccludedClusters()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var clusterPass = new ClusterLodPass(device, bindless, w, h, new ClusterLodPassOptions
        {
            FrameCount = frameRing.FrameCount,
            MaxCandidates = 2,
            MaxVisibleClusters = 64,
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 1024L * 1024L },
        });

        using var quadClod = ClodAssetLoader.Open(new MemoryStream(BuildSingleQuadClod(), writable: false));
        var blockerMats = new PbrMaterialGpu[] { MakeEmissiveMaterial(new Vector3(0.2f, 0f, 0f), new Vector3(2f, 0f, 0f)) };
        var targetMats = new PbrMaterialGpu[] { MakeEmissiveMaterial(new Vector3(0.2f, 0.2f, 0f), new Vector3(2f, 2f, 0f)) };
        var fgMats = new PbrMaterialGpu[] { MakeEmissiveMaterial(new Vector3(0f, 0.2f, 0f), new Vector3(0f, 3f, 0f)) };

        using var blockerMatBuf = CreateStructuredBuffer(device.Device, blockerMats, "S2b.BlockerMat");
        using var targetMatBuf = CreateStructuredBuffer(device.Device, targetMats, "S2b.TargetMat");
        using var fgMatBuf = CreateStructuredBuffer(device.Device, fgMats, "S2b.FgMat");
        var blockerMatSrv = bindless.AllocateSrv(blockerMatBuf, StructuredSrvDesc(1, (uint)Unsafe.SizeOf<PbrMaterialGpu>()));
        var targetMatSrv = bindless.AllocateSrv(targetMatBuf, StructuredSrvDesc(1, (uint)Unsafe.SizeOf<PbrMaterialGpu>()));
        var fgMatSrv = bindless.AllocateSrv(fgMatBuf, StructuredSrvDesc(1, (uint)Unsafe.SizeOf<PbrMaterialGpu>()));

        try
        {
            var blockerHandle = clusterPass.RegisterAsset(quadClod, blockerMatSrv);
            var targetHandle = clusterPass.RegisterAsset(quadClod, targetMatSrv);
            var fgHandle = clusterPass.RegisterAsset(quadClod, fgMatSrv);
            clusterPass.QueueAllPages(blockerHandle);
            clusterPass.QueueAllPages(targetHandle);
            clusterPass.QueueAllPages(fgHandle);

            var camPos = new Vector3(0f, 0f, 6f);
            var vp = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY) *
                     PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.1f, 100f);
            var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

            var blockerXform = Matrix4x4.CreateScale(2.5f) * Matrix4x4.CreateTranslation(0f, 0f, 1.5f);
            var targetXform = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(0f, 0f, -2.0f);
            var fgXform = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(0f, 0f, 3.5f);

            // Frame 0: Blocker builds prevHiZ
            RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM,
                [new ClusterInstanceDesc(blockerHandle, blockerXform)]);

            var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
            using var hdrRb = CreateReadback(device.Device, hdrBytes);
            using var p1Rb = CreateReadback(device.Device, 4);
            using var candRb = CreateReadback(device.Device, 4);

            // Frame 1: 1 blocker + 1 unoccluded foreground + 5 occluded background targets (overflows MaxCandidates=2)
            ClusterInstanceDesc[] frame1Instances =
            [
                new ClusterInstanceDesc(blockerHandle, blockerXform),
                new ClusterInstanceDesc(fgHandle, fgXform),
                new ClusterInstanceDesc(targetHandle, targetXform),
                new ClusterInstanceDesc(targetHandle, targetXform),
                new ClusterInstanceDesc(targetHandle, targetXform),
                new ClusterInstanceDesc(targetHandle, targetXform),
                new ClusterInstanceDesc(targetHandle, targetXform),
            ];

            RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM, frame1Instances, cmd =>
            {
                CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);
                CopyCounter(cmd, clusterPass.Phase1CounterBuffer, p1Rb);
                CopyCounter(cmd, clusterPass.CandidateCounterBuffer, candRb);
            });

            // Pump FrameCount frames so CandidateCounter readback updates CandidateOverflowCount
            for (var i = 0; i < frameRing.FrameCount; i++)
            {
                RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM,
                    [new ClusterInstanceDesc(blockerHandle, blockerXform)]);
            }

            device.WaitForIdle();
            AssertNoDebugErrors(device);

            Assert.Equal(5u, ReadUInt(candRb));
            Assert.Equal(2u, ReadUInt(p1Rb)); // Only blocker + foreground; overflowed candidates did NOT flood Phase1VisibleList
            Assert.True(clusterPass.CandidateOverflowCount >= 3);

            var hdrPx = ReadRgba16F(hdrRb, hdrFp, (int)w, (int)h);
            var centerIdx = ((int)(h / 2) * (int)w + (int)(w / 2)) * 4;
            Assert.True(hdrPx[centerIdx + 1] > 2.0f && hdrPx[centerIdx + 0] < 0.2f,
                $"Expected unoccluded green foreground at center, got ({hdrPx[centerIdx + 0]:F2}, {hdrPx[centerIdx + 1]:F2})");
        }
        finally
        {
            bindless.Free(blockerMatSrv);
            bindless.Free(targetMatSrv);
            bindless.Free(fgMatSrv);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void FireworksPass_NanParticleSanitized_AndHighWaterMarkShrinksToZeroAfterExpiry()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var fireworks = new FireworksPass(device, bindless, frameCount: frameRing.FrameCount, maxParticles: 256, maxEmitsPerFrame: 64);

        var camPos = new Vector3(0f, 0f, 20f);
        var vp = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY) *
                 PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.1f, 500f);

        var nanParticle = new FireworksParticleGpu
        {
            Position = new Vector3(float.NaN, float.PositiveInfinity, float.NegativeInfinity),
            Age = 0f,
            Velocity = new Vector3(float.NaN, 5f, float.PositiveInfinity),
            MaxLife = 0.05f,
            Color = new Vector3(float.NaN, 1f, float.PositiveInfinity),
            InitTemp = 1f,
            BaseSizeM = 1f,
            Drag = 1f,
            Subtype = 0u,
            PackedSeeds = 0u,
        };
        var validParticle = FireworksParticleGpu.CreatePrimaryStar(
            Vector3.Zero,
            Vector3.UnitY * 2f,
            color: new Vector3(1f, 0.5f, 0.2f),
            baseSizeM: 1.0f,
            maxLifeSec: 0.05f);

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);

        // Frame 0: emit NaN + valid particle, step, and draw into HDR target
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            fireworks.RecordStep(cmd, slot.Index, [nanParticle, validParticle], deltaTime: 0.02f, simTime: 0.02f,
                windXZ: new Vector2(float.NaN, float.PositiveInfinity), restoreToCommon: false);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
            fireworks.RecordDraw(cmd, camSrv, pbrPass, simTime: 0.02f);
            CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        Assert.Equal(2u, fireworks.HighWaterMark);

        // Pump enough frames past expiry so fenced-idle GPU readback observes aliveCount == 0
        for (var f = 1; f <= frameRing.FrameCount + 1; f++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fireworks.RecordStep(cmd, slot.Index, ReadOnlySpan<FireworksParticleGpu>.Empty, deltaTime: 0.05f, simTime: (f + 1) * 0.05f);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        Assert.Equal(0u, fireworks.HighWaterMark);
        Assert.Equal(0u, fireworks.WriteCursor);

        var px = ReadRgba16F(hdrRb, hdrFp, (int)w, (int)h);
        for (var i = 0; i < px.Length; i++)
        {
            Assert.True(float.IsFinite(px[i]), $"Non-finite HDR component at index {i}: {px[i]}");
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ClusterLodPass_FlushPendingPages_RespectsPendingReclaimCap_AndIncrementsFailureWhenAllPinned()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);

        var camPos = new Vector3(0f, 0f, 4f);
        var vp = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY) *
                 PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.1f, 100f);
        var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

        // Part A: PendingReclaimSlotCount cap prevents draining innocent dynamic pages across quarantine frames
        using (var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount))
        using (var clusterPass = new ClusterLodPass(device, bindless, w, h, new ClusterLodPassOptions
        {
            FrameCount = frameRing.FrameCount,
            MaxClusters = 8,
            MaxPages = 8,
            MaxGroupWords = 8,
            EvictionGraceFrames = 0,
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 3L * ClusterLodConstants.ClodPageBytes },
        }))
        using (var asset = ClodAssetLoader.Open(new MemoryStream(BuildMultiPageClod(4, compressPages: false, onlyFirstPinned: false), writable: false)))
        {
            var handle = clusterPass.RegisterAsset(asset);
            clusterPass.QueuePageUpload(handle, 0, pinned: false);
            clusterPass.QueuePageUpload(handle, 1, pinned: false);
            clusterPass.QueuePageUpload(handle, 2, pinned: false);

            RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM, [new ClusterInstanceDesc(handle, Matrix4x4.Identity)]);
            Assert.Equal(3, clusterPass.ResidentSlotCount);
            Assert.Equal(0, clusterPass.FreeSlotCount);
            Assert.Equal(0, clusterPass.EvictionCount);

            // Queue 4th page (1 pending need -> pendingCap = 1): evicts 1 dynamic page into quarantine
            clusterPass.QueuePageUpload(handle, 3, pinned: true);
            RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM, [new ClusterInstanceDesc(handle, Matrix4x4.Identity)]);
            Assert.Equal(1, clusterPass.EvictionCount);
            Assert.Equal(1, clusterPass.PendingReclaimSlotCount);

            // Next frame while quarantine is still in flight: must NOT evict another dynamic page
            RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM, [new ClusterInstanceDesc(handle, Matrix4x4.Identity)]);
            Assert.Equal(1, clusterPass.EvictionCount);
            Assert.Equal(1, clusterPass.PendingReclaimSlotCount);

            // Pump remaining frames until quarantined slot reclaims and page 3 stages cleanly
            for (var i = 0; i < frameRing.FrameCount - 1; i++)
            {
                RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM, [new ClusterInstanceDesc(handle, Matrix4x4.Identity)]);
            }

            Assert.Equal(1, clusterPass.EvictionCount);
            Assert.Equal(0, clusterPass.PendingReclaimSlotCount);
            Assert.Equal(3, clusterPass.ResidentSlotCount);
            Assert.Equal(0, clusterPass.FailedPageReadCount);
        }

        // Part B: 100%-pinned pool drop increments FailedPageReadCount instead of silent drop
        using (var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount))
        using (var clusterPass = new ClusterLodPass(device, bindless, w, h, new ClusterLodPassOptions
        {
            FrameCount = frameRing.FrameCount,
            MaxClusters = 8,
            MaxPages = 8,
            MaxGroupWords = 8,
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 2L * ClusterLodConstants.ClodPageBytes },
        }))
        using (var asset = ClodAssetLoader.Open(new MemoryStream(BuildMultiPageClod(3, compressPages: false, onlyFirstPinned: false), writable: false)))
        {
            var handle = clusterPass.RegisterAsset(asset);
            clusterPass.QueuePageUpload(handle, 0, pinned: true);
            clusterPass.QueuePageUpload(handle, 1, pinned: true);
            RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM, [new ClusterInstanceDesc(handle, Matrix4x4.Identity)]);
            Assert.Equal(2, clusterPass.PinnedSlotCount);
            Assert.Equal(0, clusterPass.FreeSlotCount);

            clusterPass.QueuePageUpload(handle, 2, pinned: true);
            RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM, [new ClusterInstanceDesc(handle, Matrix4x4.Identity)]);
            Assert.Equal(1, clusterPass.FailedPageReadCount);

            // Dropped cleanly; subsequent frame does not re-increment or spin
            RenderClusterFrame(device, frameRing, pbrPass, clusterPass, vp, camPos, w, h, pxPerM, [new ClusterInstanceDesc(handle, Matrix4x4.Identity)]);
            Assert.Equal(1, clusterPass.FailedPageReadCount);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void FireworksPass_EmitGenerationRace_DoesNotResetHighWaterMarkAfterNewEmit()
    {
        const uint w = 64;
        const uint h = 64;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var fireworks = new FireworksPass(device, bindless, frameCount: frameRing.FrameCount, maxParticles: 256, maxEmitsPerFrame: 64);

        var shortParticle = FireworksParticleGpu.CreatePrimaryStar(Vector3.Zero, Vector3.UnitY, maxLifeSec: 0.05f);
        var longBatch = new FireworksParticleGpu[4];
        for (var i = 0; i < longBatch.Length; i++)
        {
            longBatch[i] = FireworksParticleGpu.CreatePrimaryStar(Vector3.Zero, Vector3.UnitY * 5f, maxLifeSec: 2.0f);
        }

        // Frame 0 (slot 0): emit 1 short-lived particle (emitGeneration = 1)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fireworks.RecordStep(cmd, slot.Index, [shortParticle], deltaTime: 0.02f, simTime: 0.02f);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Frame 1 (slot 1): step past short-lived expiry -> aliveCount == 0 readback queued with emitGeneration = 1
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fireworks.RecordStep(cmd, slot.Index, ReadOnlySpan<FireworksParticleGpu>.Empty, deltaTime: 0.05f, simTime: 0.07f);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Frame 2 (slot 2): emit 4 long-lived particles before slot 1's 0-alive readback retires (emitGeneration = 2)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fireworks.RecordStep(cmd, slot.Index, longBatch, deltaTime: 0.02f, simTime: 0.09f);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }
        Assert.Equal(5u, fireworks.HighWaterMark);
        Assert.Equal(5u, fireworks.WriteCursor);

        // Pump until slot 1 returns (frameRing.FrameCount frames from Frame 1) -> stale aliveCount==0 must NOT reset HighWaterMark
        for (var i = 0; i < frameRing.FrameCount; i++)
        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
            fireworks.RecordStep(cmd, slot.Index, ReadOnlySpan<FireworksParticleGpu>.Empty, deltaTime: 0.02f, simTime: 0.11f + i * 0.02f);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        Assert.Equal(5u, fireworks.HighWaterMark);
        Assert.Equal(5u, fireworks.WriteCursor);
    }

    private static void SpinWaitUntil(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                break;
            }
            Thread.Sleep(5);
        }
    }

    private static void RenderClusterFrame(
        FensalirDevice device,
        FrameRing frameRing,
        PbrMeshPass pbrPass,
        ClusterLodPass clusterPass,
        Matrix4x4 vp,
        Vector3 camPos,
        uint w,
        uint h,
        float pxPerM,
        ReadOnlySpan<ClusterInstanceDesc> instances,
        Action<ID3D12GraphicsCommandList>? afterRecord = null)
    {
        var slot = frameRing.BeginFrame();
        clusterPass.BeginFrame(slot.Index);
        pbrPass.UpdateFrameCamera(slot.Index, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
        pbrPass.UpdateFrameLighting(slot.Index, new FrameLightingDataGpu
        {
            IrradianceSrv = uint.MaxValue,
            PmremSrv = uint.MaxValue,
            BrdfLutSrv = uint.MaxValue,
            ShadowDataSrv = uint.MaxValue,
            AoSrv = uint.MaxValue,
            ContactShadowSrv = uint.MaxValue,
            LightBufferSrv = uint.MaxValue,
            TileLightHeaderSrv = uint.MaxValue,
            TileLightIndicesSrv = uint.MaxValue,
            SkyVisSrv = uint.MaxValue,
            HeightOccSrv = uint.MaxValue,
            ViewportWidth = w,
            ViewportHeight = h,
            IblTint = Vector3.One,
        });

        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
        clusterPass.RecordFrame(
            cmd,
            slot.Index,
            pbrPass,
            new ClusterFrameParams(camPos, 0.1f, pxPerM, MaxScreenErrorPx: 1f),
            instances,
            new Vector4(0f, 0f, 0f, 1f),
            clearTargets: true);
        afterRecord?.Invoke(cmd);
        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
    }

    private static byte[] BuildSingleClusterClod(
        uint version,
        Vector3 headerMin,
        Vector3 headerMax,
        ClodTileBounds[] tileBounds)
    {
        var finiteMin = new Vector3(-1f, -1f, -1f);
        var finiteMax = new Vector3(1f, 1f, 1f);
        var stride = version == 3 ? 24 : 16;
        var payload = BuildClusterPagePayload([new(-1f, -1f, 0f), new(1f, -1f, 0f), new(0f, 1f, 0f)], [0, 1, 2], Vector3.UnitZ, finiteMin, finiteMax, stride);
        var cluster = new ClodCluster(Vector3.Zero, 1.5f, 0f, float.PositiveInfinity, Vector3.Zero, 1.5f, 0, 0, 3, 1, 0, 0);
        return SerializeClod(
            version,
            compressPages: false,
            sourceWindingCcw: true,
            headerMin,
            headerMax,
            rootClusterCount: 1u,
            maxLodLevel: 0,
            materialCount: version == 3 ? (ushort)Math.Max(1, tileBounds.Length) : (ushort)1,
            tileBounds,
            [cluster],
            [(0u, (ushort)1, ClodAssetLoader.PageFlagPinnedRoot, 0u)],
            [payload]);
    }

    private static byte[] BuildSingleQuadClod()
    {
        var bMin = new Vector3(-1f, -1f, -1f);
        var bMax = new Vector3(1f, 1f, 1f);
        var payload = BuildClusterPagePayload(
            [new(-1f, -1f, 0f), new(1f, -1f, 0f), new(1f, 1f, 0f), new(-1f, 1f, 0f)],
            [0, 1, 2, 0, 2, 3],
            Vector3.UnitZ,
            bMin,
            bMax,
            16);
        var cluster = new ClodCluster(Vector3.Zero, 1.5f, 0f, float.PositiveInfinity, Vector3.Zero, 1.5f, 0, 0, 4, 2, 0, 0);
        return SerializeClod(
            version: 1,
            compressPages: false,
            sourceWindingCcw: true,
            bMin,
            bMax,
            rootClusterCount: 1u,
            maxLodLevel: 0,
            materialCount: 1,
            tileBounds: [],
            [cluster],
            [(0u, (ushort)1, ClodAssetLoader.PageFlagPinnedRoot, 0u)],
            [payload]);
    }

    private static byte[] BuildMultiPageClod(int pageCount, bool compressPages, bool onlyFirstPinned)
    {
        var bMin = new Vector3(-1f, -1f, -1f);
        var bMax = new Vector3(1f, 1f, 1f);
        var payload = BuildClusterPagePayload(
            [new(-1f, -1f, 0f), new(1f, -1f, 0f), new(0f, 1f, 0f)],
            [0, 1, 2], Vector3.UnitZ, bMin, bMax, 16);

        var clusters = new ClodCluster[pageCount];
        var ranges = new (uint, ushort, ushort, uint)[pageCount];
        var payloads = new byte[pageCount][];
        var compFlag = compressPages ? ClodAssetLoader.PageFlagCompressed : (ushort)0;

        for (var p = 0; p < pageCount; p++)
        {
            var isPinned = !onlyFirstPinned || p == 0;
            clusters[p] = isPinned
                ? new ClodCluster(Vector3.Zero, 1.5f, onlyFirstPinned ? 1f : 0f, float.PositiveInfinity, Vector3.Zero, 1.5f, (ushort)p, 0, 3, 1, onlyFirstPinned ? (byte)1 : (byte)0, 0)
                : new ClodCluster(Vector3.Zero, 1.5f, 0f, 1f, Vector3.Zero, 1.5f, (ushort)p, 0, 3, 1, 0, 0);
            var flags = (ushort)((isPinned ? ClodAssetLoader.PageFlagPinnedRoot : 0) | compFlag);
            ranges[p] = ((uint)p, (ushort)1, flags, isPinned && onlyFirstPinned ? 1u : 0u);
            payloads[p] = payload;
        }

        return SerializeClod(
            version: 1,
            compressPages,
            sourceWindingCcw: true,
            bMin, bMax,
            rootClusterCount: onlyFirstPinned ? 1u : (uint)pageCount,
            maxLodLevel: onlyFirstPinned ? (byte)1 : (byte)0,
            materialCount: 1,
            tileBounds: [],
            clusters,
            ranges,
            payloads);
    }

    private static byte[] BuildClusterPagePayload(
        Vector3[] verts,
        byte[] indices,
        Vector3 normal,
        Vector3 bMin,
        Vector3 bMax,
        int stride)
    {
        var payload = new byte[verts.Length * stride + indices.Length];
        var span = payload.AsSpan();
        var bSpan = Vector3.Max(bMax - bMin, new Vector3(1e-5f));

        var n = Vector3.Normalize(normal);
        var l1 = MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z);
        var ox = n.X / l1;
        var oy = n.Y / l1;
        if (n.Z < 0f)
        {
            var oldOx = ox;
            ox = (1f - MathF.Abs(oy)) * (oldOx >= 0f ? 1f : -1f);
            oy = (1f - MathF.Abs(oldOx)) * (oy >= 0f ? 1f : -1f);
        }
        var qOctX = unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(ox * 127f), -127, 127));
        var qOctY = unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(oy * 127f), -127, 127));

        for (var i = 0; i < verts.Length; i++)
        {
            var v = span.Slice(i * stride, stride);
            var qx = (ushort)Math.Clamp((int)MathF.Round(((verts[i].X - bMin.X) / bSpan.X) * 65535f), 0, 65535);
            var qy = (ushort)Math.Clamp((int)MathF.Round(((verts[i].Y - bMin.Y) / bSpan.Y) * 65535f), 0, 65535);
            var qz = (ushort)Math.Clamp((int)MathF.Round(((verts[i].Z - bMin.Z) / bSpan.Z) * 65535f), 0, 65535);

            BinaryPrimitives.WriteUInt16LittleEndian(v.Slice(0, 2), qx);
            BinaryPrimitives.WriteUInt16LittleEndian(v.Slice(2, 2), qy);
            BinaryPrimitives.WriteUInt16LittleEndian(v.Slice(4, 2), qz);
            v[6] = qOctX;
            v[7] = qOctY;
            BinaryPrimitives.WriteUInt16LittleEndian(v.Slice(8, 2), BitConverter.HalfToUInt16Bits((Half)0.5f));
            BinaryPrimitives.WriteUInt16LittleEndian(v.Slice(10, 2), BitConverter.HalfToUInt16Bits((Half)0.5f));
            v[12] = 1;
            v[13] = 2;
            v[14] = 3;
            v[15] = 4;

            if (stride == 24)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(v.Slice(16, 4), 0x12345678u);
                BinaryPrimitives.WriteUInt16LittleEndian(v.Slice(20, 2), 0x7C00);
                BinaryPrimitives.WriteUInt16LittleEndian(v.Slice(22, 2), 0);
            }
        }

        indices.CopyTo(span.Slice(verts.Length * stride, indices.Length));
        return payload;
    }

    private static byte[] SerializeClod(
        uint version,
        bool compressPages,
        bool sourceWindingCcw,
        Vector3 bMin,
        Vector3 bMax,
        uint rootClusterCount,
        byte maxLodLevel,
        ushort materialCount,
        ClodTileBounds[] tileBounds,
        ClodCluster[] clusters,
        (uint FirstCluster, ushort Count, ushort Flags, uint MaxLod)[] pageClusterRanges,
        byte[][] pagePayloads)
    {
        var pageCount = (uint)pagePayloads.Length;
        var pinnedCount = 0u;
        for (var i = 0; i < pageClusterRanges.Length; i++)
        {
            if ((pageClusterRanges[i].Flags & ClodAssetLoader.PageFlagPinnedRoot) != 0)
            {
                pinnedCount++;
            }
        }

        var flags = (compressPages ? ClodAssetLoader.FlagZlibPages : 0u) |
                    (sourceWindingCcw ? ClodAssetLoader.FlagSourceWindingCcw : 0u);

        var encodedPayloads = new byte[pageCount][];
        for (var i = 0; i < pageCount; i++)
        {
            if (compressPages)
            {
                using var ms = new MemoryStream();
                using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                {
                    zs.Write(pagePayloads[i]);
                }
                encodedPayloads[i] = ms.ToArray();
            }
            else
            {
                encodedPayloads[i] = pagePayloads[i];
            }
        }

        var pageTableOffset = ClodAssetLoader.HeaderBytes;
        var clusterTableOffset = pageTableOffset + (int)pageCount * ClodAssetLoader.PageEntryBytes;
        var tileTableOffset = clusterTableOffset + clusters.Length * ClodAssetLoader.ClusterEntryBytes;
        var payloadStart = tileTableOffset + (version == 3 ? tileBounds.Length * ClodAssetLoader.TileBoundsEntryBytes : 0);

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
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(4, 4), version);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(8, 4), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(12, 4), (uint)clusters.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(16, 4), pageCount);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(20, 4), pinnedCount);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(24, 4), ClusterLodConstants.ClodPageBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(28, 2), ClusterLodConstants.MaxClusterVerts);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(30, 2), ClusterLodConstants.MaxClusterTris);
        WriteVec3(s.Slice(32, 12), bMin);
        WriteVec3(s.Slice(44, 12), bMax);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(56, 4), rootClusterCount);
        s[60] = maxLodLevel;
        s[61] = version == 1 ? (byte)0 : (byte)(version == 3 ? 24 : 16);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(62, 2), materialCount);

        for (var i = 0; i < pageCount; i++)
        {
            var ps = s.Slice(pageTableOffset + i * ClodAssetLoader.PageEntryBytes, ClodAssetLoader.PageEntryBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(ps.Slice(0, 8), pageFileOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(ps.Slice(8, 4), (uint)encodedPayloads[i].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(ps.Slice(12, 4), (uint)pagePayloads[i].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(ps.Slice(16, 4), pageClusterRanges[i].FirstCluster);
            BinaryPrimitives.WriteUInt16LittleEndian(ps.Slice(20, 2), pageClusterRanges[i].Count);
            BinaryPrimitives.WriteUInt16LittleEndian(ps.Slice(22, 2), pageClusterRanges[i].Flags);
            BinaryPrimitives.WriteUInt32LittleEndian(ps.Slice(24, 4), ClodAssetLoader.ComputeCrc32(pagePayloads[i]));
            BinaryPrimitives.WriteUInt32LittleEndian(ps.Slice(28, 4), pageClusterRanges[i].MaxLod);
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

        if (version == 3)
        {
            for (var i = 0; i < tileBounds.Length; i++)
            {
                var ts = s.Slice(tileTableOffset + i * ClodAssetLoader.TileBoundsEntryBytes, ClodAssetLoader.TileBoundsEntryBytes);
                WriteVec3(ts.Slice(0, 12), tileBounds[i].BoundsMin);
                WriteVec3(ts.Slice(16, 12), tileBounds[i].BoundsMax);
            }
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

    private static PbrMaterialGpu MakeEmissiveMaterial(Vector3 baseColor, Vector3 emissive) => new()
    {
        BaseColorFactor = new Vector4(baseColor, 1.0f),
        EmissiveFactorAndMetallic = new Vector4(emissive, 0.0f),
        RoughnessFactor = 0.6f,
        NormalScale = 1.0f,
        BaseColorSrv = uint.MaxValue,
        MetallicRoughnessSrv = uint.MaxValue,
        NormalSrv = uint.MaxValue,
        EmissiveSrv = uint.MaxValue,
    };

    private static ID3D12Resource CreateStructuredBuffer<T>(ID3D12Device device, ReadOnlySpan<T> data, string name)
        where T : unmanaged
    {
        var byteCount = Unsafe.SizeOf<T>() * data.Length;
        var buf = device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer((ulong)byteCount), ResourceStates.GenericRead);
        buf.Name = name;
        var mapped = buf.Map<byte>(0, byteCount);
        try
        {
            MemoryMarshal.AsBytes(data).CopyTo(mapped);
        }
        finally
        {
            buf.Unmap(0, null);
        }
        return buf;
    }

    private static ShaderResourceViewDescription StructuredSrvDesc(uint numElements, uint stride) => new()
    {
        Format = Format.Unknown,
        ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
        Shader4ComponentMapping = ShaderComponentMapping.Default,
        Buffer = new BufferShaderResourceView
        {
            FirstElement = 0,
            NumElements = numElements,
            StructureByteStride = stride,
        },
    };

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes) =>
        device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static void CopyCounter(ID3D12GraphicsCommandList cmd, D3D12TrackedResource src, ID3D12Resource dst)
    {
        var prev = src.State;
        src.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyBufferRegion(dst, 0ul, src.Resource, 0ul, 4ul);
        src.Transition(cmd, prev == ResourceStates.CopySource ? ResourceStates.Common : prev);
    }

    private static uint ReadUInt(ID3D12Resource rb)
    {
        var span = rb.Map<uint>(0, 1);
        try
        {
            return span[0];
        }
        finally
        {
            rb.Unmap(0, null);
        }
    }

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bpp = format switch
        {
            Format.R16G16B16A16_Float => 8u,
            Format.R8G8B8A8_UNorm => 4u,
            Format.R32_Float => 4u,
            _ => throw new NotSupportedException($"Unsupported format {format}"),
        };
        var rowPitch = ((width * bpp) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
    }

    private static void CopyTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource src,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint fp)
    {
        var prevState = src.State;
        src.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, fp),
            0, 0, 0,
            new TextureCopyLocation(src.Resource, 0),
            null);
        src.Transition(cmd, prevState == ResourceStates.CopySource ? ResourceStates.Common : prevState);
    }

    private static float[] ReadRgba16F(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height)
    {
        var result = new float[width * height * 4];
        var pitch = (int)fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, pitch * height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice(y * pitch, width * 8));
                var dstOffset = y * width * 4;
                for (var x = 0; x < width * 4; x++)
                {
                    result[dstOffset + x] = (float)row[x];
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static void AssertNoDebugErrors(FensalirDevice device)
    {
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 debug/GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
    }
}
