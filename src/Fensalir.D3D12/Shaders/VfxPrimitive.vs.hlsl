// SM 6.6 bindless vertex shader for reusable additive/alpha HDR VFX primitives.
// Generates BillboardQuad (6 verts), CapsuleBeam (6 verts), and ConeShell /
// CylinderVeil / RingDisc (ShellSegments * 6 verts) procedurally with zero VB/IB.

static const float TWO_PI = 6.28318530718f;

static const uint KIND_BILLBOARD_QUAD = 0u;
static const uint KIND_CAPSULE_BEAM   = 1u;
static const uint KIND_CONE_SHELL     = 2u;
static const uint KIND_CYLINDER_VEIL  = 3u;
static const uint KIND_RING_DISC      = 4u;

static const uint FLAG_CAMERA_FACE_AXIS = 1u << 1;

struct VfxRootConstants
{
    uint FrameCameraSrv;
    uint InstanceSrv;
    uint DepthSrv;
    uint LinearClampSampler;
    uint BaseInstance;
    uint ShellSegments;
    float InvWidth;
    float InvHeight;
};

ConstantBuffer<VfxRootConstants> gRoot : register(b0);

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

struct VfxPrimitiveInstanceGpu
{
    float3 Start;
    float RadiusStart;
    float3 End;
    float RadiusEnd;
    float4 Color;
    float4 SecondaryColor;
    float SoftFadeMeters;
    float AgeNorm;
    float Param0;
    float Param1;
    float Phase;
    float UvScale;
    float AlphaScale;
    uint TextureSrv;
    uint Kind;
    uint BlendMode;
    uint ShapeMode;
    uint Flags;
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float4 BeamInfo : TEXCOORD3;
    nointerpolation uint InstIdx : TEXCOORD4;
};

static const float2 kQuadCornersSigned[6] = {
    float2(-1.0f, -1.0f),
    float2( 1.0f, -1.0f),
    float2( 1.0f,  1.0f),
    float2(-1.0f, -1.0f),
    float2( 1.0f,  1.0f),
    float2(-1.0f,  1.0f),
};

static const float2 kQuadCorners01[6] = {
    float2(0.0f, 0.0f),
    float2(1.0f, 0.0f),
    float2(1.0f, 1.0f),
    float2(0.0f, 0.0f),
    float2(1.0f, 1.0f),
    float2(0.0f, 1.0f),
};

VsOut EmitDegenerate(uint instIdx)
{
    VsOut o;
    o.Position = float4(0.0f, 0.0f, -2.0f, 1.0f);
    o.WorldPos = float3(0.0f, 0.0f, 0.0f);
    o.WorldNormal = float3(0.0f, 1.0f, 0.0f);
    o.Uv = float2(0.0f, 0.0f);
    o.BeamInfo = float4(0.0f, 0.0f, 0.0f, 0.0f);
    o.InstIdx = instIdx;
    return o;
}

VsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    uint instIdx = gRoot.BaseInstance + instanceId;
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<VfxPrimitiveInstanceGpu> instances = ResourceDescriptorHeap[gRoot.InstanceSrv];

    PbrFrameCameraGpu cam = camBuf[0];
    VfxPrimitiveInstanceGpu inst = instances[instIdx];

    if (!all(isfinite(inst.Start)) || !all(isfinite(inst.End)) ||
        !isfinite(inst.RadiusStart) || !isfinite(inst.RadiusEnd) || !isfinite(inst.Phase))
    {
        return EmitDegenerate(instIdx);
    }

    if (inst.Kind == KIND_BILLBOARD_QUAD)
    {
        float r = max(inst.RadiusStart, 0.0f);
        if (r <= 1e-4f)
        {
            return EmitDegenerate(instIdx);
        }

        float3 toCamVec = cam.CameraPos - inst.Start;
        float toCamLen = length(toCamVec);
        if (toCamLen < 1e-4f)
        {
            return EmitDegenerate(instIdx);
        }
        float3 toCam = toCamVec / toCamLen;

        float3 upRef = abs(toCam.y) > 0.99f ? float3(0.0f, 0.0f, 1.0f) : float3(0.0f, 1.0f, 0.0f);
        float3 right = normalize(cross(upRef, toCam));
        float3 up = cross(toCam, right);

        if ((inst.Flags & FLAG_CAMERA_FACE_AXIS) != 0u)
        {
            float3 axisProj = inst.End - toCam * dot(inst.End, toCam);
            float axisLen2 = dot(axisProj, axisProj);
            if (axisLen2 > 1e-8f)
            {
                up = axisProj * rsqrt(axisLen2);
                right = cross(up, toCam);
            }
        }

        float2 uvSigned = kQuadCornersSigned[vertexId % 6u];
        float c = cos(inst.Phase);
        float s = sin(inst.Phase);
        float2 rotUv = float2(uvSigned.x * c - uvSigned.y * s, uvSigned.x * s + uvSigned.y * c);

        float3 worldPos = inst.Start + right * (rotUv.x * r) + up * (rotUv.y * r);

        VsOut o;
        o.Position = mul(float4(worldPos, 1.0f), cam.ViewProjJittered);
        o.WorldPos = worldPos;
        o.WorldNormal = toCam;
        o.Uv = uvSigned;
        o.BeamInfo = float4(0.0f, 0.0f, 0.0f, r);
        o.InstIdx = instIdx;
        return o;
    }

    if (inst.Kind == KIND_CAPSULE_BEAM)
    {
        float3 delta = inst.End - inst.Start;
        float beamLen = length(delta);
        if (beamLen < 1e-4f)
        {
            return EmitDegenerate(instIdx);
        }

        float rStart = max(inst.RadiusStart, 0.0f);
        float rEnd = max(inst.RadiusEnd, 0.0f);
        float maxR = max(rStart, rEnd);
        if (maxR <= 1e-4f)
        {
            return EmitDegenerate(instIdx);
        }

        float3 dir = delta / beamLen;
        float3 mid = 0.5f * (inst.Start + inst.End);
        float3 toCamVec = cam.CameraPos - mid;
        float toCamLen = length(toCamVec);
        float3 toCam = toCamLen > 1e-4f ? (toCamVec / toCamLen) : float3(0.0f, 0.0f, 1.0f);

        float3 sideRaw = cross(toCam, dir);
        if (dot(sideRaw, sideRaw) < 1e-6f)
        {
            float3 fallbackUp = abs(dir.y) > 0.99f ? float3(1.0f, 0.0f, 0.0f) : float3(0.0f, 1.0f, 0.0f);
            sideRaw = cross(fallbackUp, dir);
        }
        float3 side = normalize(sideRaw);

        float2 uvSigned = kQuadCornersSigned[vertexId % 6u];
        float alongDist = uvSigned.x < 0.0f ? -rStart : (beamLen + rEnd);
        float acrossDist = uvSigned.y * maxR;
        float3 worldPos = inst.Start + dir * alongDist + side * acrossDist;

        VsOut o;
        o.Position = mul(float4(worldPos, 1.0f), cam.ViewProjJittered);
        o.WorldPos = worldPos;
        o.WorldNormal = toCam;
        o.Uv = float2(alongDist / beamLen, uvSigned.y);
        o.BeamInfo = float4(alongDist, acrossDist, beamLen, maxR);
        o.InstIdx = instIdx;
        return o;
    }

    // Shell / Disc kinds: ConeShell (2), CylinderVeil (3), RingDisc (4)
    uint segIdx = vertexId / 6u;
    uint triVert = vertexId % 6u;
    if (segIdx >= gRoot.ShellSegments || gRoot.ShellSegments == 0u)
    {
        return EmitDegenerate(instIdx);
    }

    float3 axisDelta = inst.End - inst.Start;
    float axisLen = length(axisDelta);
    if (axisLen < 1e-4f)
    {
        return EmitDegenerate(instIdx);
    }
    float3 axis = axisDelta / axisLen;

    float rStart = max(inst.RadiusStart, 0.0f);
    float rEnd = max(inst.RadiusEnd, 0.0f);
    float maxR = max(rStart, rEnd);
    if (maxR <= 1e-4f)
    {
        return EmitDegenerate(instIdx);
    }

    float3 refUp = abs(axis.y) > 0.99f ? float3(1.0f, 0.0f, 0.0f) : float3(0.0f, 1.0f, 0.0f);
    float3 tangent = normalize(cross(refUp, axis));
    float3 bitangent = cross(axis, tangent);

    float2 corner = kQuadCorners01[triVert];
    float seg0 = (float)segIdx / (float)gRoot.ShellSegments;
    float seg1 = (float)(segIdx + 1u) / (float)gRoot.ShellSegments;
    float angle01 = lerp(seg0, seg1, corner.x);
    float theta = angle01 * TWO_PI;
    float3 radialDir = tangent * cos(theta) + bitangent * sin(theta);

    float3 worldPos;
    float3 worldNormal;
    if (inst.Kind == KIND_RING_DISC)
    {
        float r = lerp(rStart, rEnd, corner.y);
        worldPos = inst.Start + radialDir * r;
        worldNormal = axis;
    }
    else
    {
        float r = lerp(rStart, rEnd, corner.y);
        worldPos = lerp(inst.Start, inst.End, corner.y) + radialDir * r;
        if (inst.Kind == KIND_CONE_SHELL)
        {
            float dr = rEnd - rStart;
            float3 sloped = radialDir * axisLen - axis * dr;
            float slopedLen2 = dot(sloped, sloped);
            worldNormal = slopedLen2 > 1e-8f ? sloped * rsqrt(slopedLen2) : radialDir;
        }
        else
        {
            worldNormal = radialDir;
        }
    }

    VsOut o;
    o.Position = mul(float4(worldPos, 1.0f), cam.ViewProjJittered);
    o.WorldPos = worldPos;
    o.WorldNormal = worldNormal;
    o.Uv = float2(angle01, corner.y);
    o.BeamInfo = float4(0.0f, 0.0f, axisLen, maxR);
    o.InstIdx = instIdx;
    return o;
}
