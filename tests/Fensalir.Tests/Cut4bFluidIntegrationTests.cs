using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using SharpGLTF.Memory;
using SharpGLTF.Schema2;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut4bFluidIntegrationTests
{
    [Fact]
    [Trait("Category", "Cpu")]
    public void GpuParamStructs_HaveExactSizesAlignment_AndInvalidDefaults()
    {
        Assert.Equal(688, Marshal.SizeOf<VolumetricFrameParamsGpu>());
        Assert.Equal(688, Unsafe.SizeOf<VolumetricFrameParamsGpu>());
        Assert.Equal(0, Marshal.SizeOf<VolumetricFrameParamsGpu>() % 16);
        Assert.Equal(656, (int)Marshal.OffsetOf<VolumetricFrameParamsGpu>(nameof(VolumetricFrameParamsGpu.FluidParamsSrv)));
        Assert.Equal(660, (int)Marshal.OffsetOf<VolumetricFrameParamsGpu>(nameof(VolumetricFrameParamsGpu.FluidBrickMetaSrv)));
        Assert.Equal(664, (int)Marshal.OffsetOf<VolumetricFrameParamsGpu>(nameof(VolumetricFrameParamsGpu.FluidScalarAtlasSrv)));
        Assert.Equal(668, (int)Marshal.OffsetOf<VolumetricFrameParamsGpu>(nameof(VolumetricFrameParamsGpu.FluidMacroMaskSrv)));
        Assert.Equal(672, (int)Marshal.OffsetOf<VolumetricFrameParamsGpu>(nameof(VolumetricFrameParamsGpu.FluidIndirSrv0)));
        Assert.Equal(676, (int)Marshal.OffsetOf<VolumetricFrameParamsGpu>(nameof(VolumetricFrameParamsGpu.FluidIndirSrv1)));
        Assert.Equal(680, (int)Marshal.OffsetOf<VolumetricFrameParamsGpu>(nameof(VolumetricFrameParamsGpu.FluidIndirSrv2)));
        Assert.Equal(684, (int)Marshal.OffsetOf<VolumetricFrameParamsGpu>(nameof(VolumetricFrameParamsGpu.FluidIndirSrv3)));

        var defaultVol = new VolumetricFrameParamsGpu();
        Assert.Equal(BindlessSrv.InvalidIndex, defaultVol.FluidParamsSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, defaultVol.FluidBrickMetaSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, defaultVol.FluidScalarAtlasSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, defaultVol.FluidMacroMaskSrv);
        Assert.Equal(BindlessSrv.InvalidIndex, defaultVol.FluidIndirSrv0);
        Assert.Equal(BindlessSrv.InvalidIndex, defaultVol.FluidIndirSrv1);
        Assert.Equal(BindlessSrv.InvalidIndex, defaultVol.FluidIndirSrv2);
        Assert.Equal(BindlessSrv.InvalidIndex, defaultVol.FluidIndirSrv3);

        Assert.Equal(112, Marshal.SizeOf<RestirDiPass.RestirParamsGpu>());
        Assert.Equal(112, Unsafe.SizeOf<RestirDiPass.RestirParamsGpu>());
        Assert.Equal(0, Marshal.SizeOf<RestirDiPass.RestirParamsGpu>() % 16);
        Assert.Equal(96, (int)Marshal.OffsetOf<RestirDiPass.RestirParamsGpu>(nameof(RestirDiPass.RestirParamsGpu.GpuLightBufSrv)));
        Assert.Equal(100, (int)Marshal.OffsetOf<RestirDiPass.RestirParamsGpu>(nameof(RestirDiPass.RestirParamsGpu.GpuLightCountSrv)));
        Assert.Equal(104, (int)Marshal.OffsetOf<RestirDiPass.RestirParamsGpu>(nameof(RestirDiPass.RestirParamsGpu.GpuLightCapacity)));
        Assert.Equal(108, (int)Marshal.OffsetOf<RestirDiPass.RestirParamsGpu>(nameof(RestirDiPass.RestirParamsGpu.PadGpuLight)));
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void VolumetricPass_NullFluid_IsByteIdentical()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount);
        using var emptyFluidPass = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Low, frameRing.FrameCount);

        var fluidMgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var camPos = new Vector3(0f, 4f, 14f);
        var target = new Vector3(0f, 4f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, 0.25f, 200f);
        var viewProj = view * proj;
        Assert.True(Matrix4x4.Invert(viewProj, out var invViewProj));

        var fog = HeightFogParamsGpu.FromValleyFog(density: 0.015f, maxDistance: 180f);
        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var rbNull = CreateReadback(device.Device, hdrBytes);
        using var rbEmptyFluid = CreateReadback(device.Device, hdrBytes);

        // 1. Baseline with fluidPass: null
        volumetricPass.ResetHistory();
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
            skyPass.Record(cmd, pbrPass, invViewProj, atmospherePass, sunDir, sunIntensity: 18f, skyExposure: 1.4f);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                fog, CloudParamsGpu.None, [],
                sunDir, sunIntensity: 18f, frameIndex: 0u, timeSeconds: 0.25f, cameraPos: camPos,
                fluidPass: null);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

            CopyTex2D(cmd, pbrPass.HdrColor, rbNull, hdrFootprint);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 2. Empty fluid pass (ActiveBrickCount == 0)
        volumetricPass.ResetHistory();
        {
            var slot = frameRing.BeginFrame();
            fluidMgr.StepLifecycle(camPos, 0.004f, 1f / 60f, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
            Assert.Equal(0, fluidMgr.ActiveBrickCount);

            var fp = SparseFluidParamsGpu.Default(1f / 60f, 1f / 60f);
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            emptyFluidPass.RecordStep(cmd, slot.Index, fluidMgr, in fp, ReadOnlySpan<SparseFluidInjectorGpu>.Empty);
            Assert.Equal(0u, emptyFluidPass.ActiveBrickCount);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
            skyPass.Record(cmd, pbrPass, invViewProj, atmospherePass, sunDir, sunIntensity: 18f, skyExposure: 1.4f);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                fog, CloudParamsGpu.None, [],
                sunDir, sunIntensity: 18f, frameIndex: 0u, timeSeconds: 0.25f, cameraPos: camPos,
                fluidPass: emptyFluidPass);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

            CopyTex2D(cmd, pbrPass.HdrColor, rbEmptyFluid, hdrFootprint);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var bytesNull = ReadRawBytes(rbNull, hdrBytes);
        var bytesEmpty = ReadRawBytes(rbEmptyFluid, hdrBytes);
        Assert.Equal(bytesNull, bytesEmpty);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void VolumetricPass_RendersSparseFluidSmokeAndFire()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Half, frameCount: frameRing.FrameCount);
        using var fluidPass = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Low, frameRing.FrameCount);

        var fluidMgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var actScratch = new SparseFluidActivityGpu[fluidMgr.Capacity];

        var camPos = new Vector3(0f, 4f, 14f);
        var target = new Vector3(0f, 4f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, 0.25f, 200f);
        var viewProj = view * proj;
        Assert.True(Matrix4x4.Invert(viewProj, out var invViewProj));
        const float pixelAngle = 0.008f;
        const float dt = 1f / 60f;

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var rbSky = CreateReadback(device.Device, hdrBytes);
        using var rbSmoke = CreateReadback(device.Device, hdrBytes);
        using var rbFire = CreateReadback(device.Device, hdrBytes);

        // 1. Baseline clear sky with fluidPass: null
        volumetricPass.ResetHistory();
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
            skyPass.Record(cmd, pbrPass, invViewProj, atmospherePass, sunDir, sunIntensity: 18f, skyExposure: 1.4f);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                HeightFogParamsGpu.None, CloudParamsGpu.None, [],
                sunDir, sunIntensity: 18f, frameIndex: 0u, timeSeconds: 0f, cameraPos: camPos,
                fluidPass: null);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

            CopyTex2D(cmd, pbrPass.HdrColor, rbSky, hdrFootprint);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 2. Dense cold smoke plume centered at (0, 4, 2) -> attenuates background sky
        var smokeInj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                new Vector3(0f, 4f, 2f),
                new Vector3(0f, 4f, 2f),
                radius: 2.0f,
                velDir: Vector3.UnitY,
                speed: 1.5f,
                soot: 12.0f,
                dust: 2.0f,
                temp: 0.0f,
                fuel: 0.0f,
                dustTint: new Vector3(0.45f, 0.42f, 0.40f),
                minLod: 0,
                maxLod: 0,
                priority: 180),
        };

        volumetricPass.ResetHistory();
        for (var f = 0; f < 6; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
            fluidMgr.StepLifecycle(camPos, pixelAngle, dt, smokeInj, activeAct);

            var fp = SparseFluidParamsGpu.Default(dt, (f + 1) * dt);
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            fluidPass.RecordStep(cmd, slot.Index, fluidMgr, in fp, smokeInj);

            if (f == 5)
            {
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
                skyPass.Record(cmd, pbrPass, invViewProj, atmospherePass, sunDir, sunIntensity: 18f, skyExposure: 1.4f);

                pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
                volumetricPass.RecordAsyncCompute(
                    cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                    HeightFogParamsGpu.None, CloudParamsGpu.None, [],
                    sunDir, sunIntensity: 18f, frameIndex: (uint)f, timeSeconds: (f + 1) * dt, cameraPos: camPos,
                    fluidPass: fluidPass);
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

                CopyTex2D(cmd, pbrPass.HdrColor, rbSmoke, hdrFootprint);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 3. Hot fireball centered at (0, 4, 2) -> warm orange HDR emission (R > B, above clear sky)
        fluidMgr.Reset();
        volumetricPass.ResetHistory();
        var fireInj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere,
                new Vector3(0f, 4f, 2f),
                new Vector3(0f, 4f, 2f),
                radius: 1.8f,
                velDir: Vector3.UnitY,
                speed: 1.5f,
                soot: 0.4f,
                dust: 0.0f,
                temp: 4.5f,
                fuel: 3.0f,
                dustTint: Vector3.One,
                minLod: 0,
                maxLod: 0,
                priority: 220),
        };

        for (var f = 0; f < 6; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
            fluidMgr.StepLifecycle(camPos, pixelAngle, dt, fireInj, activeAct);

            var fp = SparseFluidParamsGpu.Default(dt, (f + 1) * dt);
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            fluidPass.RecordStep(cmd, slot.Index, fluidMgr, in fp, fireInj);

            if (f == 5)
            {
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
                skyPass.Record(cmd, pbrPass, invViewProj, atmospherePass, sunDir, sunIntensity: 18f, skyExposure: 1.4f);

                pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
                volumetricPass.RecordAsyncCompute(
                    cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                    HeightFogParamsGpu.None, CloudParamsGpu.None, [],
                    sunDir, sunIntensity: 18f, frameIndex: (uint)f, timeSeconds: (f + 1) * dt, cameraPos: camPos,
                    fluidPass: fluidPass);
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

                CopyTex2D(cmd, pbrPass.HdrColor, rbFire, hdrFootprint);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var skyPx = ReadRgba16fAssertFinite(rbSky, hdrFootprint, w, h);
        var smokePx = ReadRgba16fAssertFinite(rbSmoke, hdrFootprint, w, h);
        var firePx = ReadRgba16fAssertFinite(rbFire, hdrFootprint, w, h);

        var skyCenter = AverageRegion(skyPx, w, 56, 56, 72, 72);
        var smokeCenter = AverageRegion(smokePx, w, 56, 56, 72, 72);
        var fireCenter = AverageRegion(firePx, w, 56, 56, 72, 72);

        var skyLuma = Luma(skyCenter);
        var smokeLuma = Luma(smokeCenter);
        Assert.True(skyLuma > 0.1f, $"Expected bright baseline sky luma > 0.1, got {skyLuma:F4}");
        Assert.True(
            smokeLuma < skyLuma * 0.70f,
            $"Expected dense cold smoke to attenuate sky (T < 0.70), got smokeLuma={smokeLuma:F4} vs skyLuma={skyLuma:F4}");

        Assert.True(
            fireCenter.X > fireCenter.Z && fireCenter.X > skyCenter.X + 0.50f,
            $"Expected hot fireball warm orange HDR radiance (R > B, R > skyR + 0.5), got fire=({fireCenter.X:F3},{fireCenter.Y:F3},{fireCenter.Z:F3}) vs sky=({skyCenter.X:F3},{skyCenter.Y:F3},{skyCenter.Z:F3})");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void VolumetricPass_InterleavesFogAcrossFluidSpan_AndOrdersOverlappingBrickmapWithFluid()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        var sunDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, -0.55f));
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(sunDir), frameCount: frameRing.FrameCount);
        using var volumetricPass = new VolumetricPass(device, bindless, w, h, VolumetricMarchScale.Full, frameCount: frameRing.FrameCount);
        using var fluidPass = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Low, frameRing.FrameCount);

        var fluidMgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
        var actScratch = new SparseFluidActivityGpu[fluidMgr.Capacity];

        var camPos = new Vector3(0f, 4f, 16f);
        var target = new Vector3(0f, 4f, 0f);
        var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, 0.25f, 200f);
        var viewProj = view * proj;
        const float pixelAngle = 0.008f;
        const float dt = 1f / 60f;

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
        using var rbFogOnly = CreateReadback(device.Device, hdrBytes);
        using var rbFogWithFluidAabb = CreateReadback(device.Device, hdrBytes);
        using var rbFrontFireOverBackSmoke = CreateReadback(device.Device, hdrBytes);
        using var rbRearFireUnoccluded = CreateReadback(device.Device, hdrBytes);
        using var rbFrontSmokeOverRearFire = CreateReadback(device.Device, hdrBytes);

        // 1. Height fog across a large fluid AABB whose center ray passes through empty space (no fog tunnel).
        var fog = HeightFogParamsGpu.FromValleyFog(density: 0.14f, baseY: 0f, heightFalloff: 0.08f, maxDistance: 120f);
        volumetricPass.ResetHistory();
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                fog, CloudParamsGpu.None, [],
                sunDir, sunIntensity: 18f, frameIndex: 0u, timeSeconds: 0.1f, cameraPos: camPos,
                fluidPass: null);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

            CopyTex2D(cmd, pbrPass.HdrColor, rbFogOnly, hdrFootprint);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // Two off-axis smoke bricks span fluid AABB [-8..8] in X and [-6..8] in Z while leaving center ray clear.
        var offAxisInj = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere, new Vector3(-6.5f, 4f, -4f), new Vector3(-6.5f, 4f, -4f),
                radius: 0.8f, velDir: Vector3.UnitY, speed: 0.5f, soot: 2.0f, dust: 0f, temp: 0f, fuel: 0f,
                dustTint: Vector3.One, minLod: 0, maxLod: 0, priority: 180),
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere, new Vector3(6.5f, 4f, 6f), new Vector3(6.5f, 4f, 6f),
                radius: 0.8f, velDir: Vector3.UnitY, speed: 0.5f, soot: 2.0f, dust: 0f, temp: 0f, fuel: 0f,
                dustTint: Vector3.One, minLod: 0, maxLod: 0, priority: 180),
        };

        volumetricPass.ResetHistory();
        for (var f = 0; f < 3; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
            fluidMgr.StepLifecycle(camPos, pixelAngle, dt, offAxisInj, activeAct);

            var fp = SparseFluidParamsGpu.Default(dt, (f + 1) * dt);
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            fluidPass.RecordStep(cmd, slot.Index, fluidMgr, in fp, offAxisInj);
            if (f == 2)
            {
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
                volumetricPass.RecordAsyncCompute(
                    cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                    fog, CloudParamsGpu.None, [],
                    sunDir, sunIntensity: 18f, frameIndex: 0u, timeSeconds: 0.1f, cameraPos: camPos,
                    fluidPass: fluidPass);
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

                CopyTex2D(cmd, pbrPass.HdrColor, rbFogWithFluidAabb, hdrFootprint);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        // 2. Overlapping brickmap + fluid ordering:
        //    (a) Foreground analytic fireball at z=+6 in front of dense fluid smoke at z=-2 stays bright.
        var overlapBrickCfg = new VolumetricBrickmapConfig(new Vector3(-16f, -2f, -16f), 1.0f);
        var frontAnalyticFire = new[]
        {
            VolumetricEmitterGpu.CreateFireball(new Vector3(0f, 4f, 6f), radius: 1.5f, tempK: 2800f, density: 2.2f, emissiveBoost: 8.0f),
        };
        var backDenseSmoke = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere, new Vector3(0f, 4f, -2f), new Vector3(0f, 4f, -2f),
                radius: 2.2f, velDir: Vector3.UnitY, speed: 1.0f, soot: 16.0f, dust: 0f, temp: 0f, fuel: 0f,
                dustTint: Vector3.One, minLod: 0, maxLod: 0, priority: 180),
        };

        fluidMgr.Reset();
        volumetricPass.ResetHistory();
        for (var f = 0; f < 5; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
            fluidMgr.StepLifecycle(camPos, pixelAngle, dt, backDenseSmoke, activeAct);

            var fp = SparseFluidParamsGpu.Default(dt, (f + 1) * dt);
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            fluidPass.RecordStep(cmd, slot.Index, fluidMgr, in fp, backDenseSmoke);
            if (f == 4)
            {
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
                volumetricPass.RecordAsyncCompute(
                    cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                    HeightFogParamsGpu.None, CloudParamsGpu.None, frontAnalyticFire,
                    sunDir, sunIntensity: 18f, brickmapConfig: overlapBrickCfg,
                    frameIndex: (uint)f, timeSeconds: 0.5f, cameraPos: camPos,
                    fluidPass: fluidPass);
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

                CopyTex2D(cmd, pbrPass.HdrColor, rbFrontFireOverBackSmoke, hdrFootprint);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        //    (b) Rear analytic fireball at z=-2 (unoccluded baseline vs occluded by front dense fluid smoke at z=+6).
        var rearAnalyticFire = new[]
        {
            VolumetricEmitterGpu.CreateFireball(new Vector3(0f, 4f, -2f), radius: 1.6f, tempK: 2800f, density: 2.2f, emissiveBoost: 8.0f),
        };
        volumetricPass.ResetHistory();
        {
            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
            cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

            pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
            volumetricPass.RecordAsyncCompute(
                cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                HeightFogParamsGpu.None, CloudParamsGpu.None, rearAnalyticFire,
                sunDir, sunIntensity: 18f, brickmapConfig: overlapBrickCfg,
                frameIndex: 4u, timeSeconds: 0.5f, cameraPos: camPos,
                fluidPass: null);
            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

            CopyTex2D(cmd, pbrPass.HdrColor, rbRearFireUnoccluded, hdrFootprint);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        var frontDenseSmoke = new[]
        {
            SparseFluidInjectorGpu.Create(
                SparseFluidInjectorMode.Sphere, new Vector3(0f, 4f, 6f), new Vector3(0f, 4f, 6f),
                radius: 2.2f, velDir: Vector3.UnitY, speed: 1.0f, soot: 18.0f, dust: 0f, temp: 0f, fuel: 0f,
                dustTint: Vector3.One, minLod: 0, maxLod: 0, priority: 180),
        };
        fluidMgr.Reset();
        volumetricPass.ResetHistory();
        for (var f = 0; f < 5; f++)
        {
            var slot = frameRing.BeginFrame();
            var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
            var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
            fluidMgr.StepLifecycle(camPos, pixelAngle, dt, frontDenseSmoke, activeAct);

            var fp = SparseFluidParamsGpu.Default(dt, (f + 1) * dt);
            var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj, viewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);
            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

            fluidPass.RecordStep(cmd, slot.Index, fluidMgr, in fp, frontDenseSmoke);
            if (f == 4)
            {
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0f, 0);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
                volumetricPass.RecordAsyncCompute(
                    cmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                    HeightFogParamsGpu.None, CloudParamsGpu.None, rearAnalyticFire,
                    sunDir, sunIntensity: 18f, brickmapConfig: overlapBrickCfg,
                    frameIndex: (uint)f, timeSeconds: 0.5f, cameraPos: camPos,
                    fluidPass: fluidPass);
                volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);

                CopyTex2D(cmd, pbrPass.HdrColor, rbFrontSmokeOverRearFire, hdrFootprint);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();
        AssertNoDebugErrors(device);

        var fogOnlyPx = ReadRgba16fAssertFinite(rbFogOnly, hdrFootprint, w, h);
        var fogFluidPx = ReadRgba16fAssertFinite(rbFogWithFluidAabb, hdrFootprint, w, h);
        var frontFirePx = ReadRgba16fAssertFinite(rbFrontFireOverBackSmoke, hdrFootprint, w, h);
        var rearFireUnoccPx = ReadRgba16fAssertFinite(rbRearFireUnoccluded, hdrFootprint, w, h);
        var frontSmokeRearFirePx = ReadRgba16fAssertFinite(rbFrontSmokeOverRearFire, hdrFootprint, w, h);

        var fogOnlyLuma = Luma(AverageRegion(fogOnlyPx, w, 56, 56, 72, 72));
        var fogFluidLuma = Luma(AverageRegion(fogFluidPx, w, 56, 56, 72, 72));
        Assert.True(fogOnlyLuma > 0.02f, $"Expected non-trivial valley fog baseline, got {fogOnlyLuma:F4}");
        Assert.True(
            fogFluidLuma >= fogOnlyLuma * 0.70f,
            $"Expected height fog to accumulate across fluid span (no fog tunnel), got fogFluid={fogFluidLuma:F4} vs fogOnly={fogOnlyLuma:F4}");

        var frontFireCenter = AverageRegion(frontFirePx, w, 58, 58, 70, 70);
        Assert.True(
            frontFireCenter.X > 0.8f && frontFireCenter.X > frontFireCenter.Z,
            $"Expected foreground analytic fireball in front of rear dense smoke to stay bright warm orange, got ({frontFireCenter.X:F3},{frontFireCenter.Y:F3},{frontFireCenter.Z:F3})");

        var rearUnoccLuma = Luma(AverageRegion(rearFireUnoccPx, w, 58, 58, 70, 70));
        var rearOccLuma = Luma(AverageRegion(frontSmokeRearFirePx, w, 58, 58, 70, 70));
        Assert.True(rearUnoccLuma > 0.5f, $"Expected bright unoccluded rear fireball, got {rearUnoccLuma:F4}");
        Assert.True(
            rearOccLuma < rearUnoccLuma * 0.50f,
            $"Expected front dense smoke to attenuate rear analytic fireball, got occluded={rearOccLuma:F4} vs unoccluded={rearUnoccLuma:F4}");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void RestirDiPass_NullGpuVpls_IsByteIdentical()
    {
        const uint w = 128;
        const uint h = 128;

        var tempGlb = Path.Combine(Path.GetTempPath(), $"fensalir-cut4b-nullvpl-{Guid.NewGuid():N}.glb");
        try
        {
            WriteFloorGlb(tempGlb);

            using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var blueNoise = new BlueNoiseResource(device, bindless);
            using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
            using var restirPass = new RestirDiPass(device, bindless, w, h, sharedBlueNoise: blueNoise, frameCount: frameRing.FrameCount);
            using var floorScene = GltfMeshLoader.LoadFromFile(device, bindless, tempGlb);

            var camPos = new Vector3(0f, 5f, 9f);
            var target = new Vector3(0f, 0f, 0f);
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            const float zNear = 0.25f;
            const float zFar = 100f;
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, zNear, zFar);
            var viewProj = view * proj;
            var drawItems = new[] { new PbrMeshPass.DrawItem(floorScene, Matrix4x4.Identity) };

            var cpuLights = new[]
            {
                RestirLightGpu.CreatePoint(new Vector3(-1.5f, 2.0f, 0f), 15f, new Vector3(1.0f, 0.8f, 0.5f), 4.0f, 0.2f),
                RestirLightGpu.CreatePoint(new Vector3(1.5f, 2.0f, 0f), 15f, new Vector3(0.5f, 0.8f, 1.0f), 4.0f, 0.2f),
            };

            var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
            using var rbA = CreateReadback(device.Device, hdrBytes);
            using var rbB = CreateReadback(device.Device, hdrBytes);

            restirPass.ResetHistory();
            {
                var slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                pbrPass.Record(cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f), ibl: null, shadowDataSrv: null, usedDepthPrepass: false);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                restirPass.Record(cmd, slot.Index, camSrv, pbrPass, cpuLights, frameIndex: 0u, zNear: zNear, zFar: zFar);

                CopyTex2D(cmd, pbrPass.HdrColor, rbA, hdrFootprint);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
            }

            restirPass.ResetHistory();
            {
                var slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                pbrPass.Record(cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f), ibl: null, shadowDataSrv: null, usedDepthPrepass: false);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                restirPass.Record(
                    cmd, slot.Index, camSrv, pbrPass, cpuLights, frameIndex: 0u, zNear: zNear, zFar: zFar,
                    gpuLightBufferSrv: null, gpuLightCountSrv: null, gpuLightCapacity: 32u);

                CopyTex2D(cmd, pbrPass.HdrColor, rbB, hdrFootprint);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
            }

            device.WaitForIdle();
            AssertNoDebugErrors(device);

            Assert.Equal(ReadRawBytes(rbA, hdrBytes), ReadRawBytes(rbB, hdrBytes));
        }
        finally
        {
            if (File.Exists(tempGlb))
            {
                File.Delete(tempGlb);
            }
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void RestirDiPass_LitBySparseFluidFireVpls_ZeroReadback()
    {
        const uint w = 128;
        const uint h = 128;

        var tempGlb = Path.Combine(Path.GetTempPath(), $"fensalir-cut4b-firevpl-{Guid.NewGuid():N}.glb");
        try
        {
            WriteFloorGlb(tempGlb);

            using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var asyncCompute = new AsyncComputeQueue(
                device.Device, device.ComputeQueue, device.DirectQueue, frameRing.CurrentSlot.ComputeAllocator);
            using var blueNoise = new BlueNoiseResource(device, bindless);
            using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
            using var restirPass = new RestirDiPass(device, bindless, w, h, sharedBlueNoise: blueNoise, frameCount: frameRing.FrameCount);
            using var fluidPass = new SparseFluidPass(device, bindless, SparseFluidQualityTier.Low, frameRing.FrameCount, maxVpls: 256);
            using var floorScene = GltfMeshLoader.LoadFromFile(device, bindless, tempGlb);

            var fluidMgr = new SparseFluidBrickManager(SparseFluidQualityTier.Low);
            var actScratch = new SparseFluidActivityGpu[fluidMgr.Capacity];

            var camPos = new Vector3(0f, 5f, 9f);
            var target = new Vector3(0f, 0f, 0f);
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            const float zNear = 0.25f;
            const float zFar = 100f;
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, zNear, zFar);
            var viewProj = view * proj;
            var drawItems = new[] { new PbrMeshPass.DrawItem(floorScene, Matrix4x4.Identity) };

            const float pixelAngle = 0.008f;
            const float dt = 1f / 60f;

            var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrBytes);
            using var rbDark = CreateReadback(device.Device, hdrBytes);
            using var rbGpuVpl = CreateReadback(device.Device, hdrBytes);
            using var rbHybrid = CreateReadback(device.Device, hdrBytes);
            using var rbDrained = CreateReadback(device.Device, hdrBytes);

            // 1. Dark baseline (0 CPU lights, null GPU VPLs)
            restirPass.ResetHistory();
            {
                var slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                pbrPass.Record(cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f), ibl: null, shadowDataSrv: null, usedDepthPrepass: false);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                restirPass.Record(cmd, slot.Index, camSrv, pbrPass, ReadOnlySpan<RestirLightGpu>.Empty, frameIndex: 0u, zNear: zNear, zFar: zFar);

                CopyTex2D(cmd, pbrPass.HdrColor, rbDark, hdrFootprint);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
            }

            // 2. GPU-only Fire VPLs from hot fireball above floor (AsyncCompute -> Direct, zero CPU readback)
            var fireInj = new[]
            {
                SparseFluidInjectorGpu.Create(
                    SparseFluidInjectorMode.Sphere,
                    new Vector3(0f, 1.8f, 0f),
                    new Vector3(0f, 1.8f, 0f),
                    radius: 1.5f,
                    velDir: Vector3.UnitY,
                    speed: 1.5f,
                    soot: 1.0f,
                    dust: 0.0f,
                    temp: 4.5f,
                    fuel: 3.0f,
                    dustTint: Vector3.One,
                    minLod: 0,
                    maxLod: 0,
                    priority: 220),
            };

            restirPass.ResetHistory();
            uint frameCounter = 0;
            for (var f = 0; f < 5; f++)
            {
                var slot = frameRing.BeginFrame();
                var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
                var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
                fluidMgr.StepLifecycle(camPos, pixelAngle, dt, fireInj, activeAct);

                var fp = SparseFluidParamsGpu.Default(dt, (f + 1) * dt, vplIntensityScale: 3.0f);
                var computeToken = asyncCompute.Submit(slot, bindless, computeCmd =>
                {
                    fluidPass.RecordStep(computeCmd, slot.Index, fluidMgr, in fp, fireInj);
                });
                asyncCompute.WaitOnDirectQueue(computeToken);

                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                pbrPass.Record(cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f), ibl: null, shadowDataSrv: null, usedDepthPrepass: false);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                fluidPass.TransitionVplsForRead(cmd);
                restirPass.Record(
                    cmd, slot.Index, camSrv, pbrPass,
                    ReadOnlySpan<RestirLightGpu>.Empty,
                    frameCounter++,
                    zNear: zNear, zFar: zFar,
                    gpuLightBufferSrv: fluidPass.VplBufferSrv,
                    gpuLightCountSrv: fluidPass.VplCountSrv,
                    gpuLightCapacity: fluidPass.MaxVpls);
                fluidPass.RestoreVplsToCommon(cmd);

                if (f == 4)
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, rbGpuVpl, hdrFootprint);
                }

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
            }

            // 3. Hybrid CPU + GPU VPL list check (add a cool blue CPU point light alongside live GPU fire VPLs)
            var cpuBlueLight = new[]
            {
                RestirLightGpu.CreatePoint(new Vector3(0f, 2.0f, 0f), 25f, new Vector3(0.05f, 0.25f, 4.0f), 8.0f, 0.2f),
            };
            for (var f = 0; f < 4; f++)
            {
                var slot = frameRing.BeginFrame();
                var hasAct = fluidPass.TryConsumeActivity(slot.Index, actScratch, out var actCnt);
                var activeAct = hasAct ? actScratch.AsSpan(0, actCnt) : ReadOnlySpan<SparseFluidActivityGpu>.Empty;
                fluidMgr.StepLifecycle(camPos, pixelAngle, dt, fireInj, activeAct);

                var fp = SparseFluidParamsGpu.Default(dt, (f + 6) * dt, vplIntensityScale: 3.0f);
                var computeToken = asyncCompute.Submit(slot, bindless, computeCmd =>
                {
                    fluidPass.RecordStep(computeCmd, slot.Index, fluidMgr, in fp, fireInj);
                });
                asyncCompute.WaitOnDirectQueue(computeToken);

                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                pbrPass.Record(cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f), ibl: null, shadowDataSrv: null, usedDepthPrepass: false);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                fluidPass.TransitionVplsForRead(cmd);
                restirPass.Record(
                    cmd, slot.Index, camSrv, pbrPass,
                    cpuBlueLight,
                    frameCounter++,
                    zNear: zNear, zFar: zFar,
                    gpuLightBufferSrv: fluidPass.VplBufferSrv,
                    gpuLightCountSrv: fluidPass.VplCountSrv,
                    gpuLightCapacity: fluidPass.MaxVpls);
                fluidPass.RestoreVplsToCommon(cmd);

                if (f == 3)
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, rbHybrid, hdrFootprint);
                }

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
            }

            // 4. Drain / reset fluid WITHOUT ResetHistory -> shrinking totalLights must cleanly drop irradiance to 0 (0 OOB / 0 GBV)
            fluidMgr.Reset();
            {
                var slot = frameRing.BeginFrame();
                fluidMgr.StepLifecycle(camPos, pixelAngle, dt, ReadOnlySpan<SparseFluidInjectorGpu>.Empty, ReadOnlySpan<SparseFluidActivityGpu>.Empty);
                Assert.Equal(0, fluidMgr.ActiveBrickCount);

                var fp = SparseFluidParamsGpu.Default(dt, 10f * dt);
                var computeToken = asyncCompute.Submit(slot, bindless, computeCmd =>
                {
                    fluidPass.RecordStep(computeCmd, slot.Index, fluidMgr, in fp, ReadOnlySpan<SparseFluidInjectorGpu>.Empty);
                });
                asyncCompute.WaitOnDirectQueue(computeToken);

                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                pbrPass.Record(cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f), ibl: null, shadowDataSrv: null, usedDepthPrepass: false);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                fluidPass.TransitionVplsForRead(cmd);
                restirPass.Record(
                    cmd, slot.Index, camSrv, pbrPass,
                    ReadOnlySpan<RestirLightGpu>.Empty,
                    frameCounter++,
                    zNear: zNear, zFar: zFar,
                    gpuLightBufferSrv: fluidPass.VplBufferSrv,
                    gpuLightCountSrv: fluidPass.VplCountSrv,
                    gpuLightCapacity: fluidPass.MaxVpls);
                fluidPass.RestoreVplsToCommon(cmd);

                CopyTex2D(cmd, pbrPass.HdrColor, rbDrained, hdrFootprint);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
            }

            device.WaitForIdle();
            AssertNoDebugErrors(device);

            var darkPx = ReadRgba16fAssertFinite(rbDark, hdrFootprint, w, h);
            var gpuVplPx = ReadRgba16fAssertFinite(rbGpuVpl, hdrFootprint, w, h);
            var hybridPx = ReadRgba16fAssertFinite(rbHybrid, hdrFootprint, w, h);
            var drainedPx = ReadRgba16fAssertFinite(rbDrained, hdrFootprint, w, h);

            var darkCenter = AverageRegion(darkPx, w, 44, 52, 84, 92);
            var gpuVplCenter = AverageRegion(gpuVplPx, w, 44, 52, 84, 92);
            var hybridCenter = AverageRegion(hybridPx, w, 44, 52, 84, 92);
            var drainedCenter = AverageRegion(drainedPx, w, 44, 52, 84, 92);

            Assert.True(darkCenter.X < 1e-5f && darkCenter.Y < 1e-5f && darkCenter.Z < 1e-5f,
                $"Expected zero dark baseline irradiance, got ({darkCenter.X},{darkCenter.Y},{darkCenter.Z})");
            Assert.True(gpuVplCenter.X > darkCenter.X + 0.05f,
                $"Expected significant GPU fire VPL irradiance on floor (meanR > 0.05), got R={gpuVplCenter.X:F4}");
            Assert.True(gpuVplCenter.X > gpuVplCenter.Z * 1.5f,
                $"Expected warm orange fire VPL tint (R > 1.5*B), got ({gpuVplCenter.X:F4},{gpuVplCenter.Y:F4},{gpuVplCenter.Z:F4})");
            Assert.True(hybridCenter.Z > gpuVplCenter.Z + 0.02f,
                $"Expected hybrid CPU blue + GPU fire VPLs to add blue irradiance, got hybridB={hybridCenter.Z:F4} vs gpuOnlyB={gpuVplCenter.Z:F4}");
            Assert.True(hybridCenter.X - hybridCenter.Z * (0.05f / 4.0f) > 0.03f,
                $"Expected hybrid CPU+GPU to retain warm GPU fire VPL red irradiance alongside blue CPU light, got hybrid=({hybridCenter.X:F4},{hybridCenter.Y:F4},{hybridCenter.Z:F4})");
            Assert.True(drainedCenter.X < 1e-5f && drainedCenter.Y < 1e-5f && drainedCenter.Z < 1e-5f,
                $"Expected drained fluid VPL irradiance to drop back to 0, got ({drainedCenter.X},{drainedCenter.Y},{drainedCenter.Z})");
        }
        finally
        {
            if (File.Exists(tempGlb))
            {
                File.Delete(tempGlb);
            }
        }
    }

    private static void WriteFloorGlb(string path)
    {
        var model = ModelRoot.CreateModel();
        var mat = model.CreateMaterial("MatteFloor");
        mat.InitializePBRMetallicRoughness();
        var baseColor = mat.FindChannel("BaseColor")!.Value;
        baseColor.Color = new Vector4(0.85f, 0.85f, 0.85f, 1.0f);
        var mr = mat.FindChannel("MetallicRoughness")!.Value;
        mr.Parameters[0].Value = 0.0f;
        mr.Parameters[1].Value = 0.85f;

        var positions = new[]
        {
            new Vector3(-25f, 0f, -25f),
            new Vector3( 25f, 0f, -25f),
            new Vector3( 25f, 0f,  25f),
            new Vector3(-25f, 0f,  25f),
        };
        var normals = new[] { Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY };
        var uvs = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) };
        var indices = new uint[] { 0, 2, 1, 0, 3, 2 };

        var mesh = model.CreateMesh("Floor");
        var prim = mesh.CreatePrimitive();
        prim.Material = mat;

        var posAcc = model.CreateAccessor();
        posAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(positions.AsSpan()).ToArray()), 0, positions.Length, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("POSITION", posAcc);

        var nrmAcc = model.CreateAccessor();
        nrmAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(normals.AsSpan()).ToArray()), 0, normals.Length, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("NORMAL", nrmAcc);

        var uvAcc = model.CreateAccessor();
        uvAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(uvs.AsSpan()).ToArray()), 0, uvs.Length, new AttributeFormat(DimensionType.VEC2, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("TEXCOORD_0", uvAcc);

        var idxAcc = model.CreateAccessor();
        idxAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(indices.AsSpan()).ToArray()), 0, indices.Length, new AttributeFormat(DimensionType.SCALAR, EncodingType.UNSIGNED_INT, false));
        prim.SetIndexAccessor(idxAcc);

        var scene = model.UseScene("Default");
        var node = scene.CreateNode("Floor");
        node.Mesh = mesh;
        model.SaveGLB(path);
    }

    private static Vector4 AverageRegion(Vector4[] px, uint w, int x0, int y0, int x1, int y1)
    {
        var sum = Vector4.Zero;
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                sum += px[y * (int)w + x];
                count++;
            }
        }
        return count > 0 ? sum / count : Vector4.Zero;
    }

    private static float Luma(Vector4 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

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
        D3D12TrackedResource tex,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint footprint)
    {
        var prevState = tex.State;
        tex.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, footprint), 0, 0, 0,
            new TextureCopyLocation(tex.Resource, 0), null);
        tex.Transition(cmd, prevState);
    }

    private static byte[] ReadRawBytes(ID3D12Resource readback, ulong totalBytes)
    {
        var span = readback.Map<byte>(0, (int)totalBytes);
        try
        {
            return span.ToArray();
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static Vector4[] ReadRgba16fAssertFinite(ID3D12Resource readback, PlacedSubresourceFootPrint fp, uint width, uint height)
    {
        var result = new Vector4[width * height];
        var span = readback.Map<byte>(0, (int)(fp.Footprint.RowPitch * height));
        try
        {
            for (uint y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice((int)(y * fp.Footprint.RowPitch), (int)(width * 8u)));
                for (uint x = 0; x < width; x++)
                {
                    var r = (float)row[(int)(x * 4 + 0)];
                    var g = (float)row[(int)(x * 4 + 1)];
                    var b = (float)row[(int)(x * 4 + 2)];
                    var a = (float)row[(int)(x * 4 + 3)];
                    Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) && float.IsFinite(a),
                        $"Non-finite HDR pixel at ({x},{y}): ({r},{g},{b},{a})");
                    result[y * width + x] = new Vector4(r, g, b, a);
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
