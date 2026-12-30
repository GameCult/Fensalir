using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Fensalir.D3D12;

/// <summary>
/// Renders a procedural Rayleigh + Mie sky atmosphere fullscreen triangle at Reverse-Z depth == 0.0f
/// so only uncovered sky pixels are shaded.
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
        Vector3 directionToSun,
        Vector3 sunColor,
        float sunIntensity = 18.0f,
        float skyExposure = 1.45f)
    {
        pbrPass.HdrColor.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthRead);

        commandList.OMSetRenderTargets(pbrPass.HdrRtv, pbrPass.DepthReadOnlyDsv);
        commandList.RSSetViewport(new Viewport(0, 0, pbrPass.Width, pbrPass.Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(bindless.RootSignature);
        commandList.SetPipelineState(pso!);

        var rc = new SkyRootConstants
        {
            InvViewProj = invViewProj,
            SunDir = Vector3.Normalize(directionToSun),
            SunIntensity = sunIntensity,
            SunColor = sunColor,
            SkyExposure = skyExposure,
        };
        commandList.SetGraphicsRoot32BitConstants(0, 24, &rc, 0);
        commandList.DrawInstanced(3, 1, 0, 0);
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
        public Matrix4x4 InvViewProj;
        public Vector3 SunDir;
        public float SunIntensity;
        public Vector3 SunColor;
        public float SkyExposure;
    }
}
