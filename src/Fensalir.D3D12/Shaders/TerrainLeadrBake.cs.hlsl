// SM 6.6 Bindless port of Rust to Dust terrain_leadr_bake.glsl (verbatim PSD covariance guard).
// M1 (RG16F):   (E[dy/dx], E[dy/dz])
// M2 (RGBA16F): (E[(dy/dx)^2], E[(dy/dz)^2], E[(dy/dx)*(dy/dz)], valid_ground)

static const uint INVALID_BINDLESS = 0xffffffffu;

struct TerrainLeadrBakeRoot
{
    uint ParamsSrv;          // 0
    uint SrcDemSrv;          // 1
    uint SrcMaskSrv;         // 2
    uint SrcM1Uav;           // 3 (mip m-1 for Stage 1)
    uint SrcM2Uav;           // 4 (mip m-1 for Stage 1)
    uint DstM1Uav;           // 5 (mip m)
    uint DstM2Uav;           // 6 (mip m)
    uint LinearClampSampler; // 7
};

ConstantBuffer<TerrainLeadrBakeRoot> gRoot : register(b0);

struct LeadrBakeParams
{
    float4 demInfo; // x=demMinY, y=demScaleSpan (0 => raw float DEM), z=domainSizeM, w=demGridRes
    uint4 dims;     // x=dstW, y=dstH, z=srcW, w=srcH
    uint4 mode;     // x=stage (0=BakeBaseFromDem, 1=DownsampleMip), y=subSamples, z=isOuterAlps, w=reserved
};

float sampleDemHeight(float2 domainUv, LeadrBakeParams params)
{
    if (gRoot.SrcDemSrv == INVALID_BINDLESS)
    {
        return 0.0f;
    }
    Texture2D<float> srcDem = ResourceDescriptorHeap[gRoot.SrcDemSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];
    float gridRes = max(2.0f, params.demInfo.w);
    float2 clamped = clamp(domainUv, 0.0f, 1.0f);
    float2 texUv = (clamped * (gridRes - 1.0f) + 0.5f) / gridRes;
    float raw = srcDem.SampleLevel(clampSamp, texUv, 0.0f);
    return (params.demInfo.y > 0.0f) ? (params.demInfo.x + raw * params.demInfo.y) : raw;
}

