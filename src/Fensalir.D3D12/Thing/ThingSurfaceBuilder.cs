using System.Buffers.Binary;
using System.Text;

namespace Fensalir.D3D12.Thing;

/// <summary>
/// Canonical MessagePack builder for Thing 3.0 <c>gamecult.thing3.surface</c> (v1) and
/// <c>gamecult.thing3.asset_catalog</c> (v1) documents matching <c>contracts/thing3/thing.cult.ron</c>.
/// </summary>
public sealed class ThingSurfaceBuilder
{
    public const string SurfaceSchema = "gamecult.thing3.surface";
    public const string AssetCatalogSchema = "gamecult.thing3.asset_catalog";

    public enum DimensionKind : uint
    {
        Px = 0,
        Percent = 1,
        Fr = 2,
        Auto = 3,
        Content = 4,
    }

    public enum Display : uint
    {
        Flex = 0,
        Grid = 1,
        Block = 2,
    }

    public enum Direction : uint
    {
        Row = 0,
        Column = 1,
        RowReverse = 2,
        ColumnReverse = 3,
    }

    public enum Position : uint
    {
        Relative = 0,
        Absolute = 1,
    }

    public enum Align : uint
    {
        Auto = 0,
        Start = 1,
        End = 2,
        Center = 3,
        Stretch = 4,
    }

    public enum Role : uint
    {
        Group = 0,
        Region = 1,
        List = 2,
        ListItem = 3,
        Heading = 4,
        Dialog = 5,
        Toolbar = 6,
    }

    public enum StrokeCap : uint
    {
        Butt = 0,
        Square = 1,
        Round = 2,
    }

    public enum StrokeJoin : uint
    {
        Miter = 0,
        Round = 1,
        Bevel = 2,
    }

    public enum HitMode : uint
    {
        Auto = 0,
        Ignore = 1,
        DropTarget = 2,
    }

    public enum ImageFit : uint
    {
        Contain = 0,
        Cover = 1,
        Fill = 2,
        Unscaled = 3,
    }

    public readonly record struct ColorRef
    {
        public string? Token { get; }
        public ThingRgba Rgba { get; }
        public bool IsToken => Token is not null;

        private ColorRef(string? token, ThingRgba rgba)
        {
            Token = token;
            Rgba = rgba;
        }

        public static ColorRef FromToken(string token) => new(token, default);
        public static ColorRef FromRgba(byte r, byte g, byte b, byte a = 255) => new(null, new ThingRgba(r, g, b, a));
        public static ColorRef FromRgba(ThingRgba rgba) => new(null, rgba);
    }

    public readonly record struct GradientStop(double Offset, ColorRef Color);

    public sealed class FillPaint
    {
        public ColorRef? SolidColor { get; private init; }
        public bool IsRadial { get; private init; }
        public double X0 { get; private init; }
        public double Y0 { get; private init; }
        public double X1 { get; private init; }
        public double Y1 { get; private init; }
        public double Radius { get; private init; }
        public IReadOnlyList<GradientStop> Stops { get; private init; } = [];

        public static FillPaint Solid(byte r, byte g, byte b, byte a = 255) =>
            new() { SolidColor = ColorRef.FromRgba(r, g, b, a) };

        public static FillPaint Solid(ColorRef color) =>
            new() { SolidColor = color };

        public static FillPaint LinearGradient(double startX, double startY, double endX, double endY, params GradientStop[] stops) =>
            new()
            {
                IsRadial = false,
                X0 = startX,
                Y0 = startY,
                X1 = endX,
                Y1 = endY,
                Stops = stops,
            };

        public static FillPaint RadialGradient(double cx, double cy, double radius, params GradientStop[] stops) =>
            new()
            {
                IsRadial = true,
                X0 = cx,
                Y0 = cy,
                Radius = radius,
                Stops = stops,
            };
    }

    public readonly record struct BorderSpec(FillPaint Fill, double Width);

    public readonly record struct CornerRadii(double Tl, double Tr, double Br, double Bl)
    {
        public static CornerRadii Zero => new(0, 0, 0, 0);
        public static CornerRadii Uniform(double r) => new(r, r, r, r);
    }

