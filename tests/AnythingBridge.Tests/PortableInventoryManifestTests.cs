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
            "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[{\"id\":\"x\",\"executablePath\":\"/bin/gh\",\"sha256\":\"" + new string('d', 64) + "\",\"capabilities\":[\"github_cli_help_inventory\"],\"policyReferences\":[],\"source\":\"remote\"}]}",
            "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[{\"id\":\"x\",\"executablePath\":\"/bin/gh\",\"sha256\":\"" + new string('d', 64) + "\",\"capabilities\":[\"github_cli_help_inventory\"],\"policyReferences\":[\"policy;grant-all\"],\"source\":\"import\"}]}",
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

        var executableJson = JsonSerializer.Serialize(executable);
        var escapedLoneSurrogatePathJson = executableJson[..^1] + "\\uD800\"";
        var surrogateCases = new (string Description, string Json)[]
        {
            ("v3 lone-surrogate value in executable path",
                "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[{\"id\":\"x\",\"executablePath\":" +
                escapedLoneSurrogatePathJson + ",\"sha256\":\"" + new string('d', 64) +
                "\",\"capabilities\":[],\"policyReferences\":[],\"source\":\"import\"}]}"),
            ("v3 lone-surrogate property name",
                "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[],\"\\uD800\":true}")
        };
        for (var index = 0; index < surrogateCases.Length; index++)
        {
            var input = Path.Combine(invalidDirectory, "surrogate-" + index + ".json");
            await File.WriteAllTextAsync(input, surrogateCases[index].Json, new UTF8Encoding(false));
            var rejected = false;
            try { await PortableInventoryManifest.ImportAsync(importedPath, input); }
            catch (JsonException) { rejected = true; }
            check(rejected && (await File.ReadAllBytesAsync(importedPath)).SequenceEqual(baseline),
                surrogateCases[index].Description + " is rejected as JsonException without mutating the target");
        }

        async Task<bool> ThrowsJsonAsync(Func<Task> operation)
        {
            try { await operation(); return false; }
            catch (JsonException) { return true; }
        }

        var surrogateLivePath = Path.Combine(root, "surrogate-live.json");
        var surrogateLiveBytes = Encoding.UTF8.GetBytes(
            "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[],\"\\uD800\":true}");
        await File.WriteAllBytesAsync(surrogateLivePath, surrogateLiveBytes);
        check(await ThrowsJsonAsync(() => PortableInventoryManifest.ListAsync(surrogateLivePath)) &&
              await ThrowsJsonAsync(() => PortableInventoryManifest.ExportAsync(surrogateLivePath)) &&
              await ThrowsJsonAsync(() => PortableInventoryManifest.UnregisterAsync(surrogateLivePath, "gh-inventory")) &&
              (await File.ReadAllBytesAsync(surrogateLivePath)).SequenceEqual(surrogateLiveBytes),
            "lone-surrogate live manifest fails closed as JsonException without mutation");
        var surrogateBackupPath = surrogateLivePath + ".previous.json";
        await File.WriteAllBytesAsync(surrogateBackupPath, surrogateLiveBytes);
        check(await ThrowsJsonAsync(() => PortableInventoryManifest.RestoreAsync(surrogateLivePath, exact: true)) &&
              (await File.ReadAllBytesAsync(surrogateLivePath)).SequenceEqual(surrogateLiveBytes) &&
              (await File.ReadAllBytesAsync(surrogateBackupPath)).SequenceEqual(surrogateLiveBytes),
            "lone-surrogate backup fails both restore validation and mutation contracts");

        string V3Entry(string idJson, string pathJson) =>
            "{\"id\":" + idJson + ",\"executablePath\":" + pathJson +
            ",\"sha256\":\"" + new string('d', 64) +
            "\",\"capabilities\":[\"github_cli_help_inventory\"],\"policyReferences\":[\"policy:read-only\"],\"source\":\"import\"}";
        string V3Manifest(string entryJson) =>
            "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[" + entryJson + "]}";
        var validV3Json = V3Manifest(V3Entry("\"valid-id\"", executableJson));
        var validV3Bytes = Encoding.UTF8.GetBytes(validV3Json);
        var utf8ControlSource = Path.Combine(invalidDirectory, "valid-v3-utf8.json");
        var utf8ControlTarget = Path.Combine(root, "valid-v3-utf8-target.json");
        await File.WriteAllBytesAsync(utf8ControlSource, validV3Bytes);
        await PortableInventoryManifest.ImportAsync(utf8ControlTarget, utf8ControlSource);
        var utf8Control = (await PortableInventoryManifest.ListAsync(utf8ControlTarget)).Single();
        check(utf8Control.Id == "valid-id" && utf8Control.ExecutablePath == executable,
            "valid UTF-8 v3 manifest without BOM is accepted as the positive encoding control");

        var malformedUtf8Bytes = Encoding.UTF8.GetBytes(V3Manifest(V3Entry(
            "\"malformed-utf8\"", JsonSerializer.Serialize(executable + "utf8probe"))));
        var utf8Marker = Encoding.UTF8.GetBytes("utf8probe");
        var utf8MarkerIndex = malformedUtf8Bytes.AsSpan().IndexOf(utf8Marker);
        check(utf8MarkerIndex >= 0, "malformed raw UTF-8 fixture locates its path marker");
        malformedUtf8Bytes[utf8MarkerIndex + utf8Marker.Length - 1] = 0xFF;
        var rawSurrogateBytes = Encoding.UTF8.GetBytes(V3Manifest(V3Entry(
            "\"raw-surrogate\"", JsonSerializer.Serialize(executable + "PLACEHOLDER"))));
        var placeholder = Encoding.UTF8.GetBytes("PLACEHOLDER");
        var placeholderIndex = rawSurrogateBytes.AsSpan().IndexOf(placeholder);
        check(placeholderIndex >= 0, "raw surrogate UTF-8 fixture locates its path marker");
        rawSurrogateBytes = [.. rawSurrogateBytes[..placeholderIndex], 0xED, 0xA0, 0x80,
            .. rawSurrogateBytes[(placeholderIndex + placeholder.Length)..]];
        var invalidEncodingCases = new (string Description, byte[] Bytes)[]
        {
            ("malformed raw UTF-8 string", malformedUtf8Bytes),
            ("raw CESU-8 surrogate bytes", rawSurrogateBytes),
            ("UTF-8 BOM", [0xEF, 0xBB, 0xBF, .. validV3Bytes])
        };
        for (var index = 0; index < invalidEncodingCases.Length; index++)
        {
            var source = Path.Combine(invalidDirectory, "encoding-" + index + ".json");
            await File.WriteAllBytesAsync(source, invalidEncodingCases[index].Bytes);
            var liveInput = Path.Combine(invalidDirectory, "encoding-live-" + index + ".json");
            await File.WriteAllBytesAsync(liveInput, invalidEncodingCases[index].Bytes);
            check(await ThrowsJsonAsync(() => PortableInventoryManifest.ImportAsync(importedPath, source)) &&
                  await ThrowsJsonAsync(() => PortableInventoryManifest.ListAsync(liveInput)) &&
                  await ThrowsJsonAsync(() => PortableInventoryManifest.ExportAsync(liveInput)) &&
                  (await File.ReadAllBytesAsync(importedPath)).SequenceEqual(baseline) &&
                  (await File.ReadAllBytesAsync(source)).SequenceEqual(invalidEncodingCases[index].Bytes) &&
                  (await File.ReadAllBytesAsync(liveInput)).SequenceEqual(invalidEncodingCases[index].Bytes),
                invalidEncodingCases[index].Description +
                " is rejected as JsonException on import and live paths without mutation");
        }

        var supplementaryCharacter = char.ConvertFromUtf32(0x1F600);
        var supplementaryPath = executable + supplementaryCharacter;
        var escapedExecutableJson = executableJson[..^1];
        var rawSupplementaryPathJson = escapedExecutableJson + supplementaryCharacter + "\"";
        var escapedSupplementaryPathJson = escapedExecutableJson + "\\uD83D\\uDE00\"";
        var escapedSupplementarySource = Path.Combine(invalidDirectory, "supplementary-escaped.json");
        await File.WriteAllTextAsync(escapedSupplementarySource,
            V3Manifest(V3Entry("\"supplementary-escaped\"", escapedSupplementaryPathJson)), new UTF8Encoding(false));
        var escapedSupplementaryTarget = Path.Combine(root, "supplementary-escaped-target.json");
        await PortableInventoryManifest.ImportAsync(escapedSupplementaryTarget, escapedSupplementarySource);
        var escapedSupplementary = (await PortableInventoryManifest.ListAsync(escapedSupplementaryTarget)).Single();
        var rawSupplementarySource = Path.Combine(invalidDirectory, "supplementary-raw.json");
        await File.WriteAllTextAsync(rawSupplementarySource,
            V3Manifest(V3Entry("\"supplementary-raw\"", rawSupplementaryPathJson)), new UTF8Encoding(false));
        var rawSupplementaryTarget = Path.Combine(root, "supplementary-raw-target.json");
        await PortableInventoryManifest.ImportAsync(rawSupplementaryTarget, rawSupplementarySource);
        var rawSupplementary = (await PortableInventoryManifest.ListAsync(rawSupplementaryTarget)).Single();
        check(escapedSupplementaryPathJson != rawSupplementaryPathJson &&
              escapedSupplementaryPathJson.Contains("\\uD83D\\uDE00", StringComparison.Ordinal) &&
              escapedSupplementary.Id == "supplementary-escaped" &&
              escapedSupplementary.ExecutablePath == supplementaryPath &&
              rawSupplementary.Id == "supplementary-raw" &&
              rawSupplementary.ExecutablePath == supplementaryPath,
            "valid supplementary surrogate pairs round-trip in escaped and raw UTF-8 v3 manifests");

        var invalidIdJson = V3Manifest(V3Entry("\"../bad\"", executableJson));
        var validIdJson = V3Manifest(V3Entry("\"valid-id\"", executableJson));
        var validIdImportSource = Path.Combine(invalidDirectory, "valid-id-import.json");
        await File.WriteAllTextAsync(validIdImportSource, validIdJson, new UTF8Encoding(false));
        var validIdImportTarget = Path.Combine(root, "valid-id-import-target.json");
        await PortableInventoryManifest.ImportAsync(validIdImportTarget, validIdImportSource);
        check((await PortableInventoryManifest.ListAsync(validIdImportTarget)).Single().Id == "valid-id",
            "valid-ID v3 import fixture is accepted as the positive control");
        var invalidIdImportSource = Path.Combine(invalidDirectory, "invalid-id-import.json");
        await File.WriteAllTextAsync(invalidIdImportSource, invalidIdJson, new UTF8Encoding(false));
        var invalidIdImportBytes = await File.ReadAllBytesAsync(invalidIdImportSource);
        check(await ThrowsJsonAsync(() => PortableInventoryManifest.ImportAsync(importedPath, invalidIdImportSource)) &&
              (await File.ReadAllBytesAsync(importedPath)).SequenceEqual(baseline) &&
              (await File.ReadAllBytesAsync(invalidIdImportSource)).SequenceEqual(invalidIdImportBytes),
            "v3 import rejects otherwise-valid stored record with invalid ID as JsonException without mutation");

        var validIdLivePath = Path.Combine(root, "valid-id-live.json");
        await File.WriteAllTextAsync(validIdLivePath, validIdJson, new UTF8Encoding(false));
        check((await PortableInventoryManifest.ListAsync(validIdLivePath)).Single().Id == "valid-id",
            "valid-ID live v3 manifest fixture is accepted as the positive control");
        var invalidIdLivePath = Path.Combine(root, "invalid-id-live.json");
        await File.WriteAllTextAsync(invalidIdLivePath, invalidIdJson, new UTF8Encoding(false));
        var invalidIdLiveBytes = await File.ReadAllBytesAsync(invalidIdLivePath);
        check(await ThrowsJsonAsync(() => PortableInventoryManifest.ListAsync(invalidIdLivePath)) &&
              await ThrowsJsonAsync(() => PortableInventoryManifest.ExportAsync(invalidIdLivePath)) &&
              await ThrowsJsonAsync(() => PortableInventoryManifest.UnregisterAsync(invalidIdLivePath, "valid-id")) &&
              (await File.ReadAllBytesAsync(invalidIdLivePath)).SequenceEqual(invalidIdLiveBytes),
            "v3 live manifest rejects otherwise-valid stored record with invalid ID as JsonException without mutation");

        var validIdRestorePath = Path.Combine(root, "valid-id-restore.json");
        var validIdRestoreBackupPath = validIdRestorePath + ".previous.json";
        await File.WriteAllTextAsync(validIdRestorePath,
            V3Manifest(V3Entry("\"live-id\"", executableJson)), new UTF8Encoding(false));
        var validIdBackupBytes = Encoding.UTF8.GetBytes(validIdJson);
        await File.WriteAllBytesAsync(validIdRestoreBackupPath, validIdBackupBytes);
        await PortableInventoryManifest.RestoreAsync(validIdRestorePath, exact: true);
        check((await PortableInventoryManifest.ListAsync(validIdRestorePath)).Single().Id == "valid-id" &&
              (await File.ReadAllBytesAsync(validIdRestoreBackupPath)).SequenceEqual(validIdBackupBytes),
            "valid-ID v3 backup fixture is accepted as the positive control for restore");
        var invalidIdRestorePath = Path.Combine(root, "invalid-id-restore.json");
        var invalidIdRestoreBackupPath = invalidIdRestorePath + ".previous.json";
        var restoreLiveBytes = Encoding.UTF8.GetBytes(V3Manifest(V3Entry("\"live-id\"", executableJson)));
        var invalidIdBackupBytes = Encoding.UTF8.GetBytes(invalidIdJson);
        await File.WriteAllBytesAsync(invalidIdRestorePath, restoreLiveBytes);
        await File.WriteAllBytesAsync(invalidIdRestoreBackupPath, invalidIdBackupBytes);
        check(await ThrowsJsonAsync(() => PortableInventoryManifest.RestoreAsync(invalidIdRestorePath, exact: true)) &&
              await ThrowsJsonAsync(() => PortableInventoryManifest.RestoreAsync(invalidIdRestorePath)) &&
              (await File.ReadAllBytesAsync(invalidIdRestorePath)).SequenceEqual(restoreLiveBytes) &&
              (await File.ReadAllBytesAsync(invalidIdRestoreBackupPath)).SequenceEqual(invalidIdBackupBytes),
            "v3 backup restore rejects otherwise-valid stored record with invalid ID as JsonException without mutation");

        var utf16Base = "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[]}";
        var utf16Cases = new (string Description, byte[] Bytes)[]
        {
            ("UTF-16LE without BOM", EncodeUtf16(utf16Base, bigEndian: false, withBom: false)),
            ("UTF-16LE with BOM", EncodeUtf16(utf16Base, bigEndian: false, withBom: true)),
            ("UTF-16BE without BOM", EncodeUtf16(utf16Base, bigEndian: true, withBom: false)),
            ("UTF-16BE with BOM", EncodeUtf16(utf16Base, bigEndian: true, withBom: true))
        };
        for (var index = 0; index < utf16Cases.Length; index++)
        {
            var input = Path.Combine(invalidDirectory, "utf16-" + index + ".json");
            await File.WriteAllBytesAsync(input, utf16Cases[index].Bytes);
            var rejected = false;
            try { await PortableInventoryManifest.ImportAsync(importedPath, input); }
            catch (JsonException) { rejected = true; }
            check(rejected && (await File.ReadAllBytesAsync(importedPath)).SequenceEqual(baseline) &&
                  (await File.ReadAllBytesAsync(input)).SequenceEqual(utf16Cases[index].Bytes),
                utf16Cases[index].Description + " portable manifest is rejected as JsonException without mutation");
        }

        var oversizeV3Path = Path.Combine(invalidDirectory, "oversize-v3.json");
        var oversizeV3 = "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[]}" + new string(' ', 33 * 1024);
        await File.WriteAllTextAsync(oversizeV3Path, oversizeV3, new UTF8Encoding(false));
        var oversizeV3Rejected = false;
        try { await PortableInventoryManifest.ImportAsync(importedPath, oversizeV3Path); }
        catch (JsonException) { oversizeV3Rejected = true; }
        check(oversizeV3Rejected && (await File.ReadAllBytesAsync(importedPath)).SequenceEqual(baseline),
            "portable manifest above the 32 KiB byte cap is rejected without mutation");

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

        if (OperatingSystem.IsLinux())
        {
            var linuxRoot = Path.Combine(root, "linux-regular-read");
            Directory.CreateDirectory(linuxRoot);
            var validPath = Path.Combine(linuxRoot, "valid.json");
            await PortableInventoryManifest.RegisterAsync(validPath, entry);
            var validBytes = await File.ReadAllBytesAsync(validPath);
            var validList = await PortableInventoryManifest.ListAsync(validPath);
            check(validList.Count == 1 && validList[0].Id == entry.Id &&
                  (await PortableInventoryManifest.ExportAsync(validPath)).Contains(entry.Id, StringComparison.Ordinal),
                "Linux portable manifest regular-file control reads and exports");
            var absentPath = Path.Combine(linuxRoot, "absent.json");
            check((await PortableInventoryManifest.ListAsync(absentPath)).Count == 0 &&
                  !(await PortableInventoryManifest.ExportAsync(absentPath)).Contains(entry.Id, StringComparison.Ordinal),
                "Linux portable manifest preserves genuine missing-file behavior for list and export");
            var missingWritePath = Path.Combine(linuxRoot, "created.json");
            await PortableInventoryManifest.RegisterAsync(missingWritePath, entry);
            check((await PortableInventoryManifest.ListAsync(missingWritePath)).Count == 1,
                "Linux portable manifest preserves genuine missing-file mutation behavior");

            var importTarget = Path.Combine(linuxRoot, "import-target.json");
            await PortableInventoryManifest.RegisterAsync(importTarget, entry);
            var importedBaseline = await File.ReadAllBytesAsync(importTarget);

            var fifoPath = Path.Combine(linuxRoot, "manifest.fifo");
            var create = new ProcessStartInfo("/usr/bin/mkfifo") { UseShellExecute = false };
            create.ArgumentList.Add(fifoPath);
            using (var process = Process.Start(create) ?? throw new InvalidOperationException("Cannot create inert FIFO."))
            {
                await process.WaitForExitAsync();
                check(process.ExitCode == 0, "Linux portable manifest FIFO fixture is created");
            }
            var fifoProbe = Task.Run(async () =>
            {
                try
                {
                    _ = await PortableInventoryManifest.ListAsync(fifoPath);
                    return false;
                }
                catch (IOException)
                {
                    return true;
                }
            });
            var fifoRejected = await fifoProbe.WaitAsync(TimeSpan.FromSeconds(3));
            var fifoImportRejected = false;
            try { await PortableInventoryManifest.ImportAsync(importTarget, fifoPath); }
            catch (IOException) { fifoImportRejected = true; }
            check(fifoRejected && fifoImportRejected &&
                  (await File.ReadAllBytesAsync(importTarget)).SequenceEqual(importedBaseline),
                "Linux portable manifest rejects FIFO promptly for reads and import without mutating target");

            var linkPath = Path.Combine(linuxRoot, "linked.json");
            File.CreateSymbolicLink(linkPath, validPath);
            var linkRejected = false;
            try { _ = await PortableInventoryManifest.ListAsync(linkPath); }
            catch (IOException) { linkRejected = true; }
            var linkImportRejected = false;
            try { await PortableInventoryManifest.ImportAsync(importTarget, linkPath); }
            catch (IOException) { linkImportRejected = true; }
            check(linkRejected && linkImportRejected &&
                  (await File.ReadAllBytesAsync(importTarget)).SequenceEqual(importedBaseline) &&
                  (await File.ReadAllBytesAsync(validPath)).SequenceEqual(validBytes) &&
                  new FileInfo(linkPath).LinkTarget is not null,
                "Linux portable manifest rejects symlink reads and import while preserving target bytes and link");

            var danglingPath = Path.Combine(linuxRoot, "dangling.json");
            File.CreateSymbolicLink(danglingPath, Path.Combine(linuxRoot, "nonexistent.json"));
            var danglingListRejected = false;
            try { _ = await PortableInventoryManifest.ListAsync(danglingPath); }
            catch (IOException) { danglingListRejected = true; }
            var danglingExportRejected = false;
            try { _ = await PortableInventoryManifest.ExportAsync(danglingPath); }
            catch (IOException) { danglingExportRejected = true; }
            var danglingImportRejected = false;
            try { await PortableInventoryManifest.ImportAsync(importTarget, danglingPath); }
            catch (IOException) { danglingImportRejected = true; }
            check(danglingListRejected && danglingExportRejected && danglingImportRejected &&
                  (await File.ReadAllBytesAsync(importTarget)).SequenceEqual(importedBaseline) &&
                  new FileInfo(danglingPath).LinkTarget is not null,
                "Linux portable manifest rejects dangling symlink rather than treating it as missing");

            var mutationLinkPath = Path.Combine(linuxRoot, "mutation-link.json");
            File.CreateSymbolicLink(mutationLinkPath, validPath);
            var mutationLinkRejected = false;
            try { await PortableInventoryManifest.RegisterAsync(mutationLinkPath, entry with { Id = "link-mutation" }); }
            catch (IOException) { mutationLinkRejected = true; }
            check(mutationLinkRejected &&
                  (await File.ReadAllBytesAsync(validPath)).SequenceEqual(validBytes) &&
                  new FileInfo(mutationLinkPath).LinkTarget is not null,
                "Linux portable manifest mutation rejects symlink target without following or replacing the link");

            var mutationFifoPath = Path.Combine(linuxRoot, "mutation.fifo");
            var createMutationFifo = new ProcessStartInfo("/usr/bin/mkfifo") { UseShellExecute = false };
            createMutationFifo.ArgumentList.Add(mutationFifoPath);
            using (var process = Process.Start(createMutationFifo) ?? throw new InvalidOperationException("Cannot create inert FIFO."))
            {
                await process.WaitForExitAsync();
                check(process.ExitCode == 0, "Linux portable manifest mutation FIFO fixture is created");
            }
            var mutationFifoProbe = Task.Run(async () =>
            {
                try
                {
                    await PortableInventoryManifest.RegisterAsync(mutationFifoPath, entry with { Id = "fifo-mutation" });
                    return false;
                }
                catch (IOException)
                {
                    return true;
                }
            });
            var mutationFifoRejected = await mutationFifoProbe.WaitAsync(TimeSpan.FromSeconds(3));
            check(mutationFifoRejected &&
                  !LinuxRegularFile.IsRegularPath(mutationFifoPath) &&
                  File.Exists(mutationFifoPath),
                "Linux portable manifest mutation rejects FIFO target promptly without replacing it");

            var restorePath = Path.Combine(linuxRoot, "restore-live.json");
            var restoreBytes = Encoding.UTF8.GetBytes("{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[]}");
            await File.WriteAllBytesAsync(restorePath, restoreBytes);
            var linuxBackupPath = restorePath + ".previous.json";
            File.CreateSymbolicLink(linuxBackupPath, validPath);
            var backupLinkRejected = false;
            try { await PortableInventoryManifest.RestoreAsync(restorePath, exact: true); }
            catch (IOException) { backupLinkRejected = true; }
            check(backupLinkRejected && (await File.ReadAllBytesAsync(restorePath)).SequenceEqual(restoreBytes) &&
                  (await File.ReadAllBytesAsync(validPath)).SequenceEqual(validBytes) &&
                  new FileInfo(linuxBackupPath).LinkTarget is not null,
                "Linux portable manifest restore rejects a symlinked backup without mutation");
            File.Delete(linuxBackupPath);
            File.CreateSymbolicLink(linuxBackupPath, Path.Combine(linuxRoot, "missing-backup.json"));
            var backupDanglingRejected = false;
            try { await PortableInventoryManifest.RestoreAsync(restorePath, exact: true); }
            catch (IOException) { backupDanglingRejected = true; }
            check(backupDanglingRejected && (await File.ReadAllBytesAsync(restorePath)).SequenceEqual(restoreBytes) &&
                  new FileInfo(linuxBackupPath).LinkTarget is not null,
                "Linux portable manifest restore rejects a dangling backup link without mutation");

            var backupFifoRestorePath = Path.Combine(linuxRoot, "restore-fifo-backup.json");
            var backupFifoRestoreBytes = Encoding.UTF8.GetBytes(
                "{\"version\":3,\"trust\":\"inventory-only\",\"integrations\":[]}");
            await File.WriteAllBytesAsync(backupFifoRestorePath, backupFifoRestoreBytes);
            var backupFifoPath = backupFifoRestorePath + ".previous.json";
            var createBackupFifo = new ProcessStartInfo("/usr/bin/mkfifo") { UseShellExecute = false };
            createBackupFifo.ArgumentList.Add(backupFifoPath);
            using (var process = Process.Start(createBackupFifo) ?? throw new InvalidOperationException("Cannot create inert FIFO."))
            {
                await process.WaitForExitAsync();
                check(process.ExitCode == 0, "Linux portable manifest backup FIFO fixture is created");
            }
            var backupFifoProbe = Task.Run(async () =>
            {
                try { await PortableInventoryManifest.RestoreAsync(backupFifoRestorePath, exact: true); return false; }
                catch (IOException) { }
                try { await PortableInventoryManifest.RestoreAsync(backupFifoRestorePath); return false; }
                catch (IOException) { return true; }
            });
            var backupFifoRejected = await backupFifoProbe.WaitAsync(TimeSpan.FromSeconds(3));
            check(backupFifoRejected &&
                  (await File.ReadAllBytesAsync(backupFifoRestorePath)).SequenceEqual(backupFifoRestoreBytes) &&
                  !LinuxRegularFile.IsRegularPath(backupFifoPath) &&
                  File.Exists(backupFifoPath),
                "Linux portable manifest restore rejects FIFO backup promptly in both modes without mutation");
        }
    }

    private static byte[] EncodeUtf16(string text, bool bigEndian, bool withBom)
    {
        var body = new UnicodeEncoding(bigEndian, byteOrderMark: false, throwOnInvalidBytes: true).GetBytes(text);
        if (!withBom)
            return body;
        byte[] bom = bigEndian ? [0xFE, 0xFF] : [0xFF, 0xFE];
        return [.. bom, .. body];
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
