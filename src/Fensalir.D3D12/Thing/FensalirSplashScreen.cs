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
            HitMode = HitMode.Ignore,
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

        // 1. Deep smoky petrol-teal monolith backing behind the central spine — packs tightly behind D1!
        AddMirror(sign =>
        {
            var innerBg = new PathSpec
            {
                Id = $"bg-monolith-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    X(sign * 44), Y(8), X(sign * 44), horizonY,
                    new GradientStop(0.00, Rgba(5, 16, 22, 0)),
                    new GradientStop(0.18, Rgba(8, 24, 34, 88)),
                    new GradientStop(0.55, Rgba(12, 34, 48, 152)),
                    new GradientStop(1.00, Rgba(16, 44, 62, 198))),
            };
            innerBg.Ops.Add(PathOp.MoveTo(X(0), horizonY));
            innerBg.Ops.Add(PathOp.LineTo(X(0), Y(8)));
            innerBg.Ops.Add(PathOp.LineTo(X(sign * 92), Y(84)));
            innerBg.Ops.Add(PathOp.LineTo(X(sign * 92), horizonY));
            innerBg.Ops.Add(PathOp.Close());
            AddLayer(innerBg);

            // Inner shoulder bevel glass packed tight behind Diamond 1 so diagonal wing lines bridge REAL geometry!
            var d1Backing = new PathSpec
            {
                Id = $"d1-backing-pane-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    X(sign * 56), Y(188), X(sign * 112), Y(480),
                    new GradientStop(0.00, Rgba(10, 26, 36, 128)),
                    new GradientStop(0.32, Rgba(14, 38, 52, 178)),
                    new GradientStop(0.75, Rgba(10, 26, 38, 212)),
                    new GradientStop(1.00, Rgba(6, 14, 22, 232))),
            };
            d1Backing.Ops.Add(PathOp.MoveTo(X(sign * 44), Y(188)));
            d1Backing.Ops.Add(PathOp.LineTo(X(sign * 110), Y(262)));
            d1Backing.Ops.Add(PathOp.LineTo(X(sign * 110), horizonY));
            d1Backing.Ops.Add(PathOp.LineTo(X(sign * 44), horizonY));
            d1Backing.Ops.Add(PathOp.Close());
            AddLayer(d1Backing);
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
            // Low outer triangular dusty-rose glass fin E (muted plum body + soft blush rim)
            (308, 372, 494, 540, 2, 0.56, 0.78, 0.14, true,  true,  true,  2),
            // Tall slender outer needle piercing upward past fin E (soft tip fade!)
            (336, 354, 344, 378, 2, 0.28, 0.44, 0.54, false, false, true,  1),
            // Outer slender spire behind D (darker obsidian divider!)
            (296, 318, 412, 444, 3, 0.54, 0.42, 0.42, false, false, true,  1),
            // Tall outer cyan-glinted blade spire C (reaches into mist around y=224)
            (250, 274, 224, 258, 1, 0.48, 0.58, 0.46, false, true,  true,  2),
            // Ghostly narrow dark divider spire between B and C
            (274, 294, 316, 352, 3, 0.48, 0.34, 0.52, false, false, true,  1),
            // Dusty-rose glass tower B with muted plum body & localized warm rose base
            (206, 240, 404, 428, 2, 0.62, 0.78, 0.20, true,  true,  true,  2),
            // Slender upper tower behind B carrying sparse champagne-amber glints
            (182, 204, 202, 238, 1, 0.40, 0.40, 0.54, false, false, true,  1),
            // Tall narrow atmospheric tower between A and B
            (158, 178, 148, 184, 0, 0.36, 0.32, 0.58, false, false, true,  1),
            // Tall hero rune spire A (dark glass + recessed rune column + bevel)
            (116, 144, 204, 236, 0, 0.64, 0.62, 0.32, true,  true,  true,  2),
            // Sloping broad mid-cathedral wing (packed closer to D1!)
            (96,  178, 318, 392, 1, 0.58, 0.72, 0.14, true,  true,  true,  3),
            // Distant inner misty spire tiers dissolving high into the petrol-teal shroud
            (80,  108, 108, 144, 0, 0.30, 0.22, 0.64, false, false, true,  1),
            (58,  82,  28,  66,  0, 0.38, 0.24, 0.66, false, false, true,  1),
            (32,  56,  58,  96,  0, 0.42, 0.26, 0.62, false, false, true,  1),
            // Dark solid obsidian mid-lower buttress slabs separating in front of dusty-rose mist plumes!
            (74,  114, 386, 424, 3, 0.94, 0.48, 0.08, true,  true,  true,  2),
            (126, 170, 408, 444, 3, 0.92, 0.44, 0.08, true,  true,  true,  2),
            (196, 224, 464, 490, 3, 0.88, 0.46, 0.08, true,  false, true,  1),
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
                        Rgba(8, 24, 34, (byte)(156 * aMul * (1.0 - tf * 0.88))),
                        Rgba(16, 46, 62, (byte)(206 * aMul)),
                        Rgba(26, 92, 118, (byte)(226 * aMul)),
                        Rgba(128, 212, 228, (byte)(204 * rMul * (1.0 - tf * 0.92))),
                        Rgba(62, 152, 180, (byte)(148 * rMul)),
                        Rgba(88, 188, 214, (byte)(184 * rMul))),
                    1 => (
                        Rgba(8, 20, 30, (byte)(156 * aMul * (1.0 - tf * 0.88))),
                        Rgba(18, 36, 52, (byte)(196 * aMul)),
                        Rgba(74, 29, 53, (byte)(214 * aMul)),   // muted plum #4a1d35
                        Rgba(142, 204, 228, (byte)(192 * rMul * (1.0 - tf * 0.90))),
                        Rgba(106, 78, 114, (byte)(126 * rMul)),
                        Rgba(217, 100, 156, (byte)(198 * rMul))), // dusty rose #d9649c
                    2 => (
                        Rgba(16, 12, 24, (byte)(146 * aMul * (1.0 - tf * 0.90))),
                        Rgba(44, 20, 38, (byte)(192 * aMul)),    // muted plum shadow
                        Rgba(146, 54, 96, (byte)(214 * aMul)),   // rich dusty rose base
                        Rgba(246, 194, 220, (byte)(212 * rMul * (1.0 - tf * 0.90))),
                        Rgba(164, 72, 116, (byte)(142 * rMul)),
                        Rgba(255, 222, 238, (byte)(224 * rMul))), // blush-white hot edge #ffe6f2
                    _ => (
                        Rgba(6, 14, 20, (byte)(224 * aMul * (1.0 - tf * 0.50))),
                        Rgba(10, 22, 32, (byte)(238 * aMul)),
                        Rgba(14, 30, 42, (byte)(246 * aMul)),
                        Rgba(98, 168, 192, (byte)(162 * rMul * (1.0 - tf * 0.62))),
                        Rgba(42, 88, 112, (byte)(116 * rMul)),
                        Rgba(74, 132, 156, (byte)(138 * rMul))),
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
                        new GradientStop(0.28, s.hue == 2 ? Rgba(244, 186, 214, (byte)(52 * rMul)) : Rgba(124, 216, 232, (byte)(58 * rMul))),
                        new GradientStop(0.68, s.hue == 2 ? Rgba(120, 46, 82, 28) : Rgba(28, 92, 116, 28)),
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
                            new GradientStop(0.32, s.hue == 2 ? Rgba(217, 132, 174, (byte)(36 * rMul)) : Rgba(110, 198, 218, (byte)(38 * rMul))),
                            new GradientStop(0.88, s.hue == 2 ? Rgba(217, 100, 156, (byte)(42 * rMul)) : Rgba(80, 172, 196, (byte)(40 * rMul))),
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

        // Signature floating angled dusty-rose chevron cap (dx=204..226, y=356..396)
        AddMirror(sign =>
        {
            var chev = new PathSpec
            {
                Id = $"mag-chevron-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(Math.Max(0.75, 0.92 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = FillPaint.LinearGradient(
                    X(sign * 204), Y(396), X(sign * 226), Y(356),
                    new GradientStop(0.0, Rgba(217, 100, 156, 156)),
                    new GradientStop(1.0, Rgba(255, 226, 240, 198))),
            };
            chev.Ops.Add(PathOp.MoveTo(X(sign * 204), Y(396)));
            chev.Ops.Add(PathOp.LineTo(X(sign * 226), Y(376)));
            chev.Ops.Add(PathOp.LineTo(X(sign * 208), Y(356)));
            AddLayer(chev);
        });

        // Tighter inner diagonal framing wings bridging real translucent glass behind Diamond 1!
        AddMirror(sign =>
        {
            var wing = new PathSpec
            {
                Id = $"inner-wing-rim-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(Math.Max(0.70, 0.85 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = FillPaint.LinearGradient(
                    X(sign * 66), Y(232), X(sign * 110), Y(266),
                    new GradientStop(0.0, Rgba(168, 232, 244, 146)),
                    new GradientStop(1.0, Rgba(217, 120, 168, 138))),
            };
            wing.Ops.Add(PathOp.MoveTo(X(sign * 66), Y(232)));
            wing.Ops.Add(PathOp.LineTo(X(sign * 110), Y(266)));
            AddLayer(wing);
        });

        // 3. Recessed asymmetric organic bind-rune columns carved softly INSIDE frosted glass monoliths
        //    (NO dead-mirrored duplicate layouts, NO stark-white '+' crosses!)
        AddRuneColumn(AddLayer, X, Y, unit, dx: 46,  yTop720: 102, yBot720: 176, glyphCount: 5,  palette: 0, seed: 101, topFade: true,  withStem: true,  w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 73,  yTop720: 84,  yBot720: 204, glyphCount: 7,  palette: 0, seed: 202, topFade: true,  withStem: true,  w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 130, yTop720: 252, yBot720: 416, glyphCount: 9,  palette: 0, seed: 303, topFade: true,  withStem: true,  w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 146, yTop720: 428, yBot720: 536, glyphCount: 5,  palette: 0, seed: 404, topFade: false, withStem: false, w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 192, yTop720: 286, yBot720: 410, glyphCount: 6,  palette: 2, seed: 505, topFade: true,  withStem: false, w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 222, yTop720: 444, yBot720: 544, glyphCount: 5,  palette: 1, seed: 606, topFade: false, withStem: true,  w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 262, yTop720: 278, yBot720: 440, glyphCount: 8,  palette: 0, seed: 707, topFade: true,  withStem: true,  w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 315, yTop720: 468, yBot720: 540, glyphCount: 4,  palette: 1, seed: 808, topFade: true,  withStem: false, w, h);
        AddRuneColumn(AddLayer, X, Y, unit, dx: 338, yTop720: 512, yBot720: 558, glyphCount: 3,  palette: 1, seed: 909, topFade: false, withStem: false, w, h);

        // 4. Irregularly clustered warm champagne-amber (#ffd27a) pinpoint specular edge glints
        //    with soft tiny vertical halos and long dark gaps (NO uniform server-rack yellow dashes!)
        AddMirror(sign =>
        {
            var rng = new Random(sign < 0 ? 7331 : 19427);
            var haloPath = new PathSpec
            {
                Id = $"amber-glint-halo-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.Solid(255, 210, 122, 74), // soft champagne-amber halo #ffd27a
            };
            var corePath = new PathSpec
            {
                Id = $"amber-glint-core-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Fill = FillPaint.Solid(255, 240, 200, 232), // crisp warm pinpoint core
            };

            // Irregularly spaced clusters along lit spire edges (strictly leaving long dark gaps!)
            var edges = new (double dx, double yMin, double yMax, int clusters)[]
            {
                (58,  106, 208, 1),
                (86,  188, 360, 2),
                (116, 248, 456, 2),
                (156, 224, 404, 1),
                (183, 212, 412, 2),
                (206, 304, 458, 1),
                (250, 272, 424, 2),
                (274, 348, 484, 1),
                (308, 434, 526, 1),
            };

            foreach (var ed in edges)
            {
                for (var c = 0; c < ed.clusters; c++)
                {
                    if (rng.NextDouble() < 0.24) continue;
                    var cy = ed.yMin + (c + 0.18 + rng.NextDouble() * 0.64) / ed.clusters * (ed.yMax - ed.yMin);
                    var ptsInCluster = 2 + rng.Next(3); // 2..4 tightly grouped pinpoint glints
                    for (var k = 0; k < ptsInCluster; k++)
                    {
                        var ex = X(sign * (ed.dx + (rng.NextDouble() - 0.5) * 1.6));
                        var ey = Y(cy + (rng.NextDouble() - 0.5) * 26.0);
                        if (ey < Y(ed.yMin) || ey > Y(ed.yMax)) continue;
                        var pr = (0.65 + rng.NextDouble() * 0.55) * unit;
                        var hh = (3.8 + rng.NextDouble() * 4.6) * unit;
                        var hw = Math.Max(0.7, pr * 1.15);
                        haloPath.Ops.Add(PathOp.MoveTo(ex, ey - hh));
                        haloPath.Ops.Add(PathOp.LineTo(ex + hw, ey));
                        haloPath.Ops.Add(PathOp.LineTo(ex, ey + hh));
                        haloPath.Ops.Add(PathOp.LineTo(ex - hw, ey));
                        haloPath.Ops.Add(PathOp.Close());
                        corePath.Ops.Add(PathOp.Circle(ex, ey, pr));
                    }
                }
            }

            if (haloPath.Ops.Count > 0) AddLayer(haloPath);
            if (corePath.Ops.Count > 0) AddLayer(corePath);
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

        // Diamond 1: Frosted translucent upper crystal (cyan-ice core glow, dark obsidian corners!)
        AddFacetedDiamond(AddLayer, cx, Y(162), Y(238), Y(316), 70 * unit, 1.12 * unit,
            fillAlpha: 42, rimBright: Rgba(226, 254, 255, 240), rimMid: Rgba(92, 198, 222, 178),
            w, h, "d1", addInternalFacets: true, innerGlowAlpha: 44);

        // Inner nested mini-diamond tucked in lower half of D1 (translucent frosted cyan-ice!)
        AddFacetedDiamond(AddLayer, cx, Y(236), Y(276), Y(316), 34 * unit, 1.05 * unit,
            fillAlpha: 56, rimBright: Rgba(234, 255, 255, 244), rimMid: Rgba(124, 224, 242, 198),
            w, h, "d1-inner", addInternalFacets: false, innerGlowAlpha: 64);

        // Diamond 2: Second main frosted crystal (316 -> +-50 at 364 -> 426)
        AddFacetedDiamond(AddLayer, cx, Y(316), Y(364), Y(426), 50 * unit, 1.16 * unit,
            fillAlpha: 58, rimBright: Rgba(238, 255, 255, 248), rimMid: Rgba(134, 212, 240, 196),
            w, h, "d2", addInternalFacets: true, innerGlowAlpha: 62);

        // Diamond 3: Lower-mid stacked frosted diamond (390 -> +-39 at 434 -> 480)
        AddFacetedDiamond(AddLayer, cx, Y(390), Y(434), Y(480), 39 * unit, 1.16 * unit,
            fillAlpha: 72, rimBright: Rgba(242, 255, 255, 250), rimMid: Rgba(138, 228, 246, 206),
            w, h, "d3", addInternalFacets: false, innerGlowAlpha: 82);

        // Diamond 4: Tight bright lower frosted diamond (438 -> +-37 at 480 -> 520)
        AddFacetedDiamond(AddLayer, cx, Y(438), Y(480), Y(520), 37 * unit, 1.18 * unit,
            fillAlpha: 78, rimBright: Rgba(246, 255, 255, 252), rimMid: Rgba(148, 236, 250, 214),
            w, h, "d4", addInternalFacets: false, innerGlowAlpha: 96);

        // Diamond 5: Sanctuary base crystal plunging into the dark obsidian dais (488 -> +-44 at 528 -> 568)
        AddFacetedDiamond(AddLayer, cx, Y(488), Y(528), Y(568), 44 * unit, 1.22 * unit,
            fillAlpha: 70, rimBright: Rgba(248, 255, 255, 252), rimMid: Rgba(144, 234, 248, 210),
            w, h, "d5", addInternalFacets: false, innerGlowAlpha: 88);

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

            // Heavily silhouetted solid dark obsidian staircase steps — pierced strictly at razor center!
            var step = new PathSpec
            {
                Id = $"dais-step-{i}",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    cx - stepHalfW, sy, cx + stepHalfW, sy,
                    new GradientStop(0.00, Rgba(3, 7, 11, 255)),
                    new GradientStop(0.36, Rgba(8, 18, 26, 255)),
                    new GradientStop(0.47, Rgba(22, 60, 78, 255)),
                    new GradientStop(0.495, Rgba(148, 242, 252, 255)),
                    new GradientStop(0.50, Rgba(242, 255, 255, 255)),
                    new GradientStop(0.505, Rgba(148, 242, 252, 255)),
                    new GradientStop(0.53, Rgba(22, 60, 78, 255)),
                    new GradientStop(0.64, Rgba(8, 18, 26, 255)),
                    new GradientStop(1.00, Rgba(3, 7, 11, 255))),
            };
            step.Ops.Add(PathOp.Rect(cx - stepHalfW, sy, stepHalfW * 2.0, stepH));
            AddLayer(step);

            // Crisp razor-thin stair tread lip so every single one of the 7 obsidian risers separates clearly!
            var tread = new PathSpec
            {
                Id = $"dais-tread-{i}",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    cx - stepHalfW, sy, cx + stepHalfW, sy,
                    new GradientStop(0.00, Rgba(22, 46, 62, 64)),
                    new GradientStop(0.38, Rgba(48, 98, 120, 92)),
                    new GradientStop(0.48, Rgba(92, 206, 228, 182)),
                    new GradientStop(0.50, Rgba(255, 255, 255, 250)),
                    new GradientStop(0.52, Rgba(92, 206, 228, 182)),
                    new GradientStop(0.62, Rgba(48, 98, 120, 92)),
                    new GradientStop(1.00, Rgba(22, 46, 62, 64))),
            };
            tread.Ops.Add(PathOp.Rect(cx - stepHalfW, sy, stepHalfW * 2.0, Math.Max(0.70, 0.82 * unit)));
            AddLayer(tread);
        }

        // Tight super-bright vertical white-cyan needle burst kissing top dais step (never obscures steps!)
        AddLayer(BuildRadialGlow(cx, Y(564), 10.5 * unit,
            new GradientStop(0.00, Rgba(255, 255, 255, 252)),
            new GradientStop(0.38, Rgba(168, 246, 255, 162)),
            new GradientStop(1.00, Rgba(0, 0, 0, 0))));

        // Razor-thin dusty-rose / white horizon lip
        var hLine = new PathSpec
        {
            Id = "horizon-laser",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                0.0, horizonY, w, horizonY,
                new GradientStop(0.00, Rgba(8, 16, 24, 0)),
                new GradientStop(0.16, Rgba(92, 52, 86, 98)),
                new GradientStop(0.28, Rgba(217, 100, 156, 198)),
                new GradientStop(0.42, Rgba(86, 188, 212, 162)),
                new GradientStop(0.50, Rgba(255, 255, 255, 255)),
                new GradientStop(0.58, Rgba(86, 188, 212, 162)),
                new GradientStop(0.72, Rgba(217, 100, 156, 198)),
                new GradientStop(0.84, Rgba(92, 52, 86, 98)),
                new GradientStop(1.00, Rgba(8, 16, 24, 0))),
        };
        hLine.Ops.Add(PathOp.Rect(0.0, horizonY - 0.72 * unit, w, Math.Max(1.15, 1.44 * unit)));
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
            HitMode = HitMode.Ignore,
            Display = Display.Block,
            Width = w,
            Height = h,
            Role = Role.Region,
        };

        // Lush 3-layer marsh reed banks extending 20-25% inward (32-36% edge height, tapering organically!)
        // Layer 1: subtle backlit distant blades catching dusty-rose / slate-teal horizon grazing
        var reedsBackL = new PathSpec
        {
            Id = "fg-reeds-back-L",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                0.0, h * 0.58, w * 0.25, h,
                new GradientStop(0.00, Rgba(28, 54, 68, 118)),
                new GradientStop(0.44, Rgba(88, 42, 68, 86)),
                new GradientStop(0.78, Rgba(3, 8, 12, 244)),
                new GradientStop(1.00, Rgba(1, 2, 4, 255))),
        };
        var reedsBackR = new PathSpec
        {
            Id = "fg-reeds-back-R",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                w, h * 0.58, w * 0.75, h,
                new GradientStop(0.00, Rgba(28, 54, 68, 118)),
                new GradientStop(0.44, Rgba(88, 42, 68, 86)),
                new GradientStop(0.78, Rgba(3, 8, 12, 244)),
                new GradientStop(1.00, Rgba(1, 2, 4, 255))),
        };
        AddBacklitReedLayer(reedsBackL, baseX: 0.0, w: w, h: h, unit: unit, leanSign: 1.0, seed: 307);
        AddBacklitReedLayer(reedsBackR, baseX: w,   w: w, h: h, unit: unit, leanSign: -1.0, seed: 419);
        root.Children.Add(PlaceAbsolute("fg-reeds-back-L-box", 0.0, 0.0, w, h, reedsBackL));
        root.Children.Add(PlaceAbsolute("fg-reeds-back-R-box", 0.0, 0.0, w, h, reedsBackR));

        // Layer 2 & 3: dense layered dark silhouette marsh banks + crossing stalks + seed wisps
        // Split L/R so each PathSpec stays comfortably below Thing's single-path op budget!
        var reedsL = new PathSpec
        {
            Id = "fg-reeds-L",
            Width = w,
            Height = h,
            Fill = FillPaint.Solid(1, 3, 5, 255),
        };
        var reedsR = new PathSpec
        {
            Id = "fg-reeds-R",
            Width = w,
            Height = h,
            Fill = FillPaint.Solid(1, 3, 5, 255),
        };
        AddOrganicReedCluster(reedsL, baseX: 0.0, w: w, h: h, unit: unit, leanSign: 1.0, seed: 23);
        AddOrganicReedCluster(reedsR, baseX: w,   w: w, h: h, unit: unit, leanSign: -1.0, seed: 59);
        root.Children.Add(PlaceAbsolute("fg-reeds-L-box", 0.0, 0.0, w, h, reedsL));
        root.Children.Add(PlaceAbsolute("fg-reeds-R-box", 0.0, 0.0, w, h, reedsR));

        // Iconic inner-left waterline reed tuft (~17% from left edge, x~196..252) with subtle cyan/rose rim!
        var tuft = new PathSpec
        {
            Id = "fg-tuft-highlight",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                194 * unit, 536 * (h / 720.0), 252 * unit, h,
                new GradientStop(0.00, Rgba(74, 150, 174, 158)),
                new GradientStop(0.32, Rgba(156, 78, 114, 96)),
                new GradientStop(0.68, Rgba(4, 10, 14, 240)),
                new GradientStop(1.00, Rgba(1, 2, 4, 255))),
        };
        var tuftBlades = new (double dx, double bh, double arch, double sway, double bw)[]
        {
            (196, 128, -22, -10, 2.2), (204, 158, -14, 14, 2.4), (210, 176, -6, -12, 2.5),
            (216, 148, 10, 16, 2.2),   (222, 182, 18, -14, 2.6), (229, 138, 26, 12, 2.1),
            (236, 162, 34, -10, 2.0),  (242, 112, 28, 14, 1.9),  (248, 92, 38, -6, 1.7),
            (200, 96, -32, 8, 1.8),    (219, 104, -18, 12, 2.0),
        };
        foreach (var b in tuftBlades)
        {
            AddOrganicBlade(tuft, b.dx * unit, h, b.bh * (h / 720.0), b.arch * unit, b.sway * unit, b.bw * unit, 1.0);
        }
        root.Children.Add(PlaceAbsolute("fg-tuft-box", 0.0, 0.0, w, h, tuft));

        // Crisp tiny pinpoint champagne-amber firefly specks nestled inside the dark reeds (NO big bokeh!)
        var fireflyHalos = new PathSpec
        {
            Id = "fg-reed-firefly-halos",
            Width = w,
            Height = h,
            Fill = FillPaint.Solid(255, 206, 116, 62),
        };
        var fireflies = new PathSpec
        {
            Id = "fg-reed-fireflies",
            Width = w,
            Height = h,
            Fill = FillPaint.Solid(255, 238, 192, 236),
        };
        var ffPts = new (double x, double y, double r)[]
        {
            (26, 646, 0.72), (58, 678, 0.65), (92, 654, 0.68), (132, 690, 0.70), (172, 672, 0.62), (214, 686, 0.65),
            (1078, 688, 0.65), (1122, 662, 0.70), (1162, 684, 0.62), (1198, 656, 0.74), (1236, 676, 0.68), (1258, 648, 0.64),
        };
        foreach (var (fx, fy, fr) in ffPts)
        {
            var sz = fr * unit;
            var px = fx * unit;
            var py = fy * (h / 720.0);
            fireflyHalos.Ops.Add(PathOp.Circle(px, py, sz * 2.0));
            fireflies.Ops.Add(PathOp.Circle(px, py, sz));
        }
        root.Children.Add(PlaceAbsolute("fg-firefly-halos-box", 0.0, 0.0, w, h, fireflyHalos));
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
        double w, double h, string tag, bool addInternalFacets, byte innerGlowAlpha = 140)
    {
        // Darker smoked obsidian outer corners + translucent backlit cyan-ice center (spine runes show cleanly!)
        var left = new PathSpec
        {
            Id = $"{tag}-left",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx - halfW, yMid, cx, yMid,
                new GradientStop(0.00, Rgba(2, 10, 16, (byte)Math.Min(160, fillAlpha + 52))),
                new GradientStop(0.46, Rgba(12, 54, 76, fillAlpha)),
                new GradientStop(0.86, Rgba(68, 198, 228, (byte)Math.Min(210, innerGlowAlpha + 40))),
                new GradientStop(1.00, Rgba(184, 248, 255, (byte)Math.Min(220, innerGlowAlpha + 68)))),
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
                cx, yMid, cx + halfW, yMid,
                new GradientStop(0.00, Rgba(192, 250, 255, (byte)Math.Min(225, innerGlowAlpha + 72))),
                new GradientStop(0.16, Rgba(80, 212, 236, (byte)Math.Min(210, innerGlowAlpha + 42))),
                new GradientStop(0.56, Rgba(16, 68, 92, fillAlpha)),
                new GradientStop(1.00, Rgba(3, 12, 18, (byte)Math.Min(160, fillAlpha + 50)))),
        };
        right.Ops.Add(PathOp.MoveTo(cx, yTop));
        right.Ops.Add(PathOp.LineTo(cx + halfW, yMid));
        right.Ops.Add(PathOp.LineTo(cx, yBot));
        right.Ops.Add(PathOp.Close());
        add(right);

        // Translucent cyan-ice internal caustic shard clipped strictly inside the diamond (never opaque grey!)
        var inW = halfW * 0.78;
        var inTop = yTop + (yMid - yTop) * 0.16;
        var inBot = yBot - (yBot - yMid) * 0.10;
        var causticCore = new PathSpec
        {
            Id = $"{tag}-caustic-core",
            Width = w,
            Height = h,
            Fill = FillPaint.LinearGradient(
                cx, inTop, cx, inBot,
                new GradientStop(0.00, Rgba(102, 226, 248, (byte)(innerGlowAlpha * 0.25))),
                new GradientStop(0.45, Rgba(194, 248, 255, (byte)(innerGlowAlpha * 0.68))),
                new GradientStop(0.78, Rgba(138, 238, 252, (byte)(innerGlowAlpha * 0.45))),
                new GradientStop(1.00, Rgba(58, 190, 220, (byte)(innerGlowAlpha * 0.18)))),
        };
        causticCore.Ops.Add(PathOp.MoveTo(cx, inTop));
        causticCore.Ops.Add(PathOp.LineTo(cx + inW, yMid + (yBot - yMid) * 0.04));
        causticCore.Ops.Add(PathOp.LineTo(cx, inBot));
        causticCore.Ops.Add(PathOp.LineTo(cx - inW, yMid + (yBot - yMid) * 0.04));
        causticCore.Ops.Add(PathOp.Close());
        add(causticCore);

        if (addInternalFacets)
        {
            // Asymmetric smoky obsidian shadow shard inside the cut crystal face for 3D refractive depth!
            var shard = new PathSpec
            {
                Id = $"{tag}-shadow-shard",
                Width = w,
                Height = h,
                Fill = FillPaint.LinearGradient(
                    cx - halfW * 0.7, yTop + (yMid - yTop) * 0.35, cx + halfW * 0.7, yBot,
                    new GradientStop(0.0, Rgba(2, 10, 14, 128)),
                    new GradientStop(0.55, Rgba(4, 20, 28, 66)),
                    new GradientStop(1.0, Rgba(8, 36, 48, 0))),
            };
            shard.Ops.Add(PathOp.MoveTo(cx - halfW * 0.20, yTop + (yMid - yTop) * 0.22));
            shard.Ops.Add(PathOp.LineTo(cx + halfW * 0.82, yMid - (yMid - yTop) * 0.14));
            shard.Ops.Add(PathOp.LineTo(cx + halfW * 0.24, yBot - (yBot - yMid) * 0.32));
            shard.Ops.Add(PathOp.LineTo(cx - halfW * 0.72, yMid + (yBot - yMid) * 0.08));
            shard.Ops.Add(PathOp.Close());
            add(shard);

            var facet = new PathSpec
            {
                Id = $"{tag}-facet-lines",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(Math.Max(0.55, strokeW * 0.45), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = FillPaint.LinearGradient(
                    cx, yTop, cx, yBot,
                    new GradientStop(0.0, Rgba(200, 247, 255, 76)),
                    new GradientStop(0.5, Rgba(74, 182, 206, 32)),
                    new GradientStop(1.0, Rgba(220, 252, 255, 86))),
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
        // Recessed pale ice-teal / faint dusty-rose rune palettes carved softly *behind* frosted glass/mist!
        var (bCol, dCol) = palette switch
        {
            1 => ((R: (byte)234, G: (byte)170, B: (byte)204, A: (byte)132), (R: (byte)168, G: (byte)88,  B: (byte)128, A: (byte)64)),
            2 => ((R: (byte)174, G: (byte)228, B: (byte)242, A: (byte)126), (R: (byte)184, G: (byte)106, B: (byte)144, A: (byte)62)),
            _ => ((R: (byte)172, G: (byte)236, B: (byte)248, A: (byte)144), (R: (byte)64,  G: (byte)154, B: (byte)176, A: (byte)68)),
        };

        foreach (var sign in new[] { -1.0, 1.0 })
        {
            // Distinct left/right seeds eliminate dead-mirrored duplicate rune layouts!
            var rng = new Random(sign < 0 ? seed : seed + 7919);
            var rx = X(sign * (dx + (sign < 0 ? 0.0 : (rng.NextDouble() - 0.5) * 2.2)));
            var yOff = sign < 0 ? 0.0 : (rng.NextDouble() - 0.5) * 18.0;
            var yt = Y(yTop720 + yOff);
            var yb = Y(yBot720 + yOff * 0.6);
            var span = Math.Max(16.0 * unit, yb - yt);
            var gh = Math.Clamp((span / Math.Max(1, glyphCount)) * 0.44, 4.8 * unit, 8.2 * unit);
            var gw = Math.Clamp(gh * 0.35, 1.7 * unit, 3.3 * unit);

            if (withStem)
            {
                var stem = new PathSpec
                {
                    Id = $"runestem-{(int)dx}-{(sign < 0 ? "L" : "R")}",
                    Width = w,
                    Height = h,
                    Stroke = new StrokeStyleSpec(Math.Max(0.42, 0.50 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                    Fill = FillPaint.LinearGradient(
                        rx, yt, rx, yb,
                        new GradientStop(0.00, Rgba(dCol.R, dCol.G, dCol.B, 0)),
                        new GradientStop(0.28, Rgba(dCol.R, dCol.G, dCol.B, (byte)(dCol.A * 0.62))),
                        new GradientStop(0.76, Rgba(dCol.R, dCol.G, dCol.B, (byte)(dCol.A * 0.72))),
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
                Stroke = new StrokeStyleSpec(Math.Max(0.48, 0.60 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = topFade
                    ? FillPaint.LinearGradient(
                        rx, yt, rx, yb,
                        new GradientStop(0.00, Rgba(bCol.R, bCol.G, bCol.B, 4)),
                        new GradientStop(0.36, Rgba(bCol.R, bCol.G, bCol.B, (byte)(bCol.A * 0.72))),
                        new GradientStop(0.84, Rgba(bCol.R, bCol.G, bCol.B, bCol.A)),
                        new GradientStop(1.00, Rgba(bCol.R, bCol.G, bCol.B, 30)))
                    : FillPaint.LinearGradient(
                        rx, yt, rx, yb,
                        new GradientStop(0.00, Rgba(bCol.R, bCol.G, bCol.B, 36)),
                        new GradientStop(0.32, Rgba(bCol.R, bCol.G, bCol.B, bCol.A)),
                        new GradientStop(1.00, Rgba(bCol.R, bCol.G, bCol.B, 32))),
            };

            var dim = new PathSpec
            {
                Id = $"runecol-d-{(int)dx}-{(sign < 0 ? "L" : "R")}",
                Width = w,
                Height = h,
                Stroke = new StrokeStyleSpec(Math.Max(0.42, 0.52 * unit), StrokeCap.Butt, StrokeJoin.Miter),
                Fill = topFade
                    ? FillPaint.LinearGradient(
                        rx, yt, rx, yb,
                        new GradientStop(0.00, Rgba(dCol.R, dCol.G, dCol.B, 2)),
                        new GradientStop(0.42, Rgba(dCol.R, dCol.G, dCol.B, dCol.A)),
                        new GradientStop(1.00, Rgba(dCol.R, dCol.G, dCol.B, 18)))
                    : FillPaint.Solid(dCol.R, dCol.G, dCol.B, dCol.A),
            };

            // Organic varied vertical spacing with occasional blank dark breathers!
            var curY = yt + rng.NextDouble() * gh;
            for (var g = 0; g < glyphCount && curY < yb - gh * 0.5; g++)
            {
                var runeId = rng.Next(10);
                var isBright = rng.NextDouble() < 0.42;
                var target = isBright ? bright : dim;
                var xShift = withStem ? 0.0 : (rng.NextDouble() - 0.5) * 1.4 * unit;
                EmitElderFutharkGlyph(target, rx + xShift, curY, gw, gh, runeId, sign);
                var gapRoll = rng.NextDouble();
                curY += gh * (gapRoll < 0.25 ? 2.6 + rng.NextDouble() * 1.8 : 1.35 + rng.NextDouble() * 0.95);
            }

            if (dim.Ops.Count > 0) add(dim);
            if (bright.Ops.Count > 0) add(bright);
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
            case 7: // Nauthiz (organic slanted twig bind-rune — NO stark white '+' cross!)
                Stave();
                p.Ops.Add(PathOp.MoveTo(cx - hw * 0.72, yt + h * 0.34));
                p.Ops.Add(PathOp.LineTo(cx + hw * 0.72, yt + h * 0.68));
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

    private static void AddBacklitReedLayer(PathSpec reeds, double baseX, double w, double h, double unit, double leanSign, int seed)
    {
        var rng = new Random(seed);
        var vh = h / 720.0;
        const int count = 28;
        for (var i = 0; i < count; i++)
        {
            var t = i / (double)(count - 1);
            // Extend 24% inward (~308px at 1280w) tapering organically down into the waterline
            var dx = (t * t * 308.0 + rng.NextDouble() * 34.0) * unit;
            var heightFrac = (1.0 - t * 0.68) * (0.18 + rng.NextDouble() * 0.22);
            if (i % 6 == 0 && t < 0.58) heightFrac = 0.31 + rng.NextDouble() * 0.09;
            var bh = heightFrac * 720.0 * vh;
            var arch = (rng.NextDouble() < 0.58 ? 1.0 : -1.0) * (24.0 + rng.NextDouble() * 98.0) * unit;
            var sway = (rng.NextDouble() * 54.0 - 27.0) * unit;
            var baseW = (1.8 + (1.0 - t) * 4.6 + rng.NextDouble() * 2.2) * unit;
            var bx = baseX + leanSign * dx;
            if (bx < -20 || bx > w + 20) continue;
            AddOrganicBladeQuad(reeds, bx, h, bh, arch, sway, baseW, leanSign);
        }
    }

    private static void AddOrganicReedCluster(PathSpec reeds, double baseX, double w, double h, double unit, double leanSign, int seed)
    {
        // Dense layered marsh reed bank extending 20-25% inward (32-36% edge height, tapering organically!)
        var rng = new Random(seed);
        var vh = h / 720.0;
        const int bladeCount = 72;
        for (var i = 0; i < bladeCount; i++)
        {
            var t = i / (double)(bladeCount - 1);
            var dx = (Math.Pow(t, 1.48) * 300.0 + rng.NextDouble() * 26.0) * unit;
            var heightFrac = (1.0 - t * 0.70) * (0.20 + rng.NextDouble() * 0.22);
            if (i % 5 == 0 && t < 0.45)
            {
                heightFrac = 0.36 + rng.NextDouble() * 0.06; // crisp 36-42% peak stalks near edges!
            }
            var bh = heightFrac * 720.0 * vh;

            // Natural S-curves & crossing stalks: ~46% lean inward, ~34% sweep outward, ~20% graceful upright
            var roll = rng.NextDouble();
            var arch = roll < 0.46
                ? (26.0 + rng.NextDouble() * 108.0) * unit
                : roll < 0.80
                    ? -(18.0 + rng.NextDouble() * 82.0) * unit
                    : (rng.NextDouble() * 34.0 - 17.0) * unit;
            var sway = (rng.NextDouble() * 68.0 - 34.0) * unit;
            // Mix thick structural stalks with hair-thin wispy seed blades!
            var baseW = (i % 5 == 0 ? 1.4 + rng.NextDouble() * 1.5 : 2.8 + (1.0 - t) * 7.8 + rng.NextDouble() * 2.8) * unit;

            var bx = baseX + leanSign * dx;
            if (bx < -20 || bx > w + 20) continue;
            if (i % 2 == 0)
            {
                AddOrganicBlade(reeds, bx, h, bh, arch, sway, baseW, leanSign);
            }
            else
            {
                AddOrganicBladeQuad(reeds, bx, h, bh, arch, sway, baseW, leanSign);
            }

            // Delicate wispy seed plume crowning select tall stalks
            if (i % 11 == 0 && t < 0.58)
            {
                var tipX = bx + leanSign * arch;
                var tipY = h - bh;
                for (var p = -1; p <= 1; p++)
                {
                    var pw = 1.2 * unit;
                    var ph = (14.0 + rng.NextDouble() * 12.0) * vh;
                    reeds.Ops.Add(PathOp.MoveTo(tipX, tipY + 6.0 * vh));
                    reeds.Ops.Add(PathOp.LineTo(tipX + leanSign * (p * 5.0 + 3.0) * unit, tipY - ph));
                    reeds.Ops.Add(PathOp.LineTo(tipX + leanSign * (p * 5.0 + 3.0) * unit + pw, tipY - ph));
                    reeds.Ops.Add(PathOp.Close());
                }
            }
        }

        // Dense solid dark marsh grass bank hugging the bottom corner tapering out to ~24% width
        for (var i = 0; i < 24; i++)
        {
            var frac = i / 23.0;
            var dx = (frac * 290.0 + rng.NextDouble() * 12.0) * unit;
            var bh = (38.0 + (1.0 - frac) * 114.0 + rng.NextDouble() * 38.0) * vh;
            var arch = (rng.NextDouble() * 86.0 - 30.0) * unit;
            var sway = (rng.NextDouble() * 42.0 - 21.0) * unit;
            var baseW = (8.0 + (1.0 - frac) * 11.0 + rng.NextDouble() * 5.0) * unit;
            AddOrganicBladeQuad(reeds, baseX + leanSign * dx, h, bh, arch, sway, baseW, leanSign);
        }
    }

    private static void AddOrganicBladeQuad(
        PathSpec path, double bx, double h, double bh, double arch, double sway, double baseW, double leanSign)
    {
        var tipX = bx + leanSign * arch;
        var tipY = h - bh;
        var cx = bx + leanSign * (arch * 0.28 + sway * 0.28);
        var cy = h - bh * 0.54;
        path.Ops.Add(PathOp.MoveTo(bx - baseW * 0.5, h + 4.0));
        path.Ops.Add(PathOp.QuadTo(cx - baseW * 0.22, cy, tipX, tipY));
        path.Ops.Add(PathOp.QuadTo(cx + baseW * 0.22, cy, bx + baseW * 0.5, h + 4.0));
        path.Ops.Add(PathOp.Close());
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
