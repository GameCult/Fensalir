# Fensalir v2 — Live Feature Ledger

GameCult's zero-ceiling native **Direct3D 12 (SM 6.6 Bindless + Async Compute)** renderer, powering **Aetheria** and **Rust to Dust** (Windows + Linux/Steam Deck via VKD3D-Proton). Every feature listed below is **landed on `main`**, **Soul-verified**, and passes **D3D12 Debug Layer + GPU-Based Validation (GBV) with 0 errors**.

---

## Core Architecture & GPU Foundation
- **100% SM 6.6 Bindless Pipeline (`BindlessHeap`, `FensalirDevice`):** Single `65,536`-slot SRV/UAV heap + `256`-slot sampler heap with O(1) free-list ownership, single Root Signature v1.1 (`32`-DWORD root constants only, zero descriptor tables), and `ResourceDescriptorHeap[]` / `SamplerDescriptorHeap[]` everywhere.
- **Dedicated Async Compute (`AsyncComputeQueue`, `FrameRing`):** True 3-frame-in-flight ring with zero-stall `DirectQueue <-> AsyncComputeQueue` cross-queue `ID3D12Fence` handoffs running GTAO, Contact Shadows, Tiled Light Culling, Hillaire Atmosphere LUTs, and Unified Volumetrics in parallel with graphics work.
- **Runtime & Precompiled DXC SM 6.6 (`DxcShaderCompiler`):** Hot-reloadable HLSL SM 6.6 compilation with `.cso` caching and recursive `#include` staleness checks.
- **Shared Bindless Spatio-Temporal Blue-Noise (`BlueNoiseResource`):** Deterministic `64×64×16` `R8_UNorm` `Texture2DArray` (64 KiB VRAM) shared across stochastic passes.

## Geometry, Materials & GPU-Driven Rendering
- **Pure Managed glTF 2.0 PBR (`GltfMeshLoader`, `PbrMeshPass`):** Hardware `R8G8B8A8_UNorm_SRgb` albedo/emissive, linear CPU mip pyramids, 8× anisotropic filtering, `ALPHA_MODE_MASK` cutouts, double-sided materials, mirrored-UV tangent-space normal mapping, and 4-RT G-Buffer MRT (`HdrColor`, `Velocity`, `NormalRoughness`, `AlbedoMetallic`).
- **Reverse-Z Depth Prepass:** `R32_Typeless` (`D32_Float` DSV / `R32_Float` SRV, `GreaterEqual`, clear `0.0`) with read-only DSV main shading for zero overdraw and horizon-scale precision.
- **GPU-Driven `ExecuteIndirect` (`IndirectDrawPass`):** SM 6.6 compute 6-plane Reverse-Z frustum culling (`IndirectCull.cs.hlsl`) writing heterogeneous multi-template draw arguments + GPU UAV counter buffer, with per-instance `Model` and `PrevModel` transforms for native indirect motion vectors.

## Lighting, Shadows & Global Illumination
- **Unbiased Pairwise-MIS ReSTIR DI (`RestirDiPass`):** Spatiotemporal Reservoir Resampling (Bitterli et al. 2020/2022) supporting up to **1,024 dynamic VPLs** (flickering brazier flames, explosions, thrusters, weapon flashes) with 16-candidate stratified RIS, Reverse-Z screen-space visibility rays, depth+normal-gated temporal reuse (`M <= 20`), and defensive pairwise-MIS spatial reuse (`K = 5`) — verified unbiased against analytic brute-force 64-light ground truth.
- **4-Split Texel-Snapped PSSM (`ShadowPass`):** `2048×2048 × 4` `Texture2DArray` cascaded directional sun shadows with 16-tap Vogel-disk PCF.
- **True Screen-Space Horizon-Scaling Contact Shadows (`ContactShadowPass`):** Perspective-correct screen-space UV raymarch (20 steps, zero per-step `Proj` multiplies, depth-proportional thickness/bias, shared blue-noise jitter) scaling automatically from **10 cm grass blades at 1 m** to **10 m buildings at 100+ m** with zero distance fadeout.
- **Async Compute GTAO (`GtaoPass`):** 4-slice × 4-step Jimenez Ground-Truth Ambient Occlusion + separable 7-tap depth-aware bilateral blur on `AsyncComputeQueue`.
- **16×16 Tiled Punctual Lights (`LightClusterPass`):** Compute frustum-culled point & spot lights (`PunctualLightGpu`).
- **Precomputed IBL (`IblResources`):** Diffuse irradiance + specular PMREM cubemaps + compute-baked `256×256` GGX BRDF LUT.

