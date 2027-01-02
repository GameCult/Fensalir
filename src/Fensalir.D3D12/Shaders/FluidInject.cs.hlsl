#include "FluidCommon.hlsl"

struct InjectRoot
{
    uint ParamsSrv;
    uint BrickMetaSrv;
    uint ActiveListSrv;
    uint InjectorSrv;
    uint DivSolidSrv;
    uint ScalarUav;
    uint VelUav;
};

ConstantBuffer<InjectRoot> gRoot : register(b0);

groupshared uint sInjIdx[64];
groupshared uint sInjCount;

float3 SanitizeInjectVelocity(float3 v)
{
    if (!all(isfinite(v)))
    {
        return float3(0.0f, 0.0f, 0.0f);
    }
    float maxComp = max(abs(v.x), max(abs(v.y), abs(v.z)));
    if (maxComp <= 0.0f)
    {
        return float3(0.0f, 0.0f, 0.0f);
    }
    if (maxComp > 120.0f)
    {
        float3 scaled = v / maxComp;
        float len = length(scaled);
        v = (len > 1e-6f) ? (scaled * (120.0f / len)) : float3(0.0f, 0.0f, 0.0f);
    }
    else
    {
        float vLen = length(v);
        if (vLen > 120.0f)
        {
            v *= 120.0f / vLen;
        }
    }
    return all(isfinite(v)) ? v : float3(0.0f, 0.0f, 0.0f);
}

