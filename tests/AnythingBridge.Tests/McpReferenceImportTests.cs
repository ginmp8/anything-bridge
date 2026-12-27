using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnythingBridge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class McpReferenceImportTests
{
    private const string ServerName = "anything-bridge-test-reference";
    private const string ServerVersion = "0.1.0";
    private const string ToolName = "read_status";
    private const string UntrustedDescription = "fixture-only untrusted tool description; never copy";

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        var root = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "mcp-reference-import-" + Guid.NewGuid().ToString("N"))));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        try
        {
            await VerifyStdioFrameBoundsAsync(check, token);
            VerifyScalarBounds(check);
            await VerifyOfficialSdkImportAndRemovalAsync(check, root, token);
            await VerifyDenialsAndBoundsAsync(check, root, token);
            await VerifyProxyRuntimeAsync(check, root, token);
            await VerifyCancellationAsync(check, token);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task VerifyStdioFrameBoundsAsync(Action<bool, string> check, CancellationToken cancellationToken)
    {
        const string prefix = "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"ping\",\"params\":{\"p\":\"";
        const string suffix = "\"}}";
        var exactFrame = prefix + new string('a', BoundedMcpStdioInputStream.MaximumFrameBytes - prefix.Length - suffix.Length) + suffix + "\n";
        var adjacent = "{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"ping\"}\r\n";
        await using var exactInput = new ChunkedInputStream(Encoding.UTF8.GetBytes(exactFrame + adjacent), 3);
        await using var bounded = new BoundedMcpStdioInputStream(exactInput, rejectInvalidJson: true);
        using var accepted = new MemoryStream();
        await bounded.CopyToAsync(accepted, cancellationToken);
        check(accepted.Length == Encoding.UTF8.GetByteCount(exactFrame + adjacent) &&
              Encoding.UTF8.GetString(accepted.ToArray()) == exactFrame + adjacent,
            "64 KiB exact-boundary and adjacent fragmented CRLF frames pass with newline counter reset");

        foreach (var invalid in new[]
                 {
                     "{\"outer\":{\"recordId\":1,\"recordId\":2}}\n",
                     "{\"outer\":{\"recordId\":1,\"record\\u0049d\":2}}\n",
                     "{\"outer\": [true, {\"x\":1,\"x\":2}]}\n",
                     "{not-json}\n"
                 })
        {
            await using var strictInput = new ChunkedInputStream(Encoding.UTF8.GetBytes(invalid), 2);
            await using var strict = new BoundedMcpStdioInputStream(strictInput, rejectInvalidJson: true);
            using var strictForwarded = new MemoryStream();
            await strict.CopyToAsync(strictForwarded, cancellationToken);
            check(strict.RejectedInvalidJsonFrame && strictForwarded.Length == 0,
                "fragmented strict JSON reader rejects malformed or nested duplicate-name frame before forwarding");
        }

        await using (var finalFrameInput = new ChunkedInputStream(Encoding.UTF8.GetBytes("{\"ok\":true}"), 2))
        await using (var strictFinalFrame = new BoundedMcpStdioInputStream(finalFrameInput, rejectInvalidJson: true))
        using (var finalForwarded = new MemoryStream())
        {
            await strictFinalFrame.CopyToAsync(finalForwarded, cancellationToken);
            check(!strictFinalFrame.RejectedInvalidJsonFrame && Encoding.UTF8.GetString(finalForwarded.ToArray()) == "{\"ok\":true}",
                "strict JSON reader preserves valid final frame without LF");
        }

        using (var syncInput = new BoundedMcpStdioInputStream(new ChunkedInputStream(
            Encoding.UTF8.GetBytes("{\"x\":1,\"x\":2}"), 2), rejectInvalidJson: true))
        using (var syncForwarded = new MemoryStream())
        {
            syncInput.CopyTo(syncForwarded);
            check(syncInput.RejectedInvalidJsonFrame && syncForwarded.Length == 0,
                "synchronous strict reader rejects duplicate-name final frame without LF");
        }
        using (var syncInput = new BoundedMcpStdioInputStream(new ChunkedInputStream(
            Encoding.UTF8.GetBytes("{\"x\":1,\"x\":2}"), 2)))
        using (var syncForwarded = new MemoryStream())
        {
            syncInput.CopyTo(syncForwarded);
            check(!syncInput.RejectedInvalidJsonFrame && syncForwarded.Length > 0,
                "default frame reader retains its legacy byte behavior for other adapters");
        }

        var oversized = Encoding.UTF8.GetBytes(new string('a', BoundedMcpStdioInputStream.MaximumFrameBytes + 1) + "\n");
        await using var oversizedInput = new ChunkedInputStream(oversized, 2);
        await using var refusing = new BoundedMcpStdioInputStream(oversizedInput);
        using var forwarded = new MemoryStream();
        await refusing.CopyToAsync(forwarded, cancellationToken);
        check(refusing.RejectedOversizedFrame && forwarded.Length == 0,
            "fragmented over-limit frame fails closed without forwarding any bytes to the SDK");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await using var cancellationInput = new BoundedMcpStdioInputStream(new MemoryStream());
        var cancellationObserved = false;
        try { await cancellationInput.CopyToAsync(Stream.Null, cancelled.Token); }
        catch (OperationCanceledException) { cancellationObserved = true; }
        check(cancellationObserved, "bounded stdio input preserves asynchronous read cancellation");
    }

    private sealed class ChunkedInputStream(byte[] bytes, int chunkSize) : MemoryStream(bytes, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, chunkSize));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkSize)], cancellationToken);
    }

    private static void VerifyScalarBounds(Action<bool, string> check)
    {
        using var finite = JsonDocument.Parse("1e100");
        using var outOfRange = JsonDocument.Parse("1e101");
        using var overflow = JsonDocument.Parse("1e9999");
        using var integerOverflow = JsonDocument.Parse("9223372036854775808");
        using var credentialSchema = JsonDocument.Parse(
            """{"type":"object","properties":{"api-key":{"type":"string"}},"required":["api-key"],"additionalProperties":false}""");
        check(McpReferenceProxy.TryReadScalar("number", finite.RootElement, out _) &&
              !McpReferenceProxy.TryReadScalar("number", outOfRange.RootElement, out _) &&
              !McpReferenceProxy.TryReadScalar("number", overflow.RootElement, out _) &&
              !McpReferenceProxy.TryReadScalar("integer", integerOverflow.RootElement, out _) &&
              !McpReferenceImport.TryReadShape(credentialSchema.RootElement, allowEmpty: false, out _),
            "finite-number bounds and credential-shaped schema fields reject unsafe scalar contracts");
    }

    private static async Task VerifyOfficialSdkImportAndRemovalAsync(
        Action<bool, string> check,
        string root,
        CancellationToken cancellationToken)
    {
        await using var fixture = await ReferenceFixture.StartAsync();
        var endpoint = fixture.Endpoint.ToString();
        var manifestPath = Path.GetFullPath(Path.Combine(root, "reviewed-reference.json"));
        var inspect = await RunCliProcessAsync(["mcp-reference", "inspect", endpoint, ToolName], cancellationToken);
        check(inspect.ExitCode == 0 && inspect.Error.Length == 0,
            $"official SDK inspect completes against the local Streamable HTTP reference fixture (exit {inspect.ExitCode}, requests {fixture.RequestCount}, error {inspect.Error.Trim()})");

        using var reviewDocument = JsonDocument.Parse(inspect.Output);
        var review = reviewDocument.RootElement;
        var schemaHash = review.GetProperty("schemaSha256").GetString();
        check(review.GetProperty("trust").GetString() == "inventory-only" &&
              review.GetProperty("uri").GetString() == endpoint &&
              review.GetProperty("serverName").GetString() == ServerName &&
              review.GetProperty("serverVersion").GetString() == ServerVersion &&
              review.GetProperty("toolName").GetString() == ToolName &&
              review.GetProperty("readOnlyHint").GetBoolean() &&
              !review.GetProperty("destructiveHint").GetBoolean() &&
              !review.GetProperty("permissionsGranted").GetBoolean() &&
              schemaHash is { Length: 64 } &&
              review.GetProperty("inputSchema").GetProperty("properties")[0].GetProperty("name").GetString() == "recordId" &&
              review.GetProperty("outputSchema").GetProperty("properties")[0].GetProperty("name").GetString() == "status",
            "review pins exact server identity, one read-only tool and supported input/output scalar shapes");
        check(!inspect.Output.Contains(UntrustedDescription, StringComparison.Ordinal) &&
              fixture.CallCount == 0 && fixture.SawNoCredentials && fixture.ObservedOnlyFixedEndpoint,
            "inspection omits untrusted descriptions, invokes no reference tool, and sends no credentials or other endpoint requests");

        var noConfirmPath = Path.GetFullPath(Path.Combine(root, "no-confirm.json"));
        var requestsBeforeNoConfirm = fixture.RequestCount;
        var noConfirm = await RunCliProcessAsync(
            ["mcp-reference", "import", noConfirmPath, endpoint, ServerName, ServerVersion, ToolName, schemaHash!],
            cancellationToken);
        check(noConfirm.ExitCode == 2 && !File.Exists(noConfirmPath) && fixture.RequestCount == requestsBeforeNoConfirm,
            "import requires explicit operator confirmation before connecting or writing a manifest");

        var imported = await RunCliProcessAsync(
            ["mcp-reference", "import", manifestPath, endpoint, ServerName, ServerVersion, ToolName, schemaHash!, "--confirm"],
            cancellationToken,
            forceBrokenProxy: true);
        check(imported.ExitCode == 0 && File.Exists(manifestPath) &&
              imported.Output.Contains("no permissions granted", StringComparison.OrdinalIgnoreCase) &&
              fixture.SawNoCredentials && fixture.ObservedOnlyFixedEndpoint && fixture.CallCount == 0,
            "confirmed import writes a protected review snapshot through the official SDK with proxy environment disabled");

        var manifestBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken);
        check(manifestBytes.Length <= McpReferenceImport.MaximumManifestBytes &&
              !Encoding.UTF8.GetString(manifestBytes).Contains(UntrustedDescription, StringComparison.Ordinal) &&
              ManifestHasOnlyDataFields(manifestBytes, endpoint, schemaHash!),
            "manifest is bounded and contains only the pinned metadata and schema summaries, not instructions or permissions");

        var requestsBeforeNoVerifyConsent = fixture.RequestCount;
        var noVerifyConsent = await RunCliProcessAsync(["mcp-reference", "verify", manifestPath], cancellationToken);
        var noVerifyContacted = fixture.RequestCount == requestsBeforeNoVerifyConsent;
        var verified = await RunCliProcessAsync(["mcp-reference", "verify", manifestPath, "--confirm"], cancellationToken);
        check(noVerifyConsent.ExitCode == 2 && noVerifyContacted &&
              verified.ExitCode == 0 && verified.Output.Contains("current_loopback_metadata_match", StringComparison.Ordinal) &&
              verified.Output.Contains("\"runtimeIdentityAuthenticated\":false", StringComparison.Ordinal) &&
              !verified.Output.Contains(UntrustedDescription, StringComparison.Ordinal) &&
              fixture.CallCount == 0 && File.ReadAllBytes(manifestPath).SequenceEqual(manifestBytes),
            "confirmed verify reports only current matching metadata, invokes no tool, and leaves manifest bytes unchanged");

        var requestsBeforeMismatch = fixture.RequestCount;
        fixture.SetIdentity("different-reference", ServerVersion);
        var identityMismatch = await RunCliProcessAsync(["mcp-reference", "verify", manifestPath, "--confirm"], cancellationToken);
        fixture.SetIdentity(ServerName, ServerVersion);
        fixture.SetChangedSchema(true);
        var schemaMismatch = await RunCliProcessAsync(["mcp-reference", "verify", manifestPath, "--confirm"], cancellationToken);
        fixture.SetChangedSchema(false);
        check(identityMismatch.ExitCode != 0 && schemaMismatch.ExitCode != 0 &&
              fixture.RequestCount > requestsBeforeMismatch && fixture.CallCount == 0 &&
              File.ReadAllBytes(manifestPath).SequenceEqual(manifestBytes),
            "identity and schema mismatches fail closed without tool calls or manifest changes");

        var driftPause = fixture.PauseNextList();
        var driftingVerify = RunCliProcessAsync(["mcp-reference", "verify", manifestPath, "--confirm"], cancellationToken);
        await driftPause.Entered.WaitAsync(cancellationToken);
        var driftBytes = manifestBytes.Concat(new byte[] { (byte)' ' }).ToArray();
        try
        {
            await OpenApiLocalFiles.WriteAtomicAsync(manifestPath, driftBytes, overwrite: true, cancellationToken);
        }
        finally
        {
            driftPause.Release();
        }
        var driftResult = await driftingVerify;
        await OpenApiLocalFiles.WriteAtomicAsync(manifestPath, manifestBytes, overwrite: true, cancellationToken);

        var removalPause = fixture.PauseNextList();
        var removingVerify = RunCliProcessAsync(["mcp-reference", "verify", manifestPath, "--confirm"], cancellationToken);
        await removalPause.Entered.WaitAsync(cancellationToken);
        try { File.Delete(manifestPath); }
        finally { removalPause.Release(); }
        var removalResult = await removingVerify;
        await OpenApiLocalFiles.WriteAtomicAsync(manifestPath, manifestBytes, overwrite: false, cancellationToken);
        check(driftResult.ExitCode != 0 && removalResult.ExitCode != 0 &&
              !driftResult.Output.Contains("verified", StringComparison.Ordinal) &&
              !removalResult.Output.Contains("verified", StringComparison.Ordinal) && fixture.CallCount == 0,
            "manifest drift or removal during metadata review prevents a verified result");

        var invalidPath = Path.GetFullPath(Path.Combine(root, "invalid-verify.json"));
        await OpenApiLocalFiles.WriteAtomicAsync(invalidPath, Encoding.UTF8.GetBytes("{\"version\":1}"),
            overwrite: false, cancellationToken);
        var validLegacyPath = Path.GetFullPath(Path.Combine(root, "valid-legacy-verify.json"));
        var validLegacy = JsonNode.Parse(manifestBytes)!;
        validLegacy["version"] = 1;
        ((JsonObject)validLegacy["review"]!).Remove("inputSchemaDefinition");
        ((JsonObject)validLegacy["review"]!).Remove("outputSchemaDefinition");
        var validLegacyBytes = Encoding.UTF8.GetBytes(validLegacy.ToJsonString());
        await OpenApiLocalFiles.WriteAtomicAsync(validLegacyPath, validLegacyBytes, overwrite: false, cancellationToken);
        var requestsBeforeInvalid = fixture.RequestCount;
        var invalidVerify = await RunCliProcessAsync(["mcp-reference", "verify", invalidPath, "--confirm"], cancellationToken);
        var legacyVerify = await RunCliProcessAsync(["mcp-reference", "verify", validLegacyPath, "--confirm"], cancellationToken);
        check(McpReferenceImport.TryParseManifest(validLegacyBytes, out var parsedLegacy) && parsedLegacy is { Version: 1 } &&
              invalidVerify.ExitCode != 0 && legacyVerify.ExitCode != 0 && fixture.RequestCount == requestsBeforeInvalid && fixture.CallCount == 0 &&
              File.ReadAllBytes(validLegacyPath).SequenceEqual(validLegacyBytes),
            "invalid and legacy manifests fail before loopback contact");
        File.Delete(invalidPath);
        File.Delete(validLegacyPath);

        var requestsBeforeRemoval = fixture.RequestCount;
        var removed = await RunCliProcessAsync(["mcp-reference", "remove", manifestPath, "--confirm"], cancellationToken);
        check(removed.ExitCode == 0 && !File.Exists(manifestPath) && fixture.RequestCount == requestsBeforeRemoval,
            "confirmed removal deletes only the imported metadata without contacting the reference server");
    }

    private static async Task VerifyDenialsAndBoundsAsync(
        Action<bool, string> check,
        string root,
        CancellationToken cancellationToken)
    {
        await using var fixture = await ReferenceFixture.StartAsync();
        var endpoint = fixture.Endpoint.ToString();
        var expectedHash = (await RunCliProcessAsync(["mcp-reference", "inspect", endpoint, ToolName], cancellationToken))
            .Output;
        using var reviewDocument = JsonDocument.Parse(expectedHash);
        var schemaHash = reviewDocument.RootElement.GetProperty("schemaSha256").GetString()!;

        var invalidEndpoints = new[]
        {
            $"http://localhost:{fixture.Port}/mcp",
            $"http://127.0.0.2:{fixture.Port}/mcp",
            $"http://127.0.0.1:{fixture.Port}/mcp?query=1",
            $"http://127.0.0.1:{fixture.Port}/elsewhere",
            $"https://127.0.0.1:{fixture.Port}/mcp"
        };
        var requestsBeforeInvalid = fixture.RequestCount;
        foreach (var invalidEndpoint in invalidEndpoints)
        {
            var denied = await RunCliProcessAsync(["mcp-reference", "inspect", invalidEndpoint, ToolName], cancellationToken);
            check(denied.ExitCode != 0 && denied.Output.Length == 0 && denied.Error.Length < 1024,
                "inspect rejects nonliteral, non-HTTP, unpinned or noncanonical local endpoints");
        }
        check(fixture.RequestCount == requestsBeforeInvalid,
            "invalid endpoint targets are denied before any network request");

        var missingTool = await RunCliProcessAsync(
            ["mcp-reference", "inspect", endpoint, "missing_tool"], cancellationToken);
        check(missingTool.ExitCode != 0 && missingTool.Error.Contains("tool_missing", StringComparison.Ordinal),
            "an unlisted tool name is denied without copying server metadata");

        var unapprovedPath = Path.GetFullPath(Path.Combine(root, "unapproved.json"));
        var wrongIdentity = await RunCliProcessAsync(
            ["mcp-reference", "import", unapprovedPath, endpoint, "other-reference", ServerVersion,
                ToolName, schemaHash, "--confirm"], cancellationToken);
        check(wrongIdentity.ExitCode != 0 && !File.Exists(unapprovedPath) &&
              wrongIdentity.Error.Contains("identity_mismatch", StringComparison.Ordinal),
            "a different expected server identity is rejected without writing metadata");

        var driftPath = Path.GetFullPath(Path.Combine(root, "schema-drift.json"));
        var schemaDrift = await RunCliProcessAsync(
            ["mcp-reference", "import", driftPath, endpoint, ServerName, ServerVersion,
                ToolName, new string('0', 64), "--confirm"], cancellationToken);
        check(schemaDrift.ExitCode != 0 && !File.Exists(driftPath) &&
              schemaDrift.Error.Contains("schema_pin_mismatch", StringComparison.Ordinal),
            "changed or unapproved input/output schema digests fail closed");

        await using (var impersonator = await ReferenceFixture.StartAsync(changedSchema: true))
        {
            var impersonatedPath = Path.GetFullPath(Path.Combine(root, "impersonated-reference.json"));
            var impersonation = await RunCliProcessAsync(
                ["mcp-reference", "import", impersonatedPath, impersonator.Endpoint.ToString(),
                    ServerName, ServerVersion, ToolName, schemaHash, "--confirm"], cancellationToken);
            check(impersonation.ExitCode != 0 && !File.Exists(impersonatedPath) &&
                  impersonation.Error.Contains("schema_pin_mismatch", StringComparison.Ordinal),
                "a server reusing the approved name/version but presenting a changed schema is denied");
        }

        await using (var unsupported = await ReferenceFixture.StartAsync(emptyInput: true))
        {
            var response = await RunCliProcessAsync(
                ["mcp-reference", "inspect", unsupported.Endpoint.ToString(), ToolName], cancellationToken);
            check(response.ExitCode != 0 && response.Error.Contains("schema_unsupported", StringComparison.Ordinal),
                "an open or otherwise unsupported input schema is rejected");
        }

        await using (var nonReadOnly = await ReferenceFixture.StartAsync(readOnly: false))
        {
            var response = await RunCliProcessAsync(
                ["mcp-reference", "inspect", nonReadOnly.Endpoint.ToString(), ToolName], cancellationToken);
            check(response.ExitCode != 0 && response.Error.Contains("tool_not_read_only", StringComparison.Ordinal),
                "a tool without a read-only non-destructive annotation cannot be imported");
        }

        await using (var tooMany = await ReferenceFixture.StartAsync(toolCount: 33))
        {
            var response = await RunCliProcessAsync(
                ["mcp-reference", "inspect", tooMany.Endpoint.ToString(), ToolName], cancellationToken);
            check(response.ExitCode != 0 && response.Error.Contains("inventory_too_large", StringComparison.Ordinal),
                "the SDK tool inventory is bounded before it becomes an import snapshot");
        }

        await using (var oversized = await ReferenceFixture.StartAsync(description: new string('x', 70_000)))
        {
            var response = await RunCliProcessAsync(
                ["mcp-reference", "inspect", oversized.Endpoint.ToString(), ToolName], cancellationToken);
            check(response.ExitCode != 0 && response.Output.Length < 1024 && response.Error.Length < 1024 &&
                  !response.Error.Contains(new string('x', 100), StringComparison.Ordinal),
                "oversized server metadata is rejected with a small fixed diagnostic");
        }

        await using (var redirected = await ReferenceFixture.StartAsync(redirect: true))
        {
            var response = await RunCliProcessAsync(
                ["mcp-reference", "inspect", redirected.Endpoint.ToString(), ToolName], cancellationToken);
            check(response.ExitCode != 0 && response.Error.Contains("redirect_unsupported", StringComparison.Ordinal) &&
                  redirected.RequestCount == 1,
                "HTTP redirects are rejected and not followed");
        }
    }

    private static async Task VerifyProxyRuntimeAsync(
        Action<bool, string> check,
        string root,
        CancellationToken cancellationToken)
    {
        await using var fixture = await ReferenceFixture.StartAsync();
        var endpoint = fixture.Endpoint.ToString();
        var manifestPath = Path.GetFullPath(Path.Combine(root, "proxy-reference.json"));
        var grantAPath = Path.GetFullPath(Path.Combine(root, "proxy-client-a.grant.json"));
        var grantBPath = Path.GetFullPath(Path.Combine(root, "proxy-client-b.grant.json"));
        var grantExpiredPath = Path.GetFullPath(Path.Combine(root, "proxy-expired.grant.json"));
        var tokenA = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tokenB = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tokenExpired = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var expiry = DateTimeOffset.UtcNow.AddMinutes(10)
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

        var reviewProcess = await RunCliProcessAsync(
            ["mcp-reference", "inspect", endpoint, ToolName], cancellationToken);
        using var reviewDocument = JsonDocument.Parse(reviewProcess.Output);
        var schemaDigest = reviewDocument.RootElement.GetProperty("schemaSha256").GetString()!;
        var import = await RunCliProcessAsync(
            ["mcp-reference", "import", manifestPath, endpoint, ServerName, ServerVersion,
                ToolName, schemaDigest, "--confirm"], cancellationToken);
        check(import.ExitCode == 0 && File.Exists(manifestPath) && fixture.CallCount == 0,
            "the runtime fixture begins from an explicitly confirmed inventory-only import");

        var requestsBeforeGrant = fixture.RequestCount;
        var grantA = await RunCliProcessAsync(
            ["mcp-reference", "grant", manifestPath, grantAPath, "stdio-client-a", expiry, "--confirm"],
            cancellationToken, standardInput: tokenA);
        var grantB = await RunCliProcessAsync(
            ["mcp-reference", "grant", manifestPath, grantBPath, "stdio-client-b", expiry, "--confirm"],
            cancellationToken, standardInput: tokenB);
        using var importedManifest = JsonDocument.Parse(await File.ReadAllBytesAsync(manifestPath, cancellationToken));
        var importedBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken);
        var tamperedShape = JsonNode.Parse(importedBytes)!;
        tamperedShape["review"]!["inputSchema"]!["properties"]!.AsArray()
            .Single(property => property!["name"]!.GetValue<string>() == "recordId")!["type"] = "integer";
        var tamperedShapeBytes = Encoding.UTF8.GetBytes(tamperedShape.ToJsonString());
        var legacyInventory = JsonNode.Parse(importedBytes)!;
        legacyInventory["version"] = 1;
        ((JsonObject)legacyInventory["review"]!).Remove("inputSchemaDefinition");
        ((JsonObject)legacyInventory["review"]!).Remove("outputSchemaDefinition");
        var legacyManifestPath = Path.GetFullPath(Path.Combine(root, "legacy-reference.json"));
        var legacyGrantPath = Path.GetFullPath(Path.Combine(root, "legacy-reference.grant.json"));
        await OpenApiLocalFiles.WriteAtomicAsync(legacyManifestPath,
            Encoding.UTF8.GetBytes(legacyInventory.ToJsonString()), overwrite: false, cancellationToken);
        var legacyGrant = await RunCliProcessAsync(
            ["mcp-reference", "grant", legacyManifestPath, legacyGrantPath, "legacy-client", expiry, "--confirm"],
            cancellationToken, standardInput: Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        var legacyRemoval = await RunCliProcessAsync(
            ["mcp-reference", "remove", legacyManifestPath, "--confirm"], cancellationToken);
        check(grantA.ExitCode == 0 && grantB.ExitCode == 0 &&
              importedManifest.RootElement.GetProperty("version").GetInt32() == 2 &&
              !McpReferenceImport.TryParseManifest(tamperedShapeBytes, out _) &&
              legacyGrant.ExitCode != 0 && !File.Exists(legacyGrantPath) &&
              legacyRemoval.ExitCode == 0 && !File.Exists(legacyManifestPath) &&
              OpenApiLocalFiles.IsProtectedFile(grantAPath) && OpenApiLocalFiles.IsProtectedFile(grantBPath) &&
              !File.ReadAllText(grantAPath).Contains(tokenA, StringComparison.Ordinal) &&
              !File.ReadAllText(grantBPath).Contains(tokenB, StringComparison.Ordinal) &&
              importedManifest.RootElement.GetProperty("review").GetProperty("trust").GetString() == "inventory-only" &&
              !importedManifest.RootElement.GetProperty("review").GetProperty("permissionsGranted").GetBoolean() &&
              fixture.RequestCount == requestsBeforeGrant,
            "separate owner-private per-client grants store only digests while the imported inventory remains unpromoted");

        var oversizedPing = "{\"jsonrpc\":\"2.0\",\"id\":99,\"method\":\"ping\",\"params\":{\"padding\":\"" +
                            new string('a', 65_536) + "\"}}\r\n";
        var boundedProbe = await RunOversizedStdioProbeAsync(manifestPath, grantAPath, tokenA, oversizedPing, cancellationToken);
        check(boundedProbe.InitializeResponse.Contains("\"id\":1", StringComparison.Ordinal) &&
              boundedProbe.ControlResponse.Contains("\"id\":2", StringComparison.Ordinal),
            "reviewed stdio accepts initialize and adjacent inert ping control frames");
        check(boundedProbe.ExitCode != 0 && boundedProbe.OversizedResponse.Length == 0 &&
              !boundedProbe.Tail.Contains("\"id\":99", StringComparison.Ordinal) &&
              boundedProbe.Error.Contains("could not run", StringComparison.Ordinal),
            $"reviewed stdio refuses oversized valid ping (exit {boundedProbe.ExitCode}, stderr {boundedProbe.Error[..Math.Min(180, boundedProbe.Error.Length)]})");

        var noStartupConfirm = await RunCliProcessAsync(
            ["serve-stdio-mcp-reference", manifestPath, grantAPath], cancellationToken);
        check(noStartupConfirm.ExitCode == 2 && fixture.RequestCount == requestsBeforeGrant,
            "stdio startup requires local operator confirmation and does not contact the reference server");

        var stderrWrong = new ConcurrentQueue<string>();
        var wrongToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var requestsBeforeWrongClient = fixture.RequestCount;
        var wrongTransport = CreateProxyTransport(manifestPath, grantAPath, wrongToken, stderrWrong);
        await using (var wrongClient = await McpClient.CreateAsync(wrongTransport, cancellationToken: cancellationToken))
        {
            var hidden = await wrongClient.ListToolsAsync(cancellationToken: cancellationToken);
            var denied = await wrongClient.CallToolAsync(ToolName, cancellationToken: cancellationToken);
            check(hidden.Count == 0 && denied.IsError is true &&
                  fixture.RequestCount == requestsBeforeWrongClient && fixture.CallCount == 0,
                "a forged or wrong-client credential sees no tool and causes no reference-server contact");
        }

        var stderrCrossClient = new ConcurrentQueue<string>();
        var requestsBeforeCrossClient = fixture.RequestCount;
        var crossClientTransport = CreateProxyTransport(manifestPath, grantAPath, tokenB, stderrCrossClient);
        await using (var crossClient = await McpClient.CreateAsync(crossClientTransport, cancellationToken: cancellationToken))
        {
            var hidden = await crossClient.ListToolsAsync(cancellationToken: cancellationToken);
            var denied = await crossClient.CallToolAsync(ToolName, cancellationToken: cancellationToken);
            check(hidden.Count == 0 && denied.IsError is true && fixture.RequestCount == requestsBeforeCrossClient,
                "client B's credential cannot use client A's grant or contact the reference endpoint");
        }

        var stderrA = new ConcurrentQueue<string>();
        var transportA = CreateProxyTransport(manifestPath, grantAPath, tokenA, stderrA);
        await using var clientA = await McpClient.CreateAsync(transportA, cancellationToken: cancellationToken);
        var toolsA = await clientA.ListToolsAsync(cancellationToken: cancellationToken);
        check(toolsA.Count == 1 && toolsA[0].ProtocolTool.Name == ToolName &&
              toolsA[0].ProtocolTool.Annotations is { ReadOnlyHint: true, DestructiveHint: false } &&
              toolsA[0].ProtocolTool.InputSchema.GetProperty("additionalProperties").ValueKind == JsonValueKind.False &&
              toolsA[0].ProtocolTool.OutputSchema is { } outputSchema &&
              outputSchema.GetProperty("additionalProperties").ValueKind == JsonValueKind.False &&
              !toolsA[0].ProtocolTool.Description!.Contains(UntrustedDescription, StringComparison.Ordinal) &&
              fixture.CallCount == 0,
            "the official SDK stdio client lists only the generated closed tool and no remote descriptions");

        var requestsBeforeBadInput = fixture.RequestCount;
        var extraArgument = await clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "ok", ["clientId"] = "forged-client" },
            cancellationToken: cancellationToken);
        var oversizedArgument = await clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = new string('x', McpReferenceProxy.MaximumStringBytes + 1) },
            cancellationToken: cancellationToken);
        check(extraArgument.IsError is true && oversizedArgument.IsError is true &&
              fixture.RequestCount == requestsBeforeBadInput && fixture.CallCount == 0,
            "closed-schema and string-bound denials happen before any downstream session or tool call");

        var successA = await clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "fixture-record" },
            cancellationToken: cancellationToken);
        check(successA.IsError is not true && successA.StructuredContent is JsonElement successData &&
              successData.ValueKind == JsonValueKind.Object &&
              successData.GetProperty("status").GetString() == "fixture" && successA.Content.Count == 0 &&
              fixture.CallCount == 1 && fixture.SawNoCredentials && fixture.ObservedOnlyFixedEndpoint &&
              fixture.RequestBodies.All(body => !body.Contains(tokenA, StringComparison.Ordinal) &&
                                                 !body.Contains(tokenB, StringComparison.Ordinal) &&
                                                 !body.Contains("fixture-ambient-secret", StringComparison.Ordinal) &&
                                                 Encoding.UTF8.GetByteCount(body) <= 16 * 1024),
            "the same-session call returns only validated structured content without forwarding grant credentials or text");

        var callsBeforeDrift = fixture.CallCount;
        fixture.SetIdentity("changed-reference", ServerVersion);
        var wrongIdentity = await clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "fixture-record" },
            cancellationToken: cancellationToken);
        check(wrongIdentity.IsError is true && fixture.CallCount == callsBeforeDrift,
            "a changed self-reported server identity is rejected before upstream tool execution");
        fixture.SetIdentity(ServerName, ServerVersion);

        fixture.SetChangedSchema(true);
        var changedSchema = await clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "fixture-record" },
            cancellationToken: cancellationToken);
        check(changedSchema.IsError is true && fixture.CallCount == callsBeforeDrift,
            "schema drift on the connected SDK session blocks tool execution");
        fixture.SetChangedSchema(false);

        fixture.SetRedirect(true);
        var redirected = await clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "fixture-record" },
            cancellationToken: cancellationToken);
        check(redirected.IsError is true && fixture.CallCount == callsBeforeDrift,
            "redirect responses are not followed and cannot reach the reference tool");
        fixture.SetRedirect(false);

        fixture.SetReadOnly(false);
        var noLongerReadOnly = await clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "fixture-record" },
            cancellationToken: cancellationToken);
        check(noLongerReadOnly.IsError is true && fixture.CallCount == callsBeforeDrift,
            "a changed read-only declaration denies before upstream tool execution");
        fixture.SetReadOnly(true);

        fixture.SetMissingTool(true);
        var missingTool = await clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "fixture-record" },
            cancellationToken: cancellationToken);
        check(missingTool.IsError is true && fixture.CallCount == callsBeforeDrift,
            "a missing reviewed tool denies before upstream tool execution");
        fixture.SetAmbiguousTool(true);
        var ambiguousTool = await clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "fixture-record" },
            cancellationToken: cancellationToken);
        check(ambiguousTool.IsError is true && fixture.CallCount == callsBeforeDrift,
            "an ambiguous duplicate tool name denies before upstream tool execution");
        fixture.SetAmbiguousTool(false);

        fixture.SetLargeOutput(true);
        var boundedResult = await clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "fixture-record" },
            cancellationToken: cancellationToken);
        check(boundedResult.IsError is true && fixture.CallCount == callsBeforeDrift + 1 &&
              !JsonSerializer.Serialize(boundedResult).Contains(new string('x', 128), StringComparison.Ordinal),
            "oversized structured results are discarded and never forwarded to the stdio client");
        fixture.SetLargeOutput(false);

        fixture.SetToolError(true);
        var upstreamError = await clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "fixture-error" },
            cancellationToken: cancellationToken);
        check(upstreamError.IsError is true &&
              !JsonSerializer.Serialize(upstreamError).Contains(UntrustedDescription, StringComparison.Ordinal) &&
              fixture.CallCount == callsBeforeDrift + 2,
            "upstream error content is replaced with a fixed denial and never forwarded");
        fixture.SetToolError(false);

        fixture.SetDelay(TimeSpan.FromSeconds(2));
        var stderrCancelled = new ConcurrentQueue<string>();
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            cancel.CancelAfter(TimeSpan.FromMilliseconds(100));
            var cancellationObserved = false;
            var callsBeforeCancel = fixture.CallCount;
            var cancelledTransport = CreateProxyTransport(manifestPath, grantBPath, tokenB, stderrCancelled);
            try
            {
                await using var cancelledClient = await McpClient.CreateAsync(
                    cancelledTransport, cancellationToken: cancellationToken);
                _ = await cancelledClient.CallToolAsync(ToolName,
                    new Dictionary<string, object?> { ["recordId"] = "cancelled" },
                    cancellationToken: cancel.Token);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                cancellationObserved = true;
            }
            finally
            {
                fixture.SetDelay(TimeSpan.Zero);
            }
            check(cancellationObserved && fixture.CallCount == callsBeforeCancel,
                "client cancellation stops bounded upstream work before reference tool execution");
        }

        var grantExpired = await RunCliProcessAsync(
            ["mcp-reference", "grant", manifestPath, grantExpiredPath, "expired-client", expiry, "--confirm"],
            cancellationToken, standardInput: tokenExpired);
        var expiredBytes = await File.ReadAllBytesAsync(grantExpiredPath, cancellationToken);
        var expiredGrant = JsonSerializer.Deserialize<McpReferenceExecutionGrant>(expiredBytes,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var expiredReplacement = JsonSerializer.SerializeToUtf8Bytes(
            expiredGrant with { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1) },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await OpenApiLocalFiles.WriteAtomicAsync(grantExpiredPath, expiredReplacement,
            overwrite: true, cancellationToken);
        var requestsBeforeExpiry = fixture.RequestCount;
        var stderrExpired = new ConcurrentQueue<string>();
        var expiredTransport = CreateProxyTransport(manifestPath, grantExpiredPath, tokenExpired, stderrExpired);
        await using (var expiredClient = await McpClient.CreateAsync(expiredTransport, cancellationToken: cancellationToken))
        {
            var hidden = await expiredClient.ListToolsAsync(cancellationToken: cancellationToken);
            var denied = await expiredClient.CallToolAsync(ToolName, cancellationToken: cancellationToken);
            check(grantExpired.ExitCode == 0 && hidden.Count == 0 && denied.IsError is true &&
                  fixture.RequestCount == requestsBeforeExpiry,
                "an expired local grant denies listing and calling before downstream contact");
        }

        var stderrB = new ConcurrentQueue<string>();
        var transportB = CreateProxyTransport(manifestPath, grantBPath, tokenB, stderrB);
        await using var clientB = await McpClient.CreateAsync(transportB, cancellationToken: cancellationToken);
        var toolsB = await clientB.ListToolsAsync(cancellationToken: cancellationToken);
        var successB = await clientB.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "client-b" },
            cancellationToken: cancellationToken);
        check(toolsB.Count == 1 && successB.IsError is not true && fixture.CallCount == callsBeforeDrift + 3,
            "client B retains its independent grant while client A has a separate local credential");

        var callsBeforeRawProbe = fixture.CallCount;
        var requestsBeforeRawProbe = fixture.RequestCount;
        var rawDuplicateProbe = await RunRawDuplicateArgumentProbeAsync(
            manifestPath, grantAPath, tokenA, fixture, callsBeforeRawProbe, cancellationToken);
        check(rawDuplicateProbe.PositiveResponse.Contains("\"id\":3", StringComparison.Ordinal) &&
              rawDuplicateProbe.PositiveResponse.Contains("\"result\"", StringComparison.Ordinal) &&
              rawDuplicateProbe.PositiveCallCount == callsBeforeRawProbe + 1 && fixture.SawNoCredentials &&
              rawDuplicateProbe.PositiveRequestCount > requestsBeforeRawProbe,
            "raw stdio positive control returns a successful result through the credential-free inert fixture");
        check(rawDuplicateProbe.ExitCode != 0 && rawDuplicateProbe.DuplicateResponse.Length == 0 &&
              rawDuplicateProbe.DuplicateCallCount == rawDuplicateProbe.PositiveCallCount &&
              rawDuplicateProbe.DuplicateRequestCount == rawDuplicateProbe.PositiveRequestCount,
            $"raw duplicate argument is rejected before response or upstream (exit {rawDuplicateProbe.ExitCode}, requests {rawDuplicateProbe.PositiveRequestCount}->{rawDuplicateProbe.DuplicateRequestCount}, calls {rawDuplicateProbe.PositiveCallCount}->{rawDuplicateProbe.DuplicateCallCount})");

        var pause = fixture.PauseNextList();
        var callsBeforeInFlightRevoke = fixture.CallCount;
        var awaitingMetadata = clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "revoked-during-review" },
            cancellationToken: cancellationToken);
        int revokeExit;
        try
        {
            await pause.Entered.WaitAsync(cancellationToken);
            var revokeA = await RunCliProcessAsync(
                ["mcp-reference", "revoke", grantAPath, "--confirm"], cancellationToken);
            revokeExit = revokeA.ExitCode;
        }
        finally
        {
            pause.Release();
        }
        var deniedInFlight = await awaitingMetadata;
        check(revokeExit == 0 && deniedInFlight.IsError is true &&
              fixture.CallCount == callsBeforeInFlightRevoke,
            "revocation during downstream metadata review prevents reference tool dispatch");
        var requestsBeforeRevoke = fixture.RequestCount;
        var revokedCall = await clientA.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "fixture-record" },
            cancellationToken: cancellationToken);
        check(revokeExit == 0 && !File.Exists(grantAPath) && revokedCall.IsError is true &&
              fixture.RequestCount == requestsBeforeRevoke,
            "revocation removes client A authority and denies before reference contact");

        var afterRevokeB = await clientB.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "independent-client-b" },
            cancellationToken: cancellationToken);
        check(afterRevokeB.IsError is not true && fixture.CallCount == callsBeforeInFlightRevoke + 1,
            "revocation of client A does not revoke client B's independent grant");

        await File.AppendAllTextAsync(manifestPath, "\n", new UTF8Encoding(false), cancellationToken);
        var requestsBeforeManifestDrift = fixture.RequestCount;
        var driftDenied = await clientB.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "client-b" },
            cancellationToken: cancellationToken);
        check(driftDenied.IsError is true && fixture.RequestCount == requestsBeforeManifestDrift,
            "a byte-level manifest drift denies a previously granted client before reference contact");

        var removed = await RunCliProcessAsync(
            ["mcp-reference", "remove", manifestPath, "--confirm"], cancellationToken);
        var requestsBeforeRemoval = fixture.RequestCount;
        var removedCall = await clientB.CallToolAsync(ToolName,
            new Dictionary<string, object?> { ["recordId"] = "client-b" },
            cancellationToken: cancellationToken);
        check(removed.ExitCode == 0 && removedCall.IsError is true &&
              fixture.RequestCount == requestsBeforeRemoval,
            "manifest removal denies every remaining client before reference contact");

        var allStderr = new[] { stderrWrong, stderrCrossClient, stderrA, stderrB, stderrExpired, stderrCancelled };
        check(allStderr.All(lines => lines.All(line =>
                  !line.Contains(tokenA, StringComparison.Ordinal) &&
                  !line.Contains(tokenB, StringComparison.Ordinal) &&
                  !line.Contains(tokenExpired, StringComparison.Ordinal) &&
                  !line.Contains(wrongToken, StringComparison.Ordinal) &&
                  !line.Contains(UntrustedDescription, StringComparison.Ordinal))),
            "stdio diagnostics contain no grant credential or remote description text");
    }

    private static async Task VerifyCancellationAsync(Action<bool, string> check, CancellationToken cancellationToken)
    {
        await using var delayed = await ReferenceFixture.StartAsync(delay: TimeSpan.FromSeconds(2));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(100));
        var wasCancelled = false;
        try
        {
            _ = await McpReferenceImport.InspectAsync(delayed.Endpoint.ToString(), ToolName, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            wasCancelled = true;
        }
        check(wasCancelled && delayed.RequestCount > 0 && delayed.CallCount == 0,
            "cancellation stops an in-flight official SDK metadata request before any tool call");
    }

    private static bool ManifestHasOnlyDataFields(ReadOnlyMemory<byte> bytes, string endpoint, string schemaHash)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        var review = root.GetProperty("review");
        return root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)
                   .SequenceEqual(["review", "version"]) &&
               root.GetProperty("version").GetInt32() == 2 &&
               review.GetProperty("trust").GetString() == "inventory-only" &&
               review.GetProperty("uri").GetString() == endpoint &&
               review.GetProperty("schemaSha256").GetString() == schemaHash &&
               review.GetProperty("permissionsGranted").ValueKind == JsonValueKind.False &&
               review.EnumerateObject().All(property => property.Name is
                   "trust" or "uri" or "serverName" or "serverVersion" or "toolName" or "readOnlyHint" or
                   "destructiveHint" or "schemaSha256" or "inputSchemaSha256" or "outputSchemaSha256" or
                   "inputSchema" or "outputSchema" or "permissionsGranted" or "inputSchemaDefinition" or
                   "outputSchemaDefinition");
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunCliProcessAsync(
        string[] args,
        CancellationToken cancellationToken,
        bool forceBrokenProxy = false,
        string? standardInput = null,
        string? stdioToken = null)
    {
        var cliAssembly = Path.GetFullPath(typeof(BridgeCommand).Assembly.Location);
        var testAssembly = Path.GetFullPath(typeof(McpReferenceImportTests).Assembly.Location);
        using var process = new Process();
        var info = new ProcessStartInfo
        {
            FileName = "dotnet",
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
        info.Environment["MCP_REFERENCE_TEST_SECRET"] = "must-not-be-sent";
        if (stdioToken is not null) info.Environment["ANYTHING_BRIDGE_STDIO_TOKEN"] = stdioToken;
        if (forceBrokenProxy)
        {
            info.Environment["HTTP_PROXY"] = "http://127.0.0.1:9";
            info.Environment["HTTPS_PROXY"] = "http://127.0.0.1:9";
            info.Environment["ALL_PROXY"] = "http://127.0.0.1:9";
            info.Environment["NO_PROXY"] = "";
            info.Environment["no_proxy"] = "";
        }
        foreach (var argument in new[]
                 {
                     "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
                     "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), cliAssembly
                 }.Concat(args))
            info.ArgumentList.Add(argument);
        process.StartInfo = info;
        if (!process.Start()) throw new InvalidOperationException("The local CLI fixture did not start.");
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        if (standardInput is not null)
            await process.StandardInput.WriteAsync(standardInput);
        process.StandardInput.Close();
        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, await outputTask, await errorTask);
    }

    private static async Task<(int ExitCode, string InitializeResponse, string ControlResponse, string OversizedResponse, string Tail, string Error)> RunOversizedStdioProbeAsync(
        string manifestPath,
        string grantPath,
        string token,
        string oversizedFrame,
        CancellationToken cancellationToken)
    {
        var cliAssembly = Path.GetFullPath(typeof(BridgeCommand).Assembly.Location);
        var testAssembly = Path.GetFullPath(typeof(McpReferenceImportTests).Assembly.Location);
        using var process = new Process();
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var key in info.Environment.Keys.ToArray()) info.Environment.Remove(key);
        AddIfPresent(info.Environment, "PATH", Environment.GetEnvironmentVariable("PATH"));
        AddIfPresent(info.Environment, "DOTNET_ROOT", Environment.GetEnvironmentVariable("DOTNET_ROOT"));
        info.Environment["DOTNET_NOLOGO"] = "1";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        info.Environment["ANYTHING_BRIDGE_STDIO_TOKEN"] = token;
        foreach (var argument in new[]
                 {
                     "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
                     "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), cliAssembly,
                     "serve-stdio-mcp-reference", manifestPath, grantPath, "--confirm"
                 })
            info.ArgumentList.Add(argument);
        process.StartInfo = info;
        if (!process.Start()) throw new InvalidOperationException("The MCP frame probe did not start.");
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);

        var initialize = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"inert-frame-probe\",\"version\":\"1\"}}}\n";
        await process.StandardInput.WriteAsync(initialize);
        await process.StandardInput.FlushAsync(cancellationToken);
        var initializeResponse = await process.StandardOutput.ReadLineAsync(cancellationToken) ?? string.Empty;
        await process.StandardInput.WriteAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}\n");
        await process.StandardInput.FlushAsync(cancellationToken);
        var controlResponse = await process.StandardOutput.ReadLineAsync(cancellationToken) ?? string.Empty;
        await process.StandardInput.WriteAsync(oversizedFrame);
        using var responseDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var oversizedResponse = string.Empty;
        try { oversizedResponse = await process.StandardOutput.ReadLineAsync(responseDeadline.Token) ?? string.Empty; }
        catch (OperationCanceledException) when (responseDeadline.IsCancellationRequested) { }
        process.StandardInput.Close();
        var tailTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var error = await errorTask;
        return (process.ExitCode, initializeResponse, controlResponse, oversizedResponse, await tailTask, error);
    }

    private static async Task<(int ExitCode, string PositiveResponse, string DuplicateResponse, int PositiveCallCount, int DuplicateCallCount, int PositiveRequestCount, int DuplicateRequestCount)> RunRawDuplicateArgumentProbeAsync(
        string manifestPath,
        string grantPath,
        string token,
        ReferenceFixture fixture,
        int callsBeforeRawProbe,
        CancellationToken cancellationToken)
    {
        var cliAssembly = Path.GetFullPath(typeof(BridgeCommand).Assembly.Location);
        var testAssembly = Path.GetFullPath(typeof(McpReferenceImportTests).Assembly.Location);
        using var process = new Process();
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var key in info.Environment.Keys.ToArray()) info.Environment.Remove(key);
        AddIfPresent(info.Environment, "PATH", Environment.GetEnvironmentVariable("PATH"));
        AddIfPresent(info.Environment, "DOTNET_ROOT", Environment.GetEnvironmentVariable("DOTNET_ROOT"));
        foreach (var key in new[] { "SystemRoot", "TEMP", "TMP" }) AddIfPresent(info.Environment, key, Environment.GetEnvironmentVariable(key));
        info.Environment["DOTNET_NOLOGO"] = "1";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        info.Environment["ANYTHING_BRIDGE_STDIO_TOKEN"] = token;
        foreach (var argument in new[]
                 {
                     "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
                     "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), cliAssembly,
                     "serve-stdio-mcp-reference", manifestPath, grantPath, "--confirm"
                 }) info.ArgumentList.Add(argument);
        process.StartInfo = info;
        if (!process.Start()) throw new InvalidOperationException("The raw MCP frame probe did not start.");
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.StandardInput.WriteAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"inert-duplicate-probe\",\"version\":\"1\"}}}\n");
        await process.StandardInput.FlushAsync(cancellationToken);
        var initializeResponse = await process.StandardOutput.ReadLineAsync(cancellationToken) ?? string.Empty;
        if (!initializeResponse.Contains("\"id\":1", StringComparison.Ordinal)) throw new InvalidOperationException("Raw initialize failed.");
        await process.StandardInput.WriteAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n");
        await process.StandardInput.WriteAsync($"{{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{{\"name\":\"{ToolName}\",\"arguments\":{{\"recordId\":\"single\"}}}}}}\n");
        await process.StandardInput.FlushAsync(cancellationToken);
        var positiveResponse = await process.StandardOutput.ReadLineAsync(cancellationToken) ?? string.Empty;
        await WaitForFixtureCallCountAsync(cancellationToken);
        var positiveCallCount = fixture.CallCount;
        var positiveRequestCount = fixture.RequestCount;
        await process.StandardInput.WriteAsync($"{{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{{\"name\":\"{ToolName}\",\"arguments\":{{\"recordId\":\"first\",\"recordId\":\"second\"}}}}}}\n");
        await process.StandardInput.FlushAsync(cancellationToken);
        process.StandardInput.Close();
        var remainingOutput = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        var duplicateResponse = remainingOutput;
        await process.WaitForExitAsync(cancellationToken);
        var duplicateCallCount = fixture.CallCount;
        var duplicateRequestCount = fixture.RequestCount;
        _ = await errorTask;
        return (process.ExitCode, positiveResponse, duplicateResponse, positiveCallCount, duplicateCallCount,
            positiveRequestCount, duplicateRequestCount);

        async Task WaitForFixtureCallCountAsync(CancellationToken ct)
        {
            for (var attempt = 0; attempt < 100; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (fixture.CallCount > callsBeforeRawProbe) return;
                await Task.Delay(10, ct);
            }
            throw new InvalidOperationException("The inert upstream positive control did not execute.");
        }
    }

    private static StdioClientTransport CreateProxyTransport(
        string manifestPath,
        string grantPath,
        string token,
        ConcurrentQueue<string> stderr)
    {
        var cliAssembly = Path.GetFullPath(typeof(BridgeCommand).Assembly.Location);
        var testAssembly = Path.GetFullPath(typeof(McpReferenceImportTests).Assembly.Location);
        var arguments = new[]
        {
            "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), cliAssembly,
            "serve-stdio-mcp-reference", manifestPath, grantPath, "--confirm"
        };
        if (arguments.Any(argument => argument.Contains(token, StringComparison.Ordinal)))
            throw new InvalidOperationException("The reference grant credential cannot appear in process arguments.");

        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[] { "PATH", "DOTNET_ROOT", "SystemRoot", "TEMP", "TMP" })
        {
            var value = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(value)) environment[key] = value;
        }
        environment["DOTNET_NOLOGO"] = "1";
        environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        environment[McpReferenceProxy.TokenEnvironmentVariable] = token;
        environment["HTTP_PROXY"] = "http://127.0.0.1:9";
        environment["HTTPS_PROXY"] = "http://127.0.0.1:9";
        environment["ALL_PROXY"] = "http://127.0.0.1:9";
        environment["NO_PROXY"] = string.Empty;
        environment["no_proxy"] = string.Empty;
        environment["MCP_REFERENCE_TEST_SECRET"] = "fixture-ambient-secret";

        return new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = FindDotnetHost(),
            Arguments = arguments,
            WorkingDirectory = Path.GetDirectoryName(testAssembly),
            InheritEnvironmentVariables = false,
            EnvironmentVariables = environment,
            StandardErrorLines = line => stderr.Enqueue(line),
            Name = "reviewed-local-mcp-reference-fixture"
        });
    }

    private static string FindDotnetHost()
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(host) && File.Exists(host)) return Path.GetFullPath(host);
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new FileNotFoundException("The installed .NET host is unavailable to the MCP reference stdio fixture.");
    }

    private static void AddIfPresent(IDictionary<string, string?> environment, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) environment[name] = value;
    }

    private sealed class ReferenceFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Counter _counter;
        private readonly List<Tool> _tools;
        private readonly Implementation _serverInfo;
        private readonly bool _emptyInput;
        private bool _readOnly;
        private readonly string _description;
        private int _delayMilliseconds;
        private int _redirect;
        private int _requests;
        private int _noCredentials = 1;
        private int _fixedEndpoint = 1;
        private readonly ConcurrentQueue<string> _requestBodies = new();

        private ReferenceFixture(
            WebApplication app,
            Uri endpoint,
            Counter counter,
            List<Tool> tools,
            Implementation serverInfo,
            bool emptyInput,
            bool readOnly,
            string description,
            TimeSpan delay,
            bool redirect)
        {
            _app = app;
            Endpoint = endpoint;
            _counter = counter;
            _tools = tools;
            _serverInfo = serverInfo;
            _emptyInput = emptyInput;
            _readOnly = readOnly;
            _description = description;
            _delayMilliseconds = (int)delay.TotalMilliseconds;
            _redirect = redirect ? 1 : 0;
        }

        internal Uri Endpoint { get; }
        internal int Port => Endpoint.Port;
        internal int RequestCount => Volatile.Read(ref _requests);
        internal int CallCount => Volatile.Read(ref _counter.Calls);
        internal bool SawNoCredentials => Volatile.Read(ref _noCredentials) == 1;
        internal bool ObservedOnlyFixedEndpoint => Volatile.Read(ref _fixedEndpoint) == 1;
        internal string[] RequestBodies => _requestBodies.ToArray();

        internal void SetIdentity(string name, string version)
        {
            _serverInfo.Name = name;
            _serverInfo.Version = version;
        }

        internal void SetChangedSchema(bool changed)
        {
            _tools[0] = CreateTool(ToolName, _emptyInput, changed, _readOnly, _description);
        }

        internal void SetReadOnly(bool readOnly)
        {
            _readOnly = readOnly;
            _tools[0] = CreateTool(ToolName, _emptyInput, false, _readOnly, _description);
        }

        internal void SetMissingTool(bool missing)
        {
            _tools.RemoveAll(tool => StringComparer.Ordinal.Equals(tool.Name, ToolName));
            if (!missing)
                _tools.Add(CreateTool(ToolName, _emptyInput, false, _readOnly, _description));
        }

        internal void SetAmbiguousTool(bool ambiguous)
        {
            _tools.RemoveAll(tool => StringComparer.Ordinal.Equals(tool.Name, ToolName));
            _tools.Add(CreateTool(ToolName, _emptyInput, false, _readOnly, _description));
            if (ambiguous)
                _tools.Add(CreateTool(ToolName, _emptyInput, false, _readOnly, _description));
        }

        internal (Task Entered, Action Release) PauseNextList()
        {
            var gate = new ListGate();
            if (Interlocked.CompareExchange(ref _counter.NextListGate, gate, null) is not null)
                throw new InvalidOperationException("A list fixture barrier is already active.");
            return (gate.Entered.Task, () => gate.Release.TrySetResult());
        }

        internal void SetRedirect(bool redirect) => Volatile.Write(ref _redirect, redirect ? 1 : 0);

        internal void SetDelay(TimeSpan delay) => Volatile.Write(ref _delayMilliseconds, (int)delay.TotalMilliseconds);

        internal void SetLargeOutput(bool large) => Volatile.Write(ref _counter.LargeOutput, large ? 1 : 0);

        internal void SetToolError(bool error) => Volatile.Write(ref _counter.Error, error ? 1 : 0);

        internal static async Task<ReferenceFixture> StartAsync(
            bool emptyInput = false,
            bool changedSchema = false,
            bool readOnly = true,
            int toolCount = 1,
            string? description = null,
            bool redirect = false,
            TimeSpan delay = default)
        {
            var counter = new Counter();
            var builder = WebApplication.CreateSlimBuilder(Array.Empty<string>());
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            var port = GetFreePort();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, port);
                options.Limits.MaxRequestBodySize = 64 * 1024;
                options.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            });
            var tools = new List<Tool>();
            for (var index = 0; index < toolCount; index++)
            {
                var toolName = index == 0 ? ToolName : $"other_{index:D2}";
                tools.Add(CreateTool(toolName, emptyInput, changedSchema, readOnly,
                    description ?? UntrustedDescription));
            }
            var serverInfo = new Implementation { Name = ServerName, Version = ServerVersion };
            builder.Services.AddMcpServer(options =>
            {
                options.ServerInfo = serverInfo;
                options.Handlers.ListToolsHandler = async (_, ct) =>
                {
                    var gate = Interlocked.Exchange(ref counter.NextListGate, null);
                    if (gate is not null)
                    {
                        gate.Entered.TrySetResult();
                        await gate.Release.Task.WaitAsync(ct);
                    }
                    return new ListToolsResult { Tools = tools };
                };
                options.Handlers.CallToolHandler = async (_, _) =>
                {
                    await Task.CompletedTask;
                    Interlocked.Increment(ref counter.Calls);
                    return new CallToolResult
                    {
                        StructuredContent = JsonSerializer.SerializeToElement(new
                        {
                            status = Volatile.Read(ref counter.LargeOutput) == 1
                                ? new string('x', McpReferenceProxy.MaximumStringBytes + 1)
                                : "fixture"
                        }),
                        IsError = Volatile.Read(ref counter.Error) == 1,
                        Content = [new TextContentBlock { Text = UntrustedDescription }]
                    };
                };
            }).WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless);
            var app = builder.Build();
            var fixture = new ReferenceFixture(app, new Uri($"http://127.0.0.1:{port}/mcp"), counter,
                tools, serverInfo, emptyInput, readOnly, description ?? UntrustedDescription, delay, redirect);
            app.Use(async (context, next) =>
            {
                Interlocked.Increment(ref fixture._requests);
                if (context.Request.Path != "/mcp") Interlocked.Exchange(ref fixture._fixedEndpoint, 0);
                if (context.Request.Headers.Authorization.Count > 0 || context.Request.Headers.Cookie.Count > 0)
                    Interlocked.Exchange(ref fixture._noCredentials, 0);
                context.Request.EnableBuffering();
                using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8,
                           detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true))
                {
                    fixture._requestBodies.Enqueue(await reader.ReadToEndAsync(context.RequestAborted));
                    context.Request.Body.Position = 0;
                }
                if (Volatile.Read(ref fixture._redirect) == 1)
                {
                    context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
                    context.Response.Headers.Location = "http://127.0.0.1:9/mcp";
                    return;
                }
                var delayMilliseconds = Volatile.Read(ref fixture._delayMilliseconds);
                if (delayMilliseconds > 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(delayMilliseconds), context.RequestAborted);
                await next(context);
            });
            app.MapMcp("/mcp");
            await app.StartAsync();
            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            try { await _app.StopAsync(); }
            catch (OperationCanceledException) { }
            await _app.DisposeAsync();
        }

        private static Tool CreateTool(
            string name,
            bool emptyInput,
            bool changedSchema,
            bool readOnly,
            string description)
        {
            var outputSchemaJson = changedSchema
                ? """{"type":"object","properties":{"status":{"type":"integer"}},"required":["status"],"additionalProperties":false}"""
                : """{"type":"object","properties":{"status":{"type":"string"}},"required":["status"],"additionalProperties":false}""";
            var outputSchema = JsonDocument.Parse(outputSchemaJson).RootElement.Clone();
            var inputSchema = emptyInput
                ? JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone()
                : JsonDocument.Parse("""{"type":"object","properties":{"recordId":{"type":"string"}},"required":["recordId"],"additionalProperties":false}""").RootElement.Clone();
            return new Tool
            {
                Name = name,
                Description = description,
                InputSchema = inputSchema,
                OutputSchema = outputSchema,
                Annotations = new ToolAnnotations
                {
                    ReadOnlyHint = readOnly,
                    DestructiveHint = false,
                    IdempotentHint = true,
                    OpenWorldHint = false
                }
            };
        }

        private static int GetFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private sealed class ListGate
        {
            internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class Counter
        {
            internal ListGate? NextListGate;
            internal int Calls;
            internal int LargeOutput;
            internal int Error;
        }
    }
}
