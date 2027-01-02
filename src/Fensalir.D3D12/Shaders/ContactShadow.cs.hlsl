// SM 6.6 Bindless True Screen-Space Contact Shadows Compute Shader
// Raymarches 20 steps in screen UV space along the projected sun ray against Reverse-Z depth.
// Zero per-step Proj matrix multiplies; scales naturally from ~10 cm grass at 1 m to ~10 m buildings at 100 m
// with no distance fadeout. Runs on AsyncComputeQueue and outputs R8_UNorm shadow visibility mask.

static const uint STEP_COUNT = 20u;
static const uint INVALID_BINDLESS = 0xFFFFFFFFu;

struct ContactShadowParamsRoot
{
    uint ParamsSrv;
};

ConstantBuffer<ContactShadowParamsRoot> gRoot : register(b0);

struct ContactShadowParamsGpu
{
    row_major float4x4 InvProj;
    row_major float4x4 Proj;
    float3 SunDirView;
    float ScreenRayLength;
    uint DepthSrv;
    uint OutputUav;
    uint Width;
    uint Height;
    float ThicknessScale;
    float BiasScale;
    float Strength;
    uint BlueNoiseSrv;
    uint FrameIndex;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

float InterleavedGradientNoise(float2 pixelPos)
{
    return frac(52.9829189f * frac(dot(pixelPos, float2(0.06711056f, 0.00583715f))));
}

float SampleJitter(uint2 px, uint frameIndex, uint blueNoiseSrv)
{
    if (blueNoiseSrv != INVALID_BINDLESS)
    {
        Texture2DArray<float> bnTex = ResourceDescriptorHeap[blueNoiseSrv];
        float base = bnTex.Load(int4(px & 63u, frameIndex & 15u, 0));
        return frac(base + 0.61803398875f * float(frameIndex / 16u));
    }
    return InterleavedGradientNoise(float2(px));
}

float3 ReconstructViewPos(float2 uv, float depth, row_major float4x4 invProj)
{
    float4 ndc = float4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, depth, 1.0f);
    float4 view = mul(ndc, invProj);
    return view.xyz / max(view.w, 1e-6f);
}

// Fast linear view depth (positive distance along camera -Z) from Reverse-Z depth.
float3 SafeNormalize(float3 v, float3 fallback)
{
    float len2 = dot(v, v);
    return (len2 > 1e-12f && isfinite(len2)) ? (v * rsqrt(len2)) : fallback;
}

// For perspective projections, view Z depends only on NDC Z.
float LinearizeViewZ(float depth, row_major float4x4 invProj)
{
    float z = depth * invProj[2][2] + invProj[3][2];
    float w = depth * invProj[2][3] + invProj[3][3];
    return -(z / max(w, 1e-6f));
}

[numthreads(8, 8, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    StructuredBuffer<ContactShadowParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    ContactShadowParamsGpu p = paramsBuf[0];

    uint2 px = dispatchThreadId.xy;
    if (px.x >= p.Width || px.y >= p.Height)
    {
        return;
    }

    Texture2D<float> depthTex = ResourceDescriptorHeap[p.DepthSrv];
    RWTexture2D<unorm float> outMask = ResourceDescriptorHeap[p.OutputUav];

    float centerDepth = depthTex.Load(int3(px, 0));
    if (!isfinite(centerDepth) || centerDepth <= 1e-6f)
    {
        outMask[px] = 1.0f;
        return;
    }

    float2 size = float2(float(p.Width), float(p.Height));
    float2 invSize = 1.0f / size;
    float2 originUv = (float2(px) + 0.5f) * invSize;
    float3 originView = ReconstructViewPos(originUv, centerDepth, p.InvProj);
    float linearZ = max(-originView.z, 0.02f);

    float3 sunDir = SafeNormalize(p.SunDirView, float3(0.0f, 1.0f, 0.0f));
    // Keep ray endpoint safely in front of the camera plane (view space faces -Z).
    float maxT = 1.0f;
    if (sunDir.z > 1e-5f)
    {
        float distToPlane = (-0.05f - originView.z) / sunDir.z;
        if (distToPlane <= 0.005f)
        {
            outMask[px] = 1.0f;
            return;
        }
        maxT = min(maxT, distToPlane);
    }

    float3 endView = originView + sunDir * maxT;
    float4 endClip = mul(float4(endView, 1.0f), p.Proj);
    if (endClip.w <= 1e-4f)
    {
        outMask[px] = 1.0f;
        return;
    }

    float2 endNdc = endClip.xy / endClip.w;
    float2 endUv = float2(endNdc.x * 0.5f + 0.5f, 0.5f - endNdc.y * 0.5f);

    float2 uvDelta = endUv - originUv;
    float uvLen = length(uvDelta);
    if (uvLen < 1e-5f)
    {
        outMask[px] = 1.0f;
        return;
    }

    // Normalize ray in screen UV space for fixed ScreenRayLength (e.g. 0.08 = 8% of viewport).
    // Perspective-correct linear depth interpolation uses 1/z, zero per-step Proj matrix multiplies.
    float scale = p.ScreenRayLength / uvLen;
    float invZ0 = 1.0f / linearZ;
    float invZ1 = 1.0f / max(-endView.z, 0.02f);

    float invSteps = 1.0f / float(STEP_COUNT);
    float2 uvStep = uvDelta * (scale * invSteps);
    float invZStep = (invZ1 - invZ0) * (scale * invSteps);

    float thickness = max(linearZ * p.ThicknessScale, 0.02f);
    float bias = max(linearZ * p.BiasScale, 0.004f);

    float jitter = SampleJitter(px, p.FrameIndex, p.BlueNoiseSrv);
    float startOffset = 0.5f + jitter * 0.5f;
    float2 sampleUv = originUv + uvStep * startOffset;
    float curInvZ = invZ0 + invZStep * startOffset;

    float occlusion = 0.0f;
    [unroll]
    for (uint i = 0u; i < STEP_COUNT; i++)
    {
        if (sampleUv.x <= 0.001f || sampleUv.x >= 0.999f || sampleUv.y <= 0.001f || sampleUv.y >= 0.999f)
        {
            break;
        }
        if (curInvZ <= 1e-6f)
        {
            break;
        }

        int2 samplePx = clamp(int2(sampleUv * size), int2(0, 0), int2(int(p.Width) - 1, int(p.Height) - 1));
        float storedDepth = depthTex.Load(int3(samplePx, 0));
        if (storedDepth > 1e-6f)
        {
            float rayZ = 1.0f / curInvZ;
            float sceneZ = LinearizeViewZ(storedDepth, p.InvProj);
            float dz = rayZ - sceneZ;
            if (dz > bias && dz < thickness)
            {
                float edgeFade = saturate(min(min(sampleUv.x, 1.0f - sampleUv.x), min(sampleUv.y, 1.0f - sampleUv.y)) * 12.0f);
                float stepFade = 1.0f - (float(i) * invSteps);
                occlusion = max(occlusion, edgeFade * lerp(0.55f, 1.0f, stepFade));
                break;
            }
        }

        sampleUv += uvStep;
        curInvZ += invZStep;
    }

    outMask[px] = saturate(1.0f - occlusion * p.Strength);
}
