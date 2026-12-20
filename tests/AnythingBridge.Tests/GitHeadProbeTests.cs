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

            var realProbe = await new GitHeadProbe().RunAsync(pin, repository);
            Console.WriteLine($"Synthetic Git expected HEAD: {expectedId}; actual probe: {realProbe.CommitObjectId ?? "<none>"}.");
            check(realProbe.Succeeded && realProbe.CommitObjectId == expectedId,
                "production Git process returns only the fixture HEAD commit object ID");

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

            await VerifyInstalledCliEntryPointAsync(
                pin, repository, otherRepository, trackedFile, expectedId, dotnet, check, requireWindowsHosts);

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

    private static async Task VerifyMcpAsync(
        GitExecutablePin pin,
        string repository,
        GitHeadProbe probe,
        Dictionary<string, object?>? arguments,
        Action<int, string?, CallToolResult> verify,
        bool stagedChanges = false)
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
                stagedChanges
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
            var result = await client.CallToolAsync(
                stagedChanges ? GitHeadProbeMcp.StagedChangesToolName : GitHeadProbeMcp.ToolName,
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
        check(tools.Count == 2 && tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal)
                .SetEquals([GitHeadProbeMcp.ToolName, GitHeadProbeMcp.StagedChangesToolName]),
            "actual CLI stdio exposes only the pinned Git HEAD and staged-changes tools");
        var result = await client.CallToolAsync(GitHeadProbeMcp.ToolName, cancellationToken: deadline.Token);
        var actualObjectId = result.StructuredContent is { } actualReport
            ? actualReport.GetProperty("commitObjectId").GetString()
            : null;
        Console.WriteLine($"Actual CLI stdio expected HEAD: {expectedObjectId}; actual: {actualObjectId ?? "<none>"}.");
        check(result.IsError != true && result.StructuredContent is { } structured &&
              structured.GetProperty("version").GetInt32() == 1 &&
              structured.GetProperty("commitObjectId").GetString() == expectedObjectId,
            "actual CLI stdio returns the exact expected synthetic HEAD object ID");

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
