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

    private readonly D3D12TrackedResource?[] transmittanceTex;
    private readonly D3D12TrackedResource?[] multiScatteringTex;
    private readonly D3D12TrackedResource?[] skyViewTex;

    private readonly BindlessSrv[] transmittanceSrv;
    private readonly BindlessUav[] transmittanceUav;
    private readonly BindlessSrv[] multiScatteringSrv;
    private readonly BindlessUav[] multiScatteringUav;
    private readonly BindlessSrv[] skyViewSrv;
    private readonly BindlessUav[] skyViewUav;
    private BindlessSampler clampSampler = BindlessSampler.Invalid;
    private BindlessSampler skyViewSampler = BindlessSampler.Invalid;

    private readonly ID3D12Resource?[] paramsBuffers;
    private readonly BindlessSrv[] paramsSrvs;
    private readonly bool[] dirtyFlags;
    private readonly int frameCount;

    private AtmospherePreset preset;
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
        transmittanceTex = new D3D12TrackedResource?[frameCount];
        multiScatteringTex = new D3D12TrackedResource?[frameCount];
        skyViewTex = new D3D12TrackedResource?[frameCount];
        transmittanceSrv = new BindlessSrv[frameCount];
        transmittanceUav = new BindlessUav[frameCount];
        multiScatteringSrv = new BindlessSrv[frameCount];
        multiScatteringUav = new BindlessUav[frameCount];
        skyViewSrv = new BindlessSrv[frameCount];
        skyViewUav = new BindlessUav[frameCount];
        paramsBuffers = new ID3D12Resource?[frameCount];
        paramsSrvs = new BindlessSrv[frameCount];
        dirtyFlags = new bool[frameCount];
        for (var i = 0; i < frameCount; i++)
        {
            transmittanceSrv[i] = BindlessSrv.Invalid;
            transmittanceUav[i] = BindlessUav.Invalid;
            multiScatteringSrv[i] = BindlessSrv.Invalid;
            multiScatteringUav[i] = BindlessUav.Invalid;
            skyViewSrv[i] = BindlessSrv.Invalid;
            skyViewUav[i] = BindlessUav.Invalid;
            paramsSrvs[i] = BindlessSrv.Invalid;
            dirtyFlags[i] = true;
        }

        preset = initialPreset is { } p
            ? SanitizePreset(p)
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

            var paramStride = (ulong)Unsafe.SizeOf<AtmosphereParamsGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                (transmittanceTex[i], transmittanceSrv[i], transmittanceUav[i]) = CreateLut(
                    fensalirDevice.Device, TransmittanceWidth, TransmittanceHeight, $"Fensalir.AtmosphereTransmittance[{i}]");
                (multiScatteringTex[i], multiScatteringSrv[i], multiScatteringUav[i]) = CreateLut(
                    fensalirDevice.Device, MultiScatteringWidth, MultiScatteringHeight, $"Fensalir.AtmosphereMultiScattering[{i}]");
                (skyViewTex[i], skyViewSrv[i], skyViewUav[i]) = CreateLut(
                    fensalirDevice.Device, SkyViewWidth, SkyViewHeight, $"Fensalir.AtmosphereSkyView[{i}]");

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

    public int FrameCount => frameCount;
    public D3D12TrackedResource TransmittanceTex => GetTransmittanceTex(0);
    public D3D12TrackedResource MultiScatteringTex => GetMultiScatteringTex(0);
    public D3D12TrackedResource SkyViewTex => GetSkyViewTex(0);
    public BindlessSrv TransmittanceSrv => GetTransmittanceSrv(0);
    public BindlessSrv MultiScatteringSrv => GetMultiScatteringSrv(0);
    public BindlessSrv SkyViewSrv => GetSkyViewSrv(0);
    public BindlessSampler ClampSampler => clampSampler;
    public uint ClampSamplerIdx => clampSampler.Index;
    public BindlessSampler SkyViewSampler => skyViewSampler;
    public uint SkyViewSamplerIdx => skyViewSampler.Index;
    public AtmospherePreset Preset => preset;
    public bool IsDirty => dirtyFlags[0];

    public D3D12TrackedResource GetTransmittanceTex(int frameSlotIndex = 0)
    {
        ValidateFrameSlot(frameSlotIndex);
        return transmittanceTex[frameSlotIndex]!;
    }

    public D3D12TrackedResource GetMultiScatteringTex(int frameSlotIndex = 0)
    {
        ValidateFrameSlot(frameSlotIndex);
        return multiScatteringTex[frameSlotIndex]!;
    }

    public D3D12TrackedResource GetSkyViewTex(int frameSlotIndex = 0)
    {
        ValidateFrameSlot(frameSlotIndex);
        return skyViewTex[frameSlotIndex]!;
    }

    public BindlessSrv GetTransmittanceSrv(int frameSlotIndex = 0)
    {
        ValidateFrameSlot(frameSlotIndex);
        return transmittanceSrv[frameSlotIndex];
    }

    public BindlessSrv GetMultiScatteringSrv(int frameSlotIndex = 0)
    {
        ValidateFrameSlot(frameSlotIndex);
        return multiScatteringSrv[frameSlotIndex];
    }

    public BindlessSrv GetSkyViewSrv(int frameSlotIndex = 0)
    {
        ValidateFrameSlot(frameSlotIndex);
        return skyViewSrv[frameSlotIndex];
    }

    public bool IsSlotDirty(int frameSlotIndex = 0)
    {
        ValidateFrameSlot(frameSlotIndex);
        return dirtyFlags[frameSlotIndex];
    }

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

    internal static AtmospherePreset SanitizePreset(AtmospherePreset p)
    {
        var safePlanetR = float.IsFinite(p.PlanetRadiusM) ? MathF.Max(1000f, p.PlanetRadiusM) : 6_360_000f;
        var safeAtmoR = float.IsFinite(p.AtmosphereRadiusM)
            ? MathF.Max(p.AtmosphereRadiusM, safePlanetR + 100f)
            : safePlanetR + 100_000f;

        return new AtmospherePreset(
            SunDir: SafeNormalizeDirection(p.SunDir),
            SunIlluminance: SanitizeNonNegativeVec3(p.SunIlluminance),
            PlanetRadiusM: safePlanetR,
            AtmosphereRadiusM: safeAtmoR,
            ObserverAltM: SanitizeNonNegative(p.ObserverAltM),
            RayleighScattering: SanitizeNonNegativeVec3(p.RayleighScattering),
            RayleighScaleHeightM: SanitizeNonNegative(p.RayleighScaleHeightM),
            MieScattering: SanitizeNonNegativeVec3(p.MieScattering),
            MieScaleHeightM: SanitizeNonNegative(p.MieScaleHeightM),
            MieAbsorption: SanitizeNonNegativeVec3(p.MieAbsorption),
            MieG: float.IsFinite(p.MieG) ? Math.Clamp(p.MieG, -0.999f, 0.999f) : 0f,
            OzoneAbsorption: SanitizeNonNegativeVec3(p.OzoneAbsorption),
            GroundAlbedo: new Vector3(
                float.IsFinite(p.GroundAlbedo.X) ? Math.Clamp(p.GroundAlbedo.X, 0f, 1f) : 0f,
                float.IsFinite(p.GroundAlbedo.Y) ? Math.Clamp(p.GroundAlbedo.Y, 0f, 1f) : 0f,
                float.IsFinite(p.GroundAlbedo.Z) ? Math.Clamp(p.GroundAlbedo.Z, 0f, 1f) : 0f));
    }

    private static float SanitizeNonNegative(float v) => float.IsFinite(v) ? MathF.Max(0f, v) : 0f;

    private static Vector3 SanitizeNonNegativeVec3(Vector3 v) => new(
        SanitizeNonNegative(v.X),
        SanitizeNonNegative(v.Y),
        SanitizeNonNegative(v.Z));

    public AtmosphereParamsGpu Params => GetParams(0);

    public AtmosphereParamsGpu GetParams(int frameSlotIndex = 0)
    {
        ValidateFrameSlot(frameSlotIndex);
        return new()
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
            TransmittanceSrv = transmittanceSrv[frameSlotIndex].Index,
            MultiScatteringSrv = multiScatteringSrv[frameSlotIndex].Index,
            SkyViewSrv = skyViewSrv[frameSlotIndex].Index,
            ClampSamplerIdx = clampSampler.Index,
        };
    }

    public void SetPreset(AtmospherePreset newPreset)
    {
        var sanitized = SanitizePreset(newPreset);
        if (sanitized == preset)
        {
            return;
        }

        preset = sanitized;
        MarkDirty();
    }

    public void SetSunDirection(Vector3 sunDir)
    {
        var normalized = SafeNormalizeDirection(sunDir);
        if (Vector3.Dot(normalized, preset.SunDir) > 0.999999f)
        {
            return;
        }

        preset = preset with { SunDir = normalized };
        MarkDirty();
    }

    public void MarkDirty() => Array.Fill(dirtyFlags, true);

    /// <summary>
    /// Bakes Transmittance, MultiScattering, and SkyView LUTs if dirty for <paramref name="frameSlotIndex"/>.
    /// Accepts either a Direct or Compute command list; all 3 LUTs always return to
    /// <see cref="ResourceStates.Common"/> before returning.
    /// </summary>
    public bool RecordComputeIfDirty(ID3D12GraphicsCommandList commandList, int frameSlotIndex = 0)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ValidateFrameSlot(frameSlotIndex);

        if (!dirtyFlags[frameSlotIndex])
        {
            return false;
        }

        var gpuParams = GetParams(frameSlotIndex);
        void* mapped = null;
        paramsBuffers[frameSlotIndex]!.Map(0, null, &mapped);
        *(AtmosphereParamsGpu*)mapped = gpuParams;
        paramsBuffers[frameSlotIndex]!.Unmap(0);

        var paramSrv = paramsSrvs[frameSlotIndex].Index;
        var transTex = transmittanceTex[frameSlotIndex]!;
        var multiTex = multiScatteringTex[frameSlotIndex]!;
        var skyTex = skyViewTex[frameSlotIndex]!;

        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);

        // 1. Transmittance LUT (256x64)
        transTex.Transition(commandList, ResourceStates.UnorderedAccess);
        commandList.SetPipelineState(transmittancePso!);
        var rcT = new BakeRootConstants
        {
            ParamsSrv = paramSrv,
            OutUav = transmittanceUav[frameSlotIndex].Index,
            Width = TransmittanceWidth,
            Height = TransmittanceHeight,
        };
        commandList.SetComputeRoot32BitConstants(0, 4, &rcT, 0);
        commandList.Dispatch((TransmittanceWidth + 7) / 8, (TransmittanceHeight + 7) / 8, 1);
        transTex.Transition(commandList, ResourceStates.NonPixelShaderResource);

        // 2. MultiScattering LUT (32x32) - reads Transmittance
        multiTex.Transition(commandList, ResourceStates.UnorderedAccess);
        commandList.SetPipelineState(multiScatteringPso!);
        var rcM = new BakeRootConstants
        {
            ParamsSrv = paramSrv,
            OutUav = multiScatteringUav[frameSlotIndex].Index,
            Width = MultiScatteringWidth,
            Height = MultiScatteringHeight,
        };
        commandList.SetComputeRoot32BitConstants(0, 4, &rcM, 0);
        commandList.Dispatch((MultiScatteringWidth + 7) / 8, (MultiScatteringHeight + 7) / 8, 1);
        multiTex.Transition(commandList, ResourceStates.NonPixelShaderResource);

        // 3. SkyView LUT (256x128) - reads Transmittance + MultiScattering
        skyTex.Transition(commandList, ResourceStates.UnorderedAccess);
        commandList.SetPipelineState(skyViewPso!);
        var rcS = new BakeRootConstants
        {
            ParamsSrv = paramSrv,
            OutUav = skyViewUav[frameSlotIndex].Index,
            Width = SkyViewWidth,
            Height = SkyViewHeight,
        };
        commandList.SetComputeRoot32BitConstants(0, 4, &rcS, 0);
        commandList.Dispatch((SkyViewWidth + 7) / 8, (SkyViewHeight + 7) / 8, 1);

        // Return all 3 LUTs to Common for cross-queue safety.
        skyTex.Transition(commandList, ResourceStates.Common);
        multiTex.Transition(commandList, ResourceStates.Common);
        transTex.Transition(commandList, ResourceStates.Common);

        dirtyFlags[frameSlotIndex] = false;
        return true;
    }

    private void ValidateFrameSlot(int frameSlotIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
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
                bindless.Retire(paramsSrvs[i]);
                paramsSrvs[i] = BindlessSrv.Invalid;
            }
            if (paramsBuffers[i] is not null)
            {
                bindless.RetireResource(paramsBuffers[i]);
                paramsBuffers[i] = null;
            }

            if (skyViewUav[i].IsValid)
            {
                bindless.Retire(skyViewUav[i]);
                skyViewUav[i] = BindlessUav.Invalid;
            }
            if (skyViewSrv[i].IsValid)
            {
                bindless.Retire(skyViewSrv[i]);
                skyViewSrv[i] = BindlessSrv.Invalid;
            }
            if (skyViewTex[i] is not null)
            {
                bindless.RetireResource(skyViewTex[i]);
                skyViewTex[i] = null;
            }

            if (multiScatteringUav[i].IsValid)
            {
                bindless.Retire(multiScatteringUav[i]);
                multiScatteringUav[i] = BindlessUav.Invalid;
            }
            if (multiScatteringSrv[i].IsValid)
            {
                bindless.Retire(multiScatteringSrv[i]);
                multiScatteringSrv[i] = BindlessSrv.Invalid;
            }
            if (multiScatteringTex[i] is not null)
            {
                bindless.RetireResource(multiScatteringTex[i]);
                multiScatteringTex[i] = null;
            }

            if (transmittanceUav[i].IsValid)
            {
                bindless.Retire(transmittanceUav[i]);
                transmittanceUav[i] = BindlessUav.Invalid;
            }
            if (transmittanceSrv[i].IsValid)
            {
                bindless.Retire(transmittanceSrv[i]);
                transmittanceSrv[i] = BindlessSrv.Invalid;
            }
            if (transmittanceTex[i] is not null)
            {
                bindless.RetireResource(transmittanceTex[i]);
                transmittanceTex[i] = null;
            }
        }

        if (skyViewSampler.IsValid)
        {
            bindless.Retire(skyViewSampler);
            skyViewSampler = BindlessSampler.Invalid;
        }
        if (clampSampler.IsValid)
        {
            bindless.Retire(clampSampler);
            clampSampler = BindlessSampler.Invalid;
        }

        bindless.RetireResource(skyViewPso);
        bindless.RetireResource(multiScatteringPso);
        bindless.RetireResource(transmittancePso);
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
