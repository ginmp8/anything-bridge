using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Client;

namespace AnythingBridge;

internal sealed record McpReferenceProperty(string Name, string Type);
internal sealed record McpReferenceShape(IReadOnlyList<McpReferenceProperty> Properties, IReadOnlyList<string> Required);
internal sealed record McpReferenceReview(
    string Trust,
    string Uri,
    string ServerName,
    string ServerVersion,
    string ToolName,
    bool ReadOnlyHint,
    bool DestructiveHint,
    string SchemaSha256,
    string InputSchemaSha256,
    string OutputSchemaSha256,
    McpReferenceShape InputSchema,
    McpReferenceShape OutputSchema,
    bool PermissionsGranted)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement InputSchemaDefinition { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement OutputSchemaDefinition { get; init; }
}
internal sealed record McpReferenceManifest(int Version, McpReferenceReview Review);
internal sealed record McpReferenceInspection(McpReferenceReview? Review, string? Failure);

/// <summary>Imports a single reviewed local MCP tool as bounded, inventory-only metadata.</summary>
internal static class McpReferenceImport
{
    internal const string Usage = "mcp-reference inspect <http://127.0.0.1:<port>/mcp> <tool-name> | import <absolute-manifest-file> <uri> <server-name> <server-version> <tool-name> <schema-sha256> --confirm | verify <absolute-owner-private-v2-manifest> --confirm | grant <absolute-manifest-file> <absolute-grant-file> <client-id> <expiry-utc-Z> --confirm | revoke <absolute-grant-file> --confirm | remove <absolute-manifest-file> --confirm";
    internal const int MaximumManifestBytes = 16 * 1024;
    private const int MaximumResponseBytes = 64 * 1024;
    private const int MaximumTools = 32;
    private const int MaximumRequests = 8;
    private const int MaximumProperties = 16;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly HashSet<string> ScalarTypes = new(StringComparer.Ordinal)
        { "string", "integer", "number", "boolean" };
    private static readonly JsonDocumentOptions DocumentOptions = new()
        { MaxDepth = 16, CommentHandling = JsonCommentHandling.Disallow };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly JsonSerializerOptions IndentedOptions = new(JsonOptions) { WriteIndented = true };

