using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Single SM 6.6 bindless unified per-pixel volumetric raymarcher (Cut 6c — replaces froxels).
/// Integrates:
/// 1. Analytic height fog / Aetheria nebula (<see cref="HeightFogParamsGpu"/>)
/// 2. Sparse 32x16x32 brickmap emitters with 6^3 interior + 1-voxel apron in a 64^3 atlas and per-pixel curl wisps
/// 3. Nubis spherical-shell clouds + cirrus (128^3 shape + 32^3 detail + 256^2 weather map)
/// 4. Hillaire 2020 aerial perspective (reading <see cref="AtmospherePass"/> LUTs) with zero clear-sky double-counting.
/// Supports <see cref="VolumetricMarchScale.Full"/> and <see cref="VolumetricMarchScale.Half"/> (default) with
/// 3x3 depth-aware bilateral upsampling. All cross-queue resources are created in and always restored to
/// <see cref="ResourceStates.Common"/>.
/// </summary>
public sealed unsafe class VolumetricPass : IDisposable
{
    public const float DefaultZNear = 0.25f;
    public const float DefaultZFar = 500.0f;
    public const float MaxZFar = 4000.0f;

    internal static float ValidateAndClampZFar(float zFar)
    {
        if (!float.IsFinite(zFar) || zFar <= DefaultZNear)
        {
            throw new ArgumentOutOfRangeException(nameof(zFar), zFar, $"zFar must be finite and greater than {DefaultZNear}.");
        }

        return Math.Clamp(zFar, DefaultZNear + 1.0f, MaxZFar);
    }

    public const uint ShapeNoiseDim = 128;
    public const uint DetailNoiseDim = 32;
    public const uint WeatherMapDim = 256;

    private readonly ID3D12Device device;
    private readonly BindlessHeap bindless;
    private readonly int frameCount;
    private readonly int maxEmitters;
    private readonly BlueNoiseResource? ownedBlueNoise;
    private readonly BlueNoiseResource blueNoise;

    private readonly ID3D12PipelineState? cloudNoisePso;
    private readonly ID3D12PipelineState? weatherMapPso;
    private readonly ID3D12PipelineState? clearIndirectionPso;
    private readonly ID3D12PipelineState? allocateBricksPso;
    private readonly ID3D12PipelineState? fillAllocatedBricksPso;
    private readonly ID3D12PipelineState? fluidMarchPso;
    private readonly ID3D12PipelineState? marchNoBricksPso;
    private readonly byte[] marchBricksBytecode;
    private readonly Lock marchBricksPsoLock = new();
    private volatile ID3D12PipelineState? marchBricksPso;
    private readonly ID3D12PipelineState? temporalPso;
    private readonly ID3D12PipelineState? resolveNoBricksPso;
    private readonly byte[] resolveBricksBytecode;
    private readonly Lock resolveBricksPsoLock = new();
    private volatile ID3D12PipelineState? resolveBricksPso;
    private readonly ID3D12CommandSignature? dispatchIndirectSig;

    private BindlessSampler clampSampler = BindlessSampler.Invalid;
    private BindlessSampler wrapSampler = BindlessSampler.Invalid;

    // Cloud noise & weather resources
    private D3D12TrackedResource? shapeNoiseTex;
    private BindlessSrv shapeNoiseSrv = BindlessSrv.Invalid;
    private BindlessUav shapeNoiseUav = BindlessUav.Invalid;

    private D3D12TrackedResource? detailNoiseTex;
    private BindlessSrv detailNoiseSrv = BindlessSrv.Invalid;
    private BindlessUav detailNoiseUav = BindlessUav.Invalid;

    private D3D12TrackedResource? weatherMapTex;
    private BindlessSrv weatherMapSrv = BindlessSrv.Invalid;
    private BindlessUav weatherMapUav = BindlessUav.Invalid;

    // 3-cascade nested sparse brickmap (L0 fine, L1 mid, L2 far) + coarse fallback (Common)
    private readonly D3D12TrackedResource?[] indirectionGrids = new D3D12TrackedResource?[VolumetricBrickmapConfig.CascadeCount];
    private readonly BindlessSrv[] indirectionSrvs = new BindlessSrv[VolumetricBrickmapConfig.CascadeCount];
    private readonly BindlessUav[] indirectionUavs = new BindlessUav[VolumetricBrickmapConfig.CascadeCount];

    private D3D12TrackedResource? coarseDensityTex;
    private BindlessSrv coarseDensitySrv = BindlessSrv.Invalid;
    private BindlessUav coarseDensityUav = BindlessUav.Invalid;

    private D3D12TrackedResource? coarseColorTex;
    private BindlessSrv coarseColorSrv = BindlessSrv.Invalid;
    private BindlessUav coarseColorUav = BindlessUav.Invalid;

    private D3D12TrackedResource? brickDensityAtlas;
    private BindlessSrv brickDensitySrv = BindlessSrv.Invalid;
    private BindlessUav brickDensityUav = BindlessUav.Invalid;

    private D3D12TrackedResource? brickColorAtlas;
    private BindlessSrv brickColorSrv = BindlessSrv.Invalid;
    private BindlessUav brickColorUav = BindlessUav.Invalid;

    private D3D12TrackedResource? brickAllocCounter;
    private BindlessSrv brickAllocSrv = BindlessSrv.Invalid;
    private BindlessUav brickAllocUav = BindlessUav.Invalid;
    private readonly ID3D12Resource? zeroCounterUpload;

    private D3D12TrackedResource? brickAllocList;
    private BindlessUav brickAllocListUav = BindlessUav.Invalid;

    private D3D12TrackedResource? brickIndirectArgs;
    private BindlessUav brickIndirectArgsUav = BindlessUav.Invalid;
    private readonly ID3D12Resource? zeroIndirectArgsUpload;

    // Lightweight screen-proportional per-pixel raymarch output + double-buffered temporal AA history & linear viewZ depth
    private D3D12TrackedResource? fluidScatterTex;
    private BindlessSrv fluidScatterSrv = BindlessSrv.Invalid;
    private BindlessUav fluidScatterUav = BindlessUav.Invalid;

    private D3D12TrackedResource? fluidSpanTex;
    private BindlessSrv fluidSpanSrv = BindlessSrv.Invalid;
    private BindlessUav fluidSpanUav = BindlessUav.Invalid;

    private D3D12TrackedResource? marchResultTex;
    private BindlessSrv marchResultSrv = BindlessSrv.Invalid;
    private BindlessUav marchResultUav = BindlessUav.Invalid;

