using System.Text.Json;
using System.Security.Cryptography;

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

    internal const string Usage = "plan <github_repository_metadata|dotnet_sdk_inventory|dotnet_sdk_version|git_recent_first_parent_commits|git_recent_first_parent_metadata> <absolute-scoped-catalog-file> | auto <capability> <absolute-scoped-catalog-file> [<absolute-reviewed-openapi-contract-file> | --openapi-contract <absolute-file>] [--mcp-reference <absolute-file>] [--command-schema-registry <absolute-file> --schema-id <id>] [--notification-manifest <absolute-file>]";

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
            await output.WriteLineAsync("Usage: anything auto <capability> <absolute-scoped-catalog-file> [<absolute-reviewed-openapi-contract-file> | --openapi-contract <absolute-file>] [--mcp-reference <absolute-file>] [--command-schema-registry <absolute-file> --schema-id <id>] [--notification-manifest <absolute-file>]");
            return 0;
        }

        if (args.Length >= 3 && args[0] == "auto" && Path.IsPathFullyQualified(args[2]) &&
            TryReadSourceOptions(args, out var reviewedOpenApiPath, out var mcpPath,
                out var commandSchemaRegistryPath, out var schemaId, out var notificationPath))
        {
            var autoResult = await CreateAutoCoreAsync(args[1], args[2], reviewedOpenApiPath, mcpPath,
                commandSchemaRegistryPath, schemaId, notificationPath, cancellationToken);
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
        => await CreateAutoAsync(capability, catalogPath, reviewedOpenApiContractPath, null, null, cancellationToken);

    internal static async Task<CapabilityPlan> CreateAutoAsync(string capability, string catalogPath,
        CancellationToken cancellationToken = default)
        => await CreateAutoCoreAsync(capability, catalogPath, null, null, null, null, null, cancellationToken);

    internal static async Task<CapabilityPlan> CreateAutoAsync(string capability, string catalogPath,
        string reviewedOpenApiContractPath, string? mcpReferencePath, string? notificationManifestPath,
        CancellationToken cancellationToken = default)
        => await CreateAutoAsync(capability, catalogPath, reviewedOpenApiContractPath, mcpReferencePath,
            null, null, notificationManifestPath, cancellationToken);

    internal static async Task<CapabilityPlan> CreateAutoAsync(string capability, string catalogPath,
        string reviewedOpenApiContractPath, string? mcpReferencePath, string? commandSchemaRegistryPath,
        string? schemaId, string? notificationManifestPath, CancellationToken cancellationToken = default)
        => await CreateAutoCoreAsync(capability, catalogPath, reviewedOpenApiContractPath, mcpReferencePath,
            commandSchemaRegistryPath, schemaId, notificationManifestPath, cancellationToken);

    private static async Task<CapabilityPlan> CreateAutoCoreAsync(string capability, string catalogPath,
        string? reviewedOpenApiContractPath, string? mcpReferencePath, string? commandSchemaRegistryPath,
        string? schemaId, string? notificationManifestPath, CancellationToken cancellationToken)
    {
        // The mandatory catalog is the first authority boundary even for capabilities
        // that are not supported by the current fixed runtime catalog kinds.
        var observedCatalog = await ReadCatalogOrNullAsync(catalogPath, cancellationToken);
        if (observedCatalog is null)
            return Refuse(capability, ["explicit_client_grant", "explicit_operator_consent"],
                "catalog_invalid_or_unavailable", "The explicitly supplied reviewed catalog is missing, stale, malformed, or unavailable.");

        const string openApiPrefix = "openapi_";
        var isOpenApiCapability = capability.StartsWith(openApiPrefix, StringComparison.Ordinal) &&
                                  ReviewedOpenApiContractStore.IsValidOperationId(capability[openApiPrefix.Length..]);
        OpenApiReviewedContract? suppliedOpenApiContract = null;
        if (isOpenApiCapability && reviewedOpenApiContractPath is not null)
        {
            suppliedOpenApiContract = await ReviewedOpenApiContractStore.ReadCurrentAsync(
                reviewedOpenApiContractPath, cancellationToken);
            if (suppliedOpenApiContract is null)
                return Refuse(capability, ["explicit_client_grant", "explicit_operator_consent"],
                    "reviewed_contract_invalid_or_stale", "The explicitly supplied reviewed OpenAPI contract is missing, stale, malformed, or unavailable.");
            if (!StringComparer.Ordinal.Equals(suppliedOpenApiContract.ToolName, capability))
                return Refuse(capability, ["explicit_client_grant", "explicit_operator_consent"],
                    "absent", "No exact operation exists in the explicitly supplied reviewed OpenAPI contract.");
        }

        // Validate every explicitly supplied source that addresses this capability before selecting
        // a higher-priority candidate, so bad lower-priority state cannot be silently ignored.
        ReviewedReferenceSnapshot? suppliedReference = null;
        if (mcpReferencePath is not null)
        {
            suppliedReference = await ReadMcpReferenceAsync(mcpReferencePath, cancellationToken);
            if (suppliedReference is null)
                return Refuse(capability, ["independent_mcp_permission_grant", "explicit_operator_consent"], "mcp_reference_invalid_or_stale",
                    "The explicitly supplied MCP reference inventory is missing, malformed, or unavailable.");
        }
        GeneratedMcpContract? suppliedGitSchema = null;
        if ((commandSchemaRegistryPath is null) != (schemaId is null))
            return Refuse(capability, ["explicit_operator_consent"], "command_schema_source_invalid",
                "The command-schema registry and schema ID must be supplied together.");
        if (commandSchemaRegistryPath is not null)
        {
            if (!Path.IsPathFullyQualified(commandSchemaRegistryPath) || !CommandSchemaRegistry.IsValidId(schemaId!))
                return Refuse(capability, ["explicit_operator_consent"], "command_schema_source_invalid",
                    "The explicit command-schema source is invalid.");
            CommandSchemaRegistryRecord record;
            try { record = await CommandSchemaRegistry.InspectAsync(commandSchemaRegistryPath, schemaId!); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                                              ArgumentException or InvalidOperationException or NotSupportedException or
                                              System.Security.SecurityException or TimeoutException)
            {
                return Refuse(capability, ["explicit_operator_consent"], "command_schema_source_invalid",
                    "The explicitly supplied reviewed command-schema record is missing, malformed, or unavailable.");
            }
            if (!GeneratedMcpContract.TryCreateReviewedSchema("git", record, out suppliedGitSchema) ||
                suppliedGitSchema?.SchemaSha256 is null)
                return Refuse(capability, ["explicit_operator_consent"], "command_schema_unsupported",
                    "The explicitly supplied reviewed command schema is not supported by the fixed Git commits adapter.");
            var pin = await GitExecutablePin.TryCreateDefaultHostAsync(record.Schema.Executable.Sha256, cancellationToken);
            if (pin is null || !StringComparer.Ordinal.Equals(pin.ExecutablePath, record.Schema.Executable.ExecutablePath))
                return Refuse(capability, ["explicit_operator_consent"], "command_schema_stale_pin",
                    "The reviewed command schema Git host pin is missing or stale.");
            if (!StringComparer.Ordinal.Equals(capability, ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind))
                return Refuse(capability, ["explicit_operator_consent"], "command_schema_capability_mismatch",
                    "The explicitly supplied Git command schema does not match this capability.");
        }
        var notificationMatches = notificationManifestPath is not null &&
                                  (capability is "notification_get_server_information" or "notification_get_capabilities");
        var notificationState = notificationMatches
            ? await ReadNotificationAsync(notificationManifestPath!, cancellationToken)
            : "absent";
        if (notificationState == "invalid")
            return Refuse(capability, ["explicit_operator_consent"], "notification_manifest_invalid_or_stale",
                "The explicitly supplied notification manifest is malformed, revoked, unavailable, or its fixed backend pin is stale.");

        // Preserve registry precedence: only a definite absence can move to the reviewed OpenAPI source.
        CapabilityPlan? absentRegistryPlan = null;
        if (TryMap(capability, out _, out _))
        {
            var registry = await CreateFromCatalogAsync(capability, () => Task.FromResult<IReadOnlyList<ScopedIntegration>?>(observedCatalog), cancellationToken);
            if (registry.Diagnostics.FirstOrDefault()?.Code != "absent")
            {
                if (suppliedGitSchema is not null && registry.Selection is not null &&
                    !GitCatalogMatchesSchema(observedCatalog, capability, suppliedGitSchema))
                    return Refuse(capability, ["explicit_client_grant", "explicit_operator_consent"],
                        "command_schema_catalog_mismatch",
                        "The current catalog entry does not match the explicitly supplied reviewed command schema.");
                return registry;
            }
            absentRegistryPlan = registry;
        }

        if (suppliedReference is not null)
        {
            if (StringComparer.Ordinal.Equals(suppliedReference.Manifest.Review.ToolName, capability))
            {
                if (!McpReferenceImport.IsEligibleForReviewedRuntime(suppliedReference.Manifest))
                    return Refuse(capability, ["independent_mcp_permission_grant", "explicit_operator_consent"],
                        "inventory_only_unsupported", "The exact v1 MCP reference is inventory-only metadata; the reviewed proxy requires a strict v2 manifest.");

                return new CapabilityPlan(1, capability, "candidate",
                    new CapabilityPlanSelection("reviewed_mcp_reference", suppliedReference.ManifestSha256,
                        "reviewed_mcp_reference", "reviewed_mcp_reference_proxy", "exact_current_v2_manifest_contract_match"),
                    ["independent_mcp_permission_grant", "explicit_operator_consent"],
                    [new("grant_not_checked", "The independent owner-private per-client MCP grant was not checked; no credential was requested or read."),
                     new("consent_required", "Explicit operator consent and the independent client grant are required before separate dispatch."),
                     new("remote_metadata_not_checked", "Planning validated only the local v2 manifest; it did not contact the endpoint or establish current remote metadata."),
                     new("runtime_revalidation_required", "The separate runtime dispatch revalidates the endpoint identity and tool schema against the pinned manifest.")],
                    "not_started");
            }
        }

        if (suppliedGitSchema is not null)
        {
            return new CapabilityPlan(1, capability, "candidate",
                new CapabilityPlanSelection("reviewed_command_schema:" + schemaId, suppliedGitSchema.SchemaSha256!,
                    "reviewed_command_schema", "git_recent_first_parent_commits",
                    "exact_current_reviewed_git_rev_list_schema"),
                ["explicit_client_grant", "explicit_operator_consent"],
                [new("operator_review_required", "Review the repository scope, registration, enable state, exact client grant, and explicit consent separately before dispatch."),
                 new("grant_not_checked", "No current client grant was checked or established."),
                 new("read_only_plan", "Planning validated the explicit reviewed schema and local Git host pin without accessing a repository or executing Git.")],
                "not_started");
        }

        if (notificationState == "valid")
        {
            return new CapabilityPlan(1, capability, "candidate",
                new CapabilityPlanSelection("reviewed_notification_manifest", "1", "notification_read_only",
                    "notification_gdbus", "exact_active_manifest_and_current_gdbus_pin"),
                ["explicit_operator_consent"],
                [new("consent_required", "Explicit operator consent is required before a separate notification read."),
                 new("read_only_plan", "Planning checked the local manifest and fixed executable fingerprint; it did not access the session bus.")],
                "not_started");
        }

        if (isOpenApiCapability)
        {
            if (reviewedOpenApiContractPath is null)
                return Refuse(capability, ["explicit_client_grant", "explicit_operator_consent"],
                    "openapi_source_missing", "No reviewed OpenAPI contract source was supplied for this capability.");
            var contract = suppliedOpenApiContract!;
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
            "No explicitly supplied reviewed executable source supports this exact capability.");
    }

    private static bool GitCatalogMatchesSchema(IReadOnlyList<ScopedIntegration> catalog, string capability,
        GeneratedMcpContract schema)
    {
        var matching = catalog.Where(item => StringComparer.Ordinal.Equals(item.Kind, capability)).ToArray();
        return matching.Length == 1 && schema.ReviewedSchema is { } reviewed &&
               StringComparer.Ordinal.Equals(matching[0].SchemaId, reviewed.Id) &&
               StringComparer.Ordinal.Equals(matching[0].SchemaSha256, schema.SchemaSha256) &&
               StringComparer.Ordinal.Equals(matching[0].ExecutablePath, reviewed.Schema.Executable.ExecutablePath) &&
               StringComparer.Ordinal.Equals(matching[0].Sha256, reviewed.Schema.Executable.Sha256);
    }

    private static bool TryReadSourceOptions(string[] args, out string? reviewedOpenApiPath, out string? mcpPath,
        out string? commandSchemaRegistryPath, out string? schemaId, out string? notificationPath)
    {
        reviewedOpenApiPath = null;
        mcpPath = null;
        commandSchemaRegistryPath = null;
        schemaId = null;
        notificationPath = null;
        var index = 3;
        if (index < args.Length && !args[index].StartsWith("--", StringComparison.Ordinal))
        {
            if (!Path.IsPathFullyQualified(args[index])) return false;
            reviewedOpenApiPath = args[index++];
        }
        for (; index < args.Length;)
        {
            if (index + 1 >= args.Length) return false;
            if (args[index] == "--openapi-contract" && reviewedOpenApiPath is null && Path.IsPathFullyQualified(args[index + 1]))
                reviewedOpenApiPath = args[index + 1];
            else if (args[index] == "--mcp-reference" && mcpPath is null && Path.IsPathFullyQualified(args[index + 1]))
                mcpPath = args[index + 1];
            else if (args[index] == "--notification-manifest" && notificationPath is null && Path.IsPathFullyQualified(args[index + 1]))
                notificationPath = args[index + 1];
            else if (args[index] == "--command-schema-registry" && commandSchemaRegistryPath is null &&
                     Path.IsPathFullyQualified(args[index + 1])) commandSchemaRegistryPath = args[index + 1];
            else if (args[index] == "--schema-id" && schemaId is null && CommandSchemaRegistry.IsValidId(args[index + 1]))
                schemaId = args[index + 1];
            else return false;
            index += 2;
        }
        return (commandSchemaRegistryPath is null) == (schemaId is null);
    }

    private sealed record ReviewedReferenceSnapshot(McpReferenceManifest Manifest, string ManifestSha256);

    private static async Task<ReviewedReferenceSnapshot?> ReadMcpReferenceAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (!OpenApiLocalFiles.TryGetCanonicalPath(path, mustExist: true, out var canonical)) return null;
            var bytes = await OpenApiLocalFiles.ReadBoundedAsync(canonical, McpReferenceImport.MaximumManifestBytes, cancellationToken);
            return McpReferenceImport.TryParseManifest(bytes, out var manifest) && manifest is not null
                ? new ReviewedReferenceSnapshot(manifest, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant())
                : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (OpenApiLocalFiles.IsExpectedFailure(exception) || exception is JsonException) { return null; }
    }

    private static async Task<string> ReadNotificationAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (!OperatingSystem.IsLinux()) return "invalid";
            var manifest = await NotificationAdapterManifestStore.ReadAsync(path);
            if (manifest.Status != "active") return "invalid";
            var current = await NotificationAdapter.FingerprintExecutableAsync(NotificationAdapterManifestStore.BackendPath, cancellationToken);
            return current is not null && StringComparer.Ordinal.Equals(current, manifest.BackendSha256) ? "valid" : "invalid";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or
                                          InvalidOperationException or NotSupportedException or System.Security.SecurityException or NotificationAdapterException)
        { return "invalid"; }
    }

    internal static async Task<CapabilityPlan> CreateAsync(string capability, string catalogPath,
        CancellationToken cancellationToken = default)
        => await CreateFromCatalogAsync(capability, () => ReadCatalogOrNullAsync(catalogPath, cancellationToken),
            cancellationToken);

    private static async Task<CapabilityPlan> CreateFromCatalogAsync(string capability,
        Func<Task<IReadOnlyList<ScopedIntegration>?>> readCatalog, CancellationToken cancellationToken)
    {
        var required = new[] { "explicit_client_grant", "explicit_operator_consent" };
        if (!TryMap(capability, out var kind, out var cli))
            return Refuse(capability, required, "no_backend", "No reviewed runtime adapter supports this exact capability.");

        if (!GeneratedMcpContract.TryCreate(cli, out var contract) || contract is null)
            return Refuse(capability, required, "no_backend", "The reviewed MCP adapter is unavailable in this runtime.");

        var catalog = await readCatalog();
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
            case ScopedIntegrationCatalog.DotnetSdkVersionKind:
                return DotnetSdkHostPin.IsTrustedResolutionDirectory(Path.GetDirectoryName(entry.ExecutablePath)) &&
                    await DotnetSdkHostPin.TryCreateAsync(entry.ExecutablePath, entry.Sha256, cancellationToken) is not null;
            case ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind:
            {
                var current = await GitExecutablePin.TryCreateDefaultHostAsync(entry.Sha256, cancellationToken);
                return current is not null && StringComparer.Ordinal.Equals(current.ExecutablePath, entry.ExecutablePath);
            }
            case ScopedIntegrationCatalog.GitRecentFirstParentMetadataKind:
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
            ScopedIntegrationCatalog.DotnetSdkVersionKind => (ScopedIntegrationCatalog.DotnetSdkVersionKind, "dotnet-version"),
            ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind => (ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, "git"),
            ScopedIntegrationCatalog.GitRecentFirstParentMetadataKind => (ScopedIntegrationCatalog.GitRecentFirstParentMetadataKind, "git-metadata"),
            _ => (string.Empty, string.Empty)
        };
        return kind.Length != 0;
    }

    private static CapabilityPlan Refuse(string capability, IReadOnlyList<string> required,
        string code, string message) => new(1, capability, "refused", null, required,
        [new(code, message), new("execution_not_started", "No backend or integration was launched.")], "not_started");
}
