// SM 6.6 Bindless Lightweight FidelityFX-style RCAS Sharpening Compute Shader
// Runs on the TAA-resolved HDR buffer before PostPass bloom & ACES 2.0 tonemapping.

struct RcasRootConstants
{
    uint InputSrv;
    uint OutputUav;
    uint Width;
    uint Height;
    float Sharpness; // [0..1], default 0.30
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

ConstantBuffer<RcasRootConstants> gRoot : register(b0);

float3 SanitizeHdr(float3 c)
{
    if (any(isnan(c)) || any(isinf(c)))
    {
        return float3(0.0f, 0.0f, 0.0f);
    }
    return max(c, 0.0f);
}

[numthreads(8, 8, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 px = dispatchThreadId.xy;
    if (px.x >= gRoot.Width || px.y >= gRoot.Height)
    {
        return;
    }

    Texture2D<float4> inTex = ResourceDescriptorHeap[gRoot.InputSrv];
    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gRoot.OutputUav];

    int2 maxPx = int2(gRoot.Width - 1u, gRoot.Height - 1u);
    int2 c = int2(px);

    float3 e = SanitizeHdr(inTex.Load(int3(c, 0)).rgb);
    if (gRoot.Sharpness <= 1e-4f)
    {
        outTex[px] = float4(e, 1.0f);
        return;
    }

    float3 b = SanitizeHdr(inTex.Load(int3(clamp(c + int2( 0, -1), int2(0, 0), maxPx), 0)).rgb);
    float3 d = SanitizeHdr(inTex.Load(int3(clamp(c + int2(-1,  0), int2(0, 0), maxPx), 0)).rgb);
    float3 f = SanitizeHdr(inTex.Load(int3(clamp(c + int2( 1,  0), int2(0, 0), maxPx), 0)).rgb);
    float3 h = SanitizeHdr(inTex.Load(int3(clamp(c + int2( 0,  1), int2(0, 0), maxPx), 0)).rgb);

    // Luma approximation matching FidelityFX RCAS.
    const float3 lumaW = float3(0.5f, 1.0f, 0.5f);
    float bL = dot(b, lumaW);
    float dL = dot(d, lumaW);
    float eL = dot(e, lumaW);
    float fL = dot(f, lumaW);
    float hL = dot(h, lumaW);

    float mn4L = min(min(bL, dL), min(fL, hL));
    float mx4L = max(max(bL, dL), max(fL, hL));

    // Adaptive lobe weight limited to prevent ringing/overshoot (scale upper bound for HDR > 1.0).
    float peak = max(1.0f, max(mx4L, eL) * 1.15f);
    float hitMin = min(mn4L, eL) / max(4.0f * mx4L, 1e-5f);
    float hitMax = (peak - max(mx4L, eL)) / min(4.0f * mn4L - 4.0f * peak, -1e-5f);
    float lobeL = max(-hitMin, min(hitMax, 0.0f));
    float rcasLimit = lerp(0.0f, -0.1875f, saturate(gRoot.Sharpness));
    float lobe = max(rcasLimit, min(lobeL, 0.0f));

    // Gentle high-contrast dampening to keep HDR highlights clean.
    float norm = 1.0f / max(1.0f + 4.0f * lobe, 1e-4f);
    float3 sharpened = (e + lobe * (b + d + f + h)) * norm;

    // Clamp to local cross min/max (with mild headroom) to avoid dark/bright halos on HDR edges.
    float3 minRgb = min(e, min(min(b, d), min(f, h)));
    float3 maxRgb = max(e, max(max(b, d), max(f, h)));
    sharpened = clamp(sharpened, minRgb * 0.85f, maxRgb * 1.15f);

    outTex[px] = float4(SanitizeHdr(sharpened), 1.0f);
}
