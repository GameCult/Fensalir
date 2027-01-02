using System.Numerics;
using System.Runtime.CompilerServices;

namespace Fensalir.D3D12;

/// <summary>
/// Pure-.NET CPU owner of the 4-level sparse bricked Eulerian fluid pool, toroidal indirection windows,
/// macro-cell occupancy ref-counts, priority/density/distance eviction, neighbor expansion, and
/// per-frame dirty-solid &amp; GPU patch lists. Zero per-frame managed heap allocations.
/// </summary>
public sealed class SparseFluidBrickManager
{
    private readonly struct BrickKey : IEquatable<BrickKey>
    {
        public readonly byte Lod;
        public readonly int Bx;
        public readonly int By;
        public readonly int Bz;

        public BrickKey(byte lod, int bx, int by, int bz)
        {
            Lod = lod;
            Bx = bx;
            By = by;
            Bz = bz;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(BrickKey other) =>
            Lod == other.Lod && Bx == other.Bx && By == other.By && Bz == other.Bz;

        public override bool Equals(object? obj) => obj is BrickKey other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode()
        {
            unchecked
            {
                var h = (uint)Lod * 73856093u;
                h ^= (uint)Bx * 19349663u;
                h ^= (uint)By * 83492791u;
                h ^= (uint)Bz * 2654435761u;
                return (int)h;
            }
        }
    }

    private struct BrickSlotRecord
    {
        public bool Active;
        public byte Lod;
        public int Bx;
        public int By;
        public int Bz;
        public ushort EmptyFrames;
        public float EmptySimSec;
        public float AgeSimSec;
        public byte Priority;
        public bool NewlyAllocated;
        public bool SolidDirty;
        public bool HasDustTint;
        public float LastMaxDensity;
        public float LastMaxTemp;
        public uint LastInjectorFrame;
        public Vector3 DustTint;
    }

    private readonly struct ExpandRequest
    {
        public readonly byte Lod;
        public readonly int Bx;
        public readonly int By;
        public readonly int Bz;
        public readonly byte Priority;
        public readonly Vector3 DustTint;
        public readonly bool HasDustTint;

        public ExpandRequest(byte lod, int bx, int by, int bz, byte priority, Vector3 dustTint, bool hasDustTint)
        {
            Lod = lod;
            Bx = bx;
            By = by;
            Bz = bz;
            Priority = priority;
            DustTint = dustTint;
            HasDustTint = hasDustTint;
        }
    }

    private SparseFluidQualityBudget budget;
    private int capacity;

    private BrickSlotRecord[] slots = [];
    private uint[] slotGeneration = [];
    private uint generationEpoch;
    private ushort[] freeStack = [];
    private int freeTop;

    private Dictionary<BrickKey, ushort> coordToSlot = new();
    private Dictionary<ulong, int> indirPatchDedup = new();

    private readonly ushort[] macroRefCounts = new ushort[SparseFluidConstants.MacroCellCount * SparseFluidConstants.LodCount];
    private readonly byte[] macroMask = new byte[SparseFluidConstants.MacroCellCount];
    private readonly uint[] macroDirtyStamp = new uint[SparseFluidConstants.MacroCellCount];
    private int[] macroDirtyIndices = [];
    private int macroDirtyCount;
    private uint stepStamp;

    private readonly FluidInt3[] winMin = new FluidInt3[SparseFluidConstants.LodCount];
    private Vector3 lastValidCameraPos;
    private uint frameCounter;

    // Dense GPU upload buffers (pre-allocated)
    private SparseFluidBrickMetaGpu[] brickMetas = [];
    private uint[] activeBrickIds = [];
    private int activeBrickCount;
    private uint[] dirtySolidBrickIds = [];
    private int dirtySolidBrickCount;
    private uint[] newClearBrickIds = [];
    private int newClearBrickCount;

    private SparseFluidIndirectionPatchGpu[] indirPatches = [];
    private int indirPatchCount;
    private SparseFluidMacroPatchGpu[] macroPatches = [];
    private int macroPatchCount;

    // Pre-allocated scratch buffers
    private ushort[] tmpPendingEvict = [];
    private ExpandRequest[] tmpExpandReqs = [];
    private readonly FluidBounds3D[] prevSolidBounds = new FluidBounds3D[SparseFluidConstants.MaxSolidObbs];
    private int prevSolidBoundsCount;

    public SparseFluidBrickManager(SparseFluidQualityTier tier = SparseFluidQualityTier.High)
    {
        Reconfigure(tier);
    }

    public SparseFluidQualityBudget Budget => budget;
    public int Capacity => capacity;
    public int ActiveBrickCount => activeBrickCount;
    public int FreeSlotCount => freeTop;
    public uint FrameCounter => frameCounter;
    public uint ResetEpoch { get; private set; }
    public bool HasActiveFluid { get; private set; }
    public Vector3 FluidAabbMin { get; private set; }
    public Vector3 FluidAabbMax { get; private set; }

    public FluidInt3 GetWindowMin(int lod) => winMin[lod];

    public ReadOnlySpan<SparseFluidBrickMetaGpu> BrickMetas => brickMetas.AsSpan(0, capacity);
    public ReadOnlySpan<uint> ActiveBrickIds => activeBrickIds.AsSpan(0, activeBrickCount);
    public ReadOnlySpan<uint> DirtySolidBrickIds => dirtySolidBrickIds.AsSpan(0, dirtySolidBrickCount);
    public ReadOnlySpan<uint> NewClearBrickIds => newClearBrickIds.AsSpan(0, newClearBrickCount);
    public ReadOnlySpan<SparseFluidIndirectionPatchGpu> IndirectionPatches => indirPatches.AsSpan(0, indirPatchCount);
    public ReadOnlySpan<SparseFluidMacroPatchGpu> MacroPatches => macroPatches.AsSpan(0, macroPatchCount);
    public ReadOnlySpan<uint> SlotGenerations => slotGeneration.AsSpan(0, capacity);

    public void SnapshotSlotGenerations(Span<uint> destination)
    {
        var count = Math.Min(capacity, destination.Length);
        slotGeneration.AsSpan(0, count).CopyTo(destination);
    }

    public byte GetMacroMask(int mx, int my, int mz)
    {
        if ((uint)mx >= SparseFluidConstants.MacroDim.X ||
            (uint)my >= SparseFluidConstants.MacroDim.Y ||
            (uint)mz >= SparseFluidConstants.MacroDim.Z)
        {
            return 0;
        }
        var idx = (mz * SparseFluidConstants.MacroDim.Y + my) * SparseFluidConstants.MacroDim.X + mx;
        return macroMask[idx];
    }

    public bool TryGetSlot(int lod, int bx, int by, int bz, out ushort slot) =>
        coordToSlot.TryGetValue(new BrickKey((byte)lod, bx, by, bz), out slot);

    /// <summary>
    /// Reconfigures the pool capacity for a new quality tier, resetting all active bricks cleanly.
    /// </summary>
    public void Reconfigure(SparseFluidQualityTier tier)
    {
        budget = SparseFluidQualityBudgets.Get(SparseFluidQualityBudgets.Sanitize(tier));
        capacity = budget.BrickCap;

        var maxGen = generationEpoch;
        for (var i = 0; i < slotGeneration.Length; i++)
        {
            if (slotGeneration[i] > maxGen)
            {
                maxGen = slotGeneration[i];
            }
        }
        generationEpoch = maxGen + 1u;

        slots = new BrickSlotRecord[capacity];
        slotGeneration = new uint[capacity];
        freeStack = new ushort[capacity];
        coordToSlot = new Dictionary<BrickKey, ushort>(capacity * 2 + 16);
        indirPatchDedup = new Dictionary<ulong, int>(capacity * 4 + 16);

        brickMetas = new SparseFluidBrickMetaGpu[capacity];
        activeBrickIds = new uint[capacity];
        dirtySolidBrickIds = new uint[capacity];
        newClearBrickIds = new uint[capacity];

        indirPatches = new SparseFluidIndirectionPatchGpu[capacity * 4];
        macroPatches = new SparseFluidMacroPatchGpu[capacity * 4];
        macroDirtyIndices = new int[capacity * 4];

        tmpPendingEvict = new ushort[capacity];
        tmpExpandReqs = new ExpandRequest[capacity * 6];

        Reset();
    }

    /// <summary>
    /// Clears all active bricks, macro masks, ref-counts, and pending patch lists.
    /// </summary>
    public void Reset()
    {
        Array.Clear(slots, 0, slots.Length);
        Array.Clear(brickMetas, 0, brickMetas.Length);
        Array.Clear(macroRefCounts, 0, macroRefCounts.Length);
        Array.Clear(macroMask, 0, macroMask.Length);
        Array.Clear(macroDirtyStamp, 0, macroDirtyStamp.Length);

        for (var i = 0; i < capacity; i++)
        {
            freeStack[i] = (ushort)(capacity - 1 - i);
            brickMetas[i].Neighbor01 = SparseFluidConstants.PackTwoU16(SparseFluidConstants.EmptyBrickSlotU16, SparseFluidConstants.EmptyBrickSlotU16);
            brickMetas[i].Neighbor23 = SparseFluidConstants.PackTwoU16(SparseFluidConstants.EmptyBrickSlotU16, SparseFluidConstants.EmptyBrickSlotU16);
            brickMetas[i].Neighbor45 = SparseFluidConstants.PackTwoU16(SparseFluidConstants.EmptyBrickSlotU16, SparseFluidConstants.EmptyBrickSlotU16);
        }
        freeTop = capacity;
        generationEpoch++;
        for (var i = 0; i < capacity; i++)
        {
            slotGeneration[i] = Math.Max(slotGeneration[i] + 1u, generationEpoch);
        }
        prevSolidBoundsCount = 0;

        coordToSlot.Clear();
        indirPatchDedup.Clear();
        activeBrickCount = 0;
        dirtySolidBrickCount = 0;
        newClearBrickCount = 0;
        indirPatchCount = 0;
        macroPatchCount = 0;
        macroDirtyCount = 0;
        stepStamp = 0;
        frameCounter = 0;
        HasActiveFluid = false;
        FluidAabbMin = Vector3.Zero;
        FluidAabbMax = Vector3.Zero;
        lastValidCameraPos = Vector3.Zero;
        ResetEpoch++;

        for (var l = 0; l < SparseFluidConstants.LodCount; l++)
        {
            winMin[l] = FluidInt3.Zero;
        }
    }

    /// <summary>
    /// Selects the target cascade LOD <c>[minLod .. maxLod]</c> for a feature at <paramref name="worldPos"/>
    /// with characteristic radius <paramref name="featureRadius"/> viewed from <paramref name="camPos"/>.
    /// </summary>
    public static int SelectLod(
        Vector3 worldPos,
        float featureRadius,
        Vector3 camPos,
        float pixelAngle,
        int minLod = 0,
        int maxLod = 3)
    {
        minLod = Math.Clamp(minLod, 0, SparseFluidConstants.LodCount - 1);
        maxLod = Math.Clamp(maxLod, minLod, SparseFluidConstants.LodCount - 1);

        if (!IsFiniteVec3(worldPos) || !IsFiniteVec3(camPos))
        {
            return maxLod;
        }

        var distToCamera = Vector3.Distance(worldPos, camPos);
        if (!float.IsFinite(distToCamera))
        {
            return maxLod;
        }

        var safeRadius = MathF.Max(0.05f, float.IsFinite(featureRadius) ? featureRadius : 1f);
        var safePixelAngle = MathF.Max(1e-6f, float.IsFinite(pixelAngle) ? pixelAngle : 0.001f);
        var desiredDx = MathF.Max(safeRadius / 10.0f, distToCamera * safePixelAngle * 2.2f);
        if (!float.IsFinite(desiredDx))
        {
            return maxLod;
        }

        var ratio = desiredDx / SparseFluidConstants.VoxelSizes[0];
        if (!float.IsFinite(ratio))
        {
            return maxLod;
        }
        if (ratio <= 1.0f)
        {
            return minLod;
        }

        var log2Ratio = MathF.Ceiling(MathF.Log2(ratio));
        if (!float.IsFinite(log2Ratio) || log2Ratio >= maxLod)
        {
            return maxLod;
        }
        return Math.Clamp((int)log2Ratio, minLod, maxLod);
    }

    private static bool IsFiniteVec3(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// <summary>
    /// Advances sparse brick residency by one frame with zero managed heap allocations:
    /// updates toroidal camera windows, consumes GPU activity readback for expansion &amp; empty eviction,
    /// allocates bricks overlapping active injectors (with velocity lookahead &amp; saturation eviction),
    /// resolves bidirectional <c>NeighborSlot[0..5]</c>, identifies dirty-solid bricks, and emits
    /// race-free deduplicated indirection and macro patches.
    /// </summary>
    public void StepLifecycle(
        Vector3 cameraPos,
        float pixelAngle,
        float simDt,
        ReadOnlySpan<SparseFluidInjectorGpu> injectors,
        ReadOnlySpan<SparseFluidActivityGpu> lastGpuActivity,
        ReadOnlySpan<RigidDebrisObbColliderGpu> movingSolids = default,
        ReadOnlySpan<FluidBounds3D> invalidatedZones = default,
        ReadOnlySpan<uint> activitySlotGens = default)
    {
        // Clear per-frame output lists
        indirPatchCount = 0;
        macroPatchCount = 0;
        dirtySolidBrickCount = 0;
        newClearBrickCount = 0;
        indirPatchDedup.Clear();
        macroDirtyCount = 0;
        stepStamp++;
        if (stepStamp == 0)
        {
            Array.Clear(macroDirtyStamp, 0, macroDirtyStamp.Length);
            stepStamp = 1;
        }

        // Clear one-frame flags on currently active slots
        for (var i = 0; i < activeBrickCount; i++)
        {
            var s = (ushort)activeBrickIds[i];
            slots[s].NewlyAllocated = false;
            slots[s].SolidDirty = false;
            brickMetas[s].Flags = 0u;
        }

        // Clean pause / zero-dt freeze: preserve active bricks, decay timers, and windows untouched
        if (!float.IsFinite(simDt) || simDt <= 1e-5f)
        {
            return;
        }

        frameCounter++;

        // 1. Update toroidal winMin[0..2] snapped to brickSize[L]; LOD 3 remains static (0,0,0)
        var safeCameraPos = IsFiniteVec3(cameraPos) ? cameraPos : lastValidCameraPos;
        if (IsFiniteVec3(cameraPos))
        {
            lastValidCameraPos = cameraPos;
        }
        UpdateToroidalWindowsAndRetire(cameraPos);

        // Advance per-brick elapsed sim-time age (EmptySimSec ONLY accumulates on fresh empty GPU readbacks)
        for (var i = 0; i < activeBrickCount; i++)
        {
            var slot = (ushort)activeBrickIds[i];
            ref var rec = ref slots[slot];
            if (!rec.Active)
            {
                continue;
            }
            rec.AgeSimSec += simDt;
        }

        // 2. Consume fresh GPU activity: sim-time-gated empty eviction & neighbor border expansion queue
        var expandReqCount = 0;
        if (!lastGpuActivity.IsEmpty && activeBrickCount > 0)
        {
            var evictCount = 0;
            for (var i = 0; i < activeBrickCount; i++)
            {
                var slot = (ushort)activeBrickIds[i];
                if (slot >= lastGpuActivity.Length)
                {
                    continue;
                }

                ref var rec = ref slots[slot];
                if (!rec.Active)
                {
                    continue;
                }
                if (!activitySlotGens.IsEmpty && (slot >= activitySlotGens.Length || activitySlotGens[slot] != slotGeneration[slot]))
                {
                    continue;
                }

                var act = lastGpuActivity[slot];
                if (act.IsNonEmpty)
                {
                    rec.LastMaxDensity = act.UnpackMaxDensity();
                    rec.LastMaxTemp = act.UnpackMaxTemp();
                    rec.EmptyFrames = 0;
                    rec.EmptySimSec = 0f;
                    var borderMask = act.BorderExpandMask;
                    if (borderMask != 0u)
                    {
                        var expandPrio = rec.Priority > 1 ? (byte)(rec.Priority - 1) : (byte)1;
                        if (rec.Priority >= 200 && (rec.LastMaxTemp > 0.1f || rec.AgeSimSec < 3.0f) && expandPrio < 200)
                        {
                            expandPrio = 200;
                        }
                        var wMin = winMin[rec.Lod];
                        var dim = SparseFluidConstants.IndirDims[rec.Lod];
                        for (var d = 0; d < 6; d++)
                        {
                            if ((borderMask & (1u << d)) == 0u)
                            {
                                continue;
                            }
                            var off = SparseFluidConstants.NeighborOffsets[d];
                            var nbx = rec.Bx + off.X;
                            var nby = rec.By + off.Y;
                            var nbz = rec.Bz + off.Z;
                            if (!IsInsideWindow(nbx, nby, nbz, wMin, dim))
                            {
                                continue;
                            }
                            if (coordToSlot.ContainsKey(new BrickKey(rec.Lod, nbx, nby, nbz)))
                            {
                                continue;
                            }
                            if (expandReqCount < tmpExpandReqs.Length)
                            {
                                tmpExpandReqs[expandReqCount++] = new ExpandRequest(
                                    rec.Lod, nbx, nby, nbz, expandPrio, rec.DustTint, rec.HasDustTint);
                            }
                        }
                    }
                }
                else if (rec.AgeSimSec >= SparseFluidConstants.MinBrickGraceSimSec)
                {
                    // Never zero LastMaxDensity/LastMaxTemp or accumulate empty eviction during the initial
                    // grace window (protects freshly injected/expanded bricks from stale async GPU readbacks).
                    rec.LastMaxDensity = act.UnpackMaxDensity();
                    rec.LastMaxTemp = act.UnpackMaxTemp();
                    rec.EmptySimSec += simDt;
                    if (rec.EmptyFrames < ushort.MaxValue)
                    {
                        rec.EmptyFrames++;
                    }
                    if (rec.EmptyFrames >= SparseFluidConstants.EmptyEvictFrames &&
                        rec.EmptySimSec >= SparseFluidConstants.EmptyEvictSimSec)
                    {
                        tmpPendingEvict[evictCount++] = slot;
                    }
                }
            }

            for (var i = 0; i < evictCount; i++)
            {
                EvictBrick(tmpPendingEvict[i]);
            }
        }

        // 3. Allocate bricks overlapping active injectors' AABBs (+ velocity lookahead)
        var lookaheadSec = Math.Clamp(simDt * 2.0f, 0.02f, 0.15f);
        var injectorCount = Math.Min(injectors.Length, SparseFluidPass.MaxInjectors);
        for (var i = 0; i < injectorCount; i++)
        {
            ref readonly var inj = ref injectors[i];
            if (!float.IsFinite(inj.Radius) || inj.Radius <= 0f)
            {
                continue;
            }

            var posA = inj.PosA;
            if (!float.IsFinite(posA.X) || !float.IsFinite(posA.Y) || !float.IsFinite(posA.Z))
            {
                continue;
            }

            var rawPosB = (inj.Mode == SparseFluidInjectorMode.Capsule || inj.Mode == SparseFluidInjectorMode.ConeJet)
                ? inj.PosB
                : posA;
            var posB = (float.IsFinite(rawPosB.X) && float.IsFinite(rawPosB.Y) && float.IsFinite(rawPosB.Z))
                ? rawPosB
                : posA;
            var center = 0.5f * (posA + posB);
            if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z))
            {
                center = posA;
                posB = posA;
            }

            var safeRadius = MathF.Min(inj.Radius, 256.0f);
            var safeConeParam = float.IsFinite(inj.ConeParam) ? Math.Clamp(inj.ConeParam, 1.0f, 256.0f) : 1.0f;

            var lod = SelectLod(center, safeRadius, safeCameraPos, pixelAngle, inj.MinLod, inj.MaxLod);
            var brickSize = SparseFluidConstants.BrickSizes[lod];
            var dx = SparseFluidConstants.VoxelSizes[lod];
            var padRadius = inj.Mode == SparseFluidInjectorMode.ShockShell
                ? safeRadius + safeConeParam + dx
                : safeRadius + dx;

            var lookahead = Vector3.Zero;
            if (float.IsFinite(inj.Speed) &&
                float.IsFinite(inj.VelDir.X) && float.IsFinite(inj.VelDir.Y) && float.IsFinite(inj.VelDir.Z))
            {
                var velDirSq = inj.VelDir.LengthSquared();
                if (float.IsFinite(velDirSq) && velDirSq > 1e-12f)
                {
                    var clampedSpeed = Math.Clamp(inj.Speed, -120.0f, 120.0f);
                    lookahead = (inj.VelDir / MathF.Sqrt(velDirSq)) * (clampedSpeed * lookaheadSec);
                }
            }

            var aEnd = posA + lookahead;
            var bEnd = posB + lookahead;
            if (!float.IsFinite(aEnd.X) || !float.IsFinite(aEnd.Y) || !float.IsFinite(aEnd.Z))
            {
                aEnd = posA;
            }
            if (!float.IsFinite(bEnd.X) || !float.IsFinite(bEnd.Y) || !float.IsFinite(bEnd.Z))
            {
                bEnd = posB;
            }

            var minW = Vector3.Min(Vector3.Min(posA, posB), Vector3.Min(aEnd, bEnd)) - new Vector3(padRadius);
            var maxW = Vector3.Max(Vector3.Max(posA, posB), Vector3.Max(aEnd, bEnd)) + new Vector3(padRadius);

            var wMin = winMin[lod];
            var dim = SparseFluidConstants.IndirDims[lod];

            static int ClampFloorBrick(float coord, float origin, float size, int minInclusive, int maxInclusive)
            {
                var scaled = MathF.Floor((coord - origin) / size);
                if (!float.IsFinite(scaled))
                {
                    return coord < origin ? minInclusive : maxInclusive;
                }
                if (scaled < minInclusive)
                {
                    return minInclusive;
                }
                if (scaled > maxInclusive)
                {
                    return maxInclusive;
                }
                return (int)scaled;
            }

            var bx0 = ClampFloorBrick(minW.X, SparseFluidConstants.WorldOrigin.X, brickSize, wMin.X, wMin.X + dim.X);
            var by0 = ClampFloorBrick(minW.Y, SparseFluidConstants.WorldOrigin.Y, brickSize, wMin.Y, wMin.Y + dim.Y);
            var bz0 = ClampFloorBrick(minW.Z, SparseFluidConstants.WorldOrigin.Z, brickSize, wMin.Z, wMin.Z + dim.Z);
            var bx1 = ClampFloorBrick(maxW.X, SparseFluidConstants.WorldOrigin.X, brickSize, wMin.X - 1, wMin.X + dim.X - 1);
            var by1 = ClampFloorBrick(maxW.Y, SparseFluidConstants.WorldOrigin.Y, brickSize, wMin.Y - 1, wMin.Y + dim.Y - 1);
            var bz1 = ClampFloorBrick(maxW.Z, SparseFluidConstants.WorldOrigin.Z, brickSize, wMin.Z - 1, wMin.Z + dim.Z - 1);

            if (bx0 > bx1 || by0 > by1 || bz0 > bz1)
            {
                continue;
            }

            var safeDust = float.IsFinite(inj.Dust) ? MathF.Max(0f, inj.Dust) : 0f;
            var safeTemp = float.IsFinite(inj.Temp) ? MathF.Max(0f, inj.Temp) : 0f;
            var hasDust = safeDust > 1e-4f;
            var tint = new Vector3(
                float.IsFinite(inj.Tint.X) ? Math.Clamp(inj.Tint.X, 0f, 1f) : 0f,
                float.IsFinite(inj.Tint.Y) ? Math.Clamp(inj.Tint.Y, 0f, 1f) : 0f,
                float.IsFinite(inj.Tint.Z) ? Math.Clamp(inj.Tint.Z, 0f, 1f) : 0f);
            var prio = inj.Priority;
            var isHotExplosion = prio >= 200 && safeTemp > 1.0f;

            // Allocate core injector bricks first so cap saturation never starves the detonation core
            for (var bz = bz0; bz <= bz1; bz++)
            {
                for (var by = by0; by <= by1; by++)
                {
                    for (var bx = bx0; bx <= bx1; bx++)
                    {
                        EnsureBrickAllocated(
                            (byte)lod, bx, by, bz,
                            prio, tint, hasDust, safeDust,
                            safeCameraPos, isInjector: true,
                            initialTemp: isHotExplosion ? safeTemp : 0f);
                    }
                }
            }

            // High-priority fireball/explosion injectors proactively allocate 1 brick of halo in all 3 axes (3x3x3)
            if (isHotExplosion)
            {
                var hBx0 = Math.Max(bx0 - 1, wMin.X);
                var hBx1 = Math.Min(bx1 + 1, wMin.X + dim.X - 1);
                var hBy0 = Math.Max(by0 - 1, wMin.Y);
                var hBy1 = Math.Min(by1 + 1, wMin.Y + dim.Y - 1);
                var hBz0 = Math.Max(bz0 - 1, wMin.Z);
                var hBz1 = Math.Min(bz1 + 1, wMin.Z + dim.Z - 1);
                var haloPrio = (byte)Math.Max(200, prio - 5);

                for (var bz = hBz0; bz <= hBz1; bz++)
                {
                    for (var by = hBy0; by <= hBy1; by++)
                    {
                        for (var bx = hBx0; bx <= hBx1; bx++)
                        {
                            if (bx >= bx0 && bx <= bx1 && by >= by0 && by <= by1 && bz >= bz0 && bz <= bz1)
                            {
                                continue;
                            }
                            EnsureBrickAllocated(
                                (byte)lod, bx, by, bz,
                                haloPrio, tint, hasDust, safeDust * 0.5f,
                                safeCameraPos, isInjector: true,
                                initialTemp: 0f);
                        }
                    }
                }
            }
        }

        // 4. Process queued neighbor expansions
        for (var i = 0; i < expandReqCount; i++)
        {
            ref readonly var req = ref tmpExpandReqs[i];
            EnsureBrickAllocated(
                req.Lod, req.Bx, req.By, req.Bz,
                req.Priority, req.DustTint, req.HasDustTint, 0f,
                safeCameraPos, isInjector: false);
        }

        // 5. Rebuild dense active list, resolve bidirectional NeighborSlot[0..5],
        //    collect DirtySolidBrickIds & NewClearBrickIds, compute tight FluidAabbMin/Max
        RebuildActiveMetadataAndBounds(movingSolids, invalidatedZones);

        // 6. Emit deduplicated macro-mask patches
        EmitDirtyMacroPatches();

        // 7. Snapshot current solid bounds for next step's vacated-brick invalidation
        UpdatePrevSolidBounds(movingSolids);
    }

