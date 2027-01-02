// SM 6.6 GPU DEM + live OBB-colliding rigid-body debris compute step.
// Two entry points: SpawnDebris and StepAndCompact.

static const uint INVALID_BINDLESS = 0xffffffffu;

static const uint DEBRIS_FLAG_ACTIVE = 1u << 0u;
static const uint DEBRIS_FLAG_SLEEPING = 1u << 1u;
static const uint DEBRIS_FLAG_DISABLE_FADE_SHRINK = 1u << 2u;
static const uint DEBRIS_SLEEP_FRAMES_SHIFT = 4u;
static const uint DEBRIS_SLEEP_FRAMES_MASK = 0xFu << DEBRIS_SLEEP_FRAMES_SHIFT;

struct RigidDebrisStepRoot
{
    uint ParamsSrv;        // 0
    uint SpawnSrv;         // 1
    uint ColliderSrv;      // 2
    uint StateUav;         // 3
    uint AliveIndicesUav;  // 4
    uint IndirectArgsUav;  // 5
};

ConstantBuffer<RigidDebrisStepRoot> gRoot : register(b0);

struct RigidDebrisState
{
    float3 Position;
    float Age;

    float3 Velocity;
    float MaxLife;

    float4 Rotation;

    float3 AngularVelocity;
    uint Flags;

    float3 PrevPosition;
    float HeatGlow;

    float4 PrevRotation;

    float3 HalfExtents;
    float PrevAge;

    float3 Albedo;
    float Metallic;

    float Roughness;
    float Scorch;
    float Restitution;
    float Friction;
};

struct RigidDebrisObbCollider
{
    float3 Center;
    float Restitution;

    float4 Rotation;

    float3 HalfExtents;
    float Friction;

    float3 Velocity;
    uint Flags;
};

struct RigidDebrisSpawn
{
    float3 Position;
    float MaxLife;

    float3 Velocity;
    float HeatGlow;

    float4 Rotation;

    float3 AngularVelocity;
    uint PoolIndex;

    float3 HalfExtents;
    uint KindAndFlags;

    float3 Albedo;
    float Metallic;

    float Roughness;
    float Scorch;
    float Restitution;
    float Friction;
};

struct RigidDebrisStepParams
{
    float DeltaTime;
    float TimeSeconds;
    float Gravity;
    float GroundY;

    uint SpawnCount;
    uint MaxDebris;
    uint ColliderCount;
    uint BaseDemSrv;

    uint DeltaHeightSrv;
    uint LinearClampSampler;
    float LinearDrag;
    float AngularDrag;

    float4 DemInfo; // x = demMinY, y = demScaleSpan, z = mapSize, w = demGridRes
    float4 DeltaTileOriginSizeInner;
    float4 DeltaTexGutterBounds;

    float FadeDuration;
    float SleepLinSpeed;
    float SleepAngSpeed;
    uint SleepFrameThreshold;

    float GroundRestitutionScale;
    float GroundFriction;
    float DemNormalStep;
    float BounceMinSpeed;
};

float4 SafeNormalizeQuat(float4 q)
{
    if (any(isnan(q)) || any(isinf(q)))
    {
        return float4(0.0f, 0.0f, 0.0f, 1.0f);
    }
    float lenSq = dot(q, q);
    if (lenSq <= 1e-8f)
    {
        return float4(0.0f, 0.0f, 0.0f, 1.0f);
    }
    return q * rsqrt(lenSq);
}

float4 QuatConjugate(float4 q)
{
    return float4(-q.xyz, q.w);
}

float4 QuatMul(float4 a, float4 b)
{
    return float4(
        a.w * b.xyz + b.w * a.xyz + cross(a.xyz, b.xyz),
        a.w * b.w - dot(a.xyz, b.xyz));
}

float3 RotateVec(float4 q, float3 v)
{
    float3 t = 2.0f * cross(q.xyz, v);
    return v + q.w * t + cross(q.xyz, t);
}

float3 ApplyWorldInvInertia(float4 q, float3 invILocal, float3 vWorld)
{
    float3 vLocal = RotateVec(QuatConjugate(q), vWorld);
    return RotateVec(q, invILocal * vLocal);
}

