using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AnythingBridge;

internal static class GitHeadProbeMcp
{
    internal const string ToolName = "git_head_commit";
    internal const string StagedChangesToolName = "git_has_staged_changes";
    internal const string RecentFirstParentCommitsToolName = "git_recent_first_parent_commits";
    internal const string RecentFirstParentMetadataToolName = "git_recent_first_parent_metadata";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static McpServerTool CreateTool(
        GitExecutablePin pin,
        string repositoryRoot,
        GitHeadProbe? probe = null,
        SemaphoreSlim? dispatchSlot = null)
    {
        probe ??= new GitHeadProbe();
        return CreateReadOnlyTool(
            ToolName, "Read the HEAD commit object ID from the repository fixed by the local operator.",
            dispatchSlot ?? new SemaphoreSlim(1, 1),
            async cancellationToken =>
            {
                var result = await probe.RunAsync(pin, repositoryRoot, cancellationToken);
                return result.Succeeded
                    ? Report(new GitHeadCommitReport(1, result.CommitObjectId!))
                    : Error($"The fixed Git HEAD probe failed ({result.FailureCode ?? "unknown"}).");
            });
    }

    internal static McpServerTool CreateStagedChangesTool(
        GitExecutablePin pin,
        string repositoryRoot,
        GitHeadProbe? probe = null,
        SemaphoreSlim? dispatchSlot = null)
    {
        probe ??= new GitHeadProbe();
        return CreateReadOnlyTool(
            StagedChangesToolName,
            "Report whether the index differs from HEAD in the fixed repository, ignoring submodules and unstaged edits.",
            dispatchSlot ?? new SemaphoreSlim(1, 1),
            async cancellationToken =>
            {
                var result = await probe.RunStagedChangesAsync(pin, repositoryRoot, cancellationToken);
                return result.HasStagedChanges is { } staged && result.Succeeded
                    ? Report(new GitStagedChangesReport(1, staged))
                    : Error($"The fixed Git staged-changes probe failed ({result.FailureCode ?? "unknown"}).");
            });
    }

    internal static McpServerTool CreateRecentFirstParentCommitsTool(
        GitExecutablePin pin,
        string repositoryRoot,
        GitHeadProbe? probe = null,
        SemaphoreSlim? dispatchSlot = null)
    {
        probe ??= new GitHeadProbe();
        return CreateReadOnlyTool(
            RecentFirstParentCommitsToolName,
            $"Read at most {GitHeadProbe.MaximumRecentFirstParentCommitIds} recent first-parent commit IDs from the repository fixed by the local operator.",
            dispatchSlot ?? new SemaphoreSlim(1, 1),
            async cancellationToken =>
            {
                var result = await probe.RunRecentFirstParentCommitsAsync(pin, repositoryRoot, cancellationToken);
                return result.Succeeded
                    ? Report(new GitRecentFirstParentCommitsReport(1, result.CommitObjectIds!))
                    : Error($"The fixed Git recent-history probe failed ({result.FailureCode ?? "unknown"}).");
            });
    }

    internal static McpServerTool CreateRecentFirstParentMetadataTool(
        GitExecutablePin pin, string repositoryRoot, GitHeadProbe? probe = null, SemaphoreSlim? dispatchSlot = null)
    {
        probe ??= new GitHeadProbe();
        return CreateReadOnlyTool(RecentFirstParentMetadataToolName,
            $"Read up to {GitHeadProbe.MaximumRecentFirstParentCommitIds} first-parent-traversed commit records with committer timestamps and actual parent IDs from the fixed repository.",
            dispatchSlot ?? new SemaphoreSlim(1, 1), async cancellationToken =>
            {
                var result = await probe.RunRecentFirstParentMetadataAsync(pin, repositoryRoot, cancellationToken);
                return result.Succeeded
                    ? Report(new GitRecentFirstParentMetadataReport(1, result.Commits!))
                    : Error($"The fixed Git recent-history metadata probe failed ({result.FailureCode ?? "unknown"}).");
            });
    }

    private static McpServerTool CreateReadOnlyTool(
        string name,
        string description,
        SemaphoreSlim dispatchSlot,
        Func<CancellationToken, Task<CallToolResult>> handler)
    {
        async Task<CallToolResult> Invoke(
            RequestContext<CallToolRequestParams> context,
            CancellationToken cancellationToken)
        {
            if (context.Params?.Arguments is { Count: > 0 })
                return Error("This tool takes no arguments; the local operator fixed the Git host and repository.");
            if (!dispatchSlot.Wait(0, cancellationToken))
                return Error("A Git probe is already running.");

            try
            {
                return await handler(cancellationToken);
            }
            finally
            {
                dispatchSlot.Release();
            }
        }

        return McpServerTool.Create(Invoke, new McpServerToolCreateOptions
        {
            Name = name,
            Description = description,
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
        using var dispatchSlot = new SemaphoreSlim(1, 1);
        var probe = new GitHeadProbe();
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "Anything Bridge Git HEAD inventory", Version = "0.1.0" },
            ToolCollection = new()
            {
                CreateTool(pin, repositoryRoot, probe, dispatchSlot),
                CreateStagedChangesTool(pin, repositoryRoot, probe, dispatchSlot),
                CreateRecentFirstParentCommitsTool(pin, repositoryRoot, probe, dispatchSlot),
                CreateRecentFirstParentMetadataTool(pin, repositoryRoot, probe, dispatchSlot)
            }
        };
        await using var boundedInput = new BoundedMcpStdioInputStream(Console.OpenStandardInput());
        await using var server = McpServer.Create(
            new StreamServerTransport(boundedInput, Console.OpenStandardOutput(), "git-head-probe"), options);
        await server.RunAsync(cancellationToken);
    }

    private static CallToolResult Report<T>(T report)
    {
        var json = JsonSerializer.SerializeToElement(report, JsonOptions);
        return new CallToolResult
        {
            StructuredContent = json,
            Content = [new TextContentBlock { Text = json.GetRawText() }]
        };
    }

    private static CallToolResult Error(string message) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = message }] };

    private sealed record GitHeadCommitReport(int Version, string CommitObjectId);
    private sealed record GitStagedChangesReport(int Version, bool HasStagedChanges);
    private sealed record GitRecentFirstParentCommitsReport(int Version, IReadOnlyList<string> CommitObjectIds);
    private sealed record GitRecentFirstParentMetadataReport(int Version, IReadOnlyList<GitRecentFirstParentCommitMetadata> Commits);
}
