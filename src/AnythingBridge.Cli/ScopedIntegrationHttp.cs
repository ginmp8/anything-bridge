using System.Net;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AnythingBridge;

/// <summary>
/// An opt-in, stateless SDK gateway for exact operator-authorized catalog entries.
/// It never installs a global/static tool collection, so SDK list and call handlers
/// remain the sole source of visible and executable tools.
/// </summary>
internal static class ScopedIntegrationHttp
{
    private const string OperationIdHeader = "Anything-Bridge-Operation-Id";
    private const string UnavailableMessage = "The requested integration is unavailable or failed.";
    private const int MaximumActivePosts = 2;
    private static readonly byte[] ReceiptScopeDomain = "AnythingBridge.ScopedExecutionReceipt.Scope.v1\0"u8.ToArray();
    private static readonly JsonElement EmptyObjectSchema = CreateEmptyObjectSchema();

    /// <summary>Production CLI validation. Port zero is reserved for in-process tests.</summary>
    internal static bool IsValidConfiguration(int port, string catalogPath, string grantsPath) =>
        port is >= 1024 and <= 65535 && TryGetDistinctLocalPaths(catalogPath, grantsPath, out _, out _);

    /// <summary>Creates an application for tests or hosting. Port zero asks Kestrel for an ephemeral port.</summary>
    internal static WebApplication BuildApplication(int port, string catalogPath, string grantsPath,
        IScopedIntegrationDispatcher dispatcher, TimeProvider? clock = null,
        ExecutionReceiptJournal? receipts = null, Action? afterReceiptBegin = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (receipts is { IsScoped: false })
            throw new ArgumentException("Scoped gateway requires its own initialized journal mode.", nameof(receipts));
        if ((port != 0 && (port < 1024 || port > 65535)) || !TryGetDistinctLocalPaths(catalogPath, grantsPath, out var canonicalCatalog, out var canonicalGrants))
            throw new ArgumentException("Scoped gateway configuration is invalid.");

        var policy = new ScopedIntegrationPolicy(canonicalCatalog, canonicalGrants, clock ?? TimeProvider.System);
        var builder = WebApplication.CreateSlimBuilder(Array.Empty<string>());
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = 65_536;
            options.Limits.MaxRequestHeadersTotalSize = 16_384;
        });

        var accessor = new HttpContextAccessor();
        builder.Services.AddSingleton<IHttpContextAccessor>(accessor);
        var requestDigestKey = new object();
        var operationIdKey = new object();
        var activePosts = new List<byte[]>(MaximumActivePosts);
        var activeBackends = new List<byte[]>(MaximumActivePosts);

        builder.Services.AddMcpServer(options =>
        {
            options.ServerInfo = new Implementation { Name = "Anything Bridge", Version = "0.1.0" };
            // Do not set ToolCollection. In SDK 2.4.1 it augments list and takes
            // precedence on call, which could leak or bypass per-client scopes.
            options.Handlers.ListToolsHandler = async (_, cancellationToken) =>
            {
                var digest = CurrentDigest(accessor, requestDigestKey);
                if (digest is null)
                    return new ListToolsResult();
                try
                {
                    var authorized = await policy.ListAuthorizedAsync(digest, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    return new ListToolsResult { Tools = authorized.Where(IsSupportedHttpKind).Select(CreateTool).ToList() };
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception) when (IsExpectedFailure(exception)) { return new ListToolsResult(); }
            };
            options.Handlers.CallToolHandler = async (request, cancellationToken) =>
            {
                var digest = CurrentDigest(accessor, requestDigestKey);
                var parameters = request.Params;
                if (digest is null || parameters is null ||
                    !ScopedIntegrationGrants.IsIntegrationId(parameters.Name) ||
                    parameters.Arguments is { Count: > 0 })
                    return Denied();

                // Independent authorized clients may dispatch concurrently, but
                // never queue or rely exclusively on transport POST admission.
                cancellationToken.ThrowIfCancellationRequested();
                lock (activeBackends)
                {
                    if (activeBackends.Count >= MaximumActivePosts ||
                        activeBackends.Any(active => CryptographicOperations.FixedTimeEquals(active, digest)))
                        return Denied();
                    activeBackends.Add(digest);
                }
                try
                {
                    var selected = await policy.AuthorizeAsync(digest, parameters.Name, cancellationToken);
                    if (selected is null || !IsSupportedHttpKind(selected))
                        return Denied();

                    // Reload catalog and grants after admission, then dispatch immediately
                    // against the exact same generation and scope fingerprint.
                    var current = await policy.ReauthorizeAsync(digest, selected, cancellationToken);
                    if (current is null || !IsSupportedHttpKind(current))
                        return Denied();
                    cancellationToken.ThrowIfCancellationRequested();

                    var context = accessor.HttpContext;
                    if (context?.Items[operationIdKey] is Guid operationId)
                    {
                        if (receipts is null)
                            return Denied();
                        var receiptClientId = DeriveReceiptScopeBinding(digest, current);
                        try
                        {
                            if (!receipts.TryBegin(receiptClientId, operationId))
                                return Denied();
                        }
                        catch (Exception exception) when (IsReceiptFailure(exception))
                        {
                            return Denied();
                        }

                        try
                        {
                            // Admission is durable. The internal test hook permits a causal
                            // revocation between that write and fresh grant reads, never changes policy.
                            afterReceiptBegin?.Invoke();
                            cancellationToken.ThrowIfCancellationRequested();
                            var admitted = await policy.ReauthorizeAsync(digest, current, cancellationToken);
                            if (admitted is null || !IsSupportedHttpKind(admitted))
                            {
                                TryInterrupt(receipts, receiptClientId, operationId);
                                return Denied();
                            }
                            cancellationToken.ThrowIfCancellationRequested();
                            var receiptResult = await dispatcher.DispatchAsync(admitted, cancellationToken);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (receiptResult is null || receiptResult.IsError is true ||
                                !receipts.TryComplete(receiptClientId, operationId))
                            {
                                TryInterrupt(receipts, receiptClientId, operationId);
                                return Denied();
                            }
                            cancellationToken.ThrowIfCancellationRequested();
                            return receiptResult;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            TryInterrupt(receipts, receiptClientId, operationId);
                            throw;
                        }
                        catch (Exception exception) when (IsReceiptFailure(exception))
                        {
                            TryInterrupt(receipts, receiptClientId, operationId);
                            return Denied();
                        }
                        catch (Exception)
                        {
                            TryInterrupt(receipts, receiptClientId, operationId);
                            return Denied();
                        }
                    }

                    try
                    {
                        var result = await dispatcher.DispatchAsync(current, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        return result is null || result.IsError is true ? Denied() : result;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception) { return Denied(); }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception) when (IsExpectedFailure(exception)) { return Denied(); }
                finally
                {
                    lock (activeBackends) activeBackends.Remove(digest);
                }
            };
        }).WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var boundPort = port == 0 ? context.Connection.LocalPort : port;
            if (context.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer) ||
                !string.Equals(request.Host.Host, "127.0.0.1", StringComparison.Ordinal) ||
                request.Host.Port != boundPort || request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var supplied = request.Headers.Authorization;
            if (supplied.Count != 1 || supplied[0] is not { } header ||
                !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                return;
            }

            var digest = ScopedHttp.TokenDigest(header[7..]);
            if (digest is null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                return;
            }

            var admittedPost = false;
            try
            {
                bool authenticated;
                try { authenticated = await policy.AuthenticateAsync(digest, context.RequestAborted); }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
                catch (Exception) { authenticated = false; }
                if (!authenticated)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    return;
                }

                if (request.Headers.TryGetValue(OperationIdHeader, out var operationIds))
                {
                    if (!HttpMethods.IsPost(request.Method) || operationIds.Count != 1 ||
                        operationIds[0] is not { } operationText || operationText.Length != 32 ||
                        !Guid.TryParseExact(operationText, "N", out var operationId) || operationId == Guid.Empty ||
                        !string.Equals(operationText, operationId.ToString("N"), StringComparison.Ordinal))
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }
                    if (receipts is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }
                    context.Items[operationIdKey] = operationId;
                }

                context.Items[requestDigestKey] = digest;
                if (HttpMethods.IsPost(request.Method))
                {
                    lock (activePosts)
                    {
                        if (activePosts.Count >= MaximumActivePosts ||
                            activePosts.Any(active => CryptographicOperations.FixedTimeEquals(active, digest)))
                        {
                            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                            return;
                        }
                        activePosts.Add(digest);
                        admittedPost = true;
                    }
                }

                await next(context);
            }
            finally
            {
                if (admittedPost)
                {
                    lock (activePosts)
                        activePosts.Remove(digest);
                }
                context.Items.Remove(requestDigestKey);
                context.Items.Remove(operationIdKey);
                CryptographicOperations.ZeroMemory(digest);
            }
        });
        app.MapMcp("/mcp");
        return app;
    }

    private static Guid DeriveReceiptScopeBinding(byte[] tokenDigest, ScopedIntegration integration)
    {
        var scope = Encoding.UTF8.GetBytes(string.Join("\0", integration.Id,
            integration.Generation.ToString("N"), integration.Kind, integration.ScopeFingerprint));
        var input = new byte[ReceiptScopeDomain.Length + tokenDigest.Length + scope.Length + 1];
        var hash = new byte[32];
        try
        {
            ReceiptScopeDomain.CopyTo(input, 0);
            tokenDigest.CopyTo(input, ReceiptScopeDomain.Length);
            scope.CopyTo(input, ReceiptScopeDomain.Length + tokenDigest.Length);
            for (var discriminator = 0; discriminator < 2; discriminator++)
            {
                input[^1] = (byte)discriminator;
                SHA256.HashData(input, hash);
                var id = new Guid(hash.AsSpan(0, 16));
                if (id != Guid.Empty) return id;
            }
            throw new CryptographicException("Could not derive a nonempty receipt scope binding.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
            CryptographicOperations.ZeroMemory(input);
            CryptographicOperations.ZeroMemory(scope);
        }
    }

    private static bool IsReceiptFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or
            ArgumentException or CryptographicException or SecurityException;

    private static void TryInterrupt(ExecutionReceiptJournal receipts, Guid clientId, Guid operationId)
    {
        try { _ = receipts.TryInterrupt(clientId, operationId); }
        catch (Exception exception) when (IsReceiptFailure(exception)) { }
    }

    internal static async Task RunAsync(int port, string catalogPath, string grantsPath,
        IScopedIntegrationDispatcher dispatcher, CancellationToken cancellationToken = default,
        Func<Task>? afterStarted = null, TimeProvider? clock = null,
        ExecutionReceiptJournal? receipts = null)
    {
        if (!IsValidConfiguration(port, catalogPath, grantsPath))
            throw new ArgumentException("Scoped gateway configuration is invalid.");
        await using var app = BuildApplication(port, catalogPath, grantsPath, dispatcher, clock, receipts);
        await app.StartAsync(cancellationToken);
        if (afterStarted is not null)
            await afterStarted();
        await app.WaitForShutdownAsync(cancellationToken);
    }

    // New reviewed Git conversion is intentionally stdio-only until HTTP
    // receives its own descriptor and multi-client contract validation.
    private static bool IsSupportedHttpKind(ScopedIntegration integration) =>
        integration.Kind is ScopedIntegrationCatalog.GitHubRepositoryMetadataKind or
            ScopedIntegrationCatalog.DotnetSdkInventoryKind or
            ScopedIntegrationCatalog.DotnetSdkVersionKind;

    private static Tool CreateTool(ScopedIntegration integration) => new()
    {
        Name = integration.Id,
        Title = integration.Id,
        Description = integration.Kind switch
        {
            ScopedIntegrationCatalog.GitHubRepositoryMetadataKind =>
                "Read metadata for the exact GitHub repository selected by the local operator. Takes no arguments.",
            ScopedIntegrationCatalog.DotnetSdkInventoryKind =>
                "Read .NET SDK inventory from the pinned standard host. Takes no arguments.",
            ScopedIntegrationCatalog.DotnetSdkVersionKind =>
                "Inspect the effective .NET SDK version using the separately pinned standard host. Takes no arguments.",
            _ => "Read the operator-selected integration. Takes no arguments."
        },
        InputSchema = EmptyObjectSchema,
        OutputSchema = integration.Kind == ScopedIntegrationCatalog.DotnetSdkVersionKind
            ? DotnetVersionOutputSchema : null,
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = true,
            DestructiveHint = false,
            IdempotentHint = true,
            OpenWorldHint = integration.Kind == ScopedIntegrationCatalog.GitHubRepositoryMetadataKind
        }
    };

    private static byte[]? CurrentDigest(IHttpContextAccessor accessor, object requestDigestKey)
    {
        var context = accessor.HttpContext;
        return context is not null && context.Items.TryGetValue(requestDigestKey, out var value) &&
            value is byte[] { Length: 32 } digest ? digest : null;
    }

    private static CallToolResult Denied() => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = UnavailableMessage }]
    };

    private static JsonElement CreateEmptyObjectSchema()
    {
        using var document = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}");
        return document.RootElement.Clone();
    }

    private static JsonElement DotnetVersionOutputSchema
    {
        get
        {
            using var document = JsonDocument.Parse("""
                {"type":"object","additionalProperties":false,"required":["version","executableSha256","sdkVersion"],"properties":{"version":{"type":"integer","const":1},"executableSha256":{"type":"string","pattern":"^[0-9a-f]{64}$"},"sdkVersion":{"type":"string","pattern":"^[0-9]+\\.[0-9]+\\.[0-9]+(?:-[A-Za-z0-9.-]+)?$","maxLength":127}}}
                """);
            return document.RootElement.Clone();
        }
    }

    private static bool TryGetDistinctLocalPaths(string? catalogPath, string? grantsPath,
        out string canonicalCatalog, out string canonicalGrants)
    {
        canonicalCatalog = string.Empty;
        canonicalGrants = string.Empty;
        if (!TryGetCanonicalLocalPath(catalogPath, out var catalog) ||
            !TryGetCanonicalLocalPath(grantsPath, out var grants))
            return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(catalog, grants, comparison))
            return false;
        canonicalCatalog = catalog;
        canonicalGrants = grants;
        return true;
    }

    private static bool TryGetCanonicalLocalPath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32_768 || !Path.IsPathFullyQualified(path))
            return false;
        try
        {
            var canonical = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(canonical, path, comparison) || string.IsNullOrEmpty(Path.GetFileName(canonical)) ||
                (OperatingSystem.IsWindows() && (canonical.StartsWith(@"\\", StringComparison.Ordinal) ||
                                                  canonical.StartsWith("//", StringComparison.Ordinal))) ||
                (!OperatingSystem.IsWindows() && canonical.StartsWith("//", StringComparison.Ordinal)))
                return false;
            if (OperatingSystem.IsWindows())
            {
                var drive = Path.GetPathRoot(canonical);
                if (drive is null || new DriveInfo(drive).DriveType != DriveType.Fixed)
                    return false;
            }
            var parent = Path.GetDirectoryName(canonical);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                return false;
            HttpClientGrantStore.EnsureNoReparseDirectoryChain(parent, allowFinalMissing: false);
            fullPath = canonical;
            return true;
        }
        catch (Exception exception) when (IsExpectedFailure(exception)) { return false; }
    }

    private static bool IsExpectedFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            InvalidOperationException or SecurityException or JsonException or FormatException or CryptographicException;
}
