using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AnythingBridge;

internal static class DotnetSdkProbeMcp
{
    internal const string ToolName = "dotnet_sdk_inventory";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static McpServerTool CreateTool(DotnetSdkHostPin pin, DotnetSdkHostProbe? probe = null)
    {
        probe ??= new DotnetSdkHostProbe();
        var dispatchSlot = new SemaphoreSlim(1, 1);

        async Task<CallToolResult> Invoke(RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
        {
            if (context.Params?.Arguments is { Count: > 0 })
                return Error("This tool takes no arguments; the local operator fixed the .NET host and operation.");
            if (!dispatchSlot.Wait(0, cancellationToken))
                return Error("A .NET SDK inventory probe is already running.");

            try
            {
                var result = await probe.RunAsync(pin, cancellationToken);
                if (!result.Succeeded)
                    return Error($"The fixed .NET SDK inventory probe failed ({result.FailureCode ?? "unknown"}).");

                var report = new ProbeReport(1, pin.Sha256, result.Inventory!);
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
            Description = "List installed .NET SDKs using the locally pinned dotnet host and fixed --list-sdks operation.",
            ReadOnly = true,
            Destructive = false,
            Idempotent = true,
            OpenWorld = false
        });
    }

    internal static async Task RunAsync(DotnetSdkHostPin pin, CancellationToken cancellationToken = default)
    {
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "Anything Bridge .NET SDK inventory", Version = "0.1.0" },
            ToolCollection = new() { CreateTool(pin) }
        };
        await using var boundedInput = new BoundedMcpStdioInputStream(Console.OpenStandardInput());
        await using var server = McpServer.Create(
            new StreamServerTransport(boundedInput, Console.OpenStandardOutput(), "dotnet-sdk-probe"), options);
        await server.RunAsync(cancellationToken);
    }

    private static CallToolResult Error(string message) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = message }] };

    private sealed record ProbeReport(int Version, string ExecutableSha256, DotnetSdkInventory Inventory);
}
