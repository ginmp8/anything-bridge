using System.Text.Json;

namespace AnythingBridge;

/// <summary>A passive, reviewable description of the one allowlisted operation. It is never an execution plan.</summary>
internal sealed record ToolDescriptorArgument(string Name, string Type, bool Required);
internal sealed record ToolDescriptorField(string Name, string Type, bool Nullable);
internal sealed record ToolDescriptorOperation(
    string Name,
    string Description,
    bool ReadOnly,
    IReadOnlyList<ToolDescriptorArgument> Arguments,
    IReadOnlyList<ToolDescriptorField> ResultFields);

internal sealed record ToolDescriptorInventory(
    int SchemaVersion,
    string Authority,
    IReadOnlyList<string> SupportedArgumentTypes,
    IReadOnlyList<ToolDescriptorOperation> Operations)
{
    internal const string InventoryOnlyAuthority = "inventory-only";
    private const int MaximumJsonCharacters = 16 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly string[] ArgumentTypes = ["string", "boolean", "integer"];
    private static readonly ToolDescriptorOperation MetadataOperation = new(
        "github.repository.metadata",
        "Read metadata for the one GitHub.com repository selected by the local operator. Arguments below describe internal policy inputs, not MCP request parameters.",
        true,
        Array.AsReadOnly<ToolDescriptorArgument>([
            new("clientId", "string", true),
            new("owner", "string", true),
            new("repository", "string", true)
        ]),
        Array.AsReadOnly<ToolDescriptorField>([
            new("name", "string", false),
            new("url", "string", false),
            new("visibility", "string", false),
            new("isPrivate", "boolean", false),
            new("description", "string", true),
            new("defaultBranch", "string", true)
        ]));

    internal static ToolDescriptorInventory CreateDefault() => new(
        1,
        InventoryOnlyAuthority,
        Array.AsReadOnly(ArgumentTypes.ToArray()),
        Array.AsReadOnly([MetadataOperation]));

    internal string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Accepts only the exact v1 passive inventory contract and its single fixed operation.</summary>
    internal static bool TryParse(string? json, out ToolDescriptorInventory? inventory)
    {
        inventory = null;
        if (string.IsNullOrEmpty(json) || json.Length > MaximumJsonCharacters)
            return false;

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 5 });
            var root = document.RootElement;
            if (!HasExactKeys(root, "schemaVersion", "authority", "supportedArgumentTypes", "operations") ||
                root.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number ||
                !root.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1 ||
                ReadString(root.GetProperty("authority")) != InventoryOnlyAuthority ||
                !TryReadTypes(root.GetProperty("supportedArgumentTypes"), out var types) ||
                !types.SequenceEqual(ArgumentTypes, StringComparer.Ordinal) ||
                !TryReadOperations(root.GetProperty("operations"), out var operations) ||
                operations.Count != 1 || !MatchesAllowlist(operations[0]))
                return false;

            inventory = new ToolDescriptorInventory(version, InventoryOnlyAuthority,
                Array.AsReadOnly(types.ToArray()), Array.AsReadOnly(operations.ToArray()));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadTypes(JsonElement element, out List<string> types)
    {
        types = [];
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != ArgumentTypes.Length)
            return false;
        foreach (var item in element.EnumerateArray())
        {
            var type = ReadString(item);
            if (type is null || !IsSupportedValueType(type))
                return false;
            types.Add(type);
        }
        return types.Distinct(StringComparer.Ordinal).Count() == types.Count;
    }

    private static bool TryReadOperations(JsonElement element, out List<ToolDescriptorOperation> operations)
    {
        operations = [];
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != 1)
            return false;
        var item = element[0];
        if (!HasExactKeys(item, "name", "description", "readOnly", "arguments", "resultFields") ||
            ReadString(item.GetProperty("name")) is not { } name ||
            ReadString(item.GetProperty("description")) is not { } description ||
            item.GetProperty("readOnly").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !item.GetProperty("readOnly").GetBoolean() ||
            !TryReadArguments(item.GetProperty("arguments"), out var arguments) ||
            !TryReadFields(item.GetProperty("resultFields"), out var fields))
            return false;

        operations.Add(new ToolDescriptorOperation(name, description, true,
            Array.AsReadOnly(arguments.ToArray()), Array.AsReadOnly(fields.ToArray())));
        return true;
    }

    private static bool TryReadArguments(JsonElement element, out List<ToolDescriptorArgument> arguments)
    {
        arguments = [];
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() > 16)
            return false;
        foreach (var item in element.EnumerateArray())
        {
            if (!HasExactKeys(item, "name", "type", "required") ||
                ReadString(item.GetProperty("name")) is not { } name ||
                ReadString(item.GetProperty("type")) is not { } type || !IsSupportedValueType(type) ||
                item.GetProperty("required").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return false;
            arguments.Add(new ToolDescriptorArgument(name, type, item.GetProperty("required").GetBoolean()));
        }
        return true;
    }

    private static bool TryReadFields(JsonElement element, out List<ToolDescriptorField> fields)
    {
        fields = [];
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() > 16)
            return false;
        foreach (var item in element.EnumerateArray())
        {
            if (!HasExactKeys(item, "name", "type", "nullable") ||
                ReadString(item.GetProperty("name")) is not { } name ||
                ReadString(item.GetProperty("type")) is not { } type || !IsSupportedValueType(type) ||
                item.GetProperty("nullable").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return false;
            fields.Add(new ToolDescriptorField(name, type, item.GetProperty("nullable").GetBoolean()));
        }
        return true;
    }

    private static bool MatchesAllowlist(ToolDescriptorOperation candidate) =>
        candidate.Name == MetadataOperation.Name &&
        candidate.Description == MetadataOperation.Description &&
        candidate.ReadOnly &&
        candidate.Arguments.SequenceEqual(MetadataOperation.Arguments) &&
        candidate.ResultFields.SequenceEqual(MetadataOperation.ResultFields);

    private static bool IsSupportedValueType(string type) => type is "string" or "boolean" or "integer";

    private static string? ReadString(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static bool HasExactKeys(JsonElement element, params string[] keys)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        var remaining = new HashSet<string>(keys, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!remaining.Remove(property.Name))
                return false;
        return remaining.Count == 0;
    }
}
