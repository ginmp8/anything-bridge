using System.Text.Json;

namespace AnythingBridge;

/// <summary>Local operator catalog administration; no command creates a client grant.</summary>
internal static class ScopedIntegrationCatalogCommands
{
    internal const string Usage = "gateway-catalog <init|list|register-gh|register-dotnet|register-dotnet-version|register-git|register-git-metadata|enable|disable|remove> ...";
    private const string Help =
        "Usage:\n" +
        "  anything gateway-catalog init <absolute-catalog-file> --confirm\n" +
        "  anything gateway-catalog list <absolute-catalog-file>\n" +
        "  anything gateway-catalog register-gh <absolute-catalog-file> <id> <absolute-gh-path> <sha256> <account> <owner> <repository> --confirm\n" +
        "  anything gateway-catalog register-dotnet <absolute-catalog-file> <id> <standard-dotnet-sha256> --confirm\n" +
        "  anything gateway-catalog register-dotnet-version <absolute-catalog-file> <id> <standard-dotnet-sha256> --confirm\n" +
        "  anything gateway-catalog register-git <absolute-catalog-file> <id> <absolute-schema-registry-file> <schema-id> <absolute-repository-root> --confirm\n" +
        "  anything gateway-catalog register-git-metadata <absolute-catalog-file> <id> <standard-git-sha256> <absolute-repository-root> --confirm\n" +
        "  anything gateway-catalog enable <absolute-catalog-file> <id> --confirm\n" +
        "  anything gateway-catalog disable <absolute-catalog-file> <id> --confirm\n" +
        "  anything gateway-catalog remove <absolute-catalog-file> <id> --confirm\n" +
        "Registration starts disabled. Catalog changes never create a client grant.";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        if (args is ["gateway-catalog", "--help"] or ["gateway-catalog", "-h"])
        {
            await output.WriteLineAsync(Help);
            return 0;
        }

