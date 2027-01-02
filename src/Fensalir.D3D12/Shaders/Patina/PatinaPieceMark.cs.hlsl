// SM 6.6 Patina piece-border & bounding-reach kernels: MasonryMark, StoneMark, MasonryBox.
// Mirrors patina/tex/wgsl/pattern/{masonry_mark,stone_mark,masonry_box}.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaPieceBoxParams
{
    int Step;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

[numthreads(8, 8, 1)]
void MasonryMark(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    Texture2D<uint4> piecesTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    RWTexture2D<float4> outMask = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outBox = ResourceDescriptorHeap[gRoot.OutputUav1];

    int2 n = int2(ctx.Size);
    int2 pos = int2(gid.xy);
    uint me = piecesTex.Load(int3(pos, 0)).r;
    bool edge = load_wrapped_u(piecesTex, pos + int2(1, 0), n).r != me
             || load_wrapped_u(piecesTex, pos - int2(1, 0), n).r != me
             || load_wrapped_u(piecesTex, pos + int2(0, 1), n).r != me
             || load_wrapped_u(piecesTex, pos - int2(0, 1), n).r != me;
    outMask[pos] = gray4(edge ? 1.0f : 0.0f);
    outBox[pos] = float4(0.0f, 0.0f, 0.0f, 0.0f);
}

[numthreads(8, 8, 1)]
void StoneMark(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    Texture2D<uint4> piecesTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    RWTexture2D<float4> outMask = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outBox = ResourceDescriptorHeap[gRoot.OutputUav1];

    int2 n = int2(ctx.Size);
    int2 pos = int2(gid.xy);
    uint me = piecesTex.Load(int3(pos, 0)).r;
    bool edge = load_wrapped_u(piecesTex, pos + int2(1, 0), n).r != me
             || load_wrapped_u(piecesTex, pos - int2(1, 0), n).r != me
             || load_wrapped_u(piecesTex, pos + int2(0, 1), n).r != me
             || load_wrapped_u(piecesTex, pos - int2(0, 1), n).r != me;
    outMask[pos] = gray4((edge && me != 0u) ? 1.0f : 0.0f);
    outBox[pos] = float4(0.0f, 0.0f, 0.0f, 0.0f);
}

[numthreads(8, 8, 1)]
void MasonryBox(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaPieceBoxParams p = paramsBuf.Load<PatinaPieceBoxParams>(gRoot.ParamsByteOffset);

    Texture2D<uint4> piecesTex = ResourceDescriptorHeap[gRoot.InputSrv0];
    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.InputSrv1];
    RWTexture2D<float4> outDst = ResourceDescriptorHeap[gRoot.OutputUav0];

    int2 n = int2(ctx.Size);
    int2 pos = int2(gid.xy);
    uint me = piecesTex.Load(int3(pos, 0)).r;
    float4 box = srcTex.Load(int3(pos, 0));
    for (int dy = -1; dy <= 1; dy++)
    {
        for (int dx = -1; dx <= 1; dx++)
        {
            int2 o = int2(dx, dy) * p.Step;
            if ((dx == 0 && dy == 0) || load_wrapped_u(piecesTex, pos + o, n).r != me)
            {
                continue;
            }
            box = max(box, load_wrapped(srcTex, pos + o, n) + float4(-float2(o), float2(o)));
        }
    }
    outDst[pos] = min(box, float4(float2(n), float2(n)));
}
