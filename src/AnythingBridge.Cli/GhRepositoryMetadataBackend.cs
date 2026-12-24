using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AnythingBridge;

/// <summary>A narrowly scoped backend contract for the one supported GitHub operation.</summary>
internal interface IGitHubRepositoryMetadataBackend
{
    Task<RepositoryMetadataBackendResult> FetchAsync(
        RepositoryMetadataRequest request,
        GhExecutableIdentity executable,
        RepositoryMetadataPolicy policy,
        CancellationToken cancellationToken);
}

internal sealed record RepositoryMetadataBackendResult(
    GitHubRepositoryMetadata? Metadata,
    RepositoryMetadataFailure? Failure,
    RepositoryMetadataAuthorizationDecision? Authorization)
{
    public static RepositoryMetadataBackendResult Success(
        GitHubRepositoryMetadata metadata,
        RepositoryMetadataAuthorizationDecision authorization) => new(metadata, null, authorization);

    public static RepositoryMetadataBackendResult Failed(
        RepositoryMetadataFailureCode code,
        RepositoryMetadataAuthorizationDecision? authorization = null) =>
        new(null, new RepositoryMetadataFailure(code), authorization);
}

/// <summary>Runs only the fixed, read-only `gh repo view OWNER/REPO --json ...` operation.</summary>
internal sealed class GhRepositoryMetadataBackend : IGitHubRepositoryMetadataBackend
{
    private static readonly TimeSpan ExecutionTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan FinalValidationTimeout = TimeSpan.FromSeconds(10);
    private const int MaximumOutputCharacters = 256 * 1024;
    private const string JsonFields = "name,description,url,visibility,isPrivate,defaultBranchRef";
    private readonly TrustedGhProfile _trustedProfile;
    private readonly Func<Process, bool> _processStarter;
    private readonly Action? _beforeFinalValidation;
    private readonly Action<CancellationToken>? _beforeDispatch;

    public GhRepositoryMetadataBackend(TrustedGhProfile trustedProfile)
        : this(trustedProfile, static process => process.Start())
    {
    }

    // Internal seams allow deterministic tests of changes in the pre-start window.
    // Production construction supplies no hooks.
    internal GhRepositoryMetadataBackend(TrustedGhProfile trustedProfile, Func<Process, bool> processStarter,
        Action? beforeFinalValidation = null, Action<CancellationToken>? beforeDispatch = null)
    {
        _trustedProfile = trustedProfile ?? throw new ArgumentNullException(nameof(trustedProfile));
        _processStarter = processStarter ?? throw new ArgumentNullException(nameof(processStarter));
        _beforeFinalValidation = beforeFinalValidation;
        _beforeDispatch = beforeDispatch;
    }

