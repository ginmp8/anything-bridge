using System.Security.Cryptography;
using System.Text.Json;
using AnythingBridge;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class CapabilityPlannerTests
{
    private const string Kind = "github_repository_metadata";

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        var root = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "capability-planner-" + Guid.NewGuid().ToString("N"))));

        var absentPath = Path.Combine(root, "absent.json");
        await ScopedIntegrationCatalog.InitializeAsync(absentPath);
        var absent = await CapabilityPlanner.CreateAsync(Kind, absentPath);
        check(absent.Decision == "refused" && absent.Selection is null &&
              absent.Diagnostics[0].Code == "absent" && absent.Execution == "not_started",
            "planner refuses an absent exact capability without inventing catalog inventory");

        var disabledPath = Path.Combine(root, "disabled.json");
        var disabled = await CreateCatalogAsync(root, disabledPath, "disabled", "disabled-gh", enable: false);
        check(disabled.Decision == "refused" && disabled.Diagnostics[0].Code == "denied_disabled" &&
              disabled.Selection is null,
            "disabled exact catalog integration is denied with no fallback");

        var reusablePath = Path.Combine(root, "reusable.json");
        var reusable = await CreateCatalogAsync(root, reusablePath, "reusable", "reviewed-gh", enable: true);
        var reusableAgain = await CapabilityPlanner.CreateAsync(Kind, reusablePath);
        var reusableSelection = reusable.Selection;
        check(reusable.Decision == "candidate" && reusableSelection is not null &&
              reusableSelection.IntegrationId == "reviewed-gh" &&
              reusableSelection.Reason == "unique_enabled_exact_catalog_match" &&
              JsonSerializer.Serialize(reusable) == JsonSerializer.Serialize(reusableAgain) &&
              reusable.Required.SequenceEqual(["explicit_client_grant", "explicit_operator_consent"]) &&
              reusable.Diagnostics.Any(item => item.Code == "grant_not_checked") &&
              reusable.Execution == "not_started",
            "unique reviewed current integration produces a stable candidate while preserving explicit grant and consent gates");

        var ambiguousPath = Path.Combine(root, "ambiguous.json");
        await ScopedIntegrationCatalog.InitializeAsync(ambiguousPath);
        var ambiguousExecutable = await CreateExecutableAsync(root, "ambiguous-gh");
        var ambiguousHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(ambiguousExecutable)));
        foreach (var id in new[] { "ambiguous-a", "ambiguous-b" })
        {
            await ScopedIntegrationCatalog.RegisterAsync(ambiguousPath, id, Kind, ambiguousExecutable,
                ambiguousHash, "fixture-account", "fixture-owner", "fixture-repository");
            await ScopedIntegrationCatalog.SetEnabledAsync(ambiguousPath, id, true);
        }
        var ambiguous = await CapabilityPlanner.CreateAsync(Kind, ambiguousPath);
        check(ambiguous.Decision == "refused" && ambiguous.Diagnostics[0].Code == "ambiguous" &&
              ambiguous.Selection is null,
            "multiple enabled exact matches refuse deterministic guessing");

        var stalePath = Path.Combine(root, "stale.json");
        var staleExecutable = await CreateExecutableAsync(root, "stale-gh");
        var staleHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(staleExecutable)));
        await ScopedIntegrationCatalog.InitializeAsync(stalePath);
        await ScopedIntegrationCatalog.RegisterAsync(stalePath, "stale-gh", Kind, staleExecutable,
            staleHash, "fixture-account", "fixture-owner", "fixture-repository");
        await ScopedIntegrationCatalog.SetEnabledAsync(stalePath, "stale-gh", true);
        await File.AppendAllTextAsync(staleExecutable, " changed after review");
        var stale = await CapabilityPlanner.CreateAsync(Kind, stalePath);
        check(stale.Decision == "refused" && stale.Diagnostics[0].Code == "stale_pin" &&
              stale.Selection is null,
            "changed executable pin is refused as stale without launching the executable");

        var unsupported = await CapabilityPlanner.CreateAsync("shell_command", absentPath);
        check(unsupported.Decision == "refused" && unsupported.Diagnostics[0].Code == "no_backend" &&
              unsupported.Selection is null && unsupported.Execution == "not_started",
            "unsupported capability reports no backend and never falls back to a command");

        var invalidPath = Path.Combine(root, "invalid.json");
        await File.WriteAllTextAsync(invalidPath, "{\"version\":1,\"integrations\":[{}]}");
        var invalid = await CapabilityPlanner.CreateAsync(Kind, invalidPath);
        check(invalid.Decision == "refused" && invalid.Diagnostics[0].Code == "catalog_invalid_or_unavailable",
            "strict existing catalog validator rejects malformed candidate inventory");

        var outputA = new StringWriter();
        var outputB = new StringWriter();
        check(await BridgeCommand.RunAsync(["plan", Kind, reusablePath], outputA, TextWriter.Null) == 0 &&
              await BridgeCommand.RunAsync(["plan", Kind, reusablePath], outputB, TextWriter.Null) == 0 &&
              outputA.ToString() == outputB.ToString() && JsonDocument.Parse(outputA.ToString()).RootElement
                  .GetProperty("execution").GetString() == "not_started",
            "CLI emits byte-stable JSON for unchanged explicit inputs");
    }

    private static async Task<CapabilityPlan> CreateCatalogAsync(string root, string catalogPath,
        string scenario, string id, bool enable)
    {
        await ScopedIntegrationCatalog.InitializeAsync(catalogPath);
        var executable = await CreateExecutableAsync(root, scenario);
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(executable)));
        await ScopedIntegrationCatalog.RegisterAsync(catalogPath, id, Kind, executable, hash,
            "fixture-account", "fixture-owner", "fixture-repository");
        if (enable) await ScopedIntegrationCatalog.SetEnabledAsync(catalogPath, id, true);
        return await CapabilityPlanner.CreateAsync(Kind, catalogPath);
    }

    private static async Task<string> CreateExecutableAsync(string root, string name)
    {
        var directory = CreatePrivateDirectory(Path.Combine(root, name));
        var path = Path.GetFullPath(Path.Combine(directory, OperatingSystem.IsWindows() ? "gh.exe" : "gh"));
        await File.WriteAllTextAsync(path, "inert planner fingerprint fixture\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
