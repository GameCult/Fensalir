// SM 6.6 bindless vertex shader for stateless environmental particles.
// Verbatim port of Rust to Dust weather_precip_draw.gdshader vertex().

struct AmbientDrawRoot
{
    uint FrameCameraSrv;    // 0
    uint ParamsSrv;         // 1
    uint ParticleSrv;       // 2
    uint RoofTexSrv;        // 3 (0xFFFFFFFF if disabled)
    uint PointClampSampler; // 4
};

ConstantBuffer<AmbientDrawRoot> gRoot : register(b0);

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

struct AmbientParticleParams
{
    float3 CameraPos;
    float Spacing;

    float3 WindVelocity;
    float TimeSeconds;

    float3 Tint;
    float Intensity;

    float4 RoofBounds;

    float FloorHeight;
    float CeilingHeight;
    float MinSize;
    float MaxSize;

    float Period;
    float Phase;
    float MaxDistance;
    float HeightExponent;

    uint Span;
    uint Layers;
    uint Mode;
    uint MaxParticles;
};

struct AmbientParticleGpu
{
    float3 Position;
    float Size;
    float3 Velocity;
    float Alpha;
    float3 Color;
    float Seed;
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float2 UvCentered : TEXCOORD1;
    float3 Color : TEXCOORD2;
    float CamFade : TEXCOORD3;
    float Alpha : TEXCOORD4;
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
    StructuredBuffer<AmbientParticleParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    StructuredBuffer<AmbientParticleGpu> particles = ResourceDescriptorHeap[gRoot.ParticleSrv];

    PbrFrameCameraGpu cam = camBuf[0];
    AmbientParticleParams p = paramsBuf[0];
    AmbientParticleGpu pt = particles[instanceId];

    float2 uvC = kQuadCorners[vertexId % 6u];
    float3 worldPos = pt.Position;
    float3 toCamVec = cam.CameraPos - worldPos;
    float toCamLen2 = dot(toCamVec, toCamVec);
    float distToCam = sqrt(toCamLen2);

    float maxDist = max(2.0f, p.MaxDistance);
    float camFade = smoothstep(0.9f, 1.85f, distToCam) * smoothstep(maxDist, maxDist * 0.45f, distToCam);

    VsOut o;
    o.UvCentered = uvC;
    o.Color = pt.Color;
    o.CamFade = camFade;
    o.Alpha = pt.Alpha;

    if (distToCam < 0.85f || pt.Alpha < 0.01f || p.Intensity < 0.02f)
    {
        o.WorldPos = worldPos;
        o.Position = float4(0.0f, 0.0f, -2.0f, 1.0f);
        o.CamFade = 0.0f;
        return o;
    }

    float3 toCam = toCamLen2 > 1e-6f ? toCamVec * rsqrt(toCamLen2) : float3(0.0f, 0.0f, 1.0f);
    // Extract camera basis from inverse view-projection forward/up or cross products
    float3 camRightRaw = cross(float3(0.0f, 1.0f, 0.0f), toCam);
    float camRightLen2 = dot(camRightRaw, camRightRaw);
    float3 camRight = camRightLen2 > 1e-6f ? camRightRaw * rsqrt(camRightLen2) : float3(1.0f, 0.0f, 0.0f);
    float3 camUp = cross(toCam, camRight);

    float halfWidth;
    float halfLen;
    float3 axisWorld;
    float3 perpWorld;

    if (p.Mode == 1u)
    {
        // Rain: velocity-aligned streak quad (verbatim weather_precip_draw.gdshader)
        float3 vProj = pt.Velocity - toCam * dot(pt.Velocity, toCam);
        float vProjLen2 = dot(vProj, vProj);
        axisWorld = vProjLen2 > 1e-4f ? vProj * rsqrt(vProjLen2) : float3(0.0f, -1.0f, 0.0f);
        float3 rawPerp = cross(toCam, axisWorld);
        float rawPerpLen2 = dot(rawPerp, rawPerp);
        perpWorld = rawPerpLen2 > 1e-6f ? rawPerp * rsqrt(rawPerpLen2) : camRight;

        halfWidth = max(0.018f, distToCam * 0.0018f);
        halfLen = lerp(0.24f, 0.40f, pt.Seed);
    }
    else if (p.Mode == 2u)
    {
        // Snow: camera-facing flake billboard (verbatim weather_precip_draw.gdshader)
        axisWorld = camUp;
        perpWorld = camRight;
        float flakeR = lerp(0.032f, 0.056f, pt.Seed);
        halfWidth = max(flakeR, distToCam * 0.0018f);
        halfLen = halfWidth * 1.15f;
    }
    else
    {
        // Stardust / Ash / Dust: camera-facing billboard sized by particle Size
        axisWorld = camUp;
        perpWorld = camRight;
        float sz = max(pt.Size, distToCam * 0.0012f);
        halfWidth = sz;
        halfLen = sz;
    }

    float3 displacedWorld = worldPos + axisWorld * (uvC.y * halfLen) + perpWorld * (uvC.x * halfWidth);
    o.WorldPos = displacedWorld;
    o.Position = mul(float4(displacedWorld, 1.0f), cam.ViewProjJittered);
    return o;
}
