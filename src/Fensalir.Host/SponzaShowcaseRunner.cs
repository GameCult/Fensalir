using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts.Input;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Fensalir.D3D12.Platform;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace Fensalir.Host;

public sealed record SponzaShowcaseOptions(
    string SponzaPath = SponzaShowcaseRunner.DefaultSponzaPath,
    bool Headless = false,
    uint Frames = 8,
    string? CapturePath = null,
    bool EnableGbv = false,
    uint Width = 1280,
    uint Height = 720,
    string? MotionProofDir = null,
    bool BorderlessFullscreen = true);

public static class SponzaShowcaseRunner
{
    public const string DefaultSponzaPath = @"F:\Temp\sponza\Models\Sponza\glTF\Sponza.gltf";
    public const string ScreenshotDirectory = @"F:\Temp\fensalir-screenshots";

    /// <summary>
    /// Exact hanging courtyard vase/bowl centers derived from Sponza.gltf
    /// (mesh[0] prim[74] &amp; prim[80], node scale 0.008; bowl Y range 0.7894..1.0975).
    /// Y=0.98 places the flame base (Y+0.08 = 1.06) cleanly near the top rim (1.0975) with zero under-bowl spill.
    /// </summary>
    public static readonly Vector3[] DefaultDistantCourtyardBowls =
    [
        new Vector3(3.901f, 0.98f, -1.765f),
        new Vector3(3.901f, 0.98f,  1.154f),
    ];

    /// <summary>
    /// Exact 4 carved octagonal stone corner basin rim centers derived from Sponza.gltf
    /// (mesh[0] prim[95], node scale 0.008; outer width 1.1916m x 1.1916m, rim top Y=1.0641, inner lip r=0.4345m).
    /// </summary>
    public static readonly Vector3[] DefaultCornerBasins =
    [
        new Vector3(-9.618f, 1.064f, -3.592f), // NW
        new Vector3(-9.618f, 1.064f,  3.230f), // SW
        new Vector3( 8.958f, 1.064f, -3.592f), // NE
        new Vector3( 8.958f, 1.064f,  3.230f), // SE
    ];

    private static DecodedGltfAsset DecodeSponza(string sponzaPath) =>
        GltfMeshLoader.DecodeFromFile(sponzaPath, static (in GltfMaterialInfo info, ref PbrMaterialGpu mat) =>
        {
            if (info.AlphaMode == 0u && info.MetallicHighFraction is > 0.01f and < 0.25f && info.RoughnessMean > 0.55f)
            {
                mat.MaterialFlags |= (uint)PbrMaterialFlags.Cloth;
                mat.SheenColorRoughnessPacked = PbrMaterialGpu.PackClothSheen(new Vector3(0.55f, 0.55f, 0.55f), 0.42f);
                mat.ClothWrapSubsurface = 0.35f;
            }
        });

    public static bool ShouldIgnoreMovementInput(bool lWinDown, bool rWinDown, bool altDown, bool ctrlDown) =>
        lWinDown || rWinDown || altDown || ctrlDown;

    private const float FieldOfViewRadians = 55f * (MathF.PI / 180f);
    private const float ZNear = 0.1f;
    private const float ZFar = 120.0f;
    private const float ShadowMaxDistance = 45.0f;
    private const float BaseMoveSpeed = 4.5f;
    private const float SprintMultiplier = 3.0f;
    private const float MouseLookSensitivity = 0.0032f;
    private const float ArrowLookSpeed = 1.6f;
    private const float MaxPitchRadians = 85f * (MathF.PI / 180f);
    private const long HudUpdateIntervalMs = 100;

    // Virtual-key codes for focus-gated interactive controls.
    private const int VkSpace = 0x20;
    private const int VkLeft = 0x25;
    private const int VkUp = 0x26;
    private const int VkRight = 0x27;
    private const int VkDown = 0x28;
    private const int VkReturn = 0x0D;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int Vk1 = 0x31;
    private const int Vk2 = 0x32;
    private const int VkA = 0x41;
    private const int VkD = 0x44;
    private const int VkE = 0x45;
    private const int VkH = 0x48;
    private const int VkP = 0x50;
    private const int VkQ = 0x51;
    private const int VkR = 0x52;
    private const int VkS = 0x53;
    private const int VkV = 0x56;
    private const int VkW = 0x57;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;
    private const int VkF11 = 0x7A;
    private const int VkF12 = 0x7B;

    private enum LightingMode
    {
        Twilight,
        Noon,
    }

    private sealed record LightingPreset(
        LightingMode Mode,
        string Label,
        Vector3 SunDir,
        Vector3 SunColor,
        float SunIntensity,
        float IblIntensity,
        Vector3 IblTint,
        float Exposure,
        float SkyExposure,
        float BloomIntensity,
        AtmospherePreset Atmosphere,
        HeightFogParamsGpu HeightFog,
        CloudParamsGpu Clouds);

    private static LightingPreset BuildPreset(LightingMode mode, float elapsedTime) => mode switch
    {
        LightingMode.Twilight => BuildTwilightPreset(elapsedTime),
        LightingMode.Noon => BuildNoonPreset(elapsedTime),
        _ => BuildTwilightPreset(elapsedTime),
    };

    private static LightingPreset BuildTwilightPreset(float elapsedTime)
    {
        var sunDir = Vector3.Normalize(new Vector3(0.42f, 0.08f, -0.90f));
        return new LightingPreset(
            Mode: LightingMode.Twilight,
            Label: "TWILIGHT",
            SunDir: sunDir,
            SunColor: new Vector3(0.32f, 0.48f, 1.0f),
            SunIntensity: 0.04f,
            IblIntensity: 0.045f,
            IblTint: new Vector3(0.24f, 0.40f, 0.95f),
            Exposure: 1.35f,
            SkyExposure: 0.35f,
            BloomIntensity: 0.30f,
            Atmosphere: AtmospherePreset.Sunset(sunDir),
            HeightFog: HeightFogParamsGpu.FromValleyFog(
                density: 0.012f,
                baseY: 0.0f,
                heightFalloff: 0.24f,
                maxDistance: ZFar,
                albedo: new Vector3(0.42f, 0.50f, 0.72f),
                phaseG: 0.55f,
                noiseAmplitude: 0.30f),
            Clouds: CloudParamsGpu.Cumulus(cover: 0.45f, lowCover: 0.50f, highCover: 0.30f, elapsedTime: elapsedTime));
    }

    private static LightingPreset BuildNoonPreset(float elapsedTime)
    {
        var sunDir = Vector3.Normalize(new Vector3(0.26f, 0.91f, -0.32f));
        return new LightingPreset(
            Mode: LightingMode.Noon,
            Label: "NOON",
            SunDir: sunDir,
            SunColor: new Vector3(1.0f, 0.96f, 0.88f),
            SunIntensity: 34.0f,
            IblIntensity: 22.0f,
            IblTint: new Vector3(0.94f, 0.96f, 1.02f),
            Exposure: 0.42f,
            SkyExposure: 18.0f,
            BloomIntensity: 0.18f,
            Atmosphere: AtmospherePreset.ClearSion(sunDir),
            HeightFog: HeightFogParamsGpu.FromValleyFog(
                density: 0.008f,
                baseY: 0.0f,
                heightFalloff: 0.20f,
                maxDistance: ZFar,
                albedo: new Vector3(0.86f, 0.90f, 0.98f),
                phaseG: 0.45f,
                noiseAmplitude: 0.25f),
            Clouds: CloudParamsGpu.Cumulus(cover: 0.38f, lowCover: 0.42f, highCover: 0.25f, elapsedTime: elapsedTime));
    }

