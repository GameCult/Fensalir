// SM 6.6 Bindless verbatim port of Rust to Dust tree_leaves.gdshader (vertex stage).
// Wind sway + high-frequency leaf flutter evaluated at BOTH ElapsedTime and PrevElapsedTime
// for exact motion vectors in SV_Target1.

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
    float4 AlbedoColor;
    float4 BacklightAndStrength;
    float4 MaterialParams;       // x = leaf_albedo_gain, y = ao_light_affect, z = roughness, w = specular
    float4 ImpostorParams;
    float4 FlowOriginAndActive;
    float4 FlowInvExtent;
    uint FlowFieldSrv;
    uint Mode;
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
    float4 Color; // r = outer_crown, g = flex, b = limb_phase, a = norm_h
};

struct FoliageInstanceGpu
{
    row_major float4x4 Model;
    row_major float4x4 PrevModel;
    float4 InstanceCustom; // x = charred, y = inst_phase, z = mode, w = scale
    float4 TintAndOffset;
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float4 VertexColor : TEXCOORD3;
    float4 CurrClip : TEXCOORD4;
    float4 PrevClip : TEXCOORD5;
    float ViewDepth : TEXCOORD6;
    nointerpolation float InstPhase : TEXCOORD7;
    nointerpolation float3 InstTint : TEXCOORD8;
};

float3 EvalLeafWorldDisplacement(
    float3 worldPos,
    float2 uv,
    float flex,
    float limbPhase,
    float normH,
    float instPhase,
    float timeSec,
    FoliageParamsGpu p,
    SamplerState clampSamp)
{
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
    float flutter = sin(t * 6.8f + phase * 3.3f + (1.0f - uv.y) * 2.4f) * (1.0f - uv.y) * 0.14f;

    float3 windDirRaw = p.WindDirSpeed.xyz;
    float windLen = length(windDirRaw);
    float3 windDir = windLen > 1e-5f ? (windDirRaw / windLen) : float3(0.85f, 0.04f, -0.52f);
    float3 ambientDisp = windDir * (macroGust * 0.22f + branchOsc * 0.28f) + float3(-windDir.z, 0.15f, windDir.x) * flutter;

    float3 flowVel = flowSample.rgb;
    float shockP = flowSample.a;
    float flowSpeed = length(flowVel);
    float3 flowDisp = flowVel * (0.045f + shockP * 0.14f) +
        ((flowSpeed > 0.05f) ? ((flowVel / flowSpeed) * (shockP * 0.45f * sin(timeSec * 14.0f + phase))) : float3(0.0f, 0.0f, 0.0f));

    return lerp(ambientDisp, ambientDisp * 0.5f + flowDisp, inFlow) * flex * (0.35f + 0.65f * normH);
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

    float3 dispCurr = EvalLeafWorldDisplacement(baseWorldCurr, v.Uv, flex, limbPhase, normH, instPhase, p.TimeAndGust.x, p, clampSamp);
    float3 dispPrev = EvalLeafWorldDisplacement(baseWorldPrev, v.Uv, flex, limbPhase, normH, instPhase, p.TimeAndGust.y, p, clampSamp);

    float3 currWorldPos = baseWorldCurr + dispCurr;
    float3 prevWorldPos = baseWorldPrev + dispPrev;

    float3 worldN = normalize(mul(float4(v.Normal, 0.0f), inst.Model).xyz);

    float4 clipPos = mul(float4(currWorldPos, 1.0f), cam.ViewProjJittered);
    float4 currClip = mul(float4(currWorldPos, 1.0f), cam.ViewProjUnjittered);
    float4 prevClip = mul(float4(prevWorldPos, 1.0f), cam.PrevViewProjUnjittered);

    float3 instTint = (dot(inst.TintAndOffset.rgb, inst.TintAndOffset.rgb) > 1e-5f) ? inst.TintAndOffset.rgb : float3(1.0f, 1.0f, 1.0f);

    VsOut o;
    o.Position = clipPos;
    o.WorldPos = currWorldPos;
    o.WorldNormal = worldN;
    o.Uv = v.Uv;
    o.VertexColor = v.Color;
    o.CurrClip = currClip;
    o.PrevClip = prevClip;
    o.ViewDepth = max(0.0f, currClip.w);
    o.InstPhase = instPhase;
    o.InstTint = instTint;
    return o;
}
