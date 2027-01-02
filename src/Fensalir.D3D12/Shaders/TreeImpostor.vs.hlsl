// SM 6.6 Bindless verbatim port of Rust to Dust tree_impostor.gdshader (vertex stage).
// Hemi-octahedral 3-frame barycentric billboard impostor with top-crown wind sway evaluated
// at BOTH ElapsedTime and PrevElapsedTime for exact motion vectors in SV_Target1.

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
    float4 BacklightAndStrength; // rgb = backlight, w = backlight_strength
    float4 MaterialParams;       // x = albedo_gain, y = ao_light_affect, z = roughness, w = specular
    float4 ImpostorParams;       // x = framesX, y = framesY, z = scale, w = unused
    float4 FlowOriginAndActive;  // xyz = rtd_flow_origin, w = hasFlowField
    float4 FlowInvExtent;        // xyz = rtd_flow_inv_extent, w = unused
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
    float4 Color;
};

struct FoliageInstanceGpu
{
    row_major float4x4 Model;
    row_major float4x4 PrevModel;
    float4 InstanceCustom; // x = charred, y = inst_phase, z = unused, w = scale_override (>0 overrides params.ImpostorParams.z)
    float4 TintAndOffset;  // xyz = position_offset, w = unused
};

struct VsOut
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float2 UvA : TEXCOORD1;
    float2 UvB : TEXCOORD2;
    float2 UvC : TEXCOORD3;
    float3 WorldTangent : TEXCOORD4;
    float3 WorldBinormal : TEXCOORD5;
    float4 CurrClip : TEXCOORD6;
    float4 PrevClip : TEXCOORD7;
    float ViewDepth : TEXCOORD8;
    float CrownY : TEXCOORD9;
    nointerpolation float2 FrameA : TEXCOORD10;
    nointerpolation float2 FrameB : TEXCOORD11;
    nointerpolation float2 FrameC : TEXCOORD12;
    nointerpolation float3 NormalA : TEXCOORD13;
    nointerpolation float3 NormalB : TEXCOORD14;
    nointerpolation float3 NormalC : TEXCOORD15;
    nointerpolation float3 Weights : TEXCOORD16;
    nointerpolation float Charred : TEXCOORD17;
    nointerpolation float InstPhase : TEXCOORD18;
};

float2 hemi_octahedron_grid(float3 direction)
{
    direction.y = max(direction.y, 0.001f);
    direction = normalize(direction);
    float3 octahedron = direction / dot(direction, sign(direction));
    return float2(octahedron.x + octahedron.z, octahedron.z - octahedron.x);
}

float3 hemi_octahedron(float2 coord)
{
    float3 direction = float3(coord.x - coord.y, 0.0f, -1.0f + coord.x + coord.y);
    direction.y = 1.0f - abs(direction.x) - abs(direction.z);
    return normalize(direction);
}

float2 frame_uv(float3 frameDirection, float3 pivotToCamera, float3 vertexToCamera, float scale)
{
    float3 up = abs(frameDirection.y) > 0.999f ? float3(0.0f, 0.0f, 1.0f) : float3(0.0f, 1.0f, 0.0f);
    float3 planeX = normalize(cross(frameDirection, up));
    float3 planeY = normalize(cross(planeX, frameDirection));
    float denom = dot(frameDirection, vertexToCamera);
    float t = dot(frameDirection, pivotToCamera) / (abs(denom) > 1e-5f ? denom : 1e-5f);
    float3 offset = vertexToCamera * t - pivotToCamera;
    return float2(dot(planeX, offset), dot(planeY, offset)) / max(1e-4f, 2.0f * scale) + 0.5f;
}

float3 WorldToLocalVector(float3 worldVec, row_major float4x4 model, bool isPoint)
{
    float3 delta = isPoint ? (worldVec - model[3].xyz) : worldVec;
    float3 r0 = model[0].xyz;
    float3 r1 = model[1].xyz;
    float3 r2 = model[2].xyz;
    return float3(
        dot(delta, r0) / max(1e-4f, dot(r0, r0)),
        dot(delta, r1) / max(1e-4f, dot(r1, r1)),
        dot(delta, r2) / max(1e-4f, dot(r2, r2)));
}

