using System.Diagnostics;
using System.Text.Json;
using AnythingBridge;

internal static class RegistryRecoveryTests
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        var executableName = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        var previous = new Integration("gh", Path.Combine(root, "previous", executableName), new string('a', 64));
        var replacement = new Integration("gh", Path.Combine(root, "replacement", executableName), new string('b', 64));
        var legacy = Path.Combine(root, "legacy-registry");
        Directory.CreateDirectory(legacy);
        await File.WriteAllTextAsync(
            Path.Combine(legacy, "registry.json"),
            JsonSerializer.Serialize(new
            {
                version = 1,
                source = "unrecognized-legacy-source",
                trust = "authorized",
                integrations = new[] { previous }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        using (var exported = JsonDocument.Parse(await Registry.ExportAsync(legacy)))
        {
            var catalog = exported.RootElement;
            check(catalog.GetProperty("version").GetInt32() == 2 &&
                  catalog.GetProperty("source").GetString() == "legacy" &&
                  catalog.GetProperty("trust").GetString() == "inventory-only",
                "legacy export normalizes provenance while advancing to version 2");
        }

        var roundTrip = Path.Combine(root, "legacy-roundtrip");
        await Registry.ImportAsync(roundTrip, Path.Combine(legacy, "registry.json"));
        using (var imported = JsonDocument.Parse(await Registry.ExportAsync(roundTrip)))
        {
            var catalog = imported.RootElement;
            check((await Registry.LoadAsync(roundTrip)).SequenceEqual([previous]) &&
                  catalog.GetProperty("source").GetString() == "import" &&
                  catalog.GetProperty("trust").GetString() == "inventory-only",
                "legacy manifest imports as inventory only");
        }

        var recoverable = Path.Combine(root, "recoverable-registry");
        Directory.CreateDirectory(recoverable);
        await File.WriteAllTextAsync(
            Path.Combine(recoverable, "registry.json"),
            JsonSerializer.Serialize(new { version = 1, integrations = new[] { previous } },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await Registry.SaveAsync(recoverable, replacement);
        check((await Registry.LoadAsync(recoverable)).SequenceEqual([replacement]),
            "saving over a valid version 1 catalog advances the live catalog");

        await Registry.RestoreAsync(recoverable);
        check((await Registry.LoadAsync(recoverable)).SequenceEqual([previous]),
            "restore reads a version 1 backup and recovers its inventory");
        using (var restored = JsonDocument.Parse(await Registry.ExportAsync(recoverable)))
        {
            check(restored.RootElement.GetProperty("version").GetInt32() == 2 &&
                  restored.RootElement.GetProperty("source").GetString() == "restore" &&
                  restored.RootElement.GetProperty("trust").GetString() == "inventory-only",
                "restoration writes a current-schema inventory catalog");
        }

        await Registry.RestoreAsync(recoverable);
        check((await Registry.LoadAsync(recoverable)).SequenceEqual([previous]),
            "repeated restore keeps the durable backup available");
        await File.WriteAllTextAsync(Path.Combine(recoverable, "registry.json"), "corrupt live catalog");
        await Registry.RestoreAsync(recoverable);
        check((await Registry.LoadAsync(recoverable)).SequenceEqual([previous]),
            "durable backup restores inventory after live catalog corruption");

        await VerifyTwoProcessGenerationsAsync(check, root, executableName);
        await VerifyOrphanedStagingRecoveryAsync(check, root, executableName);
    }

    private static async Task VerifyTwoProcessGenerationsAsync(
        Action<bool, string> check,
        string root,
        string executableName)
    {
        var directory = Path.Combine(root, "two-process-registry");
        var initial = new Integration("gh", Path.Combine(directory, "initial", executableName), new string('c', 64));
        var writerA = new Integration("gh", Path.Combine(directory, "writer-a", executableName), new string('d', 64));
        var writerB = new Integration("gh", Path.Combine(directory, "writer-b", executableName), new string('e', 64));
        await Registry.SaveAsync(directory, initial);

        var release = Path.Combine(directory, "release");
        var readyA = Path.Combine(directory, "writer-a.ready");
        var readyB = Path.Combine(directory, "writer-b.ready");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var processA = StartWriter(directory, readyA, release, writerA);
        using var processB = StartWriter(directory, readyB, release, writerB);
        var outputA = processA.StandardOutput.ReadToEndAsync(deadline.Token);
        var errorA = processA.StandardError.ReadToEndAsync(deadline.Token);
        var outputB = processB.StandardOutput.ReadToEndAsync(deadline.Token);
        var errorB = processB.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            while (!File.Exists(readyA) || !File.Exists(readyB))
                await Task.Delay(20, deadline.Token);
            await File.WriteAllTextAsync(release, "start", deadline.Token);
            await Task.WhenAll(
                processA.WaitForExitAsync(deadline.Token),
                processB.WaitForExitAsync(deadline.Token),
                outputA, errorA, outputB, errorB);
        }
        catch
        {
            TryStop(processA);
            TryStop(processB);
            throw;
        }

        var bothWritersCompleted = processA.ExitCode == 0 && processB.ExitCode == 0;
        check(bothWritersCompleted, "two independent registry writer processes complete successfully");
        if (!bothWritersCompleted)
            return;

        var live = (await Registry.LoadAsync(directory)).SingleOrDefault();
        var backupPath = Path.Combine(directory, "registry.previous.json");
        var backup = await ReadCatalogAsync(backupPath);
        var backupIntegration = backup.GetProperty("integrations").EnumerateArray()
            .Select(item => item.Deserialize<Integration>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))
            .SingleOrDefault();
        var liveIsWriter = live == writerA || live == writerB;
        var backupIsOtherWriter = live == writerA && backupIntegration == writerB ||
                                  live == writerB && backupIntegration == writerA;
        check(liveIsWriter && backupIsOtherWriter &&
              backup.GetProperty("source").GetString() == "local-discovery" &&
              backup.GetProperty("trust").GetString() == "inventory-only",
            "the serialized live generation and backup are the two distinct writer results");

        await Registry.RestoreAsync(directory);
        var restored = (await Registry.LoadAsync(directory)).SingleOrDefault();
        using var restoredCatalog = JsonDocument.Parse(await Registry.ExportAsync(directory));
        check(restored == backupIntegration &&
              restoredCatalog.RootElement.GetProperty("source").GetString() == "restore" &&
              restoredCatalog.RootElement.GetProperty("trust").GetString() == "inventory-only",
            "restore selects the immediately previous process generation without granting trust");
    }

    private static async Task VerifyOrphanedStagingRecoveryAsync(
        Action<bool, string> check,
        string root,
        string executableName)
    {
        var directory = Path.Combine(root, "orphaned-staging-registry");
        var generationA = new Integration("gh", Path.Combine(directory, "generation-a", executableName), new string('a', 64));
        var generationB = new Integration("gh", Path.Combine(directory, "generation-b", executableName), new string('b', 64));
        var generationC = new Integration("gh", Path.Combine(directory, "pending-c", executableName), new string('f', 64));
        var generationD = new Integration("gh", Path.Combine(directory, "fresh-writer", executableName), new string('d', 64));

        await Registry.SaveAsync(directory, generationA);
        await Registry.SaveAsync(directory, generationB);
        var initialLive = (await Registry.LoadAsync(directory)).SingleOrDefault();
        var initialBackup = await ReadCatalogAsync(Path.Combine(directory, "registry.previous.json"));
        var initialBackupIntegration = initialBackup.GetProperty("integrations").EnumerateArray()
            .Select(item => item.Deserialize<Integration>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))
            .SingleOrDefault();
        check(initialLive == generationB && initialBackupIntegration == generationA,
            "orphaned-stage fixture seeds promoted generation B with promoted backup A");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var process = StartStagingWriter(directory);
        string? stagedFileName;
        string error;
        try
        {
            var errorTask = process.StandardError.ReadToEndAsync(deadline.Token);
            stagedFileName = await process.StandardOutput.ReadLineAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            error = await errorTask;
        }
        catch
        {
            TryStop(process);
            throw;
        }

        var childCompleted = process.ExitCode == 0 && string.IsNullOrWhiteSpace(error) &&
                             !string.IsNullOrWhiteSpace(stagedFileName);
        check(childCompleted,
            "child staging fixture closes pending generation C under the registry lock and signals completion");
        if (!childCompleted)
            return;

        var pendingName = stagedFileName!.Trim();
        var pendingPath = Path.Combine(directory, pendingName);
        var safePendingName = Path.GetFileName(pendingName) == pendingName &&
                              pendingName.StartsWith(".registry-", StringComparison.Ordinal) &&
                              pendingName.EndsWith(".tmp", StringComparison.Ordinal);
        check(safePendingName && File.Exists(pendingPath),
            "child leaves one closed orphaned registry stage file");
        if (!safePendingName || !File.Exists(pendingPath))
            return;

        using (var pending = JsonDocument.Parse(await File.ReadAllTextAsync(pendingPath, deadline.Token)))
        {
            var pendingCatalog = pending.RootElement;
            var pendingIntegrations = pendingCatalog.GetProperty("integrations").EnumerateArray()
                .Select(item => item.Deserialize<Integration>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))
                .SingleOrDefault();
            check(pendingCatalog.GetProperty("version").GetInt32() == 2 &&
                  pendingCatalog.GetProperty("trust").GetString() == "inventory-only" &&
                  pendingCatalog.GetProperty("source").GetString() == "local-discovery" &&
                  pendingIntegrations == generationC,
                "orphaned pending stage contains C while preserving inventory-only metadata");
        }

        var liveAfterStage = (await Registry.LoadAsync(directory)).SingleOrDefault();
        var backupAfterStage = await ReadCatalogAsync(Path.Combine(directory, "registry.previous.json"));
        var backupAfterStageIntegration = backupAfterStage.GetProperty("integrations").EnumerateArray()
            .Select(item => item.Deserialize<Integration>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))
            .SingleOrDefault();
        check(liveAfterStage == generationB && backupAfterStageIntegration == generationA &&
              liveAfterStage != generationC && backupAfterStageIntegration != generationC,
            "restart read ignores orphaned C and distinguishes promoted live B from backup A");

        await Registry.SaveAsync(directory, generationD).WaitAsync(deadline.Token);
        var liveAfterFreshWrite = (await Registry.LoadAsync(directory)).SingleOrDefault();
        var backupAfterFreshWrite = await ReadCatalogAsync(Path.Combine(directory, "registry.previous.json"));
        var backupAfterFreshWriteIntegration = backupAfterFreshWrite.GetProperty("integrations").EnumerateArray()
            .Select(item => item.Deserialize<Integration>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))
            .SingleOrDefault();
        check(liveAfterFreshWrite == generationD && backupAfterFreshWriteIntegration == generationB,
            "fresh writer proceeds after the staging child exits and promotes D over B");

        await Registry.RestoreAsync(directory);
        var restored = (await Registry.LoadAsync(directory)).SingleOrDefault();
        check(restored == generationB && restored != generationC && File.Exists(pendingPath),
            "rollback selects promoted B rather than orphaned C and leaves staging evidence intact");
    }

    internal static async Task<string> StageOrphanedGenerationAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        await using var fileLock = new FileStream(
            Path.Combine(directory, ".registry.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var executableName = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        var pending = new Integration("gh", Path.Combine(directory, "pending-c", executableName), new string('f', 64));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                version = 2,
                trust = "inventory-only",
                source = "local-discovery",
                integrations = new[] { pending }
            },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var pendingPath = Path.Combine(directory, $".registry-{Guid.NewGuid():N}.tmp");
        await using (var stream = new FileStream(pendingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await stream.WriteAsync(bytes);
            stream.Flush(flushToDisk: true);
        }

        return Path.GetFileName(pendingPath);
    }

    private static Process StartStagingWriter(string directory)
    {
        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Test host path is unavailable.");
        var start = new ProcessStartInfo(processPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--registry-stage-fixture");
        start.ArgumentList.Add(directory);

        return Process.Start(start) ?? throw new InvalidOperationException("Could not start registry staging fixture process.");
    }

    private static Process StartWriter(string directory, string readyPath, string releasePath, Integration integration)
    {
        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Test host path is unavailable.");
        var start = new ProcessStartInfo(processPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        foreach (var argument in new[]
                 {
                     "--registry-write-fixture", directory, readyPath, releasePath,
                     integration.ExecutablePath, integration.Sha256
                 })
            start.ArgumentList.Add(argument);

        return Process.Start(start) ?? throw new InvalidOperationException("Could not start registry fixture process.");
    }

    private static async Task<JsonElement> ReadCatalogAsync(string path)
    {
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        return document.RootElement.Clone();
    }

    private static void TryStop(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The fixture process may exit while the timeout stops the test.
        }
    }
}
