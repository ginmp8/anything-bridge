using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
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

    internal static string? DefaultHostPath() => OperatingSystem.IsWindows()
        ? DefaultWindowsHost()
        : OperatingSystem.IsLinux() ? "/usr/bin/git" : null;

    internal static bool IsDefaultHostPath(string? path)
    {
        var expected = DefaultHostPath();
        if (path is null || expected is null)
            return false;
        return string.Equals(path, expected, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal);
    }

    internal static async Task<GitExecutablePin?> TryCreateDefaultHostAsync(
        string? sha256,
        CancellationToken cancellationToken = default)
    {
        var path = DefaultHostPath();
        return path is null ? null : await TryCreateAsync(path, sha256, cancellationToken);
    }

    internal static async Task<GitExecutablePin?> TryCreateAsync(
        string? executablePath,
        string? sha256,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidDigest(sha256) || !TryGetSafeDefaultPath(executablePath, out var fullPath))
            return null;

        var actual = await FingerprintAsync(fullPath, cancellationToken);
        return actual is not null && FixedTimeHexEquals(actual, sha256!)
            ? new GitExecutablePin(fullPath, sha256!.ToLowerInvariant())
            : null;
    }

    internal static async Task<GitExecutablePin?> TryCreateDefaultWindowsAsync(
        string? sha256,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        return await TryCreateDefaultHostAsync(sha256, cancellationToken);
    }

    internal async Task<bool> MatchesCurrentAsync(CancellationToken cancellationToken)
    {
        var current = await FingerprintAsync(ExecutablePath, cancellationToken);
        return current is not null && FixedTimeHexEquals(current, Sha256);
    }

    private static bool TryGetSafeDefaultPath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        var expected = DefaultHostPath();
        if (expected is null || !string.Equals(path, expected, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal))
            return false;

        try
        {
            fullPath = Path.GetFullPath(expected);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var expectedName = OperatingSystem.IsWindows() ? "git.exe" : "git";
            if (!string.Equals(Path.TrimEndingDirectorySeparator(fullPath),
                    Path.TrimEndingDirectorySeparator(expected), comparison) ||
                !string.Equals(Path.GetFileName(fullPath), expectedName, comparison))
                return false;

            var root = Path.GetPathRoot(fullPath);
            if (root is null || OperatingSystem.IsWindows() &&
                    (root.StartsWith("\\\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType != DriveType.Fixed) ||
                !OperatingSystem.IsWindows() && root != "/")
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
                if (!string.Equals(current, fullPath, comparison) &&
                    (attributes & FileAttributes.Directory) == 0)
                    return false;
                if (string.Equals(current, fullPath, comparison) &&
                    (attributes & FileAttributes.Directory) != 0)
                    return false;
            }

            if (!OperatingSystem.IsWindows() &&
                (File.GetUnixFileMode(fullPath) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherExecute)) == 0)
                return false;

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
        if (!TryGetSafeDefaultPath(path, out var fullPath))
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
            if (!executable.Exists || executable.Length != initialLength || !TryGetSafeDefaultPath(path, out var currentPath) ||
                !string.Equals(currentPath, fullPath, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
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
        CancellationToken cancellationToken = default,
        bool requireCompleteHistory = false)
    {
        canonicalPath = string.Empty;
        cancellationToken.ThrowIfCancellationRequested();
        if ((!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) || string.IsNullOrWhiteSpace(path) ||
            path.Length > 32_768 || !Path.IsPathFullyQualified(path))
            return false;

        try
        {
            var fullPath = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!string.Equals(Path.TrimEndingDirectorySeparator(path),
                    Path.TrimEndingDirectorySeparator(fullPath), comparison))
                return false;

            var driveRoot = Path.GetPathRoot(fullPath);
            if (driveRoot is null || string.Equals(fullPath, driveRoot, comparison))
                return false;
            if (OperatingSystem.IsWindows())
            {
                if (driveRoot.Length != 3 || driveRoot[1] != ':' || fullPath.StartsWith("\\\\", StringComparison.Ordinal) ||
                    new DriveInfo(driveRoot).DriveType != DriveType.Fixed || !IsNormalDirectory(driveRoot))
                    return false;
            }
            else if (driveRoot != "/" || fullPath.StartsWith("//", StringComparison.Ordinal) ||
                     !IsNormalDirectory(driveRoot))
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
            if (requireCompleteHistory && (HasEntry(Path.Combine(gitDirectory, "shallow")) ||
                    HasEntry(Path.Combine(gitDirectory, "info", "grafts"))))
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
        using var stream = OpenMetadataFile(headPath);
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

        current = Path.Combine(current, "heads");
        if (!TryGetAttributes(current, out attributes))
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

        using var stream = OpenMetadataFile(configPath);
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
                else if (OperatingSystem.IsLinux() && !LinuxRegularFile.IsRegularPath(entry))
                    return false;
            }
        }

        return true;
    }

    private static bool IsNormalFile(string path) =>
        TryGetAttributes(path, out var attributes) &&
        (attributes & FileAttributes.Directory) == 0 &&
        (attributes & FileAttributes.ReparsePoint) == 0 &&
        (!OperatingSystem.IsLinux() || LinuxRegularFile.IsRegularPath(path));

    private static FileStream OpenMetadataFile(string path) =>
        OperatingSystem.IsLinux() ? LinuxRegularFile.OpenRead(path) :
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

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

