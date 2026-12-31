// SM 6.6 Bindless Fensalir Splash Atmosphere + 3D Heightfield-Raymarched Ferrofluid Mirror Shader
// - True 6-level R16G16B16A16_Float multi-mip Karis-downsampled bloom (zero rings, zero banding)
// - 3D heightfield-raymarched C2 Quintic Perlin ferrofluid (28 steps + 5 binary refinement)
// - Exact analytic derivatives + R = reflect(rd, N) projected onto vertical cathedral plane
// - Razor-sharp mip-0 cathedralTex curved-mirror reflections + additive bloom glow
// - Cheap 2-octave drifting volumetric marsh fog + notched rim-lit lily pads
// - ZERO fake GGX pinpoint lights!

struct SplashWaterConstants
{
    uint CathedralSrv;
    uint SamplerIdx;
    float Width;
    float Height;
    float TimeSeconds;
    float HorizonY;
    float BloomStrength;
    uint EnvMapSrv;
    uint CathedralBloomSrv;
    uint BloomMaxMip;
};

ConstantBuffer<SplashWaterConstants> gSplash : register(b0);

struct PsIn
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

// Gentle ~14-degree cross-wave rotation so ripples stay sleek horizontal ribbons (no circular blobs!)
static const float2x2 kOctRot = float2x2(
    0.97f, -0.24f,
    0.24f,  0.97f);

float Sq(float x)
{
    return x * x;
}

float3 SrgbToLinear(float3 c)
{
    float3 lo = c / 12.92f;
    float3 hi = pow(max((c + 0.055f) / 1.055f, 0.0f), 2.4f);
    return lerp(lo, hi, step(0.04045f, c));
}

float3 LinearToSrgb(float3 c)
{
    c = max(c, 0.0f);
    float3 lo = c * 12.92f;
    float3 hi = 1.055f * pow(max(c, 1e-6f), 1.0f / 2.4f) - 0.055f;
    return lerp(lo, hi, step(0.0031308f, c));
}

float3 FilmTonemap(float3 x)
{
    x = max(x, 0.0f);
    return (x * (2.51f * x + 0.03f)) / (x * (2.43f * x + 0.59f) + 0.14f);
}

float2 HashGrad(int2 ip)
{
    uint h = (uint)ip.x * 374761393u + (uint)ip.y * 668265263u;
    h = (h ^ (h >> 13)) * 1274126177u;
    h ^= (h >> 16);
    float ang = (float)(h & 65535u) * (6.28318530718f / 65536.0f);
    return float2(cos(ang), sin(ang));
}

// C2-continuous 2D Quintic Gradient (Perlin) Noise with EXACT analytic derivatives.
// Returns float3(value, dValue/dx, dValue/dy).
float3 Perlin2DGrad(float2 p)
{
    float2 pi = floor(p);
    int2 ip = (int2)pi;
    float2 f = p - pi;

    float2 u  = f * f * f * (f * (f * 6.0f - 15.0f) + 10.0f);
    float2 du = 30.0f * f * f * (f * (f - 2.0f) + 1.0f);

    float2 ga = HashGrad(ip + int2(0, 0));
    float2 gb = HashGrad(ip + int2(1, 0));
    float2 gc = HashGrad(ip + int2(0, 1));
    float2 gd = HashGrad(ip + int2(1, 1));

    float va = dot(ga, f - float2(0.0f, 0.0f));
    float vb = dot(gb, f - float2(1.0f, 0.0f));
    float vc = dot(gc, f - float2(0.0f, 1.0f));
    float vd = dot(gd, f - float2(1.0f, 1.0f));

    float k0 = va;
    float k1 = vb - va;
    float k2 = vc - va;
    float k3 = va - vb - vc + vd;

    float val = k0 + k1 * u.x + k2 * u.y + k3 * u.x * u.y;
    float2 grad = ga
        + u.x * (gb - ga)
        + u.y * (gc - ga)
        + u.x * u.y * (ga - gb - gc + gd)
        + du * float2(k1 + k3 * u.y, k2 + k3 * u.x);

    return float3(val, grad.x, grad.y);
}