[numthreads(8, 8, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    StructuredBuffer<LeadrBakeParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    LeadrBakeParams params = paramsBuf[0];

    int2 gid = int2(dispatchThreadId.xy);
    int dstW = int(params.dims.x);
    int dstH = int(params.dims.y);
    if (gid.x >= dstW || gid.y >= dstH)
    {
        return;
    }

    RWTexture2D<float2> dstM1 = ResourceDescriptorHeap[gRoot.DstM1Uav];
    RWTexture2D<float4> dstM2 = ResourceDescriptorHeap[gRoot.DstM2Uav];

    if (params.mode.x == 0u)
    {
        // Stage 0: Bake mip 0 LEADR moments from DEM (+ calibrated outer Alps sub-grid variance prior)
        float domainSizeM = max(1.0f, params.demInfo.z);
        float demGridRes = max(2.0f, params.demInfo.w);
        float cellM = domainSizeM / float(dstW);
        float demStepM = domainSizeM / (demGridRes - 1.0f);
        float diffStepM = max(0.5f, demStepM);
        float diffStepUv = diffStepM / domainSizeM;

        int subN = max(1, int(params.mode.y));
        float invSub = 1.0f / float(subN);

        float sumSx = 0.0f;
        float sumSy = 0.0f;
        float sumSx2 = 0.0f;
        float sumSy2 = 0.0f;
        float sumSxsy = 0.0f;

        for (int sy_i = 0; sy_i < subN; sy_i++)
        {
            float fy = (float(gid.y) + (float(sy_i) + 0.5f) * invSub) / float(dstH);
            for (int sx_i = 0; sx_i < subN; sx_i++)
            {
                float fx = (float(gid.x) + (float(sx_i) + 0.5f) * invSub) / float(dstW);
                float2 uv = float2(fx, fy);

                float hL = sampleDemHeight(uv - float2(diffStepUv, 0.0f), params);
                float hR = sampleDemHeight(uv + float2(diffStepUv, 0.0f), params);
                float hD = sampleDemHeight(uv - float2(0.0f, diffStepUv), params);
                float hU = sampleDemHeight(uv + float2(0.0f, diffStepUv), params);

                // Match RDLD v1 sign convention: sx = +dy/dx, sy = +dy/dz
                float sx = clamp((hR - hL) / (2.0f * diffStepM), -8.0f, 8.0f);
                float sy = clamp((hU - hD) / (2.0f * diffStepM), -8.0f, 8.0f);

                sumSx += sx;
                sumSy += sy;
                sumSx2 += sx * sx;
                sumSy2 += sy * sy;
                sumSxsy += sx * sy;
            }
        }

        float invCount = 1.0f / float(subN * subN);
        float eSx = sumSx * invCount;
        float eSy = sumSy * invCount;
        float eSx2 = sumSx2 * invCount;
        float eSy2 = sumSy2 * invCount;
        float eSxsy = sumSxsy * invCount;

        // Coarse outer Alps DEM (32m/px): inject calibrated sub-grid crag slope-variance prior
        if (params.mode.z != 0u || cellM >= 16.0f)
        {
            float4 om = float4(0.0f, 0.0f, 0.0f, 1.0f);
            if (gRoot.SrcMaskSrv != INVALID_BINDLESS)
            {
                Texture2D<float4> srcMask = ResourceDescriptorHeap[gRoot.SrcMaskSrv];
                SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];
                float2 centerUv = (float2(gid) + 0.5f) / float2(float(dstW), float(dstH));
                om = srcMask.SampleLevel(clampSamp, centerUv, 0.0f);
            }
            float oWater = 1.0f - smoothstep(0.14f, 0.46f, om.a);
            float slopeMag = sqrt(eSx * eSx + eSy * eSy);
            float steepRock = clamp(max(om.r, smoothstep(0.28f, 0.85f, slopeMag)), 0.0f, 1.0f);
            float varPrior = lerp(0.010f, 0.145f, steepRock) * (1.0f - oWater);
            eSx2 += varPrior;
            eSy2 += varPrior;
        }

        // Strict PSD guard
        eSx2 = max(eSx2, eSx * eSx);
        eSy2 = max(eSy2, eSy * eSy);
        float vx = max(0.0f, eSx2 - eSx * eSx);
        float vy = max(0.0f, eSy2 - eSy * eSy);
        float cxy = clamp(eSxsy - eSx * eSy, -sqrt(vx * vy), sqrt(vx * vy));
        eSxsy = eSx * eSy + cxy;

        dstM1[gid] = float2(eSx, eSy);
        dstM2[gid] = float4(eSx2, eSy2, eSxsy, 1.0f);
        return;
    }

    // Stage 1: Exact linear 2x2 moment downsample (mip m-1 -> mip m)
    RWTexture2D<float2> srcM1 = ResourceDescriptorHeap[gRoot.SrcM1Uav];
    RWTexture2D<float4> srcM2 = ResourceDescriptorHeap[gRoot.SrcM2Uav];

    int2 srcMax = int2(int(params.dims.z) - 1, int(params.dims.w) - 1);
    int2 b = gid * 2;
    int2 p00 = clamp(b, int2(0, 0), srcMax);
    int2 p10 = clamp(b + int2(1, 0), int2(0, 0), srcMax);
    int2 p01 = clamp(b + int2(0, 1), int2(0, 0), srcMax);
    int2 p11 = clamp(b + int2(1, 1), int2(0, 0), srcMax);

    float2 m1 = 0.25f * (srcM1[p00] + srcM1[p10] + srcM1[p01] + srcM1[p11]);
    float4 m2 = 0.25f * (srcM2[p00] + srcM2[p10] + srcM2[p01] + srcM2[p11]);

    // Preserve positive-semidefinite covariance across float16 rounding
    m2.x = max(m2.x, m1.x * m1.x);
    m2.y = max(m2.y, m1.y * m1.y);
    float vx = max(0.0f, m2.x - m1.x * m1.x);
    float vy = max(0.0f, m2.y - m1.y * m1.y);
    float maxCxy = sqrt(vx * vy);
    float cxy = clamp(m2.z - m1.x * m1.y, -maxCxy, maxCxy);
    m2.z = m1.x * m1.y + cxy;
    m2.w = clamp(m2.w, 0.0f, 1.0f);

    dstM1[gid] = m1;
    dstM2[gid] = m2;
}
