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
}

/// <summary>
/// Renders instanced glTF 2.0 PBR meshes into an HDR <see cref="Format.R16G16B16A16_Float"/> target
/// with readable Reverse-Z <see cref="Format.R32_Typeless"/> depth (<see cref="Format.D32_Float"/> DSV +
/// <see cref="Format.R32_Float"/> SRV) using SM 6.6 bindless root constants ONLY.
/// </summary>
public sealed unsafe class PbrMeshPass : IDisposable
{
    public const Format HdrFormat = Format.R16G16B16A16_Float;
    public const Format DepthFormat = Format.D32_Float;
    public const Format DepthTypelessFormat = Format.R32_Typeless;
    public const Format DepthSrvFormat = Format.R32_Float;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? opaquePso;
    private readonly ID3D12PipelineState? doubleSidedPso;
    private readonly ID3D12PipelineState? opaquePrepassShadedPso;
    private readonly ID3D12PipelineState? doubleSidedPrepassShadedPso;
    private readonly ID3D12PipelineState? depthPrepassOpaquePso;
    private readonly ID3D12PipelineState? depthPrepassMaskPso;
    private BindlessSampler anisoWrapSampler = BindlessSampler.Invalid;
    private BindlessSampler linearClampSampler = BindlessSampler.Invalid;
    private readonly ID3D12DescriptorHeap? rtvHeap;
    private readonly ID3D12DescriptorHeap? dsvHeap;
    private uint dsvIncrementSize;

    private D3D12TrackedResource? hdrColor;
    private D3D12TrackedResource? depthTarget;
    private BindlessSrv hdrColorSrv = BindlessSrv.Invalid;
    private BindlessSrv depthSrv = BindlessSrv.Invalid;

    private readonly ID3D12Resource?[] instanceBuffers;
    private readonly BindlessSrv[] instanceSrvs;
    private readonly ID3D12Resource?[] prepassInstanceBuffers;
    private readonly BindlessSrv[] prepassInstanceSrvs;
    private readonly ID3D12Resource?[] frameLightingBuffers;
    private readonly BindlessSrv[] frameLightingSrvs;
    private readonly int frameCount;
    private readonly int instanceCapacity = 4096;
    private bool disposed;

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
        frameLightingBuffers = new ID3D12Resource?[frameCount];
        frameLightingSrvs = new BindlessSrv[frameCount];
        Array.Fill(instanceSrvs, BindlessSrv.Invalid);
        Array.Fill(prepassInstanceSrvs, BindlessSrv.Invalid);
        Array.Fill(frameLightingSrvs, BindlessSrv.Invalid);

        Width = Math.Max(1u, width);
        Height = Math.Max(1u, height);

