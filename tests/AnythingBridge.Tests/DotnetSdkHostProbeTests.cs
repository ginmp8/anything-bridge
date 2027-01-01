using System.Diagnostics;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AnythingBridge;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AnythingBridge.Tests;

internal static class DotnetSdkHostProbeTests
{
    private sealed class FixtureRunner(Func<ProcessStartInfo, CancellationToken, Task<DotnetSdkProcessCapture>> run)
        : IDotnetSdkProcessRunner
    {
        internal int Calls { get; private set; }
        internal ProcessStartInfo? LastStartInfo { get; private set; }

        public async Task<DotnetSdkProcessCapture> RunAsync(
            DotnetSdkHostPin pin,
            ProcessStartInfo startInfo,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastStartInfo = startInfo;
            return await run(startInfo, cancellationToken);
        }
    }

    internal static async Task RunAsync(Action<bool, string> check, bool requireInstalledHost = false)
    {
        var temp = ResolveFixtureDirectory(Path.GetTempPath(), out var aliases);
        if (aliases.Count > 0)
            Console.WriteLine($"SDK fixture temp path resolved link segment(s): {string.Join(", ", aliases)}.");
        var root = Path.Combine(temp, "anything-bridge-dotnet-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var executableName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
            var executable = Path.Combine(root, executableName);
            await File.WriteAllBytesAsync(executable, Encoding.UTF8.GetBytes("fixture dotnet host"));
            var expectedHash = (await File.ReadAllBytesAsync(executable)).ToSha256();
            var pin = await DotnetSdkHostPin.TryCreateAsync(executable, expectedHash);
            check(pin is not null, "absolute dotnet host fixture can be SHA-256 pinned");
            check(await DotnetSdkHostPin.TryCreateAsync(Path.Combine(root, "other.exe"), expectedHash) is null,
                "non-dotnet executable metadata is rejected");
            check(await DotnetSdkHostPin.TryCreateAsync(executable, new string('0', 64)) is null,
                "a mismatched installed-host pin is rejected");
            check(await DotnetSdkHostPin.TryCreateAsync("relative/dotnet.exe", expectedHash) is null,
                "relative executable paths are rejected");
            await VerifyIdentityFingerprintAsync(root, executable, check);
            await VerifyFixtureDirectoryAliasAsync(root, executableName, expectedHash, check);
            if (pin is null)
                return;

            const string sdkOutput = "10.0.201 [C:\\Program Files\\dotnet\\sdk]\r\n";
            var fixtureRunner = new FixtureRunner((_, _) => Task.FromResult(new DotnetSdkProcessCapture(0, sdkOutput, string.Empty, null)));
            var probe = new DotnetSdkHostProbe(fixtureRunner);
            var result = await probe.RunAsync(pin);
            check(result.Succeeded && result.Inventory?.Sdks.Single().Version == "10.0.201",
                "fixed host probe parses the scoped SDK output fixture");
            check(fixtureRunner.LastStartInfo is { UseShellExecute: false, RedirectStandardInput: true, RedirectStandardOutput: true, RedirectStandardError: true } startInfo &&
                startInfo.FileName == executable && startInfo.ArgumentList.SequenceEqual(["--list-sdks"]) &&
                startInfo.Environment.Keys.All(key => key is "DOTNET_ROOT" or "DOTNET_MULTILEVEL_LOOKUP" or
                    "DOTNET_SKIP_FIRST_TIME_EXPERIENCE" or "DOTNET_CLI_TELEMETRY_OPTOUT" or
                    "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE" or "DOTNET_NOLOGO" or "SystemRoot" or "TEMP" or "TMP" or "TMPDIR") &&
                !startInfo.Environment.ContainsKey("PATH") && startInfo.WorkingDirectory == Path.GetDirectoryName(executable),
                "probe uses exact --list-sdks arguments, no shell, and a sanitized environment");

            check(DotnetSdkSemanticVersion.TryParseSingleLine("10.0.201\n", out var parsedVersion) && parsedVersion == "10.0.201" &&
                  DotnetSdkSemanticVersion.TryParseSingleLine("10.0.201-rc.1\r\n", out _) &&
                  !DotnetSdkSemanticVersion.TryParseSingleLine("10.0.201\nextra\n", out _) &&
                  !DotnetSdkSemanticVersion.TryParseSingleLine("10.0.201\n\n", out _) &&
                  !DotnetSdkSemanticVersion.TryParseSingleLine("10.0\n", out _) &&
                  !DotnetSdkSemanticVersion.TryParseSingleLine("10.0.201-" + new string('x', 65) + "\n", out _) &&
                  !DotnetSdkSemanticVersion.TryParseSingleLine("10.0.201\npath\n", out _),
                "version parser accepts one bounded semantic version line and rejects extra output");
            var deniedVersionRunner = new FixtureRunner((_, _) => throw new InvalidOperationException("Untrusted resolution directory must never launch."));
            var deniedVersion = await new DotnetSdkVersionProbe(deniedVersionRunner).RunAsync(pin);
            check(deniedVersion.FailureCode == "unsafe_resolution_directory" && deniedVersionRunner.Calls == 0,
                "version probe rejects a nonstandard caller directory before starting the process");
            var versionStart = DotnetSdkHostProbe.CreateStartInfo(pin, "--version");
            check(versionStart.ArgumentList.SequenceEqual(["--version"]) &&
                  versionStart.WorkingDirectory == Path.GetDirectoryName(executable) && !versionStart.Environment.ContainsKey("PATH"),
                "version probe uses only fixed --version with the pinned host directory and sanitized environment");

            var timeoutRunner = new FixtureRunner(async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new(0, sdkOutput, string.Empty, null);
            });
            var timedOut = await new DotnetSdkHostProbe(timeoutRunner, TimeSpan.FromMilliseconds(30)).RunAsync(pin);
            check(timedOut.FailureCode == "timed_out", "probe timeout cancels a stuck child runner");

            using (var cancellation = new CancellationTokenSource())
            {
                var cancellationRunner = new FixtureRunner(async (_, token) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return new(0, sdkOutput, string.Empty, null);
                });
                var running = new DotnetSdkHostProbe(cancellationRunner, TimeSpan.FromSeconds(2)).RunAsync(pin, cancellation.Token);
                cancellation.CancelAfter(TimeSpan.FromMilliseconds(30));
                var cancelled = await running;
                check(cancelled.FailureCode == "cancelled", "caller cancellation stops the probe");
            }

