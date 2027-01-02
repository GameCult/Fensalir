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
public sealed class Cut2aVfxPrimitiveTests
{
    private const float NearPlane = 0.25f;
    private const float FarPlane = 100.0f;

    [Fact]
    [Trait("Category", "Cpu")]
    public void GpuLayouts_MatchExactStrideAndOffsets()
    {
        Assert.Equal(112, Marshal.SizeOf<VfxPrimitiveInstanceGpu>());
        Assert.Equal(112, Unsafe.SizeOf<VfxPrimitiveInstanceGpu>());
        Assert.Equal(0, (int)Marshal.OffsetOf<VfxPrimitiveInstanceGpu>(nameof(VfxPrimitiveInstanceGpu.Start)));
        Assert.Equal(12, (int)Marshal.OffsetOf<VfxPrimitiveInstanceGpu>(nameof(VfxPrimitiveInstanceGpu.RadiusStart)));
        Assert.Equal(16, (int)Marshal.OffsetOf<VfxPrimitiveInstanceGpu>(nameof(VfxPrimitiveInstanceGpu.End)));
        Assert.Equal(28, (int)Marshal.OffsetOf<VfxPrimitiveInstanceGpu>(nameof(VfxPrimitiveInstanceGpu.RadiusEnd)));
        Assert.Equal(32, (int)Marshal.OffsetOf<VfxPrimitiveInstanceGpu>(nameof(VfxPrimitiveInstanceGpu.Color)));
        Assert.Equal(48, (int)Marshal.OffsetOf<VfxPrimitiveInstanceGpu>(nameof(VfxPrimitiveInstanceGpu.SecondaryColor)));
        Assert.Equal(64, (int)Marshal.OffsetOf<VfxPrimitiveInstanceGpu>(nameof(VfxPrimitiveInstanceGpu.SoftFadeMeters)));
        Assert.Equal(80, (int)Marshal.OffsetOf<VfxPrimitiveInstanceGpu>(nameof(VfxPrimitiveInstanceGpu.Phase)));
        Assert.Equal(92, (int)Marshal.OffsetOf<VfxPrimitiveInstanceGpu>(nameof(VfxPrimitiveInstanceGpu.TextureSrv)));
        Assert.Equal(96, (int)Marshal.OffsetOf<VfxPrimitiveInstanceGpu>(nameof(VfxPrimitiveInstanceGpu.Kind)));
        Assert.Equal(108, (int)Marshal.OffsetOf<VfxPrimitiveInstanceGpu>(nameof(VfxPrimitiveInstanceGpu.Flags)));

        var rootBytes = Marshal.SizeOf<VfxRootConstants>();
        Assert.Equal(32, rootBytes);
        Assert.True(rootBytes <= 128);
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void FactoryHelpers_WriteInvalidIndexWhenTextureSrvOmitted()
    {
        var color = new Vector4(2.0f, 1.0f, 0.5f, 0.8f);
        var validSrv = new BindlessSrv(42u);

        var quad = VfxPrimitiveInstanceGpu.CreateBillboardQuad(Vector3.Zero, 1.0f, color);
        var petal = VfxPrimitiveInstanceGpu.CreateMuzzlePetal(Vector3.Zero, 1.0f, color, alignAxis: Vector3.UnitX);
        var beam = VfxPrimitiveInstanceGpu.CreateCapsuleBeam(Vector3.Zero, Vector3.UnitZ, 0.2f, color);
        var cone = VfxPrimitiveInstanceGpu.CreateConeShell(Vector3.Zero, Vector3.UnitY, 0.1f, 0.8f, color);
        var veil = VfxPrimitiveInstanceGpu.CreateCylinderVeil(Vector3.Zero, Vector3.UnitY, 0.5f, color);
        var ring = VfxPrimitiveInstanceGpu.CreateRingDisc(Vector3.Zero, Vector3.UnitY, 0.4f, 1.0f, color);

        Assert.Equal(BindlessSrv.InvalidIndex, quad.TextureSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, petal.TextureSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, beam.TextureSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, cone.TextureSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, veil.TextureSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, ring.TextureSrv);

        Assert.Equal((uint)VfxPrimitiveKind.BillboardQuad, quad.Kind);
        Assert.Equal((uint)VfxPrimitiveKind.BillboardQuad, petal.Kind);
        Assert.Equal((uint)VfxShapeMode.PetalStar, petal.ShapeMode);
        Assert.True((petal.Flags & (uint)VfxPrimitiveFlags.CameraFaceAxis) != 0u);
        Assert.Equal((uint)VfxPrimitiveKind.CapsuleBeam, beam.Kind);
        Assert.Equal((uint)VfxPrimitiveKind.ConeShell, cone.Kind);
        Assert.Equal((uint)VfxPrimitiveKind.CylinderVeil, veil.Kind);
        Assert.Equal((uint)VfxPrimitiveKind.RingDisc, ring.Kind);

        var defaultPassed = VfxPrimitiveInstanceGpu.CreateBillboardQuad(Vector3.Zero, 1.0f, color, textureSrv: default(BindlessSrv));
        Assert.False(default(BindlessSrv).IsValid);
        Assert.Equal(BindlessSrv.InvalidIndex, default(BindlessSrv).Index);
        Assert.Equal(BindlessSrv.InvalidIndex, defaultPassed.TextureSrv);

        var slotZeroSrv = new BindlessSrv(0u);
        Assert.True(slotZeroSrv.IsValid);
        Assert.Equal(0u, slotZeroSrv.Index);
        var slotZeroPassed = VfxPrimitiveInstanceGpu.CreateBillboardQuad(Vector3.Zero, 1.0f, color, textureSrv: slotZeroSrv);
        Assert.Equal(0u, slotZeroPassed.TextureSrv);

        var invalidPassed = VfxPrimitiveInstanceGpu.CreateBillboardQuad(Vector3.Zero, 1.0f, color, textureSrv: BindlessSrv.Invalid);
        Assert.Equal(BindlessSrv.InvalidIndex, invalidPassed.TextureSrv);

        var textured = VfxPrimitiveInstanceGpu.CreateBillboardQuad(
            Vector3.Zero, 1.0f, color, shapeMode: VfxShapeMode.Textured, textureSrv: validSrv);
        Assert.Equal(42u, textured.TextureSrv);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void BlendModes_PreserveHdrAlpha_AndMatchAdditiveVsAlphaMath()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var vfxPass = new VfxPrimitivePass(device, bindless, frameCount: frameRing.FrameCount);

        var camPos = new Vector3(0f, 0f, 5f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, NearPlane, FarPlane);
        var viewProj = view * proj;

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var addRb = CreateReadback(device.Device, hdrBytes);
        using var alphaRb = CreateReadback(device.Device, hdrBytes);
        using var clampedAlphaRb = CreateReadback(device.Device, hdrBytes);

        // Quad covering center pixel cleanly (radius 1.5 at z=0, softDisc Param0=0.25 so center mask=1.0).
        var addQuad = VfxPrimitiveInstanceGpu.CreateBillboardQuad(
            Vector3.Zero,
            radius: 1.5f,
            color: new Vector4(1.0f, 0.5f, 0.25f, 0.5f),
            blendMode: VfxBlendMode.Additive,
            shapeMode: VfxShapeMode.SoftDisc,
            softFadeMeters: 0f,
            flags: VfxPrimitiveFlags.DisableSoftFade);

        var alphaQuad = VfxPrimitiveInstanceGpu.CreateBillboardQuad(
            Vector3.Zero,
            radius: 1.5f,
            color: new Vector4(1.0f, 0.2f, 0.0f, 0.5f),
            blendMode: VfxBlendMode.Alpha,
            shapeMode: VfxShapeMode.SoftDisc,
            softFadeMeters: 0f,
            flags: VfxPrimitiveFlags.DisableSoftFade);

        var overAlphaQuad = VfxPrimitiveInstanceGpu.CreateBillboardQuad(
            Vector3.Zero,
            radius: 1.5f,
            color: new Vector4(1.0f, 0.2f, 0.0f, 0.8f),
            blendMode: VfxBlendMode.Alpha,
            shapeMode: VfxShapeMode.SoftDisc,
            softFadeMeters: 0f,
            alphaScale: 2.5f,
            flags: VfxPrimitiveFlags.DisableSoftFade);

        void RenderSingle(in VfxPrimitiveInstanceGpu inst, ID3D12Resource rb)
        {
            var slot = frameRing.BeginFrame();
            vfxPass.BeginFrame(slot.Index);
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0.2f, 0.2f, 0.2f, 1.0f));

            vfxPass.Record(cmd, slot.Index, camSrv, pbrPass, [inst], enableSoftDepthFade: false);
            CopyTex2D(cmd, pbrPass.HdrColor, rb, hdrFp);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        RenderSingle(in addQuad, addRb);
        RenderSingle(in alphaQuad, alphaRb);
        RenderSingle(in overAlphaQuad, clampedAlphaRb);
        device.WaitForIdle();

        var addPixels = ReadRgba16F(addRb, hdrFp, (int)w, (int)h);
        var alphaPixels = ReadRgba16F(alphaRb, hdrFp, (int)w, (int)h);
        var clampedAlphaPixels = ReadRgba16F(clampedAlphaRb, hdrFp, (int)w, (int)h);

        var centerIdx = ((int)(h / 2) * (int)w + (int)(w / 2)) * 4;
        // Additive: dst + src * alpha = (0.2, 0.2, 0.2) + (1.0, 0.5, 0.25) * 0.5 = (0.7, 0.45, 0.325), alpha preserved == 1.0
        Assert.InRange(addPixels[centerIdx + 0], 0.65f, 0.75f);
        Assert.InRange(addPixels[centerIdx + 1], 0.42f, 0.48f);
        Assert.InRange(addPixels[centerIdx + 2], 0.30f, 0.35f);
        Assert.InRange(addPixels[centerIdx + 3], 0.99f, 1.01f);

        // Alpha: lerp((0.2, 0.2, 0.2), (1.0, 0.2, 0.0), 0.5) = (0.6, 0.2, 0.1), alpha preserved == 1.0
        Assert.InRange(alphaPixels[centerIdx + 0], 0.55f, 0.65f);
        Assert.InRange(alphaPixels[centerIdx + 1], 0.18f, 0.22f);
        Assert.InRange(alphaPixels[centerIdx + 2], 0.08f, 0.12f);
        Assert.InRange(alphaPixels[centerIdx + 3], 0.99f, 1.01f);

        // Alpha with AlphaScale = 2.5f must clamp alpha to 1.0 (zero negative HDR channels, matches src rgb at center).
        for (var i = 0; i < clampedAlphaPixels.Length; i++)
        {
            Assert.True(clampedAlphaPixels[i] >= 0.0f, $"Alpha blend with AlphaScale=2.5 produced negative channel {clampedAlphaPixels[i]} at idx {i}");
        }
        Assert.InRange(clampedAlphaPixels[centerIdx + 0], 0.95f, 1.05f);
        Assert.InRange(clampedAlphaPixels[centerIdx + 1], 0.18f, 0.22f);
        Assert.InRange(clampedAlphaPixels[centerIdx + 2], 0.0f, 0.02f);
        Assert.InRange(clampedAlphaPixels[centerIdx + 3], 0.99f, 1.01f);

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void DepthOcclusion_NoDepthTest_AndSoftDepthFade_RespectBlockerAndSky()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var vfxPass = new VfxPrimitivePass(device, bindless, frameCount: frameRing.FrameCount);

        // Solid dark blocker box at z = 0 (front face at z = +0.5).
        using var blocker = CreateBoxMesh(
            device,
            bindless,
            "VfxBlocker",
            new Vector3(0.75f, 3.0f, 0.5f),
            new Vector3(0.05f, 0.05f, 0.05f),
            Vector3.Zero);

        var camPos = new Vector3(0f, 0f, 8f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, NearPlane, FarPlane);
        var viewProj = view * proj;

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var occludedRb = CreateReadback(device.Device, hdrBytes);
        using var noDepthRb = CreateReadback(device.Device, hdrBytes);
        using var softFadeRb = CreateReadback(device.Device, hdrBytes);

        // 1. Behind blocker (z = -2): depth-tested occluded vs NoDepthTest visible.
        var behindQuadDepth = VfxPrimitiveInstanceGpu.CreateBillboardQuad(
            new Vector3(0f, 0f, -2f),
            radius: 0.9f,
            color: new Vector4(4.0f, 0.5f, 0.1f, 1.0f),
            flags: VfxPrimitiveFlags.DisableSoftFade);

        var behindQuadNoDepth = VfxPrimitiveInstanceGpu.CreateBillboardQuad(
            new Vector3(0f, 0f, -2f),
            radius: 0.9f,
            color: new Vector4(4.0f, 0.5f, 0.1f, 1.0f),
            flags: VfxPrimitiveFlags.NoDepthTest | VfxPrimitiveFlags.DisableSoftFade);

        // 2. Wide quad just in front of blocker (z = +0.65, blocker front face is z = +0.5 => dist diff = 0.15m < SoftFadeMeters = 1.0m).
        //    Wings extend past blocker (|x| > 0.75) over sky (rawZ == 0) where softFade must stay 1.0!
        var nearBlockerQuad = VfxPrimitiveInstanceGpu.CreateBillboardQuad(
            new Vector3(0f, 0f, 0.65f),
            radius: 3.5f,
            color: new Vector4(0.0f, 4.0f, 0.0f, 1.0f),
            softFadeMeters: 1.0f,
            param0: 0.25f,
            flags: VfxPrimitiveFlags.None);

        void RenderWithBlocker(in VfxPrimitiveInstanceGpu inst, ID3D12Resource rb, bool enableSoftFade)
        {
            var slot = frameRing.BeginFrame();
            vfxPass.BeginFrame(slot.Index);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.Record(
                cmd,
                slot.Index,
                viewProj,
                camPos,
                [new PbrMeshPass.DrawItem(blocker, Matrix4x4.Identity)],
                new Color4(0f, 0f, 0f, 1f),
                clearTargets: true);

            var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
            vfxPass.Record(cmd, slot.Index, camSrv, pbrPass, [inst], enableSoftDepthFade: enableSoftFade);
            CopyTex2D(cmd, pbrPass.HdrColor, rb, hdrFp);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        RenderWithBlocker(in behindQuadDepth, occludedRb, enableSoftFade: false);
        RenderWithBlocker(in behindQuadNoDepth, noDepthRb, enableSoftFade: false);
        RenderWithBlocker(in nearBlockerQuad, softFadeRb, enableSoftFade: true);
        device.WaitForIdle();

        var occludedPx = ReadRgba16F(occludedRb, hdrFp, (int)w, (int)h);
        var noDepthPx = ReadRgba16F(noDepthRb, hdrFp, (int)w, (int)h);
        var softFadePx = ReadRgba16F(softFadeRb, hdrFp, (int)w, (int)h);

        var centerIdx = ((int)(h / 2) * (int)w + (int)(w / 2)) * 4;
        // Center pixel over blocker must stay dark when depth-tested behind blocker, and glow when NoDepthTest is set.
        Assert.True(occludedPx[centerIdx + 0] < 0.2f, $"Expected occluded red < 0.2, got {occludedPx[centerIdx + 0]}");
        Assert.True(noDepthPx[centerIdx + 0] > 3.0f, $"Expected NoDepthTest red > 3.0, got {noDepthPx[centerIdx + 0]}");

        // Soft depth fade: center pixel (0.15m in front of blocker, SoftFadeMeters=1.0) must be strongly dimmed
        // compared to an un-occluded sky pixel inside the same quad (x = 5/8 width -> world x ~1.06m, outside box |x| <= 0.75).
        var skySampleIdx = ((int)(h / 2) * (int)w + (int)(w * 5 / 8)) * 4;
        var centerGreen = softFadePx[centerIdx + 1];
        var skyGreen = softFadePx[skySampleIdx + 1];
        Assert.True(centerGreen > 0.05f && centerGreen < 1.2f, $"Expected soft-faded green in (0.05, 1.2), got {centerGreen}");
        Assert.True(skyGreen > 2.5f, $"Expected unfaded sky green > 2.5, got {skyGreen}");
        Assert.True(skyGreen > centerGreen * 2.5f, $"Expected sky ({skyGreen}) >> soft-faded center ({centerGreen})");

        AssertNoDebugErrors(device);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void AllFivePrimitiveKinds_AndEmptyOrMultiRecord_ProduceValidHdrPixels()
    {
        const uint w = 256;
        const uint h = 256;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var vfxPass = new VfxPrimitivePass(device, bindless, frameCount: frameRing.FrameCount, maxPrimitives: 16);

        var camPos = new Vector3(0f, 1.5f, 9f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, NearPlane, FarPlane);
        var viewProj = view * proj;

        var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var rb = CreateReadback(device.Device, hdrBytes);

        // Place each of the 5 primitive kinds in distinct screen quadrants + center.
        var batchA = new VfxPrimitiveInstanceGpu[]
        {
            VfxPrimitiveInstanceGpu.CreateMuzzlePetal(
                new Vector3(-2.0f, 1.5f, 0f),
                radius: 0.9f,
                color: new Vector4(3.0f, 1.2f, 0.2f, 1.0f),
                petalCount: 6),
            VfxPrimitiveInstanceGpu.CreateCapsuleBeam(
                new Vector3(1.2f, 0.8f, 0f),
                new Vector3(2.8f, 2.2f, 0f),
                radius: 0.25f,
                color: new Vector4(0.2f, 2.5f, 4.0f, 1.0f)),
            VfxPrimitiveInstanceGpu.CreateConeShell(
                new Vector3(-2.0f, -1.8f, 0f),
                new Vector3(-2.0f, -0.4f, 0f),
                radiusStart: 0.2f,
                radiusEnd: 0.95f,
                color: new Vector4(2.5f, 0.4f, 3.0f, 0.9f),
                fresnelPower: 1.5f),
        };

        var batchB = new VfxPrimitiveInstanceGpu[]
        {
            VfxPrimitiveInstanceGpu.CreateCylinderVeil(
                new Vector3(2.0f, -1.8f, 0f),
                new Vector3(2.0f, -0.4f, 0f),
                radius: 0.7f,
                color: new Vector4(0.3f, 2.8f, 1.2f, 0.85f),
                fresnelPower: 1.5f,
                blendMode: VfxBlendMode.Alpha),
            VfxPrimitiveInstanceGpu.CreateRingDisc(
                new Vector3(0f, 0f, 0f),
                Vector3.Normalize(new Vector3(0f, 0.5f, 1f)),
                innerRadius: 0.45f,
                outerRadius: 1.05f,
                color: new Vector4(4.0f, 3.0f, 0.5f, 1.0f)),
        };

        {
            var slot = frameRing.BeginFrame();
            vfxPass.BeginFrame(slot.Index);
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

            // Empty span is a clean no-op.
            vfxPass.Record(cmd, slot.Index, camSrv, pbrPass, ReadOnlySpan<VfxPrimitiveInstanceGpu>.Empty);
            // Multi-Record append safety within the same frame.
            vfxPass.Record(cmd, slot.Index, camSrv, pbrPass, batchA, enableSoftDepthFade: false);
            vfxPass.Record(cmd, slot.Index, camSrv, pbrPass, batchB, enableSoftDepthFade: false);

            // Overflow beyond maxPrimitives (16) throws cleanly with BeginFrame guidance.
            var tooMany = new VfxPrimitiveInstanceGpu[12];
            Assert.Throws<InvalidOperationException>(() =>
                vfxPass.Record(cmd, slot.Index, camSrv, pbrPass, tooMany, enableSoftDepthFade: false));

            CopyTex2D(cmd, pbrPass.HdrColor, rb, hdrFp);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var pixels = ReadRgba16F(rb, hdrFp, (int)w, (int)h);
        var nonBlackPixels = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var r = pixels[i + 0];
            var g = pixels[i + 1];
            var b = pixels[i + 2];
            var a = pixels[i + 3];
            Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) && float.IsFinite(a));
            Assert.InRange(a, 0.99f, 1.01f);
            if (r + g + b > 0.05f)
            {
                nonBlackPixels++;
            }
        }

        // Verify all 4 quadrants + center have lit pixels (all 5 primitive kinds contributed).
        Assert.True(nonBlackPixels > 500, $"Expected > 500 lit pixels across 5 primitive kinds, got {nonBlackPixels}");
        Assert.True(HasLitPixelInRegion(pixels, (int)w, 0, (int)w / 2, 0, (int)h / 2), "Top-left (MuzzlePetal) had no lit pixels.");
        Assert.True(HasLitPixelInRegion(pixels, (int)w, (int)w / 2, (int)w, 0, (int)h / 2), "Top-right (CapsuleBeam) had no lit pixels.");
        Assert.True(HasLitPixelInRegion(pixels, (int)w, 0, (int)w / 2, (int)h / 2, (int)h), "Bottom-left (ConeShell) had no lit pixels.");
        Assert.True(HasLitPixelInRegion(pixels, (int)w, (int)w / 2, (int)w, (int)h / 2, (int)h), "Bottom-right (CylinderVeil) had no lit pixels.");
        Assert.True(HasLitPixelInRegion(pixels, (int)w, (int)w / 3, (int)(w * 2 / 3), (int)h / 3, (int)(h * 2 / 3)), "Center (RingDisc) had no lit pixels.");

        // Pin PetalStar rotation (phase = 0 vs MathF.PI / petals) and RingDisc feather (0.05 vs 0.45) regressions.
        using var petal0Rb = CreateReadback(device.Device, hdrBytes);
        using var petalRotRb = CreateReadback(device.Device, hdrBytes);
        using var ringTightRb = CreateReadback(device.Device, hdrBytes);
        using var ringSoftRb = CreateReadback(device.Device, hdrBytes);

        var pCamPos = new Vector3(0f, 0f, 5f);
        var pView = Matrix4x4.CreateLookAt(pCamPos, Vector3.Zero, Vector3.UnitY);
        var pProj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1f, NearPlane, FarPlane);
        var pViewProj = pView * pProj;