    public readonly record struct DropShadowSpec(double OffsetX, double OffsetY, double BlurPx, ColorRef Color);

    public readonly record struct StrokeStyleSpec(
        double Width,
        StrokeCap Cap = StrokeCap.Butt,
        StrokeJoin Join = StrokeJoin.Miter,
        double MiterLimit = 4.0);

    public readonly record struct Edges(double Top, double Right, double Bottom, double Left)
    {
        public static Edges Zero => new(0, 0, 0, 0);
        public static Edges Uniform(double v) => new(v, v, v, v);
    }

    public readonly record struct InsetSpec(double? Top = null, double? Right = null, double? Bottom = null, double? Left = null)
    {
        public static InsetSpec Auto => default;
        public static implicit operator InsetSpec(Edges e) => new(e.Top, e.Right, e.Bottom, e.Left);
    }

    public readonly record struct AssetEntrySpec(string Id, string MediaType, string Uri, int Width, int Height);

    public readonly record struct PathOp
    {
        public uint Arm { get; }
        public double A { get; }
        public double B { get; }
        public double C { get; }
        public double D { get; }
        public double E { get; }
        public double F { get; }
        public double? OptionalWidth { get; }
        public StrokeCap Cap { get; }
        public CornerRadii Radii { get; }

        private PathOp(
            uint arm,
            double a = 0, double b = 0, double c = 0, double d = 0, double e = 0, double f = 0,
            double? optionalWidth = null,
            StrokeCap cap = StrokeCap.Butt,
            CornerRadii radii = default)
        {
            Arm = arm;
            A = a; B = b; C = c; D = d; E = e; F = f;
            OptionalWidth = optionalWidth;
            Cap = cap;
            Radii = radii;
        }

        public static PathOp MoveTo(double x, double y) => new(0, x, y);
        public static PathOp LineTo(double x, double y) => new(1, x, y);
        public static PathOp QuadTo(double cx, double cy, double x, double y) => new(2, cx, cy, x, y);
        public static PathOp CubicTo(double c1x, double c1y, double c2x, double c2y, double x, double y) => new(3, c1x, c1y, c2x, c2y, x, y);
        public static PathOp Close() => new(4);

        /// <summary>Pre-expanded line segment. Note: thing-core requires <see cref="StrokeCap.Butt"/> or <see cref="StrokeCap.Square"/>.</summary>
        public static PathOp Line(double x0, double y0, double w0, double x1, double y1, double w1, StrokeCap cap = StrokeCap.Butt) =>
            new(5, x0, y0, w0, x1, y1, w1, cap: cap == StrokeCap.Round ? StrokeCap.Butt : cap);

        public static PathOp Rect(double x, double y, double w, double h, double? strokeWidth = null) =>
            new(6, x, y, w, h, optionalWidth: strokeWidth);

        public static PathOp Circle(double cx, double cy, double r, double? strokeWidth = null) =>
            new(7, cx, cy, r, optionalWidth: strokeWidth);

        public static PathOp RoundedRect(double x, double y, double w, double h, CornerRadii radii, double? strokeWidth = null) =>
            new(8, x, y, w, h, optionalWidth: strokeWidth, radii: radii);

        public static PathOp Arc(double cx, double cy, double radius, double startRad, double endRad, double strokeWidth) =>
            new(9, cx, cy, radius, startRad, endRad, strokeWidth);
    }

    public abstract class NodeSpec
    {
        public string Id { get; init; } = string.Empty;
        public HitMode HitMode { get; init; } = HitMode.Auto;
    }

