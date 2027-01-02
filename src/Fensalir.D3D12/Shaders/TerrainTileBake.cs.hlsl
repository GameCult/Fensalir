// SM 6.6 Bindless port of Rust to Dust terrain_tile_bake.glsl (verbatim brush semantics).
// Bakes all 10 brush kinds (0=DuneRidge, 1=Mesa, 2=SalvagePad, 3=Road, 4=Crater, 5=Track,
// 6=Scorch, 7=Rubble, 8=GradedTrack, 9=Ramp) with Porter-Duff albedo blending into
// 388x388 R16G16B16A16_Float deltaHeight and R8G8B8A8_UNorm deltaAlbedo.

static const uint INVALID_BINDLESS = 0xffffffffu;

struct TerrainTileBakeRoot
{
    uint ParamsSrv;            // 0
    uint BrushBufferSrv;       // 1
    uint BaseDemSrv;           // 2
    uint DeltaHeightUav;       // 3
    uint DeltaAlbedoUav;       // 4
    uint LinearClampSampler;   // 5
};

ConstantBuffer<TerrainTileBakeRoot> gRoot : register(b0);

struct GpuBrush
{
    float4 posRot;   // x, z, cosR, sinR
    float4 radDelta; // invRx, invRz, heightDelta, maxRadiusSq
    float4 matColor; // albedoR, albedoG, albedoB, float(kind)
};

struct TileBakeParams
{
    float4 tileOriginAndSpan;  // x=tileMinX, y=tileMinZ, z=tileSize(192), w=innerSpan(384)
    float4 baseColorAndGutter; // rgb=clearAlbedo, w=gutterStart(2.0)
    float4 demInfo;            // x=demMinY, y=demScaleSpan, z=mapSize(3072), w=demGridRes
    uint4 counts;              // x=brushStart, y=brushCount, z=texSize(388), w=isSion
};

float hash21(float2 p)
{
    p = frac(p * float2(123.34f, 456.21f));
    p += dot(p, p + 45.32f);
    return frac(p.x * p.y);
}

float valueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0f - 2.0f * f);
    return lerp(
        lerp(hash21(i), hash21(i + float2(1.0f, 0.0f)), u.x),
        lerp(hash21(i + float2(0.0f, 1.0f)), hash21(i + float2(1.0f, 1.0f)), u.x),
        u.y
    );
}

float sampleBaseDem(float wx, float wz, TileBakeParams params)
{
    if (gRoot.BaseDemSrv == INVALID_BINDLESS || params.demInfo.w <= 1.5f)
    {
        return 0.0f;
    }
    Texture2D<float> baseDem = ResourceDescriptorHeap[gRoot.BaseDemSrv];
    SamplerState clampSamp = SamplerDescriptorHeap[gRoot.LinearClampSampler];
    float mapSize = params.demInfo.z;
    if (mapSize <= 1e-6f)
    {
        return 0.0f;
    }
    float gridRes = params.demInfo.w;
    float2 clampedXz = clamp(float2(wx, wz), -mapSize * 0.5f, mapSize * 0.5f);
    float2 demUv = ((clampedXz + mapSize * 0.5f) / mapSize * (gridRes - 1.0f) + 0.5f) / gridRes;
    float raw = baseDem.SampleLevel(clampSamp, demUv, 0.0f);
    return (params.demInfo.y > 0.0f) ? (params.demInfo.x + raw * params.demInfo.y) : raw;
}

