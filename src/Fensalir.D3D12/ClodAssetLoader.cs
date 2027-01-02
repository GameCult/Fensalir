using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using Microsoft.Win32.SafeHandles;

namespace Fensalir.D3D12;

/// <summary>
/// Pure-C# reader, screen-error DAG cut selector, resident-fallback cut selector,
/// zero-copy page slicer, and CPU vertex decoder for <c>.clod</c> v1/v2/v3 cluster-LOD assets.
/// </summary>
public sealed class ClodAsset : IDisposable
{
    private readonly ClodPageDesc[] pages;
    private readonly ClodPageBounds[] pageBounds;
    private readonly ClodCluster[] clusters;
    private readonly ClodTileBounds[] tileBounds;
    private readonly byte[][] pinnedPages;
    private readonly string? sourcePath;
    private readonly byte[]? retainedFileBytes;
    private readonly DagGroup[] groupsTopDown;
    private readonly uint[] clusterParentGroupIdx;
    private readonly uint[] clusterOwnGroupIdx;
    private readonly object fileHandleSync = new();
    private SafeFileHandle? fileHandle;
    private int activeFileReads;
    private bool disposed;

    internal readonly struct DagGroup
    {
        public readonly byte ParentLodLevel;
        public readonly Vector3 SphereCenter;
        public readonly float SphereRadius;
        public readonly float Error;
        public readonly int[] Parents;
        public readonly int[] Children;

        public DagGroup(
            byte parentLodLevel,
            Vector3 sphereCenter,
            float sphereRadius,
            float error,
            int[] parents,
            int[] children)
        {
            ParentLodLevel = parentLodLevel;
            SphereCenter = sphereCenter;
            SphereRadius = sphereRadius;
            Error = error;
            Parents = parents;
            Children = children;
        }
    }

    internal ClodAsset(
        ClodHeader header,
        ClodPageDesc[] pages,
        ClodPageBounds[] pageBounds,
        ClodCluster[] clusters,
        ClodTileBounds[] tileBounds,
        byte[][] pinnedPages,
        string? sourcePath,
        byte[]? retainedFileBytes,
        DagGroup[] groupsTopDown,
        uint[] clusterParentGroupIdx,
        uint[] clusterOwnGroupIdx)
    {
        Header = header;
        this.pages = pages;
        this.pageBounds = pageBounds;
        this.clusters = clusters;
        this.tileBounds = tileBounds;
        this.pinnedPages = pinnedPages;
        this.sourcePath = sourcePath;
        this.retainedFileBytes = retainedFileBytes;
        this.groupsTopDown = groupsTopDown;
        this.clusterParentGroupIdx = clusterParentGroupIdx;
        this.clusterOwnGroupIdx = clusterOwnGroupIdx;
    }

    public ClodHeader Header { get; }
    public ReadOnlySpan<ClodPageDesc> Pages => pages;
    public ReadOnlySpan<ClodPageBounds> PageBounds => pageBounds;
    public ReadOnlySpan<ClodCluster> Clusters => clusters;
    public ReadOnlySpan<ClodTileBounds> TileBounds => tileBounds;
    public int PageCount => pages.Length;
    public int ClusterCount => clusters.Length;
    public int PinnedPageCount => pinnedPages.Length;
    public int DagGroupCount => groupsTopDown.Length;
    public int PageBitsetWordCount => Math.Max(1, (pages.Length + 31) >> 5);
    public int GroupBitsetWordCount => Math.Max(1, (groupsTopDown.Length + 31) >> 5);
    public ReadOnlySpan<uint> ClusterParentGroupIndices => clusterParentGroupIdx;
    public ReadOnlySpan<uint> ClusterOwnGroupIndices => clusterOwnGroupIdx;
    public string? SourcePath => sourcePath;
    public bool CanReadPages => sourcePath is not null || retainedFileBytes is not null;

    public ref readonly ClodPageDesc GetPageDesc(int pageId) => ref pages[pageId];
    public ref readonly ClodPageBounds GetPageBounds(int pageId) => ref pageBounds[pageId];
    public float GetPageDistanceToCamera(int pageId, Vector3 camPos) => pageBounds[pageId].DistanceToCamera(camPos);
    public ref readonly ClodCluster GetCluster(int clusterIndex) => ref clusters[clusterIndex];

