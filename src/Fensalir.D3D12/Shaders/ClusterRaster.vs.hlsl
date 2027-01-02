// SM 6.6 Bindless Cluster Rasterization Vertex Shader
// Pulls quantized ClodVertex16 / ClodVertex24 and uint8 indices directly from ByteAddressBuffer PagePool.

#define FENSALIR_CUSTOM_ROOT_CONSTANTS
#include "PbrCommon.hlsl"

struct ClusterRasterRootConstants
{
    PbrRootConstants Base;
    uint PagePoolSrv;
    uint VisibleClusterListSrv;
    uint TileBoundsSrv;
    uint PadActive;
    uint4 PadTail[3];
};

ConstantBuffer<ClusterRasterRootConstants> gRoot : register(b0);

struct ClusterInstanceGpu
{
    row_major float4x4 Model;
    row_major float4x4 PrevModel;
    row_major float4x4 NormalMatrix;
    float3 BoundsMin;
    uint MaterialSrv;
    float3 BoundsMax;
    uint AssetFlags;
    uint ClusterOffset;
    uint ClusterCount;
    uint PageOffset;
    uint GroupWordOffset;
    uint GroupCount;
    uint TileBoundsOffset;
    uint MaterialBaseIndex;
    uint VerseMask;
};

struct VisibleClusterRecord
{
    uint InstanceIndex;
    uint GlobalClusterIndex;
    uint PoolSlot;
    uint PageDataOffsetBytes;
    uint VertexCount;
    uint TriangleCount;
    uint MaterialOrTileId;
    uint AssetFlags;
};

struct ClodTileBoundsGpu
{
    float3 BoundsMin;
    float Pad0;
    float3 BoundsMax;
    float Pad1;
};

float3 DecodeOctNormal(int octX, int octY)
{
    float ox = clamp(float(octX) / 127.0f, -1.0f, 1.0f);
    float oy = clamp(float(octY) / 127.0f, -1.0f, 1.0f);
    float nz = 1.0f - abs(ox) - abs(oy);
    if (nz < 0.0f)
    {
        float oldOx = ox;
        ox = (1.0f - abs(oy)) * (oldOx >= 0.0f ? 1.0f : -1.0f);
        oy = (1.0f - abs(oldOx)) * (oy >= 0.0f ? 1.0f : -1.0f);
    }
    float3 n = float3(ox, oy, nz);
    float len = length(n);
    return (isfinite(len) && len > 1e-6f) ? (n / len) : float3(0.0f, 1.0f, 0.0f);
}

PbrVsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.Base.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    StructuredBuffer<VisibleClusterRecord> visibleClusters = ResourceDescriptorHeap[gRoot.VisibleClusterListSrv];
    VisibleClusterRecord rec = visibleClusters[instanceId];

    StructuredBuffer<ClusterInstanceGpu> instances = ResourceDescriptorHeap[gRoot.Base.InstanceSrv];
    ClusterInstanceGpu inst = instances[rec.InstanceIndex];

    if (gRoot.Base.ActiveVerse != INVALID_BINDLESS &&
        (inst.VerseMask & (1u << (gRoot.Base.ActiveVerse & 31u))) == 0u)
    {
        PbrVsOut culledOut = (PbrVsOut)0;
        culledOut.Position = float4(2.0f, 2.0f, 2.0f, 1.0f);
        culledOut.MaterialSrv = INVALID_BINDLESS;
        return culledOut;
    }

    ByteAddressBuffer pagePool = ResourceDescriptorHeap[gRoot.PagePoolSrv];

    uint pageBaseBytes = rec.PoolSlot * 65536u + rec.PageDataOffsetBytes;
    uint vStride = ((rec.AssetFlags & 4u) != 0u) ? 24u : 16u;
    uint triIdx = vertexId / 3u;
    uint corner = vertexId % 3u;

    uint localVertIdx = 0u;
    if (triIdx < rec.TriangleCount)
    {
        uint effectiveCorner = corner;
        if ((rec.AssetFlags & 1u) == 0u)
        {
            effectiveCorner = (corner == 1u) ? 2u : ((corner == 2u) ? 1u : 0u);
        }

        uint idxByteOffset = pageBaseBytes + rec.VertexCount * vStride + triIdx * 3u + effectiveCorner;
        uint alignedWord = pagePool.Load(idxByteOffset & ~3u);
        uint byteShift = (idxByteOffset & 3u) * 8u;
        localVertIdx = (alignedWord >> byteShift) & 0xffu;
        if (localVertIdx >= rec.VertexCount)
        {
            localVertIdx = 0u;
        }
    }

    uint vertByteOffset = pageBaseBytes + localVertIdx * vStride;
    uint4 r0 = pagePool.Load4(vertByteOffset);

    uint qx = r0.x & 0xffffu;
    uint qy = (r0.x >> 16u) & 0xffffu;
    uint qz = r0.y & 0xffffu;
    int octX = asint(r0.y << 8u) >> 24;
    int octY = asint(r0.y) >> 24;

    uint hu = r0.z & 0xffffu;
    uint hv = (r0.z >> 16u) & 0xffffu;
    float2 uv = float2(f16tof32(hu), f16tof32(hv));
    if (isnan(uv.x) || isinf(uv.x))
    {
        uv.x = 0.0f;
    }
    if (isnan(uv.y) || isinf(uv.y))
    {
        uv.y = 0.0f;
    }

    float3 bMin = inst.BoundsMin;
    float3 bMax = inst.BoundsMax;
    if ((rec.AssetFlags & 2u) != 0u && gRoot.TileBoundsSrv != INVALID_BINDLESS)
    {
        StructuredBuffer<ClodTileBoundsGpu> tileBounds = ResourceDescriptorHeap[gRoot.TileBoundsSrv];
        ClodTileBoundsGpu tb = tileBounds[inst.TileBoundsOffset + rec.MaterialOrTileId];
        bMin = tb.BoundsMin;
        bMax = tb.BoundsMax;
    }

    float3 qPos = float3(float(qx), float(qy), float(qz)) / 65535.0f;
    float3 localPos = bMin + qPos * (bMax - bMin);
    float3 localNormal = DecodeOctNormal(octX, octY);

    float4 worldPos = mul(float4(localPos, 1.0f), inst.Model);
    float4 prevWorldPos = mul(float4(localPos, 1.0f), inst.PrevModel);

    float3 worldNormal = mul(float4(localNormal, 0.0f), inst.NormalMatrix).xyz;
    float wnLen = length(worldNormal);
    worldNormal = (isfinite(wnLen) && wnLen > 1e-6f) ? (worldNormal / wnLen) : float3(0.0f, 1.0f, 0.0f);

    float4 clipPosJittered = mul(worldPos, cam.ViewProjJittered);
    float4 currClipUnjittered = mul(worldPos, cam.ViewProjUnjittered);
    float4 prevClipUnjittered = mul(prevWorldPos, cam.PrevViewProjUnjittered);

    PbrVsOut o = (PbrVsOut)0;
    o.Position = clipPosJittered;
    o.WorldPos = worldPos.xyz;
    o.WorldNormal = worldNormal;
    o.Uv = uv;
    o.ViewDepth = currClipUnjittered.w;
    o.MaterialIndex = ((rec.AssetFlags & 2u) != 0u) ? inst.MaterialBaseIndex : (inst.MaterialBaseIndex + rec.MaterialOrTileId);
    o.MaterialSrv = inst.MaterialSrv;
    o.CurrClip = currClipUnjittered;
    o.PrevClip = prevClipUnjittered;
    return o;
}
