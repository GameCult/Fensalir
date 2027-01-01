using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using Fensalir.Contracts;
using Fensalir.Contracts.Input;

namespace Fensalir.Host.Runtime;

public sealed class ClientRuntimeLoader : IDisposable
{
    private readonly string? clientAssemblyPath;
    private readonly string? clientReloadPointerPath;
    private readonly TimeSpan reloadPollInterval;
    private readonly Stopwatch reloadClock = Stopwatch.StartNew();
    private readonly FensalirRuntimeOptions options;
    private ReloadedClient? current;
    private TimeSpan lastReloadCheck;
    private string? currentAssemblyPath;

    public ClientRuntimeLoader(
        FensalirRuntimeOptions options,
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

    public IFensalirClient Client
    {
        get
        {
            if (current == null)
            {
                Reload(RequireClientAssemblyPath(), options);
            }

            return current!.Client;
        }
    }

    public IFensalirClient Load()
    {
        Reload(RequireClientAssemblyPath(), options);
        return Client;
    }

    public void Reload(string assemblyPath, FensalirRuntimeOptions runtimeOptions)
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
        IFensalirClient? nextClient = null;

        try
        {
            var assembly = loadContext.LoadFromAssemblyPath(fullPath);
            var factoryTypes = assembly.GetTypes()
                .Where(type => typeof(IFensalirClientFactory).IsAssignableFrom(type)
                    && type is { IsAbstract: false, IsInterface: false })
                .ToArray();
            if (factoryTypes.Length != 1)
            {
                throw new InvalidOperationException(
                    $"Client runtime assembly must contain exactly one concrete {nameof(IFensalirClientFactory)} implementation; found {factoryTypes.Length}.");
            }

            var factoryType = factoryTypes[0];
            var factory = (IFensalirClientFactory?)Activator.CreateInstance(factoryType)
                ?? throw new InvalidOperationException($"Client runtime factory could not be created: {factoryType.FullName}");

            nextClient = factory.Create(runtimeOptions);
            nextClient.Start();
        }
        catch
        {
            nextClient?.Dispose();
            loadContext.Unload();
            throw;
        }

        current = new ReloadedClient(loadContext, nextClient);
        currentAssemblyPath = fullPath;
        previous?.Client.Dispose();
        previous?.Unload();
    }

    public bool WantsPointerLock => current?.Client.WantsPointerLock ?? false;

    public void Update(float deltaSeconds, InputState input)
    {
        TryReloadFromPointer();
        Client.Update(deltaSeconds, input);
    }

    public void EncodeFrame(IFrameEncoder encoder) => Client.EncodeFrame(encoder);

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
            current?.Client.FlushState();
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

        throw new InvalidOperationException("A client runtime assembly path is required. Pass --client-assembly or set FENSALIR_CLIENT_ASSEMBLY.");
    }

    public void Dispose()
    {
        var runtime = current;
        current = null;
        runtime?.Client.Dispose();
        runtime?.Unload();
    }

    private sealed class ReloadedClient(ClientAssemblyLoadContext loadContext, IFensalirClient client)
    {
        public IFensalirClient Client { get; } = client;

        public void Unload() => loadContext.Unload();
    }

    private sealed class ClientAssemblyLoadContext(string assemblyPath) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver resolver = new(assemblyPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name == typeof(IFensalirClient).Assembly.GetName().Name)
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
