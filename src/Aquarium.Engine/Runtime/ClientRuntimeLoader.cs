using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;

namespace Aquarium.Engine.Runtime;

public sealed class ClientRuntimeLoader : IDisposable
{
    private readonly string? clientAssemblyPath;
    private readonly string? clientReloadPointerPath;
    private readonly TimeSpan reloadPollInterval;
    private readonly Stopwatch reloadClock = Stopwatch.StartNew();
    private readonly AquariumRuntimeOptions options;
    private ReloadedRuntime? current;
    private TimeSpan lastReloadCheck;
    private string? currentAssemblyPath;

    public ClientRuntimeLoader(
        AquariumRuntimeOptions options,
        string? clientAssemblyPath = null,
        string? clientReloadPointerPath = null,
        TimeSpan? reloadPollInterval = null)
    {
        this.clientAssemblyPath = string.IsNullOrWhiteSpace(clientAssemblyPath) ? null : Path.GetFullPath(clientAssemblyPath);
        this.clientReloadPointerPath = string.IsNullOrWhiteSpace(clientReloadPointerPath) ? null : clientReloadPointerPath;
        this.reloadPollInterval = reloadPollInterval ?? TimeSpan.FromMilliseconds(500);
        this.options = options;
        lastReloadCheck = -this.reloadPollInterval;
    }

    public IAquariumRuntime Runtime
    {
        get
        {
            if (current == null)
            {
                Reload(RequireClientAssemblyPath(), options);
            }

            return current!.Runtime;
        }
    }

    public IAquariumRuntime Load()
    {
        Reload(RequireClientAssemblyPath(), options);
        return Runtime;
    }

    public void Reload(string assemblyPath, AquariumRuntimeOptions options)
    {
        if (string.IsNullOrWhiteSpace(assemblyPath))
        {
            throw new ArgumentException("Client runtime assembly path cannot be blank.", nameof(assemblyPath));
        }

        var fullPath = Path.GetFullPath(assemblyPath);
        if (!IsExistingDll(fullPath))
        {
            throw new FileNotFoundException($"Client runtime assembly must resolve to an existing .dll: {fullPath}", fullPath);
        }

        var previous = current;
        var loadContext = new ClientAssemblyLoadContext(fullPath);
        IAquariumRuntime? nextRuntime = null;

        try
        {
            var assembly = loadContext.LoadFromAssemblyPath(fullPath);
            var factoryTypes = assembly.GetTypes()
                .Where(type => typeof(IAquariumRuntimeFactory).IsAssignableFrom(type)
                    && type is { IsAbstract: false, IsInterface: false })
                .ToArray();
            if (factoryTypes.Length != 1)
            {
                throw new InvalidOperationException(
                    $"Client runtime assembly must contain exactly one concrete {nameof(IAquariumRuntimeFactory)} implementation; found {factoryTypes.Length}.");
            }

            var factoryType = factoryTypes[0];
            var factory = (IAquariumRuntimeFactory?)Activator.CreateInstance(factoryType)
                ?? throw new InvalidOperationException($"Client runtime factory could not be created: {factoryType.FullName}");

            nextRuntime = factory.Create(options);
            nextRuntime.Start();
        }
        catch
        {
            nextRuntime?.Dispose();
            loadContext.Unload();
            throw;
        }

        current = new ReloadedRuntime(loadContext, nextRuntime);
        currentAssemblyPath = fullPath;
        previous?.Runtime.Dispose();
        previous?.Unload();
    }

    public void Update(float deltaSeconds, Input.InputState input)
    {
        TryReloadFromPointer();
        Runtime.Update(deltaSeconds, input);
    }

    private void TryReloadFromPointer()
    {
        if (string.IsNullOrWhiteSpace(clientReloadPointerPath) || reloadClock.Elapsed - lastReloadCheck < reloadPollInterval)
        {
            return;
        }

        lastReloadCheck = reloadClock.Elapsed;
        string candidatePath;
        try
        {
            candidatePath = File.ReadAllText(clientReloadPointerPath).Trim();
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidatePath);
        }
        catch
        {
            return;
        }

        if (!IsExistingDll(fullPath) || string.Equals(fullPath, currentAssemblyPath, PathComparison))
        {
            return;
        }

        try
        {
            current?.Runtime.FlushState();
            Reload(fullPath, options);
            Console.WriteLine($"Client runtime reload applied: {fullPath}");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Client runtime reload failed; keeping previous runtime. {error.Message}");
        }
    }

    private static bool IsExistingDll(string path) =>
        string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase)
        && File.Exists(path);

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private string RequireClientAssemblyPath()
    {
        if (!string.IsNullOrWhiteSpace(clientAssemblyPath))
        {
            return clientAssemblyPath;
        }

        throw new InvalidOperationException("A client runtime assembly path is required. Pass --client-assembly or set AQUARIUM_CLIENT_ASSEMBLY.");
    }

    public void Dispose()
    {
        var runtime = current;
        current = null;
        runtime?.Runtime.Dispose();
        runtime?.Unload();
    }

    private sealed class ReloadedRuntime(ClientAssemblyLoadContext loadContext, IAquariumRuntime runtime)
    {
        public IAquariumRuntime Runtime { get; } = runtime;

        public void Unload()
        {
            loadContext.Unload();
        }
    }

    private sealed class ClientAssemblyLoadContext(string assemblyPath) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver resolver = new(assemblyPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name == typeof(IAquariumRuntime).Assembly.GetName().Name)
            {
                return null;
            }

            var path = resolver.ResolveAssemblyToPath(assemblyName);
            return path == null ? null : LoadFromAssemblyPath(path);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path == null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
        }
    }
}
