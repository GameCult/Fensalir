// SM 6.6 Patina core math & constant kernels:
// Op: 0=const_gray, 1=const_color, 2=add, 3=sub, 4=mul, 5=div, 6=neg, 7=min, 8=max, 9=abs, 10=clamp, 11=split_vec2.
// Supports Gray (1ch), Vec2 (2ch), Color (3ch), Vec3 (3ch) and inline folded constant inputs.

#include "PatinaCommon.hlsl"

struct PatinaMathParams
{
    uint Op;
    uint OutChannels;   // 1=Gray, 2=Vec2, 3=Color, 4=Vec3
    uint InputAChannels;
    uint InputBChannels;
    uint HasConstA;
    uint HasConstB;
    float Lo;
    float Hi;
    float4 ConstA;
    float4 ConstB;
};

float4 PatinaWidenInput(float4 raw, uint srcCh, uint dstCh)
{
    if (srcCh == 1u && dstCh > 1u)
    {
        return (dstCh == 2u) ? float4(raw.r, raw.r, 0.0f, 0.0f) : float4(raw.r, raw.r, raw.r, 1.0f);
    }
    return raw;
}

float4 PatinaFetchMathInput(uint srvIdx, uint hasConst, float4 constVal, uint srcCh, uint dstCh, int2 p)
{
    float4 raw;
    if (hasConst != 0u)
    {
        raw = constVal;
    }
    else
    {
        Texture2D<float4> tex = ResourceDescriptorHeap[srvIdx];
        raw = tex.Load(int3(p, 0));
    }
    return PatinaWidenInput(raw, srcCh, dstCh);
}

void PatinaStoreOutput(RWTexture2D<float4> dstTex, int2 p, float4 v, uint outCh)
{
    if (outCh == 1u)
    {
        dstTex[p] = gray4(v.r);
    }
    else if (outCh == 2u)
    {
        dstTex[p] = float4(v.rg, 0.0f, 0.0f);
    }
    else if (outCh == 3u)
    {
        dstTex[p] = float4(v.rgb, 1.0f);
    }
    else
    {
        dstTex[p] = float4(v.xyz, 0.0f);
    }
}

float4 PatinaSafeDiv(float4 b)
{
    float4 tiny = select(b < 0.0f, float4(-1e-6f, -1e-6f, -1e-6f, -1e-6f), float4(1e-6f, 1e-6f, 1e-6f, 1e-6f));
    return select(abs(b) < 1e-6f, tiny, b);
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
    PatinaMathParams p = paramsBuf.Load<PatinaMathParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    RWTexture2D<float4> out0 = ResourceDescriptorHeap[gRoot.OutputUav0];

    if (p.Op == 0u) // const_gray
    {
        out0[pos] = gray4(p.ConstA.r);
        return;
    }
    if (p.Op == 1u) // const_color
    {
        out0[pos] = float4(p.ConstA.rgb, 1.0f);
        return;
    }
    if (p.Op == 11u) // split_vec2
    {
        float4 v = PatinaFetchMathInput(gRoot.InputSrv0, p.HasConstA, p.ConstA, 2u, 2u, pos);
        RWTexture2D<float4> out1 = ResourceDescriptorHeap[gRoot.OutputUav1];
        out0[pos] = gray4(v.r);
        out1[pos] = gray4(v.g);
        return;
    }

    float4 a = PatinaFetchMathInput(gRoot.InputSrv0, p.HasConstA, p.ConstA, p.InputAChannels, p.OutChannels, pos);
    float4 result = a;

    if (p.Op == 2u) // add
    {
        float4 b = PatinaFetchMathInput(gRoot.InputSrv1, p.HasConstB, p.ConstB, p.InputBChannels, p.OutChannels, pos);
        result = a + b;
    }
    else if (p.Op == 3u) // sub
    {
        float4 b = PatinaFetchMathInput(gRoot.InputSrv1, p.HasConstB, p.ConstB, p.InputBChannels, p.OutChannels, pos);
        result = a - b;
    }
    else if (p.Op == 4u) // mul
    {
        float4 b = PatinaFetchMathInput(gRoot.InputSrv1, p.HasConstB, p.ConstB, p.InputBChannels, p.OutChannels, pos);
        result = a * b;
    }
    else if (p.Op == 5u) // div
    {
        float4 b = PatinaFetchMathInput(gRoot.InputSrv1, p.HasConstB, p.ConstB, p.InputBChannels, p.OutChannels, pos);
        result = a / PatinaSafeDiv(b);
    }
    else if (p.Op == 6u) // neg
    {
        result = -a;
    }
    else if (p.Op == 7u) // min
    {
        float4 b = PatinaFetchMathInput(gRoot.InputSrv1, p.HasConstB, p.ConstB, p.InputBChannels, p.OutChannels, pos);
        result = min(a, b);
    }
    else if (p.Op == 8u) // max
    {
        float4 b = PatinaFetchMathInput(gRoot.InputSrv1, p.HasConstB, p.ConstB, p.InputBChannels, p.OutChannels, pos);
        result = max(a, b);
    }
    else if (p.Op == 9u) // abs
    {
        result = abs(a);
    }
    else if (p.Op == 10u) // clamp
    {
        result = min(max(a, float4(p.Lo, p.Lo, p.Lo, p.Lo)), float4(p.Hi, p.Hi, p.Hi, p.Hi));
    }

    PatinaStoreOutput(out0, pos, result, p.OutChannels);
}
