// SM 6.6 Bindless Fensalir Splash Atmosphere + Raymarched Ferrofluid Marsh Water Pixel Shader
// Samples the Thing 2.1 vector cathedral offscreen target (ResourceDescriptorHeap[CathedralSrv]),
// applies selective linear bloom, crystal micro-shimmer, horizon radiance, and a true 3D
// heightfield-raymarched 2D Quintic Perlin ferrofluid water surface with exact analytic normals.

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

// Orthonormal rotation matrix to eliminate any axis-aligned Perlin lattice artifacts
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

// Integer hash -> deterministic 2D unit gradient vector (zero modulo seams!)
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

// Viscous, glossy ferromagnetic fluid heightfield returning float3(height, dh/dx, dh/dz).
// Smooth C2 quintic swells with exact chain-rule-rotated analytic gradients.
float3 EvalFerrofluid(float2 xz, float t, float ampScale)
{
    // Broad slow heavy swells stretched horizontally like viscous liquid metal
    const float2 s0 = float2(0.56f, 1.12f);
    float3 n0 = Perlin2DGrad(xz * s0 + float2(t * 0.14f, -t * 0.28f));
    float h = n0.x * 0.24f;
    float2 g = n0.yz * (s0 * 0.24f);

    // Medium rolling ferrofluid ridges rotated to break all grid alignment
    const float2 s1 = float2(1.18f, 2.05f);
    float2 p1 = mul(kOctRot, xz * s1) + float2(-t * 0.16f + 13.7f, -t * 0.38f - 7.3f);
    float3 n1 = Perlin2DGrad(p1);
    float2 g1 = mul(n1.yz, kOctRot) * (s1 * 0.088f);
    h += n1.x * 0.088f;
    g += g1;

    // Gentle viscous meniscus ripples for smooth liquid chrome highlights
    const float2 s2 = float2(1.95f, 3.25f);
    float2 p2 = mul(kOctRot, mul(kOctRot, xz * s2)) + float2(t * 0.10f - 29.1f, -t * 0.30f + 19.4f);
    float3 n2 = Perlin2DGrad(p2);
    float2 g2 = mul(mul(n2.yz, kOctRot), kOctRot) * (s2 * 0.024f);
    h += n2.x * 0.024f;
    g += g2;

    // Soft C2 ferrofluid crest/trough shaping
    float k = 0.55f;
    float denom = 1.0f + k * h * h;
    float shaped = h / denom;
    float dShaped = (1.0f - k * h * h) / (denom * denom);
    float scale = 1.10f * ampScale;
    return float3(shaped * scale, g.x * dShaped * scale, g.y * dShaped * scale);
}

float2 DirToEquirect(float3 d)
{
    float phi = atan2(d.x, d.z);
    float theta = asin(clamp(d.y, -1.0f, 1.0f));
    return float2(phi * (0.5f / 3.14159265f) + 0.5f, 0.5f - theta * (1.0f / 3.14159265f));
}

float3 FresnelSchlick(float cosTheta, float3 f0)
{
    float t = saturate(1.0f - cosTheta);
    float t2 = t * t;
    return f0 + (1.0f - f0) * (t2 * t2 * t);
}

float3 FresnelSchlickRoughness(float cosTheta, float3 f0, float roughness)
{
    float t = saturate(1.0f - cosTheta);
    float t2 = t * t;
    float3 maxR = max(float3(1.0f - roughness, 1.0f - roughness, 1.0f - roughness), f0);
    return f0 + (maxR - f0) * (t2 * t2 * t);
}

float DistributionGgx(float ndoth, float roughness)
{
    float a = roughness * roughness;
    float a2 = a * a;
    float denom = ndoth * ndoth * (a2 - 1.0f) + 1.0f;
    return a2 / max(3.14159265f * denom * denom, 1e-6f);
}

float GeometrySchlickGgx(float ndotx, float roughness)
{
    float r = roughness + 1.0f;
    float k = (r * r) / 8.0f;
    return ndotx / max(ndotx * (1.0f - k) + k, 1e-6f);
}

