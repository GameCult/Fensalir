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
/// Port of Rust to Dust's terrain baking &amp; CDLOD rendering pipeline:
/// <list type="bullet">
/// <item><c>TerrainTileBake.cs.hlsl</c>: 388x388 delta height/roughness/scorch + albedo (10 brush kinds).</item>
/// <item><c>TerrainLeadrBake.cs.hlsl</c>: Full mip-chain LEADR slope moments (<c>m1</c> RG16F, <c>m2</c> RGBA16F) with strict PSD guard.</item>
/// <item><c>TerrainSurface.{vs,ps}.hlsl</c>: CDLOD geomorph + 2:1 edge snap + LEADR roughness broadening/AO + 4-split PSSM + IBL + 4-RT G-Buffer MRT.</item>
/// </list>
/// </summary>
public sealed unsafe class TerrainPass : IDisposable
{
    public const uint DefaultDeltaTexSize = 388;
    public const uint DefaultInnerSpan = 384;
    public const float DefaultGutterStart = 2.0f;
    public const float DefaultGutterCenter = 2.5f;
    public const uint DefaultLeadrSize = 256;
    public const uint DefaultPatchQuads = 64;
    public const uint MaxBrushes = 256;
    public const int DefaultMaxSurfaceSlicesPerFrame = 128;
    public const int DefaultMaxBakeSlicesPerFrame = 32;
    private const int BrushCapacityPerFrame = (int)MaxBrushes * 4;

    public const Format DeltaHeightFormat = Format.R16G16B16A16_Float;
    public const Format DeltaAlbedoFormat = Format.R8G8B8A8_UNorm;
    public const Format LeadrM1Format = Format.R16G16_Float;
    public const Format LeadrM2Format = Format.R16G16B16A16_Float;

    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? tileBakePso;
    private readonly ID3D12PipelineState? leadrBakePso;
    private readonly ID3D12PipelineState? depthPrepassPso;
    private readonly ID3D12PipelineState? surfacePso;
    private readonly ID3D12PipelineState? surfacePrepassShadedPso;

    private BindlessSampler linearClampSampler = BindlessSampler.Invalid;
    private BindlessSampler anisoWrapSampler = BindlessSampler.Invalid;

    private readonly D3D12TrackedResource? patchVertexBuffer;
    private readonly BindlessSrv patchVertexSrv = BindlessSrv.Invalid;
    private readonly D3D12TrackedResource? patchIndexBuffer;
    private readonly BindlessSrv patchIndexSrv = BindlessSrv.Invalid;
    private readonly uint patchIndexCount;
    private readonly uint patchQuads;

    private readonly D3D12TrackedResource? deltaHeightTex;
    private readonly BindlessSrv deltaHeightSrv = BindlessSrv.Invalid;
    private readonly BindlessUav deltaHeightUav = BindlessUav.Invalid;
    private readonly D3D12TrackedResource? deltaAlbedoTex;
    private readonly BindlessSrv deltaAlbedoSrv = BindlessSrv.Invalid;
    private readonly BindlessUav deltaAlbedoUav = BindlessUav.Invalid;

    private readonly D3D12TrackedResource? leadrM1Tex;
    private readonly BindlessSrv leadrM1Srv = BindlessSrv.Invalid;
    private readonly BindlessUav[] leadrM1MipUavs;
    private readonly D3D12TrackedResource? leadrM2Tex;
    private readonly BindlessSrv leadrM2Srv = BindlessSrv.Invalid;
    private readonly BindlessUav[] leadrM2MipUavs;

    private readonly ID3D12Resource?[] tileBakeParamsBuffers;
    private readonly BindlessSrv[] tileBakeParamsSrvs;
    private readonly int[] tileBakeSliceCursors;
    private readonly ID3D12Resource?[] brushBuffers;
    private readonly BindlessSrv[] brushSrvs;
    private readonly int[] brushCursors;
    private readonly ID3D12Resource?[] leadrParamsBuffers;
    private readonly BindlessSrv[] leadrParamsSrvs;
    private readonly int[] leadrBakeSliceCursors;
    private readonly ID3D12Resource?[] surfaceParamsBuffers;
    private readonly BindlessSrv[] surfaceParamsSrvs;
    private readonly int[] surfaceSliceCursors;

    private readonly int frameCount;
    private readonly int maxSurfaceSlicesPerFrame;
    private readonly int maxBakeSlicesPerFrame;
    private bool disposed;

    public uint DeltaTexSize { get; }
    public uint LeadrSize { get; }
    public uint LeadrMipCount { get; }
    public D3D12TrackedResource DeltaHeightTexture => deltaHeightTex!;
    public D3D12TrackedResource DeltaAlbedoTexture => deltaAlbedoTex!;
    public D3D12TrackedResource LeadrM1Texture => leadrM1Tex!;
    public D3D12TrackedResource LeadrM2Texture => leadrM2Tex!;
    public BindlessSrv DeltaHeightSrv => deltaHeightSrv;
    public BindlessSrv DeltaAlbedoSrv => deltaAlbedoSrv;
    public BindlessSrv LeadrM1Srv => leadrM1Srv;
    public BindlessSrv LeadrM2Srv => leadrM2Srv;
    public uint PatchQuads => patchQuads;
    public int MaxSurfaceSlicesPerFrame => maxSurfaceSlicesPerFrame;