// 3D world-space C2 Quintic Perlin ferrofluid heightfield with EXACT analytic derivatives.
// 3 smooth viscous liquid-obsidian octaves (elongated organically for silky S-curved reflections):
//   - Octave 0: broad rolling ferrofluid swells (active all the way to the horizon!)
//   - Octave 1: medium curved cross-ridges (gently Nyquist-bandlimited via fpZ)
//   - Octave 2: crisp subtle capillary ripples (gently Nyquist-bandlimited via fpZ)
// Returns float3(height, dh/dx, dh/dz).
float3 EvalFerrofluid3D(float2 xz, float t, float fpZ)
{
    float h = 0.0f;
    float2 g = 0.0f;

    // Octave 0: broad rolling liquid-obsidian swells — NEVER zeroed out at the horizon!
    {
        const float2 s = float2(0.28f, 0.40f);
        const float amp = 0.082f;
        float2 p = xz * s + float2(t * 0.08f, -t * 0.22f);
        float3 n = Perlin2DGrad(p);
        h += n.x * amp;
        g += n.yz * (s * amp);
    }

    // Octave 1: medium S-curving liquid ridges (gently Nyquist-bandlimited as grazing angle flattens)
    {
        const float2 s = float2(0.60f, 0.92f);
        float fPx = fpZ * 0.72f;
        float w = exp(-1.5f * Sq(fPx));
        const float amp = 0.032f;
        if (w > 0.005f)
        {
            float2 p = mul(kOctRot, xz * s) + float2(-t * 0.11f + 11.3f, -t * 0.34f - 5.7f);
            float3 n = Perlin2DGrad(p);
            h += n.x * (amp * w);
            g += mul(n.yz, kOctRot) * (s * amp * w);
        }
    }

    // Octave 2: fine glossy capillary ripples (gently Nyquist-bandlimited via fpZ)
    {
        const float2 s = float2(1.18f, 1.92f);
        float fPx = fpZ * 1.35f;
        float w = exp(-2.0f * Sq(fPx));
        const float amp = 0.0095f;
        if (w > 0.005f)
        {
            float2 p = mul(kOctRot, mul(kOctRot, xz * s)) + float2(t * 0.09f - 23.1f, -t * 0.48f + 17.4f);
            float3 n = Perlin2DGrad(p);
            h += n.x * (amp * w);
            g += mul(mul(n.yz, kOctRot), kOctRot) * (s * amp * w);
        }
    }

    // Mild crest rounding keeps peaks glossy & liquid while preserving crisp slope curvature
    const float k = 1.6f;
    float denom = 1.0f + k * h * h;
    float shaped = h / denom;
    float dShaped = (1.0f - k * h * h) / (denom * denom);
    return float3(shaped, g.x * dShaped, g.y * dShaped);
}

float3 FresnelSchlick(float cosTheta, float3 f0)
{
    float t = saturate(1.0f - cosTheta);
    float t2 = t * t;
    return f0 + (1.0f - f0) * (t2 * t2 * t);
}

float2 DirToEquirect(float3 d)
{
    float phi = atan2(d.x, d.z);
    float theta = asin(clamp(d.y, -1.0f, 1.0f));
    return float2(phi * (0.5f / 3.14159265f) + 0.5f, 0.5f - theta * (1.0f / 3.14159265f));
}

float3 FresnelSchlickRoughness(float cosTheta, float3 f0, float roughness)
{
    float t = saturate(1.0f - cosTheta);
    float t2 = t * t;
    float3 maxR = max(float3(1.0f - roughness, 1.0f - roughness, 1.0f - roughness), f0);
    return f0 + (maxR - f0) * (t2 * t2 * t);
}

float3 SampleCathedralLinear(Texture2D<float4> tex, SamplerState smp, float2 uv)
{
    float2 cUv = clamp(uv, float2(0.001f, 0.001f), float2(0.999f, 0.999f));
    return SrgbToLinear(tex.SampleLevel(smp, cUv, 0.0f).rgb);
}

// Continuous hardware mip lookup spanning cathedralTex (effective mip 0)
// through cathedralBloomTex mips 0..BloomMaxMip (effective mips 1..6).
float3 SampleCathedralFiltered(
    Texture2D<float4> cathedralTex,
    Texture2D<float4> bloomTex,
    SamplerState smp,
    float2 uv,
    float effectiveMip)
{
    float2 cUv = clamp(uv, float2(0.001f, 0.001f), float2(0.999f, 0.999f));
    float maxEff = (float)gSplash.BloomMaxMip + 1.0f;
    float m = clamp(effectiveMip, 0.0f, maxEff);
    if (m <= 1.0f)
    {
        float3 sharp = SrgbToLinear(cathedralTex.SampleLevel(smp, cUv, 0.0f).rgb);
        float3 m0 = bloomTex.SampleLevel(smp, cUv, 0.0f).rgb;
        return lerp(sharp, m0, m);
    }
    return bloomTex.SampleLevel(smp, cUv, m - 1.0f).rgb;
}

// True multi-mip Karis-downsampled emissive bloom (6 hardware trilinear fetches = 64px velvety glow!)
float3 SampleCathedralBloom(Texture2D<float4> bloomTex, SamplerState smp, float2 uv, float strength)
{
    float2 cUv = clamp(uv, float2(0.001f, 0.001f), float2(0.999f, 0.999f));
    float maxMip = (float)gSplash.BloomMaxMip;

    float3 m0 = bloomTex.SampleLevel(smp, cUv, min(0.0f, maxMip)).rgb;
    float3 m1 = bloomTex.SampleLevel(smp, cUv, min(1.0f, maxMip)).rgb;
    float3 m2 = bloomTex.SampleLevel(smp, cUv, min(2.0f, maxMip)).rgb;
    float3 m3 = bloomTex.SampleLevel(smp, cUv, min(3.0f, maxMip)).rgb;
    float3 m4 = bloomTex.SampleLevel(smp, cUv, min(4.0f, maxMip)).rgb;
    float3 m5 = bloomTex.SampleLevel(smp, cUv, min(5.0f, maxMip)).rgb;

    float3 b0 = max(m0 - 0.045f, 0.0f);
    float3 b1 = max(m1 - 0.044f, 0.0f);
    float3 b2 = max(m2 - 0.040f, 0.0f);
    float3 b3 = max(m3 - 0.032f, 0.0f);
    float3 b4 = max(m4 - 0.024f, 0.0f);
    float3 b5 = max(m5 - 0.016f, 0.0f);

    // Subtle warm champagne-amber halo around sparse edge glints (r > g > b)
    float3 gSample = m0 * 0.65f + m1 * 0.35f;
    float goldWeight = saturate((gSample.r - gSample.b) * 2.2f) * saturate((gSample.g - gSample.b) * 1.5f);
    float3 goldBoost = float3(1.10f, 0.78f, 0.34f) * (goldWeight * 0.22f);

    float3 sum = b0 * 0.44f + b1 * 0.38f + b2 * 0.34f + b3 * 0.30f + b4 * 0.26f + b5 * 0.20f + goldBoost;
    return sum * strength;
}

