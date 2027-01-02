using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut8MultiresBrickmapTests
{
    [Fact]
    public void MultiresBrickmap_HandTorchAndHorizonExplosion_RenderSimultaneously()
    {
        const uint w = 320;
        const uint h = 180;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        var camPos = new Vector3(0f, 3f, 0f);
        var target = new Vector3(0f, 3f, -140f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)w / h, 0.25f, 500f);
        var viewProj = view * proj;

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
        var indFootprint = GetPlacedFootprint(Format.R32_UInt, VolumetricBrickmapConfig.GridX, VolumetricBrickmapConfig.GridY, out _);
        indFootprint.Footprint.Depth = VolumetricBrickmapConfig.GridZ;
        var indTotalSize = (ulong)indFootprint.Footprint.RowPitch * VolumetricBrickmapConfig.GridY * VolumetricBrickmapConfig.GridZ;

        using var hdrReadback = CreateReadback(device.Device, hdrSize);
        using var counterReadback = CreateReadback(device.Device, 4);
        using var ind0Readback = CreateReadback(device.Device, indTotalSize);
        using var ind2Readback = CreateReadback(device.Device, indTotalSize);

        // Tiny 0.18 m hand-torch flame at 2.5 m in front of camera (L0) +
        // huge 10 m explosion fireball at ~125 m toward the horizon edge of L2 (256 m span).
        var torchCenter = new Vector3(-0.65f, 3.0f, -2.5f);
        var horizonCenter = new Vector3(14.0f, 4.0f, -124.0f);
        var emitters = new[]
        {
            VolumetricEmitterGpu.CreateFireball(torchCenter, radius: 0.18f, tempK: 2800f, density: 4.5f, emissiveBoost: 10.0f),
            VolumetricEmitterGpu.CreateFireball(horizonCenter, radius: 10.0f, tempK: 2900f, density: 2.8f, emissiveBoost: 10.0f),
        };

        var slot = frameRing.BeginFrame();
        var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

        atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
        pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
        pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
        cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
        cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.05f, 0.08f, 0.14f, 1f));

        pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
        volumetricPass.RecordAsyncCompute(
            cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
            HeightFogParamsGpu.None, CloudParamsGpu.None, emitters,
            sunDir, sunIntensity: 18f,
            brickmapConfig: VolumetricBrickmapConfig.Default,
            frameIndex: 0u, timeSeconds: 0.25f, cameraPos: camPos);
        volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

        CopyTex2D(cmd, pbrPass.HdrColor, hdrReadback, hdrFootprint);

        var allocCounter = volumetricPass.GetBrickAllocCounter(slot.Index);
        allocCounter.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyBufferRegion(counterReadback, 0, allocCounter.Resource, 0, 4);
        allocCounter.Transition(cmd, ResourceStates.Common);

        var grid0 = volumetricPass.GetIndirectionGrid(slot.Index, 0);
        grid0.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(ind0Readback, indFootprint), 0, 0, 0, new TextureCopyLocation(grid0.Resource, 0), null);
        grid0.Transition(cmd, ResourceStates.Common);

        var grid2 = volumetricPass.GetIndirectionGrid(slot.Index, 2);
        grid2.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(new TextureCopyLocation(ind2Readback, indFootprint), 0, 0, 0, new TextureCopyLocation(grid2.Resource, 0), null);
        grid2.Transition(cmd, ResourceStates.Common);

        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);

        device.WaitForIdle();
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors in HandTorch+HorizonExplosion test, got {errors.Count}:\n{string.Join("\n", errors)}");

        var allocatedL0 = CountNonEmptyBricks(ind0Readback, indFootprint, indTotalSize, out _);
        var allocatedL2 = CountNonEmptyBricks(ind2Readback, indFootprint, indTotalSize, out _);
        Assert.True(allocatedL0 > 0, $"Expected L0 hand-torch bricks allocated, got {allocatedL0}");
        Assert.True(allocatedL2 > 0, $"Expected L2 horizon explosion bricks allocated, got {allocatedL2}");

        var px = ReadRgba16f(hdrReadback, hdrFootprint, w, h);
        AssertAllFinite(px);

        var torchPx = ProjectToPixel(torchCenter, viewProj, w, h);
        var horizonPx = ProjectToPixel(horizonCenter, viewProj, w, h);

        var torchMax = SampleBoxMaxWarmth(px, (int)w, (int)h, torchPx.X, torchPx.Y, 10);
        var horizonMax = SampleBoxMaxWarmth(px, (int)w, (int)h, horizonPx.X, horizonPx.Y, 12);

        Assert.True(
            torchMax.X > torchMax.Z * 1.3f && torchMax.X > 0.2f,
            $"Expected warm L0 hand-torch emission (R > B * 1.3), got ({torchMax.X:F3}, {torchMax.Y:F3}, {torchMax.Z:F3}) at px=({torchPx.X},{torchPx.Y})");
        Assert.True(
            horizonMax.X > horizonMax.Z * 1.3f && horizonMax.X > 0.2f,
            $"Expected warm L2 horizon explosion emission (R > B * 1.3), got ({horizonMax.X:F3}, {horizonMax.Y:F3}, {horizonMax.Z:F3}) at px=({horizonPx.X},{horizonPx.Y})");
    }

    [Fact]
    public void MultiresBrickmap_PoolSaturation_DemotesCleanlyWithoutDroppingEmitters()
    {
        const uint w = 320;
        const uint h = 180;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

        var camPos = new Vector3(0f, 8f, 110f);
        var target = new Vector3(0f, 4f, -40f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), (float)w / h, 0.25f, 500f);
        var viewProj = view * proj;

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
        var indFootprint = GetPlacedFootprint(Format.R32_UInt, VolumetricBrickmapConfig.GridX, VolumetricBrickmapConfig.GridY, out _);
        indFootprint.Footprint.Depth = VolumetricBrickmapConfig.GridZ;
        var indTotalSize = (ulong)indFootprint.Footprint.RowPitch * VolumetricBrickmapConfig.GridY * VolumetricBrickmapConfig.GridZ;

        using var hdrReadback = CreateReadback(device.Device, hdrSize);
        using var counterReadback = CreateReadback(device.Device, 4);
        using var ind0Readback = CreateReadback(device.Device, indTotalSize);
        using var ind1Readback = CreateReadback(device.Device, indTotalSize);
        using var ind2Readback = CreateReadback(device.Device, indTotalSize);

        // Spread 24 huge fireballs (radius = 15 m) across the 256 x 128 x 256 m L2 volume so L2 ALONE
        // requests > 600 bricks, saturating the 512-slot atlas during pass 2 and triggering
        // BRICK_COARSE_LOD_SENTINEL (0xFFFFFFFE) demotion into the unconditional coarse fallback volume.
        var anchorPos = new Vector3(0f, 4f, 0f);
        var emitters = new List<VolumetricEmitterGpu>(24);
        for (var i = 0; i < 24; i++)
        {
            var gx = (i % 4) - 1.5f;
            var gy = ((i / 4) % 2) - 0.5f;
            var gz = (i / 8) - 1.0f;
            var center = new Vector3(gx * 38.0f, 4.0f + gy * 28.0f, gz * 42.0f);
            emitters.Add(VolumetricEmitterGpu.CreateFireball(
                center,
                radius: 15.0f,
                tempK: 2800f,
                density: 2.5f,
                emissiveBoost: 9.0f));
        }

        var slot = frameRing.BeginFrame();
        var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

        atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
        pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
        pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
        cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
        cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.05f, 0.08f, 0.14f, 1f));

        pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
        volumetricPass.RecordAsyncCompute(
            cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
            HeightFogParamsGpu.None, CloudParamsGpu.None, emitters.ToArray(),
            sunDir, sunIntensity: 18f,
            brickmapConfig: VolumetricBrickmapConfig.Default,
            frameIndex: 0u, timeSeconds: 0.25f, cameraPos: anchorPos);
        volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

        CopyTex2D(cmd, pbrPass.HdrColor, hdrReadback, hdrFootprint);

        var allocCounter = volumetricPass.GetBrickAllocCounter(slot.Index);
        allocCounter.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyBufferRegion(counterReadback, 0, allocCounter.Resource, 0, 4);
        allocCounter.Transition(cmd, ResourceStates.Common);

        var indReadbacks = new[] { ind0Readback, ind1Readback, ind2Readback };
        for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
        {
            var g = volumetricPass.GetIndirectionGrid(slot.Index, c);
            g.Transition(cmd, ResourceStates.CopySource);
            cmd.CopyTextureRegion(new TextureCopyLocation(indReadbacks[c], indFootprint), 0, 0, 0, new TextureCopyLocation(g.Resource, 0), null);
            g.Transition(cmd, ResourceStates.Common);
        }

        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);

        device.WaitForIdle();
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 GBV errors in PoolSaturation test, got {errors.Count}:\n{string.Join("\n", errors)}");

        var counterSpan = counterReadback.Map<uint>(0, 1);
        var requestedBricks = counterSpan[0];
        counterReadback.Unmap(0, null);
        Assert.True(
            requestedBricks >= VolumetricBrickmapConfig.MaxBricks,
            $"Expected pool saturation (>= {VolumetricBrickmapConfig.MaxBricks} requests), got {requestedBricks}");

        // Validate every indirection entry across L0/L1/L2 is strictly < 512, 0xFFFFFFFE (L2 only), or 0xFFFFFFFF.
        for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
        {
            ValidateIndirectionEntries(indReadbacks[c], indFootprint, indTotalSize, allowCoarseSentinel: c == 2);
        }

        var l2Active = CountNonEmptyBricks(ind2Readback, indFootprint, indTotalSize, out var coarseDemoted);
        Assert.True(l2Active > 0, $"Expected L2 bricks (atlas or coarse fallback) to stay populated under saturation, got {l2Active}");
        Assert.True(
            coarseDemoted > 0,
            $"Expected L2 overflow to emit BRICK_COARSE_LOD_SENTINEL (0xFFFFFFFE) demotions, got coarseDemoted={coarseDemoted} (l2Active={l2Active}, requested={requestedBricks})");

        var px = ReadRgba16f(hdrReadback, hdrFootprint, w, h);
        AssertAllFinite(px);

        var warmPixels = 0;
        for (var i = 0; i < px.Length; i++)
        {
            if (px[i].X > px[i].Z * 1.3f && px[i].X > 0.2f)
            {
                warmPixels++;
            }
        }
        Assert.True(warmPixels > 500, $"Expected saturated emitters to still render visibly via demoted LODs, got warmPixels={warmPixels}");

        // Verify at least one coarse-demoted (0xFFFFFFFE) L2 brick visible in front of the camera renders warm emission.
        var l2OriginSize = VolumetricBrickmapConfig.Default.GetCascadeOriginSize(2, anchorPos);
        var l2Origin = new Vector3(l2OriginSize.X, l2OriginSize.Y, l2OriginSize.Z);
        var l2BrickSize = l2OriginSize.W;
        var foundWarmCoarsePixel = false;
        var coarseSpan = ind2Readback.Map<byte>(0, (int)indTotalSize);
        try
        {
            var slicePitch = (int)(indFootprint.Footprint.RowPitch * VolumetricBrickmapConfig.GridY);
            for (uint z = 0; z < VolumetricBrickmapConfig.GridZ && !foundWarmCoarsePixel; z++)
            {
                for (uint y = 0; y < VolumetricBrickmapConfig.GridY && !foundWarmCoarsePixel; y++)
                {
                    var row = MemoryMarshal.Cast<byte, uint>(
                        coarseSpan.Slice((int)(z * slicePitch + y * indFootprint.Footprint.RowPitch), (int)(VolumetricBrickmapConfig.GridX * 4)));
                    for (var x = 0; x < VolumetricBrickmapConfig.GridX; x++)
                    {
                        if (row[x] != VolumetricBrickmapConfig.CoarseLodSentinel)
                        {
                            continue;
                        }
                        var worldCenter = l2Origin + new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) * l2BrickSize;
                        var clip = Vector4.Transform(new Vector4(worldCenter, 1f), viewProj);
                        if (clip.W <= 0.1f)
                        {
                            continue;
                        }
                        var ndc = new Vector3(clip.X, clip.Y, clip.Z) / clip.W;
                        if (MathF.Abs(ndc.X) > 0.9f || MathF.Abs(ndc.Y) > 0.9f || ndc.Z < 0f || ndc.Z > 1f)
                        {
                            continue;
                        }
                        var pxi = ((int)MathF.Round((ndc.X * 0.5f + 0.5f) * w), (int)MathF.Round((0.5f - ndc.Y * 0.5f) * h));
                        var warm = SampleBoxMaxWarmth(px, (int)w, (int)h, pxi.Item1, pxi.Item2, 4);
                        if (warm.X > warm.Z * 1.3f && warm.X > 0.15f)
                        {
                            foundWarmCoarsePixel = true;
                            break;
                        }
                    }
                }
            }
        }
        finally
        {
            ind2Readback.Unmap(0, null);
        }
        Assert.True(foundWarmCoarsePixel, "Expected at least one visible coarse-demoted (0xFFFFFFFE) L2 brick to render warm emission.");
    }

    private static void ValidateIndirectionEntries(
        ID3D12Resource readback,
        PlacedSubresourceFootPrint footprint,
        ulong totalSize,
        bool allowCoarseSentinel)
    {
        var span = readback.Map<byte>(0, (int)totalSize);
        try
        {
            var slicePitch = (int)(footprint.Footprint.RowPitch * VolumetricBrickmapConfig.GridY);
            for (uint z = 0; z < VolumetricBrickmapConfig.GridZ; z++)
            {
                for (uint y = 0; y < VolumetricBrickmapConfig.GridY; y++)
                {
                    var row = MemoryMarshal.Cast<byte, uint>(
                        span.Slice((int)(z * slicePitch + y * footprint.Footprint.RowPitch), (int)(VolumetricBrickmapConfig.GridX * 4)));
                    for (var x = 0; x < VolumetricBrickmapConfig.GridX; x++)
                    {
                        var val = row[x];
                        var valid = val < VolumetricBrickmapConfig.MaxBricks
                            || val == VolumetricBrickmapConfig.EmptyBrick
                            || (allowCoarseSentinel && val == VolumetricBrickmapConfig.CoarseLodSentinel);
                        Assert.True(
                            valid,
                            $"Invalid indirection entry 0x{val:X8} at ({x},{y},{z}) (allowCoarseSentinel={allowCoarseSentinel})");
                    }
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static int CountNonEmptyBricks(
        ID3D12Resource readback,
        PlacedSubresourceFootPrint footprint,
        ulong totalSize,
        out int coarseLodCount)
    {
        var nonEmpty = 0;
        coarseLodCount = 0;
        var span = readback.Map<byte>(0, (int)totalSize);
        try
        {
            var slicePitch = (int)(footprint.Footprint.RowPitch * VolumetricBrickmapConfig.GridY);
            for (uint z = 0; z < VolumetricBrickmapConfig.GridZ; z++)
            {
                for (uint y = 0; y < VolumetricBrickmapConfig.GridY; y++)
                {
                    var row = MemoryMarshal.Cast<byte, uint>(
                        span.Slice((int)(z * slicePitch + y * footprint.Footprint.RowPitch), (int)(VolumetricBrickmapConfig.GridX * 4)));
                    for (var x = 0; x < VolumetricBrickmapConfig.GridX; x++)
                    {
                        var val = row[x];
                        if (val != VolumetricBrickmapConfig.EmptyBrick)
                        {
                            nonEmpty++;
                            if (val == VolumetricBrickmapConfig.CoarseLodSentinel)
                            {
                                coarseLodCount++;
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return nonEmpty;
    }

    private static void AssertAllFinite(Vector4[] pixels)
    {
        for (var i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            Assert.True(
                float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z) && float.IsFinite(p.W),
                $"Non-finite HDR pixel at index {i}: {p}");
        }
    }

    private static (int X, int Y) ProjectToPixel(Vector3 worldPos, Matrix4x4 viewProj, uint width, uint height)
    {
        var clip = Vector4.Transform(new Vector4(worldPos, 1f), viewProj);
        var ndc = new Vector3(clip.X, clip.Y, clip.Z) / clip.W;
        var x = (int)MathF.Round((ndc.X * 0.5f + 0.5f) * width);
        var y = (int)MathF.Round((0.5f - ndc.Y * 0.5f) * height);
        return (Math.Clamp(x, 0, (int)width - 1), Math.Clamp(y, 0, (int)height - 1));
    }

    private static Vector3 SampleBoxMaxWarmth(Vector4[] px, int w, int h, int cx, int cy, int halfExtent)
    {
        var best = Vector3.Zero;
        var bestScore = -1f;
        for (var y = Math.Max(0, cy - halfExtent); y <= Math.Min(h - 1, cy + halfExtent); y++)
        {
            for (var x = Math.Max(0, cx - halfExtent); x <= Math.Min(w - 1, cx + halfExtent); x++)
            {
                var p = px[y * w + x];
                var score = p.X - p.Z;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = new Vector3(p.X, p.Y, p.Z);
                }
            }
        }
        return best;
    }

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalSize)
    {
        var bpp = format switch
        {
            Format.R16G16B16A16_Float => 8u,
            Format.R32_UInt => 4u,
            _ => throw new NotSupportedException($"Unsupported format {format}"),
        };
        var rowPitch = ((width * bpp) + 255u) & ~255u;
        totalSize = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint
            {
                Format = format,
                Width = width,
                Height = height,
                Depth = 1,
                RowPitch = rowPitch,
            },
        };
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong sizeBytes) =>
        device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(sizeBytes),
            ResourceStates.CopyDest);

    private static void CopyTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource src,
        ID3D12Resource dst,
        PlacedSubresourceFootPrint footprint)
    {
        var prev = src.State;
        src.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(dst, footprint),
            0, 0, 0,
            new TextureCopyLocation(src.Resource, 0),
            null);
        src.Transition(cmd, prev);
    }

    private static Vector4[] ReadRgba16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint width, uint height)
    {
        var total = (int)(fp.Footprint.RowPitch * height);
        var span = readback.Map<byte>(0, total);
        var outPx = new Vector4[width * height];
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice(y * (int)fp.Footprint.RowPitch, (int)width * 8));
                for (var x = 0; x < width; x++)
                {
                    outPx[y * width + x] = new Vector4(
                        (float)row[x * 4 + 0],
                        (float)row[x * 4 + 1],
                        (float)row[x * 4 + 2],
                        (float)row[x * 4 + 3]);
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return outPx;
    }
}
