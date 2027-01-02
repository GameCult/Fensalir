using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts;
using Fensalir.Contracts.Input;
using Fensalir.D3D12.Platform;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.D3D12.Thing;

public readonly record struct ThingFrameMetadata(
    bool HasNextWake,
    long NextWakeMs,
    bool WantsPointer,
    bool WantsWheel,
    bool WantsPointerHandler,
    bool OverSurface,
    bool WantsKeyboard,
    CursorShape CursorShape,
    bool Dragging,
    bool DragOverSurface,
    bool IsConfirming);

/// <summary>
/// Owns a Thing 3.0 <see cref="ThingHostHandle"/>, its linear RGBA32I GPU atlas,
/// runtime-compiled composite UI shaders from <c>thing_ffi_ui_shader_source</c>,
/// bitmap glyph textures, and per-frame ByteAddressBuffer upload buffers.
/// Draws SOLID_RECT, GRADIENT_RECT, HBGPU_DRAW, HBGPU_PAINT, IMAGE, EMBED, and BITMAP_GLYPH
/// batches onto the backbuffer using premultiplied alpha blending (One / OneMinusSrcAlpha).
/// </summary>
public sealed unsafe class ThingOverlayPass : IDisposable
{
    public const uint DefaultAtlasTotalTexels = 262_144u; // 4 MiB linear RGBA32I
    public const uint DefaultAtlasPersistentTexels = 196_608u; // 75% persistent
    public const uint DefaultAtlasResetWatermarkTexels = 131_072u; // 50% watermark (<= persistent)
    public const int BytesPerTexel = 16; // RGBA32I
    public const int MaxPendingOutboundFrames = 1024;

    private static readonly string[] NagaDxcArgs = ["-Wno-parentheses-equality"];

    private const int InitialInstanceCapacity = 4096;
    private const int InitialClipCapacity = 512;
    private const int InitialStopCapacity = 4096;

    private readonly FensalirDevice fensalirDevice;
    private readonly BindlessHeap bindless;
    private readonly uint totalTexels;
    private uint width;
    private uint height;
    private readonly bool targetIsSrgb;
    private bool disposed;

    private ThingHostHandle* host;
    private ID3D12RootSignature? uiRootSignature;
    private ID3D12PipelineState? rectPso;
    private ID3D12PipelineState? hbDrawPso;
    private ID3D12PipelineState? hbPaintPso;
    private ID3D12PipelineState? imagePso;

    private D3D12TrackedResource? atlasTracked;
    private ID3D12Resource? atlasBuffer;
    private BindlessSrv atlasSrv = BindlessSrv.Invalid;
    private ulong currentAtlasEpoch;

    private ID3D12Resource? fallbackImageTex;
    private D3D12TrackedResource? fallbackImageTracked;
    private ID3D12Resource? fallbackImageUpload;
    private BindlessSrv fallbackImageSrv = BindlessSrv.Invalid;
    private bool fallbackImageDirty = true;

    private readonly int frameCount;
    private readonly PerFrameBuffers?[] frameBuffers;
    private readonly Dictionary<int, List<ID3D12Resource>> slotAtlasUploads = [];
    private readonly Dictionary<int, List<BitmapTextureEntry>> slotRetiredBitmaps = [];
    private readonly Dictionary<uint, BitmapTextureEntry> bitmapTextures = [];
    private readonly List<byte[]> lastOutboundPayloads = [];
    private readonly Queue<byte[]> pendingOutboundFrames = new();
    private ulong droppedOutboundFrameCount;

    private string? pendingClipboardText;
    private bool imeActive;
    private float imeCaretX;
    private float imeCaretY;
    private float imeCaretW;
    private float imeCaretH;

