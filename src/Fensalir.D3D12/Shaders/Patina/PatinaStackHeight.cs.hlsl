// SM 6.6 Patina stack_height kernel: layer height mode, coverage alpha, effective mask.
// Mirrors patina/tex/wgsl/stack/stack_height.wgsl with exact ST_TIE_ULPS tie guard.

#include "PatinaCommon.hlsl"

struct PatinaStackHeightParams
{
    uint Mode; // 0=add, 1=subtract, 2=height_max, 3=height_min, 4=height_blend, 5=replace, 6=keep
    float Amount;
    float Level;
    float Scale;
    float Range;
    float Softness;
    float Opacity;
    float Fillet;
    uint HasMask;
    uint HasProfile;
    uint HasGuide;
    uint ConstFlags; // bit0=ConstBelow, bit1=ConstMask, bit2=ConstProfile, bit3=ConstGuide
    float ConstBelow;
    float ConstMask;
    float ConstProfile;
    float ConstGuide;
};

static const float ST_TIE_ULPS = 4.76837158e-7f;

float st_smooth(float a, float b, float x)
{
    float t = clamp((x - a) / (b - a), 0.0f, 1.0f);
    return t * t * (3.0f - 2.0f * t);
}

float st_soft(float s, float x, float mag)
{
    if (s <= 0.0f)
    {
        float tie = ST_TIE_ULPS * max(mag, 1.0f);
        if (x > tie)
        {
            return 1.0f;
        }
        if (x < -tie)
        {
            return 0.0f;
        }
        return 0.5f;
    }
    return st_smooth(-s, s, x);
}

float st_read_gray(uint srvIdx, int2 pos)
{
    Texture2D<float4> tex = ResourceDescriptorHeap[srvIdx];
    return tex.Load(int3(pos, 0)).r;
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
    PatinaStackHeightParams p = paramsBuf.Load<PatinaStackHeightParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    float h = ((p.ConstFlags & 1u) != 0u) ? p.ConstBelow : st_read_gray(gRoot.InputSrv0, pos);

    float m0 = 1.0f;
    if (p.HasMask != 0u)
    {
        float rawM = ((p.ConstFlags & 2u) != 0u) ? p.ConstMask : st_read_gray(gRoot.InputSrv1, pos);
        m0 = clamp(rawM, 0.0f, 1.0f);
    }

    float pr = 1.0f;
    if (p.HasProfile != 0u)
    {
        pr = ((p.ConstFlags & 4u) != 0u) ? p.ConstProfile : st_read_gray(gRoot.InputSrv2, pos);
    }

    float m = m0 * p.Opacity;
    float sp = p.Scale * pr;
    float hc = p.Level + sp;
    float mag = max(max(abs(h), abs(p.Level)), abs(sp));

    if (p.HasGuide != 0u)
    {
        float g = ((p.ConstFlags & 8u) != 0u) ? p.ConstGuide : st_read_gray(gRoot.InputSrv3, pos);
        hc = hc + g;
        mag = max(mag, abs(g));
    }

    float a = m;
    float hn = h;

    if (p.Mode == 0u) // add
    {
        hn = h + m * p.Amount * pr;
    }
    else if (p.Mode == 1u) // subtract
    {
        hn = h - m * p.Amount * pr;
    }
    else if (p.Mode == 2u) // height_max
    {
        if (p.Fillet > 0.0f)
        {
            float k = p.Fillet;
            float q = max(k - abs(hc - h), 0.0f) / k;
            float thick = max(hc - h, 0.0f) + q * q * k * 0.25f;
            float edge = (p.Softness > 0.0f) ? p.Softness : (k * 0.125f);
            a = m * st_smooth(0.0f, edge, thick);
            hn = h + m * thick;
        }
        else
        {
            a = m * st_soft(p.Softness, hc - h, mag);
            hn = h + a * (hc - h);
        }
    }
    else if (p.Mode == 3u) // height_min
    {
        a = m * st_soft(p.Softness, h - hc, mag);
        hn = h + a * (hc - h);
    }
    else if (p.Mode == 4u) // height_blend
    {
        float b = st_soft(p.Softness, (hc - h) + (2.0f * m0 - 1.0f) * p.Range, max(mag, p.Range));
        b = b * st_smooth(0.0f, 0.02f, m0);
        b = 1.0f - (1.0f - b) * st_smooth(0.0f, 0.02f, 1.0f - m0);
        a = p.Opacity * b;
        hn = h + a * (hc - h);
    }
    else if (p.Mode == 5u) // replace
    {
        hn = h + m * (hc - h);
    }

    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outAlpha = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outMask = ResourceDescriptorHeap[gRoot.OutputUav2];

    outHeight[pos] = gray4(hn);
    outAlpha[pos] = gray4(a);
    outMask[pos] = gray4(m);
}
