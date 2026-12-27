using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AnythingBridge;

internal sealed record OpenApiReviewedParameter(
    string Name, string In, string Type, bool Required,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Enum = null);
internal sealed record OpenApiReviewedProperty(string Name, string Type);
internal sealed record OpenApiReviewedShape(IReadOnlyList<string> Required, IReadOnlyList<OpenApiReviewedProperty> Properties);
internal sealed record OpenApiReviewedError(int Status, OpenApiReviewedShape Response);

internal sealed record OpenApiReviewedContract(
    int Version,
    string Trust,
    string SourcePath,
    string SpecSha256,
    string OpenApiVersion,
    string ApiTitle,
    string ApiVersion,
    string OperationId,
    string Summary,
    string Method,
    string Path,
    string Origin,
    IReadOnlyList<OpenApiReviewedParameter> Parameters,
    IReadOnlyList<string> AllowedResponseFields,
    OpenApiReviewedShape Response,
    IReadOnlyList<OpenApiReviewedError> ErrorResponses,
    DateTimeOffset ReviewedUtc)
{
    internal string ToolName => "openapi_" + OperationId;

    internal JsonElement InputSchema()
    {
        var properties = new JsonObject();
        foreach (var parameter in Parameters)
        {
            var schema = new JsonObject { ["type"] = parameter.Type };
            if (parameter.Enum is not null)
                schema["enum"] = new JsonArray(parameter.Enum.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
            properties.Add(parameter.Name, schema);
        }
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray(Parameters.Where(item => item.Required)
                .Select(item => (JsonNode?)JsonValue.Create(item.Name)).ToArray()),
            ["additionalProperties"] = false
        });
    }

    internal JsonElement OutputSchema()
    {
        var properties = new JsonObject();
        foreach (var property in Response.Properties)
            properties.Add(property.Name, new JsonObject { ["type"] = property.Type });
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray(Response.Required
                .Select(item => (JsonNode?)JsonValue.Create(item)).ToArray()),
            ["additionalProperties"] = false
        });
    }
}

internal sealed record OpenApiExecutionGrant(
    int Version,
    string ContractSha256,
    string OperationId,
    DateTimeOffset ExpiresUtc,
    DateTimeOffset? RevokedUtc);

