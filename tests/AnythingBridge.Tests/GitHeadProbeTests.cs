using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnythingBridge;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AnythingBridge.Tests;

internal static class GitHeadProbeTests
{
    private sealed class FixtureRunner(Func<string, CancellationToken, Task<GitHeadProcessCapture>> run)
        : IGitHeadProcessRunner
    {
        internal int Calls { get; private set; }

        public async Task<GitHeadProcessCapture> RunAsync(
            GitExecutablePin pin,
            string repositoryRoot,
            GitProbeOperation operation,
            CancellationToken cancellationToken)
        {
            Calls++;
            return await run(repositoryRoot, cancellationToken);
        }
    }

    internal static bool WindowsPrerequisitesPresent(bool isWindows, string? gitHost, string? dotnetHost) =>
        isWindows && gitHost is not null && File.Exists(gitHost) && dotnetHost is not null && File.Exists(dotnetHost);

    internal static void RequireWindowsHosts(bool isWindows, string? gitHost, string? dotnetHost)
    {
        if (!WindowsPrerequisitesPresent(isWindows, gitHost, dotnetHost))
            throw new InvalidOperationException(
                "Focused Git HEAD evidence requires standard Git for Windows and the standard Windows .NET host.");
    }

    internal static async Task RunAsync(Action<bool, string> check, bool requireWindowsHosts = false)
    {
        var isWindows = OperatingSystem.IsWindows();
        var executable = GitExecutablePin.DefaultWindowsHost();
        var dotnet = DotnetSdkHostPin.DefaultWindowsHost();
        if (requireWindowsHosts)
            RequireWindowsHosts(isWindows, executable, dotnet);

        VerifyStagedChangesExitCodes(check);
        VerifyRecentFirstParentCommitCapture(check);
        VerifyRecentFirstParentMetadataCapture(check);
        await VerifyInertMetadataReadAsync(check);
        if (!isWindows)
        {
            Console.WriteLine("Real Windows Git HEAD probe skipped: standard Git for Windows is required.");
            return;
        }

        if (executable is null || !File.Exists(executable))
        {
            Console.WriteLine("Real Windows Git HEAD probe skipped: standard Git for Windows is unavailable.");
            return;
        }

        check(RejectsMissingHosts(true, null, dotnet),
            "focused Windows gate rejects a missing standard Git host");
        check(RejectsMissingHosts(true, executable, null),
            "focused Windows gate rejects a missing standard .NET host");

        await using var executableStream = File.OpenRead(executable);
        var executableHash = Convert.ToHexString(await SHA256.HashDataAsync(executableStream)).ToLowerInvariant();
        var pin = await GitExecutablePin.TryCreateDefaultWindowsAsync(executableHash);
        check(pin is not null, "standard Program Files Git host accepts its SHA-256 pin");
        check(await GitExecutablePin.TryCreateDefaultWindowsAsync(new string('0', 64)) is null,
            "wrong Git host pin is rejected");
        if (pin is null)
            return;

        var fixtureRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-git-head-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        var alias = Path.Combine(fixtureRoot, "repository-link");
        try
        {
            var repository = Path.Combine(fixtureRoot, "repository");
            Directory.CreateDirectory(repository);
            var init = await RunFixtureGitAsync(pin, fixtureRoot,
                ["init", "--quiet", "--initial-branch=main", repository]);
            check(init.ExitCode == 0, "synthetic repository initializes with fixed local Git");
            if (init.ExitCode != 0)
                return;

            const string trackedFile = "tracked.txt";
            await File.WriteAllTextAsync(Path.Combine(repository, trackedFile), "Original fixture content.\n");
            var initialStage = await RunFixtureGitAsync(pin, repository, ["-C", repository, "add", "--", trackedFile]);
            check(initialStage.ExitCode == 0, "synthetic repository stages the tracked fixture file");
            if (initialStage.ExitCode != 0)
                return;

            var commit = await RunFixtureGitAsync(pin, repository,
                ["-C", repository, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                    "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "fixture"]);
            check(commit.ExitCode == 0, "synthetic repository receives one harmless fixture commit");
            if (commit.ExitCode != 0)
                return;

            var expectedHistoryIds = new List<string>();
            var firstHistoryHead = await RunFixtureGitAsync(pin, repository,
                ["-C", repository, "--no-pager", "--no-optional-locks", "rev-parse", "--verify", "HEAD^{commit}"]);
            check(firstHistoryHead.ExitCode == 0 && IsObjectId(firstHistoryHead.StandardOutput.Trim()),
                "first synthetic commit records its expected object ID immediately after creation");
            if (firstHistoryHead.ExitCode != 0 || !IsObjectId(firstHistoryHead.StandardOutput.Trim()))
                return;
            expectedHistoryIds.Add(firstHistoryHead.StandardOutput.Trim().ToLowerInvariant());

            for (var commitIndex = 2; commitIndex <= 7; commitIndex++)
            {
                await File.WriteAllTextAsync(Path.Combine(repository, trackedFile),
                    $"Synthetic first-parent commit {commitIndex}.\n");
                var historyStage = await RunFixtureGitAsync(pin, repository,
                    ["-C", repository, "add", "--", trackedFile]);
                check(historyStage.ExitCode == 0, $"synthetic history commit {commitIndex} stages its fixture file");
                if (historyStage.ExitCode != 0)
                    return;

                var historyCommit = await RunFixtureGitAsync(pin, repository,
                    ["-C", repository, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                        "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", $"synthetic-{commitIndex}"]);
                check(historyCommit.ExitCode == 0, $"synthetic history commit {commitIndex} is created");
                if (historyCommit.ExitCode != 0)
                    return;

                var recordedHead = await RunFixtureGitAsync(pin, repository,
                    ["-C", repository, "--no-pager", "--no-optional-locks", "rev-parse", "--verify", "HEAD^{commit}"]);
                check(recordedHead.ExitCode == 0 && IsObjectId(recordedHead.StandardOutput.Trim()),
                    $"synthetic history commit {commitIndex} records its expected ID immediately after creation");
                if (recordedHead.ExitCode != 0 || !IsObjectId(recordedHead.StandardOutput.Trim()))
                    return;
                expectedHistoryIds.Add(recordedHead.StandardOutput.Trim().ToLowerInvariant());
            }

            var expectedRecentIds = expectedHistoryIds.AsEnumerable().Reverse()
                .Take(GitHeadProbe.MaximumRecentFirstParentCommitIds).ToArray();

            var otherRepository = Path.Combine(fixtureRoot, "other-repository");
            Directory.CreateDirectory(otherRepository);
            var otherInit = await RunFixtureGitAsync(pin, fixtureRoot,
                ["init", "--quiet", "--initial-branch=main", otherRepository]);
            check(otherInit.ExitCode == 0, "second synthetic repository initializes for caller-argument denial");
            if (otherInit.ExitCode != 0)
                return;
            var otherCommit = await RunFixtureGitAsync(pin, otherRepository,
                ["-C", otherRepository, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                    "-c", "commit.gpgsign=false", "commit", "--allow-empty", "--quiet", "-m", "other-fixture"]);
            check(otherCommit.ExitCode == 0, "second synthetic repository has an existing HEAD");
            if (otherCommit.ExitCode != 0)
                return;

            check(GitRepositoryRoot.TryValidate(repository, out var canonicalRepository),
                "canonical normal local repository root is accepted");
            check(!GitRepositoryRoot.TryValidate(repository + "\\.", out _),
                "noncanonical repository path is rejected");
            if (!GitRepositoryRoot.TryValidate(repository, out canonicalRepository))
                return;

            var expected = await RunFixtureGitAsync(pin, repository,
                ["-C", repository, "--no-pager", "--no-optional-locks", "rev-parse", "--verify", "HEAD^{commit}"]);
            check(expected.ExitCode == 0 && IsObjectId(expected.StandardOutput.Trim()),
                "fixed read-only rev-parse fixture command returns one commit object ID");
            if (expected.ExitCode != 0 || !IsObjectId(expected.StandardOutput.Trim()))
                return;
            var expectedId = expected.StandardOutput.Trim().ToLowerInvariant();
            check(expectedHistoryIds[^1] == expectedId,
                "final synthetic history expectation matches the captured current HEAD");

            var realProbe = await new GitHeadProbe().RunAsync(pin, repository);
            Console.WriteLine($"Synthetic Git expected HEAD: {expectedId}; actual probe: {realProbe.CommitObjectId ?? "<none>"}.");
            check(realProbe.Succeeded && realProbe.CommitObjectId == expectedId,
                "production Git process returns only the fixture HEAD commit object ID");

            var recentProbe = await new GitHeadProbe().RunRecentFirstParentCommitsAsync(pin, repository);
            var recentProbeIds = recentProbe.CommitObjectIds ?? Array.Empty<string>();
            check(recentProbe.Succeeded && recentProbeIds.SequenceEqual(expectedRecentIds) &&
                  recentProbeIds.Count == GitHeadProbe.MaximumRecentFirstParentCommitIds,
                "production Git process returns the exact five newest first-parent IDs from the synthetic history");

            await VerifyMcpAsync(pin, repository, new GitHeadProbe(), null, (toolCount, toolName, result) =>
            {
                check(toolCount == 1 && toolName == GitHeadProbeMcp.ToolName,
                    "stdio MCP exposes one fixed Git HEAD tool");
                check(result.IsError != true && result.StructuredContent is { } structured &&
                      structured.GetProperty("version").GetInt32() == 1 &&
                      structured.GetProperty("commitObjectId").GetString() == expectedId &&
                      structured.EnumerateObject().Select(property => property.Name)
                          .SequenceEqual(["version", "commitObjectId"]),
                    "stdio MCP returns a versioned object-ID-only response from real Git");
            });

            var deniedRunner = new FixtureRunner((_, _) => Task.FromResult(
                new GitHeadProcessCapture(0, expectedId + Environment.NewLine, string.Empty, null)));
            await VerifyMcpAsync(pin, repository, new GitHeadProbe(deniedRunner),
                new Dictionary<string, object?> { ["repositoryRoot"] = otherRepository },
                (toolCount, toolName, result) =>
                {
                    check(toolCount == 1 && toolName == GitHeadProbeMcp.ToolName && result.IsError == true,
                        "MCP rejects caller-selected repository arguments");
                    check(deniedRunner.Calls == 0, "rejected MCP arguments launch no Git runner");
                });

            await VerifyMcpAsync(pin, repository, new GitHeadProbe(deniedRunner),
                new Dictionary<string, object?> { ["repositoryRoot"] = otherRepository },
                (toolCount, toolName, result) =>
                {
                    check(toolCount == 1 && toolName == GitHeadProbeMcp.StagedChangesToolName && result.IsError == true &&
                          result.StructuredContent is null,
                        "staged-changes MCP rejects caller-selected repository arguments");
                    check(deniedRunner.Calls == 0, "rejected staged-changes arguments launch no Git runner");
                }, stagedChanges: true);

            var recentOutput = string.Join(Environment.NewLine, expectedRecentIds) + Environment.NewLine;
            var recentRunner = new FixtureRunner((_, _) => Task.FromResult(
                new GitHeadProcessCapture(0, recentOutput, string.Empty, null)));
            await VerifyMcpAsync(pin, repository, new GitHeadProbe(recentRunner), null,
                (toolCount, toolName, result) =>
                {
                    var observedIds = Array.Empty<string>();
                    if (result.StructuredContent is { } report &&
                        report.TryGetProperty("commitObjectIds", out var ids) && ids.ValueKind == JsonValueKind.Array)
                        observedIds = ids.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray();
                    check(toolCount == 1 && toolName == GitHeadProbeMcp.RecentFirstParentCommitsToolName &&
                          result.IsError != true && result.StructuredContent is { } structured &&
                          structured.GetProperty("version").GetInt32() == 1 &&
                          observedIds.SequenceEqual(expectedRecentIds) &&
                          structured.EnumerateObject().Select(property => property.Name)
                              .SequenceEqual(["version", "commitObjectIds"]),
                        "recent-history MCP returns only a versioned bounded object-ID list");
                }, recentFirstParentCommits: true);

            var recentDeniedRunner = new FixtureRunner((_, _) => Task.FromResult(
                new GitHeadProcessCapture(0, recentOutput, string.Empty, null)));
            await VerifyMcpAsync(pin, repository, new GitHeadProbe(recentDeniedRunner),
                new Dictionary<string, object?> { ["repositoryRoot"] = otherRepository },
                (toolCount, toolName, result) =>
                {
                    check(toolCount == 1 && toolName == GitHeadProbeMcp.RecentFirstParentCommitsToolName &&
                          result.IsError == true && result.StructuredContent is null,
                        "recent-history MCP rejects caller-selected repository arguments");
                    check(recentDeniedRunner.Calls == 0,
                        "rejected recent-history MCP arguments launch no Git runner");
                }, recentFirstParentCommits: true);

            await VerifyInstalledCliEntryPointAsync(
                pin, repository, otherRepository, trackedFile, expectedId, expectedRecentIds,
                dotnet, check, requireWindowsHosts);

            const string privatePathMarker = "C:\\private\\outside";
            var malformedRunner = new FixtureRunner((_, _) => Task.FromResult(
                new GitHeadProcessCapture(0, privatePathMarker + Environment.NewLine, string.Empty, null)));
            var malformed = await new GitHeadProbe(malformedRunner).RunAsync(pin, repository);
            check(malformed.FailureCode == "invalid_commit_id", "malformed Git output is rejected");
            await VerifyMcpAsync(pin, repository, new GitHeadProbe(malformedRunner), null,
                (toolCount, toolName, result) =>
                {
                    var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
                    check(toolCount == 1 && toolName == GitHeadProbeMcp.ToolName && result.IsError == true &&
                          text.Contains("invalid_commit_id", StringComparison.Ordinal) &&
                          !text.Contains(privatePathMarker, StringComparison.Ordinal),
                        "MCP errors reject malformed output without leaking paths");
                });

            var timeoutRunner = new FixtureRunner(async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new GitHeadProcessCapture(0, expectedId + Environment.NewLine, string.Empty, null);
            });
            var timedOut = await new GitHeadProbe(timeoutRunner, TimeSpan.FromMilliseconds(30)).RunAsync(pin, repository);
            check(timedOut.FailureCode == "timed_out", "Git probe enforces bounded timeout");

            var outputLimitRunner = new FixtureRunner((_, _) => Task.FromResult(new GitHeadProcessCapture(
                0, new string('x', GitHeadProbe.MaximumCapturedCharacters + 1), string.Empty, null)));
            var outputLimit = await new GitHeadProbe(outputLimitRunner).RunAsync(pin, repository);
            check(outputLimit.FailureCode == "output_limit_exceeded", "Git probe enforces bounded output");

            var startInfo = GitHeadProbe.CreateStartInfo(pin, canonicalRepository);
            check(startInfo.UseShellExecute == false && startInfo.RedirectStandardInput &&
                  startInfo.RedirectStandardOutput && startInfo.RedirectStandardError &&
                  startInfo.WorkingDirectory == canonicalRepository &&
                  startInfo.ArgumentList.SequenceEqual(["-C", canonicalRepository, "--no-pager",
                      "--no-optional-locks", "rev-parse", "--verify", "HEAD^{commit}"]),
                "Git process uses fixed rev-parse arguments without a shell");
            var allowedEnvironment = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "SystemRoot", "GIT_CONFIG_NOSYSTEM", "GIT_CONFIG_GLOBAL", "GIT_CONFIG_SYSTEM",
                "GIT_DIR", "GIT_WORK_TREE", "GIT_PAGER", "PAGER", "GIT_TERMINAL_PROMPT",
                "GIT_OPTIONAL_LOCKS", "GIT_NO_REPLACE_OBJECTS", "GIT_NO_LAZY_FETCH",
                "GIT_ALLOW_PROTOCOL", "GIT_PROTOCOL_FROM_USER"
            };
            check(startInfo.Environment.Keys.All(allowedEnvironment.Contains) &&
                  startInfo.Environment["GIT_DIR"] == Path.Combine(canonicalRepository, ".git") &&
                  startInfo.Environment["GIT_WORK_TREE"] == canonicalRepository &&
                  !startInfo.Environment.ContainsKey("GIT_OBJECT_DIRECTORY") &&
                  !startInfo.Environment.ContainsKey("GIT_ALTERNATE_OBJECT_DIRECTORIES") &&
                  startInfo.Environment["GIT_NO_LAZY_FETCH"] == "1" &&
                  startInfo.Environment["GIT_ALLOW_PROTOCOL"] == string.Empty &&
                  startInfo.Environment["GIT_PROTOCOL_FROM_USER"] == "0" &&
                  startInfo.Environment["GIT_CONFIG_GLOBAL"] == "NUL",
                "Git child environment fixes repository paths and disables inherited config, credentials, and network");

            var stagedStartInfo = GitHeadProbe.CreateStartInfo(pin, canonicalRepository, GitProbeOperation.StagedChanges);
            check(!stagedStartInfo.UseShellExecute && stagedStartInfo.WorkingDirectory == canonicalRepository &&
                  stagedStartInfo.ArgumentList.SequenceEqual(["-C", canonicalRepository, "--no-pager", "--no-optional-locks",
                      "-c", "core.fsmonitor=", "diff-index", "--cached", "--quiet", "--no-ext-diff",
                      "--no-textconv", "--ignore-submodules=all", "-O/dev/null", "HEAD", "--"]) &&
                  startInfo.Environment.OrderBy(entry => entry.Key)
                      .SequenceEqual(stagedStartInfo.Environment.OrderBy(entry => entry.Key)),
                "staged-changes Git command uses fixed index-only arguments and the same isolated environment");

            var recentStartInfo = GitHeadProbe.CreateStartInfo(
                pin, canonicalRepository, GitProbeOperation.RecentFirstParentCommits);
            check(!recentStartInfo.UseShellExecute && recentStartInfo.WorkingDirectory == canonicalRepository &&
                  recentStartInfo.ArgumentList.SequenceEqual(["-C", canonicalRepository, "--no-pager",
                      "--no-optional-locks", "rev-list", "--first-parent",
                      $"--max-count={GitHeadProbe.MaximumRecentFirstParentCommitIds}", "HEAD", "--"]) &&
                  startInfo.Environment.OrderBy(entry => entry.Key)
                      .SequenceEqual(recentStartInfo.Environment.OrderBy(entry => entry.Key)),
                "recent-history Git command fixes first-parent HEAD and the five-commit limit");

            var configPath = Path.Combine(repository, ".git", "config");
            var originalConfig = await File.ReadAllTextAsync(configPath);
            try
            {
                await File.WriteAllTextAsync(configPath,
                    originalConfig + Environment.NewLine + "[include]" + Environment.NewLine +
                    "    path = C:/private/external-config" + Environment.NewLine);
                check(!GitRepositoryRoot.TryValidate(repository, out _),
                    "repository local config includes are rejected before Git can read external config");
            }
            finally
            {
                await File.WriteAllTextAsync(configPath, originalConfig);
            }

            var commonDirectory = Path.Combine(repository, ".git", "commondir");
            await File.WriteAllTextAsync(commonDirectory, "..\\..\\.git");
            check(!GitRepositoryRoot.TryValidate(repository, out _), "linked worktree metadata is rejected");
            File.Delete(commonDirectory);

            var alternatesDirectory = Path.Combine(repository, ".git", "objects", "info");
            Directory.CreateDirectory(alternatesDirectory);
            var alternates = Path.Combine(alternatesDirectory, "alternates");
            await File.WriteAllTextAsync(alternates, "C:\\outside\\objects");
            check(!GitRepositoryRoot.TryValidate(repository, out _), "alternate object directories are rejected");
            File.Delete(alternates);

            var linkedRoot = Path.Combine(fixtureRoot, "linked-worktree");
            Directory.CreateDirectory(linkedRoot);
            await File.WriteAllTextAsync(Path.Combine(linkedRoot, ".git"), "gitdir: elsewhere");
            check(!GitRepositoryRoot.TryValidate(linkedRoot, out _), "linked worktree .git files are rejected");

            try
            {
                Directory.CreateSymbolicLink(alias, repository);
                check(!GitRepositoryRoot.TryValidate(alias, out _), "reparse-point repository root is rejected");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                Console.WriteLine("Git repository symlink check skipped: this Windows account cannot create directory links.");
            }

            if (Directory.Exists(alias))
                Directory.Delete(alias);
        }
        finally
        {
            if (Directory.Exists(alias))
                Directory.Delete(alias);
            foreach (var file in Directory.EnumerateFiles(fixtureRoot, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(fixtureRoot, recursive: true);
        }
    }

    private static void VerifyStagedChangesExitCodes(Action<bool, string> check)
    {
        var clean = GitHeadProbe.InterpretStagedChangesCapture(new(0, string.Empty, string.Empty, null));
        check(clean.Succeeded && clean.HasStagedChanges == false, "quiet Git exit 0 maps to false");
        var staged = GitHeadProbe.InterpretStagedChangesCapture(new(1, string.Empty, string.Empty, null));
        check(staged.Succeeded && staged.HasStagedChanges == true, "quiet Git exit 1 maps to true");
        var failed = GitHeadProbe.InterpretStagedChangesCapture(new(128, string.Empty, string.Empty, null));
        check(!failed.Succeeded && failed.HasStagedChanges is null && failed.FailureCode == "command_failed",
            "quiet Git exit 128 maps to an error, not false");
        var warned = GitHeadProbe.InterpretStagedChangesCapture(new(1, string.Empty, "fixture warning", null));
        check(!warned.Succeeded && warned.HasStagedChanges is null && warned.FailureCode == "command_failed",
            "unexpected Git diagnostics prevent a staged-changes result");
        var cancelled = GitHeadProbe.InterpretStagedChangesCapture(new(0, string.Empty, string.Empty, "cancelled"));
        check(!cancelled.Succeeded && cancelled.HasStagedChanges is null && cancelled.FailureCode == "cancelled",
            "a Git capture failure takes precedence over the exit status");
    }

    private static void VerifyRecentFirstParentCommitCapture(Action<bool, string> check)
    {
        var syntheticIds = Enumerable.Range(0, GitHeadProbe.MaximumRecentFirstParentCommitIds + 1)
            .Select(index => new string((char)('a' + index), 40))
            .ToArray();
        var boundedOutput = string.Join("\n", syntheticIds.Take(GitHeadProbe.MaximumRecentFirstParentCommitIds)) + "\n";
        var bounded = GitHeadProbe.InterpretRecentFirstParentCommitsCapture(
            new(0, boundedOutput, string.Empty, null));
        check(bounded.Succeeded && bounded.CommitObjectIds!.SequenceEqual(syntheticIds.Take(
                  GitHeadProbe.MaximumRecentFirstParentCommitIds)),
            "recent first-parent parser returns the exact bounded ID sequence");

        var excessive = GitHeadProbe.InterpretRecentFirstParentCommitsCapture(
            new(0, string.Join("\n", syntheticIds) + "\n", string.Empty, null));
        check(!excessive.Succeeded && excessive.FailureCode == "invalid_commit_list",
            "recent first-parent parser rejects output above its hard-coded bound");

        var empty = GitHeadProbe.InterpretRecentFirstParentCommitsCapture(
            new(0, string.Empty, string.Empty, null));
        check(empty.Succeeded && empty.CommitObjectIds is { Count: 0 },
            "successful empty recent-history output is distinct from a command failure");
        var failed = GitHeadProbe.InterpretRecentFirstParentCommitsCapture(
            new(128, string.Empty, string.Empty, null));
        check(!failed.Succeeded && failed.CommitObjectIds is null && failed.FailureCode == "command_failed",
            "failed recent-history command remains distinct from an empty result");
    }

    private static void VerifyRecentFirstParentMetadataCapture(Action<bool, string> check)
    {
        const string id = "0123456789abcdef0123456789abcdef01234567";
        var valid = GitHeadProbe.InterpretRecentFirstParentMetadataCapture(new(0,
            "-42 " + id + "\n", string.Empty, null));
        check(valid.Succeeded && valid.Commits is [{ CommitterTimestamp: -42, ParentObjectIds.Count: 0 }],
            "metadata parser accepts canonical ID, Unix timestamp, and empty actual parent list");
        var parent = new string('a', 40);
        var mergeLine = "1700000000 " + id + " " + parent + " " + new string('b', 40) + "\n";
        var merge = GitHeadProbe.InterpretRecentFirstParentMetadataCapture(new(0, mergeLine, string.Empty, null));
        check(merge.Succeeded && merge.Commits![0].ParentObjectIds.Count == 2,
            "metadata parser preserves every actual parent even under first-parent traversal");
        check(GitHeadProbe.InterpretRecentFirstParentMetadataCapture(new(0,
                "1 " + id + " " + parent + "\r\n2 " + parent + "\r\n", string.Empty, null)).Succeeded,
            "metadata parser accepts CRLF first-parent records");
        foreach (var invalid in new[]
                 {
                     "1 " + id + " " + id + "\n",
                     "1 " + id + " " + new string('a', 64) + "\n",
                     "1 " + id + " " + parent + "\n2 " + new string('b', 40) + "\n",
                     "1 " + id.ToUpperInvariant() + "\n", "+1 " + id + "\n", "01 " + id + "\n",
                     "1 " + id + " " + parent.ToUpperInvariant() + "\n", "1 " + id + " " + parent + " " + parent + "\n",
                     "1 " + id + "\n2 " + id + "\n", "1 " + id + " extra\n", "1 " + id
                 })
            check(!GitHeadProbe.InterpretRecentFirstParentMetadataCapture(new(0, invalid, string.Empty, null)).Succeeded,
                "metadata parser fails closed on noncanonical, duplicate, malformed, or unterminated records");
    }

    private static async Task VerifyInertMetadataReadAsync(Action<bool, string> check)
    {
        var path = GitExecutablePin.DefaultHostPath();
        if (path is null || !File.Exists(path))
        {
            Console.WriteLine("Inert real-Git metadata probe skipped: standard Git host is unavailable.");
            return;
        }
        await using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
        var pin = await GitExecutablePin.TryCreateDefaultHostAsync(hash);
        var root = Path.Combine(Path.GetTempPath(), "anything-bridge-git-metadata-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var init = await RunFixtureGitAsync(pin!, root, ["init", "--quiet", "--initial-branch=main", root]);
            check(init.ExitCode == 0, "inert metadata fixture initializes a temporary local repository");
            if (init.ExitCode != 0 || pin is null) return;
            check(GitRepositoryRoot.TryValidate(root, out _),
                "unborn branch with absent loose refs validates");
            var first = await RunFixtureGitAsync(pin, root,
                ["-C", root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                 "-c", "commit.gpgsign=false", "commit", "--allow-empty", "--quiet", "-m", "fixture"]);
            check(first.ExitCode == 0, "inert metadata fixture creates one local commit");
            if (first.ExitCode != 0) return;

            // A loose branch named "tags" is valid even when the separate refs/tags
            // namespace exists. This proves HEAD validation follows refs/heads/tags.
            var refsTags = Path.Combine(root, ".git", "refs", "tags");
            Directory.CreateDirectory(refsTags);
            var tagsBranch = await RunFixtureGitAsync(pin, root, ["-C", root, "branch", "tags"]);
            check(tagsBranch.ExitCode == 0, "inert Git fixture creates a valid branch named tags");
            if (tagsBranch.ExitCode != 0) return;
            var tagsHead = await RunFixtureGitAsync(pin, root, ["-C", root, "symbolic-ref", "HEAD", "refs/heads/tags"]);
            check(tagsHead.ExitCode == 0, "inert Git fixture selects refs/heads/tags as HEAD");
            if (tagsHead.ExitCode != 0) return;
            check(GitRepositoryRoot.TryValidate(root, out _),
                "HEAD validation follows refs/heads/tags instead of the sibling refs/tags directory");
            var packRefs = await RunFixtureGitAsync(pin, root, ["-C", root, "pack-refs", "--all", "--prune"]);
            check(packRefs.ExitCode == 0 && GitRepositoryRoot.TryValidate(root, out _),
                "packed branch ref with absent loose ref validates");
            var nestedBranch = await RunFixtureGitAsync(pin, root, ["-C", root, "branch", "nested/valid"]);
            check(nestedBranch.ExitCode == 0, "inert Git fixture creates a valid nested branch");
            if (nestedBranch.ExitCode != 0) return;
            var nestedHead = await RunFixtureGitAsync(pin, root,
                ["-C", root, "symbolic-ref", "HEAD", "refs/heads/nested/valid"]);
            check(nestedHead.ExitCode == 0 && GitRepositoryRoot.TryValidate(root, out _),
                "nested loose ref beneath refs/heads validates");

            var refsDirectory = Path.Combine(root, ".git", "refs");
            var refsBackup = Path.Combine(root, ".git", "refs-fixture-backup");
            Directory.Move(refsDirectory, refsBackup);
            try
            {
                await File.WriteAllTextAsync(refsDirectory, "malformed refs parent");
                check(!GitRepositoryRoot.TryValidate(root, out _),
                    "regular file at refs parent is rejected");
            }
            finally
            {
                File.Delete(refsDirectory);
                Directory.Move(refsBackup, refsDirectory);
            }

            var headsDirectory = Path.Combine(root, ".git", "refs", "heads");
            var blockedRef = Path.Combine(headsDirectory, "blocked");
            await File.WriteAllTextAsync(blockedRef, new string('0', 40) + "\n");
            await File.WriteAllTextAsync(Path.Combine(root, ".git", "HEAD"), "ref: refs/heads/blocked/child\n");
            check(!GitRepositoryRoot.TryValidate(root, out _),
                "malformed file ancestry beneath refs/heads is rejected");
            File.Delete(blockedRef);

            if (!OperatingSystem.IsWindows() || CanCreateFileSymlink())
            {
                var linkedRef = Path.Combine(headsDirectory, "linked");
                File.CreateSymbolicLink(linkedRef, Path.Combine(headsDirectory, "tags"));
                await File.WriteAllTextAsync(Path.Combine(root, ".git", "HEAD"), "ref: refs/heads/linked\n");
                check(!GitRepositoryRoot.TryValidate(root, out _),
                    "symlink at the actual refs/heads loose-ref path is rejected");
                File.Delete(linkedRef);
            }
            await File.WriteAllTextAsync(Path.Combine(root, ".git", "HEAD"), "ref: refs/heads/tags\n");

            var beforeHead = await File.ReadAllTextAsync(Path.Combine(root, ".git", "HEAD"));
            var indexPath = Path.Combine(root, ".git", "index");
            var beforeIndex = File.Exists(indexPath) ? await HashFileAsync(indexPath) : Array.Empty<byte>();
            var actual = await RunFixtureGitAsync(pin, root,
                ["-C", root, "--no-pager", "--no-optional-locks", "rev-list", "--timestamp", "--parents",
                 "--first-parent", "--max-count=5", "HEAD", "--"]);
            var metadata = await new GitHeadProbe().RunRecentFirstParentMetadataAsync(pin, root);
            var fields = actual.StandardOutput.TrimEnd('\r', '\n').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            check(actual.ExitCode == 0 && metadata.Succeeded && metadata.Commits!.Count == 1 &&
                  fields.Length == 2 && metadata.Commits[0].CommitterTimestamp.ToString(
                      System.Globalization.CultureInfo.InvariantCulture) == fields[0] &&
                  metadata.Commits[0].CommitObjectId == fields[1] && metadata.Commits[0].ParentObjectIds.Count == 0,
                "production metadata exactly matches real rev-list ID, committer timestamp, and actual parent list");
            var afterHead = await File.ReadAllTextAsync(Path.Combine(root, ".git", "HEAD"));
            var afterIndex = File.Exists(indexPath) ? await HashFileAsync(indexPath) : Array.Empty<byte>();
            check(beforeHead == afterHead && beforeIndex.SequenceEqual(afterIndex),
                "metadata probe leaves temporary repository HEAD and index unchanged");
            var branch = await RunFixtureGitAsync(pin, root, ["-C", root, "checkout", "--quiet", "-b", "side"]);
            var side = await RunFixtureGitAsync(pin, root,
                ["-C", root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                 "-c", "commit.gpgsign=false", "commit", "--allow-empty", "--quiet", "-m", "side"]);
            var sideHead = await RunFixtureGitAsync(pin, root, ["-C", root, "rev-parse", "HEAD"]);
            var mainCheckout = await RunFixtureGitAsync(pin, root, ["-C", root, "checkout", "--quiet", "main"]);
            var main = await RunFixtureGitAsync(pin, root,
                ["-C", root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                 "-c", "commit.gpgsign=false", "commit", "--allow-empty", "--quiet", "-m", "main"]);
            var merge = await RunFixtureGitAsync(pin, root,
                ["-C", root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                 "-c", "commit.gpgsign=false", "merge", "--no-ff", "--no-edit", "side"]);
            var mergeActual = await RunFixtureGitAsync(pin, root,
                ["-C", root, "--no-pager", "--no-optional-locks", "rev-list", "--timestamp", "--parents",
                 "--first-parent", "--max-count=5", "HEAD", "--"]);
            var mergeMetadata = await new GitHeadProbe().RunRecentFirstParentMetadataAsync(pin, root);
            var actualRecords = mergeActual.StandardOutput.TrimEnd('\r', '\n').Split('\n')
                .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
            check(branch.ExitCode == 0 && side.ExitCode == 0 && mainCheckout.ExitCode == 0 &&
                  main.ExitCode == 0 && merge.ExitCode == 0 && mergeMetadata.Succeeded &&
                  mergeMetadata.Commits!.Count >= 3 && mergeMetadata.Commits[0].ParentObjectIds.Count == 2 &&
                  !mergeMetadata.Commits.Any(item => item.CommitObjectId == sideHead.StandardOutput.Trim()) &&
                  actualRecords.Length == mergeMetadata.Commits.Count &&
                  actualRecords.Select((fields, index) => fields.Length >= 2 &&
                      fields[1] == mergeMetadata.Commits[index].CommitObjectId &&
                      fields[0] == mergeMetadata.Commits[index].CommitterTimestamp.ToString(
                          System.Globalization.CultureInfo.InvariantCulture) &&
                      fields.Skip(2).SequenceEqual(mergeMetadata.Commits[index].ParentObjectIds)).All(matches => matches),
                "real merge confirms first-parent traversal excludes side commits while parent metadata preserves both actual parents");
            check(!(await new GitHeadProbe().RunRecentFirstParentMetadataAsync(
                      pin, root + Path.DirectorySeparatorChar + "missing")).Succeeded,
                "metadata probe rejects an unpinned repository path");
            // Shallow and graft metadata can rewrite parent boundaries. Do not claim actual parents for either.
            var shallow = Path.Combine(root, ".git", "shallow");
            await File.WriteAllTextAsync(shallow, mergeMetadata.Commits![0].CommitObjectId + "\n");
            check(!(await new GitHeadProbe().RunRecentFirstParentMetadataAsync(pin, root)).Succeeded,
                "metadata probe refuses shallow parent rewriting");
            File.Delete(shallow);
            var graft = Path.Combine(root, ".git", "info", "grafts");
            Directory.CreateDirectory(Path.GetDirectoryName(graft)!);
            await File.WriteAllTextAsync(graft, mergeMetadata.Commits[0].CommitObjectId + "\n");
            check(!(await new GitHeadProbe().RunRecentFirstParentMetadataAsync(pin, root)).Succeeded,
                "metadata probe refuses local graft parent rewriting");
            File.Delete(graft);
            var info = GitHeadProbe.CreateStartInfo(pin, root, GitProbeOperation.RecentFirstParentMetadata);
            check(info.ArgumentList.SequenceEqual(["-C", root, "--no-pager", "--no-optional-locks",
                      "rev-list", "--timestamp", "--parents", "--first-parent", "--max-count=5", "HEAD", "--"]) &&
                  !info.UseShellExecute && info.Environment["GIT_NO_LAZY_FETCH"] == "1" &&
                  info.Environment["GIT_ALLOW_PROTOCOL"] == string.Empty,
                "metadata command has exact fixed argv and the existing isolated no-network Git environment");
            check(await GitExecutablePin.TryCreateDefaultHostAsync(new string('0', 64)) is null,
                "metadata operation rejects an incorrect pinned Git executable digest");
            var tooLarge = new GitHeadProbe(new FixtureRunner((_, _) => Task.FromResult(new GitHeadProcessCapture(
                0, new string('x', GitHeadProbe.MaximumMetadataCapturedCharacters + 1), string.Empty, null))))
                .RunRecentFirstParentMetadataAsync(pin, root);
            check((await tooLarge).FailureCode == "output_limit_exceeded",
                "metadata operation enforces its separate bounded capture limit");
        }
        finally { DeleteOwnedMetadataFixture(root); }
    }

    private static bool CanCreateFileSymlink()
    {
        var root = Path.Combine(Path.GetTempPath(), "anything-bridge-symlink-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var target = Path.Combine(root, "target");
            var link = Path.Combine(root, "link");
            File.WriteAllText(target, "x");
            File.CreateSymbolicLink(link, target);
            return File.Exists(link);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Git for Windows stores loose objects as read-only files; recursive
    // deletion otherwise throws and masks the result of the actual fixture.
    private static void DeleteOwnedMetadataFixture(string root)
    {
        if (OperatingSystem.IsWindows())
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            };
            foreach (var path in Directory.EnumerateFiles(root, "*", options))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReadOnly) != 0 &&
                    (attributes & FileAttributes.ReparsePoint) == 0)
                    File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }
        Directory.Delete(root, recursive: true);
    }

