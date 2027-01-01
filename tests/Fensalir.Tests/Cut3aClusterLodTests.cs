using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut3aClusterLodTests
{
    private static string? TryFindSionClod(string fileName)
    {
        var envDir = Environment.GetEnvironmentVariable("RTD_SION_ASSETS_DIR");
        string?[] candidateDirs =
        [
            envDir,
            @"F:\aeth-wt\rtd-fensalir-cut2b\assets\maps\sion",
            @"F:\aeth-wt\rtd-fensalir-cut2a\assets\maps\sion",
            @"F:\Projects\RustToDust\assets\maps\sion",
        ];

        foreach (var dir in candidateDirs)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }
            var candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void GpuStructLayouts_MatchExactByteSizes()
    {
        Assert.Equal(64, Unsafe.SizeOf<GpuClodCluster>());
        Assert.Equal(64, Marshal.SizeOf<GpuClodCluster>());

        Assert.Equal(256, Unsafe.SizeOf<ClusterInstanceGpu>());
        Assert.Equal(256, Marshal.SizeOf<ClusterInstanceGpu>());

        Assert.Equal(32, Unsafe.SizeOf<ClodTileBoundsGpu>());
        Assert.Equal(32, Marshal.SizeOf<ClodTileBoundsGpu>());

        Assert.Equal(32, Unsafe.SizeOf<VisibleClusterRecordGpu>());
        Assert.Equal(32, Marshal.SizeOf<VisibleClusterRecordGpu>());

        Assert.Equal(8, Unsafe.SizeOf<CandidateClusterRefGpu>());
        Assert.Equal(8, Marshal.SizeOf<CandidateClusterRefGpu>());

        Assert.Equal(64, Unsafe.SizeOf<ClusterCullFrameParamsGpu>());
        Assert.Equal(64, Marshal.SizeOf<ClusterCullFrameParamsGpu>());

        Assert.Equal(16, Unsafe.SizeOf<ClusterDrawArgsGpu>());
        Assert.Equal(16, Marshal.SizeOf<ClusterDrawArgsGpu>());

        Assert.Equal(12, Unsafe.SizeOf<ClusterDispatchArgsGpu>());
        Assert.Equal(12, Marshal.SizeOf<ClusterDispatchArgsGpu>());
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void ClodAssetLoader_V1AndV3RoundTrip_DagGroups_PrefixResident_AndAncestorExpansion()
    {
        // Build a synthetic 2-LOD v1 asset (Version 1 writes VertexStride = 0 on disk -> normalized to 16).
        var v1Bytes = BuildSyntheticTwoLodClod(version: 1, compressPages: true, sourceWindingCcw: true);
        using var v1Stream = new MemoryStream(v1Bytes, writable: false);
        var v1Asset = ClodAssetLoader.Open(v1Stream, "synthetic_v1.clod");

        Assert.Equal(1u, v1Asset.Header.Version);
        Assert.Equal((byte)16, v1Asset.Header.VertexStride);
        Assert.True(v1Asset.Header.SourceWindingCcw);
        Assert.Equal(2, v1Asset.PageCount);
        Assert.Equal(1, v1Asset.PinnedPageCount);
        Assert.Equal(2, v1Asset.ClusterCount);
        Assert.Equal(1, v1Asset.DagGroupCount);
        Assert.Equal(ClodAssetLoader.InvalidGroupIndex, v1Asset.ClusterParentGroupIndices[0]);
        Assert.Equal(0u, v1Asset.ClusterOwnGroupIndices[0]);
        Assert.Equal(0u, v1Asset.ClusterParentGroupIndices[1]);
        Assert.Equal(ClodAssetLoader.InvalidGroupIndex, v1Asset.ClusterOwnGroupIndices[1]);

        var rootVerts = new ClodDecodedVertex16[3];
        var rootTris = new byte[3];
        v1Asset.DecodeCluster16(v1Asset.GetPinnedPageBytes(0), in v1Asset.GetCluster(0), rootVerts, rootTris);
        Assert.Equal(new byte[] { 0, 1, 2 }, rootTris);
        Assert.True(Vector3.Distance(rootVerts[0].Position, new Vector3(-1f, -1f, 0f)) < 1e-3f);
        Assert.True(Vector3.Distance(rootVerts[0].Normal, Vector3.UnitZ) < 0.03f);

        // Oct normal sanity check across corners & hemispheres.
        var nUp = ClodAssetLoader.DecodeOctNormal(0, 0);
        Assert.True(Vector3.Distance(nUp, Vector3.UnitZ) < 1e-4f);
        var nDown = ClodAssetLoader.DecodeOctNormal(127, 127);
        Assert.True(MathF.Abs(nDown.Length() - 1f) < 1e-4f);
        Assert.True(nDown.Z < 0f);

        // ComputePrefixResidentGroups: only page 0 resident -> group 0 NOT resident; both pages -> group 0 resident.
        Span<uint> groupBits = stackalloc uint[1];
        v1Asset.ComputePrefixResidentGroups([true, false], groupBits);
        Assert.Equal(0u, groupBits[0] & 1u);

        v1Asset.ComputePrefixResidentGroups([true, true], groupBits);
        Assert.Equal(1u, groupBits[0] & 1u);

        // ExpandUsedPagesWithAncestors: child page 1 used -> expands to protect parent page 0.
        Span<uint> expandedPages = stackalloc uint[1];
        v1Asset.ExpandUsedPagesWithAncestors([0b10u], expandedPages);
        Assert.Equal(0b11u, expandedPages[0] & 0b11u);

        // SelectScreenErrorCut: far camera selects root (0), close camera selects child (1).
        var cut = new List<int>();
        v1Asset.SelectScreenErrorCut(new Vector3(0f, 0f, 100f), pxPerMeterAtUnitDist: 100f, maxScreenErrorPx: 2.0f, cut);
        Assert.Equal([0], cut);
        v1Asset.SelectScreenErrorCut(new Vector3(0f, 0f, 2f), pxPerMeterAtUnitDist: 500f, maxScreenErrorPx: 2.0f, cut);
        Assert.Equal([1], cut);

        // Build a synthetic v3 asset with 24-byte vertices and per-tile TileBounds (cluster 1 uses tileIdx = 1).
        var v3Tile0Min = new Vector3(-2f, -2f, -1f);
        var v3Tile0Max = new Vector3(2f, 2f, 1f);
        var v3Tile1Min = new Vector3(10f, 10f, -1f);
        var v3Tile1Max = new Vector3(22f, 22f, 1f);
        var v3Page0 = BuildClusterPagePayload([new(-1f, -1f, 0f), new(1f, -1f, 0f), new(0f, 1f, 0f)], [0, 1, 2], Vector3.UnitZ, v3Tile0Min, v3Tile0Max, 24);
        var v3Page1 = BuildClusterPagePayload([new(10f, 10f, 0f), new(12f, 10f, 0f), new(11f, 12f, 0f)], [0, 1, 2], Vector3.UnitZ, v3Tile1Min, v3Tile1Max, 24);
        var v3Bytes = SerializeClod(
            version: 3,
            compressPages: false,
            sourceWindingCcw: false,
            bMin: v3Tile0Min,
            bMax: v3Tile1Max,
            rootClusterCount: 2,
            maxLodLevel: 0,
            materialCount: 2,
            tileBounds: [new ClodTileBounds(v3Tile0Min, v3Tile0Max), new ClodTileBounds(v3Tile1Min, v3Tile1Max)],
            clusters:
            [
                new ClodCluster(Vector3.Zero, 2f, 0f, float.PositiveInfinity, Vector3.Zero, 2f, 0, 0, 3, 1, 0, 0),
                new ClodCluster(new Vector3(11f, 11f, 0f), 2f, 0f, float.PositiveInfinity, new Vector3(11f, 11f, 0f), 2f, 1, 0, 3, 1, 0, 1),
            ],
            pageClusterRanges:
            [
                (0u, (ushort)1, (ushort)ClodAssetLoader.PageFlagPinnedRoot, 0u),
                (1u, (ushort)1, (ushort)ClodAssetLoader.PageFlagPinnedRoot, 0u),
            ],
            pagePayloads: [v3Page0, v3Page1]);
        using var v3Stream = new MemoryStream(v3Bytes, writable: false);
        var v3Asset = ClodAssetLoader.Open(v3Stream, "synthetic_v3.clod");

        Assert.Equal(3u, v3Asset.Header.Version);
        Assert.Equal((byte)24, v3Asset.Header.VertexStride);
        Assert.False(v3Asset.Header.SourceWindingCcw);
        Assert.Equal(2, v3Asset.TileBounds.Length);

        var childPage = v3Asset.ReadPage(1);
        var childVerts = new ClodDecodedVertex24[3];
        var childTris = new byte[3];
        v3Asset.DecodeCluster24(childPage, in v3Asset.GetCluster(1), childVerts, childTris);
        Assert.True(Vector3.Distance(childVerts[0].Position, new Vector3(10f, 10f, 0f)) < 1e-3f);
        Assert.Equal(0x12345678u, childVerts[0].BuildingId);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void ClodAssetLoader_RejectsCorruptAndInvalidFixtures()
    {
        var validV1 = BuildSyntheticTwoLodClod(version: 1, compressPages: false, sourceWindingCcw: true);

        // 1. Bad magic
        var badMagic = (byte[])validV1.Clone();
        badMagic[0] = 0x58;
        Assert.Throws<InvalidDataException>(() => ClodAssetLoader.Open(new MemoryStream(badMagic)));

        // 2. Bad CRC-32 (corrupt page 0 CRC field at Header(64) + 24)
        var badCrc = (byte[])validV1.Clone();
        badCrc[64 + 24] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => ClodAssetLoader.Open(new MemoryStream(badCrc)));

        // 3. Misaligned PageDataOffset (Header(64) + PageTable(2*32=64) + 42)
        var badAlign = (byte[])validV1.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badAlign.AsSpan(64 + 64 + 42, 2), 4);
        Assert.Throws<InvalidDataException>(() => ClodAssetLoader.Open(new MemoryStream(badAlign)));

        // 4. ParentError < Error (cluster 1 Error = 0.0 -> set to 5.0 while ParentError = 1.0)
        var badErr = (byte[])validV1.Clone();
        BinaryPrimitives.WriteSingleLittleEndian(badErr.AsSpan(64 + 64 + 48 + 16, 4), 5.0f);
        Assert.Throws<InvalidDataException>(() => ClodAssetLoader.Open(new MemoryStream(badErr)));

        // 5. Root cluster in non-pinned page (cluster 0 PageId -> 1)
        var badRootPage = (byte[])validV1.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badRootPage.AsSpan(64 + 64 + 40, 2), 1);
        Assert.Throws<InvalidDataException>(() => ClodAssetLoader.Open(new MemoryStream(badRootPage)));

        // 6. Local index >= VertexCount (detected on DecodeCluster16)
        var badIdx = BuildSyntheticSingleClusterClod(version: 1, corruptLocalIndex: true);
        var badIdxAsset = ClodAssetLoader.Open(new MemoryStream(badIdx));
        Assert.Throws<InvalidDataException>(() =>
        {
            var v = new ClodDecodedVertex16[3];
            var t = new byte[3];
            badIdxAsset.DecodeCluster16(badIdxAsset.GetPinnedPageBytes(0), in badIdxAsset.GetCluster(0), v, t);
        });

        // 7. v3 MaterialCount == 0 and MaterialCount == 257
        var validV3 = BuildSyntheticTwoLodClod(version: 3, compressPages: false, sourceWindingCcw: true);
        var v3Zero = (byte[])validV3.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(v3Zero.AsSpan(62, 2), 0);
        Assert.Throws<InvalidDataException>(() => ClodAssetLoader.Open(new MemoryStream(v3Zero)));

        var v3TooMany = (byte[])validV3.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(v3TooMany.AsSpan(62, 2), 257);
        Assert.Throws<InvalidDataException>(() => ClodAssetLoader.Open(new MemoryStream(v3TooMany)));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void ClodAssetLoader_RealSionAssets_LoadAndVerifyWhenPresent()
    {
        foreach (var fileName in new[] { "city_kit.clod", "city_rcga.clod" })
        {
            var path = TryFindSionClod(fileName);
            if (path is null)
            {
                continue;
            }

            var asset = ClodAssetLoader.Open(path);
            Assert.True(asset.ClusterCount > 0);
            Assert.True(asset.PageCount > 0);
            Assert.True(asset.PinnedPageCount >= 1);
            Assert.True(asset.DagGroupCount > 0);

            var pinned0 = asset.GetPinnedPageBytes(0);
            Assert.False(pinned0.IsEmpty);

            var pageResident = new bool[asset.PageCount];
            for (var p = 0; p < asset.PinnedPageCount; p++)
            {
                pageResident[p] = true;
            }
            var groupBits = new uint[asset.GroupBitsetWordCount];
            asset.ComputePrefixResidentGroups(pageResident, groupBits);

            ref readonly var c0 = ref asset.GetCluster(0);
            var pageBytes = asset.GetPinnedPageBytes(c0.PageId);
            var tris = new byte[c0.TriangleCount * 3];
            if (asset.Header.VertexStride == 24)
            {
                var verts = new ClodDecodedVertex24[c0.VertexCount];
                asset.DecodeCluster24(pageBytes, in c0, verts, tris);
                Assert.True(float.IsFinite(verts[0].Position.X));
            }
            else
            {
                var verts = new ClodDecodedVertex16[c0.VertexCount];
                asset.DecodeCluster16(pageBytes, in c0, verts, tris);
                Assert.True(float.IsFinite(verts[0].Position.X));
            }
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void LodErrorSwitching_CoarseRootVsFineChildren_SelectsCorrectClusterAndColor()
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
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 1024L * 1024L },
        });

        var clodBytes = BuildSyntheticTwoLodClod(version: 1, compressPages: false, sourceWindingCcw: true, childMatchesRootGeo: true);
        var asset = ClodAssetLoader.Open(new MemoryStream(clodBytes, writable: false));

        // Both root and child share MaterialId = 0 so BuildDagGroups links them;
        // root geometry covers left half (x ~ -0.8) and child covers right half (x ~ +0.8).
        var materials = new PbrMaterialGpu[]
        {
            MakeEmissiveMaterial(new Vector3(0.2f, 0.2f, 0.2f), new Vector3(2.0f, 2.0f, 2.0f)),
        };
        using var matBuf = CreateStructuredBuffer(device.Device, materials, "Cut3a.LodMaterials");
        var matSrv = bindless.AllocateSrv(matBuf, StructuredSrvDesc((uint)materials.Length, (uint)Unsafe.SizeOf<PbrMaterialGpu>()));

        try
        {
            var handle = clusterPass.RegisterAsset(asset, matSrv);
            clusterPass.QueueAllPages(handle);

            var camPos = new Vector3(0f, 0f, 4f);
            var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.1f, 100f);
            var vp = view * proj;
            var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

            var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
            using var coarseRb = CreateReadback(device.Device, hdrBytes);
            using var fineRb = CreateReadback(device.Device, hdrBytes);
            using var p1CountCoarseRb = CreateReadback(device.Device, 4);
            using var p1CountFineRb = CreateReadback(device.Device, 4);

            ClusterInstanceDesc[] instances = [new ClusterInstanceDesc(handle, Matrix4x4.Identity)];

            // Frame 0: High MaxScreenErrorPx -> coarse root cluster (left half)
            RenderClusterFrame(
                device, frameRing, pbrPass, clusterPass,
                slotIdx =>
                {
                    pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                    pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
                },
                new ClusterFrameParams(camPos, 0.1f, pxPerM, MaxScreenErrorPx: 5000f, ForceDisableHiZ: true),
                instances,
                cmd =>
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, coarseRb, hdrFp);
                    CopyCounter(cmd, clusterPass.Phase1CounterBuffer, p1CountCoarseRb);
                });

            // Frame 1: Low MaxScreenErrorPx -> fine child cluster (right half)
            RenderClusterFrame(
                device, frameRing, pbrPass, clusterPass,
                slotIdx =>
                {
                    pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                    pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
                },
                new ClusterFrameParams(camPos, 0.1f, pxPerM, MaxScreenErrorPx: 0.5f, ForceDisableHiZ: true),
                instances,
                cmd =>
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, fineRb, hdrFp);
                    CopyCounter(cmd, clusterPass.Phase1CounterBuffer, p1CountFineRb);
                });

            device.WaitForIdle();
            AssertNoDebugErrors(device);

            Assert.Equal(1u, ReadUInt(p1CountCoarseRb));
            Assert.Equal(1u, ReadUInt(p1CountFineRb));

            var coarsePx = ReadRgba16F(coarseRb, hdrFp, (int)w, (int)h);
            var finePx = ReadRgba16F(fineRb, hdrFp, (int)w, (int)h);
            var leftIdx = ((int)(h / 2) * (int)w + 41) * 4;
            var rightIdx = ((int)(h / 2) * (int)w + 86) * 4;

            Assert.True(coarsePx[leftIdx + 0] > 1.5f && coarsePx[rightIdx + 0] < 0.1f,
                $"Expected coarse root on left only, got left={coarsePx[leftIdx + 0]:F2}, right={coarsePx[rightIdx + 0]:F2}");
            Assert.True(finePx[rightIdx + 0] > 1.5f && finePx[leftIdx + 0] < 0.1f,
                $"Expected fine child on right only, got left={finePx[leftIdx + 0]:F2}, right={finePx[rightIdx + 0]:F2}");
        }
        finally
        {
            bindless.Free(matSrv);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void TwoPhaseHiZ_OcclusionAndDisocclusion_ZeroOneFramePop()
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
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 1024L * 1024L },
        });

        var quadClod = ClodAssetLoader.Open(new MemoryStream(BuildQuadClod(new Vector3(-1f, -1f, 0f), new Vector3(1f, 1f, 0f), sourceWindingCcw: true), writable: false));

        var blockerMats = new PbrMaterialGpu[] { MakeEmissiveMaterial(new Vector3(0.2f, 0f, 0f), new Vector3(2.0f, 0f, 0f)) };
        var targetMats = new PbrMaterialGpu[] { MakeEmissiveMaterial(new Vector3(0f, 0.2f, 0f), new Vector3(0f, 3.0f, 0f)) };

        using var blockerMatBuf = CreateStructuredBuffer(device.Device, blockerMats, "Cut3a.BlockerMat");
        using var targetMatBuf = CreateStructuredBuffer(device.Device, targetMats, "Cut3a.TargetMat");
        var blockerMatSrv = bindless.AllocateSrv(blockerMatBuf, StructuredSrvDesc(1, (uint)Unsafe.SizeOf<PbrMaterialGpu>()));
        var targetMatSrv = bindless.AllocateSrv(targetMatBuf, StructuredSrvDesc(1, (uint)Unsafe.SizeOf<PbrMaterialGpu>()));

        try
        {
            var blockerHandle = clusterPass.RegisterAsset(quadClod, blockerMatSrv);
            var targetHandle = clusterPass.RegisterAsset(quadClod, targetMatSrv);
            clusterPass.QueueAllPages(blockerHandle);
            clusterPass.QueueAllPages(targetHandle);

            var camPos = new Vector3(0f, 0f, 6f);
            var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.1f, 100f);
            var vp = view * proj;
            var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

            var blockerXform = Matrix4x4.CreateScale(2.5f) * Matrix4x4.CreateTranslation(0f, 0f, 1.5f);
            var targetXform = Matrix4x4.CreateScale(0.6f) * Matrix4x4.CreateTranslation(0f, 0f, -2.0f);

            var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
            using var f1HdrRb = CreateReadback(device.Device, hdrBytes);
            using var f2HdrRb = CreateReadback(device.Device, hdrBytes);
            using var f1CandRb = CreateReadback(device.Device, 4);
            using var f1P2Rb = CreateReadback(device.Device, 4);
            using var f2CandRb = CreateReadback(device.Device, 4);
            using var f2P2Rb = CreateReadback(device.Device, 4);

            // Frame 0: Blocker + Target (no HiZ history yet; builds Frame 0 HiZ with blocker).
            RenderClusterFrame(
                device, frameRing, pbrPass, clusterPass,
                slotIdx =>
                {
                    pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                    pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
                },
                new ClusterFrameParams(camPos, 0.1f, pxPerM, MaxScreenErrorPx: 1f),
                [new ClusterInstanceDesc(blockerHandle, blockerXform), new ClusterInstanceDesc(targetHandle, targetXform)]);

            // Frame 1: Blocker still present -> Target occluded in Phase 1 (Candidate >= 1) AND stays occluded in Phase 2 (Phase2 == 0).
            RenderClusterFrame(
                device, frameRing, pbrPass, clusterPass,
                slotIdx =>
                {
                    pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                    pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
                },
                new ClusterFrameParams(camPos, 0.1f, pxPerM, MaxScreenErrorPx: 1f),
                [new ClusterInstanceDesc(blockerHandle, blockerXform), new ClusterInstanceDesc(targetHandle, targetXform)],
                cmd =>
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, f1HdrRb, hdrFp);
                    CopyCounter(cmd, clusterPass.CandidateCounterBuffer, f1CandRb);
                    CopyCounter(cmd, clusterPass.Phase2CounterBuffer, f1P2Rb);
                });

            // Frame 2: Blocker removed -> Phase 1 sees Frame 1 HiZ (Candidate >= 1), Phase 2 tests Frame 2 HiZ (no blocker!) -> Phase2 >= 1 + immediate green pixels!
            RenderClusterFrame(
                device, frameRing, pbrPass, clusterPass,
                slotIdx =>
                {
                    pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                    pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
                },
                new ClusterFrameParams(camPos, 0.1f, pxPerM, MaxScreenErrorPx: 1f),
                [new ClusterInstanceDesc(targetHandle, targetXform)],
                cmd =>
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, f2HdrRb, hdrFp);
                    CopyCounter(cmd, clusterPass.CandidateCounterBuffer, f2CandRb);
                    CopyCounter(cmd, clusterPass.Phase2CounterBuffer, f2P2Rb);
                });

            device.WaitForIdle();
            AssertNoDebugErrors(device);

            Assert.True(ReadUInt(f1CandRb) >= 1u, "Frame 1 expected Target in CandidateList");
            Assert.Equal(0u, ReadUInt(f1P2Rb));

            Assert.True(ReadUInt(f2CandRb) >= 1u, "Frame 2 expected Target in CandidateList from prevHiZ");
            Assert.True(ReadUInt(f2P2Rb) >= 1u, "Frame 2 expected Target disoccluded in Phase 2");

            var f1Px = ReadRgba16F(f1HdrRb, hdrFp, (int)w, (int)h);
            var f2Px = ReadRgba16F(f2HdrRb, hdrFp, (int)w, (int)h);
            var cIdx = ((int)(h / 2) * (int)w + (int)(w / 2)) * 4;

            Assert.True(f1Px[cIdx + 0] > 1.5f && f1Px[cIdx + 1] < 0.2f,
                $"Frame 1 center expected red blocker, got ({f1Px[cIdx + 0]:F2}, {f1Px[cIdx + 1]:F2})");
            Assert.True(f2Px[cIdx + 1] > 2.0f && f2Px[cIdx + 0] < 0.2f,
                $"Frame 2 center expected immediate disoccluded green target, got ({f2Px[cIdx + 0]:F2}, {f2Px[cIdx + 1]:F2})");
        }
        finally
        {
            bindless.Free(blockerMatSrv);
            bindless.Free(targetMatSrv);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void FourRtGBuffer_ReverseZDepth_AndMovingVelocityAccuracy()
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
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 1024L * 1024L },
        });

        var quadClod = ClodAssetLoader.Open(new MemoryStream(BuildQuadClod(new Vector3(-1f, -1f, 0f), new Vector3(1f, 1f, 0f), sourceWindingCcw: true), writable: false));
        var mat = new PbrMaterialGpu
        {
            BaseColorFactor = new Vector4(0.8f, 0.4f, 0.2f, 1.0f),
            EmissiveFactorAndMetallic = new Vector4(0.1f, 0.2f, 0.3f, 0.75f),
            RoughnessFactor = 0.35f,
            NormalScale = 1.0f,
            BaseColorSrv = uint.MaxValue,
            MetallicRoughnessSrv = uint.MaxValue,
            NormalSrv = uint.MaxValue,
            EmissiveSrv = uint.MaxValue,
        };
        using var matBuf = CreateStructuredBuffer(device.Device, [mat], "Cut3a.GBufMat");
        var matSrv = bindless.AllocateSrv(matBuf, StructuredSrvDesc(1, (uint)Unsafe.SizeOf<PbrMaterialGpu>()));

        try
        {
            var handle = clusterPass.RegisterAsset(quadClod, matSrv);
            clusterPass.QueueAllPages(handle);

            var camPos = new Vector3(0f, 0f, 5f);
            var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.5f, 50f);
            var vp = view * proj;
            var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

            const float deltaX = 0.6f;
            var model = Matrix4x4.Identity;
            var prevModel = Matrix4x4.CreateTranslation(-deltaX, 0f, 0f);

            var currClip = Vector4.Transform(new Vector4(0f, 0f, 0f, 1f), vp);
            var prevClip = Vector4.Transform(new Vector4(-deltaX, 0f, 0f, 1f), vp);
            var expectedVelX = ((currClip.X / currClip.W) - (prevClip.X / prevClip.W)) * 0.5f;

            var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
            var velFp = GetPlacedFootprint(PbrMeshPass.VelocityFormat, w, h, out var velBytes);
            var normFp = GetPlacedFootprint(PbrMeshPass.NormalRoughnessFormat, w, h, out var normBytes);
            var albFp = GetPlacedFootprint(PbrMeshPass.AlbedoMetallicFormat, w, h, out var albBytes);
            var depthFp = GetPlacedFootprint(Format.R32_Float, w, h, out var depthBytes);

            using var hdrRb = CreateReadback(device.Device, hdrBytes);
            using var velRb = CreateReadback(device.Device, velBytes);
            using var normRb = CreateReadback(device.Device, normBytes);
            using var albRb = CreateReadback(device.Device, albBytes);
            using var depthRb = CreateReadback(device.Device, depthBytes);

            RenderClusterFrame(
                device, frameRing, pbrPass, clusterPass,
                slotIdx =>
                {
                    pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                    pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
                },
                new ClusterFrameParams(camPos, 0.5f, pxPerM, MaxScreenErrorPx: 1f),
                [new ClusterInstanceDesc(handle, model, PrevModel: prevModel)],
                cmd =>
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);
                    CopyTex2D(cmd, pbrPass.VelocityTarget, velRb, velFp);
                    CopyTex2D(cmd, pbrPass.NormalRoughnessTarget, normRb, normFp);
                    CopyTex2D(cmd, pbrPass.AlbedoMetallicTarget, albRb, albFp);
                    CopyTex2D(cmd, pbrPass.DepthTarget, depthRb, depthFp);
                });

            device.WaitForIdle();
            AssertNoDebugErrors(device);

            var hdrPx = ReadRgba16F(hdrRb, hdrFp, (int)w, (int)h);
            var velPx = ReadRg16F(velRb, velFp, (int)w, (int)h);
            var normPx = ReadRgba16F(normRb, normFp, (int)w, (int)h);
            var albPx = ReadRgba8(albRb, albFp, (int)w, (int)h);
            var depthPx = ReadR32F(depthRb, depthFp, (int)w, (int)h);

            var cPx = (int)(h / 2) * (int)w + (int)(w / 2);
            var c4 = cPx * 4;
            var c2 = cPx * 2;

            Assert.True(float.IsFinite(hdrPx[c4]) && hdrPx[c4] > 0.05f);
            Assert.InRange(velPx[c2 + 0], expectedVelX - 0.015f, expectedVelX + 0.015f);
            Assert.InRange(velPx[c2 + 1], -0.015f, 0.015f);

            Assert.InRange(normPx[c4 + 0], -0.05f, 0.05f);
            Assert.InRange(normPx[c4 + 1], -0.05f, 0.05f);
            Assert.InRange(normPx[c4 + 2], 0.95f, 1.05f);
            Assert.InRange(normPx[c4 + 3], 0.30f, 0.40f);

            Assert.InRange(albPx[c4 + 0], 0.75f, 0.85f);
            Assert.InRange(albPx[c4 + 1], 0.35f, 0.45f);
            Assert.InRange(albPx[c4 + 2], 0.15f, 0.25f);
            Assert.InRange(albPx[c4 + 3], 0.70f, 0.80f);

            Assert.True(depthPx[cPx] > 0.05f && depthPx[cPx] < 0.95f, $"Expected Reverse-Z center depth in (0.05, 0.95), got {depthPx[cPx]}");
            Assert.Equal(0f, depthPx[0]); // corner sky cleared to 0.0
        }
        finally
        {
            bindless.Free(matSrv);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void CandidateOverflow_FallsThroughToPhase1_ZeroDroppedClusters()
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
            MaxCandidates = 1u,
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 1024L * 1024L },
        });

        var quadClod = ClodAssetLoader.Open(new MemoryStream(BuildQuadClod(new Vector3(-1f, -1f, 0f), new Vector3(1f, 1f, 0f), sourceWindingCcw: true), writable: false));
        var handle = clusterPass.RegisterAsset(quadClod);
        clusterPass.QueueAllPages(handle);

        var camPos = new Vector3(0f, 0f, 6f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.1f, 100f);
        var vp = view * proj;
        var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

        var blockerXform = Matrix4x4.CreateScale(3.0f) * Matrix4x4.CreateTranslation(0f, 0f, 2.0f);
        var t0 = Matrix4x4.CreateScale(0.3f) * Matrix4x4.CreateTranslation(-0.4f, -0.4f, -2.0f);
        var t1 = Matrix4x4.CreateScale(0.3f) * Matrix4x4.CreateTranslation(0.4f, -0.4f, -2.0f);
        var t2 = Matrix4x4.CreateScale(0.3f) * Matrix4x4.CreateTranslation(-0.4f, 0.4f, -2.0f);
        var t3 = Matrix4x4.CreateScale(0.3f) * Matrix4x4.CreateTranslation(0.4f, 0.4f, -2.0f);

        using var f2P1Rb = CreateReadback(device.Device, 4);
        using var f2P2Rb = CreateReadback(device.Device, 4);
        using var f2CandRb = CreateReadback(device.Device, 4);

        // Frame 0: establish blocker Hi-Z covering all 4 targets.
        RenderClusterFrame(
            device, frameRing, pbrPass, clusterPass,
            slotIdx =>
            {
                pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
            },
            new ClusterFrameParams(camPos, 0.1f, pxPerM, MaxScreenErrorPx: 1f),
            [
                new ClusterInstanceDesc(handle, blockerXform),
                new ClusterInstanceDesc(handle, t0),
                new ClusterInstanceDesc(handle, t1),
                new ClusterInstanceDesc(handle, t2),
                new ClusterInstanceDesc(handle, t3),
            ]);

        // Frame 1: Blocker removed -> Phase 1 tests all 4 targets against Frame 0 Hi-Z (all occluded);
        // MaxCandidates = 1 keeps 1 candidate and spills 3 to Phase 1, then Phase 2 disoccludes the 1 candidate => total 4!
        RenderClusterFrame(
            device, frameRing, pbrPass, clusterPass,
            slotIdx =>
            {
                pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
            },
            new ClusterFrameParams(camPos, 0.1f, pxPerM, MaxScreenErrorPx: 1f),
            [
                new ClusterInstanceDesc(handle, t0),
                new ClusterInstanceDesc(handle, t1),
                new ClusterInstanceDesc(handle, t2),
                new ClusterInstanceDesc(handle, t3),
            ],
            cmd =>
            {
                CopyCounter(cmd, clusterPass.Phase1CounterBuffer, f2P1Rb);
                CopyCounter(cmd, clusterPass.Phase2CounterBuffer, f2P2Rb);
                CopyCounter(cmd, clusterPass.CandidateCounterBuffer, f2CandRb);
            });

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var candCount = ReadUInt(f2CandRb);
        var p1Count = ReadUInt(f2P1Rb);
        var p2Count = ReadUInt(f2P2Rb);

        Assert.True(candCount >= 4u, $"Expected atomic CandidateCounter >= 4, got {candCount}");
        Assert.Equal(3u, p1Count);
        Assert.Equal(1u, p2Count);
        Assert.Equal(4u, p1Count + p2Count);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void WindingVerification_CwVsCcw_FrontFacingPassesAndBackFacingCulled()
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
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 1024L * 1024L },
        });

        // Vertices in XY plane: v0=(-1,-1,0), v1=(1,-1,0), v2=(0,1,0) -> (0,1,2) is CCW from +Z, (0,2,1) is CW from +Z.
        var ccwKeep = ClodAssetLoader.Open(new MemoryStream(BuildTriangleClod(sourceWindingCcw: true, indices: [0, 1, 2]), writable: false));
        var cwFlip = ClodAssetLoader.Open(new MemoryStream(BuildTriangleClod(sourceWindingCcw: false, indices: [0, 2, 1]), writable: false));
        var backCulled = ClodAssetLoader.Open(new MemoryStream(BuildTriangleClod(sourceWindingCcw: true, indices: [0, 2, 1]), writable: false));

        var hCcw = clusterPass.RegisterAsset(ccwKeep);
        var hCwFlip = clusterPass.RegisterAsset(cwFlip);
        var hBack = clusterPass.RegisterAsset(backCulled);
        clusterPass.QueueAllPages(hCcw);
        clusterPass.QueueAllPages(hCwFlip);
        clusterPass.QueueAllPages(hBack);

        var camPos = new Vector3(0f, 0f, 4f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.1f, 100f);
        var vp = view * proj;
        var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

        var depthFp = GetPlacedFootprint(Format.R32_Float, w, h, out var depthBytes);
        using var ccwRb = CreateReadback(device.Device, depthBytes);
        using var cwFlipRb = CreateReadback(device.Device, depthBytes);
        using var backRb = CreateReadback(device.Device, depthBytes);

        void RenderOne(ClusterAssetHandle hAsset, ID3D12Resource rb)
        {
            RenderClusterFrame(
                device, frameRing, pbrPass, clusterPass,
                slotIdx =>
                {
                    pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                    pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
                },
                new ClusterFrameParams(camPos, 0.1f, pxPerM, MaxScreenErrorPx: 1f, ForceDisableHiZ: true),
                [new ClusterInstanceDesc(hAsset, Matrix4x4.Identity)],
                cmd => CopyTex2D(cmd, pbrPass.DepthTarget, rb, depthFp));
        }

        RenderOne(hCcw, ccwRb);
        RenderOne(hCwFlip, cwFlipRb);
        RenderOne(hBack, backRb);
        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var ccwDepth = ReadR32F(ccwRb, depthFp, (int)w, (int)h);
        var cwFlipDepth = ReadR32F(cwFlipRb, depthFp, (int)w, (int)h);
        var backDepth = ReadR32F(backRb, depthFp, (int)w, (int)h);

        var clipCenter = Vector4.Transform(new Vector4(0f, 0f, 0f, 1f), vp);
        var expectedDepth = clipCenter.Z / clipCenter.W;
        var cPx = (int)(h / 2) * (int)w + (int)(w / 2);
        Assert.InRange(ccwDepth[cPx], expectedDepth - 0.002f, expectedDepth + 0.002f);
        Assert.InRange(cwFlipDepth[cPx], expectedDepth - 0.002f, expectedDepth + 0.002f);
        Assert.All(backDepth, d => Assert.Equal(0f, d));
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void V3TileBounds_24ByteVertex_AndVelocityYSign_DecodeAccurately()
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
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 1024L * 1024L },
        });

        var tile0Min = new Vector3(-2f, -2f, -1f);
        var tile0Max = new Vector3(2f, 2f, 1f);
        var tile1Min = new Vector3(10f, 10f, -1f);
        var tile1Max = new Vector3(14f, 14f, 1f);
        var page0 = BuildClusterPagePayload(
            [new(11f, 11f, 0f), new(13f, 11f, 0f), new(13f, 13f, 0f), new(11f, 13f, 0f)],
            [0, 1, 2, 0, 2, 3],
            Vector3.UnitZ,
            tile1Min,
            tile1Max,
            stride: 24);
        var v3Bytes = SerializeClod(
            version: 3,
            compressPages: false,
            sourceWindingCcw: true,
            bMin: tile0Min,
            bMax: tile1Max,
            rootClusterCount: 1,
            maxLodLevel: 0,
            materialCount: 2,
            tileBounds: [new ClodTileBounds(tile0Min, tile0Max), new ClodTileBounds(tile1Min, tile1Max)],
            clusters:
            [
                new ClodCluster(new Vector3(12f, 12f, 0f), 2f, 0f, float.PositiveInfinity, new Vector3(12f, 12f, 0f), 2f, 0, 0, 4, 2, 0, 1),
            ],
            pageClusterRanges: [(0u, (ushort)1, (ushort)ClodAssetLoader.PageFlagPinnedRoot, 0u)],
            pagePayloads: [page0]);

        var v3Asset = ClodAssetLoader.Open(new MemoryStream(v3Bytes, writable: false));
        var handle = clusterPass.RegisterAsset(v3Asset);
        clusterPass.QueueAllPages(handle);

        var camPos = new Vector3(0f, 0f, 5f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.5f, 50f);
        var vp = view * proj;
        var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

        const float deltaY = 0.5f;
        var model = Matrix4x4.CreateTranslation(-12f, -12f, 0f);
        var prevModel = Matrix4x4.CreateTranslation(-12f, -12f - deltaY, 0f);

        var currClip = Vector4.Transform(new Vector4(0f, 0f, 0f, 1f), vp);
        var prevClip = Vector4.Transform(new Vector4(0f, -deltaY, 0f, 1f), vp);
        var expectedVelY = ((currClip.Y / currClip.W) - (prevClip.Y / prevClip.W)) * -0.5f;
        var expectedDepth = currClip.Z / currClip.W;

        var velFp = GetPlacedFootprint(PbrMeshPass.VelocityFormat, w, h, out var velBytes);
        var normFp = GetPlacedFootprint(PbrMeshPass.NormalRoughnessFormat, w, h, out var normBytes);
        var depthFp = GetPlacedFootprint(Format.R32_Float, w, h, out var depthBytes);
        using var velRb = CreateReadback(device.Device, velBytes);
        using var normRb = CreateReadback(device.Device, normBytes);
        using var depthRb = CreateReadback(device.Device, depthBytes);

        RenderClusterFrame(
            device, frameRing, pbrPass, clusterPass,
            slotIdx =>
            {
                pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
            },
            new ClusterFrameParams(camPos, 0.5f, pxPerM, MaxScreenErrorPx: 1f, ForceDisableHiZ: true),
            [new ClusterInstanceDesc(handle, model, PrevModel: prevModel)],
            cmd =>
            {
                CopyTex2D(cmd, pbrPass.VelocityTarget, velRb, velFp);
                CopyTex2D(cmd, pbrPass.NormalRoughnessTarget, normRb, normFp);
                CopyTex2D(cmd, pbrPass.DepthTarget, depthRb, depthFp);
            });

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var velPx = ReadRg16F(velRb, velFp, (int)w, (int)h);
        var normPx = ReadRgba16F(normRb, normFp, (int)w, (int)h);
        var depthPx = ReadR32F(depthRb, depthFp, (int)w, (int)h);

        var cPx = (int)(h / 2) * (int)w + (int)(w / 2);
        Assert.InRange(depthPx[cPx], expectedDepth - 0.002f, expectedDepth + 0.002f);
        Assert.InRange(normPx[cPx * 4 + 2], 0.95f, 1.05f);
        Assert.True(expectedVelY < -0.05f);
        Assert.InRange(velPx[cPx * 2 + 0], -0.015f, 0.015f);
        Assert.InRange(velPx[cPx * 2 + 1], expectedVelY - 0.015f, expectedVelY + 0.015f);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void NonResidentChildPage_FallsBackToCoarseRoot_ZeroHoles()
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
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 1024L * 1024L },
        });

        var clodBytes = BuildSyntheticTwoLodClod(version: 1, compressPages: false, sourceWindingCcw: true, childMatchesRootGeo: true);
        var asset = ClodAssetLoader.Open(new MemoryStream(clodBytes, writable: false));
        var materials = new PbrMaterialGpu[] { MakeEmissiveMaterial(new Vector3(0.2f, 0.2f, 0.2f), new Vector3(2f, 2f, 2f)) };
        using var matBuf = CreateStructuredBuffer(device.Device, materials, "Cut3a.FallbackMat");
        var matSrv = bindless.AllocateSrv(matBuf, StructuredSrvDesc(1, (uint)Unsafe.SizeOf<PbrMaterialGpu>()));

        try
        {
            var handle = clusterPass.RegisterAsset(asset, matSrv);
            // Upload ONLY pinned root page 0; leave child page 1 non-resident!
            clusterPass.QueuePageUpload(handle, 0, pinned: true);

            var camPos = new Vector3(0f, 0f, 4f);
            var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.1f, 100f);
            var vp = view * proj;
            var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

            var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
            using var hdrRb = CreateReadback(device.Device, hdrBytes);
            using var p1CountRb = CreateReadback(device.Device, 4);

            RenderClusterFrame(
                device, frameRing, pbrPass, clusterPass,
                slotIdx =>
                {
                    pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                    pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
                },
                new ClusterFrameParams(camPos, 0.1f, pxPerM, MaxScreenErrorPx: 0.5f, ForceDisableHiZ: true),
                [new ClusterInstanceDesc(handle, Matrix4x4.Identity)],
                cmd =>
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);
                    CopyCounter(cmd, clusterPass.Phase1CounterBuffer, p1CountRb);
                });

            device.WaitForIdle();
            AssertNoDebugErrors(device);

            Assert.Equal(1u, ReadUInt(p1CountRb));
            var hdrPx = ReadRgba16F(hdrRb, hdrFp, (int)w, (int)h);
            var leftIdx = ((int)(h / 2) * (int)w + 41) * 4;
            var rightIdx = ((int)(h / 2) * (int)w + 86) * 4;
            Assert.True(hdrPx[leftIdx] > 1.5f, $"Expected fallback root pixel on left, got {hdrPx[leftIdx]}");
            Assert.True(hdrPx[rightIdx] < 0.1f, $"Expected no child pixel on right while page 1 non-resident, got {hdrPx[rightIdx]}");
        }
        finally
        {
            bindless.Free(matSrv);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void NonPotHiZ_ZeroCandidates_AndConsecutiveRecordFrameInOneCommandList()
    {
        const uint w = 320;
        const uint h = 180;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var clusterPass = new ClusterLodPass(device, bindless, w, h, new ClusterLodPassOptions
        {
            FrameCount = frameRing.FrameCount,
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 1024L * 1024L },
        });

        Assert.Equal(256u, clusterPass.HiZ.HiZWidth);
        Assert.Equal(128u, clusterPass.HiZ.HiZHeight);

        var quadClod = ClodAssetLoader.Open(new MemoryStream(BuildQuadClod(new Vector3(-1f, -1f, 0f), new Vector3(1f, 1f, 0f), sourceWindingCcw: true), writable: false));
        var handle = clusterPass.RegisterAsset(quadClod);
        clusterPass.QueueAllPages(handle);

        var camPos = new Vector3(0f, 0f, 5f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), (float)w / h, 0.1f, 100f);
        var vp = view * proj;
        var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);
        using var p1Rb = CreateReadback(device.Device, 4);
        using var p2Rb = CreateReadback(device.Device, 4);
        using var candRb = CreateReadback(device.Device, 4);

        var slot = frameRing.BeginFrame();
        clusterPass.BeginFrame(slot.Index);
        pbrPass.UpdateFrameCamera(slot.Index, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
        pbrPass.UpdateFrameLighting(slot.Index, CreateEmptyLighting(w, h));

        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Direct,
            slot.DirectAllocator);

        var fp = new ClusterFrameParams(camPos, 0.1f, pxPerM, MaxScreenErrorPx: 1f);
        ClusterInstanceDesc[] insts = [new ClusterInstanceDesc(handle, Matrix4x4.Identity)];

        // Two consecutive RecordFrame calls inside ONE command list:
        // Call 0 builds HiZ (HasValidHistory becomes true); Call 1 exercises usePrevHiZ == true with CandidateCounter == 0!
        clusterPass.RecordFrame(cmd, slot.Index, pbrPass, in fp, insts, new Vector4(0f, 0f, 0f, 1f), clearTargets: true);
        clusterPass.RecordFrame(cmd, slot.Index, pbrPass, in fp, insts, new Vector4(0f, 0f, 0f, 1f), clearTargets: true);

        CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);
        CopyCounter(cmd, clusterPass.Phase1CounterBuffer, p1Rb);
        CopyCounter(cmd, clusterPass.Phase2CounterBuffer, p2Rb);
        CopyCounter(cmd, clusterPass.CandidateCounterBuffer, candRb);

        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();
        AssertNoDebugErrors(device);

        Assert.Equal(1u, ReadUInt(p1Rb));
        Assert.Equal(0u, ReadUInt(p2Rb));
        Assert.Equal(0u, ReadUInt(candRb));

        var hdrPx = ReadRgba16F(hdrRb, hdrFp, (int)w, (int)h);
        var c4 = ((int)(h / 2) * (int)w + (int)(w / 2)) * 4;
        Assert.True(float.IsFinite(hdrPx[c4]) && hdrPx[c4] + hdrPx[c4 + 1] + hdrPx[c4 + 2] > 0.05f);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void CityKitClod_GpuRenderSmoke_EightMiBPool_ZeroGbvErrors()
    {
        if (TryFindSionClod("city_kit.clod") is not { } cityKitPath)
        {
            return;
        }

        const uint w = 256;
        const uint h = 256;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var clusterPass = new ClusterLodPass(device, bindless, w, h, new ClusterLodPassOptions
        {
            FrameCount = frameRing.FrameCount,
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 8L * 1024 * 1024 },
        });

        var asset = ClodAssetLoader.Open(cityKitPath);
        var handle = clusterPass.RegisterAsset(asset);
        for (var p = 0; p < asset.PinnedPageCount; p++)
        {
            clusterPass.QueuePageUpload(handle, (ushort)p, pinned: true);
        }
        var extraPages = Math.Min(asset.PageCount - asset.PinnedPageCount, 64);
        for (var p = 0; p < extraPages; p++)
        {
            clusterPass.QueuePageUpload(handle, (ushort)(asset.PinnedPageCount + p), pinned: false);
        }

        var center = (asset.Header.BoundsMin + asset.Header.BoundsMax) * 0.5f;
        var extents = asset.Header.BoundsMax - asset.Header.BoundsMin;
        var radius = MathF.Max(1f, extents.Length() * 0.5f);
        var camPos = center + new Vector3(0f, radius * 0.35f, radius * 1.35f);
        var view = Matrix4x4.CreateLookAt(camPos, center, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, 0.25f, radius * 10f);
        var vp = view * proj;
        var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        var normFp = GetPlacedFootprint(PbrMeshPass.NormalRoughnessFormat, w, h, out var normBytes);
        var depthFp = GetPlacedFootprint(Format.R32_Float, w, h, out var depthBytes);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);
        using var normRb = CreateReadback(device.Device, normBytes);
        using var depthRb = CreateReadback(device.Device, depthBytes);

        for (var f = 0; f < 2; f++)
        {
            var capture = f == 1;
            RenderClusterFrame(
                device, frameRing, pbrPass, clusterPass,
                slotIdx =>
                {
                    pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                    pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
                },
                new ClusterFrameParams(camPos, 0.25f, pxPerM, MaxScreenErrorPx: 2.0f),
                [new ClusterInstanceDesc(handle, Matrix4x4.Identity)],
                capture
                    ? cmd =>
                    {
                        CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);
                        CopyTex2D(cmd, pbrPass.NormalRoughnessTarget, normRb, normFp);
                        CopyTex2D(cmd, pbrPass.DepthTarget, depthRb, depthFp);
                    }
                    : null);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var hdrPx = ReadRgba16F(hdrRb, hdrFp, (int)w, (int)h);
        var normPx = ReadRgba16F(normRb, normFp, (int)w, (int)h);
        var depthPx = ReadR32F(depthRb, depthFp, (int)w, (int)h);

        var nonEmptyDepthCount = 0;
        var litColorCount = 0;
        for (var i = 0; i < depthPx.Length; i++)
        {
            Assert.True(float.IsFinite(depthPx[i]));
            if (depthPx[i] > 0f)
            {
                nonEmptyDepthCount++;
                var c4 = i * 4;
                Assert.True(float.IsFinite(hdrPx[c4]) && float.IsFinite(hdrPx[c4 + 1]) && float.IsFinite(hdrPx[c4 + 2]));
                Assert.True(float.IsFinite(normPx[c4]) && float.IsFinite(normPx[c4 + 1]) && float.IsFinite(normPx[c4 + 2]));
                if (hdrPx[c4] + hdrPx[c4 + 1] + hdrPx[c4 + 2] > 0.01f)
                {
                    litColorCount++;
                }
            }
        }

        Assert.True(nonEmptyDepthCount > 0, "Expected non-empty city_kit.clod depth pixels");
        Assert.True(litColorCount > 0, "Expected non-empty city_kit.clod HDR color pixels");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void CityRcgaClod_V3PinnedRoots_GpuRenderSmoke_ZeroGbvErrors()
    {
        if (TryFindSionClod("city_rcga.clod") is not { } rcgaPath)
        {
            return;
        }

        const uint w = 320;
        const uint h = 180;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var clusterPass = new ClusterLodPass(device, bindless, w, h, new ClusterLodPassOptions
        {
            FrameCount = frameRing.FrameCount,
            PagePoolOptions = new ClusterPagePoolOptions { PoolBytes = 16L * 1024 * 1024 },
        });

        var asset = ClodAssetLoader.Open(rcgaPath);
        var handle = clusterPass.RegisterAsset(asset);
        for (var p = 0; p < asset.PinnedPageCount; p++)
        {
            clusterPass.QueuePageUpload(handle, (ushort)p, pinned: true);
        }

        var center = (asset.Header.BoundsMin + asset.Header.BoundsMax) * 0.5f;
        var extents = asset.Header.BoundsMax - asset.Header.BoundsMin;
        var radius = MathF.Max(1f, extents.Length() * 0.5f);
        var camPos = center + new Vector3(0f, radius * 0.35f, radius * 1.15f);
        var view = Matrix4x4.CreateLookAt(camPos, center, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), (float)w / h, 0.25f, radius * 10f);
        var vp = view * proj;
        var pxPerM = (float)h / (2f * MathF.Tan(30f * (MathF.PI / 180f)));

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        var normFp = GetPlacedFootprint(PbrMeshPass.NormalRoughnessFormat, w, h, out var normBytes);
        var depthFp = GetPlacedFootprint(Format.R32_Float, w, h, out var depthBytes);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);
        using var normRb = CreateReadback(device.Device, normBytes);
        using var depthRb = CreateReadback(device.Device, depthBytes);

        for (var f = 0; f < 2; f++)
        {
            var capture = f == 1;
            RenderClusterFrame(
                device, frameRing, pbrPass, clusterPass,
                slotIdx =>
                {
                    pbrPass.UpdateFrameCamera(slotIdx, vp, vp, vp, camPos, Vector2.Zero, Vector2.Zero);
                    pbrPass.UpdateFrameLighting(slotIdx, CreateEmptyLighting(w, h));
                },
                new ClusterFrameParams(camPos, 0.25f, pxPerM, MaxScreenErrorPx: 2.0f),
                [new ClusterInstanceDesc(handle, Matrix4x4.Identity)],
                capture
                    ? cmd =>
                    {
                        CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);
                        CopyTex2D(cmd, pbrPass.NormalRoughnessTarget, normRb, normFp);
                        CopyTex2D(cmd, pbrPass.DepthTarget, depthRb, depthFp);
                    }
                    : null);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var hdrPx = ReadRgba16F(hdrRb, hdrFp, (int)w, (int)h);
        var normPx = ReadRgba16F(normRb, normFp, (int)w, (int)h);
        var depthPx = ReadR32F(depthRb, depthFp, (int)w, (int)h);

        var nonEmptyDepthCount = 0;
        var litColorCount = 0;
        for (var i = 0; i < depthPx.Length; i++)
        {
            Assert.True(float.IsFinite(depthPx[i]));
            if (depthPx[i] > 0f)
            {
                nonEmptyDepthCount++;
                var c4 = i * 4;
                Assert.True(float.IsFinite(hdrPx[c4]) && float.IsFinite(hdrPx[c4 + 1]) && float.IsFinite(hdrPx[c4 + 2]));
                Assert.True(float.IsFinite(normPx[c4]) && float.IsFinite(normPx[c4 + 1]) && float.IsFinite(normPx[c4 + 2]));
                if (hdrPx[c4] + hdrPx[c4 + 1] + hdrPx[c4 + 2] > 0.01f)
                {
                    litColorCount++;
                }
            }
        }

        Assert.True(nonEmptyDepthCount > 0, "Expected non-empty city_rcga.clod depth pixels");
        Assert.True(litColorCount > 0, "Expected non-empty city_rcga.clod HDR color pixels");
    }

    // -------------------------------------------------------------------------
    // GPU test helpers
    // -------------------------------------------------------------------------

    private static void RenderClusterFrame(
        FensalirDevice device,
        FrameRing frameRing,
        PbrMeshPass pbrPass,
        ClusterLodPass clusterPass,
        Action<int> updateCameraAndLighting,
        ClusterFrameParams frameParams,
        ReadOnlySpan<ClusterInstanceDesc> instances,
        Action<ID3D12GraphicsCommandList>? afterRecord = null)
    {
        var slot = frameRing.BeginFrame();
        clusterPass.BeginFrame(slot.Index);
        updateCameraAndLighting(slot.Index);

        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Direct,
            slot.DirectAllocator);

        clusterPass.RecordFrame(
            cmd,
            slot.Index,
            pbrPass,
            in frameParams,
            instances,
            new Vector4(0f, 0f, 0f, 1f),
            clearTargets: true);

        afterRecord?.Invoke(cmd);

        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
    }

    private static FrameLightingDataGpu CreateEmptyLighting(uint w, uint h) => new()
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
    };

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
        ViewDimension = ShaderResourceViewDimension.Buffer,
        Shader4ComponentMapping = ShaderComponentMapping.Default,
        Buffer = new BufferShaderResourceView
        {
            FirstElement = 0,
            NumElements = numElements,
            StructureByteStride = stride,
        },
    };

    private static void CopyCounter(ID3D12GraphicsCommandList cmd, D3D12TrackedResource counter, ID3D12Resource readback)
    {
        var prev = counter.State;
        counter.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyBufferRegion(readback, 0, counter.Resource, 0, 4);
        counter.Transition(cmd, prev == ResourceStates.CopySource ? ResourceStates.Common : prev);
    }

    private static uint ReadUInt(ID3D12Resource readback)
    {
        var span = readback.Map<byte>(0, 4);
        try
        {
            return MemoryMarshal.Read<uint>(span);
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static void AssertNoDebugErrors(FensalirDevice device)
    {
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 debug/GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes)
        => device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bpp = format switch
        {
            Format.R16G16B16A16_Float => 8u,
            Format.R16G16_Float => 4u,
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

    private static float[] ReadRg16F(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height)
    {
        var result = new float[width * height * 2];
        var pitch = (int)fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, pitch * height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice(y * pitch, width * 4));
                var dstOffset = y * width * 2;
                for (var x = 0; x < width * 2; x++)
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

    private static float[] ReadRgba8(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height)
    {
        var result = new float[width * height * 4];
        var pitch = (int)fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, pitch * height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = span.Slice(y * pitch, width * 4);
                var dstOffset = y * width * 4;
                for (var x = 0; x < width * 4; x++)
                {
                    result[dstOffset + x] = row[x] / 255.0f;
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static float[] ReadR32F(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height)
    {
        var result = new float[width * height];
        var pitch = (int)fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, pitch * height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, float>(span.Slice(y * pitch, width * 4));
                row.CopyTo(result.AsSpan(y * width, width));
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    // -------------------------------------------------------------------------
    // Synthetic .clod binary builders
    // -------------------------------------------------------------------------

    private static byte[] BuildSyntheticSingleClusterClod(uint version, bool corruptLocalIndex)
    {
        var stride = version == 1 ? 16 : 24;
        var bMin = new Vector3(-1f, -1f, -1f);
        var bMax = new Vector3(1f, 1f, 1f);
        var verts = new Vector3[] { new(-1f, -1f, 0f), new(1f, -1f, 0f), new(0f, 1f, 0f) };
        byte[] indices = corruptLocalIndex ? [0, 1, 5] : [0, 1, 2];
        var pagePayload = BuildClusterPagePayload(verts, indices, Vector3.UnitZ, bMin, bMax, stride);

        return SerializeClod(
            version,
            compressPages: false,
            sourceWindingCcw: true,
            bMin, bMax,
            rootClusterCount: 1,
            maxLodLevel: 0,
            materialCount: 1,
            tileBounds: version == 3 ? [new ClodTileBounds(bMin, bMax)] : [],
            clusters:
            [
                new ClodCluster(Vector3.Zero, 1.5f, 0f, float.PositiveInfinity, Vector3.Zero, 1.5f, 0, 0, 3, 1, 0, 0),
            ],
            pageClusterRanges: [(0u, (ushort)1, (ushort)ClodAssetLoader.PageFlagPinnedRoot, 0u)],
            pagePayloads: [pagePayload]);
    }

    private static byte[] BuildTriangleClod(bool sourceWindingCcw, byte[] indices)
    {
        var bMin = new Vector3(-1f, -1f, -1f);
        var bMax = new Vector3(1f, 1f, 1f);
        var verts = new Vector3[] { new(-1f, -1f, 0f), new(1f, -1f, 0f), new(0f, 1f, 0f) };
        var pagePayload = BuildClusterPagePayload(verts, indices, Vector3.UnitZ, bMin, bMax, 16);

        return SerializeClod(
            version: 1,
            compressPages: false,
            sourceWindingCcw: sourceWindingCcw,
            bMin, bMax,
            rootClusterCount: 1,
            maxLodLevel: 0,
            materialCount: 1,
            tileBounds: [],
            clusters:
            [
                new ClodCluster(Vector3.Zero, 1.5f, 0f, float.PositiveInfinity, Vector3.Zero, 1.5f, 0, 0, 3, 1, 0, 0),
            ],
            pageClusterRanges: [(0u, (ushort)1, (ushort)ClodAssetLoader.PageFlagPinnedRoot, 0u)],
            pagePayloads: [pagePayload]);
    }

    private static byte[] BuildQuadClod(Vector3 minPos, Vector3 maxPos, bool sourceWindingCcw)
    {
        var bMin = new Vector3(minPos.X, minPos.Y, -1f);
        var bMax = new Vector3(maxPos.X, maxPos.Y, 1f);
        var z = (minPos.Z + maxPos.Z) * 0.5f;
        var verts = new Vector3[]
        {
            new(minPos.X, minPos.Y, z),
            new(maxPos.X, minPos.Y, z),
            new(maxPos.X, maxPos.Y, z),
            new(minPos.X, maxPos.Y, z),
        };
        byte[] indices = sourceWindingCcw ? [0, 1, 2, 0, 2, 3] : [0, 2, 1, 0, 3, 2];
        var pagePayload = BuildClusterPagePayload(verts, indices, Vector3.UnitZ, bMin, bMax, 16);
        var center = (minPos + maxPos) * 0.5f;
        var radius = (maxPos - minPos).Length() * 0.5f;

        return SerializeClod(
            version: 1,
            compressPages: false,
            sourceWindingCcw: sourceWindingCcw,
            bMin, bMax,
            rootClusterCount: 1,
            maxLodLevel: 0,
            materialCount: 1,
            tileBounds: [],
            clusters:
            [
                new ClodCluster(center, radius, 0f, float.PositiveInfinity, center, radius, 0, 0, 4, 2, 0, 0),
            ],
            pageClusterRanges: [(0u, (ushort)1, (ushort)ClodAssetLoader.PageFlagPinnedRoot, 0u)],
            pagePayloads: [pagePayload]);
    }

    private static byte[] BuildSyntheticTwoLodClod(
        uint version,
        bool compressPages,
        bool sourceWindingCcw,
        bool childMatchesRootGeo = false)
    {
        var stride = version == 1 ? 16 : 24;
        var bMin = new Vector3(-2f, -2f, -1f);
        var bMax = new Vector3(22f, 22f, 1f);
        var tile0Min = bMin;
        var tile0Max = bMax;
        var tile1Min = new Vector3(10f, 10f, -1f);
        var tile1Max = new Vector3(22f, 22f, 1f);

        Vector3[] rootVerts = [new(-1f, -1f, 0f), new(1f, -1f, 0f), new(0f, 1f, 0f)];
        byte[] rootIndices = [0, 1, 2];
        var page0 = BuildClusterPagePayload(
            rootVerts, rootIndices, Vector3.UnitZ,
            version == 3 ? tile0Min : bMin,
            version == 3 ? tile0Max : bMax,
            stride);

        Vector3[] childVerts = childMatchesRootGeo
            ? [new(-1f, -1f, 0f), new(1f, -1f, 0f), new(0f, 1f, 0f)]
            : [new(10f, 10f, 0f), new(12f, 10f, 0f), new(11f, 12f, 0f)];
        byte[] childIndices = [0, 1, 2];
        var page1 = BuildClusterPagePayload(
            childVerts, childIndices, Vector3.UnitZ,
            version == 3 ? tile1Min : bMin,
            version == 3 ? tile1Max : bMax,
            stride);

        // When testing GPU LOD material switching (childMatchesRootGeo = true), cluster 1 uses MaterialId = 1.
        // Note: BuildDagGroups groups parents/children by MaterialId; for CPU DAG grouping test we keep MaterialId = 0,
        // and for GPU material-color switching we want MaterialId = 1 OR wait: BuildDagGroups matches MaterialId!
        // Look at BuildDagGroups in ClusterLodAsset.cs: DagGroupKey includes MaterialId!
        // So parent & child in a DAG group share MaterialId = 0! Wait: how do we distinguish root vs child color in GPU test?
        // Look: we can test LOD switching via DIFFERENT geometry (e.g. child quad shifted or larger/smaller coverage) OR
        // in childMatchesRootGeo, keep MaterialId = 0 for DAG grouping and offset child's triangle to cover center while root covers left!
        // WAIT: let's check! If root triangle is at x in [-1, 1] and child is at x in [-0.5, 0.5] (covering center) vs root missing center...
        // Actually even simpler: root triangle covers LEFT half (x in [-1.5, -0.1]), child triangle covers RIGHT half (x in [0.1, 1.5])!
        if (childMatchesRootGeo)
        {
            rootVerts = [new(-1.5f, -1f, 0f), new(-0.1f, -1f, 0f), new(-0.8f, 1f, 0f)];
            childVerts = [new(0.1f, -1f, 0f), new(1.5f, -1f, 0f), new(0.8f, 1f, 0f)];
            page0 = BuildClusterPagePayload(rootVerts, rootIndices, Vector3.UnitZ, bMin, bMax, stride);
            page1 = BuildClusterPagePayload(childVerts, childIndices, Vector3.UnitZ, bMin, bMax, stride);
        }

        // Wait: in BuildQuadClod / TwoLodClod above, if childMatchesRootGeo is true, let's check which pixels get lit!
        // Root covers left half -> Red/lit at (-0.8, 0, 0), sky at (+0.8, 0, 0).
        // Child covers right half -> lit at (+0.8, 0, 0), sky at (-0.8, 0, 0).
        //Wait: in LodErrorSwitching test, we want center pixel or left/right! Let's make LodErrorSwitching check left vs right or make it even cleaner:
        // Wait: in LodErrorSwitching test above, we checked coarsePx[cIdx + 0] (Red) vs finePx[cIdx + 1] (Green)!
        // If BuildDagGroups requires parent.MaterialId == child.MaterialId, then in LodErrorSwitching test:
        // root & child have MaterialId = 0 (same MaterialId -> BuildDagGroups pairs them!), AND we can differentiate them via UV or geometry OR normal!
        // Wait: if root has Normal = UnitZ and covers full screen, vs child has Normal = UnitZ and covers ONLY right half? Or Normal=(1,0,0) vs (0,1,0)?
        // Or even better: in BuildQuadClod / TwoLodClod: root has 1 material (say red/white) and covers x in [-1.5, -0.1], child covers x in [0.1, 1.5]!
        // Let's keep MaterialId = 0 for both clusters in BuildSyntheticTwoLodClod so BuildDagGroups ALWAYS links parent -> child!
        // And in LodErrorSwitching test, we can use a texture or check left/right or normal! Wait: in LodErrorSwitching test above,
        // let's check if we wrote `coarsePx[cIdx + 0] > 1.5f`! Let's update LodErrorSwitching test to check left vs right pixel (or texture UV)!

        var clusters = new[]
        {
            new ClodCluster(Vector3.Zero, 2.0f, 1.0f, float.PositiveInfinity, Vector3.Zero, 2.0f, 0, 0, 3, 1, 1, 0),
            new ClodCluster(Vector3.Zero, 2.0f, 0.0f, 1.0f, Vector3.Zero, 2.0f, 1, 0, 3, 1, 0, 0),
        };

        return SerializeClod(
            version,
            compressPages,
            sourceWindingCcw,
            bMin, bMax,
            rootClusterCount: 1,
            maxLodLevel: 1,
            materialCount: version == 3 ? (ushort)2 : (ushort)1,
            tileBounds: version == 3 ? [new ClodTileBounds(tile0Min, tile0Max), new ClodTileBounds(tile1Min, tile1Max)] : [],
            clusters,
            pageClusterRanges:
            [
                (0u, (ushort)1, (ushort)(ClodAssetLoader.PageFlagPinnedRoot | (compressPages ? ClodAssetLoader.PageFlagCompressed : 0)), 1u),
                (1u, (ushort)1, (ushort)(compressPages ? ClodAssetLoader.PageFlagCompressed : 0), 0u),
            ],
            pagePayloads: [page0, page1]);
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

        // Encode oct normal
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

        // Header (64B)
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

        // PageTable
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

        // ClusterTable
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

        // TileBoundsTable (v3)
        if (version == 3)
        {
            for (var i = 0; i < tileBounds.Length; i++)
            {
                var ts = s.Slice(tileTableOffset + i * ClodAssetLoader.TileBoundsEntryBytes, ClodAssetLoader.TileBoundsEntryBytes);
                WriteVec3(ts.Slice(0, 12), tileBounds[i].BoundsMin);
                WriteVec3(ts.Slice(16, 12), tileBounds[i].BoundsMax);
            }
        }

        // Payloads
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
}
