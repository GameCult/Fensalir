using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.D3D12;

[StructLayout(LayoutKind.Sequential)]
public struct PbrFrameCameraGpu
{
    public Matrix4x4 ViewProjJittered;
    public Matrix4x4 ViewProjUnjittered;
    public Matrix4x4 PrevViewProjUnjittered;
    public Matrix4x4 InvViewProjUnjittered;
    public Vector3 CameraPos;
    public float Pad0;
    public Vector2 JitterNdc;
    public Vector2 PrevJitterNdc;
}

[StructLayout(LayoutKind.Sequential)]
public struct FrameLightingDataGpu
{
    public uint IrradianceSrv;
    public uint PmremSrv;
    public uint BrdfLutSrv;
    public uint PmremMipCount;
    public uint ShadowDataSrv;
    public uint AoSrv;
    public uint ContactShadowSrv;
    public uint LightBufferSrv;
    public uint TileLightHeaderSrv;
    public uint TileLightIndicesSrv;
    public uint TileCountX;
    public uint LightCount;
    public uint ViewportWidth;
    public uint ViewportHeight;
    public uint Pad0;
    public uint Pad1;
    // Cut 18: SkyVisibilityPass indoor/horizon IBL occlusion + IblTint (16-byte aligned rows).
    public uint SkyVisSrv;
    public uint HeightOccSrv;
    public Vector2 SkyVisWorldMinXZ;
    public Vector2 SkyVisWorldInvSizeXZ;
    public uint PadSkyVis0;
    public uint PadSkyVis1;
    public Vector3 IblTint;
    public float PadSkyVis;
    // Cut A2b: Aetheria ZoneLightmap two-mip hemisphere tint hook (offsets 112..159).
    public uint ZoneTintSrv;
    public float ZoneLodLow;
    public float ZoneLodHigh;
    public float ZoneSkyBoost;
    public Vector2 ZoneWorldMinXZ;
    public Vector2 ZoneWorldInvSizeXZ;
    public float ZoneIntensity;
    public float ZonePad0;
    public float ZonePad1;
    public float ZonePad2;

    public FrameLightingDataGpu()
    {
        IrradianceSrv = BindlessSrv.InvalidIndex;
        PmremSrv = BindlessSrv.InvalidIndex;
        BrdfLutSrv = BindlessSrv.InvalidIndex;
        ShadowDataSrv = BindlessSrv.InvalidIndex;
        AoSrv = BindlessSrv.InvalidIndex;
        ContactShadowSrv = BindlessSrv.InvalidIndex;
        LightBufferSrv = BindlessSrv.InvalidIndex;
        TileLightHeaderSrv = BindlessSrv.InvalidIndex;
        TileLightIndicesSrv = BindlessSrv.InvalidIndex;
        SkyVisSrv = BindlessSrv.InvalidIndex;
        HeightOccSrv = BindlessSrv.InvalidIndex;
        ZoneTintSrv = BindlessSrv.InvalidIndex;
        ZoneSkyBoost = 1.0f;
    }
}

public readonly record struct ZoneLightmapParams(
    BindlessSrv? ZoneTintSrv,
    Vector2 WorldMinXZ,
    Vector2 WorldSizeXZ,
    float LodLow = 2.0f,
    float LodHigh = 7.0f,
    float SkyBoost = 2.0f,
    float Intensity = 0.5f)
{
    /// <summary>
    /// Maps Aetheria's centered grid parameters so <c>uv = (worldPos.xz - center) / gridWorldSize + 0.5</c>.
    /// </summary>
    public static ZoneLightmapParams FromAetheria(
        BindlessSrv? tintSrv,
        Vector2 gridCenterXZ,
        float gridWorldSize,
        float lodLow = 2.0f,
        float lodHigh = 7.0f,
        float skyBoost = 2.0f,
        float intensity = 0.5f)
        => new(
            tintSrv,
            gridCenterXZ - new Vector2(gridWorldSize * 0.5f),
            new Vector2(gridWorldSize, gridWorldSize),
            lodLow,
            lodHigh,
            skyBoost,
            intensity);
}

/// <summary>
/// Renders instanced glTF 2.0 PBR meshes into an HDR <see cref="Format.R16G16B16A16_Float"/> target
/// plus jitter-free <see cref="Format.R16G16_Float"/> motion vectors and readable Reverse-Z
/// <see cref="Format.R32_Typeless"/> depth (<see cref="Format.D32_Float"/> DSV +
/// <see cref="Format.R32_Float"/> SRV) using SM 6.6 bindless root constants ONLY.
/// Supports both direct draws and GPU-driven <c>ExecuteIndirect</c> draws.
/// </summary>
public sealed unsafe class PbrMeshPass : IDisposable
{
    public const Format HdrFormat = Format.R16G16B16A16_Float;
    public const Format VelocityFormat = Format.R16G16_Float;
    public const Format NormalRoughnessFormat = Format.R16G16B16A16_Float;
    public const Format AlbedoMetallicFormat = Format.R8G8B8A8_UNorm;
    public const Format DepthFormat = Format.D32_Float;
    public const Format DepthTypelessFormat = Format.R32_Typeless;
    public const Format DepthSrvFormat = Format.R32_Float;

    private readonly BindlessHeap bindless;
    private readonly ID3D12Device device;
    private readonly string shaderDir;
    private readonly byte[] pbrVsBytecode;
    private readonly byte[] depthVsBytecode;
    private readonly byte[] depthPsBytecode;
    private readonly ID3D12PipelineState? opaquePso;
    private readonly ID3D12PipelineState? opaqueCwPso;
    private readonly ID3D12PipelineState? doubleSidedPso;
    private readonly ID3D12PipelineState? doubleSidedCwPso;
    private readonly ID3D12PipelineState? opaquePrepassShadedPso;
    private readonly ID3D12PipelineState? opaquePrepassShadedCwPso;
    private readonly ID3D12PipelineState? doubleSidedPrepassShadedPso;
    private readonly ID3D12PipelineState? doubleSidedPrepassShadedCwPso;
    private readonly ID3D12PipelineState? depthPrepassOpaquePso;
    private readonly ID3D12PipelineState? depthPrepassOpaqueCwPso;
    private readonly ID3D12PipelineState? depthPrepassMaskPso;
    private readonly ID3D12PipelineState? indirectDepthPrepassOpaquePso;
    private readonly List<CustomMaterialSlot> customMaterialSlots = [];
    private readonly Stack<uint> freeCustomMaterialSlots = new();
    private readonly object customMaterialSync = new();
    private BindlessSampler anisoWrapSampler = BindlessSampler.Invalid;
    private BindlessSampler linearClampSampler = BindlessSampler.Invalid;
    private readonly ID3D12DescriptorHeap? rtvHeap;
    private readonly ID3D12DescriptorHeap? dsvHeap;
    private uint rtvIncrementSize;
    private uint dsvIncrementSize;

    private D3D12TrackedResource? hdrColor;
    private D3D12TrackedResource? velocityTarget;
    private D3D12TrackedResource? normalRoughnessTarget;
    private D3D12TrackedResource? albedoMetallicTarget;
    private D3D12TrackedResource? depthTarget;
    private BindlessSrv hdrColorSrv = BindlessSrv.Invalid;
    private BindlessUav hdrColorUav = BindlessUav.Invalid;
    private BindlessSrv velocitySrv = BindlessSrv.Invalid;
    private BindlessSrv normalRoughnessSrv = BindlessSrv.Invalid;
    private BindlessSrv albedoMetallicSrv = BindlessSrv.Invalid;
    private BindlessSrv depthSrv = BindlessSrv.Invalid;

    private readonly ID3D12Resource?[] instanceBuffers;
    private readonly BindlessSrv[] instanceSrvs;
    private readonly ID3D12Resource?[] prepassInstanceBuffers;
    private readonly BindlessSrv[] prepassInstanceSrvs;
    private readonly ID3D12Resource?[] frameCameraBuffers;
    private readonly BindlessSrv[] frameCameraSrvs;
    private readonly (float ZNear, float ZFar)[] frameCameraPlanes;
    private readonly ID3D12Resource?[] frameLightingBuffers;
    private readonly BindlessSrv[] frameLightingSrvs;
    private readonly int[] instanceWriteOffsets;
    private readonly int[] passWriteSlices;
    private readonly int frameCount;
    private readonly int instanceCapacity = 4096;
    private const int MaxPassSlicesPerFrame = 32;
    private const int PrepassCameraSlice = MaxPassSlicesPerFrame - 1;
    private bool disposed;

    public static string DefaultShaderDirectory => Path.Combine(AppContext.BaseDirectory, "Shaders");

    /// <summary>
    /// Creates a right-handed perspective projection matrix using Reverse-Z depth
    /// (near maps to 1.0, far maps to 0.0) for use with <see cref="ComparisonFunction.GreaterEqual"/>.
    /// </summary>
    public static Matrix4x4 CreatePerspectiveFieldOfViewReverseZ(
        float fovY,
        float aspect,
        float nearPlane,
        float farPlane)
    {
        var yScale = 1.0f / MathF.Tan(fovY * 0.5f);
        var xScale = yScale / aspect;
        var range = farPlane - nearPlane;

        return new Matrix4x4(
            xScale, 0f, 0f, 0f,
            0f, yScale, 0f, 0f,
            0f, 0f, nearPlane / range, -1.0f,
            0f, 0f, (farPlane * nearPlane) / range, 0f);
    }

