using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Physical parameters for the Hillaire 2020 atmosphere LUT baker.
/// </summary>
public readonly record struct AtmospherePreset(
    Vector3 SunDir,
    Vector3 SunIlluminance,
    float PlanetRadiusM,
    float AtmosphereRadiusM,
    float ObserverAltM,
    Vector3 RayleighScattering,
    float RayleighScaleHeightM,
    Vector3 MieScattering,
    float MieScaleHeightM,
    Vector3 MieAbsorption,
    float MieG,
    Vector3 OzoneAbsorption,
    Vector3 GroundAlbedo)
{
    public static AtmospherePreset ClearSion(Vector3 sunDir) => new(
        SunDir: AtmospherePass.SafeNormalizeDirection(sunDir),
        SunIlluminance: Vector3.One,
        PlanetRadiusM: 6_360_000f,
        AtmosphereRadiusM: 6_460_000f,
        ObserverAltM: 490f,
        RayleighScattering: new Vector3(5.802e-6f, 13.558e-6f, 33.100e-6f),
        RayleighScaleHeightM: 8_000f,
        MieScattering: new Vector3(3.2e-6f, 3.2e-6f, 3.2e-6f),
        MieScaleHeightM: 1_200f,
        MieAbsorption: new Vector3(0.35e-6f, 0.35e-6f, 0.35e-6f),
        MieG: 0.78f,
        OzoneAbsorption: new Vector3(0.650e-6f, 1.881e-6f, 0.085e-6f),
        GroundAlbedo: new Vector3(0.28f, 0.24f, 0.20f));

    public static AtmospherePreset ClearDesert(Vector3 sunDir) => ClearSion(sunDir) with
    {
        ObserverAltM = 200f,
        MieScaleHeightM = 1_800f,
        MieG = 0.74f,
        MieScattering = new Vector3(10.5e-6f, 8.8e-6f, 6.6e-6f),
    };

    public static AtmospherePreset Sunset(Vector3? sunDir = null) =>
        ClearSion(sunDir ?? AtmospherePass.SafeNormalizeDirection(new Vector3(0.4f, 0.07f, -0.91f)));
}

[StructLayout(LayoutKind.Sequential)]
public struct AtmosphereParamsGpu
{
    public Vector3 SunDir;
    public float PlanetRadiusM;
    public Vector3 SunIlluminance;
    public float AtmosphereRadiusM;
    public Vector3 RayleighScattering;
    public float RayleighScaleHeightM;
    public Vector3 MieScattering;
    public float MieScaleHeightM;
    public Vector3 MieAbsorption;
    public float MieG;
    public Vector3 OzoneAbsorption;
    public float ObserverAltM;
    public Vector3 GroundAlbedo;
    public float HorizonElevRad;
    public uint TransmittanceSrv;
    public uint MultiScatteringSrv;
    public uint SkyViewSrv;
    public uint ClampSamplerIdx;
}

/// <summary>
/// GPU Hillaire 2020 atmosphere LUT baker owning Transmittance (256x64), MultiScattering (32x32),
/// and SkyView (256x128) R16G16B16A16_Float LUTs.
/// All three LUTs are created in and always rest in <see cref="ResourceStates.Common"/> so
/// <see cref="RecordComputeIfDirty"/> can run safely on either Direct or AsyncCompute queues.
/// </summary>
public sealed unsafe class AtmospherePass : IDisposable
{
    public const uint TransmittanceWidth = 256;
    public const uint TransmittanceHeight = 64;
    public const uint MultiScatteringWidth = 32;
    public const uint MultiScatteringHeight = 32;
    public const uint SkyViewWidth = 256;
    public const uint SkyViewHeight = 128;
    public const Format LutFormat = Format.R16G16B16A16_Float;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? transmittancePso;
    private readonly ID3D12PipelineState? multiScatteringPso;
    private readonly ID3D12PipelineState? skyViewPso;

    private D3D12TrackedResource? transmittanceTex;
    private D3D12TrackedResource? multiScatteringTex;
    private D3D12TrackedResource? skyViewTex;