## Unified Per-Pixel Volumetrics & Physically Based Atmosphere
- **GPU-Baked Hillaire 2020 Atmosphere (`AtmospherePass`, `SkyPass`):** Compute-baked `Transmittance` (`256×64`), `MultiScattering` (`32×32`, exact energy-conserving isotropic re-scattering), and `SkyView` (`256×128`, non-linear quadratic horizon mapping + `WrapUClampV`) LUTs with `ClearSion`, `ClearDesert`, and `Sunset` presets.
- **Single Unified Per-Pixel Volumetric Marcher (`VolumetricPass`):** Configurable `Full | Half` march resolution (default `Half` + 3×3 depth-aware bilateral upsample with sky-match gate) running on `AsyncComputeQueue` with shared blue-noise jitter and exact zero clear-sky double-counting, integrating **four participating media in one loop**:
  1. **Sparse Brickmap Fire, Smoke, Dust & Plumes (`32×16×32` `R32_UInt` indirection + `512` pooled `8³` bricks with `6³` interior + 1-voxel apron):** O(1) `0xFFFFFFFF` empty-brick skip, 4-tap self-shadowing, and verbatim Rust to Dust shading (`Tri3D` golden-ratio vector curl, cone-width Gabor-LOD `triNoise3dLod`, SDF crevice carving, velvety charcoal `sootContour`, `coreGate` combustion, and tuned `blackbodyRamp`).
  2. **Analytic Height Fog & Aetheria Volumetric Nebula (`HeightFogParamsGpu`):** Unified descriptor covering exponential valley fog and Aetheria's 12-scalar nebula + optional 2D height/patch/tint maps + dual-phase flow `triNoise3d`.
  3. **Nubis Spherical-Shell Clouds (`128³` Perlin-Worley shape + `32³` Worley detail + `256²` wind-advected weather map):** Spherical-shell cumulus + cirrus + Beer-Powder lighting + Hillaire aerial perspective.
  4. **PSSM Godrays & Punctual Light Scatter:** Direct-sun-only PSSM visibility modulation preserving sky ambient scatter across the full near-field range.

## Anti-Aliasing, Post-Processing, UI & Audio
- **Per-Pixel Motion Vectors + Halton TAA + FidelityFX RCAS (`TaaPass`):** Jitter-free `R16G16_Float` velocity buffer (direct + indirect `PrevModel` + `w = 0` parallax-free sky reprojection), 16-sample Halton `(2,3)` projection jitter, closest-depth 3×3 velocity dilation, 5-tap Catmull-Rom history, YCoCg 3×3 variance clipping, Karis weighting, and RCAS sharpening.
- **HDR Bloom + ACES 2.0 (`PostPass`, `D3D12Aces2.hlsl`):** Half-res HDR bloom + Academy ACES 2.0 tonemapping.
- **Native Thing 2.1 GPU ABI v2 Overlay (`ThingOverlayPass`):** Verbatim HarfBuzz 15.2.0 GPU glyph rasterizer + delta `RGBA32I` atlas + frame-retired upload buffers for razor-sharp resolution-independent vector UI/HUD.
- **AquaSynth + WASAPI Audio (`Fensalir.Host`):** Native Faust DSP synthesis over WASAPI.

## In Queue (Next Parity Cuts)
- **Cut 8 — Verbatim RtD Terrain & Indirect Ground Cover:** `terrain_tile_bake` + `terrain_leadr_bake` (LEADR roughness filtering) + `terrain_surface` (CDLOD + battle scars/craters) and `ground_cover_cull` + `ground_cover_indirect_{vert,frag}` (alpha-mask + wind motion vectors).
- **Cut 9 — Stateless Environmental Particles & Stateful GPU Sparks/Microdebris:** `AmbientParticlePass` (camera-grid hashed rain, snow, ash, dust, and Aetheria stardust with optional roof/sky-visibility mask) + `GpuParticlePass` (burst sparks & Ymir fracture microdebris with depth/heightfield bounce).