    public TerrainPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint deltaTexSize = DefaultDeltaTexSize,
        uint leadrSize = DefaultLeadrSize,
        uint patchQuads = DefaultPatchQuads,
        int frameCount = FrameRing.DefaultFrameCount,
        int maxSurfaceSlicesPerFrame = DefaultMaxSurfaceSlicesPerFrame,
        int maxBakeSlicesPerFrame = DefaultMaxBakeSlicesPerFrame)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "frameCount must be >= 1.");
        }
        if (maxSurfaceSlicesPerFrame < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSurfaceSlicesPerFrame), maxSurfaceSlicesPerFrame, "maxSurfaceSlicesPerFrame must be >= 1.");
        }
        if (maxBakeSlicesPerFrame < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBakeSlicesPerFrame), maxBakeSlicesPerFrame, "maxBakeSlicesPerFrame must be >= 1.");
        }

        DeltaTexSize = Math.Max(16u, deltaTexSize);
        LeadrSize = Math.Max(16u, leadrSize);
        LeadrMipCount = ComputeMipCount(LeadrSize);
        this.patchQuads = Math.Max(4u, patchQuads);
        this.frameCount = frameCount;
        this.maxSurfaceSlicesPerFrame = maxSurfaceSlicesPerFrame;
        this.maxBakeSlicesPerFrame = maxBakeSlicesPerFrame;

        leadrM1MipUavs = new BindlessUav[LeadrMipCount];
        leadrM2MipUavs = new BindlessUav[LeadrMipCount];
        Array.Fill(leadrM1MipUavs, BindlessUav.Invalid);
        Array.Fill(leadrM2MipUavs, BindlessUav.Invalid);

        tileBakeParamsBuffers = new ID3D12Resource?[frameCount];
        tileBakeParamsSrvs = new BindlessSrv[frameCount * maxBakeSlicesPerFrame];
        tileBakeSliceCursors = new int[frameCount];
        brushBuffers = new ID3D12Resource?[frameCount];
        brushSrvs = new BindlessSrv[frameCount];
        brushCursors = new int[frameCount];
        leadrParamsBuffers = new ID3D12Resource?[frameCount * LeadrMipCount];
        leadrParamsSrvs = new BindlessSrv[frameCount * (int)LeadrMipCount * maxBakeSlicesPerFrame];
        leadrBakeSliceCursors = new int[frameCount];
        surfaceParamsBuffers = new ID3D12Resource?[frameCount];
        surfaceParamsSrvs = new BindlessSrv[frameCount * maxSurfaceSlicesPerFrame];
        surfaceSliceCursors = new int[frameCount];
        Array.Fill(tileBakeParamsSrvs, BindlessSrv.Invalid);
        Array.Fill(brushSrvs, BindlessSrv.Invalid);
        Array.Fill(leadrParamsSrvs, BindlessSrv.Invalid);
        Array.Fill(surfaceParamsSrvs, BindlessSrv.Invalid);

        try
        {
            var device = fensalirDevice.Device;
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();

            var tileBakeCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "TerrainTileBake.cs.hlsl"), "main", DxcShaderCompiler.DefaultComputeProfile);
            var leadrBakeCs = compiler.LoadOrCompile(Path.Combine(shaderDir, "TerrainLeadrBake.cs.hlsl"), "main", DxcShaderCompiler.DefaultComputeProfile);
            var surfaceVs = compiler.LoadOrCompile(Path.Combine(shaderDir, "TerrainSurface.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var surfacePs = compiler.LoadOrCompile(Path.Combine(shaderDir, "TerrainSurface.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

            tileBakePso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = tileBakeCs.ToArray(),
            });
            tileBakePso.Name = "Fensalir.TerrainTileBakePso";

            leadrBakePso = device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                ComputeShader = leadrBakeCs.ToArray(),
            });
            leadrBakePso.Name = "Fensalir.TerrainLeadrBakePso";

            var reverseZWrite = DepthStencilDescription.Default;
            reverseZWrite.DepthFunc = ComparisonFunction.GreaterEqual;

            var reverseZReadOnly = DepthStencilDescription.Default;
            reverseZReadOnly.DepthWriteMask = DepthWriteMask.Zero;
            reverseZReadOnly.DepthFunc = ComparisonFunction.GreaterEqual;

            GraphicsPipelineStateDescription CreateSurfacePsoDesc(DepthStencilDescription depthState) => new()
            {
                RootSignature = bindless.RootSignature,
                VertexShader = surfaceVs.ToArray(),
                PixelShader = surfacePs.ToArray(),
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = new RasterizerDescription
                {
                    FillMode = FillMode.Solid,
                    CullMode = CullMode.Back,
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

            surfacePso = device.CreateGraphicsPipelineState(CreateSurfacePsoDesc(reverseZWrite));
            surfacePso.Name = "Fensalir.TerrainSurfacePso";

            surfacePrepassShadedPso = device.CreateGraphicsPipelineState(CreateSurfacePsoDesc(reverseZReadOnly));
            surfacePrepassShadedPso.Name = "Fensalir.TerrainSurfacePrepassShadedPso";

            depthPrepassPso = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = surfaceVs.ToArray(),
                PixelShader = null,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = new RasterizerDescription
                {
                    FillMode = FillMode.Solid,
                    CullMode = CullMode.Back,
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
            depthPrepassPso.Name = "Fensalir.TerrainDepthPrepassPso";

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

            (patchVertexBuffer, patchVertexSrv, patchIndexBuffer, patchIndexSrv, patchIndexCount) =
                BuildPatchGridBuffers(device, this.patchQuads);

            // Delta height & albedo tile textures (388x388)
            var dhRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(DeltaHeightFormat, DeltaTexSize, DeltaTexSize, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            deltaHeightTex = new D3D12TrackedResource(dhRes, ResourceStates.Common, "Fensalir.TerrainDeltaHeight");
            deltaHeightSrv = bindless.AllocateSrv(dhRes, new ShaderResourceViewDescription
            {
                Format = DeltaHeightFormat,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 },
            });
            deltaHeightUav = bindless.AllocateUav(dhRes, null, new UnorderedAccessViewDescription
            {
                Format = DeltaHeightFormat,
                ViewDimension = UnorderedAccessViewDimension.Texture2D,
                Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
            });

            var daRes = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(DeltaAlbedoFormat, DeltaTexSize, DeltaTexSize, 1, 1, 1, 0, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            deltaAlbedoTex = new D3D12TrackedResource(daRes, ResourceStates.Common, "Fensalir.TerrainDeltaAlbedo");
            deltaAlbedoSrv = bindless.AllocateSrv(daRes, new ShaderResourceViewDescription
            {
                Format = DeltaAlbedoFormat,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 },
            });
            deltaAlbedoUav = bindless.AllocateUav(daRes, null, new UnorderedAccessViewDescription
            {
                Format = DeltaAlbedoFormat,
                ViewDimension = UnorderedAccessViewDimension.Texture2D,
                Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
            });

            // LEADR mip pyramids (M1=RG16F, M2=RGBA16F)
            var m1Res = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(LeadrM1Format, LeadrSize, LeadrSize, 1, (ushort)LeadrMipCount, 1, 0, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            leadrM1Tex = new D3D12TrackedResource(m1Res, ResourceStates.Common, "Fensalir.TerrainLeadrM1");
            leadrM1Srv = bindless.AllocateSrv(m1Res, new ShaderResourceViewDescription
            {
                Format = LeadrM1Format,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = LeadrMipCount, MostDetailedMip = 0 },
            });

            var m2Res = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(LeadrM2Format, LeadrSize, LeadrSize, 1, (ushort)LeadrMipCount, 1, 0, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.Common);
            leadrM2Tex = new D3D12TrackedResource(m2Res, ResourceStates.Common, "Fensalir.TerrainLeadrM2");
            leadrM2Srv = bindless.AllocateSrv(m2Res, new ShaderResourceViewDescription
            {
                Format = LeadrM2Format,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = LeadrMipCount, MostDetailedMip = 0 },
            });

            for (uint mip = 0; mip < LeadrMipCount; mip++)
            {
                leadrM1MipUavs[mip] = bindless.AllocateUav(m1Res, null, new UnorderedAccessViewDescription
                {
                    Format = LeadrM1Format,
                    ViewDimension = UnorderedAccessViewDimension.Texture2D,
                    Texture2D = new Texture2DUnorderedAccessView { MipSlice = mip },
                });
                leadrM2MipUavs[mip] = bindless.AllocateUav(m2Res, null, new UnorderedAccessViewDescription
                {
                    Format = LeadrM2Format,
                    ViewDimension = UnorderedAccessViewDimension.Texture2D,
                    Texture2D = new Texture2DUnorderedAccessView { MipSlice = mip },
                });
            }

            // Per-frame upload parameter buffers
            var surfaceStride = (ulong)Unsafe.SizeOf<TerrainSurfaceParamsGpu>();
            var tileBakeStride = (ulong)Unsafe.SizeOf<TerrainTileBakeParamsGpu>();
            var leadrStride = (ulong)Unsafe.SizeOf<TerrainLeadrBakeParamsGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var tbBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(tileBakeStride * (ulong)maxBakeSlicesPerFrame),
                    ResourceStates.GenericRead);
                tbBuf.Name = $"Fensalir.TerrainTileBakeParams[{i}]";
                tileBakeParamsBuffers[i] = tbBuf;
                for (var s = 0; s < maxBakeSlicesPerFrame; s++)
                {
                    tileBakeParamsSrvs[i * maxBakeSlicesPerFrame + s] = bindless.AllocateSrv(tbBuf, new ShaderResourceViewDescription
                    {
                        Format = Format.Unknown,
                        ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                        Shader4ComponentMapping = ShaderComponentMapping.Default,
                        Buffer = new BufferShaderResourceView
                        {
                            FirstElement = (uint)s,
                            NumElements = 1,
                            StructureByteStride = (uint)tileBakeStride,
                        },
                    });
                }

                (brushBuffers[i], brushSrvs[i]) = CreateUploadStructBuffer<TerrainBrushGpu>(
                    device, (uint)BrushCapacityPerFrame, $"Fensalir.TerrainBrushes[{i}]");

                var surfaceBuf = device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(surfaceStride * (ulong)maxSurfaceSlicesPerFrame),
                    ResourceStates.GenericRead);
                surfaceBuf.Name = $"Fensalir.TerrainSurfaceParams[{i}]";
                surfaceParamsBuffers[i] = surfaceBuf;
                for (var s = 0; s < maxSurfaceSlicesPerFrame; s++)
                {
                    surfaceParamsSrvs[i * maxSurfaceSlicesPerFrame + s] = bindless.AllocateSrv(surfaceBuf, new ShaderResourceViewDescription
                    {
                        Format = Format.Unknown,
                        ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                        Shader4ComponentMapping = ShaderComponentMapping.Default,
                        Buffer = new BufferShaderResourceView
                        {
                            FirstElement = (uint)s,
                            NumElements = 1,
                            StructureByteStride = (uint)surfaceStride,
                        },
                    });
                }

                for (uint mip = 0; mip < LeadrMipCount; mip++)
                {
                    var idx = i * (int)LeadrMipCount + (int)mip;
                    var lbBuf = device.CreateCommittedResource(
                        HeapType.Upload,
                        ResourceDescription.Buffer(leadrStride * (ulong)maxBakeSlicesPerFrame),
                        ResourceStates.GenericRead);
                    lbBuf.Name = $"Fensalir.TerrainLeadrParams[{i},{mip}]";
                    leadrParamsBuffers[idx] = lbBuf;
                    for (var s = 0; s < maxBakeSlicesPerFrame; s++)
                    {
                        leadrParamsSrvs[idx * maxBakeSlicesPerFrame + s] = bindless.AllocateSrv(lbBuf, new ShaderResourceViewDescription
                        {
                            Format = Format.Unknown,
                            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                            Shader4ComponentMapping = ShaderComponentMapping.Default,
                            Buffer = new BufferShaderResourceView
                            {
                                FirstElement = (uint)s,
                                NumElements = 1,
                                StructureByteStride = (uint)leadrStride,
                            },
                        });
                    }
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void RecordTileBake(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        Vector2 tileOriginXz,
        float tileSize,
        ReadOnlySpan<TerrainBrushGpu> brushes,
        Vector3 clearAlbedoLinear,
        bool isSion = true,
        BindlessSrv? baseDemSrv = null,
        Vector4? demInfo = null,
        uint innerSpan = DefaultInnerSpan,
        float gutterStart = DefaultGutterStart)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        if (brushes.Length > MaxBrushes)
        {
            throw new ArgumentOutOfRangeException(nameof(brushes), brushes.Length, $"MaxBrushes is {MaxBrushes}.");
        }

        var bakeSlice = tileBakeSliceCursors[frameSlotIndex];
        if (bakeSlice >= maxBakeSlicesPerFrame)
        {
            throw new InvalidOperationException(
                $"TerrainPass tile-bake slice capacity exceeded on frame slot {frameSlotIndex}: " +
                $"cursor={bakeSlice}, maxBakeSlicesPerFrame={maxBakeSlicesPerFrame}. " +
                $"Call BeginFrame(frameSlotIndex) once per frame slot or construct TerrainPass with a larger maxBakeSlicesPerFrame.");
        }

        var brushStart = brushCursors[frameSlotIndex];
        if (brushes.Length > BrushCapacityPerFrame - brushStart)
        {
            throw new InvalidOperationException(
                $"TerrainPass brush buffer capacity exceeded on frame slot {frameSlotIndex}: " +
                $"requested {brushes.Length} at cursor {brushStart}, capacity={BrushCapacityPerFrame}. " +
                $"Call BeginFrame(frameSlotIndex) once per frame slot.");
        }

        tileBakeSliceCursors[frameSlotIndex] = bakeSlice + 1;
        brushCursors[frameSlotIndex] = brushStart + brushes.Length;

        var paramsData = new TerrainTileBakeParamsGpu
        {
            TileOriginAndSpan = new Vector4(tileOriginXz.X, tileOriginXz.Y, tileSize, innerSpan),
            BaseColorAndGutter = new Vector4(clearAlbedoLinear.X, clearAlbedoLinear.Y, clearAlbedoLinear.Z, gutterStart),
            DemInfo = demInfo ?? new Vector4(0f, 0f, tileSize, 0f),
            BrushStart = (uint)brushStart,
            BrushCount = (uint)brushes.Length,
            TexSize = DeltaTexSize,
            IsSion = isSion ? 1u : 0u,
        };
        WriteUploadAt(tileBakeParamsBuffers[frameSlotIndex]!, bakeSlice, paramsData);
        if (brushes.Length > 0)
        {
            WriteUploadSpanAt(brushBuffers[frameSlotIndex]!, brushStart, brushes);
        }

        deltaHeightTex!.Transition(commandList, ResourceStates.UnorderedAccess);
        deltaAlbedoTex!.Transition(commandList, ResourceStates.UnorderedAccess);

        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(tileBakePso!);

        var rc = new TileBakeRootConstants
        {
            ParamsSrv = tileBakeParamsSrvs[frameSlotIndex * maxBakeSlicesPerFrame + bakeSlice].Index,
            BrushBufferSrv = brushSrvs[frameSlotIndex].Index,
            BaseDemSrv = (baseDemSrv ?? BindlessSrv.Invalid).Index,
            DeltaHeightUav = deltaHeightUav.Index,
            DeltaAlbedoUav = deltaAlbedoUav.Index,
            LinearClampSampler = linearClampSampler.Index,
        };
        commandList.SetComputeRoot32BitConstants(0, 6, &rc, 0);

        var groups = (DeltaTexSize + 7u) / 8u;
        commandList.Dispatch(groups, groups, 1);

        commandList.ResourceBarrierUnorderedAccessView(deltaHeightTex.Resource);
        commandList.ResourceBarrierUnorderedAccessView(deltaAlbedoTex.Resource);
        deltaHeightTex.Transition(commandList, ResourceStates.AllShaderResource);
        deltaAlbedoTex.Transition(commandList, ResourceStates.AllShaderResource);
    }

    public void RecordLeadrBake(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        BindlessSrv baseDemSrv,
        Vector4 demInfo,
        uint subSamples = 2,
        bool isOuterAlps = false,
        BindlessSrv? srcMaskSrv = null)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var leadrBakeSlice = leadrBakeSliceCursors[frameSlotIndex];
        if (leadrBakeSlice >= maxBakeSlicesPerFrame)
        {
            throw new InvalidOperationException(
                $"TerrainPass LEADR-bake slice capacity exceeded on frame slot {frameSlotIndex}: " +
                $"cursor={leadrBakeSlice}, maxBakeSlicesPerFrame={maxBakeSlicesPerFrame}. " +
                $"Call BeginFrame(frameSlotIndex) once per frame slot or construct TerrainPass with a larger maxBakeSlicesPerFrame.");
        }
        leadrBakeSliceCursors[frameSlotIndex] = leadrBakeSlice + 1;

        leadrM1Tex!.Transition(commandList, ResourceStates.UnorderedAccess);
        leadrM2Tex!.Transition(commandList, ResourceStates.UnorderedAccess);

        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(leadrBakePso!);

        var dstW = LeadrSize;
        var dstH = LeadrSize;
        for (uint mip = 0; mip < LeadrMipCount; mip++)
        {
            var srcW = Math.Max(1u, dstW * 2u);
            var srcH = Math.Max(1u, dstH * 2u);
            var bufIdx = frameSlotIndex * (int)LeadrMipCount + (int)mip;
            var p = new TerrainLeadrBakeParamsGpu
            {
                DemInfo = demInfo,
                DstW = dstW,
                DstH = dstH,
                SrcW = mip == 0 ? dstW : srcW,
                SrcH = mip == 0 ? dstH : srcH,
                Stage = mip == 0 ? 0u : 1u,
                SubSamples = Math.Max(1u, subSamples),
                IsOuterAlps = isOuterAlps ? 1u : 0u,
            };
            WriteUploadAt(leadrParamsBuffers[bufIdx]!, leadrBakeSlice, p);

            var rc = new LeadrBakeRootConstants
            {
                ParamsSrv = leadrParamsSrvs[bufIdx * maxBakeSlicesPerFrame + leadrBakeSlice].Index,
                SrcDemSrv = baseDemSrv.Index,
                SrcMaskSrv = (srcMaskSrv ?? BindlessSrv.Invalid).Index,
                SrcM1Uav = mip == 0 ? BindlessSrv.Invalid.Index : leadrM1MipUavs[mip - 1].Index,
                SrcM2Uav = mip == 0 ? BindlessSrv.Invalid.Index : leadrM2MipUavs[mip - 1].Index,
                DstM1Uav = leadrM1MipUavs[mip].Index,
                DstM2Uav = leadrM2MipUavs[mip].Index,
                LinearClampSampler = linearClampSampler.Index,
            };
            commandList.SetComputeRoot32BitConstants(0, 8, &rc, 0);
            commandList.Dispatch((dstW + 7u) / 8u, (dstH + 7u) / 8u, 1);

            commandList.ResourceBarrierUnorderedAccessView(leadrM1Tex.Resource);
            commandList.ResourceBarrierUnorderedAccessView(leadrM2Tex.Resource);

            dstW = Math.Max(1u, dstW >> 1);
            dstH = Math.Max(1u, dstH >> 1);
        }

        leadrM1Tex.Transition(commandList, ResourceStates.AllShaderResource);
        leadrM2Tex.Transition(commandList, ResourceStates.AllShaderResource);
    }

    /// <summary>
    /// Resets the per-frame surface parameter slice cursor for <paramref name="frameSlotIndex"/>.
    /// Call once per frame slot before recording batched depth prepass and surface tile draws.
    /// </summary>
    public void BeginFrame(int frameSlotIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);
        surfaceSliceCursors[frameSlotIndex] = 0;
        tileBakeSliceCursors[frameSlotIndex] = 0;
        brushCursors[frameSlotIndex] = 0;
        leadrBakeSliceCursors[frameSlotIndex] = 0;
    }

    public void RecordDepthPrepass(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        in TerrainSurfaceParamsGpu surfaceParams,
        bool clearDepth = false,
        int? tileSlice = null)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var resolvedSlice = ResolveSingleSurfaceSlice(frameSlotIndex, tileSlice);
        WriteUploadAt(surfaceParamsBuffers[frameSlotIndex]!, resolvedSlice, surfaceParams);
        EmitDepthPrepassDraws(commandList, frameSlotIndex, pbrPass, clearDepth, resolvedSlice, 1);
    }

    /// <summary>
    /// Records a depth prepass for a batch of terrain tiles into contiguous surface parameter slices
    /// starting at the frame's current slice cursor (does not reset the cursor).
    /// When <paramref name="tiles"/> is empty, still clears depth if <paramref name="clearDepth"/> is true, then returns.
    /// </summary>
    public void RecordDepthPrepassTiles(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        ReadOnlySpan<TerrainSurfaceParamsGpu> tiles,
        bool clearDepth = false)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        if (tiles.IsEmpty)
        {
            if (clearDepth)
            {
                EmitDepthPrepassDraws(commandList, frameSlotIndex, pbrPass, clearDepth: true, startSlice: 0, sliceCount: 0);
            }
            return;
        }

        var baseSlice = ReserveSurfaceSlices(frameSlotIndex, tiles.Length);
        WriteUploadSpanAt(surfaceParamsBuffers[frameSlotIndex]!, baseSlice, tiles);
        EmitDepthPrepassDraws(commandList, frameSlotIndex, pbrPass, clearDepth, baseSlice, tiles.Length);
    }

    public void Record(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        in TerrainSurfaceParamsGpu surfaceParams,
        bool useDepthPrepassReadOnly = false,
        bool clearRenderTargets = false,
        int? tileSlice = null)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        var resolvedSlice = ResolveSingleSurfaceSlice(frameSlotIndex, tileSlice);
        WriteUploadAt(surfaceParamsBuffers[frameSlotIndex]!, resolvedSlice, surfaceParams);
        EmitSurfaceDraws(commandList, frameSlotIndex, pbrPass, useDepthPrepassReadOnly, clearRenderTargets, resolvedSlice, 1);
    }

    /// <summary>
    /// Records shaded terrain surface draws for a batch of tiles into contiguous surface parameter slices
    /// starting at the frame's current slice cursor (does not reset the cursor, preserving slices used by earlier passes such as depth prepass).
    /// When <paramref name="tiles"/> is empty, still clears targets if <paramref name="clearRenderTargets"/> is true, then returns.
    /// </summary>
    public void RecordTiles(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        ReadOnlySpan<TerrainSurfaceParamsGpu> tiles,
        bool useDepthPrepassReadOnly = false,
        bool clearRenderTargets = false)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, frameCount);

        if (tiles.IsEmpty)
        {
            if (clearRenderTargets)
            {
                EmitSurfaceDraws(commandList, frameSlotIndex, pbrPass, useDepthPrepassReadOnly, clearRenderTargets: true, startSlice: 0, sliceCount: 0);
            }
            return;
        }

        var baseSlice = ReserveSurfaceSlices(frameSlotIndex, tiles.Length);
        WriteUploadSpanAt(surfaceParamsBuffers[frameSlotIndex]!, baseSlice, tiles);
        EmitSurfaceDraws(commandList, frameSlotIndex, pbrPass, useDepthPrepassReadOnly, clearRenderTargets, baseSlice, tiles.Length);
    }

    private int ResolveSingleSurfaceSlice(int frameSlotIndex, int? explicitSlice)
    {
        if (explicitSlice is { } slice)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(slice);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slice, maxSurfaceSlicesPerFrame);
            if (slice + 1 > surfaceSliceCursors[frameSlotIndex])
            {
                surfaceSliceCursors[frameSlotIndex] = slice + 1;
            }
            return slice;
        }
        return ReserveSurfaceSlices(frameSlotIndex, 1);
    }

    private int ReserveSurfaceSlices(int frameSlotIndex, int count)
    {
        var baseSlice = surfaceSliceCursors[frameSlotIndex];
        if (count > maxSurfaceSlicesPerFrame - baseSlice)
        {
            throw new InvalidOperationException(
                $"TerrainPass surface parameter slice capacity exceeded on frame slot {frameSlotIndex}: " +
                $"requested {count} slices at cursor {baseSlice}, maxSurfaceSlicesPerFrame={maxSurfaceSlicesPerFrame}. " +
                $"Call BeginFrame(frameSlotIndex) once per frame slot or construct TerrainPass with a larger maxSurfaceSlicesPerFrame.");
        }
        surfaceSliceCursors[frameSlotIndex] = baseSlice + count;
        return baseSlice;
    }

    private void EmitDepthPrepassDraws(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        bool clearDepth,
        int startSlice,
        int sliceCount)
    {
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthWrite);
        commandList.OMSetRenderTargets([], pbrPass.DepthDsv);
        if (clearDepth)
        {
            commandList.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0.0f, 0);
        }
        if (sliceCount <= 0)
        {
            return;
        }

        EnsureShaderReadable(commandList);
        commandList.RSSetViewport(new Viewport(0, 0, pbrPass.Width, pbrPass.Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(depthPrepassPso!);

        for (var i = 0; i < sliceCount; i++)
        {
            var rc = BuildSurfaceRootConstants(frameSlotIndex, startSlice + i, pbrPass);
            commandList.SetGraphicsRoot32BitConstants(0, 8, &rc, 0);
            commandList.DrawInstanced(patchIndexCount, 1, 0, 0);
        }
    }

    private void EmitSurfaceDraws(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        bool useDepthPrepassReadOnly,
        bool clearRenderTargets,
        int startSlice,
        int sliceCount)
    {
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

        if (clearRenderTargets)
        {
            commandList.ClearRenderTargetView(pbrPass.HdrRtv, new Color4(0f, 0f, 0f, 1f));
            commandList.ClearRenderTargetView(pbrPass.VelocityRtv, new Color4(0f, 0f, 0f, 0f));
            commandList.ClearRenderTargetView(pbrPass.NormalRoughnessRtv, new Color4(0f, 0f, 0f, 0f));
            commandList.ClearRenderTargetView(pbrPass.AlbedoMetallicRtv, new Color4(0f, 0f, 0f, 0f));
            if (!useDepthPrepassReadOnly)
            {
                commandList.ClearDepthStencilView(pbrPass.DepthDsv, ClearFlags.Depth, 0.0f, 0);
            }
        }
        if (sliceCount <= 0)
        {
            return;
        }

        EnsureShaderReadable(commandList);
        commandList.RSSetViewport(new Viewport(0, 0, pbrPass.Width, pbrPass.Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(useDepthPrepassReadOnly ? surfacePrepassShadedPso! : surfacePso!);

        for (var i = 0; i < sliceCount; i++)
        {
            var rc = BuildSurfaceRootConstants(frameSlotIndex, startSlice + i, pbrPass);
            commandList.SetGraphicsRoot32BitConstants(0, 8, &rc, 0);
            commandList.DrawInstanced(patchIndexCount, 1, 0, 0);
        }
    }

    private void EnsureShaderReadable(ID3D12GraphicsCommandList commandList)
    {
        deltaHeightTex!.Transition(commandList, ResourceStates.AllShaderResource);
        deltaAlbedoTex!.Transition(commandList, ResourceStates.AllShaderResource);
        leadrM1Tex!.Transition(commandList, ResourceStates.AllShaderResource);
        leadrM2Tex!.Transition(commandList, ResourceStates.AllShaderResource);
    }

    private SurfaceRootConstants BuildSurfaceRootConstants(int frameSlotIndex, int tileSlice, PbrMeshPass pbrPass) => new()
    {
        FrameCameraSrv = pbrPass.GetFrameCameraSrv(frameSlotIndex).Index,
        FrameLightingSrv = pbrPass.GetFrameLightingSrv(frameSlotIndex).Index,
        TerrainParamsSrv = surfaceParamsSrvs[frameSlotIndex * maxSurfaceSlicesPerFrame + tileSlice].Index,
        VertexBufferSrv = patchVertexSrv.Index,
        IndexBufferSrv = patchIndexSrv.Index,
        AnisoWrapSampler = anisoWrapSampler.Index,
        LinearClampSampler = linearClampSampler.Index,
    };

    private (D3D12TrackedResource, BindlessSrv, D3D12TrackedResource, BindlessSrv, uint) BuildPatchGridBuffers(
        ID3D12Device device, uint quads)
    {
        var side = quads + 1u;
        var vertCount = side * side;
        var verts = new TerrainVertexGpu[vertCount];
        for (uint z = 0; z < side; z++)
        {
            for (uint x = 0; x < side; x++)
            {
                verts[z * side + x] = new TerrainVertexGpu
                {
                    Uv = new Vector2((float)x / quads, (float)z / quads),
                };
            }
        }

        // CCW winding when viewed from above (+Y): (0,0) -> (0,1) -> (1,0) gives normal (0, +1, 0)
        var idxCount = quads * quads * 6u;
        var indices = new uint[idxCount];
        var cursor = 0;
        for (uint z = 0; z < quads; z++)
        {
            for (uint x = 0; x < quads; x++)
            {
                var i00 = z * side + x;
                var i10 = i00 + 1u;
                var i01 = i00 + side;
                var i11 = i01 + 1u;

                indices[cursor++] = i00;
                indices[cursor++] = i01;
                indices[cursor++] = i10;

                indices[cursor++] = i10;
                indices[cursor++] = i01;
                indices[cursor++] = i11;
            }
        }

        var vStride = (ulong)Unsafe.SizeOf<TerrainVertexGpu>();
        var vRes = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(vStride * vertCount),
            ResourceStates.GenericRead);
        WriteUploadSpan(vRes, verts.AsSpan());
        var vTracked = new D3D12TrackedResource(vRes, ResourceStates.GenericRead, "Fensalir.TerrainPatchVertices");
        var vSrv = bindless.AllocateSrv(vRes, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = vertCount, StructureByteStride = (uint)vStride },
        });

        var iRes = device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(4UL * idxCount),
            ResourceStates.GenericRead);
        WriteUploadSpan(iRes, indices.AsSpan());
        var iTracked = new D3D12TrackedResource(iRes, ResourceStates.GenericRead, "Fensalir.TerrainPatchIndices");
        var iSrv = bindless.AllocateSrv(iRes, new ShaderResourceViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = idxCount, StructureByteStride = 4u },
        });

        return (vTracked, vSrv, iTracked, iSrv, idxCount);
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

    private static void WriteUploadAt<T>(ID3D12Resource buffer, int sliceIndex, in T value) where T : unmanaged
    {
        var mapped = (byte*)buffer.Map<byte>(0);
        try
        {
            ((T*)mapped)[sliceIndex] = value;
        }
        finally
        {
            buffer.Unmap(0, null);
        }
    }

    private static void WriteUploadSpanAt<T>(ID3D12Resource buffer, int startSlice, ReadOnlySpan<T> values) where T : unmanaged
    {
        var mapped = (byte*)buffer.Map<byte>(0);
        try
        {
            values.CopyTo(new Span<T>((T*)mapped + startSlice, values.Length));
        }
        finally
        {
            buffer.Unmap(0, null);
        }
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

    private static uint ComputeMipCount(uint size)
    {
        uint mips = 1;
        while (size > 1)
        {
            size >>= 1;
            mips++;
        }
        return mips;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        ReleaseSrv(patchVertexSrv);
        ReleaseSrv(patchIndexSrv);
        ReleaseSrv(deltaHeightSrv);
        ReleaseUav(deltaHeightUav);
        ReleaseSrv(deltaAlbedoSrv);
        ReleaseUav(deltaAlbedoUav);
        ReleaseSrv(leadrM1Srv);
        ReleaseSrv(leadrM2Srv);
        foreach (var u in leadrM1MipUavs) ReleaseUav(u);
        foreach (var u in leadrM2MipUavs) ReleaseUav(u);
        ReleaseSampler(linearClampSampler);
        ReleaseSampler(anisoWrapSampler);
        linearClampSampler = BindlessSampler.Invalid;
        anisoWrapSampler = BindlessSampler.Invalid;

        for (var i = 0; i < tileBakeParamsSrvs.Length; i++)
        {
            ReleaseSrv(tileBakeParamsSrvs[i]);
            tileBakeParamsSrvs[i] = BindlessSrv.Invalid;
        }
        for (var i = 0; i < tileBakeParamsBuffers.Length; i++)
        {
            bindless.RetireResource(tileBakeParamsBuffers[i]);
            tileBakeParamsBuffers[i] = null;
        }
        for (var i = 0; i < brushBuffers.Length; i++)
        {
            ReleaseSrv(brushSrvs[i]);
            brushSrvs[i] = BindlessSrv.Invalid;
            bindless.RetireResource(brushBuffers[i]);
            brushBuffers[i] = null;
        }
        for (var i = 0; i < leadrParamsSrvs.Length; i++)
        {
            ReleaseSrv(leadrParamsSrvs[i]);
            leadrParamsSrvs[i] = BindlessSrv.Invalid;
        }
        for (var i = 0; i < leadrParamsBuffers.Length; i++)
        {
            bindless.RetireResource(leadrParamsBuffers[i]);
            leadrParamsBuffers[i] = null;
        }
        for (var i = 0; i < surfaceParamsSrvs.Length; i++)
        {
            ReleaseSrv(surfaceParamsSrvs[i]);
            surfaceParamsSrvs[i] = BindlessSrv.Invalid;
        }
        for (var i = 0; i < surfaceParamsBuffers.Length; i++)
        {
            bindless.RetireResource(surfaceParamsBuffers[i]);
            surfaceParamsBuffers[i] = null;
        }

        bindless.RetireResource(patchVertexBuffer);
        bindless.RetireResource(patchIndexBuffer);
        bindless.RetireResource(deltaHeightTex);
        bindless.RetireResource(deltaAlbedoTex);
        bindless.RetireResource(leadrM1Tex);
        bindless.RetireResource(leadrM2Tex);

        bindless.RetireResource(tileBakePso);
        bindless.RetireResource(leadrBakePso);
        bindless.RetireResource(depthPrepassPso);
        bindless.RetireResource(surfacePso);
        bindless.RetireResource(surfacePrepassShadedPso);
    }

    private void ReleaseSrv(BindlessSrv srv) { if (srv.IsValid) bindless.Retire(srv); }
    private void ReleaseUav(BindlessUav uav) { if (uav.IsValid) bindless.Retire(uav); }
    private void ReleaseSampler(BindlessSampler s) { if (s.IsValid) bindless.Retire(s); }

    [StructLayout(LayoutKind.Sequential)]
    private struct TileBakeRootConstants
    {
        public uint ParamsSrv;
        public uint BrushBufferSrv;
        public uint BaseDemSrv;
        public uint DeltaHeightUav;
        public uint DeltaAlbedoUav;
        public uint LinearClampSampler;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LeadrBakeRootConstants
    {
        public uint ParamsSrv;
        public uint SrcDemSrv;
        public uint SrcMaskSrv;
        public uint SrcM1Uav;
        public uint SrcM2Uav;
        public uint DstM1Uav;
        public uint DstM2Uav;
        public uint LinearClampSampler;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SurfaceRootConstants
    {
        public uint FrameCameraSrv;
        public uint FrameLightingSrv;
        public uint TerrainParamsSrv;
        public uint VertexBufferSrv;
        public uint IndexBufferSrv;
        public uint AnisoWrapSampler;
        public uint LinearClampSampler;
        public uint Pad0;
    }
}