float3 EvalImpostorLocalSway(
    float3 worldPos,
    float topW,
    float instPhase,
    float timeSec,
    row_major float4x4 model,
    FoliageParamsGpu p,
    SamplerState clampSamp)
{
    float phase = instPhase * 6.2831853f + dot(worldPos.xz, float2(0.11f, 0.17f));
    float sway = sin(timeSec * p.WindDirSpeed.w + phase) * 0.22f * topW * topW;

    float inFlow = 0.0f;
    float3 localFlow = float3(0.0f, 0.0f, 0.0f);
    if (p.FlowOriginAndActive.w > 0.5f && p.FlowFieldSrv != INVALID_BINDLESS)
    {
        float3 flowUv = (worldPos - p.FlowOriginAndActive.xyz) * p.FlowInvExtent.xyz;
        float3 edgeFade = smoothstep(float3(0.0f, 0.0f, 0.0f), float3(0.10f, 0.10f, 0.10f), flowUv) *
            (1.0f - smoothstep(float3(0.90f, 0.90f, 0.90f), float3(1.0f, 1.0f, 1.0f), flowUv));
        inFlow = edgeFade.x * edgeFade.y * edgeFade.z;
        if (inFlow > 0.001f)
        {
            Texture3D<float4> flowTex = ResourceDescriptorHeap[p.FlowFieldSrv];
            float4 fs = flowTex.SampleLevel(clampSamp, clamp(flowUv, 0.0f, 1.0f), 0.0f);
            float3 flowLocal = WorldToLocalVector(fs.rgb, model, false);
            localFlow = flowLocal * ((0.04f + fs.a * 0.10f) * inFlow * topW);
        }
    }

    float3 ambLocalRaw = WorldToLocalVector(p.WindDirSpeed.xyz, model, false);
    float ambLen = length(ambLocalRaw);
    float3 ambientLocal = ambLen > 1e-5f ? (ambLocalRaw / ambLen) : float3(1.0f, 0.0f, 0.0f);
    return ambientLocal * (sway * lerp(1.0f, 0.5f, inFlow)) + localFlow;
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

    float scale = (inst.InstanceCustom.w > 0.001f) ? inst.InstanceCustom.w : max(0.01f, p.ImpostorParams.z);
    float3 posOffset = inst.TintAndOffset.xyz;
    float2 impostorFrames = max(float2(2.0f, 2.0f), p.ImpostorParams.xy);
    float2 framesMinusOne = impostorFrames - 1.0f;

    float3 cameraLocal = WorldToLocalVector(cam.CameraPos, inst.Model, true);
    float3 pivotToCamera = cameraLocal * 10.0f;
    float3 viewDirection = normalize(cameraLocal);

    float2 grid = clamp((hemi_octahedron_grid(viewDirection) + 1.0f) * 0.5f, 0.0f, 1.0f) * framesMinusOne;
    float2 gridFract = frac(grid);
    float2 frameA = floor(grid);
    float2 frameB = clamp(
        frameA + ((gridFract.x > gridFract.y) ? float2(1.0f, 0.0f) : float2(0.0f, 1.0f)),
        float2(0.0f, 0.0f), framesMinusOne);
    float2 frameC = min(frameA + 1.0f, framesMinusOne);
    float3 weights = float3(
        min(1.0f - gridFract.x, 1.0f - gridFract.y),
        abs(gridFract.x - gridFract.y),
        min(gridFract.x, gridFract.y));

    float3 dirA = hemi_octahedron(frameA / framesMinusOne);
    float3 dirB = hemi_octahedron(frameB / framesMinusOne);
    float3 dirC = hemi_octahedron(frameC / framesMinusOne);

    float3 worldNormalA = normalize(mul(float4(dirA, 0.0f), inst.Model).xyz);
    float3 worldNormalB = normalize(mul(float4(dirB, 0.0f), inst.Model).xyz);
    float3 worldNormalC = normalize(mul(float4(dirC, 0.0f), inst.Model).xyz);

    float3 up = abs(viewDirection.y) > 0.999f ? float3(0.0f, 0.0f, -1.0f) : float3(0.0f, 1.0f, 0.0f);
    float3 right = normalize(cross(up, viewDirection));
    float3 down = normalize(cross(right, viewDirection));
    float2 corner = (v.Uv * 2.0f - 1.0f) * scale;
    float3 baseOffset = right * corner.x + down * corner.y;

    float topW = saturate(1.0f - v.Uv.y);
    float instPhase = inst.InstanceCustom.y;
    float3 baseWorldCurr = mul(float4(baseOffset + posOffset, 1.0f), inst.Model).xyz;
    float3 baseWorldPrev = mul(float4(baseOffset + posOffset, 1.0f), inst.PrevModel).xyz;

    float3 swayLocalCurr = EvalImpostorLocalSway(baseWorldCurr, topW, instPhase, p.TimeAndGust.x, inst.Model, p, clampSamp);
    float3 swayLocalPrev = EvalImpostorLocalSway(baseWorldPrev, topW, instPhase, p.TimeAndGust.y, inst.PrevModel, p, clampSamp);

    float3 offsetCurr = baseOffset + swayLocalCurr;
    float3 offsetPrev = baseOffset + swayLocalPrev;

    float3 vertexToCamera = pivotToCamera - offsetCurr;
    float2 uvA = frame_uv(dirA, pivotToCamera, vertexToCamera, scale);
    float2 uvB = frame_uv(dirB, pivotToCamera, vertexToCamera, scale);
    float2 uvC = frame_uv(dirC, pivotToCamera, vertexToCamera, scale);

    float3 currWorldPos = mul(float4(offsetCurr + posOffset, 1.0f), inst.Model).xyz;
    float3 prevWorldPos = mul(float4(offsetPrev + posOffset, 1.0f), inst.PrevModel).xyz;

    float3 worldTangent = normalize(mul(float4(-right, 0.0f), inst.Model).xyz);
    float3 worldBinormal = normalize(mul(float4(-down, 0.0f), inst.Model).xyz);

    float4 clipPos = mul(float4(currWorldPos, 1.0f), cam.ViewProjJittered);
    float4 currClip = mul(float4(currWorldPos, 1.0f), cam.ViewProjUnjittered);
    float4 prevClip = mul(float4(prevWorldPos, 1.0f), cam.PrevViewProjUnjittered);

    VsOut o;
    o.Position = clipPos;
    o.WorldPos = currWorldPos;
    o.UvA = uvA;
    o.UvB = uvB;
    o.UvC = uvC;
    o.WorldTangent = worldTangent;
    o.WorldBinormal = worldBinormal;
    o.CurrClip = currClip;
    o.PrevClip = prevClip;
    o.ViewDepth = max(0.0f, currClip.w);
    o.CrownY = topW;
    o.FrameA = frameA;
    o.FrameB = frameB;
    o.FrameC = frameC;
    o.NormalA = worldNormalA;
    o.NormalB = worldNormalB;
    o.NormalC = worldNormalC;
    o.Weights = weights;
    o.Charred = inst.InstanceCustom.x;
    o.InstPhase = instPhase;
    return o;
}
