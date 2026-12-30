// SM 6.6 Bindless Thing 2.1 SDF Rect / Gradient Rect / Image Vertex Shader

struct ThingRootConstants
{
    uint InstancesSrv;
    uint ClipsSrv;
    uint StopsSrv;
    uint AtlasSrv;
    uint ImageSrv;
    uint SamplerIdx;
    uint BatchStart;
    uint HasClip;
    uint ClipId;
    float ViewportW;
    float ViewportH;
    float PhysicalW;
    float PhysicalH;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

ConstantBuffer<ThingRootConstants> gThing : register(b0);

struct ThingAffine2D
{
    float a;
    float b;
    float c;
    float d;
    float tx;
    float ty;
};

struct ThingGpuInstance
{
    float4 bounds;
    float4 radii;
    ThingAffine2D transform;
    float4 color;
    float4 gradient;
    float opacity;
    float stroke_width;
    float shadow_blur_px;
    uint atlas_offset;
    uint flags;
    uint data_offset;
    uint data_len;
};

static const float2 kThingQuad[6] = {
    float2(0.0f, 0.0f), float2(1.0f, 0.0f), float2(1.0f, 1.0f),
    float2(0.0f, 0.0f), float2(1.0f, 1.0f), float2(0.0f, 1.0f)
};

float2 ThingApplyAffine(ThingAffine2D m, float2 p)
{
    return float2(m.a * p.x + m.c * p.y + m.tx, m.b * p.x + m.d * p.y + m.ty);
}

float4 ThingToClip(float2 screenPos)
{
    float x = (screenPos.x / max(gThing.ViewportW, 1.0f)) * 2.0f - 1.0f;
    float y = 1.0f - (screenPos.y / max(gThing.ViewportH, 1.0f)) * 2.0f;
    return float4(x, y, 0.0f, 1.0f);
}

struct VsOut
{
    float4 Position : SV_Position;
    float2 LocalPos : TEXCOORD0;
    float2 ScreenPos : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    nointerpolation uint InstIdx : TEXCOORD3;
};

VsOut main(uint vid : SV_VertexID, uint iid : SV_InstanceID)
{
    StructuredBuffer<ThingGpuInstance> instances = ResourceDescriptorHeap[gThing.InstancesSrv];
    uint idx = gThing.BatchStart + iid;
    ThingGpuInstance inst = instances[idx];

    float sx = length(float2(inst.transform.a, inst.transform.b));
    float sy = length(float2(inst.transform.c, inst.transform.d));
    float2 pad = float2(2.0f / max(sx, 1e-4f), 2.0f / max(sy, 1e-4f));
    float2 localPos = lerp(inst.bounds.xy - pad, inst.bounds.zw + pad, kThingQuad[vid]);
    float2 screenPos = ThingApplyAffine(inst.transform, localPos);

    VsOut o;
    o.Position = ThingToClip(screenPos);
    o.LocalPos = localPos;
    o.ScreenPos = screenPos;
    o.Uv = kThingQuad[vid];
    o.InstIdx = idx;
    return o;
}
