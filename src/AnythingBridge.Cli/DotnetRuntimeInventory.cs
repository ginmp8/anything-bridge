using System.Text.Json;
using System.Text.RegularExpressions;

namespace AnythingBridge;

/// <summary>One installed shared runtime reported by fixed dotnet list output.</summary>
public sealed record DotnetRuntimeEntry(string Framework, string Version, string RuntimePath);

/// <summary>An inventory manifest only; it grants no permission to execute runtime commands.</summary>
public sealed record DotnetRuntimeInventory(int Version, string Source, IReadOnlyList<DotnetRuntimeEntry> Runtimes)
{
    public const int MaximumOutputLength = 16_384;
    public const int MaximumRuntimeCount = 64;

    private static readonly Regex EntryPattern = new(
        @"^(?<framework>[A-Za-z][A-Za-z0-9.]*) (?<version>(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-(?:0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*))*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?) \[(?<path>[^\[\]\r\n]+)\]$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>
    /// Parses only the documented line shape emitted by the fixed `dotnet --list-runtimes`
    /// command. Invalid, ambiguous, oversized, or duplicate input is rejected as a whole.
    /// This method does not launch a process and its output must never be treated as authority.
    /// </summary>
    public static DotnetRuntimeInventory ParseListRuntimes(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (output.Length > MaximumOutputLength)
            throw new FormatException("Runtime inventory output exceeds the size limit.");

        var entries = new List<DotnetRuntimeEntry>();
        var identities = new HashSet<(string Framework, string Version)>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
            if (line.Length == 0)
                continue;
            if (entries.Count >= MaximumRuntimeCount)
                throw new FormatException("Runtime inventory contains too many entries.");

            var match = EntryPattern.Match(line);
            if (!match.Success)
                throw new FormatException("Runtime inventory contains an unrecognized line.");

            var framework = match.Groups["framework"].Value;
            var version = match.Groups["version"].Value;
            var runtimePath = match.Groups["path"].Value;
            if (!IsAbsolutePathShape(runtimePath) || runtimePath.Length > 1024 || runtimePath.Any(char.IsControl))
                throw new FormatException("Runtime inventory contains an invalid shared-runtime path.");
            if (!identities.Add((framework, version)))
                throw new FormatException("Runtime inventory contains a duplicate framework and version.");

            entries.Add(new(framework, version, runtimePath));
        }

        return new(1, "dotnet --list-runtimes", entries
            .OrderBy(entry => entry.Framework, StringComparer.Ordinal)
            .ThenBy(entry => entry.Version, StringComparer.Ordinal)
            .ThenBy(entry => entry.RuntimePath, StringComparer.Ordinal)
            .ToArray());
    }

    /// <summary>Serializes a deterministic, versioned inventory document.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    });

    private static bool IsAbsolutePathShape(string path) =>
        (path.Length > 0 && path[0] == '/') ||
        (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');
}
