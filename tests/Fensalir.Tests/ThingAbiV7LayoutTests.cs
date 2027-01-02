using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts.Input;
using Fensalir.D3D12.Thing;

namespace Fensalir.Tests;

[Trait("Category", "Cpu")]
public sealed class ThingAbiV7LayoutTests
{
    [Fact]
    public void ThingAbiV7_AllStructSizesAndOffsetsMatchHeader()
    {
        Assert.Equal(7u, ThingNative.THING_FFI_ABI_VERSION);

        Assert.Equal(4, Marshal.SizeOf<ThingRgba>());

        Assert.Equal(8, Marshal.SizeOf<ThingSpan>());
        Assert.Equal(0, (int)Marshal.OffsetOf<ThingSpan>(nameof(ThingSpan.off)));
        Assert.Equal(4, (int)Marshal.OffsetOf<ThingSpan>(nameof(ThingSpan.len)));

        Assert.Equal(64, Marshal.SizeOf<ThingIme>());
        Assert.Equal(24, (int)Marshal.OffsetOf<ThingIme>(nameof(ThingIme.node)));
        Assert.Equal(52, (int)Marshal.OffsetOf<ThingIme>(nameof(ThingIme.has_composition)));
        Assert.Equal(60, (int)Marshal.OffsetOf<ThingIme>(nameof(ThingIme.composition_end)));

        Assert.Equal(20, Marshal.SizeOf<ThingEffect>());
        Assert.Equal(32, Marshal.SizeOf<ThingDiagnostic>());

        Assert.Equal(56, Marshal.SizeOf<ThingConfirming>());
        Assert.Equal(32, (int)Marshal.OffsetOf<ThingConfirming>(nameof(ThingConfirming.active)));
        Assert.Equal(52, (int)Marshal.OffsetOf<ThingConfirming>(nameof(ThingConfirming._pad)));

        Assert.Equal(80, Marshal.SizeOf<ThingInput>());
        Assert.Equal(8, (int)Marshal.OffsetOf<ThingInput>(nameof(ThingInput.kind)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ThingInput>(nameof(ThingInput.x)));
        Assert.Equal(32, (int)Marshal.OffsetOf<ThingInput>(nameof(ThingInput.modifiers)));
        Assert.Equal(44, (int)Marshal.OffsetOf<ThingInput>(nameof(ThingInput.key_kind)));
        Assert.Equal(68, (int)Marshal.OffsetOf<ThingInput>(nameof(ThingInput.cursor_end)));
        Assert.Equal(72, (int)Marshal.OffsetOf<ThingInput>(nameof(ThingInput.buttons)));
        Assert.Equal(76, (int)Marshal.OffsetOf<ThingInput>(nameof(ThingInput._pad)));

        Assert.Equal(16, Marshal.SizeOf<ThingThemeColor>());
        Assert.Equal(8, Marshal.SizeOf<ThingFontAxis>());
        Assert.Equal(16, Marshal.SizeOf<ThingFontFeature>());

        Assert.Equal(24, Marshal.SizeOf<ThingFallbackFont>());
        Assert.Equal(8, (int)Marshal.OffsetOf<ThingFallbackFont>(nameof(ThingFallbackFont.face_id)));
        Assert.Equal(20, (int)Marshal.OffsetOf<ThingFallbackFont>(nameof(ThingFallbackFont._pad)));

        Assert.Equal(16, Marshal.SizeOf<ThingDropShadow>());
        Assert.Equal(96, Marshal.SizeOf<ThingThemeStyle>());
        Assert.Equal(92, (int)Marshal.OffsetOf<ThingThemeStyle>(nameof(ThingThemeStyle._pad)));

        Assert.Equal(64, Marshal.SizeOf<ThingStateMember>());
        Assert.Equal(32, (int)Marshal.OffsetOf<ThingStateMember>(nameof(ThingStateMember.name_len)));
        Assert.Equal(48, (int)Marshal.OffsetOf<ThingStateMember>(nameof(ThingStateMember.slot)));
        Assert.Equal(60, (int)Marshal.OffsetOf<ThingStateMember>(nameof(ThingStateMember.is_name)));

        Assert.Equal(48, Marshal.SizeOf<ThingNodeTransform>());
        Assert.Equal(0, (int)Marshal.OffsetOf<ThingNodeTransform>(nameof(ThingNodeTransform.node_id_ptr)));
        Assert.Equal(8, (int)Marshal.OffsetOf<ThingNodeTransform>(nameof(ThingNodeTransform.node_id_len)));
        Assert.Equal(12, (int)Marshal.OffsetOf<ThingNodeTransform>(nameof(ThingNodeTransform.flags)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ThingNodeTransform>(nameof(ThingNodeTransform.tx)));
        Assert.Equal(24, (int)Marshal.OffsetOf<ThingNodeTransform>(nameof(ThingNodeTransform.z_order)));
        Assert.Equal(32, (int)Marshal.OffsetOf<ThingNodeTransform>(nameof(ThingNodeTransform.visible)));
        Assert.Equal(36, (int)Marshal.OffsetOf<ThingNodeTransform>(nameof(ThingNodeTransform.rotation_rad)));
        Assert.Equal(40, (int)Marshal.OffsetOf<ThingNodeTransform>(nameof(ThingNodeTransform.scale_x)));
        Assert.Equal(44, (int)Marshal.OffsetOf<ThingNodeTransform>(nameof(ThingNodeTransform.scale_y)));

        Assert.Equal(16, Marshal.SizeOf<ThingStrSlice>());
        Assert.Equal(8, (int)Marshal.OffsetOf<ThingStrSlice>(nameof(ThingStrSlice.len)));

        Assert.Equal(24, Marshal.SizeOf<ThingAtlasConfig>());
        Assert.Equal(48, Marshal.SizeOf<ThingHostConfig>());
        Assert.Equal(16, (int)Marshal.OffsetOf<ThingHostConfig>(nameof(ThingHostConfig.atlas)));
        Assert.Equal(40, (int)Marshal.OffsetOf<ThingHostConfig>(nameof(ThingHostConfig.text_change_debounce_ms)));
        Assert.Equal(44, (int)Marshal.OffsetOf<ThingHostConfig>(nameof(ThingHostConfig.stream_timeout_ms)));

        Assert.Equal(16, Marshal.SizeOf<ThingRect>());
        Assert.Equal(16, Marshal.SizeOf<ThingRadii>());
        Assert.Equal(24, Marshal.SizeOf<ThingAffine2D>());

        Assert.Equal(32, Marshal.SizeOf<ThingGpuGlobals>());
        Assert.Equal(16, (int)Marshal.OffsetOf<ThingGpuGlobals>(nameof(ThingGpuGlobals.dpr)));
        Assert.Equal(20, (int)Marshal.OffsetOf<ThingGpuGlobals>(nameof(ThingGpuGlobals.is_srgb)));

        Assert.Equal(32, Marshal.SizeOf<ThingGpuStop>());
        Assert.Equal(0, (int)Marshal.OffsetOf<ThingGpuStop>(nameof(ThingGpuStop.color)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ThingGpuStop>(nameof(ThingGpuStop.offset)));
        Assert.Equal(20, (int)Marshal.OffsetOf<ThingGpuStop>(nameof(ThingGpuStop._pad)));

        Assert.Equal(16, Marshal.SizeOf<ThingGpuImage>());
        Assert.Equal(16, Marshal.SizeOf<ThingGpuEmbed>());

        Assert.Equal(64, Marshal.SizeOf<ThingGpuClipRect>());
        Assert.Equal(32, (int)Marshal.OffsetOf<ThingGpuClipRect>(nameof(ThingGpuClipRect.inv_transform)));
        Assert.Equal(56, (int)Marshal.OffsetOf<ThingGpuClipRect>(nameof(ThingGpuClipRect.parent)));
        Assert.Equal(60, (int)Marshal.OffsetOf<ThingGpuClipRect>(nameof(ThingGpuClipRect._pad)));

        Assert.Equal(48, Marshal.SizeOf<ThingGpuBatch>());
        Assert.Equal(24, (int)Marshal.OffsetOf<ThingGpuBatch>(nameof(ThingGpuBatch.kind)));
        Assert.Equal(44, (int)Marshal.OffsetOf<ThingGpuBatch>(nameof(ThingGpuBatch.clip_id)));

        Assert.Equal(128, Marshal.SizeOf<ThingGpuInstance>());
        Assert.Equal(0, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.bounds)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.radii)));
        Assert.Equal(32, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.transform)));
        Assert.Equal(56, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.opacity)));
        Assert.Equal(60, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.stroke_width)));
        Assert.Equal(64, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.color)));
        Assert.Equal(80, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.gradient)));
        Assert.Equal(96, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.shadow_blur_px)));
        Assert.Equal(100, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.atlas_offset)));
        Assert.Equal(104, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.flags)));
        Assert.Equal(108, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.data_offset)));
        Assert.Equal(112, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.data_len)));
        Assert.Equal(116, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.clip_id)));
        Assert.Equal(120, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance._pad0)));
        Assert.Equal(124, (int)Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance._pad1)));

        Assert.Equal(16, Marshal.SizeOf<ThingAtlasChunk>());
        Assert.Equal(48, Marshal.SizeOf<ThingAtlasDelta>());

        Assert.Equal(20, Marshal.SizeOf<ThingBitmapGlyphUpload>());
        Assert.Equal(16, (int)Marshal.OffsetOf<ThingBitmapGlyphUpload>(nameof(ThingBitmapGlyphUpload.byte_len)));

        Assert.Equal(176, Marshal.SizeOf<ThingGpuFrameView>());
        Assert.Equal(56, (int)Marshal.OffsetOf<ThingGpuFrameView>(nameof(ThingGpuFrameView.bitmap_uploads_ptr)));
        Assert.Equal(64, (int)Marshal.OffsetOf<ThingGpuFrameView>(nameof(ThingGpuFrameView.bitmap_staging_ptr)));
        Assert.Equal(72, (int)Marshal.OffsetOf<ThingGpuFrameView>(nameof(ThingGpuFrameView.atlas_epoch)));
        Assert.Equal(116, (int)Marshal.OffsetOf<ThingGpuFrameView>(nameof(ThingGpuFrameView.bitmap_uploads_len)));
        Assert.Equal(120, (int)Marshal.OffsetOf<ThingGpuFrameView>(nameof(ThingGpuFrameView.bitmap_staging_len)));
        Assert.Equal(128, (int)Marshal.OffsetOf<ThingGpuFrameView>(nameof(ThingGpuFrameView.atlas_delta)));

        Assert.Equal(80, Marshal.SizeOf<ThingCompileError>());

        Assert.Equal(32, Marshal.SizeOf<ThingHostHints>());
        Assert.Equal(16, (int)Marshal.OffsetOf<ThingHostHints>(nameof(ThingHostHints.wants_keyboard)));
        Assert.Equal(24, (int)Marshal.OffsetOf<ThingHostHints>(nameof(ThingHostHints.dragging)));
        Assert.Equal(28, (int)Marshal.OffsetOf<ThingHostHints>(nameof(ThingHostHints.drag_over_surface)));

        Assert.Equal(40, Marshal.SizeOf<ThingActiveDrag>());
        Assert.Equal(16, (int)Marshal.OffsetOf<ThingActiveDrag>(nameof(ThingActiveDrag.active)));
        Assert.Equal(32, (int)Marshal.OffsetOf<ThingActiveDrag>(nameof(ThingActiveDrag.x)));
        Assert.Equal(36, (int)Marshal.OffsetOf<ThingActiveDrag>(nameof(ThingActiveDrag.y)));

        Assert.Equal(176, Marshal.SizeOf<ThingFrameView>());
        Assert.Equal(72, (int)Marshal.OffsetOf<ThingFrameView>(nameof(ThingFrameView.wants_pointer)));
        Assert.Equal(88, (int)Marshal.OffsetOf<ThingFrameView>(nameof(ThingFrameView.dragging)));
        Assert.Equal(92, (int)Marshal.OffsetOf<ThingFrameView>(nameof(ThingFrameView.drag_over_surface)));
        Assert.Equal(96, (int)Marshal.OffsetOf<ThingFrameView>(nameof(ThingFrameView.wants_keyboard)));
        Assert.Equal(100, (int)Marshal.OffsetOf<ThingFrameView>(nameof(ThingFrameView.cursor_shape)));
        Assert.Equal(104, (int)Marshal.OffsetOf<ThingFrameView>(nameof(ThingFrameView.is_confirming)));
        Assert.Equal(108, (int)Marshal.OffsetOf<ThingFrameView>(nameof(ThingFrameView.ime)));
        Assert.Equal(172, (int)Marshal.OffsetOf<ThingFrameView>(nameof(ThingFrameView._pad)));
    }

    [Fact]
    public void MouseButtonMapping_ExplicitlyMapsRightToSecondaryAndMiddleToMiddle()
    {
        Assert.True(ThingOverlayPass.TryMapMouseButton(MouseButton.Left, out var left));
        Assert.Equal(ThingNative.THING_BUTTON_PRIMARY, left);

        Assert.True(ThingOverlayPass.TryMapMouseButton(MouseButton.Right, out var right));
        Assert.Equal(ThingNative.THING_BUTTON_SECONDARY, right);
        Assert.Equal(1u, right);

        Assert.True(ThingOverlayPass.TryMapMouseButton(MouseButton.Middle, out var middle));
        Assert.Equal(ThingNative.THING_BUTTON_MIDDLE, middle);
        Assert.Equal(2u, middle);

        Assert.False(ThingOverlayPass.TryMapMouseButton(MouseButton.XButton1, out _));
        Assert.False(ThingOverlayPass.TryMapMouseButton(MouseButton.XButton2, out _));

        // Verify raw MouseButton enum ordinals would have been swapped if cast directly!
        Assert.Equal(1, (int)MouseButton.Middle);
        Assert.Equal(2, (int)MouseButton.Right);
    }

    [Fact]
    public void ThingSurfaceBuilder_EmitsThing3ContractV1MessagePack()
    {
        Assert.Equal("gamecult.thing3.surface", ThingSurfaceBuilder.SurfaceSchema);

        var root = new ThingSurfaceBuilder.BoxSpec
        {
            Id = "root-box",
            Width = 320.0,
            Height = 200.0,
            Background = ThingSurfaceBuilder.FillPaint.LinearGradient(
                0.0, 0.0, 320.0, 200.0,
                new ThingSurfaceBuilder.GradientStop(0.0, ThingSurfaceBuilder.ColorRef.FromRgba(10, 20, 30, 255)),
                new ThingSurfaceBuilder.GradientStop(1.0, ThingSurfaceBuilder.ColorRef.FromRgba(40, 50, 60, 255))),
            Border = new ThingSurfaceBuilder.BorderSpec(
                ThingSurfaceBuilder.FillPaint.Solid(255, 255, 255, 255),
                2.0),
            Radii = ThingSurfaceBuilder.CornerRadii.Uniform(8.0),
            Shadow = new ThingSurfaceBuilder.DropShadowSpec(1.0, 2.0, 4.0, ThingSurfaceBuilder.ColorRef.FromRgba(0, 0, 0, 128)),
        };

        root.Children.Add(new ThingSurfaceBuilder.TextSpec
        {
            Id = "title-text",
            Text = "Hello Thing 3",
            StyleToken = "body",
        });

        var path = new ThingSurfaceBuilder.PathSpec
        {
            Id = "arc-path",
            Width = 100.0,
            Height = 100.0,
            Fill = ThingSurfaceBuilder.FillPaint.RadialGradient(
                50.0, 50.0, 40.0,
                new ThingSurfaceBuilder.GradientStop(0.0, ThingSurfaceBuilder.ColorRef.FromRgba(0, 255, 255, 255)),
                new ThingSurfaceBuilder.GradientStop(1.0, ThingSurfaceBuilder.ColorRef.FromRgba(0, 0, 0, 0))),
            Stroke = new ThingSurfaceBuilder.StrokeStyleSpec(2.5),
            Shadow = new ThingSurfaceBuilder.DropShadowSpec(0.0, 1.0, 3.0, ThingSurfaceBuilder.ColorRef.FromRgba(0, 0, 0, 200)),
        };
        path.Ops.Add(ThingSurfaceBuilder.PathOp.Arc(50.0, 50.0, 30.0, 0.0, Math.PI, 2.5));
        root.Children.Add(path);

        var bytes = ThingSurfaceBuilder.BuildSurface("test.provider", "hud", 1, "Test", root);
        var doc = AsArr(DecodeMsgPack(bytes));

        // SurfaceDocument: 8 slots, slot 7 = styles (Nil)
        Assert.Equal(8, doc.Length);
        Assert.Null(doc[7]);

        // BoxNode: [0, 8-slot array]
        var boxPair = AsArr(doc[4]);
        Assert.Equal(0UL, AsUInt(boxPair[0]));
        var box = AsArr(boxPair[1]);
        Assert.Equal(8, box.Length);
        Assert.Null(box[7]); // tooltip_node

        // NodeCommon: 13 slots
        var common = AsArr(box[0]);
        Assert.Equal(13, common.Length);
        AssertValConst(common[1], true); // visible: ValBool
        AssertValConst(common[2], 1.0);  // opacity: ValOpacity
        AssertUnitUnion(common[6], 0UL); // cursor: CursorIcon::Default

        // BoxStyle: 26 slots, DimensionVal::Px wraps ValFiniteF64
        var style = AsArr(box[1]);
        Assert.Equal(26, style.Length);
        var size = AsArr(style[6]);
        var widthArm = AsArr(size[0]);
        Assert.Equal(0UL, AsUInt(widthArm[0]));
        AssertValConst(AsArr(widthArm[1])[0], 320.0);

        // Paint: border width, corner radii, shadow offsets/blur wrap ValFiniteF64; LinearGradient has 5 slots + UserSpace
        var paint = AsArr(box[2]);
        var bg = AsArr(paint[0]);
        Assert.Equal(1UL, AsUInt(bg[0])); // FillPaint::Gradient
        var linGrad = AsArr(AsArr(bg[1])[0]);
        Assert.Equal(0UL, AsUInt(linGrad[0])); // GradientKind::Linear
        var linFields = AsArr(linGrad[1]);
        Assert.Equal(5, linFields.Length);
        AssertUnitUnion(linFields[4], 1UL); // GradientUnits::UserSpace

        var border = AsArr(paint[1]);
        AssertValConst(border[1], 2.0);
        foreach (var r in AsArr(paint[2]))
        {
            AssertValConst(r, 8.0);
        }

        var shadow = AsArr(paint[3]);
        AssertValConst(shadow[0], 1.0);
        AssertValConst(shadow[1], 2.0);
        AssertValConst(shadow[2], 4.0);

        // Children: TextNode (11 slots) and PathNode (12 slots)
        var children = AsArr(box[4]);
        var textPair = AsArr(children[0]);
        Assert.Equal(1UL, AsUInt(textPair[0]));
        var textNode = AsArr(textPair[1]);
        Assert.Equal(11, textNode.Length);
        Assert.Null(textNode[9]);  // ellipsis
        Assert.Null(textNode[10]); // spans

        var pathPair = AsArr(children[1]);
        Assert.Equal(14UL, AsUInt(pathPair[0]));
        var pathNode = AsArr(pathPair[1]);
        Assert.Equal(12, pathNode.Length);
        Assert.Null(pathNode[5]);    // legacy Stroke+Fill lowers Fill -> stroke_paint
        Assert.NotNull(pathNode[6]); // stroke
        Assert.NotNull(pathNode[7]); // stroke_paint
        Assert.NotNull(pathNode[8]); // shadow shifted to slot 8
        Assert.Null(pathNode[11]);   // tooltip_node

        var strokePaint = AsArr(pathNode[7]);
        var radGrad = AsArr(AsArr(strokePaint[1])[0]);
        Assert.Equal(1UL, AsUInt(radGrad[0])); // GradientKind::Radial
        var radFields = AsArr(radGrad[1]);
        Assert.Equal(4, radFields.Length);
        AssertUnitUnion(radFields[3], 1UL); // GradientUnits::UserSpace

        var arcPair = AsArr(AsArr(pathNode[3])[0]);
        Assert.Equal(9UL, AsUInt(arcPair[0])); // PathOp::Arc
        var arcFields = AsArr(arcPair[1]);
        Assert.Equal(6, arcFields.Length);
        AssertValConst(arcFields[4], Math.PI); // end_rad: ValFiniteF64
        AssertValConst(arcFields[5], 2.5);     // stroke_width: ValFiniteF64

        // PlaceAbsolute: HitMode.Auto, Right and Bottom InsetVal are Nil (auto)
        var absNode = ThingSurfaceBuilder.PlaceAbsolute(
            "abs-wrap",
            12.0,
            24.0,
            100.0,
            50.0,
            new ThingSurfaceBuilder.BoxSpec { Id = "abs-child" });
        var absDoc = AsArr(DecodeMsgPack(ThingSurfaceBuilder.BuildSurface("test.provider", "abs", 1, "Abs", absNode)));
        var absBox = AsArr(AsArr(absDoc[4])[1]);
        var absCommon = AsArr(absBox[0]);
        AssertUnitUnion(absCommon[5], (ulong)ThingSurfaceBuilder.HitMode.Auto);
        var absInset = AsArr(AsArr(absBox[1])[10]);
        Assert.NotNull(absInset[0]); // Top
        Assert.Null(absInset[1]);    // Right (auto)
        Assert.Null(absInset[2]);    // Bottom (auto)
        Assert.NotNull(absInset[3]); // Left
    }

    [Fact]
    public void WheelDeltaMapping_NegatesVerticalScrollSign()
    {
        var (dxUp, dyUp) = ThingOverlayPass.MapWheelDelta(new Vector2(0.5f, 1.0f));
        Assert.Equal(0.5f, dxUp);
        Assert.Equal(-1.0f, dyUp);

        var (dxDown, dyDown) = ThingOverlayPass.MapWheelDelta(new Vector2(-0.25f, -2.0f));
        Assert.Equal(-0.25f, dxDown);
        Assert.Equal(2.0f, dyDown);

        var (dxZero, dyZero) = ThingOverlayPass.MapWheelDelta(Vector2.Zero);
        Assert.Equal(0.0f, dxZero);
        Assert.Equal(0.0f, dyZero);
    }

    [Fact]
    public void ImeComposeCursorMapping_ConvertsUtf16CharIndicesToUtf8ByteOffsets()
    {
        var none = ThingOverlayPass.MapImeComposeCursor("abc", null, null);
        Assert.False(none.HasCursor);

        // "あいう" is 3 UTF-16 chars, 3 UTF-8 bytes each -> char 2 = byte 6, char 3 = byte 9.
        var cjk = ThingOverlayPass.MapImeComposeCursor("あいう", 2, 3);
        Assert.True(cjk.HasCursor);
        Assert.Equal(6u, cjk.StartByteOffset);
        Assert.Equal(9u, cjk.EndByteOffset);

        // Clamps out-of-range offsets cleanly.
        var clamped = ThingOverlayPass.MapImeComposeCursor("あいう", -1, 99);
        Assert.True(clamped.HasCursor);
        Assert.Equal(0u, clamped.StartByteOffset);
        Assert.Equal(9u, clamped.EndByteOffset);
    }

    [Fact]
    public void ThingSurfaceBuilder_ButtonSpecAndCommands_EmitThing3ContractV1MessagePack()
    {
        var root = new ThingSurfaceBuilder.BoxSpec
        {
            Id = "root-box",
            Display = ThingSurfaceBuilder.Display.Block,
            Width = 320.0,
            Height = 200.0,
        };
        var btn = new ThingSurfaceBuilder.ButtonSpec
        {
            Id = "go-btn",
            CommandId = "go",
            Enabled = true,
            Arg = "payload-arg",
        };
        btn.Content.Add(new ThingSurfaceBuilder.BoxSpec
        {
            Id = "btn-fill",
            Width = 80.0,
            Height = 30.0,
        });
        root.Children.Add(btn);

        var bytes = ThingSurfaceBuilder.BuildSurface(
            "test.provider",
            "btn",
            1,
            "Button Test",
            root,
            commands: [new ThingSurfaceBuilder.CommandDeclSpec("go", "rtd.test.go.v1")]);
        var doc = AsArr(DecodeMsgPack(bytes));

        var cmds = AsArr(doc[5]);
        Assert.Single(cmds);
        var cmd = AsArr(cmds[0]);
        Assert.Equal(4, cmd.Length);
        Assert.Equal("go", Assert.IsType<string>(cmd[0]?.Value));
        Assert.Equal("rtd.test.go.v1", Assert.IsType<string>(cmd[1]?.Value));
        Assert.Empty(AsArr(cmd[2]));
        Assert.Null(cmd[3]);

        var rootPair = AsArr(doc[4]);
        var rootChildren = AsArr(AsArr(rootPair[1])[4]);
        var btnPair = AsArr(rootChildren[0]);
        Assert.Equal(3UL, AsUInt(btnPair[0])); // Node::Button
        var btnSlots = AsArr(btnPair[1]);
        Assert.Equal(7, btnSlots.Length);
        Assert.Single(AsArr(btnSlots[1])); // content

        var cmdRef = AsArr(btnSlots[2]);
        Assert.Equal(0UL, AsUInt(cmdRef[0])); // CommandRef::Id
        Assert.Equal("go", Assert.IsType<string>(AsArr(cmdRef[1])[0]?.Value));
        AssertValConst(btnSlots[3], true); // enabled
        Assert.Null(btnSlots[4]); // active
        Assert.Null(btnSlots[5]); // tooltip_node
        var arg = AsArr(btnSlots[6]);
        Assert.Equal(0UL, AsUInt(arg[0])); // ValString::Const
        Assert.Equal("payload-arg", Assert.IsType<string>(AsArr(arg[1])[0]?.Value));
    }

    [Fact]
    public void ThingOverlayPass_OutOfBoundsDiagAndClipboardSpans_AreRejectedCleanly()
    {
        var bytes = Encoding.UTF8.GetBytes("ok-diag");
        var diagnosticsInput = new[]
        {
            new ThingDiagnostic { code = 1u, detail = new ThingSpan { off = 0u, len = (uint)bytes.Length } },
            new ThingDiagnostic { code = 2u, detail = new ThingSpan { off = 4u, len = 100u } },
            new ThingDiagnostic { code = 3u, detail = new ThingSpan { off = 0u, len = (uint)int.MaxValue + 1u } },
        };

        var diagnosticsOut = new List<string>();
        var lastOutbound = new List<byte[]>();
        var pendingOutbound = new Queue<byte[]>();
        ulong dropped = 0;
        string? pendingClipboard = null;

        ThingOverlayPass.ReadFrameViewMetadataSafe(
            bytes,
            diagnosticsInput,
            [],
            hasClipboard: true,
            clipboard: new ThingSpan { off = 3u, len = 100u },
            diagnosticsOut,
            lastOutbound,
            pendingOutbound,
            ref dropped,
            ref pendingClipboard);

        Assert.Equal(3, diagnosticsOut.Count);
        Assert.Equal("[code=1] ok-diag", diagnosticsOut[0]);
        Assert.Equal("[code=2] ", diagnosticsOut[1]);
        Assert.Equal("[code=3] ", diagnosticsOut[2]);
        Assert.Null(pendingClipboard);

        // Oversized (> int.MaxValue) clipboard span is also rejected cleanly.
        ThingOverlayPass.ReadFrameViewMetadataSafe(
            bytes,
            [],
            [],
            hasClipboard: true,
            clipboard: new ThingSpan { off = 0u, len = (uint)int.MaxValue + 1u },
            diagnosticsOut,
            lastOutbound,
            pendingOutbound,
            ref dropped,
            ref pendingClipboard);
        Assert.Null(pendingClipboard);

        // Valid clipboard span succeeds.
        ThingOverlayPass.ReadFrameViewMetadataSafe(
            bytes,
            [],
            [],
            hasClipboard: true,
            clipboard: new ThingSpan { off = 0u, len = (uint)bytes.Length },
            diagnosticsOut,
            lastOutbound,
            pendingOutbound,
            ref dropped,
            ref pendingClipboard);
        Assert.Equal("ok-diag", pendingClipboard);
    }

    [Fact]
    public void ThingOverlayPass_OutboundQueueCap_DropsOldestAndIncrementsDroppedCount()
    {
        const int extra = 5;
        int total = ThingOverlayPass.MaxPendingOutboundFrames + extra;

        var bytes = new byte[total * 4];
        var outbound = new ThingSpan[total];
        for (int i = 0; i < total; i++)
        {
            uint off = (uint)(i * 4);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan((int)off, 4), i);
            outbound[i] = new ThingSpan { off = off, len = 4u };
        }

        var diagnosticsOut = new List<string>();
        var lastOutbound = new List<byte[]>();
        var pendingOutbound = new Queue<byte[]>();
        ulong dropped = 0;
        string? pendingClipboard = null;

        ThingOverlayPass.ReadFrameViewMetadataSafe(
            bytes,
            [],
            outbound,
            hasClipboard: false,
            clipboard: default,
            diagnosticsOut,
            lastOutbound,
            pendingOutbound,
            ref dropped,
            ref pendingClipboard);

        Assert.Equal(ThingOverlayPass.MaxPendingOutboundFrames, pendingOutbound.Count);
        Assert.Equal((ulong)extra, dropped);
        Assert.Equal(extra, BinaryPrimitives.ReadInt32LittleEndian(pendingOutbound.Peek()));
        Assert.Equal(total - 1, BinaryPrimitives.ReadInt32LittleEndian(pendingOutbound.Last()));
    }

    private static MsgNode?[] AsArr(MsgNode? node)
    {
        Assert.NotNull(node);
        return Assert.IsType<MsgNode?[]>(node.Value);
    }

    private static ulong AsUInt(MsgNode? node)
    {
        Assert.NotNull(node);
        return Assert.IsType<ulong>(node.Value);
    }

    private static double AsDouble(MsgNode? node)
    {
        Assert.NotNull(node);
        return Assert.IsType<double>(node.Value);
    }

    private static bool AsBool(MsgNode? node)
    {
        Assert.NotNull(node);
        return Assert.IsType<bool>(node.Value);
    }

    private static void AssertUnitUnion(MsgNode? node, ulong expectedArm)
    {
        var arr = AsArr(node);
        Assert.Equal(expectedArm, AsUInt(arr[0]));
        Assert.Empty(AsArr(arr[1]));
    }

    private static void AssertValConst(MsgNode? node, double expected)
    {
        var arr = AsArr(node);
        Assert.Equal(0UL, AsUInt(arr[0]));
        var inner = AsArr(arr[1]);
        Assert.Single(inner);
        Assert.Equal(expected, AsDouble(inner[0]), 6);
    }

    private static void AssertValConst(MsgNode? node, bool expected)
    {
        var arr = AsArr(node);
        Assert.Equal(0UL, AsUInt(arr[0]));
        var inner = AsArr(arr[1]);
        Assert.Single(inner);
        Assert.Equal(expected, AsBool(inner[0]));
    }

    private sealed class MsgNode(object? value)
    {
        public object? Value { get; } = value;
    }

    private static MsgNode? DecodeMsgPack(byte[] data)
    {
        var offset = 0;
        var node = ReadNode(data, ref offset);
        Assert.Equal(data.Length, offset);
        return node;
    }

    private static MsgNode? ReadNode(byte[] data, ref int offset)
    {
        var tag = data[offset++];
        if (tag <= 0x7F) return new MsgNode((ulong)tag);
        if (tag >= 0x90 && tag <= 0x9F) return ReadArray(data, ref offset, tag & 0x0F);
        if (tag >= 0xA0 && tag <= 0xBF) return ReadString(data, ref offset, tag & 0x1F);
        return tag switch
        {
            0xC0 => null,
            0xC2 => new MsgNode(false),
            0xC3 => new MsgNode(true),
            0xCB => ReadDouble(data, ref offset),
            0xCC => new MsgNode((ulong)data[offset++]),
            0xCD => ReadUInt16(data, ref offset),
            0xCE => ReadUInt32(data, ref offset),
            0xD3 => ReadInt64(data, ref offset),
            0xD9 => ReadString(data, ref offset, data[offset++]),
            0xDA => ReadString(data, ref offset, ReadU16Len(data, ref offset)),
            0xDC => ReadArray(data, ref offset, ReadU16Len(data, ref offset)),
            0xDD => ReadArray(data, ref offset, checked((int)ReadU32Len(data, ref offset))),
            _ => throw new NotSupportedException($"Unexpected MessagePack tag 0x{tag:X2} at {offset - 1}"),
        };
    }

    private static MsgNode ReadArray(byte[] data, ref int offset, int count)
    {
        var items = new MsgNode?[count];
        for (var i = 0; i < count; i++) items[i] = ReadNode(data, ref offset);
        return new MsgNode(items);
    }

    private static MsgNode ReadString(byte[] data, ref int offset, int len)
    {
        var s = Encoding.UTF8.GetString(data, offset, len);
        offset += len;
        return new MsgNode(s);
    }

    private static MsgNode ReadDouble(byte[] data, ref int offset)
    {
        var v = BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(offset, 8));
        offset += 8;
        return new MsgNode(v);
    }

    private static MsgNode ReadUInt16(byte[] data, ref int offset) => new((ulong)ReadU16Len(data, ref offset));
    private static MsgNode ReadUInt32(byte[] data, ref int offset) => new((ulong)ReadU32Len(data, ref offset));

    private static MsgNode ReadInt64(byte[] data, ref int offset)
    {
        var v = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(offset, 8));
        offset += 8;
        return new MsgNode(v);
    }

    private static int ReadU16Len(byte[] data, ref int offset)
    {
        var v = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));
        offset += 2;
        return v;
    }

    private static uint ReadU32Len(byte[] data, ref int offset)
    {
        var v = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
        offset += 4;
        return v;
    }
}
