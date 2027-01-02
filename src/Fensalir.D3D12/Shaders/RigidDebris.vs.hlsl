// SM 6.6 Bindless Instanced Rigid Debris Vertex Shader (36-vertex procedural CCW unit box).
// Reads StateSrv and AliveIndicesSrv strictly in VS so PS only touches frame/lighting/verse buffers.

#define FENSALIR_CUSTOM_ROOT_CONSTANTS
#include "PbrCommon.hlsl"

static const uint DEBRIS_FLAG_ACTIVE = 1u << 0u;
static const uint DEBRIS_FLAG_DISABLE_FADE_SHRINK = 1u << 2u;

struct RigidDebrisDrawRoot
{
    uint FrameCameraSrv;    // 0
    uint FrameLightingSrv;  // 1
    uint StateSrv;          // 2
    uint AliveIndicesSrv;   // 3
    uint ClampSamplerIdx;   // 4
    uint ActiveVerse;       // 5
    uint VerseIdSrv;        // 6
    uint PortalBufferSrv;   // 7
    uint FadeDurationBits;  // 8
};

ConstantBuffer<RigidDebrisDrawRoot> gRoot : register(b0);

struct RigidDebrisState
{
    float3 Position;
    float Age;

    float3 Velocity;
    float MaxLife;

    float4 Rotation;

    float3 AngularVelocity;
    uint Flags;

    float3 PrevPosition;
    float HeatGlow;

    float4 PrevRotation;

    float3 HalfExtents;
    float PrevAge;

    float3 Albedo;
    float Metallic;

    float Roughness;
    float Scorch;
    float Restitution;
    float Friction;
};

struct RigidDebrisVsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float ViewDepth : TEXCOORD3;
    float4 CurrClip : TEXCOORD4;
    float4 PrevClip : TEXCOORD5;
    nointerpolation float4 MatParams : TEXCOORD6; // x=Metallic, y=Roughness, z=HeatGlow, w=Scorch
    nointerpolation float3 Albedo : TEXCOORD7;
    nointerpolation uint Seed : TEXCOORD8;
};

// 36 vertices = 6 faces x 2 CCW right-handed triangles on [-1, +1]^3.
static const float3 kCubePositions[36] =
{
    // +Z
    float3(-1.0f, -1.0f,  1.0f), float3( 1.0f, -1.0f,  1.0f), float3( 1.0f,  1.0f,  1.0f),
    float3(-1.0f, -1.0f,  1.0f), float3( 1.0f,  1.0f,  1.0f), float3(-1.0f,  1.0f,  1.0f),
    // -Z
    float3( 1.0f, -1.0f, -1.0f), float3(-1.0f, -1.0f, -1.0f), float3(-1.0f,  1.0f, -1.0f),
    float3( 1.0f, -1.0f, -1.0f), float3(-1.0f,  1.0f, -1.0f), float3( 1.0f,  1.0f, -1.0f),
    // +X
    float3( 1.0f, -1.0f,  1.0f), float3( 1.0f, -1.0f, -1.0f), float3( 1.0f,  1.0f, -1.0f),
    float3( 1.0f, -1.0f,  1.0f), float3( 1.0f,  1.0f, -1.0f), float3( 1.0f,  1.0f,  1.0f),
    // -X
    float3(-1.0f, -1.0f, -1.0f), float3(-1.0f, -1.0f,  1.0f), float3(-1.0f,  1.0f,  1.0f),
    float3(-1.0f, -1.0f, -1.0f), float3(-1.0f,  1.0f,  1.0f), float3(-1.0f,  1.0f, -1.0f),
    // +Y
    float3(-1.0f,  1.0f,  1.0f), float3( 1.0f,  1.0f,  1.0f), float3( 1.0f,  1.0f, -1.0f),
    float3(-1.0f,  1.0f,  1.0f), float3( 1.0f,  1.0f, -1.0f), float3(-1.0f,  1.0f, -1.0f),
    // -Y
    float3(-1.0f, -1.0f, -1.0f), float3( 1.0f, -1.0f, -1.0f), float3( 1.0f, -1.0f,  1.0f),
    float3(-1.0f, -1.0f, -1.0f), float3( 1.0f, -1.0f,  1.0f), float3(-1.0f, -1.0f,  1.0f)
};

static const float3 kCubeNormals[6] =
{
    float3( 0.0f,  0.0f,  1.0f),
    float3( 0.0f,  0.0f, -1.0f),
    float3( 1.0f,  0.0f,  0.0f),
    float3(-1.0f,  0.0f,  0.0f),
    float3( 0.0f,  1.0f,  0.0f),
    float3( 0.0f, -1.0f,  0.0f)
};

