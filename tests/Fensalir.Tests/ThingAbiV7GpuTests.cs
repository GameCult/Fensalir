using System.Numerics;
using Fensalir.Contracts;
using Fensalir.Contracts.Input;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
[Trait("Category", "Gpu")]
public sealed class ThingAbiV7GpuTests
{
    private const uint Width = 640;
    private const uint Height = 360;

    [Fact]
    public void ThingOverlayPass_ImageBatch_ResolvesAndDrawsStraightAlphaTexture()
    {
        using var device = FensalirDevice.CreateHeadless(Width, Height, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var thingPass = new ThingOverlayPass(device, bindless, Width, Height, clientName: "fensalir.imgtest", frameCount: frameRing.FrameCount);

        const uint texW = 4;
        const uint texH = 4;
        const uint alignedPitch = 256u;
        using var imgTex = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, texW, texH, mipLevels: 1),
            ResourceStates.CopyDest);
        using var imgUpload = device.Device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer((ulong)alignedPitch * texH),
            ResourceStates.GenericRead);

        var mapped = imgUpload.Map<byte>(0, (int)(alignedPitch * texH));
        try
        {
            for (var y = 0; y < (int)texH; y++)
            {
                for (var x = 0; x < (int)texW; x++)
                {
                    var off = y * (int)alignedPitch + x * 4;
                    mapped[off + 0] = 0;
                    mapped[off + 1] = 255;
                    mapped[off + 2] = 40;
                    mapped[off + 3] = 255;
                }
            }
        }
        finally
        {
            imgUpload.Unmap(0, null);
        }

        var uploadSlot = frameRing.BeginFrame();
        using (var uploadCmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, uploadSlot.DirectAllocator))
        {
            var srcLoc = new TextureCopyLocation(imgUpload, new PlacedSubresourceFootPrint
            {
                Offset = 0,
                Footprint = new SubresourceFootPrint(Format.R8G8B8A8_UNorm, texW, texH, 1, alignedPitch),
            });
            uploadCmd.CopyTextureRegion(new TextureCopyLocation(imgTex, 0), 0, 0, 0, srcLoc, null);
            uploadCmd.ResourceBarrier(ResourceBarrier.BarrierTransition(imgTex, ResourceStates.CopyDest, ResourceStates.PixelShaderResource));
            uploadCmd.Close();
            device.DirectQueue.ExecuteCommandList(uploadCmd);
        }
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var imgSrv = bindless.AllocateSrv(imgTex, new ShaderResourceViewDescription
        {
            Format = Format.R8G8B8A8_UNorm,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 },
        });

        try
        {
            const string provider = "fensalir.imgtest";
            var catBytes = ThingSurfaceBuilder.BuildAssetCatalog(
                provider,
                "icons",
                1,
                [new ThingSurfaceBuilder.AssetEntrySpec("badge", "image/png", "asset://badge.png", 80, 80)]);
            thingPass.AdmitContract(provider, ThingSurfaceBuilder.AssetCatalogSchema, $"thing:asset_catalog:{provider}.icons", catBytes);

            var root = new ThingSurfaceBuilder.BoxSpec
            {
                Id = "img-root",
                Display = ThingSurfaceBuilder.Display.Block,
                Width = Width,
                Height = Height,
            };
            root.Children.Add(ThingSurfaceBuilder.PlaceAbsolute(
                "img-wrap",
                40.0,
                40.0,
                80.0,
                80.0,
                new ThingSurfaceBuilder.ImageSpec
                {
                    Id = "img-node",
                    Catalog = "icons",
                    Asset = "badge",
                    Fit = ThingSurfaceBuilder.ImageFit.Fill,
                    Alt = "Badge",
                }));
            var surfBytes = ThingSurfaceBuilder.BuildSurface(provider, "hud", 1, "Image Test", root);
            thingPass.AdmitAndShowSurface(provider, $"thing:surface:{provider}.hud", surfBytes);

            thingPass.ImageSrvResolver = uri => uri == "asset://badge.png" ? imgSrv : BindlessSrv.Invalid;

            var slot = frameRing.BeginFrame();
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
            {
                var rtv = device.GetCurrentRtv();
                cmd.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
                thingPass.StepCompileAndRecord(cmd, slot.Index, nowMs: 16, frameId: 1, completedFrameId: 0, dstRtv: rtv);
                device.RecordCopyHeadlessToReadback(cmd);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }

            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            Assert.Empty(device.DrainValidationErrors());
            Assert.Empty(thingPass.LastDiagnostics);
            Assert.Equal(0u, thingPass.SkippedImageCount);

            var bgra = device.ReadHeadlessBgraPixels();
            var greenPixels = CountPixels(bgra, 45, 45, 115, 115, (r, g, b) => g > 200 && r < 20 && b < 80);
            Assert.True(greenPixels > 3000, $"Expected bright green image quad pixels, got {greenPixels}");
        }
        finally
        {
            bindless.Free(imgSrv);
        }
    }

    [Fact]
    public void ThingOverlayPass_EmbedBatch_InvokesCallbackWithExactMetadata()
    {
        using var device = FensalirDevice.CreateHeadless(Width, Height, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var thingPass = new ThingOverlayPass(device, bindless, Width, Height, clientName: "fensalir.embedtest", frameCount: frameRing.FrameCount);

        const string provider = "fensalir.embedtest";
        var root = new ThingSurfaceBuilder.BoxSpec
        {
            Id = "embed-root",
            Display = ThingSurfaceBuilder.Display.Block,
            Width = Width,
            Height = Height,
        };
        root.Children.Add(ThingSurfaceBuilder.PlaceAbsolute(
            "embed-wrap",
            120.0,
            60.0,
            200.0,
            100.0,
            new ThingSurfaceBuilder.EmbedSpec
            {
                Id = "embed-node",
                SlotKind = "viewport",
                SlotId = "radar-1",
                Width = 200.0,
                Height = 100.0,
            }));
        root.Children.Add(ThingSurfaceBuilder.PlaceAbsolute(
            "after-embed-wrap",
            360.0,
            60.0,
            40.0,
            40.0,
            new ThingSurfaceBuilder.BoxSpec
            {
                Id = "after-embed-box",
                Width = 40.0,
                Height = 40.0,
                Background = ThingSurfaceBuilder.FillPaint.Solid(40, 180, 255, 255),
            }));

        var surfBytes = ThingSurfaceBuilder.BuildSurface(provider, "hud", 1, "Embed Test", root);
        thingPass.AdmitAndShowSurface(provider, $"thing:surface:{provider}.hud", surfBytes);

        var observed = new List<ThingEmbedSlot>();
        thingPass.EmbedCallback = (_, slotInfo) => observed.Add(slotInfo);

        var slot = frameRing.BeginFrame();
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
        {
            var rtv = device.GetCurrentRtv();
            cmd.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
            thingPass.StepCompileAndRecord(cmd, slot.Index, nowMs: 16, frameId: 1, completedFrameId: 0, dstRtv: rtv);
            device.RecordCopyHeadlessToReadback(cmd);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }

        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        Assert.Empty(device.DrainValidationErrors());
        Assert.Empty(thingPass.LastDiagnostics);
        Assert.Equal(0u, thingPass.SkippedEmbedCount);
        Assert.Single(observed);
        Assert.Equal("viewport", observed[0].SlotKind);
        Assert.Equal("radar-1", observed[0].SlotId);
        Assert.InRange(observed[0].X, 119.5f, 120.5f);
        Assert.InRange(observed[0].Y, 59.5f, 60.5f);
        Assert.InRange(observed[0].Width, 199.5f, 200.5f);
        Assert.InRange(observed[0].Height, 99.5f, 100.5f);

        var bgra = device.ReadHeadlessBgraPixels();
        var cyanPixels = CountPixels(bgra, 365, 65, 395, 95, (r, g, b) => b > 200 && g > 140);
        Assert.True(cyanPixels > 400, $"Expected post-embed Thing batch to render cleanly, got {cyanPixels}");
    }

    [Fact]
    public void ThingOverlayPass_NodeTransforms_RotationScaleAndVisibilityRoundTrip()
    {
        using var device = FensalirDevice.CreateHeadless(Width, Height, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var thingPass = new ThingOverlayPass(device, bindless, Width, Height, clientName: "fensalir.xform", frameCount: frameRing.FrameCount);

        const string provider = "fensalir.xform";
        const string surfaceKey = $"thing:surface:{provider}.hud";
        var root = new ThingSurfaceBuilder.BoxSpec
        {
            Id = "xform-root",
            Display = ThingSurfaceBuilder.Display.Block,
            Width = Width,
            Height = Height,
        };
        root.Children.Add(ThingSurfaceBuilder.PlaceAbsolute(
            "xform-wrap",
            100.0,
            100.0,
            80.0,
            40.0,
            new ThingSurfaceBuilder.BoxSpec
            {
                Id = "xform-box",
                Width = 80.0,
                Height = 40.0,
                Background = ThingSurfaceBuilder.FillPaint.Solid(255, 60, 40, 255),
            }));
        thingPass.AdmitAndShowSurface(provider, surfaceKey, ThingSurfaceBuilder.BuildSurface(provider, "hud", 1, "Transform Test", root));

        byte[] RenderFrame(ulong frameId, ulong completedFrameId)
        {
            var slot = frameRing.BeginFrame();
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
            {
                var rtv = device.GetCurrentRtv();
                cmd.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
                thingPass.StepCompileAndRecord(cmd, slot.Index, nowMs: (long)(frameId * 16), frameId: frameId, completedFrameId: completedFrameId, dstRtv: rtv);
                device.RecordCopyHeadlessToReadback(cmd);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }

            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();
            return device.ReadHeadlessBgraPixels();
        }

        // 1. Translate + Rotate + Scale visible
        thingPass.SetNodeTransforms(
            surfaceKey,
            [new ThingNodeTransformSpec("xform-box", Translate: new Vector2(40f, 20f), RotationRad: 0.25f, Scale: new Vector2(1.5f, 1.5f), ZOrder: 1.0, Visible: true)]);
        var frame1 = RenderFrame(1, 0);
        var visiblePixels = CountPixels(frame1, 0, 0, (int)Width, (int)Height, (r, g, b) => r > 200 && g < 100);
        Assert.True(visiblePixels > 3000, $"Expected scaled transformed box pixels, got {visiblePixels}");

        // 2. Hide via Visible = false
        thingPass.SetNodeTransforms(
            surfaceKey,
            [new ThingNodeTransformSpec("xform-box", Visible: false)]);
        var frame2 = RenderFrame(2, 1);
        var hiddenPixels = CountPixels(frame2, 0, 0, (int)Width, (int)Height, (r, g, b) => r > 50);
        Assert.Equal(0, hiddenPixels);

        // 3. Clear transform -> restored to original unscaled bounds (80x40 = 3200 px)
        thingPass.ClearNodeTransforms(surfaceKey, ["xform-box"]);
        var frame3 = RenderFrame(3, 2);
        var restoredPixels = CountPixels(frame3, 100, 100, 180, 140, (r, g, b) => r > 200 && g < 100);
        Assert.True(restoredPixels > 2500, $"Expected restored unscaled box pixels in (100..180, 100..140), got {restoredPixels}");

        Assert.Empty(thingPass.LastDiagnostics);
        Assert.Empty(device.DrainValidationErrors());
    }

    [Fact]
    public void ThingOverlayPass_PushInputStateAndSyncHostOutputs_RoundTrip()
    {
        var repoRoot = FindRepoRoot();
        var fontPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");

        using var device = FensalirDevice.CreateHeadless(Width, Height, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var thingPass = new ThingOverlayPass(device, bindless, Width, Height, clientName: "fensalir.inputtest", fontPath: fontPath, frameCount: frameRing.FrameCount);

        const string provider = "fensalir.inputtest";
        var root = new ThingSurfaceBuilder.BoxSpec
        {
            Id = "input-root",
            Display = ThingSurfaceBuilder.Display.Block,
            Width = Width,
            Height = Height,
        };
        root.Children.Add(new ThingSurfaceBuilder.BoxSpec
        {
            Id = "hit-card",
            HitMode = ThingSurfaceBuilder.HitMode.Auto,
            Width = 240.0,
            Height = 120.0,
            Background = ThingSurfaceBuilder.FillPaint.Solid(30, 40, 60, 255),
        });
        thingPass.AdmitAndShowSurface(provider, $"thing:surface:{provider}.hud", ThingSurfaceBuilder.BuildSurface(provider, "hud", 1, "Input Test", root));

        void StepFrame(ulong frameId, ulong completed)
        {
            var slot = frameRing.BeginFrame();
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
            {
                var rtv = device.GetCurrentRtv();
                cmd.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
                thingPass.StepCompileAndRecord(cmd, slot.Index, nowMs: (long)(frameId * 16), frameId: frameId, completedFrameId: completed, dstRtv: rtv);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }

            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();
        }

        // Frame 1 establishes layout rects for hit testing.
        StepFrame(1, 0);

        var input = new InputState();
        input.BeginFrame();
        input.SetFocused(true);
        input.SetCursorInside(true);
        input.SetMousePosition(new Vector2(60f, 60f));
        input.SetMouseButton(MouseButton.Right, true);
        input.SetMouseButton(MouseButton.Right, false);
        input.SetKey(KeyCode.LeftControl, true);
        input.SetKey(KeyCode.V, true);
        input.AddWheelDelta(new Vector2(0f, 1f), isLines: true);

        var hints = thingPass.PushInputState(input, scale: 1.0f, readClipboard: () => "pasted-clip");
        Assert.True(hints.OverSurface);
        Assert.False(hints.Dragging);
        Assert.False(thingPass.WouldStartPointerPress(60f, 60f, MouseButton.Right, fresh: true));
        Assert.False(thingPass.WantsWheelDelta(60f, 60f, 0f, 1f));
        Assert.False(thingPass.TryGetActiveDrag(out _));

        StepFrame(2, 1);

        CursorShape? observedCursor = null;
        thingPass.SyncHostOutputs(c => observedCursor = c, _ => { }, (_, _, _, _) => { }, scale: 1.0f);
        Assert.True(observedCursor.HasValue);

        Assert.Empty(thingPass.LastDiagnostics);
        Assert.Empty(device.DrainValidationErrors());
    }

    [Fact]
    public void ThingOverlayPass_RegisterSchemaDeleteRecordOutboundAndClearSurface_RoundTrip()
    {
        using var device = FensalirDevice.CreateHeadless(Width, Height, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var thingPass = new ThingOverlayPass(device, bindless, Width, Height, clientName: "fensalir.outbound", frameCount: frameRing.FrameCount);

        const string provider = "fensalir.outbound";
        const string stateSchema = "rtd.test.state";

        thingPass.RegisterSchema(
            stateSchema,
            [
                new ThingStateMemberSpec("Title", 0u, "System.String", IsName: true),
                new ThingStateMemberSpec("Count", 1u, "System.Int64", TargetSchema: "rtd.test.ref", IndexAlias: "by_count"),
            ]);

        // 2-element MessagePack array: ["ok", 42]
        byte[] statePayload = [0x92, 0xA2, (byte)'o', (byte)'k', 0x2A];
        thingPass.AdmitState(provider, stateSchema, "item-1", statePayload);
        thingPass.DeleteRecord(provider, stateSchema, "item-1");

        var root = new ThingSurfaceBuilder.BoxSpec
        {
            Id = "out-root",
            Display = ThingSurfaceBuilder.Display.Block,
            Width = Width,
            Height = Height,
        };
        var btn = new ThingSurfaceBuilder.ButtonSpec
        {
            Id = "go-btn",
            CommandId = "go",
            Arg = "clicked",
        };
        btn.Content.Add(new ThingSurfaceBuilder.BoxSpec
        {
            Id = "go-btn-fill",
            Width = 100.0,
            Height = 32.0,
            Background = ThingSurfaceBuilder.FillPaint.Solid(40, 160, 240, 255),
        });
        root.Children.Add(ThingSurfaceBuilder.PlaceAbsolute("go-wrap", 20.0, 20.0, 120.0, 40.0, btn));

        var surfBytes = ThingSurfaceBuilder.BuildSurface(
            provider,
            "hud",
            1,
            "Outbound Test",
            root,
            commands: [new ThingSurfaceBuilder.CommandDeclSpec("go", "rtd.test.go.v1")]);
        thingPass.AdmitAndShowSurface(provider, $"thing:surface:{provider}.hud", surfBytes);

        void StepFrame(ulong frameId, ulong completed)
        {
            var slot = frameRing.BeginFrame();
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
            {
                var rtv = device.GetCurrentRtv();
                cmd.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
                thingPass.StepCompileAndRecord(cmd, slot.Index, nowMs: (long)(frameId * 16), frameId: frameId, completedFrameId: completed, dstRtv: rtv);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }

            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();
        }

        // Frame 1 establishes layout rects for button hit-testing.
        StepFrame(1, 0);
        Assert.Empty(thingPass.LastOutboundPayloads);
        Assert.Empty(thingPass.DrainOutboundFrames());
        Assert.True(thingPass.LastBatchCount > 0u && thingPass.LastInstanceCount > 0u);
        Assert.Empty(thingPass.LastDiagnostics);

        // Frame 2: click the button -> outbound CommandInvocation frame captured & queued.
        var input = new InputState();
        input.BeginFrame();
        input.SetFocused(true);
        input.SetCursorInside(true);
        input.SetMousePosition(new Vector2(60f, 40f));
        input.SetMouseButton(MouseButton.Left, true);
        input.SetMouseButton(MouseButton.Left, false);
        thingPass.PushInputState(input, scale: 1.0f);

        StepFrame(2, 1);
        Assert.NotEmpty(thingPass.LastOutboundPayloads);
        var lastCount = thingPass.LastOutboundPayloads.Count;
        var drained = thingPass.DrainOutboundFrames();
        Assert.Equal(lastCount, drained.Length);
        for (var i = 0; i < lastCount; i++)
        {
            Assert.NotEmpty(drained[i]);
            Assert.Equal(thingPass.LastOutboundPayloads[i], drained[i]);
        }

        Assert.Empty(thingPass.DrainOutboundFrames());
        Assert.Empty(thingPass.LastDiagnostics);

        // Frame 3: ClearFocus + ClearSurface(purgeDrafts: true) -> empty GPU frame, 0 diagnostics, 0 GBV errors.
        thingPass.ClearFocus();
        thingPass.ClearSurface(purgeDrafts: true);
        StepFrame(3, 2);

        Assert.Equal(0u, thingPass.LastBatchCount);
        Assert.Equal(0u, thingPass.LastInstanceCount);
        Assert.Empty(thingPass.LastOutboundPayloads);
        Assert.Empty(thingPass.DrainOutboundFrames());
        Assert.Empty(thingPass.LastDiagnostics);
        Assert.Empty(device.DrainValidationErrors());
    }

    [Fact]
    public void ThingOverlayPass_EmbedBatch_RestoresScissorAfterMutatingCallback()
    {
        using var device = FensalirDevice.CreateHeadless(Width, Height, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var thingPass = new ThingOverlayPass(device, bindless, Width, Height, clientName: "fensalir.scissor", frameCount: frameRing.FrameCount);

        var compiler = new DxcShaderCompiler();
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
        var vs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ProofPresent.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
        var ps = compiler.CompileSource(
            "float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target { return float4(0.0f, 1.0f, 0.0f, 1.0f); }",
            "solid_green.ps.hlsl",
            "main",
            DxcShaderCompiler.DefaultPixelProfile);

        using var greenPso = device.Device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
        {
            RootSignature = bindless.RootSignature,
            VertexShader = vs.ToArray(),
            PixelShader = ps.ToArray(),
            BlendState = BlendDescription.Opaque,
            SampleMask = uint.MaxValue,
            RasterizerState = RasterizerDescription.CullNone,
            DepthStencilState = DepthStencilDescription.None,
            InputLayout = new InputLayoutDescription([]),
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [FensalirDevice.BackBufferFormat],
            SampleDescription = new SampleDescription(1, 0),
        });

        const string provider = "fensalir.scissor";
        var root = new ThingSurfaceBuilder.BoxSpec
        {
            Id = "scissor-root",
            Display = ThingSurfaceBuilder.Display.Block,
            Width = Width,
            Height = Height,
        };
        root.Children.Add(ThingSurfaceBuilder.PlaceAbsolute(
            "embed-mutator-wrap",
            20.0,
            20.0,
            80.0,
            40.0,
            new ThingSurfaceBuilder.EmbedSpec
            {
                Id = "embed-mutator",
                SlotKind = "viewport",
                SlotId = "mutator",
                Width = 80.0,
                Height = 40.0,
            }));
        root.Children.Add(ThingSurfaceBuilder.PlaceAbsolute(
            "embed-drawer-wrap",
            120.0,
            20.0,
            80.0,
            40.0,
            new ThingSurfaceBuilder.EmbedSpec
            {
                Id = "embed-drawer",
                SlotKind = "viewport",
                SlotId = "drawer",
                Width = 80.0,
                Height = 40.0,
            }));

        thingPass.AdmitAndShowSurface(provider, $"thing:surface:{provider}.hud", ThingSurfaceBuilder.BuildSurface(provider, "hud", 1, "Scissor Test", root));

        var invoked = new List<string>();
        thingPass.EmbedCallback = (cmd, slotInfo) =>
        {
            invoked.Add(slotInfo.SlotId);
            if (slotInfo.SlotId == "mutator")
            {
                cmd.RSSetScissorRect(new RectI(0, 0, 1, 1));
            }
            else if (slotInfo.SlotId == "drawer")
            {
                // Intentionally rely on ThingOverlayPass restoring batch scissor before this embed runs.
                bindless.Bind(cmd);
                cmd.SetGraphicsRootSignature(bindless.RootSignature);
                cmd.SetPipelineState(greenPso);
                cmd.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
                cmd.DrawInstanced(3, 1, 0, 0);
            }
        };

        var slot = frameRing.BeginFrame();
        using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
        {
            var rtv = device.GetCurrentRtv();
            cmd.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
            thingPass.StepCompileAndRecord(cmd, slot.Index, nowMs: 16, frameId: 1, completedFrameId: 0, dstRtv: rtv);
            device.RecordCopyHeadlessToReadback(cmd);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }

        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        Assert.Empty(device.DrainValidationErrors());
        Assert.Equal(new[] { "mutator", "drawer" }, invoked);

        var bgra = device.ReadHeadlessBgraPixels();
        var greenPixels = CountPixels(bgra, 100, 100, 200, 200, (r, g, b) => g > 200 && r < 20 && b < 20);
        Assert.True(greenPixels > 9000, $"Expected restored scissor to allow full-rect green draw, got {greenPixels} green pixels");
    }

    private static int CountPixels(byte[] bgra, int x0, int y0, int x1, int y1, Func<int, int, int, bool> predicate)
    {
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = y * (int)Width * 4;
            for (var x = x0; x < x1; x++)
            {
                var off = row + x * 4;
                if (predicate(bgra[off + 2], bgra[off + 1], bgra[off]))
                {
                    count++;
                }
            }
        }

        return count;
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
