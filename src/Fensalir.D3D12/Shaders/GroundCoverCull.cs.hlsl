// SM 6.6 Bindless port of Rust to Dust ground_cover_cull.glsl (verbatim ring & crater rules).
// Populates 3 indirect draw commands (Ring 1 grass/tussocks, Ring 2+3 shrubs, Ring 1 scree rocks)
// using D3D12 root-constant BaseInstance (slot 8) because SV_InstanceID starts at 0.

static const uint INVALID_BINDLESS = 0xffffffffu;
static const uint CMD0_FIRST_INSTANCE = 0u;
static const uint CMD0_MAX_INSTANCES = 49152u;
static const uint CMD1_FIRST_INSTANCE = 49152u;
static const uint CMD1_MAX_INSTANCES = 81920u;
static const uint CMD2_FIRST_INSTANCE = 131072u;
static const uint CMD2_MAX_INSTANCES = 8192u;

struct GroundCoverCullRoot
{
    uint FrameSrv;           // 0
    uint PushSrv;            // 1
    uint IndirectCmdUav;     // 2
    uint InstanceUav;        // 3
    uint LinearClampSampler; // 4
};

ConstantBuffer<GroundCoverCullRoot> gRoot : register(b0);

struct GroundCoverIndirectCmd
{
    uint BaseInstance;
    uint VertexCountPerInstance;
    uint InstanceCount;
    uint StartVertexLocation;
    uint StartInstanceLocation;
};

struct GroundCoverInstance
{
    float4 posScale;     // xyz = worldPos, w = scale
    float4 rotKindColor; // x = yawRad, y = biomeKind, z = rndSeed, w = terrainSunTerm
};

struct GroundCoverFrame
{
    row_major float4x4 viewProj;
    float4 frustumPlanes[6];
    float4 camPosTime;       // xyz = cameraPos, w = elapsedTime
    float4 sunDirEnergy;     // xyz = sunDir, w = sunEnergy
    float4 sunColorPrevTime; // rgb = sunColor, w = prevElapsedTime
    float4 demParams;        // demMinY, demScaleSpan, demGridRes, mapSize
    float4 deltaTile0;       // tileOriginX, tileOriginZ, tileSize, hasDeltaTex
    float4 deltaTexParams;   // innerSpan, texSize, gutterCenter, isSion
    float4 mapHeightBounds;  // innerMinY, innerMaxY, outerMinY, outerMaxY
    uint4 srvFlags;          // x=baseDemSrv, y=deltaHeightSrv, z=shadowDataSrv, w=hasBaseDem
};

struct CullPush
{
    float4 ringBounds;  // x=snapOriginX, y=snapOriginZ, z=spacingM, w=minRadiusM
    float4 ringExtents; // x=maxRadiusM, y=bladeScale, z=densityKeep, w=cullRadiusM
    uint4 dispatch;     // x=stage (0=reset, 1=cull, 2=clamp), y=ringId (0,1,2), z=gridSide, w=pad
};

float2 hash22(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * float3(0.1031f, 0.1030f, 0.0973f));
    p3 += dot(p3, p3.yzx + 33.33f);
    return frac((p3.xx + p3.yz) * p3.zy);
}

float hash21(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * 0.1031f);
    p3 += dot(p3, p3.yzx + 33.33f);
    return frac((p3.x + p3.y) * p3.z);
}

float valueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0f - 2.0f * f);
    return lerp(
        lerp(hash21(i), hash21(i + float2(1.0f, 0.0f)), u.x),
        lerp(hash21(i + float2(0.0f, 1.0f)), hash21(i + float2(1.0f, 1.0f)), u.x),
        u.y);
}

float sampleBaseDem(float2 worldXz, GroundCoverFrame frame)
{
    if (frame.srvFlags.w == 0u || frame.srvFlags.x == INVALID_BINDLESS)
    {
        return 0.0f;
    }
    Texture2D<float> baseDem = ResourceDescriptorHeap[frame.srvFlags.x];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];
    float mapSize = max(1.0f, frame.demParams.w);
    float halfArena = mapSize * 0.5f;
    float gridRes = max(2.0f, frame.demParams.z);
    float maxIdx = gridRes - 1.0f;
    float2 clamped = clamp(worldXz, -halfArena, halfArena);
    float2 uv = ((clamped + halfArena) / mapSize * maxIdx + 0.5f) / gridRes;
    float raw = baseDem.SampleLevel(clampSamp, uv, 0.0f);
    return (frame.demParams.y > 0.0f) ? (frame.demParams.x + raw * frame.demParams.y) : raw;
}