    public ReadOnlySpan<byte> GetPinnedPageBytes(ushort pageId)
    {
        if (pageId >= pinnedPages.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pageId),
                $"Page {pageId} is not a pinned root page (PinnedPageCount={pinnedPages.Length}).");
        }
        return pinnedPages[pageId];
    }

    public byte[] ReadPage(ushort pageId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
        if (pageId >= pages.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId));
        }
        if (pageId < pinnedPages.Length)
        {
            return pinnedPages[pageId];
        }
        if (retainedFileBytes is not null)
        {
            return ClodAssetLoader.ReadAndVerifyPage(retainedFileBytes.AsSpan(), in pages[pageId], pageId, "<memory>");
        }
        if (sourcePath is not null)
        {
            var handle = AcquireFileHandleRead();
            try
            {
                return ClodAssetLoader.ReadAndVerifyPage(handle, in pages[pageId], pageId, sourcePath);
            }
            finally
            {
                ReleaseFileHandleRead();
            }
        }
        throw new InvalidOperationException("Asset was opened from a non-retained stream; use ReadPage(Stream, ushort).");
    }

    private SafeFileHandle AcquireFileHandleRead()
    {
        lock (fileHandleSync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (fileHandle is null || fileHandle.IsClosed)
            {
                fileHandle = File.OpenHandle(
                    sourcePath!,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    FileOptions.RandomAccess);
            }
            activeFileReads++;
            return fileHandle;
        }
    }

    private void ReleaseFileHandleRead()
    {
        lock (fileHandleSync)
        {
            activeFileReads--;
            if (activeFileReads == 0 && disposed)
            {
                Monitor.PulseAll(fileHandleSync);
            }
        }
    }

    public void Dispose()
    {
        lock (fileHandleSync)
        {
            if (disposed)
            {
                return;
            }
            Volatile.Write(ref disposed, true);
            while (activeFileReads > 0)
            {
                Monitor.Wait(fileHandleSync);
            }
            fileHandle?.Dispose();
            fileHandle = null;
        }
    }

    public byte[] ReadPage(Stream stream, ushort pageId, string sourceName = "<stream>")
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (pageId >= pages.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId));
        }
        if (pageId < pinnedPages.Length)
        {
            return pinnedPages[pageId];
        }
        return ClodAssetLoader.ReadAndVerifyPage(stream, in pages[pageId], pageId, sourceName);
    }

    public void SelectScreenErrorCut(
        Vector3 camPos,
        float pxPerMeterAtUnitDist,
        float maxScreenErrorPx,
        List<int> outClusters,
        float nearPlaneM = 0.05f)
    {
        ArgumentNullException.ThrowIfNull(outClusters);
        outClusters.Clear();

        for (var i = 0; i < clusters.Length; i++)
        {
            ref readonly var c = ref clusters[i];
            if (ClodAssetLoader.ProjectSphereErrorPx(c.SphereCenter, c.SphereRadius, c.Error, camPos, pxPerMeterAtUnitDist, nearPlaneM) > maxScreenErrorPx)
            {
                continue;
            }
            if (c.IsRoot || ClodAssetLoader.ProjectSphereErrorPx(c.ParentSphereCenter, c.ParentSphereRadius, c.ParentError, camPos, pxPerMeterAtUnitDist, nearPlaneM) > maxScreenErrorPx)
            {
                outClusters.Add(i);
            }
        }
    }

    public void SelectResidentCut(
        Vector3 camPos,
        float pxPerMeterAtUnitDist,
        float maxScreenErrorPx,
        Func<ushort, bool> isPageResident,
        List<int> outClusters,
        List<ushort> outMissingPages,
        float nearPlaneM = 0.05f,
        ReadOnlySpan<Vector4> frustumPlanes = default,
        List<ushort>? outRequiredPrefixPages = null,
        float maxRefineDistM = float.PositiveInfinity)
    {
        ArgumentNullException.ThrowIfNull(isPageResident);
        ArgumentNullException.ThrowIfNull(outClusters);
        ArgumentNullException.ThrowIfNull(outMissingPages);

        outClusters.Clear();
        outMissingPages.Clear();
        outRequiredPrefixPages?.Clear();

        var useFrustum = frustumPlanes.Length > 0;
        var useMaxDist = float.IsFinite(maxRefineDistM);
        var active = ArrayPool<bool>.Shared.Rent(clusters.Length);
        var missingMarked = ArrayPool<bool>.Shared.Rent(pages.Length);
        var missingMinDistSq = ArrayPool<float>.Shared.Rent(pages.Length);
        var prefixMarked = outRequiredPrefixPages is not null ? ArrayPool<bool>.Shared.Rent(pages.Length) : null;
        try
        {
            Array.Clear(active, 0, clusters.Length);
            Array.Clear(missingMarked, 0, pages.Length);
            Array.Fill(missingMinDistSq, float.PositiveInfinity, 0, pages.Length);
            if (prefixMarked is not null)
            {
                Array.Clear(prefixMarked, 0, pages.Length);
            }

            for (var i = 0; i < clusters.Length; i++)
            {
                if (clusters[i].IsRoot)
                {
                    active[i] = true;
                    if (prefixMarked is not null)
                    {
                        var rPid = clusters[i].PageId;
                        if (!prefixMarked[rPid])
                        {
                            prefixMarked[rPid] = true;
                            outRequiredPrefixPages!.Add(rPid);
                        }
                    }
                }
            }

            for (var gi = 0; gi < groupsTopDown.Length; gi++)
            {
                ref readonly var g = ref groupsTopDown[gi];

                var allParentsActive = true;
                for (var pi = 0; pi < g.Parents.Length; pi++)
                {
                    if (!active[g.Parents[pi]])
                    {
                        allParentsActive = false;
                        break;
                    }
                }
                if (!allParentsActive)
                {
                    continue;
                }

                if (useFrustum && !ClodAssetLoader.IsSphereInFrustum(g.SphereCenter, g.SphereRadius, frustumPlanes))
                {
                    continue;
                }

                var dVec = g.SphereCenter - camPos;
                var gDist = MathF.Max(0f, dVec.Length() - g.SphereRadius);
                if (useMaxDist && gDist > maxRefineDistM)
                {
                    continue;
                }

                var projErr = ClodAssetLoader.ProjectSphereErrorPx(g.SphereCenter, g.SphereRadius, g.Error, camPos, pxPerMeterAtUnitDist, nearPlaneM);
                if (projErr <= maxScreenErrorPx)
                {
                    continue;
                }

                var gDistSq = gDist * gDist;

                var allChildrenResident = true;
                for (var ci = 0; ci < g.Children.Length; ci++)
                {
                    var pid = clusters[g.Children[ci]].PageId;
                    if (!isPageResident(pid))
                    {
                        allChildrenResident = false;
                        if (gDistSq < missingMinDistSq[pid])
                        {
                            missingMinDistSq[pid] = gDistSq;
                        }
                        if (!missingMarked[pid])
                        {
                            missingMarked[pid] = true;
                            outMissingPages.Add(pid);
                        }
                    }
                }

                if (!allChildrenResident)
                {
                    continue;
                }

                for (var pi = 0; pi < g.Parents.Length; pi++)
                {
                    active[g.Parents[pi]] = false;
                }
                for (var ci = 0; ci < g.Children.Length; ci++)
                {
                    var cIdx = g.Children[ci];
                    active[cIdx] = true;
                    if (prefixMarked is not null)
                    {
                        var cPid = clusters[cIdx].PageId;
                        if (!prefixMarked[cPid])
                        {
                            prefixMarked[cPid] = true;
                            outRequiredPrefixPages!.Add(cPid);
                        }
                    }
                }
            }

            if (outMissingPages.Count > 1)
            {
                outMissingPages.Sort((a, b) =>
                {
                    var cmp = missingMinDistSq[a].CompareTo(missingMinDistSq[b]);
                    return cmp != 0 ? cmp : a.CompareTo(b);
                });
            }

            for (var i = 0; i < clusters.Length; i++)
            {
                if (active[i])
                {
                    outClusters.Add(i);
                }
            }
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(active);
            ArrayPool<bool>.Shared.Return(missingMarked);
            ArrayPool<float>.Shared.Return(missingMinDistSq);
            if (prefixMarked is not null)
            {
                ArrayPool<bool>.Shared.Return(prefixMarked);
            }
        }
    }

    public void GetClusterRawSlices(
        ReadOnlySpan<byte> pageBytes,
        in ClodCluster c,
        out ReadOnlySpan<byte> rawVerts,
        out ReadOnlySpan<byte> rawTrisU8)
    {
        var vOff = c.PageDataOffset;
        var vLen = c.VertexCount * Header.VertexStride;
        var iOff = vOff + vLen;
        var iLen = c.TriangleCount * 3;
        if (iOff + iLen > pageBytes.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(c), "Cluster raw slice exceeds page buffer length.");
        }
        rawVerts = pageBytes.Slice(vOff, vLen);
        rawTrisU8 = pageBytes.Slice(iOff, iLen);
    }

    public void DecodeCluster16(
        ReadOnlySpan<byte> pageBytes,
        in ClodCluster c,
        Span<ClodDecodedVertex16> outVerts,
        Span<byte> outTris)
    {
        if (Header.VertexStride != ClodAssetLoader.Vertex16Stride)
        {
            throw new InvalidOperationException(
                $"DecodeCluster16 requires VertexStride == {ClodAssetLoader.Vertex16Stride} (got {Header.VertexStride}); use DecodeCluster24.");
        }
        if (outVerts.Length < c.VertexCount)
        {
            throw new ArgumentException($"outVerts length {outVerts.Length} < VertexCount {c.VertexCount}.", nameof(outVerts));
        }
        var idxCount = c.TriangleCount * 3;
        if (outTris.Length < idxCount)
        {
            throw new ArgumentException($"outTris length {outTris.Length} < IndexCount {idxCount}.", nameof(outTris));
        }

        GetClusterRawSlices(pageBytes, in c, out var rawVerts, out var rawTris);

        Vector3 bMin;
        Vector3 bSpan;
        if (Header.Version == ClodAssetLoader.FormatVersion3)
        {
            ref readonly var tb = ref tileBounds[c.MaterialId];
            bMin = tb.BoundsMin;
            bSpan = tb.BoundsMax - tb.BoundsMin;
        }
        else
        {
            bMin = Header.BoundsMin;
            bSpan = Header.BoundsMax - Header.BoundsMin;
        }
        const float invU16 = 1f / 65535f;

        for (var i = 0; i < c.VertexCount; i++)
        {
            var v = rawVerts.Slice(i * ClodAssetLoader.Vertex16Stride, ClodAssetLoader.Vertex16Stride);
            var qx = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(0, 2));
            var qy = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(2, 2));
            var qz = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(4, 2));
            var octX = unchecked((sbyte)v[6]);
            var octY = unchecked((sbyte)v[7]);
            var hu = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(8, 2));
            var hv = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(10, 2));

            var pos = new Vector3(
                bMin.X + qx * invU16 * bSpan.X,
                bMin.Y + qy * invU16 * bSpan.Y,
                bMin.Z + qz * invU16 * bSpan.Z);
            var nrm = ClodAssetLoader.DecodeOctNormal(octX, octY);
            var uv = new Vector2(
                (float)BitConverter.UInt16BitsToHalf(hu),
                (float)BitConverter.UInt16BitsToHalf(hv));

            outVerts[i] = new ClodDecodedVertex16(pos, nrm, uv, v[12], v[13], v[14], v[15]);
        }

        for (var i = 0; i < rawTris.Length; i++)
        {
            var idx = rawTris[i];
            if (idx >= c.VertexCount)
            {
                throw new InvalidDataException($"CLOD cluster local triangle index {idx} >= VertexCount {c.VertexCount}.");
            }
            outTris[i] = idx;
        }
    }

    public void DecodeCluster24(
        ReadOnlySpan<byte> pageBytes,
        in ClodCluster c,
        Span<ClodDecodedVertex24> outVerts,
        Span<byte> outTris)
    {
        if (Header.VertexStride != ClodAssetLoader.Vertex24Stride)
        {
            throw new InvalidOperationException(
                $"DecodeCluster24 requires VertexStride == {ClodAssetLoader.Vertex24Stride} (got {Header.VertexStride}); use DecodeCluster16.");
        }
        if (outVerts.Length < c.VertexCount)
        {
            throw new ArgumentException($"outVerts length {outVerts.Length} < VertexCount {c.VertexCount}.", nameof(outVerts));
        }
        var idxCount = c.TriangleCount * 3;
        if (outTris.Length < idxCount)
        {
            throw new ArgumentException($"outTris length {outTris.Length} < IndexCount {idxCount}.", nameof(outTris));
        }

        GetClusterRawSlices(pageBytes, in c, out var rawVerts, out var rawTris);

        Vector3 bMin;
        Vector3 bSpan;
        if (Header.Version == ClodAssetLoader.FormatVersion3)
        {
            ref readonly var tb = ref tileBounds[c.MaterialId];
            bMin = tb.BoundsMin;
            bSpan = tb.BoundsMax - tb.BoundsMin;
        }
        else
        {
            bMin = Header.BoundsMin;
            bSpan = Header.BoundsMax - Header.BoundsMin;
        }
        const float invU16 = 1f / 65535f;

        for (var i = 0; i < c.VertexCount; i++)
        {
            var v = rawVerts.Slice(i * ClodAssetLoader.Vertex24Stride, ClodAssetLoader.Vertex24Stride);
            var qx = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(0, 2));
            var qy = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(2, 2));
            var qz = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(4, 2));
            var octX = unchecked((sbyte)v[6]);
            var octY = unchecked((sbyte)v[7]);
            var hu = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(8, 2));
            var hv = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(10, 2));
            var zoneIndex = v[12];
            var palRaw = v[13];
            var edgeWearAo = v[14];
            var localSlot = v[15];
            var buildingId = BinaryPrimitives.ReadUInt32LittleEndian(v.Slice(16, 4));
            var packedRoofRgb555 = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(20, 2));
            var reserved = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(22, 2));

            var pos = new Vector3(
                bMin.X + qx * invU16 * bSpan.X,
                bMin.Y + qy * invU16 * bSpan.Y,
                bMin.Z + qz * invU16 * bSpan.Z);
            var nrm = ClodAssetLoader.DecodeOctNormal(octX, octY);
            var uv = new Vector2(
                (float)BitConverter.UInt16BitsToHalf(hu),
                (float)BitConverter.UInt16BitsToHalf(hv));

            outVerts[i] = new ClodDecodedVertex24(
                pos, nrm, uv,
                zoneIndex, palRaw, edgeWearAo, localSlot,
                buildingId, packedRoofRgb555, reserved);
        }

        for (var i = 0; i < rawTris.Length; i++)
        {
            var idx = rawTris[i];
            if (idx >= c.VertexCount)
            {
                throw new InvalidDataException($"CLOD cluster local triangle index {idx} >= VertexCount {c.VertexCount}.");
            }
            outTris[i] = idx;
        }
    }

    public void ComputePrefixResidentGroups(ReadOnlySpan<bool> pageResident, Span<uint> outGroupResidentBitset)
    {
        if (pageResident.Length < pages.Length)
        {
            throw new ArgumentException($"pageResident length ({pageResident.Length}) < PageCount ({pages.Length}).", nameof(pageResident));
        }
        var requiredWords = GroupBitsetWordCount;
        if (outGroupResidentBitset.Length < requiredWords)
        {
            throw new ArgumentException($"outGroupResidentBitset length ({outGroupResidentBitset.Length}) < GroupBitsetWordCount ({requiredWords}).", nameof(outGroupResidentBitset));
        }

        outGroupResidentBitset.Clear();
        if (groupsTopDown.Length == 0)
        {
            return;
        }

        var clusterReachable = ArrayPool<bool>.Shared.Rent(clusters.Length);
        try
        {
            Array.Clear(clusterReachable, 0, clusters.Length);
            for (var i = 0; i < clusters.Length; i++)
            {
                if (clusters[i].IsRoot && pageResident[clusters[i].PageId])
                {
                    clusterReachable[i] = true;
                }
            }

            for (var gi = 0; gi < groupsTopDown.Length; gi++)
            {
                ref readonly var g = ref groupsTopDown[gi];

                var allParentsReachable = true;
                for (var pi = 0; pi < g.Parents.Length; pi++)
                {
                    if (!clusterReachable[g.Parents[pi]])
                    {
                        allParentsReachable = false;
                        break;
                    }
                }
                if (!allParentsReachable)
                {
                    continue;
                }

                var allChildrenResident = true;
                for (var ci = 0; ci < g.Children.Length; ci++)
                {
                    if (!pageResident[clusters[g.Children[ci]].PageId])
                    {
                        allChildrenResident = false;
                        break;
                    }
                }
                if (!allChildrenResident)
                {
                    continue;
                }

                outGroupResidentBitset[gi >> 5] |= 1u << (gi & 31);
                for (var ci = 0; ci < g.Children.Length; ci++)
                {
                    clusterReachable[g.Children[ci]] = true;
                }
            }
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(clusterReachable);
        }
    }

    public void ExpandUsedPagesWithAncestors(ReadOnlySpan<uint> usedPageMask, Span<uint> outExpandedPageMask)
    {
        var requiredWords = PageBitsetWordCount;
        if (outExpandedPageMask.Length < requiredWords)
        {
            throw new ArgumentException($"outExpandedPageMask length ({outExpandedPageMask.Length}) < PageBitsetWordCount ({requiredWords}).", nameof(outExpandedPageMask));
        }
        outExpandedPageMask.Clear();
        var copyWords = Math.Min(requiredWords, usedPageMask.Length);
        usedPageMask.Slice(0, copyWords).CopyTo(outExpandedPageMask);

        if (groupsTopDown.Length == 0)
        {
            return;
        }

        for (var gi = groupsTopDown.Length - 1; gi >= 0; gi--)
        {
            ref readonly var g = ref groupsTopDown[gi];
            var anyChildUsed = false;
            for (var ci = 0; ci < g.Children.Length; ci++)
            {
                var cPid = clusters[g.Children[ci]].PageId;
                if (((outExpandedPageMask[cPid >> 5] >> (cPid & 31)) & 1u) != 0u)
                {
                    anyChildUsed = true;
                    break;
                }
            }
            if (!anyChildUsed)
            {
                continue;
            }
            for (var ci = 0; ci < g.Children.Length; ci++)
            {
                var cPid = clusters[g.Children[ci]].PageId;
                outExpandedPageMask[cPid >> 5] |= 1u << (cPid & 31);
            }
            for (var pi = 0; pi < g.Parents.Length; pi++)
            {
                var pPid = clusters[g.Parents[pi]].PageId;
                outExpandedPageMask[pPid >> 5] |= 1u << (pPid & 31);
            }
        }
    }

    public void CollectMissingPagesForRequestedGroups(
        ReadOnlySpan<uint> requestedGroupBitset,
        ReadOnlySpan<bool> pageResident,
        List<ushort> outMissingPages)
    {
        ArgumentNullException.ThrowIfNull(outMissingPages);
        if (pageResident.Length < pages.Length)
        {
            throw new ArgumentException($"pageResident length ({pageResident.Length}) < PageCount ({pages.Length}).", nameof(pageResident));
        }

        outMissingPages.Clear();
        if (groupsTopDown.Length == 0 || requestedGroupBitset.Length == 0)
        {
            return;
        }

        var missingMarked = ArrayPool<bool>.Shared.Rent(pages.Length);
        try
        {
            Array.Clear(missingMarked, 0, pages.Length);
            var wordCount = Math.Min(requestedGroupBitset.Length, GroupBitsetWordCount);
            for (var w = 0; w < wordCount; w++)
            {
                var bits = requestedGroupBitset[w];
                while (bits != 0u)
                {
                    var bit = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1u;
                    var gi = (w << 5) | bit;
                    if (gi >= groupsTopDown.Length)
                    {
                        break;
                    }

                    var children = groupsTopDown[gi].Children;
                    for (var ci = 0; ci < children.Length; ci++)
                    {
                        var pid = clusters[children[ci]].PageId;
                        if (!pageResident[pid] && !missingMarked[pid])
                        {
                            missingMarked[pid] = true;
                            outMissingPages.Add(pid);
                        }
                    }
                }
            }
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(missingMarked);
        }
    }
}

