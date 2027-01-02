// SM 6.6 Bindless Instanced PBR Mesh Vertex Shader
// Uses compact 16-DWORD root constants ONLY + ResourceDescriptorHeap vertex pulling.
// Supports both direct draws (IndirectMode == 0) and ExecuteIndirect heterogeneous draws (IndirectMode == 1).

#include "PbrCommon.hlsl"

PbrVsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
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
        PbrVsOut emptyOut = (PbrVsOut)0;
        emptyOut.Position = float4(2.0f, 2.0f, 2.0f, 1.0f);
        return emptyOut;
    }

    StructuredBuffer<uint> indices = ResourceDescriptorHeap[NonUniformResourceIndex(indexSrv)];
    StructuredBuffer<PbrVertex> vertices = ResourceDescriptorHeap[NonUniformResourceIndex(vertexSrv)];

    uint idx = indices[firstIndex + vertexId];
    PbrVertex v = vertices[idx];

    // System.Numerics.Matrix4x4 is row-vector convention (v * M).
    float4 worldPos = mul(float4(v.Position, 1.0f), world);
    float4 prevWorldPos = mul(float4(v.Position, 1.0f), prevWorld);
    float3 worldNormalRaw = mul(float4(v.Normal, 0.0f), normalMat).xyz;
    float wnLen2 = dot(worldNormalRaw, worldNormalRaw);
    float3 worldNormal = (wnLen2 > 1e-12f && isfinite(wnLen2))
        ? (worldNormalRaw * rsqrt(wnLen2))
        : float3(0.0f, 1.0f, 0.0f);

    float4 clipPosJittered = mul(worldPos, cam.ViewProjJittered);
    float4 currClipUnjittered = mul(worldPos, cam.ViewProjUnjittered);
    float4 prevClipUnjittered = mul(prevWorldPos, cam.PrevViewProjUnjittered);

    PbrVsOut o;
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