bool sampleDeltaSlot(float2 worldXz, GroundCoverFrame frame, out float4 deltaRgba)
{
    if (frame.deltaTile0.w < 0.5f || frame.srvFlags.y == INVALID_BINDLESS)
    {
        deltaRgba = float4(0.0f, 0.0f, 0.0f, 0.0f);
        return false;
    }
    float2 tileUv = (worldXz - frame.deltaTile0.xy) / max(1.0f, frame.deltaTile0.z);
    if (tileUv.x < 0.0f || tileUv.x > 1.0f || tileUv.y < 0.0f || tileUv.y > 1.0f)
    {
        deltaRgba = float4(0.0f, 0.0f, 0.0f, 0.0f);
        return false;
    }
    Texture2D<float4> deltaTex = ResourceDescriptorHeap[frame.srvFlags.y];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];
    float2 bakedUv = (tileUv * frame.deltaTexParams.x + frame.deltaTexParams.z) / max(1.0f, frame.deltaTexParams.y);
    deltaRgba = deltaTex.SampleLevel(clampSamp, bakedUv, 0.0f);
    return true;
}

float resolveSurfaceHeight(float2 worldXz, float halfArena, GroundCoverFrame frame, out bool hasDelta, out float4 deltaRgba, out float craterDelta)
{
    float baseH = sampleBaseDem(worldXz, frame);
    hasDelta = sampleDeltaSlot(worldXz, frame, deltaRgba);
    if (!hasDelta)
    {
        craterDelta = 0.0f;
        return baseH;
    }
    float edgeDist = halfArena - max(abs(worldXz.x), abs(worldXz.y));
    float taper = smoothstep(0.0f, 8.0f, edgeDist);
    float dh = deltaRgba.r * taper;
    craterDelta = dh;
    return baseH + dh;
}

