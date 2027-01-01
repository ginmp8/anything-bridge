using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnythingBridge;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class GeneratedMcpStdioTests
{
    private const string GhA = "generated-gh-a";
    private const string GhB = "generated-gh-b";
    private const string DotnetId = "generated-dotnet";
    private const string Account = "fixture-account";

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        VerifyContracts(check);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var root = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "generated-mcp-stdio-" + Guid.NewGuid().ToString("N"))));
        try
        {
            var catalogPath = Path.GetFullPath(Path.Combine(root, "integrations.json"));
            var grantsPath = Path.GetFullPath(Path.Combine(root, "grants.json"));
            var ghStarts = Path.Combine(root, "gh-starts.txt");
            var dotnetCalls = Path.Combine(root, "dotnet-runner-calls.txt");
            var dotnetStarts = Path.Combine(root, "dotnet-starts.txt");
            var dotnetObservation = Path.Combine(root, "dotnet-observation.json");
            var launcherCleared = Path.Combine(root, "launcher-cleared.txt");
            await File.WriteAllTextAsync(Path.Combine(root, "fixture-owner.txt"), "generated-mcp-stdio-fixture-v1", new UTF8Encoding(false), ct);
            await File.WriteAllTextAsync(ghStarts, "", new UTF8Encoding(false), ct);
            await File.WriteAllTextAsync(dotnetCalls, "", new UTF8Encoding(false), ct);
            await File.WriteAllTextAsync(dotnetStarts, "", new UTF8Encoding(false), ct);

            var ghDir = CreatePrivateDirectory(Path.Combine(root, "inert-gh"));
            var ghPath = Path.GetFullPath(Path.Combine(ghDir, OperatingSystem.IsWindows() ? "gh.exe" : "gh"));
            var ghBytes = Encoding.UTF8.GetBytes("inert pinned gh fixture; never executed\n");
            await File.WriteAllBytesAsync(ghPath, ghBytes, ct);
            SetOwnerOnlyExecutable(ghPath);
            var ghSha = Sha256(ghBytes);

            var profileDir = CreatePrivateDirectory(Path.Combine(root, "synthetic-gh-profile"));
            await File.WriteAllTextAsync(Path.Combine(profileDir, "hosts.yml"),
                "github.com:\n  user: fixture-account\n", new UTF8Encoding(false), ct);
            var profileResult = TrustedGhProfile.TryCreate(Account, profileDir);
            var profile = profileResult.Value ?? throw new InvalidOperationException(
                "Could not create the credential-free synthetic GitHub profile.");
            check(profileResult.IsValid && await profile.IsActiveAccountAsync(ct),
                "generated stdio uses only the matching credential-free synthetic GitHub profile");

            string dotnetPath;
            string dotnetSha;
            var standardDotnetHost = DotnetSdkHostPin.DefaultHost();
            var hasSupportedDotnetHost = standardDotnetHost is not null && File.Exists(standardDotnetHost) &&
                (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() &&
                    LinuxRegularFile.TryGetIdentity(standardDotnetHost, out _));
            if (OperatingSystem.IsWindows() && !hasSupportedDotnetHost)
                throw new InvalidOperationException("The standard Windows dotnet host is missing.");
            if (hasSupportedDotnetHost)
            {
                dotnetPath = Path.GetFullPath(standardDotnetHost!);
                dotnetSha = await HashFileAsync(dotnetPath, ct);
            }
            else
            {
                var inertDir = CreatePrivateDirectory(Path.Combine(root, "inert-dotnet"));
                dotnetPath = Path.GetFullPath(Path.Combine(inertDir, "dotnet"));
                var bytes = Encoding.UTF8.GetBytes("inert non-Windows dotnet descriptor; never executed\n");
                await File.WriteAllBytesAsync(dotnetPath, bytes, ct);
                SetOwnerOnlyExecutable(dotnetPath);
                dotnetSha = Sha256(bytes);
            }

            check(await ScopedIntegrationCatalog.InitializeAsync(catalogPath, ct),
                "generated stdio uses an explicitly initialized catalog");
            var ghA = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, GhA,
                ScopedIntegrationCatalog.GitHubRepositoryMetadataKind, ghPath, ghSha,
                Account, "acme", "widgets", ct)
                ?? throw new InvalidOperationException("Could not register generated GH scope A.");
            var ghB = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, GhB,
                ScopedIntegrationCatalog.GitHubRepositoryMetadataKind, ghPath, ghSha,
                Account, "acme", "widgets", ct)
                ?? throw new InvalidOperationException("Could not register generated GH scope B.");
            var sdk = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, DotnetId,
                ScopedIntegrationCatalog.DotnetSdkInventoryKind, dotnetPath, dotnetSha,
                cancellationToken: ct)
                ?? throw new InvalidOperationException("Could not register the generated .NET scope.");
            var sdkVersionId = "dotnet-version-fixture";
            var sdkVersion = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, sdkVersionId,
                ScopedIntegrationCatalog.DotnetSdkVersionKind, dotnetPath, dotnetSha, cancellationToken: ct)
                ?? throw new InvalidOperationException("Could not register the generated .NET version scope.");
            check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, ghA.Id, true, ct) &&
                  await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, ghB.Id, true, ct) &&
                  await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, sdk.Id, true, ct) &&
                  await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, sdkVersion.Id, true, ct),
                "only explicitly enabled typed integrations are available to generated stdio");

            var ghContract = RequireContract("gh");
            var dotnetContract = RequireContract("dotnet");
            var dotnetVersionContract = RequireContract("dotnet-version");
            var tokenA = NewToken();
            var tokenB = NewToken();
            var dotnetToken = NewToken();
            var dotnetVersionToken = NewToken();
            var tokens = new[] { tokenA, tokenB, dotnetToken, dotnetVersionToken };
            var expiry = DateTimeOffset.UtcNow.AddMinutes(10);
            var stderr = new List<ConcurrentQueue<string>>();
            var runtimePin = await ResolveRuntimeHostPinAsync();
            var assembly = Path.GetFullPath(typeof(GeneratedMcpStdioTests).Assembly.Location);
            if (!File.Exists(assembly))
                throw new InvalidOperationException("The test assembly is unavailable to the stdio subprocess fixture.");

            await WriteGrantsAsync(grantsPath,
                [new ClientGrant("stdio-gh-a", tokenA, expiry, Array.Empty<ScopedIntegrationBinding>())], ct);
            check(GeneratedMcpStdio.IsValidConfiguration("gh", GhA, catalogPath, grantsPath) &&
                  !GeneratedMcpStdio.IsValidConfiguration("gh repo view", GhA, catalogPath, grantsPath) &&
                  !GeneratedMcpStdio.IsValidConfiguration("gh", GhA, Path.GetFileName(catalogPath), grantsPath) &&
                  !GeneratedMcpStdio.IsValidConfiguration("gh", GhA, catalogPath, catalogPath),
                "generated stdio accepts only a canonical CLI, absolute paths, and distinct local files");

            var oversizedChild = await RunOversizedFrameChildAsync(runtimePin, assembly, catalogPath,
                grantsPath, root, tokenA, ct);
            check(oversizedChild.ControlAccepted && oversizedChild.ExitCode == 0 && oversizedChild.StandardOutput.Length == 0 &&
                  Lines(ghStarts).Length == 0,
                "generated stdio rejects an oversized raw ping before SDK parsing, ignores a trailing valid frame, and has no adapter effect");

            var stderrA = new ConcurrentQueue<string>();
            stderr.Add(stderrA);
            {
                var transportA = CreateTransport(runtimePin, assembly, "gh", GhA,
                    catalogPath, grantsPath, root, tokenA, stderrA);
                await using var clientA = await McpClient.CreateAsync(transportA, cancellationToken: ct);
                check(clientA.ServerInfo is
                    { Name: "Anything Bridge generated integration", Version: "0.1.0" },
                    "the official SDK client negotiates with the real generated stdio server");
                var noScopeTools = await clientA.ListToolsAsync(cancellationToken: ct);
                check(noScopeTools.Count == 0 && Lines(ghStarts).Length == 0,
                    "a valid bearer with no grant sees no tool and starts no adapter");
                var noScopeCall = await clientA.CallToolAsync(ghContract.ToolName, cancellationToken: ct);
                check(IsDenied(noScopeCall, tokenA) && Lines(ghStarts).Length == 0,
                    "a valid bearer without a scope is denied with no adapter start");

                await WriteGrantsAsync(grantsPath,
                    [new ClientGrant("stdio-gh-a", tokenA, expiry, [Bind(ghA)])], ct);
                var before = await clientA.ListToolsAsync(cancellationToken: ct);
                check(HasExactTool(before, ghContract) && Lines(ghStarts).Length == 0,
                    "granting the selected GH scope exposes exactly its closed tool without dispatch");
                var successA = await clientA.CallToolAsync(ghContract.ToolName, cancellationToken: ct);
                check(IsGhSuccess(successA, GhHttpBackendTests.MarkerA, tokenA) &&
                      Lines(ghStarts).SequenceEqual([GhA]),
                    "the generated GH call reaches the existing metadata backend through the inert test assembly");

                var nestedFlags = await clientA.CallToolAsync(ghContract.ToolName,
                    new Dictionary<string, object?> { ["argv"] = new[] { "repo", "view", "acme/widgets" } },
                    cancellationToken: ct);
                check(IsDenied(nestedFlags, tokenA) && Lines(ghStarts).SequenceEqual([GhA]),
                    "nested caller-supplied flags are rejected before another GH process starts");

                var wrongTool = await clientA.CallToolAsync(dotnetContract.ToolName, cancellationToken: ct);
                check(IsDenied(wrongTool, tokenA) && Lines(ghStarts).SequenceEqual([GhA]),
                    "an unsupported typed tool name cannot route to another integration or start GH");

                var listedBeforeRevoke = await clientA.ListToolsAsync(cancellationToken: ct);
                await WriteGrantsAsync(grantsPath,
                    [new ClientGrant("stdio-gh-b", tokenB, expiry, [Bind(ghB)])], ct);
                var revokedA = await clientA.CallToolAsync(ghContract.ToolName, cancellationToken: ct);
                check(HasExactTool(listedBeforeRevoke, ghContract) &&
                      IsDenied(revokedA, tokenA) &&
                      (await clientA.ListToolsAsync(cancellationToken: ct)).Count == 0 &&
                      Lines(ghStarts).SequenceEqual([GhA]),
                    "revocation after list and before call is rechecked in the same child with no new start");
            }

            var stderrB = new ConcurrentQueue<string>();
            stderr.Add(stderrB);
            {
                var transportB = CreateTransport(runtimePin, assembly, "gh", GhB,
                    catalogPath, grantsPath, root, tokenB, stderrB);
                await using var clientB = await McpClient.CreateAsync(transportB, cancellationToken: ct);
                var toolsB = await clientB.ListToolsAsync(cancellationToken: ct);
                var successB = await clientB.CallToolAsync(ghContract.ToolName, cancellationToken: ct);
                check(HasExactTool(toolsB, ghContract) &&
                      IsGhSuccess(successB, GhHttpBackendTests.MarkerB, tokenB) &&
                      Lines(ghStarts).SequenceEqual([GhA, GhB]),
                    "an independent grant and bearer retain a positive control after A is revoked");
            }

            var stderrDotnet = new ConcurrentQueue<string>();
            stderr.Add(stderrDotnet);
            await WriteGrantsAsync(grantsPath,
                [new ClientGrant("stdio-dotnet", dotnetToken, expiry, Array.Empty<ScopedIntegrationBinding>())], ct);
            {
                var transport = CreateTransport(runtimePin, assembly, "dotnet", DotnetId,
                    catalogPath, grantsPath, root, dotnetToken, stderrDotnet);
                await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
                check((await client.ListToolsAsync(cancellationToken: ct)).Count == 0 &&
                      IsDenied(await client.CallToolAsync(dotnetContract.ToolName, cancellationToken: ct), dotnetToken),
                    "an independent official client without the exact .NET grant sees no tool and is denied");
                await WriteGrantsAsync(grantsPath,
                    [new ClientGrant("stdio-dotnet", dotnetToken, expiry, [Bind(sdk)])], ct);
                var tools = await client.ListToolsAsync(cancellationToken: ct);
                var extraArguments = await client.CallToolAsync(dotnetContract.ToolName,
                    new Dictionary<string, object?> { ["argv"] = new[] { "build", "/arbitrary/project.csproj" } },
                    cancellationToken: ct);
                check(IsDenied(extraArguments, dotnetToken) && Lines(dotnetCalls).Length == 0,
                    "unexpected .NET arguments are denied before the standard host starts");
                var result = await client.CallToolAsync(dotnetContract.ToolName, cancellationToken: ct);
                check(HasExactTool(tools, dotnetContract),
                    "the generated .NET tool is exposed only for its explicit scope");
                if (hasSupportedDotnetHost)
                    check(IsDotnetSuccess(result, dotnetSha, dotnetToken),
                        "generated stdio returns an inventory from the standard pinned platform dotnet host");
                else
                    check(IsDenied(result, dotnetToken),
                        "an unsupported-platform granted dotnet scope is denied before execution");
            }

            await WriteGrantsAsync(grantsPath,
                [new ClientGrant("stdio-dotnet-version", dotnetVersionToken, expiry, [Bind(sdkVersion)])], ct);
            var stderrVersion = new ConcurrentQueue<string>();
            stderr.Add(stderrVersion);
            {
                var transport = CreateTransport(runtimePin, assembly, "dotnet-version", sdkVersionId,
                    catalogPath, grantsPath, root, dotnetVersionToken, stderrVersion);
                await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
                var tools = await client.ListToolsAsync(cancellationToken: ct);
                var versionResult = await client.CallToolAsync(dotnetVersionContract.ToolName, cancellationToken: ct);
                if (hasSupportedDotnetHost)
                    check(HasExactTool(tools, dotnetVersionContract) && IsDotnetVersionSuccess(versionResult, dotnetSha),
                        "the separate version grant reaches real --version through official MCP stdio");
                else
                    check(IsDenied(versionResult, dotnetVersionToken),
                        "unsupported host denies the version operation before launch");
            }

            var observation = ReadDotnetObservation(Path.Combine(root, "dotnet-observation.json"));
            if (hasSupportedDotnetHost)
                check(Lines(dotnetCalls).SequenceEqual(["called", "called"]) &&
                      Lines(dotnetStarts).SequenceEqual(["started", "started"]) &&
                      observation is { Calls: 1, Exact: true, Started: true },
                    "the supported platform used exact sanitized inventory and version invocations through the real runner");
            else
                check(Lines(dotnetCalls).Length == 0 && Lines(dotnetStarts).Length == 0 &&
                      observation is { Calls: 0, Exact: false, Started: false },
                    "unsupported platforms deny before the dotnet process runner is called");

            var wrongPinRunner = new FixtureDotnetRunner(dotnetCalls, dotnetStarts, dotnetObservation);
            var wrongPin = await new ScopedIntegrationDispatcher(_ => null, dotnetRunner: wrongPinRunner)
                .DispatchAsync(sdk with { Enabled = true, Sha256 = new string('0', 64) }, ct);
            check(wrongPin.IsError is true && wrongPinRunner.Calls == 0,
                "a wrong executable digest is rejected before the pinned host process runner");
            var wrongPath = await new ScopedIntegrationDispatcher(_ => null, dotnetRunner: wrongPinRunner)
                .DispatchAsync(sdk with { Enabled = true, ExecutablePath = Path.Combine(root, "other-dotnet") }, ct);
            check(wrongPath.IsError is true && wrongPinRunner.Calls == 0,
                "a nonstandard executable path is rejected before the pinned host process runner");
            var wrongVersionPin = await new ScopedIntegrationDispatcher(_ => null, dotnetRunner: wrongPinRunner)
                .DispatchAsync(sdkVersion with { Enabled = true, Sha256 = new string('0', 64) }, ct);
            var wrongVersionPath = await new ScopedIntegrationDispatcher(_ => null, dotnetRunner: wrongPinRunner)
                .DispatchAsync(sdkVersion with { Enabled = true, ExecutablePath = Path.Combine(root, "other-dotnet") }, ct);
            check(wrongVersionPin.IsError is true && wrongVersionPath.IsError is true && wrongPinRunner.Calls == 0,
                "wrong version-operation digest and host paths are rejected before process launch");

            check(Lines(launcherCleared).SequenceEqual([GhA, GhA, GhB, DotnetId, sdkVersionId]),
                "every fixture launcher consumes and clears its bearer environment before dispatch");
            if (hasSupportedDotnetHost)
            {
                // Also use the published production CLI parser and default
                // dispatcher rather than the test-only child for this real host.
                await WriteGrantsAsync(grantsPath, [
                    new ClientGrant("stdio-dotnet", dotnetToken, expiry, [Bind(sdk)]),
                    new ClientGrant("stdio-dotnet-version", dotnetVersionToken, expiry, [Bind(sdkVersion)])], ct);
                var cliAssembly = Path.GetFullPath(typeof(BridgeCommand).Assembly.Location);
                var productionStderr = new ConcurrentQueue<string>();
                stderr.Add(productionStderr);
                var transport = CreateTransport(runtimePin, cliAssembly, "dotnet", DotnetId,
                    catalogPath, grantsPath, root, dotnetToken, productionStderr, production: true);
                await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
                check(HasExactTool(await client.ListToolsAsync(cancellationToken: ct), dotnetContract) &&
                      IsDotnetSuccess(await client.CallToolAsync(dotnetContract.ToolName, cancellationToken: ct),
                          dotnetSha, dotnetToken),
                    "the actual generated production stdio CLI executes the standard platform SDK inventory with a scoped grant");
                var versionStderr = new ConcurrentQueue<string>();
                stderr.Add(versionStderr);
                var versionTransport = CreateTransport(runtimePin, cliAssembly, "dotnet-version", sdkVersionId,
                    catalogPath, grantsPath, root, dotnetVersionToken, versionStderr, production: true);
                await using var versionClient = await McpClient.CreateAsync(versionTransport, cancellationToken: ct);
                check(HasExactTool(await versionClient.ListToolsAsync(cancellationToken: ct), dotnetVersionContract) &&
                      IsDotnetVersionSuccess(await versionClient.CallToolAsync(dotnetVersionContract.ToolName, cancellationToken: ct), dotnetSha),
                    "the actual production stdio CLI runs the separately granted version operation");
            }
            check(stderr.All(lines => lines.All(line =>
                    !tokens.Any(secret => line.Contains(secret, StringComparison.Ordinal)))),
                "stdio child stderr contains no raw bearer");
            check(!File.ReadAllText(grantsPath).Contains(tokenA, StringComparison.Ordinal) &&
                  !File.ReadAllText(grantsPath).Contains(tokenB, StringComparison.Ordinal) &&
                  !File.ReadAllText(grantsPath).Contains(dotnetToken, StringComparison.Ordinal),
                "the persisted grant file contains digests and scopes, never bearer tokens");

            var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToArray();
            check(tokens.All(secret => files.All(path =>
                    !File.ReadAllText(path).Contains(secret, StringComparison.Ordinal))),
                "no test-owned file or process marker persists a raw bearer");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static async Task<int> RunChildAsync(
        string cli, string integrationId, string catalogPath, string grantsPath, string fixtureRoot)
    {
        var root = ResolvePhysicalPath(Path.GetFullPath(fixtureRoot));
        const string fixturePrefix = "generated-mcp-stdio-";
        var directoryName = Path.GetFileName(root);
        if (directoryName is null || !directoryName.StartsWith(fixturePrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(directoryName[fixturePrefix.Length..], "N", out _) ||
            !File.Exists(Path.Combine(root, "fixture-owner.txt")) ||
            await File.ReadAllTextAsync(Path.Combine(root, "fixture-owner.txt")) != "generated-mcp-stdio-fixture-v1" ||
            (cli == "gh" ? integrationId is not (GhA or GhB) :
                cli == "dotnet" ? integrationId != DotnetId :
                cli != "dotnet-version" || integrationId != "dotnet-version-fixture"))
            return 2;
        var pathComparer = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!string.Equals(Path.GetFullPath(catalogPath), Path.GetFullPath(Path.Combine(root, "integrations.json")),
                pathComparer) ||
            !string.Equals(Path.GetFullPath(grantsPath), Path.GetFullPath(Path.Combine(root, "grants.json")),
                pathComparer) ||
            !GeneratedMcpStdio.IsValidConfiguration(cli, integrationId, catalogPath, grantsPath) ||
            !GeneratedMcpContract.TryCreate(cli, out var contract) || contract is null)
            return 2;

        var digest = GeneratedMcpStdioLauncher.TryTakeTokenDigest();
        if (digest is not { Length: 32 } ||
            Environment.GetEnvironmentVariable(GeneratedMcpStdioLauncher.TokenEnvironmentVariable) is not null)
        {
            if (digest is not null)
                CryptographicOperations.ZeroMemory(digest);
            return 2;
        }

        var ghStarts = Path.Combine(root, "gh-starts.txt");
        var dotnetRunner = new FixtureDotnetRunner(
            Path.Combine(root, "dotnet-runner-calls.txt"),
            Path.Combine(root, "dotnet-starts.txt"),
            Path.Combine(root, "dotnet-observation.json"), cli == "dotnet-version" ? "--version" : "--list-sdks");
        try
        {
            await File.AppendAllTextAsync(Path.Combine(root, "launcher-cleared.txt"),
                integrationId + "\n", new UTF8Encoding(false));
            await dotnetRunner.WriteObservationAsync();
            var dispatcher = await CreateDispatcherAsync(root, integrationId, ghStarts, dotnetRunner);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await GeneratedMcpStdio.RunAsync(contract, integrationId, catalogPath, grantsPath,
                digest, dispatcher, timeout.Token);
            return 0;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    private static async Task<ScopedIntegrationDispatcher> CreateDispatcherAsync(
        string root, string integrationId, string startsPath, FixtureDotnetRunner dotnetRunner)
    {
        var profileDirectory = ResolvePhysicalPath(Path.Combine(root, "synthetic-gh-profile"));
        var profileResult = TrustedGhProfile.TryCreate(Account, profileDirectory);
        var profile = profileResult.Value ?? throw new InvalidOperationException(
            "The test child could not load its synthetic GitHub profile.");
        if (!profileResult.IsValid || !await profile.IsActiveAccountAsync(CancellationToken.None))
            throw new InvalidOperationException("The test child GitHub profile is not the expected fixture account.");

        TrustedGhProfile? ProfileForAccount(string account) =>
            string.Equals(account, Account, StringComparison.OrdinalIgnoreCase) ? profile : null;

        var ghPath = Path.GetFullPath(Path.Combine(root, "inert-gh",
            OperatingSystem.IsWindows() ? "gh.exe" : "gh"));
        var ghPin = GhExecutableIdentity.TryCreate(
            await GhDiscovery.InspectAsync(ghPath, CancellationToken.None)).Value
            ?? throw new InvalidOperationException("The test child could not inspect its pinned GH fixture.");
        var runtimePin = await ResolveRuntimeHostPinAsync();
        var assembly = Path.GetFullPath(typeof(GeneratedMcpStdioTests).Assembly.Location);
        var marker = integrationId switch
        {
            GhA => GhHttpBackendTests.MarkerA,
            GhB => GhHttpBackendTests.MarkerB,
            _ => null
        };

        bool StartInertGh(Process process)
        {
            var info = process.StartInfo;
            var noBearer = info.Environment.Keys.All(key =>
                !key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(key, GeneratedMcpStdioLauncher.TokenEnvironmentVariable,
                    StringComparison.OrdinalIgnoreCase));
            if (marker is null || !noBearer ||
                !GhHttpBackendTests.HasExactGhStartInfo(info, ghPin, profile) ||
                !runtimePin.MatchesCurrentAsync(CancellationToken.None).GetAwaiter().GetResult())
                return false;

            var fixtureStart = DotnetSdkHostProbe.CreateStartInfo(runtimePin);
            fixtureStart.ArgumentList.Clear();
            fixtureStart.ArgumentList.Add(assembly);
            fixtureStart.ArgumentList.Add("--gh-http-metadata-fixture");
            fixtureStart.ArgumentList.Add(marker);
            process.StartInfo = fixtureStart;
            if (!process.Start())
                return false;
            File.AppendAllText(startsPath, integrationId + "\n", new UTF8Encoding(false));
            return true;
        }

        return new ScopedIntegrationDispatcher(ProfileForAccount, StartInertGh, dotnetRunner);
    }

    private static StdioClientTransport CreateTransport(
        DotnetSdkHostPin runtimePin, string assembly, string cli, string id,
        string catalogPath, string grantsPath, string root, string token, ConcurrentQueue<string> stderr,
        bool production = false)
    {
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        environment.Remove(GeneratedMcpStdioLauncher.TokenEnvironmentVariable);
        environment["DOTNET_ROOT"] = Path.GetDirectoryName(runtimePin.ExecutablePath);
        environment.Add(GeneratedMcpStdioLauncher.TokenEnvironmentVariable, token);
        var arguments = production
            ? new[] { assembly, "serve-stdio-generated", cli, id, catalogPath, grantsPath, "--confirm" }
            : new[] { assembly, "--generated-mcp-stdio-fixture", cli, id, catalogPath, grantsPath, root };
        if (arguments.Any(value => value.Contains(token, StringComparison.Ordinal)) ||
            string.Equals(runtimePin.ExecutablePath, token, StringComparison.Ordinal))
            throw new InvalidOperationException("Bearer material cannot appear in process arguments.");

        return new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = runtimePin.ExecutablePath,
            Arguments = arguments,
            WorkingDirectory = Path.GetDirectoryName(assembly),
            InheritEnvironmentVariables = false,
            EnvironmentVariables = environment,
            StandardErrorLines = line => stderr.Enqueue(line),
            Name = "generated-mcp-" + cli + "-" + id
        });
    }

    private static async Task<(int ExitCode, bool ControlAccepted, string StandardOutput)> RunOversizedFrameChildAsync(
        DotnetSdkHostPin runtimePin, string assembly, string catalogPath, string grantsPath,
        string root, string token, CancellationToken cancellationToken)
    {
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        environment.Remove(GeneratedMcpStdioLauncher.TokenEnvironmentVariable);
        environment["DOTNET_ROOT"] = Path.GetDirectoryName(runtimePin.ExecutablePath);
        environment.Add(GeneratedMcpStdioLauncher.TokenEnvironmentVariable, token);
        var start = new ProcessStartInfo
        {
            FileName = runtimePin.ExecutablePath,
            WorkingDirectory = Path.GetDirectoryName(assembly)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(assembly);
        start.ArgumentList.Add("--generated-mcp-stdio-fixture");
        start.ArgumentList.Add("gh");
        start.ArgumentList.Add(GhA);
        start.ArgumentList.Add(catalogPath);
        start.ArgumentList.Add(grantsPath);
        start.ArgumentList.Add(root);
        start.Environment.Clear();
        foreach (var (key, value) in environment)
            start.Environment[key] = value;

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not launch the generated stdio raw-frame fixture.");
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.StandardInput.WriteAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"inert-frame-probe\",\"version\":\"1\"}}}\n");
            await process.StandardInput.FlushAsync(cancellationToken);
            var initialize = await process.StandardOutput.ReadLineAsync(cancellationToken) ?? "";
            await process.StandardInput.WriteAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}\n");
            await process.StandardInput.FlushAsync(cancellationToken);
            var control = await process.StandardOutput.ReadLineAsync(cancellationToken) ?? "";
            var accepted = initialize.Contains("\"id\":1", StringComparison.Ordinal) &&
                           control.Contains("\"id\":2", StringComparison.Ordinal);
            var oversized = "{\"jsonrpc\":\"2.0\",\"id\":99,\"method\":\"ping\",\"params\":{\"padding\":\"" +
                            new string('x', BoundedMcpStdioInputStream.MaximumFrameBytes) + "\"}}\n";
            var trailing = "{\"jsonrpc\":\"2.0\",\"id\":100,\"method\":\"ping\"}\n";
            await process.StandardInput.WriteAsync((oversized + trailing).AsMemory(), cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
            var reply = await process.StandardOutput.ReadLineAsync(cancellationToken) ?? "";
            process.StandardInput.Close();
            var tailTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            _ = await stderrTask;
            return (process.ExitCode, accepted, reply + await tailTask);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static void VerifyContracts(Action<bool, string> check)
    {
        check(GeneratedMcpContract.TryCreate("gh", out var gh) && gh is not null &&
              gh.Cli == "gh" && gh.Kind == GeneratedMcpKind.GitHubRepositoryMetadata &&
              gh.ToolName == "github_repository_metadata",
            "GH maps to exactly one canonical generated MCP contract");
        check(GeneratedMcpContract.TryCreate("dotnet", out var dotnet) && dotnet is not null &&
              dotnet.Cli == "dotnet" && dotnet.Kind == GeneratedMcpKind.DotnetSdkInventory &&
              dotnet.ToolName == "dotnet_sdk_inventory",
            ".NET maps to exactly one canonical generated MCP contract");
        foreach (var name in new string?[]
                 {
                     null, "", " ", "gh repo view", "gh --version", "gh;whoami",
                     "dotnet --list-sdks", "powershell", "cmd.exe", "bash -c", "node"
                 })
            check(!GeneratedMcpContract.TryCreate(name, out var unsupported) && unsupported is null,
                "unsupported CLI names, nested commands, and shell strings are rejected");

        if (gh is null || dotnet is null)
            return;
        var ghTool = gh.CreateTool();
        var dotnetTool = dotnet.CreateTool();
        check(ClosedEmptySchema(ghTool.InputSchema) && ClosedEmptySchema(dotnetTool.InputSchema),
            "generated MCP tools accept no input fields and reject additional properties");
        check(ghTool.Annotations is { ReadOnlyHint: true, DestructiveHint: false, IdempotentHint: true } &&
              dotnetTool.Annotations is { ReadOnlyHint: true, DestructiveHint: false, IdempotentHint: true },
            "both contracts are read-only, non-destructive, and idempotent");
        VerifySerializedContract(check, gh, "gh", "github_repository_metadata",
            ["repo", "view", "github.com/{operatorPinnedOwner}/{operatorPinnedRepository}", "--json",
                "name,description,url,visibility,isPrivate,defaultBranchRef"]);
        VerifySerializedContract(check, dotnet, "dotnet", "dotnet_sdk_inventory", ["--list-sdks"]);
    }

    private static void VerifySerializedContract(
        Action<bool, string> check, GeneratedMcpContract contract,
        string cli, string toolName, string[] argv)
    {
        using var document = JsonDocument.Parse(contract.ToJson());
        var root = document.RootElement;
        var invocation = root.GetProperty("fixedInvocation");
        var result = root.GetProperty("resultContract");
        var error = root.GetProperty("errorContract");
        check(root.GetProperty("schemaVersion").GetInt32() == GeneratedMcpContract.SchemaVersion &&
              root.GetProperty("authority").GetString() == GeneratedMcpContract.InventoryOnlyAuthority &&
              root.GetProperty("cli").GetString() == cli &&
              root.GetProperty("kind").GetString() == toolName &&
              root.GetProperty("tool").GetProperty("name").GetString() == toolName,
            "serialized contract names its exact version, authority, CLI, kind, and tool");
        check(invocation.GetProperty("usesShell").ValueKind == JsonValueKind.False &&
              invocation.GetProperty("acceptsCallerArguments").ValueKind == JsonValueKind.False &&
              invocation.GetProperty("argumentTransport").GetString() == "ProcessStartInfo.ArgumentList" &&
              invocation.GetProperty("argvTemplate").EnumerateArray().Select(x => x.GetString())
                  .SequenceEqual(argv),
            "serialized contract fixes a closed argv and never uses a shell");
        check(JsonNode.DeepEquals(
                  JsonNode.Parse(result.GetProperty("structuredContentSchema").GetRawText()),
                  JsonNode.Parse(contract.CreateTool().OutputSchema!.Value.GetRawText())) &&
              error.GetProperty("rawExceptionForwarded").ValueKind == JsonValueKind.False &&
              error.GetProperty("processStderrForwarded").ValueKind == JsonValueKind.False &&
              error.GetProperty("isError").ValueKind == JsonValueKind.True &&
              error.GetProperty("structuredContent").ValueKind == JsonValueKind.Null,
            "serialized contract matches the output schema and forbids raw exception or stderr forwarding");
        var json = contract.ToJson();
        check(!json.Contains("GITHUB_TOKEN", StringComparison.OrdinalIgnoreCase) &&
              !json.Contains(GeneratedMcpStdioLauncher.TokenEnvironmentVariable, StringComparison.Ordinal) &&
              !json.Contains("catalogPath", StringComparison.OrdinalIgnoreCase) &&
              !json.Contains("grantsPath", StringComparison.OrdinalIgnoreCase),
            "serialized contracts contain no credentials or local authorization paths");
    }

    private static bool HasExactTool(IList<McpClientTool> tools, GeneratedMcpContract contract)
    {
        if (tools.Count != 1)
            return false;
        var actual = tools[0].ProtocolTool;
        var expected = contract.CreateTool();
        if (!GeneratedMcpSkillGenerator.TryRender(contract, out var skill))
            return false;
        var schemas = ExtractSkillSchemas(skill);
        return actual.Name == expected.Name &&
               actual.Title == expected.Title &&
               actual.Description == expected.Description &&
               ClosedEmptySchema(actual.InputSchema) &&
               actual.OutputSchema is { } actualOutput &&
               expected.OutputSchema is { } expectedOutput &&
               JsonNode.DeepEquals(JsonNode.Parse(actualOutput.GetRawText()),
                   JsonNode.Parse(expectedOutput.GetRawText())) &&
               schemas is { Count: 2 } &&
               JsonNode.DeepEquals(JsonNode.Parse(schemas[0]), JsonNode.Parse(actual.InputSchema.GetRawText())) &&
               actual.OutputSchema is { } sdkOutput &&
               JsonNode.DeepEquals(JsonNode.Parse(schemas[1]), JsonNode.Parse(sdkOutput.GetRawText())) &&
               actual.Annotations is { } annotations &&
               expected.Annotations is { } expectedAnnotations &&
               annotations.ReadOnlyHint == expectedAnnotations.ReadOnlyHint &&
               annotations.DestructiveHint == expectedAnnotations.DestructiveHint &&
               annotations.IdempotentHint == expectedAnnotations.IdempotentHint &&
               annotations.OpenWorldHint == expectedAnnotations.OpenWorldHint;
    }

    private static List<string> ExtractSkillSchemas(string skill)
    {
        var schemas = new List<string>();
        var inJson = false;
        var current = new StringBuilder();
        foreach (var line in skill.Split('\n'))
        {
            if (!inJson && line == "```json")
            {
                inJson = true;
                current.Clear();
            }
            else if (inJson && line == "```")
            {
                schemas.Add(current.ToString());
                inJson = false;
            }
            else if (inJson)
                current.AppendLine(line);
        }
        return schemas;
    }

    private static bool ClosedEmptySchema(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object &&
        schema.TryGetProperty("type", out var type) && type.GetString() == "object" &&
        schema.TryGetProperty("properties", out var properties) &&
        properties.ValueKind == JsonValueKind.Object && !properties.EnumerateObject().Any() &&
        schema.TryGetProperty("required", out var required) &&
        required.ValueKind == JsonValueKind.Array && required.GetArrayLength() == 0 &&
        schema.TryGetProperty("additionalProperties", out var additional) &&
        additional.ValueKind == JsonValueKind.False;

    private static bool IsGhSuccess(CallToolResult result, string marker, string token)
    {
        if (result.IsError is true ||
            result.StructuredContent is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty("version", out var version) || version.GetInt32() != 1 ||
            !value.TryGetProperty("metadata", out var metadata) ||
            metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("name", out var name) || name.GetString() != "widgets" ||
            !metadata.TryGetProperty("url", out var url) || url.GetString() != "https://github.com/acme/widgets" ||
            !metadata.TryGetProperty("description", out var description) || description.GetString() != marker ||
            !metadata.TryGetProperty("visibility", out var visibility) || visibility.GetString() != "PUBLIC" ||
            !metadata.TryGetProperty("isPrivate", out var isPrivate) || isPrivate.GetBoolean() ||
            !metadata.TryGetProperty("defaultBranch", out var branch) || branch.GetString() != "main")
            return false;
        return !ContainsToken(result, token) && result.Content is { Count: 1 } content &&
               content[0] is TextContentBlock text &&
               text.Text.Contains(marker, StringComparison.Ordinal);
    }

    private static bool IsDotnetSuccess(CallToolResult result, string sha, string token) =>
        result.IsError is not true &&
        result.StructuredContent is { ValueKind: JsonValueKind.Object } value &&
        value.TryGetProperty("version", out var version) && version.GetInt32() == 1 &&
        value.TryGetProperty("executableSha256", out var pin) && pin.GetString() == sha &&
        value.TryGetProperty("inventory", out var inventory) &&
        inventory.ValueKind == JsonValueKind.Object &&
        inventory.TryGetProperty("source", out var source) && source.GetString() == "dotnet --list-sdks" &&
        inventory.TryGetProperty("sdks", out var sdks) &&
        sdks.ValueKind == JsonValueKind.Array && sdks.GetArrayLength() > 0 &&
        !ContainsToken(result, token);

    private static bool IsDenied(CallToolResult result, string token) =>
        result.IsError is true && result.StructuredContent is null &&
        result.Content is { Count: 1 } content && content[0] is TextContentBlock text &&
        text.Text == GeneratedMcpContract.DeniedMessage && !ContainsToken(result, token);

    private static bool ContainsToken(CallToolResult result, string token) =>
        (result.Content?.OfType<TextContentBlock>()
            .Any(content => content.Text.Contains(token, StringComparison.Ordinal)) ?? false) ||
        (result.StructuredContent?.GetRawText().Contains(token, StringComparison.Ordinal) ?? false);

    private static async Task WriteGrantsAsync(
        string path, IReadOnlyList<ClientGrant> grants, CancellationToken ct)
    {
        var rows = new List<object>();
        foreach (var grant in grants)
        {
            var digest = ScopedHttp.TokenDigest(grant.Token)
                ?? throw new InvalidOperationException("Could not derive a fixture bearer digest.");
            try
            {
                rows.Add(new
                {
                    id = grant.Id,
                    tokenDigest = Convert.ToHexString(digest).ToLowerInvariant(),
                    expiresUtc = grant.ExpiresUtc.UtcDateTime.ToString(
                        "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
                    scopes = grant.Scopes.Select(scope => new
                    {
                        id = scope.Id,
                        generation = scope.Generation.ToString("N"),
                        scopeFingerprint = scope.ScopeFingerprint
                    }).ToArray()
                });
            }
            finally { CryptographicOperations.ZeroMemory(digest); }
        }

        var stage = path + ".fixture-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(stage, JsonSerializer.Serialize(new { version = 1, clients = rows }),
                new UTF8Encoding(false), ct);
            SetOwnerOnlyFile(stage);
            File.Move(stage, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(stage); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static ScopedIntegrationBinding Bind(ScopedIntegration item) =>
        new(item.Id, item.Generation, item.ScopeFingerprint);

    private static string[] Lines(string path) =>
        File.Exists(path) ? File.ReadAllLines(path).Where(line => line.Length > 0).ToArray() : [];

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static string Sha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

    private static void SetOwnerOnlyExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void SetOwnerOnlyFile(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static DotnetObservation? ReadDotnetObservation(string path)
    {
        if (!File.Exists(path))
            return null;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        return new DotnetObservation(root.GetProperty("calls").GetInt32(),
            root.GetProperty("exact").GetBoolean(), root.GetProperty("started").GetBoolean());
    }

    private static GeneratedMcpContract RequireContract(string cli) =>
        GeneratedMcpContract.TryCreate(cli, out var contract) && contract is not null
            ? contract : throw new InvalidOperationException("Generated MCP contract is unavailable.");

    private static bool IsDotnetVersionSuccess(CallToolResult result, string expectedSha) =>
        result.IsError is not true && result.StructuredContent is { ValueKind: JsonValueKind.Object } value &&
        value.TryGetProperty("version", out var responseVersion) && responseVersion.GetInt32() == 1 &&
        value.TryGetProperty("executableSha256", out var sha) && sha.GetString() == expectedSha &&
        value.TryGetProperty("sdkVersion", out var sdkVersion) &&
        DotnetSdkSemanticVersion.TryParseSingleLine(sdkVersion.GetString() + "\n", out _);

    private sealed record ClientGrant(
        string Id, string Token, DateTimeOffset ExpiresUtc, IReadOnlyList<ScopedIntegrationBinding> Scopes);

    private sealed record DotnetObservation(int Calls, bool Exact, bool Started);

    private sealed class FixtureDotnetRunner(string callsPath, string startsPath, string observationPath, string expectedArgument = "--list-sdks") : IDotnetSdkProcessRunner
    {
        private readonly DotnetSdkProcessRunner _real = new();
        private int _calls;
        private bool _exact;
        private bool _started;
        internal int Calls => Volatile.Read(ref _calls);

        public async Task<DotnetSdkProcessCapture> RunAsync(
            DotnetSdkHostPin pin, ProcessStartInfo info, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            await File.AppendAllTextAsync(callsPath, "called\n", new UTF8Encoding(false), ct);
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var expected = new Dictionary<string, string?>(comparer)
            {
                ["DOTNET_ROOT"] = Path.GetDirectoryName(pin.ExecutablePath),
                ["DOTNET_MULTILEVEL_LOOKUP"] = "0",
                ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
                ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1",
                ["DOTNET_NOLOGO"] = "1"
            };
            if (OperatingSystem.IsWindows())
            {
                var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrWhiteSpace(windowsDir))
                    expected["SystemRoot"] = windowsDir;
                expected["TEMP"] = Path.GetTempPath();
                expected["TMP"] = Path.GetTempPath();
            }
            else
                expected["TMPDIR"] = Path.GetTempPath();

            var defaultHost = DotnetSdkHostPin.DefaultHost();
            var exact = defaultHost is not null &&
                        comparer.Equals(pin.ExecutablePath, Path.GetFullPath(defaultHost)) &&
                        comparer.Equals(info.FileName, pin.ExecutablePath) &&
                        comparer.Equals(info.WorkingDirectory, Path.GetDirectoryName(pin.ExecutablePath)) &&
                        !info.UseShellExecute && info.CreateNoWindow &&
                        info.RedirectStandardInput && info.RedirectStandardOutput && info.RedirectStandardError &&
                        info.ArgumentList.Count == 1 && info.ArgumentList[0] == expectedArgument &&
                        info.Environment.Count == expected.Count &&
                        expected.All(pair => info.Environment.TryGetValue(pair.Key, out var value) &&
                                             string.Equals(value, pair.Value, StringComparison.Ordinal)) &&
                        info.Environment.Keys.All(key => !key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase));
            _exact = exact;
            if (!exact)
                return new DotnetSdkProcessCapture(-1, "", "", "fixture_contract_failed");

            var capture = await _real.RunAsync(pin, info, ct);
            if (capture.ExitCode == 0)
            {
                _started = true;
                await File.AppendAllTextAsync(startsPath, "started\n", new UTF8Encoding(false), ct);
            }
            await WriteObservationAsync();
            return capture;
        }

        internal Task WriteObservationAsync() =>
            File.WriteAllTextAsync(observationPath, JsonSerializer.Serialize(new
            {
                calls = Volatile.Read(ref _calls),
                exact = _exact,
                started = _started
            }), new UTF8Encoding(false));
    }
}
