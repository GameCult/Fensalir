using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut18SkyVisIblTests
{
    private const uint Width = 256;
    private const uint Height = 128;

    [Fact]
    public void FrameLightingDataGpu_SizeIs112Bytes_16ByteAligned()
    {
        var size = Marshal.SizeOf<FrameLightingDataGpu>();
        Assert.Equal(112, size);
        Assert.Equal(0, size % 16);
    }

    [Fact]
    public void Cut18_SkyVisRoofOcclusion_IblTint_AndNullBackwardCompat_ZeroGbvErrors()
    {
        var repoRoot = FindRepoRoot();
        var irrPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_irradiance.dds");
        var pmremPath = Path.Combine(repoRoot, "src", "Fensalir.Host", "Assets", "Textures", "studio3_pmrem.dds");
        Assert.True(File.Exists(irrPath), $"Missing irradiance DDS: {irrPath}");
        Assert.True(File.Exists(pmremPath), $"Missing PMREM DDS: {pmremPath}");

        var tempFloorPath = WriteFlatNeutralFloorGltf();
        try
        {
            using var device = FensalirDevice.CreateHeadless(Width, Height, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var ibl = IblResources.LoadAndBake(device, bindless, irrPath, pmremPath);
            using var shadowPass = new ShadowPass(device, bindless, shadowMapSize: 256, frameCount: frameRing.FrameCount);
            using var pbrPass = new PbrMeshPass(device, bindless, Width, Height, frameCount: frameRing.FrameCount);
            using var skyVisPass = new SkyVisibilityPass(device, bindless, SkyVisibilityPass.DefaultResolution);
            using var floorMesh = GltfMeshLoader.LoadFromFile(device, bindless, tempFloorPath);

            // Build an occluder height grid with:
            // - Flat ground floor covering [-20, 20] x [-20, 20] at Y = 0
            // - Solid roof slab at Y = 6.0m over the LEFT side: X in [-12, -1], Z in [-10, 10]
            // - Open sky over the RIGHT side: X in [1, 12], Z in [-10, 10]
            var tris = new List<Vector3>();
            AddHorizontalQuad(tris, -20f, 20f, -20f, 20f, 0.0f);
            AddHorizontalQuad(tris, -12f, -1f, -10f, 10f, 6.0f);

            var heightGrid = SkyVisibilityPass.BuildOccluderHeightGrid(
                tris,
                SkyVisibilityPass.DefaultResolution,
                out var worldMinXZ,
                out var worldSizeXZ);

            skyVisPass.BakeFromHeightGrid(device, frameRing, heightGrid, worldMinXZ, worldSizeXZ);

            // Top-down-ish camera framing BOTH the covered floor pixel (X=-6, Z=0) on the left
            // and the open-sky floor pixel (X=+6, Z=0) on the right.
            var camPos = new Vector3(0.0f, 12.0f, 0.01f);
            var target = new Vector3(0.0f, 0.0f, 0.0f);
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(
                MathF.PI * 0.48f,
                (float)Width / Height,
                0.1f,
                100.0f);
            var viewProj = view * proj;

            var drawItems = new[] { new PbrMeshPass.DrawItem(floorMesh, Matrix4x4.Identity) };
            var hdrFp = GetPlacedFootprint(PbrMeshPass.HdrFormat, Width, Height, out var hdrBytes);
            using var rbOccluded = CreateReadback(device.Device, hdrBytes);
            using var rbTinted = CreateReadback(device.Device, hdrBytes);
            using var rbNullCompat = CreateReadback(device.Device, hdrBytes);

            // Pass 1: SkyVis ON + neutral white IblTint(1,1,1), zero direct sun (pure IBL).
            RenderFrame(
                device, frameRing, shadowPass, pbrPass, ibl, drawItems,
                camPos, target, viewProj, rbOccluded, hdrFp,
                skyVisPass.SkyVisSrv, skyVisPass.HeightOccSrv, worldMinXZ, worldSizeXZ, Vector3.One);

            // Pass 2: SkyVis OFF (null) + cool twilight blue IblTint(0.24, 0.40, 0.95).
            RenderFrame(
                device, frameRing, shadowPass, pbrPass, ibl, drawItems,
                camPos, target, viewProj, rbTinted, hdrFp,
                null, null, default, default, new Vector3(0.24f, 0.40f, 0.95f));

            // Pass 3: SkyVis OFF (null) + default IblTint (null) — backward-compatible full IBL.
            RenderFrame(
                device, frameRing, shadowPass, pbrPass, ibl, drawItems,
                camPos, target, viewProj, rbNullCompat, hdrFp,
                null, null, default, default, null);

            device.WaitForIdle();

            // Sample symmetric left (covered, X ≈ -6 -> px ≈ 64) and right (open, X ≈ +6 -> px ≈ 192) pixels.
            var leftCovered = SampleAverageRgb(rbOccluded, hdrFp, 56, 72, 56, 72);
            var rightOpen = SampleAverageRgb(rbOccluded, hdrFp, 184, 200, 56, 72);
            var tintedOpen = SampleAverageRgb(rbTinted, hdrFp, 184, 200, 56, 72);
            var nullCompatLeft = SampleAverageRgb(rbNullCompat, hdrFp, 56, 72, 56, 72);
            var nullCompatRight = SampleAverageRgb(rbNullCompat, hdrFp, 184, 200, 56, 72);

            var lumaCovered = Luma(leftCovered);
            var lumaOpen = Luma(rightOpen);
            var lumaNullLeft = Luma(nullCompatLeft);
            var lumaNullRight = Luma(nullCompatRight);

            Assert.True(lumaOpen > 0.01f, $"Expected measurable open-sky IBL luminance (> 0.01), got {lumaOpen:F4}");
            Assert.True(
                lumaCovered < lumaOpen * 0.30f,
                $"Expected covered floor pixel under Y=6m roof (< 0.30x open sky). covered={lumaCovered:F4}, open={lumaOpen:F4}, ratio={lumaCovered / MathF.Max(lumaOpen, 1e-6f):F3}");

            Assert.True(
                tintedOpen.Z > tintedOpen.X * 1.5f,
                $"Expected cool blue twilight IblTint to yield B > R * 1.5 on neutral floor, got R={tintedOpen.X:F4}, G={tintedOpen.Y:F4}, B={tintedOpen.Z:F4}");

            // With skyVisSrv == null, left and right receive identical full IBL.
            var nullDiff = MathF.Abs(lumaNullLeft - lumaNullRight);
            Assert.True(
                nullDiff < lumaNullRight * 0.05f,
                $"Expected backward-compatible full IBL when skyVisSrv is null (left={lumaNullLeft:F4}, right={lumaNullRight:F4})");
            Assert.True(
                lumaNullRight >= lumaOpen * 0.99f,
                $"Expected null-SkyVis full IBL ({lumaNullRight:F4}) >= horizon-occluded open sky ({lumaOpen:F4})");

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 D3D12/GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");
        }
        finally
        {
            try { File.Delete(tempFloorPath); } catch { /* best-effort cleanup */ }
        }
    }

    private static void RenderFrame(
        FensalirDevice device,
        FrameRing frameRing,
        ShadowPass shadowPass,
        PbrMeshPass pbrPass,
        IblResources ibl,
        IReadOnlyList<PbrMeshPass.DrawItem> drawItems,
        Vector3 camPos,
        Vector3 target,
        Matrix4x4 viewProj,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint hdrFp,
        BindlessSrv? skyVisSrv,
        BindlessSrv? heightOccSrv,
        Vector2 worldMinXZ,
        Vector2 worldSizeXZ,
        Vector3? iblTint)
    {
        var slot = frameRing.BeginFrame();
        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);

        var shadowSrv = shadowPass.Record(
            cmd,
            slot.Index,
            camPos,
            target,
            Vector3.UnitY,
            MathF.PI * 0.48f,
            (float)Width / Height,
            0.1f,
            100.0f,
            Vector3.Normalize(new Vector3(0.0f, 1.0f, 0.0f)),
            Vector3.One,
            sunIntensity: 0.0f,
            iblIntensity: 1.0f,
            drawItems: drawItems);

        pbrPass.Record(
            cmd,
            slot.Index,
            viewProj,
            camPos,
            drawItems,
            new Color4(0f, 0f, 0f, 1f),
            ibl,
            shadowSrv,
            usedDepthPrepass: false,
            skyVisSrv: skyVisSrv,
            heightOccSrv: heightOccSrv,
            skyVisWorldMinXZ: worldMinXZ,
            skyVisWorldSizeXZ: worldSizeXZ,
            iblTint: iblTint);

        pbrPass.HdrColor.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, hdrFp),
            0, 0, 0,
            new TextureCopyLocation(pbrPass.HdrColor.Resource, 0));
        pbrPass.HdrColor.Transition(cmd, ResourceStates.Common);

        cmd.Close();
        device.DirectQueue.ExecuteCommandList(cmd);
        frameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();
    }

    private static void AddHorizontalQuad(List<Vector3> tris, float minX, float maxX, float minZ, float maxZ, float y)
    {
        var p00 = new Vector3(minX, y, minZ);
        var p10 = new Vector3(maxX, y, minZ);
        var p01 = new Vector3(minX, y, maxZ);
        var p11 = new Vector3(maxX, y, maxZ);
        tris.Add(p00); tris.Add(p01); tris.Add(p11);
        tris.Add(p00); tris.Add(p11); tris.Add(p10);
    }

    private static Vector3 SampleAverageRgb(
        ID3D12Resource readback,
        PlacedSubresourceFootPrint fp,
        int x0, int x1, int y0, int y1)
    {
        var rowPitch = (int)fp.Footprint.RowPitch;
        var totalBytes = rowPitch * (int)fp.Footprint.Height;
        var raw = readback.Map<byte>(0, totalBytes);
        double r = 0, g = 0, b = 0;
        var count = 0;
        try
        {
            for (var y = y0; y < y1; y++)
            {
                var row = MemoryMarshal.Cast<byte, ushort>(raw.Slice(y * rowPitch, (int)Width * 8));
                for (var x = x0; x < x1; x++)
                {
                    r += (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 0]);
                    g += (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 1]);
                    b += (float)BitConverter.UInt16BitsToHalf(row[x * 4 + 2]);
                    count++;
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }

        var inv = 1.0 / Math.Max(1, count);
        return new Vector3((float)(r * inv), (float)(g * inv), (float)(b * inv));
    }

    private static float Luma(Vector3 rgb) => 0.2126f * rgb.X + 0.7152f * rgb.Y + 0.0722f * rgb.Z;

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong bytes)
        => device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var rowPitch = ((width * 8u) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
    }

    private static string WriteFlatNeutralFloorGltf()
    {
        // Minimal self-contained embedded glTF 2.0 neutral grey diffuse quad at Y = 0 ([-20, 20] x [-20, 20]).
        var positions = new[]
        {
            -20f, 0f, -20f,
             20f, 0f, -20f,
             20f, 0f,  20f,
            -20f, 0f,  20f,
        };
        var normals = new[]
        {
            0f, 1f, 0f,
            0f, 1f, 0f,
            0f, 1f, 0f,
            0f, 1f, 0f,
        };
        var uvs = new[]
        {
            0f, 0f,
            1f, 0f,
            1f, 1f,
            0f, 1f,
        };
        var indices = new ushort[] { 0, 2, 1, 0, 3, 2 };

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            foreach (var f in positions) bw.Write(f); // offset 0, len 48
            foreach (var f in normals) bw.Write(f);   // offset 48, len 48
            foreach (var f in uvs) bw.Write(f);       // offset 96, len 32
            foreach (var u in indices) bw.Write(u);   // offset 128, len 12
        }
        var b64 = Convert.ToBase64String(ms.ToArray());

        var json = $$"""
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [0] }],
              "nodes": [{ "mesh": 0 }],
              "materials": [{
                "pbrMetallicRoughness": {
                  "baseColorFactor": [0.75, 0.75, 0.75, 1.0],
                  "metallicFactor": 0.0,
                  "roughnessFactor": 0.9
                }
              }],
              "meshes": [{
                "primitives": [{
                  "attributes": { "POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2 },
                  "indices": 3,
                  "material": 0
                }]
              }],
              "buffers": [{
                "uri": "data:application/octet-stream;base64,{{b64}}",
                "byteLength": 140
              }],
              "bufferViews": [
                { "buffer": 0, "byteOffset": 0,   "byteLength": 48, "target": 34962 },
                { "buffer": 0, "byteOffset": 48,  "byteLength": 48, "target": 34962 },
                { "buffer": 0, "byteOffset": 96,  "byteLength": 32, "target": 34962 },
                { "buffer": 0, "byteOffset": 128, "byteLength": 12, "target": 34963 }
              ],
              "accessors": [
                { "bufferView": 0, "componentType": 5126, "count": 4, "type": "VEC3", "min": [-20, 0, -20], "max": [20, 0, 20] },
                { "bufferView": 1, "componentType": 5126, "count": 4, "type": "VEC3" },
                { "bufferView": 2, "componentType": 5126, "count": 4, "type": "VEC2" },
                { "bufferView": 3, "componentType": 5123, "count": 6, "type": "SCALAR" }
              ]
            }
            """;

        var path = Path.Combine(Path.GetTempPath(), $"fensalir_cut18_floor_{Guid.NewGuid():N}.gltf");
        File.WriteAllText(path, json);
        return path;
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
        throw new DirectoryNotFoundException("Could not locate Fensalir.sln.");
    }
}
