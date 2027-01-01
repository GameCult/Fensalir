// SM 6.6 Patina tone & colour mix kernels: smoothstep, levels, mix.
// Mirrors patina/tex/wgsl/{tone/smoothstep,tone/levels,colour/mix}.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaSmoothstepParams
{
    float Lo;
    float Hi;
    uint Channels; // 1=Gray, 3=Color
    uint HasConstX;
    float4 ConstX;
};

struct PatinaLevelsParams
{
    float InLo;
    float InHi;
    float Gamma;
    float OutLo;
    float OutHi;
    uint Channels; // 1=Gray, 3=Color
    uint HasConstX;
    uint Pad0;
    float4 ConstX;
};

struct PatinaMixParams
{
    uint OutChannels; // 1=Gray, 3=Color
    uint InputAChannels;
    uint InputBChannels;
    uint HasConstA;
    uint HasConstB;
    uint HasConstT;
    float ConstT;
    float Pad0;
    float4 ConstA;
    float4 ConstB;
};

float PatinaEvalSmoothstep1(float v, float lo, float hi)
{
    float d = hi - lo;
    float denom = (d < 0.0f) ? min(d, -1e-6f) : max(d, 1e-6f);
    float t = clamp((v - lo) / denom, 0.0f, 1.0f);
    return t * t * (3.0f - 2.0f * t);
}

float PatinaEvalLevels1(float v, float inLo, float inHi, float gamma, float outLo, float outHi)
{
    float d = max(inHi - inLo, 1e-6f);
    float t = clamp((v - inLo) / d, 0.0f, 1.0f);
    float c = (t > 0.0f) ? pow(t, 1.0f / gamma) : 0.0f;
    return outLo + (outHi - outLo) * c;
}

float4 PatinaFetchMixInput(uint srvIdx, uint hasConst, float4 constVal, uint srcCh, uint dstCh, int2 pos)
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
void SmoothstepMain(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaSmoothstepParams p = paramsBuf.Load<PatinaSmoothstepParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    float4 v;
    if (p.HasConstX != 0u)
    {
        v = p.ConstX;
    }
    else
    {
        Texture2D<float4> xTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        v = xTex.Load(int3(pos, 0));
    }

    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    if (p.Channels == 1u)
    {
        outTex[pos] = gray4(PatinaEvalSmoothstep1(v.r, p.Lo, p.Hi));
    }
    else
    {
        outTex[pos] = float4(
            PatinaEvalSmoothstep1(v.r, p.Lo, p.Hi),
            PatinaEvalSmoothstep1(v.g, p.Lo, p.Hi),
            PatinaEvalSmoothstep1(v.b, p.Lo, p.Hi),
            1.0f);
    }
}

[numthreads(8, 8, 1)]
void LevelsMain(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaLevelsParams p = paramsBuf.Load<PatinaLevelsParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    float4 v;
    if (p.HasConstX != 0u)
    {
        v = p.ConstX;
    }
    else
    {
        Texture2D<float4> xTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        v = xTex.Load(int3(pos, 0));
    }

    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    if (p.Channels == 1u)
    {
        outTex[pos] = gray4(PatinaEvalLevels1(v.r, p.InLo, p.InHi, p.Gamma, p.OutLo, p.OutHi));
    }
    else
    {
        outTex[pos] = float4(
            PatinaEvalLevels1(v.r, p.InLo, p.InHi, p.Gamma, p.OutLo, p.OutHi),
            PatinaEvalLevels1(v.g, p.InLo, p.InHi, p.Gamma, p.OutLo, p.OutHi),
            PatinaEvalLevels1(v.b, p.InLo, p.InHi, p.Gamma, p.OutLo, p.OutHi),
            1.0f);
    }
}

[numthreads(8, 8, 1)]
void MixMain(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaMixParams p = paramsBuf.Load<PatinaMixParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    float4 a = PatinaFetchMixInput(gRoot.InputSrv0, p.HasConstA, p.ConstA, p.InputAChannels, p.OutChannels, pos);
    float4 b = PatinaFetchMixInput(gRoot.InputSrv1, p.HasConstB, p.ConstB, p.InputBChannels, p.OutChannels, pos);

    float t;
    if (p.HasConstT != 0u)
    {
        t = p.ConstT;
    }
    else
    {
        Texture2D<float4> tTex = ResourceDescriptorHeap[gRoot.InputSrv2];
        t = tTex.Load(int3(pos, 0)).r;
    }

    float4 mixed = a * (1.0f - t) + b * t;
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
