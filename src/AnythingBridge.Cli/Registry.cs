using System.Text.Json;

namespace AnythingBridge;

public static class Registry
{
    private const int SchemaVersion = 2;
    private const int MaximumBytes = RegistryManifestValidator.MaximumBytes;
    private const string InventoryTrust = "inventory-only";
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private sealed record Catalog(int Version, List<Integration> Integrations, string? Trust = null, string? Source = null);

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnythingBridge");

    private static string Live(string directory) => Path.Combine(directory, "registry.json");
    private static string Backup(string directory) => Path.Combine(directory, "registry.previous.json");

    public static Task<IReadOnlyList<Integration>> LoadAsync(string directory) =>
        LoadAsync(directory, CancellationToken.None);

    public static async Task<IReadOnlyList<Integration>> LoadAsync(string directory, CancellationToken cancellationToken) =>
        (await ReadCurrentAsync(directory, cancellationToken)).Integrations;

    // The callback is internal fixture instrumentation only, after a real
    // bounded registry read and before validation/deserialization.
    internal static async Task<IReadOnlyList<Integration>> LoadAsync(string directory,
        CancellationToken cancellationToken, Action<CancellationToken>? afterBoundedRead) =>
        (await ReadCurrentAsync(directory, cancellationToken, afterBoundedRead)).Integrations;

    public static async Task<string> ExportAsync(string directory)
    {
        var current = await ReadCurrentAsync(directory);
        // Version 1 predates registry provenance. Treat any source field in a legacy file as
        // untrusted and normalize it during the transition to the current schema.
        var source = current.Version == 1 ? "legacy" : current.Source ?? "legacy";
        return JsonSerializer.Serialize(MakeCatalog(current.Integrations, source), Options);
    }

    public static Task SaveAsync(string directory, Integration integration) =>
        SaveAsync(directory, integration, afterStageClosed: null);

    internal static Task SaveAsync(
        string directory,
        Integration integration,
        Func<string, Task>? afterStageClosed)
    {
        if (!GhExecutableIdentity.TryCreate(integration).IsValid)
            throw new ArgumentException("Invalid integration.", nameof(integration));
        return ReplaceAsync(directory, MakeCatalog([integration], "local-discovery"), afterStageClosed);
    }

    public static Task UnregisterAsync(string directory) =>
        ReplaceAsync(directory, MakeCatalog([], "local-removal"));

    public static async Task ImportAsync(string directory, string path)
    {
        var catalog = await ReadAsync(path);
        // Imported content is inventory only. Authorization is managed independently.
        await ReplaceAsync(directory, MakeCatalog(catalog.Integrations, "import"));
    }

