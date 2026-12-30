// SM 6.6 Bindless Thing 2.1 SDF Rect / Gradient Rect / Image Pixel Shader
// Outputs premultiplied sRGB directly onto tonemapped B8G8R8A8_UNorm backbuffer.

static const uint INVALID_BINDLESS = 0xffffffffu;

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

struct ThingGpuClipRect
{
    float4 rect;
    float4 radii;
    ThingAffine2D inv_transform;
    uint has_parent;
    uint parent;
};

struct ThingGradientStop
{
    float offset;
    uint rgba;
};

float2 ThingApplyAffine(ThingAffine2D m, float2 p)
{
    return float2(m.a * p.x + m.c * p.y + m.tx, m.b * p.x + m.d * p.y + m.ty);
}

float4 ThingUnpackRgbaSrgb(uint rgba)
{
    return float4(
        (float)(rgba & 0xffu) / 255.0f,
        (float)((rgba >> 8) & 0xffu) / 255.0f,
        (float)((rgba >> 16) & 0xffu) / 255.0f,
        (float)((rgba >> 24) & 0xffu) / 255.0f);
}

float4 ThingClampCssRadii(float w, float h, float4 r)
{
    float f = 1.0f;
    float s0 = r.x + r.y;
    float s1 = r.w + r.z;
    float s2 = r.x + r.w;
    float s3 = r.y + r.z;
    if (s0 > w && s0 > 0.0f) f = min(f, w / s0);
    if (s1 > w && s1 > 0.0f) f = min(f, w / s1);
    if (s2 > h && s2 > 0.0f) f = min(f, h / s2);
    if (s3 > h && s3 > 0.0f) f = min(f, h / s3);
    return r * f;
}

float ThingSdRoundedBox(float2 p, float2 halfSize, float4 radii)
{
    float2 rSide = (p.x > 0.0f) ? float2(radii.y, radii.z) : float2(radii.x, radii.w);
    float r = (p.y > 0.0f) ? rSide.y : rSide.x;
    float2 q = abs(p) - halfSize + r;
    return min(max(q.x, q.y), 0.0f) + length(max(q, 0.0f)) - r;
}

float ThingEvalClipCoverage(float2 screenPos)
{
    if (gThing.HasClip == 0u || gThing.ClipsSrv == INVALID_BINDLESS)
    {
        return 1.0f;
    }

    StructuredBuffer<ThingGpuClipRect> clips = ResourceDescriptorHeap[gThing.ClipsSrv];
    float cov = 1.0f;
    uint cid = gThing.ClipId;
    [loop]
    for (int step = 0; step < 16; step++)
    {
        ThingGpuClipRect c = clips[cid];
        float2 lp = ThingApplyAffine(c.inv_transform, screenPos);
        float2 halfSize = 0.5f * c.rect.zw;
        float2 center = c.rect.xy + halfSize;
        float4 radii = ThingClampCssRadii(c.rect.z, c.rect.w, c.radii);
        float sd = ThingSdRoundedBox(lp - center, halfSize, radii);
        float aa = max(length(float2(ddx(sd), ddy(sd))), 1e-4f);
        cov *= saturate(0.5f - sd / aa);
        if (c.has_parent == 0u)
        {
            break;
        }
        cid = c.parent;
    }

    return cov;
}

float4 ThingEvalFillSrgbPremul(ThingGpuInstance inst, float2 samplePos)
{
    if (inst.data_len == 0u || gThing.StopsSrv == INVALID_BINDLESS)
    {
        return float4(inst.color.rgb * inst.color.a, inst.color.a);
    }

    float t = 0.0f;
    if ((inst.flags & 2u) != 0u)
    {
        float rad = max(inst.gradient.z, 1e-6f);
        t = length(samplePos - inst.gradient.xy) / rad;
    }
    else
    {
        float2 d = inst.gradient.zw - inst.gradient.xy;
        float denom = dot(d, d);
        t = (denom > 1e-6f) ? dot(samplePos - inst.gradient.xy, d) / denom : 0.0f;
    }
    t = saturate(t);

    StructuredBuffer<ThingGradientStop> stops = ResourceDescriptorHeap[gThing.StopsSrv];
    ThingGradientStop s0 = stops[inst.data_offset];
    float4 c0 = ThingUnpackRgbaSrgb(s0.rgba);
    float4 p0 = float4(c0.rgb * c0.a, c0.a);
    if (t <= s0.offset || inst.data_len == 1u)
    {
        return p0;
    }

    float offPrev = s0.offset;
    float4 pPrev = p0;
    [loop]
    for (uint i = 1u; i < inst.data_len; i++)
    {
        ThingGradientStop s1 = stops[inst.data_offset + i];
        float4 c1 = ThingUnpackRgbaSrgb(s1.rgba);
        float4 p1 = float4(c1.rgb * c1.a, c1.a);
        if (t <= s1.offset)
        {
            float span = s1.offset - offPrev;
            float f = (span > 1e-6f) ? (t - offPrev) / span : 0.0f;
            return lerp(pPrev, p1, f);
        }
        offPrev = s1.offset;
        pPrev = p1;
    }

    return pPrev;
}

struct PsIn
{
    float4 Position : SV_Position;
    float2 LocalPos : TEXCOORD0;
    float2 ScreenPos : TEXCOORD1;
    float2 Uv : TEXCOORD2;
    nointerpolation uint InstIdx : TEXCOORD3;
};

float4 main(PsIn input) : SV_Target0
{
    StructuredBuffer<ThingGpuInstance> instances = ResourceDescriptorHeap[gThing.InstancesSrv];
    ThingGpuInstance inst = instances[input.InstIdx];

    float2 halfSize = 0.5f * (inst.bounds.zw - inst.bounds.xy);
    float2 center = inst.bounds.xy + halfSize;
    float4 radii = ThingClampCssRadii(halfSize.x * 2.0f, halfSize.y * 2.0f, inst.radii);

    float sdDilated = ThingSdRoundedBox(input.LocalPos - center, halfSize, radii);
    float sdOrig = sdDilated + inst.shadow_blur_px;
    float sdShape = (inst.stroke_width > 0.0f) ? (abs(sdOrig) - 0.5f * inst.stroke_width) : sdOrig;

    float cov;
    if ((inst.flags & 1u) != 0u && inst.shadow_blur_px > 0.0f)
    {
        cov = smoothstep(inst.shadow_blur_px, -inst.shadow_blur_px, sdShape);
    }
    else
    {
        float aa = max(length(float2(ddx(sdShape), ddy(sdShape))), 1e-4f);
        cov = saturate(0.5f - sdShape / aa);
    }

    float clipCov = ThingEvalClipCoverage(input.ScreenPos);
    float4 fillPremul;
    if (gThing.ImageSrv != INVALID_BINDLESS)
    {
        Texture2D<float4> img = ResourceDescriptorHeap[gThing.ImageSrv];
        SamplerState smp = SamplerDescriptorHeap[gThing.SamplerIdx];
        float4 s = img.SampleLevel(smp, input.Uv, 0.0f);
        fillPremul = float4(s.rgb * s.a, s.a);
    }
    else
    {
        fillPremul = ThingEvalFillSrgbPremul(inst, input.LocalPos);
    }

    return fillPremul * (cov * clipCov * inst.opacity);
}