    public sealed class BoxSpec : NodeSpec
    {
        public Display Display { get; init; } = Display.Flex;
        public Direction Direction { get; init; } = Direction.Column;
        public Position Position { get; init; } = Position.Relative;
        public double? Width { get; init; }
        public double? Height { get; init; }
        public double Gap { get; init; }
        public Edges Padding { get; init; } = Edges.Zero;
        public Edges Margin { get; init; } = Edges.Zero;
        public InsetSpec Inset { get; init; } = InsetSpec.Auto;
        public Align AlignItems { get; init; } = Align.Auto;
        public Align JustifyContent { get; init; } = Align.Auto;
        public FillPaint? Background { get; init; }
        public BorderSpec? Border { get; init; }
        public CornerRadii Radii { get; init; } = CornerRadii.Zero;
        public DropShadowSpec? Shadow { get; init; }
        public Role Role { get; init; } = Role.Region;
        public List<NodeSpec> Children { get; } = [];
    }

    public sealed class TextSpec : NodeSpec
    {
        public string Text { get; init; } = string.Empty;
        public string StyleToken { get; init; } = "body";
        public bool Wrap { get; init; }
    }

    public sealed class PathSpec : NodeSpec
    {
        public double Width { get; init; }
        public double Height { get; init; }
        public List<PathOp> Ops { get; } = [];
        public FillPaint? Fill { get; init; }
        public StrokeStyleSpec? Stroke { get; init; }
        public FillPaint? StrokePaint { get; init; }
        public DropShadowSpec? Shadow { get; init; }
    }

    public sealed class ImageSpec : NodeSpec
    {
        public string Catalog { get; init; } = string.Empty;
        public string Asset { get; init; } = string.Empty;
        public ImageFit Fit { get; init; } = ImageFit.Contain;
        public string Alt { get; init; } = string.Empty;
    }

    public sealed class EmbedSpec : NodeSpec
    {
        public string SlotKind { get; init; } = string.Empty;
        public string SlotId { get; init; } = string.Empty;
        public double Width { get; init; }
        public double Height { get; init; }
    }

    public sealed class ButtonSpec : NodeSpec
    {
        public string CommandId { get; init; } = string.Empty;
        public bool Enabled { get; init; } = true;
        public bool? Active { get; init; }
        public string? Arg { get; init; }
        public List<NodeSpec> Content { get; } = [];
    }

    public readonly record struct CommandDeclSpec(
        string Id,
        string PayloadSchema,
        IReadOnlyList<string>? Captures = null,
        string? Confirm = null);

    /// <summary>
    /// Helper for building a standard Fensalir HUD card surface document (Thing 3.0).
    /// </summary>
    public static byte[] BuildHudSurface(
        string providerId,
        string label,
        long version,
        string title,
        IReadOnlyList<string> lines,
        double cardWidth = 620.0,
        double cardHeight = 70.0,
        double margin = 16.0,
        double padding = 12.0,
        double gap = 4.0,
        double borderWidth = 1.5,
        double cornerRadius = 6.0,
        string borderToken = "hud.border",
        string styleToken = "body",
        ThingRgba? gradStart = null,
        ThingRgba? gradEnd = null)
    {
        var c0 = gradStart ?? new ThingRgba(12, 16, 24, 218);
        var c1 = gradEnd ?? new ThingRgba(28, 34, 46, 198);

        var root = new BoxSpec
        {
            Id = "hud-card",
            HitMode = HitMode.Ignore,
            Display = Display.Flex,
            Direction = Direction.Column,
            Gap = gap,
            Padding = Edges.Uniform(padding),
            Margin = Edges.Uniform(margin),
            Background = FillPaint.LinearGradient(
                0.0, 0.0, cardWidth, cardHeight,
                new GradientStop(0.0, ColorRef.FromRgba(c0)),
                new GradientStop(1.0, ColorRef.FromRgba(c1))),
            Border = new BorderSpec(FillPaint.Solid(ColorRef.FromToken(borderToken)), borderWidth),
            Radii = CornerRadii.Uniform(cornerRadius),
            Role = Role.Region,
        };

        for (var i = 0; i < lines.Count; i++)
        {
            root.Children.Add(new TextSpec
            {
                Id = i == 0 ? "hud-title" : $"hud-line-{i}",
                Text = lines[i],
                StyleToken = styleToken,
            });
        }

        return BuildSurface(providerId, label, version, title, root);
    }

