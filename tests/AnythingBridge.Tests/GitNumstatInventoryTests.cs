using System.Text;
using System.Diagnostics;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class GitNumstatInventoryTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var capture = Encoding.UTF8.GetBytes("5\t3\talpha.cs\0" + "7\t0\t\0old name.cs\0new\tname\né.cs\0" + "-\t-\tbinary.bin\0");
        var parsed = GitNumstatInventory.ParseNumstatZ(capture);
        check(parsed.TotalEntryCount == 3 && parsed.Entries.Count == 3 && parsed.TotalAddedLines == 12 && parsed.TotalDeletedLines == 3,
            "text totals and record count are exact");
        check(parsed.Entries[1].OldPath == "old name.cs" && parsed.Entries[1].NewPath == "new\tname\né.cs" &&
              parsed.Entries[1].Path is null && parsed.Entries[1].HasPairedPaths,
            "paired paths preserve tabs, order, and distinct old/new names");
        check(parsed.Entries[2].IsBinary && parsed.Entries[2].AddedLines is null && parsed.BinaryEntryCount == 1 && parsed.TextEntryCount == 2,
            "binary counts stay null and are counted explicitly");
        check(GitNumstatInventory.ParseNumstatZ([]).Entries.Count == 0, "empty capture yields an empty inventory");

        var maximum = GitNumstatInventory.ParseNumstatZ(Encoding.UTF8.GetBytes("9223372036854775807\t0\tmax\0"));
        check(maximum.TotalAddedLines == long.MaxValue, "Int64.MaxValue is accepted as a single count and total");

        var invalid = new[]
        {
            Encoding.UTF8.GetBytes("1\t2\tpath"),
            Encoding.UTF8.GetBytes("1\t2\t\0old\0"),
            Encoding.UTF8.GetBytes("-\t2\tpath\0"),
            Encoding.UTF8.GetBytes("01\t2\tpath\0"),
            Encoding.UTF8.GetBytes("+1\t2\tpath\0"),
            Encoding.UTF8.GetBytes("9223372036854775808\t0\tpath\0"),
            Encoding.UTF8.GetBytes("1\t2\tpath\0" + "3\t4\tpath\0"),
            new byte[] { (byte)'1', 9, (byte)'2', 9, 0xff, 0 }
        };
        for (var i = 0; i < invalid.Length; i++)
        {
            var rejected = false;
            try { _ = GitNumstatInventory.ParseNumstatZ(invalid[i]); }
            catch (FormatException) { rejected = true; }
            check(rejected, $"malformed numstat case {i} is rejected");
        }
        var totalOverflow = false;
        try { _ = GitNumstatInventory.ParseNumstatZ(Encoding.UTF8.GetBytes("9223372036854775807\t0\ta\0" + "1\t0\tb\0")); }
        catch (FormatException) { totalOverflow = true; }
        check(totalOverflow, "overflowing summary totals are rejected");
        GitNumstatInventory? sharedCopySource = null;
        try { sharedCopySource = GitNumstatInventory.ParseNumstatZ(Encoding.UTF8.GetBytes("1\t0\t\0source\0dest-a\0" + "1\t0\t\0source\0dest-b\0")); }
        catch (FormatException) { }
        check(sharedCopySource is { TotalEntryCount: 2, TotalAddedLines: 2 } &&
              sharedCopySource.Entries[0].OldPath == "source" && sharedCopySource.Entries[0].NewPath == "dest-a" &&
              sharedCopySource.Entries[1].OldPath == "source" && sharedCopySource.Entries[1].NewPath == "dest-b",
              "a shared copy source may feed distinct destinations");
        var sourceAlsoChanged = false;
        try { _ = GitNumstatInventory.ParseNumstatZ(Encoding.UTF8.GetBytes("1\t0\t\0source\0copy\0" + "2\t1\tsource\0")); }
        catch (FormatException) { sourceAlsoChanged = true; }
        check(!sourceAlsoChanged, "a copy source may also be a destination in another record");
        var duplicateDestRejected = false;
        try { _ = GitNumstatInventory.ParseNumstatZ(Encoding.UTF8.GetBytes("1\t0\t\0source-a\0dest\0" + "1\t0\t\0source-b\0dest\0")); }
        catch (FormatException) { duplicateDestRejected = true; }
        check(duplicateDestRejected, "duplicate destinations are rejected");
        var samePairRejected = false;
        try { _ = GitNumstatInventory.ParseNumstatZ(Encoding.UTF8.GetBytes("1\t0\t\0same\0same\0")); }
        catch (FormatException) { samePairRejected = true; }
        check(samePairRejected, "paired records require distinct old and new paths");
        var maxThenOverflow = false;
        try { _ = GitNumstatInventory.ParseNumstatZ(Encoding.UTF8.GetBytes("9223372036854775807\t0\ta\0" + "1\t0\tb\0")); }
        catch (FormatException) { maxThenOverflow = true; }
        check(maxThenOverflow, "summary overflow is rejected after parsing a valid maximum count");
        check(GitNumstatInventory.ParseNumstatZ(Encoding.UTF8.GetBytes("-\t-\t\0old.bin\0new.bin\0")).Entries[0].IsBinary,
            "paired binary entries retain null counts");
        var maxRecords = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, GitNumstatInventory.MaximumRecordCount).Select(i => $"0\t0\tp{i}\0")));
        check(GitNumstatInventory.ParseNumstatZ(maxRecords).TotalEntryCount == GitNumstatInventory.MaximumRecordCount,
            "the record limit is inclusive");
        var tooManyRecords = false;
        try { _ = GitNumstatInventory.ParseNumstatZ(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, GitNumstatInventory.MaximumRecordCount + 1).Select(i => $"0\t0\tp{i}\0")))); }
        catch (FormatException) { tooManyRecords = true; }
        check(tooManyRecords, "record count above the limit is rejected");
        var longPath = new string('x', GitNumstatInventory.MaximumPathBytes);
        check(GitNumstatInventory.ParseNumstatZ(Encoding.UTF8.GetBytes($"0\t0\t{longPath}\0")).Entries.Count == 1,
            "the path byte limit is inclusive");
        var tooLongPath = false;
        try { _ = GitNumstatInventory.ParseNumstatZ(Encoding.UTF8.GetBytes($"0\t0\t{longPath}x\0")); }
        catch (FormatException) { tooLongPath = true; }
        check(tooLongPath, "path bytes above the limit are rejected");
        CheckOwnedFixtureCleanup(check);
        await CheckActualCopyCaptureAsync(check);
        var oversized = false;
        try { _ = GitNumstatInventory.ParseNumstatZ(new byte[GitNumstatInventory.MaximumInputBytes + 1]); }
        catch (FormatException) { oversized = true; }
        check(oversized, "oversized capture is rejected");

        using var output = new StringWriter();
        using var error = new StringWriter();
        check(await BridgeCommand.RunAsync(["inventory", "git-numstat"], new MemoryStream(capture), true, output, error) == 0 &&
              output.ToString().Contains("\"totalAddedLines\": 12", StringComparison.Ordinal), "raw byte dispatcher emits numstat inventory");
        output.GetStringBuilder().Clear();
        check(await BridgeCommand.RunAsync(["inventory", "git-numstat"], new MemoryStream(invalid[0]), true, output, error) == 2 &&
              output.GetStringBuilder().Length == 0, "dispatcher rejects malformed input without partial JSON");
        output.GetStringBuilder().Clear();
        check(await BridgeCommand.RunAsync(["inventory", "git-numstat"], new StringReader("1\t2\ta\0"), true, output, error) == 2 &&
              output.GetStringBuilder().Length == 0, "text dispatcher refuses numstat input");
        output.GetStringBuilder().Clear();
        check(await BridgeCommand.RunAsync(["inventory", "git-numstat"], new ThrowingReadStream(), true, output, error) == 1 &&
              output.GetStringBuilder().Length == 0, "input failure emits no partial JSON");
    }

    private static async Task CheckActualCopyCaptureAsync(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "anything-numstat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            async Task<(int ExitCode, byte[] Output)> Git(params string[] args)
            {
                var start = new ProcessStartInfo("git") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Git fixture.");
                using var output = new MemoryStream();
                var copy = process.StandardOutput.BaseStream.CopyToAsync(output);
                await process.WaitForExitAsync();
                await copy;
                return (process.ExitCode, output.ToArray());
            }

            var init = await Git("init", "-q");
            if (init.ExitCode != 0) { check(false, "disposable Git repository initializes"); return; }
            _ = await Git("config", "user.name", "Numstat Fixture");
            _ = await Git("config", "user.email", "numstat@example.invalid");
            await File.WriteAllTextAsync(Path.Combine(root, "source.txt"), "shared copy content\n");
            _ = await Git("add", "source.txt");
            _ = await Git("commit", "-qm", "source");
            File.Copy(Path.Combine(root, "source.txt"), Path.Combine(root, "copy-one.txt"));
            File.Copy(Path.Combine(root, "source.txt"), Path.Combine(root, "copy-two.txt"));
            _ = await Git("add", "copy-one.txt", "copy-two.txt");
            var capture = await Git("diff", "--cached", "--numstat", "-z", "-C", "--find-copies-harder");
            var parsed = GitNumstatInventory.ParseNumstatZ(capture.Output);
            check(capture.ExitCode == 0 && parsed.Entries.Count == 2 && parsed.Entries.All(e => e.HasPairedPaths) &&
                  parsed.Entries.Select(e => e.NewPath).Distinct(StringComparer.Ordinal).Count() == 2 &&
                  parsed.Entries.All(e => e.OldPath == "source.txt"),
                "Git -C --find-copies-harder witness accepts one reused source with two destinations");
        }
        finally { OwnedGitFixtureCleanup.Delete(root); }
    }

    private static void CheckOwnedFixtureCleanup(Action<bool, string> check)
    {
        var parent = Path.Combine(Path.GetTempPath(), "anything-git-cleanup-" + Guid.NewGuid().ToString("N"));
        var owned = Path.Combine(parent, "owned");
        var external = Path.Combine(parent, "external");
        Directory.CreateDirectory(Path.Combine(owned, "nested"));
        Directory.CreateDirectory(external);
        var ownedFile = Path.Combine(owned, "nested", "readonly-object");
        var externalFile = Path.Combine(external, "keep");
        File.WriteAllText(ownedFile, "owned");
        File.WriteAllText(externalFile, "external");
        var linkedDirectory = Path.Combine(owned, "external-link");
        var linkCreated = false;
        try
        {
            try
            {
                Directory.CreateSymbolicLink(linkedDirectory, external);
                linkCreated = true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Link creation can be unavailable to the current account.
            }

            File.SetAttributes(ownedFile, File.GetAttributes(ownedFile) | FileAttributes.ReadOnly);
            OwnedGitFixtureCleanup.Delete(owned);
            check(!Directory.Exists(owned), "owned fixture cleanup removes nested read-only files");
            if (linkCreated)
                check(File.Exists(externalFile), "owned fixture cleanup does not traverse directory links");
            else
                Console.WriteLine("Owned Git fixture directory-link check skipped: symbolic link creation unavailable.");
        }
        finally
        {
            if (Directory.Exists(owned)) OwnedGitFixtureCleanup.Delete(owned);
            if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true);
        }
    }

    private sealed class ThrowingReadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("injected input failure"));
    }
}
