// SM 6.6 Bindless Shadow Cascade Depth Vertex Shader
// Uses root constants ONLY (zero descriptor tables) + ResourceDescriptorHeap vertex pulling.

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

struct PbrVertex
{
    float3 Position;
    float3 Normal;
    float2 Uv;
};

struct PbrInstance
{
    row_major float4x4 World;
    row_major float4x4 PrevWorld;
    row_major float4x4 NormalMatrix;
    uint MaterialIndex;
    uint VerseMask;
    uint Pad1;
    uint Pad2;
};

struct VsOut
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
    nointerpolation uint MaterialIndex : TEXCOORD1;
};

VsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    StructuredBuffer<PbrInstance> instances = ResourceDescriptorHeap[gRoot.InstanceSrv];
    PbrInstance inst = instances[gRoot.BaseInstance + instanceId];

    if (gRoot.ActiveVerse != 0xffffffffu && (inst.VerseMask & (1u << (gRoot.ActiveVerse & 31u))) == 0u)
    {
        VsOut emptyOut = (VsOut)0;
        emptyOut.Position = float4(2.0f, 2.0f, 2.0f, 1.0f);
        return emptyOut;
    }

    StructuredBuffer<uint> indices = ResourceDescriptorHeap[gRoot.IndexSrv];
    StructuredBuffer<PbrVertex> vertices = ResourceDescriptorHeap[gRoot.VertexSrv];

    uint idx = indices[gRoot.FirstIndex + vertexId];
    PbrVertex v = vertices[idx];

    float4 worldPos = mul(float4(v.Position, 1.0f), inst.World);

    VsOut o;
    o.Position = mul(worldPos, gRoot.LightViewProj);
    o.Uv = v.Uv;
    o.MaterialIndex = inst.MaterialIndex;
    return o;
}
