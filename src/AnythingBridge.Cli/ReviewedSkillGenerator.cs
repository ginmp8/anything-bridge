using System.Text;

namespace AnythingBridge;

/// <summary>Renders a deterministic, policy-bounded Skill from one current reviewed OpenAPI contract.</summary>
internal static class ReviewedSkillGenerator
{
    internal static bool TryRender(OpenApiReviewedContract contract, out string skill)
    {
        skill = string.Empty;
        if (contract is null || contract.Version != ReviewedOpenApiContractStore.ContractVersion ||
            contract.Trust != "reviewed-read-only" || contract.Method != "GET" ||
            !ReviewedOpenApiContractStore.IsValidOperationId(contract.OperationId) ||
            !IsSafeName(contract.Parameters.Select(item => item.Name)) ||
            !IsSafeName(contract.AllowedResponseFields) ||
            !IsPlainVersion(contract.OpenApiVersion) || !IsPlainVersion(contract.ApiVersion) ||
            contract.Parameters.Any(item => item.In is not ("path" or "query") ||
                item.Type is not ("string" or "integer" or "number" or "boolean")) ||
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
                builder.Append("- `").Append(parameter.Name).Append("`: ").Append(parameter.Type)
                    .Append(parameter.Required ? " (required)." : " (optional). ").AppendLine();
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
        builder.Append("- Contract format version: `").Append(ReviewedOpenApiContractStore.ContractVersion).AppendLine("`");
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

internal static class ReviewedSkillCommands
{
    internal const string Usage = "Usage: generate skill openapi <absolute-reviewed-contract-file> | generate skill check-openapi <absolute-reviewed-contract-file> <skill-file>";

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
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

    private static async Task<int> DeniedAsync(TextWriter error, int code)
    {
        await error.WriteLineAsync("The reviewed Skill contract is unavailable, unsupported, or has drifted.");
        return code;
    }
}
