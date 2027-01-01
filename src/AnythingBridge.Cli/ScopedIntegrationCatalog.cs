using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace AnythingBridge;

/// <summary>A typed inert pin. Enabled is deliberately excluded from the scope binding.</summary>
internal sealed record ScopedIntegration(string Id, Guid Generation, string Kind, bool Enabled,
    string ExecutablePath, string Sha256, string? Account, string? Owner, string? Repository,
    string? RepositoryRoot = null, string? SchemaId = null, string? SchemaSha256 = null)
{
    internal string ScopeFingerprint =>
        Convert.ToHexString(SHA256.HashData(ScopedIntegrationCatalog.SerializeScope(this))).ToLowerInvariant();
}

/// <summary>Bounded operator catalog. It stores descriptors, not execution grants or commands.</summary>
internal static class ScopedIntegrationCatalog
{
    internal const string GitHubRepositoryMetadataKind = "github_repository_metadata";
    internal const string DotnetSdkInventoryKind = "dotnet_sdk_inventory";
    internal const string DotnetSdkVersionKind = "dotnet_sdk_version";
    internal const string GitRecentFirstParentCommitsKind = "git_recent_first_parent_commits";
    internal const string GitRecentFirstParentMetadataKind = "git_recent_first_parent_metadata";
    internal const int MaximumIntegrations = 16;
    private const int MaximumBytes = 32 * 1024;
    private const int MaximumPathCharacters = 32_768;
    private const int LockWaitMilliseconds = 2_000;
    private const int LockPollMilliseconds = 50;
    private const int Version = 1;
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 8
    };

    private enum PathState { Missing, RegularFile, Invalid }

    /// <summary>Missing, malformed or inaccessible catalog returns null; caller cancellation propagates.</summary>
    internal static async Task<IReadOnlyList<ScopedIntegration>?> ReadAsync(
        string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return TryGetCatalogPath(path, out var fullPath)
            ? await ReadFileAsync(fullPath, cancellationToken) : null;
    }

    /// <summary>Explicitly creates only a new empty catalog in an existing operator directory.</summary>
    internal static async Task<bool> InitializeAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetCatalogPath(path, out var fullPath))
            return false;
        var fileLock = await AcquireLockAsync(fullPath + ".lock", cancellationToken);
        if (fileLock is null)
            return false;
        await using (fileLock)
        {
            if (GetPathState(fullPath) != PathState.Missing)
                return false;
            return await WriteAtomicallyAsync(fullPath, Array.Empty<ScopedIntegration>(), true, cancellationToken);
        }
    }

    /// <summary>Registration creates a fresh disabled generation. It never launches the executable.</summary>
    internal static async Task<ScopedIntegration?> RegisterAsync(string path, string id, string kind,
        string executablePath, string sha256, string? account = null, string? owner = null,
        string? repository = null, CancellationToken cancellationToken = default)
        => await RegisterCoreAsync(path, id, kind, executablePath, sha256, account, owner, repository,
            null, null, null, cancellationToken);

    internal static async Task<ScopedIntegration?> RegisterGitAsync(
        string path,
        string id,
        string repositoryRoot,
        GeneratedMcpContract contract,
        CancellationToken cancellationToken = default)
    {
        if (contract is null || contract.Kind != GeneratedMcpKind.GitRecentFirstParentCommits ||
            contract.ReviewedSchema is not { } record || contract.SchemaSha256 is not { } schemaSha256 ||
            !GeneratedMcpContract.TryCreateReviewedSchema("git", record, out _))
            return null;

        var pin = await GitExecutablePin.TryCreateDefaultHostAsync(
            record.Schema.Executable.Sha256, cancellationToken);
        if (pin is null || !string.Equals(pin.ExecutablePath, record.Schema.Executable.ExecutablePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            !GitRepositoryRoot.TryValidate(repositoryRoot, out var canonicalRepositoryRoot, cancellationToken))
            return null;

        return await RegisterCoreAsync(path, id, GitRecentFirstParentCommitsKind, pin.ExecutablePath, pin.Sha256,
            null, null, null, canonicalRepositoryRoot, record.Id, schemaSha256, cancellationToken);
    }

    internal static async Task<ScopedIntegration?> RegisterGitMetadataAsync(string path, string id,
        string repositoryRoot, string sha256, CancellationToken cancellationToken = default)
    {
        var pin = await GitExecutablePin.TryCreateDefaultHostAsync(sha256, cancellationToken);
        if (pin is null || !GitRepositoryRoot.TryValidate(repositoryRoot, out var canonicalRoot, cancellationToken))
            return null;
        return await RegisterCoreAsync(path, id, GitRecentFirstParentMetadataKind, pin.ExecutablePath, pin.Sha256,
            null, null, null, canonicalRoot, null, null, cancellationToken);
    }

    private static async Task<ScopedIntegration?> RegisterCoreAsync(
        string path, string id, string kind, string executablePath, string sha256,
        string? account, string? owner, string? repository, string? repositoryRoot,
        string? schemaId, string? schemaSha256, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetCatalogPath(path, out var fullPath) ||
            !TryCreateIntegration(id, Guid.NewGuid(), kind, false, executablePath, sha256, account,
                owner, repository, repositoryRoot, schemaId, schemaSha256, out var integration))
            return null;

        var fileLock = await AcquireLockAsync(fullPath + ".lock", cancellationToken);
        if (fileLock is null)
            return null;
        await using (fileLock)
        {
            var current = await ReadFileAsync(fullPath, cancellationToken);
            if (current is null || current.Count >= MaximumIntegrations ||
                current.Any(item => string.Equals(item.Id, integration!.Id, StringComparison.Ordinal) ||
                                    item.Generation == integration.Generation))
                return null;
            return await WriteAtomicallyAsync(fullPath, current.Append(integration!).ToArray(), false,
                cancellationToken) ? integration : null;
        }
    }

    /// <summary>Only the Enabled flag changes; unknown IDs and no-ops return false.</summary>
    internal static async Task<bool> SetEnabledAsync(string path, string id, bool enabled,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetCatalogPath(path, out var fullPath) || !IsValidId(id))
            return false;
        var fileLock = await AcquireLockAsync(fullPath + ".lock", cancellationToken);
        if (fileLock is null)
            return false;
        await using (fileLock)
        {
            var current = await ReadFileAsync(fullPath, cancellationToken);
            if (current is null)
                return false;
            var replacement = current.ToArray();
            var index = Array.FindIndex(replacement, item => string.Equals(item.Id, id, StringComparison.Ordinal));
            if (index < 0 || replacement[index].Enabled == enabled)
                return false;
            replacement[index] = replacement[index] with { Enabled = enabled };
            return await WriteAtomicallyAsync(fullPath, replacement, false, cancellationToken);
        }
    }

    /// <summary>Remove the exact ID; corrupt/missing state and unknown IDs are not rewritten.</summary>
    internal static async Task<bool> RemoveAsync(string path, string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetCatalogPath(path, out var fullPath) || !IsValidId(id))
            return false;
        var fileLock = await AcquireLockAsync(fullPath + ".lock", cancellationToken);
        if (fileLock is null)
            return false;
        await using (fileLock)
        {
            var current = await ReadFileAsync(fullPath, cancellationToken);
            if (current is null)
                return false;
            var replacement = current.Where(item => !string.Equals(item.Id, id, StringComparison.Ordinal)).ToArray();
            if (replacement.Length == current.Count)
                return false;
            return await WriteAtomicallyAsync(fullPath, replacement, false, cancellationToken);
        }
    }

    private static async Task<IReadOnlyList<ScopedIntegration>?> ReadFileAsync(
        string fullPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GetPathState(fullPath) != PathState.RegularFile)
            return null;
        try
        {
            await using var stream = OperatingSystem.IsLinux()
                ? LinuxRegularFile.OpenRead(fullPath)
                : new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, bufferSize: 4096,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            cancellationToken.ThrowIfCancellationRequested();
            if (stream.Length > MaximumBytes)
                return null;
            var bytes = new byte[MaximumBytes + 1];
            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (count == 0 || count > MaximumBytes || GetPathState(fullPath) != PathState.RegularFile)
                return null;
            using var document = JsonDocument.Parse(bytes.AsMemory(0, count), DocumentOptions);
            var valid = TryParseCatalog(document.RootElement, out var entries);
            cancellationToken.ThrowIfCancellationRequested();
            return valid ? Array.AsReadOnly(entries) : null;
        }
        catch (Exception ex) when (IsStorageFailure(ex) || ex is JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static bool TryParseCatalog(JsonElement root, out ScopedIntegration[] entries)
    {
        entries = [];
        if (!HasExactProperties(root, "version", "integrations") ||
            root.GetProperty("version").ValueKind != JsonValueKind.Number ||
            !root.GetProperty("version").TryGetInt32(out var version) || version != Version ||
            root.GetProperty("integrations").ValueKind != JsonValueKind.Array)
            return false;

        var rows = root.GetProperty("integrations");
        if (rows.GetArrayLength() > MaximumIntegrations)
            return false;
        var parsed = new List<ScopedIntegration>(rows.GetArrayLength());
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var generations = new HashSet<Guid>();
        foreach (var element in rows.EnumerateArray())
        {
            if (!TryParseIntegration(element, out var integration) ||
                !ids.Add(integration!.Id) || !generations.Add(integration.Generation))
                return false;
            parsed.Add(integration);
        }
        entries = parsed.ToArray();
        return true;
    }

    private static bool TryParseIntegration(JsonElement element, out ScopedIntegration? integration)
    {
        integration = null;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("kind", out var kindElement) || kindElement.ValueKind != JsonValueKind.String)
            return false;
        var kind = kindElement.GetString();
        string[] expected = kind switch
        {
            GitHubRepositoryMetadataKind => ["id", "generation", "kind", "enabled", "executablePath", "sha256",
                "account", "owner", "repository"],
            DotnetSdkInventoryKind => ["id", "generation", "kind", "enabled", "executablePath", "sha256"],
            DotnetSdkVersionKind => ["id", "generation", "kind", "enabled", "executablePath", "sha256"],
            GitRecentFirstParentCommitsKind => ["id", "generation", "kind", "enabled", "executablePath", "sha256",
                "repositoryRoot", "schemaId", "schemaSha256"],
            GitRecentFirstParentMetadataKind => ["id", "generation", "kind", "enabled", "executablePath", "sha256",
                "repositoryRoot"],
            _ => []
        };
        if (expected.Length == 0 || !HasExactProperties(element, expected))
            return false;
        var id = ReadString(element, "id");
        var generationText = ReadString(element, "generation");
        var enabled = element.GetProperty("enabled");
        var executablePath = ReadString(element, "executablePath");
        var sha = ReadString(element, "sha256");
        if (id is null || generationText is not { Length: 32 } ||
            !Guid.TryParseExact(generationText, "N", out var generation) || generation == Guid.Empty ||
            enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            executablePath is null || sha is null)
            return false;
        var account = kind == GitHubRepositoryMetadataKind ? ReadString(element, "account") : null;
        var owner = kind == GitHubRepositoryMetadataKind ? ReadString(element, "owner") : null;
        var repository = kind == GitHubRepositoryMetadataKind ? ReadString(element, "repository") : null;
        var repositoryRoot = kind is GitRecentFirstParentCommitsKind or GitRecentFirstParentMetadataKind ? ReadString(element, "repositoryRoot") : null;
        var schemaId = kind == GitRecentFirstParentCommitsKind ? ReadString(element, "schemaId") : null;
        var schemaSha256 = kind == GitRecentFirstParentCommitsKind ? ReadString(element, "schemaSha256") : null;
        return TryCreateIntegration(id, generation, kind!, enabled.GetBoolean(), executablePath, sha,
            account, owner, repository, repositoryRoot, schemaId, schemaSha256, out integration);
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool HasExactProperties(JsonElement element, params string[] expected)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        var remaining = new HashSet<string>(expected, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!remaining.Remove(property.Name))
                return false;
        return remaining.Count == 0;
    }

    private static bool TryCreateIntegration(string? id, Guid generation, string? kind, bool enabled,
        string? executablePath, string? sha256, string? account, string? owner, string? repository,
        string? repositoryRoot, string? schemaId, string? schemaSha256,
        out ScopedIntegration? integration)
    {
        integration = null;
        if (!IsValidId(id) || generation == Guid.Empty ||
            kind is not (GitHubRepositoryMetadataKind or DotnetSdkInventoryKind or DotnetSdkVersionKind or GitRecentFirstParentCommitsKind or GitRecentFirstParentMetadataKind) ||
            !TryGetCanonicalExecutablePath(kind, executablePath, out var canonicalPath) ||
            sha256 is not { Length: 64 } || !sha256.All(Uri.IsHexDigit))
            return false;
        if (kind == GitHubRepositoryMetadataKind)
        {
            var accountValidation = GitHubRepositoryScope.TryCreate(account, "profile");
            var repositoryValidation = GitHubRepositoryScope.TryCreate(owner, repository);
            if (!accountValidation.IsValid || !repositoryValidation.IsValid)
                return false;
            integration = new ScopedIntegration(id!, generation, kind, enabled, canonicalPath,
                sha256.ToLowerInvariant(), accountValidation.Value!.Owner,
                repositoryValidation.Value!.Owner, repositoryValidation.Value!.Repository);
            return true;
        }
        if (kind is GitRecentFirstParentCommitsKind or GitRecentFirstParentMetadataKind)
        {
            if (account is not null || owner is not null || repository is not null ||
                !TryGetCanonicalLocalResource(repositoryRoot, out var canonicalRepositoryRoot) ||
                (kind == GitRecentFirstParentCommitsKind && (schemaId is null || !CommandSchemaRegistry.IsValidId(schemaId) ||
                schemaSha256 is not { Length: 64 } || !schemaSha256.All(Uri.IsHexDigit))) ||
                (kind == GitRecentFirstParentMetadataKind && (schemaId is not null || schemaSha256 is not null)))
                return false;
            integration = new ScopedIntegration(id!, generation, kind, enabled, canonicalPath,
                sha256.ToLowerInvariant(), null, null, null, canonicalRepositoryRoot, schemaId,
                schemaSha256?.ToLowerInvariant());
            return true;
        }
        if (account is not null || owner is not null || repository is not null || repositoryRoot is not null ||
            schemaId is not null || schemaSha256 is not null)
            return false;
        integration = new ScopedIntegration(id!, generation, kind, enabled, canonicalPath,
            sha256.ToLowerInvariant(), null, null, null);
        return true;
    }

    private static bool IsValidId(string? id) =>
        id is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(id[0]) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static bool TryGetCanonicalExecutablePath(string kind, string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaximumPathCharacters ||
            !Path.IsPathFullyQualified(path) || !IsWellFormedUnicode(path))
            return false;
        try
        {
            var canonical = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(canonical, path, comparison) || !IsLocalPath(canonical))
                return false;
            var name = kind switch
            {
                GitHubRepositoryMetadataKind => OperatingSystem.IsWindows() ? "gh.exe" : "gh",
                DotnetSdkInventoryKind => OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet",
                DotnetSdkVersionKind => OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet",
                GitRecentFirstParentCommitsKind or GitRecentFirstParentMetadataKind => OperatingSystem.IsWindows() ? "git.exe" : "git",
                _ => string.Empty
            };
            if (name.Length == 0 || !string.Equals(Path.GetFileName(canonical), name, comparison) ||
                kind is GitRecentFirstParentCommitsKind or GitRecentFirstParentMetadataKind && !GitExecutablePin.IsDefaultHostPath(canonical))
                return false;
            // Structural validation only. The operator command and, later,
            // the actual adapter must verify the live executable pin.
            fullPath = canonical;
            return true;
        }
        catch (Exception ex) when (IsStorageFailure(ex)) { return false; }
    }

    private static bool TryGetCanonicalLocalResource(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaximumPathCharacters ||
            !Path.IsPathFullyQualified(path) || !IsWellFormedUnicode(path))
            return false;
        try
        {
            var canonical = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(canonical, path, comparison) || !IsLocalPath(canonical) ||
                string.Equals(canonical, Path.GetPathRoot(canonical), comparison))
                return false;
            fullPath = canonical;
            return true;
        }
        catch (Exception ex) when (IsStorageFailure(ex)) { return false; }
    }

    private static bool TryGetCatalogPath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaximumPathCharacters - ".lock".Length ||
            !Path.IsPathFullyQualified(path) || !IsWellFormedUnicode(path))
            return false;
        try
        {
            var canonical = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(canonical, path, comparison) || !IsLocalPath(canonical) ||
                string.IsNullOrEmpty(Path.GetFileName(canonical)))
                return false;
            var parent = Path.GetDirectoryName(canonical);
            if (string.IsNullOrEmpty(parent))
                return false;
            HttpClientGrantStore.EnsureNoReparseDirectoryChain(parent, allowFinalMissing: false);
            fullPath = canonical;
            return true;
        }
        catch (Exception ex) when (IsStorageFailure(ex)) { return false; }
    }

    private static bool IsLocalPath(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                return false;
            var drive = Path.GetPathRoot(path);
            return drive is not null && new DriveInfo(drive).DriveType == DriveType.Fixed;
        }
        // A mounted filesystem may still be remote; operators must choose a
        // protected local directory, not a network/synchronized volume.
        return !path.StartsWith("//", StringComparison.Ordinal);
    }

    private static PathState GetPathState(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                ? PathState.Invalid : PathState.RegularFile;
        }
        catch (FileNotFoundException) { return PathState.Missing; }
        catch (DirectoryNotFoundException) { return PathState.Missing; }
        catch (Exception ex) when (IsStorageFailure(ex)) { return PathState.Invalid; }
    }

    private static async Task<FileStream?> AcquireLockAsync(string lockPath, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GetPathState(lockPath) == PathState.Invalid)
                return null;
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None,
                    BufferSize = 1, Options = FileOptions.None
                };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                var fileLock = new FileStream(lockPath, options);
                if (GetPathState(lockPath) != PathState.RegularFile)
                {
                    await fileLock.DisposeAsync();
                    return null;
                }
                return fileLock;
            }
            catch (IOException)
            {
                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= LockWaitMilliseconds)
                    return null;
                await Task.Delay(LockPollMilliseconds, cancellationToken);
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }
        }
    }

    private static async Task<bool> WriteAtomicallyAsync(string livePath,
        IReadOnlyCollection<ScopedIntegration> entries, bool createOnly, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!TrySerializeCatalog(entries, out var bytes))
            return false;
        if (GetPathState(livePath) != (createOnly ? PathState.Missing : PathState.RegularFile))
            return false;
        var parent = Path.GetDirectoryName(livePath);
        if (string.IsNullOrEmpty(parent))
            return false;
        var temporary = Path.Combine(parent, $".{Path.GetFileName(livePath)}.{Guid.NewGuid():N}.tmp");
        var ownedStage = false;
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                BufferSize = 4096, Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, options))
            {
                ownedStage = true;
                await stream.WriteAsync(bytes, token);
                await stream.FlushAsync(token);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            if (createOnly)
                File.Move(temporary, livePath, overwrite: false);
            else
            {
                if (GetPathState(livePath) != PathState.RegularFile)
                    return false;
                File.Move(temporary, livePath, overwrite: true);
            }
            ownedStage = false;
            return true;
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            token.ThrowIfCancellationRequested();
            return false;
        }
        finally
        {
            // Never delete a pre-existing path if CreateNew failed. Only clean
            // the temp file actually owned by this mutation.
            if (ownedStage)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (IsStorageFailure(ex)) { }
            }
        }
    }

    private static bool TrySerializeCatalog(IReadOnlyCollection<ScopedIntegration> entries, out byte[] bytes)
    {
        bytes = [];
        if (entries.Count > MaximumIntegrations)
            return false;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", Version);
            writer.WriteStartArray("integrations");
            foreach (var entry in entries)
                WriteIntegration(writer, entry, includeEnabled: true);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        bytes = buffer.ToArray();
        return bytes.Length <= MaximumBytes;
    }

    private static void WriteIntegration(Utf8JsonWriter writer, ScopedIntegration entry, bool includeEnabled)
    {
        writer.WriteStartObject();
        // Version the canonical binding independently of the displayed
        // catalog; future scope semantics must not reuse an old binding.
        if (!includeEnabled)
            writer.WriteNumber("scopeVersion", Version);
        writer.WriteString("id", entry.Id);
        writer.WriteString("generation", entry.Generation.ToString("N"));
        writer.WriteString("kind", entry.Kind);
        if (includeEnabled)
            writer.WriteBoolean("enabled", entry.Enabled);
        writer.WriteString("executablePath", entry.ExecutablePath);
        writer.WriteString("sha256", entry.Sha256);
        if (entry.Kind == GitHubRepositoryMetadataKind)
        {
            writer.WriteString("account", entry.Account);
            writer.WriteString("owner", entry.Owner);
            writer.WriteString("repository", entry.Repository);
        }
        else if (entry.Kind == GitRecentFirstParentCommitsKind)
        {
            writer.WriteString("repositoryRoot", entry.RepositoryRoot);
            writer.WriteString("schemaId", entry.SchemaId);
            writer.WriteString("schemaSha256", entry.SchemaSha256);
        }
        else if (entry.Kind == GitRecentFirstParentMetadataKind)
            writer.WriteString("repositoryRoot", entry.RepositoryRoot);
        writer.WriteEndObject();
    }

    internal static byte[] SerializeScope(ScopedIntegration integration)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteIntegration(writer, integration, includeEnabled: false);
        return buffer.ToArray();
    }

    private static bool IsWellFormedUnicode(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]))
            {
                if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1]))
                    return false;
                index++;
            }
            else if (char.IsLowSurrogate(value[index]))
                return false;
        }
        return true;
    }

    private static bool IsStorageFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or
                     NotSupportedException or InvalidOperationException or FormatException or System.Security.SecurityException;
}
