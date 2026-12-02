using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoulLink.ModuleSdk;

public static class ModuleCapabilities
{
    public const string StatusPage = "ui.status";
    public const string TaskCompleted = "events.taskCompleted";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ModulePackageManifest
{
    public const string FileName = "module.json";
    public const int CurrentSdkVersion = 1;
    public const int MaximumBytes = 32 * 1024;

    [JsonRequired] public string Id { get; init; } = "";
    [JsonRequired] public string Version { get; init; } = "";
    [JsonRequired] public string Name { get; init; } = "";
    [JsonRequired] public string Description { get; init; } = "";
    [JsonRequired] public string Category { get; init; } = "";
    [JsonRequired] public int SdkVersion { get; init; }
    [JsonRequired] public string EntryAssembly { get; init; } = "";
    [JsonRequired] public string EntryType { get; init; } = "";
    [JsonRequired] public string[] Capabilities { get; init; } = [];
    public bool Experimental { get; init; }

    public static ModulePackageManifest Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        Span<byte> chunk = stackalloc byte[4096];
        int count;
        while ((count = stream.Read(chunk)) != 0)
        {
            if (buffer.Length + count > MaximumBytes)
                throw new InvalidDataException("The module manifest exceeds the size limit.");
            buffer.Write(chunk[..count]);
        }

        try
        {
            var data = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
            if (data.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
                data = data[3..];
            using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The module manifest must be a JSON object.");

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("The module manifest contains a duplicate property.");
            }

            var manifest = document.RootElement.Deserialize<ModulePackageManifest>(ModuleJson.Options)
                ?? throw new InvalidDataException("The module manifest is missing.");
            manifest.Validate();
            return manifest;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The module manifest contains invalid JSON.", error);
        }
    }

    public void Validate()
    {
        if (!IsValidId(Id))
            throw new InvalidDataException("The module ID must start with a lowercase ASCII letter and contain only lowercase ASCII letters, digits or hyphens (64 characters maximum).");
        if (!IsValidVersion(Version))
            throw new InvalidDataException("The module version must have three numeric parts (major.minor.patch).");
        if (!IsManifestText(Name, 64) || !IsManifestText(Description, 240))
            throw new InvalidDataException("The module name or description is invalid.");
        if (Category is not ("soullink" or "official-data" or "bgi" or "communications"))
            throw new InvalidDataException("The module category is not supported.");
        if (SdkVersion != CurrentSdkVersion)
            throw new InvalidDataException("This module requires an unsupported SDK version.");
        if (!IsSafeRelativePath(EntryAssembly) || !EntryAssembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The module entry assembly must be a relative DLL path.");
        if (!IsManifestText(EntryType, 250) || !EntryType.Split('.', '+').All(IsTypeIdentifier))
            throw new InvalidDataException("The module entry type must be a fully qualified type name.");
        if (Capabilities is null || Capabilities.Length > 2 ||
            Capabilities.Any(capability => capability is not (ModuleCapabilities.StatusPage or ModuleCapabilities.TaskCompleted)) ||
            Capabilities.Distinct(StringComparer.Ordinal).Count() != Capabilities.Length)
            throw new InvalidDataException("The module capabilities contain an unsupported or duplicate value.");
    }

    public static bool IsValidId(string? value) =>
        value is { Length: > 0 and <= 64 } && char.IsAsciiLetterLower(value[0]) &&
        value.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-');

    public static bool IsValidVersion(string? value)
    {
        if (value is not { Length: > 0 and <= 29 } || !System.Version.TryParse(value, out var version) ||
            version.Major > 999_999_999 || version.Minor > 999_999_999 ||
            version.Build is < 0 or > 999_999_999 || version.Revision >= 0)
            return false;
        return value == version.ToString(3);
    }

    public static bool IsSafeRelativePath(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 240)
            return false;

        foreach (string segment in value.Split('/'))
        {
            if (segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.Any(character => char.IsControl(character) || character is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'))
                return false;

            var firstDot = segment.IndexOf('.');
            var stem = firstDot < 0 ? segment : segment[..firstDot];
            if (IsReservedDeviceName(stem.TrimEnd(' ')))
                return false;
        }

        return true;
    }

    private static bool IsManifestText(string? value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength && !value.Any(char.IsControl);

    private static bool IsTypeIdentifier(string value) =>
        value.Length > 0 && (char.IsLetter(value[0]) || value[0] == '_') &&
        value.All(character => char.IsLetterOrDigit(character) || character == '_');

    private static bool IsReservedDeviceName(string stem)
    {
        stem = stem.ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
               stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
               (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³');
    }
}