float3 EvalGgxLight(float3 N, float3 V, float3 L, float3 lightColor, float3 f0, float roughness)
{
    float ndotl = saturate(dot(N, L));
    float ndotv = saturate(dot(N, V));
    if (ndotl <= 1e-4f || ndotv <= 1e-4f)
    {
        return 0.0f;
    }

    float3 H = normalize(V + L);
    float ndoth = saturate(dot(N, H));
    float hdotv = saturate(dot(H, V));

    float D = DistributionGgx(ndoth, roughness);
    float G = GeometrySchlickGgx(ndotv, roughness) * GeometrySchlickGgx(ndotl, roughness);
    float3 F = FresnelSchlick(hdotv, f0);
    float3 spec = (D * G * F) / max(4.0f * ndotv * ndotl, 1e-4f);
    return spec * lightColor * ndotl;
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
    float coreX = exp(-Sq(dx) / 0.0026f);
    float coreY = exp(-Sq((uv.y - (gSplash.HorizonY - 0.14f)) / 0.23f));
    col += float3(0.022f, 0.30f, 0.42f) * (coreX * coreY * 0.42f * pulse);

    // Extra electric-cyan sanctuary glow inside the lower diamond stack
    float lowerX = exp(-Sq(dx) / 0.00085f);
    float lowerY = exp(-Sq((uv.y - (gSplash.HorizonY - 0.075f)) / 0.092f));
    col += float3(0.06f, 0.78f, 1.05f) * (lowerX * lowerY * 0.40f * pulse);

    // Tight blazing cyan-white flare right at bottom diamond tip / top dais step
    float daisX = exp(-Sq(dx) / 0.00024f);
    float daisY = exp(-Sq((uv.y - (gSplash.HorizonY - 0.014f)) / 0.024f));
    col += float3(0.42f, 1.38f, 1.62f) * (daisX * daisY * 0.56f * pulse);

    // Crisp narrow vertical needle radiance fading softly near top edge
    float needleX = exp(-Sq(dx) / 0.000050f);
    float needleY = smoothstep(0.0f, 0.65f, uv.y) * smoothstep(gSplash.HorizonY + 0.01f, gSplash.HorizonY - 0.01f, uv.y);
    col += float3(0.10f, 0.54f, 0.72f) * (needleX * needleY * 0.36f);

    // Focused hot magenta-rose horizon pools flanking the dais
    float magPoolA = exp(-Sq((dx - 0.192f) / 0.048f));
    float magPoolB = exp(-Sq((dx - 0.246f) / 0.066f));
    float magYLow = exp(-Sq(aboveH) / 0.00082f);
    float magYMid = exp(-Sq(aboveH) / 0.0056f);
    col += float3(1.12f, 0.14f, 0.52f) * (magPoolA * magYLow * 0.52f * pulse);
    col += float3(0.42f, 0.06f, 0.28f) * (magPoolB * magYMid * 0.16f * pulse);

    // Atmospheric slate-blue marsh mist hugging the outer horizon so black reeds silhouette cleanly
    float mistX = exp(-Sq((dx - 0.36f) / 0.14f));
    float mistY = exp(-Sq(aboveH) / 0.0072f);
    col += float3(0.040f, 0.064f, 0.122f) * (mistX * mistY * 0.60f);

    // Razor-sharp luminous horizon beam: white-cyan core -> rose-pink flanks -> misty fade
    float hLineTight = exp(-Sq(dyH) / 0.0000032f);
    float hLineSoft = exp(-Sq(dyH) / 0.000060f);
    float spanFade = smoothstep(0.50f, 0.16f, dx);
    float cMask = exp(-Sq(dx) / 0.0062f);
    float mMask = exp(-Sq((dx - 0.198f) / 0.112f));
    float3 hColor = lerp(float3(0.14f, 0.22f, 0.42f), float3(1.25f, 0.26f, 0.68f), saturate(mMask * 1.18f));
    hColor = lerp(hColor, float3(0.78f, 1.50f, 1.72f), saturate(cMask * 1.38f));
    col += hColor * (hLineTight * 0.96f + hLineSoft * 0.15f) * spanFade;

    return col;
}

float3 EvaluateCrystalGrain(float2 uv, float3 baseCol)
{
    // Seam-free C2 Perlin etched crystal texture strictly inside illuminated monoliths
    float luma = dot(baseCol, float3(0.2126f, 0.7152f, 0.0722f));
    float mask = smoothstep(0.006f, 0.065f, luma);
    float n1 = Perlin2DGrad(uv * float2(110.0f, 38.0f)).x;
    float n2 = Perlin2DGrad(mul(kOctRot, uv * float2(210.0f, 130.0f))).x;
    float grain = 0.88f + 0.30f * n1;
    float sparkle = pow(saturate(n2 * 0.5f + 0.5f), 8.0f) * 0.45f;
    return baseCol * (mask * (grain - 1.0f)) + baseCol * (mask * sparkle * 1.4f);
}

