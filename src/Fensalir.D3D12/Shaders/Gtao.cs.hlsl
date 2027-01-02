// SM 6.6 Bindless Ground-Truth Ambient Occlusion (GTAO) Compute Shader
// Runs on AsyncComputeQueue reading Reverse-Z R32_Float depth and writing R16_Float raw AO.

static const float PI = 3.14159265359f;
static const uint SLICE_COUNT = 4u;
static const uint STEP_COUNT = 4u;

struct GtaoConstants
{
    row_major float4x4 InvProj;
    uint DepthSrv;
    uint OutputUav;
    uint Width;
    uint Height;
    float Radius;
    float Intensity;
    float Power;
    float FalloffRange;
};

ConstantBuffer<GtaoConstants> gRoot : register(b0);

float InterleavedGradientNoise(float2 pixelPos)
{
    return frac(52.9829189f * frac(dot(pixelPos, float2(0.06711056f, 0.00583715f))));
}

float3 ReconstructViewPos(float2 uv, float depth)
{
    float4 ndc = float4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, depth, 1.0f);
    float4 view = mul(ndc, gRoot.InvProj);
    return view.xyz / max(view.w, 1e-6f);
}

float LoadDepthClamped(Texture2D<float> depthTex, int2 px)
{
    int2 maxPx = int2(int(gRoot.Width) - 1, int(gRoot.Height) - 1);
    return depthTex.Load(int3(clamp(px, int2(0, 0), maxPx), 0));
}

float3 ReconstructViewNormal(Texture2D<float> depthTex, int2 px, float3 centerPos, float2 invSize)
{
    float2 uvC = (float2(px) + 0.5f) * invSize;
    float dL = LoadDepthClamped(depthTex, px + int2(-1, 0));
    float dR = LoadDepthClamped(depthTex, px + int2(1, 0));
    float dU = LoadDepthClamped(depthTex, px + int2(0, -1));
    float dD = LoadDepthClamped(depthTex, px + int2(0, 1));

    float3 pL = ReconstructViewPos(uvC + float2(-invSize.x, 0.0f), dL);
    float3 pR = ReconstructViewPos(uvC + float2(invSize.x, 0.0f), dR);
    float3 pU = ReconstructViewPos(uvC + float2(0.0f, -invSize.y), dU);
    float3 pD = ReconstructViewPos(uvC + float2(0.0f, invSize.y), dD);

    // Pick smaller finite difference on each axis to suppress silhouette edge halos.
    float3 dx = (abs(pR.z - centerPos.z) < abs(centerPos.z - pL.z)) ? (pR - centerPos) : (centerPos - pL);
    float3 dy = (abs(pD.z - centerPos.z) < abs(centerPos.z - pU.z)) ? (pD - centerPos) : (centerPos - pU);

    // In screen coords, +x is right and +y is down; cross(dy, dx) faces camera (+Z in RH view space).
    // At close range (e.g. 2-3 m at 720p+), |dx| and |dy| are ~0.002 m so |cross(dy, dx)|^2 ~ 1e-11.
    // Keep the degeneracy guard far below close-range pixel differentials to avoid snapping normals to (0,0,1).
    float3 n = cross(dy, dx);
    float len2 = dot(n, n);
    if (!(len2 > 1e-20f) || !isfinite(len2))
    {
        float cLen2 = dot(centerPos, centerPos);
        return (cLen2 > 1e-12f && isfinite(cLen2)) ? (-centerPos * rsqrt(cLen2)) : float3(0.0f, 0.0f, 1.0f);
    }
    return n * rsqrt(len2);
}

