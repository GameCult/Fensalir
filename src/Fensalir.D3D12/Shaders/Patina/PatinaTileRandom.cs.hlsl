// SM 6.6 Patina tile_random kernel: per-id deterministic random value and linear color.
// Mirrors patina/tex/wgsl/id/tile_random.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaTileRandomParams
{
    uint Seed;
    uint IsIdField; // 1 = R32_UInt Id texture, 0 = R32_Float Gray id in [0, 1)
    uint HasConstId;
    float ConstGrayId;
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
    PatinaTileRandomParams p = paramsBuf.Load<PatinaTileRandomParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    uint k;
    if (p.HasConstId != 0u)
    {
        k = uint(clamp(p.ConstGrayId, 0.0f, 1.0f) * 16777216.0f);
    }
    else if (p.IsIdField != 0u)
    {
        Texture2D<uint> idTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        k = idTex.Load(int3(pos, 0));
    }
    else
    {
        Texture2D<float4> grayTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        k = uint(clamp(grayTex.Load(int3(pos, 0)).r, 0.0f, 1.0f) * 16777216.0f);
    }

    uint s = hash_seed(ctx.Seed, p.Seed);
    float value = u01(hash3(s, k, 0u, 0u));
    float r = u01(hash3(s, k, 1u, 0u));
    float g = u01(hash3(s, k, 2u, 0u));
    float b = u01(hash3(s, k, 3u, 0u));

    RWTexture2D<float4> outValue = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outColor = ResourceDescriptorHeap[gRoot.OutputUav1];
    outValue[pos] = gray4(value);
    outColor[pos] = float4(r, g, b, 1.0f);
}