[numthreads(8, 8, 1)]
void main(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    StructuredBuffer<TileBakeParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    TileBakeParams params = paramsBuf[0];

    int2 gid = int2(dispatchThreadId.xy);
    int texSize = int(params.counts.z);
    if (gid.x >= texSize || gid.y >= texSize)
    {
        return;
    }

    float tileMinX = params.tileOriginAndSpan.x;
    float tileMinZ = params.tileOriginAndSpan.y;
    float tileSize = params.tileOriginAndSpan.z;
    float innerSpan = params.tileOriginAndSpan.w;
    float gutterStart = params.baseColorAndGutter.w;

    float stepM = tileSize / max(1.0f, innerSpan);
    float wx = tileMinX + (float(gid.x) - gutterStart) * stepM;
    float wz = tileMinZ + (float(gid.y) - gutterStart) * stepM;

    bool isSion = params.counts.w != 0u;
    uint brushStart = params.counts.x;
    uint brushEnd = brushStart + params.counts.y;

    float totalDh = 0.0f;
    float rubbleDh = 0.0f;
    float totalDg = 0.0f;
    float totalScorch = 0.0f;
    float rubbleMask = 0.0f;
    float trackDhAccum = 0.0f;
    float trackGeomWAccum = 0.0f;
    float trackMaxGeomW = 0.0f;
    float baseH = isSion ? sampleBaseDem(wx, wz, params) : 0.0f;
    float3 albedoAcc = isSion ? float3(0.45f, 0.43f, 0.39f) : params.baseColorAndGutter.rgb;
    float albedoWAcc = isSion ? 0.0f : 1.0f;
    float deltaBlendAcc = isSion ? 0.0f : 1.0f;

    if (params.counts.y > 0u && gRoot.BrushBufferSrv != INVALID_BINDLESS)
    {
        StructuredBuffer<GpuBrush> brushes = ResourceDescriptorHeap[gRoot.BrushBufferSrv];
        for (uint i = brushStart; i < brushEnd; i++)
        {
            GpuBrush b = brushes[i];
            float dx = wx - b.posRot.x;
            float dz = wz - b.posRot.y;
            if (dx * dx + dz * dz >= b.radDelta.w)
            {
                continue;
            }

            float cosR = b.posRot.z;
            float sinR = b.posRot.w;
            float lx = dx * cosR + dz * sinR;
            float lz = -dx * sinR + dz * cosR;

            int kind = int(floor(b.matColor.w + 0.01f));
            if (kind == 8 || kind == 9)
            {
                // GradedTrack (8) or Ramp (9) (capsule SDF sampling base DEM)
                float halfLen = 1.0f / max(1e-4f, b.radDelta.x);
                float endGap = max(0.0f, abs(lx) - halfLen);
                float d = sqrt(endGap * endGap + lz * lz) * b.radDelta.y;
                if (d >= 1.0f)
                {
                    continue;
                }
                float sAlong = clamp(lx, -halfLen, halfLen);
                float hAxis;
                if (kind == 9)
                {
                    float tAlong = clamp((sAlong + halfLen) / (2.0f * halfLen), 0.0f, 1.0f);
                    float hA = sampleBaseDem(b.posRot.x - halfLen * cosR, b.posRot.y - halfLen * sinR, params);
                    float hB = sampleBaseDem(b.posRot.x + halfLen * cosR, b.posRot.y + halfLen * sinR, params);
                    hAxis = lerp(hA, hB, tAlong);
                }
                else
                {
                    float px = b.posRot.x + sAlong * cosR;
                    float pz = b.posRot.y + sAlong * sinR;
                    hAxis = sampleBaseDem(px, pz, params);
                }

                float tBed = clamp((d - 0.55f) / 0.37f, 0.0f, 1.0f);
                float bedW = 1.0f - tBed * tBed * (3.0f - 2.0f * tBed);
                float tBerm = clamp((d - 0.65f) / 0.35f, 0.0f, 1.0f);
                float sBerm = sin(3.14159265f * tBerm);
                float bermW = sBerm * sBerm;

                float gradeWeight = clamp((b.matColor.w - float(kind)) * 2.0f, 0.0f, 1.0f);
                float dhTrack = (hAxis + b.radDelta.z - baseH) * (bedW * gradeWeight) + 0.22f * bermW * gradeWeight;
                float geomW = max(bedW, bermW);
                trackDhAccum += dhTrack;
                trackGeomWAccum += geomW;
                trackMaxGeomW = max(trackMaxGeomW, geomW);

                float grit = 0.65f * valueNoise(float2(wx, wz) * 1.8f) + 0.35f * valueNoise(float2(wx, wz) * 4.6f + float2(7.3f, 13.1f));
                float3 trackCol = lerp(b.matColor.rgb * 0.88f, b.matColor.rgb * 1.12f, grit);
                float trackAlpha = clamp(bedW * 0.90f + bermW * 0.50f, 0.0f, 0.94f);
                if (trackAlpha > 1e-4f)
                {
                    if (albedoWAcc < 1e-4f)
                    {
                        albedoAcc = trackCol;
                        albedoWAcc = trackAlpha;
                    }
                    else
                    {
                        float outA = trackAlpha + albedoWAcc * (1.0f - trackAlpha);
                        albedoAcc = (trackCol * trackAlpha + albedoAcc * albedoWAcc * (1.0f - trackAlpha)) / max(1e-4f, outA);
                        albedoWAcc = outA;
                    }
                }
                deltaBlendAcc = max(deltaBlendAcc, trackAlpha);
                totalDg += 0.02f * bedW;
                continue;
            }

            float u = lx * b.radDelta.x;
            float v = lz * b.radDelta.y;
            float r2 = u * u + v * v;
            if (r2 >= 1.0f)
            {
                continue;
            }

            float heightDelta = b.radDelta.z;
            float3 bCol = b.matColor.rgb;
            float dh = 0.0f;
            float dg = 0.0f;
            float dScorch = 0.0f;
            float3 col = bCol;
            float alpha = 0.0f;

            if (kind == 0)
            {
                // DuneRidge
                float env = 1.0f - r2;
                env *= env;
                float ridge = max(0.0f, 1.0f - u * u);
                float asym = 1.0f + 0.32f * u;
                dh = heightDelta * env * (0.35f + 0.65f * ridge) * asym;
                if (heightDelta > 0.0f)
                {
                    dg = 0.02f * env;
                }
                col = lerp(bCol * 0.90f, bCol * 1.12f, ridge);
                alpha = env * 0.72f;
            }
            else if (kind == 1)
            {
                // Mesa
                float r = sqrt(r2);
                float t = clamp((1.0f - r) / 0.45f, 0.0f, 1.0f);
                float plateau = t * t * (3.0f - 2.0f * t);
                dh = heightDelta * plateau;
                float cliffBand = clamp(1.0f - abs(r - 0.74f) * 5.0f, 0.0f, 1.0f);
                col = lerp(bCol, bCol * 0.68f, cliffBand);
                alpha = clamp(plateau + cliffBand * 0.5f, 0.0f, 0.94f);
            }
            else if (kind == 2)
            {
                // SalvagePad
                float env = 1.0f - r2;
                env *= env;
                dh = heightDelta * env;
                if (heightDelta > 0.0f)
                {
                    dg = 0.03f * env;
                }
                float border = smoothstep(0.75f, 0.92f, sqrt(r2));
                col = lerp(bCol, float3(0.32f, 0.28f, 0.24f), border * 0.45f);
                alpha = clamp(env * 1.15f, 0.0f, 0.88f);
            }
            else if (kind == 3)
            {
                // Road
                float env = 1.0f - r2;
                env *= env;
                dh = heightDelta * env;
                float rut = smoothstep(0.15f, 0.45f, abs(v)) * (1.0f - smoothstep(0.60f, 0.92f, abs(v)));
                col = lerp(bCol, bCol * 0.76f, rut);
                alpha = env * (0.45f + 0.35f * rut);
            }
            else if (kind == 4)
            {
                // Crater
                float r = sqrt(r2);
                float depth = abs(heightDelta);
                float pitT = clamp(1.0f - r / 0.62f, 0.0f, 1.0f);
                float pit = -depth * pitT * pitT * (3.0f - 2.0f * pitT);
                float rimT = sin(3.14159265f * clamp((r - 0.55f) / 0.45f, 0.0f, 1.0f));
                float theta = (r2 > 1e-8f) ? atan2(v, u) : 0.0f;
                float rimRay = 0.80f + 0.20f * cos(theta * 7.0f + sin(theta * 3.0f) * 1.4f);
                float rim = 0.32f * depth * rimT * rimT * rimRay;
                dh = pit + rim;
                dg = 0.04f * (1.0f - r);
                dScorch = 0.78f * clamp(1.0f - r * 0.9f, 0.0f, 1.0f);
                float3 ejecta = isSion ? float3(0.34f, 0.31f, 0.27f) : float3(0.62f, 0.38f, 0.22f);
                col = lerp(ejecta, bCol, clamp(pitT * 1.3f, 0.0f, 1.0f));
                alpha = clamp(max(pitT * 0.94f, rimT * rimT * 0.72f), 0.0f, 0.95f);
            }
            else if (kind == 5)
            {
                // Track
                float env = 1.0f - r2;
                env *= env;
                dh = heightDelta * env;
                dScorch = 0.32f * env;
                float treads = smoothstep(0.18f, 0.45f, abs(v)) * (1.0f - smoothstep(0.62f, 0.92f, abs(v)));
                col = bCol;
                alpha = env * treads * 0.62f;
            }
            else if (kind == 6)
            {
                // Scorch (attenuated over freshly collapsed rubble talus)
                float r = sqrt(r2);
                float mask = clamp(1.0f - r, 0.0f, 1.0f);
                float mask2 = mask * mask;
                dg = 0.02f * mask2;
                dScorch = 0.85f * mask2 * (1.0f - 0.72f * rubbleMask);
                col = bCol;
                alpha = mask2 * 0.88f * (1.0f - 0.78f * rubbleMask);
            }
            else if (kind == 7)
            {
                // Rubble (multi-frequency angular talus relief)
                float env = 1.0f - r2;
                env *= env;
                float w1 = 0.5f + 0.5f * cos(wx * 2.35f + wz * 1.65f);
                float w2 = 0.5f + 0.5f * sin(wx * -1.85f + wz * 2.60f + w1 * 1.4f);
                float w3 = 0.5f + 0.5f * cos(wx * 4.10f - wz * 3.30f);
                float rockRelief = clamp(0.42f + 0.30f * w1 + 0.18f * w2 + 0.10f * w3, 0.45f, 1.0f);
                float centerCore = 1.0f - smoothstep(0.02f, 0.18f, r2);
                float mound = lerp(rockRelief, max(rockRelief, 0.78f), centerCore);
                dh = heightDelta * env * mound;
                dg = 0.08f * env;
                float2 rp1 = float2(wx * 0.866f - wz * 0.5f, wx * 0.5f + wz * 0.866f);
                float2 rp2 = float2(wx * 0.60f + wz * 0.80f, -wx * 0.80f + wz * 0.60f);
                float chipLo = valueNoise(rp1 * 1.65f);
                float chipHi = valueNoise(rp2 * 3.85f + float2(11.7f, 5.3f));
                float chip = clamp(chipLo * 0.58f + chipHi * 0.42f, 0.0f, 1.0f);
                float spallContrast = smoothstep(0.24f, 0.78f, chip);
                if (isSion)
                {
                    float3 coolStone = bCol * 0.62f;
                    float3 paleLime = min(1.0f, bCol * 1.08f);
                    col = lerp(coolStone, paleLime, spallContrast);
                    float mortar = smoothstep(0.72f, 0.92f, chipHi) * 0.24f;
                    col = lerp(col, min(1.0f, bCol * 1.15f), mortar);
                }
                else
                {
                    col = lerp(bCol * 0.78f, bCol * 1.18f, spallContrast);
                }
                alpha = clamp(env * 1.2f, 0.0f, 0.96f);
                rubbleMask = max(rubbleMask, alpha);
                totalScorch *= (1.0f - 0.85f * alpha);
                dScorch = 0.0f;
            }

            if (kind == 7)
            {
                rubbleDh += dh;
            }
            else
            {
                totalDh += dh;
            }
            totalDg += dg;
            totalScorch += dScorch;
            if (alpha > 1e-4f)
            {
                if (albedoWAcc < 1e-4f)
                {
                    albedoAcc = col;
                    albedoWAcc = alpha;
                }
                else
                {
                    float outA = alpha + albedoWAcc * (1.0f - alpha);
                    albedoAcc = (col * alpha + albedoAcc * albedoWAcc * (1.0f - alpha)) / max(1e-4f, outA);
                    albedoWAcc = outA;
                }
            }
            deltaBlendAcc = max(deltaBlendAcc, alpha);
        }
    }

    if (trackGeomWAccum > 1e-5f)
    {
        totalDh += (trackDhAccum / trackGeomWAccum) * trackMaxGeomW;
    }
    if (rubbleDh > 0.0f)
    {
        totalDh += min(1.10f, rubbleDh);
    }

    float roughness = clamp(0.88f + totalDg, 0.35f, 1.0f);
    float scorch = clamp(totalScorch, 0.0f, 1.0f);

    RWTexture2D<float4> deltaHeightOut = ResourceDescriptorHeap[gRoot.DeltaHeightUav];
    RWTexture2D<float4> deltaAlbedoOut = ResourceDescriptorHeap[gRoot.DeltaAlbedoUav];
    deltaHeightOut[gid] = float4(totalDh, roughness, scorch, clamp(deltaBlendAcc, 0.0f, 1.0f));
    deltaAlbedoOut[gid] = float4(clamp(albedoAcc, 0.0f, 1.0f), 1.0f);
}
