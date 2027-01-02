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
/// Sierra Water optics pass rendered directly into <see cref="PbrMeshPass.HdrColor"/>
/// using an internal HDR snapshot copy for screen-space Snell refraction, Beer-Lambert glacial
/// absorption + internal return polynomial, receiver-space Jacobian caustics, dual-phase flow
/// advection over a periodic 256x256 mipmapped surface atlas, Voronoi foam, aerated subsurface
/// bubbles, analytic Kelvin wakes, finite-solar-disk GGX, and evening solar sky-arc glint.
/// </summary>
public sealed unsafe class WaterPass : IDisposable
{
    public const int AtlasSize = 256;
    public const int AtlasMipCount = 9;

    private readonly FensalirDevice fensalirDevice;
    private readonly ID3D12Device device;
    private readonly BindlessHeap bindless;
    private readonly int frameCount;
    private readonly int maxParamsPerFrame;
    private readonly int maxDrawsPerFrame;
    private readonly int maxWakesPerFrame;

    private readonly ID3D12PipelineState? waterReadOnlyDepthPso;
    private readonly ID3D12PipelineState? waterWriteDepthPso;

    private readonly BindlessSampler linearWrapSampler = BindlessSampler.Invalid;
    private readonly BindlessSampler linearClampSampler = BindlessSampler.Invalid;

    private readonly ID3D12Resource? atlasTexture;
    private readonly BindlessSrv atlasSrv = BindlessSrv.Invalid;

    private D3D12TrackedResource? hdrSnapshot;
    private BindlessSrv hdrSnapshotSrv = BindlessSrv.Invalid;

    private D3D12TrackedResource? depthSnapshot;
    private BindlessSrv depthSnapshotSrv = BindlessSrv.Invalid;

    private readonly ID3D12Resource?[] paramsBuffers;
    private readonly BindlessSrv[] paramsSrvs;
    private readonly int[] paramsCursors;

    private readonly ID3D12Resource?[] drawBuffers;
    private readonly BindlessSrv[] drawSrvs;
    private readonly int[] drawCursors;

    private readonly ID3D12Resource?[] wakeBuffers;
    private readonly BindlessSrv[] wakeSrvs;
    private readonly int[] wakeCursors;

    private bool disposed;

    public uint Width { get; private set; }
    public uint Height { get; private set; }