    /// <summary>
    /// Populates the cascade window origins, dimensions, counts, and tight fluid AABB in <paramref name="ubo"/>.
    /// </summary>
    public void PopulateParamsGridState(ref SparseFluidParamsGpu ubo)
    {
        ubo.WinMin0X = winMin[0].X; ubo.WinMin0Y = winMin[0].Y; ubo.WinMin0Z = winMin[0].Z; ubo.WinMin0Pad = 0;
        ubo.WinMin1X = winMin[1].X; ubo.WinMin1Y = winMin[1].Y; ubo.WinMin1Z = winMin[1].Z; ubo.WinMin1Pad = 0;
        ubo.WinMin2X = winMin[2].X; ubo.WinMin2Y = winMin[2].Y; ubo.WinMin2Z = winMin[2].Z; ubo.WinMin2Pad = 0;
        ubo.WinMin3X = winMin[3].X; ubo.WinMin3Y = winMin[3].Y; ubo.WinMin3Z = winMin[3].Z; ubo.WinMin3Pad = 0;

        ubo.IndirDim0X = SparseFluidConstants.IndirDims[0].X; ubo.IndirDim0Y = SparseFluidConstants.IndirDims[0].Y; ubo.IndirDim0Z = SparseFluidConstants.IndirDims[0].Z; ubo.IndirDim0Pad = 0;
        ubo.IndirDim1X = SparseFluidConstants.IndirDims[1].X; ubo.IndirDim1Y = SparseFluidConstants.IndirDims[1].Y; ubo.IndirDim1Z = SparseFluidConstants.IndirDims[1].Z; ubo.IndirDim1Pad = 0;
        ubo.IndirDim2X = SparseFluidConstants.IndirDims[2].X; ubo.IndirDim2Y = SparseFluidConstants.IndirDims[2].Y; ubo.IndirDim2Z = SparseFluidConstants.IndirDims[2].Z; ubo.IndirDim2Pad = 0;
        ubo.IndirDim3X = SparseFluidConstants.IndirDims[3].X; ubo.IndirDim3Y = SparseFluidConstants.IndirDims[3].Y; ubo.IndirDim3Z = SparseFluidConstants.IndirDims[3].Z; ubo.IndirDim3Pad = 0;

        ubo.WorldOriginX = SparseFluidConstants.WorldOrigin.X;
        ubo.WorldOriginY = SparseFluidConstants.WorldOrigin.Y;
        ubo.WorldOriginZ = SparseFluidConstants.WorldOrigin.Z;

        ubo.FluidAabbMinX = FluidAabbMin.X;
        ubo.FluidAabbMinY = FluidAabbMin.Y;
        ubo.FluidAabbMinZ = FluidAabbMin.Z;
        ubo.HasActiveFluid = HasActiveFluid ? 1f : 0f;

        ubo.FluidAabbMaxX = FluidAabbMax.X;
        ubo.FluidAabbMaxY = FluidAabbMax.Y;
        ubo.FluidAabbMaxZ = FluidAabbMax.Z;
        ubo.FluidAabbMaxPad = 0f;

        ubo.AtlasTexelX = (uint)budget.AtlasTexelX;
        ubo.AtlasTexelY = (uint)budget.AtlasTexelY;
        ubo.AtlasTexelZ = (uint)budget.AtlasTexelZ;
        ubo.BrickCap = (uint)capacity;

        ubo.AtlasInvTexelX = 1f / budget.AtlasTexelX;
        ubo.AtlasInvTexelY = 1f / budget.AtlasTexelY;
        ubo.AtlasInvTexelZ = 1f / budget.AtlasTexelZ;
        ubo.AtlasInvTexelPad = 0f;

        ubo.ActiveBrickCount = (uint)activeBrickCount;
        ubo.DirtySolidBrickCount = (uint)dirtySolidBrickCount;
        ubo.NewClearBrickCount = (uint)newClearBrickCount;

        ubo.IndirPatchCount = (uint)indirPatchCount;
        ubo.MacroPatchCount = (uint)macroPatchCount;
        ubo.JacobiIterations = (uint)budget.JacobiIterations;

        ubo.MacroDimX = (uint)SparseFluidConstants.MacroDim.X;
        ubo.MacroDimY = (uint)SparseFluidConstants.MacroDim.Y;
        ubo.MacroDimZ = (uint)SparseFluidConstants.MacroDim.Z;
        ubo.FrameIndex = frameCounter;

        ubo.RaymarchStepScale = budget.RaymarchStepScale;
        ubo.SunShadowSteps = budget.SunShadowSteps;
    }

