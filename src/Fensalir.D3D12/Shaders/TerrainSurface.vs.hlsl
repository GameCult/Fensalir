// SM 6.6 Bindless port of Rust to Dust terrain_surface.gdshader (Vertex Stage).
// Verbatim CDLOD geomorph (morph_t), 2:1 edge-snap (neighborQuads), DEM + deltaHeight
// elevation & finite-difference macro normal, Reverse-Z depth, jitter-free motion vectors.

static const uint INVALID_BINDLESS = 0xffffffffu;

struct TerrainRootConstants
{
    uint FrameCameraSrv;      // 0
    uint FrameLightingSrv;    // 1
    uint TerrainParamsSrv;    // 2
    uint VertexBufferSrv;     // 3
    uint IndexBufferSrv;      // 4
    uint AnisoWrapSampler;    // 5
    uint LinearClampSampler;  // 6
    uint Pad0;                // 7
};

ConstantBuffer<TerrainRootConstants> gRoot : register(b0);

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

struct TerrainSurfaceParams
{
    float4 tileOriginSizeInner; // x=tileOriginX, y=tileOriginZ, z=tileSize, w=innerSpan(384)
    float4 leafOriginSizeQuads; // x=leafOriginX, y=leafOriginZ, z=leafSize, w=leafQuads
    float4 neighborQuads;       // (-X, +X, -Z, +Z)
    float4 morphTexGutter;      // x=morphStart, y=morphInvRange, z=texSize(388), w=gutterCenter(2.5)
    float4 demInfo;             // x=demMinY, y=demScaleSpan, z=mapSize, w=demGridRes
    float4 boundsAndFlags;      // x=heightMin, y=heightMax, z=hasDelta, w=hasLeadr
    uint4 srvFlags;             // x=isSion, y=baseDemSrv, z=deltaHeightSrv, w=deltaAlbedoSrv
    uint4 leadrAndShadow;       // x=leadrM1Srv, y=leadrM2Srv, z=shadowDataSrv, w=hasBaseDem
    float4 timeAndSun;          // x=timeSeconds, y=prevTimeSeconds, z=sunIntensity, w=iblIntensity
    float4 baseTintAndSnowY;    // xyz=baseAlbedoTint, w=snowElevationM
};

struct TerrainVertex
{
    float2 uv;
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 MacroNormal : TEXCOORD1;
    float2 PatchUv : TEXCOORD2;
    float ViewDepth : TEXCOORD3;
    float4 CurrClip : TEXCOORD4;
    float4 PrevClip : TEXCOORD5;
};

float2 toBakedUvWorld(float2 worldXz, TerrainSurfaceParams tp)
{
    float2 tileUv = (worldXz - tp.tileOriginSizeInner.xy) / max(1.0f, tp.tileOriginSizeInner.z);
    float2 bakedPx = clamp(
        tileUv * tp.tileOriginSizeInner.w + tp.morphTexGutter.w,
        float2(0.5f, 0.5f),
        float2(tp.morphTexGutter.z - 0.5f, tp.morphTexGutter.z - 0.5f));
    return bakedPx / max(1.0f, tp.morphTexGutter.z);
}

float sampleBaseDem(float2 worldXz, TerrainSurfaceParams tp)
{
    if (tp.leadrAndShadow.w == 0u || tp.srvFlags.y == INVALID_BINDLESS)
    {
        return 0.0f;
    }
    Texture2D<float> baseDem = ResourceDescriptorHeap[tp.srvFlags.y];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];
    float mapSize = max(1.0f, tp.demInfo.z);
    float halfArena = mapSize * 0.5f;
    float gridRes = max(2.0f, tp.demInfo.w);
    float maxIdx = gridRes - 1.0f;
    float2 clamped = clamp(worldXz, -halfArena, halfArena);
    float2 demUv = ((clamped + halfArena) / mapSize * maxIdx + 0.5f) / gridRes;
    float raw = baseDem.SampleLevel(clampSamp, demUv, 0.0f);
    return (tp.demInfo.y > 0.0f) ? (tp.demInfo.x + raw * tp.demInfo.y) : raw;
}

