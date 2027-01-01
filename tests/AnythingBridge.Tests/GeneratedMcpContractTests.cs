using System.Text.Json;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class GeneratedMcpContractTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        foreach (var cli in new[] { "gh", "dotnet", "dotnet-version" })
        {
            var canonicalName = cli == "gh" ? "github_repository_metadata" : cli == "dotnet" ? "dotnet_sdk_inventory" : "dotnet_sdk_version";
            check(GeneratedMcpContract.TryCreate(cli, out var contract) && contract is not null &&
                  contract.Cli == cli && contract.ToolName == canonicalName,
                "generator selects only the exact reviewed CLI contract");
            var tool = contract!.CreateTool();
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = await BridgeCommand.RunAsync(["generate", "mcp", cli], output, error);
            using var generated = JsonDocument.Parse(output.ToString());
            var root = generated.RootElement;
            var exportedTool = root.GetProperty("tool");
            var input = exportedTool.GetProperty("inputSchema");
            var resultSchema = exportedTool.GetProperty("outputSchema");
            var expectedArguments = cli == "gh"
                ? new[] { "repo", "view", "github.com/{operatorPinnedOwner}/{operatorPinnedRepository}",
                    "--json", "name,description,url,visibility,isPrivate,defaultBranchRef" }
                : new[] { cli == "dotnet" ? "--list-sdks" : "--version" };
            var invocation = root.GetProperty("fixedInvocation");
            check(exit == 0 && error.ToString().Length == 0 &&
                  root.GetProperty("schemaVersion").GetInt32() == 1 &&
                  root.GetProperty("authority").GetString() == "inventory-only" &&
                  root.GetProperty("cli").GetString() == cli &&
                  exportedTool.GetProperty("name").GetString() == tool.Name &&
                  exportedTool.GetProperty("description").GetString() == tool.Description &&
                  JsonElement.DeepEquals(input, tool.InputSchema) &&
                  tool.OutputSchema is { } expectedOutput && JsonElement.DeepEquals(resultSchema, expectedOutput),
                "actual generate mcp command exports the same versioned inventory-only SDK tool contract");
            check(input.GetProperty("type").GetString() == "object" &&
                  !input.GetProperty("properties").EnumerateObject().Any() &&
                  input.GetProperty("required").GetArrayLength() == 0 &&
                  input.GetProperty("additionalProperties").ValueKind == JsonValueKind.False &&
                  exportedTool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean() &&
                  !exportedTool.GetProperty("annotations").GetProperty("destructiveHint").GetBoolean() &&
                  exportedTool.GetProperty("annotations").GetProperty("openWorldHint").GetBoolean() == (cli == "gh"),
                "generated input is closed and annotations distinguish network read from local inventory");
            check(invocation.GetProperty("argumentTransport").GetString() == "ProcessStartInfo.ArgumentList" &&
                  invocation.GetProperty("argvTemplate").EnumerateArray()
                      .Select(value => value.GetString()).SequenceEqual(expectedArguments) &&
                  !invocation.GetProperty("acceptsCallerArguments").GetBoolean() &&
                  !invocation.GetProperty("usesShell").GetBoolean(),
                "generated mapping documents the exact reviewed nested command and flags without permitting caller argv");
            var denied = root.GetProperty("errorContract");
            check(JsonElement.DeepEquals(resultSchema,
                      root.GetProperty("resultContract").GetProperty("structuredContentSchema")) &&
                  denied.GetProperty("isError").GetBoolean() &&
                  denied.GetProperty("structuredContent").ValueKind == JsonValueKind.Null &&
                  denied.GetProperty("content").GetArrayLength() == 1 &&
                  denied.GetProperty("content")[0].GetProperty("text").GetString() == GeneratedMcpContract.DeniedMessage &&
                  !denied.GetProperty("rawExceptionForwarded").GetBoolean() &&
                  !denied.GetProperty("processStderrForwarded").GetBoolean(),
                "generated structured success and generic denial contracts match the reviewed adapter");
        }

        check(GeneratedMcpContract.TryCreate("git-metadata", out var gitMetadata) &&
              gitMetadata is not null && gitMetadata.ToolName == "git_recent_first_parent_metadata" &&
              GeneratedMcpContract.TryCreate("git", out var idOnly) && idOnly is not null &&
              gitMetadata.Kind != idOnly.Kind,
            "metadata history is an independently named generated contract");
        if (gitMetadata is not null)
        {
            using var generated = JsonDocument.Parse(gitMetadata.ToJson());
            var invocation = generated.RootElement.GetProperty("fixedInvocation");
            var argv = invocation.GetProperty("argvTemplate").EnumerateArray().Select(item => item.GetString()).ToArray();
            check(argv.SequenceEqual(["-C", "{operatorPinnedRepositoryRoot}", "--no-pager", "--no-optional-locks",
                      "rev-list", "--timestamp", "--parents", "--first-parent", "--max-count=5", "HEAD", "--"]) &&
                  !invocation.GetProperty("acceptsCallerArguments").GetBoolean() &&
                  generated.RootElement.GetProperty("tool").GetProperty("inputSchema")
                      .GetProperty("additionalProperties").ValueKind == JsonValueKind.False,
                "metadata descriptor fixes timestamp, parent, first-parent, max-count, HEAD, and closed input");
            using var output = new StringWriter();
            using var error = new StringWriter();
            check(await BridgeCommand.RunAsync(["generate", "mcp", "git-metadata"], output, error) == 0 &&
                  JsonDocument.Parse(output.ToString()).RootElement.GetProperty("kind").GetString() ==
                      "git_recent_first_parent_metadata",
                "generate mcp exposes the separate metadata descriptor");
        }

        check(GeneratedMcpContract.TryCreate("dotnet", out var inventory) && inventory is not null &&
              inventory.ToolName == "dotnet_sdk_inventory" &&
              JsonDocument.Parse(inventory.ToJson()).RootElement.GetProperty("fixedInvocation").GetProperty("argvTemplate")[0].GetString() == "--list-sdks",
            "frozen dotnet inventory contract remains exactly --list-sdks after version operation is added");

        foreach (var unsupported in new[] { "", "GH", "gh repo view", "dotnet build", "sh", "--help" })
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            check(!GeneratedMcpContract.TryCreate(unsupported, out _) &&
                  await BridgeCommand.RunAsync(["generate", "mcp", unsupported], output, error) == 2 &&
                  output.ToString().Length == 0,
                "unreviewed CLI syntax cannot generate an executable MCP contract");
        }
        using (var output = new StringWriter())
        using (var error = new StringWriter())
        {
            check(await BridgeCommand.RunAsync(["generate", "mcp", "gh", "--help"], output, error) == 2 &&
                  output.ToString().Length == 0,
                "generation does not accept caller flags or extra command arguments");
        }
        using (var output = new StringWriter())
        using (var error = new StringWriter())
        {
            check(await BridgeCommand.RunAsync(["generate", "mcp", "git"], output, error) == 2 &&
                  output.ToString().Length == 0,
                "the Git adapter cannot generate without a registered reviewed command schema");
        }
    }
}
