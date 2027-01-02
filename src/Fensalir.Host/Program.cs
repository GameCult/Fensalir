using System.Diagnostics;
using Fensalir.Contracts;
using Fensalir.Contracts.Input;
using Fensalir.D3D12;
using Fensalir.D3D12.Platform;
using Fensalir.Host.Runtime;

namespace Fensalir.Host;

public static class FensalirHost
{
    public static int Main(string[] args) => Run(args);

    public static int Run(string[] args)
    {
        var headless = false;
        var sponza = false;
        var enableGbv = false;
        var borderlessFullscreen = true;
        var sponzaPath = SponzaShowcaseRunner.DefaultSponzaPath;
        uint frames = 8;
        uint width = 1280;
        uint height = 720;
        string? capturePath = null;
        string? motionProofDir = null;
        string? splashPreviewPath = null;
        string? clientAssembly = Environment.GetEnvironmentVariable("FENSALIR_CLIENT_ASSEMBLY");
        string? reloadPointer = Environment.GetEnvironmentVariable("FENSALIR_CLIENT_RELOAD_POINTER");

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--sponza":
                    sponza = true;
                    break;
                case "--sponza-path" when i + 1 < args.Length:
                    sponzaPath = args[++i];
                    break;
                case "--windowed":
                    borderlessFullscreen = false;
                    break;
                case "--headless":
                    headless = true;
                    break;
                case "--gbv":
                    enableGbv = true;
                    break;
                case "--frames" when i + 1 < args.Length && uint.TryParse(args[i + 1], out var parsedFrames):
                    frames = parsedFrames;
                    i++;
                    break;
                case "--width" when i + 1 < args.Length && uint.TryParse(args[i + 1], out var parsedWidth):
                    width = parsedWidth;
                    i++;
                    break;
                case "--height" when i + 1 < args.Length && uint.TryParse(args[i + 1], out var parsedHeight):
                    height = parsedHeight;
                    i++;
                    break;
                case "--capture" when i + 1 < args.Length:
                    capturePath = args[++i];
                    break;
                case "--splash-preview" when i + 1 < args.Length:
                    splashPreviewPath = args[++i];
                    break;
                case "--motion-proof" when i + 1 < args.Length:
                    motionProofDir = args[++i];
                    sponza = true;
                    headless = true;
                    frames = 24;
                    break;
                case "--client-assembly" when i + 1 < args.Length:
                    clientAssembly = args[++i];
                    break;
                case "--reload-pointer" when i + 1 < args.Length:
                    reloadPointer = args[++i];
                    break;
            }
        }

        if (!string.IsNullOrWhiteSpace(splashPreviewPath))
        {
            return SponzaShowcaseRunner.RunSplashPreview(splashPreviewPath, width, height, enableGbv: true);
        }

        if (sponza)
        {
            return SponzaShowcaseRunner.Run(new SponzaShowcaseOptions(
                SponzaPath: sponzaPath,
                Headless: headless,
                Frames: frames,
                CapturePath: capturePath,
                EnableGbv: enableGbv,
                Width: width,
                Height: height,
                MotionProofDir: motionProofDir,
                BorderlessFullscreen: borderlessFullscreen));
        }

        if (headless && !string.IsNullOrWhiteSpace(capturePath) && string.IsNullOrWhiteSpace(clientAssembly))
        {
            try
            {
                IReadOnlyList<string> validationErrors = [];
                AsyncComputeProofRunner.CaptureProofPng(
                    capturePath,
                    width: 512,
                    height: 512,
                    timeSeconds: 0.0f,
                    enableDebugLayer: true,
                    onValidationErrors: errors => validationErrors = errors);
                if (validationErrors.Count > 0)
                {
                    foreach (var err in validationErrors)
                    {
                        Console.Error.WriteLine($"D3D12 validation error: {err}");
                    }

                    return 2;
                }

                Console.WriteLine($"Captured SM 6.6 bindless proof frame: {Path.GetFullPath(capturePath)}");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Headless capture failed ({ex.GetType().Name}): {ex.Message}");
                return 1;
            }
        }

        var options = new FensalirRuntimeOptions(headless, capturePath);
        using var loader = new ClientRuntimeLoader(options, clientAssembly, reloadPointer);
        try
        {
            loader.Load();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Client runtime failed to start ({ex.GetType().Name}): {ex.Message}");
            return 1;
        }

        if (headless)
        {
            return RunHeadlessClient(loader, frames, width, height, capturePath, enableGbv);
        }

        var input = new InputState();
        using var window = Win32Window.Create(
            "Fensalir v2",
            Math.Max(64, (int)width),
            Math.Max(64, (int)height),
            input,
            borderlessFullscreen: borderlessFullscreen);
        using var device = FensalirDevice.CreateWindowed(
            window.Handle,
            (uint)Math.Max(64, window.ClientWidth),
            (uint)Math.Max(64, window.ClientHeight),
            enableDebugLayer: enableGbv,
            enableGpuBasedValidation: enableGbv);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, bindless: bindless, onDeviceLost: device.DeviceLostCallback);
        using var asyncCompute = new AsyncComputeQueue(
            device.Device,
            device.ComputeQueue,
            device.DirectQueue,
            frameRing.CurrentSlot.ComputeAllocator);
        using var encoder = new D3D12FrameEncoder(
            device,
            bindless,
            asyncCompute,
            frameRing.CurrentSlot.DirectAllocator);
        var clock = Stopwatch.StartNew();
        var lastSeconds = clock.Elapsed.TotalSeconds;
        ulong frameIndex = 0;

        try
        {
            while (window.PumpMessages())
            {
                var now = clock.Elapsed.TotalSeconds;
                var dt = Math.Clamp((float)(now - lastSeconds), 0.0f, 0.1f);
                lastSeconds = now;

                if (window.IsMinimized)
                {
                    window.SetPointerLock(false);
                    input.BeginFrame();
                    Thread.Sleep(16);
                    continue;
                }

                var clientWidth = (uint)Math.Max(1, window.ClientWidth);
                var clientHeight = (uint)Math.Max(1, window.ClientHeight);
                if (clientWidth != device.Width || clientHeight != device.Height)
                {
                    device.Resize(clientWidth, clientHeight);
                }

                loader.Update(dt, input);
                window.SetPointerLock(loader.WantsPointerLock);
                input.BeginFrame();

                var slot = frameRing.BeginFrame();
                var context = new FrameContext(
                    FrameIndex: frameIndex++,
                    SlotIndex: slot.Index,
                    Width: device.Width,
                    Height: device.Height,
                    TimeSeconds: (float)now,
                    DeltaSeconds: dt,
                    Headless: false);
                encoder.BeginFrame(slot, context);
                loader.EncodeFrame(encoder);
                encoder.EndFrame();

                device.Present(1);
                frameRing.EndFrame(device.DirectQueue);
            }
        }
        finally
        {
            window.SetPointerLock(false);
            device.WaitForIdle();
        }

        return 0;
    }

    private static int RunHeadlessClient(
        ClientRuntimeLoader loader,
        uint frames,
        uint width,
        uint height,
        string? capturePath,
        bool enableGbv)
    {
        var targetWidth = Math.Max(1u, width);
        var targetHeight = Math.Max(1u, height);
        using var device = FensalirDevice.CreateHeadless(
            targetWidth,
            targetHeight,
            enableDebugLayer: true,
            enableGpuBasedValidation: enableGbv);
        using var bindless = new BindlessHeap(device.Device);
        using var frameRing = new FrameRing(device.Device, bindless: bindless, onDeviceLost: device.DeviceLostCallback);
        using var asyncCompute = new AsyncComputeQueue(
            device.Device,
            device.ComputeQueue,
            device.DirectQueue,
            frameRing.CurrentSlot.ComputeAllocator);
        using var encoder = new D3D12FrameEncoder(
            device,
            bindless,
            asyncCompute,
            frameRing.CurrentSlot.DirectAllocator);

        var input = new InputState();
        const float dt = 1.0f / 60.0f;
        var timeSeconds = 0.0f;
        try
        {
            for (ulong frameIndex = 0; frameIndex < frames; frameIndex++)
            {
                input.BeginFrame();
                loader.Update(dt, input);

                var slot = frameRing.BeginFrame();
                var context = new FrameContext(
                    FrameIndex: frameIndex,
                    SlotIndex: slot.Index,
                    Width: device.Width,
                    Height: device.Height,
                    TimeSeconds: timeSeconds,
                    DeltaSeconds: dt,
                    Headless: true);
                encoder.BeginFrame(slot, context);
                loader.EncodeFrame(encoder);

                var captureThisFrame = !string.IsNullOrWhiteSpace(capturePath) && frameIndex == frames - 1;
                encoder.EndFrame(captureThisFrame ? cmd => device.RecordCopyHeadlessToReadback(cmd) : null);
                frameRing.EndFrame(device.DirectQueue);
                timeSeconds += dt;
            }
        }
        finally
        {
            device.WaitForIdle();
        }

        if (!string.IsNullOrWhiteSpace(capturePath) && frames > 0)
        {
            var bgra = device.ReadHeadlessBgraPixels();
            PngImageWriter.WriteBgra(capturePath, (int)device.Width, (int)device.Height, bgra);
            Console.WriteLine($"Captured headless client frame: {Path.GetFullPath(capturePath)}");
        }

        var validationErrors = device.DrainValidationErrors();
        if (validationErrors.Count > 0)
        {
            foreach (var err in validationErrors)
            {
                Console.Error.WriteLine($"D3D12 validation error: {err}");
            }

            return 2;
        }

        return 0;
    }
}