    public async Task<RepositoryMetadataBackendResult> FetchAsync(
        RepositoryMetadataRequest request,
        GhExecutableIdentity executable,
        RepositoryMetadataPolicy policy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentNullException.ThrowIfNull(policy);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var activeAccount = await _trustedProfile.IsActiveAccountAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!activeAccount)
                return RepositoryMetadataBackendResult.Failed(RepositoryMetadataFailureCode.CredentialProfileMismatch);
        }
        catch (OperationCanceledException)
        {
            return RepositoryMetadataBackendResult.Failed(RepositoryMetadataFailureCode.Cancelled);
        }

        Integration? current;
        try
        {
            current = await GhDiscovery.InspectAsync(executable.ExecutablePath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            return RepositoryMetadataBackendResult.Failed(RepositoryMetadataFailureCode.Cancelled);
        }

        var currentIdentity = GhExecutableIdentity.TryCreate(current);
        if (!currentIdentity.IsValid || !executable.Matches(currentIdentity.Value))
        {
            return RepositoryMetadataBackendResult.Failed(
                current is null ? RepositoryMetadataFailureCode.ExecutableUnavailable : RepositoryMetadataFailureCode.ExecutableChanged);
        }

        using var process = new Process { StartInfo = CreateStartInfo(executable, request.Repository, _trustedProfile) };
        RepositoryMetadataAuthorizationDecision? dispatchAuthorization = null;
        var started = false;
        // Keep the final validation budget alive until the start handoff,
        // including time waiting for the policy gate. Do not hold the grant
        // lock during profile I/O or hashing. The deadline is cooperative;
        // neither this nor the fingerprint makes path-based OS launch atomic.
        using (var validationDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            validationDeadline.CancelAfter(FinalValidationTimeout);
            var validationToken = validationDeadline.Token;
            try
            {
                _beforeFinalValidation?.Invoke();
                validationToken.ThrowIfCancellationRequested();

                var activeAccount = await _trustedProfile.IsActiveAccountAsync(validationToken);
                validationToken.ThrowIfCancellationRequested();
                if (!activeAccount)
                    return RepositoryMetadataBackendResult.Failed(RepositoryMetadataFailureCode.CredentialProfileMismatch);

                var finalInventory = await GhDiscovery.InspectAsync(executable.ExecutablePath, validationToken);
                validationToken.ThrowIfCancellationRequested();
                var finalIdentity = GhExecutableIdentity.TryCreate(finalInventory);
                if (!finalIdentity.IsValid || !executable.Matches(finalIdentity.Value))
                    return RepositoryMetadataBackendResult.Failed(finalInventory is null
                        ? RepositoryMetadataFailureCode.ExecutableUnavailable
                        : RepositoryMetadataFailureCode.ExecutableChanged);

                _beforeDispatch?.Invoke(validationToken);
                validationToken.ThrowIfCancellationRequested();
                dispatchAuthorization = policy.AuthorizeAtDispatch(
                    request,
                    executable,
                    () =>
                    {
                        // The policy lock keeps revocation and start ordered;
                        // check both request cancellation and validation age
                        // again in case the handoff waited for the gate.
                        validationToken.ThrowIfCancellationRequested();
                        started = _processStarter(process);
                    });
            }
            catch (OperationCanceledException)
            {
                var code = cancellationToken.IsCancellationRequested
                    ? RepositoryMetadataFailureCode.Cancelled
                    : validationDeadline.IsCancellationRequested
                        ? RepositoryMetadataFailureCode.TimedOut
                        : RepositoryMetadataFailureCode.CommandFailed;
                return RepositoryMetadataBackendResult.Failed(code, dispatchAuthorization);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
                                              IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return RepositoryMetadataBackendResult.Failed(RepositoryMetadataFailureCode.ExecutableUnavailable, dispatchAuthorization);
            }
        }

        if (!dispatchAuthorization.Allowed)
            return RepositoryMetadataBackendResult.Failed(RepositoryMetadataFailureCode.Unauthorized, dispatchAuthorization);
        if (!started)
            return RepositoryMetadataBackendResult.Failed(RepositoryMetadataFailureCode.CommandFailed, dispatchAuthorization);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ExecutionTimeout);
        var standardOutput = ReadBoundedAsync(process.StandardOutput, process, timeout.Token);
        var standardError = ReadBoundedAsync(process.StandardError, process, timeout.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), standardOutput, standardError);
        }
        catch (OutputLimitException)
        {
            TryKill(process);
            await WaitForExitAfterStopAsync(process);
            return RepositoryMetadataBackendResult.Failed(RepositoryMetadataFailureCode.OutputLimitExceeded, dispatchAuthorization);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            await WaitForExitAfterStopAsync(process);
            return RepositoryMetadataBackendResult.Failed(
                cancellationToken.IsCancellationRequested
                    ? RepositoryMetadataFailureCode.Cancelled
                    : RepositoryMetadataFailureCode.TimedOut,
                dispatchAuthorization);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            TryKill(process);
            await WaitForExitAfterStopAsync(process);
            return RepositoryMetadataBackendResult.Failed(RepositoryMetadataFailureCode.CommandFailed, dispatchAuthorization);
        }

        if (process.ExitCode != 0)
            return RepositoryMetadataBackendResult.Failed(RepositoryMetadataFailureCode.CommandFailed, dispatchAuthorization);

        try
        {
            var metadata = ParseMetadata(await standardOutput, request.Repository);
            return metadata is null
                ? RepositoryMetadataBackendResult.Failed(RepositoryMetadataFailureCode.InvalidResponse, dispatchAuthorization)
                : RepositoryMetadataBackendResult.Success(metadata, dispatchAuthorization);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            return RepositoryMetadataBackendResult.Failed(RepositoryMetadataFailureCode.InvalidResponse, dispatchAuthorization);
        }
    }

    internal static ProcessStartInfo CreateStartInfo(
        GhExecutableIdentity executable,
        GitHubRepositoryScope repository,
        TrustedGhProfile trustedProfile)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(trustedProfile);

        var startInfo = new ProcessStartInfo
        {
            FileName = executable.ExecutablePath,
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        startInfo.Environment.Clear();
        if (OperatingSystem.IsWindows())
        {
            var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windowsDirectory))
                startInfo.Environment["SystemRoot"] = windowsDirectory;
        }

        startInfo.Environment["GH_CONFIG_DIR"] = trustedProfile.ConfigDirectory;
        startInfo.Environment["GH_HOST"] = TrustedGhProfile.GitHubHost;
        startInfo.Environment["GH_PROMPT_DISABLED"] = "1";
        startInfo.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";

        // These arguments are fixed. The only request-derived value is the validated owner/repository.
        startInfo.ArgumentList.Add("repo");
        startInfo.ArgumentList.Add("view");
        startInfo.ArgumentList.Add($"{TrustedGhProfile.GitHubHost}/{repository.FullName}");
        startInfo.ArgumentList.Add("--json");
        startInfo.ArgumentList.Add(JsonFields);
        return startInfo;
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, Process process, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
                return output.ToString();

            if (output.Length + read > MaximumOutputCharacters)
            {
                TryKill(process);
                throw new OutputLimitException();
            }

            output.Append(buffer, 0, read);
        }
    }

    internal static GitHubRepositoryMetadata? ParseMetadata(string output, GitHubRepositoryScope requestedRepository)
    {
        using var document = JsonDocument.Parse(output);
        var root = document.RootElement;
        var name = RequiredString(root, "name");
        var url = RequiredString(root, "url");
        var visibility = RequiredString(root, "visibility");
        var isPrivate = root.GetProperty("isPrivate").GetBoolean();
        var descriptionElement = root.GetProperty("description");
        var description = descriptionElement.ValueKind == JsonValueKind.Null
            ? null
            : descriptionElement.GetString();

        string? defaultBranch = null;
        var branch = root.GetProperty("defaultBranchRef");
        if (branch.ValueKind != JsonValueKind.Null)
            defaultBranch = RequiredString(branch, "name");

        if (!string.Equals(name, requestedRepository.Repository, StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, TrustedGhProfile.GitHubHost, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort)
            return null;

        var pathSegments = uri.AbsolutePath.Split('/');
        var validVisibility = string.Equals(visibility, "PUBLIC", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(visibility, "PRIVATE", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(visibility, "INTERNAL", StringComparison.OrdinalIgnoreCase);
        if (uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !validVisibility ||
            (string.Equals(visibility, "PRIVATE", StringComparison.OrdinalIgnoreCase) != isPrivate) ||
            pathSegments.Length != 3 || pathSegments[0].Length != 0 ||
            !string.Equals(Uri.UnescapeDataString(pathSegments[1]), requestedRepository.Owner, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Uri.UnescapeDataString(pathSegments[2]), requestedRepository.Repository, StringComparison.OrdinalIgnoreCase))
            return null;

        return new GitHubRepositoryMetadata(name, uri.AbsoluteUri, visibility, isPrivate, description, defaultBranch);
    }

    private static string RequiredString(JsonElement element, string propertyName)
    {
        var value = element.GetProperty(propertyName).GetString();
        return !string.IsNullOrWhiteSpace(value) ? value : throw new JsonException("Required metadata field is missing.");
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
                                          NotSupportedException or ObjectDisposedException)
        {
            // The process may exit while cancellation or output-limit handling is stopping it.
        }
    }

    private static async Task WaitForExitAfterStopAsync(Process process)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
                                          ObjectDisposedException or OperationCanceledException)
        {
            // Do not let cleanup block the caller if the child does not exit promptly.
        }
    }

    private sealed class OutputLimitException : Exception;
}

