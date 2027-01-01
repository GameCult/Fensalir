// SM 6.6 Indirect Draw Argument Builder for Cluster Rasterization

struct ClusterIndirectBuildRootConstants
{
    uint VisibleCounterSrv;
    uint DrawArgsUav;
    uint MaxVisibleClusters;
    uint MaxClusterTris;
};

ConstantBuffer<ClusterIndirectBuildRootConstants> gRoot : register(b0);

struct ClusterDrawArgsGpu
{
    uint VertexCountPerInstance;
    uint InstanceCount;
    uint StartVertexLocation;
    uint StartInstanceLocation;
};

[numthreads(1, 1, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    if (dispatchThreadId.x != 0u)
    {
        return;
    }

    StructuredBuffer<uint> counterBuf = ResourceDescriptorHeap[gRoot.VisibleCounterSrv];
    RWStructuredBuffer<ClusterDrawArgsGpu> argsBuf = ResourceDescriptorHeap[gRoot.DrawArgsUav];

    uint visibleCount = min(counterBuf[0], gRoot.MaxVisibleClusters);

    ClusterDrawArgsGpu args;
    args.VertexCountPerInstance = gRoot.MaxClusterTris * 3u;
    args.InstanceCount = visibleCount;
    args.StartVertexLocation = 0u;
    args.StartInstanceLocation = 0u;
    argsBuf[0] = args;
}