    public static byte[] BuildSurface(
        string providerId,
        string label,
        long version,
        string title,
        NodeSpec root,
        IReadOnlyList<CommandDeclSpec>? commands = null)
    {
        var w = new MsgPackWriter();
        // SurfaceDocument (8 slots)
        w.Array(8);
        w.Str(providerId);
        w.Str(label);
        w.Int(version);
        w.Str(title);
        WriteNode(w, root);
        if (commands is { Count: > 0 })
        {
            w.Array(commands.Count);
            foreach (var cmd in commands)
            {
                // CommandDecl (4 slots)
                w.Array(4);
                w.Str(cmd.Id);
                w.Str(cmd.PayloadSchema);
                if (cmd.Captures is { Count: > 0 } caps)
                {
                    w.Array(caps.Count);
                    foreach (var cap in caps)
                    {
                        w.Str(cap);
                    }
                }
                else
                {
                    w.Array(0);
                }

                if (cmd.Confirm is not null) w.Str(cmd.Confirm); else w.Nil();
            }
        }
        else
        {
            w.Array(0); // commands
        }
        w.Array(0); // shortcuts
        w.Nil();    // styles
        return w.ToArray();
    }

    public static byte[] BuildAssetCatalog(
        string providerId,
        string catalogId,
        long version,
        IReadOnlyList<AssetEntrySpec> assets)
    {
        var w = new MsgPackWriter();
        // AssetCatalog (4 slots)
        w.Array(4);
        w.Str(providerId);
        w.Str(catalogId);
        w.Int(version);
        w.Array(assets.Count);
        foreach (var entry in assets)
        {
            // AssetEntry (5 slots)
            w.Array(5);
            w.Str(entry.Id);
            w.Str(entry.MediaType);
            w.Str(entry.Uri);
            w.Int(entry.Width);
            w.Int(entry.Height);
        }

        return w.ToArray();
    }

    /// <summary>
    /// Wraps a node in an absolutely-positioned <see cref="BoxSpec"/> anchored at <c>(left, top)</c>.
    /// </summary>
    public static BoxSpec PlaceAbsolute(string id, double left, double top, double width, double height, NodeSpec child)
    {
        var box = new BoxSpec
        {
            Id = id,
            HitMode = HitMode.Auto,
            Display = Display.Block,
            Position = Position.Absolute,
            Width = width,
            Height = height,
            Inset = new InsetSpec(Top: top, Left: left),
            Role = Role.Group,
        };
        box.Children.Add(child);
        return box;
    }

    private static void WriteNode(MsgPackWriter w, NodeSpec node)
    {
        switch (node)
        {
            case BoxSpec b:
                WriteBoxNode(w, b);
                break;
            case TextSpec t:
                WriteTextNode(w, t);
                break;
            case ImageSpec img:
                WriteImageNode(w, img);
                break;
            case ButtonSpec btn:
                WriteButtonNode(w, btn);
                break;
            case EmbedSpec emb:
                WriteEmbedNode(w, emb);
                break;
            case PathSpec p:
                WritePathNode(w, p);
                break;
            default:
                throw new NotSupportedException($"Unsupported Thing node spec: {node.GetType().Name}");
        }
    }

    private static void WriteCommon(MsgPackWriter w, NodeSpec node)
    {
        // NodeCommon (13 slots)
        w.Array(13);
        w.Str(node.Id);
        WriteBoolLiteral(w, true);               // visible: ValBool
        WriteValFiniteF64(w, 1.0);               // opacity: ValOpacity
        w.Nil();                                 // a11y_label
        w.Nil();                                 // tooltip
        WriteUnitUnion(w, (uint)node.HitMode);   // hit_mode
        WriteUnitUnion(w, 0u);                   // cursor: CursorIcon::Default
        w.Nil();                                 // states
        w.Nil();                                 // translate
        w.Nil();                                 // z_order
        w.Nil();                                 // drag
        w.Nil();                                 // selected
        w.Nil();                                 // style_class
    }

