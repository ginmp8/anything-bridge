using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnythingBridge;
using Microsoft.AspNetCore.Builder;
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

    internal static async Task RunPostAdmissionRetryChecksAsync(Action<bool, string> check,
        CancellationToken token)
    {
        var admissionAttempts = 0;
        var admissionDispatches = 0;
        var admittedResult = await AfterPostAdmissionAsync<string>(() =>
        {
            if (Interlocked.Increment(ref admissionAttempts) == 1)
                throw new HttpRequestException("fixture admission is still releasing", null,
                    HttpStatusCode.TooManyRequests);
            Interlocked.Increment(ref admissionDispatches);
            return Task.FromResult("completed");
        }, token);
        check(admittedResult == "completed" && admissionAttempts == 2 && admissionDispatches == 1,
            "a known pre-dispatch 429 is retried once after admission releases without duplicating dispatch");
        var nonAdmissionAttempts = 0;
        var nonAdmissionStatus = HttpStatusCode.OK;
        try
        {
            _ = await AfterPostAdmissionAsync<string>(() =>
            {
                Interlocked.Increment(ref nonAdmissionAttempts);
                throw new HttpRequestException("fixture non-admission failure", null,
                    HttpStatusCode.ServiceUnavailable);
            }, token);
        }
        catch (HttpRequestException error)
        {
            nonAdmissionStatus = error.StatusCode ?? HttpStatusCode.OK;
        }
        check(nonAdmissionStatus == HttpStatusCode.ServiceUnavailable && nonAdmissionAttempts == 1,
            "the sequential admission retry propagates a non-429 response without retrying");

        var unsafeAttempts = 0;
        try
        {
            _ = await AfterPostAdmissionAsync<string>(() =>
            {
                Interlocked.Increment(ref unsafeAttempts);
                throw new HttpRequestException("fixture marker already exists", null,
                    HttpStatusCode.TooManyRequests);
            }, token, () => false);
            check(false, "a pre-dispatch retry refused by the effect marker must propagate");
        }
        catch (HttpRequestException error)
        {
            check(error.StatusCode == HttpStatusCode.TooManyRequests && unsafeAttempts == 1,
                "a pre-dispatch retry refused by the effect marker must propagate exactly once");
        }

    }

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        await RunPostAdmissionRetryChecksAsync(check, token);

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
        var sdkVersionB = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, "sdk-version-b",
            ScopedIntegrationCatalog.DotnetSdkVersionKind, dotnetPath, dotnetSha, cancellationToken: token)
            ?? throw new InvalidOperationException("Could not register the typed .NET version scope.");
        check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, repoA.Id, true, token) &&
              await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, repoB.Id, true, token) &&
              await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, sdkB.Id, true, token),
            "only explicitly enabled catalog entries can appear at the gateway");
        check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, sdkVersionB.Id, true, token),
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
            // Preserve the original ordered pin oracle for sequential calls;
            // only the two concurrent pair members may arrive in either order.
            var invocation = Interlocked.Increment(ref ghStarts);
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var expectedPath = invocation switch
            {
                1 => ghPath,
                2 or 4 or 6 or 9 or 13 or 16 => ghBPath,
                3 or 5 or 7 or 8 or 10 or 14 or 15 => ghV2Path,
                11 or 12 => process.StartInfo.FileName,
                _ => null
            };
            var expectedIdentity = string.Equals(expectedPath, ghPath, comparison) && invocation == 1
                ? executableA
                : string.Equals(expectedPath, ghBPath, comparison) ? executableB
                : string.Equals(expectedPath, ghV2Path, comparison) ? executableA2 : null;
            var exact = expectedIdentity is not null && string.Equals(process.StartInfo.FileName, expectedPath, comparison) &&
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
        var tokenC = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var clock = new LifecycleClock(DateTimeOffset.UtcNow);
        var expiry = clock.GetUtcNow().AddMinutes(10);
        var grantA = new ClientGrant("client-a", tokenA, expiry, [Bind(repoA)]);
        var grantB = new ClientGrant("client-b", tokenB, expiry, [Bind(repoB), Bind(sdkB), Bind(sdkVersionB)]);
        var grantC = new ClientGrant("client-c", tokenC, expiry, [Bind(repoB)]);
        await WriteGrantsAsync(grantsPath, token, grantA, grantB, grantC);

        await VerifyCrashAfterEffectAsync(check, root, catalogPath, grantsPath,
            tokenA, tokenB, repoA.Id, repoB.Id, token);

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
        using var handlerC = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
        using var httpC = new HttpClient(handlerC) { Timeout = Timeout.InfiniteTimeSpan };
        await using var transportC = new HttpClientTransport(CreateTransportOptions(endpoint, tokenC), httpC);
        await using var clientC = await McpClient.CreateAsync(transportC, cancellationToken: token);

        try
        {
            check(clientA.ServerInfo is { Name: "Anything Bridge", Version: "0.1.0" } &&
                  clientB.ServerInfo is { Name: "Anything Bridge", Version: "0.1.0" },
                "two independently authenticated official SDK clients negotiate the real endpoint");
            var toolsA = await ListToolsAfterPostAdmissionAsync(clientA, token);
            var toolsB = await ListToolsAfterPostAdmissionAsync(clientB, token);
            check(HasOnlyTools(toolsA, "repo-a") && HasOnlyTools(toolsB, "repo-b", "sdk-b", "sdk-version-b"),
                "each live SDK list contains only its separately granted typed integration IDs");

            var aFirst = await CallAfterPostAdmissionAsync(clientA, "repo-a", token);
            check(IsMetadataSuccess(aFirst, GhHttpBackendTests.MarkerA) && Volatile.Read(ref ghStarts) == 1,
                "client A reaches the real pinned GitHub metadata backend via an inert local process fixture");
            var bGh = await CallAfterPostAdmissionAsync(clientB, "repo-b", token);
            check(IsMetadataSuccess(bGh, GhHttpBackendTests.MarkerB) && Volatile.Read(ref ghStarts) == 2,
                "independent client B also reaches the real typed GitHub adapter");

            var guessed = await CallAfterPostAdmissionAsync(clientA, "repo-b", token);
            check(IsGenericDenial(guessed) && Volatile.Read(ref ghStarts) == 2,
                "A cannot guess and dispatch B's ID even when both scopes target a fixed repository");
            var wrongArgs = await AfterPostAdmissionAsync(async () => await clientA.CallToolAsync("repo-a",
                new Dictionary<string, object?> { ["repository"] = "another-repository" },
                cancellationToken: token), token);
            check(IsGenericDenial(wrongArgs) && Volatile.Read(ref ghStarts) == 2,
                "request-time arguments cannot broaden the typed fixed repository scope");
            var guessedDotnet = await CallAfterPostAdmissionAsync(clientA, "sdk-b", token);
            check(IsGenericDenial(guessedDotnet) && Volatile.Read(ref ghStarts) == 2 && dotnetRunner.Calls == 0,
                "A cannot guess B's .NET integration ID or invoke its adapter");
            var guessedVersion = await CallAfterPostAdmissionAsync(clientA, "sdk-version-b", token);
            check(IsGenericDenial(guessedVersion) && dotnetRunner.Calls == 0,
                "the separately registered version scope is invisible and denied without its exact client grant");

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

            var receiptDirectory = Path.Combine(root, "scoped-receipts");
            HttpReceiptStorage.Initialize(receiptDirectory, scoped: true);
            var legacyRejected = false;
            try { using var unexpected = HttpReceiptStorage.Open(receiptDirectory); }
            catch (InvalidDataException) { legacyRejected = true; }
            check(legacyRejected, "legacy endpoint cannot open a scoped receipt directory");
            var legacyDirectory = Path.Combine(root, "legacy-receipts");
            HttpReceiptStorage.Initialize(legacyDirectory);
            var scopedRejected = false;
            try { using var unexpected = HttpReceiptStorage.Open(legacyDirectory, scoped: true); }
            catch (InvalidDataException) { scopedRejected = true; }
            check(scopedRejected, "scoped endpoint cannot open a legacy receipt directory");
            var receiptDispatcher = new ReceiptFixtureDispatcher();
            Action? receiptAdmissionAction = null;
            var keyedOperation = Guid.NewGuid();
            var interruptedOperation = Guid.NewGuid();
            using (var scopedJournal = HttpReceiptStorage.Open(receiptDirectory, scoped: true))
            {
            await using var receiptApp = ScopedIntegrationHttp.BuildApplication(0, catalogPath, grantsPath,
                receiptDispatcher, clock, scopedJournal, () => receiptAdmissionAction?.Invoke());
                await receiptApp.StartAsync(token);
                var receiptAddress = receiptApp.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>()?.Addresses.SingleOrDefault()
                    ?? throw new InvalidOperationException("The receipt fixture did not bind a loopback address.");
                var receiptEndpoint = new Uri(new Uri(receiptAddress.TrimEnd('/') + "/"), "mcp");
                using var keyedHandlerA = new HttpClientHandler
                    { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
                using var keyedHttpA = new HttpClient(keyedHandlerA) { Timeout = Timeout.InfiniteTimeSpan };
                keyedHttpA.DefaultRequestHeaders.TryAddWithoutValidation(
                    "Anything-Bridge-Operation-Id", keyedOperation.ToString("N"));
                await using var keyedTransportA = new HttpClientTransport(
                    CreateTransportOptions(receiptEndpoint, tokenA), keyedHttpA);
                await using var keyedClientA = await McpClient.CreateAsync(keyedTransportA, cancellationToken: token);
                var keyedSuccess = await keyedClientA.CallToolAsync(repoA.Id, cancellationToken: token);
                var keyedDuplicate = await keyedClientA.CallToolAsync(repoA.Id, cancellationToken: token);
                check(IsMetadataSuccess(keyedSuccess, GhHttpBackendTests.MarkerA) &&
                      IsGenericDenial(keyedDuplicate) && receiptDispatcher.Calls == 1,
                    "the explicitly enabled scoped receipt endpoint dispatches one keyed operation and denies its retry");

                using var keyedHandlerB = new HttpClientHandler
                    { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
                using var keyedHttpB = new HttpClient(keyedHandlerB) { Timeout = Timeout.InfiniteTimeSpan };
                keyedHttpB.DefaultRequestHeaders.TryAddWithoutValidation(
                    "Anything-Bridge-Operation-Id", keyedOperation.ToString("N"));
                await using var keyedTransportB = new HttpClientTransport(
                    CreateTransportOptions(receiptEndpoint, tokenB), keyedHttpB);
                await using var keyedClientB = await McpClient.CreateAsync(keyedTransportB, cancellationToken: token);
                var crossClientDuplicate = await keyedClientB.CallToolAsync(repoB.Id, cancellationToken: token);
                check(IsGenericDenial(crossClientDuplicate) && receiptDispatcher.Calls == 1,
                    "a keyed operation ID is globally reserved across clients and integration scopes");
                keyedHttpB.DefaultRequestHeaders.Remove("Anything-Bridge-Operation-Id");
                keyedHttpB.DefaultRequestHeaders.TryAddWithoutValidation(
                    "Anything-Bridge-Operation-Id", Guid.NewGuid().ToString("N"));
                var independentKeyedSuccess = await keyedClientB.CallToolAsync(repoB.Id, cancellationToken: token);
                check(IsMetadataSuccess(independentKeyedSuccess, GhHttpBackendTests.MarkerB) &&
                      receiptDispatcher.Calls == 2,
                    "a second independently granted client can complete its own distinct keyed operation");

                var revokePath = grantsPath + ".receipt-revoked";
                await WriteGrantsAsync(revokePath, token,
                    grantA with { Scopes = Array.Empty<ScopedIntegrationBinding>() }, grantB, grantC);
                using var revokeHandler = new HttpClientHandler
                    { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
                using var revokeHttp = new HttpClient(revokeHandler) { Timeout = Timeout.InfiniteTimeSpan };
                revokeHttp.DefaultRequestHeaders.TryAddWithoutValidation(
                    "Anything-Bridge-Operation-Id", interruptedOperation.ToString("N"));
                await using var revokeTransport = new HttpClientTransport(
                    CreateTransportOptions(receiptEndpoint, tokenA), revokeHttp);
                await using var revokeClient = await McpClient.CreateAsync(revokeTransport, cancellationToken: token);
                var revokedAfterReceiptBegin = 0;
                receiptAdmissionAction = () =>
                {
                    if (OperatingSystem.IsWindows())
                        File.Replace(revokePath, grantsPath, destinationBackupFileName: null);
                    else
                        File.Move(revokePath, grantsPath, overwrite: true);
                    Interlocked.Exchange(ref revokedAfterReceiptBegin, 1);
                };
                var revokeResult = await revokeClient.CallToolAsync(repoA.Id, cancellationToken: token);
                receiptAdmissionAction = null;
                check(Volatile.Read(ref revokedAfterReceiptBegin) == 1 && IsGenericDenial(revokeResult) &&
                      receiptDispatcher.Calls == 2,
                    "revocation observed after durable admission interrupts the receipt without launching the adapter");
            }
            await WriteGrantsAsync(grantsPath, token, grantA, grantB, grantC);
            var persistedReceiptBytes = await File.ReadAllBytesAsync(
                Path.Combine(receiptDirectory, "scoped-execution-receipts.bin"), token);
            var persistedReceiptText = Encoding.UTF8.GetString(persistedReceiptBytes);
            check(persistedReceiptBytes.Length == 40 + 6 * 80 &&
                  persistedReceiptBytes[40 + 5 * 80 + 5] == (byte)ExecutionReceiptState.Interrupted &&
                  !persistedReceiptText.Contains(tokenA, StringComparison.OrdinalIgnoreCase) &&
                  !persistedReceiptText.Contains(ghPath, StringComparison.Ordinal) &&
                  !persistedReceiptText.Contains("repo-a", StringComparison.Ordinal) &&
                  !persistedReceiptText.Contains(GhHttpBackendTests.MarkerA, StringComparison.Ordinal),
                "the journal stores only opaque bindings and operation state, including post-admission interruption");
            check(persistedReceiptBytes[5] == 1, "scoped journal storage has a distinct durable mode marker");
            using (var restartedJournal = HttpReceiptStorage.Open(receiptDirectory, scoped: true))
            {
                await using var restartedApp = ScopedIntegrationHttp.BuildApplication(0, catalogPath, grantsPath,
                    receiptDispatcher, clock, restartedJournal);
                await restartedApp.StartAsync(token);
                var restartedAddress = restartedApp.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>()!.Addresses.Single();
                using var restartHandler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
                using var restartHttp = new HttpClient(restartHandler) { Timeout = Timeout.InfiniteTimeSpan };
                restartHttp.DefaultRequestHeaders.TryAddWithoutValidation("Anything-Bridge-Operation-Id", keyedOperation.ToString("N"));
                await using var restartTransport = new HttpClientTransport(
                    CreateTransportOptions(new Uri(new Uri(restartedAddress.TrimEnd('/') + "/"), "mcp"), tokenA), restartHttp);
                await using var restartClient = await McpClient.CreateAsync(restartTransport, cancellationToken: token);
                check(IsGenericDenial(await restartClient.CallToolAsync(repoA.Id, cancellationToken: token)) &&
                      receiptDispatcher.Calls == 2, "completed receipt cannot dispatch or return stored results after restart");
                restartHttp.DefaultRequestHeaders.Remove("Anything-Bridge-Operation-Id");
                restartHttp.DefaultRequestHeaders.TryAddWithoutValidation("Anything-Bridge-Operation-Id", interruptedOperation.ToString("N"));
                check(IsGenericDenial(await restartClient.CallToolAsync(repoA.Id, cancellationToken: token)) &&
                      receiptDispatcher.Calls == 2, "interrupted receipt cannot dispatch after restart");
            }
            check(persistedReceiptBytes.Length == new FileInfo(
                          Path.Combine(receiptDirectory, "scoped-execution-receipts.bin")).Length,
                    "restart duplicate denials do not append or replay");

            var saturationDirectory = Path.Combine(root, "scoped-receipt-saturation");
            HttpReceiptStorage.Initialize(saturationDirectory, scoped: true);
            var saturationDispatcher = new ReceiptFixtureDispatcher();
            var saturationIds = Enumerable.Range(0, 64).Select(_ => Guid.NewGuid()).ToArray();
            async Task<(WebApplication App, HttpClient HttpA, HttpClient HttpB,
                HttpClientTransport TransportA, HttpClientTransport TransportB,
                McpClient ClientA, McpClient ClientB)> StartSaturationAsync(
                ExecutionReceiptJournal journal)
            {
                var app = ScopedIntegrationHttp.BuildApplication(0, catalogPath, grantsPath,
                    saturationDispatcher, clock, journal);
                await app.StartAsync(token);
                var address = app.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>()!.Addresses.Single();
                var endpoint = new Uri(new Uri(address.TrimEnd('/') + "/"), "mcp");
                var httpA = new HttpClient(new HttpClientHandler
                    { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
                    { Timeout = Timeout.InfiniteTimeSpan };
                var httpB = new HttpClient(new HttpClientHandler
                    { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
                    { Timeout = Timeout.InfiniteTimeSpan };
                var transportA = new HttpClientTransport(CreateTransportOptions(endpoint, tokenA), httpA);
                var transportB = new HttpClientTransport(CreateTransportOptions(endpoint, tokenB), httpB);
                return (app, httpA, httpB, transportA, transportB,
                    await McpClient.CreateAsync(transportA, cancellationToken: token),
                    await McpClient.CreateAsync(transportB, cancellationToken: token));
            }

            // Verify invalid tool arguments before filling the independent journal.
            using (var saturationJournal = HttpReceiptStorage.Open(saturationDirectory, scoped: true))
            {
                var fixture = await StartSaturationAsync(saturationJournal);
                try
                {
                    fixture.HttpA.DefaultRequestHeaders.TryAddWithoutValidation(
                        "Anything-Bridge-Operation-Id", saturationIds[0].ToString("N"));
                    var invalid = await fixture.ClientA.CallToolAsync(repoA.Id,
                        new Dictionary<string, object?> { ["unexpected"] = true }, cancellationToken: token);
                    check(IsGenericDenial(invalid) && saturationDispatcher.Calls == 0,
                        "scoped pre-admission argument denial leaves its key available");
                    for (var index = 0; index < saturationIds.Length; index++)
                    {
                        var http = index % 2 == 0 ? fixture.HttpA : fixture.HttpB;
                        var client = index % 2 == 0 ? fixture.ClientA : fixture.ClientB;
                        http.DefaultRequestHeaders.Remove("Anything-Bridge-Operation-Id");
                        http.DefaultRequestHeaders.TryAddWithoutValidation(
                            "Anything-Bridge-Operation-Id", saturationIds[index].ToString("N"));
                        var result = await client.CallToolAsync(index % 2 == 0 ? repoA.Id : repoB.Id,
                            cancellationToken: token);
                        check(IsMetadataSuccess(result, index % 2 == 0
                                ? GhHttpBackendTests.MarkerA : GhHttpBackendTests.MarkerB),
                            $"scoped receipt admits independent synthetic client key {index + 1}/64");
                    }
                    fixture.HttpA.DefaultRequestHeaders.Remove("Anything-Bridge-Operation-Id");
                    fixture.HttpA.DefaultRequestHeaders.TryAddWithoutValidation(
                        "Anything-Bridge-Operation-Id", Guid.NewGuid().ToString("N"));
                    var fullDenied = await fixture.ClientA.CallToolAsync(repoA.Id, cancellationToken: token);
                    fixture.HttpB.DefaultRequestHeaders.Remove("Anything-Bridge-Operation-Id");
                    fixture.HttpB.DefaultRequestHeaders.TryAddWithoutValidation(
                        "Anything-Bridge-Operation-Id", saturationIds[0].ToString("N"));
                    var duplicateDenied = await fixture.ClientB.CallToolAsync(repoB.Id, cancellationToken: token);
                    check(IsGenericDenial(fullDenied) && IsGenericDenial(duplicateDenied) &&
                          saturationDispatcher.Calls == 64,
                        "scoped 65th key and cross-client duplicate deny before dispatch");
                }
                finally
                {
                    await fixture.ClientA.DisposeAsync();
                    await fixture.ClientB.DisposeAsync();
                    await fixture.TransportA.DisposeAsync();
                    await fixture.TransportB.DisposeAsync();
                    fixture.HttpA.Dispose();
                    fixture.HttpB.Dispose();
                    await fixture.App.DisposeAsync();
                }
            }
            var saturationBytes = await File.ReadAllBytesAsync(
                Path.Combine(saturationDirectory, "scoped-execution-receipts.bin"), token);
            check(saturationBytes.Length == 40 + 128 * 80 &&
                  Enumerable.Range(0, 128).All(index =>
                      saturationBytes[40 + index * 80 + 5] == (byte)(index % 2 == 0
                          ? ExecutionReceiptState.Pending : ExecutionReceiptState.Completed)),
                "scoped saturation persists exactly 64 completed keys and 128 records");
            using (var reopenedSaturation = HttpReceiptStorage.Open(saturationDirectory, scoped: true))
            {
                check(saturationIds.Select((id, index) => new { id, index }).All(item =>
                          saturationBytes.AsSpan(40 + item.index * 2 * 80 + 32, 16)
                              .SequenceEqual(item.id.ToByteArray())),
                    "reopened scoped journal preserves all 64 exact operation IDs");
                var fixture = await StartSaturationAsync(reopenedSaturation);
                try
                {
                    fixture.HttpA.DefaultRequestHeaders.TryAddWithoutValidation(
                        "Anything-Bridge-Operation-Id", Guid.NewGuid().ToString("N"));
                    var fullDenied = await fixture.ClientA.CallToolAsync(repoA.Id, cancellationToken: token);
                    fixture.HttpB.DefaultRequestHeaders.TryAddWithoutValidation(
                        "Anything-Bridge-Operation-Id", saturationIds[^1].ToString("N"));
                    var duplicateDenied = await fixture.ClientB.CallToolAsync(repoB.Id, cancellationToken: token);
                    check(IsGenericDenial(fullDenied) && IsGenericDenial(duplicateDenied) &&
                          saturationDispatcher.Calls == 64,
                        "reopened full scoped journal denies new and duplicate keys without dispatch");
                }
                finally
                {
                    await fixture.ClientA.DisposeAsync();
                    await fixture.ClientB.DisposeAsync();
                    await fixture.TransportA.DisposeAsync();
                    await fixture.TransportB.DisposeAsync();
                    fixture.HttpA.Dispose();
                    fixture.HttpB.Dispose();
                    await fixture.App.DisposeAsync();
                }
            }

            check((await File.ReadAllBytesAsync(Path.Combine(saturationDirectory, "scoped-execution-receipts.bin"), token))
                      .SequenceEqual(saturationBytes),
                "full and duplicate denials after reopen preserve the entire saturated journal byte for byte");

            if (hasSupportedDotnetHost)
            {
                var sdk = await CallAfterPostAdmissionAsync(clientB, "sdk-b", token);
                check(IsDotnetSuccess(sdk, dotnetSha) && dotnetRunner.HasOnlyFixedRealInvocation,
                    "B executes only the pinned standard platform dotnet --list-sdks host and returns its hashed inventory");
                var version = await CallAfterPostAdmissionAsync(clientB, "sdk-version-b", token);
                check(IsDotnetVersionSuccess(version, dotnetSha) && dotnetRunner.HasExactVersionInvocation,
                    "the separately granted version operation uses the real pinned host through official HTTP MCP and reports one semantic SDK version");
                var versionArgs = await AfterPostAdmissionAsync(async () => await clientB.CallToolAsync("sdk-version-b",
                    new Dictionary<string, object?> { ["workingDirectory"] = "/project", ["args"] = new[] { "build" } },
                    cancellationToken: token), token);
                check(IsGenericDenial(versionArgs) && dotnetRunner.Calls == 2,
                    "caller-supplied path and argument fields are rejected before another version process starts");
                grantB = grantB with { Scopes = [Bind(repoB), Bind(sdkB)] };
                await WriteGrantsAsync(grantsPath, token, grantA, grantB, grantC);
                var revokedVersion = await CallAfterPostAdmissionAsync(clientB, "sdk-version-b", token);
                check(IsGenericDenial(revokedVersion) && dotnetRunner.Calls == 2,
                    "revoking only the version scope blocks its later dispatch");
            }
            else
            {
                var deniedSdk = await CallAfterPostAdmissionAsync(clientB, "sdk-b", token);
                check(IsGenericDenial(deniedSdk) && dotnetRunner.Calls == 0,
                    "unsupported-host dotnet descriptor is denied before any process launch");
                check(IsGenericDenial(await CallAfterPostAdmissionAsync(clientB, "sdk-version-b", token)) && dotnetRunner.Calls == 0,
                    "unsupported-host .NET version descriptor is denied without launching");
                grantB = grantB with { Scopes = [Bind(repoB), Bind(sdkB)] };
                await WriteGrantsAsync(grantsPath, token, grantA, grantB, grantC);
            }

            // Same ID and same generation, but the catalog changes the pinned
            // executable path. The previous grant must no longer authorize it.
            var listedA = await ListToolsAfterPostAdmissionAsync(clientA, token);
            var changedJson = JsonNode.Parse(await File.ReadAllTextAsync(catalogPath, token))!.AsObject();
            var changedRow = changedJson["integrations"]!.AsArray().Single(
                row => row?["id"]?.GetValue<string>() == repoA.Id)!.AsObject();
            changedRow["executablePath"] = ghV2Path;
            await AtomicWriteAsync(catalogPath, changedJson.ToJsonString(), token);
            var changedA = (await ScopedIntegrationCatalog.ReadAsync(catalogPath, token))!
                .Single(item => item.Id == repoA.Id);
            var changedToolsA = await ListToolsAfterPostAdmissionAsync(clientA, token);
            var staleCall = await CallAfterPostAdmissionAsync(clientA, repoA.Id, token);
            var stillToolsB = await ListToolsAfterPostAdmissionAsync(clientB, token);
            check(HasOnlyTools(listedA, repoA.Id) && changedA.Generation == repoA.Generation &&
                  changedA.ScopeFingerprint != repoA.ScopeFingerprint && changedToolsA.Count == 0 &&
                  IsGenericDenial(staleCall) && HasOnlyTools(stillToolsB, repoB.Id, sdkB.Id) &&
                  Volatile.Read(ref ghStarts) == 2,
                "hot same-ID/generation path mutation revokes the stale grant and A's next call without affecting B");

            grantA = grantA with { Scopes = [Bind(changedA)] };
            await WriteGrantsAsync(grantsPath, token, grantA, grantB);
            check(HasOnlyTools(await ListToolsAfterPostAdmissionAsync(clientA, token), repoA.Id) &&
                  IsMetadataSuccess(await CallAfterPostAdmissionAsync(clientA, repoA.Id, token),
                      GhHttpBackendTests.MarkerA) && Volatile.Read(ref ghStarts) == 3,
                "a separate exact grant for the changed configuration re-enables its production adapter call");

            // Revoke after discovery but before the next call while preserving
            // token authentication with an empty scope array.
            _ = await ListToolsAfterPostAdmissionAsync(clientA, token);
            grantA = grantA with { Scopes = Array.Empty<ScopedIntegrationBinding>() };
            await WriteGrantsAsync(grantsPath, token, grantA, grantB);
            var revokedCall = await CallAfterPostAdmissionAsync(clientA, repoA.Id, token);
            check(IsGenericDenial(revokedCall) &&
                  (await ListToolsAfterPostAdmissionAsync(clientA, token)).Count == 0 &&
                  HasOnlyTools(await ListToolsAfterPostAdmissionAsync(clientB, token), repoB.Id, sdkB.Id) &&
                  IsMetadataSuccess(await CallAfterPostAdmissionAsync(clientB, repoB.Id, token),
                      GhHttpBackendTests.MarkerB) &&
                  Volatile.Read(ref ghStarts) == 4,
                "revocation between list and call denies A at dispatch while B keeps its independent positive control");

            grantA = grantA with { Scopes = [Bind(changedA)] };
            await WriteGrantsAsync(grantsPath, token, grantA, grantB);
            check(IsMetadataSuccess(await CallAfterPostAdmissionAsync(clientA, repoA.Id, token),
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
                  (await ListToolsAfterPostAdmissionAsync(clientA, token)).Count == 0 &&
                  IsGenericDenial(await CallAfterPostAdmissionAsync(clientA, repoA.Id, token)) &&
                  Volatile.Read(ref ghStarts) == 5 &&
                  IsMetadataSuccess(await CallAfterPostAdmissionAsync(clientB, repoB.Id, token),
                      GhHttpBackendTests.MarkerB) &&
                  Volatile.Read(ref ghStarts) == 6,
                "disable immediately removes A's discovery and dispatch while B still executes");
            check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, repoA.Id, true, token) &&
                  HasOnlyTools(await ListToolsAfterPostAdmissionAsync(clientA, token), repoA.Id) &&
                  IsMetadataSuccess(await CallAfterPostAdmissionAsync(clientA, repoA.Id, token),
                      GhHttpBackendTests.MarkerA) && Volatile.Read(ref ghStarts) == 7,
                "explicit re-enable preserves the exact grant and returns only A's tool");

            check(await ScopedIntegrationCatalog.RemoveAsync(catalogPath, repoA.Id, token) &&
                  (await ListToolsAfterPostAdmissionAsync(clientA, token)).Count == 0 &&
                  IsGenericDenial(await CallAfterPostAdmissionAsync(clientA, repoA.Id, token)) &&
                  Volatile.Read(ref ghStarts) == 7,
                "removal withdraws the live SDK tool and denies stale calls");
            var recreated = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, repoA.Id,
                ScopedIntegrationCatalog.GitHubRepositoryMetadataKind, ghV2Path, ghSha,
                "fixture-account", "acme", "widgets", token)
                ?? throw new InvalidOperationException("Could not re-register the removed integration.");
            check(recreated.Generation != changedA.Generation &&
                  await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, repoA.Id, true, token) &&
                  (await ListToolsAfterPostAdmissionAsync(clientA, token)).Count == 0 &&
                  IsGenericDenial(await CallAfterPostAdmissionAsync(clientA, repoA.Id, token)) &&
                  Volatile.Read(ref ghStarts) == 7,
                "remove/re-register creates a fresh generation that the old grant cannot cross");
            grantA = grantA with { Scopes = [Bind(recreated)] };
            await WriteGrantsAsync(grantsPath, token, grantA, grantB);
            check(HasOnlyTools(await ListToolsAfterPostAdmissionAsync(clientA, token), repoA.Id) &&
                  IsMetadataSuccess(await CallAfterPostAdmissionAsync(clientA, repoA.Id, token),
                      GhHttpBackendTests.MarkerA) &&
                  Volatile.Read(ref ghStarts) == 8 && invalidGhStartInfo == 0,
                "new generation requires its own grant and still reaches the real validated adapter");

            if (hasSupportedDotnetHost)
                check(dotnetRunner.Calls == 2 && dotnetRunner.HasExactVersionInvocation,
                    "the .NET runner executed exactly the separately granted inventory and version operations");
            else
                check(dotnetRunner.Calls == 0,
                    "the unsupported-host test never launches its inert .NET descriptor");

            // Hold A at the exact SDK-to-adapter seam. B's independently scoped
            // dispatch must finish while A remains held; another A POST is
            // rejected by bearer admission before the SDK handler.
            var holdA = dispatcher.Arm(repoA.Id);
            var heldA = clientA.CallToolAsync(repoA.Id, cancellationToken: token).AsTask();
            try
            {
                await holdA.Entered.Task.WaitAsync(token);
                check(!heldA.IsCompleted && Volatile.Read(ref ghStarts) == 8,
                    "A holds its authenticated scoped dispatch before the pinned metadata adapter");
                var independentB = await clientB.CallToolAsync(repoB.Id, cancellationToken: token);
                check(IsMetadataSuccess(independentB, GhHttpBackendTests.MarkerB) &&
                      Volatile.Read(ref ghStarts) == 9 && !heldA.IsCompleted,
                    "B completes its independently pinned real adapter call while A remains held");
                var sameBearerDenied = await ThrowsStatusAsync(
                    () => clientA.CallToolAsync(repoA.Id, cancellationToken: token).AsTask(),
                    HttpStatusCode.TooManyRequests);
                check(sameBearerDenied && Volatile.Read(ref ghStarts) == 9 && !heldA.IsCompleted,
                    "a concurrent POST by the same SDK bearer receives actual HTTP 429 without dispatch");
            }
            finally
            {
                holdA.Release.TrySetResult(true);
            }
            check(IsMetadataSuccess(await heldA.WaitAsync(token), GhHttpBackendTests.MarkerA) &&
                  Volatile.Read(ref ghStarts) == 10,
                "releasing A completes only A's pinned real adapter invocation");

            // Previous grant replacement intentionally removed C. Restore its
            // independent verified scope before testing the capacity boundary.
            await WriteGrantsAsync(grantsPath, token, grantA, grantB, grantC);
            check(HasOnlyTools(await clientC.ListToolsAsync(cancellationToken: token), repoB.Id),
                "C is independently authorized before exercising the global POST cap");
            var pairHoldA = dispatcher.Arm(repoA.Id);
            var pairHoldB = dispatcher.Arm(repoB.Id);
            var heldPairA = clientA.CallToolAsync(repoA.Id, cancellationToken: token).AsTask();
            var heldPairB = clientB.CallToolAsync(repoB.Id, cancellationToken: token).AsTask();
            try
            {
                await Task.WhenAll(pairHoldA.Entered.Task, pairHoldB.Entered.Task).WaitAsync(token);
                var thirdRejected = await ThrowsStatusAsync(
                    () => clientC.CallToolAsync(repoB.Id, cancellationToken: token).AsTask(),
                    HttpStatusCode.TooManyRequests);
                check(thirdRejected && !heldPairA.IsCompleted && !heldPairB.IsCompleted &&
                      Volatile.Read(ref ghStarts) == 10,
                    "two distinct authorized clients occupy the POST cap and C receives prompt HTTP 429 without dispatch");
            }
            finally
            {
                pairHoldA.Release.TrySetResult(true);
                pairHoldB.Release.TrySetResult(true);
            }
            check(IsMetadataSuccess(await heldPairA.WaitAsync(token), GhHttpBackendTests.MarkerA) &&
                  IsMetadataSuccess(await heldPairB.WaitAsync(token), GhHttpBackendTests.MarkerB) &&
                  Volatile.Read(ref ghStarts) == 12,
                "both admitted client calls complete independently after their own holds release");

            var exceptionControlA = dispatcher.Arm(repoA.Id);
            var heldDuringException = clientA.CallToolAsync(repoA.Id, cancellationToken: token).AsTask();
            var exceptionalHold = dispatcher.Arm(repoB.Id, failAfterRelease: true);
            var exceptionalCall = clientB.CallToolAsync(repoB.Id, cancellationToken: token).AsTask();
            try
            {
                await Task.WhenAll(exceptionControlA.Entered.Task, exceptionalHold.Entered.Task).WaitAsync(token);
                exceptionalHold.Release.TrySetResult(true);
                var exceptionalDenied = IsGenericDenial(await exceptionalCall.WaitAsync(token));
                var recoveredB = await clientB.CallToolAsync(repoB.Id, cancellationToken: token);
                check(exceptionalDenied && IsMetadataSuccess(recoveredB, GhHttpBackendTests.MarkerB) &&
                      !heldDuringException.IsCompleted && Volatile.Read(ref ghStarts) == 13,
                    "B's exception releases only B's slot; B completes again while A remains held");
            }
            finally
            {
                exceptionalHold.Release.TrySetResult(true);
                exceptionControlA.Release.TrySetResult(true);
            }
            check(IsMetadataSuccess(await heldDuringException.WaitAsync(token), GhHttpBackendTests.MarkerA) &&
                  Volatile.Read(ref ghStarts) == 14,
                "A's independent slot remains occupied until A itself is released");

            using (var cancelA = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var cancellationHold = dispatcher.Arm(repoA.Id);
                var cancelledCall = clientA.CallToolAsync(repoA.Id, cancellationToken: cancelA.Token).AsTask();
                await cancellationHold.Entered.Task.WaitAsync(token);
                await cancelA.CancelAsync();
                var observedCancellation = false;
                try { _ = await cancelledCall.WaitAsync(token); }
                catch (OperationCanceledException) { observedCancellation = true; }
                await cancellationHold.Exited.Task.WaitAsync(token);
                CallToolResult? recoveredA = null;
                // Client cancellation may be observed before Kestrel has completed
                // the POST finally block. A bounded retry of only HTTP 429 proves
                // eventual slot release without accepting extra invocations.
                using var recoveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                recoveryDeadline.CancelAfter(TimeSpan.FromSeconds(3));
                while (recoveredA is null)
                {
                    try { recoveredA = await clientA.CallToolAsync(repoA.Id, cancellationToken: recoveryDeadline.Token); }
                    catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.TooManyRequests)
                    { await Task.Delay(20, recoveryDeadline.Token); }
                }
                check(observedCancellation && IsMetadataSuccess(recoveredA, GhHttpBackendTests.MarkerA) && Volatile.Read(ref ghStarts) == 15,
                    "cancellation releases A's admission slot and a fresh A dispatch succeeds");
            }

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
                  Volatile.Read(ref ghStarts) == 16 && invalidGhStartInfo == 0,
                "revoking A's bearer returns actual HTTP 401 while B retains its own positive control");
        }
        finally
        {
            try { await app.StopAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    internal static async Task<int?> TryRunCrashFixtureAsync(string[] args)
    {
        if (args is not ["--scoped-http-crash-fixture", var catalog, var grants,
                var journalDirectory, var effectMarker, var readyPath])
            return null;

        using var journal = HttpReceiptStorage.Open(journalDirectory, scoped: true);
        var dispatcher = new CrashAfterEffectDispatcher(effectMarker);
        await using var app = ScopedIntegrationHttp.BuildApplication(0, catalog, grants, dispatcher,
            receipts: journal);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()?.Addresses.SingleOrDefault()
            ?? throw new InvalidOperationException("The scoped crash fixture did not bind loopback.");
        await RegistryRecoveryTests.WriteSignalAsync(readyPath, address, CancellationToken.None);
        await dispatcher.Hold.Task;
        return 81;
    }

    private static async Task VerifyCrashAfterEffectAsync(Action<bool, string> check, string root,
        string catalogPath, string grantsPath, string tokenA, string tokenB, string repoA, string repoB,
        CancellationToken parentToken)
    {
        var fixtureDirectory = CreatePrivateDirectory(Path.Combine(root, "scoped-crash-after-effect"));
        var journalDirectory = Path.Combine(fixtureDirectory, "journal");
        HttpReceiptStorage.Initialize(journalDirectory, scoped: true);
        var markerPath = Path.Combine(fixtureDirectory, "effect.marker");
        var readyPath = Path.Combine(fixtureDirectory, "endpoint.ready");
        var operation = Guid.NewGuid();
        var pin = await ResolveRuntimeHostPinAsync();
        if (!await pin.MatchesCurrentAsync(parentToken))
            throw new InvalidOperationException("The pinned dotnet host changed before scoped crash fixture start.");
        var startInfo = DotnetSdkHostProbe.CreateStartInfo(pin);
        startInfo.ArgumentList.Clear();
        startInfo.ArgumentList.Add(typeof(ScopedIntegrationHttpTests).Assembly.Location);
        startInfo.ArgumentList.Add("--scoped-http-crash-fixture");
        foreach (var path in new[] { catalogPath, grantsPath, journalDirectory, markerPath, readyPath })
            startInfo.ArgumentList.Add(path);
        startInfo.RedirectStandardInput = false;
        startInfo.RedirectStandardOutput = false;
        startInfo.RedirectStandardError = false;
        startInfo.StandardOutputEncoding = null;
        startInfo.StandardErrorEncoding = null;
        using var child = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var childStarted = false;
        try
        {
            if (!(childStarted = child.Start()))
                throw new InvalidOperationException("Could not start the scoped crash fixture child.");
            using var readyDeadline = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
            readyDeadline.CancelAfter(TimeSpan.FromSeconds(15));
            while (!File.Exists(readyPath) && !child.HasExited)
                await Task.Delay(25, readyDeadline.Token);
            if (!File.Exists(readyPath) || child.HasExited)
                throw new InvalidOperationException("The scoped crash child exited before publishing its endpoint.");
            var childAddress = new Uri((await File.ReadAllTextAsync(readyPath, readyDeadline.Token)).TrimEnd('/') + "/");
            if (childAddress.Scheme != "http" || childAddress.Host != "127.0.0.1" || childAddress.IsDefaultPort ||
                childAddress.UserInfo.Length != 0 || childAddress.AbsolutePath != "/")
                throw new InvalidOperationException("Owned fixture did not publish a literal loopback endpoint.");
            var endpoint = new Uri(childAddress, "mcp");

            using var handlerA = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
            using var httpA = new HttpClient(handlerA) { Timeout = Timeout.InfiniteTimeSpan };
            httpA.DefaultRequestHeaders.TryAddWithoutValidation("Anything-Bridge-Operation-Id", operation.ToString("N"));
            await using var transportA = new HttpClientTransport(CreateTransportOptions(endpoint, tokenA), httpA);
            await using var clientA = await McpClient.CreateAsync(transportA, cancellationToken: readyDeadline.Token);
            using var callDeadline = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
            callDeadline.CancelAfter(TimeSpan.FromSeconds(20));
            var call = CallAfterPostAdmissionAsync(clientA, repoA, callDeadline.Token, markerPath);
            while (!File.Exists(markerPath) && !child.HasExited && !call.IsCompleted)
                await Task.Delay(25, callDeadline.Token);
            if (!File.Exists(markerPath) && call.IsCompleted)
            {
                var earlyResult = await call;
                throw new InvalidOperationException("Scoped crash fixture returned before its effect marker: " +
                    (IsGenericDenial(earlyResult) ? "generic denial" : earlyResult.IsError is true ? "other denial" : "unexpected success"));
            }
            check(File.Exists(markerPath) && !child.HasExited && !call.IsCompleted &&
                  await File.ReadAllTextAsync(markerPath, callDeadline.Token) == "effect\n",
                "scoped child remains alive after its admitted inert dispatcher durably records the side effect");
            if (!File.Exists(markerPath) || child.HasExited || call.IsCompleted)
                throw new InvalidOperationException("The scoped effect marker was not reached while the child was alive.");

            child.Kill(entireProcessTree: false);
            await child.WaitForExitAsync(callDeadline.Token);
            var returnedSuccess = false;
            try { returnedSuccess = (await call.WaitAsync(TimeSpan.FromSeconds(5))).IsError is not true; }
            catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException or TimeoutException) { }
            check(!returnedSuccess, "the scoped SDK request has no successful reply after child termination");

            var journalPath = Path.Combine(journalDirectory, "scoped-execution-receipts.bin");
            var pendingBytes = await File.ReadAllBytesAsync(journalPath, parentToken);
            check(pendingBytes.Length == 40 + 80 && pendingBytes[40 + 5] == (byte)ExecutionReceiptState.Pending &&
                  pendingBytes.AsSpan(40 + 32, 16).SequenceEqual(operation.ToByteArray()),
                "abrupt child termination leaves exactly the intended pending key before any recovery");
            using (var recovered = HttpReceiptStorage.Open(journalDirectory, scoped: true)) { }
            var recoveredBytes = await File.ReadAllBytesAsync(journalPath, parentToken);
            check(recoveredBytes.Length == 40 + 2 * 80 &&
                  recoveredBytes[40 + 5] == (byte)ExecutionReceiptState.Pending &&
                  recoveredBytes[40 + 80 + 5] == (byte)ExecutionReceiptState.Interrupted &&
                  pendingBytes.SequenceEqual(recoveredBytes.AsSpan(0, pendingBytes.Length).ToArray()) &&
                  recoveredBytes.AsSpan(40 + 80 + 32, 16).SequenceEqual(operation.ToByteArray()),
                "reopening the same scoped journal recovers the admitted key as interrupted");

            var recoveryDispatcher = new ReceiptFixtureDispatcher();
            using (var recovered = HttpReceiptStorage.Open(journalDirectory, scoped: true))
            await using (var app = ScopedIntegrationHttp.BuildApplication(0, catalogPath, grantsPath,
                recoveryDispatcher, receipts: recovered))
            {
                await app.StartAsync(parentToken);
                var address = app.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>()!.Addresses.Single();
                var recoveryEndpoint = new Uri(new Uri(address.TrimEnd('/') + "/"), "mcp");
                using var handlerA2 = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
                using var httpA2 = new HttpClient(handlerA2) { Timeout = Timeout.InfiniteTimeSpan };
                httpA2.DefaultRequestHeaders.TryAddWithoutValidation("Anything-Bridge-Operation-Id", operation.ToString("N"));
                await using var transportA2 = new HttpClientTransport(CreateTransportOptions(recoveryEndpoint, tokenA), httpA2);
                await using var clientA2 = await McpClient.CreateAsync(transportA2, cancellationToken: parentToken);
                using var handlerB = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
                using var httpB = new HttpClient(handlerB) { Timeout = Timeout.InfiniteTimeSpan };
                httpB.DefaultRequestHeaders.TryAddWithoutValidation("Anything-Bridge-Operation-Id", operation.ToString("N"));
                await using var transportB = new HttpClientTransport(CreateTransportOptions(recoveryEndpoint, tokenB), httpB);
                await using var clientB = await McpClient.CreateAsync(transportB, cancellationToken: parentToken);
                check(IsGenericDenial(await CallAfterPostAdmissionAsync(clientA2, repoA, parentToken)) &&
                      IsGenericDenial(await CallAfterPostAdmissionAsync(clientB, repoB, parentToken)) && recoveryDispatcher.Calls == 0,
                    "both authorized clients receive generic denial for the interrupted key without redispatch");
            }
            var duplicateBytes = await File.ReadAllBytesAsync(journalPath, parentToken);
            check(recoveredBytes.SequenceEqual(duplicateBytes),
                "duplicate denials from both clients leave the recovered journal byte-for-byte unchanged");
            var freshOperation = Guid.NewGuid();
            using (var recovered = HttpReceiptStorage.Open(journalDirectory, scoped: true))
            await using (var app = ScopedIntegrationHttp.BuildApplication(0, catalogPath, grantsPath,
                recoveryDispatcher, receipts: recovered))
            {
                await app.StartAsync(parentToken);
                var positiveAddress = app.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>()!.Addresses.Single();
                var endpointB = new Uri(new Uri(positiveAddress.TrimEnd('/') + "/"), "mcp");
                using var handlerB = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
                using var httpB = new HttpClient(handlerB) { Timeout = Timeout.InfiniteTimeSpan };
                httpB.DefaultRequestHeaders.TryAddWithoutValidation("Anything-Bridge-Operation-Id", freshOperation.ToString("N"));
                await using var transportB = new HttpClientTransport(CreateTransportOptions(endpointB, tokenB), httpB);
                await using var clientB = await McpClient.CreateAsync(transportB, cancellationToken: parentToken);
                check(IsMetadataSuccess(await CallAfterPostAdmissionAsync(clientB, repoB, parentToken),
                          GhHttpBackendTests.MarkerB) && recoveryDispatcher.Calls == 1,
                    "a distinct authorized key succeeds through another reopened scoped endpoint");
            }
            var afterFreshKey = await File.ReadAllBytesAsync(journalPath, parentToken);
            check(afterFreshKey.Length == recoveredBytes.Length + 2 * 80 &&
                  recoveredBytes.SequenceEqual(afterFreshKey.AsSpan(0, recoveredBytes.Length).ToArray()) &&
                  afterFreshKey.AsSpan(recoveredBytes.Length + 32, 16).SequenceEqual(freshOperation.ToByteArray()) &&
                  afterFreshKey.AsSpan(recoveredBytes.Length + 80 + 32, 16).SequenceEqual(freshOperation.ToByteArray()) &&
                  afterFreshKey[recoveredBytes.Length + 5] == (byte)ExecutionReceiptState.Pending &&
                  afterFreshKey[recoveredBytes.Length + 80 + 5] == (byte)ExecutionReceiptState.Completed &&
                  File.ReadAllText(markerPath) == "effect\n",
                "the positive control appends only its own receipt and leaves the original effect marker unchanged");
        }
        finally
        {
            if (childStarted && !child.HasExited)
            {
                child.Kill(entireProcessTree: false);
                using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await child.WaitForExitAsync(cleanupDeadline.Token);
            }
            if (Directory.Exists(fixtureDirectory))
                Directory.Delete(fixtureDirectory, recursive: true);
        }
    }

    // A completed SDK POST (including initialization/list) may return before Kestrel releases its admission slot.
    // The sequential fixtures allow only this explicit pre-dispatch rejection; held-concurrency and clock-armed tests remain direct.
    // Only explicit HTTP 429 is a known pre-dispatch rejection. Keep the same operation
    // ID, never retry any ambiguous response, and bound the admission wait.
    private static async Task<CallToolResult> CallAfterPostAdmissionAsync(McpClient client,
        string tool, CancellationToken token, string? effectMarker = null)
        => await AfterPostAdmissionAsync(async () => await client.CallToolAsync(tool, cancellationToken: token), token,
            () => effectMarker is null || !File.Exists(effectMarker));

    private static Task<IList<McpClientTool>> ListToolsAfterPostAdmissionAsync(McpClient client,
        CancellationToken token) => AfterPostAdmissionAsync(
        async () => await client.ListToolsAsync(cancellationToken: token), token);

    private static async Task<T> AfterPostAdmissionAsync<T>(Func<Task<T>> request,
        CancellationToken token, Func<bool>? retrySafe = null)
    {
        var wait = Stopwatch.StartNew();
        while (true)
        {
            try { return await request(); }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.TooManyRequests &&
                wait.Elapsed < TimeSpan.FromSeconds(3) && (retrySafe?.Invoke() ?? true))
            {
                await Task.Delay(25, token);
            }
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

    private static bool IsDotnetVersionSuccess(CallToolResult result, string expectedSha) =>
        result.IsError is not true && result.StructuredContent is { ValueKind: JsonValueKind.Object } value &&
        value.TryGetProperty("version", out var version) && version.GetInt32() == 1 &&
        value.TryGetProperty("executableSha256", out var pin) && pin.GetString() == expectedSha &&
        value.TryGetProperty("sdkVersion", out var sdkVersion) &&
        DotnetSdkSemanticVersion.TryParseSingleLine(sdkVersion.GetString() + "\n", out _);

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

    private sealed class ReceiptFixtureDispatcher : IScopedIntegrationDispatcher
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        public Task<CallToolResult> DispatchAsync(ScopedIntegration integration, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _calls);
            var marker = integration.Id == "repo-a" ? GhHttpBackendTests.MarkerA : GhHttpBackendTests.MarkerB;
            var value = JsonSerializer.SerializeToElement(new { name = "widgets", url = "https://github.com/acme/widgets", description = marker });
            return Task.FromResult(new CallToolResult
            {
                StructuredContent = value,
                Content = [new TextContentBlock { Text = value.GetRawText() }]
            });
        }
    }

    private sealed class CrashAfterEffectDispatcher(string markerPath) : IScopedIntegrationDispatcher
    {
        internal TaskCompletionSource Hold { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CallToolResult> DispatchAsync(ScopedIntegration integration, CancellationToken cancellationToken)
        {
            await RegistryRecoveryTests.WriteSignalAsync(markerPath, "effect\n", cancellationToken);
            await Hold.Task.WaitAsync(cancellationToken);
            return new CallToolResult();
        }
    }

    private sealed class HoldOnceDispatcher(IScopedIntegrationDispatcher inner) : IScopedIntegrationDispatcher
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Hold> _armed = new(StringComparer.Ordinal);

        internal Hold Arm(string integrationId, bool failAfterRelease = false)
        {
            var hold = new Hold(failAfterRelease);
            if (!_armed.TryAdd(integrationId, hold))
                throw new InvalidOperationException("A hold is already armed for this fixture integration.");
            return hold;
        }

        public async Task<CallToolResult> DispatchAsync(ScopedIntegration integration, CancellationToken cancellationToken)
        {
            if (_armed.TryRemove(integration.Id, out var hold))
            {
                hold.Entered.TrySetResult(true);
                try
                {
                    await hold.Release.Task.WaitAsync(cancellationToken);
                    if (hold.FailAfterRelease) throw new InvalidOperationException("synthetic fixture failure");
                }
                finally { hold.Exited.TrySetResult(true); }
            }
            return await inner.DispatchAsync(integration, cancellationToken);
        }

        internal sealed class Hold(bool failAfterRelease)
        {
            internal bool FailAfterRelease { get; } = failAfterRelease;
            internal TaskCompletionSource<bool> Entered { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<bool> Release { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<bool> Exited { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed class RecordingDotnetRunner : IDotnetSdkProcessRunner
    {
        private readonly DotnetSdkProcessRunner _real = new();
        private int _calls;
        private int _exact = 1;
        internal int Calls => Volatile.Read(ref _calls);
        internal bool HasOnlyFixedRealInvocation => Calls == 1 && Volatile.Read(ref _exact) == 1;
        internal bool HasExactVersionInvocation => Calls == 2 && Volatile.Read(ref _exact) == 1;

        public async Task<DotnetSdkProcessCapture> RunAsync(
            DotnetSdkHostPin pin,
            ProcessStartInfo startInfo,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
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
                        startInfo.ArgumentList.Count == 1 && startInfo.ArgumentList[0] == (call == 1 ? "--list-sdks" : "--version") && call <= 2 &&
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
