using System.Text;
using SoulLink.ModuleSdk;
using SoulLink.StatusExample;

Console.OutputEncoding = Encoding.UTF8;
using var manifestFile = File.OpenRead(Path.Combine(AppContext.BaseDirectory, ModulePackageManifest.FileName));
var manifest = ModulePackageManifest.Read(manifestFile);
var entryType = typeof(StatusExampleModule);
if (manifest.EntryAssembly != Path.GetFileName(entryType.Assembly.Location) || manifest.EntryType != entryType.FullName)
    throw new InvalidDataException("module.json 的入口程序集和类型须与示例模块一致。");

IDesktopModule module = new StatusExampleModule();
bool hasStatus = manifest.Capabilities.Contains(ModuleCapabilities.StatusPage);
bool receivesTasks = manifest.Capabilities.Contains(ModuleCapabilities.TaskCompleted);

await module.InitializeAsync(new ModuleContext(manifest.Id, manifest.Version), CancellationToken.None);
try
{
    if (hasStatus)
        Print(await module.GetStatusPageAsync(CancellationToken.None));
    if (receivesTasks)
    {
        await module.OnTaskCompletedAsync(
            new ModuleTaskCompletedEvent("demo-1", "模拟任务", ModuleTaskOutcome.Succeeded,
                new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero)),
            CancellationToken.None);
        if (hasStatus)
        {
            Console.WriteLine();
            Print(await module.GetStatusPageAsync(CancellationToken.None));
        }
    }
}
finally
{
    await module.StopAsync(CancellationToken.None);
}

static void Print(ModuleStatusPage page)
{
    page.Validate();
    Console.WriteLine(page.Title);
    foreach (var row in page.Rows)
        Console.WriteLine($"  {row.Label}  {row.Value}");
}
