using System;
using System.Collections.Generic;
using System.Linq;

namespace SoulLink.Services
{
    internal static class BgiTaskArguments
    {
        internal static bool HasTaskSwitch(string? arguments)
        {
            string raw = arguments?.TrimStart() ?? "";
            int end = 0;
            while (end < raw.Length && !char.IsWhiteSpace(raw[end])) end++;
            return raw.AsSpan(0, end).Equals("--startOneDragon", StringComparison.OrdinalIgnoreCase) ||
                raw.AsSpan(0, end).Equals("--startGroups", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool StartsTask(string? arguments) =>
            string.Equals(arguments?.Trim(), "--startOneDragon", StringComparison.OrdinalIgnoreCase) ||
            TryParseNamedTask(arguments, out _, out _);

        internal static bool StartsOneDragon(string? arguments) =>
            string.Equals(arguments?.Trim(), "--startOneDragon", StringComparison.OrdinalIgnoreCase) ||
            TryParseNamedTask(arguments, out var name, out _) && name != null;

        internal static bool TryParseNamedTask(string? arguments, out string? oneDragon, out string[] groups)
        {
            oneDragon = null;
            groups = [];
            string raw = arguments?.Trim() ?? "";
            int separator = 0;
            while (separator < raw.Length && !char.IsWhiteSpace(raw[separator])) separator++;
            string command = raw[..separator];
            string names = raw[separator..];

            if (command.Equals("--startGroups", StringComparison.OrdinalIgnoreCase))
                return TryParseGroups(names, out groups);

            if (!command.Equals("--startOneDragon", StringComparison.OrdinalIgnoreCase)
                || !TryParseGroups(names, out var plans) || plans.Length != 1)
                return false;

            oneDragon = plans[0];
            return true;
        }

        internal static string QuoteName(string name) =>
            name.Any(char.IsWhiteSpace) ? "\"" + name + "\"" : name;

        internal static bool TryParseGroups(string text, out string[] groups)
        {
            groups = [];
            var names = new List<string>();
            for (int i = 0; i < text.Length;)
            {
                if (char.IsWhiteSpace(text[i]))
                {
                    i++;
                    continue;
                }

                string name;
                if (text[i] == '"')
                {
                    int end = text.IndexOf('"', ++i);
                    if (end < 0) return false;
                    name = text[i..end];
                    i = end + 1;
                    if (i < text.Length && !char.IsWhiteSpace(text[i])) return false;
                }
                else
                {
                    int start = i;
                    while (i < text.Length && !char.IsWhiteSpace(text[i]))
                    {
                        if (text[i] == '"') return false;
                        i++;
                    }
                    name = text[start..i];
                }

                if (string.IsNullOrWhiteSpace(name)) return false;
                names.Add(name);
            }

            groups = names.ToArray();
            return groups.Length > 0;
        }
    }
}
