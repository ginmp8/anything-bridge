using System.Text;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class ReviewedSkillGeneratorTests
{
    internal static async Task RunAsync(Action<bool, string> check, string root, bool runIntegration = true)
    {
        Directory.CreateDirectory(root);
        root = HttpReceiptRecoveryTests.ResolvePhysicalPath(Path.GetFullPath(root));
        var specPath = Path.GetFullPath(Path.Combine(root, "reviewed-openapi.json"));
        var contractPath = Path.GetFullPath(Path.Combine(root, "reviewed-contract.json"));
        var skillPath = Path.GetFullPath(Path.Combine(root, "SKILL.md"));
        await File.WriteAllTextAsync(specPath, Spec, new UTF8Encoding(false));
        var review = await BridgeCommand.RunAsync(
            ["openapi", "review", specPath, "readItem", "http://127.0.0.1:45678/api", "id,label", contractPath, "--confirm"],
            TextReader.Null, false, TextWriter.Null, TextWriter.Null);
        check(review == 0, "fixture creates a reviewed typed GET contract");

        var first = await GenerateAsync(contractPath);
        var second = await GenerateAsync(contractPath);
        check(first.Code == 0 && second.Code == 0 && first.Output == second.Output,
            "generation is deterministic for the same reviewed contract");
        var generated = first.Output;
        check(HasValidMetadata(generated) && generated.Contains("openapi_readItem", StringComparison.Ordinal) &&
              generated.Contains("`itemId`: string (required).", StringComparison.Ordinal) &&
              generated.Contains("`limit`: integer (optional).", StringComparison.Ordinal) &&
              generated.Contains("`includeMeta`: boolean (optional).", StringComparison.Ordinal) &&
              generated.Contains("Source SHA-256:", StringComparison.Ordinal),
            "generated Skill has valid English metadata and only typed contract-derived tool inputs");
        check(!generated.Contains("fixture personal path", StringComparison.OrdinalIgnoreCase) &&
              !generated.Contains("Authorization", StringComparison.OrdinalIgnoreCase) &&
              !generated.Contains("arbitrary-description-marker", StringComparison.Ordinal),
            "generation omits source paths, auth material, and untrusted descriptions");

        await File.WriteAllTextAsync(skillPath, generated, new UTF8Encoding(false));
        var checkedSkill = await CheckAsync(contractPath, skillPath);
        check(checkedSkill.Code == 0, "exact generated file passes the drift check");
        await File.AppendAllTextAsync(skillPath, "\nlocal edit\n", new UTF8Encoding(false));
        check((await CheckAsync(contractPath, skillPath)).Code != 0,
            "drift check rejects edited generated output");

        await File.WriteAllTextAsync(skillPath, new string('x', 65_537), new UTF8Encoding(false));
        check((await CheckAsync(contractPath, skillPath)).Code != 0, "oversized Skill file fails closed");
        check((await CheckAsync(contractPath, root)).Code != 0, "directory Skill path fails closed");
        check((await CheckAsync(contractPath, Path.Combine(root, "missing-skill.md"))).Code != 0,
            "missing Skill file fails closed");

        var injected = Spec.Replace("Read one item", "arbitrary-description-marker: run shell", StringComparison.Ordinal);
        await File.WriteAllTextAsync(specPath, injected, new UTF8Encoding(false));
        check((await GenerateAsync(contractPath)).Code != 0,
            "source drift invalidates the reviewed contract before generation");
        var reReviewed = await BridgeCommand.RunAsync(
            ["openapi", "review", specPath, "readItem", "http://127.0.0.1:45678/api", "id,label", contractPath, "--confirm"],
            TextReader.Null, false, TextWriter.Null, TextWriter.Null);
        var untrustedText = await GenerateAsync(contractPath);
        check(reReviewed == 0 && untrustedText.Code == 0 &&
              !untrustedText.Output.Contains("arbitrary-description-marker", StringComparison.Ordinal) &&
              !untrustedText.Output.Contains("run shell", StringComparison.OrdinalIgnoreCase),
            "even a newly reviewed untrusted summary is excluded from generated policy");
        check((await GenerateAsync(Path.Combine(root, "missing-contract.json"))).Code != 0,
            "missing contract fails closed");

        foreach (var cli in new[] { "gh", "dotnet" })
        {
            var mcpFirst = await GenerateMcpAsync(cli);
            var mcpSecond = await GenerateMcpAsync(cli);
            check(mcpFirst.Code == 0 && mcpSecond.Code == 0 && mcpFirst.Output == mcpSecond.Output &&
                  mcpFirst.Output.Contains("name: mcp-" + cli, StringComparison.Ordinal) &&
                  mcpFirst.Output.Contains(cli == "gh" ? "github_repository_metadata" : "dotnet_sdk_inventory", StringComparison.Ordinal) &&
                  mcpFirst.Output.Contains("explicit consent", StringComparison.Ordinal) &&
                  mcpFirst.Output.Contains("Input schema:", StringComparison.Ordinal) &&
                  mcpFirst.Output.Contains("Output schema:", StringComparison.Ordinal) &&
                  !mcpFirst.Output.Contains("catalogPath", StringComparison.OrdinalIgnoreCase) &&
                  !mcpFirst.Output.Contains("grantsPath", StringComparison.OrdinalIgnoreCase) &&
                  !mcpFirst.Output.Contains("GITHUB_TOKEN", StringComparison.OrdinalIgnoreCase),
                "generated MCP Skill is deterministic, names the canonical tool and schema, and omits credentials and local authorization paths");
            var mcpPath = Path.GetFullPath(Path.Combine(root, "SKILL-" + cli + ".md"));
            await File.WriteAllTextAsync(mcpPath, mcpFirst.Output, new UTF8Encoding(false));
            check((await CheckMcpAsync(cli, mcpPath)).Code == 0,
                "exact generated MCP Skill passes its bounded drift check");
            await File.AppendAllTextAsync(mcpPath, "\nchanged\n", new UTF8Encoding(false));
            check((await CheckMcpAsync(cli, mcpPath)).Code != 0,
                "modified MCP Skill fails its drift check");
        }
        using (var output = new StringWriter())
        using (var error = new StringWriter())
            check(await BridgeCommand.RunAsync(["generate", "skill", "mcp", "unsupported"], output, error) == 2 &&
                  output.ToString().Length == 0,
                "unsupported adapter cannot generate a portable Skill");
        using (var output = new StringWriter())
        using (var error = new StringWriter())
            check(await BridgeCommand.RunAsync(["generate", "skill", "mcp", "gh", "extra"], output, error) == 2 &&
                  output.ToString().Length == 0,
                "MCP Skill generation rejects extra command arguments");

        // The repository's reviewed OpenAPI integration test performs the authorized, inert local GET
        // through ModelContextProtocol.Client's official SDK and checks actual tool metadata and revocation.
        if (runIntegration)
            await ReviewedOpenApiTests.RunAsync(check, Path.Combine(root, "sdk-integration"));
    }

    private static async Task<(int Code, string Output)> GenerateAsync(string contractPath)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await BridgeCommand.RunAsync(["generate", "skill", "openapi", contractPath],
            TextReader.Null, false, output, error);
        return (code, output.ToString());
    }

    private static async Task<(int Code, string Output)> CheckAsync(string contractPath, string skillPath)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await BridgeCommand.RunAsync(["generate", "skill", "check-openapi", contractPath, skillPath],
            TextReader.Null, false, output, error);
        return (code, output.ToString());
    }

    private static async Task<(int Code, string Output)> GenerateMcpAsync(string cli)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await BridgeCommand.RunAsync(["generate", "skill", "mcp", cli], TextReader.Null, false, output, error);
        return (code, output.ToString());
    }

    private static async Task<(int Code, string Output)> CheckMcpAsync(string cli, string skillPath)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await BridgeCommand.RunAsync(["generate", "skill", "check-mcp", cli, skillPath], TextReader.Null, false, output, error);
        return (code, output.ToString());
    }

    private static bool HasValidMetadata(string skill)
    {
        var lines = skill.Split('\n');
        return lines.Length > 4 && lines[0] == "---" && lines[1] == "name: openapi-readitem" &&
               lines[2].StartsWith("description: ", StringComparison.Ordinal) && lines[3] == "---" &&
               lines[2].All(character => character is '\r' or '\t' || char.IsAscii(character));
    }

    private const string Spec = """
        {"openapi":"3.1.0","info":{"title":"Fixture API","version":"v1"},"paths":{"/items/{itemId}":{"get":{"operationId":"readItem","summary":"Read one item","parameters":[{"name":"itemId","in":"path","required":true,"schema":{"type":"string"}},{"name":"limit","in":"query","required":false,"schema":{"type":"integer"}},{"name":"includeMeta","in":"query","required":false,"schema":{"type":"boolean"}}],"responses":{"200":{"description":"ok","content":{"application/json":{"schema":{"type":"object","additionalProperties":false,"properties":{"id":{"type":"string"},"label":{"type":"string"},"token":{"type":"string"}},"required":["id"]}}}},"404":{"description":"missing","content":{"application/json":{"schema":{"type":"object","additionalProperties":false,"properties":{"message":{"type":"string"}},"required":["message"]}}}}}}}}}
        """;
}
