// SM 6.6 Bindless Shadow Cascade Alpha-Mask Pixel Shader
// Discards pixels below material AlphaCutoff when AlphaMode == 1 (MASK).

#include "ShadowCommon.hlsl"

void main(ShadowVsOut input)
{
    StructuredBuffer<PbrMaterial> materials = ResourceDescriptorHeap[gShadowRoot.MaterialSrv];
    PbrMaterial mat = materials[input.MaterialIndex];

    if (mat.AlphaMode == 1u)
    {
        float alpha = mat.BaseColorFactor.a;
        if (mat.BaseColorSrv != INVALID_BINDLESS)
        {
            Texture2D<float4> baseTex = ResourceDescriptorHeap[NonUniformResourceIndex(mat.BaseColorSrv)];
            SamplerState smp = SamplerDescriptorHeap[gShadowRoot.SamplerIdx];
            alpha *= baseTex.Sample(smp, input.Uv).a;
        }

        if (alpha < mat.AlphaCutoff)
        {
            discard;
        }
    }
}
