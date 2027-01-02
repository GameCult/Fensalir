using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut5TaaAndIndirectTests
{
    private const uint Width = 1280;
    private const uint Height = 720;

    private const string SponzaGltfPath = @"F:\Temp\sponza\Models\Sponza\glTF\Sponza.gltf";

    [Fact]
    public void IndirectDrawPass_FrustumCullsOnGpu_AndWritesAccurateMotionVectors()
    {
        const uint w = 256;
        const uint h = 256;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var indirectPass = new IndirectDrawPass(device, bindless, maxInstances: 128, maxTemplates: 8, frameCount: frameRing.FrameCount);

        // Build a minimal self-contained CCW unit quad/cube in the XY plane facing +Z (towards camera).
        var vertices = new PbrVertex[]
        {
            new() { Position = new Vector3(-0.35f, -0.35f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 1f) },
            new() { Position = new Vector3( 0.35f, -0.35f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(1f, 1f) },
            new() { Position = new Vector3( 0.35f,  0.35f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(1f, 0f) },
            new() { Position = new Vector3(-0.35f,  0.35f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 0f) },
        };
        var indices = new uint[] { 0, 1, 2, 0, 2, 3 };
        var materials = new PbrMaterialGpu[]
        {
            new()
            {
                BaseColorFactor = new Vector4(0.8f, 0.7f, 0.6f, 1.0f),
                EmissiveFactorAndMetallic = new Vector4(0f, 0f, 0f, 0.0f),
                RoughnessFactor = 0.5f,
                NormalScale = 1.0f,
                BaseColorSrv = uint.MaxValue,
                MetallicRoughnessSrv = uint.MaxValue,
                NormalSrv = uint.MaxValue,
                EmissiveSrv = uint.MaxValue,
                DoubleSided = 0u,
                AlphaMode = 0u,
                AlphaCutoff = 0.5f,
            },
        };

        var vertices2 = new PbrVertex[]
        {
            new() { Position = new Vector3(-0.30f, -0.30f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 1f) },
            new() { Position = new Vector3( 0.30f, -0.30f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(1f, 1f) },
            new() { Position = new Vector3( 0.30f,  0.30f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(1f, 0f) },
            new() { Position = new Vector3(-0.30f,  0.30f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 0f) },
        };
        var indices2 = new uint[] { 0, 1, 2, 0, 2, 3 };

        using var vb = CreateUploadedStructuredBuffer(device.Device, vertices, "Test.IndirectVB");
        using var ib = CreateUploadedStructuredBuffer(device.Device, indices, "Test.IndirectIB");
        using var vb2 = CreateUploadedStructuredBuffer(device.Device, vertices2, "Test.IndirectVB2");
        using var ib2 = CreateUploadedStructuredBuffer(device.Device, indices2, "Test.IndirectIB2");
        using var mb = CreateUploadedStructuredBuffer(device.Device, materials, "Test.IndirectMB");

        var vbSrv = bindless.AllocateSrv(vb, StructuredSrvDesc((uint)vertices.Length, (uint)Unsafe.SizeOf<PbrVertex>()));
        var ibSrv = bindless.AllocateSrv(ib, StructuredSrvDesc((uint)indices.Length, sizeof(uint)));
        var vb2Srv = bindless.AllocateSrv(vb2, StructuredSrvDesc((uint)vertices2.Length, (uint)Unsafe.SizeOf<PbrVertex>()));
        var ib2Srv = bindless.AllocateSrv(ib2, StructuredSrvDesc((uint)indices2.Length, sizeof(uint)));
        var mbSrv = bindless.AllocateSrv(mb, StructuredSrvDesc((uint)materials.Length, (uint)Unsafe.SizeOf<PbrMaterialGpu>()));

        try
        {
            var cameraPos = new Vector3(0f, 0f, 12f);
            var target = Vector3.Zero;
            var view = Matrix4x4.CreateLookAt(cameraPos, target, Vector3.UnitY);
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1.0f, 0.5f, 50.0f);
            var viewProj = view * proj;

            var templates = new[]
            {
                new MeshDrawTemplateGpu
                {
                    VertexSrv = vbSrv.Index,
                    IndexSrv = ibSrv.Index,
                    MaterialSrv = mbSrv.Index,
                    FirstIndex = 0u,
                    IndexCount = (uint)indices.Length,
                    MaterialIndex = 0u,
                },
                new MeshDrawTemplateGpu
                {
                    VertexSrv = vb2Srv.Index,
                    IndexSrv = ib2Srv.Index,
                    MaterialSrv = mbSrv.Index,
                    FirstIndex = 0u,
                    IndexCount = (uint)indices2.Length,
                    MaterialIndex = 0u,
                },
            };

            // Build 64 instances:
            //   [0..15]  Static inside frustum (left half, X in [-4.5, -1.5], template 0)
            //   [16..31] Moving inside frustum (right half, X in [1.5, 4.5], moved +0.6m in X, template 1)
            //   [32..47] Behind the camera (Z = 20..35)
            //   [48..55] Beyond the far plane (cameraPos.z = 12, far = 50 -> far at z = -38; placed at z = -45..-52)
            //   [56..63] Far outside left/right/top/bottom frustum (X/Y = ±50)
            const float moveDeltaX = 0.6f;
            var instances = new IndirectInstanceGpu[64];
            for (var i = 0; i < 16; i++)
            {
                var row = i / 4;
                var col = i % 4;
                var pos = new Vector3(-4.5f + col * 1.0f, -1.5f + row * 1.0f, 0f);
                var model = Matrix4x4.CreateTranslation(pos);
                instances[i] = new IndirectInstanceGpu
                {
                    Model = model,
                    PrevModel = model,
                    NormalMatrix = Matrix4x4.Identity,
                    BoundsCenter = pos,
                    BoundsRadius = 0.5f,
                    MeshIndex = 0u,
                    MaterialIndex = 0u,
                };
            }

            for (var i = 0; i < 16; i++)
            {
                var row = i / 4;
                var col = i % 4;
                var pos = new Vector3(1.5f + col * 1.0f, -1.5f + row * 1.0f, 0f);
                var prevPos = pos - new Vector3(moveDeltaX, 0f, 0f);
                instances[16 + i] = new IndirectInstanceGpu
                {
                    Model = Matrix4x4.CreateTranslation(pos),
                    PrevModel = Matrix4x4.CreateTranslation(prevPos),
                    NormalMatrix = Matrix4x4.Identity,
                    BoundsCenter = pos,
                    BoundsRadius = 0.5f,
                    MeshIndex = 1u,
                    MaterialIndex = 0u,
                };
            }

            for (var i = 0; i < 16; i++)
            {
                var pos = new Vector3(0f, 0f, 20f + i * 1.0f);
                var model = Matrix4x4.CreateTranslation(pos);
                instances[32 + i] = new IndirectInstanceGpu
                {
                    Model = model,
                    PrevModel = model,
                    NormalMatrix = Matrix4x4.Identity,
                    BoundsCenter = pos,
                    BoundsRadius = 0.5f,
                    MeshIndex = 0u,
                    MaterialIndex = 0u,
                };
            }

            // Far-plane culled instances (z < -38).
            for (var i = 0; i < 8; i++)
            {
                var pos = new Vector3(0f, 0f, -45f - i * 1.0f);
                var model = Matrix4x4.CreateTranslation(pos);
                instances[48 + i] = new IndirectInstanceGpu
                {
                    Model = model,
                    PrevModel = model,
                    NormalMatrix = Matrix4x4.Identity,
                    BoundsCenter = pos,
                    BoundsRadius = 0.5f,
                    MeshIndex = 1u,
                    MaterialIndex = 0u,
                };
            }

            for (var i = 0; i < 8; i++)
            {
                var sign = (i & 1) == 0 ? 1f : -1f;
                var pos = (i & 2) == 0
                    ? new Vector3(sign * 50f, 0f, 0f)
                    : new Vector3(0f, sign * 50f, 0f);
                var model = Matrix4x4.CreateTranslation(pos);
                instances[56 + i] = new IndirectInstanceGpu
                {
                    Model = model,
                    PrevModel = model,
                    NormalMatrix = Matrix4x4.Identity,
                    BoundsCenter = pos,
                    BoundsRadius = 0.5f,
                    MeshIndex = 0u,
                    MaterialIndex = 0u,
                };
            }

            // Compute expected screen-space UV velocity for a moving quad center at z = 0.
            var sampleCurr = new Vector3(2.5f, 0.5f, 0f);
            var samplePrev = sampleCurr - new Vector3(moveDeltaX, 0f, 0f);
            var currClip = Vector4.Transform(new Vector4(sampleCurr, 1f), viewProj);
            var prevClip = Vector4.Transform(new Vector4(samplePrev, 1f), viewProj);
            var expectedVelX = ((currClip.X / currClip.W) - (prevClip.X / prevClip.W)) * 0.5f;

            using var countReadback = device.Device.CreateCommittedResource(
                HeapType.Readback,
                ResourceDescription.Buffer(4),
                ResourceStates.CopyDest);

            var velFootprint = GetPlacedFootprint(Format.R16G16_Float, w, h, out var velReadbackSize);
            using var velReadback = device.Device.CreateCommittedResource(
                HeapType.Readback,
                ResourceDescription.Buffer(velReadbackSize),
                ResourceStates.CopyDest);

            var depthFootprint = GetPlacedFootprint(Format.R32_Float, w, h, out var depthReadbackSize);
            using var depthReadback = device.Device.CreateCommittedResource(
                HeapType.Readback,
                ResourceDescription.Buffer(depthReadbackSize),
                ResourceStates.CopyDest);

            var slot = frameRing.BeginFrame();
            var camSrv = pbrPass.UpdateFrameCamera(
                slot.Index,
                viewProj,
                viewProj,
                viewProj,
                cameraPos,
                Vector2.Zero,
                Vector2.Zero);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct,
                slot.DirectAllocator);

            indirectPass.RecordCull(cmd, slot.Index, camSrv, instances, templates);

            // Reverse-Z depth prepass via ExecuteIndirect.
            pbrPass.RecordIndirectDepthPrepass(
                cmd,
                slot.Index,
                indirectPass,
                maxCommandCount: (uint)instances.Length,
                clearDepth: true,
                transitionForComputeRead: false);

            // Main PBR + Velocity MRT pass via ExecuteIndirect.
            pbrPass.RecordIndirect(
                cmd,
                slot.Index,
                indirectPass,
                maxCommandCount: (uint)instances.Length,
                clearColor: new Color4(0f, 0f, 0f, 1f),
                usedDepthPrepass: true,
                clearTargets: true);

            // Copy countBuffer, VelocityTarget, and DepthTarget to readback buffers.
            indirectPass.CountBuffer.Transition(cmd, ResourceStates.CopySource);
            pbrPass.VelocityTarget.Transition(cmd, ResourceStates.CopySource);
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.CopySource);

            cmd.CopyBufferRegion(countReadback, 0, indirectPass.CountBuffer.Resource, 0, 4);
            cmd.CopyTextureRegion(
                new TextureCopyLocation(velReadback, velFootprint),
                0, 0, 0,
                new TextureCopyLocation(pbrPass.VelocityTarget.Resource, 0),
                null);
            cmd.CopyTextureRegion(
                new TextureCopyLocation(depthReadback, depthFootprint),
                0, 0, 0,
                new TextureCopyLocation(pbrPass.DepthTarget.Resource, 0),
                null);

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

            // 1. Verify exact GPU frustum cull count == 32.
            var countSpan = countReadback.Map<byte>(0, 4);
            uint visibleCount;
            try
            {
                visibleCount = MemoryMarshal.Read<uint>(countSpan);
            }
            finally
            {
                countReadback.Unmap(0, null);
            }
            Assert.Equal(32u, visibleCount);

            // 2. Verify static (left half) vs moving (right half) motion vectors on rendered geometry pixels.
            var velSpan = velReadback.Map<byte>(0, (int)velReadbackSize);
            var depthSpan = depthReadback.Map<byte>(0, (int)depthReadbackSize);
            try
            {
                var staticGeomPixels = 0;
                var staticMaxVel = 0f;
                var movingGeomPixels = 0;
                var movingVelErrSum = 0d;

                for (uint y = 0; y < h; y++)
                {
                    var velRow = MemoryMarshal.Cast<byte, Half>(
                        velSpan.Slice((int)(y * velFootprint.Footprint.RowPitch), (int)(w * 4u)));
                    var depthRow = MemoryMarshal.Cast<byte, float>(
                        depthSpan.Slice((int)(y * depthFootprint.Footprint.RowPitch), (int)(w * 4u)));

                    for (uint x = 0; x < w; x++)
                    {
                        var depth = depthRow[(int)x];
                        if (depth <= 0.0f)
                        {
                            continue;
                        }

                        var vx = (float)velRow[(int)(x * 2)];
                        var vy = (float)velRow[(int)(x * 2 + 1)];
                        var mag = MathF.Sqrt(vx * vx + vy * vy);

                        if (x < w / 2)
                        {
                            staticGeomPixels++;
                            if (mag > staticMaxVel) staticMaxVel = mag;
                        }
                        else
                        {
                            movingGeomPixels++;
                            movingVelErrSum += MathF.Abs(vx - expectedVelX);
                            Assert.True(MathF.Abs(vy) < 1e-3f, $"Expected near-zero Y velocity for X-moving instance, got {vy}");
                        }
                    }
                }

                Assert.True(staticGeomPixels > 500, $"Expected > 500 static indirect geometry pixels on left half, got {staticGeomPixels}");
                Assert.True(movingGeomPixels > 500, $"Expected > 500 moving indirect geometry pixels on right half, got {movingGeomPixels}");
                Assert.True(staticMaxVel < 1e-4f, $"Expected static indirect velocity magnitude < 1e-4, got {staticMaxVel}");

                var meanVelErr = (float)(movingVelErrSum / movingGeomPixels);
                Assert.True(meanVelErr < 0.002f, $"Expected moving indirect X velocity ~ {expectedVelX:F5} (mean err < 0.002), got mean err {meanVelErr:F5}");
            }
            finally
            {
                depthReadback.Unmap(0, null);
                velReadback.Unmap(0, null);
            }
        }
        finally
        {
            bindless.Free(mbSrv);
            bindless.Free(ib2Srv);
            bindless.Free(vb2Srv);
            bindless.Free(ibSrv);
            bindless.Free(vbSrv);
        }
    }

    [Fact]
    public void TaaAndRcas_DynamicCameraAndRcasMaxSharpness_ReprojectsCleanlyWithoutBlowup()
    {
        const uint w = 128;
        const uint h = 128;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(Vector3.Normalize(new Vector3(0.2f, 0.85f, 0.5f))), frameCount: frameRing.FrameCount);
        using var taaPass = new TaaPass(device, bindless, w, h);
        using var indirectPass = new IndirectDrawPass(device, bindless, maxInstances: 8, maxTemplates: 2, frameCount: frameRing.FrameCount);

        // Minimal CCW quad in front of the camera surrounded by procedural sky.
        var vertices = new PbrVertex[]
        {
            new() { Position = new Vector3(-1.2f, -1.2f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 1f) },
            new() { Position = new Vector3( 1.2f, -1.2f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(1f, 1f) },
            new() { Position = new Vector3( 1.2f,  1.2f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(1f, 0f) },
            new() { Position = new Vector3(-1.2f,  1.2f, 0f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 0f) },
        };
        var indices = new uint[] { 0, 1, 2, 0, 2, 3 };
        var materials = new PbrMaterialGpu[]
        {
            new()
            {
                BaseColorFactor = new Vector4(0.75f, 0.55f, 0.35f, 1.0f),
                EmissiveFactorAndMetallic = new Vector4(0f, 0f, 0f, 0.0f),
                RoughnessFactor = 0.45f,
                NormalScale = 1.0f,
                BaseColorSrv = uint.MaxValue,
                MetallicRoughnessSrv = uint.MaxValue,
                NormalSrv = uint.MaxValue,
                EmissiveSrv = uint.MaxValue,
                DoubleSided = 0u,
                AlphaMode = 0u,
                AlphaCutoff = 0.5f,
            },
        };

        using var vb = CreateUploadedStructuredBuffer(device.Device, vertices, "Test.DynCamVB");
        using var ib = CreateUploadedStructuredBuffer(device.Device, indices, "Test.DynCamIB");
        using var mb = CreateUploadedStructuredBuffer(device.Device, materials, "Test.DynCamMB");
        var vbSrv = bindless.AllocateSrv(vb, StructuredSrvDesc((uint)vertices.Length, (uint)Unsafe.SizeOf<PbrVertex>()));
        var ibSrv = bindless.AllocateSrv(ib, StructuredSrvDesc((uint)indices.Length, sizeof(uint)));
        var mbSrv = bindless.AllocateSrv(mb, StructuredSrvDesc((uint)materials.Length, (uint)Unsafe.SizeOf<PbrMaterialGpu>()));

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrReadbackSize);
        using var hdrReadback = device.Device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(hdrReadbackSize),
            ResourceStates.CopyDest);

        // Flat constant (0.5, 0.5, 0.5, 1.0) HDR texture to test RCAS at Sharpness = 1.0.
        var flatUploadBytes = new byte[hdrReadbackSize];
        var half05 = (Half)0.5f;
        var half10 = (Half)1.0f;
        for (uint y = 0; y < h; y++)
        {
            var row = MemoryMarshal.Cast<byte, Half>(
                flatUploadBytes.AsSpan((int)(y * hdrFootprint.Footprint.RowPitch), (int)(w * 8u)));
            for (int x = 0; x < w; x++)
            {
                row[x * 4 + 0] = half05;
                row[x * 4 + 1] = half05;
                row[x * 4 + 2] = half05;
                row[x * 4 + 3] = half10;
            }
        }
        using var flatUpload = device.Device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(hdrReadbackSize),
            ResourceStates.GenericRead);
        var flatDst = flatUpload.Map<byte>(0, (int)hdrReadbackSize);
        flatUploadBytes.AsSpan().CopyTo(flatDst);
        flatUpload.Unmap(0, null);

        using var flatTexRes = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(PbrMeshPass.HdrFormat, w, h, 1, 1),
            ResourceStates.CopyDest);
        var flatTex = new D3D12TrackedResource(flatTexRes, ResourceStates.CopyDest, "Test.FlatHdr");
        var flatSrv = bindless.AllocateSrv(flatTexRes, new ShaderResourceViewDescription
        {
            Format = PbrMeshPass.HdrFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });

        try
        {
            var templates = new[]
            {
                new MeshDrawTemplateGpu
                {
                    VertexSrv = vbSrv.Index,
                    IndexSrv = ibSrv.Index,
                    MaterialSrv = mbSrv.Index,
                    FirstIndex = 0u,
                    IndexCount = (uint)indices.Length,
                    MaterialIndex = 0u,
                },
            };
            var instances = new[]
            {
                new IndirectInstanceGpu
                {
                    Model = Matrix4x4.Identity,
                    PrevModel = Matrix4x4.Identity,
                    NormalMatrix = Matrix4x4.Identity,
                    BoundsCenter = Vector3.Zero,
                    BoundsRadius = 2.0f,
                    MeshIndex = 0u,
                    MaterialIndex = 0u,
                },
            };

            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1.0f, 0.5f, 100.0f);
            var sunDir = Vector3.Normalize(new Vector3(0.2f, 0.85f, 0.5f));
            var prevViewProj = Matrix4x4.Identity;

            // Part A: 2 frames with a moving & rotating camera (non-zero velocity on geometry AND sky).
            for (uint frameIndex = 0; frameIndex < 2; frameIndex++)
            {
                var camPos = frameIndex == 0 ? new Vector3(0f, 0f, 6.0f) : new Vector3(0.8f, 0.25f, 5.7f);
                var camTarget = frameIndex == 0 ? Vector3.Zero : new Vector3(-0.35f, 0.15f, 0.0f);
                var view = Matrix4x4.CreateLookAt(camPos, camTarget, Vector3.UnitY);
                var viewProj = view * proj;
                if (frameIndex == 0)
                {
                    prevViewProj = viewProj;
                }
                Assert.True(Matrix4x4.Invert(viewProj, out var invViewProj));

                var slot = frameRing.BeginFrame();
                var camSrv = pbrPass.UpdateFrameCamera(
                    slot.Index, viewProj, prevViewProj, viewProj, camPos, Vector2.Zero, Vector2.Zero);

                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                    CommandListType.Direct, slot.DirectAllocator);
                indirectPass.RecordCull(cmd, slot.Index, camSrv, instances, templates);
                pbrPass.RecordIndirectDepthPrepass(cmd, slot.Index, indirectPass, 8, clearDepth: true, transitionForComputeRead: false);
                pbrPass.RecordIndirect(cmd, slot.Index, indirectPass, 8, new Color4(0f, 0f, 0f, 1f), usedDepthPrepass: true, clearTargets: true);
                atmospherePass.SetSunDirection(sunDir);
                atmospherePass.RecordComputeIfDirty(cmd, slot.Index);
                skyPass.Record(cmd, pbrPass, invViewProj, atmospherePass, sunDir, sunIntensity: 16f, skyExposure: 1.4f, sunColor: new Vector3(1f, 0.95f, 0.88f), frameSlotIndex: slot.Index);

                taaPass.Record(
                    cmd, camSrv, pbrPass.HdrColor, pbrPass.HdrColorSrv,
                    pbrPass.DepthTarget, pbrPass.DepthSrv,
                    pbrPass.VelocityTarget, pbrPass.VelocitySrv,
                    frameIndex: frameIndex, alpha: 0.15f, varianceGamma: 1.15f, rcasSharpness: 0.30f);

                if (frameIndex == 1)
                {
                    taaPass.OutputHdr.Transition(cmd, ResourceStates.CopySource);
                    cmd.CopyTextureRegion(
                        new TextureCopyLocation(hdrReadback, hdrFootprint),
                        0, 0, 0,
                        new TextureCopyLocation(taaPass.OutputHdr.Resource, 0),
                        null);
                }

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
                prevViewProj = viewProj;
            }
            device.WaitForIdle();

            var errorsA = device.DrainValidationErrors();
            Assert.True(errorsA.Count == 0, $"Expected 0 GBV errors in dynamic camera TAA test, got {errorsA.Count}:\n{string.Join("\n", errorsA)}");

            var spanA = hdrReadback.Map<byte>(0, (int)hdrReadbackSize);
            try
            {
                double lumaSum = 0.0;
                var nonFinite = 0;
                for (uint y = 0; y < h; y++)
                {
                    var row = MemoryMarshal.Cast<byte, Half>(
                        spanA.Slice((int)(y * hdrFootprint.Footprint.RowPitch), (int)(w * 8u)));
                    for (int x = 0; x < w; x++)
                    {
                        var r = (float)row[x * 4 + 0];
                        var g = (float)row[x * 4 + 1];
                        var b = (float)row[x * 4 + 2];
                        if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b))
                        {
                            nonFinite++;
                            continue;
                        }
                        lumaSum += 0.2126f * r + 0.7152f * g + 0.0722f * b;
                    }
                }
                Assert.Equal(0, nonFinite);
                var meanLuma = (float)(lumaSum / (w * h));
                Assert.True(meanLuma > 0.05f && meanLuma < 20.0f, $"Expected valid dynamic camera TAA brightness, got {meanLuma:F4}");
            }
            finally
            {
                hdrReadback.Unmap(0, null);
            }

            // Part B: RCAS at Sharpness = 1.0 on flat constant HDR (0.5, 0.5, 0.5) must stay within 1e-3.
            taaPass.ResetHistory();
            var slotB = frameRing.BeginFrame();
            var camSrvB = pbrPass.UpdateFrameCamera(
                slotB.Index, Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity, Vector3.Zero, Vector2.Zero, Vector2.Zero);

            using var cmdB = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct, slotB.DirectAllocator);
            cmdB.CopyTextureRegion(
                new TextureCopyLocation(flatTexRes, 0),
                0, 0, 0,
                new TextureCopyLocation(flatUpload, hdrFootprint),
                null);
            flatTex.Transition(cmdB, ResourceStates.NonPixelShaderResource);

            taaPass.Record(
                cmdB, camSrvB, flatTex, flatSrv,
                pbrPass.DepthTarget, pbrPass.DepthSrv,
                pbrPass.VelocityTarget, pbrPass.VelocitySrv,
                frameIndex: 0u, alpha: 1.0f, varianceGamma: 1.15f, rcasSharpness: 1.0f);

            taaPass.OutputHdr.Transition(cmdB, ResourceStates.CopySource);
            cmdB.CopyTextureRegion(
                new TextureCopyLocation(hdrReadback, hdrFootprint),
                0, 0, 0,
                new TextureCopyLocation(taaPass.OutputHdr.Resource, 0),
                null);
            cmdB.Close();
            device.DirectQueue.ExecuteCommandList(cmdB);
            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var errorsB = device.DrainValidationErrors();
            Assert.True(errorsB.Count == 0, $"Expected 0 GBV errors in RCAS max-sharpness test, got {errorsB.Count}:\n{string.Join("\n", errorsB)}");

            var spanB = hdrReadback.Map<byte>(0, (int)hdrReadbackSize);
            try
            {
                var maxErr = 0f;
                for (uint y = 0; y < h; y++)
                {
                    var row = MemoryMarshal.Cast<byte, Half>(
                        spanB.Slice((int)(y * hdrFootprint.Footprint.RowPitch), (int)(w * 8u)));
                    for (int x = 0; x < w; x++)
                    {
                        for (int c = 0; c < 3; c++)
                        {
                            var v = (float)row[x * 4 + c];
                            Assert.True(float.IsFinite(v), $"Non-finite RCAS output at ({x},{y},{c})");
                            var err = MathF.Abs(v - 0.5f);
                            if (err > maxErr) maxErr = err;
                        }
                    }
                }
                Assert.True(maxErr < 1e-3f, $"Expected RCAS at Sharpness=1.0 on flat (0.5,0.5,0.5) to stay within 1e-3, got maxErr={maxErr:F6}");
            }
            finally
            {
                hdrReadback.Unmap(0, null);
            }
        }
        finally
        {
            bindless.Free(flatSrv);
            flatTex.Dispose();
            bindless.Free(mbSrv);
            bindless.Free(ibSrv);
            bindless.Free(vbSrv);
        }
    }

    [Fact]
    public void Cut5Sponza_MultiFrameHaltonTaaAndRcas_ProducesSharpArtifactFreeFrame()
    {
        if (!File.Exists(SponzaGltfPath))
        {
            return;
        }

        var repoRoot = FindRepoRoot();
        var fontPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");
        var irrPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_irradiance.dds");
        var pmremPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_pmrem.dds");
        Assert.True(File.Exists(fontPath), $"Missing font asset: {fontPath}");
        Assert.True(File.Exists(irrPath), $"Missing irradiance DDS: {irrPath}");
        Assert.True(File.Exists(pmremPath), $"Missing PMREM DDS: {pmremPath}");

        var outputPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut5", "sponza_c5.png");

        using var device = FensalirDevice.CreateHeadless(
            Width,
            Height,
            enableDebugLayer: true,
            enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var asyncCompute = new AsyncComputeQueue(
            device.Device,
            device.ComputeQueue,
            device.DirectQueue,
            frameRing.CurrentSlot.ComputeAllocator);

        using var ibl = IblResources.LoadAndBake(device, bindless, irrPath, pmremPath);
        using var shadowPass = new ShadowPass(device, bindless, shadowMapSize: 2048, frameCount: frameRing.FrameCount);
        using var pbrPass = new PbrMeshPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);
        using var gtaoPass = new GtaoPass(device, bindless, Width, Height);
        using var contactShadowPass = new ContactShadowPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);
        using var lightClusterPass = new LightClusterPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);
        using var skyPass = new SkyPass(device, bindless);
        using var atmospherePass = new AtmospherePass(device, bindless, AtmospherePreset.ClearSion(Vector3.Normalize(new Vector3(0.18f, 0.96f, 0.16f))), frameCount: frameRing.FrameCount);
        using var taaPass = new TaaPass(device, bindless, Width, Height);
        using var postPass = new PostPass(device, bindless, Width, Height);
        using var thingPass = new ThingOverlayPass(
            device,
            bindless,
            Width,
            Height,
            clientName: "fensalir.cut5",
            fontPath: fontPath,
            frameCount: frameRing.FrameCount);

        using var sponza = GltfMeshLoader.LoadFromFile(device, bindless, SponzaGltfPath);
        Assert.True(sponza.SubMeshes.Count >= 50, $"Expected Sponza to contain >= 50 submeshes, got {sponza.SubMeshes.Count}");

        thingPass.SetThemeColors(
        [
            ("hud.panel", new ThingRgba(14, 18, 26, 210)),
            ("hud.border", new ThingRgba(218, 178, 112, 230)),
            ("hud.text", new ThingRgba(244, 240, 232, 255)),
        ]);

        var surfacePayload = ThingSurfaceBuilder.BuildHudSurface(
            providerId: "fensalir.cut5",
            label: "hud",
            version: 1,
            title: "Fensalir v2 Sponza",
            lines:
            [
                "FENSALIR v2 // SPONZA CUT 5",
                "MOTION VEC | HALTON TAA | RCAS | EXECUTEINDIRECT",
            ],
            cardWidth: 520.0,
            cardHeight: 84.0,
            margin: 18.0,
            padding: 14.0,
            gap: 5.0,
            borderWidth: 1.5,
            cornerRadius: 8.0,
            gradStart: new ThingRgba(12, 16, 24, 224),
            gradEnd: new ThingRgba(28, 34, 46, 206));
        thingPass.AdmitAndShowSurface(
            providerId: "fensalir.cut5",
            surfaceKey: "thing:surface:fensalir.cut5.hud",
            messagePackPayload: surfacePayload);

        var cameraPos = new Vector3(-7.2f, 2.2f, -0.4f);
        var target = new Vector3(7.0f, 3.6f, 0.2f);
        var up = Vector3.UnitY;
        var fovY = 55.0f * (MathF.PI / 180.0f);
        var aspect = (float)Width / Height;
        var nearPlane = 0.1f;
        var farPlane = 120.0f;
        var shadowFarPlane = 45.0f;

        var view = Matrix4x4.CreateLookAt(cameraPos, target, up);
        var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(fovY, aspect, nearPlane, farPlane);
        var viewProjUnjittered = view * projUnjittered;
        Assert.True(Matrix4x4.Invert(viewProjUnjittered, out var invViewProjUnjittered));

        var sunDir = Vector3.Normalize(new Vector3(0.18f, 0.96f, 0.16f));
        var sunColor = new Vector3(1.0f, 0.94f, 0.84f);
        var sunIntensity = 18.0f;
        var iblIntensity = 1.05f;
        var clearBlack = new Color4(0.0f, 0.0f, 0.0f, 1.0f);

        var punctualLights = new[]
        {
            PunctualLightGpu.CreatePoint(new Vector3(-5.0f, 1.9f, -4.6f), range: 11.0f, color: new Vector3(1.0f, 0.56f, 0.22f), intensity: 22.0f),
            PunctualLightGpu.CreatePoint(new Vector3( 0.5f, 1.9f, -4.6f), range: 11.0f, color: new Vector3(1.0f, 0.54f, 0.20f), intensity: 22.0f),
            PunctualLightGpu.CreatePoint(new Vector3( 6.0f, 1.9f, -4.6f), range: 11.0f, color: new Vector3(1.0f, 0.58f, 0.24f), intensity: 22.0f),
            PunctualLightGpu.CreatePoint(new Vector3(-5.0f, 1.9f,  4.6f), range: 11.0f, color: new Vector3(1.0f, 0.56f, 0.22f), intensity: 22.0f),
            PunctualLightGpu.CreatePoint(new Vector3( 0.5f, 1.9f,  4.6f), range: 11.0f, color: new Vector3(1.0f, 0.54f, 0.20f), intensity: 22.0f),
            PunctualLightGpu.CreatePoint(new Vector3( 6.0f, 1.9f,  4.6f), range: 11.0f, color: new Vector3(1.0f, 0.58f, 0.24f), intensity: 22.0f),
            PunctualLightGpu.CreateSpot(
                position: new Vector3(7.4f, 4.8f, 0.0f),
                direction: new Vector3(1.0f, -0.55f, 0.0f),
                range: 16.0f,
                color: new Vector3(1.0f, 0.72f, 0.42f),
                intensity: 55.0f,
                innerAngleDegrees: 18.0f,
                outerAngleDegrees: 34.0f),
        };

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, Width, Height, out var hdrReadbackSize);
        using var hdrFrame0Readback = device.Device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(hdrReadbackSize),
            ResourceStates.CopyDest);
        using var hdrFrame7Readback = device.Device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(hdrReadbackSize),
            ResourceStates.CopyDest);

        var drawItems = new[] { new PbrMeshPass.DrawItem(sponza, Matrix4x4.Identity) };
        var prevViewProjUnjittered = viewProjUnjittered;
        var prevJitterNdc = Vector2.Zero;
        ulong completedFrameId = 0;

        const uint totalFrames = 8;
        for (uint frameIndex = 0; frameIndex < totalFrames; frameIndex++)
        {
            var frameId = (ulong)(frameIndex + 1);
            var slot = frameRing.BeginFrame();
            var ringDone = frameRing.CompletedFrameId;
            if (ringDone > completedFrameId && ringDone < frameId)
            {
                completedFrameId = ringDone;
            }

            var jitterPx = TaaPass.GetJitterPixels((int)frameIndex);
            var jitterNdc = TaaPass.JitterPixelsToNdc(jitterPx, Width, Height);
            var projJittered = TaaPass.ApplyProjectionJitter(projUnjittered, jitterPx, Width, Height);
            var viewProjJittered = view * projJittered;
            Assert.True(Matrix4x4.Invert(projJittered, out var invProjJittered));

            using var cmdPre = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct,
                slot.DirectAllocator);
            cmdPre.Name = $"Fensalir.Cut5Prepass[{frameIndex}]";

            var shadowDataSrv = shadowPass.Record(
                cmdPre,
                slot.Index,
                cameraPos,
                target,
                up,
                fovY,
                aspect,
                nearPlane,
                shadowFarPlane,
                sunDir,
                sunColor,
                sunIntensity,
                iblIntensity,
                drawItems,
                lambda: 0.75f,
                normalOffset: 0.045f,
                depthBias: 0.0010f);

            pbrPass.RecordDepthPrepass(cmdPre, slot.Index, viewProjJittered, drawItems, transitionForComputeRead: true);

            cmdPre.Close();
            device.DirectQueue.ExecuteCommandList(cmdPre);
            var directPrepassToken = asyncCompute.SignalFromDirectQueue();

            var computeToken = asyncCompute.SubmitAfterDirect(slot, bindless, directPrepassToken, computeCmd =>
            {
                gtaoPass.RecordCompute(
                    computeCmd,
                    pbrPass.DepthSrv,
                    invProjJittered,
                    radius: 1.35f,
                    intensity: 1.0f,
                    power: 1.55f,
                    falloffRange: 2.8f,
                    depthSigma: 0.006f);

                contactShadowPass.RecordCompute(
                    computeCmd,
                    slot.Index,
                    pbrPass.DepthSrv,
                    view,
                    projJittered,
                    invProjJittered,
                    sunDir,
                    rayLength: 1.15f,
                    thickness: 0.16f,
                    bias: 0.015f,
                    strength: 0.85f);

                lightClusterPass.RecordCompute(
                    computeCmd,
                    slot.Index,
                    pbrPass.DepthSrv,
                    view,
                    invProjJittered,
                    punctualLights);
            });

            asyncCompute.WaitOnDirectQueue(computeToken);

            using var cmdMain = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct,
                slot.DirectAllocator);
            cmdMain.Name = $"Fensalir.Cut5Main[{frameIndex}]";

            gtaoPass.AoFinal.Transition(cmdMain, ResourceStates.PixelShaderResource);
            contactShadowPass.MaskTarget.Transition(cmdMain, ResourceStates.PixelShaderResource);
            lightClusterPass.TileHeaderBuffer.Transition(cmdMain, ResourceStates.PixelShaderResource);
            lightClusterPass.TileIndicesBuffer.Transition(cmdMain, ResourceStates.PixelShaderResource);

            pbrPass.Record(
                cmdMain,
                slot.Index,
                viewProjUnjittered,
                cameraPos,
                drawItems,
                clearBlack,
                ibl,
                shadowDataSrv,
                usedDepthPrepass: true,
                aoSrv: gtaoPass.AoSrv,
                contactShadowSrv: contactShadowPass.ContactShadowSrv,
                lightBufferSrv: lightClusterPass.GetLightBufferSrv(slot.Index),
                tileLightHeaderSrv: lightClusterPass.TileHeaderSrv,
                tileLightIndicesSrv: lightClusterPass.TileIndicesSrv,
                tileCountX: lightClusterPass.TileCountX,
                lightCount: (uint)punctualLights.Length,
                prevViewProj: prevViewProjUnjittered,
                viewProjJittered: viewProjJittered,
                jitterNdc: jitterNdc,
                prevJitterNdc: prevJitterNdc);

            atmospherePass.SetSunDirection(sunDir);
            atmospherePass.RecordComputeIfDirty(cmdMain, slot.Index);
            skyPass.Record(cmdMain, pbrPass, invViewProjUnjittered, atmospherePass, sunDir, sunIntensity: 18.0f, skyExposure: 1.55f, sunColor: sunColor, frameSlotIndex: slot.Index);

            // Cut 5: Halton-jittered TAA + RCAS sharpening
            taaPass.Record(
                cmdMain,
                pbrPass.GetFrameCameraSrv(slot.Index),
                pbrPass.HdrColor,
                pbrPass.HdrColorSrv,
                pbrPass.DepthTarget,
                pbrPass.DepthSrv,
                pbrPass.VelocityTarget,
                pbrPass.VelocitySrv,
                frameIndex: frameIndex,
                alpha: 0.10f,
                varianceGamma: 1.15f,
                rcasSharpness: 0.30f);

            if (frameIndex == 0)
            {
                taaPass.OutputHdr.Transition(cmdMain, ResourceStates.CopySource);
                cmdMain.CopyTextureRegion(
                    new TextureCopyLocation(hdrFrame0Readback, hdrFootprint),
                    0, 0, 0,
                    new TextureCopyLocation(taaPass.OutputHdr.Resource, 0),
                    null);
            }
            else if (frameIndex == totalFrames - 1)
            {
                taaPass.OutputHdr.Transition(cmdMain, ResourceStates.CopySource);
                cmdMain.CopyTextureRegion(
                    new TextureCopyLocation(hdrFrame7Readback, hdrFootprint),
                    0, 0, 0,
                    new TextureCopyLocation(taaPass.OutputHdr.Resource, 0),
                    null);
            }

            // Return cross-queue compute resources to Common so next frame starts cleanly.
            gtaoPass.AoFinal.Transition(cmdMain, ResourceStates.Common);
            contactShadowPass.MaskTarget.Transition(cmdMain, ResourceStates.Common);
            lightClusterPass.TileHeaderBuffer.Transition(cmdMain, ResourceStates.Common);
            lightClusterPass.TileIndicesBuffer.Transition(cmdMain, ResourceStates.Common);

            // PostPass consumes TAA+RCAS OutputHdr / OutputSrv.
            var rtv = device.GetCurrentRtv();
            postPass.Record(cmdMain, taaPass.OutputHdr, taaPass.OutputSrv, rtv, exposure: 1.35f, bloomIntensity: 0.24f);

            thingPass.StepCompileAndRecord(
                cmdMain,
                slot.Index,
                nowMs: (long)(frameId * 16),
                frameId: frameId,
                completedFrameId: completedFrameId,
                dstRtv: rtv,
                scale: 1.0f);

            if (frameIndex == totalFrames - 1)
            {
                device.RecordCopyHeadlessToReadback(cmdMain);
            }

            cmdMain.Close();
            device.DirectQueue.ExecuteCommandList(cmdMain);
            frameRing.EndFrame(device.DirectQueue);

            prevViewProjUnjittered = viewProjUnjittered;
            prevJitterNdc = jitterNdc;
        }

        device.WaitForIdle();

        var validationErrors = device.DrainValidationErrors();
        Assert.True(
            validationErrors.Count == 0,
            $"Expected 0 D3D12 validation errors (GBV enabled), got {validationErrors.Count}:\n{string.Join("\n", validationErrors)}");

        var bgra = device.ReadHeadlessBgraPixels();
        PngImageWriter.WriteBgra(outputPath, (int)Width, (int)Height, bgra);
        Assert.True(File.Exists(outputPath), $"Sponza Cut 5 output PNG was not written: {outputPath}");

        // Verify frame 8 HDR buffer has zero NaN/Inf, valid non-black luminance, and measurable temporal convergence vs frame 0.
        var (meanLuma0, meanLuma7, nonFiniteCount7, meanAbsDiff) = CompareHdrFrames(hdrFrame0Readback, hdrFrame7Readback, hdrFootprint);
        Assert.Equal(0, nonFiniteCount7);
        Assert.True(meanLuma7 > 0.05f, $"Expected non-black frame 8 HDR mean luminance (>0.05), got {meanLuma7:F4}");
        Assert.True(meanLuma0 > 0.05f, $"Expected non-black frame 0 HDR mean luminance (>0.05), got {meanLuma0:F4}");
        Assert.True(meanAbsDiff > 1e-4f, $"Expected measurable TAA temporal convergence difference between frame 0 and frame 7, got {meanAbsDiff:F6}");
    }

    private static (float MeanLuma0, float MeanLuma7, int NonFinite7, float MeanAbsDiff) CompareHdrFrames(
        ID3D12Resource rb0,
        ID3D12Resource rb7,
        PlacedSubresourceFootPrint fp)
    {
        var byteCount = (int)(fp.Offset + fp.Footprint.RowPitch * fp.Footprint.Height);
        var s0 = rb0.Map<byte>(0, byteCount);
        var s7 = rb7.Map<byte>(0, byteCount);
        try
        {
            double lumaSum0 = 0.0;
            double lumaSum7 = 0.0;
            double diffSum = 0.0;
            var nonFinite7 = 0;
            long pixels = 0;

            for (uint y = 0; y < fp.Footprint.Height; y++)
            {
                var off = (int)(fp.Offset + y * fp.Footprint.RowPitch);
                var r0 = MemoryMarshal.Cast<byte, Half>(s0.Slice(off, (int)fp.Footprint.Width * 8));
                var r7 = MemoryMarshal.Cast<byte, Half>(s7.Slice(off, (int)fp.Footprint.Width * 8));

                for (int x = 0; x < fp.Footprint.Width; x++)
                {
                    var b = x * 4;
                    var rA = (float)r0[b];
                    var gA = (float)r0[b + 1];
                    var bA = (float)r0[b + 2];

                    var rB = (float)r7[b];
                    var gB = (float)r7[b + 1];
                    var bB = (float)r7[b + 2];

                    if (!float.IsFinite(rB) || !float.IsFinite(gB) || !float.IsFinite(bB))
                    {
                        nonFinite7++;
                        continue;
                    }

                    var lA = 0.2126f * rA + 0.7152f * gA + 0.0722f * bA;
                    var lB = 0.2126f * rB + 0.7152f * gB + 0.0722f * bB;
                    lumaSum0 += lA;
                    lumaSum7 += lB;
                    diffSum += MathF.Abs(lB - lA);
                    pixels++;
                }
            }

            return pixels > 0
                ? ((float)(lumaSum0 / pixels), (float)(lumaSum7 / pixels), nonFinite7, (float)(diffSum / pixels))
                : (0f, 0f, nonFinite7, 0f);
        }
        finally
        {
            rb7.Unmap(0, null);
            rb0.Unmap(0, null);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void Taa_SkyPixelWithBehindCameraPrevClipW_RejectsHistoryCleanly()
    {
        const uint w = 64;
        const uint h = 64;

        using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);
        using var taaPass = new TaaPass(device, bindless, w, h);

        var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
        using var upload0 = CreateSolidHdrUpload(device.Device, hdrFootprint, hdrSize, w, h, 0.2f, 0.8f, 0.3f);
        using var upload1 = CreateSolidHdrUpload(device.Device, hdrFootprint, hdrSize, w, h, 0.9f, 0.1f, 0.1f);
        using var readback = device.Device.CreateCommittedResource(
            HeapType.Readback,
            ResourceDescription.Buffer(hdrSize),
            ResourceStates.CopyDest);

        using var texRes = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(PbrMeshPass.HdrFormat, w, h, 1, 1),
            ResourceStates.CopyDest);
        using var tex = new D3D12TrackedResource(texRes, ResourceStates.CopyDest, "Test.TaaSkyRejectHdr");
        var texSrv = bindless.AllocateSrv(texRes, new ShaderResourceViewDescription
        {
            Format = PbrMeshPass.HdrFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });

        try
        {
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(60f * (MathF.PI / 180f), 1.0f, 0.1f, 100.0f);
            var view0 = Matrix4x4.CreateLookAt(Vector3.Zero, new Vector3(0f, 0f, -1f), Vector3.UnitY);
            var viewProj0 = view0 * proj;
            var view1 = Matrix4x4.CreateLookAt(Vector3.Zero, new Vector3(0f, 0f, 1f), Vector3.UnitY);
            var viewProj1 = view1 * proj;

            // Frame 0: populate history looking towards -Z with green sky (0.2, 0.8, 0.3).
            {
                var slot = frameRing.BeginFrame();
                var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj0, viewProj0, viewProj0, Vector3.Zero, Vector2.Zero, Vector2.Zero);
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

                cmd.CopyTextureRegion(new TextureCopyLocation(texRes, 0), 0, 0, 0, new TextureCopyLocation(upload0, hdrFootprint), null);
                tex.Transition(cmd, ResourceStates.NonPixelShaderResource);
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
                cmd.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0.0f, 0);
                pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
                pbrPass.VelocityTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);

                taaPass.Record(
                    cmd, camSrv, tex, texSrv,
                    pbrPass.DepthTarget, pbrPass.DepthSrv,
                    pbrPass.VelocityTarget, pbrPass.VelocitySrv,
                    frameIndex: 0u, alpha: 0.10f, varianceGamma: 1.15f, rcasSharpness: 0.0f);

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
            }

            // Frame 1: rotate camera 180 deg to +Z so prevClip.w <= 0; red sky (0.9, 0.1, 0.1) must not blend green history.
            {
                var slot = frameRing.BeginFrame();
                var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProj1, viewProj0, viewProj1, Vector3.Zero, Vector2.Zero, Vector2.Zero);
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

                tex.Transition(cmd, ResourceStates.CopyDest);
                cmd.CopyTextureRegion(new TextureCopyLocation(texRes, 0), 0, 0, 0, new TextureCopyLocation(upload1, hdrFootprint), null);
                tex.Transition(cmd, ResourceStates.NonPixelShaderResource);

                taaPass.Record(
                    cmd, camSrv, tex, texSrv,
                    pbrPass.DepthTarget, pbrPass.DepthSrv,
                    pbrPass.VelocityTarget, pbrPass.VelocitySrv,
                    frameIndex: 1u, alpha: 0.10f, varianceGamma: 1.15f, rcasSharpness: 0.0f);

                taaPass.ResolvedHdr.Transition(cmd, ResourceStates.CopySource);
                cmd.CopyTextureRegion(new TextureCopyLocation(readback, hdrFootprint), 0, 0, 0, new TextureCopyLocation(taaPass.ResolvedHdr.Resource, 0), null);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
            }

            device.WaitForIdle();

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 GBV errors in TAA sky rejection test, got {errors.Count}:\n{string.Join("\n", errors)}");

            var span = readback.Map<byte>(0, (int)hdrSize);
            try
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice((int)((h / 2) * hdrFootprint.Footprint.RowPitch), (int)(w * 8u)));
                var cx = (int)(w / 2);
                var r = (float)row[cx * 4 + 0];
                var g = (float)row[cx * 4 + 1];
                var b = (float)row[cx * 4 + 2];

                Assert.InRange(r, 0.88f, 0.92f);
                Assert.InRange(g, 0.08f, 0.12f);
                Assert.InRange(b, 0.08f, 0.12f);
            }
            finally
            {
                readback.Unmap(0, null);
            }
        }
        finally
        {
            bindless.Free(texSrv);
        }
    }

    private static ID3D12Resource CreateSolidHdrUpload(
        ID3D12Device device,
        PlacedSubresourceFootPrint footprint,
        ulong totalBytes,
        uint width,
        uint height,
        float r,
        float g,
        float b)
    {
        var upload = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(totalBytes),
            ResourceStates.GenericRead);
        var span = upload.Map<byte>(0, (int)totalBytes);
        try
        {
            var hr = (Half)r;
            var hg = (Half)g;
            var hb = (Half)b;
            var ha = (Half)1.0f;
            for (uint y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(span.Slice((int)(y * footprint.Footprint.RowPitch), (int)(width * 8u)));
                for (int x = 0; x < width; x++)
                {
                    row[x * 4 + 0] = hr;
                    row[x * 4 + 1] = hg;
                    row[x * 4 + 2] = hb;
                    row[x * 4 + 3] = ha;
                }
            }
        }
        finally
        {
            upload.Unmap(0, null);
        }
        return upload;
    }

    private static ID3D12Resource CreateUploadedStructuredBuffer<T>(ID3D12Device device, T[] data, string name)
        where T : unmanaged
    {
        var byteSize = (ulong)(data.Length * Unsafe.SizeOf<T>());
        var res = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(byteSize),
            ResourceStates.GenericRead);
        res.Name = name;
        var ptr = res.Map<byte>(0, (int)byteSize);
        try
        {
            MemoryMarshal.AsBytes(data.AsSpan()).CopyTo(ptr);
        }
        finally
        {
            res.Unmap(0, null);
        }
        return res;
    }

    private static ShaderResourceViewDescription StructuredSrvDesc(uint numElements, uint stride) => new()
    {
        Format = Format.Unknown,
        ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
        Shader4ComponentMapping = ShaderComponentMapping.Default,
        Buffer = new BufferShaderResourceView
        {
            FirstElement = 0,
            NumElements = numElements,
            StructureByteStride = stride,
        },
    };

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bytesPerPixel = format switch
        {
            Format.R16G16_Float => 4u,
            Format.R32_Float => 4u,
            Format.R16G16B16A16_Float => 8u,
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
        };
        var rowPitch = ((width * bytesPerPixel) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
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

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Fensalir.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Fensalir.sln above test output directory.");
    }
}