[numthreads(64, 1, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    StructuredBuffer<GroundCoverFrame> frameBuf = ResourceDescriptorHeap[gRoot.FrameSrv];
    StructuredBuffer<CullPush> pushBuf = ResourceDescriptorHeap[gRoot.PushSrv];
    RWStructuredBuffer<GroundCoverIndirectCmd> cmds = ResourceDescriptorHeap[gRoot.IndirectCmdUav];
    RWStructuredBuffer<GroundCoverInstance> instances = ResourceDescriptorHeap[gRoot.InstanceUav];

    GroundCoverFrame frame = frameBuf[0];
    CullPush p = pushBuf[0];

    uint stage = p.dispatch.x;
    if (stage == 0u)
    {
        if (dispatchThreadId.x == 0u)
        {
            cmds[0].InstanceCount = 0u;
            cmds[1].InstanceCount = 0u;
            cmds[2].InstanceCount = 0u;
        }
        return;
    }
    if (stage == 2u)
    {
        if (dispatchThreadId.x == 0u)
        {
            cmds[0].InstanceCount = min(cmds[0].InstanceCount, CMD0_MAX_INSTANCES);
            cmds[1].InstanceCount = min(cmds[1].InstanceCount, CMD1_MAX_INSTANCES);
            cmds[2].InstanceCount = min(cmds[2].InstanceCount, CMD2_MAX_INSTANCES);
        }
        return;
    }

    uint side = p.dispatch.z;
    uint idx = dispatchThreadId.x;
    if (idx >= side * side)
    {
        return;
    }

    int halfN = int(side / 2u);
    int ix = int(idx % side) - halfN;
    int iz = int(idx / side) - halfN;
    float spacing = p.ringBounds.z;
    float2 rawXz = p.ringBounds.xy + float2(float(ix), float(iz)) * spacing;

    uint ringId = p.dispatch.y;
    float2 cellId = floor(rawXz / max(0.05f, spacing) + 0.5f);
    float2 rnd2 = hash22(cellId + float2(float(ringId) * 37.0f, 11.3f));
    float2 worldXz = rawXz + (rnd2 - 0.5f) * (spacing * 0.98f);

    float2 toCell = worldXz - frame.camPosTime.xz;
    float dist2 = dot(toCell, toCell);
    float minR = p.ringBounds.w;
    float maxR = p.ringExtents.x;
    if (dist2 < minR * minR || dist2 > maxR * maxR)
    {
        return;
    }

    float mapSize = max(1.0f, frame.demParams.w);
    float halfArena = mapSize * 0.5f;
    if (abs(worldXz.x) > halfArena || abs(worldXz.y) > halfArena)
    {
        return;
    }

    // 1. Conservative 6-plane Reverse-Z frustum early reject (vertical column test)
    float colMinY = frame.mapHeightBounds.x - 6.0f;
    float colMaxY = frame.mapHeightBounds.y + 6.0f;
    float cullR = p.ringExtents.w;
    [unroll]
    for (int plIdx = 0; plIdx < 6; plIdx++)
    {
        float4 pl = frame.frustumPlanes[plIdx];
        float maxYTerm = (pl.y >= 0.0f) ? (pl.y * colMaxY) : (pl.y * colMinY);
        if (pl.x * worldXz.x + maxYTerm + pl.z * worldXz.y + pl.w < -cullR)
        {
            return;
        }
    }

    // 2. Sample DEM + delta craters/scorch
    bool isSion = frame.deltaTexParams.w > 0.5f;
    bool hasDelta;
    float4 deltaRgba;
    float craterDelta;
    float groundY = resolveSurfaceHeight(worldXz, halfArena, frame, hasDelta, deltaRgba, craterDelta);

    // Exclude shell craters & heavy scorch (positive rubble talus allows Cmd 2 scree rocks)
    if (craterDelta < -0.15f)
    {
        return;
    }
    bool blockedForFoliage = hasDelta && (deltaRgba.b > 0.15f || (isSion && deltaRgba.a > 0.20f));
    bool blockedForScree = hasDelta && (deltaRgba.b > 0.35f || (isSion && deltaRgba.a > 0.20f && craterDelta < 0.15f));
    if (blockedForFoliage && (ringId != 0u || blockedForScree))
    {
        return;
    }

    // 3. Exact 3D sphere frustum test at sampled ground elevation
    float3 spherePos = float3(worldXz.x, groundY + cullR * 0.45f, worldXz.y);
    [unroll]
    for (int spIdx = 0; spIdx < 6; spIdx++)
    {
        float4 pl = frame.frustumPlanes[spIdx];
        if (dot(pl.xyz, spherePos) + pl.w < -cullR)
        {
            return;
        }
    }

    // Finite-difference slope
    float nStep = 0.75f;
    float hR;
    float hU;
    if (hasDelta && abs(craterDelta) > 0.01f)
    {
        bool uHd; float4 uDr; float uCd;
        hR = resolveSurfaceHeight(worldXz + float2(nStep, 0.0f), halfArena, frame, uHd, uDr, uCd);
        hU = resolveSurfaceHeight(worldXz + float2(0.0f, nStep), halfArena, frame, uHd, uDr, uCd);
    }
    else
    {
        hR = sampleBaseDem(worldXz + float2(nStep, 0.0f), frame);
        hU = sampleBaseDem(worldXz + float2(0.0f, nStep), frame);
    }
    float3 normal = normalize(float3(groundY - hR, nStep, groundY - hU));
    float slopeNy = normal.y;

    float camDist = sqrt(dist2);
    float rndKeep = hash21(cellId + float2(71.3f, 19.7f + float(ringId) * 5.0f));
    float rndRot = hash21(cellId + float2(19.3f, 7.1f));
    float rndScale = hash21(cellId + float2(43.7f, 13.9f));

    // 3-octave domain-warped organic meadow drift clustering
    float driftMacro = valueNoise(worldXz * 0.055f);
    float driftMeso = valueNoise(worldXz * 0.22f + float2(driftMacro * 1.4f, -driftMacro * 1.1f));
    float driftMicro = valueNoise(worldXz * 0.72f + float2(9.1f, -4.3f));
    float ecoPatch = driftMacro * 0.50f + driftMeso * 0.34f + driftMicro * 0.16f;

    float biomeKind = 0.0f;
    float finalScale = 1.0f;
    float yawRad = rndRot * 6.2831853f;
    float terrainSunTerm = max(0.14f, smoothstep(-0.18f, 0.45f, dot(normal, normalize(frame.sunDirEnergy.xyz))));

    if (ringId == 0u)
    {
        // Ring 1 (Cmd 2): Angular scree rocks on rocky/sloped terrain or crater rims
        if (!blockedForScree && camDist <= 75.0f && slopeNy >= 0.32f && (slopeNy < 0.86f || craterDelta > 0.15f))
        {
            float rndRockKeep = hash21(cellId + float2(113.7f, 59.1f));
            if (rndRockKeep < 0.34f)
            {
                uint rockLocal = 0u;
                InterlockedAdd(cmds[2].InstanceCount, 1u, rockLocal);
                if (rockLocal < CMD2_MAX_INSTANCES)
                {
                    float rockFade = 1.0f - smoothstep(55.0f, 75.0f, camDist);
                    float rockScale = lerp(0.30f, 0.88f, rndScale) * lerp(0.65f, 1.0f, rockFade);
                    float rockY = groundY - (0.06f + (1.0f - slopeNy) * 0.42f) * rockScale;
                    GroundCoverInstance rockInst;
                    rockInst.posScale = float4(worldXz.x, rockY, worldXz.y, rockScale);
                    rockInst.rotKindColor = float4(yawRad, isSion ? 6.0f : 7.0f, rndRot, terrainSunTerm);
                    instances[CMD2_FIRST_INSTANCE + rockLocal] = rockInst;
                }
                return;
            }
        }

        // Ring 1 (Cmd 0): Meadow & steppe tussock cushions
        if (blockedForFoliage || slopeNy < 0.42f)
        {
            return;
        }
        bool isRockySteppe = (slopeNy < 0.82f);
        float nearBoost = lerp(0.90f, 0.56f, smoothstep(18.0f, 48.0f, camDist));
        float driftWeight = smoothstep(0.28f, 0.72f, ecoPatch);
        float patchFactor = lerp(0.18f, 1.0f, driftWeight);
        float slopeKeep = lerp(0.45f, 1.0f, smoothstep(0.42f, 0.68f, slopeNy));
        float keepProb = min(1.0f, nearBoost * patchFactor * slopeKeep * p.ringExtents.z);
        if (rndKeep > keepProb)
        {
            return;
        }
        float edgeTaper = lerp(1.0f, 0.60f, smoothstep(maxR * 0.82f, maxR, camDist));
        biomeKind = isSion ? (isRockySteppe ? 0.30f : 0.0f) : 5.0f;
        finalScale = p.ringExtents.y * lerp(0.75f, 1.38f, rndScale) * lerp(0.72f, 1.25f, driftWeight) * edgeTaper;
        groundY -= (1.0f - slopeNy) * 0.16f;

        uint localIdx = 0u;
        InterlockedAdd(cmds[0].InstanceCount, 1u, localIdx);
        if (localIdx < CMD0_MAX_INSTANCES)
        {
            GroundCoverInstance inst;
            inst.posScale = float4(worldXz.x, groundY, worldXz.y, finalScale);
            inst.rotKindColor = float4(yawRad, biomeKind, rndScale, terrainSunTerm);
            instances[CMD0_FIRST_INSTANCE + localIdx] = inst;
        }
    }
    else
    {
        // Ring 2 & 3 (Cmd 1): Woody Alpine shrubs
        if (slopeNy < 0.38f || blockedForFoliage)
        {
            return;
        }
        float keepProb = (ringId == 1u ? 0.48f : 0.32f) * lerp(0.25f, 1.20f, smoothstep(0.28f, 0.78f, ecoPatch)) * p.ringExtents.z;
        if (rndKeep > keepProb)
        {
            return;
        }
        biomeKind = (slopeNy < 0.82f) ? 1.0f : 2.0f;
        finalScale = p.ringExtents.y * lerp(0.55f, 1.25f, rndScale);

        uint localIdx = 0u;
        InterlockedAdd(cmds[1].InstanceCount, 1u, localIdx);
        if (localIdx < CMD1_MAX_INSTANCES)
        {
            GroundCoverInstance inst;
            inst.posScale = float4(worldXz.x, groundY, worldXz.y, finalScale);
            inst.rotKindColor = float4(yawRad, biomeKind, rndScale, terrainSunTerm);
            instances[CMD1_FIRST_INSTANCE + localIdx] = inst;
        }
    }
}
