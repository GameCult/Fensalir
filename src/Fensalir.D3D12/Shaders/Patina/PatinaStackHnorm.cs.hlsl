// SM 6.6 Patina stack_hnorm kernels: hist_minmax, hist_minmax_reduce, stack_hnorm.
// Mirrors patina/tex/wgsl/{tone/hist_minmax,tone/hist_minmax_reduce,stack/stack_hnorm}.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaHistMinMaxParams
{
    uint SrcChannels; // 1=Gray, 3=Color
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

struct PatinaStackHnormParams
{
    uint HasConstH;
    float ConstH;
    uint Pad0;
    uint Pad1;
};

[numthreads(8, 8, 1)]
void HistMinMax(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaHistMinMaxParams p = paramsBuf.Load<PatinaHistMinMaxParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    int2 n = patina_tex_dims(srcTex);
    int2 basePos = int2(gid.xy) * 16;
    float lo = 3.4e38f;
    float hi = -3.4e38f;

    for (int j = 0; j < 16; j++)
    {
        for (int i = 0; i < 16; i++)
        {
            int2 q = basePos + int2(i, j);
            if (q.x < n.x && q.y < n.y)
            {
                float4 v = srcTex.Load(int3(q, 0));
                if (p.SrcChannels >= 1u)
                {
                    lo = min(lo, v.r);
                    hi = max(hi, v.r);
                }
                if (p.SrcChannels >= 2u)
                {
                    lo = min(lo, v.g);
                    hi = max(hi, v.g);
                }
                if (p.SrcChannels >= 3u)
                {
                    lo = min(lo, v.b);
                    hi = max(hi, v.b);
                }
            }
        }
    }

    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    dstTex[int2(gid.xy)] = float4(lo, hi, 0.0f, 0.0f);
}

[numthreads(8, 8, 1)]
void HistMinMaxReduce(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    int2 n = patina_tex_dims(srcTex);
    float lo = 3.4e38f;
    float hi = -3.4e38f;

    for (int j = 0; j < 2; j++)
    {
        for (int i = 0; i < 2; i++)
        {
            int2 q = int2(gid.xy) * 2 + int2(i, j);
            if (q.x < n.x && q.y < n.y)
            {
                float4 v = srcTex.Load(int3(q, 0));
                lo = min(lo, v.x);
                hi = max(hi, v.y);
            }
        }
    }

    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    dstTex[int2(gid.xy)] = float4(lo, hi, 0.0f, 0.0f);
}

[numthreads(8, 8, 1)]
void StackHnorm(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaStackHnormParams p = paramsBuf.Load<PatinaStackHnormParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    Texture2D<float4> mmTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    float2 r = mmTex.Load(int3(0, 0, 0)).xy;
    float d = r.y - r.x;

    float hVal;
    if (p.HasConstH != 0u)
    {
        hVal = p.ConstH;
    }
    else
    {
        Texture2D<float4> hTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        hVal = hTex.Load(int3(pos, 0)).r;
    }

    float v = 0.0f;
    if (d > 0.0f)
    {
        v = clamp((hVal - r.x) / d, 0.0f, 1.0f);
    }

    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    dstTex[pos] = gray4(v);
}
