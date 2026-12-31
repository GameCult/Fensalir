using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.D3D12;

/// <summary>
/// Renders a Hillaire 2020 LUT-backed sky atmosphere fullscreen triangle at Reverse-Z depth == 0.0f
/// so only uncovered sky pixels are shaded.
/// Expects <see cref="AtmospherePass"/> LUTs in <see cref="ResourceStates.Common"/> and restores them
/// to <see cref="ResourceStates.Common"/> after drawing so async compute re-bakes remain safe.
/// </summary>
public sealed unsafe class SkyPass : IDisposable
{
    private readonly BindlessHeap bindless;
    private readonly ID3D12PipelineState? pso;
    private bool disposed;

    public SkyPass(FensalirDevice fensalirDevice, BindlessHeap bindless)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        this.bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));

        try
        {
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var vs = compiler.LoadOrCompile(Path.Combine(shaderDir, "SkyAtmosphere.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(Path.Combine(shaderDir, "SkyAtmosphere.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

            var depthState = DepthStencilDescription.Default;
            depthState.DepthWriteMask = DepthWriteMask.Zero;
            depthState.DepthFunc = ComparisonFunction.Equal;

            pso = fensalirDevice.Device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = bindless.RootSignature,
                VertexShader = vs.ToArray(),
                PixelShader = ps.ToArray(),
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = depthState,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [PbrMeshPass.HdrFormat],
                DepthStencilFormat = PbrMeshPass.DepthFormat,
                SampleDescription = new SampleDescription(1, 0),
            });
            pso.Name = "Fensalir.SkyAtmospherePso";
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Record(
        ID3D12GraphicsCommandList commandList,
        PbrMeshPass pbrPass,
        Matrix4x4 invViewProj,
        AtmospherePass atmospherePass,
        Vector3 directionToSun,
        float sunIntensity = 18.0f,
        float skyExposure = 1.45f,
        Vector3? sunColor = null)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentNullException.ThrowIfNull(atmospherePass);

        atmospherePass.SkyViewTex.Transition(
            commandList,
            ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
        atmospherePass.TransmittanceTex.Transition(
            commandList,
            ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);

        pbrPass.HdrColor.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthRead);

        commandList.OMSetRenderTargets(pbrPass.HdrRtv, pbrPass.DepthReadOnlyDsv);
        commandList.RSSetViewport(new Viewport(0, 0, pbrPass.Width, pbrPass.Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(pso!);

        var atmoParams = atmospherePass.Params;
        var rc = new SkyRootConstants
        {
            InvViewProj = invViewProj,
            SunDir = Vector3.Normalize(directionToSun),
            SunIntensity = sunIntensity,
            SkyViewSrv = atmospherePass.SkyViewSrv.Index,
            TransmittanceSrv = atmospherePass.TransmittanceSrv.Index,
            ClampSamplerIdx = atmospherePass.ClampSamplerIdx,
            SkyViewSamplerIdx = atmospherePass.SkyViewSamplerIdx,
            HorizonElevRad = atmospherePass.HorizonElevRad,
            SkyExposure = skyExposure,
            SunColor = sunColor ?? new Vector3(1.0f, 0.98f, 0.94f),
            PlanetRadiusM = atmoParams.PlanetRadiusM,
            AtmosphereRadiusM = atmoParams.AtmosphereRadiusM,
            ObserverAltM = atmoParams.ObserverAltM,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 32, &rc, 0);
        commandList.DrawInstanced(3, 1, 0, 0);

        // Restore LUTs to Common so AsyncComputeQueue can re-bake cleanly on any future frame.
        atmospherePass.SkyViewTex.Transition(commandList, ResourceStates.Common);
        atmospherePass.TransmittanceTex.Transition(commandList, ResourceStates.Common);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        pso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SkyRootConstants
    {
        public Matrix4x4 InvViewProj;    // 16
        public Vector3 SunDir;           // 3  (19)
        public float SunIntensity;       // 1  (20)
        public uint SkyViewSrv;          // 1  (21)
        public uint TransmittanceSrv;    // 1  (22)
        public uint ClampSamplerIdx;     // 1  (23)
        public uint SkyViewSamplerIdx;   // 1  (24)
        public float HorizonElevRad;     // 1  (25)
        public float SkyExposure;        // 1  (26)
        public Vector3 SunColor;         // 3  (29)
        public float PlanetRadiusM;      // 1  (30)
        public float AtmosphereRadiusM;  // 1  (31)
        public float ObserverAltM;       // 1  (32)
    }
}
