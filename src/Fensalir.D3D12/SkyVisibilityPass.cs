using System.Numerics;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// GPU sky-visibility &amp; occluder heightmap pyramid baker.
/// Verbatim port of Rust to Dust <c>sky_visibility_bake.glsl</c>:
/// Stage 0 scatters half2x16 patches into <see cref="HeightOccTex"/> mip 0,
/// Stage 1 builds a 2x2 max-pooled mip pyramid,
/// Stage 2 runs a 4-quadrant 8-ray horizon-angle cone march into <see cref="SkyVisTex"/> (<c>(sin_E, sin_W, sin_S, sin_N)</c>).
/// </summary>
public sealed class SkyVisibilityPass : IDisposable
{
    public const uint DefaultResolution = 256;
    private const uint ThreadGroupSize = 8;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? computePso;
    private readonly D3D12TrackedResource? heightOccTex;
    private readonly D3D12TrackedResource? skyVisTex;
    private readonly BindlessSrv heightOccSrv = BindlessSrv.Invalid;
    private readonly BindlessSrv heightOccMip0Srv = BindlessSrv.Invalid;
    private readonly BindlessUav[] heightOccMipUavs;
    private readonly BindlessSrv skyVisSrv = BindlessSrv.Invalid;
    private readonly BindlessUav skyVisUav = BindlessUav.Invalid;
    private readonly BindlessSampler linearClampSampler = BindlessSampler.Invalid;
    private readonly uint resolution;
    private readonly uint mipCount;
    private bool disposed;

    public D3D12TrackedResource HeightOccTex => heightOccTex!;
    public D3D12TrackedResource SkyVisTex => skyVisTex!;
    public BindlessSrv HeightOccPyramidSrv => heightOccSrv;
    /// <summary>Mip 0 occluder/roof heightmap SRV (feeds directly into <see cref="AmbientParticlePass"/> roof occlusion).</summary>
    public BindlessSrv HeightOccSrv => heightOccMip0Srv;
    public BindlessSrv SkyVisSrv => skyVisSrv;
    public uint Resolution => resolution;
    public uint MipCount => mipCount;

