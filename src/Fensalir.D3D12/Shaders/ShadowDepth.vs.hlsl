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
    uint Pad0;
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
    uint Pad0;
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
    StructuredBuffer<uint> indices = ResourceDescriptorHeap[gRoot.IndexSrv];
    StructuredBuffer<PbrVertex> vertices = ResourceDescriptorHeap[gRoot.VertexSrv];
    StructuredBuffer<PbrInstance> instances = ResourceDescriptorHeap[gRoot.InstanceSrv];

    uint idx = indices[gRoot.FirstIndex + vertexId];
    PbrVertex v = vertices[idx];
    PbrInstance inst = instances[gRoot.BaseInstance + instanceId];

    float4 worldPos = mul(float4(v.Position, 1.0f), inst.World);

    VsOut o;
    o.Position = mul(worldPos, gRoot.LightViewProj);
    o.Uv = v.Uv;
    o.MaterialIndex = inst.MaterialIndex;
    return o;
}