        if (args.Length < 3 || !Path.IsPathFullyQualified(args[2]))
        {
            await error.WriteLineAsync(Help);
            return 2;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        try
        {
            if (args is ["gateway-catalog", "init", var initializeFile, "--confirm"])
            {
                if (!await ScopedIntegrationCatalog.InitializeAsync(initializeFile, token))
                    return await DeniedAsync(error);
                return 0;
            }

            if (args is ["gateway-catalog", "list", var listFile])
            {
                var catalog = await ScopedIntegrationCatalog.ReadAsync(listFile, token);
                if (catalog is null)
                    return await DeniedAsync(error);
                await output.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    authority = "inventory-only",
                    integrations = catalog.Select(Describe).ToArray()
                }, JsonOptions));
                return 0;
            }

            if (args is ["gateway-catalog", "register-gh", var ghFile, var ghId, var ghPath, var ghHash,
                    var account, var owner, var repository, "--confirm"])
            {
                // Only the known fixed gh adapter is registered. This is
                // fingerprint validation, not a command execution or grant.
                if (!ValidDigest(ghHash) || !Path.IsPathFullyQualified(ghPath) ||
                    !GitHubRepositoryScope.TryCreate(account, "profile").IsValid ||
                    !GitHubRepositoryScope.TryCreate(owner, repository).IsValid)
                    return await InvalidAsync(error);
                var pin = GhExecutableIdentity.TryCreate(await GhDiscovery.InspectAsync(ghPath, token)).Value;
                if (pin is null || !string.Equals(pin.Sha256, ghHash, StringComparison.OrdinalIgnoreCase))
                    return await DeniedAsync(error);
                var entry = await ScopedIntegrationCatalog.RegisterAsync(ghFile, ghId,
                    "github_repository_metadata", pin.ExecutablePath, pin.Sha256, account, owner, repository, token);
                if (entry is null)
                    return await DeniedAsync(error);
                await output.WriteLineAsync(JsonSerializer.Serialize(Describe(entry), JsonOptions));
                return 0;
            }

            if (args is ["gateway-catalog", "register-dotnet", var sdkFile, var sdkId, var sdkHash, "--confirm"])
            {
                if (!ValidDigest(sdkHash))
                    return await InvalidAsync(error);
                // No caller-provided .NET executable or project/build args.
                var standardHost = DotnetSdkHostPin.DefaultHost();
                if (standardHost is null ||
                    await DotnetSdkHostPin.TryCreateAsync(standardHost, sdkHash, token) is not { } pin)
                    return await DeniedAsync(error);
                var entry = await ScopedIntegrationCatalog.RegisterAsync(sdkFile, sdkId,
                    "dotnet_sdk_inventory", pin.ExecutablePath, pin.Sha256, null, null, null, token);
                if (entry is null)
                    return await DeniedAsync(error);
                await output.WriteLineAsync(JsonSerializer.Serialize(Describe(entry), JsonOptions));
                return 0;
            }

            if (args is ["gateway-catalog", "register-dotnet-version", var versionFile, var versionId, var versionHash, "--confirm"])
            {
                if (!ValidDigest(versionHash)) return await InvalidAsync(error);
                var standardHost = DotnetSdkHostPin.DefaultHost();
                if (standardHost is null || !DotnetSdkHostPin.IsTrustedResolutionDirectory(Path.GetDirectoryName(standardHost)) ||
                    await DotnetSdkHostPin.TryCreateAsync(standardHost, versionHash, token) is not { } pin)
                    return await DeniedAsync(error);
                var entry = await ScopedIntegrationCatalog.RegisterAsync(versionFile, versionId,
                    ScopedIntegrationCatalog.DotnetSdkVersionKind, pin.ExecutablePath, pin.Sha256, null, null, null, token);
                if (entry is null) return await DeniedAsync(error);
                await output.WriteLineAsync(JsonSerializer.Serialize(Describe(entry), JsonOptions));
                return 0;
            }

            if (args is ["gateway-catalog", "register-git", var gitFile, var gitId,
                    var schemaRegistryPath, var schemaId, var repositoryRoot, "--confirm"])
            {
                if (!Path.IsPathFullyQualified(schemaRegistryPath))
                    return await InvalidAsync(error);
                var record = await CommandSchemaRegistry.InspectAsync(schemaRegistryPath, schemaId);
                if (!GeneratedMcpContract.TryCreateReviewedSchema("git", record, out var contract) || contract is null)
                    return await InvalidAsync(error);
                var entry = await ScopedIntegrationCatalog.RegisterGitAsync(
                    gitFile, gitId, repositoryRoot, contract, token);
                if (entry is null)
                    return await DeniedAsync(error);
                await output.WriteLineAsync(JsonSerializer.Serialize(Describe(entry), JsonOptions));
                return 0;
            }

            if (args is ["gateway-catalog", "register-git-metadata", var metadataFile, var metadataId,
                    var metadataHash, var metadataRepository, "--confirm"])
            {
                if (!ValidDigest(metadataHash) || !Path.IsPathFullyQualified(metadataRepository))
                    return await InvalidAsync(error);
                var entry = await ScopedIntegrationCatalog.RegisterGitMetadataAsync(
                    metadataFile, metadataId, metadataRepository, metadataHash, token);
                if (entry is null) return await DeniedAsync(error);
                await output.WriteLineAsync(JsonSerializer.Serialize(Describe(entry), JsonOptions));
                return 0;
            }

            if (args is ["gateway-catalog", "enable" or "disable", var toggleFile, var toggleId, "--confirm"])
            {
                if (!await ScopedIntegrationCatalog.SetEnabledAsync(toggleFile, toggleId, args[1] == "enable", token))
                    return await DeniedAsync(error);
                return 0;
            }

            if (args is ["gateway-catalog", "remove", var removeFile, var removeId, "--confirm"])
            {
                if (!await ScopedIntegrationCatalog.RemoveAsync(removeFile, removeId, token))
                    return await DeniedAsync(error);
                return 0;
            }

            return await InvalidAsync(error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          JsonException or ArgumentException or InvalidOperationException or
                                          NotSupportedException or System.Security.SecurityException or OperationCanceledException)
        {
            return await DeniedAsync(error);
        }
    }

    private static bool ValidDigest(string digest) => digest.Length == 64 && digest.All(Uri.IsHexDigit);

    // Separate display representation, never treated as import or grant input.
    private static object Describe(ScopedIntegration entry) => entry.Kind == ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind
        ? new
        {
            entry.Id, generation = entry.Generation.ToString("N"), entry.Kind, entry.Enabled,
            entry.ExecutablePath, entry.Sha256, entry.RepositoryRoot, entry.SchemaId, entry.SchemaSha256,
            entry.ScopeFingerprint, authority = "inventory-only"
        }
        : entry.Kind == ScopedIntegrationCatalog.GitRecentFirstParentMetadataKind
        ? new { entry.Id, generation = entry.Generation.ToString("N"), entry.Kind, entry.Enabled,
            entry.ExecutablePath, entry.Sha256, entry.RepositoryRoot, entry.ScopeFingerprint, authority = "inventory-only" }
        : new
        {
            entry.Id, generation = entry.Generation.ToString("N"), entry.Kind, entry.Enabled,
            entry.ExecutablePath, entry.Sha256, entry.Account, entry.Owner, entry.Repository,
            entry.ScopeFingerprint, authority = "inventory-only"
        };

    private static async Task<int> InvalidAsync(TextWriter error)
    {
        await error.WriteLineAsync(Help);
        return 2;
    }

    private static async Task<int> DeniedAsync(TextWriter error)
    {
        await error.WriteLineAsync("Catalog operation denied or failed. Existing state is not automatically repaired.");
        return 1;
    }
}
