using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class PortableInventoryManifestTests
{
    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        var root = HttpReceiptRecoveryTests.ResolvePhysicalPath(HttpReceiptRecoveryTests.CreatePrivateDirectory(
            Path.Combine(testRoot, "portable-inventory-" + Guid.NewGuid().ToString("N"))));
        var path = Path.Combine(root, "portable.json");
        var executable = Path.GetFullPath(Path.Combine(root, "tools", OperatingSystem.IsWindows() ? "gh.exe" : "gh"));
        var entry = new PortableInventoryEntry("gh-inventory", executable, new string('a', 64),
            [PortableCapability.GithubRepositoryMetadata, PortableCapability.GithubCliHelpInventory],
            ["policy:read-only"], "local-registration");

        await PortableInventoryManifest.RegisterAsync(path, entry);
        var exported = await PortableInventoryManifest.ExportAsync(path);
        var exportPath = Path.Combine(root, "export.json");
        await File.WriteAllTextAsync(exportPath, exported, new UTF8Encoding(false));
        var importedPath = Path.Combine(root, "imported.json");
        await PortableInventoryManifest.ImportAsync(importedPath, exportPath);
        var imported = (await PortableInventoryManifest.ListAsync(importedPath)).Single();
        check(imported.Id == entry.Id && imported.ExecutablePath == executable && imported.Sha256 == entry.Sha256 &&
              imported.Capabilities.SequenceEqual(entry.Capabilities) && imported.PolicyReferences.SequenceEqual(entry.PolicyReferences) &&
              imported.Source == "import", "v3 portable inventory roundtrip preserves closed descriptors and normalizes provenance");

        using (var document = JsonDocument.Parse(exported))
            check(document.RootElement.GetProperty("version").GetInt32() == 3 &&
                  document.RootElement.GetProperty("trust").GetString() == "inventory-only",
                "portable export declares v3 inventory-only trust");

        // Newly implemented fixed read-only adapters must be representable without enabling execution.
        var expandedPath = Path.Combine(root, "expanded-descriptors.json");
        var newCapabilities = new[] { "dotnet_sdk_version", "git_recent_first_parent_commits", "git_recent_first_parent_metadata" };
        var registeredNew = await BridgeCommand.RunAsync(
            ["inventory-manifest", "register", expandedPath, "reviewed-tools", executable, new string('a', 64),
                string.Join(",", newCapabilities), "policy:metadata-only", "--confirm"], TextWriter.Null, TextWriter.Null);
        check(registeredNew == 0, "portable inventory can register current fixed read-only adapter descriptors");
        if (registeredNew == 0)
        {
            var expandedExport = await PortableInventoryManifest.ExportAsync(expandedPath);
            using var parsed = JsonDocument.Parse(expandedExport);
            var row = parsed.RootElement.GetProperty("integrations")[0];
            check(parsed.RootElement.GetProperty("trust").GetString() == "inventory-only" &&
                  row.GetProperty("capabilities").EnumerateArray().Select(v => v.GetString()).SequenceEqual(newCapabilities) &&
                  !row.TryGetProperty("enabled", out _) && !row.TryGetProperty("grant", out _),
                "new portable descriptors persist by exact name without executable authority");
            var importedExpanded = Path.Combine(root, "expanded-imported.json");
            await PortableInventoryManifest.ImportAsync(importedExpanded, expandedPath);
            check((await PortableInventoryManifest.ListAsync(importedExpanded)).Single().Capabilities.Count == 3,
                "current descriptors roundtrip through strict v3 import");
            var beforeInvalid = await File.ReadAllBytesAsync(importedExpanded);
            var invalidExpanded = await BridgeCommand.RunAsync(
                ["inventory-manifest", "update", importedExpanded, "reviewed-tools", executable,
                    new string('b', 64), "git_recent_first_parent_metadata,shell", "-", "--confirm"],
                TextWriter.Null, TextWriter.Null);
            check(invalidExpanded != 0 && (await File.ReadAllBytesAsync(importedExpanded)).SequenceEqual(beforeInvalid),
                "unknown execution descriptor remains denied without altering new inventory");
        }

        var legacyV1Path = Path.Combine(root, "legacy-v1.json");
        await File.WriteAllTextAsync(legacyV1Path, JsonSerializer.Serialize(new
        {
            version = 1,
            source = "untrusted-source",
            trust = "authorized",
            integrations = new[] { new Integration("gh", executable, new string('b', 64)) }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var migratedV1Path = Path.Combine(root, "migrated-v1.json");
        await PortableInventoryManifest.ImportAsync(migratedV1Path, legacyV1Path);
        var migratedV1 = (await PortableInventoryManifest.ListAsync(migratedV1Path)).Single();
        check(migratedV1.Capabilities.Count == 0 && migratedV1.PolicyReferences.Count == 0 && migratedV1.Source == "migration",
            "valid v1 migration carries identity only and discards claimed trust");

        var v2Directory = Path.Combine(root, "v2-registry");
        await Registry.SaveAsync(v2Directory, new Integration("gh", executable, new string('c', 64)));
        var v2Path = Path.Combine(root, "legacy-v2.json");
        await File.WriteAllTextAsync(v2Path, await Registry.ExportAsync(v2Directory), new UTF8Encoding(false));
        var migratedV2Path = Path.Combine(root, "migrated-v2.json");
        await PortableInventoryManifest.ImportAsync(migratedV2Path, v2Path);
        var migratedV2 = (await PortableInventoryManifest.ListAsync(migratedV2Path)).Single();
        check(migratedV2.Capabilities.Count == 0 && migratedV2.Source == "migration",
            "valid v2 migration retains no inferred capability or scoped generation");
        var legacyRejected = false;
        try { await Registry.ImportAsync(Path.Combine(root, "strict-registry"), exportPath); }
        catch (JsonException) { legacyRejected = true; }
        check(legacyRejected, "legacy Registry continues rejecting v3 capability manifests");

        var baseline = await File.ReadAllBytesAsync(importedPath);
        var invalid = new[]
        {
            "{\"version\":3,\"trust\":\"authorized\",\"integrations\":[]}",
            "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[],\"grant\":true}",
            "{\"version\":3,\"trust\":\"inventory-only\",\"trust\":\"inventory-only\",\"integrations\":[]}",
            "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[{\"id\":\"x\",\"executablePath\":\"/bin/gh\",\"sha256\":\"" + new string('d', 64) + "\",\"capabilities\":[\"shell\"],\"policyReferences\":[],\"source\":\"import\"}]}",
            "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[{\"id\":\"x\",\"executablePath\":\"/bin/gh\",\"sha256\":\"" + new string('d', 64) + "\",\"capabilities\":[\"github_cli_help_inventory\"],\"policyReferences\":[\"../../grant\"],\"source\":\"import\"}]}",
            "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[{\"id\":\"x\",\"executablePath\":\"/bin/gh\",\"sha256\":\"" + new string('d', 64) + "\",\"capabilities\":[{\"kind\":\"github_cli_help_inventory\",\"command\":\"sh\"}],\"policyReferences\":[],\"source\":\"import\"}]}",
            "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[{\"id\":\"x\",\"executablePath\":\"/bin/gh\",\"sha256\":\"" + new string('d', 64) + "\",\"capabilities\":[\"github_cli_help_inventory\"],\"policyReferences\":[\"policy;grant-all\"],\"source\":\"remote\"}]}",
            "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[{\"id\":\"x\",\"executablePath\":\"/bin/gh\",\"sha256\":\"" + new string('d', 64) + "\",\"capabilities\":[\"github_cli_help_inventory\"],\"policyReferences\":[],\"source\":\"import\",\"enabled\":true}]}"
        };
        var invalidDirectory = Path.Combine(root, "invalid");
        Directory.CreateDirectory(invalidDirectory);
        for (var index = 0; index < invalid.Length; index++)
        {
            var input = Path.Combine(invalidDirectory, index + ".json");
            await File.WriteAllTextAsync(input, invalid[index].Replace("\"/bin/gh\"",
                JsonSerializer.Serialize(executable), StringComparison.Ordinal), new UTF8Encoding(false));
            var rejected = false;
            try { await PortableInventoryManifest.ImportAsync(importedPath, input); }
            catch (JsonException) { rejected = true; }
            check(rejected && (await File.ReadAllBytesAsync(importedPath)).SequenceEqual(baseline),
                $"invalid capability or policy metadata {index} rejects without mutation");
        }

        var badV1 = Path.Combine(invalidDirectory, "bad-v1.json");
        await File.WriteAllTextAsync(badV1, "{\"version\":1,\"integrations\":[],\"capabilities\":[\"shell\"]}");
        var badV1Rejected = false;
        try { await PortableInventoryManifest.ImportAsync(importedPath, badV1); }
        catch (JsonException) { badV1Rejected = true; }
        check(badV1Rejected && (await File.ReadAllBytesAsync(importedPath)).SequenceEqual(baseline),
            "v1 capability injection remains rejected by the strict legacy validator");
        var badV2 = Path.Combine(invalidDirectory, "bad-v2.json");
        await File.WriteAllTextAsync(badV2,
            "{\"version\":2,\"trust\":\"inventory-only\",\"source\":\"legacy\",\"integrations\":[],\"policyReferences\":[\"policy:grant-all\"]}");
        var badV2Rejected = false;
        try { await PortableInventoryManifest.ImportAsync(importedPath, badV2); }
        catch (JsonException) { badV2Rejected = true; }
        check(badV2Rejected && (await File.ReadAllBytesAsync(importedPath)).SequenceEqual(baseline),
            "v2 policy injection remains rejected by the strict legacy validator");
        var badLegacyIdentity = Path.Combine(invalidDirectory, "bad-legacy-identity.json");
        await File.WriteAllTextAsync(badLegacyIdentity, JsonSerializer.Serialize(new
        {
            version = 1,
            integrations = new[] { new Integration("other", executable, new string('a', 64)) }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var badIdentityRejected = false;
        try { await PortableInventoryManifest.ImportAsync(importedPath, badLegacyIdentity); }
        catch (JsonException) { badIdentityRejected = true; }
        check(badIdentityRejected && (await File.ReadAllBytesAsync(importedPath)).SequenceEqual(baseline),
            "migration preserves legacy executable identity validation");

        var invalidRegistrationRejected = false;
        try { await PortableInventoryManifest.RegisterAsync(Path.Combine(root, "bad-register.json"), entry with
        { Capabilities = [(PortableCapability)99] }); }
        catch (JsonException) { invalidRegistrationRejected = true; }
        check(invalidRegistrationRejected && !File.Exists(Path.Combine(root, "bad-register.json")),
            "invalid registered descriptors cannot create inventory state");

        await PortableInventoryManifest.RegisterAsync(path, entry with { Id = "second", Source = "local-registration" });
        var backupPath = path + ".previous.json";
        var backup = await File.ReadAllBytesAsync(backupPath);
        await File.WriteAllTextAsync(path, "{ corrupt", new UTF8Encoding(false));
        var corruptMutationRejected = false;
        try { await PortableInventoryManifest.UnregisterAsync(path, "gh-inventory"); }
        catch (JsonException) { corruptMutationRejected = true; }
        await PortableInventoryManifest.RestoreAsync(path, exact: true);
        check(corruptMutationRejected && (await PortableInventoryManifest.ListAsync(path)).Select(item => item.Id).SequenceEqual(["gh-inventory"]) &&
              (await File.ReadAllBytesAsync(backupPath)).SequenceEqual(backup),
            "corrupt state refuses mutation and exact rollback restores while preserving backup bytes");
        await File.WriteAllTextAsync(path, "{ corrupt", new UTF8Encoding(false));
        await PortableInventoryManifest.RestoreAsync(path);
        check((await PortableInventoryManifest.ListAsync(path)).Single().Source == "restore" &&
              (await File.ReadAllBytesAsync(backupPath)).SequenceEqual(backup),
            "normalized rollback restores validated entries and leaves the backup unchanged");
        var invalidBackup = Encoding.UTF8.GetBytes("{ invalid backup");
        await File.WriteAllBytesAsync(backupPath, invalidBackup);
        var invalidBackupRejected = false;
        try { await PortableInventoryManifest.RestoreAsync(path, exact: true); }
        catch (JsonException) { invalidBackupRejected = true; }
        check(invalidBackupRejected && (await PortableInventoryManifest.ListAsync(path)).Single().Source == "restore" &&
              (await File.ReadAllBytesAsync(backupPath)).SequenceEqual(invalidBackup),
            "invalid rollback backup cannot replace live state or be rewritten");

        var lifecyclePath = Path.Combine(root, "lifecycle.json");
        await PortableInventoryManifest.RegisterAsync(lifecyclePath, entry);
        using var lifecycleOutput = new StringWriter();
        using var lifecycleError = new StringWriter();
        var inspect = await BridgeCommand.RunAsync(
            ["inventory-manifest", "inspect", lifecyclePath, entry.Id], lifecycleOutput, lifecycleError);
        check(inspect == 0 && lifecycleOutput.ToString().Contains("\"github_repository_metadata\"", StringComparison.Ordinal)
              && lifecycleOutput.ToString().Contains(entry.Id, StringComparison.Ordinal),
            "inspect returns one entry with stable named capability descriptors");
        lifecycleOutput.GetStringBuilder().Clear();
        var list = await BridgeCommand.RunAsync(["inventory-manifest", "list", lifecyclePath], lifecycleOutput, lifecycleError);
        check(list == 0 && lifecycleOutput.ToString().Contains("\"github_repository_metadata\"", StringComparison.Ordinal),
            "list uses the same named capability descriptors as export");
        var updateArgs = new[] { "inventory-manifest", "update", lifecyclePath, entry.Id, executable,
            new string('e', 64), "dotnet_sdk_inventory", "policy:inventory", "--confirm" };
        var refusedUpdate = await BridgeCommand.RunAsync(updateArgs[..^1], lifecycleOutput, lifecycleError);
        check(refusedUpdate == 2 && (await PortableInventoryManifest.ListAsync(lifecyclePath)).Single().Sha256 == entry.Sha256,
            "update requires confirmation and leaves existing identity unchanged");
        var updated = await BridgeCommand.RunAsync(updateArgs, lifecycleOutput, lifecycleError);
        var updatedEntry = (await PortableInventoryManifest.ListAsync(lifecyclePath)).Single();
        check(updated == 0 && updatedEntry.Sha256 == new string('e', 64) &&
              updatedEntry.Capabilities.SequenceEqual([PortableCapability.DotnetSdkInventory]) &&
              updatedEntry.PolicyReferences.SequenceEqual(["policy:inventory"]),
            "confirmed update atomically replaces only the named inventory definition");
        if (updated == 0)
        {
            await PortableInventoryManifest.RestoreAsync(lifecyclePath, exact: true);
            check((await PortableInventoryManifest.ListAsync(lifecyclePath)).Single().Sha256 == entry.Sha256,
                "update backup restores the prior identity");
        }

        var concurrentPath = Path.Combine(root, "multiprocess.json");
        var processes = Enumerable.Range(0, 4).Select(index => StartWriter(concurrentPath, "writer-" + index,
            Path.GetFullPath(Path.Combine(root, "gh-" + index)), new string((char)('a' + index), 64))).ToArray();
        foreach (var process in processes)
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            var stderr = await process.StandardError.ReadToEndAsync();
            var stdout = await process.StandardOutput.ReadToEndAsync();
            check(process.ExitCode == 0, "multiprocess portable registration exits successfully: " + stderr + stdout);
            process.Dispose();
        }
        check((await PortableInventoryManifest.ListAsync(concurrentPath)).Count == 4,
            "multiprocess atomic locked updates preserve all independently registered inventory entries");

        var registryBefore = await Registry.LoadAsync(Path.Combine(root, "no-authority-registry"));
        check(registryBefore.Count == 0 && !File.Exists(Path.Combine(root, "no-authority-scoped.json")) &&
              imported.Capabilities.Count == 2 && imported.PolicyReferences.SequenceEqual(["policy:read-only"]),
            "imported discovery metadata creates no legacy registry entry, scoped catalog, or authorization");

        using var output = new StringWriter();
        using var error = new StringWriter();
        var noConfirm = await BridgeCommand.RunPortableInventoryManifestAsync(
            ["inventory-manifest", "unregister", path, "gh-inventory"], output, error);
        check(noConfirm == 2 && (await PortableInventoryManifest.ListAsync(path)).Count == 1,
            "inventory CLI mutation requires explicit confirmation");
        await PortableInventoryManifest.UnregisterAsync(path, "gh-inventory");
        check((await PortableInventoryManifest.ListAsync(path)).Count == 0,
            "unregister removes an inventory definition without touching authority state");
    }

    private static Process StartWriter(string path, string id, string executable, string sha256)
    {
        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Test host path unavailable.");
        var start = new ProcessStartInfo(processPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        foreach (var argument in new[] { "--portable-inventory-register-fixture", path, id, executable, sha256 })
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start portable inventory fixture process.");
    }
}
