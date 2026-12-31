// Front-to-back analytical integration across the 160x90x64 froxel grid.

#include "VolumetricCommon.hlsl"

struct IntegrateRootConstants
{
    uint FroxelScatterSrv;
    uint FroxelIntegratedUav;
    uint DimXY; // (DimX & 0xFFFF) | ((DimY & 0xFFFF) << 16)
    uint DimZ;
    float ZNear;
    float ZFar;
};

ConstantBuffer<IntegrateRootConstants> gRoot : register(b0);

float SliceToViewZ(float slice, float zNear, float zFar, float dimZ)
{
    return zNear * pow(zFar / max(zNear, 1e-4f), slice / max(dimZ, 1.0f));
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID)
{
    uint dimX = gRoot.DimXY & 0xFFFFu;
    uint dimY = (gRoot.DimXY >> 16) & 0xFFFFu;
    if (dtid.x >= dimX || dtid.y >= dimY)
    {
        return;
    }

    Texture3D<float4> scatterTex = ResourceDescriptorHeap[gRoot.FroxelScatterSrv];
    RWTexture3D<float4> integratedUav = ResourceDescriptorHeap[gRoot.FroxelIntegratedUav];

    float zNear = max(gRoot.ZNear, 1e-4f);
    float zFar = max(gRoot.ZFar, zNear + 1e-3f);
    float fDimZ = float(max(gRoot.DimZ, 1u));

    float3 accumL = 0.0f;
    float3 accumT = 1.0f;

    for (uint z = 0u; z < gRoot.DimZ; z++)
    {
        float z0 = SliceToViewZ(float(z), zNear, zFar, fDimZ);
        float z1 = SliceToViewZ(float(z + 1u), zNear, zFar, fDimZ);
        float ds = max(z1 - z0, 1e-4f);

        float4 s = scatterTex.Load(int4(dtid.x, dtid.y, z, 0));
        MediumSample m;
        m.SigmaS = 0.0f;
        m.SigmaT = float3(s.a, s.a, s.a);
        m.InScatter = max(s.rgb, 0.0f);
        m.Emission = 0.0f;

        IntegrateStep(m, ds, accumL, accumT);

        float scalarT = (accumT.x + accumT.y + accumT.z) * (1.0f / 3.0f);
        integratedUav[uint3(dtid.x, dtid.y, z)] = float4(accumL, scalarT);
    }
}