/// <summary>Strict source-bound OpenAPI projection for one reviewed local GET.</summary>
internal static class ReviewedOpenApiContractStore
{
    internal const int ContractVersion = 2;
    private const int LegacyContractVersion = 1;
    internal const int MaximumContractBytes = 65_536;
    internal const int MaximumInputBytes = 8_192;
    internal const int MaximumResponseBytes = 65_536;
    private const int MaximumParameters = 16;
    private const int MaximumProperties = 32;
    private const int MaximumOperations = 256;
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 24, CommentHandling = JsonCommentHandling.Disallow };
    private static readonly JsonSerializerOptions ContractOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly JsonSerializerOptions IndentedOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly HashSet<string> ScalarTypes = new(StringComparer.Ordinal)
        { "string", "integer", "number", "boolean" };

    internal static bool TryReview(
        string sourcePath,
        ReadOnlyMemory<byte> source,
        string operationId,
        string origin,
        IReadOnlyList<string> allowedResponseFields,
        DateTimeOffset reviewedUtc,
        out OpenApiReviewedContract? contract)
    {
        contract = null;
        if (source.Length is 0 or > OpenApiReadOnlyCatalog.MaximumDocumentBytes ||
            reviewedUtc == default || reviewedUtc.Offset != TimeSpan.Zero ||
            !IsValidOperationId(operationId) || !TryNormalizeOrigin(origin, out var normalizedOrigin) ||
            allowedResponseFields is null || allowedResponseFields.Count is < 1 or > MaximumProperties ||
            !IsCanonicalSourcePath(sourcePath))
            return false;

        string json;
        try { json = new UTF8Encoding(false, true).GetString(source.Span); }
        catch (DecoderFallbackException) { return false; }

        try
        {
            using var document = JsonDocument.Parse(json, DocumentOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || HasDuplicateProperties(root) ||
                ContainsForbiddenDeclaration(root) || !OnlyProperties(root, "openapi", "info", "paths") ||
                !TryGetString(root, "openapi", out var openApiVersion) || !IsSupportedOpenApiVersion(openApiVersion) ||
                !root.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object ||
                !OnlyProperties(info, "title", "version") ||
                !TryGetString(info, "title", out var apiTitle) || !TryGetString(info, "version", out var apiVersion) ||
                !root.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Object ||
                paths.EnumerateObject().Count() is < 1 or > MaximumOperations)
                return false;

            var operationIds = new HashSet<string>(StringComparer.Ordinal);
            OpenApiReviewedContract? selected = null;
            var count = 0;
            foreach (var pathEntry in paths.EnumerateObject())
            {
                if (!IsValidPathTemplate(pathEntry.Name, out var placeholders) ||
                    pathEntry.Value.ValueKind != JsonValueKind.Object ||
                    pathEntry.Value.EnumerateObject().Count() != 1 ||
                    !pathEntry.Value.TryGetProperty("get", out var operation) ||
                    operation.ValueKind != JsonValueKind.Object ||
                    !OnlyProperties(operation, "operationId", "summary", "description", "parameters", "responses") ||
                    !TryGetString(operation, "operationId", out var id) || !IsValidOperationId(id) ||
                    !operationIds.Add(id) || !TryGetString(operation, "summary", out var summary) ||
                    !TryReadParameters(operation, placeholders, out var parameters) ||
                    !TryReadResponses(operation, out var response, out var errorResponses))
                    return false;

                count++;
                if (count > MaximumOperations) return false;
                if (!StringComparer.Ordinal.Equals(id, operationId)) continue;
                if (!TrySelectResponseFields(response, allowedResponseFields, out var allowedResponse)) return false;
                selected = new OpenApiReviewedContract(
                    parameters.Any(parameter => parameter.Enum is not null) ? ContractVersion : LegacyContractVersion,
                    "reviewed-read-only",
                    sourcePath,
                    Convert.ToHexString(SHA256.HashData(source.Span)).ToLowerInvariant(),
                    openApiVersion,
                    apiTitle,
                    apiVersion,
                    id,
                    summary,
                    "GET",
                    pathEntry.Name,
                    normalizedOrigin,
                    parameters,
                    allowedResponseFields,
                    allowedResponse,
                    errorResponses,
                    reviewedUtc);
            }
            contract = selected;
            return selected is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static async Task<OpenApiReviewedContract?> ReadCurrentAsync(
        string contractPath, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!OpenApiLocalFiles.TryGetCanonicalPath(contractPath, mustExist: true, out var canonicalPath))
                return null;
            if (!OpenApiLocalFiles.IsProtectedFile(canonicalPath)) return null;
            var bytes = await OpenApiLocalFiles.ReadBoundedAsync(canonicalPath, MaximumContractBytes, cancellationToken);
            using var parsed = JsonDocument.Parse(bytes, DocumentOptions);
            if (HasDuplicateProperties(parsed.RootElement)) return null;
            var stored = JsonSerializer.Deserialize<OpenApiReviewedContract>(bytes, ContractOptions);
            if (stored is null || !IsValidStoredContract(stored)) return null;
            if (!OpenApiLocalFiles.TryGetCanonicalPath(stored.SourcePath, mustExist: true, out var sourcePath) ||
                !StringComparer.Ordinal.Equals(sourcePath, stored.SourcePath))
                return null;

            var source = await OpenApiLocalFiles.ReadBoundedAsync(sourcePath,
                OpenApiReadOnlyCatalog.MaximumDocumentBytes, cancellationToken);
            if (!TryReview(sourcePath, source, stored.OperationId, stored.Origin,
                    stored.AllowedResponseFields, stored.ReviewedUtc, out var expected) ||
                expected is null || !CanonicalBytes(stored).AsSpan().SequenceEqual(CanonicalBytes(expected)))
                return null;
            return stored;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (OpenApiLocalFiles.IsExpectedFailure(exception) || exception is JsonException)
        {
            return null;
        }
    }

    internal static byte[] CanonicalBytes(OpenApiReviewedContract contract) =>
        JsonSerializer.SerializeToUtf8Bytes(contract, ContractOptions);

    internal static string Digest(OpenApiReviewedContract contract) =>
        Convert.ToHexString(SHA256.HashData(CanonicalBytes(contract))).ToLowerInvariant();

    internal static byte[] Serialize(OpenApiReviewedContract contract) =>
        JsonSerializer.SerializeToUtf8Bytes(contract, IndentedOptions);

    internal static bool IsValidOperationId(string? value) => value is { Length: > 0 and <= 64 } &&
        char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static bool IsValidStoredContract(OpenApiReviewedContract? contract) =>
        contract is { Version: LegacyContractVersion or ContractVersion, Trust: "reviewed-read-only", Method: "GET" } &&
        contract.SourcePath is { Length: > 0 and <= 32_768 } &&
        IsSha256(contract.SpecSha256) && IsSupportedOpenApiVersion(contract.OpenApiVersion) &&
        contract.ApiTitle is { Length: > 0 and <= 256 } && contract.ApiVersion is { Length: > 0 and <= 256 } &&
        IsValidOperationId(contract.OperationId) && contract.Summary is { Length: > 0 and <= 256 } &&
        contract.Path is { Length: > 0 and <= 256 } && TryNormalizeOrigin(contract.Origin, out _) &&
        contract.Parameters is { Count: <= MaximumParameters } &&
        (contract.Version == LegacyContractVersion
            ? contract.Parameters.All(parameter => parameter.Enum is null)
            : contract.Version == ContractVersion && contract.Parameters.Any(parameter => parameter.Enum is not null) &&
              contract.Parameters.All(IsValidStoredParameter)) &&
        contract.AllowedResponseFields is { Count: > 0 and <= MaximumProperties } && contract.Response is not null &&
        contract.ErrorResponses is { Count: > 0 and <= 16 } && contract.ReviewedUtc != default &&
        contract.ReviewedUtc.Offset == TimeSpan.Zero;

    private static bool TryReadParameters(
        JsonElement operation,
        IReadOnlySet<string> placeholders,
        out IReadOnlyList<OpenApiReviewedParameter> parameters)
    {
        parameters = Array.Empty<OpenApiReviewedParameter>();
        if (!operation.TryGetProperty("parameters", out var items))
        {
            if (placeholders.Count != 0) return false;
            return true;
        }
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > MaximumParameters) return false;
        var result = new List<OpenApiReviewedParameter>(items.GetArrayLength());
        var names = new HashSet<string>(StringComparer.Ordinal);
        var pathNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !OnlyProperties(item, "name", "in", "required", "description", "schema") ||
                !TryGetString(item, "name", out var name) || !IsSafeName(name) || IsSensitiveName(name) ||
                !names.Add(name) || !TryGetString(item, "in", out var location) ||
                location is not ("path" or "query") || !item.TryGetProperty("schema", out var schema) ||
                schema.ValueKind != JsonValueKind.Object ||
                !OnlyProperties(schema, "type", "enum") ||
                !TryGetString(schema, "type", out var type) || !ScalarTypes.Contains(type))
                return false;

            IReadOnlyList<string>? enumValues = null;
            if (schema.TryGetProperty("enum", out var enumElement))
            {
                if (location != "query" || type != "string" || !TryReadStringEnum(enumElement, out enumValues)) return false;
            }

            var required = false;
            if (item.TryGetProperty("required", out var requiredElement))
            {
                if (requiredElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                required = requiredElement.GetBoolean();
            }
            if (location == "path")
            {
                if (!required || !placeholders.Contains(name) || !pathNames.Add(name)) return false;
            }
            result.Add(new OpenApiReviewedParameter(name, location, type, required, enumValues));
        }

        if (!pathNames.SetEquals(placeholders)) return false;
        parameters = result;
        return true;
    }

    private static bool TryReadStringEnum(JsonElement value, out IReadOnlyList<string>? values)
    {
        values = null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 16) return false;
        var result = new List<string>(value.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 512 } text ||
                text.Any(char.IsControl) || !seen.Add(text)) return false;
            result.Add(text);
        }
        values = result;
        return true;
    }

    private static bool IsValidStoredParameter(OpenApiReviewedParameter parameter) =>
        parameter is not null && IsSafeName(parameter.Name) && !IsSensitiveName(parameter.Name) &&
        parameter.In is "path" or "query" && ScalarTypes.Contains(parameter.Type) &&
        (parameter.Enum is null || parameter.In == "query" && parameter.Type == "string" &&
         parameter.Enum.Count is >= 1 and <= 16 && parameter.Enum.All(item => item is { Length: > 0 and <= 512 } &&
             !item.Any(char.IsControl)) && parameter.Enum.Distinct(StringComparer.Ordinal).Count() == parameter.Enum.Count);

    private static bool TryReadResponses(
        JsonElement operation,
        out OpenApiReviewedShape response,
        out IReadOnlyList<OpenApiReviewedError> errorResponses)
    {
        response = new OpenApiReviewedShape([], []);
        errorResponses = Array.Empty<OpenApiReviewedError>();
        if (!operation.TryGetProperty("responses", out var responses) ||
            responses.ValueKind != JsonValueKind.Object || responses.EnumerateObject().Count() is < 2 or > 16)
            return false;

        var foundSuccess = false;
        var errors = new List<OpenApiReviewedError>();
        foreach (var entry in responses.EnumerateObject())
        {
            if (entry.Name.Length != 3 || !int.TryParse(entry.Name, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var status) ||
                entry.Value.ValueKind != JsonValueKind.Object ||
                !OnlyProperties(entry.Value, "description", "content") ||
                !TryGetString(entry.Value, "description", out _) ||
                !entry.Value.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Object || content.EnumerateObject().Count() != 1 ||
                !content.TryGetProperty("application/json", out var media) || media.ValueKind != JsonValueKind.Object ||
                !OnlyProperties(media, "schema") || !media.TryGetProperty("schema", out var schema) ||
                !TryReadShape(schema, out var shape))
                return false;

            if (status == 200)
            {
                if (foundSuccess) return false;
                foundSuccess = true;
                response = shape;
            }
            else if (status is >= 400 and <= 599)
            {
                errors.Add(new OpenApiReviewedError(status, shape));
            }
            else
            {
                return false;
            }
        }
        if (!foundSuccess || errors.Count == 0) return false;
        errorResponses = errors;
        return true;
    }

    private static bool TryReadShape(JsonElement schema, out OpenApiReviewedShape shape)
    {
        shape = new OpenApiReviewedShape([], []);
        if (schema.ValueKind != JsonValueKind.Object ||
            !OnlyProperties(schema, "type", "additionalProperties", "properties", "required") ||
            !TryGetString(schema, "type", out var type) || type != "object" ||
            !schema.TryGetProperty("additionalProperties", out var additional) || additional.ValueKind != JsonValueKind.False ||
            !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object ||
            properties.EnumerateObject().Count() is < 1 or > MaximumProperties)
            return false;

        var projected = new List<OpenApiReviewedProperty>();
        foreach (var property in properties.EnumerateObject())
        {
            if (!IsSafeName(property.Name) ||
                property.Value.ValueKind != JsonValueKind.Object || !OnlyProperties(property.Value, "type") ||
                !TryGetString(property.Value, "type", out var propertyType) || !ScalarTypes.Contains(propertyType))
                return false;
            projected.Add(new OpenApiReviewedProperty(property.Name, propertyType));
        }

        var requiredNames = new List<string>();
        if (schema.TryGetProperty("required", out var required))
        {
            if (required.ValueKind != JsonValueKind.Array || required.GetArrayLength() > MaximumProperties) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in required.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } name ||
                    !seen.Add(name) || projected.All(property => property.Name != name)) return false;
                requiredNames.Add(name);
            }
        }
        shape = new OpenApiReviewedShape(requiredNames, projected);
        return true;
    }

    private static bool TrySelectResponseFields(
        OpenApiReviewedShape source,
        IReadOnlyList<string> requested,
        out OpenApiReviewedShape selected)
    {
        selected = new OpenApiReviewedShape([], []);
        var available = source.Properties.ToDictionary(property => property.Name, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var properties = new List<OpenApiReviewedProperty>(requested.Count);
        foreach (var name in requested)
        {
            if (!IsSafeName(name) || IsSensitiveName(name) || !seen.Add(name) ||
                !available.TryGetValue(name, out var property)) return false;
            properties.Add(property);
        }
        selected = new OpenApiReviewedShape(
            requested.Where(name => source.Required.Contains(name, StringComparer.Ordinal)).ToArray(),
            properties);
        return true;
    }

    private static bool IsValidPathTemplate(string path, out IReadOnlySet<string> placeholders)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        placeholders = names;
        if (path.Length is < 1 or > 256 || path[0] != '/' || path.Contains("//", StringComparison.Ordinal) ||
            path.Contains('\\') || path.Contains('%') || path.Contains('?') || path.Contains('#') ||
            path.Any(char.IsControl)) return false;

        var literal = new StringBuilder();
        for (var index = 0; index < path.Length; index++)
        {
            var current = path[index];
            if (current == '{')
            {
                if (!IsValidLiteralPath(literal.ToString())) return false;
                literal.Clear();
                var end = path.IndexOf('}', index + 1);
                if (end < 0) return false;
                var name = path[(index + 1)..end];
                if (!IsSafeName(name) || !names.Add(name)) return false;
                index = end;
            }
            else if (current == '}') return false;
            else literal.Append(current);
        }
        return IsValidLiteralPath(literal.ToString());
    }

    private static bool IsValidLiteralPath(string literal)
    {
        if (literal.Length == 0) return true;
        if (literal.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('/' or '-' or '_' or '.' or '~')))
            return false;
        return !literal.Split('/').Any(segment => segment is "." or "..");
    }

    private static bool TryNormalizeOrigin(string value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || !value.StartsWith("http://", StringComparison.Ordinal))
            return false;
        var authorityStart = "http://".Length;
        var pathStart = value.IndexOf('/', authorityStart);
        var authority = pathStart < 0 ? value[authorityStart..] : value[authorityStart..pathStart];
        const string host = "127.0.0.1";
        if (!authority.StartsWith(host + ":", StringComparison.Ordinal)) return false;
        var portText = authority[(host.Length + 1)..];

        var portEnd = portText.IndexOf('/');
        if (portEnd >= 0) portText = portText[..portEnd];
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535 || port.ToString(CultureInfo.InvariantCulture) != portText)
            return false;
        var basePath = pathStart < 0 ? string.Empty : value[pathStart..];
        if (basePath.EndsWith("/", StringComparison.Ordinal) || basePath.Contains("//", StringComparison.Ordinal) ||
            basePath.Contains('%') || basePath.Contains('?') || basePath.Contains('#') || basePath.Contains('\\') ||
            basePath.Any(char.IsControl) || basePath.Split('/').Any(segment => segment is "." or "..") ||
            basePath.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('/' or '-' or '_' or '.' or '~')))
            return false;
        normalized = $"http://{host}:{portText}{basePath}";
        return StringComparer.Ordinal.Equals(value, normalized);
    }

    private static bool IsCanonicalSourcePath(string path) =>
        OpenApiLocalFiles.TryGetCanonicalPath(path, mustExist: true, out var canonical) &&
        StringComparer.Ordinal.Equals(path, canonical);

    private static bool IsSupportedOpenApiVersion(string? value)
    {
        if (value is null) return false;
        var pieces = value.Split('.');
        return pieces.Length == 3 && pieces[0] == "3" && pieces[1] is "0" or "1" &&
               pieces[2].Length is > 0 and <= 3 && pieces[2].All(char.IsAsciiDigit);
    }

    private static bool IsSafeName(string? value) => value is { Length: > 0 and <= 64 } &&
        char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');

    private static bool IsSensitiveName(string value)
    {
        var lower = value.ToLowerInvariant();
        return lower.Contains("password", StringComparison.Ordinal) ||
               lower.Contains("secret", StringComparison.Ordinal) ||
               lower.Contains("token", StringComparison.Ordinal) ||
               lower.Contains("authorization", StringComparison.Ordinal) ||
               lower.Contains("credential", StringComparison.Ordinal) ||
               lower.Contains("cookie", StringComparison.Ordinal) ||
               lower.Contains("session", StringComparison.Ordinal) ||
               lower.Contains("bearer", StringComparison.Ordinal) ||
               lower.Contains("email", StringComparison.Ordinal) ||
               lower.Contains("phone", StringComparison.Ordinal) ||
               lower.Contains("address", StringComparison.Ordinal) ||
               lower.Contains("ssn", StringComparison.Ordinal) ||
               lower.Contains("taxid", StringComparison.Ordinal) ||
               lower.Contains("tax_id", StringComparison.Ordinal) ||
               lower.Contains("socialsecurity", StringComparison.Ordinal) ||
               lower.Contains("social_security", StringComparison.Ordinal) ||
               lower.Contains("dateofbirth", StringComparison.Ordinal) ||
               lower.Contains("date_of_birth", StringComparison.Ordinal) ||
               lower.Contains("birthdate", StringComparison.Ordinal) ||
               lower.Contains("creditcard", StringComparison.Ordinal) ||
               lower.Contains("credit_card", StringComparison.Ordinal) ||
               lower.Contains("accountnumber", StringComparison.Ordinal) ||
               lower.Contains("account_number", StringComparison.Ordinal) ||
               lower is "key" or "apikey" or "api_key" or "accesskey" or "access_key" or "privatekey" or "private_key";
    }

    private static bool TryGetString(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String &&
               !string.IsNullOrWhiteSpace(value = property.GetString()!) && value.Length <= 256 && !value.Any(char.IsControl);
    }

    private static bool OnlyProperties(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var allowed = new HashSet<string>(names, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!allowed.Remove(property.Name)) return false;
        return true;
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
        {
            foreach (var item in element.EnumerateArray())
                if (HasDuplicateProperties(item)) return true;
        }
        return false;
    }

    private static bool ContainsForbiddenDeclaration(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name is "$ref" or "security" or "securitySchemes" or "headers" or "servers" ||
                    ContainsForbiddenDeclaration(property.Value)) return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (ContainsForbiddenDeclaration(item)) return true;
        }
        return false;
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