    public ThingOverlayPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint width,
        uint height,
        string clientName = "fensalir.host",
        string? fontPath = null,
        uint totalTexels = DefaultAtlasTotalTexels,
        int frameCount = FrameRing.DefaultFrameCount,
        bool targetIsSrgb = false)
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
        this.targetIsSrgb = targetIsSrgb;
        frameBuffers = new PerFrameBuffers?[frameCount];

        var abi = ThingNative.thing_ffi_abi_version();
        if (abi != ThingNative.THING_FFI_ABI_VERSION)
        {
            throw new InvalidOperationException(
                $"thing_ffi ABI mismatch: expected {ThingNative.THING_FFI_ABI_VERSION}, got {abi}.");
        }

        HarfBuzzVersion = ThingNative.GetHarfBuzzVersion();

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
                text_change_debounce_ms = 0u,
                stream_timeout_ms = 0u,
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

            atlasBuffer = fensalirDevice.Device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer((ulong)totalTexels * BytesPerTexel),
                ResourceStates.Common);
            atlasBuffer.Name = "Fensalir.ThingAtlas";
            atlasTracked = new D3D12TrackedResource(atlasBuffer, ResourceStates.Common, "Fensalir.ThingAtlas", ownsResource: false);
            atlasSrv = AllocateRawSrv(bindless, atlasBuffer, (ulong)totalTexels * BytesPerTexel);

            CreateFallbackWhiteTexture();

            for (var i = 0; i < frameBuffers.Length; i++)
            {
                frameBuffers[i] = new PerFrameBuffers(fensalirDevice.Device, bindless, i);
            }

            uiRootSignature = CreateUiRootSignature(fensalirDevice.Device);

            var uiHlsl = ThingNative.GetUiShaderSourceUtf8(ThingNative.THING_UI_SHADER_ALL, ThingNative.THING_SHADER_LANG_HLSL);
            var compiler = new DxcShaderCompiler();
            var vsRect = compiler.CompileSource(uiHlsl, "thing_ui.hlsl", "vs_rect", DxcShaderCompiler.DefaultVertexProfile, extraArgs: NagaDxcArgs);
            var fsRect = compiler.CompileSource(uiHlsl, "thing_ui.hlsl", "fs_rect", DxcShaderCompiler.DefaultPixelProfile, extraArgs: NagaDxcArgs);
            var vsHb = compiler.CompileSource(uiHlsl, "thing_ui.hlsl", "vs_hbgpu", DxcShaderCompiler.DefaultVertexProfile, extraArgs: NagaDxcArgs);
            var fsHbDraw = compiler.CompileSource(uiHlsl, "thing_ui.hlsl", "fs_hbgpu_draw", DxcShaderCompiler.DefaultPixelProfile, extraArgs: NagaDxcArgs);
            var fsHbPaint = compiler.CompileSource(uiHlsl, "thing_ui.hlsl", "fs_hbgpu_paint", DxcShaderCompiler.DefaultPixelProfile, extraArgs: NagaDxcArgs);
            var vsImage = compiler.CompileSource(uiHlsl, "thing_ui.hlsl", "vs_image", DxcShaderCompiler.DefaultVertexProfile, extraArgs: NagaDxcArgs);
            var fsImage = compiler.CompileSource(uiHlsl, "thing_ui.hlsl", "fs_image", DxcShaderCompiler.DefaultPixelProfile, extraArgs: NagaDxcArgs);

            rectPso = CreateOverlayPso(fensalirDevice.Device, uiRootSignature, vsRect, fsRect, "Fensalir.ThingRectPso");
            hbDrawPso = CreateOverlayPso(fensalirDevice.Device, uiRootSignature, vsHb, fsHbDraw, "Fensalir.ThingHbDrawPso");
            hbPaintPso = CreateOverlayPso(fensalirDevice.Device, uiRootSignature, vsHb, fsHbPaint, "Fensalir.ThingHbPaintPso");
            imagePso = CreateOverlayPso(fensalirDevice.Device, uiRootSignature, vsImage, fsImage, "Fensalir.ThingImagePso");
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

    public void Resize(int width, int height)
    {
        EnsureAlive();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        this.width = (uint)width;
        this.height = (uint)height;
    }
    public ulong CurrentAtlasEpoch => currentAtlasEpoch;
    public uint? PrimaryFontId { get; private set; }
    public uint LastBatchCount { get; private set; }
    public uint LastInstanceCount { get; private set; }
    public uint LastAtlasChunkCount { get; private set; }
    public uint SkippedEmbedCount { get; private set; }
    public uint SkippedImageCount { get; private set; }
    public List<string> LastDiagnostics { get; } = [];
    public IReadOnlyList<byte[]> LastOutboundPayloads => lastOutboundPayloads;
    public ulong DroppedOutboundFrameCount => droppedOutboundFrameCount;
    public ThingFrameMetadata LastFrameView { get; private set; }
    public bool HasNextWake => LastFrameView.HasNextWake;
    public long NextWakeMs => LastFrameView.NextWakeMs;
    public bool WantsKeyboard => LastFrameView.WantsKeyboard;
    public CursorShape CursorShape => LastFrameView.CursorShape;
    public bool Dragging => LastFrameView.Dragging;
    public bool DragOverSurface => LastFrameView.DragOverSurface;
    public bool IsConfirming => LastFrameView.IsConfirming;

    public Func<string, BindlessSrv>? ImageSrvResolver { get; set; }
    public Action<ID3D12GraphicsCommandList, ThingEmbedSlot>? EmbedCallback { get; set; }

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

    public void RegisterSchema(string schema, ReadOnlySpan<ThingStateMemberSpec> members)
    {
        EnsureAlive();
        ArgumentException.ThrowIfNullOrEmpty(schema);

        var schemaBytes = Encoding.UTF8.GetBytes(schema);
        var handles = new List<GCHandle>(members.Length * 4);
        var nativeMembers = new ThingStateMember[members.Length];
        try
        {
            for (var i = 0; i < members.Length; i++)
            {
                ref readonly var spec = ref members[i];
                PinUtf8(spec.Name, handles, out var namePtr, out var nameLen);
                PinUtf8(spec.TypeName, handles, out var typeNamePtr, out var typeNameLen);
                PinUtf8(spec.TargetSchema, handles, out var targetSchemaPtr, out var targetSchemaLen);
                PinUtf8(spec.IndexAlias, handles, out var indexAliasPtr, out var indexAliasLen);

                nativeMembers[i] = new ThingStateMember
                {
                    name_ptr = namePtr,
                    type_name_ptr = typeNamePtr,
                    target_schema_ptr = targetSchemaPtr,
                    index_alias_ptr = indexAliasPtr,
                    name_len = nameLen,
                    type_name_len = typeNameLen,
                    target_schema_len = targetSchemaLen,
                    index_alias_len = indexAliasLen,
                    slot = spec.Slot,
                    is_reference = spec.IsReference ? 1u : 0u,
                    is_many = spec.IsMany ? 1u : 0u,
                    is_name = spec.IsName ? 1u : 0u,
                };
            }

            fixed (byte* schemaPtr = schemaBytes)
            fixed (ThingStateMember* membersPtr = nativeMembers)
            {
                var rc = ThingNative.thing_host_register_schema(
                    host,
                    schemaPtr,
                    (uint)schemaBytes.Length,
                    nativeMembers.Length > 0 ? membersPtr : null,
                    (uint)nativeMembers.Length);
                ThrowOnError(rc, "thing_host_register_schema");
            }
        }
        finally
        {
            foreach (var h in handles)
            {
                if (h.IsAllocated) h.Free();
            }
        }
    }

    public void AdmitContract(
        string providerId,
        string schema,
        string key,
        byte[] messagePackPayload,
        string storedAt = "2026-12-30T00:00:00Z")
    {
        EnsureAlive();
        var providerBytes = Encoding.UTF8.GetBytes(providerId);
        var schemaBytes = Encoding.UTF8.GetBytes(schema);
        var keyBytes = Encoding.UTF8.GetBytes(key);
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
        }
    }

    public void AdmitState(string providerId, string schema, string key, byte[] messagePackPayload)
    {
        EnsureAlive();
        var providerBytes = Encoding.UTF8.GetBytes(providerId);
        var schemaBytes = Encoding.UTF8.GetBytes(schema);
        var keyBytes = Encoding.UTF8.GetBytes(key);

        fixed (byte* p = providerBytes)
        fixed (byte* s = schemaBytes)
        fixed (byte* k = keyBytes)
        fixed (byte* payload = messagePackPayload)
        {
            var rc = ThingNative.thing_host_admit_state(
                host,
                p, (uint)providerBytes.Length,
                s, (uint)schemaBytes.Length,
                k, (uint)keyBytes.Length,
                payload, (uint)messagePackPayload.Length);
            ThrowOnError(rc, "thing_host_admit_state");
        }
    }

    public void DeleteRecord(string providerId, string schema, string key)
    {
        EnsureAlive();
        var providerBytes = Encoding.UTF8.GetBytes(providerId);
        var schemaBytes = Encoding.UTF8.GetBytes(schema);
        var keyBytes = Encoding.UTF8.GetBytes(key);

        fixed (byte* p = providerBytes)
        fixed (byte* s = schemaBytes)
        fixed (byte* k = keyBytes)
        {
            var rc = ThingNative.thing_host_delete_record(
                host,
                p, (uint)providerBytes.Length,
                s, (uint)schemaBytes.Length,
                k, (uint)keyBytes.Length);
            ThrowOnError(rc, "thing_host_delete_record");
        }
    }

    public void ClearSurface(bool purgeDrafts = false)
    {
        EnsureAlive();
        var rc = ThingNative.thing_host_clear_surface(host, purgeDrafts ? 1u : 0u);
        ThrowOnError(rc, "thing_host_clear_surface");
    }

    public void ClearFocus()
    {
        EnsureAlive();
        var rc = ThingNative.thing_host_clear_focus(host);
        ThrowOnError(rc, "thing_host_clear_focus");
    }

    public byte[][] DrainOutboundFrames()
    {
        if (pendingOutboundFrames.Count == 0)
        {
            return [];
        }

        var result = new byte[pendingOutboundFrames.Count][];
        var index = 0;
        while (pendingOutboundFrames.Count > 0)
        {
            result[index++] = pendingOutboundFrames.Dequeue();
        }

        return result;
    }

    public void AdmitAndShowSurface(
        string providerId,
        string surfaceKey,
        byte[] messagePackPayload,
        string storedAt = "2026-12-30T00:00:00Z")
    {
        AdmitContract(providerId, ThingSurfaceBuilder.SurfaceSchema, surfaceKey, messagePackPayload, storedAt);

        var providerBytes = Encoding.UTF8.GetBytes(providerId);
        var keyBytes = Encoding.UTF8.GetBytes(surfaceKey);
        fixed (byte* p = providerBytes)
        fixed (byte* k = keyBytes)
        {
            var rc = ThingNative.thing_host_show_surface(
                host,
                p, (uint)providerBytes.Length,
                k, (uint)keyBytes.Length);
            ThrowOnError(rc, "thing_host_show_surface");
        }
    }

    public ThingHostHintsSnapshot PushInputState(
        InputState input,
        float scale = 1.0f,
        Func<string?>? readClipboard = null)
    {
        EnsureAlive();
        ArgumentNullException.ThrowIfNull(input);
        var safeScale = scale > 0.0f && float.IsFinite(scale) ? scale : 1.0f;

        foreach (var ev in input.PendingEvents)
        {
            var mods = MapModifiers(ev.Modifiers);
            var buttons = MapMouseButtonMask(ev.ButtonMask);
            var lx = ev.Position.X / safeScale;
            var ly = ev.Position.Y / safeScale;

            switch (ev.Kind)
            {
                case InputEventKind.Focus:
                {
                    var ti = new ThingInput
                    {
                        kind = ThingNative.THING_INPUT_FOCUS,
                        modifiers = mods,
                        focused = ev.Focused ? 1u : 0u,
                    };
                    PushInput(&ti);
                    break;
                }
                case InputEventKind.CursorLeft:
                {
                    var ti = new ThingInput
                    {
                        kind = ThingNative.THING_INPUT_CURSOR_LEFT,
                        x = lx,
                        y = ly,
                        modifiers = mods,
                        buttons = buttons,
                    };
                    PushInput(&ti);
                    break;
                }
                case InputEventKind.PointerMove:
                {
                    var ti = new ThingInput
                    {
                        kind = ThingNative.THING_INPUT_POINTER_MOVE,
                        x = lx,
                        y = ly,
                        modifiers = mods,
                        buttons = buttons,
                    };
                    PushInput(&ti);
                    break;
                }
                case InputEventKind.PointerDown:
                {
                    if (TryMapMouseButton(ev.MouseButton, out var thingBtn))
                    {
                        var ti = new ThingInput
                        {
                            kind = ThingNative.THING_INPUT_POINTER_DOWN,
                            x = lx,
                            y = ly,
                            modifiers = mods,
                            button = thingBtn,
                            buttons = buttons,
                        };
                        PushInput(&ti);
                    }

                    break;
                }
                case InputEventKind.PointerUp:
                {
                    if (TryMapMouseButton(ev.MouseButton, out var thingBtn))
                    {
                        var ti = new ThingInput
                        {
                            kind = ThingNative.THING_INPUT_POINTER_UP,
                            x = lx,
                            y = ly,
                            modifiers = mods,
                            button = thingBtn,
                            buttons = buttons,
                        };
                        PushInput(&ti);
                    }

                    break;
                }
                case InputEventKind.Wheel:
                {
                    var (dx, dy) = MapWheelDelta(ev.WheelDelta);
                    var ti = new ThingInput
                    {
                        kind = ThingNative.THING_INPUT_WHEEL,
                        x = lx,
                        y = ly,
                        dx = dx,
                        dy = dy,
                        modifiers = mods,
                        wheel_unit = ev.WheelIsLines ? ThingNative.THING_WHEEL_LINES : ThingNative.THING_WHEEL_UNITS,
                        buttons = buttons,
                    };
                    PushInput(&ti);
                    break;
                }
                case InputEventKind.KeyDown:
                {
                    if (TryMapKeyCode(ev.KeyCode, out var keyKind, out var keyCode))
                    {
                        var ti = new ThingInput
                        {
                            kind = ThingNative.THING_INPUT_KEY,
                            modifiers = mods,
                            key_kind = keyKind,
                            key_code = keyCode,
                            repeat = ev.Repeat ? 1u : 0u,
                        };
                        PushInput(&ti);
                    }

                    if ((ev.Modifiers & KeyModifiers.Ctrl) != 0
                        && (ev.Modifiers & (KeyModifiers.Alt | KeyModifiers.Meta)) == 0
                        && ev.KeyCode == KeyCode.V
                        && readClipboard is not null)
                    {
                        var clip = readClipboard();
                        if (!string.IsNullOrEmpty(clip))
                        {
                            PushUtf8TextInput(ThingNative.THING_INPUT_TEXT, clip, mods);
                        }
                    }

                    break;
                }
                case InputEventKind.KeyUp:
                    break;
                case InputEventKind.Text:
                {
                    if (!string.IsNullOrEmpty(ev.Text))
                    {
                        PushUtf8TextInput(ThingNative.THING_INPUT_TEXT, ev.Text, mods);
                    }

                    break;
                }
                case InputEventKind.Compose:
                {
                    var text = ev.Text ?? string.Empty;
                    var (hasCursor, cursorStart, cursorEnd) = MapImeComposeCursor(text, ev.CursorStart, ev.CursorEnd);
                    PushUtf8TextInput(
                        ThingNative.THING_INPUT_COMPOSE,
                        text,
                        mods,
                        hasCursor,
                        cursorStart,
                        cursorEnd);
                    break;
                }
            }
        }

        return GetHostHintsAt(input.MousePosition.X / safeScale, input.MousePosition.Y / safeScale);
    }

    public void SyncHostOutputs(Win32Window window, float scale = 1.0f)
    {
        ArgumentNullException.ThrowIfNull(window);
        SyncHostOutputs(
            window.SetCursorShape,
            text => window.SetClipboardText(text),
            window.SetImeCaretRect,
            scale);
    }

    public void SyncHostOutputs(
        Action<CursorShape>? setCursor,
        Action<string>? setClipboard,
        Action<float, float, float, float>? setImeCaret,
        float scale = 1.0f)
    {
        var safeScale = scale > 0.0f && float.IsFinite(scale) ? scale : 1.0f;
        setCursor?.Invoke(CursorShape);

        if (pendingClipboardText is not null)
        {
            var clip = pendingClipboardText;
            pendingClipboardText = null;
            setClipboard?.Invoke(clip);
        }

        if (imeActive)
        {
            setImeCaret?.Invoke(
                imeCaretX * safeScale,
                imeCaretY * safeScale,
                imeCaretW * safeScale,
                imeCaretH * safeScale);
        }
    }

    public void SetNodeTransforms(string surfaceKey, ReadOnlySpan<ThingNodeTransformSpec> transforms)
    {
        EnsureAlive();
        ArgumentException.ThrowIfNullOrEmpty(surfaceKey);

        var surfaceBytes = Encoding.UTF8.GetBytes(surfaceKey);
        var handles = new GCHandle[transforms.Length];
        var nativeTransforms = new ThingNodeTransform[transforms.Length];
        try
        {
            for (var i = 0; i < transforms.Length; i++)
            {
                ref readonly var spec = ref transforms[i];
                var idBytes = Encoding.UTF8.GetBytes(spec.NodeId);
                handles[i] = GCHandle.Alloc(idBytes, GCHandleType.Pinned);

                uint flags = 0u;
                float tx = 0f, ty = 0f;
                if (spec.Translate is { } tr)
                {
                    flags |= ThingNative.THING_TRANSFORM_HAS_TRANSLATE;
                    tx = tr.X;
                    ty = tr.Y;
                }

                double zOrder = 0.0;
                if (spec.ZOrder is { } z)
                {
                    flags |= ThingNative.THING_TRANSFORM_HAS_Z_ORDER;
                    zOrder = z;
                }

                byte visible = 1;
                if (spec.Visible is { } vis)
                {
                    flags |= ThingNative.THING_TRANSFORM_HAS_VISIBLE;
                    visible = vis ? (byte)1 : (byte)0;
                }

                float rot = 0f;
                if (spec.RotationRad is { } r)
                {
                    flags |= ThingNative.THING_TRANSFORM_HAS_ROTATION;
                    rot = r;
                }

                float sx = 1f, sy = 1f;
                if (spec.Scale is { } sc)
                {
                    flags |= ThingNative.THING_TRANSFORM_HAS_SCALE;
                    sx = sc.X;
                    sy = sc.Y;
                }

                nativeTransforms[i] = new ThingNodeTransform
                {
                    node_id_ptr = (byte*)handles[i].AddrOfPinnedObject(),
                    node_id_len = (uint)idBytes.Length,
                    flags = flags,
                    tx = tx,
                    ty = ty,
                    z_order = zOrder,
                    visible = visible,
                    rotation_rad = rot,
                    scale_x = sx,
                    scale_y = sy,
                };
            }

            fixed (byte* surfPtr = surfaceBytes)
            fixed (ThingNodeTransform* xformPtr = nativeTransforms)
            {
                var rc = ThingNative.thing_host_set_node_transforms(
                    host,
                    surfPtr,
                    (uint)surfaceBytes.Length,
                    nativeTransforms.Length > 0 ? xformPtr : null,
                    (uint)nativeTransforms.Length);
                ThrowOnError(rc, "thing_host_set_node_transforms");
            }
        }
        finally
        {
            foreach (var h in handles)
            {
                if (h.IsAllocated) h.Free();
            }
        }
    }

    public void ClearNodeTransforms(string? surfaceKey, ReadOnlySpan<string> nodeIds)
    {
        EnsureAlive();
        var allSurfaces = surfaceKey is null ? 1u : 0u;
        var surfaceBytes = surfaceKey is not null ? Encoding.UTF8.GetBytes(surfaceKey) : [];
        var handles = new GCHandle[nodeIds.Length];
        var slices = new ThingStrSlice[nodeIds.Length];
        try
        {
            for (var i = 0; i < nodeIds.Length; i++)
            {
                var bytes = Encoding.UTF8.GetBytes(nodeIds[i]);
                handles[i] = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                slices[i] = new ThingStrSlice
                {
                    ptr = (byte*)handles[i].AddrOfPinnedObject(),
                    len = (uint)bytes.Length,
                };
            }

            fixed (byte* surfPtr = surfaceBytes)
            fixed (ThingStrSlice* slicePtr = slices)
            {
                var rc = ThingNative.thing_host_clear_node_transforms(
                    host,
                    surfaceBytes.Length > 0 ? surfPtr : null,
                    (uint)surfaceBytes.Length,
                    allSurfaces,
                    slices.Length > 0 ? slicePtr : null,
                    (uint)slices.Length);
                ThrowOnError(rc, "thing_host_clear_node_transforms");
            }
        }
        finally
        {
            foreach (var h in handles)
            {
                if (h.IsAllocated) h.Free();
            }
        }
    }

    public ThingHostHintsSnapshot GetHostHintsAt(float x, float y)
    {
        EnsureAlive();
        ThingHostHints hints = default;
        var rc = ThingNative.thing_host_host_hints_at(host, x, y, &hints);
        ThrowOnError(rc, "thing_host_host_hints_at");
        return ThingNative.ToSnapshot(in hints);
    }

    public bool WantsWheelDelta(float x, float y, float dx, float dy)
    {
        EnsureAlive();
        byte wants = 0;
        var rc = ThingNative.thing_host_wants_wheel_delta(host, x, y, dx, dy, &wants);
        ThrowOnError(rc, "thing_host_wants_wheel_delta");
        return wants != 0;
    }

    public bool WouldStartPointerPress(float x, float y, MouseButton button, bool fresh = true)
    {
        EnsureAlive();
        if (!TryMapMouseButton(button, out var thingButton))
        {
            return false;
        }

        uint would = 0;
        var rc = ThingNative.thing_host_would_start_pointer_press(host, x, y, thingButton, fresh ? 1u : 0u, &would);
        ThrowOnError(rc, "thing_host_would_start_pointer_press");
        return would != 0u;
    }

    public bool TryGetActiveDrag(out ThingActiveDragSnapshot drag)
    {
        EnsureAlive();
        return ThingNative.TryGetActiveDrag(host, out drag);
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
        var safeScale = scale > 0.0f && float.IsFinite(scale) ? scale : 1.0f;

        RetireSlotDisposables(frameSlotIndex);

        if (!slotAtlasUploads.TryGetValue(frameSlotIndex, out var slotUploads))
        {
            slotUploads = [];
            slotAtlasUploads[frameSlotIndex] = slotUploads;
        }

        if (!slotRetiredBitmaps.TryGetValue(frameSlotIndex, out var retiredBitmaps))
        {
            retiredBitmaps = [];
            slotRetiredBitmaps[frameSlotIndex] = retiredBitmaps;
        }

        ThingFrameView* fv = null;
        var rc = ThingNative.thing_host_step(host, nowMs, width / safeScale, height / safeScale, safeScale, &fv);
        ThrowOnError(rc, "thing_host_step");

        CaptureFrameViewMetadata(fv);

        ThingGpuFrameView* gpu = null;
        ThingCompileError cerr = default;
        rc = ThingNative.thing_host_compile_gpu(host, frameId, completedFrameId, &gpu, &cerr);
        if (rc != ThingNative.THING_OK || gpu == null)
        {
            throw new InvalidOperationException(
                $"thing_host_compile_gpu failed (rc={rc}, kind={cerr.kind}, frameId={frameId}, completed={completedFrameId}): {ThingNative.GetLastError(host)}");
        }

        EnsureFallbackWhiteUploaded(commandList);
        ApplyAtlasDelta(commandList, slotUploads, retiredBitmaps, in gpu->atlas_delta);
        UploadBitmapGlyphs(commandList, slotUploads, gpu);

        var fb = frameBuffers[frameSlotIndex]!;
        fb.Upload(gpu);

        LastBatchCount = gpu->batches_len;
        LastInstanceCount = gpu->instances_len;
        LastAtlasChunkCount = gpu->atlas_delta.chunks_len;

        if (gpu->batches_len == 0u || gpu->instances_len == 0u || gpu->batches_ptr == null || gpu->instances_ptr == null)
        {
            return;
        }

        var globals = new ThingGpuGlobals
        {
            dpr = safeScale,
            is_srgb = targetIsSrgb ? 1u : 0u,
        };
        globals.logical_viewport[0] = width / safeScale;
        globals.logical_viewport[1] = height / safeScale;
        globals.phys_viewport[0] = width;
        globals.phys_viewport[1] = height;

        BindUiPipelineCommon(commandList, dstRtv, fb, in globals);

        for (uint i = 0; i < gpu->batches_len; i++)
        {
            var batch = gpu->batches_ptr[i];
            if (batch.count == 0u || !IsBatchRangeInBounds(batch.start, batch.count, gpu->instances_len))
            {
                continue;
            }

            RectI currentScissor;
            if (batch.has_scissor != 0u)
            {
                if (!TryComputeScissorRect(batch.scissor, safeScale, width, height, out currentScissor))
                {
                    continue;
                }
            }
            else
            {
                currentScissor = new RectI(0, 0, (int)Math.Min(width, (uint)int.MaxValue), (int)Math.Min(height, (uint)int.MaxValue));
            }

            commandList.RSSetScissorRect(currentScissor);

            switch (batch.kind)
            {
                case ThingNative.THING_BATCH_SOLID_RECT:
                case ThingNative.THING_BATCH_GRADIENT_RECT:
                    commandList.SetPipelineState(rectPso!);
                    commandList.SetGraphicsRootDescriptorTable(2, bindless.GetResourceGpuHandle(fallbackImageSrv.Index));
                    SetNagaFirstInstance(commandList, batch.start);
                    commandList.DrawInstanced(4, batch.count, 0, 0);
                    break;

                case ThingNative.THING_BATCH_HBGPU_DRAW:
                    commandList.SetPipelineState(hbDrawPso!);
                    commandList.SetGraphicsRootDescriptorTable(2, bindless.GetResourceGpuHandle(fallbackImageSrv.Index));
                    SetNagaFirstInstance(commandList, batch.start);
                    commandList.DrawInstanced(4, batch.count, 0, 0);
                    break;

                case ThingNative.THING_BATCH_HBGPU_PAINT:
                    commandList.SetPipelineState(hbPaintPso!);
                    commandList.SetGraphicsRootDescriptorTable(2, bindless.GetResourceGpuHandle(fallbackImageSrv.Index));
                    SetNagaFirstInstance(commandList, batch.start);
                    commandList.DrawInstanced(4, batch.count, 0, 0);
                    break;

                case ThingNative.THING_BATCH_IMAGE:
                    DrawImageBatch(commandList, gpu, in batch);
                    break;

                case ThingNative.THING_BATCH_BITMAP_GLYPH:
                    DrawBitmapGlyphBatch(commandList, gpu, in batch);
                    break;

                case ThingNative.THING_BATCH_EMBED:
                    DispatchEmbedBatch(commandList, dstRtv, fb, in globals, currentScissor, gpu, in batch);
                    break;
            }
        }
    }

    private void DrawImageBatch(ID3D12GraphicsCommandList commandList, ThingGpuFrameView* gpu, in ThingGpuBatch batch)
    {
        if (ImageSrvResolver is null || gpu->images_ptr == null || gpu->instances_ptr == null ||
            !IsBatchRangeInBounds(batch.start, batch.count, gpu->instances_len))
        {
            SkippedImageCount += batch.count;
            return;
        }

        commandList.SetPipelineState(imagePso!);
        for (uint j = 0; j < batch.count; j++)
        {
            var instIdx64 = (ulong)batch.start + j;
            var instIdx = (uint)instIdx64;
            var inst = gpu->instances_ptr[instIdx64];
            if (inst.data_offset >= gpu->images_len)
            {
                SkippedImageCount++;
                continue;
            }

            var img = gpu->images_ptr[inst.data_offset];
            var uri = ReadGpuString(gpu, img.uri);
            var srv = ImageSrvResolver(uri);
            if (!IsValidBindlessSrv(srv))
            {
                SkippedImageCount++;
                continue;
            }

            commandList.SetGraphicsRootDescriptorTable(2, bindless.GetResourceGpuHandle(srv.Index));
            SetNagaFirstInstance(commandList, instIdx);
            commandList.DrawInstanced(4, 1, 0, 0);
        }
    }

    private void DrawBitmapGlyphBatch(ID3D12GraphicsCommandList commandList, ThingGpuFrameView* gpu, in ThingGpuBatch batch)
    {
        if (gpu->instances_ptr == null || !IsBatchRangeInBounds(batch.start, batch.count, gpu->instances_len))
        {
            return;
        }

        commandList.SetPipelineState(imagePso!);
        for (uint j = 0; j < batch.count; j++)
        {
            var instIdx64 = (ulong)batch.start + j;
            var instIdx = (uint)instIdx64;
            var inst = gpu->instances_ptr[instIdx64];
            if (!bitmapTextures.TryGetValue(inst.data_offset, out var entry) || !IsValidBindlessSrv(entry.Srv))
            {
                continue;
            }

            commandList.SetGraphicsRootDescriptorTable(2, bindless.GetResourceGpuHandle(entry.Srv.Index));
            SetNagaFirstInstance(commandList, instIdx);
            commandList.DrawInstanced(4, 1, 0, 0);
        }
    }

    private void DispatchEmbedBatch(
        ID3D12GraphicsCommandList commandList,
        CpuDescriptorHandle dstRtv,
        PerFrameBuffers fb,
        in ThingGpuGlobals globals,
        RectI currentScissor,
        ThingGpuFrameView* gpu,
        in ThingGpuBatch batch)
    {
        if (EmbedCallback is null || gpu->embeds_ptr == null || gpu->instances_ptr == null ||
            !IsBatchRangeInBounds(batch.start, batch.count, gpu->instances_len))
        {
            SkippedEmbedCount += batch.count;
            return;
        }

        for (uint j = 0; j < batch.count; j++)
        {
            var instIdx64 = (ulong)batch.start + j;
            var inst = gpu->instances_ptr[instIdx64];
            if (inst.data_offset >= gpu->embeds_len)
            {
                SkippedEmbedCount++;
                continue;
            }

            var embed = gpu->embeds_ptr[inst.data_offset];
            var slotKind = ReadGpuString(gpu, embed.slot_kind);
            var slotId = ReadGpuString(gpu, embed.slot_id);

            var localW = MathF.Max(0.0f, inst.bounds[2] - inst.bounds[0]);
            var localH = MathF.Max(0.0f, inst.bounds[3] - inst.bounds[1]);
            var x = inst.transform.a * inst.bounds[0] + inst.transform.c * inst.bounds[1] + inst.transform.tx;
            var y = inst.transform.b * inst.bounds[0] + inst.transform.d * inst.bounds[1] + inst.transform.ty;
            var sx = MathF.Sqrt(inst.transform.a * inst.transform.a + inst.transform.b * inst.transform.b);
            var sy = MathF.Sqrt(inst.transform.c * inst.transform.c + inst.transform.d * inst.transform.d);

            EmbedCallback(
                commandList,
                new ThingEmbedSlot(slotKind, slotId, x, y, localW * sx, localH * sy, inst.opacity, inst.clip_id));

            // Re-assert Thing UI pipeline state and scissor after each embed callback in case it mutated pipeline/scissor state.
            BindUiPipelineCommon(commandList, dstRtv, fb, in globals);
            commandList.RSSetScissorRect(currentScissor);
        }
    }

    private void BindUiPipelineCommon(
        ID3D12GraphicsCommandList commandList,
        CpuDescriptorHandle dstRtv,
        PerFrameBuffers fb,
        in ThingGpuGlobals globals)
    {
        commandList.OMSetRenderTargets(dstRtv);
        commandList.RSSetViewport(new Viewport(0, 0, width, height, 0f, 1f));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(uiRootSignature!);

        fixed (ThingGpuGlobals* gp = &globals)
        {
            commandList.SetGraphicsRoot32BitConstants(0, 8, gp, 0);
        }

        commandList.SetGraphicsRootDescriptorTable(2, bindless.GetResourceGpuHandle(fallbackImageSrv.Index));
        commandList.SetGraphicsRootDescriptorTable(3, bindless.GetResourceGpuHandle(fb.ClipSrv.Index));
        commandList.SetGraphicsRootDescriptorTable(4, bindless.GetResourceGpuHandle(fb.InstanceSrv.Index));
        commandList.SetGraphicsRootDescriptorTable(5, bindless.GetResourceGpuHandle(fb.StopSrv.Index));
        commandList.SetGraphicsRootDescriptorTable(6, bindless.GetResourceGpuHandle(atlasSrv.Index));
    }

    private static void SetNagaFirstInstance(ID3D12GraphicsCommandList commandList, uint firstInstance)
    {
        Span<uint> naga = [0u, firstInstance, 0u, 0u];
        fixed (uint* ptr = naga)
        {
            commandList.SetGraphicsRoot32BitConstants(1, 4, ptr, 0);
        }
    }

    internal static bool IsSpanInBounds(ThingSpan span, ulong bytesLen) =>
        (ulong)span.off + span.len <= bytesLen && span.len <= (ulong)int.MaxValue;

    internal static bool IsBatchRangeInBounds(uint start, uint count, uint instancesLen) =>
        (ulong)start + count <= instancesLen;

    internal static bool IsValidBindlessSrv(BindlessSrv srv) =>
        srv.IsValid && srv.Index < BindlessHeap.MaxResourceDescriptors;

    internal static bool TryComputeScissorRect(
        ThingRect scissor,
        float scale,
        uint targetWidth,
        uint targetHeight,
        out RectI rect)
    {
        if (!float.IsFinite(scissor.x) || !float.IsFinite(scissor.y) ||
            float.IsNaN(scissor.w) || float.IsNaN(scissor.h) ||
            scissor.w <= 0f || scissor.h <= 0f || targetWidth == 0u || targetHeight == 0u)
        {
            rect = default;
            return false;
        }

        var safeScale = scale > 0f && float.IsFinite(scale) ? (double)scale : 1.0;
        var maxW = (double)Math.Min(targetWidth, (uint)int.MaxValue);
        var maxH = (double)Math.Min(targetHeight, (uint)int.MaxValue);

        var rawLeft = (double)scissor.x * safeScale;
        var rawTop = (double)scissor.y * safeScale;
        var rawRight = float.IsPositiveInfinity(scissor.w) ? maxW : ((double)scissor.x + scissor.w) * safeScale;
        var rawBottom = float.IsPositiveInfinity(scissor.h) ? maxH : ((double)scissor.y + scissor.h) * safeScale;
        if (double.IsNaN(rawRight) || double.IsNaN(rawBottom))
        {
            rect = default;
            return false;
        }

        var leftD = Math.Clamp(Math.Floor(rawLeft), 0.0, maxW);
        var topD = Math.Clamp(Math.Floor(rawTop), 0.0, maxH);
        var rightD = Math.Clamp(Math.Ceiling(rawRight), leftD, maxW);
        var bottomD = Math.Clamp(Math.Ceiling(rawBottom), topD, maxH);

        var maxWInt = (int)Math.Min(targetWidth, (uint)int.MaxValue);
        var maxHInt = (int)Math.Min(targetHeight, (uint)int.MaxValue);
        var left = Math.Clamp((int)leftD, 0, maxWInt);
        var top = Math.Clamp((int)topD, 0, maxHInt);
        var right = Math.Clamp((int)rightD, left, maxWInt);
        var bottom = Math.Clamp((int)bottomD, top, maxHInt);
        if (right <= left || bottom <= top)
        {
            rect = default;
            return false;
        }

        rect = new RectI(left, top, right - left, bottom - top);
        return true;
    }

    internal static bool ValidateAtlasChunk(
        in ThingAtlasChunk chunk,
        uint stagingBytesLen,
        bool hasStagingPtr,
        uint totalTexels)
    {
        if (chunk.texel_len == 0u || chunk.byte_len == 0u || !hasStagingPtr)
        {
            return false;
        }

        var expectedByteLen = (ulong)chunk.texel_len * (ulong)BytesPerTexel;
        if ((ulong)chunk.byte_len != expectedByteLen)
        {
            return false;
        }

        if ((ulong)chunk.byte_offset + (ulong)chunk.byte_len > (ulong)stagingBytesLen)
        {
            return false;
        }

        var dstOffsetBytes = (ulong)chunk.dst_texel_offset * (ulong)BytesPerTexel;
        var atlasTotalBytes = (ulong)totalTexels * (ulong)BytesPerTexel;
        return dstOffsetBytes + (ulong)chunk.byte_len <= atlasTotalBytes;
    }

    internal static bool ValidateBitmapGlyphUpload(
        in ThingBitmapGlyphUpload upload,
        uint stagingBytesLen,
        bool hasStagingPtr,
        out ulong srcRowBytes,
        out ulong alignedRowPitch,
        out ulong totalUploadBytes)
    {
        srcRowBytes = 0UL;
        alignedRowPitch = 0UL;
        totalUploadBytes = 0UL;

        if (!hasStagingPtr || upload.width == 0u || upload.height == 0u || upload.width > 16384u || upload.height > 16384u)
        {
            return false;
        }

        srcRowBytes = (ulong)upload.width * 4UL;
        var requiredBytes = srcRowBytes * (ulong)upload.height;
        if ((ulong)upload.byte_len < requiredBytes || (ulong)upload.byte_offset + (ulong)upload.byte_len > (ulong)stagingBytesLen)
        {
            srcRowBytes = 0UL;
            return false;
        }

        alignedRowPitch = (srcRowBytes + 255UL) & ~255UL;
        totalUploadBytes = alignedRowPitch * (ulong)upload.height;
        return true;
    }

    internal static void EnqueueBoundedOutbound(
        Queue<byte[]> pendingOutbound,
        byte[] payload,
        ref ulong droppedCount,
        int maxCount = MaxPendingOutboundFrames)
    {
        while (pendingOutbound.Count >= maxCount)
        {
            pendingOutbound.Dequeue();
            droppedCount++;
        }

        pendingOutbound.Enqueue(payload);
    }

    internal static void ReadFrameViewMetadata(
        ThingFrameView* fv,
        List<string> diagnostics,
        List<byte[]> lastOutbound,
        Queue<byte[]> pendingOutbound,
        ref ulong droppedOutboundCount,
        out ThingFrameMetadata metadata,
        ref string? pendingClipboardText,
        out bool imeActive,
        out float imeCaretX,
        out float imeCaretY,
        out float imeCaretW,
        out float imeCaretH)
    {
        diagnostics.Clear();
        lastOutbound.Clear();
        if (fv == null)
        {
            metadata = default;
            imeActive = false;
            imeCaretX = 0f;
            imeCaretY = 0f;
            imeCaretW = 0f;
            imeCaretH = 0f;
            return;
        }

        if (fv->outbound_len > 0u && fv->outbound_ptr != null && fv->bytes_ptr != null)
        {
            for (uint i = 0; i < fv->outbound_len; i++)
            {
                var span = fv->outbound_ptr[i];
                if (!IsSpanInBounds(span, fv->bytes_len))
                {
                    continue;
                }

                var payload = new byte[span.len];
                if (span.len > 0u)
                {
                    new ReadOnlySpan<byte>(fv->bytes_ptr + span.off, (int)span.len).CopyTo(payload);
                }

                lastOutbound.Add(payload);
                EnqueueBoundedOutbound(pendingOutbound, payload, ref droppedOutboundCount);
            }
        }

        if (fv->diagnostics_len > 0u && fv->diagnostics_ptr != null)
        {
            for (uint d = 0; d < fv->diagnostics_len; d++)
            {
                var diag = fv->diagnostics_ptr[d];
                var detail = diag.detail.len > 0u && fv->bytes_ptr != null && IsSpanInBounds(diag.detail, fv->bytes_len)
                    ? Encoding.UTF8.GetString(fv->bytes_ptr + diag.detail.off, (int)diag.detail.len)
                    : string.Empty;
                diagnostics.Add($"[code={diag.code}] {detail}");
            }
        }

        metadata = new ThingFrameMetadata(
            HasNextWake: fv->has_next_wake != 0u,
            NextWakeMs: fv->next_wake_ms,
            WantsPointer: fv->wants_pointer != 0u,
            WantsWheel: fv->wants_wheel != 0u,
            WantsPointerHandler: fv->wants_pointer_handler != 0u,
            OverSurface: fv->over_surface != 0u,
            WantsKeyboard: fv->wants_keyboard != 0u,
            CursorShape: ThingNative.MapCursorShape(fv->cursor_shape),
            Dragging: fv->dragging != 0u,
            DragOverSurface: fv->drag_over_surface != 0u,
            IsConfirming: fv->is_confirming != 0u);

        if (fv->has_clipboard != 0u
            && fv->clipboard.len > 0u
            && fv->bytes_ptr != null
            && IsSpanInBounds(fv->clipboard, fv->bytes_len))
        {
            pendingClipboardText = Encoding.UTF8.GetString(fv->bytes_ptr + fv->clipboard.off, (int)fv->clipboard.len);
        }

        imeActive = fv->ime.active != 0u;
        imeCaretX = fv->ime.caret_x;
        imeCaretY = fv->ime.caret_y;
        imeCaretW = fv->ime.caret_w;
        imeCaretH = fv->ime.caret_h;
    }

    internal static void ReadFrameViewMetadataSafe(
        ReadOnlySpan<byte> bytes,
        ReadOnlySpan<ThingDiagnostic> diagnosticsInput,
        ReadOnlySpan<ThingSpan> outboundInput,
        bool hasClipboard,
        ThingSpan clipboard,
        List<string> diagnostics,
        List<byte[]> lastOutbound,
        Queue<byte[]> pendingOutbound,
        ref ulong droppedOutboundCount,
        ref string? pendingClipboardText)
    {
        fixed (byte* bytesPtr = bytes)
        fixed (ThingDiagnostic* diagPtr = diagnosticsInput)
        fixed (ThingSpan* outPtr = outboundInput)
        {
            var fv = new ThingFrameView
            {
                bytes_ptr = bytesPtr,
                bytes_len = (uint)bytes.Length,
                diagnostics_ptr = diagPtr,
                diagnostics_len = (uint)diagnosticsInput.Length,
                outbound_ptr = outPtr,
                outbound_len = (uint)outboundInput.Length,
                has_clipboard = hasClipboard ? 1u : 0u,
                clipboard = clipboard,
            };

            ReadFrameViewMetadata(
                &fv,
                diagnostics,
                lastOutbound,
                pendingOutbound,
                ref droppedOutboundCount,
                out _,
                ref pendingClipboardText,
                out _,
                out _,
                out _,
                out _,
                out _);
        }
    }

    private void CaptureFrameViewMetadata(ThingFrameView* fv)
    {
        ReadFrameViewMetadata(
            fv,
            LastDiagnostics,
            lastOutboundPayloads,
            pendingOutboundFrames,
            ref droppedOutboundFrameCount,
            out var metadata,
            ref pendingClipboardText,
            out imeActive,
            out imeCaretX,
            out imeCaretY,
            out imeCaretW,
            out imeCaretH);
        LastFrameView = metadata;
    }

    private void ApplyAtlasDelta(
        ID3D12GraphicsCommandList commandList,
        List<ID3D12Resource> slotUploads,
        List<BitmapTextureEntry> retiredBitmaps,
        in ThingAtlasDelta delta)
    {
        if (delta.texel_format != ThingNative.THING_ATLAS_FORMAT_RGBA32I)
        {
            throw new NotSupportedException($"Expected RGBA32I atlas format (1), got {delta.texel_format}.");
        }

        if (delta.full_reset != 0u)
        {
            currentAtlasEpoch = delta.epoch;
            if (bitmapTextures.Count > 0)
            {
                retiredBitmaps.AddRange(bitmapTextures.Values);
                bitmapTextures.Clear();
            }
        }
        else if (currentAtlasEpoch == 0UL)
        {
            currentAtlasEpoch = delta.epoch;
        }
        else if (delta.epoch != currentAtlasEpoch)
        {
            throw new InvalidOperationException(
                $"Thing atlas epoch changed from {currentAtlasEpoch} to {delta.epoch} without full_reset.");
        }

        if (delta.chunks_len == 0u || delta.chunks_ptr == null)
        {
            return;
        }

        var hasStagingPtr = delta.staging_bytes_ptr != null;
        var transitionedForCopy = false;

        for (uint i = 0; i < delta.chunks_len; i++)
        {
            var chunk = delta.chunks_ptr[i];
            if (!ValidateAtlasChunk(in chunk, delta.staging_bytes_len, hasStagingPtr, totalTexels))
            {
                continue;
            }

            if (!transitionedForCopy)
            {
                atlasTracked!.Transition(commandList, ResourceStates.CopyDest);
                transitionedForCopy = true;
            }

            var dstOffsetBytes = (ulong)chunk.dst_texel_offset * (ulong)BytesPerTexel;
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

        if (transitionedForCopy)
        {
            atlasTracked!.Transition(commandList, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
        }
    }

    private void UploadBitmapGlyphs(
        ID3D12GraphicsCommandList commandList,
        List<ID3D12Resource> slotUploads,
        ThingGpuFrameView* gpu)
    {
        if (gpu->bitmap_uploads_len == 0u || gpu->bitmap_uploads_ptr == null || gpu->bitmap_staging_ptr == null)
        {
            return;
        }

        for (uint i = 0; i < gpu->bitmap_uploads_len; i++)
        {
            var upload = gpu->bitmap_uploads_ptr[i];
            if (bitmapTextures.ContainsKey(upload.bitmap_id))
            {
                continue;
            }

            if (!ValidateBitmapGlyphUpload(
                    in upload,
                    gpu->bitmap_staging_len,
                    gpu->bitmap_staging_ptr != null,
                    out var srcRowBytes,
                    out var alignedRowPitch,
                    out var uploadSize))
            {
                continue;
            }

            ID3D12Resource? tex = null;
            ID3D12Resource? uploadBuf = null;
            var srv = BindlessSrv.Invalid;
            var addedToSlotUploads = false;
            try
            {
                // Straight-alpha RGBA8_UNorm (NOT _SRGB, NOT premultiplied — fs_image converts & premultiplies).
                tex = fensalirDevice.Device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, upload.width, upload.height, mipLevels: 1),
                    ResourceStates.CopyDest);
                tex.Name = $"Fensalir.ThingBitmapGlyph.{upload.bitmap_id}";

                uploadBuf = fensalirDevice.Device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(uploadSize),
                    ResourceStates.GenericRead);
                uploadBuf.Name = $"Fensalir.ThingBitmapGlyphUpload.{upload.bitmap_id}";
                slotUploads.Add(uploadBuf);
                addedToSlotUploads = true;

                var mapped = (byte*)uploadBuf.Map<byte>(0);
                try
                {
                    var srcBase = gpu->bitmap_staging_ptr + upload.byte_offset;
                    for (uint row = 0; row < upload.height; row++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + (ulong)row * srcRowBytes,
                            mapped + (ulong)row * alignedRowPitch,
                            alignedRowPitch,
                            srcRowBytes);
                    }
                }
                finally
                {
                    uploadBuf.Unmap(0, null);
                }

                var srcLoc = new TextureCopyLocation(uploadBuf, new PlacedSubresourceFootPrint
                {
                    Offset = 0,
                    Footprint = new SubresourceFootPrint(Format.R8G8B8A8_UNorm, upload.width, upload.height, 1, (uint)alignedRowPitch),
                });
                var dstLoc = new TextureCopyLocation(tex, 0);
                commandList.CopyTextureRegion(dstLoc, 0, 0, 0, srcLoc, null);
                commandList.ResourceBarrier(ResourceBarrier.BarrierTransition(tex, ResourceStates.CopyDest, ResourceStates.PixelShaderResource));

                srv = bindless.AllocateSrv(tex, new ShaderResourceViewDescription
                {
                    Format = Format.R8G8B8A8_UNorm,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 },
                });

                bitmapTextures[upload.bitmap_id] = new BitmapTextureEntry(tex, srv);
            }
            catch
            {
                if (!addedToSlotUploads)
                {
                    uploadBuf?.Dispose();
                }
                if (srv.IsValid)
                {
                    bindless.Retire(srv);
                }
                bindless.RetireResource(tex);
                throw;
            }
        }
    }

    private void CreateFallbackWhiteTexture()
    {
        fallbackImageTex = fensalirDevice.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 1, 1, mipLevels: 1),
            ResourceStates.Common);
        fallbackImageTex.Name = "Fensalir.ThingFallbackWhite";
        fallbackImageTracked = new D3D12TrackedResource(fallbackImageTex, ResourceStates.Common, "Fensalir.ThingFallbackWhite", ownsResource: false);

        fallbackImageUpload = fensalirDevice.Device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(256),
            ResourceStates.GenericRead);
        fallbackImageUpload.Name = "Fensalir.ThingFallbackWhiteUpload";

        var mapped = (byte*)fallbackImageUpload.Map<byte>(0);
        try
        {
            mapped[0] = 255;
            mapped[1] = 255;
            mapped[2] = 255;
            mapped[3] = 255;
        }
        finally
        {
            fallbackImageUpload.Unmap(0, null);
        }

        fallbackImageSrv = bindless.AllocateSrv(fallbackImageTex, new ShaderResourceViewDescription
        {
            Format = Format.R8G8B8A8_UNorm,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 },
        });
    }

    private void EnsureFallbackWhiteUploaded(ID3D12GraphicsCommandList commandList)
    {
        if (!fallbackImageDirty || fallbackImageTex is null || fallbackImageUpload is null || fallbackImageTracked is null)
        {
            return;
        }

        fallbackImageTracked.Transition(commandList, ResourceStates.CopyDest);
        var srcLoc = new TextureCopyLocation(fallbackImageUpload, new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(Format.R8G8B8A8_UNorm, 1, 1, 1, 256u),
        });
        commandList.CopyTextureRegion(new TextureCopyLocation(fallbackImageTex, 0), 0, 0, 0, srcLoc, null);
        fallbackImageTracked.Transition(commandList, ResourceStates.PixelShaderResource);
        fallbackImageDirty = false;
    }

    private void RetireSlotDisposables(int frameSlotIndex)
    {
        if (slotAtlasUploads.TryGetValue(frameSlotIndex, out var oldUploads))
        {
            foreach (var res in oldUploads)
            {
                res.Dispose();
            }

            oldUploads.Clear();
        }

        if (slotRetiredBitmaps.TryGetValue(frameSlotIndex, out var retired))
        {
            foreach (var entry in retired)
            {
                entry.Dispose(bindless);
            }

            retired.Clear();
        }
    }

    private void PushInput(ThingInput* input)
    {
        var rc = ThingNative.thing_host_push_input(host, input);
        ThrowOnError(rc, "thing_host_push_input");
    }

    private void PushUtf8TextInput(
        uint kind,
        string text,
        uint modifiers,
        bool hasCursor = false,
        uint cursorStart = 0u,
        uint cursorEnd = 0u)
    {
        var bytes = string.IsNullOrEmpty(text) ? [] : Encoding.UTF8.GetBytes(text);
        fixed (byte* ptr = bytes)
        {
            var ti = new ThingInput
            {
                text_ptr = bytes.Length > 0 ? ptr : null,
                kind = kind,
                text_len = (uint)bytes.Length,
                modifiers = modifiers,
                has_cursor = hasCursor ? 1u : 0u,
                cursor_start = cursorStart,
                cursor_end = cursorEnd,
            };
            PushInput(&ti);
        }
    }

    private static string ReadGpuString(ThingGpuFrameView* gpu, ThingSpan span)
    {
        if (gpu->strings_ptr == null || span.len == 0u || !IsSpanInBounds(span, gpu->strings_len))
        {
            return string.Empty;
        }

        return Encoding.UTF8.GetString(gpu->strings_ptr + span.off, (int)span.len);
    }

    internal static (float Dx, float Dy) MapWheelDelta(Vector2 wheelDelta) =>
        (wheelDelta.X, wheelDelta.Y == 0.0f ? 0.0f : -wheelDelta.Y);

    internal static (bool HasCursor, uint StartByteOffset, uint EndByteOffset) MapImeComposeCursor(
        string text,
        int? cursorStart,
        int? cursorEnd)
    {
        if (!cursorStart.HasValue)
        {
            return (false, 0u, 0u);
        }

        var safeText = text ?? string.Empty;
        var charStart = Math.Clamp(cursorStart.Value, 0, safeText.Length);
        var charEnd = Math.Clamp(cursorEnd ?? charStart, charStart, safeText.Length);
        var byteStart = (uint)Encoding.UTF8.GetByteCount(safeText.AsSpan(0, charStart));
        var byteEnd = (uint)Encoding.UTF8.GetByteCount(safeText.AsSpan(0, charEnd));
        return (true, byteStart, byteEnd);
    }

    internal static uint MapModifiers(KeyModifiers modifiers)
    {
        uint bits = 0u;
        if ((modifiers & KeyModifiers.Shift) != 0) bits |= ThingNative.THING_MOD_SHIFT;
        if ((modifiers & KeyModifiers.Ctrl) != 0) bits |= ThingNative.THING_MOD_CTRL;
        if ((modifiers & KeyModifiers.Alt) != 0) bits |= ThingNative.THING_MOD_ALT;
        if ((modifiers & KeyModifiers.Meta) != 0) bits |= ThingNative.THING_MOD_META;
        return bits;
    }

    internal static bool TryMapMouseButton(MouseButton button, out uint thingButton)
    {
        switch (button)
        {
            case MouseButton.Left:
                thingButton = ThingNative.THING_BUTTON_PRIMARY;
                return true;
            case MouseButton.Right:
                thingButton = ThingNative.THING_BUTTON_SECONDARY;
                return true;
            case MouseButton.Middle:
                thingButton = ThingNative.THING_BUTTON_MIDDLE;
                return true;
            default:
                thingButton = 0u;
                return false;
        }
    }

    internal static uint MapMouseButtonMask(uint buttonMask) =>
        buttonMask & (ThingNative.THING_BUTTON_MASK_PRIMARY | ThingNative.THING_BUTTON_MASK_SECONDARY | ThingNative.THING_BUTTON_MASK_MIDDLE);

    internal static bool TryMapKeyCode(KeyCode key, out uint keyKind, out uint keyCode)
    {
        if (key is >= KeyCode.A and <= KeyCode.Z)
        {
            keyKind = ThingNative.THING_KEY_CHAR;
            keyCode = (uint)('a' + (key - KeyCode.A));
            return true;
        }

        if (key is >= KeyCode.Digit0 and <= KeyCode.Digit9)
        {
            keyKind = ThingNative.THING_KEY_CHAR;
            keyCode = (uint)('0' + (key - KeyCode.Digit0));
            return true;
        }

        if (key is >= KeyCode.NumPad0 and <= KeyCode.NumPad9)
        {
            keyKind = ThingNative.THING_KEY_CHAR;
            keyCode = (uint)('0' + (key - KeyCode.NumPad0));
            return true;
        }

        if (key is >= KeyCode.F1 and <= KeyCode.F12)
        {
            keyKind = ThingNative.THING_KEY_F;
            keyCode = (uint)(1 + (key - KeyCode.F1));
            return true;
        }

        switch (key)
        {
            case KeyCode.Enter:
            case KeyCode.NumPadEnter:
                keyKind = ThingNative.THING_KEY_ENTER;
                keyCode = 0u;
                return true;
            case KeyCode.Tab:
                keyKind = ThingNative.THING_KEY_TAB;
                keyCode = 0u;
                return true;
            case KeyCode.Backspace:
                keyKind = ThingNative.THING_KEY_BACKSPACE;
                keyCode = 0u;
                return true;
            case KeyCode.Delete:
                keyKind = ThingNative.THING_KEY_DELETE;
                keyCode = 0u;
                return true;
            case KeyCode.Escape:
                keyKind = ThingNative.THING_KEY_ESCAPE;
                keyCode = 0u;
                return true;
            case KeyCode.LeftArrow:
                keyKind = ThingNative.THING_KEY_LEFT;
                keyCode = 0u;
                return true;
            case KeyCode.RightArrow:
                keyKind = ThingNative.THING_KEY_RIGHT;
                keyCode = 0u;
                return true;
            case KeyCode.UpArrow:
                keyKind = ThingNative.THING_KEY_UP;
                keyCode = 0u;
                return true;
            case KeyCode.DownArrow:
                keyKind = ThingNative.THING_KEY_DOWN;
                keyCode = 0u;
                return true;
            case KeyCode.Home:
                keyKind = ThingNative.THING_KEY_HOME;
                keyCode = 0u;
                return true;
            case KeyCode.End:
                keyKind = ThingNative.THING_KEY_END;
                keyCode = 0u;
                return true;
            case KeyCode.PageUp:
                keyKind = ThingNative.THING_KEY_PAGE_UP;
                keyCode = 0u;
                return true;
            case KeyCode.PageDown:
                keyKind = ThingNative.THING_KEY_PAGE_DOWN;
                keyCode = 0u;
                return true;
            case KeyCode.Insert:
                keyKind = ThingNative.THING_KEY_INSERT;
                keyCode = 0u;
                return true;
            case KeyCode.Space:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = ' ';
                return true;
            case KeyCode.OemTilde:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = '`';
                return true;
            case KeyCode.OemMinus:
            case KeyCode.NumPadSubtract:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = '-';
                return true;
            case KeyCode.OemPlus:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = '=';
                return true;
            case KeyCode.OemOpenBrackets:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = '[';
                return true;
            case KeyCode.OemCloseBrackets:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = ']';
                return true;
            case KeyCode.OemBackslash:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = '\\';
                return true;
            case KeyCode.OemSemicolon:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = ';';
                return true;
            case KeyCode.OemQuotes:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = '\'';
                return true;
            case KeyCode.OemComma:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = ',';
                return true;
            case KeyCode.OemPeriod:
            case KeyCode.NumPadDecimal:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = '.';
                return true;
            case KeyCode.OemQuestion:
            case KeyCode.NumPadDivide:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = '/';
                return true;
            case KeyCode.NumPadMultiply:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = '*';
                return true;
            case KeyCode.NumPadAdd:
                keyKind = ThingNative.THING_KEY_CHAR;
                keyCode = '+';
                return true;
            default:
                keyKind = 0u;
                keyCode = 0u;
                return false;
        }
    }

    private static BindlessSrv AllocateRawSrv(BindlessHeap bindless, ID3D12Resource buffer, ulong byteLength)
    {
        var numDwords = (uint)Math.Max(1UL, byteLength / 4UL);
        return bindless.AllocateSrv(buffer, new ShaderResourceViewDescription
        {
            Format = Format.R32_Typeless,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView
            {
                FirstElement = 0,
                NumElements = numDwords,
                Flags = BufferShaderResourceViewFlags.Raw,
            },
        });
    }

    private static ID3D12RootSignature CreateUiRootSignature(ID3D12Device device)
    {
        const DescriptorRangeFlags tableFlags = DescriptorRangeFlags.DescriptorsVolatile | DescriptorRangeFlags.DataVolatile;
        var parameters = new[]
        {
            // 0: globals @ b0 (ThingGpuGlobals = 32 bytes = 8 dwords)
            new RootParameter1(new RootConstants(shaderRegister: 0, registerSpace: 0, num32BitValues: 8), ShaderVisibility.All),
            // 1: _NagaConstants @ b1 (first_vertex, first_instance, other, _pad)
            new RootParameter1(new RootConstants(shaderRegister: 1, registerSpace: 0, num32BitValues: 4), ShaderVisibility.Vertex),
            // 2: img_tex @ t0
            new RootParameter1(new RootDescriptorTable1(new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 1u, 0u, 0u, 0u, tableFlags)), ShaderVisibility.Pixel),
            // 3: clips @ t1
            new RootParameter1(new RootDescriptorTable1(new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 1u, 1u, 0u, 0u, tableFlags)), ShaderVisibility.All),
            // 4: instances @ t2
            new RootParameter1(new RootDescriptorTable1(new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 1u, 2u, 0u, 0u, tableFlags)), ShaderVisibility.All),
            // 5: stops @ t3
            new RootParameter1(new RootDescriptorTable1(new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 1u, 3u, 0u, 0u, tableFlags)), ShaderVisibility.All),
            // 6: hb_gpu_atlas @ t4
            new RootParameter1(new RootDescriptorTable1(new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 1u, 4u, 0u, 0u, tableFlags)), ShaderVisibility.All),
        };

        var staticSamplers = new[]
        {
            new StaticSamplerDescription(SamplerDescription.LinearClamp, ShaderVisibility.Pixel, shaderRegister: 0, registerSpace: 0),
        };

        var versionedDesc = new VersionedRootSignatureDescription(
            new RootSignatureDescription1(RootSignatureFlags.None, parameters, staticSamplers));
        var rootSignature = device.CreateRootSignature(0, versionedDesc);
        rootSignature.Name = "Fensalir.ThingUiRootSignature";
        return rootSignature;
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

    private static void PinUtf8(string? value, List<GCHandle> handles, out byte* ptr, out uint len)
    {
        if (string.IsNullOrEmpty(value))
        {
            ptr = null;
            len = 0u;
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        handles.Add(handle);
        ptr = (byte*)handle.AddrOfPinnedObject();
        len = (uint)bytes.Length;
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
        if (disposed || host == null)
        {
            throw new ObjectDisposedException(nameof(ThingOverlayPass));
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        foreach (var entry in bitmapTextures.Values)
        {
            entry.Dispose(bindless);
        }

        bitmapTextures.Clear();

        foreach (var list in slotRetiredBitmaps.Values)
        {
            foreach (var entry in list)
            {
                entry.Dispose(bindless);
            }

            list.Clear();
        }

        slotRetiredBitmaps.Clear();

        foreach (var list in slotAtlasUploads.Values)
        {
            foreach (var res in list)
            {
                bindless.RetireResource(res);
            }

            list.Clear();
        }

        slotAtlasUploads.Clear();

        for (var i = 0; i < frameBuffers.Length; i++)
        {
            frameBuffers[i]?.Dispose();
            frameBuffers[i] = null;
        }

        if (fallbackImageSrv.IsValid)
        {
            bindless.Retire(fallbackImageSrv);
            fallbackImageSrv = BindlessSrv.Invalid;
        }

        bindless.RetireResource(fallbackImageUpload);
        fallbackImageUpload = null;
        bindless.RetireResource(fallbackImageTex);
        fallbackImageTex = null;
        fallbackImageTracked = null;

        if (atlasSrv.IsValid)
        {
            bindless.Retire(atlasSrv);
            atlasSrv = BindlessSrv.Invalid;
        }

        bindless.RetireResource(atlasBuffer);
        atlasBuffer = null;
        atlasTracked = null;

        bindless.RetireResource(imagePso);
        imagePso = null;
        bindless.RetireResource(hbPaintPso);
        hbPaintPso = null;
        bindless.RetireResource(hbDrawPso);
        hbDrawPso = null;
        bindless.RetireResource(rectPso);
        rectPso = null;
        bindless.RetireResource(uiRootSignature);
        uiRootSignature = null;

        if (host != null)
        {
            ThingNative.thing_host_destroy(host);
            host = null;
        }
    }

    private readonly record struct BitmapTextureEntry(ID3D12Resource Texture, BindlessSrv Srv)
    {
        public void Dispose(BindlessHeap heap)
        {
            if (Srv.IsValid)
            {
                heap.Retire(Srv);
            }

            heap.RetireResource(Texture);
        }
    }

    private sealed class PerFrameBuffers : IDisposable
    {
        private readonly ID3D12Device device;
        private readonly BindlessHeap bindless;
        private readonly int slotIndex;
        private ID3D12Resource instanceBuffer;
        private ID3D12Resource clipBuffer;
        private ID3D12Resource stopBuffer;
        private BindlessSrv instanceSrv;
        private BindlessSrv clipSrv;
        private BindlessSrv stopSrv;
        private int instanceCapacity;
        private int clipCapacity;
        private int stopCapacity;

        public PerFrameBuffers(ID3D12Device device, BindlessHeap bindless, int slotIndex)
        {
            this.device = device;
            this.bindless = bindless;
            this.slotIndex = slotIndex;
            instanceCapacity = InitialInstanceCapacity;
            clipCapacity = InitialClipCapacity;
            stopCapacity = InitialStopCapacity;

            (instanceBuffer, instanceSrv) = CreateRawUpload<ThingGpuInstance>(
                device, bindless, instanceCapacity, $"Fensalir.ThingInstances[{slotIndex}]");
            (clipBuffer, clipSrv) = CreateRawUpload<ThingGpuClipRect>(
                device, bindless, clipCapacity, $"Fensalir.ThingClips[{slotIndex}]");
            (stopBuffer, stopSrv) = CreateRawUpload<ThingGpuStop>(
                device, bindless, stopCapacity, $"Fensalir.ThingStops[{slotIndex}]");
        }

        public BindlessSrv InstanceSrv => instanceSrv;
        public BindlessSrv ClipSrv => clipSrv;
        public BindlessSrv StopSrv => stopSrv;
        public uint ClipCount { get; private set; }
        public uint StopCount { get; private set; }

        public void Upload(ThingGpuFrameView* gpu)
        {
            EnsureCapacity<ThingGpuInstance>(gpu->instances_len, ref instanceCapacity, ref instanceBuffer, ref instanceSrv, "ThingInstances");
            EnsureCapacity<ThingGpuClipRect>(gpu->clips_len, ref clipCapacity, ref clipBuffer, ref clipSrv, "ThingClips");
            EnsureCapacity<ThingGpuStop>(gpu->stops_len, ref stopCapacity, ref stopBuffer, ref stopSrv, "ThingStops");

            CopyBuffer(instanceBuffer, gpu->instances_ptr, gpu->instances_len, instanceCapacity, Unsafe.SizeOf<ThingGpuInstance>());
            CopyBuffer(clipBuffer, gpu->clips_ptr, gpu->clips_len, clipCapacity, Unsafe.SizeOf<ThingGpuClipRect>());
            ClipCount = gpu->clips_len;
            CopyBuffer(stopBuffer, gpu->stops_ptr, gpu->stops_len, stopCapacity, Unsafe.SizeOf<ThingGpuStop>());
            StopCount = gpu->stops_len;
        }

        private void EnsureCapacity<T>(
            uint needed,
            ref int capacity,
            ref ID3D12Resource buffer,
            ref BindlessSrv srv,
            string label)
            where T : unmanaged
        {
            if (needed <= (uint)capacity)
            {
                return;
            }

            if (needed > (uint)int.MaxValue)
            {
                throw new OverflowException($"PerFrameBuffers.{label} requested capacity {needed} exceeds int.MaxValue.");
            }

            var doubled = (long)capacity * 2L;
            var nextCap = (int)Math.Min((long)int.MaxValue, Math.Max(doubled, (long)needed));
            var (nextBuf, nextSrv) = CreateRawUpload<T>(device, bindless, nextCap, $"Fensalir.{label}[{slotIndex}]");
            bindless.Retire(srv);
            bindless.RetireResource(buffer);
            capacity = nextCap;
            buffer = nextBuf;
            srv = nextSrv;
        }

        private static void CopyBuffer(ID3D12Resource buffer, void* src, uint count, int capacity, int stride)
        {
            if (src == null || count == 0u)
            {
                return;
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

        private static (ID3D12Resource, BindlessSrv) CreateRawUpload<T>(
            ID3D12Device device,
            BindlessHeap bindless,
            int count,
            string name)
            where T : unmanaged
        {
            var byteSize = (ulong)count * (ulong)Unsafe.SizeOf<T>();
            var res = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(byteSize),
                ResourceStates.GenericRead);
            res.Name = name;
            var srv = AllocateRawSrv(bindless, res, byteSize);
            return (res, srv);
        }

        public void Dispose()
        {
            bindless.Retire(InstanceSrv);
            bindless.Retire(ClipSrv);
            bindless.Retire(StopSrv);
            bindless.RetireResource(stopBuffer);
            bindless.RetireResource(clipBuffer);
            bindless.RetireResource(instanceBuffer);
        }
    }
}
