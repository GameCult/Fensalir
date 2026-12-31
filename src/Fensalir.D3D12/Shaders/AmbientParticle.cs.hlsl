// SM 6.6 stateless environmental particle compute shader.
// Ports Aetheria Stardust.compute (Wang hash RandomFirst + Xorshift32 RandomValue + parabola)
// and Rust to Dust weather_precip_process.gdshader (Tri3D / aetheriaCurl + rain/snow velocity).

struct AmbientRoot
{
    uint ParamsSrv;   // 0
    uint ParticleUav; // 1
};

ConstantBuffer<AmbientRoot> gRoot : register(b0);

struct AmbientParticleParams
{
    float3 CameraPos;
    float Spacing;

    float3 WindVelocity;
    float TimeSeconds;

    float3 Tint;
    float Intensity;

    float4 RoofBounds; // xy = minXZ, z = worldExtent, w = invWorldExtent

    float FloorHeight;
    float CeilingHeight;
    float MinSize;
    float MaxSize;

    float Period;
    float Phase;
    float MaxDistance;
    float HeightExponent;

    uint Span;
    uint Layers;
    uint Mode; // 0=Stardust, 1=Rain, 2=Snow, 3=Ash, 4=Dust
    uint MaxParticles;
};

struct AmbientParticleGpu
{
    float3 Position;
    float Size;
    float3 Velocity;
    float Alpha;
    float3 Color;
    float Seed;
};

static const float UINT_MAXF = 4294967290.0f;
static const float HASHSCALE = 0.1031f;
static const uint GRID_OFFSET = 65535u;

// Aetheria Stardust.compute verbatim RNG
float RandomFirst(inout uint rngState, uint a, uint b)
{
    a = (a ^ 61u) ^ (a >> 16u);
    a *= 9u;
    a = a ^ (a >> 4u);
    a *= 0x27d4eb2du;
    a = a ^ (a >> 15u);

    b -= (b << 6u);
    b ^= (a >> 17u);
    b -= (b << 9u);
    b ^= (a << 4u);
    b -= (b << 3u);
    b ^= (b << 10u);
    b ^= (b >> 15u);

    rngState = a ^ b;
    return (float)rngState / UINT_MAXF;
}

float RandomValue(inout uint rngState)
{
    rngState ^= (rngState << 13u);
    rngState ^= (rngState >> 17u);
    rngState ^= (rngState << 5u);
    return (float)rngState / UINT_MAXF;
}

float Hash1(float p)
{
    float3 p3 = frac(p.xxx * HASHSCALE);
    p3 += dot(p3, p3.yzx + 19.19f);
    return frac((p3.x + p3.y) * p3.z);
}

float Fade(float t)
{
    return t * t * t * (t * (t * 6.0f - 15.0f) + 10.0f);
}

float Grad(float h, float p)
{
    int i = (int)(1e4f * h);
    return (i & 1) == 0 ? p : -p;
}

float PerlinNoise1D(float p)
{
    float pi = floor(p);
    float pf = p - pi;
    float w = Fade(pf);
    return lerp(Grad(Hash1(pi), pf), Grad(Hash1(pi + 1.0f), pf - 1.0f), w) * 2.0f;
}

float Parabola(float x, float k)
{
    return pow(max(0.0f, 4.0f * x * (1.0f - x)), k);
}

// Rust to Dust weather_precip_process.gdshader verbatim curl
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

