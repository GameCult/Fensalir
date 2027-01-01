// SM 6.6 Bindless Shadow Cascade Depth Vertex Shader
// Uses root constants ONLY (zero descriptor tables) + ResourceDescriptorHeap vertex pulling.

#include "ShadowCommon.hlsl"

ShadowVsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    StructuredBuffer<PbrInstance> instances = ResourceDescriptorHeap[gShadowRoot.InstanceSrv];
    PbrInstance inst = instances[gShadowRoot.BaseInstance + instanceId];

    if (gShadowRoot.ActiveVerse != INVALID_BINDLESS && (inst.VerseMask & (1u << (gShadowRoot.ActiveVerse & 31u))) == 0u)
    {
        ShadowVsOut emptyOut = (ShadowVsOut)0;
        emptyOut.Position = float4(2.0f, 2.0f, 2.0f, 1.0f);
        return emptyOut;
    }

    StructuredBuffer<uint> indices = ResourceDescriptorHeap[gShadowRoot.IndexSrv];
    StructuredBuffer<PbrVertex> vertices = ResourceDescriptorHeap[gShadowRoot.VertexSrv];

    uint idx = indices[gShadowRoot.FirstIndex + vertexId];
    PbrVertex v = vertices[idx];

    float4 worldPos = mul(float4(v.Position, 1.0f), inst.World);

    ShadowVsOut o;
    o.Position = mul(worldPos, gShadowRoot.LightViewProj);
    o.Uv = v.Uv;
    o.MaterialIndex = inst.MaterialIndex;
    return o;
}
