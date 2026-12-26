namespace AnythingBridge;

internal sealed record CommandExecutableIdentity(string ExecutablePath, string Sha256);

internal sealed record CommandExecutableCandidate(
    CommandExecutableIdentity Identity,
    string Source);

/// <summary>Passive executable identity lookup. It never starts a candidate.</summary>
internal static class CommandExecutableDiscovery
{
    internal const int MaximumPathEntries = GhDiscovery.MaximumPathEntries;
    internal const int MaximumCandidates = 32;

    internal static async Task<CommandExecutableCandidate?> InspectExplicitAsync(
        string executablePath,
        CancellationToken cancellationToken = default)
    {
        var identity = await InspectAsync(executablePath, cancellationToken);
        return identity is null ? null : new(identity, "explicit-path");
    }

    internal static async Task<IReadOnlyList<CommandExecutableCandidate>> FindApprovedPathCandidatesAsync(
        string executableName,
        IEnumerable<string> approvedPathEntries,
        bool pathCandidatesApproved,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!pathCandidatesApproved || !IsExecutableName(executableName))
            return Array.Empty<CommandExecutableCandidate>();

        var results = new List<CommandExecutableCandidate>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(GhDiscovery.MaximumDiscoveryDuration);
        foreach (var directory in approvedPathEntries.Take(MaximumPathEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested)
                throw new TimeoutException("Approved PATH candidate discovery exceeded its deadline.");
            if (string.IsNullOrWhiteSpace(directory) || directory.Length > GhDiscovery.MaximumPathLength ||
                !Path.IsPathFullyQualified(directory))
                continue;

            var candidatePath = Path.Combine(directory, PlatformExecutableName(executableName));
            CommandExecutableIdentity? identity;
            try
            {
                identity = await InspectAsync(candidatePath, budget.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Approved PATH candidate discovery exceeded its deadline.");
            }
            if (identity is null || !seen.Add(identity.ExecutablePath))
                continue;

            results.Add(new(identity, "approved-path-entry"));
            if (results.Count == MaximumCandidates)
                break;
        }

        return results;
    }

    internal static async Task<CommandExecutableIdentity?> InspectAsync(
        string executablePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || executablePath.Length > GhDiscovery.MaximumPathLength ||
            executablePath.Contains('\0'))
            return null;
        if (OperatingSystem.IsWindows() && !HasWindowsExecutableExtension(executablePath))
            return null;
        var integration = await GhDiscovery.InspectAsync(executablePath, cancellationToken);
        return integration is null || OperatingSystem.IsWindows() &&
            !HasWindowsExecutableExtension(integration.ExecutablePath)
            ? null
            : new(integration.ExecutablePath, integration.Sha256);
    }

    internal static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal static bool IsExecutableName(string? value) =>
        value is { Length: > 0 and <= 128 } && value is not ("." or "..") &&
        Path.GetFileName(value) == value &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    private static string PlatformExecutableName(string value)
    {
        if (!OperatingSystem.IsWindows() || value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            value.EndsWith(".com", StringComparison.OrdinalIgnoreCase))
            return value;
        return value + ".exe";
    }

    private static bool HasWindowsExecutableExtension(string path) =>
        Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(path).Equals(".com", StringComparison.OrdinalIgnoreCase);
}
