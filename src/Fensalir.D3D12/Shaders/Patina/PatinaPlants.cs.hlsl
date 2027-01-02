// SM 6.6 Patina plants kernel (8 outputs).
// Mirrors patina/tex/wgsl/pattern/plants.wgsl.

#include "PatinaCommon.hlsl"

struct PatinaPlantsParams
{
    uint Cells;
    uint List;
    uint Parts;
    uint HasDensity;
    float Unit;
    uint HasConstDensity;
    float ConstDensity;
    uint Pad0;
};

float2 plants_curve(float2 q1, float2 q2, float t)
{
    return 2.0f * t * (1.0f - t) * q1 + t * t * q2;
}

float2 plants_along(float2 q1, float2 q2, float t)
{
    return 2.0f * (1.0f - 2.0f * t) * q1 + 2.0f * t * q2;
}

[numthreads(8, 8, 1)]
void main(uint3 gid : SV_DispatchThreadID)
{
    PatinaCtxGpu ctx = PatinaGetCtx();
    if (gid.x >= ctx.Size.x || gid.y >= ctx.Size.y)
    {
        return;
    }

    ByteAddressBuffer paramsBuf = ResourceDescriptorHeap[gRoot.ParamsByteSrv];
    PatinaPlantsParams p = paramsBuf.Load<PatinaPlantsParams>(gRoot.ParamsByteOffset);
    StructuredBuffer<float4> table = ResourceDescriptorHeap[gRoot.TableSrv];

    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outLeaf = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outStem = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<uint4> outId = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<uint4> outPlant = ResourceDescriptorHeap[gRoot.OutputUav4];
    RWTexture2D<float4> outUv = ResourceDescriptorHeap[gRoot.OutputUav5];
    RWTexture2D<float4> outTip = ResourceDescriptorHeap[gRoot.OutputUav6];
    RWTexture2D<float4> outDry = ResourceDescriptorHeap[gRoot.OutputUav7];

    int2 pos = int2(gid.xy);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    uint g = p.Cells;
    uint tableLen = 0u;
    uint tableStride = 0u;
    table.GetDimensions(tableLen, tableStride);
    if (g == 0u || tableLen == 0u)
    {
        return;
    }
    uint2 c = min(uint2(uv * float(g)), uint2(g - 1u, g - 1u));
    uint cell = c.y * g + c.x;
    uint headIdx = cell / 2u;
    if (headIdx >= tableLen)
    {
        return;
    }
    float4 row = table[headIdx];
    uint2 headBits = ((cell % 2u) == 1u) ? asuint(row.zw) : asuint(row.xy);

    float rank = 0.0f;
    float height = 0.0f;
    float leaf = 1.0f;
    float stem = 1.0f;
    uint hit = 0u;
    float kind = 0.0f;
    float2 localUv = float2(0.0f, 0.0f);
    float tip = 0.0f;
    float dry = 0.0f;
    uint plant = 0u;
    float texel = 1.0f / float(ctx.Size.x);

    uint kStart = headBits.x;
    uint kEnd = kStart + headBits.y;
    if (kEnd < kStart)
    {
        kEnd = kStart;
    }
    for (uint k = kStart; k < kEnd; k++)
    {
        uint listRow = p.List + (k >> 2u);
        if (listRow >= tableLen)
        {
            break;
        }
        uint partIdx = asuint(table[listRow][k & 3u]);
        uint at = p.Parts + 6u * partIdx;
        if (at + 5u >= tableLen)
        {
            continue;
        }
        float4 a = table[at];
        float4 b = table[at + 1u];
        float2 d = uv - a.xy;
        float2 turns = floor(d + 0.5f);
        d = d - turns;
        float2 q1 = a.zw;
        float2 q2 = b.xy;
        float t = clamp(dot(d, q2) / max(dot(q2, q2), 1e-12f), 0.0f, 1.0f);
        for (int i = 0; i < 3; i++)
        {
            float2 T = plants_along(q1, q2, t);
            t = clamp(t - dot(plants_curve(q1, q2, t) - d, T) / max(dot(T, T), 1e-12f), 0.0f, 1.0f);
        }
        float2 e = d - plants_curve(q1, q2, t);
        float foot = 0.55f + 0.45f * min(4.0f * t, 1.0f);
        float halfW = 1.0f;
        if (b.w == 1.0f)
        {
            halfW = foot * (1.0f - t * t * t);
        }
        else if (b.w == 2.0f)
        {
            float x = t * sqrt(t);
            halfW = sqrt(max(4.0f * x * (1.0f - x), 0.0f)) + 0.10f * (1.0f - t);
        }
        else if (b.w == 3.0f)
        {
            halfW = foot;
        }
        halfW = max(b.z * halfW, 1e-9f);
        float wide = halfW / texel;
        float cover = clamp(0.5f + wide - sqrt(dot(e, e)) / texel, 0.0f, 1.0f);
        if (wide < 0.5f)
        {
            cover *= 2.0f * wide / ((0.5f + wide) * (0.5f + wide));
        }
        if (cover <= 0.004f)
        {
            continue;
        }
        float4 o = table[at + 4u];
        if (p.HasDensity == 1u)
        {
            float densVal = p.ConstDensity;
            if (p.HasConstDensity == 0u)
            {
                Texture2D<float4> densityTex = ResourceDescriptorHeap[gRoot.InputSrv0];
                float2 full = float2(ctx.Size);
                int2 there = min(int2(stamp_home(o.xy * full, turns + floor(a.xy - o.xy + 0.5f), full)), int2(ctx.Size) - int2(1, 1));
                densVal = densityTex.Load(int3(there, 0)).r;
            }
            if (o.z >= densVal)
            {
                continue;
            }
        }
        if (b.w == 0.0f)
        {
            stem *= 1.0f - cover;
        }
        else
        {
            leaf *= 1.0f - cover;
        }
        float2 T = plants_along(q1, q2, t);
        float v = clamp((T.x * e.y - T.y * e.x) / sqrt(max(dot(T, T), 1e-12f)) / halfW, -1.0f, 1.0f);
        float4 zs = table[at + 2u];
        float4 m = table[at + 3u];
        float z = (1.0f - t) * (1.0f - t) * zs.x + 2.0f * t * (1.0f - t) * zs.y + t * t * zs.z;
        float profile = zs.w * v + m.x * (abs(v) - 0.35f * v * v);
        if (b.w == 0.0f)
        {
            profile = m.x * sqrt(max(1.0f - v * v, 0.0f));
        }
        float r = (cover >= 0.5f) ? (2.0f + z + profile) : cover;
        if (r <= rank)
        {
            continue;
        }
        rank = r;
        float low = max(z, 0.0f);
        height = 0.5f * low / (1.0f + low / (6.0f * p.Unit)) + 0.8f * profile;
        hit = uint(m.y);
        plant = uint(m.z);
        kind = b.w;
        localUv = float2(t, 0.5f + 0.5f * v);
        tip = m.w + (o.w - m.w) * t;
        float4 old = table[at + 5u];
        dry = old.x + (old.y - old.x) * t;
    }

    leaf = 1.0f - leaf;
    stem = 1.0f - stem;
    if (kind == 0.0f)
    {
        leaf = min(leaf, 1.0f - stem);
    }
    else
    {
        stem = min(stem, 1.0f - leaf);
    }

    outHeight[pos] = gray4(clamp(height, 0.0f, 1.0f));
    outLeaf[pos] = gray4(leaf);
    outStem[pos] = gray4(stem);
    outId[pos] = uint4(hit, 0u, 0u, 0u);
    outPlant[pos] = uint4(plant, 0u, 0u, 0u);
    outUv[pos] = float4(localUv, 0.0f, 0.0f);
    outTip[pos] = gray4(tip);
    outDry[pos] = gray4(dry);
}
