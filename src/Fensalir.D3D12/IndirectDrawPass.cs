using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

[StructLayout(LayoutKind.Sequential)]
public struct MeshDrawTemplateGpu
{
    public uint VertexSrv;
    public uint IndexSrv;
    public uint MaterialSrv;
    public uint FirstIndex;
    public uint IndexCount;
    public uint MaterialIndex;
    public uint Pad0;
    public uint Pad1;
}

[StructLayout(LayoutKind.Sequential)]
public struct IndirectInstanceGpu
{
    public Matrix4x4 Model;
    public Matrix4x4 PrevModel;
    public Matrix4x4 NormalMatrix;
    public Vector3 BoundsCenter;
    public float BoundsRadius;
    public uint MeshIndex;
    public uint MaterialIndex;
    public uint VerseMask;
    public uint Pad1;
}

[StructLayout(LayoutKind.Sequential)]
public struct IndirectDrawArgGpu
{
    public uint BaseInstance;
    public uint VertexCountPerInstance;
    public uint InstanceCount;
    public uint StartVertexLocation;
    public uint StartInstanceLocation;
}

/// <summary>
/// GPU-driven frustum culling and <c>ExecuteIndirect</c> draw submission pass.
/// Tests instance bounding spheres against Reverse-Z [0, 1] frustum planes in compute,
/// atomically appends surviving draw commands (1 DWORD root constant + DrawArguments) into
/// an argument buffer with a GPU counter buffer, and renders directly through
/// <see cref="PbrMeshPass"/> with full per-object <c>PrevModel</c> motion vectors.
/// </summary>
public sealed unsafe class IndirectDrawPass : IDisposable
{
    /// <summary>
    /// Root constant slot offset for <c>BaseInstance</c> inside <c>PbrRootConstants</c>.
    /// </summary>
    public const uint BaseInstanceRootConstantOffset = 9;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? cullPso;
    private readonly ID3D12CommandSignature? commandSignature;

    private readonly ID3D12Resource?[] instanceBuffers;
    private readonly BindlessSrv[] instanceSrvs;
    private readonly ID3D12Resource?[] templateBuffers;
    private readonly BindlessSrv[] templateSrvs;

    private readonly ID3D12Resource? zeroCountUpload;
    private D3D12TrackedResource? argBuffer;
    private BindlessUav argBufferUav = BindlessUav.Invalid;
    private D3D12TrackedResource? countBuffer;
    private BindlessUav countBufferUav = BindlessUav.Invalid;

    private readonly int frameCount;
    private readonly int maxInstances;
    private readonly int maxTemplates;
    private bool disposed;