// Dispatched as (2, 2, activeBrickCount * 2) for 16x16x16 interior voxels.
[numthreads(8, 8, 8)]
void main(uint3 gid : SV_GroupID, uint3 gtid : SV_GroupThreadID, uint tid : SV_GroupIndex)
{
    StructuredBuffer<FluidParams> pBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    FluidParams p = pBuf[0];

    uint brickIdx = gid.z >> 1u;
    if (brickIdx >= p.Counts0.x)
    {
        return;
    }

    StructuredBuffer<uint> activeList = ResourceDescriptorHeap[gRoot.ActiveListSrv];
    StructuredBuffer<FluidBrickMeta> metas = ResourceDescriptorHeap[gRoot.BrickMetaSrv];
    StructuredBuffer<FluidInjector> injectors = ResourceDescriptorHeap[gRoot.InjectorSrv];

    uint slot = activeList[brickIdx];
    FluidBrickMeta meta = metas[slot];
    float3 brickOrigin = meta.WorldOriginAndVoxelSize.xyz;
    float dx = meta.WorldOriginAndVoxelSize.w;
    uint brickLod = uint(meta.BrickCoordAndLod.w);
    float3 bMin = brickOrigin;
    float3 bMax = brickOrigin + dx * 16.0f;

    if (tid == 0u)
    {
        sInjCount = 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    uint injTotal = min(p.Counts0.w, 256u);
    if (tid < injTotal)
    {
        FluidInjector inj = injectors[tid];
        uint modeFlags = asuint(inj.PosBModeFlags.w);
        uint mode = modeFlags & 0xFFu;
        uint minLod = (modeFlags >> 8u) & 0x0Fu;
        uint maxLod = (modeFlags >> 12u) & 0x0Fu;
        if (brickLod >= minLod && brickLod <= maxLod)
        {
            float3 pA = inj.PosARadius.xyz;
            float3 pB = (mode == 1u || mode == 2u) ? inj.PosBModeFlags.xyz : pA;
            float radiusA = inj.PosARadius.w;
            if (all(isfinite(pA)) && all(isfinite(pB)) && isfinite(radiusA) && radiusA > 0.0f)
            {
                float safeCone = isfinite(inj.TintAndConeParams.w) ? max(1.0f, inj.TintAndConeParams.w) : 1.0f;
                float rPad = (mode == 3u)
                    ? (radiusA * 1.2f + safeCone * 2.5f + dx)
                    : (radiusA * 1.5f + dx);
                float3 iMin = min(pA, pB) - rPad;
                float3 iMax = max(pA, pB) + rPad;
                if (all(iMin <= bMax) && all(iMax >= bMin))
                {
                    uint dst = 0u;
                    InterlockedAdd(sInjCount, 1u, dst);
                    if (dst < 64u)
                    {
                        sInjIdx[dst] = tid;
                    }
                }
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();

    uint count = min(sInjCount, 64u);
    if (count == 0u)
    {
        return;
    }

    int3 local = int3(
        int(gid.x * 8u + gtid.x),
        int(gid.y * 8u + gtid.y),
        int(((gid.z & 1u) << 3u) + gtid.z));
    int3 texel = int3(meta.AtlasOriginAndFlags.xyz) + int3(1, 1, 1) + local;

    Texture3D<float2> divSolidTex = ResourceDescriptorHeap[gRoot.DivSolidSrv];
    if (divSolidTex.Load(int4(texel, 0)).g >= 63.5f)
    {
        return;
    }

    float3 worldP = brickOrigin + (float3(local) + 0.5f) * dx;
    float rawDt = isfinite(p.SimDtParams.x) ? p.SimDtParams.x : 0.0f;
    float dt = clamp(rawDt, 0.0f, 0.05f);
    float dtScale = clamp(dt * 60.0f, 0.0f, 2.0f);

    RWTexture3D<float4> scalarTex = ResourceDescriptorHeap[gRoot.ScalarUav];
    RWTexture3D<float4> velTex = ResourceDescriptorHeap[gRoot.VelUav];

    float4 sc = scalarTex[texel];
    sc = select(isfinite(sc), max(sc, 0.0f), float4(0.0f, 0.0f, 0.0f, 0.0f));
    float4 vel = velTex[texel];
    vel = select(isfinite(vel), vel, float4(0.0f, 0.0f, 0.0f, 0.0f));
    bool modified = false;

    for (uint k = 0u; k < count; k++)
    {
        FluidInjector inj = injectors[sInjIdx[k]];
        uint modeFlags = asuint(inj.PosBModeFlags.w);
        uint mode = modeFlags & 0xFFu;
        uint flags = (modeFlags >> 24u) & 0xFFu;
        float3 pA = inj.PosARadius.xyz;
        float3 pB = (mode == 1u || mode == 2u) ? inj.PosBModeFlags.xyz : pA;
        if (!all(isfinite(pA)) || !all(isfinite(pB)) || !isfinite(inj.PosARadius.w) || inj.PosARadius.w <= 0.0f)
        {
            continue;
        }
        float radius = clamp(inj.PosARadius.w, 0.15f, 256.0f);
        float3 dir = all(isfinite(inj.VelDirSpeed.xyz)) ? inj.VelDirSpeed.xyz : float3(0.0f, 0.0f, 0.0f);
        float speed = isfinite(inj.VelDirSpeed.w) ? clamp(inj.VelDirSpeed.w, -120.0f, 120.0f) : 0.0f;
        float coneParam = isfinite(inj.TintAndConeParams.w) ? max(inj.TintAndConeParams.w, 0.0f) : 0.0f;
        float4 sootDustTempFuel = select(
            isfinite(inj.SootDustTempFuel),
            clamp(inj.SootDustTempFuel, float4(0.0f, 0.0f, 0.0f, 0.0f), float4(16.0f, 16.0f, 6.0f, 8.0f)),
            float4(0.0f, 0.0f, 0.0f, 0.0f));

        float w = 0.0f;
        float3 velAdd = float3(0.0f, 0.0f, 0.0f);

        if (mode == 0u)
        {
            // Sphere with 2-octave fBM radial warp & divergence-free turbulent eddy swirl
            float3 d = worldP - pA;
            float dist = length(d);
            if (dist < radius * 1.35f)
            {
                float turbFreq = 1.65f / max(0.75f, radius);
                float3 timeShift = float3(0.0f, -p.WorldOriginAndTime.w * 0.35f, 0.0f);
                float nWarp = FluidFbm2(worldP * turbFreq + pA * 0.37f + timeShift);
                float rNorm = (dist / radius) + nWarp * 0.34f;
                if (rNorm < 1.0f)
                {
                    float u = max(0.0f, rNorm);
                    w = (1.0f - u * u) * (1.0f - u * u);
                    float3 vDir = dot(dir, dir) > 1e-6f ? dir : (dist > 1e-4f ? d / dist : float3(0.0f, 1.0f, 0.0f));
                    float3 curlEddy = FluidCurlNoise3(worldP * (turbFreq * 1.15f) + pA * 0.29f);
                    velAdd = vDir * speed + curlEddy * max(3.5f, abs(speed) * 0.55f);
                }
            }
        }
        else if (mode == 1u)
        {
            // Capsule
            float3 ab = pB - pA;
            float abLen2 = dot(ab, ab);
            float t = abLen2 > 1e-6f ? clamp(dot(worldP - pA, ab) / abLen2, 0.0f, 1.0f) : 0.0f;
            float3 closest = pA + ab * t;
            float3 d = worldP - closest;
            float dist = length(d);
            if (dist < radius)
            {
                float u = dist / radius;
                w = (1.0f - u * u) * (1.0f - u * u);
                float3 vDir = dot(dir, dir) > 1e-6f ? dir : (abLen2 > 1e-6f ? ab * rsqrt(abLen2) : float3(0.0f, 1.0f, 0.0f));
                velAdd = vDir * speed;
            }
        }
        else if (mode == 2u)
        {
            // ConeJet
            float3 ab = pB - pA;
            float abLen = length(ab);
            float jetLen = max(0.5f, abLen);
            float3 jDir = abLen > 1e-4f ? (ab / abLen) : (dot(dir, dir) > 1e-6f ? normalize(dir) : float3(0.0f, 1.0f, 0.0f));
            float3 d = worldP - pA;
            float axial = dot(d, jDir);
            if (axial >= -0.5f * dx && axial <= jetLen * 1.15f)
            {
                float t = clamp(axial / jetLen, 0.0f, 1.15f);
                float3 perp = d - jDir * axial;
                float perpLen = length(perp);
                float coneR = max(dx, radius * (0.45f + max(0.1f, coneParam) * t));
                if (perpLen < coneR)
                {
                    float rN = perpLen / coneR;
                    float aFall = smoothstep(-0.5f * dx, 0.15f * jetLen, axial) * (1.0f - smoothstep(0.65f, 1.15f, t));
                    w = aFall * exp(-rN * rN * 2.2f);
                    float3 perpDir = perpLen > 1e-4f ? (perp / perpLen) : float3(0.0f, 0.0f, 0.0f);
                    float3 jetVec = jDir + perpDir * (0.30f * t);
                    float jetVecLen = length(jetVec);
                    velAdd = (jetVecLen > 1e-5f ? (jetVec / jetVecLen) : jDir) * speed;
                }
            }
        }
        else if (mode == 3u)
        {
            // ShockShell with fBM shell-radius perturbation & turbulent curl swirl
            float3 d = worldP - pA;
            float dist = length(d);
            float thick = max(dx * 1.5f, coneParam);
            float turbFreq = 1.35f / max(1.0f, radius);
            float shellWarp = FluidFbm2(worldP * turbFreq + pA * 0.23f);
            float dShell = (dist - radius * (1.0f + shellWarp * 0.18f)) / thick;
            if (abs(dShell) < 2.5f)
            {
                w = exp(-dShell * dShell);
                float3 rDir = dist > 1e-4f ? (d / dist) : float3(0.0f, 1.0f, 0.0f);
                float3 curlEddy = FluidCurlNoise3(worldP * (turbFreq * 1.1f) + pA * 0.41f);
                velAdd = rDir * speed + curlEddy * (abs(speed) * 0.42f);
            }
        }
        else
        {
            // GroundDustRing (mode == 4u) with 2-octave fBM lobed billow & turbulent swirl
            float3 d = worldP - pA;
            float rXZ = length(d.xz);
            float ringH = max(dx * 2.0f, coneParam);
            if (rXZ < radius * 1.45f && d.y >= -dx && d.y <= ringH * 1.65f)
            {
                float turbFreq = 1.5f / max(1.2f, radius);
                float3 timeShift = float3(0.0f, -p.WorldOriginAndTime.w * 0.25f, 0.0f);
                float nWarp = FluidFbm2(worldP * turbFreq + pA * 0.31f + timeShift);
                float rNorm = max(0.0f, (rXZ / radius) + nWarp * 0.28f);
                float localH = max(dx, ringH * (1.0f + 0.30f * nWarp));
                float rFall = exp(-rNorm * rNorm * 1.45f) * (1.0f - smoothstep(0.08f, 1.38f, rNorm));
                float hRatio = max(0.0f, d.y) / max(localH, 1e-4f);
                float hFall = exp(-hRatio * hRatio * 1.4f);
                w = rFall * hFall;
                float2 xzDir = rXZ > 1e-3f ? (d.xz / rXZ) : float2(1.0f, 0.0f);
                float3 curlEddy = FluidCurlNoise3(worldP * (turbFreq * 0.95f) + pA * 0.19f);
                velAdd = normalize(float3(xzDir.x, 0.34f, xzDir.y)) * speed + curlEddy * max(3.0f, abs(speed) * 0.45f);
            }
        }

        w = isfinite(w) ? saturate(w) : 0.0f;
        velAdd = SanitizeInjectVelocity(velAdd);

        if (w > 1e-4f)
        {
            modified = true;
            float sScale = ((flags & 2u) != 0u) ? 1.0f : dtScale;
            if ((flags & 1u) == 0u)
            {
                sc += sootDustTempFuel * (w * sScale);
            }
            vel.xyz += velAdd * (w * dtScale);
        }
    }

    if (modified)
    {
        sc = select(
            isfinite(sc),
            clamp(sc, float4(0.0f, 0.0f, 0.0f, 0.0f), float4(16.0f, 16.0f, 6.0f, 8.0f)),
            float4(0.0f, 0.0f, 0.0f, 0.0f));
        vel.xyz = SanitizeInjectVelocity(vel.xyz);
        scalarTex[texel] = sc;
        velTex[texel] = float4(vel.xyz, 0.0f);
    }
}