    public PbrMeshPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint width,
        uint height,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }

        this.frameCount = frameCount;
        instanceBuffers = new ID3D12Resource?[frameCount];
        instanceSrvs = new BindlessSrv[frameCount];
        prepassInstanceBuffers = new ID3D12Resource?[frameCount];
        prepassInstanceSrvs = new BindlessSrv[frameCount];
        frameCameraBuffers = new ID3D12Resource?[frameCount];
        frameCameraSrvs = new BindlessSrv[frameCount * MaxPassSlicesPerFrame];
        frameCameraPlanes = new (float ZNear, float ZFar)[frameCount * MaxPassSlicesPerFrame];
        Array.Fill(frameCameraPlanes, (0.25f, 500.0f));
        frameLightingBuffers = new ID3D12Resource?[frameCount];
        frameLightingSrvs = new BindlessSrv[frameCount * MaxPassSlicesPerFrame];
        instanceWriteOffsets = new int[frameCount];
        passWriteSlices = new int[frameCount];
        Array.Fill(instanceSrvs, BindlessSrv.Invalid);
        Array.Fill(prepassInstanceSrvs, BindlessSrv.Invalid);
        Array.Fill(frameCameraSrvs, BindlessSrv.Invalid);
        Array.Fill(frameLightingSrvs, BindlessSrv.Invalid);

        Width = Math.Max(1u, width);
        Height = Math.Max(1u, height);

        try
        {
            device = fensalirDevice.Device;
            shaderDir = DefaultShaderDirectory;
            var compiler = new DxcShaderCompiler();
            var vs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PbrMesh.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(Path.Combine(shaderDir, "PbrMesh.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);
            var depthVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ShadowDepth.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var depthPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ShadowDepth.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

            pbrVsBytecode = vs.ToArray();
            var pbrPsBytecode = ps.ToArray();
            depthVsBytecode = depthVs.ToArray();
            depthPsBytecode = depthPs.ToArray();

            opaquePso = device.CreateGraphicsPipelineState(
                CreatePbrPsoDesc(pbrVsBytecode, pbrPsBytecode, CullMode.Back, ReverseZDepthWrite));
            opaquePso.Name = "Fensalir.PbrMeshOpaquePso";

            opaqueCwPso = device.CreateGraphicsPipelineState(
                CreatePbrPsoDesc(pbrVsBytecode, pbrPsBytecode, CullMode.Back, ReverseZDepthWrite, frontCounterClockwise: false));
            opaqueCwPso.Name = "Fensalir.PbrMeshOpaqueCwPso";

            doubleSidedPso = device.CreateGraphicsPipelineState(
                CreatePbrPsoDesc(pbrVsBytecode, pbrPsBytecode, CullMode.None, ReverseZDepthWrite));
            doubleSidedPso.Name = "Fensalir.PbrMeshDoubleSidedPso";

            doubleSidedCwPso = device.CreateGraphicsPipelineState(
                CreatePbrPsoDesc(pbrVsBytecode, pbrPsBytecode, CullMode.None, ReverseZDepthWrite, frontCounterClockwise: false));
            doubleSidedCwPso.Name = "Fensalir.PbrMeshDoubleSidedCwPso";

            opaquePrepassShadedPso = device.CreateGraphicsPipelineState(
                CreatePbrPsoDesc(pbrVsBytecode, pbrPsBytecode, CullMode.Back, ReverseZDepthReadOnly));
            opaquePrepassShadedPso.Name = "Fensalir.PbrMeshOpaquePrepassShadedPso";

            opaquePrepassShadedCwPso = device.CreateGraphicsPipelineState(
                CreatePbrPsoDesc(pbrVsBytecode, pbrPsBytecode, CullMode.Back, ReverseZDepthReadOnly, frontCounterClockwise: false));
            opaquePrepassShadedCwPso.Name = "Fensalir.PbrMeshOpaquePrepassShadedCwPso";

            doubleSidedPrepassShadedPso = device.CreateGraphicsPipelineState(
                CreatePbrPsoDesc(pbrVsBytecode, pbrPsBytecode, CullMode.None, ReverseZDepthReadOnly));
            doubleSidedPrepassShadedPso.Name = "Fensalir.PbrMeshDoubleSidedPrepassShadedPso";

            doubleSidedPrepassShadedCwPso = device.CreateGraphicsPipelineState(
                CreatePbrPsoDesc(pbrVsBytecode, pbrPsBytecode, CullMode.None, ReverseZDepthReadOnly, frontCounterClockwise: false));
            doubleSidedPrepassShadedCwPso.Name = "Fensalir.PbrMeshDoubleSidedPrepassShadedCwPso";

            depthPrepassOpaquePso = device.CreateGraphicsPipelineState(
                CreateDepthPrepassPsoDesc(depthVsBytecode, null, CullMode.Back));
            depthPrepassOpaquePso.Name = "Fensalir.DepthPrepassOpaquePso";

            depthPrepassOpaqueCwPso = device.CreateGraphicsPipelineState(
                CreateDepthPrepassPsoDesc(depthVsBytecode, null, CullMode.Back, frontCounterClockwise: false));
            depthPrepassOpaqueCwPso.Name = "Fensalir.DepthPrepassOpaqueCwPso";

            depthPrepassMaskPso = device.CreateGraphicsPipelineState(
                CreateDepthPrepassPsoDesc(depthVsBytecode, depthPsBytecode, CullMode.None));
            depthPrepassMaskPso.Name = "Fensalir.DepthPrepassMaskPso";

            indirectDepthPrepassOpaquePso = device.CreateGraphicsPipelineState(
                CreateDepthPrepassPsoDesc(pbrVsBytecode, null, CullMode.Back));
            indirectDepthPrepassOpaquePso.Name = "Fensalir.IndirectDepthPrepassOpaquePso";

            anisoWrapSampler = bindless.AllocateSampler(new SamplerDescription
            {
                Filter = Filter.Anisotropic,
                AddressU = TextureAddressMode.Wrap,
                AddressV = TextureAddressMode.Wrap,
                AddressW = TextureAddressMode.Wrap,
                MaxAnisotropy = 8,
                MinLOD = 0,
                MaxLOD = float.MaxValue,
            });
            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);

            rtvHeap = fensalirDevice.Device.CreateDescriptorHeap(new DescriptorHeapDescription(
                DescriptorHeapType.RenderTargetView, 4, DescriptorHeapFlags.None));
            rtvHeap.Name = "Fensalir.PbrRtvHeap";
            rtvIncrementSize = fensalirDevice.Device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);

            dsvHeap = fensalirDevice.Device.CreateDescriptorHeap(new DescriptorHeapDescription(
                DescriptorHeapType.DepthStencilView, 2, DescriptorHeapFlags.None));
            dsvHeap.Name = "Fensalir.PbrDsvHeap";
            dsvIncrementSize = fensalirDevice.Device.GetDescriptorHandleIncrementSize(DescriptorHeapType.DepthStencilView);

            (hdrColor, hdrColorSrv, hdrColorUav, velocityTarget, velocitySrv, normalRoughnessTarget, normalRoughnessSrv, albedoMetallicTarget, albedoMetallicSrv, depthTarget, depthSrv) = CreateTargets(fensalirDevice.Device, Width, Height);

            var instStride = (ulong)Unsafe.SizeOf<PbrInstanceGpu>();
            var camStride = (ulong)Unsafe.SizeOf<PbrFrameCameraGpu>();
            var flStride = (ulong)Unsafe.SizeOf<FrameLightingDataGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var buf = fensalirDevice.Device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(instStride * (ulong)instanceCapacity),
                    ResourceStates.GenericRead);
                buf.Name = $"Fensalir.PbrInstances[{i}]";
                instanceBuffers[i] = buf;
                instanceSrvs[i] = bindless.AllocateSrv(buf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = (uint)instanceCapacity,
                        StructureByteStride = (uint)instStride,
                    },
                });

                var preBuf = fensalirDevice.Device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(instStride * (ulong)instanceCapacity),
                    ResourceStates.GenericRead);
                preBuf.Name = $"Fensalir.PbrPrepassInstances[{i}]";
                prepassInstanceBuffers[i] = preBuf;
                prepassInstanceSrvs[i] = bindless.AllocateSrv(preBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = (uint)instanceCapacity,
                        StructureByteStride = (uint)instStride,
                    },
                });

                var camBuf = fensalirDevice.Device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(camStride * MaxPassSlicesPerFrame),
                    ResourceStates.GenericRead);
                camBuf.Name = $"Fensalir.PbrFrameCamera[{i}]";
                frameCameraBuffers[i] = camBuf;
                for (var s = 0; s < MaxPassSlicesPerFrame; s++)
                {
                    frameCameraSrvs[i * MaxPassSlicesPerFrame + s] = bindless.AllocateSrv(camBuf, new ShaderResourceViewDescription
                    {
                        Format = Format.Unknown,
                        ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                        Shader4ComponentMapping = ShaderComponentMapping.Default,
                        Buffer = new BufferShaderResourceView
                        {
                            FirstElement = (uint)s,
                            NumElements = 1,
                            StructureByteStride = (uint)camStride,
                        },
                    });
                }

                var flBuf = fensalirDevice.Device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(flStride * MaxPassSlicesPerFrame),
                    ResourceStates.GenericRead);
                flBuf.Name = $"Fensalir.FrameLightingData[{i}]";
                frameLightingBuffers[i] = flBuf;
                for (var s = 0; s < MaxPassSlicesPerFrame; s++)
                {
                    frameLightingSrvs[i * MaxPassSlicesPerFrame + s] = bindless.AllocateSrv(flBuf, new ShaderResourceViewDescription
                    {
                        Format = Format.Unknown,
                        ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                        Shader4ComponentMapping = ShaderComponentMapping.Default,
                        Buffer = new BufferShaderResourceView
                        {
                            FirstElement = (uint)s,
                            NumElements = 1,
                            StructureByteStride = (uint)flStride,
                        },
                    });
                }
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
    public D3D12TrackedResource HdrColor => hdrColor!;
    public BindlessSrv HdrColorSrv => hdrColorSrv;
    public BindlessUav HdrColorUav => hdrColorUav;
    public D3D12TrackedResource VelocityTarget => velocityTarget!;
    public BindlessSrv VelocitySrv => velocitySrv;
    public D3D12TrackedResource NormalRoughnessTarget => normalRoughnessTarget!;
    public BindlessSrv NormalRoughnessSrv => normalRoughnessSrv;
    public D3D12TrackedResource AlbedoMetallicTarget => albedoMetallicTarget!;
    public BindlessSrv AlbedoMetallicSrv => albedoMetallicSrv;
    public D3D12TrackedResource DepthTarget => depthTarget!;
    public BindlessSrv DepthSrv => depthSrv;
    public CpuDescriptorHandle HdrRtv => rtvHeap!.GetCPUDescriptorHandleForHeapStart();
    public CpuDescriptorHandle VelocityRtv => rtvHeap!.GetCPUDescriptorHandleForHeapStart() + (int)rtvIncrementSize;
    public CpuDescriptorHandle NormalRoughnessRtv => rtvHeap!.GetCPUDescriptorHandleForHeapStart() + (int)(rtvIncrementSize * 2u);
    public CpuDescriptorHandle AlbedoMetallicRtv => rtvHeap!.GetCPUDescriptorHandleForHeapStart() + (int)(rtvIncrementSize * 3u);
    public CpuDescriptorHandle DepthDsv => dsvHeap!.GetCPUDescriptorHandleForHeapStart();
    public CpuDescriptorHandle DepthReadOnlyDsv => dsvHeap!.GetCPUDescriptorHandleForHeapStart() + (int)dsvIncrementSize;
    public BindlessSrv GetFrameCameraSrv(int frameSlotIndex, int passSlice = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        ArgumentOutOfRangeException.ThrowIfNegative(passSlice);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(passSlice, MaxPassSlicesPerFrame);
        return frameCameraSrvs[frameSlotIndex * MaxPassSlicesPerFrame + passSlice];
    }
    public BindlessSrv GetFrameLightingSrv(int frameSlotIndex) => frameLightingSrvs[frameSlotIndex * MaxPassSlicesPerFrame];

    public BindlessSrv UpdateFrameLighting(int frameSlotIndex, in FrameLightingDataGpu lighting)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var buf = frameLightingBuffers[frameSlotIndex]!;
        var mapped = (byte*)buf.Map<byte>(0);
        try
        {
            *(FrameLightingDataGpu*)mapped = lighting;
        }
        finally
        {
            buf.Unmap(0, null);
        }
        return frameLightingSrvs[frameSlotIndex * MaxPassSlicesPerFrame];
    }

    public readonly record struct DrawItem(
        GltfGpuMesh Mesh,
        Matrix4x4 WorldTransform,
        Matrix4x4? PrevWorldTransform = null,
        uint VerseMask = uint.MaxValue,
        CustomMaterialHandle CustomMaterial = default,
        BindlessSrv? CustomDataSrv = null,
        uint CustomDataIndex = 0u,
        CustomRootConstants64 CustomInline = default)
    {
        public Matrix4x4 EffectivePrevWorldTransform => PrevWorldTransform ?? WorldTransform;
    }

    public CustomMaterialHandle RegisterCustomShader(CustomShaderDesc desc)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(desc);
        ArgumentException.ThrowIfNullOrWhiteSpace(desc.Name);
        desc.PixelShader.Validate(nameof(desc.PixelShader));
        desc.VertexShader?.Validate(nameof(desc.VertexShader));
        desc.DepthVertexShader?.Validate(nameof(desc.DepthVertexShader));
        desc.DepthPixelShader?.Validate(nameof(desc.DepthPixelShader));
        desc.ShadowVertexShader?.Validate(nameof(desc.ShadowVertexShader));
        desc.ShadowPixelShader?.Validate(nameof(desc.ShadowPixelShader));

        var includeDirs = BuildIncludeDirectories(desc.IncludeDirectories);
        var compiler = new DxcShaderCompiler();

        ID3D12PipelineState? mainPso = null;
        ID3D12PipelineState? prepassShadedPso = null;
        ID3D12PipelineState? depthPrepassPso = null;
        ID3D12PipelineState? shadowPso = null;

        try
        {
            var mainVsBytecode = desc.VertexShader is { } vsStage
                ? CompileCustomStage(compiler, vsStage, DxcShaderCompiler.DefaultVertexProfile, includeDirs)
                : pbrVsBytecode;
            var mainPsBytecode = CompileCustomStage(
                compiler, desc.PixelShader, DxcShaderCompiler.DefaultPixelProfile, includeDirs);

            mainPso = device.CreateGraphicsPipelineState(
                CreatePbrPsoDesc(mainVsBytecode, mainPsBytecode, desc.CullMode, ReverseZDepthWrite));
            mainPso.Name = $"Fensalir.CustomPbrMain[{desc.Name}]";

            prepassShadedPso = device.CreateGraphicsPipelineState(
                CreatePbrPsoDesc(mainVsBytecode, mainPsBytecode, desc.CullMode, ReverseZDepthReadOnly));
            prepassShadedPso.Name = $"Fensalir.CustomPbrPrepassShaded[{desc.Name}]";

            if (desc.DepthMode == CustomShaderDepthMode.Custom)
            {
                var depthVs = desc.DepthVertexShader is { } dvsStage
                    ? CompileCustomStage(compiler, dvsStage, DxcShaderCompiler.DefaultVertexProfile, includeDirs)
                    : mainVsBytecode;
                var depthPs = desc.DepthPixelShader is { } dpsStage
                    ? CompileCustomStage(compiler, dpsStage, DxcShaderCompiler.DefaultPixelProfile, includeDirs)
                    : null;

                depthPrepassPso = device.CreateGraphicsPipelineState(
                    CreateDepthPrepassPsoDesc(depthVs, depthPs, desc.CullMode));
                depthPrepassPso.Name = $"Fensalir.CustomDepthPrepass[{desc.Name}]";
            }

            if (desc.ShadowMode == CustomShaderShadowMode.Custom)
            {
                var shadowVs = desc.ShadowVertexShader is { } svsStage
                    ? CompileCustomStage(compiler, svsStage, DxcShaderCompiler.DefaultVertexProfile, includeDirs)
                    : depthVsBytecode;
                var shadowPs = desc.ShadowPixelShader is { } spsStage
                    ? CompileCustomStage(compiler, spsStage, DxcShaderCompiler.DefaultPixelProfile, includeDirs)
                    : null;

                shadowPso = device.CreateGraphicsPipelineState(
                    ShadowPass.CreateShadowPsoDesc(bindless.RootSignature, shadowVs, shadowPs, desc.CullMode));
                shadowPso.Name = $"Fensalir.CustomShadow[{desc.Name}]";
            }

            lock (customMaterialSync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);

                uint slotIndex;
                CustomMaterialSlot slot;
                if (freeCustomMaterialSlots.TryPop(out var recycled))
                {
                    slotIndex = recycled;
                    slot = customMaterialSlots[(int)slotIndex];
                }
                else
                {
                    slotIndex = (uint)customMaterialSlots.Count;
                    slot = new CustomMaterialSlot { Generation = 1u };
                    customMaterialSlots.Add(slot);
                }

                slot.Occupied = true;
                slot.Name = desc.Name;
                slot.DepthMode = desc.DepthMode;
                slot.ShadowMode = desc.ShadowMode;
                slot.MainPso = mainPso;
                slot.PrepassShadedPso = prepassShadedPso;
                slot.DepthPrepassPso = depthPrepassPso;
                slot.ShadowPso = shadowPso;

                return new CustomMaterialHandle(slotIndex, slot.Generation);
            }
        }
        catch
        {
            shadowPso?.Dispose();
            depthPrepassPso?.Dispose();
            prepassShadedPso?.Dispose();
            mainPso?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Unregisters a custom material shader and fence-retires its PSOs via <see cref="BindlessHeap.RetireResource"/>.
    /// </summary>
    public bool UnregisterCustomShader(CustomMaterialHandle handle)
    {
        if (!handle.IsValid)
        {
            return false;
        }

        lock (customMaterialSync)
        {
            if (handle.Slot >= customMaterialSlots.Count)
            {
                return false;
            }

            var slot = customMaterialSlots[(int)handle.Slot];
            if (!slot.Occupied || slot.Generation != handle.Generation)
            {
                return false;
            }

            bindless.RetireResource(slot.ShadowPso);
            bindless.RetireResource(slot.DepthPrepassPso);
            bindless.RetireResource(slot.PrepassShadedPso);
            bindless.RetireResource(slot.MainPso);
            slot.ShadowPso = null;
            slot.DepthPrepassPso = null;
            slot.PrepassShadedPso = null;
            slot.MainPso = null;
            slot.Name = string.Empty;
            slot.Occupied = false;
            slot.Generation = slot.Generation == uint.MaxValue ? 1u : slot.Generation + 1u;
            freeCustomMaterialSlots.Push(handle.Slot);
            return true;
        }
    }

    internal bool TryGetCustomShadowRouting(
        CustomMaterialHandle handle,
        out CustomShaderShadowMode mode,
        out ID3D12PipelineState? pso)
    {
        if (TryGetCustomMaterialSlot(handle, out var slot))
        {
            mode = slot.ShadowMode;
            pso = slot.ShadowPso;
            return true;
        }

        mode = default;
        pso = null;
        return false;
    }

    private bool TryGetCustomMaterialSlot(CustomMaterialHandle handle, out CustomMaterialSlot slot)
    {
        if (!handle.IsValid)
        {
            slot = null!;
            return false;
        }

        lock (customMaterialSync)
        {
            if (handle.Slot < customMaterialSlots.Count)
            {
                var candidate = customMaterialSlots[(int)handle.Slot];
                if (candidate.Occupied && candidate.Generation == handle.Generation)
                {
                    slot = candidate;
                    return true;
                }
            }
        }

        slot = null!;
        return false;
    }

    private IReadOnlyList<string> BuildIncludeDirectories(IReadOnlyList<string>? userIncludeDirs)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var result = new List<string>();

        if (userIncludeDirs is not null)
        {
            foreach (var dir in userIncludeDirs)
            {
                if (string.IsNullOrWhiteSpace(dir))
                {
                    continue;
                }

                var full = Path.GetFullPath(dir);
                if (seen.Add(full))
                {
                    result.Add(full);
                }
            }
        }

        var defaultFull = Path.GetFullPath(shaderDir);
        if (seen.Add(defaultFull))
        {
            result.Add(defaultFull);
        }

        return result;
    }

    private static byte[] CompileCustomStage(
        DxcShaderCompiler compiler,
        ShaderStageSource stage,
        string profile,
        IReadOnlyList<string> includeDirs)
    {
        if (stage.FilePath is not null)
        {
            return compiler.LoadOrCompile(
                stage.FilePath,
                stage.EntryPoint,
                profile,
                defines: stage.Defines,
                additionalIncludeDirectories: includeDirs).ToArray();
        }

        return compiler.CompileSource(
            stage.Source!,
            stage.SourceName,
            stage.EntryPoint,
            profile,
            includeDirectory: null,
            defines: stage.Defines,
            additionalIncludeDirectories: includeDirs).ToArray();
    }

    private static DepthStencilDescription ReverseZDepthWrite
    {
        get
        {
            var desc = DepthStencilDescription.Default;
            desc.DepthFunc = ComparisonFunction.GreaterEqual;
            return desc;
        }
    }

    private static DepthStencilDescription ReverseZDepthReadOnly
    {
        get
        {
            var desc = DepthStencilDescription.Default;
            desc.DepthWriteMask = DepthWriteMask.Zero;
            desc.DepthFunc = ComparisonFunction.GreaterEqual;
            return desc;
        }
    }

    private GraphicsPipelineStateDescription CreatePbrPsoDesc(
        byte[] vsBytecode,
        byte[] psBytecode,
        CullMode cullMode,
        DepthStencilDescription depthState,
        bool frontCounterClockwise = true) => new()
    {
        RootSignature = bindless.RootSignature,
        VertexShader = vsBytecode,
        PixelShader = psBytecode,
        BlendState = BlendDescription.Opaque,
        SampleMask = uint.MaxValue,
        RasterizerState = new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = cullMode,
            FrontCounterClockwise = frontCounterClockwise,
            DepthClipEnable = true,
        },
        DepthStencilState = depthState,
        InputLayout = new InputLayoutDescription([]),
        PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
        RenderTargetFormats = [HdrFormat, VelocityFormat, NormalRoughnessFormat, AlbedoMetallicFormat],
        DepthStencilFormat = DepthFormat,
        SampleDescription = new SampleDescription(1, 0),
    };

    private GraphicsPipelineStateDescription CreateDepthPrepassPsoDesc(
        byte[] vertexShaderBytecode,
        byte[]? pixelShaderBytecode,
        CullMode cullMode,
        bool frontCounterClockwise = true) => new()
    {
        RootSignature = bindless.RootSignature,
        VertexShader = vertexShaderBytecode,
        PixelShader = pixelShaderBytecode,
        BlendState = BlendDescription.Opaque,
        SampleMask = uint.MaxValue,
        RasterizerState = new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = cullMode,
            FrontCounterClockwise = frontCounterClockwise,
            DepthClipEnable = true,
        },
        DepthStencilState = ReverseZDepthWrite,
        InputLayout = new InputLayoutDescription([]),
        PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
        RenderTargetFormats = [],
        DepthStencilFormat = DepthFormat,
        SampleDescription = new SampleDescription(1, 0),
    };

    public BindlessSrv UpdateFrameCamera(
        int frameSlotIndex,
        Matrix4x4 viewProjUnjittered,
        Matrix4x4 prevViewProjUnjittered,
        Matrix4x4 viewProjJittered,
        Vector3 cameraPos,
        Vector2 jitterNdc,
        Vector2 prevJitterNdc,
        int passSlice = 0) =>
        UpdateFrameCameraSlice(
            frameSlotIndex,
            passSlice,
            viewProjUnjittered,
            prevViewProjUnjittered,
            viewProjJittered,
            cameraPos,
            jitterNdc,
            prevJitterNdc);

    private BindlessSrv UpdateFrameCameraSlice(
        int frameSlotIndex,
        int sliceIndex,
        Matrix4x4 viewProjUnjittered,
        Matrix4x4 prevViewProjUnjittered,
        Matrix4x4 viewProjJittered,
        Vector3 cameraPos,
        Vector2 jitterNdc,
        Vector2 prevJitterNdc)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        ArgumentOutOfRangeException.ThrowIfNegative(sliceIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(sliceIndex, MaxPassSlicesPerFrame);

        var invViewProjUnjittered = Matrix4x4.Invert(viewProjUnjittered, out var inv)
            ? inv
            : Matrix4x4.Identity;

        frameCameraPlanes[frameSlotIndex * MaxPassSlicesPerFrame + sliceIndex] =
            ExtractReverseZPlanesFromInvViewProj(invViewProjUnjittered, cameraPos);

        var cam = new PbrFrameCameraGpu
        {
            ViewProjJittered = viewProjJittered,
            ViewProjUnjittered = viewProjUnjittered,
            PrevViewProjUnjittered = prevViewProjUnjittered,
            InvViewProjUnjittered = invViewProjUnjittered,
            CameraPos = cameraPos,
            JitterNdc = jitterNdc,
            PrevJitterNdc = prevJitterNdc,
        };

        var camBuf = frameCameraBuffers[frameSlotIndex]!;
        var mapped = (byte*)camBuf.Map<byte>(0);
        try
        {
            ((PbrFrameCameraGpu*)mapped)[sliceIndex] = cam;
        }
        finally
        {
            camBuf.Unmap(0, null);
        }

        return frameCameraSrvs[frameSlotIndex * MaxPassSlicesPerFrame + sliceIndex];
    }

    internal static (float ZNear, float ZFar) ExtractReverseZPlanesFromInvViewProj(
        Matrix4x4 invViewProj,
        Vector3 cameraPos)
    {
        var pNear = Vector4.Transform(new Vector4(0f, 0f, 1f, 1f), invViewProj);
        var pFar = Vector4.Transform(new Vector4(0f, 0f, 0f, 1f), invViewProj);
        if (MathF.Abs(pNear.W) > 1e-7f && MathF.Abs(pFar.W) > 1e-7f)
        {
            var worldNear = new Vector3(pNear.X, pNear.Y, pNear.Z) / pNear.W;
            var worldFar = new Vector3(pFar.X, pFar.Y, pFar.Z) / pFar.W;
            var zNear = Vector3.Distance(worldNear, cameraPos);
            var zFar = Vector3.Distance(worldFar, cameraPos);
            if (float.IsFinite(zNear) && float.IsFinite(zFar) && zNear > 1e-5f && zFar > zNear)
            {
                return (zNear, zFar);
            }
        }
        return (0.25f, 500.0f);
    }

    internal (float ZNear, float ZFar) GetFrameCameraPlanes(int frameSlotIndex, BindlessSrv? cameraSrv = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var baseIdx = frameSlotIndex * MaxPassSlicesPerFrame;
        if (cameraSrv is { IsValid: true } srv)
        {
            for (var s = 0; s < MaxPassSlicesPerFrame; s++)
            {
                if (frameCameraSrvs[baseIdx + s] == srv)
                {
                    return frameCameraPlanes[baseIdx + s];
                }
            }
        }
        return frameCameraPlanes[baseIdx];
    }

    private BindlessSrv UploadFrameLighting(
        int frameSlotIndex,
        int sliceIndex,
        IblResources? ibl,
        BindlessSrv? shadowDataSrv,
        BindlessSrv? aoSrv,
        BindlessSrv? contactShadowSrv,
        BindlessSrv? lightBufferSrv,
        BindlessSrv? tileLightHeaderSrv,
        BindlessSrv? tileLightIndicesSrv,
        uint tileCountX,
        uint lightCount,
        BindlessSrv? skyVisSrv = null,
        BindlessSrv? heightOccSrv = null,
        Vector2 skyVisWorldMinXZ = default,
        Vector2 skyVisWorldSizeXZ = default,
        Vector3? iblTint = null,
        ZoneLightmapParams? zoneLightmap = null)
    {
        var invSizeXZ = (skyVisWorldSizeXZ.X > 1e-5f && skyVisWorldSizeXZ.Y > 1e-5f)
            ? new Vector2(1.0f / skyVisWorldSizeXZ.X, 1.0f / skyVisWorldSizeXZ.Y)
            : Vector2.Zero;

        var zoneTintSrv = BindlessSrv.InvalidIndex;
        var zoneLodLow = 0f;
        var zoneLodHigh = 0f;
        var zoneSkyBoost = 1f;
        var zoneWorldMinXZ = Vector2.Zero;
        var zoneWorldInvSizeXZ = Vector2.Zero;
        var zoneIntensity = 0f;

        if (zoneLightmap is { ZoneTintSrv: { IsValid: true } zSrv } zl &&
            float.IsFinite(zl.Intensity) &&
            zl.Intensity > 0f)
        {
            zoneTintSrv = zSrv.Index;
            zoneLodLow = (float.IsFinite(zl.LodLow) && zl.LodLow >= 0f) ? zl.LodLow : 0f;
            zoneLodHigh = (float.IsFinite(zl.LodHigh) && zl.LodHigh >= 0f) ? zl.LodHigh : 0f;
            zoneSkyBoost = (float.IsFinite(zl.SkyBoost) && zl.SkyBoost >= 0f) ? zl.SkyBoost : 1f;
            zoneWorldMinXZ = new Vector2(
                float.IsFinite(zl.WorldMinXZ.X) ? zl.WorldMinXZ.X : 0f,
                float.IsFinite(zl.WorldMinXZ.Y) ? zl.WorldMinXZ.Y : 0f);
            var invX = (float.IsFinite(zl.WorldSizeXZ.X) && MathF.Abs(zl.WorldSizeXZ.X) > 1e-5f)
                ? 1f / zl.WorldSizeXZ.X
                : 0f;
            var invY = (float.IsFinite(zl.WorldSizeXZ.Y) && MathF.Abs(zl.WorldSizeXZ.Y) > 1e-5f)
                ? 1f / zl.WorldSizeXZ.Y
                : 0f;
            zoneWorldInvSizeXZ = new Vector2(invX, invY);
            zoneIntensity = zl.Intensity;
        }

        var fl = new FrameLightingDataGpu
        {
            IrradianceSrv = ibl is not null ? ibl.IrradianceSrv.Index : uint.MaxValue,
            PmremSrv = ibl is not null ? ibl.PmremSrv.Index : uint.MaxValue,
            BrdfLutSrv = ibl is not null ? ibl.BrdfLutSrv.Index : uint.MaxValue,
            PmremMipCount = ibl is not null ? ibl.PmremMipCount : 0u,
            ShadowDataSrv = shadowDataSrv is { IsValid: true } s ? s.Index : uint.MaxValue,
            AoSrv = aoSrv is { IsValid: true } a ? a.Index : uint.MaxValue,
            ContactShadowSrv = contactShadowSrv is { IsValid: true } cs ? cs.Index : uint.MaxValue,
            LightBufferSrv = lightBufferSrv is { IsValid: true } lb ? lb.Index : uint.MaxValue,
            TileLightHeaderSrv = tileLightHeaderSrv is { IsValid: true } th ? th.Index : uint.MaxValue,
            TileLightIndicesSrv = tileLightIndicesSrv is { IsValid: true } ti ? ti.Index : uint.MaxValue,
            TileCountX = tileCountX,
            LightCount = lightCount,
            ViewportWidth = Width,
            ViewportHeight = Height,
            SkyVisSrv = skyVisSrv is { IsValid: true } sv ? sv.Index : uint.MaxValue,
            HeightOccSrv = heightOccSrv is { IsValid: true } ho ? ho.Index : uint.MaxValue,
            SkyVisWorldMinXZ = skyVisWorldMinXZ,
            SkyVisWorldInvSizeXZ = invSizeXZ,
            IblTint = iblTint ?? Vector3.One,
            ZoneTintSrv = zoneTintSrv,
            ZoneLodLow = zoneLodLow,
            ZoneLodHigh = zoneLodHigh,
            ZoneSkyBoost = zoneSkyBoost,
            ZoneWorldMinXZ = zoneWorldMinXZ,
            ZoneWorldInvSizeXZ = zoneWorldInvSizeXZ,
            ZoneIntensity = zoneIntensity,
        };
        var flBuf = frameLightingBuffers[frameSlotIndex]!;
        var flMapped = (byte*)flBuf.Map<byte>(0);
        try
        {
            ((FrameLightingDataGpu*)flMapped)[sliceIndex] = fl;
        }
        finally
        {
            flBuf.Unmap(0, null);
        }
        return frameLightingSrvs[frameSlotIndex * MaxPassSlicesPerFrame + sliceIndex];
    }

    /// <summary>
    /// Renders the Reverse-Z depth prepass (opaque + alpha-masked primitives, color writes disabled).
    /// When <paramref name="transitionForComputeRead"/> is true, transitions the depth buffer to
    /// <see cref="ResourceStates.NonPixelShaderResource"/> so AsyncComputeQueue can read it directly.
    /// </summary>
    public void RecordDepthPrepass(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        Matrix4x4 viewProj,
        IReadOnlyList<DrawItem> drawItems,
        bool transitionForComputeRead = true,
        uint activeVerse = uint.MaxValue,
        Vector3 cameraPos = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var instBuf = prepassInstanceBuffers[frameSlotIndex]!;
        var instSrv = prepassInstanceSrvs[frameSlotIndex];

        var instances = new List<PbrInstanceGpu>(drawItems.Count * 4);
        var opaqueCommands = new List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)>(drawItems.Count * 4);
        var opaqueCwCommands = new List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)>(drawItems.Count * 4);
        var maskCommands = new List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)>(drawItems.Count * 2);
        var customDepthGroups = new Dictionary<uint, (ID3D12PipelineState Pso, List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance, BindlessSrv? CustomDataSrv, uint CustomDataIndex, CustomRootConstants64 CustomInline)> Cmds)>();

        foreach (var item in drawItems)
        {
            CustomMaterialSlot? customSlot = null;
            if (item.CustomMaterial != CustomMaterialHandle.Invalid)
            {
                if (!TryGetCustomMaterialSlot(item.CustomMaterial, out customSlot))
                {
                    throw new InvalidOperationException(
                        $"Invalid or stale CustomMaterial handle ({item.CustomMaterial.Slot}, gen {item.CustomMaterial.Generation}) in PbrMeshPass.RecordDepthPrepass.");
                }
            }

            foreach (var sub in item.Mesh.SubMeshes)
            {
                if (sub.AlphaMode == 2u)
                {
                    continue;
                }

                var world = sub.LocalTransform * item.WorldTransform;
                var prevWorld = sub.LocalTransform * item.EffectivePrevWorldTransform;
                var normalMat = Matrix4x4.Invert(world, out var inv)
                    ? Matrix4x4.Transpose(inv)
                    : Matrix4x4.Identity;
                var baseInst = (uint)instances.Count;
                instances.Add(new PbrInstanceGpu
                {
                    World = world,
                    PrevWorld = prevWorld,
                    NormalMatrix = normalMat,
                    MaterialIndex = sub.MaterialIndex,
                    VerseMask = item.VerseMask,
                });

                var isNegativeScale = world.GetDeterminant() < 0f;
                if (customSlot is not null)
                {
                    switch (customSlot.DepthMode)
                    {
                        case CustomShaderDepthMode.StandardOpaque:
                            // Keep custom shaders on depthPrepassOpaquePso even when det < 0: the main pass
                            // renders custom materials with the caller's single MainPso/PrepassShadedPso (no CW
                            // variant), so depth prepass winding must match the custom PSO.
                            opaqueCommands.Add((item.Mesh, sub, baseInst));
                            break;
                        case CustomShaderDepthMode.StandardMask:
                            maskCommands.Add((item.Mesh, sub, baseInst));
                            break;
                        case CustomShaderDepthMode.Custom:
                            if (customSlot.DepthPrepassPso is null)
                            {
                                throw new InvalidOperationException(
                                    $"CustomMaterial handle ({item.CustomMaterial.Slot}, gen {item.CustomMaterial.Generation}) has DepthMode.Custom but no DepthPrepassPso.");
                            }
                            if (!customDepthGroups.TryGetValue(item.CustomMaterial.Slot, out var group))
                            {
                                group = (customSlot.DepthPrepassPso, []);
                                customDepthGroups.Add(item.CustomMaterial.Slot, group);
                            }
                            group.Cmds.Add((item.Mesh, sub, baseInst, item.CustomDataSrv, item.CustomDataIndex, item.CustomInline));
                            break;
                    }
                }
                else if (sub.DoubleSided || sub.AlphaMode == 1u)
                {
                    maskCommands.Add((item.Mesh, sub, baseInst));
                }
                else
                {
                    (isNegativeScale ? opaqueCwCommands : opaqueCommands).Add((item.Mesh, sub, baseInst));
                }
            }
        }

        if (instances.Count > instanceCapacity)
        {
            throw new InvalidOperationException(
                $"PbrMeshPass depth prepass instance count {instances.Count} exceeds capacity {instanceCapacity}.");
        }

        if (instances.Count > 0)
        {
            var mapped = (byte*)instBuf.Map<byte>(0);
            try
            {
                var span = CollectionsMarshal.AsSpan(instances);
                MemoryMarshal.AsBytes(span).CopyTo(new Span<byte>(mapped, span.Length * Unsafe.SizeOf<PbrInstanceGpu>()));
            }
            finally
            {
                instBuf.Unmap(0, null);
            }
        }

        depthTarget!.Transition(commandList, ResourceStates.DepthWrite);

        var dsv = dsvHeap!.GetCPUDescriptorHandleForHeapStart();
        commandList.OMSetRenderTargets([], dsv);
        // Reverse-Z clear depth = 0.0f (far plane).
        commandList.ClearDepthStencilView(dsv, ClearFlags.Depth, 0.0f, 0);
        commandList.RSSetViewport(new Viewport(0, 0, Width, Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)Width, (int)Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);

        RecordDepthPrepassBatch(commandList, depthPrepassOpaquePso!, opaqueCommands, viewProj, instSrv.Index, activeVerse);
        RecordDepthPrepassBatch(commandList, depthPrepassOpaqueCwPso!, opaqueCwCommands, viewProj, instSrv.Index, activeVerse);
        RecordDepthPrepassBatch(commandList, depthPrepassMaskPso!, maskCommands, viewProj, instSrv.Index, activeVerse);

        if (customDepthGroups.Count > 0)
        {
            // Reserve slice PrepassCameraSlice (slot 31) so custom depth prepass VS works even when
            // RecordDepthPrepass runs before UpdateFrameCamera.
            var prepassCamSrv = UpdateFrameCameraSlice(
                frameSlotIndex,
                PrepassCameraSlice,
                viewProj,
                viewProj,
                viewProj,
                cameraPos,
                Vector2.Zero,
                Vector2.Zero);

            foreach (var (_, (customDepthPso, cmds)) in customDepthGroups)
            {
                commandList.SetPipelineState(customDepthPso);
                foreach (var (mesh, sub, baseInst, customDataSrv, customDataIndex, customInline) in cmds)
                {
                    var rc32 = new PbrCustomRootConstants32
                    {
                        Base = new PbrRootConstants
                        {
                            FrameCameraSrv = prepassCamSrv.Index,
                            FrameLightingSrv = uint.MaxValue,
                            VertexSrv = mesh.VertexSrv.Index,
                            IndexSrv = mesh.IndexSrv.Index,
                            MaterialSrv = mesh.MaterialSrv.Index,
                            InstanceSrv = instSrv.Index,
                            SamplerIdx = anisoWrapSampler.Index,
                            ClampSamplerIdx = linearClampSampler.Index,
                            FirstIndex = sub.FirstIndex,
                            BaseInstance = baseInst,
                            IndirectMode = 0u,
                            ActiveVerse = activeVerse,
                            VerseIdSrv = uint.MaxValue,
                            PortalBufferSrv = uint.MaxValue,
                            CustomDataSrv = customDataSrv is { IsValid: true } cs ? cs.Index : uint.MaxValue,
                            CustomDataIndex = customDataIndex,
                        },
                        Inline = customInline,
                    };
                    commandList.SetGraphicsRoot32BitConstants(0, 32, &rc32, 0);
                    commandList.DrawInstanced(sub.IndexCount, 1, 0, 0);
                }
            }
        }

        if (transitionForComputeRead)
        {
            depthTarget.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
    }

    /// <summary>
    /// Executes GPU-culled indirect draws into the Reverse-Z depth prepass.
    /// </summary>
    public void RecordIndirectDepthPrepass(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        IndirectDrawPass indirectPass,
        uint maxCommandCount,
        bool clearDepth = true,
        bool transitionForComputeRead = true,
        BindlessSrv? frameCameraSrv = null,
        int passSlice = 0,
        uint activeVerse = uint.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(indirectPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        ArgumentOutOfRangeException.ThrowIfNegative(passSlice);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(passSlice, MaxPassSlicesPerFrame);
        depthTarget!.Transition(commandList, ResourceStates.DepthWrite);

        var dsv = dsvHeap!.GetCPUDescriptorHandleForHeapStart();
        commandList.OMSetRenderTargets([], dsv);
        if (clearDepth)
        {
            commandList.ClearDepthStencilView(dsv, ClearFlags.Depth, 0.0f, 0);
        }
        commandList.RSSetViewport(new Viewport(0, 0, Width, Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)Width, (int)Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(indirectDepthPrepassOpaquePso!);

        var resolvedCamSrv = frameCameraSrv is { IsValid: true } fcs
            ? fcs
            : frameCameraSrvs[frameSlotIndex * MaxPassSlicesPerFrame + passSlice];

        var rc = new PbrRootConstants
        {
            FrameCameraSrv = resolvedCamSrv.Index,
            FrameLightingSrv = frameLightingSrvs[frameSlotIndex * MaxPassSlicesPerFrame + passSlice].Index,
            VertexSrv = indirectPass.GetTemplateSrv(frameSlotIndex).Index,
            IndexSrv = 0u,
            MaterialSrv = 0u,
            InstanceSrv = indirectPass.GetInstanceSrv(frameSlotIndex).Index,
            SamplerIdx = anisoWrapSampler.Index,
            ClampSamplerIdx = linearClampSampler.Index,
            FirstIndex = 0u,
            BaseInstance = 0u,
            IndirectMode = 1u,
            ActiveVerse = activeVerse,
            VerseIdSrv = uint.MaxValue,
            PortalBufferSrv = uint.MaxValue,
            CustomDataSrv = uint.MaxValue,
            CustomDataIndex = 0u,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 16, &rc, 0);
        commandList.ExecuteIndirect(
            indirectPass.CommandSignature,
            maxCommandCount,
            indirectPass.ArgBuffer.Resource,
            0,
            indirectPass.CountBuffer.Resource,
            0);

        if (transitionForComputeRead)
        {
            depthTarget.Transition(commandList, ResourceStates.NonPixelShaderResource);
        }
    }

    public void Record(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        Matrix4x4 viewProj,
        Vector3 cameraPos,
        IReadOnlyList<DrawItem> drawItems,
        Color4 clearColor,
        IblResources? ibl = null,
        BindlessSrv? shadowDataSrv = null,
        bool usedDepthPrepass = false,
        BindlessSrv? aoSrv = null,
        BindlessSrv? contactShadowSrv = null,
        BindlessSrv? lightBufferSrv = null,
        BindlessSrv? tileLightHeaderSrv = null,
        BindlessSrv? tileLightIndicesSrv = null,
        uint tileCountX = 0u,
        uint lightCount = 0u,
        Matrix4x4? prevViewProj = null,
        Matrix4x4? viewProjJittered = null,
        Vector2? jitterNdc = null,
        Vector2? prevJitterNdc = null,
        BindlessSrv? skyVisSrv = null,
        BindlessSrv? heightOccSrv = null,
        Vector2 skyVisWorldMinXZ = default,
        Vector2 skyVisWorldSizeXZ = default,
        Vector3? iblTint = null,
        uint activeVerse = uint.MaxValue,
        BindlessSrv? verseIdSrv = null,
        BindlessSrv? portalBufferSrv = null,
        bool clearTargets = true,
        ZoneLightmapParams? zoneLightmap = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        var instBuf = instanceBuffers[frameSlotIndex]!;
        var instSrv = instanceSrvs[frameSlotIndex];

        if (clearTargets)
        {
            instanceWriteOffsets[frameSlotIndex] = 0;
            passWriteSlices[frameSlotIndex] = 0;
        }

        var passSlice = passWriteSlices[frameSlotIndex];
        if (passSlice >= PrepassCameraSlice)
        {
            throw new InvalidOperationException(
                $"PbrMeshPass per-frame pass count exceeds usable slices ({PrepassCameraSlice}; slice {PrepassCameraSlice} reserved for depth prepass).");
        }
        passWriteSlices[frameSlotIndex] = passSlice + 1;

        var camSrv = UpdateFrameCameraSlice(
            frameSlotIndex,
            passSlice,
            viewProj,
            prevViewProj ?? viewProj,
            viewProjJittered ?? viewProj,
            cameraPos,
            jitterNdc ?? Vector2.Zero,
            prevJitterNdc ?? Vector2.Zero);

        var flSrv = UploadFrameLighting(
            frameSlotIndex,
            passSlice,
            ibl,
            shadowDataSrv,
            aoSrv,
            contactShadowSrv,
            lightBufferSrv,
            tileLightHeaderSrv,
            tileLightIndicesSrv,
            tileCountX,
            lightCount,
            skyVisSrv,
            heightOccSrv,
            skyVisWorldMinXZ,
            skyVisWorldSizeXZ,
            iblTint,
            zoneLightmap);

        var baseInstanceOffset = instanceWriteOffsets[frameSlotIndex];
        var instances = new List<PbrInstanceGpu>(drawItems.Count * 4);
        var opaqueCommands = new List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)>(drawItems.Count * 4);
        var opaqueCwCommands = new List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)>(drawItems.Count * 4);
        var doubleSidedCommands = new List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)>(drawItems.Count * 2);
        var doubleSidedCwCommands = new List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)>(drawItems.Count * 2);
        var customGroups = new Dictionary<uint, (CustomMaterialSlot Slot, List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance, BindlessSrv? CustomDataSrv, uint CustomDataIndex, CustomRootConstants64 CustomInline)> Cmds)>();

        foreach (var item in drawItems)
        {
            CustomMaterialSlot? customSlot = null;
            if (item.CustomMaterial != CustomMaterialHandle.Invalid)
            {
                if (!TryGetCustomMaterialSlot(item.CustomMaterial, out customSlot))
                {
                    throw new InvalidOperationException(
                        $"Invalid or stale CustomMaterial handle ({item.CustomMaterial.Slot}, gen {item.CustomMaterial.Generation}) in PbrMeshPass.Record.");
                }
            }

            foreach (var sub in item.Mesh.SubMeshes)
            {
                var world = sub.LocalTransform * item.WorldTransform;
                var prevWorld = sub.LocalTransform * item.EffectivePrevWorldTransform;
                var normalMat = Matrix4x4.Invert(world, out var inv)
                    ? Matrix4x4.Transpose(inv)
                    : Matrix4x4.Identity;

                var baseInst = (uint)(baseInstanceOffset + instances.Count);
                instances.Add(new PbrInstanceGpu
                {
                    World = world,
                    PrevWorld = prevWorld,
                    NormalMatrix = normalMat,
                    MaterialIndex = sub.MaterialIndex,
                    VerseMask = item.VerseMask,
                });

                if (customSlot is not null)
                {
                    if (!customGroups.TryGetValue(item.CustomMaterial.Slot, out var group))
                    {
                        group = (customSlot, []);
                        customGroups.Add(item.CustomMaterial.Slot, group);
                    }
                    group.Cmds.Add((item.Mesh, sub, baseInst, item.CustomDataSrv, item.CustomDataIndex, item.CustomInline));
                }
                else if (sub.DoubleSided || sub.AlphaMode == 1u)
                {
                    (world.GetDeterminant() < 0f ? doubleSidedCwCommands : doubleSidedCommands).Add((item.Mesh, sub, baseInst));
                }
                else
                {
                    (world.GetDeterminant() < 0f ? opaqueCwCommands : opaqueCommands).Add((item.Mesh, sub, baseInst));
                }
            }
        }

        if (baseInstanceOffset + instances.Count > instanceCapacity)
        {
            throw new InvalidOperationException(
                $"PbrMeshPass instance count {baseInstanceOffset + instances.Count} exceeds capacity {instanceCapacity}.");
        }

        if (instances.Count > 0)
        {
            var mapped = (byte*)instBuf.Map<byte>(0);
            try
            {
                var span = CollectionsMarshal.AsSpan(instances);
                var stride = Unsafe.SizeOf<PbrInstanceGpu>();
                MemoryMarshal.AsBytes(span).CopyTo(new Span<byte>(mapped + baseInstanceOffset * stride, span.Length * stride));
            }
            finally
            {
                instBuf.Unmap(0, null);
            }
            instanceWriteOffsets[frameSlotIndex] = baseInstanceOffset + instances.Count;
        }

        hdrColor!.Transition(commandList, ResourceStates.RenderTarget);
        velocityTarget!.Transition(commandList, ResourceStates.RenderTarget);
        normalRoughnessTarget!.Transition(commandList, ResourceStates.RenderTarget);
        albedoMetallicTarget!.Transition(commandList, ResourceStates.RenderTarget);
        var hdrRtv = HdrRtv;
        var velRtv = VelocityRtv;
        var normRtv = NormalRoughnessRtv;
        var albRtv = AlbedoMetallicRtv;
        var dsv = DepthDsv;

        if (usedDepthPrepass)
        {
            depthTarget!.Transition(commandList, ResourceStates.DepthRead);
            commandList.OMSetRenderTargets([hdrRtv, velRtv, normRtv, albRtv], DepthReadOnlyDsv);
        }
        else
        {
            depthTarget!.Transition(commandList, ResourceStates.DepthWrite);
            commandList.OMSetRenderTargets([hdrRtv, velRtv, normRtv, albRtv], dsv);
            if (clearTargets)
            {
                // Reverse-Z clear depth = 0.0f (far plane).
                commandList.ClearDepthStencilView(dsv, ClearFlags.Depth, 0.0f, 0);
            }
        }

        if (clearTargets)
        {
            commandList.ClearRenderTargetView(hdrRtv, clearColor);
            commandList.ClearRenderTargetView(velRtv, new Color4(0f, 0f, 0f, 0f));
            commandList.ClearRenderTargetView(normRtv, new Color4(0f, 0f, 0f, 0f));
            commandList.ClearRenderTargetView(albRtv, new Color4(0f, 0f, 0f, 0f));
        }

        commandList.RSSetViewport(new Viewport(0, 0, Width, Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)Width, (int)Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);

        var activeOpaquePso = usedDepthPrepass ? opaquePrepassShadedPso! : opaquePso!;
        var activeOpaqueCwPso = usedDepthPrepass ? opaquePrepassShadedCwPso! : opaqueCwPso!;
        var activeDoubleSidedPso = usedDepthPrepass ? doubleSidedPrepassShadedPso! : doubleSidedPso!;
        var activeDoubleSidedCwPso = usedDepthPrepass ? doubleSidedPrepassShadedCwPso! : doubleSidedCwPso!;
        var resolvedVerseIdSrv = verseIdSrv is { IsValid: true } vs ? vs.Index : uint.MaxValue;
        var resolvedPortalSrv = portalBufferSrv is { IsValid: true } ps ? ps.Index : uint.MaxValue;

        RecordStandardDrawBatch(commandList, activeOpaquePso, opaqueCommands, camSrv.Index, flSrv.Index, instSrv.Index, activeVerse, resolvedVerseIdSrv, resolvedPortalSrv);
        RecordStandardDrawBatch(commandList, activeOpaqueCwPso, opaqueCwCommands, camSrv.Index, flSrv.Index, instSrv.Index, activeVerse, resolvedVerseIdSrv, resolvedPortalSrv);
        RecordStandardDrawBatch(commandList, activeDoubleSidedPso, doubleSidedCommands, camSrv.Index, flSrv.Index, instSrv.Index, activeVerse, resolvedVerseIdSrv, resolvedPortalSrv);
        RecordStandardDrawBatch(commandList, activeDoubleSidedCwPso, doubleSidedCwCommands, camSrv.Index, flSrv.Index, instSrv.Index, activeVerse, resolvedVerseIdSrv, resolvedPortalSrv);

        foreach (var (_, (slot, cmds)) in customGroups)
        {
            var pso = usedDepthPrepass ? slot.PrepassShadedPso! : slot.MainPso!;
            commandList.SetPipelineState(pso);
            foreach (var (mesh, sub, baseInst, customDataSrv, customDataIndex, customInline) in cmds)
            {
                var rc32 = new PbrCustomRootConstants32
                {
                    Base = new PbrRootConstants
                    {
                        FrameCameraSrv = camSrv.Index,
                        FrameLightingSrv = flSrv.Index,
                        VertexSrv = mesh.VertexSrv.Index,
                        IndexSrv = mesh.IndexSrv.Index,
                        MaterialSrv = mesh.MaterialSrv.Index,
                        InstanceSrv = instSrv.Index,
                        SamplerIdx = anisoWrapSampler.Index,
                        ClampSamplerIdx = linearClampSampler.Index,
                        FirstIndex = sub.FirstIndex,
                        BaseInstance = baseInst,
                        IndirectMode = 0u,
                        ActiveVerse = activeVerse,
                        VerseIdSrv = resolvedVerseIdSrv,
                        PortalBufferSrv = resolvedPortalSrv,
                        CustomDataSrv = customDataSrv is { IsValid: true } cs ? cs.Index : uint.MaxValue,
                        CustomDataIndex = customDataIndex,
                    },
                    Inline = customInline,
                };
                commandList.SetGraphicsRoot32BitConstants(0, 32, &rc32, 0);
                commandList.DrawInstanced(sub.IndexCount, 1, 0, 0);
            }
        }
    }

    /// <summary>
    /// Executes GPU-culled indirect draws through the main PBR + Velocity MRT pass.
    /// Assumes <see cref="UpdateFrameCamera"/> has already been called for <paramref name="frameSlotIndex"/>.
    /// </summary>
    public void RecordIndirect(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        IndirectDrawPass indirectPass,
        uint maxCommandCount,
        Color4 clearColor,
        IblResources? ibl = null,
        BindlessSrv? shadowDataSrv = null,
        bool usedDepthPrepass = false,
        BindlessSrv? aoSrv = null,
        BindlessSrv? contactShadowSrv = null,
        BindlessSrv? lightBufferSrv = null,
        BindlessSrv? tileLightHeaderSrv = null,
        BindlessSrv? tileLightIndicesSrv = null,
        uint tileCountX = 0u,
        uint lightCount = 0u,
        bool clearTargets = true,
        ZoneLightmapParams? zoneLightmap = null,
        BindlessSrv? frameCameraSrv = null,
        BindlessSrv? skyVisSrv = null,
        BindlessSrv? heightOccSrv = null,
        Vector2 skyVisWorldMinXZ = default,
        Vector2 skyVisWorldSizeXZ = default,
        Vector3? iblTint = null,
        uint activeVerse = uint.MaxValue,
        BindlessSrv? verseIdSrv = null,
        BindlessSrv? portalBufferSrv = null)
    {
        ArgumentNullException.ThrowIfNull(indirectPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        if (clearTargets)
        {
            passWriteSlices[frameSlotIndex] = 0;
        }
        var passSlice = passWriteSlices[frameSlotIndex];
        if (passSlice >= PrepassCameraSlice)
        {
            throw new InvalidOperationException(
                $"PbrMeshPass per-frame pass count exceeds usable slices ({PrepassCameraSlice}; slice {PrepassCameraSlice} reserved for depth prepass).");
        }
        passWriteSlices[frameSlotIndex] = passSlice + 1;

        var flSrv = UploadFrameLighting(
            frameSlotIndex,
            passSlice,
            ibl,
            shadowDataSrv,
            aoSrv,
            contactShadowSrv,
            lightBufferSrv,
            tileLightHeaderSrv,
            tileLightIndicesSrv,
            tileCountX,
            lightCount,
            skyVisSrv,
            heightOccSrv,
            skyVisWorldMinXZ,
            skyVisWorldSizeXZ,
            iblTint,
            zoneLightmap: zoneLightmap);

        hdrColor!.Transition(commandList, ResourceStates.RenderTarget);
        velocityTarget!.Transition(commandList, ResourceStates.RenderTarget);
        normalRoughnessTarget!.Transition(commandList, ResourceStates.RenderTarget);
        albedoMetallicTarget!.Transition(commandList, ResourceStates.RenderTarget);
        var hdrRtv = HdrRtv;
        var velRtv = VelocityRtv;
        var normRtv = NormalRoughnessRtv;
        var albRtv = AlbedoMetallicRtv;
        var dsv = DepthDsv;

        if (usedDepthPrepass)
        {
            depthTarget!.Transition(commandList, ResourceStates.DepthRead);
            commandList.OMSetRenderTargets([hdrRtv, velRtv, normRtv, albRtv], DepthReadOnlyDsv);
        }
        else
        {
            depthTarget!.Transition(commandList, ResourceStates.DepthWrite);
            commandList.OMSetRenderTargets([hdrRtv, velRtv, normRtv, albRtv], dsv);
            if (clearTargets)
            {
                commandList.ClearDepthStencilView(dsv, ClearFlags.Depth, 0.0f, 0);
            }
        }

        if (clearTargets)
        {
            commandList.ClearRenderTargetView(hdrRtv, clearColor);
            commandList.ClearRenderTargetView(velRtv, new Color4(0f, 0f, 0f, 0f));
            commandList.ClearRenderTargetView(normRtv, new Color4(0f, 0f, 0f, 0f));
            commandList.ClearRenderTargetView(albRtv, new Color4(0f, 0f, 0f, 0f));
        }

        commandList.RSSetViewport(new Viewport(0, 0, Width, Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)Width, (int)Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(usedDepthPrepass ? opaquePrepassShadedPso! : opaquePso!);

        var resolvedCamSrv = frameCameraSrv is { IsValid: true } fcs
            ? fcs
            : frameCameraSrvs[frameSlotIndex * MaxPassSlicesPerFrame + passSlice];

        var resolvedVerseIdSrv = verseIdSrv is { IsValid: true } vs ? vs.Index : uint.MaxValue;
        var resolvedPortalSrv = portalBufferSrv is { IsValid: true } ps ? ps.Index : uint.MaxValue;

        var rc = new PbrRootConstants
        {
            FrameCameraSrv = resolvedCamSrv.Index,
            FrameLightingSrv = flSrv.Index,
            VertexSrv = indirectPass.GetTemplateSrv(frameSlotIndex).Index,
            IndexSrv = 0u,
            MaterialSrv = 0u,
            InstanceSrv = indirectPass.GetInstanceSrv(frameSlotIndex).Index,
            SamplerIdx = anisoWrapSampler.Index,
            ClampSamplerIdx = linearClampSampler.Index,
            FirstIndex = 0u,
            BaseInstance = 0u,
            IndirectMode = 1u,
            ActiveVerse = activeVerse,
            VerseIdSrv = resolvedVerseIdSrv,
            PortalBufferSrv = resolvedPortalSrv,
            CustomDataSrv = uint.MaxValue,
            CustomDataIndex = 0u,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 16, &rc, 0);
        commandList.ExecuteIndirect(
            indirectPass.CommandSignature,
            maxCommandCount,
            indirectPass.ArgBuffer.Resource,
            0,
            indirectPass.CountBuffer.Resource,
            0);
    }

    private (
        D3D12TrackedResource Color,
        BindlessSrv ColorSrv,
        BindlessUav ColorUav,
        D3D12TrackedResource Velocity,
        BindlessSrv VelocitySrv,
        D3D12TrackedResource NormalRoughness,
        BindlessSrv NormalRoughnessSrv,
        D3D12TrackedResource AlbedoMetallic,
        BindlessSrv AlbedoMetallicSrv,
        D3D12TrackedResource Depth,
        BindlessSrv DepthSrv) CreateTargets(
        ID3D12Device device,
        uint width,
        uint height)
    {
        var colorDesc = ResourceDescription.Texture2D(
            HdrFormat,
            width,
            height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.AllowRenderTarget | ResourceFlags.AllowUnorderedAccess);
        var colorRes = device.CreateCommittedResource(
            HeapType.Default,
            colorDesc,
            ResourceStates.RenderTarget,
            new ClearValue(HdrFormat, new Color4(0.01f, 0.015f, 0.028f, 1f)));
        var colorTracked = new D3D12TrackedResource(colorRes, ResourceStates.RenderTarget, "Fensalir.PbrHdrColor");
        device.CreateRenderTargetView(colorRes, null, rtvHeap!.GetCPUDescriptorHandleForHeapStart());
        var srv = bindless.AllocateSrv(colorRes, new ShaderResourceViewDescription
        {
            Format = HdrFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
        var colorUav = bindless.AllocateUav(colorRes, null, new UnorderedAccessViewDescription
        {
            Format = HdrFormat,
            ViewDimension = UnorderedAccessViewDimension.Texture2D,
            Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
        });

        var velDesc = ResourceDescription.Texture2D(
            VelocityFormat,
            width,
            height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.AllowRenderTarget);
        var velRes = device.CreateCommittedResource(
            HeapType.Default,
            velDesc,
            ResourceStates.RenderTarget,
            new ClearValue(VelocityFormat, new Color4(0f, 0f, 0f, 0f)));
        var velTracked = new D3D12TrackedResource(velRes, ResourceStates.RenderTarget, "Fensalir.PbrVelocity");
        device.CreateRenderTargetView(velRes, null, rtvHeap.GetCPUDescriptorHandleForHeapStart() + (int)rtvIncrementSize);
        var vSrv = bindless.AllocateSrv(velRes, new ShaderResourceViewDescription
        {
            Format = VelocityFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });

        var normDesc = ResourceDescription.Texture2D(
            NormalRoughnessFormat,
            width,
            height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.AllowRenderTarget);
        var normRes = device.CreateCommittedResource(
            HeapType.Default,
            normDesc,
            ResourceStates.RenderTarget,
            new ClearValue(NormalRoughnessFormat, new Color4(0f, 0f, 0f, 0f)));
        var normTracked = new D3D12TrackedResource(normRes, ResourceStates.RenderTarget, "Fensalir.PbrNormalRoughness");
        device.CreateRenderTargetView(normRes, null, rtvHeap.GetCPUDescriptorHandleForHeapStart() + (int)(rtvIncrementSize * 2u));
        var nSrv = bindless.AllocateSrv(normRes, new ShaderResourceViewDescription
        {
            Format = NormalRoughnessFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });

        var albDesc = ResourceDescription.Texture2D(
            AlbedoMetallicFormat,
            width,
            height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.AllowRenderTarget);
        var albRes = device.CreateCommittedResource(
            HeapType.Default,
            albDesc,
            ResourceStates.RenderTarget,
            new ClearValue(AlbedoMetallicFormat, new Color4(0f, 0f, 0f, 0f)));
        var albTracked = new D3D12TrackedResource(albRes, ResourceStates.RenderTarget, "Fensalir.PbrAlbedoMetallic");
        device.CreateRenderTargetView(albRes, null, rtvHeap.GetCPUDescriptorHandleForHeapStart() + (int)(rtvIncrementSize * 3u));
        var aSrv = bindless.AllocateSrv(albRes, new ShaderResourceViewDescription
        {
            Format = AlbedoMetallicFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });

        var depthDesc = ResourceDescription.Texture2D(
            DepthTypelessFormat,
            width,
            height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.AllowDepthStencil);
        var depthRes = device.CreateCommittedResource(
            HeapType.Default,
            depthDesc,
            ResourceStates.DepthWrite,
            new ClearValue(DepthFormat, 0.0f, 0));
        var depthTracked = new D3D12TrackedResource(depthRes, ResourceStates.DepthWrite, "Fensalir.PbrDepth");

        device.CreateDepthStencilView(
            depthRes,
            new DepthStencilViewDescription
            {
                Format = DepthFormat,
                ViewDimension = DepthStencilViewDimension.Texture2D,
                Flags = DepthStencilViewFlags.None,
                Texture2D = new Texture2DDepthStencilView { MipSlice = 0 },
            },
            dsvHeap!.GetCPUDescriptorHandleForHeapStart());

        device.CreateDepthStencilView(
            depthRes,
            new DepthStencilViewDescription
            {
                Format = DepthFormat,
                ViewDimension = DepthStencilViewDimension.Texture2D,
                Flags = DepthStencilViewFlags.ReadOnlyDepth,
                Texture2D = new Texture2DDepthStencilView { MipSlice = 0 },
            },
            dsvHeap.GetCPUDescriptorHandleForHeapStart() + (int)dsvIncrementSize);

        var dSrv = bindless.AllocateSrv(depthRes, new ShaderResourceViewDescription
        {
            Format = DepthSrvFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        });

        return (colorTracked, srv, colorUav, velTracked, vSrv, normTracked, nSrv, albTracked, aSrv, depthTracked, dSrv);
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
            for (var s = 0; s < MaxPassSlicesPerFrame; s++)
            {
                var idx = i * MaxPassSlicesPerFrame + s;
                if (frameLightingSrvs[idx].IsValid)
                {
                    bindless.Retire(frameLightingSrvs[idx]);
                    frameLightingSrvs[idx] = BindlessSrv.Invalid;
                }
                if (frameCameraSrvs[idx].IsValid)
                {
                    bindless.Retire(frameCameraSrvs[idx]);
                    frameCameraSrvs[idx] = BindlessSrv.Invalid;
                }
            }
            bindless.RetireResource(frameLightingBuffers[i]);
            frameLightingBuffers[i] = null;
            bindless.RetireResource(frameCameraBuffers[i]);
            frameCameraBuffers[i] = null;

            if (prepassInstanceSrvs[i].IsValid)
            {
                bindless.Retire(prepassInstanceSrvs[i]);
                prepassInstanceSrvs[i] = BindlessSrv.Invalid;
            }
            bindless.RetireResource(prepassInstanceBuffers[i]);
            prepassInstanceBuffers[i] = null;

            if (instanceSrvs[i].IsValid)
            {
                bindless.Retire(instanceSrvs[i]);
                instanceSrvs[i] = BindlessSrv.Invalid;
            }
            bindless.RetireResource(instanceBuffers[i]);
            instanceBuffers[i] = null;
        }

        if (depthSrv.IsValid)
        {
            bindless.Retire(depthSrv);
            depthSrv = BindlessSrv.Invalid;
        }
        if (albedoMetallicSrv.IsValid)
        {
            bindless.Retire(albedoMetallicSrv);
            albedoMetallicSrv = BindlessSrv.Invalid;
        }
        if (normalRoughnessSrv.IsValid)
        {
            bindless.Retire(normalRoughnessSrv);
            normalRoughnessSrv = BindlessSrv.Invalid;
        }
        if (velocitySrv.IsValid)
        {
            bindless.Retire(velocitySrv);
            velocitySrv = BindlessSrv.Invalid;
        }
        if (hdrColorUav.IsValid)
        {
            bindless.Retire(hdrColorUav);
            hdrColorUav = BindlessUav.Invalid;
        }
        if (hdrColorSrv.IsValid)
        {
            bindless.Retire(hdrColorSrv);
            hdrColorSrv = BindlessSrv.Invalid;
        }
        bindless.RetireResource(hdrColor);
        bindless.RetireResource(velocityTarget);
        bindless.RetireResource(normalRoughnessTarget);
        bindless.RetireResource(albedoMetallicTarget);
        bindless.RetireResource(depthTarget);
        if (linearClampSampler.IsValid)
        {
            bindless.Retire(linearClampSampler);
            linearClampSampler = BindlessSampler.Invalid;
        }
        if (anisoWrapSampler.IsValid)
        {
            bindless.Retire(anisoWrapSampler);
            anisoWrapSampler = BindlessSampler.Invalid;
        }
        bindless.RetireResource(dsvHeap);
        bindless.RetireResource(rtvHeap);
        bindless.RetireResource(indirectDepthPrepassOpaquePso);
        bindless.RetireResource(depthPrepassMaskPso);
        bindless.RetireResource(depthPrepassOpaqueCwPso);
        bindless.RetireResource(depthPrepassOpaquePso);
        bindless.RetireResource(doubleSidedPrepassShadedCwPso);
        bindless.RetireResource(doubleSidedPrepassShadedPso);
        bindless.RetireResource(opaquePrepassShadedCwPso);
        bindless.RetireResource(opaquePrepassShadedPso);
        bindless.RetireResource(doubleSidedCwPso);
        bindless.RetireResource(doubleSidedPso);
        bindless.RetireResource(opaqueCwPso);
        bindless.RetireResource(opaquePso);

        lock (customMaterialSync)
        {
            foreach (var slot in customMaterialSlots)
            {
                bindless.RetireResource(slot.ShadowPso);
                bindless.RetireResource(slot.DepthPrepassPso);
                bindless.RetireResource(slot.PrepassShadedPso);
                bindless.RetireResource(slot.MainPso);
                slot.ShadowPso = null;
                slot.DepthPrepassPso = null;
                slot.PrepassShadedPso = null;
                slot.MainPso = null;
                slot.Occupied = false;
            }
            customMaterialSlots.Clear();
            freeCustomMaterialSlots.Clear();
        }
    }

    private void RecordDepthPrepassBatch(
        ID3D12GraphicsCommandList commandList,
        ID3D12PipelineState pso,
        List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)> commands,
        Matrix4x4 viewProj,
        uint instanceSrvIdx,
        uint activeVerse)
    {
        if (commands.Count == 0)
        {
            return;
        }
        commandList.SetPipelineState(pso);
        foreach (var (mesh, sub, baseInst) in commands)
        {
            var rc = new DepthPrepassRootConstants
            {
                ViewProj = viewProj,
                VertexSrv = mesh.VertexSrv.Index,
                IndexSrv = mesh.IndexSrv.Index,
                MaterialSrv = mesh.MaterialSrv.Index,
                InstanceSrv = instanceSrvIdx,
                SamplerIdx = anisoWrapSampler.Index,
                FirstIndex = sub.FirstIndex,
                BaseInstance = baseInst,
                ActiveVerse = activeVerse,
                CustomDataSrv = uint.MaxValue,
                CustomDataIndex = 0u,
            };
            commandList.SetGraphicsRoot32BitConstants(0, 26, &rc, 0);
            commandList.DrawInstanced(sub.IndexCount, 1, 0, 0);
        }
    }

    private void RecordStandardDrawBatch(
        ID3D12GraphicsCommandList commandList,
        ID3D12PipelineState pso,
        List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)> commands,
        uint camSrvIdx,
        uint flSrvIdx,
        uint instanceSrvIdx,
        uint activeVerse,
        uint resolvedVerseIdSrv,
        uint resolvedPortalSrv)
    {
        if (commands.Count == 0)
        {
            return;
        }
        commandList.SetPipelineState(pso);
        foreach (var (mesh, sub, baseInst) in commands)
        {
            var rc = new PbrRootConstants
            {
                FrameCameraSrv = camSrvIdx,
                FrameLightingSrv = flSrvIdx,
                VertexSrv = mesh.VertexSrv.Index,
                IndexSrv = mesh.IndexSrv.Index,
                MaterialSrv = mesh.MaterialSrv.Index,
                InstanceSrv = instanceSrvIdx,
                SamplerIdx = anisoWrapSampler.Index,
                ClampSamplerIdx = linearClampSampler.Index,
                FirstIndex = sub.FirstIndex,
                BaseInstance = baseInst,
                IndirectMode = 0u,
                ActiveVerse = activeVerse,
                VerseIdSrv = resolvedVerseIdSrv,
                PortalBufferSrv = resolvedPortalSrv,
                CustomDataSrv = uint.MaxValue,
                CustomDataIndex = 0u,
            };
            commandList.SetGraphicsRoot32BitConstants(0, 16, &rc, 0);
            commandList.DrawInstanced(sub.IndexCount, 1, 0, 0);
        }
    }

    private sealed class CustomMaterialSlot
    {
        public uint Generation = 1u;
        public bool Occupied;
        public string Name = string.Empty;
        public CustomShaderDepthMode DepthMode;
        public CustomShaderShadowMode ShadowMode;
        public ID3D12PipelineState? MainPso;
        public ID3D12PipelineState? PrepassShadedPso;
        public ID3D12PipelineState? DepthPrepassPso;
        public ID3D12PipelineState? ShadowPso;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PbrRootConstants
    {
        public uint FrameCameraSrv;
        public uint FrameLightingSrv;
        public uint VertexSrv;
        public uint IndexSrv;
        public uint MaterialSrv;
        public uint InstanceSrv;
        public uint SamplerIdx;
        public uint ClampSamplerIdx;
        public uint FirstIndex;
        public uint BaseInstance;
        public uint IndirectMode;
        public uint ActiveVerse;
        public uint VerseIdSrv;
        public uint PortalBufferSrv;
        public uint CustomDataSrv;
        public uint CustomDataIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PbrCustomRootConstants32
    {
        public PbrRootConstants Base;
        public CustomRootConstants64 Inline;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DepthPrepassRootConstants
    {
        public Matrix4x4 ViewProj;
        public uint VertexSrv;
        public uint IndexSrv;
        public uint MaterialSrv;
        public uint InstanceSrv;
        public uint SamplerIdx;
        public uint FirstIndex;
        public uint BaseInstance;
        public uint ActiveVerse;
        public uint CustomDataSrv;
        public uint CustomDataIndex;
    }
}
