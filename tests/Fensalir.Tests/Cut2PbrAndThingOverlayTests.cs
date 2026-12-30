using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut2PbrAndThingOverlayTests
{
    private const uint Width = 1280;
    private const uint Height = 720;

    private const string NakovalnyaGlb = @"F:\Projects\Aetheria\GameData\Mods\aetheria.nakovalnya\ship.glb";
    private const string ArsenalDepotGlb = @"F:\Projects\Aetheria\GameData\Mods\aetheria.arsenal-depot\ship.glb";

    [Fact]
    public void ThingGpuInstance_LayoutMatchesAbiV2_116Bytes()
    {
        Assert.Equal(116, Marshal.SizeOf<ThingGpuInstance>());
        Assert.Equal(2u, ThingNative.thing_ffi_abi_version());
    }

    [Fact]
    public void Cut2_RenderRealShipsAndThingOverlay_10Frames_ZeroValidationErrors()
    {
        Assert.True(File.Exists(NakovalnyaGlb), $"Missing Nakovalnya GLB: {NakovalnyaGlb}");
        Assert.True(File.Exists(ArsenalDepotGlb), $"Missing Arsenal Depot GLB: {ArsenalDepotGlb}");

        var repoRoot = FindRepoRoot();
        var fontPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");
        Assert.True(File.Exists(fontPath), $"Missing font asset: {fontPath}");

        var previewPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut2", "preview.png");

        using var device = FensalirDevice.CreateHeadless(
            Width,
            Height,
            enableDebugLayer: true,
            enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var pbrPass = new PbrMeshPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);
        using var postPass = new PostPass(device, bindless, Width, Height);
        using var thingPass = new ThingOverlayPass(
            device,
            bindless,
            Width,
            Height,
            clientName: "fensalir.cut2",
            fontPath: fontPath,
            frameCount: frameRing.FrameCount);

        using var nakovalnya = GltfMeshLoader.LoadFromFile(device, bindless, NakovalnyaGlb);
        using var arsenalDepot = GltfMeshLoader.LoadFromFile(device, bindless, ArsenalDepotGlb);

        // Configure Thing 2.1 theme colors for HUD card & border.
        thingPass.SetThemeColors(
        [
            ("hud.panel", new ThingRgba(12, 18, 28, 212)),
            ("hud.border", new ThingRgba(86, 178, 232, 235)),
            ("hud.text", new ThingRgba(236, 244, 255, 255)),
        ]);

        var surfacePayload = BuildHudSurfaceMessagePack(
            providerId: "fensalir.cut2",
            label: "hud",
            version: 1,
            title: "Fensalir v2 HUD");
        thingPass.AdmitAndShowSurface(
            providerId: "fensalir.cut2",
            surfaceKey: "thing:surface:fensalir.cut2.hud",
            messagePackPayload: surfacePayload);

        // Normalize both ships to comparable visual scale so both read clearly side by side.
        var nakScale = 2.6f / MathF.Max(nakovalnya.BoundingRadius, 0.001f);
        var depotScale = 2.1f / MathF.Max(arsenalDepot.BoundingRadius, 0.001f);

        var cameraPos = new Vector3(0.0f, 2.2f, 7.2f);
        var target = new Vector3(0.0f, -0.1f, 0.0f);
        var view = Matrix4x4.CreateLookAt(cameraPos, target, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(MathF.PI / 4.2f, (float)Width / Height, 0.1f, 100.0f);
        var viewProj = view * proj;

        var clearSpace = new Color4(0.012f, 0.018f, 0.036f, 1.0f);
        ulong completedFrameId = 0;

        byte[]? finalBgra = null;
        for (ulong frameId = 1; frameId <= 10; frameId++)
        {
            var slot = frameRing.BeginFrame();
            var ringDone = frameRing.CompletedFrameId;
            if (ringDone > completedFrameId && ringDone < frameId)
            {
                completedFrameId = ringDone;
            }

            var angle = 0.55f + (frameId - 1) * 0.06f;

            var nakWorld =
                Matrix4x4.CreateTranslation(-nakovalnya.Center) *
                Matrix4x4.CreateScale(nakScale) *
                Matrix4x4.CreateRotationX(0.10f) *
                Matrix4x4.CreateRotationY(angle) *
                Matrix4x4.CreateTranslation(0.9f, -0.35f, 0.0f);

            var depotWorld =
                Matrix4x4.CreateTranslation(-arsenalDepot.Center) *
                Matrix4x4.CreateScale(depotScale) *
                Matrix4x4.CreateRotationX(0.08f) *
                Matrix4x4.CreateRotationY(-angle * 0.6f + 0.5f) *
                Matrix4x4.CreateTranslation(-2.6f, 0.15f, 0.4f);

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct,
                slot.DirectAllocator);
            cmd.Name = $"Fensalir.Cut2Frame[{frameId}]";

            // 1. PBR HDR mesh pass
            pbrPass.Record(
                cmd,
                slot.Index,
                viewProj,
                cameraPos,
                [
                    new PbrMeshPass.DrawItem(nakovalnya, nakWorld),
                    new PbrMeshPass.DrawItem(arsenalDepot, depotWorld),
                ],
                clearSpace);

            // 2. Bloom + ACES 2.0 tonemap HDR -> B8G8R8A8_UNorm backbuffer
            var rtv = device.GetCurrentRtv();
            postPass.Record(cmd, pbrPass.HdrColor, pbrPass.HdrColorSrv, rtv, exposure: 1.25f, bloomIntensity: 0.30f);

            // 3. Thing 2.1 GPU ABI v2 overlay (HarfBuzz GPU text + SDF rounded panel)
            thingPass.StepCompileAndRecord(
                cmd,
                slot.Index,
                nowMs: (long)(frameId * 16),
                frameId: frameId,
                completedFrameId: completedFrameId,
                dstRtv: rtv,
                scale: 1.0f);

            if (frameId == 10)
            {
                device.RecordCopyHeadlessToReadback(cmd);
            }

            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
            frameRing.EndFrame(device.DirectQueue);
        }

        device.WaitForIdle();

        var validationErrors = device.DrainValidationErrors();
        Assert.True(
            validationErrors.Count == 0,
            $"Expected 0 D3D12 validation errors (GBV enabled), got {validationErrors.Count}:\n{string.Join("\n", validationErrors)}");

        Assert.True(
            thingPass.LastBatchCount >= 2,
            $"Expected >= 2 Thing batches, got {thingPass.LastBatchCount}. Diagnostics: {string.Join(" | ", thingPass.LastDiagnostics)}");
        Assert.True(thingPass.LastInstanceCount >= 5, $"Expected >= 5 Thing instances, got {thingPass.LastInstanceCount}");

        finalBgra = device.ReadHeadlessBgraPixels();
        PngImageWriter.WriteBgra(previewPath, (int)Width, (int)Height, finalBgra);
        Assert.True(File.Exists(previewPath), $"Preview PNG was not written: {previewPath}");

        // Check center region (ships) has distinct bright PBR pixels above space clear color.
        var centerLitPixels = CountPixelsAbove(finalBgra, x0: 260, y0: 140, x1: 1120, y1: 620, minLuma: 70);
        Assert.True(centerLitPixels > 2000, $"Expected visible 3D ship pixels in center region, got {centerLitPixels}");

        // Check top-left HUD region has rendered Thing panel + crisp HarfBuzz text pixels.
        var hudBrightPixels = CountPixelsAbove(finalBgra, x0: 0, y0: 0, x1: 520, y1: 180, minLuma: 140);
        Assert.True(hudBrightPixels > 300, $"Expected visible Thing 2.1 HUD/text pixels in top-left region, got {hudBrightPixels}");
    }

    private static int CountPixelsAbove(byte[] bgra, int x0, int y0, int x1, int y1, int minLuma)
    {
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = y * (int)Width * 4;
            for (var x = x0; x < x1; x++)
            {
                var off = row + x * 4;
                var b = bgra[off];
                var g = bgra[off + 1];
                var r = bgra[off + 2];
                var luma = (r * 77 + g * 150 + b * 29) >> 8;
                if (luma >= minLuma)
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

    /// <summary>
    /// Minimal standalone MessagePack encoder for a valid gamecult.thing.surface.v2 document
    /// (CultSlots = positional array, CultUnion = [armKey, [slots...]]).
    /// </summary>
    private static byte[] BuildHudSurfaceMessagePack(string providerId, string label, long version, string title)
    {
        var w = new MsgPackWriter();

        void WriteDimPx(double px)
        {
            w.Array(2);
            w.UInt(0); // Dimension::Px
            w.Array(1); w.Double(px);
        }
        void WriteDimAuto()
        {
            w.Array(2);
            w.UInt(3); // Dimension::Auto
            w.Array(0);
        }
        void WriteSize2(double width, double height, bool auto)
        {
            w.Array(2);
            if (auto) { WriteDimAuto(); WriteDimAuto(); }
            else { WriteDimPx(width); WriteDimPx(height); }
        }
        void WriteEdgesUniform(double px)
        {
            w.Array(4);
            WriteDimPx(px); WriteDimPx(px); WriteDimPx(px); WriteDimPx(px);
        }
        void WriteEdgesZero() => WriteEdgesUniform(0.0);

        void WriteColorToken(string name)
        {
            w.Array(2);
            w.UInt(0); // ColorRef::Token
            w.Array(1); w.Str(name);
        }

        void WriteColorRgba(byte r, byte g, byte b, byte a)
        {
            w.Array(2);
            w.UInt(1); // ColorRef::Rgba
            w.Array(4); w.UInt(r); w.UInt(g); w.UInt(b); w.UInt(a);
        }

        void WriteBoolLiteral(bool v)
        {
            w.Array(2);
            w.UInt(0); // BoolSource::Literal
            w.Array(1); w.Bool(v);
        }

        void WriteTextLiteral(string text)
        {
            w.Array(2);
            w.UInt(0); // TextSource::Literal
            w.Array(1); w.Str(text);
        }

        void WriteCommon(string id)
        {
            w.Array(3);
            w.Str(id);
            WriteBoolLiteral(true);
            w.Nil(); // a11y_label
        }

        void WriteBoxStyle(double pad, double gap, double margin = 0.0)
        {
            w.Array(26);
            w.Array(2); w.UInt(0); w.Array(0); // Display::Flex
            w.Array(2); w.UInt(1); w.Array(0); // Direction::Column
            w.Array(2); w.UInt(0); w.Array(0); // Wrap::NoWrap
            WriteSize2(gap, gap, auto: false);
            WriteEdgesUniform(pad);
            WriteEdgesUniform(margin);
            WriteSize2(0, 0, auto: true); // size
            WriteSize2(0, 0, auto: true); // min_size
            WriteSize2(0, 0, auto: true); // max_size
            w.Array(2); w.UInt(0); w.Array(0); // Position::Relative
            WriteEdgesZero(); // inset
            w.Array(2); w.UInt(0); w.Array(0); // Overflow::Visible
            w.Array(2); w.UInt(0); w.Array(0); // align_items: Auto
            w.Array(2); w.UInt(0); w.Array(0); // align_self: Auto
            w.Array(2); w.UInt(0); w.Array(0); // align_content: Auto
            w.Array(2); w.UInt(0); w.Array(0); // justify_content: Auto
            w.Double(0.0); // grow
            w.Double(0.0); // shrink
            WriteDimAuto(); // basis
            w.Array(0); // grid_columns
            w.Array(0); // grid_rows
            w.Array(2); w.UInt(0); w.Array(0); // GridAutoFlow::Row
            WriteDimAuto(); // grid_auto_rows
            WriteDimAuto(); // grid_auto_fill_min
            w.UInt(0); // grid_column_span
            w.UInt(0); // grid_row_span
        }

        void WriteTextNode(string id, string text)
        {
            w.Array(2);
            w.UInt(1); // Node::Text
            w.Array(9);
            WriteCommon(id);
            WriteTextLiteral(text);
            w.Str("body"); // style_token
            w.Bool(false); // wrap
            w.Nil(); // max_lines
            w.Bool(false); // selectable
            w.Array(0); // axes
            w.Array(0); // features
            w.Nil(); // palette
        }

        // SurfaceDocument (6 slots)
        w.Array(6);
        w.Str(providerId);
        w.Str(label);
        w.Int(version);
        w.Str(title);

        // root: Node::Box with HUD card gradient background + border + 3 text lines
        w.Array(2);
        w.UInt(0); // Node::Box
        w.Array(5);
        WriteCommon("hud-card");
        WriteBoxStyle(pad: 16.0, gap: 6.0, margin: 20.0);

        // Paint (4 slots): background (LinearGradient), border, radii, shadow
        w.Array(4);
        // background = Some(FillPaint::Gradient(...))
        w.Array(2);
        w.UInt(1); // FillPaint::Gradient
        w.Array(2);
        // gradient_kind = GradientKind::Linear
        w.Array(2);
        w.UInt(0);
        w.Array(4); w.Double(0.0); w.Double(0.0); w.Double(380.0); w.Double(100.0);
        // stops (2)
        w.Array(2);
        w.Array(2); w.Double(0.0); WriteColorRgba(12, 22, 38, 226);
        w.Array(2); w.Double(1.0); WriteColorRgba(26, 46, 72, 210);
        // border = Some(Border { fill: Solid(hud.border), width: 1.5 })
        w.Array(2);
        w.Array(2); w.UInt(0); w.Array(1); WriteColorToken("hud.border");
        w.Double(1.5);
        // radii
        w.Array(4); w.Double(10.0); w.Double(10.0); w.Double(10.0); w.Double(10.0);
        // shadow = None
        w.Nil();

        // Role::Region (1)
        w.Array(2); w.UInt(1); w.Array(0);

        // children (3)
        w.Array(3);
        WriteTextNode("hud-title", "AETHERIA // FENSALIR v2");
        WriteTextNode("hud-ships", "NAKOVALNYA + ARSENAL DEPOT");
        WriteTextNode("hud-pipe", "SM 6.6 BINDLESS | ACES 2.0 | THING 2.1");

        // commands (0)
        w.Array(0);
        return w.ToArray();
    }

    private sealed class MsgPackWriter
    {
        private readonly List<byte> buf = new(512);

        public void Nil() => buf.Add(0xC0);
        public void Bool(bool v) => buf.Add(v ? (byte)0xC3 : (byte)0xC2);

        public void UInt(ulong v)
        {
            if (v <= 0x7F) { buf.Add((byte)v); }
            else if (v <= 0xFF) { buf.Add(0xCC); buf.Add((byte)v); }
            else if (v <= 0xFFFF) { buf.Add(0xCD); WriteU16((ushort)v); }
            else { buf.Add(0xCE); WriteU32((uint)v); }
        }

        public void Int(long v)
        {
            if (v >= 0) { UInt((ulong)v); }
            else { buf.Add(0xD3); WriteI64(v); }
        }

        public void Double(double v)
        {
            buf.Add(0xCB);
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteDoubleBigEndian(b, v);
            buf.AddRange(b);
        }

        public void Array(int count)
        {
            if (count < 16) { buf.Add((byte)(0x90 | count)); }
            else { buf.Add(0xDC); WriteU16((ushort)count); }
        }

        public void Str(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            if (bytes.Length < 32) { buf.Add((byte)(0xA0 | bytes.Length)); }
            else { buf.Add(0xD9); buf.Add((byte)bytes.Length); }
            buf.AddRange(bytes);
        }

        private void WriteU16(ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, v);
            buf.AddRange(b);
        }

        private void WriteU32(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
            buf.AddRange(b);
        }

        private void WriteI64(long v)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(b, v);
            buf.AddRange(b);
        }

        public byte[] ToArray() => buf.ToArray();
    }
}
