using System.Text.Json;
using AnythingBridge;

internal static class ToolDescriptorInventoryTests
{
    internal static void Run(Action<bool, string> check)
    {
        var inventory = ToolDescriptorInventory.CreateDefault();
        var json = inventory.ToJson();
        check(inventory.Authority == ToolDescriptorInventory.InventoryOnlyAuthority &&
              inventory.SchemaVersion == 1 && inventory.Operations.Count == 1 &&
              inventory.Operations[0].Name == "github.repository.metadata" &&
              inventory.Operations[0].ReadOnly,
            "default descriptor has inventory-only authority and one read-only allowlisted operation");
        check(inventory.SupportedArgumentTypes.SequenceEqual(["string", "boolean", "integer"]) &&
              inventory.Operations[0].Arguments.Select(argument => (argument.Name, argument.Type, argument.Required))
                  .SequenceEqual([("clientId", "string", true), ("owner", "string", true), ("repository", "string", true)]),
            "descriptor declares supported primitive types and only the fixed string arguments");
        check(inventory.Operations[0].ResultFields.Select(field => (field.Name, field.Type, field.Nullable))
                  .SequenceEqual([("name", "string", false), ("url", "string", false),
                      ("visibility", "string", false), ("isPrivate", "boolean", false),
                      ("description", "string", true), ("defaultBranch", "string", true)]),
            "descriptor documents the stable metadata result fields");
        check(ToolDescriptorInventory.TryParse(json, out var parsed) && parsed?.ToJson() == json,
            "descriptor export round-trips through strict validation");

        bool Reject(string value) => !ToolDescriptorInventory.TryParse(value, out _);
        check(Reject(json.Replace("\"github.repository.metadata\"", "\"github.repository.delete\"", StringComparison.Ordinal)),
            "unknown operation entry rejected");
        check(Reject(json.Replace("\"readOnly\": true", "\"readOnly\": false", StringComparison.Ordinal)),
            "write-capable descriptor rejected");
        check(Reject(json.Replace("\"type\": \"string\"", "\"type\": \"object\"", StringComparison.Ordinal)),
            "unsupported argument type rejected");
        check(Reject(json.Replace("\"readOnly\": true,", "\"readOnly\": true,\n      \"command\": \"gh\",", StringComparison.Ordinal)),
            "arbitrary command metadata rejected");
        check(Reject(json.Replace("\"authority\": \"inventory-only\"", "\"authority\": \"execution\"", StringComparison.Ordinal)),
            "non-inventory authority rejected");
        check(Reject(json.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2", StringComparison.Ordinal)),
            "unknown descriptor version rejected");
        check(Reject("not JSON") && Reject(new string('x', 16 * 1024 + 1)),
            "malformed and oversized descriptor JSON rejected");

        using var document = JsonDocument.Parse(json);
        var operation = document.RootElement.GetProperty("operations")[0].GetRawText();
        var operationsStart = json.IndexOf("\"operations\": [", StringComparison.Ordinal);
        var operationStart = json.IndexOf(operation, operationsStart, StringComparison.Ordinal);
        var arrayEnd = json.IndexOf("\n  ]", operationStart, StringComparison.Ordinal);
        var duplicated = json.Insert(arrayEnd, ",\n" + operation);
        check(Reject(duplicated), "duplicate operation entry rejected");

        PublicMcpToolContractTests.Run(check);
    }
}