/// <summary>Validates, authorizes, and dispatches the fixed repository metadata request.</summary>
public sealed class RepositoryMetadataDispatcher
{
    public const string OperationName = "github.repository.metadata";

    private readonly RepositoryMetadataPolicy _policy;
    private readonly GhExecutableIdentity _executable;
    private readonly IGitHubRepositoryMetadataBackend _backend;

    public RepositoryMetadataDispatcher(
        RepositoryMetadataPolicy policy,
        GhExecutableIdentity executable,
        TrustedGhProfile trustedProfile)
        : this(policy, executable, new GhRepositoryMetadataBackend(trustedProfile))
    {
    }

    internal RepositoryMetadataDispatcher(
        RepositoryMetadataPolicy policy,
        GhExecutableIdentity executable,
        IGitHubRepositoryMetadataBackend backend)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _executable = executable ?? throw new ArgumentNullException(nameof(executable));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public async Task<RepositoryMetadataResult> DispatchAsync(
        string? clientId,
        string? owner,
        string? repository,
        CancellationToken cancellationToken = default)
    {
        var validation = RepositoryMetadataRequest.TryCreate(clientId, owner, repository);
        if (!validation.IsValid)
        {
            return new RepositoryMetadataResult(
                null,
                new RepositoryMetadataFailure(RepositoryMetadataFailureCode.ValidationFailed),
                new RepositoryMetadataAuthorizationDecision(false, RepositoryMetadataAuthorizationReason.ValidationFailed, null),
                validation.Issues);
        }

        return await DispatchAsync(validation.Value!, cancellationToken);
    }

    public async Task<RepositoryMetadataResult> DispatchAsync(
        RepositoryMetadataRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var authorization = _policy.Authorize(request, _executable);
        if (!authorization.Allowed)
        {
            return new RepositoryMetadataResult(
                null,
                new RepositoryMetadataFailure(RepositoryMetadataFailureCode.Unauthorized),
                authorization,
                Array.Empty<ValidationIssue>());
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new RepositoryMetadataResult(
                null,
                new RepositoryMetadataFailure(RepositoryMetadataFailureCode.Cancelled),
                authorization,
                Array.Empty<ValidationIssue>());
        }

        var backendResult = await _backend.FetchAsync(request, _executable, _policy, cancellationToken);
        return new RepositoryMetadataResult(
            backendResult.Metadata,
            backendResult.Failure,
            backendResult.Authorization ?? authorization,
            Array.Empty<ValidationIssue>());
    }
}
