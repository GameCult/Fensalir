// SM 6.6 Patina ramp kernel: gray -> linear RGB colour via gradient stops table.
// Mirrors patina/tex/wgsl/colour/ramp.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaRampParams
{
    uint Interpolation; // 0=linear, 1=smooth, 2=constant
    uint StopCount;
    uint HasConstX;
    float ConstX;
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
    PatinaRampParams p = paramsBuf.Load<PatinaRampParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    float v;
    if (p.HasConstX != 0u)
    {
        v = p.ConstX;
    }
    else
    {
        Texture2D<float4> xTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        v = xTex.Load(int3(pos, 0)).r;
    }

    StructuredBuffer<float4> table = ResourceDescriptorHeap[gRoot.TableSrv];
    uint n = p.StopCount;
    if (n == 0u)
    {
        uint stride = 0u;
        table.GetDimensions(n, stride);
    }

    float3 c = float3(0.0f, 0.0f, 0.0f);
    if (n > 0u)
    {
        c = table[0u].yzw;
        if (v >= table[n - 1u].x)
        {
            c = table[n - 1u].yzw;
        }
        else if (v > table[0u].x)
        {
            uint idx = 0u;
            for (uint k = 1u; k < n; k++)
            {
                if (v >= table[k].x)
                {
                    idx = k;
                }
            }
            float4 s0 = table[idx];
            float4 s1 = table[idx + 1u];
            float t = clamp((v - s0.x) / max(s1.x - s0.x, 1e-6f), 0.0f, 1.0f);
            if (p.Interpolation == 1u)
            {
                t = t * t * (3.0f - 2.0f * t);
            }
            else if (p.Interpolation == 2u)
            {
                t = 0.0f;
            }
            c = s0.yzw * (1.0f - t) + s1.yzw * t;
        }
    }

    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav0];
    outTex[pos] = float4(c, 1.0f);
}
