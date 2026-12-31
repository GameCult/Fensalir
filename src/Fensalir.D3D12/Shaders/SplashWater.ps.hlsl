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
// horizontal liquid-obsidian ribbons with ZERO mirror-smooth shelf and ZERO sub-pixel aliasing.
// Returns float4(height, dh/dpX, dh/dpY, filteredRoughnessVar).
float4 EvalFerrofluidPersp(float2 pWave, float t, float2 fp)
{
    float h = 0.0f;
    float2 g = 0.0f;
    float filteredVar = 0.0f;

    // Octave 0: broad sleek horizontal liquid-obsidian swells
    {
        const float2 s = float2(0.85f, 1.85f);
        float fPx = length(fp * s);
        float w = exp(-14.0f * Sq(max(fPx - 0.055f, 0.0f)));
        const float amp = 0.44f;
        float2 p = pWave * s + float2(t * 0.05f, -t * 0.30f);
        float3 n = Perlin2DGrad(p);
        h += n.x * (amp * w);
        g += n.yz * (s * amp * w);
        filteredVar += (1.0f - w) * 0.09f;
    }

    // Octave 1: organic horizontal ribbon breaks (gentle 14-deg cross-angle prevents blobs)
    {
        const float2 s = float2(1.55f, 3.30f);
        float fPx = length(fp * s);
        float w = exp(-18.0f * Sq(max(fPx - 0.045f, 0.0f)));
        const float amp = 0.22f;
        if (w > 0.01f)
        {
            float2 p = mul(kOctRot, pWave * s) + float2(-t * 0.08f + 11.3f, -t * 0.46f - 5.7f);
            float3 n = Perlin2DGrad(p);
            h += n.x * (amp * w);
            g += mul(n.yz, kOctRot) * (s * amp * w);
        }
        filteredVar += (1.0f - w) * 0.07f;
    }

    // Octave 2: fine silky capillary striations (automatically Nyquist-faded as horizon compresses)
    {
        const float2 s = float2(2.70f, 5.60f);
        float fPx = length(fp * s);
        float w = exp(-22.0f * Sq(max(fPx - 0.035f, 0.0f)));
        const float amp = 0.09f;
        if (w > 0.01f)
        {
            float2 p = mul(kOctRot, mul(kOctRot, pWave * s)) + float2(t * 0.11f - 23.1f, -t * 0.64f + 17.4f);
            float3 n = Perlin2DGrad(p);
            h += n.x * (amp * w);
            g += mul(mul(n.yz, kOctRot), kOctRot) * (s * amp * w);
        }
        filteredVar += (1.0f - w) * 0.04f;
    }

    // Smooth ferrofluid crest rounding (keeps specular faces silky without spiky pinching)
    float k = 0.30f;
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

    float3 b0 = max(m0 - 0.030f, 0.0f);
    float3 b1 = max(m1 - 0.032f, 0.0f);
    float3 b2 = max(m2 - 0.030f, 0.0f);
    float3 b3 = max(m3 - 0.025f, 0.0f);
    float3 b4 = max(m4 - 0.018f, 0.0f);
    float3 b5 = max(m5 - 0.012f, 0.0f);

    // Subtle warm-gold ember halo around the amber spire sparks (r > g > b)
    float3 gSample = m0 * 0.6f + m1 * 0.4f;
    float goldWeight = saturate((gSample.r - gSample.b) * 2.4f) * saturate((gSample.g - gSample.b) * 1.6f);
    float3 goldBoost = float3(1.18f, 0.72f, 0.22f) * (goldWeight * 0.24f);

    float3 sum = b0 * 0.50f + b1 * 0.44f + b2 * 0.40f + b3 * 0.38f + b4 * 0.36f + b5 * 0.28f + goldBoost;
    return sum * strength;
}

