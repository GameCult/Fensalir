using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Single SM 6.6 bindless unified volumetric marcher integrating:
/// 1. Analytic height fog / Aetheria nebula (<see cref="HeightFogParamsGpu"/>)
/// 2. Sparse 32x16x32 brickmap emitters with 6^3 interior + 1-voxel apron in a 64^3 atlas
/// 3. Nubis spherical-shell clouds + cirrus (128^3 shape + 32^3 detail + 256^2 weather map)
/// 4. Hillaire 2020 aerial perspective (reading <see cref="AtmospherePass"/> LUTs) with zero clear-sky double-counting.
/// All cross-queue resources are created in and always restored to <see cref="ResourceStates.Common"/>.
/// </summary>
public sealed unsafe class VolumetricPass : IDisposable
{
    public const uint FroxelDimX = 160;
    public const uint FroxelDimY = 90;
    public const uint FroxelDimZ = 64;
    public const float DefaultZNear = 0.25f;
    public const float DefaultZFar = 500.0f;

    public const uint ShapeNoiseDim = 128;
    public const uint DetailNoiseDim = 32;
    public const uint WeatherMapDim = 256;

    private readonly BindlessHeap bindless;
    private readonly int frameCount;
    private readonly int maxEmitters;

    private readonly ID3D12PipelineState? cloudNoisePso;
    private readonly ID3D12PipelineState? weatherMapPso;
    private readonly ID3D12PipelineState? clearIndirectionPso;
    private readonly ID3D12PipelineState? injectEmittersPso;
    private readonly ID3D12PipelineState? froxelInjectPso;
    private readonly ID3D12PipelineState? froxelIntegratePso;
    private readonly ID3D12PipelineState? resolvePso;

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

    // Sparse brickmap resources
    private D3D12TrackedResource? indirectionGrid;
    private BindlessSrv indirectionSrv = BindlessSrv.Invalid;
    private BindlessUav indirectionUav = BindlessUav.Invalid;

    private D3D12TrackedResource? brickDensityAtlas;
    private BindlessSrv brickDensitySrv = BindlessSrv.Invalid;
    private BindlessUav brickDensityUav = BindlessUav.Invalid;

    private D3D12TrackedResource? brickColorAtlas;
    private BindlessSrv brickColorSrv = BindlessSrv.Invalid;
    private BindlessUav brickColorUav = BindlessUav.Invalid;

    private D3D12TrackedResource? brickAllocCounter;
    private BindlessUav brickAllocUav = BindlessUav.Invalid;
    private readonly ID3D12Resource? zeroCounterUpload;

    // Froxel grid ping-pong + integrated volume
    private readonly D3D12TrackedResource?[] froxelScatter = new D3D12TrackedResource?[2];
    private readonly BindlessSrv[] froxelScatterSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly BindlessUav[] froxelScatterUavs = [BindlessUav.Invalid, BindlessUav.Invalid];

    private D3D12TrackedResource? froxelIntegrated;
    private BindlessSrv froxelIntegratedSrv = BindlessSrv.Invalid;
    private BindlessUav froxelIntegratedUav = BindlessUav.Invalid;

    // Per-frame upload buffers
    private readonly ID3D12Resource?[] paramsBuffers;
    private readonly BindlessSrv[] paramsSrvs;
    private readonly ID3D12Resource?[] emitterBuffers;
    private readonly BindlessSrv[] emitterSrvs;

    private bool cloudNoiseBaked;
    private bool hasHistory;
    private int activeScatterIndex;
    private bool disposed;