public static class ClodAssetLoader
{
    public const uint Magic = 0x444F4C43u;
    public const uint FormatVersion = 1u;
    public const uint FormatVersion2 = 2u;
    public const uint FormatVersion3 = 3u;
    public const int HeaderBytes = 64;
    public const int PageEntryBytes = 32;
    public const int ClusterEntryBytes = 48;
    public const int TileBoundsEntryBytes = 32;
    public const int Vertex16Stride = 16;
    public const int Vertex24Stride = 24;

    public const uint FlagZlibPages = 1u << 0;
    public const uint FlagSourceWindingCcw = 1u << 2;

    public const ushort PageFlagPinnedRoot = 0x0001;
    public const ushort PageFlagCompressed = 0x0002;
    public const uint InvalidGroupIndex = 0xFFFFFFFFu;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private readonly struct DagGroupKey : IEquatable<DagGroupKey>
    {
        public readonly byte MaterialId;
        public readonly byte ParentLodLevel;
        public readonly int Cx;
        public readonly int Cy;
        public readonly int Cz;
        public readonly int R;
        public readonly int Err;

        public DagGroupKey(byte materialId, byte parentLodLevel, Vector3 center, float radius, float error)
        {
            MaterialId = materialId;
            ParentLodLevel = parentLodLevel;
            Cx = CanonicalFloatBits(center.X);
            Cy = CanonicalFloatBits(center.Y);
            Cz = CanonicalFloatBits(center.Z);
            R = CanonicalFloatBits(radius);
            Err = CanonicalFloatBits(error);
        }

        private static int CanonicalFloatBits(float v) =>
            BitConverter.SingleToInt32Bits(v == 0f ? 0f : v);

        public bool Equals(DagGroupKey other) =>
            MaterialId == other.MaterialId &&
            ParentLodLevel == other.ParentLodLevel &&
            Cx == other.Cx &&
            Cy == other.Cy &&
            Cz == other.Cz &&
            R == other.R &&
            Err == other.Err;

        public override bool Equals(object? obj) => obj is DagGroupKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(MaterialId, ParentLodLevel, Cx, Cy, Cz, R, Err);
    }

