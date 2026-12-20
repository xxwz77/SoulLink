using System.Security.Principal;
using System.Xml.Linq;
using SoulLink.Services;
using Status = SoulLink.Services.AutoStart.MarkerStatus;

// In-memory XML only. No Task Scheduler, process, configuration or registry writes.
const string exe = @"C:\Example & Test\SoulLink.exe";
using var primary = WindowsIdentity.GetCurrent();
var original = AutoStart.BuildXml(exe);
var task = XDocument.Parse(original);
var ns = task.Root!.Name.Namespace;
int checks = 0;
void Check(bool pass, string name)
{
    if (!pass) throw new InvalidOperationException(name);
    checks++;
}
XElement Element(XDocument doc, string name) => doc.Descendants(ns + name).Single();
XElement User(XDocument doc, string node) => Element(doc, node).Element(ns + "UserId")!;
Check(User(task, "LogonTrigger").Value == primary.User!.Value, "Primary logon trigger");
Check(User(task, "Principal").Value == primary.User.Value, "Primary principal");
Check(Element(task, "LogonType").Value == "InteractiveToken" && Element(task, "RunLevel").Value == "HighestAvailable",
    "Interactive token and run level");
Check(Element(task, "Command").Value == exe && Element(task, "Arguments").Value == AutoStart.StartupArgument, "Command");
Check(AutoStart.UpgradeLoginTaskXml(original, exe).Status == Status.Current, "New task round-trip");
var legacy = XDocument.Parse(original);
User(legacy, "LogonTrigger").Value = primary.Name;
Check(AutoStart.UpgradeLoginTaskXml(legacy.ToString(), exe).Status == Status.Current, "Qualified primary name");
Element(legacy, "Arguments").Remove();
var upgrade = AutoStart.UpgradeLoginTaskXml(legacy.ToString(), exe);
Check(upgrade.Status == Status.Updated && upgrade.Account == primary.User.Value &&
    AutoStart.UpgradeLoginTaskXml(upgrade.Xml!, exe).Status == Status.Current, "Legacy marker kept the primary identity");
foreach (var node in new[] { "LogonTrigger", "Principal", "both" })
foreach (bool hasMarker in new[] { true, false })
{
    var old = XDocument.Parse(original);
    if (node != "Principal") User(old, "LogonTrigger").Value = @"EXAMPLE\Other";
    if (node != "LogonTrigger") User(old, "Principal").Value = "S-1-5-18";
    if (!hasMarker) Element(old, "Arguments").Remove();
    var refusal = AutoStart.UpgradeLoginTaskXml(old.ToString(), exe);
    Check(refusal == (Status.WrongUser, null, null), "Foreign binding must never be accepted or upgraded");
}
User(task, "LogonTrigger").Remove();
Check(AutoStart.UpgradeLoginTaskXml(task.ToString(), exe).Status == Status.WrongUser, "Any-user trigger");
Check(AutoStart.UpgradeLoginTaskXml(original, @"C:\Other.exe").Status == Status.Unverified, "Different executable");
Element(task, "Settings").Element(ns + "Enabled")!.Value = "false";
Check(AutoStart.UpgradeLoginTaskXml(task.ToString(), exe).Status == Status.Disabled, "Disabled remains disabled");
Console.WriteLine($"Primary login task XML checks passed ({checks}).");

namespace SoulLink.Services
{
    internal static class AppIdentity { public static string Name => throw new InvalidOperationException(); }
    internal static class SystemLauncher { public static System.Text.Encoding ConsoleEncoding() => throw new InvalidOperationException(); }
}