    private BindlessSrv transmittanceSrv = BindlessSrv.Invalid;
    private BindlessUav transmittanceUav = BindlessUav.Invalid;
    private BindlessSrv multiScatteringSrv = BindlessSrv.Invalid;
    private BindlessUav multiScatteringUav = BindlessUav.Invalid;
    private BindlessSrv skyViewSrv = BindlessSrv.Invalid;
    private BindlessUav skyViewUav = BindlessUav.Invalid;
    private BindlessSampler clampSampler = BindlessSampler.Invalid;
    private BindlessSampler skyViewSampler = BindlessSampler.Invalid;

    private readonly ID3D12Resource?[] paramsBuffers;
    private readonly BindlessSrv[] paramsSrvs;
    private readonly int frameCount;

    private AtmospherePreset preset;
    private bool isDirty = true;
    private bool disposed;

    public AtmospherePass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        AtmospherePreset? initialPreset = null,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 1);
        this.frameCount = frameCount;
        paramsBuffers = new ID3D12Resource?[frameCount];
        paramsSrvs = new BindlessSrv[frameCount];
        for (var i = 0; i < frameCount; i++)
        {
            paramsSrvs[i] = BindlessSrv.Invalid;
        }

        preset = initialPreset is { } p
            ? p with { SunDir = SafeNormalizeDirection(p.SunDir) }
            : AtmospherePreset.ClearSion(new Vector3(0.35f, 0.82f, -0.45f));

        try
        {
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var shaderPath = Path.Combine(shaderDir, "AtmosphereLutBake.cs.hlsl");

            var transmittanceCs = compiler.LoadOrCompile(shaderPath, "BakeTransmittance", DxcShaderCompiler.DefaultComputeProfile);
            var multiScatCs = compiler.LoadOrCompile(shaderPath, "BakeMultiScattering", DxcShaderCompiler.DefaultComputeProfile);
            var skyViewCs = compiler.LoadOrCompile(shaderPath, "BakeSkyView", DxcShaderCompiler.DefaultComputeProfile);

            transmittancePso = fensalirDevice.Device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = transmittanceCs.ToArray(),
            });
            transmittancePso.Name = "Fensalir.AtmosphereTransmittancePso";

            multiScatteringPso = fensalirDevice.Device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = multiScatCs.ToArray(),
            });
            multiScatteringPso.Name = "Fensalir.AtmosphereMultiScatteringPso";

            skyViewPso = fensalirDevice.Device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = skyViewCs.ToArray(),
            });
            skyViewPso.Name = "Fensalir.AtmosphereSkyViewPso";

            clampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);
            skyViewSampler = bindless.AllocateSampler(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Wrap,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MinLOD = 0,
                MaxLOD = float.MaxValue,
            });

            (transmittanceTex, transmittanceSrv, transmittanceUav) = CreateLut(
                fensalirDevice.Device, TransmittanceWidth, TransmittanceHeight, "Fensalir.AtmosphereTransmittance");
            (multiScatteringTex, multiScatteringSrv, multiScatteringUav) = CreateLut(
                fensalirDevice.Device, MultiScatteringWidth, MultiScatteringHeight, "Fensalir.AtmosphereMultiScattering");
            (skyViewTex, skyViewSrv, skyViewUav) = CreateLut(
                fensalirDevice.Device, SkyViewWidth, SkyViewHeight, "Fensalir.AtmosphereSkyView");

            var paramStride = (ulong)Unsafe.SizeOf<AtmosphereParamsGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var buf = fensalirDevice.Device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(paramStride),
                    ResourceStates.GenericRead);
                buf.Name = $"Fensalir.AtmosphereParams[{i}]";
                paramsBuffers[i] = buf;
                paramsSrvs[i] = bindless.AllocateSrv(buf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = 1,
                        StructureByteStride = (uint)paramStride,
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

    public D3D12TrackedResource TransmittanceTex => transmittanceTex!;
    public D3D12TrackedResource MultiScatteringTex => multiScatteringTex!;
    public D3D12TrackedResource SkyViewTex => skyViewTex!;
    public BindlessSrv TransmittanceSrv => transmittanceSrv;
    public BindlessSrv MultiScatteringSrv => multiScatteringSrv;
    public BindlessSrv SkyViewSrv => skyViewSrv;
    public BindlessSampler ClampSampler => clampSampler;
    public uint ClampSamplerIdx => clampSampler.Index;
    public BindlessSampler SkyViewSampler => skyViewSampler;
    public uint SkyViewSamplerIdx => skyViewSampler.Index;
    public AtmospherePreset Preset => preset;
    public bool IsDirty => isDirty;

    public float HorizonElevRad
    {
        get
        {
            var observerR = preset.PlanetRadiusM + MathF.Max(preset.ObserverAltM, 1f);
            return MathF.Acos(Math.Clamp(preset.PlanetRadiusM / observerR, 0f, 1f));
        }
    }

    internal static Vector3 SafeNormalizeDirection(Vector3 dir)
    {
        if (!float.IsFinite(dir.X) || !float.IsFinite(dir.Y) || !float.IsFinite(dir.Z))
        {
            return Vector3.UnitY;
        }

        var lenSq = dir.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq <= 1e-12f)
        {
            return Vector3.UnitY;
        }

        return Vector3.Normalize(dir);
    }

    public AtmosphereParamsGpu Params => new()
    {
        SunDir = SafeNormalizeDirection(preset.SunDir),
        PlanetRadiusM = preset.PlanetRadiusM,
        SunIlluminance = preset.SunIlluminance,
        AtmosphereRadiusM = preset.AtmosphereRadiusM,
        RayleighScattering = preset.RayleighScattering,
        RayleighScaleHeightM = preset.RayleighScaleHeightM,
        MieScattering = preset.MieScattering,
        MieScaleHeightM = preset.MieScaleHeightM,
        MieAbsorption = preset.MieAbsorption,
        MieG = preset.MieG,
        OzoneAbsorption = preset.OzoneAbsorption,
        ObserverAltM = preset.ObserverAltM,
        GroundAlbedo = preset.GroundAlbedo,
        HorizonElevRad = HorizonElevRad,
        TransmittanceSrv = transmittanceSrv.Index,
        MultiScatteringSrv = multiScatteringSrv.Index,
        SkyViewSrv = skyViewSrv.Index,
        ClampSamplerIdx = clampSampler.Index,
    };

    public void SetPreset(AtmospherePreset newPreset)
    {
        var normalized = newPreset with { SunDir = SafeNormalizeDirection(newPreset.SunDir) };
        if (normalized == preset)
        {
            return;
        }

        preset = normalized;
        isDirty = true;
    }

    public void SetSunDirection(Vector3 sunDir)
    {
        var normalized = SafeNormalizeDirection(sunDir);
        if (Vector3.Dot(normalized, preset.SunDir) > 0.999999f)
        {
            return;
        }

        preset = preset with { SunDir = normalized };
        isDirty = true;
    }

    public void MarkDirty() => isDirty = true;

    /// <summary>
    /// Bakes Transmittance, MultiScattering, and SkyView LUTs if dirty.
    /// Accepts either a Direct or Compute command list; all 3 LUTs always return to
    /// <see cref="ResourceStates.Common"/> before returning.
    /// </summary>
    public bool RecordComputeIfDirty(ID3D12GraphicsCommandList commandList, int frameSlotIndex)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        if (!isDirty)
        {
            return false;
        }

        var gpuParams = Params;
        void* mapped = null;
        paramsBuffers[frameSlotIndex]!.Map(0, null, &mapped);
        *(AtmosphereParamsGpu*)mapped = gpuParams;
        paramsBuffers[frameSlotIndex]!.Unmap(0);

        var paramSrv = paramsSrvs[frameSlotIndex].Index;

        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);

        // 1. Transmittance LUT (256x64)
        transmittanceTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        commandList.SetPipelineState(transmittancePso!);
        var rcT = new BakeRootConstants
        {
            ParamsSrv = paramSrv,
            OutUav = transmittanceUav.Index,
            Width = TransmittanceWidth,
            Height = TransmittanceHeight,
        };
        commandList.SetComputeRoot32BitConstants(0, 4, &rcT, 0);
        commandList.Dispatch((TransmittanceWidth + 7) / 8, (TransmittanceHeight + 7) / 8, 1);
        transmittanceTex.Transition(commandList, ResourceStates.NonPixelShaderResource);

        // 2. MultiScattering LUT (32x32) - reads Transmittance
        multiScatteringTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        commandList.SetPipelineState(multiScatteringPso!);
        var rcM = new BakeRootConstants
        {
            ParamsSrv = paramSrv,
            OutUav = multiScatteringUav.Index,
            Width = MultiScatteringWidth,
            Height = MultiScatteringHeight,
        };
        commandList.SetComputeRoot32BitConstants(0, 4, &rcM, 0);
        commandList.Dispatch((MultiScatteringWidth + 7) / 8, (MultiScatteringHeight + 7) / 8, 1);
        multiScatteringTex.Transition(commandList, ResourceStates.NonPixelShaderResource);

        // 3. SkyView LUT (256x128) - reads Transmittance + MultiScattering
        skyViewTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        commandList.SetPipelineState(skyViewPso!);
        var rcS = new BakeRootConstants
        {
            ParamsSrv = paramSrv,
            OutUav = skyViewUav.Index,
            Width = SkyViewWidth,
            Height = SkyViewHeight,
        };
        commandList.SetComputeRoot32BitConstants(0, 4, &rcS, 0);
        commandList.Dispatch((SkyViewWidth + 7) / 8, (SkyViewHeight + 7) / 8, 1);

        // Return all 3 LUTs to Common for cross-queue safety.
        skyViewTex.Transition(commandList, ResourceStates.Common);
        multiScatteringTex.Transition(commandList, ResourceStates.Common);
        transmittanceTex.Transition(commandList, ResourceStates.Common);

        isDirty = false;
        return true;
    }

    private (D3D12TrackedResource Tex, BindlessSrv Srv, BindlessUav Uav) CreateLut(
        ID3D12Device device,
        uint width,
        uint height,
        string name)
    {
        var desc = ResourceDescription.Texture2D(
            LutFormat,
            width,
            height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.AllowUnorderedAccess);
        var res = device.CreateCommittedResource(
            HeapType.Default,
            desc,
            ResourceStates.Common);
        res.Name = name;

        var tracked = new D3D12TrackedResource(res, ResourceStates.Common, name);
        var srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
        {
            Format = LutFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
        var uav = bindless.AllocateUav(res, null, new UnorderedAccessViewDescription
        {
            Format = LutFormat,
            ViewDimension = UnorderedAccessViewDimension.Texture2D,
            Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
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
            if (paramsSrvs[i].IsValid)
            {
                bindless.Free(paramsSrvs[i]);
                paramsSrvs[i] = BindlessSrv.Invalid;
            }
            paramsBuffers[i]?.Dispose();
            paramsBuffers[i] = null;
        }

        if (skyViewUav.IsValid)
        {
            bindless.Free(skyViewUav);
            skyViewUav = BindlessUav.Invalid;
        }
        if (skyViewSrv.IsValid)
        {
            bindless.Free(skyViewSrv);
            skyViewSrv = BindlessSrv.Invalid;
        }
        skyViewTex?.Dispose();

        if (multiScatteringUav.IsValid)
        {
            bindless.Free(multiScatteringUav);
            multiScatteringUav = BindlessUav.Invalid;
        }
        if (multiScatteringSrv.IsValid)
        {
            bindless.Free(multiScatteringSrv);
            multiScatteringSrv = BindlessSrv.Invalid;
        }
        multiScatteringTex?.Dispose();

        if (transmittanceUav.IsValid)
        {
            bindless.Free(transmittanceUav);
            transmittanceUav = BindlessUav.Invalid;
        }
        if (transmittanceSrv.IsValid)
        {
            bindless.Free(transmittanceSrv);
            transmittanceSrv = BindlessSrv.Invalid;
        }
        transmittanceTex?.Dispose();

        if (skyViewSampler.IsValid)
        {
            bindless.Free(skyViewSampler);
            skyViewSampler = BindlessSampler.Invalid;
        }
        if (clampSampler.IsValid)
        {
            bindless.Free(clampSampler);
            clampSampler = BindlessSampler.Invalid;
        }

        skyViewPso?.Dispose();
        multiScatteringPso?.Dispose();
        transmittancePso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BakeRootConstants
    {
        public uint ParamsSrv;
        public uint OutUav;
        public uint Width;
        public uint Height;
    }
}
