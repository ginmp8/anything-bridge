using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnythingBridge;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class ScopedIntegrationCatalogCommandTests
{
    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        var root = ResolvePhysicalPath(CreatePrivateDirectory(Path.Combine(testRoot, "scoped-catalog-commands")));
        var catalog = Path.Combine(root, "gateway-catalog.json");
        var ghPath = Path.Combine(root, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        var bytes = "synthetic CLI catalog identity; never execute"u8.ToArray();
        await File.WriteAllBytesAsync(ghPath, bytes);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(ghPath, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        check((await RunAsync(["gateway-catalog", "init", catalog])).Exit == 2 && !File.Exists(catalog),
            "catalog initialization requires explicit local confirmation");
        check((await RunAsync(["gateway-catalog", "init", catalog, "--confirm"])).Exit == 0,
            "operator command initializes a new separate empty catalog");
        var emptyBytes = await File.ReadAllBytesAsync(catalog);
        check((await RunAsync(["gateway-catalog", "init", catalog, "--confirm"])).Exit != 0 &&
              (await File.ReadAllBytesAsync(catalog)).SequenceEqual(emptyBytes),
            "reinitialization cannot overwrite an existing catalog");

        string[] register = ["gateway-catalog", "register-gh", catalog, "repo-metadata", ghPath,
            sha, "fixture-account", "acme", "widgets", "--confirm"];
        check((await RunAsync(register[..^1])).Exit == 2 &&
              (await ScopedIntegrationCatalog.ReadAsync(catalog)) is { Count: 0 },
            "missing confirmation cannot register an integration");
        var incorrectPin = register.ToArray();
        incorrectPin[5] = new string('0', 64);
        check((await RunAsync(incorrectPin)).Exit != 0 &&
              (await ScopedIntegrationCatalog.ReadAsync(catalog)) is { Count: 0 },
            "operator registration verifies the actual pinned bytes without executing the file");

        var registered = await RunAsync(register);
        var snapshot = await ScopedIntegrationCatalog.ReadAsync(catalog);
        var entry = snapshot?.SingleOrDefault();
        check(registered.Exit == 0 && entry is { Id: "repo-metadata", Enabled: false, Kind: "github_repository_metadata" } &&
              entry.Generation != Guid.Empty && entry.Sha256 == sha && entry.Repository == "widgets",
            "operator registers a fixed pinned gh catalog entry disabled by default");
        if (entry is null)
            throw new InvalidOperationException("The newly registered fixture entry is unavailable.");

        var listed = await RunAsync(["gateway-catalog", "list", catalog]);
        using (var json = JsonDocument.Parse(listed.Output))
        {
            var display = json.RootElement;
            var entries = display.GetProperty("integrations");
            check(listed.Exit == 0 && display.GetProperty("authority").GetString() == "inventory-only" &&
                  entries.GetArrayLength() == 1 &&
                  entries[0].GetProperty("generation").GetString() == entry.Generation.ToString("N") &&
                  entries[0].GetProperty("scopeFingerprint").GetString() == entry.ScopeFingerprint,
                "operator list exposes generation/fingerprint to bind a separate grant but does not grant execution");
        }
        check((await RunAsync(["gateway-catalog", "enable", catalog, entry.Id, "--confirm"])).Exit == 0 &&
              (await ScopedIntegrationCatalog.ReadAsync(catalog))?.SingleOrDefault() is { Enabled: true } enabled &&
              enabled.ScopeFingerprint == entry.ScopeFingerprint,
            "enable command changes availability without rewriting the exact scope");
        check((await RunAsync(["gateway-catalog", "disable", catalog, entry.Id, "--confirm"])).Exit == 0 &&
              (await ScopedIntegrationCatalog.ReadAsync(catalog))?.SingleOrDefault() is { Enabled: false } disabled &&
              disabled.ScopeFingerprint == entry.ScopeFingerprint,
            "disable command atomically withdraws this entry without changing its grant binding");
        check((await RunAsync(["gateway-catalog", "remove", catalog, entry.Id, "--confirm"])).Exit == 0 &&
              (await ScopedIntegrationCatalog.ReadAsync(catalog)) is { Count: 0 },
            "remove command withdraws only the registered entry");
        check((await RunAsync(register)).Exit == 0 &&
              (await ScopedIntegrationCatalog.ReadAsync(catalog))?.SingleOrDefault() is { } renewed &&
              renewed.Generation != entry.Generation && renewed.ScopeFingerprint != entry.ScopeFingerprint &&
              !renewed.Enabled,
            "registering the same ID again creates a fresh disabled generation with a different binding");

        // Dotnet registration takes only a sha for the reviewed platform host,
        // not an executable path, command, or project.
        check((await RunAsync(["gateway-catalog", "register-dotnet", catalog, "sdk", ghPath, sha, "--confirm"])).Exit == 2,
            "dotnet registration rejects an arbitrary executable path");
        if (DotnetSdkHostPin.DefaultHost() is { } standardHost && File.Exists(standardHost) &&
            (!OperatingSystem.IsLinux() || LinuxRegularFile.TryGetIdentity(standardHost, out _)))
        {
            await using var stream = new FileStream(standardHost, FileMode.Open, FileAccess.Read, FileShare.Read);
            var expected = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
            check((await RunAsync(["gateway-catalog", "register-dotnet", catalog, "wrong-pin", new string('0', 64), "--confirm"])).Exit != 0,
                "dotnet registration rejects a mismatched standard-host digest");
            var sdk = await RunAsync(["gateway-catalog", "register-dotnet", catalog, "sdk", expected, "--confirm"]);
            var sdkEntry = (await ScopedIntegrationCatalog.ReadAsync(catalog))?.SingleOrDefault(x => x.Id == "sdk");
            check(sdk.Exit == 0 && sdkEntry is { Kind: "dotnet_sdk_inventory", Enabled: false } &&
                  sdkEntry.Sha256 == expected && sdkEntry.Account is null && sdkEntry.Owner is null && sdkEntry.Repository is null,
                "standard platform SDK host registration is pinned and disabled with no project scope or execution");
        }
        else
        {
            check((await RunAsync(["gateway-catalog", "register-dotnet", catalog, "sdk", sha, "--confirm"])).Exit != 0,
                "dotnet adapter cannot be registered without the supported standard platform host");
        }
    }

    private static async Task<(int Exit, string Output)> RunAsync(string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var result = await BridgeCommand.RunAsync(args, output, error);
        return (result, output.ToString());
    }
}
