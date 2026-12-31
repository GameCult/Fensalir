namespace Fensalir.D3D12.Thing;

using static Fensalir.D3D12.Thing.ThingSurfaceBuilder;

/// <summary>
/// Builds a responsive, resolution-independent Thing 2.1 vector art splash screen for Fensalir
/// (Frigga's Hall of the Fens): obsidian night sky, central crystalline diamond cathedral spire,
/// symmetrical beveled cyan-to-magenta monoliths with etched vector rune staves, shimmering
/// marsh water reflections, cubic-Bézier foreground reeds, and HarfBuzz 15.2.0 typography.
/// </summary>
public static class FensalirSplashScreen
{
    public const string ProviderId = "fensalir.splash";
    public const string SurfaceLabel = "splash";
    public const string SurfaceKey = "thing:surface:fensalir.splash.splash";

    public static void ConfigureTheme(ThingOverlayPass thingPass)
    {
        var fontId = thingPass.PrimaryFontId;
        thingPass.SetTheme(
            colors:
            [
                ("splash.title", new ThingRgba(234, 248, 255, 245)),
                ("splash.status", new ThingRgba(162, 206, 228, 220)),
            ],
            styles:
            [
                new ThingOverlayPass.ThingThemeStyleSpec(
                    Name: "splash.title",
                    Color: new ThingRgba(236, 248, 255, 248),
                    Size: 28.0f,
                    FontId: fontId,
                    Bold: true,
                    Shadow: new ThingDropShadow { offset_x = 0f, offset_y = 2f, blur_px = 8f, color = new ThingRgba(24, 192, 255, 190) }),
                new ThingOverlayPass.ThingThemeStyleSpec(
                    Name: "splash.status",
                    Color: new ThingRgba(172, 212, 232, 225),
                    Size: 13.5f,
                    FontId: fontId,
                    Shadow: new ThingDropShadow { offset_x = 0f, offset_y = 1f, blur_px = 4f, color = new ThingRgba(6, 12, 24, 220) }),
            ]);
    }

    public static void ApplyTo(
        ThingOverlayPass thingPass,
        long version,
        string statusText,
        string title = "F E N S A L I R")
    {
        ConfigureTheme(thingPass);
        var payload = BuildSurfaceMessagePack(
            thingPass.Width,
            thingPass.Height,
            version,
            title,
            statusText);
        thingPass.AdmitAndShowSurface(ProviderId, SurfaceKey, payload);
    }

