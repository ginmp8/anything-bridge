using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace AnythingBridge;

internal enum GeneratedMcpKind
{
    GitHubRepositoryMetadata,
    DotnetSdkInventory
}

/// <summary>
/// Closed generator for the reviewed, inventory-only GitHub metadata and Windows
/// .NET SDK adapters. It describes the MCP tool and its fixed invocation; it is
/// not an execution grant and accepts no model-supplied command parameters.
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

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private GeneratedMcpContract(GeneratedMcpKind kind) => Kind = kind;

    internal string Cli => Kind switch
    {
        GeneratedMcpKind.GitHubRepositoryMetadata => "gh",
        GeneratedMcpKind.DotnetSdkInventory => "dotnet",
        _ => throw new InvalidOperationException("Unsupported generated MCP kind.")
    };

    internal GeneratedMcpKind Kind { get; }

    internal string ToolName => Kind switch
    {
        GeneratedMcpKind.GitHubRepositoryMetadata => "github_repository_metadata",
        GeneratedMcpKind.DotnetSdkInventory => "dotnet_sdk_inventory",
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

        contract = null;
        return false;
    }

    internal Tool CreateTool() => new()
    {
        Name = ToolName,
        Title = Kind switch
        {
            GeneratedMcpKind.GitHubRepositoryMetadata => "GitHub repository metadata",
            GeneratedMcpKind.DotnetSdkInventory => ".NET SDK inventory",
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
            _ => throw new InvalidOperationException("Unsupported generated MCP kind.")
        },
        InputSchema = ParseElement(InputSchemaJson),
        OutputSchema = ParseElement(Kind switch
        {
            GeneratedMcpKind.GitHubRepositoryMetadata => GitHubOutputSchemaJson,
            GeneratedMcpKind.DotnetSdkInventory => DotnetOutputSchemaJson,
            _ => throw new InvalidOperationException("Unsupported generated MCP kind.")
        }),
        Annotations = new ToolAnnotations
        {
            Title = Kind switch
            {
                GeneratedMcpKind.GitHubRepositoryMetadata => "GitHub repository metadata",
                GeneratedMcpKind.DotnetSdkInventory => ".NET SDK inventory",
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

        return JsonSerializer.Serialize(new
        {
            schemaVersion = SchemaVersion,
            authority = InventoryOnlyAuthority,
            cli = Cli,
            kind = ToolName,
            tool,
            fixedInvocation = CreateFixedInvocation(),
            resultContract = new
            {
                schemaVersion = SchemaVersion,
                structuredContentSchema = outputSchema,
                source = "MCP CallToolResult.StructuredContent"
            },
            errorContract = new
            {
                schemaVersion = SchemaVersion,
                isError = true,
                structuredContent = (object?)null,
                content = new[] { new { type = "text", text = DeniedMessage } },
                rawExceptionForwarded = false,
                processStderrForwarded = false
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
        _ => throw new InvalidOperationException("Unsupported generated MCP kind.")
    };

    private static JsonElement ParseElement(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
