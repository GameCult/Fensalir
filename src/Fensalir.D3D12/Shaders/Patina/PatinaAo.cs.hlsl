// SM 6.6 Patina ao kernel: 8-direction horizon-search ambient occlusion using host horizon table.
// Table rows: float4(ox, oy, distance, 0) in texels, direction-major (8 * Steps rows).
// Mirrors patina/tex/wgsl/height/ao.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaAoParams
{
    float Relief;
    uint Steps;
    uint HasConstHeight;
    uint Pad0;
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
    PatinaAoParams p = paramsBuf.Load<PatinaAoParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav0];

    if (p.HasConstHeight != 0u)
    {
        outTex[pos] = gray4(1.0f);
        return;
    }

    Texture2D<float4> hTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    StructuredBuffer<float4> table = ResourceDescriptorHeap[gRoot.TableSrv];

    int2 n = int2(ctx.Size);
    float h0 = hTex.Load(int3(pos, 0)).r;
    float hs = p.Relief * float(ctx.Size.x);
    uint steps = p.Steps;
    if (steps == 0u)
    {
        uint totalRows = 0u;
        uint stride = 0u;
        table.GetDimensions(totalRows, stride);
        steps = totalRows / 8u;
    }

    float occ = 0.0f;
    for (uint d = 0u; d < 8u; d++)
    {
        float mt = 0.0f;
        for (uint j = 0u; j < steps; j++)
        {
            float4 e = table[d * steps + j];
            float s = sample_off(hTex, pos, e.xy, n).r;
            mt = max(mt, (s - h0) * hs / e.z);
        }
        occ = occ + (mt * mt) / (1.0f + mt * mt);
    }

    outTex[pos] = gray4(1.0f - occ / 8.0f);
}
