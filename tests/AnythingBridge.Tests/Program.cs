using System.Security.Cryptography;
using System.Text;
using AnythingBridge;

var root = Path.Combine(Path.GetTempPath(), "anything-bridge-tests-" + Guid.NewGuid().ToString("N"));
var checks = 0;
Directory.CreateDirectory(root);
try
{
    var bin = Path.Combine(root, "bin");
    Directory.CreateDirectory(bin);
    var executable = Path.Combine(bin, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
    var contents = Encoding.UTF8.GetBytes("not an executable; discovery must not run this");
    await File.WriteAllBytesAsync(executable, contents);
    if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);

    Check(await GhDiscovery.FindAsync(null) is null, "empty PATH");
    Check(await GhDiscovery.FindAsync("relative-path") is null, "relative PATH is ignored");
    Check(await GhDiscovery.FindAsync(new string('x', GhDiscovery.MaximumPathLength + 1)) is null, "oversized PATH rejected");
    var overEntryLimit = string.Join(
        Path.PathSeparator,
        Enumerable.Range(0, GhDiscovery.MaximumPathEntries)
            .Select(index => Path.Combine(root, "missing-" + index))
            .Append(bin));
    Check(await GhDiscovery.FindAsync(overEntryLimit) is null, "PATH entry count is bounded");
    var found = await GhDiscovery.FindAsync(Path.Combine(root, "missing") + Path.PathSeparator + bin);
    Check(found is not null && found.ExecutablePath == executable, "discover gh without launching it");
    Check(found!.Sha256 == Convert.ToHexString(SHA256.HashData(contents)).ToLowerInvariant(), "SHA-256 inventory fingerprint");

    var identityValidation = GhExecutableIdentity.TryCreate(found);
    Check(identityValidation.IsValid, "valid executable identity accepted");
    var identity = identityValidation.Value!;
    Check(!GhExecutableIdentity.TryCreate(new Integration("gh", executable, "not-a-hash")).IsValid,
        "malformed executable fingerprint rejected");
    Check(!GhExecutableIdentity.TryCreate(new Integration("other", executable, found.Sha256)).IsValid,
        "non-gh executable identity rejected");

    if (!OperatingSystem.IsWindows())
    {
        File.SetUnixFileMode(executable, UnixFileMode.UserRead);
        Check(await GhDiscovery.FindAsync(bin) is null, "non-executable ignored");
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    var linkBin = Path.Combine(root, "link-bin");
    Directory.CreateDirectory(linkBin);
    var link = Path.Combine(linkBin, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
    try
    {
        File.CreateSymbolicLink(link, executable);
        var linked = await GhDiscovery.FindAsync(linkBin);
        Check(linked is not null && linked.ExecutablePath == executable, "executable symlink resolves to its target");
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    {
        Console.WriteLine("Symlink check skipped because this host does not permit creating test symlinks.");
    }

    var registry = Path.Combine(root, "registry");
    Check((await Registry.LoadAsync(registry)).Count == 0, "missing registry");
    await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Registry.SaveAsync(registry, found)));
    var entries = await Registry.LoadAsync(registry);
    Check(entries.Count == 1 && entries[0] == found, "concurrent registration and persistence");
    var catalog = Path.Combine(registry, "registry.json");
    await File.WriteAllTextAsync(catalog, """{"version":99,"integrations":[]}""");
    try
    {
        await Registry.SaveAsync(registry, found);
        throw new Exception("unsupported registry was overwritten");
    }
    catch (System.Text.Json.JsonException)
    {
        Check((await File.ReadAllTextAsync(catalog)).Contains("99", StringComparison.Ordinal), "invalid registry preserved");
    }

    try
    {
        await Registry.SaveAsync(registry, new Integration("gh", executable, "bad"));
        throw new Exception("malformed fingerprint was registered");
    }
    catch (ArgumentException)
    {
        Check(true, "malformed fingerprint not registered");
    }

    var clientResult = ClientIdentity.TryCreate("desktop-client");
    var repositoryResult = GitHubRepositoryScope.TryCreate("Acme", "Widgets");
    Check(clientResult.IsValid && repositoryResult.IsValid, "valid client and repository scope accepted");
    Check(repositoryResult.Value!.FullName == "acme/widgets", "repository scope canonicalized");
    Check(!RepositoryMetadataRequest.TryCreate("client/other", "acme", "widgets").IsValid,
        "invalid client identifier rejected");
    Check(!RepositoryMetadataRequest.TryCreate("client", "--repo", "widgets").IsValid,
        "option-like owner rejected");
    Check(!RepositoryMetadataRequest.TryCreate("client", "acme", "../widgets").IsValid,
        "repository traversal rejected");
    Check(!RepositoryMetadataRequest.TryCreate("client", "acme", new string('r', 101)).IsValid,
        "oversized repository name rejected");

    var policy = new RepositoryMetadataPolicy();
    var backend = new RecordingMetadataBackend();
    var dispatcher = new RepositoryMetadataDispatcher(policy, identity, backend);
    var invalidRequest = await dispatcher.DispatchAsync("desktop-client", "--repo", "widgets");
    Check(invalidRequest.Failure?.Code == RepositoryMetadataFailureCode.ValidationFailed &&
          invalidRequest.ValidationIssues.Any(issue => issue.Field == "owner") && backend.CallCount == 0,
        "dispatch returns structured validation errors before authorization");
    var deniedByDefault = await dispatcher.DispatchAsync("desktop-client", "acme", "widgets");
    Check(deniedByDefault.Failure?.Code == RepositoryMetadataFailureCode.Unauthorized && backend.CallCount == 0,
        "inventory and request do not authorize dispatch");

    var explicitGrant = policy.GrantRepositoryMetadata(clientResult.Value!, repositoryResult.Value!, identity);
    var wrongClient = await dispatcher.DispatchAsync("other-client", "acme", "widgets");
    Check(wrongClient.Authorization.Reason == RepositoryMetadataAuthorizationReason.NoMatchingGrant && backend.CallCount == 0,
        "grant is scoped to the client");
    var wrongOwner = await dispatcher.DispatchAsync("desktop-client", "another-owner", "widgets");
    Check(wrongOwner.Authorization.Reason == RepositoryMetadataAuthorizationReason.NoMatchingGrant && backend.CallCount == 0,
        "grant is scoped to the exact owner");
    var wrongRepository = await dispatcher.DispatchAsync("desktop-client", "acme", "another-repository");
    Check(wrongRepository.Authorization.Reason == RepositoryMetadataAuthorizationReason.NoMatchingGrant && backend.CallCount == 0,
        "grant is scoped to the exact repository");

    var changedExecutable = GhExecutableIdentity.TryCreate(new Integration("gh", executable, new string('0', 64))).Value!;
    var changedExecutableDispatcher = new RepositoryMetadataDispatcher(policy, changedExecutable, backend);
    var wrongExecutable = await changedExecutableDispatcher.DispatchAsync("desktop-client", "acme", "widgets");
    Check(wrongExecutable.Authorization.Reason == RepositoryMetadataAuthorizationReason.NoMatchingGrant && backend.CallCount == 0,
        "grant is scoped to the inventoried executable identity");

    var authorized = await dispatcher.DispatchAsync("desktop-client", "ACME", "WIDGETS");
    Check(authorized.Failure is null && authorized.Metadata?.Name == "widgets" && backend.CallCount == 1,
        "explicit grant dispatches the fixed metadata operation");
    Check(authorized.Authorization.Allowed && backend.LastRepository?.FullName == "acme/widgets",
        "dispatch uses the validated exact repository scope");

    Check(policy.Revoke(explicitGrant), "grant revocation succeeds");
    var revoked = await dispatcher.DispatchAsync("desktop-client", "acme", "widgets");
    Check(revoked.Authorization.Reason == RepositoryMetadataAuthorizationReason.GrantRevoked && backend.CallCount == 1,
        "revocation is rechecked at dispatch");
    Check(!policy.Revoke(explicitGrant), "revoked grant cannot be revoked twice");

    var queuedGrant = policy.GrantRepositoryMetadata(clientResult.Value!, repositoryResult.Value!, identity);
    backend.BeforeDispatch = () =>
    {
        policy.Revoke(queuedGrant);
        backend.BeforeDispatch = null;
    };
    var revokedBeforeProcessStart = await dispatcher.DispatchAsync("desktop-client", "acme", "widgets");
    Check(revokedBeforeProcessStart.Authorization.Reason == RepositoryMetadataAuthorizationReason.GrantRevoked &&
          revokedBeforeProcessStart.Failure?.Code == RepositoryMetadataFailureCode.Unauthorized && backend.CallCount == 1,
        "revocation between authorization and process start prevents dispatch");

    await File.WriteAllBytesAsync(executable, Encoding.UTF8.GetBytes("replacement binary contents"));
    if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    var replacedExecutable = await GhDiscovery.InspectAsync(executable);
    var replacedIdentity = GhExecutableIdentity.TryCreate(replacedExecutable);
    Check(replacedIdentity.IsValid && !identity.Matches(replacedIdentity.Value),
        "executable replacement changes the inventory fingerprint");

    var output = new StringWriter();
    var error = new StringWriter();
    Check(await BridgeCommand.RunAsync(["serve"], output, error) == 2, "unsupported CLI command rejected");
    Console.WriteLine($"All {checks} checks passed.");
    return 0;
}
finally
{
    Directory.Delete(root, true);
}

void Check(bool condition, string description)
{
    checks++;
    if (!condition)
        throw new Exception("Failed: " + description);
}

sealed class RecordingMetadataBackend : IGitHubRepositoryMetadataBackend
{
    public int CallCount { get; private set; }
    public GitHubRepositoryScope? LastRepository { get; private set; }
    public Action? BeforeDispatch { get; set; }

    public Task<RepositoryMetadataBackendResult> FetchAsync(
        RepositoryMetadataRequest request,
        GhExecutableIdentity executable,
        RepositoryMetadataPolicy policy,
        CancellationToken cancellationToken)
    {
        BeforeDispatch?.Invoke();
        var authorization = policy.AuthorizeAtDispatch(request, executable, () => CallCount++);
        if (!authorization.Allowed)
        {
            return Task.FromResult(RepositoryMetadataBackendResult.Failed(
                RepositoryMetadataFailureCode.Unauthorized,
                authorization));
        }

        LastRepository = request.Repository;
        return Task.FromResult(RepositoryMetadataBackendResult.Success(
            new GitHubRepositoryMetadata(request.Repository.Repository, $"https://github.com/{request.Repository.FullName}", "PUBLIC", false, null, "main"),
            authorization));
    }
}
