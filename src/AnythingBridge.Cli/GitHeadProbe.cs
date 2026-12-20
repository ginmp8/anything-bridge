using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace AnythingBridge;

internal sealed class GitExecutablePin
{
    internal const long MaximumExecutableBytes = 128L * 1024 * 1024;

    private GitExecutablePin(string executablePath, string sha256)
    {
        ExecutablePath = executablePath;
        Sha256 = sha256;
    }

    internal string ExecutablePath { get; }
    internal string Sha256 { get; }

    internal static string? DefaultWindowsHost()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return !string.IsNullOrWhiteSpace(programFiles) && Path.IsPathFullyQualified(programFiles)
            ? Path.Combine(programFiles, "Git", "cmd", "git.exe")
            : null;
    }

    internal static async Task<GitExecutablePin?> TryCreateDefaultWindowsAsync(
        string? sha256,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows() || !IsValidDigest(sha256) ||
            !TryGetSafeDefaultPath(out var fullPath))
            return null;

        var actual = await FingerprintAsync(fullPath, cancellationToken);
        return actual is not null && FixedTimeHexEquals(actual, sha256!)
            ? new GitExecutablePin(fullPath, sha256!.ToLowerInvariant())
            : null;
    }

    internal async Task<bool> MatchesCurrentAsync(CancellationToken cancellationToken)
    {
        var current = await FingerprintAsync(ExecutablePath, cancellationToken);
        return current is not null && FixedTimeHexEquals(current, Sha256);
    }

    private static bool TryGetSafeDefaultPath(out string fullPath)
    {
        fullPath = string.Empty;
        var expected = DefaultWindowsHost();
        if (expected is null)
            return false;

        try
        {
            fullPath = Path.GetFullPath(expected);
            if (!string.Equals(Path.TrimEndingDirectorySeparator(fullPath),
                    Path.TrimEndingDirectorySeparator(expected), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(fullPath), "git.exe", StringComparison.OrdinalIgnoreCase))
                return false;

            var root = Path.GetPathRoot(fullPath);
            if (root is null || root.StartsWith("\\\\", StringComparison.Ordinal) ||
                new DriveInfo(root).DriveType != DriveType.Fixed)
                return false;

            var current = root;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return false;
            foreach (var segment in fullPath[root.Length..].Split(
                         [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
                if (!string.Equals(current, fullPath, StringComparison.OrdinalIgnoreCase) &&
                    (attributes & FileAttributes.Directory) == 0)
                    return false;
                if (string.Equals(current, fullPath, StringComparison.OrdinalIgnoreCase) &&
                    (attributes & FileAttributes.Directory) != 0)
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

    private static async Task<string?> FingerprintAsync(string path, CancellationToken cancellationToken)
    {
        if (!TryGetSafeDefaultPath(out var fullPath) ||
            !string.Equals(path, fullPath, StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var executable = new FileInfo(fullPath);
            executable.Refresh();
            var initialLength = executable.Length;
            if (!executable.Exists || initialLength <= 0 || initialLength > MaximumExecutableBytes)
                return null;

            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != initialLength)
                return null;

            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            executable.Refresh();
            if (!executable.Exists || executable.Length != initialLength || !TryGetSafeDefaultPath(out var currentPath) ||
                !string.Equals(currentPath, fullPath, StringComparison.OrdinalIgnoreCase))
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

internal static class GitRepositoryRoot
{
    private const int MaximumHeadBytes = 1024;
    private const int MaximumConfigBytes = 64 * 1024;
    private const int MaximumGitMetadataEntries = 100_000;

    internal static bool TryValidate(
        string? path,
        out string canonicalPath,
        CancellationToken cancellationToken = default)
    {
        canonicalPath = string.Empty;
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) ||
            path.Length > 32_768 || !Path.IsPathFullyQualified(path))
            return false;

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (!string.Equals(Path.TrimEndingDirectorySeparator(path),
                    Path.TrimEndingDirectorySeparator(fullPath), StringComparison.OrdinalIgnoreCase))
                return false;

            var driveRoot = Path.GetPathRoot(fullPath);
            if (driveRoot is null || driveRoot.Length != 3 || driveRoot[1] != ':' ||
                fullPath.StartsWith("\\\\", StringComparison.Ordinal) ||
                string.Equals(fullPath, driveRoot, StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(driveRoot).DriveType != DriveType.Fixed || !IsNormalDirectory(driveRoot))
                return false;

            var current = driveRoot;
            foreach (var segment in fullPath[driveRoot.Length..].Split(
                         [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                current = Path.Combine(current, segment);
                if (!IsNormalDirectory(current))
                    return false;
            }

            var gitDirectory = Path.Combine(fullPath, ".git");
            if (!IsNormalDirectory(gitDirectory) || !HasNoReparsePoints(gitDirectory, cancellationToken) ||
                !IsNormalFile(Path.Combine(gitDirectory, "HEAD")) ||
                !HasNoExternalConfigIncludes(Path.Combine(gitDirectory, "config"), cancellationToken) ||
                HasEntry(Path.Combine(gitDirectory, "config.worktree")) ||
                HasEntry(Path.Combine(gitDirectory, "commondir")))
                return false;

            var objects = Path.Combine(gitDirectory, "objects");
            if (!IsNormalDirectory(objects))
                return false;

            var objectInfo = Path.Combine(objects, "info");
            if (HasEntry(objectInfo) && !IsNormalDirectory(objectInfo))
                return false;
            if (HasEntry(Path.Combine(objectInfo, "alternates")))
                return false;

            var packedRefs = Path.Combine(gitDirectory, "packed-refs");
            if (HasEntry(packedRefs) && !IsNormalFile(packedRefs))
                return false;

            if (!TryValidateHead(gitDirectory, cancellationToken))
                return false;

            canonicalPath = fullPath;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool TryValidateHead(string gitDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var headPath = Path.Combine(gitDirectory, "HEAD");
        using var stream = new FileStream(headPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaximumHeadBytes)
            return false;

        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        cancellationToken.ThrowIfCancellationRequested();
        var contents = Encoding.ASCII.GetString(bytes).TrimEnd('\r', '\n');
        if (contents.Contains('\r') || contents.Contains('\n'))
            return false;

        if (IsObjectId(contents))
            return true;

        const string prefix = "ref: refs/heads/";
        if (!contents.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        var branch = contents[prefix.Length..];
        var segments = branch.Split('/');
        if (segments.Length == 0 || segments.Any(segment => !IsSafeRefSegment(segment)))
            return false;

        var current = Path.Combine(gitDirectory, "refs");
        if (!TryGetAttributes(current, out var attributes))
            return true;
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            return false;

        for (var index = 0; index < segments.Length; index++)
        {
            current = Path.Combine(current, segments[index]);
            if (!TryGetAttributes(current, out attributes))
                return true;

            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            var isLast = index == segments.Length - 1;
            if (isLast == ((attributes & FileAttributes.Directory) != 0))
                return false;
        }

        return true;
    }

    private static bool HasNoExternalConfigIncludes(string configPath, CancellationToken cancellationToken)
    {
        if (!IsNormalFile(configPath))
            return false;

        using var stream = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaximumConfigBytes)
            return false;

        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        cancellationToken.ThrowIfCancellationRequested();
        return Encoding.ASCII.GetString(bytes).IndexOf("include", StringComparison.OrdinalIgnoreCase) < 0;
    }

    private static bool IsSafeRefSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment) || segment is "." or ".." || segment[0] == '.' ||
            segment[^1] == '.' || segment.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
            segment.Contains("@{", StringComparison.Ordinal))
            return false;

        foreach (var character in segment)
        {
            if (char.IsControl(character) ||
                (character is ' ' or '~' or '^' or ':' or '?' or '*' or '[' or '\\' or '<' or '>' or '"' or '|'))
                return false;
        }

        return true;
    }

    private static bool IsObjectId(string value) =>
        (value.Length is 40 or 64) && value.All(Uri.IsHexDigit);

    private static bool IsNormalDirectory(string path) =>
        TryGetAttributes(path, out var attributes) &&
        (attributes & FileAttributes.Directory) != 0 &&
        (attributes & FileAttributes.ReparsePoint) == 0;

    private static bool HasNoReparsePoints(string root, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var entries = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++entries > MaximumGitMetadataEntries)
                    return false;

                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push(entry);
            }
        }

        return true;
    }

    private static bool IsNormalFile(string path) =>
        TryGetAttributes(path, out var attributes) &&
        (attributes & FileAttributes.Directory) == 0 &&
        (attributes & FileAttributes.ReparsePoint) == 0;

    private static bool HasEntry(string path) => TryGetAttributes(path, out _);

    private static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }
}

internal sealed record GitHeadProcessCapture(int ExitCode, string StandardOutput, string StandardError, string? FailureCode);

internal enum GitProbeOperation
{
    HeadCommit,
    StagedChanges,
    RecentFirstParentCommits
}

internal interface IGitHeadProcessRunner
{
    Task<GitHeadProcessCapture> RunAsync(
        GitExecutablePin pin,
        string repositoryRoot,
        GitProbeOperation operation,
        CancellationToken cancellationToken);
}

internal sealed record GitHeadProbeResult(string? CommitObjectId, string? FailureCode)
{
    internal bool Succeeded => CommitObjectId is not null && FailureCode is null;
}

internal sealed record GitStagedChangesProbeResult(bool? HasStagedChanges, string? FailureCode)
{
    internal bool Succeeded => HasStagedChanges is not null && FailureCode is null;
}

internal sealed record GitRecentFirstParentCommitsProbeResult(
    IReadOnlyList<string>? CommitObjectIds,
    string? FailureCode)
{
    internal bool Succeeded => CommitObjectIds is not null && FailureCode is null;
}

internal sealed class GitHeadProbe
{
    internal const int MaximumCapturedCharacters = 512;
    internal const int MaximumRecentFirstParentCommitIds = 5;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly IGitHeadProcessRunner _runner;
    private readonly TimeSpan _timeout;

    internal GitHeadProbe(IGitHeadProcessRunner? runner = null, TimeSpan? timeout = null)
    {
        _runner = runner ?? new GitHeadProcessRunner();
        _timeout = timeout ?? DefaultTimeout;
        if (_timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    internal async Task<GitHeadProbeResult> RunAsync(
        GitExecutablePin pin,
        string? repositoryRoot,
        CancellationToken cancellationToken = default)
    {
        var capture = await CaptureAsync(pin, repositoryRoot, GitProbeOperation.HeadCommit, cancellationToken);
        if (capture.FailureCode is { } failure)
            return new(null, failure);
        if (capture.ExitCode != 0 || capture.StandardError.Length != 0)
            return new(null, "command_failed");

        var commitObjectId = ParseObjectIdLine(capture.StandardOutput);
        return commitObjectId is null ? new(null, "invalid_commit_id") : new(commitObjectId, null);
    }

    internal async Task<GitStagedChangesProbeResult> RunStagedChangesAsync(
        GitExecutablePin pin,
        string? repositoryRoot,
        CancellationToken cancellationToken = default) =>
        InterpretStagedChangesCapture(
            await CaptureAsync(pin, repositoryRoot, GitProbeOperation.StagedChanges, cancellationToken));

    internal async Task<GitRecentFirstParentCommitsProbeResult> RunRecentFirstParentCommitsAsync(
        GitExecutablePin pin,
        string? repositoryRoot,
        CancellationToken cancellationToken = default) =>
        InterpretRecentFirstParentCommitsCapture(
            await CaptureAsync(pin, repositoryRoot, GitProbeOperation.RecentFirstParentCommits, cancellationToken));

    internal static GitStagedChangesProbeResult InterpretStagedChangesCapture(GitHeadProcessCapture capture)
    {
        if (capture.FailureCode is { } failure)
            return new(null, failure);
        if (capture.StandardOutput.Length != 0 || capture.StandardError.Length != 0)
            return new(null, "command_failed");

        // The quiet diff exit status is the result; an execution failure is not "no changes".
        return capture.ExitCode switch
        {
            0 => new(false, null),
            1 => new(true, null),
            _ => new(null, "command_failed")
        };
    }

    internal static GitRecentFirstParentCommitsProbeResult InterpretRecentFirstParentCommitsCapture(
        GitHeadProcessCapture capture)
    {
        if (capture.FailureCode is { } failure)
            return new(null, failure);
        if (capture.ExitCode != 0 || capture.StandardError.Length != 0)
            return new(null, "command_failed");
        if (capture.StandardOutput.Length == 0)
            return new(Array.Empty<string>(), null);

        if (!capture.StandardOutput.EndsWith('\n'))
            return new(null, "invalid_commit_list");

        var lines = capture.StandardOutput[..^1].Split('\n');
        if (lines.Length is 0 or > MaximumRecentFirstParentCommitIds)
            return new(null, "invalid_commit_list");

        var commitObjectIds = new List<string>(lines.Length);
        foreach (var rawLine in lines)
        {
            var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
            if (line.Length is not (40 or 64) || !line.All(Uri.IsHexDigit))
                return new(null, "invalid_commit_id");
            commitObjectIds.Add(line.ToLowerInvariant());
        }

        return new(commitObjectIds, null);
    }

    private async Task<GitHeadProcessCapture> CaptureAsync(
        GitExecutablePin pin,
        string? repositoryRoot,
        GitProbeOperation operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pin);
        if (cancellationToken.IsCancellationRequested)
            return CaptureFailed("cancelled");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            if (!GitRepositoryRoot.TryValidate(repositoryRoot, out var canonicalRoot, timeout.Token))
                return CaptureFailed("repository_rejected");

            if (!await pin.MatchesCurrentAsync(timeout.Token))
                return CaptureFailed("executable_changed");

            var capture = await _runner.RunAsync(pin, canonicalRoot, operation, timeout.Token);
            if (capture.FailureCode is { } failure)
                return failure == "cancelled"
                    ? CaptureFailed(cancellationToken.IsCancellationRequested ? "cancelled" : "timed_out")
                    : CaptureFailed(failure);

            if (!await pin.MatchesCurrentAsync(timeout.Token))
                return CaptureFailed("executable_changed");
            if (capture.StandardOutput.Length > MaximumCapturedCharacters ||
                capture.StandardError.Length > MaximumCapturedCharacters)
                return CaptureFailed("output_limit_exceeded");

            return capture;
        }
        catch (OperationCanceledException)
        {
            return CaptureFailed(cancellationToken.IsCancellationRequested ? "cancelled" : "timed_out");
        }
    }

    internal static ProcessStartInfo CreateStartInfo(
        GitExecutablePin pin,
        string repositoryRoot,
        GitProbeOperation operation = GitProbeOperation.HeadCommit)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = pin.ExecutablePath,
            WorkingDirectory = repositoryRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var argument in new[] { "-C", repositoryRoot, "--no-pager", "--no-optional-locks" })
            startInfo.ArgumentList.Add(argument);
        string[] fixedArguments = operation switch
        {
            GitProbeOperation.HeadCommit => ["rev-parse", "--verify", "HEAD^{commit}"],
            // Git for Windows maps /dev/null to NUL; do not use a configured diff order file.
            GitProbeOperation.StagedChanges =>
                ["-c", "core.fsmonitor=", "diff-index", "--cached", "--quiet", "--no-ext-diff",
                    "--no-textconv", "--ignore-submodules=all", "-O/dev/null", "HEAD", "--"],
            GitProbeOperation.RecentFirstParentCommits =>
                ["rev-list", "--first-parent", $"--max-count={MaximumRecentFirstParentCommitIds}", "HEAD", "--"],
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        foreach (var argument in fixedArguments)
            startInfo.ArgumentList.Add(argument);

        startInfo.Environment.Clear();
        var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(windowsDirectory))
            startInfo.Environment["SystemRoot"] = windowsDirectory;
        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
        startInfo.Environment["GIT_CONFIG_SYSTEM"] = "NUL";
        startInfo.Environment["GIT_DIR"] = Path.Combine(repositoryRoot, ".git");
        startInfo.Environment["GIT_WORK_TREE"] = repositoryRoot;
        startInfo.Environment["GIT_PAGER"] = "cat";
        startInfo.Environment["PAGER"] = "cat";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        startInfo.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        startInfo.Environment["GIT_NO_LAZY_FETCH"] = "1";
        startInfo.Environment["GIT_ALLOW_PROTOCOL"] = string.Empty;
        startInfo.Environment["GIT_PROTOCOL_FROM_USER"] = "0";
        return startInfo;
    }

    private static string? ParseObjectIdLine(string output)
    {
        var id = output.EndsWith("\r\n", StringComparison.Ordinal)
            ? output[..^2]
            : output.EndsWith('\n')
                ? output[..^1]
                : null;
        return id is { Length: 40 or 64 } && id.All(Uri.IsHexDigit)
            ? id.ToLowerInvariant()
            : null;
    }

    private static GitHeadProcessCapture CaptureFailed(string failure) => new(-1, string.Empty, string.Empty, failure);
}

