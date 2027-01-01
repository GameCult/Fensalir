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
- **Unbiased Pairwise-MIS ReSTIR DI + SVGF Spatiotemporal À-Trous Denoiser (`RestirDiPass`, `RestirDenoiserPass`):** Spatiotemporal Reservoir Resampling (Bitterli et al. 2020/2022) supporting up to **1,024 dynamic VPLs** (flickering brazier flames, explosions, thrusters, weapon flashes) with 16-candidate stratified RIS, Reverse-Z screen-space visibility rays, depth+normal-gated temporal reuse (`M <= 20`), and defensive pairwise-MIS spatial reuse (`K = 5`) — verified unbiased against analytic brute-force 64-light ground truth — followed by albedo-demodulated (`max(lerp(albedo, 1, metallic), 0.05)`) temporal variance accumulation (`HistoryLength <= 32`) and a 3-pass 5×5 B3-spline edge-stopping À-Trous filter (depth + normal + luminance-variance weights) for noise-free firelight with crisp albedo detail.
- **GPU Sky Visibility & Horizon Bake (`SkyVisibilityPass`):** Verbatim Rust to Dust `ScatterTile` heightfield scatter + `MaxMipDownsample` pyramid + 8-ray quadrant `HorizonBake` producing per-texel sky occlusion and roof heightmap for ambient/precipitation masking.
- **4-Split Texel-Snapped PSSM (`ShadowPass`):** `2048×2048 × 4` `Texture2DArray` cascaded directional sun shadows with 16-tap Vogel-disk PCF.
- **True Screen-Space Horizon-Scaling Contact Shadows (`ContactShadowPass`):** Perspective-correct screen-space UV raymarch (20 steps, zero per-step `Proj` multiplies, depth-proportional thickness/bias, shared blue-noise jitter) scaling automatically from **10 cm grass blades at 1 m** to **10 m buildings at 100+ m** with zero distance fadeout.
- **Async Compute GTAO (`GtaoPass`):** 4-slice × 4-step Jimenez Ground-Truth Ambient Occlusion + separable 7-tap depth-aware bilateral blur on `AsyncComputeQueue`.
- **16×16 Tiled Punctual Lights (`LightClusterPass`):** Compute frustum-culled point & spot lights (`PunctualLightGpu`).
- **Precomputed IBL (`IblResources`):** Diffuse irradiance + specular PMREM cubemaps + compute-baked `256×256` GGX BRDF LUT.

## Unified Per-Pixel Volumetrics & Physically Based Atmosphere
- **GPU-Baked Hillaire 2020 Atmosphere (`AtmospherePass`, `SkyPass`):** Compute-baked `Transmittance` (`256×64`), `MultiScattering` (`32×32`, exact energy-conserving isotropic re-scattering), and `SkyView` (`256×128`, non-linear quadratic horizon mapping + `WrapUClampV`) LUTs with `ClearSion`, `ClearDesert`, and `Sunset` presets.
- **Single Unified Per-Pixel Volumetric Marcher (`VolumetricPass`):** Configurable `Full | Half` march resolution running on `AsyncComputeQueue` with shared blue-noise jitter, `2×2` depth + log-luminance + per-verse bilateral upsample, temporal half-res fog/cloud stabilization (`VolumetricTemporal`), and **post-TAA 1:1 full-resolution brickmap fire resolve** (`VolumetricResolve`, zero TAA vertical smear, zero TAA history contamination, zero extra render targets), integrating **four participating media in one loop**:
  1. **3-Cascade Camera-Centered Multires Brickmap with Automatic LOD Demotion (`L0 = 0.5 m / L1 = 1.5 m / L2 = 8.0 m` → `32×16×32` Coarse Fallback):** Shared `512`-brick atlas (`6³` interior + 1-voxel apron) with 2-phase sparse `ExecuteIndirect` allocation, coarse-to-fine automatic LOD demotion (`L0 → L1 → L2 → Coarse`), and 25% smooth cascade border crossfades. Supports both verbatim Rust to Dust explosion/soot shading and real-time volumetric wood/brazier fire (`Flame = 6`) featuring **1D analytic pre-integrated `smoothstep` transfer functions** (*Engel, Kraus & Ertl 2001*), **piecewise-linear trapezoidal segment integration** (*Hillaire 2015/2016*), **harmonic radial lattice snapping** (zero brick-face phase aliasing), **3D-rotated 3-octave iterative `Tri3D` vector domain warping** (zero raw scalar noise on screen), decoupled intermediate optical depth, ACES 2.0-calibrated white-hot yellow → golden-amber → fiery orange-red ramp, and trailing warm smoke wisps (`1.40 ms` standalone / `9.64 ms` full Sponza ~104 FPS on GTX 1070).
  2. **Analytic Height Fog & Aetheria Volumetric Nebula (`HeightFogParamsGpu`):** Unified descriptor covering exponential valley fog and Aetheria's 12-scalar nebula + optional 2D height/patch/tint maps + dual-phase flow `triNoise3d`.
  3. **Nubis Spherical-Shell Clouds (`128³` Perlin-Worley shape + `32³` Worley detail + `256²` wind-advected weather map):** Spherical-shell cumulus + cirrus + Beer-Powder lighting + Hillaire aerial perspective.
  4. **PSSM Godrays & Punctual Light Scatter:** Direct-sun-only PSSM visibility modulation preserving sky ambient scatter across the full near-field range.

