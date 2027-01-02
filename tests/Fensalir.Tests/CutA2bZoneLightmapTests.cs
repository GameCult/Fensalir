using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class CutA2bZoneLightmapTests
{
    private const uint Width = 128;
    private const uint Height = 128;

    [Fact]
    [Trait("Category", "Cpu")]
    public void FrameLightingDataGpu_SizeIs160Bytes_WithExactZoneFieldOffsets_AndSafeDefaults()
    {
        Assert.Equal(160, Marshal.SizeOf<FrameLightingDataGpu>());
        Assert.Equal(160, Unsafe.SizeOf<FrameLightingDataGpu>());
        Assert.Equal(0, Marshal.SizeOf<FrameLightingDataGpu>() % 16);

        Assert.Equal(112, (int)Marshal.OffsetOf<FrameLightingDataGpu>(nameof(FrameLightingDataGpu.ZoneTintSrv)));
        Assert.Equal(116, (int)Marshal.OffsetOf<FrameLightingDataGpu>(nameof(FrameLightingDataGpu.ZoneLodLow)));
        Assert.Equal(120, (int)Marshal.OffsetOf<FrameLightingDataGpu>(nameof(FrameLightingDataGpu.ZoneLodHigh)));
        Assert.Equal(124, (int)Marshal.OffsetOf<FrameLightingDataGpu>(nameof(FrameLightingDataGpu.ZoneSkyBoost)));
        Assert.Equal(128, (int)Marshal.OffsetOf<FrameLightingDataGpu>(nameof(FrameLightingDataGpu.ZoneWorldMinXZ)));
        Assert.Equal(136, (int)Marshal.OffsetOf<FrameLightingDataGpu>(nameof(FrameLightingDataGpu.ZoneWorldInvSizeXZ)));
        Assert.Equal(144, (int)Marshal.OffsetOf<FrameLightingDataGpu>(nameof(FrameLightingDataGpu.ZoneIntensity)));
        Assert.Equal(148, (int)Marshal.OffsetOf<FrameLightingDataGpu>(nameof(FrameLightingDataGpu.ZonePad0)));
        Assert.Equal(152, (int)Marshal.OffsetOf<FrameLightingDataGpu>(nameof(FrameLightingDataGpu.ZonePad1)));
        Assert.Equal(156, (int)Marshal.OffsetOf<FrameLightingDataGpu>(nameof(FrameLightingDataGpu.ZonePad2)));

        var def = new FrameLightingDataGpu();
        Assert.Equal(BindlessSrv.InvalidIndex, def.ZoneTintSrv);
        Assert.Equal(0f, def.ZoneIntensity);
        Assert.Equal(1.0f, def.ZoneSkyBoost);

        var init = new FrameLightingDataGpu { ViewportWidth = 1280, ViewportHeight = 720 };
        Assert.Equal(BindlessSrv.InvalidIndex, init.ZoneTintSrv);
        Assert.Equal(0f, init.ZoneIntensity);
        Assert.Equal(1.0f, init.ZoneSkyBoost);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void ZoneLightmapParams_FromAetheria_MapsWorldCornersAndCenterToAlignedUv()
    {
        var center = new Vector2(12.5f, -34.0f);
        const float gridWorldSize = 64.0f;

        var p = ZoneLightmapParams.FromAetheria(null, center, gridWorldSize);
        Assert.Equal(2.0f, p.LodLow);
        Assert.Equal(7.0f, p.LodHigh);
        Assert.Equal(2.0f, p.SkyBoost);
        Assert.Equal(0.5f, p.Intensity);

        var invSize = new Vector2(1.0f / p.WorldSizeXZ.X, 1.0f / p.WorldSizeXZ.Y);

        static Vector2 EvalUv(Vector2 worldXz, Vector2 minXz, Vector2 invXz)
            => (worldXz - minXz) * invXz;

        var uvCenter = EvalUv(center, p.WorldMinXZ, invSize);
        var uvNegHalf = EvalUv(center - new Vector2(0.5f * gridWorldSize), p.WorldMinXZ, invSize);
        var uvPosHalf = EvalUv(center + new Vector2(0.5f * gridWorldSize), p.WorldMinXZ, invSize);

        Assert.InRange(MathF.Abs(uvCenter.X - 0.5f), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(uvCenter.Y - 0.5f), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(uvNegHalf.X - 0.0f), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(uvNegHalf.Y - 0.0f), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(uvPosHalf.X - 1.0f), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(uvPosHalf.Y - 1.0f), 0f, 1e-5f);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ZoneLightmap_FromAetheria_SamplesMatchingWorldQuadrants_ZeroGbvErrors()
    {
        var quadPath = WriteHorizontalQuadGltf(facingUp: true, metallic: 0.0f, roughness: 0.5f);

        try
        {
            using var device = FensalirDevice.CreateHeadless(Width, Height, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var shadowPass = new ShadowPass(device, bindless, shadowMapSize: 256, frameCount: frameRing.FrameCount);
            using var pbrPass = new PbrMeshPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);
            using var mesh = GltfMeshLoader.LoadFromFile(device, bindless, quadPath);

            var (quadTex, quadSrv) = CreateFourQuadrantZoneLightmapTexture(device, bindless);
            try
            {
                var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, Width, Height, out var hdrBytes);
                using var rbNegNeg = CreateReadback(device.Device, hdrBytes);
                using var rbPosNeg = CreateReadback(device.Device, hdrBytes);
                using var rbNegPos = CreateReadback(device.Device, hdrBytes);
                using var rbPosPos = CreateReadback(device.Device, hdrBytes);

                var center = new Vector2(50.0f, -50.0f);
                const float gridWorldSize = 160.0f;
                const float qOffset = 40.0f; // +-0.25 * gridWorldSize -> uv (0.25 / 0.75); |center| > qOffset so zero/negated center fails
                var zoneParams = ZoneLightmapParams.FromAetheria(
                    quadSrv,
                    center,
                    gridWorldSize,
                    lodLow: 1.0f,
                    lodHigh: 2.0f,
                    skyBoost: 1.0f,
                    intensity: 1.0f);

                void RenderQuadrant(float dx, float dz, ID3D12Resource rb)
                {
                    var target = new Vector3(center.X + dx, 0f, center.Y + dz);
                    var camPos = new Vector3(target.X, 6f, target.Z + 0.01f);
                    var world = Matrix4x4.CreateTranslation(target);
                    RenderFrame(device, frameRing, shadowPass, pbrPass, mesh, camPos, rb, hdrFp, zoneParams, target, world);
                }

                RenderQuadrant(-qOffset, -qOffset, rbNegNeg); // uv = (0.25, 0.25) -> Red
                RenderQuadrant(+qOffset, -qOffset, rbPosNeg); // uv = (0.75, 0.25) -> Green
                RenderQuadrant(-qOffset, +qOffset, rbNegPos); // uv = (0.25, 0.75) -> Blue
                RenderQuadrant(+qOffset, +qOffset, rbPosPos); // uv = (0.75, 0.75) -> Yellow (R+G)

                var cNegNeg = SampleAverageRgb(rbNegNeg, hdrFp, 48, 80, 48, 80);
                var cPosNeg = SampleAverageRgb(rbPosNeg, hdrFp, 48, 80, 48, 80);
                var cNegPos = SampleAverageRgb(rbNegPos, hdrFp, 48, 80, 48, 80);
                var cPosPos = SampleAverageRgb(rbPosPos, hdrFp, 48, 80, 48, 80);

                Assert.True(
                    cNegNeg.X > 0.1f && cNegNeg.X > cNegNeg.Y * 3f && cNegNeg.X > cNegNeg.Z * 3f,
                    $"Expected (-x,-z) -> uv(0.25,0.25) Red, got ({cNegNeg.X:F4},{cNegNeg.Y:F4},{cNegNeg.Z:F4})");
                Assert.True(
                    cPosNeg.Y > 0.1f && cPosNeg.Y > cPosNeg.X * 3f && cPosNeg.Y > cPosNeg.Z * 3f,
                    $"Expected (+x,-z) -> uv(0.75,0.25) Green, got ({cPosNeg.X:F4},{cPosNeg.Y:F4},{cPosNeg.Z:F4})");
                Assert.True(
                    cNegPos.Z > 0.1f && cNegPos.Z > cNegPos.X * 3f && cNegPos.Z > cNegPos.Y * 3f,
                    $"Expected (-x,+z) -> uv(0.25,0.75) Blue, got ({cNegPos.X:F4},{cNegPos.Y:F4},{cNegPos.Z:F4})");
                Assert.True(
                    cPosPos.X > 0.1f && cPosPos.Y > 0.1f && cPosPos.X > cPosPos.Z * 3f && cPosPos.Y > cPosPos.Z * 3f,
                    $"Expected (+x,+z) -> uv(0.75,0.75) Yellow (R+G), got ({cPosPos.X:F4},{cPosPos.Y:F4},{cPosPos.Z:F4})");

                var errors = device.DrainValidationErrors();
                Assert.True(errors.Count == 0, $"Expected 0 D3D12/GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
            }
            finally
            {
                if (quadSrv.IsValid) bindless.Free(quadSrv);
                quadTex.Dispose();
            }
        }
        finally
        {
            TryDelete(quadPath);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ZoneLightmap_TwoMipHemisphere_SkyBoost_AndMetallicHull_ZeroGbvErrors()
    {
        var dorsalDielectricPath = WriteHorizontalQuadGltf(facingUp: true, metallic: 0.0f, roughness: 0.5f);
        var dorsalMetallicPath = WriteHorizontalQuadGltf(facingUp: true, metallic: 0.9f, roughness: 0.25f);
        var bellyDielectricPath = WriteHorizontalQuadGltf(facingUp: false, metallic: 0.0f, roughness: 0.5f);

        try
        {
            using var device = FensalirDevice.CreateHeadless(Width, Height, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var shadowPass = new ShadowPass(device, bindless, shadowMapSize: 256, frameCount: frameRing.FrameCount);
            using var pbrPass = new PbrMeshPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);

            using var dorsalDielectricMesh = GltfMeshLoader.LoadFromFile(device, bindless, dorsalDielectricPath);
            using var dorsalMetallicMesh = GltfMeshLoader.LoadFromFile(device, bindless, dorsalMetallicPath);
            using var bellyDielectricMesh = GltfMeshLoader.LoadFromFile(device, bindless, bellyDielectricPath);

            var (zoneTex, zoneSrv) = CreateTwoMipZoneLightmapTexture(device, bindless);
            try
            {
                var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, Width, Height, out var hdrBytes);
                using var rbDorsalBoost2 = CreateReadback(device.Device, hdrBytes);
                using var rbDorsalBoost1 = CreateReadback(device.Device, hdrBytes);
                using var rbBellyBoost2 = CreateReadback(device.Device, hdrBytes);
                using var rbDorsalMetallic = CreateReadback(device.Device, hdrBytes);

                var zoneParamsBoost2 = ZoneLightmapParams.FromAetheria(
                    zoneSrv,
                    Vector2.Zero,
                    40.0f,
                    lodLow: 1.0f,
                    lodHigh: 6.5f,
                    skyBoost: 2.0f,
                    intensity: 0.5f);
                var zoneParamsBoost1 = zoneParamsBoost2 with { SkyBoost = 1.0f };

                var dorsalCam = new Vector3(0f, 6f, 0.01f);
                var bellyCam = new Vector3(0f, -6f, 0.01f);

                RenderFrame(device, frameRing, shadowPass, pbrPass, dorsalDielectricMesh, dorsalCam, rbDorsalBoost2, hdrFp, zoneParamsBoost2);
                RenderFrame(device, frameRing, shadowPass, pbrPass, dorsalDielectricMesh, dorsalCam, rbDorsalBoost1, hdrFp, zoneParamsBoost1);
                RenderFrame(device, frameRing, shadowPass, pbrPass, bellyDielectricMesh, bellyCam, rbBellyBoost2, hdrFp, zoneParamsBoost2);
                RenderFrame(device, frameRing, shadowPass, pbrPass, dorsalMetallicMesh, dorsalCam, rbDorsalMetallic, hdrFp, zoneParamsBoost2);

                var dorsal2 = SampleAverageRgb(rbDorsalBoost2, hdrFp, 48, 80, 48, 80);
                var dorsal1 = SampleAverageRgb(rbDorsalBoost1, hdrFp, 48, 80, 48, 80);
                var belly2 = SampleAverageRgb(rbBellyBoost2, hdrFp, 48, 80, 48, 80);
                var metallic2 = SampleAverageRgb(rbDorsalMetallic, hdrFp, 48, 80, 48, 80);

                // Belly (n.y = -1) pulls low-mip pure Red.
                Assert.True(
                    belly2.X > belly2.Z * 3.0f && belly2.X > 0.1f,
                    $"Expected belly (n.y=-1) to pull low-mip Red (R > B*3), got R={belly2.X:F4}, G={belly2.Y:F4}, B={belly2.Z:F4}");

                // Dorsal (n.y = +1) pulls high-mip pure Blue.
                Assert.True(
                    dorsal2.Z > dorsal2.X * 3.0f && dorsal2.Z > 0.1f,
                    $"Expected dorsal (n.y=+1) to pull high-mip Blue (B > R*3), got R={dorsal2.X:F4}, G={dorsal2.Y:F4}, B={dorsal2.Z:F4}");

                // SkyBoost = 2.0f approximately doubles dorsal radiance vs SkyBoost = 1.0f.
                var boostRatio = dorsal2.Z / MathF.Max(dorsal1.Z, 1e-6f);
                Assert.InRange(boostRatio, 1.90f, 2.10f);

                // Metallic hull (metallic = 0.9) receives non-zero Fresnel zone reflection.
                Assert.True(
                    metallic2.Z > 0.05f,
                    $"Expected metallic dorsal hull to receive non-zero Fresnel zone reflection (B > 0.05), got R={metallic2.X:F4}, G={metallic2.Y:F4}, B={metallic2.Z:F4}");

                var errors = device.DrainValidationErrors();
                Assert.True(errors.Count == 0, $"Expected 0 D3D12/GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
            }
            finally
            {
                if (zoneSrv.IsValid) bindless.Free(zoneSrv);
                zoneTex.Dispose();
            }
        }
        finally
        {
            TryDelete(dorsalDielectricPath);
            TryDelete(dorsalMetallicPath);
            TryDelete(bellyDielectricPath);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ZoneLightmap_NullAndDisabled_MatchUnlitBaselineByteForByte_ZeroGbvErrors()
    {
        var dorsalDielectricPath = WriteHorizontalQuadGltf(facingUp: true, metallic: 0.0f, roughness: 0.5f);

        try
        {
            using var device = FensalirDevice.CreateHeadless(Width, Height, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var shadowPass = new ShadowPass(device, bindless, shadowMapSize: 256, frameCount: frameRing.FrameCount);
            using var pbrPass = new PbrMeshPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);
            using var mesh = GltfMeshLoader.LoadFromFile(device, bindless, dorsalDielectricPath);

            var (zoneTex, zoneSrv) = CreateTwoMipZoneLightmapTexture(device, bindless);
            try
            {
                var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, Width, Height, out var hdrBytes);
                using var rbNullParams = CreateReadback(device.Device, hdrBytes);
                using var rbNullSrv = CreateReadback(device.Device, hdrBytes);
                using var rbZeroIntensity = CreateReadback(device.Device, hdrBytes);

                var camPos = new Vector3(0f, 6f, 0.01f);

                RenderFrame(device, frameRing, shadowPass, pbrPass, mesh, camPos, rbNullParams, hdrFp, zoneLightmap: null);
                RenderFrame(
                    device, frameRing, shadowPass, pbrPass, mesh, camPos, rbNullSrv, hdrFp,
                    zoneLightmap: new ZoneLightmapParams(null, new Vector2(-20f, -20f), new Vector2(40f, 40f), Intensity: 0.5f));
                RenderFrame(
                    device, frameRing, shadowPass, pbrPass, mesh, camPos, rbZeroIntensity, hdrFp,
                    zoneLightmap: new ZoneLightmapParams(zoneSrv, new Vector2(-20f, -20f), new Vector2(40f, 40f), Intensity: 0.0f));

                var baselineCenter = SampleAverageRgb(rbNullParams, hdrFp, 48, 80, 48, 80);
                Assert.Equal(0f, baselineCenter.X);
                Assert.Equal(0f, baselineCenter.Y);
                Assert.Equal(0f, baselineCenter.Z);

                var bytesBaseline = ReadActiveHdrBytes(rbNullParams, hdrFp);
                var bytesNullSrv = ReadActiveHdrBytes(rbNullSrv, hdrFp);
                var bytesZeroIntensity = ReadActiveHdrBytes(rbZeroIntensity, hdrFp);

                Assert.Equal(bytesBaseline, bytesNullSrv);
                Assert.Equal(bytesBaseline, bytesZeroIntensity);

                var errors = device.DrainValidationErrors();
                Assert.True(errors.Count == 0, $"Expected 0 D3D12/GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
            }
            finally
            {
                if (zoneSrv.IsValid) bindless.Free(zoneSrv);
                zoneTex.Dispose();
            }
        }
        finally
        {
            TryDelete(dorsalDielectricPath);
        }
    }

    private static void RenderFrame(
        FensalirDevice device,
        FrameRing frameRing,
        ShadowPass shadowPass,
        PbrMeshPass pbrPass,
        GltfGpuMesh mesh,
        Vector3 camPos,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint hdrFp,
        ZoneLightmapParams? zoneLightmap,
        Vector3? targetPos = null,
        Matrix4x4? world = null)
    {
        var target = targetPos ?? Vector3.Zero;
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitZ);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(
            MathF.PI * 0.45f,
            (float)Width / Height,
            0.1f,
            100.0f);
        var viewProj = view * proj;
        var drawItems = new[] { new PbrMeshPass.DrawItem(mesh, world ?? Matrix4x4.Identity) };

        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

        // Zero direct sun + zero IBL intensity kills legacy fallback lighting so only ZoneLightmap contributes.
        var shadowSrv = shadowPass.Record(
            cmd,
            slot.Index,
            camPos,
            target,
            Vector3.UnitZ,
            MathF.PI * 0.45f,
            (float)Width / Height,
            0.1f,
            100.0f,
            Vector3.Normalize(new Vector3(0.0f, 1.0f, 0.0f)),
            Vector3.One,
            sunIntensity: 0.0f,
            iblIntensity: 0.0f,
            drawItems: drawItems);

        pbrPass.Record(
            cmd,
            slot.Index,
            viewProj,
            camPos,
            drawItems,
            new Color4(0f, 0f, 0f, 1f),
            ibl: null,
            shadowDataSrv: shadowSrv,
            usedDepthPrepass: false,
            zoneLightmap: zoneLightmap);

        pbrPass.HdrColor.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, hdrFp),
            0, 0, 0,
            new TextureCopyLocation(pbrPass.HdrColor.Resource, 0));
        pbrPass.HdrColor.Transition(cmd, ResourceStates.Common);

        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();
    }

    private static (ID3D12Resource Texture, BindlessSrv Srv) CreateTwoMipZoneLightmapTexture(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless)
    {
        const uint size = 128;
        const ushort mipCount = 8;

        var texDesc = ResourceDescription.Texture2D(
            Format.R8G8B8A8_UNorm,
            size,
            size,
            arraySize: 1,
            mipLevels: mipCount);

        var tex = fensalirDevice.Device.CreateCommittedResource(
            HeapType.Default,
            texDesc,
            ResourceStates.CopyDest);
        tex.Name = "CutA2b.ZoneTintTex";

        var footprints = new PlacedSubresourceFootPrint[mipCount];
        var mipSizes = new int[mipCount];
        ulong uploadCursor = 0;

        for (var mip = 0; mip < mipCount; mip++)
        {
            var dim = Math.Max(1, (int)(size >> mip));
            mipSizes[mip] = dim;
            var rowBytes = (ulong)dim * 4UL;
            var alignedPitch = (rowBytes + 255UL) & ~255UL;
            uploadCursor = (uploadCursor + 511UL) & ~511UL;

            footprints[mip] = new PlacedSubresourceFootPrint
            {
                Offset = uploadCursor,
                Footprint = new SubresourceFootPrint(Format.R8G8B8A8_UNorm, (uint)dim, (uint)dim, 1, (uint)alignedPitch),
            };
            uploadCursor += alignedPitch * (ulong)dim;
        }

        using var uploadBuf = fensalirDevice.Device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(uploadCursor),
            ResourceStates.GenericRead);

        var mapped = uploadBuf.Map<byte>(0, (int)uploadCursor);
        try
        {
            for (var mip = 0; mip < mipCount; mip++)
            {
                var dim = mipSizes[mip];
                var fp = footprints[mip];
                var pitch = (int)fp.Footprint.RowPitch;
                var dstBase = (int)fp.Offset;

                byte r = 0, g = 0, b = 0;
                if (mip <= 2)
                {
                    r = 255;
                }
                else if (mip >= 6)
                {
                    b = 255;
                }

                for (var y = 0; y < dim; y++)
                {
                    var rowStart = dstBase + y * pitch;
                    for (var x = 0; x < dim; x++)
                    {
                        var px = rowStart + x * 4;
                        mapped[px + 0] = r;
                        mapped[px + 1] = g;
                        mapped[px + 2] = b;
                        mapped[px + 3] = 255;
                    }
                }
            }
        }
        finally
        {
            uploadBuf.Unmap(0, null);
        }

        using var alloc = fensalirDevice.Device.CreateCommandAllocator(CommandListType.Direct);
        using var cmd = fensalirDevice.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, alloc);

        for (uint mip = 0; mip < mipCount; mip++)
        {
            cmd.CopyTextureRegion(
                new TextureCopyLocation(tex, mip),
                0, 0, 0,
                new TextureCopyLocation(uploadBuf, footprints[mip]),
                null);
        }

        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
            tex,
            ResourceStates.CopyDest,
            ResourceStates.PixelShaderResource));
        cmd.Close();
        fensalirDevice.DirectQueue.ExecuteCommandList(cmd);
        fensalirDevice.WaitForIdle();

        var srv = bindless.AllocateSrv(tex, new ShaderResourceViewDescription
        {
            Format = Format.R8G8B8A8_UNorm,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = mipCount },
        });

        return (tex, srv);
    }

    private static (ID3D12Resource Texture, BindlessSrv Srv) CreateFourQuadrantZoneLightmapTexture(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless)
    {
        const uint size = 128;
        const ushort mipCount = 4;

        var texDesc = ResourceDescription.Texture2D(
            Format.R8G8B8A8_UNorm,
            size,
            size,
            arraySize: 1,
            mipLevels: mipCount);

        var tex = fensalirDevice.Device.CreateCommittedResource(
            HeapType.Default,
            texDesc,
            ResourceStates.CopyDest);
        tex.Name = "CutA2b.ZoneQuadrantTex";

        var footprints = new PlacedSubresourceFootPrint[mipCount];
        var mipSizes = new int[mipCount];
        ulong uploadCursor = 0;

        for (var mip = 0; mip < mipCount; mip++)
        {
            var dim = Math.Max(1, (int)(size >> mip));
            mipSizes[mip] = dim;
            var rowBytes = (ulong)dim * 4UL;
            var alignedPitch = (rowBytes + 255UL) & ~255UL;
            uploadCursor = (uploadCursor + 511UL) & ~511UL;

            footprints[mip] = new PlacedSubresourceFootPrint
            {
                Offset = uploadCursor,
                Footprint = new SubresourceFootPrint(Format.R8G8B8A8_UNorm, (uint)dim, (uint)dim, 1, (uint)alignedPitch),
            };
            uploadCursor += alignedPitch * (ulong)dim;
        }

        using var uploadBuf = fensalirDevice.Device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(uploadCursor),
            ResourceStates.GenericRead);

        var mapped = uploadBuf.Map<byte>(0, (int)uploadCursor);
        try
        {
            for (var mip = 0; mip < mipCount; mip++)
            {
                var dim = mipSizes[mip];
                var half = dim / 2;
                var fp = footprints[mip];
                var pitch = (int)fp.Footprint.RowPitch;
                var dstBase = (int)fp.Offset;

                for (var y = 0; y < dim; y++)
                {
                    var rowStart = dstBase + y * pitch;
                    var hiV = y >= half;
                    for (var x = 0; x < dim; x++)
                    {
                        var hiU = x >= half;
                        byte r = 0, g = 0, b = 0;
                        if (!hiU && !hiV) r = 255;                // (u<0.5, v<0.5) Red
                        else if (hiU && !hiV) g = 255;            // (u>=0.5, v<0.5) Green
                        else if (!hiU && hiV) b = 255;            // (u<0.5, v>=0.5) Blue
                        else { r = 255; g = 255; }                // (u>=0.5, v>=0.5) Yellow

                        var px = rowStart + x * 4;
                        mapped[px + 0] = r;
                        mapped[px + 1] = g;
                        mapped[px + 2] = b;
                        mapped[px + 3] = 255;
                    }
                }
            }
        }
        finally
        {
            uploadBuf.Unmap(0, null);
        }

        using var alloc = fensalirDevice.Device.CreateCommandAllocator(CommandListType.Direct);
        using var cmd = fensalirDevice.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, alloc);

        for (uint mip = 0; mip < mipCount; mip++)
        {
            cmd.CopyTextureRegion(
                new TextureCopyLocation(tex, mip),
                0, 0, 0,
                new TextureCopyLocation(uploadBuf, footprints[mip]),
                null);
        }

        cmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
            tex,
            ResourceStates.CopyDest,
            ResourceStates.PixelShaderResource));
        cmd.Close();
        fensalirDevice.DirectQueue.ExecuteCommandList(cmd);
        fensalirDevice.WaitForIdle();

        var srv = bindless.AllocateSrv(tex, new ShaderResourceViewDescription
        {
            Format = Format.R8G8B8A8_UNorm,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = mipCount },
        });

        return (tex, srv);
    }

    private static byte[] ReadActiveHdrBytes(ID3D12Resource readback, PlacedSubresourceFootPrint fp)
    {
        var rowPitch = (int)fp.Footprint.RowPitch;
        var rowBytes = (int)Width * 8;
        var totalBytes = rowPitch * (int)Height;
        var result = new byte[rowBytes * (int)Height];
        var raw = readback.Map<byte>(0, totalBytes);
        try
        {
            for (var y = 0; y < (int)Height; y++)
            {
                raw.Slice(y * rowPitch, rowBytes).CopyTo(result.AsSpan(y * rowBytes, rowBytes));
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static Vector3 SampleAverageRgb(
        ID3D12Resource readback,
        PlacedSubresourceFootPrint fp,
        int x0, int x1, int y0, int y1)
    {
        var rowPitch = (int)fp.Footprint.RowPitch;
        var totalBytes = rowPitch * (int)fp.Footprint.Height;
        var raw = readback.Map<byte>(0, totalBytes);
        double r = 0, g = 0, b = 0;
        var count = 0;
        try
        {
            for (var y = y0; y < y1; y++)
            {
                var row = MemoryMarshal.Cast<byte, ushort>(raw.Slice(y * rowPitch, (int)Width * 8));
                for (var x = x0; x < x1; x++)
                {
                    r += (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 0]);
                    g += (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 1]);
                    b += (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 2]);
                    count++;
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }

        var inv = 1.0 / Math.Max(1, count);
        return new Vector3((float)(r * inv), (float)(g * inv), (float)(b * inv));
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes)
        => device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var rowPitch = ((width * 8u) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
    }

    private static string WriteHorizontalQuadGltf(bool facingUp, float metallic, float roughness)
    {
        var ny = facingUp ? 1f : -1f;
        var positions = new[]
        {
            -20f, 0f, -20f,
             20f, 0f, -20f,
             20f, 0f,  20f,
            -20f, 0f,  20f,
        };
        var normals = new[]
        {
            0f, ny, 0f,
            0f, ny, 0f,
            0f, ny, 0f,
            0f, ny, 0f,
        };
        var uvs = new[]
        {
            0f, 0f,
            1f, 0f,
            1f, 1f,
            0f, 1f,
        };
        var indices = facingUp
            ? new ushort[] { 0, 2, 1, 0, 3, 2 }
            : new ushort[] { 0, 1, 2, 0, 2, 3 };

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            foreach (var f in positions) bw.Write(f);
            foreach (var f in normals) bw.Write(f);
            foreach (var f in uvs) bw.Write(f);
            foreach (var u in indices) bw.Write(u);
        }
        var b64 = Convert.ToBase64String(ms.ToArray());

        var metallicStr = metallic.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var roughnessStr = roughness.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var json = $$"""
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [0] }],
              "nodes": [{ "mesh": 0 }],
              "materials": [{
                "pbrMetallicRoughness": {
                  "baseColorFactor": [0.8, 0.8, 0.8, 1.0],
                  "metallicFactor": {{metallicStr}},
                  "roughnessFactor": {{roughnessStr}}
                }
              }],
              "meshes": [{
                "primitives": [{
                  "attributes": { "POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2 },
                  "indices": 3,
                  "material": 0
                }]
              }],
              "buffers": [{
                "uri": "data:application/octet-stream;base64,{{b64}}",
                "byteLength": 140
              }],
              "bufferViews": [
                { "buffer": 0, "byteOffset": 0,   "byteLength": 48, "target": 34962 },
                { "buffer": 0, "byteOffset": 48,  "byteLength": 48, "target": 34962 },
                { "buffer": 0, "byteOffset": 96,  "byteLength": 32, "target": 34962 },
                { "buffer": 0, "byteOffset": 128, "byteLength": 12, "target": 34963 }
              ],
              "accessors": [
                { "bufferView": 0, "componentType": 5126, "count": 4, "type": "VEC3", "min": [-20, 0, -20], "max": [20, 0, 20] },
                { "bufferView": 1, "componentType": 5126, "count": 4, "type": "VEC3" },
                { "bufferView": 2, "componentType": 5126, "count": 4, "type": "VEC2" },
                { "bufferView": 3, "componentType": 5123, "count": 6, "type": "SCALAR" }
              ]
            }
            """;

        var path = Path.Combine(Path.GetTempPath(), $"fensalir_cuta2b_quad_{Guid.NewGuid():N}.gltf");
        File.WriteAllText(path, json);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best-effort cleanup */ }
    }
}
