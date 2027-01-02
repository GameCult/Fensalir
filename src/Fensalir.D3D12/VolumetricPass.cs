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

    // 3-cascade nested sparse brickmap (L0 fine, L1 mid, L2 far) + coarse fallback (per-frame-slot, Common)
    private readonly D3D12TrackedResource?[,] indirectionGrids;
    private readonly BindlessSrv[,] indirectionSrvs;
    private readonly BindlessUav[,] indirectionUavs;

    private readonly D3D12TrackedResource?[] coarseDensityTex;
    private readonly BindlessSrv[] coarseDensitySrv;
    private readonly BindlessUav[] coarseDensityUav;

    private readonly D3D12TrackedResource?[] coarseColorTex;
    private readonly BindlessSrv[] coarseColorSrv;
    private readonly BindlessUav[] coarseColorUav;

    private readonly D3D12TrackedResource?[] brickDensityAtlas;
    private readonly BindlessSrv[] brickDensitySrv;
    private readonly BindlessUav[] brickDensityUav;

    private readonly D3D12TrackedResource?[] brickColorAtlas;
    private readonly BindlessSrv[] brickColorSrv;
    private readonly BindlessUav[] brickColorUav;

    private readonly D3D12TrackedResource?[] brickAllocCounter;
    private readonly BindlessSrv[] brickAllocSrv;
    private readonly BindlessUav[] brickAllocUav;
    private readonly ID3D12Resource? zeroCounterUpload;

    private readonly D3D12TrackedResource?[] brickAllocList;
    private readonly BindlessUav[] brickAllocListUav;

    private readonly D3D12TrackedResource?[] brickIndirectArgs;
    private readonly BindlessUav[] brickIndirectArgsUav;
    private readonly ID3D12Resource? zeroIndirectArgsUpload;

    // Lightweight screen-proportional per-pixel raymarch output (per-frame-slot) + per-frame-slot temporal AA history & linear viewZ depth
    private readonly D3D12TrackedResource?[] fluidScatterTex;
    private readonly BindlessSrv[] fluidScatterSrv;
    private readonly BindlessUav[] fluidScatterUav;

    private readonly D3D12TrackedResource?[] fluidSpanTex;
    private readonly BindlessSrv[] fluidSpanSrv;
    private readonly BindlessUav[] fluidSpanUav;

    private readonly D3D12TrackedResource?[] marchResultTex;
    private readonly BindlessSrv[] marchResultSrv;
    private readonly BindlessUav[] marchResultUav;

    private readonly D3D12TrackedResource?[] marchHistoryTex;
    private readonly BindlessSrv[] marchHistorySrvs;
    private readonly BindlessUav[] marchHistoryUavs;

    private readonly D3D12TrackedResource?[] marchDepthTex;
    private readonly BindlessSrv[] marchDepthSrvs;
    private readonly BindlessUav[] marchDepthUavs;

    private readonly int[] resolvedSlotPerFrame;
    private readonly int[] emitterCountPerFrame;
    private readonly bool[] hasFluidPerFrame;
    private readonly bool[] slotHasMarchOutput;
    private readonly VolumetricEmitterGpu[] sanitizedEmitters;
    private int prevHistorySlot;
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

        indirectionGrids = new D3D12TrackedResource?[frameCount, VolumetricBrickmapConfig.CascadeCount];
        indirectionSrvs = new BindlessSrv[frameCount, VolumetricBrickmapConfig.CascadeCount];
        indirectionUavs = new BindlessUav[frameCount, VolumetricBrickmapConfig.CascadeCount];

        coarseDensityTex = new D3D12TrackedResource?[frameCount];
        coarseDensitySrv = new BindlessSrv[frameCount];
        coarseDensityUav = new BindlessUav[frameCount];

        coarseColorTex = new D3D12TrackedResource?[frameCount];
        coarseColorSrv = new BindlessSrv[frameCount];
        coarseColorUav = new BindlessUav[frameCount];

        brickDensityAtlas = new D3D12TrackedResource?[frameCount];
        brickDensitySrv = new BindlessSrv[frameCount];
        brickDensityUav = new BindlessUav[frameCount];

        brickColorAtlas = new D3D12TrackedResource?[frameCount];
        brickColorSrv = new BindlessSrv[frameCount];
        brickColorUav = new BindlessUav[frameCount];

        brickAllocCounter = new D3D12TrackedResource?[frameCount];
        brickAllocSrv = new BindlessSrv[frameCount];
        brickAllocUav = new BindlessUav[frameCount];

        brickAllocList = new D3D12TrackedResource?[frameCount];
        brickAllocListUav = new BindlessUav[frameCount];

        brickIndirectArgs = new D3D12TrackedResource?[frameCount];
        brickIndirectArgsUav = new BindlessUav[frameCount];

        fluidScatterTex = new D3D12TrackedResource?[frameCount];
        fluidScatterSrv = new BindlessSrv[frameCount];
        fluidScatterUav = new BindlessUav[frameCount];

        fluidSpanTex = new D3D12TrackedResource?[frameCount];
        fluidSpanSrv = new BindlessSrv[frameCount];
        fluidSpanUav = new BindlessUav[frameCount];

        marchResultTex = new D3D12TrackedResource?[frameCount];
        marchResultSrv = new BindlessSrv[frameCount];
        marchResultUav = new BindlessUav[frameCount];

        marchHistoryTex = new D3D12TrackedResource?[frameCount];
        marchHistorySrvs = new BindlessSrv[frameCount];
        marchHistoryUavs = new BindlessUav[frameCount];

        marchDepthTex = new D3D12TrackedResource?[frameCount];
        marchDepthSrvs = new BindlessSrv[frameCount];
        marchDepthUavs = new BindlessUav[frameCount];

        paramsBuffers = new ID3D12Resource?[frameCount];
        paramsSrvs = new BindlessSrv[frameCount];
        emitterBuffers = new ID3D12Resource?[frameCount];
        emitterSrvs = new BindlessSrv[frameCount];
        resolvedSlotPerFrame = new int[frameCount];
        emitterCountPerFrame = new int[frameCount];
        hasFluidPerFrame = new bool[frameCount];
        slotHasMarchOutput = new bool[frameCount];
        sanitizedEmitters = new VolumetricEmitterGpu[maxEmitters];

        for (var i = 0; i < frameCount; i++)
        {
            for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
            {
                indirectionSrvs[i, c] = BindlessSrv.Invalid;
                indirectionUavs[i, c] = BindlessUav.Invalid;
            }
            coarseDensitySrv[i] = BindlessSrv.Invalid;
            coarseDensityUav[i] = BindlessUav.Invalid;
            coarseColorSrv[i] = BindlessSrv.Invalid;
            coarseColorUav[i] = BindlessUav.Invalid;
            brickDensitySrv[i] = BindlessSrv.Invalid;
            brickDensityUav[i] = BindlessUav.Invalid;
            brickColorSrv[i] = BindlessSrv.Invalid;
            brickColorUav[i] = BindlessUav.Invalid;
            brickAllocSrv[i] = BindlessSrv.Invalid;
            brickAllocUav[i] = BindlessUav.Invalid;
            brickAllocListUav[i] = BindlessUav.Invalid;
            brickIndirectArgsUav[i] = BindlessUav.Invalid;
            fluidScatterSrv[i] = BindlessSrv.Invalid;
            fluidScatterUav[i] = BindlessUav.Invalid;
            fluidSpanSrv[i] = BindlessSrv.Invalid;
            fluidSpanUav[i] = BindlessUav.Invalid;
            marchResultSrv[i] = BindlessSrv.Invalid;
            marchResultUav[i] = BindlessUav.Invalid;
            marchHistorySrvs[i] = BindlessSrv.Invalid;
            marchHistoryUavs[i] = BindlessUav.Invalid;
            marchDepthSrvs[i] = BindlessSrv.Invalid;
            marchDepthUavs[i] = BindlessUav.Invalid;
            paramsSrvs[i] = BindlessSrv.Invalid;
            emitterSrvs[i] = BindlessSrv.Invalid;
        }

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

            zeroCounterUpload = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(4),
                ResourceStates.GenericRead);
            zeroCounterUpload.Name = "Fensalir.BrickAllocZeroUpload";
            void* zeroMapped = null;
            zeroCounterUpload.Map(0, null, &zeroMapped);
            *(uint*)zeroMapped = 0u;
            zeroCounterUpload.Unmap(0);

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

            const uint allocListStride = 8u;
            var paramsStride = (ulong)Unsafe.SizeOf<VolumetricFrameParamsGpu>();
            var emitterStride = (ulong)Unsafe.SizeOf<VolumetricEmitterGpu>();

            // Per-frame-slot brickmap resources + upload buffers
            for (var i = 0; i < frameCount; i++)
            {
                for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
                {
                    (indirectionGrids[i, c], indirectionSrvs[i, c], indirectionUavs[i, c]) = CreateTex3D(
                        device, Format.R32_UInt,
                        VolumetricBrickmapConfig.GridX,
                        VolumetricBrickmapConfig.GridY,
                        VolumetricBrickmapConfig.GridZ,
                        $"Fensalir.BrickIndirectionGrid_S{i}_L{c}");
                }
                (coarseDensityTex[i], coarseDensitySrv[i], coarseDensityUav[i]) = CreateTex3D(
                    device, Format.R16G16B16A16_Float,
                    VolumetricBrickmapConfig.GridX,
                    VolumetricBrickmapConfig.GridY,
                    VolumetricBrickmapConfig.GridZ,
                    $"Fensalir.BrickCoarseDensity[{i}]");
                (coarseColorTex[i], coarseColorSrv[i], coarseColorUav[i]) = CreateTex3D(
                    device, Format.R8G8B8A8_UNorm,
                    VolumetricBrickmapConfig.GridX,
                    VolumetricBrickmapConfig.GridY,
                    VolumetricBrickmapConfig.GridZ,
                    $"Fensalir.BrickCoarseColor[{i}]");
                (brickDensityAtlas[i], brickDensitySrv[i], brickDensityUav[i]) = CreateTex3D(
                    device, Format.R16G16B16A16_Float,
                    VolumetricBrickmapConfig.AtlasDim,
                    VolumetricBrickmapConfig.AtlasDim,
                    VolumetricBrickmapConfig.AtlasDim,
                    $"Fensalir.BrickDensityAtlas[{i}]");
                (brickColorAtlas[i], brickColorSrv[i], brickColorUav[i]) = CreateTex3D(
                    device, Format.R8G8B8A8_UNorm,
                    VolumetricBrickmapConfig.AtlasDim,
                    VolumetricBrickmapConfig.AtlasDim,
                    VolumetricBrickmapConfig.AtlasDim,
                    $"Fensalir.BrickColorAtlas[{i}]");

                // Brick allocation counter (4-byte RAW buffer)
                var counterRes = device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Buffer(4, ResourceFlags.AllowUnorderedAccess),
                    ResourceStates.Common);
                counterRes.Name = $"Fensalir.BrickAllocCounter[{i}]";
                brickAllocCounter[i] = new D3D12TrackedResource(counterRes, ResourceStates.Common, counterRes.Name);
                brickAllocSrv[i] = bindless.AllocateSrv(counterRes, new ShaderResourceViewDescription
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
                brickAllocUav[i] = bindless.AllocateUav(counterRes, null, new UnorderedAccessViewDescription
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

                // Sparse 2-phase brick allocation list (512 * uint2 = 4096 bytes)
                var allocListRes = device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Buffer(allocListStride * VolumetricBrickmapConfig.MaxBricks, ResourceFlags.AllowUnorderedAccess),
                    ResourceStates.Common);
                allocListRes.Name = $"Fensalir.BrickAllocList[{i}]";
                brickAllocList[i] = new D3D12TrackedResource(allocListRes, ResourceStates.Common, allocListRes.Name);
                brickAllocListUav[i] = bindless.AllocateUav(allocListRes, null, new UnorderedAccessViewDescription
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
                indirectRes.Name = $"Fensalir.BrickIndirectArgs[{i}]";
                brickIndirectArgs[i] = new D3D12TrackedResource(indirectRes, ResourceStates.Common, indirectRes.Name);
                brickIndirectArgsUav[i] = bindless.AllocateUav(indirectRes, null, new UnorderedAccessViewDescription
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

            // Screen-proportional per-pixel raymarch output + double-buffered temporal AA history & linear viewZ depth (Common)
            AllocateViewportTargets();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public uint ViewportWidth { get; private set; }
    public uint ViewportHeight { get; private set; }
    public uint MarchWidth { get; private set; }
    public uint MarchHeight { get; private set; }
    public VolumetricMarchScale MarchScale { get; }
    public int FrameCount => frameCount;
    public BlueNoiseResource BlueNoise => blueNoise;
    public D3D12TrackedResource IndirectionGrid => indirectionGrids[0, 1]!;
    public D3D12TrackedResource GetIndirectionGrid(int cascade) => indirectionGrids[0, cascade]!;
    public D3D12TrackedResource GetIndirectionGrid(int frameSlotIndex, int cascade) => indirectionGrids[frameSlotIndex, cascade]!;
    public D3D12TrackedResource CoarseDensityTex => coarseDensityTex[0]!;
    public D3D12TrackedResource GetCoarseDensityTex(int frameSlotIndex) => coarseDensityTex[frameSlotIndex]!;
    public D3D12TrackedResource CoarseColorTex => coarseColorTex[0]!;
    public D3D12TrackedResource GetCoarseColorTex(int frameSlotIndex) => coarseColorTex[frameSlotIndex]!;
    public D3D12TrackedResource BrickAllocCounter => brickAllocCounter[0]!;
    public D3D12TrackedResource GetBrickAllocCounter(int frameSlotIndex) => brickAllocCounter[frameSlotIndex]!;
    public BindlessSrv ShapeNoiseSrv => shapeNoiseSrv;
    public BindlessSrv DetailNoiseSrv => detailNoiseSrv;
    public BindlessSrv WeatherMapSrv => weatherMapSrv;
    public bool HasMarchHistory => hasMarchHistory;

    /// <summary>Invalidates temporal AA history (call after hard camera cuts or lighting mode switches).</summary>
    public void ResetHistory() => hasMarchHistory = false;

    /// <summary>
    /// Recreates only the viewport-sized 2D targets via deferred bindless retirement, keeping all
    /// compiled PSOs, 128^3 cloud noise, and 3D brickmap resources intact.
    /// </summary>
    public void Resize(uint viewportWidth, uint viewportHeight)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        var newW = Math.Max(1u, viewportWidth);
        var newH = Math.Max(1u, viewportHeight);
        if (newW == ViewportWidth && newH == ViewportHeight)
        {
            return;
        }

        RetireViewportTargets();

        ViewportWidth = newW;
        ViewportHeight = newH;
        var div = (uint)MarchScale;
        MarchWidth = (newW + div - 1u) / div;
        MarchHeight = (newH + div - 1u) / div;

        AllocateViewportTargets();
        hasMarchHistory = false;
        prevHistorySlot = 0;
        Array.Clear(resolvedSlotPerFrame);
        Array.Clear(emitterCountPerFrame);
        Array.Clear(hasFluidPerFrame);
        Array.Clear(slotHasMarchOutput);
    }

    internal static void SanitizeEmittersAndComputeBounds(
        ReadOnlySpan<VolumetricEmitterGpu> emitters,
        Span<VolumetricEmitterGpu> dst,
        out int validCount,
        out Vector3 activeMin,
        out Vector3 activeMax)
    {
        validCount = 0;
        var hasActiveBounds = false;
        activeMin = new Vector3(float.MaxValue);
        activeMax = new Vector3(float.MinValue);

        for (var i = 0; i < emitters.Length && validCount < dst.Length; i++)
        {
            ref readonly var e = ref emitters[i];
            if (!float.IsFinite(e.Density) || e.Density <= 1e-5f ||
                !IsFiniteVec3(e.PosA) || !IsFiniteVec3(e.PosB) ||
                !float.IsFinite(e.RadiusA) || !float.IsFinite(e.RadiusB))
            {
                continue;
            }

            var safeRadiusA = Math.Clamp(e.RadiusA, 0f, 1e5f);
            var safeRadiusB = Math.Clamp(e.RadiusB, 0f, 1e5f);
            var safeDensity = Math.Clamp(e.Density, 0f, 65504f);
            var safeTempK = float.IsFinite(e.TempK) ? Math.Clamp(e.TempK, 0f, 65504f) : 0f;
            var safePhaseG = float.IsFinite(e.PhaseG) ? Math.Clamp(e.PhaseG, -0.999f, 0.999f) : 0f;
            var safeBoost = float.IsFinite(e.EmissiveBoost) ? Math.Clamp(e.EmissiveBoost, 0f, 65504f) : 0f;
            var safeTint = new Vector3(
                float.IsFinite(e.Tint.X) ? Math.Clamp(e.Tint.X, 0f, 65504f) : 0f,
                float.IsFinite(e.Tint.Y) ? Math.Clamp(e.Tint.Y, 0f, 65504f) : 0f,
                float.IsFinite(e.Tint.Z) ? Math.Clamp(e.Tint.Z, 0f, 65504f) : 0f);

            dst[validCount++] = new VolumetricEmitterGpu
            {
                PosA = e.PosA,
                RadiusA = safeRadiusA,
                PosB = e.PosB,
                TempK = safeTempK,
                Density = safeDensity,
                RadiusB = safeRadiusB,
                PhaseG = safePhaseG,
                TypeAndFlags = e.TypeAndFlags,
                Tint = safeTint,
                EmissiveBoost = safeBoost,
            };

            var maxR = MathF.Max(safeRadiusA, safeRadiusB);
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
    }

    private static bool IsFiniteVec3(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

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
        var cloudsEnabled = clouds.Enabled != 0u;

        // Wire internal noise/weather SRVs into cloud params only when clouds are enabled.
        clouds.ShapeNoiseSrv = cloudsEnabled ? shapeNoiseSrv.Index : BindlessSrv.InvalidIndex;
        clouds.DetailNoiseSrv = cloudsEnabled ? detailNoiseSrv.Index : BindlessSrv.InvalidIndex;
        clouds.WeatherMapSrv = cloudsEnabled ? weatherMapSrv.Index : BindlessSrv.InvalidIndex;

        // Validate/sanitize emitters and compute tight world-space bounding box for empty-space ray skipping.
        SanitizeEmittersAndComputeBounds(
            emitters,
            sanitizedEmitters,
            out var emitterCount,
            out var activeMin,
            out var activeMax);

        var currHistory = frameSlotIndex;
        var useHistory = hasMarchHistory && prevHistorySlot != currHistory;
        var prevHistory = useHistory ? prevHistorySlot : currHistory;
        var hasFluid = fluidPass is not null && fluidPass.ActiveBrickCount > 0u;

        var frameParams = new VolumetricFrameParamsGpu
        {
            HeightFog = heightFog,
            Clouds = clouds,
            Atmosphere = atmospherePass.GetParams(frameSlotIndex),
            CascadeOriginSize0 = cfg.GetCascadeOriginSize(0, cameraPos),
            CascadeOriginSize1 = cfg.GetCascadeOriginSize(1, cameraPos),
            CascadeOriginSize2 = cfg.GetCascadeOriginSize(2, cameraPos),
            IndirectionSrv0 = indirectionSrvs[frameSlotIndex, 0].Index,
            IndirectionSrv1 = indirectionSrvs[frameSlotIndex, 1].Index,
            IndirectionSrv2 = indirectionSrvs[frameSlotIndex, 2].Index,
            BrickEnabled = emitterCount > 0 ? 1u : 0u,
            IndirectionUav0 = indirectionUavs[frameSlotIndex, 0].Index,
            IndirectionUav1 = indirectionUavs[frameSlotIndex, 1].Index,
            IndirectionUav2 = indirectionUavs[frameSlotIndex, 2].Index,
            BrickAllocUav = brickAllocUav[frameSlotIndex].Index,
            BrickDensitySrv = brickDensitySrv[frameSlotIndex].Index,
            BrickColorSrv = brickColorSrv[frameSlotIndex].Index,
            BrickDensityUav = brickDensityUav[frameSlotIndex].Index,
            BrickColorUav = brickColorUav[frameSlotIndex].Index,
            CoarseDensitySrv = coarseDensitySrv[frameSlotIndex].Index,
            CoarseColorSrv = coarseColorSrv[frameSlotIndex].Index,
            CoarseDensityUav = coarseDensityUav[frameSlotIndex].Index,
            CoarseColorUav = coarseColorUav[frameSlotIndex].Index,
            MarchWidth = MarchWidth,
            MarchHeight = MarchHeight,
            MarchScale = (uint)MarchScale,
            WrapSamplerIdx = wrapSampler.Index,
            ZNear = DefaultZNear,
            ZFar = clampedZFar,
            BlueNoiseSrv = blueNoise.SrvIndex,
            MarchResultUav = marchResultUav[frameSlotIndex].Index,
            MarchResultSrv = marchResultSrv[frameSlotIndex].Index,
            MarchDepthUav = marchDepthUavs[currHistory].Index,
            MarchDepthSrv = marchDepthSrvs[currHistory].Index,
            DepthSrv = depthSrv.Index,
            LightCount = lightCount,
            ViewportWidth = ViewportWidth,
            ViewportHeight = ViewportHeight,
            FrameIndex = frameIndex,
            ClampSamplerIdx = clampSampler.Index,
            EmitterCount = (uint)emitterCount,
            BrickAllocListUav = brickAllocListUav[frameSlotIndex].Index,
            BrickIndirectArgsUav = brickIndirectArgsUav[frameSlotIndex].Index,
            SunDir = AtmospherePass.SafeNormalizeDirection(sunDir),
            SunIntensity = sunIntensity,
            SunColor = sunColor ?? new Vector3(1.0f, 0.97f, 0.92f),
            TimeSeconds = timeSeconds,
            ActiveBoundsMin = new Vector4(activeMin, 0f),
            ActiveBoundsMax = new Vector4(activeMax, 0f),
            BrickAllocSrv = brickAllocSrv[frameSlotIndex].Index,
            MarchHistorySrv = useHistory ? marchHistorySrvs[prevHistory].Index : BindlessSrv.InvalidIndex,
            MarchHistoryUav = marchHistoryUavs[currHistory].Index,
            PrevMarchDepthSrv = useHistory ? marchDepthSrvs[prevHistory].Index : BindlessSrv.InvalidIndex,
            HasMarchHistory = useHistory ? 1u : 0u,
            ResolvedMarchSrv = marchHistorySrvs[currHistory].Index,
            ShadowDataSrv = shadowDataSrv?.Index ?? BindlessSrv.Invalid.Index,
            LightBufferSrv = lightBufferSrv?.Index ?? BindlessSrv.Invalid.Index,
            FluidScatterSrv = hasFluid ? fluidScatterSrv[frameSlotIndex].Index : BindlessSrv.InvalidIndex,
            FluidSpanSrv = hasFluid ? fluidSpanSrv[frameSlotIndex].Index : BindlessSrv.InvalidIndex,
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
            fixed (VolumetricEmitterGpu* src = sanitizedEmitters)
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
        var slotAllocCounter = brickAllocCounter[frameSlotIndex]!;
        var slotIndirectArgs = brickIndirectArgs[frameSlotIndex]!;
        var slotCoarseDensity = coarseDensityTex[frameSlotIndex]!;
        var slotCoarseColor = coarseColorTex[frameSlotIndex]!;
        var slotAllocList = brickAllocList[frameSlotIndex]!;
        var slotBrickDensity = brickDensityAtlas[frameSlotIndex]!;
        var slotBrickColor = brickColorAtlas[frameSlotIndex]!;
        var slotFluidScatter = fluidScatterTex[frameSlotIndex]!;
        var slotFluidSpan = fluidSpanTex[frameSlotIndex]!;
        var slotMarchResult = marchResultTex[frameSlotIndex]!;
        var slotAtmoTrans = atmospherePass.GetTransmittanceTex(frameSlotIndex);
        var slotAtmoMulti = atmospherePass.GetMultiScatteringTex(frameSlotIndex);
        var slotAtmoSky = atmospherePass.GetSkyViewTex(frameSlotIndex);

        slotAllocCounter.Transition(commandList, ResourceStates.CopyDest);
        slotIndirectArgs.Transition(commandList, ResourceStates.CopyDest);
        commandList.CopyBufferRegion(slotAllocCounter.Resource, 0, zeroCounterUpload!, 0, 4);
        commandList.CopyBufferRegion(slotIndirectArgs.Resource, 0, zeroIndirectArgsUpload!, 0, 12);
        slotAllocCounter.Transition(commandList, ResourceStates.UnorderedAccess);
        slotIndirectArgs.Transition(commandList, ResourceStates.UnorderedAccess);

        for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
        {
            indirectionGrids[frameSlotIndex, c]!.Transition(commandList, ResourceStates.UnorderedAccess);
        }
        slotCoarseDensity.Transition(commandList, ResourceStates.UnorderedAccess);
        slotCoarseColor.Transition(commandList, ResourceStates.UnorderedAccess);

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
            commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(indirectionGrids[frameSlotIndex, c]!.Resource)));
        }
        commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(slotCoarseDensity.Resource)));
        commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(slotCoarseColor.Resource)));

        if (emitterCount > 0)
        {
            slotAllocList.Transition(commandList, ResourceStates.UnorderedAccess);
            slotBrickDensity.Transition(commandList, ResourceStates.UnorderedAccess);
            slotBrickColor.Transition(commandList, ResourceStates.UnorderedAccess);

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
                    commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(slotAllocCounter.Resource)));
                    commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(slotAllocList.Resource)));
                    commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(slotIndirectArgs.Resource)));
                }
            }

            // Phase 2: ExecuteIndirect fills ONLY the allocated bricks (N <= 512 threadgroups of 8x8x8).
            commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(slotAllocList.Resource)));
            slotIndirectArgs.Transition(commandList, ResourceStates.IndirectArgument);
            commandList.SetPipelineState(fillAllocatedBricksPso!);
            rcBrick.D = 0u;
            commandList.SetComputeRoot32BitConstants(0, 4, &rcBrick, 0);
            commandList.ExecuteIndirect(dispatchIndirectSig!, 1, slotIndirectArgs.Resource, 0, null, 0);

            slotBrickDensity.Transition(commandList, ResourceStates.NonPixelShaderResource);
            slotBrickColor.Transition(commandList, ResourceStates.NonPixelShaderResource);
            slotAllocList.Transition(commandList, ResourceStates.Common);
        }
        for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
        {
            indirectionGrids[frameSlotIndex, c]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
        slotCoarseDensity.Transition(commandList, ResourceStates.NonPixelShaderResource);
        slotCoarseColor.Transition(commandList, ResourceStates.NonPixelShaderResource);
        slotAllocCounter.Transition(commandList, ResourceStates.NonPixelShaderResource);

        // 4. Unified per-pixel raymarch (Full or Half resolution)
        if (hasFluid)
        {
            fluidPass!.TransitionForVolumeRead(commandList);
            slotFluidScatter.Transition(commandList, ResourceStates.UnorderedAccess);
            slotFluidSpan.Transition(commandList, ResourceStates.UnorderedAccess);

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
                OutFluidScatterUav = fluidScatterUav[frameSlotIndex].Index,
                OutFluidSpanUav = fluidSpanUav[frameSlotIndex].Index,
            };
            commandList.SetComputeRoot32BitConstants(0, 12, &rcFluid, 0);
            commandList.Dispatch((MarchWidth + 7u) / 8u, (MarchHeight + 7u) / 8u, 1);

            slotFluidScatter.Transition(commandList, ResourceStates.NonPixelShaderResource);
            slotFluidSpan.Transition(commandList, ResourceStates.NonPixelShaderResource);
            fluidPass.RestoreFromVolumeRead(commandList);
        }

        if (cloudsEnabled)
        {
            shapeNoiseTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
            detailNoiseTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
            weatherMapTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
        slotAtmoTrans.Transition(commandList, ResourceStates.NonPixelShaderResource);
        slotAtmoMulti.Transition(commandList, ResourceStates.NonPixelShaderResource);
        slotAtmoSky.Transition(commandList, ResourceStates.NonPixelShaderResource);
        slotMarchResult.Transition(commandList, ResourceStates.UnorderedAccess);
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
        slotMarchResult.Transition(commandList, ResourceStates.NonPixelShaderResource);
        marchDepthTex[currHistory]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        if (useHistory)
        {
            marchHistoryTex[prevHistory]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
            marchDepthTex[prevHistory]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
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
        hasFluidPerFrame[frameSlotIndex] = hasFluid;
        slotHasMarchOutput[frameSlotIndex] = true;
        prevHistorySlot = currHistory;
        hasMarchHistory = true;

        // Restore all cross-queue resources to Common.
        if (hasFluid)
        {
            slotFluidSpan.Transition(commandList, ResourceStates.Common);
            slotFluidScatter.Transition(commandList, ResourceStates.Common);
        }
        marchHistoryTex[currHistory]!.Transition(commandList, ResourceStates.Common);
        if (useHistory)
        {
            marchDepthTex[prevHistory]!.Transition(commandList, ResourceStates.Common);
            marchHistoryTex[prevHistory]!.Transition(commandList, ResourceStates.Common);
        }
        marchDepthTex[currHistory]!.Transition(commandList, ResourceStates.Common);
        slotMarchResult.Transition(commandList, ResourceStates.Common);
        slotAtmoSky.Transition(commandList, ResourceStates.Common);
        slotAtmoMulti.Transition(commandList, ResourceStates.Common);
        slotAtmoTrans.Transition(commandList, ResourceStates.Common);
        if (cloudsEnabled)
        {
            weatherMapTex!.Transition(commandList, ResourceStates.Common);
            detailNoiseTex!.Transition(commandList, ResourceStates.Common);
            shapeNoiseTex!.Transition(commandList, ResourceStates.Common);
        }
        if (emitterCount > 0)
        {
            slotBrickDensity.Transition(commandList, ResourceStates.Common);
            slotBrickColor.Transition(commandList, ResourceStates.Common);
        }
        slotCoarseColor.Transition(commandList, ResourceStates.Common);
        slotCoarseDensity.Transition(commandList, ResourceStates.Common);
        for (var c = VolumetricBrickmapConfig.CascadeCount - 1; c >= 0; c--)
        {
            indirectionGrids[frameSlotIndex, c]!.Transition(commandList, ResourceStates.Common);
        }
        slotAllocCounter.Transition(commandList, ResourceStates.Common);
        slotIndirectArgs.Transition(commandList, ResourceStates.Common);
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
        if (!slotHasMarchOutput[frameSlotIndex])
        {
            pbrPass.HdrColor.Transition(
                commandList,
                useExternalSrc
                    ? (ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource)
                    : ResourceStates.NonPixelShaderResource);
            return;
        }

        var resolvedSlot = resolvedSlotPerFrame[frameSlotIndex];
        var fullResBricks = MarchScale != VolumetricMarchScale.Full && emitterCountPerFrame[frameSlotIndex] > 0;
        var resolveFluidInHalf = MarchScale != VolumetricMarchScale.Full && hasFluidPerFrame[frameSlotIndex];
        var slotCoarseDensity = coarseDensityTex[frameSlotIndex]!;
        var slotCoarseColor = coarseColorTex[frameSlotIndex]!;
        var slotBrickDensity = brickDensityAtlas[frameSlotIndex]!;
        var slotBrickColor = brickColorAtlas[frameSlotIndex]!;
        var slotAllocCounter = brickAllocCounter[frameSlotIndex]!;
        var slotFluidScatter = fluidScatterTex[frameSlotIndex]!;
        var slotFluidSpan = fluidSpanTex[frameSlotIndex]!;

        marchHistoryTex[resolvedSlot]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        marchDepthTex[resolvedSlot]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        if (resolveFluidInHalf)
        {
            slotFluidScatter.Transition(commandList, ResourceStates.NonPixelShaderResource);
            slotFluidSpan.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
        if (fullResBricks)
        {
            for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
            {
                indirectionGrids[frameSlotIndex, c]!.Transition(commandList, ResourceStates.NonPixelShaderResource);
            }
            slotCoarseDensity.Transition(commandList, ResourceStates.NonPixelShaderResource);
            slotCoarseColor.Transition(commandList, ResourceStates.NonPixelShaderResource);
            slotBrickDensity.Transition(commandList, ResourceStates.NonPixelShaderResource);
            slotBrickColor.Transition(commandList, ResourceStates.NonPixelShaderResource);
            slotAllocCounter.Transition(commandList, ResourceStates.NonPixelShaderResource);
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
            slotAllocCounter.Transition(commandList, ResourceStates.Common);
            slotBrickColor.Transition(commandList, ResourceStates.Common);
            slotBrickDensity.Transition(commandList, ResourceStates.Common);
            slotCoarseColor.Transition(commandList, ResourceStates.Common);
            slotCoarseDensity.Transition(commandList, ResourceStates.Common);
            for (var c = VolumetricBrickmapConfig.CascadeCount - 1; c >= 0; c--)
            {
                indirectionGrids[frameSlotIndex, c]!.Transition(commandList, ResourceStates.Common);
            }
        }
        if (resolveFluidInHalf)
        {
            slotFluidSpan.Transition(commandList, ResourceStates.Common);
            slotFluidScatter.Transition(commandList, ResourceStates.Common);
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

    private void AllocateViewportTargets()
    {
        for (var i = 0; i < frameCount; i++)
        {
            (fluidScatterTex[i], fluidScatterSrv[i], fluidScatterUav[i]) = CreateTex2D(
                device, Format.R16G16B16A16_Float, MarchWidth, MarchHeight, $"Fensalir.VolumetricFluidScatter[{i}]");
            (fluidSpanTex[i], fluidSpanSrv[i], fluidSpanUav[i]) = CreateTex2D(
                device, Format.R32_Float, MarchWidth, MarchHeight, $"Fensalir.VolumetricFluidSpan[{i}]");
            (marchResultTex[i], marchResultSrv[i], marchResultUav[i]) = CreateTex2D(
                device, Format.R16G16B16A16_Float, MarchWidth, MarchHeight, $"Fensalir.VolumetricMarchResult[{i}]");
        }
        for (var h = 0; h < frameCount; h++)
        {
            (marchHistoryTex[h], marchHistorySrvs[h], marchHistoryUavs[h]) = CreateTex2D(
                device, Format.R16G16B16A16_Float, MarchWidth, MarchHeight, $"Fensalir.VolumetricMarchHistory[{h}]");
            (marchDepthTex[h], marchDepthSrvs[h], marchDepthUavs[h]) = CreateTex2D(
                device, Format.R32_Float, MarchWidth, MarchHeight, $"Fensalir.VolumetricMarchDepth[{h}]");
        }
    }

    private void RetireViewportTargets()
    {
        for (var h = 0; h < frameCount; h++)
        {
            if (marchDepthUavs[h].IsValid) { bindless.Retire(marchDepthUavs[h]); marchDepthUavs[h] = BindlessUav.Invalid; }
            if (marchDepthSrvs[h].IsValid) { bindless.Retire(marchDepthSrvs[h]); marchDepthSrvs[h] = BindlessSrv.Invalid; }
            if (marchDepthTex[h] is not null) { bindless.RetireResource(marchDepthTex[h]); marchDepthTex[h] = null; }

            if (marchHistoryUavs[h].IsValid) { bindless.Retire(marchHistoryUavs[h]); marchHistoryUavs[h] = BindlessUav.Invalid; }
            if (marchHistorySrvs[h].IsValid) { bindless.Retire(marchHistorySrvs[h]); marchHistorySrvs[h] = BindlessSrv.Invalid; }
            if (marchHistoryTex[h] is not null) { bindless.RetireResource(marchHistoryTex[h]); marchHistoryTex[h] = null; }
        }

        for (var i = 0; i < frameCount; i++)
        {
            if (marchResultUav[i].IsValid) { bindless.Retire(marchResultUav[i]); marchResultUav[i] = BindlessUav.Invalid; }
            if (marchResultSrv[i].IsValid) { bindless.Retire(marchResultSrv[i]); marchResultSrv[i] = BindlessSrv.Invalid; }
            if (marchResultTex[i] is not null) { bindless.RetireResource(marchResultTex[i]); marchResultTex[i] = null; }

            if (fluidSpanUav[i].IsValid) { bindless.Retire(fluidSpanUav[i]); fluidSpanUav[i] = BindlessUav.Invalid; }
            if (fluidSpanSrv[i].IsValid) { bindless.Retire(fluidSpanSrv[i]); fluidSpanSrv[i] = BindlessSrv.Invalid; }
            if (fluidSpanTex[i] is not null) { bindless.RetireResource(fluidSpanTex[i]); fluidSpanTex[i] = null; }

            if (fluidScatterUav[i].IsValid) { bindless.Retire(fluidScatterUav[i]); fluidScatterUav[i] = BindlessUav.Invalid; }
            if (fluidScatterSrv[i].IsValid) { bindless.Retire(fluidScatterSrv[i]); fluidScatterSrv[i] = BindlessSrv.Invalid; }
            if (fluidScatterTex[i] is not null) { bindless.RetireResource(fluidScatterTex[i]); fluidScatterTex[i] = null; }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        RetireViewportTargets();

        bindless.RetireResource(zeroIndirectArgsUpload);
        bindless.RetireResource(zeroCounterUpload);

        for (var i = 0; i < frameCount; i++)
        {
            if (emitterSrvs[i].IsValid) { bindless.Retire(emitterSrvs[i]); emitterSrvs[i] = BindlessSrv.Invalid; }
            if (emitterBuffers[i] is not null) { bindless.RetireResource(emitterBuffers[i]); emitterBuffers[i] = null; }

            if (paramsSrvs[i].IsValid) { bindless.Retire(paramsSrvs[i]); paramsSrvs[i] = BindlessSrv.Invalid; }
            if (paramsBuffers[i] is not null) { bindless.RetireResource(paramsBuffers[i]); paramsBuffers[i] = null; }

            if (brickIndirectArgsUav[i].IsValid) { bindless.Retire(brickIndirectArgsUav[i]); brickIndirectArgsUav[i] = BindlessUav.Invalid; }
            if (brickIndirectArgs[i] is not null) { bindless.RetireResource(brickIndirectArgs[i]); brickIndirectArgs[i] = null; }

            if (brickAllocListUav[i].IsValid) { bindless.Retire(brickAllocListUav[i]); brickAllocListUav[i] = BindlessUav.Invalid; }
            if (brickAllocList[i] is not null) { bindless.RetireResource(brickAllocList[i]); brickAllocList[i] = null; }

            if (brickAllocUav[i].IsValid) { bindless.Retire(brickAllocUav[i]); brickAllocUav[i] = BindlessUav.Invalid; }
            if (brickAllocSrv[i].IsValid) { bindless.Retire(brickAllocSrv[i]); brickAllocSrv[i] = BindlessSrv.Invalid; }
            if (brickAllocCounter[i] is not null) { bindless.RetireResource(brickAllocCounter[i]); brickAllocCounter[i] = null; }

            if (brickColorUav[i].IsValid) { bindless.Retire(brickColorUav[i]); brickColorUav[i] = BindlessUav.Invalid; }
            if (brickColorSrv[i].IsValid) { bindless.Retire(brickColorSrv[i]); brickColorSrv[i] = BindlessSrv.Invalid; }
            if (brickColorAtlas[i] is not null) { bindless.RetireResource(brickColorAtlas[i]); brickColorAtlas[i] = null; }

            if (brickDensityUav[i].IsValid) { bindless.Retire(brickDensityUav[i]); brickDensityUav[i] = BindlessUav.Invalid; }
            if (brickDensitySrv[i].IsValid) { bindless.Retire(brickDensitySrv[i]); brickDensitySrv[i] = BindlessSrv.Invalid; }
            if (brickDensityAtlas[i] is not null) { bindless.RetireResource(brickDensityAtlas[i]); brickDensityAtlas[i] = null; }

            if (coarseColorUav[i].IsValid) { bindless.Retire(coarseColorUav[i]); coarseColorUav[i] = BindlessUav.Invalid; }
            if (coarseColorSrv[i].IsValid) { bindless.Retire(coarseColorSrv[i]); coarseColorSrv[i] = BindlessSrv.Invalid; }
            if (coarseColorTex[i] is not null) { bindless.RetireResource(coarseColorTex[i]); coarseColorTex[i] = null; }

            if (coarseDensityUav[i].IsValid) { bindless.Retire(coarseDensityUav[i]); coarseDensityUav[i] = BindlessUav.Invalid; }
            if (coarseDensitySrv[i].IsValid) { bindless.Retire(coarseDensitySrv[i]); coarseDensitySrv[i] = BindlessSrv.Invalid; }
            if (coarseDensityTex[i] is not null) { bindless.RetireResource(coarseDensityTex[i]); coarseDensityTex[i] = null; }

            for (var c = 0; c < VolumetricBrickmapConfig.CascadeCount; c++)
            {
                if (indirectionUavs[i, c].IsValid) { bindless.Retire(indirectionUavs[i, c]); indirectionUavs[i, c] = BindlessUav.Invalid; }
                if (indirectionSrvs[i, c].IsValid) { bindless.Retire(indirectionSrvs[i, c]); indirectionSrvs[i, c] = BindlessSrv.Invalid; }
                if (indirectionGrids[i, c] is not null) { bindless.RetireResource(indirectionGrids[i, c]); indirectionGrids[i, c] = null; }
            }
        }

        if (weatherMapUav.IsValid) { bindless.Retire(weatherMapUav); weatherMapUav = BindlessUav.Invalid; }
        if (weatherMapSrv.IsValid) { bindless.Retire(weatherMapSrv); weatherMapSrv = BindlessSrv.Invalid; }
        if (weatherMapTex is not null) { bindless.RetireResource(weatherMapTex); weatherMapTex = null; }

        if (detailNoiseUav.IsValid) { bindless.Retire(detailNoiseUav); detailNoiseUav = BindlessUav.Invalid; }
        if (detailNoiseSrv.IsValid) { bindless.Retire(detailNoiseSrv); detailNoiseSrv = BindlessSrv.Invalid; }
        if (detailNoiseTex is not null) { bindless.RetireResource(detailNoiseTex); detailNoiseTex = null; }

        if (shapeNoiseUav.IsValid) { bindless.Retire(shapeNoiseUav); shapeNoiseUav = BindlessUav.Invalid; }
        if (shapeNoiseSrv.IsValid) { bindless.Retire(shapeNoiseSrv); shapeNoiseSrv = BindlessSrv.Invalid; }
        if (shapeNoiseTex is not null) { bindless.RetireResource(shapeNoiseTex); shapeNoiseTex = null; }

        if (wrapSampler.IsValid) { bindless.Retire(wrapSampler); wrapSampler = BindlessSampler.Invalid; }
        if (clampSampler.IsValid) { bindless.Retire(clampSampler); clampSampler = BindlessSampler.Invalid; }

        bindless.RetireResource(dispatchIndirectSig);
        lock (resolveBricksPsoLock)
        {
            if (resolveBricksPso is not null)
            {
                bindless.RetireResource(resolveBricksPso);
                resolveBricksPso = null;
            }
        }
        bindless.RetireResource(resolveNoBricksPso);
        bindless.RetireResource(temporalPso);
        lock (marchBricksPsoLock)
        {
            if (marchBricksPso is not null)
            {
                bindless.RetireResource(marchBricksPso);
                marchBricksPso = null;
            }
        }
        bindless.RetireResource(marchNoBricksPso);
        bindless.RetireResource(fluidMarchPso);
        bindless.RetireResource(fillAllocatedBricksPso);
        bindless.RetireResource(allocateBricksPso);
        bindless.RetireResource(clearIndirectionPso);
        bindless.RetireResource(weatherMapPso);
        bindless.RetireResource(cloudNoisePso);

        bindless.RetireResource(ownedBlueNoise);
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