internal static class OpenApiLocalFiles
{
    internal static bool TryGetCanonicalPath(string? path, bool mustExist, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32_768 || !Path.IsPathFullyQualified(path)) return false;
        try
        {
            var full = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(path, full, comparison) || string.IsNullOrEmpty(Path.GetFileName(full)) ||
                (OperatingSystem.IsWindows() && full.StartsWith("\\\\", StringComparison.Ordinal)) ||
                (!OperatingSystem.IsWindows() && full.StartsWith("//", StringComparison.Ordinal))) return false;
            if (OperatingSystem.IsWindows())
            {
                var drive = Path.GetPathRoot(full);
                if (drive is null || new DriveInfo(drive).DriveType != DriveType.Fixed) return false;
            }
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return false;
            HttpClientGrantStore.EnsureNoReparseDirectoryChain(parent, allowFinalMissing: false);
            var attributes = TryGetAttributes(full);
            if (attributes is null && mustExist || attributes is { } found &&
                (found & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
            if (attributes is not null && !TryGetIdentity(full, out _)) return false;
            canonical = full;
            return true;
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            return false;
        }
    }

    internal static bool IsProtectedFile(string path)
    {
        if (!TryGetIdentity(path, out _)) return false;
        if (OperatingSystem.IsWindows()) return HasPrivateWindowsAcl(path);
        try
        {
            var mode = File.GetUnixFileMode(path);
            var shared = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                         UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            return (mode & shared) == 0 &&
                   (mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite)) ==
                   (UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            return false;
        }
    }

