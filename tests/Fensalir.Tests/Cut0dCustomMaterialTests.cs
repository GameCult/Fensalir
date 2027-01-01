using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
[Trait("Category", "Gpu")]
public sealed class Cut0dCustomMaterialTests
{
    private const uint Width = 256;
    private const uint Height = 128;

    [Fact]
    public void Cut0d_CustomShaders_DepthPrepass_ShadowPass_MrtReadback_AndUnregisterGeneration_ZeroGbvErrors()
    {
        var quadPath = WriteUnitQuadGltf();
        try
        {
            using var device = FensalirDevice.CreateHeadless(
                Width,
                Height,
                enableDebugLayer: true,
                enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var shadowPass = new ShadowPass(device, bindless, shadowMapSize: 256, frameCount: frameRing.FrameCount);
            using var pbrPass = new PbrMeshPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);
            using var quadMesh = GltfMeshLoader.LoadFromFile(device, bindless, quadPath);

            // Upload CustomDataSrv buffer: index 0 unused, index 1 holds custom mech tint.
            var customData = new[]
            {
                Vector4.Zero,
                new Vector4(0.25f, 0.80f, 0.40f, 1.0f),
            };
            var customStride = (uint)Marshal.SizeOf<Vector4>();
            using var customDataBuf = device.Device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer((ulong)(customStride * customData.Length)),
                ResourceStates.GenericRead);
            customDataBuf.Name = "Cut0d.CustomDataBuf";
            var mappedData = customDataBuf.Map<byte>(0, customData.Length * (int)customStride);
            try
            {
                MemoryMarshal.AsBytes(customData.AsSpan()).CopyTo(mappedData);
            }
            finally
            {
                customDataBuf.Unmap(0, null);
            }

            var customDataSrv = bindless.AllocateSrv(customDataBuf, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = (uint)customData.Length,
                    StructureByteStride = customStride,
                },
            });

            try
            {
                const string mechPaintPs = """
                    #define FENSALIR_CUSTOM_ROOT_CONSTANTS
                    #include "PbrCommon.hlsl"

                    struct MechRootConstants
                    {
                        PbrRootConstants Base;
                        uint4 CustomInline[4];
                    };

                    ConstantBuffer<MechRootConstants> gCustomRoot : register(b0);

                    PbrPsOut main(PbrVsOut input, bool isFrontFace : SV_IsFrontFace)
                    {
                        if (Fensalir_ShouldClipVerseAndPortal(gCustomRoot.Base, input.Position, input.WorldPos))
                        {
                            discard;
                        }

                        StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gCustomRoot.Base.FrameCameraSrv];
                        PbrFrameCameraGpu cam = camBuf[0];

                        StructuredBuffer<PbrMaterial> materials = ResourceDescriptorHeap[input.MaterialSrv];
                        PbrMaterial mat = materials[input.MaterialIndex];

                        StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gCustomRoot.Base.FrameLightingSrv];
                        FrameLightingDataGpu fl = flBuf[0];

                        float4 baseColor;
                        float metallic;
                        float roughness;
                        float3 geomN;
                        float3 n;
                        float3 emissive;
                        Fensalir_SampleStandardMaterial(
                            mat,
                            input.Uv,
                            input.WorldPos,
                            input.WorldNormal,
                            isFrontFace,
                            gCustomRoot.Base.SamplerIdx,
                            baseColor,
                            metallic,
                            roughness,
                            geomN,
                            n,
                            emissive);

                        float4 inlineTint = asfloat(gCustomRoot.CustomInline[0]);
                        baseColor.rgb *= inlineTint.rgb;
                        if (gCustomRoot.Base.CustomDataSrv != INVALID_BINDLESS)
                        {
                            StructuredBuffer<float4> buf = ResourceDescriptorHeap[gCustomRoot.Base.CustomDataSrv];
                            baseColor.rgb *= buf[gCustomRoot.Base.CustomDataIndex].rgb;
                        }

                        float3 color = Fensalir_EvaluatePbrLighting(
                            gCustomRoot.Base,
                            cam,
                            fl,
                            input.Position,
                            input.WorldPos,
                            geomN,
                            n,
                            input.ViewDepth,
                            baseColor.rgb,
                            metallic,
                            roughness,
                            emissive);

                        PbrPsOut o;
                        o.Color = float4(color, 1.0f);
                        o.Velocity = Fensalir_ComputeVelocityUv(input.CurrClip, input.PrevClip);
                        o.NormalRoughness = float4(normalize(n), roughness);
                        o.AlbedoMetallic = float4(saturate(baseColor.rgb), metallic);
                        return o;
                    }
                    """;

                const string sionBuildingVs = """
                    #include "PbrCommon.hlsl"

                    PbrVsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
                    {
                        StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
                        PbrFrameCameraGpu cam = camBuf[0];

                        StructuredBuffer<PbrInstance> instances = ResourceDescriptorHeap[gRoot.InstanceSrv];
                        PbrInstance inst = instances[gRoot.BaseInstance + instanceId];

                        StructuredBuffer<uint> indices = ResourceDescriptorHeap[gRoot.IndexSrv];
                        StructuredBuffer<PbrVertex> vertices = ResourceDescriptorHeap[gRoot.VertexSrv];

                        uint idx = indices[gRoot.FirstIndex + vertexId];
                        PbrVertex v = vertices[idx];

                        float3 worldNormal = normalize(mul(float4(v.Normal, 0.0f), inst.NormalMatrix).xyz);
                        float4 worldPos = mul(float4(v.Position, 1.0f), inst.World);
                        float4 prevWorldPos = mul(float4(v.Position, 1.0f), inst.PrevWorld);

                        // Displace along worldNormal (from inst.NormalMatrix) and toward cam.CameraPos
                        // so RecordDepthPrepass -> Record(usedDepthPrepass: true) requires matching
                        // NormalMatrix and PrepassCameraSlice.CameraPos under rotation + non-uniform scale.
                        float3 toCam = normalize(cam.CameraPos - worldPos.xyz);
                        float3 disp = worldNormal * 0.03f + toCam * 0.02f;
                        worldPos.xyz += disp;
                        prevWorldPos.xyz += disp;

                        PbrVsOut o;
                        o.Position = mul(worldPos, cam.ViewProjJittered);
                        o.WorldPos = worldPos.xyz;
                        o.WorldNormal = worldNormal;
                        o.Uv = v.Uv;
                        o.ViewDepth = mul(worldPos, cam.ViewProjUnjittered).w;
                        o.MaterialIndex = inst.MaterialIndex;
                        o.MaterialSrv = gRoot.MaterialSrv;
                        o.CurrClip = mul(worldPos, cam.ViewProjUnjittered);
                        o.PrevClip = mul(prevWorldPos, cam.PrevViewProjUnjittered);
                        return o;
                    }
                    """;

                const string sionBuildingPs = """
                    #include "PbrCommon.hlsl"

                    PbrPsOut main(PbrVsOut input, bool isFrontFace : SV_IsFrontFace)
                    {
                        StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
                        PbrFrameCameraGpu cam = camBuf[0];

                        StructuredBuffer<PbrMaterial> materials = ResourceDescriptorHeap[input.MaterialSrv];
                        PbrMaterial mat = materials[input.MaterialIndex];

                        StructuredBuffer<FrameLightingDataGpu> flBuf = ResourceDescriptorHeap[gRoot.FrameLightingSrv];
                        FrameLightingDataGpu fl = flBuf[0];

                        float4 baseColor;
                        float metallic;
                        float roughness;
                        float3 geomN;
                        float3 n;
                        float3 emissive;
                        Fensalir_SampleStandardMaterial(
                            mat,
                            input.Uv,
                            input.WorldPos,
                            input.WorldNormal,
                            isFrontFace,
                            gRoot.SamplerIdx,
                            baseColor,
                            metallic,
                            roughness,
                            geomN,
                            n,
                            emissive);

                        float3 color = Fensalir_EvaluatePbrLighting(
                            gRoot,
                            cam,
                            fl,
                            input.Position,
                            input.WorldPos,
                            geomN,
                            n,
                            input.ViewDepth,
                            baseColor.rgb,
                            metallic,
                            roughness,
                            emissive);

                        PbrPsOut o;
                        o.Color = float4(color, 1.0f);
                        o.Velocity = Fensalir_ComputeVelocityUv(input.CurrClip, input.PrevClip);
                        o.NormalRoughness = float4(normalize(n), roughness);
                        o.AlbedoMetallic = float4(saturate(baseColor.rgb), metallic);
                        return o;
                    }
                    """;

                const string sionShadowVs = """
                    #include "ShadowCommon.hlsl"

                    struct CustomShadowVsOut
                    {
                        float4 Position : SV_Position;
                    };

                    CustomShadowVsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
                    {
                        StructuredBuffer<PbrInstance> instances = ResourceDescriptorHeap[gShadowRoot.InstanceSrv];
                        PbrInstance inst = instances[gShadowRoot.BaseInstance + instanceId];
                        StructuredBuffer<uint> indices = ResourceDescriptorHeap[gShadowRoot.IndexSrv];
                        StructuredBuffer<PbrVertex> vertices = ResourceDescriptorHeap[gShadowRoot.VertexSrv];
                        PbrVertex v = vertices[indices[gShadowRoot.FirstIndex + vertexId]];

                        float3 worldNormal = normalize(mul(float4(v.Normal, 0.0f), inst.NormalMatrix).xyz);
                        float4 worldPos = mul(float4(v.Position, 1.0f), inst.World);
                        worldPos.xyz += worldNormal * 0.03f;
                        if (gShadowRoot.CustomDataSrv != INVALID_BINDLESS)
                        {
                            StructuredBuffer<float4> buf = ResourceDescriptorHeap[gShadowRoot.CustomDataSrv];
                            worldPos.y += buf[gShadowRoot.CustomDataIndex].w * 0.01f;
                        }

                        CustomShadowVsOut o;
                        o.Position = mul(worldPos, gShadowRoot.LightViewProj);
                        return o;
                    }
                    """;

                var mechHandle = pbrPass.RegisterCustomShader(new CustomShaderDesc(
                    Name: "mech_paint",
                    PixelShader: ShaderStageSource.FromSource(mechPaintPs, "mech_paint.ps.hlsl"),
                    DepthMode: CustomShaderDepthMode.StandardOpaque,
                    ShadowMode: CustomShaderShadowMode.StandardOpaque));

                var sionHandle = pbrPass.RegisterCustomShader(new CustomShaderDesc(
                    Name: "sion_building",
                    PixelShader: ShaderStageSource.FromSource(sionBuildingPs, "sion_building.ps.hlsl"),
                    VertexShader: ShaderStageSource.FromSource(sionBuildingVs, "sion_building.vs.hlsl"),
                    DepthMode: CustomShaderDepthMode.Custom,
                    ShadowMode: CustomShaderShadowMode.Custom,
                    ShadowVertexShader: ShaderStageSource.FromSource(sionShadowVs, "sion_shadow.vs.hlsl")));

                Assert.True(mechHandle.IsValid);
                Assert.True(sionHandle.IsValid);

                var camPos = new Vector3(0f, 0f, 4.0f);
                var target = Vector3.Zero;
                var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
                var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(
                    MathF.PI / 3.0f,
                    (float)Width / Height,
                    0.1f,
                    50.0f);
                var viewProj = view * proj;

                var mechInline = CustomRootConstants64.FromVector4s(new Vector4(1.0f, 0.50f, 0.25f, 1.0f));
                var sionRotScale =
                    Matrix4x4.CreateScale(1.4f, 0.7f, 0.8f) *
                    Matrix4x4.CreateRotationX(-0.35f) *
                    Matrix4x4.CreateRotationZ(0.25f);
                var drawItems = new[]
                {
                    new PbrMeshPass.DrawItem(
                        quadMesh,
                        WorldTransform: Matrix4x4.CreateTranslation(-1.2f, 0f, 0f),
                        PrevWorldTransform: Matrix4x4.CreateTranslation(-1.45f, 0f, 0f),
                        CustomMaterial: mechHandle,
                        CustomDataSrv: customDataSrv,
                        CustomDataIndex: 1u,
                        CustomInline: mechInline),
                    new PbrMeshPass.DrawItem(
                        quadMesh,
                        WorldTransform: sionRotScale * Matrix4x4.CreateTranslation(1.2f, 0f, 0f),
                        PrevWorldTransform: sionRotScale * Matrix4x4.CreateTranslation(0.95f, 0f, 0f),
                        CustomMaterial: sionHandle,
                        CustomDataSrv: customDataSrv,
                        CustomDataIndex: 1u),
                };

                var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, 8u, Width, Height, out var hdrBytes);
                var velFp = GetPlacedFootprint(PbrMeshPass.VelocityFormat, 4u, Width, Height, out var velBytes);
                var normFp = GetPlacedFootprint(PbrMeshPass.NormalRoughnessFormat, 8u, Width, Height, out var normBytes);
                var albFp = GetPlacedFootprint(PbrMeshPass.AlbedoMetallicFormat, 4u, Width, Height, out var albBytes);
                var depthFp = GetPlacedFootprint(Format.R32_Float, 4u, Width, Height, out var depthBytes);
                var shadowFp = GetPlacedFootprint(Format.R32_Float, 4u, shadowPass.ShadowMapSize, shadowPass.ShadowMapSize, out var shadowBytes);

                using var rbHdr = CreateReadback(device.Device, hdrBytes);
                using var rbVel = CreateReadback(device.Device, velBytes);
                using var rbNorm = CreateReadback(device.Device, normBytes);
                using var rbAlb = CreateReadback(device.Device, albBytes);
                using var rbDepth = CreateReadback(device.Device, depthBytes);
                using var rbShadow = CreateReadback(device.Device, shadowBytes);
                using var rbShadowNone = CreateReadback(device.Device, shadowBytes);
                using var rbShadowCustomOnly = CreateReadback(device.Device, shadowBytes);

                var sunDir = Vector3.Normalize(new Vector3(0.0f, 0.25f, 1.0f));
                var slot = frameRing.BeginFrame();
                using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
                {
                    var shadowSrv = shadowPass.Record(
                        cmd,
                        slot.Index,
                        camPos,
                        target,
                        Vector3.UnitY,
                        MathF.PI / 3.0f,
                        (float)Width / Height,
                        0.1f,
                        100.0f,
                        sunDir,
                        Vector3.One,
                        sunIntensity: 3.0f,
                        iblIntensity: 1.0f,
                        drawItems: drawItems,
                        customMaterials: pbrPass);

                    // Intentionally invoke RecordDepthPrepass BEFORE Record/UpdateFrameCamera to exercise PrepassCameraSlice (slot 31).
                    pbrPass.RecordDepthPrepass(
                        cmd,
                        slot.Index,
                        viewProj,
                        drawItems,
                        transitionForComputeRead: false,
                        cameraPos: camPos);

                    pbrPass.Record(
                        cmd,
                        slot.Index,
                        viewProj,
                        camPos,
                        drawItems,
                        new Color4(0f, 0f, 0f, 1f),
                        shadowDataSrv: shadowSrv,
                        usedDepthPrepass: true);

                    CopyTarget(cmd, pbrPass.HdrColor, rbHdr, hdrFp);
                    CopyTarget(cmd, pbrPass.VelocityTarget, rbVel, velFp);
                    CopyTarget(cmd, pbrPass.NormalRoughnessTarget, rbNorm, normFp);
                    CopyTarget(cmd, pbrPass.AlbedoMetallicTarget, rbAlb, albFp);
                    CopyTarget(cmd, pbrPass.DepthTarget, rbDepth, depthFp);
                    CopyTarget(cmd, shadowPass.ShadowMapArray, rbShadow, shadowFp);

                    cmd.Close();
                    device.DirectQueue.ExecuteCommandList(cmd);
                    frameRing.EndFrame(device.DirectQueue);
                    device.WaitForIdle();
                }

                // Left quad center: around px (94, 64). Right quad center: around px (161, 64).
                var mechHdr = SampleRgba16f(rbHdr, hdrFp, 94, 64);
                var sionHdr = SampleRgba16f(rbHdr, hdrFp, 161, 64);
                var mechVel = SampleRg16f(rbVel, velFp, 94, 64);
                var sionVel = SampleRg16f(rbVel, velFp, 161, 64);
                var mechNorm = SampleRgba16f(rbNorm, normFp, 94, 64);
                var sionNorm = SampleRgba16f(rbNorm, normFp, 161, 64);
                var mechAlb = SampleRgba8Unorm(rbAlb, albFp, 94, 64);
                var sionAlb = SampleRgba8Unorm(rbAlb, albFp, 161, 64);
                var mechDepth = SampleR32f(rbDepth, depthFp, 94, 64);
                var sionDepth = SampleR32f(rbDepth, depthFp, 161, 64);
                var shadowMinDepth = MinR32f(rbShadow, shadowFp);

                Assert.True(mechDepth > 0.0f, $"Expected Reverse-Z depth > 0 on mech_paint, got {mechDepth}");
                Assert.True(sionDepth > 0.0f, $"Expected Reverse-Z depth > 0 on sion_building, got {sionDepth}");
                Assert.True(shadowMinDepth < 1.0f, $"Expected shadow map cascade 0 depth < 1.0, got {shadowMinDepth}");

                Assert.True(mechHdr.X + mechHdr.Y + mechHdr.Z > 0.01f, $"Expected lit HDR color on mech_paint, got {mechHdr}");
                Assert.True(sionHdr.X + sionHdr.Y + sionHdr.Z > 0.01f, $"Expected lit HDR color on sion_building, got {sionHdr}");

                Assert.True(MathF.Abs(mechVel.X) > 0.01f, $"Expected non-zero X velocity on moving mech_paint, got {mechVel}");
                Assert.True(MathF.Abs(sionVel.X) > 0.01f, $"Expected non-zero X velocity on moving sion_building, got {sionVel}");

                var mechNormLen = new Vector3(mechNorm.X, mechNorm.Y, mechNorm.Z).Length();
                var sionNormLen = new Vector3(sionNorm.X, sionNorm.Y, sionNorm.Z).Length();
                Assert.InRange(mechNormLen, 0.95f, 1.05f);
                Assert.InRange(sionNormLen, 0.95f, 1.05f);
                Assert.True(mechNorm.W > 0.04f, $"Expected positive roughness on mech_paint, got {mechNorm.W}");
                Assert.True(sionNorm.W > 0.04f, $"Expected positive roughness on sion_building, got {sionNorm.W}");

                // mech_paint baseColor = 0.8 * inline(1.0, 0.50, 0.25) * data(0.25, 0.80, 0.40) = (0.20, 0.32, 0.08).
                Assert.InRange(mechAlb.X, 0.16f, 0.24f);
                Assert.InRange(mechAlb.Y, 0.28f, 0.36f);
                Assert.InRange(mechAlb.Z, 0.05f, 0.12f);
                // sion_building uses standard material baseColor (0.8, 0.8, 0.8).
                Assert.InRange(sionAlb.X, 0.74f, 0.86f);
                Assert.InRange(sionAlb.Y, 0.74f, 0.86f);
                Assert.InRange(sionAlb.Z, 0.74f, 0.86f);

                // Unregister mechHandle and verify stale handle fails loudly and slot reuse bumps generation.
                Assert.True(pbrPass.UnregisterCustomShader(mechHandle));
                Assert.False(pbrPass.UnregisterCustomShader(mechHandle));

                var staleItems = new[] { new PbrMeshPass.DrawItem(quadMesh, Matrix4x4.Identity, CustomMaterial: mechHandle) };
                var slot2 = frameRing.BeginFrame();
                using (var cmdFail = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot2.DirectAllocator))
                {
                    Assert.Throws<InvalidOperationException>(() =>
                        shadowPass.Record(
                            cmdFail, slot2.Index, camPos, target, Vector3.UnitY,
                            MathF.PI / 3.0f, (float)Width / Height, 0.1f, 100.0f,
                            sunDir, Vector3.One, 1.0f, 1.0f, staleItems, customMaterials: pbrPass));
                    Assert.Throws<InvalidOperationException>(() =>
                        pbrPass.RecordDepthPrepass(cmdFail, slot2.Index, viewProj, staleItems));
                    Assert.Throws<InvalidOperationException>(() =>
                        pbrPass.Record(cmdFail, slot2.Index, viewProj, camPos, staleItems, new Color4(0f, 0f, 0f, 1f)));
                    cmdFail.Close();
                }
                frameRing.EndFrame(device.DirectQueue);

                var reusedHandle = pbrPass.RegisterCustomShader(new CustomShaderDesc(
                    Name: "sion_no_shadow",
                    PixelShader: ShaderStageSource.FromSource(sionBuildingPs, "sion_no_shadow.ps.hlsl"),
                    DepthMode: CustomShaderDepthMode.StandardOpaque,
                    ShadowMode: CustomShaderShadowMode.None));

                Assert.Equal(mechHandle.Slot, reusedHandle.Slot);
                Assert.Equal(mechHandle.Generation + 1u, reusedHandle.Generation);

                // Exercise ShadowMode.None + StandardOpaque depth mode after slot reuse and verify shadow map remains cleared (1.0).
                var slot3 = frameRing.BeginFrame();
                using (var cmd3 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot3.DirectAllocator))
                {
                    var reusedItems = new[]
                    {
                        new PbrMeshPass.DrawItem(quadMesh, Matrix4x4.CreateTranslation(0f, 0f, 0f), CustomMaterial: reusedHandle),
                    };
                    var s3 = shadowPass.Record(
                        cmd3, slot3.Index, camPos, target, Vector3.UnitY,
                        MathF.PI / 3.0f, (float)Width / Height, 0.1f, 100.0f,
                        sunDir, Vector3.One, 1.0f, 1.0f, reusedItems, customMaterials: pbrPass);
                    pbrPass.RecordDepthPrepass(cmd3, slot3.Index, viewProj, reusedItems, transitionForComputeRead: false, cameraPos: camPos);
                    pbrPass.Record(cmd3, slot3.Index, viewProj, camPos, reusedItems, new Color4(0f, 0f, 0f, 1f), shadowDataSrv: s3, usedDepthPrepass: true);
                    CopyTarget(cmd3, shadowPass.ShadowMapArray, rbShadowNone, shadowFp);
                    cmd3.Close();
                    device.DirectQueue.ExecuteCommandList(cmd3);
                    frameRing.EndFrame(device.DirectQueue);
                    device.WaitForIdle();
                }

                Assert.Equal(1.0f, MinR32f(rbShadowNone, shadowFp));

                // Verify ShadowMode.Custom alone rasterizes depth < 1.0 into ShadowMapArray.
                var slot4 = frameRing.BeginFrame();
                using (var cmd4 = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot4.DirectAllocator))
                {
                    var customOnlyItems = new[]
                    {
                        new PbrMeshPass.DrawItem(
                            quadMesh,
                            sionRotScale * Matrix4x4.CreateTranslation(1.2f, 0f, 0f),
                            CustomMaterial: sionHandle,
                            CustomDataSrv: customDataSrv,
                            CustomDataIndex: 1u),
                    };
                    shadowPass.Record(
                        cmd4, slot4.Index, camPos, target, Vector3.UnitY,
                        MathF.PI / 3.0f, (float)Width / Height, 0.1f, 100.0f,
                        sunDir, Vector3.One, 1.0f, 1.0f, customOnlyItems, customMaterials: pbrPass);
                    CopyTarget(cmd4, shadowPass.ShadowMapArray, rbShadowCustomOnly, shadowFp);
                    cmd4.Close();
                    device.DirectQueue.ExecuteCommandList(cmd4);
                    frameRing.EndFrame(device.DirectQueue);
                    device.WaitForIdle();
                }

                var customShadowMin = MinR32f(rbShadowCustomOnly, shadowFp);
                Assert.True(customShadowMin < 1.0f, $"Expected ShadowMode.Custom alone to write depth < 1.0, got {customShadowMin}");

                var errors = device.DrainValidationErrors();
                Assert.True(errors.Count == 0, $"Expected 0 D3D12/GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
            }
            finally
            {
                bindless.Free(customDataSrv);
            }
        }
        finally
        {
            try { File.Delete(quadPath); } catch { /* best-effort cleanup */ }
        }
    }

    private static void CopyTarget(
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

    private static Vector4 SampleRgba16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int x, int y)
    {
        var rowPitch = (int)fp.Footprint.RowPitch;
        var totalBytes = rowPitch * (int)fp.Footprint.Height;
        var raw = readback.Map<byte>(0, totalBytes);
        try
        {
            var row = MemoryMarshal.Cast<byte, ushort>(raw.Slice(y * rowPitch, (int)Width * 8));
            return new Vector4(
                (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 0]),
                (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 1]),
                (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 2]),
                (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 3]));
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static Vector2 SampleRg16f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int x, int y)
    {
        var rowPitch = (int)fp.Footprint.RowPitch;
        var totalBytes = rowPitch * (int)fp.Footprint.Height;
        var raw = readback.Map<byte>(0, totalBytes);
        try
        {
            var row = MemoryMarshal.Cast<byte, ushort>(raw.Slice(y * rowPitch, (int)Width * 4));
            return new Vector2(
                (float)BitConverter.UInt16BitsToHalf(row[x * 2 + 0]),
                (float)BitConverter.UInt16BitsToHalf(row[x * 2 + 1]));
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static Vector4 SampleRgba8Unorm(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int x, int y)
    {
        var rowPitch = (int)fp.Footprint.RowPitch;
        var totalBytes = rowPitch * (int)fp.Footprint.Height;
        var raw = readback.Map<byte>(0, totalBytes);
        try
        {
            var offset = y * rowPitch + x * 4;
            return new Vector4(
                raw[offset + 0] / 255.0f,
                raw[offset + 1] / 255.0f,
                raw[offset + 2] / 255.0f,
                raw[offset + 3] / 255.0f);
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static float SampleR32f(ID3D12Resource readback, PlacedSubresourceFootPrint fp, int x, int y)
    {
        var rowPitch = (int)fp.Footprint.RowPitch;
        var totalBytes = rowPitch * (int)fp.Footprint.Height;
        var raw = readback.Map<byte>(0, totalBytes);
        try
        {
            var row = MemoryMarshal.Cast<byte, float>(raw.Slice(y * rowPitch, (int)fp.Footprint.Width * 4));
            return row[x];
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static float MinR32f(ID3D12Resource readback, PlacedSubresourceFootPrint fp)
    {
        var rowPitch = (int)fp.Footprint.RowPitch;
        var width = (int)fp.Footprint.Width;
        var height = (int)fp.Footprint.Height;
        var totalBytes = rowPitch * height;
        var raw = readback.Map<byte>(0, totalBytes);
        var minVal = float.MaxValue;
        try
        {
            for (var y = 0; y < height; y++)
            {
                var row = MemoryMarshal.Cast<byte, float>(raw.Slice(y * rowPitch, width * 4));
                for (var x = 0; x < width; x++)
                {
                    if (row[x] < minVal)
                    {
                        minVal = row[x];
                    }
                }
            }
            return minVal;
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes)
        => device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static PlacedSubresourceFootPrint GetPlacedFootprint(
        Format format,
        uint bytesPerPixel,
        uint width,
        uint height,
        out ulong totalBytes)
    {
        var rowPitch = ((width * bytesPerPixel) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
    }

    private static string WriteUnitQuadGltf()
    {
        var positions = new[]
        {
            -0.5f, -0.5f, 0f,
             0.5f, -0.5f, 0f,
             0.5f,  0.5f, 0f,
            -0.5f,  0.5f, 0f,
        };
        var normals = new[]
        {
            0f, 0f, 1f,
            0f, 0f, 1f,
            0f, 0f, 1f,
            0f, 0f, 1f,
        };
        var uvs = new[]
        {
            0f, 1f,
            1f, 1f,
            1f, 0f,
            0f, 0f,
        };
        var indices = new ushort[] { 0, 1, 2, 0, 2, 3 };

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            foreach (var f in positions) bw.Write(f);
            foreach (var f in normals) bw.Write(f);
            foreach (var f in uvs) bw.Write(f);
            foreach (var u in indices) bw.Write(u);
        }
        var b64 = Convert.ToBase64String(ms.ToArray());

        var json = $$"""
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [0] }],
              "nodes": [{ "mesh": 0 }],
              "materials": [{
                "pbrMetallicRoughness": {
                  "baseColorFactor": [0.8, 0.8, 0.8, 1.0],
                  "metallicFactor": 0.0,
                  "roughnessFactor": 0.5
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
                { "bufferView": 0, "componentType": 5126, "count": 4, "type": "VEC3", "min": [-0.5, -0.5, 0], "max": [0.5, 0.5, 0] },
                { "bufferView": 1, "componentType": 5126, "count": 4, "type": "VEC3" },
                { "bufferView": 2, "componentType": 5126, "count": 4, "type": "VEC2" },
                { "bufferView": 3, "componentType": 5123, "count": 6, "type": "SCALAR" }
              ]
            }
            """;

        var path = Path.Combine(Path.GetTempPath(), $"fensalir_cut0d_quad_{Guid.NewGuid():N}.gltf");
        File.WriteAllText(path, json);
        return path;
    }
}
