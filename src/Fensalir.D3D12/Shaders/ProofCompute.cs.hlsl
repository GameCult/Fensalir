// SM 6.6 Bindless Async Compute Proof Shader
// Writes a crisp multi-color procedural test pattern (checker + gradient + border)
// using ResourceDescriptorHeap indexing and 32-bit root constants ONLY.

struct ProofComputeConstants
{
    uint OutUav;
    uint Width;
    uint Height;
    float TimeSeconds;
};

ConstantBuffer<ProofComputeConstants> gConstants : register(b0);

[numthreads(8, 8, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    if (dispatchThreadId.x >= gConstants.Width || dispatchThreadId.y >= gConstants.Height)
    {
        return;
    }

    float2 uv = (float2(dispatchThreadId.xy) + 0.5f) / float2(gConstants.Width, gConstants.Height);

    // Distinct quadrant hues so automated tests and human eyes immediately verify orientation.
    float3 q00 = float3(0.95f, 0.25f, 0.20f); // top-left: coral red
    float3 q10 = float3(0.15f, 0.85f, 0.45f); // top-right: emerald green
    float3 q01 = float3(0.20f, 0.50f, 0.98f); // bottom-left: cobalt blue
    float3 q11 = float3(0.98f, 0.78f, 0.15f); // bottom-right: amber gold

    bool right = uv.x >= 0.5f;
    bool bottom = uv.y >= 0.5f;
    float3 baseColor = bottom
        ? (right ? q11 : q01)
        : (right ? q10 : q00);

    // Subtle checker modulation inside each quadrant.
    uint2 cell = dispatchThreadId.xy / 16u;
    float checker = ((cell.x + cell.y) & 1u) == 0u ? 1.0f : 0.72f;

    // Diagonal smooth gradient ribbon.
    float ribbon = 0.5f + 0.5f * sin((uv.x * 6.0f + uv.y * 6.0f + gConstants.TimeSeconds) * 3.14159265f);
    float3 color = baseColor * checker * (0.85f + 0.15f * ribbon);

    // Crisp white outer border + thin center crosshair.
    bool isBorder = dispatchThreadId.x < 4u || dispatchThreadId.y < 4u ||
                    dispatchThreadId.x >= gConstants.Width - 4u ||
                    dispatchThreadId.y >= gConstants.Height - 4u;
    bool isCross = abs((int)dispatchThreadId.x - (int)(gConstants.Width / 2u)) < 2 ||
                   abs((int)dispatchThreadId.y - (int)(gConstants.Height / 2u)) < 2;

    if (isBorder)
    {
        color = float3(0.96f, 0.96f, 0.98f);
    }
    else if (isCross)
    {
        color = float3(0.08f, 0.09f, 0.12f);
    }

    RWTexture2D<float4> outTex = ResourceDescriptorHeap[gConstants.OutUav];
    outTex[dispatchThreadId.xy] = float4(color, 1.0f);
}