    internal static async Task<byte[]> ReadBoundedAsync(
        string path, int limit, CancellationToken cancellationToken, Action? beforeFinalOpen = null)
    {
        if (limit < 0 || limit == int.MaxValue) throw new ArgumentOutOfRangeException(nameof(limit));
        if (!TryGetCanonicalPath(path, mustExist: true, out var canonical)) throw new IOException("Invalid local file.");
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetIdentity(canonical, out var identity)) throw new IOException("Local regular-file identity is unavailable.");
        if (IdentityLength(identity) > limit) throw new InvalidDataException("Local file exceeds its size bound.");
        beforeFinalOpen?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        await using var stream = OpenReadVerified(canonical, identity);
        if (stream.Length > limit) throw new InvalidDataException("Local file exceeds its size bound.");
        var buffer = new byte[limit + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);
            if (read == 0) break;
            total += read;
        }
        if (total > limit) throw new InvalidDataException("Local file exceeds its size bound.");
        if (!HandleMatches(stream, identity) || !PathMatches(canonical, identity))
            throw new IOException("Local file identity changed while reading.");
        return buffer.AsSpan(0, total).ToArray();
    }

    private static long IdentityLength(object identity) => identity switch
    {
        LinuxRegularFile.Identity linux => linux.Length,
        MacOsRegularFile.Identity mac => mac.Length,
        WindowsRegularFile.Identity windows => windows.Length,
        _ => throw new IOException("Local regular-file identity is unavailable.")
    };

    private static Stream OpenReadVerified(string path, object identity) => identity switch
    {
        LinuxRegularFile.Identity linux => LinuxRegularFile.OpenRead(path, linux),
        MacOsRegularFile.Identity mac => MacOsRegularFile.OpenRead(path, mac),
        WindowsRegularFile.Identity windows => WindowsRegularFile.OpenRead(path, windows),
        _ => throw new IOException("Local regular-file identity is unavailable.")
    };

    private static bool HandleMatches(Stream stream, object identity) => identity switch
    {
        LinuxRegularFile.Identity expected => LinuxRegularFile.TryGetHandleIdentity(stream, expected),
        MacOsRegularFile.Identity expected => MacOsRegularFile.TryGetHandleIdentity(stream, expected),
        WindowsRegularFile.Identity expected => WindowsRegularFile.TryGetHandleIdentity(stream, expected),
        _ => false
    };

    private static bool PathMatches(string path, object identity) => identity switch
    {
        LinuxRegularFile.Identity expected => LinuxRegularFile.MatchesPath(path, expected),
        MacOsRegularFile.Identity expected => MacOsRegularFile.MatchesPath(path, expected),
        WindowsRegularFile.Identity expected => WindowsRegularFile.MatchesPath(path, expected),
        _ => false
    };

    private static bool TryGetIdentity(string path, out object identity)
    {
        if (OperatingSystem.IsLinux() && LinuxRegularFile.TryGetIdentity(path, out var linux)) identity = linux;
        else if (OperatingSystem.IsMacOS() && MacOsRegularFile.TryGetIdentity(path, out var mac)) identity = mac;
        else if (OperatingSystem.IsWindows() && WindowsRegularFile.TryGetIdentity(path, out var windows)) identity = windows;
        else { identity = default!; return false; }
        return true;
    }

    internal static async Task WriteAtomicAsync(
        string path, ReadOnlyMemory<byte> bytes, bool overwrite, CancellationToken cancellationToken)
    {
        if (!TryGetCanonicalPath(path, mustExist: false, out var canonical)) throw new IOException("Invalid local file.");
        var parent = Path.GetDirectoryName(canonical)!;
        var temporary = Path.Combine(parent, "." + Path.GetFileName(canonical) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            if (OperatingSystem.IsWindows() && File.Exists(canonical) && !HasPrivateWindowsAcl(canonical))
                throw new UnauthorizedAccessException("OpenAPI control file permissions are not private.");
            await using (var stream = OperatingSystem.IsWindows()
                             ? CreatePrivateWindowsFile(temporary)
                             : CreatePrivateUnixFile(temporary))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetCanonicalPath(canonical, mustExist: false, out _)) throw new IOException("Invalid local file.");
            File.Move(temporary, canonical, overwrite);
            if (!IsProtectedFile(canonical))
                throw new UnauthorizedAccessException("OpenAPI control file permissions could not be verified.");
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static bool IsExpectedFailure(Exception exception) => exception is IOException or UnauthorizedAccessException or
        SecurityException or ArgumentException or NotSupportedException or InvalidOperationException or FormatException or
        CryptographicException;

    [UnsupportedOSPlatform("windows")]
    private static FileStream CreatePrivateUnixFile(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        };
        return new FileStream(path, options);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreatePrivateWindowsFile(string path) =>
        FileSystemAclExtensions.Create(
            new FileInfo(path),
            FileMode.CreateNew,
            System.Security.AccessControl.FileSystemRights.FullControl,
            FileShare.None,
            4096,
            FileOptions.Asynchronous | FileOptions.WriteThrough,
            HttpClientGrantStore.CreatePrivateFileSecurity());

    [SupportedOSPlatform("windows")]
    private static bool HasPrivateWindowsAcl(string path) => HttpClientGrantStore.HasPrivateFileAcl(path);

    private static FileAttributes? TryGetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}

