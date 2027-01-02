// SM 6.6 Bindless verbatim port of Rust to Dust tree_bark.gdshader (vertex stage).
// Supports wind sway (macro_gust + branch_osc + optional rtd_flow_field) evaluated at
// both ElapsedTime and PrevElapsedTime for exact motion vectors in SV_Target1.

static const uint INVALID_BINDLESS = 0xffffffffu;

struct FoliageRoot
{
    uint FrameCameraSrv;     // 0
    uint FrameLightingSrv;   // 1
    uint ParamsSrv;          // 2
    uint InstanceSrv;        // 3
    uint VertexSrv;          // 4
    uint IndexSrv;           // 5
    uint AlbedoTexSrv;       // 6
    uint NormalTexSrv;       // 7
    uint LinearClampSampler; // 8
    uint LinearWrapSampler;  // 9
    uint BaseInstance;       // 10
    uint DrawIndex;          // 11
    uint ParamsIndex;        // 12
};

ConstantBuffer<FoliageRoot> gRoot : register(b0);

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

struct FoliageParamsGpu
{
    float4 WindDirSpeed;         // xyz = ambient_wind_dir, w = ambient_wind_speed
    float4 TimeAndGust;          // x = elapsedTime, y = prevElapsedTime, z = gust_scale, w = alpha_scissor_threshold
    float4 AlbedoColor;          // rgba = albedo tint
    float4 BacklightAndStrength; // rgb = backlight color, w = backlight_strength
    float4 MaterialParams;       // x = normal_strength / albedo_gain, y = ao_light_affect, z = roughness, w = specular
    float4 ImpostorParams;       // x = framesX, y = framesY, z = scale, w = unused
    float4 FlowOriginAndActive;  // xyz = rtd_flow_origin, w = hasFlowField
    float4 FlowInvExtent;        // xyz = rtd_flow_inv_extent, w = unused
    uint FlowFieldSrv;
    uint Mode;                   // species_bark_mode or flag_kind
    uint Pad0;
    uint Pad1;
};

struct FoliageVertexGpu
{
    float3 Position;
    float Pad0;
    float3 Normal;
    float Pad1;
    float4 Tangent;
    float2 Uv;
    float2 Pad2;
    float4 Color; // r = AO, g = flex, b = limb_phase, a = norm_h
};

struct FoliageInstanceGpu
{
    row_major float4x4 Model;
    row_major float4x4 PrevModel;
    float4 InstanceCustom; // x = charred, y = inst_phase, z = species_bark_mode_override (<0 uses params.Mode), w = scale
    float4 TintAndOffset;
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float4 WorldTangent : TEXCOORD2;
    float2 Uv : TEXCOORD3;
    float4 VertexColor : TEXCOORD4;
    float4 CurrClip : TEXCOORD5;
    float4 PrevClip : TEXCOORD6;
    float ViewDepth : TEXCOORD7;
    nointerpolation float Charred : TEXCOORD8;
    nointerpolation float InstPhase : TEXCOORD9;
    nointerpolation uint BarkMode : TEXCOORD10;
};

float3 EvalBarkWorldDisplacement(
    float3 worldPos,
    float flex,
    float limbPhase,
    float normH,
    float instPhase,
    float timeSec,
    FoliageParamsGpu p,
    SamplerState clampSamp)
{
    if (flex <= 0.001f)
    {
        return float3(0.0f, 0.0f, 0.0f);
    }

    float inFlow = 0.0f;
    float4 flowSample = float4(0.0f, 0.0f, 0.0f, 0.0f);
    if (p.FlowOriginAndActive.w > 0.5f && p.FlowFieldSrv != INVALID_BINDLESS)
    {
        float3 flowUv = (worldPos - p.FlowOriginAndActive.xyz) * p.FlowInvExtent.xyz;
        float3 edgeFade = smoothstep(float3(0.0f, 0.0f, 0.0f), float3(0.10f, 0.10f, 0.10f), flowUv) *
            (1.0f - smoothstep(float3(0.90f, 0.90f, 0.90f), float3(1.0f, 1.0f, 1.0f), flowUv));
        inFlow = edgeFade.x * edgeFade.y * edgeFade.z;
        if (inFlow > 0.001f)
        {
            Texture3D<float4> flowTex = ResourceDescriptorHeap[p.FlowFieldSrv];
            flowSample = flowTex.SampleLevel(clampSamp, clamp(flowUv, 0.0f, 1.0f), 0.0f);
        }
    }

    float gustScale = p.TimeAndGust.z;
    float phase = (limbPhase + instPhase) * 6.2831853f + dot(worldPos.xz, float2(0.17f, 0.23f));
    float t = timeSec * p.WindDirSpeed.w;
    float macroGust = 0.65f + 0.35f * sin(t * 0.7f + dot(worldPos.xz, float2(gustScale, gustScale * 0.6f)));
    float branchOsc = sin(t * 1.45f + phase) * 0.65f + sin(t * 3.1f + phase * 1.7f) * 0.35f;

    float3 windDirRaw = p.WindDirSpeed.xyz;
    float windLen = length(windDirRaw);
    float3 windDir = windLen > 1e-5f ? (windDirRaw / windLen) : float3(0.85f, 0.04f, -0.52f);
    float3 ambientDisp = windDir * (macroGust * 0.20f + branchOsc * 0.24f);
    float3 flowVel = flowSample.rgb;
    float shockP = flowSample.a;
    float3 flowDisp = flowVel * (0.04f + shockP * 0.12f);

    return lerp(ambientDisp, ambientDisp * 0.5f + flowDisp, inFlow) * flex * (0.25f + 0.75f * normH);
}