        try
        {
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var vs = compiler.LoadOrCompile(Path.Combine(shaderDir, "PbrMesh.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(Path.Combine(shaderDir, "PbrMesh.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);
            var depthVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ShadowDepth.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var depthPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ShadowDepth.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

            var reverseZDepthWrite = DepthStencilDescription.Default;
            reverseZDepthWrite.DepthFunc = ComparisonFunction.GreaterEqual;

            var opaqueDesc = new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = vs.ToArray(),
                PixelShader = ps.ToArray(),
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = new RasterizerDescription
                {
                    FillMode = FillMode.Solid,
                    CullMode = CullMode.Back,
                    FrontCounterClockwise = true,
                    DepthClipEnable = true,
                },
                DepthStencilState = reverseZDepthWrite,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [HdrFormat],
                DepthStencilFormat = DepthFormat,
                SampleDescription = new SampleDescription(1, 0),
            };
            opaquePso = fensalirDevice.Device.CreateGraphicsPipelineState(opaqueDesc);
            opaquePso.Name = "Fensalir.PbrMeshOpaquePso";

            var doubleSidedDesc = opaqueDesc;
            doubleSidedDesc.RasterizerState = new RasterizerDescription
            {
                FillMode = FillMode.Solid,
                CullMode = CullMode.None,
                FrontCounterClockwise = true,
                DepthClipEnable = true,
            };
            doubleSidedPso = fensalirDevice.Device.CreateGraphicsPipelineState(doubleSidedDesc);
            doubleSidedPso.Name = "Fensalir.PbrMeshDoubleSidedPso";

            var reverseZDepthReadOnly = DepthStencilDescription.Default;
            reverseZDepthReadOnly.DepthWriteMask = DepthWriteMask.Zero;
            reverseZDepthReadOnly.DepthFunc = ComparisonFunction.GreaterEqual;

            var opaquePrepassShadedDesc = opaqueDesc;
            opaquePrepassShadedDesc.DepthStencilState = reverseZDepthReadOnly;
            opaquePrepassShadedPso = fensalirDevice.Device.CreateGraphicsPipelineState(opaquePrepassShadedDesc);
            opaquePrepassShadedPso.Name = "Fensalir.PbrMeshOpaquePrepassShadedPso";

            var doubleSidedPrepassShadedDesc = doubleSidedDesc;
            doubleSidedPrepassShadedDesc.DepthStencilState = reverseZDepthReadOnly;
            doubleSidedPrepassShadedPso = fensalirDevice.Device.CreateGraphicsPipelineState(doubleSidedPrepassShadedDesc);
            doubleSidedPrepassShadedPso.Name = "Fensalir.PbrMeshDoubleSidedPrepassShadedPso";

            var depthPrepassOpaqueDesc = new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = depthVs.ToArray(),
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = new RasterizerDescription
                {
                    FillMode = FillMode.Solid,
                    CullMode = CullMode.Back,
                    FrontCounterClockwise = true,
                    DepthClipEnable = true,
                },
                DepthStencilState = reverseZDepthWrite,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [],
                DepthStencilFormat = DepthFormat,
                SampleDescription = new SampleDescription(1, 0),
            };
            depthPrepassOpaquePso = fensalirDevice.Device.CreateGraphicsPipelineState(depthPrepassOpaqueDesc);
            depthPrepassOpaquePso.Name = "Fensalir.DepthPrepassOpaquePso";

