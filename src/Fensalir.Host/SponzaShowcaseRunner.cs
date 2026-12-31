using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Fensalir.Contracts.Input;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Fensalir.Host.Platform;
using SharpGLTF.Memory;
using SharpGLTF.Schema2;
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
    uint Height = 720);

public static class SponzaShowcaseRunner
{
    public const string DefaultSponzaPath = @"F:\Temp\sponza\Models\Sponza\glTF\Sponza.gltf";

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
    private const int VkEscape = 0x1B;
    private const int VkSpace = 0x20;
    private const int VkLeft = 0x25;
    private const int VkUp = 0x26;
    private const int VkRight = 0x27;
    private const int VkDown = 0x28;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int Vk1 = 0x31;
    private const int Vk2 = 0x32;
    private const int VkA = 0x41;
    private const int VkD = 0x44;
    private const int VkE = 0x45;
    private const int VkH = 0x48;
    private const int VkQ = 0x51;
    private const int VkR = 0x52;
    private const int VkS = 0x53;
    private const int VkV = 0x56;
    private const int VkW = 0x57;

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
        float Exposure,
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
            SunColor: new Vector3(0.58f, 0.68f, 1.0f),
            SunIntensity: 0.8f,
            IblIntensity: 0.25f,
            Exposure: 1.35f,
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
        var sunDir = Vector3.Normalize(new Vector3(0.28f, 0.72f, -0.63f));
        return new LightingPreset(
            Mode: LightingMode.Noon,
            Label: "NOON",
            SunDir: sunDir,
            SunColor: new Vector3(1.0f, 0.96f, 0.88f),
            SunIntensity: 4.2f,
            IblIntensity: 0.75f,
            Exposure: 0.95f,
            BloomIntensity: 0.18f,
            Atmosphere: AtmospherePreset.ClearSion(sunDir),
            HeightFog: HeightFogParamsGpu.FromValleyFog(
                density: 0.008f,
                baseY: 0.0f,
                heightFalloff: 0.20f,
                maxDistance: ZFar,
                albedo: new Vector3(0.86f, 0.90f, 0.98f),
                phaseG: 0.72f,
                noiseAmplitude: 0.25f),
            Clouds: CloudParamsGpu.Cumulus(cover: 0.38f, lowCover: 0.42f, highCover: 0.25f, elapsedTime: elapsedTime));
    }

    public static int Run(SponzaShowcaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!File.Exists(options.SponzaPath))
        {
            Console.Error.WriteLine($"Sponza glTF not found: {options.SponzaPath}");
            return 1;
        }

        var width = Math.Max(64u, options.Width);
        var height = Math.Max(64u, options.Height);
        var frameTotal = Math.Max(1u, options.Frames);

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

        var brazierGlb = Path.Combine(Path.GetTempPath(), $"fensalir-sponza-brazier-{Guid.NewGuid():N}.glb");
        try
        {
            WriteBrazierBasketGlb(brazierGlb);

            var input = new InputState();
            using Win32Window? window = options.Headless
                ? null
                : Win32Window.Create(
                    "Fensalir v2 // Sponza Live",
                    (int)width,
                    (int)height,
                    input,
                    iconPath: TryResolveAssetPath(Path.Combine("Assets", "Fensalir-Icon.ico")),
                    splashBitmapPath: TryResolveAssetPath(Path.Combine("Assets", "Fensalir-Splash.bmp")));

            if (window is not null)
            {
                window.PaintSplash("Fensalir v2", "Loading Sponza live pipeline...");
                width = (uint)Math.Max(64, window.ClientWidth);
                height = (uint)Math.Max(64, window.ClientHeight);
            }

            using var device = options.Headless
                ? FensalirDevice.CreateHeadless(width, height, enableDebugLayer: options.EnableGbv, enableGpuBasedValidation: options.EnableGbv)
                : FensalirDevice.CreateWindowed(window!.Handle, width, height, enableDebugLayer: options.EnableGbv, enableGpuBasedValidation: options.EnableGbv);

            using var bindless = new BindlessHeap(device.Device);
            using var frameRing = new FrameRing(device.Device);
            using var asyncCompute = new AsyncComputeQueue(
                device.Device, device.ComputeQueue, device.DirectQueue, frameRing.CurrentSlot.ComputeAllocator);
            using var blueNoise = new BlueNoiseResource(device, bindless);

            using var ibl = IblResources.LoadAndBake(device, bindless, irrPath, pmremPath);
            using var shadowPass = new ShadowPass(device, bindless, 2048, frameRing.FrameCount);
            using var skyPass = new SkyPass(device, bindless);
            using var sponza = GltfMeshLoader.LoadFromFile(device, bindless, options.SponzaPath);
            using var brazier = GltfMeshLoader.LoadFromFile(device, bindless, brazierGlb);

            var lightingMode = LightingMode.Twilight;
            var restirEnabled = true;
            var volEnabled = true;
            var marchScale = VolumetricMarchScale.Half;

            var preset = BuildPreset(lightingMode, elapsedTime: 2.0f);
            using var atmospherePass = new AtmospherePass(device, bindless, preset.Atmosphere, frameCount: frameRing.FrameCount);

            // Size-dependent passes (recreated on resize; VolumetricPass also recreated on Half/Full toggle).
            PbrMeshPass pbrPass = new(device, bindless, width, height, frameCount: frameRing.FrameCount);
            GtaoPass gtaoPass = new(device, bindless, width, height);
            ContactShadowPass contactShadowPass = new(device, bindless, width, height, frameCount: frameRing.FrameCount);
            VolumetricPass volumetricPass = new(
                device, bindless, width, height,
                marchScale: marchScale,
                sharedBlueNoise: blueNoise,
                frameCount: frameRing.FrameCount);
            RestirDiPass restirPass = new(
                device, bindless, width, height,
                sharedBlueNoise: blueNoise,
                frameCount: frameRing.FrameCount);
            RestirDenoiserPass restirDenoiser = new(
                device, bindless, width, height,
                frameCount: frameRing.FrameCount);
            TaaPass taaPass = new(device, bindless, width, height);
            PostPass postPass = new(device, bindless, width, height);
            ThingOverlayPass? thingPass = thingAvailable
                ? TryCreateThingPass(device, bindless, width, height, fontPath, frameRing.FrameCount)
                : null;

            long hudVersion = 0;
            void UpdateHudText(float fps, float frameMs)
            {
                if (thingPass is null)
                {
                    return;
                }

                hudVersion++;
                var restirText = restirEnabled ? "ON (64 VPLs)" : "OFF";
                var volText = volEnabled ? (marchScale == VolumetricMarchScale.Half ? "HALF" : "FULL") : "OFF";
                var title = $"FENSALIR v2 // SPONZA LIVE   |   FPS: {fps:0.0} ({frameMs:0.0} ms)";
                var subtitle = $"MODE: {preset.Label} | RESTIR: {restirText} | VOL: {volText} | WASD/QE FLY | RMB/ARROWS LOOK | 1/2 TIME | R RESTIR | V VOL | H HALF/FULL | ESC QUIT";
                ConfigureHud(thingPass, "fensalir.sponza", hudVersion, title, subtitle, width);
            }

            void DisposeSizeDependentPasses()
            {
                thingPass?.Dispose();
                thingPass = null;
                postPass.Dispose();
                taaPass.Dispose();
                restirDenoiser.Dispose();
                restirPass.Dispose();
                volumetricPass.Dispose();
                contactShadowPass.Dispose();
                gtaoPass.Dispose();
                pbrPass.Dispose();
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
                    frameCount: frameRing.FrameCount);
                restirDenoiser = new RestirDenoiserPass(
                    device, bindless, newW, newH,
                    frameCount: frameRing.FrameCount);
                taaPass = new TaaPass(device, bindless, newW, newH);
                postPass = new PostPass(device, bindless, newW, newH);
                thingPass = thingAvailable
                    ? TryCreateThingPass(device, bindless, newW, newH, fontPath, frameRing.FrameCount)
                    : null;
            }

            try
            {
                // Cut 7c exact brazier placement: 2 freestanding wrought-iron basket braziers tucked behind side colonnade pillars.
                var freestandingBrazierBases = new[]
                {
                    new Vector3(0.45f, 0.0f, -3.35f),
                    new Vector3(0.85f, 0.0f,  2.95f),
                };

                // 2 distant rear courtyard hanging bowls for corridor depth.
                var distantCourtyardBowls = new[]
                {
                    new Vector3(3.90f, 1.55f, -1.76f),
                    new Vector3(3.90f, 1.55f,  1.15f),
                };

                var sponzaBrickCfg = VolumetricBrickmapConfig.Default;
                var emitters = BuildEmitters(freestandingBrazierBases, distantCourtyardBowls);
                var drawItems = new[]
                {
                    new PbrMeshPass.DrawItem(sponza, Matrix4x4.Identity),
                    new PbrMeshPass.DrawItem(brazier, Matrix4x4.CreateTranslation(freestandingBrazierBases[0])),
                    new PbrMeshPass.DrawItem(brazier, Matrix4x4.CreateRotationY(0.85f) * Matrix4x4.CreateTranslation(freestandingBrazierBases[1])),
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

                var prevJitterNdc = Vector2.Zero;
                var prevViewProj = Matrix4x4.Identity;
                var hasPrevViewProj = false;
                ulong completedFrameId = 0;
                uint frameIndex = 0;

                // Edge-trigger key state.
                var prev1 = false;
                var prev2 = false;
                var prevR = false;
                var prevV = false;
                var prevH = false;
                var prevEsc = false;
                var wasRightDown = false;
                var lastMousePos = Vector2.Zero;
                var hudDirty = false;

                UpdateHudText(smoothedFps, smoothedMs);

                while (true)
                {
                    if (options.Headless)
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
                            hasPrevViewProj = false;
                            prevJitterNdc = Vector2.Zero;
                            hudDirty = true;
                        }
                    }

                    var nowSeconds = clock.Elapsed.TotalSeconds;
                    var dt = options.Headless
                        ? 0.04f
                        : (float)Math.Clamp(nowSeconds - lastSeconds, 0.0001, 0.1);
                    lastSeconds = nowSeconds;

                    if (!options.Headless && frameIndex > 0)
                    {
                        var instMs = dt * 1000.0f;
                        var instFps = 1.0f / dt;
                        smoothedMs = float.Lerp(smoothedMs, instMs, 0.12f);
                        smoothedFps = float.Lerp(smoothedFps, instFps, 0.12f);
                    }

                    // Focus-gated interactive controls.
                    var modeChanged = false;
                    var volScaleToggleRequested = false;
                    if (!options.Headless && GetForegroundWindow() == window!.Handle)
                    {
                        var escDown = IsKeyDown(VkEscape);
                        if (escDown && !prevEsc)
                        {
                            break;
                        }
                        prevEsc = escDown;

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
                            hudDirty = true;
                        }
                        prevV = kV;

                        var kH = IsKeyDown(VkH);
                        if (kH && !prevH)
                        {
                            volScaleToggleRequested = true;
                        }
                        prevH = kH;

                        // Look: RMB drag.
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

                        // Look: Arrow keys.
                        if (IsKeyDown(VkLeft)) yaw -= ArrowLookSpeed * dt;
                        if (IsKeyDown(VkRight)) yaw += ArrowLookSpeed * dt;
                        if (IsKeyDown(VkUp)) pitch = Math.Clamp(pitch + ArrowLookSpeed * dt, -MaxPitchRadians, MaxPitchRadians);
                        if (IsKeyDown(VkDown)) pitch = Math.Clamp(pitch - ArrowLookSpeed * dt, -MaxPitchRadians, MaxPitchRadians);

                        // Move: WASD + Space/E (up) + Ctrl/Q (down) + Shift (3x sprint).
                        var forward = GetForwardVector(yaw, pitch);
                        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
                        var move = Vector3.Zero;
                        if (IsKeyDown(VkW)) move += forward;
                        if (IsKeyDown(VkS)) move -= forward;
                        if (IsKeyDown(VkD)) move += right;
                        if (IsKeyDown(VkA)) move -= right;
                        if (IsKeyDown(VkSpace) || IsKeyDown(VkE)) move += Vector3.UnitY;
                        if (IsKeyDown(VkControl) || IsKeyDown(VkQ)) move -= Vector3.UnitY;

                        if (move.LengthSquared() > 1e-6f)
                        {
                            var speed = BaseMoveSpeed * (IsKeyDown(VkShift) ? SprintMultiplier : 1.0f);
                            camPos += Vector3.Normalize(move) * (speed * dt);
                        }
                    }
                    else
                    {
                        prevEsc = false;
                        prev1 = false;
                        prev2 = false;
                        prevR = false;
                        prevV = false;
                        prevH = false;
                        wasRightDown = false;
                    }

                    if (!options.Headless)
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

                    var elapsedAnimTime = options.Headless
                        ? frameIndex * 0.04f + 2.0f
                        : (float)nowSeconds + 2.0f;

                    preset = BuildPreset(lightingMode, elapsedAnimTime);
                    if (modeChanged)
                    {
                        atmospherePass.SetPreset(preset.Atmosphere);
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
                        UpdateHudText(smoothedFps, smoothedMs);
                        lastHudUpdateMs = nowMs;
                        hudDirty = false;
                    }

                    var forwardDir = GetForwardVector(yaw, pitch);
                    var target = camPos + forwardDir * 10.0f;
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

                    var frameId = (ulong)(frameIndex + 1);
                    var slot = frameRing.BeginFrame();
                    if (frameRing.CompletedFrameId > completedFrameId && frameRing.CompletedFrameId < frameId)
                    {
                        completedFrameId = frameRing.CompletedFrameId;
                    }

                    // 1. Direct prepass: 4-split PSSM shadow map + Reverse-Z depth prepass.
                    using (var cmdPre = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator))
                    {
                        var shadowSrv = shadowPass.Record(
                            cmdPre, slot.Index, camPos, target, Vector3.UnitY,
                            FieldOfViewRadians, aspect, ZNear, ShadowMaxDistance,
                            preset.SunDir, preset.SunColor, preset.SunIntensity, preset.IblIntensity,
                            drawItems);
                        pbrPass.RecordDepthPrepass(cmdPre, slot.Index, viewProjJittered, drawItems, transitionForComputeRead: true);
                        var camSrv = pbrPass.UpdateFrameCamera(slot.Index, viewProjUnjittered, prevViewProj, viewProjJittered, camPos, jitterNdc, prevJitterNdc);
                        cmdPre.Close();
                        device.DirectQueue.ExecuteCommandList(cmdPre);

                        // 2. Async Compute: GTAO, screen-space contact shadows, atmosphere LUT, unified volumetrics.
                        var preToken = asyncCompute.SignalFromDirectQueue();
                        var computeToken = asyncCompute.SubmitAfterDirect(slot, bindless, preToken, computeCmd =>
                        {
                            gtaoPass.RecordCompute(
                                computeCmd, pbrPass.DepthSrv, invProjJittered,
                                radius: 1.35f, intensity: 1.0f, power: 1.55f, falloffRange: 2.8f, depthSigma: 0.006f);
                            contactShadowPass.RecordComputeScreenSpace(
                                computeCmd, slot.Index, pbrPass.DepthSrv,
                                view, projJittered, invProjJittered,
                                preset.SunDir, blueNoiseSrv: blueNoise.Srv, frameIndex: frameIndex);
                            atmospherePass.RecordComputeIfDirty(computeCmd, slot.Index);
                            if (volEnabled)
                            {
                                volumetricPass.RecordAsyncCompute(
                                    computeCmd, slot.Index, camSrv, pbrPass.DepthSrv, atmospherePass,
                                    preset.HeightFog, preset.Clouds, emitters,
                                    preset.SunDir, sunIntensity: preset.SunIntensity, sunColor: preset.SunColor,
                                    brickmapConfig: sponzaBrickCfg,
                                    shadowDataSrv: shadowSrv,
                                    frameIndex: frameIndex,
                                    timeSeconds: elapsedAnimTime,
                                    cameraPos: camPos);
                            }
                        });
                        asyncCompute.WaitOnDirectQueue(computeToken);

                        // 3. Direct queue: PBR MRT + Sky + ReSTIR DI + Volumetric Resolve + TAA + Post + Thing HUD.
                        using var cmd = device.Device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, slot.DirectAllocator);
                        gtaoPass.AoFinal.Transition(cmd, ResourceStates.PixelShaderResource);
                        contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.PixelShaderResource);

                        pbrPass.Record(
                            cmd, slot.Index, viewProjUnjittered, camPos, drawItems,
                            new Color4(0f, 0f, 0f, 1f), ibl, shadowSrv,
                            usedDepthPrepass: true,
                            aoSrv: gtaoPass.AoSrv,
                            contactShadowSrv: contactShadowPass.ContactShadowSrv,
                            prevViewProj: prevViewProj,
                            viewProjJittered: viewProjJittered,
                            jitterNdc: jitterNdc,
                            prevJitterNdc: prevJitterNdc);

                        skyPass.Record(cmd, pbrPass, invViewProjUnjittered, atmospherePass, preset.SunDir, preset.SunIntensity, 0.85f, preset.SunColor);

                        if (restirEnabled)
                        {
                            var vpls = BuildBrazierVpls(freestandingBrazierBases, distantCourtyardBowls, elapsedAnimTime);
                            restirDenoiser.PrepareRawTarget(cmd);
                            restirPass.Record(
                                cmd, slot.Index, camSrv, pbrPass, vpls, frameIndex,
                                zNear: ZNear, zFar: ZFar,
                                outputRadianceUav: restirDenoiser.RawUav,
                                demodulateAlbedo: true);
                            restirDenoiser.Record(cmd, slot.Index, pbrPass, zNear: ZNear, zFar: ZFar, demodulateAlbedo: true);
                        }

                        if (volEnabled)
                        {
                            volumetricPass.RecordResolve(cmd, slot.Index, camSrv, pbrPass);
                        }

                        taaPass.Record(
                            cmd, camSrv, pbrPass.HdrColor, pbrPass.HdrColorSrv,
                            pbrPass.DepthTarget, pbrPass.DepthSrv, pbrPass.VelocityTarget, pbrPass.VelocitySrv,
                            frameIndex);

                        gtaoPass.AoFinal.Transition(cmd, ResourceStates.Common);
                        contactShadowPass.MaskTarget.Transition(cmd, ResourceStates.Common);

                        // Windowed D3D12 hygiene: swapchain backbuffer must transition Present -> RenderTarget -> Present.
                        ID3D12Resource? backBuffer = null;
                        if (!options.Headless)
                        {
                            backBuffer = device.GetCurrentRenderTargetResource();
                            cmd.ResourceBarrierTransition(backBuffer, ResourceStates.Present, ResourceStates.RenderTarget);
                        }

                        var rtv = device.GetCurrentRtv();
                        postPass.Record(cmd, taaPass.OutputHdr, taaPass.OutputSrv, rtv, exposure: preset.Exposure, bloomIntensity: preset.BloomIntensity);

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

                        if (options.Headless && frameIndex == frameTotal - 1 && !string.IsNullOrWhiteSpace(options.CapturePath))
                        {
                            device.RecordCopyHeadlessToReadback(cmd);
                        }

                        if (!options.Headless && backBuffer is not null)
                        {
                            cmd.ResourceBarrierTransition(backBuffer, ResourceStates.RenderTarget, ResourceStates.Present);
                        }

                        cmd.Close();
                        device.DirectQueue.ExecuteCommandList(cmd);
                    }

                    if (!options.Headless)
                    {
                        device.Present(1);
                    }

                    frameRing.EndFrame(device.DirectQueue);
                    prevViewProj = viewProjUnjittered;
                    prevJitterNdc = jitterNdc;
                    frameIndex++;
                }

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

                if (options.Headless && !string.IsNullOrWhiteSpace(options.CapturePath))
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
        finally
        {
            if (File.Exists(brazierGlb))
            {
                try
                {
                    File.Delete(brazierGlb);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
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

    public static VolumetricEmitterGpu[] BuildEmitters(Vector3[] freestandingBrazierBases, Vector3[] distantCourtyardBowls)
    {
        var emitters = new List<VolumetricEmitterGpu>(8);
        foreach (var basePos in freestandingBrazierBases)
        {
            var bowl = basePos + new Vector3(0f, 0.72f, 0f);
            emitters.Add(VolumetricEmitterGpu.CreateBrazierFlame(
                bowl,
                bowl + new Vector3(0f, 1.18f, 0f),
                baseRadius: 0.29f,
                tipRadius: 0.15f,
                tempK: 2600f,
                density: 1.35f,
                emissiveBoost: 8.0f));
        }

        foreach (var center in distantCourtyardBowls)
        {
            emitters.Add(VolumetricEmitterGpu.CreateBrazierFlame(
                center + new Vector3(0f, 0.04f, 0f),
                center + new Vector3(0f, 0.85f, 0f),
                baseRadius: 0.32f,
                tipRadius: 0.13f,
                tempK: 2500f,
                density: 1.25f,
                emissiveBoost: 6.5f));
        }

        return emitters.ToArray();
    }

    public static RestirLightGpu[] BuildBrazierVpls(Vector3[] freestandingBrazierBases, Vector3[] distantCourtyardBowls, float timeSeconds)
    {
        var vpls = new RestirLightGpu[64];
        var idx = 0;
        var animPhase = timeSeconds * 10.5f;

        for (var b = 0; b < freestandingBrazierBases.Length; b++)
        {
            var c = freestandingBrazierBases[b] + new Vector3(0f, 0.88f, 0f);
            for (var k = 0; k < 24; k++)
            {
                var phase = animPhase + idx * 1.37f;
                var angle = k * (MathF.Tau / 24.0f) + MathF.Sin(phase) * 0.25f;
                var r = 0.10f + (k % 3) * 0.10f;
                var hOff = 0.08f + (k % 4) * 0.16f + MathF.Cos(phase * 1.3f) * 0.05f;
                var flicker = 0.85f + 0.30f * MathF.Sin(phase * 1.7f);
                var warmColor = Vector3.Lerp(
                    new Vector3(1.0f, 0.38f, 0.06f),
                    new Vector3(1.0f, 0.76f, 0.28f),
                    (k % 4) / 3.0f);
                vpls[idx++] = RestirLightGpu.CreatePoint(
                    c + new Vector3(MathF.Cos(angle) * r, hOff, MathF.Sin(angle) * r),
                    range: 16.0f,
                    color: warmColor,
                    intensity: 3.1f * flicker,
                    radius: 0.20f);
            }
        }

        for (var b = 0; b < distantCourtyardBowls.Length; b++)
        {
            var c = distantCourtyardBowls[b];
            for (var k = 0; k < 8; k++)
            {
                var phase = timeSeconds * 9.5f + idx * 1.21f;
                var angle = k * (MathF.Tau / 8.0f) + MathF.Sin(phase) * 0.2f;
                var flicker = 0.85f + 0.30f * MathF.Sin(phase * 1.5f);
                vpls[idx++] = RestirLightGpu.CreatePoint(
                    c + new Vector3(MathF.Cos(angle) * 0.18f, 0.32f, MathF.Sin(angle) * 0.18f),
                    range: 12.0f,
                    color: new Vector3(1.0f, 0.56f, 0.16f),
                    intensity: 2.8f * flicker,
                    radius: 0.24f);
            }
        }

        return vpls;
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
            || File.Exists(ThingNative.DefaultDevDllPath)
            || File.Exists(ThingNative.FallbackDevDllPath);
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
        var payload = BuildHudSurfaceMessagePack(providerId, "hud", version, title, subtitle, cardWidth);
        thingPass.AdmitAndShowSurface(providerId, $"thing:surface:{providerId}.hud", payload);
    }

    private static byte[] BuildHudSurfaceMessagePack(
        string providerId,
        string label,
        long version,
        string title,
        string subtitle,
        double cardWidth)
    {
        var w = new MsgPackWriter();

        void WriteDimPx(double px) { w.Array(2); w.UInt(0); w.Array(1); w.Double(px); }
        void WriteDimAuto() { w.Array(2); w.UInt(3); w.Array(0); }
        void WriteSize2(double cw, double ch, bool auto)
        {
            w.Array(2);
            if (auto) { WriteDimAuto(); WriteDimAuto(); }
            else { WriteDimPx(cw); WriteDimPx(ch); }
        }
        void WriteEdgesUniform(double px) { w.Array(4); WriteDimPx(px); WriteDimPx(px); WriteDimPx(px); WriteDimPx(px); }
        void WriteColorToken(string name) { w.Array(2); w.UInt(0); w.Array(1); w.Str(name); }
        void WriteColorRgba(byte r, byte g, byte b, byte a) { w.Array(2); w.UInt(1); w.Array(4); w.UInt(r); w.UInt(g); w.UInt(b); w.UInt(a); }
        void WriteBoolLiteral(bool v) { w.Array(2); w.UInt(0); w.Array(1); w.Bool(v); }
        void WriteTextLiteral(string text) { w.Array(2); w.UInt(0); w.Array(1); w.Str(text); }
        void WriteCommon(string id) { w.Array(3); w.Str(id); WriteBoolLiteral(true); w.Nil(); }

        void WriteBoxStyle(double pad, double gap, double margin = 0.0)
        {
            w.Array(21);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(1); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            WriteSize2(gap, gap, auto: false);
            WriteEdgesUniform(pad);
            WriteEdgesUniform(margin);
            WriteSize2(0, 0, auto: true);
            WriteSize2(0, 0, auto: true);
            WriteSize2(0, 0, auto: true);
            w.Array(2); w.UInt(0); w.Array(0);
            WriteEdgesUniform(0.0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Array(2); w.UInt(0); w.Array(0);
            w.Double(0.0);
            w.Double(0.0);
            WriteDimAuto();
            w.Array(0);
            w.Array(0);
        }

        void WriteTextNode(string id, string text)
        {
            w.Array(2);
            w.UInt(1);
            w.Array(9);
            WriteCommon(id);
            WriteTextLiteral(text);
            w.Str("body");
            w.Bool(false);
            w.Nil();
            w.Bool(false);
            w.Array(0);
            w.Array(0);
            w.Nil();
        }

        w.Array(6);
        w.Str(providerId);
        w.Str(label);
        w.Int(version);
        w.Str(title);

        w.Array(2);
        w.UInt(0);
        w.Array(5);
        WriteCommon("hud-card");
        WriteBoxStyle(pad: 12.0, gap: 4.0, margin: 16.0);

        w.Array(4);
        w.Array(2);
        w.UInt(1);
        w.Array(2);
        w.Array(2); w.UInt(0); w.Array(4); w.Double(0.0); w.Double(0.0); w.Double(cardWidth); w.Double(70.0);
        w.Array(2);
        w.Array(2); w.Double(0.0); WriteColorRgba(12, 16, 24, 218);
        w.Array(2); w.Double(1.0); WriteColorRgba(28, 34, 46, 198);
        w.Array(2);
        w.Array(2); w.UInt(0); w.Array(1); WriteColorToken("hud.border");
        w.Double(1.5);
        w.Array(4); w.Double(6.0); w.Double(6.0); w.Double(6.0); w.Double(6.0);
        w.Nil();

        w.Array(2); w.UInt(1); w.Array(0);

        w.Array(2);
        WriteTextNode("hud-title", title);
        WriteTextNode("hud-pipe", subtitle);

        w.Array(0);
        return w.ToArray();
    }

    private sealed class MsgPackWriter
    {
        private readonly List<byte> buf = new(512);
        public void Nil() => buf.Add(0xC0);
        public void Bool(bool v) => buf.Add(v ? (byte)0xC3 : (byte)0xC2);
        public void UInt(ulong v)
        {
            if (v <= 0x7F) buf.Add((byte)v);
            else if (v <= 0xFF) { buf.Add(0xCC); buf.Add((byte)v); }
            else if (v <= 0xFFFF) { buf.Add(0xCD); WriteU16((ushort)v); }
            else { buf.Add(0xCE); WriteU32((uint)v); }
        }
        public void Int(long v)
        {
            if (v >= 0) UInt((ulong)v);
            else { buf.Add(0xD3); WriteI64(v); }
        }
        public void Double(double v)
        {
            buf.Add(0xCB);
            Span<byte> tmp = stackalloc byte[8];
            BinaryPrimitives.WriteDoubleBigEndian(tmp, v);
            buf.AddRange(tmp);
        }
        public void Str(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            if (bytes.Length <= 31) buf.Add((byte)(0xA0 | bytes.Length));
            else if (bytes.Length <= 255) { buf.Add(0xD9); buf.Add((byte)bytes.Length); }
            else { buf.Add(0xDA); WriteU16((ushort)bytes.Length); }
            buf.AddRange(bytes);
        }
        public void Array(int count)
        {
            if (count <= 15) buf.Add((byte)(0x90 | count));
            else if (count <= 0xFFFF) { buf.Add(0xDC); WriteU16((ushort)count); }
            else { buf.Add(0xDD); WriteU32((uint)count); }
        }
        private void WriteU16(ushort v) { Span<byte> t = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(t, v); buf.AddRange(t); }
        private void WriteU32(uint v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(t, v); buf.AddRange(t); }
        private void WriteI64(long v) { Span<byte> t = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(t, v); buf.AddRange(t); }
        public byte[] ToArray() => buf.ToArray();
    }

    public static void WriteBrazierBasketGlb(string path)
    {
        var model = ModelRoot.CreateModel();

        var ironMat = model.CreateMaterial("WroughtIron");
        ironMat.InitializePBRMetallicRoughness();
        var ironBaseColor = ironMat.FindChannel("BaseColor")!.Value;
        ironBaseColor.Color = new Vector4(0.09f, 0.085f, 0.08f, 1.0f);
        var ironMr = ironMat.FindChannel("MetallicRoughness")!.Value;
        ironMr.Parameters[0].Value = 0.85f;
        ironMr.Parameters[1].Value = 0.48f;

        var logMat = model.CreateMaterial("CharredLog");
        logMat.InitializePBRMetallicRoughness();
        var logBaseColor = logMat.FindChannel("BaseColor")!.Value;
        logBaseColor.Color = new Vector4(0.07f, 0.048f, 0.032f, 1.0f);
        var logMr = logMat.FindChannel("MetallicRoughness")!.Value;
        logMr.Parameters[0].Value = 0.0f;
        logMr.Parameters[1].Value = 0.94f;

        var ironPos = new List<Vector3>();
        var ironNrm = new List<Vector3>();
        var ironUv = new List<Vector2>();
        var ironIdx = new List<uint>();

        var logPos = new List<Vector3>();
        var logNrm = new List<Vector3>();
        var logUv = new List<Vector2>();
        var logIdx = new List<uint>();

        static void AddTubeSegment(
            List<Vector3> pos, List<Vector3> nrm, List<Vector2> uv, List<uint> idx,
            Vector3 p0, Vector3 p1, float r0, float r1, int sides, bool capEnds = true)
        {
            var axis = p1 - p0;
            var len = axis.Length();
            if (len < 1e-5f) return;
            var up = axis / len;
            var refVec = MathF.Abs(up.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            var right = Vector3.Normalize(Vector3.Cross(refVec, up));
            var fwd = Vector3.Cross(up, right);

            var baseIdx = (uint)pos.Count;
            for (var s = 0; s <= sides; s++)
            {
                var u = (float)s / sides;
                var ang = u * MathF.Tau;
                var radial = right * MathF.Cos(ang) + fwd * MathF.Sin(ang);
                pos.Add(p0 + radial * r0);
                nrm.Add(radial);
                uv.Add(new Vector2(u, 0f));

                pos.Add(p1 + radial * r1);
                nrm.Add(radial);
                uv.Add(new Vector2(u, 1f));
            }
            for (var s = 0; s < sides; s++)
            {
                var i0 = baseIdx + (uint)(s * 2);
                idx.Add(i0); idx.Add(i0 + 2); idx.Add(i0 + 1);
                idx.Add(i0 + 1); idx.Add(i0 + 2); idx.Add(i0 + 3);
            }
            if (capEnds)
            {
                var c0 = (uint)pos.Count;
                pos.Add(p0); nrm.Add(-up); uv.Add(new Vector2(0.5f, 0.5f));
                for (var s = 0; s < sides; s++)
                {
                    var ang0 = (float)s / sides * MathF.Tau;
                    var ang1 = (float)(s + 1) / sides * MathF.Tau;
                    var v0 = (uint)pos.Count;
                    pos.Add(p0 + (right * MathF.Cos(ang0) + fwd * MathF.Sin(ang0)) * r0); nrm.Add(-up); uv.Add(Vector2.Zero);
                    pos.Add(p0 + (right * MathF.Cos(ang1) + fwd * MathF.Sin(ang1)) * r0); nrm.Add(-up); uv.Add(Vector2.UnitX);
                    idx.Add(c0); idx.Add(v0); idx.Add(v0 + 1);
                }
                var c1 = (uint)pos.Count;
                pos.Add(p1); nrm.Add(up); uv.Add(new Vector2(0.5f, 0.5f));
                for (var s = 0; s < sides; s++)
                {
                    var ang0 = (float)s / sides * MathF.Tau;
                    var ang1 = (float)(s + 1) / sides * MathF.Tau;
                    var v0 = (uint)pos.Count;
                    pos.Add(p1 + (right * MathF.Cos(ang0) + fwd * MathF.Sin(ang0)) * r1); nrm.Add(up); uv.Add(Vector2.Zero);
                    pos.Add(p1 + (right * MathF.Cos(ang1) + fwd * MathF.Sin(ang1)) * r1); nrm.Add(up); uv.Add(Vector2.UnitX);
                    idx.Add(c1); idx.Add(v0 + 1); idx.Add(v0);
                }
            }
        }

        static void AddTorusRing(
            List<Vector3> pos, List<Vector3> nrm, List<Vector2> uv, List<uint> idx,
            float y, float majorR, float tubeR, int majorSegs, int tubeSegs)
        {
            var baseIdx = (uint)pos.Count;
            for (var i = 0; i <= majorSegs; i++)
            {
                var u = (float)i / majorSegs;
                var theta = u * MathF.Tau;
                var cosT = MathF.Cos(theta);
                var sinT = MathF.Sin(theta);
                var center = new Vector3(cosT * majorR, y, sinT * majorR);
                var radDir = new Vector3(cosT, 0f, sinT);
                for (var j = 0; j <= tubeSegs; j++)
                {
                    var v = (float)j / tubeSegs;
                    var phi = v * MathF.Tau;
                    var n = radDir * MathF.Cos(phi) + Vector3.UnitY * MathF.Sin(phi);
                    pos.Add(center + n * tubeR);
                    nrm.Add(n);
                    uv.Add(new Vector2(u, v));
                }
            }
            var stride = (uint)(tubeSegs + 1);
            for (var i = 0; i < majorSegs; i++)
            {
                for (var j = 0; j < tubeSegs; j++)
                {
                    var a = baseIdx + (uint)i * stride + (uint)j;
                    var b = a + stride;
                    idx.Add(a); idx.Add(b); idx.Add(a + 1);
                    idx.Add(a + 1); idx.Add(b); idx.Add(b + 1);
                }
            }
        }

        // Lower & upper iron basket rings + waist collar ring.
        AddTorusRing(ironPos, ironNrm, ironUv, ironIdx, y: 0.34f, majorR: 0.16f, tubeR: 0.015f, majorSegs: 24, tubeSegs: 8);
        AddTorusRing(ironPos, ironNrm, ironUv, ironIdx, y: 0.52f, majorR: 0.23f, tubeR: 0.018f, majorSegs: 28, tubeSegs: 8);
        AddTorusRing(ironPos, ironNrm, ironUv, ironIdx, y: 0.96f, majorR: 0.37f, tubeR: 0.020f, majorSegs: 32, tubeSegs: 8);

        // Bottom grate cross-bars supporting the charred logs.
        for (var g = 0; g < 3; g++)
        {
            var ang = g * (MathF.PI / 3f);
            var dir = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang));
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, -dir * 0.22f + new Vector3(0f, 0.52f, 0f), dir * 0.22f + new Vector3(0f, 0.52f, 0f), 0.012f, 0.012f, 6);
        }

        // 3 splayed wrought-iron legs with subtle outward curve and foot pads.
        for (var l = 0; l < 3; l++)
        {
            var ang = l * (MathF.Tau / 3f);
            var dir = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang));
            var pFoot = dir * 0.33f + new Vector3(0f, 0.01f, 0f);
            var pKnee = dir * 0.21f + new Vector3(0f, 0.19f, 0f);
            var pWaist = dir * 0.16f + new Vector3(0f, 0.34f, 0f);
            var pBowl = dir * 0.23f + new Vector3(0f, 0.52f, 0f);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, pFoot, pKnee, 0.022f, 0.020f, 8);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, pKnee, pWaist, 0.020f, 0.020f, 8);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, pWaist, pBowl, 0.020f, 0.019f, 8);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, dir * 0.33f, dir * 0.33f + new Vector3(0f, 0.025f, 0f), 0.036f, 0.030f, 8);
        }

        // 12 curved vertical iron ribs flaring outward from the lower ring to the upper rim + curled finial tips.
        for (var r = 0; r < 12; r++)
        {
            var ang = r * (MathF.Tau / 12f);
            var dir = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang));
            var p0 = dir * 0.22f + new Vector3(0f, 0.50f, 0f);
            var p1 = dir * 0.27f + new Vector3(0f, 0.65f, 0f);
            var p2 = dir * 0.33f + new Vector3(0f, 0.82f, 0f);
            var p3 = dir * 0.38f + new Vector3(0f, 0.98f, 0f);
            var pTip = dir * 0.43f + new Vector3(0f, 1.03f, 0f);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, p0, p1, 0.013f, 0.013f, 6, capEnds: false);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, p1, p2, 0.013f, 0.012f, 6, capEnds: false);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, p2, p3, 0.012f, 0.011f, 6, capEnds: false);
            AddTubeSegment(ironPos, ironNrm, ironUv, ironIdx, p3, pTip, 0.011f, 0.008f, 6, capEnds: true);
        }

        // 3 dark charred logs sitting crossed inside the iron basket.
        AddTubeSegment(logPos, logNrm, logUv, logIdx, new Vector3(-0.18f, 0.56f, -0.10f), new Vector3(0.20f, 0.86f, 0.08f), 0.055f, 0.044f, 9);
        AddTubeSegment(logPos, logNrm, logUv, logIdx, new Vector3(0.16f, 0.56f, -0.14f), new Vector3(-0.14f, 0.88f, 0.16f), 0.052f, 0.040f, 9);
        AddTubeSegment(logPos, logNrm, logUv, logIdx, new Vector3(-0.04f, 0.57f, 0.19f), new Vector3(0.06f, 0.91f, -0.18f), 0.048f, 0.036f, 9);

        var mesh = model.CreateMesh("BrazierBasket");

        void AddPrimitive(List<Vector3> p, List<Vector3> n, List<Vector2> u, List<uint> i, Material mat)
        {
            var prim = mesh.CreatePrimitive();
            prim.Material = mat;
            var posAcc = model.CreateAccessor();
            posAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(p)).ToArray()), 0, p.Count, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
            prim.SetVertexAccessor("POSITION", posAcc);
            var nrmAcc = model.CreateAccessor();
            nrmAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(n)).ToArray()), 0, n.Count, new AttributeFormat(DimensionType.VEC3, EncodingType.FLOAT, false));
            prim.SetVertexAccessor("NORMAL", nrmAcc);
            var uvAcc = model.CreateAccessor();
            uvAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(u)).ToArray()), 0, u.Count, new AttributeFormat(DimensionType.VEC2, EncodingType.FLOAT, false));
            prim.SetVertexAccessor("TEXCOORD_0", uvAcc);
            var idxAcc = model.CreateAccessor();
            idxAcc.SetData(model.UseBufferView(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(i)).ToArray()), 0, i.Count, new AttributeFormat(DimensionType.SCALAR, EncodingType.UNSIGNED_INT, false));
            prim.SetIndexAccessor(idxAcc);
        }

        AddPrimitive(ironPos, ironNrm, ironUv, ironIdx, ironMat);
        AddPrimitive(logPos, logNrm, logUv, logIdx, logMat);

        var scene = model.UseScene("Default");
        var node = scene.CreateNode("Brazier");
        node.Mesh = mesh;
        model.SaveGLB(path);
    }
}
