using System.Diagnostics;
using System.Security;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace AnythingBridge;

internal interface IScopedIntegrationDispatcher
{
    Task<CallToolResult> DispatchAsync(
        ScopedIntegration integration,
        CancellationToken cancellationToken);
}

/// <summary>
/// Executes only the closed adapter selected from a freshly authorized catalog entry.
/// The HTTP layer must reauthorize the current bearer against the exact catalog entry
/// immediately before calling this dispatcher.
/// </summary>
internal sealed class ScopedIntegrationDispatcher : IScopedIntegrationDispatcher
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly Func<string, TrustedGhProfile?> _profileFactory;
    private readonly Func<Process, bool>? _githubProcessStarter;
    private readonly IDotnetSdkProcessRunner? _dotnetRunner;

    /// <summary>Production construction uses the standard per-user GitHub CLI profile and real process runners.</summary>
    internal ScopedIntegrationDispatcher()
        : this(CreateDefaultProfile)
    {
    }

    /// <summary>
    /// Internal fixture seams. Never expose this constructor to an HTTP request or operator command.
    /// </summary>
    internal ScopedIntegrationDispatcher(
        Func<string, TrustedGhProfile?> profileFactory,
        Func<Process, bool>? githubProcessStarter = null,
        IDotnetSdkProcessRunner? dotnetRunner = null)
    {
        _profileFactory = profileFactory ?? throw new ArgumentNullException(nameof(profileFactory));
        _githubProcessStarter = githubProcessStarter;
        _dotnetRunner = dotnetRunner;
    }

    public async Task<CallToolResult> DispatchAsync(
        ScopedIntegration integration,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (integration is null || !integration.Enabled)
                return Failed();

            var result = integration.Kind switch
            {
                ScopedIntegrationCatalog.GitHubRepositoryMetadataKind =>
                    await DispatchGitHubAsync(integration, cancellationToken),
                ScopedIntegrationCatalog.DotnetSdkInventoryKind =>
                    await DispatchDotnetAsync(integration, cancellationToken),
                ScopedIntegrationCatalog.DotnetSdkVersionKind =>
                    await DispatchDotnetVersionAsync(integration, cancellationToken),
                ScopedIntegrationCatalog.GitRecentFirstParentCommitsKind =>
                    await DispatchGitRecentFirstParentCommitsAsync(integration, cancellationToken),
                ScopedIntegrationCatalog.GitRecentFirstParentMetadataKind =>
                    await DispatchGitRecentFirstParentMetadataAsync(integration, cancellationToken),
                _ => Failed()
            };
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed();
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Do not return paths, profile contents, process stderr, or other local details.
            return Failed();
        }
    }

    private async Task<CallToolResult> DispatchGitHubAsync(
        ScopedIntegration integration,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(integration.Account) ||
            string.IsNullOrWhiteSpace(integration.Owner) ||
            string.IsNullOrWhiteSpace(integration.Repository))
            return Failed();

        var profile = _profileFactory(integration.Account);
        if (profile is null ||
            !string.Equals(profile.Account, integration.Account, StringComparison.OrdinalIgnoreCase))
            return Failed();

        var executableResult = GhExecutableIdentity.TryCreate(
            new Integration("gh", integration.ExecutablePath, integration.Sha256));
        var clientResult = ClientIdentity.TryCreate(integration.Id);
        var requestResult = RepositoryMetadataRequest.TryCreate(
            integration.Id, integration.Owner, integration.Repository);

        if (!executableResult.IsValid || !clientResult.IsValid || !requestResult.IsValid)
            return Failed();

        var executable = executableResult.Value!;
        var request = requestResult.Value!;

        // The outer scoped gateway has already reauthorized this exact catalog item
        // against the authenticated client's grant. This short-lived legacy policy
        // bridges that decision into the existing adapter's final in-process gate.
        var adapterPolicy = new RepositoryMetadataPolicy();
        adapterPolicy.GrantRepositoryMetadata(
            clientResult.Value!, request.Repository, executable);

        var backend = _githubProcessStarter is null
            ? new GhRepositoryMetadataBackend(profile)
            : new GhRepositoryMetadataBackend(profile, _githubProcessStarter);

        var dispatcher = new RepositoryMetadataDispatcher(adapterPolicy, executable, backend);
        var result = await dispatcher.DispatchAsync(request, cancellationToken);

        return result.Failure is null && result.Metadata is not null
            ? Success(result.Metadata)
            : Failed();
    }

    private async Task<CallToolResult> DispatchDotnetAsync(
        ScopedIntegration integration,
        CancellationToken cancellationToken)
    {
        // Repeat the reviewed per-platform host check so a hand-edited catalog
        // cannot select another executable or a host from another platform.
        var standardHost = DotnetSdkHostPin.DefaultHost();
        if (standardHost is null ||
            integration.Account is not null ||
            integration.Owner is not null ||
            integration.Repository is not null ||
            !PathEquals(integration.ExecutablePath, standardHost))
            return Failed();

        var pin = await DotnetSdkHostPin.TryCreateAsync(
            standardHost, integration.Sha256, cancellationToken);
        if (pin is null)
            return Failed();

        var probe = new DotnetSdkHostProbe(_dotnetRunner);
        var result = await probe.RunAsync(pin, cancellationToken);
        if (!result.Succeeded || result.Inventory is null)
            return Failed();

        return Success(new DotnetInventoryResponse(1, pin.Sha256, result.Inventory));
    }

    private async Task<CallToolResult> DispatchDotnetVersionAsync(ScopedIntegration integration, CancellationToken cancellationToken)
    {
        var standardHost = DotnetSdkHostPin.DefaultHost();
        if (standardHost is null || integration.Account is not null || integration.Owner is not null || integration.Repository is not null ||
            !PathEquals(integration.ExecutablePath, standardHost)) return Failed();
        var pin = await DotnetSdkHostPin.TryCreateAsync(standardHost, integration.Sha256, cancellationToken);
        if (pin is null) return Failed();
        var result = await new DotnetSdkVersionProbe(_dotnetRunner).RunAsync(pin, cancellationToken);
        return result.Succeeded && result.SdkVersion is not null
            ? Success(new DotnetVersionResponse(1, pin.Sha256, result.SdkVersion)) : Failed();
    }

    private static async Task<CallToolResult> DispatchGitRecentFirstParentCommitsAsync(
        ScopedIntegration integration,
        CancellationToken cancellationToken)
    {
        if (integration.Account is not null || integration.Owner is not null || integration.Repository is not null ||
            integration.RepositoryRoot is null || integration.SchemaId is null ||
            !CommandSchemaRegistry.IsValidId(integration.SchemaId) ||
            !CommandExecutableDiscovery.IsSha256(integration.SchemaSha256))
            return Failed();

        var pin = await GitExecutablePin.TryCreateDefaultHostAsync(integration.Sha256, cancellationToken);
        if (pin is null || !PathEquals(integration.ExecutablePath, pin.ExecutablePath))
            return Failed();

        var result = await new GitHeadProbe().RunRecentFirstParentCommitsAsync(
            pin, integration.RepositoryRoot, cancellationToken);
        return result.Succeeded && result.CommitObjectIds is not null
            ? Success(new GitRecentFirstParentCommitsResponse(1, result.CommitObjectIds))
            : Failed();
    }

    private static async Task<CallToolResult> DispatchGitRecentFirstParentMetadataAsync(
        ScopedIntegration integration, CancellationToken cancellationToken)
    {
        if (integration.Account is not null || integration.Owner is not null || integration.Repository is not null ||
            integration.RepositoryRoot is null || integration.SchemaId is not null || integration.SchemaSha256 is not null)
            return Failed();
        var pin = await GitExecutablePin.TryCreateDefaultHostAsync(integration.Sha256, cancellationToken);
        if (pin is null || !PathEquals(integration.ExecutablePath, pin.ExecutablePath)) return Failed();
        var result = await new GitHeadProbe().RunRecentFirstParentMetadataAsync(pin, integration.RepositoryRoot, cancellationToken);
        return result.Succeeded && result.Commits is not null
            ? Success(new GitRecentFirstParentMetadataResponse(1, result.Commits)) : Failed();
    }

    private static TrustedGhProfile? CreateDefaultProfile(string account)
    {
        var result = TrustedGhProfile.TryCreate(account);
        return result.IsValid ? result.Value : null;
    }

    private static bool PathEquals(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), comparison);
    }

    private sealed record GitRecentFirstParentCommitsResponse(int Version, IReadOnlyList<string> CommitObjectIds);
    private sealed record GitRecentFirstParentMetadataResponse(int Version, IReadOnlyList<GitRecentFirstParentCommitMetadata> Commits);

    private static CallToolResult Success<T>(T value)
    {
        var json = JsonSerializer.SerializeToElement(value, JsonOptions);
        return new CallToolResult
        {
            StructuredContent = json,
            Content = [new TextContentBlock { Text = json.GetRawText() }]
        };
    }

    private static CallToolResult Failed() =>
        new()
        {
            IsError = true,
            Content = [new TextContentBlock
            {
                Text = "The scoped integration call could not be completed."
            }]
        };

    private static bool IsExpectedFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or
            ArgumentException or InvalidOperationException or NotSupportedException or
            JsonException or FormatException;

    private sealed record DotnetInventoryResponse(
        int Version,
        string ExecutableSha256,
        DotnetSdkInventory Inventory);

    private sealed record DotnetVersionResponse(int Version, string ExecutableSha256, string SdkVersion);
}
