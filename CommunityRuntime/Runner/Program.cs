using System.Reflection;
using System.Runtime.Loader;
using SoulLink.CommunityRuntime;
using SoulLink.ModuleSdk;

if (!OperatingSystem.IsWindows() || args.Length != 1)
    return 1;

using var input = Console.OpenStandardInput();
using var output = Console.OpenStandardOutput();
Console.SetIn(TextReader.Null);
Console.SetOut(TextWriter.Null);
Console.SetError(TextWriter.Null);

try
{
    AppContainerToken.VerifyCurrent();
    string packageDirectory = Path.GetFullPath(args[0]);
    using var manifestFile = File.OpenRead(Path.Combine(packageDirectory, ModulePackageManifest.FileName));
    var manifest = ModulePackageManifest.Read(manifestFile);

    var initialize = await ModuleWire.ReadAsync(input, CancellationToken.None);
    if (initialize?.Kind != ModuleWireKinds.Initialize)
        return 1;

    IDesktopModule module;
    try
    {
        var context = initialize.ReadPayload<ModuleContext>();
        if (context.ModuleId != manifest.Id || context.ModuleVersion != manifest.Version)
            throw new InvalidDataException("模块启动参数与清单不一致。");

        string assemblyPath = ModuleLoadContext.PackagePath(packageDirectory, manifest.EntryAssembly);
        var loadContext = new ModuleLoadContext(packageDirectory, assemblyPath);
        var type = loadContext.LoadFromAssemblyPath(assemblyPath).GetType(manifest.EntryType, throwOnError: true)!;
        if (!typeof(IDesktopModule).IsAssignableFrom(type) || type.IsAbstract || type.ContainsGenericParameters)
            throw new InvalidDataException("模块入口类型须实现 IDesktopModule。");

        module = (IDesktopModule)Activator.CreateInstance(type)!;
        await module.InitializeAsync(context, CancellationToken.None);
    }
    catch (Exception)
    {
        await WriteErrorAsync(output, initialize, "initializeFailed", "社区模块初始化失败。");
        return 1;
    }

    await ModuleWire.WriteAsync(output, Result(initialize), CancellationToken.None);
    while (await ModuleWire.ReadAsync(input, CancellationToken.None) is { } request)
    {
        ModuleWireMessage response;
        try
        {
            response = await DispatchAsync(module, manifest, request);
        }
        catch (Exception)
        {
            await WriteErrorAsync(output, request, "operationFailed", "社区模块执行失败。");
            if (request.Kind == ModuleWireKinds.Stop)
                return 1;
            continue;
        }

        await ModuleWire.WriteAsync(output, response, CancellationToken.None);
        if (request.Kind == ModuleWireKinds.Stop)
            return 0;
    }
    return 0;
}
catch (Exception)
{
    return 1;
}

static async ValueTask<ModuleWireMessage> DispatchAsync(
    IDesktopModule module, ModulePackageManifest manifest, ModuleWireMessage request)
{
    switch (request.Kind)
    {
        case ModuleWireKinds.Status when manifest.Capabilities.Contains(ModuleCapabilities.StatusPage, StringComparer.Ordinal):
            var status = await module.GetStatusPageAsync(CancellationToken.None);
            status.Validate();
            return ModuleWireMessage.Create(ModuleWireKinds.Result, request.RequestId, status);
        case ModuleWireKinds.TaskCompleted when manifest.Capabilities.Contains(ModuleCapabilities.TaskCompleted, StringComparer.Ordinal):
            await module.OnTaskCompletedAsync(request.ReadPayload<ModuleTaskCompletedEvent>(), CancellationToken.None);
            return Result(request);
        case ModuleWireKinds.Stop:
            await module.StopAsync(CancellationToken.None);
            return Result(request);
        default:
            return ModuleWireMessage.Create(ModuleWireKinds.Error, request.RequestId,
                new ModuleWireError("notPermitted", "社区模块未获得此操作权限。"));
    }
}

static ModuleWireMessage Result(ModuleWireMessage request) =>
    ModuleWireMessage.Create(ModuleWireKinds.Result, request.RequestId, new { });

static ValueTask WriteErrorAsync(Stream output, ModuleWireMessage request, string code, string message) =>
    ModuleWire.WriteAsync(output,
        ModuleWireMessage.Create(ModuleWireKinds.Error, request.RequestId, new ModuleWireError(code, message)),
        CancellationToken.None);

internal sealed class ModuleLoadContext(string directory, string entryPath) : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver = new(entryPath);

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var sdk = typeof(IDesktopModule).Assembly;
        if (string.Equals(assemblyName.Name, sdk.GetName().Name, StringComparison.OrdinalIgnoreCase))
            return sdk;

        string? resolved = _resolver.ResolveAssemblyToPath(assemblyName);
        if (resolved is not null && IsWithinPackage(directory, resolved))
            return LoadFromAssemblyPath(resolved);

        string besideEntry = PackagePath(directory, Path.GetRelativePath(directory,
            Path.Combine(Path.GetDirectoryName(entryPath)!, assemblyName.Name + ".dll")));
        return File.Exists(besideEntry) ? LoadFromAssemblyPath(besideEntry) : null;
    }

    internal static string PackagePath(string directory, string relativePath)
    {
        string path = Path.GetFullPath(Path.Combine(directory, relativePath));
        if (!IsWithinPackage(directory, path))
            throw new InvalidDataException("程序集路径超出模块目录。");
        return path;
    }

    private static bool IsWithinPackage(string directory, string path) =>
        Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
}