    private void UpdateToroidalWindowsAndRetire(Vector3 cameraPos)
    {
        if (!IsFiniteVec3(cameraPos))
        {
            return;
        }

        static int ClampFloorWindow(float coord, float origin, float brickSize, int dimSize, int worldBrickDim)
        {
            var maxMin = worldBrickDim - dimSize;
            var scaled = MathF.Floor((coord - origin) / brickSize);
            if (!float.IsFinite(scaled))
            {
                return coord < origin ? 0 : maxMin;
            }
            var half = dimSize >> 1;
            if (scaled <= half)
            {
                return 0;
            }
            if (scaled - half >= maxMin)
            {
                return maxMin;
            }
            return Math.Clamp((int)scaled - half, 0, maxMin);
        }

        for (var lod = 0; lod < 3; lod++)
        {
            var brickSize = SparseFluidConstants.BrickSizes[lod];
            var dim = SparseFluidConstants.IndirDims[lod];
            var worldBricks = SparseFluidConstants.WorldBrickDims[lod];

            var minX = ClampFloorWindow(cameraPos.X, SparseFluidConstants.WorldOrigin.X, brickSize, dim.X, worldBricks.X);
            var minY = ClampFloorWindow(cameraPos.Y, SparseFluidConstants.WorldOrigin.Y, brickSize, dim.Y, worldBricks.Y);
            var minZ = ClampFloorWindow(cameraPos.Z, SparseFluidConstants.WorldOrigin.Z, brickSize, dim.Z, worldBricks.Z);
            winMin[lod] = new FluidInt3(minX, minY, minZ);
        }
        winMin[3] = FluidInt3.Zero;

        // Retire any active brick that moved outside its LOD's toroidal window
        var retireCount = 0;
        for (var i = 0; i < activeBrickCount; i++)
        {
            var slot = (ushort)activeBrickIds[i];
            ref readonly var rec = ref slots[slot];
            if (!rec.Active)
            {
                continue;
            }
            if (!IsInsideWindow(rec.Bx, rec.By, rec.Bz, winMin[rec.Lod], SparseFluidConstants.IndirDims[rec.Lod]))
            {
                tmpPendingEvict[retireCount++] = slot;
            }
        }

        for (var i = 0; i < retireCount; i++)
        {
            EvictBrick(tmpPendingEvict[i]);
        }
    }

