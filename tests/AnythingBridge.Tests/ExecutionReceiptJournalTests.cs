using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class ExecutionReceiptJournalTests
{
    private const string JournalFileName = "execution-receipts.bin";
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(20);

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        var pin = await ResolveRuntimeHostPinAsync();
        var fixtureRoot = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "execution-receipt-fixtures")));
        var trustedDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "trusted"));
        var markerPath = Path.Combine(fixtureRoot, "dispatch-markers.txt");
        var clientA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        var interruptedOperation = Guid.NewGuid();
        var completedOperation = Guid.NewGuid();
        var laterOperation = Guid.NewGuid();

        var stageExit = await RunFixtureProcessAsync(pin,
            "--execution-receipt-stage-fixture", trustedDirectory, markerPath,
            clientA.ToString("N"), clientB.ToString("N"),
            interruptedOperation.ToString("N"), completedOperation.ToString("N"));

        check(stageExit == 0, "first receipt process exits without disposing one pending and one completed operation");
        check(ReadMarkers(markerPath).SequenceEqual(new[]
        {
            interruptedOperation.ToString("N"),
            completedOperation.ToString("N")
        }), "first process records exactly its two inert dispatches");

        var journalPath = Path.Combine(trustedDirectory, JournalFileName);
        var beforeCreate = File.ReadAllBytes(journalPath);
        var duplicateCreateRejected = false;
        try
        {
            using var unexpected = ExecutionReceiptJournal.CreateNew(trustedDirectory);
        }
        catch (IOException)
        {
            duplicateCreateRejected = true;
        }
        check(duplicateCreateRejected && beforeCreate.SequenceEqual(File.ReadAllBytes(journalPath)),
            "explicit initialization cannot overwrite an existing journal");

        var recoveryExit = await RunFixtureProcessAsync(pin,
            "--execution-receipt-recover-fixture", trustedDirectory, markerPath,
            clientA.ToString("N"), clientB.ToString("N"), interruptedOperation.ToString("N"),
            completedOperation.ToString("N"), laterOperation.ToString("N"));

        check(recoveryExit == 0,
            "fresh process recovers pending as interrupted, isolates clients, and rejects duplicates");
        check(ReadMarkers(markerPath).SequenceEqual(new[]
        {
            interruptedOperation.ToString("N"),
            completedOperation.ToString("N"),
            laterOperation.ToString("N")
        }), "denied retries add no marker and a distinct authorized client operation dispatches exactly once");

        var persistedExit = await RunFixtureProcessAsync(pin,
            "--execution-receipt-verify-fixture", trustedDirectory, markerPath,
            clientA.ToString("N"), clientB.ToString("N"), interruptedOperation.ToString("N"),
            completedOperation.ToString("N"), laterOperation.ToString("N"));

        check(persistedExit == 0, "another fresh process observes interrupted and completed receipts from disk");
        check(ReadMarkers(markerPath).SequenceEqual(new[]
        {
            interruptedOperation.ToString("N"),
            completedOperation.ToString("N"),
            laterOperation.ToString("N")
        }), "reopen never redispatches prior operations");

        var missingDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "missing-journal"));
        var missingExit = await RunFixtureProcessAsync(pin, "--execution-receipt-missing-fixture", missingDirectory);
        check(missingExit == 0 && !File.Exists(Path.Combine(missingDirectory, JournalFileName)),
            "opening an existing directory without a journal fails closed without creating storage");

        var corruptDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "corrupt-copy"));
        var corruptPath = Path.Combine(corruptDirectory, JournalFileName);
        var validBytes = File.ReadAllBytes(journalPath);
        if (validBytes.Length < 2)
            throw new InvalidDataException("Receipt fixture is unexpectedly small.");
        // Preserve the real receipt journal. Modify only a disposable copy, first
        // with a torn record and then a same-length checksum mismatch.
        await File.WriteAllBytesAsync(corruptPath, validBytes[..^1]);
        SetPrivateFile(corruptPath);
        var truncated = File.ReadAllBytes(corruptPath);
        var corruptExit = await RunFixtureProcessAsync(pin,
            "--execution-receipt-corrupt-fixture", corruptDirectory);
        check(corruptExit == 0 && truncated.SequenceEqual(File.ReadAllBytes(corruptPath)),
            "fresh process rejects truncated storage without changing the bytes");

        var mismatched = (byte[])validBytes.Clone();
        mismatched[^1] ^= 1;
        await File.WriteAllBytesAsync(corruptPath, mismatched);
        var mismatchExit = await RunFixtureProcessAsync(pin,
            "--execution-receipt-corrupt-fixture", corruptDirectory);
        check(mismatchExit == 0 && mismatched.SequenceEqual(File.ReadAllBytes(corruptPath)),
            "fresh process rejects a full-size corrupt record without repairing it");
        await File.WriteAllBytesAsync(corruptPath, Array.Empty<byte>());
        var emptyExit = await RunFixtureProcessAsync(pin, "--execution-receipt-corrupt-fixture", corruptDirectory);
        check(emptyExit == 0 && new FileInfo(corruptPath).Length == 0,
            "fresh process rejects empty existing storage instead of initializing it");
        check(validBytes.SequenceEqual(File.ReadAllBytes(journalPath)),
            "rejected corrupt fixtures never modify the original journal");

        var lockDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "held-open"));
        using (var heldJournal = ExecutionReceiptJournal.CreateNew(lockDirectory))
        {
            var lockOperation = Guid.NewGuid();
            check(heldJournal.TryBegin(clientA, lockOperation),
                "lock fixture holds a live pending receipt");
            var lockExit = await RunFixtureProcessAsync(pin, "--execution-receipt-lock-fixture", lockDirectory);
            check(lockExit == 0 && heldJournal.GetState(clientA, lockOperation) == ExecutionReceiptState.Pending,
                "another OS process cannot recover a journal while its owner holds it open");
            check(heldJournal.TryComplete(clientA, lockOperation),
                "original owner can still complete the live operation");
        }

        // Capacity must reserve terminal records for every pending operation,
        // even when no operation has completed before the next process/session.
        var fullDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "capacity"));
        var pendingIds = Enumerable.Range(0, 64).Select(_ => Guid.NewGuid()).ToArray();
        using (var full = ExecutionReceiptJournal.CreateNew(fullDirectory))
        {
            check(pendingIds.All(id => full.TryBegin(clientA, id)),
                "journal admits its bounded 64 operations with each terminal slot reserved");
            check(!full.TryBegin(clientA, Guid.NewGuid()), "journal denies a new operation at capacity");
        }
        using (var full = ExecutionReceiptJournal.Open(fullDirectory))
        {
            check(pendingIds.All(id => full.GetState(clientA, id) == ExecutionReceiptState.Interrupted),
                "bounded journal can recover every pending receipt at full capacity");
            check(!full.TryBegin(clientB, Guid.NewGuid()) && !full.TryBegin(clientA, pendingIds[0]),
                "recovered full journal refuses new and duplicate operations without discarding records");
        }
    }

    internal static int? TryRunFixture(string[] args)
    {
        if (args is ["--execution-receipt-stage-fixture", var directory, var marker,
                var stageA, var stageB, var stagePending, var stageCompleted])
            return RunStageFixture(directory, marker, ParseId(stageA), ParseId(stageB),
                ParseId(stagePending), ParseId(stageCompleted));

        if (args is ["--execution-receipt-recover-fixture", var recoveryDirectory, var recoveryMarker,
                var recoveryA, var recoveryB, var recoveryPending, var recoveryCompleted, var recoveryNew])
            return RunRecoveryFixture(recoveryDirectory, recoveryMarker, ParseId(recoveryA), ParseId(recoveryB),
                ParseId(recoveryPending), ParseId(recoveryCompleted), ParseId(recoveryNew));

        if (args is ["--execution-receipt-verify-fixture", var verifyDirectory, var verifyMarker,
                var verifyA, var verifyB, var verifyPending, var verifyCompleted, var verifyNew])
            return RunVerifyFixture(verifyDirectory, verifyMarker, ParseId(verifyA), ParseId(verifyB),
                ParseId(verifyPending), ParseId(verifyCompleted), ParseId(verifyNew));

        if (args is ["--execution-receipt-missing-fixture", var missingDirectory])
            return RunMissingFixture(missingDirectory);
        if (args is ["--execution-receipt-corrupt-fixture", var corruptDirectory])
            return RunCorruptFixture(corruptDirectory);
        if (args is ["--execution-receipt-lock-fixture", var lockedDirectory])
            return RunLockFixture(lockedDirectory);
        return null;
    }

    private static int RunStageFixture(string directory, string markerPath,
        Guid clientA, Guid clientB, Guid pendingOperation, Guid completedOperation)
    {
        using var journal = ExecutionReceiptJournal.CreateNew(directory);
        if (!TryDispatch(journal, clientA, pendingOperation, markerPath, clientA, clientB) ||
            !TryDispatch(journal, clientA, completedOperation, markerPath, clientA, clientB) ||
            !journal.TryComplete(clientA, completedOperation) ||
            journal.GetState(clientA, pendingOperation) != ExecutionReceiptState.Pending ||
            journal.GetState(clientA, completedOperation) != ExecutionReceiptState.Completed)
            return 10;

        // This subprocess deliberately exits after durable writes without running
        // the using-finally. The next process must recover, not replay, the receipt.
        Environment.Exit(0);
        return 0;
    }

    private static int RunRecoveryFixture(string directory, string markerPath,
        Guid clientA, Guid clientB, Guid pendingOperation, Guid completedOperation, Guid laterOperation)
    {
        using var journal = ExecutionReceiptJournal.Open(directory);
        if (journal.GetState(clientA, pendingOperation) != ExecutionReceiptState.Interrupted ||
            journal.GetState(clientA, completedOperation) != ExecutionReceiptState.Completed)
            return 20;

        if (journal.GetState(clientB, pendingOperation) is not null ||
            journal.GetState(clientB, completedOperation) is not null ||
            journal.GetState(clientB, Guid.NewGuid()) is not null ||
            journal.TryComplete(clientB, pendingOperation) ||
            journal.TryComplete(clientB, completedOperation) ||
            TryDispatch(journal, clientB, pendingOperation, markerPath, clientA, clientB) ||
            TryDispatch(journal, clientB, completedOperation, markerPath, clientA, clientB))
            return 21;

        if (TryDispatch(journal, clientA, pendingOperation, markerPath, clientA, clientB) ||
            journal.TryComplete(clientA, pendingOperation) ||
            TryDispatch(journal, clientA, completedOperation, markerPath, clientA, clientB) ||
            journal.TryComplete(clientA, completedOperation))
            return 22;

        if (!ReadMarkers(markerPath).SequenceEqual(new[]
            { pendingOperation.ToString("N"), completedOperation.ToString("N") }))
            return 23;

        // The caller (not the journal) authenticates and pre-authorizes synthetic B.
        if (!TryDispatch(journal, clientB, laterOperation, markerPath, clientA, clientB) ||
            journal.GetState(clientA, laterOperation) is not null ||
            journal.TryComplete(clientA, laterOperation) ||
            !journal.TryComplete(clientB, laterOperation) ||
            TryDispatch(journal, clientB, laterOperation, markerPath, clientA, clientB) ||
            TryDispatch(journal, clientA, laterOperation, markerPath, clientA, clientB))
            return 24;
        return 0;
    }

    private static int RunVerifyFixture(string directory, string markerPath,
        Guid clientA, Guid clientB, Guid pendingOperation, Guid completedOperation, Guid laterOperation)
    {
        using var journal = ExecutionReceiptJournal.Open(directory);
        if (journal.GetState(clientA, pendingOperation) != ExecutionReceiptState.Interrupted ||
            journal.GetState(clientA, completedOperation) != ExecutionReceiptState.Completed ||
            journal.GetState(clientB, laterOperation) != ExecutionReceiptState.Completed ||
            journal.GetState(clientB, pendingOperation) is not null ||
            journal.GetState(clientA, laterOperation) is not null)
            return 30;

        return ReadMarkers(markerPath).SequenceEqual(new[]
            { pendingOperation.ToString("N"), completedOperation.ToString("N"), laterOperation.ToString("N") })
            ? 0 : 31;
    }

    private static int RunMissingFixture(string directory)
    {
        try
        {
            using var unexpected = ExecutionReceiptJournal.Open(directory);
            return 40;
        }
        catch (IOException)
        {
            return File.Exists(Path.Combine(directory, JournalFileName)) ? 41 : 0;
        }
    }

    private static int RunCorruptFixture(string directory)
    {
        var path = Path.Combine(directory, JournalFileName);
        var before = File.ReadAllBytes(path);
        try
        {
            using var unexpected = ExecutionReceiptJournal.Open(directory);
            return 50;
        }
        catch (InvalidDataException)
        {
            return before.SequenceEqual(File.ReadAllBytes(path)) ? 0 : 51;
        }
    }

    private static int RunLockFixture(string directory)
    {
        try
        {
            using var unexpected = ExecutionReceiptJournal.Open(directory);
            return 60;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static bool TryDispatch(ExecutionReceiptJournal journal, Guid clientId, Guid operationId,
        string markerPath, Guid authorizedClientA, Guid authorizedClientB)
    {
        if ((clientId != authorizedClientA && clientId != authorizedClientB) ||
            !journal.TryBegin(clientId, operationId))
            return false;
        var bytes = Encoding.ASCII.GetBytes(operationId.ToString("N") + Environment.NewLine);
        using var stream = new FileStream(markerPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
        return true;
    }

    private static string[] ReadMarkers(string markerPath) =>
        File.Exists(markerPath) ? File.ReadAllLines(markerPath, Encoding.ASCII) : [];

    private static Guid ParseId(string value) => Guid.ParseExact(value, "N");

    private static async Task<int> RunFixtureProcessAsync(DotnetSdkHostPin pin, params string[] fixtureArguments)
    {
        var startInfo = DotnetSdkHostProbe.CreateStartInfo(pin);
        startInfo.ArgumentList.Clear();
        startInfo.ArgumentList.Add(typeof(ExecutionReceiptJournalTests).Assembly.Location);
        foreach (var argument in fixtureArguments)
            startInfo.ArgumentList.Add(argument);
        using var deadline = new CancellationTokenSource(ProcessTimeout);
        // The production runner has bounded capture, cancellation, and owned-process
        // cleanup. It runs only our locally pinned test assembly in this fixture.
        var capture = await new DotnetSdkProcessRunner().RunAsync(pin, startInfo, deadline.Token);
        if (capture.FailureCode is not null)
            throw new InvalidOperationException("Receipt fixture process failed to run: " + capture.FailureCode);
        if (capture.ExitCode != 0)
            throw new InvalidOperationException($"Receipt fixture {fixtureArguments[0]} failed ({capture.ExitCode}): {capture.StandardError}");
        return capture.ExitCode;
    }

    private static async Task<DotnetSdkHostPin> ResolveRuntimeHostPinAsync()
    {
        var runtimeDirectory = ResolvePhysicalPath(RuntimeEnvironment.GetRuntimeDirectory());
        var dotnetRoot = new DirectoryInfo(runtimeDirectory).Parent?.Parent?.Parent
            ?? throw new InvalidOperationException("Could not derive the active dotnet root.");
        var hostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var hostPath = ResolvePhysicalPath(Path.Combine(dotnetRoot.FullName, hostName));
        await using var stream = new FileStream(hostPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
        return await DotnetSdkHostPin.TryCreateAsync(hostPath, digest)
            ?? throw new InvalidOperationException("The active runtime dotnet host could not be pinned.");
    }

    private static string CreatePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return Path.GetFullPath(path);
    }

    private static void SetPrivateFile(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    // Resolve fixture-only OS aliases; this does not loosen the production journal or executable pin.
    private static string ResolvePhysicalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new IOException("Fixture path is not absolute.");
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath) ?? throw new IOException("Fixture path is not rooted.");
        var current = root;
        foreach (var segment in fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(current, segment);
            var attributes = File.GetAttributes(candidate);
            if ((attributes & FileAttributes.ReparsePoint) == 0)
            {
                current = candidate;
                continue;
            }
            FileSystemInfo link = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(candidate)
                : new FileInfo(candidate);
            current = Path.GetFullPath(link.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                ?? throw new IOException("Fixture path link could not be resolved."));
        }
        return Path.GetFullPath(current);
    }
}
