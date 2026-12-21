using System.Text.Json;

namespace AnythingBridge;

public sealed record OpenApiReadOnlyOperation(string Path, string OperationId, string Summary);

public sealed record OpenApiReadOnlyCatalogResult(
    bool IsValid,
    IReadOnlyList<OpenApiReadOnlyOperation> Operations,
    IReadOnlyList<string> Errors,
    string Trust = "inventory-only",
    bool NeedsReview = true)
{
    public int OmittedNonGetOperationCount { get; init; }
}

/// <summary>Offline, bounded inventory of simple OpenAPI GET metadata. It never grants execution authority.</summary>
public static class OpenApiReadOnlyCatalog
{
    public const int MaximumDocumentBytes = 1_048_576;
    private const int MaximumOperations = 256;
    private static readonly HashSet<string> PathKeys = new(StringComparer.Ordinal)
        { "get", "put", "post", "delete", "options", "head", "patch", "trace", "parameters", "summary", "description" };
    private static readonly HashSet<string> NonGetMethodKeys = new(StringComparer.Ordinal)
        { "put", "post", "delete", "options", "head", "patch", "trace" };

    public static OpenApiReadOnlyCatalogResult Parse(string? json)
    {
        var operations = new List<OpenApiReadOnlyOperation>();
        var errors = new List<string>();
        var omittedNonGetOperationCount = 0;
        if (json is null || System.Text.Encoding.UTF8.GetByteCount(json) > MaximumDocumentBytes)
            return Invalid("document is missing or exceeds the size limit");

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32, CommentHandling = JsonCommentHandling.Disallow });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !TryString(root, "openapi", out var version) ||
                !(version.StartsWith("3.0.", StringComparison.Ordinal) || version.StartsWith("3.1.", StringComparison.Ordinal)))
                return Invalid("only OpenAPI 3.0.x and 3.1.x documents are supported");
            if (HasReference(root)) return Invalid("references are unsupported");
            if (HasDuplicateProperties(root)) return Invalid("duplicate JSON properties are ambiguous");
            if (root.TryGetProperty("servers", out _)) return Invalid("server declarations are not inventoried");
            if (!root.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Object)
                return Invalid("paths object is missing or malformed");

            foreach (var path in paths.EnumerateObject())
            {
                if (path.Name.Length is < 1 or > 256 || !path.Name.StartsWith("/", StringComparison.Ordinal) || path.Value.ValueKind != JsonValueKind.Object)
                    return Invalid("path entry is malformed");
                foreach (var property in path.Value.EnumerateObject())
                {
                    if (!PathKeys.Contains(property.Name)) return Invalid("unsupported path-item property");
                    if (property.Name == "parameters" && !ValidateParameters(property.Value)) return Invalid("unsupported path parameters");
                    if (property.Name != "get")
                    {
                        if (NonGetMethodKeys.Contains(property.Name)) omittedNonGetOperationCount++;
                        continue;
                    }
                    if (property.Value.ValueKind != JsonValueKind.Object || !OnlyProperties(property.Value, "operationId", "summary", "description", "tags", "parameters", "responses", "deprecated"))
                        return Invalid("GET operation has unsupported or malformed metadata");
                    if (property.Value.TryGetProperty("parameters", out var parameters) && !ValidateParameters(parameters))
                        return Invalid("unsupported GET parameters");
                    if (property.Value.TryGetProperty("responses", out var responses) && !ValidateResponses(responses))
                        return Invalid("unsupported GET response metadata");
                    if (!TryString(property.Value, "operationId", out var id) || !TryString(property.Value, "summary", out var summary))
                        return Invalid("GET operation requires operationId and summary");
                    if (operations.Any(item => item.OperationId.Equals(id, StringComparison.Ordinal)))
                        return Invalid("duplicate operationId");
                    operations.Add(new(path.Name, id, summary));
                    if (operations.Count > MaximumOperations) return Invalid("operation count exceeds the limit");
                }
            }
            return new(true, operations, errors) { OmittedNonGetOperationCount = omittedNonGetOperationCount };
        }
        catch (JsonException)
        {
            return Invalid("document is not valid bounded JSON");
        }

        OpenApiReadOnlyCatalogResult Invalid(string error) => new(false, [], [error]);
    }

    private static bool TryString(JsonElement element, string name, out string value)
    {
        value = "";
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String &&
               !string.IsNullOrWhiteSpace(value = property.GetString()!) && value.Length <= 256;
    }

    private static bool HasReference(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                if (property.NameEquals("$ref") || HasReference(property.Value)) return true;
        if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) if (HasReference(item)) return true;
        return false;
    }

    private static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
                if (!names.Add(property.Name) || HasDuplicateProperties(property.Value)) return true;
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) if (HasDuplicateProperties(item)) return true;
        return false;
    }

    private static bool ValidateParameters(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array) return false;
        foreach (var parameter in value.EnumerateArray())
            if (parameter.ValueKind != JsonValueKind.Object || !OnlyProperties(parameter, "name", "in", "required", "description", "schema") ||
                !TryString(parameter, "name", out _) || !TryString(parameter, "in", out var location) ||
                location is not ("query" or "path" or "header") || !parameter.TryGetProperty("schema", out var schema) || !ValidateSchema(schema)) return false;
        return true;
    }

    private static bool ValidateResponses(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        foreach (var response in value.EnumerateObject())
            if (response.Name is not ("200" or "201" or "202" or "204" or "default") || response.Value.ValueKind != JsonValueKind.Object ||
                !OnlyProperties(response.Value, "description", "headers")) return false;
        return true;
    }

    private static bool ValidateSchema(JsonElement schema) => schema.ValueKind == JsonValueKind.Object &&
        OnlyProperties(schema, "type", "format", "description", "enum") && TryString(schema, "type", out var type) &&
        type is "string" or "integer" or "number" or "boolean";

    private static bool OnlyProperties(JsonElement element, params string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name)) return false;
        return true;
    }
}