    private void EnsureBrickAllocated(
        byte lod,
        int bx,
        int by,
        int bz,
        byte priority,
        Vector3 dustTint,
        bool hasDustTint,
        float dustAmount,
        Vector3 cameraPos,
        bool isInjector,
        float initialTemp = 0f)
    {
        var key = new BrickKey(lod, bx, by, bz);
        if (coordToSlot.TryGetValue(key, out var existingSlot))
        {
            ref var existing = ref slots[existingSlot];
            existing.EmptyFrames = 0;
            existing.EmptySimSec = 0f;
            if (priority > existing.Priority)
            {
                existing.Priority = priority;
            }
            if (initialTemp > existing.LastMaxTemp)
            {
                existing.LastMaxTemp = initialTemp;
            }
            if (isInjector)
            {
                existing.LastInjectorFrame = frameCounter;
                existing.AgeSimSec = 0f;
            }
            if (hasDustTint)
            {
                if (!existing.HasDustTint)
                {
                    existing.DustTint = dustTint;
                    existing.HasDustTint = true;
                }
                else
                {
                    var w = Math.Clamp(dustAmount > 0f ? dustAmount * 0.35f : 0.25f, 0.15f, 0.85f);
                    existing.DustTint = Vector3.Lerp(existing.DustTint, dustTint, w);
                }
            }
            return;
        }

        ushort slot;
        if (freeTop > 0)
        {
            slot = freeStack[--freeTop];
        }
        else
        {
            var reqCenter = ComputeBrickCenter(lod, bx, by, bz);
            var reqDistSq = Vector3.DistanceSquared(reqCenter, cameraPos);
            if (!TryPickEvictionVictim(priority, reqDistSq, cameraPos, isInjector, out var victimSlot))
            {
                return;
            }
            EvictBrick(victimSlot);
            slot = freeStack[--freeTop];
        }

        coordToSlot.Add(key, slot);

        slots[slot] = new BrickSlotRecord
        {
            Active = true,
            Lod = lod,
            Bx = bx,
            By = by,
            Bz = bz,
            EmptyFrames = 0,
            EmptySimSec = 0f,
            AgeSimSec = 0f,
            Priority = priority,
            NewlyAllocated = true,
            SolidDirty = true,
            HasDustTint = hasDustTint,
            LastMaxDensity = 0f,
            LastMaxTemp = initialTemp,
            LastInjectorFrame = frameCounter,
            DustTint = hasDustTint ? dustTint : new Vector3(0.68f, 0.64f, 0.58f),
        };

        var dim = SparseFluidConstants.IndirDims[lod];
        var tx = SparseFluidConstants.FloorMod(bx, dim.X);
        var ty = SparseFluidConstants.FloorMod(by, dim.Y);
        var tz = SparseFluidConstants.FloorMod(bz, dim.Z);
        RecordIndirectionPatch(lod, tx, ty, tz, slot);

        UpdateMacroRefCount(lod, bx, by, bz, delta: +1);
    }

