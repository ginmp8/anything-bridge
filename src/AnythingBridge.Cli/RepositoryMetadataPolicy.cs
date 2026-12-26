namespace AnythingBridge;

public sealed record ValidationIssue(string Code, string Field, string Message);

public sealed class ValidationResult<T> where T : class
{
    private ValidationResult(T? value, IReadOnlyList<ValidationIssue> issues)
    {
        Value = value;
        Issues = issues;
    }

    public T? Value { get; }
    public IReadOnlyList<ValidationIssue> Issues { get; }
    public bool IsValid => Value is not null && Issues.Count == 0;

    internal static ValidationResult<T> Valid(T value) => new(value, Array.Empty<ValidationIssue>());
    internal static ValidationResult<T> Invalid(IReadOnlyList<ValidationIssue> issues) => new(null, issues);
}

public sealed class ClientIdentity : IEquatable<ClientIdentity>
{
    private ClientIdentity(string value) => Value = value;

    public string Value { get; }

    public static ValidationResult<ClientIdentity> TryCreate(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128 || !IsAsciiLetterOrDigit(value[0]))
        {
            return ValidationResult<ClientIdentity>.Invalid(
                [new ValidationIssue("invalid_client", "clientId", "Client ID must start with an ASCII letter or digit and contain at most 128 characters.")]);
        }

        if (value.Any(character => !IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or ':' or '-')))
        {
            return ValidationResult<ClientIdentity>.Invalid(
                [new ValidationIssue("invalid_client", "clientId", "Client ID contains an unsupported character.")]);
        }

        return ValidationResult<ClientIdentity>.Valid(new ClientIdentity(value));
    }

    public bool Equals(ClientIdentity? other) => other is not null && string.Equals(Value, other.Value, StringComparison.Ordinal);
    public override bool Equals(object? obj) => obj is ClientIdentity other && Equals(other);
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
    public override string ToString() => Value;

    private static bool IsAsciiLetterOrDigit(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';
}

public sealed class GitHubRepositoryScope : IEquatable<GitHubRepositoryScope>
{
    private GitHubRepositoryScope(string owner, string repository)
    {
        Owner = owner.ToLowerInvariant();
        Repository = repository.ToLowerInvariant();
    }

    public string Owner { get; }
    public string Repository { get; }
    public string FullName => $"{Owner}/{Repository}";

    public static ValidationResult<GitHubRepositoryScope> TryCreate(string? owner, string? repository)
    {
        var issues = new List<ValidationIssue>();
        if (!IsValidOwner(owner))
        {
            issues.Add(new ValidationIssue(
                "invalid_owner",
                "owner",
                "Owner must be 1 to 39 ASCII letters, digits, or single hyphens, and start and end with a letter or digit."));
        }

        if (!IsValidRepository(repository))
        {
            issues.Add(new ValidationIssue(
                "invalid_repository",
                "repository",
                "Repository must be 1 to 100 ASCII letters, digits, dots, underscores, or hyphens, and start and end with a letter or digit."));
        }

        return issues.Count > 0
            ? ValidationResult<GitHubRepositoryScope>.Invalid(issues)
            : ValidationResult<GitHubRepositoryScope>.Valid(new GitHubRepositoryScope(owner!, repository!));
    }

