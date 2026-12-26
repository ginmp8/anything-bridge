using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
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

        var referencePath = Path.GetFullPath(Path.Combine(root, "reviewed-reference.json"));
        var referenceBytes = CreateReferenceManifest(uri: "http://127.0.0.1:45678/mcp");
        await File.WriteAllBytesAsync(referencePath, referenceBytes);
        var referenceFirst = await GenerateReferenceAsync(referencePath);
        var referenceSecond = await GenerateReferenceAsync(referencePath);
        var exactDigest = Convert.ToHexString(SHA256.HashData(referenceBytes)).ToLowerInvariant();
        check(referenceFirst.Code == 0 && referenceFirst.Output == referenceSecond.Output &&
              referenceFirst.Output.Contains("name: mcp-reference-reference-tool-" + exactDigest[..12] + "\n", StringComparison.Ordinal) &&
              referenceFirst.Output.Contains("`query`: string (required).", StringComparison.Ordinal) &&
              referenceFirst.Output.Contains("`count`: integer (optional).", StringComparison.Ordinal) &&
              referenceFirst.Output.Contains("`result`: boolean (optional).", StringComparison.Ordinal) &&
              referenceFirst.Output.Contains(exactDigest, StringComparison.Ordinal),
            "v2 reference Skill is deterministic and contains only the exact tool, typed scalar allowlists, and exact manifest-byte digest");
        check(!referenceFirst.Output.Contains("127.0.0.1", StringComparison.Ordinal) &&
              !referenceFirst.Output.Contains("private-fixture-server", StringComparison.Ordinal) &&
              !referenceFirst.Output.Contains("source-private", StringComparison.Ordinal) &&
              !referenceFirst.Output.Contains("instructions-marker", StringComparison.Ordinal) &&
              !referenceFirst.Output.Contains("server description", StringComparison.OrdinalIgnoreCase) &&
              referenceFirst.Output.Contains("owner-private per-client", StringComparison.Ordinal) &&
              referenceFirst.Output.Contains("revalidate", StringComparison.Ordinal),
            "reference Skill excludes URI and untrusted/private metadata while stating independent grant and runtime revalidation requirements");
        var unusualName = "__" + new string('A', 60) + "--";
        await File.WriteAllBytesAsync(referencePath, CreateReferenceManifest(toolName: unusualName));
        var unusualSkill = await GenerateReferenceAsync(referencePath);
        var unusualSlug = unusualSkill.Output.Split('\n').ElementAtOrDefault(1)?.Replace("name: ", "", StringComparison.Ordinal);
        check(unusualSkill.Code == 0 && unusualSlug is { Length: <= 64 } && !unusualSlug.Contains("--", StringComparison.Ordinal) &&
              !unusualSlug.EndsWith('-') && unusualSkill.Output.Contains("`" + unusualName + "`", StringComparison.Ordinal),
            "maximum-length safe tool names receive portable stable slugs while retaining exact tool identity");
        await File.WriteAllBytesAsync(referencePath, referenceBytes);
        var referenceSkillPath = Path.GetFullPath(Path.Combine(root, "SKILL-reference.md"));
        await File.WriteAllTextAsync(referenceSkillPath, referenceFirst.Output, new UTF8Encoding(false));
        check((await CheckReferenceAsync(referencePath, referenceSkillPath)).Code == 0,
            "exact generated reference Skill passes the bounded strict UTF-8 checker");
        await File.WriteAllBytesAsync(referencePath, CreateReferenceManifest(uri: "http://127.0.0.1:45679/mcp"));
        check((await CheckReferenceAsync(referencePath, referenceSkillPath)).Code != 0,
            "same reviewed schema with a different exact manifest identity fails drift check");
        await File.WriteAllBytesAsync(referencePath, CreateReferenceManifest(version: 1));
        check((await GenerateReferenceAsync(referencePath)).Code != 0,
            "v1 inventory-only MCP manifest cannot generate a Skill");
        await File.WriteAllBytesAsync(referencePath, CreateReferenceManifest(tamperSchemaDigest: true));
        check((await GenerateReferenceAsync(referencePath)).Code != 0,
            "tampered v2 schema digest fails the strict manifest reader");
        await File.WriteAllBytesAsync(referencePath, CreateReferenceManifest(unsupportedType: true));
        check((await GenerateReferenceAsync(referencePath)).Code != 0,
            "unsupported nested schema data cannot enter generated Skill output");
        await File.WriteAllBytesAsync(referencePath, CreateReferenceManifest(credentialField: true));
        check((await GenerateReferenceAsync(referencePath)).Code != 0,
            "credential-like input field is refused by reviewed runtime eligibility");
        await File.WriteAllBytesAsync(referencePath, CreateReferenceManifest(uri: "http://localhost:45678/mcp"));
        check((await GenerateReferenceAsync(referencePath)).Code != 0,
            "unsafe endpoint URI fails the strict v2 manifest reader without network access");
        await File.WriteAllBytesAsync(referencePath, CreateReferenceManifest(permissionsGranted: true));
        check((await GenerateReferenceAsync(referencePath)).Code != 0,
            "manifest claiming an existing permission grant is denied by strict reviewed eligibility");
        await File.WriteAllBytesAsync(referencePath, referenceBytes);
        check((await GenerateReferenceAsync(root)).Code != 0,
            "special directory manifest input is refused by the bounded regular-file reader");
        if (OperatingSystem.IsLinux())
        {
            var specialManifestPath = Path.GetFullPath(Path.Combine(root, "special-reference.json"));
            File.CreateSymbolicLink(specialManifestPath, referencePath);
            check((await GenerateReferenceAsync(specialManifestPath)).Code != 0,
                "special reparse-point manifest input is refused by the bounded regular-file reader");
        }
        var invalidUtf8Skill = Path.GetFullPath(Path.Combine(root, "invalid-utf8-SKILL.md"));
        await File.WriteAllBytesAsync(invalidUtf8Skill, [0xC3, 0x28]);
        check((await CheckReferenceAsync(referencePath, invalidUtf8Skill)).Code == 2,
            "reference checker rejects invalid UTF-8 without normalizing drift");

        foreach (var cli in new[] { "gh", "dotnet", "dotnet-version", "git-metadata" })
        {
            check(GeneratedMcpContract.TryCreate(cli, out var expectedContract) && expectedContract is not null, "canonical reviewed contract exists");
            var canonicalTool = expectedContract!.CreateTool();
            var mcpFirst = await GenerateMcpAsync(cli);
            var mcpSecond = await GenerateMcpAsync(cli);
            check(mcpFirst.Code == 0 && mcpSecond.Code == 0 && mcpFirst.Output == mcpSecond.Output &&
                  mcpFirst.Output.Contains("name: mcp-" + cli, StringComparison.Ordinal) &&
                  mcpFirst.Output.Contains("`" + canonicalTool.Name + "`", StringComparison.Ordinal) &&
                  mcpFirst.Output.Contains(canonicalTool.InputSchema.GetRawText().Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal) &&
                  mcpFirst.Output.Contains(canonicalTool.OutputSchema!.Value.GetRawText().Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal) &&
                  mcpFirst.Output.Contains("explicit consent", StringComparison.Ordinal) &&
                  mcpFirst.Output.Contains("Input schema:", StringComparison.Ordinal) &&
                  mcpFirst.Output.Contains("Output schema:", StringComparison.Ordinal) &&
                  !mcpFirst.Output.Contains("catalogPath", StringComparison.OrdinalIgnoreCase) &&
                  !mcpFirst.Output.Contains("grantsPath", StringComparison.OrdinalIgnoreCase) &&
                  !mcpFirst.Output.Contains("GITHUB_TOKEN", StringComparison.OrdinalIgnoreCase),
                $"generated {cli} MCP Skill is deterministic, names the canonical tool and schema, and omits credentials and local authorization paths");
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

    private static async Task<(int Code, string Output)> GenerateReferenceAsync(string manifestPath)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await BridgeCommand.RunAsync(["generate", "skill", "mcp-reference", manifestPath],
            TextReader.Null, false, output, error);
        return (code, output.ToString());
    }

    private static async Task<(int Code, string Output)> CheckReferenceAsync(string manifestPath, string skillPath)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await BridgeCommand.RunAsync(["generate", "skill", "check-mcp-reference", manifestPath, skillPath],
            TextReader.Null, false, output, error);
        return (code, output.ToString());
    }

    private static byte[] CreateReferenceManifest(string uri = "http://127.0.0.1:45678/mcp", int version = 2,
        bool tamperSchemaDigest = false, bool unsupportedType = false, bool credentialField = false,
        bool permissionsGranted = false, string toolName = "reference_tool")
    {
        var inputProperty = credentialField ? "api_key" : "query";
        using var input = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{\"" + inputProperty +
            "\":{\"type\":\"string\"},\"count\":{\"type\":\"integer\"}},\"required\":[\"" +
            inputProperty + "\"],\"additionalProperties\":false}");
        using var output = JsonDocument.Parse(unsupportedType
            ? "{\"type\":\"object\",\"properties\":{\"result\":{\"type\":\"array\"}},\"additionalProperties\":false}"
            : "{\"type\":\"object\",\"properties\":{\"result\":{\"type\":\"boolean\"}},\"additionalProperties\":false}");
        var inDefinition = input.RootElement.Clone();
        var outDefinition = output.RootElement.Clone();
        var inShape = McpReferenceImport.TryReadShape(inDefinition, true, out var parsedInput) ? parsedInput :
            new McpReferenceShape([new(inputProperty, "string"), new("count", "integer")], [inputProperty]);
        var outShape = unsupportedType ? new McpReferenceShape([new("result", "array")], []) :
            new McpReferenceShape([new("result", "boolean")], []);
        var schemaHash = tamperSchemaDigest ? new string('0', 64) : McpReferenceImport.HashSchemaPair(inDefinition, outDefinition);
        var review = new McpReferenceReview("inventory-only", uri, "private-fixture-server", "1.0",
            toolName, true, false, schemaHash, McpReferenceImport.HashSchema(inDefinition),
            McpReferenceImport.HashSchema(outDefinition), inShape, outShape, permissionsGranted)
        {
            InputSchemaDefinition = inDefinition,
            OutputSchemaDefinition = outDefinition
        };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        if (version == 1)
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                version,
                review = new
                {
                    review.Trust, review.Uri, review.ServerName, review.ServerVersion, review.ToolName,
                    review.ReadOnlyHint, review.DestructiveHint, review.SchemaSha256, review.InputSchemaSha256,
                    review.OutputSchemaSha256, review.InputSchema, review.OutputSchema, review.PermissionsGranted
                }
            }, options);
        return JsonSerializer.SerializeToUtf8Bytes(new McpReferenceManifest(version, review), options);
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
