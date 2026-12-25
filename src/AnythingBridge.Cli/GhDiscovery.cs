using System.Security.Cryptography;

namespace AnythingBridge;

public sealed record Integration(string Name, string ExecutablePath, string Sha256);

public static class GhDiscovery
{
    public const int MaximumPathEntries = 128;
    public const int MaximumPathLength = 32_768;
    public const int MaximumPathSegments = 256;
    public const long MaximumExecutableBytes = 128L * 1024 * 1024;
    public static readonly TimeSpan MaximumDiscoveryDuration = TimeSpan.FromSeconds(10);

    private const int MaximumLinkResolutions = 32;
    private const int HashBufferSize = 64 * 1024;

    public static Task<Integration?> FindAsync(string? path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(path) || path.Length > MaximumPathLength)
            return Task.FromResult<Integration?>(null);

        return RunWithinBudgetAsync(token => FindWithinBudgetAsync(path, token), cancellationToken);
    }

    public static Task<Integration?> InspectAsync(string executablePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(executablePath) || executablePath.Length > MaximumPathLength ||
            !Path.IsPathFullyQualified(executablePath))
            return Task.FromResult<Integration?>(null);

        return RunWithinBudgetAsync(
            token => FingerprintAsync(executablePath, token), cancellationToken);
    }

    internal static Task<Integration?> InspectWithTimeoutForTestsAsync(
        string executablePath,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero || string.IsNullOrWhiteSpace(executablePath) ||
            executablePath.Length > MaximumPathLength || !Path.IsPathFullyQualified(executablePath))
            return Task.FromResult<Integration?>(null);

        return RunWithinBudgetAsync(
            token => FingerprintAsync(executablePath, token), cancellationToken, timeout);
    }

    private static async Task<Integration?> RunWithinBudgetAsync(
        Func<CancellationToken, Task<Integration?>> operation,
        CancellationToken callerToken,
        TimeSpan? maximumDuration = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(maximumDuration ?? MaximumDiscoveryDuration);
        try
        {
            return await operation(budget.Token);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            // Preserve the caller's token as the public cancellation signal.
            throw new OperationCanceledException(callerToken);
        }
        catch (OperationCanceledException)
        {
            // A discovery deadline is an unavailable inventory result. The
            // caller's own cancellation remains distinguishable above.
            return null;
        }
        catch (Exception ex) when (IsDiscoveryFailure(ex))
        {
            callerToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static async Task<Integration?> FindWithinBudgetAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executableName = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        var directories = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var directory in directories.Take(MaximumPathEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(directory))
                continue;

            try
            {
                var candidate = Path.Combine(directory, executableName);
                var integration = await FingerprintAsync(candidate, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (integration is not null)
                    return integration;
            }
            catch (Exception ex) when (IsDiscoveryFailure(ex))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // An inaccessible or hostile PATH entry does not prevent searching later entries.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    private static async Task<Integration?> FingerprintAsync(string candidatePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executablePath = ResolvePhysicalPath(candidatePath, cancellationToken);
        if (executablePath is null)
            return null;

        var executable = new FileInfo(executablePath);
        executable.Refresh();
        if (!executable.Exists || executable.Length <= 0 || executable.Length > MaximumExecutableBytes)
            return null;

        if (!OperatingSystem.IsWindows() &&
            (File.GetUnixFileMode(executablePath) &
             (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
            return null;

        cancellationToken.ThrowIfCancellationRequested();
        var initialLength = executable.Length;
        await using var stream = new FileStream(
            executablePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: HashBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        cancellationToken.ThrowIfCancellationRequested();
        if (stream.Length != initialLength)
            return null;

        var hash = await HashBoundedAsync(stream, initialLength, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (hash is null)
            return null;

        executable.Refresh();
        cancellationToken.ThrowIfCancellationRequested();
        if (!executable.Exists || executable.Length != initialLength || stream.Length != initialLength)
            return null;

        return new Integration("gh", executablePath, Convert.ToHexString(hash).ToLowerInvariant());
    }

    private static async Task<byte[]?> HashBoundedAsync(
        FileStream stream,
        long expectedLength,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[HashBufferSize];
        long totalBytes = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
                break;

            totalBytes += read;
            if (totalBytes > MaximumExecutableBytes || totalBytes > expectedLength)
                return null;

            hash.AppendData(buffer, 0, read);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return totalBytes == expectedLength ? hash.GetHashAndReset() : null;
    }

    private static string? ResolvePhysicalPath(string path, CancellationToken cancellationToken)
    {
        if (path.Length > MaximumPathLength || !Path.IsPathFullyQualified(path) || IsWindowsNetworkOrDevicePath(path))
            return null;

        var pendingPath = Path.GetFullPath(path);
        var linkResolutions = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pendingPath.Length > MaximumPathLength || IsWindowsNetworkOrDevicePath(pendingPath))
                return null;

            var root = Path.GetPathRoot(pendingPath);
            if (string.IsNullOrEmpty(root))
                return null;

            var segments = pendingPath[root.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length is 0 or > MaximumPathSegments)
                return null;

            var currentPath = root;
            var restart = false;
            for (var index = 0; index < segments.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                currentPath = Path.Combine(currentPath, segments[index]);
                var attributes = File.GetAttributes(currentPath);
                if ((attributes & FileAttributes.ReparsePoint) == 0)
                    continue;

                if (++linkResolutions > MaximumLinkResolutions)
                    return null;

                FileSystemInfo link = (attributes & FileAttributes.Directory) != 0
                    ? new DirectoryInfo(currentPath)
                    : new FileInfo(currentPath);
                var target = link.ResolveLinkTarget(returnFinalTarget: true);
                cancellationToken.ThrowIfCancellationRequested();
                if (target is null)
                    return null;

                pendingPath = Path.GetFullPath(target.FullName);
                for (var remainder = index + 1; remainder < segments.Length; remainder++)
                    pendingPath = Path.Combine(pendingPath, segments[remainder]);

                restart = true;
                break;
            }

            if (!restart)
                return Path.GetFullPath(currentPath);
        }
    }

    private static bool IsWindowsNetworkOrDevicePath(string path) =>
        OperatingSystem.IsWindows() &&
        (path.StartsWith("\\\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal));

    private static bool IsDiscoveryFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            System.Security.SecurityException;
}