    private bool TryPickEvictionVictim(
        byte incomingPriority,
        float incomingDistSq,
        Vector3 cameraPos,
        bool isInjector,
        out ushort victimSlot)
    {
        victimSlot = SparseFluidConstants.EmptyBrickSlotU16;
        var found = false;
        var bestIsProtectedFireball = true;
        var bestPriority = byte.MaxValue;
        var bestDensBucket = int.MaxValue;
        var bestDistSq = -1f;

        for (var s = 0; s < capacity; s++)
        {
            ref readonly var rec = ref slots[s];
            if (!rec.Active || rec.LastInjectorFrame == frameCounter)
            {
                continue;
            }

            // High-priority active/fresh explosion & demolition bricks are never evicted by
            // lower-priority smoke bursts under cap saturation.
            var isProtectedFireball = rec.Priority >= 200 && (rec.LastMaxTemp > 0.1f || rec.AgeSimSec < 3.0f);
            if (isProtectedFireball && incomingPriority < 200)
            {
                continue;
            }

            if (isInjector)
            {
                if (rec.Priority > incomingPriority)
                {
                    continue;
                }
            }
            else
            {
                if (rec.Priority > incomingPriority || (rec.Priority == incomingPriority && rec.EmptyFrames == 0))
                {
                    continue;
                }
            }

            var c = ComputeBrickCenter(rec.Lod, rec.Bx, rec.By, rec.Bz);
            var distSq = Vector3.DistanceSquared(c, cameraPos);

            if (isInjector && rec.Priority == incomingPriority && rec.EmptyFrames == 0 && rec.LastMaxDensity >= 0.05f && distSq <= incomingDistSq)
            {
                continue;
            }

            var densBucket = (int)MathF.Floor(MathF.Max(0f, rec.LastMaxDensity) * 1000f);

            var isBetterVictim = !found
                || (bestIsProtectedFireball && !isProtectedFireball)
                || (bestIsProtectedFireball == isProtectedFireball && (
                    rec.Priority < bestPriority
                    || (rec.Priority == bestPriority && densBucket < bestDensBucket)
                    || (rec.Priority == bestPriority && densBucket == bestDensBucket && distSq > bestDistSq)));

            if (isBetterVictim)
            {
                found = true;
                bestIsProtectedFireball = isProtectedFireball;
                bestPriority = rec.Priority;
                bestDensBucket = densBucket;
                bestDistSq = distSq;
                victimSlot = (ushort)s;
            }
        }

        return found;
    }