// Deep subtle petrol-teal atmospheric void (#010306 corners -> #03090c mid -> #071820 dome)
// dialed carefully for ACES filmic toe so outer corners stay dark mysterious obsidian!
float4 EvaluateUpperShroud(float2 uv, float t)
{
    float dx = abs(uv.x - 0.5f);
    float aspect = gSplash.Width / max(gSplash.Height, 1.0f);
    float2 domeDelta = float2((uv.x - 0.5f) * aspect * 0.90f, (uv.y - gSplash.HorizonY * 0.72f) * 1.10f);
    float domeR = length(domeDelta);

    // Subtle petrol-teal air dome matching GT's dark cinematic value range
    float domeMid = exp(-Sq(domeR / 0.56f));
    float domeCore = exp(-Sq(domeR / 0.30f));
    float3 cornerVoid = float3(0.0003f, 0.0010f, 0.0020f);
    float3 midTeal    = float3(0.0012f, 0.0038f, 0.0056f);
    float3 coreTeal   = float3(0.0032f, 0.0108f, 0.0160f);
    float3 airMass = lerp(cornerVoid, midTeal, domeMid);
    airMass = lerp(airMass, coreTeal, domeCore);

    // Soft drifting wispy petrol-teal mist veiling mid-lower flanks and upper spire tips
    float n0 = Perlin2DGrad(float2(uv.x * 4.4f + t * 0.014f, uv.y * 6.0f - t * 0.009f)).x;
    float n1 = Perlin2DGrad(mul(kOctRot, float2(uv.x * 9.6f - t * 0.020f, uv.y * 13.0f + t * 0.012f))).x;
    float mist = saturate(0.46f + 0.64f * (n0 * 0.68f + n1 * 0.32f));
    mist = smoothstep(0.20f, 0.92f, mist);

    float flankMist = exp(-Sq((uv.y - (gSplash.HorizonY - 0.12f)) / 0.14f)) * exp(-Sq((dx - 0.24f) / 0.17f));
    float upperMask = smoothstep(0.50f, 0.08f, uv.y) * exp(-Sq(dx / 0.22f));
    float3 wispCol = float3(0.0036f, 0.0115f, 0.0168f) * mist * (flankMist * 1.15f + upperMask * 0.55f);

    // Lighter veil preserves crisp spire glass rims & recessed runes while softly fading upper tips!
    float beamClear = exp(-Sq(dx / 0.0046f));
    float upperVeil = smoothstep(0.42f, 0.03f, uv.y) * smoothstep(0.36f, 0.08f, dx);
    float sideVeil = smoothstep(0.055f, 0.22f, dx);
    float veilAlpha = saturate((upperVeil * (0.14f + 0.28f * sideVeil) * (0.58f + 0.42f * mist)) * (1.0f - beamClear));

    return float4(airMass + wispCol, veilAlpha);
}

// Cheap 2-octave scrolled Perlin drifting marsh mist (cold petrol-teal flanks + localized dusty rose plumes)
float3 EvaluateMarshFog(float2 uv, float t, float waterMode)
{
    float dx = abs(uv.x - 0.5f);
    float dyH = uv.y - gSplash.HorizonY;

    float fogBand = exp(-Sq((dyH + 0.016f) / 0.072f));
    float lowSkim = exp(-Sq((dyH - 0.002f) / 0.024f));
    if (fogBand < 0.004f && lowSkim < 0.004f)
    {
        return 0.0f;
    }

    float n0 = Perlin2DGrad(float2(uv.x * 5.6f + t * 0.028f, uv.y * 10.2f - t * 0.014f)).x;
    float n1 = Perlin2DGrad(mul(kOctRot, float2(uv.x * 12.4f - t * 0.044f, uv.y * 19.0f + t * 0.018f))).x;
    float wisp = saturate(0.44f + 0.88f * (n0 * 0.66f + n1 * 0.34f));
    wisp = pow(max(smoothstep(0.20f, 0.90f, wisp), 1e-6f), 1.45f);

    // Cold petrol-teal misty flank veil (zero magenta flood in the water!)
    float mistZone = exp(-Sq((dx - 0.34f) / 0.19f));
    float3 fogCol = float3(0.016f, 0.036f, 0.052f) * mistZone * 1.15f;

    if (waterMode < 0.5f)
    {
        // Tight localized dusty-rose mist plumes ONLY above the horizon (separated by dark troughs!)
        float p0 = exp(-Sq((dx - 0.146f) / 0.018f));
        float p1 = exp(-Sq((dx - 0.214f) / 0.024f));
        float p2 = exp(-Sq((dx - 0.294f) / 0.019f));
        float cyanCore = exp(-Sq(dx / 0.022f));
        fogCol += float3(0.06f, 0.42f, 0.54f) * cyanCore * 0.30f;
        fogCol += float3(0.68f, 0.15f, 0.34f) * (p0 * 0.38f + p1 * 0.52f + p2 * 0.34f);
    }

    return fogCol * (fogBand * 0.82f + lowSkim * 0.54f) * wisp;
}

