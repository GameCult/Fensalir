using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.D3D12.Thing;

/// <summary>
/// Full Fensalir startup splash pipeline combining:
/// 1. Offscreen Thing 2.1 vector cathedral render (<c>cathedralTex</c>, B8G8R8A8_UNorm).
/// 2. Dedicated D3D12 SM 6.6 <c>SplashWater.ps.hlsl</c> fullscreen pass (linear bloom + volumetric
///    cyan/magenta horizon radiance + perspective-foreshortened animated marsh water reflections).
/// 3. Thing 2.1 foreground overlay (dense cubic-Bézier silhouetted marsh reeds + HarfBuzz 15.2.0 typography).
/// </summary>
public sealed unsafe class FensalirSplashPass : IDisposable
{
    private readonly FensalirDevice fensalirDevice;
    private readonly BindlessHeap bindless;
    private readonly uint width;
    private readonly uint height;
    private readonly int frameCount;

    private ThingOverlayPass? cathedralThingPass;
    private ThingOverlayPass? foregroundThingPass;

    private ID3D12Resource? cathedralTex;
    private D3D12TrackedResource? cathedralTracked;
    private ID3D12DescriptorHeap? cathedralRtvHeap;
    private CpuDescriptorHandle cathedralRtv;
    private BindlessSrv cathedralSrv = BindlessSrv.Invalid;

    private const uint BloomMipLevels = 6;
    private readonly uint bloomBaseWidth;
    private readonly uint bloomBaseHeight;
    private ID3D12Resource? cathedralBloomTex;
    private BindlessSrv cathedralBloomSrv = BindlessSrv.Invalid;
    private readonly BindlessSrv[] cathedralBloomMipSrvs = new BindlessSrv[BloomMipLevels];
    private readonly BindlessUav[] cathedralBloomMipUavs = new BindlessUav[BloomMipLevels];
    private readonly ResourceStates[] cathedralBloomMipStates = new ResourceStates[BloomMipLevels];
    private ID3D12PipelineState? bloomMipPso;

    private const uint EnvWidth = 64;
    private const uint EnvHeight = 32;
    private ID3D12Resource? envMapTex;
    private ID3D12Resource? envMapUpload;
    private D3D12TrackedResource? envMapTracked;
    private BindlessSrv envMapSrv = BindlessSrv.Invalid;
    private bool envMapDirty = true;

    private BindlessSampler linearClampSampler = BindlessSampler.Invalid;
    private ID3D12PipelineState? waterPso;

    private bool cathedralDirty = true;
    private long cathedralVersion;
    private ulong cathedralFrameId;
    private ulong cathedralCompletedFrameId;

    private string lastStatusText = string.Empty;
    private string lastTitleText = string.Empty;
    private long foregroundVersion;

    public FensalirSplashPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        uint width,
        uint height,
        string? fontPath,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        this.fensalirDevice = fensalirDevice ?? throw new ArgumentNullException(nameof(fensalirDevice));
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        this.width = Math.Max(64u, width);
        this.height = Math.Max(64u, height);
        this.frameCount = Math.Max(1, frameCount);
        bloomBaseWidth = Math.Max(1u, this.width / 2u);
        bloomBaseHeight = Math.Max(1u, this.height / 2u);
        Array.Fill(cathedralBloomMipSrvs, BindlessSrv.Invalid);
        Array.Fill(cathedralBloomMipUavs, BindlessUav.Invalid);