    public SkyVisibilityPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint resolution = DefaultResolution)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (resolution < 8 || !BitOperations.IsPow2(resolution))
        {
            throw new ArgumentOutOfRangeException(nameof(resolution), resolution, "resolution must be a power of 2 and >= 8.");
        }

        this.resolution = resolution;
        mipCount = (uint)(BitOperations.Log2(resolution) + 1);
        heightOccMipUavs = new BindlessUav[mipCount];
        Array.Fill(heightOccMipUavs, BindlessUav.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var cs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "SkyVisibilityBake.cs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultComputeProfile);

            computePso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = cs.ToArray(),
            });
            computePso.Name = "Fensalir.SkyVisibilityBakePso";

            var hOccDesc = ResourceDescription.Texture2D(
                Format.R16_Float,
                resolution,
                resolution,
                arraySize: 1,
                mipLevels: (ushort)mipCount,
                flags: ResourceFlags.AllowUnorderedAccess);
            var hOccRes = device.CreateCommittedResource(HeapType.Default, hOccDesc, ResourceStates.Common);
            heightOccTex = new D3D12TrackedResource(hOccRes, ResourceStates.Common, "Fensalir.SkyVisHeightOcc");

            heightOccSrv = bindless.AllocateSrv(hOccRes, new ShaderResourceViewDescription
            {
                Format = Format.R16_Float,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView
                {
                    MostDetailedMip = 0,
                    MipLevels = mipCount,
                },
            });

            heightOccMip0Srv = bindless.AllocateSrv(hOccRes, new ShaderResourceViewDescription
            {
                Format = Format.R16_Float,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView
                {
                    MostDetailedMip = 0,
                    MipLevels = 1,
                },
            });

            for (uint m = 0; m < mipCount; m++)
            {
                heightOccMipUavs[m] = bindless.AllocateUav(hOccRes, null, new UnorderedAccessViewDescription
                {
                    Format = Format.R16_Float,
                    ViewDimension = UnorderedAccessViewDimension.Texture2D,
                    Texture2D = new Texture2DUnorderedAccessView
                    {
                        MipSlice = m,
                    },
                });
            }

            var skyVisDesc = ResourceDescription.Texture2D(
                Format.R8G8B8A8_UNorm,
                resolution,
                resolution,
                arraySize: 1,
                mipLevels: 1,
                flags: ResourceFlags.AllowUnorderedAccess);
            var skyVisRes = device.CreateCommittedResource(HeapType.Default, skyVisDesc, ResourceStates.Common);
            skyVisTex = new D3D12TrackedResource(skyVisRes, ResourceStates.Common, "Fensalir.SkyVisTex");

            skyVisSrv = bindless.AllocateSrv(skyVisRes, new ShaderResourceViewDescription
            {
                Format = Format.R8G8B8A8_UNorm,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView
                {
                    MostDetailedMip = 0,
                    MipLevels = 1,
                },
            });

            skyVisUav = bindless.AllocateUav(skyVisRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.R8G8B8A8_UNorm,
                ViewDimension = UnorderedAccessViewDimension.Texture2D,
                Texture2D = new Texture2DUnorderedAccessView
                {
                    MipSlice = 0,
                },
            });

            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void RecordScatterTile(
        ID3D12GraphicsCommandList commandList,
        BindlessSrv tilePatchSrv,
        int rectMinX,
        int rectMinZ,
        int rectW,
        int rectH,
        in SkyVisibilityMapInfo mapInfo,
        bool restoreToCommon = true)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        if (rectW <= 0 || rectH <= 0)
        {
            return;
        }

        heightOccTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        BindCommonState(commandList);

        SetRootConstants(
            commandList,
            dstHOccUav: heightOccMipUavs[0].Index,
            srcHOccUav: BindlessUav.Invalid.Index,
            dstSkyVisUav: BindlessUav.Invalid.Index,
            hOccSrv: BindlessSrv.Invalid.Index,
            baseDemSrv: BindlessSrv.Invalid.Index,
            tilePatchSrv: tilePatchSrv.Index,
            mapInfo: mapInfo,
            rectMinX: rectMinX,
            rectMinZ: rectMinZ,
            rectW: rectW,
            rectH: rectH,
            stage: SkyVisibilityBakeStage.ScatterTile,
            srcW: resolution,
            srcH: resolution);

        commandList.Dispatch(DivRoundUp((uint)rectW, ThreadGroupSize), DivRoundUp((uint)rectH, ThreadGroupSize), 1);
        commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(heightOccTex.Resource));

        if (restoreToCommon)
        {
            heightOccTex.Transition(commandList, ResourceStates.Common);
        }
    }

    public void RecordBuildMaxMips(
        ID3D12GraphicsCommandList commandList,
        in SkyVisibilityMapInfo mapInfo,
        bool restoreToCommon = true)
    {
        ArgumentNullException.ThrowIfNull(commandList);

        heightOccTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        BindCommonState(commandList);

        var srcW = resolution;
        var srcH = resolution;
        for (uint m = 1; m < mipCount; m++)
        {
            var dstW = Math.Max(1u, srcW >> 1);
            var dstH = Math.Max(1u, srcH >> 1);

            SetRootConstants(
                commandList,
                dstHOccUav: heightOccMipUavs[m].Index,
                srcHOccUav: heightOccMipUavs[m - 1].Index,
                dstSkyVisUav: BindlessUav.Invalid.Index,
                hOccSrv: BindlessSrv.Invalid.Index,
                baseDemSrv: BindlessSrv.Invalid.Index,
                tilePatchSrv: BindlessSrv.Invalid.Index,
                mapInfo: mapInfo,
                rectMinX: 0,
                rectMinZ: 0,
                rectW: (int)dstW,
                rectH: (int)dstH,
                stage: SkyVisibilityBakeStage.MaxMipDownsample,
                srcW: srcW,
                srcH: srcH);

            commandList.Dispatch(DivRoundUp(dstW, ThreadGroupSize), DivRoundUp(dstH, ThreadGroupSize), 1);
            commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(heightOccTex.Resource));

            srcW = dstW;
            srcH = dstH;
        }

        if (restoreToCommon)
        {
            heightOccTex.Transition(commandList, ResourceStates.Common);
        }
    }

    public void RecordHorizonBake(
        ID3D12GraphicsCommandList commandList,
        in SkyVisibilityMapInfo mapInfo,
        BindlessSrv? baseDemSrv = null,
        int rectMinX = 0,
        int rectMinZ = 0,
        int rectW = -1,
        int rectH = -1,
        bool restoreToCommon = true)
    {
        ArgumentNullException.ThrowIfNull(commandList);

        var w = rectW < 0 ? (int)resolution : rectW;
        var h = rectH < 0 ? (int)resolution : rectH;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        heightOccTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        skyVisTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        BindCommonState(commandList);

        SetRootConstants(
            commandList,
            dstHOccUav: BindlessUav.Invalid.Index,
            srcHOccUav: BindlessUav.Invalid.Index,
            dstSkyVisUav: skyVisUav.Index,
            hOccSrv: heightOccSrv.Index,
            baseDemSrv: (baseDemSrv ?? BindlessSrv.Invalid).Index,
            tilePatchSrv: BindlessSrv.Invalid.Index,
            mapInfo: mapInfo,
            rectMinX: rectMinX,
            rectMinZ: rectMinZ,
            rectW: w,
            rectH: h,
            stage: SkyVisibilityBakeStage.HorizonBake,
            srcW: resolution,
            srcH: resolution);

        commandList.Dispatch(DivRoundUp((uint)w, ThreadGroupSize), DivRoundUp((uint)h, ThreadGroupSize), 1);
        commandList.ResourceBarrier(ResourceBarrier.BarrierUnorderedAccessView(skyVisTex.Resource));

        if (restoreToCommon)
        {
            heightOccTex.Transition(commandList, ResourceStates.Common);
            skyVisTex.Transition(commandList, ResourceStates.Common);
        }
    }

    private void BindCommonState(ID3D12GraphicsCommandList commandList)
    {
        commandList.SetDescriptorHeaps(2, [bindless.ResourceHeap, bindless.SamplerHeap]);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(computePso!);
    }

    private void SetRootConstants(
        ID3D12GraphicsCommandList commandList,
        uint dstHOccUav,
        uint srcHOccUav,
        uint dstSkyVisUav,
        uint hOccSrv,
        uint baseDemSrv,
        uint tilePatchSrv,
        in SkyVisibilityMapInfo mapInfo,
        int rectMinX,
        int rectMinZ,
        int rectW,
        int rectH,
        SkyVisibilityBakeStage stage,
        uint srcW,
        uint srcH)
    {
        commandList.SetComputeRoot32BitConstant(0, dstHOccUav, 0);
        commandList.SetComputeRoot32BitConstant(0, srcHOccUav, 1);
        commandList.SetComputeRoot32BitConstant(0, dstSkyVisUav, 2);
        commandList.SetComputeRoot32BitConstant(0, hOccSrv, 3);
        commandList.SetComputeRoot32BitConstant(0, baseDemSrv, 4);
        commandList.SetComputeRoot32BitConstant(0, tilePatchSrv, 5);
        commandList.SetComputeRoot32BitConstant(0, linearClampSampler.Index, 6);
        commandList.SetComputeRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(mapInfo.OriginX), 7);
        commandList.SetComputeRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(mapInfo.OriginZ), 8);
        commandList.SetComputeRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(mapInfo.InvMapSize), 9);
        commandList.SetComputeRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(mapInfo.TexelSizeM), 10);
        commandList.SetComputeRoot32BitConstant(0, unchecked((uint)rectMinX), 11);
        commandList.SetComputeRoot32BitConstant(0, unchecked((uint)rectMinZ), 12);
        commandList.SetComputeRoot32BitConstant(0, unchecked((uint)rectW), 13);
        commandList.SetComputeRoot32BitConstant(0, unchecked((uint)rectH), 14);
        commandList.SetComputeRoot32BitConstant(0, (uint)stage, 15);
        commandList.SetComputeRoot32BitConstant(0, resolution, 16);
        commandList.SetComputeRoot32BitConstant(0, srcW, 17);
        commandList.SetComputeRoot32BitConstant(0, srcH, 18);
    }

    private static uint DivRoundUp(uint n, uint d) => (n + d - 1u) / d;

    /// <summary>
    /// Rasterizes a <see cref="DecodedGltfAsset"/> into a square <paramref name="resolution"/>×<paramref name="resolution"/>
    /// maximum-world-Y occluder height grid suitable for <see cref="PackHalf2x16"/> and <see cref="RecordScatterTile"/>.
    /// Open courtyard cells with only floor geometry remain low (≈ 0m), while covered colonnades/arches/roofs store their roof Y.
    /// </summary>
    public static float[] BuildOccluderHeightGrid(
        DecodedGltfAsset asset,
        uint resolution,
        out Vector2 worldMinXZ,
        out Vector2 worldSizeXZ,
        Func<uint, bool>? excludeMaterial = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (resolution < 8 || !BitOperations.IsPow2(resolution))
        {
            throw new ArgumentOutOfRangeException(nameof(resolution), resolution, "resolution must be a power of 2 and >= 8.");
        }

        var worldVerts = new List<Vector3>();
        foreach (var sub in asset.SubMeshes)
        {
            if (excludeMaterial is not null && excludeMaterial(sub.MaterialIndex))
            {
                continue;
            }

            var xf = sub.LocalTransform;
            var first = (int)sub.FirstIndex;
            var count = (int)sub.IndexCount;
            if (count < 3)
            {
                continue;
            }

            var end = first + count;
            for (var i = first; i + 2 < end; i += 3)
            {
                var p0 = Vector3.Transform(asset.Vertices[(int)asset.Indices[i + 0]].Position, xf);
                var p1 = Vector3.Transform(asset.Vertices[(int)asset.Indices[i + 1]].Position, xf);
                var p2 = Vector3.Transform(asset.Vertices[(int)asset.Indices[i + 2]].Position, xf);
                worldVerts.Add(p0);
                worldVerts.Add(p1);
                worldVerts.Add(p2);
            }
        }

        return BuildOccluderHeightGrid(worldVerts, resolution, out worldMinXZ, out worldSizeXZ);
    }

    /// <summary>
    /// Rasterizes world-space triangle vertices (every 3 elements = 1 triangle) into a square
    /// <paramref name="resolution"/>×<paramref name="resolution"/> maximum-world-Y occluder height grid.
    /// </summary>
    public static float[] BuildOccluderHeightGrid(
        IReadOnlyList<Vector3> worldTriangleVertices,
        uint resolution,
        out Vector2 worldMinXZ,
        out Vector2 worldSizeXZ)
    {
        ArgumentNullException.ThrowIfNull(worldTriangleVertices);
        if (resolution < 8 || !BitOperations.IsPow2(resolution))
        {
            throw new ArgumentOutOfRangeException(nameof(resolution), resolution, "resolution must be a power of 2 and >= 8.");
        }

        var grid = new float[(int)(resolution * resolution)];
        if (worldTriangleVertices.Count < 3)
        {
            worldMinXZ = new Vector2(-1.0f, -1.0f);
            worldSizeXZ = new Vector2(2.0f, 2.0f);
            return grid;
        }

        var minX = float.PositiveInfinity;
        var maxX = float.NegativeInfinity;
        var minZ = float.PositiveInfinity;
        var maxZ = float.NegativeInfinity;
        var minY = 0.0f;

        for (var i = 0; i < worldTriangleVertices.Count; i++)
        {
            var p = worldTriangleVertices[i];
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
            {
                continue;
            }
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Z < minZ) minZ = p.Z;
            if (p.Z > maxZ) maxZ = p.Z;
            if (p.Y < minY) minY = p.Y;
        }

        if (!float.IsFinite(minX) || !float.IsFinite(maxX) || !float.IsFinite(minZ) || !float.IsFinite(maxZ))
        {
            worldMinXZ = new Vector2(-1.0f, -1.0f);
            worldSizeXZ = new Vector2(2.0f, 2.0f);
            return grid;
        }

        // Square world footprint centered on the asset XZ bounds (matches SkyVisibilityMapInfo's uniform texel size).
        const float marginM = 1.0f;
        var spanX = MathF.Max(1.0f, maxX - minX);
        var spanZ = MathF.Max(1.0f, maxZ - minZ);
        var mapSizeM = MathF.Max(spanX, spanZ) + marginM * 2.0f;
        var centerX = 0.5f * (minX + maxX);
        var centerZ = 0.5f * (minZ + maxZ);
        worldMinXZ = new Vector2(centerX - 0.5f * mapSizeM, centerZ - 0.5f * mapSizeM);
        worldSizeXZ = new Vector2(mapSizeM, mapSizeM);

        Array.Fill(grid, minY);

        var resI = (int)resolution;
        var invSize = resolution / mapSizeM;
        var ox = worldMinXZ.X;
        var oz = worldMinXZ.Y;

        for (var i = 0; i + 2 < worldTriangleVertices.Count; i += 3)
        {
            var a = worldTriangleVertices[i + 0];
            var b = worldTriangleVertices[i + 1];
            var c = worldTriangleVertices[i + 2];
            if (!float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(a.Z) ||
                !float.IsFinite(b.X) || !float.IsFinite(b.Y) || !float.IsFinite(b.Z) ||
                !float.IsFinite(c.X) || !float.IsFinite(c.Y) || !float.IsFinite(c.Z))
            {
                continue;
            }
            var triMinY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
            var triMaxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));

            var ax = (a.X - ox) * invSize;
            var az = (a.Z - oz) * invSize;
            var bx = (b.X - ox) * invSize;
            var bz = (b.Z - oz) * invSize;
            var cx = (c.X - ox) * invSize;
            var cz = (c.Z - oz) * invSize;

            var tMinX = Math.Clamp((int)MathF.Floor(MathF.Min(ax, MathF.Min(bx, cx))), 0, resI - 1);
            var tMaxX = Math.Clamp((int)MathF.Ceiling(MathF.Max(ax, MathF.Max(bx, cx))), 0, resI - 1);
            var tMinZ = Math.Clamp((int)MathF.Floor(MathF.Min(az, MathF.Min(bz, cz))), 0, resI - 1);
            var tMaxZ = Math.Clamp((int)MathF.Ceiling(MathF.Max(az, MathF.Max(bz, cz))), 0, resI - 1);

            var area = (bx - ax) * (cz - az) - (bz - az) * (cx - ax);
            if (MathF.Abs(area) < 1e-6f)
            {
                // Thin/vertical wall triangle: rasterize its longest projected XZ edge (not the full AABB).
                var dAB = (bx - ax) * (bx - ax) + (bz - az) * (bz - az);
                var dBC = (cx - bx) * (cx - bx) + (cz - bz) * (cz - bz);
                var dCA = (ax - cx) * (ax - cx) + (az - cz) * (az - cz);
                float x0, z0, x1, z1;
                if (dAB >= dBC && dAB >= dCA) { x0 = ax; z0 = az; x1 = bx; z1 = bz; }
                else if (dBC >= dCA) { x0 = bx; z0 = bz; x1 = cx; z1 = cz; }
                else { x0 = cx; z0 = cz; x1 = ax; z1 = az; }

                var dx = x1 - x0;
                var dz = z1 - z0;
                var steps = Math.Max(1, (int)MathF.Ceiling(MathF.Max(MathF.Abs(dx), MathF.Abs(dz)) * 2.0f));
                for (var s = 0; s <= steps; s++)
                {
                    var t = s / (float)steps;
                    var gx = Math.Clamp((int)MathF.Floor(x0 + dx * t), 0, resI - 1);
                    var gz = Math.Clamp((int)MathF.Floor(z0 + dz * t), 0, resI - 1);
                    var cell = gz * resI + gx;
                    if (triMaxY > grid[cell])
                    {
                        grid[cell] = triMaxY;
                    }
                }
                continue;
            }

            var invArea = 1.0f / area;
            for (var z = tMinZ; z <= tMaxZ; z++)
            {
                var pz = z + 0.5f;
                var row = z * resI;
                for (var x = tMinX; x <= tMaxX; x++)
                {
                    var px = x + 0.5f;
                    var w0 = ((bx - px) * (cz - pz) - (bz - pz) * (cx - px)) * invArea;
                    var w1 = ((cx - px) * (az - pz) - (cz - pz) * (ax - px)) * invArea;
                    var w2 = 1.0f - w0 - w1;
                    if (w0 >= -0.05f && w1 >= -0.05f && w2 >= -0.05f)
                    {
                        var h = Math.Clamp(w0 * a.Y + w1 * b.Y + w2 * c.Y, triMinY, triMaxY);
                        var cell = row + x;
                        if (h > grid[cell])
                        {
                            grid[cell] = h;
                        }
                    }
                }
            }
        }

        return grid;
    }

    /// <summary>Packs a float height grid into <c>half2x16</c> words for <see cref="RecordScatterTile"/>.</summary>
    public static uint[] PackHalf2x16(ReadOnlySpan<float> heightGrid)
    {
        var packed = new uint[(heightGrid.Length + 1) >> 1];
        for (var i = 0; i < heightGrid.Length; i++)
        {
            var h = BitConverter.HalfToUInt16Bits((Half)heightGrid[i]);
            if ((i & 1) == 0)
            {
                packed[i >> 1] |= h;
            }
            else
            {
                packed[i >> 1] |= (uint)h << 16;
            }
        }

        return packed;
    }

    /// <summary>
    /// One-shot helper that uploads a pre-built height grid, executes Stage 0 (ScatterTile),
    /// Stage 1 (MaxMipDownsample), and Stage 2 (HorizonBake), waits for idle, and transitions
    /// both <see cref="HeightOccTex"/> and <see cref="SkyVisTex"/> to <see cref="ResourceStates.PixelShaderResource"/>.
    /// </summary>
    public void BakeFromHeightGrid(
        FensalirDevice fensalirDevice,
        FrameRing frameRing,
        ReadOnlySpan<float> heightGrid,
        Vector2 worldMinXZ,
        Vector2 worldSizeXZ)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        ArgumentNullException.ThrowIfNull(frameRing);

        var expected = (int)(resolution * resolution);
        if (heightGrid.Length != expected)
        {
            throw new ArgumentException($"heightGrid length {heightGrid.Length} must equal {expected}.", nameof(heightGrid));
        }

        var mapSizeM = MathF.Max(worldSizeXZ.X, worldSizeXZ.Y);
        var mapInfo = new SkyVisibilityMapInfo(worldMinXZ.X, worldMinXZ.Y, mapSizeM, resolution);
        var packed = PackHalf2x16(heightGrid);

        var patchBytes = (ulong)packed.Length * sizeof(uint);
        using var patchBuf = fensalirDevice.Device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(patchBytes),
            ResourceStates.GenericRead);
        patchBuf.Name = "Fensalir.SkyVisHeightPatchUpload";
        var mapped = patchBuf.Map<uint>(0, packed.Length);
        packed.AsSpan().CopyTo(mapped);
        patchBuf.Unmap(0, null);

        var patchSrv = bindless.AllocateSrv(patchBuf, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView
            {
                FirstElement = 0,
                NumElements = (uint)packed.Length,
                StructureByteStride = sizeof(uint),
            },
        });

        try
        {
            var slot = frameRing.BeginFrame();
            using var cmd = fensalirDevice.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct,
                slot.DirectAllocator);

            RecordScatterTile(cmd, patchSrv, 0, 0, (int)resolution, (int)resolution, mapInfo, restoreToCommon: false);
            RecordBuildMaxMips(cmd, mapInfo, restoreToCommon: false);
            RecordHorizonBake(cmd, mapInfo, baseDemSrv: null, restoreToCommon: false);

            heightOccTex!.Transition(cmd, ResourceStates.PixelShaderResource);
            skyVisTex!.Transition(cmd, ResourceStates.PixelShaderResource);

            cmd.Close();
            fensalirDevice.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(fensalirDevice.DirectQueue);
            fensalirDevice.WaitForIdle();
        }
        finally
        {
            bindless.Free(patchSrv);
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (heightOccSrv.IsValid) bindless.Free(heightOccSrv);
        if (heightOccMip0Srv.IsValid) bindless.Free(heightOccMip0Srv);
        for (var i = 0; i < heightOccMipUavs.Length; i++)
        {
            if (heightOccMipUavs[i].IsValid) bindless.Free(heightOccMipUavs[i]);
        }
        if (skyVisSrv.IsValid) bindless.Free(skyVisSrv);
        if (skyVisUav.IsValid) bindless.Free(skyVisUav);
        if (linearClampSampler.IsValid) bindless.Free(linearClampSampler);
        heightOccTex?.Dispose();
        skyVisTex?.Dispose();
        computePso?.Dispose();
    }
}