internal static class OpenApiExecutionGrants
{
    private const int MaximumGrantBytes = 8_192;
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 5, CommentHandling = JsonCommentHandling.Disallow };
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static async Task CreateAsync(
        string path, OpenApiReviewedContract contract, DateTimeOffset expiresUtc,
        DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (!OpenApiLocalFiles.TryGetCanonicalPath(path, mustExist: false, out var canonical) ||
            File.Exists(canonical) || expiresUtc.Offset != TimeSpan.Zero || expiresUtc <= now ||
            expiresUtc > now.AddDays(30)) throw new InvalidDataException("Invalid OpenAPI grant.");
        var grant = new OpenApiExecutionGrant(1, ReviewedOpenApiContractStore.Digest(contract),
            contract.OperationId, expiresUtc, null);
        await OpenApiLocalFiles.WriteAtomicAsync(canonical,
            JsonSerializer.SerializeToUtf8Bytes(grant, Options), overwrite: false, cancellationToken);
    }

    internal static async Task<bool> RevokeAsync(
        string path, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var grant = await ReadAsync(path, cancellationToken);
        if (grant is null) return false;
        if (grant.RevokedUtc is not null) return true;
        var revoked = grant with { RevokedUtc = now };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(revoked, Options);
        await OpenApiLocalFiles.WriteAtomicAsync(path, bytes, overwrite: true, cancellationToken);
        return true;
    }

    internal static async Task<bool> AllowsAsync(
        string path, OpenApiReviewedContract contract, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var grant = await ReadAsync(path, cancellationToken);
        if (grant is null || grant.Version != 1 || grant.OperationId != contract.OperationId ||
            grant.ExpiresUtc <= now || grant.ExpiresUtc > now.AddDays(30) || grant.RevokedUtc is not null) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(grant.ContractSha256),
                Convert.FromHexString(ReviewedOpenApiContractStore.Digest(contract)));
        }
        catch (FormatException) { return false; }
    }

    private static async Task<OpenApiExecutionGrant?> ReadAsync(
        string path, CancellationToken cancellationToken)
    {
        try
        {
            if (!OpenApiLocalFiles.TryGetCanonicalPath(path, mustExist: true, out var canonical) ||
                !OpenApiLocalFiles.IsProtectedFile(canonical)) return null;
            var bytes = await OpenApiLocalFiles.ReadBoundedAsync(canonical, MaximumGrantBytes, cancellationToken);
            using var document = JsonDocument.Parse(bytes, DocumentOptions);
            if (HasDuplicates(document.RootElement)) return null;
            var grant = JsonSerializer.Deserialize<OpenApiExecutionGrant>(bytes, Options);
            if (grant is not { Version: 1 } || grant.ContractSha256 is not { Length: 64 } ||
                !grant.ContractSha256.All(Uri.IsHexDigit) || !ReviewedOpenApiContractStore.IsValidOperationId(grant.OperationId) ||
                grant.ExpiresUtc == default || grant.ExpiresUtc.Offset != TimeSpan.Zero ||
                grant.RevokedUtc is { } revoked && revoked.Offset != TimeSpan.Zero) return null;
            return grant;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (OpenApiLocalFiles.IsExpectedFailure(exception) || exception is JsonException)
        {
            return null;
        }
    }

    private static bool HasDuplicates(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().Any(property => !names.Add(property.Name));
    }
}

