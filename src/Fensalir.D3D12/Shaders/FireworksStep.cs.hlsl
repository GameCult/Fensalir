// SM 6.6 1M-slot GPU fireworks compute simulator.
// Verbatim physics port of Rust to Dust fireworks_compute.glsl, upgraded with
// GPU-side ClearParticles (zero Upload mirror) and uniform wave-aggregated ExecuteIndirect compaction.

struct FireworksStepRoot
{
    uint ParamsSrv;       // 0
    uint EmitSrv;         // 1
    uint StateUav;        // 2
    uint AliveIndicesUav; // 3
    uint IndirectArgsUav; // 4
};

ConstantBuffer<FireworksStepRoot> gRoot : register(b0);

struct FireworksStepParams
{
    float DeltaTime;
    float SimTime;
    float WindX;
    float WindZ;
    uint EmitCount;
    uint RingCursor;
    uint Capacity;
    uint ActiveCount;
    uint ClearCount;
    uint Pad0;
    uint Pad1;
    uint Pad2;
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

[numthreads(64, 1, 1)]
void ClearParticles(uint3 id : SV_DispatchThreadID)
{
    StructuredBuffer<FireworksStepParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    RWStructuredBuffer<FireworksParticle> states = ResourceDescriptorHeap[gRoot.StateUav];

    FireworksStepParams p = paramsBuf[0];
    if (id.x >= p.ClearCount)
    {
        return;
    }

    states[id.x] = (FireworksParticle)0;
}

[numthreads(64, 1, 1)]
void EmitParticles(uint3 id : SV_DispatchThreadID)
{
    StructuredBuffer<FireworksStepParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    StructuredBuffer<FireworksParticle> emits = ResourceDescriptorHeap[gRoot.EmitSrv];
    RWStructuredBuffer<FireworksParticle> states = ResourceDescriptorHeap[gRoot.StateUav];

    FireworksStepParams p = paramsBuf[0];
    if (id.x >= p.EmitCount)
    {
        return;
    }

    uint cap = max(1u, p.Capacity);
    uint dstSlot = (p.RingCursor + id.x) % cap;
    states[dstSlot] = emits[id.x];
}

[numthreads(64, 1, 1)]
void StepAndCompact(uint3 id : SV_DispatchThreadID)
{
    StructuredBuffer<FireworksStepParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    RWStructuredBuffer<FireworksParticle> states = ResourceDescriptorHeap[gRoot.StateUav];
    RWStructuredBuffer<uint> aliveIndices = ResourceDescriptorHeap[gRoot.AliveIndicesUav];
    RWStructuredBuffer<uint> indirectArgs = ResourceDescriptorHeap[gRoot.IndirectArgsUav];

    FireworksStepParams p = paramsBuf[0];

    bool alive = false;
    if (id.x < p.ActiveCount)
    {
        FireworksParticle st = states[id.x];
        if (st.MaxLife > 0.0f)
        {
            float dt = max(0.0f, p.DeltaTime);
            float age = st.Age + dt;
            if (dt > 0.0f && !(age < st.MaxLife))
            {
                st.Age = age;
                st.MaxLife = 0.0f;
                states[id.x] = st;
            }
            else
            {
                if (dt > 0.0f)
                {
                    st.Age = age;
                    float ageNorm = clamp(age / st.MaxLife, 0.0f, 1.0f);
                    if (st.Subtype >= 6u)
                    {
                        // Type 6: BurstFlashHalo stays anchored at burst apex.
                        st.Velocity = float3(0.0f, 1.0f, 0.0f);
                    }
                    else
                    {
                        float pSeed = (float)(st.PackedSeeds & 0xFFFFu) / 65535.0f;
                        float3 windVel = float3(p.WindX, 0.0f, p.WindZ) * 0.55f;
                        float3 vRel = st.Velocity - windVel;
                        float relSpeed = length(vRel);

                        bool isTrail = (st.Subtype == 1u);
                        float quadCoef = isTrail ? 0.0068f : 0.0042f;
                        float linCoef = isTrail ? 0.30f : 0.18f;
                        float dragStep = min(0.65f, (st.Drag * quadCoef * relSpeed + st.Drag * linCoef) * dt);
                        float3 vel = st.Velocity - vRel * dragStep;

                        float grav = 12.5f;
                        if (isTrail)
                        {
                            // TrailGlitter / GoldenWillow droops gracefully with alpine flutter.
                            grav = 9.5f;
                            float flutter = sin(p.SimTime * (5.0f + pSeed * 4.0f) + pSeed * 25.13f);
                            vel.x += flutter * 0.85f * dt;
                            vel.z += cos(p.SimTime * (4.3f + pSeed * 3.5f) + pSeed * 18.84f) * 0.85f * dt;
                        }
                        else if (st.Subtype == 2u)
                        {
                            // MortarComet wake sparks.
                            grav = 8.5f;
                        }
                        else if (st.Subtype == 4u)
                        {
                            // DragonEggCrackle erratic late micro-pops.
                            grav = 11.0f;
                            if (ageNorm > 0.45f)
                            {
                                float popPhase = sin(age * 46.0f + pSeed * 62.83f);
                                vel.x += popPhase * 8.5f * dt;
                                vel.z += cos(age * 51.0f + pSeed * 41.2f) * 8.5f * dt;
                            }
                        }
                        else if (st.Subtype == 5u)
                        {
                            // GroundMine / RomanCandleFan.
                            grav = 14.0f;
                        }

                        vel.y -= grav * dt;
                        st.Position += vel * dt;
                        st.Velocity = vel;
                    }
                    states[id.x] = st;
                }
                alive = (st.Age < st.MaxLife);
            }
        }
    }

    // Uniform wave-aggregated compaction (executed by every lane without divergent early return).
    uint waveCount = WaveActiveCountBits(alive);
    uint wavePrefix = WavePrefixCountBits(alive);
    uint waveBase = 0u;
    if (WaveIsFirstLane() && waveCount > 0u)
    {
        InterlockedAdd(indirectArgs[1], waveCount, waveBase);
    }
    waveBase = WaveReadLaneFirst(waveBase);

    if (alive)
    {
        uint slot = waveBase + wavePrefix;
        if (slot < p.Capacity)
        {
            aliveIndices[slot] = id.x;
        }
    }
}