    public IndirectDrawPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        int maxInstances = 4096,
        int maxTemplates = 1024,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (maxInstances < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxInstances), maxInstances, "maxInstances must be >= 1.");
        }
        if (maxTemplates < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTemplates), maxTemplates, "maxTemplates must be >= 1.");
        }
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }

        this.maxInstances = maxInstances;
        this.maxTemplates = maxTemplates;
        this.frameCount = frameCount;

        instanceBuffers = new ID3D12Resource?[frameCount];
        instanceSrvs = new BindlessSrv[frameCount];
        templateBuffers = new ID3D12Resource?[frameCount];
        templateSrvs = new BindlessSrv[frameCount];
        Array.Fill(instanceSrvs, BindlessSrv.Invalid);
        Array.Fill(templateSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var cullCs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "IndirectCull.cs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultComputeProfile);

            cullPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = cullCs.ToArray(),
            });
            cullPso.Name = "Fensalir.IndirectCullPso";

            var argStride = (uint)Unsafe.SizeOf<IndirectDrawArgGpu>();
            var argDescs = new IndirectArgumentDescription[]
            {
                new()
                {
                    Type = IndirectArgumentType.Constant,
                    Constant = new IndirectArgumentDescription.ConstantArgument
                    {
                        RootParameterIndex = 0,
                        DestOffsetIn32BitValues = BaseInstanceRootConstantOffset,
                        Num32BitValuesToSet = 1,
                    },
                },
                new()
                {
                    Type = IndirectArgumentType.Draw,
                },
            };
            commandSignature = device.CreateCommandSignature<ID3D12CommandSignature>(
                new CommandSignatureDescription((int)argStride, argDescs),
                bindless.RootSignature);
            commandSignature.Name = "Fensalir.IndirectCommandSignature";

            var instStride = (ulong)Unsafe.SizeOf<IndirectInstanceGpu>();
            var tplStride = (ulong)Unsafe.SizeOf<MeshDrawTemplateGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var instBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(instStride * (ulong)maxInstances),
                    ResourceStates.GenericRead);
                instBuf.Name = $"Fensalir.IndirectInstances[{i}]";
                instanceBuffers[i] = instBuf;
                instanceSrvs[i] = bindless.AllocateSrv(instBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = (uint)maxInstances,
                        StructureByteStride = (uint)instStride,
                    },
                });

                var tplBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(tplStride * (ulong)maxTemplates),
                    ResourceStates.GenericRead);
                tplBuf.Name = $"Fensalir.IndirectTemplates[{i}]";
                templateBuffers[i] = tplBuf;
                templateSrvs[i] = bindless.AllocateSrv(tplBuf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = (uint)maxTemplates,
                        StructureByteStride = (uint)tplStride,
                    },
                });
            }

            // 4-byte zeroed upload buffer for GPU-side counter reset.
            zeroCountUpload = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(4),
                ResourceStates.GenericRead);
            zeroCountUpload.Name = "Fensalir.IndirectZeroCounterUpload";
            var zeroPtr = (uint*)zeroCountUpload.Map<byte>(0);
            try
            {
                *zeroPtr = 0u;
            }
            finally
            {
                zeroCountUpload.Unmap(0, null);
            }

            var argBufRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer((ulong)argStride * (ulong)maxInstances, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            argBuffer = new D3D12TrackedResource(argBufRes, ResourceStates.Common, "Fensalir.IndirectArgBuffer");
            argBufferUav = bindless.AllocateUav(argBufRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView
                {
                    FirstElement = 0,
                    NumElements = (uint)maxInstances,
                    StructureByteStride = argStride,
                },
            });

            var countBufRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer(4, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            countBuffer = new D3D12TrackedResource(countBufRes, ResourceStates.Common, "Fensalir.IndirectCountBuffer");
            countBufferUav = bindless.AllocateUav(countBufRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView
                {
                    FirstElement = 0,
                    NumElements = 1,
                    StructureByteStride = 4,
                },
            });
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public int MaxInstances => maxInstances;
    public int MaxTemplates => maxTemplates;
    public ID3D12CommandSignature CommandSignature => commandSignature!;
    public D3D12TrackedResource ArgBuffer => argBuffer!;
    public D3D12TrackedResource CountBuffer => countBuffer!;

    public BindlessSrv GetInstanceSrv(int frameSlotIndex) => instanceSrvs[frameSlotIndex];
    public BindlessSrv GetTemplateSrv(int frameSlotIndex) => templateSrvs[frameSlotIndex];

    /// <summary>
    /// Uploads instance &amp; template data, resets the GPU counter buffer to 0 on the GPU,
    /// runs Reverse-Z frustum culling in compute, and transitions the arg &amp; count buffers
    /// to <see cref="ResourceStates.IndirectArgument"/>.
    /// </summary>
    public void RecordCull(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        BindlessSrv frameCameraSrv,
        ReadOnlySpan<IndirectInstanceGpu> instances,
        ReadOnlySpan<MeshDrawTemplateGpu> templates)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        if (instances.Length > maxInstances)
        {
            throw new InvalidOperationException(
                $"IndirectDrawPass instance count {instances.Length} exceeds capacity {maxInstances}.");
        }
        if (templates.Length > maxTemplates)
        {
            throw new InvalidOperationException(
                $"IndirectDrawPass template count {templates.Length} exceeds capacity {maxTemplates}.");
        }

        if (instances.Length > 0)
        {
            var instBuf = instanceBuffers[frameSlotIndex]!;
            var mapped = (byte*)instBuf.Map<byte>(0);
            try
            {
                MemoryMarshal.AsBytes(instances).CopyTo(
                    new Span<byte>(mapped, instances.Length * Unsafe.SizeOf<IndirectInstanceGpu>()));
            }
            finally
            {
                instBuf.Unmap(0, null);
            }
        }

        if (templates.Length > 0)
        {
            var tplBuf = templateBuffers[frameSlotIndex]!;
            var mapped = (byte*)tplBuf.Map<byte>(0);
            try
            {
                MemoryMarshal.AsBytes(templates).CopyTo(
                    new Span<byte>(mapped, templates.Length * Unsafe.SizeOf<MeshDrawTemplateGpu>()));
            }
            finally
            {
                tplBuf.Unmap(0, null);
            }
        }

        // GPU-side counter reset to 0.
        countBuffer!.Transition(commandList, ResourceStates.CopyDest);
        commandList.CopyBufferRegion(countBuffer.Resource, 0, zeroCountUpload!, 0, 4);

        countBuffer.Transition(commandList, ResourceStates.UnorderedAccess);
        argBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);

        if (instances.Length > 0)
        {
            bindless.Bind(commandList);
            commandList.SetComputeRootSignature(bindless.RootSignature);
            commandList.SetPipelineState(cullPso!);

            var rc = new IndirectCullRootConstants
            {
                FrameCameraSrv = frameCameraSrv.Index,
                InstanceSrv = instanceSrvs[frameSlotIndex].Index,
                TemplateSrv = templateSrvs[frameSlotIndex].Index,
                ArgBufferUav = argBufferUav.Index,
                CountBufferUav = countBufferUav.Index,
                InstanceCount = (uint)instances.Length,
            };
            commandList.SetComputeRoot32BitConstants(0, 8, &rc, 0);
            var groups = ((uint)instances.Length + 63u) / 64u;
            commandList.Dispatch(groups, 1, 1);
        }

        // Ready for ExecuteIndirect.
        argBuffer.Transition(commandList, ResourceStates.IndirectArgument);
        countBuffer.Transition(commandList, ResourceStates.IndirectArgument);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (countBufferUav.IsValid)
        {
            bindless.Free(countBufferUav);
            countBufferUav = BindlessUav.Invalid;
        }
        countBuffer?.Dispose();
        countBuffer = null;

        if (argBufferUav.IsValid)
        {
            bindless.Free(argBufferUav);
            argBufferUav = BindlessUav.Invalid;
        }
        argBuffer?.Dispose();
        argBuffer = null;

        zeroCountUpload?.Dispose();

        for (var i = 0; i < frameCount; i++)
        {
            if (templateSrvs[i].IsValid)
            {
                bindless.Free(templateSrvs[i]);
                templateSrvs[i] = BindlessSrv.Invalid;
            }
            templateBuffers[i]?.Dispose();
            templateBuffers[i] = null;

            if (instanceSrvs[i].IsValid)
            {
                bindless.Free(instanceSrvs[i]);
                instanceSrvs[i] = BindlessSrv.Invalid;
            }
            instanceBuffers[i]?.Dispose();
            instanceBuffers[i] = null;
        }

        commandSignature?.Dispose();
        cullPso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IndirectCullRootConstants
    {
        public uint FrameCameraSrv;
        public uint InstanceSrv;
        public uint TemplateSrv;
        public uint ArgBufferUav;
        public uint CountBufferUav;
        public uint InstanceCount;
        public uint Pad0;
        public uint Pad1;
    }
}
