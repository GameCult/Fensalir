// SM 6.6 Patina stack_occlude kernel: a * (1 - clamp(b, 0, 1)).
// Mirrors patina/tex/wgsl/stack/stack_occlude.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaStackOccludeParams
{
    uint HasConstA;
    uint HasConstB;
    float ConstA;
    float ConstB;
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
    PatinaStackOccludeParams p = paramsBuf.Load<PatinaStackOccludeParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    float va;
    if (p.HasConstA != 0u)
    {
        va = p.ConstA;
    }
    else
    {
        Texture2D<float4> aTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        va = aTex.Load(int3(pos, 0)).r;
    }

    float vbRaw;
    if (p.HasConstB != 0u)
    {
        vbRaw = p.ConstB;
    }
    else
    {
        Texture2D<float4> bTex = ResourceDescriptorHeap[gRoot.InputSrv1];
        vbRaw = bTex.Load(int3(pos, 0)).r;
    }

    float vb = clamp(vbRaw, 0.0f, 1.0f);
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    outTex[pos] = gray4(va * (1.0f - vb));
}
