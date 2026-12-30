// SM 6.6 Bindless Separable Depth-Aware Bilateral Blur for GTAO
// Runs H (Dir = (1,0)) then V (Dir = (0,1)) on AsyncComputeQueue.

struct GtaoBlurConstants
{
    uint InputSrv;
    uint DepthSrv;
    uint OutputUav;
    uint Width;
    uint Height;
    int DirX;
    int DirY;
    float DepthSigma;
};

ConstantBuffer<GtaoBlurConstants> gRoot : register(b0);

static const int BLUR_RADIUS = 3;
static const float GAUSS[4] = { 0.2665f, 0.2130f, 0.1095f, 0.0442f };

[numthreads(8, 8, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 px = dispatchThreadId.xy;
    if (px.x >= gRoot.Width || px.y >= gRoot.Height)
    {
        return;
    }

    Texture2D<float> aoTex = ResourceDescriptorHeap[gRoot.InputSrv];
    Texture2D<float> depthTex = ResourceDescriptorHeap[gRoot.DepthSrv];
    RWTexture2D<float> outAo = ResourceDescriptorHeap[gRoot.OutputUav];

    float centerDepth = depthTex.Load(int3(px, 0));
    float centerAo = aoTex.Load(int3(px, 0));
    if (centerDepth <= 1e-6f)
    {
        outAo[px] = 1.0f;
        return;
    }

    int2 maxPx = int2(int(gRoot.Width) - 1, int(gRoot.Height) - 1);
    int2 dir = int2(gRoot.DirX, gRoot.DirY);

    float sum = centerAo * GAUSS[0];
    float weightSum = GAUSS[0];
    float invSigma = 1.0f / max(gRoot.DepthSigma, 1e-5f);

    [unroll]
    for (int i = 1; i <= BLUR_RADIUS; i++)
    {
        int2 pPos = clamp(int2(px) + dir * i, int2(0, 0), maxPx);
        int2 pNeg = clamp(int2(px) - dir * i, int2(0, 0), maxPx);

        float dPos = depthTex.Load(int3(pPos, 0));
        float dNeg = depthTex.Load(int3(pNeg, 0));

        float wPos = GAUSS[i] * exp(-abs(dPos - centerDepth) * invSigma);
        float wNeg = GAUSS[i] * exp(-abs(dNeg - centerDepth) * invSigma);

        sum += aoTex.Load(int3(pPos, 0)) * wPos;
        sum += aoTex.Load(int3(pNeg, 0)) * wNeg;
        weightSum += wPos + wNeg;
    }

    outAo[px] = saturate(sum / max(weightSum, 1e-5f));
}
