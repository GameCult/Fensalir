// SM 6.6 Bindless Screen-Space Contact Shadows Compute Shader
// Raymarches 20 steps in view space along the sun direction against Reverse-Z depth.
// Runs on AsyncComputeQueue and outputs R8_UNorm shadow visibility mask.

static const uint STEP_COUNT = 20u;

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
    float RayLength;
    uint DepthSrv;
    uint OutputUav;
    uint Width;
    uint Height;
    float Thickness;
    float Bias;
    float Strength;
    float Pad0;
};

float InterleavedGradientNoise(float2 pixelPos)
{
    return frac(52.9829189f * frac(dot(pixelPos, float2(0.06711056f, 0.00583715f))));
}

float3 ReconstructViewPos(float2 uv, float depth, row_major float4x4 invProj)
{
    float4 ndc = float4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, depth, 1.0f);
    float4 view = mul(ndc, invProj);
    return view.xyz / max(view.w, 1e-6f);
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
    if (centerDepth <= 1e-6f)
    {
        outMask[px] = 1.0f;
        return;
    }

    float2 invSize = 1.0f / float2(float(p.Width), float(p.Height));
    float2 uv = (float2(px) + 0.5f) * invSize;
    float3 originView = ReconstructViewPos(uv, centerDepth, p.InvProj);
    float3 sunDir = normalize(p.SunDirView);

    float stepLen = p.RayLength / float(STEP_COUNT);
    float jitter = InterleavedGradientNoise(float2(px));
    float3 curPos = originView + sunDir * (stepLen * (0.35f + jitter * 0.65f));

    float occlusion = 0.0f;
    [unroll]
    for (uint i = 0u; i < STEP_COUNT; i++)
    {
        float4 clip = mul(float4(curPos, 1.0f), p.Proj);
        if (clip.w <= 0.001f)
        {
            break;
        }

        float3 ndc = clip.xyz / clip.w;
        float2 sampleUv = float2(ndc.x * 0.5f + 0.5f, 0.5f - ndc.y * 0.5f);
        if (sampleUv.x <= 0.002f || sampleUv.x >= 0.998f || sampleUv.y <= 0.002f || sampleUv.y >= 0.998f)
        {
            break;
        }

        int2 samplePx = clamp(int2(sampleUv * float2(float(p.Width), float(p.Height))), int2(0, 0), int2(int(p.Width) - 1, int(p.Height) - 1));
        float storedDepth = depthTex.Load(int3(samplePx, 0));
        if (storedDepth > 1e-6f)
        {
            float3 storedView = ReconstructViewPos(sampleUv, storedDepth, p.InvProj);
            // View space faces -Z, so linear positive distance is -z.
            float rayZ = -curPos.z;
            float sceneZ = -storedView.z;
            float dz = rayZ - sceneZ;
            if (dz > p.Bias && dz < p.Thickness)
            {
                float edgeFade = saturate(min(min(sampleUv.x, 1.0f - sampleUv.x), min(sampleUv.y, 1.0f - sampleUv.y)) * 12.0f);
                float distFade = 1.0f - (float(i) / float(STEP_COUNT));
                occlusion = max(occlusion, edgeFade * lerp(0.45f, 1.0f, distFade));
                break;
            }
        }

        curPos += sunDir * stepLen;
    }

    outMask[px] = saturate(1.0f - occlusion * p.Strength);
}
