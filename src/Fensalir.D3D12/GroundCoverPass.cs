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
/// GPU-culled indirect ground cover pass ported verbatim from Rust to Dust
/// (<c>ground_cover_cull.glsl</c> + <c>ground_cover_indirect_{vert,frag}.glsl</c>).
/// Uses D3D12 <c>ExecuteIndirect</c> with a 1-DWORD root constant (<c>BaseInstance</c> at slot 8)
/// so Ring 1 grass (<c>firstInstance=0</c>), Ring 2+3 shrubs (<c>49152</c>), and Ring 1 scree rocks
/// (<c>131072</c>) all index cleanly despite <c>SV_InstanceID</c> starting at 0 in D3D12.
/// Outputs exact wind-swaying motion vectors in <c>SV_Target1</c>.
/// </summary>
public sealed unsafe class GroundCoverPass : IDisposable
{
    public const uint BaseInstanceRootConstantOffset = 8;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? cullPso;
    private readonly ID3D12PipelineState? depthMaskPso;
    private readonly ID3D12PipelineState? renderPso;
    private readonly ID3D12PipelineState? renderPrepassShadedPso;
    private readonly ID3D12CommandSignature? commandSignature;

    private BindlessSampler linearClampSampler = BindlessSampler.Invalid;
    private BindlessSampler anisoWrapSampler = BindlessSampler.Invalid;

    private readonly D3D12TrackedResource? indirectArgBuffer;
    private readonly BindlessUav indirectArgUav = BindlessUav.Invalid;
    private readonly D3D12TrackedResource? instanceBuffer;
    private readonly BindlessSrv instanceSrv = BindlessSrv.Invalid;
    private readonly BindlessUav instanceUav = BindlessUav.Invalid;

    private readonly D3D12TrackedResource?[] meshVertexBuffers = new D3D12TrackedResource?[3];
    private readonly BindlessSrv[] meshVertexSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly D3D12TrackedResource?[] meshIndexBuffers = new D3D12TrackedResource?[3];
    private readonly BindlessSrv[] meshIndexSrvs = [BindlessSrv.Invalid, BindlessSrv.Invalid, BindlessSrv.Invalid];
    private readonly uint[] meshIndexCounts = new uint[3];

    private readonly ID3D12Resource?[] frameBuffers;
    private readonly BindlessSrv[] frameSrvs;
    // 5 cull stages per frame: reset (0), ring 0 (1), ring 1 (2), ring 2 (3), clamp (4)
    private const int StagesPerFrame = 5;
    private readonly ID3D12Resource?[] pushBuffers;
    private readonly BindlessSrv[] pushSrvs;

    private readonly int frameCount;
    private bool disposed;

    public D3D12TrackedResource IndirectArgBuffer => indirectArgBuffer!;
    public D3D12TrackedResource InstanceBuffer => instanceBuffer!;
    public BindlessSrv InstanceSrv => instanceSrv;

