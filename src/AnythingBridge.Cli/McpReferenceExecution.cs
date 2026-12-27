using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AnythingBridge;

internal sealed record McpReferenceExecutionGrant(
    int Version,
    string ManifestPath,
    string ManifestSha256,
    string ToolName,
    string SchemaSha256,
    string ClientId,
    string TokenDigest,
    DateTimeOffset ExpiresUtc);

internal sealed record McpReferenceAuthorization(
    McpReferenceManifest Manifest,
    McpReferenceExecutionGrant Grant,
    string ManifestSha256);

/// <summary>Private, per-client grant files for one exact imported MCP reference.</summary>
internal static class McpReferenceExecutionGrants
{
    internal const int MaximumGrantBytes = 8 * 1024;
    internal static readonly TimeSpan MaximumLifetime = TimeSpan.FromDays(30);

    private static readonly JsonDocumentOptions DocumentOptions = new()
        { MaxDepth = 8, CommentHandling = JsonCommentHandling.Disallow };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static bool IsValidClientId(string? value) =>
        value is { Length: > 0 and <= 64 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    internal static async Task<bool> CreateAsync(
        string manifestPath,
        string grantPath,
        string clientId,
        DateTimeOffset expiresUtc,
        byte[] tokenDigest,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidClientId(clientId) || tokenDigest is not { Length: 32 } ||
            expiresUtc.Offset != TimeSpan.Zero || expiresUtc <= now || expiresUtc > now.Add(MaximumLifetime) ||
            !OpenApiLocalFiles.TryGetCanonicalPath(manifestPath, mustExist: true, out var canonicalManifest) ||
            !OpenApiLocalFiles.IsProtectedFile(canonicalManifest) ||
            !OpenApiLocalFiles.TryGetCanonicalPath(grantPath, mustExist: false, out var canonicalGrant) ||
            File.Exists(canonicalGrant) || SamePath(canonicalManifest, canonicalGrant))
            return false;

        try
        {
            var manifestBytes = await OpenApiLocalFiles.ReadBoundedAsync(
                canonicalManifest, McpReferenceImport.MaximumManifestBytes, cancellationToken);
            if (!McpReferenceImport.TryParseManifest(manifestBytes, out var manifest) || manifest is null ||
                !McpReferenceImport.IsEligibleForReviewedRuntime(manifest))
                return false;

            var review = manifest.Review;
            var grant = new McpReferenceExecutionGrant(
                1,
                canonicalManifest,
                Hash(manifestBytes),
                review.ToolName,
                review.SchemaSha256.ToLowerInvariant(),
                clientId,
                Convert.ToHexString(tokenDigest).ToLowerInvariant(),
                expiresUtc);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(grant, JsonOptions);
            if (bytes.Length > MaximumGrantBytes)
                return false;

            await OpenApiLocalFiles.WriteAtomicAsync(canonicalGrant, bytes, overwrite: false, cancellationToken);
            return OpenApiLocalFiles.IsProtectedFile(canonicalGrant);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (OpenApiLocalFiles.IsExpectedFailure(exception) || exception is JsonException)
        {
            return false;
        }
    }

    internal static async Task<McpReferenceAuthorization?> AuthorizeAsync(
        string manifestPath,
        string grantPath,
        byte[] tokenDigest,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (tokenDigest is not { Length: 32 } ||
            !OpenApiLocalFiles.TryGetCanonicalPath(manifestPath, mustExist: true, out var canonicalManifest) ||
            !OpenApiLocalFiles.IsProtectedFile(canonicalManifest) ||
            !OpenApiLocalFiles.TryGetCanonicalPath(grantPath, mustExist: true, out var canonicalGrant) ||
            !OpenApiLocalFiles.IsProtectedFile(canonicalGrant) || SamePath(canonicalManifest, canonicalGrant))
            return null;

        byte[]? manifestBytes = null;
        byte[]? grantBytes = null;
        byte[]? expectedDigest = null;
        try
        {
            expectedDigest = (byte[])tokenDigest.Clone();
            manifestBytes = await OpenApiLocalFiles.ReadBoundedAsync(
                canonicalManifest, McpReferenceImport.MaximumManifestBytes, cancellationToken);
            grantBytes = await OpenApiLocalFiles.ReadBoundedAsync(
                canonicalGrant, MaximumGrantBytes, cancellationToken);
            if (!McpReferenceImport.TryParseManifest(manifestBytes, out var manifest) || manifest is null ||
                !McpReferenceImport.IsEligibleForReviewedRuntime(manifest) ||
                !TryParseGrant(grantBytes, out var grant) || grant is null ||
                !StringComparer.Ordinal.Equals(grant.ManifestPath, canonicalManifest) ||
                !StringComparer.Ordinal.Equals(grant.ToolName, manifest.Review.ToolName) ||
                !StringComparer.OrdinalIgnoreCase.Equals(grant.SchemaSha256, manifest.Review.SchemaSha256) ||
                !StringComparer.OrdinalIgnoreCase.Equals(grant.ManifestSha256, Hash(manifestBytes)) ||
                grant.ExpiresUtc <= now || grant.ExpiresUtc > now.Add(MaximumLifetime) ||
                !TokenMatches(grant.TokenDigest, expectedDigest))
                return null;

            return new(manifest, grant, Hash(manifestBytes));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (OpenApiLocalFiles.IsExpectedFailure(exception) || exception is JsonException)
        {
            return null;
        }
        finally
        {
            if (manifestBytes is not null) CryptographicOperations.ZeroMemory(manifestBytes);
            if (grantBytes is not null) CryptographicOperations.ZeroMemory(grantBytes);
            if (expectedDigest is not null) CryptographicOperations.ZeroMemory(expectedDigest);
        }
    }

    internal static async Task<bool> RevokeAsync(
        string grantPath,
        CancellationToken cancellationToken = default)
    {
        if (!OpenApiLocalFiles.TryGetCanonicalPath(grantPath, mustExist: true, out var canonicalGrant) ||
            !OpenApiLocalFiles.IsProtectedFile(canonicalGrant))
            return false;
        try
        {
            var bytes = await OpenApiLocalFiles.ReadBoundedAsync(canonicalGrant, MaximumGrantBytes, cancellationToken);
            if (!TryParseGrant(bytes, out _))
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            File.Delete(canonicalGrant);
            return !File.Exists(canonicalGrant);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (OpenApiLocalFiles.IsExpectedFailure(exception) || exception is JsonException)
        {
            return false;
        }
    }

    private static bool TryParseGrant(ReadOnlySpan<byte> bytes, out McpReferenceExecutionGrant? grant)
    {
        grant = null;
        try
        {
            if (bytes.Length is 0 or > MaximumGrantBytes) return false;
            using var document = JsonDocument.Parse(bytes.ToArray(), DocumentOptions);
            var root = document.RootElement;
            if (HasDuplicateProperties(root) ||
                !HasExactProperties(root, "version", "manifestPath", "manifestSha256", "toolName",
                    "schemaSha256", "clientId", "tokenDigest", "expiresUtc") ||
                root.GetProperty("version").ValueKind != JsonValueKind.Number ||
                !root.GetProperty("version").TryGetInt32(out var version) || version != 1)
                return false;

            var parsed = JsonSerializer.Deserialize<McpReferenceExecutionGrant>(bytes, JsonOptions);
            if (parsed is not { Version: 1 } ||
                !OpenApiLocalFiles.TryGetCanonicalPath(parsed.ManifestPath, mustExist: false, out var manifestPath) ||
                !StringComparer.Ordinal.Equals(manifestPath, parsed.ManifestPath) ||
                !McpReferenceImport.IsSha256(parsed.ManifestSha256) ||
                !McpReferenceImport.IsSafeToolName(parsed.ToolName) ||
                !McpReferenceImport.IsSha256(parsed.SchemaSha256) ||
                !IsValidClientId(parsed.ClientId) || !McpReferenceImport.IsSha256(parsed.TokenDigest) ||
                parsed.ExpiresUtc == default || parsed.ExpiresUtc.Offset != TimeSpan.Zero ||
                !HasUtcSuffix(root.GetProperty("expiresUtc")))
                return false;

            grant = parsed;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TokenMatches(string tokenDigestText, byte[] expectedDigest)
    {
        try
        {
            var stored = Convert.FromHexString(tokenDigestText);
            try { return CryptographicOperations.FixedTimeEquals(stored, expectedDigest); }
            finally { CryptographicOperations.ZeroMemory(stored); }
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool HasUtcSuffix(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return false;
        var text = value.GetString();
        return text is not null && (text.EndsWith('Z') || text.EndsWith("+00:00", StringComparison.Ordinal));
    }

    private static bool HasExactProperties(JsonElement value, params string[] keys)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var remaining = new HashSet<string>(keys, StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!remaining.Remove(property.Name)) return false;
        return remaining.Count == 0;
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
        {
            return true;
        }
        return false;
    }

    private static string Hash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool SamePath(string left, string right) =>
        StringComparerForPaths.Equals(left, right);

    private static StringComparer StringComparerForPaths => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
}

/// <summary>One explicitly granted reference tool exposed over local MCP stdio.</summary>
internal static class McpReferenceProxy
{
    internal const int MaximumInputBytes = 8 * 1024;
    internal const int MaximumResultBytes = 16 * 1024;
    internal const int MaximumStringBytes = 4 * 1024;
    internal const double MaximumAbsoluteNumber = 1e100;
    internal const string TokenEnvironmentVariable = GeneratedMcpStdioLauncher.TokenEnvironmentVariable;

    private const int MaximumTools = 32;
    private const int MaximumRequests = 8;
    private const int MaximumRequestBodyBytes = 16 * 1024;
    private const int MaximumResponseBytes = 64 * 1024;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const string DeniedMessage = "The reviewed local MCP reference call was denied or failed.";

    internal static bool IsValidConfiguration(
        string manifestPath,
        string grantPath,
        out string canonicalManifestPath,
        out string canonicalGrantPath)
    {
        canonicalManifestPath = string.Empty;
        canonicalGrantPath = string.Empty;
        if (!OpenApiLocalFiles.TryGetCanonicalPath(manifestPath, mustExist: true, out var manifest) ||
            !OpenApiLocalFiles.IsProtectedFile(manifest) ||
            !OpenApiLocalFiles.TryGetCanonicalPath(grantPath, mustExist: true, out var grant) ||
            !OpenApiLocalFiles.IsProtectedFile(grant) || SamePath(manifest, grant))
            return false;
        canonicalManifestPath = manifest;
        canonicalGrantPath = grant;
        return true;
    }

    internal static async Task RunAsync(
        string manifestPath,
        string grantPath,
        byte[] tokenDigest,
        CancellationToken cancellationToken = default)
    {
        if (tokenDigest is not { Length: 32 } ||
            !IsValidConfiguration(manifestPath, grantPath, out var canonicalManifest, out var canonicalGrant))
            throw new ArgumentException("MCP reference stdio configuration is invalid.");

        var ownedDigest = (byte[])tokenDigest.Clone();
        var active = 0;
        try
        {
            var options = new McpServerOptions
            {
                ServerInfo = new Implementation
                {
                    Name = "Anything Bridge reviewed MCP reference",
                    Version = "0.1.0"
                }
            };
            options.Handlers.ListToolsHandler = async (_, requestCancellation) =>
            {
                using var operationDeadline = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
                operationDeadline.CancelAfter(Deadline);
                var operationToken = operationDeadline.Token;
                operationToken.ThrowIfCancellationRequested();
                if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
                    return new ListToolsResult();
                try
                {
                    var authorization = await McpReferenceExecutionGrants.AuthorizeAsync(
                        canonicalManifest, canonicalGrant, ownedDigest,
                        TimeProvider.System.GetUtcNow(), operationToken);
                    if (authorization is null) return new ListToolsResult();

                    return await WithValidatedSessionAsync(authorization.Manifest.Review,
                        operationToken,
                        (_, _) => Task.FromResult(new ListToolsResult
                        {
                            Tools = [CreateTool(authorization.Manifest.Review)]
                        }));
                }
                catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    return new ListToolsResult();
                }
                finally
                {
                    Volatile.Write(ref active, 0);
                }
            };
            options.Handlers.CallToolHandler = async (request, requestCancellation) =>
            {
                using var operationDeadline = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
                operationDeadline.CancelAfter(Deadline);
                var operationToken = operationDeadline.Token;
                operationToken.ThrowIfCancellationRequested();
                if (request.Params is not { } parameters ||
                    Interlocked.CompareExchange(ref active, 1, 0) != 0)
                    return Denied();
                try
                {
                    var authorization = await McpReferenceExecutionGrants.AuthorizeAsync(
                        canonicalManifest, canonicalGrant, ownedDigest,
                        TimeProvider.System.GetUtcNow(), operationToken);
                    if (authorization is null ||
                        !StringComparer.Ordinal.Equals(parameters.Name, authorization.Manifest.Review.ToolName) ||
                        !TryValidateArguments(parameters.Arguments, authorization.Manifest.Review.InputSchema,
                            out var safeArguments))
                        return Denied();

                    return await WithValidatedSessionAsync(authorization.Manifest.Review,
                        operationToken,
                        async (client, sessionToken) =>
                        {
                            var current = await McpReferenceExecutionGrants.AuthorizeAsync(
                                canonicalManifest, canonicalGrant, ownedDigest,
                                TimeProvider.System.GetUtcNow(), sessionToken);
                            if (!SameAuthorization(authorization, current)) return Denied();
                            sessionToken.ThrowIfCancellationRequested();
                            var result = await client.CallToolAsync(
                                authorization.Manifest.Review.ToolName,
                                safeArguments,
                                cancellationToken: sessionToken);
                            if (result.IsError is true || result.StructuredContent is not JsonElement structured ||
                                !TryProjectStructuredResult(structured, authorization.Manifest.Review.OutputSchema,
                                    out var projected))
                                return Denied();
                            return new CallToolResult { StructuredContent = projected, Content = [] };
                        });
                }
                catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    return Denied();
                }
                finally
                {
                    Volatile.Write(ref active, 0);
                }
            };

            await using var boundedInput = new BoundedMcpStdioInputStream(
                Console.OpenStandardInput(), rejectInvalidJson: true);
            await using var server = McpServer.Create(
                new StreamServerTransport(boundedInput, Console.OpenStandardOutput(), "reviewed-mcp-reference"), options);
            await server.RunAsync(cancellationToken);
            if (boundedInput.RejectedOversizedFrame)
                throw new IOException("MCP stdio frame exceeds 64 KiB.");
            if (boundedInput.RejectedInvalidJsonFrame)
                throw new IOException("MCP stdio frame is invalid JSON.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ownedDigest);
        }
    }

    private static async Task<TResult> WithValidatedSessionAsync<TResult>(
        McpReferenceReview review,
        CancellationToken operationCancellation,
        Func<McpClient, CancellationToken, Task<TResult>> action)
    {
        if (!McpReferenceImport.TryGetEndpoint(review.Uri, out var endpoint))
            throw new InvalidDataException("Pinned endpoint is invalid.");

        var sockets = new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false,
            Credentials = null,
            PreAuthenticate = false,
            MaxConnectionsPerServer = 1,
            MaxResponseHeadersLength = 16
        };
        using var handler = new BoundedReferenceHandler(endpoint, sockets);
        using var httpClient = new HttpClient(handler, disposeHandler: false)
            { Timeout = Timeout.InfiniteTimeSpan };
        var transportOptions = new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
            OAuth = null,
            Name = "anything-bridge-reviewed-mcp-reference"
        };
        await using var transport = new HttpClientTransport(transportOptions, httpClient);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: operationCancellation);
        var tools = await client.ListToolsAsync(cancellationToken: operationCancellation);
        if (!MatchesPinnedReference(client.ServerInfo, tools, review))
            throw new InvalidDataException("Pinned MCP reference identity or schema changed.");
        operationCancellation.ThrowIfCancellationRequested();
        return await action(client, operationCancellation);
    }

    internal static bool MatchesPinnedReference(
        Implementation? serverInfo,
        IEnumerable<McpClientTool> tools,
        McpReferenceReview review)
    {
        var listedTools = tools.Take(MaximumTools + 1).ToArray();
        if (serverInfo is null ||
            !StringComparer.Ordinal.Equals(serverInfo.Name, review.ServerName) ||
            !StringComparer.Ordinal.Equals(serverInfo.Version, review.ServerVersion) ||
            listedTools.Length > MaximumTools)
            return false;

        var matches = listedTools.Where(tool => StringComparer.Ordinal.Equals(
            tool.ProtocolTool.Name, review.ToolName)).ToArray();
        if (matches.Length != 1) return false;
        var selected = matches[0].ProtocolTool;
        if (selected.Annotations is not { ReadOnlyHint: true, DestructiveHint: false } ||
            selected.OutputSchema is not { } outputSchema ||
            !McpReferenceImport.TryReadShape(selected.InputSchema, allowEmpty: true, out _) ||
            !McpReferenceImport.TryReadShape(outputSchema, allowEmpty: false, out _))
            return false;

        return StringComparer.OrdinalIgnoreCase.Equals(
                   McpReferenceImport.HashSchema(selected.InputSchema), review.InputSchemaSha256) &&
               StringComparer.OrdinalIgnoreCase.Equals(
                   McpReferenceImport.HashSchema(outputSchema), review.OutputSchemaSha256) &&
               StringComparer.OrdinalIgnoreCase.Equals(
                   McpReferenceImport.HashSchemaPair(selected.InputSchema, outputSchema), review.SchemaSha256);
    }

    private static bool SameAuthorization(
        McpReferenceAuthorization expected,
        McpReferenceAuthorization? current) =>
        current is not null &&
        StringComparer.Ordinal.Equals(expected.ManifestSha256, current.ManifestSha256) &&
        StringComparer.Ordinal.Equals(expected.Grant.ClientId, current.Grant.ClientId) &&
        StringComparer.Ordinal.Equals(expected.Grant.ManifestSha256, current.Grant.ManifestSha256) &&
        StringComparer.Ordinal.Equals(expected.Grant.ToolName, current.Grant.ToolName) &&
        StringComparer.OrdinalIgnoreCase.Equals(expected.Grant.SchemaSha256, current.Grant.SchemaSha256);

    private static Tool CreateTool(McpReferenceReview review) => new()
    {
        Name = review.ToolName,
        Title = "Reviewed local MCP reference tool",
        Description = "Call one explicitly reviewed local MCP reference tool through its pinned endpoint.",
        InputSchema = McpReferenceImport.CreateSchema(review.InputSchema),
        OutputSchema = McpReferenceImport.CreateSchema(review.OutputSchema),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = true,
            DestructiveHint = false,
            OpenWorldHint = false
        }
    };

    private static bool TryValidateArguments(
        IDictionary<string, JsonElement>? arguments,
        McpReferenceShape shape,
        out Dictionary<string, object?> safeArguments)
    {
        safeArguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (shape.Properties.Count > 16 || shape.Required.Count > 16 ||
            arguments is { Count: > 16 } ||
            arguments is not null && arguments.Keys.Any(key => key.Length > 64))
            return false;

        var properties = shape.Properties.ToDictionary(property => property.Name, StringComparer.Ordinal);
        if (arguments is not null)
        {
            foreach (var pair in arguments)
            {
                if (!properties.TryGetValue(pair.Key, out var property) ||
                    !TryReadScalar(property.Type, pair.Value, out var scalar))
                    return false;
                safeArguments.Add(pair.Key, scalar);
            }
        }

        foreach (var name in shape.Required)
            if (!safeArguments.ContainsKey(name)) return false;
        try
        {
            return JsonSerializer.SerializeToUtf8Bytes(safeArguments).Length <= MaximumInputBytes;
        }
        catch (Exception exception) when (exception is JsonException or EncoderFallbackException)
        {
            return false;
        }
    }

    private static bool TryProjectStructuredResult(
        JsonElement source,
        McpReferenceShape shape,
        out JsonElement projected)
    {
        projected = default;
        if (source.ValueKind != JsonValueKind.Object || shape.Properties.Count is 0 or > 16 ||
            shape.Required.Count > 16)
            return false;

        var properties = shape.Properties.ToDictionary(property => property.Name, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var item in source.EnumerateObject())
        {
            if (!seen.Add(item.Name) || !properties.TryGetValue(item.Name, out var property) ||
                !TryReadScalar(property.Type, item.Value, out var scalar))
                return false;
            values.Add(item.Name, scalar);
        }
        if (shape.Required.Any(name => !seen.Contains(name))) return false;

        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(values);
            if (bytes.Length > MaximumResultBytes) return false;
            projected = JsonSerializer.Deserialize<JsonElement>(bytes);
            return projected.ValueKind == JsonValueKind.Object;
        }
        catch (Exception exception) when (exception is JsonException or EncoderFallbackException)
        {
            return false;
        }
    }