        try
        {
            // Thing 2.1 cathedral pass (pure vector art, no font atlas needed; 4x atlas headroom for 4K / multi-frame-in-flight dynamic path ring)
            const uint splashAtlasTexels = ThingOverlayPass.DefaultAtlasTotalTexels * 4u;
            cathedralThingPass = new ThingOverlayPass(
                fensalirDevice,
                bindless,
                this.width,
                this.height,
                clientName: FensalirSplashScreen.ProviderId + ".cathedral",
                fontPath: null,
                totalTexels: splashAtlasTexels,
                frameCount: this.frameCount);

            // Thing 2.1 foreground overlay pass (reeds + HarfBuzz typography; dense cubic-Bezier paths use ~19k dynamic ring texels/frame)
            foregroundThingPass = new ThingOverlayPass(
                fensalirDevice,
                bindless,
                this.width,
                this.height,
                clientName: FensalirSplashScreen.ProviderId + ".foreground",
                fontPath: fontPath,
                totalTexels: splashAtlasTexels,
                frameCount: this.frameCount);
            FensalirSplashScreen.ConfigureForegroundTheme(foregroundThingPass);

            // Offscreen cathedral render target (B8G8R8A8_UNorm matching Thing output)
            var texDesc = ResourceDescription.Texture2D(
                FensalirDevice.BackBufferFormat,
                this.width,
                this.height,
                mipLevels: 1,
                flags: ResourceFlags.AllowRenderTarget);
            var clearVal = new ClearValue(FensalirDevice.BackBufferFormat, new Color4(0f, 0f, 0f, 1.0f));
            cathedralTex = fensalirDevice.Device.CreateCommittedResource(
                HeapType.Default,
                texDesc,
                ResourceStates.Common,
                clearVal);
            cathedralTex.Name = "Fensalir.SplashCathedralRT";
            cathedralTracked = new D3D12TrackedResource(cathedralTex, ResourceStates.Common, "Fensalir.SplashCathedralRT", ownsResource: false);

            cathedralRtvHeap = fensalirDevice.Device.CreateDescriptorHeap(new DescriptorHeapDescription(
                DescriptorHeapType.RenderTargetView,
                1,
                DescriptorHeapFlags.None));
            cathedralRtvHeap.Name = "Fensalir.SplashCathedralRtvHeap";
            cathedralRtv = cathedralRtvHeap.GetCPUDescriptorHandleForHeapStart();
            fensalirDevice.Device.CreateRenderTargetView(cathedralTex, null, cathedralRtv);

            cathedralSrv = bindless.AllocateSrv(cathedralTex, new ShaderResourceViewDescription
            {
                Format = FensalirDevice.BackBufferFormat,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 },
            });

            // Tiny 64x32 R16G16B16A16_Float baked equirectangular environment map for metallic black ferrofluid PBR
            CreateBakedEnvironmentMap();

            linearClampSampler = bindless.AllocateSampler(SamplerDescription.LinearClamp);

            // 6-level R16G16B16A16_Float linear HDR pyramid for cinema-grade bloom & zero-aliasing reflections
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            CreateCathedralBloomPyramid(shaderDir, compiler);

            // Dedicated SM 6.6 atmosphere + animated marsh water shader
            var vs = compiler.LoadOrCompile(Path.Combine(shaderDir, "ProofPresent.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(Path.Combine(shaderDir, "SplashWater.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

            waterPso = fensalirDevice.Device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = vs.ToArray(),
                PixelShader = ps.ToArray(),
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = DepthStencilDescription.None,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [FensalirDevice.BackBufferFormat],
                SampleDescription = new SampleDescription(1, 0),
            });
            waterPso.Name = "Fensalir.SplashWaterPso";
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public uint Width => width;
    public uint Height => height;
    public uint LastBatchCount => (cathedralThingPass?.LastBatchCount ?? 0u) + (foregroundThingPass?.LastBatchCount ?? 0u);
    public uint LastInstanceCount => (cathedralThingPass?.LastInstanceCount ?? 0u) + (foregroundThingPass?.LastInstanceCount ?? 0u);
    public List<string> LastDiagnostics { get; } = [];

    public float BloomStrength { get; set; } = 0.58f;

