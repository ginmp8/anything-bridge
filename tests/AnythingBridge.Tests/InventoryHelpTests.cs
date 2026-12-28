using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class InventoryHelpTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        foreach (var kind in Kinds)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var stdin = new FailingTextReader();
            var code = await BridgeCommand.RunAsync(["inventory", kind, "--help"], stdin, true, output, error);
            check(code == 0, $"{kind} scoped help succeeds");
            check(output.ToString().Contains($"anything inventory {kind}", StringComparison.Ordinal), $"{kind} scoped help names command");
            check(output.ToString().Length < 4_000, $"{kind} scoped help is bounded");
            check(error.ToString().Length == 0, $"{kind} scoped help has no error");
            check(stdin.ReadCount == 0, $"{kind} scoped help does not read stdin");
        }

        foreach (var args in new[] { new[] { "inventory", "--help" }, new[] { "inventory", "github-metadata-descriptor", "--help" } })
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var stdin = new FailingTextReader();
            var code = await BridgeCommand.RunAsync(args, stdin, true, output, error);
            check(code == 0 && output.ToString().Contains("inventory", StringComparison.Ordinal), "inventory overview help succeeds");
            check(output.ToString().Length < 4_000 && error.ToString().Length == 0, "inventory overview help is concise");
            check(stdin.ReadCount == 0, "inventory overview help does not read stdin");
        }

        using (var rootHelp = new StringWriter())
        using (var rootError = new StringWriter())
        {
            check(await BridgeCommand.RunAsync(["--help"], rootHelp, rootError) == 0 &&
                  rootHelp.ToString().Contains("anything inventory", StringComparison.Ordinal), "root help remains available");
        }

        foreach (var args in new[]
        {
            new[] { "inventory", "unknown", "--help" },
            new[] { "inventory", "openapi", "extra", "--help" },
            new[] { "inventory", "github-metadata-descriptor", "extra" }
        })
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var stdin = new FailingTextReader();
            var code = await BridgeCommand.RunAsync(args, stdin, true, output, error);
            check(code == 2 && error.ToString().Length > 0, "unknown or excess inventory arguments fail with usage style");
            check(stdin.ReadCount == 0, "invalid inventory invocation does not read stdin");
        }
    }

    private static readonly string[] Kinds =
    [
        "openapi", "dotnet-sdks", "dotnet-runtimes", "dotnet-packages", "dotnet-trx", "git-status", "git-log", "git-numstat",
        "github-metadata-descriptor"
    ];

    private sealed class FailingTextReader : StringReader
    {
        public FailingTextReader() : base("") { }
        public int ReadCount { get; private set; }
        public override int Read(Span<char> buffer) { ReadCount++; throw new InvalidOperationException("stdin read"); }
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        { ReadCount++; throw new InvalidOperationException("stdin read"); }
        public override Task<int> ReadBlockAsync(char[] buffer, int index, int count)
        { ReadCount++; throw new InvalidOperationException("stdin read"); }
        public override ValueTask<int> ReadBlockAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        { ReadCount++; throw new InvalidOperationException("stdin read"); }
    }
}