// Ultra-subtle dark smoky charcoal-teal upper-cathedral shroud (zero bright side-blobs, outer sky stays obsidian!)
float4 EvaluateUpperShroud(float2 uv, float t)
{
    float dx = abs(uv.x - 0.5f);
    // Smooth wide dome centered tightly around the cathedral silhouette (no twin blobs!)
    float xMask = exp(-Sq(dx / 0.165f)) * smoothstep(0.35f, 0.18f, dx);
    float yMask = smoothstep(0.58f, 0.34f, uv.y) * smoothstep(0.0f, 0.16f, uv.y);
    float upperVeil = smoothstep(0.50f, 0.06f, uv.y) * smoothstep(0.34f, 0.08f, dx);

    float n0 = Perlin2DGrad(float2(uv.x * 3.8f + t * 0.015f, uv.y * 5.2f - t * 0.010f)).x;
    float n1 = Perlin2DGrad(mul(kOctRot, float2(uv.x * 8.6f - t * 0.022f, uv.y * 11.4f + t * 0.014f))).x;
    float mist = saturate(0.46f + 0.62f * (n0 * 0.68f + n1 * 0.32f));
    mist = smoothstep(0.22f, 0.94f, mist);

    // Very dark smoky obsidian-teal (#030A0F - #07161E) — wraps spires gently without painting blue clouds
    float3 fogCol = lerp(float3(0.0008f, 0.0022f, 0.0036f), float3(0.0026f, 0.0078f, 0.0112f), mist);

    // Veil density softly dissolves upper/outer spire tips while keeping the razor central beam completely clear!
    float beamClear = exp(-Sq(dx / 0.0048f));
    float sideVeil = smoothstep(0.05f, 0.22f, dx);
    float veilAlpha = saturate((upperVeil * (0.28f + 0.42f * sideVeil) * (0.68f + 0.45f * mist)) * (1.0f - beamClear));

    return float4(fogCol * (xMask * yMask * (0.55f + 0.65f * mist)), veilAlpha);
}

// Cheap 2-octave scrolled Perlin drifting marsh fog hugging LOW along the waterline & spire bases
float3 EvaluateMarshFog(float2 uv, float t)
{
    float dx = abs(uv.x - 0.5f);
    float dyH = uv.y - gSplash.HorizonY;

    float fogBand = exp(-Sq((dyH + 0.012f) / 0.068f));
    float lowSkim = exp(-Sq((dyH - 0.004f) / 0.024f));
    if (fogBand < 0.004f && lowSkim < 0.004f)
    {
        return 0.0f;
    }

    float n0 = Perlin2DGrad(float2(uv.x * 5.4f + t * 0.032f, uv.y * 9.5f - t * 0.015f)).x;
    float n1 = Perlin2DGrad(mul(kOctRot, float2(uv.x * 11.8f - t * 0.048f, uv.y * 18.0f + t * 0.020f))).x;
    float wisp = saturate(0.45f + 0.85f * (n0 * 0.66f + n1 * 0.34f));
    wisp = pow(smoothstep(0.20f, 0.92f, wisp), 1.55f);

    float cyanZone = exp(-Sq(dx / 0.095f));
    float magZone  = exp(-Sq((dx - 0.195f) / 0.088f));
    float mistZone = exp(-Sq((dx - 0.37f) / 0.16f));

    float3 fogCol = float3(0.032f, 0.062f, 0.118f) * mistZone * 0.96f
        + float3(0.065f, 0.48f, 0.68f) * cyanZone * 0.40f
        + float3(0.76f, 0.14f, 0.42f) * magZone * 0.38f;

    return fogCol * (fogBand * 0.88f + lowSkim * 0.64f) * wisp;
}

