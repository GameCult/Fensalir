// SM 6.6 Patina @pixel kernel: own_clay_tiles_93b1117cbfc8.
// Exact port of embedded WGSL in building_06_clay_roof_tiles.ir.json.

#include "PatinaPixelLib.hlsl"

struct PatinaOwnParams
{
    uint Seed;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaOwnParams p = paramsBuf.Load<PatinaOwnParams>(gRoot.ParamsByteOffset);
    StructuredBuffer<float> table = ResourceDescriptorHeap[gRoot.TableSrv];

    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<uint4> outId = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outLap = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outFlute = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outSeam = ResourceDescriptorHeap[gRoot.OutputUav4];
    RWTexture2D<float4> outTone = ResourceDescriptorHeap[gRoot.OutputUav5];

    int2 at = int2(gid.xy);
    px_units = max(table[0], 1e-4f);
    px_zero = table[1];
    px_texel = px_units / float(ctx.Size.x);
    px_tall = px_texel * float(ctx.Size.y);
    px_seed = hash_seed(ctx.Seed, p.Seed);

    float v_x = (float(gid.x) + 0.5f) * px_texel;
    float v_y = (float(gid.y) + 0.5f) * px_texel;

    float nx = max(table[2], 1e-4f);
    float ny = max(table[3], 1e-4f);
    float v_cw = max(px_units / nx, 1e-4f);
    float v_ch = max(px_tall / ny, 1e-4f);
    float v_row = floor(v_y / v_ch);
    float v_sx = v_x + ((0.35f * (px_rnd(v_row, 1.0f, 1201.0f) - 0.5f)) * v_cw);
    float v_col = floor(v_sx / v_cw);
    float v_col_w = v_col - (nx * floor(v_col / nx));
    float v_row_w = v_row - (ny * floor(v_row / ny));
    float v_tid = ((v_row_w * nx) + v_col_w) + 1.0f;
    float v_lx = (v_sx - (v_col * v_cw)) / v_cw;
    float v_ly = (v_y - (v_row * v_ch)) / v_ch;
    float v_tilt_x = (px_rnd(v_tid, 2.0f, 1202.0f) - 0.5f) * 0.14f;
    float v_tilt_y = (px_rnd(v_tid, 3.0f, 1202.0f) - 0.5f) * 0.1f;
    float v_lift = (px_rnd(v_tid, 4.0f, 1202.0f) - 0.5f) * 0.16f;
    float v_roll = (0.52f * sin((v_lx * 6.2831853f) - 1.1f)) + (0.2f * cos(v_lx * 12.56637f));
    float v_side_e = min(v_lx, 1.0f - v_lx);
    float v_seam_m = 1.0f - px_smoothstep(v_side_e, 0.015f, 0.065f);
    float v_butt_n = 0.03f * px_fbm(v_x, v_y, 2.2f, 2.2f, 1210.0f + v_tid, 4.0f, 0.5f);
    float v_butt_d = (1.0f - v_ly) + v_butt_n;
    float v_nose = px_smoothstep(v_butt_d, 0.0f, 0.11f);
    float v_lap_m = 1.0f - px_smoothstep(v_ly, 0.0f, 0.18f + (0.04f * px_fbm(v_x, v_y, 3.0f, 3.0f, 1220.0f, 3.0f, 0.5f)));
    float v_h = (((((0.5f * v_ly) + (0.36f * v_roll)) + v_lift) + (v_tilt_x * (v_lx - 0.5f))) + (v_tilt_y * (v_ly - 0.5f))) * v_nose;
    v_h = v_h - ((0.32f * v_seam_m) + (0.18f * v_lap_m));
    v_h = v_h + (0.08f * px_fbm(v_x, v_y, 4.5f, 4.5f, 1230.0f + v_tid, 4.0f, 0.5f));
    float v_flute = clamp(0.5f + (0.5f * v_roll), 0.0f, 1.0f);
    float v_t_val = 0.88f + (0.24f * px_fbm(v_x, v_y, 6.0f, 6.0f, 1240.0f + v_tid, 4.0f, 0.5f));

    outHeight[at] = gray4(v_h);
    outId[at] = uint4(uint(max(v_tid, 0.0f)), 0u, 0u, 0u);
    outLap[at] = gray4(v_lap_m);
    outFlute[at] = gray4(v_flute);
    outSeam[at] = gray4(v_seam_m);
    outTone[at] = gray4(v_t_val);
}