float3 VolumetricAtmosphere(float2 uv, float t)
{
    float dx = abs(uv.x - 0.5f);
    float dyH = uv.y - gSplash.HorizonY;
    float aboveH = max(-dyH, 0.0f);
    float pulse = 0.97f + 0.03f * sin(t * 0.75f);

    float3 col = 0.0f;

    // Tight teal-cyan radiance behind the frosted crystalline diamond spine (never smears over dark spires!)
    float coreX = exp(-Sq(dx) / 0.00105f);
    float coreY = exp(-Sq((uv.y - (gSplash.HorizonY - 0.16f)) / 0.22f));
    col += float3(0.024f, 0.30f, 0.40f) * (coreX * coreY * 0.34f * pulse);

    // Milky ice-cyan sanctuary glow concentrated INSIDE the overlapping lower diamond panes
    float lowerX = exp(-Sq(dx) / 0.00038f);
    float lowerY = exp(-Sq((uv.y - (gSplash.HorizonY - 0.095f)) / 0.088f));
    col += float3(0.14f, 0.82f, 1.02f) * (lowerX * lowerY * 0.46f * pulse);

    // Narrow super-bright vertical white-cyan needle eruption piercing the dark obsidian dais!
    float daisX = exp(-Sq(dx) / 0.000048f);
    float daisY = exp(-Sq((uv.y - (gSplash.HorizonY - 0.016f)) / 0.034f));
    col += float3(0.88f, 1.56f, 1.72f) * (daisX * daisY * 0.68f * pulse);

    // Crisp narrow vertical needle radiance fading softly near top edge
    float needleX = exp(-Sq(dx) / 0.000038f);
    float needleY = smoothstep(0.0f, 0.65f, uv.y) * smoothstep(gSplash.HorizonY + 0.01f, gSplash.HorizonY - 0.01f, uv.y);
    col += float3(0.14f, 0.62f, 0.80f) * (needleX * needleY * 0.36f);

    // 3 localized vertical dusty-rose / blush-white / muted-plum spire flares with crisp dark troughs!
    float plume0 = exp(-Sq((dx - 0.148f) / 0.010f)); // inner lower flare flanking dais buttress
    float plume1 = exp(-Sq((dx - 0.214f) / 0.015f)); // primary tall flare at Tower B
    float plume2 = exp(-Sq((dx - 0.292f) / 0.011f)); // outer low flare inside Fin E

    float p0Y = exp(-Sq(aboveH / 0.040f));
    float p1Y = exp(-Sq(aboveH / 0.072f));
    float p2Y = exp(-Sq(aboveH / 0.036f));

    // Faint vertical smoky wisp breakup so flares feel like backlit cathedral mist, NOT flat spheres!
    float vWisp = 0.72f + 0.56f * saturate(Perlin2DGrad(float2(uv.x * 28.0f + t * 0.02f, uv.y * 5.2f)).x * 0.5f + 0.5f);

    // Dark negative-space troughs carved cleanly between spire bases so dark obsidian pops in front!
    float trough = 1.0f
        - 0.56f * exp(-Sq((dx - 0.178f) / 0.010f))
        - 0.54f * exp(-Sq((dx - 0.256f) / 0.011f));

    float3 dustyRose = float3(0.76f, 0.14f, 0.36f);
    float3 blushCore = float3(1.00f, 0.74f, 0.86f);
    float3 mutedPlum = float3(0.24f, 0.055f, 0.135f);

    col += dustyRose * (plume0 * p0Y * 0.50f + plume1 * p1Y * 0.66f + plume2 * p2Y * 0.44f) * trough * vWisp * pulse;
    col += blushCore * (plume0 * exp(-Sq(aboveH / 0.014f)) * 0.42f
                      + plume1 * exp(-Sq(aboveH / 0.022f)) * 0.62f
                      + plume2 * exp(-Sq(aboveH / 0.012f)) * 0.34f) * vWisp * pulse;
    // Soft muted plum upper atmospheric bloom above the outer flank cluster
    col += mutedPlum * exp(-Sq((dx - 0.228f) / 0.068f)) * exp(-Sq(aboveH / 0.095f)) * 0.34f;

    // Soft backlit deep petrol-teal marsh mist behind the tall foreground layered reeds
    float mistX = exp(-Sq((dx - 0.38f) / 0.16f));
    float mistY = exp(-Sq(aboveH / 0.024f));
    col += float3(0.010f, 0.028f, 0.040f) * (mistX * mistY * 0.72f);

    // Razor-thin dusty-rose / white horizon lip (brighter across cathedral span!)
    float hLineTight = exp(-Sq(dyH) / 0.0000022f);
    float hLineSoft = exp(-Sq(dyH) / 0.000038f);
    float spanFade = smoothstep(0.49f, 0.14f, dx);
    float cMask = exp(-Sq(dx) / 0.0032f);
    float mMask = (plume0 * 0.90f + plume1 * 1.20f + plume2 * 0.85f) + 0.28f * exp(-Sq((dx - 0.21f) / 0.12f));
    float3 hColor = lerp(float3(0.08f, 0.16f, 0.24f), float3(0.98f, 0.30f, 0.56f), saturate(mMask));
    hColor = lerp(hColor, float3(0.88f, 1.56f, 1.76f), saturate(cMask * 1.48f));
    col += hColor * (hLineTight * 1.08f + hLineSoft * 0.18f) * spanFade;

    return col;
}

