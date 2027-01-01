#include "FluidCommon.hlsl"

struct PatchIndirRoot
{
    uint Dword0; // PatchIndirection: ParamsSrv     | ClearGridUint: TargetUav
    uint Dword1; // PatchIndirection: IndirPatchSrv | ClearGridUint: DimX
    uint Dword2; // PatchIndirection: MacroPatchSrv | ClearGridUint: DimY
    uint Dword3; // PatchIndirection: IndirUav0     | ClearGridUint: DimZ
    uint Dword4; // PatchIndirection: IndirUav1     | ClearGridUint: FillValue
    uint IndirUav2;
    uint IndirUav3;
    uint MacroMaskUav;
};

ConstantBuffer<PatchIndirRoot> gRoot : register(b0);

[numthreads(64, 1, 1)]
void PatchIndirection(uint3 dtid : SV_DispatchThreadID)
{
    StructuredBuffer<FluidParams> pBuf = ResourceDescriptorHeap[gRoot.Dword0];
    FluidParams p = pBuf[0];

    uint gid = dtid.x;
    if (gid < p.Counts1.y)
    {
        StructuredBuffer<FluidIndirPatch> indirBuf = ResourceDescriptorHeap[gRoot.Dword1];
        FluidIndirPatch patch = indirBuf[gid];
        uint lod = patch.LodAndSlot >> 16u;
        uint slot = patch.LodAndSlot & 0xFFFFu;
        int3 coord = int3(patch.Tx, patch.Ty, patch.Tz);

        if (lod == 0u)
        {
            RWTexture3D<uint> tex = ResourceDescriptorHeap[gRoot.Dword3];
            tex[coord] = slot;
        }
        else if (lod == 1u)
        {
            RWTexture3D<uint> tex = ResourceDescriptorHeap[gRoot.Dword4];
            tex[coord] = slot;
        }
        else if (lod == 2u)
        {
            RWTexture3D<uint> tex = ResourceDescriptorHeap[gRoot.IndirUav2];
            tex[coord] = slot;
        }
        else
        {
            RWTexture3D<uint> tex = ResourceDescriptorHeap[gRoot.IndirUav3];
            tex[coord] = slot;
        }
    }

    if (gid < p.Counts1.z)
    {
        StructuredBuffer<FluidMacroPatch> macroBuf = ResourceDescriptorHeap[gRoot.Dword2];
        FluidMacroPatch mp = macroBuf[gid];
        RWTexture3D<uint> macroTex = ResourceDescriptorHeap[gRoot.MacroMaskUav];
        macroTex[int3(mp.Mx, mp.My, mp.Mz)] = mp.Mask & 0x0Fu;
    }
}

[numthreads(4, 4, 4)]
void ClearGridUint(uint3 dtid : SV_DispatchThreadID)
{
    uint3 dims = uint3(gRoot.Dword1, gRoot.Dword2, gRoot.Dword3);
    if (any(dtid >= dims))
    {
        return;
    }

    RWTexture3D<uint> targetTex = ResourceDescriptorHeap[gRoot.Dword0];
    targetTex[dtid] = gRoot.Dword4;
}
