// SM 6.6 Bindless Fensalir Splash Atmosphere + Hardware-Mipmapped Ferrofluid Water Shader
// - True 6-level R16G16B16A16_Float multi-mip Karis-downsampled bloom (zero rings, zero banding)
// - Hardware-mipmapped water reflections blending sharp cathedralTex with cathedralBloomTex mips
// - Continuous logarithmic-perspective C2 Quintic Perlin ferrofluid (zero horizon shelf, zero aliasing)
// - Uniform analytic ray-differential pixel footprint & residual variance AA (zero quad artifacts)
// - Cheap 2-octave drifting volumetric marsh fog (cyan sanctuary core + magenta outer wings)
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

// Continuous multi-octave C2 Quintic Perlin ferrofluid evaluated in smooth logarithmic
// perspective space so ripples widen organically from fine silky horizon bands to sleek
// horizontal liquid-obsidian ribbons with crisp capillary slicing and ZERO sub-pixel aliasing.
// Returns float4(height, dh/dpX, dh/dpY, filteredRoughnessVar).
float4 EvalFerrofluidPersp(float2 pWave, float t, float2 fp)
{
    float h = 0.0f;
    float2 g = 0.0f;
    float filteredVar = 0.0f;

    // Octave 0: broad sleek horizontal liquid-obsidian swells
    {
        const float2 s = float2(0.88f, 2.05f);
        float fPx = length(fp * s);
        float w = exp(-14.0f * Sq(max(fPx - 0.055f, 0.0f)));
        const float amp = 0.42f;
        float2 p = pWave * s + float2(t * 0.05f, -t * 0.28f);
        float3 n = Perlin2DGrad(p);
        h += n.x * (amp * w);
        g += n.yz * (s * amp * w);
        filteredVar += (1.0f - w) * 0.08f;
    }

    // Octave 1: organic horizontal ribbon breaks (gentle 14-deg cross-angle prevents blobs)
    {
        const float2 s = float2(1.62f, 3.85f);
        float fPx = length(fp * s);
        float w = exp(-16.0f * Sq(max(fPx - 0.050f, 0.0f)));
        const float amp = 0.26f;
        if (w > 0.01f)
        {
            float2 p = mul(kOctRot, pWave * s) + float2(-t * 0.08f + 11.3f, -t * 0.44f - 5.7f);
            float3 n = Perlin2DGrad(p);
            h += n.x * (amp * w);
            g += mul(n.yz, kOctRot) * (s * amp * w);
        }
        filteredVar += (1.0f - w) * 0.07f;
    }

    // Octave 2: crisp capillary horizontal striations (Nyquist-faded cleanly at horizon)
    {
        const float2 s = float2(2.85f, 7.20f);
        float fPx = length(fp * s);
        float w = exp(-18.0f * Sq(max(fPx - 0.048f, 0.0f)));
        const float amp = 0.14f;
        if (w > 0.01f)
        {
            float2 p = mul(kOctRot, mul(kOctRot, pWave * s)) + float2(t * 0.11f - 23.1f, -t * 0.62f + 17.4f);
            float3 n = Perlin2DGrad(p);
            h += n.x * (amp * w);
            g += mul(mul(n.yz, kOctRot), kOctRot) * (s * amp * w);
        }
        filteredVar += (1.0f - w) * 0.05f;
    }

    // Octave 3: fine high-frequency horizontal capillary slicing (splits center cyan into staggered zigzag slivers!)
    {
        const float2 s = float2(1.55f, 12.60f);
        float fPx = length(fp * s);
        float w = exp(-20.0f * Sq(max(fPx - 0.052f, 0.0f)));
        const float amp = 0.095f;
        if (w > 0.01f)
        {
            float2 p = pWave * s + float2(-t * 0.06f + 37.9f, -t * 0.78f - 13.2f);
            float3 n = Perlin2DGrad(p);
            h += n.x * (amp * w);
            g += n.yz * (s * amp * w);
        }
        filteredVar += (1.0f - w) * 0.04f;
    }

    // Mild crest rounding keeps glints liquid without turning troughs mushy
    float k = 0.22f;
    float denom = 1.0f + k * h * h;
    float shaped = h / denom;
    float dShaped = (1.0f - k * h * h) / (denom * denom);
    return float4(shaped, g.x * dShaped, g.y * dShaped, saturate(filteredVar));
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
    // Seamless Hardware-Mipmapped Perspective Ferrofluid Water Reflections
    // -------------------------------------------------------------------------
    float dy = max(uv.y - hY, 0.0005f);
    float v = saturate(dy / max(1.0f - hY, 0.001f));
    float dx = abs(uv.x - 0.5f);

    const float fovX = 0.94f;
    const float fovY = 1.24f;
    float px = (uv.x - 0.5f) * aspect;
    float3 rd = normalize(float3(px * fovX, -dy * fovY, 1.0f));

    // Smooth logarithmic-perspective wave coordinates:
    // - Crisp horizontal capillary zigzag slivers compressed logarithmically toward horizon
    // - Zero 1/dy singularity, zero mirror-smooth band near horizon, zero shelf!
    // - Analytic screen-space pixel footprint (fpX, fpY) — zero 2x2 quad ddx/ddy artifacts!
    const float kPerspScaleX = 5.0f;
    const float kPerspScaleY = 1.85f;
    const float kPerspOffY   = 0.013f;
    float fanX = lerp(1.36f, 0.88f, pow(v, 0.55f));
    float2 pWave = float2(
        (uv.x - 0.5f) * aspect * fanX * kPerspScaleX,
        log(dy + kPerspOffY) * kPerspScaleY);

    float fpX = (aspect * fanX * kPerspScaleX) / max(gSplash.Width, 1.0f);
    float fpY = kPerspScaleY / max((dy + kPerspOffY) * gSplash.Height, 1.0f);
    float2 fp = float2(fpX, fpY);

    float4 wave = EvalFerrofluidPersp(pWave, t, fp);

    // Tight 3-pixel ease right at the razor horizon seam
    float seamEase = smoothstep(0.0f, 0.0040f, dy);

    // Crisp vertical-coherent capillary normals: gentle X keeps spire mirror streaks slim & vertical
    // while strong Z pitch slices reflections into staggered turquoise-cyan zigzag slivers!
    float slopeX = lerp(0.06f, 0.12f, pow(v, 0.62f)) * seamEase;
    float slopeZ = lerp(0.42f, 0.68f, pow(v, 0.56f)) * seamEase;
    float3 N = normalize(float3(
        -wave.y * slopeX,
        1.0f,
        -wave.z * slopeZ));

    // Analytic roughness with residual Nyquist normal-variance AA (zero fireflies!)
    float roughEff = saturate(0.04f + wave.w * 0.34f + lerp(0.07f, 0.03f, v));

    float3 V = -rd;
    // Cold abyssal obsidian-teal water base (#010508 - #051118)
    const float3 baseColor = float3(0.0018f, 0.0068f, 0.0112f);
    const float metallic = 0.94f;
    float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), baseColor, metallic);
    float3 f0Chrome = lerp(f0, float3(0.46f, 0.54f, 0.62f), 0.90f);

    float ndotv = saturate(dot(N, V));
    float3 F_chrome = FresnelSchlickRoughness(ndotv, f0Chrome, roughEff);

    // Mirror reflection vector with sharp pitch-black trough darkening
    float3 R = reflect(rd, N);
    float selfVis = lerp(0.03f, 1.0f, smoothstep(-0.24f, 0.18f, R.y));
    float reflY = max(R.y, 0.002f);
    float reflZ = max(R.z, 0.25f);

    // Baked 64x32 equirectangular environment map for angles outside the cathedral projection
    Texture2D<float4> envTex = ResourceDescriptorHeap[gSplash.EnvMapSrv];
    float3 envDome = envTex.SampleLevel(smp, DirToEquirect(normalize(float3(R.x, max(R.y, -0.15f), R.z))), 0.0f).rgb;

    // Continuous liquid-ribbon reflection projection onto live cathedralTex + mip pyramid
    float mirrorScaleY = lerp(0.96f, 1.32f, v);
    float liquidSwayX = -N.x * (0.013f + 0.022f * v);
    float liquidShiftY = -N.z * (0.011f + 0.024f * v);
    float2 reflUv = float2(
        0.5f + (R.x / reflZ) / (aspect * fovX),
        hY - ((reflY / reflZ) / fovY) * mirrorScaleY);
    float2 baseMirror = float2(
        uv.x + liquidSwayX,
        hY - dy * lerp(0.96f, 1.36f, v) + liquidShiftY);
    float2 blendedUv = lerp(baseMirror, reflUv, lerp(0.11f, 0.20f, v));

    float inBoundsX = smoothstep(0.0f, 0.06f, blendedUv.x) * smoothstep(1.0f, 0.94f, blendedUv.x);
    float inBoundsY = smoothstep(0.0f, 0.06f, blendedUv.y) * smoothstep(hY, hY - 0.01f, blendedUv.y);
    float liveWeight = saturate(inBoundsX * inBoundsY);
    float2 cUv = clamp(blendedUv, float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f));

    // Hardware mipmapped reflection fetch: sharp zigzag slivers in center, zero 1px aliasing dots!
    float centerSharp = exp(-Sq(dx) / 0.0016f);
    float distMip = lerp(0.18f, 0.86f, pow(v, 0.78f));
    float reflMip = clamp(roughEff * 1.85f + distMip * (1.0f - 0.45f * centerSharp) + wave.w * 1.45f, 0.16f, 3.0f);
    float3 reflBase = SampleCathedralFiltered(cathedralTex, bloomTex, smp, cUv, reflMip);
    float3 reflBloom = SampleCathedralBloom(bloomTex, smp, cUv, gSplash.BloomStrength * 0.34f);
    float3 reflAtmo = VolumetricAtmosphere(cUv, t) * 0.68f;
    float3 liveRefl = reflBase + reflBloom + reflAtmo;

    float3 envRefl = lerp(envDome * 0.28f, liveRefl, lerp(0.84f, 0.98f, liveWeight));

    // Crush diffuse flank brightness into cold obsidian-blue; let turquoise-cyan + slim dusty-rose streaks POP!
    float crestMask = smoothstep(-0.22f, 0.24f, wave.x);
    float troughCut = smoothstep(-0.20f, 0.26f, -N.z * 1.50f + wave.x * 0.85f);
    float centerBoost = lerp(1.0f, 3.35f, exp(-Sq(dx) / 0.00086f));
    float streak0 = exp(-Sq((dx - 0.148f) / 0.0072f));
    float streak1 = exp(-Sq((dx - 0.214f) / 0.0096f));
    float streak2 = exp(-Sq((dx - 0.292f) / 0.0074f));
    float roseStreakPop = saturate(streak0 * 0.96f + streak1 * 1.30f + streak2 * 0.88f);
    float outerCalm = lerp(0.34f, 0.96f, max(exp(-Sq(dx) / 0.0062f), roseStreakPop * 0.98f));
    float depthFade = lerp(1.12f, 0.96f, pow(v, 0.85f));

    // Razor high-contrast capillary slicing: bright staggered slivers separated by pitch-black troughs!
    float waveTilt = saturate(0.10f + 2.05f * max(-N.z, 0.0f) + 0.56f * crestMask);
    float waveContrast = lerp(0.025f, 2.38f, pow(waveTilt, 1.54f) * (0.24f + 0.76f * troughCut));
    waveContrast = lerp(0.88f, waveContrast, seamEase);
    float selfVisCenter = lerp(selfVis, max(selfVis, 0.18f), exp(-Sq(dx) / 0.0010f));
    float3 waterCol = baseColor * (0.22f + 0.40f * (1.0f - v))
        + envRefl * F_chrome * selfVisCenter * outerCalm * centerBoost * depthFade * waveContrast;

    // Electric turquoise-cyan shimmer wrapping the central zigzag reflection all the way down
    float centerTurq = exp(-Sq(dx) / 0.00062f) * exp(-Sq(v / 0.92f));
    waterCol += float3(0.08f, 0.78f, 1.04f) * (centerTurq * waveContrast * 0.28f);

    // Slim vertical dusty-rose mirror streaks popping strictly beneath the 3 localized flare points
    float streakFalloff = exp(-Sq(v / 0.56f));
    float3 roseMirror = float3(0.84f, 0.20f, 0.46f) * (roseStreakPop * streakFalloff * waveContrast * 0.24f);
    waterCol += roseMirror;

    // Cold petrol-teal horizon mist only (ZERO diffuse pink fog spill across water flanks!)
    waterCol += EvaluateMarshFog(uv, t, 1.0f) * 0.26f;

    // Razor-thin glowing horizon waterline lip matching sky pass
    float horizonBlend = exp(-Sq(dy) / 0.000010f);
    float cSeam = exp(-Sq(dx) / 0.0030f);
    float mSeam = roseStreakPop;
    float3 seamCol = lerp(float3(0.06f, 0.14f, 0.22f), float3(0.92f, 0.28f, 0.52f), saturate(mSeam));
    seamCol = lerp(seamCol, float3(0.90f, 1.48f, 1.66f), saturate(cSeam * 1.45f));
    waterCol += seamCol * horizonBlend * smoothstep(0.49f, 0.15f, dx) * 0.62f;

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
