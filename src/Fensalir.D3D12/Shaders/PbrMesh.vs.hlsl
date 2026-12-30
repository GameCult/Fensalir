// SM 6.6 Bindless Instanced PBR Mesh Vertex Shader
// Uses root constants ONLY (zero descriptor tables) + ResourceDescriptorHeap vertex pulling.

struct PbrRootConstants
{
    row_major float4x4 ViewProj;
    float3 CameraPos;
    uint VertexSrv;
    uint IndexSrv;
    uint MaterialSrv;
    uint InstanceSrv;
    uint SamplerIdx;
    uint ClampSamplerIdx;
    uint FirstIndex;
    uint BaseInstance;
    uint IrradianceSrv;
    uint PmremSrv;
    uint BrdfLutSrv;
    uint PmremMipCount;
    uint ShadowDataSrv;
};

ConstantBuffer<PbrRootConstants> gRoot : register(b0);

struct PbrVertex
{
    float3 Position;
    float3 Normal;
    float2 Uv;
};

struct PbrInstance
{
    row_major float4x4 World;
    row_major float4x4 NormalMatrix;
    uint MaterialIndex;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float ViewDepth : TEXCOORD3;
    nointerpolation uint MaterialIndex : TEXCOORD4;
};

VsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    StructuredBuffer<uint> indices = ResourceDescriptorHeap[gRoot.IndexSrv];
    StructuredBuffer<PbrVertex> vertices = ResourceDescriptorHeap[gRoot.VertexSrv];
    StructuredBuffer<PbrInstance> instances = ResourceDescriptorHeap[gRoot.InstanceSrv];

    uint idx = indices[gRoot.FirstIndex + vertexId];
    PbrVertex v = vertices[idx];
    PbrInstance inst = instances[gRoot.BaseInstance + instanceId];

    // System.Numerics.Matrix4x4 is row-vector convention (v * M).
    float4 worldPos = mul(float4(v.Position, 1.0f), inst.World);
    float3 worldNormal = normalize(mul(float4(v.Normal, 0.0f), inst.NormalMatrix).xyz);
    float4 clipPos = mul(worldPos, gRoot.ViewProj);

    VsOut o;
    o.Position = clipPos;
    o.WorldPos = worldPos.xyz;
    o.WorldNormal = worldNormal;
    o.Uv = v.Uv;
    o.ViewDepth = clipPos.w;
    o.MaterialIndex = inst.MaterialIndex;
    return o;
}