        void RenderSingleOnPbr(in VfxPrimitiveInstanceGpu inst, ID3D12Resource outRb)
        {
            var slot = frameRing.BeginFrame();
            vfxPass.BeginFrame(slot.Index);
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, pViewProj, pViewProj, pViewProj, pCamPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

            vfxPass.Record(cmd, slot.Index, camSrv, pbrPass, [inst], enableSoftDepthFade: false);
            CopyTex2D(cmd, pbrPass.HdrColor, outRb, hdrFp);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        const int petals = 4;
        var petal0 = VfxPrimitiveInstanceGpu.CreateMuzzlePetal(
            Vector3.Zero, radius: 2.0f, color: new Vector4(3.0f, 1.5f, 0.4f, 1.0f),
            petalCount: petals, coreRadius: 0.2f, phase: 0f, flags: VfxPrimitiveFlags.DisableSoftFade);
        var petalRot = VfxPrimitiveInstanceGpu.CreateMuzzlePetal(
            Vector3.Zero, radius: 2.0f, color: new Vector4(3.0f, 1.5f, 0.4f, 1.0f),
            petalCount: petals, coreRadius: 0.2f, phase: MathF.PI / petals, flags: VfxPrimitiveFlags.DisableSoftFade);

        var ringTightFeather = VfxPrimitiveInstanceGpu.CreateRingDisc(
            Vector3.Zero, Vector3.UnitZ, innerRadius: 0.5f, outerRadius: 2.0f,
            color: new Vector4(2.0f, 2.0f, 2.0f, 1.0f), feather: 0.05f, flags: VfxPrimitiveFlags.DisableSoftFade);
        var ringWideFeather = VfxPrimitiveInstanceGpu.CreateRingDisc(
            Vector3.Zero, Vector3.UnitZ, innerRadius: 0.5f, outerRadius: 2.0f,
            color: new Vector4(2.0f, 2.0f, 2.0f, 1.0f), feather: 0.45f, flags: VfxPrimitiveFlags.DisableSoftFade);

        RenderSingleOnPbr(in petal0, petal0Rb);
        RenderSingleOnPbr(in petalRot, petalRotRb);
        RenderSingleOnPbr(in ringTightFeather, ringTightRb);
        RenderSingleOnPbr(in ringWideFeather, ringSoftRb);
        device.WaitForIdle();

        var petal0Px = ReadRgba16F(petal0Rb, hdrFp, (int)w, (int)h);
        var petalRotPx = ReadRgba16F(petalRotRb, hdrFp, (int)w, (int)h);
        var ringTightPx = ReadRgba16F(ringTightRb, hdrFp, (int)w, (int)h);
        var ringWidePx = ReadRgba16F(ringSoftRb, hdrFp, (int)w, (int)h);

        var petalDiffSum = 0.0;
        for (var i = 0; i < petal0Px.Length; i += 4)
        {
            petalDiffSum += MathF.Abs(petal0Px[i + 0] - petalRotPx[i + 0]);
        }
        Assert.True(petalDiffSum > 50.0, $"Expected MuzzlePetal phase=0 vs PI/petals to produce distinct pixels, got diffSum={petalDiffSum:F2}");

        var ringTightSum = 0.0;
        var ringWideSum = 0.0;
        for (var i = 0; i < ringTightPx.Length; i += 4)
        {
            ringTightSum += ringTightPx[i + 0];
            ringWideSum += ringWidePx[i + 0];
        }
        Assert.True(ringTightSum > ringWideSum * 1.35, $"Expected RingDisc feather=0.05 sum ({ringTightSum:F2}) >> feather=0.45 sum ({ringWideSum:F2})");

        AssertNoDebugErrors(device);
    }