    public GroundCoverPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }

        this.frameCount = frameCount;
        frameBuffers = new ID3D12Resource?[frameCount];
        frameSrvs = new BindlessSrv[frameCount];
        pushBuffers = new ID3D12Resource?[frameCount * StagesPerFrame];
        pushSrvs = new BindlessSrv[frameCount * StagesPerFrame];
        Array.Fill(frameSrvs, BindlessSrv.Invalid);
        Array.Fill(pushSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var cullCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "GroundCoverCull.cs.hlsl"), "main", DxcShaderCompiler.DefaultComputeProfile);
            var vs = compiler.LoadOrCompile(Path.Combine(shaderDir, "GroundCover.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(Path.Combine(shaderDir, "GroundCover.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);
            var depthMaskPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "GroundCover.ps.hlsl"), "DepthMaskMain", DxcShaderCompiler.DefaultPixelProfile);

            cullPso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = cullCs.ToArray(),
            });
            cullPso.Name = "Fensalir.GroundCoverCullPso";

            var reverseZWrite = DepthStencilDescription.Default;
            reverseZWrite.DepthFunc = ComparisonFunction.GreaterEqual;

            var reverseZReadOnly = DepthStencilDescription.Default;
            reverseZReadOnly.DepthWriteMask = DepthWriteMask.Zero;
            reverseZReadOnly.DepthFunc = ComparisonFunction.GreaterEqual;

            GraphicsPipelineStateDescription CreateRenderPsoDesc(DepthStencilDescription depthState) => new()
            {
                RootSignature = bindless.RootSignature,
                VertexShader = vs.ToArray(),
                PixelShader = ps.ToArray(),
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = new RasterizerDescription
                {
                    FillMode = FillMode.Solid,
                    CullMode = CullMode.None,
                    FrontCounterClockwise = true,
                    DepthClipEnable = true,
                },
                DepthStencilState = depthState,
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
            };

            renderPso = device.CreateGraphicsPipelineState(CreateRenderPsoDesc(reverseZWrite));
            renderPso.Name = "Fensalir.GroundCoverRenderPso";

            renderPrepassShadedPso = device.CreateGraphicsPipelineState(CreateRenderPsoDesc(reverseZReadOnly));
            renderPrepassShadedPso.Name = "Fensalir.GroundCoverRenderPrepassShadedPso";

            depthMaskPso = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = vs.ToArray(),
                PixelShader = depthMaskPs.ToArray(),
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = new RasterizerDescription
                {
                    FillMode = FillMode.Solid,
                    CullMode = CullMode.None,
                    FrontCounterClockwise = true,
                    DepthClipEnable = true,
                },
                DepthStencilState = reverseZWrite,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [],
                DepthStencilFormat = PbrMeshPass.DepthFormat,
                SampleDescription = new SampleDescription(1, 0),
            });
            depthMaskPso.Name = "Fensalir.GroundCoverDepthMaskPso";

            var argStride = (uint)Unsafe.SizeOf<GroundCoverIndirectCmdGpu>();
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
            commandSignature.Name = "Fensalir.GroundCoverCommandSignature";

            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);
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

            // Build procedural grass tussock (0), shrub (1), and scree rock (2) meshes
            var (gV, gI) = BuildTussockMesh();
            (meshVertexBuffers[0], meshVertexSrvs[0], meshIndexBuffers[0], meshIndexSrvs[0], meshIndexCounts[0]) =
                UploadMesh(device, gV, gI, "GroundCover.Tussock");

            var (sV, sI) = BuildShrubMesh();
            (meshVertexBuffers[1], meshVertexSrvs[1], meshIndexBuffers[1], meshIndexSrvs[1], meshIndexCounts[1]) =
                UploadMesh(device, sV, sI, "GroundCover.Shrub");

            var (rV, rI) = BuildScreeRockMesh();
            (meshVertexBuffers[2], meshVertexSrvs[2], meshIndexBuffers[2], meshIndexSrvs[2], meshIndexCounts[2]) =
                UploadMesh(device, rV, rI, "GroundCover.ScreeRock");

            // Indirect command buffer (3 commands: grass, shrub, scree) initialized with BaseInstance & index counts
            var initCmds = new GroundCoverIndirectCmdGpu[]
            {
                new()
                {
                    BaseInstance = GroundCoverLayout.Cmd0FirstInstance,
                    VertexCountPerInstance = meshIndexCounts[0],
                    InstanceCount = 0,
                    StartVertexLocation = 0,
                    StartInstanceLocation = 0,
                },
                new()
                {
                    BaseInstance = GroundCoverLayout.Cmd1FirstInstance,
                    VertexCountPerInstance = meshIndexCounts[1],
                    InstanceCount = 0,
                    StartVertexLocation = 0,
                    StartInstanceLocation = 0,
                },
                new()
                {
                    BaseInstance = GroundCoverLayout.Cmd2FirstInstance,
                    VertexCountPerInstance = meshIndexCounts[2],
                    InstanceCount = 0,
                    StartVertexLocation = 0,
                    StartInstanceLocation = 0,
                },
            };

            var argRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer((ulong)argStride * 3UL, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            indirectArgBuffer = new D3D12TrackedResource(argRes, ResourceStates.Common, "Fensalir.GroundCoverIndirectArgs");
            indirectArgUav = bindless.AllocateUav(argRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = 3, StructureByteStride = argStride },
            });

            // Initialize the static fields of the 3 commands using a temporary upload copy on first cull
            initArgUpload = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer((ulong)argStride * 3UL),
                ResourceStates.GenericRead);
            initArgUpload.Name = "Fensalir.GroundCoverInitArgsUpload";
            var mappedInit = initArgUpload.Map<GroundCoverIndirectCmdGpu>(0, 3);
            initCmds.AsSpan().CopyTo(mappedInit);
            initArgUpload.Unmap(0, null);

            // Instance buffer (up to 139,264 x 32 B = ~4.45 MB)
            var instStride = (uint)Unsafe.SizeOf<GroundCoverInstanceGpu>();
            var instRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Buffer((ulong)instStride * GroundCoverLayout.MaxVisibleInstances, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            instanceBuffer = new D3D12TrackedResource(instRes, ResourceStates.Common, "Fensalir.GroundCoverInstances");
            instanceSrv = bindless.AllocateSrv(instRes, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = GroundCoverLayout.MaxVisibleInstances, StructureByteStride = instStride },
            });
            instanceUav = bindless.AllocateUav(instRes, null, new UnorderedAccessViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = UnorderedAccessViewDimension.Buffer,
                Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = GroundCoverLayout.MaxVisibleInstances, StructureByteStride = instStride },
            });

            for (var i = 0; i < frameCount; i++)
            {
                (frameBuffers[i], frameSrvs[i]) = CreateUploadStructBuffer<GroundCoverFrameGpu>(
                    device, 1, $"Fensalir.GroundCoverFrame[{i}]");
                for (var s = 0; s < StagesPerFrame; s++)
                {
                    var idx = i * StagesPerFrame + s;
                    (pushBuffers[idx], pushSrvs[idx]) = CreateUploadStructBuffer<GroundCoverCullPushGpu>(
                        device, 1, $"Fensalir.GroundCoverPush[{i},{s}]");
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private ID3D12Resource? initArgUpload;
    private bool argsInitialized;

    public static void ExtractFrustumPlanes(Matrix4x4 viewProj, out Vector4 p0, out Vector4 p1, out Vector4 p2, out Vector4 p3, out Vector4 p4, out Vector4 p5)
    {
        // Row-vector clip space: clip = pos * viewProj; Reverse-Z [0, 1]
        var r0 = new Vector4(viewProj.M11, viewProj.M21, viewProj.M31, viewProj.M41);
        var r1 = new Vector4(viewProj.M12, viewProj.M22, viewProj.M32, viewProj.M42);
        var r2 = new Vector4(viewProj.M13, viewProj.M23, viewProj.M33, viewProj.M43);
        var r3 = new Vector4(viewProj.M14, viewProj.M24, viewProj.M34, viewProj.M44);

        p0 = NormalizePlane(r3 + r0); // Left
        p1 = NormalizePlane(r3 - r0); // Right
        p2 = NormalizePlane(r3 + r1); // Bottom
        p3 = NormalizePlane(r3 - r1); // Top
        p4 = NormalizePlane(r3 - r2); // Near (Reverse-Z: z <= w)
        p5 = NormalizePlane(r2);      // Far  (Reverse-Z: z >= 0)
    }

    private static Vector4 NormalizePlane(Vector4 p)
    {
        var len = MathF.Sqrt(p.X * p.X + p.Y * p.Y + p.Z * p.Z);
        return len > 1e-6f ? p / len : p;
    }

    public void RecordCull(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        in GroundCoverFrameGpu frame,
        float ring1Radius = 60f,
        float ring1Spacing = 1.25f,
        float ring2Radius = 110f,
        float ring2Spacing = 4.0f,
        float densityKeep = 1.0f,
        bool restoreToCommon = false,
        float ring3MinRadius = 540f,
        float ring3MaxRadius = 1350f,
        float ring3Spacing = 5.5f)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        if (!argsInitialized && initArgUpload is not null)
        {
            indirectArgBuffer!.Transition(commandList, ResourceStates.CopyDest);
            commandList.CopyBufferRegion(indirectArgBuffer.Resource, 0, initArgUpload, 0, (ulong)Unsafe.SizeOf<GroundCoverIndirectCmdGpu>() * 3UL);
            argsInitialized = true;
        }

        WriteUpload(frameBuffers[frameSlotIndex]!, frame);

        indirectArgBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);
        instanceBuffer!.Transition(commandList, ResourceStates.UnorderedAccess);

        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(cullPso!);

        var camXz = new Vector2(frame.CamPosTime.X, frame.CamPosTime.Z);

        // Stage 0: Reset counters
        DispatchStage(commandList, frameSlotIndex, 0, new GroundCoverCullPushGpu
        {
            Stage = 0,
            RingId = 0,
            GridSide = 1,
        }, 1u);
        commandList.ResourceBarrierUnorderedAccessView(indirectArgBuffer.Resource);

        // Stage 1: Ring 1 (Grass tussocks + scree rocks)
        var side1 = (uint)Math.Clamp((int)MathF.Ceiling(ring1Radius * 2f / MathF.Max(0.4f, ring1Spacing)), 4, 160);
        var snap1 = new Vector2(MathF.Floor(camXz.X / ring1Spacing) * ring1Spacing, MathF.Floor(camXz.Y / ring1Spacing) * ring1Spacing);
        DispatchStage(commandList, frameSlotIndex, 1, new GroundCoverCullPushGpu
        {
            RingBounds = new Vector4(snap1.X, snap1.Y, ring1Spacing, 0f),
            RingExtents = new Vector4(ring1Radius, 1.0f, densityKeep, 1.4f),
            Stage = 1,
            RingId = 0,
            GridSide = side1,
        }, (side1 * side1 + 63u) / 64u);

        // Stage 1: Ring 2 (Shrubs)
        var side2 = (uint)Math.Clamp((int)MathF.Ceiling(ring2Radius * 2f / MathF.Max(1.0f, ring2Spacing)), 4, 128);
        var snap2 = new Vector2(MathF.Floor(camXz.X / ring2Spacing) * ring2Spacing, MathF.Floor(camXz.Y / ring2Spacing) * ring2Spacing);
        DispatchStage(commandList, frameSlotIndex, 2, new GroundCoverCullPushGpu
        {
            RingBounds = new Vector4(snap2.X, snap2.Y, ring2Spacing, 4f),
            RingExtents = new Vector4(ring2Radius, 1.15f, densityKeep, 2.2f),
            Stage = 1,
            RingId = 1,
            GridSide = side2,
        }, (side2 * side2 + 63u) / 64u);

        // Stage 1: Ring 3 (Far shrubs, 540..1350 m default)
        if (ring3MaxRadius > ring3MinRadius)
        {
            var side3 = (uint)Math.Clamp((int)MathF.Ceiling(ring3MaxRadius * 2f / MathF.Max(2.0f, ring3Spacing)), 4, 256);
            var snap3 = new Vector2(MathF.Floor(camXz.X / ring3Spacing) * ring3Spacing, MathF.Floor(camXz.Y / ring3Spacing) * ring3Spacing);
            DispatchStage(commandList, frameSlotIndex, 3, new GroundCoverCullPushGpu
            {
                RingBounds = new Vector4(snap3.X, snap3.Y, ring3Spacing, ring3MinRadius),
                RingExtents = new Vector4(ring3MaxRadius, 1.25f, densityKeep, 3.0f),
                Stage = 1,
                RingId = 2,
                GridSide = side3,
            }, (side3 * side3 + 63u) / 64u);
        }

        commandList.ResourceBarrierUnorderedAccessView(indirectArgBuffer.Resource);
        commandList.ResourceBarrierUnorderedAccessView(instanceBuffer.Resource);

        // Stage 2: Clamp counters to ring capacity
        DispatchStage(commandList, frameSlotIndex, 4, new GroundCoverCullPushGpu
        {
            Stage = 2,
            RingId = 0,
            GridSide = 1,
        }, 1u);
        commandList.ResourceBarrierUnorderedAccessView(indirectArgBuffer.Resource);

        if (restoreToCommon)
        {
            indirectArgBuffer.Transition(commandList, ResourceStates.Common);
            instanceBuffer.Transition(commandList, ResourceStates.Common);
        }
        else
        {
            indirectArgBuffer.Transition(commandList, ResourceStates.IndirectArgument);
            instanceBuffer.Transition(commandList, ResourceStates.AllShaderResource);
        }
    }

    private void DispatchStage(ID3D12GraphicsCommandList cmd, int frameSlotIndex, int stageIdx, in GroundCoverCullPushGpu push, uint groupsX)
    {
        var idx = frameSlotIndex * StagesPerFrame + stageIdx;
        WriteUpload(pushBuffers[idx]!, push);
        var rc = new CullRootConstants
        {
            FrameSrv = frameSrvs[frameSlotIndex].Index,
            PushSrv = pushSrvs[idx].Index,
            IndirectCmdUav = indirectArgUav.Index,
            InstanceUav = instanceUav.Index,
            LinearClampSampler = linearClampSampler.Index,
        };
        cmd.SetComputeRoot32BitConstants(0, 5, &rc, 0);
        cmd.Dispatch(groupsX, 1, 1);
    }

    public void RecordDepthPrepass(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        PbrMeshPass pbrPass)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        indirectArgBuffer!.Transition(commandList, ResourceStates.IndirectArgument);
        instanceBuffer!.Transition(commandList, ResourceStates.AllShaderResource);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthWrite);

        commandList.OMSetRenderTargets([], pbrPass.DepthDsv);
        commandList.RSSetViewport(new Viewport(0, 0, pbrPass.Width, pbrPass.Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(depthMaskPso!);

        ExecuteAllRings(commandList, frameSlotIndex, pbrPass);
    }

    public void Record(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        bool useDepthPrepassReadOnly = false)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        indirectArgBuffer!.Transition(commandList, ResourceStates.IndirectArgument);
        instanceBuffer!.Transition(commandList, ResourceStates.AllShaderResource);

        pbrPass.HdrColor.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.VelocityTarget.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.NormalRoughnessTarget.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.AlbedoMetallicTarget.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(commandList, useDepthPrepassReadOnly ? ResourceStates.DepthRead : ResourceStates.DepthWrite);

        var rtvs = new[]
        {
            pbrPass.HdrRtv,
            pbrPass.VelocityRtv,
            pbrPass.NormalRoughnessRtv,
            pbrPass.AlbedoMetallicRtv,
        };
        var dsv = useDepthPrepassReadOnly ? pbrPass.DepthReadOnlyDsv : pbrPass.DepthDsv;
        commandList.OMSetRenderTargets(rtvs, dsv);
        commandList.RSSetViewport(new Viewport(0, 0, pbrPass.Width, pbrPass.Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(useDepthPrepassReadOnly ? renderPrepassShadedPso! : renderPso!);

        ExecuteAllRings(commandList, frameSlotIndex, pbrPass);
    }

    private void ExecuteAllRings(ID3D12GraphicsCommandList commandList, int frameSlotIndex, PbrMeshPass pbrPass)
    {
        var argStride = (ulong)Unsafe.SizeOf<GroundCoverIndirectCmdGpu>();
        for (var ring = 0; ring < 3; ring++)
        {
            var rc = new RenderRootConstants
            {
                FrameCameraSrv = pbrPass.GetFrameCameraSrv(frameSlotIndex).Index,
                FrameLightingSrv = pbrPass.GetFrameLightingSrv(frameSlotIndex).Index,
                GroundCoverFrameSrv = frameSrvs[frameSlotIndex].Index,
                InstanceSrv = instanceSrv.Index,
                VertexSrv = meshVertexSrvs[ring].Index,
                IndexSrv = meshIndexSrvs[ring].Index,
                LinearClampSampler = linearClampSampler.Index,
                AnisoWrapSampler = anisoWrapSampler.Index,
                BaseInstance = ring == 0
                    ? GroundCoverLayout.Cmd0FirstInstance
                    : (ring == 1 ? GroundCoverLayout.Cmd1FirstInstance : GroundCoverLayout.Cmd2FirstInstance),
            };
            commandList.SetGraphicsRoot32BitConstants(0, 9, &rc, 0);
            commandList.ExecuteIndirect(commandSignature!, 1u, indirectArgBuffer!.Resource, (ulong)ring * argStride, null, 0);
        }
    }

    private static (GroundCoverVertexGpu[], uint[]) BuildTussockMesh()
    {
        // 3 crossed arched grass ribbon cards (each 2 segments tall for smooth wind curvature)
        var verts = new List<GroundCoverVertexGpu>();
        var indices = new List<uint>();
        const int cards = 3;
        for (var c = 0; c < cards; c++)
        {
            var angle = c * MathF.PI / cards;
            var ca = MathF.Cos(angle);
            var sa = MathF.Sin(angle);
            var right = new Vector3(ca, 0f, sa);
            var normal = Vector3.Normalize(new Vector3(-sa, 0.45f, ca));
            var phase = c / (float)cards;
            var baseV = (uint)verts.Count;

            float[] heights = [0f, 0.34f, 0.68f];
            float[] widths = [0.36f, 0.32f, 0.16f];
            float[] lean = [0f, 0.04f, 0.11f];

            for (var s = 0; s < 3; s++)
            {
                var tip = s * 0.5f;
                var y = heights[s];
                var hw = widths[s];
                var outOff = new Vector3(-sa, 0f, ca) * lean[s];

                verts.Add(new GroundCoverVertexGpu
                {
                    Position = -right * hw + new Vector3(0f, y, 0f) + outOff,
                    Tip = tip,
                    Normal = normal,
                    CardPhase = phase,
                    Uv = new Vector2(0f, 1f - tip),
                });
                verts.Add(new GroundCoverVertexGpu
                {
                    Position = right * hw + new Vector3(0f, y, 0f) + outOff,
                    Tip = tip,
                    Normal = normal,
                    CardPhase = phase,
                    Uv = new Vector2(1f, 1f - tip),
                });
            }

            for (uint s = 0; s < 2; s++)
            {
                var r0 = baseV + s * 2;
                var r1 = r0 + 2;
                indices.Add(r0); indices.Add(r0 + 1); indices.Add(r1);
                indices.Add(r0 + 1); indices.Add(r1 + 1); indices.Add(r1);
            }
        }
        return (verts.ToArray(), indices.ToArray());
    }

    private static (GroundCoverVertexGpu[], uint[]) BuildShrubMesh()
    {
        // 4 crossed tilted foliage cards forming a rounded Alpine woody shrub cushion
        var verts = new List<GroundCoverVertexGpu>();
        var indices = new List<uint>();
        const int cards = 4;
        for (var c = 0; c < cards; c++)
        {
            var angle = c * MathF.PI / cards + 0.25f;
            var ca = MathF.Cos(angle);
            var sa = MathF.Sin(angle);
            var right = new Vector3(ca, 0f, sa);
            var normal = Vector3.Normalize(new Vector3(-sa, 0.55f, ca));
            var phase = c / (float)cards;
            var baseV = (uint)verts.Count;
            const float hw = 0.72f;
            const float h = 1.25f;

            verts.Add(new GroundCoverVertexGpu { Position = -right * hw, Tip = 0f, Normal = normal, CardPhase = phase, Uv = new Vector2(0f, 1f) });
            verts.Add(new GroundCoverVertexGpu { Position = right * hw, Tip = 0f, Normal = normal, CardPhase = phase, Uv = new Vector2(1f, 1f) });
            verts.Add(new GroundCoverVertexGpu { Position = -right * hw + new Vector3(0f, h, 0f), Tip = 1f, Normal = normal, CardPhase = phase, Uv = new Vector2(0f, 0f) });
            verts.Add(new GroundCoverVertexGpu { Position = right * hw + new Vector3(0f, h, 0f), Tip = 1f, Normal = normal, CardPhase = phase, Uv = new Vector2(1f, 0f) });

            indices.Add(baseV); indices.Add(baseV + 1); indices.Add(baseV + 2);
            indices.Add(baseV + 1); indices.Add(baseV + 3); indices.Add(baseV + 2);
        }
        return (verts.ToArray(), indices.ToArray());
    }

    private static (GroundCoverVertexGpu[], uint[]) BuildScreeRockMesh()
    {
        // Faceted angular octahedral limestone/ironstone scree chunk
        var p = new[]
        {
            new Vector3(0f, 0.42f, 0f),      // top
            new Vector3(0.46f, 0.04f, 0f),   // +X
            new Vector3(0f, 0.06f, 0.38f),   // +Z
            new Vector3(-0.42f, 0.02f, 0f),  // -X
            new Vector3(0f, 0.05f, -0.44f),  // -Z
            new Vector3(0f, -0.22f, 0f),     // bottom
        };
        int[] tris =
        [
            0, 1, 2, 0, 2, 3, 0, 3, 4, 0, 4, 1,
            5, 2, 1, 5, 3, 2, 5, 4, 3, 5, 1, 4,
        ];
        var verts = new List<GroundCoverVertexGpu>(tris.Length);
        var indices = new uint[tris.Length];
        for (var t = 0; t < tris.Length; t += 3)
        {
            var a = p[tris[t]];
            var b = p[tris[t + 1]];
            var c = p[tris[t + 2]];
            var n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            for (var k = 0; k < 3; k++)
            {
                var pos = p[tris[t + k]];
                verts.Add(new GroundCoverVertexGpu
                {
                    Position = pos,
                    Tip = Math.Clamp((pos.Y + 0.22f) / 0.64f, 0f, 1f),
                    Normal = n,
                    CardPhase = 0f,
                    Uv = new Vector2(pos.X + 0.5f, pos.Z + 0.5f),
                });
                indices[t + k] = (uint)(t + k);
            }
        }
        return (verts.ToArray(), indices);
    }

    private (D3D12TrackedResource, BindlessSrv, D3D12TrackedResource, BindlessSrv, uint) UploadMesh(
        ID3D12Device device, GroundCoverVertexGpu[] verts, uint[] indices, string name)
    {
        var vStride = (uint)Unsafe.SizeOf<GroundCoverVertexGpu>();
        var vRes = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer((ulong)vStride * (ulong)verts.Length),
            ResourceStates.GenericRead);
        WriteUploadSpan(vRes, verts.AsSpan());
        var vTracked = new D3D12TrackedResource(vRes, ResourceStates.GenericRead, $"Fensalir.{name}.Verts");
        var vSrv = bindless.AllocateSrv(vRes, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = (uint)verts.Length, StructureByteStride = vStride },
        });

        var iRes = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(4UL * (ulong)indices.Length),
            ResourceStates.GenericRead);
        WriteUploadSpan(iRes, indices.AsSpan());
        var iTracked = new D3D12TrackedResource(iRes, ResourceStates.GenericRead, $"Fensalir.{name}.Indices");
        var iSrv = bindless.AllocateSrv(iRes, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = (uint)indices.Length, StructureByteStride = 4u },
        });

        return (vTracked, vSrv, iTracked, iSrv, (uint)indices.Length);
    }

    private (ID3D12Resource, BindlessSrv) CreateUploadStructBuffer<T>(ID3D12Device device, uint count, string name) where T : unmanaged
    {
        var stride = (ulong)Unsafe.SizeOf<T>();
        var buf = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(stride * count),
            ResourceStates.GenericRead);
        buf.Name = name;
        var srv = bindless.AllocateSrv(buf, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = count, StructureByteStride = (uint)stride },
        });
        return (buf, srv);
    }

    private static void WriteUpload<T>(ID3D12Resource buffer, in T value) where T : unmanaged
    {
        var mapped = buffer.Map<T>(0, 1);
        mapped[0] = value;
        buffer.Unmap(0, null);
    }

    private static void WriteUploadSpan<T>(ID3D12Resource buffer, ReadOnlySpan<T> values) where T : unmanaged
    {
        var mapped = buffer.Map<T>(0, values.Length);
        values.CopyTo(mapped);
        buffer.Unmap(0, null);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        ReleaseUav(indirectArgUav);
        ReleaseSrv(instanceSrv);
        ReleaseUav(instanceUav);
        for (var i = 0; i < 3; i++)
        {
            ReleaseSrv(meshVertexSrvs[i]);
            meshVertexSrvs[i] = BindlessSrv.Invalid;
            ReleaseSrv(meshIndexSrvs[i]);
            meshIndexSrvs[i] = BindlessSrv.Invalid;
            meshVertexBuffers[i]?.Dispose();
            meshVertexBuffers[i] = null;
            meshIndexBuffers[i]?.Dispose();
            meshIndexBuffers[i] = null;
        }
        ReleaseSampler(linearClampSampler);
        ReleaseSampler(anisoWrapSampler);
        linearClampSampler = BindlessSampler.Invalid;
        anisoWrapSampler = BindlessSampler.Invalid;

        for (var i = 0; i < frameBuffers.Length; i++)
        {
            ReleaseSrv(frameSrvs[i]);
            frameSrvs[i] = BindlessSrv.Invalid;
            frameBuffers[i]?.Dispose();
            frameBuffers[i] = null;
        }
        for (var i = 0; i < pushBuffers.Length; i++)
        {
            ReleaseSrv(pushSrvs[i]);
            pushSrvs[i] = BindlessSrv.Invalid;
            pushBuffers[i]?.Dispose();
            pushBuffers[i] = null;
        }

        initArgUpload?.Dispose();
        initArgUpload = null;
        indirectArgBuffer?.Dispose();
        instanceBuffer?.Dispose();

        cullPso?.Dispose();
        depthMaskPso?.Dispose();
        renderPso?.Dispose();
        renderPrepassShadedPso?.Dispose();
        commandSignature?.Dispose();
    }

    private void ReleaseSrv(BindlessSrv srv) { if (srv.IsValid) bindless.Free(srv); }
    private void ReleaseUav(BindlessUav uav) { if (uav.IsValid) bindless.Free(uav); }
    private void ReleaseSampler(BindlessSampler s) { if (s.IsValid) bindless.Free(s); }

    [StructLayout(LayoutKind.Sequential)]
    private struct CullRootConstants
    {
        public uint FrameSrv;
        public uint PushSrv;
        public uint IndirectCmdUav;
        public uint InstanceUav;
        public uint LinearClampSampler;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenderRootConstants
    {
        public uint FrameCameraSrv;
        public uint FrameLightingSrv;
        public uint GroundCoverFrameSrv;
        public uint InstanceSrv;
        public uint VertexSrv;
        public uint IndexSrv;
        public uint LinearClampSampler;
        public uint AnisoWrapSampler;
        public uint BaseInstance;
    }
}