internal sealed record OpenApiExecutionResult(bool Success, JsonElement Data)
{
    internal static OpenApiExecutionResult Failed => new(false, default);
}

internal static class ReviewedOpenApiExecutor
{
    private static readonly JsonDocumentOptions InputOptions = new() { MaxDepth = 8, CommentHandling = JsonCommentHandling.Disallow };

    internal static async Task<OpenApiExecutionResult> ExecuteAsync(
        string contractPath, string grantPath, ReadOnlyMemory<byte> input, TimeProvider clock,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (input.Length is 0 or > ReviewedOpenApiContractStore.MaximumInputBytes) return OpenApiExecutionResult.Failed;
            var contract = await ReviewedOpenApiContractStore.ReadCurrentAsync(contractPath, cancellationToken);
            if (contract is null || !await OpenApiExecutionGrants.AllowsAsync(grantPath, contract,
                    clock.GetUtcNow(), cancellationToken)) return OpenApiExecutionResult.Failed;
            using var parsedInput = JsonDocument.Parse(input, InputOptions);
            if (!TryReadArguments(contract, parsedInput.RootElement, out var values)) return OpenApiExecutionResult.Failed;
            var requestUri = BuildRequestUri(contract, values);
            if (requestUri is null) return OpenApiExecutionResult.Failed;

            // Reload both reviewed bytes and grant state at the dispatch boundary.
            var finalContract = await ReviewedOpenApiContractStore.ReadCurrentAsync(contractPath, cancellationToken);
            if (finalContract is null || !StringComparer.Ordinal.Equals(
                    ReviewedOpenApiContractStore.Digest(finalContract), ReviewedOpenApiContractStore.Digest(contract)) ||
                !await OpenApiExecutionGrants.AllowsAsync(grantPath, finalContract,
                    clock.GetUtcNow(), cancellationToken)) return OpenApiExecutionResult.Failed;

            var address = IPAddress.Loopback;
            var port = GetPort(contract.Origin);
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                Proxy = null,
                Credentials = null,
                PreAuthenticate = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(2),
                MaxConnectionsPerServer = 1,
                MaxResponseHeadersLength = 16,
                ConnectCallback = (context, token) => ConnectPinnedAsync(context, address, port, token)
            };
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) };
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            request.Headers.Accept.ParseAdd("application/json");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode != HttpStatusCode.OK ||
                !StringComparer.OrdinalIgnoreCase.Equals(response.Content.Headers.ContentType?.MediaType, "application/json") ||
                response.Content.Headers.ContentLength is > ReviewedOpenApiContractStore.MaximumResponseBytes)
                return OpenApiExecutionResult.Failed;

            var body = await ReadResponseAsync(response, deadline.Token);
            if (body is null) return OpenApiExecutionResult.Failed;
            using var responseDocument = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            if (!TryProjectResponse(contract.Response, responseDocument.RootElement, out var projected))
                return OpenApiExecutionResult.Failed;
            return new OpenApiExecutionResult(true, projected);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (OpenApiLocalFiles.IsExpectedFailure(exception) ||
                                          exception is JsonException or HttpRequestException or SocketException or
                                              TaskCanceledException or InvalidDataException)
        {
            return OpenApiExecutionResult.Failed;
        }
    }

    internal static bool TryReadArguments(
        OpenApiReviewedContract contract, JsonElement root, out Dictionary<string, string> values)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object) return false;
        var supplied = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!supplied.TryAdd(property.Name, property.Value)) return false;
        if (supplied.Keys.Any(name => contract.Parameters.All(parameter => parameter.Name != name))) return false;

        foreach (var parameter in contract.Parameters)
        {
            if (!supplied.TryGetValue(parameter.Name, out var value))
            {
                if (parameter.Required) return false;
                continue;
            }
            if (!TryFormatScalar(parameter, value, out var text)) return false;
            values.Add(parameter.Name, text);
        }
        return true;
    }

    private static bool TryFormatScalar(OpenApiReviewedParameter parameter, JsonElement value, out string text)
    {
        text = string.Empty;
        switch (parameter.Type)
        {
            case "string" when value.ValueKind == JsonValueKind.String:
                var raw = value.GetString();
                if (raw is null || raw.Length is 0 or > 512 || raw.Any(char.IsControl)) return false;
                if (parameter.Enum is not null && !parameter.Enum.Contains(raw, StringComparer.Ordinal)) return false;
                if (parameter.In == "path" &&
                    (raw.Length > 128 || raw is "." or ".." || raw.Contains('/') || raw.Contains('\\') || raw.Contains('%')))
                    return false;
                text = raw;
                return true;
            case "integer" when value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var integer):
                text = integer.ToString(CultureInfo.InvariantCulture);
                return true;
            case "number" when value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number):
                text = number.ToString(CultureInfo.InvariantCulture);
                return true;
            case "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                text = value.GetBoolean() ? "true" : "false";
                return true;
            default:
                return false;
        }
    }

    private static Uri? BuildRequestUri(OpenApiReviewedContract contract, IReadOnlyDictionary<string, string> values)
    {
        var path = contract.Path;
        foreach (var parameter in contract.Parameters.Where(item => item.In == "path"))
            path = path.Replace("{" + parameter.Name + "}", Uri.EscapeDataString(values[parameter.Name]), StringComparison.Ordinal);
        if (path.Contains('{') || path.Contains('}')) return null;
        var basePath = GetBasePath(contract.Origin);
        var escapedPath = basePath + path;
        var query = contract.Parameters.Where(item => item.In == "query" && values.ContainsKey(item.Name))
            .Select(item => Uri.EscapeDataString(item.Name) + "=" + Uri.EscapeDataString(values[item.Name]));
        var queryString = string.Join('&', query);
        var authorityEnd = contract.Origin.IndexOf('/', "http://".Length);
        var address = authorityEnd < 0 ? contract.Origin : contract.Origin[..authorityEnd];
        var text = address + escapedPath + (queryString.Length == 0 ? string.Empty : "?" + queryString);
        if (text.Length > 8_192 || !Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            !StringComparer.Ordinal.Equals(uri.Scheme, "http") ||
            !StringComparer.Ordinal.Equals(uri.Host, "127.0.0.1")) return null;
        return uri;
    }

    private static string GetBasePath(string origin)
    {
        var pathStart = origin.IndexOf('/', "http://".Length);
        return pathStart < 0 ? string.Empty : origin[pathStart..];
    }

    private static int GetPort(string origin)
    {
        var authorityStart = "http://".Length;
        var pathStart = origin.IndexOf('/', authorityStart);
        var authority = pathStart < 0 ? origin[authorityStart..] : origin[authorityStart..pathStart];
        var colon = authority.LastIndexOf(':');
        return int.Parse(authority[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture);
    }

    private static async ValueTask<Stream> ConnectPinnedAsync(
        SocketsHttpConnectionContext context, IPAddress address, int port, CancellationToken cancellationToken)
    {
        if (!IPAddress.TryParse(context.DnsEndPoint.Host, out var requestedAddress) ||
            !requestedAddress.Equals(address) || context.DnsEndPoint.Port != port)
            throw new HttpRequestException("Pinned loopback endpoint mismatch.");
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<byte[]?> ReadResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var bytes = new byte[ReviewedOpenApiContractStore.MaximumResponseBytes + 1];
        var total = 0;
        while (total < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(total), cancellationToken);
            if (read == 0) break;
            total += read;
        }
        return total > ReviewedOpenApiContractStore.MaximumResponseBytes
            ? null
            : bytes.AsSpan(0, total).ToArray();
    }

    private static bool TryProjectResponse(OpenApiReviewedShape shape, JsonElement response, out JsonElement projected)
    {
        projected = default;
        if (response.ValueKind != JsonValueKind.Object) return false;
        var source = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in response.EnumerateObject())
            if (!source.TryAdd(property.Name, property.Value)) return false;
        var output = new JsonObject();
        foreach (var property in shape.Properties)
        {
            if (!source.TryGetValue(property.Name, out var value))
            {
                if (shape.Required.Contains(property.Name, StringComparer.Ordinal)) return false;
                continue;
            }
            if (!MatchesType(property.Type, value)) return false;
            output.Add(property.Name, JsonNode.Parse(value.GetRawText()));
        }
        projected = JsonSerializer.SerializeToElement(output);
        return true;
    }

    private static bool MatchesType(string type, JsonElement value) => type switch
    {
        "string" => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= 4096 } text && !text.Any(char.IsControl),
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        "number" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => false
    };
}
