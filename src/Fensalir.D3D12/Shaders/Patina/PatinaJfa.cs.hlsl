// SM 6.6 Patina periodic 1+JFA kernels: JfaInit, JfaStep.
// Mirrors patina/tex/wgsl/distance/{jfa_init,jfa_step}.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaJfaParams
{
    uint SeedOff;
    int Step;
    uint Pad0;
    uint Pad1;
};

[numthreads(8, 8, 1)]
void JfaInit(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaJfaParams p = paramsBuf.Load<PatinaJfaParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> maskTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];

    int2 pos = int2(gid.xy);
    float m = maskTex.Load(int3(pos, 0)).r;
    bool isSeed = m >= 0.5f;
    if (p.SeedOff == 1u)
    {
        isSeed = !isSeed;
    }

    float2 s = isSeed ? float2(pos) : float2(-1.0f, -1.0f);
    outDst[pos] = float4(s, 0.0f, 0.0f);
}

[numthreads(8, 8, 1)]
void JfaStep(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaJfaParams p = paramsBuf.Load<PatinaJfaParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];

    int2 n = int2(ctx.Size);
    int2 pos = int2(gid.xy);
    int best = 2147483647;
    float2 bs = float2(-1.0f, -1.0f);
    for (int dy = -1; dy <= 1; dy++)
    {
        for (int dx = -1; dx <= 1; dx++)
        {
            float2 c = load_wrapped(srcTex, pos + int2(dx, dy) * p.Step, n).xy;
            if (c.x >= 0.0f)
            {
                int d2 = seed_d2(pos, int2(c), n);
                if (d2 < best)
                {
                    best = d2;
                    bs = c;
                }
            }
        }
    }

    outDst[pos] = float4(bs, 0.0f, 0.0f);
}
