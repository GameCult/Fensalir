using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class VersePortalTests
{
    [Fact]
    public void PortalHelpers_StructSizesAndTwoSidedSymmetry_AreExact()
    {
        Assert.Equal(208, Unsafe.SizeOf<PbrInstanceGpu>());
        Assert.Equal(0, Unsafe.SizeOf<VerseEnvironmentGpu>() % 16);
        Assert.Equal(0, Unsafe.SizeOf<PortalQuadGpu>() % 16);
        Assert.Equal(9u, IndirectDrawPass.BaseInstanceRootConstantOffset);

        var dummyItem = new PbrMeshPass.DrawItem(null!, Matrix4x4.Identity);
        Assert.Equal(uint.MaxValue, dummyItem.VerseMask);

        var portal = new PortalQuad
        {
            Center = new Vector3(0f, 0f, 0f),
            Right = Vector3.UnitX,
            Up = Vector3.UnitY,
            HalfWidth = 2.0f,
            HalfHeight = 2.0f,
            VerseA = 0u,
            VerseB = 1u,
        };

        var camFront = new Vector3(0f, 0f, 10f);
        var camBack = new Vector3(0f, 0f, -10f);

        Assert.True(PortalAperturePass.ResolvePortalDirection(in portal, 0u, camFront, out var targetFrom0, out var planeFromFront));
        Assert.Equal(1u, targetFrom0);
        // Plane normal must point away from camFront (+Z -> -Z), so point behind portal (-Z) has >= 0.
        Assert.True(Vector4.Dot(new Vector4(0f, 0f, -5f, 1f), planeFromFront) > 0f);
        Assert.True(Vector4.Dot(new Vector4(0f, 0f, 5f, 1f), planeFromFront) < 0f);

        Assert.True(PortalAperturePass.ResolvePortalDirection(in portal, 1u, camBack, out var targetFrom1, out var planeFromBack));
        Assert.Equal(0u, targetFrom1);
        // From back (-Z), plane normal flips (+Z), so +Z is >= 0 and -Z is < 0.
        Assert.True(Vector4.Dot(new Vector4(0f, 0f, 5f, 1f), planeFromBack) > 0f);
        Assert.True(Vector4.Dot(new Vector4(0f, 0f, -5f, 1f), planeFromBack) < 0f);

        Assert.False(PortalAperturePass.ResolvePortalDirection(in portal, 2u, camFront, out _, out _));

        // Straddling geometry checks.
        Assert.True(PortalAperturePass.IsCameraStraddlingPortal(in portal, new Vector3(0f, 0f, 0.1f), 0.25f));
        Assert.True(PortalAperturePass.IsCameraStraddlingPortal(in portal, new Vector3(1.9f, -1.9f, -0.2f), 0.25f));
        Assert.False(PortalAperturePass.IsCameraStraddlingPortal(in portal, new Vector3(0f, 0f, 1.0f), 0.25f));
        Assert.False(PortalAperturePass.IsCameraStraddlingPortal(in portal, new Vector3(5.0f, 0f, 0.1f), 0.25f));
        Assert.False(PortalAperturePass.IsCameraStraddlingPortal(in portal, new Vector3(0f, 0f, 0.1f), 0.0f));

        // ComputeClipPlane tie-break at dot == 0 must orient along cameraForward.
        var planeAtZeroNegZ = PortalAperturePass.ComputeClipPlane(Vector3.Zero, Vector3.UnitZ, Vector3.Zero, -Vector3.UnitZ);
        Assert.True(planeAtZeroNegZ.Z < -0.5f, $"Expected -Z normal at dot==0 when looking -Z, got {planeAtZeroNegZ}");
        var planeAtZeroPosZ = PortalAperturePass.ComputeClipPlane(Vector3.Zero, Vector3.UnitZ, Vector3.Zero, Vector3.UnitZ);
        Assert.True(planeAtZeroPosZ.Z > 0.5f, $"Expected +Z normal at dot==0 when looking +Z, got {planeAtZeroPosZ}");
    }

    [Fact]
    public void PortalAperture_OccludesByCloserCurrentVerse_ShowsTargetVerseAndSky_FlipsZeroMove()
    {
        const uint w = 256;
        const uint h = 256;
        const float nearPlane = 0.25f;
        const float farPlane = 100.0f;
        var fovY = 60.0f * (MathF.PI / 180.0f);

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var portalPass = new PortalAperturePass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.45f, -0.82f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var taaPass = new TaaPass(device, bindless, w, h);

        using var redMesh = CreateBoxMesh(
            device, bindless, "Verse0RedPillar",
            new Vector3(0.6f, 2.5f, 0.5f),
            new Vector3(0.95f, 0.06f, 0.06f),
            new Vector3(2.4f, 0.04f, 0.04f));
        using var rearWallMesh = CreateBoxMesh(
            device, bindless, "Verse0RearWall",
            new Vector3(5.0f, 1.0f, 0.3f),
            new Vector3(0.90f, 0.22f, 0.08f),
            new Vector3(1.8f, 0.25f, 0.05f));
        using var cyanMesh = CreateBoxMesh(
            device, bindless, "Verse1CyanPillar",
            new Vector3(0.5f, 1.0f, 0.4f),
            new Vector3(0.05f, 0.92f, 1.0f),
            new Vector3(0.04f, 1.8f, 2.4f));
        using var frontBlockerMesh = CreateBoxMesh(
            device, bindless, "Verse1FrontBlocker",
            new Vector3(0.35f, 0.6f, 0.35f),
            new Vector3(0.95f, 0.95f, 0.05f),
            new Vector3(3.0f, 3.0f, 0.05f));
        using var straddleOccluderMesh = CreateBoxMesh(
            device, bindless, "Verse0StraddleOccluder",
            new Vector3(0.03f, 0.20f, 0.02f),
            new Vector3(0.95f, 0.06f, 0.06f),
            new Vector3(2.4f, 0.04f, 0.04f));
        using var movingBackdropMesh = CreateBoxMesh(
            device, bindless, "Verse0MovingBackdrop",
            new Vector3(0.6f, 0.4f, 0.2f),
            new Vector3(0.8f, 0.2f, 0.1f),
            new Vector3(1.5f, 0.2f, 0.1f));

        var drawItems = new List<PbrMeshPass.DrawItem>
        {
            // Verse 0 outside right red pillar
            new(redMesh, Matrix4x4.CreateTranslation(3.5f, 0f, 0f), VerseMask: 1u << 0),
            // Verse 0 closer left occluder pillar overlapping portal left edge
            new(redMesh, Matrix4x4.CreateTranslation(-1.2f, 0f, 3.0f), VerseMask: 1u << 0),
            // Verse 0 rear wall behind portal
            new(rearWallMesh, Matrix4x4.CreateTranslation(0f, -1.0f, -8.0f), VerseMask: 1u << 0),
            // Verse 1 cyan pillar between portal (z=0) and rear wall (z=-8)
            new(cyanMesh, Matrix4x4.CreateTranslation(0.6f, -0.7f, -3.0f), VerseMask: 1u << 1),
            // Verse 1 front blocker closer than portal plane (z=+2.5), must be clipped by ClipPlane
            new(frontBlockerMesh, Matrix4x4.CreateTranslation(1.3f, 0.6f, 2.5f), VerseMask: 1u << 1),
        };

        var envs = new VerseEnvironmentGpu[PortalAperturePass.MaxVerses];
        Array.Fill(envs, VerseEnvironmentGpu.Default);
        envs[0] = VerseEnvironmentGpu.Default;
        envs[1] = VerseEnvironmentGpu.Default with
        {
            SkyOverrideColor = new Vector3(0.008f, 0.001f, 0.014f),
            SkyZenithColor = new Vector3(0.004f, 0.0005f, 0.008f),
            SkyOverrideBlend = 1.0f,
            FogTint = new Vector3(0.35f, 0.10f, 0.55f),
            FogDensityScale = 1.3f,
            FogEmissionColor = new Vector3(0.004f, 0.0005f, 0.008f),
            FogEmissionBoost = 0.01f,
            IblTint = new Vector3(0.45f, 0.25f, 0.65f),
        };

        var portal = new PortalQuad
        {
            Center = Vector3.Zero,
            Right = Vector3.UnitX,
            Up = Vector3.UnitY,
            HalfWidth = 2.0f,
            HalfHeight = 2.0f,
            VerseA = 0u,
            VerseB = 1u,
        };

        var camPos = new Vector3(0f, 0f, 10f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(fovY, 1.0f, nearPlane, farPlane);
        var viewProj = view * proj;
        Assert.True(Matrix4x4.Invert(viewProj, out var invViewProj));

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
        var velFootprint = GetPlacedFootprint(PbrMeshPass.VelocityFormat, w, h, out var velSize);
        var verseFootprint = GetPlacedFootprint(PortalAperturePass.VerseIdFormat, w, h, out var verseSize);

        using var hdrReadback = CreateReadback(device.Device, hdrSize);
        using var velReadback = CreateReadback(device.Device, velSize);
        using var verseReadback = CreateReadback(device.Device, verseSize);
        using var straddleHdrReadback = CreateReadback(device.Device, hdrSize);
        using var straddleVerseReadback = CreateReadback(device.Device, verseSize);
        using var straddleOccHdrReadback = CreateReadback(device.Device, hdrSize);
        using var straddleOccVerseReadback = CreateReadback(device.Device, verseSize);
        using var straddleNearHdrReadback = CreateReadback(device.Device, hdrSize);
        using var straddleNearVerseReadback = CreateReadback(device.Device, verseSize);
        using var straddleZeroHdrReadback = CreateReadback(device.Device, hdrSize);
        using var straddleZeroVerseReadback = CreateReadback(device.Device, verseSize);
        using var taaPrevReadback = CreateReadback(device.Device, hdrSize);
        using var taaMovedReadback = CreateReadback(device.Device, hdrSize);
        using var flippedHdrReadback = CreateReadback(device.Device, hdrSize);
        using var flippedVerseReadback = CreateReadback(device.Device, verseSize);

        void RenderFrame(
            uint currentVerse,
            Vector3 frameCamPos,
            Matrix4x4 frameViewProj,
            Matrix4x4 frameInvViewProj,
            ReadOnlySpan<PortalQuad> framePortals,
            uint taaFrameIndex,
            bool runVolumetrics,
            ID3D12Resource? outHdrReadback,
            ID3D12Resource? outVerseReadback,
            bool readTaaOutput = false,
            IReadOnlyList<PbrMeshPass.DrawItem>? frameItems = null,
            ID3D12Resource? outVelReadback = null)
        {
            var items = frameItems ?? drawItems;
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct, slot.DirectAllocator);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);

            pbrPass.Record(
                cmd, slot.Index, frameViewProj, frameCamPos, items,
                new Color4(0f, 0f, 0f, 1f),
                iblTint: envs[currentVerse].IblTint,
                activeVerse: currentVerse,
                clearTargets: true);

            var visibleVerses = portalPass.RecordMaskAndResetDepth(
                cmd, slot.Index, pbrPass, currentVerse,
                frameViewProj, frameCamPos, nearPlane, framePortals, envs);

            var portalBufSrv = portalPass.GetPortalBufferSrv(slot.Index);
            foreach (var targetVerse in visibleVerses)
            {
                pbrPass.Record(
                    cmd, slot.Index, frameViewProj, frameCamPos, items,
                    new Color4(0f, 0f, 0f, 1f),
                    iblTint: envs[targetVerse].IblTint,
                    activeVerse: targetVerse,
                    verseIdSrv: portalPass.VerseIdSrv,
                    portalBufferSrv: portalBufSrv,
                    clearTargets: false);
            }

            portalPass.RecordVerseSky(
                cmd, slot.Index, pbrPass, frameInvViewProj,
                atmospherePass, sunDir, sunIntensity: 18f, skyExposure: 3.0f);

            if (outVelReadback is not null)
            {
                CopyTex2D(cmd, pbrPass.VelocityTarget, outVelReadback, velFootprint);
            }

            if (runVolumetrics)
            {
                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
                volumetricPass.RecordAsyncCompute(
                    cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                    HeightFogParamsGpu.None, CloudParamsGpu.None, [],
                    sunDir, sunIntensity: 18f, frameIndex: taaFrameIndex);
                volumetricPass.RecordResolve(
                    cmd, slot.Index, camSrv, pbrPass,
                    verseIdSrv: portalPass.VerseIdSrv,
                    verseEnvSrv: portalPass.GetVerseEnvSrv(slot.Index));
            }

            taaPass.Record(
                cmd,
                pbrPass.GetFrameCameraSrv(slot.Index),
                pbrPass.HdrColor,
                pbrPass.HdrColorSrv,
                pbrPass.DepthTarget,
                pbrPass.DepthSrv,
                pbrPass.VelocityTarget,
                pbrPass.VelocitySrv,
                taaFrameIndex,
                verseIdSrv: portalPass.VerseIdSrv);

            if (outHdrReadback is not null)
            {
                var srcHdr = readTaaOutput ? taaPass.ResolvedHdr : pbrPass.HdrColor;
                CopyTex2D(cmd, srcHdr, outHdrReadback, hdrFootprint);
            }
            if (outVerseReadback is not null)
            {
                CopyTex2D(cmd, portalPass.VerseIdTex, outVerseReadback, verseFootprint);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Validate currentVerse >= MaxVerses bounds guard.
        {
            var checkSlot = frameRing.BeginFrame();
            using var checkCmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct, checkSlot.DirectAllocator);
            Assert.Throws<ArgumentOutOfRangeException>(() => portalPass.RecordMaskAndResetDepth(
                checkCmd, checkSlot.Index, pbrPass, PortalAperturePass.MaxVerses,
                viewProj, camPos, nearPlane, [portal], envs));
            checkCmd.Close();
            device.DirectQueue.ExecuteCommandList(checkCmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Frame A: CurrentVerse = 0 with portal at X = 0 + moving Verse 0 object behind portal sky at (140,100).
        var frameAItems = new List<PbrMeshPass.DrawItem>(drawItems)
        {
            new(
                movingBackdropMesh,
                Matrix4x4.CreateTranslation(0.6f, 0.9f, -5.0f),
                PrevWorldTransform: Matrix4x4.CreateTranslation(2.2f, 0.9f, -5.0f),
                VerseMask: 1u << 0),
        };
        RenderFrame(0u, camPos, viewProj, invViewProj, [portal], 0u, runVolumetrics: true, hdrReadback, verseReadback, readTaaOutput: false, frameItems: frameAItems, outVelReadback: velReadback);

        var hdrPixels = ReadRgba16F(hdrReadback, hdrFootprint, (int)w, (int)h);
        var versePixels = ReadRg8UInt(verseReadback, verseFootprint, (int)w, (int)h);

        // (1) Outside portal right red pillar (210, 128) & outside ClearSion sky (24, 24).
        Assert.Equal((0, 0), SampleVerse(versePixels, w, 210, 128));
        var outsideRed = SampleHdr(hdrPixels, w, 210, 128);
        Assert.True(outsideRed.X > outsideRed.Y * 2.0f && outsideRed.X > outsideRed.Z * 2.0f, $"Expected Verse 0 red pillar outside portal, got {outsideRed}");

        Assert.Equal((0, 0), SampleVerse(versePixels, w, 24, 24));
        var clearSionSky = SampleHdr(hdrPixels, w, 24, 24);
        Assert.True(clearSionSky.Z > clearSionSky.X && clearSionSky.Length() > 0.12f, $"Expected bright ClearSion sky outside portal, got {clearSionSky}");

        // (2) Left portal region occluded by closer Verse 0 pillar (96, 128) stays Verse 0 red.
        Assert.Equal((0, 0), SampleVerse(versePixels, w, 96, 128));
        var occludedRed = SampleHdr(hdrPixels, w, 96, 128);
        Assert.True(occludedRed.X > occludedRed.Y * 2.0f && occludedRed.X > occludedRed.Z * 2.0f, $"Expected closer Verse 0 occluder to block portal, got {occludedRed}");

        // (3) Open portal interior (138, 140) shows Verse 1 cyan pillar even behind Verse 0 rear wall.
        Assert.Equal((1, 1), SampleVerse(versePixels, w, 138, 140));
        var cyanPillar = SampleHdr(hdrPixels, w, 138, 140);
        Assert.True(cyanPillar.Y > cyanPillar.X * 2.0f && cyanPillar.Z > cyanPillar.X * 2.0f, $"Expected Verse 1 cyan pillar inside portal, got {cyanPillar}");

        // (4) Portal sky pixel (140, 100) is dark purple Drift sky vs bright ClearSion outside,
        // and RecordVerseSky cleared stale VelocityTarget from the moving Verse 0 backdrop behind it.
        Assert.Equal((1, 1), SampleVerse(versePixels, w, 140, 100));
        var driftSky = SampleHdr(hdrPixels, w, 140, 100);
        Assert.True(driftSky.Z > driftSky.Y && driftSky.X > driftSky.Y, $"Expected purple Drift sky inside portal, got {driftSky}");
        Assert.True(driftSky.Length() < clearSionSky.Length(), $"Expected Drift sky darker than ClearSion sky ({driftSky} vs {clearSionSky})");
        var velPixels = ReadRg16F(velReadback, velFootprint, (int)w, (int)h);
        var portalSkyVel = SampleVel(velPixels, w, 140, 100);
        Assert.True(portalSkyVel.LengthSquared() < 1e-6f, $"Expected VerseSky to clear stale Verse 0 velocity at (140,100), got {portalSkyVel}");

        // (5) Verse 1 front blocker closer than portal plane (166, 110) is clipped by ClipPlane (shows Drift sky, not yellow-green).
        Assert.Equal((1, 1), SampleVerse(versePixels, w, 166, 110));
        var clippedSpot = SampleHdr(hdrPixels, w, 166, 110);
        Assert.True(clippedSpot.Z > clippedSpot.Y && clippedSpot.Y < 0.25f, $"Expected front-of-portal Verse 1 geometry clipped, got {clippedSpot}");

        // (6) Straddling camera (camPos.z = 0.10 < nearPlane = 0.25) produces valid VerseId=1 NearCap=255 frame with zero flash.
        var straddleCamPos = new Vector3(0f, 0f, 0.10f);
        var straddleView = Matrix4x4.CreateLookAt(straddleCamPos, new Vector3(0f, 0f, -5f), Vector3.UnitY);
        var straddleViewProj = straddleView * proj;
        Assert.True(Matrix4x4.Invert(straddleViewProj, out var straddleInvViewProj));
        Assert.True(PortalAperturePass.IsCameraStraddlingPortal(in portal, straddleCamPos, nearPlane));
        taaPass.ResetHistory();
        RenderFrame(0u, straddleCamPos, straddleViewProj, straddleInvViewProj, [portal], 0u, runVolumetrics: false, straddleHdrReadback, straddleVerseReadback, readTaaOutput: false);

        var straddleHdr = ReadRgba16F(straddleHdrReadback, hdrFootprint, (int)w, (int)h);
        var straddleVerse = ReadRg8UInt(straddleVerseReadback, verseFootprint, (int)w, (int)h);
        var straddleCenterVerse = SampleVerse(straddleVerse, w, 128, 128);
        Assert.Equal((1, 255), straddleCenterVerse);
        var straddleCenterColor = SampleHdr(straddleHdr, w, 128, 128);
        Assert.True(float.IsFinite(straddleCenterColor.X) && straddleCenterColor.Length() > 0.02f, $"Expected valid non-blank straddling pixel, got {straddleCenterColor}");

        // (6b) Closer CurrentVerse occluder survives while straddling (within 2.5*nearPlane and at near plane).
        var nearStraddleCamPos = new Vector3(0f, 0f, 0.40f);
        var nearStraddleView = Matrix4x4.CreateLookAt(nearStraddleCamPos, new Vector3(0f, 0f, -5f), Vector3.UnitY);
        var nearStraddleViewProj = nearStraddleView * proj;
        Assert.True(Matrix4x4.Invert(nearStraddleViewProj, out var nearStraddleInvViewProj));
        Assert.True(PortalAperturePass.IsCameraStraddlingPortal(in portal, nearStraddleCamPos, nearPlane * 2.5f));
        var nearStraddleItems = new List<PbrMeshPass.DrawItem>(drawItems)
        {
            // Between near plane (z=0.15) and portal (z=0.0): front face at z=0.10, back at z=0.06.
            new(straddleOccluderMesh, Matrix4x4.CreateTranslation(-0.08f, 0f, 0.08f), VerseMask: 1u << 0),
        };
        taaPass.ResetHistory();
        RenderFrame(0u, nearStraddleCamPos, nearStraddleViewProj, nearStraddleInvViewProj, [portal], 0u, runVolumetrics: false, straddleOccHdrReadback, straddleOccVerseReadback, frameItems: nearStraddleItems);
        var straddleOccHdr = ReadRgba16F(straddleOccHdrReadback, hdrFootprint, (int)w, (int)h);
        var straddleOccVerse = ReadRg8UInt(straddleOccVerseReadback, verseFootprint, (int)w, (int)h);
        Assert.Equal((0, 0), SampleVerse(straddleOccVerse, w, 68, 128));
        var straddleOccColor = SampleHdr(straddleOccHdr, w, 68, 128);
        Assert.True(straddleOccColor.X > straddleOccColor.Y * 2.0f && straddleOccColor.X > straddleOccColor.Z * 2.0f,
            $"Expected closer Verse 0 occluder to survive straddling at (68,128), got {straddleOccColor}");
        Assert.Equal((1, 1), SampleVerse(straddleOccVerse, w, 180, 128));

        // (6c) Deep straddle (camPos.z = 0.10, NearCapPs active) with CurrentVerse occluder right at near plane (z = -0.15).
        var deepOccItems = new List<PbrMeshPass.DrawItem>(drawItems)
        {
            new(straddleOccluderMesh, Matrix4x4.CreateTranslation(-0.07f, 0f, -0.17f), VerseMask: 1u << 0),
        };
        taaPass.ResetHistory();
        RenderFrame(0u, straddleCamPos, straddleViewProj, straddleInvViewProj, [portal], 0u, runVolumetrics: false, straddleNearHdrReadback, straddleNearVerseReadback, frameItems: deepOccItems);
        var straddleNearHdr = ReadRgba16F(straddleNearHdrReadback, hdrFootprint, (int)w, (int)h);
        var straddleNearVerse = ReadRg8UInt(straddleNearVerseReadback, verseFootprint, (int)w, (int)h);
        Assert.Equal((0, 0), SampleVerse(straddleNearVerse, w, 68, 128));
        var deepOccColor = SampleHdr(straddleNearHdr, w, 68, 128);
        Assert.True(deepOccColor.X > deepOccColor.Y * 2.0f && deepOccColor.X > deepOccColor.Z * 2.0f,
            $"Expected near-plane Verse 0 occluder to survive NearCapPs at (68,128), got {deepOccColor}");
        Assert.Equal((1, 255), SampleVerse(straddleNearVerse, w, 180, 128));

        // (6d) Exact plane crossing (camPos.z == 0.0, dot == 0) produces zero flash.
        var zeroPlaneCamPos = Vector3.Zero;
        var zeroPlaneView = Matrix4x4.CreateLookAt(zeroPlaneCamPos, new Vector3(0f, 0f, -5f), Vector3.UnitY);
        var zeroPlaneViewProj = zeroPlaneView * proj;
        Assert.True(Matrix4x4.Invert(zeroPlaneViewProj, out var zeroPlaneInvViewProj));
        taaPass.ResetHistory();
        RenderFrame(0u, zeroPlaneCamPos, zeroPlaneViewProj, zeroPlaneInvViewProj, [portal], 0u, runVolumetrics: false, straddleZeroHdrReadback, straddleZeroVerseReadback);
        var straddleZeroHdr = ReadRgba16F(straddleZeroHdrReadback, hdrFootprint, (int)w, (int)h);
        var straddleZeroVerse = ReadRg8UInt(straddleZeroVerseReadback, verseFootprint, (int)w, (int)h);
        Assert.Equal((1, 255), SampleVerse(straddleZeroVerse, w, 128, 128));
        var zeroPlaneColor = SampleHdr(straddleZeroHdr, w, 128, 128);
        Assert.True(float.IsFinite(zeroPlaneColor.X) && zeroPlaneColor.Length() > 0.02f,
            $"Expected valid non-blank pixel right on portal plane (dot==0), got {zeroPlaneColor}");

        // (7) Moving portal rim TAA history rejection: Frame 0 at X=0, Frame 1 portal shifts right to X=+3.2.
        taaPass.ResetHistory();
        RenderFrame(0u, camPos, viewProj, invViewProj, [portal], 0u, runVolumetrics: false, taaPrevReadback, null, readTaaOutput: true);
        var movedPortal = portal with { Center = new Vector3(3.2f, 0f, 0f) };
        RenderFrame(0u, camPos, viewProj, invViewProj, [movedPortal], 1u, runVolumetrics: false, taaMovedReadback, null, readTaaOutput: true);

        var taaPrev = ReadRgba16F(taaPrevReadback, hdrFootprint, (int)w, (int)h);
        var taaMoved = ReadRgba16F(taaMovedReadback, hdrFootprint, (int)w, (int)h);
        // Pixel (140, 100) was Verse 1 Drift sky on Frame 0, and becomes Verse 0 ClearSion sky on Frame 1.
        var prevAt140 = SampleHdr(taaPrev, w, 140, 100);
        var movedAt140 = SampleHdr(taaMoved, w, 140, 100);
        Assert.True(prevAt140.X > prevAt140.Y && prevAt140.Z > prevAt140.Y, $"Expected Frame 0 Drift sky at (140,100), got {prevAt140}");
        Assert.True(movedAt140.Z > movedAt140.Y && movedAt140.Y > movedAt140.X && movedAt140.Length() > prevAt140.Length() * 1.5f,
            $"Expected TAA to reject cross-verse history at moving rim (140,100), got {movedAt140} vs prev {prevAt140}");
        // Pixel (178, 100) (X=+2.26 at z=0) was Verse 0 ClearSion sky on Frame 0, and becomes Verse 1 Drift sky on Frame 1.
        var movedAt178 = SampleHdr(taaMoved, w, 178, 100);
        Assert.True(movedAt178.X > movedAt178.Y && movedAt178.Z > movedAt178.Y && movedAt178.Length() < clearSionSky.Length(),
            $"Expected TAA to reject ClearSion bleed into Verse 1 at (178,100), got {movedAt178}");

        // (8) Flipping CurrentVerse 0 -> 1 with zero camera move flips the whole frame.
        taaPass.ResetHistory();
        RenderFrame(1u, camPos, viewProj, invViewProj, [portal], 0u, runVolumetrics: false, flippedHdrReadback, flippedVerseReadback, readTaaOutput: false);

        var flippedHdr = ReadRgba16F(flippedHdrReadback, hdrFootprint, (int)w, (int)h);
        var flippedVerse = ReadRg8UInt(flippedVerseReadback, verseFootprint, (int)w, (int)h);

        // Outside portal is now Verse 1 dark purple Drift sky.
        Assert.Equal((1, 0), SampleVerse(flippedVerse, w, 24, 24));
        var flippedOutsideSky = SampleHdr(flippedHdr, w, 24, 24);
        Assert.True(flippedOutsideSky.Z > flippedOutsideSky.Y && flippedOutsideSky.X > flippedOutsideSky.Y, $"Expected flipped outside sky to be Drift purple, got {flippedOutsideSky}");

        // Open upper portal is now Verse 0 bright ClearSion sky.
        Assert.Equal((0, 1), SampleVerse(flippedVerse, w, 140, 100));
        var flippedPortalSky = SampleHdr(flippedHdr, w, 140, 100);
        Assert.True(flippedPortalSky.Z > flippedPortalSky.X && flippedPortalSky.Length() > flippedOutsideSky.Length(),
            $"Expected flipped portal sky to be bright ClearSion, got {flippedPortalSky}");

        // (9) Zero D3D12 debug / GBV errors.
        var validationErrors = device.DrainValidationErrors();
        Assert.Empty(validationErrors);
    }

    [Fact]
    public void PortalAperture_TwoHop_ShowsVerse2ThroughVerse1_OccludesAndClipsAndPreventsSelfLoop()
    {
        const uint w = 256;
        const uint h = 256;
        const float nearPlane = 0.25f;
        const float farPlane = 100.0f;
        var fovY = 60.0f * (MathF.PI / 180.0f);

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var portalPass = new PortalAperturePass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.45f, -0.82f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var taaPass = new TaaPass(device, bindless, w, h);

        using var redOccluderMesh = CreateBoxMesh(
            device, bindless, "V0RedOccluder",
            new Vector3(0.45f, 2.0f, 0.3f),
            new Vector3(0.95f, 0.06f, 0.06f),
            new Vector3(2.4f, 0.04f, 0.04f));
        using var rearWallMesh = CreateBoxMesh(
            device, bindless, "V0RearWall",
            new Vector3(6.0f, 3.0f, 0.3f),
            new Vector3(0.90f, 0.15f, 0.08f),
            new Vector3(1.8f, 0.15f, 0.05f));
        using var amberWallMesh = CreateBoxMesh(
            device, bindless, "V1AmberWall",
            new Vector3(4.5f, 3.0f, 0.3f),
            new Vector3(0.95f, 0.55f, 0.05f),
            new Vector3(2.2f, 1.1f, 0.05f));
        using var amberOccluderMesh = CreateBoxMesh(
            device, bindless, "V1AmberOccluder",
            new Vector3(0.35f, 1.5f, 0.3f),
            new Vector3(0.95f, 0.55f, 0.05f),
            new Vector3(2.2f, 1.1f, 0.05f));
        using var violetPillarMesh = CreateBoxMesh(
            device, bindless, "V2VioletPillar",
            new Vector3(0.4f, 0.6f, 0.4f),
            new Vector3(0.65f, 0.08f, 0.95f),
            new Vector3(1.6f, 0.10f, 2.4f));
        using var yellowBlockerMesh = CreateBoxMesh(
            device, bindless, "V2YellowFrontBlocker",
            new Vector3(0.4f, 0.3f, 0.2f),
            new Vector3(0.95f, 0.95f, 0.05f),
            new Vector3(3.0f, 3.0f, 0.05f));
        using var greenPillarMesh = CreateBoxMesh(
            device, bindless, "V3GreenPillar",
            new Vector3(0.4f, 0.6f, 0.4f),
            new Vector3(0.05f, 0.95f, 0.15f),
            new Vector3(0.05f, 2.4f, 0.3f));

        var drawItems = new List<PbrMeshPass.DrawItem>
        {
            new(redOccluderMesh, Matrix4x4.CreateTranslation(-0.8f, 0f, 4.0f), VerseMask: 1u << 0),
            new(rearWallMesh, Matrix4x4.CreateTranslation(0f, 0f, -12.0f), VerseMask: 1u << 0),
            new(amberWallMesh, Matrix4x4.CreateTranslation(0f, 0f, -8.0f), VerseMask: 1u << 1),
            new(amberOccluderMesh, Matrix4x4.CreateTranslation(0.8f, 0f, -2.0f), VerseMask: 1u << 1),
            new(violetPillarMesh, Matrix4x4.CreateTranslation(0f, 0f, -9.0f), VerseMask: 1u << 2),
            new(yellowBlockerMesh, Matrix4x4.CreateTranslation(0f, 0.9f, -3.0f), VerseMask: 1u << 2),
            new(greenPillarMesh, Matrix4x4.CreateTranslation(0f, 0f, -9.0f), VerseMask: 1u << 3),
        };

        var envs = new VerseEnvironmentGpu[PortalAperturePass.MaxVerses];
        Array.Fill(envs, VerseEnvironmentGpu.Default);
        envs[0] = VerseEnvironmentGpu.Default;
        envs[1] = VerseEnvironmentGpu.Default with
        {
            SkyOverrideColor = new Vector3(0.020f, 0.010f, 0.001f),
            SkyZenithColor = new Vector3(0.012f, 0.006f, 0.0005f),
            SkyOverrideBlend = 1.0f,
            IblTint = new Vector3(0.8f, 0.5f, 0.15f),
        };
        envs[2] = VerseEnvironmentGpu.Default with
        {
            SkyOverrideColor = new Vector3(0.014f, 0.001f, 0.024f),
            SkyZenithColor = new Vector3(0.008f, 0.0005f, 0.014f),
            SkyOverrideBlend = 1.0f,
            IblTint = new Vector3(0.6f, 0.2f, 0.8f),
        };
        envs[3] = VerseEnvironmentGpu.Default with
        {
            SkyOverrideColor = new Vector3(0.001f, 0.020f, 0.004f),
            SkyZenithColor = new Vector3(0.0005f, 0.012f, 0.002f),
            SkyOverrideBlend = 1.0f,
            IblTint = new Vector3(0.2f, 0.8f, 0.3f),
        };

        var portalA = new PortalQuad
        {
            Center = Vector3.Zero,
            Right = Vector3.UnitX,
            Up = Vector3.UnitY,
            HalfWidth = 2.5f,
            HalfHeight = 2.5f,
            VerseA = 0u,
            VerseB = 1u,
        };
        var portalB = new PortalQuad
        {
            Center = new Vector3(0f, 0f, -5.0f),
            Right = Vector3.UnitX,
            Up = Vector3.UnitY,
            HalfWidth = 1.5f,
            HalfHeight = 1.5f,
            VerseA = 1u,
            VerseB = 2u,
        };
        var portalC = new PortalQuad
        {
            Center = new Vector3(0f, 0f, -3.0f),
            Right = Vector3.UnitX,
            Up = Vector3.UnitY,
            HalfWidth = 1.5f,
            HalfHeight = 1.5f,
            VerseA = 1u,
            VerseB = 3u,
        };

        var camPos = new Vector3(0f, 0f, 10f);
        var view = Matrix4x4.CreateLookAt(camPos, Vector3.Zero, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(fovY, 1.0f, nearPlane, farPlane);
        var viewProj = view * proj;
        Assert.True(Matrix4x4.Invert(viewProj, out var invViewProj));

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
        var verseFootprint = GetPlacedFootprint(PortalAperturePass.VerseIdFormat, w, h, out var verseSize);

        using var hdrReadback = CreateReadback(device.Device, hdrSize);
        using var verseReadback = CreateReadback(device.Device, verseSize);
        using var straddleHdrReadback = CreateReadback(device.Device, hdrSize);
        using var straddleVerseReadback = CreateReadback(device.Device, verseSize);
        using var overlapBC_HdrReadback = CreateReadback(device.Device, hdrSize);
        using var overlapBC_VerseReadback = CreateReadback(device.Device, verseSize);
        using var overlapCB_HdrReadback = CreateReadback(device.Device, hdrSize);
        using var overlapCB_VerseReadback = CreateReadback(device.Device, verseSize);

        (IReadOnlyList<uint> Hop1, IReadOnlyList<uint> Hop2) RenderTwoHopFrame(
            Vector3 frameCamPos,
            Matrix4x4 frameViewProj,
            Matrix4x4 frameInvViewProj,
            ReadOnlySpan<PortalQuad> framePortals,
            ID3D12Resource outHdrReadback,
            ID3D12Resource outVerseReadback,
            IReadOnlyList<PbrMeshPass.DrawItem>? frameItems = null)
        {
            var items = frameItems ?? drawItems;
            var slot = frameRing.BeginFrame();
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct, slot.DirectAllocator);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);

            pbrPass.Record(
                cmd, slot.Index, frameViewProj, frameCamPos, items,
                new Color4(0f, 0f, 0f, 1f),
                iblTint: envs[0].IblTint,
                activeVerse: 0u,
                clearTargets: true);

            var hop1Verses = portalPass.RecordMaskAndResetDepth(
                cmd, slot.Index, pbrPass, 0u,
                frameViewProj, frameCamPos, nearPlane, framePortals, envs);

            var portalBufSrv = portalPass.GetPortalBufferSrv(slot.Index);
            foreach (var v1 in hop1Verses)
            {
                pbrPass.Record(
                    cmd, slot.Index, frameViewProj, frameCamPos, items,
                    new Color4(0f, 0f, 0f, 1f),
                    iblTint: envs[v1].IblTint,
                    activeVerse: v1,
                    verseIdSrv: portalPass.VerseIdSrv,
                    portalBufferSrv: portalBufSrv,
                    clearTargets: false);
            }

            var hop2Verses = portalPass.RecordNestedMaskAndResetDepth(
                cmd, slot.Index, pbrPass, frameViewProj, frameCamPos, framePortals);

            foreach (var v2 in hop2Verses)
            {
                pbrPass.Record(
                    cmd, slot.Index, frameViewProj, frameCamPos, items,
                    new Color4(0f, 0f, 0f, 1f),
                    iblTint: envs[v2].IblTint,
                    activeVerse: v2,
                    verseIdSrv: portalPass.VerseIdSrv,
                    portalBufferSrv: portalBufSrv,
                    clearTargets: false);
            }

            portalPass.RecordVerseSky(
                cmd, slot.Index, pbrPass, frameInvViewProj,
                atmospherePass, sunDir, sunIntensity: 18f, skyExposure: 3.0f);

            var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                HeightFogParamsGpu.None, CloudParamsGpu.None, [],
                sunDir, sunIntensity: 18f, frameIndex: 0u);
            volumetricPass.RecordResolve(
                cmd, slot.Index, camSrv, pbrPass,
                verseIdSrv: portalPass.VerseIdSrv,
                verseEnvSrv: portalPass.GetVerseEnvSrv(slot.Index));

            taaPass.Record(
                cmd,
                pbrPass.GetFrameCameraSrv(slot.Index),
                pbrPass.HdrColor,
                pbrPass.HdrColorSrv,
                pbrPass.DepthTarget,
                pbrPass.DepthSrv,
                pbrPass.VelocityTarget,
                pbrPass.VelocitySrv,
                0u,
                verseIdSrv: portalPass.VerseIdSrv);

            CopyTex2D(cmd, pbrPass.HdrColor, outHdrReadback, hdrFootprint);
            CopyTex2D(cmd, portalPass.VerseIdTex, outVerseReadback, verseFootprint);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
            return (hop1Verses, hop2Verses);
        }

        // (1) Standard 2-hop: Portal A (0<->1, z=0) -> Portal B (1<->2, z=-5).
        var (hop1, hop2) = RenderTwoHopFrame(camPos, viewProj, invViewProj, [portalA, portalB], hdrReadback, verseReadback);
        Assert.Equal([1u], hop1);
        Assert.Equal([2u], hop2); // No self-loop back to Verse 0.

        var hdr = ReadRgba16F(hdrReadback, hdrFootprint, (int)w, (int)h);
        var verse = ReadRg8UInt(verseReadback, verseFootprint, (int)w, (int)h);

        // Center (128, 128) shows Verse 2 violet pillar through Portal B.
        Assert.Equal((2, 2), SampleVerse(verse, w, 128, 128));
        var centerColor = SampleHdr(hdr, w, 128, 128);
        Assert.True(centerColor.Z > centerColor.X && centerColor.X > centerColor.Y * 2.0f,
            $"Expected Verse 2 violet pillar at center (128,128), got {centerColor}");

        // Verse 1 closer occluder at (0.8, 0, -2) blocks Portal B at (142, 128) -> stays (1, 1) amber.
        Assert.Equal((1, 1), SampleVerse(verse, w, 142, 128));
        var v1OccColor = SampleHdr(hdr, w, 142, 128);
        Assert.True(v1OccColor.X > v1OccColor.Y && v1OccColor.Y > v1OccColor.Z * 3.0f,
            $"Expected Verse 1 amber occluder to block Portal B at (142,128), got {v1OccColor}");

        // Verse 0 closer occluder at (-0.8, 0, 4) blocks Portal A & Portal B -> stays (0, 0) red.
        Assert.Equal((0, 0), SampleVerse(verse, w, 96, 128));
        Assert.Equal((0, 0), SampleVerse(verse, w, 109, 128));
        var v0OccColor = SampleHdr(hdr, w, 109, 128);
        Assert.True(v0OccColor.X > v0OccColor.Y * 2.0f && v0OccColor.X > v0OccColor.Z * 2.0f,
            $"Expected Verse 0 red occluder to block Portal B edge at (109,128), got {v0OccColor}");

        // Open Verse 1 inside Portal A outside Portal B at (165, 128) -> (1, 1) amber wall.
        Assert.Equal((1, 1), SampleVerse(verse, w, 165, 128));
        var openV1Color = SampleHdr(hdr, w, 165, 128);
        Assert.True(openV1Color.X > openV1Color.Y && openV1Color.Y > openV1Color.Z * 3.0f,
            $"Expected open Verse 1 amber wall at (165,128), got {openV1Color}");

        // Verse 2 yellow front blocker at (0, 0.9, -3) is in front of Portal B (z=-5) -> clipped to Verse 2 violet sky at (128, 112).
        Assert.Equal((2, 2), SampleVerse(verse, w, 128, 112));
        var clippedColor = SampleHdr(hdr, w, 128, 112);
        Assert.True(clippedColor.Z > clippedColor.X && clippedColor.Y < 0.25f,
            $"Expected Verse 2 yellow front blocker clipped to violet sky at (128,112), got {clippedColor}");

        // (2) Hop-1 straddling camera (camPos.z = 0.10): Portal B cleanly cuts through (1, 255) to center (2, 2) violet.
        var straddleCamPos = new Vector3(0f, 0f, 0.10f);
        var straddleView = Matrix4x4.CreateLookAt(straddleCamPos, new Vector3(0f, 0f, -5f), Vector3.UnitY);
        var straddleViewProj = straddleView * proj;
        Assert.True(Matrix4x4.Invert(straddleViewProj, out var straddleInvViewProj));
        // Omit Verse 0 rear/occluder items at z=4 so nothing sits behind camera; keep amber wall + Verse 2 pillar.
        var straddleItems = new List<PbrMeshPass.DrawItem>
        {
            new(amberWallMesh, Matrix4x4.CreateTranslation(0f, 0f, -8.0f), VerseMask: 1u << 1),
            new(violetPillarMesh, Matrix4x4.CreateTranslation(0f, 0f, -9.0f), VerseMask: 1u << 2),
        };
        taaPass.ResetHistory();
        RenderTwoHopFrame(straddleCamPos, straddleViewProj, straddleInvViewProj, [portalA, portalB], straddleHdrReadback, straddleVerseReadback, straddleItems);
        var straddleHdr = ReadRgba16F(straddleHdrReadback, hdrFootprint, (int)w, (int)h);
        var straddleVerse = ReadRg8UInt(straddleVerseReadback, verseFootprint, (int)w, (int)h);
        Assert.Equal((1, 255), SampleVerse(straddleVerse, w, 32, 32));
        Assert.Equal((2, 2), SampleVerse(straddleVerse, w, 128, 128));
        var straddleCenterColor = SampleHdr(straddleHdr, w, 128, 128);
        Assert.True(straddleCenterColor.Z > straddleCenterColor.X && straddleCenterColor.X > straddleCenterColor.Y * 2.0f,
            $"Expected Verse 2 violet pillar through straddled Hop-1 near-cap at (128,128), got {straddleCenterColor}");

        // (3) Overlapping closer Portal C (1->3, z=-3) beats Portal B (1->2, z=-5) regardless of draw order.
        taaPass.ResetHistory();
        var (_, hop2BC) = RenderTwoHopFrame(camPos, viewProj, invViewProj, [portalA, portalB, portalC], overlapBC_HdrReadback, overlapBC_VerseReadback);
        Assert.Contains(2u, hop2BC);
        Assert.Contains(3u, hop2BC);
        Assert.DoesNotContain(0u, hop2BC);
        var overlapBC_Hdr = ReadRgba16F(overlapBC_HdrReadback, hdrFootprint, (int)w, (int)h);
        var overlapBC_Verse = ReadRg8UInt(overlapBC_VerseReadback, verseFootprint, (int)w, (int)h);
        Assert.Equal((3, 3), SampleVerse(overlapBC_Verse, w, 128, 128));
        var overlapBC_Color = SampleHdr(overlapBC_Hdr, w, 128, 128);
        Assert.True(overlapBC_Color.Y > overlapBC_Color.X * 2.0f && overlapBC_Color.Y > overlapBC_Color.Z * 2.0f,
            $"Expected closer Portal C (Verse 3 green) to beat Portal B (submitted before C), got {overlapBC_Color}");

        taaPass.ResetHistory();
        RenderTwoHopFrame(camPos, viewProj, invViewProj, [portalA, portalC, portalB], overlapCB_HdrReadback, overlapCB_VerseReadback);
        var overlapCB_Hdr = ReadRgba16F(overlapCB_HdrReadback, hdrFootprint, (int)w, (int)h);
        var overlapCB_Verse = ReadRg8UInt(overlapCB_VerseReadback, verseFootprint, (int)w, (int)h);
        Assert.Equal((3, 2), SampleVerse(overlapCB_Verse, w, 128, 128));
        var overlapCB_Color = SampleHdr(overlapCB_Hdr, w, 128, 128);
        Assert.True(overlapCB_Color.Y > overlapCB_Color.X * 2.0f && overlapCB_Color.Y > overlapCB_Color.Z * 2.0f,
            $"Expected closer Portal C (Verse 3 green) to beat Portal B (submitted after C), got {overlapCB_Color}");

        // (4) 0 Hop-2 portals returns empty & double-call without Hop-1 throws InvalidOperationException.
        {
            var checkSlot = frameRing.BeginFrame();
            using var checkCmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct, checkSlot.DirectAllocator);

            pbrPass.Record(
                checkCmd, checkSlot.Index, viewProj, camPos, drawItems,
                new Color4(0f, 0f, 0f, 1f),
                activeVerse: 0u,
                clearTargets: true);

            var checkHop1 = portalPass.RecordMaskAndResetDepth(
                checkCmd, checkSlot.Index, pbrPass, 0u,
                viewProj, camPos, nearPlane, [portalA], envs);
            Assert.Equal([1u], checkHop1);

            var emptyHop2 = portalPass.RecordNestedMaskAndResetDepth(
                checkCmd, checkSlot.Index, pbrPass, viewProj, camPos, [portalA]);
            Assert.Empty(emptyHop2);

            Assert.Throws<InvalidOperationException>(() => portalPass.RecordNestedMaskAndResetDepth(
                checkCmd, checkSlot.Index, pbrPass, viewProj, camPos, [portalA]));

            checkCmd.Close();
            device.DirectQueue.ExecuteCommandList(checkCmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // (5) Zero D3D12 debug / GBV errors.
        var validationErrors = device.DrainValidationErrors();
        Assert.Empty(validationErrors);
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
            // +Z front
            new() { Position = new Vector3(-hx, -hy,  hz), Normal = Vector3.UnitZ, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3( hx, -hy,  hz), Normal = Vector3.UnitZ, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3( hx,  hy,  hz), Normal = Vector3.UnitZ, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3(-hx,  hy,  hz), Normal = Vector3.UnitZ, Uv = new Vector2(0, 0) },
            // -Z back
            new() { Position = new Vector3( hx, -hy, -hz), Normal = -Vector3.UnitZ, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3(-hx, -hy, -hz), Normal = -Vector3.UnitZ, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3(-hx,  hy, -hz), Normal = -Vector3.UnitZ, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3( hx,  hy, -hz), Normal = -Vector3.UnitZ, Uv = new Vector2(0, 0) },
            // +X right
            new() { Position = new Vector3( hx, -hy,  hz), Normal = Vector3.UnitX, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3( hx, -hy, -hz), Normal = Vector3.UnitX, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3( hx,  hy, -hz), Normal = Vector3.UnitX, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3( hx,  hy,  hz), Normal = Vector3.UnitX, Uv = new Vector2(0, 0) },
            // -X left
            new() { Position = new Vector3(-hx, -hy, -hz), Normal = -Vector3.UnitX, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3(-hx, -hy,  hz), Normal = -Vector3.UnitX, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3(-hx,  hy,  hz), Normal = -Vector3.UnitX, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3(-hx,  hy, -hz), Normal = -Vector3.UnitX, Uv = new Vector2(0, 0) },
            // +Y top
            new() { Position = new Vector3(-hx,  hy,  hz), Normal = Vector3.UnitY, Uv = new Vector2(0, 1) },
            new() { Position = new Vector3( hx,  hy,  hz), Normal = Vector3.UnitY, Uv = new Vector2(1, 1) },
            new() { Position = new Vector3( hx,  hy, -hz), Normal = Vector3.UnitY, Uv = new Vector2(1, 0) },
            new() { Position = new Vector3(-hx,  hy, -hz), Normal = Vector3.UnitY, Uv = new Vector2(0, 0) },
            // -Y bottom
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

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bpp = format switch
        {
            Format.R16G16B16A16_Float => 8u,
            Format.R16G16_Float => 4u,
            Format.R8G8_UInt => 2u,
            _ => throw new NotSupportedException($"Unsupported format {format}."),
        };
        var rowPitch = ((width * bpp) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong byteSize)
    {
        return device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(byteSize),
            ResourceStates.CopyDest);
    }

    private static void CopyTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource tex,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint footprint)
    {
        var prevState = tex.State;
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, footprint),
            0, 0, 0,
            new TextureCopyLocation(tex.Resource, 0),
            null);
        tex.Transition(cmd, prevState == ResourceStates.CopySource ? ResourceStates.Common : prevState);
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
                var dstIdx = y * width * 4;
                for (var x = 0; x < width * 4; x++)
                {
                    result[dstIdx + x] = (float)row[x];
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static (byte VerseId, byte PortalSlot)[] ReadRg8UInt(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int width, int height)
    {
        var result = new (byte, byte)[width * height];
        var pitch = (int)fp.Footprint.RowPitch;
        var span = readback.Map<byte>(0, pitch * height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = span.Slice(y * pitch, width * 2);
                var dstIdx = y * width;
                for (var x = 0; x < width; x++)
                {
                    result[dstIdx + x] = (row[x * 2], row[x * 2 + 1]);
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static Vector3 SampleHdr(float[] pixels, uint width, int x, int y)
    {
        var idx = (y * (int)width + x) * 4;
        return new Vector3(pixels[idx], pixels[idx + 1], pixels[idx + 2]);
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
                var dstIdx = y * width * 2;
                for (var x = 0; x < width * 2; x++)
                {
                    result[dstIdx + x] = (float)row[x];
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }

    private static Vector2 SampleVel(float[] pixels, uint width, int x, int y)
    {
        var idx = (y * (int)width + x) * 2;
        return new Vector2(pixels[idx], pixels[idx + 1]);
    }

    private static (byte VerseId, byte PortalSlot) SampleVerse((byte VerseId, byte PortalSlot)[] pixels, uint width, int x, int y) =>
        pixels[y * (int)width + x];
}
