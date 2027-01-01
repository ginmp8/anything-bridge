using System.Text;
using System.Text.Json;

namespace AnythingBridge;

/// <summary>
/// Strictly validates the bounded legacy registry manifest shape before
/// deserialization. Version 1 provenance fields are accepted only as legacy
/// strings or null and are deliberately not trusted; version 2 provenance
/// is required and must match the current inventory-only allowlist.
/// </summary>
internal static class RegistryManifestValidator
{
    internal const int MaximumBytes = 32 * 1024;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 8
    };

    /// <summary>
    /// Validates exact property names, uniqueness and JSON value types. Throws
    /// <see cref="JsonException"/> on any malformed, incompatible or oversized
    /// document. Semantic executable identity checks remain in <see cref="Registry"/>.
    /// </summary>
    internal static void Validate(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is 0 or > MaximumBytes)
            throw new JsonException("Registry manifest is empty or exceeds the size limit.");

        try
        {
            // Reject malformed UTF-8 before comparing decoded property names or values.
            _ = new UTF8Encoding(false, true).GetCharCount(bytes.Span);
            ValidateCore(bytes);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or FormatException)
        {
            throw new JsonException("Registry manifest contains invalid JSON text or values.", exception);
        }
    }

    private static void ValidateCore(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes, DocumentOptions);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Registry manifest must be a JSON object.");

        var version = ReadVersion(root);
        switch (version)
        {
            case 1:
                ValidateVersionOne(root);
                break;
            case 2:
                ValidateVersionTwo(root);
                break;
            default:
                throw new JsonException("Registry manifest version is unsupported.");
        }

        var integrations = root.GetProperty("integrations");
        if (integrations.ValueKind != JsonValueKind.Array || integrations.GetArrayLength() > 1)
            throw new JsonException("Registry manifest integrations must be an array with at most one entry.");

        foreach (var integration in integrations.EnumerateArray())
            ValidateIntegration(integration);
    }

    private static void ValidateVersionOne(JsonElement root)
    {
        // V1 predates trusted provenance. Keep the old optional fields readable
        // so existing legacy inventories still import, but ignore their values.
        ValidateObjectProperties(root, required: ["version", "integrations"],
            optional: ["source", "trust"]);

        ValidateOptionalLegacyProvenance(root, "source");
        ValidateOptionalLegacyProvenance(root, "trust");
    }

    private static void ValidateVersionTwo(JsonElement root)
    {
        ValidateObjectProperties(root, required: ["version", "integrations", "trust", "source"]);

        var trust = root.GetProperty("trust");
        if (trust.ValueKind != JsonValueKind.String ||
            !string.Equals(trust.GetString(), "inventory-only", StringComparison.Ordinal))
            throw new JsonException("Registry trust value is invalid.");

        var source = root.GetProperty("source");
        if (source.ValueKind != JsonValueKind.String ||
            source.GetString() is not ("local-discovery" or "local-removal" or "import" or
                "restore" or "legacy" or "empty"))
            throw new JsonException("Registry source value is invalid.");
    }

    private static int ReadVersion(JsonElement root)
    {
        if (!root.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var value))
            throw new JsonException("Registry manifest version is invalid.");

        return value;
    }

    private static void ValidateIntegration(JsonElement integration)
    {
        ValidateObjectProperties(integration,
            required: ["name", "executablePath", "sha256"]);

        foreach (var propertyName in new[] { "name", "executablePath", "sha256" })
        {
            var property = integration.GetProperty(propertyName);
            if (property.ValueKind != JsonValueKind.String)
                throw new JsonException($"Registry integration field '{propertyName}' must be a string.");
            _ = property.GetString();
        }
    }

    private static void ValidateOptionalLegacyProvenance(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null)
            return;
        if (value.ValueKind != JsonValueKind.String)
            throw new JsonException($"Legacy registry provenance field '{propertyName}' must be a string or null.");
        _ = value.GetString();
    }

    private static void ValidateObjectProperties(
        JsonElement element,
        string[] required,
        string[]? optional = null)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new JsonException("Registry manifest object has an invalid shape.");

        var requiredNames = new HashSet<string>(required, StringComparer.Ordinal);
        var allowedNames = new HashSet<string>(required, StringComparer.Ordinal);
        if (optional is not null)
            allowedNames.UnionWith(optional);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowedNames.Contains(property.Name) || !seen.Add(property.Name))
                throw new JsonException("Registry manifest contains an unknown or duplicate property.");
        }

        if (requiredNames.Any(name => !seen.Contains(name)))
            throw new JsonException("Registry manifest is missing a required property.");
    }
}
