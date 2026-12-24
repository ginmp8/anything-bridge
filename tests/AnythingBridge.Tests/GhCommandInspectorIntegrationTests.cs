using System.Diagnostics;
using System.Text;
using AnythingBridge;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class GhCommandInspectorIntegrationTests
{
    private const string FixtureVersion = "gh version 2.103.3 (fixture)";
    private const string OriginalGhBytes = "synthetic gh fixture; never launch it";
    private static readonly string[][] ExpectedArguments =
    [
        ["version"], ["help"], ["repo", "--help"], ["repo", "view", "--help"]
    ];

    private sealed record Scenario(string ExecutablePath, byte[] OriginalBytes, GhExecutableIdentity Identity);
    private sealed record InspectionRun(GhCommandReview Review, int StartCalls, bool[] StartInfoWasExact);

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        var root = ResolvePhysicalPath(CreatePrivateDirectory(Path.Combine(testRoot, "gh-command-inspector-fixtures")));
        var runtimePin = await ResolveRuntimeHostPinAsync();
        var assembly = typeof(GhCommandInspectorIntegrationTests).Assembly.Location;
        if (!Path.IsPathFullyQualified(assembly) || !File.Exists(assembly))
            throw new InvalidOperationException("The inspector test assembly is unavailable.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        check(await runtimePin.MatchesCurrentAsync(token), "the synthetic inspector runner is the pinned dotnet host");

        var positiveScenario = await CreateScenarioAsync(root, "positive", token);
        var positiveValidations = new List<int>();
        var positive = await InspectAsync(positiveScenario, runtimePin, assembly, positiveValidations.Add, token);
        var expectedPaths = new[] { "", "repo", "repo view" };
        check(positiveValidations.SequenceEqual([0, 1, 2, 3]) &&
              positive.StartCalls == 4 && positive.StartInfoWasExact.SequenceEqual([true, true, true, true]),
            "all four fixed gh commands pass exact path, argv, environment and pin checks");
        check(positive.Review.Failure is null && positive.Review.VersionOutput == FixtureVersion &&
              positive.Review.HelpText == LoadHelp("gh-root-help.txt") &&
              positive.Review.Inventory is { } inventory &&
              inventory.Select(item => item.Path).SequenceEqual(expectedPaths) &&
              positive.Review.Provenance is { } provenance &&
              provenance.ExecutablePath == positiveScenario.Identity.ExecutablePath &&
              provenance.ExecutableSha256 == positiveScenario.Identity.Sha256 &&
              positive.Review.ReviewOnly && !positive.Review.GrantsExecution,
            "the pinned inert fixture returns all captured review data with provenance but no execution authority");

        var changedScenario = await CreateScenarioAsync(root, "changed", token);
        var changedValidations = new List<int>();
        var changed = await InspectAsync(changedScenario, runtimePin, assembly, index =>
        {
            changedValidations.Add(index);
            if (index == 1)
                ReplaceSameLength(changedScenario);
        }, token);
        check(changedValidations.SequenceEqual([0, 1]) && changed.StartCalls == 1 &&
              changed.StartInfoWasExact.SequenceEqual([true]) &&
              HasFailureWithoutPartialReview(changed.Review, "executable_changed"),
            "same-path equal-length replacement after version denies the next start and discards partial review");

        var lateScenario = await CreateScenarioAsync(root, "late-changed", token);
        var lateValidations = new List<int>();
        var late = await InspectAsync(lateScenario, runtimePin, assembly, index =>
        {
            lateValidations.Add(index);
            if (index == 3)
                ReplaceSameLength(lateScenario);
        }, token);
        check(lateValidations.SequenceEqual([0, 1, 2, 3]) && late.StartCalls == 3 &&
              late.StartInfoWasExact.SequenceEqual([true, true, true]) &&
              HasFailureWithoutPartialReview(late.Review, "executable_changed"),
            "drift after repo help is checked before the final fixed command and discards all earlier captures");

        var deletedScenario = await CreateScenarioAsync(root, "deleted", token);
        var deletedValidations = new List<int>();
        var deleted = await InspectAsync(deletedScenario, runtimePin, assembly, index =>
        {
            deletedValidations.Add(index);
            if (index == 1)
                File.Delete(deletedScenario.ExecutablePath);
        }, token);
        check(deletedValidations.SequenceEqual([0, 1]) && deleted.StartCalls == 1 &&
              deleted.StartInfoWasExact.SequenceEqual([true]) &&
              HasFailureWithoutPartialReview(deleted.Review, "executable_unavailable"),
            "deletion after version blocks the next start and discards partial review");

        var cancelledScenario = await CreateScenarioAsync(root, "cancelled", token);
        using (var callerCancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var cancelledValidations = new List<int>();
            var cancelled = await InspectAsync(cancelledScenario, runtimePin, assembly, index =>
            {
                cancelledValidations.Add(index);
                if (index == 1)
                    callerCancellation.Cancel();
            }, callerCancellation.Token);
            check(cancelledValidations.SequenceEqual([0, 1]) && cancelled.StartCalls == 1 &&
                  cancelled.StartInfoWasExact.SequenceEqual([true]) &&
                  HasFailureWithoutPartialReview(cancelled.Review, "cancelled"),
                "caller cancellation after version denies the next start and discards partial review");
        }
        using (var cancelledBefore = new CancellationTokenSource())
        {
            cancelledBefore.Cancel();
            var validations = new List<int>();
            var cancelled = await InspectAsync(cancelledScenario, runtimePin, assembly, validations.Add, cancelledBefore.Token);
            check(validations.Count == 0 && cancelled.StartCalls == 0 &&
                  HasFailureWithoutPartialReview(cancelled.Review, "cancelled"),
                "a pre-cancelled inspector cannot begin any validation hook or subprocess");
        }
    }

    private static void ReplaceSameLength(Scenario scenario)
    {
        // Write a new inert file, preserving length and mtime, then replace
        // the pinned pathname. Do not rely on being able to write a read-only
        // executable in place on POSIX.
        var replacement = scenario.ExecutablePath + ".replacement";
        var lastWrite = File.GetLastWriteTimeUtc(scenario.ExecutablePath);
        File.WriteAllBytes(replacement, Enumerable.Repeat((byte)'x', scenario.OriginalBytes.Length).ToArray());
        SetExecutableMode(replacement);
        File.SetLastWriteTimeUtc(replacement, lastWrite);
        File.Move(replacement, scenario.ExecutablePath, overwrite: true);
    }

    private static void SetExecutableMode(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    private static async Task<InspectionRun> InspectAsync(Scenario scenario, DotnetSdkHostPin runtimePin,
        string assembly, Action<int>? beforeValidation, CancellationToken cancellationToken)
    {
        var startCalls = 0;
        var exactStarts = new List<bool>();
        bool StartInertFixture(Process process)
        {
            var invocation = startCalls++;
            var exact = invocation < ExpectedArguments.Length &&
                HasExactGhStartInfo(process.StartInfo, scenario.Identity, ExpectedArguments[invocation]);
            var pinned = runtimePin.MatchesCurrentAsync(cancellationToken).GetAwaiter().GetResult();
            exactStarts.Add(exact && pinned);
            if (!exact || !pinned)
                return false;
            // Verify the actual fixed production argv/env first, then replace
            // only this test start with the pinned .NET fixture assembly.
            var fixtureStart = DotnetSdkHostProbe.CreateStartInfo(runtimePin);
            fixtureStart.ArgumentList.Clear();
            fixtureStart.ArgumentList.Add(assembly);
            fixtureStart.ArgumentList.Add("--gh-command-inspector-output-fixture");
            fixtureStart.ArgumentList.Add(invocation switch
            {
                0 => "version", 1 => "root", 2 => "repo", 3 => "view",
                _ => throw new InvalidOperationException("Unexpected inspector invocation.")
            });
            process.StartInfo = fixtureStart;
            return process.Start();
        }
        var review = await GhCommandInspector.InspectAsync(scenario.Identity, StartInertFixture,
            beforeValidation, cancellationToken);
        return new(review, startCalls, exactStarts.ToArray());
    }

    private static bool HasExactGhStartInfo(ProcessStartInfo info, GhExecutableIdentity executable,
        IReadOnlyList<string> expectedArguments)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var expectedEnvironment = new Dictionary<string, string?>(comparer)
        {
            ["GH_PROMPT_DISABLED"] = "1", ["GH_NO_UPDATE_NOTIFIER"] = "1", ["NO_COLOR"] = "1"
        };
        if (OperatingSystem.IsWindows())
        {
            var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windowsDirectory))
                expectedEnvironment["SystemRoot"] = windowsDirectory;
        }
        return comparer.Equals(info.FileName, executable.ExecutablePath) &&
               comparer.Equals(info.WorkingDirectory, Path.GetTempPath()) &&
               !info.UseShellExecute && info.CreateNoWindow && !info.RedirectStandardInput &&
               info.RedirectStandardOutput && info.RedirectStandardError &&
               info.StandardOutputEncoding?.CodePage == Encoding.UTF8.CodePage &&
               info.StandardErrorEncoding?.CodePage == Encoding.UTF8.CodePage &&
               info.ArgumentList.SequenceEqual(expectedArguments, StringComparer.Ordinal) &&
               info.Environment.Count == expectedEnvironment.Count &&
               expectedEnvironment.All(pair => info.Environment.TryGetValue(pair.Key, out var value) &&
                   string.Equals(value, pair.Value, StringComparison.Ordinal));
    }

    private static bool HasFailureWithoutPartialReview(GhCommandReview review, string expectedFailure) =>
        review.Failure == expectedFailure && review.ReviewOnly && !review.GrantsExecution &&
        review.Provenance is null && review.VersionOutput is null && review.HelpText is null &&
        review.Inventory is null && review.Diagnostics.Count == 0;

    private static async Task<Scenario> CreateScenarioAsync(string root, string name, CancellationToken token)
    {
        var directory = ResolvePhysicalPath(CreatePrivateDirectory(Path.Combine(root, name)));
        var executablePath = Path.Combine(directory, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        var bytes = Encoding.UTF8.GetBytes(OriginalGhBytes);
        await File.WriteAllBytesAsync(executablePath, bytes, token);
        SetExecutableMode(executablePath);
        var identity = GhExecutableIdentity.TryCreate(await GhDiscovery.InspectAsync(executablePath, token)).Value
            ?? throw new InvalidOperationException("Could not pin the synthetic gh fixture.");
        return new(executablePath, bytes, identity);
    }

    private static string LoadHelp(string fileName)
    {
        var resourceName = $"AnythingBridge.Tests.GhHelp.2.103.3.{fileName}";
        using var stream = typeof(GhCommandInspectorIntegrationTests).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded GitHub CLI help fixture: {resourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static int RunOutputFixture(string kind)
    {
        var output = kind switch
        {
            "version" => FixtureVersion, "root" => LoadHelp("gh-root-help.txt"),
            "repo" => LoadHelp("gh-repo-help.txt"), "view" => LoadHelp("gh-repo-view-help.txt"), _ => null
        };
        if (output is null)
        {
            Console.Error.Write("unknown gh inspector fixture mode");
            return 2;
        }
        Console.Out.Write(output);
        return 0;
    }
}