    internal static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default,
        TextReader? input = null,
        bool inputIsRedirected = false)
    {
        input ??= TextReader.Null;
        try
        {
            if (args is ["mcp-reference", "--help"] or ["mcp-reference", "-h"])
            {
                await output.WriteLineAsync("Usage: anything " + Usage);
                return 0;
            }

            if (args is ["mcp-reference", "inspect", var inspectUri, var inspectToolName])
            {
                if (inspectUri is null || inspectToolName is null)
                    return await FailureAsync(error, "invalid_target", 2);
                var result = await InspectAsync(inspectUri, inspectToolName, cancellationToken);
                if (result.Review is null)
                    return await FailureAsync(error, result.Failure ?? "reference_unavailable", 1);
                await output.WriteLineAsync(JsonSerializer.Serialize(result.Review, IndentedOptions));
                return 0;
            }

            if (args is ["mcp-reference", "import", var importManifestPath, var importUri, var expectedServerName,
                var expectedServerVersion, var importToolName, var expectedSchemaSha256, "--confirm"])
            {
                if (importManifestPath is null || importUri is null || expectedServerName is null ||
                    expectedServerVersion is null || importToolName is null || expectedSchemaSha256 is null ||
                    !TryGetEndpoint(importUri, out _) || !IsSafeIdentity(expectedServerName) ||
                    !IsSafeIdentity(expectedServerVersion) || !IsSafeToolName(importToolName) ||
                    !IsSha256(expectedSchemaSha256) ||
                    !OpenApiLocalFiles.TryGetCanonicalPath(importManifestPath, mustExist: false, out var importCanonicalPath))
                    return await FailureAsync(error, "invalid_configuration", 2);
                if (File.Exists(importCanonicalPath))
                    return await FailureAsync(error, "manifest_exists", 1);

                var inspection = await InspectAsync(importUri, importToolName, cancellationToken);
                if (inspection.Review is null)
                    return await FailureAsync(error, inspection.Failure ?? "reference_unavailable", 1);

                var review = inspection.Review;
                if (!StringComparer.Ordinal.Equals(review.ServerName, expectedServerName) ||
                    !StringComparer.Ordinal.Equals(review.ServerVersion, expectedServerVersion))
                    return await FailureAsync(error, "identity_mismatch", 1);
                if (!StringComparer.OrdinalIgnoreCase.Equals(review.SchemaSha256, expectedSchemaSha256))
                    return await FailureAsync(error, "schema_pin_mismatch", 1);

                var manifest = new McpReferenceManifest(2, review);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, IndentedOptions);
                if (bytes.Length > MaximumManifestBytes)
                    return await FailureAsync(error, "manifest_too_large", 1);
                await OpenApiLocalFiles.WriteAtomicAsync(importCanonicalPath, bytes, overwrite: false, cancellationToken);
                await output.WriteLineAsync("MCP reference metadata imported. Inventory only; no permissions granted.");
                return 0;
            }

            if (args is ["mcp-reference", "verify", var verifyManifestPath, "--confirm"])
            {
                if (verifyManifestPath is null ||
                    !OpenApiLocalFiles.TryGetCanonicalPath(verifyManifestPath, mustExist: true, out var canonicalPath) ||
                    !OpenApiLocalFiles.IsProtectedFile(canonicalPath))
                    return await FailureAsync(error, "manifest_invalid", 2);

                var originalBytes = await OpenApiLocalFiles.ReadBoundedAsync(
                    canonicalPath, MaximumManifestBytes, cancellationToken);
                if (!TryParseManifest(originalBytes, out var manifest) || manifest is not { Version: 2 } ||
                    !IsEligibleForReviewedRuntime(manifest))
                    return await FailureAsync(error, "manifest_invalid", 1);

                var originalHash = SHA256.HashData(originalBytes);
                var inspection = await InspectAsync(manifest.Review.Uri, manifest.Review.ToolName, cancellationToken);
                var metadataMatches = inspection.Review is { } currentReview &&
                    StringComparer.Ordinal.Equals(currentReview.ServerName, manifest.Review.ServerName) &&
                    StringComparer.Ordinal.Equals(currentReview.ServerVersion, manifest.Review.ServerVersion) &&
                    StringComparer.OrdinalIgnoreCase.Equals(currentReview.InputSchemaSha256, manifest.Review.InputSchemaSha256) &&
                    StringComparer.OrdinalIgnoreCase.Equals(currentReview.OutputSchemaSha256, manifest.Review.OutputSchemaSha256) &&
                    StringComparer.OrdinalIgnoreCase.Equals(currentReview.SchemaSha256, manifest.Review.SchemaSha256);

                if (!OpenApiLocalFiles.TryGetCanonicalPath(canonicalPath, mustExist: true, out var currentPath) ||
                    !StringComparer.Ordinal.Equals(currentPath, canonicalPath) ||
                    !OpenApiLocalFiles.IsProtectedFile(currentPath))
                    return await FailureAsync(error, "manifest_changed", 1);
                var currentBytes = await OpenApiLocalFiles.ReadBoundedAsync(
                    currentPath, MaximumManifestBytes, cancellationToken);
                if (!CryptographicOperations.FixedTimeEquals(originalHash, SHA256.HashData(currentBytes)))
                    return await FailureAsync(error, "manifest_changed", 1);
                if (!metadataMatches)
                    return await FailureAsync(error, "metadata_mismatch", 1);
                cancellationToken.ThrowIfCancellationRequested();

                await output.WriteLineAsync("{\"status\":\"verified\",\"scope\":\"current_loopback_metadata_match\",\"runtimeIdentityAuthenticated\":false}");
                return 0;
            }

            if (args is ["mcp-reference", "remove", var removeManifestPath, "--confirm"])
            {
                if (removeManifestPath is null ||
                    !OpenApiLocalFiles.TryGetCanonicalPath(removeManifestPath, mustExist: true, out var removeCanonicalPath) ||
                    !OpenApiLocalFiles.IsProtectedFile(removeCanonicalPath))
                    return await FailureAsync(error, "manifest_invalid", 2);
                var bytes = await OpenApiLocalFiles.ReadBoundedAsync(removeCanonicalPath, MaximumManifestBytes, cancellationToken);
                if (!TryParseManifest(bytes, out _))
                    return await FailureAsync(error, "manifest_invalid", 1);
                File.Delete(removeCanonicalPath);
                await output.WriteLineAsync("MCP reference metadata removed.");
                return 0;
            }

            if (args is ["mcp-reference", "grant", var grantManifestPath, var grantFilePath,
                    var clientId, var expiryText, "--confirm"])
            {
                if (!inputIsRedirected || !McpReferenceExecutionGrants.IsValidClientId(clientId) ||
                    !TryParseExpiryUtc(expiryText, TimeProvider.System.GetUtcNow(), out var expiresUtc) ||
                    !TryGetDistinctProtectedPaths(grantManifestPath, grantFilePath,
                        out var canonicalManifestPath, out var canonicalGrantPath))
                    return await FailureAsync(error, "invalid_grant", 2);

                var tokenDigest = await HttpClientGrantCommands.ReadTokenDigestAsync(input);
                if (tokenDigest is null)
                    return await FailureAsync(error, "invalid_credential", 2);
                try
                {
                    if (!await McpReferenceExecutionGrants.CreateAsync(
                            canonicalManifestPath, canonicalGrantPath, clientId, expiresUtc,
                            tokenDigest, TimeProvider.System.GetUtcNow(), cancellationToken))
                        return await FailureAsync(error, "grant_denied", 1);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(tokenDigest);
                }

                await output.WriteLineAsync("MCP reference client grant created.");
                return 0;
            }

            if (args is ["mcp-reference", "revoke", var revokeGrantPath, "--confirm"])
            {
                if (revokeGrantPath is null ||
                    !OpenApiLocalFiles.TryGetCanonicalPath(revokeGrantPath, mustExist: true, out var canonicalGrantPath) ||
                    !await McpReferenceExecutionGrants.RevokeAsync(canonicalGrantPath, cancellationToken))
                    return await FailureAsync(error, "grant_invalid", 1);
                await output.WriteLineAsync("MCP reference client grant revoked.");
                return 0;
            }

            return await FailureAsync(error, "usage", 2);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return await FailureAsync(error, "cancelled", 1);
        }
        catch (Exception exception) when (OpenApiLocalFiles.IsExpectedFailure(exception) ||
                                          exception is JsonException or InvalidDataException)
        {
            return await FailureAsync(error, "operation_failed", 1);
        }
    }

    internal static async Task<McpReferenceInspection> InspectAsync(
        string uriText,
        string toolName,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetEndpoint(uriText, out var endpoint) || !IsSafeToolName(toolName))
            return new(null, "invalid_target");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline);
        try
        {
            var sockets = new HttpClientHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                UseCookies = false,
                UseDefaultCredentials = false,
                PreAuthenticate = false,
                MaxConnectionsPerServer = 1,
                MaxResponseHeadersLength = 16
            };
            using var handler = new BoundedResponseHandler(endpoint, sockets);
            using var httpClient = new HttpClient(handler, disposeHandler: false)
                { Timeout = Timeout.InfiniteTimeSpan };
            var transportOptions = new HttpClientTransportOptions
            {
                Endpoint = endpoint,
                TransportMode = HttpTransportMode.StreamableHttp,
                EnableStandaloneGetStream = false,
                OAuth = null,
                Name = "anything-bridge-local-mcp-reference"
            };
            await using var transport = new HttpClientTransport(transportOptions, httpClient);
            await using var client = await McpClient.CreateAsync(transport, cancellationToken: deadline.Token);

            var serverInfo = client.ServerInfo;
            if (serverInfo is null || !IsSafeIdentity(serverInfo.Name) || !IsSafeIdentity(serverInfo.Version))
                return new(null, "identity_unsupported");

            var tools = await client.ListToolsAsync(cancellationToken: deadline.Token);
            if (tools.Count > MaximumTools)
                return new(null, "inventory_too_large");
            var matches = tools.Where(tool => StringComparer.Ordinal.Equals(tool.ProtocolTool.Name, toolName)).ToArray();
            if (matches.Length == 0)
                return new(null, "tool_missing");
            if (matches.Length != 1)
                return new(null, "tool_ambiguous");

            var selected = matches[0].ProtocolTool;
            if (selected.Annotations is not { ReadOnlyHint: true, DestructiveHint: false })
                return new(null, "tool_not_read_only");
            if (selected.OutputSchema is not { } outputSchema ||
                !TryReadShape(selected.InputSchema, allowEmpty: true, out var inputShape) ||
                !TryReadShape(outputSchema, allowEmpty: false, out var outputShape))
                return new(null, "schema_unsupported");

            var inputHash = HashSchema(selected.InputSchema);
            var outputHash = HashSchema(outputSchema);
            var review = new McpReferenceReview(
                "inventory-only",
                uriText,
                serverInfo.Name,
                serverInfo.Version,
                selected.Name,
                true,
                false,
                HashSchemaPair(selected.InputSchema, outputSchema),
                inputHash,
                outputHash,
                inputShape,
                outputShape,
                false)
            {
                InputSchemaDefinition = selected.InputSchema.Clone(),
                OutputSchemaDefinition = outputSchema.Clone()
            };
            return new(review, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new(null, "timeout");
        }
        catch (McpReferenceFailure exception)
        {
            return new(null, exception.Code);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            return new(null, "reference_unavailable");
        }
    }

    internal static bool TryGetEndpoint(string value, out Uri endpoint)
    {
        endpoint = null!;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttp || parsed.Host != "127.0.0.1" ||
            parsed.Port is < 1024 or > 65535 || parsed.UserInfo.Length != 0 ||
            parsed.Query.Length != 0 || parsed.Fragment.Length != 0 || parsed.AbsolutePath != "/mcp" ||
            !StringComparer.Ordinal.Equals(value, $"http://127.0.0.1:{parsed.Port}/mcp"))
            return false;
        endpoint = parsed;
        return true;
    }

    internal static bool TryReadShape(JsonElement schema, bool allowEmpty, out McpReferenceShape shape)
    {
        shape = new([], []);
        if (schema.ValueKind != JsonValueKind.Object ||
            !TryGetExactProperties(schema, ["type", "properties", "required", "additionalProperties"],
                ["type", "properties", "additionalProperties"]) ||
            schema.GetProperty("type").ValueKind != JsonValueKind.String ||
            schema.GetProperty("type").GetString() != "object" ||
            schema.GetProperty("additionalProperties").ValueKind != JsonValueKind.False)
            return false;

        var propertiesElement = schema.GetProperty("properties");
        if (propertiesElement.ValueKind != JsonValueKind.Object ||
            propertiesElement.EnumerateObject().Count() > MaximumProperties ||
            (!allowEmpty && propertiesElement.EnumerateObject().Count() == 0))
            return false;

        var properties = new List<McpReferenceProperty>();
        var propertyNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in propertiesElement.EnumerateObject())
        {
            if (!IsSafeToolName(property.Name) || IsCredentialPropertyName(property.Name) ||
                !propertyNames.Add(property.Name) ||
                property.Value.ValueKind != JsonValueKind.Object ||
                !TryGetExactProperties(property.Value, ["type"], ["type"]) ||
                property.Value.GetProperty("type").ValueKind != JsonValueKind.String ||
                property.Value.GetProperty("type").GetString() is not { } type || !ScalarTypes.Contains(type))
                return false;
            properties.Add(new(property.Name, type));
        }

        var required = new List<string>();
        if (schema.TryGetProperty("required", out var requiredElement))
        {
            if (requiredElement.ValueKind != JsonValueKind.Array || requiredElement.GetArrayLength() > MaximumProperties)
                return false;
            foreach (var item in requiredElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } name ||
                    !propertyNames.Contains(name) || required.Contains(name, StringComparer.Ordinal))
                    return false;
                required.Add(name);
            }
        }
        shape = new(properties, required);
        return true;
    }

    private static bool IsValidShape(McpReferenceShape? shape, bool allowEmpty)
    {
        if (shape?.Properties is null || shape.Required is null ||
            shape.Properties.Count > MaximumProperties ||
            (!allowEmpty && shape.Properties.Count == 0)) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in shape.Properties)
            if (property is null || !IsSafeToolName(property.Name) ||
                IsCredentialPropertyName(property.Name) || !names.Add(property.Name) ||
                !ScalarTypes.Contains(property.Type)) return false;
        var required = new HashSet<string>(StringComparer.Ordinal);
        return shape.Required.Count <= MaximumProperties && shape.Required.All(name =>
            IsSafeToolName(name) && names.Contains(name) && required.Add(name));
    }

    private static bool IsValidReview(McpReferenceReview? review) =>
        review is
        {
            Trust: "inventory-only",
            ReadOnlyHint: true,
            DestructiveHint: false,
            PermissionsGranted: false
        } && TryGetEndpoint(review.Uri, out _) && IsSafeIdentity(review.ServerName) &&
        IsSafeIdentity(review.ServerVersion) && IsSafeToolName(review.ToolName) &&
        IsSha256(review.SchemaSha256) && IsSha256(review.InputSchemaSha256) && IsSha256(review.OutputSchemaSha256) &&
        IsValidShape(review.InputSchema, allowEmpty: true) && IsValidShape(review.OutputSchema, allowEmpty: false);

    internal static bool HasConsistentSchemaDefinitions(McpReferenceReview review)
    {
        if (!TryReadShape(review.InputSchemaDefinition, allowEmpty: true, out var inputShape) ||
            !TryReadShape(review.OutputSchemaDefinition, allowEmpty: false, out var outputShape) ||
            !SameShape(inputShape, review.InputSchema) || !SameShape(outputShape, review.OutputSchema))
            return false;
        return StringComparer.OrdinalIgnoreCase.Equals(
                   HashSchema(review.InputSchemaDefinition), review.InputSchemaSha256) &&
               StringComparer.OrdinalIgnoreCase.Equals(
                   HashSchema(review.OutputSchemaDefinition), review.OutputSchemaSha256) &&
               StringComparer.OrdinalIgnoreCase.Equals(
                   HashSchemaPair(review.InputSchemaDefinition, review.OutputSchemaDefinition), review.SchemaSha256);
    }

    internal static bool IsEligibleForReviewedRuntime(McpReferenceManifest manifest) =>
        manifest.Version == 2 && HasConsistentSchemaDefinitions(manifest.Review);

    private static bool SameShape(McpReferenceShape left, McpReferenceShape right) =>
        left.Properties.SequenceEqual(right.Properties) &&
        left.Required.SequenceEqual(right.Required, StringComparer.Ordinal);

    internal static bool TryParseManifest(ReadOnlySpan<byte> bytes, out McpReferenceManifest? manifest)
    {
        manifest = null;
        try
        {
            if (bytes.Length is 0 or > MaximumManifestBytes) return false;
            using var document = JsonDocument.Parse(bytes.ToArray(), DocumentOptions);
            var root = document.RootElement;
            if (HasDuplicateProperties(root) ||
                !TryGetExactProperties(root, ["version", "review"], ["version", "review"]) ||
                root.GetProperty("version").ValueKind != JsonValueKind.Number ||
                !root.GetProperty("version").TryGetInt32(out var version) || version is not (1 or 2))
                return false;

            var legacyReviewProperties = new[]
            {
                "trust", "uri", "serverName", "serverVersion", "toolName", "readOnlyHint", "destructiveHint",
                "schemaSha256", "inputSchemaSha256", "outputSchemaSha256", "inputSchema", "outputSchema",
                "permissionsGranted"
            };
            var currentReviewProperties = legacyReviewProperties.Concat(
                ["inputSchemaDefinition", "outputSchemaDefinition"]).ToArray();
            var reviewProperties = version == 1 ? legacyReviewProperties : currentReviewProperties;
            if (!TryGetExactProperties(root.GetProperty("review"), reviewProperties, reviewProperties))
                return false;

            var review = JsonSerializer.Deserialize<McpReferenceReview>(root.GetProperty("review").GetRawText(), JsonOptions);
            if (!IsValidReview(review) || version == 2 && !HasConsistentSchemaDefinitions(review!)) return false;
            manifest = new(version, review!);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
                if (!names.Add(property.Name) || HasDuplicateProperties(property.Value)) return true;
        }
        else if (element.ValueKind == JsonValueKind.Array && element.EnumerateArray().Any(HasDuplicateProperties))
            return true;
        return false;
    }

    private static bool TryGetExactProperties(JsonElement element, string[] allowed, string[] required)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name)) return false;
        return required.All(seen.Contains);
    }

    internal static string HashSchema(JsonElement schema) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(schema))).ToLowerInvariant();

    internal static string HashSchemaPair(JsonElement input, JsonElement output)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("inputSchema");
            input.WriteTo(writer);
            writer.WritePropertyName("outputSchema");
            output.WriteTo(writer);
            writer.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }

    internal static bool IsSafeIdentity(string? value) =>
        value is { Length: > 0 and <= 64 } &&
        value[0] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' &&
        value.All(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or
            >= '0' and <= '9' or '_' or '-' or '.' or ' ');

    internal static bool IsSafeToolName(string? value) =>
        value is { Length: > 0 and <= 64 } &&
        value[0] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' &&
        value.All(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or
            >= '0' and <= '9' or '_' or '-');

    internal static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal static bool IsCredentialPropertyName(string value)
    {
        var lower = value.ToLowerInvariant();
        var compact = lower.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal);
        return lower.Contains("password", StringComparison.Ordinal) ||
               lower.Contains("secret", StringComparison.Ordinal) ||
               lower.Contains("token", StringComparison.Ordinal) ||
               lower.Contains("authorization", StringComparison.Ordinal) ||
               lower.Contains("credential", StringComparison.Ordinal) ||
               lower.Contains("cookie", StringComparison.Ordinal) ||
               lower.Contains("bearer", StringComparison.Ordinal) ||
               compact is "auth" or "key" or "apikey" or "accesskey" or "privatekey" or "clientkey";
    }

    internal static JsonElement CreateSchema(McpReferenceShape shape)
    {
        var properties = shape.Properties.ToDictionary(
            property => property.Name,
            property => new { type = property.Type },
            StringComparer.Ordinal);
        return JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties,
            required = shape.Required,
            additionalProperties = false
        });
    }

    private static bool TryGetDistinctProtectedPaths(
        string manifestPath,
        string grantPath,
        out string canonicalManifestPath,
        out string canonicalGrantPath)
    {
        canonicalManifestPath = string.Empty;
        canonicalGrantPath = string.Empty;
        if (!OpenApiLocalFiles.TryGetCanonicalPath(manifestPath, mustExist: true, out var manifest) ||
            !OpenApiLocalFiles.IsProtectedFile(manifest) ||
            !OpenApiLocalFiles.TryGetCanonicalPath(grantPath, mustExist: false, out var grant))
            return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(manifest, grant, comparison) || File.Exists(grant)) return false;
        canonicalManifestPath = manifest;
        canonicalGrantPath = grant;
        return true;
    }

    private static bool TryParseExpiryUtc(string text, DateTimeOffset now, out DateTimeOffset expiry)
    {
        expiry = default;
        if (text.Length is < 20 or > 28 || !text.EndsWith('Z') ||
            !DateTimeOffset.TryParseExact(text,
                ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out expiry))
            return false;
        return expiry.Offset == TimeSpan.Zero && expiry > now && expiry <= now.AddDays(30);
    }

    private static async Task<int> FailureAsync(TextWriter error, string code, int exitCode)
    {
        var safeCode = code.All(character => character is >= 'a' and <= 'z' or '_') ? code : "operation_failed";
        await error.WriteLineAsync($"MCP reference operation failed: {safeCode}.");
        if (safeCode == "usage")
            await error.WriteLineAsync("Usage: anything " + Usage);
        return exitCode;
    }

    private sealed class BoundedResponseHandler : DelegatingHandler
    {
        private readonly Uri _endpoint;
        private int _requests;

        internal BoundedResponseHandler(Uri endpoint, HttpMessageHandler innerHandler) : base(innerHandler) =>
            _endpoint = endpoint;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri != _endpoint || request.Method != HttpMethod.Post)
                throw new McpReferenceFailure("endpoint_drift");
            if (Interlocked.Increment(ref _requests) > MaximumRequests)
                throw new McpReferenceFailure("request_limit_exceeded");

            var response = await base.SendAsync(request, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                response.Dispose();
                throw new McpReferenceFailure("redirect_unsupported");
            }

            var content = response.Content;
            if (content.Headers.ContentLength is > MaximumResponseBytes)
            {
                response.Dispose();
                throw new McpReferenceFailure("response_too_large");
            }

            try
            {
                await using var source = await content.ReadAsStreamAsync(cancellationToken);
                using var captured = new MemoryStream();
                var buffer = new byte[8192];
                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    if (captured.Length + read > MaximumResponseBytes)
                        throw new McpReferenceFailure("response_too_large");
                    await captured.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                var boundedContent = new ByteArrayContent(captured.ToArray());
                foreach (var header in content.Headers)
                    if (!StringComparer.OrdinalIgnoreCase.Equals(header.Key, "Content-Length"))
                        boundedContent.Headers.TryAddWithoutValidation(header.Key, header.Value);
                response.Content = boundedContent;
                content.Dispose();
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }

    private sealed class McpReferenceFailure(string code) : Exception
    {
        internal string Code { get; } = code;
    }
}
