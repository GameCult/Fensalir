// SM 6.6 bindless vertex shader for 1M-slot GPU fireworks.
// Verbatim port of Rust to Dust fireworks_draw.gdshader vertex(),
// pulling directly from StructuredBuffer<FireworksParticle> via ExecuteIndirect + AliveIndicesBuffer.

struct FireworksDrawRoot
{
    uint FrameCameraSrv;  // 0
    uint StateSrv;        // 1
    uint AliveIndicesSrv; // 2
    uint SimTimeBits;     // 3
};

ConstantBuffer<FireworksDrawRoot> gRoot : register(b0);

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

struct FireworksParticle
{
    float3 Position;
    float Age;
    float3 Velocity;
    float MaxLife;
    float3 Color;
    float InitTemp;
    float BaseSizeM;
    float Drag;
    uint Subtype;
    uint PackedSeeds;
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 Color : TEXCOORD0;
    float2 UvCentered : TEXCOORD1;
    float4 AgeTempStretchFade : TEXCOORD2;
    float2 Seeds : TEXCOORD3;
    nointerpolation uint Subtype : TEXCOORD4;
};

static const float2 kQuadCorners[6] = {
    float2(-1.0f, -1.0f),
    float2( 1.0f, -1.0f),
    float2( 1.0f,  1.0f),
    float2(-1.0f, -1.0f),
    float2( 1.0f,  1.0f),
    float2(-1.0f,  1.0f),
};

VsOut EmitDegenerate(uint subtype)
{
    VsOut o;
    o.Position = float4(0.0f, 0.0f, -2.0f, 1.0f);
    o.Color = float3(0.0f, 0.0f, 0.0f);
    o.UvCentered = float2(0.0f, 0.0f);
    o.AgeTempStretchFade = float4(1.0f, 0.0f, 1.0f, 0.0f);
    o.Seeds = float2(0.0f, 0.0f);
    o.Subtype = subtype;
    return o;
}

VsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<FireworksParticle> states = ResourceDescriptorHeap[gRoot.StateSrv];
    StructuredBuffer<uint> aliveIndices = ResourceDescriptorHeap[gRoot.AliveIndicesSrv];

    PbrFrameCameraGpu cam = camBuf[0];
    uint poolIdx = aliveIndices[instanceId];
    FireworksParticle st = states[poolIdx];

    if (!all(isfinite(st.Position)) || !all(isfinite(st.Velocity)) || !all(isfinite(st.Color)) ||
        !isfinite(st.Age) || !isfinite(st.MaxLife) ||
        st.MaxLife <= 0.0001f || st.Age < 0.0f || st.Age >= st.MaxLife)
    {
        return EmitDegenerate(st.Subtype);
    }

    float3 worldPos = st.Position;
    float3 toCamVec = cam.CameraPos - worldPos;
    float toCamMax = max(abs(toCamVec.x), max(abs(toCamVec.y), abs(toCamVec.z)));
    float distToCam = 0.0f;
    float3 toCam = float3(0.0f, 0.0f, 1.0f);
    if (toCamMax > 0.0f && isfinite(toCamMax))
    {
        float3 toCamScaled = toCamVec / toCamMax;
        float scaledLen = length(toCamScaled);
        distToCam = scaledLen * toCamMax;
        if (isfinite(scaledLen) && scaledLen > 1e-6f)
        {
            toCam = toCamScaled / scaledLen;
        }
    }
    float camFade = smoothstep(2.5f, 8.0f, distToCam);
    if (!isfinite(distToCam) || distToCam < 2.5f)
    {
        return EmitDegenerate(st.Subtype);
    }

    float2 uvC = kQuadCorners[vertexId % 6u];
    float baseSizeM = isfinite(st.BaseSizeM) ? max(0.08f, st.BaseSizeM) : 0.08f;
    float safeMaxLife = max(0.02f, st.MaxLife);
    float ageNorm = clamp(st.Age / safeMaxLife, 0.0f, 1.0f);
    float seed01 = (float)(st.PackedSeeds & 0xFFFFu) / 65535.0f;
    float sizeRand = (float)((st.PackedSeeds >> 16u) & 0xFFFFu) / 65535.0f;
    float initTemp = isfinite(st.InitTemp) ? clamp(st.InitTemp, 0.05f, 1.0f) : 0.5f;

    float oneMinus = 1.0f - ageNorm;
    float coolExp = (st.Subtype >= 6u) ? 1.85f : ((st.Subtype == 1u) ? 1.05f : 0.82f);
    float temp = clamp(pow(max(1e-6f, oneMinus), coolExp) * initTemp, 0.0f, 1.0f);

    float3 upRef = abs(toCam.y) > 0.99f ? float3(1.0f, 0.0f, 0.0f) : float3(0.0f, 1.0f, 0.0f);
    float3 camRight = normalize(cross(upRef, toCam));
    float3 camUp = cross(toCam, camRight);

    float stretchRatio = 1.0f;
    float3 displaced;

    if (st.Subtype >= 6u)
    {
        // Type 6: BurstFlashHalo — soft spherical sky-flash at shell break.
        float expand = lerp(0.45f, 1.35f, smoothstep(0.0f, 0.45f, ageNorm));
        float sz = min(baseSizeM * expand, distToCam * 0.28f);
        displaced = worldPos + camRight * (uvC.x * sz) + camUp * (uvC.y * sz);
    }
    else
    {
        float lifeLeft = max(0.0f, 1.0f - ageNorm);
        float ageCubic = 0.22f + 0.78f * (lifeLeft * lifeLeft * lifeLeft);
        float birthCubic = 0.62f + 0.75f * (sizeRand * sizeRand * sizeRand);
        float physRadius = baseSizeM * ageCubic * birthCubic;

        float floorScale = (st.Subtype == 2u)
            ? 0.0034f
            : ((st.Subtype == 1u) ? 0.0017f : 0.0024f);
        float angularFloor = distToCam * floorScale * (0.45f + 0.55f * lifeLeft);
        float halfWidth = min(max(physRadius, angularFloor), distToCam * 0.028f);

        float3 velWorld = st.Velocity;
        float3 vProj = velWorld - toCam * dot(velWorld, toCam);
        float vProjMax = max(abs(vProj.x), max(abs(vProj.y), abs(vProj.z)));
        float vProjSpeed = 0.0f;
        float3 axisWorld = camRight;
        if (vProjMax > 0.0f && isfinite(vProjMax))
        {
            float3 vProjScaled = vProj / vProjMax;
            float scaledLen = length(vProjScaled);
            vProjSpeed = scaledLen * vProjMax;
            if (vProjSpeed > 1e-2f && isfinite(scaledLen) && scaledLen > 1e-6f)
            {
                axisWorld = vProjScaled / scaledLen;
            }
        }
        if (!isfinite(vProjSpeed))
        {
            vProjSpeed = 1e30f;
        }
        float3 rawPerp = cross(toCam, axisWorld);
        float rawPerpLen2 = dot(rawPerp, rawPerp);
        float3 perpWorld = (isfinite(rawPerpLen2) && rawPerpLen2 > 1e-6f) ? (rawPerp * rsqrt(rawPerpLen2)) : camUp;

        float shutterSec = 0.024f;
        float maxStretchMul = 3.2f;
        if (st.Subtype == 1u)
        {
            shutterSec = 0.026f;
            maxStretchMul = 3.2f;
        }
        else if (st.Subtype == 2u)
        {
            shutterSec = 0.045f;
            maxStretchMul = 5.5f;
        }
        else if (st.Subtype == 3u || st.Subtype == 4u)
        {
            shutterSec = 0.018f;
            maxStretchMul = 2.4f;
        }
        else if (st.Subtype == 5u)
        {
            shutterSec = 0.028f;
            maxStretchMul = 3.2f;
        }

        float traveledLen = vProjSpeed * max(0.0f, st.Age);
        float streakLen = min(vProjSpeed * shutterSec, min(traveledLen * 0.85f, halfWidth * maxStretchMul));
        float halfLen = min(halfWidth + streakLen, distToCam * 0.065f);
        stretchRatio = halfLen / max(halfWidth, 1e-4f);

        float3 streakCenter = worldPos - axisWorld * (streakLen * 0.48f);
        displaced = streakCenter + axisWorld * (uvC.x * halfLen) + perpWorld * (uvC.y * halfWidth);
    }

    VsOut o;
    o.Position = mul(float4(displaced, 1.0f), cam.ViewProjJittered);
    o.Color = st.Color;
    o.UvCentered = uvC;
    o.AgeTempStretchFade = float4(ageNorm, temp, stretchRatio, camFade);
    o.Seeds = float2(seed01, sizeRand);
    o.Subtype = st.Subtype;
    return o;
}
