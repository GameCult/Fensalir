using System.Numerics;
using System.Runtime.InteropServices;
using Fensalir.Contracts.Input;
using Fensalir.Host;
using Fensalir.D3D12.Platform;
using Fensalir.Sample.Minimal;
using StbImageSharp;

namespace Fensalir.Tests;

[Collection("D3D12Gpu")]
public sealed class ClientFpsHookTests : IDisposable
{
    private readonly string workDir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "fensalir-fps-hook-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, recursive: true);
                }

                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(50);
            }
        }
    }

    [Fact]
    public void InputState_RawMouseDelta_And_FocusUnlock_ResetCleanly()
    {
        var input = new InputState();
        input.SetFocused(true);
        input.SetPointerLocked(true);
        input.SetMousePosition(new Vector2(120.0f, 80.0f));
        input.AddRawMouseDelta(new Vector2(14.0f, -6.0f));
        input.AddRawMouseDelta(new Vector2(2.0f, 3.0f));
        input.SetKey(KeyCode.Escape, true);
        input.SetKey(KeyCode.Space, true);
        input.SetMouseButton(MouseButton.Left, true);

        Assert.True(input.IsFocused);
        Assert.True(input.IsPointerLocked);
        Assert.Equal(new Vector2(120.0f, 80.0f), input.MousePosition);
        Assert.Equal(new Vector2(120.0f, 80.0f), input.MouseDelta);
        Assert.Equal(new Vector2(16.0f, -3.0f), input.RawMouseDelta);
        Assert.True(input.IsKeyDown(KeyCode.Escape));
        Assert.True(input.IsKeyPressed(KeyCode.Space));

        input.BeginFrame();
        Assert.Equal(Vector2.Zero, input.MouseDelta);
        Assert.Equal(Vector2.Zero, input.RawMouseDelta);
        Assert.True(input.IsFocused);
        Assert.True(input.IsPointerLocked);
        Assert.True(input.IsKeyDown(KeyCode.Space));
        Assert.False(input.IsKeyPressed(KeyCode.Space));

        input.AddRawMouseDelta(new Vector2(9.0f, 4.0f));
        input.SetPointerLocked(false);
        Assert.False(input.IsPointerLocked);
        Assert.Equal(Vector2.Zero, input.RawMouseDelta);

        var snapshot = input.WithoutInteractiveInput();
        Assert.False(snapshot.IsFocused);
        Assert.False(snapshot.IsPointerLocked);
        Assert.Equal(Vector2.Zero, snapshot.RawMouseDelta);
        Assert.Equal(new Vector2(120.0f, 80.0f), snapshot.MousePosition);

        input.SetPointerLocked(true);
        input.AddRawMouseDelta(new Vector2(-5.0f, 7.0f));
        input.SetFocused(false);

        Assert.False(input.IsFocused);
        Assert.False(input.IsPointerLocked);
        Assert.Equal(Vector2.Zero, input.RawMouseDelta);
        Assert.Equal(Vector2.Zero, input.MouseDelta);
        Assert.False(input.IsKeyDown(KeyCode.Escape));
        Assert.False(input.IsKeyDown(KeyCode.Space));
        Assert.False(input.LeftMouseDown);
        Assert.Equal(new Vector2(120.0f, 80.0f), input.MousePosition);
    }

    [Fact]
    public void ShouldEngagePointerLock_Matrix()
    {
        for (var mask = 0; mask < 16; mask++)
        {
            var requested = (mask & 1) != 0;
            var isFocused = (mask & 2) != 0;
            var isMinimized = (mask & 4) != 0;
            var isInSizeMove = (mask & 8) != 0;

            var expected = requested && isFocused && !isMinimized && !isInSizeMove;
            var actual = Win32Window.ShouldEngagePointerLock(requested, isFocused, isMinimized, isInSizeMove);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void EvaluatePolledWindowFocus_ForegroundAndIconic_ClearsBothFocusAndReleasesLock()
    {
        var input = new InputState();
        input.SetFocused(true);
        input.SetPointerLocked(true);

        var whileFocused = Win32Window.EvaluatePolledWindowFocus(
            foregroundFocused: true,
            iconic: true,
            currentFocused: true,
            currentMinimized: false,
            currentPointerLocked: true,
            inputFocused: input.IsFocused,
            inputPointerLocked: input.IsPointerLocked);

        Assert.False(whileFocused.IsFocused);
        Assert.True(whileFocused.IsMinimized);
        Assert.True(whileFocused.ShouldSyncInputFocus);
        Assert.True(whileFocused.ShouldReleasePointerLock);

        input.SetFocused(whileFocused.IsFocused);
        Assert.Equal(whileFocused.IsFocused, input.IsFocused);
        Assert.False(input.IsPointerLocked);

        var whileAlreadyMinimizedAndUnfocused = Win32Window.EvaluatePolledWindowFocus(
            foregroundFocused: true,
            iconic: true,
            currentFocused: false,
            currentMinimized: true,
            currentPointerLocked: false,
            inputFocused: input.IsFocused,
            inputPointerLocked: input.IsPointerLocked);

        Assert.False(whileAlreadyMinimizedAndUnfocused.IsFocused);
        Assert.True(whileAlreadyMinimizedAndUnfocused.IsMinimized);
        Assert.False(whileAlreadyMinimizedAndUnfocused.ShouldSyncInputFocus);
        Assert.False(whileAlreadyMinimizedAndUnfocused.ShouldReleasePointerLock);

        var restoredForeground = Win32Window.EvaluatePolledWindowFocus(
            foregroundFocused: true,
            iconic: false,
            currentFocused: false,
            currentMinimized: true,
            currentPointerLocked: false,
            inputFocused: input.IsFocused,
            inputPointerLocked: input.IsPointerLocked);

        Assert.True(restoredForeground.IsFocused);
        Assert.False(restoredForeground.IsMinimized);
        Assert.True(restoredForeground.ShouldSyncInputFocus);
        Assert.False(restoredForeground.ShouldReleasePointerLock);
    }

    [Fact]
    public void TryExtractRelativeRawMouseDelta_IgnoresAbsoluteAndKeepsRelative()
    {
        var okRelative = Win32Window.TryExtractRelativeRawMouseDelta(0, 15, -9, out var relDelta);
        Assert.True(okRelative);
        Assert.Equal(new Vector2(15.0f, -9.0f), relDelta);

        var okAbsolute = Win32Window.TryExtractRelativeRawMouseDelta(0x01, 32768, 16384, out var absDelta);
        Assert.False(okAbsolute);
        Assert.Equal(Vector2.Zero, absDelta);

        var okAbsoluteWithMoveFlag = Win32Window.TryExtractRelativeRawMouseDelta(0x03, 100, 200, out var absDelta2);
        Assert.False(okAbsoluteWithMoveFlag);
        Assert.Equal(Vector2.Zero, absDelta2);
    }

    [Fact]
    public void RawInputStructLayouts_MatchWin32Abi()
    {
        var expectedHeaderSize = IntPtr.Size == 8 ? 24 : 16;
        var expectedDeviceSize = IntPtr.Size == 8 ? 16 : 12;

        Assert.Equal(expectedHeaderSize, Marshal.SizeOf<Win32Window.RawInputHeader>());
        Assert.Equal(24, Marshal.SizeOf<Win32Window.RawMouse>());
        Assert.Equal(expectedDeviceSize, Marshal.SizeOf<Win32Window.RawInputDevice>());
        Assert.Equal((IntPtr)12, Marshal.OffsetOf<Win32Window.RawMouse>(nameof(Win32Window.RawMouse.LastX)));
        Assert.Equal((IntPtr)16, Marshal.OffsetOf<Win32Window.RawMouse>(nameof(Win32Window.RawMouse.LastY)));
    }

    [Fact]
    [Trait("Category", "Cpu")]
    public void EvaluateWindowDestroyQuit_OnlyQuitsOnceWhenLastWindowCloses()
    {
        var liveCount = 2;
        var w1Destroyed = 0;
        var w2Destroyed = 0;

        Assert.False(Win32Window.EvaluateWindowDestroyQuit(ref liveCount, ref w1Destroyed));
        Assert.Equal(1, liveCount);
        Assert.Equal(1, w1Destroyed);

        // Repeated destroy notification on same window does not decrement again or quit early.
        Assert.False(Win32Window.EvaluateWindowDestroyQuit(ref liveCount, ref w1Destroyed));
        Assert.Equal(1, liveCount);

        // Closing the final window transitions liveCount to 0 and requests PostQuitMessage(0).
        Assert.True(Win32Window.EvaluateWindowDestroyQuit(ref liveCount, ref w2Destroyed));
        Assert.Equal(0, liveCount);
        Assert.False(Win32Window.EvaluateWindowDestroyQuit(ref liveCount, ref w2Destroyed));
        Assert.Equal(0, liveCount);
    }

    [Fact]
    public void MinimalClient_HeadlessCapture_ExecutesEncodeFrameWithZeroValidationErrors()
    {
        var clientDll = typeof(MinimalClient).Assembly.Location;
        var capturePath = Path.Combine(workDir, "minimal-capture.png");

        var exitCode = 0;
        var originalError = Console.Error;
        using var capturedError = new StringWriter();
        Console.SetError(capturedError);
        try
        {
            exitCode = FensalirHost.Run([
                "--client-assembly", clientDll,
                "--headless",
                "--frames", "2",
                "--width", "64",
                "--height", "64",
                "--capture", capturePath,
            ]);
        }
        finally
        {
            Console.SetError(originalError);
        }

        var stderr = capturedError.ToString();
        Assert.True(exitCode == 0, $"Expected exit code 0, got {exitCode}. stderr:\n{stderr}");
        Assert.DoesNotContain("D3D12 validation error", stderr);
        Assert.True(File.Exists(capturePath), $"Expected capture PNG at {capturePath}");

        using var stream = File.OpenRead(capturePath);
        var image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
        Assert.Equal(64, image.Width);
        Assert.Equal(64, image.Height);

        // Frame 1 (2nd frame of --frames 2) uses t = 1/60s in MinimalClient.EncodeFrame.
        var t = 1.0f / 60.0f;
        var expectedR = (byte)MathF.Round((0.2f + 0.6f * (0.5f + 0.5f * MathF.Sin(t * 2.0f))) * 255.0f);
        var expectedG = (byte)MathF.Round((0.2f + 0.6f * (0.5f + 0.5f * MathF.Sin(t * 2.0f + 2.0943951f))) * 255.0f);
        var expectedB = (byte)MathF.Round((0.2f + 0.6f * (0.5f + 0.5f * MathF.Sin(t * 2.0f + 4.1887902f))) * 255.0f);

        var centerOffset = (32 * 64 + 32) * 4;
        var r = image.Data[centerOffset + 0];
        var g = image.Data[centerOffset + 1];
        var b = image.Data[centerOffset + 2];
        var a = image.Data[centerOffset + 3];

        Assert.True(r > 0 || g > 0 || b > 0, $"Expected non-black pixel, got RGB({r},{g},{b}).");
        Assert.InRange(Math.Abs(r - expectedR), 0, 1);
        Assert.InRange(Math.Abs(g - expectedG), 0, 1);
        Assert.InRange(Math.Abs(b - expectedB), 0, 1);
        Assert.Equal(255, a);
    }
}
