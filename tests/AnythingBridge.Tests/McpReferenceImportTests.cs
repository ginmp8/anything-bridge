using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AnythingBridge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
            await VerifyOfficialSdkImportAndRemovalAsync(check, root, token);
            await VerifyDenialsAndBoundsAsync(check, root, token);
            await VerifyCancellationAsync(check, token);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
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
               root.GetProperty("version").GetInt32() == 1 &&
               review.GetProperty("trust").GetString() == "inventory-only" &&
               review.GetProperty("uri").GetString() == endpoint &&
               review.GetProperty("schemaSha256").GetString() == schemaHash &&
               review.GetProperty("permissionsGranted").ValueKind == JsonValueKind.False &&
               review.EnumerateObject().All(property => property.Name is
                   "trust" or "uri" or "serverName" or "serverVersion" or "toolName" or "readOnlyHint" or
                   "destructiveHint" or "schemaSha256" or "inputSchemaSha256" or "outputSchemaSha256" or
                   "inputSchema" or "outputSchema" or "permissionsGranted");
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunCliProcessAsync(
        string[] args,
        CancellationToken cancellationToken,
        bool forceBrokenProxy = false)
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
        process.StandardInput.Close();
        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, await outputTask, await errorTask);
    }

    private static void AddIfPresent(IDictionary<string, string?> environment, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) environment[name] = value;
    }

    private sealed class ReferenceFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Counter _counter;
        private readonly TimeSpan _delay;
        private readonly bool _redirect;
        private int _requests;
        private int _noCredentials = 1;
        private int _fixedEndpoint = 1;

        private ReferenceFixture(WebApplication app, Uri endpoint, Counter counter, TimeSpan delay, bool redirect)
        {
            _app = app;
            Endpoint = endpoint;
            _counter = counter;
            _delay = delay;
            _redirect = redirect;
        }

        internal Uri Endpoint { get; }
        internal int Port => Endpoint.Port;
        internal int RequestCount => Volatile.Read(ref _requests);
        internal int CallCount => Volatile.Read(ref _counter.Calls);
        internal bool SawNoCredentials => Volatile.Read(ref _noCredentials) == 1;
        internal bool ObservedOnlyFixedEndpoint => Volatile.Read(ref _fixedEndpoint) == 1;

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
            builder.Services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = ServerName, Version = ServerVersion };
                options.Handlers.ListToolsHandler = async (_, _) =>
                {
                    await Task.CompletedTask;
                    return new ListToolsResult { Tools = tools };
                };
                options.Handlers.CallToolHandler = async (_, _) =>
                {
                    await Task.CompletedTask;
                    Interlocked.Increment(ref counter.Calls);
                    return new CallToolResult
                    {
                        StructuredContent = JsonSerializer.SerializeToElement(new { status = "fixture" })
                    };
                };
            }).WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless);
            var app = builder.Build();
            var fixture = new ReferenceFixture(app, new Uri($"http://127.0.0.1:{port}/mcp"), counter, delay, redirect);
            app.Use(async (context, next) =>
            {
                Interlocked.Increment(ref fixture._requests);
                if (context.Request.Path != "/mcp") Interlocked.Exchange(ref fixture._fixedEndpoint, 0);
                if (context.Request.Headers.Authorization.Count > 0 || context.Request.Headers.Cookie.Count > 0)
                    Interlocked.Exchange(ref fixture._noCredentials, 0);
                if (fixture._redirect)
                {
                    context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
                    context.Response.Headers.Location = "http://127.0.0.1:9/mcp";
                    return;
                }
                if (fixture._delay > TimeSpan.Zero)
                    await Task.Delay(fixture._delay, context.RequestAborted);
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

        private sealed class Counter
        {
            internal int Calls;
        }
    }
}
