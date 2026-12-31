// SM 6.6 bindless vertex shader for stateful GPU sparks & microdebris.
// Verbatim port of Rust to Dust gpu_sparks_draw.gdshader vertex(),
// driven by ExecuteIndirect + AliveIndicesBuffer.

struct GpuParticleDrawRoot
{
    uint FrameCameraSrv;  // 0
    uint StateSrv;        // 1
    uint AliveIndicesSrv; // 2
};

ConstantBuffer<GpuParticleDrawRoot> gRoot : register(b0);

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

struct GpuParticleState
{
    float3 Position;
    float WidthM;
    float3 Velocity;
    float Age;
    float3 Color;
    float MaxLife;
    float Drag;
    uint Type;
    uint Active;
    uint Seed;
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 Color : TEXCOORD0;
    float2 UvCentered : TEXCOORD1;
    float2 Kite : TEXCOORD2;
    float AgeNorm : TEXCOORD3;
    float TypeF : TEXCOORD4;
    float CamFade : TEXCOORD5;
    float PxCov : TEXCOORD6;
};

static const float2 kQuadCorners[6] = {
    float2(-1.0f, -1.0f),
    float2( 1.0f, -1.0f),
    float2( 1.0f,  1.0f),
    float2(-1.0f, -1.0f),
    float2( 1.0f,  1.0f),
    float2(-1.0f,  1.0f),
};

VsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<GpuParticleState> states = ResourceDescriptorHeap[gRoot.StateSrv];
    StructuredBuffer<uint> aliveIndices = ResourceDescriptorHeap[gRoot.AliveIndicesSrv];

    PbrFrameCameraGpu cam = camBuf[0];
    uint poolIdx = aliveIndices[instanceId];
    GpuParticleState st = states[poolIdx];

    float2 uvC = kQuadCorners[vertexId % 6u];
    float widthM = max(0.012f, st.WidthM);
    float ageNorm = clamp(st.Age / max(0.01f, st.MaxLife), 0.0f, 1.0f);

    // Kite-stretch trick: rotate quad coordinates 45 degrees so pointed ears align along velocity
    float uKite = 0.5f * (uvC.x + uvC.y);
    float vKite = 0.5f * (uvC.x - uvC.y);

    float3 worldPos = st.Position;
    float3 velWorld = st.Velocity;
    float3 toCamVec = cam.CameraPos - worldPos;
    float toCamLen2 = dot(toCamVec, toCamVec);
    float distToCam = sqrt(toCamLen2);
    float camFade = smoothstep(1.2f, 2.8f, distToCam);

    VsOut o;
    o.Color = st.Color;
    o.UvCentered = uvC;
    o.Kite = float2(uKite, vKite);
    o.AgeNorm = ageNorm;
    o.TypeF = (float)st.Type;
    o.CamFade = camFade;

    if (distToCam < 1.2f || st.Active == 0u)
    {
        o.PxCov = 0.0f;
        o.Position = float4(0.0f, 0.0f, -2.0f, 1.0f);
        return o;
    }

    float3 toCam = toCamLen2 > 1e-6f ? toCamVec * rsqrt(toCamLen2) : float3(0.0f, 0.0f, 1.0f);
    float3 camRightRaw = cross(float3(0.0f, 1.0f, 0.0f), toCam);
    float camRightLen2 = dot(camRightRaw, camRightRaw);
    float3 camRight = camRightLen2 > 1e-6f ? camRightRaw * rsqrt(camRightLen2) : float3(1.0f, 0.0f, 0.0f);
    float3 camUp = cross(toCam, camRight);

    if (st.Type >= 3u)
    {
        // Type 3: Stationary 4-point HDR muzzle starburst
        o.PxCov = 1.0f;
        float pulse = sin(ageNorm * 3.14159265f);
        float sz = min(widthM * (0.65f + 0.45f * pulse), distToCam * 0.032f);
        float3 displacedWorld = worldPos + camRight * (uvC.x * sz) + camUp * (uvC.y * sz);
        o.Position = mul(float4(displacedWorld, 1.0f), cam.ViewProjJittered);
        return o;
    }

    float speed = length(velWorld);
    float3 vProj = velWorld - toCam * dot(velWorld, toCam);
    float vProjLen2 = dot(vProj, vProj);
    float3 axisWorld = vProjLen2 > 1e-4f ? vProj * rsqrt(vProjLen2) : camRight;
    float3 rawPerp = cross(toCam, axisWorld);
    float rawPerpLen2 = dot(rawPerp, rawPerp);
    float3 perpWorld = rawPerpLen2 > 1e-6f ? rawPerp * rsqrt(rawPerpLen2) : camUp;

    float physHalfW;
    float halfWidth;
    float halfLen;

    if (st.Type == 2u)
    {
        // Type 2: Tiny flow-blown grit / dust mote
        float minGritPx = distToCam * 0.0010f;
        physHalfW = clamp(widthM * (0.75f + 0.30f * ageNorm), 0.020f, 0.055f);
        halfWidth = max(physHalfW, minGritPx);
        halfLen = halfWidth + clamp(speed * 0.006f, 0.01f, 0.09f);
    }
    else
    {
        // Type 0 (VelocitySpark) & Type 1 (BuoyantEmber)
        float minSparkPx = distToCam * 0.0012f;
        physHalfW = clamp(widthM * lerp(0.82f, 0.38f, ageNorm), 0.012f, 0.030f);
        halfWidth = max(physHalfW, minSparkPx);
        float baseLen = clamp(halfWidth * 1.6f + speed * 0.008f, 0.04f, 0.16f);
        halfLen = max(halfWidth * 1.8f, min(0.16f, max(baseLen, minSparkPx * 2.6f)));
    }

    float maxAngLen = distToCam * 0.022f;
    halfLen = min(halfLen, maxAngLen);
    halfWidth = min(halfWidth, maxAngLen * 0.32f);
    o.PxCov = clamp(physHalfW / max(halfWidth, 1e-4f), 0.22f, 1.0f);

    float3 displacedWorld = worldPos + axisWorld * (uKite * halfLen) + perpWorld * (vKite * halfWidth);
    o.Position = mul(float4(displacedWorld, 1.0f), cam.ViewProjJittered);
    return o;
}
