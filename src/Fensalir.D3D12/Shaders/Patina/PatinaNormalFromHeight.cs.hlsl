// SM 6.6 Patina normal_from_height kernel: tangent-space [0,1] encoded normal from height field.
// Convention: 0 = OpenGl (+Y up), 1 = DirectX (+Y down).
// Mirrors patina/tex/wgsl/height/normal_from_height.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaNormalFromHeightParams
{
    float Relief;
    uint Convention; // 0=gl (+Y up), 1=dx (+Y down)
    float Aspect;
    uint HasConstHeight;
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
    PatinaNormalFromHeightParams p = paramsBuf.Load<PatinaNormalFromHeightParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav0];

    if (p.HasConstHeight != 0u)
    {
        outTex[pos] = float4(0.5f, 0.5f, 1.0f, 1.0f);
        return;
    }

    Texture2D<float4> hTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    int2 n = int2(ctx.Size);
    float2 g = height_slope(hTex, pos, n);
    float size = float(ctx.Size.x);
    float aspect = (p.Aspect > 1e-6f) ? p.Aspect : 1.0f;
    float dhdu = g.x * size;
    float dhdv = -g.y * size / aspect;
    float r = p.Relief;
    float3 v = float3(-r * dhdu, -r * dhdv, 1.0f);
    float lenSq = dot(v, v);
    v = (isfinite(lenSq) && lenSq >= 1e-12f) ? (v * rsqrt(lenSq)) : float3(0.0f, 0.0f, 1.0f);
    if (p.Convention == 1u)
    {
        v.y = -v.y;
    }

    outTex[pos] = float4(v * 0.5f + 0.5f, 1.0f);
}
