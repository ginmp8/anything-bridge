using System.Text;

namespace AnythingBridge;

/// <summary>Identifies the local gh configuration profile trusted by the operator.</summary>
public sealed class TrustedGhProfile
{
    public const string GitHubHost = "github.com";
    private const long MaximumHostsFileBytes = 1024 * 1024;

    private TrustedGhProfile(string account, string configDirectory)
    {
        Account = account;
        ConfigDirectory = configDirectory;
    }

    public string Account { get; }
    public string ConfigDirectory { get; }

    /// <summary>
    /// Uses gh's standard per-user configuration directory. The account is supplied by the
    /// local operator and is checked against the active github.com profile before dispatch.
    /// </summary>
    public static ValidationResult<TrustedGhProfile> TryCreate(string? account)
    {
        var accountValidation = GitHubRepositoryScope.TryCreate(account, "profile");
        if (!accountValidation.IsValid)
        {
            return ValidationResult<TrustedGhProfile>.Invalid(
                [new ValidationIssue("invalid_account", "account", "GitHub account must be a valid GitHub login.")]);
        }

        // Deliberately ignore GH_CONFIG_DIR when selecting the trusted profile.
        var windows = OperatingSystem.IsWindows();
        var configDirectory = ResolveConfigDirectory(
            windows,
            Environment.GetFolderPath(
                windows ? Environment.SpecialFolder.ApplicationData : Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolderOption.DoNotVerify),
            windows ? null : Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
        if (configDirectory is null)
        {
            return ValidationResult<TrustedGhProfile>.Invalid(
                [new ValidationIssue("profile_unavailable", "account", "The local GitHub CLI profile is unavailable.")]);
        }

        return TryCreate(accountValidation.Value!.Owner, configDirectory);
    }

    internal static string? ResolveConfigDirectory(bool windows, string appDataOrHome, string? xdgConfigHome)
    {
        if (!windows && !string.IsNullOrEmpty(xdgConfigHome))
        {
            return Path.IsPathFullyQualified(xdgConfigHome) ? Path.Combine(xdgConfigHome, "gh") : null;
        }

        if (!Path.IsPathFullyQualified(appDataOrHome))
        {
            return null;
        }

        return windows
            ? Path.Combine(appDataOrHome, "GitHub CLI")
            : Path.Combine(appDataOrHome, ".config", "gh");
    }

    internal static ValidationResult<TrustedGhProfile> TryCreate(string? account, string? configDirectory)
    {
        var accountValidation = GitHubRepositoryScope.TryCreate(account, "profile");
        if (!accountValidation.IsValid || string.IsNullOrWhiteSpace(configDirectory) || !Path.IsPathFullyQualified(configDirectory))
        {
            return ValidationResult<TrustedGhProfile>.Invalid(
                [new ValidationIssue("invalid_profile", "account", "A valid account and absolute profile directory are required.")]);
        }

        try
        {
            var canonicalDirectory = Path.GetFullPath(configDirectory);
            return ValidationResult<TrustedGhProfile>.Valid(
                new TrustedGhProfile(accountValidation.Value!.Owner, canonicalDirectory));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ValidationResult<TrustedGhProfile>.Invalid(
                [new ValidationIssue("invalid_profile", "account", "The local GitHub CLI profile is unavailable.")]);
        }
    }

    public async Task<bool> IsActiveAccountAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hostsPath = Path.Combine(ConfigDirectory, "hosts.yml");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = new FileInfo(hostsPath);
            cancellationToken.ThrowIfCancellationRequested();
            if (!file.Exists || file.Length <= 0 || file.Length > MaximumHostsFileBytes)
                return false;

            await using var stream = new FileStream(
                hostsPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            cancellationToken.ThrowIfCancellationRequested();
            if (stream.Length <= 0 || stream.Length > MaximumHostsFileBytes)
                return false;

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var contents = new StringBuilder();
            var buffer = new char[4096];
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (read == 0)
                    break;
                if (contents.Length + read > MaximumHostsFileBytes)
                    return false;
                contents.Append(buffer, 0, read);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var matches = HasActiveGithubAccount(contents.ToString(), Account);
            cancellationToken.ThrowIfCancellationRequested();
            return matches;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    internal static bool HasActiveGithubAccount(string hostsYaml, string expectedAccount)
    {
        if (string.IsNullOrEmpty(hostsYaml) || hostsYaml.Length > MaximumHostsFileBytes)
            return false;

        var hostBlocks = 0;
        var inGithubBlock = false;
        string? activeAccount = null;
        var accountEntries = 0;
        int? directChildIndentation = null;

        foreach (var rawLine in hostsYaml.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd();
            if (line.Length == 0 || line.TrimStart().StartsWith('#'))
                continue;

            if (line.Contains('\t'))
                return false;

            var indentation = line.Length - line.TrimStart(' ').Length;
            var content = line[indentation..];
            if (indentation == 0)
            {
                inGithubBlock = IsMappingKey(content, GitHubHost);
                if (inGithubBlock)
                    hostBlocks++;
                continue;
            }

            if (!inGithubBlock)
                continue;

            directChildIndentation ??= indentation;
            if (indentation < directChildIndentation)
                return false;

            if (indentation == directChildIndentation && HasMappingKey(content, "user"))
            {
                accountEntries++;
                activeAccount = TryReadMappingValue(content, "user", out var value) ? value : null;
            }
        }

        return hostBlocks == 1 && accountEntries == 1 &&
            string.Equals(activeAccount, expectedAccount, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMappingKey(string line, string expectedKey)
    {
        if (!HasMappingKey(line, expectedKey))
            return false;

        var separator = line.IndexOf(':');
        var remainder = line[(separator + 1)..].Trim();
        return remainder.Length == 0 || remainder.StartsWith('#');
    }

    private static bool HasMappingKey(string line, string expectedKey)
    {
        var separator = line.IndexOf(':');
        return separator > 0 && string.Equals(line[..separator], expectedKey, StringComparison.Ordinal);
    }

    private static bool TryReadMappingValue(string line, string key, out string value)
    {
        value = string.Empty;
        var separator = line.IndexOf(':');
        if (separator <= 0 || !string.Equals(line[..separator], key, StringComparison.Ordinal))
            return false;

        var scalar = line[(separator + 1)..].Trim();
        if (scalar.Length == 0 || scalar.StartsWith('#') || scalar.Any(char.IsWhiteSpace) ||
            scalar.Any(character => !IsAccountCharacter(character)))
            return false;

        value = scalar;
        return true;
    }

    private static bool IsAccountCharacter(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-';
}
