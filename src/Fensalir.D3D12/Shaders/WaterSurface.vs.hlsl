// SM 6.6 bindless vertex shader for Sierra Water chunks and planar water quads.

#define FENSALIR_CUSTOM_ROOT_CONSTANTS
#include "PbrCommon.hlsl"

struct WaterRootConstants
{
    uint FrameCameraSrv;
    uint FrameLightingSrv;
    uint ParamsSrv;
    uint DrawSrv;
    uint VertexSrv;
    uint IndexSrv;
    uint WakeSrv;
    uint HdrSnapshotSrv;
    uint DepthSrv;
    uint AtlasSrv;
    uint WrapSamplerIdx;
    uint ClampSamplerIdx;
    uint BaseIndex;
    uint DrawIndex;
    uint ParamIndex;
    uint WakeOffset;
    uint WakeCount;
    float InvWidth;
    float InvHeight;
    uint ViewportFlags;
};

ConstantBuffer<WaterRootConstants> gRoot : register(b0);

struct WaterVertexGpu
{
    float3 Position;
    float SpeedNorm;
    float3 Normal;
    float BankMask;
    float2 FlowDir;
    float AlphaNorm;
    float Pad0;
};

struct WaterDrawGpu
{
    row_major float4x4 World;
    row_major float4x4 PrevWorld;
    row_major float4x4 NormalMatrix;
};

struct WaterVsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 FlowDir : TEXCOORD2;
    float3 FlowParams : TEXCOORD3; // (SpeedNorm, BankMask, AlphaNorm)
    float4 CurrClip : TEXCOORD4;
    float4 PrevClip : TEXCOORD5;
};

WaterVsOut main(uint svVertexId : SV_VertexID)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    StructuredBuffer<WaterDrawGpu> drawBuf = ResourceDescriptorHeap[gRoot.DrawSrv];
    WaterDrawGpu draw = drawBuf[gRoot.DrawIndex];

    StructuredBuffer<uint> indexBuf = ResourceDescriptorHeap[gRoot.IndexSrv];
    StructuredBuffer<WaterVertexGpu> vertBuf = ResourceDescriptorHeap[gRoot.VertexSrv];

    uint idx = indexBuf[gRoot.BaseIndex + svVertexId];
    WaterVertexGpu v = vertBuf[idx];

    // System.Numerics.Matrix4x4 row-vector convention (v * M).
    float4 worldPos = mul(float4(v.Position, 1.0f), draw.World);
    float4 prevWorldPos = mul(float4(v.Position, 1.0f), draw.PrevWorld);
    float3 nRaw = mul(float4(v.Normal, 0.0f), draw.NormalMatrix).xyz;
    float nLenSq = dot(nRaw, nRaw);
    float3 worldNormal = (nLenSq > 1e-8f) ? (nRaw * rsqrt(nLenSq)) : float3(0.0f, 1.0f, 0.0f);

    WaterVsOut o;
    o.Position = mul(worldPos, cam.ViewProjJittered);
    o.WorldPos = worldPos.xyz;
    o.WorldNormal = worldNormal;
    o.FlowDir = v.FlowDir;
    o.FlowParams = float3(v.SpeedNorm, v.BankMask, v.AlphaNorm);
    o.CurrClip = mul(worldPos, cam.ViewProjUnjittered);
    o.PrevClip = mul(prevWorldPos, cam.PrevViewProjUnjittered);
    return o;
}
