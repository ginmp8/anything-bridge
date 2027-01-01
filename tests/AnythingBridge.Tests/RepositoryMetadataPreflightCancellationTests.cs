using System.Text;
using System.Text.Json;
using AnythingBridge;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class RepositoryMetadataPreflightCancellationTests
{
    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        var scenario = ResolvePhysicalPath(CreatePrivateDirectory(Path.Combine(testRoot, "metadata-preflight-cancellation")));
        var registryDirectory = CreatePrivateDirectory(Path.Combine(scenario, "registry"));
        var profileDirectory = CreatePrivateDirectory(Path.Combine(scenario, "profile"));
        var executable = Path.Combine(scenario, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        await File.WriteAllBytesAsync(executable, Encoding.UTF8.GetBytes("synthetic gh fixture; never execute"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var inventory = await GhDiscovery.InspectAsync(executable)
            ?? throw new InvalidOperationException("Synthetic gh fixture could not be fingerprinted.");
        var identity = GhExecutableIdentity.TryCreate(inventory).Value
            ?? throw new InvalidOperationException("Synthetic gh fixture could not be pinned.");
        await Registry.SaveAsync(registryDirectory, inventory);
        await File.WriteAllTextAsync(Path.Combine(profileDirectory, "hosts.yml"),
            "github.com:\n  user: trusted-account\n  git_protocol: https\n");
        var missingRegistry = Path.Combine(scenario, "must-not-be-read-registry");
        var missingProfile = Path.Combine(scenario, "must-not-be-read-profile");
        check((await Registry.LoadAsync(registryDirectory)).Single() == inventory &&
              (await Registry.LoadAsync(missingRegistry)).Count == 0,
            "legacy registry load retains valid inventory and the empty missing-file fallback");

        // No real default registry, user profile, gh executable or network is touched.
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        var preBackend = new global::RecordingMetadataBackend();
        using var preOutput = new StringWriter();
        var preReadCalls = 0;
        var preExit = await BridgeCommand.RunRepositoryMetadataAsync(identity.Sha256, "trusted-account",
            "acme", "widgets", preOutput, missingRegistry, missingProfile, preBackend,
            _ => Interlocked.Increment(ref preReadCalls), preCancelled.Token);
        check(preExit == 1 && HasPreflightFailure(preOutput.ToString(), "cancelled") &&
              preReadCalls == 0 && preBackend.CallCount == 0,
            "pre-cancelled CLI preflight returns structured cancellation before registry/profile/backend access");

        var missingGh = Path.Combine(scenario, "missing", OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        var missingProfileIdentity = TrustedGhProfile.TryCreate("trusted-account", missingProfile).Value
            ?? throw new InvalidOperationException("Could not construct synthetic missing profile.");
        check(await IsCancelledAsync(() => Registry.LoadAsync(missingRegistry, preCancelled.Token), preCancelled.Token),
            "cancelled registry load does not fall back to an empty missing catalog");
        check(await IsCancelledAsync(() => GhDiscovery.InspectAsync(missingGh, preCancelled.Token), preCancelled.Token),
            "cancelled pinned inspection does not return a misleading missing identity");
        check(await IsCancelledAsync(() => missingProfileIdentity.IsActiveAccountAsync(preCancelled.Token), preCancelled.Token),
            "cancelled profile check does not return a misleading account mismatch");

        // A genuine bounded registry read occurs. Cancel at that deterministic
        // internal barrier, before deserialize, further hashing/profile reads
        // and metadata dispatch. The real request token must be propagated.
        using var afterRead = new CancellationTokenSource();
        var afterBackend = new global::RecordingMetadataBackend();
        using var afterOutput = new StringWriter();
        var barrierCalls = 0;
        var sawRequestToken = false;
        var afterExit = await BridgeCommand.RunRepositoryMetadataAsync(identity.Sha256, "trusted-account",
            "acme", "widgets", afterOutput, registryDirectory, missingProfile, afterBackend,
            token =>
            {
                Interlocked.Increment(ref barrierCalls);
                sawRequestToken = token == afterRead.Token && token.CanBeCanceled && !token.IsCancellationRequested;
                afterRead.Cancel();
            }, afterRead.Token);
        check(barrierCalls == 1 && sawRequestToken && afterRead.IsCancellationRequested,
            "real bounded registry-read barrier observes the same request cancellation token");
        check(afterExit == 1 && HasPreflightFailure(afterOutput.ToString(), "cancelled") &&
              afterBackend.CallCount == 0,
            "post-read cancellation is returned before any metadata dispatch or profile mismatch");

        // A non-cancelled wrong hash retains the pre-existing pin denial.
        var mismatchBackend = new global::RecordingMetadataBackend();
        using var mismatchOutput = new StringWriter();
        var mismatch = await BridgeCommand.RunRepositoryMetadataAsync(new string('0', 64), "trusted-account",
            "acme", "widgets", mismatchOutput, registryDirectory, profileDirectory, mismatchBackend,
            null, CancellationToken.None);
        check(mismatch == 1 && HasPreflightFailure(mismatchOutput.ToString(), "executable_pin_mismatch") &&
              mismatchBackend.CallCount == 0,
            "the incorrect hash remains denied without dispatch");
        var profileBackend = new global::RecordingMetadataBackend();
        using var profileOutput = new StringWriter();
        var profileMismatch = await BridgeCommand.RunRepositoryMetadataAsync(identity.Sha256, "wrong-account",
            "acme", "widgets", profileOutput, registryDirectory, profileDirectory, profileBackend,
            null, CancellationToken.None);
        check(profileMismatch == 1 && HasPreflightFailure(profileOutput.ToString(), "credential_profile_mismatch") &&
              profileBackend.CallCount == 0,
            "a mismatched synthetic account remains denied without dispatch");

        // Positive control: exact configured scope using real preflight and the
        // known no-process recording backend, not an authenticated gh call.
        var positiveBackend = new global::RecordingMetadataBackend();
        using var positiveOutput = new StringWriter();
        var positive = await BridgeCommand.RunRepositoryMetadataAsync(identity.Sha256, "trusted-account",
            "acme", "widgets", positiveOutput, registryDirectory, profileDirectory, positiveBackend,
            null, CancellationToken.None);
        using var response = JsonDocument.Parse(positiveOutput.ToString());
        check(positive == 0 && positiveBackend.CallCount == 1 &&
              positiveBackend.LastRepository?.FullName == "acme/widgets" &&
              response.RootElement.GetProperty("failure").ValueKind == JsonValueKind.Null &&
              positiveOutput.ToString().Contains("https://github.com/acme/widgets", StringComparison.Ordinal),
            "uncancelled exact-scope preflight reaches only the synthetic recording backend once");
    }

    private static async Task<bool> IsCancelledAsync(Func<Task> work, CancellationToken token)
    {
        try { await work(); }
        catch (OperationCanceledException ex) when (token.IsCancellationRequested && ex.CancellationToken == token)
        {
            return true;
        }
        return false;
    }

    private static bool HasPreflightFailure(string output, string expected)
    {
        using var response = JsonDocument.Parse(output);
        var value = response.RootElement;
        return value.ValueKind == JsonValueKind.Object &&
               value.GetProperty("failure").GetString() == expected &&
               value.GetProperty("result").ValueKind == JsonValueKind.Null &&
               value.GetProperty("account").ValueKind == JsonValueKind.Null &&
               value.GetProperty("executableSha256").ValueKind == JsonValueKind.Null &&
               value.GetProperty("repository").GetString() == "acme/widgets";
    }
}
