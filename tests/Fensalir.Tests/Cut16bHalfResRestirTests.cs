using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.D3D12;
using SharpGLTF.Memory;
using SharpGLTF.Schema2;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;
using Xunit.Abstractions;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class Cut16bHalfResRestirTests
{
    private readonly ITestOutputHelper output;

    public Cut16bHalfResRestirTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public void HalfResRestir_MatchesFullResMeanRadiance_ZeroNaNs_AndZeroGbvErrors()
    {
        const uint w = 256;
        const uint h = 256;

        var tempGlb = Path.Combine(Path.GetTempPath(), $"fensalir-cut16b-wall-pillar-{Guid.NewGuid():N}.glb");
        try
        {
            WriteWallAndPillarGlb(tempGlb);

            using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: true, enableGpuBasedValidation: true);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var blueNoise = new BlueNoiseResource(device, bindless);
            using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

            using var restirFull = new RestirDiPass(device, bindless, w, h, sharedBlueNoise: blueNoise, frameCount: frameRing.FrameCount, scale: RestirScale.Full);
            using var denoiserFull = new RestirDenoiserPass(device, bindless, w, h, frameCount: frameRing.FrameCount, scale: RestirScale.Full);

            using var restirHalf = new RestirDiPass(device, bindless, w, h, sharedBlueNoise: blueNoise, frameCount: frameRing.FrameCount, scale: RestirScale.Half);
            using var denoiserHalf = new RestirDenoiserPass(device, bindless, w, h, frameCount: frameRing.FrameCount, scale: RestirScale.Half);

            Assert.Equal(w / 2, restirHalf.TraceWidth);
            Assert.Equal(h / 2, restirHalf.TraceHeight);
            Assert.Equal(w / 2, denoiserHalf.DenoiseWidth);
            Assert.Equal(h / 2, denoiserHalf.DenoiseHeight);
            Assert.Equal(w, restirHalf.FullWidth);
            Assert.Equal(h, restirHalf.FullHeight);
            Assert.Equal(w, denoiserHalf.FullWidth);
            Assert.Equal(h, denoiserHalf.FullHeight);

            using var scene = GltfMeshLoader.LoadFromFile(device, bindless, tempGlb);

            var camPos = new Vector3(0f, 0f, 0f);
            var target = new Vector3(0f, 0f, -10f);
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            const float zNear = 0.25f;
            const float zFar = 100.0f;
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), 1.0f, zNear, zFar);
            var viewProj = view * proj;

            var lights = CreateLightGrid(64);
            var drawItems = new[] { new PbrMeshPass.DrawItem(scene, Matrix4x4.Identity) };
            var hdrFootprint = GetPlacedFootprint(PbrMeshPass.HdrFormat, w, h, out var hdrSize);
            using var fullReadback = CreateReadback(device.Device, hdrSize);
            using var halfReadback = CreateReadback(device.Device, hdrSize);

            // Run 8 frames at Full-res.
            restirFull.ResetHistory();
            denoiserFull.ResetHistory();
            for (uint frame = 0; frame < 8; frame++)
            {
                var slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                    CommandListType.Direct, slot.DirectAllocator);

                pbrPass.Record(
                    cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f),
                    ibl: null, shadowDataSrv: null, usedDepthPrepass: false);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                denoiserFull.PrepareRawTarget(cmd);
                restirFull.Record(
                    cmd, slot.Index, camSrv, pbrPass, lights, frame,
                    zNear: zNear, zFar: zFar,
                    outputRadianceUav: denoiserFull.RawUav,
                    demodulateAlbedo: true);
                denoiserFull.Record(cmd, slot.Index, pbrPass, zNear: zNear, zFar: zFar, demodulateAlbedo: true);

                if (frame == 7)
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, fullReadback, hdrFootprint);
                }

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();
            }

            // Run 8 frames at Half-res with full-res bilateral upsample.
            restirHalf.ResetHistory();
            denoiserHalf.ResetHistory();
            for (uint frame = 0; frame < 8; frame++)
            {
                var slot = frameRing.BeginFrame();
                using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                    CommandListType.Direct, slot.DirectAllocator);

                pbrPass.Record(
                    cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f),
                    ibl: null, shadowDataSrv: null, usedDepthPrepass: false);
                pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                denoiserHalf.PrepareRawTarget(cmd);
                restirHalf.Record(
                    cmd, slot.Index, camSrv, pbrPass, lights, frame,
                    zNear: zNear, zFar: zFar,
                    outputRadianceUav: denoiserHalf.RawUav,
                    demodulateAlbedo: true);
                denoiserHalf.Record(cmd, slot.Index, pbrPass, zNear: zNear, zFar: zFar, demodulateAlbedo: true);

                if (frame == 7)
                {
                    CopyTex2D(cmd, pbrPass.HdrColor, halfReadback, hdrFootprint);
                }

                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
                frameRing.EndFrame(device.DirectQueue);
                device.WaitForIdle();
            }

            var errors = device.DrainValidationErrors();
            Assert.True(errors.Count == 0, $"Expected 0 GBV errors, got {errors.Count}:\n{string.Join("\n", errors)}");

            var fullPx = ReadRgba16f(fullReadback, hdrFootprint, w, h);
            var halfPx = ReadRgba16f(halfReadback, hdrFootprint, w, h);

            foreach (var v in halfPx)
            {
                Assert.True(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z), "Non-finite half-res denoised HDR pixel.");
            }

            var (fullLitMean, _) = RegionStats(fullPx, w, x0: 68, y0: 100, x1: 112, y1: 156);
            var (halfLitMean, halfLitVar) = RegionStats(halfPx, w, x0: 68, y0: 100, x1: 112, y1: 156);
            var (halfShadowMean, _) = RegionStats(halfPx, w, x0: 218, y0: 108, x1: 242, y1: 148);

            output.WriteLine($"Full litMean={fullLitMean:F5} | Half litMean={halfLitMean:F5} (var={halfLitVar:E4}) | Half shadowMean={halfShadowMean:F5}");

            Assert.True(halfLitMean > 0.01f, $"Expected non-trivial lit wall radiance, got {halfLitMean:F5}");

            var relEnergyErr = MathF.Abs(halfLitMean - fullLitMean) / MathF.Max(fullLitMean, 1e-5f);
            Assert.True(
                relEnergyErr <= 0.15f,
                $"Expected half-res mean radiance within 15% of full-res: full={fullLitMean:F5}, half={halfLitMean:F5}, relErr={relEnergyErr:P1}");

            Assert.True(
                halfShadowMean < halfLitMean * 0.45f,
                $"Expected bilateral-upsampled pillar shadow < 0.45x lit wall: shadow={halfShadowMean:F5}, lit={halfLitMean:F5}");
        }
        finally
        {
            if (File.Exists(tempGlb))
            {
                File.Delete(tempGlb);
            }
        }
    }

    [Fact]
    public void HalfResRestir_IsSignificantlyFasterThanFullRes()
    {
        const uint w = 1280;
        const uint h = 720;
        const int warmupFrames = 6;
        const int timedFrames = 12;

        var tempGlb = Path.Combine(Path.GetTempPath(), $"fensalir-cut16b-perf-{Guid.NewGuid():N}.glb");
        try
        {
            WriteWallAndPillarGlb(tempGlb);

            using var device = FensalirDevice.CreateHeadless(w, h, enableDebugLayer: false, enableGpuBasedValidation: false);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var blueNoise = new BlueNoiseResource(device, bindless);
            using var pbrPass = new PbrMeshPass(device, bindless, w, h, frameCount: frameRing.FrameCount);

            using var restirFull = new RestirDiPass(device, bindless, w, h, sharedBlueNoise: blueNoise, frameCount: frameRing.FrameCount, scale: RestirScale.Full);
            using var denoiserFull = new RestirDenoiserPass(device, bindless, w, h, frameCount: frameRing.FrameCount, scale: RestirScale.Full);

            using var restirHalf = new RestirDiPass(device, bindless, w, h, sharedBlueNoise: blueNoise, frameCount: frameRing.FrameCount, scale: RestirScale.Half);
            using var denoiserHalf = new RestirDenoiserPass(device, bindless, w, h, frameCount: frameRing.FrameCount, scale: RestirScale.Half);

            using var scene = GltfMeshLoader.LoadFromFile(device, bindless, tempGlb);

            using var queryHeap = device.Device.CreateQueryHeap<ID3D12QueryHeap>(new QueryHeapDescription(QueryHeapType.Timestamp, 4));
            using var queryReadback = CreateReadback(device.Device, 32);
            device.DirectQueue.GetTimestampFrequency(out var freq);

            var camPos = new Vector3(0f, 0f, 0f);
            var target = new Vector3(0f, 0f, -10f);
            var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
            const float zNear = 0.25f;
            const float zFar = 100.0f;
            var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(55f * (MathF.PI / 180f), (float)w / h, zNear, zFar);
            var viewProj = view * proj;

            var lights = CreateLightGrid(64);
            var drawItems = new[] { new PbrMeshPass.DrawItem(scene, Matrix4x4.Identity) };

            (double Total, double Di, double Denoise) MeasureMedianMs(RestirDiPass restir, RestirDenoiserPass denoiser)
            {
                restir.ResetHistory();
                denoiser.ResetHistory();
                var totalSamples = new List<double>(timedFrames);
                var diSamples = new List<double>(timedFrames);
                var denSamples = new List<double>(timedFrames);

                for (uint frame = 0; frame < warmupFrames + timedFrames; frame++)
                {
                    var slot = frameRing.BeginFrame();
                    using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
                        CommandListType.Direct, slot.DirectAllocator);

                    pbrPass.Record(
                        cmd, slot.Index, viewProj, camPos, drawItems, new Color4(0f, 0f, 0f, 1f),
                        ibl: null, shadowDataSrv: null, usedDepthPrepass: false);
                    pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
                    cmd.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));

                    var camSrv = pbrPass.GetFrameCameraSrv(slot.Index);
                    if (frame >= warmupFrames)
                    {
                        cmd.EndQuery(queryHeap, QueryType.Timestamp, 0);
                    }

                    denoiser.PrepareRawTarget(cmd);
                    restir.Record(
                        cmd, slot.Index, camSrv, pbrPass, lights, frame,
                        zNear: zNear, zFar: zFar,
                        outputRadianceUav: denoiser.RawUav,
                        demodulateAlbedo: true);

                    if (frame >= warmupFrames)
                    {
                        cmd.EndQuery(queryHeap, QueryType.Timestamp, 1);
                    }

                    denoiser.Record(cmd, slot.Index, pbrPass, zNear: zNear, zFar: zFar, demodulateAlbedo: true);

                    if (frame >= warmupFrames)
                    {
                        cmd.EndQuery(queryHeap, QueryType.Timestamp, 2);
                        cmd.ResolveQueryData(queryHeap, QueryType.Timestamp, 0, 3, queryReadback, 0);
                    }

                    cmd.Close();
                    device.DirectQueue.ExecuteCommandList(cmd);
                    frameRing.EndFrame(device.DirectQueue);
                    device.WaitForIdle();

                    if (frame >= warmupFrames)
                    {
                        var ts = ReadTimestamps3(queryReadback);
                        if (ts.T2 >= ts.T0)
                        {
                            totalSamples.Add((ts.T2 - ts.T0) * 1000.0 / freq);
                            diSamples.Add((ts.T1 - ts.T0) * 1000.0 / freq);
                            denSamples.Add((ts.T2 - ts.T1) * 1000.0 / freq);
                        }
                    }
                }

                totalSamples.Sort();
                diSamples.Sort();
                denSamples.Sort();
                var mid = totalSamples.Count / 2;
                return (totalSamples[mid], diSamples[mid], denSamples[mid]);
            }

            var full = MeasureMedianMs(restirFull, denoiserFull);
            var half = MeasureMedianMs(restirHalf, denoiserHalf);
            var speedup = full.Total / Math.Max(half.Total, 1e-6);

            output.WriteLine($"1280x720 ReSTIR+SVGF GPU median: Full={full.Total:F3} ms (DI={full.Di:F3}, Den={full.Denoise:F3}) | Half={half.Total:F3} ms (DI={half.Di:F3}, Den={half.Denoise:F3}) | Speedup={speedup:F2}x");

            var maxHalfMs = full.Total > 12.0 ? 7.5 : 4.5;
            Assert.True(
                speedup >= 2.5,
                $"Expected Half-res ReSTIR+SVGF to be >= 2.5x faster than Full-res: Full={full.Total:F3} ms, Half={half.Total:F3} ms, Speedup={speedup:F2}x");
            Assert.True(
                half.Total < maxHalfMs,
                $"Expected Half-res ReSTIR+SVGF at 1280x720 to be < {maxHalfMs:F1} ms (full={full.Total:F3} ms), got {half.Total:F3} ms");
        }
        finally
        {
            if (File.Exists(tempGlb))
            {
                File.Delete(tempGlb);
            }
        }
    }

    private static RestirLightGpu[] CreateLightGrid(int count)
    {
        var lights = new RestirLightGpu[count];
        for (var i = 0; i < count; i++)
        {
            var row = i / 8;
            var col = i % 8;
            var x = -1.5f + (col - 3.5f) * 0.22f;
            var y = (row - 3.5f) * 0.20f;
            var z = -3.8f + ((i % 3) - 1) * 0.10f;
            lights[i] = RestirLightGpu.CreatePoint(
                new Vector3(x, y, z),
                range: 20.0f,
                color: new Vector3(1.0f, 0.85f, 0.65f),
                intensity: 1.8f,
                radius: 0.15f);
        }
        return lights;
    }

    private static (ulong T0, ulong T1, ulong T2) ReadTimestamps3(ID3D12Resource readback)
    {
        var span = readback.Map<byte>(0, 24);
        try
        {
            var longs = MemoryMarshal.Cast<byte, ulong>(span);
            return (longs[0], longs[1], longs[2]);
        }
        finally
        {
            readback.Unmap(0, null);
        }
    }

    private static (float Mean, float HighFreqVar) RegionStats(Vector4[] px, uint w, int x0, int y0, int x1, int y1)
    {
        double sum = 0;
        var count = 0;
        double diff2Sum = 0;
        var diffCount = 0;

        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var lum = Luminance(px[y * (int)w + x]);
                sum += lum;
                count++;
                if (x + 1 < x1)
                {
                    var lumR = Luminance(px[y * (int)w + x + 1]);
                    var d = lum - lumR;
                    diff2Sum += d * d;
                    diffCount++;
                }
            }
        }

        return ((float)(sum / Math.Max(count, 1)), (float)(0.5 * diff2Sum / Math.Max(diffCount, 1)));
    }

    private static float Luminance(Vector4 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

    private static void WriteWallAndPillarGlb(string path)
    {
        var model = ModelRoot.CreateModel();
        var mat = model.CreateMaterial("DiffuseWall");
        mat.InitializePBRMetallicRoughness();
        var baseColor = mat.FindChannel("BaseColor")!.Value;
        baseColor.Color = new Vector4(0.8f, 0.8f, 0.8f, 1.0f);
        var mr = mat.FindChannel("MetallicRoughness")!.Value;
        mr.Parameters[0].Value = 0.0f;
        mr.Parameters[1].Value = 0.85f;

        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<uint>();

        void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n)
        {
            var baseIdx = (uint)positions.Count;
            positions.Add(a); positions.Add(b); positions.Add(c); positions.Add(d);
            normals.Add(n); normals.Add(n); normals.Add(n); normals.Add(n);
            uvs.Add(new(0, 0)); uvs.Add(new(1, 0)); uvs.Add(new(1, 1)); uvs.Add(new(0, 1));
            indices.Add(baseIdx); indices.Add(baseIdx + 1); indices.Add(baseIdx + 2);
            indices.Add(baseIdx); indices.Add(baseIdx + 2); indices.Add(baseIdx + 3);
        }

        // Large diffuse receiver wall at z = -10.0 facing +Z.
        AddQuad(new(-8f, -8f, -10f), new(8f, -8f, -10f), new(8f, 8f, -10f), new(-8f, 8f, -10f), Vector3.UnitZ);
        // Occluding pillar at z = -6.0 (x in [0.15, 1.05], height = 5.0m).
        AddQuad(new(0.15f, -2.5f, -6.0f), new(1.05f, -2.5f, -6.0f), new(1.05f, 2.5f, -6.0f), new(0.15f, 2.5f, -6.0f), Vector3.UnitZ);

        var posBytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(positions)).ToArray();
        var nrmBytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(normals)).ToArray();
        var uvBytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(uvs)).ToArray();
        var idxBytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(indices)).ToArray();

        var mesh = model.CreateMesh("WallAndPillar");
        var prim = mesh.CreatePrimitive();
        prim.Material = mat;

        var posAcc = model.CreateAccessor();
        posAcc.SetData(model.UseBufferView(posBytes), 0, positions.Count, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("POSITION", posAcc);

        var nrmAcc = model.CreateAccessor();
        nrmAcc.SetData(model.UseBufferView(nrmBytes), 0, normals.Count, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("NORMAL", nrmAcc);

        var uvAcc = model.CreateAccessor();
        uvAcc.SetData(model.UseBufferView(uvBytes), 0, uvs.Count, new AttributeFormat(DimensionType.VEC2, EncodingType.FLOAT, false));
        prim.SetVertexAccessor("TEXCOORD_0", uvAcc);

        var idxAcc = model.CreateAccessor();
        idxAcc.SetData(model.UseBufferView(idxBytes), 0, indices.Count, new AttributeFormat(DimensionType.SCALAR, EncodingType.UNSIGNED_INT, false));
        prim.SetIndexAccessor(idxAcc);

        var scene = model.UseScene("Default");
        var node = scene.CreateNode("Root");
        node.Mesh = mesh;
        model.SaveGLB(path);
    }

    private static PlacedSubresourceFootPrint GetPlacedFootprint(Format format, uint width, uint height, out ulong totalBytes)
    {
        var bytesPerPixel = format == Format.R16G16B16A16_Float ? 8u : 4u;
        var rowPitch = ((width * bytesPerPixel) + 255u) & ~255u;
        totalBytes = (ulong)rowPitch * height;
        return new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
    }

    private static ID3D12Resource CreateReadback(ID3D12Device device, ulong size) =>
        device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(size), ResourceStates.CopyDest);

    private static void CopyTex2D(
        ID3D12GraphicsCommandList cmd,
        D3D12TrackedResource src,
        ID3D12Resource readback,
        PlacedSubresourceFootPrint footprint)
    {
        src.Transition(cmd, ResourceStates.CopySource);
        cmd.CopyTextureRegion(
            new TextureCopyLocation(readback, footprint),
            0, 0, 0,
            new TextureCopyLocation(src.Resource, 0),
            null);
    }

    private static Vector4[] ReadRgba16f(ID3D12Resource readback, PlacedSubresourceFootPrint footprint, uint w, uint h)
    {
        var result = new Vector4[w * h];
        var pitch = (int)footprint.Footprint.RowPitch;
        var data = readback.Map<byte>(0, (int)(pitch * h));
        try
        {
            for (var y = 0; y < h; y++)
            {
                var row = MemoryMarshal.Cast<byte, Half>(data.Slice(y * pitch, (int)w * 8));
                for (var x = 0; x < w; x++)
                {
                    result[y * (int)w + x] = new Vector4(
                        (float)row[x * 4 + 0],
                        (float)row[x * 4 + 1],
                        (float)row[x * 4 + 2],
                        (float)row[x * 4 + 3]);
                }
            }
        }
        finally
        {
            readback.Unmap(0, null);
        }
        return result;
    }
}
