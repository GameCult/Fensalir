using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Fensalir.D3D12;

/// <summary>
/// Default <see cref="IClusterRasterBackend"/> that builds a single-draw
/// <see cref="ClusterDrawArgsGpu"/> command on the GPU and submits it via
/// <c>ExecuteIndirect</c> through <c>ClusterRaster.{vs,ps}.hlsl</c>.
/// </summary>
public sealed unsafe class ExecuteIndirectClusterRasterBackend : IClusterRasterBackend
{
    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? indirectBuildPso;
    private readonly ID3D12PipelineState? rasterPso;
    private readonly ID3D12CommandSignature? drawCommandSignature;
    private readonly D3D12TrackedResource? indirectArgBuffer;
    private BindlessUav indirectArgUav = BindlessUav.Invalid;
    private bool disposed;

    public ExecuteIndirectClusterRasterBackend(FensalirDevice fensalirDevice, BindlessHeap bindless)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var buildCs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "ClusterIndirectBuild.cs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultComputeProfile);

            var rasterVs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "ClusterRaster.vs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultVertexProfile);

            var rasterPs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "ClusterRaster.ps.hlsl"),
                "main",
                DxcShaderCompiler.DefaultPixelProfile);

            indirectBuildPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = buildCs.ToArray(),
            });
            indirectBuildPso.Name = "Fensalir.ClusterIndirectBuildPso";

            var depthDesc = DepthStencilDescription.Default;
            depthDesc.DepthFunc = ComparisonFunction.GreaterEqual;

            rasterPso = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = rasterVs.ToArray(),
                PixelShader = rasterPs.ToArray(),
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = new RasterizerDescription
                {
                    FillMode = FillMode.Solid,
                    CullMode = CullMode.Back,
                    FrontCounterClockwise = true,
                    DepthClipEnable = true,
                },
                DepthStencilState = depthDesc,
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
            rasterPso.Name = "Fensalir.ClusterRasterPso";

            var argStride = Unsafe.SizeOf<ClusterDrawArgsGpu>();
            var argDescs = new IndirectArgumentDescription[]
            {
                new() { Type = IndirectArgumentType.Draw },
            };
            drawCommandSignature = device.CreateCommandSignature<ID3D12CommandSignature>(
                new CommandSignatureDescription(argStride, argDescs),
                null);
            drawCommandSignature.Name = "Fensalir.ClusterDrawCommandSignature";

            var argRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer((ulong)argStride, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            indirectArgBuffer = new D3D12TrackedResource(argRes, ResourceStates.Common, "Fensalir.ClusterIndirectDrawArgs");

            indirectArgUav = bindless.AllocateUav(argRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView
                {
                    FirstElement = 0,
                    NumElements = 1,
                    StructureByteStride = (uint)argStride,
                },
            });
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void RecordDraw(ID3D12GraphicsCommandList cmd, in ClusterRasterBatch batch)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(cmd);

        indirectArgBuffer!.Transition(cmd, ResourceStates.UnorderedAccess);

        bindless.Bind(cmd);
        cmd.SetComputeRootSignature(bindless.RootSignature);
        cmd.SetPipelineState(indirectBuildPso!);

        var buildRc = new ClusterIndirectBuildRootConstants
        {
            VisibleCounterSrv = batch.VisibleClusterCounter.Index,
            DrawArgsUav = indirectArgUav.Index,
            MaxVisibleClusters = batch.MaxVisibleClusters,
            MaxClusterTris = batch.MaxClusterTris,
        };
        cmd.SetComputeRoot32BitConstants(0, 4, &buildRc, 0);
        cmd.Dispatch(1u, 1u, 1u);

        indirectArgBuffer.Transition(cmd, ResourceStates.IndirectArgument);

        cmd.SetGraphicsRootSignature(bindless.RootSignature);
        cmd.SetPipelineState(rasterPso!);

        var rc = new ClusterRasterRootConstants
        {
            Base = new PbrMeshPass.PbrRootConstants
            {
                FrameCameraSrv = batch.FrameCameraSrv.Index,
                FrameLightingSrv = batch.FrameLightingSrv.Index,
                VertexSrv = batch.PagePoolSrv.Index,
                IndexSrv = batch.VisibleClusterList.Index,
                MaterialSrv = batch.TileBoundsSrv.Index,
                InstanceSrv = batch.ClusterInstanceSrv.Index,
                SamplerIdx = batch.SamplerIdx.Index,
                ClampSamplerIdx = batch.ClampSamplerIdx.Index,
                FirstIndex = 0u,
                BaseInstance = 0u,
                IndirectMode = 1u,
                ActiveVerse = batch.ActiveVerse,
                VerseIdSrv = batch.VerseIdSrv.IsValid ? batch.VerseIdSrv.Index : BindlessSrv.InvalidIndex,
                PortalBufferSrv = batch.PortalBufferSrv.IsValid ? batch.PortalBufferSrv.Index : BindlessSrv.InvalidIndex,
                CustomDataSrv = BindlessSrv.InvalidIndex,
                CustomDataIndex = 0u,
            },
            PagePoolSrv = batch.PagePoolSrv.Index,
            VisibleClusterListSrv = batch.VisibleClusterList.Index,
            TileBoundsSrv = batch.TileBoundsSrv.IsValid ? batch.TileBoundsSrv.Index : BindlessSrv.InvalidIndex,
            PadActive = 0u,
        };

        cmd.SetGraphicsRoot32BitConstants(0, 32, &rc, 0);
        cmd.ExecuteIndirect(drawCommandSignature!, 1u, indirectArgBuffer.Resource, 0u, null, 0u);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        if (indirectArgUav.IsValid)
        {
            bindless.Retire(indirectArgUav);
            indirectArgUav = BindlessUav.Invalid;
        }
        bindless.RetireResource(indirectArgBuffer);
        bindless.RetireResource(drawCommandSignature);
        bindless.RetireResource(rasterPso);
        bindless.RetireResource(indirectBuildPso);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClusterIndirectBuildRootConstants
    {
        public uint VisibleCounterSrv;
        public uint DrawArgsUav;
        public uint MaxVisibleClusters;
        public uint MaxClusterTris;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClusterRasterRootConstants
    {
        public PbrMeshPass.PbrRootConstants Base;
        public uint PagePoolSrv;
        public uint VisibleClusterListSrv;
        public uint TileBoundsSrv;
        public uint PadActive;
        public fixed uint PadTail[12];
    }
}
