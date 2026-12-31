// SM 6.6 bindless pixel shader for stateless environmental particles.
// Verbatim port of Rust to Dust weather_precip_draw.gdshader fragment(),
// including top-down Roof Heightmap Occlusion Gating.

struct AmbientDrawRoot
{
    uint FrameCameraSrv;    // 0
    uint ParamsSrv;         // 1
    uint ParticleSrv;       // 2
    uint RoofTexSrv;        // 3 (0xFFFFFFFF if disabled)
    uint PointClampSampler; // 4
};

ConstantBuffer<AmbientDrawRoot> gRoot : register(b0);

struct AmbientParticleParams
{
    float3 CameraPos;
    float Spacing;

    float3 WindVelocity;
    float TimeSeconds;

    float3 Tint;
    float Intensity;

    float4 RoofBounds; // xy = minXZ, z = worldExtent, w = invWorldExtent

    float FloorHeight;
    float CeilingHeight;
    float MinSize;
    float MaxSize;

    float Period;
    float Phase;
    float MaxDistance;
    float HeightExponent;

    uint Span;
    uint Layers;
    uint Mode;
    uint MaxParticles;
};

struct PsIn
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float2 UvCentered : TEXCOORD1;
    float3 Color : TEXCOORD2;
    float CamFade : TEXCOORD3;
    float Alpha : TEXCOORD4;
};

float4 main(PsIn input) : SV_Target0
{
    StructuredBuffer<AmbientParticleParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    AmbientParticleParams p = paramsBuf[0];

    if (input.CamFade < 0.02f || p.Intensity < 0.02f)
    {
        discard;
    }

    // Verbatim roof heightmap occlusion gating (weather_precip_draw.gdshader:69-75)
    if (gRoot.RoofTexSrv != 0xFFFFFFFFu)
    {
        float2 roofUv = (input.WorldPos.xz - p.RoofBounds.xy) * p.RoofBounds.w;
        if (all(roofUv >= 0.0f) && all(roofUv <= 1.0f))
        {
            Texture2D<float> roofTex = ResourceDescriptorHeap[gRoot.RoofTexSrv];
            SamplerState pointClamp = SamplerDescriptorHeap[gRoot.PointClampSampler];
            float roofY = roofTex.SampleLevel(pointClamp, roofUv, 0.0f).r;
            if (input.WorldPos.y < roofY - 0.15f)
            {
                discard;
            }
        }
    }

    float r2;
    if (p.Mode == 1u)
    {
        r2 = input.UvCentered.x * input.UvCentered.x * 1.6f + input.UvCentered.y * input.UvCentered.y * 0.85f;
    }
    else
    {
        r2 = dot(input.UvCentered, input.UvCentered);
    }

    if (r2 >= 1.0f)
    {
        discard;
    }

    float shapeAlpha = (1.0f - r2);
    shapeAlpha *= shapeAlpha;
    float baseAlpha = (p.Mode == 1u) ? 0.52f : (p.Mode == 2u ? 0.72f : 0.85f);
    float alpha = clamp(shapeAlpha * baseAlpha * input.CamFade * input.Alpha * clamp(p.Intensity * 1.25f, 0.25f, 1.0f), 0.0f, 0.85f);
    if (alpha < 0.015f)
    {
        discard;
    }

    return float4(max(input.Color, 0.0f), alpha);
}
