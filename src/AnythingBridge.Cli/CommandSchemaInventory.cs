using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AnythingBridge;

internal enum CommandSchemaInventoryError
{
    None,
    MalformedCapture,
    MalformedHelp,
    AmbiguousHelp,
    AmbiguousUsage,
    DuplicateUsage,
    MultipleUsageLines,
    DuplicatePositionalArgument,
    AmbiguousCommand,
    AmbiguousArgument,
    AmbiguousFlag,
    AmbiguousFlagSyntax,
    InvalidCorrection,
    InvalidSchema,
    UnsupportedVersion
}

internal sealed record CommandSchemaCapture(
    int CaptureVersion,
    string Kind,
    string Source,
    CommandExecutableIdentity Executable,
    string CapturedAtUtc,
    IReadOnlyList<string> Arguments,
    IReadOnlyList<string> CommandPath,
    string? HelpText,
    string? VersionText);

internal sealed record CommandSchemaCorrection(
    IReadOnlyList<string> CommandPath,
    string Kind,
    string Name,
    string Type,
    string Rationale);

internal sealed record CommandSchemaField(
    string Name,
    string? Type,
    bool Required,
    string? Description,
    string Source,
    string? ShortName = null,
    IReadOnlyList<string>? Aliases = null);

internal sealed record CommandSchemaCommand(
    IReadOnlyList<string> CommandPath,
    string? Usage,
    string? Description,
    IReadOnlyList<string> Subcommands,
    IReadOnlyList<CommandSchemaField> Arguments,
    IReadOnlyList<CommandSchemaField> Flags,
    string HelpSha256,
    bool NeedsReview,
    IReadOnlyList<string> ReviewReasons);

internal sealed record CommandSchemaCaptureProvenance(
    string Kind,
    string Source,
    IReadOnlyList<string> CommandPath,
    IReadOnlyList<string> Arguments,
    string CapturedAtUtc,
    string OutputSha256);

internal sealed record CommandSchemaDocument(
    int SchemaVersion,
    string Trust,
    bool Authorization,
    bool ExecutionEligible,
    CommandExecutableIdentity Executable,
    string? ObservedVersion,
    IReadOnlyList<CommandSchemaCaptureProvenance> Provenance,
    IReadOnlyList<CommandSchemaCorrection> Corrections,
    IReadOnlyList<CommandSchemaCommand> Commands);

internal sealed record CommandSchemaStaleness(bool IsStale, string Status, string? CurrentVersion);

/// <summary>Strict, inventory-only command schema projection over supplied help captures.</summary>
internal static class CommandSchemaInventory
{
    internal const int Version = 1;
    internal const string InventoryOnlyTrust = "inventory-only";
    internal const int MaximumCaptures = 32;
    internal const int MaximumHelpCharacters = 64 * 1024;
    internal const int MaximumSchemaBytes = 1024 * 1024;

