using System.Text;
using System.Text.Json;

namespace AnythingBridge;

/// <summary>Renders a deterministic, policy-bounded Skill from one current reviewed OpenAPI contract.</summary>
internal static class ReviewedSkillGenerator
{
    internal static bool TryRender(OpenApiReviewedContract contract, out string skill)
    {
        skill = string.Empty;
        if (contract is null || contract.Version is not (1 or ReviewedOpenApiContractStore.ContractVersion) ||
            contract.Trust != "reviewed-read-only" || contract.Method != "GET" ||
            !ReviewedOpenApiContractStore.IsValidOperationId(contract.OperationId) ||
            !IsSafeName(contract.Parameters.Select(item => item.Name)) ||
            !IsSafeName(contract.AllowedResponseFields) ||
            !IsPlainVersion(contract.OpenApiVersion) || !IsPlainVersion(contract.ApiVersion) ||
            contract.Parameters.Any(item => item.In is not ("path" or "query") ||
                item.Type is not ("string" or "integer" or "number" or "boolean") ||
                item.Enum is { Count: < 1 or > 16 } ||
                item.Enum is not null && (item.In != "query" || item.Type != "string" ||
                    item.Enum.Any(value => value is not { Length: > 0 and <= 512 } || value.Any(char.IsControl)) ||
                    item.Enum.Distinct(StringComparer.Ordinal).Count() != item.Enum.Count)) ||
            contract.Response.Properties.Any(item => item.Type is not ("string" or "integer" or "number" or "boolean")) ||
            contract.SpecSha256.Length != 64 || !contract.SpecSha256.All(Uri.IsHexDigit))
            return false;

        var name = "openapi-" + contract.OperationId.ToLowerInvariant();
        if (!IsSkillName(name)) return false;
        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.Append("name: ").AppendLine(name);
        builder.AppendLine("description: Use the reviewed read-only integration tool described by this Skill.");
        builder.AppendLine("---");
        builder.AppendLine();
        builder.Append("# ").AppendLine(name);
        builder.AppendLine();
        builder.AppendLine("## Activation and boundaries");
        builder.AppendLine();
        builder.AppendLine("Use only the listed MCP tool and its listed typed inputs. This Skill describes a reviewed read-only GET integration. It does not grant access or authorize calls by itself.");
        builder.AppendLine("Do not infer additional tools, arguments, destinations, headers, authentication, commands, or executable steps. Never install or start an integration from this Skill.");
        builder.AppendLine();
        builder.AppendLine("## Prerequisites");
        builder.AppendLine();
        builder.AppendLine("- The operator has the current reviewed OpenAPI contract identified below.");
        builder.AppendLine("- The local bridge exposes the matching reviewed tool, and any separately required operator grant is valid.");
        builder.AppendLine("- Before use, verify that the contract source hash and API version match the expected reviewed integration.");
        builder.AppendLine();
        builder.AppendLine("## Allowed tool");
        builder.AppendLine();
        builder.Append("- `openapi_").Append(contract.OperationId).AppendLine("`");
        builder.AppendLine();
        builder.AppendLine("Allowed inputs:");
        if (contract.Parameters.Count == 0)
            builder.AppendLine("- None.");
        else
            foreach (var parameter in contract.Parameters)
            {
                builder.Append("- `").Append(parameter.Name).Append("`: ").Append(parameter.Type)
                    .Append(parameter.Required ? " (required)" : " (optional)");
                if (parameter.Enum is not null)
                    builder.Append("; allowed values: ").Append(string.Join(", ", parameter.Enum.Select(value => "`" + value + "`")));
                builder.AppendLine(".");
            }
        builder.AppendLine();
        builder.AppendLine("Allowed response fields:");
        foreach (var field in contract.AllowedResponseFields)
        {
            var property = contract.Response.Properties.Single(item => item.Name == field);
            builder.Append("- `").Append(field).Append("`: ").AppendLine(property.Type);
        }
        builder.AppendLine();
        builder.AppendLine("## Limitations");
        builder.AppendLine();
        builder.AppendLine("The tool is limited to the reviewed GET operation, its pinned local origin, declared scalar inputs, and explicitly allowed response fields. Unsupported contract changes, missing grants, or source drift must fail closed. This Skill does not define authentication or provide credentials.");
        builder.AppendLine();
        builder.AppendLine("## Reviewed source");
        builder.AppendLine();
        builder.Append("- Contract format version: `").Append(contract.Version).AppendLine("`");
        builder.Append("- OpenAPI version: `").Append(contract.OpenApiVersion).AppendLine("`");
        builder.Append("- API version: `").Append(contract.ApiVersion).AppendLine("`");
        builder.Append("- Source SHA-256: `").Append(contract.SpecSha256.ToLowerInvariant()).AppendLine("`");
        skill = builder.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
        return true;
    }

