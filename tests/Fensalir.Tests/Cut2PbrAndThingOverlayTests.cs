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
    public void ThingGpuInstance_LayoutMatchesAbiV7_128Bytes()
    {
        Assert.Equal(128, Marshal.SizeOf<ThingGpuInstance>());
        Assert.Equal(7u, ThingNative.thing_ffi_abi_version());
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

        var surfacePayload = ThingSurfaceBuilder.BuildHudSurface(
            providerId: "fensalir.cut2",
            label: "hud",
            version: 1,
            title: "Fensalir v2 HUD",
            lines:
            [
                "AETHERIA // FENSALIR v2",
                "NAKOVALNYA + ARSENAL DEPOT",
                "SM 6.6 BINDLESS | ACES 2.0 | THING 2.1",
            ],
            cardWidth: 380.0,
            cardHeight: 100.0,
            margin: 20.0,
            padding: 16.0,
            gap: 6.0,
            borderWidth: 1.5,
            cornerRadius: 10.0,
            gradStart: new ThingRgba(12, 22, 38, 226),
            gradEnd: new ThingRgba(26, 46, 72, 210));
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
}