float3 SanitizeVec3(float3 v, float3 fallback)
{
    return (any(isnan(v)) || any(isinf(v))) ? fallback : v;
}

float3 SupportManifoldLever(float3 ax, float3 ay, float3 az, float3 halfExtents, float3 n)
{
    float minProj = -(halfExtents.x * abs(dot(ax, n))
                    + halfExtents.y * abs(dot(ay, n))
                    + halfExtents.z * abs(dot(az, n)));
    float minHalf = min(halfExtents.x, min(halfExtents.y, halfExtents.z));
    float manifoldEps = max(0.03f, 0.35f * minHalf);

    float3 acc = float3(0.0f, 0.0f, 0.0f);
    uint count = 0u;
    [unroll]
    for (uint i = 0u; i < 8u; i++)
    {
        float sx = ((i & 1u) != 0u) ? 1.0f : -1.0f;
        float sy = ((i & 2u) != 0u) ? 1.0f : -1.0f;
        float sz = ((i & 4u) != 0u) ? 1.0f : -1.0f;
        float3 c = ax * (sx * halfExtents.x) + ay * (sy * halfExtents.y) + az * (sz * halfExtents.z);
        if (dot(c, n) <= minProj + manifoldEps)
        {
            acc += c;
            count++;
        }
    }
    return (count > 0u) ? (acc / float(count)) : float3(0.0f, 0.0f, 0.0f);
}

float2 ToBakedUvWorld(float2 worldXz, RigidDebrisStepParams p)
{
    float2 tileUv = (worldXz - p.DeltaTileOriginSizeInner.xy) / max(1.0f, p.DeltaTileOriginSizeInner.z);
    float texSize = max(1.0f, p.DeltaTexGutterBounds.x);
    float2 bakedPx = clamp(
        tileUv * p.DeltaTileOriginSizeInner.w + p.DeltaTexGutterBounds.y,
        float2(0.5f, 0.5f),
        float2(texSize - 0.5f, texSize - 0.5f));
    return bakedPx / texSize;
}

