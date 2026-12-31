// SM 6.6 Bindless Fensalir Splash Atmosphere + Animated Marsh Water Pixel Shader
// Samples the Thing 2.1 vector cathedral offscreen target (ResourceDescriptorHeap[CathedralSrv]),
// applies selective linear bloom, crystalline etched-glass micro-shimmer, horizon-hugging
// cyan/magenta radiance, and animated choppy obsidian marsh water reflections below HorizonY.

struct SplashWaterConstants
{
    uint CathedralSrv;
    uint SamplerIdx;
    float Width;
    float Height;
    float TimeSeconds;
    float HorizonY;
    float BloomStrength;
    float Pad0;
};

ConstantBuffer<SplashWaterConstants> gSplash : register(b0);

struct PsIn
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

static const float2 kRing8[8] = {
    float2(1.000000f,  0.000000f),
    float2(0.707107f,  0.707107f),
    float2(0.000000f,  1.000000f),
    float2(-0.707107f, 0.707107f),
    float2(-1.000000f, 0.000000f),
    float2(-0.707107f, -0.707107f),
    float2(0.000000f, -1.000000f),
    float2(0.707107f, -0.707107f)
};

static const float2 kRing8Rot[8] = {
    float2(0.923880f,  0.382683f),
    float2(0.382683f,  0.923880f),
    float2(-0.382683f, 0.923880f),
    float2(-0.923880f, 0.382683f),
    float2(-0.923880f, -0.382683f),
    float2(-0.382683f, -0.923880f),
    float2(0.382683f, -0.923880f),
    float2(0.923880f, -0.382683f)
};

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
    float3 hi = 1.055f * pow(c, 1.0f / 2.4f) - 0.055f;
    return lerp(lo, hi, step(0.0031308f, c));
}

float3 FilmTonemap(float3 x)
{
    x = max(x, 0.0f);
    return (x * (2.51f * x + 0.03f)) / (x * (2.43f * x + 0.59f) + 0.14f);
}

float Hash21(float2 p)
{
    p = frac(p * float2(123.34f, 456.21f));
    p += dot(p, p + 45.32f);
    return frac(p.x * p.y);
}

float ValueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    f = f * f * (3.0f - 2.0f * f);
    float a = Hash21(i);
    float b = Hash21(i + float2(1.0f, 0.0f));
    float c = Hash21(i + float2(0.0f, 1.0f));
    float d = Hash21(i + float2(1.0f, 1.0f));
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

float Fbm2(float2 p)
{
    float v = 0.0f;
    float a = 0.5f;
    [unroll]
    for (int i = 0; i < 3; i++)
    {
        v += a * (ValueNoise(p) - 0.5f);
        p = p * float2(2.13f, 2.07f) + float2(17.1f, 31.7f);
        a *= 0.5f;
    }
    return v;
}

float3 SampleCathedralLinear(Texture2D<float4> tex, SamplerState smp, float2 uv)
{
    float2 cUv = clamp(uv, float2(0.001f, 0.001f), float2(0.999f, 0.999f));
    return SrgbToLinear(tex.SampleLevel(smp, cUv, 0.0f).rgb);
}

float3 SampleCathedralBloom(Texture2D<float4> tex, SamplerState smp, float2 uv, float2 texel, float strength)
{
    float3 tight = 0.0f;
    float3 mid = 0.0f;
    float3 wide = 0.0f;

    [unroll]
    for (int i = 0; i < 8; i++)
    {
        tight += SampleCathedralLinear(tex, smp, uv + kRing8[i] * texel * 2.0f);
        mid   += SampleCathedralLinear(tex, smp, uv + kRing8Rot[i] * texel * 6.2f);
        wide  += SampleCathedralLinear(tex, smp, uv + kRing8[i] * texel * 15.5f);
    }

    tight *= (1.0f / 8.0f);
    mid   *= (1.0f / 8.0f);
    wide  *= (1.0f / 8.0f);

    float3 tBoost = max(tight - 0.055f, 0.0f);
    float3 mBoost = max(mid   - 0.095f, 0.0f);
    float3 wBoost = max(wide  - 0.130f, 0.0f);
    return (tBoost * 0.80f + mBoost * 0.52f + wBoost * 0.28f) * strength;
}