    public static byte[] BuildSurfaceMessagePack(
        uint width,
        uint height,
        long version,
        string title = "F E N S A L I R",
        string statusText = "Initializing D3D12 Bindless Pipeline...")
    {
        var w = Math.Max(64.0, width);
        var h = Math.Max(64.0, height);
        var cx = w * 0.5;
        var horizonY = h * 0.77;
        var unit = Math.Min(w / 1280.0, h / 720.0);

        var root = new BoxSpec
        {
            Id = "splash-root",
            Display = Display.Block,
            Width = w,
            Height = h,
            Background = FillPaint.LinearGradient(
                0.0, 0.0, 0.0, h,
                new GradientStop(0.00, Rgba(2, 3, 9, 255)),
                new GradientStop(0.55, Rgba(5, 8, 18, 255)),
                new GradientStop(0.76, Rgba(12, 18, 34, 255)),
                new GradientStop(0.78, Rgba(7, 13, 25, 255)),
                new GradientStop(1.00, Rgba(2, 4, 10, 255))),
            Role = Role.Region,
        };

        var artIdx = 0;
        void AddLayer(PathSpec path)
        {
            root.Children.Add(PlaceAbsolute($"sl-{artIdx++}", 0.0, 0.0, w, h, path));
        }

        // 1. Atmospheric radial horizon mist: magenta-rose outer flanks + cyan central aura.
        AddLayer(BuildRadialGlow(cx, horizonY - 26.0 * unit, 290.0 * unit,
            new GradientStop(0.0, Rgba(48, 224, 255, 118)),
            new GradientStop(0.45, Rgba(18, 112, 168, 58)),
            new GradientStop(1.0, Rgba(8, 20, 44, 0))));

        AddLayer(BuildRadialGlow(cx, h * 0.44, 250.0 * unit,
            new GradientStop(0.0, Rgba(36, 188, 232, 62)),
            new GradientStop(0.55, Rgba(18, 66, 108, 24)),
            new GradientStop(1.0, Rgba(4, 10, 24, 0))));

        AddLayer(BuildRadialGlow(w * 0.28, horizonY, 210.0 * unit,
            new GradientStop(0.0, Rgba(242, 92, 178, 108)),
            new GradientStop(0.48, Rgba(142, 42, 112, 44)),
            new GradientStop(1.0, Rgba(16, 10, 28, 0))));

        AddLayer(BuildRadialGlow(w * 0.72, horizonY, 210.0 * unit,
            new GradientStop(0.0, Rgba(242, 92, 178, 108)),
            new GradientStop(0.48, Rgba(142, 42, 112, 44)),
            new GradientStop(1.0, Rgba(16, 10, 28, 0))));

        // 2. Symmetrical flanking beveled dark-glass monolith spires (7 pairs stepping outward).
        var spires = new (double dx, double bw, double topY, double chamferDrop, int hueStage, bool hasRune)[]
        {
            (318, 24, 0.56, 38, 2, false),
            (268, 30, 0.47, 50, 2, true),
            (220, 32, 0.37, 46, 2, false),
            (176, 34, 0.27, 42, 1, true),
            (134, 38, 0.19, 36, 1, true),
            (92,  42, 0.13, 30, 0, true),
            (52,  44, 0.08, 24, 0, false),
        };

        for (var i = 0; i < spires.Length; i++)
        {
            var s = spires[i];
            var baseHalf = s.bw * 0.5 * unit;
            var offset = s.dx * unit;
            var topY = h * s.topY;
            var drop = s.chamferDrop * unit;

            // Left & right mirror pair
            foreach (var sign in new[] { -1.0, 1.0 })
            {
                var xInner = cx + sign * (offset - baseHalf);
                var xOuter = cx + sign * (offset + baseHalf);
                var yInner = topY;
                var yOuter = topY + drop;

                var (fillBot, rimBright, rimSoft) = s.hueStage switch
                {
                    0 => (new ThingRgba(26, 92, 128, 175), new ThingRgba(124, 238, 255, 225), new ThingRgba(44, 152, 206, 110)),
                    1 => (new ThingRgba(34, 62, 108, 165), new ThingRgba(106, 198, 242, 198), new ThingRgba(136, 98, 186, 98)),
                    _ => (new ThingRgba(118, 42, 92, 185), new ThingRgba(255, 134, 206, 212), new ThingRgba(188, 72, 148, 108)),
                };

                // Glass body fill
                var body = new PathSpec
                {
                    Id = $"spire-fill-{i}-{(sign < 0 ? "L" : "R")}",
                    Width = w,
                    Height = h,
                    Fill = FillPaint.LinearGradient(
                        cx + sign * offset, topY,
                        cx + sign * offset, horizonY,
                        new GradientStop(0.0, Rgba(12, 22, 38, 125)),
                        new GradientStop(0.68, Rgba(10, 18, 34, 165)),
                        new GradientStop(1.0, ColorRef.FromRgba(fillBot))),
                };
                body.Ops.Add(PathOp.MoveTo(xInner, horizonY));
                body.Ops.Add(PathOp.LineTo(xInner, yInner));
                body.Ops.Add(PathOp.LineTo(xOuter, yOuter));
                body.Ops.Add(PathOp.LineTo(xOuter, horizonY));
                body.Ops.Add(PathOp.Close());
                AddLayer(body);

                // Crisp rim edge highlight along inner edge + diagonal chamfer top
                var rim = new PathSpec
                {
                    Id = $"spire-rim-{i}-{(sign < 0 ? "L" : "R")}",
                    Width = w,
                    Height = h,
                    Stroke = new StrokeStyleSpec(1.35 * unit, StrokeCap.Butt, StrokeJoin.Miter),
                    Fill = FillPaint.LinearGradient(
                        xInner, yInner,
                        xOuter, horizonY,
                        new GradientStop(0.0, ColorRef.FromRgba(rimBright)),
                        new GradientStop(0.5, ColorRef.FromRgba(rimSoft)),
                        new GradientStop(1.0, ColorRef.FromRgba(rimBright))),
                };
                rim.Ops.Add(PathOp.MoveTo(xInner, horizonY));
                rim.Ops.Add(PathOp.LineTo(xInner, yInner));
                rim.Ops.Add(PathOp.LineTo(xOuter, yOuter));
                rim.Ops.Add(PathOp.LineTo(xOuter, horizonY));
                AddLayer(rim);

                // Subtle vertical geometric vector rune staves on mid spires
                if (s.hasRune)
                {
                    var rx = cx + sign * offset;
                    var ryTop = yOuter + 32.0 * unit;
                    var ryBot = Math.Min(horizonY - 26.0 * unit, ryTop + 148.0 * unit);
                    var rw = 6.5 * unit;
                    var runeColor = s.hueStage == 2
                        ? new ThingRgba(255, 164, 218, 138)
                        : new ThingRgba(128, 232, 255, 148);

                    var rune = new PathSpec
                    {
                        Id = $"rune-{i}-{(sign < 0 ? "L" : "R")}",
                        Width = w,
                        Height = h,
                        Stroke = new StrokeStyleSpec(1.1 * unit, StrokeCap.Butt, StrokeJoin.Miter),
                        Fill = FillPaint.Solid(ColorRef.FromRgba(runeColor)),
                    };
                    // Central stave
                    rune.Ops.Add(PathOp.MoveTo(rx, ryTop));
                    rune.Ops.Add(PathOp.LineTo(rx, ryBot));
                    // Upper diamond / Ansuz-inspired chevron ticks
                    rune.Ops.Add(PathOp.MoveTo(rx - rw, ryTop + 26.0 * unit));
                    rune.Ops.Add(PathOp.LineTo(rx, ryTop + 14.0 * unit));
                    rune.Ops.Add(PathOp.LineTo(rx + rw, ryTop + 26.0 * unit));
                    // Mid rune cross-slashes
                    rune.Ops.Add(PathOp.MoveTo(rx - rw * 0.85, ryTop + 58.0 * unit));
                    rune.Ops.Add(PathOp.LineTo(rx + rw * 0.85, ryTop + 72.0 * unit));
                    rune.Ops.Add(PathOp.MoveTo(rx, ryTop + 98.0 * unit));
                    rune.Ops.Add(PathOp.LineTo(rx + sign * rw, ryTop + 86.0 * unit));
                    AddLayer(rune);
                }
            }
        }

        // Subtle warm gold spire spark flecks flanking the mid-cathedral like the reference
        var sparkCoords = new (double dx, double yFrac, double len)[]
        {
            (156, 0.24, 14), (156, 0.30, 8), (198, 0.34, 12),
            (114, 0.21, 10), (114, 0.27, 6), (242, 0.43, 9),
        };
        var sparks = new PathSpec
        {
            Id = "gold-sparks",
            Width = w,
            Height = h,
            Fill = FillPaint.Solid(255, 212, 134, 175),
        };
        foreach (var sp in sparkCoords)
        {
            foreach (var sign in new[] { -1.0, 1.0 })
            {
                var sx = cx + sign * sp.dx * unit;
                var sy = h * sp.yFrac;
                sparks.Ops.Add(PathOp.Line(sx, sy, 1.6 * unit, sx, sy + sp.len * unit, 0.5 * unit, StrokeCap.Butt));
            }
        }
        AddLayer(sparks);

        // 3. Central crystalline vertical light beam
        var beamHalo = new PathSpec
        {
            Id = "beam-halo",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx, 0.0, cx, horizonY,
                new GradientStop(0.0, Rgba(124, 240, 255, 42)),
                new GradientStop(0.45, Rgba(56, 224, 255, 118)),
                new GradientStop(0.95, Rgba(168, 250, 255, 215)),
                new GradientStop(1.0, Rgba(235, 255, 255, 245))),
        };
        beamHalo.Ops.Add(PathOp.Rect(cx - 12.0 * unit, 0.0, 24.0 * unit, horizonY));
        AddLayer(beamHalo);

