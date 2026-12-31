namespace Fensalir.D3D12.Thing;

using static Fensalir.D3D12.Thing.ThingSurfaceBuilder;

/// <summary>
/// Faithful Thing 2.1 vector recreation of the Fensalir splash artwork:
/// - <see cref="BuildCathedralSurface"/> builds the obsidian cathedral, sheer translucent faceted
///   crystalline diamond spine, layered dark-glass spires with razor-thin cyan/magenta rims,
///   delicate rune staves, amber-gold spire embers, and crisp stepped sanctuary dais.
/// - <see cref="BuildForegroundSurface"/> builds dense organic cubic-Bézier silhouetted marsh reeds
///   hugging the bottom corners and understated HarfBuzz 15.2.0 typography.
/// </summary>
public static class FensalirSplashScreen
{
    public const string ProviderId = "fensalir.splash";
    public const string CathedralLabel = "cathedral";
    public const string CathedralSurfaceKey = "thing:surface:fensalir.splash.cathedral";
    public const string ForegroundLabel = "foreground";
    public const string ForegroundSurfaceKey = "thing:surface:fensalir.splash.foreground";

    /// <summary>Exact horizon fraction measured from the ground-truth splash (574 / 720).</summary>
    public const float HorizonYFraction = 574.0f / 720.0f;

    public static void ConfigureForegroundTheme(ThingOverlayPass thingPass)
    {
        var fontId = thingPass.PrimaryFontId;
        thingPass.SetTheme(
            colors:
            [
                ("splash.title", new ThingRgba(226, 244, 255, 195)),
                ("splash.status", new ThingRgba(142, 188, 210, 158)),
            ],
            styles:
            [
                new ThingOverlayPass.ThingThemeStyleSpec(
                    Name: "splash.title",
                    Color: new ThingRgba(226, 244, 255, 198),
                    Size: 18.0f,
                    FontId: fontId,
                    Bold: true,
                    Shadow: new ThingDropShadow { offset_x = 0f, offset_y = 1f, blur_px = 6f, color = new ThingRgba(14, 128, 186, 140) }),
                new ThingOverlayPass.ThingThemeStyleSpec(
                    Name: "splash.status",
                    Color: new ThingRgba(142, 188, 210, 158),
                    Size: 10.5f,
                    FontId: fontId,
                    Shadow: new ThingDropShadow { offset_x = 0f, offset_y = 1f, blur_px = 4f, color = new ThingRgba(1, 3, 6, 235) }),
            ]);
    }

    public static byte[] BuildCathedralSurface(uint width, uint height, long version)
    {
        var w = Math.Max(64.0, width);
        var h = Math.Max(64.0, height);
        var cx = w * 0.5;
        var horizonY = h * HorizonYFraction;
        var unit = Math.Min(w / 1280.0, h / 720.0);

        // Pure pitch-black base so SplashWater.ps.hlsl keeps outer sky true obsidian
        var root = new BoxSpec
        {
            Id = "splash-cathedral-root",
            Display = Display.Block,
            Width = w,
            Height = h,
            Background = FillPaint.Solid(0, 0, 0, 255),
            Role = Role.Region,
        };

        var artIdx = 0;
        void AddLayer(PathSpec path)
        {
            root.Children.Add(PlaceAbsolute($"cat-{artIdx++}", 0.0, 0.0, w, h, path));
        }

        void AddMirror(Action<double> emit)
        {
            emit(-1.0);
            emit(1.0);
        }

        double X(double dx) => cx + dx * unit;
        double Y(double y720) => y720 * (h / 720.0);

        // 1. Deep smoky glass monolith behind the central spine (visible blue-teal sheen against pitch sky)
        AddMirror(sign =>
        {
            var innerBg = new PathSpec
            {
                Id = $"bg-monolith-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    X(sign * 42), Y(16), X(sign * 42), horizonY,
                    new GradientStop(0.0, Rgba(8, 22, 32, 130)),
                    new GradientStop(0.55, Rgba(14, 38, 56, 175)),
                    new GradientStop(1.0, Rgba(22, 62, 86, 210))),
            };
            innerBg.Ops.Add(PathOp.MoveTo(X(0), horizonY));
            innerBg.Ops.Add(PathOp.LineTo(X(0), Y(10)));
            innerBg.Ops.Add(PathOp.LineTo(X(sign * 86), Y(76)));
            innerBg.Ops.Add(PathOp.LineTo(X(sign * 86), horizonY));
            innerBg.Ops.Add(PathOp.Close());
            AddLayer(innerBg);
        });