static const float2 kCubeFaceUvs[6] =
{
    float2(0.0f, 1.0f), float2(1.0f, 1.0f), float2(1.0f, 0.0f),
    float2(0.0f, 1.0f), float2(1.0f, 0.0f), float2(0.0f, 0.0f)
};

float4 SafeNormalizeQuat(float4 q)
{
    if (any(isnan(q)) || any(isinf(q)))
    {
        return float4(0.0f, 0.0f, 0.0f, 1.0f);
    }
    float lenSq = dot(q, q);
    if (lenSq <= 1e-8f)
    {
        return float4(0.0f, 0.0f, 0.0f, 1.0f);
    }
    return q * rsqrt(lenSq);
}

float3 RotateVec(float4 q, float3 v)
{
    float3 t = 2.0f * cross(q.xyz, v);
    return v + q.w * t + cross(q.xyz, t);
}

float2 ComputeFadeTransform(float age, float maxLife, float fadeDur, uint flags)
{
    if ((flags & DEBRIS_FLAG_DISABLE_FADE_SHRINK) != 0u || !isfinite(fadeDur) || fadeDur <= 1e-4f)
    {
        return float2(1.0f, 0.0f);
    }
    float remaining = maxLife - age;
    if (!isfinite(remaining) || remaining >= fadeDur)
    {
        return float2(1.0f, 0.0f);
    }
    float alpha = clamp(remaining / fadeDur, 0.02f, 1.0f);
    float scaleMul = 0.35f + 0.65f * alpha;
    float sinkY = (1.0f - alpha) * 0.65f;
    return float2(scaleMul, sinkY);
}

RigidDebrisVsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<RigidDebrisState> states = ResourceDescriptorHeap[gRoot.StateSrv];
    StructuredBuffer<uint> aliveIndices = ResourceDescriptorHeap[gRoot.AliveIndicesSrv];

    PbrFrameCameraGpu cam = camBuf[0];
    uint poolIdx = aliveIndices[instanceId];
    RigidDebrisState st = states[poolIdx];

    if ((st.Flags & DEBRIS_FLAG_ACTIVE) == 0u)
    {
        RigidDebrisVsOut emptyOut = (RigidDebrisVsOut)0;
        emptyOut.Position = float4(2.0f, 2.0f, 2.0f, 1.0f);
        return emptyOut;
    }

    uint vid = vertexId % 36u;
    uint faceIdx = vid / 6u;
    uint faceVertIdx = vid % 6u;

    float3 corner = kCubePositions[vid];
    float3 faceNormal = kCubeNormals[faceIdx];
    float2 uv = kCubeFaceUvs[faceVertIdx];

    float fadeDur = asfloat(gRoot.FadeDurationBits);
    float maxLife = max(0.01f, st.MaxLife);
    float2 currFade = ComputeFadeTransform(st.Age, maxLife, fadeDur, st.Flags);
    float2 prevFade = ComputeFadeTransform(st.PrevAge, maxLife, fadeDur, st.Flags);

    float4 currQ = SafeNormalizeQuat(st.Rotation);
    float4 prevQ = SafeNormalizeQuat(st.PrevRotation);

    float3 localCurr = corner * st.HalfExtents * currFade.x;
    float3 worldPos = st.Position + RotateVec(currQ, localCurr) - float3(0.0f, currFade.y, 0.0f);

    float3 localPrev = corner * st.HalfExtents * prevFade.x;
    float3 prevWorldPos = st.PrevPosition + RotateVec(prevQ, localPrev) - float3(0.0f, prevFade.y, 0.0f);

    float3 worldNormal = normalize(RotateVec(currQ, faceNormal));

    float4 clipPos = mul(float4(worldPos, 1.0f), cam.ViewProjJittered);
    float4 currClip = mul(float4(worldPos, 1.0f), cam.ViewProjUnjittered);
    float4 prevClip = mul(float4(prevWorldPos, 1.0f), cam.PrevViewProjUnjittered);

    RigidDebrisVsOut output;
    output.Position = clipPos;
    output.WorldPos = worldPos;
    output.WorldNormal = worldNormal;
    output.Uv = uv;
    output.ViewDepth = max(0.0f, currClip.w);
    output.CurrClip = currClip;
    output.PrevClip = prevClip;
    output.MatParams = float4(st.Metallic, st.Roughness, st.HeatGlow, st.Scorch);
    output.Albedo = st.Albedo;
    output.Seed = (st.Flags >> 16u) & 0xFFFFu;
    return output;
}
