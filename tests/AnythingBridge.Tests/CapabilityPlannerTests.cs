using System.Security.Cryptography;
using System.Text.Json;
using AnythingBridge;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class CapabilityPlannerTests
{
    private const string Kind = "github_repository_metadata";

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        var root = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "capability-planner-" + Guid.NewGuid().ToString("N"))));

        var absentPath = Path.Combine(root, "absent.json");
        await ScopedIntegrationCatalog.InitializeAsync(absentPath);
        var absent = await CapabilityPlanner.CreateAsync(Kind, absentPath);
        check(absent.Decision == "refused" && absent.Selection is null &&
              absent.Diagnostics[0].Code == "absent" && absent.Execution == "not_started",
            "planner refuses an absent exact capability without inventing catalog inventory");

        var disabledPath = Path.Combine(root, "disabled.json");
        var disabled = await CreateCatalogAsync(root, disabledPath, "disabled", "disabled-gh", enable: false);
        check(disabled.Decision == "refused" && disabled.Diagnostics[0].Code == "denied_disabled" &&
              disabled.Selection is null,
            "disabled exact catalog integration is denied with no fallback");

        var reusablePath = Path.Combine(root, "reusable.json");
        var reusable = await CreateCatalogAsync(root, reusablePath, "reusable", "reviewed-gh", enable: true);
        var reusableAgain = await CapabilityPlanner.CreateAsync(Kind, reusablePath);
        var reusableSelection = reusable.Selection;
        check(reusable.Decision == "candidate" && reusableSelection is not null &&
              reusableSelection.IntegrationId == "reviewed-gh" &&
              reusableSelection.Reason == "unique_enabled_exact_catalog_match" &&
              JsonSerializer.Serialize(reusable) == JsonSerializer.Serialize(reusableAgain) &&
              reusable.Required.SequenceEqual(["explicit_client_grant", "explicit_operator_consent"]) &&
              reusable.Diagnostics.Any(item => item.Code == "grant_not_checked") &&
              reusable.Execution == "not_started",
            "unique reviewed current integration produces a stable candidate while preserving explicit grant and consent gates");

        var ambiguousPath = Path.Combine(root, "ambiguous.json");
        await ScopedIntegrationCatalog.InitializeAsync(ambiguousPath);
        var ambiguousExecutable = await CreateExecutableAsync(root, "ambiguous-gh");
        var ambiguousHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(ambiguousExecutable)));
        foreach (var id in new[] { "ambiguous-a", "ambiguous-b" })
        {
            await ScopedIntegrationCatalog.RegisterAsync(ambiguousPath, id, Kind, ambiguousExecutable,
                ambiguousHash, "fixture-account", "fixture-owner", "fixture-repository");
            await ScopedIntegrationCatalog.SetEnabledAsync(ambiguousPath, id, true);
        }
        var ambiguous = await CapabilityPlanner.CreateAsync(Kind, ambiguousPath);
        check(ambiguous.Decision == "refused" && ambiguous.Diagnostics[0].Code == "ambiguous" &&
              ambiguous.Selection is null,
            "multiple enabled exact matches refuse deterministic guessing");

        var stalePath = Path.Combine(root, "stale.json");
        var staleExecutable = await CreateExecutableAsync(root, "stale-gh");
        var staleHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(staleExecutable)));
        await ScopedIntegrationCatalog.InitializeAsync(stalePath);
        await ScopedIntegrationCatalog.RegisterAsync(stalePath, "stale-gh", Kind, staleExecutable,
            staleHash, "fixture-account", "fixture-owner", "fixture-repository");
        await ScopedIntegrationCatalog.SetEnabledAsync(stalePath, "stale-gh", true);
        await File.AppendAllTextAsync(staleExecutable, " changed after review");
        var stale = await CapabilityPlanner.CreateAsync(Kind, stalePath);
        check(stale.Decision == "refused" && stale.Diagnostics[0].Code == "stale_pin" &&
              stale.Selection is null,
            "changed executable pin is refused as stale without launching the executable");

        var unsupported = await CapabilityPlanner.CreateAsync("shell_command", absentPath);
        check(unsupported.Decision == "refused" && unsupported.Diagnostics[0].Code == "no_backend" &&
              unsupported.Selection is null && unsupported.Execution == "not_started",
            "unsupported capability reports no backend and never falls back to a command");

        var invalidPath = Path.Combine(root, "invalid.json");
        await File.WriteAllTextAsync(invalidPath, "{\"version\":1,\"integrations\":[{}]}");
        var invalid = await CapabilityPlanner.CreateAsync(Kind, invalidPath);
        check(invalid.Decision == "refused" && invalid.Diagnostics[0].Code == "catalog_invalid_or_unavailable",
            "strict existing catalog validator rejects malformed candidate inventory");

        var outputA = new StringWriter();
        var outputB = new StringWriter();
        check(await BridgeCommand.RunAsync(["plan", Kind, reusablePath], outputA, TextWriter.Null) == 0 &&
              await BridgeCommand.RunAsync(["plan", Kind, reusablePath], outputB, TextWriter.Null) == 0 &&
              outputA.ToString() == outputB.ToString() && JsonDocument.Parse(outputA.ToString()).RootElement
                  .GetProperty("execution").GetString() == "not_started",
            "CLI emits byte-stable JSON for unchanged explicit inputs");

        var specPath = Path.Combine(root, "auto-openapi-spec.json");
        var contractPath = Path.Combine(root, "auto-openapi-contract.json");
        await File.WriteAllTextAsync(specPath, ReviewedOpenApiTests.ValidSpec());
        var reviewExit = await BridgeCommand.RunAsync(
            ["openapi", "review", specPath, "readItem", "http://127.0.0.1:43129/api", "id,label", contractPath, "--confirm"],
            TextReader.Null, false, TextWriter.Null, TextWriter.Null);
        var auto = await CapabilityPlanner.CreateAutoAsync("openapi_readItem", absentPath, contractPath);
        check(reviewExit == 0 && auto.Decision == "candidate" && auto.Selection is { Kind: "reviewed_openapi_get", Adapter: "reviewed_openapi_api", Reason: "unique_current_reviewed_openapi_contract_match" } &&
              auto.Required.SequenceEqual(["explicit_client_grant", "explicit_operator_consent"]) &&
              auto.Diagnostics.Any(item => item.Code == "grant_not_checked") && auto.Execution == "not_started",
            "auto reuses the exact current reviewed OpenAPI contract without checking grants or dispatching the API");

        var invalidRegistryAuto = await CapabilityPlanner.CreateAutoAsync("openapi_readItem", invalidPath, contractPath);
        var missingRegistryAuto = await CapabilityPlanner.CreateAutoAsync("openapi_readItem", Path.Combine(root, "missing-auto-catalog.json"), contractPath);
        check(invalidRegistryAuto.Decision == "refused" && invalidRegistryAuto.Diagnostics[0].Code == "catalog_invalid_or_unavailable" &&
              missingRegistryAuto.Decision == "refused" && missingRegistryAuto.Diagnostics[0].Code == "catalog_invalid_or_unavailable" &&
              invalidRegistryAuto.Selection is null && missingRegistryAuto.Selection is null,
            "auto refuses reviewed API fallback if explicitly supplied registry is malformed or missing");

        var registryFirst = await CapabilityPlanner.CreateAutoAsync(Kind, reusablePath, contractPath);
        check(registryFirst.Selection?.IntegrationId == "reviewed-gh" && registryFirst.Selection.Adapter == "generated_mcp",
            "auto deterministically prefers an existing approved registry integration over other sources");

        var catalogOnlyOutput = new StringWriter();
        var explicitContractOutput = new StringWriter();
        var missingOpenApiOutput = new StringWriter();
        check(await BridgeCommand.RunAsync(["auto", Kind, reusablePath], catalogOnlyOutput, TextWriter.Null) == 0 &&
              JsonDocument.Parse(catalogOnlyOutput.ToString()).RootElement.GetProperty("selection")
                  .GetProperty("integrationId").GetString() == "reviewed-gh" &&
              await BridgeCommand.RunAsync(["auto", "openapi_readItem", absentPath, "--openapi-contract", contractPath],
                  explicitContractOutput, TextWriter.Null) == 0 &&
              JsonDocument.Parse(explicitContractOutput.ToString()).RootElement.GetProperty("decision").GetString() == "candidate" &&
              await BridgeCommand.RunAsync(["auto", "openapi_missing", absentPath], missingOpenApiOutput, TextWriter.Null) == 0 &&
              JsonDocument.Parse(missingOpenApiOutput.ToString()).RootElement.GetProperty("diagnostics")[0]
                  .GetProperty("code").GetString() == "openapi_source_missing",
            "catalog-only and explicit OpenAPI flag forms plan correctly, with a specific missing-source refusal");
        check(await CapabilityPlanner.RunAsync(["auto", Kind, reusablePath, "--openapi-contract"],
                  TextWriter.Null, TextWriter.Null) == 2 &&
              await CapabilityPlanner.RunAsync(["auto", Kind, reusablePath, "--openapi-contract", "relative.json"],
                  TextWriter.Null, TextWriter.Null) == 2 &&
              await CapabilityPlanner.RunAsync(["auto", Kind, reusablePath, "--openapi-contract", contractPath,
                  "--openapi-contract", contractPath], TextWriter.Null, TextWriter.Null) == 2 &&
              await CapabilityPlanner.RunAsync(["auto", Kind, reusablePath, contractPath, "--openapi-contract", contractPath],
                  TextWriter.Null, TextWriter.Null) == 2,
            "auto rejects malformed, relative, duplicate, and mixed positional/flag OpenAPI source forms");

        if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/git"))
        {
            var gitPath = "/usr/bin/git";
            var gitHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(gitPath))).ToLowerInvariant();
            var capture = new CommandSchemaCapture(1, "help", "offline-captured-help",
                new CommandExecutableIdentity(gitPath, gitHash), DateTimeOffset.UtcNow.ToString("O"),
                ["rev-list", "-h"], ["rev-list"], "Usage: git rev-list <revision>\n", null);
            check(CommandSchemaInventory.TryCreate([capture], [], out var reviewedSchema, out _) &&
                  reviewedSchema is not null, "offline Git help creates a valid inventory schema");
            var commandSchemaPath = Path.Combine(root, "command-schemas.json");
            await CommandSchemaRegistry.RegisterAsync(commandSchemaPath, "git-rev-list", reviewedSchema!);
            var schemaPlan = await CapabilityPlanner.CreateAutoAsync(
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, absentPath, contractPath,
                null, commandSchemaPath, "git-rev-list", null);
            check(schemaPlan.Decision == "candidate" && schemaPlan.Selection is
                    { Kind: "reviewed_command_schema", Adapter: "git_recent_first_parent_commits", Generation: var schemaGeneration } &&
                  schemaGeneration == Convert.ToHexString(
                      SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(CommandSchemaInventory.ToJson(reviewedSchema!))))
                      .ToLowerInvariant() &&
                  schemaPlan.Required.SequenceEqual(["explicit_client_grant", "explicit_operator_consent"]) &&
                  schemaPlan.Diagnostics.Any(item => item.Code == "operator_review_required") &&
                  schemaPlan.Diagnostics.Any(item => item.Code == "grant_not_checked") && schemaPlan.Execution == "not_started" &&
                  !JsonSerializer.Serialize(schemaPlan).Contains(gitPath, StringComparison.Ordinal),
                "exact current reviewed Git rev-list schema yields a redacted inert review candidate with no grant claim");
            var schemaDigest = SuppliedSchemaDigest(reviewedSchema!);
            var gitCatalogPath = Path.Combine(root, "git-schema-catalog.json");
            await WriteGitCatalogFixtureAsync(gitCatalogPath, gitPath, gitHash, "git-rev-list", schemaDigest);
            var matchingGitCatalog = await CapabilityPlanner.CreateAutoAsync(
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, gitCatalogPath, contractPath,
                null, commandSchemaPath, "git-rev-list", null);
            var wrongIdCatalog = Path.Combine(root, "git-schema-wrong-id.json");
            await WriteGitCatalogFixtureAsync(wrongIdCatalog, gitPath, gitHash, "other-reviewed-id", schemaDigest);
            var wrongIdPlan = await CapabilityPlanner.CreateAutoAsync(
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, wrongIdCatalog, contractPath,
                null, commandSchemaPath, "git-rev-list", null);
            var wrongDigestCatalog = Path.Combine(root, "git-schema-wrong-digest.json");
            await WriteGitCatalogFixtureAsync(wrongDigestCatalog, gitPath, gitHash, "git-rev-list", new string('0', 64));
            var wrongDigestPlan = await CapabilityPlanner.CreateAutoAsync(
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, wrongDigestCatalog, contractPath,
                null, commandSchemaPath, "git-rev-list", null);
            var catalogOnlyGit = await CapabilityPlanner.CreateAutoAsync(
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, gitCatalogPath);
            check(matchingGitCatalog.Decision == "candidate" && matchingGitCatalog.Selection is { Kind: ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, Adapter: "generated_mcp" } &&
                  wrongIdPlan.Decision == "refused" && wrongIdPlan.Diagnostics[0].Code == "command_schema_catalog_mismatch" &&
                  wrongDigestPlan.Decision == "refused" && wrongDigestPlan.Diagnostics[0].Code == "command_schema_catalog_mismatch" &&
                  wrongIdPlan.Selection is null && wrongDigestPlan.Selection is null &&
                  wrongIdPlan.Execution == "not_started" && wrongDigestPlan.Execution == "not_started" &&
                  catalogOnlyGit.Decision == "candidate" && catalogOnlyGit.Selection is { Kind: ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, Adapter: "generated_mcp" },
                "explicit Git schema must match the unique current catalog schema ID and digest; matching and catalog-only plans retain catalog priority");
            var disabledGitPath = Path.Combine(root, "git-schema-disabled.json");
            await WriteGitCatalogFixtureAsync(disabledGitPath, gitPath, gitHash, "other-reviewed-id", schemaDigest, enabled: false);
            var disabledGit = await CapabilityPlanner.CreateAutoAsync(
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, disabledGitPath, contractPath,
                null, commandSchemaPath, "git-rev-list", null);
            var staleGitPath = Path.Combine(root, "git-schema-stale.json");
            await WriteGitCatalogFixtureAsync(staleGitPath, gitPath, new string('0', 64), "git-rev-list", schemaDigest);
            var staleGit = await CapabilityPlanner.CreateAutoAsync(
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, staleGitPath, contractPath,
                null, commandSchemaPath, "git-rev-list", null);
            var ambiguousGitPath = Path.Combine(root, "git-schema-ambiguous.json");
            await WriteGitCatalogFixtureAsync(ambiguousGitPath, gitPath, gitHash, "git-rev-list", schemaDigest, count: 2);
            var ambiguousGit = await CapabilityPlanner.CreateAutoAsync(
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, ambiguousGitPath, contractPath,
                null, commandSchemaPath, "git-rev-list", null);
            check(disabledGit.Diagnostics[0].Code == "denied_disabled" && disabledGit.Selection is null &&
                  staleGit.Diagnostics[0].Code == "stale_pin" && staleGit.Selection is null &&
                  ambiguousGit.Diagnostics[0].Code == "ambiguous" && ambiguousGit.Selection is null &&
                  new[] { disabledGit, staleGit, ambiguousGit }.All(p => p.Decision == "refused" && p.Execution == "not_started"),
                "explicit valid schema cannot override disabled, stale, or ambiguous Git catalog entries");
            var missingId = await CapabilityPlanner.CreateAutoAsync(
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, absentPath, contractPath,
                null, commandSchemaPath, "missing-schema", null);
            var mismatched = await CapabilityPlanner.CreateAutoAsync("openapi_readItem", absentPath, contractPath,
                null, commandSchemaPath, "git-rev-list", null);
            var unsupportedSchema = reviewedSchema! with
            {
                Commands = [reviewedSchema!.Commands[0] with { CommandPath = ["status"] }],
                Provenance = [reviewedSchema!.Provenance[0] with { CommandPath = ["status"], Arguments = ["status", "-h"] }]
            };
            var unsupportedRegistry = Path.Combine(root, "unsupported-command-schemas.json");
            await CommandSchemaRegistry.RegisterAsync(unsupportedRegistry, "git-status", unsupportedSchema);
            var unsupportedPlan = await CapabilityPlanner.CreateAutoAsync(
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, absentPath, contractPath,
                null, unsupportedRegistry, "git-status", null);
            check(missingId.Decision == "refused" && missingId.Diagnostics[0].Code == "command_schema_source_invalid" &&
                  mismatched.Decision == "refused" && mismatched.Diagnostics[0].Code == "command_schema_capability_mismatch" &&
                  unsupportedPlan.Decision == "refused" && unsupportedPlan.Diagnostics[0].Code == "command_schema_unsupported",
                "missing, nonmatching, and unsupported explicit command schemas fail closed");
            var malformedSchemaRegistry = Path.Combine(root, "malformed-command-schemas.json");
            await File.WriteAllTextAsync(malformedSchemaRegistry, "{}");
            var malformedSchemaPlan = await CapabilityPlanner.CreateAutoAsync(
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, absentPath, contractPath,
                null, malformedSchemaRegistry, "git-rev-list", null);
            check(malformedSchemaPlan.Decision == "refused" &&
                  malformedSchemaPlan.Diagnostics[0].Code == "command_schema_source_invalid",
                "malformed explicitly supplied command-schema registry fails closed");
            var staleSchemaRegistry = Path.Combine(root, "stale-command-schemas.json");
            await CommandSchemaRegistry.RegisterAsync(staleSchemaRegistry, "git-rev-list",
                reviewedSchema! with { Executable = new CommandExecutableIdentity(gitPath, new string('0', 64)) });
            var staleSchemaPlan = await CapabilityPlanner.CreateAutoAsync(
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, absentPath, contractPath,
                null, staleSchemaRegistry, "git-rev-list", null);
            check(staleSchemaPlan.Decision == "refused" && staleSchemaPlan.Diagnostics[0].Code == "command_schema_stale_pin",
                "reviewed Git schema with a drifted executable digest fails closed");
            var positiveOutput = new StringWriter();
            var repeatedOutput = new StringWriter();
            var positiveArgs = new[] { "auto", ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind,
                absentPath, contractPath, "--command-schema-registry", commandSchemaPath, "--schema-id", "git-rev-list" };
            check(await BridgeCommand.RunAsync(positiveArgs, positiveOutput, TextWriter.Null) == 0 &&
                  await BridgeCommand.RunAsync(positiveArgs, repeatedOutput, TextWriter.Null) == 0 &&
                  positiveOutput.ToString() == repeatedOutput.ToString() &&
                  positiveOutput.ToString().Contains("reviewed_command_schema", StringComparison.Ordinal) &&
                  positiveOutput.ToString().Contains("explicit_client_grant", StringComparison.Ordinal) &&
                  positiveOutput.ToString().Contains("not_started", StringComparison.Ordinal),
                "production auto command routes the exact registry pair to a deterministic inert candidate");
            var schemaCli = new StringWriter();
            check(await CapabilityPlanner.RunAsync(["auto", ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind,
                      absentPath, contractPath, "--command-schema-registry", commandSchemaPath], schemaCli, TextWriter.Null) == 2 &&
                  await CapabilityPlanner.RunAsync(["auto", ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind,
                      absentPath, contractPath, "--schema-id", "git-rev-list"], TextWriter.Null, TextWriter.Null) == 2 &&
                  await CapabilityPlanner.RunAsync(["auto", ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind,
                      absentPath, contractPath, "--schema-id", "git-rev-list", "--schema-id", "git-rev-list"],
                      TextWriter.Null, TextWriter.Null) == 2 &&
                  await CapabilityPlanner.RunAsync(["auto", ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind,
                      absentPath, contractPath, "--unknown-source", commandSchemaPath], TextWriter.Null, TextWriter.Null) == 2,
                "auto requires the schema pair together and rejects repeated and unknown source options");
        }
        var disabledAuto = await CapabilityPlanner.CreateAutoAsync(Kind, disabledPath, contractPath);
        check(disabledAuto.Decision == "refused" && disabledAuto.Diagnostics[0].Code == "denied_disabled" &&
              disabledAuto.Selection is null,
            "auto does not fall through from a disabled exact registry entry");

        var openApiMissing = await CapabilityPlanner.CreateAutoAsync("openapi_missing", absentPath, contractPath);
        var openApiUnsupported = await CapabilityPlanner.CreateAutoAsync("shell_command", absentPath, contractPath);
        var crossSource = await CapabilityPlanner.CreateAutoAsync("reference_tool", absentPath, contractPath);
        check(openApiMissing.Decision == "refused" && openApiMissing.Diagnostics[0].Code == "absent" &&
              openApiUnsupported.Decision == "refused" && openApiUnsupported.Diagnostics[0].Code == "no_backend" &&
              crossSource.Decision == "refused" && crossSource.Diagnostics[0].Code == "no_backend",
            "auto refuses absent operations, unsupported commands, and OpenAPI contracts crossed to another capability");

        var autoOutput = new StringWriter();
        var autoHelp = new StringWriter();
        check(await BridgeCommand.RunAsync(["auto", "--help"], autoOutput, TextWriter.Null) == 0 &&
              autoOutput.ToString().Contains("--openapi-contract", StringComparison.Ordinal) &&
              await BridgeCommand.RunAsync(["auto", "openapi_readItem", absentPath, contractPath], autoHelp, TextWriter.Null) == 0 &&
              autoHelp.ToString().Contains("not_started", StringComparison.Ordinal),
            "auto help exposes the optional source and the legacy positional invocation remains read-only");

        await File.AppendAllTextAsync(specPath, " ");
        var staleOpenApi = await CapabilityPlanner.CreateAutoAsync("openapi_readItem", absentPath, contractPath);
        check(staleOpenApi.Decision == "refused" && staleOpenApi.Diagnostics[0].Code == "reviewed_contract_invalid_or_stale" &&
              staleOpenApi.Selection is null && staleOpenApi.Execution == "not_started",
            "auto refuses an OpenAPI contract whose reviewed source pin is stale");
        var staleOpenApiFlagOutput = new StringWriter();
        check(await BridgeCommand.RunAsync(["auto", "openapi_readItem", absentPath, "--openapi-contract", contractPath],
                  staleOpenApiFlagOutput, TextWriter.Null) == 0 &&
              JsonDocument.Parse(staleOpenApiFlagOutput.ToString()).RootElement.GetProperty("diagnostics")[0]
                  .GetProperty("code").GetString() == "reviewed_contract_invalid_or_stale",
            "explicit OpenAPI flag preserves stale reviewed-source refusal");

        var mcpPath = Path.Combine(root, "reference.json");
        const string digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var review = new McpReferenceReview("inventory-only", "http://127.0.0.1:43129/mcp", "fixture-server", "1.0",
            "reference_tool", true, false, digest, digest, digest,
            new McpReferenceShape([], []), new McpReferenceShape([new("value", "string")], []), false);
        await File.WriteAllTextAsync(mcpPath, JsonSerializer.Serialize(new McpReferenceManifest(1, review),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var inventoryOnly = await CapabilityPlanner.CreateAutoAsync("reference_tool", absentPath, contractPath, mcpPath, null);
        check(inventoryOnly.Decision == "refused" && inventoryOnly.Selection is null &&
              inventoryOnly.Diagnostics[0].Code == "inventory_only_unsupported" &&
              inventoryOnly.Required.Contains("independent_mcp_permission_grant") &&
              !JsonSerializer.Serialize(inventoryOnly).Contains("127.0.0.1", StringComparison.Ordinal),
            "exact imported MCP metadata is inventory-only, safely redacted, and cannot become executable authority");
        var inputDefinition = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{},\"required\":[],\"additionalProperties\":false}").RootElement.Clone();
        var outputDefinition = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"string\"}},\"required\":[],\"additionalProperties\":false}").RootElement.Clone();
        var inputShape = new McpReferenceShape([], []);
        var outputShape = new McpReferenceShape([new("value", "string")], []);
        var v2Review = new McpReferenceReview("inventory-only", "http://127.0.0.1:43129/mcp", "fixture-server", "1.0",
            "reference_tool", true, false, McpReferenceImport.HashSchemaPair(inputDefinition, outputDefinition),
            McpReferenceImport.HashSchema(inputDefinition), McpReferenceImport.HashSchema(outputDefinition),
            inputShape, outputShape, false) { InputSchemaDefinition = inputDefinition, OutputSchemaDefinition = outputDefinition };
        var matchingOpenApiMcp = v2Review with { ToolName = "openapi_readItem" };
        await File.WriteAllTextAsync(mcpPath, JsonSerializer.Serialize(new McpReferenceManifest(2, matchingOpenApiMcp),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var missingExplicitContract = await CapabilityPlanner.CreateAutoAsync("openapi_readItem", absentPath,
            Path.Combine(root, "missing-contract.json"), mcpPath, null);
        await File.AppendAllTextAsync(specPath, " ");
        var staleExplicitContract = await CapabilityPlanner.CreateAutoAsync("openapi_readItem", absentPath, contractPath, mcpPath, null);
        await File.WriteAllTextAsync(specPath, ReviewedOpenApiTests.ValidSpec());
        var refreshedReviewExit = await BridgeCommand.RunAsync(
            ["openapi", "review", specPath, "readItem", "http://127.0.0.1:43129/api", "id,label", contractPath, "--confirm"],
            TextReader.Null, false, TextWriter.Null, TextWriter.Null);
        var mismatchedMcpPath = Path.Combine(root, "mismatched-reference.json");
        await File.WriteAllTextAsync(mismatchedMcpPath, JsonSerializer.Serialize(
            new McpReferenceManifest(2, matchingOpenApiMcp with { ToolName = "openapi_otherOperation" }),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var mismatchContractPath = Path.Combine(root, "mismatched-openapi-contract.json");
        var mismatchReviewExit = await BridgeCommand.RunAsync(
            ["openapi", "review", specPath, "readItem", "http://127.0.0.1:43129/api", "id,label", mismatchContractPath, "--confirm"],
            TextReader.Null, false, TextWriter.Null, TextWriter.Null);
        var mismatchedExplicitContract = await CapabilityPlanner.CreateAutoAsync("openapi_otherOperation", absentPath,
            mismatchContractPath, mismatchedMcpPath, null);
        var validExplicitContract = await CapabilityPlanner.CreateAutoAsync("openapi_readItem", absentPath, contractPath, mcpPath, null);
        var omittedContractOutput = new StringWriter();
        var omittedContractExit = await BridgeCommand.RunAsync(
            ["auto", "openapi_readItem", absentPath, "--mcp-reference", mcpPath],
            omittedContractOutput, TextWriter.Null);
        using var omittedContractJson = JsonDocument.Parse(omittedContractOutput.ToString());
        var legacyUnrelatedContract = await CapabilityPlanner.CreateAutoAsync(Kind, absentPath, contractPath);
        check(missingExplicitContract.Decision == "refused" &&
              missingExplicitContract.Diagnostics[0].Code == "reviewed_contract_invalid_or_stale",
            "missing relevant explicit OpenAPI contract refuses ahead of same-name MCP");
        check(staleExplicitContract.Decision == "refused" &&
              staleExplicitContract.Diagnostics[0].Code == "reviewed_contract_invalid_or_stale",
            "stale relevant explicit OpenAPI contract refuses ahead of same-name MCP");
        check(refreshedReviewExit == 0 && mismatchReviewExit == 0 && mismatchedExplicitContract.Decision == "refused" &&
              mismatchedExplicitContract.Diagnostics[0].Code == "absent",
            "mismatched relevant explicit OpenAPI contract refuses ahead of same-name MCP");
        check(validExplicitContract.Selection?.Adapter == "reviewed_mcp_reference_proxy" &&
              omittedContractExit == 0 && omittedContractJson.RootElement.GetProperty("selection")
                  .GetProperty("adapter").GetString() == "reviewed_mcp_reference_proxy" &&
              legacyUnrelatedContract.Diagnostics[0].Code == "absent",
            "valid contract preserves MCP precedence and omitted or unrelated legacy contract inputs remain compatible");
        await File.WriteAllTextAsync(mcpPath, JsonSerializer.Serialize(new McpReferenceManifest(2, v2Review),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var v2Plan = await CapabilityPlanner.CreateAutoAsync("reference_tool", absentPath, contractPath, mcpPath, null);
        check(v2Plan.Decision == "candidate" && v2Plan.Selection is { Kind: "reviewed_mcp_reference", Adapter: "reviewed_mcp_reference_proxy" } &&
              v2Plan.Selection.Generation == Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(mcpPath))).ToLowerInvariant() &&
              v2Plan.Required.SequenceEqual(["independent_mcp_permission_grant", "explicit_operator_consent"]) &&
              v2Plan.Diagnostics.Any(item => item.Code == "grant_not_checked") &&
              v2Plan.Diagnostics.Any(item => item.Code == "consent_required") && v2Plan.Execution == "not_started" &&
              !JsonSerializer.Serialize(v2Plan).Contains("127.0.0.1", StringComparison.Ordinal),
            "exact strict v2 MCP reference produces a redacted inert candidate with separate grant and consent gates");
        var v2OutputA = new StringWriter();
        var v2OutputB = new StringWriter();
        check(await BridgeCommand.RunAsync(["auto", "reference_tool", absentPath, contractPath, "--mcp-reference", mcpPath], v2OutputA, TextWriter.Null) == 0 &&
              await BridgeCommand.RunAsync(["auto", "reference_tool", absentPath, contractPath, "--mcp-reference", mcpPath], v2OutputB, TextWriter.Null) == 0 &&
              v2OutputA.ToString() == v2OutputB.ToString() &&
              JsonDocument.Parse(v2OutputA.ToString()).RootElement.GetProperty("execution").GetString() == "not_started",
            "actual auto CLI produces byte-stable v2 plans from inert local fixtures without dispatch");
        var differentEndpoint = v2Review with { Uri = "http://127.0.0.1:43130/mcp" };
        await File.WriteAllTextAsync(mcpPath, JsonSerializer.Serialize(new McpReferenceManifest(2, differentEndpoint),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var distinctV2 = await CapabilityPlanner.CreateAutoAsync("reference_tool", absentPath, contractPath, mcpPath, null);
        check(distinctV2.Decision == "candidate" && distinctV2.Selection is not null &&
              distinctV2.Selection.Generation != v2Plan.Selection!.Generation &&
              distinctV2.Selection.Generation == Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(mcpPath))).ToLowerInvariant(),
            "identical schemas at distinct reviewed endpoints have distinct exact manifest generations");
        var invalidV2Review = v2Review with { SchemaSha256 = new string('0', 64) };
        await File.WriteAllTextAsync(mcpPath, JsonSerializer.Serialize(new McpReferenceManifest(2, invalidV2Review),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var invalidV2 = await CapabilityPlanner.CreateAutoAsync("reference_tool", absentPath, contractPath, mcpPath, null);
        check(invalidV2.Decision == "refused" && invalidV2.Selection is null && invalidV2.Diagnostics[0].Code == "mcp_reference_invalid_or_stale",
            "strict v2 schema digest drift refuses instead of producing a planner candidate");
        var catalogMatchingReview = v2Review with { ToolName = Kind };
        await File.WriteAllTextAsync(mcpPath, JsonSerializer.Serialize(new McpReferenceManifest(2, catalogMatchingReview),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var preferredV2 = await CapabilityPlanner.CreateAutoAsync(Kind, reusablePath, contractPath, mcpPath, null);
        check(preferredV2.Decision == "candidate" && preferredV2.Selection?.IntegrationId == "reviewed-gh",
            "enabled exact approved registry wins over an exact eligible v2 reference");
        var blockedV2 = await CapabilityPlanner.CreateAutoAsync(Kind, disabledPath, contractPath, mcpPath, null);
        check(blockedV2.Decision == "refused" && blockedV2.Diagnostics[0].Code == "denied_disabled" &&
              blockedV2.Selection is null,
            "a disabled exact catalog refusal remains final ahead of an exact eligible MCP reference");
        var staleAuto = await CapabilityPlanner.CreateAutoAsync(Kind, stalePath, contractPath, mcpPath, null);
        var ambiguousAuto = await CapabilityPlanner.CreateAutoAsync(Kind, ambiguousPath, contractPath, mcpPath, null);
        check(staleAuto.Decision == "refused" && staleAuto.Diagnostics[0].Code == "stale_pin" && staleAuto.Selection is null &&
              ambiguousAuto.Decision == "refused" && ambiguousAuto.Diagnostics[0].Code == "ambiguous" && ambiguousAuto.Selection is null,
            "stale and ambiguous exact catalog refusals remain final ahead of eligible MCP fallback");
        var blockedInventory = await CapabilityPlanner.CreateAutoAsync("reference_tool", invalidPath, contractPath, mcpPath, null);
        check(blockedInventory.Decision == "refused" && blockedInventory.Selection is null &&
              blockedInventory.Diagnostics[0].Code == "catalog_invalid_or_unavailable",
            "malformed mandatory scoped catalog blocks fallback to reference inventory");
        await File.WriteAllTextAsync(mcpPath, "{}");
        var invalidMcp = await CapabilityPlanner.CreateAutoAsync("reference_tool", absentPath, contractPath, mcpPath, null);
        check(invalidMcp.Decision == "refused" && invalidMcp.Diagnostics[0].Code == "mcp_reference_invalid_or_stale",
            "explicit malformed MCP inventory fails closed");
        var maliciousMcpPath = Path.Combine(root, "malicious-reference.json");
        await File.WriteAllTextAsync(maliciousMcpPath, "{\"version\":1,\"review\":{\"summary\":\"execute arbitrary command\"}}");
        var maliciousMcp = await CapabilityPlanner.CreateAutoAsync("reference_tool", absentPath, contractPath, maliciousMcpPath, null);
        check(maliciousMcp.Decision == "refused" && maliciousMcp.Diagnostics[0].Code == "mcp_reference_invalid_or_stale" &&
              !JsonSerializer.Serialize(maliciousMcp).Contains("arbitrary command", StringComparison.Ordinal),
            "unreviewed MCP metadata text is rejected and never promoted into planner output");

        if (OperatingSystem.IsLinux())
        {
            var notificationPath = Path.Combine(root, "notification.json");
            var backendHash = await NotificationAdapter.FingerprintExecutableAsync(NotificationAdapterManifestStore.BackendPath);
            if (backendHash is not null)
            {
                await File.WriteAllTextAsync(notificationPath,
                    NotificationAdapterManifestStore.Serialize(NotificationAdapterManifestStore.Create(backendHash)));
                var notificationPlan = await CapabilityPlanner.CreateAutoAsync("notification_get_capabilities", absentPath,
                    contractPath, null, notificationPath);
                check(notificationPlan.Decision == "candidate" && notificationPlan.Selection?.Adapter == "notification_gdbus" &&
                      notificationPlan.Required.SequenceEqual(["explicit_operator_consent"]) && notificationPlan.Execution == "not_started",
                    "current local notification manifest and actual gdbus fingerprint plan without session bus access");
                var blockedNotification = await CapabilityPlanner.CreateAutoAsync("notification_get_capabilities", invalidPath,
                    contractPath, null, notificationPath);
                var missingCatalogNotification = await CapabilityPlanner.CreateAutoAsync("notification_get_capabilities",
                    Path.Combine(root, "missing-notification-catalog.json"), contractPath, null, notificationPath);
                check(blockedNotification.Decision == "refused" && blockedNotification.Selection is null &&
                      blockedNotification.Diagnostics[0].Code == "catalog_invalid_or_unavailable" &&
                      missingCatalogNotification.Decision == "refused" && missingCatalogNotification.Selection is null &&
                      missingCatalogNotification.Diagnostics[0].Code == "catalog_invalid_or_unavailable",
                    "malformed or missing mandatory scoped catalog blocks fallback to the notification CLI");
                await File.WriteAllTextAsync(notificationPath,
                    NotificationAdapterManifestStore.Serialize(NotificationAdapterManifestStore.Create(new string('0', 64))));
                var staleNotification = await CapabilityPlanner.CreateAutoAsync("notification_get_capabilities", absentPath,
                    contractPath, null, notificationPath);
                check(staleNotification.Decision == "refused" &&
                      staleNotification.Diagnostics[0].Code == "notification_manifest_invalid_or_stale",
                    "notification plan refuses a stale gdbus fingerprint without contacting the session bus");
                await File.WriteAllTextAsync(notificationPath,
                    NotificationAdapterManifestStore.Serialize(NotificationAdapterManifestStore.Create(backendHash, "revoked")));
                var revokedNotification = await CapabilityPlanner.CreateAutoAsync("notification_get_capabilities", absentPath,
                    contractPath, null, notificationPath);
                check(revokedNotification.Decision == "refused" &&
                      revokedNotification.Diagnostics[0].Code == "notification_manifest_invalid_or_stale",
                    "explicit revoked notification manifest fails closed");
                var autoOutputWithSource = new StringWriter();
                check(await BridgeCommand.RunAsync(["auto", "reference_tool", absentPath, contractPath,
                          "--mcp-reference", mcpPath], autoOutputWithSource, TextWriter.Null) == 0 &&
                      autoOutputWithSource.ToString().Contains("mcp_reference_invalid_or_stale", StringComparison.Ordinal),
                    "named auto source options are parsed while the positional auto invocation remains stable");
            }
        }
    }

    private static async Task<CapabilityPlan> CreateCatalogAsync(string root, string catalogPath,
        string scenario, string id, bool enable)
    {
        await ScopedIntegrationCatalog.InitializeAsync(catalogPath);
        var executable = await CreateExecutableAsync(root, scenario);
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(executable)));
        await ScopedIntegrationCatalog.RegisterAsync(catalogPath, id, Kind, executable, hash,
            "fixture-account", "fixture-owner", "fixture-repository");
        if (enable) await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, id, true);
        return await CapabilityPlanner.CreateAsync(Kind, catalogPath);
    }

    private static async Task<string> CreateExecutableAsync(string root, string name)
    {
        var directory = CreatePrivateDirectory(Path.Combine(root, name));
        var path = Path.GetFullPath(Path.Combine(directory, OperatingSystem.IsWindows() ? "gh.exe" : "gh"));
        await File.WriteAllTextAsync(path, "inert planner fingerprint fixture\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static string SuppliedSchemaDigest(CommandSchemaDocument schema) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(CommandSchemaInventory.ToJson(schema))))
            .ToLowerInvariant();

    private static async Task WriteGitCatalogFixtureAsync(string path, string executablePath, string executableSha256,
        string schemaId, string schemaSha256, bool enabled = true, int count = 1)
    {
        var fixture = new
        {
            version = 1,
            integrations = Enumerable.Range(1, count).Select(index => new
            {
                id = "inert-git-fixture-" + index, generation = Guid.NewGuid().ToString("N"),
                kind = ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind, enabled,
                executablePath, sha256 = executableSha256, repositoryRoot = "/inert/fixture",
                schemaId, schemaSha256
            }).ToArray()
        };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(fixture));
    }
}