[numthreads(128, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    StructuredBuffer<AmbientParticleParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    RWStructuredBuffer<AmbientParticleGpu> outParticles = ResourceDescriptorHeap[gRoot.ParticleUav];

    AmbientParticleParams p = paramsBuf[0];
    uint span = max(1u, p.Span);
    uint layers = max(1u, p.Layers);
    uint perLayer = span * span;
    if (perLayer == 0u || p.MaxParticles == 0u)
    {
        return;
    }
    uint total = (layers > p.MaxParticles / perLayer) ? p.MaxParticles : (perLayer * layers);
    if (id.x >= total)
    {
        return;
    }

    uint layer = id.x / perLayer;
    uint inLayer = id.x - layer * perLayer;
    int halfSpan = (int)(span / 2u);
    int ix = (int)(inLayer % span) - halfSpan;
    int iz = (int)(inLayer / span) - halfSpan;

    float spacing = max(0.05f, p.Spacing);
    int xt = (int)floor(p.CameraPos.x / spacing);
    int zt = (int)floor(p.CameraPos.z / spacing);
    uint xp = (uint)(ix + xt + (int)GRID_OFFSET);
    uint zp = (uint)(iz + zt + (int)GRID_OFFSET);
    uint layerSalt = layer * 0x9E3779B9u;

    uint rngState = 0u;
    float r0 = RandomFirst(rngState, xp ^ layerSalt, zp ^ (layer * 0x85EBCA6Bu));
    float rx = RandomValue(rngState);
    float rz = RandomValue(rngState);
    float ry = RandomValue(rngState);
    float rs = RandomValue(rngState);
    float rc = RandomValue(rngState);

    float headroom = max(0.5f, p.CeilingHeight - p.FloorHeight);
    float layerOffset = (float)layer / (float)layers;
    float baseX = (float)(ix + xt) * spacing;
    float baseZ = (float)(iz + zt) * spacing;

    AmbientParticleGpu pt;
    pt.Seed = rs;

    if (p.Mode == 0u)
    {
        // Stardust (Aetheria nebula motes)
        float lifetime = frac(p.Phase + r0);
        float px = baseX + PerlinNoise1D(rx * 1024.0f) * spacing;
        float pz = baseZ + PerlinNoise1D(rz * 1024.0f) * spacing;
        float py = p.FloorHeight + headroom * pow(max(1e-4f, ry), max(0.1f, p.HeightExponent)) +
            PerlinNoise1D(rs * 1024.0f) * (spacing * 0.5f);
        float3 pos = float3(px, py, pz);
        float3 flowVec = AetheriaCurl(pos, 6.0f, 0.25f, p.TimeSeconds) * 2.2f + p.WindVelocity * 0.35f;
        pos -= flowVec * lifetime * p.Period;

        float lifeCurve = Parabola(lifetime, 2.0f);
        pt.Position = pos;
        pt.Velocity = -flowVec;
        pt.Size = lerp(p.MinSize, p.MaxSize, saturate(rs)) * lifeCurve;
        pt.Alpha = lifeCurve * saturate(p.Intensity);
        pt.Color = p.Tint * lerp(0.75f, 1.30f, rc);
    }
    else if (p.Mode == 1u)
    {
        // Rain (fast velocity-stretched streaks)
        float fall = lerp(18.0f, 22.0f, rs);
        float3 vel = float3(p.WindVelocity.x * 0.65f, -fall, p.WindVelocity.z * 0.65f);
        float px = baseX + (rx - 0.5f) * spacing;
        float pz = baseZ + (rz - 0.5f) * spacing;
        float relY = frac(ry + layerOffset - (fall * p.TimeSeconds) / headroom);
        float py = p.FloorHeight + relY * headroom;

        pt.Position = float3(px, py, pz);
        pt.Velocity = vel;
        pt.Size = lerp(p.MinSize, p.MaxSize, rs);
        pt.Alpha = saturate(p.Intensity);
        pt.Color = p.Tint * lerp(0.85f, 1.15f, rc);
    }
    else if (p.Mode == 2u)
    {
        // Snow (curl-fluttering flakes)
        float fall = lerp(1.8f, 3.0f, rs);
        float px = baseX + (rx - 0.5f) * spacing;
        float pz = baseZ + (rz - 0.5f) * spacing;
        float relY = frac(ry + layerOffset - (fall * p.TimeSeconds) / headroom);
        float py = p.FloorHeight + relY * headroom;
        float3 pos = float3(px, py, pz);
        float3 curl = AetheriaCurl(pos, 4.5f, 0.45f, p.TimeSeconds);
        float3 vel = curl * 1.45f + float3(p.WindVelocity.x * 0.42f, -fall, p.WindVelocity.z * 0.42f);
        pos.xz += curl.xz * 0.85f;

        pt.Position = pos;
        pt.Velocity = vel;
        pt.Size = lerp(p.MinSize, p.MaxSize, rs);
        pt.Alpha = saturate(p.Intensity);
        pt.Color = p.Tint * lerp(0.88f, 1.12f, rc);
    }
    else if (p.Mode == 3u)
    {
        // Ash / drifting embers
        float lifetime = frac(p.Phase + r0);
        float fall = lerp(0.35f, 1.25f, rs);
        float px = baseX + (rx - 0.5f) * spacing;
        float pz = baseZ + (rz - 0.5f) * spacing;
        float relY = frac(ry + layerOffset - (fall * p.TimeSeconds) / headroom);
        float py = p.FloorHeight + relY * headroom;
        float3 pos = float3(px, py, pz);
        float3 curl = AetheriaCurl(pos, 3.8f, 0.55f, p.TimeSeconds);
        float3 vel = curl * 1.6f + float3(p.WindVelocity.x * 0.5f, -fall, p.WindVelocity.z * 0.5f);
        pos += curl * 0.65f;

        float lifeCurve = Parabola(lifetime, 1.5f);
        pt.Position = pos;
        pt.Velocity = vel;
        pt.Size = lerp(p.MinSize, p.MaxSize, rs) * lifeCurve;
        pt.Alpha = lifeCurve * saturate(p.Intensity);
        pt.Color = p.Tint * lerp(0.70f, 1.35f, rc);
    }
    else
    {
        // Dust motes
        float lifetime = frac(p.Phase + r0);
        float px = baseX + (rx - 0.5f) * spacing;
        float pz = baseZ + (rz - 0.5f) * spacing;
        float py = p.FloorHeight + frac(ry + layerOffset) * headroom;
        float3 pos = float3(px, py, pz);
        float3 curl = AetheriaCurl(pos, 5.0f, 0.25f, p.TimeSeconds);
        float3 vel = curl * 0.45f + p.WindVelocity * 0.15f;
        pos += curl * 0.55f;

        float lifeCurve = Parabola(lifetime, 2.0f);
        pt.Position = pos;
        pt.Velocity = vel;
        pt.Size = lerp(p.MinSize, p.MaxSize, rs) * lifeCurve;
        pt.Alpha = lifeCurve * saturate(p.Intensity);
        pt.Color = p.Tint * lerp(0.80f, 1.20f, rc);
    }

    outParticles[id.x] = pt;
}
