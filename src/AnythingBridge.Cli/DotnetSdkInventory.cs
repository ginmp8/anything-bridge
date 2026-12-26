using System.Text.Json;
using System.Text.RegularExpressions;

namespace AnythingBridge;

/// <summary>Read-only, bounded interpretation of the fixed `dotnet --list-sdks` output.</summary>
public sealed record DotnetSdkEntry(string Version, string BasePath);

/// <summary>An inventory manifest only; it grants no permission to execute SDK commands.</summary>
public sealed record DotnetSdkInventory(int Version, string Source, IReadOnlyList<DotnetSdkEntry> Sdks)
{
    public const int MaximumOutputLength = 16_384;
    public const int MaximumSdkCount = 64;

    private static readonly Regex EntryPattern = new(
        @"^(?<version>[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?) \[(?<path>[^\[\]\r\n]+)\]$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>
    /// Parses only the documented line shape emitted by the fixed `dotnet --list-sdks`
    /// command. Invalid, ambiguous, oversized, or duplicate input is rejected as a whole.
    /// This method does not launch a process and its output must never be treated as authority.
    /// </summary>
    public static DotnetSdkInventory ParseListSdks(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (output.Length > MaximumOutputLength)
            throw new FormatException("SDK inventory output exceeds the size limit.");

        var entries = new List<DotnetSdkEntry>();
        var versions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
            if (line.Length == 0)
                continue;
            if (entries.Count >= MaximumSdkCount)
                throw new FormatException("SDK inventory contains too many entries.");

            var match = EntryPattern.Match(line);
            if (!match.Success)
                throw new FormatException("SDK inventory contains an unrecognized line.");

            var version = match.Groups["version"].Value;
            var basePath = match.Groups["path"].Value;
            if (!IsAbsolutePathShape(basePath) || basePath.Length > 1024 || basePath.Any(char.IsControl))
                throw new FormatException("SDK inventory contains an invalid base path.");
            if (!versions.Add(version))
                throw new FormatException("SDK inventory contains a duplicate version.");

            entries.Add(new(version, basePath));
        }

        return new(1, "dotnet --list-sdks", entries
            .OrderBy(entry => entry.Version, StringComparer.Ordinal)
            .ThenBy(entry => entry.BasePath, StringComparer.Ordinal)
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
