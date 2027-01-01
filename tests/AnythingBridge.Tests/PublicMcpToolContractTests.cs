using System.Text.Json;
using AnythingBridge;

internal static class PublicMcpToolContractTests
{
    private const string ContractFixture = """
        {
          "schemaVersion": 1,
          "authority": "inventory-only",
          "tool": {
            "name": "github_repository_metadata",
            "description": "Read metadata for the one GitHub.com repository selected by the local operator.",
            "inputSchema": {
              "type": "object",
              "properties": {}
            },
            "annotations": {
              "readOnlyHint": true,
              "destructiveHint": false,
              "idempotentHint": true,
              "openWorldHint": true
            }
          }
        }
        """;

    internal static void Run(Action<bool, string> check)
    {
        using var document = JsonDocument.Parse(ContractFixture);
        var contract = document.RootElement;
        var expectedTool = contract.GetProperty("tool");
        using var dispatchSlot = new SemaphoreSlim(1, 1);
        var actualTool = ScopedStdio.CreateTool(
            static (_, _) => Task.FromResult(0),
            dispatchSlot).ProtocolTool;

        check(contract.GetProperty("schemaVersion").GetInt32() == 1 &&
              contract.GetProperty("authority").GetString() == "inventory-only",
            "public MCP contract is versioned and grants no authority");
        check(actualTool.Name == expectedTool.GetProperty("name").GetString(),
            "public MCP contract name matches the registered tool");
        check(actualTool.Description == expectedTool.GetProperty("description").GetString(),
            "public MCP contract description matches the registered tool");

        var expectedSchema = expectedTool.GetProperty("inputSchema");
        var actualSchema = actualTool.InputSchema;
        check(expectedSchema.ValueKind == JsonValueKind.Object &&
              expectedSchema.GetProperty("type").GetString() == "object" &&
              expectedSchema.EnumerateObject().Count() == 2 &&
              expectedSchema.GetProperty("properties").ValueKind == JsonValueKind.Object &&
              !expectedSchema.GetProperty("properties").EnumerateObject().Any() &&
              actualSchema.ValueKind == JsonValueKind.Object &&
              actualSchema.GetProperty("type").GetString() == "object" &&
              actualSchema.EnumerateObject().Count() == 2 &&
              actualSchema.TryGetProperty("properties", out var actualProperties) &&
              actualProperties.ValueKind == JsonValueKind.Object &&
              !actualProperties.EnumerateObject().Any() &&
              !actualSchema.TryGetProperty("required", out _),
            "public MCP contract matches the argument-free object input schema");

        var expectedAnnotations = expectedTool.GetProperty("annotations");
        check(actualTool.Annotations is { } annotations &&
              annotations.ReadOnlyHint == expectedAnnotations.GetProperty("readOnlyHint").GetBoolean() &&
              annotations.DestructiveHint == expectedAnnotations.GetProperty("destructiveHint").GetBoolean() &&
              annotations.IdempotentHint == expectedAnnotations.GetProperty("idempotentHint").GetBoolean() &&
              annotations.OpenWorldHint == expectedAnnotations.GetProperty("openWorldHint").GetBoolean(),
            "public MCP contract matches the registered tool behavior hints");
        check(actualTool.OutputSchema is null && !expectedTool.TryGetProperty("outputSchema", out _),
            "public MCP contract does not claim an output schema");
    }
}
