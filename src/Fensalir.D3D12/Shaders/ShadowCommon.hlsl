// Shared SM 6.6 Bindless Shadow & Depth-Prepass Root Constants and structures.
// Included by ShadowDepth.vs.hlsl, ShadowDepth.ps.hlsl, and custom shadow shaders.

#ifndef FENSALIR_SHADOW_COMMON_HLSL
#define FENSALIR_SHADOW_COMMON_HLSL

#ifndef FENSALIR_CUSTOM_ROOT_CONSTANTS
#define FENSALIR_CUSTOM_ROOT_CONSTANTS
#endif
#include "PbrCommon.hlsl"

struct ShadowRootConstants
{
    row_major float4x4 LightViewProj; // 0..15
    uint VertexSrv;                   // 16
    uint IndexSrv;                    // 17
    uint MaterialSrv;                 // 18
    uint InstanceSrv;                 // 19
    uint SamplerIdx;                  // 20
    uint FirstIndex;                  // 21
    uint BaseInstance;                // 22
    uint ActiveVerse;                 // 23
    uint CustomDataSrv;               // 24
    uint CustomDataIndex;             // 25
};

#ifndef FENSALIR_CUSTOM_SHADOW_ROOT_CONSTANTS
ConstantBuffer<ShadowRootConstants> gShadowRoot : register(b0);
#endif

struct ShadowVsOut
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
    nointerpolation uint MaterialIndex : TEXCOORD1;
};

#endif