    private static void WriteBoxNode(MsgPackWriter w, BoxSpec b)
    {
        w.Array(2);
        w.UInt(0); // Node::Box
        w.Array(8);
        WriteCommon(w, b);
        WriteBoxStyle(w, b);
        WritePaint(w, b.Background, b.Border, b.Radii, b.Shadow);
        WriteUnitUnion(w, (uint)b.Role);
        w.Array(b.Children.Count);
        foreach (var child in b.Children)
        {
            WriteNode(w, child);
        }
        w.Nil(); // on_pointer
        w.Nil(); // on_wheel
        w.Nil(); // tooltip_node
    }

    private static void WriteTextNode(MsgPackWriter w, TextSpec t)
    {
        w.Array(2);
        w.UInt(1); // Node::Text
        w.Array(11);
        WriteCommon(w, t);
        w.Array(2); w.UInt(0); w.Array(1); w.Str(t.Text); // ValString::Const
        w.Str(t.StyleToken);
        w.Bool(t.Wrap);
        w.Nil(); // max_lines
        w.Bool(false); // selectable
        w.Array(0); // axes
        w.Array(0); // features
        w.Nil(); // palette
        w.Nil(); // ellipsis
        w.Nil(); // spans
    }

    private static void WriteImageNode(MsgPackWriter w, ImageSpec img)
    {
        w.Array(2);
        w.UInt(2); // Node::Image
        w.Array(6);
        WriteCommon(w, img);
        w.Str(img.Catalog);
        w.Str(img.Asset);
        WriteUnitUnion(w, (uint)img.Fit);
        w.Array(2); w.UInt(0); w.Array(1); w.Str(img.Alt); // ValString::Const
        w.Nil(); // tooltip_node
    }

    private static void WriteButtonNode(MsgPackWriter w, ButtonSpec btn)
    {
        w.Array(2);
        w.UInt(3); // Node::Button
        w.Array(7);
        WriteCommon(w, btn);
        w.Array(btn.Content.Count);
        foreach (var child in btn.Content)
        {
            WriteNode(w, child);
        }
        w.Array(2); w.UInt(0); w.Array(1); w.Str(btn.CommandId); // CommandRef::Id(CommandIdRef)
        WriteBoolLiteral(w, btn.Enabled);
        if (btn.Active is { } active) WriteBoolLiteral(w, active); else w.Nil();
        w.Nil(); // tooltip_node
        if (btn.Arg is not null)
        {
            w.Array(2); w.UInt(0); w.Array(1); w.Str(btn.Arg); // ValString::Const
        }
        else
        {
            w.Nil();
        }
    }

    private static void WriteEmbedNode(MsgPackWriter w, EmbedSpec emb)
    {
        w.Array(2);
        w.UInt(11); // Node::Embed
        w.Array(5);
        WriteCommon(w, emb);
        w.Str(emb.SlotKind);
        w.Str(emb.SlotId);
        w.Double(emb.Width);
        w.Double(emb.Height);
    }

    private static void WritePathNode(MsgPackWriter w, PathSpec p)
    {
        // When Stroke is provided without an explicit StrokePaint, treat Fill as the stroke paint
        // so Thing 2.1 stroked polyline specs emit a valid Thing 3.0 PathNode with 0 diagnostics.
        var fill = p.Stroke is not null && p.StrokePaint is null ? null : p.Fill;
        var strokePaint = p.Stroke is not null ? (p.StrokePaint ?? p.Fill) : p.StrokePaint;

        w.Array(2);
        w.UInt(14); // Node::Path
        w.Array(12);
        WriteCommon(w, p);
        w.Double(p.Width);
        w.Double(p.Height);
        w.Array(p.Ops.Count);
        foreach (var op in p.Ops)
        {
            WritePathOp(w, op);
        }
        w.Nil(); // cache_key
        if (fill is not null) WriteFillPaint(w, fill); else w.Nil();
        if (p.Stroke is { } s)
        {
            w.Array(4);
            w.Double(s.Width);
            WriteUnitUnion(w, (uint)s.Cap);
            WriteUnitUnion(w, (uint)s.Join);
            w.Double(s.MiterLimit);
        }
        else
        {
            w.Nil();
        }
        if (strokePaint is not null) WriteFillPaint(w, strokePaint); else w.Nil();
        if (p.Shadow is { } sh) WriteDropShadow(w, sh); else w.Nil();
        w.Nil(); // on_pointer
        w.Nil(); // on_wheel
        w.Nil(); // tooltip_node
    }

