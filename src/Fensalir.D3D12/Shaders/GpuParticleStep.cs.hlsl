// SM 6.6 stateful GPU sparks & microdebris compute shader.
// Verbatim port of Rust to Dust gpu_sparks_process.gdshader.
// Two entry points: SpawnParticles and StepAndCompact.

struct GpuParticleRoot
{
    uint ParamsSrv;         // 0
    uint SpawnSrv;          // 1
    uint StateUav;          // 2
    uint AliveIndicesUav;   // 3
    uint IndirectArgsUav;   // 4
};

ConstantBuffer<GpuParticleRoot> gRoot : register(b0);

struct GpuParticleStepParams
{
    float DeltaTime;
    float TimeSeconds;
    float GroundY;
    float Restitution;
    uint SpawnCount;
    uint MaxParticles;
    uint Pad0;
    uint Pad1;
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
    uint Type;    // 0=VelocitySpark, 1=BuoyantEmber, 2=DustMote, 3=MuzzleStarburst
    uint Active;
    uint Seed;
};

struct GpuParticleSpawn
{
    float3 Position;
    float WidthM;
    float3 Velocity;
    float MaxLife;
    float3 Color;
    float Drag;
    uint Type;
    uint PoolIndex;
    uint Seed;
    uint Pad0;
};

float Tri(float x)
{
    return abs(frac(x) - 0.5f);
}

float3 Tri3(float3 p)
{
    return float3(
        Tri(p.z + Tri(p.y)),
        Tri(p.z + Tri(p.x)),
        Tri(p.y + Tri(p.x)));
}

float3 SafeNorm(float3 v)
{
    float l2 = dot(v, v);
    return l2 > 1e-8f ? v * rsqrt(l2) : float3(0.0f, 1.0f, 0.0f);
}

float3 AetheriaCurl(float3 pos, float flowScale, float scrollSpeed, float t)
{
    float3 field = pos / max(0.5f, flowScale);
    float s1 = t * scrollSpeed;
    float s2 = t * scrollSpeed * 1.61803398875f;
    float3 t1 = SafeNorm(Tri3(field - float3(0.0f, s1, 0.0f)));
    float3 t2 = SafeNorm(Tri3(field * 1.61803398875f - float3(0.0f, s2, 0.0f)));
    return cross(t1, t2);
}

uint HashU32(uint x)
{
    x ^= x >> 16u;
    x *= 0x7FEB352Du;
    x ^= x >> 15u;
    x *= 0x846CA68Bu;
    x ^= x >> 16u;
    return x;
}

float Hash01(uint x)
{
    return (float)(HashU32(x) & 0x00FFFFFFu) / 16777216.0f;
}

[numthreads(64, 1, 1)]
void SpawnParticles(uint3 id : SV_DispatchThreadID)
{
    StructuredBuffer<GpuParticleStepParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    StructuredBuffer<GpuParticleSpawn> spawns = ResourceDescriptorHeap[gRoot.SpawnSrv];
    RWStructuredBuffer<GpuParticleState> states = ResourceDescriptorHeap[gRoot.StateUav];

    GpuParticleStepParams p = paramsBuf[0];
    if (id.x >= p.SpawnCount)
    {
        return;
    }

    GpuParticleSpawn sp = spawns[id.x];
    if (sp.PoolIndex >= p.MaxParticles)
    {
        return;
    }

    GpuParticleState st;
    st.Position = sp.Position;
    st.WidthM = sp.WidthM;
    st.Color = sp.Color;
    st.MaxLife = max(0.01f, sp.MaxLife);
    st.Drag = sp.Drag;
    st.Type = sp.Type;
    st.Active = 1u;
    st.Seed = sp.Seed;

    if (sp.Type >= 3u)
    {
        // Type 3: MuzzleStarburst stays stationary at muzzle
        st.Velocity = 0.0f;
        st.Age = 0.0f;
    }
    else
    {
        uint seed = sp.Seed ^ (sp.PoolIndex * 747796405u) ^ asuint(p.TimeSeconds);
        float r0 = Hash01(seed + 1u);
        float r1 = Hash01(seed + 17u);
        float r2 = Hash01(seed + 53u);
        float r3 = Hash01(seed + 131u);
        float r4 = Hash01(seed + 257u);
        float r5 = Hash01(seed + 509u);

        // Wide log-normal speed dispersion (0.25x..2.8x) + 3D directional chaos
        float gauss = (r0 + r1 - 1.0f) * 1.45f;
        float speedMult = clamp(exp(gauss * 0.72f), 0.25f, 2.80f);
        float baseSpeed = length(sp.Velocity);
        float3 dirJitter = float3(r2 * 2.0f - 1.0f, r4 * 2.0f - 1.0f, r5 * 2.0f - 1.0f);
        float3 vel = sp.Velocity * speedMult + dirJitter * (baseSpeed * 0.30f);

        // Sub-frame birth offset (0..55ms) with immediate curl + gravity advection
        float dt0 = r3 * 0.055f;
        float3 curl0 = AetheriaCurl(st.Position, 3.0f, 0.90f, p.TimeSeconds);
        if (sp.Type == 0u)
        {
            vel += curl0 * (18.0f * dt0);
            vel.y -= 11.0f * dt0;
        }
        else if (sp.Type == 1u)
        {
            vel += curl0 * (14.0f * dt0);
            vel.y += 2.6f * dt0;
        }
        else
        {
            vel += curl0 * (10.0f * dt0);
            vel.y -= 1.2f * dt0;
        }

        st.Velocity = vel;
        st.Position += vel * dt0;
        st.Age = min(st.MaxLife * 0.35f, dt0 * 0.65f);
    }

    states[sp.PoolIndex] = st;
}