        // 2. Layered dark smoked-glass cathedral spires (muted tops dissolving into black sky,
        //    crisp thin bevel highlights on hero spires, magenta bounce hugging the horizon!)
        var spires = new (double dxIn, double dxOut, double yIn, double yOut, int hue, double bodyAlpha, double rimAlpha, bool crispTop, bool crispOuter, bool crispInner)[]
        {
            // Far outer faint hairline needles
            (408, 424, 506, 524, 2, 0.30, 0.38, true,  false, true),
            (378, 396, 444, 466, 2, 0.35, 0.42, true,  false, true),
            // Low outer triangular magenta glass fin E (signature pink wedge)
            (308, 372, 492, 540, 2, 0.78, 0.88, true,  true,  true),
            // Tall slender outer needle piercing upward past fin E
            (340, 356, 396, 418, 2, 0.48, 0.54, true,  false, true),
            // Outer slender spire behind D
            (304, 326, 428, 452, 2, 0.48, 0.58, true,  false, true),
            // Tall outer cyan-glinted blade spire C (reaches up to y=246)
            (250, 274, 246, 268, 1, 0.58, 0.62, true,  true,  true),
            // Thin spire between B and C
            (278, 298, 336, 362, 2, 0.46, 0.48, true,  false, true),
            // Vibrant magenta glass tower B with luminous pink base
            (206, 240, 404, 428, 2, 0.82, 0.86, true,  true,  true),
            // Slender upper tower behind B with warm gold sparks
            (182, 204, 232, 256, 1, 0.52, 0.44, true,  false, true),
            // Tall narrow tower between A and B
            (158, 178, 174, 198, 0, 0.50, 0.38, true,  false, true),
            // Tall hero rune spire A (dark glass + crisp upper cyan bevel)
            (118, 146, 212, 242, 0, 0.74, 0.68, true,  true,  true),
            // Sloping broad mid-cathedral wing (steep diagonal top rim cyan->pink!)
            (102, 184, 320, 396, 1, 0.72, 0.76, true,  true,  true),
            // Inner tall narrow flanking spire pair (smoky obsidian fading softly into black sky!)
            (62,  84,  34,  62,  0, 0.52, 0.28, false, true,  true),
            (34,  58,  78,  104, 0, 0.58, 0.32, false, false, true),
            // Dark layered mid-lower buttress glass panels framing the central shrine
            (76,  118, 388, 426, 3, 0.85, 0.56, true,  true,  true),
            (126, 174, 412, 448, 3, 0.82, 0.52, true,  true,  true),
            (204, 236, 466, 492, 2, 0.80, 0.66, true,  false, true),
        };

        for (var i = 0; i < spires.Length; i++)
        {
            var s = spires[i];
            AddMirror(sign =>
            {
                var xIn = X(sign * s.dxIn);
                var xOut = X(sign * s.dxOut);
                var yIn = Y(s.yIn);
                var yOut = Y(s.yOut);
                var xMid = (xIn + xOut) * 0.5;
                var aMul = s.bodyAlpha;
                var rMul = s.rimAlpha;

                var (topCol, midCol, botCol, rimTop, rimMid, rimBot) = s.hue switch
                {
                    0 => (
                        Rgba(12, 34, 48, (byte)(180 * aMul)),
                        Rgba(24, 68, 92, (byte)(210 * aMul)),
                        Rgba(40, 134, 168, (byte)(232 * aMul)),
                        Rgba(148, 234, 248, (byte)(228 * rMul)),
                        Rgba(68, 168, 202, (byte)(158 * rMul)),
                        Rgba(110, 218, 242, (byte)(205 * rMul))),
                    1 => (
                        Rgba(12, 26, 42, (byte)(172 * aMul)),
                        Rgba(26, 56, 84, (byte)(202 * aMul)),
                        Rgba(118, 46, 94, (byte)(224 * aMul)),
                        Rgba(150, 218, 246, (byte)(218 * rMul)),
                        Rgba(116, 98, 156, (byte)(132 * rMul)),
                        Rgba(226, 108, 174, (byte)(215 * rMul))),
                    2 => (
                        Rgba(20, 16, 36, (byte)(168 * aMul)),
                        Rgba(56, 26, 62, (byte)(198 * aMul)),
                        Rgba(214, 68, 140, (byte)(236 * aMul)),
                        Rgba(248, 158, 210, (byte)(238 * rMul)),
                        Rgba(184, 72, 138, (byte)(152 * rMul)),
                        Rgba(255, 128, 194, (byte)(245 * rMul))),
                    _ => (
                        Rgba(10, 20, 32, (byte)(205 * aMul)),
                        Rgba(16, 34, 52, (byte)(222 * aMul)),
                        Rgba(26, 58, 82, (byte)(235 * aMul)),
                        Rgba(112, 192, 222, (byte)(192 * rMul)),
                        Rgba(54, 114, 148, (byte)(130 * rMul)),
                        Rgba(96, 166, 198, (byte)(160 * rMul))),
                };

                var body = new PathSpec
                {
                    Id = $"sp-body-{i}-{(sign < 0 ? "L" : "R")}",
                    Width = w,
                    Height = h,
                    Fill = FillPaint.LinearGradient(
                        xMid, yIn, xMid, horizonY,
                        new GradientStop(0.0, topCol),
                        new GradientStop(0.68, midCol),
                        new GradientStop(1.0, botCol)),
                };
                body.Ops.Add(PathOp.MoveTo(xIn, horizonY));
                body.Ops.Add(PathOp.LineTo(xIn, yIn));
                body.Ops.Add(PathOp.LineTo(xOut, yOut));
                body.Ops.Add(PathOp.LineTo(xOut, horizonY));
                body.Ops.Add(PathOp.Close());
                AddLayer(body);

                // Subtle vertical sheen on inner glass edge
                var bevelW = Math.Max(1.8, Math.Abs(s.dxOut - s.dxIn) * 0.24);
                var xBevel = X(sign * (s.dxIn + bevelW));
                var yBevel = yIn + (yOut - yIn) * (bevelW / Math.Max(1.0, s.dxOut - s.dxIn));
                var sheen = new PathSpec
                {
                    Id = $"sp-sheen-{i}-{(sign < 0 ? "L" : "R")}",
                    Width = w,
                    Height = h,
                    Fill = FillPaint.LinearGradient(
                        xIn, yIn, xBevel, horizonY,
                        new GradientStop(0.0, s.hue == 2 ? Rgba(252, 164, 214, (byte)(76 * rMul)) : Rgba(138, 236, 255, (byte)(82 * rMul))),
                        new GradientStop(0.55, s.hue == 2 ? Rgba(164, 56, 122, 38) : Rgba(38, 118, 152, 42)),
                        new GradientStop(1.0, Rgba(0, 0, 0, 0))),
                };
                sheen.Ops.Add(PathOp.MoveTo(xIn, horizonY));
                sheen.Ops.Add(PathOp.LineTo(xIn, yIn));
                sheen.Ops.Add(PathOp.LineTo(xBevel, yBevel));
                sheen.Ops.Add(PathOp.LineTo(xBevel, horizonY));
                sheen.Ops.Add(PathOp.Close());
                AddLayer(sheen);

                // Crisp hairline rim edge highlight
                if (s.crispInner || s.crispTop || s.crispOuter)
                {
                    var rim = new PathSpec
                    {
                        Id = $"sp-rim-{i}-{(sign < 0 ? "L" : "R")}",
                        Width = w,
                        Height = h,
                        Stroke = new StrokeStyleSpec(Math.Max(0.75, 0.95 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                        Fill = FillPaint.LinearGradient(
                            xIn, yIn, xOut, horizonY,
                            new GradientStop(0.0, rimTop),
                            new GradientStop(0.50, rimMid),
                            new GradientStop(1.0, rimBot)),
                    };
                    if (s.crispInner)
                    {
                        rim.Ops.Add(PathOp.MoveTo(xIn, horizonY));
                        rim.Ops.Add(PathOp.LineTo(xIn, yIn));
                    }
                    else
                    {
                        rim.Ops.Add(PathOp.MoveTo(xIn, yIn));
                    }
                    if (s.crispTop)
                    {
                        rim.Ops.Add(PathOp.LineTo(xOut, yOut));
                    }
                    else
                    {
                        rim.Ops.Add(PathOp.MoveTo(xOut, yOut));
                    }
                    if (s.crispOuter)
                    {
                        rim.Ops.Add(PathOp.LineTo(xOut, horizonY));
                    }
                    AddLayer(rim);
                }
            });
        }

        // Signature floating angled magenta chevron cap (dx=204..226, y=356..396)
        AddMirror(sign =>
        {
            var chev = new PathSpec
            {
                Id = $"mag-chevron-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(Math.Max(0.85, 1.05 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = FillPaint.LinearGradient(
                    X(sign * 204), Y(392), X(sign * 226), Y(362),
                    new GradientStop(0.0, Rgba(242, 112, 186, 175)),
                    new GradientStop(1.0, Rgba(255, 188, 224, 215))),
            };
            chev.Ops.Add(PathOp.MoveTo(X(sign * 204), Y(396)));
            chev.Ops.Add(PathOp.LineTo(X(sign * 226), Y(376)));
            chev.Ops.Add(PathOp.LineTo(X(sign * 208), Y(356)));
            AddLayer(chev);
        });

        // Subtle inner diagonal framing wings behind Diamond 1 (dx=72..120, y=240..278)
        AddMirror(sign =>
        {
            var wing = new PathSpec
            {
                Id = $"inner-wing-rim-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(Math.Max(0.8, 0.95 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = FillPaint.LinearGradient(
                    X(sign * 72), Y(240), X(sign * 120), Y(278),
                    new GradientStop(0.0, Rgba(158, 238, 250, 175)),
                    new GradientStop(1.0, Rgba(236, 112, 184, 165))),
            };
            wing.Ops.Add(PathOp.MoveTo(X(sign * 72), Y(240)));
            wing.Ops.Add(PathOp.LineTo(X(sign * 120), Y(278)));
            AddLayer(wing);
        });

