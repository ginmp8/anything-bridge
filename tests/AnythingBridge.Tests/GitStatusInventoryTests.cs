using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AnythingBridge.Tests;

internal static class GitStatusInventoryTests
{
    // Exact git-status(1) short/porcelain v1 XY table for tracked paths.
    private static readonly string[] ValidTrackedPairs =
    [
        " A", " M", " D", " T", " R", " C",
        "M ", "MM", "MT", "MD",
        "T ", "TM", "TT", "TD",
        "A ", "AM", "AT", "AD",
        "D ",
        "R ", "RM", "RT", "RD",
        "C ", "CM", "CT", "CD"
    ];

    // Exact git-status(1) short/porcelain v1 XY table for unmerged paths.
    private static readonly string[] ValidUnmergedPairs =
    [
        "DD", "AU", "UD", "UA", "DU", "AA", "UU"
    ];

    public static async Task RunAsync(Action<bool, string> check)
    {
        var empty = GitStatusInventory.ParsePorcelainV1Z([]);
        check(empty.Version == 1 && empty.Source == "git status --porcelain=v1 -z" && empty.Entries.Count == 0,
            "Git status inventory accepts an empty capture");

        var trackedInput = new StringBuilder();
        for (var index = 0; index < ValidTrackedPairs.Length; index++)
        {
            var pair = ValidTrackedPairs[index];
            trackedInput.Append(pair).Append(" tracked-").Append(index).Append('\0');
            if (pair[0] is 'R' or 'C' || pair[1] is 'R' or 'C')
                trackedInput.Append("original-").Append(index).Append('\0');
        }

        var parsedTracked = GitStatusInventory.ParsePorcelainV1Z(Encoding.UTF8.GetBytes(trackedInput.ToString()));
        var renameCopyEntries = parsedTracked.Entries
            .Where(entry => entry.X is "R" or "C" || entry.Y is "R" or "C").ToList();
        check(parsedTracked.Entries.Count == ValidTrackedPairs.Length &&
              parsedTracked.Entries.Select(entry => entry.X + entry.Y).SequenceEqual(ValidTrackedPairs) &&
              parsedTracked.Entries.All(entry => entry.Kind == "tracked") &&
              parsedTracked.Entries.Select(entry => entry.Path)
                  .SequenceEqual(Enumerable.Range(0, ValidTrackedPairs.Length).Select(index => $"tracked-{index}")) &&
              renameCopyEntries.Count == 10 &&
              renameCopyEntries.All(entry => entry.OriginalPath is not null && entry.OriginalPath.StartsWith("original-", StringComparison.Ordinal)),
            "Git status inventory accepts every documented tracked XY pair and preserves R/C destination/source framing");

        var unmergedInput = string.Concat(ValidUnmergedPairs.Select((pair, index) =>
            pair + " unmerged-" + index + "\0"));
        var parsedUnmerged = GitStatusInventory.ParsePorcelainV1Z(Encoding.UTF8.GetBytes(unmergedInput));
        check(parsedUnmerged.Entries.Count == ValidUnmergedPairs.Length &&
              parsedUnmerged.Entries.Select(entry => entry.X + entry.Y).SequenceEqual(ValidUnmergedPairs) &&
              parsedUnmerged.Entries.All(entry => entry.Kind == "tracked" && entry.OriginalPath is null),
            "Git status inventory accepts exactly the documented unmerged XY pairs as tracked");

        var validPairs = ValidTrackedPairs.Concat(ValidUnmergedPairs).Append("??").Append("!!").ToHashSet(StringComparer.Ordinal);
        var invalidPairs = (from x in " MTADRCU?!"
                            from y in " MTADRCU?!"
                            let pair = new string([x, y])
                            where !validPairs.Contains(pair)
                            select pair).ToList();
        var acceptedInvalidPairs = new List<string>();
        foreach (var pair in invalidPairs)
        {
            var input = pair + " invalid-pair\0" +
                        (pair[0] is 'R' or 'C' || pair[1] is 'R' or 'C' ? "original\0" : "");
            try { _ = GitStatusInventory.ParsePorcelainV1Z(Encoding.UTF8.GetBytes(input)); }
            catch (FormatException) { continue; }
            acceptedInvalidPairs.Add(pair);
        }

        check(invalidPairs.Count == 64 && acceptedInvalidPairs.Count == 0,
            "Git status inventory rejects every undocumented XY pair" +
            (acceptedInvalidPairs.Count == 0 ? "" : ": " + string.Join(",", acceptedInvalidPairs)));
        check(new[] { "MU", "DT", "UR", "UM", "DM", "MA", "TA", "DA", "UT", "TU", "RU", "RR", "RC", "CR" }
                .All(invalidPairs.Contains),
            "Git status inventory invalid-pair set includes the reviewed malformed combinations");

        var bytes = Encoding.UTF8.GetBytes(
            "M  staged.txt\0 M work.txt\0?? new file.txt\0!! ignored\0R  renamed.txt\0old name.txt\0C  copied.txt\0source.txt\0");
        var parsed = GitStatusInventory.ParsePorcelainV1Z(bytes);
        check(parsed.Entries.Count == 6 &&
              parsed.Entries[0] is { X: "M", Y: " ", Kind: "tracked", Path: "staged.txt", OriginalPath: null } &&
              parsed.Entries[1] is { X: " ", Y: "M", Kind: "tracked", Path: "work.txt", OriginalPath: null } &&
              parsed.Entries[2] is { X: "?", Y: "?", Kind: "untracked", Path: "new file.txt", OriginalPath: null } &&
              parsed.Entries[3] is { X: "!", Y: "!", Kind: "ignored", Path: "ignored", OriginalPath: null } &&
              parsed.Entries[4] is { X: "R", Y: " ", Kind: "tracked", Path: "renamed.txt", OriginalPath: "old name.txt" } &&
              parsed.Entries[5] is { X: "C", Y: " ", Kind: "tracked", Path: "copied.txt", OriginalPath: "source.txt" },
            "Git status inventory preserves staged, unstaged, untracked, ignored, rename and copy fields");

        var pathsFixture = GitStatusInventory.ParsePorcelainV1Z(Encoding.UTF8.GetBytes(
            "??  leading-space\0?? ../relative\0?? /absolute/path\0?? trailing/\0C  copy-a\0shared-source\0C  copy-b\0shared-source\0"));
        check(pathsFixture.Entries.Select(entry => entry.Path).SequenceEqual(
                  new[] { " leading-space", "../relative", "/absolute/path", "trailing/", "copy-a", "copy-b" }) &&
              pathsFixture.Entries[4].OriginalPath == "shared-source" &&
              pathsFixture.Entries[5].OriginalPath == "shared-source",
            "Git status inventory preserves paths without interpretation and allows shared rename/copy sources");

        var unusualPath = Encoding.UTF8.GetBytes("A  with spaces and\nnewline\0");
        var json = GitStatusInventory.ParsePorcelainV1Z(unusualPath);
        check(json.ToJson().Contains("with spaces and\\nnewline", StringComparison.Ordinal),
            "Git status inventory serializes spaces and newlines as JSON values");

        foreach (var invalid in new[]
                 {
                     Encoding.UTF8.GetBytes("M  missing-nul"),
                     Encoding.UTF8.GetBytes("R  only-destination\0"),
                     Encoding.UTF8.GetBytes(" R only-destination\0"),
                     Encoding.UTF8.GetBytes("R  destination\0").Concat(new byte[] { 0xff, 0 }).ToArray(),
                     new byte[] { (byte)'?', (byte)'?', (byte)' ', 0xff, 0 },
                     Encoding.UTF8.GetBytes("Z  unsupported\0"),
                     Encoding.UTF8.GetBytes("M\tbad-separator\0"),
                     Encoding.UTF8.GetBytes("M  \0"),
                     Encoding.UTF8.GetBytes("M  trailing-empty-token\0\0"),
                     Encoding.UTF8.GetBytes("M  same\0M  same\0"),
                     Encoding.UTF8.GetBytes("M  same\0?? same\0"),
                     Encoding.UTF8.GetBytes("R  same\0original\0M  same\0")
                 })
        {
            var rejected = false;
            try { GitStatusInventory.ParsePorcelainV1Z(invalid); }
            catch (FormatException) { rejected = true; }
            check(rejected, "Git status inventory rejects malformed, non-UTF8, unsupported and duplicate records");
        }

        var maxPathString = new string('x', GitStatusInventory.MaximumPathBytes);
        var maxPath = GitStatusInventory.ParsePorcelainV1Z(Encoding.UTF8.GetBytes("?? " + maxPathString + "\0"));
        check(maxPath.Entries.Single().Path == maxPathString,
            "Git status inventory accepts a destination path of exactly 16 KiB");
        var maxOriginalPath = GitStatusInventory.ParsePorcelainV1Z(
            Encoding.UTF8.GetBytes("R  destination\0" + new string('o', GitStatusInventory.MaximumPathBytes) + "\0"));
        check(maxOriginalPath.Entries.Single().OriginalPath == new string('o', GitStatusInventory.MaximumPathBytes),
            "Git status inventory accepts an original path of exactly 16 KiB");

        var multibyteMaxPath = new string('é', GitStatusInventory.MaximumPathBytes / 2);
        var multibyteMax = GitStatusInventory.ParsePorcelainV1Z(Encoding.UTF8.GetBytes("?? " + multibyteMaxPath + "\0"));
        check(Encoding.UTF8.GetByteCount(multibyteMaxPath) == GitStatusInventory.MaximumPathBytes &&
              multibyteMax.Entries.Single().Path == multibyteMaxPath,
            "Git status inventory measures path limit in UTF-8 bytes, not characters");

        var boundaryRejects = new[]
        {
            Encoding.UTF8.GetBytes("?? " + new string('x', GitStatusInventory.MaximumPathBytes + 1) + "\0"),
            Encoding.UTF8.GetBytes("R  destination\0" + new string('o', GitStatusInventory.MaximumPathBytes + 1) + "\0"),
            Encoding.UTF8.GetBytes("?? " + new string('é', GitStatusInventory.MaximumPathBytes / 2 + 1) + "\0")
        };
        foreach (var invalid in boundaryRejects)
        {
            var rejected = false;
            try { GitStatusInventory.ParsePorcelainV1Z(invalid); }
            catch (FormatException) { rejected = true; }
            check(rejected, "Git status inventory rejects a destination or original path above 16 KiB");
        }

        var maxRecords = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, GitStatusInventory.MaximumRecordCount)
            .Select(index => "?? unique-" + index + "\0")));
        var parsedMaxRecords = GitStatusInventory.ParsePorcelainV1Z(maxRecords);
        check(parsedMaxRecords.Entries.Count == GitStatusInventory.MaximumRecordCount,
            "Git status inventory accepts exactly 4,096 unique records");

        var tooMany = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, GitStatusInventory.MaximumRecordCount + 1)
            .Select(index => "?? unique-" + index + "\0")));
        var tooManyRejected = false;
        try { GitStatusInventory.ParsePorcelainV1Z(tooMany); }
        catch (FormatException) { tooManyRejected = true; }
        check(tooManyRejected, "Git status inventory rejects 4,097 unique records");

        var exactMaximumInput = BuildExactMaximumInput();
        var parsedMaximumInput = GitStatusInventory.ParsePorcelainV1Z(exactMaximumInput);
        check(parsedMaximumInput.Entries.Count == 64 &&
              Encoding.UTF8.GetByteCount(parsedMaximumInput.Entries[0].Path) == GitStatusInventory.MaximumPathBytes &&
              Encoding.UTF8.GetByteCount(parsedMaximumInput.Entries[^1].Path) == 16_128,
            "Git status inventory accepts an input of exactly 1 MiB");

        var tooLarge = new byte[GitStatusInventory.MaximumInputBytes + 1];
        var tooLargeRejected = false;
        try { GitStatusInventory.ParsePorcelainV1Z(tooLarge); }
        catch (FormatException) { tooLargeRejected = true; }
        check(tooLargeRejected, "Git status inventory parser rejects an input above 1 MiB");

        await using (var input = new MemoryStream(tooLarge))
        using (var output = new StringWriter())
        using (var error = new StringWriter())
        {
            check(await BridgeCommand.RunOfflineGitStatusAsync(input, output, error) == 2 &&
                  output.ToString().Length == 0 &&
                  error.ToString().Contains("exceeds the size limit", StringComparison.Ordinal),
                "Git status inventory CLI rejects oversized capture with exit 2");
        }

        await using (var exactInput = new MemoryStream(exactMaximumInput))
        using (var output = new StringWriter())
        using (var error = new StringWriter())
        {
            check(await BridgeCommand.RunOfflineGitStatusAsync(exactInput, output, error) == 0 &&
                  output.ToString().Contains("version", StringComparison.Ordinal) && error.ToString().Length == 0,
                "Git status inventory CLI accepts an input of exactly 1 MiB");
        }

        await using (var cliInput = new MemoryStream(Encoding.UTF8.GetBytes("?? cli.txt\0")))
        using (var cliOutput = new StringWriter())
        using (var cliError = new StringWriter())
        {
            check(await BridgeCommand.RunOfflineGitStatusAsync(cliInput, cliOutput, cliError) == 0 &&
                  cliOutput.ToString().Contains("cli.txt", StringComparison.Ordinal) && cliError.ToString().Length == 0,
                "Git status inventory CLI parses redirected bytes");
        }

        using (var inputError = new StringWriter())
        {
            check(await BridgeCommand.RunOfflineGitStatusAsync(new ThrowingReadStream(), TextWriter.Null, inputError) == 1 &&
                  inputError.ToString().Contains("input could not be read", StringComparison.Ordinal),
                "Git status inventory classifies an input IOException as exit 1");
        }

        using (var outputError = new StringWriter())
        {
            check(await BridgeCommand.RunOfflineGitStatusAsync(
                      new MemoryStream(Encoding.UTF8.GetBytes("?? cli.txt\0")),
                      new ThrowingWriter(), outputError) == 1 &&
                  outputError.ToString().Contains("output could not be written", StringComparison.Ordinal) &&
                  !outputError.ToString().Contains("input could not be read", StringComparison.Ordinal),
                "Git status inventory classifies an output IOException as exit 1 without blaming input");
        }

        var validCli = await RunCliProcessAsync(Encoding.UTF8.GetBytes("?? cli-redirected.txt\0"));
        check(validCli.ExitCode == 0 && validCli.Error.Length == 0 &&
              validCli.Output.Contains("cli-redirected.txt", StringComparison.Ordinal) &&
              validCli.Output.Contains("\"version\": 1", StringComparison.Ordinal),
            "Real CLI parses redirected raw bytes and separates JSON output from errors");

        var malformedCli = await RunCliProcessAsync(Encoding.UTF8.GetBytes("MU malformed-cli.txt\0"));
        check(malformedCli.ExitCode == 2 && malformedCli.Output.Length == 0 &&
              malformedCli.Error.Contains("Invalid Git status inventory input.", StringComparison.Ordinal),
            "Real CLI rejects malformed XY input with exit 2 and an error only on stderr");

        var nonUtf8Cli = await RunCliProcessAsync([(byte)'?', (byte)'?', (byte)' ', 0xff, 0]);
        check(nonUtf8Cli.ExitCode == 2 && nonUtf8Cli.Output.Length == 0 &&
              nonUtf8Cli.Error.Contains("Invalid Git status inventory input.", StringComparison.Ordinal),
            "Real CLI rejects non-UTF-8 bytes with exit 2 without lossy text decoding");

        await using (var dispatcherInput = new MemoryStream(Encoding.UTF8.GetBytes("?? dispatcher.txt\0")))
        using (var dispatcherOutput = new StringWriter())
        using (var dispatcherError = new StringWriter())
        {
            check(await BridgeCommand.RunAsync(["inventory", "git-status"], dispatcherInput, true,
                      dispatcherOutput, dispatcherError) == 0 &&
                  dispatcherOutput.ToString().Contains("dispatcher.txt", StringComparison.Ordinal) &&
                  dispatcherError.ToString().Length == 0,
                "Shared offline inventory dispatcher accepts raw byte-stream git-status input");
        }

        await using (var dispatcherInvalid = new MemoryStream(Encoding.UTF8.GetBytes("MU malformed.txt\0")))
        using (var dispatcherOutput = new StringWriter())
        using (var dispatcherError = new StringWriter())
        {
            check(await BridgeCommand.RunAsync(["inventory", "git-status"], dispatcherInvalid, true,
                      dispatcherOutput, dispatcherError) == 2 &&
                  dispatcherOutput.ToString().Length == 0 && dispatcherError.ToString().Length > 0,
                "Shared offline inventory dispatcher rejects malformed XY input");
        }

        await using (var dispatcherNonUtf8 = new MemoryStream([(byte)'?', (byte)'?', (byte)' ', 0xff, 0]))
        using (var dispatcherOutput = new StringWriter())
        using (var dispatcherError = new StringWriter())
        {
            check(await BridgeCommand.RunAsync(["inventory", "git-status"], dispatcherNonUtf8, true,
                      dispatcherOutput, dispatcherError) == 2 &&
                  dispatcherOutput.ToString().Length == 0 && dispatcherError.ToString().Length > 0,
                "Shared offline inventory dispatcher rejects non-UTF-8 bytes without lossy conversion");
        }

        await using (var notRedirectedInput = new MemoryStream(Encoding.UTF8.GetBytes("?? ignored.txt\0")))
        using (var notRedirectedOutput = new StringWriter())
        using (var notRedirectedError = new StringWriter())
        {
            check(await BridgeCommand.RunAsync(["inventory", "git-status"], notRedirectedInput, false,
                      notRedirectedOutput, notRedirectedError) == 2 &&
                  notRedirectedOutput.ToString().Length == 0 &&
                  notRedirectedError.ToString().Contains("Supply inventory data on standard input.", StringComparison.Ordinal),
                "Shared offline inventory dispatcher requires redirected git-status input");
        }

        using (var textInput = new StringReader("?? text.txt\0"))
        using (var textOutput = new StringWriter())
        using (var textError = new StringWriter())
        {
            check(await BridgeCommand.RunAsync(["inventory", "git-status"], textInput, true, textOutput, textError) == 2 &&
                  textOutput.ToString().Length == 0 &&
                  textError.ToString().Contains("raw byte input", StringComparison.Ordinal),
                "Text-only dispatcher rejects git-status instead of lossy text conversion");
        }

        using (var kindError = new StringWriter())
        {
            check(await BridgeCommand.RunOfflineInventoryAsync("git-status", new StringReader("?? text.txt\0"),
                      TextWriter.Null, kindError) == 2 &&
                  kindError.ToString().Contains("raw byte input", StringComparison.Ordinal),
                "Text-only offline inventory API rejects git-status kind");
        }

        using (var sdkOutput = new StringWriter())
        using (var sdkError = new StringWriter())
        {
            check(await BridgeCommand.RunAsync(["inventory", "dotnet-sdks"], new StringReader("10.0.100 [/sdk]"), true,
                      sdkOutput, sdkError) == 0 &&
                  sdkOutput.ToString().Contains("dotnet --list-sdks", StringComparison.Ordinal) &&
                  sdkError.ToString().Length == 0,
                "Existing text-only offline inventory dispatch remains available");
        }
    }

    private static byte[] BuildExactMaximumInput()
    {
        const int recordOverhead = 4; // "?? " + NUL
        var fullRecordBytes = recordOverhead + GitStatusInventory.MaximumPathBytes;
        var fullRecordCount = GitStatusInventory.MaximumInputBytes / fullRecordBytes;
        var remainder = GitStatusInventory.MaximumInputBytes - fullRecordCount * fullRecordBytes;
        var remainderPathBytes = remainder - recordOverhead;
        var builder = new StringBuilder(GitStatusInventory.MaximumInputBytes);
        for (var index = 0; index < fullRecordCount; index++)
        {
            var prefix = $"p{index:D4}_";
            builder.Append("?? ").Append(prefix)
                .Append('a', GitStatusInventory.MaximumPathBytes - prefix.Length).Append('\0');
        }

        const string lastPrefix = "last_";
        builder.Append("?? ").Append(lastPrefix)
            .Append('z', remainderPathBytes - lastPrefix.Length).Append('\0');
        var bytes = Encoding.UTF8.GetBytes(builder.ToString());
        if (bytes.Length != GitStatusInventory.MaximumInputBytes)
            throw new InvalidOperationException("Exact maximum input fixture has the wrong size.");
        return bytes;
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunCliProcessAsync(byte[] input)
    {
        var cliAssembly = Path.GetFullPath(typeof(BridgeCommand).Assembly.Location);
        var testAssembly = Path.GetFullPath(typeof(GitStatusInventoryTests).Assembly.Location);
        var host = FindDotnetHost();
        using var process = new Process();
        var info = new ProcessStartInfo
        {
            FileName = host,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var key in info.Environment.Keys.ToArray()) info.Environment.Remove(key);
        AddIfPresent(info.Environment, "PATH", Environment.GetEnvironmentVariable("PATH"));
        AddIfPresent(info.Environment, "DOTNET_ROOT", Environment.GetEnvironmentVariable("DOTNET_ROOT"));
        AddIfPresent(info.Environment, "SystemRoot", Environment.GetEnvironmentVariable("SystemRoot"));
        AddIfPresent(info.Environment, "TEMP", Environment.GetEnvironmentVariable("TEMP"));
        AddIfPresent(info.Environment, "TMP", Environment.GetEnvironmentVariable("TMP"));
        info.Environment["DOTNET_NOLOGO"] = "1";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        foreach (var argument in new[]
                 {
                     "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
                     "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), cliAssembly,
                     "inventory", "git-status"
                 })
            info.ArgumentList.Add(argument);
        process.StartInfo = info;
        if (!process.Start()) throw new InvalidOperationException("The local CLI fixture did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.StandardInput.BaseStream.WriteAsync(input, timeout.Token);
        await process.StandardInput.BaseStream.FlushAsync(timeout.Token);
        process.StandardInput.BaseStream.Close();
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await outputTask, await errorTask);
    }

    private static string FindDotnetHost()
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(host) && File.Exists(host)) return Path.GetFullPath(host);
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }

        throw new FileNotFoundException("The installed .NET host is unavailable to the Git status CLI fixture.");
    }

    private static void AddIfPresent(IDictionary<string, string?> environment, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) environment[key] = value;
    }

    private sealed class ThrowingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("input failure");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("input failure"));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ThrowingWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override Task WriteLineAsync(string? value) => Task.FromException(new IOException("output failure"));
        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default) =>
            Task.FromException(new IOException("output failure"));
    }
}
