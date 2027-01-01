using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts;
using Fensalir.Contracts.Input;

namespace Fensalir.D3D12.Thing;

public unsafe struct ThingHostHandle { }

[StructLayout(LayoutKind.Sequential)]
public struct ThingRgba
{
    public byte r;
    public byte g;
    public byte b;
    public byte a;

    public ThingRgba(byte r, byte g, byte b, byte a)
    {
        this.r = r;
        this.g = g;
        this.b = b;
        this.a = a;
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingSpan
{
    public uint off;
    public uint len;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingIme
{
    public uint active;
    public uint multiline;
    public float caret_x;
    public float caret_y;
    public float caret_w;
    public float caret_h;
    public ThingSpan node;
    public ThingSpan text;
    public uint window_start;
    public uint selection_start;
    public uint selection_end;
    public uint has_composition;
    public uint composition_start;
    public uint composition_end;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingEffect
{
    public uint kind;
    public ThingSpan target;
    public ThingSpan resume_bytes;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingDiagnostic
{
    public uint code;
    public uint has_node;
    public ThingSpan surface;
    public ThingSpan node;
    public ThingSpan detail;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingConfirming
{
    public byte* surface_ptr;
    public byte* node_ptr;
    public byte* command_ptr;
    public byte* text_ptr;
    public uint active;
    public uint surface_len;
    public uint node_len;
    public uint command_len;
    public uint text_len;
    public uint _pad;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingInput
{
    public byte* text_ptr;
    public uint kind;
    public uint text_len;
    public float x;
    public float y;
    public float dx;
    public float dy;
    public uint modifiers;
    public uint button;
    public uint wheel_unit;
    public uint key_kind;
    public uint key_code;
    public uint repeat;
    public uint focused;
    public uint has_cursor;
    public uint cursor_start;
    public uint cursor_end;
    public uint buttons;
    public uint _pad;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingThemeColor
{
    public byte* name_ptr;
    public uint name_len;
    public ThingRgba color;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingFontAxis
{
    public uint tag;
    public float value;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingFontFeature
{
    public uint tag;
    public uint value;
    public uint start;
    public uint end;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingFallbackFont
{
    public ThingFontAxis* axes_ptr;
    public uint face_id;
    public uint inherit_axes;
    public uint axes_len;
    public uint _pad;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingDropShadow
{
    public float offset_x;
    public float offset_y;
    public float blur_px;
    public ThingRgba color;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingThemeStyle
{
    public byte* name_ptr;
    public ThingFontAxis* axes_ptr;
    public ThingFontFeature* features_ptr;
    public uint name_len;
    public ThingRgba color;
    public uint has_font;
    public uint font_id;
    public float size;
    public uint bold;
    public uint italic;
    public uint underline;
    public uint axes_len;
    public uint features_len;
    public uint has_palette;
    public uint palette;
    public uint has_shadow;
    public ThingDropShadow shadow;
    public uint _pad;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingStateMember
{
    public byte* name_ptr;
    public byte* type_name_ptr;
    public byte* target_schema_ptr;
    public byte* index_alias_ptr;
    public uint name_len;
    public uint type_name_len;
    public uint target_schema_len;
    public uint index_alias_len;
    public uint slot;
    public uint is_reference;
    public uint is_many;
    public uint is_name;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingNodeTransform
{
    public byte* node_id_ptr;
    public uint node_id_len;
    public uint flags;
    public float tx;
    public float ty;
    public double z_order;
    public byte visible;
    public fixed byte _pad0[3];
    public float rotation_rad;
    public float scale_x;
    public float scale_y;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingStrSlice
{
    public byte* ptr;
    public uint len;
    public uint _pad;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingAtlasConfig
{
    public uint total_texels;
    public uint persistent_texels;
    public uint reset_watermark_texels;
    public uint layout;
    public uint tex2d_width;
    public uint texel_format;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingHostConfig
{
    public byte* client_ptr;
    public uint client_len;
    public uint timeout_ms;
    public ThingAtlasConfig atlas;
    public uint text_change_debounce_ms;
    public uint stream_timeout_ms;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingRect
{
    public float x;
    public float y;
    public float w;
    public float h;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingRadii
{
    public float tl;
    public float tr;
    public float br;
    public float bl;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingAffine2D
{
    public float a;
    public float b;
    public float c;
    public float d;
    public float tx;
    public float ty;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingGpuGlobals
{
    public fixed float logical_viewport[2];
    public fixed float phys_viewport[2];
    public float dpr;
    public uint is_srgb;
    public uint _pad0;
    public uint _pad1;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingGpuStop
{
    public fixed float color[4];
    public float offset;
    public fixed uint _pad[3];
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingGpuImage
{
    public ThingSpan uri;
    public ThingSpan alt;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingGpuEmbed
{
    public ThingSpan slot_kind;
    public ThingSpan slot_id;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingGpuClipRect
{
    public ThingRect rect;
    public ThingRadii radii;
    public ThingAffine2D inv_transform;
    public int parent;
    public uint _pad;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingGpuBatch
{
    public ulong atlas_epoch;
    public ThingRect scissor;
    public uint kind;
    public uint start;
    public uint count;
    public uint has_scissor;
    public uint has_clip;
    public uint clip_id;
}

/// <summary>
/// 128 bytes, align 4, matching thing_ffi.h ABI v7 verbatim.
/// Bound as HLSL ByteAddressBuffer (raw SRV).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingGpuInstance
{
    public fixed float bounds[4];
    public fixed float radii[4];
    public ThingAffine2D transform;
    public float opacity;
    public float stroke_width;
    public fixed float color[4];
    public fixed float gradient[4];
    public float shadow_blur_px;
    public uint atlas_offset;
    public uint flags;
    public uint data_offset;
    public uint data_len;
    public int clip_id;
    public uint _pad0;
    public uint _pad1;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingAtlasChunk
{
    public uint dst_texel_offset;
    public uint texel_len;
    public uint byte_offset;
    public uint byte_len;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingAtlasDelta
{
    public ThingAtlasChunk* chunks_ptr;
    public byte* staging_bytes_ptr;
    public ulong epoch;
    public ulong frame_id;
    public uint chunks_len;
    public uint staging_bytes_len;
    public uint full_reset;
    public uint texel_format;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingBitmapGlyphUpload
{
    public uint bitmap_id;
    public uint width;
    public uint height;
    public uint byte_offset;
    public uint byte_len;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingGpuFrameView
{
    public ThingGpuBatch* batches_ptr;
    public ThingGpuInstance* instances_ptr;
    public ThingGpuClipRect* clips_ptr;
    public ThingGpuStop* stops_ptr;
    public byte* strings_ptr;
    public ThingGpuImage* images_ptr;
    public ThingGpuEmbed* embeds_ptr;
    public ThingBitmapGlyphUpload* bitmap_uploads_ptr;
    public byte* bitmap_staging_ptr;
    public ulong atlas_epoch;
    public uint atlas_layout;
    public uint atlas_tex2d_width;
    public uint batches_len;
    public uint instances_len;
    public uint clips_len;
    public uint stops_len;
    public uint strings_len;
    public uint images_len;
    public uint embeds_len;
    public uint bitmap_uploads_len;
    public uint bitmap_staging_len;
    public uint _pad;
    public ThingAtlasDelta atlas_delta;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingCompileError
{
    public ulong retiring_epoch;
    public ulong wait_for_frame_id;
    public ulong frame_id;
    public ulong completed_frame_id;
    public ulong prev_id;
    public ulong got_id;
    public uint kind;
    public uint font_id;
    public uint needed;
    public uint free_texels;
    public uint texels;
    public uint cap;
    public uint offset;
    public uint total_texels;
}

[StructLayout(LayoutKind.Sequential)]
public struct ThingHostHints
{
    public uint wants_pointer;
    public uint wants_wheel;
    public uint wants_pointer_handler;
    public uint over_surface;
    public uint wants_keyboard;
    public uint cursor_shape;
    public uint dragging;
    public uint drag_over_surface;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingActiveDrag
{
    public byte* payload_ptr;
    public byte* source_node_ptr;
    public uint active;
    public uint over_surface;
    public uint payload_len;
    public uint source_node_len;
    public float x;
    public float y;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ThingFrameView
{
    public byte* bytes_ptr;
    public ThingSpan* outbound_ptr;
    public ThingEffect* effects_ptr;
    public ThingDiagnostic* diagnostics_ptr;
    public long next_wake_ms;
    public uint bytes_len;
    public uint outbound_len;
    public uint effects_len;
    public uint diagnostics_len;
    public uint has_next_wake;
    public uint has_clipboard;
    public ThingSpan clipboard;
    public uint wants_pointer;
    public uint wants_wheel;
    public uint wants_pointer_handler;
    public uint over_surface;
    public uint dragging;
    public uint drag_over_surface;
    public uint wants_keyboard;
    public uint cursor_shape;
    public uint is_confirming;
    public ThingIme ime;
    public uint _pad;
}

/// <summary>
/// Clean zero-Unity P/Invoke bindings for thing_ffi.dll (Thing 3.0 ABI v7).
/// Resolves thing_ffi.dll from THING_FFI_DLL env var, app output directory, or F:\Projects\Thing\target\release\thing_ffi.dll.
/// </summary>
public static unsafe class ThingNative
{
    public const string DllName = "thing_ffi";
    public const string DefaultDevDllPath = @"F:\Projects\Thing\target\release\thing_ffi.dll";

    public const uint THING_FFI_ABI_VERSION = 7u;

    public const int THING_OK = 0;
    public const int THING_ERR_NULL = -1;
    public const int THING_ERR_INVALID_ARG = -2;
    public const int THING_ERR_INVALID_UTF8 = -3;
    public const int THING_ERR_INVALID_FONT = -4;
    public const int THING_ERR_CODEC = -5;
    public const int THING_ERR_PANIC = -6;
    public const int THING_ERR_INTERNAL = -7;
    public const int THING_ERR_COMPILE = -8;
    public const int THING_ERR_NO_FRAME = -9;

    public const uint THING_SHADER_STAGE_VERTEX = 0u;
    public const uint THING_SHADER_STAGE_FRAGMENT = 1u;

    public const uint THING_SHADER_KIND_SHARED = 0u;
    public const uint THING_SHADER_KIND_DRAW = 1u;
    public const uint THING_SHADER_KIND_PAINT = 2u;

    public const uint THING_SHADER_LANG_GLSL = 0u;
    public const uint THING_SHADER_LANG_HLSL = 1u;
    public const uint THING_SHADER_LANG_MSL = 2u;
    public const uint THING_SHADER_LANG_WGSL = 3u;

    public const uint THING_UI_SHADER_ALL = 0u;
    public const uint THING_UI_SHADER_VS_RECT = 1u;
    public const uint THING_UI_SHADER_FS_RECT = 2u;
    public const uint THING_UI_SHADER_VS_HBGPU = 3u;
    public const uint THING_UI_SHADER_FS_HBGPU_DRAW = 4u;
    public const uint THING_UI_SHADER_FS_HBGPU_PAINT = 5u;
    public const uint THING_UI_SHADER_VS_IMAGE = 6u;
    public const uint THING_UI_SHADER_FS_IMAGE = 7u;

    public const uint THING_ATLAS_LAYOUT_LINEAR = 0u;
    public const uint THING_ATLAS_LAYOUT_TEX2D = 1u;

    public const uint THING_ATLAS_FORMAT_RGBA16I = 0u;
    public const uint THING_ATLAS_FORMAT_RGBA32I = 1u;

    public const uint THING_BATCH_SOLID_RECT = 0u;
    public const uint THING_BATCH_GRADIENT_RECT = 1u;
    public const uint THING_BATCH_HBGPU_DRAW = 2u;
    public const uint THING_BATCH_HBGPU_PAINT = 3u;
    public const uint THING_BATCH_IMAGE = 4u;
    public const uint THING_BATCH_EMBED = 5u;
    public const uint THING_BATCH_BITMAP_GLYPH = 6u;

    public const uint THING_GPU_INSTANCE_FLAG_SHADOW = 1u << 0;
    public const uint THING_GPU_INSTANCE_FLAG_RADIAL_GRADIENT = 1u << 1;
    public const uint THING_GPU_INSTANCE_FLAG_FAUX_BOLD = 1u << 2;

    public const uint THING_TRANSFORM_HAS_TRANSLATE = 1u << 0;
    public const uint THING_TRANSFORM_HAS_Z_ORDER = 1u << 1;
    public const uint THING_TRANSFORM_HAS_VISIBLE = 1u << 2;
    public const uint THING_TRANSFORM_HAS_ROTATION = 1u << 3;
    public const uint THING_TRANSFORM_HAS_SCALE = 1u << 4;

    public const uint THING_COMPILE_ERR_NONE = 0u;
    public const uint THING_COMPILE_ERR_INVALID_IR = 1u;
    public const uint THING_COMPILE_ERR_UNSUPPORTED_STROKED = 2u;
    public const uint THING_COMPILE_ERR_UNSUPPORTED_CELLS = 3u;
    public const uint THING_COMPILE_ERR_UNKNOWN_FONT = 4u;
    public const uint THING_COMPILE_ERR_INVALID_GEOMETRY = 5u;
    public const uint THING_COMPILE_ERR_FONT = 6u;
    public const uint THING_COMPILE_ERR_ATLAS_CONFIG = 7u;
    public const uint THING_COMPILE_ERR_FRAME_NOT_STARTED = 8u;
    public const uint THING_COMPILE_ERR_COMPLETED_AHEAD = 9u;
    public const uint THING_COMPILE_ERR_NON_MONOTONIC_FRAME = 10u;
    public const uint THING_COMPILE_ERR_NON_MONOTONIC_DONE = 11u;
    public const uint THING_COMPILE_ERR_RESET_PENDING = 12u;
    public const uint THING_COMPILE_ERR_PERSISTENT_FULL = 13u;
    public const uint THING_COMPILE_ERR_DYNAMIC_RING_FULL = 14u;
    public const uint THING_COMPILE_ERR_BLOB_TOO_LARGE = 15u;
    public const uint THING_COMPILE_ERR_OUT_OF_BOUNDS = 16u;
    public const uint THING_COMPILE_ERR_ENCODE = 17u;

    public const uint THING_EFFECT_OPEN_SURFACE = 0u;
    public const uint THING_EFFECT_OPEN_EXTERNAL = 1u;

    public const uint THING_CURSOR_DEFAULT = 0u;
    public const uint THING_CURSOR_POINTER = 1u;
    public const uint THING_CURSOR_TEXT = 2u;
    public const uint THING_CURSOR_EW_RESIZE = 3u;
    public const uint THING_CURSOR_NS_RESIZE = 4u;
    public const uint THING_CURSOR_GRAB = 5u;
    public const uint THING_CURSOR_GRABBING = 6u;
    public const uint THING_CURSOR_MOVE = 7u;
    public const uint THING_CURSOR_NOT_ALLOWED = 8u;
    public const uint THING_CURSOR_CROSSHAIR = 9u;
    public const uint THING_CURSOR_NESW_RESIZE = 10u;
    public const uint THING_CURSOR_NWSE_RESIZE = 11u;

    public const uint THING_DIAG_DECODE_REFUSED = 0u;
    public const uint THING_DIAG_UNRESOLVED_USE = 1u;
    public const uint THING_DIAG_COMPOSITION_CYCLE = 2u;
    public const uint THING_DIAG_COMPOSITION_INVALID = 3u;
    public const uint THING_DIAG_UNDECLARED_COMMAND = 4u;
    public const uint THING_DIAG_DUPLICATE_NODE_ID = 5u;
    public const uint THING_DIAG_UNBOUND_PARAM = 6u;
    public const uint THING_DIAG_EXPANSION_LIMIT = 7u;
    public const uint THING_DIAG_TOO_DEEP_TO_RESOLVE = 8u;
    public const uint THING_DIAG_BIND_SCHEMA_MISMATCH = 9u;
    public const uint THING_DIAG_ASSET_MISSING = 10u;
    public const uint THING_DIAG_BIND_MEMBER_MISSING = 11u;
    public const uint THING_DIAG_BIND_TYPE_MISMATCH = 12u;
    public const uint THING_DIAG_REPEAT_KEY_DUPLICATE = 13u;
    public const uint THING_DIAG_STALE_VERSION_IGNORED = 14u;
    public const uint THING_DIAG_STYLE_VALUE_INVALID = 15u;
    public const uint THING_DIAG_LAYOUT_OUT_OF_RANGE = 16u;
    public const uint THING_DIAG_OVERLAY_ANCHOR_MISSING = 17u;
    public const uint THING_DIAG_THEME_TOKEN_UNKNOWN = 18u;
    public const uint THING_DIAG_MALFORMED_RESULT = 19u;
    public const uint THING_DIAG_UNKNOWN_INVOCATION = 20u;
    public const uint THING_DIAG_RESULT_AFTER_TERMINAL = 21u;
    public const uint THING_DIAG_INVOCATION_TIMED_OUT = 22u;
    public const uint THING_DIAG_CAPTURE_UNAVAILABLE = 23u;
    public const uint THING_DIAG_CAPTURE_UNDECLARED = 24u;
    public const uint THING_DIAG_ACTIVATION_REFUSED = 25u;
    public const uint THING_DIAG_ACTIVATION_BLOCKED = 26u;
    public const uint THING_DIAG_INVALID_INTERACTION = 27u;
    public const uint THING_DIAG_DUPLICATE_SHORTCUT = 28u;

    public const uint THING_INPUT_KEY = 0u;
    public const uint THING_INPUT_TEXT = 1u;
    public const uint THING_INPUT_COMPOSE = 2u;
    public const uint THING_INPUT_POINTER_DOWN = 3u;
    public const uint THING_INPUT_POINTER_MOVE = 4u;
    public const uint THING_INPUT_POINTER_UP = 5u;
    public const uint THING_INPUT_POINTER_CANCEL = 6u;
    public const uint THING_INPUT_WHEEL = 7u;
    public const uint THING_INPUT_FOCUS = 8u;
    public const uint THING_INPUT_CURSOR_LEFT = 9u;

    public const uint THING_MOD_SHIFT = 1u;
    public const uint THING_MOD_CTRL = 2u;
    public const uint THING_MOD_ALT = 4u;
    public const uint THING_MOD_META = 8u;

    public const uint THING_BUTTON_PRIMARY = 0u;
    public const uint THING_BUTTON_SECONDARY = 1u;
    public const uint THING_BUTTON_MIDDLE = 2u;

    public const uint THING_BUTTON_MASK_PRIMARY = 1u;
    public const uint THING_BUTTON_MASK_SECONDARY = 2u;
    public const uint THING_BUTTON_MASK_MIDDLE = 4u;

    public const uint THING_WHEEL_UNITS = 0u;
    public const uint THING_WHEEL_LINES = 1u;

    public const uint THING_KEY_CHAR = 0u;
    public const uint THING_KEY_ENTER = 1u;
    public const uint THING_KEY_TAB = 2u;
    public const uint THING_KEY_BACKSPACE = 3u;
    public const uint THING_KEY_DELETE = 4u;
    public const uint THING_KEY_ESCAPE = 5u;
    public const uint THING_KEY_LEFT = 6u;
    public const uint THING_KEY_RIGHT = 7u;
    public const uint THING_KEY_UP = 8u;
    public const uint THING_KEY_DOWN = 9u;
    public const uint THING_KEY_HOME = 10u;
    public const uint THING_KEY_END = 11u;
    public const uint THING_KEY_PAGE_UP = 12u;
    public const uint THING_KEY_PAGE_DOWN = 13u;
    public const uint THING_KEY_INSERT = 14u;
    public const uint THING_KEY_F = 15u;

    private static int resolverRegistered;

    static ThingNative()
    {
        EnsureResolverRegistered();
    }

    public static void EnsureResolverRegistered()
    {
        if (Interlocked.Exchange(ref resolverRegistered, 1) != 0)
        {
            return;
        }

        NativeLibrary.SetDllImportResolver(typeof(ThingNative).Assembly, ResolveLibrary);
    }

    public static string? ResolveDllPath()
    {
        var envPath = Environment.GetEnvironmentVariable("THING_FFI_DLL");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
        {
            return envPath;
        }

        var localPath = Path.Combine(AppContext.BaseDirectory, "thing_ffi.dll");
        if (File.Exists(localPath))
        {
            return localPath;
        }

        if (File.Exists(DefaultDevDllPath))
        {
            return DefaultDevDllPath;
        }

        return null;
    }

    private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        var resolved = ResolveDllPath();
        if (resolved is not null && NativeLibrary.TryLoad(resolved, out var handle))
        {
            return handle;
        }

        return IntPtr.Zero;
    }

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint thing_ffi_abi_version();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_ffi_harfbuzz_version(byte** out_ptr, uint* out_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_ffi_shader_source(uint stage, uint kind, uint lang, byte** out_ptr, uint* out_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_ffi_ui_shader_source(uint entry_point, uint lang, byte** out_ptr, uint* out_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_create(ThingHostConfig* config, ThingHostHandle** out_host);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void thing_host_destroy(ThingHostHandle* host);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_last_error(ThingHostHandle* host, byte** out_ptr, uint* out_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_register_face(
        ThingHostHandle* host,
        byte* bytes_ptr,
        uint bytes_len,
        uint face_index,
        uint* out_face_id,
        uint* out_font_id);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_register_font_variant(
        ThingHostHandle* host,
        uint base_font_id,
        uint bold,
        uint italic,
        byte* bytes_ptr,
        uint bytes_len,
        uint face_index,
        uint* out_face_id);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_set_font_fallback(
        ThingHostHandle* host,
        ThingFallbackFont* entries_ptr,
        uint entries_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_set_theme(
        ThingHostHandle* host,
        ThingThemeColor* colors_ptr,
        uint colors_len,
        ThingThemeStyle* styles_ptr,
        uint styles_len,
        float scrollbar);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_register_schema(
        ThingHostHandle* host,
        byte* schema_ptr,
        uint schema_len,
        ThingStateMember* members_ptr,
        uint members_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_admit_contract(
        ThingHostHandle* host,
        byte* provider_ptr,
        uint provider_len,
        byte* schema_ptr,
        uint schema_len,
        byte* key_ptr,
        uint key_len,
        byte* payload_ptr,
        uint payload_len,
        byte* stored_at_ptr,
        uint stored_at_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_admit_state(
        ThingHostHandle* host,
        byte* provider_ptr,
        uint provider_len,
        byte* schema_ptr,
        uint schema_len,
        byte* key_ptr,
        uint key_len,
        byte* payload_ptr,
        uint payload_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_delete_record(
        ThingHostHandle* host,
        byte* provider_ptr,
        uint provider_len,
        byte* schema_ptr,
        uint schema_len,
        byte* key_ptr,
        uint key_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_refuse_record(
        ThingHostHandle* host,
        byte* provider_ptr,
        uint provider_len,
        byte* schema_ptr,
        uint schema_len,
        byte* key_ptr,
        uint key_len,
        byte* detail_ptr,
        uint detail_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_purge_records(
        ThingHostHandle* host,
        byte* provider_ptr,
        uint provider_len,
        byte* schema_ptr,
        uint schema_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_show_surface(
        ThingHostHandle* host,
        byte* provider_ptr,
        uint provider_len,
        byte* key_ptr,
        uint key_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_clear_surface(ThingHostHandle* host, uint purge_drafts);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_clear_focus(ThingHostHandle* host);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_reset_store(ThingHostHandle* host);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_reset_drafts(
        ThingHostHandle* host,
        byte* surface_ptr,
        uint surface_len,
        uint all_surfaces);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_push_input(ThingHostHandle* host, ThingInput* input);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_confirm(ThingHostHandle* host, uint accept, long now_ms);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_host_hints_at(
        ThingHostHandle* host,
        float x,
        float y,
        ThingHostHints* out_hints);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_wants_wheel_delta(
        ThingHostHandle* host,
        float x,
        float y,
        float dx,
        float dy,
        byte* out_wants);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_would_start_pointer_press(
        ThingHostHandle* host,
        float x,
        float y,
        uint button,
        uint fresh,
        uint* out_would);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_scroll_to(
        ThingHostHandle* host,
        byte* surface_ptr,
        uint surface_len,
        byte* node_ptr,
        uint node_len,
        float x,
        float y,
        uint* out_applied);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_set_node_transforms(
        ThingHostHandle* host,
        byte* surface_ptr,
        uint surface_len,
        ThingNodeTransform* transforms_ptr,
        uint transforms_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_clear_node_transforms(
        ThingHostHandle* host,
        byte* surface_ptr,
        uint surface_len,
        uint all_surfaces,
        ThingStrSlice* node_ids_ptr,
        uint node_ids_len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_confirming(ThingHostHandle* host, ThingConfirming* out_confirming);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_active_drag(ThingHostHandle* host, ThingActiveDrag* out_drag);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_resume(
        ThingHostHandle* host,
        byte* resume_ptr,
        uint resume_len,
        long now_ms);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_step(
        ThingHostHandle* host,
        long now_ms,
        float viewport_w,
        float viewport_h,
        float scale,
        ThingFrameView** out_frame);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int thing_host_compile_gpu(
        ThingHostHandle* host,
        ulong frame_id,
        ulong completed_frame_id,
        ThingGpuFrameView** out_gpu,
        ThingCompileError* out_err);

    public static string ReadUtf8(byte* ptr, uint len)
    {
        if (ptr == null || len == 0u)
        {
            return string.Empty;
        }

        return Encoding.UTF8.GetString(ptr, (int)len);
    }

    public static string GetLastError(ThingHostHandle* host)
    {
        if (host == null)
        {
            return string.Empty;
        }

        byte* ptr = null;
        uint len = 0u;
        return thing_host_last_error(host, &ptr, &len) == THING_OK ? ReadUtf8(ptr, len) : string.Empty;
    }

    public static string GetHarfBuzzVersion()
    {
        byte* ptr = null;
        uint len = 0u;
        var rc = thing_ffi_harfbuzz_version(&ptr, &len);
        if (rc != THING_OK)
        {
            throw new InvalidOperationException($"thing_ffi_harfbuzz_version failed with status {rc}.");
        }

        return ReadUtf8(ptr, len);
    }

    public static string GetShaderSourceUtf8(uint stage, uint kind, uint lang)
    {
        byte* ptr = null;
        uint len = 0u;
        var rc = thing_ffi_shader_source(stage, kind, lang, &ptr, &len);
        if (rc != THING_OK)
        {
            throw new InvalidOperationException($"thing_ffi_shader_source({stage}, {kind}, {lang}) failed with status {rc}.");
        }

        return ReadUtf8(ptr, len);
    }

    public static string GetUiShaderSourceUtf8(uint entryPoint, uint lang)
    {
        byte* ptr = null;
        uint len = 0u;
        var rc = thing_ffi_ui_shader_source(entryPoint, lang, &ptr, &len);
        if (rc != THING_OK)
        {
            throw new InvalidOperationException($"thing_ffi_ui_shader_source({entryPoint}, {lang}) failed with status {rc}.");
        }

        return ReadUtf8(ptr, len);
    }

    public static CursorShape MapCursorShape(uint cursorShape) =>
        cursorShape <= THING_CURSOR_NWSE_RESIZE
            ? (CursorShape)cursorShape
            : CursorShape.Default;

    public static ThingHostHintsSnapshot ToSnapshot(in ThingHostHints hints) =>
        new(
            WantsPointer: hints.wants_pointer != 0u,
            WantsWheel: hints.wants_wheel != 0u,
            WantsPointerHandler: hints.wants_pointer_handler != 0u,
            OverSurface: hints.over_surface != 0u,
            WantsKeyboard: hints.wants_keyboard != 0u,
            CursorShape: MapCursorShape(hints.cursor_shape),
            Dragging: hints.dragging != 0u,
            DragOverSurface: hints.drag_over_surface != 0u);

    public static bool TryGetActiveDrag(ThingHostHandle* host, out ThingActiveDragSnapshot drag)
    {
        if (host == null)
        {
            drag = default;
            return false;
        }

        ThingActiveDrag raw = default;
        var rc = thing_host_active_drag(host, &raw);
        if (rc != THING_OK)
        {
            throw new InvalidOperationException($"thing_host_active_drag failed (rc={rc}): {GetLastError(host)}");
        }

        var active = raw.active != 0u;
        drag = new ThingActiveDragSnapshot(
            Active: active,
            OverSurface: raw.over_surface != 0u,
            Payload: active ? ReadUtf8(raw.payload_ptr, raw.payload_len) : string.Empty,
            SourceNode: active ? ReadUtf8(raw.source_node_ptr, raw.source_node_len) : string.Empty,
            Position: new Vector2(raw.x, raw.y));
        return active;
    }
}