    internal static bool TryReadScalar(string type, JsonElement value, out object? scalar)
    {
        scalar = null;
        switch (type)
        {
            case "string" when value.ValueKind == JsonValueKind.String:
                var text = value.GetString();
                if (text is null || text.Length > MaximumStringBytes) return false;
                try
                {
                    if (StrictUtf8.GetByteCount(text) > MaximumStringBytes) return false;
                }
                catch (EncoderFallbackException)
                {
                    return false;
                }
                scalar = text;
                return true;
            case "integer" when value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var integer):
                scalar = integer;
                return true;
            case "number" when value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) &&
                                double.IsFinite(number) && Math.Abs(number) <= MaximumAbsoluteNumber:
                scalar = number;
                return true;
            case "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                scalar = value.GetBoolean();
                return true;
            default:
                return false;
        }
    }

    private static CallToolResult Denied() => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = DeniedMessage }]
    };

    private static bool SamePath(string left, string right) =>
        (OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Equals(left, right);

    private sealed class BoundedReferenceHandler : DelegatingHandler
    {
        private readonly Uri _endpoint;
        private int _requests;

        internal BoundedReferenceHandler(Uri endpoint, HttpMessageHandler innerHandler) : base(innerHandler) =>
            _endpoint = endpoint;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post || request.RequestUri is null ||
                !StringComparer.Ordinal.Equals(request.RequestUri.AbsoluteUri, _endpoint.AbsoluteUri))
                throw new McpReferenceHttpFailure("endpoint_drift");
            if (Interlocked.Increment(ref _requests) > MaximumRequests)
                throw new McpReferenceHttpFailure("request_limit_exceeded");

            if (request.Content is { } requestContent)
            {
                if (requestContent.Headers.ContentLength is > MaximumRequestBodyBytes)
                    throw new McpReferenceHttpFailure("request_body_too_large");
                var requestBytes = await requestContent.ReadAsByteArrayAsync(cancellationToken);
                if (requestBytes.Length > MaximumRequestBodyBytes)
                    throw new McpReferenceHttpFailure("request_body_too_large");
                var boundedRequestContent = new ByteArrayContent(requestBytes);
                foreach (var header in requestContent.Headers)
                    if (!StringComparer.OrdinalIgnoreCase.Equals(header.Key, "Content-Length"))
                        boundedRequestContent.Headers.TryAddWithoutValidation(header.Key, header.Value);
                request.Content = boundedRequestContent;
                requestContent.Dispose();
            }

            var response = await base.SendAsync(request, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                response.Dispose();
                throw new McpReferenceHttpFailure("redirect_unsupported");
            }
            if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            {
                response.Dispose();
                throw new McpReferenceHttpFailure("response_too_large");
            }

            var content = response.Content;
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
                        throw new McpReferenceHttpFailure("response_too_large");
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

    private sealed class McpReferenceHttpFailure(string code) : Exception
    {
        internal string Code { get; } = code;
    }
}