        // 3. Delicate glowing geometric Norse vector rune staves etched inside the glass monoliths
        AddRuneStave(AddLayer, X, Y, unit, 46,  122, 214, cyan: true,  variant: 0, w, h);
        AddRuneStave(AddLayer, X, Y, unit, 73,  102, 198, cyan: true,  variant: 1, w, h);
        AddRuneStave(AddLayer, X, Y, unit, 132, 268, 378, cyan: true,  variant: 2, w, h);
        AddRuneStave(AddLayer, X, Y, unit, 148, 404, 536, cyan: true,  variant: 3, w, h);
        AddRuneStave(AddLayer, X, Y, unit, 192, 312, 412, cyan: false, variant: 1, w, h);
        AddRuneStave(AddLayer, X, Y, unit, 223, 444, 544, cyan: false, variant: 0, w, h);
        AddRuneStave(AddLayer, X, Y, unit, 262, 318, 418, cyan: true,  variant: 4, w, h);
        AddRuneStave(AddLayer, X, Y, unit, 336, 514, 566, cyan: false, variant: 2, w, h);

        // Crisp tiny cyan star-glyph flare on blade spire C (dx=262, y=348)
        AddMirror(sign =>
        {
            var star = new PathSpec
            {
                Id = $"spire-star-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.Solid(218, 252, 255, 225),
            };
            star.Ops.Add(PathOp.Rect(X(sign * 262) - 4.5 * unit, Y(348) - 0.65 * unit, 9.0 * unit, 1.3 * unit));
            star.Ops.Add(PathOp.Rect(X(sign * 262) - 0.75 * unit, Y(348) - 7.5 * unit, 1.5 * unit, 15.0 * unit));
            AddLayer(star);
        });

