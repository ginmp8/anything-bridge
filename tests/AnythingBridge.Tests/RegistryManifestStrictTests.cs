using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnythingBridge;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class RegistryManifestStrictTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var root = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "registry-manifests-" + Guid.NewGuid().ToString("N"))));
        var executableName = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        var original = new Integration("gh",
            Path.GetFullPath(Path.Combine(root, "inert", executableName)), new string('a', 64));
        var replacement = new Integration("gh",
            Path.GetFullPath(Path.Combine(root, "replacement", executableName)), new string('b', 64));
        var noGrantControl = await CreateNoImplicitScopedGrantControlAsync(root, original, token, check);
        var request = RepositoryMetadataRequest.TryCreate("manifest-client", "fixture-owner", "fixture-repo").Value!;
        var otherRequest = RepositoryMetadataRequest.TryCreate("explicit-client", "fixture-owner", "fixture-repo").Value!;
        var pinnedIdentity = GhExecutableIdentity.TryCreate(original).Value!;
        var legacyPolicy = new RepositoryMetadataPolicy();
        legacyPolicy.GrantRepositoryMetadata(otherRequest.Client, otherRequest.Repository, pinnedIdentity);
        check(!legacyPolicy.Authorize(request, pinnedIdentity).Allowed &&
              legacyPolicy.Authorize(otherRequest, pinnedIdentity).Allowed,
            "matching legacy inventory is not an in-memory execution grant; an explicit separate client is authorized");

        var legacySource = Path.Combine(root, "v1-source.json");
        var v1Bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            source = "attacker-controlled-source",
            trust = "authorized",
            integrations = new[] { original }
        }, JsonOptions);
        await File.WriteAllBytesAsync(legacySource, v1Bytes, token);
        var legacyTarget = Path.Combine(root, "v1-import-target");
        await Registry.ImportAsync(legacyTarget, legacySource);
        using (var imported = JsonDocument.Parse(await Registry.ExportAsync(legacyTarget)))
        {
            var catalog = imported.RootElement;
            check((await Registry.LoadAsync(legacyTarget)).SequenceEqual([original]) &&
                  catalog.GetProperty("version").GetInt32() == 2 &&
                  catalog.GetProperty("source").GetString() == "import" &&
                  catalog.GetProperty("trust").GetString() == "inventory-only",
                "legacy v1 source and trust claims remain inventory-only after import");
        }

        var v1NullSource = Path.Combine(root, "v1-null-source.json");
        await File.WriteAllTextAsync(v1NullSource,
            JsonSerializer.Serialize(new { version = 1, source = (string?)null, trust = (string?)null,
                integrations = new[] { original } }, JsonOptions), new UTF8Encoding(false), token);
        var v1NullTarget = Path.Combine(root, "v1-null-target");
        await Registry.ImportAsync(v1NullTarget, v1NullSource);
        check((await Registry.LoadAsync(v1NullTarget)).SequenceEqual([original]),
            "legacy v1 accepts null optional provenance fields without trusting them");

        var generatedV2Directory = Path.Combine(root, "v2-source");
        await Registry.SaveAsync(generatedV2Directory, original);
        var generatedV2 = Path.Combine(root, "v2-generated.json");
        await File.WriteAllTextAsync(generatedV2, await Registry.ExportAsync(generatedV2Directory), new UTF8Encoding(false), token);
        var v2Target = Path.Combine(root, "v2-import-target");
        await Registry.ImportAsync(v2Target, generatedV2);
        using (var imported = JsonDocument.Parse(await Registry.ExportAsync(v2Target)))
        {
            check((await Registry.LoadAsync(v2Target)).SequenceEqual([original]) &&
                  imported.RootElement.GetProperty("version").GetInt32() == 2 &&
                  imported.RootElement.GetProperty("source").GetString() == "import" &&
                  imported.RootElement.GetProperty("trust").GetString() == "inventory-only",
                "a valid current v2 manifest imports as normalized inventory");
        }

        // The exact restore path is explicitly separate from normalized RestoreAsync.
        // The byte layout, field order, whitespace, legacy provenance and trailing newline
        // must survive a validated rollback verbatim.
        var exactV1Directory = Path.Combine(root, "exact-v1");
        var exactV1 = Encoding.UTF8.GetBytes(
            " {\n  \"version\": 1,\n  \"source\": \"legacy-untrusted\",\n  \"trust\": \"authorized\",\n  \"integrations\": [\n    " +
            JsonSerializer.Serialize(original, JsonOptions) + "\n  ]\n}\n");
        await VerifyExactRestoreAsync(check, exactV1Directory, exactV1, replacement, token, true,
            "exact byte restore preserves valid v1 bytes and leaves the validated backup unchanged");

        var exactV2Directory = Path.Combine(root, "exact-v2");
        var exactV2 = Encoding.UTF8.GetBytes(
            "{\n  \"version\": 2,\n  \"trust\": \"inventory-only\",\n  \"source\": \"local-discovery\",\n  \"integrations\": [\n    " +
            JsonSerializer.Serialize(original, JsonOptions) + "\n  ]\n}\n");
        await VerifyExactRestoreAsync(check, exactV2Directory, exactV2, replacement, token, false,
            "exact byte restore preserves valid v2 bytes and leaves the validated backup unchanged");

        await Registry.RestoreAsync(exactV2Directory);
        using (var normalizedRestore = JsonDocument.Parse(await Registry.ExportAsync(exactV2Directory)))
        {
            check(normalizedRestore.RootElement.GetProperty("source").GetString() == "restore" &&
                  normalizedRestore.RootElement.GetProperty("trust").GetString() == "inventory-only" &&
                  (await File.ReadAllBytesAsync(Path.Combine(exactV2Directory, "registry.previous.json"), token)).SequenceEqual(exactV2),
                "normalized restore remains a distinct v2 inventory operation and preserves the exact backup");
        }

        // A corrupt current catalog must not prevent recovery from a valid backup.
        var corruptLiveDirectory = Path.Combine(root, "exact-corrupt-live");
        await PrepareBackupAsync(corruptLiveDirectory, exactV2, replacement, token);
        var corruptLivePath = Path.Combine(corruptLiveDirectory, "registry.json");
        var corruptLive = Encoding.UTF8.GetBytes("{ definitely not a manifest");
        await File.WriteAllBytesAsync(corruptLivePath, corruptLive, token);
        var preservedV2Backup = await File.ReadAllBytesAsync(
            Path.Combine(corruptLiveDirectory, "registry.previous.json"), token);
        using var manifestOutput = new StringWriter();
        using var manifestError = new StringWriter();
        var unconfirmed = await BridgeCommand.RunManifestAsync(["manifest", "restore-exact"],
            corruptLiveDirectory, manifestOutput, manifestError);
        check(unconfirmed == 2 && (await File.ReadAllBytesAsync(corruptLivePath, token)).SequenceEqual(corruptLive) &&
              (await File.ReadAllBytesAsync(Path.Combine(corruptLiveDirectory, "registry.previous.json"), token)).SequenceEqual(preservedV2Backup),
            "exact restore command without confirmation leaves both files unchanged");
        var confirmed = await BridgeCommand.RunManifestAsync(["manifest", "restore-exact", "--confirm"],
            corruptLiveDirectory, manifestOutput, manifestError);
        check(confirmed == 0 && (await File.ReadAllBytesAsync(corruptLivePath, token)).SequenceEqual(exactV2) &&
              (await File.ReadAllBytesAsync(Path.Combine(corruptLiveDirectory, "registry.previous.json"), token))
              .SequenceEqual(preservedV2Backup),
            "confirmed exact restore command recovers corrupt live bytes without rewriting the good backup");

        // Invalid imports must fail before mutating either the current or backup catalog.
        var protectedDirectory = Path.Combine(root, "protected-target");
        await Registry.SaveAsync(protectedDirectory, original);
        await Registry.SaveAsync(protectedDirectory, replacement);
        var livePath = Path.Combine(protectedDirectory, "registry.json");
        var backupPath = Path.Combine(protectedDirectory, "registry.previous.json");
        var liveBefore = await File.ReadAllBytesAsync(livePath, token);
        var backupBefore = await File.ReadAllBytesAsync(backupPath, token);

        var unknownField = "{\"version\":1,\"integrations\":[],\"grant\":{\"allowAll\":true}}";
        var caseSpoofed = "{\"Version\":1,\"integrations\":[]}";
        var duplicateVersion = "{\"version\":1,\"version\":2,\"integrations\":[]}";
        var duplicateEntryPath = "{\"version\":1,\"integrations\":[{\"name\":\"gh\",\"executablePath\":\"" +
                                 EscapeJson(original.ExecutablePath) + "\",\"executablePath\":\"" +
                                 EscapeJson(original.ExecutablePath) + "\",\"sha256\":\"" + original.Sha256 + "\"}]}";
        var duplicateV2Trust = "{\"version\":2,\"trust\":\"inventory-only\",\"trust\":\"authorized\",\"source\":\"local-discovery\",\"integrations\":[]}";
        var invalidV2Source = "{\"version\":2,\"trust\":\"inventory-only\",\"source\":\"remote\",\"integrations\":[]}";
        var invalidV2Trust = "{\"version\":2,\"trust\":\"authorized\",\"source\":\"local-discovery\",\"integrations\":[]}";
        var unknownEntry = "{\"version\":1,\"integrations\":[{\"name\":\"gh\",\"executablePath\":\"" +
                           EscapeJson(original.ExecutablePath) + "\",\"sha256\":\"" + original.Sha256 +
                           "\",\"grants\":[\"all\"]}]}";
        var malformed = "{\"version\":1,";
        var unsupported = "{\"version\":3,\"integrations\":[]}";
        var oversize = "{\"version\":1,\"integrations\":[],\"padding\":\"" +
                       new string('x', 33 * 1024) + "\"}";
        var wrongV1OptionalType = "{\"version\":1,\"source\":{},\"integrations\":[]}";
        var malformedEscapedText = "{\"version\":1,\"source\":\"\\uD800\",\"integrations\":[]}";
        var duplicateEscapedName = "{\"version\":1,\"ver\\u0073ion\":1,\"integrations\":[]}";
        var oversizedEntries = "{\"version\":1,\"integrations\":[" + JsonSerializer.Serialize(original, JsonOptions) + "," + JsonSerializer.Serialize(replacement, JsonOptions) + "]}";
        var utf16Manifest = "{\"version\":1,\"integrations\":[]}";
        var invalidImports = new[]
        {
            unknownField, caseSpoofed, duplicateVersion, duplicateEntryPath, duplicateV2Trust,
            invalidV2Source, invalidV2Trust, unknownEntry, malformed, unsupported, oversize,
            wrongV1OptionalType, malformedEscapedText, duplicateEscapedName, oversizedEntries
        }.Select(Encoding.UTF8.GetBytes).Concat(new[]
        {
            EncodeUtf16(utf16Manifest, bigEndian: false, withBom: false),
            EncodeUtf16(utf16Manifest, bigEndian: false, withBom: true),
            EncodeUtf16(utf16Manifest, bigEndian: true, withBom: false),
            EncodeUtf16(utf16Manifest, bigEndian: true, withBom: true)
        }).Append(new byte[]
        {
            0x7b, 0x22, 0x76, 0x65, 0x72, 0x73, 0x69, 0x6f, 0x6e, 0x22, 0x3a, 0x31, 0xff, 0x7d
        }).ToArray();

        var invalidDirectory = Path.Combine(root, "invalid-inputs");
        Directory.CreateDirectory(invalidDirectory);
        for (var index = 0; index < invalidImports.Length; index++)
        {
            var inputPath = Path.Combine(invalidDirectory, "invalid-" + index + ".json");
            await File.WriteAllBytesAsync(inputPath, invalidImports[index], token);
            var rejected = await ThrowsJsonAsync(() => Registry.ImportAsync(protectedDirectory, inputPath));
            check(rejected &&
                  (await File.ReadAllBytesAsync(livePath, token)).SequenceEqual(liveBefore) &&
                  (await File.ReadAllBytesAsync(backupPath, token)).SequenceEqual(backupBefore),
                "invalid manifest " + index.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                " is rejected without changing live or backup bytes");
        }

        if (OperatingSystem.IsLinux())
        {
            var linkedInput = Path.Combine(invalidDirectory, "linked-valid.json");
            var regularInput = Path.Combine(invalidDirectory, "regular-valid.json");
            await File.WriteAllBytesAsync(regularInput, exactV2, token);
            File.CreateSymbolicLink(linkedInput, regularInput);
            var linkRejected = false;
            try { await Registry.ImportAsync(protectedDirectory, linkedInput); }
            catch (IOException) { linkRejected = true; }
            check(linkRejected &&
                  (await File.ReadAllBytesAsync(livePath, token)).SequenceEqual(liveBefore) &&
                  (await File.ReadAllBytesAsync(backupPath, token)).SequenceEqual(backupBefore),
                "Linux registry import rejects symlink input without changing live or backup bytes");

            var fifoPath = Path.Combine(invalidDirectory, "manifest.fifo");
            var create = new ProcessStartInfo("/usr/bin/mkfifo") { UseShellExecute = false };
            create.ArgumentList.Add(fifoPath);
            using (var process = Process.Start(create) ?? throw new InvalidOperationException("Cannot create inert FIFO."))
            {
                await process.WaitForExitAsync(token);
                check(process.ExitCode == 0, "the Linux registry FIFO fixture is created");
            }
            // Isolate a synchronous open behind a bounded wait; a regression must
            // fail the suite rather than indefinitely waiting for a FIFO writer.
            var probe = Task.Run(async () =>
            {
                try { await Registry.ImportAsync(protectedDirectory, fifoPath); return false; }
                catch (IOException) { return true; }
            });
            var fifoRejected = await probe.WaitAsync(TimeSpan.FromSeconds(3), token);
            check(fifoRejected &&
                  (await File.ReadAllBytesAsync(livePath, token)).SequenceEqual(liveBefore) &&
                  (await File.ReadAllBytesAsync(backupPath, token)).SequenceEqual(backupBefore),
                "Linux registry import rejects FIFO promptly without changing live or backup bytes");
        }

        // Bad or missing backup data cannot be promoted over otherwise known live bytes.
        var invalidBackupDirectory = Path.Combine(root, "invalid-backup");
        Directory.CreateDirectory(invalidBackupDirectory);
        var stableLive = Encoding.UTF8.GetBytes(
            "{\"version\":2,\"trust\":\"inventory-only\",\"source\":\"local-discovery\",\"integrations\":[]}");
        var invalidBackup = Encoding.UTF8.GetBytes(
            "{\"version\":2,\"trust\":\"authorized\",\"source\":\"local-discovery\",\"integrations\":[]}");
        var badBackups = new[]
        {
            invalidBackup, Encoding.UTF8.GetBytes(malformed), Encoding.UTF8.GetBytes(unsupported),
            Encoding.UTF8.GetBytes(oversize), invalidImports[^1]
        };
        var invalidBackupLivePath = Path.Combine(invalidBackupDirectory, "registry.json");
        var invalidBackupPath = Path.Combine(invalidBackupDirectory, "registry.previous.json");
        await File.WriteAllBytesAsync(invalidBackupLivePath, stableLive, token);
        foreach (var badBackup in badBackups)
        {
            await File.WriteAllBytesAsync(invalidBackupPath, badBackup, token);
            var badBackupRejected = await ThrowsJsonAsync(() => Registry.RestoreExactAsync(invalidBackupDirectory));
            var normalizedRejected = await ThrowsJsonAsync(() => Registry.RestoreAsync(invalidBackupDirectory));
            check(badBackupRejected && normalizedRejected &&
                  (await File.ReadAllBytesAsync(invalidBackupLivePath, token)).SequenceEqual(stableLive) &&
                  (await File.ReadAllBytesAsync(invalidBackupPath, token)).SequenceEqual(badBackup),
                "invalid backup fails both restoration modes without altering live or backup bytes");
        }

        var missingBackupDirectory = Path.Combine(root, "missing-backup");
        Directory.CreateDirectory(missingBackupDirectory);
        var missingBackupLive = Encoding.UTF8.GetBytes(
            "{\"version\":2,\"trust\":\"inventory-only\",\"source\":\"empty\",\"integrations\":[]}");
        await File.WriteAllBytesAsync(Path.Combine(missingBackupDirectory, "registry.json"), missingBackupLive, token);
        var missingBackupRejected = await ThrowsMissingFileAsync(
            () => Registry.RestoreExactAsync(missingBackupDirectory));
        check(missingBackupRejected &&
              (await File.ReadAllBytesAsync(Path.Combine(missingBackupDirectory, "registry.json"), token))
              .SequenceEqual(missingBackupLive) &&
              !File.Exists(Path.Combine(missingBackupDirectory, "registry.previous.json")),
            "missing exact-restore backup cannot alter or invent manifest state");

        await VerifyConcurrentCatalogOperationsAsync(root, original, replacement, exactV2, token, check);
        await VerifyIndependentCrashRecoveryAsync(root, executableName, token, check);
        try
        {
            var restoredPin = GhExecutableIdentity.TryCreate((await Registry.LoadAsync(exactV1Directory)).Single()).Value!;
            check(!legacyPolicy.Authorize(request, restoredPin).Allowed &&
                  legacyPolicy.Authorize(otherRequest, restoredPin).Allowed,
                "exact rollback and imports never convert restored legacy inventory into an implicit execution grant");
            check(await noGrantControl.Policy.AuthenticateAsync(noGrantControl.Digest, token) &&
                  (await noGrantControl.Policy.ListAuthorizedAsync(noGrantControl.Digest, token)).Count == 0 &&
                  await noGrantControl.Policy.AuthorizeAsync(noGrantControl.Digest,
                      noGrantControl.Integration.Id, token) is null &&
                  (await noGrantControl.Policy.AuthorizeAsync(noGrantControl.PositiveDigest, noGrantControl.Integration.Id, token)) == noGrantControl.Integration &&
                  (await File.ReadAllBytesAsync(noGrantControl.GrantsPath, token))
                  .SequenceEqual(noGrantControl.GrantBytes),
                "manifest import and both rollback paths never create scoped authority or rewrite grants");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(noGrantControl.Digest);
            CryptographicOperations.ZeroMemory(noGrantControl.PositiveDigest);
        }
    }

    private static async Task VerifyIndependentCrashRecoveryAsync(
        string root, string executableName, CancellationToken token, Action<bool, string> check)
    {
        var directory = Path.Combine(root, "independent-crash-registry");
        var generationA = new Integration("gh", Path.Combine(directory, "generation-a", executableName), new string('a', 64));
        var generationB = new Integration("gh", Path.Combine(directory, "generation-b", executableName), new string('b', 64));
        var orphan = new Integration("gh", Path.Combine(directory, "orphan", executableName), new string('c', 64));
        var fresh = new Integration("gh", Path.Combine(directory, "fresh", executableName), new string('d', 64));
        await Registry.SaveAsync(directory, generationA);
        await Registry.SaveAsync(directory, generationB);
        var livePath = Path.Combine(directory, "registry.json");
        var backupPath = Path.Combine(directory, "registry.previous.json");
        var liveB = await File.ReadAllBytesAsync(livePath, token);
        var backupA = await File.ReadAllBytesAsync(backupPath, token);
        var rendezvous = Path.Combine(root, "independent-crash-rendezvous");
        Directory.CreateDirectory(rendezvous);
        var stageReady = Path.Combine(rendezvous, "stage.ready");
        var neverRelease = Path.Combine(rendezvous, "stage.release");
        var writerReady = Path.Combine(rendezvous, "writer.ready");
        var exportPath = Path.Combine(rendezvous, "export.json");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));

        using var owner = StartRegistryFixture("--registry-save-stage-fixture", directory, stageReady, neverRelease,
            orphan.ExecutablePath, orphan.Sha256);
        Process? writer = null;
        Process? exporter = null;
        Process? restore = null;
        try
        {
            await RegistryRecoveryTests.WaitForSignalAsync(stageReady, deadline.Token);
            var stagePath = (await RegistryRecoveryTests.ReadSignalAsync(stageReady, deadline.Token)).Trim();
            var stageFullPath = Path.GetFullPath(stagePath);
            var safeStage = Path.GetDirectoryName(stageFullPath) == Path.GetFullPath(directory) &&
                            Path.GetFileName(stageFullPath).StartsWith(".registry-", StringComparison.Ordinal) &&
                            stageFullPath.EndsWith(".tmp", StringComparison.Ordinal) && File.Exists(stageFullPath);
            check(safeStage, "independent stage owner publishes a durable marker for its closed owned stage");

            writer = StartRegistryFixture("--registry-direct-save-fixture", directory, writerReady,
                fresh.ExecutablePath, fresh.Sha256);
            await RegistryRecoveryTests.WaitForSignalAsync(writerReady, deadline.Token);
            check((await RegistryRecoveryTests.ReadSignalAsync(writerReady, deadline.Token)) == "lock-contended" && !writer.HasExited, "independent writer remains blocked while stage owner holds the registry lock");

            exporter = StartRegistryFixture("--registry-export-fixture", directory, exportPath);
            await exporter.WaitForExitAsync(deadline.Token);
            var exportedPrior = exporter.ExitCode == 0 && File.Exists(exportPath) &&
                                (await File.ReadAllBytesAsync(exportPath, deadline.Token)).SequenceEqual(liveB);
            check(exportedPrior && (await File.ReadAllBytesAsync(livePath, deadline.Token)).SequenceEqual(liveB) &&
                  (await File.ReadAllBytesAsync(backupPath, deadline.Token)).SequenceEqual(backupA),
                "independent export sees prior B while owner is paused and writer cannot promote");

            owner.Kill(entireProcessTree: false);
            await owner.WaitForExitAsync(deadline.Token);
            await writer.WaitForExitAsync(deadline.Token);
            check(writer.ExitCode == 0 && (await File.ReadAllBytesAsync(livePath, deadline.Token)).Length > 0,
                "owned child termination releases the lock for an independent writer process");

            var liveFresh = await File.ReadAllBytesAsync(livePath, deadline.Token);
            var backupBytesB = await File.ReadAllBytesAsync(backupPath, deadline.Token);
            var liveCatalog = await Registry.LoadAsync(directory, deadline.Token);
            check(liveCatalog.SequenceEqual([fresh]) && !liveFresh.SequenceEqual(liveB) &&
                  backupBytesB.SequenceEqual(liveB),
                "fresh process promotes D over B and preserves B bytes as backup");

            restore = StartRegistryFixture("--registry-restore-fixture", directory);
            await restore.WaitForExitAsync(deadline.Token);
            check(restore.ExitCode == 0 &&
                  (await File.ReadAllBytesAsync(livePath, deadline.Token)).SequenceEqual(backupBytesB) &&
                  (await File.ReadAllBytesAsync(backupPath, deadline.Token)).SequenceEqual(liveB) &&
                  (await Registry.LoadAsync(directory, deadline.Token)).SequenceEqual([generationB]),
                "independent restore copies exact promoted backup bytes and never imports orphan stage");

            var stages = Directory.GetFiles(directory, ".registry-*.tmp");
            check(stages.Length == 1 && Path.GetFullPath(stages[0]) == stageFullPath,
                "only the owned orphan stage remains and recovery does not promote or delete it");
            check(!File.Exists(Path.Combine(directory, "grants.json")) &&
                  !File.Exists(Path.Combine(directory, "registry.grants.json")),
                "registry crash recovery creates no implicit grant state");
        }
        finally
        {
            foreach (var process in new[] { writer, exporter, restore, owner })
            {
                if (process is null) continue;
                try { if (!process.HasExited) process.Kill(entireProcessTree: false); }
                catch (InvalidOperationException) { }
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { }
                process.Dispose();
            }
        }
    }

    private static Process StartRegistryFixture(params string[] arguments)
    {
        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Test host path is unavailable.");
        var start = new ProcessStartInfo(processPath)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start owned registry fixture process.");
    }

    private static async Task VerifyExactRestoreAsync(
        Action<bool, string> check,
        string directory,
        byte[] rawSnapshot,
        Integration replacement,
        CancellationToken token,
        bool isLegacyV1,
        string description)
    {
        await PrepareBackupAsync(directory, rawSnapshot, replacement, token);
        var livePath = Path.Combine(directory, "registry.json");
        var backupPath = Path.Combine(directory, "registry.previous.json");
        var backupBefore = await File.ReadAllBytesAsync(backupPath, token);
        check(backupBefore.SequenceEqual(rawSnapshot),
            "save staged the exact original snapshot as rollback backup");
        await Registry.RestoreExactAsync(directory);
        var liveAfter = await File.ReadAllBytesAsync(livePath, token);
        var backupAfter = await File.ReadAllBytesAsync(backupPath, token);
        var exactBytesKept = liveAfter.SequenceEqual(rawSnapshot) && backupAfter.SequenceEqual(backupBefore);
        if (isLegacyV1)
        {
            using var normalized = JsonDocument.Parse(await Registry.ExportAsync(directory));
            check(exactBytesKept &&
                  normalized.RootElement.GetProperty("version").GetInt32() == 2 &&
                  normalized.RootElement.GetProperty("trust").GetString() == "inventory-only" &&
                  normalized.RootElement.GetProperty("source").GetString() == "legacy",
                description + "; normalized export strips legacy trust");
        }
        else
        {
            check(exactBytesKept, description);
        }

        // Repeated restore is idempotent byte-for-byte and never consumes backup.
        await Registry.RestoreExactAsync(directory);
        check((await File.ReadAllBytesAsync(livePath, token)).SequenceEqual(rawSnapshot) &&
              (await File.ReadAllBytesAsync(backupPath, token)).SequenceEqual(backupBefore),
            "repeated exact restore preserves both the same live bytes and backup bytes");
    }

    private static async Task PrepareBackupAsync(
        string directory,
        byte[] rawSnapshot,
        Integration replacement,
        CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory, "registry.json"), rawSnapshot, token);
        await Registry.SaveAsync(directory, replacement);
    }

    private static async Task VerifyConcurrentCatalogOperationsAsync(
        string root,
        Integration original,
        Integration replacement,
        byte[] validSnapshot,
        CancellationToken token,
        Action<bool, string> check)
    {
        var directory = Path.Combine(root, "concurrent-registry");
        await PrepareBackupAsync(directory, validSnapshot, replacement, token);
        var integrations = Enumerable.Range(0, 4)
            .Select(index => new Integration("gh",
                Path.GetFullPath(Path.Combine(root, "writer-" + index,
                    OperatingSystem.IsWindows() ? "gh.exe" : "gh")),
                ((char)('c' + index)).ToString().PadLeft(64, (char)('c' + index))))
            .ToArray();
        var stageReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStage = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var live = Path.Combine(directory, "registry.json");
        var backupPath = Path.Combine(directory, "registry.previous.json");
        var beforeLive = await File.ReadAllBytesAsync(live, token);
        var beforeBackup = await File.ReadAllBytesAsync(backupPath, token);
        var importPath = Path.Combine(root, "concurrent-import.json");
        var importSource = Path.Combine(root, "concurrent-import-source");
        await Registry.SaveAsync(importSource, integrations[1]);
        await File.WriteAllBytesAsync(importPath, Encoding.UTF8.GetBytes(await Registry.ExportAsync(importSource)), token);
        var heldWriter = Registry.SaveAsync(directory, integrations[0], _ =>
        {
            stageReached.TrySetResult(true);
            return releaseStage.Task;
        });
        Task? restore = null;
        Task? import = null;
        try
        {
            await stageReached.Task.WaitAsync(token);
            restore = Registry.RestoreExactAsync(directory);
            import = Registry.ImportAsync(directory, importPath);
            using var document = JsonDocument.Parse(await Registry.ExportAsync(directory));
            check(!heldWriter.IsCompleted && !restore.IsCompleted && !import.IsCompleted &&
                  (await File.ReadAllBytesAsync(live, token)).SequenceEqual(beforeLive) &&
                  (await File.ReadAllBytesAsync(backupPath, token)).SequenceEqual(beforeBackup) &&
                  (await Registry.LoadAsync(directory)).SequenceEqual([replacement]) &&
                  document.RootElement.GetProperty("version").GetInt32() == 2,
                "restore and import wait for the real staged writer; concurrent export sees the previous promoted state");
        }
        finally
        {
            releaseStage.TrySetResult(true);
        }

        await heldWriter.WaitAsync(token);
        await Task.WhenAll(restore!, import!).WaitAsync(token);
        var loaded = await Registry.LoadAsync(directory);
        using var exported = JsonDocument.Parse(await Registry.ExportAsync(directory));
        var backup = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(directory, "registry.previous.json"), token));
        using (backup)
        {
            check(loaded.Count == 1 && (loaded[0] == integrations[0] || loaded[0] == integrations[1]) &&
                  GhExecutableIdentity.TryCreate(loaded[0]).IsValid &&
                  exported.RootElement.GetProperty("version").GetInt32() == 2 &&
                  backup.RootElement.GetProperty("version").GetInt32() is 1 or 2,
                "concurrent writes, exports and exact restore retain valid bounded live and backup manifests");
        }
    }

    private static async Task<NoGrantControl> CreateNoImplicitScopedGrantControlAsync(
        string root,
        Integration integration,
        CancellationToken token,
        Action<bool, string> check)
    {
        var catalogPath = Path.Combine(root, "separate-scoped-catalog.json");
        var grantsPath = Path.Combine(root, "separate-scoped-grants.json");
        check(await ScopedIntegrationCatalog.InitializeAsync(catalogPath, token),
            "separate scoped catalog initializes independently of a registry manifest");
        var integrationDescriptor = await ScopedIntegrationCatalog.RegisterAsync(
            catalogPath, "manifest-check", ScopedIntegrationCatalog.GitHubRepositoryMetadataKind,
            integration.ExecutablePath, integration.Sha256, "fixture-account", "fixture-owner", "fixture-repo", token)
            ?? throw new InvalidOperationException("Could not create the separate inert integration descriptor.");
        check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, integrationDescriptor.Id, true, token),
            "explicit separate catalog entry can be enabled for the no-grant control");
        var digest = ScopedHttp.TokenDigest(new string('C', 64))!;
        var positiveDigest = ScopedHttp.TokenDigest(new string('D', 64))!;
        var expiry = DateTimeOffset.UtcNow.AddMinutes(10).UtcDateTime.ToString(
            "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var grantBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            clients = new[]
            {
                new { id = "manifest-no-scope", tokenDigest = Convert.ToHexString(digest).ToLowerInvariant(),
                    expiresUtc = expiry, scopes = Array.Empty<object>() },
                new { id = "manifest-positive", tokenDigest = Convert.ToHexString(positiveDigest).ToLowerInvariant(),
                    expiresUtc = expiry, scopes = new object[] { new { id = integrationDescriptor.Id,
                        generation = integrationDescriptor.Generation.ToString("N"),
                        scopeFingerprint = integrationDescriptor.ScopeFingerprint } } }
            }
        });
        await File.WriteAllBytesAsync(grantsPath, grantBytes, token);
        var policy = new ScopedIntegrationPolicy(catalogPath, grantsPath, TimeProvider.System);
        check(await policy.AuthenticateAsync(digest, token) &&
              (await policy.ListAuthorizedAsync(digest, token)).Count == 0 &&
              await policy.AuthorizeAsync(digest, integrationDescriptor.Id, token) is null &&
              await policy.AuthorizeAsync(positiveDigest, integrationDescriptor.Id, token) == (integrationDescriptor with { Enabled = true }),
            "valid bearer without a scope cannot use the matching enabled catalog entry; exact separate grant is a positive control");
        return new NoGrantControl(grantsPath, grantBytes, policy, integrationDescriptor with { Enabled = true }, digest, positiveDigest);
    }

    private sealed record NoGrantControl(
        string GrantsPath,
        byte[] GrantBytes,
        ScopedIntegrationPolicy Policy,
        ScopedIntegration Integration,
        byte[] Digest,
        byte[] PositiveDigest);

    private static async Task<bool> ThrowsJsonAsync(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (JsonException)
        {
            return true;
        }

        return false;
    }

    private static async Task<bool> ThrowsMissingFileAsync(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (FileNotFoundException)
        {
            return true;
        }

        return false;
    }

    private static byte[] EncodeUtf16(string text, bool bigEndian, bool withBom)
    {
        var body = new UnicodeEncoding(bigEndian, byteOrderMark: false, throwOnInvalidBytes: true).GetBytes(text);
        if (!withBom)
            return body;
        byte[] bom = bigEndian ? [0xFE, 0xFF] : [0xFF, 0xFE];
        return [.. bom, .. body];
    }

    private static string EscapeJson(string value) =>
        JsonSerializer.Serialize(value)[1..^1];
}