    public static int RunSplashPreview(string outputPath, uint width = 1280, uint height = 720, bool enableGbv = true, float timeSeconds = 1.25f)
    {
        width = Math.Max(64u, width);
        height = Math.Max(64u, height);

        var fontPath = ResolveAssetPath(Path.Combine("Assets", "Fonts", "UbuntuSans[wdth,wght].ttf"));
        if (!IsThingDllAvailable() || !File.Exists(fontPath))
        {
            Console.Error.WriteLine($"Thing 2.1 DLL or font missing (font: '{fontPath}').");
            return 1;
        }

        try
        {
            using var device = FensalirDevice.CreateHeadless(width, height, enableDebugLayer: enableGbv, enableGpuBasedValidation: enableGbv);
            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device, bindless: bindless, onDeviceLost: device.DeviceLostCallback);
            using var splashPass = new FensalirSplashPass(device, bindless, width, height, fontPath, frameCount: frameRing.FrameCount);

            var slot = frameRing.BeginFrame();
            using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
            {
                var rtv = device.GetCurrentRtv();
                cmd.ClearRenderTargetView(rtv, new Color4(1f / 255f, 3f / 255f, 6f / 255f, 1.0f));
                splashPass.Record(
                    cmd, slot.Index,
                    nowMs: 16,
                    frameId: 1,
                    completedFrameId: 0,
                    dstRtv: rtv,
                    timeSeconds: timeSeconds,
                    statusText: "Initializing D3D12 Bindless Pipeline...");
                device.RecordCopyHeadlessToReadback(cmd);
                cmd.Close();
                device.DirectQueue.ExecuteCommandList(cmd);
            }

            frameRing.EndFrame(device.DirectQueue);
            device.WaitForIdle();

            var errors = device.DrainValidationErrors();
            if (errors.Count > 0)
            {
                foreach (var err in errors)
                {
                    Console.Error.WriteLine($"D3D12 validation error: {err}");
                }
                return 2;
            }

            if (splashPass.LastDiagnostics.Count > 0)
            {
                Console.Error.WriteLine($"Thing diagnostics: {string.Join(" | ", splashPass.LastDiagnostics)}");
                return 3;
            }

            var outDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            var bgra = device.ReadHeadlessBgraPixels();
            PngImageWriter.WriteBgra(outputPath, (int)width, (int)height, bgra);
            Console.WriteLine($"Captured Thing 2.1 + D3D12 water splash ({width}x{height}, {splashPass.LastBatchCount} batches, {splashPass.LastInstanceCount} instances): {Path.GetFullPath(outputPath)}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Splash preview failed ({ex.GetType().Name}): {ex.Message}");
            return 1;
        }
    }

    public static int Run(SponzaShowcaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!File.Exists(options.SponzaPath))
        {
            Console.Error.WriteLine($"Sponza glTF not found: {options.SponzaPath}");
            return 1;
        }

        var motionProofMode = !string.IsNullOrWhiteSpace(options.MotionProofDir);
        var isHeadless = options.Headless || motionProofMode;
        var width = motionProofMode ? 1280u : Math.Max(64u, options.Width);
        var height = motionProofMode ? 720u : Math.Max(64u, options.Height);
        var frameTotal = motionProofMode ? 40u : Math.Max(1u, options.Frames);

        if (motionProofMode)
        {
            Directory.CreateDirectory(options.MotionProofDir!);
        }

        var fontPath = ResolveAssetPath(Path.Combine("Assets", "Fonts", "UbuntuSans[wdth,wght].ttf"));
        var irrPath = ResolveAssetPath(Path.Combine("Assets", "Textures", "studio3_irradiance.dds"));
        var pmremPath = ResolveAssetPath(Path.Combine("Assets", "Textures", "studio3_pmrem.dds"));

        if (!File.Exists(irrPath) || !File.Exists(pmremPath))
        {
            Console.Error.WriteLine($"IBL DDS assets not found: '{irrPath}' / '{pmremPath}'");
            return 1;
        }

        var thingAvailable = IsThingDllAvailable() && File.Exists(fontPath);
        if (!thingAvailable)
        {
            Console.WriteLine("Thing HUD skipped (thing_ffi.dll or font not found).");
        }

        try
        {
            var input = new InputState();
            using Win32Window? window = isHeadless
                ? null
                : Win32Window.Create(
                    "Fensalir v2 // Sponza Live",
                    (int)width,
                    (int)height,
                    input,
                    iconPath: TryResolveAssetPath(Path.Combine("Assets", "Fensalir-Icon.ico")),
                    borderlessFullscreen: options.BorderlessFullscreen);

            if (window is not null)
            {
                width = (uint)Math.Max(64, window.ClientWidth);
                height = (uint)Math.Max(64, window.ClientHeight);
            }

            using var device = isHeadless
                ? FensalirDevice.CreateHeadless(width, height, enableDebugLayer: options.EnableGbv, enableGpuBasedValidation: options.EnableGbv)
                : FensalirDevice.CreateWindowed(window!.Handle, width, height, enableDebugLayer: options.EnableGbv, enableGpuBasedValidation: options.EnableGbv);

            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device, bindless: bindless, onDeviceLost: device.DeviceLostCallback);
            ThingOverlayPass? thingPass = null;
            FensalirSplashPass? splashPass = null;
            PbrMeshPass? pbrPass = null;
            GtaoPass? gtaoPass = null;
            ContactShadowPass? contactShadowPass = null;
            VolumetricPass? volumetricPass = null;
            RestirDiPass? restirPass = null;
            RestirDenoiserPass? restirDenoiser = null;
            TaaPass? taaPass = null;
            PostPass? postPass = null;

            void DisposeSizeDependentPasses()
            {
                splashPass?.Dispose();
                splashPass = null;
                thingPass?.Dispose();
                thingPass = null;
                postPass?.Dispose();
                postPass = null;
                taaPass?.Dispose();
                taaPass = null;
                restirDenoiser?.Dispose();
                restirDenoiser = null;
                restirPass?.Dispose();
                restirPass = null;
                volumetricPass?.Dispose();
                volumetricPass = null;
                contactShadowPass?.Dispose();
                contactShadowPass = null;
                gtaoPass?.Dispose();
                gtaoPass = null;
                pbrPass?.Dispose();
                pbrPass = null;
            }

            try
            {
                splashPass = (!isHeadless && thingAvailable)
                    ? TryCreateSplashPass(device, bindless, width, height, fontPath, frameRing.FrameCount)
                    : null;

                var splashClock = System.Diagnostics.Stopwatch.StartNew();
                ulong nextFrameId = 1;
                ulong completedFrameId = 0;
                bool PresentSplash(string statusText)
                {
                    if (isHeadless)
                    {
                        return true;
                    }

                    if (window is not null && !window.PumpMessages())
                    {
                        return false;
                    }

                    if (splashPass is null)
                    {
                        Thread.Sleep(16);
                        return true;
                    }

                    if (window is not null)
                    {
                        if (IsIconic(window.Handle))
                        {
                            Thread.Sleep(16);
                            return true;
                        }

                        var curW = (uint)Math.Max(64, window.ClientWidth);
                        var curH = (uint)Math.Max(64, window.ClientHeight);
                        if (curW != splashPass.Width || curH != splashPass.Height)
                        {
                            device.WaitForIdle();
                            bindless.FlushAllRetired();
                            splashPass.Dispose();
                            splashPass = null;
                            device.Resize(curW, curH);
                            width = curW;
                            height = curH;
                            splashPass = TryCreateSplashPass(device, bindless, width, height, fontPath, frameRing.FrameCount);
                            if (splashPass is null)
                            {
                                Thread.Sleep(16);
                                return true;
                            }
                        }
                    }

                    var slot = frameRing.BeginFrame();
                    var fid = nextFrameId++;
                    if (frameRing.CompletedFrameId > completedFrameId && frameRing.CompletedFrameId < fid)
                    {
                        completedFrameId = frameRing.CompletedFrameId;
                    }

                    using (var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
                    {
                        var bb = device.GetCurrentRenderTargetResource();
                        cmd.ResourceBarrierTransition(bb, ResourceStates.Present, ResourceStates.RenderTarget);
                        var rtv = device.GetCurrentRtv();
                        cmd.ClearRenderTargetView(rtv, new Color4(1f / 255f, 3f / 255f, 6f / 255f, 1.0f));
                        splashPass.Record(
                            cmd, slot.Index,
                            nowMs: Math.Max(16L, splashClock.ElapsedMilliseconds),
                            frameId: fid,
                            completedFrameId: completedFrameId,
                            dstRtv: rtv,
                            timeSeconds: (float)splashClock.Elapsed.TotalSeconds,
                            statusText: statusText);
                        cmd.ResourceBarrierTransition(bb, ResourceStates.RenderTarget, ResourceStates.Present);
                        cmd.Close();
                        device.DirectQueue.ExecuteCommandList(cmd);
                    }

                    device.Present(1);
                    frameRing.EndFrame(device.DirectQueue);
                    return window is null || window.PumpMessages();
                }

                if (!PresentSplash("Initializing D3D12 Bindless Pipeline..."))
                {
                    return 0;
                }

                using var directProfiler = new GpuTimestampProfiler(device.Device, device.DirectQueue, maxScopes: 16, frameCount: frameRing.FrameCount, name: "Fensalir.DirectProfiler");
                using var computeProfiler = new GpuTimestampProfiler(device.Device, device.ComputeQueue, maxScopes: 8, frameCount: frameRing.FrameCount, name: "Fensalir.ComputeProfiler");
                using var asyncCompute = new AsyncComputeQueue(
                    device.Device, device.ComputeQueue, device.DirectQueue, frameRing.CurrentSlot.ComputeAllocator);
                using var blueNoise = new BlueNoiseResource(device, bindless);

                DecodedGltfAsset? decodedSponza = null;
                if (!isHeadless && splashPass is not null)
                {
                    string loadingStatus = "Decoding Sponza glTF & Textures...";
                    var loadTask = Task.Run(() =>
                    {
                        var decoded = DecodeSponza(options.SponzaPath);
                        Volatile.Write(ref loadingStatus, "Reading IBL Environment Maps...");
                        // Warm OS page cache for IBL DDS files on the worker thread so GPU load does not stall.
                        _ = File.ReadAllBytes(irrPath);
                        _ = File.ReadAllBytes(pmremPath);
                        return decoded;
                    });

                    while (!loadTask.IsCompleted)
                    {
                        if (!PresentSplash(Volatile.Read(ref loadingStatus)))
                        {
                            _ = loadTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                            return 0;
                        }
                    }

                    decodedSponza = loadTask.GetAwaiter().GetResult();
                    if (!PresentSplash("Uploading GPU Assets & Passes..."))
                    {
                        return 0;
                    }
                }

                using var ibl = IblResources.LoadAndBake(device, bindless, irrPath, pmremPath);
                using var shadowPass = new ShadowPass(device, bindless, 2048, frameRing.FrameCount);
                using var skyPass = new SkyPass(device, bindless);

                decodedSponza ??= DecodeSponza(options.SponzaPath);
                var skyVisHeightGrid = SkyVisibilityPass.BuildOccluderHeightGrid(
                    decodedSponza,
                    SkyVisibilityPass.DefaultResolution,
                    out var skyVisWorldMinXZ,
                    out var skyVisWorldSizeXZ,
                    excludeMaterial: matIdx =>
                        matIdx < decodedSponza.Materials.Count
                        && ((decodedSponza.Materials[(int)matIdx].MaterialFlags & (uint)PbrMaterialFlags.Cloth) != 0u
                            || decodedSponza.Materials[(int)matIdx].AlphaMode == 1u));
                using var skyVisPass = new SkyVisibilityPass(device, bindless, SkyVisibilityPass.DefaultResolution);
                skyVisPass.BakeFromHeightGrid(device, frameRing, skyVisHeightGrid, skyVisWorldMinXZ, skyVisWorldSizeXZ);

                using var sponza = GltfMeshLoader.UploadToGpu(device, bindless, decodedSponza);

                var lightingMode = LightingMode.Twilight;
                var restirEnabled = true;
                var volEnabled = true;
                var paused = false;
                var marchScale = VolumetricMarchScale.Half;
                string? toastMessage = null;
                long toastUntilMs = 0;

                var smoothedTimings = new Dictionary<string, double>(StringComparer.Ordinal);
                var timingSums = new Dictionary<string, double>(StringComparer.Ordinal);
                var timingCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                var slotHasTiming = new bool[frameRing.FrameCount];

                void RecordProfilerResults(IReadOnlyDictionary<string, double> results)
                {
                    foreach (var kv in results)
                    {
                        if (smoothedTimings.TryGetValue(kv.Key, out var prev))
                        {
                            smoothedTimings[kv.Key] = prev * 0.85 + kv.Value * 0.15;
                        }
                        else
                        {
                            smoothedTimings[kv.Key] = kv.Value;
                        }

                        timingSums[kv.Key] = timingSums.GetValueOrDefault(kv.Key) + kv.Value;
                        timingCounts[kv.Key] = timingCounts.GetValueOrDefault(kv.Key) + 1;
                    }
                }

                void ReadSlotTimings(int slotIdx)
                {
                    if (!slotHasTiming[slotIdx])
                    {
                        return;
                    }

                    if (directProfiler.TryReadResults(slotIdx, out var dMs))
                    {
                        RecordProfilerResults(dMs);
                    }

                    if (computeProfiler.TryReadResults(slotIdx, out var cMs))
                    {
                        RecordProfilerResults(cMs);
                    }

                    slotHasTiming[slotIdx] = false;
                }

                if (!PresentSplash("Building D3D12 Render Passes..."))
                {
                    return 0;
                }

                if (splashPass is not null)
                {
                    device.WaitForIdle();
                    splashPass.Dispose();
                    splashPass = null;
                }

                thingPass = thingAvailable
                    ? TryCreateThingPass(device, bindless, width, height, fontPath, frameRing.FrameCount)
                    : null;

                var preset = BuildPreset(lightingMode, elapsedTime: 2.0f);
                using var atmospherePass = new AtmospherePass(device, bindless, preset.Atmosphere, frameCount: frameRing.FrameCount);

                // Size-dependent passes (recreated on resize; VolumetricPass also recreated on Half/Full toggle).
                pbrPass = new(device, bindless, width, height, frameCount: frameRing.FrameCount);
                gtaoPass = new(device, bindless, width, height);
                contactShadowPass = new(device, bindless, width, height, frameCount: frameRing.FrameCount);
                volumetricPass = new(
                    device, bindless, width, height,
                    marchScale: marchScale,
                    sharedBlueNoise: blueNoise,
                    frameCount: frameRing.FrameCount);
                restirPass = new(
                    device, bindless, width, height,
                    sharedBlueNoise: blueNoise,
                    frameCount: frameRing.FrameCount,
                    scale: RestirScale.Half);
                restirDenoiser = new(
                    device, bindless, width, height,
                    frameCount: frameRing.FrameCount,
                    scale: RestirScale.Half);
                taaPass = new(device, bindless, width, height);
                postPass = new(device, bindless, width, height);

                long hudVersion = 0;
                void UpdateHudText(float fps, float frameMs, long nowMs)
                {
                    if (thingPass is null)
                    {
                        return;
                    }

                    hudVersion++;
                    var volMs = smoothedTimings.GetValueOrDefault("Volumetrics") + smoothedTimings.GetValueOrDefault("VolResolve");
                    var restirMs = smoothedTimings.GetValueOrDefault("ReSTIR+Denoise");
                    var pbrMs = smoothedTimings.GetValueOrDefault("PBR+Sky");
                    var pauseTag = paused ? " | PAUSED" : string.Empty;
                    var title = $"FENSALIR v2 // SPONZA LIVE | FPS: {fps:0.0} ({frameMs:0.0}ms) | VOL: {volMs:0.0}ms | RESTIR: {restirMs:0.0}ms | PBR: {pbrMs:0.0}ms{pauseTag}";

                    string subtitle;
                    if (toastMessage is not null && nowMs < toastUntilMs)
                    {
                        subtitle = toastMessage;
                    }
                    else
                    {
                        toastMessage = null;
                        var restirText = restirEnabled ? "ON (64 VPLs)" : "OFF";
                        var volText = volEnabled ? (marchScale == VolumetricMarchScale.Half ? "HALF" : "FULL") : "OFF";
                        subtitle = $"MODE: {preset.Label} | RESTIR: {restirText} | VOL: {volText} | WASD/QE FLY | RMB/ARROWS LOOK | 1/2 TIME | R/V/H | P PAUSE | F12 SHOT | CTRL+Q QUIT";
                    }

                    ConfigureHud(thingPass, "fensalir.sponza", hudVersion, title, subtitle, width);
                }

                void RecreateSizeDependentPasses(uint newW, uint newH)
                {
                    pbrPass = new PbrMeshPass(device, bindless, newW, newH, frameCount: frameRing.FrameCount);
                    gtaoPass = new GtaoPass(device, bindless, newW, newH);
                    contactShadowPass = new ContactShadowPass(device, bindless, newW, newH, frameCount: frameRing.FrameCount);
                    volumetricPass = new VolumetricPass(
                        device, bindless, newW, newH,
                        marchScale: marchScale,
                        sharedBlueNoise: blueNoise,
                        frameCount: frameRing.FrameCount);
                    restirPass = new RestirDiPass(
                        device, bindless, newW, newH,
                        sharedBlueNoise: blueNoise,
                        frameCount: frameRing.FrameCount,
                        scale: RestirScale.Half);
                    restirDenoiser = new RestirDenoiserPass(
                        device, bindless, newW, newH,
                        frameCount: frameRing.FrameCount,
                        scale: RestirScale.Half);
                    taaPass = new TaaPass(device, bindless, newW, newH);
                    postPass = new PostPass(device, bindless, newW, newH);
                    thingPass = thingAvailable
                        ? TryCreateThingPass(device, bindless, newW, newH, fontPath, frameRing.FrameCount)
                        : null;
                }

                // 4 carved octagonal stone corner basins (exact Sponza.gltf mesh[0] prim[95] rim centers).
                var cornerBasins = DefaultCornerBasins;

                // 2 distant rear courtyard hanging bowls for corridor depth (exact Sponza.gltf bounds).
                var distantCourtyardBowls = DefaultDistantCourtyardBowls;

                var sponzaBrickCfg = VolumetricBrickmapConfig.Default;
                var emitters = BuildEmitters(cornerBasins, distantCourtyardBowls);
                var drawItems = new[]
                {
                    new PbrMeshPass.DrawItem(sponza, Matrix4x4.Identity),
                };

                // Initial Cut 7c camera pose.
                var camPos = new Vector3(-7.2f, 2.2f, -0.4f);
                var initialDir = Vector3.Normalize(new Vector3(7.0f, 3.2f, 0.1f) - camPos);
                var yaw = MathF.Atan2(initialDir.Z, initialDir.X);
                var pitch = MathF.Asin(Math.Clamp(initialDir.Y, -0.99f, 0.99f));

                var clock = Stopwatch.StartNew();
                var lastSeconds = clock.Elapsed.TotalSeconds;
                long lastHudUpdateMs = -HudUpdateIntervalMs;
                float smoothedFps = 60.0f;
                float smoothedMs = 16.67f;
                float pausedAnimTime = 2.0f;
                float animTimeOffset = 2.0f;

                var prevJitterNdc = Vector2.Zero;
                var prevViewProj = Matrix4x4.Identity;
                var hasPrevViewProj = false;
                uint frameIndex = 0;

                // Edge-trigger key state.
                var prev1 = false;
                var prev2 = false;
                var prevR = false;
                var prevV = false;
                var prevH = false;
                var prevP = false;
                var prevF11 = false;
                var prevAltEnter = false;
                var prevF12 = false;
                var wasRightDown = false;
                var lastMousePos = Vector2.Zero;
                var hudDirty = false;

                UpdateHudText(smoothedFps, smoothedMs, clock.ElapsedMilliseconds);

                while (true)
                {
                    if (isHeadless)
                    {
                        if (frameIndex >= frameTotal)
                        {
                            break;
                        }
                    }
                    else
                    {
                        if (!window!.PumpMessages())
                        {
                            break;
                        }

                        if (IsIconic(window.Handle))
                        {
                            Thread.Sleep(16);
                            continue;
                        }

                        var clientW = (uint)window.ClientWidth;
                        var clientH = (uint)window.ClientHeight;
                        if (clientW > 0 && clientH > 0 && (clientW != device.Width || clientH != device.Height))
                        {
                            device.WaitForIdle();
                            DisposeSizeDependentPasses();
                            device.Resize(clientW, clientH);
                            width = clientW;
                            height = clientH;
                            RecreateSizeDependentPasses(width, height);
                            taaPass.ResetHistory();
                            restirPass.ResetHistory();
                            restirDenoiser.ResetHistory();
                            hasPrevViewProj = false;
                            prevJitterNdc = Vector2.Zero;
                            hudDirty = true;
                        }
                    }

                    var nowSeconds = clock.Elapsed.TotalSeconds;
                    var dt = isHeadless
                        ? 0.04f
                        : (float)Math.Clamp(nowSeconds - lastSeconds, 0.0001, 0.1);
                    lastSeconds = nowSeconds;

                    if (!isHeadless && frameIndex > 0)
                    {
                        var instMs = dt * 1000.0f;
                        var instFps = 1.0f / dt;
                        smoothedMs = float.Lerp(smoothedMs, instMs, 0.12f);
                        smoothedFps = float.Lerp(smoothedFps, instFps, 0.12f);
                    }

                    // Focus-gated interactive controls.
                    var modeChanged = false;
                    var volScaleToggleRequested = false;
                    var screenshotRequested = false;
                    if (!isHeadless && GetForegroundWindow() == window!.Handle)
                    {
                        var ctrlDown = IsKeyDown(VkControl);
                        var altDown = IsKeyDown(VkMenu);
                        var lWinDown = IsKeyDown(VkLWin);
                        var rWinDown = IsKeyDown(VkRWin);
                        var ignoreMovement = ShouldIgnoreMovementInput(lWinDown, rWinDown, altDown, ctrlDown);

                        // Quit ONLY on window close (X), Alt+F4 (WM_CLOSE), or Ctrl+Q. Never bare Esc.
                        if (ctrlDown && IsKeyDown(VkQ))
                        {
                            break;
                        }

                        var f11Down = IsKeyDown(VkF11);
                        var altEnterDown = altDown && IsKeyDown(VkReturn);
                        if ((f11Down && !prevF11) || (altEnterDown && !prevAltEnter))
                        {
                            window.ToggleBorderlessFullscreen();
                        }
                        prevF11 = f11Down;
                        prevAltEnter = altEnterDown;

                        var f12Down = IsKeyDown(VkF12);
                        if (f12Down && !prevF12)
                        {
                            screenshotRequested = true;
                        }
                        prevF12 = f12Down;

                        if (!ignoreMovement)
                        {
                            var k1 = IsKeyDown(Vk1);
                            if (k1 && !prev1 && lightingMode != LightingMode.Twilight)
                            {
                                lightingMode = LightingMode.Twilight;
                                modeChanged = true;
                            }
                            prev1 = k1;

                            var k2 = IsKeyDown(Vk2);
                            if (k2 && !prev2 && lightingMode != LightingMode.Noon)
                            {
                                lightingMode = LightingMode.Noon;
                                modeChanged = true;
                            }
                            prev2 = k2;

                            var kR = IsKeyDown(VkR);
                            if (kR && !prevR)
                            {
                                restirEnabled = !restirEnabled;
                                if (restirEnabled)
                                {
                                    restirPass.ResetHistory();
                                    restirDenoiser.ResetHistory();
                                }
                                hudDirty = true;
                            }
                            prevR = kR;

                            var kV = IsKeyDown(VkV);
                            if (kV && !prevV)
                            {
                                volEnabled = !volEnabled;
                                volumetricPass.ResetHistory();
                                hudDirty = true;
                            }
                            prevV = kV;

                            var kH = IsKeyDown(VkH);
                            if (kH && !prevH)
                            {
                                volScaleToggleRequested = true;
                            }
                            prevH = kH;

                            var kP = IsKeyDown(VkP);
                            if (kP && !prevP)
                            {
                                if (!paused)
                                {
                                    pausedAnimTime = (float)nowSeconds + animTimeOffset;
                                    paused = true;
                                }
                                else
                                {
                                    animTimeOffset = pausedAnimTime - (float)nowSeconds;
                                    paused = false;
                                }
                                hudDirty = true;
                            }
                            prevP = kP;

                            // Look: Arrow keys.
                            if (IsKeyDown(VkLeft)) yaw -= ArrowLookSpeed * dt;
                            if (IsKeyDown(VkRight)) yaw += ArrowLookSpeed * dt;
                            if (IsKeyDown(VkUp)) pitch = Math.Clamp(pitch + ArrowLookSpeed * dt, -MaxPitchRadians, MaxPitchRadians);
                            if (IsKeyDown(VkDown)) pitch = Math.Clamp(pitch - ArrowLookSpeed * dt, -MaxPitchRadians, MaxPitchRadians);

                            // Move: WASD + Space/E (up) + Q (down) + Shift (3x sprint). Ctrl NEVER moves camera.
                            var forward = GetForwardVector(yaw, pitch);
                            var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
                            var move = Vector3.Zero;
                            if (IsKeyDown(VkW)) move += forward;
                            if (IsKeyDown(VkS)) move -= forward;
                            if (IsKeyDown(VkD)) move += right;
                            if (IsKeyDown(VkA)) move -= right;
                            if (IsKeyDown(VkSpace) || IsKeyDown(VkE)) move += Vector3.UnitY;
                            if (IsKeyDown(VkQ)) move -= Vector3.UnitY;

                            if (move.LengthSquared() > 1e-6f)
                            {
                                var speed = BaseMoveSpeed * (IsKeyDown(VkShift) ? SprintMultiplier : 1.0f);
                                camPos += Vector3.Normalize(move) * (speed * dt);
                            }
                        }
                        else
                        {
                            prev1 = false;
                            prev2 = false;
                            prevR = false;
                            prevV = false;
                            prevH = false;
                            prevP = false;
                        }

                        // Look: RMB drag (always allowed even while paused).
                        var rightDown = input.IsMouseDown(MouseButton.Right);
                        if (rightDown)
                        {
                            if (wasRightDown)
                            {
                                var delta = input.MousePosition - lastMousePos;
                                yaw += delta.X * MouseLookSensitivity;
                                pitch = Math.Clamp(pitch - delta.Y * MouseLookSensitivity, -MaxPitchRadians, MaxPitchRadians);
                            }
                            lastMousePos = input.MousePosition;
                        }
                        wasRightDown = rightDown;
                    }
                    else
                    {
                        prev1 = false;
                        prev2 = false;
                        prevR = false;
                        prevV = false;
                        prevH = false;
                        prevP = false;
                        prevF11 = false;
                        prevAltEnter = false;
                        prevF12 = false;
                        wasRightDown = false;
                    }

                    if (!isHeadless)
                    {
                        input.BeginFrame();
                    }

                    if (volScaleToggleRequested)
                    {
                        device.WaitForIdle();
                        marchScale = marchScale == VolumetricMarchScale.Half
                            ? VolumetricMarchScale.Full
                            : VolumetricMarchScale.Half;
                        volumetricPass.Dispose();
                        volumetricPass = new VolumetricPass(
                            device, bindless, width, height,
                            marchScale: marchScale,
                            sharedBlueNoise: blueNoise,
                            frameCount: frameRing.FrameCount);
                        hudDirty = true;
                    }

                    var elapsedAnimTime = isHeadless
                        ? frameIndex * 0.04f + 2.0f
                        : (paused ? pausedAnimTime : (float)nowSeconds + animTimeOffset);

                    if (motionProofMode && frameIndex == 32 && lightingMode != LightingMode.Noon)
                    {
                        lightingMode = LightingMode.Noon;
                        modeChanged = true;
                    }

                    preset = BuildPreset(lightingMode, elapsedAnimTime);
                    if (modeChanged)
                    {
                        atmospherePass.SetPreset(preset.Atmosphere);
                        volumetricPass.ResetHistory();
                        taaPass.ResetHistory();
                        restirPass.ResetHistory();
                        restirDenoiser.ResetHistory();
                        hasPrevViewProj = false;
                        prevJitterNdc = Vector2.Zero;
                        hudDirty = true;
                    }

                    var nowMs = clock.ElapsedMilliseconds;
                    if (hudDirty || nowMs - lastHudUpdateMs >= HudUpdateIntervalMs)
                    {
                        UpdateHudText(smoothedFps, smoothedMs, nowMs);
                        lastHudUpdateMs = nowMs;
                        hudDirty = false;
                    }

                    Vector3 target;
                    if (motionProofMode)
                    {
                        var basinTarget = cornerBasins[0] + new Vector3(0f, 0.18f, 0f);
                        if (frameIndex <= 7)
                        {
                            // Close-up inside north corridor (~2.2m away, clear view of NW octagonal stone corner basin).
                            camPos = new Vector3(-7.40f, 1.60f, -3.592f);
                            target = basinTarget;
                        }
                        else if (frameIndex <= 15)
                        {
                            // Smooth lateral/orbit sweep inside the north corridor tracking the NW stone corner basin.
                            var u = (frameIndex - 7) / 8.0f;
                            camPos = new Vector3(
                                float.Lerp(-7.40f, -7.80f, u),
                                1.65f,
                                float.Lerp(-3.592f, -3.05f, u));
                            target = basinTarget;
                        }
                        else if (frameIndex <= 23)
                        {
                            // Hard camera cut to courtyard mid-shot (~6m) — reset temporal histories cleanly.
                            if (frameIndex == 16)
                            {
                                hasPrevViewProj = false;
                                prevJitterNdc = Vector2.Zero;
                                volumetricPass.ResetHistory();
                                taaPass.ResetHistory();
                                restirPass.ResetHistory();
                                restirDenoiser.ResetHistory();
                            }
                            camPos = new Vector3(-4.0f, 2.05f, -0.65f);
                            target = new Vector3(3.9f, 1.25f, -0.3f);
                        }
                        else if (frameIndex <= 31)
                        {
                            // Hard camera cut down north colonnade looking at far NE corner basin (~16.8m, L1 cascade).
                            if (frameIndex == 24)
                            {
                                hasPrevViewProj = false;
                                prevJitterNdc = Vector2.Zero;
                                volumetricPass.ResetHistory();
                                taaPass.ResetHistory();
                                restirPass.ResetHistory();
                                restirDenoiser.ResetHistory();
                            }
                            camPos = new Vector3(-7.80f, 1.85f, -3.592f);
                            target = cornerBasins[2] + new Vector3(0f, 0.35f, 0f);
                        }
                        else
                        {
                            // Noon courtyard & sky shot (matches operator screenshot angle with clear sky below HUD).
                            camPos = new Vector3(-6.50f, 1.85f, -0.18f);
                            target = new Vector3(10.0f, 8.20f, -0.18f);
                        }
                    }
                    else
                    {
                        var forwardDir = GetForwardVector(yaw, pitch);
                        target = camPos + forwardDir * 10.0f;
                    }

                    var aspect = (float)width / Math.Max(1u, height);
                    var view = Matrix4x4.CreateLookAt(camPos, target, Vector3.UnitY);
                    var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(FieldOfViewRadians, aspect, ZNear, ZFar);
                    var viewProjUnjittered = view * projUnjittered;
                    if (!Matrix4x4.Invert(viewProjUnjittered, out var invViewProjUnjittered))
                    {
                        invViewProjUnjittered = Matrix4x4.Identity;
                    }

                    if (!hasPrevViewProj)
                    {
                        prevViewProj = viewProjUnjittered;
                        hasPrevViewProj = true;
                    }

                    var jitterPx = TaaPass.GetJitterPixels((int)frameIndex);
                    var jitterNdc = TaaPass.JitterPixelsToNdc(jitterPx, width, height);
                    var projJittered = TaaPass.ApplyProjectionJitter(projUnjittered, jitterPx, width, height);
                    var viewProjJittered = view * projJittered;
                    if (!Matrix4x4.Invert(projJittered, out var invProjJittered))
                    {
                        invProjJittered = Matrix4x4.Identity;
                    }

                    var frameId = nextFrameId++;
                    var slot = frameRing.BeginFrame();
                    if (frameRing.CompletedFrameId > completedFrameId && frameRing.CompletedFrameId < frameId)
                    {
                        completedFrameId = frameRing.CompletedFrameId;
                    }

                    // Safe to read GPU timestamps now that FrameRing waited for this slot's Direct & Compute fences.
                    ReadSlotTimings(slot.Index);

                    string? motionProofFile = null;
                    if (motionProofMode)
                    {
                        motionProofFile = frameIndex switch
                        {
                            7 => "closeup_2m.png",
                            11 => "motion_f12.png",
                            15 => "motion_f16.png",
                            23 => "mid_6m.png",
                            31 => "hallway_18m.png",
                            39 => "noon_courtyard.png",
                            _ => null,
                        };
                    }

                    // 1. Direct prepass: 4-split PSSM shadow map + Reverse-Z depth prepass.
                    directProfiler.BeginFrame(slot.Index);
                    using (var cmdPre = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
                    {
                        directProfiler.BeginScope(cmdPre, "Shadow+Prepass");
                        var shadowSrv = shadowPass.Record(
                            cmdPre, slot.Index, camPos, target, Vector3.UnitY,
                            FieldOfViewRadians, aspect, ZNear, ShadowMaxDistance,
                            preset.SunDir, preset.SunColor, preset.SunIntensity, preset.IblIntensity,
                            drawItems);
                        pbrPass.RecordDepthPrepass(cmdPre, slot.Index, viewProjJittered, drawItems, transitionForComputeRead: true);
                        var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProjUnjittered, prevViewProj, viewProjJittered, camPos, jitterNdc, prevJitterNdc);
                        directProfiler.EndScope(cmdPre, "Shadow+Prepass");
                        cmdPre.Close();
                        device.DirectQueue.ExecuteCommandList(cmdPre);

                        // 2. Async Compute: GTAO, screen-space contact shadows, atmosphere LUT, unified volumetrics.
                        var preToken = asyncCompute.SignalFromDirectQueue();
                        computeProfiler.BeginFrame(slot.Index);
                        var computeToken = asyncCompute.SubmitAfterDirect(slot, bindless, preToken, computeCmd =>
                        {
                            computeProfiler.BeginScope(computeCmd, "GTAO+CS");
                            gtaoPass.RecordCompute(
                                computeCmd, pbrPass.DepthSrv, invProjJittered,
                                radius: 1.35f, intensity: 1.0f, power: 1.55f, falloffRange: 2.8f, depthSigma: 0.006f);
                            contactShadowPass.RecordComputeScreenSpace(
                                computeCmd, slot.Index, pbrPass.DepthSrv,
                                view, projJittered, invProjJittered,
                                preset.SunDir, blueNoiseSrv: blueNoise.Srv, frameIndex: frameIndex);
                            atmospherePass.RecordComputeIfDirty(computeCmd, slot.Index);
                            computeProfiler.EndScope(computeCmd, "GTAO+CS");
                            if (volEnabled)
                            {
                                computeProfiler.BeginScope(computeCmd, "Volumetrics");
                                volumetricPass.RecordAsyncCompute(
                                    computeCmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                                    preset.HeightFog, preset.Clouds, emitters,
                                    preset.SunDir, sunIntensity: preset.SunIntensity, sunColor: preset.SunColor,
                                    brickmapConfig: sponzaBrickCfg,
                                    shadowDataSrv: shadowSrv,
                                    frameIndex: frameIndex,
                                    timeSeconds: elapsedAnimTime,
                                    cameraPos: camPos);
                                computeProfiler.EndScope(computeCmd, "Volumetrics");
                            }
                            computeProfiler.Resolve(computeCmd, slot.Index);
                        });
                        asyncCompute.WaitOnDirectQueue(computeToken);

                        // 3. Direct queue: PBR MRT + Sky + ReSTIR DI + Volumetric Resolve + TAA + Post + Thing HUD.
                        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                        gtaoPass.AoFinal.Transition(cmd, ResourceStates.PixelShaderResource);
                        contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.PixelShaderResource);

                        directProfiler.BeginScope(cmd, "PBR+Sky");
                        pbrPass.Record(
                            cmd, slot.Index, viewProjUnjittered, camPos, drawItems,
                            new Color4(0f, 0f, 0f, 1f), ibl, shadowSrv,
                            usedDepthPrepass: true,
                            aoSrv: gtaoPass.AoSrv,
                            contactShadowSrv: contactShadowPass.ContactShadowSrv,
                            prevViewProj: prevViewProj,
                            viewProjJittered: viewProjJittered,
                            jitterNdc: jitterNdc,
                            prevJitterNdc: prevJitterNdc,
                            skyVisSrv: skyVisPass.SkyVisSrv,
                            heightOccSrv: skyVisPass.HeightOccSrv,
                            skyVisWorldMinXZ: skyVisWorldMinXZ,
                            skyVisWorldSizeXZ: skyVisWorldSizeXZ,
                            iblTint: preset.IblTint);

                        skyPass.Record(cmd, pbrPass, invViewProjUnjittered, atmospherePass, preset.SunDir, preset.SunIntensity, preset.SkyExposure, preset.SunColor, frameSlotIndex: slot.Index);
                        directProfiler.EndScope(cmd, "PBR+Sky");

                        if (restirEnabled)
                        {
                            directProfiler.BeginScope(cmd, "ReSTIR+Denoise");
                            var vpls = BuildBrazierVpls(cornerBasins, distantCourtyardBowls, elapsedAnimTime);
                            restirDenoiser.PrepareRawTarget(cmd);
                            restirPass.Record(
                                cmd, slot.Index, camSrv, pbrPass, vpls, frameIndex,
                                zNear: ZNear, zFar: ZFar,
                                outputRadianceUav: restirDenoiser.RawUav,
                                demodulateAlbedo: true);
                            restirDenoiser.Record(cmd, slot.Index, pbrPass, zNear: ZNear, zFar: ZFar, demodulateAlbedo: true);
                            directProfiler.EndScope(cmd, "ReSTIR+Denoise");
                        }

                        directProfiler.BeginScope(cmd, "TAA");
                        taaPass.Record(
                            cmd, camSrv, pbrPass.HdrColor, pbrPass.HdrColorSrv,
                            pbrPass.DepthTarget, pbrPass.DepthSrv, pbrPass.VelocityTarget, pbrPass.VelocitySrv,
                            frameIndex);
                        directProfiler.EndScope(cmd, "TAA");

                        if (volEnabled)
                        {
                            directProfiler.BeginScope(cmd, "VolResolve");
                            volumetricPass.RecordResolve(
                                cmd, slot.Index, camSrv, pbrPass,
                                taaPass.OutputHdr, taaPass.OutputSrv);
                            directProfiler.EndScope(cmd, "VolResolve");
                        }

                        gtaoPass.AoFinal.Transition(cmd, ResourceStates.Common);
                        contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.Common);

                        // Windowed D3D12 hygiene: swapchain backbuffer must transition Present -> RenderTarget -> Present.
                        ID3D12Resource? backBuffer = null;
                        if (!isHeadless)
                        {
                            backBuffer = device.GetCurrentRenderTargetResource();
                            cmd.ResourceBarrierTransition(backBuffer, ResourceStates.Present, ResourceStates.RenderTarget);
                        }

                        directProfiler.BeginScope(cmd, "Post");
                        var rtv = device.GetCurrentRtv();
                        if (volEnabled)
                        {
                            postPass.Record(cmd, pbrPass.HdrColor, pbrPass.HdrColorSrv, rtv, exposure: preset.Exposure, bloomIntensity: preset.BloomIntensity);
                        }
                        else
                        {
                            postPass.Record(cmd, taaPass.OutputHdr, taaPass.OutputSrv, rtv, exposure: preset.Exposure, bloomIntensity: preset.BloomIntensity);
                        }

                        if (thingPass is not null)
                        {
                            thingPass.StepCompileAndRecord(
                                cmd, slot.Index,
                                nowMs: (long)(frameId * 16),
                                frameId: frameId,
                                completedFrameId: completedFrameId,
                                dstRtv: rtv,
                                scale: 1.0f);
                        }
                        directProfiler.EndScope(cmd, "Post");
                        directProfiler.Resolve(cmd, slot.Index);
                        slotHasTiming[slot.Index] = true;

                        if (isHeadless && (motionProofFile is not null || (frameIndex == frameTotal - 1 && !string.IsNullOrWhiteSpace(options.CapturePath))))
                        {
                            device.RecordCopyHeadlessToReadback(cmd);
                        }

                        if (!isHeadless && backBuffer is not null)
                        {
                            if (screenshotRequested)
                            {
                                device.RecordCopyRenderTargetToReadback(cmd, backBuffer, ResourceStates.RenderTarget);
                            }

                            cmd.ResourceBarrierTransition(backBuffer, ResourceStates.RenderTarget, ResourceStates.Present);
                        }

                        cmd.Close();
                        device.DirectQueue.ExecuteCommandList(cmd);
                    }

                    if (!isHeadless)
                    {
                        device.Present(1);
                        if (screenshotRequested)
                        {
                            device.WaitForIdle();
                            Directory.CreateDirectory(ScreenshotDirectory);
                            var fileName = $"sponza_{DateTime.Now:yyyyMMdd_HHmmss}.png";
                            var fullPath = Path.Combine(ScreenshotDirectory, fileName);
                            var bgra = device.ReadCaptureBgraPixels();
                            PngImageWriter.WriteBgra(fullPath, (int)width, (int)height, bgra);
                            toastMessage = $"SAVED: {fileName}";
                            toastUntilMs = clock.ElapsedMilliseconds + 3000;
                            hudDirty = true;
                            Console.WriteLine($"Saved screenshot: {fullPath}");
                        }
                    }

                    frameRing.EndFrame(device.DirectQueue);

                    if (motionProofFile is not null)
                    {
                        device.WaitForIdle();
                        var outPath = Path.Combine(options.MotionProofDir!, motionProofFile);
                        var bgra = device.ReadHeadlessBgraPixels();
                        PngImageWriter.WriteBgra(outPath, (int)width, (int)height, bgra);
                        Console.WriteLine($"Captured motion-proof frame {frameIndex}: {Path.GetFullPath(outPath)}");
                    }

                    prevViewProj = viewProjUnjittered;
                    prevJitterNdc = jitterNdc;
                    frameIndex++;
                }

                device.WaitForIdle();

                // Drain remaining unread profiler slots.
                for (var s = 0; s < frameRing.FrameCount; s++)
                {
                    ReadSlotTimings(s);
                }

                if (motionProofMode && timingCounts.Count > 0)
                {
                    Console.WriteLine("=== Motion-Proof Mean GPU Pass Timings ===");
                    double totalMean = 0.0;
                    foreach (var kv in timingSums.OrderBy(k => k.Key, StringComparer.Ordinal))
                    {
                        var mean = kv.Value / Math.Max(1, timingCounts[kv.Key]);
                        totalMean += mean;
                        Console.WriteLine($"  {kv.Key,-18}: {mean,6:0.000} ms ({timingCounts[kv.Key]} samples)");
                    }
                    Console.WriteLine($"  {"TOTAL (sum)",-18}: {totalMean,6:0.000} ms");
                }

                var errors = device.DrainValidationErrors();
                if (errors.Count > 0)
                {
                    foreach (var err in errors)
                    {
                        Console.Error.WriteLine($"D3D12 validation error: {err}");
                    }
                    return 2;
                }

                if (isHeadless && !motionProofMode && !string.IsNullOrWhiteSpace(options.CapturePath))
                {
                    var captureDir = Path.GetDirectoryName(Path.GetFullPath(options.CapturePath));
                    if (!string.IsNullOrEmpty(captureDir))
                    {
                        Directory.CreateDirectory(captureDir);
                    }
                    var bgra = device.ReadHeadlessBgraPixels();
                    PngImageWriter.WriteBgra(options.CapturePath, (int)width, (int)height, bgra);
                    Console.WriteLine($"Captured Sponza showcase frame ({frameTotal} frames): {Path.GetFullPath(options.CapturePath)}");
                }

                return 0;
            }
            finally
            {
                device.WaitForIdle();
                DisposeSizeDependentPasses();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Sponza showcase failed ({ex.GetType().Name}): {ex.Message}");
            return 1;
        }
    }

    private static Vector3 GetForwardVector(float yaw, float pitch)
    {
        var cosPitch = MathF.Cos(pitch);
        return Vector3.Normalize(new Vector3(
            MathF.Cos(yaw) * cosPitch,
            MathF.Sin(pitch),
            MathF.Sin(yaw) * cosPitch));
    }

    public static VolumetricEmitterGpu[] BuildEmitters(Vector3[] cornerBasins, Vector3[] distantCourtyardBowls)
    {
        var emitters = new List<VolumetricEmitterGpu>(cornerBasins.Length * 5 + distantCourtyardBowls.Length);
        for (var i = 0; i < cornerBasins.Length; i++)
        {
            var rimCenter = cornerBasins[i];
            // Start cleanly inside the upper cavity (just below the 1.064m stone rim, inner lip r=0.4345m)
            // so the 5-capsule asymmetric hearth cluster fills the stone basin with zero outer-wall clipping.
            var basePos = rimCenter + new Vector3(0f, -0.06f, 0f);

            // Rotate cluster per corner basin so each hearth looks unique.
            // Basin 0 (NW) is viewed from +X looking -X, where screen-right is -Z:
            // angle = 0 maps local +X (right) -> world -Z, local +Z (depth) -> world -X.
            var yaw = i * 1.5707963f;
            var cosY = MathF.Cos(yaw);
            var sinY = MathF.Sin(yaw);
            Vector3 Local(float right, float up, float depth) => new(
                -right * sinY - depth * cosY,
                up,
                -right * cosY + depth * sinY);

            // 1. Commanding tall asymmetric S-curving main flame plume (unified roaring core -> slender curling crown).
            emitters.Add(VolumetricEmitterGpu.CreateBrazierFlame(
                basePos + Local(-0.02f, -0.01f, 0.02f),
                basePos + Local(-0.03f, 1.18f, -0.01f),
                baseRadius: 0.175f,
                tipRadius: 0.036f,
                tempK: 2780f,
                density: 1.24f,
                emissiveBoost: 8.5f));

            // 2. Discrete roaring left fuel-bed flamelet & rising left-shoulder tongue (staggered X/Y/Z).
            emitters.Add(VolumetricEmitterGpu.CreateBrazierFlame(
                basePos + Local(-0.20f, -0.04f, -0.05f),
                basePos + Local(-0.17f, 0.54f, 0.02f),
                baseRadius: 0.145f,
                tipRadius: 0.038f,
                tempK: 2720f,
                density: 1.22f,
                emissiveBoost: 8.2f));

            // 3. Discrete center-front incandescent fuel-bed tongue tucked inside the basin rim.
            emitters.Add(VolumetricEmitterGpu.CreateBrazierFlame(
                basePos + Local(0.02f, -0.05f, -0.10f),
                basePos + Local(0.04f, 0.38f, -0.03f),
                baseRadius: 0.155f,
                tipRadius: 0.055f,
                tempK: 2820f,
                density: 1.26f,
                emissiveBoost: 8.7f));

            // 4. Discrete roaring right fuel-bed lobe staggered deeper behind the rim.
            emitters.Add(VolumetricEmitterGpu.CreateBrazierFlame(
                basePos + Local(0.19f, -0.03f, 0.05f),
                basePos + Local(0.25f, 0.36f, 0.03f),
                baseRadius: 0.140f,
                tipRadius: 0.042f,
                tempK: 2700f,
                density: 1.22f,
                emissiveBoost: 8.0f));

            // 5. Graceful asymmetric right-flank curling tongue branching off mid-core (not a detached thick tower).
            emitters.Add(VolumetricEmitterGpu.CreateBrazierFlame(
                basePos + Local(0.08f, 0.06f, 0.01f),
                basePos + Local(0.26f, 0.88f, 0.03f),
                baseRadius: 0.120f,
                tipRadius: 0.034f,
                tempK: 2580f,
                density: 1.18f,
                emissiveBoost: 7.4f));
        }

        foreach (var center in distantCourtyardBowls)
        {
            // Trim hanging courtyard oil-bowl flames so base sits at the top of the bowl rim with zero under-bowl spill.
            var basePos = center + new Vector3(0f, 0.08f, 0f);
            emitters.Add(VolumetricEmitterGpu.CreateBrazierFlame(
                basePos,
                basePos + new Vector3(0f, 0.52f, 0f),
                baseRadius: 0.14f,
                tipRadius: 0.045f,
                tempK: 2500f,
                density: 1.05f,
                emissiveBoost: 6.0f));
        }

        return emitters.ToArray();
    }

    public static RestirLightGpu[] BuildBrazierVpls(Vector3[] cornerBasins, Vector3[] distantCourtyardBowls, float timeSeconds)
    {
        var vpls = new RestirLightGpu[64];
        var idx = 0;
        var animPhase = timeSeconds * 10.5f;

        // 4 octagonal stone corner basins: 12 VPLs each = 48 VPLs.
        // Lifted into the flame body (+0.34m) and softened so the stone rim glows warm golden-orange
        // instead of clipping to chalk white brighter than the fire's incandescent core.
        for (var b = 0; b < cornerBasins.Length; b++)
        {
            var c = cornerBasins[b] + new Vector3(0f, 0.34f, 0f);
            for (var k = 0; k < 12; k++)
            {
                var phase = animPhase + idx * 1.37f;
                var angle = k * (MathF.Tau / 12.0f) + MathF.Sin(phase) * 0.25f;
                var r = 0.07f + (k % 3) * 0.06f;
                var hOff = 0.12f + (k % 4) * 0.16f + MathF.Cos(phase * 1.3f) * 0.04f;
                var flicker = 0.85f + 0.30f * MathF.Sin(phase * 1.7f);
                var warmColor = Vector3.Lerp(
                    new Vector3(1.0f, 0.30f, 0.03f),
                    new Vector3(1.0f, 0.62f, 0.16f),
                    (k % 4) / 3.0f);
                vpls[idx++] = RestirLightGpu.CreatePoint(
                    c + new Vector3(MathF.Cos(angle) * r, hOff, MathF.Sin(angle) * r),
                    range: 16.0f,
                    color: warmColor,
                    intensity: 1.15f * flicker,
                    radius: 0.32f);
            }
        }

        // 2 hanging courtyard bowls: 8 VPLs each = 16 VPLs (total = 64).
        for (var b = 0; b < distantCourtyardBowls.Length; b++)
        {
            var c = distantCourtyardBowls[b] + new Vector3(0f, 0.08f, 0f);
            for (var k = 0; k < 8; k++)
            {
                var phase = timeSeconds * 9.5f + idx * 1.21f;
                var angle = k * (MathF.Tau / 8.0f) + MathF.Sin(phase) * 0.2f;
                var flicker = 0.85f + 0.30f * MathF.Sin(phase * 1.5f);
                vpls[idx++] = RestirLightGpu.CreatePoint(
                    c + new Vector3(MathF.Cos(angle) * 0.12f, 0.22f, MathF.Sin(angle) * 0.12f),
                    range: 12.0f,
                    color: new Vector3(1.0f, 0.56f, 0.16f),
                    intensity: 2.6f * flicker,
                    radius: 0.18f);
            }
        }

        return vpls;
    }

    private static FensalirSplashPass? TryCreateSplashPass(
        FensalirDevice device,
        BindlessHeap bindless,
        uint width,
        uint height,
        string fontPath,
        int frameCount)
    {
        try
        {
            return new FensalirSplashPass(device, bindless, width, height, fontPath, frameCount);
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Splash pass disabled: {ex.Message}");
            return null;
        }
    }

    private static ThingOverlayPass? TryCreateThingPass(
        FensalirDevice device,
        BindlessHeap bindless,
        uint width,
        uint height,
        string fontPath,
        int frameCount)
    {
        try
        {
            return new ThingOverlayPass(device, bindless, width, height, "fensalir.sponza", fontPath, frameCount: frameCount);
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static bool IsThingDllAvailable()
    {
        var envDll = Environment.GetEnvironmentVariable("THING_FFI_DLL");
        if (!string.IsNullOrWhiteSpace(envDll) && File.Exists(envDll))
        {
            return true;
        }

        var baseDirDll = Path.Combine(AppContext.BaseDirectory, "thing_ffi.dll");
        return File.Exists(baseDirDll)
            || File.Exists(ThingNative.DefaultDevDllPath);
    }

    private static string ResolveAssetPath(string relativePath)
    {
        var baseCandidate = Path.Combine(AppContext.BaseDirectory, relativePath);
        if (File.Exists(baseCandidate))
        {
            return baseCandidate;
        }

        var repoRoot = FindRepoRoot();
        return Path.Combine(repoRoot, "src", "Fensalir.Host", relativePath);
    }

    private static string? TryResolveAssetPath(string relativePath)
    {
        var path = ResolveAssetPath(relativePath);
        return File.Exists(path) ? path : null;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Fensalir.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        return AppContext.BaseDirectory;
    }

    private static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    private static void ConfigureHud(
        ThingOverlayPass thingPass,
        string providerId,
        long version,
        string title,
        string subtitle,
        uint viewportWidth)
    {
        thingPass.SetThemeColors(
        [
            ("hud.panel", new ThingRgba(14, 18, 26, 210)),
            ("hud.border", new ThingRgba(218, 178, 112, 230)),
            ("hud.text", new ThingRgba(244, 240, 232, 255)),
        ]);

        var cardWidth = Math.Max(620.0, viewportWidth - 36.0);
        var payload = ThingSurfaceBuilder.BuildHudSurface(
            providerId, "hud", version, title, [title, subtitle], cardWidth: cardWidth);
        thingPass.AdmitAndShowSurface(providerId, $"thing:surface:{providerId}.hud", payload);
    }
}
