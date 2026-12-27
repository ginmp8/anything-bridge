using System.Text.Json;
using System.Text.Json.Serialization;

namespace AnythingBridge;

internal static class CommandSchemaCommands
{
    internal const string Usage = "command-schema <detect|classify|capture-help|capture-version|create|show|compare|coverage|check|registry> ...";
    private const string Help = "Usage:\n" +
        "  anything command-schema detect --executable <absolute-path>\n" +
        "  anything command-schema detect --name <name> --approved-path-entry <absolute-directory>... --approve-path-candidates\n" +
        "  anything command-schema classify <docker|az> <command-shape...>\n" +
        "  anything command-schema capture-help <absolute-executable> <sha256> <new-absolute-capture-file> --confirm-code-execution -- <command...> --help\n" +
        "  anything command-schema capture-version <absolute-executable> <sha256> <new-absolute-capture-file> --confirm-code-execution\n" +
        "  anything command-schema create <new-absolute-schema-file> <capture-file>... [--corrections <absolute-file>]\n" +
        "  anything command-schema show <absolute-schema-file>\n" +
        "  anything command-schema compare <old-absolute-schema-file> <new-absolute-schema-file>\n" +
        "  anything command-schema coverage <absolute-schema-file>\n" +
        "  anything command-schema check <absolute-schema-file> <absolute-executable> [version-capture-file]\n" +
        "  anything command-schema registry register <absolute-registry-file> <stable-id> <absolute-schema-file> --reviewed\n" +
        "  anything command-schema registry list <absolute-registry-file>\n" +
        "  anything command-schema registry inspect <absolute-registry-file> <stable-id>\n" +
        "  anything command-schema registry update <absolute-registry-file> <stable-id> <absolute-schema-file> --reviewed\n" +
        "  anything command-schema registry check <absolute-registry-file> <stable-id> <absolute-executable> [version-capture-file]\n" +
        "  anything command-schema registry unregister <absolute-registry-file> <stable-id> --confirm";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) }
    };

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        if (args is ["command-schema", "--help"] or ["command-schema", "-h"])
        {
            await output.WriteLineAsync(Help);
            return 0;
        }

        try
        {
            if (args is ["command-schema", "detect", "--executable", var executablePath])
                return await DetectExplicitAsync(executablePath, output, error);
            if (args.Length >= 6 && args[0] == "command-schema" && args[1] == "detect" && args[2] == "--name")
                return await DetectApprovedPathAsync(args, output, error);
            if (args.Length >= 3 && args[0] == "command-schema" && args[1] == "classify")
                return await DockerAzureCommandClassifier.RunAsync(args, output, error);
            if (args.Length >= 8 && args[0] == "command-schema" && args[1] == "capture-help")
                return await CaptureHelpAsync(args, output, error);
            if (args is ["command-schema", "capture-version", var versionPath, var versionHash,
                    var versionOutputPath, "--confirm-code-execution"])
                return await CaptureVersionAsync(versionPath, versionHash, versionOutputPath, output, error);
            if (args.Length >= 4 && args[0] == "command-schema" && args[1] == "create")
                return await CreateAsync(args, output, error);
            if (args is ["command-schema", "show", var schemaPath])
            {
                await output.WriteLineAsync(CommandSchemaInventory.ToJson(
                    await CommandSchemaInventory.ReadAsync(schemaPath)));
                return 0;
            }
            if (args is ["command-schema", "compare", var oldSchemaPath, var newSchemaPath])
                return await CompareAsync(oldSchemaPath, newSchemaPath, output);
            if (args is ["command-schema", "coverage", var coveragePath])
                return await CoverageAsync(coveragePath, output);
            if (args.Length >= 2 && args[0] == "command-schema" && args[1] == "registry")
                return await RunRegistryAsync(args, output, error);
            if (args.Length is 4 or 5 && args[0] == "command-schema" && args[1] == "check")
                return await CheckAsync(args[2], args[3], args.Length == 5 ? args[4] : null, output, error);

            await error.WriteLineAsync(Help);
            return 2;
        }
        catch (CommandSchemaInspectionException exception)
        {
            await error.WriteLineAsync("Inspection failed: " + exception.Code + ".");
            return 2;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                                          ArgumentException or InvalidOperationException or NotSupportedException or
                                          TimeoutException or System.Security.SecurityException)
        {
            await error.WriteLineAsync("Command schema operation failed.");
            return 1;
        }
    }

    private static async Task<int> CompareAsync(string oldPath, string newPath, TextWriter output)
    {
        var oldSchema = await CommandSchemaInventory.ReadAsync(oldPath);
        var newSchema = await CommandSchemaInventory.ReadAsync(newPath);
        static string Key(IEnumerable<string> path) => string.Join("\0", path);
        var oldCommands = oldSchema.Commands.ToDictionary(command => Key(command.CommandPath), StringComparer.Ordinal);
        var newCommands = newSchema.Commands.ToDictionary(command => Key(command.CommandPath), StringComparer.Ordinal);
        var added = newCommands.Keys.Except(oldCommands.Keys, StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal).Select(key => newCommands[key].CommandPath).ToArray();
        var removed = oldCommands.Keys.Except(newCommands.Keys, StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal).Select(key => oldCommands[key].CommandPath).ToArray();
        var changed = new List<object>();
        foreach (var key in oldCommands.Keys.Intersect(newCommands.Keys, StringComparer.Ordinal)
                     .OrderBy(key => key, StringComparer.Ordinal))
        {
            var oldCommand = oldCommands[key];
            var newCommand = newCommands[key];
            var changes = new List<(string SortKey, object Value)>();
            void Add(string kind, string name, string? oldValue = null, string? newValue = null,
                bool? oldRequired = null, bool? newRequired = null) =>
                changes.Add((kind + "\0" + name + "\0" + oldValue + "\0" + newValue + "\0" + oldRequired + "\0" + newRequired,
                    new { kind, name, oldValue, newValue, oldRequired, newRequired }));
            var oldSubcommands = oldCommand.Subcommands.ToHashSet(StringComparer.Ordinal);
            var newSubcommands = newCommand.Subcommands.ToHashSet(StringComparer.Ordinal);
            foreach (var item in newSubcommands.Except(oldSubcommands, StringComparer.Ordinal).Order(StringComparer.Ordinal))
                Add("subcommand-added", item);
            foreach (var item in oldSubcommands.Except(newSubcommands, StringComparer.Ordinal).Order(StringComparer.Ordinal))
                Add("subcommand-removed", item);
            if (oldCommand.NeedsReview != newCommand.NeedsReview)
                changes.Add(("needs-review-changed", new
                {
                    kind = "needs-review-changed",
                    name = "",
                    oldValue = oldCommand.NeedsReview,
                    newValue = newCommand.NeedsReview,
                    oldRequired = (bool?)null,
                    newRequired = (bool?)null
                }));
            CompareFields("argument", oldCommand.Arguments, newCommand.Arguments, Add);
            CompareFields("flag", oldCommand.Flags, newCommand.Flags, Add);
            if (changes.Count > 0)
                changed.Add(new { path = oldCommand.CommandPath, changes = changes.OrderBy(item => item.SortKey, StringComparer.Ordinal)
                    .Select(item => item.Value).ToArray() });
        }
        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            addedCommands = added,
            removedCommands = removed,
            changedCommands = changed,
            executableIdentityChanged = !string.Equals(oldSchema.Executable.ExecutablePath,
                newSchema.Executable.ExecutablePath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                !string.Equals(oldSchema.Executable.Sha256, newSchema.Executable.Sha256, StringComparison.OrdinalIgnoreCase),
            observedVersionChanged = !string.Equals(oldSchema.ObservedVersion, newSchema.ObservedVersion, StringComparison.Ordinal)
        }, JsonOptions));
        return 0;

        static void CompareFields(string kind, IReadOnlyList<CommandSchemaField> oldFields,
            IReadOnlyList<CommandSchemaField> newFields,
            Action<string, string, string?, string?, bool?, bool?> add)
        {
            var oldByName = oldFields.ToDictionary(field => field.Name, StringComparer.Ordinal);
            var newByName = newFields.ToDictionary(field => field.Name, StringComparer.Ordinal);
            foreach (var name in newByName.Keys.Except(oldByName.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
                add(kind + "-added", name, null, newByName[name].Type, null, newByName[name].Required);
            foreach (var name in oldByName.Keys.Except(newByName.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
                add(kind + "-removed", name, oldByName[name].Type, null, oldByName[name].Required, null);
            foreach (var name in oldByName.Keys.Intersect(newByName.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var before = oldByName[name];
                var after = newByName[name];
                if (!string.Equals(before.Type, after.Type, StringComparison.Ordinal))
                    add(kind + "-type-changed", name, before.Type, after.Type, before.Required, after.Required);
                if (before.Required != after.Required)
                    add(kind + "-requiredness-changed", name, before.Required.ToString().ToLowerInvariant(),
                        after.Required.ToString().ToLowerInvariant(), before.Required, after.Required);
                if (kind == "argument")
                {
                    var beforeIndex = Array.IndexOf(oldFields.ToArray(), before) + 1;
                    var afterIndex = Array.IndexOf(newFields.ToArray(), after) + 1;
                    if (beforeIndex != afterIndex)
                        add("argument-position-changed", name, beforeIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            afterIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), null, null);
                }
                if (kind == "flag")
                {
                    var beforeAliases = (before.Aliases ?? Array.Empty<string>()).ToHashSet(StringComparer.Ordinal);
                    var afterAliases = (after.Aliases ?? Array.Empty<string>()).ToHashSet(StringComparer.Ordinal);
                    foreach (var alias in afterAliases.Except(beforeAliases, StringComparer.Ordinal).Order(StringComparer.Ordinal))
                        add("flag-alias-added", name, null, alias, null, null);
                    foreach (var alias in beforeAliases.Except(afterAliases, StringComparer.Ordinal).Order(StringComparer.Ordinal))
                        add("flag-alias-removed", name, alias, null, null, null);
                    if (!string.Equals(before.ShortName, after.ShortName, StringComparison.Ordinal))
                        add("flag-short-name-changed", name, before.ShortName, after.ShortName, null, null);
                }
            }
        }
    }

    private static async Task<int> CoverageAsync(string path, TextWriter output)
    {
        var schema = await CommandSchemaInventory.ReadAsync(path);
        static string Key(IEnumerable<string> commandPath) => string.Join("\0", commandPath);
        var captured = schema.Commands.Select(command => Key(command.CommandPath)).ToHashSet(StringComparer.Ordinal);
        string[][] Missing(IEnumerable<string[]> paths) => paths
            .Where(candidate => !captured.Contains(Key(candidate)))
            .DistinctBy(Key, StringComparer.Ordinal).OrderBy(Key, StringComparer.Ordinal).ToArray();
        var missingDeclaredChildren = Missing(schema.Commands.SelectMany(command => command.Subcommands
            .Select(child => command.CommandPath.Append(child).ToArray())));
        var missingParents = Missing(schema.Commands.Where(command => command.CommandPath.Count > 0)
            .Select(command => command.CommandPath.Take(command.CommandPath.Count - 1).ToArray()));
        var reviewRequiredPaths = schema.Commands.Where(command => command.NeedsReview)
            .Select(command => command.CommandPath.ToArray()).OrderBy(Key, StringComparer.Ordinal).ToArray();
        var rootCapturePresent = captured.Contains("");
        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            schemaVersion = schema.SchemaVersion,
            schema.Trust,
            schema.Authorization,
            schema.ExecutionEligible,
            capturedCommandCount = captured.Count,
            rootCapturePresent,
            versionCapturePresent = schema.ObservedVersion is not null,
            declaredCoverageComplete = rootCapturePresent && missingDeclaredChildren.Length == 0 && missingParents.Length == 0,
            missingDeclaredChildren,
            missingParents,
            reviewRequiredPaths,
            limitation = "Coverage of declared captures only; not proof of complete discovery, authorization, or execution."
        }, JsonOptions));
        return 0;
    }

    private static async Task<int> RunRegistryAsync(string[] args, TextWriter output, TextWriter error)
    {
        if (args is ["command-schema", "registry", "list", var listPath])
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(await CommandSchemaRegistry.ListAsync(listPath), JsonOptions));
            return 0;
        }
        if (args is ["command-schema", "registry", "inspect", var inspectPath, var inspectId])
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(
                await CommandSchemaRegistry.InspectAsync(inspectPath, inspectId), JsonOptions));
            return 0;
        }
        if (args is ["command-schema", "registry", "register", var registerPath, var registerId, var registerSchema, "--reviewed"])
        {
            await CommandSchemaRegistry.RegisterAsync(registerPath, registerId,
                await CommandSchemaInventory.ReadAsync(registerSchema));
            await output.WriteLineAsync("Reviewed command schema registered.");
            return 0;
        }
        if (args is ["command-schema", "registry", "update", var updatePath, var updateId, var updateSchema, "--reviewed"])
        {
            await CommandSchemaRegistry.UpdateAsync(updatePath, updateId,
                await CommandSchemaInventory.ReadAsync(updateSchema));
            await output.WriteLineAsync("Reviewed command schema updated.");
            return 0;
        }
        if (args is ["command-schema", "registry", "unregister", var removePath, var removeId, "--confirm"])
        {
            await CommandSchemaRegistry.UnregisterAsync(removePath, removeId);
            await output.WriteLineAsync("Command schema unregistered.");
            return 0;
        }
        if (args.Length is 6 or 7 && args[0] == "command-schema" && args[1] == "registry" && args[2] == "check")
        {
            var versionPath = args.Length == 7 ? args[6] : null;
            var record = await CommandSchemaRegistry.InspectAsync(args[3], args[4]);
            return await CheckAsync(record.Schema, args[5], versionPath, output, error);
        }
        await error.WriteLineAsync(Help);
        return 2;
    }

    private static async Task<int> DetectExplicitAsync(string path, TextWriter output, TextWriter error)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            await error.WriteLineAsync("Executable path must be absolute.");
            return 2;
        }
        var candidate = await CommandExecutableDiscovery.InspectExplicitAsync(path);
        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            trust = CommandSchemaInventory.InventoryOnlyTrust,
            candidates = candidate is null ? Array.Empty<CommandExecutableCandidate>() : [candidate]
        }, JsonOptions));
        return candidate is null ? 1 : 0;
    }

    private static async Task<int> DetectApprovedPathAsync(string[] args, TextWriter output, TextWriter error)
    {
        if (!CommandExecutableDiscovery.IsExecutableName(args[3]))
        {
            await error.WriteLineAsync("Executable name is invalid.");
            return 2;
        }
        var entries = new List<string>();
        var approved = false;
        for (var index = 4; index < args.Length; index++)
        {
            if (args[index] == "--approve-path-candidates")
            {
                if (approved)
                    return 2;
                approved = true;
                continue;
            }
            if (args[index] != "--approved-path-entry" || index + 1 >= args.Length)
                return 2;
            entries.Add(args[++index]);
        }
        if (!approved || entries.Count is < 1 or > CommandExecutableDiscovery.MaximumPathEntries ||
            entries.Any(path => !Path.IsPathFullyQualified(path)))
        {
            await error.WriteLineAsync("PATH candidates require explicit approval and absolute entries.");
            return 2;
        }
        var candidates = await CommandExecutableDiscovery.FindApprovedPathCandidatesAsync(
            args[3], entries, pathCandidatesApproved: true);
        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            trust = CommandSchemaInventory.InventoryOnlyTrust,
            candidates
        }, JsonOptions));
        return candidates.Count == 0 ? 1 : 0;
    }

    private static async Task<int> CaptureHelpAsync(string[] args, TextWriter output, TextWriter error)
    {
        if (args[5] != "--confirm-code-execution" || args[6] != "--" ||
            !Path.IsPathFullyQualified(args[2]) || !Path.IsPathFullyQualified(args[4]) || args.Length - 7 > 32)
        {
            await error.WriteLineAsync(Help);
            return 2;
        }
        var capture = await CommandSchemaCaptureRunner.CaptureHelpAsync(
            args[2], args[3], args[7..], operatorApproved: true);
        await CommandSchemaInventory.SaveCaptureNewAsync(args[4], capture);
        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            kind = capture.Kind,
            capturePath = Path.GetFullPath(args[4]),
            outputSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(capture.HelpText!))).ToLowerInvariant()
        }, JsonOptions));
        return 0;
    }

    private static async Task<int> CaptureVersionAsync(
        string path, string hash, string capturePath, TextWriter output, TextWriter error)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(capturePath))
        {
            await error.WriteLineAsync("Executable and capture paths must be absolute.");
            return 2;
        }
        var capture = await CommandSchemaCaptureRunner.CaptureVersionAsync(path, hash, operatorApproved: true);
        await CommandSchemaInventory.SaveCaptureNewAsync(capturePath, capture);
        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            kind = capture.Kind,
            capturePath = Path.GetFullPath(capturePath),
            version = capture.VersionText
        }, JsonOptions));
        return 0;
    }

    private static async Task<int> CreateAsync(string[] args, TextWriter output, TextWriter error)
    {
        var outputPath = args[2];
        if (!Path.IsPathFullyQualified(outputPath))
            return 2;
        var capturePaths = new List<string>();
        string? correctionsPath = null;
        for (var index = 3; index < args.Length; index++)
        {
            if (args[index] == "--corrections")
            {
                if (correctionsPath is not null || index + 1 >= args.Length)
                    return 2;
                correctionsPath = args[++index];
                if (index != args.Length - 1)
                    return 2;
                break;
            }
            if (!Path.IsPathFullyQualified(args[index]))
                return 2;
            capturePaths.Add(args[index]);
        }
        if (capturePaths.Count is < 1 or > CommandSchemaInventory.MaximumCaptures)
            return 2;

        var captures = new List<CommandSchemaCapture>();
        foreach (var capturePath in capturePaths)
        {
            var bytes = await CommandSchemaInventory.ReadBoundedFileAsync(
                capturePath, CommandSchemaInventory.MaximumSchemaBytes);
            if (!CommandSchemaInventory.TryParseCapture(CommandSchemaInventory.DecodeUtf8(bytes), out var capture, out _) || capture is null)
            {
                await error.WriteLineAsync("Capture file is invalid.");
                return 2;
            }
            captures.Add(capture);
        }

        IReadOnlyList<CommandSchemaCorrection> corrections = Array.Empty<CommandSchemaCorrection>();
        if (correctionsPath is not null)
        {
            if (!Path.IsPathFullyQualified(correctionsPath))
                return 2;
            var bytes = await CommandSchemaInventory.ReadBoundedFileAsync(
                correctionsPath, CommandSchemaInventory.MaximumSchemaBytes);
            if (!CommandSchemaInventory.TryParseCorrections(CommandSchemaInventory.DecodeUtf8(bytes), out var parsedCorrections))
            {
                await error.WriteLineAsync("Correction file is invalid.");
                return 2;
            }
            corrections = parsedCorrections;
        }

        if (!CommandSchemaInventory.TryCreate(captures, corrections, out var schema, out var createError) || schema is null)
        {
            await error.WriteLineAsync("Schema creation failed: " + createError.ToString().ToLowerInvariant() + ".");
            return 2;
        }
        await CommandSchemaInventory.SaveNewAsync(outputPath, schema);
        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            schemaVersion = schema.SchemaVersion,
            trust = schema.Trust,
            commandCount = schema.Commands.Count,
            needsReview = schema.Commands.Any(command => command.NeedsReview),
            outputPath = Path.GetFullPath(outputPath)
        }, JsonOptions));
        return 0;
    }

    private static async Task<int> CheckAsync(
        string schemaPath,
        string executablePath,
        string? versionCapturePath,
        TextWriter output,
        TextWriter error)
    {
        if (!Path.IsPathFullyQualified(schemaPath) || !Path.IsPathFullyQualified(executablePath))
            return 2;
        var schema = await CommandSchemaInventory.ReadAsync(schemaPath);
        return await CheckAsync(schema, executablePath, versionCapturePath, output, error);
    }

    private static async Task<int> CheckAsync(
        CommandSchemaDocument schema,
        string executablePath,
        string? versionCapturePath,
        TextWriter output,
        TextWriter error)
    {
        if (!Path.IsPathFullyQualified(executablePath)) return 2;
        var current = await CommandExecutableDiscovery.InspectAsync(executablePath);
        string? currentVersion = null;
        if (versionCapturePath is not null)
        {
            if (!Path.IsPathFullyQualified(versionCapturePath))
                return 2;
            var bytes = await CommandSchemaInventory.ReadBoundedFileAsync(
                versionCapturePath, CommandSchemaInventory.MaximumSchemaBytes);
            if (!CommandSchemaInventory.TryParseCapture(CommandSchemaInventory.DecodeUtf8(bytes), out var capture, out _) ||
                capture is null || capture.Kind != "version")
            {
                await error.WriteLineAsync("Version capture is invalid.");
                return 2;
            }
            if (current is not null &&
                (!string.Equals(current.ExecutablePath, capture.Executable.ExecutablePath,
                     OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                 !string.Equals(current.Sha256, capture.Executable.Sha256, StringComparison.OrdinalIgnoreCase)))
            {
                await error.WriteLineAsync("Version capture identity does not match the current executable.");
                return 2;
            }
            currentVersion = capture.VersionText!.Trim();
        }
        var staleness = CommandSchemaInventory.CheckStaleness(schema, current, currentVersion);
        await output.WriteLineAsync(JsonSerializer.Serialize(staleness, JsonOptions));
        return 0;
    }
}
