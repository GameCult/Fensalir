// SM 6.6 Layer-Cutting Portal Aperture Shaders
// Entrypoints:
// - ClearCs: clears R8G8_UInt buffer to uint2(CurrentVerse, 0)
// - main: rasterizes portal aperture quads with GreaterEqual depth-read-only, writing uint2(TargetVerse, PortalIndex + 1)
// - NearCapPs: marks pixels whose near-plane ray crosses a straddling portal plane as uint2(TargetVerse, PortalIndex + 1)
// - DepthResetPs: resets Reverse-Z depth to 0.0f ONLY where VerseId != CurrentVerse
// - NestedAperturePs: cuts depth-2 portals into pixels owned by CurrentVerse (from VerseId snapshot)
// - DepthResetNestedPs: resets Reverse-Z depth to 0.0f ONLY for Hop-2 slots (> PortalCount && != 255)

struct PortalApertureRootConstants
{
    row_major float4x4 InvViewProj; // 0..15
    float3 CameraPos;               // 16..18
    uint PortalBufferSrv;           // 19
    uint PortalCount;               // 20
    uint VerseIdSrv;                // 21
    uint VerseIdUav;                // 22
    uint CurrentVerse;              // 23
    uint Width;                     // 24
    uint Height;                    // 25
};

ConstantBuffer<PortalApertureRootConstants> gRoot : register(b0);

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

struct AperturePsIn
{
    float4 Position : SV_Position;
    nointerpolation uint TargetVerse : TEXCOORD0;
    nointerpolation uint PortalSlot : TEXCOORD1;
    float3 WorldPos : TEXCOORD2;
};

struct FullscreenPsIn
{
    float4 Position : SV_Position;
    float2 Ndc : TEXCOORD0;
};

[numthreads(8, 8, 1)]
void ClearCs(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= gRoot.Width || dtid.y >= gRoot.Height)
    {
        return;
    }

    RWTexture2D<uint2> verseUav = ResourceDescriptorHeap[gRoot.VerseIdUav];
    verseUav[dtid.xy] = uint2(gRoot.CurrentVerse, 0u);
}

uint2 main(AperturePsIn input) : SV_Target0
{
    return uint2(input.TargetVerse, input.PortalSlot);
}

uint2 NearCapPs(FullscreenPsIn input) : SV_Target0
{
    float4 nearH = mul(float4(input.Ndc, 1.0f, 1.0f), gRoot.InvViewProj);
    float3 nearPos = nearH.xyz / max(abs(nearH.w), 1e-6f) * (nearH.w < 0.0f ? -1.0f : 1.0f);

    StructuredBuffer<PortalQuadGpu> portals = ResourceDescriptorHeap[gRoot.PortalBufferSrv];

    bool found = false;
    float bestT = 2.0f;
    uint bestVerse = gRoot.CurrentVerse;
    uint bestSlot = 0u;

    for (uint i = 0u; i < gRoot.PortalCount; i++)
    {
        PortalQuadGpu q = portals[i];
        float dCam = dot(float4(gRoot.CameraPos, 1.0f), q.ClipPlane);
        float dNear = dot(float4(nearPos, 1.0f), q.ClipPlane);

        if (dCam <= 0.001f && dNear >= 0.0f)
        {
            float denom = dNear - dCam;
            float t = (denom > 1e-6f) ? saturate(-dCam / denom) : 0.0f;
            float3 hitPos = lerp(gRoot.CameraPos, nearPos, t);
            float3 rel = hitPos - q.Center;
            float u = dot(rel, q.Right);
            float v = dot(rel, q.Up);

            if (abs(u) <= q.HalfWidth && abs(v) <= q.HalfHeight && t < bestT)
            {
                bestT = t;
                bestVerse = q.TargetVerse;
                bestSlot = i + 1u;
                found = true;
            }
        }
    }

    if (!found)
    {
        discard;
    }

    return uint2(bestVerse, bestSlot);
}

float DepthResetPs(FullscreenPsIn input) : SV_Depth
{
    Texture2D<uint2> verseTex = ResourceDescriptorHeap[gRoot.VerseIdSrv];
    uint vid = verseTex.Load(int3(input.Position.xy, 0)).x;
    if (vid == gRoot.CurrentVerse)
    {
        discard;
    }
    return 0.0f;
}

uint2 NestedAperturePs(AperturePsIn input) : SV_Target0
{
    Texture2D<uint2> prevVerseTex = ResourceDescriptorHeap[gRoot.VerseIdSrv];
    uint2 prevVp = prevVerseTex.Load(int3(input.Position.xy, 0));
    if (prevVp.x != gRoot.CurrentVerse)
    {
        discard;
    }

    if (prevVp.y >= 1u && prevVp.y <= 254u)
    {
        StructuredBuffer<PortalQuadGpu> portals = ResourceDescriptorHeap[gRoot.PortalBufferSrv];
        if (dot(float4(input.WorldPos, 1.0f), portals[prevVp.y - 1u].ClipPlane) < 0.0f)
        {
            discard;
        }
    }

    return uint2(input.TargetVerse, input.PortalSlot);
}

float DepthResetNestedPs(FullscreenPsIn input) : SV_Depth
{
    Texture2D<uint2> verseTex = ResourceDescriptorHeap[gRoot.VerseIdSrv];
    uint slot = verseTex.Load(int3(input.Position.xy, 0)).y;
    if (slot <= gRoot.PortalCount || slot == 255u)
    {
        discard;
    }
    return 0.0f;
}
