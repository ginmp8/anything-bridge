using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AnythingBridge;

/// <summary>
/// Opt-in stdio exposure for exactly one operator-selected generated integration.
/// No global ToolCollection is installed; the SDK handlers perform live scope checks.
/// </summary>
internal static class GeneratedMcpStdio
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// Accepts only a canonical generated CLI and explicit, canonical local catalog
    /// and grants paths. This does not read credentials or fall back to legacy auth.
    /// </summary>
    internal static bool IsValidConfiguration(
        string cli,
        string integrationId,
        string catalogPath,
        string grantsPath)
    {
        if (!GeneratedMcpContract.TryCreate(cli, out var contract) ||
            contract is null ||
            !ScopedIntegrationGrants.IsIntegrationId(integrationId))
            return false;

        return KindName(contract.Kind) is not null &&
               TryGetDistinctLocalPaths(catalogPath, grantsPath, out _, out _);
    }

    /// <summary>
    /// Runs the generated tool over MCP stdio using a copied token digest only.
    /// The raw bearer token must be read and cleared by the CLI launcher before
    /// calling this method; this server never reads environment credentials.
    /// </summary>
    internal static async Task RunAsync(
        GeneratedMcpContract contract,
        string integrationId,
        string catalogPath,
        string grantsPath,
        byte[] digest,
        IScopedIntegrationDispatcher dispatcher,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);

        if (contract is null ||
            !GeneratedMcpContract.TryCreate(contract.Cli, out var canonicalContract) ||
            canonicalContract is null ||
            canonicalContract.Kind != contract.Kind ||
            !StringComparer.Ordinal.Equals(canonicalContract.ToolName, contract.ToolName) ||
            !ScopedIntegrationGrants.IsIntegrationId(integrationId) ||
            !TryGetDistinctLocalPaths(catalogPath, grantsPath, out var canonicalCatalogPath, out var canonicalGrantsPath) ||
            digest is not { Length: 32 })
        {
            throw new ArgumentException("Generated stdio configuration is invalid.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        // The caller retains and clears its own digest. The transport handlers close
        // over this private copy, which is cleared after server shutdown/disposal.
        var ownedDigest = (byte[])digest.Clone();
        try
        {
            var policy = new ScopedIntegrationPolicy(
                canonicalCatalogPath, canonicalGrantsPath, TimeProvider.System);
            var backendActive = 0;
            var options = new McpServerOptions
            {
                ServerInfo = new Implementation
                {
                    Name = "Anything Bridge generated integration",
                    Version = "0.1.0"
                }
            };

            // Do not set ToolCollection. Dynamic handlers are the only source of
            // tool visibility and dispatch, so authorization is refreshed per request.
            options.Handlers.ListToolsHandler = async (_, requestCancellation) =>
            {
                requestCancellation.ThrowIfCancellationRequested();
                try
                {
                    var selected = await policy.AuthorizeAsync(
                        ownedDigest, integrationId, requestCancellation);
                    requestCancellation.ThrowIfCancellationRequested();

                    if (!MatchesSelectedScope(selected, canonicalContract, integrationId))
                        return new ListToolsResult();

                    return new ListToolsResult
                    {
                        Tools = new List<Tool> { canonicalContract.CreateTool() }
                    };
                }
                catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Do not disclose catalog, grant, path, or parser details over stdio.
                    return new ListToolsResult();
                }
            };

            options.Handlers.CallToolHandler = async (request, requestCancellation) =>
            {
                requestCancellation.ThrowIfCancellationRequested();

                var parameters = request.Params;
                if (parameters is null ||
                    !StringComparer.Ordinal.Equals(parameters.Name, canonicalContract.ToolName) ||
                    parameters.Arguments is { Count: > 0 })
                    return Denied();

                // This is a zero-wait gate. Concurrent calls are rejected, never queued.
                if (Interlocked.CompareExchange(ref backendActive, 1, 0) != 0)
                    return Denied();

                try
                {
                    var selected = await policy.AuthorizeAsync(
                        ownedDigest, integrationId, requestCancellation);
                    if (!MatchesSelectedScope(selected, canonicalContract, integrationId))
                        return Denied();

                    // Reload both catalog and grants immediately before dispatch. The
                    // dispatcher receives only the exact reauthorized typed descriptor.
                    var current = await policy.ReauthorizeAsync(
                        ownedDigest, selected!, requestCancellation);
                    if (!MatchesSelectedScope(current, canonicalContract, integrationId))
                        return Denied();

                    requestCancellation.ThrowIfCancellationRequested();
                    var result = await dispatcher.DispatchAsync(current!, requestCancellation);
                    requestCancellation.ThrowIfCancellationRequested();

                    if (result is null || result.IsError is true)
                        return Denied();

                    return canonicalContract.Kind == GeneratedMcpKind.GitHubRepositoryMetadata
                        ? WrapGitHubSuccess(result)
                        : result;
                }
                catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Never forward exception text, process stderr, or local paths.
                    return Denied();
                }
                finally
                {
                    Volatile.Write(ref backendActive, 0);
                }
            };

            // Enforce the raw LF-delimited frame limit before the SDK parses JSON-RPC.
            await using var boundedInput = new BoundedMcpStdioInputStream(Console.OpenStandardInput());
            await using var server = McpServer.Create(
                new StreamServerTransport(boundedInput, Console.OpenStandardOutput(), "generated-mcp-stdio"), options);
            await server.RunAsync(cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ownedDigest);
        }
    }

    private static bool MatchesSelectedScope(
        ScopedIntegration? integration,
        GeneratedMcpContract contract,
        string integrationId)
    {
        var expectedKind = KindName(contract.Kind);
        return integration is { Enabled: true } &&
               expectedKind is not null &&
               StringComparer.Ordinal.Equals(integration.Id, integrationId) &&
               StringComparer.Ordinal.Equals(integration.Kind, expectedKind);
    }

    private static string? KindName(GeneratedMcpKind kind) => kind switch
    {
        GeneratedMcpKind.GitHubRepositoryMetadata =>
            ScopedIntegrationCatalog.GitHubRepositoryMetadataKind,
        GeneratedMcpKind.DotnetSdkInventory =>
            ScopedIntegrationCatalog.DotnetSdkInventoryKind,
        GeneratedMcpKind.DotnetSdkVersion =>
            ScopedIntegrationCatalog.DotnetSdkVersionKind,
        GeneratedMcpKind.GitRecentFirstParentCommits =>
            ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind,
        GeneratedMcpKind.GitRecentFirstParentMetadata =>
            ScopedIntegrationCatalog.GitRecentFirstParentMetadataKind,
        _ => null
    };

    private static CallToolResult WrapGitHubSuccess(CallToolResult result)
    {
        if (result.StructuredContent is not JsonElement metadata ||
            metadata.ValueKind != JsonValueKind.Object)
            return Denied();

        var envelope = JsonSerializer.SerializeToElement(
            new GitHubResult(GeneratedMcpContract.SchemaVersion, metadata), JsonOptions);

        return new CallToolResult
        {
            StructuredContent = envelope,
            Content = [new TextContentBlock { Text = envelope.GetRawText() }]
        };
    }

    private static CallToolResult Denied() =>
        new()
        {
            IsError = true,
            Content = [new TextContentBlock { Text = GeneratedMcpContract.DeniedMessage }]
        };

    private static bool TryGetDistinctLocalPaths(
        string? catalogPath,
        string? grantsPath,
        out string canonicalCatalog,
        out string canonicalGrants)
    {
        canonicalCatalog = string.Empty;
        canonicalGrants = string.Empty;
        if (!TryGetCanonicalLocalPath(catalogPath, out var catalog) ||
            !TryGetCanonicalLocalPath(grantsPath, out var grants))
            return false;

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(catalog, grants, comparison))
            return false;

        canonicalCatalog = catalog;
        canonicalGrants = grants;
        return true;
    }

    private static bool TryGetCanonicalLocalPath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) ||
            path.Length > 32_768 ||
            !Path.IsPathFullyQualified(path))
            return false;

        try
        {
            var canonical = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            if (!string.Equals(canonical, path, comparison) ||
                string.IsNullOrEmpty(Path.GetFileName(canonical)) ||
                (OperatingSystem.IsWindows() &&
                 (canonical.StartsWith(@"\\", StringComparison.Ordinal) ||
                  canonical.StartsWith("//", StringComparison.Ordinal))) ||
                (!OperatingSystem.IsWindows() &&
                 canonical.StartsWith("//", StringComparison.Ordinal)))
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

            HttpClientGrantStore.EnsureNoReparseDirectoryChain(
                parent, allowFinalMissing: false);

            // Existing catalog/grants readers also reject a reparse-point file.
            if (File.Exists(canonical) &&
                (File.GetAttributes(canonical) & FileAttributes.ReparsePoint) != 0)
                return false;

            fullPath = canonical;
            return true;
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            return false;
        }
    }

    private static bool IsExpectedFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or
            ArgumentException or NotSupportedException or InvalidOperationException or
            JsonException or FormatException or CryptographicException;

    private sealed record GitHubResult(int Version, JsonElement Metadata);
}
