using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnythingBridge;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class ScopedIntegrationCatalogTests
{
    private const string GhKind = "github_repository_metadata";
    private const string DotnetKind = "dotnet_sdk_inventory";

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        var root = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "scoped-integrations-" + Guid.NewGuid().ToString("N"))));
        var catalogPath = Path.Combine(root, "integrations.json");
        var grantsPath = Path.Combine(root, "grants.json");
        var toolsDirectory = CreatePrivateDirectory(Path.Combine(root, "inert-tools"));
        var ghPath = Path.GetFullPath(Path.Combine(toolsDirectory, OperatingSystem.IsWindows() ? "gh.exe" : "gh"));
        var dotnetPath = Path.GetFullPath(Path.Combine(toolsDirectory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var ghBytes = "inert gh fixture; never launched\n"u8.ToArray();
        var dotnetBytes = "inert dotnet fixture; never launched\n"u8.ToArray();
        await File.WriteAllBytesAsync(ghPath, ghBytes);
        await File.WriteAllBytesAsync(dotnetPath, dotnetBytes);
        SetOwnerOnlyFile(ghPath);
        SetOwnerOnlyFile(dotnetPath);
        var ghHash = Hex(SHA256.HashData(ghBytes));
        var dotnetHash = Hex(SHA256.HashData(dotnetBytes));

        var digestA = ScopedHttp.TokenDigest(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)))!;
        var digestB = ScopedHttp.TokenDigest(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)))!;
        var digestUnknown = ScopedHttp.TokenDigest(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)))!;
        var clock = new FixedTimeProvider(new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var policy = new ScopedIntegrationPolicy(catalogPath, grantsPath, clock);

        check(await ScopedIntegrationCatalog.ReadAsync(catalogPath) is null && !await policy.AuthenticateAsync(digestA),
            "missing catalog and scoped grants do not invent integrations or authority");
        check(await ScopedIntegrationCatalog.InitializeAsync(catalogPath) &&
              !await ScopedIntegrationCatalog.InitializeAsync(catalogPath),
            "operator-owned private catalog initializes only once");
        var gh = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, "github-read", GhKind,
            ghPath, ghHash, "synthetic-account", "fixture-owner", "fixture-repository")
            ?? throw new InvalidOperationException("Could not register inert gh descriptor.");
        var dotnet = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, "dotnet-read", DotnetKind,
            dotnetPath, dotnetHash) ?? throw new InvalidOperationException("Could not register inert SDK descriptor.");
        check(!gh.Enabled && !dotnet.Enabled && gh.Generation != Guid.Empty && dotnet.Generation != Guid.Empty &&
              gh.Generation != dotnet.Generation,
            "both typed descriptors register disabled with independent fresh generations");
        check(await ScopedIntegrationCatalog.RegisterAsync(catalogPath, gh.Id, GhKind, ghPath, ghHash,
                  "synthetic-account", "fixture-owner", "fixture-repository") is null &&
              await ScopedIntegrationCatalog.RegisterAsync(catalogPath, "invalid:tool", DotnetKind, dotnetPath, dotnetHash) is null &&
              await ScopedIntegrationCatalog.RegisterAsync(catalogPath, "invalid-kind", "shell", ghPath, ghHash) is null,
            "duplicate IDs and unknown kinds or invalid tool names cannot register");
        check(!await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, "missing-id", true) &&
              !await ScopedIntegrationCatalog.RemoveAsync(catalogPath, "missing-id"),
            "unknown integration enable/remove is a no-op");
        var initialCatalog = (await ScopedIntegrationCatalog.ReadAsync(catalogPath))!;
        check(initialCatalog.Count == 2 &&
              initialCatalog.Single(item => item.Id == gh.Id).Kind == GhKind &&
              initialCatalog.Single(item => item.Id == dotnet.Id).Kind == DotnetKind,
            "catalog preserves the two typed inert read-only descriptors");

        check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, gh.Id, true) &&
              await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, dotnet.Id, true) &&
              !await policy.AuthenticateAsync(digestA) && (await policy.ListAuthorizedAsync(digestA)).Count == 0 &&
              await policy.AuthorizeAsync(digestA, gh.Id) is null,
            "even enabled inventory alone cannot create any grant");
        var enabledGh = (await ScopedIntegrationCatalog.ReadAsync(catalogPath))!.Single(item => item.Id == gh.Id);
        check(enabledGh.Enabled && enabledGh.Generation == gh.Generation && enabledGh.ScopeFingerprint == gh.ScopeFingerprint,
            "enablement leaves exact scope identity unchanged");

        var scopeA = Bind(gh);
        var scopeB = Bind(dotnet);
        var expiry = clock.GetUtcNow().AddHours(1);
        var grantA = new ClientGrant("client-a", digestA, expiry, [scopeA]);
        var grantB = new ClientGrant("client-b", digestB, expiry, [scopeB]);
        var grantEmpty = new ClientGrant("client-empty", digestUnknown, expiry, []);
        await AtomicWriteAsync(grantsPath, SerializeGrants(grantA, grantB, grantEmpty));
        check(await policy.AuthenticateAsync(digestUnknown) &&
              (await policy.ListAuthorizedAsync(digestUnknown)).Count == 0 &&
              await policy.AuthorizeAsync(digestUnknown, gh.Id) is null,
            "an authenticated client with zero scopes receives no integrations");
        var activeGrants = SerializeGrants(grantA, grantB);
        await AtomicWriteAsync(grantsPath, activeGrants);
        var listedA = await policy.ListAuthorizedAsync(digestA);
        var listedB = await policy.ListAuthorizedAsync(digestB);
        check(await policy.AuthenticateAsync(digestA) && await policy.AuthenticateAsync(digestB) &&
              Exactly(listedA, gh.Id) && Exactly(listedB, dotnet.Id),
            "independent credentials list only their exact enabled integration bindings");
        check(await policy.AuthorizeAsync(digestA, dotnet.Id) is null &&
              await policy.AuthorizeAsync(digestB, gh.Id) is null &&
              !await policy.AuthenticateAsync(digestUnknown),
            "client credentials cannot authorize another client scope or an unknown identity");
        var originalCandidate = await policy.AuthorizeAsync(digestA, gh.Id)
            ?? throw new InvalidOperationException("Expected exact catalog candidate.");
        check(await policy.ReauthorizeAsync(digestA, originalCandidate) is not null,
            "exact unchanged candidate reauthorizes without dispatching anything");

        check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, gh.Id, false) &&
              (await policy.ListAuthorizedAsync(digestA)).Count == 0 &&
              await policy.AuthorizeAsync(digestA, gh.Id) is null &&
              await policy.ReauthorizeAsync(digestA, originalCandidate) is null &&
              Exactly(await policy.ListAuthorizedAsync(digestB), dotnet.Id),
            "disable withdraws previous candidate and leaves B's independent scope");
        check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, gh.Id, true) &&
              await policy.ReauthorizeAsync(digestA, originalCandidate) is not null,
            "explicit re-enable restores a still-valid unchanged generation binding");

        // A real operator-style atomic catalog replacement preserves the ID
        // and generation but changes the configured repository.
        var changedJson = JsonNode.Parse(await File.ReadAllTextAsync(catalogPath))!.AsObject();
        var changedRow = changedJson["integrations"]!.AsArray().Single(
            row => row?["id"]?.GetValue<string>() == gh.Id)!.AsObject();
        changedRow["repository"] = "fixture-repository-v2";
        await AtomicWriteAsync(catalogPath, changedJson.ToJsonString());
        var changedGh = (await ScopedIntegrationCatalog.ReadAsync(catalogPath))!.Single(item => item.Id == gh.Id);
        check(changedGh.Generation == gh.Generation && changedGh.Enabled &&
              changedGh.ScopeFingerprint != gh.ScopeFingerprint,
            "same ID/generation with changed repository has a different exact scope fingerprint");
        check(await policy.AuthorizeAsync(digestA, gh.Id) is null &&
              await policy.ReauthorizeAsync(digestA, originalCandidate) is null &&
              Exactly(await policy.ListAuthorizedAsync(digestB), dotnet.Id),
            "old grant and pre-change candidate cannot authorize a changed repository; B stays isolated");

        var changedGrantA = new ClientGrant("client-a", digestA, expiry, [Bind(changedGh)]);
        await AtomicWriteAsync(grantsPath, SerializeGrants(changedGrantA, grantB));
        var changedCandidate = await policy.AuthorizeAsync(digestA, gh.Id);
        check(changedCandidate is not null && changedCandidate.ScopeFingerprint == changedGh.ScopeFingerprint &&
              await policy.ReauthorizeAsync(digestA, changedCandidate) is not null &&
              await policy.ReauthorizeAsync(digestA, originalCandidate) is null &&
              Exactly(await policy.ListAuthorizedAsync(digestB), dotnet.Id),
            "fresh explicit scope grant allows only the new candidate, never a stale candidate or wider B");

        // Between list/call, revoke on disk and re-read before any future dispatch.
        var listedBeforeRevocation = (await policy.ListAuthorizedAsync(digestA)).Single();
        await AtomicWriteAsync(grantsPath, SerializeGrants(grantB));
        check(!await policy.AuthenticateAsync(digestA) &&
              await policy.ReauthorizeAsync(digestA, listedBeforeRevocation) is null &&
              await policy.AuthorizeAsync(digestA, gh.Id) is null &&
              Exactly(await policy.ListAuthorizedAsync(digestB), dotnet.Id),
            "revocation after list is denied by actual reauthorization, B still lists its exact scope");

        await AtomicWriteAsync(grantsPath, SerializeGrants(changedGrantA, grantB));
        check(await ScopedIntegrationCatalog.RemoveAsync(catalogPath, gh.Id) &&
              await policy.AuthorizeAsync(digestA, gh.Id) is null,
            "removal immediately invalidates old integration scope");
        var recreated = await ScopedIntegrationCatalog.RegisterAsync(catalogPath, gh.Id, GhKind,
            ghPath, ghHash, "synthetic-account", "fixture-owner", "fixture-repository-v2")
            ?? throw new InvalidOperationException("Could not re-register exact fixture scope.");
        check(!recreated.Enabled && recreated.Kind == changedGh.Kind && recreated.ExecutablePath == changedGh.ExecutablePath &&
              recreated.Sha256 == changedGh.Sha256 && recreated.Account == changedGh.Account &&
              recreated.Owner == changedGh.Owner && recreated.Repository == changedGh.Repository &&
              recreated.Generation != changedGh.Generation && recreated.ScopeFingerprint != changedGh.ScopeFingerprint,
            "re-registering identical configuration creates a fresh disabled generation and scope binding");
        check(await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, gh.Id, true) &&
              await policy.AuthorizeAsync(digestA, gh.Id) is null &&
              await policy.ReauthorizeAsync(digestA, changedCandidate!) is null &&
              Exactly(await policy.ListAuthorizedAsync(digestB), dotnet.Id),
            "old candidate and grant cannot cross a remove-and-recreate generation boundary");

        var currentScopeA = Bind(recreated);
        var freshGrantA = new ClientGrant("client-a", digestA, expiry, [currentScopeA]);
        activeGrants = SerializeGrants(freshGrantA, grantB);
        await AtomicWriteAsync(grantsPath, activeGrants);
        var freshA = await policy.AuthorizeAsync(digestA, gh.Id);
        check(freshA is not null && freshA.Generation == recreated.Generation &&
              await policy.ReauthorizeAsync(digestA, freshA) is not null &&
              Exactly(await policy.ListAuthorizedAsync(digestA), gh.Id) &&
              Exactly(await policy.ListAuthorizedAsync(digestB), dotnet.Id),
            "new exact generation grant restores A while preserving the independent B control");

        var expiredA = freshGrantA with { ExpiresUtc = clock.GetUtcNow() };
        await AtomicWriteAsync(grantsPath, SerializeGrants(expiredA, grantB));
        check(!await policy.AuthenticateAsync(digestA) &&
              (await policy.ListAuthorizedAsync(digestA)).Count == 0 &&
              await policy.AuthorizeAsync(digestA, gh.Id) is null &&
              await policy.AuthenticateAsync(digestB) && Exactly(await policy.ListAuthorizedAsync(digestB), dotnet.Id),
            "explicit UTC expiry is denied at the clock boundary without affecting B");
        await AtomicWriteAsync(grantsPath, activeGrants);

        var goodCatalog = await File.ReadAllTextAsync(catalogPath);
        async Task VerifyBadCatalogAsync(string bad, string label)
        {
            await AtomicWriteAsync(catalogPath, bad);
            check(await ScopedIntegrationCatalog.ReadAsync(catalogPath) is null &&
                  (await policy.ListAuthorizedAsync(digestA)).Count == 0 &&
                  (await policy.ListAuthorizedAsync(digestB)).Count == 0 &&
                  await policy.AuthorizeAsync(digestA, gh.Id) is null &&
                  await policy.AuthorizeAsync(digestB, dotnet.Id) is null,
                label + " fails closed for both clients");
            check(!await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, dotnet.Id, false) &&
                  !await ScopedIntegrationCatalog.RemoveAsync(catalogPath, dotnet.Id) &&
                  await ScopedIntegrationCatalog.RegisterAsync(catalogPath, "never-added",
                      DotnetKind, dotnetPath, dotnetHash) is null &&
                  await File.ReadAllTextAsync(catalogPath) == bad,
                label + " is not silently overwritten by catalog mutations");
            await AtomicWriteAsync(catalogPath, goodCatalog);
        }

        await VerifyBadCatalogAsync("not-json", "malformed catalog");
        await VerifyBadCatalogAsync("""{"version":1,"version":1,"integrations":[]}""", "duplicate catalog property");
        var duplicateRows = JsonNode.Parse(goodCatalog)!.AsObject();
        var rows = duplicateRows["integrations"]!.AsArray();
        rows.Add(rows[0]!.DeepClone());
        await VerifyBadCatalogAsync(duplicateRows.ToJsonString(), "duplicate catalog ID/generation");
        var sameGenerationRows = JsonNode.Parse(goodCatalog)!.AsObject();
        var genRows = sameGenerationRows["integrations"]!.AsArray();
        genRows[1]!.AsObject()["generation"] = genRows[0]!["generation"]!.GetValue<string>();
        await VerifyBadCatalogAsync(sameGenerationRows.ToJsonString(), "duplicate generation across different IDs");
        await VerifyBadCatalogAsync(goodCatalog.Replace(DotnetKind, "unknown-integration-kind", StringComparison.Ordinal),
            "unknown catalog kind");
        var unknownFields = JsonNode.Parse(goodCatalog)!.AsObject();
        unknownFields["integrations"]!.AsArray()[0]!.AsObject()["command"] = "untrusted";
        await VerifyBadCatalogAsync(unknownFields.ToJsonString(), "unexpected catalog command field");
        await VerifyBadCatalogAsync(new string(' ', 32 * 1024 + 1), "oversized catalog");

        async Task VerifyBadGrantsAsync(string bad, string label)
        {
            await AtomicWriteAsync(grantsPath, bad);
            check(!await policy.AuthenticateAsync(digestA) && !await policy.AuthenticateAsync(digestB) &&
                  (await policy.ListAuthorizedAsync(digestA)).Count == 0 &&
                  (await policy.ListAuthorizedAsync(digestB)).Count == 0 &&
                  await policy.AuthorizeAsync(digestA, gh.Id) is null &&
                  await policy.AuthorizeAsync(digestB, dotnet.Id) is null,
                label + " fails closed for all clients and scopes");
            await AtomicWriteAsync(grantsPath, activeGrants);
        }
        await VerifyBadGrantsAsync("not-json", "malformed grants");
        await VerifyBadGrantsAsync("""{"version":1,"version":1,"clients":[]}""", "duplicate grant property");
        await VerifyBadGrantsAsync(SerializeGrants(freshGrantA, freshGrantA, grantB), "duplicate grant client ID/digest");
        await VerifyBadGrantsAsync(SerializeGrants(freshGrantA, freshGrantA with { Id = "client-a-copy" }, grantB),
            "duplicate token digest across otherwise distinct IDs");
        await VerifyBadGrantsAsync(SerializeGrants(freshGrantA with { Scopes = [currentScopeA,
            currentScopeA with { Generation = Guid.NewGuid() }] }, grantB), "duplicate scope ID with differing generation");
        var offsetless = JsonNode.Parse(activeGrants)!.AsObject();
        offsetless["clients"]!.AsArray()[0]!.AsObject()["expiresUtc"] = "2030-01-02T04:04:05";
        await VerifyBadGrantsAsync(offsetless.ToJsonString(), "offsetless expiry");
        await VerifyBadGrantsAsync(new string(' ', 32 * 1024 + 1), "oversized grants");

        File.Delete(grantsPath);
        check(!await policy.AuthenticateAsync(digestA) &&
              (await policy.ListAuthorizedAsync(digestB)).Count == 0,
            "missing grants fail closed instead of falling back to legacy authentication");
        await AtomicWriteAsync(grantsPath, activeGrants);
        check(Exactly(await policy.ListAuthorizedAsync(digestB), dotnet.Id) &&
              await policy.ReauthorizeAsync(digestA, freshA!) is not null,
            "valid restored snapshots recover exact authorized candidates without dispatch");
        CryptographicOperations.ZeroMemory(digestA);
        CryptographicOperations.ZeroMemory(digestB);
        CryptographicOperations.ZeroMemory(digestUnknown);
    }

    private static bool Exactly(IReadOnlyList<ScopedIntegration> list, string id) =>
        list.Count == 1 && list[0].Id == id;

    private static ScopeGrant Bind(ScopedIntegration entry) => new(entry.Id, entry.Generation, entry.ScopeFingerprint);

    private static string SerializeGrants(params ClientGrant[] clients) => JsonSerializer.Serialize(new
    {
        version = 1,
        clients = clients.Select(client => new
        {
            id = client.Id, tokenDigest = Hex(client.Digest), expiresUtc = Utc(client.ExpiresUtc),
            scopes = client.Scopes.Select(scope => new
            {
                id = scope.Id, generation = scope.Generation.ToString("N"), scopeFingerprint = scope.ScopeFingerprint
            }).ToArray()
        }).ToArray()
    });

    private static async Task AtomicWriteAsync(string path, string content)
    {
        var stage = path + ".fixture-" + Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(stage, content, new UTF8Encoding(false));
        SetOwnerOnlyFile(stage);
        File.Move(stage, path, overwrite: true);
    }

    private static void SetOwnerOnlyFile(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
    private static string Utc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
    private sealed record ScopeGrant(string Id, Guid Generation, string ScopeFingerprint);
    private sealed record ClientGrant(string Id, byte[] Digest, DateTimeOffset ExpiresUtc, IReadOnlyList<ScopeGrant> Scopes);
}