internal sealed class GitHeadProcessRunner : IGitHeadProcessRunner
{
    public async Task<GitHeadProcessCapture> RunAsync(
        GitExecutablePin pin,
        string repositoryRoot,
        GitProbeOperation operation,
        CancellationToken cancellationToken)
    {
        if (!await pin.MatchesCurrentAsync(cancellationToken))
            return Failed("executable_changed");

        var startInfo = GitHeadProbe.CreateStartInfo(pin, repositoryRoot, operation);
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
            await Task.WhenAll(process.WaitForExitAsync(cancellationToken), standardOutput, standardError);
        }
        catch (GitHeadOutputLimitException)
        {
            TryKill(process);
            await WaitForExitAfterStopAsync(process);
            return Failed("output_limit_exceeded");
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            await WaitForExitAfterStopAsync(process);
            return Failed("cancelled");
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            TryKill(process);
            await WaitForExitAfterStopAsync(process);
            return Failed("command_failed");
        }

        return new(process.ExitCode, await standardOutput, await standardError, null);
    }

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader,
        Process process,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var buffer = new char[256];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
                return output.ToString();
            if (output.Length + read > GitHeadProbe.MaximumCapturedCharacters)
            {
                TryKill(process);
                throw new GitHeadOutputLimitException();
            }
            output.Append(buffer, 0, read);
        }
    }

    private static GitHeadProcessCapture Failed(string failure) => new(-1, string.Empty, string.Empty, failure);

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or
                                          NotSupportedException or ObjectDisposedException)
        {
            // The child may exit while cancellation or output-limit handling stops it.
        }
    }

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

internal sealed class GitHeadOutputLimitException : Exception;
