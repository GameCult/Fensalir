using Aquarium.Engine;
using Aquarium.Engine.Input;
using Aquarium.Engine.Runtime;

namespace Aquarium.Engine.Tests;

public sealed class ClientRuntimeLoaderTests : IDisposable
{
    private static readonly AquariumRuntimeOptions Options = new(true, null);
    private readonly string work = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "aquarium-loader-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(work))
                {
                    Directory.Delete(work, recursive: true);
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

    private string CopyValidRuntime(string directoryName, string fileName = "client.dll")
    {
        var directory = Directory.CreateDirectory(Path.Combine(work, directoryName)).FullName;
        var path = Path.Combine(directory, fileName);
        File.Copy(typeof(Aquarium.Sample.Minimal.MinimalRuntime).Assembly.Location, path);
        return path;
    }

    [Fact]
    public void ValidDllLoadsAndExposesItsOwnLocation()
    {
        var first = CopyValidRuntime("slot1");
        using var loader = new ClientRuntimeLoader(Options, first);

        var runtime = loader.Load();

        Assert.Equal(first, runtime.GetType().Assembly.Location);
    }

    [Fact]
    public void PointerReloadAppliesNewDllOnceAndLogsPlainPath()
    {
        var first = CopyValidRuntime("slot1");
        var second = CopyValidRuntime("slot2");
        var pointer = Path.Combine(work, "current.txt");
        using var loader = new ClientRuntimeLoader(Options, first, pointer, TimeSpan.Zero);
        loader.Load();
        var initial = loader.Runtime;

        File.WriteAllText(pointer, second);
        var stdout = CaptureOut(() => loader.Update(0.01f, new InputState()));
        var reloaded = loader.Runtime;

        Assert.NotSame(initial, reloaded);
        Assert.Equal(second, reloaded.GetType().Assembly.Location);
        Assert.Contains($"Client runtime reload applied: {second}", stdout);
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain(second.Replace("\\", "\\\\"), stdout);
        }

        // Duplicate pointer update is ignored.
        loader.Update(0.01f, new InputState());
        Assert.Same(reloaded, loader.Runtime);
    }

    [Fact]
    public void BlankMissingAndNonDllPointerTargetsAreIgnored()
    {
        var first = CopyValidRuntime("slot1");
        var pointer = Path.Combine(work, "current.txt");
        using var loader = new ClientRuntimeLoader(Options, first, pointer, TimeSpan.Zero);
        loader.Load();
        var initial = loader.Runtime;

        // Missing pointer file
        loader.Update(0.01f, new InputState());
        Assert.Same(initial, loader.Runtime);

        // Blank pointer file
        File.WriteAllText(pointer, "   \r\n");
        loader.Update(0.01f, new InputState());
        Assert.Same(initial, loader.Runtime);

        // Non-existent target
        File.WriteAllText(pointer, Path.Combine(work, "missing", "client.dll"));
        loader.Update(0.01f, new InputState());
        Assert.Same(initial, loader.Runtime);

        // Existing non-.dll file
        var notADll = Path.Combine(work, "notes.txt");
        File.WriteAllText(notADll, "not a dll");
        File.WriteAllText(pointer, notADll);
        loader.Update(0.01f, new InputState());
        Assert.Same(initial, loader.Runtime);
    }

    [Fact]
    public void BadDllInPointerKeepsPreviousRuntimeAlive()
    {
        var first = CopyValidRuntime("slot1");
        var badDll = Path.Combine(work, "bad.dll");
        File.WriteAllText(badDll, "not a valid assembly");
        var pointer = Path.Combine(work, "current.txt");
        using var loader = new ClientRuntimeLoader(Options, first, pointer, TimeSpan.Zero);
        loader.Load();
        var initial = loader.Runtime;

        File.WriteAllText(pointer, badDll);
        var stderr = CaptureError(() => loader.Update(0.01f, new InputState()));

        Assert.Same(initial, loader.Runtime);
        Assert.Contains("Client runtime reload failed; keeping previous runtime.", stderr);
    }

    [Fact]
    public void MissingClientAssemblyOnHostStartupExitsNonZero()
    {
        var exitCode = 0;
        var stderr = CaptureError(() => exitCode = AquariumHost.Run(["--headless"]));

        Assert.Equal(1, exitCode);
        Assert.Contains("Client runtime failed to start", stderr);
    }

    private static string CaptureOut(Action action)
    {
        var original = Console.Out;
        using var captured = new StringWriter();
        Console.SetOut(captured);
        try
        {
            action();
        }
        finally
        {
            Console.SetOut(original);
        }

        return captured.ToString();
    }

    private static string CaptureError(Action action)
    {
        var original = Console.Error;
        using var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            action();
        }
        finally
        {
            Console.SetError(original);
        }

        return captured.ToString();
    }
}