[numthreads(8, 8, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 px = dispatchThreadId.xy;
    if (px.x >= gRoot.Width || px.y >= gRoot.Height)
    {
        return;
    }

    Texture2D<float> depthTex = ResourceDescriptorHeap[gRoot.DepthSrv];
    RWTexture2D<float> outAo = ResourceDescriptorHeap[gRoot.OutputUav];

    float centerDepth = depthTex.Load(int3(px, 0));
    if (!(centerDepth > 1e-6f) || !isfinite(centerDepth))
    {
        outAo[px] = 1.0f;
        return;
    }

    float2 invSize = 1.0f / float2(float(gRoot.Width), float(gRoot.Height));
    float2 centerUv = (float2(px) + 0.5f) * invSize;
    float3 viewPos = ReconstructViewPos(centerUv, centerDepth);
    float3 viewNormal = ReconstructViewNormal(depthTex, int2(px), viewPos, invSize);
    float vpLen2 = dot(viewPos, viewPos);
    float3 viewDir = (vpLen2 > 1e-12f && isfinite(vpLen2)) ? (-viewPos * rsqrt(vpLen2)) : float3(0.0f, 0.0f, 1.0f);

    // Screen-space radius scaled by projected distance derived from InvProj._22 (= tan(fovY * 0.5)).
    float dist = max(-viewPos.z, 0.1f);
    float projScale = gRoot.Height * 0.5f * rcp(max(abs(gRoot.InvProj._22), 1e-5f));
    float pixelRadius = clamp(gRoot.Radius * projScale / dist, 3.0f, 48.0f);

    float noise = InterleavedGradientNoise(float2(px));
    float baseAngle = noise * PI;
    float visibility = 0.0f;
    float validSlices = 0.0f;

    [unroll]
    for (uint s = 0u; s < SLICE_COUNT; s++)
    {
        float phi = baseAngle + (float(s) / float(SLICE_COUNT)) * PI;
        float2 omega = float2(cos(phi), sin(phi));

        // Project view normal into the slice plane.
        float3 dirVec = float3(omega.x, -omega.y, 0.0f);
        float3 orthoDir = dirVec - viewDir * dot(dirVec, viewDir);
        float orthoLen = length(orthoDir);
        if (!(orthoLen > 1e-4f) || !isfinite(orthoLen))
        {
            continue;
        }
        orthoDir /= orthoLen;

        float3 axisRaw = cross(viewDir, orthoDir);
        float axisLen2 = dot(axisRaw, axisRaw);
        if (!(axisLen2 > 1e-12f) || !isfinite(axisLen2))
        {
            continue;
        }
        float3 axisVec = axisRaw * rsqrt(axisLen2);
        float3 projNormal = viewNormal - axisVec * dot(viewNormal, axisVec);
        float projNormalLen = length(projNormal);
        if (!(projNormalLen > 1e-4f) || !isfinite(projNormalLen))
        {
            continue;
        }

        float cosN = clamp(dot(projNormal / projNormalLen, viewDir), -1.0f, 1.0f);
        float signN = (dot(projNormal, orthoDir) >= 0.0f) ? 1.0f : -1.0f;
        float nAngle = signN * acos(cosN);

        float maxCosH0 = -1.0f;
        float maxCosH1 = -1.0f;

        [unroll]
        for (uint step = 1u; step <= STEP_COUNT; step++)
        {
            float t = (float(step) - 0.35f + noise * 0.35f) / float(STEP_COUNT);
            float2 stepOffsetPx = omega * max(t * t * pixelRadius, float(step));

            // Positive direction (+omega)
            int2 p0 = int2(round(float2(px) + stepOffsetPx));
            if (p0.x >= 0 && p0.y >= 0 && p0.x < int(gRoot.Width) && p0.y < int(gRoot.Height))
            {
                float d0 = depthTex.Load(int3(p0, 0));
                if (d0 > 1e-6f)
                {
                    float3 sPos0 = ReconstructViewPos((float2(p0) + 0.5f) * invSize, d0);
                    float3 delta0 = sPos0 - viewPos;
                    float len0 = length(delta0);
                    if (len0 > 1e-3f && len0 < gRoot.Radius * 2.5f)
                    {
                        float falloff = saturate(1.0f - len0 / max(gRoot.FalloffRange, 0.01f));
                        float cosH = clamp(dot(delta0 / len0, viewDir), -1.0f, 1.0f);
                        cosH = lerp(-1.0f, cosH, falloff);
                        maxCosH0 = max(maxCosH0, cosH);
                    }
                }
            }

            // Negative direction (-omega)
            int2 p1 = int2(round(float2(px) - stepOffsetPx));
            if (p1.x >= 0 && p1.y >= 0 && p1.x < int(gRoot.Width) && p1.y < int(gRoot.Height))
            {
                float d1 = depthTex.Load(int3(p1, 0));
                if (d1 > 1e-6f)
                {
                    float3 sPos1 = ReconstructViewPos((float2(p1) + 0.5f) * invSize, d1);
                    float3 delta1 = sPos1 - viewPos;
                    float len1 = length(delta1);
                    if (len1 > 1e-3f && len1 < gRoot.Radius * 2.5f)
                    {
                        float falloff = saturate(1.0f - len1 / max(gRoot.FalloffRange, 0.01f));
                        float cosH = clamp(dot(delta1 / len1, viewDir), -1.0f, 1.0f);
                        cosH = lerp(-1.0f, cosH, falloff);
                        maxCosH1 = max(maxCosH1, cosH);
                    }
                }
            }
        }

        // Clamp horizon angles against the surface normal hemisphere.
        float h0 = nAngle + clamp(acos(clamp(maxCosH0, -1.0f, 1.0f)) - nAngle, -PI * 0.5f, PI * 0.5f);
        float h1 = nAngle + clamp(-acos(clamp(maxCosH1, -1.0f, 1.0f)) - nAngle, -PI * 0.5f, PI * 0.5f);

        // Analytic cosine-weighted arc integral (Jimenez GTAO).
        float sinN = sin(nAngle);
        float vd0 = 0.25f * (-cos(2.0f * h0 - nAngle) + cosN + 2.0f * h0 * sinN);
        float vd1 = 0.25f * (-cos(2.0f * h1 - nAngle) + cosN + 2.0f * h1 * sinN);
        visibility += projNormalLen * (vd0 + vd1);
        validSlices += 1.0f;
    }

    float ao = (validSlices > 0.0f) ? (visibility / validSlices) : 1.0f;
    ao = saturate(ao);
    ao = lerp(1.0f, pow(max(1e-6f, ao), max(gRoot.Power, 0.1f)), saturate(gRoot.Intensity));
    outAo[px] = clamp(ao, 0.0f, 1.0f);
}
