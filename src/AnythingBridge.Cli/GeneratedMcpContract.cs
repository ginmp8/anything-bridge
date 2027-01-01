using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace AnythingBridge;

internal enum GeneratedMcpKind
{
    GitHubRepositoryMetadata,
    DotnetSdkInventory,
    DotnetSdkVersion,
    GitRecentFirstParentCommits,
    GitRecentFirstParentMetadata
}

/// <summary>
/// Closed generator for the GitHub metadata, .NET SDK inventory, and reviewed
/// typed Git history adapters. It describes fixed invocations; it is not an
/// execution grant and accepts no model-supplied command parameters.
/// </summary>
internal sealed class GeneratedMcpContract
{
    internal const int SchemaVersion = 1;
    internal const string InventoryOnlyAuthority = "inventory-only";
    internal const string DeniedMessage = "The requested generated integration is unavailable or failed.";

    private const string InputSchemaJson = """
        {
          "type": "object",
          "properties": {},
          "required": [],
          "additionalProperties": false
        }
        """;

    private const string GitHubOutputSchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["version", "metadata"],
          "properties": {
            "version": { "type": "integer", "const": 1 },
            "metadata": {
              "type": "object",
              "additionalProperties": false,
              "required": ["name", "url", "visibility", "isPrivate", "description", "defaultBranch"],
              "properties": {
                "name": { "type": "string" },
                "url": { "type": "string" },
                "visibility": { "type": "string" },
                "isPrivate": { "type": "boolean" },
                "description": { "type": ["string", "null"] },
                "defaultBranch": { "type": ["string", "null"] }
              }
            }
          }
        }
        """;

    private const string DotnetOutputSchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["version", "executableSha256", "inventory"],
          "properties": {
            "version": { "type": "integer", "const": 1 },
            "executableSha256": { "type": "string", "pattern": "^[0-9a-f]{64}$" },
            "inventory": {
              "type": "object",
              "additionalProperties": false,
              "required": ["version", "source", "sdks"],
              "properties": {
                "version": { "type": "integer", "const": 1 },
                "source": { "type": "string", "const": "dotnet --list-sdks" },
                "sdks": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "additionalProperties": false,
                    "required": ["version", "basePath"],
                    "properties": {
                      "version": { "type": "string" },
                      "basePath": { "type": "string" }
                    }
                  }
                }
              }
            }
          }
        }
        """;

    private const string GitOutputSchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["version", "commitObjectIds"],
          "properties": {
            "version": { "type": "integer", "const": 1 },
            "commitObjectIds": {
              "type": "array",
              "maxItems": 5,
              "items": { "type": "string", "pattern": "^(?:[0-9a-f]{40}|[0-9a-f]{64})$" }
            }
          }
        }
        """;

    private const string GitMetadataOutputSchemaJson = """
        { "type":"object", "additionalProperties":false, "required":["version","commits"], "properties":{
          "version":{"type":"integer","const":1}, "commits":{"type":"array","maxItems":5,"items":{
            "type":"object","additionalProperties":false,"required":["commitObjectId","committerTimestamp","parentObjectIds"],"properties":{
              "commitObjectId":{"type":"string","pattern":"^(?:[0-9a-f]{40}|[0-9a-f]{64})$"},
              "committerTimestamp":{"type":"integer"},
              "parentObjectIds":{"type":"array","items":{"type":"string","pattern":"^(?:[0-9a-f]{40}|[0-9a-f]{64})$"}}
            }}}} }
        """;

    private const string DotnetVersionOutputSchemaJson = """
        { "type":"object", "additionalProperties":false, "required":["version","executableSha256","sdkVersion"],
          "properties": { "version":{"type":"integer","const":1}, "executableSha256":{"type":"string","pattern":"^[0-9a-f]{64}$"},
            "sdkVersion":{"type":"string","pattern":"^[0-9]+\\.[0-9]+\\.[0-9]+(?:-[A-Za-z0-9.-]+)?$","maxLength":127} } }
        """;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private GeneratedMcpContract(GeneratedMcpKind kind, CommandSchemaRegistryRecord? reviewedSchema = null)
    {
        Kind = kind;
        ReviewedSchema = reviewedSchema;
        SchemaSha256 = reviewedSchema is null ? null : HashSchema(reviewedSchema.Schema);
    }

    internal CommandSchemaRegistryRecord? ReviewedSchema { get; }
    internal string? SchemaSha256 { get; }

    internal string Cli => Kind switch
    {
        GeneratedMcpKind.GitHubRepositoryMetadata => "gh",
        GeneratedMcpKind.DotnetSdkInventory => "dotnet",
        GeneratedMcpKind.DotnetSdkVersion => "dotnet-version",
        GeneratedMcpKind.GitRecentFirstParentCommits => "git",
        GeneratedMcpKind.GitRecentFirstParentMetadata => "git-metadata",
        _ => throw new InvalidOperationException("Unsupported generated MCP kind.")
    };

    internal GeneratedMcpKind Kind { get; }

    internal string ToolName => Kind switch
    {
        GeneratedMcpKind.GitHubRepositoryMetadata => "github_repository_metadata",
        GeneratedMcpKind.DotnetSdkInventory => "dotnet_sdk_inventory",
        GeneratedMcpKind.DotnetSdkVersion => "dotnet_sdk_version",
        GeneratedMcpKind.GitRecentFirstParentCommits => GitHeadProbeMcp.RecentFirstParentCommitsToolName,
        GeneratedMcpKind.GitRecentFirstParentMetadata => GitHeadProbeMcp.RecentFirstParentMetadataToolName,
        _ => throw new InvalidOperationException("Unsupported generated MCP kind.")
    };

    internal static bool TryCreate(string? cli, out GeneratedMcpContract? contract)
    {
        if (string.Equals(cli, "gh", StringComparison.Ordinal))
        {
            contract = new GeneratedMcpContract(GeneratedMcpKind.GitHubRepositoryMetadata);
            return true;
        }

        if (string.Equals(cli, "dotnet", StringComparison.Ordinal))
        {
            contract = new GeneratedMcpContract(GeneratedMcpKind.DotnetSdkInventory);
            return true;
        }

        if (string.Equals(cli, "dotnet-version", StringComparison.Ordinal))
        {
            contract = new GeneratedMcpContract(GeneratedMcpKind.DotnetSdkVersion);
            return true;
        }

        if (string.Equals(cli, "git", StringComparison.Ordinal))
        {
            contract = new GeneratedMcpContract(GeneratedMcpKind.GitRecentFirstParentCommits);
            return true;
        }
        if (string.Equals(cli, "git-metadata", StringComparison.Ordinal))
        {
            contract = new GeneratedMcpContract(GeneratedMcpKind.GitRecentFirstParentMetadata);
            return true;
        }

        contract = null;
        return false;
    }

    internal static bool TryCreateReviewedSchema(
        string? cli,
        CommandSchemaRegistryRecord? record,
        out GeneratedMcpContract? contract)
    {
        contract = null;
        if (!string.Equals(cli, "git", StringComparison.Ordinal) || record is null ||
            !CommandSchemaRegistry.IsValidId(record.Id) || record.ReviewedAtUtc == default ||
            record.Schema is not { SchemaVersion: CommandSchemaInventory.Version,
                Trust: CommandSchemaInventory.InventoryOnlyTrust, Authorization: false, ExecutionEligible: false } schema ||
            !CommandExecutableDiscovery.IsSha256(schema.Executable.Sha256) ||
            !GitExecutablePin.IsDefaultHostPath(schema.Executable.ExecutablePath))
            return false;

        var matchingCommands = schema.Commands
            .Where(command => command.CommandPath.SequenceEqual(["rev-list"]))
            .Take(2)
            .ToArray();
        if (matchingCommands.Length != 1 ||
            !schema.Provenance.Any(source => source.Kind == "help" &&
                source.CommandPath.SequenceEqual(["rev-list"])))
            return false;

        contract = new GeneratedMcpContract(GeneratedMcpKind.GitRecentFirstParentCommits, record);
        return true;
    }

    internal Tool CreateTool() => new()
    {
        Name = ToolName,
        Title = Kind switch
        {
            GeneratedMcpKind.GitHubRepositoryMetadata => "GitHub repository metadata",
            GeneratedMcpKind.DotnetSdkInventory => ".NET SDK inventory",
            GeneratedMcpKind.DotnetSdkVersion => ".NET effective SDK version",
            GeneratedMcpKind.GitRecentFirstParentCommits => "Recent first-parent Git commits",
            GeneratedMcpKind.GitRecentFirstParentMetadata => "Recent first-parent Git commit metadata",
            _ => throw new InvalidOperationException("Unsupported generated MCP kind.")
        },
        Description = Kind switch
        {
            GeneratedMcpKind.GitHubRepositoryMetadata =>
                "Read metadata for the single GitHub.com repository selected by the local operator. " +
                "This tool accepts no arguments and cannot select an account, repository, path, command, or grant. " +
                "It uses only the operator-pinned GitHub CLI with the fixed repo view metadata operation; no shell is used.",
            GeneratedMcpKind.DotnetSdkInventory =>
                "List installed SDKs using the operator-pinned standard Windows dotnet host and fixed --list-sdks operation. " +
                "This tool accepts no arguments and cannot select a host, path, command, or grant. No shell is used.",
            GeneratedMcpKind.DotnetSdkVersion =>
                "Inspect the effective SDK version using the separately pinned standard Windows or Debian/Linux dotnet host from its trusted system directory. This tool accepts no arguments and performs no project operation.",
            GeneratedMcpKind.GitRecentFirstParentCommits =>
                "Read at most five recent first-parent commit IDs from the single Git repository and standard Git host fixed by the local operator. " +
                "This tool accepts no arguments and cannot select a revision, repository, executable, command, or flags. No shell is used.",
            GeneratedMcpKind.GitRecentFirstParentMetadata =>
                "Read up to five first-parent-traversed Git commit records with committer timestamps and actual parent IDs from the fixed local repository. Parent IDs are the actual parent list; traversal follows only the first parent.",
            _ => throw new InvalidOperationException("Unsupported generated MCP kind.")
        },
        InputSchema = ParseElement(InputSchemaJson),
        OutputSchema = ParseElement(Kind switch
        {
            GeneratedMcpKind.GitHubRepositoryMetadata => GitHubOutputSchemaJson,
            GeneratedMcpKind.DotnetSdkInventory => DotnetOutputSchemaJson,
            GeneratedMcpKind.DotnetSdkVersion => DotnetVersionOutputSchemaJson,
            GeneratedMcpKind.GitRecentFirstParentCommits => GitOutputSchemaJson,
            GeneratedMcpKind.GitRecentFirstParentMetadata => GitMetadataOutputSchemaJson,
            _ => throw new InvalidOperationException("Unsupported generated MCP kind.")
        }),
        Annotations = new ToolAnnotations
        {
            Title = Kind switch
            {
                GeneratedMcpKind.GitHubRepositoryMetadata => "GitHub repository metadata",
                GeneratedMcpKind.DotnetSdkInventory => ".NET SDK inventory",
                GeneratedMcpKind.DotnetSdkVersion => ".NET effective SDK version",
                GeneratedMcpKind.GitRecentFirstParentCommits => "Recent first-parent Git commits",
                GeneratedMcpKind.GitRecentFirstParentMetadata => "Recent first-parent Git commit metadata",
                _ => throw new InvalidOperationException("Unsupported generated MCP kind.")
            },
            ReadOnlyHint = true,
            DestructiveHint = false,
            IdempotentHint = true,
            OpenWorldHint = Kind == GeneratedMcpKind.GitHubRepositoryMetadata
        }
    };

    /// <summary>
    /// Serializes the actual MCP Tool schema together with the closed, fixed-argv
    /// mapping and versioned success/error contract. Placeholder values are
    /// operator-owned bindings, never caller parameters or actual local paths.
    /// </summary>
    internal string ToJson()
    {
        var tool = CreateTool();
        var outputSchema = tool.OutputSchema!.Value.Clone();

        var fixedInvocation = CreateFixedInvocation();
        var resultContract = new
        {
            schemaVersion = SchemaVersion,
            structuredContentSchema = outputSchema,
            source = "MCP CallToolResult.StructuredContent"
        };
        var errorContract = new
        {
            schemaVersion = SchemaVersion,
            isError = true,
            structuredContent = (object?)null,
            content = new[] { new { type = "text", text = DeniedMessage } },
            rawExceptionForwarded = false,
            processStderrForwarded = false
        };

        if (ReviewedSchema is null)
            return JsonSerializer.Serialize(new
            {
                schemaVersion = SchemaVersion,
                authority = InventoryOnlyAuthority,
                cli = Cli,
                kind = ToolName,
                tool,
                fixedInvocation,
                resultContract,
                errorContract
            }, JsonOptions);

        return JsonSerializer.Serialize(new
        {
            schemaVersion = SchemaVersion,
            authority = InventoryOnlyAuthority,
            cli = Cli,
            kind = ToolName,
            tool,
            fixedInvocation,
            resultContract,
            errorContract,
            schemaProvenance = new
            {
                registryVersion = CommandSchemaRegistry.Version,
                schemaId = ReviewedSchema.Id,
                reviewedAtUtc = ReviewedSchema.ReviewedAtUtc,
                schemaVersion = ReviewedSchema.Schema.SchemaVersion,
                commandPath = new[] { "rev-list" },
                executableSha256 = ReviewedSchema.Schema.Executable.Sha256,
                schemaSha256 = SchemaSha256
            }
        }, JsonOptions);
    }

    private object CreateFixedInvocation() => Kind switch
    {
        GeneratedMcpKind.GitHubRepositoryMetadata => new
        {
            executableSelector = "operator-pinned-gh",
            argumentTransport = "ProcessStartInfo.ArgumentList",
            argvTemplate = new[]
            {
                "repo",
                "view",
                "github.com/{operatorPinnedOwner}/{operatorPinnedRepository}",
                "--json",
                "name,description,url,visibility,isPrivate,defaultBranchRef"
            },
            resourceBinding = "One GitHub.com owner/repository pinned by the local operator; placeholders are not request inputs.",
            acceptsCallerArguments = false,
            usesShell = false
        },
        GeneratedMcpKind.DotnetSdkInventory => new
        {
            executableSelector = "operator-pinned-standard-windows-dotnet-host",
            argumentTransport = "ProcessStartInfo.ArgumentList",
            argvTemplate = new[] { "--list-sdks" },
            resourceBinding = "The standard Windows dotnet host pinned by the local operator; no executable path is emitted here.",
            acceptsCallerArguments = false,
            usesShell = false
        },
        GeneratedMcpKind.DotnetSdkVersion => new
        {
            executableSelector = "operator-pinned-standard-windows-or-debian-linux-dotnet-host",
            argumentTransport = "ProcessStartInfo.ArgumentList",
            argvTemplate = new[] { "--version" },
            resourceBinding = "The standard dotnet host pinned by the local operator; working directory is the trusted system host directory with no global.json in its ancestor chain.",
            acceptsCallerArguments = false,
            usesShell = false
        },
        GeneratedMcpKind.GitRecentFirstParentCommits => new
        {
            executableSelector = "operator-pinned-standard-git-host",
            argumentTransport = "ProcessStartInfo.ArgumentList",
            argvTemplate = GitHeadProbe.CreateArgumentTemplate(GitProbeOperation.RecentFirstParentCommits),
            resourceBinding = "One normal local Git repository root pinned by the local operator; the repository and revision are not request inputs.",
            acceptsCallerArguments = false,
            usesShell = false
        },
        GeneratedMcpKind.GitRecentFirstParentMetadata => new
        {
            executableSelector = "operator-pinned-standard-git-host",
            argumentTransport = "ProcessStartInfo.ArgumentList",
            argvTemplate = GitHeadProbe.CreateArgumentTemplate(GitProbeOperation.RecentFirstParentMetadata),
            resourceBinding = "One normal local Git repository root pinned by the local operator; the repository and revision are not request inputs.",
            acceptsCallerArguments = false,
            usesShell = false
        },
        _ => throw new InvalidOperationException("Unsupported generated MCP kind.")
    };

    private static string HashSchema(CommandSchemaDocument schema) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CommandSchemaInventory.ToJson(schema))))
            .ToLowerInvariant();

    private static JsonElement ParseElement(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
