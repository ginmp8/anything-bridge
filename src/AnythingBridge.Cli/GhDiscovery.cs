using System.Security.Cryptography;

namespace AnythingBridge;

public sealed record Integration(string Name, string ExecutablePath, string Sha256);

public static class GhDiscovery
{
    public const int MaximumPathEntries = 128;
    public const int MaximumPathLength = 32_768;
    public const long MaximumExecutableBytes = 128L * 1024 * 1024;

    public static async Task<Integration?> FindAsync(string? path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(path) || path.Length > MaximumPathLength)
            return null;

        var executableName = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        var directories = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var directory in directories.Take(MaximumPathEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(directory))
                continue;

            try
            {
                var candidate = Path.GetFullPath(Path.Combine(directory, executableName));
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

    public static async Task<Integration?> InspectAsync(string executablePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath))
            return null;

        try
        {
            var integration = await FingerprintAsync(Path.GetFullPath(executablePath), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return integration;
        }
        catch (Exception ex) when (IsDiscoveryFailure(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static async Task<Integration?> FingerprintAsync(string candidatePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidate = new FileInfo(candidatePath);
        if (!candidate.Exists)
            return null;

        var resolvedLink = candidate.ResolveLinkTarget(returnFinalTarget: true);
        cancellationToken.ThrowIfCancellationRequested();
        var executablePath = Path.GetFullPath(resolvedLink?.FullName ?? candidate.FullName);
        var executable = new FileInfo(executablePath);
        executable.Refresh();
        if (!executable.Exists || executable.Length <= 0 || executable.Length > MaximumExecutableBytes)
            return null;

        if (!OperatingSystem.IsWindows() &&
            (File.GetUnixFileMode(executablePath) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
            return null;

        cancellationToken.ThrowIfCancellationRequested();
        var initialLength = executable.Length;
        await using var stream = new FileStream(
            executablePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        cancellationToken.ThrowIfCancellationRequested();
        if (stream.Length != initialLength)
            return null;

        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        executable.Refresh();
        cancellationToken.ThrowIfCancellationRequested();
        if (!executable.Exists || executable.Length != initialLength)
            return null;

        return new Integration("gh", executablePath, Convert.ToHexString(hash).ToLowerInvariant());
    }

    private static bool IsDiscoveryFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            System.Security.SecurityException;
}