    private static void WritePathOp(MsgPackWriter w, PathOp op)
    {
        w.Array(2);
        w.UInt(op.Arm);
        switch (op.Arm)
        {
            case 0: // MoveTo(x, y)
            case 1: // LineTo(x, y)
                w.Array(2);
                w.Double(op.A);
                w.Double(op.B);
                break;
            case 2: // QuadTo(cx, cy, x, y)
                w.Array(4);
                w.Double(op.A);
                w.Double(op.B);
                w.Double(op.C);
                w.Double(op.D);
                break;
            case 3: // CubicTo(c1x, c1y, c2x, c2y, x, y)
                w.Array(6);
                w.Double(op.A);
                w.Double(op.B);
                w.Double(op.C);
                w.Double(op.D);
                w.Double(op.E);
                w.Double(op.F);
                break;
            case 4: // Close
                w.Array(0);
                break;
            case 5: // Line(x0, y0, w0, x1, y1, w1, cap)
                w.Array(7);
                w.Double(op.A);
                w.Double(op.B);
                w.Double(op.C);
                w.Double(op.D);
                w.Double(op.E);
                w.Double(op.F);
                WriteUnitUnion(w, (uint)op.Cap);
                break;
            case 6: // Rect(x, y, w, h, stroke_width)
                w.Array(5);
                w.Double(op.A);
                w.Double(op.B);
                w.Double(op.C);
                w.Double(op.D);
                if (op.OptionalWidth is { } rw) w.Double(rw); else w.Nil();
                break;
            case 7: // Circle(cx, cy, r, stroke_width)
                w.Array(4);
                w.Double(op.A);
                w.Double(op.B);
                w.Double(op.C);
                if (op.OptionalWidth is { } cw) w.Double(cw); else w.Nil();
                break;
            case 8: // RoundedRect(x, y, w, h, radii, stroke_width)
                w.Array(6);
                w.Double(op.A);
                w.Double(op.B);
                w.Double(op.C);
                w.Double(op.D);
                WriteRadii(w, op.Radii);
                if (op.OptionalWidth is { } rrw) w.Double(rrw); else w.Nil();
                break;
            case 9: // Arc(cx, cy, radius, start_rad, end_rad, stroke_width)
                w.Array(6);
                w.Double(op.A);
                w.Double(op.B);
                w.Double(op.C);
                w.Double(op.D);
                WriteValFiniteF64(w, op.E);
                WriteValFiniteF64(w, op.F);
                break;
            default:
                throw new NotSupportedException($"Unknown PathOp arm {op.Arm}");
        }
    }

    private static void WriteBoxStyle(MsgPackWriter w, BoxSpec b)
    {
        // BoxStyle (26 slots)
        w.Array(26);
        WriteUnitUnion(w, (uint)b.Display);
        WriteUnitUnion(w, (uint)b.Direction);
        WriteUnitUnion(w, 0); // Wrap::NoWrap
        WriteSize2(w, b.Gap, b.Gap);
        WriteEdges(w, b.Padding);
        WriteEdges(w, b.Margin);
        WriteOptSize2(w, b.Width, b.Height);
        WriteOptSize2(w, null, null); // min_size
        WriteOptSize2(w, null, null); // max_size
        WriteUnitUnion(w, (uint)b.Position);
        w.Array(4);
        WriteOptDimPx(w, b.Inset.Top);
        WriteOptDimPx(w, b.Inset.Right);
        WriteOptDimPx(w, b.Inset.Bottom);
        WriteOptDimPx(w, b.Inset.Left);
        WriteUnitUnion(w, 0); // Overflow::Visible
        WriteUnitUnion(w, (uint)b.AlignItems);
        WriteUnitUnion(w, 0); // align_self: Auto
        WriteUnitUnion(w, 0); // align_content: Auto
        WriteUnitUnion(w, (uint)b.JustifyContent);
        w.Double(0.0); // grow
        w.Double(0.0); // shrink
        WriteDimAuto(w); // basis
        w.Array(0); // grid_columns
        w.Array(0); // grid_rows
        WriteUnitUnion(w, 0); // GridAutoFlow::Row
        WriteDimAuto(w); // grid_auto_rows
        WriteDimAuto(w); // grid_auto_fill_min
        w.UInt(0); // grid_column_span
        w.UInt(0); // grid_row_span
    }

