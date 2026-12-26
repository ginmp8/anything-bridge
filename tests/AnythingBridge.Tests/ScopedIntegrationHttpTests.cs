using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnythingBridge;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class ScopedIntegrationHttpTests
{
    private const string GenericDenied = "The requested integration is unavailable or failed.";

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var root = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "scoped-integration-http-" + Guid.NewGuid().ToString("N"))));
        var catalogPath = Path.GetFullPath(Path.Combine(root, "integrations.json"));
        var grantsPath = Path.GetFullPath(Path.Combine(root, "grants.json"));

        check(ScopedIntegrationHttp.IsValidConfiguration(18080, catalogPath, grantsPath) &&
              !ScopedIntegrationHttp.IsValidConfiguration(0, catalogPath, grantsPath) &&
              !ScopedIntegrationHttp.IsValidConfiguration(1023, catalogPath, grantsPath) &&
              !ScopedIntegrationHttp.IsValidConfiguration(-1, catalogPath, grantsPath) &&
              !ScopedIntegrationHttp.IsValidConfiguration(65536, catalogPath, grantsPath),
            "production configuration permits only an ordinary fixed port");
        check(!ScopedIntegrationHttp.IsValidConfiguration(18080,
                  Path.GetRelativePath(root, catalogPath), grantsPath) &&
              !ScopedIntegrationHttp.IsValidConfiguration(18080,
                  Path.Combine(root, ".", "integrations.json"), grantsPath) &&
              !ScopedIntegrationHttp.IsValidConfiguration(18080, catalogPath, catalogPath),
            "relative/noncanonical and identical catalog/grant paths are rejected");

        var ghDir = CreatePrivateDirectory(Path.Combine(root, "inert-gh-a"));
        var ghPath = Path.GetFullPath(Path.Combine(ghDir, OperatingSystem.IsWindows() ? "gh.exe" : "gh"));
        var ghBDir = CreatePrivateDirectory(Path.Combine(root, "inert-gh-b"));
        var ghBPath = Path.GetFullPath(Path.Combine(ghBDir, OperatingSystem.IsWindows() ? "gh.exe" : "gh"));
        var ghV2Dir = CreatePrivateDirectory(Path.Combine(root, "inert-gh-a-v2"));
        var ghV2Path = Path.GetFullPath(Path.Combine(ghV2Dir, OperatingSystem.IsWindows() ? "gh.exe" : "gh"));
        var ghBytes = Encoding.UTF8.GetBytes("inert pinned gh fixture; never executed\n");
        await File.WriteAllBytesAsync(ghPath, ghBytes, token);
        await File.WriteAllBytesAsync(ghBPath, ghBytes, token);
        await File.WriteAllBytesAsync(ghV2Path, ghBytes, token);
        SetOwnerOnlyExecutable(ghPath);
        SetOwnerOnlyExecutable(ghBPath);
        SetOwnerOnlyExecutable(ghV2Path);
        var ghSha = Convert.ToHexString(SHA256.HashData(ghBytes)).ToLowerInvariant();

        var profileDirectory = CreatePrivateDirectory(Path.Combine(root, "synthetic-gh-profile"));
        await File.WriteAllTextAsync(Path.Combine(profileDirectory, "hosts.yml"),
            "github.com:\n  user: fixture-account\n", new UTF8Encoding(false), token);
        var profileResult = TrustedGhProfile.TryCreate("fixture-account", profileDirectory);
        var profile = profileResult.Value ?? throw new InvalidOperationException(
            "Could not create a credential-free synthetic GitHub profile.");
        check(profileResult.IsValid && await profile.IsActiveAccountAsync(token),
            "the adapter uses only the matching synthetic GitHub profile, without live credentials");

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
            dotnetSha = await HashFileAsync(dotnetPath, token);
        }
        else
        {
            var inertDotnetDirectory = CreatePrivateDirectory(Path.Combine(root, "inert-dotnet"));
            dotnetPath = Path.GetFullPath(Path.Combine(inertDotnetDirectory, "dotnet"));
            var inertDotnetBytes = Encoding.UTF8.GetBytes("inert non-Windows dotnet descriptor; never executed\n");
            await File.WriteAllBytesAsync(dotnetPath, inertDotnetBytes, token);
            SetOwnerOnlyExecutable(dotnetPath);
            dotnetSha = Convert.ToHexString(SHA256.HashData(inertDotnetBytes)).ToLowerInvariant();
        }

        check(await ScopedIntegrationCatalog.InitializeAsync(catalogPath, token),
            "the gateway reads an explicitly initialized separate integration catalog");
        var repoA = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, "repo-a",
            ScopedIntegrationCatalog.GitHubRepositoryMetadataKind, ghPath, ghSha,
            "fixture-account", "acme", "widgets", token)
            ?? throw new InvalidOperationException("Could not register GitHub scope A.");
        var repoB = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, "repo-b",
            ScopedIntegrationCatalog.GitHubRepositoryMetadataKind, ghBPath, ghSha,
            "fixture-account", "acme", "widgets", token)
            ?? throw new InvalidOperationException("Could not register GitHub scope B.");
        var sdkB = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, "sdk-b",
            ScopedIntegrationCatalog.DotnetSdkInventoryKind, dotnetPath, dotnetSha,
            cancellationToken: token)
            ?? throw new InvalidOperationException("Could not register the typed .NET inventory scope.");
        check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, repoA.Id, true, token) &&
              await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, repoB.Id, true, token) &&
              await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, sdkB.Id, true, token),
            "only explicitly enabled catalog entries can appear at the gateway");

        var executableA = GhExecutableIdentity.TryCreate(await GhDiscovery.InspectAsync(ghPath, token)).Value
            ?? throw new InvalidOperationException("Could not pin inert gh A.");
        var executableB = GhExecutableIdentity.TryCreate(await GhDiscovery.InspectAsync(ghBPath, token)).Value
            ?? throw new InvalidOperationException("Could not pin inert gh B.");
        var executableA2 = GhExecutableIdentity.TryCreate(await GhDiscovery.InspectAsync(ghV2Path, token)).Value
            ?? throw new InvalidOperationException("Could not pin inert gh A v2.");
        var runtimePin = await ResolveRuntimeHostPinAsync();
        var assembly = Path.GetFullPath(typeof(ScopedIntegrationHttpTests).Assembly.Location);
        if (!File.Exists(assembly))
            throw new InvalidOperationException("The local test assembly is unavailable for the inert process fixture.");

        var ghStarts = 0;
        var invalidGhStartInfo = 0;
        bool StartInertGh(Process process)
        {
            // Enforce the expected path for each accepted dispatch. A and B use
            // separate pinned files; A's v2 path is a same-ID/same-generation
            // catalog mutation with a separately issued exact grant below.
            var invocation = Interlocked.Increment(ref ghStarts);
            var expectedPath = invocation switch
            {
                1 => ghPath,
                2 => ghBPath,
                3 => ghV2Path,
                4 => ghBPath,
                5 => ghV2Path,
                6 => ghBPath,
                7 => ghV2Path,
                8 => ghV2Path,
                9 => ghV2Path,
                10 => ghBPath,
                _ => null
            };
            var expectedIdentity = invocation switch
            {
                1 => executableA,
                2 => executableB,
                3 => executableA2,
                4 => executableB,
                5 => executableA2,
                6 => executableB,
                7 => executableA2,
                8 => executableA2,
                9 => executableA2,
                10 => executableB,
                _ => null
            };
            var exact = expectedPath is not null && expectedIdentity is not null &&
                        string.Equals(process.StartInfo.FileName, expectedPath,
                            OperatingSystem.IsWindows()
                                ? StringComparison.OrdinalIgnoreCase
                                : StringComparison.Ordinal) &&
                        GhHttpBackendTests.HasExactGhStartInfo(process.StartInfo, expectedIdentity, profile);
            if (!exact || !runtimePin.MatchesCurrentAsync(token).GetAwaiter().GetResult())
            {
                Interlocked.Increment(ref invalidGhStartInfo);
                return false;
            }

            var marker = string.Equals(expectedPath, ghBPath,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal)
                ? GhHttpBackendTests.MarkerB
                : GhHttpBackendTests.MarkerA;
            var fixtureStart = DotnetSdkHostProbe.CreateStartInfo(runtimePin);
            fixtureStart.ArgumentList.Clear();
            fixtureStart.ArgumentList.Add(assembly);
            fixtureStart.ArgumentList.Add("--gh-http-metadata-fixture");
            fixtureStart.ArgumentList.Add(marker);
            process.StartInfo = fixtureStart;
            return process.Start();
        }

        var dotnetRunner = new RecordingDotnetRunner();
        TrustedGhProfile? ProfileForAccount(string account) =>
            string.Equals(account, "fixture-account", StringComparison.OrdinalIgnoreCase) ? profile : null;
        var dispatcher = new HoldOnceDispatcher(new ScopedIntegrationDispatcher(ProfileForAccount, StartInertGh, dotnetRunner));

        var tokenA = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tokenB = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var clock = new LifecycleClock(DateTimeOffset.UtcNow);
        var expiry = clock.GetUtcNow().AddMinutes(10);
        var grantA = new ClientGrant("client-a", tokenA, expiry, [Bind(repoA)]);
        var grantB = new ClientGrant("client-b", tokenB, expiry, [Bind(repoB), Bind(sdkB)]);
        await WriteGrantsAsync(grantsPath, token, grantA, grantB);

        await using var app = ScopedIntegrationHttp.BuildApplication(0, catalogPath, grantsPath,
            dispatcher, clock);
        await app.StartAsync(token);
        var boundAddress = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()?.Addresses.SingleOrDefault()
            ?? throw new InvalidOperationException("The test server did not publish its loopback address.");
        var endpoint = new Uri(new Uri(boundAddress.TrimEnd('/') + "/"), "mcp");

        using var handlerA = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
        using var handlerB = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
        using var httpA = new HttpClient(handlerA) { Timeout = Timeout.InfiniteTimeSpan };
        using var httpB = new HttpClient(handlerB) { Timeout = Timeout.InfiniteTimeSpan };
        await using var transportA = new HttpClientTransport(CreateTransportOptions(endpoint, tokenA), httpA);
        await using var clientA = await McpClient.CreateAsync(transportA, cancellationToken: token);
        await using var transportB = new HttpClientTransport(CreateTransportOptions(endpoint, tokenB), httpB);
        await using var clientB = await McpClient.CreateAsync(transportB, cancellationToken: token);

        try
        {
            check(clientA.ServerInfo is { Name: "Anything Bridge", Version: "0.1.0" } &&
                  clientB.ServerInfo is { Name: "Anything Bridge", Version: "0.1.0" },
                "two independently authenticated official SDK clients negotiate the real endpoint");
            var toolsA = await clientA.ListToolsAsync(cancellationToken: token);
            var toolsB = await clientB.ListToolsAsync(cancellationToken: token);
            check(HasOnlyTools(toolsA, "repo-a") && HasOnlyTools(toolsB, "repo-b", "sdk-b"),
                "each live SDK list contains only its separately granted typed integration IDs");

            var aFirst = await clientA.CallToolAsync("repo-a", cancellationToken: token);
            check(IsMetadataSuccess(aFirst, GhHttpBackendTests.MarkerA) && Volatile.Read(ref ghStarts) == 1,
                "client A reaches the real pinned GitHub metadata backend via an inert local process fixture");
            var bGh = await clientB.CallToolAsync("repo-b", cancellationToken: token);
            check(IsMetadataSuccess(bGh, GhHttpBackendTests.MarkerB) && Volatile.Read(ref ghStarts) == 2,
                "independent client B also reaches the real typed GitHub adapter");

            var guessed = await clientA.CallToolAsync("repo-b", cancellationToken: token);
            check(IsGenericDenial(guessed) && Volatile.Read(ref ghStarts) == 2,
                "A cannot guess and dispatch B's ID even when both scopes target a fixed repository");
            var wrongArgs = await clientA.CallToolAsync("repo-a",
                new Dictionary<string, object?> { ["repository"] = "another-repository" },
                cancellationToken: token);
            check(IsGenericDenial(wrongArgs) && Volatile.Read(ref ghStarts) == 2,
                "request-time arguments cannot broaden the typed fixed repository scope");
            var guessedDotnet = await clientA.CallToolAsync("sdk-b", cancellationToken: token);
            check(IsGenericDenial(guessedDotnet) && Volatile.Read(ref ghStarts) == 2 && dotnetRunner.Calls == 0,
                "A cannot guess B's .NET integration ID or invoke its adapter");

            using (var rawHttp = new HttpClient(new HttpClientHandler
                   { UseProxy = false, AllowAutoRedirect = false, UseCookies = false }))
            using (var request = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
                request.Headers.TryAddWithoutValidation("Anything-Bridge-Operation-Id", Guid.NewGuid().ToString("N"));
                using var response = await rawHttp.SendAsync(request, token);
                check(response.StatusCode == HttpStatusCode.BadRequest && Volatile.Read(ref ghStarts) == 2,
                    "receipt operation IDs are rejected with HTTP 400 and never reach a backend");
            }

            if (hasSupportedDotnetHost)
            {
                var sdk = await clientB.CallToolAsync("sdk-b", cancellationToken: token);
                check(IsDotnetSuccess(sdk, dotnetSha) && dotnetRunner.HasOnlyFixedRealInvocation,
                    "B executes only the pinned standard platform dotnet --list-sdks host and returns its hashed inventory");
            }
            else
            {
                var deniedSdk = await clientB.CallToolAsync("sdk-b", cancellationToken: token);
                check(IsGenericDenial(deniedSdk) && dotnetRunner.Calls == 0,
                    "unsupported-host dotnet descriptor is denied before any process launch");
            }

            // Same ID and same generation, but the catalog changes the pinned
            // executable path. The previous grant must no longer authorize it.
            var listedA = await clientA.ListToolsAsync(cancellationToken: token);
            var changedJson = JsonNode.Parse(await File.ReadAllTextAsync(catalogPath, token))!.AsObject();
            var changedRow = changedJson["integrations"]!.AsArray().Single(
                row => row?["id"]?.GetValue<string>() == repoA.Id)!.AsObject();
            changedRow["executablePath"] = ghV2Path;
            await AtomicWriteAsync(catalogPath, changedJson.ToJsonString(), token);
            var changedA = (await ScopedIntegrationCatalog.ReadAsync(catalogPath, token))!
                .Single(item => item.Id == repoA.Id);
            var changedToolsA = await clientA.ListToolsAsync(cancellationToken: token);
            var staleCall = await clientA.CallToolAsync(repoA.Id, cancellationToken: token);
            var stillToolsB = await clientB.ListToolsAsync(cancellationToken: token);
            check(HasOnlyTools(listedA, repoA.Id) && changedA.Generation == repoA.Generation &&
                  changedA.ScopeFingerprint != repoA.ScopeFingerprint && changedToolsA.Count == 0 &&
                  IsGenericDenial(staleCall) && HasOnlyTools(stillToolsB, repoB.Id, sdkB.Id) &&
                  Volatile.Read(ref ghStarts) == 2,
                "hot same-ID/generation path mutation revokes the stale grant and A's next call without affecting B");

            grantA = grantA with { Scopes = [Bind(changedA)] };
            await WriteGrantsAsync(grantsPath, token, grantA, grantB);
            check(HasOnlyTools(await clientA.ListToolsAsync(cancellationToken: token), repoA.Id) &&
                  IsMetadataSuccess(await clientA.CallToolAsync(repoA.Id, cancellationToken: token),
                      GhHttpBackendTests.MarkerA) && Volatile.Read(ref ghStarts) == 3,
                "a separate exact grant for the changed configuration re-enables its production adapter call");

            // Revoke after discovery but before the next call while preserving
            // token authentication with an empty scope array.
            _ = await clientA.ListToolsAsync(cancellationToken: token);
            grantA = grantA with { Scopes = Array.Empty<ScopedIntegrationBinding>() };
            await WriteGrantsAsync(grantsPath, token, grantA, grantB);
            var revokedCall = await clientA.CallToolAsync(repoA.Id, cancellationToken: token);
            check(IsGenericDenial(revokedCall) &&
                  (await clientA.ListToolsAsync(cancellationToken: token)).Count == 0 &&
                  HasOnlyTools(await clientB.ListToolsAsync(cancellationToken: token), repoB.Id, sdkB.Id) &&
                  IsMetadataSuccess(await clientB.CallToolAsync(repoB.Id, cancellationToken: token),
                      GhHttpBackendTests.MarkerB) &&
                  Volatile.Read(ref ghStarts) == 4,
                "revocation between list and call denies A at dispatch while B keeps its independent positive control");

            grantA = grantA with { Scopes = [Bind(changedA)] };
            await WriteGrantsAsync(grantsPath, token, grantA, grantB);
            check(IsMetadataSuccess(await clientA.CallToolAsync(repoA.Id, cancellationToken: token),
                      GhHttpBackendTests.MarkerA) && Volatile.Read(ref ghStarts) == 5,
                "fresh exact grant restores only A's current generation and scope");

            var revokeAfterAuthorizationPath = grantsPath + ".revoked";
            await WriteGrantsAsync(revokeAfterAuthorizationPath, token,
                grantA with { Scopes = Array.Empty<ScopedIntegrationBinding>() }, grantB);
            var revocationReachedDispatchCheck = 0;
            // Clock calls 1 and 2 are bearer authentication and initial scoped authorization;
            // the replacement must be observed by the subsequent final reauthorization.
            clock.Arm(2, () =>
            {
                if (OperatingSystem.IsWindows())
                    File.Replace(revokeAfterAuthorizationPath, grantsPath, destinationBackupFileName: null);
                else
                    File.Move(revokeAfterAuthorizationPath, grantsPath, overwrite: true);
                Interlocked.Exchange(ref revocationReachedDispatchCheck, 1);
            });
            var revokedAfterAuthorization = await clientA.CallToolAsync(repoA.Id, cancellationToken: token);
            clock.Disarm();
            check(Volatile.Read(ref revocationReachedDispatchCheck) == 1 &&
                  IsGenericDenial(revokedAfterAuthorization) && Volatile.Read(ref ghStarts) == 5,
                "revocation after scoped authorization but before final reauthorization prevents dispatch");
            await WriteGrantsAsync(grantsPath, token, grantA, grantB);

            var expiryReachedDispatchCheck = 0;
            clock.SetUtcNow(expiry.AddMinutes(-1));
            clock.Arm(3, () =>
            {
                clock.SetUtcNow(expiry);
                Interlocked.Exchange(ref expiryReachedDispatchCheck, 1);
            });
            var expiredAfterAuthorization = await clientA.CallToolAsync(repoA.Id, cancellationToken: token);
            clock.Disarm();
            clock.SetUtcNow(expiry.AddMinutes(-1));
            check(Volatile.Read(ref expiryReachedDispatchCheck) == 1 &&
                  IsGenericDenial(expiredAfterAuthorization) && Volatile.Read(ref ghStarts) == 5,
                "expiry at final scoped reauthorization prevents dispatch after initial authorization");

            check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, repoA.Id, false, token) &&
                  (await clientA.ListToolsAsync(cancellationToken: token)).Count == 0 &&
                  IsGenericDenial(await clientA.CallToolAsync(repoA.Id, cancellationToken: token)) &&
                  Volatile.Read(ref ghStarts) == 5 &&
                  IsMetadataSuccess(await clientB.CallToolAsync(repoB.Id, cancellationToken: token),
                      GhHttpBackendTests.MarkerB) &&
                  Volatile.Read(ref ghStarts) == 6,
                "disable immediately removes A's discovery and dispatch while B still executes");
            check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, repoA.Id, true, token) &&
                  HasOnlyTools(await clientA.ListToolsAsync(cancellationToken: token), repoA.Id) &&
                  IsMetadataSuccess(await clientA.CallToolAsync(repoA.Id, cancellationToken: token),
                      GhHttpBackendTests.MarkerA) && Volatile.Read(ref ghStarts) == 7,
                "explicit re-enable preserves the exact grant and returns only A's tool");

            check(await ScopedIntegrationCatalog.RemoveAsync(catalogPath, repoA.Id, token) &&
                  (await clientA.ListToolsAsync(cancellationToken: token)).Count == 0 &&
                  IsGenericDenial(await clientA.CallToolAsync(repoA.Id, cancellationToken: token)) &&
                  Volatile.Read(ref ghStarts) == 7,
                "removal withdraws the live SDK tool and denies stale calls");
            var recreated = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, repoA.Id,
                ScopedIntegrationCatalog.GitHubRepositoryMetadataKind, ghV2Path, ghSha,
                "fixture-account", "acme", "widgets", token)
                ?? throw new InvalidOperationException("Could not re-register the removed integration.");
            check(recreated.Generation != changedA.Generation &&
                  await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, repoA.Id, true, token) &&
                  (await clientA.ListToolsAsync(cancellationToken: token)).Count == 0 &&
                  IsGenericDenial(await clientA.CallToolAsync(repoA.Id, cancellationToken: token)) &&
                  Volatile.Read(ref ghStarts) == 7,
                "remove/re-register creates a fresh generation that the old grant cannot cross");
            grantA = grantA with { Scopes = [Bind(recreated)] };
            await WriteGrantsAsync(grantsPath, token, grantA, grantB);
            check(HasOnlyTools(await clientA.ListToolsAsync(cancellationToken: token), repoA.Id) &&
                  IsMetadataSuccess(await clientA.CallToolAsync(repoA.Id, cancellationToken: token),
                      GhHttpBackendTests.MarkerA) &&
                  Volatile.Read(ref ghStarts) == 8 && invalidGhStartInfo == 0,
                "new generation requires its own grant and still reaches the real validated adapter");

            if (hasSupportedDotnetHost)
                check(dotnetRunner.Calls == 1 && dotnetRunner.HasOnlyFixedRealInvocation,
                    "the .NET runner executed exactly one fixed real standard-host inventory call");
            else
                check(dotnetRunner.Calls == 0,
                    "the unsupported-host test never launches its inert .NET descriptor");

            // Hold exactly one authorized SDK dispatch before the real adapter.
            // The independent B call must be rejected rather than queued, while
            // another POST by A must fail at the actual HTTP admission boundary.
            dispatcher.Arm();
            var heldA = clientA.CallToolAsync(repoA.Id, cancellationToken: token).AsTask();
            try
            {
                await dispatcher.Entered.Task.WaitAsync(token);
                check(!heldA.IsCompleted && Volatile.Read(ref ghStarts) == 8,
                    "A holds the scoped backend gate before invoking the typed adapter");
                var busyB = await clientB.CallToolAsync(repoB.Id, cancellationToken: token);
                check(IsGenericDenial(busyB) && Volatile.Read(ref ghStarts) == 8 && !heldA.IsCompleted,
                    "B's independently scoped call fails immediately without queueing or invoking an adapter");
                var sameBearerDenied = await ThrowsStatusAsync(
                    () => clientA.CallToolAsync(repoA.Id, cancellationToken: token).AsTask(),
                    HttpStatusCode.TooManyRequests);
                check(sameBearerDenied && Volatile.Read(ref ghStarts) == 8 && !heldA.IsCompleted,
                    "a concurrent POST by the same SDK bearer receives actual HTTP 429 without dispatch");
            }
            finally
            {
                dispatcher.Release.TrySetResult(true);
            }
            check(IsMetadataSuccess(await heldA.WaitAsync(token), GhHttpBackendTests.MarkerA) &&
                  Volatile.Read(ref ghStarts) == 9,
                "releasing A completes only A's pinned real adapter invocation");

            // Removing A's bearer entirely is distinct from revoking only its
            // integration scope: existing authenticated SDK traffic gets 401.
            await WriteGrantsAsync(grantsPath, token, grantB);
            var aListUnauthorized = await ThrowsUnauthorizedAsync(
                async () => { _ = await clientA.ListToolsAsync(cancellationToken: token); });
            var aCallUnauthorized = await ThrowsUnauthorizedAsync(
                async () => { _ = await clientA.CallToolAsync(repoA.Id, cancellationToken: token); });
            var bAfterBearerRevoke = await clientB.CallToolAsync(repoB.Id, cancellationToken: token);
            check(aListUnauthorized && aCallUnauthorized &&
                  IsMetadataSuccess(bAfterBearerRevoke, GhHttpBackendTests.MarkerB) &&
                  Volatile.Read(ref ghStarts) == 10,
                "revoking A's bearer returns actual HTTP 401 while B retains its own positive control");
        }
        finally
        {
            try { await app.StopAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private static HttpClientTransportOptions CreateTransportOptions(Uri endpoint, string token) => new()
    {
        Endpoint = endpoint,
        TransportMode = HttpTransportMode.StreamableHttp,
        EnableStandaloneGetStream = false,
        OAuth = null,
        AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token }
    };

    private static bool HasOnlyTools(IList<McpClientTool> tools, params string[] names)
    {
        if (tools.Count != names.Length || !tools.Select(tool => tool.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
                .SequenceEqual(names.OrderBy(name => name, StringComparer.Ordinal)))
            return false;

        foreach (var tool in tools)
        {
            var schema = tool.ProtocolTool.InputSchema;
            if (schema.ValueKind != JsonValueKind.Object ||
                !schema.TryGetProperty("type", out var type) || type.GetString() != "object" ||
                !schema.TryGetProperty("properties", out var properties) ||
                properties.ValueKind != JsonValueKind.Object || properties.EnumerateObject().Any() ||
                !schema.TryGetProperty("additionalProperties", out var additional) ||
                additional.ValueKind != JsonValueKind.False || schema.TryGetProperty("required", out _))
                return false;
        }
        return true;
    }

    private static bool IsMetadataSuccess(CallToolResult result, string expectedMarker) =>
        result.IsError is not true && result.StructuredContent is { ValueKind: JsonValueKind.Object } value &&
        value.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
        name.GetString() == "widgets" &&
        value.TryGetProperty("url", out var url) && url.GetString() == "https://github.com/acme/widgets" &&
        value.TryGetProperty("description", out var description) &&
        description.GetString() == expectedMarker &&
        result.Content is { Count: 1 } content && content[0] is TextContentBlock text &&
        text.Text.Contains(expectedMarker, StringComparison.Ordinal);

    private static bool IsDotnetSuccess(CallToolResult result, string expectedSha) =>
        result.IsError is not true && result.StructuredContent is { ValueKind: JsonValueKind.Object } value &&
        value.TryGetProperty("version", out var version) && version.GetInt32() == 1 &&
        value.TryGetProperty("executableSha256", out var pin) && pin.GetString() == expectedSha &&
        value.TryGetProperty("inventory", out var inventory) &&
        inventory.ValueKind == JsonValueKind.Object &&
        inventory.TryGetProperty("source", out var source) && source.GetString() == "dotnet --list-sdks" &&
        inventory.TryGetProperty("sdks", out var sdks) && sdks.ValueKind == JsonValueKind.Array &&
        sdks.GetArrayLength() > 0;

    private static bool IsGenericDenial(CallToolResult result) =>
        result.IsError is true && result.StructuredContent is null &&
        result.Content is { Count: 1 } content && content[0] is TextContentBlock text &&
        string.Equals(text.Text, GenericDenied, StringComparison.Ordinal);

    private static Task<bool> ThrowsUnauthorizedAsync(Func<Task> request) =>
        ThrowsStatusAsync(request, HttpStatusCode.Unauthorized);

    private static async Task<bool> ThrowsStatusAsync(Func<Task> request, HttpStatusCode expected)
    {
        try { await request(); }
        catch (HttpRequestException exception)
        {
            return exception.StatusCode == expected;
        }
        return false;
    }

    private static ScopedIntegrationBinding Bind(ScopedIntegration integration) =>
        new(integration.Id, integration.Generation, integration.ScopeFingerprint);

    private static async Task WriteGrantsAsync(string path, CancellationToken token, params ClientGrant[] grants)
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

        var json = JsonSerializer.Serialize(new { version = 1, clients = rows });
        await AtomicWriteAsync(path, json, token);
    }

    private static async Task AtomicWriteAsync(string path, string contents, CancellationToken token)
    {
        var stage = path + ".fixture-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(stage, contents, new UTF8Encoding(false), token);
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

    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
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

    private sealed class LifecycleClock(DateTimeOffset now) : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now = now;
        private Action? _callback;
        private int _callbackCall;
        private int _calls;

        public override DateTimeOffset GetUtcNow()
        {
            Action? callback = null;
            lock (_gate)
            {
                if (++_calls == _callbackCall)
                {
                    callback = _callback;
                    _callback = null;
                }
            }

            callback?.Invoke();
            lock (_gate)
                return _now;
        }

        internal void Arm(int call, Action callback)
        {
            lock (_gate)
            {
                _calls = 0;
                _callbackCall = call;
                _callback = callback;
            }
        }

        internal void Disarm()
        {
            lock (_gate)
            {
                _callbackCall = 0;
                _callback = null;
            }
        }

        internal void SetUtcNow(DateTimeOffset value)
        {
            lock (_gate)
                _now = value;
        }
    }

    private sealed record ClientGrant(
        string Id,
        string Token,
        DateTimeOffset ExpiresUtc,
        IReadOnlyList<ScopedIntegrationBinding> Scopes);

    private sealed class HoldOnceDispatcher(IScopedIntegrationDispatcher inner) : IScopedIntegrationDispatcher
    {
        private int _armed;
        internal TaskCompletionSource<bool> Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Arm() => Interlocked.Exchange(ref _armed, 1);

        public async Task<CallToolResult> DispatchAsync(ScopedIntegration integration, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Entered.TrySetResult(true);
                await Release.Task.WaitAsync(cancellationToken);
            }
            return await inner.DispatchAsync(integration, cancellationToken);
        }
    }

    private sealed class RecordingDotnetRunner : IDotnetSdkProcessRunner
    {
        private readonly DotnetSdkProcessRunner _real = new();
        private int _calls;
        private int _exact = 1;
        internal int Calls => Volatile.Read(ref _calls);
        internal bool HasOnlyFixedRealInvocation => Calls == 1 && Volatile.Read(ref _exact) == 1;

        public async Task<DotnetSdkProcessCapture> RunAsync(
            DotnetSdkHostPin pin,
            ProcessStartInfo startInfo,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var comparer = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
            var expectedEnvironment = new Dictionary<string, string?>(comparer)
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
                var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrWhiteSpace(windowsDirectory))
                    expectedEnvironment["SystemRoot"] = windowsDirectory;
                expectedEnvironment["TEMP"] = Path.GetTempPath();
                expectedEnvironment["TMP"] = Path.GetTempPath();
            }
            else
                expectedEnvironment["TMPDIR"] = Path.GetTempPath();

            var exact = comparer.Equals(startInfo.FileName, pin.ExecutablePath) &&
                        comparer.Equals(startInfo.WorkingDirectory, Path.GetDirectoryName(pin.ExecutablePath)) &&
                        !startInfo.UseShellExecute && startInfo.CreateNoWindow && startInfo.RedirectStandardInput &&
                        startInfo.RedirectStandardOutput && startInfo.RedirectStandardError &&
                        startInfo.ArgumentList.Count == 1 && startInfo.ArgumentList[0] == "--list-sdks" &&
                        startInfo.Environment.Count == expectedEnvironment.Count &&
                        expectedEnvironment.All(pair => startInfo.Environment.TryGetValue(pair.Key, out var value) &&
                                                        string.Equals(value, pair.Value, StringComparison.Ordinal));
            if (!exact)
            {
                Interlocked.Exchange(ref _exact, 0);
                return new DotnetSdkProcessCapture(-1, string.Empty, string.Empty, "fixture_contract_failed");
            }

            // The real bounded runner launches the standard host. The wrapper
            // observes the fixed contract only; it supplies no synthetic result
            // and never substitutes an executable.
            return await _real.RunAsync(pin, startInfo, cancellationToken);
        }
    }
}