float SampleBaseDem(float2 worldXz, RigidDebrisStepParams p)
{
    if (p.BaseDemSrv == INVALID_BINDLESS)
    {
        return 0.0f;
    }
    Texture2D<float> baseDem = ResourceDescriptorHeap[p.BaseDemSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[p.LinearClampSampler];
    float mapSize = max(1.0f, p.DemInfo.z);
    float halfArena = mapSize * 0.5f;
    float gridRes = max(2.0f, p.DemInfo.w);
    float maxIdx = gridRes - 1.0f;
    float2 clamped = clamp(worldXz, -halfArena, halfArena);
    float2 demUv = ((clamped + halfArena) / mapSize * maxIdx + 0.5f) / gridRes;
    float raw = baseDem.SampleLevel(clampSamp, demUv, 0.0f);
    if (!isfinite(raw))
    {
        return 0.0f;
    }
    float scaled = (p.DemInfo.y > 0.0f) ? (p.DemInfo.x + raw * p.DemInfo.y) : raw;
    return isfinite(scaled) ? scaled : 0.0f;
}

float SampleDemWorldHeight(float2 worldXz, RigidDebrisStepParams p)
{
    float mapSize = isfinite(p.DemInfo.z) ? max(1.0f, p.DemInfo.z) : 1.0f;
    float halfArena = mapSize * 0.5f;
    float baseH = SampleBaseDem(worldXz, p);
    float hMin = isfinite(p.DeltaTexGutterBounds.z) ? p.DeltaTexGutterBounds.z : -1e4f;
    float hMax = isfinite(p.DeltaTexGutterBounds.w) ? p.DeltaTexGutterBounds.w : 1e4f;
    if (hMax < hMin)
    {
        float tmp = hMin;
        hMin = hMax;
        hMax = tmp;
    }

    // TerrainSurface.vs.hlsl:105-107 applies smoothstep(0, 8, edgeDist) taper on deltaHeight;
    // keep debris > 8m from map edges (or omit DeltaHeightSrv) when matching tiny test DEMs.
    if (p.DeltaHeightSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> deltaTex = ResourceDescriptorHeap[p.DeltaHeightSrv];
        SamplerState clampSamp = SamplerDescriptorHeap[p.LinearClampSampler];
        float2 tileUv = (worldXz - p.DeltaTileOriginSizeInner.xy) / max(1.0f, p.DeltaTileOriginSizeInner.z);
        if (tileUv.x >= 0.0f && tileUv.x <= 1.0f && tileUv.y >= 0.0f && tileUv.y <= 1.0f)
        {
            float edgeDist = halfArena - max(abs(worldXz.x), abs(worldXz.y));
            float taper = smoothstep(0.0f, 8.0f, edgeDist);
            float dhSample = deltaTex.SampleLevel(clampSamp, ToBakedUvWorld(worldXz, p), 0.0f).r;
            float dh = isfinite(dhSample) ? (dhSample * taper) : 0.0f;
            return clamp(baseH + dh, hMin, hMax);
        }
    }
    return clamp(baseH, hMin, hMax);
}

void SampleDemHeightAndNormal(float2 worldXz, RigidDebrisStepParams p, out float h, out float3 n)
{
    float stepM = isfinite(p.DemNormalStep) ? max(0.05f, p.DemNormalStep) : 0.5f;
    h = SampleDemWorldHeight(worldXz, p);
    float hL = SampleDemWorldHeight(worldXz - float2(stepM, 0.0f), p);
    float hR = SampleDemWorldHeight(worldXz + float2(stepM, 0.0f), p);
    float hD = SampleDemWorldHeight(worldXz - float2(0.0f, stepM), p);
    float hU = SampleDemWorldHeight(worldXz + float2(0.0f, stepM), p);
    float3 grad = float3(hL - hR, 2.0f * stepM, hD - hU);
    float gradLenSq = dot(grad, grad);
    n = (isfinite(gradLenSq) && gradLenSq > 1e-8f && all(isfinite(grad)))
        ? grad * rsqrt(gradLenSq)
        : float3(0.0f, 1.0f, 0.0f);
}

bool EvalObbOverlap(
    float3 pos,
    float3 halfExtents,
    float3 ax,
    float3 ay,
    float3 az,
    RigidDebrisObbCollider coll,
    out float3 nWorld,
    out float rDebris,
    out float pen)
{
    nWorld = float3(0.0f, 1.0f, 0.0f);
    rDebris = 0.0f;
    pen = 0.0f;

    if (any(isnan(coll.Center)) || any(isinf(coll.Center))
        || any(isnan(coll.HalfExtents)) || any(isinf(coll.HalfExtents)))
    {
        return false;
    }

    float4 collQ = SafeNormalizeQuat(coll.Rotation);
    float3 collHalf = max(coll.HalfExtents, float3(1e-3f, 1e-3f, 1e-3f));
    float3 qLocal = RotateVec(QuatConjugate(collQ), pos - coll.Center);

    float broadR = length(halfExtents);
    if (any(abs(qLocal) > collHalf + broadR))
    {
        return false;
    }

    float3 cl = clamp(qLocal, -collHalf, collHalf);
    float3 diff = qLocal - cl;
    float d2 = dot(diff, diff);

    if (d2 > 1e-8f)
    {
        float dist = sqrt(d2);
        float3 nLocal = diff / dist;
        nWorld = RotateVec(collQ, nLocal);
        rDebris = halfExtents.x * abs(dot(ax, nWorld))
                + halfExtents.y * abs(dot(ay, nWorld))
                + halfExtents.z * abs(dot(az, nWorld));
        pen = rDebris - dist;
    }
    else
    {
        float ex = collHalf.x - abs(qLocal.x);
        float ey = collHalf.y - abs(qLocal.y);
        float ez = collHalf.z - abs(qLocal.z);
        float3 nLocal;
        float minExit;
        if (ex <= ey && ex <= ez)
        {
            nLocal = float3(qLocal.x < 0.0f ? -1.0f : 1.0f, 0.0f, 0.0f);
            minExit = ex;
        }
        else if (ey <= ez)
        {
            nLocal = float3(0.0f, qLocal.y < 0.0f ? -1.0f : 1.0f, 0.0f);
            minExit = ey;
        }
        else
        {
            nLocal = float3(0.0f, 0.0f, qLocal.z < 0.0f ? -1.0f : 1.0f);
            minExit = ez;
        }
        nWorld = RotateVec(collQ, nLocal);
        rDebris = halfExtents.x * abs(dot(ax, nWorld))
                + halfExtents.y * abs(dot(ay, nWorld))
                + halfExtents.z * abs(dot(az, nWorld));
        pen = minExit + rDebris;
    }

    return pen > 0.0f;
}

void ApplyContactImpulse(
    inout float3 vel,
    inout float3 angVel,
    float4 q,
    float3 invILocal,
    float3 r,
    float3 n,
    float3 bodyVel,
    float restitution,
    float friction,
    float bounceMinSpeed,
    bool dampRestingSpin)
{
    float3 vRel = vel + cross(angVel, r) - bodyVel;
    float vN = dot(vRel, n);
    if (vN < 0.0f)
    {
        float3 rXn = cross(r, n);
        float3 invI_rXn = ApplyWorldInvInertia(q, invILocal, rXn);
        float denomN = 1.0f + dot(n, cross(invI_rXn, r));

        float safeRestitution = isfinite(restitution) ? clamp(restitution, 0.0f, 0.99f) : 0.0f;
        float safeFriction = isfinite(friction) ? clamp(friction, 0.0f, 10.0f) : 0.5f;
        float e = (vN < -bounceMinSpeed) ? safeRestitution : 0.0f;
        float rawJ = -(1.0f + e) * vN / max(denomN, 1e-6f);
        float j = isfinite(rawJ) ? max(0.0f, rawJ) : 0.0f;
        float3 impN = n * j;
        vel += impN;
        angVel += ApplyWorldInvInertia(q, invILocal, cross(r, impN));

        float3 vAfterN = vel + cross(angVel, r) - bodyVel;
        float3 vTan = vAfterN - n * dot(vAfterN, n);
        float vTanLen = length(vTan);
        if (isfinite(vTanLen) && vTanLen > 1e-5f)
        {
            float3 tDir = vTan / vTanLen;
            float3 rXt = cross(r, tDir);
            float denomT = 1.0f + dot(tDir, cross(ApplyWorldInvInertia(q, invILocal, rXt), r));
            float rawJt = -vTanLen / max(denomT, 1e-6f);
            float jt = isfinite(rawJt) ? clamp(rawJt, -safeFriction * j, safeFriction * j) : 0.0f;
            float3 impT = tDir * jt;
            vel += impT;
            angVel += ApplyWorldInvInertia(q, invILocal, cross(r, impT));
        }
    }

    if (dampRestingSpin && abs(vN) < bounceMinSpeed)
    {
        float vnCom = dot(vel, n);
        if (vnCom < 0.0f)
        {
            vel -= n * vnCom;
        }
        angVel *= 0.65f;
    }
}

[numthreads(64, 1, 1)]
void SpawnDebris(uint3 id : SV_DispatchThreadID)
{
    StructuredBuffer<RigidDebrisStepParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    StructuredBuffer<RigidDebrisSpawn> spawns = ResourceDescriptorHeap[gRoot.SpawnSrv];
    RWStructuredBuffer<RigidDebrisState> states = ResourceDescriptorHeap[gRoot.StateUav];

    RigidDebrisStepParams p = paramsBuf[0];
    if (id.x >= p.SpawnCount)
    {
        return;
    }

    RigidDebrisSpawn sp = spawns[id.x];
    if (sp.PoolIndex >= p.MaxDebris)
    {
        return;
    }

    float4 q = SafeNormalizeQuat(sp.Rotation);
    float3 halfExtents = max(SanitizeVec3(sp.HalfExtents, float3(0.1f, 0.1f, 0.1f)), float3(1e-3f, 1e-3f, 1e-3f));
    float3 pos = SanitizeVec3(sp.Position, float3(0.0f, 0.0f, 0.0f));
    float3 vel = SanitizeVec3(sp.Velocity, float3(0.0f, 0.0f, 0.0f));
    float3 angVel = SanitizeVec3(sp.AngularVelocity, float3(0.0f, 0.0f, 0.0f));
    float maxLife = (isnan(sp.MaxLife) || isinf(sp.MaxLife)) ? 1.0f : max(0.01f, sp.MaxLife);

    RigidDebrisState st;
    st.Position = pos;
    st.Age = 0.0f;
    st.Velocity = vel;
    st.MaxLife = maxLife;
    st.Rotation = q;
    st.AngularVelocity = angVel;
    st.Flags = DEBRIS_FLAG_ACTIVE | (sp.KindAndFlags & ~(DEBRIS_FLAG_ACTIVE | DEBRIS_FLAG_SLEEPING | DEBRIS_SLEEP_FRAMES_MASK));
    st.PrevPosition = pos;
    st.HeatGlow = (isnan(sp.HeatGlow) || isinf(sp.HeatGlow)) ? 0.0f : max(0.0f, sp.HeatGlow);
    st.PrevRotation = q;
    st.HalfExtents = halfExtents;
    st.PrevAge = 0.0f;
    st.Albedo = saturate(SanitizeVec3(sp.Albedo, float3(0.5f, 0.5f, 0.5f)));
    st.Metallic = (isnan(sp.Metallic) || isinf(sp.Metallic)) ? 0.0f : saturate(sp.Metallic);
    st.Roughness = (isnan(sp.Roughness) || isinf(sp.Roughness)) ? 0.8f : clamp(sp.Roughness, 0.05f, 1.0f);
    st.Scorch = (isnan(sp.Scorch) || isinf(sp.Scorch)) ? 0.0f : saturate(sp.Scorch);
    st.Restitution = (isnan(sp.Restitution) || isinf(sp.Restitution)) ? 0.3f : clamp(sp.Restitution, 0.0f, 0.99f);
    st.Friction = (isnan(sp.Friction) || isinf(sp.Friction)) ? 0.5f : max(0.0f, sp.Friction);

    states[sp.PoolIndex] = st;
}

[numthreads(64, 1, 1)]
void StepAndCompact(uint3 id : SV_DispatchThreadID)
{
    StructuredBuffer<RigidDebrisStepParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    StructuredBuffer<RigidDebrisObbCollider> colliders = ResourceDescriptorHeap[gRoot.ColliderSrv];
    RWStructuredBuffer<RigidDebrisState> states = ResourceDescriptorHeap[gRoot.StateUav];
    RWStructuredBuffer<uint> aliveIndices = ResourceDescriptorHeap[gRoot.AliveIndicesUav];
    RWStructuredBuffer<uint> indirectArgs = ResourceDescriptorHeap[gRoot.IndirectArgsUav];

    RigidDebrisStepParams p = paramsBuf[0];
    if (id.x >= p.MaxDebris)
    {
        return;
    }

    RigidDebrisState st = states[id.x];
    if ((st.Flags & DEBRIS_FLAG_ACTIVE) == 0u)
    {
        return;
    }

    // Critical TAA invariant: snapshot previous pose before early return / sleep / integration.
    st.PrevPosition = SanitizeVec3(st.Position, float3(0.0f, 0.0f, 0.0f));
    st.PrevRotation = SafeNormalizeQuat(st.Rotation);
    st.PrevAge = isfinite(st.Age) ? st.Age : 0.0f;

    float dt = (isnan(p.DeltaTime) || isinf(p.DeltaTime)) ? 0.0f : clamp(p.DeltaTime, 0.0f, 0.1f);
    float maxLife = max(0.01f, st.MaxLife);
    float age = st.PrevAge + dt;
    if (age >= maxLife)
    {
        st.Flags &= ~DEBRIS_FLAG_ACTIVE;
        st.Age = age;
        states[id.x] = st;
        return;
    }
    st.Age = age;

    bool sleeping = (st.Flags & DEBRIS_FLAG_SLEEPING) != 0u;
    uint sleepFrames = (st.Flags >> DEBRIS_SLEEP_FRAMES_SHIFT) & 0xFu;

    if (dt > 0.0f)
    {
        float3 pos = st.Position;
        float3 vel = st.Velocity;
        float4 q = st.PrevRotation;
        float3 angVel = st.AngularVelocity;
        float3 halfExtents = max(st.HalfExtents, float3(1e-3f, 1e-3f, 1e-3f));

        float3 ax = RotateVec(q, float3(1.0f, 0.0f, 0.0f));
        float3 ay = RotateVec(q, float3(0.0f, 1.0f, 0.0f));
        float3 az = RotateVec(q, float3(0.0f, 0.0f, 1.0f));

        bool hasDem = (p.BaseDemSrv != INVALID_BINDLESS) || (p.DeltaHeightSrv != INVALID_BINDLESS);

        if (sleeping)
        {
            if (p.ColliderCount > 0u)
            {
                for (uint c = 0u; c < p.ColliderCount; c++)
                {
                    float3 dummyN;
                    float dummyR;
                    float dummyPen;
                    if (EvalObbOverlap(pos, halfExtents, ax, ay, az, colliders[c], dummyN, dummyR, dummyPen))
                    {
                        sleeping = false;
                        sleepFrames = 0u;
                        break;
                    }
                }
            }

            if (sleeping && (hasDem || p.GroundY > -1e4f))
            {
                float hWake = p.GroundY;
                float3 nWake = float3(0.0f, 1.0f, 0.0f);
                if (hasDem)
                {
                    SampleDemHeightAndNormal(pos.xz, p, hWake, nWake);
                }
                float supportRWake = halfExtents.x * abs(dot(ax, nWake))
                                   + halfExtents.y * abs(dot(ay, nWake))
                                   + halfExtents.z * abs(dot(az, nWake));
                float penWake = supportRWake - (pos.y - hWake) * nWake.y;
                if (abs(penWake) > 0.05f)
                {
                    sleeping = false;
                    sleepFrames = 0u;
                }
            }
        }

        if (!sleeping)
        {
            vel.y += p.Gravity * dt;
            vel *= max(0.0f, 1.0f - p.LinearDrag * dt);
            angVel *= max(0.0f, 1.0f - p.AngularDrag * dt);
            pos += vel * dt;

            float angSpeed = length(angVel);
            if (angSpeed > 1e-6f)
            {
                float halfAngle = 0.5f * angSpeed * dt;
                float3 axis = angVel / angSpeed;
                float4 dq = float4(axis * sin(halfAngle), cos(halfAngle));
                q = SafeNormalizeQuat(QuatMul(dq, q));
            }

            ax = RotateVec(q, float3(1.0f, 0.0f, 0.0f));
            ay = RotateVec(q, float3(0.0f, 1.0f, 0.0f));
            az = RotateVec(q, float3(0.0f, 0.0f, 1.0f));

            float hx = halfExtents.x;
            float hy = halfExtents.y;
            float hz = halfExtents.z;
            float3 invILocal = 3.0f / max(
                float3(hy * hy + hz * hz, hx * hx + hz * hz, hx * hx + hy * hy),
                float3(1e-4f, 1e-4f, 1e-4f));

            bool onGround = false;
            if (hasDem)
            {
                float h;
                float3 n;
                SampleDemHeightAndNormal(pos.xz, p, h, n);

                float supportR = hx * abs(dot(ax, n)) + hy * abs(dot(ay, n)) + hz * abs(dot(az, n));
                float pen = supportR - (pos.y - h) * n.y;
                if (pen > 0.0f)
                {
                    pos += n * pen;
                    float3 r = SupportManifoldLever(ax, ay, az, halfExtents, n);
                    float mu = 0.5f * (st.Friction + p.GroundFriction);
                    ApplyContactImpulse(
                        vel,
                        angVel,
                        q,
                        invILocal,
                        r,
                        n,
                        float3(0.0f, 0.0f, 0.0f),
                        st.Restitution * p.GroundRestitutionScale,
                        mu,
                        p.BounceMinSpeed,
                        true);
                    onGround = true;
                }
            }
            else if (p.GroundY > -1e4f)
            {
                float3 n = float3(0.0f, 1.0f, 0.0f);
                float supportR = hx * abs(ax.y) + hy * abs(ay.y) + hz * abs(az.y);
                float pen = supportR - (pos.y - p.GroundY);
                if (pen > 0.0f)
                {
                    pos.y += pen;
                    float3 r = SupportManifoldLever(ax, ay, az, halfExtents, n);
                    float mu = 0.5f * (st.Friction + p.GroundFriction);
                    ApplyContactImpulse(
                        vel,
                        angVel,
                        q,
                        invILocal,
                        r,
                        n,
                        float3(0.0f, 0.0f, 0.0f),
                        st.Restitution * p.GroundRestitutionScale,
                        mu,
                        p.BounceMinSpeed,
                        true);
                    onGround = true;
                }
            }

            bool hitMovingCollider = false;
            for (uint c = 0u; c < p.ColliderCount; c++)
            {
                RigidDebrisObbCollider coll = colliders[c];
                float3 nWorld;
                float rDebris;
                float pen;
                if (EvalObbOverlap(pos, halfExtents, ax, ay, az, coll, nWorld, rDebris, pen))
                {
                    pos += nWorld * pen;
                    float3 r = SupportManifoldLever(ax, ay, az, halfExtents, nWorld);
                    float collFriction = isfinite(coll.Friction) ? clamp(coll.Friction, 0.0f, 10.0f) : 0.5f;
                    float collRestitution = isfinite(coll.Restitution) ? clamp(coll.Restitution, 0.0f, 1.0f) : 0.35f;
                    float mu = 0.5f * (st.Friction + collFriction);
                    float e = 0.5f * (st.Restitution + collRestitution);
                    float3 collVel = SanitizeVec3(coll.Velocity, float3(0.0f, 0.0f, 0.0f));
                    ApplyContactImpulse(
                        vel,
                        angVel,
                        q,
                        invILocal,
                        r,
                        nWorld,
                        collVel,
                        e,
                        mu,
                        1.0f,
                        false);
                    sleepFrames = 0u;
                    if (dot(collVel, collVel) > 1e-6f)
                    {
                        hitMovingCollider = true;
                    }
                }
            }

            if (onGround && !hitMovingCollider && length(vel) < p.SleepLinSpeed && length(angVel) < p.SleepAngSpeed)
            {
                sleepFrames = min(15u, sleepFrames + 1u);
                if (sleepFrames >= p.SleepFrameThreshold)
                {
                    sleeping = true;
                    vel = float3(0.0f, 0.0f, 0.0f);
                    angVel = float3(0.0f, 0.0f, 0.0f);
                }
            }
            else
            {
                sleepFrames = 0u;
            }

            st.Position = SanitizeVec3(pos, st.PrevPosition);
            st.Velocity = SanitizeVec3(vel, float3(0.0f, 0.0f, 0.0f));
            st.Rotation = SafeNormalizeQuat(q);
            st.AngularVelocity = SanitizeVec3(angVel, float3(0.0f, 0.0f, 0.0f));
        }

        float cooledHeat = st.HeatGlow - dt * 0.22f;
        st.HeatGlow = (isnan(cooledHeat) || isinf(cooledHeat)) ? 0.0f : max(0.0f, cooledHeat);
    }

    st.Position = SanitizeVec3(st.Position, st.PrevPosition);
    st.Velocity = SanitizeVec3(st.Velocity, float3(0.0f, 0.0f, 0.0f));
    st.AngularVelocity = SanitizeVec3(st.AngularVelocity, float3(0.0f, 0.0f, 0.0f));
    st.Rotation = SafeNormalizeQuat(st.Rotation);

    st.Flags = (st.Flags & ~(DEBRIS_FLAG_SLEEPING | DEBRIS_SLEEP_FRAMES_MASK))
             | (sleeping ? DEBRIS_FLAG_SLEEPING : 0u)
             | ((sleepFrames & 0xFu) << DEBRIS_SLEEP_FRAMES_SHIFT);
    states[id.x] = st;

    uint slot = 0u;
    InterlockedAdd(indirectArgs[1], 1u, slot);
    if (slot < p.MaxDebris)
    {
        aliveIndices[slot] = id.x;
    }
}
