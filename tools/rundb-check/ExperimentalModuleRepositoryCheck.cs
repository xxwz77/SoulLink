using System.Collections;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using SoulLink;

internal static class ExperimentalModuleRepositoryCheck
{
    internal static int Run(string[] args)
    {
        if (args.Length != 3) throw new ArgumentException("experimental-module <published-offer.json> <preview-offer.json> <preview-package.zip>");
        var host = typeof(App).Assembly;
        var plugins = host.GetType("SoulLink.Services.DesktopPlugins", throwOnError: true)!;
        var repositories = plugins.GetNestedType("RepositoryOffers", BindingFlags.NonPublic)!;
        const BindingFlags methods = BindingFlags.Static | BindingFlags.NonPublic;
        object ParseCatalog(string json) => plugins.GetMethod("ParseCatalog", methods)!.Invoke(null, [Encoding.UTF8.GetBytes(json)])!;
        string onlineOffer = File.ReadAllText(args[0]);
        var published = (IDictionary)ParseCatalog("{\"plugins\":[" + onlineOffer + "]}");
        var old = published["qq-bot"]!;
        published.Add("unaffected", old);
        var previewOffer = File.ReadAllText(args[1]);
        var previewBytes = File.ReadAllBytes(args[2]);
        var root = Directory.CreateTempSubdirectory("SoulLink-ExperimentalModule-");
        string previousDataDirectory = Environment.GetEnvironmentVariable("SOULLINK_DATA_DIR");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        try
        {
            string location = Path.Combine(root.FullName, "experimental-modules", "qq-bot");
            string offer = Path.Combine(location, "offer.json");
            string package = Path.Combine(location, "package.zip");
            object Read(bool enabled, Version version = null, object catalog = null)
            {
                var task = (Task)plugins.GetMethod("ReadExperimentalOfferAsync", methods)!.Invoke(null,
                    [root.FullName, catalog ?? published, enabled, version ?? host.GetName().Version!, CancellationToken.None])!;
                task.GetAwaiter().GetResult();
                return task.GetType().GetProperty("Result")!.GetValue(task);
            }
            Check(Read(true) == null, "A missing preview directory keeps the published catalog.");
            Directory.CreateDirectory(location);
            File.WriteAllText(offer, previewOffer);
            Check(Read(true) == null, "A missing package keeps the published catalog.");
            File.WriteAllBytes(package, previewBytes);
            Check(Read(false) == null, "An unavailable or disabled Experimental module cannot read the preview.");
            Check(Read(true, new Version(5, 7, 0)) == null, "A formal host ignores even a valid retained preview directory.");
            Check(Read(true, catalog: ParseCatalog("{\"plugins\":[]}")) == null, "A preview cannot create a row hidden by the server.");

            var candidate = Read(true);
            Check(candidate != null, "The actual host must authenticate both official signatures and package bytes.");
            var preview = candidate!.GetType().GetProperty("Offer")!.GetValue(candidate)!;
            var repository = Activator.CreateInstance(repositories, published, candidate)!;
            var select = repositories.GetMethod("SelectVisible", BindingFlags.Instance | BindingFlags.NonPublic)!;
            IDictionary Visible(bool enabled) => (IDictionary)select.Invoke(repository, [enabled])!;
            Check(ReferenceEquals(Visible(true)["qq-bot"], preview) && ReferenceEquals(Visible(false)["qq-bot"], old) &&
                ReferenceEquals(Visible(true)["unaffected"], old) && ReferenceEquals(published["qq-bot"], old),
                "Visibility depends on the current Experimental state and only changes the QQ entry.");
            var list = (Task)plugins.GetMethod("ListAsync", methods)!.Invoke(null, [CancellationToken.None])!;
            list.GetAwaiter().GetResult();
            var rows = (IEnumerable)list.GetType().GetProperty("Result")!.GetValue(list)!;
            Check(!rows.Cast<object>().Any(row => row.GetType().GetProperty("Id")!.GetValue(row) as string == "qq-bot") &&
                !Directory.Exists(Path.Combine(root.FullName, "desktop-plugins")),
                "Checking a local candidate cannot bypass login or create an installed-module bundle.");

            foreach (string signature in new[] { "signature", "presentationSignature" })
            {
                var corrupt = JsonNode.Parse(previewOffer)!.AsObject();
                string original = (string)corrupt[signature]!;
                corrupt[signature] = (original[0] == 'A' ? "B" : "A") + original[1..];
                File.WriteAllText(offer, corrupt.ToJsonString());
                Check(Read(true) == null, $"A changed {signature} keeps the published catalog.");
            }
            File.WriteAllText(offer, previewOffer);
            previewBytes[previewBytes.Length / 2] ^= 0xff;
            File.WriteAllBytes(package, previewBytes);
            Check(Read(true) == null, "A changed ZIP keeps the published catalog.");
            Check(Read(true, catalog: ParseCatalog("{\"plugins\":[" + previewOffer + "]}")) == null,
                "The bundled offer never shadows the same or a newer published version.");
            Check(ReferenceEquals(published["qq-bot"], old), "Failed checks never change the published offer.");
            Console.WriteLine("Signed Experimental QQ offer, eligibility, online fallback and unaffected entries passed.");
            return 0;
        }
        finally
        {
            Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", previousDataDirectory);
            root.Delete(recursive: true);
        }
    }

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