// Multi-frequency etched crystal striations, diagonal refraction caustics & weathered obsidian-glass depth
// Strictly masked to lit cathedral pixels so the outer obsidian sky stays razor-clean pitch black!
float3 EvaluateCrystalGrain(float2 uv, float3 baseCol)
{
    float luma = dot(baseCol, float3(0.2126f, 0.7152f, 0.0722f));
    float mask = smoothstep(0.006f, 0.060f, luma);
    if (mask <= 0.001f)
    {
        return 0.0f;
    }

    // 1. High-frequency vertical fluted crystal-grain striations
    float vFine = Perlin2DGrad(uv * float2(220.0f, 22.0f)).x;
    float vMicro = Perlin2DGrad(uv * float2(480.0f, 11.0f)).x;
    float striation = vFine * 0.24f + vMicro * 0.14f;

    // 2. Subtle internal diagonal glass caustics / micro-etching
    float2 dUv = mul(kOctRot, uv * float2(44.0f, 34.0f));
    float c0 = Perlin2DGrad(dUv).x;
    float c1 = Perlin2DGrad(dUv * 2.1f + float2(7.3f, -4.1f)).x;
    float caustic = (1.0f - abs(c0 * 0.68f + c1 * 0.32f) * 2.0f);
    caustic = smoothstep(0.26f, 0.90f, caustic) * 0.34f;

    // 3. Organic smoky weathered-glass luminance variation (breaks flat vector gradients in D1/monoliths!)
    float cloud = Perlin2DGrad(uv * float2(22.0f, 16.0f) + float2(3.1f, 9.7f)).x;
    float depthMod = cloud * 0.42f;

    // Keep razor-bright core highlights crisp while etching mid-tone glass richly
    float midTone = 1.0f - smoothstep(0.75f, 1.85f, luma);
    return baseCol * clamp(mask * midTone * (striation + caustic + depthMod), -0.58f, 0.72f);
}