    public VolumetricPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint viewportWidth,
        uint viewportHeight,
        int maxEmitters = 128,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEmitters, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 1);

        ViewportWidth = Math.Max(1u, viewportWidth);
        ViewportHeight = Math.Max(1u, viewportHeight);
        this.maxEmitters = maxEmitters;
        this.frameCount = frameCount;

        paramsBuffers = new ID3D12Resource?[frameCount];
        paramsSrvs = new BindlessSrv[frameCount];
        emitterBuffers = new ID3D12Resource?[frameCount];
        emitterSrvs = new BindlessSrv[frameCount];
        Array.Fill(paramsSrvs, BindlessSrv.Invalid);
        Array.Fill(emitterSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            cloudNoisePso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "CloudNoiseBake.cs.hlsl"), "main", "Fensalir.CloudNoisePso");
            weatherMapPso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "CloudWeatherMap.cs.hlsl"), "main", "Fensalir.CloudWeatherPso");
            clearIndirectionPso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "BrickmapInject.cs.hlsl"), "ClearIndirection", "Fensalir.BrickClearPso");
            injectEmittersPso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "BrickmapInject.cs.hlsl"), "InjectEmitters", "Fensalir.BrickInjectPso");
            froxelInjectPso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "VolumetricFroxelInject.cs.hlsl"), "main", "Fensalir.FroxelInjectPso");
            froxelIntegratePso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "VolumetricFroxelIntegrate.cs.hlsl"), "main", "Fensalir.FroxelIntegratePso");
            resolvePso = CreateComputePso(device, compiler, Path.Combine(shaderDir, "VolumetricResolve.cs.hlsl"), "main", "Fensalir.VolumetricResolvePso");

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

            // Sparse brickmap (Common)
            (indirectionGrid, indirectionSrv, indirectionUav) = CreateTex3D(
                device, Format.R32_UInt,
                VolumetricBrickmapConfig.GridX,
                VolumetricBrickmapConfig.GridY,
                VolumetricBrickmapConfig.GridZ,
                "Fensalir.BrickIndirectionGrid");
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

            // Froxel scatter ping-pong + integrated volume (Common)
            for (var i = 0; i < 2; i++)
            {
                (froxelScatter[i], froxelScatterSrvs[i], froxelScatterUavs[i]) = CreateTex3D(
                    device, Format.R16G16B16A16_Float, FroxelDimX, FroxelDimY, FroxelDimZ, $"Fensalir.FroxelScatter[{i}]");
            }
            (froxelIntegrated, froxelIntegratedSrv, froxelIntegratedUav) = CreateTex3D(
                device, Format.R16G16B16A16_Float, FroxelDimX, FroxelDimY, FroxelDimZ, "Fensalir.FroxelIntegrated");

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
    public D3D12TrackedResource IndirectionGrid => indirectionGrid!;
    public D3D12TrackedResource BrickAllocCounter => brickAllocCounter!;
    public BindlessSrv ShapeNoiseSrv => shapeNoiseSrv;
    public BindlessSrv DetailNoiseSrv => detailNoiseSrv;
    public BindlessSrv WeatherMapSrv => weatherMapSrv;

    public void ResetHistory() => hasHistory = false;

    /// <summary>
    /// Runs cloud noise bake (once), weather map update, sparse brickmap clear + emitter injection,
    /// froxel injection (local media only), and froxel integration.
    /// Can run on either <see cref="AsyncComputeQueue"/> or Direct queue.
    /// Restores all cross-queue resources to <see cref="ResourceStates.Common"/>.
    /// </summary>
    public void RecordAsyncCompute(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        BindlessSrv frameCameraSrv,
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
        float timeSeconds = 0f)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(atmospherePass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var cfg = brickmapConfig ?? VolumetricBrickmapConfig.Default;
        var prevScatterIdx = activeScatterIndex;
        var currScatterIdx = 1 - prevScatterIdx;
        activeScatterIndex = currScatterIdx;
        var effectiveHasHistory = hasHistory ? 1u : 0u;
        hasHistory = true;

        var emitterCount = Math.Min(emitters.Length, maxEmitters);

        // Wire internal noise/weather SRVs into cloud params
        clouds.ShapeNoiseSrv = shapeNoiseSrv.Index;
        clouds.DetailNoiseSrv = detailNoiseSrv.Index;
        clouds.WeatherMapSrv = weatherMapSrv.Index;

        var frameParams = new VolumetricFrameParamsGpu
        {
            HeightFog = heightFog,
            Clouds = clouds,
            Atmosphere = atmospherePass.Params,
            BrickOrigin = cfg.Origin,
            BrickWorldSize = cfg.BrickWorldSize,
            IndirectionSrv = indirectionSrv.Index,
            BrickDensitySrv = brickDensitySrv.Index,
            BrickColorSrv = brickColorSrv.Index,
            BrickEnabled = emitterCount > 0 ? 1u : 0u,
            IndirectionUav = indirectionUav.Index,
            BrickDensityUav = brickDensityUav.Index,
            BrickColorUav = brickColorUav.Index,
            BrickAllocUav = brickAllocUav.Index,
            FroxelDimX = FroxelDimX,
            FroxelDimY = FroxelDimY,
            FroxelDimZ = FroxelDimZ,
            WrapSamplerIdx = wrapSampler.Index,
            ZNear = DefaultZNear,
            ZFar = DefaultZFar,
            FroxelPrevSrv = froxelScatterSrvs[prevScatterIdx].Index,
            FroxelScatterUav = froxelScatterUavs[currScatterIdx].Index,
            FroxelIntegratedSrv = froxelIntegratedSrv.Index,
            LightCount = lightCount,
            ViewportWidth = ViewportWidth,
            ViewportHeight = ViewportHeight,
            FrameIndex = frameIndex,
            HasHistory = effectiveHasHistory,
            ClampSamplerIdx = clampSampler.Index,
            EmitterCount = (uint)emitterCount,
            SunDir = Vector3.Normalize(sunDir),
            SunIntensity = sunIntensity,
            SunColor = sunColor ?? new Vector3(1.0f, 0.97f, 0.92f),
            TimeSeconds = timeSeconds,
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

        // 1. Bake 128^3 shape + 32^3 detail noise once
        if (!cloudNoiseBaked)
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
        if (clouds.Enabled != 0u)
        {
            weatherMapTex!.Transition(commandList, ResourceStates.UnorderedAccess);
            commandList.SetPipelineState(weatherMapPso!);
            var rcWeather = new TwoUints { A = paramsSrvIdx, B = weatherMapUav.Index };
            commandList.SetComputeRoot32BitConstants(0, 2, &rcWeather, 0);
            commandList.Dispatch((WeatherMapDim + 7u) / 8u, (WeatherMapDim + 7u) / 8u, 1);
            weatherMapTex.Transition(commandList, ResourceStates.Common);
        }

        // 3. Clear brickmap indirection & counter + inject emitters
        brickAllocCounter!.Transition(commandList, ResourceStates.CopyDest);
        commandList.CopyBufferRegion(brickAllocCounter.Resource, 0, zeroCounterUpload!, 0, 4);
        brickAllocCounter.Transition(commandList, ResourceStates.UnorderedAccess);

        indirectionGrid!.Transition(commandList, ResourceStates.UnorderedAccess);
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

        commandList.ResourceBarrier(new ResourceBarrier(new ResourceUnorderedAccessViewBarrier(indirectionGrid.Resource)));

        if (emitterCount > 0)
        {
            brickDensityAtlas!.Transition(commandList, ResourceStates.UnorderedAccess);
            brickColorAtlas!.Transition(commandList, ResourceStates.UnorderedAccess);
            commandList.SetPipelineState(injectEmittersPso!);
            commandList.SetComputeRoot32BitConstants(0, 4, &rcBrick, 0);
            commandList.Dispatch(
                VolumetricBrickmapConfig.GridX,
                VolumetricBrickmapConfig.GridY,
                VolumetricBrickmapConfig.GridZ);

            brickDensityAtlas.Transition(commandList, ResourceStates.NonPixelShaderResource);
            brickColorAtlas.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
        indirectionGrid.Transition(commandList, ResourceStates.NonPixelShaderResource);

        // 4. Froxel inject (local media only: brickmap + height fog + PSSM + punctual lights)
        var prevScatter = froxelScatter[prevScatterIdx]!;
        var currScatter = froxelScatter[currScatterIdx]!;
        if (effectiveHasHistory != 0u)
        {
            prevScatter.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
        currScatter.Transition(commandList, ResourceStates.UnorderedAccess);

        commandList.SetPipelineState(froxelInjectPso!);
        var rcInject = new FourUints
        {
            A = paramsSrvIdx,
            B = frameCameraSrv.Index,
            C = shadowDataSrv?.Index ?? BindlessSrv.Invalid.Index,
            D = lightBufferSrv?.Index ?? BindlessSrv.Invalid.Index,
        };
        commandList.SetComputeRoot32BitConstants(0, 4, &rcInject, 0);
        commandList.Dispatch((FroxelDimX + 7u) / 8u, (FroxelDimY + 7u) / 8u, FroxelDimZ);

        // 5. Froxel integrate front-to-back
        currScatter.Transition(commandList, ResourceStates.NonPixelShaderResource);
        froxelIntegrated!.Transition(commandList, ResourceStates.UnorderedAccess);
        commandList.SetPipelineState(froxelIntegratePso!);
        var rcInt = new IntegrateRootConstants
        {
            FroxelScatterSrv = froxelScatterSrvs[currScatterIdx].Index,
            FroxelIntegratedUav = froxelIntegratedUav.Index,
            DimXY = (FroxelDimX & 0xFFFFu) | ((FroxelDimY & 0xFFFFu) << 16),
            DimZ = FroxelDimZ,
            ZNear = DefaultZNear,
            ZFar = DefaultZFar,
        };
        commandList.SetComputeRoot32BitConstants(0, 6, &rcInt, 0);
        commandList.Dispatch((FroxelDimX + 7u) / 8u, (FroxelDimY + 7u) / 8u, 1);

        // Restore all cross-queue resources to Common.
        froxelIntegrated.Transition(commandList, ResourceStates.Common);
        currScatter.Transition(commandList, ResourceStates.Common);
        if (effectiveHasHistory != 0u)
        {
            prevScatter.Transition(commandList, ResourceStates.Common);
        }
        if (emitterCount > 0)
        {
            brickDensityAtlas!.Transition(commandList, ResourceStates.Common);
            brickColorAtlas!.Transition(commandList, ResourceStates.Common);
        }
        indirectionGrid.Transition(commandList, ResourceStates.Common);
        brickAllocCounter.Transition(commandList, ResourceStates.Common);
    }

    /// <summary>
    /// Full-res volumetric resolve writing <see cref="PbrMeshPass.HdrColor"/> in-place.
    /// Leaves <see cref="PbrMeshPass.HdrColor"/> in <see cref="ResourceStates.NonPixelShaderResource"/>
    /// ready for <see cref="TaaPass.Record"/>, and restores all cross-queue resources to <see cref="ResourceStates.Common"/>.
    /// </summary>
    public void RecordResolve(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        BindlessSrv frameCameraSrv,
        PbrMeshPass pbrPass,
        AtmospherePass atmospherePass)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentNullException.ThrowIfNull(atmospherePass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        froxelIntegrated!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        shapeNoiseTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        detailNoiseTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        weatherMapTex!.Transition(commandList, ResourceStates.NonPixelShaderResource);
        atmospherePass.TransmittanceTex.Transition(commandList, ResourceStates.NonPixelShaderResource);
        atmospherePass.MultiScatteringTex.Transition(commandList, ResourceStates.NonPixelShaderResource);
        atmospherePass.SkyViewTex.Transition(commandList, ResourceStates.NonPixelShaderResource);

        pbrPass.DepthTarget.Transition(commandList, ResourceStates.NonPixelShaderResource);
        pbrPass.HdrColor.Transition(commandList, ResourceStates.UnorderedAccess);

        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(resolvePso!);

        var rc = new FourUints
        {
            A = paramsSrvs[frameSlotIndex].Index,
            B = frameCameraSrv.Index,
            C = pbrPass.HdrColorUav.Index,
            D = pbrPass.DepthSrv.Index,
        };
        commandList.SetComputeRoot32BitConstants(0, 4, &rc, 0);
        commandList.Dispatch((pbrPass.Width + 7u) / 8u, (pbrPass.Height + 7u) / 8u, 1);

        // Leave HdrColor ready for TaaPass and restore all cross-queue resources to Common.
        pbrPass.HdrColor.Transition(commandList, ResourceStates.NonPixelShaderResource);
        atmospherePass.SkyViewTex.Transition(commandList, ResourceStates.Common);
        atmospherePass.MultiScatteringTex.Transition(commandList, ResourceStates.Common);
        atmospherePass.TransmittanceTex.Transition(commandList, ResourceStates.Common);
        weatherMapTex.Transition(commandList, ResourceStates.Common);
        detailNoiseTex.Transition(commandList, ResourceStates.Common);
        shapeNoiseTex.Transition(commandList, ResourceStates.Common);
        froxelIntegrated.Transition(commandList, ResourceStates.Common);
    }

    private ID3D12PipelineState CreateComputePso(
        ID3D12Device device,
        DxcShaderCompiler compiler,
        string path,
        string entryPoint,
        string name)
    {
        var cs = compiler.LoadOrCompile(path, entryPoint, DxcShaderCompiler.DefaultComputeProfile);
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

        if (froxelIntegratedUav.IsValid) { bindless.Free(froxelIntegratedUav); froxelIntegratedUav = BindlessUav.Invalid; }
        if (froxelIntegratedSrv.IsValid) { bindless.Free(froxelIntegratedSrv); froxelIntegratedSrv = BindlessSrv.Invalid; }
        froxelIntegrated?.Dispose();
        froxelIntegrated = null;

        for (var i = 0; i < 2; i++)
        {
            if (froxelScatterUavs[i].IsValid) { bindless.Free(froxelScatterUavs[i]); froxelScatterUavs[i] = BindlessUav.Invalid; }
            if (froxelScatterSrvs[i].IsValid) { bindless.Free(froxelScatterSrvs[i]); froxelScatterSrvs[i] = BindlessSrv.Invalid; }
            froxelScatter[i]?.Dispose();
            froxelScatter[i] = null;
        }

        zeroCounterUpload?.Dispose();
        if (brickAllocUav.IsValid) { bindless.Free(brickAllocUav); brickAllocUav = BindlessUav.Invalid; }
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

        if (indirectionUav.IsValid) { bindless.Free(indirectionUav); indirectionUav = BindlessUav.Invalid; }
        if (indirectionSrv.IsValid) { bindless.Free(indirectionSrv); indirectionSrv = BindlessSrv.Invalid; }
        indirectionGrid?.Dispose();
        indirectionGrid = null;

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

        resolvePso?.Dispose();
        froxelIntegratePso?.Dispose();
        froxelInjectPso?.Dispose();
        injectEmittersPso?.Dispose();
        clearIndirectionPso?.Dispose();
        weatherMapPso?.Dispose();
        cloudNoisePso?.Dispose();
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
    private struct IntegrateRootConstants
    {
        public uint FroxelScatterSrv;
        public uint FroxelIntegratedUav;
        public uint DimXY;
        public uint DimZ;
        public float ZNear;
        public float ZFar;
    }
}
