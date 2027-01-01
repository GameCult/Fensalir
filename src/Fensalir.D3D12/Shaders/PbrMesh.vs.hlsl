// SM 6.6 Bindless Instanced PBR Mesh Vertex Shader
// Uses compact 16-DWORD root constants ONLY + ResourceDescriptorHeap vertex pulling.
// Supports both direct draws (IndirectMode == 0) and ExecuteIndirect heterogeneous draws (IndirectMode == 1).

struct PbrRootConstants
{
    uint FrameCameraSrv;   // 0
    uint FrameLightingSrv; // 1
    uint VertexSrv;        // 2 (direct) or TemplateSrv (indirect)
    uint IndexSrv;         // 3 (direct)
    uint MaterialSrv;      // 4 (direct)
    uint InstanceSrv;      // 5 (PbrInstance for direct, IndirectInstance for indirect)
    uint SamplerIdx;       // 6
    uint ClampSamplerIdx;  // 7
    uint FirstIndex;       // 8 (direct)
    uint BaseInstance;     // 9 (direct or written per-draw by ExecuteIndirect)
    uint IndirectMode;     // 10 (0 = direct, 1 = indirect)
    uint ActiveVerse;      // 11 (0xffffffffu = bypass verse mask filtering)
    uint VerseIdSrv;       // 12
    uint PortalBufferSrv;  // 13
    uint Pad0;             // 14
    uint Pad1;             // 15
};

ConstantBuffer<PbrRootConstants> gRoot : register(b0);

struct PbrFrameCameraGpu
{
    row_major float4x4 ViewProjJittered;
    row_major float4x4 ViewProjUnjittered;
    row_major float4x4 PrevViewProjUnjittered;
    row_major float4x4 InvViewProjUnjittered;
    float3 CameraPos;
    float Pad0;
    float2 JitterNdc;
    float2 PrevJitterNdc;
};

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

struct MeshDrawTemplateGpu
{
    uint VertexSrv;
    uint IndexSrv;
    uint MaterialSrv;
    uint FirstIndex;
    uint IndexCount;
    uint MaterialIndex;
    uint Pad0;
    uint Pad1;
};

struct IndirectInstanceGpu
{
    row_major float4x4 Model;
    row_major float4x4 PrevModel;
    row_major float4x4 NormalMatrix;
    float3 BoundsCenter;
    float BoundsRadius;
    uint MeshIndex;
    uint MaterialIndex;
    uint VerseMask;
    uint Pad1;
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float ViewDepth : TEXCOORD3;
    nointerpolation uint MaterialIndex : TEXCOORD4;
    nointerpolation uint MaterialSrv : TEXCOORD5;
    float4 CurrClip : TEXCOORD6;
    float4 PrevClip : TEXCOORD7;
};

VsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    uint vertexSrv = gRoot.VertexSrv;
    uint indexSrv = gRoot.IndexSrv;
    uint materialSrv = gRoot.MaterialSrv;
    uint firstIndex = gRoot.FirstIndex;
    uint materialIndex = 0u;
    uint verseMask = 0xffffffffu;
    float4x4 world;
    float4x4 prevWorld;
    float4x4 normalMat;

    if (gRoot.IndirectMode != 0u)
    {
        StructuredBuffer<IndirectInstanceGpu> indirectInstances = ResourceDescriptorHeap[gRoot.InstanceSrv];
        IndirectInstanceGpu inst = indirectInstances[gRoot.BaseInstance + instanceId];
        StructuredBuffer<MeshDrawTemplateGpu> templates = ResourceDescriptorHeap[gRoot.VertexSrv];
        MeshDrawTemplateGpu tpl = templates[inst.MeshIndex];

        vertexSrv = tpl.VertexSrv;
        indexSrv = tpl.IndexSrv;
        materialSrv = tpl.MaterialSrv;
        firstIndex = tpl.FirstIndex;
        materialIndex = inst.MaterialIndex;
        verseMask = inst.VerseMask;
        world = inst.Model;
        prevWorld = inst.PrevModel;
        normalMat = inst.NormalMatrix;
    }
    else
    {
        StructuredBuffer<PbrInstance> instances = ResourceDescriptorHeap[gRoot.InstanceSrv];
        PbrInstance inst = instances[gRoot.BaseInstance + instanceId];
        materialIndex = inst.MaterialIndex;
        verseMask = inst.VerseMask;
        world = inst.World;
        prevWorld = inst.PrevWorld;
        normalMat = inst.NormalMatrix;
    }

    if (gRoot.ActiveVerse != 0xffffffffu && (verseMask & (1u << (gRoot.ActiveVerse & 31u))) == 0u)
    {
        VsOut emptyOut = (VsOut)0;
        emptyOut.Position = float4(2.0f, 2.0f, 2.0f, 1.0f);
        return emptyOut;
    }

    StructuredBuffer<uint> indices = ResourceDescriptorHeap[indexSrv];
    StructuredBuffer<PbrVertex> vertices = ResourceDescriptorHeap[vertexSrv];

    uint idx = indices[firstIndex + vertexId];
    PbrVertex v = vertices[idx];

    // System.Numerics.Matrix4x4 is row-vector convention (v * M).
    float4 worldPos = mul(float4(v.Position, 1.0f), world);
    float4 prevWorldPos = mul(float4(v.Position, 1.0f), prevWorld);
    float3 worldNormal = normalize(mul(float4(v.Normal, 0.0f), normalMat).xyz);

    float4 clipPosJittered = mul(worldPos, cam.ViewProjJittered);
    float4 currClipUnjittered = mul(worldPos, cam.ViewProjUnjittered);
    float4 prevClipUnjittered = mul(prevWorldPos, cam.PrevViewProjUnjittered);

    VsOut o;
    o.Position = clipPosJittered;
    o.WorldPos = worldPos.xyz;
    o.WorldNormal = worldNormal;
    o.Uv = v.Uv;
    o.ViewDepth = currClipUnjittered.w;
    o.MaterialIndex = materialIndex;
    o.MaterialSrv = materialSrv;
    o.CurrClip = currClipUnjittered;
    o.PrevClip = prevClipUnjittered;
    return o;
}