        var beamCore = new PathSpec
        {
            Id = "beam-core",
            Width = w,
            Height = h,
            Fill = FillPaint.Solid(226, 252, 255, 242),
            Shadow = new DropShadowSpec(0.0, 0.0, 10.0 * unit, Rgba(36, 222, 255, 215)),
        };
        beamCore.Ops.Add(PathOp.Rect(cx - 1.6 * unit, 0.0, 3.2 * unit, horizonY));
        AddLayer(beamCore);

        // 4. Nested 45-degree rotated translucent cyan crystal diamonds
        var diamonds = new (double centerYFrac, double rx, double ry, double strokeW, byte alpha)[]
        {
            (0.28, 72.0, 82.0, 1.9, 115),
            (0.36, 46.0, 56.0, 1.6, 138),
            (0.47, 56.0, 68.0, 1.8, 130),
            (0.58, 38.0, 52.0, 1.6, 148),
        };

        for (var i = 0; i < diamonds.Length; i++)
        {
            var d = diamonds[i];
            var dy = h * d.centerYFrac;
            var rx = d.rx * unit;
            var ry = d.ry * unit;

            var dFill = new PathSpec
            {
                Id = $"diamond-fill-{i}",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    cx - rx, dy - ry, cx + rx, dy + ry,
                    new GradientStop(0.0, Rgba(12, 48, 76, d.alpha)),
                    new GradientStop(0.5, Rgba(48, 198, 242, (byte)(d.alpha * 0.72))),
                    new GradientStop(1.0, Rgba(8, 38, 66, d.alpha))),
                Shadow = new DropShadowSpec(0.0, 0.0, 14.0 * unit, Rgba(40, 216, 255, 165)),
            };
            dFill.Ops.Add(PathOp.MoveTo(cx, dy - ry));
            dFill.Ops.Add(PathOp.LineTo(cx + rx, dy));
            dFill.Ops.Add(PathOp.LineTo(cx, dy + ry));
            dFill.Ops.Add(PathOp.LineTo(cx - rx, dy));
            dFill.Ops.Add(PathOp.Close());
            AddLayer(dFill);

