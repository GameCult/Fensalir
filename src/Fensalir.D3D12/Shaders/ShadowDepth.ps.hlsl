// SM 6.6 Bindless Shadow Cascade Alpha-Mask Pixel Shader
// Discards pixels below material AlphaCutoff when AlphaMode == 1 (MASK).

static const uint INVALID_BINDLESS = 0xffffffffu;

struct ShadowRootConstants
{
    row_major float4x4 LightViewProj;
    uint VertexSrv;
    uint IndexSrv;
    uint MaterialSrv;
    uint InstanceSrv;
    uint SamplerIdx;
    uint FirstIndex;
    uint BaseInstance;
    uint ActiveVerse;
};

ConstantBuffer<ShadowRootConstants> gRoot : register(b0);

struct PbrMaterial
{
    float4 BaseColorFactor;
    float4 EmissiveFactorAndMetallic;
    float RoughnessFactor;
    float NormalScale;
    uint BaseColorSrv;
    uint MetallicRoughnessSrv;
    uint NormalSrv;
    uint EmissiveSrv;
    uint DoubleSided;
    uint AlphaMode;
    float AlphaCutoff;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

struct PsIn
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
    nointerpolation uint MaterialIndex : TEXCOORD1;
};

void main(PsIn input)
{
    StructuredBuffer<PbrMaterial> materials = ResourceDescriptorHeap[gRoot.MaterialSrv];
    PbrMaterial mat = materials[input.MaterialIndex];

    if (mat.AlphaMode == 1u)
    {
        float alpha = mat.BaseColorFactor.a;
        if (mat.BaseColorSrv != INVALID_BINDLESS)
        {
            Texture2D<float4> baseTex = ResourceDescriptorHeap[mat.BaseColorSrv];
            SamplerState smp = SamplerDescriptorHeap[gRoot.SamplerIdx];
            alpha *= baseTex.Sample(smp, input.Uv).a;
        }

        if (alpha < mat.AlphaCutoff)
        {
            discard;
        }
    }
}