    private readonly D3D12TrackedResource?[] marchHistoryTex = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] marchHistorySrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] marchHistoryUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private readonly D3D12TrackedResource?[] marchDepthTex = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] marchDepthSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] marchDepthUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private readonly int[] resolvedSlotPerFrame;
    private readonly int[] emitterCountPerFrame;
    private int historyWriteIndex;
    private bool hasMarchHistory;

    // Per-frame upload buffers
    private readonly ID3D12Resource?[] paramsBuffers;
    private readonly BindlessSrv[] paramsSrvs;
    private readonly ID3D12Resource?[] emitterBuffers;
    private readonly BindlessSrv[] emitterSrvs;

    private bool cloudNoiseBaked;
    private volatile bool disposed;

    public VolumetricPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint viewportWidth,
        uint viewportHeight,
        VolumetricMarchScale marchScale = VolumetricMarchScale.Half,
        BlueNoiseResource? sharedBlueNoise = null,
        int maxEmitters = 128,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEmitters, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 1);

        ViewportWidth = Math.Max(1u, viewportWidth);
        ViewportHeight = Math.Max(1u, viewportHeight);
        MarchScale = marchScale;
        var div = (uint)marchScale;
        MarchWidth = (ViewportWidth + div - 1u) / div;
        MarchHeight = (ViewportHeight + div - 1u) / div;

        this.maxEmitters = maxEmitters;
        this.frameCount = frameCount;
        device = fensalirDevice.Device;

        paramsBuffers = new ID3D12Resource?[frameCount];
        paramsSrvs = new BindlessSrv[frameCount];
        emitterBuffers = new ID3D12Resource?[frameCount];
        emitterSrvs = new BindlessSrv[frameCount];
        resolvedSlotPerFrame = new int[frameCount];
        emitterCountPerFrame = new int[frameCount];
        Array.Fill(paramsSrvs, BindlessSrv.Invalid);
        Array.Fill(emitterSrvs, BindlessSrv.Invalid);
        Array.Fill(indirectionSrvs, BindlessSrv.Invalid);
        Array.Fill(indirectionUavs, BindlessUav.Invalid);

        try
        {
            var device = this.device;

            if (sharedBlueNoise is not null)
            {
                blueNoise = sharedBlueNoise;
            }
            else
            {
                ownedBlueNoise = new BlueNoiseResource(fensalirDevice, bindless);
                blueNoise = ownedBlueNoise;
            }

            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            cloudNoisePso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "CloudNoiseBake.cs.hlsl"), "main", "Fensalir.CloudNoisePso");
            weatherMapPso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "CloudWeatherMap.cs.hlsl"), "main", "Fensalir.CloudWeatherPso");
            clearIndirectionPso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "BrickmapInject.cs.hlsl"), "ClearIndirection", "Fensalir.BrickClearPso");
            allocateBricksPso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "BrickmapInject.cs.hlsl"), "AllocateBricks", "Fensalir.BrickAllocatePso");
            fillAllocatedBricksPso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "BrickmapInject.cs.hlsl"), "FillAllocatedBricks", "Fensalir.BrickFillPso");
            fluidMarchPso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "VolumetricFluidMarch.cs.hlsl"), "main", "Fensalir.VolumetricFluidMarchPso");
            var marchShaderPath = Path.Combine(shaderDir, "VolumetricMarch.cs.hlsl");
            marchNoBricksPso = CreateComputePso(device, compiler, marchShaderPath, "main", "Fensalir.VolumetricMarchNoBricksPso", ["VOL_ENABLE_BRICKS=0"]);
            marchBricksBytecode = compiler.LoadOrCompile(
                marchShaderPath, "main", DxcShaderCompiler.DefaultComputeProfile, defines: ["VOL_ENABLE_BRICKS=1"]).ToArray();
            temporalPso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "VolumetricTemporal.cs.hlsl"), "main", "Fensalir.VolumetricTemporalPso");
            var resolveShaderPath = Path.Combine(shaderDir, "VolumetricResolve.cs.hlsl");
            resolveNoBricksPso = CreateComputePso(device, compiler, resolveShaderPath, "main", "Fensalir.VolumetricResolveNoBricksPso", ["VOL_ENABLE_BRICKS=0"]);
            resolveBricksBytecode = compiler.LoadOrCompile(
                resolveShaderPath, "main", DxcShaderCompiler.DefaultComputeProfile, defines: ["VOL_ENABLE_BRICKS=1"]).ToArray();

            var indirectArgDesc = new IndirectArgumentDescription { Type = IndirectArgumentType.Dispatch };
            dispatchIndirectSig = device.CreateCommandSignature<ID3D12CommandSignature>(new CommandSignatureDescription(12, new[] { indirectArgDesc }), null);
            dispatchIndirectSig.Name = "Fensalir.BrickDispatchIndirectSig";

            clampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);
            wrapSampler = bindless.AllocateSampler(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Wrap,
                AddressV = TextureAddressMode.Wrap,
                AddressW = TextureAddressMode.Wrap,
                MinLOD = 0,
                MaxLOD = float.MaxValue,
            });

            // Cloud noise & weather textures (Common)
            (shapeNoiseTex, shapeNoiseSrv, shapeNoiseUav) = CreateTex3D(
                device, Format.R8G8B8A8_UNorm, ShapeNoiseDim, ShapeNoiseDim, ShapeNoiseDim, "Fensalir.CloudShapeNoise3D");
            (detailNoiseTex, detailNoiseSrv, detailNoiseUav) = CreateTex3D(
                device, Format.R8G8B8A8_UNorm, DetailNoiseDim, DetailNoiseDim, DetailNoiseDim, "Fensalir.CloudDetailNoise3D");
            (weatherMapTex, weatherMapSrv, weatherMapUav) = CreateTex2D(
                device, Format.R8G8B8A8_UNorm, WeatherMapDim, WeatherMapDim, "Fensalir.CloudWeatherMap2D");

            // 3-cascade sparse brickmap indirection grids + coarse fallback volume (Common)
            for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
            {
                (indirectionGrids[c], indirectionSrvs[c], indirectionUavs[c]) = CreateTex3D(
                    device, Format.R32_UInt,
                    VolumetricBrickmapConfig.GridX,
                    VolumetricBrickmapConfig.GridY,
                    VolumetricBrickmapConfig.GridZ,
                    $"Fensalir.BrickIndirectionGrid_L{c}");
            }
            (coarseDensityTex, coarseDensitySrv, coarseDensityUav) = CreateTex3D(
                device, Format.R16G16B16A16_Float,
                VolumetricBrickmapConfig.GridX,
                VolumetricBrickmapConfig.GridY,
                VolumetricBrickmapConfig.GridZ,
                "Fensalir.BrickCoarseDensity");
            (coarseColorTex, coarseColorSrv, coarseColorUav) = CreateTex3D(
                device, Format.R8G8B8A8_UNorm,
                VolumetricBrickmapConfig.GridX,
                VolumetricBrickmapConfig.GridY,
                VolumetricBrickmapConfig.GridZ,
                "Fensalir.BrickCoarseColor");
            (brickDensityAtlas, brickDensitySrv, brickDensityUav) = CreateTex3D(
                device, Format.R16G16B16A16_Float,
                VolumetricBrickmapConfig.AtlasDim,
                VolumetricBrickmapConfig.AtlasDim,
                VolumetricBrickmapConfig.AtlasDim,
                "Fensalir.BrickDensityAtlas");
            (brickColorAtlas, brickColorSrv, brickColorUav) = CreateTex3D(
                device, Format.R8G8B8A8_UNorm,
                VolumetricBrickmapConfig.AtlasDim,
                VolumetricBrickmapConfig.AtlasDim,
                VolumetricBrickmapConfig.AtlasDim,
                "Fensalir.BrickColorAtlas");

            // Brick allocation counter (4-byte RAW buffer)
            var counterRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(4, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            counterRes.Name = "Fensalir.BrickAllocCounter";
            brickAllocCounter = new D3D12TrackedResource(counterRes, ResourceStates.Common, "Fensalir.BrickAllocCounter");
            brickAllocSrv = bindless.AllocateSrv(counterRes, new ShaderResourceViewDescription
            {
                Format = Format.R32_Typeless,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = 1,
                    Flags = BufferShaderResourceViewFlags.Raw,
                },
            });
            brickAllocUav = bindless.AllocateUav(counterRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.R32_Typeless,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView
                {
                    FirstElement = 0,
                    NumElements = 1,
                    Flags = BufferUnorderedAccessViewFlags.Raw,
                },
            });

            zeroCounterUpload = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(4),
                ResourceStates.GenericRead);
            zeroCounterUpload.Name = "Fensalir.BrickAllocZeroUpload";
            void* zeroMapped = null;
            zeroCounterUpload.Map(0, null, &zeroMapped);
            *(uint*)zeroMapped = 0u;
            zeroCounterUpload.Unmap(0);

            // Sparse 2-phase brick allocation list (512 * uint2 = 4096 bytes)
            const uint allocListStride = 8u;
            var allocListRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(allocListStride * VolumetricBrickmapConfig.MaxBricks, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            allocListRes.Name = "Fensalir.BrickAllocList";
            brickAllocList = new D3D12TrackedResource(allocListRes, ResourceStates.Common, "Fensalir.BrickAllocList");
            brickAllocListUav = bindless.AllocateUav(allocListRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView
                {
                    FirstElement = 0,
                    NumElements = VolumetricBrickmapConfig.MaxBricks,
                    StructureByteStride = allocListStride,
                },
            });

            // Indirect dispatch arguments buffer (12 bytes: ThreadGroupCountX, Y, Z)
            var indirectRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(12, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            indirectRes.Name = "Fensalir.BrickIndirectArgs";
            brickIndirectArgs = new D3D12TrackedResource(indirectRes, ResourceStates.Common, "Fensalir.BrickIndirectArgs");
            brickIndirectArgsUav = bindless.AllocateUav(indirectRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.R32_Typeless,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView
                {
                    FirstElement = 0,
                    NumElements = 3,
                    Flags = BufferUnorderedAccessViewFlags.Raw,
                },
            });

            zeroIndirectArgsUpload = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(12),
                ResourceStates.GenericRead);
            zeroIndirectArgsUpload.Name = "Fensalir.BrickIndirectArgsZeroUpload";
            void* zeroIndMapped = null;
            zeroIndirectArgsUpload.Map(0, null, &zeroIndMapped);
            var zeroIndPtr = (uint*)zeroIndMapped;
            zeroIndPtr[0] = 0u;
            zeroIndPtr[1] = 1u;
            zeroIndPtr[2] = 1u;
            zeroIndirectArgsUpload.Unmap(0);

            // Screen-proportional per-pixel raymarch output + double-buffered temporal AA history & linear viewZ depth (Common)
            (fluidScatterTex, fluidScatterSrv, fluidScatterUav) = CreateTex2D(
                device, Format.R16G16B16A16_Float, MarchWidth, MarchHeight, "Fensalir.VolumetricFluidScatter");
            (fluidSpanTex, fluidSpanSrv, fluidSpanUav) = CreateTex2D(
                device, Format.R32_Float, MarchWidth, MarchHeight, "Fensalir.VolumetricFluidSpan");
            (marchResultTex, marchResultSrv, marchResultUav) = CreateTex2D(
                device, Format.R16G16B16A16_Float, MarchWidth, MarchHeight, "Fensalir.VolumetricMarchResult");
            for (var h = 0; h < 2; h++)
            {
                (marchHistoryTex[h], marchHistorySrvs[h], marchHistoryUavs[h]) = CreateTex2D(
                    device, Format.R16G16B16A16_Float, MarchWidth, MarchHeight, $"Fensalir.VolumetricMarchHistory[{h}]");
                (marchDepthTex[h], marchDepthSrvs[h], marchDepthUavs[h]) = CreateTex2D(
                    device, Format.R32_Float, MarchWidth, MarchHeight, $"Fensalir.VolumetricMarchDepth[{h}]");
            }

            // Per-frame upload buffers
            var paramsStride = (ulong)Unsafe.SizeOf<VolumetricFrameParamsGpu>();
            var emitterStride = (ulong)Unsafe.SizeOf<VolumetricEmitterGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var pBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(paramsStride),
                    ResourceStates.GenericRead);
                pBuf.Name = $"Fensalir.VolumetricParams[{i}]";
                paramsBuffers[i] = pBuf;
                paramsSrvs[i] = bindless.AllocateSrv(pBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = 1,
                        StructureByteStride = (uint)paramsStride,
                    },
                });

                var eBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(emitterStride * (ulong)maxEmitters),
                    ResourceStates.GenericRead);
                eBuf.Name = $"Fensalir.VolumetricEmitters[{i}]";
                emitterBuffers[i] = eBuf;
                emitterSrvs[i] = bindless.AllocateSrv(eBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = (uint)maxEmitters,
                        StructureByteStride = (uint)emitterStride,
                    },
                });
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public uint ViewportWidth { get; }
    public uint ViewportHeight { get; }
    public uint MarchWidth { get; }
    public uint MarchHeight { get; }
    public VolumetricMarchScale MarchScale { get; }
    public BlueNoiseResource BlueNoise => blueNoise;
    public D3D12TrackedResource IndirectionGrid => indirectionGrids[1]!;
    public D3D12TrackedResource GetIndirectionGrid(int cascade) => indirectionGrids[cascade]!;
    public D3D12TrackedResource CoarseDensityTex => coarseDensityTex!;
    public D3D12TrackedResource CoarseColorTex => coarseColorTex!;
    public D3D12TrackedResource BrickAllocCounter => brickAllocCounter!;
    public BindlessSrv ShapeNoiseSrv => shapeNoiseSrv;
    public BindlessSrv DetailNoiseSrv => detailNoiseSrv;
    public BindlessSrv WeatherMapSrv => weatherMapSrv;

    /// <summary>Invalidates temporal AA history (call after hard camera cuts or lighting mode switches).</summary>
    public void ResetHistory() => hasMarchHistory = false;

    /// <summary>
    /// Runs cloud noise bake (once), weather map update, sparse brickmap clear + emitter injection,
    /// and the unified per-pixel volumetric raymarcher (<c>VolumetricMarch.cs.hlsl</c>).
    /// Can run on either <see cref="AsyncComputeQueue"/> or Direct queue.
    /// Restores all cross-queue resources to <see cref="ResourceStates.Common"/>.
    /// </summary>
    public void RecordAsyncCompute(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        BindlessSrv frameCameraSrv,
        BindlessSrv depthSrv,
        AtmospherePass atmospherePass,
        HeightFogParamsGpu heightFog,
        CloudParamsGpu clouds,
        ReadOnlySpan<VolumetricEmitterGpu> emitters,
        Vector3 sunDir,
        float sunIntensity,
        Vector3? sunColor = null,
        VolumetricBrickmapConfig? brickmapConfig = null,
        BindlessSrv? shadowDataSrv = null,
        BindlessSrv? lightBufferSrv = null,
        uint lightCount = 0,
        uint frameIndex = 0,
        float timeSeconds = 0f,
        Vector3? cameraPos = null,
        SparseFluidPass? fluidPass = null,
        float zFar = DefaultZFar)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(atmospherePass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        var clampedZFar = ValidateAndClampZFar(zFar);

        var cfg = brickmapConfig ?? VolumetricBrickmapConfig.Default;
        var emitterCount = Math.Min(emitters.Length, maxEmitters);
        var cloudsEnabled = clouds.Enabled != 0u;

        // Wire internal noise/weather SRVs into cloud params only when clouds are enabled.
        clouds.ShapeNoiseSrv = cloudsEnabled ? shapeNoiseSrv.Index : BindlessSrv.InvalidIndex;
        clouds.DetailNoiseSrv = cloudsEnabled ? detailNoiseSrv.Index : BindlessSrv.InvalidIndex;
        clouds.WeatherMapSrv = cloudsEnabled ? weatherMapSrv.Index : BindlessSrv.InvalidIndex;

        // Compute tight world-space bounding box enclosing all active emitters for empty-space ray skipping.
        var hasActiveBounds = false;
        var activeMin = new Vector3(float.MaxValue);
        var activeMax = new Vector3(float.MinValue);
        for (var i = 0; i < emitterCount; i++)
        {
            ref readonly var e = ref emitters[i];
            if (e.Density <= 1e-5f)
            {
                continue;
            }
            var maxR = MathF.Max(e.RadiusA, e.RadiusB);
            var pad = MathF.Max(maxR * 2.2f, 0.64f);
            var eMin = Vector3.Min(e.PosA, e.PosB) - new Vector3(pad);
            var eMax = Vector3.Max(e.PosA, e.PosB) + new Vector3(pad);
            activeMin = Vector3.Min(activeMin, eMin);
            activeMax = Vector3.Max(activeMax, eMax);
            hasActiveBounds = true;
        }
        if (!hasActiveBounds)
        {
            activeMin = Vector3.One;
            activeMax = -Vector3.One;
        }

        var currHistory = historyWriteIndex;
        var prevHistory = 1 - currHistory;
        var useHistory = hasMarchHistory;
        var hasFluid = fluidPass is not null && fluidPass.ActiveBrickCount > 0u;

        var frameParams = new VolumetricFrameParamsGpu
        {
            HeightFog = heightFog,
            Clouds = clouds,
            Atmosphere = atmospherePass.Params,
            CascadeOriginSize0 = cfg.GetCascadeOriginSize(0, cameraPos),
            CascadeOriginSize1 = cfg.GetCascadeOriginSize(1, cameraPos),
            CascadeOriginSize2 = cfg.GetCascadeOriginSize(2, cameraPos),
            IndirectionSrv0 = indirectionSrvs[0].Index,
            IndirectionSrv1 = indirectionSrvs[1].Index,
            IndirectionSrv2 = indirectionSrvs[2].Index,
            BrickEnabled = emitterCount > 0 ? 1u : 0u,
            IndirectionUav0 = indirectionUavs[0].Index,
            IndirectionUav1 = indirectionUavs[1].Index,
            IndirectionUav2 = indirectionUavs[2].Index,
            BrickAllocUav = brickAllocUav.Index,
            BrickDensitySrv = brickDensitySrv.Index,
            BrickColorSrv = brickColorSrv.Index,
            BrickDensityUav = brickDensityUav.Index,
            BrickColorUav = brickColorUav.Index,
            CoarseDensitySrv = coarseDensitySrv.Index,
            CoarseColorSrv = coarseColorSrv.Index,
            CoarseDensityUav = coarseDensityUav.Index,
            CoarseColorUav = coarseColorUav.Index,
            MarchWidth = MarchWidth,
            MarchHeight = MarchHeight,
            MarchScale = (uint)MarchScale,
            WrapSamplerIdx = wrapSampler.Index,
            ZNear = DefaultZNear,
            ZFar = clampedZFar,
            BlueNoiseSrv = blueNoise.SrvIndex,
            MarchResultUav = marchResultUav.Index,
            MarchResultSrv = marchResultSrv.Index,
            MarchDepthUav = marchDepthUavs[currHistory].Index,
            MarchDepthSrv = marchDepthSrvs[currHistory].Index,
            DepthSrv = depthSrv.Index,
            LightCount = lightCount,
            ViewportWidth = ViewportWidth,
            ViewportHeight = ViewportHeight,
            FrameIndex = frameIndex,
            ClampSamplerIdx = clampSampler.Index,
            EmitterCount = (uint)emitterCount,
            BrickAllocListUav = brickAllocListUav.Index,
            BrickIndirectArgsUav = brickIndirectArgsUav.Index,
            SunDir = Vector3.Normalize(sunDir),
            SunIntensity = sunIntensity,
            SunColor = sunColor ?? new Vector3(1.0f, 0.97f, 0.92f),
            TimeSeconds = timeSeconds,
            ActiveBoundsMin = new Vector4(activeMin, 0f),
            ActiveBoundsMax = new Vector4(activeMax, 0f),
            BrickAllocSrv = brickAllocSrv.Index,
            MarchHistorySrv = marchHistorySrvs[prevHistory].Index,
            MarchHistoryUav = marchHistoryUavs[currHistory].Index,
            PrevMarchDepthSrv = marchDepthSrvs[prevHistory].Index,
            HasMarchHistory = useHistory ? 1u : 0u,
            ResolvedMarchSrv = marchHistorySrvs[currHistory].Index,
            ShadowDataSrv = shadowDataSrv?.Index ?? BindlessSrv.Invalid.Index,
            LightBufferSrv = lightBufferSrv?.Index ?? BindlessSrv.Invalid.Index,
            FluidScatterSrv = hasFluid ? fluidScatterSrv.Index : BindlessSrv.InvalidIndex,
            FluidSpanSrv = hasFluid ? fluidSpanSrv.Index : BindlessSrv.InvalidIndex,
            FluidPad0 = BindlessSrv.InvalidIndex,
            FluidPad1 = BindlessSrv.InvalidIndex,
        };

        void* pMapped = null;
        paramsBuffers[frameSlotIndex]!.Map(0, null, &pMapped);
        *(VolumetricFrameParamsGpu*)pMapped = frameParams;
        paramsBuffers[frameSlotIndex]!.Unmap(0);

        if (emitterCount > 0)
        {
            void* eMapped = null;
            emitterBuffers[frameSlotIndex]!.Map(0, null, &eMapped);
            fixed (VolumetricEmitterGpu* src = emitters)
            {
                Buffer.MemoryCopy(
                    src,
                    eMapped,
                    (long)(maxEmitters * Unsafe.SizeOf<VolumetricEmitterGpu>()),
                    (long)(emitterCount * Unsafe.SizeOf<VolumetricEmitterGpu>()));
            }
            emitterBuffers[frameSlotIndex]!.Unmap(0);
        }

        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);

        // 1. Bake 128^3 shape + 32^3 detail noise once when clouds are enabled
        if (cloudsEnabled && !cloudNoiseBaked)
        {
            shapeNoiseTex!.Transition(commandList, ResourceStates.UnorderedAccess);
            commandList.SetPipelineState(cloudNoisePso!);
            var rcShape = new FourUints { A = 0u, B = ShapeNoiseDim, C = shapeNoiseUav.Index, D = 0u };
            commandList.SetComputeRoot32BitConstants(0, 4, &rcShape, 0);
            commandList.Dispatch((ShapeNoiseDim + 3u) / 4u, (ShapeNoiseDim + 3u) / 4u, (ShapeNoiseDim + 3u) / 4u);
            shapeNoiseTex.Transition(commandList, ResourceStates.Common);

            detailNoiseTex!.Transition(commandList, ResourceStates.UnorderedAccess);
            var rcDetail = new FourUints { A = 1u, B = DetailNoiseDim, C = detailNoiseUav.Index, D = 0u };
            commandList.SetComputeRoot32BitConstants(0, 4, &rcDetail, 0);
            commandList.Dispatch((DetailNoiseDim + 3u) / 4u, (DetailNoiseDim + 3u) / 4u, (DetailNoiseDim + 3u) / 4u);
            detailNoiseTex.Transition(commandList, ResourceStates.Common);

            cloudNoiseBaked = true;
        }

        var paramsSrvIdx = paramsSrvs[frameSlotIndex].Index;

        // 2. Update 256^2 weather map
        if (cloudsEnabled)
        {
            weatherMapTex!.Transition(commandList, ResourceStates.UnorderedAccess);
            commandList.SetPipelineState(weatherMapPso!);
            var rcWeather = new TwoUints { A = paramsSrvIdx, B = weatherMapUav.Index };
            commandList.SetComputeRoot32BitConstants(0, 2, &rcWeather, 0);
            commandList.Dispatch((WeatherMapDim + 7u) / 8u, (WeatherMapDim + 7u) / 8u, 1);
            weatherMapTex.Transition(commandList, ResourceStates.Common);
        }

        // 3. Clear 3-cascade brickmap indirection, coarse fallback & counters + 2-phase sparse injection
        brickAllocCounter!.Transition(commandList, ResourceStates.CopyDest);
        brickIndirectArgs!.Transition(commandList, ResourceStates.CopyDest);
        commandList.CopyBufferRegion(brickAllocCounter.Resource, 0, zeroCounterUpload!, 0, 4);
        commandList.CopyBufferRegion(brickIndirectArgs.Resource, 0, zeroIndirectArgsUpload!, 0, 12);
        brickAllocCounter.Transition(commandList, ResourceStates.UnorderedAccess);
        brickIndirectArgs.Transition(commandList, ResourceStates.UnorderedAccess);

        for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
        {
            indirectionGrids[c]!.Transition(commandList, ResourceStates.UnorderedAccess);
        }
        coarseDensityTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        coarseColorTex!.Transition(commandList, ResourceStates.UnorderedAccess);

        commandList.SetPipelineState(clearIndirectionPso!);
        var rcBrick = new FourUints
        {
            A = paramsSrvIdx,
            B = emitterSrvs[frameSlotIndex].Index,
            C = (uint)emitterCount,
            D = 0u,
        };
        commandList.SetComputeRoot32BitConstants(0, 4, &rcBrick, 0);
        commandList.Dispatch(
            (VolumetricBrickmapConfig.GridX + 3u) / 4u,
            (VolumetricBrickmapConfig.GridY + 3u) / 4u,
            (VolumetricBrickmapConfig.GridZ + 3u) / 4u);

        for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
        {
            commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(indirectionGrids[c]!.Resource)));
        }
        commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(coarseDensityTex.Resource)));
        commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(coarseColorTex.Resource)));

        if (emitterCount > 0)
        {
            brickAllocList!.Transition(commandList, ResourceStates.UnorderedAccess);
            brickDensityAtlas!.Transition(commandList, ResourceStates.UnorderedAccess);
            brickColorAtlas!.Transition(commandList, ResourceStates.UnorderedAccess);

            // Phase 1: Sparse overlap check & allocation (8x4x8 = 256 groups of 4x4x4 = 16,384 threads/cascade).
            // Coarse-to-fine: L2 (unconditional coarse write) -> L1 -> L0.
            commandList.SetPipelineState(allocateBricksPso!);
            for (var c = VolumetricBrickmapConfig.CascadeCount - 1; c >= 0; c--)
            {
                rcBrick.D = (uint)c;
                commandList.SetComputeRoot32BitConstants(0, 4, &rcBrick, 0);
                commandList.Dispatch(
                    (VolumetricBrickmapConfig.GridX + 3u) / 4u,
                    (VolumetricBrickmapConfig.GridY + 3u) / 4u,
                    (VolumetricBrickmapConfig.GridZ + 3u) / 4u);

                if (c > 0)
                {
                    commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(brickAllocCounter.Resource)));
                    commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(brickAllocList.Resource)));
                    commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(brickIndirectArgs.Resource)));
                }
            }

            // Phase 2: ExecuteIndirect fills ONLY the allocated bricks (N <= 512 threadgroups of 8x8x8).
            commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(brickAllocList.Resource)));
            brickIndirectArgs.Transition(commandList, ResourceStates.IndirectArgument);
            commandList.SetPipelineState(fillAllocatedBricksPso!);
            rcBrick.D = 0u;
            commandList.SetComputeRoot32BitConstants(0, 4, &rcBrick, 0);
            commandList.ExecuteIndirect(dispatchIndirectSig!, 1, brickIndirectArgs.Resource, 0, null, 0);

            brickDensityAtlas.Transition(commandList, ResourceStates.NonPixelShaderResource);
            brickColorAtlas.Transition(commandList, ResourceStates.NonPixelShaderResource);
            brickAllocList.Transition(commandList, ResourceStates.Common);
        }
        for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
        {
            indirectionGrids[c]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
        coarseDensityTex.Transition(commandList, ResourceStates.NonPixelShaderResource);
        coarseColorTex.Transition(commandList, ResourceStates.NonPixelShaderResource);
        brickAllocCounter.Transition(commandList, ResourceStates.NonPixelShaderResource);

        // 4. Unified per-pixel raymarch (Full or Half resolution)
        if (hasFluid)
        {
            fluidPass!.TransitionForVolumeRead(commandList);
            fluidScatterTex!.Transition(commandList, ResourceStates.UnorderedAccess);
            fluidSpanTex!.Transition(commandList, ResourceStates.UnorderedAccess);

            commandList.SetPipelineState(fluidMarchPso!);
            var rcFluid = new FluidMarchRootConstants
            {
                VolParamsSrv = paramsSrvIdx,
                FrameCameraSrv = frameCameraSrv.Index,
                FluidParamsSrv = fluidPass.GetParamsSrv(frameSlotIndex).Index,
                FluidBrickMetaSrv = fluidPass.GetBrickMetaSrv(frameSlotIndex).Index,
                FluidScalarAtlasSrv = fluidPass.ScalarAtlasSrv.Index,
                FluidMacroMaskSrv = fluidPass.MacroMaskSrv.Index,
                FluidIndirSrv0 = fluidPass.GetIndirSrv(0).Index,
                FluidIndirSrv1 = fluidPass.GetIndirSrv(1).Index,
                FluidIndirSrv2 = fluidPass.GetIndirSrv(2).Index,
                FluidIndirSrv3 = fluidPass.GetIndirSrv(3).Index,
                OutFluidScatterUav = fluidScatterUav.Index,
                OutFluidSpanUav = fluidSpanUav.Index,
            };
            commandList.SetComputeRoot32BitConstants(0, 12, &rcFluid, 0);
            commandList.Dispatch((MarchWidth + 7u) / 8u, (MarchHeight + 7u) / 8u, 1);

            fluidScatterTex.Transition(commandList, ResourceStates.NonPixelShaderResource);
            fluidSpanTex.Transition(commandList, ResourceStates.NonPixelShaderResource);
            fluidPass.RestoreFromVolumeRead(commandList);
        }

        if (cloudsEnabled)
        {
            shapeNoiseTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
            detailNoiseTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
            weatherMapTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
        atmospherePass.TransmittanceTex.Transition(commandList, ResourceStates.NonPixelShaderResource);
        atmospherePass.MultiScatteringTex.Transition(commandList, ResourceStates.NonPixelShaderResource);
        atmospherePass.SkyViewTex.Transition(commandList, ResourceStates.NonPixelShaderResource);
        marchResultTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        marchDepthTex[currHistory]!.Transition(commandList, ResourceStates.UnorderedAccess);

        var useBricksPso = MarchScale == VolumetricMarchScale.Full && emitterCount > 0;
        commandList.SetPipelineState(useBricksPso ? GetOrCreateMarchBricksPso() : marchNoBricksPso!);
        var rcMarch = new FourUints
        {
            A = paramsSrvIdx,
            B = frameCameraSrv.Index,
            C = shadowDataSrv?.Index ?? BindlessSrv.Invalid.Index,
            D = lightBufferSrv?.Index ?? BindlessSrv.Invalid.Index,
        };
        commandList.SetComputeRoot32BitConstants(0, 4, &rcMarch, 0);
        commandList.Dispatch((MarchWidth + 7u) / 8u, (MarchHeight + 7u) / 8u, 1);

        // 5. Half-res volumetric temporal AA (reproject prev history + 3x3 neighborhood clamp -> curr history)
        marchResultTex.Transition(commandList, ResourceStates.NonPixelShaderResource);
        marchDepthTex[currHistory]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        marchHistoryTex[prevHistory]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        marchDepthTex[prevHistory]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        marchHistoryTex[currHistory]!.Transition(commandList, ResourceStates.UnorderedAccess);

        commandList.SetPipelineState(temporalPso!);
        var rcTemporal = new FourUints
        {
            A = paramsSrvIdx,
            B = frameCameraSrv.Index,
            C = 0u,
            D = 0u,
        };
        commandList.SetComputeRoot32BitConstants(0, 4, &rcTemporal, 0);
        commandList.Dispatch((MarchWidth + 7u) / 8u, (MarchHeight + 7u) / 8u, 1);

        resolvedSlotPerFrame[frameSlotIndex] = currHistory;
        emitterCountPerFrame[frameSlotIndex] = emitterCount;
        historyWriteIndex = prevHistory;
        hasMarchHistory = true;

        // Restore all cross-queue resources to Common.
        if (hasFluid)
        {
            fluidSpanTex!.Transition(commandList, ResourceStates.Common);
            fluidScatterTex!.Transition(commandList, ResourceStates.Common);
        }
        marchHistoryTex[currHistory]!.Transition(commandList, ResourceStates.Common);
        marchDepthTex[prevHistory]!.Transition(commandList, ResourceStates.Common);
        marchHistoryTex[prevHistory]!.Transition(commandList, ResourceStates.Common);
        marchDepthTex[currHistory]!.Transition(commandList, ResourceStates.Common);
        marchResultTex.Transition(commandList, ResourceStates.Common);
        atmospherePass.SkyViewTex.Transition(commandList, ResourceStates.Common);
        atmospherePass.MultiScatteringTex.Transition(commandList, ResourceStates.Common);
        atmospherePass.TransmittanceTex.Transition(commandList, ResourceStates.Common);
        if (cloudsEnabled)
        {
            weatherMapTex!.Transition(commandList, ResourceStates.Common);
            detailNoiseTex!.Transition(commandList, ResourceStates.Common);
            shapeNoiseTex!.Transition(commandList, ResourceStates.Common);
        }
        if (emitterCount > 0)
        {
            brickDensityAtlas!.Transition(commandList, ResourceStates.Common);
            brickColorAtlas!.Transition(commandList, ResourceStates.Common);
        }
        coarseColorTex.Transition(commandList, ResourceStates.Common);
        coarseDensityTex.Transition(commandList, ResourceStates.Common);
        for (var c = VolumetricBrickmapConfig.CascadeCount - 1; c >= 0; c--)
        {
            indirectionGrids[c]!.Transition(commandList, ResourceStates.Common);
        }
        brickAllocCounter.Transition(commandList, ResourceStates.Common);
        brickIndirectArgs.Transition(commandList, ResourceStates.Common);
    }

    /// <summary>
    /// Full-res composite (1-tap in <see cref="VolumetricMarchScale.Full"/>, 3x3 depth-aware bilateral upsample in
    /// <see cref="VolumetricMarchScale.Half"/>). When <paramref name="srcHdrResource"/> and <paramref name="srcHdrSrv"/>
    /// are supplied, reads the opaque HDR color from <paramref name="srcHdrSrv"/> (e.g. post-TAA output) and writes the
    /// composited result into <see cref="PbrMeshPass.HdrColor"/> without contaminating TAA history. Otherwise updates
    /// <see cref="PbrMeshPass.HdrColor"/> in-place.
    /// Leaves <see cref="PbrMeshPass.HdrColor"/> in <see cref="ResourceStates.NonPixelShaderResource"/>
    /// (or <c>NonPixelShaderResource | PixelShaderResource</c> when reading from an external source)
    /// ready for <see cref="TaaPass.Record"/> or <see cref="PostPass.Record"/>, and restores all cross-queue resources to <see cref="ResourceStates.Common"/>.
    /// </summary>
    public void RecordResolve(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        BindlessSrv frameCameraSrv,
        PbrMeshPass pbrPass,
        D3D12TrackedResource? srcHdrResource = null,
        BindlessSrv? srcHdrSrv = null,
        BindlessSrv? verseIdSrv = null,
        BindlessSrv? verseEnvSrv = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        if ((srcHdrResource is null) != (srcHdrSrv is null))
        {
            throw new ArgumentException(
                "srcHdrResource and srcHdrSrv must both be provided or both be null.",
                srcHdrResource is null ? nameof(srcHdrResource) : nameof(srcHdrSrv));
        }

        if (srcHdrResource is not null)
        {
            if (!srcHdrSrv!.Value.IsValid)
            {
                throw new ArgumentException(
                    "srcHdrSrv must be valid when srcHdrResource is provided.",
                    nameof(srcHdrSrv));
            }

            if (ReferenceEquals(srcHdrResource, pbrPass.HdrColor) ||
                ReferenceEquals(srcHdrResource.Resource, pbrPass.HdrColor.Resource) ||
                srcHdrResource.Resource.NativePointer == pbrPass.HdrColor.Resource.NativePointer)
            {
                throw new ArgumentException(
                    "srcHdrResource must not alias pbrPass.HdrColor (pass null for in-place resolve).",
                    nameof(srcHdrResource));
            }

            if (srcHdrSrv.Value == pbrPass.HdrColorSrv)
            {
                throw new ArgumentException(
                    "srcHdrSrv must not alias pbrPass.HdrColorSrv (pass null for in-place resolve).",
                    nameof(srcHdrSrv));
            }
        }

        var useExternalSrc = srcHdrResource is not null;
        var resolvedSlot = resolvedSlotPerFrame[frameSlotIndex];
        var fullResBricks = MarchScale != VolumetricMarchScale.Full && emitterCountPerFrame[frameSlotIndex] > 0;
        marchHistoryTex[resolvedSlot]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        marchDepthTex[resolvedSlot]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        if (fullResBricks)
        {
            for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
            {
                indirectionGrids[c]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
            }
            coarseDensityTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
            coarseColorTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
            brickDensityAtlas!.Transition(commandList, ResourceStates.NonPixelShaderResource);
            brickColorAtlas!.Transition(commandList, ResourceStates.NonPixelShaderResource);
            brickAllocCounter!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
        if (useExternalSrc)
        {
            srcHdrResource!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.NonPixelShaderResource);
        if (pbrPass.HdrColor.State == ResourceStates.UnorderedAccess)
        {
            commandList.ResourceBarrierUnorderedAccessView(pbrPass.HdrColor.Resource);
        }
        else
        {
            pbrPass.HdrColor.Transition(commandList, ResourceStates.UnorderedAccess);
        }

        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(fullResBricks ? GetOrCreateResolveBricksPso() : resolveNoBricksPso!);

        var rc = new ResolveRootConstants
        {
            ParamsSrv = paramsSrvs[frameSlotIndex].Index,
            FrameCameraSrv = frameCameraSrv.Index,
            HdrUav = pbrPass.HdrColorUav.Index,
            DepthSrv = pbrPass.DepthSrv.Index,
            VerseIdSrv = verseIdSrv is { IsValid: true } vs ? vs.Index : BindlessSrv.Invalid.Index,
            VerseEnvSrv = verseEnvSrv is { IsValid: true } es ? es.Index : BindlessSrv.Invalid.Index,
            SrcHdrSrv = useExternalSrc ? srcHdrSrv!.Value.Index : BindlessSrv.Invalid.Index,
        };
        commandList.SetComputeRoot32BitConstants(0, 7, &rc, 0);
        commandList.Dispatch((pbrPass.Width + 7u) / 8u, (pbrPass.Height + 7u) / 8u, 1);

        // Leave HdrColor ready for TaaPass (in-place mode) or PostPass (external-source post-TAA mode)
        // and restore all cross-queue resources to Common.
        pbrPass.HdrColor.Transition(
            commandList,
            useExternalSrc
                ? (ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource)
                : ResourceStates.NonPixelShaderResource);
        if (fullResBricks)
        {
            brickAllocCounter!.Transition(commandList, ResourceStates.Common);
            brickColorAtlas!.Transition(commandList, ResourceStates.Common);
            brickDensityAtlas!.Transition(commandList, ResourceStates.Common);
            coarseColorTex!.Transition(commandList, ResourceStates.Common);
            coarseDensityTex!.Transition(commandList, ResourceStates.Common);
            for (var c = VolumetricBrickmapConfig.CascadeCount - 1; c >= 0; c--)
            {
                indirectionGrids[c]!.Transition(commandList, ResourceStates.Common);
            }
        }
        marchDepthTex[resolvedSlot]!.Transition(commandList, ResourceStates.Common);
        marchHistoryTex[resolvedSlot]!.Transition(commandList, ResourceStates.Common);
    }

    private ID3D12PipelineState GetOrCreateMarchBricksPso()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var existing = marchBricksPso;
        if (existing is not null)
        {
            return existing;
        }

        lock (marchBricksPsoLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (marchBricksPso is null)
            {
                var pso = device.CreateComputePipelineState(new ComputePipelineStateDescription
                {
                    RootSignature = bindless.RootSignature,
                    ComputeShader = marchBricksBytecode,
                });
                try
                {
                    pso.Name = "Fensalir.VolumetricMarchBricksPso";
                }
                catch
                {
                    pso.Dispose();
                    throw;
                }
                marchBricksPso = pso;
            }
            return marchBricksPso!;
        }
    }

    private ID3D12PipelineState GetOrCreateResolveBricksPso()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var existing = resolveBricksPso;
        if (existing is not null)
        {
            return existing;
        }

        lock (resolveBricksPsoLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (resolveBricksPso is null)
            {
                var pso = device.CreateComputePipelineState(new ComputePipelineStateDescription
                {
                    RootSignature = bindless.RootSignature,
                    ComputeShader = resolveBricksBytecode,
                });
                try
                {
                    pso.Name = "Fensalir.VolumetricResolveBricksPso";
                }
                catch
                {
                    pso.Dispose();
                    throw;
                }
                resolveBricksPso = pso;
            }
            return resolveBricksPso!;
        }
    }

    private ID3D12PipelineState CreateComputePso(
        ID3D12Device device,
        DxcShaderCompiler compiler,
        string path,
        string entryPoint,
        string name,
        IReadOnlyList<string>? defines = null)
    {
        var cs = compiler.LoadOrCompile(path, entryPoint, DxcShaderCompiler.DefaultComputeProfile, defines: defines);
        var pso = device.CreateComputePipelineState(new ComputePipelineStateDescription
        {
            RootSignature = bindless.RootSignature,
            ComputeShader = cs.ToArray(),
        });
        pso.Name = name;
        return pso;
    }

    private (D3D12TrackedResource Tex, BindlessSrv Srv, BindlessUav Uav) CreateTex2D(
        ID3D12Device device,
        Format format,
        uint width,
        uint height,
        string name)
    {
        var desc = ResourceDescription.Texture2D(
            format, width, height, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess);
        var res = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.Common);
        res.Name = name;
        var tracked = new D3D12TrackedResource(res, ResourceStates.Common, name);
        var srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
        var uav = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
        {
            Format = format,
            ViewDimension = UnorderedAccessViewDimension.Texture2D,
            Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
        });
        return (tracked, srv, uav);
    }

    private (D3D12TrackedResource Tex, BindlessSrv Srv, BindlessUav Uav) CreateTex3D(
        ID3D12Device device,
        Format format,
        uint width,
        uint height,
        uint depth,
        string name)
    {
        var desc = ResourceDescription.Texture3D(
            format, width, height, (ushort)depth, 1, ResourceFlags.AllowUnorderedAccess);
        var res = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.Common);
        res.Name = name;
        var tracked = new D3D12TrackedResource(res, ResourceStates.Common, name);
        var srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture3D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture3D = new Texture3DShaderResourceView { MipLevels = 1 },
        });
        var uav = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
        {
            Format = format,
            ViewDimension = UnorderedAccessViewDimension.Texture3D,
            Texture3D = new Texture3DUnorderedAccessView { MipSlice = 0, FirstWSlice = 0, WSize = depth },
        });
        return (tracked, srv, uav);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        for (var i = 0; i < frameCount; i++)
        {
            if (emitterSrvs[i].IsValid) { bindless.Free(emitterSrvs[i]); emitterSrvs[i] = BindlessSrv.Invalid; }
            emitterBuffers[i]?.Dispose();
            emitterBuffers[i] = null;

            if (paramsSrvs[i].IsValid) { bindless.Free(paramsSrvs[i]); paramsSrvs[i] = BindlessSrv.Invalid; }
            paramsBuffers[i]?.Dispose();
            paramsBuffers[i] = null;
        }

        for (var h = 0; h < 2; h++)
        {
            if (marchDepthUavs[h].IsValid) { bindless.Free(marchDepthUavs[h]); marchDepthUavs[h] = BindlessUav.Invalid; }
            if (marchDepthSrvs[h].IsValid) { bindless.Free(marchDepthSrvs[h]); marchDepthSrvs[h] = BindlessSrv.Invalid; }
            marchDepthTex[h]?.Dispose();
            marchDepthTex[h] = null;

            if (marchHistoryUavs[h].IsValid) { bindless.Free(marchHistoryUavs[h]); marchHistoryUavs[h] = BindlessUav.Invalid; }
            if (marchHistorySrvs[h].IsValid) { bindless.Free(marchHistorySrvs[h]); marchHistorySrvs[h] = BindlessSrv.Invalid; }
            marchHistoryTex[h]?.Dispose();
            marchHistoryTex[h] = null;
        }

        if (marchResultUav.IsValid) { bindless.Free(marchResultUav); marchResultUav = BindlessUav.Invalid; }
        if (marchResultSrv.IsValid) { bindless.Free(marchResultSrv); marchResultSrv = BindlessSrv.Invalid; }
        marchResultTex?.Dispose();
        marchResultTex = null;

        if (fluidSpanUav.IsValid) { bindless.Free(fluidSpanUav); fluidSpanUav = BindlessUav.Invalid; }
        if (fluidSpanSrv.IsValid) { bindless.Free(fluidSpanSrv); fluidSpanSrv = BindlessSrv.Invalid; }
        fluidSpanTex?.Dispose();
        fluidSpanTex = null;

        if (fluidScatterUav.IsValid) { bindless.Free(fluidScatterUav); fluidScatterUav = BindlessUav.Invalid; }
        if (fluidScatterSrv.IsValid) { bindless.Free(fluidScatterSrv); fluidScatterSrv = BindlessSrv.Invalid; }
        fluidScatterTex?.Dispose();
        fluidScatterTex = null;

        zeroIndirectArgsUpload?.Dispose();
        if (brickIndirectArgsUav.IsValid) { bindless.Free(brickIndirectArgsUav); brickIndirectArgsUav = BindlessUav.Invalid; }
        brickIndirectArgs?.Dispose();
        brickIndirectArgs = null;

        if (brickAllocListUav.IsValid) { bindless.Free(brickAllocListUav); brickAllocListUav = BindlessUav.Invalid; }
        brickAllocList?.Dispose();
        brickAllocList = null;

        zeroCounterUpload?.Dispose();
        if (brickAllocUav.IsValid) { bindless.Free(brickAllocUav); brickAllocUav = BindlessUav.Invalid; }
        if (brickAllocSrv.IsValid) { bindless.Free(brickAllocSrv); brickAllocSrv = BindlessSrv.Invalid; }
        brickAllocCounter?.Dispose();
        brickAllocCounter = null;

        if (brickColorUav.IsValid) { bindless.Free(brickColorUav); brickColorUav = BindlessUav.Invalid; }
        if (brickColorSrv.IsValid) { bindless.Free(brickColorSrv); brickColorSrv = BindlessSrv.Invalid; }
        brickColorAtlas?.Dispose();
        brickColorAtlas = null;

        if (brickDensityUav.IsValid) { bindless.Free(brickDensityUav); brickDensityUav = BindlessUav.Invalid; }
        if (brickDensitySrv.IsValid) { bindless.Free(brickDensitySrv); brickDensitySrv = BindlessSrv.Invalid; }
        brickDensityAtlas?.Dispose();
        brickDensityAtlas = null;

        if (coarseColorUav.IsValid) { bindless.Free(coarseColorUav); coarseColorUav = BindlessUav.Invalid; }
        if (coarseColorSrv.IsValid) { bindless.Free(coarseColorSrv); coarseColorSrv = BindlessSrv.Invalid; }
        coarseColorTex?.Dispose();
        coarseColorTex = null;

        if (coarseDensityUav.IsValid) { bindless.Free(coarseDensityUav); coarseDensityUav = BindlessUav.Invalid; }
        if (coarseDensitySrv.IsValid) { bindless.Free(coarseDensitySrv); coarseDensitySrv = BindlessSrv.Invalid; }
        coarseDensityTex?.Dispose();
        coarseDensityTex = null;

        for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
        {
            if (indirectionUavs[c].IsValid) { bindless.Free(indirectionUavs[c]); indirectionUavs[c] = BindlessUav.Invalid; }
            if (indirectionSrvs[c].IsValid) { bindless.Free(indirectionSrvs[c]); indirectionSrvs[c] = BindlessSrv.Invalid; }
            indirectionGrids[c]?.Dispose();
            indirectionGrids[c] = null;
        }

        if (weatherMapUav.IsValid) { bindless.Free(weatherMapUav); weatherMapUav = BindlessUav.Invalid; }
        if (weatherMapSrv.IsValid) { bindless.Free(weatherMapSrv); weatherMapSrv = BindlessSrv.Invalid; }
        weatherMapTex?.Dispose();
        weatherMapTex = null;

        if (detailNoiseUav.IsValid) { bindless.Free(detailNoiseUav); detailNoiseUav = BindlessUav.Invalid; }
        if (detailNoiseSrv.IsValid) { bindless.Free(detailNoiseSrv); detailNoiseSrv = BindlessSrv.Invalid; }
        detailNoiseTex?.Dispose();
        detailNoiseTex = null;

        if (shapeNoiseUav.IsValid) { bindless.Free(shapeNoiseUav); shapeNoiseUav = BindlessUav.Invalid; }
        if (shapeNoiseSrv.IsValid) { bindless.Free(shapeNoiseSrv); shapeNoiseSrv = BindlessSrv.Invalid; }
        shapeNoiseTex?.Dispose();
        shapeNoiseTex = null;

        if (wrapSampler.IsValid) { bindless.Free(wrapSampler); wrapSampler = BindlessSampler.Invalid; }
        if (clampSampler.IsValid) { bindless.Free(clampSampler); clampSampler = BindlessSampler.Invalid; }

        dispatchIndirectSig?.Dispose();
        lock (resolveBricksPsoLock)
        {
            resolveBricksPso?.Dispose();
            resolveBricksPso = null;
        }
        resolveNoBricksPso?.Dispose();
        temporalPso?.Dispose();
        lock (marchBricksPsoLock)
        {
            marchBricksPso?.Dispose();
            marchBricksPso = null;
        }
        marchNoBricksPso?.Dispose();
        fluidMarchPso?.Dispose();
        fillAllocatedBricksPso?.Dispose();
        allocateBricksPso?.Dispose();
        clearIndirectionPso?.Dispose();
        weatherMapPso?.Dispose();
        cloudNoisePso?.Dispose();

        ownedBlueNoise?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TwoUints
    {
        public uint A;
        public uint B;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FourUints
    {
        public uint A;
        public uint B;
        public uint C;
        public uint D;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResolveRootConstants
    {
        public uint ParamsSrv;
        public uint FrameCameraSrv;
        public uint HdrUav;
        public uint DepthSrv;
        public uint VerseIdSrv;
        public uint VerseEnvSrv;
        public uint SrcHdrSrv;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FluidMarchRootConstants
    {
        public uint VolParamsSrv;
        public uint FrameCameraSrv;
        public uint FluidParamsSrv;
        public uint FluidBrickMetaSrv;
        public uint FluidScalarAtlasSrv;
        public uint FluidMacroMaskSrv;
        public uint FluidIndirSrv0;
        public uint FluidIndirSrv1;
        public uint FluidIndirSrv2;
        public uint FluidIndirSrv3;
        public uint OutFluidScatterUav;
        public uint OutFluidSpanUav;
    }
}