float3 VolumetricAtmosphere(float2 uv, float t)
{
    float dx = abs(uv.x - 0.5f);
    float dyH = uv.y - gSplash.HorizonY;
    float aboveH = max(-dyH, 0.0f);
    float pulse = 0.97f + 0.03f * sin(t * 0.85f);

    float3 col = 0.0f;

    // Soft teal-cyan cathedral radiance behind the crystalline diamond spine
    float coreX = exp(-(dx * dx) / 0.0026f);
    float coreY = exp(-(pow((uv.y - (gSplash.HorizonY - 0.14f)) / 0.23f, 2.0f)));
    col += float3(0.022f, 0.30f, 0.42f) * (coreX * coreY * 0.42f * pulse);

    // Extra electric-cyan sanctuary glow inside the lower diamond stack
    float lowerX = exp(-(dx * dx) / 0.00085f);
    float lowerY = exp(-(pow((uv.y - (gSplash.HorizonY - 0.075f)) / 0.092f, 2.0f)));
    col += float3(0.06f, 0.78f, 1.05f) * (lowerX * lowerY * 0.40f * pulse);

    // Tight blazing cyan-white flare right at bottom diamond tip / top dais step
    float daisX = exp(-(dx * dx) / 0.00024f);
    float daisY = exp(-(pow((uv.y - (gSplash.HorizonY - 0.014f)) / 0.024f, 2.0f)));
    col += float3(0.42f, 1.38f, 1.62f) * (daisX * daisY * 0.56f * pulse);

    // Crisp narrow vertical needle radiance fading softly near top edge
    float needleX = exp(-(dx * dx) / 0.000050f);
    float needleY = smoothstep(0.0f, 0.65f, uv.y) * smoothstep(gSplash.HorizonY + 0.01f, gSplash.HorizonY - 0.01f, uv.y);
    col += float3(0.10f, 0.54f, 0.72f) * (needleX * needleY * 0.36f);

    // Focused hot magenta-rose horizon pools flanking the dais (tight vertical hug!)
    float magPoolA = exp(-pow((dx - 0.192f) / 0.048f, 2.0f));
    float magPoolB = exp(-pow((dx - 0.246f) / 0.066f, 2.0f));
    float magYLow = exp(-(aboveH * aboveH) / 0.00082f);
    float magYMid = exp(-(aboveH * aboveH) / 0.0056f);
    col += float3(1.12f, 0.14f, 0.52f) * (magPoolA * magYLow * 0.52f * pulse);
    col += float3(0.42f, 0.06f, 0.28f) * (magPoolB * magYMid * 0.16f * pulse);

    // Atmospheric slate-blue marsh mist hugging the outer horizon so black reeds silhouette cleanly
    float mistX = exp(-pow((dx - 0.36f) / 0.14f, 2.0f));
    float mistY = exp(-(aboveH * aboveH) / 0.0072f);
    col += float3(0.040f, 0.064f, 0.122f) * (mistX * mistY * 0.60f);

    // Razor-sharp luminous horizon beam: white-cyan core -> rose-pink flanks -> misty fade
    float hLineTight = exp(-(dyH * dyH) / 0.0000032f);
    float hLineSoft = exp(-(dyH * dyH) / 0.000060f);
    float spanFade = smoothstep(0.50f, 0.16f, dx);
    float cMask = exp(-(dx * dx) / 0.0062f);
    float mMask = exp(-pow((dx - 0.198f) / 0.112f, 2.0f));
    float3 hColor = lerp(float3(0.14f, 0.22f, 0.42f), float3(1.25f, 0.26f, 0.68f), saturate(mMask * 1.18f));
    hColor = lerp(hColor, float3(0.78f, 1.50f, 1.72f), saturate(cMask * 1.38f));
    col += hColor * (hLineTight * 0.96f + hLineSoft * 0.15f) * spanFade;

    return col;
}

