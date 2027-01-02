// SM 6.6 Patina @pixel kernel: own_slate_lauzes_0915be00325e.
// Exact port of embedded WGSL in building_07_slate_roof_lauzes.ir.json.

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
    RWTexture2D<float4> outEdge = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outCleavage = ResourceDescriptorHeap[gRoot.OutputUav4];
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
    float v_row_w = v_row - (ny * floor(v_row / ny));
    float v_stagger = (px_mod(v_row_w, 2.0f) == 1.0f) ? (0.5f * v_cw) : 0.0f;
    float v_sx = v_x + v_stagger;
    float v_col = floor(v_sx / v_cw);
    float v_col_w = v_col - (nx * floor(v_col / nx));
    float v_tid = ((v_row_w * nx) + v_col_w) + 1.0f;
    float v_lx = (v_sx - (v_col * v_cw)) / v_cw;
    float v_ly = (v_y - (v_row * v_ch)) / v_ch;
    float v_jit_y = (0.08f * (px_rnd(v_tid, 1.0f, 1301.0f) - 0.5f)) + (0.035f * px_fbm(v_x, v_y, 2.5f, 2.5f, 1310.0f + v_tid, 4.0f, 0.5f));
    float v_ly_eff = clamp(v_ly + v_jit_y, 0.0f, 1.05f);
    float v_side_e = (min(v_lx, 1.0f - v_lx) - (0.018f * (0.4f + (0.8f * px_rnd(v_tid, 2.0f, 1301.0f)))))
                   + (0.016f * px_fbm(v_x, v_y, 1.8f, 4.0f, 1320.0f + v_tid, 4.0f, 0.5f));
    float v_gap_m = 1.0f - px_smoothstep(v_side_e, 0.0f, 0.042f);
    float v_lap_m = 1.0f - px_smoothstep(v_ly, 0.0f, 0.14f + (0.03f * px_fbm(v_x, v_y, 3.0f, 2.0f, 1330.0f, 3.0f, 0.5f)));
    float v_butt_d = px_smoothstep(1.02f - v_ly_eff, 0.0f, 0.1f);
    float v_n1 = px_fbm(v_lx * v_cw, v_ly * v_ch, 5.5f, 10.0f, 1340.0f + v_tid, 5.0f, 0.62f);
    float v_step_plate = px_smoothstep(v_n1, -0.15f, 0.18f);
    float v_striation = px_fbm(v_lx * v_cw, v_ly * v_ch, 1.8f, 18.0f, 1350.0f + v_tid, 4.0f, 0.65f);
    float v_tilt = (px_rnd(v_tid, 3.0f, 1301.0f) - 0.5f) * 0.12f;
    float v_lift = (px_rnd(v_tid, 4.0f, 1301.0f) - 0.5f) * 0.12f;
    float v_h = (((((0.58f * v_ly_eff) + (0.2f * v_step_plate)) + (0.08f * v_striation)) + (v_tilt * (v_lx - 0.5f))) + v_lift) * v_butt_d;
    v_h = v_h - ((0.3f * v_gap_m) + (0.16f * v_lap_m));
    float v_t_val = (0.86f + (0.28f * v_striation)) + (0.14f * (v_step_plate - 0.5f));

    outHeight[at] = gray4(v_h);
    outId[at] = uint4(uint(max(v_tid, 0.0f)), 0u, 0u, 0u);
    outLap[at] = gray4(v_lap_m);
    outEdge[at] = gray4(v_gap_m);
    outCleavage[at] = gray4(v_step_plate);
    outTone[at] = gray4(v_t_val);
}
