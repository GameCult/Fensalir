// SM 6.6 Patina stack_mix kernel: blends one layer channel over the stack (normal / multiply).
// Mirrors patina/tex/wgsl/stack/stack_mix.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaStackMixParams
{
    float Weight;
    uint Mode; // 0=normal, 1=multiply
    uint OutChannels; // 1=Gray, 3=Color
    uint BelowChannels;
    uint TopChannels;
    uint HasConstBelow;
    uint HasConstTop;
    uint HasConstAlpha;
    float4 ConstBelow;
    float4 ConstTop;
    float ConstAlpha;
    float Pad0;
    float Pad1;
    float Pad2;
};

float4 PatinaFetchStackMixInput(uint srvIdx, uint hasConst, float4 constVal, uint srcCh, uint dstCh, int2 pos)
{
    float4 v;
    if (hasConst != 0u)
    {
        v = constVal;
    }
    else
    {
        Texture2D<float4> tex = ResourceDescriptorHeap[srvIdx];
        v = tex.Load(int3(pos, 0));
    }
    if (srcCh == 1u && dstCh > 1u)
    {
        return float4(v.r, v.r, v.r, 1.0f);
    }
    return v;
}

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaStackMixParams p = paramsBuf.Load<PatinaStackMixParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    float4 b = PatinaFetchStackMixInput(gRoot.InputSrv0, p.HasConstBelow, p.ConstBelow, p.BelowChannels, p.OutChannels, pos);
    float4 t = PatinaFetchStackMixInput(gRoot.InputSrv1, p.HasConstTop, p.ConstTop, p.TopChannels, p.OutChannels, pos);
    if (p.Mode == 1u)
    {
        t = b * t;
    }

    float aVal;
    if (p.HasConstAlpha != 0u)
    {
        aVal = p.ConstAlpha;
    }
    else
    {
        Texture2D<float4> alphaTex = ResourceDescriptorHeap[gRoot.InputSrv2];
        aVal = alphaTex.Load(int3(pos, 0)).r;
    }
    float a = aVal * p.Weight;

    float4 mixed = b + a * (t - b);
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    if (p.OutChannels == 1u)
    {
        outTex[pos] = gray4(mixed.r);
    }
    else
    {
        outTex[pos] = float4(mixed.rgb, 1.0f);
    }
}
