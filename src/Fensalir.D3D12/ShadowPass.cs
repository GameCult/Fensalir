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
public struct ShadowDataGpu
{
    public Matrix4x4 LightViewProj0;
    public Matrix4x4 LightViewProj1;
    public Matrix4x4 LightViewProj2;
    public Matrix4x4 LightViewProj3;
    public Vector4 SplitDistances;
    public Vector4 LightDirAndNormalOffset;
    public Vector4 LightColorAndIntensity;
    public uint ShadowMapSrv;
    public float ShadowMapSize;
    public float DepthBias;
    public float IblIntensity;
}

/// <summary>
/// 4-split texel-snapped PSSM cascaded directional shadow map pass (2048x2048 x 4 Texture2DArray).
/// Supports opaque back-face culled geometry and double-sided alpha-masked cutouts (banners, foliage).
/// 100% SM 6.6 bindless root constants only.
/// </summary>
public sealed unsafe class ShadowPass : IDisposable
{
    public const int CascadeCount = 4;
    public const uint DefaultShadowMapSize = 2048;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? opaquePso;
    private readonly ID3D12PipelineState? opaqueCwPso;
    private readonly ID3D12PipelineState? doubleSidedMaskPso;
    private readonly ID3D12PipelineState? doubleSidedMaskCwPso;
    private readonly ID3D12DescriptorHeap? dsvHeap;
    private readonly uint dsvIncrementSize;
    private readonly D3D12TrackedResource? shadowArray;
    private readonly BindlessSrv shadowArraySrv = BindlessSrv.Invalid;
    private readonly BindlessSampler anisoWrapSampler = BindlessSampler.Invalid;

    private readonly ID3D12Resource?[] instanceBuffers;
    private readonly BindlessSrv[] instanceSrvs;
    private readonly ID3D12Resource?[] shadowDataBuffers;
    private readonly BindlessSrv[] shadowDataSrvs;
    private readonly int frameCount;
    private readonly int instanceCapacity = 4096;
    private bool disposed;