/// <summary>Caps each LF-delimited UTF-8 JSON-RPC frame before the SDK transport can parse it.</summary>
internal sealed class BoundedMcpStdioInputStream(Stream input, bool rejectInvalidJson = false) : Stream
{
    internal const int MaximumFrameBytes = 64 * 1024;
    private readonly byte[] _frameBuffer = new byte[MaximumFrameBytes + 1];
    private readonly byte[] _readBuffer = new byte[4096];
    private int _readOffset;
    private int _readCount;
    private int _frameLength;
    private int _frameOffset;
    private bool _frameReady;
    private bool _endOfInput;
    internal bool RejectedOversizedFrame { get; private set; }
    internal bool RejectedInvalidJsonFrame { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        if (!_frameReady)
        {
            if (!FillFrame()) return 0;
        }
        var count = Math.Min(buffer.Length, _frameLength - _frameOffset);
        _frameBuffer.AsSpan(_frameOffset, count).CopyTo(buffer);
        _frameOffset += count;
        if (_frameOffset == _frameLength) ResetFrame();
        return count;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        cancellationToken.ThrowIfCancellationRequested();
        if (!_frameReady)
        {
            if (!await FillFrameAsync(cancellationToken).ConfigureAwait(false)) return 0;
        }
        var count = Math.Min(buffer.Length, _frameLength - _frameOffset);
        _frameBuffer.AsMemory(_frameOffset, count).CopyTo(buffer);
        _frameOffset += count;
        if (_frameOffset == _frameLength) ResetFrame();
        return count;
    }