    private void EvictBrick(ushort slot)
    {
        ref var rec = ref slots[slot];
        if (!rec.Active)
        {
            return;
        }

        var lod = rec.Lod;
        var bx = rec.Bx;
        var by = rec.By;
        var bz = rec.Bz;

        coordToSlot.Remove(new BrickKey(lod, bx, by, bz));
        rec.Active = false;
        rec.NewlyAllocated = false;
        rec.SolidDirty = false;
        slotGeneration[slot]++;

        freeStack[freeTop++] = slot;

        var dim = SparseFluidConstants.IndirDims[lod];
        var tx = SparseFluidConstants.FloorMod(bx, dim.X);
        var ty = SparseFluidConstants.FloorMod(by, dim.Y);
        var tz = SparseFluidConstants.FloorMod(bz, dim.Z);
        RecordIndirectionPatch(lod, tx, ty, tz, SparseFluidConstants.EmptyBrickSlotU16);

        UpdateMacroRefCount(lod, bx, by, bz, delta: -1);

        brickMetas[slot] = new SparseFluidBrickMetaGpu
        {
            Neighbor01 = SparseFluidConstants.PackTwoU16(SparseFluidConstants.EmptyBrickSlotU16, SparseFluidConstants.EmptyBrickSlotU16),
            Neighbor23 = SparseFluidConstants.PackTwoU16(SparseFluidConstants.EmptyBrickSlotU16, SparseFluidConstants.EmptyBrickSlotU16),
            Neighbor45 = SparseFluidConstants.PackTwoU16(SparseFluidConstants.EmptyBrickSlotU16, SparseFluidConstants.EmptyBrickSlotU16),
        };
    }