float3 EvaluateCrystalGrain(float2 uv, float3 baseCol)
{
    // Etched crystal glass micro-texture & vertical dust shimmer strictly inside illuminated monoliths
    float luma = dot(baseCol, float3(0.2126f, 0.7152f, 0.0722f));
    float mask = smoothstep(0.006f, 0.065f, luma);
    float grain = 0.86f + 0.34f * Fbm2(uv * float2(190.0f, 68.0f));
    float sparkle = pow(ValueNoise(uv * float2(340.0f, 220.0f)), 10.0f) * 0.55f;
    return baseCol * (mask * (grain - 1.0f)) + baseCol * (mask * sparkle * 1.6f);
}

float WaterWaveHeight(float2 p, float t)
{
    // Fine organic choppy marsh water ripples with strong horizontal breakup
    float warp = Fbm2(float2(p.x * 1.85f + t * 0.12f, p.y * 0.60f - t * 0.24f));
    float w = 0.0f;
    w += sin(p.y * 4.6f - t * 1.60f + warp * 5.6f) * 0.38f;
    w += sin(p.y * 10.2f - t * 2.35f + p.x * 5.2f + warp * 3.8f) * 0.26f;
    w += sin(p.y * 20.0f + t * 1.40f - p.x * 11.5f) * 0.16f;
    w += Fbm2(float2(p.x * 6.4f - t * 0.18f, p.y * 2.2f - t * 0.48f)) * 0.90f;
    return w;
}

float3 EvaluateMarshGlints(float2 uv, float t)
{
    float3 glow = 0.0f;
    float aspect = gSplash.Width / max(gSplash.Height, 1.0f);

    // Ultra-subtle fuzzy caustic water reflections
    const float4 spots[6] = {
        float4(0.185f, 0.918f, 0.028f, 0.0f),
        float4(0.248f, 0.946f, 0.042f, 0.0f),
        float4(0.312f, 0.892f, 0.020f, 2.0f),
        float4(0.708f, 0.902f, 0.022f, 2.0f),
        float4(0.758f, 0.934f, 0.036f, 1.0f),
        float4(0.818f, 0.942f, 0.032f, 2.0f)
    };

    [unroll]
    for (int i = 0; i < 6; i++)
    {
        float2 c = spots[i].xy;
        c.y += sin(t * 0.55f + i * 2.1f) * 0.001f;
        float r = spots[i].z;
        float2 d = uv - c;
        d.x *= aspect * 0.34f;
        d.y *= 3.2f;
        float dist = length(d) / r;
        float n = saturate(0.45f + 0.95f * Fbm2(uv * float2(42.0f, 110.0f) + i * 5.7f + float2(t * 0.1f, 0.0f)));
        float patch = exp(-(dist * dist) * 1.45f) * n;
        float3 tint = (spots[i].w < 0.5f)
            ? float3(0.05f, 0.22f, 0.72f)
            : (spots[i].w < 1.5f ? float3(0.55f, 0.34f, 0.10f) : float3(0.06f, 0.38f, 0.54f));
        glow += tint * patch * 0.14f;
    }

    // Tiny warm amber-gold marsh sparkles tucked low among the reeds
    const float2 sparks[8] = {
        float2(0.048f, 0.912f), float2(0.072f, 0.944f), float2(0.118f, 0.962f), float2(0.156f, 0.908f),
        float2(0.768f, 0.918f), float2(0.848f, 0.946f), float2(0.892f, 0.922f), float2(0.934f, 0.952f)
    };
    [unroll]
    for (int s = 0; s < 8; s++)
    {
        float2 d = (uv - sparks[s]) * float2(aspect, 1.0f);
        float twinkle = 0.62f + 0.38f * sin(t * 2.2f + s * 2.7f);
        float pt = exp(-dot(d, d) / 0.0000060f);
        glow += float3(1.15f, 0.72f, 0.22f) * (pt * 0.72f * twinkle);
    }

    return glow;
}