/// <summary>
/// Linux FileAttributes does not distinguish a FIFO/device from a regular file.
/// Reject special metadata before reads and use nonblocking, no-follow open
/// followed by an opened-handle identity check for metadata and executable reads.
/// </summary>
internal static class LinuxRegularFile
{
    private const int AtFdcwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x1;
    private const uint StatxIno = 0x100;
    private const uint StatxSize = 0x200;
    private const uint StatxBasicStats = 0x7ff;
    private const ushort FileTypeMask = 0xF000;
    private const ushort RegularFile = 0x8000;

    // Linux x86-64 and arm64 use the asm-generic open flag values. Other
    // architectures are not advertised by this adapter; fail closed on them.
    private const int NonBlockingNoFollowCloseOnExec = 0x800 | 0x20000 | 0x80000;
    private const int LockExclusiveNonBlocking = 2 | 4;

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }

    internal readonly record struct Identity(uint DeviceMajor, uint DeviceMinor, ulong Inode, long Length, ushort Mode);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Stat(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out Statx result);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(int descriptor, int operation);

    private static bool SupportedArchitecture =>
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    internal static bool IsRegularPath(string path) => TryGetIdentity(path, out _);

    internal static bool TryGetIdentity(string path, out Identity identity)
    {
        identity = default;
        try
        {
            if (!SupportedArchitecture || Stat(AtFdcwd, path, AtSymlinkNoFollow, StatxBasicStats,
                    out var result) != 0 || !IsRegular(result) ||
                (result.Mask & (StatxType | StatxIno | StatxSize)) != (StatxType | StatxIno | StatxSize) ||
                result.Size > long.MaxValue)
                return false;

            identity = new Identity(result.DeviceMajor, result.DeviceMinor, result.Inode,
                checked((long)result.Size), result.Mode);
            return true;
        }
        catch (EntryPointNotFoundException) { return false; }
        catch (DllNotFoundException) { return false; }
    }

    private static bool IsRegular(Statx result) =>
        (result.Mask & StatxType) != 0 && (result.Mode & FileTypeMask) == RegularFile;

    internal static FileStream OpenRead(string path)
    {
        if (!TryGetIdentity(path, out var expected))
            throw new IOException("Git metadata must be a regular file.");
        return OpenRead(path, expected);
    }

    internal static FileStream OpenRead(string path, Identity expected)
    {
        if (!SupportedArchitecture)
            throw new IOException("Regular-file identity is unavailable on this Linux architecture.");
        var descriptor = Open(path, NonBlockingNoFollowCloseOnExec);
        if (descriptor < 0)
            throw new IOException("Cannot open regular file.");
        var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        try
        {
            if (!TryGetHandleIdentity(descriptor, out var actual) || actual != expected)
                throw new IOException("Opened file identity changed.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static FileStream OpenReadExclusiveNonBlocking(string path, Identity expected)
    {
        if (!SupportedArchitecture)
            throw new IOException("Regular-file identity is unavailable on this Linux architecture.");
        var descriptor = Open(path, NonBlockingNoFollowCloseOnExec);
        if (descriptor < 0)
            throw new IOException("Cannot open regular file.");
        var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        try
        {
            if (!TryGetHandleIdentity(descriptor, out var actual) || actual != expected ||
                Flock(descriptor, LockExclusiveNonBlocking) != 0)
                throw new IOException("Regular file is locked or its identity changed.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static bool MatchesPath(string path, Identity expected) =>
        TryGetIdentity(path, out var actual) && actual == expected;

    internal static bool TryGetHandleIdentity(Stream stream, Identity expected) =>
        stream is FileStream file && TryGetHandleIdentity(file.SafeFileHandle.DangerousGetHandle().ToInt32(), out var actual) && actual == expected;

    private static bool TryGetHandleIdentity(int descriptor, out Identity identity)
    {
        identity = default;
        try
        {
            if (Stat(descriptor, string.Empty, AtEmptyPath, StatxBasicStats, out var result) != 0 ||
                !IsRegular(result) ||
                (result.Mask & (StatxType | StatxIno | StatxSize)) != (StatxType | StatxIno | StatxSize) ||
                result.Size > long.MaxValue)
                return false;

            identity = new Identity(result.DeviceMajor, result.DeviceMinor, result.Inode,
                checked((long)result.Size), result.Mode);
            return true;
        }
        catch (EntryPointNotFoundException) { return false; }
        catch (DllNotFoundException) { return false; }
    }
}

internal sealed record GitHeadProcessCapture(int ExitCode, string StandardOutput, string StandardError, string? FailureCode);

internal enum GitProbeOperation
{
    HeadCommit,
    StagedChanges,
    RecentFirstParentCommits,
    RecentFirstParentMetadata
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

internal sealed record GitRecentFirstParentCommitMetadata(string CommitObjectId, long CommitterTimestamp,
    IReadOnlyList<string> ParentObjectIds);
internal sealed record GitRecentFirstParentMetadataProbeResult(
    IReadOnlyList<GitRecentFirstParentCommitMetadata>? Commits, string? FailureCode)
{
    internal bool Succeeded => Commits is not null && FailureCode is null;
}

internal sealed class GitHeadProbe
{
    internal const int MaximumCapturedCharacters = 512;
    internal const int MaximumRecentFirstParentCommitIds = 5;
    internal const int MaximumMetadataCapturedCharacters = 2048;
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

    internal async Task<GitRecentFirstParentMetadataProbeResult> RunRecentFirstParentMetadataAsync(
        GitExecutablePin pin, string? repositoryRoot, CancellationToken cancellationToken = default) =>
        InterpretRecentFirstParentMetadataCapture(
            await CaptureAsync(pin, repositoryRoot, GitProbeOperation.RecentFirstParentMetadata, cancellationToken));

    internal static GitRecentFirstParentMetadataProbeResult InterpretRecentFirstParentMetadataCapture(
        GitHeadProcessCapture capture)
    {
        if (capture.FailureCode is { } failure) return new(null, failure);
        if (capture.ExitCode != 0 || capture.StandardError.Length != 0) return new(null, "command_failed");
        if (capture.StandardOutput.Length == 0) return new(Array.Empty<GitRecentFirstParentCommitMetadata>(), null);
        if (!capture.StandardOutput.EndsWith('\n')) return new(null, "invalid_history_metadata");
        var lines = capture.StandardOutput[..^1].Split('\n');
        if (lines.Length > MaximumRecentFirstParentCommitIds) return new(null, "invalid_history_metadata");
        var commits = new List<GitRecentFirstParentCommitMetadata>(lines.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawLine in lines)
        {
            var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
            var fields = line.Split(' ', StringSplitOptions.None);
            if (fields.Length < 2 || fields.Any(field => field.Length == 0) ||
                fields[1].Length is not (40 or 64) || !fields[1].All(IsLowerHex) ||
                !long.TryParse(fields[0], System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out var timestamp) ||
                fields[0] != timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                fields.Skip(2).Any(parent => parent.Length != fields[1].Length || !parent.All(IsLowerHex) || parent == fields[1]) ||
                (commits.Count > 0 && (commits[0].CommitObjectId.Length != fields[1].Length ||
                  commits[^1].ParentObjectIds.FirstOrDefault() != fields[1])) ||
                !seen.Add(fields[1])) return new(null, "invalid_history_metadata");
            var parents = fields.Skip(2).ToArray();
            if (parents.Distinct(StringComparer.Ordinal).Count() != parents.Length)
                return new(null, "invalid_history_metadata");
            commits.Add(new(fields[1], timestamp, parents));
        }
        return new(commits, null);
    }

    private static bool IsLowerHex(char value) => value is >= '0' and <= '9' or >= 'a' and <= 'f';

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
            if (!GitRepositoryRoot.TryValidate(repositoryRoot, out var canonicalRoot, timeout.Token,
                    requireCompleteHistory: operation == GitProbeOperation.RecentFirstParentMetadata))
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
            var maximumCapture = operation == GitProbeOperation.RecentFirstParentMetadata
                ? MaximumMetadataCapturedCharacters : MaximumCapturedCharacters;
            if (capture.StandardOutput.Length > maximumCapture ||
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

        foreach (var argument in CreateArgumentTemplate(operation))
            startInfo.ArgumentList.Add(argument == "{operatorPinnedRepositoryRoot}" ? repositoryRoot : argument);

        startInfo.Environment.Clear();
        var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(windowsDirectory))
            startInfo.Environment["SystemRoot"] = windowsDirectory;
        var nullDevice = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = nullDevice;
        startInfo.Environment["GIT_CONFIG_SYSTEM"] = nullDevice;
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

    internal static string[] CreateArgumentTemplate(GitProbeOperation operation)
    {
        string[] fixedArguments = operation switch
        {
            GitProbeOperation.HeadCommit => ["rev-parse", "--verify", "HEAD^{commit}"],
            // Git for Windows maps /dev/null to NUL; do not use a configured diff order file.
            GitProbeOperation.StagedChanges =>
                ["-c", "core.fsmonitor=", "diff-index", "--cached", "--quiet", "--no-ext-diff",
                    "--no-textconv", "--ignore-submodules=all", "-O/dev/null", "HEAD", "--"],
            GitProbeOperation.RecentFirstParentCommits =>
                ["rev-list", "--first-parent", $"--max-count={MaximumRecentFirstParentCommitIds}", "HEAD", "--"],
            GitProbeOperation.RecentFirstParentMetadata =>
                ["rev-list", "--timestamp", "--parents", "--first-parent", $"--max-count={MaximumRecentFirstParentCommitIds}", "HEAD", "--"],
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        return ["-C", "{operatorPinnedRepositoryRoot}", "--no-pager", "--no-optional-locks", .. fixedArguments];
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
        var stdoutLimit = operation == GitProbeOperation.RecentFirstParentMetadata
            ? GitHeadProbe.MaximumMetadataCapturedCharacters : GitHeadProbe.MaximumCapturedCharacters;
        var standardOutput = ReadBoundedAsync(process.StandardOutput, process, stdoutLimit, cancellationToken);
        var standardError = ReadBoundedAsync(process.StandardError, process, GitHeadProbe.MaximumCapturedCharacters, cancellationToken);
        try
        {
            await ProcessTreeStopper.WaitForCompletionAsync(cancellationToken, process.WaitForExitAsync(cancellationToken), standardOutput, standardError);
        }
        catch (GitHeadOutputLimitException)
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

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader,
        Process process,
        int maximumCapture,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var buffer = new char[256];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
                return output.ToString();
            if (output.Length + read > maximumCapture)
            {
                ProcessTreeStopper.TryKill(process);
                throw new GitHeadOutputLimitException();
            }
            output.Append(buffer, 0, read);
        }
    }

    private static GitHeadProcessCapture Failed(string failure) => new(-1, string.Empty, string.Empty, failure);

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