        // 4. Warm amber-gold razor-thin vertical spark glints along upper spire edges
        var goldSparks = new (double dx, double y720, double len, double width)[]
        {
            (182, 226, 14, 1.1),
            (182, 264, 10, 1.0),
            (182, 290, 13, 1.1),
            (182, 342, 8,  0.9),
            (164, 206, 9,  0.9),
            (164, 248, 7,  0.85),
            (142, 184, 8,  0.85),
            (126, 168, 7,  0.8),
            (194, 382, 7,  0.85),
            (250, 296, 7,  0.85),
            (286, 360, 6,  0.8),
            (318, 434, 6,  0.8),
        };
        AddMirror(sign =>
        {
            var sparks = new PathSpec
            {
                Id = $"gold-sparks-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.Solid(255, 208, 124, 215),
            };
            foreach (var sp in goldSparks)
            {
                var sx = X(sign * sp.dx);
                var sy = Y(sp.y720);
                sparks.Ops.Add(PathOp.Rect(sx - sp.width * 0.5 * unit, sy, sp.width * unit, sp.len * unit));
            }
            AddLayer(sparks);
        });

        // 5. Central Crystalline Cathedral Spine (sheer dark teal facets + razor white-cyan rims!)
        // Very narrow subtle vertical sheath behind the lower diamonds (NOT a thick pillar to y=0!)
        var spineSheath = new PathSpec
        {
            Id = "spine-sheath",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx, Y(0), cx, horizonY,
                new GradientStop(0.00, Rgba(8, 38, 52, 0)),
                new GradientStop(0.24, Rgba(16, 92, 120, 44)),
                new GradientStop(0.62, Rgba(34, 168, 202, 88)),
                new GradientStop(0.95, Rgba(108, 226, 246, 148)),
                new GradientStop(1.00, Rgba(225, 252, 255, 210))),
        };
        spineSheath.Ops.Add(PathOp.Rect(X(-7), Y(0), 14 * unit, horizonY));
        AddLayer(spineSheath);

        // Topmost delicate peak halo chevron above the prism
        AddDiamondWire(AddLayer, cx, Y(62), Y(108), Y(154), 42 * unit, Math.Max(0.7, 0.85 * unit),
            Rgba(142, 224, 238, 125), Rgba(36, 118, 146, 52), w, h, "peak-chevron");

        // Tall sheer faceted hexagonal/kite crystal prism (y=100..242, halfW=32)
        AddFacetedPrism(AddLayer, cx, Y(100), Y(134), Y(242), 32 * unit, unit, w, h);

        // Diamond 1: Main huge upper sheer diamond (top 165, sides +-72 at 240, bot 316)
        AddFacetedDiamond(AddLayer, cx, Y(165), Y(240), Y(316), 72 * unit, 1.35 * unit,
            fillAlpha: 84, rimBright: Rgba(226, 254, 255, 250), rimMid: Rgba(106, 222, 246, 225),
            w, h, "d1");

        // Inner nested mini-diamond tucked in lower half of D1 (238 -> +-35 at 276 -> 316)
        AddFacetedDiamond(AddLayer, cx, Y(238), Y(276), Y(316), 35 * unit, 1.15 * unit,
            fillAlpha: 96, rimBright: Rgba(236, 255, 255, 248), rimMid: Rgba(124, 236, 252, 218),
            w, h, "d1-inner");

        // Diamond 2: Second main diamond (316 -> +-52 at 364 -> 426) with cool periwinkle-ice rim
        AddFacetedDiamond(AddLayer, cx, Y(316), Y(364), Y(426), 52 * unit, 1.35 * unit,
            fillAlpha: 102, rimBright: Rgba(242, 255, 255, 255), rimMid: Rgba(172, 218, 255, 238),
            w, h, "d2");

        // Subtle glowing cyan rune glyph inside Diamond 2
        var d2Rune = new PathSpec
        {
            Id = "d2-inner-rune",
            Width = w,
            Height = h,
            Stroke = new StrokeStyleSpec(Math.Max(0.9, 1.1 * unit), StrokeCap.Butt, StrokeJoin.Miter),
            Fill = FillPaint.Solid(212, 250, 255, 210),
        };
        d2Rune.Ops.Add(PathOp.MoveTo(X(0), Y(344)));
        d2Rune.Ops.Add(PathOp.LineTo(X(0), Y(402)));
        d2Rune.Ops.Add(PathOp.MoveTo(X(-10), Y(362)));
        d2Rune.Ops.Add(PathOp.LineTo(X(0), Y(352)));
        d2Rune.Ops.Add(PathOp.LineTo(X(10), Y(362)));
        d2Rune.Ops.Add(PathOp.MoveTo(X(-8), Y(378)));
        d2Rune.Ops.Add(PathOp.LineTo(X(8), Y(390)));
        AddLayer(d2Rune);

        // Diamond 3: Lower-mid stacked diamond (390 -> +-40 at 434 -> 480)
        AddFacetedDiamond(AddLayer, cx, Y(390), Y(434), Y(480), 40 * unit, 1.3 * unit,
            fillAlpha: 112, rimBright: Rgba(246, 255, 255, 255), rimMid: Rgba(148, 240, 255, 238),
            w, h, "d3");

        // Diamond 4: Tight bright lower diamond (438 -> +-38 at 480 -> 520)
        AddFacetedDiamond(AddLayer, cx, Y(438), Y(480), Y(520), 38 * unit, 1.35 * unit,
            fillAlpha: 120, rimBright: Rgba(250, 255, 255, 255), rimMid: Rgba(168, 248, 255, 245),
            w, h, "d4");

        // Diamond 5: Sanctuary base crystal plunging into the dais steps (488 -> +-46 at 528 -> 568)
        AddFacetedDiamond(AddLayer, cx, Y(488), Y(528), Y(568), 46 * unit, 1.4 * unit,
            fillAlpha: 124, rimBright: Rgba(252, 255, 255, 255), rimMid: Rgba(176, 248, 255, 248),
            w, h, "d5");

        // Tight white-cyan focal intersection glints down the crystalline axis
        foreach (var fy in new[] { 165.0, 316.0, 426.0, 480.0, 520.0 })
        {
            AddLayer(BuildRadialGlow(cx, Y(fy), 14.0 * unit,
                new GradientStop(0.0, Rgba(255, 255, 255, 210)),
                new GradientStop(0.45, Rgba(106, 236, 255, 72)),
                new GradientStop(1.0, Rgba(12, 82, 128, 0))));
        }

        // Razor-thin central vertical light needle (y=0..horizonY)
        var needle = new PathSpec
        {
            Id = "spine-needle",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx, Y(0), cx, horizonY,
                new GradientStop(0.00, Rgba(118, 224, 242, 200)),
                new GradientStop(0.24, Rgba(226, 252, 255, 248)),
                new GradientStop(0.95, Rgba(255, 255, 255, 255)),
                new GradientStop(1.00, Rgba(255, 255, 255, 255))),
        };
        needle.Ops.Add(PathOp.Rect(cx - 0.9 * unit, 0.0, Math.Max(1.3, 1.8 * unit), horizonY));
        AddLayer(needle);

        // 6. Sloped obsidian flanking buttresses + crisp Stepped Sanctuary Dais (dx = +-164, y = 504..578)
        AddMirror(sign =>
        {
            var butt = new PathSpec
            {
                Id = $"dais-buttress-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    X(sign * 60), Y(506), X(sign * 124), Y(564),
                    new GradientStop(0.0, Rgba(28, 62, 86, 242)),
                    new GradientStop(0.6, Rgba(16, 34, 52, 248)),
                    new GradientStop(1.0, Rgba(8, 16, 28, 252))),
            };
            butt.Ops.Add(PathOp.MoveTo(X(sign * 56), Y(564)));
            butt.Ops.Add(PathOp.LineTo(X(sign * 56), Y(504)));
            butt.Ops.Add(PathOp.LineTo(X(sign * 122), Y(564)));
            butt.Ops.Add(PathOp.Close());
            AddLayer(butt);

            var buttRim = new PathSpec
            {
                Id = $"dais-buttress-rim-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(Math.Max(0.85, 1.0 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = FillPaint.LinearGradient(
                    X(sign * 56), Y(504), X(sign * 122), Y(564),
                    new GradientStop(0.0, Rgba(128, 226, 248, 200)),
                    new GradientStop(0.7, Rgba(56, 138, 174, 145)),
                    new GradientStop(1.0, Rgba(196, 98, 162, 135))),
            };
            buttRim.Ops.Add(PathOp.MoveTo(X(sign * 56), Y(504)));
            buttRim.Ops.Add(PathOp.LineTo(X(sign * 122), Y(564)));
            AddLayer(buttRim);
        });

        const int daisSteps = 7;
        for (var i = 0; i < daisSteps; i++)
        {
            var t = i / (double)(daisSteps - 1);
            var stepHalfW = (76.0 + t * 92.0) * unit;
            var stepH = 4.3 * (h / 720.0);
            var sy = horizonY - (daisSteps - i) * stepH + 2.0 * (h / 720.0);

            // Dark obsidian stone riser fading inward to sharp electric cyan core
            var step = new PathSpec
            {
                Id = $"dais-step-{i}",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    cx - stepHalfW, sy, cx + stepHalfW, sy,
                    new GradientStop(0.00, Rgba(12, 24, 38, 252)),
                    new GradientStop(0.32, Rgba(24, 56, 80, 252)),
                    new GradientStop(0.46, Rgba(62, 168, 208, 252)),
                    new GradientStop(0.50, Rgba(236, 254, 255, 255)),
                    new GradientStop(0.54, Rgba(62, 168, 208, 252)),
                    new GradientStop(0.68, Rgba(24, 56, 80, 252)),
                    new GradientStop(1.00, Rgba(12, 24, 38, 252))),
            };
            step.Ops.Add(PathOp.Rect(cx - stepHalfW, sy, stepHalfW * 2.0, stepH));
            AddLayer(step);

            // Crisp razor-thin step tread catchlight
            var tread = new PathSpec
            {
                Id = $"dais-tread-{i}",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    cx - stepHalfW, sy, cx + stepHalfW, sy,
                    new GradientStop(0.00, Rgba(18, 42, 64, 70)),
                    new GradientStop(0.44, Rgba(86, 206, 238, 195)),
                    new GradientStop(0.50, Rgba(255, 255, 255, 250)),
                    new GradientStop(0.56, Rgba(86, 206, 238, 195)),
                    new GradientStop(1.00, Rgba(18, 42, 64, 70))),
            };
            tread.Ops.Add(PathOp.Rect(cx - stepHalfW, sy, stepHalfW * 2.0, Math.Max(0.75, 0.9 * unit)));
            AddLayer(tread);
        }

        // Tight bright focal sparkle where Diamond 5 kisses the top dais step
        AddLayer(BuildRadialGlow(cx, Y(566), 22.0 * unit,
            new GradientStop(0.00, Rgba(255, 255, 255, 250)),
            new GradientStop(0.32, Rgba(106, 238, 255, 138)),
            new GradientStop(1.00, Rgba(0, 0, 0, 0))));

        // Razor-sharp horizontal horizon laser line
        var hLine = new PathSpec
        {
            Id = "horizon-laser",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                0.0, horizonY, w, horizonY,
                new GradientStop(0.00, Rgba(14, 16, 36, 0)),
                new GradientStop(0.14, Rgba(110, 74, 148, 118)),
                new GradientStop(0.28, Rgba(248, 110, 186, 218)),
                new GradientStop(0.42, Rgba(86, 206, 244, 195)),
                new GradientStop(0.50, Rgba(255, 255, 255, 255)),
                new GradientStop(0.58, Rgba(86, 206, 244, 195)),
                new GradientStop(0.72, Rgba(248, 110, 186, 218)),
                new GradientStop(0.86, Rgba(110, 74, 148, 118)),
                new GradientStop(1.00, Rgba(14, 16, 36, 0))),
        };
        hLine.Ops.Add(PathOp.Rect(0.0, horizonY - 0.9 * unit, w, Math.Max(1.3, 1.8 * unit)));
        AddLayer(hLine);

        return BuildSurface(ProviderId, CathedralLabel, version, "Fensalir Cathedral", root);
    }

    public static byte[] BuildForegroundSurface(
        uint width,
        uint height,
        long version,
        string title = "F E N S A L I R",
        string statusText = "Initializing D3D12 Bindless Pipeline...")
    {
        var w = Math.Max(64.0, width);
        var h = Math.Max(64.0, height);
        var unit = Math.Min(w / 1280.0, h / 720.0);

        var root = new BoxSpec
        {
            Id = "splash-fg-root",
            Display = Display.Block,
            Width = w,
            Height = h,
            Role = Role.Region,
        };

        // Dense organic marsh reeds hugging tightly to the outer corners (dx = 0..175 px)
        var reeds = new PathSpec
        {
            Id = "fg-reeds",
            Width = w,
            Height = h,
            Fill = FillPaint.Solid(1, 2, 4, 254),
        };
        AddOrganicReedCluster(reeds, baseX: 0.0, w: w, h: h, unit: unit, leanSign: 1.0, seed: 19);
        AddOrganicReedCluster(reeds, baseX: w,   w: w, h: h, unit: unit, leanSign: -1.0, seed: 47);
        root.Children.Add(PlaceAbsolute("fg-reeds-box", 0.0, 0.0, w, h, reeds));

        // Subtle secondary tufted marsh grass near x~195..228 with faint cyan edge catchlight
        var tuft = new PathSpec
        {
            Id = "fg-tuft-highlight",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                188 * unit, 535 * (h / 720.0), 232 * unit, h,
                new GradientStop(0.0, Rgba(52, 118, 146, 128)),
                new GradientStop(0.55, Rgba(8, 18, 26, 225)),
                new GradientStop(1.0, Rgba(1, 2, 4, 252))),
        };
        var tuftBlades = new (double dx, double bh, double lean, double bw)[]
        {
            (194, 152, -18, 3.2), (203, 174, -8, 2.8), (212, 146, 10, 3.0),
            (221, 162, 22, 2.6), (229, 128, 32, 2.4), (238, 112, 14, 2.2),
        };
        foreach (var b in tuftBlades)
        {
            AddTaperedBlade(tuft, b.dx * unit, h, b.bh * (h / 720.0), b.lean * unit, b.bw * unit, 1.0);
        }
        root.Children.Add(PlaceAbsolute("fg-tuft-box", 0.0, 0.0, w, h, tuft));

        // Understated HarfBuzz 15.2.0 typography tucked cleanly near bottom edge
        var cx = w * 0.5;
        root.Children.Add(PlaceAbsolute(
            "fg-text-scrim", 0.0, 0.0, w, h,
            BuildRadialGlow(cx, h * 0.945, 115.0 * unit,
                new GradientStop(0.0, Rgba(0, 1, 3, 140)),
                new GradientStop(0.65, Rgba(0, 1, 3, 44)),
                new GradientStop(1.0, Rgba(0, 1, 3, 0)))));

        var titleW = 360.0 * unit;
        var titleBox = new BoxSpec
        {
            Id = "splash-title-box",
            Display = Display.Flex,
            Direction = Direction.Column,
            Position = Position.Absolute,
            Width = titleW,
            AlignItems = Align.Center,
            Gap = 2.0 * unit,
            Inset = new Edges(Top: h * 0.912, Right: 0.0, Bottom: 0.0, Left: (w - titleW) * 0.5),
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

        return BuildSurface(ProviderId, ForegroundLabel, version, title, root);
    }

    private static void AddFacetedPrism(
        Action<PathSpec> add, double cx, double yTop, double yShoulder, double yBot,
        double halfW, double unit, double w, double h)
    {
        var left = new PathSpec
        {
            Id = "prism-left",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx - halfW, yTop, cx, yBot,
                new GradientStop(0.0, Rgba(16, 60, 82, 108)),
                new GradientStop(0.5, Rgba(24, 92, 118, 120)),
                new GradientStop(1.0, Rgba(54, 162, 188, 138))),
        };
        left.Ops.Add(PathOp.MoveTo(cx, yTop));
        left.Ops.Add(PathOp.LineTo(cx - halfW, yShoulder));
        left.Ops.Add(PathOp.LineTo(cx - halfW, yBot));
        left.Ops.Add(PathOp.LineTo(cx, yBot));
        left.Ops.Add(PathOp.Close());
        add(left);

        var right = new PathSpec
        {
            Id = "prism-right",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx, yTop, cx + halfW, yBot,
                new GradientStop(0.0, Rgba(48, 146, 174, 118)),
                new GradientStop(0.5, Rgba(36, 124, 152, 124)),
                new GradientStop(1.0, Rgba(74, 194, 218, 146))),
        };
        right.Ops.Add(PathOp.MoveTo(cx, yTop));
        right.Ops.Add(PathOp.LineTo(cx + halfW, yShoulder));
        right.Ops.Add(PathOp.LineTo(cx + halfW, yBot));
        right.Ops.Add(PathOp.LineTo(cx, yBot));
        right.Ops.Add(PathOp.Close());
        add(right);

        var rim = new PathSpec
        {
            Id = "prism-rim",
            Width = w,
            Height = h,
            Stroke = new StrokeStyleSpec(Math.Max(0.85, 1.05 * unit), StrokeCap.Butt, StrokeJoin.Miter),
            Fill = FillPaint.LinearGradient(
                cx, yTop, cx, yBot,
                new GradientStop(0.0, Rgba(212, 248, 255, 225)),
                new GradientStop(0.6, Rgba(92, 206, 232, 170)),
                new GradientStop(1.0, Rgba(188, 242, 252, 205))),
        };
        rim.Ops.Add(PathOp.MoveTo(cx - halfW, yBot));
        rim.Ops.Add(PathOp.LineTo(cx - halfW, yShoulder));
        rim.Ops.Add(PathOp.LineTo(cx, yTop));
        rim.Ops.Add(PathOp.LineTo(cx + halfW, yShoulder));
        rim.Ops.Add(PathOp.LineTo(cx + halfW, yBot));
        add(rim);
    }

    private static void AddFacetedDiamond(
        Action<PathSpec> add, double cx, double yTop, double yMid, double yBot,
        double halfW, double strokeW, byte fillAlpha, ColorRef rimBright, ColorRef rimMid,
        double w, double h, string tag)
    {
        var left = new PathSpec
        {
            Id = $"{tag}-left",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx - halfW, yTop, cx, yBot,
                new GradientStop(0.0, Rgba(16, 62, 86, fillAlpha)),
                new GradientStop(0.55, Rgba(34, 126, 158, (byte)(fillAlpha * 0.92))),
                new GradientStop(1.0, Rgba(78, 208, 236, fillAlpha))),
        };
        left.Ops.Add(PathOp.MoveTo(cx, yTop));
        left.Ops.Add(PathOp.LineTo(cx - halfW, yMid));
        left.Ops.Add(PathOp.LineTo(cx, yBot));
        left.Ops.Add(PathOp.Close());
        add(left);

        var right = new PathSpec
        {
            Id = $"{tag}-right",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx, yTop, cx + halfW, yBot,
                new GradientStop(0.0, Rgba(44, 154, 188, fillAlpha)),
                new GradientStop(0.55, Rgba(62, 186, 218, (byte)(fillAlpha * 0.96))),
                new GradientStop(1.0, Rgba(134, 236, 255, fillAlpha))),
        };
        right.Ops.Add(PathOp.MoveTo(cx, yTop));
        right.Ops.Add(PathOp.LineTo(cx + halfW, yMid));
        right.Ops.Add(PathOp.LineTo(cx, yBot));
        right.Ops.Add(PathOp.Close());
        add(right);

        AddDiamondWire(add, cx, yTop, yMid, yBot, halfW, strokeW, rimBright, rimMid, w, h, $"{tag}-rim");
    }

    private static void AddDiamondWire(
        Action<PathSpec> add, double cx, double yTop, double yMid, double yBot,
        double halfW, double strokeW, ColorRef bright, ColorRef mid,
        double w, double h, string id)
    {
        var stroke = new PathSpec
        {
            Id = id,
            Width = w,
            Height = h,
            Stroke = new StrokeStyleSpec(strokeW, StrokeCap.Butt, StrokeJoin.Miter),
            Fill = FillPaint.LinearGradient(
                cx, yTop, cx, yBot,
                new GradientStop(0.0, bright),
                new GradientStop(0.5, mid),
                new GradientStop(1.0, bright)),
        };
        stroke.Ops.Add(PathOp.MoveTo(cx, yTop));
        stroke.Ops.Add(PathOp.LineTo(cx + halfW, yMid));
        stroke.Ops.Add(PathOp.LineTo(cx, yBot));
        stroke.Ops.Add(PathOp.LineTo(cx - halfW, yMid));
        stroke.Ops.Add(PathOp.Close());
        add(stroke);
    }

    private static void AddRuneStave(
        Action<PathSpec> add,
        Func<double, double> X,
        Func<double, double> Y,
        double unit,
        double dx,
        double yTop720,
        double yBot720,
        bool cyan,
        int variant,
        double w,
        double h)
    {
        var col = cyan ? Rgba(138, 232, 248, 178) : Rgba(242, 162, 212, 168);
        foreach (var sign in new[] { -1.0, 1.0 })
        {
            var rx = X(sign * dx);
            var yt = Y(yTop720);
            var yb = Y(yBot720);
            var span = yb - yt;
            var rw = 4.8 * unit;

            var rune = new PathSpec
            {
                Id = $"rune-{(int)dx}-{variant}-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(Math.Max(0.75, 0.92 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = FillPaint.Solid(col),
            };
            rune.Ops.Add(PathOp.MoveTo(rx, yt));
            rune.Ops.Add(PathOp.LineTo(rx, yb));

            switch (variant)
            {
                case 0:
                    rune.Ops.Add(PathOp.MoveTo(rx - rw, yt + span * 0.14));
                    rune.Ops.Add(PathOp.LineTo(rx, yt + span * 0.28));
                    rune.Ops.Add(PathOp.LineTo(rx + rw, yt + span * 0.14));
                    rune.Ops.Add(PathOp.MoveTo(rx - rw * 0.7, yt + span * 0.56));
                    rune.Ops.Add(PathOp.LineTo(rx + rw * 0.7, yt + span * 0.44));
                    break;
                case 1:
                    rune.Ops.Add(PathOp.MoveTo(rx, yt + span * 0.18));
                    rune.Ops.Add(PathOp.LineTo(rx + sign * rw, yt + span * 0.30));
                    rune.Ops.Add(PathOp.MoveTo(rx, yt + span * 0.44));
                    rune.Ops.Add(PathOp.LineTo(rx + sign * rw * 0.9, yt + span * 0.56));
                    rune.Ops.Add(PathOp.MoveTo(rx - rw * 0.65, yt + span * 0.72));
                    rune.Ops.Add(PathOp.LineTo(rx, yt + span * 0.80));
                    break;
                case 2:
                    rune.Ops.Add(PathOp.MoveTo(rx - rw, yt + span * 0.22));
                    rune.Ops.Add(PathOp.LineTo(rx, yt + span * 0.08));
                    rune.Ops.Add(PathOp.LineTo(rx + rw, yt + span * 0.22));
                    rune.Ops.Add(PathOp.MoveTo(rx - rw * 0.8, yt + span * 0.44));
                    rune.Ops.Add(PathOp.LineTo(rx + rw * 0.8, yt + span * 0.60));
                    rune.Ops.Add(PathOp.MoveTo(rx - rw * 0.8, yt + span * 0.68));
                    rune.Ops.Add(PathOp.LineTo(rx + rw * 0.8, yt + span * 0.52));
                    break;
                case 3:
                    rune.Ops.Add(PathOp.MoveTo(rx, yt + span * 0.12));
                    rune.Ops.Add(PathOp.LineTo(rx + rw, yt + span * 0.24));
                    rune.Ops.Add(PathOp.LineTo(rx, yt + span * 0.36));
                    rune.Ops.Add(PathOp.LineTo(rx - rw, yt + span * 0.24));
                    rune.Ops.Add(PathOp.Close());
                    rune.Ops.Add(PathOp.MoveTo(rx - rw, yt + span * 0.48));
                    rune.Ops.Add(PathOp.LineTo(rx, yt + span * 0.62));
                    rune.Ops.Add(PathOp.LineTo(rx + rw, yt + span * 0.48));
                    break;
                default:
                    rune.Ops.Add(PathOp.MoveTo(rx - rw * 1.1, yt + span * 0.28));
                    rune.Ops.Add(PathOp.LineTo(rx + rw * 1.1, yt + span * 0.28));
                    rune.Ops.Add(PathOp.MoveTo(rx - rw * 0.7, yt + span * 0.52));
                    rune.Ops.Add(PathOp.LineTo(rx + rw * 0.7, yt + span * 0.68));
                    break;
            }
            add(rune);
        }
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

    private static void AddOrganicReedCluster(PathSpec reeds, double baseX, double w, double h, double unit, double leanSign, int seed)
    {
        // Lush dense corner reed clump arching gracefully inward like current_splash.png (dx = 0..195 px)
        var rng = new Random(seed);
        var vh = h / 720.0;
        const int bladeCount = 54;
        for (var i = 0; i < bladeCount; i++)
        {
            var t = i / (double)(bladeCount - 1);
            var dx = (t * t * 172.0 + rng.NextDouble() * 34.0) * unit;
            var heightFrac = (1.0 - t * 0.52) * (0.22 + rng.NextDouble() * 0.30);
            if (i is 2 or 8 or 15 or 23)
            {
                heightFrac = 0.44 + rng.NextDouble() * 0.14;
            }
            var bh = heightFrac * 720.0 * vh;
            var lean = (rng.NextDouble() * 136.0 - 44.0) * unit;
            var baseW = (4.2 + (1.0 - t) * 8.0 + rng.NextDouble() * 3.0) * unit;

            var bx = baseX + leanSign * dx;
            if (bx < -12 || bx > w + 12) continue;
            AddTaperedBlade(reeds, bx, h, bh, lean, baseW, leanSign);
        }

        // Dense solid dark grass base hugging bottom-outer corner
        for (var i = 0; i < 20; i++)
        {
            var dx = (i * 9.0 + rng.NextDouble() * 7.5) * unit;
            var bh = (58.0 + (1.0 - i / 20.0) * 76.0 + rng.NextDouble() * 36.0) * vh;
            var lean = (rng.NextDouble() * 64.0 - 24.0) * unit;
            var baseW = (9.5 + rng.NextDouble() * 6.0) * unit;
            AddTaperedBlade(reeds, baseX + leanSign * dx, h, bh, lean, baseW, leanSign);
        }
    }

    private static void AddTaperedBlade(PathSpec path, double bx, double h, double bh, double lean, double baseW, double leanSign)
    {
        var tipX = bx + leanSign * lean;
        var tipY = h - bh;
        var c1x = bx + leanSign * lean * 0.16;
        var c1y = h - bh * 0.44;
        var c2x = bx + leanSign * lean * 0.66;
        var c2y = h - bh * 0.82;

        path.Ops.Add(PathOp.MoveTo(bx - baseW * 0.5, h + 4.0));
        path.Ops.Add(PathOp.CubicTo(c1x - baseW * 0.28, c1y, c2x - baseW * 0.06, c2y, tipX, tipY));
        path.Ops.Add(PathOp.CubicTo(c2x + baseW * 0.06, c2y, c1x + baseW * 0.30, c1y, bx + baseW * 0.5, h + 4.0));
        path.Ops.Add(PathOp.Close());
    }

    private static ColorRef Rgba(byte r, byte g, byte b, byte a) => ColorRef.FromRgba(r, g, b, a);
}
