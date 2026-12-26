using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AnythingBridge;

internal sealed class CommandSchemaInspectionException(string code) : Exception(code)
{
    internal string Code { get; } = code;
}

/// <summary>Runs only an explicitly approved, pinned help or version probe.</summary>
internal static class CommandSchemaCaptureRunner
{
    internal static readonly TimeSpan MaximumProcessDuration = TimeSpan.FromSeconds(8);
    internal const int MaximumOutputCharacters = CommandSchemaInventory.MaximumHelpCharacters;
    private static readonly TimeSpan OverallDuration = TimeSpan.FromSeconds(25);

    internal static Task<CommandSchemaCapture> CaptureHelpAsync(
        string executablePath,
        string expectedSha256,
        IReadOnlyList<string> arguments,
        bool operatorApproved,
        CancellationToken cancellationToken = default)
    {
        if (!operatorApproved)
            throw new CommandSchemaInspectionException("inspection-consent-required");
        if (!CommandExecutableDiscovery.IsSha256(expectedSha256) || !IsHelpArguments(arguments, out var commandPath))
            throw new CommandSchemaInspectionException("inspection-arguments-invalid");
        return CaptureAsync(executablePath, expectedSha256, "help", arguments, commandPath, cancellationToken);
    }

    internal static Task<CommandSchemaCapture> CaptureVersionAsync(
        string executablePath,
        string expectedSha256,
        bool operatorApproved,
        CancellationToken cancellationToken = default)
    {
        if (!operatorApproved)
            throw new CommandSchemaInspectionException("inspection-consent-required");
        if (!CommandExecutableDiscovery.IsSha256(expectedSha256))
            throw new CommandSchemaInspectionException("inspection-pin-invalid");
        return CaptureAsync(executablePath, expectedSha256, "version", ["--version"], [], cancellationToken);
    }

    private static async Task<CommandSchemaCapture> CaptureAsync(
        string executablePath,
        string expectedSha256,
        string kind,
        IReadOnlyList<string> arguments,
        IReadOnlyList<string> commandPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || executablePath.Length > GhDiscovery.MaximumPathLength ||
            !Path.IsPathFullyQualified(executablePath))
            throw new CommandSchemaInspectionException("executable-path-invalid");

        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overall.CancelAfter(OverallDuration);
        try
        {
            var identity = await CommandExecutableDiscovery.InspectAsync(executablePath, overall.Token);
            if (identity is null)
                throw new CommandSchemaInspectionException("executable-unavailable");
            if (!string.Equals(identity.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new CommandSchemaInspectionException("executable-pin-mismatch");

            var expectedUsagePrefix = kind == "help" && arguments[^1] == "-h" &&
                GitExecutablePin.IsDefaultHostPath(identity.ExecutablePath)
                ? "usage: git " + string.Join(' ', commandPath)
                : null;
            var outputs = await RunBoundedAsync(
                identity.ExecutablePath, arguments, expectedUsagePrefix, overall.Token);
            var after = await CommandExecutableDiscovery.InspectAsync(identity.ExecutablePath, overall.Token);
            if (after is null || !SameIdentity(identity, after))
                throw new CommandSchemaInspectionException("executable-changed-during-inspection");

            var output = outputs.StandardOutput.Length > 0 ? outputs.StandardOutput : outputs.StandardError;
            output = kind == "help" ? output.TrimEnd('\r', '\n') : output.Trim();
            if (output.Length == 0 || kind == "version" &&
                (output.Length > 128 || output.Any(char.IsControl)))
                throw new CommandSchemaInspectionException("inspection-output-invalid");

            return new CommandSchemaCapture(
                1,
                kind,
                "approved-local-inspection",
                identity,
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                arguments.ToArray(),
                commandPath.ToArray(),
                kind == "help" ? output : null,
                kind == "version" ? output : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new CommandSchemaInspectionException("inspection-deadline-exceeded");
        }
    }

    private static async Task<(string StandardOutput, string StandardError)> RunBoundedAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? expectedUsagePrefix,
        CancellationToken cancellationToken)
    {
        var temporaryRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-help-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryRoot);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temporaryRoot,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            var startInfo = CreateStartInfo(executablePath, temporaryRoot);
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);

