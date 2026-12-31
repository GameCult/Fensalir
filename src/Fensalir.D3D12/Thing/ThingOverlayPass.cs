using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.D3D12.Thing;

/// <summary>
/// Owns a Thing 2.1 <see cref="ThingHostHandle"/>, its GPU glyph atlas (Linear RGBA32I StructuredBuffer),
/// runtime-compiled HarfBuzz 15.2.0 SM 6.6 bindless shaders, and per-frame instance/clip/stop upload buffers.
/// Draws SOLID_RECT, GRADIENT_RECT, HBGPU_DRAW, HBGPU_PAINT, and IMAGE batches onto the tonemapped
/// B8G8R8A8_UNorm backbuffer using premultiplied alpha blending (Blend One OneMinusSrcAlpha).
/// </summary>
public sealed unsafe class ThingOverlayPass : IDisposable
{
    public const uint DefaultAtlasTotalTexels = 262_144u; // 4 MiB linear RGBA32I
    public const uint DefaultAtlasPersistentTexels = 196_608u; // 75% persistent
    public const uint DefaultAtlasResetWatermarkTexels = 131_072u; // 50% watermark (<= persistent)
    public const int BytesPerTexel = 16; // RGBA32I
    private const uint InvalidBindless = uint.MaxValue;

    private readonly FensalirDevice fensalirDevice;
    private readonly BindlessHeap bindless;
    private readonly uint totalTexels;
    private readonly uint width;
    private readonly uint height;

    private ThingHostHandle* host;
    private ID3D12PipelineState? rectPso;
    private ID3D12PipelineState? hbDrawPso;
    private ID3D12PipelineState? hbPaintPso;
    private BindlessSampler linearClampSampler;

    private D3D12TrackedResource? atlasTracked;
    private ID3D12Resource? atlasBuffer;
    private BindlessSrv atlasSrv;
    private ulong currentAtlasEpoch;

    private readonly int frameCount;
    private readonly PerFrameBuffers?[] frameBuffers;
    private readonly Dictionary<int, List<ID3D12Resource>> slotAtlasUploads = [];

    private const int InitialInstanceCapacity = 4096;
    private const int InitialClipCapacity = 512;
    private const int InitialStopCapacity = 4096;

