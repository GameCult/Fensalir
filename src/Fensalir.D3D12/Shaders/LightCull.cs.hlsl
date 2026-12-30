// SM 6.6 Bindless Tiled Light Culling Compute Shader (16x16 screen tiles)
// Computes per-tile min/max Reverse-Z depth and culls punctual point/spot lights
// into compact per-tile index lists. Runs on AsyncComputeQueue.

static const uint TILE_SIZE = 16u;
static const uint MAX_LIGHTS_PER_TILE = 64u;

struct LightCullRoot
{
    uint ParamsSrv;
};

ConstantBuffer<LightCullRoot> gRoot : register(b0);

struct LightCullParamsGpu
{
    row_major float4x4 View;
    row_major float4x4 InvProj;
    uint DepthSrv;
    uint LightBufferSrv;
    uint TileHeaderUav;
    uint TileIndicesUav;
    uint Width;
    uint Height;
    uint TileCountX;
    uint LightCount;
};

struct PunctualLightGpu
{
    float3 Position;
    float Range;
    float3 Color;
    float Intensity;
    float3 Direction;
    float InnerCos;
    float OuterCos;
    uint Type; // 0 = Point, 1 = Spot
    uint Pad0;
    uint Pad1;
};

groupshared uint gsMinDepthBits;
groupshared uint gsMaxDepthBits;
groupshared uint gsLightCount;
groupshared uint gsLightIndices[MAX_LIGHTS_PER_TILE];

float3 ReconstructViewPos(float2 uv, float depth, row_major float4x4 invProj)
{
    float4 ndc = float4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, depth, 1.0f);
    float4 view = mul(ndc, invProj);
    return view.xyz / max(view.w, 1e-6f);
}

[numthreads(TILE_SIZE, TILE_SIZE, 1)]
void main(
    uint3 groupId : SV_GroupID,
    uint3 groupThreadId : SV_GroupThreadID,
    uint groupIndex : SV_GroupIndex,
    uint3 dispatchThreadId : SV_DispatchThreadID)
{
    StructuredBuffer<LightCullParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    LightCullParamsGpu p = paramsBuf[0];

    if (groupIndex == 0u)
    {
        gsMinDepthBits = 0x7f7fffffu; // +FLT_MAX
        gsMaxDepthBits = 0u;
        gsLightCount = 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    Texture2D<float> depthTex = ResourceDescriptorHeap[p.DepthSrv];
    uint2 px = dispatchThreadId.xy;
    if (px.x < p.Width && px.y < p.Height)
    {
        float d = depthTex.Load(int3(px, 0));
        if (d > 1e-6f)
        {
            uint dBits = asuint(d);
            InterlockedMin(gsMinDepthBits, dBits);
            InterlockedMax(gsMaxDepthBits, dBits);
        }
    }
    GroupMemoryBarrierWithGroupSync();

    uint tileIdx = groupId.y * p.TileCountX + groupId.x;
    uint baseOffset = tileIdx * MAX_LIGHTS_PER_TILE;

    float minDepth = asfloat(gsMinDepthBits);
    float maxDepth = asfloat(gsMaxDepthBits);
    bool hasGeometry = (maxDepth > 1e-6f);

    if (hasGeometry && p.LightCount > 0u)
    {
        // Build view-space frustum planes for this 16x16 tile.
        float2 invSize = 1.0f / float2(float(p.Width), float(p.Height));
        float2 uvMin = float2(groupId.xy * TILE_SIZE) * invSize;
        float2 uvMax = min(float2((groupId.xy + 1u) * TILE_SIZE) * invSize, float2(1.0f, 1.0f));

        float3 c00 = normalize(ReconstructViewPos(float2(uvMin.x, uvMin.y), 0.5f, p.InvProj)); // top-left
        float3 c10 = normalize(ReconstructViewPos(float2(uvMax.x, uvMin.y), 0.5f, p.InvProj)); // top-right
        float3 c01 = normalize(ReconstructViewPos(float2(uvMin.x, uvMax.y), 0.5f, p.InvProj)); // bottom-left
        float3 c11 = normalize(ReconstructViewPos(float2(uvMax.x, uvMax.y), 0.5f, p.InvProj)); // bottom-right

        // Inward-pointing plane normals passing through view origin (0,0,0) in RH view space.
        float3 planeL = normalize(cross(c01, c00));
        float3 planeR = normalize(cross(c10, c11));
        float3 planeT = normalize(cross(c00, c10));
        float3 planeB = normalize(cross(c11, c01));

        // Reverse-Z: maxDepth is closest (-z smallest), minDepth is farthest (-z largest).
        float nearZ = -ReconstructViewPos((uvMin + uvMax) * 0.5f, maxDepth, p.InvProj).z;
        float farZ = -ReconstructViewPos((uvMin + uvMax) * 0.5f, minDepth, p.InvProj).z;

        StructuredBuffer<PunctualLightGpu> lights = ResourceDescriptorHeap[p.LightBufferSrv];
        for (uint i = groupIndex; i < p.LightCount; i += TILE_SIZE * TILE_SIZE)
        {
            PunctualLightGpu light = lights[i];
            float3 centerView = mul(float4(light.Position, 1.0f), p.View).xyz;
            float r = light.Range;
            float centerDist = -centerView.z;

            // Depth slab overlap
            if (centerDist + r < nearZ || centerDist - r > farZ)
            {
                continue;
            }

            // Frustum side planes (distance >= -r means inside or intersecting sphere)
            bool inside =
                dot(planeL, centerView) >= -r &&
                dot(planeR, centerView) >= -r &&
                dot(planeT, centerView) >= -r &&
                dot(planeB, centerView) >= -r;

            if (inside)
            {
                uint dst = 0u;
                InterlockedAdd(gsLightCount, 1u, dst);
                if (dst < MAX_LIGHTS_PER_TILE)
                {
                    gsLightIndices[dst] = i;
                }
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();

    uint finalCount = min(gsLightCount, MAX_LIGHTS_PER_TILE);
    RWStructuredBuffer<uint2> tileHeaders = ResourceDescriptorHeap[p.TileHeaderUav];
    RWStructuredBuffer<uint> tileIndices = ResourceDescriptorHeap[p.TileIndicesUav];

    if (groupIndex == 0u)
    {
        tileHeaders[tileIdx] = uint2(baseOffset, finalCount);
    }

    for (uint j = groupIndex; j < finalCount; j += TILE_SIZE * TILE_SIZE)
    {
        tileIndices[baseOffset + j] = gsLightIndices[j];
    }
}
