using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut3SponzaPbrShadowsTests
{
    private const uint Width = 1280;
    private const uint Height = 720;

    private const string SponzaGltfPath = @"F:\Temp\sponza\Models\Sponza\glTF\Sponza.gltf";

    [Fact]
    public void IblResources_LoadAndBake_MissingDds_DoesNotFreeExistingSlot0()
    {
        using var device = FensalirDevice.CreateHeadless(64, 64, enableDebugLayer: true);
        using var bindless = new BindlessHeap(device.Device);

        using var sentinelBuf = device.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Buffer(64),
            ResourceStates.Common);
        var slot0 = bindless.AllocateSrv(sentinelBuf, new ShaderResourceViewDescription
        {
            Format = Vortice.DXGI.Format.Unknown,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = 1, StructureByteStride = 64 },
        });
        Assert.Equal(0u, slot0.Index);
        Assert.Equal(1, bindless.LiveResourceCount);

        Assert.Throws<FileNotFoundException>(() =>
            IblResources.LoadAndBake(
                device,
                bindless,
                @"F:\nonexistent\irradiance.dds",
                @"F:\nonexistent\pmrem.dds"));

        Assert.Equal(1, bindless.LiveResourceCount);
        bindless.Free(slot0);
        Assert.Equal(0, bindless.LiveResourceCount);
    }

    [Fact]
    public void Cut3_RenderSponzaAtrium_ShadowsIblReverseZ_ZeroValidationErrors()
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

        var outputPath = Path.Combine(repoRoot, "artifacts", "fensalir-cut3", "sponza_c3.png");

        using var device = FensalirDevice.CreateHeadless(
            Width,
            Height,
            enableDebugLayer: true,
            enableGpuBasedValidation: true);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var ibl = IblResources.LoadAndBake(device, bindless, irrPath, pmremPath);
        using var shadowPass = new ShadowPass(device, bindless, shadowMapSize: 2048, frameCount: frameRing.FrameCount);
        using var pbrPass = new PbrMeshPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);
        using var postPass = new PostPass(device, bindless, Width, Height);
        using var thingPass = new ThingOverlayPass(
            device,
            bindless,
            Width,
            Height,
            clientName: "fensalir.cut3",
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

        var surfacePayload = BuildHudSurfaceMessagePack(
            providerId: "fensalir.cut3",
            label: "hud",
            version: 1,
            title: "Fensalir v2 Sponza");
        thingPass.AdmitAndShowSurface(
            providerId: "fensalir.cut3",
            surfaceKey: "thing:surface:fensalir.cut3.hud",
            messagePackPayload: surfacePayload);

        // Classic Sponza Atrium courtyard view down the colonnade.
        var cameraPos = new Vector3(-7.2f, 2.2f, -0.4f);
        var target = new Vector3(7.0f, 3.6f, 0.2f);
        var up = Vector3.UnitY;
        var fovY = 55.0f * (MathF.PI / 180.0f);
        var aspect = (float)Width / Height;
        var nearPlane = 0.1f;
        var farPlane = 120.0f;
        var shadowFarPlane = 45.0f;

        var view = Matrix4x4.CreateLookAt(cameraPos, target, up);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(fovY, aspect, nearPlane, farPlane);
        var viewProj = view * proj;

        // High overhead sun angled slightly through the open atrium roof well onto the floor and arches.
        var sunDir = Vector3.Normalize(new Vector3(0.18f, 0.96f, 0.16f));
        var sunColor = new Vector3(1.0f, 0.94f, 0.84f);
        var sunIntensity = 18.0f;
        var iblIntensity = 1.15f;
        var clearSky = new Color4(0.55f, 0.78f, 1.15f, 1.0f);

        var drawItems = new[] { new PbrMeshPass.DrawItem(sponza, Matrix4x4.Identity) };
        ulong completedFrameId = 0;

        for (ulong frameId = 1; frameId <= 3; frameId++)
        {
            var slot = frameRing.BeginFrame();
            var ringDone = frameRing.CompletedFrameId;
            if (ringDone > completedFrameId && ringDone < frameId)
            {
                completedFrameId = ringDone;
            }

            using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct,
                slot.DirectAllocator);
            cmd.Name = $"Fensalir.Cut3SponzaFrame[{frameId}]";

            // 1. 4-split texel-snapped PSSM cascaded directional shadow map
            var shadowDataSrv = shadowPass.Record(
                cmd,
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

            // 2. Textured PBR + hardware sRGB + mipmaps + alpha-mask + DDS IBL + BRDF LUT + Reverse-Z + PCF shadows
            pbrPass.Record(cmd, slot.Index, viewProj, cameraPos, drawItems, clearSky, ibl, shadowDataSrv);

            // 3. Bloom + ACES 2.0 tonemap HDR -> B8G8R8A8_UNorm backbuffer
            var rtv = device.GetCurrentRtv();
            postPass.Record(cmd, pbrPass.HdrColor, pbrPass.HdrColorSrv, rtv, exposure: 1.35f, bloomIntensity: 0.22f);

            // 4. Thing 2.1 GPU ABI v2 overlay
            thingPass.StepCompileAndRecord(
                cmd,
                slot.Index,
                nowMs: (long)(frameId * 16),
                frameId: frameId,
                completedFrameId: completedFrameId,
                dstRtv: rtv,
                scale: 1.0f);

            if (frameId == 3)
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

        var bgra = device.ReadHeadlessBgraPixels();
        PngImageWriter.WriteBgra(outputPath, (int)Width, (int)Height, bgra);
        Assert.True(File.Exists(outputPath), $"Sponza output PNG was not written: {outputPath}");

        // Verify real lighting contrast: both sunlit bright pixels and shaded dark pixels inside the atrium.
        var (brightPixels, darkPixels) = CountBrightAndDarkPixels(bgra, x0: 120, y0: 180, x1: 1160, y1: 700, brightMin: 155, darkMax: 75);
        Assert.True(brightPixels > 5000, $"Expected sunlit bright atrium pixels, got {brightPixels}");
        Assert.True(darkPixels > 5000, $"Expected shaded darker atrium pixels (real shadow contrast), got {darkPixels}");

        // Verify Thing 2.1 HUD/text pixels in top-left.
        var hudBrightPixels = CountPixelsAbove(bgra, x0: 0, y0: 0, x1: 600, y1: 160, minLuma: 140);
        Assert.True(hudBrightPixels > 300, $"Expected visible Thing 2.1 HUD/text pixels, got {hudBrightPixels}");
    }

    private static (int Bright, int Dark) CountBrightAndDarkPixels(
        byte[] bgra,
        int x0,
        int y0,
        int x1,
        int y1,
        int brightMin,
        int darkMax)
    {
        var bright = 0;
        var dark = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = y * (int)Width * 4;
            for (var x = x0; x < x1; x++)
            {
                var off = row + x * 4;
                var luma = (bgra[off + 2] * 77 + bgra[off + 1] * 150 + bgra[off] * 29) >> 8;
                if (luma >= brightMin) bright++;
                else if (luma <= darkMax) dark++;
            }
        }
        return (bright, dark);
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
                var luma = (bgra[off + 2] * 77 + bgra[off + 1] * 150 + bgra[off] * 29) >> 8;
                if (luma >= minLuma) count++;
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

    private static byte[] BuildHudSurfaceMessagePack(string providerId, string label, long version, string title)
    {
        var w = new MsgPackWriter();

        void WriteDimPx(double px) { w.Array(2); w.UInt(0); w.Array(1); w.Double(px); }
        void WriteDimAuto() { w.Array(2); w.UInt(3); w.Array(0); }
        void WriteSize2(double width, double height, bool auto)
        {
            w.Array(2);
            if (auto) { WriteDimAuto(); WriteDimAuto(); }
            else { WriteDimPx(width); WriteDimPx(height); }
        }
        void WriteEdgesUniform(double px) { w.Array(4); WriteDimPx(px); WriteDimPx(px); WriteDimPx(px); WriteDimPx(px); }
        void WriteColorToken(string name) { w.Array(2); w.UInt(0); w.Array(1); w.Str(name); }
        void WriteColorRgba(byte r, byte g, byte b, byte a) { w.Array(2); w.UInt(1); w.Array(4); w.UInt(r); w.UInt(g); w.UInt(b); w.UInt(a); }
        void WriteBoolLiteral(bool v) { w.Array(2); w.UInt(0); w.Array(1); w.Bool(v); }
        void WriteTextLiteral(string text) { w.Array(2); w.UInt(0); w.Array(1); w.Str(text); }
        void WriteCommon(string id) { w.Array(3); w.Str(id); WriteBoolLiteral(true); w.Nil(); }

        void WriteBoxStyle(double pad, double gap, double margin = 0.0)
        {
            w.Array(26);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(1); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            WriteSize2(gap, gap, auto: false);
            WriteEdgesUniform(pad);
            WriteEdgesUniform(margin);
            WriteSize2(0, 0, auto: true);
            WriteSize2(0, 0, auto: true);
            WriteSize2(0, 0, auto: true);
            w.Array(2); w.UInt(0); w.Array(0);
            WriteEdgesUniform(0.0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Double(0.0);
            w.Double(0.0);
            WriteDimAuto();
            w.Array(0);
            w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            WriteDimAuto();
            WriteDimAuto();
            w.UInt(0);
            w.UInt(0);
        }

        void WriteTextNode(string id, string text)
        {
            w.Array(2);
            w.UInt(1);
            w.Array(9);
            WriteCommon(id);
            WriteTextLiteral(text);
            w.Str("body");
            w.Bool(false);
            w.Nil();
            w.Bool(false);
            w.Array(0);
            w.Array(0);
            w.Nil();
        }

        w.Array(6);
        w.Str(providerId);
        w.Str(label);
        w.Int(version);
        w.Str(title);

        w.Array(2);
        w.UInt(0);
        w.Array(5);
        WriteCommon("hud-card");
        WriteBoxStyle(pad: 14.0, gap: 5.0, margin: 18.0);

        w.Array(4);
        w.Array(2);
        w.UInt(1);
        w.Array(2);
        w.Array(2); w.UInt(0); w.Array(4); w.Double(0.0); w.Double(0.0); w.Double(460.0); w.Double(84.0);
        w.Array(2);
        w.Array(2); w.Double(0.0); WriteColorRgba(12, 16, 24, 224);
        w.Array(2); w.Double(1.0); WriteColorRgba(28, 34, 46, 206);
        w.Array(2);
        w.Array(2); w.UInt(0); w.Array(1); WriteColorToken("hud.border");
        w.Double(1.5);
        w.Array(4); w.Double(8.0); w.Double(8.0); w.Double(8.0); w.Double(8.0);
        w.Nil();

        w.Array(2); w.UInt(1); w.Array(0);

        w.Array(2);
        WriteTextNode("hud-title", "FENSALIR v2 // SPONZA CUT 3");
        WriteTextNode("hud-pipe", "SM 6.6 BINDLESS | REVERSE-Z | 4-SPLIT PSSM | DDS IBL");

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
            if (v <= 0x7F) buf.Add((byte)v);
            else if (v <= 0xFF) { buf.Add(0xCC); buf.Add((byte)v); }
            else if (v <= 0xFFFF) { buf.Add(0xCD); WriteU16((ushort)v); }
            else { buf.Add(0xCE); WriteU32((uint)v); }
        }
        public void Int(long v)
        {
            if (v >= 0) UInt((ulong)v);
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
            if (count < 16) buf.Add((byte)(0x90 | count));
            else { buf.Add(0xDC); WriteU16((ushort)count); }
        }
        public void Str(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            if (bytes.Length < 32) buf.Add((byte)(0xA0 | bytes.Length));
            else { buf.Add(0xD9); buf.Add((byte)bytes.Length); }
            buf.AddRange(bytes);
        }
        private void WriteU16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); buf.AddRange(b); }
        private void WriteU32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); buf.AddRange(b); }
        private void WriteI64(long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); buf.AddRange(b); }
        public byte[] ToArray() => buf.ToArray();
    }
}
