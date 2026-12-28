using System.Text;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class GitLogInventoryTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        const string a = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string b = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string c = "cccccccccccccccccccccccccccccccccccccccc";
        var bytes = Record(a, "", "1700000000", "")
            .Concat(Record(b, a, "1700000001", "Olá 🪁"))
            .Concat(Record(c, a + " " + b, "1700000002", "merge" )).ToArray();
        var parsed = GitLogInventory.ParseTformatZ(bytes);
        check(parsed.Entries.Count == 3 && parsed.Entries[0].Parents.Count == 0 &&
              parsed.Entries[1].Subject == "Olá 🪁" && parsed.Entries[2].Parents.SequenceEqual([a, b]),
            "root, empty subject, UTF-8, merge parents and source order parse exactly");
        check(parsed.Entries[0].CommitterTimestamp == 1700000000 &&
              parsed.Entries.Select(x => x.ObjectId).SequenceEqual([a, b, c]),
            "timestamps and source order remain stable");
        var sha256Inventory = GitLogInventory.ParseTformatZ(Record(new string('d', 64), "", "1", "sha256")
            .Concat(Record(new string('e', 64), new string('d', 64), "2", "next")).ToArray());
        check(sha256Inventory.Entries.Count == 2 && sha256Inventory.Entries[1].Parents.Single() == new string('d', 64),
            "consistent full SHA-256 identities and parents are accepted");
        var canonicalTimestamps = GitLogInventory.ParseTformatZ(
            Record(a, "", "0", "zero").Concat(Record(b, a, "-1", "negative")).ToArray());
        check(canonicalTimestamps.Entries.Select(x => x.CommitterTimestamp).SequenceEqual([0L, -1L]),
            "canonical zero and negative timestamps are accepted");

        var invalidCases = new[]
        {
            Record(a, "", "1", "x")[..^1],
            Record(a.ToUpperInvariant(), "", "1", "x"),
            Record(a, "", "", "x"),
            Record(a, "", "1", "x").Concat(Record(a, "", "2", "y")).ToArray(),
            Record(a, string.Join(' ', Enumerable.Repeat(b, 4)), "1", "x"),
            Record(a, "", "1", "x").Concat(Record(new string('d', 64), "", "2", "y")).ToArray(),
            Record(a, "", "1x", "x"),
            Record(a, "", "+1", "x"),
            Record(a, "", "01", "x"),
            Record(a, "", "-0", "x"),
            Encoding.UTF8.GetBytes(a + "\0\0\0\xff\0")
        };
        for (var invalidIndex = 0; invalidIndex < invalidCases.Length; invalidIndex++)
        {
            var rejected = false;
            try { _ = GitLogInventory.ParseTformatZ(invalidCases[invalidIndex]); }
            catch (FormatException) { rejected = true; }
            check(rejected, $"malformed log case {invalidIndex} is rejected");
        }

        var tooLargeRejected = false;
        try { _ = GitLogInventory.ParseTformatZ(new byte[GitLogInventory.MaximumInputBytes + 1]); }
        catch (FormatException) { tooLargeRejected = true; }
        check(tooLargeRejected, "oversized log capture is rejected");
        var longSubjectRejected = false;
        try { _ = GitLogInventory.ParseTformatZ(Record(a, "", "1", new string('x', GitLogInventory.MaximumSubjectBytes + 1))); }
        catch (FormatException) { longSubjectRejected = true; }
        check(longSubjectRejected, "oversized subject is rejected");

        using var output = new StringWriter();
        using var error = new StringWriter();
        check(await BridgeCommand.RunAsync(["inventory", "git-log"], new MemoryStream(bytes), true, output, error) == 0 &&
              output.ToString().Contains("git log --no-color --no-decorate --encoding=UTF-8 -z --format=tformat:%H%x00%P%x00%ct%x00%s", StringComparison.Ordinal),
            "raw byte dispatcher emits versioned log inventory");
        output.GetStringBuilder().Clear();
        check(await BridgeCommand.RunAsync(["inventory", "git-log"], new MemoryStream(Record(a, "", "1", "x")[..^1]), true, output, error) == 2 &&
              output.GetStringBuilder().Length == 0, "dispatcher rejects truncated capture without partial JSON");

        output.GetStringBuilder().Clear();
        error.GetStringBuilder().Clear();
        check(await BridgeCommand.RunAsync(["inventory", "git-log"], new MemoryStream(), true, output, error) == 0 &&
              output.ToString().Contains("\"entries\": []", StringComparison.Ordinal),
            "dispatcher accepts empty input as an empty inventory");

        output.GetStringBuilder().Clear();
        error.GetStringBuilder().Clear();
        check(await BridgeCommand.RunOfflineGitLogAsync(new ThrowingReadStream(), output, error) == 1 &&
              output.GetStringBuilder().Length == 0,
            "input IOException fails without partial JSON output");
    }

    private static byte[] Record(string id, string parents, string timestamp, string subject) =>
        Encoding.UTF8.GetBytes($"{id}\0{parents}\0{timestamp}\0{subject}\0");

    private sealed class ThrowingReadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("injected input failure"));
    }
}
