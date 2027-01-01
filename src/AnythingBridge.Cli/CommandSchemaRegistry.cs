using System.Text.Json;
using System.Text.Json.Serialization;

namespace AnythingBridge;

internal sealed record CommandSchemaRegistryRecord(
    string Id,
    DateTimeOffset RegisteredAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset ReviewedAtUtc,
    CommandSchemaDocument Schema);

internal sealed record CommandSchemaRegistryDocument(
    int RegistryVersion,
    string Trust,
    IReadOnlyList<CommandSchemaRegistryRecord> Schemas);

/// <summary>Explicit durable storage for reviewed inventory-only command schemas.</summary>
internal static class CommandSchemaRegistry
{
    internal const int Version = 1;
    internal const string Trust = "inventory-only";
    internal const int MaximumEntries = 128;
    internal const int MaximumBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 32, CommentHandling = JsonCommentHandling.Disallow };

    internal static bool IsValidId(string id) => id.Length is > 0 and <= 64 &&
        char.IsAsciiLetterOrDigit(id[0]) &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    internal static async Task<IReadOnlyList<CommandSchemaRegistryRecord>> ListAsync(string path)
    {
        try { return (await ReadAsync(path)).Schemas; }
        catch (FileNotFoundException) { return Array.Empty<CommandSchemaRegistryRecord>(); }
    }

    internal static async Task<CommandSchemaRegistryRecord> InspectAsync(string path, string id)
    {
        ValidateId(id);
        return (await ListAsync(path)).SingleOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException("Schema registry ID was not found.");
    }

    internal static async Task RegisterAsync(string path, string id, CommandSchemaDocument schema)
    {
        ValidateId(id);
        ValidateSchema(schema);
        await MutateAsync(path, current =>
        {
            if (current.Schemas.Count >= MaximumEntries || current.Schemas.Any(item => item.Id == id))
                throw new InvalidOperationException("Schema registry ID already exists or capacity is full.");
            var now = DateTimeOffset.UtcNow;
            return new CommandSchemaRegistryDocument(Version, Trust,
                [.. current.Schemas, new CommandSchemaRegistryRecord(id, now, now, now, schema)]);
        });
    }

    internal static async Task UpdateAsync(string path, string id, CommandSchemaDocument schema)
    {
        ValidateId(id);
        ValidateSchema(schema);
        await MutateAsync(path, current =>
        {
            var index = current.Schemas.ToList().FindIndex(item => item.Id == id);
            if (index < 0) throw new InvalidOperationException("Schema registry ID was not found.");
            var records = current.Schemas.ToList();
            var now = DateTimeOffset.UtcNow;
            records[index] = records[index] with { UpdatedAtUtc = now, ReviewedAtUtc = now, Schema = schema };
            return new CommandSchemaRegistryDocument(Version, Trust, records);
        });
    }

    internal static async Task UnregisterAsync(string path, string id)
    {
        ValidateId(id);
        await MutateAsync(path, current =>
        {
            var records = current.Schemas.Where(item => item.Id != id).ToList();
            if (records.Count == current.Schemas.Count) throw new InvalidOperationException("Schema registry ID was not found.");
            return new CommandSchemaRegistryDocument(Version, Trust, records);
        });
    }

    private static void ValidateId(string id)
    {
        if (id is null || !IsValidId(id)) throw new ArgumentException("Invalid schema registry ID.", nameof(id));
    }

    private static void ValidateSchema(CommandSchemaDocument schema)
    {
        if (schema is null || !CommandSchemaInventory.TryParseDocument(CommandSchemaInventory.ToJson(schema), out _, out _))
            throw new JsonException("Reviewed command schema is invalid.");
    }

    private static async Task MutateAsync(string path, Func<CommandSchemaRegistryDocument, CommandSchemaRegistryDocument> change)
    {
        var fullPath = ValidatePath(path);
        var directory = Path.GetDirectoryName(fullPath)!;
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("Schema registry directory does not exist.");
        await using var fileLock = await AcquireLockAsync(fullPath + ".lock");
        CommandSchemaRegistryDocument current;
        try { current = Parse(await ReadBytesAsync(fullPath)); }
        catch (FileNotFoundException) { current = new CommandSchemaRegistryDocument(Version, Trust, []); }
        var next = change(current);
        ValidateDocument(next);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next, Options);
        if (bytes.Length > MaximumBytes) throw new JsonException("Schema registry exceeds its size limit.");
        await WriteAtomicAsync(fullPath, bytes);
    }

    private static async Task<CommandSchemaRegistryDocument> ReadAsync(string path) => Parse(await ReadBytesAsync(ValidatePath(path)));

    private static string ValidatePath(string path)
    {
        if (path is null || !Path.IsPathFullyQualified(path) || path.Length > GhDiscovery.MaximumPathLength)
            throw new ArgumentException("Schema registry path must be absolute and bounded.", nameof(path));
        return Path.GetFullPath(path);
    }

    private static async Task<byte[]> ReadBytesAsync(string path)
    {
        if (OperatingSystem.IsLinux())
            _ = File.GetAttributes(path); // Preserve missing-file semantics without treating a link as absent.
        await using var stream = OperatingSystem.IsLinux()
            ? LinuxRegularFile.OpenRead(path)
            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is < 1 or > MaximumBytes) throw new JsonException("Schema registry size is invalid.");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes);
        if (stream.Length != bytes.Length) throw new IOException("Schema registry changed while reading.");
        return bytes;
    }

    private static CommandSchemaRegistryDocument Parse(byte[] bytes)
    {
        CommandSchemaRegistryDocument document;
        try
        {
            using var json = JsonDocument.Parse(bytes, DocumentOptions);
            RejectDuplicateProperties(json.RootElement);
            document = JsonSerializer.Deserialize<CommandSchemaRegistryDocument>(bytes, Options)
                ?? throw new JsonException("Schema registry is empty.");
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or FormatException)
        {
            throw new JsonException("Schema registry contains invalid JSON text or values.", exception);
        }
        ValidateDocument(document);
        return document;
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException("Schema registry has duplicate properties.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RejectDuplicateProperties(item);
    }

    private static void ValidateDocument(CommandSchemaRegistryDocument document)
    {
        if (document.RegistryVersion != Version || document.Trust != Trust || document.Schemas is null ||
            document.Schemas.Count > MaximumEntries || document.Schemas.Any(record => record is null) ||
            document.Schemas.Select(record => record.Id).Distinct(StringComparer.Ordinal).Count() != document.Schemas.Count)
            throw new JsonException("Schema registry is invalid.");
        foreach (var record in document.Schemas)
        {
            if (record.Id is null || !IsValidId(record.Id))
                throw new JsonException("Schema registry record is invalid.");
            if (record.RegisteredAtUtc == default || record.UpdatedAtUtc == default || record.ReviewedAtUtc == default ||
                record.RegisteredAtUtc.Offset != TimeSpan.Zero || record.UpdatedAtUtc.Offset != TimeSpan.Zero ||
                record.ReviewedAtUtc.Offset != TimeSpan.Zero || record.RegisteredAtUtc > record.ReviewedAtUtc ||
                record.ReviewedAtUtc > record.UpdatedAtUtc || record.Schema is null ||
                !CommandSchemaInventory.TryParseDocument(CommandSchemaInventory.ToJson(record.Schema), out _, out _))
                throw new JsonException("Schema registry record is invalid.");
        }
    }

    private static async Task<FileStream> AcquireLockAsync(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            try { return new FileStream(path, options); }
            catch (IOException) when (attempt < 49) { await Task.Delay(100); }
        }
        throw new TimeoutException("Schema registry is locked by another writer.");
    }

    private static async Task WriteAtomicAsync(string path, byte[] bytes)
    {
        var stage = path + ".stage-" + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, Options = FileOptions.Asynchronous | FileOptions.WriteThrough };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(stage, options))
            {
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(path)) File.Move(stage, path, overwrite: true);
            else File.Move(stage, path, overwrite: false);
        }
        finally
        {
            try { File.Delete(stage); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
