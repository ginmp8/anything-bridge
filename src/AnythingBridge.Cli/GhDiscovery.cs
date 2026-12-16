using System.Security.Cryptography;

namespace AnythingBridge;

public sealed record Integration(string Name, string ExecutablePath, string Sha256);

public static class GhDiscovery
{
    public static async Task<Integration?> FindAsync(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;

        var executableName = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Path.IsPathFullyQualified(directory))
                continue;

            string candidate;
            try
            {
                candidate = Path.GetFullPath(Path.Combine(directory, executableName));
                if (!File.Exists(candidate))
                    continue;

                if (!OperatingSystem.IsWindows() &&
                    (File.GetUnixFileMode(candidate) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                    continue;

                await using var stream = File.OpenRead(candidate);
                var hash = await SHA256.HashDataAsync(stream);
                return new Integration("gh", candidate, Convert.ToHexString(hash).ToLowerInvariant());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Inaccessible PATH entries do not prevent searching subsequent entries.
            }
        }

        return null;
    }
}
