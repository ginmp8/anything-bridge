using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AnythingBridge;

internal static class GitHeadProbeMcp
{
    internal const string ToolName = "git_head_commit";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static McpServerTool CreateTool(
        GitExecutablePin pin,
        string repositoryRoot,
        GitHeadProbe? probe = null)
    {
        probe ??= new GitHeadProbe();
        var dispatchSlot = new SemaphoreSlim(1, 1);

        async Task<CallToolResult> Invoke(
            RequestContext<CallToolRequestParams> context,
            CancellationToken cancellationToken)
        {
            if (context.Params?.Arguments is { Count: > 0 })
                return Error("This tool takes no arguments; the local operator fixed the Git host and repository.");
            if (!dispatchSlot.Wait(0, cancellationToken))
                return Error("A Git HEAD probe is already running.");

            try
            {
                var result = await probe.RunAsync(pin, repositoryRoot, cancellationToken);
                if (!result.Succeeded)
                    return Error($"The fixed Git HEAD probe failed ({result.FailureCode ?? "unknown"}).");

                var report = new GitHeadCommitReport(1, result.CommitObjectId!);
                var json = JsonSerializer.SerializeToElement(report, JsonOptions);
                return new CallToolResult
                {
                    StructuredContent = json,
                    Content = [new TextContentBlock { Text = json.GetRawText() }]
                };
            }
            finally
            {
                dispatchSlot.Release();
            }
        }

        return McpServerTool.Create(Invoke, new McpServerToolCreateOptions
        {
            Name = ToolName,
            Description = "Read the HEAD commit object ID from the repository fixed by the local operator.",
            ReadOnly = true,
            Destructive = false,
            Idempotent = true,
            OpenWorld = false
        });
    }

    internal static async Task RunAsync(
        GitExecutablePin pin,
        string repositoryRoot,
        CancellationToken cancellationToken = default)
    {
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "Anything Bridge Git HEAD inventory", Version = "0.1.0" },
            ToolCollection = new() { CreateTool(pin, repositoryRoot) }
        };
        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync(cancellationToken);
    }

    private static CallToolResult Error(string message) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = message }] };

    private sealed record GitHeadCommitReport(int Version, string CommitObjectId);
}
