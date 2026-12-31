// SM 6.6 Bindless Fensalir Splash Atmosphere + Zero-Aliasing Raymarched Ferrofluid Mirror Shader
// - Selective multi-ring velvety emissive bloom over the Thing 2.1 vector cathedral
// - Cheap 2-octave drifting volumetric marsh fog (cyan sanctuary core + magenta outer wings)
// - 3D heightfield-raymarched C2 Quintic Perlin ferrofluid with EXACT analytic derivatives
// - Gabor/Nyquist distance-bandlimited octaves + Toksvig normal-variance AA (ZERO fireflies!)
// - Silky rippled mirror reflections of cathedralTex blended with a tiny baked 64x32 env map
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

static const float2x2 kOctRot = float2x2(
    0.80f, -0.60f,
    0.60f,  0.80f);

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
// Returns float3(value, dValue/dx, dValue/dz).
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

float3 EvalFerrofluid(float2 xz, float t, float ampScale, float fp)
{
    const float2 s0 = float2(0.56f, 2.95f);
    float w0 = exp(-2.2f * Sq(fp * 2.95f));
    float3 n0 = Perlin2DGrad(xz * s0 + float2(t * 0.14f, -t * 0.28f));
    float h = n0.x * (0.22f * w0);
    float2 g = n0.yz * (s0 * 0.22f * w0);

    const float2 s1 = float2(1.06f, 4.30f);
    float w1 = exp(-3.5f * Sq(fp * 4.30f));
    if (w1 > 0.004f)
    {
        float2 p1 = mul(kOctRot, xz * s1) + float2(-t * 0.16f + 13.7f, -t * 0.36f - 7.3f);
        float3 n1 = Perlin2DGrad(p1);
        h += n1.x * (0.068f * w1);
        g += mul(n1.yz, kOctRot) * (s1 * 0.068f * w1);
    }

    const float2 s2 = float2(1.55f, 5.20f);
    float w2 = exp(-5.4f * Sq(fp * 5.20f));
    if (w2 > 0.008f)
    {
        float2 p2 = mul(kOctRot, mul(kOctRot, xz * s2)) + float2(t * 0.08f - 29.1f, -t * 0.24f + 19.4f);
        float3 n2 = Perlin2DGrad(p2);
        h += n2.x * (0.008f * w2);
        g += mul(mul(n2.yz, kOctRot), kOctRot) * (s2 * 0.008f * w2);
    }

    float k = 0.58f;
    float denom = 1.0f + k * h * h;
    float shaped = h / denom;
    float dShaped = (1.0f - k * h * h) / (denom * denom);
    float scale = ampScale;
    return float3(shaped * scale, g.x * dShaped * scale, g.y * dShaped * scale);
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

// Soft 3-ring selective Gaussian-like emissive bloom with warm-gold ember boost
float3 SampleCathedralBloom(Texture2D<float4> tex, SamplerState smp, float2 uv, float2 texel, float strength)
{
    float3 tight = 0.0f;
    float3 mid = 0.0f;
    float3 wide = 0.0f;

    [unroll]
    for (int i = 0; i < 8; i++)
    {
        tight += SampleCathedralLinear(tex, smp, uv + kRing8[i] * texel * 2.5f);
        mid   += SampleCathedralLinear(tex, smp, uv + kRing8Rot[i] * texel * 8.5f);
        wide  += SampleCathedralLinear(tex, smp, uv + kRing8[i] * texel * 24.0f);
    }

    tight *= (1.0f / 8.0f);
    mid   *= (1.0f / 8.0f);
    wide  *= (1.0f / 8.0f);

    float3 tBoost = max(tight - 0.032f, 0.0f);
    float3 mBoost = max(mid   - 0.062f, 0.0f);
    float3 wBoost = max(wide  - 0.095f, 0.0f);

    // Extra subtle warm-gold halo for the tiny amber spire embers (r > g > b)
    float goldWeight = saturate((tight.r - tight.b) * 2.2f) * saturate((tight.g - tight.b) * 1.5f);
    float3 goldBoost = float3(1.15f, 0.72f, 0.22f) * (goldWeight * 0.14f);

    return (tBoost * 1.00f + mBoost * 0.70f + wBoost * 0.42f + goldBoost) * strength;
}

// Cheap 2-octave scrolled Perlin drifting marsh fog hugging LOW along the waterline & spire bases
float3 EvaluateMarshFog(float2 uv, float t)
{
    float dx = abs(uv.x - 0.5f);
    float dyH = uv.y - gSplash.HorizonY;

    float fogBand = exp(-Sq((dyH + 0.008f) / 0.048f));
    float lowSkim = exp(-Sq((dyH - 0.004f) / 0.022f));
    if (fogBand < 0.004f && lowSkim < 0.004f)
    {
        return 0.0f;
    }

    float n0 = Perlin2DGrad(float2(uv.x * 5.4f + t * 0.032f, uv.y * 9.5f - t * 0.015f)).x;
    float n1 = Perlin2DGrad(mul(kOctRot, float2(uv.x * 11.8f - t * 0.048f, uv.y * 18.0f + t * 0.020f))).x;
    float wisp = saturate(0.45f + 0.85f * (n0 * 0.66f + n1 * 0.34f));
    wisp = pow(smoothstep(0.20f, 0.92f, wisp), 1.65f);

    float cyanZone = exp(-Sq(dx / 0.095f));
    float magZone  = exp(-Sq((dx - 0.195f) / 0.085f));
    float mistZone = exp(-Sq((dx - 0.35f) / 0.16f));

    float3 fogCol = float3(0.038f, 0.066f, 0.132f) * mistZone * 0.85f
        + float3(0.065f, 0.48f, 0.68f) * cyanZone * 0.42f
        + float3(0.76f, 0.14f, 0.42f) * magZone * 0.38f;

    return fogCol * (fogBand * 0.80f + lowSkim * 0.62f) * wisp;
}

float3 VolumetricAtmosphere(float2 uv, float t)
{
    float dx = abs(uv.x - 0.5f);
    float dyH = uv.y - gSplash.HorizonY;
    float aboveH = max(-dyH, 0.0f);
    float pulse = 0.97f + 0.03f * sin(t * 0.75f);

    float3 col = 0.0f;

    // Soft teal-cyan cathedral radiance behind the crystalline diamond spine
    float coreX = exp(-Sq(dx) / 0.0028f);
    float coreY = exp(-Sq((uv.y - (gSplash.HorizonY - 0.14f)) / 0.24f));
    col += float3(0.024f, 0.34f, 0.48f) * (coreX * coreY * 0.44f * pulse);

    // Rich electric-cyan sanctuary glow inside the lower diamond stack
    float lowerX = exp(-Sq(dx) / 0.00090f);
    float lowerY = exp(-Sq((uv.y - (gSplash.HorizonY - 0.075f)) / 0.095f));
    col += float3(0.07f, 0.85f, 1.15f) * (lowerX * lowerY * 0.44f * pulse);

    // Tight blazing cyan-white flare right at bottom diamond tip / top dais step
    float daisX = exp(-Sq(dx) / 0.00028f);
    float daisY = exp(-Sq((uv.y - (gSplash.HorizonY - 0.014f)) / 0.026f));
    col += float3(0.45f, 1.45f, 1.72f) * (daisX * daisY * 0.58f * pulse);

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

    // Atmospheric slate-blue marsh mist hugging the outer horizon so black reeds silhouette cleanly
    float mistX = exp(-Sq((dx - 0.36f) / 0.15f));
    float mistY = exp(-Sq(aboveH) / 0.0082f);
    col += float3(0.044f, 0.072f, 0.135f) * (mistX * mistY * 0.62f);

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

float3 EvaluateCrystalGrain(float2 uv, float3 baseCol)
{
    float luma = dot(baseCol, float3(0.2126f, 0.7152f, 0.0722f));
    float mask = smoothstep(0.006f, 0.065f, luma);
    float n1 = Perlin2DGrad(uv * float2(105.0f, 36.0f)).x;
    float grain = 0.90f + 0.26f * n1;
    return baseCol * (mask * (grain - 1.0f));
}

float3 EvaluateMarshPads(float2 uv, float t)
{
    // Organic broken dark glossy marsh lily leaves with faint cyan/blue sheen (no crisp cartoon ovals)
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
    SamplerState smp = SamplerDescriptorHeap[gSplash.SamplerIdx];

    float2 uv = input.Uv;
    float2 texel = float2(1.0f / max(gSplash.Width, 1.0f), 1.0f / max(gSplash.Height, 1.0f));
    float t = gSplash.TimeSeconds;
    float hY = gSplash.HorizonY;
    float aspect = gSplash.Width / max(gSplash.Height, 1.0f);

    if (uv.y <= hY)
    {
        float3 baseCol = SampleCathedralLinear(cathedralTex, smp, uv);
        baseCol += EvaluateCrystalGrain(uv, baseCol);
        float3 bloom = SampleCathedralBloom(cathedralTex, smp, uv, texel, gSplash.BloomStrength);
        float3 atmo = VolumetricAtmosphere(uv, t);
        float3 fog = EvaluateMarshFog(uv, t);

        float topFade = smoothstep(0.015f, 0.145f, uv.y) * 0.92f + 0.08f;
        float needleKeep = exp(-Sq((uv.x - 0.5f) / 0.008f));
        float skyMask = lerp(topFade, 1.0f, needleKeep);

        float3 linearCol = baseCol * skyMask + bloom * skyMask + atmo + fog * 0.85f;
        float3 mapped = LinearToSrgb(FilmTonemap(linearCol * 1.06f));
        return float4(saturate(mapped), 1.0f);
    }

    // -------------------------------------------------------------------------
    // Zero-Aliasing Raymarched Quintic Perlin Ferrofluid Mirror Reflections
    // -------------------------------------------------------------------------
    float dy = max(uv.y - hY, 0.0005f);
    float v = saturate(dy / max(1.0f - hY, 0.001f));
    float dx = abs(uv.x - 0.5f);

    const float3 ro = float3(0.0f, 1.38f, 0.0f);
    const float fovX = 0.94f;
    const float fovY = 1.24f;
    float px = (uv.x - 0.5f) * aspect;
    float3 rd = normalize(float3(px * fovX, -dy * fovY, 1.0f));
    float invRdy = 1.0f / min(rd.y, -1e-4f);

    // Uniform screen-space pixel footprint on the base plane for Nyquist octave bandlimiting!
    float planeT = clamp(-ro.y * invRdy, 0.1f, 110.0f);
    float2 planeXZ = ro.xz + rd.xz * planeT;
    float2 dPdx = ddx(planeXZ);
    float2 dPdy = ddy(planeXZ);
    float fp = max(length(dPdx), length(dPdy));

    // Smoothly calm the heightfield right at the horizon (zero shelf, zero black teeth!)
    float horizonCalm = smoothstep(0.0f, 0.024f, dy);

    const float kSlabH = 0.34f * horizonCalm + 0.002f;
    const float kMaxDist = 110.0f;
    float tStart = clamp((kSlabH - ro.y) * invRdy, 0.0f, kMaxDist);
    float tEnd   = clamp((-kSlabH - ro.y) * invRdy, min(tStart + 0.1f, kMaxDist), kMaxDist);

    float hitT = clamp(-ro.y * invRdy, 0.0f, kMaxDist);
    float prevT = tStart;
    float3 hitSample = float3(0.0f, 0.0f, 0.0f);
    bool didHit = false;

    const int kSteps = 24;
    [loop]
    for (int i = 1; i <= kSteps; i++)
    {
        float f = (float)i / (float)kSteps;
        float currT = lerp(tStart, tEnd, f * lerp(0.55f, 1.0f, f));
        float3 pos = ro + rd * currT;
        float3 hs = EvalFerrofluid(pos.xz, t, horizonCalm, fp);
        if (pos.y <= hs.x)
        {
            float a = prevT;
            float b = currT;
            [unroll]
            for (int r = 0; r < 5; r++)
            {
                float m = 0.5f * (a + b);
                float3 mp = ro + rd * m;
                float3 ms = EvalFerrofluid(mp.xz, t, horizonCalm, fp);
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

    if (!didHit)
    {
        float3 hp = ro + rd * hitT;
        hitSample = EvalFerrofluid(hp.xz, t, horizonCalm, fp);
    }

    // Exact analytic normal smoothly calmed near horizon (ZERO aliasing, silky transition!)
    float distCalm = exp(-hitT / 44.0f) * smoothstep(0.0f, 0.012f, dy);
    // Silky horizontal wavelets blending seamlessly right out of the horizon into the foreground swells
    float microH = Perlin2DGrad(float2(uv.x * 20.0f + t * 0.18f, dy * 72.0f - t * 0.45f)).x;
    float microW = exp(-Sq(dy / 0.088f)) * smoothstep(0.0f, 0.005f, dy);
    float3 N = normalize(float3(
        -hitSample.y * distCalm - microH * 0.065f * microW,
        1.0f,
        -hitSample.z * distCalm - microH * 0.115f * microW));

    // Kaplanyan / Toksvig specular variance AA (uniform derivatives — ZERO 1px fireflies!)
    float3 dNdx = ddx(N);
    float3 dNdy = ddy(N);
    float varN = saturate((dot(dNdx, dNdx) + dot(dNdy, dNdy)) * 16.0f);
    float roughEff = saturate(0.11f + varN * 0.42f);

    float3 V = -rd;
    const float3 baseColor = float3(0.015f, 0.022f, 0.032f);
    const float metallic = 0.94f;
    float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), baseColor, metallic);
    // Glossy liquid dark-chrome reflectance so curved swells shine vividly all the way down!
    float3 f0Chrome = lerp(f0, float3(0.48f, 0.54f, 0.62f), 0.90f);

    float ndotv = saturate(dot(N, V));
    float3 F_chrome = FresnelSchlickRoughness(ndotv, f0Chrome, roughEff);

    // Mirror reflection vector with smooth dark obsidian trough occlusion
    float3 R = reflect(rd, N);
    float selfVis = lerp(0.36f, 1.0f, smoothstep(-0.10f, 0.05f, R.y));
    float reflY = max(R.y, 0.002f);
    float reflZ = max(R.z, 0.25f);

    // Baked 64x32 equirectangular environment map for angles outside the cathedral projection
    Texture2D<float4> envTex = ResourceDescriptorHeap[gSplash.EnvMapSrv];
    float3 envDome = envTex.SampleLevel(smp, DirToEquirect(normalize(float3(R.x, max(R.y, -0.15f), R.z))), 0.0f).rgb;

    // Project R onto live cathedralTex with smooth continuous liquid-ribbon refraction
    // (gentle sway keeps vertical spires & central cyan column intact as lush S-curved ribbons!)
    float mirrorScaleY = lerp(0.95f, 1.32f, v);
    float liquidSwayX = -N.x * (0.015f + 0.022f * v);
    float2 reflUv = float2(
        0.5f + (R.x / reflZ) / (aspect * fovX),
        hY - ((reflY / reflZ) / fovY) * mirrorScaleY);
    float2 baseMirror = float2(uv.x + liquidSwayX, hY - dy * lerp(0.95f, 1.38f, v) - N.z * 0.026f);
    float2 blendedUv = lerp(baseMirror, reflUv, lerp(0.14f, 0.32f, horizonCalm));
    float inBoundsX = smoothstep(0.0f, 0.06f, blendedUv.x) * smoothstep(1.0f, 0.94f, blendedUv.x);
    float inBoundsY = smoothstep(0.0f, 0.06f, blendedUv.y) * smoothstep(hY, hY - 0.01f, blendedUv.y);
    float liveWeight = saturate(inBoundsX * inBoundsY);
    float2 cUv = clamp(blendedUv, float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f));

    // Silky 9-tap anisotropic reflection filter (completely eliminates 1px line aliasing in curved swells!)
    float blurX = (1.6f + 2.8f * v + varN * 4.5f) * texel.x;
    float blurY = (2.2f + 5.8f * v + varN * 6.5f) * texel.y;
    float3 reflBase =
        SampleCathedralLinear(cathedralTex, smp, cUv) * 0.24f +
        SampleCathedralLinear(cathedralTex, smp, clamp(cUv + float2( blurX,  0.0f), float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f))) * 0.11f +
        SampleCathedralLinear(cathedralTex, smp, clamp(cUv + float2(-blurX,  0.0f), float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f))) * 0.11f +
        SampleCathedralLinear(cathedralTex, smp, clamp(cUv + float2( 0.0f,  blurY), float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f))) * 0.11f +
        SampleCathedralLinear(cathedralTex, smp, clamp(cUv + float2( 0.0f, -blurY), float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f))) * 0.11f +
        SampleCathedralLinear(cathedralTex, smp, clamp(cUv + float2( blurX,  blurY), float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f))) * 0.08f +
        SampleCathedralLinear(cathedralTex, smp, clamp(cUv + float2(-blurX,  blurY), float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f))) * 0.08f +
        SampleCathedralLinear(cathedralTex, smp, clamp(cUv + float2( blurX, -blurY), float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f))) * 0.08f +
        SampleCathedralLinear(cathedralTex, smp, clamp(cUv + float2(-blurX, -blurY), float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f))) * 0.08f;
    float3 reflBloom = SampleCathedralBloom(cathedralTex, smp, cUv, texel, gSplash.BloomStrength * 1.15f);
    float3 reflAtmo = VolumetricAtmosphere(cUv, t);
    float3 liveRefl = reflBase + reflBloom + reflAtmo;

    // Combine real rippled cathedral reflection + tiny baked 64x32 environment dome (ZERO fake dots!)
    float3 envRefl = lerp(envDome * 0.65f, liveRefl, lerp(0.80f, 0.96f, liveWeight));

    // Metallic black ferrofluid shading: dark obsidian troughs + JUICY luminous liquid-mirror ribbons!
    float crestMask = smoothstep(-0.22f, 0.22f, hitSample.x);
    float centerBoost = lerp(1.0f, 3.85f, exp(-Sq(dx) / 0.0018f));
    float outerCalm = lerp(0.68f, 1.0f, exp(-Sq(dx) / 0.010f));
    float depthFade = lerp(1.18f, 1.12f, pow(v, 0.80f));

    // Broad juicy swell contrast (both crests AND viewer-facing slopes catch molten cyan/magenta!)
    float waveTilt = saturate(0.42f + 1.48f * max(-N.z, 0.0f) + 0.66f * crestMask);
    float waveContrast = lerp(0.32f, 2.05f, pow(waveTilt, 1.12f));
    waveContrast = lerp(0.95f, waveContrast, smoothstep(0.0f, 0.022f, dy));
    float selfVisCenter = lerp(selfVis, max(selfVis, 0.54f), exp(-Sq(dx) / 0.0018f));
    float3 waterCol = baseColor * 0.02f + envRefl * F_chrome * selfVisCenter * outerCalm * centerBoost * depthFade * waveContrast;

    // Drifting horizon marsh fog softly skimming the waterline
    waterCol += EvaluateMarshFog(uv, t) * 0.55f;

    // Seamless glowing horizon waterline (zero teeth, zero hard step)
    float horizonBlend = exp(-Sq(dy) / 0.000018f);
    float cSeam = exp(-Sq(dx) / 0.0085f);
    float mSeam = exp(-Sq((dx - 0.196f) / 0.115f));
    float3 seamCol = lerp(float3(0.11f, 0.18f, 0.34f), float3(1.12f, 0.24f, 0.62f), saturate(mSeam * 1.15f));
    seamCol = lerp(seamCol, float3(0.82f, 1.52f, 1.78f), saturate(cSeam * 1.40f));
    waterCol += seamCol * horizonBlend * smoothstep(0.49f, 0.16f, dx) * 0.66f;

    // Gentle darkening right beneath the obsidian stepped dais plinth
    float daisShade = exp(-Sq(dy / 0.011f)) * smoothstep(0.138f, 0.075f, dx) * smoothstep(0.020f, 0.052f, dx);
    waterCol *= lerp(1.0f, 0.20f, daisShade);

    // Subtle foreground marsh pads & warm amber reed sparkles
    waterCol += EvaluateMarshPads(uv, t);

    // Gentle darkening in far bottom corners so silhouetted reeds pop against the misty horizon
    float cornerDark = smoothstep(0.24f, 0.48f, dx) * smoothstep(0.32f, 0.94f, v);
    waterCol *= lerp(1.0f, 0.30f, cornerDark);

    float3 mapped = LinearToSrgb(FilmTonemap(waterCol * 1.06f));
    return float4(saturate(mapped), 1.0f);
}