    private static bool IsSafeName(IEnumerable<string> names) => names.All(name => name.Length is > 0 and <= 64 &&
        char.IsAsciiLetter(name[0]) && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'));

    private static bool IsSkillName(string value) => value.Length is > 0 and <= 64 &&
        value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private static bool IsPlainVersion(string value) => value.Length is > 0 and <= 64 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
}

/// <summary>Renders portable guidance from the exact bytes of an eligible reviewed MCP v2 manifest.</summary>
internal static class McpReferenceSkillGenerator
{
    internal static bool TryRender(McpReferenceManifest manifest, string manifestSha256, out string skill)
    {
        skill = string.Empty;
        if (!McpReferenceImport.IsEligibleForReviewedRuntime(manifest) ||
            !McpReferenceImport.IsSha256(manifestSha256) ||
            !McpReferenceImport.IsSafeToolName(manifest.Review.ToolName)) return false;
        var normalized = string.Join('-', manifest.Review.ToolName.ToLowerInvariant().Replace('_', '-')
            .Split('-', StringSplitOptions.RemoveEmptyEntries));
        var stem = normalized.Length == 0 ? "tool" : normalized[..Math.Min(37, normalized.Length)].TrimEnd('-');
        if (stem.Length == 0) stem = "tool";
        var name = "mcp-reference-" + stem + "-" + manifestSha256[..12].ToLowerInvariant();
        var required = new HashSet<string>(manifest.Review.InputSchema.Required, StringComparer.Ordinal);
        var requiredOutput = new HashSet<string>(manifest.Review.OutputSchema.Required, StringComparer.Ordinal);
        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.Append("name: ").AppendLine(name);
        builder.AppendLine("description: Use the single tool in this locally reviewed MCP reference Skill.");
        builder.AppendLine("---");
        builder.AppendLine();
        builder.Append("# ").AppendLine(name);
        builder.AppendLine();
        builder.AppendLine("## Activation and boundaries");
        builder.AppendLine();
        builder.AppendLine("Use only the exact listed MCP tool and its listed scalar inputs. This Skill is portable guidance and grants no access or permission by itself.");
        builder.AppendLine("Do not infer additional tools, arguments, destinations, credentials, commands, or executable steps. Never install, start, register, or grant an integration from this Skill.");
        builder.AppendLine();
        builder.AppendLine("## Prerequisites");
        builder.AppendLine();
        builder.AppendLine("- The owner has independently reviewed the local v2 manifest identified by its exact-byte SHA-256 below.");
        builder.AppendLine("- A separate owner-private per-client MCP grant and explicit operator consent are required before use.");
        builder.AppendLine("- The runtime must revalidate the pinned endpoint identity and tool schema before dispatch; this Skill does not establish current remote metadata.");
        builder.AppendLine();
        builder.AppendLine("## Allowed tool");
        builder.AppendLine();
        builder.Append("- `").Append(manifest.Review.ToolName).AppendLine("`");
        builder.AppendLine();
        builder.AppendLine("Allowed inputs:");
        if (manifest.Review.InputSchema.Properties.Count == 0)
            builder.AppendLine("- None.");
        else
            foreach (var property in manifest.Review.InputSchema.Properties)
                builder.Append("- `").Append(property.Name).Append("`: ").Append(property.Type)
                    .Append(required.Contains(property.Name) ? " (required)." : " (optional).").AppendLine();
        builder.AppendLine();
        builder.AppendLine("Allowed output fields:");
        foreach (var property in manifest.Review.OutputSchema.Properties)
            builder.Append("- `").Append(property.Name).Append("`: ").Append(property.Type)
                .AppendLine(requiredOutput.Contains(property.Name) ? " (required)." : " (optional).");
        builder.AppendLine();
        builder.AppendLine("## Limitations");
        builder.AppendLine();
        builder.AppendLine("Only the reviewed closed scalar schema is listed. The separate runtime must fail closed on grant failure, consent failure, endpoint identity drift, schema drift, or unsupported data. This Skill contains no endpoint, server-provided description or instructions, source path, grant content, or credential.");
        builder.AppendLine();
        builder.AppendLine("## Reviewed source");
        builder.AppendLine();
        builder.AppendLine("- Manifest format version: `2`");
        builder.Append("- Exact manifest-byte SHA-256: `").Append(manifestSha256.ToLowerInvariant()).AppendLine("`");
        skill = builder.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
        return true;
    }
}

internal static class ReviewedSkillCommands
{
    internal const string Usage = "Usage: generate skill openapi <absolute-reviewed-contract-file> | generate skill check-openapi <absolute-reviewed-contract-file> <skill-file> | generate skill notification <absolute-reviewed-manifest-file> | generate skill check-notification <absolute-reviewed-manifest-file> <absolute-skill-file> | generate skill mcp-reference <absolute-reviewed-v2-manifest> | generate skill check-mcp-reference <absolute-reviewed-v2-manifest> <absolute-SKILL.md> | generate skill mcp <gh|dotnet|dotnet-version|git-metadata> | generate skill mcp git <absolute-schema-registry-file> <schema-id> | generate skill check-mcp <gh|dotnet|dotnet-version|git-metadata> <skill-file> | generate skill check-mcp git <absolute-schema-registry-file> <schema-id> <skill-file>";

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        if (args.Length > 0 && args[0] is "notification" or "check-notification")
            return await RunNotificationAsync(args, output, error, cancellationToken);
        if (args.Length > 0 && args[0] is "mcp-reference" or "check-mcp-reference")
            return await RunMcpReferenceAsync(args, output, error, cancellationToken);
        if (args.Length > 0 && args[0] is "mcp" or "check-mcp")
            return await RunMcpAsync(args, output, error, cancellationToken);
        if (args.Length is < 2 or > 3 || args[0] is not ("openapi" or "check-openapi") ||
            (args[0] == "openapi" && args.Length != 2) || (args[0] == "check-openapi" && args.Length != 3) ||
            !Path.IsPathFullyQualified(args[1]))
            return await DeniedAsync(error, 2);
        try
        {
            var contract = await ReviewedOpenApiContractStore.ReadCurrentAsync(args[1], cancellationToken);
            if (contract is null || !ReviewedSkillGenerator.TryRender(contract, out var rendered))
                return await DeniedAsync(error, 2);
            if (args[0] == "openapi")
            {
                await output.WriteAsync(rendered);
                return 0;
            }
            if (!Path.IsPathFullyQualified(args[2])) return await DeniedAsync(error, 2);
            var existingBytes = await OpenApiLocalFiles.ReadBoundedAsync(args[2], 65_536, cancellationToken);
            var existing = new UTF8Encoding(false, true).GetString(existingBytes);
            if (!StringComparer.Ordinal.Equals(existing, rendered)) return await DeniedAsync(error, 1);
            await output.WriteLineAsync("Generated Skill matches the current reviewed contract.");
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException or DecoderFallbackException or InvalidDataException)
        {
            return await DeniedAsync(error, 2);
        }
    }