float3 VolumetricAtmosphere(float2 uv, float t)
{
    float dx = abs(uv.x - 0.5f);
    float dyH = uv.y - gSplash.HorizonY;
    float aboveH = max(-dyH, 0.0f);
    float pulse = 0.97f + 0.03f * sin(t * 0.75f);

    float3 col = 0.0f;

    // Soft teal-cyan cathedral radiance behind the crystalline diamond spine (tighter so obsidian spires pop!)
    float coreX = exp(-Sq(dx) / 0.0018f);
    float coreY = exp(-Sq((uv.y - (gSplash.HorizonY - 0.13f)) / 0.22f));
    col += float3(0.018f, 0.28f, 0.40f) * (coreX * coreY * 0.36f * pulse);

    // Rich electric-cyan sanctuary glow inside the lower diamond stack
    float lowerX = exp(-Sq(dx) / 0.00090f);
    float lowerY = exp(-Sq((uv.y - (gSplash.HorizonY - 0.075f)) / 0.095f));
    col += float3(0.07f, 0.85f, 1.15f) * (lowerX * lowerY * 0.44f * pulse);

    // Tight blazing cyan-white flare right at bottom diamond tip / top dais step
    float daisX = exp(-Sq(dx) / 0.00022f);
    float daisY = exp(-Sq((uv.y - (gSplash.HorizonY - 0.012f)) / 0.022f));
    col += float3(0.42f, 1.32f, 1.58f) * (daisX * daisY * 0.42f * pulse);

    // Crisp narrow vertical needle radiance fading softly near top edge
    float needleX = exp(-Sq(dx) / 0.000055f);
    float needleY = smoothstep(0.0f, 0.65f, uv.y) * smoothstep(gSplash.HorizonY + 0.01f, gSplash.HorizonY - 0.01f, uv.y);
    col += float3(0.11f, 0.58f, 0.78f) * (needleX * needleY * 0.38f);

    // Velvety magenta-rose horizon pools flanking the dais
    float magPoolA = exp(-Sq((dx - 0.192f) / 0.052f));
    float magPoolB = exp(-Sq((dx - 0.248f) / 0.072f));
    float magYLow = exp(-Sq(aboveH) / 0.00095f);
    float magYMid = exp(-Sq(aboveH) / 0.0062f);
    col += float3(1.18f, 0.15f, 0.56f) * (magPoolA * magYLow * 0.50f * pulse);
    col += float3(0.42f, 0.07f, 0.30f) * (magPoolB * magYMid * 0.18f * pulse);

    // Soft backlit dark slate-teal marsh mist behind the tall foreground curved reeds (stays obsidian above y=0.45!)
    float mistX = exp(-Sq((dx - 0.39f) / 0.18f));
    float mistY = exp(-Sq(aboveH) / 0.022f);
    col += float3(0.018f, 0.038f, 0.062f) * (mistX * mistY * 0.72f);

    // Razor-sharp luminous horizon beam: white-cyan core -> rose-pink flanks -> misty fade
    float hLineTight = exp(-Sq(dyH) / 0.0000036f);
    float hLineSoft = exp(-Sq(dyH) / 0.000075f);
    float spanFade = smoothstep(0.50f, 0.16f, dx);
    float cMask = exp(-Sq(dx) / 0.0068f);
    float mMask = exp(-Sq((dx - 0.198f) / 0.115f));
    float3 hColor = lerp(float3(0.14f, 0.22f, 0.42f), float3(1.22f, 0.25f, 0.66f), saturate(mMask * 1.18f));
    hColor = lerp(hColor, float3(0.82f, 1.54f, 1.78f), saturate(cMask * 1.38f));
    col += hColor * (hLineTight * 0.94f + hLineSoft * 0.16f) * spanFade;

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

float3 EvaluateMarshPads(float2 uv, float t)
{
    // Organic broken dark glossy marsh lily leaves with faint cyan/blue sheen
    float3 glow = 0.0f;
    float aspect = gSplash.Width / max(gSplash.Height, 1.0f);

    const float4 pads[5] = {
        float4(0.180f, 0.916f, 0.022f, 0.0f),
        float4(0.242f, 0.946f, 0.032f, 0.0f),
        float4(0.308f, 0.898f, 0.016f, 2.0f),
        float4(0.716f, 0.908f, 0.018f, 2.0f),
        float4(0.818f, 0.942f, 0.026f, 2.0f)
    };

    [unroll]
    for (int i = 0; i < 5; i++)
    {
        float2 c = pads[i].xy;
        c.y += sin(t * 0.55f + i * 2.1f) * 0.0008f;
        float r = pads[i].z;
        float2 d = uv - c;
        d.x *= aspect * 0.36f;
        d.y *= 3.8f;
        float dist = length(d) / r;
        float mask = smoothstep(0.20f, 0.85f, Perlin2DGrad(uv * float2(42.0f, 95.0f) + i * 3.7f).x * 0.5f + 0.55f);
        float rim = exp(-Sq((dist - 0.84f) / 0.25f));
        float fill = smoothstep(1.0f, 0.30f, dist);
        float3 tint = (pads[i].w < 0.5f)
            ? float3(0.06f, 0.28f, 0.82f)
            : float3(0.10f, 0.50f, 0.72f);
        glow += tint * (rim * 0.11f + fill * 0.055f) * mask * smoothstep(1.25f, 0.65f, dist);
    }

    // Soft warm amber marsh firefly glows tucked low in the dark reeds
    const float2 sparks[6] = {
        float2(0.054f, 0.916f), float2(0.118f, 0.958f), float2(0.156f, 0.908f),
        float2(0.772f, 0.918f), float2(0.852f, 0.946f), float2(0.922f, 0.930f)
    };
    [unroll]
    for (int s = 0; s < 6; s++)
    {
        float2 d = (uv - sparks[s]) * float2(aspect, 1.0f);
        float twinkle = 0.68f + 0.32f * sin(t * 1.9f + s * 2.7f);
        float pt = exp(-dot(d, d) / 0.000018f);
        glow += float3(1.08f, 0.68f, 0.20f) * (pt * 0.58f * twinkle);
    }

    return glow;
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
        float3 bloom = SampleCathedralBloom(bloomTex, smp, uv, gSplash.BloomStrength);
        float3 atmo = VolumetricAtmosphere(uv, t);
        float3 fog = EvaluateMarshFog(uv, t);
        float4 shroud = EvaluateUpperShroud(uv, t);

        // Softly shroud upper spires as they retreat into misty obsidian; ONLY central beam pierces crisply to y=0!
        float dxCenter = abs(uv.x - 0.5f);
        float needleKeep = exp(-Sq(dxCenter / 0.0046f));
        float topFade = smoothstep(0.015f, 0.24f, uv.y) * 0.88f + 0.12f;
        float skyMask = lerp(topFade, 1.0f, needleKeep);

        // Dampen outer/upper cathedral silhouettes under the smoky indigo veil while keeping the beam sharp
        float3 spireCol = (baseCol * skyMask + bloom * skyMask);
        spireCol = lerp(spireCol, shroud.rgb * 1.15f, shroud.a * 0.62f);

        float3 linearCol = spireCol + atmo + fog * 0.90f + shroud.rgb;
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
    // - Elongated horizontal marsh-lake ribbons (NOT circular blobs!)
    // - Zero 1/dy singularity, zero mirror-smooth band near horizon, zero shelf!
    // - Analytic screen-space pixel footprint (fpX, fpY) — zero 2x2 quad ddx/ddy artifacts!
    const float kPerspScaleX = 4.6f;
    const float kPerspScaleY = 1.65f;
    const float kPerspOffY   = 0.016f;
    float fanX = lerp(1.30f, 0.90f, pow(v, 0.55f));
    float2 pWave = float2(
        (uv.x - 0.5f) * aspect * fanX * kPerspScaleX,
        log(dy + kPerspOffY) * kPerspScaleY);

    float fpX = (aspect * fanX * kPerspScaleX) / max(gSplash.Width, 1.0f);
    float fpY = kPerspScaleY / max((dy + kPerspOffY) * gSplash.Height, 1.0f);
    float2 fp = float2(fpX, fpY);

    float4 wave = EvalFerrofluidPersp(pWave, t, fp);

    // Gentle 4-pixel ease ONLY right at the razor horizon seam (no 30px mirror band!)
    float seamEase = smoothstep(0.0f, 0.0055f, dy);

    // Horizontal ribbon-dominant normals: strong Z pitch breaks spires into silky horizontal
    // bands while gentle X sway keeps the central cyan spine & magenta columns recognizable!
    float slopeX = lerp(0.08f, 0.14f, pow(v, 0.65f)) * seamEase;
    float slopeZ = lerp(0.24f, 0.42f, pow(v, 0.60f)) * seamEase;
    float3 N = normalize(float3(
        -wave.y * slopeX,
        1.0f,
        -wave.z * slopeZ));

    // Analytic roughness with residual Nyquist normal-variance AA (zero fireflies!)
    float roughEff = saturate(0.06f + wave.w * 0.36f + lerp(0.08f, 0.04f, v));

    float3 V = -rd;
    const float3 baseColor = float3(0.008f, 0.012f, 0.018f);
    const float metallic = 0.94f;
    float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), baseColor, metallic);
    float3 f0Chrome = lerp(f0, float3(0.46f, 0.52f, 0.60f), 0.90f);

    float ndotv = saturate(dot(N, V));
    float3 F_chrome = FresnelSchlickRoughness(ndotv, f0Chrome, roughEff);

    // Mirror reflection vector with smooth glossy trough darkening (zero hard-edged black puddles!)
    float3 R = reflect(rd, N);
    float selfVis = lerp(0.22f, 1.0f, smoothstep(-0.32f, 0.16f, R.y));
    float reflY = max(R.y, 0.002f);
    float reflZ = max(R.z, 0.25f);

    // Baked 64x32 equirectangular environment map for angles outside the cathedral projection
    Texture2D<float4> envTex = ResourceDescriptorHeap[gSplash.EnvMapSrv];
    float3 envDome = envTex.SampleLevel(smp, DirToEquirect(normalize(float3(R.x, max(R.y, -0.15f), R.z))), 0.0f).rgb;

    // Continuous liquid-ribbon reflection projection onto live cathedralTex + mip pyramid
    float mirrorScaleY = lerp(0.96f, 1.32f, v);
    float liquidSwayX = -N.x * (0.009f + 0.016f * v);
    float liquidShiftY = -N.z * (0.010f + 0.020f * v);
    float2 reflUv = float2(
        0.5f + (R.x / reflZ) / (aspect * fovX),
        hY - ((reflY / reflZ) / fovY) * mirrorScaleY);
    float2 baseMirror = float2(
        uv.x + liquidSwayX,
        hY - dy * lerp(0.96f, 1.36f, v) + liquidShiftY);
    float2 blendedUv = lerp(baseMirror, reflUv, lerp(0.10f, 0.18f, v));

    float inBoundsX = smoothstep(0.0f, 0.06f, blendedUv.x) * smoothstep(1.0f, 0.94f, blendedUv.x);
    float inBoundsY = smoothstep(0.0f, 0.06f, blendedUv.y) * smoothstep(hY, hY - 0.01f, blendedUv.y);
    float liveWeight = saturate(inBoundsX * inBoundsY);
    float2 cUv = clamp(blendedUv, float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f));

    // Hardware mipmapped reflection fetch: crisp architectural columns + ZERO 1px aliasing dots!
    float distMip = lerp(0.28f, 0.92f, pow(v, 0.75f));
    float reflMip = clamp(roughEff * 2.2f + distMip + wave.w * 1.4f, 0.25f, 3.0f);
    float3 reflBase = SampleCathedralFiltered(cathedralTex, bloomTex, smp, cUv, reflMip);
    float3 reflBloom = SampleCathedralBloom(bloomTex, smp, cUv, gSplash.BloomStrength * 0.48f);
    float3 reflAtmo = VolumetricAtmosphere(cUv, t) * 0.78f;
    float3 liveRefl = reflBase + reflBloom + reflAtmo;

    float3 envRefl = lerp(envDome * 0.55f, liveRefl, lerp(0.84f, 0.98f, liveWeight));

    // Metallic black ferrofluid shading: deep moody obsidian troughs + electric molten ribbons!
    float crestMask = smoothstep(-0.34f, 0.34f, wave.x);
    float centerBoost = lerp(1.0f, 2.75f, exp(-Sq(dx) / 0.0012f));
    float outerCalm = lerp(0.58f, 1.0f, exp(-Sq(dx) / 0.018f));
    float depthFade = lerp(1.06f, 0.88f, pow(v, 0.85f));

    float waveTilt = saturate(0.28f + 1.55f * max(-N.z, 0.0f) + 0.52f * crestMask);
    float waveContrast = lerp(0.18f, 1.92f, pow(waveTilt, 1.28f));
    // Match horizon seam gently ONLY in top 4px so ripples begin immediately below the beam!
    waveContrast = lerp(0.92f, waveContrast, seamEase);
    float selfVisCenter = lerp(selfVis, max(selfVis, 0.50f), exp(-Sq(dx) / 0.0012f));
    float3 waterCol = baseColor * 0.015f + envRefl * F_chrome * selfVisCenter * outerCalm * centerBoost * depthFade * waveContrast;

    // Drifting horizon marsh fog softly skimming the waterline
    waterCol += EvaluateMarshFog(uv, t) * 0.42f;

    // Seamless glowing horizon waterline
    float horizonBlend = exp(-Sq(dy) / 0.000018f);
    float cSeam = exp(-Sq(dx) / 0.0085f);
    float mSeam = exp(-Sq((dx - 0.196f) / 0.115f));
    float3 seamCol = lerp(float3(0.11f, 0.18f, 0.34f), float3(1.12f, 0.24f, 0.62f), saturate(mSeam * 1.15f));
    seamCol = lerp(seamCol, float3(0.82f, 1.52f, 1.78f), saturate(cSeam * 1.40f));
    waterCol += seamCol * horizonBlend * smoothstep(0.49f, 0.16f, dx) * 0.66f;

    // Gentle darkening right beneath the obsidian stepped dais plinth
    float daisShade = exp(-Sq(dy / 0.011f)) * smoothstep(0.138f, 0.075f, dx) * smoothstep(0.020f, 0.052f, dx);
    waterCol *= lerp(1.0f, 0.22f, daisShade);

    // Subtle foreground marsh pads & warm amber reed sparkles
    waterCol += EvaluateMarshPads(uv, t);

    // Gentle darkening in far bottom corners so silhouetted reeds pop against the misty horizon
    float cornerDark = smoothstep(0.24f, 0.48f, dx) * smoothstep(0.32f, 0.94f, v);
    waterCol *= lerp(1.0f, 0.30f, cornerDark);

    float3 mapped = LinearToSrgb(FilmTonemap(waterCol * 1.06f));
    return float4(saturate(mapped), 1.0f);
}