    public ShadowPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint shadowMapSize = DefaultShadowMapSize,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }

        ShadowMapSize = Math.Max(256u, shadowMapSize);
        this.frameCount = frameCount;
        instanceBuffers = new ID3D12Resource?[frameCount];
        instanceSrvs = new BindlessSrv[frameCount];
        shadowDataBuffers = new ID3D12Resource?[frameCount];
        shadowDataSrvs = new BindlessSrv[frameCount];
        Array.Fill(instanceSrvs, BindlessSrv.Invalid);
        Array.Fill(shadowDataSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var vs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ShadowDepth.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(Path.Combine(shaderDir, "ShadowDepth.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

            opaquePso = device.CreateGraphicsPipelineState(
                CreateShadowPsoDesc(bindless.RootSignature, vs.ToArray(), null, CullMode.Back, frontCounterClockwise: true));
            opaquePso.Name = "Fensalir.ShadowOpaquePso";

            opaqueCwPso = device.CreateGraphicsPipelineState(
                CreateShadowPsoDesc(bindless.RootSignature, vs.ToArray(), null, CullMode.Back, frontCounterClockwise: false));
            opaqueCwPso.Name = "Fensalir.ShadowOpaqueCwPso";

            doubleSidedMaskPso = device.CreateGraphicsPipelineState(
                CreateShadowPsoDesc(bindless.RootSignature, vs.ToArray(), ps.ToArray(), CullMode.None, frontCounterClockwise: true));
            doubleSidedMaskPso.Name = "Fensalir.ShadowMaskPso";

            doubleSidedMaskCwPso = device.CreateGraphicsPipelineState(
                CreateShadowPsoDesc(bindless.RootSignature, vs.ToArray(), ps.ToArray(), CullMode.None, frontCounterClockwise: false));
            doubleSidedMaskCwPso.Name = "Fensalir.ShadowMaskCwPso";

            var shadowTexDesc = ResourceDescription.Texture2D(
                Format.R32_Typeless,
                ShadowMapSize,
                ShadowMapSize,
                arraySize: CascadeCount,
                mipLevels: 1,
                sampleCount: 1,
                sampleQuality: 0,
                flags: ResourceFlags.AllowDepthStencil);
            var shadowRes = device.CreateCommittedResource(
                HeapType.Default,
                shadowTexDesc,
                ResourceStates.DepthWrite,
                new ClearValue(Format.D32_Float, 1.0f, 0));
            shadowArray = new D3D12TrackedResource(shadowRes, ResourceStates.DepthWrite, "Fensalir.ShadowMapArray");

            dsvHeap = device.CreateDescriptorHeap(new DescriptorHeapDescription(
                DescriptorHeapType.DepthStencilView, CascadeCount, DescriptorHeapFlags.None));
            dsvHeap.Name = "Fensalir.ShadowDsvHeap";
            dsvIncrementSize = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.DepthStencilView);

            var dsvStart = dsvHeap.GetCPUDescriptorHandleForHeapStart();
            for (uint slice = 0; slice < CascadeCount; slice++)
            {
                var dsvDesc = new DepthStencilViewDescription
                {
                    Format = Format.D32_Float,
                    ViewDimension = DepthStencilViewDimension.Texture2DArray,
                    Texture2DArray = new Texture2DArrayDepthStencilView
                    {
                        MipSlice = 0,
                        FirstArraySlice = slice,
                        ArraySize = 1,
                    },
                };
                device.CreateDepthStencilView(shadowRes, dsvDesc, dsvStart + (int)(slice * dsvIncrementSize));
            }

            shadowArraySrv = bindless.AllocateSrv(shadowRes, new ShaderResourceViewDescription
            {
                Format = Format.R32_Float,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2DArray,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2DArray = new Texture2DArrayShaderResourceView
                {
                    MostDetailedMip = 0,
                    MipLevels = 1,
                    FirstArraySlice = 0,
                    ArraySize = CascadeCount,
                },
            });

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

            var instStride = (ulong)Unsafe.SizeOf<PbrInstanceGpu>();
            var sdStride = (ulong)Unsafe.SizeOf<ShadowDataGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var instBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(instStride * (ulong)instanceCapacity),
                    ResourceStates.GenericRead);
                instBuf.Name = $"Fensalir.ShadowInstances[{i}]";
                instanceBuffers[i] = instBuf;
                instanceSrvs[i] = bindless.AllocateSrv(instBuf, new ShaderResourceViewDescription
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

                var sdBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(sdStride),
                    ResourceStates.GenericRead);
                sdBuf.Name = $"Fensalir.ShadowData[{i}]";
                shadowDataBuffers[i] = sdBuf;
                shadowDataSrvs[i] = bindless.AllocateSrv(sdBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = 1,
                        StructureByteStride = (uint)sdStride,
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

    internal static GraphicsPipelineStateDescription CreateShadowPsoDesc(
        ID3D12RootSignature rootSignature,
        byte[] vsBytecode,
        byte[]? psBytecode,
        CullMode cullMode,
        bool frontCounterClockwise = true) => new()
    {
        RootSignature = rootSignature,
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
            DepthBias = 250,
            SlopeScaledDepthBias = 1.5f,
        },
        DepthStencilState = DepthStencilDescription.Default,
        InputLayout = new InputLayoutDescription([]),
        PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
        RenderTargetFormats = [],
        DepthStencilFormat = Format.D32_Float,
        SampleDescription = new SampleDescription(1, 0),
    };

    public uint ShadowMapSize { get; }
    public D3D12TrackedResource ShadowMapArray => shadowArray!;
    public BindlessSrv ShadowMapSrv => shadowArraySrv;

    public BindlessSrv GetShadowDataSrv(int frameSlotIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        return shadowDataSrvs[frameSlotIndex];
    }

    public BindlessSrv Record(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        Vector3 cameraPos,
        Vector3 cameraTarget,
        Vector3 cameraUp,
        float fovY,
        float aspect,
        float nearPlane,
        float shadowFarPlane,
        Vector3 directionToSun,
        Vector3 sunColor,
        float sunIntensity,
        float iblIntensity,
        IReadOnlyList<PbrMeshPass.DrawItem> drawItems,
        float lambda = 0.75f,
        float normalOffset = 0.04f,
        float depthBias = 0.0008f,
        uint activeVerse = uint.MaxValue,
        PbrMeshPass? customMaterials = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var (lightViewProjs, splits, sunDir) = ComputeCascades(
            cameraPos,
            cameraTarget,
            cameraUp,
            fovY,
            aspect,
            nearPlane,
            shadowFarPlane,
            directionToSun,
            ShadowMapSize,
            lambda);

        // Write ShadowDataGpu for PbrMeshPass.
        var sd = new ShadowDataGpu
        {
            LightViewProj0 = lightViewProjs[0],
            LightViewProj1 = lightViewProjs[1],
            LightViewProj2 = lightViewProjs[2],
            LightViewProj3 = lightViewProjs[3],
            SplitDistances = new Vector4(splits[0], splits[1], splits[2], splits[3]),
            LightDirAndNormalOffset = new Vector4(sunDir, normalOffset),
            LightColorAndIntensity = new Vector4(sunColor, sunIntensity),
            ShadowMapSrv = shadowArraySrv.Index,
            ShadowMapSize = ShadowMapSize,
            DepthBias = depthBias,
            IblIntensity = iblIntensity,
        };

        var sdBuf = shadowDataBuffers[frameSlotIndex]!;
        var sdMapped = (byte*)sdBuf.Map<byte>(0);
        try
        {
            *(ShadowDataGpu*)sdMapped = sd;
        }
        finally
        {
            sdBuf.Unmap(0, null);
        }

        // Collect instances (split into opaque back-face culled CCW/CW, double-sided/alpha-mask CCW/CW, and custom shadow PSOs).
        var instances = new List<PbrInstanceGpu>(drawItems.Count * 4);
        var opaqueCmds = new List<(GltfGpuMesh Mesh, PbrSubMesh Sub, uint BaseInst, uint CustomDataSrv, uint CustomDataIndex)>(drawItems.Count * 4);
        var opaqueCwCmds = new List<(GltfGpuMesh Mesh, PbrSubMesh Sub, uint BaseInst, uint CustomDataSrv, uint CustomDataIndex)>(drawItems.Count);
        var maskCmds = new List<(GltfGpuMesh Mesh, PbrSubMesh Sub, uint BaseInst, uint CustomDataSrv, uint CustomDataIndex)>(drawItems.Count * 2);
        var maskCwCmds = new List<(GltfGpuMesh Mesh, PbrSubMesh Sub, uint BaseInst, uint CustomDataSrv, uint CustomDataIndex)>(drawItems.Count);
        var customCmdGroups = new Dictionary<nint, (ID3D12PipelineState Pso, List<(GltfGpuMesh Mesh, PbrSubMesh Sub, uint BaseInst, uint CustomDataSrv, uint CustomDataIndex)> Cmds)>();

        foreach (var item in drawItems)
        {
            CustomShaderShadowMode? customShadowMode = null;
            ID3D12PipelineState? customShadowPso = null;
            if (item.CustomMaterial != CustomMaterialHandle.Invalid)
            {
                if (!item.CustomMaterial.IsValid)
                {
                    throw new InvalidOperationException(
                        $"Invalid CustomMaterial handle ({item.CustomMaterial.Slot}, gen {item.CustomMaterial.Generation}) in ShadowPass.Record.");
                }
                if (customMaterials is null)
                {
                    throw new InvalidOperationException(
                        "DrawItem specifies a CustomMaterial handle, but customMaterials was not provided to ShadowPass.Record.");
                }
                if (!customMaterials.TryGetCustomShadowRouting(item.CustomMaterial, out var resolvedMode, out customShadowPso))
                {
                    throw new InvalidOperationException(
                        $"Stale or unregistered CustomMaterial handle ({item.CustomMaterial.Slot}, gen {item.CustomMaterial.Generation}) in ShadowPass.Record.");
                }
                if (resolvedMode == CustomShaderShadowMode.None)
                {
                    continue;
                }
                customShadowMode = resolvedMode;
            }

            var customDataSrv = item.CustomDataSrv is { IsValid: true } cs ? cs.Index : uint.MaxValue;
            var customDataIndex = item.CustomDataIndex;

            foreach (var sub in item.Mesh.SubMeshes)
            {
                if (sub.AlphaMode == 2u)
                {
                    // Skip BLEND-transparent geometry in opaque shadow maps.
                    continue;
                }

                var world = sub.LocalTransform * item.WorldTransform;
                var isNegativeScale = world.GetDeterminant() < 0f;
                var normalMat = Matrix4x4.Invert(world, out var inv)
                    ? Matrix4x4.Transpose(inv)
                    : Matrix4x4.Identity;
                var baseInst = (uint)instances.Count;
                instances.Add(new PbrInstanceGpu
                {
                    World = world,
                    NormalMatrix = normalMat,
                    MaterialIndex = sub.MaterialIndex,
                    VerseMask = item.VerseMask,
                });

                if (customShadowMode.HasValue)
                {
                    switch (customShadowMode.Value)
                    {
                        case CustomShaderShadowMode.StandardOpaque:
                            (isNegativeScale ? opaqueCwCmds : opaqueCmds).Add((item.Mesh, sub, baseInst, customDataSrv, customDataIndex));
                            break;
                        case CustomShaderShadowMode.StandardMask:
                            (isNegativeScale ? maskCwCmds : maskCmds).Add((item.Mesh, sub, baseInst, customDataSrv, customDataIndex));
                            break;
                        case CustomShaderShadowMode.Custom:
                            if (customShadowPso is null)
                            {
                                throw new InvalidOperationException(
                                    $"CustomMaterial handle ({item.CustomMaterial.Slot}, gen {item.CustomMaterial.Generation}) has ShadowMode.Custom but no ShadowPso.");
                            }
                            if (!customCmdGroups.TryGetValue(customShadowPso.NativePointer, out var group))
                            {
                                group = (customShadowPso, []);
                                customCmdGroups.Add(customShadowPso.NativePointer, group);
                            }
                            group.Cmds.Add((item.Mesh, sub, baseInst, customDataSrv, customDataIndex));
                            break;
                    }
                }
                else if (sub.DoubleSided || sub.AlphaMode == 1u)
                {
                    (isNegativeScale ? maskCwCmds : maskCmds).Add((item.Mesh, sub, baseInst, uint.MaxValue, 0u));
                }
                else
                {
                    (isNegativeScale ? opaqueCwCmds : opaqueCmds).Add((item.Mesh, sub, baseInst, uint.MaxValue, 0u));
                }
            }
        }

        if (instances.Count > instanceCapacity)
        {
            throw new InvalidOperationException(
                $"ShadowPass instance count {instances.Count} exceeds capacity {instanceCapacity}.");
        }

        var instBuf = instanceBuffers[frameSlotIndex]!;
        var instSrv = instanceSrvs[frameSlotIndex];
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

        shadowArray!.Transition(commandList, ResourceStates.DepthWrite);
        commandList.RSSetViewport(new Viewport(0, 0, ShadowMapSize, ShadowMapSize, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)ShadowMapSize, (int)ShadowMapSize));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);

        var dsvStart = dsvHeap!.GetCPUDescriptorHandleForHeapStart();
        for (var c = 0; c < CascadeCount; c++)
        {
            var dsv = dsvStart + c * (int)dsvIncrementSize;
            commandList.OMSetRenderTargets([], dsv);
            commandList.ClearDepthStencilView(dsv, ClearFlags.Depth, 1.0f, 0);

            RecordShadowBatch(commandList, opaquePso!, opaqueCmds, lightViewProjs[c], instSrv.Index, activeVerse);
            RecordShadowBatch(commandList, opaqueCwPso!, opaqueCwCmds, lightViewProjs[c], instSrv.Index, activeVerse);
            RecordShadowBatch(commandList, doubleSidedMaskPso!, maskCmds, lightViewProjs[c], instSrv.Index, activeVerse);
            RecordShadowBatch(commandList, doubleSidedMaskCwPso!, maskCwCmds, lightViewProjs[c], instSrv.Index, activeVerse);

            foreach (var (_, (customPso, cmds)) in customCmdGroups)
            {
                RecordShadowBatch(commandList, customPso, cmds, lightViewProjs[c], instSrv.Index, activeVerse);
            }
        }

        shadowArray.Transition(commandList, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
        return shadowDataSrvs[frameSlotIndex];
    }

    private void RecordShadowBatch(
        ID3D12GraphicsCommandList commandList,
        ID3D12PipelineState pso,
        List<(GltfGpuMesh Mesh, PbrSubMesh Sub, uint BaseInst, uint CustomDataSrv, uint CustomDataIndex)> cmds,
        Matrix4x4 lightViewProj,
        uint instSrvIdx,
        uint activeVerse)
    {
        if (cmds.Count == 0)
        {
            return;
        }

        commandList.SetPipelineState(pso);
        foreach (var (mesh, sub, baseInst, customDataSrv, customDataIndex) in cmds)
        {
            var rc = new ShadowRootConstants
            {
                LightViewProj = lightViewProj,
                VertexSrv = mesh.VertexSrv.Index,
                IndexSrv = mesh.IndexSrv.Index,
                MaterialSrv = mesh.MaterialSrv.Index,
                InstanceSrv = instSrvIdx,
                SamplerIdx = anisoWrapSampler.Index,
                FirstIndex = sub.FirstIndex,
                BaseInstance = baseInst,
                ActiveVerse = activeVerse,
                CustomDataSrv = customDataSrv,
                CustomDataIndex = customDataIndex,
            };
            commandList.SetGraphicsRoot32BitConstants(0, 26, &rc, 0);
            commandList.DrawInstanced(sub.IndexCount, 1, 0, 0);
        }
    }

    internal static (Matrix4x4[] LightViewProjs, float[] Splits, Vector3 SunDir) ComputeCascades(
        Vector3 cameraPos,
        Vector3 cameraTarget,
        Vector3 cameraUp,
        float fovY,
        float aspect,
        float nearPlane,
        float shadowFarPlane,
        Vector3 directionToSun,
        uint shadowMapSize = DefaultShadowMapSize,
        float lambda = 0.75f)
    {
        var sunLenSq = directionToSun.LengthSquared();
        var sunDir = sunLenSq > 1e-12f && float.IsFinite(sunLenSq)
            ? Vector3.Normalize(directionToSun)
            : Vector3.Normalize(new Vector3(0.4f, 0.8f, 0.4f));

        var splits = ComputePracticalSplits(nearPlane, shadowFarPlane, lambda);
        var lightViewProjs = new Matrix4x4[CascadeCount];

        var camDelta = cameraTarget - cameraPos;
        var camDeltaLenSq = camDelta.LengthSquared();
        var camForward = camDeltaLenSq > 1e-12f && float.IsFinite(camDeltaLenSq)
            ? Vector3.Normalize(camDelta)
            : -Vector3.UnitZ;

        var upLenSq = cameraUp.LengthSquared();
        var up = upLenSq > 1e-12f && float.IsFinite(upLenSq)
            ? Vector3.Normalize(cameraUp)
            : Vector3.UnitY;
        if (MathF.Abs(Vector3.Dot(camForward, up)) > 0.99f)
        {
            up = MathF.Abs(Vector3.Dot(camForward, Vector3.UnitZ)) > 0.99f
                ? Vector3.UnitX
                : Vector3.UnitZ;
        }

        var camRight = Vector3.Normalize(Vector3.Cross(camForward, up));
        var camTrueUp = Vector3.Normalize(Vector3.Cross(camRight, camForward));

        var prevSplit = nearPlane;
        for (var c = 0; c < CascadeCount; c++)
        {
            var nextSplit = splits[c];
            lightViewProjs[c] = ComputeTexelSnappedLightMatrix(
                cameraPos,
                camForward,
                camRight,
                camTrueUp,
                fovY,
                aspect,
                prevSplit,
                nextSplit,
                sunDir,
                shadowMapSize);
            prevSplit = nextSplit;
        }

        return (lightViewProjs, splits, sunDir);
    }

    private static float[] ComputePracticalSplits(float nearPlane, float farPlane, float lambda)
    {
        var splits = new float[CascadeCount];
        var clipRange = farPlane - nearPlane;
        var ratio = farPlane / MathF.Max(nearPlane, 0.001f);

        for (var i = 0; i < CascadeCount; i++)
        {
            var p = (i + 1) / (float)CascadeCount;
            var log = nearPlane * MathF.Pow(ratio, p);
            var uniform = nearPlane + clipRange * p;
            splits[i] = lambda * (log - uniform) + uniform;
        }

        return splits;
    }

    private static Matrix4x4 ComputeTexelSnappedLightMatrix(
        Vector3 camPos,
        Vector3 camForward,
        Vector3 camRight,
        Vector3 camUp,
        float fovY,
        float aspect,
        float sliceNear,
        float sliceFar,
        Vector3 directionToSun,
        uint shadowMapSize)
    {
        var tanHalfFov = MathF.Tan(fovY * 0.5f);
        var hn = sliceNear * tanHalfFov;
        var wn = hn * aspect;
        var hf = sliceFar * tanHalfFov;
        var wf = hf * aspect;

        var nc = camPos + camForward * sliceNear;
        var fc = camPos + camForward * sliceFar;

        Span<Vector3> corners = stackalloc Vector3[8]
        {
            nc - camRight * wn - camUp * hn,
            nc + camRight * wn - camUp * hn,
            nc - camRight * wn + camUp * hn,
            nc + camRight * wn + camUp * hn,
            fc - camRight * wf - camUp * hf,
            fc + camRight * wf - camUp * hf,
            fc - camRight * wf + camUp * hf,
            fc + camRight * wf + camUp * hf,
        };

        var center = Vector3.Zero;
        for (var i = 0; i < 8; i++)
        {
            center += corners[i];
        }
        center /= 8.0f;

        var radius = 0.0f;
        for (var i = 0; i < 8; i++)
        {
            var dist = Vector3.Distance(corners[i], center);
            if (dist > radius) radius = dist;
        }
        radius = MathF.Max(MathF.Ceiling(radius * 16.0f) / 16.0f, 1.0f / 16.0f);

        var up = MathF.Abs(Vector3.Dot(directionToSun, Vector3.UnitY)) > 0.99f
            ? Vector3.UnitZ
            : Vector3.UnitY;

        var lightViewRaw = Matrix4x4.CreateLookAt(center + directionToSun * radius, center, up);

        // Snap cascade origin to shadow map texel grid to prevent shimmering.
        var texelWorldSize = (radius * 2.0f) / shadowMapSize;
        var originLight = Vector3.Transform(Vector3.Zero, lightViewRaw);
        var snappedX = MathF.Floor(originLight.X / texelWorldSize) * texelWorldSize;
        var snappedY = MathF.Floor(originLight.Y / texelWorldSize) * texelWorldSize;
        var snapOffsetX = snappedX - originLight.X;
        var snapOffsetY = snappedY - originLight.Y;

        var lightView = lightViewRaw;
        lightView.M41 += snapOffsetX;
        lightView.M42 += snapOffsetY;

        // Generous Z extent so tall occluders behind the frustum still cast shadows inside it.
        var zBack = MathF.Max(radius * 4.0f, 60.0f);
        var lightProj = Matrix4x4.CreateOrthographicOffCenter(
            -radius, radius,
            -radius, radius,
            -zBack, zBack);

        return lightView * lightProj;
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
            if (shadowDataSrvs[i].IsValid)
            {
                bindless.Retire(shadowDataSrvs[i]);
                shadowDataSrvs[i] = BindlessSrv.Invalid;
            }
            if (instanceSrvs[i].IsValid)
            {
                bindless.Retire(instanceSrvs[i]);
                instanceSrvs[i] = BindlessSrv.Invalid;
            }
            bindless.RetireResource(shadowDataBuffers[i]);
            bindless.RetireResource(instanceBuffers[i]);
            shadowDataBuffers[i] = null;
            instanceBuffers[i] = null;
        }

        bindless.Retire(anisoWrapSampler);
        if (shadowArraySrv.IsValid)
        {
            bindless.Retire(shadowArraySrv);
        }
        bindless.RetireResource(shadowArray);
        bindless.RetireResource(dsvHeap);
        bindless.RetireResource(doubleSidedMaskCwPso);
        bindless.RetireResource(doubleSidedMaskPso);
        bindless.RetireResource(opaqueCwPso);
        bindless.RetireResource(opaquePso);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShadowRootConstants
    {
        public Matrix4x4 LightViewProj;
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
