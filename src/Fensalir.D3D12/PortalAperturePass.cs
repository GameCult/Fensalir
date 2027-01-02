using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.D3D12;

/// <summary>
/// Symmetric two-sided non-spatial portal quad connecting <see cref="VerseA"/> and <see cref="VerseB"/>
/// at shared world coordinates.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct PortalQuad
{
    public Vector3 Center;
    public Vector3 Right;
    public Vector3 Up;
    public float HalfWidth;
    public float HalfHeight;
    public uint VerseA;
    public uint VerseB;
}

[StructLayout(LayoutKind.Sequential)]
public struct PortalQuadGpu
{
    public Vector3 Center;
    public float HalfWidth;
    public Vector3 Right;
    public float HalfHeight;
    public Vector3 Up;
    public uint TargetVerse;
    public Vector4 ClipPlane;
}

[StructLayout(LayoutKind.Sequential)]
public struct VerseEnvironmentGpu
{
    public Vector3 SkyTint;
    public float SunIntensityScale;
    public Vector3 SkyOverrideColor;
    public float SkyOverrideBlend;
    public Vector3 SkyZenithColor;
    public float SkyExposureScale;
    public Vector3 FogTint;
    public float FogDensityScale;
    public Vector3 FogEmissionColor;
    public float FogEmissionBoost;
    public uint SkyViewSrv;
    public uint TransmittanceSrv;
    public uint Pad0;
    public uint Pad1;
    public Vector3 IblTint;
    public float Pad2;

    public static VerseEnvironmentGpu Default => new()
    {
        SkyTint = Vector3.One,
        SunIntensityScale = 1.0f,
        SkyOverrideColor = Vector3.Zero,
        SkyOverrideBlend = 0.0f,
        SkyZenithColor = Vector3.Zero,
        SkyExposureScale = 1.0f,
        FogTint = Vector3.One,
        FogDensityScale = 1.0f,
        FogEmissionColor = Vector3.Zero,
        FogEmissionBoost = 0.0f,
        SkyViewSrv = uint.MaxValue,
        TransmittanceSrv = uint.MaxValue,
        IblTint = Vector3.One,
    };
}

/// <summary>
/// Single-frame SM 6.6 layer-cutting portal aperture system.
/// Owns the per-pixel <see cref="Format.R8G8_UInt"/> <c>(VerseId, PortalIndex)</c> buffer,
/// per-frame <see cref="PortalQuadGpu"/> and <see cref="VerseEnvironmentGpu"/>[32] SRV buffers,
/// straddling near-cap rasterization, selective Reverse-Z depth reset, and per-verse sky pass.
/// </summary>
public sealed unsafe class PortalAperturePass : IDisposable
{
    public const uint MaxVerses = 32;
    public const uint MaxPortals = 254;
    public const Format VerseIdFormat = Format.R8G8_UInt;

    private readonly ID3D12Device device;
    private readonly BindlessHeap bindless;
    private readonly int frameCount;
    private readonly uint rtvIncrementSize;

    private ID3D12PipelineState? clearPso;
    private ID3D12PipelineState? portalAperturePso;
    private ID3D12PipelineState? portalNestedAperturePso;
    private ID3D12PipelineState? nearCapPso;
    private ID3D12PipelineState? depthResetPso;
    private ID3D12PipelineState? depthResetNestedPso;
    private ID3D12PipelineState? verseSkyPso;

    private ID3D12DescriptorHeap? rtvHeap;
    private readonly D3D12TrackedResource?[] verseIdTex;
    private readonly BindlessSrv[] verseIdSrv;
    private readonly BindlessUav[] verseIdUav;
    private readonly D3D12TrackedResource?[] verseIdSnapshotTex;
    private readonly BindlessSrv[] verseIdSnapshotSrv;

    private readonly ID3D12Resource?[] portalBuffers;
    private readonly BindlessSrv[] portalSrvs;
    private readonly ID3D12Resource?[] verseEnvBuffers;
    private readonly BindlessSrv[] verseEnvSrvs;
    private readonly ID3D12Resource?[] skyParamsBuffers;
    private readonly BindlessSrv[] skyParamsSrvs;
    private readonly Hop1FrameState[] hop1States;

    private int activeFrameSlot;
    private bool disposed;