            var depthPrepassMaskDesc = depthPrepassOpaqueDesc;
            depthPrepassMaskDesc.PixelShader = depthPs.ToArray();
            depthPrepassMaskDesc.RasterizerState = new RasterizerDescription
            {
                FillMode = FillMode.Solid,
                CullMode = CullMode.None,
                FrontCounterClockwise = true,
                DepthClipEnable = true,
            };
            depthPrepassMaskPso = fensalirDevice.Device.CreateGraphicsPipelineState(depthPrepassMaskDesc);
            depthPrepassMaskPso.Name = "Fensalir.DepthPrepassMaskPso";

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
                DescriptorHeapType.RenderTargetView, 1, DescriptorHeapFlags.None));
            rtvHeap.Name = "Fensalir.PbrHdrRtvHeap";

            dsvHeap = fensalirDevice.Device.CreateDescriptorHeap(new DescriptorHeapDescription(
                DescriptorHeapType.DepthStencilView, 2, DescriptorHeapFlags.None));
            dsvHeap.Name = "Fensalir.PbrDsvHeap";
            dsvIncrementSize = fensalirDevice.Device.GetDescriptorHandleIncrementSize(DescriptorHeapType.DepthStencilView);

            (hdrColor, hdrColorSrv, depthTarget, depthSrv) = CreateTargets(fensalirDevice.Device, Width, Height);

            var instStride = (ulong)Unsafe.SizeOf<PbrInstanceGpu>();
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

                var flBuf = fensalirDevice.Device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(flStride),
                    ResourceStates.GenericRead);
                flBuf.Name = $"Fensalir.FrameLightingData[{i}]";
                frameLightingBuffers[i] = flBuf;
                frameLightingSrvs[i] = bindless.AllocateSrv(flBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = 1,
                        StructureByteStride = (uint)flStride,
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
    public D3D12TrackedResource HdrColor => hdrColor!;
    public BindlessSrv HdrColorSrv => hdrColorSrv;
    public D3D12TrackedResource DepthTarget => depthTarget!;
    public BindlessSrv DepthSrv => depthSrv;
    public CpuDescriptorHandle HdrRtv => rtvHeap!.GetCPUDescriptorHandleForHeapStart();
    public CpuDescriptorHandle DepthDsv => dsvHeap!.GetCPUDescriptorHandleForHeapStart();
    public CpuDescriptorHandle DepthReadOnlyDsv => dsvHeap!.GetCPUDescriptorHandleForHeapStart() + (int)dsvIncrementSize;

    public readonly record struct DrawItem(GltfGpuMesh Mesh, Matrix4x4 WorldTransform);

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
        bool transitionForComputeRead = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var instBuf = prepassInstanceBuffers[frameSlotIndex]!;
        var instSrv = prepassInstanceSrvs[frameSlotIndex];

        var instances = new List<PbrInstanceGpu>(drawItems.Count * 4);
        var opaqueCommands = new List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)>(drawItems.Count * 4);
        var maskCommands = new List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)>(drawItems.Count * 2);

        foreach (var item in drawItems)
        {
            foreach (var sub in item.Mesh.SubMeshes)
            {
                if (sub.AlphaMode == 2u)
                {
                    continue;
                }

                var world = sub.LocalTransform * item.WorldTransform;
                var baseInst = (uint)instances.Count;
                instances.Add(new PbrInstanceGpu
                {
                    World = world,
                    NormalMatrix = Matrix4x4.Identity,
                    MaterialIndex = sub.MaterialIndex,
                });

                if (sub.DoubleSided || sub.AlphaMode == 1u)
                {
                    maskCommands.Add((item.Mesh, sub, baseInst));
                }
                else
                {
                    opaqueCommands.Add((item.Mesh, sub, baseInst));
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

        if (opaqueCommands.Count > 0)
        {
            commandList.SetPipelineState(depthPrepassOpaquePso!);
            foreach (var (mesh, sub, baseInst) in opaqueCommands)
            {
                var rc = new DepthPrepassRootConstants
                {
                    ViewProj = viewProj,
                    VertexSrv = mesh.VertexSrv.Index,
                    IndexSrv = mesh.IndexSrv.Index,
                    MaterialSrv = mesh.MaterialSrv.Index,
                    InstanceSrv = instSrv.Index,
                    SamplerIdx = anisoWrapSampler.Index,
                    FirstIndex = sub.FirstIndex,
                    BaseInstance = baseInst,
                };
                commandList.SetGraphicsRoot32BitConstants(0, 24, &rc, 0);
                commandList.DrawInstanced(sub.IndexCount, 1, 0, 0);
            }
        }

        if (maskCommands.Count > 0)
        {
            commandList.SetPipelineState(depthPrepassMaskPso!);
            foreach (var (mesh, sub, baseInst) in maskCommands)
            {
                var rc = new DepthPrepassRootConstants
                {
                    ViewProj = viewProj,
                    VertexSrv = mesh.VertexSrv.Index,
                    IndexSrv = mesh.IndexSrv.Index,
                    MaterialSrv = mesh.MaterialSrv.Index,
                    InstanceSrv = instSrv.Index,
                    SamplerIdx = anisoWrapSampler.Index,
                    FirstIndex = sub.FirstIndex,
                    BaseInstance = baseInst,
                };
                commandList.SetGraphicsRoot32BitConstants(0, 24, &rc, 0);
                commandList.DrawInstanced(sub.IndexCount, 1, 0, 0);
            }
        }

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
        uint lightCount = 0u)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        var instBuf = instanceBuffers[frameSlotIndex]!;
        var instSrv = instanceSrvs[frameSlotIndex];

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
        };
        var flBuf = frameLightingBuffers[frameSlotIndex]!;
        var flMapped = (byte*)flBuf.Map<byte>(0);
        try
        {
            *(FrameLightingDataGpu*)flMapped = fl;
        }
        finally
        {
            flBuf.Unmap(0, null);
        }
        var flSrv = frameLightingSrvs[frameSlotIndex];

        var instances = new List<PbrInstanceGpu>(drawItems.Count * 4);
        var opaqueCommands = new List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)>(drawItems.Count * 4);
        var doubleSidedCommands = new List<(GltfGpuMesh Mesh, PbrSubMesh SubMesh, uint BaseInstance)>(drawItems.Count * 2);

        foreach (var item in drawItems)
        {
            foreach (var sub in item.Mesh.SubMeshes)
            {
                var world = sub.LocalTransform * item.WorldTransform;
                var normalMat = Matrix4x4.Invert(world, out var inv)
                    ? Matrix4x4.Transpose(inv)
                    : Matrix4x4.Identity;

                var baseInst = (uint)instances.Count;
                instances.Add(new PbrInstanceGpu
                {
                    World = world,
                    NormalMatrix = normalMat,
                    MaterialIndex = sub.MaterialIndex,
                });

                if (sub.DoubleSided || sub.AlphaMode == 1u)
                {
                    doubleSidedCommands.Add((item.Mesh, sub, baseInst));
                }
                else
                {
                    opaqueCommands.Add((item.Mesh, sub, baseInst));
                }
            }
        }

        if (instances.Count > instanceCapacity)
        {
            throw new InvalidOperationException(
                $"PbrMeshPass instance count {instances.Count} exceeds capacity {instanceCapacity}.");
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

        hdrColor!.Transition(commandList, ResourceStates.RenderTarget);
        var rtv = rtvHeap!.GetCPUDescriptorHandleForHeapStart();
        var dsv = dsvHeap!.GetCPUDescriptorHandleForHeapStart();

        if (usedDepthPrepass)
        {
            depthTarget!.Transition(commandList, ResourceStates.DepthRead);
            commandList.OMSetRenderTargets(rtv, DepthReadOnlyDsv);
            commandList.ClearRenderTargetView(rtv, clearColor);
        }
        else
        {
            depthTarget!.Transition(commandList, ResourceStates.DepthWrite);
            commandList.OMSetRenderTargets(rtv, dsv);
            commandList.ClearRenderTargetView(rtv, clearColor);
            // Reverse-Z clear depth = 0.0f (far plane).
            commandList.ClearDepthStencilView(dsv, ClearFlags.Depth, 0.0f, 0);
        }

        commandList.RSSetViewport(new Viewport(0, 0, Width, Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)Width, (int)Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);

        var activeOpaquePso = usedDepthPrepass ? opaquePrepassShadedPso! : opaquePso!;
        var activeDoubleSidedPso = usedDepthPrepass ? doubleSidedPrepassShadedPso! : doubleSidedPso!;

        if (opaqueCommands.Count > 0)
        {
            commandList.SetPipelineState(activeOpaquePso);
            foreach (var (mesh, sub, baseInst) in opaqueCommands)
            {
                var rc = new PbrRootConstants
                {
                    ViewProj = viewProj,
                    CameraPos = cameraPos,
                    VertexSrv = mesh.VertexSrv.Index,
                    IndexSrv = mesh.IndexSrv.Index,
                    MaterialSrv = mesh.MaterialSrv.Index,
                    InstanceSrv = instSrv.Index,
                    SamplerIdx = anisoWrapSampler.Index,
                    ClampSamplerIdx = linearClampSampler.Index,
                    FirstIndex = sub.FirstIndex,
                    BaseInstance = baseInst,
                    FrameLightingSrv = flSrv.Index,
                };
                commandList.SetGraphicsRoot32BitConstants(0, 28, &rc, 0);
                commandList.DrawInstanced(sub.IndexCount, 1, 0, 0);
            }
        }

        if (doubleSidedCommands.Count > 0)
        {
            commandList.SetPipelineState(activeDoubleSidedPso);
            foreach (var (mesh, sub, baseInst) in doubleSidedCommands)
            {
                var rc = new PbrRootConstants
                {
                    ViewProj = viewProj,
                    CameraPos = cameraPos,
                    VertexSrv = mesh.VertexSrv.Index,
                    IndexSrv = mesh.IndexSrv.Index,
                    MaterialSrv = mesh.MaterialSrv.Index,
                    InstanceSrv = instSrv.Index,
                    SamplerIdx = anisoWrapSampler.Index,
                    ClampSamplerIdx = linearClampSampler.Index,
                    FirstIndex = sub.FirstIndex,
                    BaseInstance = baseInst,
                    FrameLightingSrv = flSrv.Index,
                };
                commandList.SetGraphicsRoot32BitConstants(0, 28, &rc, 0);
                commandList.DrawInstanced(sub.IndexCount, 1, 0, 0);
            }
        }
    }

    private (D3D12TrackedResource Color, BindlessSrv ColorSrv, D3D12TrackedResource Depth, BindlessSrv DepthSrv) CreateTargets(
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
            flags: ResourceFlags.AllowRenderTarget);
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

        return (colorTracked, srv, depthTracked, dSrv);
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
            if (frameLightingSrvs[i].IsValid)
            {
                bindless.Free(frameLightingSrvs[i]);
                frameLightingSrvs[i] = BindlessSrv.Invalid;
            }
            frameLightingBuffers[i]?.Dispose();
            frameLightingBuffers[i] = null;

            if (prepassInstanceSrvs[i].IsValid)
            {
                bindless.Free(prepassInstanceSrvs[i]);
                prepassInstanceSrvs[i] = BindlessSrv.Invalid;
            }
            prepassInstanceBuffers[i]?.Dispose();
            prepassInstanceBuffers[i] = null;

            if (instanceSrvs[i].IsValid)
            {
                bindless.Free(instanceSrvs[i]);
                instanceSrvs[i] = BindlessSrv.Invalid;
            }
            instanceBuffers[i]?.Dispose();
            instanceBuffers[i] = null;
        }

        if (depthSrv.IsValid)
        {
            bindless.Free(depthSrv);
            depthSrv = BindlessSrv.Invalid;
        }
        if (hdrColorSrv.IsValid)
        {
            bindless.Free(hdrColorSrv);
            hdrColorSrv = BindlessSrv.Invalid;
        }
        hdrColor?.Dispose();
        depthTarget?.Dispose();
        if (linearClampSampler.IsValid)
        {
            bindless.Free(linearClampSampler);
            linearClampSampler = BindlessSampler.Invalid;
        }
        if (anisoWrapSampler.IsValid)
        {
            bindless.Free(anisoWrapSampler);
            anisoWrapSampler = BindlessSampler.Invalid;
        }
        dsvHeap?.Dispose();
        rtvHeap?.Dispose();
        depthPrepassMaskPso?.Dispose();
        depthPrepassOpaquePso?.Dispose();
        doubleSidedPrepassShadedPso?.Dispose();
        opaquePrepassShadedPso?.Dispose();
        doubleSidedPso?.Dispose();
        opaquePso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PbrRootConstants
    {
        public Matrix4x4 ViewProj;
        public Vector3 CameraPos;
        public uint VertexSrv;
        public uint IndexSrv;
        public uint MaterialSrv;
        public uint InstanceSrv;
        public uint SamplerIdx;
        public uint ClampSamplerIdx;
        public uint FirstIndex;
        public uint BaseInstance;
        public uint FrameLightingSrv;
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
        public uint Pad0;
    }
}
