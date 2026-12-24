using System.Text.Json;

namespace AnythingBridge;

public static class Registry
{
    private const int SchemaVersion = 2;
    private const int MaximumBytes = 32 * 1024;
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
        CancellationToken cancellationToken = default, Action<CancellationToken>? afterBoundedRead = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        cancellationToken.ThrowIfCancellationRequested();
        if (stream.Length > MaximumBytes)
            throw new JsonException("Registry exceeds the size limit.");
        var bytes = new byte[MaximumBytes + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, cancellationToken);
        afterBoundedRead?.Invoke(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (count > MaximumBytes)
            throw new JsonException("Registry exceeds the size limit.");
        var catalog = JsonSerializer.Deserialize<Catalog>(bytes.AsSpan(0, count), Options)
            ?? throw new JsonException("Registry is empty.");
        cancellationToken.ThrowIfCancellationRequested();
        if (catalog.Version is not (1 or SchemaVersion) ||
            (catalog.Version == SchemaVersion && (catalog.Trust != InventoryTrust ||
                catalog.Source is not ("local-discovery" or "local-removal" or "import" or "restore" or "legacy" or "empty"))) ||
            catalog.Integrations is null || catalog.Integrations.Count > 1 ||
            catalog.Integrations.Any(i => i is null || !GhExecutableIdentity.TryCreate(i).IsValid))
            throw new JsonException("Invalid or unsupported registry.");
        cancellationToken.ThrowIfCancellationRequested();
        return catalog;
    }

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

    private static async Task WriteAsync(
        string directory,
        Catalog catalog,
        bool preserveCurrent,
        Func<string, Task>? afterStageClosed = null)
    {
        var temporary = Path.Combine(directory, $".registry-{Guid.NewGuid():N}.tmp");
        var live = Live(directory);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(catalog, Options);
        if (bytes.Length > MaximumBytes)
            throw new JsonException("Registry exceeds the size limit.");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(bytes);
                stream.Flush(flushToDisk: true);
            }

            if (afterStageClosed is not null)
                await afterStageClosed(temporary);

            if (preserveCurrent && File.Exists(live))
                File.Replace(temporary, live, Backup(directory));
            else
                File.Move(temporary, live, overwrite: !preserveCurrent);
        }
        finally
        {
            File.Delete(temporary);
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