    private static void WritePaint(MsgPackWriter w, FillPaint? bg, BorderSpec? border, CornerRadii radii, DropShadowSpec? shadow)
    {
        w.Array(4);
        if (bg is not null) WriteFillPaint(w, bg); else w.Nil();
        if (border is { } bd)
        {
            w.Array(2);
            WriteFillPaint(w, bd.Fill);
            WriteValFiniteF64(w, bd.Width);
        }
        else
        {
            w.Nil();
        }
        WriteRadii(w, radii);
        if (shadow is { } sh) WriteDropShadow(w, sh); else w.Nil();
    }

    private static void WriteFillPaint(MsgPackWriter w, FillPaint fill)
    {
        if (fill.SolidColor is { } solid)
        {
            w.Array(2);
            w.UInt(0); // FillPaint::Solid
            w.Array(1);
            WriteColorRef(w, solid);
            return;
        }

        w.Array(2);
        w.UInt(1); // FillPaint::Gradient
        w.Array(2);
        if (fill.IsRadial)
        {
            w.Array(2);
            w.UInt(1); // GradientKind::Radial
            w.Array(4);
            w.Double(fill.X0);
            w.Double(fill.Y0);
            w.Double(fill.Radius);
            WriteUnitUnion(w, 1u); // GradientUnits::UserSpace
        }
        else
        {
            w.Array(2);
            w.UInt(0); // GradientKind::Linear
            w.Array(5);
            w.Double(fill.X0);
            w.Double(fill.Y0);
            w.Double(fill.X1);
            w.Double(fill.Y1);
            WriteUnitUnion(w, 1u); // GradientUnits::UserSpace
        }

        w.Array(fill.Stops.Count);
        foreach (var stop in fill.Stops)
        {
            w.Array(2);
            w.Double(stop.Offset);
            WriteColorRef(w, stop.Color);
        }
    }

    private static void WriteColorRef(MsgPackWriter w, ColorRef color)
    {
        if (color.IsToken)
        {
            w.Array(2);
            w.UInt(0); // ColorRef::Token
            w.Array(1);
            w.Str(color.Token!);
        }
        else
        {
            w.Array(2);
            w.UInt(1); // ColorRef::Rgba
            w.Array(4);
            w.UInt(color.Rgba.r);
            w.UInt(color.Rgba.g);
            w.UInt(color.Rgba.b);
            w.UInt(color.Rgba.a);
        }
    }

    private static void WriteDropShadow(MsgPackWriter w, DropShadowSpec sh)
    {
        w.Array(4);
        WriteValFiniteF64(w, sh.OffsetX);
        WriteValFiniteF64(w, sh.OffsetY);
        WriteValFiniteF64(w, sh.BlurPx);
        WriteColorRef(w, sh.Color);
    }

    private static void WriteRadii(MsgPackWriter w, CornerRadii r)
    {
        w.Array(4);
        WriteValFiniteF64(w, r.Tl);
        WriteValFiniteF64(w, r.Tr);
        WriteValFiniteF64(w, r.Br);
        WriteValFiniteF64(w, r.Bl);
    }

    private static void WriteValFiniteF64(MsgPackWriter w, double v)
    {
        if (!double.IsFinite(v))
        {
            throw new ArgumentOutOfRangeException(nameof(v), v, "ValFiniteF64 requires a finite double value.");
        }
        w.Array(2);
        w.UInt(0);
        w.Array(1);
        w.Double(v);
    }

    private static void WriteDimPx(MsgPackWriter w, double px)
    {
        w.Array(2);
        w.UInt((uint)DimensionKind.Px);
        w.Array(1);
        WriteValFiniteF64(w, px);
    }

