// SM 6.6 Bindless verbatim port of Rust to Dust flag_cloth.gdshader (vertex stage).
// Hoist pinning pow(saturate(uv.x), 1.35) + dual traveling sine waves evaluated at BOTH
// ElapsedTime and PrevElapsedTime for exact cloth-wave motion vectors in SV_Target1.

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
    float4 MaterialParams;
    float4 ImpostorParams;
    float4 FlowOriginAndActive;  // xyz = rtd_flow_origin, w = hasFlowField
    float4 FlowInvExtent;        // xyz = rtd_flow_inv_extent, w = unused
    uint FlowFieldSrv;
    uint Mode;                   // 0 = Valais 13-star, 1 = Sion 2-star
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
    float4 Color;
};

struct FoliageInstanceGpu
{
    row_major float4x4 Model;
    row_major float4x4 PrevModel;
    float4 InstanceCustom; // x = unused, y = inst_phase, z = flag_kind override (<0 uses params.Mode), w = scale
    float4 TintAndOffset;
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    float WaveSlope : TEXCOORD3;
    float4 CurrClip : TEXCOORD4;
    float4 PrevClip : TEXCOORD5;
    float ViewDepth : TEXCOORD6;
    nointerpolation uint FlagKind : TEXCOORD7;
};

float3 EvalFlagLocalPos(
    float3 baseLocalPos,
    float3 baseWorldPos,
    float2 uv,
    float instPhase,
    float timeSec,
    row_major float4x4 model,
    FoliageParamsGpu p,
    SamplerState clampSamp,
    out float waveSlope)
{
    float weight = pow(saturate(uv.x), 1.35f);
    float phase = instPhase * 6.2831853f + dot(baseWorldPos.xz, float2(0.11f, 0.17f));

    float inFlow = 0.0f;
    float4 flowSample = float4(0.0f, 0.0f, 0.0f, 0.0f);
    if (p.FlowOriginAndActive.w > 0.5f && p.FlowFieldSrv != INVALID_BINDLESS)
    {
        float3 flowUv = (baseWorldPos - p.FlowOriginAndActive.xyz) * p.FlowInvExtent.xyz;
        float3 edgeFade = smoothstep(float3(0.0f, 0.0f, 0.0f), float3(0.10f, 0.10f, 0.10f), flowUv) *
            (1.0f - smoothstep(float3(0.90f, 0.90f, 0.90f), float3(1.0f, 1.0f, 1.0f), flowUv));
        inFlow = edgeFade.x * edgeFade.y * edgeFade.z;
        if (inFlow > 0.001f)
        {
            Texture3D<float4> flowTex = ResourceDescriptorHeap[p.FlowFieldSrv];
            flowSample = flowTex.SampleLevel(clampSamp, clamp(flowUv, 0.0f, 1.0f), 0.0f);
        }
    }

    float3 flowVel = flowSample.rgb;
    float shockP = flowSample.a;
    float gustAmp = 1.0f + clamp(length(flowVel) * 0.15f + shockP * 1.4f, 0.0f, 2.5f);

    float wave1 = sin(timeSec * 4.4f - uv.x * 7.2f + phase) * 0.20f;
    float wave2 = sin(timeSec * 8.6f - uv.x * 13.5f + uv.y * 3.6f + phase * 1.3f) * 0.075f;
    float lateral = (wave1 + wave2) * weight * gustAmp;
    waveSlope = cos(timeSec * 4.4f - uv.x * 7.2f + phase) * weight;

    float3 displaced = baseLocalPos;
    displaced.z += lateral;
    displaced.y -= weight * 0.08f * (1.0f - min(1.0f, gustAmp * 0.5f));

    if (inFlow > 0.001f && length(flowVel) > 0.05f)
    {
        float3 fv = flowVel * 0.035f;
        float3 r0 = model[0].xyz;
        float3 r1 = model[1].xyz;
        float3 r2 = model[2].xyz;
        float3 localFlow = float3(
            dot(fv, r0) / max(1e-4f, dot(r0, r0)),
            dot(fv, r1) / max(1e-4f, dot(r1, r1)),
            dot(fv, r2) / max(1e-4f, dot(r2, r2)));
        displaced += localFlow * weight;
    }

    return displaced;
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

    float instPhase = inst.InstanceCustom.y;
    float3 baseWorldCurr = mul(float4(v.Position, 1.0f), inst.Model).xyz;
    float3 baseWorldPrev = mul(float4(v.Position, 1.0f), inst.PrevModel).xyz;

    float waveSlopeCurr = 0.0f;
    float waveSlopePrev = 0.0f;
    float3 localCurr = EvalFlagLocalPos(v.Position, baseWorldCurr, v.Uv, instPhase, p.TimeAndGust.x, inst.Model, p, clampSamp, waveSlopeCurr);
    float3 localPrev = EvalFlagLocalPos(v.Position, baseWorldPrev, v.Uv, instPhase, p.TimeAndGust.y, inst.PrevModel, p, clampSamp, waveSlopePrev);

    float3 currWorldPos = mul(float4(localCurr, 1.0f), inst.Model).xyz;
    float3 prevWorldPos = mul(float4(localPrev, 1.0f), inst.PrevModel).xyz;

    // Perturb local normal subtly along wave slope for richer fold shading
    float3 localN = normalize(v.Normal + float3(waveSlopeCurr * 0.35f, 0.0f, 0.0f));
    float3 worldN = normalize(mul(float4(localN, 0.0f), inst.Model).xyz);

    float4 clipPos = mul(float4(currWorldPos, 1.0f), cam.ViewProjJittered);
    float4 currClip = mul(float4(currWorldPos, 1.0f), cam.ViewProjUnjittered);
    float4 prevClip = mul(float4(prevWorldPos, 1.0f), cam.PrevViewProjUnjittered);

    uint flagKind = (inst.InstanceCustom.z >= 0.0f) ? (uint)(inst.InstanceCustom.z + 0.5f) : p.Mode;

    VsOut o;
    o.Position = clipPos;
    o.WorldPos = currWorldPos;
    o.WorldNormal = worldN;
    o.Uv = v.Uv;
    o.WaveSlope = waveSlopeCurr;
    o.CurrClip = currClip;
    o.PrevClip = prevClip;
    o.ViewDepth = max(0.0f, currClip.w);
    o.FlagKind = flagKind;
    return o;
}