    public static async Task RestoreAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        await using var fileLock = await AcquireLockAsync(Path.Combine(directory, ".registry.lock"));
        var backup = await ReadAsync(Backup(directory));
        // Keep the validated backup, including when the current catalog is corrupt.
        await WriteAsync(directory, MakeCatalog(backup.Integrations, "restore"), preserveCurrent: false);
    }

    /// <summary>
    /// Restores the validated backup's exact bytes without rotating or rewriting
    /// the backup. This is an explicit rollback mode; the ordinary RestoreAsync
    /// continues to normalize the catalog to the current schema and provenance.
    /// </summary>
    public static async Task RestoreExactAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        await using var fileLock = await AcquireLockAsync(Path.Combine(directory, ".registry.lock"));
        var snapshot = await ReadSnapshotAsync(Backup(directory));
        // Validate and promote the same bounded snapshot so path replacement or
        // a later read cannot change what is installed after validation.
        await WriteExactAsync(directory, snapshot.Bytes);
    }

    private static Catalog MakeCatalog(List<Integration> entries, string source) =>
        new(SchemaVersion, entries, InventoryTrust, source);

    private static async Task<Catalog> ReadCurrentAsync(string directory,
        CancellationToken cancellationToken = default, Action<CancellationToken>? afterBoundedRead = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var current = await ReadAsync(Live(directory), cancellationToken, afterBoundedRead);
            cancellationToken.ThrowIfCancellationRequested();
            return current;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return MakeCatalog([], "empty");
        }
    }

    private static async Task<Catalog> ReadAsync(string path,
        CancellationToken cancellationToken = default, Action<CancellationToken>? afterBoundedRead = null) =>
        (await ReadSnapshotAsync(path, cancellationToken, afterBoundedRead)).Catalog;

    private static async Task<(Catalog Catalog, byte[] Bytes)> ReadSnapshotAsync(string path,
        CancellationToken cancellationToken = default, Action<CancellationToken>? afterBoundedRead = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var stream = OpenSnapshot(path);
        cancellationToken.ThrowIfCancellationRequested();
        if (stream.Length > MaximumBytes)
            throw new JsonException("Registry exceeds the size limit.");
        var buffer = new byte[MaximumBytes + 1];
        var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken);
        afterBoundedRead?.Invoke(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (count > MaximumBytes)
            throw new JsonException("Registry exceeds the size limit.");

        var bytes = buffer.AsMemory(0, count).ToArray();
        RegistryManifestValidator.Validate(bytes);
        cancellationToken.ThrowIfCancellationRequested();
        var catalog = JsonSerializer.Deserialize<Catalog>(bytes, Options)
            ?? throw new JsonException("Registry is empty.");
        cancellationToken.ThrowIfCancellationRequested();
        if (catalog.Version is not (1 or SchemaVersion) ||
            (catalog.Version == SchemaVersion && (catalog.Trust != InventoryTrust ||
                catalog.Source is not ("local-discovery" or "local-removal" or "import" or "restore" or "legacy" or "empty"))) ||
            catalog.Integrations is null || catalog.Integrations.Count > 1 ||
            catalog.Integrations.Any(i => i is null || !GhExecutableIdentity.TryCreate(i).IsValid))
            throw new JsonException("Invalid or unsupported registry.");
        cancellationToken.ThrowIfCancellationRequested();
        return (catalog, bytes);
    }

    private static FileStream OpenSnapshot(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            // Preserve the missing-file contract before opening an identity-checked
            // regular file. The nonblocking no-follow open rejects FIFOs and links
            // without waiting for a writer, even if the path changes after inspection.
            _ = File.GetAttributes(path);
            return LinuxRegularFile.OpenRead(path);
        }

        return new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static Task WriteExactAsync(string directory, ReadOnlyMemory<byte> bytes) =>
        WriteSnapshotAsync(directory, bytes, preserveCurrent: false, ".registry-exact-", null);

    private static async Task ReplaceAsync(
        string directory,
        Catalog replacement,
        Func<string, Task>? afterStageClosed = null)
    {
        Directory.CreateDirectory(directory);
        await using var fileLock = await AcquireLockAsync(Path.Combine(directory, ".registry.lock"));
        await ReadCurrentAsync(directory); // Fail closed instead of overwriting corrupt state.
        await WriteAsync(directory, replacement, preserveCurrent: true, afterStageClosed: afterStageClosed);
    }

    private static Task WriteAsync(
        string directory,
        Catalog catalog,
        bool preserveCurrent,
        Func<string, Task>? afterStageClosed = null) =>
        WriteSnapshotAsync(directory, JsonSerializer.SerializeToUtf8Bytes(catalog, Options),
            preserveCurrent, ".registry-", afterStageClosed);

    // The ordinary writer and exact rollback share the same owned, bounded
    // staging discipline. Neither ever publishes a partially written stage.
    private static async Task WriteSnapshotAsync(string directory, ReadOnlyMemory<byte> bytes,
        bool preserveCurrent, string stagePrefix, Func<string, Task>? afterStageClosed)
    {
        if (bytes.Length is <= 0 or > MaximumBytes)
            throw new JsonException("Registry is empty or exceeds the size limit.");
        var temporary = Path.Combine(directory, $"{stagePrefix}{Guid.NewGuid():N}.tmp");
        var live = Live(directory);
        var ownsTemporary = false;
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4096,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            await using (var stream = new FileStream(temporary, options))
            {
                ownsTemporary = true;
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
                stream.Flush(flushToDisk: true);
            }

            if (afterStageClosed is not null)
                await afterStageClosed(temporary);

            if (preserveCurrent && File.Exists(live))
                File.Replace(temporary, live, Backup(directory));
            else
                File.Move(temporary, live, overwrite: !preserveCurrent);
            ownsTemporary = false;
        }
        finally
        {
            if (ownsTemporary)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task<FileStream> AcquireLockAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 50)
            {
                await Task.Delay(100);
            }
        }
    }
}
