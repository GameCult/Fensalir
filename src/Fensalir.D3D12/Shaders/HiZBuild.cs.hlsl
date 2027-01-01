// SM 6.6 Reverse-Z Hi-Z Pyramid Builder
// Mip 0: conservative box-min cover from full-resolution depth buffer to PrevPoT(W) x PrevPoT(H).
// Mip 1..N-1: exact 2x2 min reduction from previous mip.

struct HiZBuildRootConstants
{
    uint SrcSrv;
    uint DstUav;
    uint SrcWidth;
    uint SrcHeight;
    uint DstWidth;
    uint DstHeight;
    uint Mode; // 0 = Mip0 box-min cover, 1 = 2x2 downsample
    uint Pad0;
};

ConstantBuffer<HiZBuildRootConstants> gRoot : register(b0);

[numthreads(8, 8, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 dst = dispatchThreadId.xy;
    if (dst.x >= gRoot.DstWidth || dst.y >= gRoot.DstHeight)
    {
        return;
    }

    Texture2D<float> srcTex = ResourceDescriptorHeap[gRoot.SrcSrv];
    RWTexture2D<float> dstTex = ResourceDescriptorHeap[gRoot.DstUav];

    if (gRoot.Mode == 0u)
    {
        uint x0 = (uint)floor((float(dst.x) * float(gRoot.SrcWidth)) / float(gRoot.DstWidth));
        uint y0 = (uint)floor((float(dst.y) * float(gRoot.SrcHeight)) / float(gRoot.DstHeight));
        uint x1 = (uint)ceil((float(dst.x + 1u) * float(gRoot.SrcWidth)) / float(gRoot.DstWidth));
        uint y1 = (uint)ceil((float(dst.y + 1u) * float(gRoot.SrcHeight)) / float(gRoot.DstHeight));

        x0 = min(x0, gRoot.SrcWidth - 1u);
        y0 = min(y0, gRoot.SrcHeight - 1u);
        x1 = clamp(x1, x0 + 1u, gRoot.SrcWidth);
        y1 = clamp(y1, y0 + 1u, gRoot.SrcHeight);

        float minDepth = 1.0f;
        for (uint y = y0; y < y1; y++)
        {
            for (uint x = x0; x < x1; x++)
            {
                float d = srcTex.Load(int3(int(x), int(y), 0));
                minDepth = min(minDepth, d);
            }
        }
        dstTex[dst] = minDepth;
    }
    else
    {
        uint maxSrcX = gRoot.SrcWidth - 1u;
        uint maxSrcY = gRoot.SrcHeight - 1u;
        uint sx0 = min(dst.x * 2u, maxSrcX);
        uint sy0 = min(dst.y * 2u, maxSrcY);
        uint sx1 = min(sx0 + 1u, maxSrcX);
        uint sy1 = min(sy0 + 1u, maxSrcY);

        float d00 = srcTex.Load(int3(int(sx0), int(sy0), 0));
        float d10 = srcTex.Load(int3(int(sx1), int(sy0), 0));
        float d01 = srcTex.Load(int3(int(sx0), int(sy1), 0));
        float d11 = srcTex.Load(int3(int(sx1), int(sy1), 0));

        dstTex[dst] = min(min(d00, d10), min(d01, d11));
    }
}