float3 EvaluateMarshGlints(float2 uv, float t)
{
    float3 glow = 0.0f;
    float aspect = gSplash.Width / max(gSplash.Height, 1.0f);

    // Subtle glossy blue/cyan/amber caustic sheen pools floating on the dark ferrofluid
    const float4 spots[6] = {
        float4(0.185f, 0.918f, 0.026f, 0.0f),
        float4(0.248f, 0.946f, 0.038f, 0.0f),
        float4(0.312f, 0.892f, 0.018f, 2.0f),
        float4(0.708f, 0.902f, 0.020f, 2.0f),
        float4(0.758f, 0.934f, 0.032f, 1.0f),
        float4(0.818f, 0.942f, 0.028f, 2.0f)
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
        float n = saturate(0.45f + 0.85f * Perlin2DGrad(uv * float2(34.0f, 88.0f) + i * 5.7f + float2(t * 0.08f, 0.0f)).x);
        float patch = exp(-Sq(dist) * 1.45f) * n;
        float3 tint = (spots[i].w < 0.5f)
            ? float3(0.05f, 0.22f, 0.72f)
            : (spots[i].w < 1.5f ? float3(0.55f, 0.34f, 0.10f) : float3(0.06f, 0.38f, 0.54f));
        glow += tint * patch * 0.13f;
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
    float aspect = gSplash.Width / max(gSplash.Height, 1.0f);

    if (uv.y <= hY)
    {
        float3 baseCol = SampleCathedralLinear(cathedralTex, smp, uv);
        baseCol += EvaluateCrystalGrain(uv, baseCol);
        float3 bloom = SampleCathedralBloom(cathedralTex, smp, uv, texel, gSplash.BloomStrength);
        float3 atmo = VolumetricAtmosphere(uv, t);

        // Softly fade the very top edge of tall outer glass towers into pitch-black sky
        float topFade = smoothstep(0.015f, 0.145f, uv.y) * 0.92f + 0.08f;
        float needleKeep = exp(-Sq((uv.x - 0.5f) / 0.008f));
        float skyMask = lerp(topFade, 1.0f, needleKeep);

        float3 linearCol = baseCol * skyMask + bloom * skyMask + atmo;
        float3 mapped = LinearToSrgb(FilmTonemap(linearCol * 1.06f));
        return float4(saturate(mapped), 1.0f);
    }

    // -------------------------------------------------------------------------
    // True 3D Heightfield Raymarched Quintic Perlin Ferrofluid (uv.y > HorizonY)
    // -------------------------------------------------------------------------
    float dy = max(uv.y - hY, 0.0005f);
    float v = saturate(dy / max(1.0f - hY, 0.001f));
    float dx = abs(uv.x - 0.5f);

    // Perspective camera sitting slightly above the liquid plane looking down +Z
    const float3 ro = float3(0.0f, 1.38f, 0.0f);
    const float fovX = 0.94f;
    const float fovY = 1.24f;
    float px = (uv.x - 0.5f) * aspect;
    float3 rd = normalize(float3(px * fovX, -dy * fovY, 1.0f));

    // Smoothly calm the heightfield right at the horizon so zero black teeth or seams ever appear
    float horizonCalm = smoothstep(0.0f, 0.036f, dy);

    // Ray-slab bounds enclosing the ferrofluid wave heightfield
    const float kSlabH = 0.42f * horizonCalm + 0.002f;
    const float kMaxDist = 110.0f;
    float invRdy = 1.0f / min(rd.y, -1e-4f);
    float tStart = clamp((kSlabH - ro.y) * invRdy, 0.0f, kMaxDist);
    float tEnd   = clamp((-kSlabH - ro.y) * invRdy, tStart + 0.1f, kMaxDist);

    // 28 distance-growing raymarch steps for real 3D wave occlusion & glossy swells
    float hitT = clamp(-ro.y * invRdy, 0.0f, kMaxDist);
    float prevT = tStart;
    float3 hitSample = float3(0.0f, 0.0f, 0.0f);
    bool didHit = false;

    const int kSteps = 28;
    [loop]
    for (int i = 1; i <= kSteps; i++)
    {
        float f = (float)i / (float)kSteps;
        float currT = lerp(tStart, tEnd, f * lerp(0.55f, 1.0f, f));
        float3 pos = ro + rd * currT;
        float3 hs = EvalFerrofluid(pos.xz, t, horizonCalm);
        if (pos.y <= hs.x)
        {
            // 5 binary-search refinement steps for an exact, seam-free 3D hit point
            float a = prevT;
            float b = currT;
            [unroll]
            for (int r = 0; r < 5; r++)
            {
                float m = 0.5f * (a + b);
                float3 mp = ro + rd * m;
                float3 ms = EvalFerrofluid(mp.xz, t, horizonCalm);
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
        hitSample = EvalFerrofluid(hp.xz, t, horizonCalm);
    }

    // Exact analytic surface normal from C2 Quintic Perlin derivatives
    float distCalm = exp(-hitT / 44.0f) * smoothstep(0.0f, 0.022f, dy);
    float3 N = normalize(float3(-hitSample.y * distCalm, 1.0f, -hitSample.z * distCalm));
    float3 V = -rd;

    // True shiny metallic black PBR material (ferrofluid / liquid dark chrome)
    const float3 baseColor = float3(0.015f, 0.022f, 0.032f);
    const float metallic = 0.94f;
    const float roughness = 0.11f;
    // Blend dielectric 0.04 and conductor baseColor, with subtle dark-chrome grazing reflectance
    float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), baseColor, metallic);

    float ndotv = saturate(dot(N, V));
    float3 F_ibl = FresnelSchlickRoughness(ndotv, f0, roughness);

    // Mirror reflection ray with smooth obsidian trough self-occlusion (zero hard cutouts!)
    float3 R = reflect(rd, N);
    float selfVis = lerp(0.14f, 1.0f, smoothstep(-0.08f, 0.06f, R.y));
    float reflY = max(R.y, 0.002f);
    float reflZ = max(R.z, 0.25f);

    // Sample tiny baked 64x32 R16G16B16A16_Float equirectangular environment map
    Texture2D<float4> envTex = ResourceDescriptorHeap[gSplash.EnvMapSrv];
    float3 envDome = envTex.SampleLevel(smp, DirToEquirect(normalize(float3(R.x, max(R.y, -0.15f), R.z))), 0.0f).rgb;

    // Project reflected 3D ray cleanly onto live cathedral screen space
    float2 reflUv = float2(
        0.5f + (R.x / reflZ) / (aspect * fovX),
        hY - (reflY / reflZ) / fovY);
    float inBoundsX = smoothstep(0.0f, 0.08f, reflUv.x) * smoothstep(1.0f, 0.92f, reflUv.x);
    float inBoundsY = smoothstep(0.0f, 0.08f, reflUv.y) * smoothstep(hY, hY - 0.01f, reflUv.y);
    float liveWeight = saturate(inBoundsX * inBoundsY * step(0.0f, R.z));
    float2 clampedUv = clamp(reflUv, float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f));

    // Subtle soft anisotropic reflection blur as waves roll away
    float blurPx = 1.0f + 2.6f * v;
    float3 reflBase =
        SampleCathedralLinear(cathedralTex, smp, clampedUv) * 0.52f +
        SampleCathedralLinear(cathedralTex, smp, clamp(clampedUv + float2(0.0f, texel.y * blurPx), float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f))) * 0.24f +
        SampleCathedralLinear(cathedralTex, smp, clamp(clampedUv - float2(0.0f, texel.y * blurPx), float2(0.001f, 0.001f), float2(0.999f, hY - 0.001f))) * 0.24f;
    float3 reflBloom = SampleCathedralBloom(cathedralTex, smp, clampedUv, texel, gSplash.BloomStrength * 0.72f);
    float3 reflAtmo = VolumetricAtmosphere(clampedUv, t);
    float3 liveRefl = reflBase + reflBloom + reflAtmo;

    // Seamlessly blend baked 64x32 environment dome with crisp live cathedral reflection
    float3 envRefl = lerp(envDome, liveRefl, lerp(0.58f, 0.88f, liveWeight)) + envDome * 0.22f;

    // Metallic black PBR shading: tiny diffuse term + sharp Schlick-Fresnel chrome reflection
    float crestMask = smoothstep(-0.22f, 0.28f, hitSample.x);
    float outerCalm = lerp(0.42f, 1.0f, exp(-Sq(dx) / 0.0060f));
    float3 kD = (1.0f - F_ibl) * (1.0f - metallic) * baseColor;
    float3 ambientDiff = kD * (envDome * 0.35f + float3(0.008f, 0.014f, 0.028f));

    // Distance & wave-trough absorption gives deep liquid-obsidian troughs with mirror-bright peaks
    float3 f0Ibl = lerp(f0, float3(0.11f, 0.14f, 0.19f), 0.65f);
    float3 F_chrome = FresnelSchlickRoughness(ndotv, f0Ibl, roughness);
    float3 specIbl = envRefl * F_chrome * selfVis * outerCalm * lerp(0.58f, 1.48f, crestMask) * lerp(1.08f, 0.68f, pow(v, 0.72f));
    float3 waterCol = baseColor * 0.025f + ambientDiff + specIbl;

    // Crisp Cook-Torrance GGX microfacet specular lobes (liquid dark-chrome sheen, muted right at flat horizon!)
    float3 L_cyan = normalize(float3(0.0f, 0.14f, 1.0f));
    float3 L_magL = normalize(float3(-0.20f * aspect * fovX, 0.09f, 1.0f));
    float3 L_magR = normalize(float3( 0.20f * aspect * fovX, 0.09f, 1.0f));

    float centerFocus = exp(-Sq(dx) / lerp(0.0014f, 0.0042f, v));
    float magFocusL = exp(-Sq((uv.x - 0.305f) / 0.088f));
    float magFocusR = exp(-Sq((uv.x - 0.695f) / 0.088f));
    float ggxFade = smoothstep(0.004f, 0.042f, dy);

    float3 f0Spec = lerp(f0, float3(0.32f, 0.38f, 0.48f), 0.45f);
    waterCol += EvalGgxLight(N, V, L_cyan, float3(0.85f, 2.35f, 2.95f) * (0.45f + 1.15f * centerFocus), f0Spec, roughness) * selfVis * lerp(0.45f, 1.0f, ggxFade);
    waterCol += EvalGgxLight(N, V, L_magL, float3(1.10f, 0.18f, 0.62f) * (0.16f + 0.58f * magFocusL), f0Spec, roughness * 1.45f) * selfVis * ggxFade;
    waterCol += EvalGgxLight(N, V, L_magR, float3(1.10f, 0.18f, 0.62f) * (0.16f + 0.58f * magFocusR), f0Spec, roughness * 1.45f) * selfVis * ggxFade;

    // Seamless glowing horizon waterline
    float horizonBlend = exp(-Sq(dy) / 0.000014f);
    float cSeam = exp(-Sq(dx) / 0.0085f);
    float mSeam = exp(-Sq((dx - 0.196f) / 0.112f));
    float3 seamCol = lerp(float3(0.11f, 0.18f, 0.34f), float3(1.12f, 0.24f, 0.62f), saturate(mSeam * 1.15f));
    seamCol = lerp(seamCol, float3(0.80f, 1.50f, 1.74f), saturate(cSeam * 1.40f));
    waterCol += seamCol * horizonBlend * smoothstep(0.49f, 0.16f, dx) * 0.68f;

    // Gentle darkening right beneath the obsidian stepped dais plinth (no hard edge!)
    float daisShade = exp(-Sq(dy / 0.012f)) * smoothstep(0.138f, 0.075f, dx) * smoothstep(0.020f, 0.052f, dx);
    waterCol *= lerp(1.0f, 0.18f, daisShade);

    // Subtle organic caustic glints & tiny amber reed sparks
    waterCol += EvaluateMarshGlints(uv, t);

    // Gentle darkening in far bottom corners so silhouetted reeds pop against the misty horizon
    float cornerDark = smoothstep(0.24f, 0.48f, dx) * smoothstep(0.28f, 0.94f, v);
    waterCol *= lerp(1.0f, 0.32f, cornerDark);

    float3 mapped = LinearToSrgb(FilmTonemap(waterCol * 1.06f));
    return float4(saturate(mapped), 1.0f);
}