    private void RecordIndirectionPatch(int lod, int tx, int ty, int tz, ushort slot)
    {
        var key = ((ulong)(uint)lod << 48) | ((ulong)(uint)tx << 32) | ((ulong)(uint)ty << 16) | (uint)tz;
        var patch = SparseFluidIndirectionPatchGpu.Create(lod, tx, ty, tz, slot);

        if (indirPatchDedup.TryGetValue(key, out var existingIdx))
        {
            indirPatches[existingIdx] = patch;
            return;
        }

        if (indirPatchCount == indirPatches.Length)
        {
            Array.Resize(ref indirPatches, indirPatches.Length * 2);
        }
        indirPatchDedup.Add(key, indirPatchCount);
        indirPatches[indirPatchCount++] = patch;
    }

    private void UpdateMacroRefCount(byte lod, int bx, int by, int bz, int delta)
    {
        var shift = 3 - lod;
        var mx = bx >> shift;
        var my = by >> shift;
        var mz = bz >> shift;
        if ((uint)mx >= SparseFluidConstants.MacroDim.X ||
            (uint)my >= SparseFluidConstants.MacroDim.Y ||
            (uint)mz >= SparseFluidConstants.MacroDim.Z)
        {
            return;
        }

        var cellIdx = (mz * SparseFluidConstants.MacroDim.Y + my) * SparseFluidConstants.MacroDim.X + mx;
        var refIdx = cellIdx * SparseFluidConstants.LodCount + lod;
        var next = macroRefCounts[refIdx] + delta;
        macroRefCounts[refIdx] = (ushort)Math.Max(0, next);

        var oldMask = macroMask[cellIdx];
        var bit = (byte)(1 << lod);
        var newMask = next > 0 ? (byte)(oldMask | bit) : (byte)(oldMask & ~bit);

        if (newMask != oldMask)
        {
            macroMask[cellIdx] = newMask;
            if (macroDirtyStamp[cellIdx] != stepStamp)
            {
                macroDirtyStamp[cellIdx] = stepStamp;
                if (macroDirtyCount == macroDirtyIndices.Length)
                {
                    Array.Resize(ref macroDirtyIndices, macroDirtyIndices.Length * 2);
                }
                macroDirtyIndices[macroDirtyCount++] = cellIdx;
            }
        }
    }

    private void EmitDirtyMacroPatches()
    {
        const int dimX = 96;
        const int dimY = 16;
        if (macroDirtyCount > macroPatches.Length)
        {
            Array.Resize(ref macroPatches, Math.Max(macroPatches.Length * 2, macroDirtyCount));
        }

        for (var i = 0; i < macroDirtyCount; i++)
        {
            var cellIdx = macroDirtyIndices[i];
            var mx = cellIdx % dimX;
            var rem = cellIdx / dimX;
            var my = rem % dimY;
            var mz = rem / dimY;
            macroPatches[macroPatchCount++] = SparseFluidMacroPatchGpu.Create(mx, my, mz, macroMask[cellIdx]);
        }
    }