    private static async Task<byte[]> HashFileAsync(string path)
    {
        await using var file = File.OpenRead(path);
        return await SHA256.HashDataAsync(file);
    }

    private static async Task VerifyMcpAsync(
        GitExecutablePin pin,
        string repository,
        GitHeadProbe probe,
        Dictionary<string, object?>? arguments,
        Action<int, string?, CallToolResult> verify,
        bool stagedChanges = false,
        bool recentFirstParentCommits = false)
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var serverInput = clientToServer.Reader.AsStream(leaveOpen: true);
        var serverOutput = serverToClient.Writer.AsStream(leaveOpen: true);
        var clientInput = serverToClient.Reader.AsStream(leaveOpen: true);
        var clientOutput = clientToServer.Writer.AsStream(leaveOpen: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "Git HEAD fixture", Version = "0.1" },
            ToolCollection = new()
            {
                recentFirstParentCommits
                    ? GitHeadProbeMcp.CreateRecentFirstParentCommitsTool(pin, repository, probe)
                    : stagedChanges
                        ? GitHeadProbeMcp.CreateStagedChangesTool(pin, repository, probe)
                        : GitHeadProbeMcp.CreateTool(pin, repository, probe)
            }
        };
        await using var server = McpServer.Create(new StreamServerTransport(serverInput, serverOutput, "git-head-fixture"), options);
        var serverTask = server.RunAsync(deadline.Token);
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(clientOutput, clientInput), cancellationToken: deadline.Token);
            var tools = await client.ListToolsAsync(cancellationToken: deadline.Token);
            var toolName = recentFirstParentCommits
                ? GitHeadProbeMcp.RecentFirstParentCommitsToolName
                : stagedChanges ? GitHeadProbeMcp.StagedChangesToolName : GitHeadProbeMcp.ToolName;
            var result = await client.CallToolAsync(
                toolName,
                arguments,
                cancellationToken: deadline.Token);
            verify(tools.Count, tools.Count == 1 ? tools[0].Name : null, result);
        }
        finally
        {
            deadline.Cancel();
            try
            {
                await serverTask;
            }
            catch (OperationCanceledException)
            {
                // The in-memory server ends with its test deadline.
            }
        }
    }

    private static async Task VerifyInstalledCliEntryPointAsync(
        GitExecutablePin pin,
        string approvedRepository,
        string otherRepository,
        string trackedFile,
        string expectedObjectId,
        string[] expectedRecentIds,
        string? dotnet,
        Action<bool, string> check,
        bool requireWindowsHosts)
    {
        if (dotnet is null || !File.Exists(dotnet))
        {
            if (requireWindowsHosts)
                throw new InvalidOperationException("Focused Git HEAD evidence requires the standard Windows .NET host.");
            Console.WriteLine("Real Git CLI stdio smoke skipped: the standard Windows .NET host is unavailable.");
            return;
        }

        var assembly = typeof(BridgeCommand).Assembly.Location;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var wrongPinStartInfo = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        wrongPinStartInfo.Environment.Clear();
        var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(windowsDirectory))
            wrongPinStartInfo.Environment["SystemRoot"] = windowsDirectory;
        foreach (var argument in new[]
                 {
                     assembly, "serve-git-head", new string('0', 64), approvedRepository, "--confirm"
                 })
            wrongPinStartInfo.ArgumentList.Add(argument);
        using (var wrongPin = Process.Start(wrongPinStartInfo) ??
                              throw new InvalidOperationException("Could not start Git CLI fixture."))
        {
            var stdout = wrongPin.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = wrongPin.StandardError.ReadToEndAsync(deadline.Token);
            await wrongPin.WaitForExitAsync(deadline.Token);
            var error = await stderr;
            check(wrongPin.ExitCode == 2 && string.IsNullOrEmpty(await stdout) &&
                  error.Contains("SHA-256 does not match", StringComparison.Ordinal) &&
                  !error.Contains(approvedRepository, StringComparison.Ordinal),
                "actual CLI refuses wrong host pin before MCP and emits path-free error");
        }

        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Command = dotnet,
            Arguments = [assembly, "serve-git-head", pin.Sha256, approvedRepository, "--confirm"],
            InheritEnvironmentVariables = false
        }), cancellationToken: deadline.Token);

        var tools = await client.ListToolsAsync(cancellationToken: deadline.Token);
        check(tools.Count == 4 && tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal)
                .SetEquals([GitHeadProbeMcp.ToolName, GitHeadProbeMcp.StagedChangesToolName,
                    GitHeadProbeMcp.RecentFirstParentCommitsToolName, GitHeadProbeMcp.RecentFirstParentMetadataToolName]),
            "actual CLI stdio exposes only the three fixed pinned Git probes");
        var result = await client.CallToolAsync(GitHeadProbeMcp.ToolName, cancellationToken: deadline.Token);
        var actualObjectId = result.StructuredContent is { } actualReport
            ? actualReport.GetProperty("commitObjectId").GetString()
            : null;
        Console.WriteLine($"Actual CLI stdio expected HEAD: {expectedObjectId}; actual: {actualObjectId ?? "<none>"}.");
        check(result.IsError != true && result.StructuredContent is { } structured &&
              structured.GetProperty("version").GetInt32() == 1 &&
              structured.GetProperty("commitObjectId").GetString() == expectedObjectId,
            "actual CLI stdio returns the exact expected synthetic HEAD object ID");

        await VerifyRecentFirstParentCommitsReadAsync();
        var historyOverrides = new (string Name, object Value)[]
        {
            ("repositoryRoot", otherRepository),
            ("ref", "other"),
            ("limit", 1)
        };
        foreach (var (name, value) in historyOverrides)
        {
            var recentDenied = await client.CallToolAsync(
                GitHeadProbeMcp.RecentFirstParentCommitsToolName,
                new Dictionary<string, object?> { [name] = value },
                cancellationToken: deadline.Token);
            var recentDeniedText = string.Join("\n",
                recentDenied.Content.OfType<TextContentBlock>().Select(block => block.Text));
            check(recentDenied.IsError == true && recentDenied.StructuredContent is null &&
                  recentDeniedText.Contains("takes no arguments", StringComparison.Ordinal) &&
                  !recentDeniedText.Contains(otherRepository, StringComparison.Ordinal),
                $"actual recent-history CLI rejects the {name} override without exposing a path");
        }
        await VerifyRecentFirstParentCommitsReadAsync();

        var denied = await client.CallToolAsync(
            GitHeadProbeMcp.ToolName,
            new Dictionary<string, object?> { ["repositoryRoot"] = otherRepository },
            cancellationToken: deadline.Token);
        var deniedText = string.Join("\n", denied.Content.OfType<TextContentBlock>().Select(block => block.Text));
        check(denied.IsError == true && !deniedText.Contains(otherRepository, StringComparison.Ordinal),
            "actual CLI stdio rejects a separate repository path without echoing it");

        var repeated = await client.CallToolAsync(GitHeadProbeMcp.ToolName, cancellationToken: deadline.Token);
        check(repeated.IsError != true &&
              repeated.StructuredContent?.GetProperty("commitObjectId").GetString() == expectedObjectId,
            "actual CLI remains fixed to approved repository after argument denial");

        await File.WriteAllTextAsync(Path.Combine(approvedRepository, trackedFile), "Changed fixture content.\n",
            deadline.Token);
        await VerifyStagedChangesReadAsync(false);

        var stage = await RunFixtureGitAsync(pin, approvedRepository, ["-C", approvedRepository, "add", "--", trackedFile]);
        check(stage.ExitCode == 0, "the same tracked file change is staged in the approved fixture");
        if (stage.ExitCode != 0)
            return;

        await VerifyStagedChangesReadAsync(true);
        await VerifyRecentFirstParentCommitsReadAsync();
        var stagedDenied = await client.CallToolAsync(
            GitHeadProbeMcp.StagedChangesToolName,
            new Dictionary<string, object?> { ["repositoryRoot"] = otherRepository },
            cancellationToken: deadline.Token);
        var stagedDeniedText = string.Join("\n", stagedDenied.Content.OfType<TextContentBlock>().Select(block => block.Text));
        check(stagedDenied.IsError == true && stagedDenied.StructuredContent is null &&
              stagedDeniedText.Contains("takes no arguments", StringComparison.Ordinal) &&
              !stagedDeniedText.Contains(otherRepository, StringComparison.Ordinal),
            "actual staged-changes CLI rejects a separate repository path without echoing it");
        await VerifyStagedChangesReadAsync(true);

        var indexPath = Path.Combine(approvedRepository, ".git", "index");
        var originalIndex = await File.ReadAllBytesAsync(indexPath, deadline.Token);
        try
        {
            // A malformed index in this disposable fixture exercises Git's own error exit.
            await File.WriteAllTextAsync(indexPath, "Not a Git index.", deadline.Token);
            var failed = await client.CallToolAsync(GitHeadProbeMcp.StagedChangesToolName,
                cancellationToken: deadline.Token);
            var errorText = string.Join("\n", failed.Content.OfType<TextContentBlock>().Select(block => block.Text));
            check(failed.IsError == true && failed.StructuredContent is null &&
                  errorText.Contains("(command_failed)", StringComparison.Ordinal) &&
                  !errorText.Contains(approvedRepository, StringComparison.Ordinal),
                "actual staged-changes CLI reports Git failure separately from false without exposing paths");
        }
        finally
        {
            await File.WriteAllBytesAsync(indexPath, originalIndex, CancellationToken.None);
        }

        async Task VerifyStagedChangesReadAsync(bool expected)
        {
            var before = await ReadFixtureStateAsync(pin, approvedRepository, deadline.Token);
            var observed = await client.CallToolAsync(GitHeadProbeMcp.StagedChangesToolName, cancellationToken: deadline.Token);
            var after = await ReadFixtureStateAsync(pin, approvedRepository, deadline.Token);
            check(observed.IsError != true && observed.StructuredContent is { } report &&
                  report.GetProperty("version").GetInt32() == 1 &&
                  report.GetProperty("hasStagedChanges").ValueKind ==
                      (expected ? JsonValueKind.True : JsonValueKind.False) &&
                  report.EnumerateObject().Select(property => property.Name)
                      .SequenceEqual(["version", "hasStagedChanges"]),
                expected
                    ? "actual staged-changes CLI returns only true after staging the tracked change"
                    : "actual staged-changes CLI returns only false for the unstaged tracked change");
            check(before.Head.AsSpan().SequenceEqual(after.Head) &&
                  before.Index.AsSpan().SequenceEqual(after.Index) &&
                  before.ResolvedHead == expectedObjectId && after.ResolvedHead == expectedObjectId,
                "the staged-changes call leaves HEAD, its resolved commit, and the index unchanged");
        }

        async Task VerifyRecentFirstParentCommitsReadAsync()
        {
            var before = await ReadFixtureStateAsync(pin, approvedRepository, deadline.Token);
            var observed = await client.CallToolAsync(
                GitHeadProbeMcp.RecentFirstParentCommitsToolName,
                cancellationToken: deadline.Token);
            var after = await ReadFixtureStateAsync(pin, approvedRepository, deadline.Token);
            var observedIds = Array.Empty<string>();
            var hasReport = false;
            if (observed.StructuredContent is { } report &&
                report.TryGetProperty("commitObjectIds", out var ids) && ids.ValueKind == JsonValueKind.Array)
            {
                observedIds = ids.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray();
                hasReport = true;
            }

            check(observed.IsError != true && observed.StructuredContent is { } structured &&
                  structured.GetProperty("version").GetInt32() == 1 && hasReport &&
                  observedIds.Length <= GitHeadProbe.MaximumRecentFirstParentCommitIds &&
                  observedIds.SequenceEqual(expectedRecentIds) &&
                  structured.EnumerateObject().Select(property => property.Name)
                      .SequenceEqual(["version", "commitObjectIds"]),
                "actual recent-history CLI returns the exact bounded synthetic first-parent IDs only");
            check(before.Head.AsSpan().SequenceEqual(after.Head) &&
                  before.Index.AsSpan().SequenceEqual(after.Index) &&
                  before.ResolvedHead == expectedObjectId && after.ResolvedHead == expectedObjectId,
                "the recent-history call leaves HEAD, its resolved commit, and the index unchanged");
        }
    }

    private static async Task<(byte[] Head, byte[] Index, string ResolvedHead)> ReadFixtureStateAsync(
        GitExecutablePin pin,
        string repository,
        CancellationToken cancellationToken)
    {
        var metadata = Path.Combine(repository, ".git");
        var head = await File.ReadAllBytesAsync(Path.Combine(metadata, "HEAD"), cancellationToken);
        var index = await File.ReadAllBytesAsync(Path.Combine(metadata, "index"), cancellationToken);
        var resolved = await RunFixtureGitAsync(pin, repository,
            ["-C", repository, "--no-optional-locks", "rev-parse", "--verify", "HEAD^{commit}"]);
        if (resolved.ExitCode != 0)
            throw new InvalidOperationException("Could not resolve the fixture HEAD.");
        return (head, index, resolved.StandardOutput.Trim().ToLowerInvariant());
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunFixtureGitAsync(
        GitExecutablePin pin,
        string workingDirectory,
        IReadOnlyList<string> arguments)
    {
        if (!await pin.MatchesCurrentAsync(CancellationToken.None))
            throw new InvalidOperationException("The pinned fixture Git host changed.");

        var startInfo = new ProcessStartInfo
        {
            FileName = pin.ExecutablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment.Clear();
        var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(windowsDirectory))
            startInfo.Environment["SystemRoot"] = windowsDirectory;
        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
        startInfo.Environment["GIT_CONFIG_SYSTEM"] = "NUL";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GIT_NO_LAZY_FETCH"] = "1";
        startInfo.Environment["GIT_ALLOW_PROTOCOL"] = string.Empty;
        startInfo.Environment["GIT_PROTOCOL_FROM_USER"] = "0";

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start fixture Git.");
        process.StandardInput.Close();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var standardOutput = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var standardError = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), standardOutput, standardError);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or
                                              NotSupportedException or ObjectDisposedException)
            {
                // The fixture process may exit while the test deadline stops it.
            }

            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await process.WaitForExitAsync(cleanup.Token);
            }
            catch (OperationCanceledException)
            {
                // Fixture cleanup must not wait indefinitely for Git.
            }
            throw;
        }
        return (process.ExitCode, await standardOutput, await standardError);
    }

    private static bool IsObjectId(string value) =>
        value.Length is 40 or 64 && value.All(Uri.IsHexDigit);

    private static bool RejectsMissingHosts(bool isWindows, string? gitHost, string? dotnetHost)
    {
        try
        {
            RequireWindowsHosts(isWindows, gitHost, dotnetHost);
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }
}