VsOut main(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    StructuredBuffer<PbrFrameCameraGpu> camBuf = ResourceDescriptorHeap[gRoot.FrameCameraSrv];
    StructuredBuffer<FoliageParamsGpu> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    StructuredBuffer<FoliageInstanceGpu> instBuf = ResourceDescriptorHeap[gRoot.InstanceSrv];
    StructuredBuffer<FoliageVertexGpu> vertBuf = ResourceDescriptorHeap[gRoot.VertexSrv];
    StructuredBuffer<uint> idxBuf = ResourceDescriptorHeap[gRoot.IndexSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];

    PbrFrameCameraGpu cam = camBuf[0];
    FoliageParamsGpu p = paramsBuf[gRoot.ParamsIndex];
    FoliageInstanceGpu inst = instBuf[gRoot.BaseInstance + instanceId];
    uint vIdx = idxBuf[vertexId];
    FoliageVertexGpu v = vertBuf[vIdx];

    float flex = v.Color.g;
    float limbPhase = v.Color.b;
    float normH = v.Color.a;
    float instPhase = inst.InstanceCustom.y;

    float3 baseWorldCurr = mul(float4(v.Position, 1.0f), inst.Model).xyz;
    float3 baseWorldPrev = mul(float4(v.Position, 1.0f), inst.PrevModel).xyz;

    float3 dispCurr = EvalBarkWorldDisplacement(baseWorldCurr, flex, limbPhase, normH, instPhase, p.TimeAndGust.x, p, clampSamp);
    float3 dispPrev = EvalBarkWorldDisplacement(baseWorldPrev, flex, limbPhase, normH, instPhase, p.TimeAndGust.y, p, clampSamp);

    float3 currWorldPos = baseWorldCurr + dispCurr;
    float3 prevWorldPos = baseWorldPrev + dispPrev;

    float3 worldN = normalize(mul(float4(v.Normal, 0.0f), inst.Model).xyz);
    float3 rawT = mul(float4(v.Tangent.xyz, 0.0f), inst.Model).xyz;
    float tLen = length(rawT);
    float3 worldT = (tLen > 1e-5f) ? (rawT / tLen) : float3(1.0f, 0.0f, 0.0f);

    float4 clipPos = mul(float4(currWorldPos, 1.0f), cam.ViewProjJittered);
    float4 currClip = mul(float4(currWorldPos, 1.0f), cam.ViewProjUnjittered);
    float4 prevClip = mul(float4(prevWorldPos, 1.0f), cam.PrevViewProjUnjittered);

    uint barkMode = (inst.InstanceCustom.z >= 0.0f) ? (uint)(inst.InstanceCustom.z + 0.5f) : p.Mode;

    VsOut o;
    o.Position = clipPos;
    o.WorldPos = currWorldPos;
    o.WorldNormal = worldN;
    o.WorldTangent = float4(worldT, v.Tangent.w == 0.0f ? 1.0f : v.Tangent.w);
    o.Uv = v.Uv;
    o.VertexColor = v.Color;
    o.CurrClip = currClip;
    o.PrevClip = prevClip;
    o.ViewDepth = max(0.0f, currClip.w);
    o.Charred = inst.InstanceCustom.x;
    o.InstPhase = instPhase;
    o.BarkMode = barkMode;
    return o;
}
