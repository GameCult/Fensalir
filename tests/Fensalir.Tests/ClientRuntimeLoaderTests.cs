using Fensalir.Contracts;
using Fensalir.Contracts.Input;
using Fensalir.Host;
using Fensalir.Host.Runtime;

namespace Fensalir.Tests;

public sealed class ClientRuntimeLoaderTests : IDisposable
{
    private static readonly FensalirRuntimeOptions Options = new(Headless: true);
    private readonly string work = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "fensalir-loader-" + Guid.NewGuid().ToString("N"))).FullName;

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
        File.Copy(typeof(Fensalir.Sample.Minimal.MinimalClient).Assembly.Location, path);
        return path;
    }

    [Fact]
    public void ValidDllLoadsAndExposesItsOwnLocation()
    {
        var first = CopyValidRuntime("slot1");
        using var loader = new ClientRuntimeLoader(Options, first);

        var client = loader.Load();

        Assert.Equal(first, client.GetType().Assembly.Location);
    }

    [Fact]
    public void PointerReloadAppliesNewDllOnceAndLogsPlainPath()
    {
        var first = CopyValidRuntime("slot1");
        var second = CopyValidRuntime("slot2");
        var pointer = Path.Combine(work, "current.txt");
        using var loader = new ClientRuntimeLoader(Options, first, pointer, TimeSpan.Zero);
        loader.Load();
        var initial = loader.Client;

        File.WriteAllText(pointer, second);
        var stdout = CaptureOut(() => loader.Update(0.01f, new InputState()));
        var reloaded = loader.Client;

        Assert.NotSame(initial, reloaded);
        Assert.Equal(second, reloaded.GetType().Assembly.Location);
        Assert.Contains($"Client runtime reload applied: {second}", stdout);
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain(second.Replace("\\", "\\\\"), stdout);
        }

        loader.Update(0.01f, new InputState());
        Assert.Same(reloaded, loader.Client);
    }

    [Fact]
    public void BlankMissingAndNonDllPointerTargetsAreIgnored()
    {
        var first = CopyValidRuntime("slot1");
        var pointer = Path.Combine(work, "current.txt");
        using var loader = new ClientRuntimeLoader(Options, first, pointer, TimeSpan.Zero);
        loader.Load();
        var initial = loader.Client;

        loader.Update(0.01f, new InputState());
        Assert.Same(initial, loader.Client);

        File.WriteAllText(pointer, "   \r\n");
        loader.Update(0.01f, new InputState());
        Assert.Same(initial, loader.Client);

        File.WriteAllText(pointer, Path.Combine(work, "missing", "client.dll"));
        loader.Update(0.01f, new InputState());
        Assert.Same(initial, loader.Client);

        var notADll = Path.Combine(work, "notes.txt");
        File.WriteAllText(notADll, "not a dll");
        File.WriteAllText(pointer, notADll);
        loader.Update(0.01f, new InputState());
        Assert.Same(initial, loader.Client);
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
        var initial = loader.Client;

        File.WriteAllText(pointer, badDll);
        var stderr = CaptureError(() => loader.Update(0.01f, new InputState()));

        Assert.Same(initial, loader.Client);
        Assert.Contains("Client runtime reload failed; keeping previous runtime.", stderr);
    }

    [Fact]
    public void MissingClientAssemblyOnHostStartupExitsNonZero()
    {
        var exitCode = 0;
        var stderr = CaptureError(() => exitCode = FensalirHost.Run(["--headless"]));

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