float sampleWorldHeight(float2 worldXz, TerrainSurfaceParams tp)
{
    float mapSize = max(1.0f, tp.demInfo.z);
    float halfArena = mapSize * 0.5f;
    float baseH = sampleBaseDem(worldXz, tp);

    bool hasDelta = (tp.boundsAndFlags.z > 0.5f) && (tp.srvFlags.z != INVALID_BINDLESS);
    if (hasDelta)
    {
        Texture2D<float4> deltaTex = ResourceDescriptorHeap[tp.srvFlags.z];
        SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];
        float2 tileUv = (worldXz - tp.tileOriginSizeInner.xy) / max(1.0f, tp.tileOriginSizeInner.z);
        if (tileUv.x >= 0.0f && tileUv.x <= 1.0f && tileUv.y >= 0.0f && tileUv.y <= 1.0f)
        {
            float edgeDist = halfArena - max(abs(worldXz.x), abs(worldXz.y));
            float taper = smoothstep(0.0f, 8.0f, edgeDist);
            float dh = deltaTex.SampleLevel(clampSamp, toBakedUvWorld(worldXz, tp), 0.0f).r * taper;
            return clamp(baseH + dh, tp.boundsAndFlags.x, tp.boundsAndFlags.y);
        }
    }
    return clamp(baseH, tp.boundsAndFlags.x, tp.boundsAndFlags.y);
}

float sampleEdgeSnappedHeight(float2 uv, TerrainSurfaceParams tp)
{
    float2 curLeafOrigin = tp.leafOriginSizeQuads.xy;
    float curLeafSize = tp.leafOriginSizeQuads.z;
    float leafQuads = max(1.0f, tp.leafOriginSizeQuads.w);
    float4 nqVec = tp.neighborQuads;

    if (uv.x < 0.0005f && nqVec.x < leafQuads - 0.5f)
    {
        float nq = max(1.0f, nqVec.x);
        float t = uv.y * nq;
        float i0 = floor(t);
        float u0 = i0 / nq;
        float u1 = min(1.0f, (i0 + 1.0f) / nq);
        return lerp(
            sampleWorldHeight(curLeafOrigin + float2(0.0f, u0) * curLeafSize, tp),
            sampleWorldHeight(curLeafOrigin + float2(0.0f, u1) * curLeafSize, tp),
            t - i0);
    }
    if (uv.x > 0.9995f && nqVec.y < leafQuads - 0.5f)
    {
        float nq = max(1.0f, nqVec.y);
        float t = uv.y * nq;
        float i0 = floor(t);
        float u0 = i0 / nq;
        float u1 = min(1.0f, (i0 + 1.0f) / nq);
        return lerp(
            sampleWorldHeight(curLeafOrigin + float2(1.0f, u0) * curLeafSize, tp),
            sampleWorldHeight(curLeafOrigin + float2(1.0f, u1) * curLeafSize, tp),
            t - i0);
    }
    if (uv.y < 0.0005f && nqVec.z < leafQuads - 0.5f)
    {
        float nq = max(1.0f, nqVec.z);
        float t = uv.x * nq;
        float i0 = floor(t);
        float u0 = i0 / nq;
        float u1 = min(1.0f, (i0 + 1.0f) / nq);
        return lerp(
            sampleWorldHeight(curLeafOrigin + float2(u0, 0.0f) * curLeafSize, tp),
            sampleWorldHeight(curLeafOrigin + float2(u1, 0.0f) * curLeafSize, tp),
            t - i0);
    }
    if (uv.y > 0.9995f && nqVec.w < leafQuads - 0.5f)
    {
        float nq = max(1.0f, nqVec.w);
        float t = uv.x * nq;
        float i0 = floor(t);
        float u0 = i0 / nq;
        float u1 = min(1.0f, (i0 + 1.0f) / nq);
        return lerp(
            sampleWorldHeight(curLeafOrigin + float2(u0, 1.0f) * curLeafSize, tp),
            sampleWorldHeight(curLeafOrigin + float2(u1, 1.0f) * curLeafSize, tp),
            t - i0);
    }
    return sampleWorldHeight(curLeafOrigin + uv * curLeafSize, tp);
}

