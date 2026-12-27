using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AnythingBridge;

/// <summary>Official SDK stdio server for one source-bound, granted local GET operation.</summary>
internal static class ReviewedOpenApiMcp
{
    private const string DeniedMessage = "The reviewed API operation was denied or failed.";

    internal static bool IsValidConfiguration(
        string contractPath, string grantPath, out string canonicalContract, out string canonicalGrant)
    {
        canonicalContract = string.Empty;
        canonicalGrant = string.Empty;
        if (!OpenApiLocalFiles.TryGetCanonicalPath(contractPath, mustExist: true, out var contract) ||
            !OpenApiLocalFiles.IsProtectedFile(contract) ||
            !OpenApiLocalFiles.TryGetCanonicalPath(grantPath, mustExist: false, out var grant) ||
            File.Exists(grant) && !OpenApiLocalFiles.IsProtectedFile(grant)) return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(contract, grant, comparison)) return false;
        canonicalContract = contract;
        canonicalGrant = grant;
        return true;
    }

    internal static async Task RunAsync(
        string contractPath,
        string grantPath,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidConfiguration(contractPath, grantPath, out var canonicalContract, out var canonicalGrant))
            throw new ArgumentException("Reviewed OpenAPI stdio configuration is invalid.");

        var active = 0;
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "Anything Bridge reviewed OpenAPI", Version = "1.0.0" }
        };
        options.Handlers.ListToolsHandler = async (_, requestCancellation) =>
        {
            requestCancellation.ThrowIfCancellationRequested();
            try
            {
                var contract = await ReviewedOpenApiContractStore.ReadCurrentAsync(canonicalContract, requestCancellation);
                if (contract is null || !await OpenApiExecutionGrants.AllowsAsync(canonicalGrant, contract,
                        TimeProvider.System.GetUtcNow(), requestCancellation))
                    return new ListToolsResult();
                return new ListToolsResult { Tools = [CreateTool(contract)] };
            }
            catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                return new ListToolsResult();
            }
        };
        options.Handlers.CallToolHandler = async (request, requestCancellation) =>
        {
            requestCancellation.ThrowIfCancellationRequested();
            var parameters = request.Params;
            if (parameters is null || parameters.Name is null ||
                Interlocked.CompareExchange(ref active, 1, 0) != 0) return Denied();
            try
            {
                var contract = await ReviewedOpenApiContractStore.ReadCurrentAsync(canonicalContract, requestCancellation);
                if (contract is null || !StringComparer.Ordinal.Equals(parameters.Name, contract.ToolName) ||
                    !await OpenApiExecutionGrants.AllowsAsync(canonicalGrant, contract,
                        TimeProvider.System.GetUtcNow(), requestCancellation)) return Denied();

                if (parameters.Arguments is { Count: > 16 } ||
                    parameters.Arguments?.Any(pair => pair.Key.Length > 64 ||
                        pair.Value.GetRawText().Length > ReviewedOpenApiContractStore.MaximumInputBytes) is true)
                    return Denied();
                var input = parameters.Arguments is null
                    ? "{}"u8.ToArray()
                    : JsonSerializer.SerializeToUtf8Bytes(parameters.Arguments);
                if (input.Length > ReviewedOpenApiContractStore.MaximumInputBytes) return Denied();
                var result = await ReviewedOpenApiExecutor.ExecuteAsync(
                    canonicalContract, canonicalGrant, input, TimeProvider.System, requestCancellation);
                if (!result.Success) return Denied();
                return new CallToolResult
                {
                    StructuredContent = result.Data,
                    Content = [new TextContentBlock { Text = result.Data.GetRawText() }]
                };
            }
            catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                return Denied();
            }
            finally
            {
                Volatile.Write(ref active, 0);
            }
        };

        await using var boundedInput = new BoundedMcpStdioInputStream(Console.OpenStandardInput());
        await using var server = McpServer.Create(
            new StreamServerTransport(boundedInput, Console.OpenStandardOutput(), "reviewed-openapi"), options);
        await server.RunAsync(cancellationToken);
        if (boundedInput.RejectedOversizedFrame)
            throw new IOException("MCP stdio frame exceeds 64 KiB.");
    }

    private static Tool CreateTool(OpenApiReviewedContract contract) => new()
    {
        Name = contract.ToolName,
        Title = "Reviewed " + contract.OperationId,
        Description = "Execute one operator-reviewed, read-only HTTP GET against its pinned local loopback API. " +
                      "The tool cannot choose a host, port, path, method, headers, credentials, or grant.",
        InputSchema = contract.InputSchema(),
        OutputSchema = contract.OutputSchema(),
        Annotations = new ToolAnnotations
        {
            Title = "Reviewed " + contract.OperationId,
            ReadOnlyHint = true,
            DestructiveHint = false,
            IdempotentHint = true,
            OpenWorldHint = false
        }
    };

    private static CallToolResult Denied() => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = DeniedMessage }]
    };
}
