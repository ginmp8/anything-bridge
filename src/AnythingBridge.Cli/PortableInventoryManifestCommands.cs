using System.Text.Json;
using System.Text.Json.Serialization;

namespace AnythingBridge;

internal static class PortableInventoryManifestCommands
{
    internal const string Usage = "inventory-manifest <list|inspect|register|update|unregister|import|export|restore|restore-exact> ...";
    private const string Help = "Usage:\n" +
        "  anything inventory-manifest list <absolute-file>\n" +
        "  anything inventory-manifest inspect <absolute-file> <id>\n" +
        "  anything inventory-manifest register <absolute-file> <id> <absolute-executable> <sha256> <capabilities-csv|-> <policy-refs-csv|-> --confirm\n" +
        "  anything inventory-manifest update <absolute-file> <id> <absolute-executable> <sha256> <capabilities-csv|-> <policy-refs-csv|-> --confirm\n" +
        "  anything inventory-manifest unregister <absolute-file> <id> --confirm\n" +
        "  anything inventory-manifest import <absolute-file> <source-file> --confirm\n" +
        "  anything inventory-manifest export <absolute-file>\n" +
        "  anything inventory-manifest restore|restore-exact <absolute-file> --confirm";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) }
    };

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        if (args is ["inventory-manifest", "--help"] or ["inventory-manifest", "-h"])
        {
            await output.WriteLineAsync(Help);
            return 0;
        }
        if ((args.Length > 2 && !Path.IsPathFullyQualified(args[2])) ||
            (args is ["inventory-manifest", "import", _, var sourcePath, "--confirm"] &&
             !Path.IsPathFullyQualified(sourcePath)))
        {
            await error.WriteLineAsync("Inventory manifest paths must be absolute.");
            return 2;
        }
        try
        {
            if (args is ["inventory-manifest", "list", var listPath])
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(await PortableInventoryManifest.ListAsync(listPath), JsonOptions));
                return 0;
            }
            if (args is ["inventory-manifest", "inspect", var inspectPath, var inspectId])
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(
                    await PortableInventoryManifest.InspectAsync(inspectPath, inspectId), JsonOptions));
                return 0;
            }
            if (args is ["inventory-manifest", "export", var exportPath])
            {
                await output.WriteLineAsync(await PortableInventoryManifest.ExportAsync(exportPath));
                return 0;
            }
            if (args is ["inventory-manifest", "register" or "update", var path, var id, var executable, var sha256,
                    var capabilities, var references, "--confirm"])
            {
                var entry = new PortableInventoryEntry(id, executable, sha256,
                    ParseCapabilities(capabilities), ParseList(references), "local-registration");
                if (args[1] == "register") await PortableInventoryManifest.RegisterAsync(path, entry);
                else await PortableInventoryManifest.UpdateAsync(path, entry);
                return 0;
            }
            if (args is ["inventory-manifest", "unregister", var unregisterPath, var unregisterId, "--confirm"])
            {
                await PortableInventoryManifest.UnregisterAsync(unregisterPath, unregisterId);
                return 0;
            }
            if (args is ["inventory-manifest", "import", var importPath, var source, "--confirm"])
            {
                await PortableInventoryManifest.ImportAsync(importPath, source);
                return 0;
            }
            if (args is ["inventory-manifest", "restore" or "restore-exact", var restorePath, "--confirm"])
            {
                await PortableInventoryManifest.RestoreAsync(restorePath, args[1] == "restore-exact");
                return 0;
            }
            await error.WriteLineAsync(Help);
            return 2;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                                          ArgumentException or InvalidOperationException or NotSupportedException or
                                          System.Security.SecurityException)
        {
            await error.WriteLineAsync("Inventory manifest operation failed.");
            return 1;
        }
    }

    private static IReadOnlyList<string> ParseList(string value) => value == "-" ? [] : value.Split(',', StringSplitOptions.None);

    private static IReadOnlyList<PortableCapability> ParseCapabilities(string value)
    {
        if (value == "-") return [];
        return value.Split(',', StringSplitOptions.None).Select(item => item switch
        {
            "github_repository_metadata" => PortableCapability.GithubRepositoryMetadata,
            "dotnet_sdk_inventory" => PortableCapability.DotnetSdkInventory,
            "github_cli_help_inventory" => PortableCapability.GithubCliHelpInventory,
            "dotnet_sdk_version" => PortableCapability.DotnetSdkVersion,
            "git_recent_first_parent_commits" => PortableCapability.GitRecentFirstParentCommits,
            "git_recent_first_parent_metadata" => PortableCapability.GitRecentFirstParentMetadata,
            _ => throw new JsonException("Capability descriptor is unsupported.")
        }).ToArray();
    }
}
