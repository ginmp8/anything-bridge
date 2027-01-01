using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AnythingBridge;
using static AnythingBridge.Tests.GhHttpBackendTests;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class PreStartDispatchAdversarialTests
{
    private const string ClientId = "prestart-fixture-client";
    private const string Account = "fixture-account";
    private const string HostsYaml = "github.com:\n  user: fixture-account\n";

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;

        var control = await CreateScenarioAsync(testRoot, token);
        check(await control.Profile.IsActiveAccountAsync(token) &&
              await File.ReadAllTextAsync(control.HostsPath, token) == HostsYaml,
            "pre-start fixture uses only synthetic local hosts.yml");
        var positive = await DispatchAsync(control, token);
        check(positive.Result.Failure?.Code == RepositoryMetadataFailureCode.CommandFailed &&
              positive.Result.Authorization.Allowed &&
              positive.Result.Authorization.Reason == RepositoryMetadataAuthorizationReason.Authorized &&
              positive.Result.Authorization.Grant == control.Grant &&
              positive.FinalValidationCalls == 1 && positive.BeforeDispatchCalls == 1 &&
              positive.StarterCalls == 1 && positive.InvalidStarterCalls == 0,
            "unchanged executable and grant reach the exact no-start control once");

        var changed = await CreateScenarioAsync(testRoot, token);
        var replacementBytes = Encoding.ASCII.GetBytes("inert synthetic gh fixture: build 02\n");
        check(replacementBytes.Length == changed.OriginalBytes.Length,
            "same-path executable drift fixture preserves file length");
        var changedDispatch = await DispatchAsync(changed, token, beforeFinalValidation: () =>
        {
            // Replace with different bytes of equal length after the first
            // scan, preserving mtime. The final hash, not size or mtime, must
            // catch the observed identity drift.
            var temporary = changed.ExecutablePath + ".replacement";
            var lastWrite = File.GetLastWriteTimeUtc(changed.ExecutablePath);
            File.WriteAllBytes(temporary, replacementBytes);
            SetExecutableMode(temporary);
            File.SetLastWriteTimeUtc(temporary, lastWrite);
            File.Move(temporary, changed.ExecutablePath, overwrite: true);
        });
        check(StoppedAtFinalValidation(changedDispatch, RepositoryMetadataFailureCode.ExecutableChanged),
            "same-path, equal-length executable replacement after initial scan cannot reach the starter");

        var missing = await CreateScenarioAsync(testRoot, token);
        var missingDispatch = await DispatchAsync(missing, token,
            beforeFinalValidation: () => File.Delete(missing.ExecutablePath));
        check(StoppedAtFinalValidation(missingDispatch, RepositoryMetadataFailureCode.ExecutableUnavailable),
            "executable removal after initial inspection is unavailable before start");

        if (!OperatingSystem.IsWindows())
        {
            var linked = await CreateScenarioAsync(testRoot, token);
            var targetDirectory = CreatePrivateDirectory(Path.Combine(Path.GetDirectoryName(linked.ExecutablePath)!, "other"));
            var differentTarget = Path.Combine(targetDirectory, Path.GetFileName(linked.ExecutablePath));
            await File.WriteAllBytesAsync(differentTarget, linked.OriginalBytes, token);
            SetExecutableMode(differentTarget);
            var linkProbe = linked.ExecutablePath + ".link";
            var canLink = false;
            try
            {
                File.CreateSymbolicLink(linkProbe, differentTarget);
                canLink = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                Console.WriteLine("Pre-start symlink fixture skipped on host without test-link support.");
            }
            if (canLink)
            {
                var linkDispatch = await DispatchAsync(linked, token, beforeFinalValidation: () =>
                {
                    File.Delete(linked.ExecutablePath);
                    File.Move(linkProbe, linked.ExecutablePath);
                });
                check(StoppedAtFinalValidation(linkDispatch, RepositoryMetadataFailureCode.ExecutableChanged),
                    "replacement by a symlink to identical bytes at a different resolved path fails the identity pin");
            }
        }

        var profile = await CreateScenarioAsync(testRoot, token);
        var profileDispatch = await DispatchAsync(profile, token,
            beforeFinalValidation: () => File.WriteAllText(profile.HostsPath,
                "github.com:\n  user: different-account\n", new UTF8Encoding(false)));
        check(StoppedAtFinalValidation(profileDispatch, RepositoryMetadataFailureCode.CredentialProfileMismatch),
            "synthetic active-account drift after initial scan is rejected before start");

        var revoked = await CreateScenarioAsync(testRoot, token);
        var revokeDispatch = await DispatchAsync(revoked, token, beforeDispatch: _ =>
        {
            if (!revoked.Policy.Revoke(revoked.Grant))
                throw new InvalidOperationException("Could not revoke the exact fixture grant.");
        });
        check(revokeDispatch.Result.Failure?.Code == RepositoryMetadataFailureCode.Unauthorized &&
              !revokeDispatch.Result.Authorization.Allowed &&
              revokeDispatch.Result.Authorization.Reason == RepositoryMetadataAuthorizationReason.GrantRevoked &&
              revokeDispatch.FinalValidationCalls == 1 && revokeDispatch.BeforeDispatchCalls == 1 &&
              revokeDispatch.StarterCalls == 0,
            "revoking the real grant after final fingerprint prevents the policy-locked start");

        var cancelled = await CreateScenarioAsync(testRoot, token);
        using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var cancelDispatch = await DispatchAsync(cancelled, cancellation.Token,
                beforeDispatch: _ => cancellation.Cancel());
            check(cancelDispatch.Result.Failure?.Code == RepositoryMetadataFailureCode.Cancelled &&
                  cancelDispatch.FinalValidationCalls == 1 && cancelDispatch.BeforeDispatchCalls == 1 &&
                  cancelDispatch.StarterCalls == 0 && cancellation.IsCancellationRequested,
                "caller cancellation after final inspection returns Cancelled and prevents dispatch");
        }

        var expired = await CreateScenarioAsync(testRoot, token);
        var timer = Stopwatch.StartNew();
        var expireDispatch = await DispatchAsync(expired, token, beforeDispatch: validationToken =>
        {
            // Wait for the real linked final-validation budget itself, not a
            // fixed sleep or a mocked timer. The outer test deadline is longer.
            if (!validationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(15)))
                throw new InvalidOperationException("The final validation budget did not expire.");
        });
        check(expireDispatch.Result.Failure?.Code == RepositoryMetadataFailureCode.TimedOut &&
              expireDispatch.FinalValidationCalls == 1 && expireDispatch.BeforeDispatchCalls == 1 &&
              expireDispatch.StarterCalls == 0 && !token.IsCancellationRequested &&
              timer.Elapsed >= TimeSpan.FromSeconds(9) && timer.Elapsed < TimeSpan.FromSeconds(20),
            "expired final-validation budget returns TimedOut without starting a process");
    }

    private static bool StoppedAtFinalValidation(DispatchObservation result, RepositoryMetadataFailureCode code) =>
        result.Result.Failure?.Code == code && result.Result.Authorization.Allowed &&
        result.FinalValidationCalls == 1 && result.BeforeDispatchCalls == 0 && result.StarterCalls == 0;

    private static void SetExecutableMode(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task<Scenario> CreateScenarioAsync(string testRoot, CancellationToken token)
    {
        var fixtureRoot = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "gh-prestart-" + Guid.NewGuid().ToString("N"))));
        var profileDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "gh-config"));
        var hostsPath = Path.Combine(profileDirectory, "hosts.yml");
        await File.WriteAllTextAsync(hostsPath, HostsYaml, new UTF8Encoding(false), token);
        var profile = TrustedGhProfile.TryCreate(Account, profileDirectory).Value
            ?? throw new InvalidOperationException("Could not construct the synthetic GitHub profile.");
        var ghDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "inert-gh"));
        var executablePath = Path.Combine(ghDirectory, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        var originalBytes = Encoding.ASCII.GetBytes("inert synthetic gh fixture: build 01\n");
        await File.WriteAllBytesAsync(executablePath, originalBytes, token);
        SetExecutableMode(executablePath);
        var integration = await GhDiscovery.InspectAsync(executablePath, token)
            ?? throw new InvalidOperationException("Could not inventory the inert gh fixture.");
        var executable = GhExecutableIdentity.TryCreate(integration).Value
            ?? throw new InvalidOperationException("Could not pin the inert gh fixture.");
        if (!string.Equals(executable.Sha256, Convert.ToHexString(SHA256.HashData(originalBytes)),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The fixture's inventory hash differs from its known bytes.");
        var client = ClientIdentity.TryCreate(ClientId).Value
            ?? throw new InvalidOperationException("Could not construct the fixture client.");
        var repository = GitHubRepositoryScope.TryCreate("acme", "widgets").Value
            ?? throw new InvalidOperationException("Could not construct the fixture repository.");
        var policy = new RepositoryMetadataPolicy();
        var grant = policy.GrantRepositoryMetadata(client, repository, executable);
        return new Scenario(hostsPath, executablePath, originalBytes, profile, executable, policy, grant);
    }

    private static async Task<DispatchObservation> DispatchAsync(Scenario scenario, CancellationToken token,
        Action? beforeFinalValidation = null, Action<CancellationToken>? beforeDispatch = null)
    {
        var starterCalls = 0;
        var invalidStarterCalls = 0;
        var finalValidationCalls = 0;
        var beforeDispatchCalls = 0;
        bool StartNever(Process process)
        {
            Interlocked.Increment(ref starterCalls);
            // The existing test seam sees production's fixed invocation but
            // deliberately never invokes the actual Process.Start.
            if (!HasExactGhStartInfo(process.StartInfo, scenario.Executable, scenario.Profile))
                Interlocked.Increment(ref invalidStarterCalls);
            return false;
        }

        var backend = new GhRepositoryMetadataBackend(scenario.Profile, StartNever,
            () => { Interlocked.Increment(ref finalValidationCalls); beforeFinalValidation?.Invoke(); },
            validationToken => { Interlocked.Increment(ref beforeDispatchCalls); beforeDispatch?.Invoke(validationToken); });
        var dispatcher = new RepositoryMetadataDispatcher(scenario.Policy, scenario.Executable, backend);
        var result = await dispatcher.DispatchAsync(ClientId, "acme", "widgets", token);
        return new DispatchObservation(result, starterCalls, invalidStarterCalls, finalValidationCalls, beforeDispatchCalls);
    }

    private sealed record Scenario(string HostsPath, string ExecutablePath, byte[] OriginalBytes,
        TrustedGhProfile Profile, GhExecutableIdentity Executable,
        RepositoryMetadataPolicy Policy, RepositoryMetadataGrantHandle Grant);
    private sealed record DispatchObservation(RepositoryMetadataResult Result, int StarterCalls,
        int InvalidStarterCalls, int FinalValidationCalls, int BeforeDispatchCalls);
}