float3 EvaluateMarshPads(float2 uv, float t, inout float waterOccl)
{
    // Crisp, flat-perspective dark matte slate-teal lily pads with notched circular SDF,
    // thin directional rim-light facing center cyan/rose horizon, and dark contact occlusion!
    float3 outCol = 0.0f;
    float aspect = gSplash.Width / max(gSplash.Height, 1.0f);
    float2 horizonDir = normalize(float2((0.5f - uv.x) * aspect, -(uv.y - gSplash.HorizonY) * 1.4f));

    // (cx, cy, radius, notchAngle, roseMix)
    const float pads[8][5] = {
        { 0.198f, 0.892f, 0.015f,  0.55f, 0.12f },
        { 0.242f, 0.922f, 0.024f, -0.78f, 0.06f },
        { 0.296f, 0.880f, 0.012f,  2.15f, 0.00f },
        { 0.322f, 0.948f, 0.020f,  1.25f, 0.00f },
        { 0.688f, 0.894f, 0.013f, -2.35f, 0.00f },
        { 0.728f, 0.930f, 0.023f,  0.92f, 0.10f },
        { 0.786f, 0.902f, 0.016f,  2.55f, 0.24f },
        { 0.838f, 0.944f, 0.021f, -1.45f, 0.18f }
    };

    [unroll]
    for (int i = 0; i < 8; i++)
    {
        float2 c = float2(pads[i][0], pads[i][1]);
        c.y += sin(t * 0.45f + i * 1.9f) * 0.0005f;
        float r = pads[i][2];
        float notchAng = pads[i][3];
        float roseMix = pads[i][4];

        // Foreshortened flat perspective disc coords
        float2 p = float2((uv.x - c.x) * aspect * 0.50f, (uv.y - c.y) * 4.2f) / r;
        float len = length(p);
        if (len > 1.38f)
        {
            continue;
        }

        // Rotate into notch frame to carve a crisp V-shaped lily pad notch!
        float ca = cos(notchAng);
        float sa = sin(notchAng);
        float2 pn = float2(ca * p.x + sa * p.y, -sa * p.x + ca * p.y);
        float notchDist = abs(pn.y) - max(pn.x, 0.0f) * 0.42f;
        float notchCut = smoothstep(-0.04f, 0.09f, notchDist + step(pn.x, 0.0f) * 1.5f);

        // Soft dark contact occlusion shadow on water directly beneath pad edge
        float shadow = (1.0f - smoothstep(0.88f, 1.34f, len)) * (0.28f + 0.72f * notchCut);
        waterOccl = min(waterOccl, lerp(1.0f, 0.22f, shadow));

        // Crisp matte leaf silhouette SDF (no feathered glowing ellipse!)
        float disc = (1.0f - smoothstep(0.90f, 1.01f, len)) * notchCut;
        if (disc > 0.001f)
        {
            // Subtle organic matte leaf vein micro-variation
            float vein = Perlin2DGrad(p * 3.8f + float2(i * 4.3f, i * 1.7f)).x;
            float3 matteBase = lerp(float3(0.0032f, 0.0105f, 0.0155f), float3(0.0075f, 0.0225f, 0.0305f), saturate(0.5f + vein * 0.6f));
            // Subtle darker interior radial dip
            matteBase *= lerp(0.75f, 1.12f, smoothstep(0.15f, 0.90f, len));

            // Thin crisp directional rim-light strictly facing center cyan/rose horizon (subtle physical sheen!)
            float2 n2 = p / max(len, 1e-4f);
            float facing = saturate(dot(n2, horizonDir) * 0.72f + 0.34f);
            float edge = smoothstep(0.81f, 0.93f, len) * (1.0f - smoothstep(0.96f, 1.02f, len));
            float3 rimTint = lerp(float3(0.09f, 0.44f, 0.58f), float3(0.58f, 0.19f, 0.36f), roseMix);
            float3 padCol = matteBase + rimTint * (edge * facing * 0.34f);

            // Solidly occlude underlying bright reflections (matte physical leaf on water!)
            waterOccl = min(waterOccl, lerp(1.0f, 0.04f, disc));
            outCol += padCol * disc;
        }
    }

    // Tiny pinpoint warm champagne-amber firefly specks nestled in the outer reeds
    const float2 sparks[6] = {
        float2(0.046f, 0.916f), float2(0.104f, 0.956f), float2(0.148f, 0.918f),
        float2(0.808f, 0.922f), float2(0.868f, 0.946f), float2(0.934f, 0.928f)
    };
    [unroll]
    for (int s = 0; s < 6; s++)
    {
        float2 d = (uv - sparks[s]) * float2(aspect, 1.0f);
        float twinkle = 0.62f + 0.38f * sin(t * 1.9f + s * 2.7f);
        float pt = exp(-dot(d, d) / 0.0000022f);
        outCol += float3(1.18f, 0.84f, 0.38f) * (pt * 0.68f * twinkle);
    }

    return outCol;
}

