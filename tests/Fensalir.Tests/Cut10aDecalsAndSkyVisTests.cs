using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut10aDecalsAndSkyVisTests
{
    [Fact]
    public void SkyVisibilityPass_ScattersMaxMips_AndBakesAccurateQuadrantHorizons()
    {
        const uint res = 256;
        const float mapSizeM = 256.0f;

        using var device = FensalirDevice.CreateHeadless(res, res, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var skyVis = new SkyVisibilityPass(device, bindless, res);

        var mapInfo = SkyVisibilityMapInfo.Centered(mapSizeM, res);

        // Build half2x16 patch with a 20m tall vertical wall strictly in the East (+X) quadrant
        // (wx in [11, 20], wz in [-6, 6]) so East ±22.5° rays hit it at r=12m while N/S/W rays stay clear.
        var totalTexels = (int)(res * res);
        var packed = new uint[totalTexels / 2];
        var hZero = (ushort)BitConverter.HalfToUInt16Bits((Half)0.0f);
        var hWall = (ushort)BitConverter.HalfToUInt16Bits((Half)20.0f);
        for (var z = 0; z < (int)res; z++)
        {
            var wz = mapInfo.OriginZ + (z + 0.5f) * mapInfo.TexelSizeM;
            for (var x = 0; x < (int)res; x++)
            {
                var wx = mapInfo.OriginX + (x + 0.5f) * mapInfo.TexelSizeM;
                var h = (wx >= 11.0f && wx <= 20.0f && wz >= -6.0f && wz <= 6.0f) ? hWall : hZero;
                var idx = z * (int)res + x;
                if ((idx & 1) == 0)
                {
                    packed[idx >> 1] |= h;
                }
                else
                {
                    packed[idx >> 1] |= ((uint)h << 16);
                }
            }
        }

        var patchBytes = (ulong)packed.Length * sizeof(uint);
        using var patchBuf = device.Device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(patchBytes),
            ResourceStates.GenericRead);
        var mappedPatch = patchBuf.Map<uint>(0, packed.Length);
        packed.AsSpan().CopyTo(mappedPatch);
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

        // Flat 0m DEM texture.
        var demFp = GetPlacedFootprint(Format.R32_Float, res, res, out var demBytes);
        using var demTex = new D3D12TrackedResource(
            device.Device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(Format.R32_Float, res, res, mipLevels: 1),
                ResourceStates.Common),
            ResourceStates.Common,
            "Test.FlatDem");
        using var demUpload = CreateUpload(device.Device, demBytes);
        var demSrv = bindless.AllocateSrv(demTex.Resource, new ShaderResourceViewDescription
        {
            Format = Format.R32_Float,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        });

        var visFp = GetPlacedFootprint(Format.R8G8B8A8_UNorm, res, res, out var visBytes);
        using var visRb = CreateReadback(device.Device, visBytes);

        {
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            UploadTex2D(cmd, demTex, demUpload, demFp);
            demTex.Transition(cmd, ResourceStates.NonPixelShaderResource);

            // Stage 0 -> Stage 1 (all mips) -> Stage 2 (HorizonBake).
            skyVis.RecordScatterTile(cmd, patchSrv, 0, 0, (int)res, (int)res, mapInfo, restoreToCommon: false);
            skyVis.RecordBuildMaxMips(cmd, mapInfo, restoreToCommon: false);
            skyVis.RecordHorizonBake(cmd, mapInfo, demSrv, restoreToCommon: true);

            CopyTex2D(cmd, skyVis.SkyVisTex, visRb, visFp);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        bindless.Free(patchSrv);
        bindless.Free(demSrv);

        var rowPitch = (int)visFp.Footprint.RowPitch;
        var span = visRb.Map<byte>(0, (int)visBytes);
        float sinE, sinW, sinS, sinN;
        try
        {
            var cx = (int)res / 2;
            var cy = (int)res / 2;
            var o = cy * rowPitch + cx * 4;
            sinE = span[o + 0] / 255.0f;
            sinW = span[o + 1] / 255.0f;
            sinS = span[o + 2] / 255.0f;
            sinN = span[o + 3] / 255.0f;
        }
        finally
        {
            visRb.Unmap(0, null);
        }

        Assert.True(sinE > 0.45f, $"Expected East wall to strongly block horizon (sin_E > 0.45), got {sinE:F3}");
        Assert.True(sinW < 0.05f, $"Expected open West horizon (sin_W < 0.05), got {sinW:F3}");
        Assert.True(sinS < 0.05f, $"Expected open South horizon (sin_S < 0.05), got {sinS:F3}");
        Assert.True(sinN < 0.05f, $"Expected open North horizon (sin_N < 0.05), got {sinN:F3}");

        AssertNoDebugErrors(device);
    }

    [Fact]
    public void DecalPass_PomCombatHeatGlow_AndParallaxOffsetRenderCleanly()
    {
        const uint w = 320;
        const uint h = 180;
        const uint atlasSize = 512; // 4x4 grid of 128x128 tiles

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var decalPass = new DecalPass(device, bindless, frameCount: frameRing.FrameCount);

        var (albTex, albSrv, albUp, nrmTex, nrmSrv, nrmUp, ormhTex, ormhSrv, ormhUp, atlasFp) =
            CreateCombatDecalAtlas(device.Device, bindless, atlasSize);
        using var _aT = albTex;
        using var _aU = albUp;
        using var _nT = nrmTex;
        using var _nU = nrmUp;
        using var _oT = ormhTex;
        using var _oU = ormhUp;

        // Oblique camera looking at two decals side by side on the XY plane (facing +Z).
        var camPos = new Vector3(0.55f, 0.35f, 2.2f);
        var target = new Vector3(0f, 0f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(50f * (MathF.PI / 180f), (float)w / h, 0.1f, 50f);
        var viewProj = view * proj;

        var decals = new[]
        {
            // Left decal: hot fresh armor hit (tile 12, heatGlow = 1.0)
            DecalInstanceGpu.Create(Matrix4x4.CreateTranslation(-0.65f, 0f, 0f), tileIndex: 12, heatGlow: 1.0f, opacity: 1.0f, depthScale: 0.08f),
            // Right decal: cold aged armor hit (tile 12, heatGlow = 0.0)
            DecalInstanceGpu.Create(Matrix4x4.CreateTranslation( 0.65f, 0f, 0f), tileIndex: 12, heatGlow: 0.0f, opacity: 1.0f, depthScale: 0.08f),
        };

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var hdrRb = CreateReadback(device.Device, hdrBytes);

        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            UploadTex2D(cmd, albTex, albUp, atlasFp);
            UploadTex2D(cmd, nrmTex, nrmUp, atlasFp);
            UploadTex2D(cmd, ormhTex, ormhUp, atlasFp);
            albTex.Transition(cmd, ResourceStates.PixelShaderResource);
            nrmTex.Transition(cmd, ResourceStates.PixelShaderResource);
            ormhTex.Transition(cmd, ResourceStates.PixelShaderResource);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.02f, 0.02f, 0.03f, 1f));

            decalPass.RecordDraw(
                cmd,
                slot.Index,
                camSrv,
                BindlessSrv.Invalid,
                pbrPass,
                decals,
                albSrv,
                nrmSrv,
                ormhSrv);

            CopyTex2D(cmd, pbrPass.HdrColor, hdrRb, hdrFp);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        bindless.Free(albSrv);
        bindless.Free(nrmSrv);
        bindless.Free(ormhSrv);

        var rowPitch = (int)hdrFp.Footprint.RowPitch;
        var raw = hdrRb.Map<byte>(0, (int)hdrBytes);
        double hotR = 0, hotG = 0, hotB = 0;
        double coldR = 0, coldG = 0, coldB = 0;
        var hotCount = 0;
        var coldCount = 0;
        var nanOrInf = 0;

        try
        {
            for (var y = 0; y < (int)h; y++)
            {
                var row = MemoryMarshal.Cast<byte, ushort>(raw.Slice(y * rowPitch, (int)w * 8));
                for (var x = 0; x < (int)w; x++)
                {
                    var r = (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 0]);
                    var g = (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 1]);
                    var b = (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 2]);
                    if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b))
                    {
                        nanOrInf++;
                        continue;
                    }

                    // Skip background clear color pixels so we average actual decal pixels.
                    var luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                    if (luma < 0.04f)
                    {
                        continue;
                    }

                    if (x < (int)w / 2)
                    {
                        hotR += r; hotG += g; hotB += b; hotCount++;
                    }
                    else
                    {
                        coldR += r; coldG += g; coldB += b; coldCount++;
                    }
                }
            }
        }
        finally
        {
            hdrRb.Unmap(0, null);
        }

        Assert.Equal(0, nanOrInf);
        Assert.True(hotCount > 100, $"Expected heated decal pixels (> 100), got {hotCount}");
        Assert.True(coldCount > 100, $"Expected cold decal pixels (> 100), got {coldCount}");

        var avgHotR = hotR / hotCount;
        var avgHotG = hotG / hotCount;
        var avgHotB = hotB / hotCount;
        var avgColdR = coldR / coldCount;
        var avgColdG = coldG / coldCount;
        var avgColdB = coldB / coldCount;

        var hotLuma = 0.2126 * avgHotR + 0.7152 * avgHotG + 0.0722 * avgHotB;
        var coldLuma = 0.2126 * avgColdR + 0.7152 * avgColdG + 0.0722 * avgColdB;

        Assert.True(avgHotR > avgHotB * 1.8, $"Expected heated decal warm tint (R > B * 1.8), got R={avgHotR:F3}, B={avgHotB:F3}");
        Assert.True(hotLuma > coldLuma * 1.5, $"Expected heated decal brighter than cold (hotLuma > coldLuma * 1.5), got hot={hotLuma:F3}, cold={coldLuma:F3}");

        AssertNoDebugErrors(device);
    }

    private static (
        D3D12TrackedResource albTex, BindlessSrv albSrv, ID3D12Resource albUp,
        D3D12TrackedResource nrmTex, BindlessSrv nrmSrv, ID3D12Resource nrmUp,
        D3D12TrackedResource ormhTex, BindlessSrv ormhSrv, ID3D12Resource ormhUp,
        PlacedSubresourceFootPrint fp)
        CreateCombatDecalAtlas(ID3D12Device device, BindlessHeap bindless, uint size)
    {
        var cell = (int)(size / 4);
        var fp = GetPlacedFootprint(Format.R8G8B8A8_UNorm, size, size, out var bytes);
        var rowPitch = (int)fp.Footprint.RowPitch;

        var albData = new byte[bytes];
        var nrmData = new byte[bytes];
        var ormhData = new byte[bytes];

        // Fill tile 12 (col = 0, row = 3) with a recessed circular armor bore + metallic rim.
        const int col = 0;
        const int row = 3;
        var x0 = col * cell;
        var y0 = row * cell;

        for (var ty = 0; ty < cell; ty++)
        {
            for (var tx = 0; tx < cell; tx++)
            {
                var u = (tx + 0.5f) / cell;
                var v = (ty + 0.5f) / cell;
                var dx = u - 0.5f;
                var dy = v - 0.5f;
                var dist = MathF.Sqrt(dx * dx + dy * dy);

                // Default flat outer armor plate with alpha = 1 inside circle radius 0.44.
                var alpha = dist < 0.44f ? (byte)255 : (byte)0;
                float height = 1.0f;
                float metallic = 0.85f;
                float roughness = 0.40f;
                float ao = 1.0f;
                byte ar = 70, ag = 72, ab = 76;
                float nx = 0f, ny = 0f, nz = 1f;

                if (dist < 0.36f && dist >= 0.22f)
                {
                    // Rolled metallic rim (triggers rim_band glow!).
                    var t = (0.36f - dist) / 0.14f;
                    height = 0.90f - t * 0.42f; // 0.90 -> 0.48
                    metallic = 0.92f;
                    roughness = 0.32f;
                    ar = 110; ag = 108; ab = 105;
                    var inv = 1.0f / MathF.Max(dist, 1e-4f);
                    nx = -dx * inv * 0.5f;
                    ny = -dy * inv * 0.5f;
                    nz = 0.866f;
                }
                else if (dist < 0.22f && dist >= 0.12f)
                {
                    // Inner crater wall (triggers bore_inner_ring glow!).
                    var t = (0.22f - dist) / 0.10f;
                    height = 0.34f - t * 0.26f; // 0.34 -> 0.08
                    metallic = 0.88f;
                    roughness = 0.45f;
                    ao = 0.55f;
                    ar = 48; ag = 46; ab = 44;
                }
                else if (dist < 0.12f)
                {
                    // Deep recess bore.
                    height = 0.05f;
                    metallic = 0.80f;
                    roughness = 0.60f;
                    ao = 0.25f;
                    ar = 28; ag = 28; ab = 30;
                }

                var o = (y0 + ty) * rowPitch + (x0 + tx) * 4;
                albData[o + 0] = ar;
                albData[o + 1] = ag;
                albData[o + 2] = ab;
                albData[o + 3] = alpha;

                nrmData[o + 0] = ToByte(nx * 0.5f + 0.5f);
                nrmData[o + 1] = ToByte(ny * 0.5f + 0.5f);
                nrmData[o + 2] = ToByte(nz * 0.5f + 0.5f);
                nrmData[o + 3] = 255;

                ormhData[o + 0] = ToByte(ao);
                ormhData[o + 1] = ToByte(roughness);
                ormhData[o + 2] = ToByte(metallic);
                ormhData[o + 3] = ToByte(height);
            }
        }

        var (albTex, albSrv, albUp) = CreateTexAndUpload(device, bindless, size, albData, bytes, "Test.DecalAlbedo");
        var (nrmTex, nrmSrv, nrmUp) = CreateTexAndUpload(device, bindless, size, nrmData, bytes, "Test.DecalNormal");
        var (ormhTex, ormhSrv, ormhUp) = CreateTexAndUpload(device, bindless, size, ormhData, bytes, "Test.DecalOrmh");

        return (albTex, albSrv, albUp, nrmTex, nrmSrv, nrmUp, ormhTex, ormhSrv, ormhUp, fp);
    }

    private static (D3D12TrackedResource tex, BindlessSrv srv, ID3D12Resource upload) CreateTexAndUpload(
        ID3D12Device device,
        BindlessHeap bindless,
        uint size,
        byte[] data,
        ulong bytes,
        string name)
    {
        var tex = new D3D12TrackedResource(
            device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, size, size, mipLevels: 1),
                ResourceStates.Common),
            ResourceStates.Common,
            name);
        var upload = CreateUpload(device, bytes);
        var dst = upload.Map<byte>(0, (int)bytes);
        data.AsSpan().CopyTo(dst);
        upload.Unmap(0, null);

        var srv = bindless.AllocateSrv(tex.Resource, new ShaderResourceViewDescription
        {
            Format = Format.R8G8B8A8_UNorm,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        });
        return (tex, srv, upload);
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255.0f), 0, 255);

    private static void AssertNoDebugErrors(FensalirDevice device)
    {
        var errors = device.DrainValidationErrors();
        Assert.True(errors.Count == 0, $"Expected 0 D3D12 debug/GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
    }

    private static ID3D12Resource CreateUpload(ID3D12Device device, ulong bytes)
        => device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(bytes), ResourceStates.GenericRead);

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes)
        => device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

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

    private static void UploadTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource dst,
        ID3D12Resource upload,
        PlacedSubresourceFootPrint fp)
    {
        dst.Transition(cmd, ResourceStates.CopyDest);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(dst.Resource, 0),
            0, 0, 0,
            new TextureCopyLocation(upload, fp));
    }

    private static void CopyTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource src,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint fp)
    {
        src.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, fp),
            0, 0, 0,
            new TextureCopyLocation(src.Resource, 0));
        src.Transition(cmd, ResourceStates.Common);
    }
}
