// SM 6.6 bindless pixel shader for reusable additive/alpha HDR VFX primitives.
// Evaluates SoftDisc, PetalStar, Ring, SolidBeam, ShellFresnel, and Textured modes
// with optional Reverse-Z soft depth fade (sky rawZ == 0 stays unfaded).

static const uint INVALID_BINDLESS = 0xffffffffu;
static const float TWO_PI = 6.28318530718f;

static const uint KIND_CAPSULE_BEAM = 1u;
static const uint KIND_CONE_SHELL   = 2u;
static const uint KIND_CYLINDER_VEIL = 3u;
static const uint KIND_RING_DISC    = 4u;

static const uint BLEND_ADDITIVE = 0u;
static const uint BLEND_ALPHA = 1u;

static const uint SHAPE_SOFT_DISC     = 0u;
static const uint SHAPE_PETAL_STAR    = 1u;
static const uint SHAPE_RING          = 2u;
static const uint SHAPE_SOLID_BEAM    = 3u;
static const uint SHAPE_SHELL_FRESNEL = 4u;
static const uint SHAPE_TEXTURED      = 5u;

static const uint FLAG_DOUBLE_SIDED_FRESNEL = 1u << 2;
static const uint FLAG_INVERT_FRESNEL       = 1u << 3;
static const uint FLAG_DISABLE_SOFT_FADE    = 1u << 4;
static const uint FLAG_ADDITIVE_CORE_BOOST  = 1u << 5;

struct VfxRootConstants
{
    uint FrameCameraSrv;
    uint InstanceSrv;
    uint DepthSrv;
    uint LinearClampSampler;
    uint BaseInstance;
    uint ShellSegments;
    float InvWidth;
    float InvHeight;
};

ConstantBuffer<VfxRootConstants> gRoot : register(b0);

struct PbrFrameCameraGpu
{
    row_major float4x4 ViewProjJittered;
    row_major float4x4 ViewProjUnjittered;
    row_major float4x4 PrevViewProjUnjittered;
    row_major float4x4 InvViewProjUnjittered;
    float3 CameraPos;
    float Pad0;
    float2 JitterNdc;
    float2 PrevJitterNdc;
};

struct VfxPrimitiveInstanceGpu
{
    float3 Start;
    float RadiusStart;
    float3 End;
    float RadiusEnd;
    float4 Color;
    float4 SecondaryColor;
    float SoftFadeMeters;
    float AgeNorm;
    float Param0;
    float Param1;
    float Phase;
    float UvScale;
    float AlphaScale;
    uint TextureSrv;
    uint Kind;
    uint BlendMode;
    uint ShapeMode;
    uint Flags;
};

struct PsIn
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float4 BeamInfo : TEXCOORD3;
    nointerpolation uint InstIdx : TEXCOORD4;
};

float SafePow(float baseVal, float expVal)
{
    float b = saturate(baseVal);
    float e = isfinite(expVal) ? clamp(expVal, 0.01f, 64.0f) : 1.0f;
    return (b > 1e-6f) ? pow(b, e) : 0.0f;
}

float EvalSoftDisc(VfxPrimitiveInstanceGpu inst, float2 uv, out float4 outColor)
{
    float r;
    if (inst.Kind == KIND_RING_DISC)
    {
        r = saturate(uv.y);
    }
    else if (inst.Kind == KIND_CONE_SHELL || inst.Kind == KIND_CYLINDER_VEIL)
    {
        r = abs(uv.y * 2.0f - 1.0f);
    }
    else
    {
        r = length(uv);
    }

    if (r > 1.0f)
    {
        outColor = float4(0.0f, 0.0f, 0.0f, 0.0f);
        return 0.0f;
    }

    float falloffPower = isfinite(inst.Param0) ? max(inst.Param0, 0.25f) : 1.0f;
    outColor = lerp(inst.Color, inst.SecondaryColor, saturate(r));
    return SafePow(1.0f - r, falloffPower);
}