            var dStroke = new PathSpec
            {
                Id = $"diamond-stroke-{i}",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(d.strokeW * unit, StrokeCap.Butt, StrokeJoin.Miter),
                Fill = FillPaint.LinearGradient(
                    cx, dy - ry, cx, dy + ry,
                    new GradientStop(0.0, Rgba(224, 254, 255, 252)),
                    new GradientStop(0.5, Rgba(92, 226, 255, 232)),
                    new GradientStop(1.0, Rgba(196, 248, 255, 245))),
            };
            dStroke.Ops.Add(PathOp.MoveTo(cx, dy - ry));
            dStroke.Ops.Add(PathOp.LineTo(cx + rx, dy));
            dStroke.Ops.Add(PathOp.LineTo(cx, dy + ry));
            dStroke.Ops.Add(PathOp.LineTo(cx - rx, dy));
            dStroke.Ops.Add(PathOp.Close());
            AddLayer(dStroke);
        }

        // 5. Stepped architectural dais at the horizon line (filled treads + crisp cyan center highlight)
        var daisSteps = 5;
        for (var i = 0; i < daisSteps; i++)
        {
            var t = i / (double)(daisSteps - 1);
            var stepHalfW = (76.0 + t * 116.0) * unit;
            var stepH = 7.8 * unit;
            var sy = horizonY - (daisSteps - i) * stepH;

            var step = new PathSpec
            {
                Id = $"dais-step-{i}",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    cx - stepHalfW, sy, cx + stepHalfW, sy,
                    new GradientStop(0.0, Rgba(6, 12, 22, 240)),
                    new GradientStop(0.38, Rgba(18, 48, 72, 244)),
                    new GradientStop(0.48, Rgba(72, 198, 232, 248)),
                    new GradientStop(0.50, Rgba(206, 252, 255, 252)),
                    new GradientStop(0.52, Rgba(72, 198, 232, 248)),
                    new GradientStop(0.62, Rgba(18, 48, 72, 244)),
                    new GradientStop(1.0, Rgba(6, 12, 22, 240))),
            };
            step.Ops.Add(PathOp.Rect(cx - stepHalfW, sy, stepHalfW * 2.0, stepH));
            AddLayer(step);

            var treadRim = new PathSpec
            {
                Id = $"dais-rim-{i}",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    cx - stepHalfW, sy, cx + stepHalfW, sy,
                    new GradientStop(0.0, Rgba(28, 72, 108, 90)),
                    new GradientStop(0.50, Rgba(210, 252, 255, 235)),
                    new GradientStop(1.0, Rgba(28, 72, 108, 90))),
            };
            treadRim.Ops.Add(PathOp.Rect(cx - stepHalfW, sy, stepHalfW * 2.0, 1.1 * unit));
            AddLayer(treadRim);
        }

        // Horizon waterline shimmer bar
        var horizonLine = new PathSpec
        {
            Id = "horizon-line",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                0.0, horizonY, w, horizonY,
                new GradientStop(0.00, Rgba(22, 16, 38, 0)),
                new GradientStop(0.24, Rgba(255, 114, 194, 190)),
                new GradientStop(0.42, Rgba(74, 198, 242, 185)),
                new GradientStop(0.50, Rgba(228, 254, 255, 252)),
                new GradientStop(0.58, Rgba(74, 198, 242, 185)),
                new GradientStop(0.76, Rgba(255, 114, 194, 190)),
                new GradientStop(1.00, Rgba(22, 16, 38, 0))),
        };
        horizonLine.Ops.Add(PathOp.Rect(0.0, horizonY - 1.2 * unit, w, 2.4 * unit));
        AddLayer(horizonLine);

        // 6. Still marsh water horizontal light reflection ripples
        var centerRipples = new PathSpec
        {
            Id = "water-ripples-center",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx, horizonY, cx, h,
                new GradientStop(0.0, Rgba(158, 248, 255, 218)),
                new GradientStop(0.45, Rgba(42, 198, 238, 138)),
                new GradientStop(1.0, Rgba(12, 62, 98, 24))),
        };
        for (var i = 0; i < 16; i++)
        {
            var ry = horizonY + (5.0 + i * 9.5) * unit;
            if (ry >= h - 4.0) break;
            var rippleW = (92.0 - i * 3.6 + Math.Sin(i * 2.1) * 18.0) * unit;
            var rippleH = (1.6 + (i % 3) * 0.9) * unit;
            var shift = Math.Sin(i * 1.7) * 8.0 * unit;
            centerRipples.Ops.Add(PathOp.Rect(cx - rippleW * 0.5 + shift, ry, Math.Max(14.0, rippleW), rippleH));
        }
        AddLayer(centerRipples);

        var flankRipples = new PathSpec
        {
            Id = "water-ripples-magenta",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                0.0, horizonY, 0.0, h,
                new GradientStop(0.0, Rgba(248, 108, 186, 132)),
                new GradientStop(0.6, Rgba(142, 46, 108, 62)),
                new GradientStop(1.0, Rgba(24, 14, 34, 0))),
        };
        foreach (var sign in new[] { -1.0, 1.0 })
        {
            for (var i = 0; i < 9; i++)
            {
                var ry = horizonY + (8.0 + i * 14.0) * unit;
                if (ry >= h - 6.0) break;
                var rxCenter = cx + sign * (276.0 + Math.Sin(i * 1.9) * 18.0) * unit;
                var rw = (58.0 - i * 3.0) * unit;
                flankRipples.Ops.Add(PathOp.Rect(rxCenter - rw * 0.5, ry, Math.Max(16.0, rw), 1.8 * unit));
            }
        }
        AddLayer(flankRipples);

        // Subtle glowing marsh lily / glint specks
        var glints = new PathSpec
        {
            Id = "water-glints",
            Width = w,
            Height = h,
            Fill = FillPaint.Solid(252, 212, 132, 155),
        };
        var glintSpots = new (double xFrac, double yFrac, double r)[]
        {
            (0.18, 0.88, 2.2), (0.24, 0.93, 2.6), (0.31, 0.85, 1.8),
            (0.71, 0.87, 2.0), (0.78, 0.92, 2.4), (0.85, 0.86, 1.7),
        };
        foreach (var g in glintSpots)
        {
            glints.Ops.Add(PathOp.Circle(w * g.xFrac, h * g.yFrac, g.r * unit));
        }
        AddLayer(glints);

        // 7. Foreground marsh reed silhouettes using cubic Bézier curves (bottom-left & bottom-right)
        var reeds = new PathSpec
        {
            Id = "foreground-reeds",
            Width = w,
            Height = h,
            Fill = FillPaint.Solid(2, 4, 8, 252),
        };
        AddReedCluster(reeds, baseX: 16.0 * unit, h: h, unit: unit, leanSign: 1.0);
        AddReedCluster(reeds, baseX: w - 16.0 * unit, h: h, unit: unit, leanSign: -1.0);
        AddLayer(reeds);

        // Subtle dark atmospheric plate behind title/status text for crisp legibility over ripples
        AddLayer(BuildRadialGlow(cx, h * 0.878, 190.0 * unit,
            new GradientStop(0.0, Rgba(2, 5, 14, 178)),
            new GradientStop(0.60, Rgba(2, 5, 14, 96)),
            new GradientStop(1.0, Rgba(2, 5, 14, 0))));

        // 8. Typography (HarfBuzz 15.2.0): F E N S A L I R title + subtle live status line
        var titleW = 360.0 * unit;
        var titleBox = new BoxSpec
        {
            Id = "splash-title-box",
            Display = Display.Flex,
            Direction = Direction.Column,
            Position = Position.Absolute,
            Width = titleW,
            AlignItems = Align.Center,
            Gap = 6.0 * unit,
            Inset = new Edges(Top: h * 0.835, Right: 0.0, Bottom: 0.0, Left: (w - titleW) * 0.5),
            Role = Role.Heading,
        };
        titleBox.Children.Add(new TextSpec
        {
            Id = "splash-title-text",
            Text = title,
            StyleToken = "splash.title",
        });
        titleBox.Children.Add(new TextSpec
        {
            Id = "splash-status-text",
            Text = statusText,
            StyleToken = "splash.status",
        });
        root.Children.Add(titleBox);

        return BuildSurface(ProviderId, SurfaceLabel, version, title, root);
    }

    private static PathSpec BuildRadialGlow(double cx, double cy, double radius, params GradientStop[] stops)
    {
        var p = new PathSpec
        {
            Id = $"glow-{(int)cx}-{(int)cy}",
            Width = cx + radius,
            Height = cy + radius,
            Fill = FillPaint.RadialGradient(cx, cy, radius, stops),
        };
        p.Ops.Add(PathOp.Circle(cx, cy, radius));
        return p;
    }

    private static void AddReedCluster(PathSpec reeds, double baseX, double h, double unit, double leanSign)
    {
        var blades = new (double dx, double height, double lean, double baseW)[]
        {
            (0,   240,  46, 12.0),
            (22,  290,  62, 10.5),
            (46,  195,  38,  8.5),
            (72,  255,  54,  9.5),
            (98,  160,  28,  7.5),
            (126, 210, -24,  7.0),
            (158, 138,  34,  6.5),
            (188, 175, -18,  6.0),
            (222, 112,  22,  5.5),
        };

        foreach (var b in blades)
        {
            var bx = baseX + leanSign * b.dx * unit;
            var bh = b.height * unit;
            var bw = b.baseW * unit;
            var tipX = bx + leanSign * b.lean * unit;
            var tipY = h - bh;

            reeds.Ops.Add(PathOp.MoveTo(bx - bw * 0.5, h + 4.0));
            reeds.Ops.Add(PathOp.CubicTo(
                bx - bw * 0.25 + leanSign * b.lean * 0.25 * unit, h - bh * 0.42,
                tipX - leanSign * b.lean * 0.15 * unit, h - bh * 0.80,
                tipX, tipY));
            reeds.Ops.Add(PathOp.CubicTo(
                tipX - leanSign * b.lean * 0.08 * unit, h - bh * 0.78,
                bx + bw * 0.45 + leanSign * b.lean * 0.22 * unit, h - bh * 0.38,
                bx + bw * 0.5, h + 4.0));
            reeds.Ops.Add(PathOp.Close());
        }
    }

    private static ColorRef Rgba(byte r, byte g, byte b, byte a) => ColorRef.FromRgba(r, g, b, a);
}