float4 main(PsIn input) : SV_Target0
{
    Texture2D<float4> cathedralTex = ResourceDescriptorHeap[gSplash.CathedralSrv];
    SamplerState smp = SamplerDescriptorHeap[gSplash.SamplerIdx];

    float2 uv = input.Uv;
    float2 texel = float2(1.0f / max(gSplash.Width, 1.0f), 1.0f / max(gSplash.Height, 1.0f));
    float t = gSplash.TimeSeconds;
    float hY = gSplash.HorizonY;

    if (uv.y <= hY)
    {
        float3 baseCol = SampleCathedralLinear(cathedralTex, smp, uv);
        baseCol += EvaluateCrystalGrain(uv, baseCol);
        float3 bloom = SampleCathedralBloom(cathedralTex, smp, uv, texel, gSplash.BloomStrength);
        float3 atmo = VolumetricAtmosphere(uv, t);

        // Softly fade the very top edge of tall outer glass towers into pitch-black sky
        float topFade = smoothstep(0.015f, 0.145f, uv.y) * 0.92f + 0.08f;
        float needleKeep = exp(-pow((uv.x - 0.5f) / 0.008f, 2.0f));
        float skyMask = lerp(topFade, 1.0f, needleKeep);

        float3 linearCol = baseCol * skyMask + bloom * skyMask + atmo;
        float3 mapped = LinearToSrgb(FilmTonemap(linearCol * 1.06f));
        return float4(saturate(mapped), 1.0f);
    }

    // Animated choppy perspective-foreshortened marsh water (uv.y > HorizonY)
    float dy = uv.y - hY;
    float v = saturate(dy / max(1.0f - hY, 0.001f));
    float z = 1.0f / (dy + 0.014f);
    float dx = abs(uv.x - 0.5f);

    float2 waveCoord = float2((uv.x - 0.5f) * (11.5f + z * 0.42f), z * 1.85f);
    float hC = WaterWaveHeight(waveCoord, t);
    float hX = WaterWaveHeight(waveCoord + float2(0.052f, 0.0f), t);
    float hY2 = WaterWaveHeight(waveCoord + float2(0.0f, 0.090f), t);
    float nx = (hX - hC);
    float ny = (hY2 - hC);

    float distScaleX = lerp(0.003f, 0.024f, pow(v, 0.72f));
    float distScaleY = lerp(0.004f, 0.042f, pow(v, 0.85f));
    float2 mirrorUv = float2(
        uv.x + nx * distScaleX,
        hY - dy * lerp(1.02f, 2.65f, v) + ny * distScaleY);

    float3 reflBase = 0.0f;
    float3 reflAtmo = 0.0f;
    const float offsets[3] = { -1.0f, 0.0f, 1.0f };
    const float weights[3] = { 0.25f, 0.50f, 0.25f };
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        float2 sUv = float2(
            clamp(mirrorUv.x + nx * 0.0025f * offsets[k], 0.001f, 0.999f),
            clamp(mirrorUv.y + texel.y * offsets[k] * (1.8f + 4.8f * v), 0.001f, hY - 0.001f));
        reflBase += SampleCathedralLinear(cathedralTex, smp, sUv) * weights[k];
        reflAtmo += VolumetricAtmosphere(sUv, t) * weights[k];
    }

    float3 reflBloom = SampleCathedralBloom(cathedralTex, smp, clamp(mirrorUv, float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f)), texel, gSplash.BloomStrength * 0.82f);
    float3 refl = reflBase + reflBloom + reflAtmo;

    // Sharp choppy glossy water facets (deep dark troughs + gleaming ripples)
    float rippleCrest = saturate(0.45f + 0.64f * hC + 0.68f * ny);
    float rippleSpec = pow(rippleCrest, 2.35f);
    float rippleMask = lerp(0.05f, 1.25f, rippleSpec);

    // Pull outer magenta reflections slightly quieter so central cyan column dominates
    float outerMagCalm = lerp(0.54f, 1.0f, exp(-(dx * dx) / 0.0038f));
    float centerFocus = exp(-(dx * dx) / 0.0015f);
    float depthFade = lerp(0.84f, 0.20f, pow(v, 0.72f)) * outerMagCalm * lerp(1.0f, 2.25f, centerFocus);

    // Soft slate-blue horizon sheen on outer water so black marsh reeds silhouette crisply
    float outerSheenX = smoothstep(0.08f, 0.44f, dx);
    float outerSheenY = exp(-pow(v / 0.46f, 2.0f));
    float3 skyGlint = float3(0.032f, 0.054f, 0.102f) * (outerSheenX * outerSheenY * lerp(0.28f, 1.42f, rippleSpec));

    float3 waterCol = float3(0.0002f, 0.0005f, 0.0012f) + skyGlint + refl * (rippleMask * depthFade);

    // Iconic blazing electric-cyan & white liquid reflection column directly beneath the dais flare
    float cRipple = saturate(0.50f + 0.68f * hC + 0.58f * sin(z * 5.8f - t * 2.4f + Fbm2(float2((uv.x - 0.5f) * 32.0f, z * 1.6f)) * 4.8f));
    float cRibbon = pow(cRipple, 2.0f);
    float centerColX = exp(-pow(dx / lerp(0.016f, 0.034f, v), 2.0f));
    waterCol += float3(0.22f, 1.38f, 1.85f) * (centerColX * (0.22f + 1.25f * cRibbon) * (1.0f - v * 0.18f));
    // Hot icy white-cyan specular shimmer down the absolute spine of the water
    float centerCoreX = exp(-pow(dx / lerp(0.006f, 0.015f, v), 2.0f));
    waterCol += float3(0.95f, 1.65f, 1.85f) * (centerCoreX * pow(cRipple, 3.6f) * 1.05f);

    // Narrow broken wavy vertical magenta-rose reflections under the two outer magenta pools
    float magMaskX = exp(-pow((dx - 0.192f) / 0.028f, 2.0f)) + 0.50f * exp(-pow((dx - 0.246f) / 0.022f, 2.0f));
    float magBreak = pow(saturate(0.42f + 0.78f * hC + 0.48f * ny), 3.1f);
    waterCol += float3(0.76f, 0.11f, 0.44f) * (magMaskX * magBreak * 0.42f * (1.0f - v * 0.52f));

    // Crisp horizon waterline seam
    float seam = exp(-(dy * dy) / 0.000014f);
    float cSeam = exp(-(dx * dx) / 0.0085f);
    float mSeam = exp(-pow((dx - 0.196f) / 0.105f, 2.0f));
    float3 seamCol = lerp(float3(0.11f, 0.18f, 0.34f), float3(1.08f, 0.22f, 0.60f), saturate(mSeam * 1.15f));
    seamCol = lerp(seamCol, float3(0.76f, 1.48f, 1.72f), saturate(cSeam * 1.40f));
    waterCol += seamCol * seam * smoothstep(0.48f, 0.16f, dx) * 0.76f;

    // Dark obsidian dais plinth lip right beneath the flanking steps
    float daisLip = exp(-pow(dy / 0.009f, 2.0f)) * smoothstep(0.135f, 0.080f, dx) * smoothstep(0.018f, 0.045f, dx);
    waterCol *= lerp(1.0f, 0.09f, daisLip);

    // Subtle organic caustic glints & tiny amber reed sparks
    waterCol += EvaluateMarshGlints(uv, t);

    // Darken only bottom-outer edges
    float cornerDark = smoothstep(0.24f, 0.48f, dx) * smoothstep(0.28f, 0.92f, v);
    waterCol *= lerp(1.0f, 0.32f, cornerDark);

    float3 mapped = LinearToSrgb(FilmTonemap(waterCol * 1.06f));
    return float4(saturate(mapped), 1.0f);
}
