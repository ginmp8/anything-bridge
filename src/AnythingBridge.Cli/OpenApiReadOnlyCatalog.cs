using System.Text.Json;
using System.Text.Json.Serialization;

namespace AnythingBridge;

public sealed record OpenApiReadOnlyOperation(string Path, string OperationId, string Summary);

public sealed record OpenApiReadOnlyParameter(string Name, string In, string Type, bool? Required);

/// <param name="OmittedCount">Non-ambiguous declarations outside the projection, including headers.</param>
/// <param name="AmbiguousCount">Declarations omitted because their name and location repeat within this scope.</param>
public sealed record OpenApiReadOnlyParameterScope(
    IReadOnlyList<OpenApiReadOnlyParameter> Parameters,
    int OmittedCount,
    int AmbiguousCount);

public sealed record OpenApiReadOnlyParameterProjection(
    OpenApiReadOnlyParameterScope PathItem,
    OpenApiReadOnlyParameterScope Operation);

public sealed record OpenApiReadOnlyCatalogResult(
    bool IsValid,
    IReadOnlyList<OpenApiReadOnlyOperation> Operations,
    IReadOnlyList<string> Errors,
    string Trust = "inventory-only",
    bool NeedsReview = true)
{
    public int OmittedNonGetOperationCount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, OpenApiReadOnlyParameterProjection>? ParameterMetadata { get; init; }
}

/// <summary>Offline, bounded inventory of simple OpenAPI GET metadata. It never grants execution authority.</summary>
public static class OpenApiReadOnlyCatalog
{
    public const int MaximumDocumentBytes = 1_048_576;
    private const int MaximumOperations = 256;
    private const int MaximumProjectedParametersPerScope = 64;
    private static readonly HashSet<string> PathKeys = new(StringComparer.Ordinal)
        { "get", "put", "post", "delete", "options", "head", "patch", "trace", "parameters", "summary", "description" };
    private static readonly HashSet<string> NonGetMethodKeys = new(StringComparer.Ordinal)
        { "put", "post", "delete", "options", "head", "patch", "trace" };

    public static OpenApiReadOnlyCatalogResult Parse(string? json)
    {
        var operations = new List<OpenApiReadOnlyOperation>();
        var parameterMetadata = new Dictionary<string, OpenApiReadOnlyParameterProjection>(StringComparer.Ordinal);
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
                if (path.Value.TryGetProperty("parameters", out var pathParameters) && !ValidateParameters(pathParameters))
                    return Invalid("unsupported path parameters");
                foreach (var property in path.Value.EnumerateObject())
                {
                    if (!PathKeys.Contains(property.Name)) return Invalid("unsupported path-item property");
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
                    var pathParameterProjection = ProjectParameters(pathParameters);
                    var operationParameterProjection = ProjectParameters(parameters);
                    if (pathParameterProjection.HasDeclarations || operationParameterProjection.HasDeclarations)
                    {
                        parameterMetadata.Add(id, new(
                            pathParameterProjection.Scope,
                            operationParameterProjection.Scope));
                    }
                    if (operations.Count > MaximumOperations) return Invalid("operation count exceeds the limit");
                }
            }
            return new(true, operations, errors)
            {
                OmittedNonGetOperationCount = omittedNonGetOperationCount,
                ParameterMetadata = parameterMetadata.Count == 0 ? null : parameterMetadata
            };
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

    // Keep path-item and operation declarations in separate scopes. This reports the source metadata
    // without attempting to resolve OpenAPI parameter override or inheritance rules.
    private static ParameterProjectionResult ProjectParameters(JsonElement value)
    {
        var groups = new Dictionary<(string Name, string In), List<JsonElement>>();
        var omittedCount = 0;
        var hasDeclarations = false;
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var parameter in value.EnumerateArray())
            {
                if (!TryString(parameter, "name", out var name) || !TryString(parameter, "in", out var location))
                    continue;
                hasDeclarations = true;
                if (location == "header")
                {
                    omittedCount++;
                    continue;
                }
                if (location is not ("path" or "query")) continue;
                var key = (name, location);
                if (!groups.TryGetValue(key, out var declarations))
                    groups.Add(key, declarations = []);
                declarations.Add(parameter);
            }
        }

        var projected = new List<OpenApiReadOnlyParameter>();
        var ambiguousCount = 0;
        foreach (var declarationGroup in groups)
        {
            if (declarationGroup.Value.Count > 1)
            {
                ambiguousCount += declarationGroup.Value.Count;
                continue;
            }

            var parameter = declarationGroup.Value[0];
            if (!parameter.TryGetProperty("schema", out var schema) || !TryString(schema, "type", out var type))
            {
                omittedCount++;
                continue;
            }

            bool? required = null;
            if (parameter.TryGetProperty("required", out var requiredElement))
            {
                if (requiredElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    omittedCount++;
                    continue;
                }
                required = requiredElement.GetBoolean();
            }

            if (projected.Count >= MaximumProjectedParametersPerScope)
            {
                omittedCount++;
                continue;
            }
            projected.Add(new(declarationGroup.Key.Name, declarationGroup.Key.In, type, required));
        }

        return new(
            new OpenApiReadOnlyParameterScope(
                projected.OrderBy(item => item.In, StringComparer.Ordinal)
                    .ThenBy(item => item.Name, StringComparer.Ordinal).ToArray(),
                omittedCount,
                ambiguousCount),
            hasDeclarations);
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

    private sealed record ParameterProjectionResult(OpenApiReadOnlyParameterScope Scope, bool HasDeclarations);
}
