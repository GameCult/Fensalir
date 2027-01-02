// SM 6.6 Patina curvature & cavity combine kernels.
// Mirrors patina/tex/wgsl/height/{curvature_combine,cavity_combine}.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaCurvatureCavityParams
{
    float Strength;
    float ConstH;
    uint HasConstH;
    uint Pad0;
};

[numthreads(8, 8, 1)]
void CurvatureCombine(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaCurvatureCavityParams p = paramsBuf.Load<PatinaCurvatureCavityParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> b0Tex = ResourceDescriptorHeap[gRoot.InputSrv1];
    Texture2D<float4> b1Tex = ResourceDescriptorHeap[gRoot.InputSrv2];
    Texture2D<float4> b2Tex = ResourceDescriptorHeap[gRoot.InputSrv3];
    RWTexture2D<float4> outConvex = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outConcave = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outSigned = ResourceDescriptorHeap[gRoot.OutputUav2];

    int2 pos = int2(gid.xy);
    float hv = p.ConstH;
    if (p.HasConstH == 0u)
    {
        Texture2D<float4> hTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        hv = hTex.Load(int3(pos, 0)).r;
    }

    float d = ((hv - b0Tex.Load(int3(pos, 0)).r)
             + (hv - b1Tex.Load(int3(pos, 0)).r) * 2.0f
             + (hv - b2Tex.Load(int3(pos, 0)).r) * 4.0f) * (1.0f / 3.0f);
    float k = p.Strength * d;
    outConvex[pos] = gray4(clamp(k, 0.0f, 1.0f));
    outConcave[pos] = gray4(clamp(-k, 0.0f, 1.0f));
    outSigned[pos] = gray4(clamp(0.5f + 0.5f * k, 0.0f, 1.0f));
}

[numthreads(8, 8, 1)]
void CavityCombine(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaCurvatureCavityParams p = paramsBuf.Load<PatinaCurvatureCavityParams>(gRoot.ParamsByteOffset);

    Texture2D<float4> bTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];

    int2 pos = int2(gid.xy);
    float hv = p.ConstH;
    if (p.HasConstH == 0u)
    {
        Texture2D<float4> hTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        hv = hTex.Load(int3(pos, 0)).r;
    }

    float c = max(bTex.Load(int3(pos, 0)).r - hv, 0.0f);
    outDst[pos] = gray4(clamp(1.0f - p.Strength * c, 0.0f, 1.0f));
}