    private void RebuildActiveMetadataAndBounds(
        ReadOnlySpan<RigidDebrisObbColliderGpu> movingSolids,
        ReadOnlySpan<FluidBounds3D> invalidatedZones)
    {
        activeBrickCount = 0;
        dirtySolidBrickCount = 0;
        newClearBrickCount = 0;

        var aabbMin = new Vector3(float.PositiveInfinity);
        var aabbMax = new Vector3(float.NegativeInfinity);

        var atlasX = budget.AtlasBricksX;
        var atlasY = budget.AtlasBricksY;
        var atlasSlice = atlasX * atlasY;

        for (var s = 0; s < capacity; s++)
        {
            ref var rec = ref slots[s];
            if (!rec.Active)
            {
                continue;
            }

            activeBrickIds[activeBrickCount++] = (uint)s;

            var brickSize = SparseFluidConstants.BrickSizes[rec.Lod];
            var dx = SparseFluidConstants.VoxelSizes[rec.Lod];
            var bMin = new Vector3(
                SparseFluidConstants.WorldOrigin.X + rec.Bx * brickSize,
                SparseFluidConstants.WorldOrigin.Y + rec.By * brickSize,
                SparseFluidConstants.WorldOrigin.Z + rec.Bz * brickSize);
            var bMax = bMin + new Vector3(brickSize);

            aabbMin = Vector3.Min(aabbMin, bMin);
            aabbMax = Vector3.Max(aabbMax, bMax);

            var solidDirty = rec.SolidDirty || rec.NewlyAllocated;
            if (!solidDirty && (!movingSolids.IsEmpty || prevSolidBoundsCount > 0 || !invalidatedZones.IsEmpty))
            {
                var padMin = bMin - new Vector3(dx);
                var padMax = bMax + new Vector3(dx);

                for (var j = 0; j < invalidatedZones.Length; j++)
                {
                    if (invalidatedZones[j].Intersects(padMin, padMax))
                    {
                        solidDirty = true;
                        break;
                    }
                }

                if (!solidDirty)
                {
                    for (var j = 0; j < prevSolidBoundsCount; j++)
                    {
                        if (prevSolidBounds[j].Intersects(padMin, padMax))
                        {
                            solidDirty = true;
                            break;
                        }
                    }
                }

                if (!solidDirty)
                {
                    for (var j = 0; j < movingSolids.Length; j++)
                    {
                        if ((movingSolids[j].Flags & SparseFluidObbFlags.IgnoreFluid) != 0u)
                        {
                            continue;
                        }
                        if (ObbConservativelyIntersectsAabb(in movingSolids[j], padMin, padMax, dx))
                        {
                            solidDirty = true;
                            break;
                        }
                    }
                }
            }

            rec.SolidDirty = solidDirty;
            if (rec.NewlyAllocated)
            {
                newClearBrickIds[newClearBrickCount++] = (uint)s;
            }
            if (solidDirty)
            {
                dirtySolidBrickIds[dirtySolidBrickCount++] = (uint)s;
            }

            var n0 = LookupNeighbor(rec.Lod, rec.Bx - 1, rec.By, rec.Bz);
            var n1 = LookupNeighbor(rec.Lod, rec.Bx + 1, rec.By, rec.Bz);
            var n2 = LookupNeighbor(rec.Lod, rec.Bx, rec.By - 1, rec.Bz);
            var n3 = LookupNeighbor(rec.Lod, rec.Bx, rec.By + 1, rec.Bz);
            var n4 = LookupNeighbor(rec.Lod, rec.Bx, rec.By, rec.Bz - 1);
            var n5 = LookupNeighbor(rec.Lod, rec.Bx, rec.By, rec.Bz + 1);

            var ax = (s % atlasX) * SparseFluidConstants.BrickPaddedDim;
            var ay = ((s / atlasX) % atlasY) * SparseFluidConstants.BrickPaddedDim;
            var az = (s / atlasSlice) * SparseFluidConstants.BrickPaddedDim;

            var flags = (solidDirty ? SparseFluidConstants.BrickFlagSolidDirty : 0u)
                      | (rec.NewlyAllocated ? SparseFluidConstants.BrickFlagNewlyAllocated : 0u);

            brickMetas[s] = new SparseFluidBrickMetaGpu
            {
                WorldOriginX = bMin.X,
                WorldOriginY = bMin.Y,
                WorldOriginZ = bMin.Z,
                VoxelSize = dx,
                BrickX = rec.Bx,
                BrickY = rec.By,
                BrickZ = rec.Bz,
                Lod = rec.Lod,
                AtlasX = (uint)ax,
                AtlasY = (uint)ay,
                AtlasZ = (uint)az,
                Flags = flags,
                Neighbor01 = SparseFluidConstants.PackTwoU16(n0, n1),
                Neighbor23 = SparseFluidConstants.PackTwoU16(n2, n3),
                Neighbor45 = SparseFluidConstants.PackTwoU16(n4, n5),
                PackedDustTint = SparseFluidConstants.PackRgba8(rec.DustTint.X, rec.DustTint.Y, rec.DustTint.Z, 1f),
            };
        }

        if (activeBrickCount > 0)
        {
            HasActiveFluid = true;
            FluidAabbMin = aabbMin;
            FluidAabbMax = aabbMax;
        }
        else
        {
            HasActiveFluid = false;
            FluidAabbMin = Vector3.Zero;
            FluidAabbMax = Vector3.Zero;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ushort LookupNeighbor(byte lod, int bx, int by, int bz) =>
        coordToSlot.TryGetValue(new BrickKey(lod, bx, by, bz), out var slot)
            ? slot
            : SparseFluidConstants.EmptyBrickSlotU16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsInsideWindow(int bx, int by, int bz, FluidInt3 winMin, FluidInt3 dim) =>
        bx >= winMin.X && bx < winMin.X + dim.X &&
        by >= winMin.Y && by < winMin.Y + dim.Y &&
        bz >= winMin.Z && bz < winMin.Z + dim.Z;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 ComputeBrickCenter(byte lod, int bx, int by, int bz)
    {
        var brickSize = SparseFluidConstants.BrickSizes[lod];
        return new Vector3(
            SparseFluidConstants.WorldOrigin.X + (bx + 0.5f) * brickSize,
            SparseFluidConstants.WorldOrigin.Y + (by + 0.5f) * brickSize,
            SparseFluidConstants.WorldOrigin.Z + (bz + 0.5f) * brickSize);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ObbConservativelyIntersectsAabb(in RigidDebrisObbColliderGpu obb, Vector3 aabbMin, Vector3 aabbMax, float dx)
    {
        var he = obb.HalfExtents;
        var r = MathF.Sqrt(he.X * he.X + he.Y * he.Y + he.Z * he.Z) + 0.5f * dx;
        return obb.Center.X + r >= aabbMin.X && obb.Center.X - r <= aabbMax.X &&
               obb.Center.Y + r >= aabbMin.Y && obb.Center.Y - r <= aabbMax.Y &&
               obb.Center.Z + r >= aabbMin.Z && obb.Center.Z - r <= aabbMax.Z;
    }

    private void UpdatePrevSolidBounds(ReadOnlySpan<RigidDebrisObbColliderGpu> movingSolids)
    {
        var count = 0;
        var maxHalfDiagPad = 0.5f * SparseFluidConstants.VoxelSizes[SparseFluidConstants.LodCount - 1];
        var limit = Math.Min(movingSolids.Length, prevSolidBounds.Length);
        for (var i = 0; i < limit; i++)
        {
            ref readonly var obb = ref movingSolids[i];
            if ((obb.Flags & SparseFluidObbFlags.IgnoreFluid) != 0u)
            {
                continue;
            }
            var he = obb.HalfExtents;
            var r = MathF.Sqrt(he.X * he.X + he.Y * he.Y + he.Z * he.Z) + maxHalfDiagPad;
            if (!float.IsFinite(r) || !float.IsFinite(obb.Center.X) || !float.IsFinite(obb.Center.Y) || !float.IsFinite(obb.Center.Z))
            {
                continue;
            }
            var ext = new Vector3(r);
            prevSolidBounds[count++] = new FluidBounds3D(obb.Center - ext, obb.Center + ext);
        }
        prevSolidBoundsCount = count;
    }
}