VsOut main(uint vertexId : SV_VertexID)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<TerrainSurfaceParams> tpBuf = ResourceDescriptorHeap[gRoot.TerrainParamsSrv];
    StructuredBuffer<TerrainVertex> verts = ResourceDescriptorHeap[gRoot.VertexBufferSrv];
    StructuredBuffer<uint> indices = ResourceDescriptorHeap[gRoot.IndexBufferSrv];

    PbrFrameCameraGpu cam = camBuf[0];
    TerrainSurfaceParams tp = tpBuf[0];

    uint idx = indices[vertexId];
    float2 uv = verts[idx].uv;

    float2 leafOrigin = tp.leafOriginSizeQuads.xy;
    float leafSize = tp.leafOriginSizeQuads.z;
    float leafQuads = max(1.0f, tp.leafOriginSizeQuads.w);
    float morphStart = tp.morphTexGutter.x;
    float morphInvRange = tp.morphTexGutter.y;

    // Verbatim CDLOD geomorph (odd interior vertices morph toward even neighbors)
    float2 useUv = uv;
    if (morphInvRange > 1e-6f)
    {
        float interiorMask = step(0.001f, uv.x) * step(uv.x, 0.999f) * step(0.001f, uv.y) * step(uv.y, 0.999f);
        float2 rawXz = leafOrigin + uv * leafSize;
        float camDistXz = length(rawXz - cam.CameraPos.xz);
        float morphT = saturate((camDistXz - morphStart) * morphInvRange) * interiorMask;
        float2 gridIdx = floor(uv * leafQuads + 0.5f);
        float2 oddMask = gridIdx - 2.0f * floor(gridIdx * 0.5f);
        useUv = (gridIdx - oddMask * morphT) / leafQuads;
    }

    float2 worldXz = leafOrigin + useUv * leafSize;
    float h = sampleEdgeSnappedHeight(useUv, tp);
    float3 worldPos = float3(worldXz.x, h, worldXz.y);

    // Finite-difference macro normal from DEM + deltaHeight
    float nStep = (leafSize <= 96.5f) ? 0.5f : 1.0f;
    float hL = sampleWorldHeight(worldXz - float2(nStep, 0.0f), tp);
    float hR = sampleWorldHeight(worldXz + float2(nStep, 0.0f), tp);
    float hD = sampleWorldHeight(worldXz - float2(0.0f, nStep), tp);
    float hU = sampleWorldHeight(worldXz + float2(0.0f, nStep), tp);
    float3 macroRaw = float3(hL - hR, 2.0f * nStep, hD - hU);
    float macroLen2 = dot(macroRaw, macroRaw);
    float3 macroN = (macroLen2 > 1e-12f && isfinite(macroLen2)) ? (macroRaw * rsqrt(macroLen2)) : float3(0.0f, 1.0f, 0.0f);

    float4 clipPos = mul(float4(worldPos, 1.0f), cam.ViewProjJittered);
    float4 currClip = mul(float4(worldPos, 1.0f), cam.ViewProjUnjittered);
    float4 prevClip = mul(float4(worldPos, 1.0f), cam.PrevViewProjUnjittered);

    VsOut output;
    output.Position = clipPos;
    output.WorldPos = worldPos;
    output.MacroNormal = macroN;
    output.PatchUv = useUv;
    output.ViewDepth = max(0.0f, currClip.w);
    output.CurrClip = currClip;
    output.PrevClip = prevClip;
    return output;
}