    public void Record(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        long nowMs,
        ulong frameId,
        ulong completedFrameId,
        CpuDescriptorHandle dstRtv,
        float timeSeconds,
        string statusText,
        string title = "F E N S A L I R")
    {
        ObjectDisposedException.ThrowIf(cathedralThingPass is null || foregroundThingPass is null || waterPso is null, this);

        // 0. Upload tiny 64x32 baked equirectangular environment map once on first frame
        if (envMapDirty && envMapTex is not null && envMapUpload is not null)
        {
            envMapTracked!.Transition(commandList, ResourceStates.CopyDest);
            var srcLoc = new TextureCopyLocation(envMapUpload, new PlacedSubresourceFootPrint
            {
                Offset = 0,
                Footprint = new SubresourceFootPrint(Format.R16G16B16A16_Float, EnvWidth, EnvHeight, 1, EnvWidth * 8u),
            });
            var dstLoc = new TextureCopyLocation(envMapTex, 0);
            commandList.CopyTextureRegion(dstLoc, 0, 0, 0, srcLoc, null);
            envMapTracked.Transition(commandList, ResourceStates.PixelShaderResource);
            envMapDirty = false;
        }
        else if (envMapTracked is not null)
        {
            envMapTracked.Transition(commandList, ResourceStates.PixelShaderResource);
        }

        // 1. Render Thing 2.1 vector cathedral into offscreen cathedralTex when dirty (first frame / resize)
        if (cathedralDirty)
        {
            cathedralVersion++;
            cathedralFrameId++;
            if (completedFrameId > cathedralCompletedFrameId && completedFrameId < cathedralFrameId)
            {
                cathedralCompletedFrameId = completedFrameId;
            }

            var catPayload = FensalirSplashScreen.BuildCathedralSurface(width, height, cathedralVersion);
            cathedralThingPass.AdmitAndShowSurface(
                FensalirSplashScreen.ProviderId,
                FensalirSplashScreen.CathedralSurfaceKey,
                catPayload);

            cathedralTracked!.Transition(commandList, ResourceStates.RenderTarget);
            commandList.ClearRenderTargetView(cathedralRtv, new Color4(0f, 0f, 0f, 1.0f));
            cathedralThingPass.StepCompileAndRecord(
                commandList,
                frameSlotIndex,
                nowMs,
                cathedralFrameId,
                cathedralCompletedFrameId,
                cathedralRtv,
                scale: 1.0f);
            cathedralTracked.Transition(commandList, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
            BuildCathedralBloomPyramid(commandList);
            cathedralDirty = false;
        }
        else
        {
            cathedralTracked!.Transition(commandList, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
            EnsureBloomPyramidPixelReadable(commandList);
        }

        // 2. Fullscreen SM 6.6 atmosphere bloom + animated marsh water reflection onto dstRtv
        commandList.OMSetRenderTargets(dstRtv);
        commandList.RSSetViewport(new Viewport(0, 0, width, height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)width, (int)height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(waterPso);

        var root = new SplashWaterConstants
        {
            CathedralSrv = cathedralSrv.Index,
            SamplerIdx = linearClampSampler.Index,
            Width = width,
            Height = height,
            TimeSeconds = timeSeconds,
            HorizonY = FensalirSplashScreen.HorizonYFraction,
            BloomStrength = BloomStrength,
            EnvMapSrv = envMapSrv.Index,
            CathedralBloomSrv = cathedralBloomSrv.Index,
            BloomMaxMip = BloomMipLevels - 1u,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 10, &root, 0);
        commandList.DrawInstanced(3, 1, 0, 0);

        // 3. Render Thing 2.1 foreground overlay (organic marsh reeds + HarfBuzz typography) on top
        if (foregroundVersion == 0 || !string.Equals(statusText, lastStatusText, StringComparison.Ordinal) || !string.Equals(title, lastTitleText, StringComparison.Ordinal))
        {
            foregroundVersion++;
            lastStatusText = statusText;
            lastTitleText = title;
            var fgPayload = FensalirSplashScreen.BuildForegroundSurface(width, height, foregroundVersion, title, statusText);
            foregroundThingPass.AdmitAndShowSurface(
                FensalirSplashScreen.ProviderId,
                FensalirSplashScreen.ForegroundSurfaceKey,
                fgPayload);
        }

        foregroundThingPass.StepCompileAndRecord(
            commandList,
            frameSlotIndex,
            nowMs,
            frameId,
            completedFrameId,
            dstRtv,
            scale: 1.0f);

        LastDiagnostics.Clear();
        LastDiagnostics.AddRange(cathedralThingPass.LastDiagnostics);
        LastDiagnostics.AddRange(foregroundThingPass.LastDiagnostics);
    }

    private void CreateCathedralBloomPyramid(string shaderDir, DxcShaderCompiler compiler)
    {
        var bloomCs = compiler.LoadOrCompile(
            Path.Combine(shaderDir, "SplashBloomMip.cs.hlsl"),
            "main",
            DxcShaderCompiler.DefaultComputeProfile);

        bloomMipPso = fensalirDevice.Device.CreateComputePipelineState(new ComputePipelineStateDescription
        {
            RootSignature = bindless.RootSignature,
            ComputeShader = bloomCs.ToArray(),
        });
        bloomMipPso.Name = "Fensalir.SplashBloomMipPso";

        var desc = ResourceDescription.Texture2D(
            Format.R16G16B16A16_Float,
            bloomBaseWidth,
            bloomBaseHeight,
            arraySize: 1,
            mipLevels: (ushort)BloomMipLevels,
            flags: ResourceFlags.AllowUnorderedAccess);
        cathedralBloomTex = fensalirDevice.Device.CreateCommittedResource(
            HeapType.Default,
            desc,
            ResourceStates.Common);
        cathedralBloomTex.Name = "Fensalir.SplashCathedralBloomPyramid";

        cathedralBloomSrv = bindless.AllocateSrv(cathedralBloomTex, new ShaderResourceViewDescription
        {
            Format = Format.R16G16B16A16_Float,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView
            {
                MostDetailedMip = 0,
                MipLevels = BloomMipLevels,
            },
        });

        for (uint mip = 0; mip < BloomMipLevels; mip++)
        {
            cathedralBloomMipStates[mip] = ResourceStates.Common;
            cathedralBloomMipSrvs[mip] = bindless.AllocateSrv(cathedralBloomTex, new ShaderResourceViewDescription
            {
                Format = Format.R16G16B16A16_Float,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView
                {
                    MostDetailedMip = mip,
                    MipLevels = 1,
                },
            });
            cathedralBloomMipUavs[mip] = bindless.AllocateUav(cathedralBloomTex, null, new UnorderedAccessViewDescription
            {
                Format = Format.R16G16B16A16_Float,
                ViewDimension = UnorderedAccessViewDimension.Texture2D,
                Texture2D = new Texture2DUnorderedAccessView { MipSlice = mip },
            });
        }
    }

    private void TransitionBloomMip(ID3D12GraphicsCommandList commandList, uint mip, ResourceStates nextState)
    {
        var current = cathedralBloomMipStates[mip];
        if (current == nextState)
        {
            return;
        }

        commandList.ResourceBarrier(ResourceBarrier.BarrierTransition(cathedralBloomTex!, current, nextState, mip));
        cathedralBloomMipStates[mip] = nextState;
    }

    private void EnsureBloomPyramidPixelReadable(ID3D12GraphicsCommandList commandList)
    {
        if (cathedralBloomTex is null)
        {
            return;
        }

        for (uint mip = 0; mip < BloomMipLevels; mip++)
        {
            TransitionBloomMip(commandList, mip, ResourceStates.PixelShaderResource);
        }
    }

    private void BuildCathedralBloomPyramid(ID3D12GraphicsCommandList commandList)
    {
        if (cathedralBloomTex is null || bloomMipPso is null)
        {
            return;
        }

        bindless.Bind(commandList);
        commandList.SetComputeRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(bloomMipPso);

        for (uint mip = 0; mip < BloomMipLevels; mip++)
        {
            var dstW = Math.Max(1u, bloomBaseWidth >> (int)mip);
            var dstH = Math.Max(1u, bloomBaseHeight >> (int)mip);
            uint srcW;
            uint srcH;
            uint srcSrv;
            uint isLevelZero;

            if (mip == 0)
            {
                srcW = width;
                srcH = height;
                srcSrv = cathedralSrv.Index;
                isLevelZero = 1u;
            }
            else
            {
                var prevMip = mip - 1u;
                TransitionBloomMip(commandList, prevMip, ResourceStates.NonPixelShaderResource);
                srcW = Math.Max(1u, bloomBaseWidth >> (int)prevMip);
                srcH = Math.Max(1u, bloomBaseHeight >> (int)prevMip);
                srcSrv = cathedralBloomMipSrvs[prevMip].Index;
                isLevelZero = 0u;
            }

            TransitionBloomMip(commandList, mip, ResourceStates.UnorderedAccess);

            var c = new SplashBloomMipConstants
            {
                SrcSrv = srcSrv,
                DstUav = cathedralBloomMipUavs[mip].Index,
                SamplerIdx = linearClampSampler.Index,
                DstWidth = dstW,
                DstHeight = dstH,
                SrcWidth = srcW,
                SrcHeight = srcH,
                IsLevelZero = isLevelZero,
                SrcMip = 0.0f,
            };
            commandList.SetComputeRoot32BitConstants(0, 9, &c, 0);
            commandList.Dispatch((dstW + 7u) / 8u, (dstH + 7u) / 8u, 1u);
        }

        EnsureBloomPyramidPixelReadable(commandList);
    }

    private void CreateBakedEnvironmentMap()
    {
        // Row pitch = 64 * 8 bytes = 512 bytes (exact multiple of D3D12 256-byte pitch alignment)
        const uint rowPitch = EnvWidth * 8u;
        const ulong totalBytes = rowPitch * EnvHeight;

        var desc = ResourceDescription.Texture2D(Format.R16G16B16A16_Float, EnvWidth, EnvHeight, mipLevels: 1);
        envMapTex = fensalirDevice.Device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.Common);
        envMapTex.Name = "Fensalir.SplashEnvMap64x32";
        envMapTracked = new D3D12TrackedResource(envMapTex, ResourceStates.Common, "Fensalir.SplashEnvMap64x32", ownsResource: false);

        envMapUpload = fensalirDevice.Device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(totalBytes),
            ResourceStates.GenericRead);
        envMapUpload.Name = "Fensalir.SplashEnvMapUpload";

        var mapped = (Half*)envMapUpload.Map<byte>(0);
        try
        {
            for (var y = 0; y < (int)EnvHeight; y++)
            {
                var v = (y + 0.5f) / EnvHeight;
                var theta = (0.5f - v) * MathF.PI; // +pi/2 zenith -> -pi/2 nadir
                var cosTheta = MathF.Cos(theta);
                var dirY = MathF.Sin(theta);

                for (var x = 0; x < (int)EnvWidth; x++)
                {
                    var u = (x + 0.5f) / EnvWidth;
                    var phi = (u - 0.5f) * 2.0f * MathF.PI; // 0 = +Z forward toward cathedral
                    var dirX = cosTheta * MathF.Sin(phi);
                    var dirZ = cosTheta * MathF.Cos(phi);

                    var (r, g, b) = EvalSplashEnvRadiance(dirX, dirY, dirZ);
                    var idx = (y * (int)EnvWidth + x) * 4;
                    mapped[idx + 0] = (Half)r;
                    mapped[idx + 1] = (Half)g;
                    mapped[idx + 2] = (Half)b;
                    mapped[idx + 3] = (Half)1.0f;
                }
            }
        }
        finally
        {
            envMapUpload.Unmap(0, null);
        }

        envMapSrv = bindless.AllocateSrv(envMapTex, new ShaderResourceViewDescription
        {
            Format = Format.R16G16B16A16_Float,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 },
        });
    }

