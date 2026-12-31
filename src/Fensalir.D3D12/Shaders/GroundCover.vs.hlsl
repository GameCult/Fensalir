// SM 6.6 Bindless port of Rust to Dust ground_cover_indirect_vert.glsl.
// Native Fensalir upgrade: computes BOTH currWorldPos (t) and prevWorldPos (prevT)
// so SV_Target1 outputs exact wind-swaying motion vectors for TAA!

static const uint MAX_VISIBLE_INSTANCES = 139264u;

struct GroundCoverRoot
{
    uint FrameCameraSrv;     // 0
    uint FrameLightingSrv;   // 1
    uint GroundCoverFrameSrv;// 2
    uint InstanceSrv;        // 3
    uint VertexSrv;          // 4
    uint IndexSrv;           // 5
    uint LinearClampSampler; // 6
    uint AnisoWrapSampler;   // 7
    uint BaseInstance;       // 8 (populated by ExecuteIndirect IndirectArgumentType.Constant!)
};

ConstantBuffer<GroundCoverRoot> gRoot : register(b0);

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

struct GroundCoverFrame
{
    row_major float4x4 viewProj;
    float4 frustumPlanes[6];
    float4 camPosTime;       // xyz = cameraPos, w = elapsedTime
    float4 sunDirEnergy;     // xyz = sunDir, w = sunEnergy
    float4 sunColorPrevTime; // rgb = sunColor, w = prevElapsedTime
    float4 demParams;
    float4 deltaTile0;
    float4 deltaTexParams;
    float4 mapHeightBounds;
    uint4 srvFlags;
};

struct GroundCoverInstance
{
    float4 posScale;
    float4 rotKindColor;
};

struct GroundCoverVertex
{
    float3 pos;
    float tip;
    float3 normal;
    float cardPhase;
    float2 uv;
    float2 pad0;
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float4 Meta : TEXCOORD3; // x=tip, y=biomeKind, z=rndSeed, w=terrainSunTerm
    float3 WorldTangent : TEXCOORD4;
    float4 CurrClip : TEXCOORD5;
    float4 PrevClip : TEXCOORD6;
    float ViewDepth : TEXCOORD7;
};

float2 ComputeWindBend(float t, float yaw, float cardPhase, float2 baseXz, float tip, float scale, float windDamp)
{
    float windPhase = yaw + cardPhase * 2.4f + dot(baseXz, float2(0.21f, 0.17f));
    float gust = sin(t * 1.9f + windPhase) * 0.055f + sin(t * 4.1f + windPhase * 1.6f) * 0.025f;
    float2 windDir = float2(0.82f, -0.57f);
    float2 bendXz = windDir * (gust * tip * tip * min(1.5f, scale) * windDamp);
    float bendLen = length(bendXz);
    if (bendLen > 0.12f)
    {
        bendXz *= (0.12f / bendLen);
    }
    return bendXz;
}

VsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<GroundCoverFrame> frameBuf = ResourceDescriptorHeap[gRoot.GroundCoverFrameSrv];
    StructuredBuffer<GroundCoverInstance> instances = ResourceDescriptorHeap[gRoot.InstanceSrv];
    StructuredBuffer<GroundCoverVertex> verts = ResourceDescriptorHeap[gRoot.VertexSrv];
    StructuredBuffer<uint> indices = ResourceDescriptorHeap[gRoot.IndexSrv];

    PbrFrameCameraGpu cam = camBuf[0];
    GroundCoverFrame frame = frameBuf[0];

    uint instIdx = gRoot.BaseInstance + instanceId;
    VsOut output;
    if (instIdx >= MAX_VISIBLE_INSTANCES)
    {
        output.Position = float4(0.0f, 0.0f, -2.0f, 1.0f);
        output.WorldPos = 0.0f;
        output.WorldNormal = float3(0.0f, 1.0f, 0.0f);
        output.Uv = 0.0f;
        output.Meta = 0.0f;
        output.WorldTangent = float3(1.0f, 0.0f, 0.0f);
        output.CurrClip = output.Position;
        output.PrevClip = output.Position;
        output.ViewDepth = 0.0f;
        return output;
    }

    uint vIdx = indices[vertexId];
    GroundCoverVertex v = verts[vIdx];
    GroundCoverInstance inst = instances[instIdx];

    float3 baseWorld = inst.posScale.xyz;
    float scale = inst.posScale.w;
    float yaw = inst.rotKindColor.x;
    float biomeKind = inst.rotKindColor.y;
    float rndSeed = inst.rotKindColor.z;
    float terrainSunTerm = inst.rotKindColor.w;

    float ca = cos(yaw);
    float sa = sin(yaw);

    float isShrub = (biomeKind >= 0.5f && biomeKind < 4.5f) ? 1.0f : 0.0f;
    bool isCliffScrub = (biomeKind >= 0.5f && biomeKind < 1.5f);
    bool isWildScrub = isCliffScrub || (biomeKind >= 1.5f && biomeKind < 2.5f) || (biomeKind >= 3.5f && biomeKind < 4.5f);
    bool isRock = (biomeKind >= 5.5f);
    bool isTussock = (!isRock && isShrub < 0.5f);

    float camDist = length(baseWorld - cam.CameraPos);
    float3 localP = v.pos * scale;
    if (isTussock)
    {
        float farWiden = 1.0f + 0.30f * smoothstep(45.0f, 120.0f, camDist);
        localP.xz *= farWiden;
    }
    else if (isWildScrub)
    {
        localP.y *= isCliffScrub ? 0.78f : 0.84f;
    }
    if (!isRock)
    {
        baseWorld.y -= lerp(0.03f, (isWildScrub ? 0.18f : 0.12f) * scale, isShrub);
    }

    float3 rotPos = float3(
        localP.x * ca - localP.z * sa,
        localP.y,
        localP.x * sa + localP.z * ca);
    float3 rotNorm = normalize(float3(
        v.normal.x * ca - v.normal.z * sa,
        v.normal.y,
        v.normal.x * sa + v.normal.z * ca));
    float3 rawTan = cross(float3(0.0f, 1.0f, 0.0f), rotNorm);
    float tanLen = length(rawTan);
    float3 rotTan = (tanLen > 1e-4f) ? (rawTan / tanLen) : float3(ca, 0.0f, sa);

    float3 currWorldPos = baseWorld + rotPos;
    float3 prevWorldPos = currWorldPos;

    if (!isRock)
    {
        float windDamp = 1.0f - smoothstep(45.0f, 150.0f, camDist);
        float currT = frame.camPosTime.w;
        float prevT = frame.sunColorPrevTime.w;
        currWorldPos.xz += ComputeWindBend(currT, yaw, v.cardPhase, baseWorld.xz, v.tip, scale, windDamp);
        prevWorldPos.xz += ComputeWindBend(prevT, yaw, v.cardPhase, baseWorld.xz, v.tip, scale, windDamp);
    }

    float4 clipPos = mul(float4(currWorldPos, 1.0f), cam.ViewProjJittered);
    float4 currClip = mul(float4(currWorldPos, 1.0f), cam.ViewProjUnjittered);
    float4 prevClip = mul(float4(prevWorldPos, 1.0f), cam.PrevViewProjUnjittered);

    output.Position = clipPos;
    output.WorldPos = currWorldPos;
    output.WorldNormal = rotNorm;
    output.Uv = v.uv;
    output.Meta = float4(v.tip, biomeKind, rndSeed, terrainSunTerm);
    output.WorldTangent = rotTan;
    output.CurrClip = currClip;
    output.PrevClip = prevClip;
    output.ViewDepth = max(0.0f, currClip.w);
    return output;
}
