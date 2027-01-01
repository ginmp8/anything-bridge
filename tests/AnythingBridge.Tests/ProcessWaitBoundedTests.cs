using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class ProcessWaitBoundedTests
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ProofTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FixtureTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(3);

    internal static async Task RunAsync(Action<bool, string> check)
    {
        await VerifyBoundedWaitAsync(check);
        var pin = await ResolveRuntimeHostPinAsync();
        var assembly = typeof(ProcessWaitBoundedTests).Assembly.Location;
        if (!Path.IsPathFullyQualified(assembly) || !File.Exists(assembly))
            throw new InvalidOperationException("The test assembly path is unavailable.");

        var runner = new DotnetSdkProcessRunner();
        await VerifyCancellationAsync(pin, runner, check, detachedLeader: false);

        var nonce = Guid.NewGuid().ToString("N");
        using var controlDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var control = await runner.RunAsync(pin,
            CreateFixtureStartInfo(pin, "--process-tree-control-fixture", nonce), controlDeadline.Token);
        check(control.FailureCode is null && control.ExitCode == 0 &&
              control.StandardOutput == $"tree-control:{nonce}{Environment.NewLine}" &&
              control.StandardError.Length == 0,
            "the same process runner completes a harmless positive control after cancellation");

        await VerifyEnvironmentIsolationAsync(pin, runner, check);
        await VerifyArgumentRoundTripAsync(pin, runner, check);
        VerifyWindowsArgumentEncoding(check);
        await VerifyCancellationAsync(pin, runner, check, detachedLeader: true,
            requireDetachedDescendantStopped: string.Equals(Environment.GetEnvironmentVariable(
                "ABRIDGE_RUN_POST_EXIT_DESCENDANT_REGRESSION"), "1", StringComparison.Ordinal));
        if (OperatingSystem.IsWindows())
            await VerifyDetachedNormalDrainAsync(pin, runner, check);
    }

    private static async Task VerifyBoundedWaitAsync(Action<bool, string> check)
    {
        check(RegistryRecoveryTests.IsTransientSignalReadException(new IOException("sharing", unchecked((int)0x80070020)), true) &&
              RegistryRecoveryTests.IsTransientSignalReadException(new IOException("lock", unchecked((int)0x80070021)), true) &&
              !RegistryRecoveryTests.IsTransientSignalReadException(new IOException("other", unchecked((int)0x80070005)), true) &&
              !RegistryRecoveryTests.IsTransientSignalReadException(new IOException("sharing", unchecked((int)0x80070020)), false),
            "signal reader retries only Windows sharing and lock violations");

        using (var cancelledRead = new CancellationTokenSource())
        {
            cancelledRead.Cancel();
            var observedCancellation = false;
            try { await RegistryRecoveryTests.ReadSignalAsync("unused-signal-path", cancelledRead.Token); }
            catch (OperationCanceledException) { observedCancellation = true; }
            check(observedCancellation, "signal reader observes cancellation before opening a marker");
        }

        if (OperatingSystem.IsWindows())
        {
            var signalRoot = Path.Combine(Path.GetTempPath(), "abridge-signal-read-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(signalRoot);
            try
            {
                var signalPath = Path.Combine(signalRoot, "held.ready");
                await File.WriteAllTextAsync(signalPath, "complete-marker");
                var held = new FileStream(signalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                using var releaseDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var retryObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var read = RegistryRecoveryTests.ReadSignalAsync(signalPath, releaseDeadline.Token,
                    () => retryObserved.TrySetResult());
                try
                {
                    await retryObserved.Task.WaitAsync(releaseDeadline.Token);
                    check(!read.IsCompleted, "signal reader remains pending after observing a Windows sharing violation");
                }
                finally { held.Dispose(); }
                check(await read == "complete-marker", "signal reader returns exact complete content after an exclusive Windows marker handle releases");
            }
            finally { Directory.Delete(signalRoot, recursive: true); }
        }

        // A fault or cancellation must not wait on an unrelated uncooperative pipe task.
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var outputLimit = new IOException("synthetic output limit");
        var failed = false;
        try
        {
            await ProcessTreeStopper.WaitForCompletionAsync(deadline.Token,
                stuck.Task, Task.FromException(outputLimit), Task.CompletedTask);
        }
        catch (IOException exception) when (ReferenceEquals(exception, outputLimit))
        {
            failed = true;
        }
        check(failed && !deadline.IsCancellationRequested && !stuck.Task.IsCompleted,
            "a process output fault is observed without waiting for an uncooperative sibling");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelled = false;
        try { await ProcessTreeStopper.WaitForCompletionAsync(cancellation.Token, stuck.Task, Task.CompletedTask); }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled && !stuck.Task.IsCompleted,
            "process wait observes cancellation even if an underlying pipe ignores cancellation");
        stuck.SetResult();
        await ProcessTreeStopper.WaitForCompletionAsync(CancellationToken.None,
            Task.CompletedTask, Task.CompletedTask, Task.CompletedTask);
        check(true, "bound process wait preserves successful completion");
    }

    internal static async Task<int> RunParentFixtureAsync(string nonce, string scenarioDirectory)
    {
        using var deadline = new CancellationTokenSource(FixtureTimeout);
        var child = StartLeafFixture(scenarioDirectory);
        var childPid = await WaitForProcessIdAsync(Path.Combine(scenarioDirectory, "child.ready"), deadline.Token);
        Console.WriteLine($"tree-cancel-output:{nonce}");
        Console.Out.Flush();
        Console.Error.WriteLine($"tree-cancel-error:{nonce}");
        Console.Error.Flush();
        await WriteProcessIdAsync(Path.Combine(scenarioDirectory, "parent.ready"));
        await WaitForFileAsync(Path.Combine(scenarioDirectory, "release"), deadline.Token);
        await child.WaitForExitAsync(deadline.Token);
        return child.HasExited && child.Id == childPid ? child.ExitCode : 3;
    }

    internal static async Task<int> RunDetachedParentFixtureAsync(string nonce, string scenarioDirectory)
    {
        using var deadline = new CancellationTokenSource(FixtureTimeout);
        using var child = StartLeafFixture(scenarioDirectory);
        await WaitForProcessIdAsync(Path.Combine(scenarioDirectory, "child.ready"), deadline.Token);
        await WriteProcessIdAsync(Path.Combine(scenarioDirectory, "parent.ready"));
        Console.WriteLine($"tree-detached-parent:{nonce}");
        Console.Out.Flush();
        return 0;
    }

    internal static async Task<int> RunLeafFixtureAsync(string scenarioDirectory)
    {
        using var deadline = new CancellationTokenSource(FixtureTimeout);
        await WriteProcessIdAsync(Path.Combine(scenarioDirectory, "child.ready"));
        Console.WriteLine("tree-leaf-held-output");
        Console.Out.Flush();
        Console.Error.WriteLine("tree-leaf-held-error");
        Console.Error.Flush();
        var releasePath = Path.Combine(scenarioDirectory, "release");
        var runnerReturnedPath = Path.Combine(scenarioDirectory, "runner.returned");
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (File.Exists(releasePath))
                return 0;
            if (File.Exists(runnerReturnedPath))
            {
                await WriteProcessIdAsync(Path.Combine(scenarioDirectory, "child.survived-after-return"));
                await WaitForFileAsync(releasePath, deadline.Token);
                return 0;
            }

            await Task.Delay(20, deadline.Token);
        }
    }

    internal static int RunControlFixture(string nonce)
    {
        Console.WriteLine($"tree-control:{nonce}");
        return 0;
    }

    internal static int RunEnvironmentFixture(string scopedKey, string ambientKey)
    {
        var scoped = Environment.GetEnvironmentVariable(scopedKey) ?? "<unset>";
        var ambient = Environment.GetEnvironmentVariable(ambientKey) ?? "<unset>";
        Console.WriteLine($"{scoped}|{ambient}");
        return 0;
    }

    private static async Task VerifyEnvironmentIsolationAsync(
        DotnetSdkHostPin pin,
        DotnetSdkProcessRunner runner,
        Action<bool, string> check)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var scopedKey = "ABRIDGE_SCOPED_" + nonce;
        var ambientKey = "ABRIDGE_AMBIENT_" + nonce;
        Environment.SetEnvironmentVariable(ambientKey, "synthetic-ambient-marker");
        try
        {
            var startInfo = CreateFixtureStartInfo(pin, "--process-tree-environment-fixture", scopedKey, ambientKey);
            startInfo.Environment[scopedKey] = "explicit-scoped-marker";
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var capture = await runner.RunAsync(pin, startInfo, deadline.Token);
            check(capture.FailureCode is null && capture.ExitCode == 0 &&
                  capture.StandardOutput == $"explicit-scoped-marker|<unset>{Environment.NewLine}" &&
                  capture.StandardError.Length == 0,
                "approved process launch forwards only the explicit environment and preserves argv");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ambientKey, null);
        }
    }

    private static async Task VerifyArgumentRoundTripAsync(DotnetSdkHostPin pin, DotnetSdkProcessRunner runner,
        Action<bool, string> check)
    {
        string[] arguments = ["", "with space", "quote\"x", @"C:\folder with space\", @"ends\\", "tab\tvalue"];
        var request = new[] { "--process-tree-argv-fixture" }.Concat(arguments).ToArray();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var capture = await runner.RunAsync(pin, CreateFixtureStartInfo(pin, request), deadline.Token);
        string[]? actual = capture.FailureCode is null && capture.ExitCode == 0
            ? System.Text.Json.JsonSerializer.Deserialize<string[]>(capture.StandardOutput) : null;
        check(capture.StandardError.Length == 0 && actual is not null && actual.SequenceEqual(arguments),
            "typed argv round-trips empty, spaces, backslashes, quotes and tabs without a shell");
    }

    private static void VerifyWindowsArgumentEncoding(Action<bool, string> check)
    {
        check(WindowsProcessArguments.BuildEnvironmentBlock([]) == "\0\0",
            "Windows empty environment stays explicit and double-NUL terminated");
        check(WindowsProcessArguments.BuildEnvironmentBlock(new Dictionary<string, string?> { ["z"] = "2", ["A"] = "1" })
              == "A=1\0z=2\0\0", "Windows environment sorts case-insensitively without ambient inheritance");
        var invalid = false;
        try { _ = WindowsProcessArguments.BuildEnvironmentBlock(new Dictionary<string, string?> { ["a=b"] = "1" }); }
        catch (ArgumentException) { invalid = true; }
        check(invalid, "Windows environment rejects invalid entry names");
    }

    private static async Task VerifyCancellationAsync(
        DotnetSdkHostPin pin,
        DotnetSdkProcessRunner runner,
        Action<bool, string> check,
        bool detachedLeader,
        bool requireDetachedDescendantStopped = false)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var scenarioDirectory = Path.Combine(Path.GetTempPath(), "ab-tree-" + nonce[..16]);
        var launchedAfter = DateTime.UtcNow.AddSeconds(-2);
        CreatePrivateDirectory(scenarioDirectory);
        using var cancellation = new CancellationTokenSource();
        using var startup = new CancellationTokenSource(StartupTimeout);
        Task<DotnetSdkProcessCapture>? run = null;
        var leaderPid = 0;
        var childPid = 0;
        Process? heldChild = null;

        try
        {
            var fixture = detachedLeader ? "--process-tree-detached-parent-fixture" : "--process-tree-file-parent-fixture";
            run = runner.RunAsync(pin, CreateFixtureStartInfo(pin, fixture, nonce, scenarioDirectory), cancellation.Token);
            leaderPid = await WaitForProcessIdAsync(Path.Combine(scenarioDirectory, "parent.ready"), startup.Token);
            childPid = await WaitForProcessIdAsync(Path.Combine(scenarioDirectory, "child.ready"), startup.Token);
            if (OperatingSystem.IsWindows())
            {
                // Test-only observed identity from a private fixture marker, never a PID sweep or kill target.
                heldChild = Process.GetProcessById(childPid);
                _ = heldChild.SafeHandle;
                check(heldChild.StartTime.ToUniversalTime() >= launchedAfter && !heldChild.HasExited,
                    "the Windows witness retains the controlled descendant process handle before cancellation");
            }

            var leaderExited = detachedLeader && await WaitForProcessExitAsync(leaderPid, startup.Token);
            var readyForCancellation = detachedLeader
                ? leaderExited && IsProcessRunning(childPid) && !run.IsCompleted
                : IsProcessRunning(leaderPid) && IsProcessRunning(childPid) && !run.IsCompleted;
            check(readyForCancellation, detachedLeader
                ? "an exited leader leaves its controlled descendant holding the redirected output pipe"
                : "the controlled leader and descendant hold redirected pipes before cancellation");

            using var proof = new CancellationTokenSource(ProofTimeout);
            cancellation.Cancel();

            DotnetSdkProcessCapture? capture = null;
            var boundedReturn = false;
            try
            {
                await run.WaitAsync(proof.Token);
                boundedReturn = true;
                capture = await run;
            }
            catch (OperationCanceledException) when (proof.IsCancellationRequested)
            {
                // Report failed bounded return below; cleanup releases this inert fixture.
            }

            var leaderStopped = await WaitForProcessExitAsync(leaderPid, proof.Token);
            var childStopped = false;
            var childTerminationReceipt = Path.Combine(scenarioDirectory, "child.terminated");
            var childSurvivalReceipt = Path.Combine(scenarioDirectory, "child.survived-after-return");
            if (!detachedLeader)
            {
                childStopped = await WaitForObservedChildExitAsync(heldChild, childPid, proof.Token);
            }
            else if (requireDetachedDescendantStopped)
            {
                await WriteProcessIdAsync(Path.Combine(scenarioDirectory, "runner.returned"));
                try
                {
                    childStopped = await WaitForObservedChildExitAsync(heldChild, childPid, proof.Token);
                }
                catch (OperationCanceledException) when (proof.IsCancellationRequested)
                {
                    // The independent child receipt below distinguishes survival from a silent timeout.
                }

                if (childStopped)
                    await File.WriteAllTextAsync(childTerminationReceipt,
                        childPid.ToString(CultureInfo.InvariantCulture));
            }

            check(boundedReturn && capture is { FailureCode: "cancelled", ExitCode: -1,
                    StandardOutput.Length: 0, StandardError.Length: 0 },
                detachedLeader
                    ? "cancelling after leader exit returns bounded failure without captured output"
                    : "cancellation returns bounded failure without captured output");
            if (detachedLeader && requireDetachedDescendantStopped)
            {
                var childReportedTermination = File.Exists(childTerminationReceipt);
                var childReportedSurvival = File.Exists(childSurvivalReceipt);
                check(childStopped
                        ? childReportedTermination && !childReportedSurvival
                        : childReportedSurvival,
                    "the detached child independently receipts survival or termination after runner return");
                check(leaderStopped && childStopped && childReportedTermination && !childReportedSurvival,
                    "after leader exit, cancellation stops the descendant with an independent termination receipt");
            }
            else
            {
                check(leaderStopped && (detachedLeader || childStopped), detachedLeader
                    ? "after leader exit, the runner returns without asserting cross-platform descendant containment"
                    : "tree cancellation stops the live leader and descendant");
            }
            if (detachedLeader)
            {
                if (IsProcessRunning(childPid))
                {
                    await SignalReleaseAsync(scenarioDirectory);
                    check(await WaitForProcessExitAsync(childPid, proof.Token),
                        "a surviving detached fixture exits through controlled release");
                }
            }
        }
        finally
        {
            cancellation.Cancel();
            await SignalReleaseAsync(scenarioDirectory);
            if (run is not null)
            {
                try { await run.WaitAsync(CleanupTimeout); }
                catch (Exception exception) when (exception is TimeoutException or OperationCanceledException or
                    IOException or InvalidOperationException or ObjectDisposedException)
                {
                    // The fixture has an independent lifetime bound; do not kill an unverified PID.
                }
            }

            using var cleanup = new CancellationTokenSource(CleanupTimeout);
            foreach (var processId in new[] { leaderPid, childPid }.Where(id => id > 0))
            {
                try { await WaitForProcessExitAsync(processId, cleanup.Token); }
                catch (OperationCanceledException) { }
            }

            if ((leaderPid == 0 || !IsProcessRunning(leaderPid)) &&
                (childPid == 0 || !IsProcessRunning(childPid)))
                TryDeleteScenarioDirectory(scenarioDirectory);
            heldChild?.Dispose();
        }
    }

    private static async Task<bool> WaitForObservedChildExitAsync(Process? held, int pid, CancellationToken token)
    {
        if (held is null) return await WaitForProcessExitAsync(pid, token);
        await held.WaitForExitAsync(token);
        return held.HasExited;
    }

    private static async Task VerifyDetachedNormalDrainAsync(DotnetSdkHostPin pin, DotnetSdkProcessRunner runner,
        Action<bool, string> check)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(Path.GetTempPath(), "ab-drain-" + nonce[..16]);
        CreatePrivateDirectory(directory);
        using var deadline = new CancellationTokenSource(StartupTimeout + ProofTimeout);
        Process? child = null;
        Task<DotnetSdkProcessCapture>? run = null;
        var launchedAfter = DateTime.UtcNow.AddSeconds(-2);
        try
        {
            run = runner.RunAsync(pin, CreateFixtureStartInfo(pin, "--process-tree-detached-parent-fixture", nonce, directory), deadline.Token);
            var leaderPid = await WaitForProcessIdAsync(Path.Combine(directory, "parent.ready"), deadline.Token);
            var childPid = await WaitForProcessIdAsync(Path.Combine(directory, "child.ready"), deadline.Token);
            child = Process.GetProcessById(childPid);
            _ = child.SafeHandle;
            check(child.StartTime.ToUniversalTime() >= launchedAfter && !child.HasExited &&
                  await WaitForProcessExitAsync(leaderPid, deadline.Token) && !run.IsCompleted,
                "Windows runner remains pending after leader exit while its controlled leaf holds both streams");
            await SignalReleaseAsync(directory);
            await child.WaitForExitAsync(deadline.Token);
            var capture = await run.WaitAsync(deadline.Token);
            var expectedStdoutLines = new[] { "tree-leaf-held-output", $"tree-detached-parent:{nonce}" };
            var lines = capture.StandardOutput.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            var expectedStderr = $"tree-leaf-held-error{Environment.NewLine}";
            var childExited = child.HasExited;
            var childExitCode = childExited ? child.ExitCode : (int?)null;
            var stdoutMatches = lines.Order().SequenceEqual(expectedStdoutLines.Order());
            var stderrMatches = capture.StandardError == expectedStderr;
            check(childExited && childExitCode == 0 && capture is { FailureCode: null, ExitCode: 0 } &&
                  stdoutMatches && stderrMatches,
                "Windows runner waits for both inherited pipe EOFs after leader exit and preserves exact output " +
                $"(childExited={childExited}, childExitCode={childExitCode?.ToString(CultureInfo.InvariantCulture) ?? "<not-exited>"}, " +
                $"captureFailureCode={System.Text.Json.JsonSerializer.Serialize(capture.FailureCode)}, captureExitCode={capture.ExitCode.ToString(CultureInfo.InvariantCulture)}, " +
                $"stdoutMatch={stdoutMatches}, expectedStdoutLines={System.Text.Json.JsonSerializer.Serialize(expectedStdoutLines.Order())}, actualStdout={System.Text.Json.JsonSerializer.Serialize(capture.StandardOutput)}, " +
                $"stderrMatch={stderrMatches}, expectedStderr={System.Text.Json.JsonSerializer.Serialize(expectedStderr)}, actualStderr={System.Text.Json.JsonSerializer.Serialize(capture.StandardError)})");
        }
        finally
        {
            deadline.Cancel();
            await SignalReleaseAsync(directory);
            if (run is not null)
                try { await run.WaitAsync(CleanupTimeout); } catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or InvalidOperationException) { }
            if (child is not null)
            {
                try { await child.WaitForExitAsync().WaitAsync(CleanupTimeout); } catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { }
                if (child.HasExited) TryDeleteScenarioDirectory(directory);
                child.Dispose();
            }
        }
    }

    private static Process StartLeafFixture(string scenarioDirectory)
    {
        var hostPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("The managed fixture host is unavailable.");
        var expectedHostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (!Path.IsPathFullyQualified(hostPath) ||
            !string.Equals(Path.GetFileName(hostPath), expectedHostName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The fixture must run under the pinned dotnet host.");

        var redirectStdin = OperatingSystem.IsWindows();
        var startInfo = new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectStdin,
            WorkingDirectory = Path.GetTempPath()
        };
        startInfo.ArgumentList.Add(typeof(ProcessWaitBoundedTests).Assembly.Location);
        startInfo.ArgumentList.Add("--process-tree-file-leaf-fixture");
        startInfo.ArgumentList.Add(scenarioDirectory);
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the inert fixture child.");
        if (redirectStdin)
            process.StandardInput.Close();
        return process;
    }

    private static ProcessStartInfo CreateFixtureStartInfo(DotnetSdkHostPin pin, params string[] arguments)
    {
        // The public SDK probe still creates only the fixed --list-sdks request.
        // This direct internal-runner fixture launches only this test assembly.
        var startInfo = DotnetSdkHostProbe.CreateStartInfo(pin);
        startInfo.ArgumentList.Clear();
        startInfo.ArgumentList.Add(typeof(ProcessWaitBoundedTests).Assembly.Location);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task WriteProcessIdAsync(string path)
    {
        var pendingPath = path + ".pending";
        await File.WriteAllTextAsync(pendingPath, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        File.Move(pendingPath, path);
    }

    private static async Task<int> WaitForProcessIdAsync(string path, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var contents = await RegistryRecoveryTests.ReadSignalAsync(path, cancellationToken);
                if (int.TryParse(contents, NumberStyles.None, CultureInfo.InvariantCulture, out var processId) &&
                    processId > 0)
                    return processId;
            }
            catch (FileNotFoundException)
            {
                // The fixture has not published its marker yet.
            }

            await Task.Delay(20, cancellationToken);
        }
    }

    private static async Task WaitForFileAsync(string path, CancellationToken cancellationToken)
    {
        while (!File.Exists(path))
            await Task.Delay(20, cancellationToken);
    }

    private static async Task<bool> WaitForProcessExitAsync(int processId, CancellationToken cancellationToken)
    {
        while (IsProcessRunning(processId))
            await Task.Delay(20, cancellationToken);
        return true;
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task SignalReleaseAsync(string scenarioDirectory)
    {
        try { await File.WriteAllTextAsync(Path.Combine(scenarioDirectory, "release"), "release"); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          DirectoryNotFoundException)
        {
            // The fixture's independent lifetime bound remains active if cleanup cannot signal it.
        }
    }

    private static void TryDeleteScenarioDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A stale temporary marker is harmless and contains no credentials.
        }
    }

    private static async Task<DotnetSdkHostPin> ResolveRuntimeHostPinAsync()
    {
        // RuntimeDirectory is <dotnet-root>/shared/Microsoft.NETCore.App/<version>.
        // Resolve aliases for test setup only; never loosen the production pin.
        var runtimeDirectory = ResolvePhysicalPath(RuntimeEnvironment.GetRuntimeDirectory());
        var dotnetRoot = new DirectoryInfo(runtimeDirectory).Parent?.Parent?.Parent
            ?? throw new InvalidOperationException("Could not derive the active dotnet root.");
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var hostPath = ResolvePhysicalPath(Path.Combine(dotnetRoot.FullName, name));

        await using var stream = new FileStream(hostPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
        return await DotnetSdkHostPin.TryCreateAsync(hostPath, digest)
            ?? throw new InvalidOperationException("The active runtime dotnet host could not be pinned.");
    }

    private static string ResolvePhysicalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new IOException("Runtime host path is not absolute.");

        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)
            ?? throw new IOException("Runtime host path is not rooted.");
        var current = root;
        var segments = fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in segments)
        {
            var candidate = Path.Combine(current, segment);
            var attributes = File.GetAttributes(candidate);
            if ((attributes & FileAttributes.ReparsePoint) == 0)
            {
                current = candidate;
                continue;
            }

            FileSystemInfo link = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(candidate)
                : new FileInfo(candidate);
            current = Path.GetFullPath(link.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                ?? throw new IOException("Could not resolve a runtime host link."));
        }
        return Path.GetFullPath(current);
    }
}