[numthreads(64, 1, 1)]
void StepAndCompact(uint3 id : SV_DispatchThreadID)
{
    StructuredBuffer<GpuParticleStepParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    RWStructuredBuffer<GpuParticleState> states = ResourceDescriptorHeap[gRoot.StateUav];
    RWStructuredBuffer<uint> aliveIndices = ResourceDescriptorHeap[gRoot.AliveIndicesUav];
    RWStructuredBuffer<uint> indirectArgs = ResourceDescriptorHeap[gRoot.IndirectArgsUav];

    GpuParticleStepParams p = paramsBuf[0];
    if (id.x >= p.MaxParticles)
    {
        return;
    }

    GpuParticleState st = states[id.x];
    if (st.Active == 0u)
    {
        return;
    }

    float dt = max(0.0f, p.DeltaTime);
    float age = st.Age + dt;
    float maxLife = max(0.01f, st.MaxLife);
    if (age >= maxLife)
    {
        st.Active = 0u;
        st.Age = age;
        states[id.x] = st;
        return;
    }

    st.Age = age;
    if (st.Type >= 3u)
    {
        // Type 3: MuzzleStarburst (stationary HDR flash)
        st.Velocity = 0.0f;
    }
    else
    {
        float3 curl = AetheriaCurl(st.Position, 3.2f, 0.85f, p.TimeSeconds);
        float3 vel = st.Velocity;
        if (st.Type == 0u)
        {
            // Type 0: VelocitySpark
            vel -= vel * min(1.0f, st.Drag * dt);
            vel += curl * (22.0f * dt);
            vel.y -= 11.0f * dt;
        }
        else if (st.Type == 1u)
        {
            // Type 1: BuoyantEmber
            vel -= vel * min(1.0f, st.Drag * dt);
            vel += curl * (15.5f * dt);
            vel.y += 3.0f * dt;
        }
        else
        {
            // Type 2: DustMote
            float dustDrag = max(st.Drag, 3.2f);
            vel -= vel * min(1.0f, dustDrag * dt);
            vel += curl * (11.0f * dt);
            vel.y -= 1.2f * dt;
        }

        float3 nextPos = st.Position + vel * dt;
        if (p.GroundY > -1e4f && nextPos.y < p.GroundY && vel.y < 0.0f)
        {
            nextPos.y = p.GroundY;
            vel.y = -vel.y * p.Restitution;
            vel.xz *= 0.82f;
        }

        st.Position = nextPos;
        st.Velocity = vel;
    }

    states[id.x] = st;

    uint slot = 0u;
    InterlockedAdd(indirectArgs[1], 1u, slot);
    if (slot < p.MaxParticles)
    {
        aliveIndices[slot] = id.x;
    }
}
