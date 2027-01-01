using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class ProcessTreeCancellationTests
{
    private const byte ParentReady = (byte)'P';
    private const byte ChildReady = (byte)'C';
    private const byte Release = (byte)'X';
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ProofTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FixtureTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(3);
    private static readonly PipeOptions PrivatePipeOptions = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    internal static async Task RunAsync(Action<bool, string> check)
    {
        // The opt-in post-exit regression runs the file-receipt fixture instead of local-socket fixtures.
        if (string.Equals(Environment.GetEnvironmentVariable(
                "ABRIDGE_RUN_POST_EXIT_DESCENDANT_REGRESSION"), "1", StringComparison.Ordinal))
            return;

        var pin = await ResolveRuntimeHostPinAsync();
        var assembly = typeof(ProcessTreeCancellationTests).Assembly.Location;
        if (!Path.IsPathFullyQualified(assembly) || !File.Exists(assembly))
            throw new InvalidOperationException("The test assembly path is unavailable.");

        var nonce = Guid.NewGuid().ToString("N");
        // Short, unique local socket paths avoid the Unix sockaddr limit (notably on macOS).
        // Windows uses a named pipe, while Unix uses a transient socket under /tmp.
        var pipeBase = "ab" + nonce[..16];
        var parentPipeName = OperatingSystem.IsWindows() ? pipeBase + "p" : Path.Combine("/tmp", pipeBase + "p");
        var childPipeName = OperatingSystem.IsWindows() ? pipeBase + "c" : Path.Combine("/tmp", pipeBase + "c");
        await using var parentPipe = new NamedPipeServerStream(
            parentPipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PrivatePipeOptions);
        await using var childPipe = new NamedPipeServerStream(
            childPipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PrivatePipeOptions);
        using var cancellation = new CancellationTokenSource();
        using var startup = new CancellationTokenSource(StartupTimeout);
        var runner = new DotnetSdkProcessRunner();
        Task<DotnetSdkProcessCapture>? run = null;
        var treeStopped = false;

        try
        {
            var parentConnection = parentPipe.WaitForConnectionAsync(startup.Token);
            var childConnection = childPipe.WaitForConnectionAsync(startup.Token);
            run = runner.RunAsync(pin, CreateFixtureStartInfo(pin, "--process-tree-parent-fixture",
                nonce, parentPipeName, childPipeName), cancellation.Token);

            await Task.WhenAll(parentConnection, childConnection).WaitAsync(startup.Token);
            var parentReady = await ReadByteAsync(parentPipe, ParentReady, startup.Token);
            var childReady = await ReadByteAsync(childPipe, ChildReady, startup.Token);
            check(parentReady && childReady && !run.IsCompleted,
                "parent and its one inert child reached separate ready pipes before cancellation");

            using var proof = new CancellationTokenSource(ProofTimeout);
            var parentClosedTask = VerifyEofAsync(parentPipe, proof.Token);
            var childClosedTask = VerifyEofAsync(childPipe, proof.Token);
            cancellation.Cancel();

            await Task.WhenAll(run, parentClosedTask, childClosedTask).WaitAsync(proof.Token);
            var capture = await run;
            var closed = await Task.WhenAll(parentClosedTask, childClosedTask);
            treeStopped = closed[0] && closed[1];

            check(capture is { FailureCode: "cancelled", ExitCode: -1,
                    StandardOutput.Length: 0, StandardError.Length: 0 },
                "real process runner cancellation suppresses partial stdout and stderr");
            check(closed[0], "fixture parent held its pipe until runner cancellation");
            check(closed[1], "fixture descendant held its own pipe until runner cancellation");

            using var controlDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var control = await runner.RunAsync(pin,
                CreateFixtureStartInfo(pin, "--process-tree-control-fixture", nonce), controlDeadline.Token);
            check(control.FailureCode is null && control.ExitCode == 0 &&
                  control.StandardOutput == $"tree-control:{nonce}{Environment.NewLine}" &&
                  control.StandardError.Length == 0,
                "the same process runner completes a harmless positive control after cancellation");
        }
        finally
        {
            startup.Cancel();
            cancellation.Cancel();
            if (!treeStopped)
            {
                // Only the private fixture endpoints can receive a release byte. This is
                // failure cleanup, never part of the successful tree-stop assertion.
                await Task.WhenAll(ReleaseFixturePipeAsync(parentPipe), ReleaseFixturePipeAsync(childPipe));
            }

            if (run is not null)
            {
                try { await run.WaitAsync(CleanupTimeout); }
                catch (Exception exception) when (exception is TimeoutException or OperationCanceledException or
                    IOException or InvalidOperationException or ObjectDisposedException)
                {
                    // Both fixture helpers independently have a bounded lifetime; do not
                    // attempt to kill an unverified PID during cleanup.
                }
            }
        }
    }

    internal static async Task<int> RunParentFixtureAsync(
        string nonce, string parentPipeName, string childPipeName)
    {
        using var deadline = new CancellationTokenSource(FixtureTimeout);
        var hostPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("The managed fixture host is unavailable.");
        var expectedHostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (!Path.IsPathFullyQualified(hostPath) ||
            !string.Equals(Path.GetFileName(hostPath), expectedHostName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The fixture must run under the pinned dotnet host.");
        var childStartInfo = new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath()
        };
        childStartInfo.ArgumentList.Add(typeof(ProcessTreeCancellationTests).Assembly.Location);
        childStartInfo.ArgumentList.Add("--process-tree-leaf-fixture");
        childStartInfo.ArgumentList.Add(childPipeName);

        using var child = Process.Start(childStartInfo)
            ?? throw new InvalidOperationException("Could not start the inert fixture child.");

        // The parent emits partial output before reporting ready. The test will assert
        // cancellation discards this capture rather than returning it as a result.
        Console.WriteLine($"tree-cancel-output:{nonce}");
        Console.Out.Flush();
        Console.Error.WriteLine($"tree-cancel-error:{nonce}");
        Console.Error.Flush();

        await using var pipe = new NamedPipeClientStream(
            ".", parentPipeName, PipeDirection.InOut, PrivatePipeOptions);
        await pipe.ConnectAsync(deadline.Token);
        await WriteByteAsync(pipe, ParentReady, deadline.Token);
        var released = await ReadByteAsync(pipe, Release, deadline.Token);
        // A normal release can occur only during failed-test cleanup. Until then
        // the pipe stays open and the process remains blocked in its read.
        if (!released)
            return 2;

        await child.WaitForExitAsync(deadline.Token);
        return child.ExitCode;
    }

    internal static async Task<int> RunLeafFixtureAsync(string childPipeName)
    {
        using var deadline = new CancellationTokenSource(FixtureTimeout);
        await using var pipe = new NamedPipeClientStream(
            ".", childPipeName, PipeDirection.InOut, PrivatePipeOptions);
        await pipe.ConnectAsync(deadline.Token);
        await WriteByteAsync(pipe, ChildReady, deadline.Token);
        // Do not voluntarily close or leave this endpoint before a failure-cleanup
        // release or the independent, longer fixture safety deadline.
        return await ReadByteAsync(pipe, Release, deadline.Token) ? 0 : 2;
    }

    internal static int RunControlFixture(string nonce)
    {
        Console.WriteLine($"tree-control:{nonce}");
        return 0;
    }

    private static ProcessStartInfo CreateFixtureStartInfo(DotnetSdkHostPin pin, params string[] arguments)
    {
        // The public SDK probe still creates only the fixed --list-sdks request.
        // This direct internal-runner fixture launches only this test assembly.
        var startInfo = DotnetSdkHostProbe.CreateStartInfo(pin);
        startInfo.ArgumentList.Clear();
        startInfo.ArgumentList.Add(typeof(ProcessTreeCancellationTests).Assembly.Location);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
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

    private static async Task<bool> ReadByteAsync(Stream stream, byte expected, CancellationToken cancellationToken)
    {
        var buffer = new byte[1];
        var count = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
        return count == 1 && buffer[0] == expected;
    }

    private static async Task<bool> VerifyEofAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[1];
        // A zero-byte read is the only successful proof. I/O errors and deadline
        // expiration must fail the fixture, not masquerade as process exit.
        return await stream.ReadAsync(buffer.AsMemory(), cancellationToken) == 0;
    }

    private static async Task ReleaseFixturePipeAsync(NamedPipeServerStream pipe)
    {
        using var deadline = new CancellationTokenSource(CleanupTimeout);
        try
        {
            if (pipe.IsConnected)
                await WriteByteAsync(pipe, Release, deadline.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or
            ObjectDisposedException or InvalidOperationException)
        {
            // The runner may already have closed this fixture pipe.
        }
    }

    private static async Task WriteByteAsync(Stream stream, byte value, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(new byte[] { value }.AsMemory(), cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }
}
