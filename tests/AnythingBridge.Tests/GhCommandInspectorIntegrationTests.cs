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
        ["version"], ["help"], ["repo", "--help"], ["repo", "view", "--help"],
        ["alpha", "--help"], ["repo", "nested", "--help"],
        ["repo", "nested", "show", "--help"]
    ];

    private sealed record Scenario(string ExecutablePath, byte[] OriginalBytes, GhExecutableIdentity Identity);
    private sealed record InspectionRun(GhCommandReview Review, int StartCalls, bool[] StartInfoWasExact,
        string[] InspectionDirectories);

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
        var expectedPaths = new[] { "", "repo", "repo view", "alpha", "repo nested", "repo nested show" };
        check(positiveValidations.SequenceEqual([0, 1, 2, 3, 4, 5, 6]) &&
              positive.StartCalls == 7 && positive.StartInfoWasExact.All(exact => exact) &&
              positive.StartInfoWasExact.Length == 7 && positive.InspectionDirectories.Distinct().Count() == 1 &&
              positive.InspectionDirectories.All(directory => !Directory.Exists(directory)),
            "bounded nested help prioritizes existing repo view and passes exact path, argv, environment and pin checks");
        check(positive.Review.Failure is null && positive.Review.SchemaVersion == 3 &&
              positive.Review.VersionOutput == FixtureVersion &&
              positive.Review.HelpText == LoadTreeHelp("gh-root-help.txt") &&
              positive.Review.Inventory is { } inventory &&
              inventory.Select(item => item.Path).SequenceEqual(expectedPaths) &&
              inventory.Single(item => item.Path == "repo view").Arguments.Single() ==
                  new GhHelpArgument("repository", true) &&
              inventory.Single(item => item.Path == "repo view").Flags.Any(flag =>
                  flag.Name == "--branch" && flag.ValueType == "string" && flag.Description == "Branch name") &&
              inventory.Single(item => item.Path == "repo view").Flags.Any(flag =>
                  flag.Name == "--web" && flag.ValueType == "boolean") &&
              positive.Review.Provenance is { } provenance &&
              provenance.ExecutablePath == positiveScenario.Identity.ExecutablePath &&
              provenance.ExecutableSha256 == positiveScenario.Identity.Sha256 &&
              positive.Review.Diagnostics.Any(issue => issue.Code == "help_aliases_not_expanded") &&
              positive.Review.Diagnostics.Any(issue => issue.Code == "help_plugin_commands_not_expanded") &&
              positive.Review.Diagnostics.All(issue => issue.Code != "help_child_help_not_captured") &&
              !inventory.Any(item => item.Path.StartsWith("x", StringComparison.Ordinal) ||
                  item.Path.StartsWith("outside", StringComparison.Ordinal)) &&
              positive.Review.ReviewOnly && !positive.Review.GrantsExecution,
            "the bounded tree captures typed nested help, reviews aliases/extensions, and grants no execution authority");

        var selected = await InspectSelectedRootAsync(positiveScenario, runtimePin, assembly, "repo", token);
        check(selected.Review.Review.Failure is null && selected.Review.Review.Inventory?.Select(item => item.Path)
                  .SequenceEqual(["repo", "repo view", "repo nested", "repo nested show"]) == true &&
              selected.Review.Scope == "selected-root-subtree" && selected.Review.SelectedRoot == "repo" &&
              selected.Review.Review.ReviewOnly && !selected.Review.Review.GrantsExecution &&
              ArgumentsEqual(selected.Arguments, [["version"], ["help"], ["repo", "--help"],
                  ["repo", "view", "--help"], ["repo", "nested", "--help"], ["repo", "nested", "show", "--help"]]) &&
              selected.Directories.Distinct().Count() == 1 && selected.Directories.All(path => !Directory.Exists(path)),
            "selected root inspects only its subtree with provenance and isolated cleanup");
        var deniedRoot = await InspectSelectedRootAsync(positiveScenario, runtimePin, assembly, "outside", token);
        check(deniedRoot.Review.Review.Failure == "root_not_recognized" &&
              ArgumentsEqual(deniedRoot.Arguments, [["version"], ["help"]]),
            "unsupported root stops before requested child help");
        var aliasRoot = await InspectSelectedRootAsync(positiveScenario, runtimePin, assembly, "x", token);
        check(aliasRoot.Review.Review.Failure == "root_not_recognized" &&
              ArgumentsEqual(aliasRoot.Arguments, [["version"], ["help"]]),
            "alias root stops before requested child help");
        var invalidRoot = await InspectSelectedRootAsync(positiveScenario, runtimePin, assembly, "repo/view", token);
        check(invalidRoot.Review.Review.Failure == "root_invalid" && invalidRoot.Arguments.Length == 0,
            "invalid root token starts no process");
        var cappedRoot = await InspectSelectedRootAsync(positiveScenario, runtimePin, assembly, "repo", token, wide: true);
        check(cappedRoot.Review.Review.Failure is null && cappedRoot.Review.Review.Inventory?.Count == GhCommandInspector.MaximumInventoryEntries &&
              cappedRoot.Review.Review.Diagnostics.Any(issue => issue.Code == "help_inventory_truncated") &&
              cappedRoot.Arguments.Length == 2 + GhCommandInspector.MaximumInventoryEntries &&
              cappedRoot.Directories.Distinct().Count() == 1 && cappedRoot.Directories.All(path => !Directory.Exists(path)),
            "selected subtree enforces entry cap and cleans isolated config after truncation");

        var depthScenario = await CreateScenarioAsync(root, "depth-limit", token);
        var depth = await InspectDepthLimitAsync(depthScenario, runtimePin, assembly, token);
        check(depth.Review.Failure is null && depth.StartCalls == 2 + GhCommandInspector.MaximumCommandDepth &&
              depth.StartInfoWasExact.All(exact => exact) && depth.Review.Inventory is { } depthInventory &&
              depthInventory.Count == 1 + GhCommandInspector.MaximumCommandDepth &&
              depthInventory[^1].Path.Split(' ').Length == GhCommandInspector.MaximumCommandDepth &&
              depthInventory[^1].NeedsReview &&
              depth.Review.Diagnostics.Any(issue => issue.Code == "help_depth_limit") &&
              depth.Review.ReviewOnly && !depth.Review.GrantsExecution,
            "nested help stops at the depth limit and reports omitted descendants for review");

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
              changed.InspectionDirectories.Distinct().Count() == 1 &&
              changed.InspectionDirectories.All(directory => !Directory.Exists(directory)) &&
              HasFailureWithoutPartialReview(changed.Review, "executable_changed"),
            "same-path equal-length replacement after version denies root help and discards partial review");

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
              deleted.InspectionDirectories.Distinct().Count() == 1 &&
              deleted.InspectionDirectories.All(directory => !Directory.Exists(directory)) &&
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
                  cancelled.InspectionDirectories.Distinct().Count() == 1 &&
                  cancelled.InspectionDirectories.All(directory => !Directory.Exists(directory)) &&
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

    private sealed record SelectedRootRun(GhCommandTreeReview Review, string[][] Arguments, string[] Directories);

    private static bool ArgumentsEqual(string[][] actual, string[][] expected) =>
        actual.Length == expected.Length && actual.Zip(expected).All(pair =>
            pair.First.SequenceEqual(pair.Second, StringComparer.Ordinal));

    private static async Task<SelectedRootRun> InspectSelectedRootAsync(Scenario scenario, DotnetSdkHostPin runtimePin,
        string assembly, string root, CancellationToken cancellationToken, bool wide = false)
    {
        var arguments = new List<string[]>();
        var directories = new List<string>();
        bool StartFixture(Process process)
        {
            var argv = process.StartInfo.ArgumentList.ToArray();
            arguments.Add(argv);
            directories.Add(process.StartInfo.WorkingDirectory);
            if (!HasExactGhStartInfo(process.StartInfo, scenario.Identity, argv) ||
                !runtimePin.MatchesCurrentAsync(cancellationToken).GetAwaiter().GetResult()) return false;
            var child = DotnetSdkHostProbe.CreateStartInfo(runtimePin);
            child.ArgumentList.Clear();
            child.ArgumentList.Add(assembly);
            child.ArgumentList.Add("--gh-command-inspector-output-fixture");
            if (argv.SequenceEqual(["version"])) child.ArgumentList.Add("version");
            else if (argv.SequenceEqual(["help"])) child.ArgumentList.Add("root");
            else if (argv.SequenceEqual([root, "--help"])) child.ArgumentList.Add(wide ? "wide-selected" : "repo");
            else { child.ArgumentList.Add("root-child"); child.ArgumentList.Add(string.Join(' ', argv[..^1])); }
            process.StartInfo = child;
            return process.Start();
        }
        var review = await GhCommandInspector.InspectRootAsync(scenario.Identity, root, StartFixture, null, cancellationToken);
        return new(review, arguments.ToArray(), directories.ToArray());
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
        var inspectionDirectories = new List<string>();
        bool StartInertFixture(Process process)
        {
            var invocation = startCalls++;
            inspectionDirectories.Add(process.StartInfo.WorkingDirectory);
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
                0 => "version", 1 => "root", 2 => "repo", 3 => "repo-view",
                4 => "alpha", 5 => "repo-nested", 6 => "repo-nested-show",
                _ => throw new InvalidOperationException("Unexpected inspector invocation.")
            });
            process.StartInfo = fixtureStart;
            return process.Start();
        }
        var review = await GhCommandInspector.InspectAsync(scenario.Identity, StartInertFixture,
            beforeValidation, cancellationToken);
        return new(review, startCalls, exactStarts.ToArray(), inspectionDirectories.ToArray());
    }

    private static async Task<InspectionRun> InspectDepthLimitAsync(Scenario scenario, DotnetSdkHostPin runtimePin,
        string assembly, CancellationToken cancellationToken)
    {
        var startCalls = 0;
        var exactStarts = new List<bool>();
        var inspectionDirectories = new List<string>();
        bool StartInertFixture(Process process)
        {
            var invocation = startCalls++;
            inspectionDirectories.Add(process.StartInfo.WorkingDirectory);
            var arguments = process.StartInfo.ArgumentList.ToArray();
            var valid = invocation switch
            {
                0 => arguments.SequenceEqual(["version"]),
                1 => arguments.SequenceEqual(["help"]),
                _ => arguments.Length >= 2 && arguments[^1] == "--help" &&
                     arguments[..^1].All(GhHelpInventory.IsCommandName) &&
                     arguments[..^1].Length == invocation - 1
            };
            valid &= HasExactGhStartInfo(process.StartInfo, scenario.Identity, arguments) &&
                     runtimePin.MatchesCurrentAsync(cancellationToken).GetAwaiter().GetResult();
            exactStarts.Add(valid);
            if (!valid)
                return false;

            var fixtureStart = DotnetSdkHostProbe.CreateStartInfo(runtimePin);
            fixtureStart.ArgumentList.Clear();
            fixtureStart.ArgumentList.Add(assembly);
            fixtureStart.ArgumentList.Add("--gh-command-inspector-output-fixture");
            if (invocation == 0)
                fixtureStart.ArgumentList.Add("version");
            else if (invocation == 1)
                fixtureStart.ArgumentList.Add("depth-root");
            else
            {
                fixtureStart.ArgumentList.Add("depth-child");
                fixtureStart.ArgumentList.Add(string.Join(' ', arguments[..^1]));
            }
            process.StartInfo = fixtureStart;
            return process.Start();
        }

        var validations = 0;
        var review = await GhCommandInspector.InspectAsync(scenario.Identity, StartInertFixture,
            _ => validations++, cancellationToken);
        return new(review, startCalls, exactStarts.ToArray(), inspectionDirectories.ToArray());
    }

    private static bool HasExactGhStartInfo(ProcessStartInfo info, GhExecutableIdentity executable,
        IReadOnlyList<string> expectedArguments)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var directory = info.WorkingDirectory;
        var expectedEnvironment = new Dictionary<string, string?>(comparer)
        {
            ["GH_PROMPT_DISABLED"] = "1", ["GH_NO_UPDATE_NOTIFIER"] = "1", ["NO_COLOR"] = "1",
            ["GH_CONFIG_DIR"] = Path.Combine(directory, "gh-config"), ["HOME"] = directory,
            ["XDG_CONFIG_HOME"] = Path.Combine(directory, "xdg-config")
        };
        if (OperatingSystem.IsWindows())
        {
            expectedEnvironment["USERPROFILE"] = directory;
            expectedEnvironment["APPDATA"] = Path.Combine(directory, "appdata");
            expectedEnvironment["LOCALAPPDATA"] = Path.Combine(directory, "localappdata");
            var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windowsDirectory))
                expectedEnvironment["SystemRoot"] = windowsDirectory;
        }
        return comparer.Equals(info.FileName, executable.ExecutablePath) &&
               Path.GetFullPath(directory) == directory &&
               Path.GetDirectoryName(directory) == Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) &&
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

    private static string LoadTreeHelp(string fileName)
    {
        var resourceName = $"AnythingBridge.Tests.GhHelp.command-tree.{fileName}";
        using var stream = typeof(GhCommandInspectorIntegrationTests).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing GitHub CLI command-tree fixture: {resourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static int RunOutputFixture(string kind, params string[] values)
    {
        var output = kind switch
        {
            "version" => FixtureVersion,
            "root" => LoadTreeHelp("gh-root-help.txt"),
            "alpha" => LoadTreeHelp("gh-alpha-help.txt"),
            "repo" => LoadTreeHelp("gh-repo-help.txt"),
            "repo-nested" => LoadTreeHelp("gh-repo-nested-help.txt"),
            "repo-view" => LoadTreeHelp("gh-repo-view-help.txt"),
            "repo-nested-show" => LoadTreeHelp("gh-repo-nested-show-help.txt"),
            "root-child" when values.Length == 1 && values[0] == "repo view" => LoadTreeHelp("gh-repo-view-help.txt"),
            "root-child" when values.Length == 1 && values[0] == "repo nested" => LoadTreeHelp("gh-repo-nested-help.txt"),
            "root-child" when values.Length == 1 && values[0] == "repo nested show" => LoadTreeHelp("gh-repo-nested-show-help.txt"),
            "root-child" when values.Length == 1 => $"USAGE\n  gh {values[0]}\n",
            "wide-selected" => "USAGE\n  gh repo <command> [flags]\n\nCORE COMMANDS\n" +
                string.Concat(Enumerable.Range(0, 140).Select(index => $"  c{index:D3}: Synthetic capped child\n")),
            "depth-root" => "USAGE\n  gh <command> [flags]\n\nCORE COMMANDS\n  next: Nested test command\n",
            "depth-child" when values.Length == 1 =>
                $"USAGE\n  gh {values[0]} <command> [flags]\n\nAVAILABLE COMMANDS\n  next: Nested test command\n",
            _ => null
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