            var invalidMetadataRunner = new FixtureRunner((_, _) => Task.FromResult(new DotnetSdkProcessCapture(0, "arbitrary output", string.Empty, null)));
            var invalidMetadata = await new DotnetSdkHostProbe(invalidMetadataRunner).RunAsync(pin);
            check(invalidMetadata.FailureCode == "invalid_inventory", "invalid SDK metadata is rejected");

            var outputLimitRunner = new FixtureRunner((_, _) => Task.FromResult(new DotnetSdkProcessCapture(
                0, new string('x', DotnetSdkHostProbe.MaximumCapturedCharacters + 1), string.Empty, null)));
            var outputLimit = await new DotnetSdkHostProbe(outputLimitRunner).RunAsync(pin);
            check(outputLimit.FailureCode == "output_limit_exceeded", "probe rejects oversized stdout and stderr captures");

            var driftRunner = new FixtureRunner((_, _) => Task.FromResult(new DotnetSdkProcessCapture(0, sdkOutput, string.Empty, null)));
            var driftProbe = new DotnetSdkHostProbe(driftRunner);
            await File.WriteAllBytesAsync(executable, Encoding.UTF8.GetBytes("changed dotnet host"));
            var drift = await driftProbe.RunAsync(pin);
            check(drift.FailureCode == "executable_changed" && driftRunner.Calls == 0,
                "host drift is rejected before process launch");

            await File.WriteAllBytesAsync(executable, Encoding.UTF8.GetBytes("fixture dotnet host"));
            pin = await DotnetSdkHostPin.TryCreateAsync(executable, expectedHash);
            if (pin is null)
            {
                check(false, "restored dotnet host fixture can be repinned");
                return;
            }

            var midRunDriftRunner = new FixtureRunner(async (_, _) =>
            {
                await File.WriteAllBytesAsync(executable, Encoding.UTF8.GetBytes("changed during probe"));
                return new(0, sdkOutput, string.Empty, null);
            });
            var midRunDrift = await new DotnetSdkHostProbe(midRunDriftRunner).RunAsync(pin);
            check(midRunDrift.FailureCode == "executable_changed", "host drift during a probe invalidates its result");

