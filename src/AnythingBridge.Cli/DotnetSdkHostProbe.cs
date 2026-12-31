using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace AnythingBridge;

internal sealed class DotnetSdkHostPin
{
    public const long MaximumExecutableBytes = 128L * 1024 * 1024;

    private DotnetSdkHostPin(string executablePath, string sha256)
    {
        ExecutablePath = executablePath;
        Sha256 = sha256;
    }

    internal string ExecutablePath { get; }
    internal string Sha256 { get; }

    internal static bool IsTrustedResolutionDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) return false;
        try
        {
            var canonical = Path.GetFullPath(directory);
            var expected = OperatingSystem.IsLinux() ? "/usr/share/dotnet" :
                OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet") : string.Empty;
            if (expected.Length == 0 || !string.Equals(canonical, expected, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return false;
            var current = new DirectoryInfo(canonical);
            while (current is not null)
            {
                current.Refresh();
                if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                var marker = Path.Combine(current.FullName, "global.json");
                if (File.Exists(marker) || Directory.Exists(marker)) return false;
                current = current.Parent;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return false; }
    }

    // The public entry point never accepts an executable path. Each supported
    // platform has one reviewed system installation location.
    internal static string? DefaultHost()
    {
        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return !string.IsNullOrWhiteSpace(programFiles) && Path.IsPathFullyQualified(programFiles)
                ? Path.Combine(programFiles, "dotnet", "dotnet.exe")
                : null;
        }

        return OperatingSystem.IsLinux() ? "/usr/share/dotnet/dotnet" : null;
    }

    // Kept for Windows-specific acceptance fixtures; scoped inventory uses DefaultHost.
    internal static string? DefaultWindowsHost() => OperatingSystem.IsWindows() ? DefaultHost() : null;

    internal static async Task<DotnetSdkHostPin?> TryCreateAsync(
        string? executablePath,
        string? sha256,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidDigest(sha256) || !TryGetSafeExecutablePath(executablePath, out var fullPath))
            return null;

        var actual = await FingerprintAsync(fullPath, cancellationToken);
        if (actual is null || !FixedTimeHexEquals(actual, sha256!))
            return null;

        return new(fullPath, sha256!.ToLowerInvariant());
    }

    internal async Task<bool> MatchesCurrentAsync(CancellationToken cancellationToken)
    {
        var current = await FingerprintAsync(ExecutablePath, cancellationToken);
        return current is not null && FixedTimeHexEquals(current, Sha256);
    }

    internal static async Task<string?> FingerprintAsync(
        string path, CancellationToken cancellationToken, Action? beforeFinalOpen = null)
    {
        if (!TryGetSafeExecutablePath(path, out var fullPath))
            return null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            LinuxRegularFile.Identity? linuxIdentity = null;
            WindowsRegularFile.Identity? windowsIdentity = null;
            MacOsRegularFile.Identity? macOsIdentity = null;
            long initialLength;
            if (OperatingSystem.IsLinux())
            {
                if (!LinuxRegularFile.TryGetIdentity(fullPath, out var identity) || identity.Length <= 0 ||
                    identity.Length > MaximumExecutableBytes)
                    return null;
                linuxIdentity = identity;
                initialLength = identity.Length;
            }
            else if (OperatingSystem.IsWindows())
            {
                if (!WindowsRegularFile.TryGetIdentity(fullPath, out var identity) || identity.Length <= 0 ||
                    identity.Length > MaximumExecutableBytes)
                    return null;
                windowsIdentity = identity;
                initialLength = identity.Length;
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (!MacOsRegularFile.TryGetIdentity(fullPath, out var identity) || identity.Length <= 0 ||
                    identity.Length > MaximumExecutableBytes)
                    return null;
                macOsIdentity = identity;
                initialLength = identity.Length;
            }
            else
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            beforeFinalOpen?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            byte[] hash;
            await using (var stream = linuxIdentity is { } linux
                             ? LinuxRegularFile.OpenRead(fullPath, linux)
                             : windowsIdentity is { } windows
                                 ? WindowsRegularFile.OpenRead(fullPath, windows)
                                 : MacOsRegularFile.OpenRead(fullPath, macOsIdentity!.Value))
            {
                if (stream.Length != initialLength)
                    return null;
                hash = await SHA256.HashDataAsync(stream, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (stream.Length != initialLength)
                    return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if ((linuxIdentity is { } linuxAfter && !LinuxRegularFile.MatchesPath(fullPath, linuxAfter)) ||
                (windowsIdentity is { } windowsAfter && !WindowsRegularFile.MatchesPath(fullPath, windowsAfter)) ||
                (macOsIdentity is { } macOsAfter && !MacOsRegularFile.MatchesPath(fullPath, macOsAfter)) ||
                !TryGetSafeExecutablePath(fullPath, out _))
                return null;
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static bool TryGetSafeExecutablePath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32_768 || !Path.IsPathFullyQualified(path))
            return false;

        try
        {
            fullPath = Path.GetFullPath(path);
            var executableName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
            if (!string.Equals(Path.GetFileName(fullPath), executableName, StringComparison.OrdinalIgnoreCase))
                return false;
            if (OperatingSystem.IsWindows() && fullPath.StartsWith("\\\\", StringComparison.Ordinal))
                return false;

            var root = Path.GetPathRoot(fullPath);
            if (root is null)
                return false;
            var segments = fullPath[root.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
                return false;

            var current = root;
            for (var index = 0; index < segments.Length; index++)
            {
                current = Path.Combine(current, segments[index]);
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
                if (index < segments.Length - 1 && (attributes & FileAttributes.Directory) == 0)
                    return false;
                if (index == segments.Length - 1 && (attributes & FileAttributes.Directory) != 0)
                    return false;
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool IsValidDigest(string? digest) =>
        digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

    private static bool FixedTimeHexEquals(string left, string right)
    {
        try
        {
            var leftBytes = Convert.FromHexString(left);
            var rightBytes = Convert.FromHexString(right);
            return leftBytes.Length == rightBytes.Length &&
                CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

internal sealed record DotnetSdkProcessCapture(int ExitCode, string StandardOutput, string StandardError, string? FailureCode);

internal interface IDotnetSdkProcessRunner
{
    Task<DotnetSdkProcessCapture> RunAsync(
        DotnetSdkHostPin pin,
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken);
}

internal sealed record DotnetSdkProbeResult(DotnetSdkInventory? Inventory, string? FailureCode)
{
    internal bool Succeeded => Inventory is not null && FailureCode is null;
}

internal sealed record DotnetSdkVersionResult(string? SdkVersion, string? FailureCode)
{
    internal bool Succeeded => SdkVersion is not null && FailureCode is null;
}

/// <summary>Opt-in effective SDK version inspection from the isolated system host directory.</summary>
internal sealed class DotnetSdkVersionProbe
{
    private readonly IDotnetSdkProcessRunner _runner;
    private readonly TimeSpan _timeout;

    internal DotnetSdkVersionProbe(IDotnetSdkProcessRunner? runner = null, TimeSpan? timeout = null)
    {
        _runner = runner ?? new DotnetSdkProcessRunner();
        _timeout = timeout ?? DotnetSdkHostProbe.DefaultTimeout;
        if (_timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    internal async Task<DotnetSdkVersionResult> RunAsync(DotnetSdkHostPin pin, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pin);
        if (!DotnetSdkHostPin.IsTrustedResolutionDirectory(Path.GetDirectoryName(pin.ExecutablePath)))
            return new(null, "unsafe_resolution_directory");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            if (!await pin.MatchesCurrentAsync(timeout.Token)) return new(null, "executable_changed");
            var start = DotnetSdkHostProbe.CreateStartInfo(pin, "--version");
            var capture = await _runner.RunAsync(pin, start, timeout.Token);
            if (capture.FailureCode is not null)
                return new(null, capture.FailureCode == "cancelled" ? (cancellationToken.IsCancellationRequested ? "cancelled" : "timed_out") : capture.FailureCode);
            if (!await pin.MatchesCurrentAsync(timeout.Token)) return new(null, "executable_changed");
            if (capture.ExitCode != 0) return new(null, "command_failed");
            if (capture.StandardOutput.Length > DotnetSdkHostProbe.MaximumCapturedCharacters ||
                capture.StandardError.Length > DotnetSdkHostProbe.MaximumCapturedCharacters) return new(null, "output_limit_exceeded");
            if (capture.StandardError.Length != 0 || !DotnetSdkSemanticVersion.TryParseSingleLine(capture.StandardOutput, out var version))
                return new(null, "invalid_version");
            return new(version, null);
        }
        catch (OperationCanceledException) { return new(null, cancellationToken.IsCancellationRequested ? "cancelled" : "timed_out"); }
    }
}

internal static class DotnetSdkSemanticVersion
{
    internal static bool TryParseSingleLine(string output, out string version)
    {
        version = string.Empty;
        if (output.Length is < 6 or > 128 || output[^1] != '\n' || output.Count(c => c == '\n') != 1) return false;
        var value = output[..^1];
        if (value.EndsWith('\r')) value = value[..^1];
        if (value.Length is < 5 or > 127 || value.Any(c => c > 0x7e || c < 0x21)) return false;
        var parts = value.Split('-', 2);
        var numeric = parts[0].Split('.');
        if (numeric.Length != 3 || numeric.Any(p => p.Length == 0 || p.Length > 9 || p.Any(c => !char.IsAsciiDigit(c)) || p.Length > 1 && p[0] == '0')) return false;
        if (parts.Length == 2 && (parts[1].Length == 0 || parts[1].Length > 64 ||
            parts[1].Split('.').Any(p => p.Length == 0 || p.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))))) return false;
        version = value;
        return true;
    }
}

internal sealed class DotnetSdkHostProbe
{
    internal const int MaximumCapturedCharacters = 16_384;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly IDotnetSdkProcessRunner _runner;
    private readonly TimeSpan _timeout;

    internal DotnetSdkHostProbe(IDotnetSdkProcessRunner? runner = null, TimeSpan? timeout = null)
    {
        _runner = runner ?? new DotnetSdkProcessRunner();
        _timeout = timeout ?? DefaultTimeout;
        if (_timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    internal async Task<DotnetSdkProbeResult> RunAsync(
        DotnetSdkHostPin pin,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pin);
        if (cancellationToken.IsCancellationRequested)
            return Failed("cancelled");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            if (!await pin.MatchesCurrentAsync(timeout.Token))
                return Failed("executable_changed");

            var capture = await _runner.RunAsync(pin, CreateStartInfo(pin), timeout.Token);
            if (capture.FailureCode is not null)
            {
                if (capture.FailureCode == "cancelled")
                    return Failed(cancellationToken.IsCancellationRequested ? "cancelled" : "timed_out");
                return Failed(capture.FailureCode);
            }

            if (!await pin.MatchesCurrentAsync(timeout.Token))
                return Failed("executable_changed");
            if (capture.ExitCode != 0)
                return Failed("command_failed");
            if (capture.StandardOutput.Length > MaximumCapturedCharacters ||
                capture.StandardError.Length > MaximumCapturedCharacters)
                return Failed("output_limit_exceeded");

            try
            {
                return new(DotnetSdkInventory.ParseListSdks(capture.StandardOutput), null);
            }
            catch (FormatException)
            {
                return Failed("invalid_inventory");
            }
        }
        catch (OperationCanceledException)
        {
            return Failed(cancellationToken.IsCancellationRequested ? "cancelled" : "timed_out");
        }
    }

    internal static ProcessStartInfo CreateStartInfo(DotnetSdkHostPin pin)
        => CreateStartInfo(pin, "--list-sdks");

    internal static ProcessStartInfo CreateStartInfo(DotnetSdkHostPin pin, string fixedArgument)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = pin.ExecutablePath,
            WorkingDirectory = Path.GetDirectoryName(pin.ExecutablePath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (fixedArgument is not ("--list-sdks" or "--version")) throw new ArgumentException("Unsupported fixed dotnet operation.", nameof(fixedArgument));
        startInfo.ArgumentList.Add(fixedArgument);
        startInfo.Environment.Clear();
        startInfo.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(pin.ExecutablePath)!;
        startInfo.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        if (OperatingSystem.IsWindows())
        {
            var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windowsDirectory))
                startInfo.Environment["SystemRoot"] = windowsDirectory;
            startInfo.Environment["TEMP"] = Path.GetTempPath();
            startInfo.Environment["TMP"] = Path.GetTempPath();
        }
        else
        {
            startInfo.Environment["TMPDIR"] = Path.GetTempPath();
        }

        return startInfo;
    }

    private static DotnetSdkProbeResult Failed(string failure) => new(null, failure);
}

internal sealed class DotnetSdkProcessRunner : IDotnetSdkProcessRunner
{
    public async Task<DotnetSdkProcessCapture> RunAsync(
        DotnetSdkHostPin pin,
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken)
    {
        if (!await pin.MatchesCurrentAsync(cancellationToken))
            return Failed("executable_changed");
        if (OperatingSystem.IsWindows())
            return await RunWindowsAsync(pin, startInfo, cancellationToken);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return Failed("executable_unavailable");
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or
                                          IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Failed("executable_unavailable");
        }

        process.StandardInput.Close();
        var standardOutput = ReadBoundedAsync(process.StandardOutput, process, cancellationToken);
        var standardError = ReadBoundedAsync(process.StandardError, process, cancellationToken);
        try
        {
            await ProcessTreeStopper.WaitForCompletionAsync(cancellationToken, process.WaitForExitAsync(cancellationToken), standardOutput, standardError);
        }
        catch (DotnetSdkOutputLimitException)
        {
            ProcessTreeStopper.TryKill(process);
            await WaitForExitAfterStopAsync(process);
            return Failed("output_limit_exceeded");
        }
        catch (OperationCanceledException)
        {
            ProcessTreeStopper.TryKill(process);
            await WaitForExitAfterStopAsync(process);
            return Failed("cancelled");
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            ProcessTreeStopper.TryKill(process);
            await WaitForExitAfterStopAsync(process);
            return Failed("command_failed");
        }

        return new(process.ExitCode, await standardOutput, await standardError, null);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<DotnetSdkProcessCapture> RunWindowsAsync(
        DotnetSdkHostPin pin, ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        WindowsOwnedProcess process;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            process = WindowsOwnedProcess.Start(pin.ExecutablePath, startInfo);
        }
        catch (OperationCanceledException) { return Failed("cancelled"); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception or
                                          IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            // Never fall back to a process that has not been admitted to the owned job.
            return Failed("executable_unavailable");
        }

        using (process)
        using (var readCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, process.StopToken))
        {
            void Stop() => _ = process.Terminate();
            var standardOutput = ReadBoundedAsync(process.StandardOutput, Stop, readCancellation.Token);
            var standardError = ReadBoundedAsync(process.StandardError, Stop, readCancellation.Token);
            DotnetSdkProcessCapture capture;
            try
            {
                await ProcessTreeStopper.WaitForCompletionAsync(cancellationToken,
                    process.WaitForExitAsync(cancellationToken), standardOutput, standardError);
                capture = new(process.ExitCode, await standardOutput, await standardError, null);
            }
            catch (DotnetSdkOutputLimitException) { capture = Failed("output_limit_exceeded"); }
            catch (OperationCanceledException) { capture = Failed("cancelled"); }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or Win32Exception)
            { capture = Failed("command_failed"); }

            // Keep the job until root and all descendants have drained, including after leader exit.
            // Never report success or partial output when owned termination cannot be verified.
            return await process.StopAsync() ? capture : Failed("command_failed");
        }
    }

    internal static Task<string> ReadBoundedAsync(
        StreamReader reader,
        Process process,
        CancellationToken cancellationToken)
        => ReadBoundedAsync(reader, () => ProcessTreeStopper.TryKill(process), cancellationToken);

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader,
        Action stop,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var buffer = new char[2048];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
                return output.ToString();
            if (output.Length + read > DotnetSdkHostProbe.MaximumCapturedCharacters)
            {
                stop();
                throw new DotnetSdkOutputLimitException();
            }
            output.Append(buffer, 0, read);
        }
    }

    private static DotnetSdkProcessCapture Failed(string failure) => new(-1, string.Empty, string.Empty, failure);

    private static async Task WaitForExitAfterStopAsync(Process process)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await process.WaitForExitAsync(cleanup.Token);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or
                                          ObjectDisposedException or OperationCanceledException)
        {
            // Cleanup must not block the caller if the child does not exit promptly.
        }
    }
}

internal sealed class DotnetSdkOutputLimitException : Exception;
