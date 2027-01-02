// SM 6.6 Patina blur kernels: BlurAxis, BlurDown, BlurUp.
// Mirrors patina/tex/wgsl/filter/{blur_axis,blur_down,blur_up}.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaBlurParams
{
    int2 Axis;
    int Radius;
    int Factor;
    uint OutChannels; // 1=Gray, 3=Color, 4=Color+Alpha
    uint HasConstSrc;
    float2 Pad0;
    float4 ConstSrc;
};

void PatinaBlurStoreDst(RWTexture2D<float4> dstTex, int2 pos, float4 v, uint outCh)
{
    if (outCh == 1u)
    {
        dstTex[pos] = gray4(v.r);
    }
    else if (outCh == 4u)
    {
        dstTex[pos] = v;
    }
    else
    {
        dstTex[pos] = float4(v.rgb, 1.0f);
    }
}

[numthreads(8, 8, 1)]
void BlurAxis(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaBlurParams p = paramsBuf.Load<PatinaBlurParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];

    if (p.HasConstSrc != 0u)
    {
        PatinaBlurStoreDst(dstTex, pos, p.ConstSrc, p.OutChannels);
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    StructuredBuffer<float> table = ResourceDescriptorHeap[gRoot.TableSrv];
    int2 n = int2(ctx.Size);

    float4 acc = float4(0.0f, 0.0f, 0.0f, 0.0f);
    for (int k = -p.Radius; k <= p.Radius; k++)
    {
        int2 q = wrap_coord2_p2(pos + p.Axis * k, n);
        acc = acc + table[uint(k + p.Radius)] * srcTex.Load(int3(q, 0));
    }

    PatinaBlurStoreDst(dstTex, pos, acc, p.OutChannels);
}

[numthreads(8, 8, 1)]
void BlurDown(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaBlurParams p = paramsBuf.Load<PatinaBlurParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];

    if (p.HasConstSrc != 0u)
    {
        PatinaBlurStoreDst(dstTex, pos, p.ConstSrc, p.OutChannels);
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    int f = max(p.Factor, 1);
    int2 basePos = pos * f;

    float4 acc = float4(0.0f, 0.0f, 0.0f, 0.0f);
    for (int j = 0; j < f; j++)
    {
        for (int i = 0; i < f; i++)
        {
            acc = acc + srcTex.Load(int3(basePos + int2(i, j), 0));
        }
    }

    PatinaBlurStoreDst(dstTex, pos, acc * (1.0f / float(f * f)), p.OutChannels);
}

[numthreads(8, 8, 1)]
void BlurUp(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaBlurParams p = paramsBuf.Load<PatinaBlurParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];

    if (p.HasConstSrc != 0u)
    {
        PatinaBlurStoreDst(dstTex, pos, p.ConstSrc, p.OutChannels);
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    float2 uv = texel_uv(gid.xy, ctx.Size);
    PatinaBlurStoreDst(dstTex, pos, bilinear_wrap(srcTex, uv), p.OutChannels);
}
