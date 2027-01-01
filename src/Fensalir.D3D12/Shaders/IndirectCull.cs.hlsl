// SM 6.6 GPU-Driven Frustum Culling Compute Shader (Reverse-Z [0, 1] clip depth)
// Tests world-space bounding spheres against the 6 frustum planes extracted from
// ViewProjUnjittered (row-vector convention: clip = worldPos * VP) and atomically appends
// surviving ExecuteIndirect draw arguments + GPU counter buffer.

struct IndirectCullRootConstants
{
    uint FrameCameraSrv;
    uint InstanceSrv;
    uint TemplateSrv;
    uint ArgBufferUav;
    uint CountBufferUav;
    uint InstanceCount;
    uint Pad0;
    uint Pad1;
};

ConstantBuffer<IndirectCullRootConstants> gRoot : register(b0);

struct PbrFrameCameraGpu
{
    row_major float4x4 ViewProjJittered;
    row_major float4x4 ViewProjUnjittered;
    row_major float4x4 PrevViewProjUnjittered;
    row_major float4x4 InvViewProjUnjittered;
    float3 CameraPos;
    float Pad0;
    float2 JitterNdc;
    float2 PrevJitterNdc;
};

struct MeshDrawTemplateGpu
{
    uint VertexSrv;
    uint IndexSrv;
    uint MaterialSrv;
    uint FirstIndex;
    uint IndexCount;
    uint MaterialIndex;
    uint Pad0;
    uint Pad1;
};

struct IndirectInstanceGpu
{
    row_major float4x4 Model;
    row_major float4x4 PrevModel;
    row_major float4x4 NormalMatrix;
    float3 BoundsCenter;
    float BoundsRadius;
    uint MeshIndex;
    uint MaterialIndex;
    uint VerseMask;
    uint Pad1;
};

// Matches ID3D12CommandSignature:
// - IndirectArgumentType.Constant (1 DWORD -> PbrRootConstants.BaseInstance at offset 9)
// - IndirectArgumentType.Draw (4 DWORDs)
struct IndirectDrawArg
{
    uint BaseInstance;
    uint VertexCountPerInstance;
    uint InstanceCount;
    uint StartVertexLocation;
    uint StartInstanceLocation;
};

float4 NormalizePlane(float4 p)
{
    float len = length(p.xyz);
    return (len > 1e-8f) ? (p / len) : float4(0.0f, 0.0f, 0.0f, 1.0f);
}

bool SphereInFrustumReverseZ(float4x4 vp, float3 center, float radius)
{
    // Row-vector convention (clip = worldPos * VP): clip components are columns of VP.
    float4 col0 = float4(vp._11, vp._21, vp._31, vp._41);
    float4 col1 = float4(vp._12, vp._22, vp._32, vp._42);
    float4 col2 = float4(vp._13, vp._23, vp._33, vp._43);
    float4 col3 = float4(vp._14, vp._24, vp._34, vp._44);

    // Reverse-Z [0, 1] inward-pointing planes:
    float4 planes[6];
    planes[0] = NormalizePlane(col3 + col0); // Left:   x >= -w
    planes[1] = NormalizePlane(col3 - col0); // Right:  x <=  w
    planes[2] = NormalizePlane(col3 + col1); // Bottom: y >= -w
    planes[3] = NormalizePlane(col3 - col1); // Top:    y <=  w
    planes[4] = NormalizePlane(col2);        // Far:    z >=  0
    planes[5] = NormalizePlane(col3 - col2); // Near:   z <=  w

    [unroll]
    for (uint i = 0u; i < 6u; i++)
    {
        float dist = dot(planes[i].xyz, center) + planes[i].w;
        if (dist < -radius)
        {
            return false;
        }
    }
    return true;
}

[numthreads(64, 1, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint idx = dispatchThreadId.x;
    if (idx >= gRoot.InstanceCount)
    {
        return;
    }

    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<IndirectInstanceGpu> instances = ResourceDescriptorHeap[gRoot.InstanceSrv];
    StructuredBuffer<MeshDrawTemplateGpu> templates = ResourceDescriptorHeap[gRoot.TemplateSrv];
    RWStructuredBuffer<IndirectDrawArg> argBuf = ResourceDescriptorHeap[gRoot.ArgBufferUav];
    RWStructuredBuffer<uint> countBuf = ResourceDescriptorHeap[gRoot.CountBufferUav];

    PbrFrameCameraGpu cam = camBuf[0];
    IndirectInstanceGpu inst = instances[idx];

    if (!SphereInFrustumReverseZ(cam.ViewProjUnjittered, inst.BoundsCenter, inst.BoundsRadius))
    {
        return;
    }

    MeshDrawTemplateGpu tpl = templates[inst.MeshIndex];

    uint outIdx = 0u;
    InterlockedAdd(countBuf[0], 1u, outIdx);

    IndirectDrawArg arg;
    arg.BaseInstance = idx;
    arg.VertexCountPerInstance = tpl.IndexCount;
    arg.InstanceCount = 1u;
    arg.StartVertexLocation = 0u;
    arg.StartInstanceLocation = 0u;
    argBuf[outIdx] = arg;
}