    private static async Task<int> RunMcpReferenceAsync(
        string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var checking = args[0] == "check-mcp-reference";
        if (args.Length != (checking ? 3 : 2) || !Path.IsPathFullyQualified(args[1]) ||
            (checking && !Path.IsPathFullyQualified(args[2])))
            return await DeniedAsync(error, 2);
        try
        {
            var bytes = await OpenApiLocalFiles.ReadBoundedAsync(args[1], McpReferenceImport.MaximumManifestBytes,
                cancellationToken);
            if (!McpReferenceImport.TryParseManifest(bytes, out var manifest) || manifest is null ||
                !McpReferenceImport.IsEligibleForReviewedRuntime(manifest) ||
                !McpReferenceSkillGenerator.TryRender(manifest, Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(), out var rendered))
                return await DeniedAsync(error, 2);
            if (!checking)
            {
                await output.WriteAsync(rendered);
                return 0;
            }
            var existingBytes = await OpenApiLocalFiles.ReadBoundedAsync(args[2], 65_536, cancellationToken);
            var existing = new UTF8Encoding(false, true).GetString(existingBytes);
            if (!StringComparer.Ordinal.Equals(existing, rendered)) return await DeniedAsync(error, 1);
            await output.WriteLineAsync("Generated Skill matches the current reviewed MCP reference manifest.");
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException or DecoderFallbackException or InvalidDataException or
            InvalidOperationException or JsonException)
        {
            return await DeniedAsync(error, 2);
        }
    }