    private static (float R, float G, float B) EvalSplashEnvRadiance(float dx, float dy, float dz)
    {
        // Upper hemisphere sky dome: dark obsidian-indigo zenith + cyan cathedral spire + magenta horizon pools
        var absX = MathF.Abs(dx);
        var forward = Math.Clamp(dz * 0.5f + 0.5f, 0.0f, 1.0f);
        var up = Math.Clamp(dy, 0.0f, 1.0f);
        var horizonBand = MathF.Exp(-(dy * dy) / 0.032f);

        // Obsidian-indigo zenith gradient
        var r = 0.004f + 0.020f * horizonBand + 0.004f * (1.0f - up);
        var g = 0.008f + 0.040f * horizonBand + 0.008f * (1.0f - up);
        var b = 0.020f + 0.088f * horizonBand + 0.018f * (1.0f - up);

        // Forward cyan cathedral sanctuary dome glow
        var cyanCore = MathF.Exp(-(absX * absX) / 0.035f) * MathF.Exp(-MathF.Pow((dy - 0.14f) / 0.28f, 2.0f)) * forward;
        r += 0.08f * cyanCore;
        g += 0.85f * cyanCore;
        b += 1.25f * cyanCore;

        // Sharp upper vertical spine reflection
        var spine = MathF.Exp(-(absX * absX) / 0.0045f) * Math.Clamp(1.0f - MathF.Max(0.0f, dy) * 0.9f, 0.0f, 1.0f) * Math.Max(0.0f, dz);
        r += 0.25f * spine;
        g += 1.05f * spine;
        b += 1.35f * spine;

        // Vibrant magenta-rose flanking horizon pools in the +Z hemisphere
        var magLobe = MathF.Exp(-MathF.Pow((absX - 0.34f) / 0.18f, 2.0f)) * horizonBand * Math.Max(0.0f, dz);
        r += 1.10f * magLobe;
        g += 0.14f * magLobe;
        b += 0.56f * magLobe;

        // Darken lower hemisphere slightly for glossy metallic black trough grounding
        if (dy < 0.0f)
        {
            var nadirFade = MathF.Exp(dy * 5.0f);
            r *= nadirFade;
            g *= nadirFade;
            b *= nadirFade;
        }

        return (r, g, b);
    }

