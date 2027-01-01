// SM 6.6 Layer-Cutting Portal Aperture Vertex Shader
// Pulls two-sided portal quad vertices from StructuredBuffer<PortalQuadGpu> via SV_VertexID + SV_InstanceID.

struct PortalVsRootConstants
{
    row_major float4x4 ViewProj; // 0..15
    uint Pad0;                   // 16
    uint Pad1;                   // 17
    uint Pad2;                   // 18
    uint PortalBufferSrv;        // 19
    uint PortalOffset;           // 20
    uint VerseIdSrv;             // 21
    uint Pad3;                   // 22
    uint CurrentVerse;           // 23
};

ConstantBuffer<PortalVsRootConstants> gRoot : register(b0);

struct PortalQuadGpu
{
    float3 Center;
    float HalfWidth;
    float3 Right;
    float HalfHeight;
    float3 Up;
    uint TargetVerse;
    float4 ClipPlane;
};

struct VsOut
{
    float4 Position : SV_Position;
    nointerpolation uint TargetVerse : TEXCOORD0;
    nointerpolation uint PortalSlot : TEXCOORD1;
    float3 WorldPos : TEXCOORD2;
};

struct FullscreenVsOut
{
    float4 Position : SV_Position;
    float2 Ndc : TEXCOORD0;
};

static const float2 kQuadCorners[6] =
{
    float2(-1.0f, -1.0f),
    float2( 1.0f, -1.0f),
    float2( 1.0f,  1.0f),
    float2(-1.0f, -1.0f),
    float2( 1.0f,  1.0f),
    float2(-1.0f,  1.0f),
};

VsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    StructuredBuffer<PortalQuadGpu> portals = ResourceDescriptorHeap[gRoot.PortalBufferSrv];
    uint portalIdx = gRoot.PortalOffset + instanceId;
    PortalQuadGpu q = portals[portalIdx];

    float2 corner = kQuadCorners[vertexId];
    float3 worldPos = q.Center + q.Right * (corner.x * q.HalfWidth) + q.Up * (corner.y * q.HalfHeight);

    VsOut o;
    o.Position = mul(float4(worldPos, 1.0f), gRoot.ViewProj);
    o.TargetVerse = q.TargetVerse;
    o.PortalSlot = portalIdx + 1u;
    o.WorldPos = worldPos;
    return o;
}

FullscreenVsOut NearCapVs(uint vertexId : SV_VertexID)
{
    FullscreenVsOut o;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    float2 ndc = uv * float2(2.0f, -2.0f) + float2(-1.0f, 1.0f);
    // Place near-cap just behind Reverse-Z z = 1.0f so geometry at the near plane (z == 1.0f)
    // survives GreaterEqual depth test while anything behind the near plane is capped.
    o.Position = float4(ndc, 0.999999f, 1.0f);
    o.Ndc = ndc;
    return o;
}
