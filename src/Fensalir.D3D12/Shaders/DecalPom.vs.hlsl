// SM 6.6 Bindless Verbatim port of Rust to Dust decal_pom.gdshader (Vertex Shader)
// Pulls unit XY quad (facing +Z) via SV_VertexID (6 verts, 0 VB/IB) and instanced DecalInstanceGpu.

struct DecalRootConstants
{
    uint FrameCameraSrv;     // 0
    uint FrameLightingSrv;   // 1
    uint InstanceSrv;        // 2
    uint AlbedoSrv;          // 3
    uint NormalSrv;          // 4
    uint OrmhSrv;            // 5
    uint LinearClampSampler; // 6
    float NormalOffset;      // 7
    float NormalDepth;       // 8
    float DefaultDepthScale; // 9
    float HeatEmissionEnergy;// 10
    uint BaseInstance;       // 11
};

ConstantBuffer<DecalRootConstants> gRoot : register(b0);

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

struct DecalInstanceGpu
{
    row_major float4x4 World;
    float4 Custom; // x=tileIdx (0..15), y=heatGlow (0..1), z=opacity (0..1), w=depthScale
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float3 WorldTangent : TEXCOORD2;
    float3 WorldBitangent : TEXCOORD3;
    float2 Uv : TEXCOORD4;
    float ViewDepth : TEXCOORD5;
    nointerpolation float4 Custom : TEXCOORD6;
};

static const float2 kQuadPos[6] = {
    float2(-0.5f, -0.5f),
    float2( 0.5f, -0.5f),
    float2( 0.5f,  0.5f),
    float2(-0.5f, -0.5f),
    float2( 0.5f,  0.5f),
    float2(-0.5f,  0.5f),
};

// UV +X right (+T), +Y down (+B) to match decal_pom.gdshader normal_tex convention.
static const float2 kQuadUv[6] = {
    float2(0.0f, 1.0f),
    float2(1.0f, 1.0f),
    float2(1.0f, 0.0f),
    float2(0.0f, 1.0f),
    float2(1.0f, 0.0f),
    float2(0.0f, 0.0f),
};

VsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    PbrFrameCameraGpu cam = camBuf[0];

    StructuredBuffer<DecalInstanceGpu> instances = ResourceDescriptorHeap[gRoot.InstanceSrv];
    DecalInstanceGpu inst = instances[gRoot.BaseInstance + instanceId];

    float2 lp = kQuadPos[vertexId];
    float2 uv = kQuadUv[vertexId];

    float3x3 rotScale = (float3x3)inst.World;
    float3 worldT = normalize(mul(float3(1.0f,  0.0f, 0.0f), rotScale));
    float3 worldB = normalize(mul(float3(0.0f, -1.0f, 0.0f), rotScale));
    float3 worldN = normalize(mul(float3(0.0f,  0.0f, 1.0f), rotScale));

    float3 worldPos = mul(float4(lp.x, lp.y, 0.0f, 1.0f), inst.World).xyz + worldN * gRoot.NormalOffset;
    float4 clipUnjittered = mul(float4(worldPos, 1.0f), cam.ViewProjUnjittered);

    VsOut o;
    o.Position = mul(float4(worldPos, 1.0f), cam.ViewProjJittered);
    o.WorldPos = worldPos;
    o.WorldNormal = worldN;
    o.WorldTangent = worldT;
    o.WorldBitangent = worldB;
    o.Uv = uv;
    o.ViewDepth = clipUnjittered.w;
    o.Custom = inst.Custom;
    return o;
}
