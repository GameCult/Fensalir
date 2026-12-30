using System.Runtime.CompilerServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.D3D12;

/// <summary>
/// End-to-end SM 6.6 Bindless + Async Compute proof pipeline:
/// 1. Dispatches ProofCompute.cs.hlsl on AsyncComputeQueue writing to a UAV indexed via ResourceDescriptorHeap.
/// 2. Signals computeToDirectFence -> DirectQueue waits on GPU (no CPU stall).
/// 3. DirectQueue transitions texture UAV -> PixelShaderResource, draws fullscreen triangle sampling
///    via ResourceDescriptorHeap + SamplerDescriptorHeap using root constants ONLY.
/// 4. Copies headless render target to readback buffer and writes PNG.
/// </summary>
public sealed unsafe class AsyncComputeProofRunner
{
    public static byte[] CaptureProofPng(
        string outputPngPath,
        uint width = 256,
        uint height = 256,
        float timeSeconds = 0.0f,
        bool enableDebugLayer = true,
        bool enableGpuBasedValidation = false,
        Action<IReadOnlyList<string>>? onValidationErrors = null)
    {
        var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
        var compiler = new DxcShaderCompiler();

        var csBytecode = compiler.LoadOrCompile(
            Path.Combine(shaderDir, "ProofCompute.cs.hlsl"), "main", DxcShaderCompiler.DefaultComputeProfile);
        var vsBytecode = compiler.LoadOrCompile(
            Path.Combine(shaderDir, "ProofPresent.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
        var psBytecode = compiler.LoadOrCompile(
            Path.Combine(shaderDir, "ProofPresent.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

        using var device = FensalirDevice.CreateHeadless(width, height, enableDebugLayer, enableGpuBasedValidation);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device);
        using var asyncCompute = new AsyncComputeQueue(
            device.Device,
            device.ComputeQueue,
            device.DirectQueue,
            frameRing.CurrentSlot.ComputeAllocator);

        using var computePso = device.Device.CreateComputePipelineState(new ComputePipelineStateDescription
        {
            RootSignature = bindless.RootSignature,
            ComputeShader = csBytecode.ToArray(),
        });
        computePso.Name = "Fensalir.ProofComputePso";

        var gfxDesc = new GraphicsPipelineStateDescription
        {
            RootSignature = bindless.RootSignature,
            VertexShader = vsBytecode.ToArray(),
            PixelShader = psBytecode.ToArray(),
            BlendState = BlendDescription.Opaque,
            SampleMask = uint.MaxValue,
            RasterizerState = RasterizerDescription.CullNone,
            DepthStencilState = DepthStencilDescription.None,
            InputLayout = new InputLayoutDescription([]),
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [FensalirDevice.BackBufferFormat],
            SampleDescription = new SampleDescription(1, 0),
        };
        using var presentPso = device.Device.CreateGraphicsPipelineState(gfxDesc);
        presentPso.Name = "Fensalir.ProofPresentPso";

        var intermediateDesc = ResourceDescription.Texture2D(
            Format.R8G8B8A8_UNorm,
            width,
            height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.AllowUnorderedAccess);
        using var intermediate = new D3D12TrackedResource(
            device.Device.CreateCommittedResource(HeapType.Default, intermediateDesc, ResourceStates.Common),
            ResourceStates.Common,
            "Fensalir.ProofIntermediate");

        var uav = bindless.AllocateUav(intermediate.Resource);
        var srv = bindless.AllocateSrv(intermediate.Resource);
        var sampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);

        var slot = frameRing.BeginFrame();

        // 1. Async Compute dispatch on ComputeQueue (SM 6.6 ResourceDescriptorHeap + root constants only)
        // Explicit cross-queue barriers: Common -> UnorderedAccess before Dispatch, UnorderedAccess -> Common after.
        var computeToken = asyncCompute.Submit(slot, bindless, cmd =>
        {
            intermediate.Transition(cmd, ResourceStates.UnorderedAccess);
            cmd.SetPipelineState(computePso);
            var constants = new ProofComputeConstants(uav.Index, width, height, timeSeconds);
            cmd.SetComputeRoot32BitConstants(0, 4, &constants, 0);
            var groupsX = (width + 7u) / 8u;
            var groupsY = (height + 7u) / 8u;
            cmd.Dispatch(groupsX, groupsY, 1);
            intermediate.Transition(cmd, ResourceStates.Common);
        });

        // 2. GPU-side cross-queue ordering (DirectQueue waits for ComputeQueue fence, zero CPU stall)
        asyncCompute.WaitOnDirectQueue(computeToken);

        // 3. DirectQueue transitions intermediate Common/UAV -> PixelShaderResource, draws fullscreen triangle, copies to readback
        using var directCmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Direct,
            slot.DirectAllocator);
        directCmd.Name = "Fensalir.ProofDirectCommandList";

        bindless.Bind(directCmd);
        directCmd.SetGraphicsRootSignature(bindless.RootSignature);
        directCmd.SetPipelineState(presentPso);

        intermediate.Transition(directCmd, ResourceStates.PixelShaderResource);

        var rtv = device.GetCurrentRtv();
        directCmd.OMSetRenderTargets(rtv);
        directCmd.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
        directCmd.RSSetViewport(new Viewport(0, 0, width, height, 0f, 1f));
        directCmd.RSSetScissorRect(new RectI(0, 0, (int)width, (int)height));
        directCmd.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        var presentConstants = new ProofPresentConstants(srv.Index, sampler.Index, 0, 0);
        directCmd.SetGraphicsRoot32BitConstants(0, 4, &presentConstants, 0);
        directCmd.DrawInstanced(3, 1, 0, 0);

        device.RecordCopyHeadlessToReadback(directCmd);
        directCmd.Close();

        device.DirectQueue.ExecuteCommandList(directCmd);
        frameRing.EndFrame(device.DirectQueue);

        // 4. Explicit headless readback wait (only allowed for headless capture/shutdown/resize).
        device.WaitForIdle();

        var bgra = device.ReadHeadlessBgraPixels();
        PngImageWriter.WriteBgra(outputPngPath, (int)width, (int)height, bgra);

        bindless.Free(uav);
        bindless.Free(srv);
        bindless.Free(sampler);

        if (onValidationErrors is not null)
        {
            onValidationErrors(device.DrainValidationErrors());
        }

        return bgra;
    }

    private readonly struct ProofComputeConstants(uint outUav, uint width, uint height, float timeSeconds)
    {
        public readonly uint OutUav = outUav;
        public readonly uint Width = width;
        public readonly uint Height = height;
        public readonly float TimeSeconds = timeSeconds;
    }

    private readonly struct ProofPresentConstants(uint inSrv, uint samplerIdx, uint pad0, uint pad1)
    {
        public readonly uint InSrv = inSrv;
        public readonly uint SamplerIdx = samplerIdx;
        public readonly uint Pad0 = pad0;
        public readonly uint Pad1 = pad1;
    }
}