    public void Dispose()
    {
        waterPso?.Dispose();
        waterPso = null;

        bloomMipPso?.Dispose();
        bloomMipPso = null;

        if (cathedralBloomSrv.IsValid)
        {
            bindless.Free(cathedralBloomSrv);
            cathedralBloomSrv = BindlessSrv.Invalid;
        }

        for (var mip = 0; mip < BloomMipLevels; mip++)
        {
            if (cathedralBloomMipSrvs[mip].IsValid)
            {
                bindless.Free(cathedralBloomMipSrvs[mip]);
                cathedralBloomMipSrvs[mip] = BindlessSrv.Invalid;
            }

            if (cathedralBloomMipUavs[mip].IsValid)
            {
                bindless.Free(cathedralBloomMipUavs[mip]);
                cathedralBloomMipUavs[mip] = BindlessUav.Invalid;
            }
        }

        cathedralBloomTex?.Dispose();
        cathedralBloomTex = null;

        if (linearClampSampler.IsValid)
        {
            bindless.Free(linearClampSampler);
            linearClampSampler = BindlessSampler.Invalid;
        }

        if (envMapSrv.IsValid)
        {
            bindless.Free(envMapSrv);
            envMapSrv = BindlessSrv.Invalid;
        }

        envMapUpload?.Dispose();
        envMapUpload = null;
        envMapTex?.Dispose();
        envMapTex = null;
        envMapTracked = null;

        if (cathedralSrv.IsValid)
        {
            bindless.Free(cathedralSrv);
            cathedralSrv = BindlessSrv.Invalid;
        }

        cathedralRtvHeap?.Dispose();
        cathedralRtvHeap = null;
        cathedralTex?.Dispose();
        cathedralTex = null;
        cathedralTracked = null;

        foregroundThingPass?.Dispose();
        foregroundThingPass = null;
        cathedralThingPass?.Dispose();
        cathedralThingPass = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SplashWaterConstants
    {
        public uint CathedralSrv;
        public uint SamplerIdx;
        public float Width;
        public float Height;
        public float TimeSeconds;
        public float HorizonY;
        public float BloomStrength;
        public uint EnvMapSrv;
        public uint CathedralBloomSrv;
        public uint BloomMaxMip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SplashBloomMipConstants
    {
        public uint SrcSrv;
        public uint DstUav;
        public uint SamplerIdx;
        public uint DstWidth;
        public uint DstHeight;
        public uint SrcWidth;
        public uint SrcHeight;
        public uint IsLevelZero;
        public float SrcMip;
    }
}
