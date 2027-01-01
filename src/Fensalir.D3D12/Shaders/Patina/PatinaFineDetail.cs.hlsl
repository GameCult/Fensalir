// SM 6.6 Patina fine_detail kernel: all 7 outputs (tone, tint, height, specks, pits, cracks, bumps).
// Mirrors patina/tex/wgsl/noise/fine_detail.wgsl. SizeTexels arrives in texels (ir.size * W).

#include "PatinaCommon.hlsl"

struct PatinaFineDetailParams
{
    float SizeTexels;
    float Specks;
    float Pits;
    float Cracks;
    float Bumps;
    float Patchy;
    float Vary;
    uint Seed;
    uint HasId;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

static const float FD_TONE = 0.20f;
static const float FD_PATCH_SPREAD = 0.099f;
static const float FD_GRAIN_COVER = 0.112f;

float fd_grains(uint key, float2 uv, int n, float share, float W)
{
    float single = min(W / float(n), 1.0f);
    return single * dt_holes(key, uv, n, share, W).y + (1.0f - single) * FD_GRAIN_COVER * clamp(share, 0.0f, 1.0f);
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
    PatinaFineDetailParams p = paramsBuf.Load<PatinaFineDetailParams>(gRoot.ParamsByteOffset);

    int2 pos = int2(gid.xy);
    float2 uv = texel_uv(gid.xy, ctx.Size);
    float W = float(ctx.Size.x);
    uint key = hash_seed(ctx.Seed, p.Seed);
    float place = fr_noise(hash_seed(key, 31u), uv, 3, 8, 0.62f, W) / FD_PATCH_SPREAD;
    float t = 1.2f * p.Patchy;
    float gather = min(exp(t * place - 0.5f * t * t), 4.0f);
    float lively = 1.0f + p.Patchy * (clamp(0.4f + 0.6f * gather, 0.0f, 1.8f) - 1.0f);

    float3 k = float3(1.0f, 1.0f, 1.0f);
    if (p.HasId != 0u)
    {
        Texture2D<uint> idTex = ResourceDescriptorHeap[gRoot.InputSrv0];
        uint pieceId = idTex.Load(int3(pos, 0));
        key = hash_seed(hash_seed(key, 9u), pieceId);
        float3 u = float3(u01(hash2(key, 21u, 77u)), u01(hash2(key, 22u, 77u)), u01(hash2(key, 23u, 77u)));
        k = 1.0f + p.Vary * (0.25f + 2.25f * u * u - 1.0f);
    }

    float size = p.SizeTexels / W;
    int f = int(floor(1.0f / size + 0.5f));
    float q = p.Specks * k.z;
    float tone = dt_pink(hash_seed(key, 1u), uv, f, W);
    float tint = dt_pink(hash_seed(key, 2u), uv, f, W);
    float many = clamp(1.0f + 2.5f * fr_noise(hash_seed(key, 3u), uv, f, 3, 0.6f, W), 0.0f, 2.0f) * gather;
    float g1 = fd_grains(hash_seed(key, 4u), uv, min(f * 24, 8192), 0.10f * q * many, W);
    float g2 = fd_grains(hash_seed(key, 5u), uv, min(f * 60, 8192), 0.25f * q * many, W);
    float k1 = fd_grains(hash_seed(key, 6u), uv, min(f * 32, 8192), 0.12f * q * many, W);
    float2 d1 = dt_holes(hash_seed(key, 7u), uv, f * 4, 0.45f * p.Pits * k.z * many, W);
    float2 d2 = dt_holes(hash_seed(key, 8u), uv, f * 14, 0.8f * p.Pits * k.z * many, W);
    float crack = dt_hairline(hash_seed(key, 10u), uv, max(int(floor(0.4f * float(f) + 0.5f)), 1), p.Cracks,
                              0.02f * size * W, W);

    float2 b1 = float2(0.0f, 0.0f);
    float2 b2 = float2(0.0f, 0.0f);
    if (p.Bumps > 0.0f)
    {
        b1 = dt_bumps(hash_seed(key, 12u), uv, f * 4, 0.5f * p.Bumps * k.z * many, W);
        b2 = dt_bumps(hash_seed(key, 13u), uv, f * 10, 0.6f * p.Bumps * k.z * many, W);
    }

    float speck = max(g1, g2);
    float height = 0.75f + 0.7f * fr_noise(hash_seed(key, 11u), uv, f, 13, 0.57f, W) - 1.2f * d1.x - 0.35f * d2.x - 0.30f * crack;

    RWTexture2D<float4> outTone = ResourceDescriptorHeap[gRoot.OutputUav0];
    RWTexture2D<float4> outTint = ResourceDescriptorHeap[gRoot.OutputUav1];
    RWTexture2D<float4> outHeight = ResourceDescriptorHeap[gRoot.OutputUav2];
    RWTexture2D<float4> outSpecks = ResourceDescriptorHeap[gRoot.OutputUav3];
    RWTexture2D<float4> outPits = ResourceDescriptorHeap[gRoot.OutputUav4];
    RWTexture2D<float4> outCracks = ResourceDescriptorHeap[gRoot.OutputUav5];
    RWTexture2D<float4> outBumps = ResourceDescriptorHeap[gRoot.OutputUav6];

    outTone[pos] = gray4(clamp(0.5f + FD_TONE * k.x * lively * tone + 0.30f * speck - 0.22f * k1, 0.0f, 1.0f));
    outTint[pos] = gray4(clamp(0.5f + FD_TONE * k.y * tint, 0.0f, 1.0f));
    outHeight[pos] = gray4(clamp(height + 0.03f * speck + 0.8f * b1.x + 0.32f * b2.x, 0.0f, 1.0f));
    outSpecks[pos] = gray4(speck);
    outPits[pos] = gray4(max(d1.y, d2.y));
    outCracks[pos] = gray4(crack);
    outBumps[pos] = gray4(max(b1.y, b2.y));
}
