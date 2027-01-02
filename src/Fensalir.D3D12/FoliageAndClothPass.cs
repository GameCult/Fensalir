using System.Numerics;
using System.Runtime.CompilerServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.D3D12;

/// <summary>
/// Renders verbatim Rust to Dust tree bark (<c>tree_bark.gdshader</c>), animated tree leaves
/// (<c>tree_leaves.gdshader</c>), 6×6 hemi-octahedral tree impostors (<c>tree_impostor.gdshader</c>),
/// and procedural Valais/Sion cloth flags (<c>flag_cloth.gdshader</c>) into Fensalir v2's 4-RT
/// G-Buffer MRT with exact wind/cloth previous-frame motion vectors in <c>SV_Target1</c>.
/// </summary>
public sealed unsafe class FoliageAndClothPass : IDisposable
{
    public const int MaxBatchesPerCategoryPerFrame = 32;
    private const int DefaultMaxInstancesPerCategory = 256;
    private const int BarkSlot = 0;
    private const int LeavesSlot = 1;
    private const int ImpostorSlot = 2;
    private const int FlagSlot = 3;
    private const int CategoryCount = 4;

    private readonly ID3D12Device device;
    private readonly BindlessHeap bindless;
    private readonly int frameCount;

    private readonly ID3D12PipelineState? barkPso;
    private readonly ID3D12PipelineState? barkCwPso;
    private readonly ID3D12PipelineState? barkPrepassShadedPso;
    private readonly ID3D12PipelineState? barkPrepassShadedCwPso;
    private readonly ID3D12PipelineState? barkDepthPso;
    private readonly ID3D12PipelineState? barkDepthCwPso;

    private readonly ID3D12PipelineState? leavesPso;
    private readonly ID3D12PipelineState? leavesPrepassShadedPso;
    private readonly ID3D12PipelineState? leavesDepthMaskPso;

    private readonly ID3D12PipelineState? impostorPso;
    private readonly ID3D12PipelineState? impostorPrepassShadedPso;
    private readonly ID3D12PipelineState? impostorDepthMaskPso;

    private readonly ID3D12PipelineState? flagPso;
    private readonly ID3D12PipelineState? flagPrepassShadedPso;
    private readonly ID3D12PipelineState? flagDepthPso;

    private BindlessSampler linearClampSampler = BindlessSampler.Invalid;
    private BindlessSampler linearWrapSampler = BindlessSampler.Invalid;

    // Default procedural textures
    private readonly ID3D12Resource? barkAlbedoTex;
    private BindlessSrv barkAlbedoSrv = BindlessSrv.Invalid;
    private readonly ID3D12Resource? barkNormalTex;
    private BindlessSrv barkNormalSrv = BindlessSrv.Invalid;
    private readonly ID3D12Resource? leafAlbedoTex;
    private BindlessSrv leafAlbedoSrv = BindlessSrv.Invalid;
    private readonly ID3D12Resource? impostorAlbedoTex;
    private BindlessSrv impostorAlbedoSrv = BindlessSrv.Invalid;
    private readonly ID3D12Resource? impostorNormalTex;
    private BindlessSrv impostorNormalSrv = BindlessSrv.Invalid;

    // Per-frame upload buffers for params & instances per category
    private readonly ID3D12Resource?[] paramBuffers;
    private readonly BindlessSrv[] paramSrvs;
    private readonly ID3D12Resource?[] instanceBuffers;
    private readonly BindlessSrv[] instanceSrvs;
    private readonly int[] paramCursors;
    private readonly int[] instanceCursors;
    private readonly FoliageBatchSlice[] lastSlices;
    private readonly bool[] barkInstanceMirrored;

    private readonly List<FoliageMeshHandle> ownedMeshes = [];
    private bool disposed;

    public BindlessSrv DefaultBarkAlbedoSrv => barkAlbedoSrv;
    public BindlessSrv DefaultBarkNormalSrv => barkNormalSrv;
    public BindlessSrv DefaultLeafAlbedoSrv => leafAlbedoSrv;
    public BindlessSrv DefaultImpostorAlbedoSrv => impostorAlbedoSrv;
    public BindlessSrv DefaultImpostorNormalSrv => impostorNormalSrv;

    public FoliageAndClothPass(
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

        device = fensalirDevice.Device;
        this.frameCount = frameCount;

        paramBuffers = new ID3D12Resource?[frameCount * CategoryCount];
        paramSrvs = new BindlessSrv[frameCount * CategoryCount];
        instanceBuffers = new ID3D12Resource?[frameCount * CategoryCount];
        instanceSrvs = new BindlessSrv[frameCount * CategoryCount];
        paramCursors = new int[frameCount * CategoryCount];
        instanceCursors = new int[frameCount * CategoryCount];
        lastSlices = new FoliageBatchSlice[frameCount * CategoryCount];
        barkInstanceMirrored = new bool[frameCount * DefaultMaxInstancesPerCategory];
        Array.Fill(paramSrvs, BindlessSrv.Invalid);
        Array.Fill(instanceSrvs, BindlessSrv.Invalid);

        try
        {
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var barkVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "TreeBark.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile).ToArray();
            var barkPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "TreeBark.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile).ToArray();

            var leavesVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "TreeLeaves.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile).ToArray();
            var leavesPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "TreeLeaves.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile).ToArray();
            var leavesDepthPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "TreeLeaves.ps.hlsl"), "DepthMaskMain", DxcShaderCompiler.DefaultPixelProfile).ToArray();

