// SM 6.6 bindless pixel shader for stateful GPU sparks & microdebris.
// Verbatim port of Rust to Dust gpu_sparks_draw.gdshader fragment().

struct PsIn
{
    float4 Position : SV_Position;
    float3 Color : TEXCOORD0;
    float2 UvCentered : TEXCOORD1;
    float2 Kite : TEXCOORD2;
    float AgeNorm : TEXCOORD3;
    float TypeF : TEXCOORD4;
    float CamFade : TEXCOORD5;
    float PxCov : TEXCOORD6;
};

float4 main(PsIn input) : SV_Target0
{
    if (input.CamFade < 0.02f)
    {
        discard;
    }

    float fade = (1.0f - input.AgeNorm * input.AgeNorm) * input.CamFade;
    if (fade < 0.02f)
    {
        discard;
    }

    if (input.TypeF > 2.5f)
    {
        // Type 3: 4-point HDR muzzle starburst
        float r = length(input.UvCentered);
        if (r > 1.0f)
        {
            discard;
        }
        float cx = exp(-abs(input.UvCentered.y) * 9.5f) * smoothstep(1.0f, 0.05f, abs(input.UvCentered.x));
        float cy = exp(-abs(input.UvCentered.x) * 9.5f) * smoothstep(1.0f, 0.05f, abs(input.UvCentered.y));
        float core = smoothstep(0.55f, 0.0f, r);
        float mask = max(core, max(cx, cy) * 0.90f);
        float alpha = clamp(mask * fade * 1.15f * input.PxCov, 0.0f, 1.0f);
        if (alpha < 0.01f)
        {
            discard;
        }
        return float4(max(input.Color, 0.0f) * (1.0f + core * 0.95f), alpha);
    }
    else if (input.TypeF > 1.5f)
    {
        // Type 2: Flow-entrained grit / dust mote
        float r = length(input.Kite);
        if (r > 0.92f)
        {
            discard;
        }
        float alpha = clamp(smoothstep(0.92f, 0.14f, r) * fade * 0.85f * input.PxCov, 0.0f, 1.0f);
        if (alpha < 0.01f)
        {
            discard;
        }
        return float4(max(input.Color, 0.0f), alpha);
    }
    else
    {
        // Type 0 & 1: Molten slag spark / ember: white-gold -> amber -> deep copper-orange
        float rKite = length(float2(input.Kite.x, input.Kite.y * 1.15f));
        if (rKite > 1.0f)
        {
            discard;
        }
        float core = pow(clamp(1.0f - rKite, 0.0f, 1.0f), 1.45f);
        float hotCenter = smoothstep(0.50f, 0.0f, rKite);
        float alpha = clamp(core * fade * 1.15f * input.PxCov, 0.0f, 1.0f);
        if (alpha < 0.01f)
        {
            discard;
        }

        float3 whiteGold = float3(6.2f, 4.2f, 1.65f);
        float3 moltenAmber = float3(4.3f, 1.85f, 0.30f);
        float3 copperEmber = float3(1.85f, 0.42f, 0.05f);
        float3 ramp = input.AgeNorm < 0.38f
            ? lerp(whiteGold, moltenAmber, input.AgeNorm / 0.38f)
            : lerp(moltenAmber, copperEmber, clamp((input.AgeNorm - 0.38f) / 0.62f, 0.0f, 1.0f));

        float3 tintRgb = max(input.Color, 0.0f);
        float3 moltenRgb = lerp(ramp, tintRgb, 0.20f);
        float3 albedo = lerp(moltenRgb, whiteGold * 1.15f, hotCenter * (1.0f - 0.55f * input.AgeNorm));
        return float4(albedo, alpha);
    }
}