    private bool FillFrame()
    {
        while (!_endOfInput)
        {
            if (_readOffset == _readCount)
            {
                _readCount = input.Read(_readBuffer, 0, _readBuffer.Length);
                _readOffset = 0;
                if (_readCount == 0) _endOfInput = true;
            }
            if (_endOfInput) break;

            var value = _readBuffer[_readOffset];
            if (value != (byte)'\n' && _frameLength == MaximumFrameBytes)
            {
                RejectOversizedFrame();
                return false;
            }
            _readOffset++;
            _frameBuffer[_frameLength++] = value;
            if (value == (byte)'\n')
            {
                if (!ValidateCompletedFrame()) return false;
                _frameReady = true;
                return true;
            }
        }

        _frameReady = _frameLength > 0;
        if (_frameReady && !ValidateCompletedFrame()) return false;
        return _frameReady;
    }

    private async ValueTask<bool> FillFrameAsync(CancellationToken cancellationToken)
    {
        while (!_endOfInput)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_readOffset == _readCount)
            {
                _readCount = await input.ReadAsync(_readBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                _readOffset = 0;
                if (_readCount == 0) _endOfInput = true;
            }
            if (_endOfInput) break;

            var value = _readBuffer[_readOffset];
            if (value != (byte)'\n' && _frameLength == MaximumFrameBytes)
            {
                RejectOversizedFrame();
                return false;
            }
            _readOffset++;
            _frameBuffer[_frameLength++] = value;
            if (value == (byte)'\n')
            {
                if (!ValidateCompletedFrame()) return false;
                _frameReady = true;
                return true;
            }
        }

        _frameReady = _frameLength > 0;
        if (_frameReady && !ValidateCompletedFrame()) return false;
        return _frameReady;
    }

    private bool ValidateCompletedFrame()
    {
        if (!rejectInvalidJson) return true;
        try
        {
            using var document = JsonDocument.Parse(
                _frameBuffer.AsMemory(0, _frameLength),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            return true;
        }
        catch (JsonException)
        {
            RejectedInvalidJsonFrame = true;
            _frameLength = 0;
            _frameOffset = 0;
            _frameReady = false;
            _endOfInput = true;
            return false;
        }
    }

    private void ResetFrame()
    {
        _frameLength = 0;
        _frameOffset = 0;
        _frameReady = false;
    }

    private void RejectOversizedFrame()
    {
        RejectedOversizedFrame = true;
        _frameLength = 0;
        _frameOffset = 0;
        _frameReady = false;
        _endOfInput = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) input.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await input.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