    private static async Task<int> RunNotificationAsync(
        string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var checking = args[0] == "check-notification";
        if (args.Length != (checking ? 3 : 2) || !Path.IsPathFullyQualified(args[1]) ||
            (checking && !Path.IsPathFullyQualified(args[2])))
            return await DeniedAsync(error, 2);
        try
        {
            var manifest = await NotificationAdapterManifestStore.ReadAsync(args[1]);
            var currentHash = await NotificationAdapter.FingerprintExecutableAsync(
                NotificationAdapterManifestStore.BackendPath, cancellationToken);
            if (manifest.Status != "active" ||
                !NotificationAdapter.FixedTimeHexEquals(currentHash, manifest.BackendSha256) ||
                !NotificationSkillGenerator.TryRender(out var rendered))
                return await DeniedAsync(error, 2);
            if (!checking)
            {
                await output.WriteAsync(rendered);
                return 0;
            }
            var bytes = await OpenApiLocalFiles.ReadBoundedAsync(args[2], 65_536, cancellationToken);
            var existing = new UTF8Encoding(false, true).GetString(bytes);
            if (!StringComparer.Ordinal.Equals(existing, rendered)) return await DeniedAsync(error, 1);
            await output.WriteLineAsync("Generated Skill matches the current reviewed notification manifest.");
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException or DecoderFallbackException or InvalidDataException or
            NotificationAdapterException)
        {
            return await DeniedAsync(error, 2);
        }
    }

    private static async Task<int> RunMcpAsync(
        string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var checking = args[0] == "check-mcp";
        var git = args.Length > 1 && args[1] == "git";
        var expectedLength = git ? (checking ? 5 : 4) : (checking ? 3 : 2);
        if (args.Length != expectedLength || args[1] is not ("gh" or "dotnet" or "dotnet-version" or "git" or "git-metadata") ||
            (git && !Path.IsPathFullyQualified(args[2])))
            return await DeniedAsync(error, 2);

        try
        {
            GeneratedMcpContract? contract;
            if (git)
            {
                var record = await CommandSchemaRegistry.InspectAsync(args[2], args[3]);
                if (!GeneratedMcpContract.TryCreateReviewedSchema("git", record, out contract) || contract is null)
                    return await DeniedAsync(error, 2);
            }
            else if (!GeneratedMcpContract.TryCreate(args[1], out contract) || contract is null)
                return await DeniedAsync(error, 2);

            if (!GeneratedMcpSkillGenerator.TryRender(contract, out var rendered))
                return await DeniedAsync(error, 2);
            if (!checking)
            {
                await output.WriteAsync(rendered);
                return 0;
            }

            var skillPath = args[git ? 4 : 2];
            if (!Path.IsPathFullyQualified(skillPath)) return await DeniedAsync(error, 2);
            var existingBytes = await OpenApiLocalFiles.ReadBoundedAsync(skillPath, 65_536, cancellationToken);
            var existing = new UTF8Encoding(false, true).GetString(existingBytes);
            if (!StringComparer.Ordinal.Equals(existing, rendered)) return await DeniedAsync(error, 1);
            await output.WriteLineAsync("Generated Skill matches the current reviewed MCP contract.");
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException or DecoderFallbackException or InvalidDataException or
            InvalidOperationException or JsonException)
        {
            return await DeniedAsync(error, 2);
        }
    }

    private static async Task<int> DeniedAsync(TextWriter error, int code)
    {
        await error.WriteLineAsync("The reviewed Skill contract is unavailable, unsupported, or has drifted.");
        return code;
    }
}