    public bool Equals(GitHubRepositoryScope? other) =>
        other is not null &&
        string.Equals(Owner, other.Owner, StringComparison.Ordinal) &&
        string.Equals(Repository, other.Repository, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is GitHubRepositoryScope other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(StringComparer.Ordinal.GetHashCode(Owner), StringComparer.Ordinal.GetHashCode(Repository));
    public override string ToString() => FullName;

    private static bool IsValidOwner(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 39 || !IsAsciiLetterOrDigit(value[0]) || !IsAsciiLetterOrDigit(value[^1]))
            return false;

        var previousWasHyphen = false;
        foreach (var character in value)
        {
            if (character == '-')
            {
                if (previousWasHyphen)
                    return false;
                previousWasHyphen = true;
            }
            else if (IsAsciiLetterOrDigit(character))
            {
                previousWasHyphen = false;
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidRepository(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 100 || !IsAsciiLetterOrDigit(value[0]) || !IsAsciiLetterOrDigit(value[^1]))
            return false;

        return value.All(character => IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-') &&
            value != "." && value != "..";
    }

    private static bool IsAsciiLetterOrDigit(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';
}

public sealed class GhExecutableIdentity
{
    private GhExecutableIdentity(string executablePath, string sha256)
    {
        ExecutablePath = executablePath;
        Sha256 = sha256;
    }

    public string ExecutablePath { get; }
    public string Sha256 { get; }

    public static ValidationResult<GhExecutableIdentity> TryCreate(Integration? integration)
    {
        if (integration is null || !string.Equals(integration.Name, "gh", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(integration.ExecutablePath) || !Path.IsPathFullyQualified(integration.ExecutablePath) ||
            !string.Equals(
                Path.GetFileName(integration.ExecutablePath),
                OperatingSystem.IsWindows() ? "gh.exe" : "gh",
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            integration.Sha256 is null || integration.Sha256.Length != 64 ||
            integration.Sha256.Any(character => !Uri.IsHexDigit(character)))
        {
            return ValidationResult<GhExecutableIdentity>.Invalid(
                [new ValidationIssue("invalid_executable_identity", "executable", "A gh identity requires an absolute path and a 64-character SHA-256 fingerprint.")]);
        }

        string canonicalPath;
        try
        {
            canonicalPath = Path.GetFullPath(integration.ExecutablePath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ValidationResult<GhExecutableIdentity>.Invalid(
                [new ValidationIssue("invalid_executable_identity", "executable", "Executable path is invalid.")]);
        }

        if (!PathEquals(canonicalPath, integration.ExecutablePath))
        {
            return ValidationResult<GhExecutableIdentity>.Invalid(
                [new ValidationIssue("invalid_executable_identity", "executable", "Executable path must be canonical.")]);
        }

        return ValidationResult<GhExecutableIdentity>.Valid(
            new GhExecutableIdentity(canonicalPath, integration.Sha256.ToLowerInvariant()));
    }

    public bool Matches(GhExecutableIdentity? other) =>
        other is not null && PathEquals(ExecutablePath, other.ExecutablePath) &&
        string.Equals(Sha256, other.Sha256, StringComparison.Ordinal);

    private static bool PathEquals(string left, string right) =>
        string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

public sealed class RepositoryMetadataRequest
{
    private RepositoryMetadataRequest(ClientIdentity client, GitHubRepositoryScope repository)
    {
        Client = client;
        Repository = repository;
    }

    public ClientIdentity Client { get; }
    public GitHubRepositoryScope Repository { get; }

    public static ValidationResult<RepositoryMetadataRequest> TryCreate(string? clientId, string? owner, string? repository)
    {
        var client = ClientIdentity.TryCreate(clientId);
        var scope = GitHubRepositoryScope.TryCreate(owner, repository);
        var issues = client.Issues.Concat(scope.Issues).ToArray();
        if (issues.Length > 0)
            return ValidationResult<RepositoryMetadataRequest>.Invalid(issues);

        return ValidationResult<RepositoryMetadataRequest>.Valid(new RepositoryMetadataRequest(client.Value!, scope.Value!));
    }
}

public readonly record struct RepositoryMetadataGrantHandle(Guid Value);

public enum RepositoryMetadataAuthorizationReason
{
    Authorized,
    ValidationFailed,
    NoMatchingGrant,
    GrantRevoked
}

public sealed record RepositoryMetadataAuthorizationDecision(
    bool Allowed,
    RepositoryMetadataAuthorizationReason Reason,
    RepositoryMetadataGrantHandle? Grant);

/// <summary>
/// Holds explicit in-memory grants for the single read-only repository metadata operation.
/// Inventory records never create grants. New processes start with no grants.
/// </summary>
public sealed class RepositoryMetadataPolicy
{
    private sealed class GrantEntry(ClientIdentity client, GitHubRepositoryScope repository, GhExecutableIdentity executable)
    {
        public ClientIdentity Client { get; } = client;
        public GitHubRepositoryScope Repository { get; } = repository;
        public GhExecutableIdentity Executable { get; } = executable;
        public bool Revoked { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<RepositoryMetadataGrantHandle, GrantEntry> _grants = [];

    /// <summary>Explicitly grants one client one exact repository using one inventoried gh identity.</summary>
    public RepositoryMetadataGrantHandle GrantRepositoryMetadata(
        ClientIdentity client,
        GitHubRepositoryScope repository,
        GhExecutableIdentity executable)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(executable);

        var handle = new RepositoryMetadataGrantHandle(Guid.NewGuid());
        lock (_gate)
            _grants.Add(handle, new GrantEntry(client, repository, executable));
        return handle;
    }

    public bool Revoke(RepositoryMetadataGrantHandle handle)
    {
        lock (_gate)
        {
            if (!_grants.TryGetValue(handle, out var grant) || grant.Revoked)
                return false;

            grant.Revoked = true;
            return true;
        }
    }

    public RepositoryMetadataAuthorizationDecision Authorize(
        RepositoryMetadataRequest request,
        GhExecutableIdentity executable)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(executable);

        lock (_gate)
            return AuthorizeLocked(request, executable);
    }

    internal RepositoryMetadataAuthorizationDecision AuthorizeAtDispatch(
        RepositoryMetadataRequest request,
        GhExecutableIdentity executable,
        Action startProcess)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentNullException.ThrowIfNull(startProcess);

        lock (_gate)
        {
            var decision = AuthorizeLocked(request, executable);
            if (decision.Allowed)
                startProcess();
            return decision;
        }
    }

    private RepositoryMetadataAuthorizationDecision AuthorizeLocked(
        RepositoryMetadataRequest request,
        GhExecutableIdentity executable)
    {
        var active = _grants.FirstOrDefault(pair =>
            !pair.Value.Revoked &&
            pair.Value.Client.Equals(request.Client) &&
            pair.Value.Repository.Equals(request.Repository) &&
            pair.Value.Executable.Matches(executable));
        if (active.Value is not null)
        {
            return new RepositoryMetadataAuthorizationDecision(
                true,
                RepositoryMetadataAuthorizationReason.Authorized,
                active.Key);
        }

        var wasRevoked = _grants.Values.Any(grant =>
            grant.Revoked &&
            grant.Client.Equals(request.Client) &&
            grant.Repository.Equals(request.Repository) &&
            grant.Executable.Matches(executable));
        return new RepositoryMetadataAuthorizationDecision(
            false,
            wasRevoked ? RepositoryMetadataAuthorizationReason.GrantRevoked : RepositoryMetadataAuthorizationReason.NoMatchingGrant,
            null);
    }
}

public sealed record GitHubRepositoryMetadata(
    string Name,
    string Url,
    string Visibility,
    bool IsPrivate,
    string? Description,
    string? DefaultBranch);

public enum RepositoryMetadataFailureCode
{
    ValidationFailed,
    Unauthorized,
    CredentialProfileMismatch,
    ExecutableUnavailable,
    ExecutableChanged,
    TimedOut,
    Cancelled,
    OutputLimitExceeded,
    CommandFailed,
    InvalidResponse
}

public sealed record RepositoryMetadataFailure(RepositoryMetadataFailureCode Code);

public sealed record RepositoryMetadataResult(
    GitHubRepositoryMetadata? Metadata,
    RepositoryMetadataFailure? Failure,
    RepositoryMetadataAuthorizationDecision Authorization,
    IReadOnlyList<ValidationIssue> ValidationIssues);
