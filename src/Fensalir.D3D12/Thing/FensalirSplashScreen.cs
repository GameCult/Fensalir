namespace Fensalir.D3D12.Thing;

using static Fensalir.D3D12.Thing.ThingSurfaceBuilder;

/// <summary>
/// Faithful Thing 2.1 vector recreation of the Fensalir splash artwork:
/// - <see cref="BuildCathedralSurface"/> builds the obsidian cathedral, sheer translucent etched
///   crystalline diamond spine, shrouded dark-glass spires dissolving softly upward into mist,
///   intricate stacked Elder Futhark runic columns, warm amber-gold spire embers, and crisp stepped
///   sanctuary dais.
/// - <see cref="BuildForegroundSurface"/> builds tall lush organic S-curved marsh reeds hugging
///   the outer edges, subtle reed fireflies, and understated HarfBuzz 15.2.0 typography.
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
                ("splash.title", new ThingRgba(236, 248, 255, 224)),
                ("splash.status", new ThingRgba(196, 228, 244, 218)),
            ],
            styles:
            [
                new ThingOverlayPass.ThingThemeStyleSpec(
                    Name: "splash.title",
                    Color: new ThingRgba(236, 248, 255, 228),
                    Size: 18.0f,
                    FontId: fontId,
                    Bold: true,
                    Shadow: new ThingDropShadow { offset_x = 0f, offset_y = 1f, blur_px = 6f, color = new ThingRgba(8, 26, 42, 225) }),
                new ThingOverlayPass.ThingThemeStyleSpec(
                    Name: "splash.status",
                    Color: new ThingRgba(198, 230, 246, 222),
                    Size: 11.0f,
                    FontId: fontId,
                    Shadow: new ThingDropShadow { offset_x = 0f, offset_y = 1f, blur_px = 5f, color = new ThingRgba(1, 3, 6, 250) }),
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

        // 1. Deep smoky glass monolith backing behind the central spine — dissolves softly into mist at top!
        AddMirror(sign =>
        {
            var innerBg = new PathSpec
            {
                Id = $"bg-monolith-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    X(sign * 44), Y(8), X(sign * 44), horizonY,
                    new GradientStop(0.00, Rgba(5, 16, 24, 0)),
                    new GradientStop(0.18, Rgba(8, 24, 34, 82)),
                    new GradientStop(0.55, Rgba(13, 36, 52, 148)),
                    new GradientStop(1.00, Rgba(20, 56, 78, 195))),
            };
            innerBg.Ops.Add(PathOp.MoveTo(X(0), horizonY));
            innerBg.Ops.Add(PathOp.LineTo(X(0), Y(8)));
            innerBg.Ops.Add(PathOp.LineTo(X(sign * 92), Y(84)));
            innerBg.Ops.Add(PathOp.LineTo(X(sign * 92), horizonY));
            innerBg.Ops.Add(PathOp.Close());
            AddLayer(innerBg);
        });

        // 2. Layered dark smoked-glass cathedral spires.
        //    Upper tips & outer needle rims dissolve smoothly to alpha=0 into the dark obsidian shroud;
        //    lower/mid hero bevels and magenta horizon wedges remain crisp and luminous.
        var spires = new (
            double dxIn, double dxOut, double yIn, double yOut,
            int hue, double bodyAlpha, double rimAlpha,
            double topFade, bool crispTop, bool crispOuter, bool crispInner, int flutes)[]
        {
            // Far outer ghost needle fading into dark mist
            (416, 430, 496, 520, 2, 0.16, 0.24, 0.56, false, false, true,  0),
            (382, 398, 428, 456, 2, 0.20, 0.30, 0.52, false, false, true,  0),
            // Low outer triangular magenta glass fin E (smoky plum glass + glowing rose rim)
            (308, 372, 494, 540, 2, 0.58, 0.86, 0.10, true,  true,  true,  2),
            // Tall slender outer needle piercing upward past fin E (soft tip fade!)
            (336, 354, 344, 378, 2, 0.30, 0.48, 0.50, false, false, true,  1),
            // Outer slender spire behind D
            (302, 324, 412, 444, 2, 0.34, 0.48, 0.40, false, false, true,  1),
            // Tall outer cyan-glinted blade spire C (reaches into mist around y=224)
            (250, 274, 224, 258, 1, 0.48, 0.62, 0.44, false, true,  true,  2),
            // Ghostly narrow spire between B and C
            (278, 298, 316, 352, 2, 0.28, 0.38, 0.50, false, false, true,  1),
            // Vibrant magenta glass tower B with smoky plum body & luminous pink base
            (206, 240, 404, 428, 2, 0.62, 0.84, 0.18, true,  true,  true,  2),
            // Slender upper tower behind B carrying warm gold embers
            (182, 204, 202, 238, 1, 0.38, 0.44, 0.52, false, false, true,  1),
            // Tall narrow atmospheric tower between A and B
            (158, 178, 148, 184, 0, 0.36, 0.34, 0.56, false, false, true,  1),
            // Tall hero rune spire A (dark glass + luminous etched rune column + bevel)
            (118, 146, 204, 236, 0, 0.62, 0.68, 0.30, true,  true,  true,  2),
            // Sloping broad mid-cathedral wing (signature diagonal cyan->pink bevel)
            (102, 184, 322, 396, 1, 0.56, 0.78, 0.12, true,  true,  true,  3),
            // Distant inner misty spire tiers dissolving high into the dark shroud
            (84,  112, 108, 144, 0, 0.28, 0.22, 0.62, false, false, true,  1),
            (60,  84,  28,  66,  0, 0.38, 0.24, 0.64, false, false, true,  1),
            (32,  58,  58,  96,  0, 0.42, 0.28, 0.60, false, false, true,  1),
            // Dark layered mid-lower buttress glass panels framing the central shrine
            (76,  118, 388, 426, 3, 0.86, 0.54, 0.08, true,  true,  true,  2),
            (126, 174, 412, 448, 3, 0.80, 0.50, 0.08, true,  true,  true,  2),
            (204, 236, 466, 492, 2, 0.60, 0.64, 0.08, true,  false, true,  1),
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
                var tf = s.topFade;

                var (topCol, midCol, botCol, rimTop, rimMid, rimBot) = s.hue switch
                {
                    0 => (
                        Rgba(10, 28, 40, (byte)(158 * aMul * (1.0 - tf * 0.88))),
                        Rgba(20, 56, 78, (byte)(206 * aMul)),
                        Rgba(34, 118, 152, (byte)(232 * aMul)),
                        Rgba(142, 232, 248, (byte)(224 * rMul * (1.0 - tf * 0.92))),
                        Rgba(74, 176, 210, (byte)(162 * rMul)),
                        Rgba(104, 212, 238, (byte)(202 * rMul))),
                    1 => (
                        Rgba(10, 22, 36, (byte)(152 * aMul * (1.0 - tf * 0.88))),
                        Rgba(22, 48, 72, (byte)(196 * aMul)),
                        Rgba(112, 44, 90, (byte)(224 * aMul)),
                        Rgba(150, 218, 246, (byte)(214 * rMul * (1.0 - tf * 0.90))),
                        Rgba(114, 98, 156, (byte)(138 * rMul)),
                        Rgba(228, 108, 176, (byte)(218 * rMul))),
                    2 => (
                        Rgba(18, 14, 34, (byte)(148 * aMul * (1.0 - tf * 0.90))),
                        Rgba(52, 24, 58, (byte)(196 * aMul)),
                        Rgba(214, 66, 138, (byte)(236 * aMul)),
                        Rgba(248, 158, 210, (byte)(236 * rMul * (1.0 - tf * 0.90))),
                        Rgba(186, 74, 140, (byte)(158 * rMul)),
                        Rgba(255, 130, 196, (byte)(244 * rMul))),
                    _ => (
                        Rgba(8, 18, 28, (byte)(200 * aMul * (1.0 - tf * 0.65))),
                        Rgba(14, 30, 46, (byte)(220 * aMul)),
                        Rgba(24, 52, 76, (byte)(236 * aMul)),
                        Rgba(114, 192, 222, (byte)(190 * rMul * (1.0 - tf * 0.60))),
                        Rgba(52, 110, 144, (byte)(128 * rMul)),
                        Rgba(94, 162, 194, (byte)(158 * rMul))),
                };

                var body = new PathSpec
                {
                    Id = $"sp-body-{i}-{(sign < 0 ? "L" : "R")}",
                    Width = w,
                    Height = h,
                    Fill = FillPaint.LinearGradient(
                        xMid, yIn, xMid, horizonY,
                        new GradientStop(0.0, topCol),
                        new GradientStop(Math.Min(0.45, 0.16 + tf * 0.45), midCol),
                        new GradientStop(1.0, botCol)),
                };
                body.Ops.Add(PathOp.MoveTo(xIn, horizonY));
                body.Ops.Add(PathOp.LineTo(xIn, yIn));
                body.Ops.Add(PathOp.LineTo(xOut, yOut));
                body.Ops.Add(PathOp.LineTo(xOut, horizonY));
                body.Ops.Add(PathOp.Close());
                AddLayer(body);

                // Subtle vertical glass sheen along inner bevel edge
                var bevelW = Math.Max(1.6, Math.Abs(s.dxOut - s.dxIn) * 0.25);
                var xBevel = X(sign * (s.dxIn + bevelW));
                var yBevel = yIn + (yOut - yIn) * (bevelW / Math.Max(1.0, s.dxOut - s.dxIn));
                var sheen = new PathSpec
                {
                    Id = $"sp-sheen-{i}-{(sign < 0 ? "L" : "R")}",
                    Width = w,
                    Height = h,
                    Fill = FillPaint.LinearGradient(
                        xIn, yIn, xIn, horizonY,
                        new GradientStop(0.0, Rgba(0, 0, 0, 0)),
                        new GradientStop(0.28, s.hue == 2 ? Rgba(252, 164, 214, (byte)(66 * rMul)) : Rgba(136, 234, 255, (byte)(72 * rMul))),
                        new GradientStop(0.68, s.hue == 2 ? Rgba(164, 56, 122, 34) : Rgba(36, 114, 146, 36)),
                        new GradientStop(1.0, Rgba(0, 0, 0, 0))),
                };
                sheen.Ops.Add(PathOp.MoveTo(xIn, horizonY));
                sheen.Ops.Add(PathOp.LineTo(xIn, yIn));
                sheen.Ops.Add(PathOp.LineTo(xBevel, yBevel));
                sheen.Ops.Add(PathOp.LineTo(xBevel, horizonY));
                sheen.Ops.Add(PathOp.Close());
                AddLayer(sheen);

                // Internal fluted obsidian glass pinstripes (architectural depth!)
                if (s.flutes > 0)
                {
                    var flutePath = new PathSpec
                    {
                        Id = $"sp-flutes-{i}-{(sign < 0 ? "L" : "R")}",
                        Width = w,
                        Height = h,
                        Stroke = new StrokeStyleSpec(Math.Max(0.55, 0.72 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                        Fill = FillPaint.LinearGradient(
                            xMid, yIn, xMid, horizonY,
                            new GradientStop(0.0, Rgba(0, 0, 0, 0)),
                            new GradientStop(0.32, s.hue == 2 ? Rgba(236, 142, 198, (byte)(44 * rMul)) : Rgba(122, 214, 236, (byte)(46 * rMul))),
                            new GradientStop(0.88, s.hue == 2 ? Rgba(242, 118, 186, (byte)(52 * rMul)) : Rgba(92, 194, 222, (byte)(48 * rMul))),
                            new GradientStop(1.0, Rgba(0, 0, 0, 0))),
                    };
                    for (var f = 1; f <= s.flutes; f++)
                    {
                        var ft = f / (double)(s.flutes + 1);
                        var fx = xIn + (xOut - xIn) * ft;
                        var fyTop = yIn + (yOut - yIn) * ft;
                        flutePath.Ops.Add(PathOp.MoveTo(fx, fyTop + 6.0 * unit));
                        flutePath.Ops.Add(PathOp.LineTo(fx, horizonY - 4.0 * unit));
                    }
                    AddLayer(flutePath);
                }

                // Vertical-gradient hairline rim stroke so upper spire tips dissolve naturally into mist!
                if (s.crispInner || s.crispTop || s.crispOuter)
                {
                    var rim = new PathSpec
                    {
                        Id = $"sp-rim-{i}-{(sign < 0 ? "L" : "R")}",
                        Width = w,
                        Height = h,
                        Stroke = new StrokeStyleSpec(Math.Max(0.7, 0.90 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                        Fill = FillPaint.LinearGradient(
                            xMid, yIn, xMid, horizonY,
                            new GradientStop(0.00, rimTop),
                            new GradientStop(Math.Clamp(0.18 + tf * 0.42, 0.14, 0.56), rimMid),
                            new GradientStop(1.00, rimBot)),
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

        // Signature floating angled magenta chevron cap (dx=204..226, y=356..396) + subtle lower echo
        AddMirror(sign =>
        {
            var chev = new PathSpec
            {
                Id = $"mag-chevron-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(Math.Max(0.8, 1.0 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = FillPaint.LinearGradient(
                    X(sign * 204), Y(396), X(sign * 226), Y(356),
                    new GradientStop(0.0, Rgba(242, 112, 186, 175)),
                    new GradientStop(1.0, Rgba(255, 194, 228, 220))),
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
                Stroke = new StrokeStyleSpec(Math.Max(0.75, 0.90 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = FillPaint.LinearGradient(
                    X(sign * 72), Y(240), X(sign * 120), Y(278),
                    new GradientStop(0.0, Rgba(158, 238, 250, 178)),
                    new GradientStop(1.0, Rgba(236, 112, 184, 168))),
            };
            wing.Ops.Add(PathOp.MoveTo(X(sign * 72), Y(240)));
            wing.Ops.Add(PathOp.LineTo(X(sign * 120), Y(278)));
            AddLayer(wing);
        });

        // 3. Ethereal carved Norse bind-rune columns etched delicately INTO the dark glass monoliths
        //    (clipped cleanly away from central Diamond 1 corners, connected by ultra-fine faint stave lines!)
        AddRuneColumn(AddLayer, X, Y, unit, dx: 46,  yTop720: 102, yBot720: 176, glyphCount: 6,  palette: 0, seed: 101, topFade: true,  withStem: true,  w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 73,  yTop720: 82,  yBot720: 204, glyphCount: 8,  palette: 0, seed: 202, topFade: true,  withStem: true,  w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 132, yTop720: 248, yBot720: 416, glyphCount: 11, palette: 0, seed: 303, topFade: true,  withStem: true,  w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 148, yTop720: 422, yBot720: 540, glyphCount: 7,  palette: 0, seed: 404, topFade: false, withStem: true,  w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 192, yTop720: 282, yBot720: 412, glyphCount: 8,  palette: 2, seed: 505, topFade: true,  withStem: false, w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 223, yTop720: 438, yBot720: 548, glyphCount: 7,  palette: 1, seed: 606, topFade: false, withStem: true,  w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 262, yTop720: 274, yBot720: 444, glyphCount: 11, palette: 0, seed: 707, topFade: true,  withStem: true,  w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 315, yTop720: 462, yBot720: 542, glyphCount: 5,  palette: 1, seed: 808, topFade: true,  withStem: false, w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 338, yTop720: 508, yBot720: 562, glyphCount: 4,  palette: 1, seed: 909, topFade: false, withStem: false, w, h);

        // Crisp tiny cyan cross-star flares punctuating blade spire C and hero spire A
        AddMirror(sign =>
        {
            var stars = new PathSpec
            {
                Id = $"spire-stars-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.Solid(224, 253, 255, 232),
            };
            // Primary star on blade spire C (dx=262, y=348)
            stars.Ops.Add(PathOp.Rect(X(sign * 262) - 4.8 * unit, Y(348) - 0.55 * unit, 9.6 * unit, 1.1 * unit));
            stars.Ops.Add(PathOp.Rect(X(sign * 262) - 0.65 * unit, Y(348) - 7.8 * unit, 1.3 * unit, 15.6 * unit));
            // Tiny micro-star on hero rune spire A (dx=132, y=314)
            stars.Ops.Add(PathOp.Rect(X(sign * 132) - 3.0 * unit, Y(314) - 0.45 * unit, 6.0 * unit, 0.9 * unit));
            stars.Ops.Add(PathOp.Rect(X(sign * 132) - 0.45 * unit, Y(314) - 4.6 * unit, 0.9 * unit, 9.2 * unit));
            AddLayer(stars);
        });

        // 4. Delicate vertical streams of tiny glowing amber-gold embers clinging tightly along spire shafts
        AddMirror(sign =>
        {
            var rng = new Random(7331);
            var emberGlow = new PathSpec
            {
                Id = $"gold-embers-outer-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.Solid(255, 184, 78, 205),
            };
            var emberCore = new PathSpec
            {
                Id = $"gold-embers-core-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.Solid(255, 242, 196, 248),
            };

            // (dxBase, yMin, yMax, count, jitterX) — strictly tucked on lit spire shafts, never empty sky!
            var streams = new (double dx, double yMin, double yMax, int count, double jitter)[]
            {
                (58,  106, 212, 6, 3.0),
                (85,  176, 368, 8, 3.5),
                (118, 242, 468, 7, 3.0),
                (156, 218, 412, 8, 3.5),
                (183, 214, 418, 12, 2.2),
                (204, 286, 462, 8, 3.0),
                (249, 268, 434, 7, 2.5),
                (278, 344, 492, 6, 2.8),
                (306, 428, 536, 4, 2.5),
            };

            foreach (var st in streams)
            {
                for (var k = 0; k < st.count; k++)
                {
                    var frac = (k + rng.NextDouble() * 0.72) / st.count;
                    var ex = X(sign * (st.dx + (rng.NextDouble() - 0.5) * 2.0 * st.jitter));
                    var ey = Y(st.yMin + frac * (st.yMax - st.yMin));
                    var isStreak = rng.NextDouble() < 0.42;
                    var ew = (isStreak ? 0.85 : 1.35 + rng.NextDouble() * 0.75) * unit;
                    var eh = (isStreak ? 3.2 + rng.NextDouble() * 4.8 : 1.35 + rng.NextDouble() * 0.95) * unit;
                    emberGlow.Ops.Add(PathOp.Rect(ex - ew * 0.5, ey - eh * 0.5, ew, eh));

                    if (rng.NextDouble() < 0.68)
                    {
                        var cw = Math.Max(0.75, ew * 0.65);
                        var ch = Math.Max(0.85, eh * 0.42);
                        emberCore.Ops.Add(PathOp.Rect(ex - cw * 0.5, ey - ch * 0.5, cw, ch));
                    }
                }
            }

            AddLayer(emberGlow);
            AddLayer(emberCore);
        });

        // Ultra-subtle floating pale-cyan micro-dust specks hovering near the upper spires
        AddMirror(sign =>
        {
            var motes = new PathSpec
            {
                Id = $"upper-motes-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.Solid(168, 224, 240, 128),
            };
            var pts = new (double dx, double y)[]
            {
                (96, 132), (144, 152), (172, 168), (218, 242), (242, 206),
                (292, 286), (326, 368), (362, 412), (112, 342), (168, 424),
            };
            foreach (var (dx, y) in pts)
            {
                var r = 1.0 * unit;
                motes.Ops.Add(PathOp.Rect(X(sign * dx) - r * 0.5, Y(y) - r * 0.5, r, r));
            }
            AddLayer(motes);
        });

        // 5. Central Crystalline Cathedral Spine (sheer smoky-teal cut facets + razor white-cyan rims!)
        // Very narrow luminous vertical sheath behind the lower diamonds (keeps top razor-thin!)
        var spineSheath = new PathSpec
        {
            Id = "spine-sheath",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx, Y(0), cx, horizonY,
                new GradientStop(0.00, Rgba(8, 38, 52, 0)),
                new GradientStop(0.28, Rgba(14, 78, 102, 26)),
                new GradientStop(0.64, Rgba(30, 154, 186, 68)),
                new GradientStop(0.95, Rgba(98, 220, 242, 138)),
                new GradientStop(1.00, Rgba(225, 252, 255, 210))),
        };
        spineSheath.Ops.Add(PathOp.Rect(X(-5.5), Y(0), 11 * unit, horizonY));
        AddLayer(spineSheath);

        // Topmost delicate open peak chevron above the prism (matches GT's clean cathedral gable!)
        var peakChev = new PathSpec
        {
            Id = "peak-chevron",
            Width = w,
            Height = h,
            Stroke = new StrokeStyleSpec(Math.Max(0.7, 0.85 * unit), StrokeCap.Butt, StrokeJoin.Miter),
            Fill = FillPaint.LinearGradient(
                cx, Y(52), cx, Y(122),
                new GradientStop(0.00, Rgba(196, 246, 255, 195)),
                new GradientStop(0.55, Rgba(102, 198, 222, 118)),
                new GradientStop(1.00, Rgba(24, 88, 112, 0))),
        };
        peakChev.Ops.Add(PathOp.MoveTo(cx - 46 * unit, Y(112)));
        peakChev.Ops.Add(PathOp.LineTo(cx, Y(54)));
        peakChev.Ops.Add(PathOp.LineTo(cx + 46 * unit, Y(112)));
        AddLayer(peakChev);

        // Tall sheer faceted hexagonal prism melting seamlessly down into Diamond 1 (NO hard bottom bar!)
        AddFacetedPrism(AddLayer, cx, Y(96), Y(130), Y(236), 31 * unit, unit, w, h);

        // Diamond 1: Main huge upper sheer smoky-teal crystal (top 162, sides +-74 at 238, bot 316)
        AddFacetedDiamond(AddLayer, cx, Y(162), Y(238), Y(316), 74 * unit, 1.22 * unit,
            fillAlpha: 44, rimBright: Rgba(226, 254, 255, 246), rimMid: Rgba(102, 214, 238, 206),
            w, h, "d1", addInternalFacets: true);

        // Inner nested mini-diamond tucked in lower half of D1 (236 -> +-35 at 276 -> 316)
        AddFacetedDiamond(AddLayer, cx, Y(236), Y(276), Y(316), 35 * unit, 1.15 * unit,
            fillAlpha: 64, rimBright: Rgba(238, 255, 255, 248), rimMid: Rgba(122, 232, 248, 218),
            w, h, "d1-inner", addInternalFacets: false);

        // Diamond 2: Second main diamond (316 -> +-52 at 364 -> 426) with cool periwinkle-ice rim
        AddFacetedDiamond(AddLayer, cx, Y(316), Y(364), Y(426), 52 * unit, 1.3 * unit,
            fillAlpha: 72, rimBright: Rgba(242, 255, 255, 255), rimMid: Rgba(168, 216, 255, 236),
            w, h, "d2", addInternalFacets: true);

        // Diamond 3: Lower-mid stacked diamond (390 -> +-40 at 434 -> 480)
        AddFacetedDiamond(AddLayer, cx, Y(390), Y(434), Y(480), 40 * unit, 1.28 * unit,
            fillAlpha: 102, rimBright: Rgba(246, 255, 255, 255), rimMid: Rgba(144, 238, 255, 236),
            w, h, "d3", addInternalFacets: false);

        // Diamond 4: Tight bright lower diamond (438 -> +-38 at 480 -> 520)
        AddFacetedDiamond(AddLayer, cx, Y(438), Y(480), Y(520), 38 * unit, 1.32 * unit,
            fillAlpha: 112, rimBright: Rgba(250, 255, 255, 255), rimMid: Rgba(166, 246, 255, 244),
            w, h, "d4", addInternalFacets: false);

        // Diamond 5: Sanctuary base crystal plunging into the dais steps (488 -> +-46 at 528 -> 568)
        AddFacetedDiamond(AddLayer, cx, Y(488), Y(528), Y(568), 46 * unit, 1.38 * unit,
            fillAlpha: 118, rimBright: Rgba(252, 255, 255, 255), rimMid: Rgba(174, 248, 255, 248),
            w, h, "d5", addInternalFacets: false);

        // Delicate glowing Norse runic filigree etched inside Diamonds D1, D1-inner, D2, D3, D4!
        AddCentralDiamondRunes(AddLayer, X, Y, unit, w, h);

        // Tight white-cyan focal intersection glints down the crystalline axis
        foreach (var fy in new[] { 162.0, 316.0, 426.0, 480.0, 520.0 })
        {
            AddLayer(BuildRadialGlow(cx, Y(fy), 13.0 * unit,
                new GradientStop(0.0, Rgba(255, 255, 255, 214)),
                new GradientStop(0.45, Rgba(106, 236, 255, 68)),
                new GradientStop(1.0, Rgba(12, 82, 128, 0))));
        }

        // Razor-thin central vertical light needle piercing straight up to y=0 at crisp full brightness!
        var needle = new PathSpec
        {
            Id = "spine-needle",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx, Y(0), cx, horizonY,
                new GradientStop(0.00, Rgba(168, 238, 252, 236)),
                new GradientStop(0.18, Rgba(236, 253, 255, 250)),
                new GradientStop(0.95, Rgba(255, 255, 255, 255)),
                new GradientStop(1.00, Rgba(255, 255, 255, 255))),
        };
        needle.Ops.Add(PathOp.Rect(cx - 0.85 * unit, 0.0, Math.Max(1.3, 1.7 * unit), horizonY));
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

        // Lush tall organic curved marsh reeds rising gracefully past the horizon up to y ~ 0.46..0.58
        var reeds = new PathSpec
        {
            Id = "fg-reeds",
            Width = w,
            Height = h,
            Fill = FillPaint.Solid(1, 2, 4, 255),
        };
        AddOrganicReedCluster(reeds, baseX: 0.0, w: w, h: h, unit: unit, leanSign: 1.0, seed: 23);
        AddOrganicReedCluster(reeds, baseX: w,   w: w, h: h, unit: unit, leanSign: -1.0, seed: 59);
        root.Children.Add(PlaceAbsolute("fg-reeds-box", 0.0, 0.0, w, h, reeds));

        // Secondary tufted marsh grass cluster near left x~185..245 with subtle cyan backlit rim
        var tuft = new PathSpec
        {
            Id = "fg-tuft-highlight",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                185 * unit, 520 * (h / 720.0), 245 * unit, h,
                new GradientStop(0.0, Rgba(58, 128, 156, 138)),
                new GradientStop(0.55, Rgba(8, 18, 26, 228)),
                new GradientStop(1.0, Rgba(1, 2, 4, 254))),
        };
        var tuftBlades = new (double dx, double bh, double arch, double sway, double bw)[]
        {
            (188, 178, -26, -12, 3.0), (196, 196, -14, 18, 2.7), (205, 168, 14, -14, 2.9),
            (214, 188, 28, 12, 2.6),   (224, 148, 36, -10, 2.4), (235, 128, 22, 16, 2.2),
            (244, 108, 42, 8, 2.0),
        };
        foreach (var b in tuftBlades)
        {
            AddOrganicBlade(tuft, b.dx * unit, h, b.bh * (h / 720.0), b.arch * unit, b.sway * unit, b.bw * unit, 1.0);
        }
        root.Children.Add(PlaceAbsolute("fg-tuft-box", 0.0, 0.0, w, h, tuft));

        // Tiny delicate warm amber-gold reed fireflies tucked subtly near the lower reed stems
        var fireflies = new PathSpec
        {
            Id = "fg-reed-fireflies",
            Width = w,
            Height = h,
            Fill = FillPaint.Solid(255, 214, 128, 205),
        };
        var ffPts = new (double x, double y, double r)[]
        {
            (38, 654, 1.05), (78, 682, 0.95), (112, 666, 0.90), (156, 688, 0.95), (196, 694, 1.05),
            (1086, 690, 1.0), (1134, 668, 1.05), (1176, 686, 0.90), (1216, 660, 1.1), (1248, 678, 0.95),
        };
        foreach (var (fx, fy, fr) in ffPts)
        {
            var sz = fr * unit;
            fireflies.Ops.Add(PathOp.Circle(fx * unit, fy * (h / 720.0), sz));
        }
        root.Children.Add(PlaceAbsolute("fg-fireflies-box", 0.0, 0.0, w, h, fireflies));

        // Understated HarfBuzz 15.2.0 typography tucked cleanly near bottom edge
        var cx = w * 0.5;
        root.Children.Add(PlaceAbsolute(
            "fg-text-scrim", 0.0, 0.0, w, h,
            BuildRadialGlow(cx, h * 0.948, 92.0 * unit,
                new GradientStop(0.0, Rgba(0, 1, 3, 118)),
                new GradientStop(0.60, Rgba(0, 1, 3, 44)),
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
                new GradientStop(0.00, Rgba(14, 52, 72, 92)),
                new GradientStop(0.55, Rgba(22, 78, 102, 102)),
                new GradientStop(0.84, Rgba(28, 96, 120, 48)),
                new GradientStop(1.00, Rgba(28, 96, 120, 0))),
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
                new GradientStop(0.00, Rgba(42, 128, 154, 102)),
                new GradientStop(0.55, Rgba(30, 104, 130, 98)),
                new GradientStop(0.84, Rgba(44, 132, 156, 44)),
                new GradientStop(1.00, Rgba(44, 132, 156, 0))),
        };
        right.Ops.Add(PathOp.MoveTo(cx, yTop));
        right.Ops.Add(PathOp.LineTo(cx + halfW, yShoulder));
        right.Ops.Add(PathOp.LineTo(cx + halfW, yBot));
        right.Ops.Add(PathOp.LineTo(cx, yBot));
        right.Ops.Add(PathOp.Close());
        add(right);

        // Rim dissolves gently toward yBot so NO harsh cyan rectangle cuts inside Diamond 1
        var rim = new PathSpec
        {
            Id = "prism-rim",
            Width = w,
            Height = h,
            Stroke = new StrokeStyleSpec(Math.Max(0.8, 1.0 * unit), StrokeCap.Butt, StrokeJoin.Miter),
            Fill = FillPaint.LinearGradient(
                cx, yTop, cx, yBot,
                new GradientStop(0.00, Rgba(214, 248, 255, 224)),
                new GradientStop(0.45, Rgba(92, 200, 226, 158)),
                new GradientStop(0.80, Rgba(74, 178, 204, 72)),
                new GradientStop(1.00, Rgba(42, 122, 148, 0))),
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
        double w, double h, string tag, bool addInternalFacets)
    {
        var left = new PathSpec
        {
            Id = $"{tag}-left",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx - halfW, yTop, cx, yBot,
                new GradientStop(0.0, Rgba(12, 48, 68, fillAlpha)),
                new GradientStop(0.52, Rgba(26, 98, 126, (byte)(fillAlpha * 0.90))),
                new GradientStop(1.0, Rgba(64, 186, 214, fillAlpha))),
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
                new GradientStop(0.0, Rgba(34, 124, 154, fillAlpha)),
                new GradientStop(0.52, Rgba(48, 154, 184, (byte)(fillAlpha * 0.94))),
                new GradientStop(1.0, Rgba(114, 224, 246, fillAlpha))),
        };
        right.Ops.Add(PathOp.MoveTo(cx, yTop));
        right.Ops.Add(PathOp.LineTo(cx + halfW, yMid));
        right.Ops.Add(PathOp.LineTo(cx, yBot));
        right.Ops.Add(PathOp.Close());
        add(right);

        if (addInternalFacets)
        {
            // Asymmetric smoky obsidian shadow shard inside the cut crystal face for 3D refractive depth!
            var shard = new PathSpec
            {
                Id = $"{tag}-shadow-shard",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    cx - halfW * 0.6, yTop + (yMid - yTop) * 0.4, cx + halfW * 0.6, yBot,
                    new GradientStop(0.0, Rgba(2, 10, 16, 98)),
                    new GradientStop(0.55, Rgba(4, 22, 32, 54)),
                    new GradientStop(1.0, Rgba(8, 42, 58, 0))),
            };
            shard.Ops.Add(PathOp.MoveTo(cx - halfW * 0.14, yTop + (yMid - yTop) * 0.28));
            shard.Ops.Add(PathOp.LineTo(cx + halfW * 0.66, yMid - (yMid - yTop) * 0.12));
            shard.Ops.Add(PathOp.LineTo(cx + halfW * 0.18, yBot - (yBot - yMid) * 0.28));
            shard.Ops.Add(PathOp.LineTo(cx - halfW * 0.56, yMid + (yBot - yMid) * 0.08));
            shard.Ops.Add(PathOp.Close());
            add(shard);

            var facet = new PathSpec
            {
                Id = $"{tag}-facet-lines",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(Math.Max(0.55, strokeW * 0.48), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = FillPaint.LinearGradient(
                    cx, yTop, cx, yBot,
                    new GradientStop(0.0, Rgba(168, 242, 255, 80)),
                    new GradientStop(0.5, Rgba(74, 182, 212, 36)),
                    new GradientStop(1.0, Rgba(184, 246, 255, 80))),
            };
            facet.Ops.Add(PathOp.MoveTo(cx - halfW * 0.55, (yTop + yMid) * 0.5));
            facet.Ops.Add(PathOp.LineTo(cx, yMid));
            facet.Ops.Add(PathOp.LineTo(cx + halfW * 0.55, (yTop + yMid) * 0.5));
            facet.Ops.Add(PathOp.MoveTo(cx - halfW * 0.45, (yMid + yBot) * 0.5));
            facet.Ops.Add(PathOp.LineTo(cx, yMid));
            facet.Ops.Add(PathOp.LineTo(cx + halfW * 0.45, (yMid + yBot) * 0.5));
            add(facet);
        }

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

    private static void AddCentralDiamondRunes(
        Action<PathSpec> add, Func<double, double> X, Func<double, double> Y, double unit, double w, double h)
    {
        // Bright delicate geometric runic filigree stacked down the central crystal spine!
        var stroke = Math.Max(0.75, 0.95 * unit);
        var bright = new PathSpec
        {
            Id = "spine-runes-bright",
            Width = w,
            Height = h,
            Stroke = new StrokeStyleSpec(stroke, StrokeCap.Butt, StrokeJoin.Miter),
            Fill = FillPaint.Solid(226, 253, 255, 224),
        };
        var soft = new PathSpec
        {
            Id = "spine-runes-soft",
            Width = w,
            Height = h,
            Stroke = new StrokeStyleSpec(Math.Max(0.65, 0.80 * unit), StrokeCap.Butt, StrokeJoin.Miter),
            Fill = FillPaint.Solid(138, 232, 248, 168),
        };

        // Inside Diamond 1 (y=186..234): Algiz + Tiwaz chevrons hugging the spine
        bright.Ops.Add(PathOp.MoveTo(X(-10), Y(198)));
        bright.Ops.Add(PathOp.LineTo(X(0), Y(188)));
        bright.Ops.Add(PathOp.LineTo(X(10), Y(198)));
        bright.Ops.Add(PathOp.MoveTo(X(-7), Y(214)));
        bright.Ops.Add(PathOp.LineTo(X(0), Y(205)));
        bright.Ops.Add(PathOp.LineTo(X(7), Y(214)));
        soft.Ops.Add(PathOp.MoveTo(X(-11), Y(226)));
        soft.Ops.Add(PathOp.LineTo(X(0), Y(219)));
        soft.Ops.Add(PathOp.LineTo(X(11), Y(226)));

        // Inside D1 inner mini-diamond (y=248..304): delicate runic sigil
        bright.Ops.Add(PathOp.MoveTo(X(-7), Y(262)));
        bright.Ops.Add(PathOp.LineTo(X(0), Y(252)));
        bright.Ops.Add(PathOp.LineTo(X(7), Y(262)));
        bright.Ops.Add(PathOp.MoveTo(X(0), Y(274)));
        bright.Ops.Add(PathOp.LineTo(X(8), Y(282)));
        bright.Ops.Add(PathOp.LineTo(X(-5), Y(292)));
        soft.Ops.Add(PathOp.MoveTo(X(-8), Y(280)));
        soft.Ops.Add(PathOp.LineTo(X(6), Y(272)));

        // Inside Diamond 2 (y=330..412): iconic bold glowing Elder Futhark stave
        bright.Ops.Add(PathOp.MoveTo(X(0), Y(334)));
        bright.Ops.Add(PathOp.LineTo(X(0), Y(408)));
        bright.Ops.Add(PathOp.MoveTo(X(-12), Y(356)));
        bright.Ops.Add(PathOp.LineTo(X(0), Y(343)));
        bright.Ops.Add(PathOp.LineTo(X(12), Y(356)));
        bright.Ops.Add(PathOp.MoveTo(X(-9), Y(368)));
        bright.Ops.Add(PathOp.LineTo(X(9), Y(384)));
        bright.Ops.Add(PathOp.MoveTo(X(0), Y(372)));
        bright.Ops.Add(PathOp.LineTo(X(10), Y(366)));
        soft.Ops.Add(PathOp.MoveTo(X(-7), Y(394)));
        soft.Ops.Add(PathOp.LineTo(X(0), Y(386)));
        soft.Ops.Add(PathOp.LineTo(X(7), Y(394)));

        // Inside Diamond 3 (y=406..466): delicate glowing filigree
        bright.Ops.Add(PathOp.MoveTo(X(-8), Y(448)));
        bright.Ops.Add(PathOp.LineTo(X(0), Y(439)));
        bright.Ops.Add(PathOp.LineTo(X(8), Y(448)));
        soft.Ops.Add(PathOp.MoveTo(X(-6), Y(460)));
        soft.Ops.Add(PathOp.LineTo(X(6), Y(452)));

        // Inside Diamond 4 (y=456..504): tiny radiant tick-glyph
        bright.Ops.Add(PathOp.MoveTo(X(-7), Y(492)));
        bright.Ops.Add(PathOp.LineTo(X(0), Y(484)));
        bright.Ops.Add(PathOp.LineTo(X(7), Y(492)));

        add(soft);
        add(bright);
    }

    private static void AddRuneColumn(
        Action<PathSpec> add,
        Func<double, double> X,
        Func<double, double> Y,
        double unit,
        double dx,
        double yTop720,
        double yBot720,
        int glyphCount,
        int palette,
        int seed,
        bool topFade,
        bool withStem,
        double w,
        double h)
    {
        // Ethereal low-glare rune palettes carved INTO the dark glass (never garish neon billboards!)
        var (bCol, dCol) = palette switch
        {
            1 => ((R: (byte)242, G: (byte)176, B: (byte)216, A: (byte)146), (R: (byte)184, G: (byte)86,  B: (byte)146, A: (byte)76)),
            2 => ((R: (byte)180, G: (byte)230, B: (byte)244, A: (byte)132), (R: (byte)212, G: (byte)112, B: (byte)168, A: (byte)74)),
            _ => ((R: (byte)174, G: (byte)238, B: (byte)248, A: (byte)150), (R: (byte)64,  G: (byte)162, B: (byte)188, A: (byte)78)),
        };

        foreach (var sign in new[] { -1.0, 1.0 })
        {
            var rng = new Random(seed);
            var rx = X(sign * dx);
            var yt = Y(yTop720);
            var yb = Y(yBot720);
            var cellH = (yb - yt) / Math.Max(1, glyphCount);
            // Delicate compact carved glyphs (thinner & smaller than textbook lettering!)
            var gh = Math.Clamp(cellH * 0.60, 5.2 * unit, 9.0 * unit);
            var gw = Math.Clamp(gh * 0.36, 1.9 * unit, 3.6 * unit);

            if (withStem)
            {
                var stem = new PathSpec
                {
                    Id = $"runestem-{(int)dx}-{(sign < 0 ? "L" : "R")}",
                    Width = w,
                    Height = h,
                    Stroke = new StrokeStyleSpec(Math.Max(0.45, 0.56 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                    Fill = FillPaint.LinearGradient(
                        rx, yt, rx, yb,
                        new GradientStop(0.00, Rgba(dCol.R, dCol.G, dCol.B, 0)),
                        new GradientStop(0.28, Rgba(dCol.R, dCol.G, dCol.B, (byte)(dCol.A * 0.72))),
                        new GradientStop(0.76, Rgba(dCol.R, dCol.G, dCol.B, (byte)(dCol.A * 0.85))),
                        new GradientStop(1.00, Rgba(dCol.R, dCol.G, dCol.B, 0))),
                };
                stem.Ops.Add(PathOp.MoveTo(rx, yt));
                stem.Ops.Add(PathOp.LineTo(rx, yb));
                add(stem);
            }

            var bright = new PathSpec
            {
                Id = $"runecol-b-{(int)dx}-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(Math.Max(0.55, 0.70 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = topFade
                    ? FillPaint.LinearGradient(
                        rx, yt, rx, yb,
                        new GradientStop(0.00, Rgba(bCol.R, bCol.G, bCol.B, 6)),
                        new GradientStop(0.36, Rgba(bCol.R, bCol.G, bCol.B, (byte)(bCol.A * 0.76))),
                        new GradientStop(0.84, Rgba(bCol.R, bCol.G, bCol.B, bCol.A)),
                        new GradientStop(1.00, Rgba(bCol.R, bCol.G, bCol.B, 52)))
                    : FillPaint.LinearGradient(
                        rx, yt, rx, yb,
                        new GradientStop(0.00, Rgba(bCol.R, bCol.G, bCol.B, 64)),
                        new GradientStop(0.30, Rgba(bCol.R, bCol.G, bCol.B, bCol.A)),
                        new GradientStop(1.00, Rgba(bCol.R, bCol.G, bCol.B, 58))),
            };

            var dim = new PathSpec
            {
                Id = $"runecol-d-{(int)dx}-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(Math.Max(0.48, 0.58 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = topFade
                    ? FillPaint.LinearGradient(
                        rx, yt, rx, yb,
                        new GradientStop(0.00, Rgba(dCol.R, dCol.G, dCol.B, 4)),
                        new GradientStop(0.42, Rgba(dCol.R, dCol.G, dCol.B, dCol.A)),
                        new GradientStop(1.00, Rgba(dCol.R, dCol.G, dCol.B, 34)))
                    : FillPaint.Solid(dCol.R, dCol.G, dCol.B, dCol.A),
            };

            for (var g = 0; g < glyphCount; g++)
            {
                var gy = yt + (g + 0.5) * cellH;
                var runeId = rng.Next(10);
                var isBright = rng.NextDouble() < 0.50;
                var target = isBright ? bright : dim;
                var xShift = withStem ? 0.0 : (rng.NextDouble() - 0.5) * 1.2 * unit;
                EmitElderFutharkGlyph(target, rx + xShift, gy, gw, gh, runeId, sign);
            }

            add(dim);
            add(bright);
        }
    }

    private static void EmitElderFutharkGlyph(PathSpec p, double cx, double cy, double hw, double h, int id, double sign)
    {
        var yt = cy - h * 0.5;
        var yb = cy + h * 0.5;
        var ym = cy;
        var s = sign;

        void Stave()
        {
            p.Ops.Add(PathOp.MoveTo(cx, yt));
            p.Ops.Add(PathOp.LineTo(cx, yb));
        }

        switch (id)
        {
            case 0: // Algiz (protection)
                Stave();
                p.Ops.Add(PathOp.MoveTo(cx - hw, yt + h * 0.28));
                p.Ops.Add(PathOp.LineTo(cx, yt + h * 0.50));
                p.Ops.Add(PathOp.LineTo(cx + hw, yt + h * 0.28));
                break;
            case 1: // Fehu (wealth / flame)
                Stave();
                p.Ops.Add(PathOp.MoveTo(cx, yt + h * 0.22));
                p.Ops.Add(PathOp.LineTo(cx + s * hw, yt + h * 0.04));
                p.Ops.Add(PathOp.MoveTo(cx, yt + h * 0.52));
                p.Ops.Add(PathOp.LineTo(cx + s * hw * 0.88, yt + h * 0.34));
                break;
            case 2: // Ansuz (breath / wisdom)
                Stave();
                p.Ops.Add(PathOp.MoveTo(cx, yt + h * 0.10));
                p.Ops.Add(PathOp.LineTo(cx + s * hw, yt + h * 0.32));
                p.Ops.Add(PathOp.MoveTo(cx, yt + h * 0.44));
                p.Ops.Add(PathOp.LineTo(cx + s * hw, yt + h * 0.66));
                break;
            case 3: // Raido (journey)
                Stave();
                p.Ops.Add(PathOp.MoveTo(cx, yt));
                p.Ops.Add(PathOp.LineTo(cx + s * hw, yt + h * 0.26));
                p.Ops.Add(PathOp.LineTo(cx, yt + h * 0.50));
                p.Ops.Add(PathOp.LineTo(cx + s * hw, yb));
                break;
            case 4: // Tiwaz (spear)
                Stave();
                p.Ops.Add(PathOp.MoveTo(cx - hw, yt + h * 0.30));
                p.Ops.Add(PathOp.LineTo(cx, yt));
                p.Ops.Add(PathOp.LineTo(cx + hw, yt + h * 0.30));
                break;
            case 5: // Sowilo (sun / lightning)
                p.Ops.Add(PathOp.MoveTo(cx - s * hw * 0.75, yt));
                p.Ops.Add(PathOp.LineTo(cx + s * hw * 0.75, yt + h * 0.36));
                p.Ops.Add(PathOp.LineTo(cx - s * hw * 0.75, yt + h * 0.64));
                p.Ops.Add(PathOp.LineTo(cx + s * hw * 0.75, yb));
                break;
            case 6: // Othala (heritage)
                p.Ops.Add(PathOp.MoveTo(cx - hw * 0.75, yb));
                p.Ops.Add(PathOp.LineTo(cx + hw * 0.75, ym));
                p.Ops.Add(PathOp.LineTo(cx, yt));
                p.Ops.Add(PathOp.LineTo(cx - hw * 0.75, ym));
                p.Ops.Add(PathOp.LineTo(cx + hw * 0.75, yb));
                break;
            case 7: // Isa + cross spark
                Stave();
                p.Ops.Add(PathOp.MoveTo(cx - hw * 0.65, ym));
                p.Ops.Add(PathOp.LineTo(cx + hw * 0.65, ym));
                break;
            case 8: // Berkano (birch)
                Stave();
                p.Ops.Add(PathOp.MoveTo(cx, yt));
                p.Ops.Add(PathOp.LineTo(cx + s * hw * 0.85, yt + h * 0.25));
                p.Ops.Add(PathOp.LineTo(cx, ym));
                p.Ops.Add(PathOp.LineTo(cx + s * hw * 0.85, yt + h * 0.75));
                p.Ops.Add(PathOp.LineTo(cx, yb));
                break;
            default: // Gebo (gift / cross)
                p.Ops.Add(PathOp.MoveTo(cx - hw * 0.85, yt + h * 0.10));
                p.Ops.Add(PathOp.LineTo(cx + hw * 0.85, yb - h * 0.10));
                p.Ops.Add(PathOp.MoveTo(cx + hw * 0.85, yt + h * 0.10));
                p.Ops.Add(PathOp.LineTo(cx - hw * 0.85, yb - h * 0.10));
                break;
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
        // Tall wild marsh sedge curving gracefully both inward & outward with drooping organic tips!
        var rng = new Random(seed);
        var vh = h / 720.0;
        const int bladeCount = 74;
        for (var i = 0; i < bladeCount; i++)
        {
            var t = i / (double)(bladeCount - 1);
            var dx = (t * t * 194.0 + rng.NextDouble() * 34.0) * unit;
            var heightFrac = (1.0 - t * 0.50) * (0.20 + rng.NextDouble() * 0.30);
            if (i % 6 == 0 && t < 0.68)
            {
                heightFrac = 0.42 + rng.NextDouble() * 0.14;
            }
            var bh = heightFrac * 720.0 * vh;

            // Organic mixed direction: ~42% gently curve inward, ~38% sweep outward, ~20% tall upright droop!
            var roll = rng.NextDouble();
            var arch = roll < 0.42
                ? (30.0 + rng.NextDouble() * 112.0) * unit
                : roll < 0.80
                    ? -(22.0 + rng.NextDouble() * 88.0) * unit
                    : (rng.NextDouble() * 36.0 - 18.0) * unit;
            var sway = (rng.NextDouble() * 64.0 - 32.0) * unit;
            var baseW = (2.8 + (1.0 - t) * 7.2 + rng.NextDouble() * 2.8) * unit;

            var bx = baseX + leanSign * dx;
            if (bx < -16 || bx > w + 16) continue;
            AddOrganicBlade(reeds, bx, h, bh, arch, sway, baseW, leanSign);
        }

        // Dense solid dark marsh grass bank hugging the bottom outer corner
        for (var i = 0; i < 24; i++)
        {
            var dx = (i * 8.5 + rng.NextDouble() * 8.0) * unit;
            var bh = (58.0 + (1.0 - i / 24.0) * 86.0 + rng.NextDouble() * 44.0) * vh;
            var arch = (rng.NextDouble() * 88.0 - 32.0) * unit;
            var sway = (rng.NextDouble() * 42.0 - 21.0) * unit;
            var baseW = (8.5 + rng.NextDouble() * 6.0) * unit;
            AddOrganicBlade(reeds, baseX + leanSign * dx, h, bh, arch, sway, baseW, leanSign);
        }
    }

    private static void AddOrganicBlade(
        PathSpec path, double bx, double h, double bh, double arch, double sway, double baseW, double leanSign)
    {
        // Graceful quadratic-feel S-curve/arch with hair-thin wispy tip
        var tipX = bx + leanSign * arch;
        var tipY = h - bh;
        var c1x = bx + leanSign * (arch * 0.14 + sway * 0.42);
        var c1y = h - bh * 0.40;
        var c2x = bx + leanSign * (arch * 0.56 - sway * 0.16);
        var c2y = h - bh * 0.78;

        path.Ops.Add(PathOp.MoveTo(bx - baseW * 0.5, h + 4.0));
        path.Ops.Add(PathOp.CubicTo(c1x - baseW * 0.30, c1y, c2x - baseW * 0.05, c2y, tipX, tipY));
        path.Ops.Add(PathOp.CubicTo(c2x + baseW * 0.05, c2y, c1x + baseW * 0.32, c1y, bx + baseW * 0.5, h + 4.0));
        path.Ops.Add(PathOp.Close());
    }

    private static ColorRef Rgba(byte r, byte g, byte b, byte a) => ColorRef.FromRgba(r, g, b, a);
}