            var impVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "TreeImpostor.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile).ToArray();
            var impPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "TreeImpostor.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile).ToArray();
            var impDepthPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "TreeImpostor.ps.hlsl"), "DepthMaskMain", DxcShaderCompiler.DefaultPixelProfile).ToArray();

            var flagVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "FlagCloth.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile).ToArray();
            var flagPs = compiler.LoadOrCompile(Path.Combine(shaderDir, "FlagCloth.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile).ToArray();

            // Fresh GraphicsPipelineStateDescription per PSO (never alias!)
            barkPso = CreateMrtPso(barkVs, barkPs, CullMode.Back, writeDepth: true, "Fensalir.TreeBarkPso", frontCounterClockwise: true);
            barkCwPso = CreateMrtPso(barkVs, barkPs, CullMode.Back, writeDepth: true, "Fensalir.TreeBarkCwPso", frontCounterClockwise: false);
            barkPrepassShadedPso = CreateMrtPso(barkVs, barkPs, CullMode.Back, writeDepth: false, "Fensalir.TreeBarkPrepassShadedPso", frontCounterClockwise: true);
            barkPrepassShadedCwPso = CreateMrtPso(barkVs, barkPs, CullMode.Back, writeDepth: false, "Fensalir.TreeBarkPrepassShadedCwPso", frontCounterClockwise: false);
            barkDepthPso = CreateDepthPso(barkVs, null, CullMode.Back, "Fensalir.TreeBarkDepthPso", frontCounterClockwise: true);
            barkDepthCwPso = CreateDepthPso(barkVs, null, CullMode.Back, "Fensalir.TreeBarkDepthCwPso", frontCounterClockwise: false);

            leavesPso = CreateMrtPso(leavesVs, leavesPs, CullMode.None, writeDepth: true, "Fensalir.TreeLeavesPso");
            leavesPrepassShadedPso = CreateMrtPso(leavesVs, leavesPs, CullMode.None, writeDepth: false, "Fensalir.TreeLeavesPrepassShadedPso");
            leavesDepthMaskPso = CreateDepthPso(leavesVs, leavesDepthPs, CullMode.None, "Fensalir.TreeLeavesDepthMaskPso");

            impostorPso = CreateMrtPso(impVs, impPs, CullMode.None, writeDepth: true, "Fensalir.TreeImpostorPso");
            impostorPrepassShadedPso = CreateMrtPso(impVs, impPs, CullMode.None, writeDepth: false, "Fensalir.TreeImpostorPrepassShadedPso");
            impostorDepthMaskPso = CreateDepthPso(impVs, impDepthPs, CullMode.None, "Fensalir.TreeImpostorDepthMaskPso");

            flagPso = CreateMrtPso(flagVs, flagPs, CullMode.None, writeDepth: true, "Fensalir.FlagClothPso");
            flagPrepassShadedPso = CreateMrtPso(flagVs, flagPs, CullMode.None, writeDepth: false, "Fensalir.FlagClothPrepassShadedPso");
            flagDepthPso = CreateDepthPso(flagVs, null, CullMode.None, "Fensalir.FlagClothDepthPso");

            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);
            linearWrapSampler = bindless.AllocateSampler(SamplerDescription.LinearWrap);

            // Upload per-frame param and instance buffers
            for (var f = 0; f < frameCount; f++)
            {
                for (var c = 0; c < CategoryCount; c++)
                {
                    var idx = f * CategoryCount + c;
                    (paramBuffers[idx], paramSrvs[idx]) = CreateUploadBuffer<FoliageParamsGpu>(MaxBatchesPerCategoryPerFrame, $"Fensalir.FoliageParams[{f},{c}]");
                    (instanceBuffers[idx], instanceSrvs[idx]) = CreateUploadBuffer<FoliageInstanceGpu>(DefaultMaxInstancesPerCategory, $"Fensalir.FoliageInst[{f},{c}]");
                }
            }

            // Build & upload default procedural textures
            var (barkAlbData, barkNrmData) = GenerateProceduralBarkTextures(256);
            (barkAlbedoTex, barkAlbedoSrv) = UploadTexture2DRgba8(fensalirDevice, 256, 256, barkAlbData, srgb: true, "Fensalir.BarkAlbedo");
            (barkNormalTex, barkNormalSrv) = UploadTexture2DRgba8(fensalirDevice, 256, 256, barkNrmData, srgb: false, "Fensalir.BarkNormal");

            var leafData = GenerateProceduralLeafTexture(256);
            (leafAlbedoTex, leafAlbedoSrv) = UploadTexture2DRgba8(fensalirDevice, 256, 256, leafData, srgb: true, "Fensalir.LeafAlbedo");

            var (impAlbData, impNrmData) = GenerateProceduralImpostorAtlas(6, 64);
            (impostorAlbedoTex, impostorAlbedoSrv) = UploadTexture2DRgba8(fensalirDevice, 6 * 64, 6 * 64, impAlbData, srgb: true, "Fensalir.ImpostorAlbedo");
            (impostorNormalTex, impostorNormalSrv) = UploadTexture2DRgba8(fensalirDevice, 6 * 64, 6 * 64, impNrmData, srgb: false, "Fensalir.ImpostorNormal");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public FoliageMeshHandle UploadMesh(ReadOnlySpan<FoliageVertexGpu> vertices, ReadOnlySpan<uint> indices, string debugName = "FoliageMesh")
    {
        if (vertices.Length == 0)
        {
            throw new ArgumentException("Vertex span must not be empty.", nameof(vertices));
        }
        if (indices.Length == 0)
        {
            throw new ArgumentException("Index span must not be empty.", nameof(indices));
        }

        var vStride = (uint)Unsafe.SizeOf<FoliageVertexGpu>();
        var vbBytes = (ulong)vertices.Length * vStride;
        var vb = device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(vbBytes), ResourceStates.GenericRead);
        vb.Name = $"{debugName}.VB";
        var vMap = vb.Map<FoliageVertexGpu>(0, vertices.Length);
        vertices.CopyTo(vMap);
        vb.Unmap(0, null);
        var vSrv = bindless.AllocateSrv(vb, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = (uint)vertices.Length, StructureByteStride = vStride },
        });

        var ibBytes = (ulong)indices.Length * sizeof(uint);
        var ib = device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(ibBytes), ResourceStates.GenericRead);
        ib.Name = $"{debugName}.IB";
        var iMap = ib.Map<uint>(0, indices.Length);
        indices.CopyTo(iMap);
        ib.Unmap(0, null);
        var iSrv = bindless.AllocateSrv(ib, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = (uint)indices.Length, StructureByteStride = sizeof(uint) },
        });

        var handle = new FoliageMeshHandle(bindless, vb, vSrv, ib, iSrv, (uint)indices.Length);
        ownedMeshes.Add(handle);
        return handle;
    }

    /// <summary>
    /// Resets per-category append cursors for <paramref name="frameSlotIndex"/> so multiple
    /// <c>Update*</c> + <c>Record*</c> batches can be issued in the same frame slot without aliasing.
    /// </summary>
    public void BeginFrame(int frameSlotIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var baseIdx = frameSlotIndex * CategoryCount;
        for (var c = 0; c < CategoryCount; c++)
        {
            paramCursors[baseIdx + c] = 0;
            instanceCursors[baseIdx + c] = 0;
            lastSlices[baseIdx + c] = default;
        }
    }

    public FoliageBatchSlice UpdateBark(int frameSlotIndex, in FoliageParamsGpu paramsData, ReadOnlySpan<FoliageInstanceGpu> instances)
        => UploadCategory(frameSlotIndex, BarkSlot, in paramsData, instances);

    public FoliageBatchSlice UpdateLeaves(int frameSlotIndex, in FoliageParamsGpu paramsData, ReadOnlySpan<FoliageInstanceGpu> instances)
        => UploadCategory(frameSlotIndex, LeavesSlot, in paramsData, instances);

    public FoliageBatchSlice UpdateImpostors(int frameSlotIndex, in FoliageParamsGpu paramsData, ReadOnlySpan<FoliageInstanceGpu> instances)
        => UploadCategory(frameSlotIndex, ImpostorSlot, in paramsData, instances);

    public FoliageBatchSlice UpdateFlags(int frameSlotIndex, in FoliageParamsGpu paramsData, ReadOnlySpan<FoliageInstanceGpu> instances)
        => UploadCategory(frameSlotIndex, FlagSlot, in paramsData, instances);

    public void RecordDepthPrepass(
        ID3D12GraphicsCommandList cmd,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        FoliageMeshHandle? barkMesh, uint barkCount,
        FoliageMeshHandle? leafMesh, uint leafCount,
        FoliageMeshHandle? impostorMesh, uint impostorCount,
        FoliageMeshHandle? flagMesh, uint flagCount)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(pbrPass);

        pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
        cmd.OMSetRenderTargets([], pbrPass.DepthDsv);
        cmd.RSSetViewport(new Viewport(0, 0, pbrPass.Width, pbrPass.Height, 0f, 1f));
        cmd.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        cmd.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        bindless.Bind(cmd);
        cmd.SetGraphicsRootSignature(bindless.RootSignature);

        if (barkMesh is not null && barkCount > 0)
            DrawBarkCategory(cmd, frameSlotIndex, pbrPass, barkDepthPso!, barkDepthCwPso!, barkMesh, ResolveSlice(frameSlotIndex, BarkSlot, barkCount));
        if (leafMesh is not null && leafCount > 0)
            DrawCategory(cmd, frameSlotIndex, pbrPass, LeavesSlot, leavesDepthMaskPso!, leafMesh, ResolveSlice(frameSlotIndex, LeavesSlot, leafCount), leafAlbedoSrv, BindlessSrv.Invalid);
        if (impostorMesh is not null && impostorCount > 0)
            DrawCategory(cmd, frameSlotIndex, pbrPass, ImpostorSlot, impostorDepthMaskPso!, impostorMesh, ResolveSlice(frameSlotIndex, ImpostorSlot, impostorCount), impostorAlbedoSrv, impostorNormalSrv);
        if (flagMesh is not null && flagCount > 0)
            DrawCategory(cmd, frameSlotIndex, pbrPass, FlagSlot, flagDepthPso!, flagMesh, ResolveSlice(frameSlotIndex, FlagSlot, flagCount), BindlessSrv.Invalid, BindlessSrv.Invalid);
    }

    public void RecordMainPass(
        ID3D12GraphicsCommandList cmd,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        FoliageMeshHandle? barkMesh, uint barkCount,
        FoliageMeshHandle? leafMesh, uint leafCount,
        FoliageMeshHandle? impostorMesh, uint impostorCount,
        FoliageMeshHandle? flagMesh, uint flagCount,
        bool useDepthPrepassReadOnly = false)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(pbrPass);

        pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
        pbrPass.VelocityTarget.Transition(cmd, ResourceStates.RenderTarget);
        pbrPass.NormalRoughnessTarget.Transition(cmd, ResourceStates.RenderTarget);
        pbrPass.AlbedoMetallicTarget.Transition(cmd, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(cmd, useDepthPrepassReadOnly ? ResourceStates.DepthRead : ResourceStates.DepthWrite);

        var rtvs = new[] { pbrPass.HdrRtv, pbrPass.VelocityRtv, pbrPass.NormalRoughnessRtv, pbrPass.AlbedoMetallicRtv };
        var dsv = useDepthPrepassReadOnly ? pbrPass.DepthReadOnlyDsv : pbrPass.DepthDsv;
        cmd.OMSetRenderTargets(rtvs, dsv);
        cmd.RSSetViewport(new Viewport(0, 0, pbrPass.Width, pbrPass.Height, 0f, 1f));
        cmd.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        cmd.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        bindless.Bind(cmd);
        cmd.SetGraphicsRootSignature(bindless.RootSignature);

        if (barkMesh is not null && barkCount > 0)
            DrawBarkCategory(
                cmd,
                frameSlotIndex,
                pbrPass,
                useDepthPrepassReadOnly ? barkPrepassShadedPso! : barkPso!,
                useDepthPrepassReadOnly ? barkPrepassShadedCwPso! : barkCwPso!,
                barkMesh,
                ResolveSlice(frameSlotIndex, BarkSlot, barkCount));
        if (leafMesh is not null && leafCount > 0)
            DrawCategory(cmd, frameSlotIndex, pbrPass, LeavesSlot, useDepthPrepassReadOnly ? leavesPrepassShadedPso! : leavesPso!, leafMesh, ResolveSlice(frameSlotIndex, LeavesSlot, leafCount), leafAlbedoSrv, BindlessSrv.Invalid);
        if (impostorMesh is not null && impostorCount > 0)
            DrawCategory(cmd, frameSlotIndex, pbrPass, ImpostorSlot, useDepthPrepassReadOnly ? impostorPrepassShadedPso! : impostorPso!, impostorMesh, ResolveSlice(frameSlotIndex, ImpostorSlot, impostorCount), impostorAlbedoSrv, impostorNormalSrv);
        if (flagMesh is not null && flagCount > 0)
            DrawCategory(cmd, frameSlotIndex, pbrPass, FlagSlot, useDepthPrepassReadOnly ? flagPrepassShadedPso! : flagPso!, flagMesh, ResolveSlice(frameSlotIndex, FlagSlot, flagCount), BindlessSrv.Invalid, BindlessSrv.Invalid);
    }

    public void RecordFlagBatch(
        ID3D12GraphicsCommandList cmd,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        FoliageMeshHandle flagMesh,
        FoliageBatchSlice slice,
        bool depthPrepassOnly = false,
        bool useDepthPrepassReadOnly = false)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentNullException.ThrowIfNull(flagMesh);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var idx = frameSlotIndex * CategoryCount + FlagSlot;
        var uploadedParams = (uint)paramCursors[idx];
        var uploadedInstances = (uint)instanceCursors[idx];
        if (slice.ParamsIndex >= uploadedParams ||
            (ulong)slice.BaseInstance + slice.InstanceCount > uploadedInstances ||
            (ulong)slice.BaseInstance + slice.InstanceCount > DefaultMaxInstancesPerCategory)
        {
            throw new ArgumentOutOfRangeException(
                nameof(slice),
                slice,
                $"Flag batch slice ({slice.ParamsIndex}, base={slice.BaseInstance}, count={slice.InstanceCount}) is out of bounds for uploaded frame {frameSlotIndex} (params={uploadedParams}, instances={uploadedInstances}, capacity={DefaultMaxInstancesPerCategory}).");
        }
        if (slice.InstanceCount == 0)
        {
            return;
        }

        if (depthPrepassOnly)
        {
            pbrPass.DepthTarget.Transition(cmd, ResourceStates.DepthWrite);
            cmd.OMSetRenderTargets([], pbrPass.DepthDsv);
        }
        else
        {
            pbrPass.HdrColor.Transition(cmd, ResourceStates.RenderTarget);
            pbrPass.VelocityTarget.Transition(cmd, ResourceStates.RenderTarget);
            pbrPass.NormalRoughnessTarget.Transition(cmd, ResourceStates.RenderTarget);
            pbrPass.AlbedoMetallicTarget.Transition(cmd, ResourceStates.RenderTarget);
            pbrPass.DepthTarget.Transition(cmd, useDepthPrepassReadOnly ? ResourceStates.DepthRead : ResourceStates.DepthWrite);
            var rtvs = new[] { pbrPass.HdrRtv, pbrPass.VelocityRtv, pbrPass.NormalRoughnessRtv, pbrPass.AlbedoMetallicRtv };
            cmd.OMSetRenderTargets(rtvs, useDepthPrepassReadOnly ? pbrPass.DepthReadOnlyDsv : pbrPass.DepthDsv);
        }

        cmd.RSSetViewport(new Viewport(0, 0, pbrPass.Width, pbrPass.Height, 0f, 1f));
        cmd.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        cmd.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        bindless.Bind(cmd);
        cmd.SetGraphicsRootSignature(bindless.RootSignature);

        var pso = depthPrepassOnly ? flagDepthPso! : (useDepthPrepassReadOnly ? flagPrepassShadedPso! : flagPso!);
        DrawCategory(cmd, frameSlotIndex, pbrPass, FlagSlot, pso, flagMesh, slice, BindlessSrv.Invalid, BindlessSrv.Invalid);
    }

    internal FoliageBatchSlice ResolveSlice(int frameSlotIndex, int categorySlot, uint overrideCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        ArgumentOutOfRangeException.ThrowIfNegative(categorySlot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(categorySlot, CategoryCount);

        var idx = frameSlotIndex * CategoryCount + categorySlot;
        if (paramCursors[idx] <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(overrideCount),
                overrideCount,
                $"FoliageAndClothPass category {categorySlot} has not been updated in frame slot {frameSlotIndex}; call Update* before Record*.");
        }

        var last = lastSlices[idx];
        if (overrideCount > last.InstanceCount ||
            (ulong)last.BaseInstance + overrideCount > DefaultMaxInstancesPerCategory)
        {
            throw new ArgumentOutOfRangeException(
                nameof(overrideCount),
                overrideCount,
                $"Requested instance count {overrideCount} at base {last.BaseInstance} exceeds uploaded slice count {last.InstanceCount} / capacity {DefaultMaxInstancesPerCategory}.");
        }

        return new FoliageBatchSlice(last.ParamsIndex, last.BaseInstance, overrideCount);
    }

    private void DrawBarkCategory(
        ID3D12GraphicsCommandList cmd,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        ID3D12PipelineState ccwPso,
        ID3D12PipelineState cwPso,
        FoliageMeshHandle mesh,
        FoliageBatchSlice slice)
    {
        var mirrorBase = frameSlotIndex * DefaultMaxInstancesPerCategory;
        var runStart = 0u;
        while (runStart < slice.InstanceCount)
        {
            var isMirrored = barkInstanceMirrored[mirrorBase + (int)(slice.BaseInstance + runStart)];
            var runEnd = runStart + 1u;
            while (runEnd < slice.InstanceCount &&
                   barkInstanceMirrored[mirrorBase + (int)(slice.BaseInstance + runEnd)] == isMirrored)
            {
                runEnd++;
            }

            var runSlice = new FoliageBatchSlice(
                slice.ParamsIndex,
                slice.BaseInstance + runStart,
                runEnd - runStart);
            DrawCategory(
                cmd,
                frameSlotIndex,
                pbrPass,
                BarkSlot,
                isMirrored ? cwPso : ccwPso,
                mesh,
                runSlice,
                barkAlbedoSrv,
                barkNormalSrv);
            runStart = runEnd;
        }
    }

    private void DrawCategory(
        ID3D12GraphicsCommandList cmd,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        int categorySlot,
        ID3D12PipelineState pso,
        FoliageMeshHandle mesh,
        FoliageBatchSlice slice,
        BindlessSrv albedoSrv,
        BindlessSrv normalSrv)
    {
        var idx = frameSlotIndex * CategoryCount + categorySlot;
        cmd.SetPipelineState(pso);
        var rc = new FoliageRootConstants
        {
            FrameCameraSrv = pbrPass.GetFrameCameraSrv(frameSlotIndex).Index,
            FrameLightingSrv = pbrPass.GetFrameLightingSrv(frameSlotIndex).Index,
            ParamsSrv = paramSrvs[idx].Index,
            InstanceSrv = instanceSrvs[idx].Index,
            VertexSrv = mesh.VertexSrv.Index,
            IndexSrv = mesh.IndexSrv.Index,
            AlbedoTexSrv = albedoSrv.Index,
            NormalTexSrv = normalSrv.Index,
            LinearClampSampler = linearClampSampler.Index,
            LinearWrapSampler = linearWrapSampler.Index,
            BaseInstance = slice.BaseInstance,
            DrawIndex = (uint)categorySlot,
            ParamsIndex = slice.ParamsIndex,
        };
        cmd.SetGraphicsRoot32BitConstants(0, 13, &rc, 0);
        cmd.DrawInstanced(mesh.IndexCount, slice.InstanceCount, 0u, 0u);
    }

    private FoliageBatchSlice UploadCategory(int frameSlotIndex, int categorySlot, in FoliageParamsGpu paramsData, ReadOnlySpan<FoliageInstanceGpu> instances)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var idx = frameSlotIndex * CategoryCount + categorySlot;
        var paramOffset = paramCursors[idx];
        if (paramOffset >= MaxBatchesPerCategoryPerFrame)
        {
            throw new InvalidOperationException($"Exceeded MaxBatchesPerCategoryPerFrame ({MaxBatchesPerCategoryPerFrame}) for frame {frameSlotIndex}, category {categorySlot}. Call BeginFrame(frameSlotIndex) at the start of each frame.");
        }

        var baseInstance = instanceCursors[idx];
        if (baseInstance + instances.Length > DefaultMaxInstancesPerCategory)
        {
            throw new InvalidOperationException($"Exceeded DefaultMaxInstancesPerCategory ({DefaultMaxInstancesPerCategory}) for frame {frameSlotIndex}, category {categorySlot}. Call BeginFrame(frameSlotIndex) at the start of each frame.");
        }

        var pBuf = paramBuffers[idx]!;
        var pMap = pBuf.Map<FoliageParamsGpu>(0, MaxBatchesPerCategoryPerFrame);
        pMap[paramOffset] = paramsData;
        pBuf.Unmap(0, null);

        if (instances.Length > 0)
        {
            var iBuf = instanceBuffers[idx]!;
            var iMap = iBuf.Map<FoliageInstanceGpu>(0, DefaultMaxInstancesPerCategory);
            instances.CopyTo(iMap.Slice(baseInstance, instances.Length));
            iBuf.Unmap(0, null);

            if (categorySlot == BarkSlot)
            {
                var mirrorBase = frameSlotIndex * DefaultMaxInstancesPerCategory + baseInstance;
                for (var i = 0; i < instances.Length; i++)
                {
                    barkInstanceMirrored[mirrorBase + i] = instances[i].Model.GetDeterminant() < 0f;
                }
            }
        }

        paramCursors[idx] = paramOffset + 1;
        instanceCursors[idx] = baseInstance + instances.Length;
        var slice = new FoliageBatchSlice((uint)paramOffset, (uint)baseInstance, (uint)instances.Length);
        lastSlices[idx] = slice;
        return slice;
    }

    private ID3D12PipelineState CreateMrtPso(byte[] vs, byte[] ps, CullMode cullMode, bool writeDepth, string name, bool frontCounterClockwise = true)
    {
        var depthState = DepthStencilDescription.Default;
        depthState.DepthFunc = ComparisonFunction.GreaterEqual;
        depthState.DepthWriteMask = writeDepth ? DepthWriteMask.All : DepthWriteMask.Zero;

        var desc = new GraphicsPipelineStateDescription
        {
            RootSignature = bindless.RootSignature,
            VertexShader = vs,
            PixelShader = ps,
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
        var pso = device.CreateGraphicsPipelineState(desc);
        pso.Name = name;
        return pso;
    }

    private ID3D12PipelineState CreateDepthPso(byte[] vs, byte[]? ps, CullMode cullMode, string name, bool frontCounterClockwise = true)
    {
        var depthState = DepthStencilDescription.Default;
        depthState.DepthFunc = ComparisonFunction.GreaterEqual;
        depthState.DepthWriteMask = DepthWriteMask.All;

        var desc = new GraphicsPipelineStateDescription
        {
            RootSignature = bindless.RootSignature,
            VertexShader = vs,
            PixelShader = ps ?? ReadOnlyMemory<byte>.Empty,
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
            RenderTargetFormats = [],
            DepthStencilFormat = PbrMeshPass.DepthFormat,
            SampleDescription = new SampleDescription(1, 0),
        };
        var pso = device.CreateGraphicsPipelineState(desc);
        pso.Name = name;
        return pso;
    }

    private (ID3D12Resource, BindlessSrv) CreateUploadBuffer<T>(int count, string name) where T : unmanaged
    {
        var stride = (uint)Unsafe.SizeOf<T>();
        var bytes = (ulong)stride * (ulong)count;
        var res = device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(bytes), ResourceStates.GenericRead);
        res.Name = name;
        var srv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = (uint)count, StructureByteStride = stride },
        });
        return (res, srv);
    }

    private (ID3D12Resource, BindlessSrv) UploadTexture2DRgba8(
        FensalirDevice fensalirDevice,
        uint width,
        uint height,
        byte[] rgbaBytes,
        bool srgb,
        string name)
    {
        var format = srgb ? Format.R8G8B8A8_UNorm_SRgb : Format.R8G8B8A8_UNorm;
        var texDesc = ResourceDescription.Texture2D(format, width, height, 1, 1);
        var tex = device.CreateCommittedResource(HeapType.Default, texDesc, ResourceStates.CopyDest);
        tex.Name = name;

        var rowPitch = ((width * 4u) + 255u) & ~255u;
        var totalBytes = (ulong)rowPitch * height;
        var fp = new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint
            {
                Format = format,
                Width = width,
                Height = height,
                Depth = 1,
                RowPitch = rowPitch,
            },
        };
        using var upload = device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(totalBytes), ResourceStates.GenericRead);
        var dst = upload.Map<byte>(0, (int)totalBytes);
        var srcRowBytes = (int)(width * 4);
        var dstRowPitch = fp.Footprint.RowPitch;
        for (var y = 0; y < height; y++)
        {
            rgbaBytes.AsSpan(y * srcRowBytes, srcRowBytes).CopyTo(dst.Slice((int)(y * dstRowPitch), srcRowBytes));
        }
        upload.Unmap(0, null);

        using var alloc = device.CreateCommandAllocator(CommandListType.Direct);
        using var cmd = device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, alloc);
        cmd.CopyTextureRegion(new TextureCopyLocation(tex, 0), 0, 0, 0, new TextureCopyLocation(upload, fp), null);
        cmd.ResourceBarrierTransition(tex, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
        cmd.Close();
        fensalirDevice.DirectQueue.ExecuteCommandList(cmd);
        fensalirDevice.WaitForIdle();

        var srv = bindless.AllocateSrv(tex, new ShaderResourceViewDescription
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 },
        });
        return (tex, srv);
    }

    // =========================================================================
    // Procedural Mesh Builders (for tests & demos)
    // =========================================================================

    /// <summary>
    /// Subdivided cloth flag grid with hoist pinned at <c>u = 0</c> and fly end at <c>u = 1</c>.
    /// </summary>
    public static (FoliageVertexGpu[] Vertices, uint[] Indices) BuildClothFlagMesh(
        float width = 3.0f,
        float height = 2.0f,
        int segX = 16,
        int segY = 10)
    {
        var verts = new List<FoliageVertexGpu>((segX + 1) * (segY + 1));
        var indices = new List<uint>(segX * segY * 6);

        for (var iy = 0; iy <= segY; iy++)
        {
            var v = iy / (float)segY;
            var y = (v - 0.5f) * height;
            for (var ix = 0; ix <= segX; ix++)
            {
                var u = ix / (float)segX;
                var x = u * width;
                verts.Add(new FoliageVertexGpu
                {
                    Position = new Vector3(x, y, 0f),
                    Normal = Vector3.UnitZ,
                    Tangent = new Vector4(1f, 0f, 0f, 1f),
                    Uv = new Vector2(u, v),
                    Color = new Vector4(1f, u, 0f, v),
                });
            }
        }

        var row = segX + 1;
        for (var iy = 0; iy < segY; iy++)
        {
            for (var ix = 0; ix < segX; ix++)
            {
                var i0 = (uint)(iy * row + ix);
                var i1 = i0 + 1;
                var i2 = (uint)((iy + 1) * row + ix);
                var i3 = i2 + 1;
                // CCW facing +Z
                indices.Add(i0); indices.Add(i1); indices.Add(i3);
                indices.Add(i0); indices.Add(i3); indices.Add(i2);
            }
        }
        return (verts.ToArray(), indices.ToArray());
    }

    /// <summary>
    /// Stylized tree trunk + branches + leaf-card crown with RtD vertex color encoding:
    /// (r = AO/outer_crown, g = flex, b = limb_phase, a = norm_h).
    /// </summary>
    public static (FoliageVertexGpu[] BarkVerts, uint[] BarkIndices, FoliageVertexGpu[] LeafVerts, uint[] LeafIndices)
        BuildStylizedTreeMesh(float height = 8.5f, float baseRadius = 0.36f, int seed = 0)
    {
        var barkVerts = new List<FoliageVertexGpu>();
        var barkIdx = new List<uint>();
        var leafVerts = new List<FoliageVertexGpu>();
        var leafIdx = new List<uint>();

        var rng = new Random(seed * 7919 + 1337);

        // Main tapered trunk with root flare
        const int segH = 8;
        const int segR = 10;
        for (var ih = 0; ih <= segH; ih++)
        {
            var t = ih / (float)segH;
            var y = t * height * 0.78f;
            var rootFlare = 1.0f + MathF.Pow(1.0f - Math.Clamp(t * 5.0f, 0f, 1f), 2.0f) * 0.55f;
            var r = baseRadius * (1.0f - t * 0.72f) * rootFlare;
            var swayBend = MathF.Sin(t * 2.2f + seed) * 0.14f * t;
            var flex = MathF.Pow(t, 1.3f) * 0.45f;
            var ao = 0.55f + 0.45f * t;

            for (var ir = 0; ir <= segR; ir++)
            {
                var u = ir / (float)segR;
                var ang = u * MathF.Tau;
                var nx = MathF.Cos(ang);
                var nz = MathF.Sin(ang);
                var pos = new Vector3(swayBend + nx * r, y, nz * r);
                var norm = Vector3.Normalize(new Vector3(nx, 0.08f, nz));
                var tang = new Vector4(-nz, 0f, nx, 1f);
                barkVerts.Add(new FoliageVertexGpu
                {
                    Position = pos,
                    Normal = norm,
                    Tangent = tang,
                    Uv = new Vector2(u * 2.0f, t * 4.0f),
                    Color = new Vector4(ao, flex, 0.15f, t),
                });
            }
        }

        var row = segR + 1;
        for (var ih = 0; ih < segH; ih++)
        {
            for (var ir = 0; ir < segR; ir++)
            {
                var a = (uint)(ih * row + ir);
                var b = a + 1;
                var c = (uint)((ih + 1) * row + ir);
                var d = c + 1;
                // CCW outward winding in RH coords
                barkIdx.Add(a); barkIdx.Add(c); barkIdx.Add(b);
                barkIdx.Add(b); barkIdx.Add(c); barkIdx.Add(d);
            }
        }

        // 5 angled primary branches + leaf card clusters around branch tips
        const int branchCount = 5;
        for (var b = 0; b < branchCount; b++)
        {
            var bt = 0.45f + 0.48f * (b / (float)(branchCount - 1));
            var az = b * 2.39996f + seed * 0.9f;
            var dir = Vector3.Normalize(new Vector3(MathF.Cos(az), 0.55f + (float)rng.NextDouble() * 0.25f, MathF.Sin(az)));
            var start = new Vector3(0f, bt * height * 0.72f, 0f);
            var bLen = height * (0.34f - 0.12f * bt);
            var tip = start + dir * bLen;

            AddBranchCylinder(barkVerts, barkIdx, start, tip, baseRadius * 0.28f * (1f - bt * 0.3f), baseRadius * 0.08f, bt, b / (float)branchCount);

            // Leaf card cluster at branch tip
            AddLeafCluster(leafVerts, leafIdx, tip, height * 0.26f, height, b / (float)branchCount, rng);
        }

        // Crown apex leaf cluster
        AddLeafCluster(leafVerts, leafIdx, new Vector3(0f, height * 0.84f, 0f), height * 0.30f, height, 0.77f, rng);

        return (barkVerts.ToArray(), barkIdx.ToArray(), leafVerts.ToArray(), leafIdx.ToArray());
    }

    private static void AddBranchCylinder(
        List<FoliageVertexGpu> verts,
        List<uint> indices,
        Vector3 start,
        Vector3 end,
        float r0,
        float r1,
        float normHBase,
        float limbPhase)
    {
        var axis = Vector3.Normalize(end - start);
        var refUp = MathF.Abs(axis.Y) > 0.95f ? Vector3.UnitX : Vector3.UnitY;
        var side = Vector3.Normalize(Vector3.Cross(axis, refUp));
        var up = Vector3.Normalize(Vector3.Cross(side, axis));

        const int segR = 6;
        var baseV = (uint)verts.Count;
        for (var ih = 0; ih <= 1; ih++)
        {
            var t = (float)ih;
            var center = Vector3.Lerp(start, end, t);
            var r = r0 + (r1 - r0) * t;
            var nh = Math.Clamp(normHBase + t * 0.18f, 0f, 1f);
            for (var ir = 0; ir <= segR; ir++)
            {
                var u = ir / (float)segR;
                var ang = u * MathF.Tau;
                var radial = side * MathF.Cos(ang) + up * MathF.Sin(ang);
                var tang = -side * MathF.Sin(ang) + up * MathF.Cos(ang);
                verts.Add(new FoliageVertexGpu
                {
                    Position = center + radial * r,
                    Normal = Vector3.Normalize(radial),
                    Tangent = new Vector4(Vector3.Normalize(tang), 1f),
                    Uv = new Vector2(u, t * 2.0f),
                    Color = new Vector4(0.75f + 0.25f * t, 0.45f + 0.45f * t, limbPhase, nh),
                });
            }
        }
        var row = segR + 1;
        for (var ir = 0; ir < segR; ir++)
        {
            var a = baseV + (uint)ir;
            var b = a + 1;
            var c = a + (uint)row;
            var d = c + 1;
            indices.Add(a); indices.Add(c); indices.Add(b);
            indices.Add(b); indices.Add(c); indices.Add(d);
        }
    }

    private static void AddLeafCluster(
        List<FoliageVertexGpu> verts,
        List<uint> indices,
        Vector3 center,
        float radius,
        float treeHeight,
        float limbPhase,
        Random rng)
    {
        const int cards = 8;
        for (var c = 0; c < cards; c++)
        {
            var yaw = c * MathF.Tau / cards + (float)rng.NextDouble() * 0.4f;
            var pitch = ((float)rng.NextDouble() - 0.5f) * 0.65f;
            var rot = Matrix4x4.CreateFromYawPitchRoll(yaw, pitch, 0f);
            var right = Vector3.TransformNormal(Vector3.UnitX, rot);
            var up = Vector3.TransformNormal(Vector3.UnitY, rot);
            var normal = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, rot));

            var jitter = new Vector3(
                ((float)rng.NextDouble() - 0.5f) * radius * 0.7f,
                ((float)rng.NextDouble() - 0.4f) * radius * 0.55f,
                ((float)rng.NextDouble() - 0.5f) * radius * 0.7f);
            var p = center + jitter;
            var hw = radius * (0.68f + (float)rng.NextDouble() * 0.35f);
            var hh = hw * 0.92f;
            var normH = Math.Clamp(p.Y / MathF.Max(1f, treeHeight), 0f, 1f);
            var outerCrown = Math.Clamp(0.45f + 0.55f * (jitter.Length() / MathF.Max(0.1f, radius)), 0.25f, 1f);
            var flex = 0.65f + 0.35f * outerCrown;
            var color = new Vector4(outerCrown, flex, limbPhase + c * 0.07f, normH);

            var bv = (uint)verts.Count;
            verts.Add(new FoliageVertexGpu { Position = p - right * hw - up * hh, Normal = normal, Tangent = new Vector4(right, 1f), Uv = new Vector2(0f, 1f), Color = color });
            verts.Add(new FoliageVertexGpu { Position = p + right * hw - up * hh, Normal = normal, Tangent = new Vector4(right, 1f), Uv = new Vector2(1f, 1f), Color = color });
            verts.Add(new FoliageVertexGpu { Position = p - right * hw + up * hh, Normal = normal, Tangent = new Vector4(right, 1f), Uv = new Vector2(0f, 0f), Color = color });
            verts.Add(new FoliageVertexGpu { Position = p + right * hw + up * hh, Normal = normal, Tangent = new Vector4(right, 1f), Uv = new Vector2(1f, 0f), Color = color });

            indices.Add(bv); indices.Add(bv + 1); indices.Add(bv + 2);
            indices.Add(bv + 1); indices.Add(bv + 3); indices.Add(bv + 2);
        }
    }

    /// <summary>
    /// Unit billboard quad for <c>TreeImpostor</c>; corners are positioned by the shader from <c>Uv</c>.
    /// </summary>
    public static (FoliageVertexGpu[] Vertices, uint[] Indices) BuildImpostorQuadMesh()
    {
        var verts = new[]
        {
            new FoliageVertexGpu { Position = Vector3.Zero, Normal = Vector3.UnitZ, Tangent = new Vector4(1f, 0f, 0f, 1f), Uv = new Vector2(0f, 0f), Color = Vector4.One },
            new FoliageVertexGpu { Position = Vector3.Zero, Normal = Vector3.UnitZ, Tangent = new Vector4(1f, 0f, 0f, 1f), Uv = new Vector2(1f, 0f), Color = Vector4.One },
            new FoliageVertexGpu { Position = Vector3.Zero, Normal = Vector3.UnitZ, Tangent = new Vector4(1f, 0f, 0f, 1f), Uv = new Vector2(0f, 1f), Color = Vector4.One },
            new FoliageVertexGpu { Position = Vector3.Zero, Normal = Vector3.UnitZ, Tangent = new Vector4(1f, 0f, 0f, 1f), Uv = new Vector2(1f, 1f), Color = Vector4.One },
        };
        var indices = new uint[] { 0, 2, 1, 1, 2, 3 };
        return (verts, indices);
    }

    // =========================================================================
    // Procedural Default Textures
    // =========================================================================

    private static (byte[] Albedo, byte[] Normal) GenerateProceduralBarkTextures(int size)
    {
        var albedo = new byte[size * size * 4];
        var normal = new byte[size * size * 4];
        var height = new float[size * size];

        for (var y = 0; y < size; y++)
        {
            var v = y / (float)size;
            for (var x = 0; x < size; x++)
            {
                var u = x / (float)size;
                var ridge = MathF.Sin(u * MathF.Tau * 14f + MathF.Sin(v * MathF.Tau * 3f) * 1.4f) * 0.5f + 0.5f;
                var fine = MathF.Sin(u * MathF.Tau * 37f + v * MathF.Tau * 7f) * 0.2f + 0.5f;
                var cross = MathF.Sin(v * MathF.Tau * 19f + MathF.Cos(u * MathF.Tau * 5f)) * 0.15f + 0.5f;
                var h = Math.Clamp(ridge * 0.6f + fine * 0.25f + cross * 0.15f, 0f, 1f);
                height[y * size + x] = h;

                var idx = (y * size + x) * 4;
                var shade = 0.42f + 0.55f * h;
                albedo[idx + 0] = (byte)Math.Clamp(shade * 175f, 0f, 255f);
                albedo[idx + 1] = (byte)Math.Clamp(shade * 155f, 0f, 255f);
                albedo[idx + 2] = (byte)Math.Clamp(shade * 130f, 0f, 255f);
                albedo[idx + 3] = 255;
            }
        }

        for (var y = 0; y < size; y++)
        {
            var ym = (y + size - 1) % size;
            var yp = (y + 1) % size;
            for (var x = 0; x < size; x++)
            {
                var xm = (x + size - 1) % size;
                var xp = (x + 1) % size;
                var dx = (height[y * size + xp] - height[y * size + xm]) * 2.5f;
                var dy = (height[yp * size + x] - height[ym * size + x]) * 2.5f;
                var n = Vector3.Normalize(new Vector3(-dx, -dy, 1f));
                var idx = (y * size + x) * 4;
                normal[idx + 0] = (byte)Math.Clamp((n.X * 0.5f + 0.5f) * 255f, 0f, 255f);
                normal[idx + 1] = (byte)Math.Clamp((n.Y * 0.5f + 0.5f) * 255f, 0f, 255f);
                normal[idx + 2] = (byte)Math.Clamp((n.Z * 0.5f + 0.5f) * 255f, 0f, 255f);
                normal[idx + 3] = 255;
            }
        }
        return (albedo, normal);
    }

    private static byte[] GenerateProceduralLeafTexture(int size)
    {
        var data = new byte[size * size * 4];
        // Cluster of 9 overlapping botanical leaf ellipses for crisp cutout cards
        (float cx, float cy, float rx, float ry, float ang, float tint)[] leaves =
        [
            (0.50f, 0.50f, 0.24f, 0.34f, 0.0f, 1.0f),
            (0.30f, 0.42f, 0.19f, 0.28f, -0.65f, 0.90f),
            (0.70f, 0.42f, 0.19f, 0.28f, 0.65f, 0.95f),
            (0.34f, 0.66f, 0.17f, 0.24f, -0.95f, 0.82f),
            (0.66f, 0.66f, 0.17f, 0.24f, 0.95f, 0.86f),
            (0.46f, 0.26f, 0.16f, 0.22f, -0.25f, 1.08f),
            (0.58f, 0.29f, 0.15f, 0.21f, 0.35f, 1.05f),
            (0.24f, 0.54f, 0.13f, 0.19f, -1.1f, 0.78f),
            (0.76f, 0.54f, 0.13f, 0.19f, 1.1f, 0.80f),
        ];

        for (var y = 0; y < size; y++)
        {
            var v = (y + 0.5f) / size;
            for (var x = 0; x < size; x++)
            {
                var u = (x + 0.5f) / size;
                var maxA = 0f;
                var bestTint = 1f;
                var vein = 0f;

                foreach (var (cx, cy, rx, ry, ang, tint) in leaves)
                {
                    var dx = u - cx;
                    var dy = v - cy;
                    var ca = MathF.Cos(ang);
                    var sa = MathF.Sin(ang);
                    var lx = (dx * ca + dy * sa) / rx;
                    var ly = (-dx * sa + dy * ca) / ry;
                    var d = lx * lx + ly * ly;
                    if (d < 1.15f)
                    {
                        var a = Math.Clamp((1.05f - d) * 4.0f, 0f, 1f);
                        if (a > maxA)
                        {
                            maxA = a;
                            bestTint = tint;
                            vein = MathF.Exp(-MathF.Abs(lx) * 18f) * 0.12f;
                        }
                    }
                }

                var idx = (y * size + x) * 4;
                var r = Math.Clamp((0.18f + vein) * bestTint * 255f, 0f, 255f);
                var g = Math.Clamp((0.36f + vein * 0.7f) * bestTint * 255f, 0f, 255f);
                var b = Math.Clamp((0.10f + vein * 0.2f) * bestTint * 255f, 0f, 255f);
                data[idx + 0] = (byte)r;
                data[idx + 1] = (byte)g;
                data[idx + 2] = (byte)b;
                data[idx + 3] = (byte)Math.Clamp(maxA * 255f, 0f, 255f);
            }
        }
        return data;
    }

    private static (byte[] Albedo, byte[] Normal) GenerateProceduralImpostorAtlas(int grid, int cellSize)
    {
        var total = grid * cellSize;
        var albedo = new byte[total * total * 4];
        var normal = new byte[total * total * 4];

        for (var gy = 0; gy < grid; gy++)
        {
            for (var gx = 0; gx < grid; gx++)
            {
                var phase = (gx * 0.37f + gy * 0.61f) * MathF.Tau;
                for (var py = 0; py < cellSize; py++)
                {
                    var v = (py + 0.5f) / cellSize; // 0 = top, 1 = bottom
                    for (var px = 0; px < cellSize; px++)
                    {
                        var u = (px + 0.5f) / cellSize;
                        var ox = (u - 0.5f) * 2f;
                        var oy = (0.42f - v) * 2f; // crown centered slightly above middle

                        // Layered organic conifer/broadleaf crown silhouette + short trunk stem
                        var angle = MathF.Atan2(oy, ox);
                        var lobe = 0.08f * MathF.Sin(angle * 5f + phase) + 0.05f * MathF.Cos(angle * 9f - phase * 1.3f);
                        var dCrown = MathF.Sqrt(ox * ox * 1.15f + oy * oy * 1.25f) + lobe;
                        var crownAlpha = Math.Clamp((0.68f - dCrown) * 8.0f, 0f, 1f);
                        var inTrunk = (v > 0.60f && v < 0.96f && MathF.Abs(ox) < 0.085f);

                        var dstX = gx * cellSize + px;
                        var dstY = gy * cellSize + py;
                        var idx = (dstY * total + dstX) * 4;

                        if (crownAlpha > 0.02f)
                        {
                            var nz = MathF.Sqrt(Math.Max(0.05f, 1f - Math.Min(0.95f, dCrown * dCrown)));
                            var n = Vector3.Normalize(new Vector3(ox * 0.85f, oy * 0.85f, nz));
                            var leafShade = 0.72f + 0.32f * (1f - v) + 0.12f * MathF.Sin(u * 26f + v * 22f + phase);
                            albedo[idx + 0] = (byte)Math.Clamp(0.20f * leafShade * 255f, 0f, 255f);
                            albedo[idx + 1] = (byte)Math.Clamp(0.38f * leafShade * 255f, 0f, 255f);
                            albedo[idx + 2] = (byte)Math.Clamp(0.11f * leafShade * 255f, 0f, 255f);
                            albedo[idx + 3] = (byte)Math.Clamp(crownAlpha * 255f, 0f, 255f);

                            normal[idx + 0] = (byte)Math.Clamp((n.X * 0.5f + 0.5f) * 255f, 0f, 255f);
                            normal[idx + 1] = (byte)Math.Clamp((n.Y * 0.5f + 0.5f) * 255f, 0f, 255f);
                            normal[idx + 2] = (byte)Math.Clamp((n.Z * 0.5f + 0.5f) * 255f, 0f, 255f);
                            normal[idx + 3] = 255;
                        }
                        else if (inTrunk)
                        {
                            albedo[idx + 0] = 92;
                            albedo[idx + 1] = 68;
                            albedo[idx + 2] = 48;
                            albedo[idx + 3] = 255;

                            normal[idx + 0] = 128;
                            normal[idx + 1] = 128;
                            normal[idx + 2] = 255;
                            normal[idx + 3] = 255;
                        }
                    }
                }
            }
        }
        return (albedo, normal);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        foreach (var mesh in ownedMeshes)
        {
            mesh.Dispose();
        }
        ownedMeshes.Clear();

        for (var i = 0; i < paramBuffers.Length; i++)
        {
            if (paramSrvs[i].IsValid) { bindless.Retire(paramSrvs[i]); paramSrvs[i] = BindlessSrv.Invalid; }
            bindless.RetireResource(paramBuffers[i]);
            paramBuffers[i] = null;
        }
        for (var i = 0; i < instanceBuffers.Length; i++)
        {
            if (instanceSrvs[i].IsValid) { bindless.Retire(instanceSrvs[i]); instanceSrvs[i] = BindlessSrv.Invalid; }
            bindless.RetireResource(instanceBuffers[i]);
            instanceBuffers[i] = null;
        }

        if (barkAlbedoSrv.IsValid) { bindless.Retire(barkAlbedoSrv); barkAlbedoSrv = BindlessSrv.Invalid; }
        if (barkNormalSrv.IsValid) { bindless.Retire(barkNormalSrv); barkNormalSrv = BindlessSrv.Invalid; }
        if (leafAlbedoSrv.IsValid) { bindless.Retire(leafAlbedoSrv); leafAlbedoSrv = BindlessSrv.Invalid; }
        if (impostorAlbedoSrv.IsValid) { bindless.Retire(impostorAlbedoSrv); impostorAlbedoSrv = BindlessSrv.Invalid; }
        if (impostorNormalSrv.IsValid) { bindless.Retire(impostorNormalSrv); impostorNormalSrv = BindlessSrv.Invalid; }

        bindless.RetireResource(barkAlbedoTex);
        bindless.RetireResource(barkNormalTex);
        bindless.RetireResource(leafAlbedoTex);
        bindless.RetireResource(impostorAlbedoTex);
        bindless.RetireResource(impostorNormalTex);

        if (linearClampSampler.IsValid) { bindless.Retire(linearClampSampler); linearClampSampler = BindlessSampler.Invalid; }
        if (linearWrapSampler.IsValid) { bindless.Retire(linearWrapSampler); linearWrapSampler = BindlessSampler.Invalid; }

        bindless.RetireResource(barkCwPso);
        bindless.RetireResource(barkPso);
        bindless.RetireResource(barkPrepassShadedCwPso);
        bindless.RetireResource(barkPrepassShadedPso);
        bindless.RetireResource(barkDepthCwPso);
        bindless.RetireResource(barkDepthPso);
        bindless.RetireResource(leavesPso);
        bindless.RetireResource(leavesPrepassShadedPso);
        bindless.RetireResource(leavesDepthMaskPso);
        bindless.RetireResource(impostorPso);
        bindless.RetireResource(impostorPrepassShadedPso);
        bindless.RetireResource(impostorDepthMaskPso);
        bindless.RetireResource(flagPso);
        bindless.RetireResource(flagPrepassShadedPso);
        bindless.RetireResource(flagDepthPso);
    }
}
