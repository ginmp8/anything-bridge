using System.Text;
using System.Text.Json;

namespace AnythingBridge;

/// <summary>Renders a portable Skill from the closed generated MCP adapter contracts.</summary>
internal static class GeneratedMcpSkillGenerator
{
    internal static bool TryRender(GeneratedMcpContract contract, out string skill)
    {
        skill = string.Empty;
        if (contract is null) return false;
        if (contract.Cli == "git")
        {
            if (!GeneratedMcpContract.TryCreateReviewedSchema("git", contract.ReviewedSchema, out var reviewedGit) ||
                reviewedGit is null || reviewedGit.ToolName != contract.ToolName ||
                contract.SchemaSha256 is null || contract.SchemaSha256 != reviewedGit.SchemaSha256)
                return false;
        }
        else if (!GeneratedMcpContract.TryCreate(contract.Cli, out var canonical) || canonical is null ||
                 canonical.Kind != contract.Kind || canonical.ToolName != contract.ToolName)
            return false;

        var name = "mcp-" + contract.Cli;
        var tool = contract.CreateTool();
        if (!IsName(name) || tool.Name != contract.ToolName || !IsToolName(tool.Name) ||
            tool.InputSchema.ValueKind != JsonValueKind.Object ||
            tool.OutputSchema is not { ValueKind: JsonValueKind.Object } outputSchema)
            return false;

        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.Append("name: ").AppendLine(name);
        builder.Append("description: Use the reviewed ").Append(contract.Cli)
            .AppendLine(" MCP tool for its single fixed read-only purpose.");
        builder.AppendLine("---");
        builder.AppendLine();
        builder.Append("# ").AppendLine(name);
        builder.AppendLine();
        builder.AppendLine("## Purpose");
        builder.AppendLine();
        builder.AppendLine(contract.Kind switch
        {
            GeneratedMcpKind.GitHubRepositoryMetadata => "Read metadata for the one GitHub.com repository selected and pinned by the local operator.",
            GeneratedMcpKind.DotnetSdkInventory => "List SDKs from the standard Windows or Debian/Linux .NET host pinned by the local operator.",
            GeneratedMcpKind.DotnetSdkVersion => "Inspect the effective SDK version from the trusted system host directory under a separate explicit grant.",
            GeneratedMcpKind.GitRecentFirstParentCommits => "Read up to five recent first-parent commit IDs from the one local Git repository pinned by the local operator.",
            GeneratedMcpKind.GitRecentFirstParentMetadata => "Read up to five first-parent-traversed commit records with committer timestamps and actual parent IDs from the one local Git repository pinned by the local operator.",
            _ => throw new InvalidOperationException("Unsupported generated MCP kind.")
        });
        builder.AppendLine();
        builder.AppendLine("## Safe activation and boundaries");
        builder.AppendLine();
        builder.AppendLine("Activate only when the user asks for this exact read-only purpose and the operator has reviewed and enabled the matching scoped catalog entry. Use only the exact MCP tool and schemas below.");
        builder.AppendLine("The Skill does not grant consent or access. A separate valid scoped grant and explicit consent from the required operator or user must already exist. Never infer another tool, input, target, command, or permission.");
        builder.AppendLine("Do not launch or discover an adapter, change a catalog or grant, expand permissions, install packages, or request or expose credentials. If the reviewed entry, consent, or grant is missing or stale, stop.");
        builder.AppendLine();
        builder.AppendLine("## Prerequisites");
        builder.AppendLine();
        builder.AppendLine("- An operator-reviewed, enabled scoped catalog entry for this exact adapter and pinned resource.");
        builder.AppendLine("- Explicit consent for the requested read, plus a current grant scoped to that catalog entry.");
        builder.AppendLine("- The local bridge is already running under its separately configured authorization; this Skill does not start it.");
        if (contract.Kind == GeneratedMcpKind.GitRecentFirstParentCommits)
        {
            if (!CommandSchemaRegistry.IsValidId(contract.ReviewedSchema!.Id) || contract.SchemaSha256 is null ||
                !CommandExecutableDiscovery.IsSha256(contract.SchemaSha256)) return false;
            builder.Append("- The Git adapter is based on reviewed command schema `").Append(contract.ReviewedSchema.Id)
                .Append("` with SHA-256 `").Append(contract.SchemaSha256).AppendLine("`.");
        }
        builder.AppendLine();
        builder.AppendLine("## Declared MCP tool");
        builder.AppendLine();
        builder.Append("- `").Append(tool.Name).AppendLine("`");
        builder.AppendLine();
        builder.AppendLine("Input schema:");
        builder.AppendLine();
        builder.AppendLine("```json");
        builder.AppendLine(tool.InputSchema.GetRawText());
        builder.AppendLine("```");
        builder.AppendLine();
        builder.AppendLine("Output schema:");
        builder.AppendLine();
        builder.AppendLine("```json");
        builder.AppendLine(outputSchema.GetRawText());
        builder.AppendLine("```");
        builder.AppendLine();
        builder.AppendLine("## Reviewed contract");
        builder.AppendLine();
        builder.Append("- Generated MCP contract version: `").Append(GeneratedMcpContract.SchemaVersion).AppendLine("`");
        builder.Append("- Adapter: `").Append(contract.Cli).AppendLine("`");
        builder.Append("- Authority: `").Append(GeneratedMcpContract.InventoryOnlyAuthority).AppendLine("`");
        builder.AppendLine("- The adapter contract fixes its invocation and does not accept caller-supplied command arguments.");
        skill = builder.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
        return true;
    }

    private static bool IsName(string value) => value.Length is > 0 and <= 64 &&
        value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private static bool IsToolName(string value) => value.Length is > 0 and <= 64 &&
        value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');
}
