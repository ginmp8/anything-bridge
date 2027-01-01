using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class CommandSchemaInventoryTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        var testHostPath = Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "AnythingBridge.Tests.exe" : "AnythingBridge.Tests");
        if (OperatingSystem.IsLinux() &&
            RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            check(File.Exists(testHostPath) && await CommandExecutableDiscovery.InspectAsync(testHostPath) is null,
                "Linux command detection fails closed without a supported native identity check");
            Console.WriteLine("Command-schema executable checks skipped: Linux native identity is unavailable on this architecture.");
            return;
        }

        if (OperatingSystem.IsLinux() && !LinuxRegularFile.TryGetIdentity(testHostPath, out _))
        {
            check(File.Exists(testHostPath) && await CommandExecutableDiscovery.InspectAsync(testHostPath) is null,
                "command detection fails closed when Linux statx support is unavailable");
            Console.WriteLine("Command-schema executable checks skipped: required Linux statx support is unavailable.");
            return;
        }

        check(File.Exists(testHostPath), "native test fixture executable is available");
        var testHost = await CommandExecutableDiscovery.InspectAsync(testHostPath);
        check(testHost is not null, "native test fixture receives a bounded executable identity");
        if (testHost is null)
            return;

        var explicitOutput = new StringWriter();
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "detect", "--executable", testHost.ExecutablePath],
                  explicitOutput, TextWriter.Null) == 0 &&
              explicitOutput.ToString().Contains("inventory-only", StringComparison.Ordinal) &&
              explicitOutput.ToString().Contains(testHost.Sha256, StringComparison.Ordinal) &&
              !explicitOutput.ToString().Contains("Usage:", StringComparison.Ordinal),
            "explicit detection returns identity without launching the executable");

        var directory = Path.GetDirectoryName(testHost.ExecutablePath)!;
        var name = OperatingSystem.IsWindows()
            ? Path.GetFileNameWithoutExtension(testHost.ExecutablePath)
            : Path.GetFileName(testHost.ExecutablePath);
        var deniedPath = new StringWriter();
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "detect", "--name", name,
                      "--approved-path-entry", directory], deniedPath, TextWriter.Null) == 2,
            "PATH candidates require explicit operator approval");
        var approvedPath = new StringWriter();
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "detect", "--name", name,
                      "--approved-path-entry", directory, "--approve-path-candidates"],
                  approvedPath, TextWriter.Null) == 0 &&
              approvedPath.ToString().Contains("approved-path-entry", StringComparison.Ordinal),
            "approved PATH entry is passively fingerprinted");

        var consentDenied = false;
        try
        {
            await CommandSchemaCaptureRunner.CaptureHelpAsync(
                testHost.ExecutablePath, testHost.Sha256, ["--help"], operatorApproved: false);
        }
        catch (CommandSchemaInspectionException exception)
        {
            consentDenied = exception.Code == "inspection-consent-required";
        }
        check(consentDenied, "help inspection requires explicit code execution consent");

        var wrongPin = new string(testHost.Sha256[0] == '0' ? '1' : '0', 64);
        var pinDenied = false;
        try
        {
            await CommandSchemaCaptureRunner.CaptureHelpAsync(
                testHost.ExecutablePath, wrongPin, ["--help"], operatorApproved: true);
        }
        catch (CommandSchemaInspectionException exception)
        {
            pinDenied = exception.Code == "executable-pin-mismatch";
        }
        check(pinDenied, "inspection rejects an executable whose current identity misses the pin");

        var unsafeArgumentsDenied = false;
        try
        {
            await CommandSchemaCaptureRunner.CaptureHelpAsync(
                testHost.ExecutablePath, testHost.Sha256, ["report;touch-marker", "--help"], operatorApproved: true);
        }
        catch (CommandSchemaInspectionException exception)
        {
            unsafeArgumentsDenied = exception.Code == "inspection-arguments-invalid";
        }
        check(unsafeArgumentsDenied, "inspection rejects unsafe command path arguments before launch");

        var deniedCapturePath = Path.Combine(root, "capture-without-consent.json");
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "capture-help", testHost.ExecutablePath, testHost.Sha256,
                      deniedCapturePath, "--", "--help"], TextWriter.Null, TextWriter.Null) == 2 &&
              !File.Exists(deniedCapturePath),
            "CLI refuses live help capture without its explicit consent token");
        var cliCapturePath = Path.Combine(root, "cli-help-capture.json");
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "capture-help", testHost.ExecutablePath, testHost.Sha256,
                      cliCapturePath, "--confirm-code-execution", "--", "report", "--help"],
                  TextWriter.Null, TextWriter.Null) == 0 && File.Exists(cliCapturePath) &&
              CommandSchemaInventory.TryParseCapture(await File.ReadAllTextAsync(cliCapturePath), out var cliCapture, out _) &&
              cliCapture?.CommandPath.SequenceEqual(["report"]) == true,
            "CLI writes a bounded help capture to an explicit new file after consent");

        var rootHelp = await CommandSchemaCaptureRunner.CaptureHelpAsync(
            testHost.ExecutablePath, testHost.Sha256, ["--help"], operatorApproved: true);
        var nestedHelp = await CommandSchemaCaptureRunner.CaptureHelpAsync(
            testHost.ExecutablePath, testHost.Sha256, ["report", "--help"], operatorApproved: true);
        var stderrHelp = await CommandSchemaCaptureRunner.CaptureHelpAsync(
            testHost.ExecutablePath, testHost.Sha256, ["stderr", "--help"], operatorApproved: true);
        var version = await CommandSchemaCaptureRunner.CaptureVersionAsync(
            testHost.ExecutablePath, testHost.Sha256, operatorApproved: true);
        check(rootHelp.Source == "approved-local-inspection" && rootHelp.CommandPath.Count == 0 &&
              nestedHelp.CommandPath.SequenceEqual(["report"]) && version.VersionText == "1.2.3",
            "consented help and fixed version captures record exact argv and identity");
        check(stderrHelp.HelpText == "Usage: AnythingBridge.Tests stderr",
            "inspection retains help written to stderr when stdout is empty");
        check(rootHelp.HelpText!.Contains("Temporary home: " + Path.GetTempPath(), StringComparison.Ordinal) &&
              rootHelp.HelpText.Contains("Temporary XDG data: " + Path.GetTempPath(), StringComparison.Ordinal),
            "inspection receives temporary HOME and XDG directories");
        var activeDotnetRoot = Path.GetFullPath(Path.Combine(
            System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        check(rootHelp.HelpText.Contains("Dotnet root: " + activeDotnetRoot, StringComparison.Ordinal),
            "inspection locates its active runtime without inheriting ambient DOTNET_ROOT");
        check(new[] { rootHelp, nestedHelp, version }.All(capture =>
                  CommandSchemaInventory.TryParseCapture(JsonSerializer.Serialize(capture, JsonOptions), out _, out _)),
            "bounded process captures satisfy the strict capture contract");
        var rootHelpParses = CommandSchemaInventory.TryCreate([rootHelp], [], out _, out var rootHelpError);
        var nestedHelpParses = CommandSchemaInventory.TryCreate([nestedHelp], [], out _, out var nestedHelpError);
        check(rootHelpParses && nestedHelpParses,
            $"root and nested captures parse independently ({rootHelpError}, {nestedHelpError})");

        var outputLimitRejected = false;
        try
        {
            await CommandSchemaCaptureRunner.CaptureHelpAsync(
                testHost.ExecutablePath, testHost.Sha256, ["overflow", "--help"], operatorApproved: true);
        }
        catch (CommandSchemaInspectionException exception)
        {
            outputLimitRejected = exception.Code == "inspection-output-limit-exceeded";
        }
        check(outputLimitRejected, "inspection kills a process that exceeds the output limit");

        var cancelled = false;
        using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
        {
            try
            {
                await CommandSchemaCaptureRunner.CaptureHelpAsync(
                    testHost.ExecutablePath, testHost.Sha256, ["slow", "--help"],
                    operatorApproved: true, cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
        }
        check(cancelled, "inspection deadline cancels and cleans up the child process");

        var correction = new CommandSchemaCorrection(["report"], "flag", "--format", "enum",
            "The captured help uses MODE to mean one of the documented output choices.");
        var uncorrectedCreated = CommandSchemaInventory.TryCreate([rootHelp, nestedHelp, version], [],
            out var uncorrected, out var uncorrectedError);
        check(uncorrectedCreated && uncorrected is not null &&
              uncorrected.Commands.Single(item => item.CommandPath.SequenceEqual(["report"])).NeedsReview,
            $"unknown help field types remain marked for review ({uncorrectedCreated}, {uncorrectedError})");
        check(CommandSchemaInventory.TryCreate([rootHelp, nestedHelp, version], [correction],
                  out var schema, out var createError) && schema is not null && createError == CommandSchemaInventoryError.None,
            "manual schema correction resolves a field type ambiguity");
        if (schema is null)
            return;

        var report = schema.Commands.Single(item => item.CommandPath.SequenceEqual(["report"]));
        check(schema.SchemaVersion == 1 && schema.Trust == "inventory-only" &&
              !schema.Authorization && !schema.ExecutionEligible && schema.ObservedVersion == "1.2.3" &&
              report.Flags.Single(item => item.Name == "--format").Type == "enum" &&
              report.Flags.Single(item => item.Name == "--format").Source == "manual-correction" &&
              report.Flags.Single(item => item.Name == "--help").Aliases!.SequenceEqual(["-?", "-h"]),
            "schema stores typed nested fields, manual correction provenance, and inventory-only trust");

        var schemaPath = Path.Combine(root, "sample-command-schema.json");
        await CommandSchemaInventory.SaveNewAsync(schemaPath, schema);
        var loaded = await CommandSchemaInventory.ReadAsync(schemaPath);
        check(CommandSchemaInventory.ToJson(loaded) == CommandSchemaInventory.ToJson(schema),
            "versioned command schema persists and reloads with strict identity");
        var oldComparePath = Path.Combine(root, "compare-old.json");
        var newComparePath = Path.Combine(root, "compare-new.json");
        await CommandSchemaInventory.SaveNewAsync(oldComparePath, schema);
        var newIdentity = schema.Executable with { ExecutablePath = schema.Executable.ExecutablePath + ".next" };
        var rootText = rootHelp.HelpText!.Replace("  report  Render a report", "  report  Render a report\n  status  Show status", StringComparison.Ordinal);
        var newRootHelp = rootHelp with { Executable = newIdentity, HelpText = rootText };
        var newNestedHelp = nestedHelp with { Executable = newIdentity,
            HelpText = nestedHelp.HelpText!.Replace("Usage: AnythingBridge.Tests report <format>",
                "Usage: AnythingBridge.Tests report [<format>] [<output>]", StringComparison.Ordinal)
                .Replace("Options:", "Commands:\n  export  Export report\n\nOptions:", StringComparison.Ordinal) };
        var statusHelp = rootHelp with { Executable = newIdentity, CommandPath = ["status"],
            Arguments = ["status", "--help"],
            HelpText = "Usage: AnythingBridge.Tests status\n\nOptions:\n  --quiet  Suppress output" };
        var newVersion = version with { Executable = newIdentity, VersionText = "2.0.0" };
        var newCorrection = correction with { Type = "date" };
        check(CommandSchemaInventory.TryCreate([newRootHelp, newNestedHelp, statusHelp, newVersion], [newCorrection],
                  out var compareNew, out _) && compareNew is not null,
            "synthetic changed schema validates through the standard schema builder");
        if (compareNew is null)
            return;
        compareNew = compareNew with
        {
            Commands = compareNew.Commands.Select(command => command.CommandPath.SequenceEqual(["report"])
                ? command with
                {
                    Arguments = command.Arguments.Reverse().ToArray(),
                    NeedsReview = true,
                    ReviewReasons = ["fixture-review"],
                    Flags = command.Flags.Select(field => field.Name switch
                    {
                        "--format" => field with { Required = true },
                        "--help" => field with { Aliases = ["-?", "-x"], ShortName = "-x" },
                        _ => field
                    }).ToArray()
                }
                : command).ToArray()
        };
        await CommandSchemaInventory.SaveNewAsync(newComparePath, compareNew);
        var oldCompareBytes = await File.ReadAllBytesAsync(oldComparePath);
        var newCompareBytes = await File.ReadAllBytesAsync(newComparePath);
        var compareOutput = new StringWriter();
        check(await BridgeCommand.RunAsync(["command-schema", "compare", oldComparePath, newComparePath],
                  compareOutput, TextWriter.Null) == 0,
            "schema comparison reads two inert validated documents");
        using (var compareJson = JsonDocument.Parse(compareOutput.ToString()))
        {
            var comparison = compareJson.RootElement;
            check(comparison.GetProperty("addedCommands").GetArrayLength() == 1 &&
                  comparison.GetProperty("removedCommands").GetArrayLength() == 0 &&
                  comparison.GetProperty("changedCommands").GetArrayLength() == 2 &&
                  comparison.GetProperty("executableIdentityChanged").GetBoolean() &&
                  comparison.GetProperty("observedVersionChanged").GetBoolean() &&
                  !compareOutput.ToString().Contains(schema.Executable.ExecutablePath, StringComparison.Ordinal),
                "comparison reports sorted command deltas and identity drift without private paths");
            var changes = comparison.GetProperty("changedCommands").EnumerateArray()
                .Single(command => command.GetProperty("path").GetArrayLength() == 1 &&
                    command.GetProperty("path")[0].GetString() == "report").GetProperty("changes");
            check(changes.EnumerateArray().Any(change => change.GetProperty("kind").GetString() == "argument-added") &&
                  changes.EnumerateArray().Any(change => change.GetProperty("kind").GetString() == "flag-requiredness-changed") &&
                  changes.EnumerateArray().Any(change => change.GetProperty("kind").GetString() == "flag-type-changed") &&
                  changes.EnumerateArray().Any(change => change.GetProperty("kind").GetString() == "subcommand-added") &&
                  changes.EnumerateArray().Any(change => change.GetProperty("kind").GetString() == "argument-position-changed" &&
                      change.GetProperty("name").GetString() == "format" && change.GetProperty("oldValue").GetString() == "1" &&
                      change.GetProperty("newValue").GetString() == "2") &&
                  changes.EnumerateArray().Any(change => change.GetProperty("kind").GetString() == "flag-alias-added" &&
                      change.GetProperty("newValue").GetString() == "-x") &&
                  changes.EnumerateArray().Any(change => change.GetProperty("kind").GetString() == "flag-alias-removed" &&
                      change.GetProperty("oldValue").GetString() == "-h") &&
                  changes.EnumerateArray().Any(change => change.GetProperty("kind").GetString() == "flag-short-name-changed" &&
                      change.GetProperty("oldValue").GetString() == "-?" && change.GetProperty("newValue").GetString() == "-x") &&
                  changes.EnumerateArray().Any(change => change.GetProperty("kind").GetString() == "needs-review-changed" &&
                      change.GetProperty("oldValue").GetBoolean() == false && change.GetProperty("newValue").GetBoolean()) &&
                  !compareOutput.ToString().Contains("fixture-review", StringComparison.Ordinal) &&
                  !compareOutput.ToString().Contains("Render a report", StringComparison.Ordinal),
                "comparison exposes argument, option, review-state, and subcommand deltas without free text");
        }
        var oldCompareAfter = await File.ReadAllBytesAsync(oldComparePath);
        var newCompareAfter = await File.ReadAllBytesAsync(newComparePath);
        check(oldCompareBytes.SequenceEqual(oldCompareAfter) && newCompareBytes.SequenceEqual(newCompareAfter),
            "comparison leaves both schema files byte-for-byte unchanged");
        check(await BridgeCommand.RunAsync(["command-schema", "compare", oldComparePath], TextWriter.Null, TextWriter.Null) == 2 &&
              await BridgeCommand.RunAsync(["command-schema", "compare", "relative-old.json", newComparePath], TextWriter.Null, TextWriter.Null) != 0,
            "comparison rejects wrong arity and relative schema inputs");
        var invalidComparePath = Path.Combine(root, "invalid-compare-schema.json");
        await File.WriteAllTextAsync(invalidComparePath, "{\"schemaVersion\":99}");
        var invalidCompareOutput = new StringWriter();
        var invalidCompareError = new StringWriter();
        check(await BridgeCommand.RunAsync(["command-schema", "compare", invalidComparePath, newComparePath],
                  invalidCompareOutput, invalidCompareError) == 1 && invalidCompareOutput.ToString().Length == 0 &&
              invalidCompareError.ToString().Contains("Command schema operation failed.", StringComparison.Ordinal),
            "invalid comparison schema follows the existing normal schema error path");
        var commandSchemaHelp = new StringWriter();
        check(await BridgeCommand.RunAsync(["command-schema", "--help"], commandSchemaHelp, TextWriter.Null) == 0 &&
              commandSchemaHelp.ToString().Contains("command-schema compare", StringComparison.Ordinal),
            "command schema help includes compare");
        var coverageCandidates = new[] { ("complete", schema, true, true, 0, 0),
            ("root-only", CreateCoverageSchema([rootHelp]), true, false, 1, 0),
            ("nested-only", CreateCoverageSchema([nestedHelp]), false, false, 0, 1) };
        CommandSchemaDocument CreateCoverageSchema(CommandSchemaCapture[] captures)
        {
            if (!CommandSchemaInventory.TryCreate(captures, [], out var candidate, out _) || candidate is null)
                throw new InvalidOperationException("Cannot create coverage fixture.");
            return candidate;
        }
        foreach (var (fixtureName, candidate, rootPresent, complete, missingChildren, missingParents) in coverageCandidates)
        {
            var input = Path.Combine(root, "coverage-" + fixtureName + ".json");
            await CommandSchemaInventory.SaveNewAsync(input, candidate);
            var original = await File.ReadAllBytesAsync(input);
            var output = new StringWriter();
            check(await BridgeCommand.RunAsync(["command-schema", "coverage", input], output, TextWriter.Null) == 0,
                "CLI projects declared schema coverage without launching or changing input: " + fixtureName);
            using var json = JsonDocument.Parse(output.ToString()); var result = json.RootElement;
            var afterCoverage = await File.ReadAllBytesAsync(input);
            check(result.GetProperty("rootCapturePresent").GetBoolean() == rootPresent &&
                result.GetProperty("declaredCoverageComplete").GetBoolean() == complete &&
                result.GetProperty("missingDeclaredChildren").GetArrayLength() == missingChildren &&
                result.GetProperty("missingParents").GetArrayLength() == missingParents &&
                result.GetProperty("reviewRequiredPaths").GetArrayLength() > 0 &&
                !result.GetProperty("authorization").GetBoolean() && !result.GetProperty("executionEligible").GetBoolean() &&
                original.SequenceEqual(afterCoverage),
                "coverage distinguishes capture gaps from review and retains inventory-only trust: " + fixtureName);
        }
        check(await BridgeCommand.RunAsync(["command-schema", "coverage", schemaPath, "--confirm"], TextWriter.Null, TextWriter.Null) == 2 &&
              await BridgeCommand.RunAsync(["command-schema", "coverage", "relative.json"], TextWriter.Null, TextWriter.Null) != 0,
            "coverage rejects extra arguments and relative paths");
        if (OperatingSystem.IsLinux())
        {
            var linkedSchema = Path.Combine(root, "linked-command-schema.json");
            File.CreateSymbolicLink(linkedSchema, schemaPath);
            async Task<bool> Accepted(string path)
            {
                try { return (await CommandSchemaInventory.ReadAsync(path)).SchemaVersion == 1; }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
            }
            check(!await Accepted(linkedSchema), "schema document refuses final symbolic link to valid input");
            var fifo = Path.Combine(root, "inert-command-schema.fifo");
            using (var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/mkfifo")
            { UseShellExecute = false, ArgumentList = { fifo } })!)
            {
                await process.WaitForExitAsync();
                check(process.ExitCode == 0, "inert schema FIFO created");
            }
            check(!await Task.Run(() => Accepted(fifo)).WaitAsync(TimeSpan.FromSeconds(3)),
                "schema input refuses FIFO without waiting for a writer");
            check(File.Exists(schemaPath) && new FileInfo(linkedSchema).LinkTarget is not null,
                "rejected schema inputs leave original data and link intact");
        }
        if (OperatingSystem.IsWindows())
        {
            // Reject lexical device and UNC paths before any attempt at opening them.
            foreach (var candidate in new[] { @"\\.\pipe\anything-bridge-inert-schema-fixture", @"\\invalid-host\never-read\schema.json" })
            {
                var output = new StringWriter();
                check(await BridgeCommand.RunAsync(["command-schema", "coverage", candidate], output, TextWriter.Null) == 1 &&
                    output.ToString().Length == 0, "Windows schema input refuses device/UNC paths before filesystem access");
            }
            var link = Path.Combine(root, "windows-linked-command-schema.json");
            var linkCreated = false;
            try { File.CreateSymbolicLink(link, schemaPath); linkCreated = true; }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or NotSupportedException)
            { Console.WriteLine("Windows schema final-link check skipped: link creation unavailable."); }
            if (linkCreated)
            {
                try
                {
                    check(await BridgeCommand.RunAsync(["command-schema", "coverage", link], TextWriter.Null, TextWriter.Null) == 1,
                        "Windows schema input refuses final reparse link to valid data");
                    check(File.Exists(schemaPath) && new FileInfo(link).LinkTarget is not null,
                        "Windows schema link refusal preserves valid original data and link");
                }
                finally { File.Delete(link); }
            }
        }
        var overwriteRejected = false;
        try { await CommandSchemaInventory.SaveNewAsync(schemaPath, schema); }
        catch (IOException) { overwriteRejected = true; }
        check(overwriteRejected, "schema persistence never overwrites an existing file");

        var registryPath = Path.Combine(root, "reviewed-command-schemas.json");
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "registry", "register", registryPath, "dotnet-sln", schemaPath, "--reviewed"],
                  TextWriter.Null, TextWriter.Null) == 0,
            "registry requires an explicit reviewed registration at the caller-selected path");
        var unchangedRegistry = await File.ReadAllBytesAsync(registryPath);
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "registry", "register", registryPath, "not-reviewed", schemaPath],
                  TextWriter.Null, TextWriter.Null) == 2 &&
              await BridgeCommand.RunAsync(
                  ["command-schema", "registry", "update", registryPath, "dotnet-sln", schemaPath],
                  TextWriter.Null, TextWriter.Null) == 2 &&
              await BridgeCommand.RunAsync(
                  ["command-schema", "registry", "unregister", registryPath, "dotnet-sln"],
                  TextWriter.Null, TextWriter.Null) == 2 &&
              Enumerable.SequenceEqual(unchangedRegistry, await File.ReadAllBytesAsync(registryPath)),
            "unconfirmed mutation commands cannot change the reviewed registry");
        var foreignRegistry = Path.Combine(root, "foreign-registry.json");
        await File.WriteAllTextAsync(foreignRegistry, "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[]}");
        var foreignRegistryBytes = await File.ReadAllBytesAsync(foreignRegistry);
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "registry", "register", foreignRegistry, "dotnet-sln", schemaPath, "--reviewed"],
                  TextWriter.Null, TextWriter.Null) != 0 &&
              Enumerable.SequenceEqual(foreignRegistryBytes, await File.ReadAllBytesAsync(foreignRegistry)),
            "reviewed schema registration refuses and preserves another registry format");
        var registryList = new StringWriter();
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "registry", "list", registryPath], registryList, TextWriter.Null) == 0 &&
              registryList.ToString().Contains("dotnet-sln", StringComparison.Ordinal) &&
              registryList.ToString().Contains("inventory-only", StringComparison.Ordinal),
            "registry lists durable versioned reviewed schema records");
        var registeredRecord = await CommandSchemaRegistry.InspectAsync(registryPath, "dotnet-sln");
        check(registeredRecord.Schema.Executable == schema.Executable &&
              CommandSchemaInventory.ToJson(registeredRecord.Schema) == CommandSchemaInventory.ToJson(schema) &&
              registeredRecord.RegisteredAtUtc == registeredRecord.ReviewedAtUtc,
            "registry round-trip preserves reviewed schema identity and capture provenance");
        var duplicateRegistryId = await BridgeCommand.RunAsync(
            ["command-schema", "registry", "register", registryPath, "dotnet-sln", schemaPath, "--reviewed"],
            TextWriter.Null, TextWriter.Null);
        var invalidRegistryId = await BridgeCommand.RunAsync(
            ["command-schema", "registry", "register", registryPath, "../dotnet", schemaPath, "--reviewed"],
            TextWriter.Null, TextWriter.Null);
        check(duplicateRegistryId != 0 && invalidRegistryId != 0,
            "registry rejects duplicate and unsafe stable IDs");
        var registryInspect = new StringWriter();
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "registry", "inspect", registryPath, "dotnet-sln"],
                  registryInspect, TextWriter.Null) == 0 &&
              registryInspect.ToString().Contains("approved-local-inspection", StringComparison.Ordinal),
            "registry inspection preserves schema provenance without executing it");
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "registry", "update", registryPath, "dotnet-sln", schemaPath, "--reviewed"],
                  TextWriter.Null, TextWriter.Null) == 0,
            "registry requires an explicit reviewed update");
        var concurrentPath = Path.Combine(root, "concurrent-command-schemas.json");
        var concurrentRegistrations = await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
            BridgeCommand.RunAsync(
                ["command-schema", "registry", "register", concurrentPath, "schema-" + index, schemaPath, "--reviewed"],
                TextWriter.Null, TextWriter.Null)));
        var concurrentList = await CommandSchemaRegistry.ListAsync(concurrentPath);
        check(concurrentRegistrations.All(code => code == 0) && concurrentList.Count == 8 &&
              !Directory.EnumerateFiles(root, "concurrent-command-schemas.json.stage-*").Any(),
            "concurrent registry writes preserve all records and leave no partial stage files");
        var malformedRegistryPath = Path.Combine(root, "malformed-schema.json");
        await File.WriteAllTextAsync(malformedRegistryPath, "{\"schemaVersion\":1,\"trust\":\"trusted\"}");
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "registry", "register", registryPath, "bad-schema", malformedRegistryPath, "--reviewed"],
                  TextWriter.Null, TextWriter.Null) != 0,
            "registry rejects malformed or unauthorized schema documents");
        var surrogateRegistryPath = Path.Combine(root, "surrogate-property-schemas.json");
        await File.WriteAllTextAsync(surrogateRegistryPath,
            "{\"\\uD800\":true,\"registryVersion\":1,\"trust\":\"inventory-only\",\"schemas\":[]}",
            new UTF8Encoding(false));
        var surrogateRegistryRejected = false;
        try { _ = await CommandSchemaRegistry.ListAsync(surrogateRegistryPath); }
        catch (JsonException) { surrogateRegistryRejected = true; }
        check(surrogateRegistryRejected,
            "command schema registry rejects lone-surrogate property name as JsonException");
        var validIdRegistryPath = Path.Combine(root, "valid-id-schemas.json");
        await CommandSchemaRegistry.RegisterAsync(validIdRegistryPath, "valid-record", schema);
        var validRegistryRecord = (await CommandSchemaRegistry.ListAsync(validIdRegistryPath)).Single();
        check(validRegistryRecord.Id == "valid-record" &&
              validRegistryRecord.RegisteredAtUtc != default &&
              validRegistryRecord.RegisteredAtUtc.Offset == TimeSpan.Zero &&
              validRegistryRecord.UpdatedAtUtc.Offset == TimeSpan.Zero &&
              validRegistryRecord.ReviewedAtUtc.Offset == TimeSpan.Zero &&
              validRegistryRecord.Schema is not null,
            "command schema registry positive-control fixture has valid ID, UTC timestamps, and non-null schema");
        var validRegistryText = await File.ReadAllTextAsync(validIdRegistryPath);
        var invalidIdRegistryText = validRegistryText.Replace(
            "\"id\": \"valid-record\"", "\"id\": \"../bad\"", StringComparison.Ordinal);
        check(invalidIdRegistryText != validRegistryText,
            "invalid-ID registry fixture changes only the record ID from the valid positive control");
        var invalidIdRegistryPath = Path.Combine(root, "invalid-id-schemas.json");
        await File.WriteAllTextAsync(invalidIdRegistryPath, invalidIdRegistryText, new UTF8Encoding(false));
        var invalidIdRegistryBytes = await File.ReadAllBytesAsync(invalidIdRegistryPath);
        var invalidIdRegistryRejected = false;
        try { _ = await CommandSchemaRegistry.ListAsync(invalidIdRegistryPath); }
        catch (JsonException) { invalidIdRegistryRejected = true; }
        var invalidIdRegistryMutationRejected = false;
        try { await CommandSchemaRegistry.RegisterAsync(invalidIdRegistryPath, "another-record", schema); }
        catch (JsonException) { invalidIdRegistryMutationRejected = true; }
        check(invalidIdRegistryRejected && invalidIdRegistryMutationRejected &&
              (await File.ReadAllBytesAsync(invalidIdRegistryPath)).SequenceEqual(invalidIdRegistryBytes),
            "command schema registry rejects otherwise-valid persisted record with invalid ID as JsonException without mutation");

        var rootCapturePath = Path.Combine(root, "root-help-capture.json");
        var versionCapturePath = Path.Combine(root, "version-capture.json");
        var correctionsPath = Path.Combine(root, "manual-corrections.json");
        var cliSchemaPath = Path.Combine(root, "cli-command-schema.json");
        await CommandSchemaInventory.SaveCaptureNewAsync(rootCapturePath, rootHelp);
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "capture-version", testHost.ExecutablePath, testHost.Sha256,
                      versionCapturePath, "--confirm-code-execution"], TextWriter.Null, TextWriter.Null) == 0,
            "CLI captures only the fixed version probe after consent");
        await File.WriteAllTextAsync(correctionsPath, JsonSerializer.Serialize(new[] { correction }, JsonOptions));
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "create", cliSchemaPath, rootCapturePath, cliCapturePath,
                      versionCapturePath, "--corrections", correctionsPath], TextWriter.Null, TextWriter.Null) == 0 &&
              File.Exists(cliSchemaPath),
            "CLI creates a persisted schema from captures and explicit corrections");
        var cliCheckOutput = new StringWriter();
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "check", cliSchemaPath, testHost.ExecutablePath, versionCapturePath],
                  cliCheckOutput, TextWriter.Null) == 0 && cliCheckOutput.ToString().Contains("\"status\": \"current\"", StringComparison.Ordinal),
            "CLI passively checks current executable identity and captured version");
        var registryCheckOutput = new StringWriter();
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "registry", "check", registryPath, "dotnet-sln", testHost.ExecutablePath, versionCapturePath],
                  registryCheckOutput, TextWriter.Null) == 0 &&
              registryCheckOutput.ToString().Contains("current", StringComparison.Ordinal),
            $"registry stale check reuses passive executable identity and version checks (output: {registryCheckOutput})");
        check(await BridgeCommand.RunAsync(
                  ["command-schema", "registry", "unregister", registryPath, "dotnet-sln", "--confirm"],
                  TextWriter.Null, TextWriter.Null) == 0,
            "registry removal requires explicit confirmation");
        check(CommandSchemaInventory.CheckStaleness(schema, testHost, "1.2.4") is
                  { IsStale: true, Status: "version-changed" } &&
              CommandSchemaInventory.CheckStaleness(schema,
                  new CommandExecutableIdentity(testHost.ExecutablePath, wrongPin), "1.2.3") is
                  { IsStale: true, Status: "executable-identity-changed" },
            "schema independently detects version drift and executable identity drift");
        check(CommandSchemaInventory.TryParseDocument(CommandSchemaInventory.ToJson(schema), out var parsed, out _) &&
              parsed?.SchemaVersion == 1 &&
              !CommandSchemaInventory.TryParseDocument(CommandSchemaInventory.ToJson(schema)
                  .Replace("\"schemaVersion\": 1,", "\"schemaVersion\": 1,\n  \"unknown\": true,", StringComparison.Ordinal),
                  out _, out _),
            "schema import accepts its version and rejects unknown fields");
        check(!CommandSchemaInventory.TryParseDocument(CommandSchemaInventory.ToJson(schema)
                .Replace("\"source\": \"manual-correction\"", "\"source\": \"help\"", StringComparison.Ordinal),
                out _, out _),
            "schema import requires manual correction provenance to match its corrected field");

        var duplicateHelp = rootHelp with
        {
            HelpText = "Usage: AnythingBridge.Tests\n\nOptions:\n  --same  First option\n  --same  Duplicate option"
        };
        check(!CommandSchemaInventory.TryCreate([duplicateHelp], [], out _, out var duplicateError) &&
              duplicateError == CommandSchemaInventoryError.AmbiguousFlag,
            "ambiguous duplicate help fields are rejected");
        var aliasCollisionHelp = rootHelp with
        {
            HelpText = "Usage: AnythingBridge.Tests\n\nOptions:\n  -x, --first  First option\n  -x, --second  Second option"
        };
        check(!CommandSchemaInventory.TryCreate([aliasCollisionHelp], [], out _, out var aliasCollisionError) &&
              aliasCollisionError == CommandSchemaInventoryError.AmbiguousFlag,
            "ambiguous option aliases are rejected");
        var shortOnlyHelp = rootHelp with
        {
            HelpText = "Usage: AnythingBridge.Tests\n\nOptions:\n  -v  Verbose output"
        };
        check(CommandSchemaInventory.TryCreate([shortOnlyHelp], [], out var shortOnly, out _) &&
              shortOnly is not null &&
              CommandSchemaInventory.TryParseDocument(CommandSchemaInventory.ToJson(shortOnly), out _, out _),
            "short-only flags round-trip as valid schema fields");
        var repeatedAliasHelp = rootHelp with
        {
            HelpText = "Usage: AnythingBridge.Tests\n\nOptions:\n  --same, --same  Repeated primary alias"
        };
        check(!CommandSchemaInventory.TryCreate([repeatedAliasHelp], [], out _, out _),
            "repeated primary alias within one option is rejected");
        check(!CommandSchemaInventory.TryParseDocument(CommandSchemaInventory.ToJson(schema)
                .Replace("\"name\": \"--count\"", "\"name\": \"invalid;option\"", StringComparison.Ordinal),
                out _, out _),
            "schema import rejects invalid primary flag names");
        check(!CommandSchemaInventory.TryParseDocument(CommandSchemaInventory.ToJson(schema)
                .Replace("\"observedVersion\": \"1.2.3\"", "\"observedVersion\": \"9.9.9\"", StringComparison.Ordinal),
                out _, out _),
            "schema import binds the observed version to its provenance hash");
        var malformedHelp = rootHelp with { HelpText = "Output without a Usage line." };
        check(!CommandSchemaInventory.TryCreate([malformedHelp], [], out _, out var malformedError) &&
              malformedError == CommandSchemaInventoryError.MalformedHelp,
            "malformed help without usage is rejected");
        var serializedCapture = JsonSerializer.Serialize(rootHelp, JsonOptions);
        var duplicateCapture = serializedCapture.Insert(serializedCapture.IndexOf('{') + 1, "\"captureVersion\":1,");
        check(duplicateCapture != serializedCapture &&
              !CommandSchemaInventory.TryParseCapture(duplicateCapture, out _, out _) &&
              !CommandSchemaInventory.TryParseCapture(serializedCapture
                  .Replace("\"--help\"", "\"--help;touch marker\"", StringComparison.Ordinal), out _, out _),
            "duplicate-property or unsafe capture JSON is rejected");
        var nullFieldSchema = CommandSchemaInventory.ToJson(schema).Replace(
            "\"flags\": [", "\"flags\": [null,", StringComparison.Ordinal);
        check(!CommandSchemaInventory.TryParseDocument(nullFieldSchema, out _, out _),
            "schema import rejects null fields without throwing");

        static string InsertFirstObjectProperty(string json, string propertyJson) =>
            json.Insert(json.IndexOf('{') + 1, propertyJson);
        static bool RejectsWithoutThrowing(Func<string, bool> parse, string json)
        {
            try { return !parse(json); }
            catch (Exception) { return false; }
        }

        const string escapedSurrogateProperty = "\"\\uD800\":true,";
        const string literalSurrogateProperty = "\"\uD800\":true,";
        var literalSurrogateValue = "\uD800";
        var captureSourceJson = JsonSerializer.Serialize(rootHelp.Source, JsonOptions);
        var captureSurrogateEscapedValue = serializedCapture.Replace(captureSourceJson, "\"\\uD800\"", StringComparison.Ordinal);
        var captureSurrogateLiteralValue = serializedCapture.Replace(captureSourceJson, "\"" + literalSurrogateValue + "\"", StringComparison.Ordinal);
        var captureSurrogateEscapedName = InsertFirstObjectProperty(serializedCapture, escapedSurrogateProperty);
        var captureSurrogateLiteralName = InsertFirstObjectProperty(serializedCapture, literalSurrogateProperty);
        check(RejectsWithoutThrowing(c => CommandSchemaInventory.TryParseCapture(c, out _, out _), captureSurrogateEscapedValue) &&
              RejectsWithoutThrowing(c => CommandSchemaInventory.TryParseCapture(c, out _, out _), captureSurrogateLiteralValue) &&
              RejectsWithoutThrowing(c => CommandSchemaInventory.TryParseCapture(c, out _, out _), captureSurrogateEscapedName) &&
              RejectsWithoutThrowing(c => CommandSchemaInventory.TryParseCapture(c, out _, out _), captureSurrogateLiteralName),
            "capture parser rejects escaped or literal lone-surrogate values and property names without throwing");

        var correctionsJson = JsonSerializer.Serialize(new[] { correction }, JsonOptions);
        var rationaleJson = JsonSerializer.Serialize(correction.Rationale, JsonOptions);
        var correctionsSurrogateEscapedValue = correctionsJson.Replace(rationaleJson, "\"\\uD800\"", StringComparison.Ordinal);
        var correctionsSurrogateLiteralValue = correctionsJson.Replace(rationaleJson, "\"" + literalSurrogateValue + "\"", StringComparison.Ordinal);
        var correctionsSurrogateEscapedName = InsertFirstObjectProperty(correctionsJson, escapedSurrogateProperty);
        var correctionsSurrogateLiteralName = InsertFirstObjectProperty(correctionsJson, literalSurrogateProperty);
        check(RejectsWithoutThrowing(c => CommandSchemaInventory.TryParseCorrections(c, out _), correctionsSurrogateEscapedValue) &&
              RejectsWithoutThrowing(c => CommandSchemaInventory.TryParseCorrections(c, out _), correctionsSurrogateLiteralValue) &&
              RejectsWithoutThrowing(c => CommandSchemaInventory.TryParseCorrections(c, out _), correctionsSurrogateEscapedName) &&
              RejectsWithoutThrowing(c => CommandSchemaInventory.TryParseCorrections(c, out _), correctionsSurrogateLiteralName),
            "corrections parser rejects escaped or literal lone-surrogate values and property names without throwing");

        var schemaJson = CommandSchemaInventory.ToJson(schema);
        var trustJson = JsonSerializer.Serialize(schema.Trust, JsonOptions);
        var documentSurrogateEscapedValue = schemaJson.Replace(trustJson, "\"\\uD800\"", StringComparison.Ordinal);
        var documentSurrogateLiteralValue = schemaJson.Replace(trustJson, "\"" + literalSurrogateValue + "\"", StringComparison.Ordinal);
        var documentSurrogateEscapedName = InsertFirstObjectProperty(schemaJson, escapedSurrogateProperty);
        var documentSurrogateLiteralName = InsertFirstObjectProperty(schemaJson, literalSurrogateProperty);
        check(RejectsWithoutThrowing(c => CommandSchemaInventory.TryParseDocument(c, out _, out _), documentSurrogateEscapedValue) &&
              RejectsWithoutThrowing(c => CommandSchemaInventory.TryParseDocument(c, out _, out _), documentSurrogateLiteralValue) &&
              RejectsWithoutThrowing(c => CommandSchemaInventory.TryParseDocument(c, out _, out _), documentSurrogateEscapedName) &&
              RejectsWithoutThrowing(c => CommandSchemaInventory.TryParseDocument(c, out _, out _), documentSurrogateLiteralName),
            "document parser rejects escaped or literal lone-surrogate values and property names without throwing");
        var offlineIdentity = new CommandExecutableIdentity(
            Path.Combine(root, OperatingSystem.IsWindows() ? "offline-sample.exe" : "offline-sample"),
            new string('a', 64));
        var offlineHelp = new CommandSchemaCapture(1, "help", "offline-captured-help", offlineIdentity,
            DateTimeOffset.UtcNow.ToString("O"), ["--help"], [],
            "Usage: offline-sample [<input>]\n\nCommands:\n  report  Render a report", null);
        check(CommandSchemaInventory.TryCreate([offlineHelp], [], out var offlineSchema, out _) &&
              offlineSchema?.Commands.Single().Subcommands.SequenceEqual(["report"]) == true,
            "user-defined CLI schemas can be built from offline help without launching the named executable");

        await VerifyRealDotnetAsync(check, root);
    }

    private static async Task VerifyRealDotnetAsync(Action<bool, string> check, string root)
    {
        var runtimeRoot = Path.GetFullPath(Path.Combine(
            System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var dotnetPath = Path.Combine(runtimeRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var dotnet = await CommandExecutableDiscovery.InspectAsync(dotnetPath);
        check(dotnet is not null, "real installed dotnet host is pinned from the active runtime installation");
        if (dotnet is null)
            return;

        var version = await CommandSchemaCaptureRunner.CaptureVersionAsync(
            dotnet.ExecutablePath, dotnet.Sha256, operatorApproved: true);
        var slnHelp = await CommandSchemaCaptureRunner.CaptureHelpAsync(
            dotnet.ExecutablePath, dotnet.Sha256, ["sln", "--help"], operatorApproved: true);
        var addHelp = await CommandSchemaCaptureRunner.CaptureHelpAsync(
            dotnet.ExecutablePath, dotnet.Sha256, ["sln", "add", "--help"], operatorApproved: true);
        var created = CommandSchemaInventory.TryCreate([version, slnHelp, addHelp], [], out var schema, out var error);
        check(created && schema is not null && error == CommandSchemaInventoryError.None &&
              schema.Commands.Any(item => item.CommandPath.SequenceEqual(["sln"])) &&
              schema.Commands.Any(item => item.CommandPath.SequenceEqual(["sln", "add"])) &&
              schema.ObservedVersion is not null,
            $"real dotnet help captures discover nested solution commands offline ({created}, {error})");
        if (schema is not null)
        {
            var schemaPath = Path.Combine(root, "real-dotnet-schema.json");
            var registryPath = Path.Combine(root, "real-dotnet-reviewed-registry.json");
            await CommandSchemaInventory.SaveNewAsync(schemaPath, schema);
            var registered = await BridgeCommand.RunAsync(
                ["command-schema", "registry", "register", registryPath, "dotnet-sln", schemaPath, "--reviewed"],
                TextWriter.Null, TextWriter.Null);
            var checkOutput = new StringWriter();
            var checkedCode = await BridgeCommand.RunAsync(
                ["command-schema", "registry", "check", registryPath, "dotnet-sln", dotnet.ExecutablePath],
                checkOutput, TextWriter.Null);
            check(registered == 0 && checkedCode == 0 &&
                  checkOutput.ToString().Contains("version-unchecked", StringComparison.Ordinal) &&
                  (await CommandSchemaRegistry.InspectAsync(registryPath, "dotnet-sln")).Schema.ObservedVersion == schema.ObservedVersion,
                "real dotnet schema registers durably with identity, provenance, and passive stale status");
        }
    }
}