    public ThingOverlayPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint width,
        uint height,
        string clientName = "fensalir.host",
        string? fontPath = null,
        uint totalTexels = DefaultAtlasTotalTexels,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        this.fensalirDevice = fensalirDevice ?? throw new ArgumentNullException(nameof(fensalirDevice));
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }

        this.width = Math.Max(1u, width);
        this.height = Math.Max(1u, height);
        this.totalTexels = totalTexels;
        this.frameCount = frameCount;
        frameBuffers = new PerFrameBuffers?[frameCount];

        var abi = ThingNative.thing_ffi_abi_version();
        if (abi != ThingNative.THING_FFI_ABI_VERSION)
        {
            throw new InvalidOperationException(
                $"thing_ffi ABI mismatch: expected {ThingNative.THING_FFI_ABI_VERSION}, got {abi}.");
        }

        HarfBuzzVersion = ThingNative.GetHarfBuzzVersion();

        // Create ThingHost
        var clientBytes = Encoding.UTF8.GetBytes(clientName);
        fixed (byte* clientPtr = clientBytes)
        {
            var cfg = new ThingHostConfig
            {
                client_ptr = clientPtr,
                client_len = (uint)clientBytes.Length,
                timeout_ms = 5000u,
                atlas = new ThingAtlasConfig
                {
                    total_texels = totalTexels,
                    persistent_texels = (totalTexels * 3u) / 4u,
                    reset_watermark_texels = totalTexels / 2u,
                    layout = ThingNative.THING_ATLAS_LAYOUT_LINEAR,
                    tex2d_width = 0u,
                    texel_format = ThingNative.THING_ATLAS_FORMAT_RGBA32I,
                },
            };

            ThingHostHandle* created = null;
            var rc = ThingNative.thing_host_create(&cfg, &created);
            if (rc != ThingNative.THING_OK || created == null)
            {
                throw new InvalidOperationException($"thing_host_create failed with status {rc}.");
            }

            host = created;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(fontPath) && File.Exists(fontPath))
            {
                var (_, fontId) = RegisterFace(File.ReadAllBytes(fontPath));
                PrimaryFontId = fontId;
            }

            // Create GPU glyph atlas (Linear RGBA32I StructuredBuffer)
            atlasBuffer = fensalirDevice.Device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer((ulong)totalTexels * BytesPerTexel),
                ResourceStates.Common);
            atlasTracked = new D3D12TrackedResource(atlasBuffer, ResourceStates.Common, "Fensalir.ThingAtlas", ownsResource: false);
            atlasSrv = bindless.AllocateSrv(atlasBuffer, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = totalTexels,
                    StructureByteStride = BytesPerTexel,
                },
            });

            for (var i = 0; i < frameBuffers.Length; i++)
            {
                frameBuffers[i] = new PerFrameBuffers(fensalirDevice.Device, bindless, i);
            }

            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);

            // Compile ThingRect + runtime HarfBuzz 15.2.0 HLSL shaders
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var rectVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ThingRect.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var rectPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ThingRect.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

            var (hbDrawVs, hbDrawPs) = CompileHarfBuzzShaders(compiler, includePaint: false);
            var (hbPaintVs, hbPaintPs) = CompileHarfBuzzShaders(compiler, includePaint: true);

            rectPso = CreateOverlayPso(fensalirDevice.Device, bindless.RootSignature, rectVs, rectPs, "Fensalir.ThingRectPso");
            hbDrawPso = CreateOverlayPso(fensalirDevice.Device, bindless.RootSignature, hbDrawVs, hbDrawPs, "Fensalir.ThingHbDrawPso");
            hbPaintPso = CreateOverlayPso(fensalirDevice.Device, bindless.RootSignature, hbPaintVs, hbPaintPs, "Fensalir.ThingHbPaintPso");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string HarfBuzzVersion { get; }
    public uint Width => width;
    public uint Height => height;
    public ulong CurrentAtlasEpoch => currentAtlasEpoch;
    public uint? PrimaryFontId { get; private set; }
    public uint LastBatchCount { get; private set; }
    public uint LastInstanceCount { get; private set; }
    public uint LastAtlasChunkCount { get; private set; }
    public uint SkippedEmbedCount { get; private set; }
    public uint SkippedImageCount { get; private set; }
    public List<string> LastDiagnostics { get; } = [];

    public (uint FaceId, uint FontId) RegisterFace(byte[] fontBytes, uint faceIndex = 0u)
    {
        EnsureAlive();
        uint faceId = 0, fontId = 0;
        fixed (byte* ptr = fontBytes)
        {
            var rc = ThingNative.thing_host_register_face(host, ptr, (uint)fontBytes.Length, faceIndex, &faceId, &fontId);
            ThrowOnError(rc, "thing_host_register_face");
        }

        return (faceId, fontId);
    }

    public void SetThemeColors(IReadOnlyList<(string Name, ThingRgba Color)> colors, float scrollbar = 1.0f) =>
        SetTheme(colors, Array.Empty<ThingThemeStyleSpec>(), scrollbar);

    public readonly record struct ThingThemeStyleSpec(
        string Name,
        ThingRgba Color,
        float Size,
        uint? FontId = null,
        bool Bold = false,
        bool Italic = false,
        ThingDropShadow? Shadow = null);

    public void SetTheme(
        IReadOnlyList<(string Name, ThingRgba Color)> colors,
        IReadOnlyList<ThingThemeStyleSpec> styles,
        float scrollbar = 1.0f)
    {
        EnsureAlive();
        var pinnedColorNames = new GCHandle[colors.Count];
        var colorEntries = new ThingThemeColor[colors.Count];
        var pinnedStyleNames = new GCHandle[styles.Count];
        var styleEntries = new ThingThemeStyle[styles.Count];
        try
        {
            for (var i = 0; i < colors.Count; i++)
            {
                var bytes = Encoding.UTF8.GetBytes(colors[i].Name);
                pinnedColorNames[i] = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                colorEntries[i] = new ThingThemeColor
                {
                    name_ptr = (byte*)pinnedColorNames[i].AddrOfPinnedObject(),
                    name_len = (uint)bytes.Length,
                    color = colors[i].Color,
                };
            }

            for (var i = 0; i < styles.Count; i++)
            {
                var spec = styles[i];
                var bytes = Encoding.UTF8.GetBytes(spec.Name);
                pinnedStyleNames[i] = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                styleEntries[i] = new ThingThemeStyle
                {
                    name_ptr = (byte*)pinnedStyleNames[i].AddrOfPinnedObject(),
                    name_len = (uint)bytes.Length,
                    color = spec.Color,
                    has_font = spec.FontId.HasValue ? 1u : 0u,
                    font_id = spec.FontId ?? 0u,
                    size = spec.Size,
                    bold = spec.Bold ? 1u : 0u,
                    italic = spec.Italic ? 1u : 0u,
                    has_shadow = spec.Shadow.HasValue ? 1u : 0u,
                    shadow = spec.Shadow ?? default,
                };
            }

            fixed (ThingThemeColor* colorPtr = colorEntries)
            fixed (ThingThemeStyle* stylePtr = styleEntries)
            {
                var rc = ThingNative.thing_host_set_theme(
                    host,
                    colorEntries.Length > 0 ? colorPtr : null,
                    (uint)colorEntries.Length,
                    styleEntries.Length > 0 ? stylePtr : null,
                    (uint)styleEntries.Length,
                    scrollbar);
                ThrowOnError(rc, "thing_host_set_theme");
            }
        }
        finally
        {
            foreach (var h in pinnedColorNames)
            {
                if (h.IsAllocated) h.Free();
            }

            foreach (var h in pinnedStyleNames)
            {
                if (h.IsAllocated) h.Free();
            }
        }
    }

    public void AdmitAndShowSurface(
        string providerId,
        string surfaceKey,
        byte[] messagePackPayload,
        string storedAt = "2026-12-30T00:00:00Z")
    {
        EnsureAlive();
        var providerBytes = Encoding.UTF8.GetBytes(providerId);
        var schemaBytes = Encoding.UTF8.GetBytes("gamecult.thing.surface");
        var keyBytes = Encoding.UTF8.GetBytes(surfaceKey);
        var storedAtBytes = Encoding.UTF8.GetBytes(storedAt);

        fixed (byte* p = providerBytes)
        fixed (byte* s = schemaBytes)
        fixed (byte* k = keyBytes)
        fixed (byte* payload = messagePackPayload)
        fixed (byte* ts = storedAtBytes)
        {
            var rc = ThingNative.thing_host_admit_contract(
                host,
                p, (uint)providerBytes.Length,
                s, (uint)schemaBytes.Length,
                k, (uint)keyBytes.Length,
                payload, (uint)messagePackPayload.Length,
                ts, (uint)storedAtBytes.Length);
            ThrowOnError(rc, "thing_host_admit_contract");

            rc = ThingNative.thing_host_show_surface(
                host,
                p, (uint)providerBytes.Length,
                k, (uint)keyBytes.Length);
            ThrowOnError(rc, "thing_host_show_surface");
        }
    }

    public void StepCompileAndRecord(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        long nowMs,
        ulong frameId,
        ulong completedFrameId,
        CpuDescriptorHandle dstRtv,
        float scale = 1.0f)
    {
        EnsureAlive();
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        if (slotAtlasUploads.TryGetValue(frameSlotIndex, out var oldUploads))
        {
            foreach (var res in oldUploads)
            {
                res.Dispose();
            }

            oldUploads.Clear();
        }
        else
        {
            oldUploads = [];
            slotAtlasUploads[frameSlotIndex] = oldUploads;
        }

        ThingFrameView* fv = null;
        var rc = ThingNative.thing_host_step(host, nowMs, width / scale, height / scale, scale, &fv);
        ThrowOnError(rc, "thing_host_step");

        LastDiagnostics.Clear();
        if (fv != null && fv->diagnostics_len > 0u && fv->diagnostics_ptr != null)
        {
            for (uint d = 0; d < fv->diagnostics_len; d++)
            {
                var diag = fv->diagnostics_ptr[d];
                var detail = diag.detail.len > 0u && fv->bytes_ptr != null
                    ? Encoding.UTF8.GetString(fv->bytes_ptr + diag.detail.off, (int)diag.detail.len)
                    : string.Empty;
                LastDiagnostics.Add($"[code={diag.code}] {detail}");
            }
        }

        ThingGpuFrameView* gpu = null;
        ThingCompileError cerr = default;
        rc = ThingNative.thing_host_compile_gpu_v2(host, frameId, completedFrameId, &gpu, &cerr);
        if (rc != ThingNative.THING_OK || gpu == null)
        {
            throw new InvalidOperationException(
                $"thing_host_compile_gpu failed (rc={rc}, kind={cerr.kind}, frameId={frameId}, completed={completedFrameId}): {ThingNative.GetLastError(host)}");
        }

        ApplyAtlasDelta(commandList, oldUploads, in gpu->atlas_delta);

        var fb = frameBuffers[frameSlotIndex]!;
        fb.Upload(gpu);

        LastBatchCount = gpu->batches_len;
        LastInstanceCount = gpu->instances_len;
        LastAtlasChunkCount = gpu->atlas_delta.chunks_len;

        if (gpu->batches_len == 0u || gpu->instances_len == 0u)
        {
            return;
        }

        commandList.OMSetRenderTargets(dstRtv);
        commandList.RSSetViewport(new Viewport(0, 0, width, height, 0f, 1f));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);

        var root = new ThingRootConstants
        {
            InstancesSrv = fb.InstanceSrv.Index,
            ClipsSrv = fb.ClipCount > 0 ? fb.ClipSrv.Index : InvalidBindless,
            StopsSrv = fb.StopCount > 0 ? fb.StopSrv.Index : InvalidBindless,
            AtlasSrv = atlasSrv.Index,
            ImageSrv = InvalidBindless,
            SamplerIdx = linearClampSampler.Index,
            ViewportW = width / scale,
            ViewportH = height / scale,
            PhysicalW = width,
            PhysicalH = height,
        };

        for (uint i = 0; i < gpu->batches_len; i++)
        {
            var batch = gpu->batches_ptr[i];
            if (batch.count == 0u)
            {
                continue;
            }

            if (batch.kind == ThingNative.THING_BATCH_EMBED)
            {
                SkippedEmbedCount++;
                continue;
            }

            if (batch.kind == ThingNative.THING_BATCH_IMAGE)
            {
                SkippedImageCount++;
                continue;
            }

            if (batch.has_scissor != 0u)
            {
                var left = Math.Clamp((int)MathF.Floor(batch.scissor.x * scale), 0, (int)width);
                var top = Math.Clamp((int)MathF.Floor(batch.scissor.y * scale), 0, (int)height);
                var right = Math.Clamp((int)MathF.Ceiling((batch.scissor.x + batch.scissor.w) * scale), left, (int)width);
                var bottom = Math.Clamp((int)MathF.Ceiling((batch.scissor.y + batch.scissor.h) * scale), top, (int)height);
                if (right <= left || bottom <= top)
                {
                    continue;
                }

                commandList.RSSetScissorRect(new RectI(left, top, right - left, bottom - top));
            }
            else
            {
                commandList.RSSetScissorRect(new RectI(0, 0, (int)width, (int)height));
            }

            root.BatchStart = batch.start;
            root.HasClip = batch.has_clip;
            root.ClipId = batch.clip_id;
            root.ImageSrv = InvalidBindless;

            switch (batch.kind)
            {
                case ThingNative.THING_BATCH_SOLID_RECT:
                case ThingNative.THING_BATCH_GRADIENT_RECT:
                    commandList.SetPipelineState(rectPso!);
                    break;
                case ThingNative.THING_BATCH_HBGPU_DRAW:
                    commandList.SetPipelineState(hbDrawPso!);
                    break;
                case ThingNative.THING_BATCH_HBGPU_PAINT:
                    commandList.SetPipelineState(hbPaintPso!);
                    break;
                default:
                    continue;
            }

            commandList.SetGraphicsRoot32BitConstants(0, 16, &root, 0);
            commandList.DrawInstanced(6, batch.count, 0, 0);
        }
    }

    private void ApplyAtlasDelta(
        ID3D12GraphicsCommandList commandList,
        List<ID3D12Resource> slotUploads,
        in ThingAtlasDelta delta)
    {
        if (delta.texel_format != ThingNative.THING_ATLAS_FORMAT_RGBA32I)
        {
            throw new NotSupportedException($"Expected RGBA32I atlas format (1), got {delta.texel_format}.");
        }

        if (delta.full_reset != 0u || currentAtlasEpoch == 0UL)
        {
            currentAtlasEpoch = delta.epoch;
        }
        else if (delta.epoch != currentAtlasEpoch)
        {
            throw new InvalidOperationException(
                $"Thing atlas epoch changed from {currentAtlasEpoch} to {delta.epoch} without full_reset.");
        }

        if (delta.chunks_len == 0u || delta.chunks_ptr == null || delta.staging_bytes_ptr == null)
        {
            return;
        }

        atlasTracked!.Transition(commandList, ResourceStates.CopyDest);

        for (uint i = 0; i < delta.chunks_len; i++)
        {
            var chunk = delta.chunks_ptr[i];
            if (chunk.texel_len == 0u || chunk.byte_len == 0u)
            {
                continue;
            }

            var dstOffsetBytes = (ulong)chunk.dst_texel_offset * BytesPerTexel;
            var uploadSize = ((ulong)chunk.byte_len + 255UL) & ~255UL;
            var uploadBuf = fensalirDevice.Device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(uploadSize),
                ResourceStates.GenericRead);
            uploadBuf.Name = $"Fensalir.ThingAtlasUpload.{delta.frame_id}.{i}";
            slotUploads.Add(uploadBuf);

            var mapped = (byte*)uploadBuf.Map<byte>(0);
            try
            {
                Buffer.MemoryCopy(
                    delta.staging_bytes_ptr + chunk.byte_offset,
                    mapped,
                    uploadSize,
                    chunk.byte_len);
            }
            finally
            {
                uploadBuf.Unmap(0, null);
            }

            commandList.CopyBufferRegion(atlasBuffer!, dstOffsetBytes, uploadBuf, 0, chunk.byte_len);
        }

        atlasTracked!.Transition(commandList, ResourceStates.PixelShaderResource);
    }

    private static (ReadOnlyMemory<byte> Vs, ReadOnlyMemory<byte> Ps) CompileHarfBuzzShaders(
        DxcShaderCompiler compiler,
        bool includePaint)
    {
        var vertShared = ThingNative.GetShaderSourceUtf8(
            ThingNative.THING_SHADER_STAGE_VERTEX, ThingNative.THING_SHADER_KIND_SHARED, ThingNative.THING_SHADER_LANG_HLSL);
        var fragShared = ThingNative.GetShaderSourceUtf8(
            ThingNative.THING_SHADER_STAGE_FRAGMENT, ThingNative.THING_SHADER_KIND_SHARED, ThingNative.THING_SHADER_LANG_HLSL);
        var fragDraw = ThingNative.GetShaderSourceUtf8(
            ThingNative.THING_SHADER_STAGE_FRAGMENT, ThingNative.THING_SHADER_KIND_DRAW, ThingNative.THING_SHADER_LANG_HLSL);
        var fragPaint = includePaint
            ? ThingNative.GetShaderSourceUtf8(
                ThingNative.THING_SHADER_STAGE_FRAGMENT, ThingNative.THING_SHADER_KIND_PAINT, ThingNative.THING_SHADER_LANG_HLSL)
            : string.Empty;

        // Replace direct hb_gpu_atlas[offset] accesses with our SM 6.6 bindless helper.
        fragShared = fragShared.Replace("hb_gpu_atlas[offset]", "_fensalir_hb_fetch(offset)", StringComparison.Ordinal);

        const string CommonHeader = """
            #define HB_GPU_NO_MSAA
            #define HB_GPU_UNITS_PER_EM 4
            static const uint INVALID_BINDLESS = 0xffffffffu;

            struct ThingRootConstants
            {
                uint InstancesSrv;
                uint ClipsSrv;
                uint StopsSrv;
                uint AtlasSrv;
                uint ImageSrv;
                uint SamplerIdx;
                uint BatchStart;
                uint HasClip;
                uint ClipId;
                float ViewportW;
                float ViewportH;
                float PhysicalW;
                float PhysicalH;
                uint Pad0;
                uint Pad1;
                uint Pad2;
            };
            ConstantBuffer<ThingRootConstants> gThing : register(b0);

            struct ThingAffine2D { float a; float b; float c; float d; float tx; float ty; };
            struct ThingGpuInstance
            {
                float4 bounds;
                float4 radii;
                ThingAffine2D transform;
                float4 color;
                float4 gradient;
                float opacity;
                float stroke_width;
                float shadow_blur_px;
                uint atlas_offset;
                uint flags;
                uint data_offset;
                uint data_len;
            };
            struct ThingGpuClipRect
            {
                float4 rect;
                float4 radii;
                ThingAffine2D inv_transform;
                uint has_parent;
                uint parent;
            };
            struct ThingGradientStop { float offset; uint rgba; };

            static const float2 kThingQuad[6] = {
                float2(0.0f, 0.0f), float2(1.0f, 0.0f), float2(1.0f, 1.0f),
                float2(0.0f, 0.0f), float2(1.0f, 1.0f), float2(0.0f, 1.0f)
            };

            float2 ThingApplyAffine(ThingAffine2D m, float2 p)
            {
                return float2(m.a * p.x + m.c * p.y + m.tx, m.b * p.x + m.d * p.y + m.ty);
            }

            float4x4 ThingAffineToMatrix(ThingAffine2D m)
            {
                return float4x4(
                    m.a, m.c, 0.0f, m.tx,
                    m.b, m.d, 0.0f, m.ty,
                    0.0f, 0.0f, 1.0f, 0.0f,
                    0.0f, 0.0f, 0.0f, 1.0f);
            }

            float4x4 ThingMakeOrtho()
            {
                float sx = 2.0f / max(gThing.ViewportW, 1.0f);
                float sy = -2.0f / max(gThing.ViewportH, 1.0f);
                return float4x4(
                    sx, 0.0f, 0.0f, -1.0f,
                    0.0f, sy, 0.0f, 1.0f,
                    0.0f, 0.0f, 1.0f, 0.0f,
                    0.0f, 0.0f, 0.0f, 1.0f);
            }

            int4 _fensalir_hb_fetch(int offset)
            {
                StructuredBuffer<int4> atlas = ResourceDescriptorHeap[gThing.AtlasSrv];
                return atlas[offset];
            }
            """;

        var vsSource = $$"""
            {{CommonHeader}}
            {{vertShared}}

            struct VsOut
            {
                float4 Position : SV_Position;
                float2 TexCoord : TEXCOORD0;
                float2 ScreenPos : TEXCOORD1;
                nointerpolation uint InstIdx : TEXCOORD2;
            };

            VsOut main(uint vid : SV_VertexID, uint iid : SV_InstanceID)
            {
                StructuredBuffer<ThingGpuInstance> instances = ResourceDescriptorHeap[gThing.InstancesSrv];
                uint idx = gThing.BatchStart + iid;
                ThingGpuInstance inst = instances[idx];
                float2 c01 = kThingQuad[vid];
                float2 pos = lerp(inst.bounds.xy, inst.bounds.zw, c01);
                float2 normal = c01 * 2.0f - 1.0f;

                if ((inst.flags & 1u) != 0u && inst.shadow_blur_px > 0.0f)
                {
                    float det = inst.transform.a * inst.transform.d - inst.transform.b * inst.transform.c;
                    float invDet = abs(det) > 1e-6f ? (1.0f / abs(det)) : 0.0f;
                    float2 emPad = float2(
                        abs(inst.transform.d) + abs(inst.transform.c),
                        abs(inst.transform.b) + abs(inst.transform.a)) * (inst.shadow_blur_px * invDet);
                    pos += normal * emPad;
                }

                float2 texcoord = pos;
                float4x4 m = mul(ThingMakeOrtho(), ThingAffineToMatrix(inst.transform));
                hb_gpu_dilate(pos, texcoord, normal, float4(1.0f, 0.0f, 0.0f, 1.0f), m, float2(gThing.PhysicalW, gThing.PhysicalH));

                VsOut o;
                o.Position = mul(m, float4(pos, 0.0f, 1.0f));
                o.TexCoord = texcoord;
                o.ScreenPos = ThingApplyAffine(inst.transform, pos);
                o.InstIdx = idx;
                return o;
            }
            """;

        var psBody = includePaint
            ? """
              if ((inst.flags & 1u) != 0u && inst.shadow_blur_px > 0.0f)
              {
                  discard;
              }
              float covUnused = 0.0f;
              float4 acc = hb_gpu_paint(input.TexCoord, inst.atlas_offset, inst.color, covUnused);
              return acc * (clipCov * inst.opacity);
              """
            : """
              float2 basePixelsPerEm = 1.0f / max(fwidth(input.TexCoord), float2(1e-6f, 1e-6f));
              float cov;
              if ((inst.flags & 1u) != 0u && inst.shadow_blur_px > 0.0f)
              {
                  float scaleX = gThing.PhysicalW / max(gThing.ViewportW, 1.0f);
                  float blurPhysicalPx = inst.shadow_blur_px * scaleX;
                  float2 blurPixelsPerEm = basePixelsPerEm / max(1.0f, 2.0f * blurPhysicalPx);
                  cov = _hb_gpu_slug(input.TexCoord, blurPixelsPerEm, (int)inst.atlas_offset);
              }
              else
              {
                  cov = _hb_gpu_slug(input.TexCoord, basePixelsPerEm, (int)inst.atlas_offset);
              }
              float4 fillPremul = ThingEvalFillSrgbPremul(inst, input.TexCoord);
              return fillPremul * (cov * clipCov * inst.opacity);
              """;

        var psSource = $$"""
            {{CommonHeader}}
            {{fragShared}}
            {{fragDraw}}
            {{fragPaint}}

            float4 ThingUnpackRgbaSrgb(uint rgba)
            {
                return float4(
                    (float)(rgba & 0xffu) / 255.0f,
                    (float)((rgba >> 8) & 0xffu) / 255.0f,
                    (float)((rgba >> 16) & 0xffu) / 255.0f,
                    (float)((rgba >> 24) & 0xffu) / 255.0f);
            }

            float4 ThingEvalFillSrgbPremul(ThingGpuInstance inst, float2 samplePos)
            {
                if (inst.data_len == 0u || gThing.StopsSrv == INVALID_BINDLESS)
                {
                    return float4(inst.color.rgb * inst.color.a, inst.color.a);
                }

                float t = 0.0f;
                if ((inst.flags & 2u) != 0u)
                {
                    float rad = max(inst.gradient.z, 1e-6f);
                    t = length(samplePos - inst.gradient.xy) / rad;
                }
                else
                {
                    float2 d = inst.gradient.zw - inst.gradient.xy;
                    float denom = dot(d, d);
                    t = (denom > 1e-6f) ? dot(samplePos - inst.gradient.xy, d) / denom : 0.0f;
                }
                t = saturate(t);

                StructuredBuffer<ThingGradientStop> stops = ResourceDescriptorHeap[gThing.StopsSrv];
                ThingGradientStop s0 = stops[inst.data_offset];
                float4 c0 = ThingUnpackRgbaSrgb(s0.rgba);
                float4 p0 = float4(c0.rgb * c0.a, c0.a);
                if (t <= s0.offset || inst.data_len == 1u)
                {
                    return p0;
                }

                float offPrev = s0.offset;
                float4 pPrev = p0;
                [loop]
                for (uint i = 1u; i < inst.data_len; i++)
                {
                    ThingGradientStop s1 = stops[inst.data_offset + i];
                    float4 c1 = ThingUnpackRgbaSrgb(s1.rgba);
                    float4 p1 = float4(c1.rgb * c1.a, c1.a);
                    if (t <= s1.offset)
                    {
                        float span = s1.offset - offPrev;
                        float f = (span > 1e-6f) ? (t - offPrev) / span : 0.0f;
                        return lerp(pPrev, p1, f);
                    }
                    offPrev = s1.offset;
                    pPrev = p1;
                }

                return pPrev;
            }

            float4 ThingClampCssRadii(float w, float h, float4 r)
            {
                float f = 1.0f;
                float s0 = r.x + r.y;
                float s1 = r.w + r.z;
                float s2 = r.x + r.w;
                float s3 = r.y + r.z;
                if (s0 > w && s0 > 0.0f) f = min(f, w / s0);
                if (s1 > w && s1 > 0.0f) f = min(f, w / s1);
                if (s2 > h && s2 > 0.0f) f = min(f, h / s2);
                if (s3 > h && s3 > 0.0f) f = min(f, h / s3);
                return r * f;
            }

            float ThingSdRoundedBox(float2 p, float2 halfSize, float4 radii)
            {
                float2 rSide = (p.x > 0.0f) ? float2(radii.y, radii.z) : float2(radii.x, radii.w);
                float r = (p.y > 0.0f) ? rSide.y : rSide.x;
                float2 q = abs(p) - halfSize + r;
                return min(max(q.x, q.y), 0.0f) + length(max(q, 0.0f)) - r;
            }

            float ThingEvalClipCoverage(float2 screenPos)
            {
                if (gThing.HasClip == 0u || gThing.ClipsSrv == INVALID_BINDLESS)
                {
                    return 1.0f;
                }
                StructuredBuffer<ThingGpuClipRect> clips = ResourceDescriptorHeap[gThing.ClipsSrv];
                float cov = 1.0f;
                uint cid = gThing.ClipId;
                [loop]
                for (int step = 0; step < 16; step++)
                {
                    ThingGpuClipRect c = clips[cid];
                    float2 lp = ThingApplyAffine(c.inv_transform, screenPos);
                    float2 halfSize = 0.5f * c.rect.zw;
                    float2 center = c.rect.xy + halfSize;
                    float4 radii = ThingClampCssRadii(c.rect.z, c.rect.w, c.radii);
                    float sd = ThingSdRoundedBox(lp - center, halfSize, radii);
                    float aa = max(length(float2(ddx(sd), ddy(sd))), 1e-4f);
                    cov *= saturate(0.5f - sd / aa);
                    if (c.has_parent == 0u) break;
                    cid = c.parent;
                }
                return cov;
            }

            struct PsIn
            {
                float4 Position : SV_Position;
                float2 TexCoord : TEXCOORD0;
                float2 ScreenPos : TEXCOORD1;
                nointerpolation uint InstIdx : TEXCOORD2;
            };

            float4 main(PsIn input) : SV_Target0
            {
                StructuredBuffer<ThingGpuInstance> instances = ResourceDescriptorHeap[gThing.InstancesSrv];
                ThingGpuInstance inst = instances[input.InstIdx];
                float clipCov = ThingEvalClipCoverage(input.ScreenPos);
                {{psBody}}
            }
            """;

        var tag = includePaint ? "HbPaint" : "HbDraw";
        var vs = compiler.CompileSource(vsSource, $"Thing{tag}.vs.hlsl", "main", DxcShaderCompiler.DefaultVertexProfile);
        var ps = compiler.CompileSource(psSource, $"Thing{tag}.ps.hlsl", "main", DxcShaderCompiler.DefaultPixelProfile);
        return (vs, ps);
    }

    private static ID3D12PipelineState CreateOverlayPso(
        ID3D12Device device,
        ID3D12RootSignature rootSignature,
        ReadOnlyMemory<byte> vs,
        ReadOnlyMemory<byte> ps,
        string name)
    {
        var blend = new BlendDescription
        {
            AlphaToCoverageEnable = false,
            IndependentBlendEnable = false,
        };
        blend.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            LogicOpEnable = false,
            SourceBlend = Blend.One,
            DestinationBlend = Blend.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.InverseSourceAlpha,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };

        var pso = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
        {
            RootSignature = rootSignature,
            VertexShader = vs.ToArray(),
            PixelShader = ps.ToArray(),
            BlendState = blend,
            SampleMask = uint.MaxValue,
            RasterizerState = RasterizerDescription.CullNone,
            DepthStencilState = DepthStencilDescription.None,
            InputLayout = new InputLayoutDescription([]),
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [FensalirDevice.BackBufferFormat],
            SampleDescription = new SampleDescription(1, 0),
        });
        pso.Name = name;
        return pso;
    }

    private void ThrowOnError(int rc, string call)
    {
        if (rc != ThingNative.THING_OK)
        {
            throw new InvalidOperationException($"{call} failed (rc={rc}): {ThingNative.GetLastError(host)}");
        }
    }

    private void EnsureAlive()
    {
        if (host == null)
        {
            throw new ObjectDisposedException(nameof(ThingOverlayPass));
        }
    }

    public void Dispose()
    {
        foreach (var list in slotAtlasUploads.Values)
        {
            foreach (var res in list)
            {
                res.Dispose();
            }

            list.Clear();
        }

        slotAtlasUploads.Clear();

        for (var i = 0; i < frameBuffers.Length; i++)
        {
            frameBuffers[i]?.Dispose();
            frameBuffers[i] = null;
        }

        if (atlasSrv.IsValid)
        {
            bindless.Free(atlasSrv);
            atlasSrv = default;
        }

        atlasBuffer?.Dispose();
        atlasBuffer = null;

        if (linearClampSampler.IsValid)
        {
            bindless.Free(linearClampSampler);
            linearClampSampler = default;
        }

        hbPaintPso?.Dispose();
        hbPaintPso = null;
        hbDrawPso?.Dispose();
        hbDrawPso = null;
        rectPso?.Dispose();
        rectPso = null;

        if (host != null)
        {
            ThingNative.thing_host_destroy(host);
            host = null;
        }
    }

    private sealed class PerFrameBuffers : IDisposable
    {
        private readonly BindlessHeap bindless;
        private readonly ID3D12Resource instanceBuffer;
        private readonly ID3D12Resource clipBuffer;
        private readonly ID3D12Resource stopBuffer;

        public PerFrameBuffers(ID3D12Device device, BindlessHeap bindless, int slotIndex)
        {
            this.bindless = bindless;

            (instanceBuffer, InstanceSrv) = CreateStructuredUpload<ThingGpuInstance>(
                device, bindless, InitialInstanceCapacity, $"Fensalir.ThingInstances[{slotIndex}]");
            (clipBuffer, ClipSrv) = CreateStructuredUpload<ThingGpuClipRect>(
                device, bindless, InitialClipCapacity, $"Fensalir.ThingClips[{slotIndex}]");
            (stopBuffer, StopSrv) = CreateStructuredUpload<ThingGradientStop>(
                device, bindless, InitialStopCapacity, $"Fensalir.ThingStops[{slotIndex}]");
        }

        public BindlessSrv InstanceSrv { get; }
        public BindlessSrv ClipSrv { get; }
        public BindlessSrv StopSrv { get; }
        public uint ClipCount { get; private set; }
        public uint StopCount { get; private set; }

        public void Upload(ThingGpuFrameView* gpu)
        {
            CopyBuffer(instanceBuffer, gpu->instances_ptr, gpu->instances_len, InitialInstanceCapacity, Unsafe.SizeOf<ThingGpuInstance>(), "instances");
            CopyBuffer(clipBuffer, gpu->clips_ptr, gpu->clips_len, InitialClipCapacity, Unsafe.SizeOf<ThingGpuClipRect>(), "clips");
            ClipCount = gpu->clips_len;
            CopyBuffer(stopBuffer, gpu->stops_ptr, gpu->stops_len, InitialStopCapacity, Unsafe.SizeOf<ThingGradientStop>(), "stops");
            StopCount = gpu->stops_len;
        }

        private static void CopyBuffer(ID3D12Resource buffer, void* src, uint count, int capacity, int stride, string label)
        {
            if (src == null || count == 0u)
            {
                return;
            }

            if (count > capacity)
            {
                throw new InvalidOperationException($"Thing overlay {label} buffer overflow: {count} > {capacity}.");
            }

            var byteLen = (ulong)count * (ulong)stride;
            var mapped = (byte*)buffer.Map<byte>(0);
            try
            {
                Buffer.MemoryCopy(src, mapped, (ulong)capacity * (ulong)stride, byteLen);
            }
            finally
            {
                buffer.Unmap(0, null);
            }
        }

        private static (ID3D12Resource, BindlessSrv) CreateStructuredUpload<T>(
            ID3D12Device device,
            BindlessHeap bindless,
            int count,
            string name)
            where T : unmanaged
        {
            var stride = (uint)Unsafe.SizeOf<T>();
            var res = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer((ulong)count * stride),
                ResourceStates.GenericRead);
            res.Name = name;
            var srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = (uint)count,
                    StructureByteStride = stride,
                },
            });
            return (res, srv);
        }

        public void Dispose()
        {
            bindless.Free(InstanceSrv);
            bindless.Free(ClipSrv);
            bindless.Free(StopSrv);
            stopBuffer.Dispose();
            clipBuffer.Dispose();
            instanceBuffer.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThingRootConstants
    {
        public uint InstancesSrv;
        public uint ClipsSrv;
        public uint StopsSrv;
        public uint AtlasSrv;
        public uint ImageSrv;
        public uint SamplerIdx;
        public uint BatchStart;
        public uint HasClip;
        public uint ClipId;
        public float ViewportW;
        public float ViewportH;
        public float PhysicalW;
        public float PhysicalH;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }
}