    public WaterPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint width,
        uint height,
        int frameCount = FrameRing.DefaultFrameCount,
        int maxParamsPerFrame = 32,
        int maxDrawsPerFrame = 512,
        int maxWakesPerFrame = 128)
    {
        this.fensalirDevice = fensalirDevice ?? throw new ArgumentNullException(nameof(fensalirDevice));
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (width < 1u) throw new ArgumentOutOfRangeException(nameof(width), width, "width must be >= 1.");
        if (height < 1u) throw new ArgumentOutOfRangeException(nameof(height), height, "height must be >= 1.");
        if (frameCount < 1) throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        if (maxParamsPerFrame < 1) throw new ArgumentOutOfRangeException(nameof(maxParamsPerFrame), maxParamsPerFrame, "maxParamsPerFrame must be >= 1.");
        if (maxDrawsPerFrame < 1) throw new ArgumentOutOfRangeException(nameof(maxDrawsPerFrame), maxDrawsPerFrame, "maxDrawsPerFrame must be >= 1.");
        if (maxWakesPerFrame < 1) throw new ArgumentOutOfRangeException(nameof(maxWakesPerFrame), maxWakesPerFrame, "maxWakesPerFrame must be >= 1.");

        Width = width;
        Height = height;
        this.frameCount = frameCount;
        this.maxParamsPerFrame = maxParamsPerFrame;
        this.maxDrawsPerFrame = maxDrawsPerFrame;
        this.maxWakesPerFrame = maxWakesPerFrame;

        paramsBuffers = new ID3D12Resource?[frameCount];
        paramsSrvs = new BindlessSrv[frameCount];
        paramsCursors = new int[frameCount];
        drawBuffers = new ID3D12Resource?[frameCount];
        drawSrvs = new BindlessSrv[frameCount];
        drawCursors = new int[frameCount];
        wakeBuffers = new ID3D12Resource?[frameCount];
        wakeSrvs = new BindlessSrv[frameCount];
        wakeCursors = new int[frameCount];
        Array.Fill(paramsSrvs, BindlessSrv.Invalid);
        Array.Fill(drawSrvs, BindlessSrv.Invalid);
        Array.Fill(wakeSrvs, BindlessSrv.Invalid);

        try
        {
            device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var vs = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "WaterSurface.vs.hlsl"),
                "main",
                DxcShaderCompiler.DefaultVertexProfile).ToArray();
            var psReadOnly = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "WaterSurface.ps.hlsl"),
                "main",
                DxcShaderCompiler.DefaultPixelProfile).ToArray();
            var psWriteVelocity = compiler.LoadOrCompile(
                Path.Combine(shaderDir, "WaterSurface.ps.hlsl"),
                "main",
                DxcShaderCompiler.DefaultPixelProfile,
                defines: ["WATER_WRITE_VELOCITY=1"]).ToArray();

            waterReadOnlyDepthPso = device.CreateGraphicsPipelineState(
                CreatePsoDesc(bindless.RootSignature, vs, psReadOnly, writeDepthAndVelocity: false));
            waterReadOnlyDepthPso.Name = "Fensalir.WaterReadOnlyDepthPso";

            waterWriteDepthPso = device.CreateGraphicsPipelineState(
                CreatePsoDesc(bindless.RootSignature, vs, psWriteVelocity, writeDepthAndVelocity: true));
            waterWriteDepthPso.Name = "Fensalir.WaterWriteDepthPso";

            linearWrapSampler = bindless.AllocateSampler(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Wrap,
                AddressV = TextureAddressMode.Wrap,
                AddressW = TextureAddressMode.Wrap,
                MinLOD = 0f,
                MaxLOD = float.MaxValue,
            });
            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);

            (atlasTexture, atlasSrv) = CreateAndUploadSurfaceAtlas();

            AllocateHdrSnapshot();

            var paramsStride = (uint)Unsafe.SizeOf<WaterParamsGpu>();
            var drawStride = (uint)Unsafe.SizeOf<WaterDrawGpu>();
            var wakeStride = (uint)Unsafe.SizeOf<WaterWakeGpu>();

            for (var i = 0; i < frameCount; i++)
            {
                (paramsBuffers[i], paramsSrvs[i]) = CreateUploadStructuredBuffer(
                    paramsStride, (uint)maxParamsPerFrame, $"Fensalir.WaterParams[{i}]");
                (drawBuffers[i], drawSrvs[i]) = CreateUploadStructuredBuffer(
                    drawStride, (uint)maxDrawsPerFrame, $"Fensalir.WaterDraws[{i}]");
                (wakeBuffers[i], wakeSrvs[i]) = CreateUploadStructuredBuffer(
                    wakeStride, (uint)maxWakesPerFrame, $"Fensalir.WaterWakes[{i}]");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void BeginFrame(int frameSlotIndex)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        paramsCursors[frameSlotIndex] = 0;
        drawCursors[frameSlotIndex] = 0;
        wakeCursors[frameSlotIndex] = 0;
    }

    /// <summary>
    /// Records Sierra Water draws into <see cref="PbrMeshPass.HdrColor"/>.
    /// Captures one pre-water HDR snapshot per call, so overlapping water meshes should be
    /// submitted together in a single <see cref="Record"/> call.
    /// </summary>
    public void Record(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        BindlessSrv frameCameraSrv,
        BindlessSrv? frameLightingSrv,
        PbrMeshPass pbrPass,
        in WaterParamsGpu parameters,
        ReadOnlySpan<WaterDrawItem> draws,
        ReadOnlySpan<WaterWakeGpu> wakes = default,
        bool writeWaterDepth = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        if (!frameCameraSrv.IsValid)
        {
            throw new ArgumentException("frameCameraSrv must be a valid bindless SRV.", nameof(frameCameraSrv));
        }

        var hasValidDraw = false;
        for (var i = 0; i < draws.Length; i++)
        {
            ref readonly var d = ref draws[i];
            if (d.VertexSrv.IsValid && d.IndexSrv.IsValid && d.IndexCount > 0u)
            {
                hasValidDraw = true;
                break;
            }
        }

        if (!hasValidDraw)
        {
            return;
        }

        if (pbrPass.Width != Width || pbrPass.Height != Height)
        {
            throw new InvalidOperationException(
                $"WaterPass size ({Width}x{Height}) does not match PbrMeshPass size ({pbrPass.Width}x{pbrPass.Height}).");
        }

        var paramIdx = paramsCursors[frameSlotIndex];
        var drawBase = drawCursors[frameSlotIndex];
        var wakeBase = wakeCursors[frameSlotIndex];

        if (paramIdx + 1 > maxParamsPerFrame)
        {
            throw new InvalidOperationException(
                $"Exceeded WaterPass MaxParamsPerFrame ({maxParamsPerFrame}) for frame {frameSlotIndex}. Call BeginFrame(frameSlotIndex) at the start of each frame.");
        }
        if (drawBase + draws.Length > maxDrawsPerFrame)
        {
            throw new InvalidOperationException(
                $"Exceeded WaterPass MaxDrawsPerFrame ({maxDrawsPerFrame}) for frame {frameSlotIndex} " +
                $"(used={drawBase}, requested={draws.Length}). Call BeginFrame(frameSlotIndex) at the start of each frame.");
        }
        if (wakeBase + wakes.Length > maxWakesPerFrame)
        {
            throw new InvalidOperationException(
                $"Exceeded WaterPass MaxWakesPerFrame ({maxWakesPerFrame}) for frame {frameSlotIndex} " +
                $"(used={wakeBase}, requested={wakes.Length}). Call BeginFrame(frameSlotIndex) at the start of each frame.");
        }

        // Upload WaterParamsGpu slice.
        {
            var stride = Unsafe.SizeOf<WaterParamsGpu>();
            var buf = paramsBuffers[frameSlotIndex]!;
            var mapped = buf.Map<byte>(0, maxParamsPerFrame * stride);
            try
            {
                var dst = MemoryMarshal.Cast<byte, WaterParamsGpu>(mapped.Slice(paramIdx * stride, stride));
                dst[0] = parameters;
            }
            finally
            {
                buf.Unmap(0, null);
            }
        }

        // Upload WaterDrawGpu slice.
        {
            var stride = Unsafe.SizeOf<WaterDrawGpu>();
            var buf = drawBuffers[frameSlotIndex]!;
            var mapped = buf.Map<byte>(0, maxDrawsPerFrame * stride);
            try
            {
                var dst = MemoryMarshal.Cast<byte, WaterDrawGpu>(mapped.Slice(drawBase * stride, draws.Length * stride));
                for (var i = 0; i < draws.Length; i++)
                {
                    var world = draws[i].World ?? Matrix4x4.Identity;
                    var prevWorld = draws[i].PrevWorld ?? world;
                    var normalMatrix = draws[i].World is null
                        ? Matrix4x4.Identity
                        : (Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : Matrix4x4.Identity);
                    dst[i] = new WaterDrawGpu
                    {
                        World = world,
                        PrevWorld = prevWorld,
                        NormalMatrix = normalMatrix,
                    };
                }
            }
            finally
            {
                buf.Unmap(0, null);
            }
        }

        // Upload WaterWakeGpu slice.
        if (!wakes.IsEmpty)
        {
            var stride = Unsafe.SizeOf<WaterWakeGpu>();
            var buf = wakeBuffers[frameSlotIndex]!;
            var mapped = buf.Map<byte>(0, maxWakesPerFrame * stride);
            try
            {
                var dst = MemoryMarshal.Cast<byte, WaterWakeGpu>(mapped.Slice(wakeBase * stride, wakes.Length * stride));
                wakes.CopyTo(dst);
            }
            finally
            {
                buf.Unmap(0, null);
            }
        }

        paramsCursors[frameSlotIndex] = paramIdx + 1;
        drawCursors[frameSlotIndex] = drawBase + draws.Length;
        wakeCursors[frameSlotIndex] = wakeBase + wakes.Length;

        // Hazard-free HDR snapshot copy before binding HdrColor as RenderTarget.
        pbrPass.HdrColor.Transition(commandList, ResourceStates.CopySource);
        hdrSnapshot!.Transition(commandList, ResourceStates.CopyDest);
        commandList.CopyResource(hdrSnapshot.Resource, pbrPass.HdrColor.Resource);
        hdrSnapshot.Transition(commandList, ResourceStates.PixelShaderResource);

        BindlessSrv resolvedDepthSrv;
        if (writeWaterDepth)
        {
            EnsureDepthSnapshotAllocated();
            pbrPass.DepthTarget.Transition(commandList, ResourceStates.CopySource);
            depthSnapshot!.Transition(commandList, ResourceStates.CopyDest);
            commandList.CopyResource(depthSnapshot.Resource, pbrPass.DepthTarget.Resource);
            depthSnapshot.Transition(commandList, ResourceStates.PixelShaderResource);
            pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthWrite);

            pbrPass.HdrColor.Transition(commandList, ResourceStates.RenderTarget);
            pbrPass.VelocityTarget.Transition(commandList, ResourceStates.RenderTarget);
            commandList.OMSetRenderTargets([pbrPass.HdrRtv, pbrPass.VelocityRtv], pbrPass.DepthDsv);
            commandList.SetPipelineState(waterWriteDepthPso!);
            resolvedDepthSrv = depthSnapshotSrv;
        }
        else
        {
            pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthRead | ResourceStates.PixelShaderResource);
            pbrPass.HdrColor.Transition(commandList, ResourceStates.RenderTarget);
            commandList.OMSetRenderTargets(pbrPass.HdrRtv, pbrPass.DepthReadOnlyDsv);
            commandList.SetPipelineState(waterReadOnlyDepthPso!);
            resolvedDepthSrv = pbrPass.DepthSrv;
        }

        commandList.RSSetViewport(new Viewport(0, 0, Width, Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)Width, (int)Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);

        var root = new WaterRootConstants
        {
            FrameCameraSrv = frameCameraSrv.Index,
            FrameLightingSrv = frameLightingSrv is { IsValid: true } fl ? fl.Index : BindlessSrv.InvalidIndex,
            ParamsSrv = paramsSrvs[frameSlotIndex].Index,
            DrawSrv = drawSrvs[frameSlotIndex].Index,
            VertexSrv = draws[0].VertexSrv.Index,
            IndexSrv = draws[0].IndexSrv.Index,
            WakeSrv = wakeSrvs[frameSlotIndex].Index,
            HdrSnapshotSrv = hdrSnapshotSrv.Index,
            DepthSrv = resolvedDepthSrv.Index,
            AtlasSrv = atlasSrv.Index,
            WrapSamplerIdx = linearWrapSampler.Index,
            ClampSamplerIdx = linearClampSampler.Index,
            BaseIndex = draws[0].FirstIndex,
            DrawIndex = (uint)drawBase,
            ParamIndex = (uint)paramIdx,
            WakeOffset = (uint)wakeBase,
            WakeCount = (uint)wakes.Length,
            InvWidth = 1.0f / Width,
            InvHeight = 1.0f / Height,
            ViewportFlags = writeWaterDepth ? 1u : 0u,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 20, &root, 0);

        for (var i = 0; i < draws.Length; i++)
        {
            ref readonly var draw = ref draws[i];
            if (!draw.VertexSrv.IsValid || !draw.IndexSrv.IsValid || draw.IndexCount == 0u)
            {
                continue;
            }

            if (i > 0)
            {
                commandList.SetGraphicsRoot32BitConstant(0, draw.VertexSrv.Index, 4);
                commandList.SetGraphicsRoot32BitConstant(0, draw.IndexSrv.Index, 5);
                commandList.SetGraphicsRoot32BitConstant(0, draw.FirstIndex, 12);
                commandList.SetGraphicsRoot32BitConstant(0, (uint)(drawBase + i), 13);
            }

            commandList.DrawInstanced(draw.IndexCount, 1, 0, 0);
        }
    }

    public void Resize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        Resize((uint)width, (uint)height);
    }

    public void Resize(uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (width < 1u) throw new ArgumentOutOfRangeException(nameof(width), width, "width must be >= 1.");
        if (height < 1u) throw new ArgumentOutOfRangeException(nameof(height), height, "height must be >= 1.");
        if (width == Width && height == Height)
        {
            return;
        }

        var hadDepthSnapshot = depthSnapshot is not null;

        if (hdrSnapshotSrv.IsValid)
        {
            bindless.Retire(hdrSnapshotSrv);
            hdrSnapshotSrv = BindlessSrv.Invalid;
        }
        if (hdrSnapshot is not null)
        {
            bindless.RetireResource(hdrSnapshot);
            hdrSnapshot = null;
        }

        if (depthSnapshotSrv.IsValid)
        {
            bindless.Retire(depthSnapshotSrv);
            depthSnapshotSrv = BindlessSrv.Invalid;
        }
        if (depthSnapshot is not null)
        {
            bindless.RetireResource(depthSnapshot);
            depthSnapshot = null;
        }

        Width = width;
        Height = height;

        AllocateHdrSnapshot();
        if (hadDepthSnapshot)
        {
            EnsureDepthSnapshotAllocated();
        }
    }

    private void AllocateHdrSnapshot()
    {
        var hdrSnapDesc = ResourceDescription.Texture2D(
            PbrMeshPass.HdrFormat,
            Width,
            Height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.None);
        var hdrSnapRes = device.CreateCommittedResource(
            HeapType.Default,
            hdrSnapDesc,
            ResourceStates.CopyDest);
        var tracked = new D3D12TrackedResource(hdrSnapRes, ResourceStates.CopyDest, "Fensalir.WaterHdrSnapshot");
        try
        {
            hdrSnapshotSrv = bindless.AllocateSrv(hdrSnapRes, new ShaderResourceViewDescription
            {
                Format = PbrMeshPass.HdrFormat,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
            });
            hdrSnapshot = tracked;
        }
        catch
        {
            tracked.Dispose();
            throw;
        }
    }

    private void EnsureDepthSnapshotAllocated()
    {
        if (depthSnapshot is not null)
        {
            return;
        }

        var depthSnapDesc = ResourceDescription.Texture2D(
            PbrMeshPass.DepthTypelessFormat,
            Width,
            Height,
            arraySize: 1,
            mipLevels: 1,
            sampleCount: 1,
            sampleQuality: 0,
            flags: ResourceFlags.None);
        var res = device.CreateCommittedResource(
            HeapType.Default,
            depthSnapDesc,
            ResourceStates.CopyDest);
        var tracked = new D3D12TrackedResource(res, ResourceStates.CopyDest, "Fensalir.WaterDepthSnapshot");
        try
        {
            depthSnapshotSrv = bindless.AllocateSrv(res, new ShaderResourceViewDescription
            {
                Format = PbrMeshPass.DepthSrvFormat,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
            });
            depthSnapshot = tracked;
        }
        catch
        {
            tracked.Dispose();
            throw;
        }
    }

    private (ID3D12Resource Buffer, BindlessSrv Srv) CreateUploadStructuredBuffer(
        uint stride,
        uint capacity,
        string name)
    {
        var byteSize = (ulong)stride * capacity;
        var buf = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(byteSize),
            ResourceStates.GenericRead);
        buf.Name = name;
        try
        {
            var srv = bindless.AllocateSrv(buf, new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = capacity,
                    StructureByteStride = stride,
                },
            });
            return (buf, srv);
        }
        catch
        {
            buf.Dispose();
            throw;
        }
    }

    private (ID3D12Resource Texture, BindlessSrv Srv) CreateAndUploadSurfaceAtlas()
    {
        var mips = BuildSurfaceAtlasMips();
        var texDesc = ResourceDescription.Texture2D(
            Format.R8G8B8A8_UNorm,
            AtlasSize,
            AtlasSize,
            arraySize: 1,
            mipLevels: AtlasMipCount,
            sampleCount: 1,
            sampleQuality: 0);

        var texResource = device.CreateCommittedResource(
            HeapType.Default,
            texDesc,
            ResourceStates.CopyDest);
        texResource.Name = "Fensalir.WaterSurfaceAtlas";

        var footprints = new PlacedSubresourceFootPrint[mips.Count];
        ulong uploadCursor = 0;
        for (var mip = 0; mip < mips.Count; mip++)
        {
            var (_, mw, mh) = mips[mip];
            var rowBytes = (ulong)mw * 4UL;
            var alignedRowPitch = (rowBytes + 255UL) & ~255UL;
            uploadCursor = (uploadCursor + 511UL) & ~511UL;

            footprints[mip] = new PlacedSubresourceFootPrint
            {
                Offset = uploadCursor,
                Footprint = new SubresourceFootPrint(Format.R8G8B8A8_UNorm, (uint)mw, (uint)mh, 1, (uint)alignedRowPitch),
            };
            uploadCursor += alignedRowPitch * (ulong)mh;
        }

        ID3D12Resource? uploadBuf = null;
        var srv = BindlessSrv.Invalid;
        var cmdClosed = false;

        using var uploadAllocator = device.CreateCommandAllocator(CommandListType.Direct);
        using var uploadCmd = device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Direct,
            uploadAllocator);
        uploadCmd.Name = "Fensalir.WaterAtlasUpload";

        try
        {
            uploadBuf = device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(uploadCursor),
                ResourceStates.GenericRead);
            uploadBuf.Name = "Fensalir.WaterSurfaceAtlas.Upload";

            var mapped = (byte*)uploadBuf.Map<byte>(0);
            try
            {
                for (var mip = 0; mip < mips.Count; mip++)
                {
                    var (data, mw, mh) = mips[mip];
                    var fp = footprints[mip];
                    var rowBytes = mw * 4;
                    var pitch = (int)fp.Footprint.RowPitch;
                    var dstBase = mapped + fp.Offset;
                    var src = data.AsSpan();
                    for (var y = 0; y < mh; y++)
                    {
                        src.Slice(y * rowBytes, rowBytes)
                            .CopyTo(new Span<byte>(dstBase + y * pitch, rowBytes));
                    }
                }
            }
            finally
            {
                uploadBuf.Unmap(0, null);
            }

            for (uint mip = 0; mip < (uint)mips.Count; mip++)
            {
                var srcLoc = new TextureCopyLocation(uploadBuf, footprints[mip]);
                var dstLoc = new TextureCopyLocation(texResource, mip);
                uploadCmd.CopyTextureRegion(dstLoc, 0, 0, 0, srcLoc, null);
            }

            uploadCmd.ResourceBarrier(ResourceBarrier.BarrierTransition(
                texResource,
                ResourceStates.CopyDest,
                ResourceStates.PixelShaderResource));

            uploadCmd.Close();
            cmdClosed = true;
            fensalirDevice.DirectQueue.ExecuteCommandList(uploadCmd);
            fensalirDevice.WaitForIdle();

            srv = bindless.AllocateSrv(texResource, new ShaderResourceViewDescription
            {
                Format = Format.R8G8B8A8_UNorm,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = AtlasMipCount },
            });

            return (texResource, srv);
        }
        catch
        {
            if (!cmdClosed)
            {
                try { uploadCmd.Close(); } catch { }
            }

            if (srv.IsValid) bindless.Free(srv);
            texResource.Dispose();
            throw;
        }
        finally
        {
            uploadBuf?.Dispose();
        }
    }

    /// <summary>
    /// Builds the periodic 256x256 linear RGBA8 surface atlas plus 2x2 periodic box-filter mip chain (9 mips: 256..1):
    /// RG = central-difference wave slopes (0.5 neutral), B = multi-octave warped wave height,
    /// A = 16x16 Voronoi cellular bubble-edge distance (d2 - d1) for lacy Alpine foam.
    /// Ported verbatim from <c>SionWaterRenderer.BuildSurfaceAtlas()</c> (Sierra Water MIT).
    /// </summary>
    public static List<(byte[] Data, int Width, int Height)> BuildSurfaceAtlasMips()
    {
        const int n = AtlasSize;
        const int m = n - 1;
        const int size = n * n;

        var seed = 0x719cadau;
        float NextRand()
        {
            seed = unchecked(seed * 1664525u + 1013904223u);
            return seed / 4294967296f;
        }

        var random = new float[size];
        var foamX = new float[256];
        var foamY = new float[256];
        for (var i = 0; i < size; i++) random[i] = NextRand();
        for (var i = 0; i < 256; i++) foamX[i] = NextRand();
        for (var i = 0; i < 256; i++) foamY[i] = NextRand();

        float Tile(float x, float y, int cells, int offset)
        {
            x *= cells;
            y *= cells;
            var ix = (int)MathF.Floor(x);
            var iy = (int)MathF.Floor(y);
            var wrap = cells - 1;
            var a = ((ix & wrap) + offset) & m;
            var b = (((ix + 1) & wrap) + offset) & m;
            var c = (iy & wrap) * n;
            var d = ((iy + 1) & wrap) * n;
            var fx = x - ix;
            var fy = y - iy;
            fx = fx * fx * (3f - 2f * fx);
            fy = fy * fy * (3f - 2f * fy);
            var r0 = random[c + a] * (1f - fx) + random[c + b] * fx;
            var r1 = random[d + a] * (1f - fx) + random[d + b] * fx;
            return r0 * (1f - fy) + r1 * fy;
        }

        float BubbleEdge(float x, float y)
        {
            x *= 16f;
            y *= 16f;
            var ix = (int)MathF.Floor(x);
            var iy = (int)MathF.Floor(y);
            var d1 = 10f;
            var d2 = 10f;
            for (var j = iy - 1; j <= iy + 1; j++)
            {
                var jw = (j & 15) * 16;
                for (var i = ix - 1; i <= ix + 1; i++)
                {
                    var p = (i & 15) + jw;
                    var dx = i + foamX[p] - x;
                    var dy = j + foamY[p] - y;
                    var distSq = dx * dx + dy * dy;
                    if (distSq < d1)
                    {
                        d2 = d1;
                        d1 = distSq;
                    }
                    else if (distSq < d2)
                    {
                        d2 = distSq;
                    }
                }
            }
            return MathF.Sqrt(d2) - MathF.Sqrt(d1);
        }

        static byte PackByte(float v) => (byte)Math.Clamp((int)MathF.Round(255f * v), 0, 255);

        var data = new byte[size * 4];
        var height = new float[size];
        for (var i = 0; i < size; i++)
        {
            var u = (i & m) / (float)n;
            var v = (i >> 8) / (float)n;
            var x = u + 0.066f * Tile(u, v, 8, 0) + 0.012f * Tile(u, v, 16, 16);
            var y = v + 0.065f * Tile(u, v, 8, 32) + 0.012f * Tile(u, v, 16, 48);
            var a = Tile(x, y, 4, 60);
            var b = Tile(x, y, 8, 64);
            var c = Tile(x, y, 16, 72);
            var d = Tile(x, y, 32, 88);
            var e = Tile(x, y, 64, 120);
            height[i] = 0.43f * b + 0.33f * c + 0.17f * d + 0.07f * e;
            data[4 * i + 2] = PackByte(a * 0.41f + b * 0.29f + c * 0.19f + d * 0.18f + e * 0.13f - 0.1f);
            data[4 * i + 3] = PackByte(BubbleEdge(x, y) * 1.64f);
        }

        for (var i = 0; i < size; i++)
        {
            var row = i & ~m;
            var dx = height[row + ((i + 1) & m)] - height[row + ((i - 1) & m)];
            var dz = height[(i + n) & (size - 1)] - height[(i - n) & (size - 1)];
            data[4 * i] = PackByte(0.5f - dx * 3.6f);
            data[4 * i + 1] = PackByte(0.5f - dz * 3.6f);
        }

        var chain = new List<(byte[] Data, int Width, int Height)>(AtlasMipCount)
        {
            (data, n, n),
        };

        var prev = data;
        var pw = n;
        var ph = n;
        for (var mip = 1; mip < AtlasMipCount; mip++)
        {
            var nw = Math.Max(1, pw >> 1);
            var nh = Math.Max(1, ph >> 1);
            var next = new byte[nw * nh * 4];
            var maskW = pw - 1;
            var maskH = ph - 1;

            for (var y = 0; y < nh; y++)
            {
                var sy0 = (y * 2) & maskH;
                var sy1 = (sy0 + 1) & maskH;
                for (var x = 0; x < nw; x++)
                {
                    var sx0 = (x * 2) & maskW;
                    var sx1 = (sx0 + 1) & maskW;

                    var i00 = (sy0 * pw + sx0) * 4;
                    var i10 = (sy0 * pw + sx1) * 4;
                    var i01 = (sy1 * pw + sx0) * 4;
                    var i11 = (sy1 * pw + sx1) * 4;
                    var dst = (y * nw + x) * 4;

                    next[dst + 0] = (byte)((prev[i00 + 0] + prev[i10 + 0] + prev[i01 + 0] + prev[i11 + 0] + 2) >> 2);
                    next[dst + 1] = (byte)((prev[i00 + 1] + prev[i10 + 1] + prev[i01 + 1] + prev[i11 + 1] + 2) >> 2);
                    next[dst + 2] = (byte)((prev[i00 + 2] + prev[i10 + 2] + prev[i01 + 2] + prev[i11 + 2] + 2) >> 2);
                    next[dst + 3] = (byte)((prev[i00 + 3] + prev[i10 + 3] + prev[i01 + 3] + prev[i11 + 3] + 2) >> 2);
                }
            }

            chain.Add((next, nw, nh));
            prev = next;
            pw = nw;
            ph = nh;
        }

        return chain;
    }

    private static GraphicsPipelineStateDescription CreatePsoDesc(
        ID3D12RootSignature rootSignature,
        byte[] vsBytecode,
        byte[] psBytecode,
        bool writeDepthAndVelocity)
    {
        var depth = DepthStencilDescription.Default;
        depth.DepthEnable = true;
        depth.DepthWriteMask = writeDepthAndVelocity ? DepthWriteMask.All : DepthWriteMask.Zero;
        depth.DepthFunc = ComparisonFunction.GreaterEqual;

        Format[] rtFormats = writeDepthAndVelocity
            ? [PbrMeshPass.HdrFormat, PbrMeshPass.VelocityFormat]
            : [PbrMeshPass.HdrFormat];

        return new GraphicsPipelineStateDescription
        {
            RootSignature = rootSignature,
            VertexShader = vsBytecode,
            PixelShader = psBytecode,
            BlendState = BlendDescription.Opaque,
            SampleMask = uint.MaxValue,
            RasterizerState = new RasterizerDescription
            {
                FillMode = FillMode.Solid,
                CullMode = CullMode.Back,
                FrontCounterClockwise = true,
                DepthClipEnable = true,
            },
            DepthStencilState = depth,
            InputLayout = new InputLayoutDescription([]),
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = rtFormats,
            DepthStencilFormat = PbrMeshPass.DepthFormat,
            SampleDescription = new SampleDescription(1, 0),
        };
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
            if (wakeSrvs[i].IsValid)
            {
                bindless.Retire(wakeSrvs[i]);
                wakeSrvs[i] = BindlessSrv.Invalid;
            }
            bindless.RetireResource(wakeBuffers[i]);
            wakeBuffers[i] = null;

            if (drawSrvs[i].IsValid)
            {
                bindless.Retire(drawSrvs[i]);
                drawSrvs[i] = BindlessSrv.Invalid;
            }
            bindless.RetireResource(drawBuffers[i]);
            drawBuffers[i] = null;

            if (paramsSrvs[i].IsValid)
            {
                bindless.Retire(paramsSrvs[i]);
                paramsSrvs[i] = BindlessSrv.Invalid;
            }
            bindless.RetireResource(paramsBuffers[i]);
            paramsBuffers[i] = null;
        }

        if (depthSnapshotSrv.IsValid)
        {
            bindless.Retire(depthSnapshotSrv);
            depthSnapshotSrv = BindlessSrv.Invalid;
        }
        bindless.RetireResource(depthSnapshot);
        depthSnapshot = null;

        if (hdrSnapshotSrv.IsValid)
        {
            bindless.Retire(hdrSnapshotSrv);
            hdrSnapshotSrv = BindlessSrv.Invalid;
        }
        bindless.RetireResource(hdrSnapshot);
        hdrSnapshot = null;

        if (atlasSrv.IsValid) bindless.Retire(atlasSrv);
        bindless.RetireResource(atlasTexture);

        if (linearClampSampler.IsValid) bindless.Retire(linearClampSampler);
        if (linearWrapSampler.IsValid) bindless.Retire(linearWrapSampler);

        bindless.RetireResource(waterWriteDepthPso);
        bindless.RetireResource(waterReadOnlyDepthPso);
    }
}
