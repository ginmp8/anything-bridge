using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AnythingBridge;

internal static class ScopedStdio
{
    internal const string ToolName = "github_repository_metadata";

    internal static async Task RunAsync(Func<TextWriter, CancellationToken, Task<int>> read,
        CancellationToken cancellationToken = default)
    {
        using var dispatchSlot = new SemaphoreSlim(1, 1);

        async Task<CallToolResult> Invoke(RequestContext<CallToolRequestParams> context, CancellationToken token)
        {
            if (context.Params?.Arguments is { Count: > 0 })
                return Error("This tool takes no arguments. The repository is fixed by the local operator.");

            if (!dispatchSlot.Wait(0, token))
                return Error("Another repository metadata request is already running.");

            try
            {
                using var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
                if (await read(output, token) != 0)
                    return Error("The configured GitHub repository metadata operation was denied or failed.");

                using var document = JsonDocument.Parse(output.ToString());
                return new CallToolResult
                {
                    StructuredContent = document.RootElement.Clone(),
                    Content = [new TextContentBlock { Text = document.RootElement.GetRawText() }]
                };
            }
            finally
            {
                dispatchSlot.Release();
            }
        }

        var tool = McpServerTool.Create(Invoke, new McpServerToolCreateOptions
        {
            Name = ToolName,
            Description = "Read metadata for the one GitHub.com repository selected by the local operator.",
            ReadOnly = true,
            Destructive = false,
            Idempotent = true,
            OpenWorld = true
        });
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "Anything Bridge", Version = "0.1.0" },
            ToolCollection = new() { tool }
        };
        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync(cancellationToken);
    }

    private static CallToolResult Error(string message) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = message }] };
}