    public static ClodAsset Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path must be non-empty.", nameof(path));
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return OpenInternal(fs, path, retainAllBytes: false, isFileBacked: true);
    }

    public static ClodAsset Open(Stream stream, string sourceName = "<stream>", bool retainBytesForPaging = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return OpenInternal(stream, sourceName, retainAllBytes: retainBytesForPaging, isFileBacked: false);
    }

    public static float ProjectSphereErrorPx(
        Vector3 sphereCenter,
        float sphereRadius,
        float error,
        Vector3 camPos,
        float pxPerMeterAtUnitDist,
        float nearPlaneM = 0.05f)
    {
        if (error <= 0f)
        {
            return 0f;
        }
        if (float.IsPositiveInfinity(error))
        {
            return float.PositiveInfinity;
        }
        var dist = Vector3.Distance(camPos, sphereCenter) - sphereRadius;
        var denom = MathF.Max(dist, nearPlaneM);
        return (error / denom) * pxPerMeterAtUnitDist;
    }

    public static bool IsSphereInFrustum(Vector3 center, float radius, ReadOnlySpan<Vector4> frustumPlanes)
    {
        for (var i = 0; i < frustumPlanes.Length; i++)
        {
            var p = frustumPlanes[i];
            if (p.X * center.X + p.Y * center.Y + p.Z * center.Z + p.W < -radius)
            {
                return false;
            }
        }
        return true;
    }

    public static Vector3 DecodeOctNormal(sbyte qx, sbyte qy)
    {
        var ox = Math.Clamp(qx / 127f, -1f, 1f);
        var oy = Math.Clamp(qy / 127f, -1f, 1f);
        var nz = 1f - MathF.Abs(ox) - MathF.Abs(oy);
        if (nz < 0f)
        {
            var oldOx = ox;
            ox = (1f - MathF.Abs(oy)) * (oldOx >= 0f ? 1f : -1f);
            oy = (1f - MathF.Abs(oldOx)) * (oy >= 0f ? 1f : -1f);
        }
        var n = new Vector3(ox, oy, nz);
        var len = n.Length();
        return len > 1e-6f ? n / len : Vector3.UnitY;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        for (var i = 0; i < data.Length; i++)
        {
            crc = Crc32Table[(crc ^ data[i]) & 0xFFu] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFu;
    }

    private static ClodAsset OpenInternal(Stream stream, string sourceName, bool retainAllBytes, bool isFileBacked)
    {
        if (!stream.CanRead)
        {
            throw new InvalidDataException($"Stream '{sourceName}' is not readable.");
        }

        byte[]? retained = null;
        var src = stream;
        long fileLength;

        if (retainAllBytes || !stream.CanSeek)
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            retained = ms.ToArray();
            src = new MemoryStream(retained, writable: false);
            fileLength = retained.Length;
        }
        else
        {
            src.Position = 0;
            fileLength = src.Length;
        }

        try
        {
            if (fileLength < HeaderBytes)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' too small ({fileLength} bytes).");
            }

            Span<byte> hdrBuf = stackalloc byte[HeaderBytes];
            ReadExact(src, hdrBuf, sourceName);

            var magic = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(0, 4));
            if (magic != Magic)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' invalid magic 0x{magic:X8}.");
            }

            var version = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(4, 4));
            if (version is not (FormatVersion or FormatVersion2 or FormatVersion3))
            {
                throw new InvalidDataException($"CLOD '{sourceName}' unsupported version {version}.");
            }

            var flags = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(8, 4));
            var clusterCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(12, 4));
            var pageCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(16, 4));
            var pinnedPageCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(20, 4));
            var pageMaxBytes = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(24, 4));
            var maxClusterVerts = BinaryPrimitives.ReadUInt16LittleEndian(hdrBuf.Slice(28, 2));
            var maxClusterTris = BinaryPrimitives.ReadUInt16LittleEndian(hdrBuf.Slice(30, 2));
            var boundsMin = ReadVec3(hdrBuf.Slice(32, 12));
            var boundsMax = ReadVec3(hdrBuf.Slice(44, 12));
            var rootClusterCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(56, 4));
            var maxLodLevel = hdrBuf[60];
            var vertexStride = version == FormatVersion ? (byte)Vertex16Stride : hdrBuf[61];
            var materialCount = BinaryPrimitives.ReadUInt16LittleEndian(hdrBuf.Slice(62, 2));

            if (version == FormatVersion3)
            {
                if (vertexStride != Vertex24Stride)
                {
                    throw new InvalidDataException($"CLOD v3 '{sourceName}' requires VertexStride {Vertex24Stride} (got {vertexStride}).");
                }
                if (materialCount == 0 || materialCount > 256)
                {
                    throw new InvalidDataException($"CLOD v3 '{sourceName}' invalid TileBounds count {materialCount} (expected 1..256).");
                }
            }
            else if (vertexStride != Vertex16Stride && vertexStride != Vertex24Stride)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' unsupported VertexStride {vertexStride}.");
            }

            if (clusterCountU == 0 || clusterCountU > int.MaxValue / ClusterEntryBytes)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' invalid ClusterCount {clusterCountU}.");
            }
            if (pageCountU == 0 || pageCountU > 65535u)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' invalid PageCount {pageCountU}.");
            }
            if (pinnedPageCountU == 0 || pinnedPageCountU > pageCountU)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' invalid PinnedPageCount {pinnedPageCountU} (PageCount={pageCountU}).");
            }
            if (pageMaxBytes == 0 || pageMaxBytes > 65536u)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' invalid PageMaxBytes {pageMaxBytes}.");
            }
            if (maxClusterVerts == 0 || maxClusterVerts > 64 || maxClusterTris == 0 || maxClusterTris > 124)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' invalid cluster limits ({maxClusterVerts}v, {maxClusterTris}t).");
            }
            if (rootClusterCountU == 0 || rootClusterCountU > clusterCountU)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' invalid RootClusterCount {rootClusterCountU}.");
            }
            if (!IsFiniteVec3(boundsMin) || !IsFiniteVec3(boundsMax) ||
                !IsFiniteVec3(boundsMax - boundsMin) ||
                boundsMin.X > boundsMax.X || boundsMin.Y > boundsMax.Y || boundsMin.Z > boundsMax.Z)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' invalid bounds {boundsMin}..{boundsMax}.");
            }

            var pageTableBytes = (long)pageCountU * PageEntryBytes;
            var clusterTableBytes = (long)clusterCountU * ClusterEntryBytes;
            var tileTableBytes = version == FormatVersion3 ? (long)materialCount * TileBoundsEntryBytes : 0L;
            var tablesEnd = HeaderBytes + pageTableBytes + clusterTableBytes + tileTableBytes;
            if (tablesEnd > fileLength)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' truncated tables ({tablesEnd} > {fileLength}).");
            }

            var header = new ClodHeader(
                magic, version, flags,
                clusterCountU, pageCountU, pinnedPageCountU,
                pageMaxBytes, maxClusterVerts, maxClusterTris,
                boundsMin, boundsMax,
                rootClusterCountU, maxLodLevel, vertexStride, materialCount);

            var ptBuf = new byte[pageTableBytes];
            ReadExact(src, ptBuf, sourceName);
            var pages = new ClodPageDesc[pageCountU];
            for (var i = 0; i < pages.Length; i++)
            {
                var s = ptBuf.AsSpan(i * PageEntryBytes, PageEntryBytes);
                var fileOffset = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(0, 8));
                var compBytes = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(8, 4));
                var uncompBytes = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(12, 4));
                var firstCluster = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(16, 4));
                var cCount = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(20, 2));
                var pFlags = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(22, 2));
                var crc32 = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(24, 4));
                var maxLodInPage = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(28, 4));

                var isPinned = (pFlags & PageFlagPinnedRoot) != 0;
                var isComp = (pFlags & PageFlagCompressed) != 0;

                if (i < pinnedPageCountU && !isPinned)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' pinned page {i} missing PINNED_ROOT flag.");
                }
                if (i >= pinnedPageCountU && isPinned)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' non-pinned page {i} has PINNED_ROOT flag.");
                }
                if (uncompBytes == 0 || uncompBytes > pageMaxBytes)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' page {i} invalid UncompressedBytes {uncompBytes}.");
                }
                if (compBytes == 0 || compBytes > (uint)int.MaxValue || (!isComp && compBytes != uncompBytes))
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' page {i} invalid CompressedBytes {compBytes}.");
                }
                if (fileOffset < (ulong)tablesEnd || fileOffset > (ulong)fileLength || compBytes > (ulong)fileLength - fileOffset)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' page {i} payload out of file bounds.");
                }
                if ((ulong)firstCluster + cCount > clusterCountU)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' page {i} cluster range out of bounds.");
                }

                pages[i] = new ClodPageDesc(fileOffset, compBytes, uncompBytes, firstCluster, cCount, pFlags, crc32, maxLodInPage);
            }

            var ctBuf = new byte[clusterTableBytes];
            ReadExact(src, ctBuf, sourceName);
            var clusters = new ClodCluster[clusterCountU];
            uint countedRoots = 0;

            for (var i = 0; i < clusters.Length; i++)
            {
                var s = ctBuf.AsSpan(i * ClusterEntryBytes, ClusterEntryBytes);
                var center = ReadVec3(s.Slice(0, 12));
                var radius = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(12, 4));
                var error = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(16, 4));
                var parentError = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(20, 4));
                var pCenter = ReadVec3(s.Slice(24, 12));
                var pRadius = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(36, 4));
                var pageId = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(40, 2));
                var pageOff = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(42, 2));
                var vCnt = s[44];
                var tCnt = s[45];
                var lod = s[46];
                var matId = s[47];

                if (!IsFiniteVec3(center) || !float.IsFinite(radius) || radius < 0f ||
                    !IsFiniteVec3(pCenter) || !float.IsFinite(pRadius) || pRadius < 0f)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} has non-finite sphere bounds.");
                }
                if (!float.IsFinite(error) || error < 0f)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} has invalid Error {error}.");
                }
                if (float.IsNaN(parentError) || float.IsNegativeInfinity(parentError) || parentError < error)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} has invalid ParentError {parentError} < Error {error}.");
                }
                if (vCnt == 0 || vCnt > maxClusterVerts || tCnt == 0 || tCnt > maxClusterTris)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} has invalid counts ({vCnt}v, {tCnt}t).");
                }
                if (pageId >= pageCountU)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} PageId {pageId} >= PageCount {pageCountU}.");
                }
                if (version == FormatVersion3 && matId >= materialCount)
                {
                    throw new InvalidDataException($"CLOD v3 '{sourceName}' cluster {i} tileIdx {matId} >= TileBounds count {materialCount}.");
                }
                if ((pageOff & 15) != 0)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} PageDataOffset {pageOff} is not 16-byte aligned.");
                }
                var endOff = pageOff + vCnt * vertexStride + tCnt * 3;
                if (endOff > (int)pages[pageId].UncompressedBytes)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} payload overflows page {pageId}.");
                }

                var isRoot = float.IsPositiveInfinity(parentError);
                if (isRoot)
                {
                    countedRoots++;
                    if (pageId >= pinnedPageCountU)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' root cluster {i} resides in non-pinned page {pageId}.");
                    }
                }

                clusters[i] = new ClodCluster(center, radius, error, parentError, pCenter, pRadius, pageId, pageOff, vCnt, tCnt, lod, matId);
            }

            if (countedRoots != rootClusterCountU)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' root cluster count mismatch ({countedRoots} != {rootClusterCountU}).");
            }

            ClodTileBounds[] tileBounds;
            if (version == FormatVersion3)
            {
                var tbBuf = new byte[tileTableBytes];
                ReadExact(src, tbBuf, sourceName);
                tileBounds = new ClodTileBounds[materialCount];
                for (var i = 0; i < materialCount; i++)
                {
                    var s = tbBuf.AsSpan(i * TileBoundsEntryBytes, TileBoundsEntryBytes);
                    var tMin = ReadVec3(s.Slice(0, 12));
                    var tMax = ReadVec3(s.Slice(16, 12));
                    if (!IsFiniteVec3(tMin) || !IsFiniteVec3(tMax) ||
                        !IsFiniteVec3(tMax - tMin) ||
                        tMin.X > tMax.X || tMin.Y > tMax.Y || tMin.Z > tMax.Z)
                    {
                        throw new InvalidDataException($"CLOD v3 '{sourceName}' invalid TileBounds[{i}] {tMin}..{tMax}.");
                    }
                    tileBounds[i] = new ClodTileBounds(tMin, tMax);
                }
            }
            else
            {
                tileBounds = Array.Empty<ClodTileBounds>();
            }

            var pinnedPages = new byte[pinnedPageCountU][];
            for (var pi = 0; pi < pinnedPages.Length; pi++)
            {
                pinnedPages[pi] = ReadAndVerifyPage(src, in pages[pi], pi, sourceName);
            }

            var groupsTopDown = BuildDagGroups(clusters, out var clusterParentGroupIdx, out var clusterOwnGroupIdx);
            var pageBounds = ComputePageBounds(pages.Length, clusters);

            return new ClodAsset(
                header,
                pages,
                pageBounds,
                clusters,
                tileBounds,
                pinnedPages,
                (isFileBacked && !retainAllBytes) ? sourceName : null,
                retained,
                groupsTopDown,
                clusterParentGroupIdx,
                clusterOwnGroupIdx);
        }
        finally
        {
            if (!ReferenceEquals(src, stream))
            {
                src.Dispose();
            }
        }
    }

    internal static ClodAsset.DagGroup[] BuildDagGroups(
        ClodCluster[] clusters,
        out uint[] clusterParentGroupIdx,
        out uint[] clusterOwnGroupIdx)
    {
        var childrenByKey = new Dictionary<DagGroupKey, List<int>>();
        var parentsByKey = new Dictionary<DagGroupKey, List<int>>();

        for (var i = 0; i < clusters.Length; i++)
        {
            ref readonly var c = ref clusters[i];
            if (!c.IsRoot && c.LodLevel < 255)
            {
                var pKey = new DagGroupKey(c.MaterialId, (byte)(c.LodLevel + 1), c.ParentSphereCenter, c.ParentSphereRadius, c.ParentError);
                if (!childrenByKey.TryGetValue(pKey, out var list))
                {
                    list = new List<int>(16);
                    childrenByKey[pKey] = list;
                }
                list.Add(i);
            }

            if (c.LodLevel > 0)
            {
                var cKey = new DagGroupKey(c.MaterialId, c.LodLevel, c.SphereCenter, c.SphereRadius, c.Error);
                if (!parentsByKey.TryGetValue(cKey, out var list))
                {
                    list = new List<int>(8);
                    parentsByKey[cKey] = list;
                }
                list.Add(i);
            }
        }

        var groups = new List<ClodAsset.DagGroup>(childrenByKey.Count);
        foreach (var kv in childrenByKey)
        {
            if (!parentsByKey.TryGetValue(kv.Key, out var parents) || parents.Count == 0)
            {
                continue;
            }
            ref readonly var sampleParent = ref clusters[parents[0]];
            groups.Add(new ClodAsset.DagGroup(
                kv.Key.ParentLodLevel,
                sampleParent.SphereCenter,
                sampleParent.SphereRadius,
                sampleParent.Error,
                parents.ToArray(),
                kv.Value.ToArray()));
        }

        groups.Sort(static (a, b) =>
        {
            var cmp = b.ParentLodLevel.CompareTo(a.ParentLodLevel);
            return cmp != 0 ? cmp : a.Parents[0].CompareTo(b.Parents[0]);
        });

        var result = groups.ToArray();
        clusterParentGroupIdx = new uint[clusters.Length];
        clusterOwnGroupIdx = new uint[clusters.Length];
        Array.Fill(clusterParentGroupIdx, InvalidGroupIndex);
        Array.Fill(clusterOwnGroupIdx, InvalidGroupIndex);

        for (var gi = 0; gi < result.Length; gi++)
        {
            var gu = (uint)gi;
            var parents = result[gi].Parents;
            for (var pi = 0; pi < parents.Length; pi++)
            {
                clusterOwnGroupIdx[parents[pi]] = gu;
            }
            var children = result[gi].Children;
            for (var ci = 0; ci < children.Length; ci++)
            {
                clusterParentGroupIdx[children[ci]] = gu;
            }
        }

        return result;
    }

    internal static ClodPageBounds[] ComputePageBounds(int pageCount, ClodCluster[] clusters)
    {
        var bounds = new ClodPageBounds[pageCount];
        var minExt = new Vector3[pageCount];
        var maxExt = new Vector3[pageCount];
        var hasCluster = new bool[pageCount];
        var maxRadius = new float[pageCount];

        for (var i = 0; i < clusters.Length; i++)
        {
            ref readonly var c = ref clusters[i];
            int pid = c.PageId;
            var rVec = new Vector3(c.SphereRadius);
            var cMin = c.SphereCenter - rVec;
            var cMax = c.SphereCenter + rVec;
            if (!hasCluster[pid])
            {
                hasCluster[pid] = true;
                minExt[pid] = cMin;
                maxExt[pid] = cMax;
            }
            else
            {
                minExt[pid] = Vector3.Min(minExt[pid], cMin);
                maxExt[pid] = Vector3.Max(maxExt[pid], cMax);
            }
        }

        for (var p = 0; p < pageCount; p++)
        {
            if (hasCluster[p])
            {
                bounds[p] = new ClodPageBounds((minExt[p] + maxExt[p]) * 0.5f, 0f);
            }
        }

        for (var i = 0; i < clusters.Length; i++)
        {
            ref readonly var c = ref clusters[i];
            int pid = c.PageId;
            var r = Vector3.Distance(bounds[pid].SphereCenter, c.SphereCenter) + c.SphereRadius;
            if (r > maxRadius[pid])
            {
                maxRadius[pid] = r;
            }
        }

        for (var p = 0; p < pageCount; p++)
        {
            if (hasCluster[p])
            {
                bounds[p] = new ClodPageBounds(bounds[p].SphereCenter, maxRadius[p]);
            }
        }

        return bounds;
    }

    internal static byte[] ReadAndVerifyPage(Stream src, in ClodPageDesc page, int pageId, string sourceName)
    {
        if (page.CompressedBytes > (uint)int.MaxValue || page.UncompressedBytes > (uint)int.MaxValue)
        {
            throw new InvalidDataException($"CLOD '{sourceName}' page {pageId} byte count exceeds maximum supported size.");
        }
        src.Position = (long)page.FileOffset;
        if (page.IsCompressed)
        {
            var compLen = (int)page.CompressedBytes;
            var comp = ArrayPool<byte>.Shared.Rent(compLen);
            try
            {
                ReadExact(src, comp.AsSpan(0, compLen), sourceName);
                return DecompressAndVerifyPage(comp, compLen, in page, pageId, sourceName);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(comp);
            }
        }

        var raw = new byte[page.UncompressedBytes];
        ReadExact(src, raw, sourceName);
        VerifyPageCrc(raw, in page, pageId, sourceName);
        return raw;
    }

    internal static byte[] ReadAndVerifyPage(ReadOnlySpan<byte> fileBytes, in ClodPageDesc page, int pageId, string sourceName)
    {
        if (page.CompressedBytes > (uint)int.MaxValue || page.UncompressedBytes > (uint)int.MaxValue || page.FileOffset > (ulong)int.MaxValue)
        {
            throw new InvalidDataException($"CLOD '{sourceName}' page {pageId} size/offset exceeds memory bounds.");
        }
        var byteCount = checked((int)page.CompressedBytes);
        var offset = checked((int)page.FileOffset);
        if ((ulong)offset + (ulong)byteCount > (ulong)fileBytes.Length)
        {
            throw new InvalidDataException($"CLOD '{sourceName}' page {pageId} payload out of memory bounds.");
        }

        var slice = fileBytes.Slice(offset, byteCount);
        if (page.IsCompressed)
        {
            var comp = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                slice.CopyTo(comp.AsSpan(0, byteCount));
                return DecompressAndVerifyPage(comp, byteCount, in page, pageId, sourceName);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(comp);
            }
        }

        var raw = slice.ToArray();
        VerifyPageCrc(raw, in page, pageId, sourceName);
        return raw;
    }

    internal static byte[] ReadAndVerifyPage(SafeFileHandle handle, in ClodPageDesc page, int pageId, string sourceName)
    {
        if (page.CompressedBytes > (uint)int.MaxValue || page.UncompressedBytes > (uint)int.MaxValue || page.FileOffset > (ulong)long.MaxValue)
        {
            throw new InvalidDataException($"CLOD '{sourceName}' page {pageId} size/offset exceeds file bounds.");
        }
        var offset = checked((long)page.FileOffset);
        if (page.IsCompressed)
        {
            var compLen = (int)page.CompressedBytes;
            var comp = ArrayPool<byte>.Shared.Rent(compLen);
            try
            {
                ReadExact(handle, comp.AsSpan(0, compLen), offset, sourceName);
                return DecompressAndVerifyPage(comp, compLen, in page, pageId, sourceName);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(comp);
            }
        }

        var raw = new byte[page.UncompressedBytes];
        ReadExact(handle, raw, offset, sourceName);
        VerifyPageCrc(raw, in page, pageId, sourceName);
        return raw;
    }

    private static byte[] DecompressAndVerifyPage(byte[] compBuffer, int compLen, in ClodPageDesc page, int pageId, string sourceName)
    {
        var raw = new byte[page.UncompressedBytes];
        try
        {
            using var ms = new MemoryStream(compBuffer, 0, compLen, writable: false);
            using var zs = new ZLibStream(ms, CompressionMode.Decompress);
            ReadExact(zs, raw, sourceName);
            if (zs.ReadByte() != -1)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' page {pageId} has trailing ZLib bytes.");
            }
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"CLOD '{sourceName}' page {pageId} ZLib decompress failed: {ex.Message}", ex);
        }

        VerifyPageCrc(raw, in page, pageId, sourceName);
        return raw;
    }

    private static void VerifyPageCrc(ReadOnlySpan<byte> raw, in ClodPageDesc page, int pageId, string sourceName)
    {
        var actualCrc = ComputeCrc32(raw);
        if (actualCrc != page.UncompressedCrc32)
        {
            throw new InvalidDataException(
                $"CLOD '{sourceName}' page {pageId} CRC-32 mismatch (expected 0x{page.UncompressedCrc32:X8}, got 0x{actualCrc:X8}).");
        }
    }

    private static Vector3 ReadVec3(ReadOnlySpan<byte> s) =>
        new(
            BinaryPrimitives.ReadSingleLittleEndian(s.Slice(0, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(s.Slice(4, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(s.Slice(8, 4)));

    private static bool IsFiniteVec3(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static void ReadExact(SafeFileHandle handle, Span<byte> dst, long fileOffset, string sourceName)
    {
        var total = 0;
        while (total < dst.Length)
        {
            var n = RandomAccess.Read(handle, dst.Slice(total), fileOffset + total);
            if (n <= 0)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' unexpected EOF at {total}/{dst.Length}.");
            }
            total += n;
        }
    }

    private static void ReadExact(Stream s, Span<byte> dst, string sourceName)
    {
        var total = 0;
        while (total < dst.Length)
        {
            var n = s.Read(dst.Slice(total));
            if (n <= 0)
            {
                throw new InvalidDataException($"CLOD '{sourceName}' unexpected EOF at {total}/{dst.Length}.");
            }
            total += n;
        }
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1u) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }
}
