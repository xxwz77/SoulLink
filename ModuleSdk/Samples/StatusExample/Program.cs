using System.Text;
using SoulLink.ModuleSdk;
using SoulLink.StatusExample;

Console.OutputEncoding = Encoding.UTF8;
using var manifestFile = File.OpenRead(Path.Combine(AppContext.BaseDirectory, ModulePackageManifest.FileName));
var manifest = ModulePackageManifest.Read(manifestFile);
IDesktopModule module = new StatusExampleModule();

await module.InitializeAsync(new ModuleContext(manifest.Id, manifest.Version), CancellationToken.None);
try
{
    Print(await module.GetStatusPageAsync(CancellationToken.None));
    Console.WriteLine();
    await module.OnTaskCompletedAsync(
        new ModuleTaskCompletedEvent("demo-1", "模拟任务", ModuleTaskOutcome.Succeeded, DateTimeOffset.UtcNow),
        CancellationToken.None);
    Print(await module.GetStatusPageAsync(CancellationToken.None));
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