float4 main(PsIn input) : SV_Target0
{
    Texture2D<float4> cathedralTex = ResourceDescriptorHeap[gSplash.CathedralSrv];
    Texture2D<float4> bloomTex = ResourceDescriptorHeap[gSplash.CathedralBloomSrv];
    SamplerState smp = SamplerDescriptorHeap[gSplash.SamplerIdx];

    float2 uv = input.Uv;
    float t = gSplash.TimeSeconds;
    float hY = gSplash.HorizonY;
    float aspect = gSplash.Width / max(gSplash.Height, 1.0f);

    if (uv.y <= hY)
    {
        float3 baseCol = SampleCathedralLinear(cathedralTex, smp, uv);
        baseCol += EvaluateCrystalGrain(uv, baseCol);
        float3 bloom = SampleCathedralBloom(bloomTex, smp, uv, gSplash.BloomStrength * 0.82f);
        float3 atmo = VolumetricAtmosphere(uv, t);
        float3 fog = EvaluateMarshFog(uv, t, 0.0f);
        float4 shroud = EvaluateUpperShroud(uv, t);

        // Softly shroud upper spires as they retreat into petrol-teal mist; ONLY central beam pierces crisply to y=0!
        float dxCenter = abs(uv.x - 0.5f);
        float needleKeep = exp(-Sq(dxCenter / 0.0042f));
        float topFade = smoothstep(0.015f, 0.24f, uv.y) * 0.88f + 0.12f;
        float skyMask = lerp(topFade, 1.0f, needleKeep);

        // Composite spires over petrol-teal air mass, softly veiling upper/outer tips without killing the beam
        float3 spireCol = (baseCol * skyMask + bloom * skyMask);
        float3 linearCol = shroud.rgb * (1.0f - saturate(dot(spireCol, float3(0.3f, 0.5f, 0.2f)) * 1.4f));
        spireCol = lerp(spireCol, shroud.rgb * 1.25f, shroud.a * 0.58f);
        linearCol += spireCol + atmo + fog * 0.85f;
        float3 mapped = LinearToSrgb(FilmTonemap(linearCol * 1.08f));
        return float4(saturate(mapped), 1.0f);
    }

    // -------------------------------------------------------------------------
    // True 3D Heightfield-Raymarched Curved-Mirror Ferrofluid Water
    // -------------------------------------------------------------------------
    float dy = max(uv.y - hY, 0.0005f);
    float v = saturate(dy / max(1.0f - hY, 0.001f));
    float dx = abs(uv.x - 0.5f);

    const float3 ro = float3(0.0f, 1.45f, 0.0f);
    const float fovX = 0.94f;
    const float fovY = 1.24f;
    const float tanHalfFovX = aspect * fovX;
    const float tanHalfFovY = fovY;
    float px = (uv.x - 0.5f) * aspect;
    float3 rd = normalize(float3(px * fovX, -dy * fovY, 1.0f));
    float invRdy = 1.0f / min(rd.y, -1e-4f);

    // Analytic ray differential for gentle Nyquist bandlimiting of octaves 1 & 2 only
    float pixelAngle = fovY / max(gSplash.Height, 1.0f);
    float invAbsRdy = 1.0f / max(abs(rd.y), 0.024f);

    // 3D heightfield raymarch slab bounding all 3 octaves (max|h| <= ~0.125m)
    const float kSlabH = 0.13f;
    const float kMaxDist = 360.0f;
    float tStart = clamp((kSlabH - ro.y) * invRdy, 0.0f, kMaxDist);
    float tEnd   = clamp((-kSlabH - ro.y) * invRdy, min(tStart + 0.1f, kMaxDist), kMaxDist);

    float hitT = clamp(-ro.y * invRdy, 0.0f, kMaxDist);
    float prevT = tStart;
    float3 hitSample = float3(0.0f, 0.0f, 0.0f);
    bool didHit = false;

    const int kSteps = 32;
    [loop]
    for (int i = 1; i <= kSteps; i++)
    {
        float f = (float)i / (float)kSteps;
        float currT = lerp(tStart, tEnd, f);
        float3 pos = ro + rd * currT;
        float fpZ = max(pos.z, 0.0f) * pixelAngle * invAbsRdy;
        float3 hs = EvalFerrofluid3D(pos.xz, t, fpZ);
        if (pos.y <= hs.x)
        {
            float a = prevT;
            float b = currT;
            hitSample = hs;
            [unroll]
            for (int r = 0; r < 5; r++)
            {
                float m = 0.5f * (a + b);
                float3 mp = ro + rd * m;
                float mFpZ = max(mp.z, 0.0f) * pixelAngle * invAbsRdy;
                float3 ms = EvalFerrofluid3D(mp.xz, t, mFpZ);
                if (mp.y <= ms.x)
                {
                    b = m;
                    hitSample = ms;
                }
                else
                {
                    a = m;
                }
            }
            hitT = b;
            didHit = true;
            break;
        }
        prevT = currT;
    }

    float3 P = ro + rd * hitT;
    float hitFp = max(P.z, 0.0f) * pixelAngle;
    float hitFpZ = hitFp * invAbsRdy;
    if (!didHit)
    {
        hitSample = EvalFerrofluid3D(P.xz, t, hitFpZ);
    }

    // Exact analytic 3D surface normal at raymarched hit point P
    // Boost lateral curvature slightly on the smooth rolling swells for unmistakable liquid S-curves
    // Gentle grazing-angle slope softening keeps the far horizon silky without zeroing out octave 0!
    float seamEase = smoothstep(0.0f, 0.0032f, dy);
    float farSilk = lerp(1.0f, 0.52f, smoothstep(45.0f, 240.0f, max(P.z, 0.0f)));
    float3 N = normalize(float3(
        -hitSample.y * 1.55f * seamEase * lerp(1.0f, 0.72f, 1.0f - farSilk),
        1.0f,
        -hitSample.z * 0.90f * seamEase * farSilk));
    float3 V = -rd;
    float ndotv = saturate(dot(N, V));

    // Exact 3D reflection vector
    float3 R = reflect(rd, N);

    // Baked 64x32 equirectangular environment map for ambient & grazing obsidian-blue bounce
    Texture2D<float4> envTex = ResourceDescriptorHeap[gSplash.EnvMapSrv];
    float3 envDome = envTex.SampleLevel(smp, DirToEquirect(normalize(float3(R.x, max(R.y, -0.22f), R.z))), 0.0f).rgb;

    // Glossy metallic-black ferrofluid Fresnel (strong grazing chrome-obsidian reflection like w1!)
    float3 F = FresnelSchlick(ndotv, float3(0.06f, 0.08f, 0.10f));
    float crestBoost = 1.25f + 0.95f * pow(1.0f - ndotv, 1.8f);

    // Cold abyssal obsidian-teal water body
    const float3 baseColor = float3(0.0012f, 0.0044f, 0.0080f);
    float3 reflColor = envDome * 0.16f;

    // Real 3D optical projection of R onto the vertical cathedral plane Z_cath
    // If R.y <= 0, the reflected ray points down into the water trough (self-occluded obsidian dark trough!).
    if (R.y > 0.0f)
    {
        const float Z_cath = 380.0f;
        float tCath = max(Z_cath - P.z, 4.0f) / max(R.z, 0.15f);
        float3 hitCath = P + R * tCath;

        float reflU = 0.5f + hitCath.x / (Z_cath * tanHalfFovX);
        float reflV = hY - hitCath.y / (Z_cath * tanHalfFovY);
        float2 reflUv = float2(reflU, reflV);

        float inBoundsX = smoothstep(0.0f, 0.04f, reflUv.x) * smoothstep(1.0f, 0.96f, reflUv.x);
        float inBoundsY = smoothstep(0.0f, 0.04f, reflUv.y) * smoothstep(hY, hY - 0.004f, reflUv.y);
        float liveWeight = saturate(inBoundsX * inBoundsY);

        float2 cUv = clamp(reflUv, float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f));

        // Razor-sharp cathedralTex (mip 0) primary mirror reflection!
        // Blend only mip 0..0.7 of cathedralBloomTex gently for curvature/distance Nyquist AA.
        float distAA = saturate(hitFp * 1.35f) * 0.50f;
        float curvAA = saturate((length(N.xz) - 0.06f) * 0.65f) * 0.25f;
        float sharpMip = clamp(distAA + curvAA, 0.0f, 0.70f);
        float3 sharpRefl = SampleCathedralFiltered(cathedralTex, bloomTex, smp, cUv, sharpMip);
        float3 reflAtmo = VolumetricAtmosphere(cUv, t) * 0.80f;

        // Subtle additive multi-mip bloom glow (mips 1..3) so bright cyan/rose cores glow over razor spires
        float maxMip = (float)gSplash.BloomMaxMip;
        float3 bm1 = max(bloomTex.SampleLevel(smp, cUv, min(1.0f, maxMip)).rgb - 0.028f, 0.0f);
        float3 bm2 = max(bloomTex.SampleLevel(smp, cUv, min(2.0f, maxMip)).rgb - 0.020f, 0.0f);
        float3 bm3 = max(bloomTex.SampleLevel(smp, cUv, min(3.0f, maxMip)).rgb - 0.014f, 0.0f);
        float3 bloomGlow = (bm1 * 0.44f + bm2 * 0.34f + bm3 * 0.22f) * (gSplash.BloomStrength * 0.50f);

        float3 liveRefl = sharpRefl + reflAtmo + bloomGlow;

        // Razor-clean curved dark trough border right across R.y == 0
        float ryMask = smoothstep(0.0f, 0.018f, R.y);
        reflColor = lerp(envDome * 0.20f, liveRefl, liveWeight) * ryMask + envDome * 0.08f * (1.0f - ryMask);
    }

    float3 waterCol = baseColor * (0.28f + 0.42f * (1.0f - v))
        + reflColor * F * crestBoost;

    // Cold petrol-teal horizon mist only (zero diffuse pink fog spill across water flanks)
    waterCol += EvaluateMarshFog(uv, t, 1.0f) * 0.24f;

    // Razor-thin glowing horizon waterline lip matching sky pass
    float horizonBlend = exp(-Sq(dy) / 0.000007f);
    float cSeam = exp(-Sq(dx) / 0.0030f);
    float s0 = exp(-Sq((dx - 0.148f) / 0.009f));
    float s1 = exp(-Sq((dx - 0.214f) / 0.012f));
    float s2 = exp(-Sq((dx - 0.292f) / 0.009f));
    float mSeam = saturate(s0 * 0.96f + s1 * 1.30f + s2 * 0.88f);
    float3 seamCol = lerp(float3(0.06f, 0.14f, 0.22f), float3(0.92f, 0.28f, 0.52f), saturate(mSeam));
    seamCol = lerp(seamCol, float3(0.90f, 1.48f, 1.66f), saturate(cSeam * 1.45f));
    waterCol += seamCol * horizonBlend * smoothstep(0.49f, 0.15f, dx) * 0.58f;

    // Crisp shadow darkening right beneath the solid obsidian stepped dais plinth
    float daisShade = exp(-Sq(dy / 0.012f)) * smoothstep(0.142f, 0.072f, dx) * smoothstep(0.018f, 0.048f, dx);
    waterCol *= lerp(1.0f, 0.16f, daisShade);

    // Crisp flat-perspective dark matte rim-lit lily pads + pinpoint reed embers
    float waterOccl = 1.0f;
    float3 padGlow = EvaluateMarshPads(uv, t, waterOccl);
    waterCol = waterCol * waterOccl + padGlow;

    // Deep abyssal darkening in far bottom corners so lush layered reeds frame the image cleanly
    float cornerDark = smoothstep(0.20f, 0.48f, dx) * smoothstep(0.26f, 0.92f, v);
    waterCol *= lerp(1.0f, 0.20f, cornerDark);

    float3 mapped = LinearToSrgb(FilmTonemap(waterCol * 1.06f));
    return float4(saturate(mapped), 1.0f);
}