## Anti-Aliasing, Post-Processing, UI & Audio
- **Per-Pixel Motion Vectors + Halton TAA + FidelityFX RCAS (`TaaPass`):** Jitter-free `R16G16_Float` velocity buffer (direct + indirect `PrevModel` + `w = 0` parallax-free sky reprojection), 16-sample Halton `(2,3)` projection jitter, closest-depth 3×3 velocity dilation, 5-tap Catmull-Rom history, YCoCg 3×3 variance clipping, Karis weighting, and RCAS sharpening.
- **HDR Bloom + ACES 2.0 (`PostPass`, `D3D12Aces2.hlsl`):** Half-res HDR bloom + Academy ACES 2.0 tonemapping.
- **Native Thing 2.1 GPU ABI v2 Overlay (`ThingOverlayPass`):** Verbatim HarfBuzz 15.2.0 GPU glyph rasterizer + delta `RGBA32I` atlas + frame-retired upload buffers for razor-sharp resolution-independent vector UI/HUD.
- **AquaSynth + WASAPI Audio (`Fensalir.Host`):** Native Faust DSP synthesis over WASAPI.

## Terrain & GPU-Culled Indirect Ground Cover (Verbatim Rust to Dust Port)
- **CDLOD + LEADR + Dynamic Battle-Scar Terrain (`TerrainPass`):**
  - `TerrainTileBake.cs.hlsl`: GPU compute baking all 10 RtD brush kinds (`DuneRidge`, `Mesa`, `SalvagePad`, `Road`, `Crater` with ray-modulated ejecta rim, `Track`, `Scorch`, `Rubble`, `GradedTrack`, `Ramp`) with Porter-Duff albedo blending (`388×388` `RGBA16F` + `RGBA8`).
  - `TerrainLeadrBake.cs.hlsl`: GPU compute LEADR slope-moment pyramid (`RG16F` `m1` + `RGBA16F` `m2`) with strict PSD covariance guard across the full mip chain.
  - `TerrainSurface.{vs,ps}.hlsl`: CDLOD geomorph, 2:1 edge-snap, LEADR roughness broadening & AO, biplanar rock/turf/sand/snow splat, Reverse-Z depth prepass, and 4-RT G-Buffer MRT with 4-split PSSM + IBL + GTAO + screen-space contact shadows.
- **GPU-Culled Indirect Ground Cover (`GroundCoverPass`):**
  - `GroundCoverCull.cs.hlsl`: 3-ring GPU `ExecuteIndirect` culling (Ring 1 grass/tussocks, Ring 2+3 shrubs, Ring 1 scree rocks; up to `139,264` instances), Reverse-Z 6-plane frustum culling, automatic crater/scorch exclusion, and `ecoPatch` clustering.
  - `GroundCover.{vs,ps}.hlsl`: Native **previous-frame two-sine wind-sway motion vectors** in `VelocityTarget`, `ALPHA_MODE_MASK` depth prepass + cutout, XZ-only `SV_IsFrontFace` double-sided normal flip (`n.y >= 0.14`), backlit chlorophyll SSS, 4-split PSSM, and 4-RT G-Buffer MRT.

- **POM Projected Decals (`DecalPass`):** Verbatim Rust to Dust 6-step linear Parallax Occlusion Mapping + secant refinement over a 4×4 decal atlas (craters, scorch, treads, combat heat-glow tiles `12..14`) with per-frame-slot `BeginFrame`/`BaseInstance` multi-atlas batching.
- **Trees, Hemi-Octahedral Impostors & Cloth Flags (`FoliageAndClothPass`):** Verbatim Rust to Dust `TreeBark` (5 Alpine species), `TreeLeaves` (flutter + backlit SSS), 3-frame hemi-octahedral `TreeImpostor`, and `FlagCloth` (procedural Valais 13-star & Sion 2-star cloth sway), all writing native previous-frame wind/cloth motion vectors into the 4-RT G-Buffer MRT with per-slot `BeginFrame`/`ParamsIndex`/`BaseInstance` multi-draw safety.

## Environmental & GPU-Driven Particles (Verbatim Aetheria + Rust to Dust Port)
- **Stateless Environmental Particles (`AmbientParticlePass`):** Camera-snapped scrolling 3D grid using Aetheria's verbatim Wang hash + Xorshift32, `parabola(lifetime, 2)` sizing, and `Tri3D` flow advection + RtD's velocity-aligned rain streaks, fluttering snow billboards, ash/dust modes, and **top-down roof heightmap occlusion gating** (keeps interiors & arches dry). Zero persistent state, zero popping at any speed.
- **Stateful GPU Sparks & Microdebris (`GpuParticlePass`):** Verbatim RtD `VelocitySpark`, `BuoyantEmber`, `DustMote`, and `MuzzleStarburst` simulated in SM 6.6 compute (`aetheriaCurl`, drag, gravity/buoyancy, floor bounce), ring-buffered spawns, GPU atomic alive-compaction, and `ExecuteIndirect` 45° kite velocity-stretched molten streaks.

## Interactive Showcase
- **Live Interactive Sponza Showcase (`Fensalir.Host --sponza`):** Full-pipeline windowed viewer (WASD/QE + RMB/Arrow fly-cam, Twilight/Noon toggle, denoised ReSTIR DI / Volumetrics / Half-Full toggles, live Thing 2.1 FPS HUD, `IsIconic` minimize guard, live resize).
