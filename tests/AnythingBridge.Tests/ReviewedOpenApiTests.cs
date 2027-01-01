using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnythingBridge;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AnythingBridge.Tests;

internal static class ReviewedOpenApiTests
{
    private const string HiddenValue = "fixture-hidden-value-not-a-secret";
    private const string ApiEnvironmentValue = "fixture-process-value-not-a-secret";

    internal static Task RunContractOnlyAsync(Action<bool, string> check, string root) =>
        VerifyClosedReviewAsync(check, root);

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        var root = Path.GetFullPath(Path.Combine(testRoot, "reviewed-openapi-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        root = HttpReceiptRecoveryTests.ResolvePhysicalPath(root);
        try
        {
            await VerifyClosedReviewAsync(check, root);
            await VerifySpecialFilesAsync(check, root);
            await VerifyCliAndGrantAsync(check, root);
            await VerifyMcpStdioAsync(check, root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task VerifyClosedReviewAsync(Action<bool, string> check, string root)
    {
        var specPath = Path.GetFullPath(Path.Combine(root, "review-spec.json"));
        var contractPath = Path.GetFullPath(Path.Combine(root, "review-contract.json"));
        await File.WriteAllTextAsync(specPath, ValidSpec(), new UTF8Encoding(false));
        var origin = "http://127.0.0.1:18081/api";
        var specBytes = await File.ReadAllBytesAsync(specPath);
        check(OpenApiLocalFiles.TryGetCanonicalPath(specPath, mustExist: true, out var canonicalSpec) && canonicalSpec == specPath,
            "review source path is canonical and local");
        var fixedLegacy = new OpenApiReviewedContract(1, "reviewed-read-only", "/fixture/spec.json", new string('a', 64),
            "3.1.0", "Fixture", "1", "read", "Read", "GET", "/items", "http://127.0.0.1:18081",
            [new OpenApiReviewedParameter("q", "query", "string", false)], ["id"],
            new OpenApiReviewedShape(["id"], [new OpenApiReviewedProperty("id", "string")]),
            [new OpenApiReviewedError(404, new OpenApiReviewedShape([], [new OpenApiReviewedProperty("message", "string")]))],
            DateTimeOffset.Parse("2026-01-02T03:04:05Z"));
        check(ReviewedOpenApiContractStore.Digest(fixedLegacy) ==
              "b31171c48a28581d12b926584d6f488a3ad1d92216a12eab28681d87b879428d",
            "v1 canonical contract and execution-grant hash remain byte-for-byte stable");
        check(ReviewedOpenApiContractStore.TryReview(specPath, specBytes, "readItem", origin, ["id", "label"],
                  DateTimeOffset.Parse("2026-01-02T03:04:05Z"), out var legacyContract) &&
              legacyContract?.Version == 1 &&
              !Encoding.UTF8.GetString(ReviewedOpenApiContractStore.CanonicalBytes(legacyContract)).Contains("\"enum\"", StringComparison.Ordinal),
            "strict review accepts the selected typed local operation");

        var enumSpec = Mutate(ValidSpec(), node =>
        {
            node["paths"]!["/items/{itemId}"]!["get"]!["parameters"]![1]!["schema"]!["type"] = "string";
            node["paths"]!["/items/{itemId}"]!["get"]!["parameters"]![1]!["schema"]!["enum"] =
                new JsonArray("small", "large");
        });
        await File.WriteAllTextAsync(specPath, enumSpec, new UTF8Encoding(false));
        var enumBytes = await File.ReadAllBytesAsync(specPath);
        check(ReviewedOpenApiContractStore.TryReview(specPath, enumBytes, "readItem", origin, ["id", "label"],
                  DateTimeOffset.UtcNow, out var enumContract) && enumContract?.Version == 2 &&
              enumContract.Parameters.Single(parameter => parameter.Name == "limit").Enum!
                  .SequenceEqual(["small", "large"]) &&
              enumContract.InputSchema().GetProperty("properties").GetProperty("limit").GetProperty("enum")
                  .EnumerateArray().Select(value => value.GetString()).SequenceEqual(["small", "large"]),
            "review accepts a bounded query string enum in a source-bound v2 contract");
        check(enumContract is not null && ReviewedSkillGenerator.TryRender(enumContract, out var enumSkill) &&
              enumSkill.Contains("allowed values: `small`, `large`", StringComparison.Ordinal),
            "generated Skill documentation lists the exact reviewed enum values");
        var enumReview = await RunCommandAsync(
            ["openapi", "review", specPath, "readItem", origin, "id,label", contractPath, "--confirm"]);
        var currentEnumContract = await ReviewedOpenApiContractStore.ReadCurrentAsync(contractPath);
        check(enumReview.ExitCode == 0 && currentEnumContract?.Version == 2 &&
              currentEnumContract.Parameters.Single(parameter => parameter.Name == "limit").Enum!
                  .SequenceEqual(["small", "large"]),
            "serialized v2 contract reloads only against the same reviewed source and enum");
        using (var accepted = JsonDocument.Parse("{\"itemId\":\"item-1\",\"limit\":\"small\"}"))
        using (var rejected = JsonDocument.Parse("{\"itemId\":\"item-1\",\"limit\":\"other\"}"))
            check(enumContract is not null && ReviewedOpenApiExecutor.TryReadArguments(enumContract, accepted.RootElement, out _) &&
                  !ReviewedOpenApiExecutor.TryReadArguments(enumContract, rejected.RootElement, out _),
                "enum membership accepts reviewed values and rejects out-of-enum input before request construction");
        await File.WriteAllTextAsync(specPath, ValidSpec(), new UTF8Encoding(false));

        var review = await RunCommandAsync(
            ["openapi", "review", specPath, "readItem", origin, "id,label", contractPath, "--confirm"]);
        check(review.ExitCode == 0, "operator review creates one executable contract for the closed OpenAPI subset: " + review.Error);
        using (var document = JsonDocument.Parse(await File.ReadAllBytesAsync(contractPath)))
        {
            var contract = document.RootElement;
            check(contract.GetProperty("version").GetInt32() == 1 &&
                  contract.GetProperty("trust").GetString() == "reviewed-read-only" &&
                  contract.GetProperty("specSha256").GetString() is { Length: 64 } &&
                  contract.GetProperty("operationId").GetString() == "readItem" &&
                  contract.GetProperty("method").GetString() == "GET" &&
                  contract.GetProperty("origin").GetString() == origin &&
                  contract.GetProperty("sourcePath").GetString() == specPath &&
                  contract.GetProperty("allowedResponseFields").EnumerateArray()
                      .Select(field => field.GetString()).SequenceEqual(["id", "label"]) &&
                  contract.GetProperty("response").GetProperty("properties").EnumerateArray()
                      .Any(property => property.GetProperty("name").GetString() == "label" &&
                                       property.GetProperty("type").GetString() == "string") &&
                  contract.GetProperty("errorResponses").EnumerateArray()
                      .Any(error => error.GetProperty("status").GetInt32() == 404 &&
                                    error.GetProperty("response").GetProperty("properties").GetArrayLength() == 1),
                "reviewed contract pins version, hash, operation, origin, scalar result shape, and declared errors");
        }

        foreach (var badOrigin in new[]
                 {
                     "http://localhost:18081",
                     "http://127.0.0.2:18081",
                     "http://127.0.0.1/api",
                     "https://127.0.0.1:18081",
                     "http://example.invalid:18081"
                 })
        {
            var denied = await RunCommandAsync(
                ["openapi", "review", specPath, "readItem", badOrigin, "id,label", contractPath, "--confirm"]);
            check(denied.ExitCode != 0, "review rejects a nonliteral, incorrect, non-HTTP, or unpinned origin");
        }

        var unsupportedSpecs = new List<(string Spec, string Reason)>
        {
            (Mutate(ValidSpec(), rootNode => rootNode["paths"]!["/items/{itemId}"]!["get"]!["security"] = new JsonArray()), "security declarations"),
            (Mutate(ValidSpec(), rootNode => rootNode["components"] = new JsonObject { ["securitySchemes"] = new JsonObject() }), "security schemes"),
            (Mutate(ValidSpec(), rootNode => rootNode["paths"]!["/items/{itemId}"]!["get"]!["parameters"]![0]!["in"] = "header"), "header parameters"),
            (Mutate(ValidSpec(), rootNode => rootNode["paths"]!["/items/{itemId}"]!["get"]!["responses"]!["200"]!["headers"] = new JsonObject()), "response headers"),
            (Mutate(ValidSpec(), rootNode => rootNode["paths"]!["/items/{itemId}"]!["get"]!["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["properties"]!["label"] = new JsonObject { ["$ref"] = "#/components/schemas/Label" }), "references"),
            (Mutate(ValidSpec(), rootNode => rootNode["paths"]!["/items/{itemId}"]!["get"]!["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["properties"]!["password"] = new JsonObject { ["type"] = "string" }), "sensitive response fields"),
            (Mutate(ValidSpec(), rootNode => rootNode["paths"]!["/items/{itemId}"]!["get"]!["requestBody"] = new JsonObject()), "request bodies"),
            (Mutate(ValidSpec(), rootNode => rootNode["paths"]!["/items/{itemId}"]!["post"] = new JsonObject()), "non-GET operations"),
            (Mutate(ValidSpec(), rootNode => rootNode["paths"]!["/items/{itemId}"]!["get"]!["responses"]!["404"]!.AsObject().Remove("content")), "missing typed error responses"),
            (Mutate(ValidSpec(), rootNode => rootNode["paths"]!["/items/{itemId}"]!["get"]!["parameters"]![0]!["schema"]!["type"] = "object"), "nonscalar request parameters")
        };
        unsupportedSpecs.AddRange(new[]
        {
            (Mutate(ValidSpec(), node => node["paths"]!["/items/{itemId}"]!["get"]!["parameters"]![1]!["schema"]!["enum"] = new JsonArray("small", "small")), "duplicate enum values"),
            (Mutate(ValidSpec(), node => node["paths"]!["/items/{itemId}"]!["get"]!["parameters"]![1]!["schema"]!["enum"] = new JsonArray("small", 3)), "malformed enum values"),
            (Mutate(ValidSpec(), node => node["paths"]!["/items/{itemId}"]!["get"]!["parameters"]![1]!["schema"]!["enum"] = new JsonArray(Enumerable.Range(0, 17).Select(value => (JsonNode?)JsonValue.Create("v" + value)).ToArray())), "oversized enum"),
            (Mutate(ValidSpec(), node => node["paths"]!["/items/{itemId}"]!["get"]!["parameters"]![1]!["schema"]!["enum"] = new JsonArray("bad\nvalue")), "control character enum value"),
            (Mutate(ValidSpec(), node => node["paths"]!["/items/{itemId}"]!["get"]!["parameters"]![0]!["schema"]!["enum"] = new JsonArray("small")), "path parameter enum"),
            (Mutate(ValidSpec(), node => node["paths"]!["/items/{itemId}"]!["get"]!["parameters"]![1]!["schema"]!["minimum"] = 1), "unsupported scalar constraints")
        });
        foreach (var (spec, reason) in unsupportedSpecs)
        {
            await File.WriteAllTextAsync(specPath, spec, new UTF8Encoding(false));
            var fields = reason == "sensitive response fields" ? "password" : "id,label";
            var denied = await RunCommandAsync(
                ["openapi", "review", specPath, "readItem", origin, fields, contractPath, "--confirm"]);
            check(denied.ExitCode != 0, $"review rejects {reason} instead of interpreting it");
        }

        await File.WriteAllTextAsync(specPath,
            new string(' ', OpenApiReadOnlyCatalog.MaximumDocumentBytes + 1), new UTF8Encoding(false));
        var oversized = await RunCommandAsync(
            ["openapi", "review", specPath, "readItem", origin, "id,label", contractPath, "--confirm"]);
        check(oversized.ExitCode != 0, "review rejects an oversized schema before parsing it");
    }

    private static async Task VerifySpecialFilesAsync(Action<bool, string> check, string root)
    {
        var bounded = Path.GetFullPath(Path.Combine(root, "bounded.bin"));
        await File.WriteAllBytesAsync(bounded, [1, 2, 3]);
        check((await OpenApiLocalFiles.ReadBoundedAsync(bounded, 3, CancellationToken.None)).SequenceEqual(new byte[] { 1, 2, 3 }),
            "OpenAPI bounded read accepts a regular file exactly at its byte limit");
        var overLimit = false;
        try { await OpenApiLocalFiles.ReadBoundedAsync(bounded, 2, CancellationToken.None); }
        catch (InvalidDataException) { overLimit = true; }
        check(overLimit, "OpenAPI bounded read rejects a regular file above its byte limit");

        var replaced = Path.GetFullPath(Path.Combine(root, "replacement.bin"));
        var retained = Path.GetFullPath(Path.Combine(root, "replacement-retained.bin"));
        await File.WriteAllBytesAsync(replaced, [7, 7, 7]);
        var substitute = Path.GetFullPath(Path.Combine(root, "replacement-new.bin"));
        await File.WriteAllBytesAsync(substitute, [8, 8, 8]);
        var replacementDenied = false;
        var replacedAtSeam = false;
        try
        {
            await OpenApiLocalFiles.ReadBoundedAsync(replaced, 3, CancellationToken.None, () =>
            {
                File.Move(replaced, retained);
                File.Move(substitute, replaced);
                replacedAtSeam = true;
            });
        }
        catch (IOException) { replacementDenied = true; }
        check(replacedAtSeam && replacementDenied &&
              (await File.ReadAllBytesAsync(retained)).SequenceEqual(new byte[] {7, 7, 7}),
            "OpenAPI bounded read rejects same-length replacement at the identity/open boundary");

        var target = Path.GetFullPath(Path.Combine(root, "symlink-target"));
        var link = Path.GetFullPath(Path.Combine(root, "symlink-control"));
        await File.WriteAllBytesAsync(target, [1]);
        try
        {
            File.CreateSymbolicLink(link, target);
            check(!OpenApiLocalFiles.TryGetCanonicalPath(link, mustExist: true, out _) &&
                  !OpenApiLocalFiles.IsProtectedFile(link), "OpenAPI control files reject symbolic links");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or PlatformNotSupportedException or IOException) { }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var fifo = Path.GetFullPath(Path.Combine(root, "control.fifo"));
        if (NativeMkfifo(fifo, Convert.ToUInt32("600", 8)) != 0)
            throw new InvalidOperationException("Cannot create inert FIFO.");
        var denied = !OpenApiLocalFiles.TryGetCanonicalPath(fifo, mustExist: true, out _) &&
                     !OpenApiLocalFiles.IsProtectedFile(fifo);
        check(denied, "Unix OpenAPI control files reject FIFO before opening");
        if (!denied) return;
        var read = OpenApiLocalFiles.ReadBoundedAsync(fifo, 8192, CancellationToken.None);
        var completed = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(2)));
        check(completed == read && await ReadWasDeniedAsync(read),
            "Unix OpenAPI bounded read rejects a FIFO without blocking");
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int NativeMkfifo(string path, uint mode);

    private static async Task<bool> ReadWasDeniedAsync(Task<byte[]> read)
    {
        try { await read; return false; }
        catch (IOException) { return true; }
    }

    private static async Task VerifyCliAndGrantAsync(Action<bool, string> check, string root)
    {
        await using var redirectTarget = new LocalHttpFixture((_, _) =>
            new FixtureResponse(200, "{\"id\":\"redirect-target\",\"label\":\"must-not-follow\"}"));
        await using var api = new LocalHttpFixture((requestPath, _) =>
        {
            if (requestPath.StartsWith("/api/items/", StringComparison.Ordinal))
            {
                if (requestPath.Contains("/redirect", StringComparison.Ordinal))
                    return new FixtureResponse(302, "{\"message\":\"redirect body\"}",
                        $"http://127.0.0.1:{redirectTarget.Port}/target");
                if (requestPath.Contains("/missing", StringComparison.Ordinal))
                    return new FixtureResponse(404, "{\"message\":\"" + HiddenValue + "\"}");
                if (requestPath.Contains("/bad-type", StringComparison.Ordinal))
                    return new FixtureResponse(200, "{\"id\":\"item-1\",\"label\":7}");
                if (requestPath.Contains("/wrong-content-type", StringComparison.Ordinal))
                    return new FixtureResponse(200, "{\"id\":\"item-1\",\"label\":\"typed-json\"}",
                        ContentType: "text/plain");
                if (requestPath.Contains("/oversized", StringComparison.Ordinal))
                    return new FixtureResponse(200, "{\"label\":\"" + new string('x', ReviewedOpenApiContractStore.MaximumResponseBytes + 32) + "\"}");
                return new FixtureResponse(200,
                    "{\"id\":\"item-1\",\"label\":\"safe-label\",\"count\":3,\"token\":\"" + HiddenValue + "\"}");
            }
            return new FixtureResponse(404, "{\"message\":\"" + HiddenValue + "\"}");
        });
        var specPath = Path.GetFullPath(Path.Combine(root, "cli-spec.json"));
        var contractPath = Path.GetFullPath(Path.Combine(root, "cli-contract.json"));
        var grantPath = Path.GetFullPath(Path.Combine(root, "cli-grant.json"));
        await File.WriteAllTextAsync(specPath, ValidSpec(), new UTF8Encoding(false));
        var origin = $"http://127.0.0.1:{api.Port}/api";
        var reviewed = await RunCommandAsync(
            ["openapi", "review", specPath, "readItem", origin, "id,label", contractPath, "--confirm"]);
        check(reviewed.ExitCode == 0, "CLI review stores the source-bound contract separately from grants");

        var parameters = """{"itemId":"item-1","limit":3,"includeMeta":true}""";
        var noGrant = await RunCommandAsync(["openapi", "call", contractPath, grantPath], parameters);
        check(noGrant.ExitCode != 0 && api.RequestCount == 0,
            "absent data-plane grant denies CLI dispatch before local HTTP");

        var expiry = DateTimeOffset.UtcNow.AddMinutes(20).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var granted = await RunCommandAsync(
            ["openapi", "grant", contractPath, grantPath, expiry, "--confirm"]);
        check(granted.ExitCode == 0 && api.RequestCount == 0,
            "explicit grant binds one reviewed contract and never dispatches an API operation");

        var success = await RunCliProcessAsync(
            ["openapi", "call", contractPath, grantPath], parameters, root);
        check(success.ExitCode == 0 && success.Output.Contains("safe-label", StringComparison.Ordinal) &&
              success.Output.Contains("item-1", StringComparison.Ordinal) &&
              !success.Output.Contains("count", StringComparison.OrdinalIgnoreCase) &&
              !success.Output.Contains("token", StringComparison.OrdinalIgnoreCase) &&
              !success.Output.Contains(HiddenValue, StringComparison.Ordinal) && api.RequestCount == 1,
            "CLI executes one GET and returns only reviewed response fields");
        check(api.Requests.TryPeek(out var request) &&
              request.StartsWith("GET /api/items/item-1?", StringComparison.Ordinal) &&
              request.Contains("limit=3", StringComparison.Ordinal) &&
              request.Contains("includeMeta=true", StringComparison.Ordinal) &&
              !request.Contains("Authorization:", StringComparison.OrdinalIgnoreCase) &&
              !request.Contains("Cookie:", StringComparison.OrdinalIgnoreCase) &&
              !request.Contains("Content-Length:", StringComparison.OrdinalIgnoreCase),
            "HTTP dispatch pins the exact path and query and sends no inherited credentials");

        foreach (var invalidParameters in new[]
                 {
                     "{}",
                     """{"itemId":7,"limit":3}""",
                     """{"itemId":"item-1","limit":"3"}""",
                     """{"itemId":"item-1","limit":3,"extra":"value"}""",
                     """{"itemId":"..","limit":3}"""
                 })
        {
            var denied = await RunCommandAsync(["openapi", "call", contractPath, grantPath], invalidParameters);
            check(denied.ExitCode != 0 && api.RequestCount == 1,
                "invalid or extra CLI parameters are denied before HTTP dispatch");
        }

        var validContract = await File.ReadAllBytesAsync(contractPath);
        foreach (var field in new[] { "specSha256", "openApiVersion", "operationId", "allowedResponseFields" })
        {
            var malformed = JsonNode.Parse(validContract)!.AsObject();
            malformed[field] = field == "allowedResponseFields" ? new JsonArray((JsonNode?)null) : null;
            await File.WriteAllTextAsync(contractPath, malformed.ToJsonString(), new UTF8Encoding(false));
            try
            {
                var denial = await RunCommandAsync(["openapi", "call", contractPath, grantPath], parameters);
                check(denial.ExitCode != 0 && denial.Output.Length == 0 && api.RequestCount == 1,
                    "malformed reviewed contract null field denies without throwing: " + field);
            }
            catch (Exception)
            {
                check(false, "malformed reviewed contract null field denies without throwing: " + field);
            }
            finally { await File.WriteAllBytesAsync(contractPath, validContract); }
        }

        var badType = await RunCommandAsync(["openapi", "call", contractPath, grantPath],
            """{"itemId":"bad-type","limit":3}""");
        check(badType.ExitCode != 0 && badType.Output.Length == 0 && api.RequestCount == 2,
            "response fields that violate their reviewed JSON types are not returned");

        var wrongContentType = await RunCommandAsync(["openapi", "call", contractPath, grantPath],
            """{"itemId":"wrong-content-type","limit":3}""");
        check(wrongContentType.ExitCode != 0 && wrongContentType.Output.Length == 0 && api.RequestCount == 3,
            "response content must use the reviewed application/json media type");

        var error = await RunCommandAsync(["openapi", "call", contractPath, grantPath],
            """{"itemId":"missing","limit":3}""");
        check(error.ExitCode != 0 && !error.Output.Contains(HiddenValue, StringComparison.Ordinal) &&
              !error.Error.Contains(HiddenValue, StringComparison.Ordinal) && api.RequestCount == 4,
            "typed API error bodies are discarded and never reach CLI output");

        var redirect = await RunCommandAsync(["openapi", "call", contractPath, grantPath],
            """{"itemId":"redirect","limit":3}""");
        check(redirect.ExitCode != 0 && redirectTarget.RequestCount == 0 && api.RequestCount == 5 &&
              !redirect.Output.Contains("must-not-follow", StringComparison.Ordinal),
            "redirect responses fail closed without following the target");

        var oversized = await RunCommandAsync(["openapi", "call", contractPath, grantPath],
            """{"itemId":"oversized","limit":3}""");
        check(oversized.ExitCode != 0 && oversized.Output.Length == 0 && api.RequestCount == 6,
            "oversized API response is rejected without exposing body bytes");

        var revoke = await RunCommandAsync(["openapi", "revoke", grantPath, "--confirm"]);
        var revoked = await RunCommandAsync(["openapi", "call", contractPath, grantPath], parameters);
        check(revoke.ExitCode == 0 && revoked.ExitCode != 0 && api.RequestCount == 6,
            "revoked grants deny later dispatches before HTTP");

        var expiredGrant = Path.GetFullPath(Path.Combine(root, "expired-grant.json"));
        var activeGrant = await RunCommandAsync(
            ["openapi", "grant", contractPath, expiredGrant, expiry, "--confirm"]);
        if (activeGrant.ExitCode == 0)
        {
            var grantDocument = JsonNode.Parse(await File.ReadAllTextAsync(expiredGrant))!.AsObject();
            grantDocument["expiresUtc"] = DateTimeOffset.UtcNow.AddMinutes(-1)
                .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
            await File.WriteAllTextAsync(expiredGrant, grantDocument.ToJsonString(), new UTF8Encoding(false));
        }
        var expired = await RunCommandAsync(["openapi", "call", contractPath, expiredGrant], parameters);
        check(activeGrant.ExitCode == 0 && expired.ExitCode != 0 && api.RequestCount == 6,
            "expired grants deny dispatch before HTTP");

        var driftGrant = Path.GetFullPath(Path.Combine(root, "drift-grant.json"));
        var driftReview = await RunCommandAsync(
            ["openapi", "review", specPath, "readItem", origin, "id,label", contractPath, "--confirm"]);
        var driftGrantResult = await RunCommandAsync(
            ["openapi", "grant", contractPath, driftGrant, expiry, "--confirm"]);
        await File.WriteAllTextAsync(specPath, ValidSpec().Replace("safe fixture item", "changed fixture item", StringComparison.Ordinal), new UTF8Encoding(false));
        var drift = await RunCommandAsync(["openapi", "call", contractPath, driftGrant], parameters);
        check(driftReview.ExitCode == 0 && driftGrantResult.ExitCode == 0 && drift.ExitCode != 0 &&
              api.RequestCount == 6,
            "source schema drift invalidates the reviewed contract before dispatch");
    }

    private static async Task VerifyMcpStdioAsync(Action<bool, string> check, string root)
    {
        await using var api = new LocalHttpFixture((_, _) => new FixtureResponse(200,
            "{\"id\":\"mcp-item\",\"label\":\"mcp-safe\",\"count\":4,\"token\":\"" + HiddenValue + "\"}"));
        var specPath = Path.GetFullPath(Path.Combine(root, "mcp-spec.json"));
        var contractPath = Path.GetFullPath(Path.Combine(root, "mcp-contract.json"));
        var grantPath = Path.GetFullPath(Path.Combine(root, "mcp-grant.json"));
        var origin = $"http://127.0.0.1:{api.Port}/api";
        await File.WriteAllTextAsync(specPath, ValidSpec(), new UTF8Encoding(false));
        var expiry = DateTimeOffset.UtcNow.AddMinutes(20).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        check((await RunCommandAsync(["openapi", "review", specPath, "readItem", origin, "id,label", contractPath, "--confirm"])).ExitCode == 0 &&
              (await RunCommandAsync(["openapi", "grant", contractPath, grantPath, expiry, "--confirm"])).ExitCode == 0,
            "MCP fixture uses a separately reviewed and granted operation");
        var generatedSkill = await RunCommandAsync(["generate", "skill", "openapi", contractPath]);
        check(generatedSkill.ExitCode == 0 &&
              generatedSkill.Output.Contains("- `openapi_readItem`", StringComparison.Ordinal) &&
              generatedSkill.Output.Contains("- `itemId`: string", StringComparison.Ordinal) &&
              generatedSkill.Output.Contains("- `id`: string", StringComparison.Ordinal) &&
              generatedSkill.Output.Contains("- `label`: string", StringComparison.Ordinal) &&
              !generatedSkill.Output.Contains("- `token`:", StringComparison.Ordinal),
            "the same reviewed MCP fixture contract generates the declared tool and allowed fields");

        var oversizedPing = "{\"jsonrpc\":\"2.0\",\"id\":91,\"method\":\"ping\",\"params\":{\"padding\":\"" +
                            new string('x', BoundedMcpStdioInputStream.MaximumFrameBytes) + "\"}}\n";
        var trailingPing = "{\"jsonrpc\":\"2.0\",\"id\":92,\"method\":\"ping\"}\n";
        var rejected = await RunCliProcessAsync(
            ["serve-stdio-openapi", contractPath, grantPath, "--confirm"], oversizedPing + trailingPing, root);
        check(rejected.ExitCode == 1 && rejected.Output.Length == 0 && api.RequestCount == 0,
            "reviewed OpenAPI stdio rejects an oversized JSON-RPC frame before SDK parsing and emits no reply");

        var launcherDenied = await RunCliProcessAsync(
            ["serve-stdio-openapi", contractPath, grantPath], "", root);
        check(launcherDenied.ExitCode == 2 && api.RequestCount == 0,
            "MCP launcher requires separate operator confirmation and does not grant API execution");

        var cliAssembly = Path.GetFullPath(typeof(BridgeCommand).Assembly.Location);
        var testAssembly = Path.GetFullPath(typeof(ReviewedOpenApiTests).Assembly.Location);
        var host = FindDotnetHost();
        var stderr = new ConcurrentQueue<string>();
        var environment = new Dictionary<string, string?>();
        AddIfPresent(environment, "PATH", Environment.GetEnvironmentVariable("PATH"));
        AddIfPresent(environment, "DOTNET_ROOT", Environment.GetEnvironmentVariable("DOTNET_ROOT"));
        AddIfPresent(environment, "SystemRoot", Environment.GetEnvironmentVariable("SystemRoot"));
        AddIfPresent(environment, "TEMP", Environment.GetEnvironmentVariable("TEMP"));
        AddIfPresent(environment, "TMP", Environment.GetEnvironmentVariable("TMP"));
        environment["HTTP_PROXY"] = "http://127.0.0.1:9";
        environment["HTTPS_PROXY"] = "http://127.0.0.1:9";
        environment["NO_PROXY"] = "";
        environment["no_proxy"] = "";
        environment["API_SECRET"] = ApiEnvironmentValue;
        var arguments = new[]
        {
            "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), cliAssembly,
            "serve-stdio-openapi", contractPath, grantPath, "--confirm"
        };
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = host,
            Arguments = arguments,
            WorkingDirectory = root,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = environment,
            StandardErrorLines = line => stderr.Enqueue(line),
            Name = "reviewed-openapi-local-fixture"
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        check(tools.Count == 1 && tools[0].ProtocolTool.Name == "openapi_readItem" &&
              tools[0].ProtocolTool.InputSchema.GetProperty("additionalProperties").ValueKind == JsonValueKind.False &&
              tools[0].ProtocolTool.Annotations is { ReadOnlyHint: true, DestructiveHint: false },
            "official MCP SDK stdio exposes exactly one closed read-only reviewed tool");
        var result = await client.CallToolAsync("openapi_readItem",
            new Dictionary<string, object?> { ["itemId"] = "mcp-item", ["limit"] = 2, ["includeMeta"] = true },
            cancellationToken: timeout.Token);
        check(result.IsError is not true && result.StructuredContent is { ValueKind: JsonValueKind.Object } data &&
              data.GetProperty("label").GetString() == "mcp-safe" &&
              !JsonSerializer.Serialize(result.StructuredContent).Contains(HiddenValue, StringComparison.Ordinal) &&
              api.RequestCount == 1,
            "official MCP tool executes the pinned local GET and returns only allowlisted fields");
        check(api.Requests.TryPeek(out var request) &&
              !request.Contains("Authorization:", StringComparison.OrdinalIgnoreCase) &&
              !request.Contains("Cookie:", StringComparison.OrdinalIgnoreCase) &&
              stderr.All(line => !line.Contains(ApiEnvironmentValue, StringComparison.Ordinal) &&
                                 !line.Contains(HiddenValue, StringComparison.Ordinal)),
            "stdio MCP dispatch forwards no inherited credential or raw response/error text");

        var revoke = await RunCommandAsync(["openapi", "revoke", grantPath, "--confirm"]);
        var denied = await client.CallToolAsync("openapi_readItem",
            new Dictionary<string, object?> { ["itemId"] = "mcp-item", ["limit"] = 2 },
            cancellationToken: timeout.Token);
        check(revoke.ExitCode == 0 && denied.IsError is true &&
              (await client.ListToolsAsync(cancellationToken: timeout.Token)).Count == 0 && api.RequestCount == 1,
            "MCP rechecks revocation after tool listing and denies before HTTP dispatch");
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunCommandAsync(
        string[] args, string input = "")
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await BridgeCommand.RunAsync(args, new StringReader(input),
            args.Length >= 2 && args[1] == "call", output, error);
        return (exitCode, output.ToString(), error.ToString());
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunCliProcessAsync(
        string[] args, string input, string workingDirectory)
    {
        var cliAssembly = Path.GetFullPath(typeof(BridgeCommand).Assembly.Location);
        var testAssembly = Path.GetFullPath(typeof(ReviewedOpenApiTests).Assembly.Location);
        var host = FindDotnetHost();
        using var process = new Process();
        var info = new ProcessStartInfo
        {
            FileName = host,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var key in info.Environment.Keys.ToArray()) info.Environment.Remove(key);
        AddIfPresent(info.Environment, "PATH", Environment.GetEnvironmentVariable("PATH"));
        AddIfPresent(info.Environment, "DOTNET_ROOT", Environment.GetEnvironmentVariable("DOTNET_ROOT"));
        AddIfPresent(info.Environment, "SystemRoot", Environment.GetEnvironmentVariable("SystemRoot"));
        AddIfPresent(info.Environment, "TEMP", Environment.GetEnvironmentVariable("TEMP"));
        AddIfPresent(info.Environment, "TMP", Environment.GetEnvironmentVariable("TMP"));
        info.Environment["DOTNET_NOLOGO"] = "1";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        info.Environment["HTTP_PROXY"] = "http://127.0.0.1:9";
        info.Environment["HTTPS_PROXY"] = "http://127.0.0.1:9";
        info.Environment["NO_PROXY"] = "";
        info.Environment["no_proxy"] = "";
        info.Environment["API_SECRET"] = ApiEnvironmentValue;
        foreach (var argument in new[]
                 {
                     "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
                     "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), cliAssembly
                 }.Concat(args))
            info.ArgumentList.Add(argument);
        process.StartInfo = info;
        if (!process.Start()) throw new InvalidOperationException("The local CLI fixture did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token);
        process.StandardInput.Close();
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await outputTask, await errorTask);
    }

    internal static string ValidSpec() => """
        {
          "openapi": "3.1.0",
          "info": { "title": "Local fixture", "version": "1" },
          "paths": {
            "/items/{itemId}": {
              "get": {
                "operationId": "readItem",
                "summary": "Read one local fixture item",
                "description": "safe fixture item",
                "parameters": [
                  { "name": "itemId", "in": "path", "required": true, "schema": { "type": "string" } },
                  { "name": "limit", "in": "query", "required": true, "schema": { "type": "integer" } },
                  { "name": "includeMeta", "in": "query", "required": false, "schema": { "type": "boolean" } }
                ],
                "responses": {
                  "200": {
                    "description": "Success",
                    "content": { "application/json": { "schema": {
                      "type": "object",
                      "additionalProperties": false,
                      "properties": {
                        "id": { "type": "string" },
                        "label": { "type": "string" },
                        "count": { "type": "integer" }
                      },
                      "required": ["id", "label"]
                    } } }
                  },
                  "404": {
                    "description": "Not found",
                    "content": { "application/json": { "schema": {
                      "type": "object",
                      "additionalProperties": false,
                      "properties": { "message": { "type": "string" } },
                      "required": ["message"]
                    } } }
                  }
                }
              }
            }
          }
        }
        """;

    private static string Mutate(string source, Action<JsonObject> mutate)
    {
        var root = JsonNode.Parse(source)!.AsObject();
        mutate(root);
        return root.ToJsonString();
    }

    private static string FindDotnetHost()
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(host) && File.Exists(host)) return Path.GetFullPath(host);
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory,
                OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new FileNotFoundException("The installed .NET host is unavailable to the MCP stdio fixture.");
    }

    private static void AddIfPresent(IDictionary<string, string?> environment, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) environment[key] = value;
    }

    private sealed record FixtureResponse(
        int Status, string Body, string? Location = null, string ContentType = "application/json");

    private sealed class LocalHttpFixture : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<string, string, FixtureResponse> _respond;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _server;

        internal LocalHttpFixture(Func<string, string, FixtureResponse> respond)
        {
            _respond = respond;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _server = Task.Run(ServeAsync);
        }

        internal int Port { get; }
        internal int RequestCount => Requests.Count;
        internal ConcurrentQueue<string> Requests { get; } = new();

        private async Task ServeAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
                    var requestLine = await reader.ReadLineAsync(_stop.Token);
                    if (requestLine is null) continue;
                    var headers = new StringBuilder();
                    for (var index = 0; index < 64; index++)
                    {
                        var line = await reader.ReadLineAsync(_stop.Token);
                        if (string.IsNullOrEmpty(line)) break;
                        headers.Append(line).Append('\n');
                    }
                    Requests.Enqueue(requestLine + "\n" + headers);
                    var parts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                    var result = parts.Length == 3
                        ? _respond(parts[1], headers.ToString())
                        : new FixtureResponse(400, "{}");
                    var body = Encoding.UTF8.GetBytes(result.Body);
                    var reason = result.Status switch
                    {
                        200 => "OK",
                        302 => "Found",
                        404 => "Not Found",
                        500 => "Internal Server Error",
                        _ => "Fixture Response"
                    };
                    var responseHeaders = new StringBuilder()
                        .Append("HTTP/1.1 ").Append(result.Status).Append(' ').Append(reason).Append("\r\n")
                        .Append("Content-Type: ").Append(result.ContentType).Append("\r\n")
                        .Append("Content-Length: ").Append(body.Length).Append("\r\n")
                        .Append("Connection: close\r\n");
                    if (result.Location is not null)
                        responseHeaders.Append("Location: ").Append(result.Location).Append("\r\n");
                    responseHeaders.Append("\r\n");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(responseHeaders.ToString()), _stop.Token);
                    await stream.WriteAsync(body, _stop.Token);
                    await stream.FlushAsync(_stop.Token);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
            catch (SocketException) when (_stop.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _server; }
            catch (OperationCanceledException) { }
            _stop.Dispose();
        }
    }
}
