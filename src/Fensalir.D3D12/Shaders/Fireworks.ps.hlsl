// SM 6.6 bindless pixel shader for 1M-slot additive HDR fireworks.
// Verbatim port of Rust to Dust fireworks_draw.gdshader fragment().

static const float TWO_PI = 6.28318530718f;

struct FireworksDrawRoot
{
    uint FrameCameraSrv;  // 0
    uint StateSrv;        // 1
    uint AliveIndicesSrv; // 2
    uint SimTimeBits;     // 3
};

ConstantBuffer<FireworksDrawRoot> gRoot : register(b0);

struct PsIn
{
    float4 Position : SV_Position;
    float3 Color : TEXCOORD0;
    float2 UvCentered : TEXCOORD1;
    float4 AgeTempStretchFade : TEXCOORD2;
    float2 Seeds : TEXCOORD3;
    nointerpolation uint Subtype : TEXCOORD4;
};

float4 SanitizeFireworksOutput(float3 rgb, float alpha)
{
    if (!all(isfinite(rgb)) || !isfinite(alpha))
    {
        discard;
    }
    rgb = clamp(max(rgb, 0.0f), 0.0f, 65504.0f);
    alpha = saturate(alpha);
    return float4(rgb, alpha);
}

float4 main(PsIn input) : SV_Target0
{
    float ageNorm = input.AgeTempStretchFade.x;
    float temp = input.AgeTempStretchFade.y;
    float stretchRatio = input.AgeTempStretchFade.z;
    float camFade = input.AgeTempStretchFade.w;

    if (!(temp >= 0.01f) || !(camFade >= 0.02f))
    {
        discard;
    }

    float3 saltRgb = max(input.Color, float3(0.02f, 0.02f, 0.02f));

    if (input.Subtype >= 6u)
    {
        // Type 6: Blazing ignition flash halo — peaks hard on the pop frame and decays sharply.
        float r = length(input.UvCentered);
        if (r > 1.0f)
        {
            discard;
        }
        float flashDecay = pow(max(1e-6f, 1.0f - ageNorm), 4.2f);
        float tightCore = exp(-r * r * 14.0f);
        float midHalo = exp(-r * r * 3.8f) * (1.0f - smoothstep(0.55f, 1.0f, r));
        float strength = (tightCore + midHalo * 0.45f) * flashDecay * temp * camFade;
        if (strength < 0.004f)
        {
            discard;
        }
        float3 vividSalt = pow(max(clamp(saltRgb, 0.0f, 1.5f), 1e-6f), 1.28f);
        float3 popColor = lerp(
            vividSalt,
            float3(1.0f, 0.98f, 0.92f),
            clamp(tightCore * 0.72f + flashDecay * 0.25f, 0.0f, 0.85f));
        float3 albedo = popColor * lerp(22.0f, 115.0f, flashDecay * flashDecay);
        return SanitizeFireworksOutput(albedo, strength);
    }

    // Elongated glowing pyrotechnic star kernel: white-hot pinpoint head + rich chromatic streak tail.
    float u = input.UvCentered.x;
    float v = input.UvCentered.y;
    float stretchNorm = clamp((stretchRatio - 1.0f) * 0.28f, 0.0f, 1.0f);
    float headShift = lerp(0.0f, 0.52f, stretchNorm);
    float duHead = (u - headShift) * lerp(1.0f, 1.75f, stretchNorm);
    float rHead = length(float2(duHead, v));

    float alongTail = clamp((u + 1.0f) / max(0.05f, headShift + 1.0f), 0.0f, 1.0f);
    float tailRadial = abs(v) / lerp(0.20f, 0.82f, alongTail);
    float tailMask = (1.0f - smoothstep(0.0f, 1.0f, tailRadial)) * pow(max(1e-6f, alongTail), 1.45f) * step(u, headShift + 0.10f);

    float headCore = exp(-rHead * rHead * 7.2f);
    float headHalo = exp(-rHead * rHead * 2.2f) * (1.0f - smoothstep(0.55f, 1.0f, length(input.UvCentered)));
    float shape = max(headCore + headHalo * 0.38f, tailMask * 0.65f);

    // Crisp 4-point diffraction star glint on primary, comet, and strobe stars.
    if (input.Subtype == 0u || input.Subtype == 2u || input.Subtype == 3u)
    {
        float sx = exp(-abs(v) * 12.5f) * exp(-abs(u - headShift) * 3.8f);
        float sy = exp(-abs(u - headShift) * 12.5f) * exp(-abs(v) * 3.8f);
        shape += (sx + sy) * 0.30f * temp;
    }

    if (shape < 0.008f)
    {
        discard;
    }

    float simTime = asfloat(gRoot.SimTimeBits);
    float seed = input.Seeds.x;
    float sizeRand = input.Seeds.y;

    // Sub-Nyquist simTime temporal modulation (<= 6.5 Hz) + crisp HDR radiance.
    float modGain = 1.0f;
    float hdrScale = 6.4f;
    if (input.Subtype == 1u)
    {
        float shimmer = 0.68f + 0.32f * sin(simTime * ((2.4f + seed * 1.8f) * TWO_PI) + seed * 43.0f);
        modGain = shimmer;
        hdrScale = 5.4f;
    }
    else if (input.Subtype == 2u)
    {
        hdrScale = 16.5f;
    }
    else if (input.Subtype == 3u)
    {
        float strobeWave = sin(simTime * (5.2f * TWO_PI) + seed * TWO_PI);
        float pulse = smoothstep(0.05f, 0.75f, strobeWave);
        modGain = 0.18f + 1.25f * pulse;
        hdrScale = 8.8f;
    }
    else if (input.Subtype == 4u)
    {
        float lateFactor = smoothstep(0.35f, 0.65f, ageNorm);
        float crackWave = sin(simTime * ((4.2f + seed * 2.0f) * TWO_PI) + sizeRand * 37.0f);
        float pop = pow(max(1e-6f, crackWave), 3.0f);
        modGain = lerp(0.75f, 0.24f + 1.75f * pop, lateFactor);
        hdrScale = lerp(5.4f, 10.5f, pop * lateFactor);
    }
    else if (input.Subtype == 5u)
    {
        hdrScale = 6.6f;
    }

    // Crisp birth ignition surge on burst stars (not ascending mortar comets).
    if (input.Subtype != 2u)
    {
        float popSurge = 1.0f + 3.8f * exp(-ageNorm * 45.0f);
        hdrScale *= popSurge;
    }

    float3 vividSalt = pow(max(clamp(saltRgb, 0.0f, 1.5f), 1e-6f), 1.28f);
    float3 whiteHot = float3(1.0f, 0.97f, 0.90f);
    float3 deepEmber = lerp(vividSalt * 0.45f, float3(0.98f, 0.28f, 0.04f), 0.48f);
    float3 cooledSalt = lerp(deepEmber, vividSalt, smoothstep(0.08f, 0.36f, temp));
    float hotCoreBlend = clamp(pow(max(1e-6f, headCore), 3.2f) * 0.58f * smoothstep(0.35f, 0.95f, temp), 0.0f, 0.62f);
    float3 finalColor = lerp(cooledSalt, whiteHot, hotCoreBlend);

    float birthFade = smoothstep(0.0f, 0.025f, ageNorm);
    float energy = shape * birthFade * (0.20f + 0.80f * temp) * modGain * camFade;
    if (energy < 0.005f)
    {
        discard;
    }

    // Additive HDR blend adds (rgb * alpha) into PbrMeshPass.HdrColor with alpha preserved at 1.0.
    return SanitizeFireworksOutput(finalColor * hdrScale, energy);
}