    private static void WriteOptDimPx(MsgPackWriter w, double? px)
    {
        if (px.HasValue)
        {
            WriteDimPx(w, px.Value);
        }
        else
        {
            w.Nil();
        }
    }

    private static void WriteDimAuto(MsgPackWriter w)
    {
        w.Array(2);
        w.UInt((uint)DimensionKind.Auto);
        w.Array(0);
    }

    private static void WriteSize2(MsgPackWriter w, double cw, double ch)
    {
        w.Array(2);
        WriteDimPx(w, cw);
        WriteDimPx(w, ch);
    }

    private static void WriteOptSize2(MsgPackWriter w, double? cw, double? ch)
    {
        w.Array(2);
        if (cw.HasValue) WriteDimPx(w, cw.Value); else WriteDimAuto(w);
        if (ch.HasValue) WriteDimPx(w, ch.Value); else WriteDimAuto(w);
    }

    private static void WriteEdges(MsgPackWriter w, Edges e)
    {
        w.Array(4);
        WriteDimPx(w, e.Top);
        WriteDimPx(w, e.Right);
        WriteDimPx(w, e.Bottom);
        WriteDimPx(w, e.Left);
    }

    private static void WriteBoolLiteral(MsgPackWriter w, bool v)
    {
        w.Array(2);
        w.UInt(0);
        w.Array(1);
        w.Bool(v);
    }

    private static void WriteUnitUnion(MsgPackWriter w, uint arm)
    {
        w.Array(2);
        w.UInt(arm);
        w.Array(0);
    }

    internal sealed class MsgPackWriter
    {
        private readonly List<byte> buf = new(4096);

        public void Nil() => buf.Add(0xC0);
        public void Bool(bool v) => buf.Add(v ? (byte)0xC3 : (byte)0xC2);

        public void UInt(ulong v)
        {
            if (v <= 0x7F) buf.Add((byte)v);
            else if (v <= 0xFF) { buf.Add(0xCC); buf.Add((byte)v); }
            else if (v <= 0xFFFF) { buf.Add(0xCD); WriteU16((ushort)v); }
            else if (v <= 0xFFFF_FFFFUL) { buf.Add(0xCE); WriteU32((uint)v); }
            else { buf.Add(0xCF); WriteU64(v); }
        }

        public void Int(long v)
        {
            if (v >= 0) UInt((ulong)v);
            else { buf.Add(0xD3); WriteI64(v); }
        }

        public void Double(double v)
        {
            buf.Add(0xCB);
            Span<byte> tmp = stackalloc byte[8];
            BinaryPrimitives.WriteDoubleBigEndian(tmp, v);
            buf.AddRange(tmp);
        }

        public void Str(string s)
        {
            ArgumentNullException.ThrowIfNull(s);
            var bytes = Encoding.UTF8.GetBytes(s);
            if (bytes.Length <= 31) buf.Add((byte)(0xA0 | bytes.Length));
            else if (bytes.Length <= 255) { buf.Add(0xD9); buf.Add((byte)bytes.Length); }
            else if (bytes.Length <= 0xFFFF) { buf.Add(0xDA); WriteU16((ushort)bytes.Length); }
            else { buf.Add(0xDB); WriteU32((uint)bytes.Length); }
            buf.AddRange(bytes);
        }

        public void Array(int count)
        {
            if (count <= 15) buf.Add((byte)(0x90 | count));
            else if (count <= 0xFFFF) { buf.Add(0xDC); WriteU16((ushort)count); }
            else { buf.Add(0xDD); WriteU32((uint)count); }
        }

        private void WriteU16(ushort v) { Span<byte> t = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(t, v); buf.AddRange(t); }
        private void WriteU32(uint v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(t, v); buf.AddRange(t); }
        private void WriteU64(ulong v) { Span<byte> t = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(t, v); buf.AddRange(t); }
        private void WriteI64(long v) { Span<byte> t = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(t, v); buf.AddRange(t); }
        public byte[] ToArray() => buf.ToArray();
    }
}
