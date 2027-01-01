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

    private readonly BindlessHeap bindless;
    private readonly int frameCount;

    private readonly ID3D12PipelineState? clearPso;
    private readonly ID3D12PipelineState? portalAperturePso;
    private readonly ID3D12PipelineState? nearCapPso;
    private readonly ID3D12PipelineState? depthResetPso;
    private readonly ID3D12PipelineState? verseSkyPso;

    private readonly ID3D12DescriptorHeap? rtvHeap;
    private D3D12TrackedResource? verseIdTex;
    private BindlessSrv verseIdSrv = BindlessSrv.Invalid;
    private BindlessUav verseIdUav = BindlessUav.Invalid;

    private readonly ID3D12Resource?[] portalBuffers;
    private readonly BindlessSrv[] portalSrvs;
    private readonly ID3D12Resource?[] verseEnvBuffers;
    private readonly BindlessSrv[] verseEnvSrvs;
    private readonly ID3D12Resource?[] skyParamsBuffers;
    private readonly BindlessSrv[] skyParamsSrvs;

    private bool disposed;

    public PortalAperturePass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint width,
        uint height,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 1);

        Width = Math.Max(1u, width);
        Height = Math.Max(1u, height);
        this.frameCount = frameCount;

        portalBuffers = new ID3D12Resource?[frameCount];
        portalSrvs = new BindlessSrv[frameCount];
        verseEnvBuffers = new ID3D12Resource?[frameCount];
        verseEnvSrvs = new BindlessSrv[frameCount];
        skyParamsBuffers = new ID3D12Resource?[frameCount];
        skyParamsSrvs = new BindlessSrv[frameCount];
        Array.Fill(portalSrvs, BindlessSrv.Invalid);
        Array.Fill(verseEnvSrvs, BindlessSrv.Invalid);
        Array.Fill(skyParamsSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var apertureVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var nearCapVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.vs.hlsl"), "NearCapVs", DxcShaderCompiler.DefaultVertexProfile);
            var aperturePs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);
            var clearCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.ps.hlsl"), "ClearCs", DxcShaderCompiler.DefaultComputeProfile);
            var nearCapPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.ps.hlsl"), "NearCapPs", DxcShaderCompiler.DefaultPixelProfile);
            var depthResetPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PortalAperture.ps.hlsl"), "DepthResetPs", DxcShaderCompiler.DefaultPixelProfile);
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
                1,
                DescriptorHeapFlags.None));
            rtvHeap.Name = "Fensalir.PortalVerseIdRtvHeap";

            var texDesc = ResourceDescription.Texture2D(
                VerseIdFormat,
                Width,
                Height,
                arraySize: 1,
                mipLevels: 1,
                sampleCount: 1,
                sampleQuality: 0,
                flags: ResourceFlags.AllowRenderTarget | ResourceFlags.AllowUnorderedAccess);
            var texRes = device.CreateCommittedResource(
                HeapType.Default,
                texDesc,
                ResourceStates.UnorderedAccess);
            texRes.Name = "Fensalir.PortalVerseId";
            verseIdTex = new D3D12TrackedResource(texRes, ResourceStates.UnorderedAccess, "Fensalir.PortalVerseId");

            device.CreateRenderTargetView(texRes, null, rtvHeap.GetCPUDescriptorHandleForHeapStart());
            verseIdSrv = bindless.AllocateSrv(texRes, new ShaderResourceViewDescription
            {
                Format = VerseIdFormat,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
            });
            verseIdUav = bindless.AllocateUav(texRes, null, new UnorderedAccessViewDescription
            {
                Format = VerseIdFormat,
                ViewDimension = UnorderedAccessViewDimension.Texture2D,
                Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
            });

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

    public uint Width { get; }
    public uint Height { get; }
    public D3D12TrackedResource VerseIdTex => verseIdTex!;
    public BindlessSrv VerseIdSrv => verseIdSrv;
    public BindlessUav VerseIdUav => verseIdUav;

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
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(currentVerse, MaxVerses);

        if (!environments.IsEmpty)
        {
            UploadEnvironments(frameSlotIndex, environments);
        }

        // 1. Clear VerseIdTex to (currentVerse, 0) via Compute Shader.
        verseIdTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(clearPso!);

        var clearRc = new PortalApertureRootConstants
        {
            VerseIdUav = verseIdUav.Index,
            CurrentVerse = currentVerse,
            Width = Width,
            Height = Height,
        };
        commandList.SetComputeRoot32BitConstants(0, 26, &clearRc, 0);
        commandList.Dispatch((Width + 7u) / 8u, (Height + 7u) / 8u, 1);

        var hasInv = Matrix4x4.Invert(viewProj, out var invViewProj);
        Vector3? cameraForward = null;
        if (hasInv)
        {
            var cNear = Vector4.Transform(new Vector4(0f, 0f, 1f, 1f), invViewProj);
            var cFar = Vector4.Transform(new Vector4(0f, 0f, 0.05f, 1f), invViewProj);
            var pNear = new Vector3(cNear.X, cNear.Y, cNear.Z) / (MathF.Abs(cNear.W) > 1e-6f ? cNear.W : 1f);
            var pFar = new Vector3(cFar.X, cFar.Y, cFar.Z) / (MathF.Abs(cFar.W) > 1e-6f ? cFar.W : 1f);
            var fwd = pFar - pNear;
            if (fwd.LengthSquared() > 1e-12f)
            {
                cameraForward = Vector3.Normalize(fwd);
            }
        }
        else
        {
            invViewProj = Matrix4x4.Identity;
        }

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

        if (gpuPortals.Count == 0)
        {
            verseIdTex.Transition(
                commandList,
                ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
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
        var verseRtv = rtvHeap!.GetCPUDescriptorHandleForHeapStart();

        // 2. Rasterize portal aperture quads against CurrentVerse Reverse-Z depth (read-only).
        verseIdTex.Transition(commandList, ResourceStates.RenderTarget);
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
        };
        commandList.SetGraphicsRoot32BitConstants(0, 17, &drawRc, 0);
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
        verseIdTex.Transition(
            commandList,
            ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthWrite);

        commandList.OMSetRenderTargets([], pbrPass.DepthDsv);
        commandList.SetPipelineState(depthResetPso!);

        var resetRc = new PortalApertureRootConstants
        {
            VerseIdSrv = verseIdSrv.Index,
            CurrentVerse = currentVerse,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 26, &resetRc, 0);
        commandList.DrawInstanced(3, 1, 0, 0);

        return visibleVerses;
    }

    /// <summary>
    /// Renders per-verse sky at Reverse-Z <c>z == 0.0f</c> reading <see cref="VerseIdSrv"/> and
    /// <see cref="VerseEnvironmentGpu"/>[32]. Restores <see cref="AtmospherePass"/> LUTs to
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
        Vector3? sunColor = null)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentNullException.ThrowIfNull(atmospherePass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var atmoParams = atmospherePass.Params;
        var skyParams = new SkyFrameParamsGpu
        {
            SunDir = Vector3.Normalize(directionToSun),
            SunIntensity = sunIntensity,
            SunColor = sunColor ?? new Vector3(1.0f, 0.98f, 0.94f),
            SkyExposure = skyExposure,
            SkyViewSrv = atmospherePass.SkyViewSrv.Index,
            TransmittanceSrv = atmospherePass.TransmittanceSrv.Index,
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

        atmospherePass.SkyViewTex.Transition(
            commandList,
            ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
        atmospherePass.TransmittanceTex.Transition(
            commandList,
            ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
        verseIdTex!.Transition(
            commandList,
            ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);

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
            VerseIdSrv = verseIdSrv.Index,
            VerseEnvSrv = verseEnvSrvs[frameSlotIndex].Index,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 19, &rc, 0);
        commandList.DrawInstanced(3, 1, 0, 0);

        atmospherePass.SkyViewTex.Transition(commandList, ResourceStates.Common);
        atmospherePass.TransmittanceTex.Transition(commandList, ResourceStates.Common);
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
                bindless.Free(skyParamsSrvs[i]);
                skyParamsSrvs[i] = BindlessSrv.Invalid;
            }
            skyParamsBuffers[i]?.Dispose();
            skyParamsBuffers[i] = null;

            if (verseEnvSrvs[i].IsValid)
            {
                bindless.Free(verseEnvSrvs[i]);
                verseEnvSrvs[i] = BindlessSrv.Invalid;
            }
            verseEnvBuffers[i]?.Dispose();
            verseEnvBuffers[i] = null;

            if (portalSrvs[i].IsValid)
            {
                bindless.Free(portalSrvs[i]);
                portalSrvs[i] = BindlessSrv.Invalid;
            }
            portalBuffers[i]?.Dispose();
            portalBuffers[i] = null;
        }

        if (verseIdUav.IsValid)
        {
            bindless.Free(verseIdUav);
            verseIdUav = BindlessUav.Invalid;
        }
        if (verseIdSrv.IsValid)
        {
            bindless.Free(verseIdSrv);
            verseIdSrv = BindlessSrv.Invalid;
        }
        verseIdTex?.Dispose();
        verseIdTex = null;
        rtvHeap?.Dispose();

        verseSkyPso?.Dispose();
        depthResetPso?.Dispose();
        nearCapPso?.Dispose();
        portalAperturePso?.Dispose();
        clearPso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PortalVsRootConstants
    {
        public Matrix4x4 ViewProj;
        public uint PortalBufferSrv;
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