            using var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                    throw new CommandSchemaInspectionException("inspection-start-failed");
            }
            catch (CommandSchemaInspectionException)
            {
                throw;
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
                                              IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                throw new CommandSchemaInspectionException("inspection-start-failed");
            }

            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(MaximumProcessDuration);
            var standardOutput = ReadBoundedAsync(process.StandardOutput, process, timeout.Token);
            var standardError = ReadBoundedAsync(process.StandardError, process, timeout.Token);
            try
            {
                await ProcessTreeStopper.WaitForCompletionAsync(timeout.Token, process.WaitForExitAsync(timeout.Token), standardOutput, standardError);
            }
            catch (OutputLimitException)
            {
                ProcessTreeStopper.TryKill(process);
                await WaitForExitAfterStopAsync(process);
                throw new CommandSchemaInspectionException("inspection-output-limit-exceeded");
            }
            catch (OperationCanceledException)
            {
                ProcessTreeStopper.TryKill(process);
                await WaitForExitAfterStopAsync(process);
                throw;
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
            {
                ProcessTreeStopper.TryKill(process);
                await WaitForExitAfterStopAsync(process);
                throw new CommandSchemaInspectionException("inspection-command-failed");
            }

            var output = await standardOutput;
            var error = await standardError;
            var allowedGitUsageFailure = process.ExitCode == 129 && expectedUsagePrefix is not null &&
                (output.StartsWith(expectedUsagePrefix, StringComparison.Ordinal) ||
                 error.StartsWith(expectedUsagePrefix, StringComparison.Ordinal));
            if (process.ExitCode != 0 && !allowedGitUsageFailure)
                throw new CommandSchemaInspectionException("inspection-command-failed");
            return (output, error);
        }
        finally
        {
            try { Directory.Delete(temporaryRoot, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static ProcessStartInfo CreateStartInfo(string executablePath, string temporaryRoot)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = temporaryRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        startInfo.Environment.Clear();
        startInfo.Environment["HOME"] = temporaryRoot;
        startInfo.Environment["DOTNET_CLI_HOME"] = temporaryRoot;
        startInfo.Environment["XDG_CONFIG_HOME"] = Path.Combine(temporaryRoot, "config");
        startInfo.Environment["XDG_DATA_HOME"] = Path.Combine(temporaryRoot, "data");
        startInfo.Environment["XDG_CACHE_HOME"] = Path.Combine(temporaryRoot, "cache");
        startInfo.Environment["TMPDIR"] = temporaryRoot;
        startInfo.Environment["TEMP"] = temporaryRoot;
        startInfo.Environment["TMP"] = temporaryRoot;
        startInfo.Environment["NO_COLOR"] = "1";
        // Framework-dependent apphosts can use the active installed runtime even when
        // it is not globally registered (for example, setup-dotnet on macOS CI).
        // Derive the root from this running process, never from ambient caller variables.
        var dotnetRoot = Path.GetFullPath(Path.Combine(
            System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        if (File.Exists(Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")))
            startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        if (OperatingSystem.IsWindows())
        {
            startInfo.Environment["USERPROFILE"] = temporaryRoot;
            startInfo.Environment["APPDATA"] = Path.Combine(temporaryRoot, "roaming");
            startInfo.Environment["LOCALAPPDATA"] = Path.Combine(temporaryRoot, "local");
            var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windowsDirectory))
                startInfo.Environment["SystemRoot"] = windowsDirectory;
        }
        else
        {
            startInfo.Environment["LANG"] = "C.UTF-8";
            startInfo.Environment["LC_ALL"] = "C.UTF-8";
        }
        return startInfo;
    }

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader,
        Process process,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var buffer = new char[2048];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
                return output.ToString();
            if (output.Length + read > MaximumOutputCharacters)
            {
                ProcessTreeStopper.TryKill(process);
                throw new OutputLimitException();
            }
            output.Append(buffer, 0, read);
        }
    }

    private static bool IsHelpArguments(IReadOnlyList<string>? arguments, out string[] commandPath)
    {
        commandPath = [];
        if (arguments is null || arguments.Count is < 1 or > 32 || arguments[^1] is not ("--help" or "-h" or "-?"))
            return false;
        if (arguments.Take(arguments.Count - 1).Any(item => item.Length is < 1 or > 64 ||
                !char.IsAsciiLetter(item[0]) || item.Any(character =>
                    !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.'))))
            return false;
        commandPath = arguments.Take(arguments.Count - 1).ToArray();
        return commandPath.Length <= 8;
    }

    private static bool SameIdentity(CommandExecutableIdentity left, CommandExecutableIdentity right) =>
        string.Equals(left.ExecutablePath, right.ExecutablePath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
        string.Equals(left.Sha256, right.Sha256, StringComparison.OrdinalIgnoreCase);

    private static async Task WaitForExitAfterStopAsync(Process process)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await process.WaitForExitAsync(cleanup.Token); }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
                                          ObjectDisposedException or OperationCanceledException)
        {
            // Cleanup remains bounded if a child does not exit promptly.
        }
    }

    private sealed class OutputLimitException : Exception;
}
