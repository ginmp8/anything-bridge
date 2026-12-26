using System.Text.Json;

namespace AnythingBridge;

internal sealed record CapabilityPlanSelection(string IntegrationId, string Generation, string Kind,
    string Adapter, string Reason);

internal sealed record CapabilityPlanDiagnostic(string Code, string Message);

internal sealed record CapabilityPlan(int Version, string Capability, string Decision,
    CapabilityPlanSelection? Selection, IReadOnlyList<string> Required,
    IReadOnlyList<CapabilityPlanDiagnostic> Diagnostics, string Execution);

/// <summary>Read-only selector over the existing reviewed scoped catalog and fixed runtime adapters.</summary>
internal static class CapabilityPlanner
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    internal const string Usage = "plan <github_repository_metadata|dotnet_sdk_inventory|git_recent_first_parent_commits> <absolute-scoped-catalog-file> | auto <capability> <absolute-scoped-catalog-file> <absolute-reviewed-openapi-contract-file>";

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (args is ["plan", "--help"] or ["plan", "-h"])
        {
            await output.WriteLineAsync("Usage: anything " + Usage);
            return 0;
        }

        if (args is ["auto", "--help"] or ["auto", "-h"])
        {
            await output.WriteLineAsync("Usage: anything auto <capability> <absolute-scoped-catalog-file> <absolute-reviewed-openapi-contract-file>");
            return 0;
        }

        if (args is ["auto", var autoCapability, var autoCatalogPath, var contractPath] &&
            Path.IsPathFullyQualified(autoCatalogPath) && Path.IsPathFullyQualified(contractPath))
        {
            var autoResult = await CreateAutoAsync(autoCapability, autoCatalogPath, contractPath, cancellationToken);
            await output.WriteLineAsync(JsonSerializer.Serialize(autoResult, JsonOptions));
            return 0;
        }

        if (args is not ["plan", var capability, var catalogPath] || !Path.IsPathFullyQualified(catalogPath))
        {
            await error.WriteLineAsync("Usage: anything " + Usage);
            return 2;
        }

        var result = await CreateAsync(capability, catalogPath, cancellationToken);
        await output.WriteLineAsync(JsonSerializer.Serialize(result, JsonOptions));
        return 0;
    }

    internal static async Task<CapabilityPlan> CreateAutoAsync(string capability, string catalogPath,
        string reviewedOpenApiContractPath, CancellationToken cancellationToken = default)
    {
        // Preserve registry precedence: only a definite absence can move to the reviewed OpenAPI source.
        CapabilityPlan? absentRegistryPlan = null;
        if (TryMap(capability, out _, out _))
        {
            var registry = await CreateAsync(capability, catalogPath, cancellationToken);
            if (registry.Diagnostics.FirstOrDefault()?.Code != "absent") return registry;
            absentRegistryPlan = registry;
        }

        const string prefix = "openapi_";
        if (capability.StartsWith(prefix, StringComparison.Ordinal) &&
            ReviewedOpenApiContractStore.IsValidOperationId(capability[prefix.Length..]))
        {
            // A reviewed API candidate is never promoted when the explicitly supplied registry is invalid.
            if (await ReadCatalogOrNullAsync(catalogPath, cancellationToken) is null)
                return Refuse(capability, ["explicit_client_grant", "explicit_operator_consent"],
                    "catalog_invalid_or_unavailable", "The explicitly supplied reviewed catalog is missing, stale, malformed, or unavailable.");
            var contract = await ReviewedOpenApiContractStore.ReadCurrentAsync(reviewedOpenApiContractPath, cancellationToken);
            if (contract is null)
                return Refuse(capability, ["explicit_client_grant", "explicit_operator_consent"],
                    "reviewed_contract_invalid_or_stale", "The explicitly supplied reviewed OpenAPI contract is missing, stale, malformed, or unavailable.");
            if (!StringComparer.Ordinal.Equals(contract.ToolName, capability))
                return Refuse(capability, ["explicit_client_grant", "explicit_operator_consent"],
                    "absent", "No exact operation exists in the explicitly supplied reviewed OpenAPI contract.");
            return new CapabilityPlan(1, capability, "candidate",
                new CapabilityPlanSelection(ReviewedOpenApiContractStore.Digest(contract),
                    contract.SpecSha256, "reviewed_openapi_get", "reviewed_openapi_api",
                    "unique_current_reviewed_openapi_contract_match"),
                ["explicit_client_grant", "explicit_operator_consent"],
                [new("grant_not_checked", "An exact active grant was not checked and no credential was requested or read."),
                 new("consent_required", "Explicit operator consent and the existing exact OpenAPI grant are required before a separate call."),
                 new("read_only_plan", "Planning revalidated only the explicitly supplied reviewed contract and its source pin.")],
                "not_started");
        }

        if (absentRegistryPlan is not null) return absentRegistryPlan;

        return Refuse(capability, ["explicit_client_grant", "explicit_operator_consent"], "no_backend",
            "No reviewed registry or supported reviewed OpenAPI adapter supports this exact capability.");
    }

    internal static async Task<CapabilityPlan> CreateAsync(string capability, string catalogPath,
        CancellationToken cancellationToken = default)
    {
        var required = new[] { "explicit_client_grant", "explicit_operator_consent" };
        if (!TryMap(capability, out var kind, out var cli))
            return Refuse(capability, required, "no_backend", "No reviewed runtime adapter supports this exact capability.");

        if (!GeneratedMcpContract.TryCreate(cli, out var contract) || contract is null)
            return Refuse(capability, required, "no_backend", "The reviewed MCP adapter is unavailable in this runtime.");

        var catalog = await ReadCatalogOrNullAsync(catalogPath, cancellationToken);

        if (catalog is null)
            return Refuse(capability, required, "catalog_invalid_or_unavailable",
                "The explicitly supplied reviewed catalog is missing, stale, malformed, or unavailable.");

        var matching = catalog.Where(item => StringComparer.Ordinal.Equals(item.Kind, kind)).ToArray();
        if (matching.Length == 0)
            return Refuse(capability, required, "absent", "No exact capability entry exists in the reviewed catalog.");
        if (matching.Length > 1)
            return Refuse(capability, required, "ambiguous", "Multiple exact capability entries exist; selection requires operator review.");

        var entry = matching[0];
        if (!entry.Enabled)
            return Refuse(capability, required, "denied_disabled", "The exact catalog entry is disabled.");

        cancellationToken.ThrowIfCancellationRequested();
        if (!await PinIsCurrentAsync(entry, cancellationToken))
            return Refuse(capability, required, "stale_pin", "The reviewed executable pin is missing or no longer matches.");

        return new CapabilityPlan(1, capability, "candidate", new CapabilityPlanSelection(
            entry.Id, entry.Generation.ToString("N"), entry.Kind, "generated_mcp", "unique_enabled_exact_catalog_match"),
            required,
            [new("grant_not_checked", "A client grant cannot be established without that client's credential; no credential was requested or read."),
             new("consent_required", "Explicit operator consent and an exact client grant are required before any separate runtime launch."),
             new("read_only_plan", "Planning inspected only the supplied catalog and pinned executable identity.")],
            "not_started");
    }

    private static async Task<IReadOnlyList<ScopedIntegration>?> ReadCatalogOrNullAsync(string catalogPath,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ScopedIntegrationCatalog.ReadAsync(catalogPath, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                                          ArgumentException or NotSupportedException or InvalidOperationException or
                                          System.Security.SecurityException)
        {
            return null;
        }
    }

    private static async Task<bool> PinIsCurrentAsync(ScopedIntegration entry, CancellationToken cancellationToken)
    {
        switch (entry.Kind)
        {
            case ScopedIntegrationCatalog.GitHubRepositoryMetadataKind:
            {
                var current = GhExecutableIdentity.TryCreate(await GhDiscovery.InspectAsync(entry.ExecutablePath, cancellationToken));
                var reviewed = GhExecutableIdentity.TryCreate(new Integration("gh", entry.ExecutablePath, entry.Sha256));
                return current.IsValid && reviewed.IsValid && reviewed.Value!.Matches(current.Value);
            }
            case ScopedIntegrationCatalog.DotnetSdkInventoryKind:
                return await DotnetSdkHostPin.TryCreateAsync(entry.ExecutablePath, entry.Sha256, cancellationToken) is not null;
            case ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind:
            {
                var current = await GitExecutablePin.TryCreateDefaultHostAsync(entry.Sha256, cancellationToken);
                return current is not null && StringComparer.Ordinal.Equals(current.ExecutablePath, entry.ExecutablePath);
            }
            default:
                return false;
        }
    }

    private static bool TryMap(string capability, out string kind, out string cli)
    {
        (kind, cli) = capability switch
        {
            ScopedIntegrationCatalog.GitHubRepositoryMetadataKind => (ScopedIntegrationCatalog.GitHubRepositoryMetadataKind, "gh"),
            ScopedIntegrationCatalog.DotnetSdkInventoryKind => (ScopedIntegrationCatalog.DotnetSdkInventoryKind, "dotnet"),
            ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind => (ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, "git"),
            _ => (string.Empty, string.Empty)
        };
        return kind.Length != 0;
    }

    private static CapabilityPlan Refuse(string capability, IReadOnlyList<string> required,
        string code, string message) => new(1, capability, "refused", null, required,
        [new(code, message), new("execution_not_started", "No backend or integration was launched.")], "not_started");
}