    private const int MaximumPathDepth = 8;
    private const int MaximumFields = 64;
    private const int MaximumLineLength = 2048;
    private static readonly Regex Heading = new(@"\A([A-Za-z][A-Za-z ]{0,39}):\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex UsageArgument = new(@"<(?<name>[A-Za-z0-9_-]{1,64})>",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ArgumentSyntax = new(@"\A(?:<(?<name>[A-Za-z0-9_-]{1,64})>|(?<name>[A-Za-z0-9_-]{1,64}))(?:\s+<(?<type>[A-Za-z0-9_-]{1,32})>)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly HashSet<string> IgnoredSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "Description", "Examples", "Environment", "Notes", "See Also", "Global Options", "Aliases",
        "Arguments", "Options", "Flags", "Commands", "Subcommands", "Available Commands", "Usage"
    };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 16 };

    internal static bool TryParseCapture(
        string? json,
        out CommandSchemaCapture? capture,
        out CommandSchemaInventoryError error)
    {
        capture = null;
        error = CommandSchemaInventoryError.MalformedCapture;
        try
        {
            if (string.IsNullOrEmpty(json) || Encoding.UTF8.GetByteCount(json) > MaximumSchemaBytes)
                return false;
            using var document = JsonDocument.Parse(json, DocumentOptions);
            if (!HasUniqueProperties(document.RootElement))
                return false;
            capture = JsonSerializer.Deserialize<CommandSchemaCapture>(json, JsonOptions);
            if (!IsValidCapture(capture))
            {
                capture = null;
                return false;
            }
            error = CommandSchemaInventoryError.None;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or
                                          ArgumentException or FormatException)
        {
            return false;
        }
    }

    internal static bool TryParseCorrections(
        string? json,
        out IReadOnlyList<CommandSchemaCorrection> corrections)
    {
        corrections = Array.Empty<CommandSchemaCorrection>();
        try
        {
            if (string.IsNullOrEmpty(json) || Encoding.UTF8.GetByteCount(json) > MaximumSchemaBytes)
                return false;
            using var document = JsonDocument.Parse(json, DocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Array ||
                document.RootElement.GetArrayLength() > MaximumCaptures * 2 ||
                !HasUniqueProperties(document.RootElement))
                return false;
            var parsed = JsonSerializer.Deserialize<CommandSchemaCorrection[]>(json, JsonOptions);
            if (parsed is null || parsed.Any(item => item is null || item.CommandPath is null ||
                    item.CommandPath.Count > MaximumPathDepth || item.CommandPath.Any(path => !IsCommandName(path)) ||
                    item.Kind is not ("argument" or "flag") || string.IsNullOrWhiteSpace(item.Name) ||
                    item.Name.Length > 128 || !IsKnownType(item.Type) ||
                    string.IsNullOrWhiteSpace(item.Rationale) || item.Rationale.Length > 256))
                return false;
            corrections = parsed;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or
                                          ArgumentException or FormatException)
        {
            return false;
        }
    }

    internal static bool TryCreate(
        IReadOnlyList<CommandSchemaCapture> captures,
        IReadOnlyList<CommandSchemaCorrection>? corrections,
        out CommandSchemaDocument? inventory,
        out CommandSchemaInventoryError error)
    {
        inventory = null;
        error = CommandSchemaInventoryError.MalformedCapture;
        if (captures is null || captures.Count is < 1 or > MaximumCaptures || captures.Any(item => !IsValidCapture(item)))
            return false;

        var executable = captures[0].Executable;
        if (captures.Any(item => !SameIdentity(executable, item.Executable)))
            return false;

        var helpCaptures = captures.Where(item => item.Kind == "help").ToArray();
        var versionCaptures = captures.Where(item => item.Kind == "version").ToArray();
        if (helpCaptures.Length is < 1 or > MaximumCaptures || versionCaptures.Length > 1 ||
            captures.Count != helpCaptures.Length + versionCaptures.Length)
            return false;

        var byPath = new Dictionary<string, (CommandSchemaCapture Capture, ParsedHelp Parsed)>(StringComparer.Ordinal);
        foreach (var capture in helpCaptures)
        {
            var key = PathKey(capture.CommandPath);
            if (byPath.ContainsKey(key))
            {
                error = CommandSchemaInventoryError.AmbiguousHelp;
                return false;
            }
            if (!TryParseHelp(capture, out var parsed, out error) || parsed is null)
                return false;
            byPath.Add(key, (capture, parsed));
        }

        foreach (var (_, value) in byPath)
        {
            var path = value.Capture.CommandPath;
            if (path.Count == 0)
                continue;
            var parentPath = path.Take(path.Count - 1).ToArray();
            if (!byPath.TryGetValue(PathKey(parentPath), out var parent))
            {
                value.Parsed.ReviewReasons.Add("parent-capture-missing");
                continue;
            }
            if (!parent.Parsed.Subcommands.Contains(path[^1], StringComparer.Ordinal))
            {
                error = CommandSchemaInventoryError.AmbiguousHelp;
                return false;
            }
        }

        var acceptedCorrections = corrections ?? Array.Empty<CommandSchemaCorrection>();
        if (!ApplyCorrections(byPath, acceptedCorrections))
        {
            error = CommandSchemaInventoryError.InvalidCorrection;
            return false;
        }

        var commands = byPath.Values
            .OrderBy(item => item.Capture.CommandPath.Count)
            .ThenBy(item => PathKey(item.Capture.CommandPath), StringComparer.Ordinal)
            .Select(item => new CommandSchemaCommand(
                item.Capture.CommandPath,
                item.Parsed.Usage,
                item.Parsed.Description,
                item.Parsed.Subcommands,
                item.Parsed.Arguments,
                item.Parsed.Flags,
                Sha256(item.Capture.HelpText!),
                item.Parsed.ReviewReasons.Count > 0,
                item.Parsed.ReviewReasons.ToArray()))
            .ToArray();

        var provenance = captures.Select(item => new CommandSchemaCaptureProvenance(
            item.Kind,
            item.Source,
            item.CommandPath,
            item.Arguments,
            item.CapturedAtUtc,
            Sha256(item.Kind == "help" ? item.HelpText! : item.VersionText!.Trim()))).ToArray();
        var observedVersion = versionCaptures.Length == 0 ? null : versionCaptures[0].VersionText!.Trim();
        inventory = new CommandSchemaDocument(
            Version,
            InventoryOnlyTrust,
            Authorization: false,
            ExecutionEligible: false,
            executable,
            observedVersion,
            provenance,
            acceptedCorrections.ToArray(),
            commands);
        error = CommandSchemaInventoryError.None;
        return true;
    }

    internal static string ToJson(CommandSchemaDocument inventory) =>
        JsonSerializer.Serialize(inventory, JsonOptions);

    internal static string ToCaptureJson(CommandSchemaCapture capture) =>
        JsonSerializer.Serialize(capture, JsonOptions);

    internal static bool TryParseDocument(
        string? json,
        out CommandSchemaDocument? inventory,
        out CommandSchemaInventoryError error)
    {
        inventory = null;
        error = CommandSchemaInventoryError.InvalidSchema;
        try
        {
            if (string.IsNullOrEmpty(json) || Encoding.UTF8.GetByteCount(json) > MaximumSchemaBytes)
                return false;
            using var document = JsonDocument.Parse(json, DocumentOptions);
            if (!HasUniqueProperties(document.RootElement))
                return false;
            inventory = JsonSerializer.Deserialize<CommandSchemaDocument>(json, JsonOptions);
            if (!IsValidDocument(inventory))
            {
                inventory = null;
                return false;
            }
            error = CommandSchemaInventoryError.None;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or
                                          ArgumentException or FormatException)
        {
            return false;
        }
    }

    internal static CommandSchemaStaleness CheckStaleness(
        CommandSchemaDocument inventory,
        CommandExecutableIdentity? currentExecutable,
        string? currentVersion)
    {
        if (currentExecutable is null || !SameIdentity(inventory.Executable, currentExecutable))
            return new(true, "executable-identity-changed", currentVersion);
        if (inventory.ObservedVersion is not null && currentVersion is not null &&
            !string.Equals(inventory.ObservedVersion, currentVersion.Trim(), StringComparison.Ordinal))
            return new(true, "version-changed", currentVersion.Trim());
        return new(false, inventory.ObservedVersion is not null && currentVersion is null
            ? "version-unchecked" : "current", currentVersion?.Trim());
    }

    internal static async Task<CommandSchemaDocument> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        var bytes = await ReadBoundedFileAsync(path, MaximumSchemaBytes, cancellationToken);
        if (!TryParseDocument(DecodeUtf8(bytes), out var inventory, out _) || inventory is null)
            throw new JsonException("Command schema is invalid.");
        return inventory;
    }

    internal static async Task SaveNewAsync(
        string path,
        CommandSchemaDocument inventory,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidDocument(inventory))
            throw new JsonException("Command schema is invalid.");
        await SaveNewBytesAsync(path, Encoding.UTF8.GetBytes(ToJson(inventory)), cancellationToken);
    }

    internal static async Task SaveCaptureNewAsync(
        string path,
        CommandSchemaCapture capture,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidCapture(capture))
            throw new JsonException("Command schema capture is invalid.");
        await SaveNewBytesAsync(path, Encoding.UTF8.GetBytes(ToCaptureJson(capture)), cancellationToken);
    }

    private static async Task SaveNewBytesAsync(
        string path,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("Command schema path must be absolute.", nameof(path));
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)!;
        if (!Directory.Exists(directory) || File.Exists(fullPath) || Directory.Exists(fullPath))
            throw new IOException("Command schema output path is unavailable.");

        var stagePath = Path.Combine(directory, ".command-schema-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            if (bytes.Length > MaximumSchemaBytes)
                throw new JsonException("Command schema exceeds its size limit.");
            await using (var stream = new FileStream(stagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(stagePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(stagePath, fullPath, overwrite: false);
        }
        finally
        {
            try { File.Delete(stagePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static async Task<byte[]> ReadBoundedFileAsync(
        string path,
        int maximumBytes,
        CancellationToken cancellationToken = default)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length > GhDiscovery.MaximumPathLength)
            throw new ArgumentException("Command schema paths must be absolute and bounded.", nameof(path));
        if (OperatingSystem.IsWindows() && WindowsRegularFile.IsNetworkOrDevicePath(path))
            throw new IOException("Command schema input must be a local regular file.");
        await using var stream = OperatingSystem.IsLinux()
            ? LinuxRegularFile.OpenRead(path)
            : OperatingSystem.IsWindows()
                ? WindowsRegularFile.TryGetIdentity(path, out var identity)
                    ? WindowsRegularFile.OpenRead(path, identity)
                    : throw new IOException("Command schema input is not a regular file.")
                : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length < 1 || stream.Length > maximumBytes)
            throw new IOException("Command schema input exceeds its size limit.");
        var bytes = new byte[(int)stream.Length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(bytes.AsMemory(offset), cancellationToken);
            if (read == 0)
                throw new IOException("Command schema input changed while reading.");
            offset += read;
        }
        if (stream.Length != bytes.Length)
            throw new IOException("Command schema input changed while reading.");
        return bytes;
    }

    internal static string DecodeUtf8(byte[] bytes) => new UTF8Encoding(false, true).GetString(bytes);

    private static bool TryParseHelp(
        CommandSchemaCapture capture,
        out ParsedHelp? parsed,
        out CommandSchemaInventoryError error)
    {
        parsed = null;
        error = CommandSchemaInventoryError.MalformedHelp;
        var help = capture.HelpText!;
        var lines = help.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        if (lines.Length > 512 || lines.Any(line => line.Length > MaximumLineLength))
            return false;

        string? usage = null;
        string? description = null;
        var section = string.Empty;
        var subcommands = new List<string>();
        var arguments = new Dictionary<string, CommandSchemaField>(StringComparer.Ordinal);
        var flags = new Dictionary<string, CommandSchemaField>(StringComparer.Ordinal);
        var review = new List<string>();

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith("Usage:", StringComparison.OrdinalIgnoreCase))
            {
                if (usage is not null)
                {
                    error = CommandSchemaInventoryError.DuplicateUsage;
                    return false;
                }
                usage = line[6..].Trim();
                section = "usage";
                continue;
            }

            var heading = Heading.Match(line);
            if (heading.Success)
            {
                section = heading.Groups[1].Value.Trim().ToLowerInvariant();
                continue;
            }

            if (section.Length == 0 || section == "description")
            {
                description ??= line;
                continue;
            }
            if (section == "usage")
            {
                if (usage!.Length != 0)
                {
                    error = CommandSchemaInventoryError.MultipleUsageLines;
                    return false;
                }
                usage = line;
                continue;
            }
            if (section is "commands" or "subcommands" or "available commands")
            {
                if (!TryParseCommand(line, out var command))
                {
                    error = CommandSchemaInventoryError.AmbiguousCommand;
                    return false;
                }
                if (!subcommands.Contains(command, StringComparer.Ordinal))
                    subcommands.Add(command);
                else
                {
                    error = CommandSchemaInventoryError.AmbiguousCommand;
                    return false;
                }
                continue;
            }
            if (section == "arguments")
            {
                if (!TryParseArgument(line, out var field))
                {
                    error = CommandSchemaInventoryError.AmbiguousArgument;
                    return false;
                }
                if (arguments.ContainsKey(field.Name))
                {
                    error = CommandSchemaInventoryError.AmbiguousArgument;
                    return false;
                }
                arguments.Add(field.Name, field);
                continue;
            }
            if (section is "options" or "flags" or "global options")
            {
                if (!TryParseFlag(line, out var field, out _))
                {
                    error = CommandSchemaInventoryError.AmbiguousFlagSyntax;
                    return false;
                }
                if (flags.ContainsKey(field.Name))
                {
                    error = CommandSchemaInventoryError.AmbiguousFlag;
                    return false;
                }
                if (field.Aliases is { Count: > 0 } aliases && aliases.Distinct(StringComparer.Ordinal).Count() != aliases.Count)
                {
                    error = CommandSchemaInventoryError.AmbiguousFlag;
                    return false;
                }
                flags.Add(field.Name, field);
                if (field.Type is null)
                    review.Add("flag-type-unknown:" + field.Name);
                continue;
            }

            if (!IgnoredSections.Contains(section))
                review.Add("section-unrecognized:" + section);
        }

        if (string.IsNullOrWhiteSpace(usage))
            return false;
        var flagNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var flag in flags.Values)
        {
            if (!flagNames.Add(flag.Name) || flag.Aliases is not null &&
                flag.Aliases.Any(alias => alias == flag.Name || !flagNames.Add(alias)))
            {
                error = CommandSchemaInventoryError.AmbiguousFlag;
                return false;
            }
        }
        var executableName = OperatingSystem.IsWindows()
            ? Path.GetFileNameWithoutExtension(capture.Executable.ExecutablePath)
            : Path.GetFileName(capture.Executable.ExecutablePath);
        var expectedPrefix = new[] { executableName }
            .Concat(capture.CommandPath);
        if (!UsageMatchesPrefix(usage, expectedPrefix))
            review.Add("usage-path-mismatch");

        var positionalNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in UsageArgument.Matches(usage))
        {
            var hasOpeningBracket = match.Index > 0 && usage[match.Index - 1] == '[';
            var hasClosingBracket = match.Index + match.Length < usage.Length && usage[match.Index + match.Length] == ']';
            if (hasOpeningBracket != hasClosingBracket)
                review.Add("usage-brackets-ambiguous");
            var name = match.Groups["name"].Value;
            if (!positionalNames.Add(name))
            {
                error = CommandSchemaInventoryError.DuplicatePositionalArgument;
                return false;
            }
            var required = !(hasOpeningBracket || hasClosingBracket);
            if (!arguments.TryGetValue(name, out var argument))
            {
                argument = new CommandSchemaField(name, null, required, null, "help");
                arguments.Add(name, argument);
            }
            else
            {
                arguments[name] = argument with { Required = required };
            }
        }

        foreach (var name in arguments.Keys.ToArray())
        {
            if (!positionalNames.Contains(name))
                review.Add("argument-not-in-usage:" + name);
            if (arguments[name].Type is null)
                review.Add("argument-type-unknown:" + name);
        }

        if (arguments.Count > MaximumFields || flags.Count > MaximumFields || subcommands.Count > MaximumFields)
        {
            error = CommandSchemaInventoryError.AmbiguousHelp;
            return false;
        }
        parsed = new ParsedHelp(
            usage,
            description,
            subcommands,
            arguments.Values.ToList(),
            flags.Values.ToList(),
            review.Distinct(StringComparer.Ordinal).ToList());
        error = CommandSchemaInventoryError.None;
        return true;
    }

    private static bool ApplyCorrections(
        Dictionary<string, (CommandSchemaCapture Capture, ParsedHelp Parsed)> byPath,
        IReadOnlyList<CommandSchemaCorrection> corrections)
    {
        if (corrections.Count > MaximumCaptures * 2)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var correction in corrections)
        {
            if (correction is null || correction.CommandPath is null || correction.Name is null ||
                correction.Rationale is null || correction.Rationale.Length is < 1 or > 256 ||
                correction.Kind is not ("argument" or "flag") || !IsKnownType(correction.Type) ||
                !seen.Add(PathKey(correction.CommandPath) + "\0" + correction.Kind + "\0" + correction.Name) ||
                !byPath.TryGetValue(PathKey(correction.CommandPath), out var target))
                return false;

            var fields = correction.Kind == "argument" ? target.Parsed.Arguments : target.Parsed.Flags;
            var index = fields.FindIndex(item => item.Name == correction.Name);
            if (index < 0)
                return false;
            fields[index] = fields[index] with { Type = correction.Type, Source = "manual-correction" };
            target.Parsed.ReviewReasons.Remove(correction.Kind + "-type-unknown:" + correction.Name);
        }
        return true;
    }

    private static bool TryParseCommand(string line, out string command)
    {
        command = string.Empty;
        var separator = line.IndexOf(':');
        var candidate = (separator >= 0 ? line[..separator] : line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())?.Trim();
        if (candidate is null || !IsCommandName(candidate))
            return false;
        command = candidate;
        return true;
    }

    private static bool TryParseArgument(string line, out CommandSchemaField field)
    {
        field = new CommandSchemaField(string.Empty, null, false, null, "help");
        SplitHelpEntry(line, out var syntax, out var description);
        var match = ArgumentSyntax.Match(syntax);
        if (!match.Success)
            return false;
        var name = match.Groups["name"].Value;
        var type = match.Groups["type"].Success ? NormalizeType(match.Groups["type"].Value) : null;
        field = new CommandSchemaField(name, type, false, description, "help");
        return true;
    }

    private static bool TryParseFlag(string line, out CommandSchemaField field, out bool unknownType)
    {
        field = new CommandSchemaField(string.Empty, null, false, null, "help");
        unknownType = false;
        SplitHelpEntry(line, out var syntax, out var description);
        string? typeText = null;
        var tokens = syntax.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (tokens.Count == 0)
            return false;

        var equals = tokens[^1].IndexOf('=');
        if (equals > 0)
        {
            typeText = tokens[^1][(equals + 1)..];
            tokens[^1] = tokens[^1][..equals];
        }
        else if (tokens.Count > 1 && !tokens[^1].StartsWith("-", StringComparison.Ordinal))
        {
            typeText = tokens[^1];
            tokens.RemoveAt(tokens.Count - 1);
        }

        var names = new List<string>();
        foreach (var token in tokens)
        {
            foreach (var name in token.TrimEnd(',').Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Regex.IsMatch(name, @"\A--[A-Za-z0-9][A-Za-z0-9-]{0,63}\z", RegexOptions.CultureInvariant) &&
                    !Regex.IsMatch(name, @"\A-[A-Za-z0-9?]\z", RegexOptions.CultureInvariant))
                    return false;
                names.Add(name);
            }
        }
        var longName = names.FirstOrDefault(name => name.StartsWith("--", StringComparison.Ordinal));
        if (names.Count == 0 || names.Distinct(StringComparer.Ordinal).Count() != names.Count)
            return false;

        var nameKey = longName ?? names[0];
        var shortNames = names.Where(name => name.StartsWith("-", StringComparison.Ordinal) &&
                                             !name.StartsWith("--", StringComparison.Ordinal)).ToArray();
        var type = typeText is null ? "boolean" : NormalizeType(typeText.Trim('<', '>'));
        unknownType = type is null;
        field = new CommandSchemaField(nameKey, type, false, description,
            "help", shortNames.FirstOrDefault(), names.Where(name => name != nameKey).ToArray());
        return true;
    }

    private static void SplitHelpEntry(string line, out string syntax, out string? description)
    {
        var separator = -1;
        for (var index = 0; index < line.Length; index++)
        {
            if (line[index] is not (' ' or '\t'))
                continue;
            var end = index + 1;
            while (end < line.Length && line[end] is ' ' or '\t')
                end++;
            if (end - index >= 2)
            {
                separator = index;
                break;
            }
            index = end - 1;
        }
        if (separator < 0)
        {
            syntax = line.Trim();
            description = null;
            return;
        }
        syntax = line[..separator].Trim();
        description = line[(separator + 1)..].Trim();
    }

    private static bool UsageMatchesPrefix(string usage, IEnumerable<string> expected)
    {
        var tokens = usage.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var prefix = expected.ToArray();
        if (tokens.Length < prefix.Length)
            return false;
        for (var index = 0; index < prefix.Length; index++)
        {
            if (!string.Equals(tokens[index], prefix[index], index == 0
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static string? NormalizeType(string value) => value.ToLowerInvariant() switch
    {
        "string" or "text" => "string",
        "path" or "file" or "directory" => "path",
        "int" or "integer" => "integer",
        "float" or "double" or "number" => "number",
        "bool" or "boolean" => "boolean",
        "enum" or "choice" => "enum",
        "duration" => "duration",
        "date" or "datetime" => "date",
        "string[]" or "string-array" or "strings" => "string-array",
        _ => null
    };

    private static bool IsKnownType(string? value) =>
        value is "string" or "path" or "integer" or "number" or "boolean" or "enum" or "duration" or "date" or "string-array";

    private static bool IsValidCapture(CommandSchemaCapture? capture)
    {
        if (capture is null || capture.CaptureVersion != 1 || capture.Executable is null ||
            !IsValidIdentity(capture.Executable) || !IsUtcTimestamp(capture.CapturedAtUtc) ||
            capture.Arguments is null || capture.Arguments.Count is < 1 or > 32 ||
            capture.Arguments.Any(item => item is null || item.Length is < 1 or > 256 || item.Contains('\0')) ||
            capture.Arguments.Sum(item => item.Length) > 2048 || capture.CommandPath is null ||
            capture.CommandPath.Count > MaximumPathDepth || capture.CommandPath.Any(item => !IsCommandName(item)))
            return false;

        if (capture.Kind == "version")
            return capture.Source is "approved-local-inspection" or "offline-captured-help" &&
                   capture.Arguments.SequenceEqual(["--version"], StringComparer.Ordinal) &&
                   capture.CommandPath.Count == 0 && capture.HelpText is null &&
                   !string.IsNullOrWhiteSpace(capture.VersionText) && capture.VersionText.Length <= 128 &&
                   !capture.VersionText.Any(char.IsControl);

        if (capture.Kind != "help" || capture.Source is not ("approved-local-inspection" or "offline-captured-help") ||
            capture.HelpText is null || capture.HelpText.Length is < 1 or > MaximumHelpCharacters ||
            capture.HelpText.Contains('\0') || capture.VersionText is not null ||
            capture.Arguments[^1] is not ("--help" or "-h" or "-?") ||
            !capture.Arguments.Take(capture.Arguments.Count - 1).SequenceEqual(capture.CommandPath, StringComparer.Ordinal))
            return false;
        return true;
    }

    private static bool IsValidDocument(CommandSchemaDocument? document)
    {
        if (document is null || document.SchemaVersion != Version || document.Trust != InventoryOnlyTrust ||
            document.Authorization || document.ExecutionEligible || !IsValidIdentity(document.Executable) ||
            document.ObservedVersion is { Length: > 128 } ||
            document.ObservedVersion is not null && (string.IsNullOrWhiteSpace(document.ObservedVersion) ||
                document.ObservedVersion.Any(char.IsControl)) || document.Provenance is null ||
            document.Provenance.Count is < 1 or > MaximumCaptures + 1 || document.Corrections is null ||
            document.Corrections.Count > MaximumCaptures * 2 || document.Commands is null ||
            document.Commands.Count is < 1 or > MaximumCaptures ||
            document.Commands.Any(item => item is null || item.CommandPath is null) ||
            document.Provenance.Any(item => item is null || item.CommandPath is null))
            return false;

        var commandPaths = document.Commands.Select(item => PathKey(item.CommandPath)).ToHashSet(StringComparer.Ordinal);
        var helpProvenance = document.Provenance.Where(item => item is not null && item.Kind == "help").ToArray();
        var versionProvenance = document.Provenance.Where(item => item is not null && item.Kind == "version").ToArray();
        if (commandPaths.Count != document.Commands.Count || helpProvenance.Length != document.Commands.Count ||
            versionProvenance.Length > 1 ||
            !helpProvenance.Select(item => PathKey(item.CommandPath)).ToHashSet(StringComparer.Ordinal).SetEquals(commandPaths) ||
            (document.ObservedVersion is null) != (versionProvenance.Length == 0))
            return false;
        if (document.Provenance.Any(item => item is null || item.Kind is not ("help" or "version") ||
                item.Source is not ("approved-local-inspection" or "offline-captured-help") ||
                item.CommandPath is null || item.CommandPath.Count > MaximumPathDepth ||
                item.CommandPath.Any(path => !IsCommandName(path)) || item.Arguments is null ||
                item.Arguments.Count is < 1 or > 32 || item.Arguments.Any(argument =>
                    string.IsNullOrEmpty(argument) || argument.Length > 256 || argument.Contains('\0')) ||
                item.Arguments.Sum(argument => argument.Length) > 2048 ||
                !IsUtcTimestamp(item.CapturedAtUtc) || !CommandExecutableDiscovery.IsSha256(item.OutputSha256)))
            return false;
        if (helpProvenance.Any(item => item.Arguments[^1] is not ("--help" or "-h" or "-?") ||
                !item.Arguments.Take(item.Arguments.Count - 1).SequenceEqual(item.CommandPath, StringComparer.Ordinal)) ||
            versionProvenance.Any(item => item.CommandPath.Count != 0 ||
                !item.Arguments.SequenceEqual(["--version"], StringComparer.Ordinal) ||
                !string.Equals(item.OutputSha256, Sha256(document.ObservedVersion!), StringComparison.OrdinalIgnoreCase)))
            return false;
        foreach (var provenance in helpProvenance)
        {
            var command = document.Commands.SingleOrDefault(item =>
                PathKey(item.CommandPath) == PathKey(provenance.CommandPath));
            if (command is null || !string.Equals(command.HelpSha256, provenance.OutputSha256,
                    StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (document.Corrections.Any(item => item is null || item.CommandPath is null ||
                item.CommandPath.Count > MaximumPathDepth || item.CommandPath.Any(path => !IsCommandName(path)) ||
                item.Kind is not ("argument" or "flag") || string.IsNullOrWhiteSpace(item.Name) ||
                item.Name.Length > 128 || (item.Kind == "flag" ? !IsFlagName(item.Name) : !IsArgumentName(item.Name)) ||
                !IsKnownType(item.Type) || string.IsNullOrWhiteSpace(item.Rationale) || item.Rationale.Length > 256 ||
                item.Rationale.Any(char.IsControl)))
            return false;
        foreach (var command in document.Commands)
        {
            if (command is null || command.CommandPath is null || command.CommandPath.Count > MaximumPathDepth ||
                command.CommandPath.Any(item => !IsCommandName(item)) || command.Subcommands is null ||
                command.Subcommands.Count > MaximumFields || command.Subcommands.Any(item => !IsCommandName(item)) ||
                command.Subcommands.Distinct(StringComparer.Ordinal).Count() != command.Subcommands.Count ||
                command.Arguments is null || command.Flags is null || command.Arguments.Count > MaximumFields ||
                command.Flags.Count > MaximumFields || command.Arguments.Any(field => field is null) ||
                command.Flags.Any(field => field is null) || !CommandExecutableDiscovery.IsSha256(command.HelpSha256) ||
                command.Usage is { Length: > MaximumLineLength } || command.Description is { Length: > MaximumLineLength } ||
                command.ReviewReasons is null || command.ReviewReasons.Count > 64 ||
                command.ReviewReasons.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > 160) ||
                command.NeedsReview != (command.ReviewReasons.Count > 0))
                return false;
            if (command.Arguments.Any(item => item.Name is null || !IsArgumentName(item.Name) ||
                    item.ShortName is not null || item.Aliases is { Count: > 0 }) ||
                command.Flags.Any(item => !IsFlagName(item.Name)) ||
                command.Arguments.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != command.Arguments.Count ||
                command.Flags.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != command.Flags.Count ||
                command.Arguments.Concat(command.Flags).Any(field => field is null || field.Name is null ||
                    field.Name.Length is < 1 or > 128 || field.Type is not null && !IsKnownType(field.Type) ||
                    field.Description is { Length: > 2048 } || field.Source is not ("help" or "manual-correction") ||
                    field.Aliases is { Count: > 8 } || field.Aliases is not null &&
                        (field.Aliases.Distinct(StringComparer.Ordinal).Count() != field.Aliases.Count ||
                         field.Aliases.Any(alias => !IsFlagName(alias) || alias == field.Name)) ||
                    field.ShortName is not null && (!IsShortFlagName(field.ShortName) ||
                        field.ShortName != field.Name &&
                        (field.Aliases is null || !field.Aliases.Contains(field.ShortName, StringComparer.Ordinal))) ||
                    field.Type is null && !command.NeedsReview))
                return false;

            var flagNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in command.Flags)
                if (!flagNames.Add(field.Name) || field.Aliases is not null &&
                    field.Aliases.Any(alias => !flagNames.Add(alias)))
                    return false;
        }

        var correctionKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var correction in document.Corrections)
        {
            var key = PathKey(correction.CommandPath) + "\0" + correction.Kind + "\0" + correction.Name;
            var command = document.Commands.SingleOrDefault(item =>
                PathKey(item.CommandPath) == PathKey(correction.CommandPath));
            var fields = command is null ? null : correction.Kind == "argument" ? command.Arguments : command.Flags;
            var field = fields?.SingleOrDefault(item => item.Name == correction.Name);
            if (!correctionKeys.Add(key) || field is null || field.Source != "manual-correction" ||
                field.Type != correction.Type)
                return false;
        }
        foreach (var command in document.Commands)
        {
            if (command.Arguments.Any(field => field.Source == "manual-correction" &&
                    !correctionKeys.Contains(PathKey(command.CommandPath) + "\0argument\0" + field.Name)) ||
                command.Flags.Any(field => field.Source == "manual-correction" &&
                    !correctionKeys.Contains(PathKey(command.CommandPath) + "\0flag\0" + field.Name)))
                return false;
        }

        foreach (var command in document.Commands.Where(item => item.CommandPath.Count > 0))
        {
            var parentPath = PathKey(command.CommandPath.Take(command.CommandPath.Count - 1));
            var parent = document.Commands.SingleOrDefault(item => PathKey(item.CommandPath) == parentPath);
            if (parent is not null && !parent.Subcommands.Contains(command.CommandPath[^1], StringComparer.Ordinal) ||
                parent is null && !command.ReviewReasons.Contains("parent-capture-missing", StringComparer.Ordinal))
                return false;
        }
        return true;
    }

    private static bool IsFlagName(string? value) =>
        value is not null && (Regex.IsMatch(value, @"\A--[A-Za-z0-9][A-Za-z0-9-]{0,63}\z", RegexOptions.CultureInvariant) ||
                              IsShortFlagName(value));

    private static bool IsShortFlagName(string? value) =>
        value is not null && Regex.IsMatch(value, @"\A-[A-Za-z0-9?]\z", RegexOptions.CultureInvariant);

    private static bool IsValidIdentity(CommandExecutableIdentity? identity)
    {
        if (identity is null || string.IsNullOrWhiteSpace(identity.ExecutablePath) ||
            identity.ExecutablePath.Length > GhDiscovery.MaximumPathLength ||
            !Path.IsPathFullyQualified(identity.ExecutablePath) || !CommandExecutableDiscovery.IsSha256(identity.Sha256))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(identity.ExecutablePath), identity.ExecutablePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsCommandName(string? value) =>
        value is { Length: > 0 and <= 64 } && char.IsAsciiLetter(value[0]) &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    private static bool IsArgumentName(string value) =>
        Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);

    private static bool IsUtcTimestamp(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp) &&
        timestamp.Offset == TimeSpan.Zero;

    private static bool SameIdentity(CommandExecutableIdentity left, CommandExecutableIdentity right) =>
        string.Equals(left.ExecutablePath, right.ExecutablePath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
        string.Equals(left.Sha256, right.Sha256, StringComparison.OrdinalIgnoreCase);

    private static string PathKey(IEnumerable<string> path) => string.Join("\0", path);

    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool HasUniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
                if (!names.Add(property.Name) || !HasUniqueProperties(property.Value))
                    return false;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (!HasUniqueProperties(item))
                    return false;
        }
        return true;
    }

    private sealed class ParsedHelp(
        string usage,
        string? description,
        List<string> subcommands,
        List<CommandSchemaField> arguments,
        List<CommandSchemaField> flags,
        List<string> reviewReasons)
    {
        internal string Usage { get; } = usage;
        internal string? Description { get; } = description;
        internal List<string> Subcommands { get; } = subcommands;
        internal List<CommandSchemaField> Arguments { get; } = arguments;
        internal List<CommandSchemaField> Flags { get; } = flags;
        internal List<string> ReviewReasons { get; } = reviewReasons;
    }
}