    public PortalAperturePass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint width,
        uint height,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.device = fensalirDevice.Device;
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 1);

        Width = Math.Max(1u, width);
        Height = Math.Max(1u, height);
        this.frameCount = frameCount;
        rtvIncrementSize = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);

        verseIdTex = new D3D12TrackedResource?[frameCount];
        verseIdSrv = new BindlessSrv[frameCount];
        verseIdUav = new BindlessUav[frameCount];
        verseIdSnapshotTex = new D3D12TrackedResource?[frameCount];
        verseIdSnapshotSrv = new BindlessSrv[frameCount];
        portalBuffers = new ID3D12Resource?[frameCount];
        portalSrvs = new BindlessSrv[frameCount];
        verseEnvBuffers = new ID3D12Resource?[frameCount];
        verseEnvSrvs = new BindlessSrv[frameCount];
        skyParamsBuffers = new ID3D12Resource?[frameCount];
        skyParamsSrvs = new BindlessSrv[frameCount];
        hop1States = new Hop1FrameState[frameCount];
        Array.Fill(verseIdSrv, BindlessSrv.Invalid);
        Array.Fill(verseIdUav, BindlessUav.Invalid);
        Array.Fill(verseIdSnapshotSrv, BindlessSrv.Invalid);
        Array.Fill(portalSrvs, BindlessSrv.Invalid);
        Array.Fill(verseEnvSrvs, BindlessSrv.Invalid);
        Array.Fill(skyParamsSrvs, BindlessSrv.Invalid);

        try
        {
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var apertureVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var nearCapVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.vs.hlsl"), "NearCapVs", DxcShaderCompiler.DefaultVertexProfile);
            var aperturePs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);
            var nestedAperturePs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.ps.hlsl"), "NestedAperturePs", DxcShaderCompiler.DefaultPixelProfile);
            var clearCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.ps.hlsl"), "ClearCs", DxcShaderCompiler.DefaultComputeProfile);
            var nearCapPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.ps.hlsl"), "NearCapPs", DxcShaderCompiler.DefaultPixelProfile);
            var depthResetPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.ps.hlsl"), "DepthResetPs", DxcShaderCompiler.DefaultPixelProfile);
            var depthResetNestedPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.ps.hlsl"), "DepthResetNestedPs", DxcShaderCompiler.DefaultPixelProfile);
            var fullscreenVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "SkyAtmosphere.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var verseSkyPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "VerseSky.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

            clearPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = clearCs.ToArray(),
            });
            clearPso.Name = "Fensalir.PortalClearPso";

            var noBlend = new BlendDescription
            {
                AlphaToCoverageEnable = false,
                IndependentBlendEnable = false,
            };
            noBlend.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = false,
                LogicOpEnable = false,
                SourceBlend = Blend.One,
                DestinationBlend = Blend.Zero,
                BlendOperation = BlendOperation.Add,
                SourceBlendAlpha = Blend.One,
                DestinationBlendAlpha = Blend.Zero,
                BlendOperationAlpha = BlendOperation.Add,
                LogicOp = LogicOp.Noop,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };

            var apertureDepthState = DepthStencilDescription.Default;
            apertureDepthState.DepthWriteMask = DepthWriteMask.Zero;
            apertureDepthState.DepthFunc = ComparisonFunction.GreaterEqual;

            portalAperturePso = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = apertureVs.ToArray(),
                PixelShader = aperturePs.ToArray(),
                BlendState = noBlend,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = apertureDepthState,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [VerseIdFormat],
                DepthStencilFormat = PbrMeshPass.DepthFormat,
                SampleDescription = new SampleDescription(1, 0),
            });
            portalAperturePso.Name = "Fensalir.PortalAperturePso";

            var nestedApertureDepthState = DepthStencilDescription.Default;
            nestedApertureDepthState.DepthWriteMask = DepthWriteMask.All;
            nestedApertureDepthState.DepthFunc = ComparisonFunction.GreaterEqual;

            portalNestedAperturePso = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = apertureVs.ToArray(),
                PixelShader = nestedAperturePs.ToArray(),
                BlendState = noBlend,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = nestedApertureDepthState,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [VerseIdFormat],
                DepthStencilFormat = PbrMeshPass.DepthFormat,
                SampleDescription = new SampleDescription(1, 0),
            });
            portalNestedAperturePso.Name = "Fensalir.PortalNestedAperturePso";

            var nearCapDepthState = DepthStencilDescription.Default;
            nearCapDepthState.DepthWriteMask = DepthWriteMask.Zero;
            nearCapDepthState.DepthFunc = ComparisonFunction.GreaterEqual;

            nearCapPso = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = nearCapVs.ToArray(),
                PixelShader = nearCapPs.ToArray(),
                BlendState = noBlend,
                SampleMask = uint.MaxValue,
                RasterizerState = new RasterizerDescription
                {
                    FillMode = FillMode.Solid,
                    CullMode = CullMode.None,
                    DepthClipEnable = false,
                },
                DepthStencilState = nearCapDepthState,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [VerseIdFormat],
                DepthStencilFormat = PbrMeshPass.DepthFormat,
                SampleDescription = new SampleDescription(1, 0),
            });
            nearCapPso.Name = "Fensalir.PortalNearCapPso";

            var depthResetState = DepthStencilDescription.Default;
            depthResetState.DepthEnable = true;
            depthResetState.DepthWriteMask = DepthWriteMask.All;
            depthResetState.DepthFunc = ComparisonFunction.Always;

            depthResetPso = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = fullscreenVs.ToArray(),
                PixelShader = depthResetPs.ToArray(),
                BlendState = noBlend,
                SampleMask = uint.MaxValue,
                RasterizerState = new RasterizerDescription
                {
                    FillMode = FillMode.Solid,
                    CullMode = CullMode.None,
                    DepthClipEnable = false,
                },
                DepthStencilState = depthResetState,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [],
                DepthStencilFormat = PbrMeshPass.DepthFormat,
                SampleDescription = new SampleDescription(1, 0),
            });
            depthResetPso.Name = "Fensalir.PortalDepthResetPso";

            depthResetNestedPso = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = fullscreenVs.ToArray(),
                PixelShader = depthResetNestedPs.ToArray(),
                BlendState = noBlend,
                SampleMask = uint.MaxValue,
                RasterizerState = new RasterizerDescription
                {
                    FillMode = FillMode.Solid,
                    CullMode = CullMode.None,
                    DepthClipEnable = false,
                },
                DepthStencilState = depthResetState,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [],
                DepthStencilFormat = PbrMeshPass.DepthFormat,
                SampleDescription = new SampleDescription(1, 0),
            });
            depthResetNestedPso.Name = "Fensalir.PortalDepthResetNestedPso";

            var skyDepthState = DepthStencilDescription.Default;
            skyDepthState.DepthWriteMask = DepthWriteMask.Zero;
            skyDepthState.DepthFunc = ComparisonFunction.Equal;

            verseSkyPso = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = fullscreenVs.ToArray(),
                PixelShader = verseSkyPs.ToArray(),
                BlendState = noBlend,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = skyDepthState,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats =
                [
                    PbrMeshPass.HdrFormat,
                    PbrMeshPass.VelocityFormat,
                    PbrMeshPass.NormalRoughnessFormat,
                    PbrMeshPass.AlbedoMetallicFormat,
                ],
                DepthStencilFormat = PbrMeshPass.DepthFormat,
                SampleDescription = new SampleDescription(1, 0),
            });
            verseSkyPso.Name = "Fensalir.VerseSkyPso";

            rtvHeap = device.CreateDescriptorHeap(new DescriptorHeapDescription(
                DescriptorHeapType.RenderTargetView,
                (uint)frameCount,
                DescriptorHeapFlags.None));
            rtvHeap.Name = "Fensalir.PortalVerseIdRtvHeap";

            AllocateVerseIdTargets();

            var portalStride = (ulong)Unsafe.SizeOf<PortalQuadGpu>();
            var envStride = (ulong)Unsafe.SizeOf<VerseEnvironmentGpu>();
            var skyParamStride = (ulong)Unsafe.SizeOf<SkyFrameParamsGpu>();

            var defaultEnvs = new VerseEnvironmentGpu[MaxVerses];
            Array.Fill(defaultEnvs, VerseEnvironmentGpu.Default);

            for (var i = 0; i < frameCount; i++)
            {
                var pBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(portalStride * MaxPortals),
                    ResourceStates.GenericRead);
                pBuf.Name = $"Fensalir.PortalQuads[{i}]";
                portalBuffers[i] = pBuf;
                portalSrvs[i] = bindless.AllocateSrv(pBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = MaxPortals,
                        StructureByteStride = (uint)portalStride,
                    },
                });

                var eBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(envStride * MaxVerses),
                    ResourceStates.GenericRead);
                eBuf.Name = $"Fensalir.VerseEnvironments[{i}]";
                verseEnvBuffers[i] = eBuf;
                verseEnvSrvs[i] = bindless.AllocateSrv(eBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = MaxVerses,
                        StructureByteStride = (uint)envStride,
                    },
                });
                UploadEnvironments(i, defaultEnvs);

                var sBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(skyParamStride),
                    ResourceStates.GenericRead);
                sBuf.Name = $"Fensalir.VerseSkyParams[{i}]";
                skyParamsBuffers[i] = sBuf;
                skyParamsSrvs[i] = bindless.AllocateSrv(sBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = 1,
                        StructureByteStride = (uint)skyParamStride,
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

    public uint Width { get; private set; }
    public uint Height { get; private set; }
    public D3D12TrackedResource VerseIdTex => GetVerseIdTex(activeFrameSlot);
    public BindlessSrv VerseIdSrv => GetVerseIdSrv(activeFrameSlot);
    public BindlessUav VerseIdUav => GetVerseIdUav(activeFrameSlot);

    public D3D12TrackedResource GetVerseIdTex(int frameSlotIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        return verseIdTex[frameSlotIndex]!;
    }

    public BindlessSrv GetVerseIdSrv(int frameSlotIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        return verseIdSrv[frameSlotIndex];
    }

    public BindlessUav GetVerseIdUav(int frameSlotIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        return verseIdUav[frameSlotIndex];
    }

    public void RestoreVerseIdToCommon(ID3D12GraphicsCommandList commandList, int frameSlotIndex)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        verseIdTex[frameSlotIndex]!.Transition(commandList, ResourceStates.Common);
    }

    /// <summary>
    /// Recreates the per-frame <c>VerseId</c> and <c>VerseIdSnapshot</c> viewport targets using deferred
    /// bindless retirement so in-flight frames remain hazard-free across viewport resizes.
    /// </summary>
    public void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);

        var newW = (uint)width;
        var newH = (uint)height;
        if (newW == Width && newH == Height)
        {
            return;
        }

        RetireVerseIdTargets();

        Width = newW;
        Height = newH;
        AllocateVerseIdTargets();
        Array.Clear(hop1States);
        activeFrameSlot = 0;
    }

    public BindlessSrv GetPortalBufferSrv(int frameSlotIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        return portalSrvs[frameSlotIndex];
    }

    public BindlessSrv GetVerseEnvSrv(int frameSlotIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        return verseEnvSrvs[frameSlotIndex];
    }

    /// <summary>
    /// Computes a world-space clip plane (<c>dot(float4(P, 1), plane) &gt;= 0</c>) pointing away from
    /// <paramref name="cameraPos"/> into the portal interior.
    /// </summary>
    public static Vector4 ComputeClipPlane(
        Vector3 center,
        Vector3 normal,
        Vector3 cameraPos,
        Vector3? cameraForward = null)
    {
        var lenSq = normal.LengthSquared();
        var n = lenSq > 1e-12f ? Vector3.Normalize(normal) : Vector3.UnitZ;
        var dist = Vector3.Dot(cameraPos - center, n);
        if (MathF.Abs(dist) > 1e-6f)
        {
            if (dist > 0.0f)
            {
                n = -n;
            }
        }
        else if (cameraForward is { } fwd && fwd.LengthSquared() > 1e-12f)
        {
            if (Vector3.Dot(fwd, n) < 0.0f)
            {
                n = -n;
            }
        }
        return new Vector4(n, -Vector3.Dot(n, center));
    }

    /// <summary>
    /// Resolves a symmetric two-sided <see cref="PortalQuad"/> relative to <paramref name="currentVerse"/>
    /// and <paramref name="cameraPos"/>. Returns false if <paramref name="currentVerse"/> is neither
    /// <see cref="PortalQuad.VerseA"/> nor <see cref="PortalQuad.VerseB"/>.
    /// </summary>
    public static bool ResolvePortalDirection(
        in PortalQuad portal,
        uint currentVerse,
        Vector3 cameraPos,
        out uint targetVerse,
        out Vector4 clipPlane,
        Vector3? cameraForward = null)
    {
        if (currentVerse == portal.VerseA && portal.VerseB != currentVerse)
        {
            targetVerse = portal.VerseB;
        }
        else if (currentVerse == portal.VerseB && portal.VerseA != currentVerse)
        {
            targetVerse = portal.VerseA;
        }
        else
        {
            targetVerse = uint.MaxValue;
            clipPlane = Vector4.Zero;
            return false;
        }

        var normal = Vector3.Cross(portal.Right, portal.Up);
        clipPlane = ComputeClipPlane(portal.Center, normal, cameraPos, cameraForward);
        return true;
    }

    /// <summary>
    /// Returns true if <paramref name="cameraPos"/> is within <paramref name="nearPlane"/> Euclidean
    /// distance of the bounded <paramref name="portal"/> rectangle (near-plane straddling condition).
    /// </summary>
    public static bool IsCameraStraddlingPortal(in PortalQuad portal, Vector3 cameraPos, float nearPlane)
    {
        if (nearPlane <= 0.0f)
        {
            return false;
        }

        var rightLenSq = portal.Right.LengthSquared();
        var upLenSq = portal.Up.LengthSquared();
        if (rightLenSq <= 1e-12f || upLenSq <= 1e-12f)
        {
            return false;
        }

        var right = portal.Right / MathF.Sqrt(rightLenSq);
        var up = portal.Up / MathF.Sqrt(upLenSq);
        var normal = Vector3.Cross(right, up);
        var normLenSq = normal.LengthSquared();
        if (normLenSq <= 1e-12f)
        {
            return false;
        }
        normal /= MathF.Sqrt(normLenSq);

        var toCam = cameraPos - portal.Center;
        var planeDist = MathF.Abs(Vector3.Dot(toCam, normal));
        if (planeDist > nearPlane)
        {
            return false;
        }

        var localX = Vector3.Dot(toCam, right);
        var localY = Vector3.Dot(toCam, up);
        var dx = MathF.Max(0.0f, MathF.Abs(localX) - portal.HalfWidth);
        var dy = MathF.Max(0.0f, MathF.Abs(localY) - portal.HalfHeight);
        return (planeDist * planeDist + dx * dx + dy * dy) <= (nearPlane * nearPlane);
    }

    public void UploadEnvironments(int frameSlotIndex, ReadOnlySpan<VerseEnvironmentGpu> environments)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var buf = verseEnvBuffers[frameSlotIndex]!;
        var mapped = (byte*)buf.Map<byte>(0);
        try
        {
            var dst = new Span<VerseEnvironmentGpu>(mapped, (int)MaxVerses);
            dst.Fill(VerseEnvironmentGpu.Default);
            var copyCount = Math.Min(environments.Length, (int)MaxVerses);
            if (copyCount > 0)
            {
                environments[..copyCount].CopyTo(dst);
            }
        }
        finally
        {
            buf.Unmap(0, null);
        }
    }

    /// <summary>
    /// Clears <see cref="VerseIdTex"/> to <c>(currentVerse, 0)</c>, rasterizes matching portal apertures
    /// against CurrentVerse Reverse-Z depth, patches straddling near-plane pixels via <c>NearCapPs</c>,
    /// and resets Reverse-Z depth to <c>0.0f</c> ONLY where <c>VerseId != currentVerse</c>.
    /// Leaves <see cref="VerseIdTex"/> in <see cref="ResourceStates.PixelShaderResource"/> |
    /// <see cref="ResourceStates.NonPixelShaderResource"/> and <see cref="PbrMeshPass.DepthTarget"/>
    /// in <see cref="ResourceStates.DepthWrite"/> (when apertures were written) ready for secondary
    /// <see cref="PbrMeshPass.Record"/> calls.
    /// Returns the distinct visible TargetVerse IDs resolved for <paramref name="currentVerse"/>.
    /// </summary>
    public IReadOnlyList<uint> RecordMaskAndResetDepth(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        uint currentVerse,
        Matrix4x4 viewProj,
        Vector3 cameraPos,
        float nearPlane,
        ReadOnlySpan<PortalQuad> portals,
        ReadOnlySpan<VerseEnvironmentGpu> environments = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(currentVerse, MaxVerses);
        ValidateViewportDimensions(pbrPass);

        var cameraForward = ExtractCameraForward(viewProj, out var invViewProj);

        var gpuPortals = new List<PortalQuadGpu>(Math.Min(portals.Length, (int)MaxPortals));
        var visibleVerses = new List<uint>();
        var anyStraddling = false;

        for (var i = 0; i < portals.Length; i++)
        {
            ref readonly var p = ref portals[i];
            if (!ResolvePortalDirection(in p, currentVerse, cameraPos, out var targetVerse, out var clipPlane, cameraForward))
            {
                continue;
            }

            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(targetVerse, MaxVerses);

            if (gpuPortals.Count >= MaxPortals)
            {
                throw new InvalidOperationException($"Resolved portal count exceeds MaxPortals ({MaxPortals}).");
            }

            var right = p.Right.LengthSquared() > 1e-12f ? Vector3.Normalize(p.Right) : Vector3.UnitX;
            var up = p.Up.LengthSquared() > 1e-12f ? Vector3.Normalize(p.Up) : Vector3.UnitY;

            gpuPortals.Add(new PortalQuadGpu
            {
                Center = p.Center,
                HalfWidth = p.HalfWidth,
                Right = right,
                HalfHeight = p.HalfHeight,
                Up = up,
                TargetVerse = targetVerse,
                ClipPlane = clipPlane,
            });

            if (!visibleVerses.Contains(targetVerse))
            {
                visibleVerses.Add(targetVerse);
            }

            if (IsCameraStraddlingPortal(in p, cameraPos, MathF.Max(nearPlane * 2.5f, nearPlane)))
            {
                anyStraddling = true;
            }
        }

        activeFrameSlot = frameSlotIndex;
        hop1States[frameSlotIndex] = default;

        if (!environments.IsEmpty)
        {
            UploadEnvironments(frameSlotIndex, environments);
        }

        var slotVerseIdTex = verseIdTex[frameSlotIndex]!;
        var slotVerseIdSrv = verseIdSrv[frameSlotIndex];
        var slotVerseIdUav = verseIdUav[frameSlotIndex];

        // 1. Clear VerseIdTex to (currentVerse, 0) via Compute Shader.
        slotVerseIdTex.Transition(commandList, ResourceStates.UnorderedAccess);
        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(clearPso!);

        var clearRc = new PortalApertureRootConstants
        {
            VerseIdUav = slotVerseIdUav.Index,
            CurrentVerse = currentVerse,
            Width = Width,
            Height = Height,
        };
        commandList.SetComputeRoot32BitConstants(0, 26, &clearRc, 0);
        commandList.Dispatch((Width + 7u) / 8u, (Height + 7u) / 8u, 1);

        if (gpuPortals.Count == 0)
        {
            slotVerseIdTex.Transition(
                commandList,
                ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
            hop1States[frameSlotIndex] = new Hop1FrameState
            {
                Valid = true,
                CurrentVerse = currentVerse,
                PortalCount = 0,
                VisibleVerses = visibleVerses,
            };
            return visibleVerses;
        }

        // Upload resolved PortalQuadGpu buffer.
        var portalBuf = portalBuffers[frameSlotIndex]!;
        var mapped = (byte*)portalBuf.Map<byte>(0);
        try
        {
            var span = CollectionsMarshal.AsSpan(gpuPortals);
            MemoryMarshal.AsBytes(span).CopyTo(
                new Span<byte>(mapped, span.Length * Unsafe.SizeOf<PortalQuadGpu>()));
        }
        finally
        {
            portalBuf.Unmap(0, null);
        }

        var portalSrv = portalSrvs[frameSlotIndex];
        var verseRtv = GetVerseIdRtv(frameSlotIndex);

        // 2. Rasterize portal aperture quads against CurrentVerse Reverse-Z depth (read-only).
        slotVerseIdTex.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthRead);

        commandList.OMSetRenderTargets([verseRtv], pbrPass.DepthReadOnlyDsv);
        commandList.RSSetViewport(new Viewport(0, 0, Width, Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)Width, (int)Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(portalAperturePso!);

        var drawRc = new PortalVsRootConstants
        {
            ViewProj = viewProj,
            PortalBufferSrv = portalSrv.Index,
            PortalOffset = 0,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 24, &drawRc, 0);
        commandList.DrawInstanced(6, (uint)gpuPortals.Count, 0, 0);

        // 3. Straddling near-cap pass (fills aperture pixels where portal plane intersects near plane,
        // depth-tested against CurrentVerse read-only DSV so closer CurrentVerse geometry survives).
        if (anyStraddling)
        {
            commandList.OMSetRenderTargets([verseRtv], pbrPass.DepthReadOnlyDsv);
            commandList.SetPipelineState(nearCapPso!);

            var capRc = new PortalApertureRootConstants
            {
                InvViewProj = invViewProj,
                CameraPos = cameraPos,
                PortalBufferSrv = portalSrv.Index,
                PortalCount = (uint)gpuPortals.Count,
                CurrentVerse = currentVerse,
            };
            commandList.SetGraphicsRoot32BitConstants(0, 26, &capRc, 0);
            commandList.DrawInstanced(3, 1, 0, 0);
        }

        // 4. Selective Reverse-Z depth reset to 0.0f ONLY where VerseId != currentVerse.
        slotVerseIdTex.Transition(
            commandList,
            ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthWrite);

        commandList.OMSetRenderTargets([], pbrPass.DepthDsv);
        commandList.SetPipelineState(depthResetPso!);

        var resetRc = new PortalApertureRootConstants
        {
            VerseIdSrv = slotVerseIdSrv.Index,
            CurrentVerse = currentVerse,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 26, &resetRc, 0);
        commandList.DrawInstanced(3, 1, 0, 0);

        hop1States[frameSlotIndex] = new Hop1FrameState
        {
            Valid = true,
            CurrentVerse = currentVerse,
            PortalCount = (uint)gpuPortals.Count,
            VisibleVerses = visibleVerses,
        };
        return visibleVerses;
    }

    /// <summary>
    /// Cuts bounded depth-2 nested portal apertures for each Hop-1 visible verse using the post-Hop-1
    /// <see cref="VerseIdTex"/> snapshot and Reverse-Z depth buffer, then resets Reverse-Z depth to <c>0.0f</c>
    /// ONLY where a Hop-2 aperture slot (<c>&gt; hop1PortalCount &amp;&amp; != 255</c>) was written.
    /// Requires a preceding <see cref="RecordMaskAndResetDepth"/> call on the same <paramref name="frameSlotIndex"/>.
    /// Leaves <see cref="VerseIdTex"/> in <see cref="ResourceStates.PixelShaderResource"/> |
    /// <see cref="ResourceStates.NonPixelShaderResource"/> and <see cref="PbrMeshPass.DepthTarget"/>
    /// in <see cref="ResourceStates.DepthWrite"/> ready for secondary Hop-2 <see cref="PbrMeshPass.Record"/> calls.
    /// Returns the distinct visible Hop-2 TargetVerse IDs (excluding Hop-0 <c>CurrentVerse</c>).
    /// </summary>
    public IReadOnlyList<uint> RecordNestedMaskAndResetDepth(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        Matrix4x4 viewProj,
        Vector3 cameraPos,
        ReadOnlySpan<PortalQuad> portals)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        ValidateViewportDimensions(pbrPass);

        var state = hop1States[frameSlotIndex];
        if (!state.Valid)
        {
            throw new InvalidOperationException(
                $"RecordNestedMaskAndResetDepth requires a prior RecordMaskAndResetDepth call for frame slot {frameSlotIndex}.");
        }

        var cameraForward = ExtractCameraForward(viewProj);
        var sourceVerses = state.VisibleVerses;
        var hop2Portals = new List<PortalQuadGpu>();
        var hop2Verses = new List<uint>();
        var groups = new List<(uint SourceVerse, uint GroupOffset, uint GroupCount)>();

        if (sourceVerses is { Count: > 0 } && !portals.IsEmpty)
        {
            foreach (var sourceVerse in sourceVerses)
            {
                var groupOffset = (uint)hop2Portals.Count;
                uint groupCount = 0;

                for (var i = 0; i < portals.Length; i++)
                {
                    ref readonly var p = ref portals[i];
                    if (!ResolvePortalDirection(in p, sourceVerse, cameraPos, out var targetVerse, out var clipPlane, cameraForward))
                    {
                        continue;
                    }

                    if (targetVerse == state.CurrentVerse)
                    {
                        continue;
                    }

                    ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(targetVerse, MaxVerses);

                    if (state.PortalCount + (uint)hop2Portals.Count >= MaxPortals)
                    {
                        throw new InvalidOperationException(
                            $"Total Hop-1 + Hop-2 resolved portal count exceeds MaxPortals ({MaxPortals}).");
                    }

                    var right = p.Right.LengthSquared() > 1e-12f ? Vector3.Normalize(p.Right) : Vector3.UnitX;
                    var up = p.Up.LengthSquared() > 1e-12f ? Vector3.Normalize(p.Up) : Vector3.UnitY;

                    hop2Portals.Add(new PortalQuadGpu
                    {
                        Center = p.Center,
                        HalfWidth = p.HalfWidth,
                        Right = right,
                        HalfHeight = p.HalfHeight,
                        Up = up,
                        TargetVerse = targetVerse,
                        ClipPlane = clipPlane,
                    });
                    groupCount++;

                    if (!hop2Verses.Contains(targetVerse))
                    {
                        hop2Verses.Add(targetVerse);
                    }
                }

                if (groupCount > 0)
                {
                    groups.Add((sourceVerse, groupOffset, groupCount));
                }
            }
        }

        activeFrameSlot = frameSlotIndex;
        hop1States[frameSlotIndex] = default;

        var slotVerseIdTex = verseIdTex[frameSlotIndex]!;
        var slotVerseIdSrv = verseIdSrv[frameSlotIndex];
        var slotSnapTex = verseIdSnapshotTex[frameSlotIndex]!;
        var slotSnapSrv = verseIdSnapshotSrv[frameSlotIndex];

        if (hop2Portals.Count == 0)
        {
            slotVerseIdTex.Transition(
                commandList,
                ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
            pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthWrite);
            return hop2Verses;
        }

        // Append Hop-2 PortalQuadGpu entries after Hop-1 entries in the shared per-frame buffer.
        var stride = Unsafe.SizeOf<PortalQuadGpu>();
        var portalBuf = portalBuffers[frameSlotIndex]!;
        var mapped = (byte*)portalBuf.Map<byte>(0);
        try
        {
            var span = CollectionsMarshal.AsSpan(hop2Portals);
            MemoryMarshal.AsBytes(span).CopyTo(
                new Span<byte>(
                    mapped + (int)state.PortalCount * stride,
                    span.Length * stride));
        }
        finally
        {
            portalBuf.Unmap(0, null);
        }

        // Snapshot post-Hop-1 VerseIdTex for hazard-free reads during NestedAperturePs.
        slotVerseIdTex.Transition(commandList, ResourceStates.CopySource);
        slotSnapTex.Transition(commandList, ResourceStates.CopyDest);
        commandList.CopyResource(slotSnapTex.Resource, slotVerseIdTex.Resource);
        slotSnapTex.Transition(
            commandList,
            ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);

        var portalSrv = portalSrvs[frameSlotIndex];
        var verseRtv = GetVerseIdRtv(frameSlotIndex);

        // Rasterize Hop-2 portals per sourceVerse with DepthWriteMask=All and GreaterEqual so closer
        // sourceVerse geometry occludes them and overlapping Hop-2 portals resolve nearest-portal-wins.
        slotVerseIdTex.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthWrite);

        commandList.OMSetRenderTargets([verseRtv], pbrPass.DepthDsv);
        commandList.RSSetViewport(new Viewport(0, 0, Width, Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)Width, (int)Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(portalNestedAperturePso!);

        foreach (var (sourceVerse, groupOffset, groupCount) in groups)
        {
            var drawRc = new PortalVsRootConstants
            {
                ViewProj = viewProj,
                PortalBufferSrv = portalSrv.Index,
                PortalOffset = state.PortalCount + groupOffset,
                VerseIdSrv = slotSnapSrv.Index,
                CurrentVerse = sourceVerse,
            };
            commandList.SetGraphicsRoot32BitConstants(0, 24, &drawRc, 0);
            commandList.DrawInstanced(6, groupCount, 0, 0);
        }

        // Selectively reset Reverse-Z depth to 0.0f ONLY for newly written Hop-2 pixels (slot > hop1PortalCount && slot != 255).
        slotVerseIdTex.Transition(
            commandList,
            ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);

        commandList.OMSetRenderTargets([], pbrPass.DepthDsv);
        commandList.SetPipelineState(depthResetNestedPso!);

        var resetRc = new PortalApertureRootConstants
        {
            PortalCount = state.PortalCount,
            VerseIdSrv = slotVerseIdSrv.Index,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 26, &resetRc, 0);
        commandList.DrawInstanced(3, 1, 0, 0);

        slotSnapTex.Transition(commandList, ResourceStates.Common);

        return hop2Verses;
    }

    private static Vector3? ExtractCameraForward(Matrix4x4 viewProj) =>
        ExtractCameraForward(viewProj, out _);

    private static Vector3? ExtractCameraForward(Matrix4x4 viewProj, out Matrix4x4 invViewProj)
    {
        if (!Matrix4x4.Invert(viewProj, out invViewProj))
        {
            invViewProj = Matrix4x4.Identity;
            return null;
        }

        var cNear = Vector4.Transform(new Vector4(0f, 0f, 1f, 1f), invViewProj);
        var cFar = Vector4.Transform(new Vector4(0f, 0f, 0.05f, 1f), invViewProj);
        var pNear = new Vector3(cNear.X, cNear.Y, cNear.Z) / (MathF.Abs(cNear.W) > 1e-6f ? cNear.W : 1f);
        var pFar = new Vector3(cFar.X, cFar.Y, cFar.Z) / (MathF.Abs(cFar.W) > 1e-6f ? cFar.W : 1f);
        var fwd = pFar - pNear;
        return fwd.LengthSquared() > 1e-12f ? Vector3.Normalize(fwd) : null;
    }

    /// <summary>
    /// Renders per-verse sky at Reverse-Z <c>z == 0.0f</c> reading <see cref="VerseIdSrv"/> and
    /// <see cref="VerseEnvironmentGpu"/>[32]. Transitions <paramref name="atmospherePass"/> and any
    /// <paramref name="overrideAtmospheres"/> LUTs into shader-resource state and restores them to
    /// <see cref="ResourceStates.Common"/> after drawing.
    /// </summary>
    public void RecordVerseSky(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        Matrix4x4 invViewProj,
        AtmospherePass atmospherePass,
        Vector3 directionToSun,
        float sunIntensity = 18.0f,
        float skyExposure = 1.45f,
        Vector3? sunColor = null,
        IReadOnlyList<AtmospherePass?>? overrideAtmospheres = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentNullException.ThrowIfNull(atmospherePass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        ValidateViewportDimensions(pbrPass);

        activeFrameSlot = frameSlotIndex;

        var atmoParams = atmospherePass.GetParams(frameSlotIndex);
        var skyViewTex = atmospherePass.GetSkyViewTex(frameSlotIndex);
        var transmittanceTex = atmospherePass.GetTransmittanceTex(frameSlotIndex);
        var skyParams = new SkyFrameParamsGpu
        {
            SunDir = AtmospherePass.SafeNormalizeDirection(directionToSun),
            SunIntensity = sunIntensity,
            SunColor = sunColor ?? new Vector3(1.0f, 0.98f, 0.94f),
            SkyExposure = skyExposure,
            SkyViewSrv = atmospherePass.GetSkyViewSrv(frameSlotIndex).Index,
            TransmittanceSrv = atmospherePass.GetTransmittanceSrv(frameSlotIndex).Index,
            ClampSamplerIdx = atmospherePass.ClampSamplerIdx,
            SkyViewSamplerIdx = atmospherePass.SkyViewSamplerIdx,
            PlanetRadiusM = atmoParams.PlanetRadiusM,
            AtmosphereRadiusM = atmoParams.AtmosphereRadiusM,
            ObserverAltM = atmoParams.ObserverAltM,
            HorizonElevRad = atmospherePass.HorizonElevRad,
        };

        var sBuf = skyParamsBuffers[frameSlotIndex]!;
        var mapped = (byte*)sBuf.Map<byte>(0);
        try
        {
            *(SkyFrameParamsGpu*)mapped = skyParams;
        }
        finally
        {
            sBuf.Unmap(0, null);
        }

        // Validate overrideAtmospheres slot bounds BEFORE issuing any resource state transitions.
        if (overrideAtmospheres is not null)
        {
            for (var i = 0; i < overrideAtmospheres.Count; i++)
            {
                var ov = overrideAtmospheres[i];
                if (ov is null)
                {
                    continue;
                }
                _ = ov.GetSkyViewTex(frameSlotIndex);
                _ = ov.GetTransmittanceTex(frameSlotIndex);
            }
        }

        const ResourceStates lutReadState = ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource;
        skyViewTex.Transition(commandList, lutReadState);
        transmittanceTex.Transition(commandList, lutReadState);
        if (overrideAtmospheres is not null)
        {
            for (var i = 0; i < overrideAtmospheres.Count; i++)
            {
                var ov = overrideAtmospheres[i];
                if (ov is null)
                {
                    continue;
                }
                ov.GetSkyViewTex(frameSlotIndex).Transition(commandList, lutReadState);
                ov.GetTransmittanceTex(frameSlotIndex).Transition(commandList, lutReadState);
            }
        }

        verseIdTex[frameSlotIndex]!.Transition(commandList, lutReadState);

        pbrPass.HdrColor.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.VelocityTarget.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.NormalRoughnessTarget.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.AlbedoMetallicTarget.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthRead);

        commandList.OMSetRenderTargets(
            [pbrPass.HdrRtv, pbrPass.VelocityRtv, pbrPass.NormalRoughnessRtv, pbrPass.AlbedoMetallicRtv],
            pbrPass.DepthReadOnlyDsv);
        commandList.RSSetViewport(new Viewport(0, 0, pbrPass.Width, pbrPass.Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(verseSkyPso!);

        var rc = new VerseSkyRootConstants
        {
            InvViewProj = invViewProj,
            BaseParamsSrv = skyParamsSrvs[frameSlotIndex].Index,
            VerseIdSrv = verseIdSrv[frameSlotIndex].Index,
            VerseEnvSrv = verseEnvSrvs[frameSlotIndex].Index,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 19, &rc, 0);
        commandList.DrawInstanced(3, 1, 0, 0);

        if (overrideAtmospheres is not null)
        {
            for (var i = 0; i < overrideAtmospheres.Count; i++)
            {
                var ov = overrideAtmospheres[i];
                if (ov is null)
                {
                    continue;
                }
                ov.GetSkyViewTex(frameSlotIndex).Transition(commandList, ResourceStates.Common);
                ov.GetTransmittanceTex(frameSlotIndex).Transition(commandList, ResourceStates.Common);
            }
        }
        skyViewTex.Transition(commandList, ResourceStates.Common);
        transmittanceTex.Transition(commandList, ResourceStates.Common);
    }

    private void ValidateViewportDimensions(PbrMeshPass pbrPass)
    {
        if (Width != pbrPass.Width || Height != pbrPass.Height)
        {
            throw new InvalidOperationException(
                $"PortalAperturePass dimensions ({Width}x{Height}) do not match PbrMeshPass dimensions ({pbrPass.Width}x{pbrPass.Height}). Call Resize(pbrPass.Width, pbrPass.Height) before recording.");
        }
    }

    private CpuDescriptorHandle GetVerseIdRtv(int frameSlotIndex) =>
        rtvHeap!.GetCPUDescriptorHandleForHeapStart() + (int)(frameSlotIndex * rtvIncrementSize);

    private void AllocateVerseIdTargets()
    {
        var texDesc = ResourceDescription.Texture2D(
            VerseIdFormat,
            Width,
            Height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.AllowRenderTarget | ResourceFlags.AllowUnorderedAccess);

        var snapDesc = ResourceDescription.Texture2D(
            VerseIdFormat,
            Width,
            Height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.None);

        for (var i = 0; i < frameCount; i++)
        {
            var texRes = device.CreateCommittedResource(
                HeapType.Default,
                texDesc,
                ResourceStates.Common);
            var texName = $"Fensalir.PortalVerseId[{i}]";
            texRes.Name = texName;
            verseIdTex[i] = new D3D12TrackedResource(texRes, ResourceStates.Common, texName);

            device.CreateRenderTargetView(texRes, null, GetVerseIdRtv(i));
            verseIdSrv[i] = bindless.AllocateSrv(texRes, new ShaderResourceViewDescription
            {
                Format = VerseIdFormat,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
            });
            verseIdUav[i] = bindless.AllocateUav(texRes, null, new UnorderedAccessViewDescription
            {
                Format = VerseIdFormat,
                ViewDimension = UnorderedAccessViewDimension.Texture2D,
                Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
            });

            var snapRes = device.CreateCommittedResource(
                HeapType.Default,
                snapDesc,
                ResourceStates.Common);
            var snapName = $"Fensalir.PortalVerseIdSnapshot[{i}]";
            snapRes.Name = snapName;
            verseIdSnapshotTex[i] = new D3D12TrackedResource(snapRes, ResourceStates.Common, snapName);
            verseIdSnapshotSrv[i] = bindless.AllocateSrv(snapRes, new ShaderResourceViewDescription
            {
                Format = VerseIdFormat,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
            });
        }
    }

    private void RetireVerseIdTargets()
    {
        for (var i = 0; i < frameCount; i++)
        {
            if (verseIdSnapshotSrv[i].IsValid)
            {
                bindless.Retire(verseIdSnapshotSrv[i]);
                verseIdSnapshotSrv[i] = BindlessSrv.Invalid;
            }
            if (verseIdSnapshotTex[i] is not null)
            {
                bindless.RetireResource(verseIdSnapshotTex[i]);
                verseIdSnapshotTex[i] = null;
            }

            if (verseIdUav[i].IsValid)
            {
                bindless.Retire(verseIdUav[i]);
                verseIdUav[i] = BindlessUav.Invalid;
            }
            if (verseIdSrv[i].IsValid)
            {
                bindless.Retire(verseIdSrv[i]);
                verseIdSrv[i] = BindlessSrv.Invalid;
            }
            if (verseIdTex[i] is not null)
            {
                bindless.RetireResource(verseIdTex[i]);
                verseIdTex[i] = null;
            }
        }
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
            if (skyParamsSrvs[i].IsValid)
            {
                bindless.Retire(skyParamsSrvs[i]);
                skyParamsSrvs[i] = BindlessSrv.Invalid;
            }
            if (skyParamsBuffers[i] is not null)
            {
                bindless.RetireResource(skyParamsBuffers[i]);
                skyParamsBuffers[i] = null;
            }

            if (verseEnvSrvs[i].IsValid)
            {
                bindless.Retire(verseEnvSrvs[i]);
                verseEnvSrvs[i] = BindlessSrv.Invalid;
            }
            if (verseEnvBuffers[i] is not null)
            {
                bindless.RetireResource(verseEnvBuffers[i]);
                verseEnvBuffers[i] = null;
            }

            if (portalSrvs[i].IsValid)
            {
                bindless.Retire(portalSrvs[i]);
                portalSrvs[i] = BindlessSrv.Invalid;
            }
            if (portalBuffers[i] is not null)
            {
                bindless.RetireResource(portalBuffers[i]);
                portalBuffers[i] = null;
            }
        }

        RetireVerseIdTargets();

        if (rtvHeap is not null)
        {
            bindless.RetireResource(rtvHeap);
            rtvHeap = null;
        }

        if (verseSkyPso is not null) { bindless.RetireResource(verseSkyPso); verseSkyPso = null; }
        if (depthResetNestedPso is not null) { bindless.RetireResource(depthResetNestedPso); depthResetNestedPso = null; }
        if (depthResetPso is not null) { bindless.RetireResource(depthResetPso); depthResetPso = null; }
        if (nearCapPso is not null) { bindless.RetireResource(nearCapPso); nearCapPso = null; }
        if (portalNestedAperturePso is not null) { bindless.RetireResource(portalNestedAperturePso); portalNestedAperturePso = null; }
        if (portalAperturePso is not null) { bindless.RetireResource(portalAperturePso); portalAperturePso = null; }
        if (clearPso is not null) { bindless.RetireResource(clearPso); clearPso = null; }
    }

    private struct Hop1FrameState
    {
        public bool Valid;
        public uint CurrentVerse;
        public uint PortalCount;
        public List<uint>? VisibleVerses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PortalVsRootConstants
    {
        public Matrix4x4 ViewProj;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
        public uint PortalBufferSrv;
        public uint PortalOffset;
        public uint VerseIdSrv;
        public uint Pad3;
        public uint CurrentVerse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PortalApertureRootConstants
    {
        public Matrix4x4 InvViewProj;
        public Vector3 CameraPos;
        public uint PortalBufferSrv;
        public uint PortalCount;
        public uint VerseIdSrv;
        public uint VerseIdUav;
        public uint CurrentVerse;
        public uint Width;
        public uint Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SkyFrameParamsGpu
    {
        public Vector3 SunDir;
        public float SunIntensity;
        public Vector3 SunColor;
        public float SkyExposure;
        public uint SkyViewSrv;
        public uint TransmittanceSrv;
        public uint ClampSamplerIdx;
        public uint SkyViewSamplerIdx;
        public float PlanetRadiusM;
        public float AtmosphereRadiusM;
        public float ObserverAltM;
        public float HorizonElevRad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VerseSkyRootConstants
    {
        public Matrix4x4 InvViewProj;
        public uint BaseParamsSrv;
        public uint VerseIdSrv;
        public uint VerseEnvSrv;
    }
}