float4 main(PsIn input) : SV_Target0
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<VfxPrimitiveInstanceGpu> instances = ResourceDescriptorHeap[gRoot.InstanceSrv];

    PbrFrameCameraGpu cam = camBuf[0];
    VfxPrimitiveInstanceGpu inst = instances[input.InstIdx];

    float4 baseColor = inst.Color;
    float mask = 0.0f;

    if (inst.ShapeMode == SHAPE_PETAL_STAR)
    {
        float2 uvc = (inst.Kind >= KIND_CONE_SHELL) ? float2(cos(input.Uv.x * TWO_PI) * input.Uv.y, sin(input.Uv.x * TWO_PI) * input.Uv.y) : input.Uv;
        float r = length(uvc);
        if (r > 1.0f)
        {
            discard;
        }
        float petals = max(1.0f, round(inst.Param0));
        float angle = (r > 1e-5f) ? atan2(uvc.y, uvc.x) : 0.0f;
        if (inst.Kind >= KIND_CONE_SHELL)
        {
            angle += inst.Phase;
        }
        float petalWave = SafePow(abs(cos(angle * petals * 0.5f)), 2.2f);
        float radialEnv = SafePow(1.0f - r, 1.35f);
        float coreRadius = clamp(inst.Param1 > 0.0f ? inst.Param1 : 0.35f, 0.05f, 0.95f);
        float core = 1.0f - smoothstep(0.0f, coreRadius, r);
        mask = saturate(max(core, petalWave * radialEnv));
        baseColor = lerp(inst.SecondaryColor, inst.Color, saturate(core + 0.5f * radialEnv));
    }
    else if (inst.ShapeMode == SHAPE_RING)
    {
        if (inst.Kind == KIND_RING_DISC)
        {
            float t = saturate(input.Uv.y);
            float sharpness = isfinite(inst.Param0) ? max(inst.Param0, 0.25f) : 1.0f;
            float feather = isfinite(inst.Param1) ? clamp(inst.Param1, 0.01f, 0.49f) : 0.1f;
            float edge = smoothstep(0.0f, feather, t) * (1.0f - smoothstep(1.0f - feather, 1.0f, t));
            mask = SafePow(edge, sharpness);
            baseColor = lerp(inst.Color, inst.SecondaryColor, t);
        }
        else
        {
            float r = length(input.Uv);
            if (r > 1.0f)
            {
                discard;
            }
            float ringRadius = (inst.Param0 > 0.05f && inst.Param0 < 0.95f) ? inst.Param0 : 0.65f;
            float halfWidth = clamp(inst.Param1 > 0.0f ? inst.Param1 : 0.22f, 0.02f, 0.5f);
            float ringDist = abs(r - ringRadius) / halfWidth;
            mask = 1.0f - smoothstep(0.0f, 1.0f, ringDist);
            baseColor = lerp(inst.Color, inst.SecondaryColor, saturate(r));
        }
    }
    else if (inst.ShapeMode == SHAPE_SOLID_BEAM)
    {
        if (inst.Kind == KIND_CAPSULE_BEAM)
        {
            float s = input.BeamInfo.x;
            float d = input.BeamInfo.y;
            float beamLen = max(input.BeamInfo.z, 1e-4f);
            float along = saturate(s / beamLen);
            float rStart = max(inst.RadiusStart, 0.0f);
            float rEnd = max(inst.RadiusEnd, 0.0f);
            float capR = max(lerp(rStart, rEnd, along), 1e-4f);
            float2 sdfPt = float2(s - along * beamLen, d);
            float normDist = length(sdfPt) / capR;
            if (normDist > 1.0f)
            {
                discard;
            }
            float corePow = isfinite(inst.Param0) ? max(inst.Param0, 0.25f) : 1.0f;
            float core = SafePow(1.0f - normDist, corePow);
            float scroll = 1.0f;
            if (abs(inst.Param1) > 1e-4f)
            {
                float scale = max(inst.UvScale, 0.01f);
                scroll = 0.72f + 0.28f * sin((along * scale * TWO_PI) - inst.Phase * inst.Param1);
            }
            mask = saturate(core * scroll);
            baseColor = lerp(inst.Color, inst.SecondaryColor, along);
        }
        else
        {
            mask = EvalSoftDisc(inst, input.Uv, baseColor);
        }
    }
    else if (inst.ShapeMode == SHAPE_SHELL_FRESNEL)
    {
        float3 toCam = cam.CameraPos - input.WorldPos;
        float toCamLen = length(toCam);
        float3 V = toCamLen > 1e-5f ? (toCam / toCamLen) : float3(0.0f, 0.0f, 1.0f);
        float nLen = length(input.WorldNormal);
        float3 N = nLen > 1e-5f ? (input.WorldNormal / nLen) : float3(0.0f, 1.0f, 0.0f);
        float ndotv = (inst.Flags & FLAG_DOUBLE_SIDED_FRESNEL) != 0u ? abs(dot(N, V)) : saturate(dot(N, V));
        float fPower = isfinite(inst.Param0) ? max(inst.Param0, 0.25f) : 1.0f;
        float fresnel = (inst.Flags & FLAG_INVERT_FRESNEL) != 0u
            ? SafePow(ndotv, fPower)
            : SafePow(1.0f - ndotv, fPower);

        float axial = saturate(input.Uv.y);
        float axialFade = (inst.Kind == KIND_CONE_SHELL || inst.Kind == KIND_CYLINDER_VEIL)
            ? (smoothstep(0.0f, 0.15f, axial) * (1.0f - smoothstep(0.85f, 1.0f, axial)))
            : 1.0f;

        float band = 1.0f;
        if (abs(inst.Param1) > 1e-4f)
        {
            float scale = max(inst.UvScale, 0.01f);
            band = 0.70f + 0.30f * sin((axial * scale * TWO_PI) - inst.Phase * inst.Param1);
        }
        mask = saturate(fresnel * axialFade * band);
        baseColor = lerp(inst.Color, inst.SecondaryColor, axial);
    }
    else if (inst.ShapeMode == SHAPE_TEXTURED)
    {
        if (inst.TextureSrv != INVALID_BINDLESS)
        {
            float2 texUv = (inst.Kind < KIND_CONE_SHELL) ? (input.Uv * 0.5f + 0.5f) : input.Uv;
            texUv *= max(inst.UvScale, 1e-3f);
            Texture2D<float4> tex = ResourceDescriptorHeap[NonUniformResourceIndex(inst.TextureSrv)];
            SamplerState smp = SamplerDescriptorHeap[gRoot.LinearClampSampler];
            float4 sampled = tex.Sample(smp, texUv);
            baseColor = float4(inst.Color.rgb * sampled.rgb, inst.Color.a);
            mask = saturate(sampled.a);
        }
        else
        {
            mask = EvalSoftDisc(inst, input.Uv, baseColor);
        }
    }
    else
    {
        mask = EvalSoftDisc(inst, input.Uv, baseColor);
    }

    float softFade = 1.0f;
    if (gRoot.DepthSrv != INVALID_BINDLESS &&
        (inst.Flags & FLAG_DISABLE_SOFT_FADE) == 0u &&
        inst.SoftFadeMeters > 0.001f)
    {
        Texture2D<float> depthTex = ResourceDescriptorHeap[gRoot.DepthSrv];
        float rawZ = depthTex.Load(int3(int2(input.Position.xy), 0));
        if (rawZ > 0.0f)
        {
            float2 screenUv = input.Position.xy * float2(gRoot.InvWidth, gRoot.InvHeight);
            float2 ndc = float2(screenUv.x * 2.0f - 1.0f, 1.0f - screenUv.y * 2.0f) - cam.JitterNdc;
            float4 sceneH = mul(float4(ndc, rawZ, 1.0f), cam.InvViewProjUnjittered);
            float sceneW = abs(sceneH.w) > 1e-6f ? sceneH.w : 1e-6f;
            float3 sceneWorld = sceneH.xyz / sceneW;
            float sceneDist = length(sceneWorld - cam.CameraPos);
            float fragDist = length(input.WorldPos - cam.CameraPos);
            softFade = saturate((sceneDist - fragDist) / inst.SoftFadeMeters);
        }
    }

    if (any(isnan(baseColor)) || any(isinf(baseColor)))
    {
        discard;
    }

    float3 rgb = max(baseColor.rgb, 0.0f);
    if ((inst.Flags & FLAG_ADDITIVE_CORE_BOOST) != 0u)
    {
        float hot = smoothstep(0.45f, 1.0f, mask);
        float luma = max(dot(rgb, float3(0.2126f, 0.7152f, 0.0722f)), 1.0f);
        rgb = lerp(rgb, float3(luma, luma, luma) * 1.35f, hot * 0.65f);
    }

    float rawAlpha = saturate(baseColor.a) * mask * max(inst.AlphaScale, 0.0f) * softFade;
    if (isnan(rawAlpha) || isinf(rawAlpha))
    {
        discard;
    }
    float alpha = (inst.BlendMode == BLEND_ALPHA)
        ? saturate(rawAlpha)
        : clamp(rawAlpha, 0.0f, 65504.0f);

    if (any(isnan(rgb)) || any(isinf(rgb)) || isnan(alpha) || isinf(alpha) || alpha < 0.002f)
    {
        discard;
    }

    return float4(rgb, alpha);
}