    private static bool HasLitPixelInRegion(float[] pixels, int width, int x0, int x1, int y0, int y1)
    {
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var idx = (y * width + x) * 4;
                if (pixels[idx + 0] + pixels[idx + 1] + pixels[idx + 2] > 0.05f)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static GltfGpuMesh CreateBoxMesh(
        FensalirDevice device,
        BindlessHeap bindless,
        string name,
        Vector3 halfExtents,
        Vector3 baseColor,
        Vector3 emissive)
    {
        var hx = halfExtents.X;
        var hy = halfExtents.Y;
        var hz = halfExtents.Z;

        var vertices = new PbrVertex[]
        {
            new() { Position = new Vector3(-hx, -hy,  hz), Normal = Vector3.UnitZ, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3( hx, -hy,  hz), Normal = Vector3.UnitZ, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3( hx,  hy,  hz), Normal = Vector3.UnitZ, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3(-hx,  hy,  hz), Normal = Vector3.UnitZ, Uv = new Vector2(0, 0) },
            new() { Position = new Vector3( hx, -hy, -hz), Normal = -Vector3.UnitZ, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3(-hx, -hy, -hz), Normal = -Vector3.UnitZ, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3(-hx,  hy, -hz), Normal = -Vector3.UnitZ, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3( hx,  hy, -hz), Normal = -Vector3.UnitZ, Uv = new Vector2(0, 0) },
            new() { Position = new Vector3( hx, -hy,  hz), Normal = Vector3.UnitX, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3( hx, -hy, -hz), Normal = Vector3.UnitX, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3( hx,  hy, -hz), Normal = Vector3.UnitX, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3( hx,  hy,  hz), Normal = Vector3.UnitX, Uv = new Vector2(0, 0) },
            new() { Position = new Vector3(-hx, -hy, -hz), Normal = -Vector3.UnitX, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3(-hx, -hy,  hz), Normal = -Vector3.UnitX, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3(-hx,  hy,  hz), Normal = -Vector3.UnitX, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3(-hx,  hy, -hz), Normal = -Vector3.UnitX, Uv = new Vector2(0, 0) },
            new() { Position = new Vector3(-hx,  hy,  hz), Normal = Vector3.UnitY, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3( hx,  hy,  hz), Normal = Vector3.UnitY, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3( hx,  hy, -hz), Normal = Vector3.UnitY, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3(-hx,  hy, -hz), Normal = Vector3.UnitY, Uv = new Vector2(0, 0) },
            new() { Position = new Vector3(-hx, -hy, -hz), Normal = -Vector3.UnitY, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3( hx, -hy, -hz), Normal = -Vector3.UnitY, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3( hx, -hy,  hz), Normal = -Vector3.UnitY, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3(-hx, -hy,  hz), Normal = -Vector3.UnitY, Uv = new Vector2(0, 0) },
        };

        var indices = new uint[36];
        for (uint f = 0; f < 6; f++)
        {
            var v = f * 4;
            var i = f * 6;
            indices[i + 0] = v + 0;
            indices[i + 1] = v + 1;
            indices[i + 2] = v + 2;
            indices[i + 3] = v + 0;
            indices[i + 4] = v + 2;
            indices[i + 5] = v + 3;
        }

        var mat = new PbrMaterialGpu
        {
            BaseColorFactor = new Vector4(baseColor, 1.0f),
            EmissiveFactorAndMetallic = new Vector4(emissive, 0.0f),
            RoughnessFactor = 0.6f,
            NormalScale = 1.0f,
            BaseColorSrv = uint.MaxValue,
            MetallicRoughnessSrv = uint.MaxValue,
            NormalSrv = uint.MaxValue,
            EmissiveSrv = uint.MaxValue,
            DoubleSided = 0u,
            AlphaMode = 0u,
            AlphaCutoff = 0.5f,
        };

        return GltfMeshLoader.CreateProcedural(device, bindless, name, vertices, indices, mat);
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
}
