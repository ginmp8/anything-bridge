using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnythingBridge;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AnythingBridge.Tests;

internal static class ReviewedMcpConversionTests
{
    private const string SchemaId = "git-rev-list";
    private const string UnsupportedSchemaId = "git-status";
    private const string IntegrationId = "fixture-git-head";
    private const string ClientId = "fixture-git-client";

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var root = HttpReceiptRecoveryTests.CreatePrivateDirectory(
            Path.Combine(testRoot, "reviewed-mcp-conversion-" + Guid.NewGuid().ToString("N")));
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        try
        {
            const string gitPath = "/usr/bin/git";
            if (!File.Exists(gitPath))
                throw new InvalidOperationException("The Debian Git fixture requires /usr/bin/git.");

            var identity = await CommandExecutableDiscovery.InspectAsync(gitPath)
                ?? throw new InvalidOperationException("Could not fingerprint the installed Git CLI.");
            var (repository, expectedCommitIds) = await CreateInertRepositoryAsync(gitPath, root);
            await VerifySpecialFileRejectedAsync(root, check);

            var schema = await CaptureReviewedSchemaAsync(gitPath, identity.Sha256, ["rev-list", "-h"]);
            var registryPath = Path.GetFullPath(Path.Combine(root, "reviewed-schemas.json"));
            await CommandSchemaRegistry.RegisterAsync(registryPath, SchemaId, schema);

            using var generatedOutput = new StringWriter();
            using var generatedError = new StringWriter();
            var generatedExit = await BridgeCommand.RunAsync(
                ["generate", "mcp", "git", registryPath, SchemaId], generatedOutput, generatedError);
            check(generatedExit == 0 && generatedError.ToString().Length == 0,
                "a registered, reviewed Git schema generates the typed MCP contract");

            using var skillOutput = new StringWriter();
            using var skillError = new StringWriter();
            var skillExit = await BridgeCommand.RunAsync(
                ["generate", "skill", "mcp", "git", registryPath, SchemaId],
                TextReader.Null, false, skillOutput, skillError);
            var skillPath = Path.GetFullPath(Path.Combine(root, "git-SKILL.md"));
            await File.WriteAllTextAsync(skillPath, skillOutput.ToString(), new UTF8Encoding(false));
            using var checkOutput = new StringWriter();
            using var checkError = new StringWriter();
            var skillCheckExit = await BridgeCommand.RunAsync(
                ["generate", "skill", "check-mcp", "git", registryPath, SchemaId, skillPath],
                TextReader.Null, false, checkOutput, checkError);
            check(skillExit == 0 && skillCheckExit == 0 &&
                  skillOutput.ToString().Contains("git_recent_first_parent_commits", StringComparison.Ordinal) &&
                  skillOutput.ToString().Contains("reviewed command schema `" + SchemaId + "`", StringComparison.Ordinal) &&
                  !skillOutput.ToString().Contains(identity.ExecutablePath, StringComparison.Ordinal) &&
                  !skillOutput.ToString().Contains(repository, pathComparison),
                "Git Skill uses the actual reviewed descriptor, exact tool, and portable provenance without local paths");
            await File.AppendAllTextAsync(skillPath, "\nmodified\n", new UTF8Encoding(false));
            using var staleOutput = new StringWriter();
            using var staleError = new StringWriter();
            check(await BridgeCommand.RunAsync(
                      ["generate", "skill", "check-mcp", "git", registryPath, SchemaId, skillPath],
                      TextReader.Null, false, staleOutput, staleError) == 1,
                "Git MCP Skill drift check refuses modified output");
            using (var unsupportedOutput = new StringWriter())
            using (var unsupportedError = new StringWriter())
                check(await BridgeCommand.RunAsync(
                          ["generate", "skill", "mcp", "git", registryPath, UnsupportedSchemaId],
                          TextReader.Null, false, unsupportedOutput, unsupportedError) == 2 &&
                      unsupportedOutput.ToString().Length == 0,
                    "Git Skill refuses a reviewed but unsupported adapter descriptor");
            var malformedRegistry = Path.GetFullPath(Path.Combine(root, "malformed-schemas.json"));
            await File.WriteAllTextAsync(malformedRegistry, "{ malformed", new UTF8Encoding(false));
            using (var malformedOutput = new StringWriter())
            using (var malformedError = new StringWriter())
                check(await BridgeCommand.RunAsync(
                          ["generate", "skill", "mcp", "git", malformedRegistry, SchemaId],
                          TextReader.Null, false, malformedOutput, malformedError) == 2 &&
                      malformedOutput.ToString().Length == 0,
                    "Git Skill refuses a malformed reviewed schema registry without output");

            using var generated = JsonDocument.Parse(generatedOutput.ToString());
            var contract = generated.RootElement;
            var tool = contract.GetProperty("tool");
            var inputSchema = tool.GetProperty("inputSchema");
            var outputSchema = tool.GetProperty("outputSchema");
            var invocation = contract.GetProperty("fixedInvocation");
            var provenance = contract.GetProperty("schemaProvenance");
            check(contract.GetProperty("schemaVersion").GetInt32() == 1 &&
                  contract.GetProperty("authority").GetString() == "inventory-only" &&
                  contract.GetProperty("cli").GetString() == "git" &&
                  contract.GetProperty("kind").GetString() == GitHeadProbeMcp.RecentFirstParentCommitsToolName &&
                  tool.GetProperty("name").GetString() == GitHeadProbeMcp.RecentFirstParentCommitsToolName &&
                  ClosedEmptySchema(inputSchema) &&
                  provenance.GetProperty("registryVersion").GetInt32() == CommandSchemaRegistry.Version &&
                  provenance.GetProperty("schemaId").GetString() == SchemaId &&
                  provenance.GetProperty("schemaVersion").GetInt32() == CommandSchemaInventory.Version &&
                  provenance.GetProperty("commandPath").EnumerateArray().Select(item => item.GetString())
                      .SequenceEqual(["rev-list"]) &&
                  provenance.GetProperty("executableSha256").GetString() == identity.Sha256 &&
                  !generatedOutput.ToString().Contains(identity.ExecutablePath, StringComparison.Ordinal) &&
                  !generatedOutput.ToString().Contains(repository, pathComparison),
                "generated Git tool keeps the reviewed schema provenance without exposing local paths");
            check(invocation.GetProperty("argumentTransport").GetString() == "ProcessStartInfo.ArgumentList" &&
                  invocation.GetProperty("argvTemplate").EnumerateArray().Select(item => item.GetString())
                      .SequenceEqual(["-C", "{operatorPinnedRepositoryRoot}", "--no-pager", "--no-optional-locks",
                          "rev-list", "--first-parent", $"--max-count={GitHeadProbe.MaximumRecentFirstParentCommitIds}",
                          "HEAD", "--"]) &&
                  !invocation.GetProperty("acceptsCallerArguments").GetBoolean() &&
                  !invocation.GetProperty("usesShell").GetBoolean() &&
                  JsonElement.DeepEquals(outputSchema,
                      contract.GetProperty("resultContract").GetProperty("structuredContentSchema")) &&
                  contract.GetProperty("errorContract").GetProperty("isError").GetBoolean() &&
                  contract.GetProperty("errorContract").GetProperty("structuredContent").ValueKind == JsonValueKind.Null &&
                  !contract.GetProperty("errorContract").GetProperty("rawExceptionForwarded").GetBoolean() &&
                  !contract.GetProperty("errorContract").GetProperty("processStderrForwarded").GetBoolean(),
                "Git contract documents fixed argv and versioned structured success and generic error schemas");

            var registeredSchema = await CommandSchemaRegistry.InspectAsync(registryPath, SchemaId);
            var unsupportedSchema = registeredSchema with
            {
                Id = UnsupportedSchemaId,
                Schema = registeredSchema.Schema with
                {
                    Commands = registeredSchema.Schema.Commands
                        .Select(command => command with { CommandPath = ["status"] }).ToArray(),
                    Provenance = registeredSchema.Schema.Provenance
                        .Select(source => source with { CommandPath = ["status"] }).ToArray()
                }
            };
            check(!GeneratedMcpContract.TryCreateReviewedSchema("git", unsupportedSchema, out _),
                "the typed converter rejects a reviewed but unsupported Git command path");
            var arbitraryExecutable = registeredSchema with
            {
                Schema = registeredSchema.Schema with
                {
                    Executable = registeredSchema.Schema.Executable with
                    {
                        ExecutablePath = Path.Combine(root, "unapproved-git")
                    }
                }
            };
            check(!GeneratedMcpContract.TryCreateReviewedSchema("git", arbitraryExecutable, out _),
                "the typed converter rejects an arbitrary executable path even when a schema is reviewed");

            using (var output = new StringWriter())
            using (var error = new StringWriter())
                check(await BridgeCommand.RunAsync(
                          ["generate", "mcp", "git", registryPath, UnsupportedSchemaId], output, error) == 2 &&
                      output.ToString().Length == 0,
                    "a reviewed but unsupported Git command cannot generate an executable MCP contract");
            using (var output = new StringWriter())
            using (var error = new StringWriter())
                check(await BridgeCommand.RunAsync(
                          ["generate", "mcp", "git", registryPath, SchemaId, "--extra"], output, error) == 2 &&
                      output.ToString().Length == 0,
                    "generation rejects extra registry or command arguments");

            var catalogPath = Path.GetFullPath(Path.Combine(root, "integrations.json"));
            var grantsPath = Path.GetFullPath(Path.Combine(root, "grants.json"));
            check(await ScopedIntegrationCatalog.InitializeAsync(catalogPath),
                "Git integration uses the existing explicitly initialized scoped catalog");
            var wrongPinSchema = registeredSchema with
            {
                Schema = registeredSchema.Schema with
                {
                    Executable = registeredSchema.Schema.Executable with { Sha256 = new string('0', 64) }
                }
            };
            var wrongPinRejected = GeneratedMcpContract.TryCreateReviewedSchema("git", wrongPinSchema,
                out var wrongPinContract) && wrongPinContract is not null &&
                await ScopedIntegrationCatalog.RegisterGitAsync(
                    catalogPath, "fixture-git-wrong-pin", repository, wrongPinContract, CancellationToken.None) is null;
            check(wrongPinRejected, "Git registration rejects a reviewed schema with a stale executable pin");
            var nonRepository = Path.Combine(root, "not-a-repository");
            Directory.CreateDirectory(nonRepository);
            check(await ScopedIntegrationCatalog.RegisterGitAsync(
                      catalogPath, "fixture-git-wrong-resource", nonRepository,
                      GeneratedMcpContract.TryCreateReviewedSchema("git", registeredSchema, out var validContract)
                          ? validContract!
                          : throw new InvalidOperationException("The reviewed Git fixture contract is unavailable."),
                      CancellationToken.None) is null,
                "Git registration rejects a resource that is not the fixed normal local repository");
            using (var output = new StringWriter())
            using (var error = new StringWriter())
                check(await BridgeCommand.RunAsync(
                          ["gateway-catalog", "register-git", catalogPath, IntegrationId,
                              registryPath, SchemaId, repository, "--confirm"], output, error) == 0 &&
                      error.ToString().Length == 0,
                    "Git registration pins the reviewed executable and one inert repository resource");
            check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, IntegrationId, true),
                "Git integration remains disabled until the local operator enables it");

            var integration = (await ScopedIntegrationCatalog.ReadAsync(catalogPath))!
                .Single(item => item.Id == IntegrationId);
            check(integration.Enabled && integration.Kind == ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind &&
                  string.Equals(integration.ExecutablePath, identity.ExecutablePath, pathComparison) &&
                  integration.Sha256 == identity.Sha256 &&
                  string.Equals(integration.RepositoryRoot, repository, pathComparison) &&
                  integration.SchemaId == SchemaId && CommandExecutableDiscovery.IsSha256(integration.SchemaSha256),
                "the grant scope binds the pinned Git identity, reviewed schema hash, and repository path");

            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var cancellationToken = deadline.Token;
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var stderr = new ConcurrentQueue<string>();
            await WriteGrantsAsync(grantsPath, token, integration, Array.Empty<ScopedIntegrationBinding>(), cancellationToken);
            var runtimePin = await HttpReceiptRecoveryTests.ResolveRuntimeHostPinAsync();
            var cliAssembly = Path.GetFullPath(typeof(BridgeCommand).Assembly.Location);
            var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
            environment.Remove(GeneratedMcpStdioLauncher.TokenEnvironmentVariable);
            environment[GeneratedMcpStdioLauncher.TokenEnvironmentVariable] = token;
            var arguments = new[]
            {
                cliAssembly, "serve-stdio-generated", "git", IntegrationId,
                catalogPath, grantsPath, "--confirm"
            };
            check(arguments.All(argument => !argument.Contains(token, StringComparison.Ordinal)),
                "the fixture bearer is supplied only through the stdio child's environment");
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Command = runtimePin.ExecutablePath,
                Arguments = arguments,
                WorkingDirectory = root,
                InheritEnvironmentVariables = false,
                EnvironmentVariables = environment,
                StandardErrorLines = line => stderr.Enqueue(line),
                Name = "reviewed-git-mcp-fixture"
            });
            await using var client = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
            check(client.ServerInfo is { Name: "Anything Bridge generated integration", Version: "0.1.0" },
                "the official SDK client connects to the production CLI stdio server");

            check((await client.ListToolsAsync(cancellationToken: cancellationToken)).Count == 0 &&
                  IsDenied(await client.CallToolAsync(GitHeadProbeMcp.RecentFirstParentCommitsToolName,
                      cancellationToken: cancellationToken), token),
                "a valid client without the exact Git scope sees no tool and receives a generic denial");

            await WriteGrantsAsync(grantsPath, token, integration, [Bind(integration)], cancellationToken);
            var requestDigest = ScopedHttp.TokenDigest(token)
                ?? throw new InvalidOperationException("Could not derive the fixture bearer digest.");
            var authorized = await new ScopedIntegrationPolicy(catalogPath, grantsPath, TimeProvider.System)
                .AuthorizeAsync(requestDigest, IntegrationId, cancellationToken);
            CryptographicOperations.ZeroMemory(requestDigest);
            check(authorized is { Enabled: true } && authorized.ScopeFingerprint == integration.ScopeFingerprint,
                "the explicit scoped grant authorizes the same enabled Git descriptor before SDK discovery");
            var availableTools = await client.ListToolsAsync(cancellationToken: cancellationToken);
            check(availableTools.Count == 1,
                "an explicit live grant exposes one tool through the real SDK client");
            if (availableTools.Count == 1)
            {
                var actualTool = availableTools[0].ProtocolTool;
                check(actualTool.Name == GitHeadProbeMcp.RecentFirstParentCommitsToolName &&
                      ClosedEmptySchema(actualTool.InputSchema),
                    "the granted tool has its canonical name and closed input schema");
                check(actualTool.OutputSchema is { } actualOutput && JsonElement.DeepEquals(actualOutput, outputSchema),
                    "the granted tool exposes the generated structured output schema");
            }

            await VerifyStdioOnlyScopeAsync(catalogPath, grantsPath, token, check, cancellationToken);

            var success = await client.CallToolAsync(GitHeadProbeMcp.RecentFirstParentCommitsToolName,
                cancellationToken: cancellationToken);
            check(IsGitSuccess(success, expectedCommitIds, token),
                "the production stdio server returns exactly five first-parent commit IDs in order from the actual pinned Git CLI and inert merge repository");

            var nestedFlags = await client.CallToolAsync(GitHeadProbeMcp.RecentFirstParentCommitsToolName,
                new Dictionary<string, object?>
                {
                    ["flags"] = new Dictionary<string, object?> { ["--verify"] = true, ["--end-of-options"] = true }
                }, cancellationToken: cancellationToken);
            check(IsDenied(nestedFlags, token),
                "nested caller-supplied Git flags are rejected before adapter dispatch");
            var extraArgv = await client.CallToolAsync(GitHeadProbeMcp.RecentFirstParentCommitsToolName,
                new Dictionary<string, object?>
                {
                    ["argv"] = new[] { "rev-list", "--all", "--max-count=999" }
                }, cancellationToken: cancellationToken);
            check(IsDenied(extraArgv, token),
                "extra caller argv cannot widen the fixed first-parent and five-commit mapping");
            var invalidInput = await client.CallToolAsync(GitHeadProbeMcp.RecentFirstParentCommitsToolName,
                new Dictionary<string, object?> { ["revision"] = "HEAD~1" }, cancellationToken: cancellationToken);
            check(IsDenied(invalidInput, token),
                "unexpected Git input cannot select a different revision or repository");
            var unsupportedTool = await client.CallToolAsync("git_status",
                cancellationToken: cancellationToken);
            check(IsDenied(unsupportedTool, token),
                "an unsupported Git command name cannot route to an adapter");

            await WriteGrantsAsync(grantsPath, token, integration, Array.Empty<ScopedIntegrationBinding>(), cancellationToken);
            check((await client.ListToolsAsync(cancellationToken: cancellationToken)).Count == 0 &&
                  IsDenied(await client.CallToolAsync(GitHeadProbeMcp.RecentFirstParentCommitsToolName,
                      cancellationToken: cancellationToken), token),
                "revoking the exact grant removes the live tool and blocks subsequent dispatch");

            check(stderr.All(line => !line.Contains(token, StringComparison.Ordinal)) &&
                  !File.ReadAllText(grantsPath).Contains(token, StringComparison.Ordinal),
                "the stdio server and grant file disclose no fixture bearer");

            const string metadataId = "git-metadata-fixture";
            using (var output = new StringWriter())
            using (var error = new StringWriter())
                check(await BridgeCommand.RunAsync(
                          ["gateway-catalog", "register-git-metadata", catalogPath, metadataId,
                              identity.Sha256, repository, "--confirm"], output, error) == 0 &&
                      error.ToString().Length == 0,
                    "metadata registration creates its own pinned Git catalog entry without the reviewed rev-list schema");
            check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, metadataId, true),
                "metadata catalog entry remains disabled until separately enabled");
            var metadataIntegration = (await ScopedIntegrationCatalog.ReadAsync(catalogPath))!
                .Single(item => item.Id == metadataId);
            check(metadataIntegration.Kind == ScopedIntegrationCatalog.GitRecentFirstParentMetadataKind &&
                  metadataIntegration.Generation != integration.Generation &&
                  metadataIntegration.ScopeFingerprint != integration.ScopeFingerprint &&
                  metadataIntegration.SchemaId is null,
                "metadata uses an independent catalog kind, generation, and scope fingerprint");

            var metadataToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            await WriteGrantsAsync(grantsPath, metadataToken, integration, [Bind(integration)], cancellationToken);
            var metadataEnvironment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
            metadataEnvironment.Remove(GeneratedMcpStdioLauncher.TokenEnvironmentVariable);
            metadataEnvironment[GeneratedMcpStdioLauncher.TokenEnvironmentVariable] = metadataToken;
            var metadataTransport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Command = runtimePin.ExecutablePath,
                Arguments = [cliAssembly, "serve-stdio-generated", "git-metadata", metadataId,
                    catalogPath, grantsPath, "--confirm"],
                WorkingDirectory = root,
                InheritEnvironmentVariables = false,
                EnvironmentVariables = metadataEnvironment,
                StandardErrorLines = line => stderr.Enqueue(line),
                Name = "git-history-metadata-fixture"
            });
            await using var metadataClient = await McpClient.CreateAsync(metadataTransport, cancellationToken: cancellationToken);
            check((await metadataClient.ListToolsAsync(cancellationToken: cancellationToken)).Count == 0 &&
                  IsDenied(await metadataClient.CallToolAsync(
                      GitHeadProbeMcp.RecentFirstParentMetadataToolName, cancellationToken: cancellationToken), metadataToken),
                "the existing ID-only grant does not authorize the separately named metadata tool");

            await WriteGrantsAsync(grantsPath, metadataToken, metadataIntegration,
                [Bind(metadataIntegration)], cancellationToken);
            var metadataTools = await metadataClient.ListToolsAsync(cancellationToken: cancellationToken);
            check(metadataTools.Count == 1 &&
                  metadataTools[0].ProtocolTool.Name == GitHeadProbeMcp.RecentFirstParentMetadataToolName,
                "the exact metadata grant exposes only the metadata tool");
            var metadataExpectedResult = await RunGitAsync(gitPath, repository,
                ["--no-pager", "--no-optional-locks", "rev-list", "--timestamp", "--parents",
                 "--first-parent", "--max-count=5", "HEAD", "--"]);
            var metadataSuccess = await metadataClient.CallToolAsync(
                GitHeadProbeMcp.RecentFirstParentMetadataToolName, cancellationToken: cancellationToken);
            check(IsMetadataSuccess(metadataSuccess, metadataExpectedResult.StandardOutput, metadataToken),
                "granted metadata stdio call matches actual timestamp, ID and every actual parent from fixed Git");
            var metadataArgsDenied = await metadataClient.CallToolAsync(
                GitHeadProbeMcp.RecentFirstParentMetadataToolName,
                new Dictionary<string, object?> { ["revision"] = "--all" }, cancellationToken: cancellationToken);
            check(IsDenied(metadataArgsDenied, metadataToken),
                "metadata tool rejects caller-selected revision arguments");
            check(IsDenied(await metadataClient.CallToolAsync(
                      GitHeadProbeMcp.RecentFirstParentCommitsToolName, cancellationToken: cancellationToken), metadataToken),
                "metadata grant cannot authorize the existing ID-only tool");
            await WriteGrantsAsync(grantsPath, metadataToken, metadataIntegration,
                Array.Empty<ScopedIntegrationBinding>(), cancellationToken);
            check((await metadataClient.ListToolsAsync(cancellationToken: cancellationToken)).Count == 0 &&
                  IsDenied(await metadataClient.CallToolAsync(
                      GitHeadProbeMcp.RecentFirstParentMetadataToolName, cancellationToken: cancellationToken), metadataToken),
                "revoking the metadata grant removes its tool and blocks subsequent dispatch");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task VerifyStdioOnlyScopeAsync(string catalogPath, string grantsPath,
        string token, Action<bool, string> check, CancellationToken cancellationToken)
    {
        await using var app = ScopedIntegrationHttp.BuildApplication(0, catalogPath, grantsPath,
            new ScopedIntegrationDispatcher());
        await app.StartAsync(cancellationToken);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()
            ?.Addresses.Single() ?? throw new InvalidOperationException("Missing inert loopback endpoint.");
        using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(new Uri(address.TrimEnd('/') + "/"), "mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
            OAuth = null,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token }
        }, http);
        await using var httpClient = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
        check((await httpClient.ListToolsAsync(cancellationToken: cancellationToken)).Count == 0,
            "reviewed Git stdio grant does not widen the existing scoped HTTP gateway");
        var guessed = await httpClient.CallToolAsync(IntegrationId, cancellationToken: cancellationToken);
        check(guessed.IsError is true && guessed.StructuredContent is null &&
              guessed.Content is { Count: 1 } content && content[0] is TextContentBlock text &&
              text.Text == "The requested integration is unavailable or failed." &&
              !text.Text.Contains(token, StringComparison.Ordinal),
            "guessing the stdio-only integration ID over HTTP is denied");
    }

    private static async Task<CommandSchemaDocument> CaptureReviewedSchemaAsync(
        string executablePath, string sha256, IReadOnlyList<string> helpArguments)
    {
        var capture = await CommandSchemaCaptureRunner.CaptureHelpAsync(
            executablePath, sha256, helpArguments, operatorApproved: true);
        if (!CommandSchemaInventory.TryCreate([capture], Array.Empty<CommandSchemaCorrection>(),
                out var schema, out var error) || schema is null ||
            !schema.Commands.Any(command => command.CommandPath.SequenceEqual(helpArguments.Take(helpArguments.Count - 1))))
            throw new InvalidOperationException("The real Git help capture could not form a reviewed command schema: " + error);
        return schema;
    }

    private static async Task VerifySpecialFileRejectedAsync(string root, Action<bool, string> check)
    {
        var repository = Path.Combine(root, "fifo-repository");
        var gitDirectory = Path.Combine(repository, ".git");
        Directory.CreateDirectory(Path.Combine(gitDirectory, "objects"));
        await File.WriteAllTextAsync(Path.Combine(gitDirectory, "HEAD"), "ref: refs/heads/main\n");
        var fifo = Path.Combine(gitDirectory, "config");
        var create = new ProcessStartInfo("/usr/bin/mkfifo") { UseShellExecute = false };
        create.ArgumentList.Add(fifo);
        using var process = Process.Start(create) ?? throw new InvalidOperationException("Cannot create inert FIFO.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Cannot create inert FIFO.");
        var validation = Task.Run(() => GitRepositoryRoot.TryValidate(repository, out _));
        try
        {
            check(!await validation.WaitAsync(TimeSpan.FromSeconds(2)),
                "Linux repository validation rejects a FIFO config without blocking");
        }
        catch (TimeoutException)
        {
            check(false, "Linux repository validation rejects a FIFO config without blocking");
        }
    }

    private static async Task<(string Repository, string[] ExpectedCommitIds)> CreateInertRepositoryAsync(
        string gitPath, string root)
    {
        var repository = Path.GetFullPath(Path.Combine(root, "repository"));
        Directory.CreateDirectory(repository);
        RequireGitSuccess(await RunGitAsync(gitPath, repository, ["init", "--quiet", "--initial-branch=main"]));
        await File.WriteAllTextAsync(Path.Combine(repository, "tracked.txt"), "fixture-only\n", new UTF8Encoding(false));
        RequireGitSuccess(await RunGitAsync(gitPath, repository, ["add", "--", "tracked.txt"]));
        string[] identity = ["-c", "user.name=Anything Bridge Fixture", "-c", "user.email=fixture@example.invalid",
            "-c", "commit.gpgsign=false"];
        var mainHistory = new List<string>();
        async Task<string> Head()
        {
            var result = await RunGitAsync(gitPath, repository, ["rev-parse", "--verify", "HEAD^{commit}"]);
            if (result.ExitCode != 0 || !IsObjectId(result.StandardOutput.Trim()))
                throw new InvalidOperationException("The inert Git fixture did not produce a commit object ID.");
            return result.StandardOutput.Trim().ToLowerInvariant();
        }
        async Task Commit(string message)
        {
            RequireGitSuccess(await RunGitAsync(gitPath, repository,
                [.. identity, "commit", "--allow-empty", "--quiet", "-m", message]));
        }

        for (var i = 0; i < 7; i++)
        {
            await Commit($"inert main {i}");
            mainHistory.Add(await Head());
        }

        RequireGitSuccess(await RunGitAsync(gitPath, repository, ["switch", "--quiet", "-c", "fixture-side"]));
        await Commit("side parent");
        var sideId = await Head();
        RequireGitSuccess(await RunGitAsync(gitPath, repository, ["switch", "--quiet", "main"]));
        await Commit("first parent");
        mainHistory.Add(await Head());
        RequireGitSuccess(await RunGitAsync(gitPath, repository,
            [.. identity, "merge", "--quiet", "--no-ff", "--no-edit", "fixture-side"]));
        mainHistory.Add(await Head());
        string[] expected = mainHistory.AsEnumerable().Reverse().Take(5).ToArray();
        if (expected.Contains(sideId, StringComparer.Ordinal))
            throw new InvalidOperationException("Fixture expected history must exclude the second parent.");
        return (repository, expected);
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunGitAsync(
        string gitPath, string repository, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = gitPath,
            WorkingDirectory = repository,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment.Clear();
        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["HOME"] = repository;
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the pinned Git fixture process.");
        process.StandardInput.Close();
        var standardOutput = await process.StandardOutput.ReadToEndAsync();
        var standardError = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, standardOutput, standardError);
    }

    private static async Task WriteGrantsAsync(
        string path, string token, ScopedIntegration integration,
        IReadOnlyList<ScopedIntegrationBinding> scopes, CancellationToken cancellationToken)
    {
        var digestBytes = ScopedHttp.TokenDigest(token)
            ?? throw new InvalidOperationException("Could not derive the fixture bearer digest.");
        var digest = Convert.ToHexString(digestBytes).ToLowerInvariant();
        CryptographicOperations.ZeroMemory(digestBytes);
        var grant = new
        {
            version = 1,
            clients = new[]
            {
                new
                {
                    id = ClientId,
                    tokenDigest = digest,
                    expiresUtc = DateTimeOffset.UtcNow.AddMinutes(10),
                    scopes = scopes.Select(scope => new
                    {
                        scope.Id,
                        generation = scope.Generation.ToString("N"),
                        scope.ScopeFingerprint
                    }).ToArray()
                }
            }
        };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(grant,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)), new UTF8Encoding(false), cancellationToken);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static ScopedIntegrationBinding Bind(ScopedIntegration integration) =>
        new(integration.Id, integration.Generation, integration.ScopeFingerprint);

    private static bool ClosedEmptySchema(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object &&
        schema.GetProperty("type").GetString() == "object" &&
        schema.GetProperty("properties").ValueKind == JsonValueKind.Object &&
        !schema.GetProperty("properties").EnumerateObject().Any() &&
        schema.GetProperty("required").GetArrayLength() == 0 &&
        schema.GetProperty("additionalProperties").ValueKind == JsonValueKind.False;

    private static bool IsGitSuccess(CallToolResult result, IReadOnlyList<string> expectedCommitIds, string token) =>
        result.IsError is not true &&
        result.StructuredContent is { ValueKind: JsonValueKind.Object } value &&
        value.EnumerateObject().Select(property => property.Name).SequenceEqual(["version", "commitObjectIds"]) &&
        value.GetProperty("version").GetInt32() == 1 &&
        value.GetProperty("commitObjectIds").EnumerateArray().Select(item => item.GetString())
            .SequenceEqual(expectedCommitIds) &&
        result.Content is { Count: 1 } content && content[0] is TextContentBlock text &&
        text.Text.Contains(expectedCommitIds[0], StringComparison.Ordinal) && !text.Text.Contains(token, StringComparison.Ordinal);

    private static bool IsMetadataSuccess(CallToolResult result, string expectedText, string token)
    {
        if (result.IsError is true || result.StructuredContent is not { ValueKind: JsonValueKind.Object } value ||
            value.EnumerateObject().Select(property => property.Name).SequenceEqual(["version", "commits"]) is false ||
            value.GetProperty("version").GetInt32() != 1 || result.Content is not { Count: 1 } content ||
            content[0] is not TextContentBlock text || text.Text.Contains(token, StringComparison.Ordinal))
            return false;
        var expected = expectedText.TrimEnd('\r', '\n').Split('\n')
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        var actual = value.GetProperty("commits").EnumerateArray().ToArray();
        return expected.Length == actual.Length && actual.Select((record, index) =>
        {
            var fields = expected[index];
            return fields.Length >= 2 &&
                   record.EnumerateObject().Select(property => property.Name)
                       .SequenceEqual(["commitObjectId", "committerTimestamp", "parentObjectIds"]) &&
                   record.GetProperty("commitObjectId").GetString() == fields[1] &&
                   record.GetProperty("committerTimestamp").GetInt64() ==
                       long.Parse(fields[0], System.Globalization.CultureInfo.InvariantCulture) &&
                   record.GetProperty("parentObjectIds").EnumerateArray().Select(parent => parent.GetString())
                       .SequenceEqual(fields.Skip(2));
        }).All(matches => matches);
    }

    private static bool IsDenied(CallToolResult result, string token) =>
        result.IsError is true && result.StructuredContent is null &&
        result.Content is { Count: 1 } content && content[0] is TextContentBlock text &&
        text.Text == GeneratedMcpContract.DeniedMessage && !text.Text.Contains(token, StringComparison.Ordinal);

    private static bool IsObjectId(string value) =>
        value.Length is 40 or 64 && value.All(Uri.IsHexDigit);

    private static void RequireGitSuccess((int ExitCode, string StandardOutput, string StandardError) result)
    {
        if (result.ExitCode != 0)
            throw new InvalidOperationException("The inert Git fixture setup failed.");
    }
}
