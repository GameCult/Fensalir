using System.Buffers;
using System.Numerics;

namespace Fensalir.D3D12;

public struct ClusterCacheSlotState
{
    public int AssetId;
    public ushort PageId;
    public bool Occupied;
    public bool Pinned;
    public bool PendingReclaim;
    public ulong LastUsedFrame;
    public Vector3 WorldCenter;
    public float WorldRadius;
}

/// <summary>
/// Pure-C# distance-priority ordering and slot eviction policy for <see cref="ClusterPagePool"/>.
/// Prevents low-ID distant horizon tiles from starving foreground geometry.
/// </summary>
public static class ClusterPageCachePolicy
{
    public const float DistanceEvictionHysteresis = 1.15f;

    private readonly struct PageDistKey : IComparable<PageDistKey>
    {
        public readonly float Distance;
        public readonly ushort PageId;

        public PageDistKey(float distance, ushort pageId)
        {
            Distance = distance;
            PageId = pageId;
        }

        public int CompareTo(PageDistKey other)
        {
            var cmp = Distance.CompareTo(other.Distance);
            return cmp != 0 ? cmp : PageId.CompareTo(other.PageId);
        }
    }

    public static void SortPagesByCameraDistance(
        List<ushort> pages,
        ReadOnlySpan<ClodPageBounds> pageBounds,
        Vector3 camPosLocal)
    {
        if (pages is null || pages.Count <= 1 || pageBounds.Length == 0)
        {
            return;
        }

        var count = pages.Count;
        var keys = ArrayPool<PageDistKey>.Shared.Rent(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                var pid = pages[i];
                var dist = pid < pageBounds.Length
                    ? pageBounds[pid].DistanceToCamera(camPosLocal)
                    : float.PositiveInfinity;
                keys[i] = new PageDistKey(dist, pid);
            }

            Array.Sort(keys, 0, count);

            for (var i = 0; i < count; i++)
            {
                pages[i] = keys[i].PageId;
            }
        }
        finally
        {
            ArrayPool<PageDistKey>.Shared.Return(keys, clearArray: false);
        }
    }

    public static bool SelectEvictionVictim(
        ReadOnlySpan<ClusterCacheSlotState> slots,
        ulong currentFrame,
        int evictionGraceFrames,
        bool hasCamera,
        Vector3 camPosWorld,
        float requestedPageDistWorld,
        out uint outSlot)
    {
        var minGrace = (ulong)Math.Max(0, evictionGraceFrames);

        // 1. Pick the least-recently-used non-pinned, non-pending-reclaim slot respecting the grace window
        //    (tie-broken by farthest world distance to camera when camera position is known).
        var bestStaleSlot = -1;
        var bestStaleFrame = ulong.MaxValue;
        var bestStaleDist = -1f;

        for (var s = 0; s < slots.Length; s++)
        {
            ref readonly var slot = ref slots[s];
            if (!slot.Occupied || slot.Pinned || slot.PendingReclaim)
            {
                continue;
            }

            var age = currentFrame >= slot.LastUsedFrame ? (currentFrame - slot.LastUsedFrame) : 0UL;
            if (age < minGrace || slot.LastUsedFrame >= currentFrame)
            {
                continue;
            }

            var slotDist = 0f;
            if (hasCamera)
            {
                var rawDist = Vector3.Distance(camPosWorld, slot.WorldCenter) - slot.WorldRadius;
                slotDist = float.IsFinite(rawDist) ? MathF.Max(0f, rawDist) : 0f;
            }

            if (bestStaleSlot < 0 ||
                slot.LastUsedFrame < bestStaleFrame ||
                (slot.LastUsedFrame == bestStaleFrame && slotDist > bestStaleDist))
            {
                bestStaleFrame = slot.LastUsedFrame;
                bestStaleDist = slotDist;
                bestStaleSlot = s;
            }
        }

        if (bestStaleSlot >= 0)
        {
            outSlot = (uint)bestStaleSlot;
            return true;
        }

        // 2. Distance-priority eviction: if all non-pinned slots are within the grace window, allow a strictly
        //    closer requested page (reqDist * 1.15f < victimDist) to evict the farthest dynamic slot.
        if (hasCamera && float.IsFinite(requestedPageDistWorld))
        {
            var clampedRequestedDist = MathF.Max(0f, requestedPageDistWorld);
            var threshold = clampedRequestedDist * DistanceEvictionHysteresis;
            var bestFarSlot = -1;
            var bestFarDist = threshold;
            var bestFarFrame = ulong.MaxValue;

            for (var s = 0; s < slots.Length; s++)
            {
                ref readonly var slot = ref slots[s];
                if (!slot.Occupied || slot.Pinned || slot.PendingReclaim || slot.LastUsedFrame >= currentFrame)
                {
                    continue;
                }

                var rawDist = Vector3.Distance(camPosWorld, slot.WorldCenter) - slot.WorldRadius;
                if (!float.IsFinite(rawDist))
                {
                    continue;
                }
                var victimDist = MathF.Max(0f, rawDist);
                if (victimDist <= threshold)
                {
                    continue;
                }

                if (victimDist > bestFarDist ||
                    (victimDist == bestFarDist && slot.LastUsedFrame < bestFarFrame))
                {
                    bestFarDist = victimDist;
                    bestFarFrame = slot.LastUsedFrame;
                    bestFarSlot = s;
                }
            }

            if (bestFarSlot >= 0)
            {
                outSlot = (uint)bestFarSlot;
                return true;
            }
        }

        outSlot = 0u;
        return false;
    }

    internal static float GetMaxRowScale(in Matrix4x4 m)
    {
        var s0 = new Vector3(m.M11, m.M12, m.M13).Length();
        var s1 = new Vector3(m.M21, m.M22, m.M23).Length();
        var s2 = new Vector3(m.M31, m.M32, m.M33).Length();
        var maxScale = MathF.Max(s0, MathF.Max(s1, s2));
        return float.IsFinite(maxScale) ? maxScale : 1f;
    }

    internal static void TransformPageBounds(
        in ClodPageBounds localBounds,
        in Matrix4x4 model,
        float maxScale,
        out Vector3 worldCenter,
        out float worldRadius)
    {
        var wc = Vector3.Transform(localBounds.SphereCenter, model);
        worldCenter = float.IsFinite(wc.X) && float.IsFinite(wc.Y) && float.IsFinite(wc.Z)
            ? wc
            : localBounds.SphereCenter;
        var safeScale = float.IsFinite(maxScale) && maxScale >= 0f ? maxScale : 1f;
        var wr = localBounds.SphereRadius * safeScale;
        worldRadius = float.IsFinite(wr) ? wr : localBounds.SphereRadius;
    }
}