            await File.WriteAllBytesAsync(executable, Encoding.UTF8.GetBytes("fixture dotnet host"));
            pin = await DotnetSdkHostPin.TryCreateAsync(executable, expectedHash);
            check(pin is not null, "restored fixture host can be repinned for MCP entrypoint test");
            if (pin is null)
                return;

            using var boundedReader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(
                new string('x', DotnetSdkHostProbe.MaximumCapturedCharacters + 1))));
            using (var unusedProcess = new Process())
            {
                try
                {
                    await DotnetSdkProcessRunner.ReadBoundedAsync(boundedReader, unusedProcess, default);
                    check(false, "process capture reader enforces its output bound");
                }
                catch (DotnetSdkOutputLimitException)
                {
                    check(true, "process capture reader enforces its output bound");
                }
            }
            await VerifyMcpEntryPointAsync(pin, sdkOutput, check);
            await VerifyInstalledHostEntryPointAsync(check, requireInstalledHost);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task VerifyIdentityFingerprintAsync(
        string root, string executable, Action<bool, string> check)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows() &&
            (!OperatingSystem.IsMacOS() || !MacOsRegularFile.IsSupportedArchitecture))
        {
            check(await DotnetSdkHostPin.FingerprintAsync(executable, default) is null,
                "unsupported hosts fail closed for SDK host fingerprinting");
            return;
        }

        var originalBytes = await File.ReadAllBytesAsync(executable);
        var expectedHash = originalBytes.ToSha256();
        var replacement = Path.Combine(root, "replacement-host");
        await File.WriteAllBytesAsync(replacement, Enumerable.Repeat((byte)0x5a, originalBytes.Length).ToArray());
        var heldOriginal = Path.Combine(root, "held-original-host");
        var replaced = await DotnetSdkHostPin.FingerprintAsync(executable, default, () =>
        {
            // Keep the original inode allocated so the replacement cannot
            // inherit its inode on Linux filesystems with immediate reuse.
            File.Move(executable, heldOriginal);
            File.Copy(replacement, executable);
        });
        check(replaced is null, "same-length replacement between identity capture and open is rejected");
        File.Delete(executable);
        File.Move(heldOriginal, executable);
        check((await File.ReadAllBytesAsync(executable)).SequenceEqual(originalBytes),
            "identity replacement fixture restores the original file by move");

        var inPlaceBytes = Enumerable.Repeat((byte)0x3c, originalBytes.Length).ToArray();
        var inPlaceFingerprint = await DotnetSdkHostPin.FingerprintAsync(executable, default,
            () =>
            {
                File.WriteAllBytes(executable, inPlaceBytes);
                if (OperatingSystem.IsMacOS())
                    File.SetLastWriteTimeUtc(executable, DateTime.UtcNow.AddHours(-2));
            });
        var inPlaceRejected = OperatingSystem.IsMacOS()
            ? inPlaceFingerprint is null
            : inPlaceFingerprint is not null &&
              !string.Equals(inPlaceFingerprint, expectedHash, StringComparison.Ordinal) &&
              await DotnetSdkHostPin.TryCreateAsync(executable, expectedHash) is null;
        check(inPlaceRejected,
            "same-size in-place rewrite is rejected by file identity or expected SHA-256");
        await File.WriteAllBytesAsync(executable, originalBytes);

        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            try
            {
                await DotnetSdkHostPin.FingerprintAsync(executable, cancellation.Token);
                check(false, "cancelled SDK host fingerprint propagates cancellation");
            }
            catch (OperationCanceledException)
            {
                check(true, "cancelled SDK host fingerprint propagates cancellation");
            }
        }

        var specialDirectory = Path.Combine(root, "special-hosts");
        Directory.CreateDirectory(specialDirectory);
        var executableName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var link = Path.Combine(specialDirectory, executableName);
        try
        {
            File.CreateSymbolicLink(link, executable);
            check(await DotnetSdkHostPin.FingerprintAsync(link, default) is null,
                "final symlink is rejected by no-follow host identity checks");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Console.WriteLine("SDK final symlink check skipped: test host could not create file links.");
        }
        finally
        {
            if (File.Exists(link)) File.Delete(link);
        }

        if (OperatingSystem.IsLinux())
        {
            var fifoDirectory = Path.Combine(root, "fifo-hosts");
            Directory.CreateDirectory(fifoDirectory);
            var fifo = Path.Combine(fifoDirectory, executableName);
            if (Mkfifo(fifo, Convert.ToUInt32("600", 8)) == 0)
                check(await Task.Run(() => DotnetSdkHostPin.FingerprintAsync(fifo, default)).WaitAsync(TimeSpan.FromSeconds(3)) is null,
                    "FIFO is rejected without waiting for a writer");
            else
                Console.WriteLine("SDK FIFO check skipped: could not create FIFO fixture.");
        }
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int Mkfifo(string path, uint mode);

    // Test inputs may start under an OS-managed alias such as /var on macOS.
    // Resolve it for fixture creation only; production still rejects link paths.
    private static string ResolveFixtureDirectory(string path, out List<string> aliases)
    {
        aliases = [];
        var fullPath = Path.GetFullPath(path);
        for (var attempts = 0; attempts <= 16; attempts++)
        {
            var root = Path.GetPathRoot(fullPath) ?? throw new IOException("Test directory is not rooted.");
            var segments = fullPath[root.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            var resolved = false;
            for (var index = 0; index < segments.Length; index++)
            {
                current = Path.Combine(current, segments[index]);
                var directory = new DirectoryInfo(current);
                if ((directory.Attributes & FileAttributes.ReparsePoint) == 0)
                    continue;
                var target = directory.ResolveLinkTarget(returnFinalTarget: true) ??
                    throw new IOException("Could not resolve test directory link.");
                aliases.Add(directory.Name);
                fullPath = Path.GetFullPath(Path.Combine([target.FullName, .. segments[(index + 1)..]]));
                resolved = true;
                break;
            }
            if (!resolved)
                return current;
        }
        throw new IOException("Too many links in test directory.");
    }

    private static async Task VerifyFixtureDirectoryAliasAsync(
        string root, string executableName, string expectedHash, Action<bool, string> check)
    {
        var physical = Path.Combine(root, "physical");
        Directory.CreateDirectory(physical);
        File.Copy(Path.Combine(root, executableName), Path.Combine(physical, executableName));
        var alias = Path.Combine(root, "alias");
        try
        {
            Directory.CreateSymbolicLink(alias, physical);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Console.WriteLine("SDK directory-link check skipped: test host could not create a symlink.");
            return;
        }

        try
        {
            check(await DotnetSdkHostPin.TryCreateAsync(Path.Combine(alias, executableName), expectedHash) is null,
                "a real SDK host path through a symlink remains denied");
            var canonical = ResolveFixtureDirectory(alias, out var aliases);
            check(aliases.Contains("alias") &&
                  await DotnetSdkHostPin.TryCreateAsync(Path.Combine(canonical, executableName), expectedHash) is not null,
                "the fixture resolves its own directory alias before pinning");
        }
        finally
        {
            Directory.Delete(alias);
        }
    }

    private static async Task VerifyMcpEntryPointAsync(
        DotnetSdkHostPin pin,
        string sdkOutput,
        Action<bool, string> check)
    {
        var runner = new FixtureRunner((_, _) => Task.FromResult(new DotnetSdkProcessCapture(0, sdkOutput, string.Empty, null)));
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var serverInput = clientToServer.Reader.AsStream(leaveOpen: true);
        var serverOutput = serverToClient.Writer.AsStream(leaveOpen: true);
        var clientInput = serverToClient.Reader.AsStream(leaveOpen: true);
        var clientOutput = clientToServer.Writer.AsStream(leaveOpen: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "Dotnet SDK fixture", Version = "0.1" },
            ToolCollection = new() { DotnetSdkProbeMcp.CreateTool(pin, new DotnetSdkHostProbe(runner)) }
        };
        await using var server = McpServer.Create(new StreamServerTransport(serverInput, serverOutput, "dotnet-sdk-fixture"), options);
        var serverTask = server.RunAsync(deadline.Token);
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(clientOutput, clientInput), cancellationToken: deadline.Token);
            var tools = await client.ListToolsAsync(cancellationToken: deadline.Token);
            check(tools.Count == 1 && tools[0].Name == DotnetSdkProbeMcp.ToolName,
                "MCP advertises one fixed dotnet SDK inventory tool");

            var rejected = await client.CallToolAsync(
                DotnetSdkProbeMcp.ToolName,
                new Dictionary<string, object?> { ["executable"] = "caller-controlled" },
                cancellationToken: deadline.Token);
            check(rejected.IsError == true && runner.Calls == 0,
                "MCP rejects caller-supplied executable or arguments");

            var accepted = await client.CallToolAsync(DotnetSdkProbeMcp.ToolName, cancellationToken: deadline.Token);
            check(accepted.IsError != true && accepted.StructuredContent?.GetProperty("inventory").GetProperty("sdks")[0]
                    .GetProperty("version").GetString() == "10.0.201" && runner.Calls == 1,
                "MCP invocation runs only the locally pinned fixture operation");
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
                // Expected test shutdown.
            }
            await clientToServer.Reader.CompleteAsync();
            await clientToServer.Writer.CompleteAsync();
            await serverToClient.Reader.CompleteAsync();
            await serverToClient.Writer.CompleteAsync();
            await serverInput.DisposeAsync();
            await serverOutput.DisposeAsync();
            await clientInput.DisposeAsync();
            await clientOutput.DisposeAsync();
        }
    }

    private static async Task VerifyInstalledHostEntryPointAsync(
        Action<bool, string> check,
        bool requireInstalledHost)
    {
        var installed = DotnetSdkHostPin.DefaultHost();
        if (installed is null || !File.Exists(installed))
        {
            if (requireInstalledHost)
                check(false, "required real .NET stdio smoke needs the supported standard local host");
            else
                Console.WriteLine("Real .NET stdio smoke skipped: no supported standard local .NET host is available.");
            return;
        }

        check(OperatingSystem.IsLinux()
                ? installed == "/usr/share/dotnet/dotnet" && LinuxRegularFile.IsRegularPath(installed)
                : OperatingSystem.IsWindows(),
            "actual host resolves to the fixed Windows or physical Linux system path");

        var assembly = typeof(BridgeCommand).Assembly.Location;
        var sha256 = (await File.ReadAllBytesAsync(installed)).ToSha256();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(params string[] arguments)
        {
            var start = new ProcessStartInfo(installed)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add(assembly);
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start fixture.");
            var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            return (process.ExitCode, await stdout, await stderr);
        }

        var missing = await RunCliAsync("serve-dotnet-sdk-inventory");
        check(missing.ExitCode == 2 && string.IsNullOrEmpty(missing.Stdout) &&
            missing.Stderr.Contains("Usage: anything serve-dotnet-sdk-inventory", StringComparison.Ordinal),
            "real CLI denies a missing host pin before starting MCP");
        var malformed = await RunCliAsync("serve-dotnet-sdk-inventory", "not-a-digest", "--confirm");
        check(malformed.ExitCode == 2 && string.IsNullOrEmpty(malformed.Stdout) &&
            malformed.Stderr.Contains("Usage: anything serve-dotnet-sdk-inventory", StringComparison.Ordinal),
            "real CLI denies a malformed host pin before starting MCP");

        var wrongPin = await RunCliAsync("serve-dotnet-sdk-inventory", new string('0', 64), "--confirm");
        check(wrongPin.ExitCode == 2 && string.IsNullOrEmpty(wrongPin.Stdout) &&
            wrongPin.Stderr.Contains("SHA-256 does not match", StringComparison.Ordinal),
            "real CLI refuses a wrong host pin before starting MCP");

        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Command = installed,
            Arguments = [assembly, "serve-dotnet-sdk-inventory", sha256, "--confirm"],
            InheritEnvironmentVariables = false
        }), cancellationToken: deadline.Token);
        var tools = await client.ListToolsAsync(cancellationToken: deadline.Token);
        check(tools.Count == 1 && tools[0].Name == DotnetSdkProbeMcp.ToolName,
            "real standard-host CLI exposes only SDK inventory over stdio");
        var result = await client.CallToolAsync(DotnetSdkProbeMcp.ToolName, cancellationToken: deadline.Token);
        check(result.IsError != true && result.StructuredContent?.GetProperty("inventory").GetProperty("sdks")
                .GetArrayLength() > 0,
            "real standard SDK host returns an installed SDK through the official MCP stdio client");
    }

    private static string ToSha256(this byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
