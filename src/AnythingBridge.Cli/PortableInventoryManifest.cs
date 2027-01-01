using System.Text.Json;
using System.Text.Json.Serialization;

namespace AnythingBridge;

/// <summary>A portable inventory description. Its capabilities and policy references grant nothing.</summary>
public enum PortableCapability
{
    GithubRepositoryMetadata,
    DotnetSdkInventory,
    GithubCliHelpInventory,
    DotnetSdkVersion,
    GitRecentFirstParentCommits,
    GitRecentFirstParentMetadata
}

public sealed record PortableInventoryEntry(string Id, string ExecutablePath, string Sha256,
    IReadOnlyList<PortableCapability> Capabilities, IReadOnlyList<string> PolicyReferences, string Source);

/// <summary>Version 3 inventory storage kept separate from Registry and scoped gateway state.</summary>
public static class PortableInventoryManifest
{
    public const int Version = 3;
    public const int MaximumEntries = 16;
    private const int MaximumBytes = 32 * 1024;
    private const string Trust = "inventory-only";
    private static readonly string[] Sources = ["local-registration", "import", "migration", "restore"];
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) }
    };
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 8 };
    private sealed record Document(int Version, string Trust, List<PortableInventoryEntry> Integrations);

    public static async Task<IReadOnlyList<PortableInventoryEntry>> ListAsync(string path)
    {
        try { return (await ReadAsync(path)).Integrations; }
        catch (FileNotFoundException) { return Array.Empty<PortableInventoryEntry>(); }
        catch (DirectoryNotFoundException) { return Array.Empty<PortableInventoryEntry>(); }
    }

    public static async Task<string> ExportAsync(string path)
    {
        try { return JsonSerializer.Serialize(await ReadAsync(path), Options); }
        catch (FileNotFoundException) { return JsonSerializer.Serialize(new Document(Version, Trust, []), Options); }
        catch (DirectoryNotFoundException) { return JsonSerializer.Serialize(new Document(Version, Trust, []), Options); }
    }

    public static async Task RegisterAsync(string path, PortableInventoryEntry entry)
    {
        ValidateEntry(entry);
        await MutateAsync(path, current =>
        {
            if (current.Integrations.Count >= MaximumEntries || current.Integrations.Any(item => item.Id == entry.Id))
                throw new InvalidOperationException("Inventory ID already exists or capacity is full.");
            return new Document(Version, Trust, [.. current.Integrations, entry with { Source = "local-registration" }]);
        });
    }

    public static async Task<PortableInventoryEntry> InspectAsync(string path, string id)
    {
        if (!ValidId(id)) throw new ArgumentException("Invalid inventory ID.", nameof(id));
        return (await ListAsync(path)).SingleOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException("Inventory ID was not found.");
    }

    public static async Task UpdateAsync(string path, PortableInventoryEntry entry)
    {
        ValidateEntry(entry);
        await MutateAsync(path, current =>
        {
            var index = current.Integrations.FindIndex(item => item.Id == entry.Id);
            if (index < 0) throw new InvalidOperationException("Inventory ID was not found.");
            var entries = new List<PortableInventoryEntry>(current.Integrations);
            entries[index] = entry with { Source = "local-registration" };
            return new Document(Version, Trust, entries);
        });
    }

    public static async Task UnregisterAsync(string path, string id)
    {
        if (!ValidId(id)) throw new ArgumentException("Invalid inventory ID.", nameof(id));
        await MutateAsync(path, current =>
        {
            var entries = current.Integrations.Where(item => item.Id != id).ToList();
            if (entries.Count == current.Integrations.Count) throw new InvalidOperationException("Inventory ID was not found.");
            return new Document(Version, Trust, entries);
        });
    }

    public static async Task ImportAsync(string path, string sourcePath)
    {
        var (imported, source) = await ReadImportAsync(sourcePath);
        await MutateAsync(path, _ => new Document(Version, Trust,
            imported.Select(item => item with { Source = source }).ToList()));
    }

    public static async Task RestoreAsync(string path, bool exact = false)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await using var fileLock = await AcquireLockAsync(fullPath + ".lock");
        var backupBytes = await ReadBoundedAsync(fullPath + ".previous.json");
        var backup = ParseV3(backupBytes);
        var bytes = exact ? backupBytes : JsonSerializer.SerializeToUtf8Bytes(
            new Document(Version, Trust, backup.Integrations.Select(item => item with { Source = "restore" }).ToList()), Options);
        await WriteAsync(fullPath, bytes, preserveCurrent: false);
    }

    private static async Task MutateAsync(string path, Func<Document, Document> change)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await using var fileLock = await AcquireLockAsync(fullPath + ".lock");
        Document current;
        try { current = ParseV3(await ReadBoundedAsync(fullPath)); }
        catch (FileNotFoundException) { current = new Document(Version, Trust, []); }
        var next = change(current);
        ValidateDocument(next);
        await WriteAsync(fullPath, JsonSerializer.SerializeToUtf8Bytes(next, Options), preserveCurrent: true);
    }

    private static async Task<Document> ReadAsync(string path) => ParseV3(await ReadBoundedAsync(path));

    private static async Task<(List<PortableInventoryEntry> Entries, string Source)> ReadImportAsync(string path)
    {
        var bytes = await ReadBoundedAsync(path);
        try
        {
            using var json = JsonDocument.Parse(bytes, DocumentOptions);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Manifest root must be an object.");
            var version = root.TryGetProperty("version", out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var number)
                ? number : throw new JsonException("Manifest version is invalid.");
            if (version == Version) return (ParseV3(bytes).Integrations, "import");
            if (version is not (1 or 2)) throw new JsonException("Manifest version is unsupported.");

            // Existing v1/v2 contracts stay strict. Migration retains identity only and never infers capabilities.
            RegistryManifestValidator.Validate(bytes);
            var legacy = JsonSerializer.Deserialize<LegacyDocument>(bytes, Options)
                ?? throw new JsonException("Manifest is empty.");
            if (legacy.Integrations is null || legacy.Integrations.Any(item => item is null ||
                    !GhExecutableIdentity.TryCreate(item).IsValid))
                throw new JsonException("Legacy executable identity is invalid.");
            return (legacy.Integrations.Select(item => new PortableInventoryEntry(
                item.Name, item.ExecutablePath, item.Sha256, [], [], "migration")).ToList(), "migration");
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or FormatException)
        {
            throw new JsonException("Manifest contains invalid JSON text or values.", exception);
        }
    }

    private sealed record LegacyDocument(int Version, List<Integration>? Integrations);

    private static Document ParseV3(byte[] bytes)
    {
        try
        {
            using var json = JsonDocument.Parse(bytes, DocumentOptions);
            var root = json.RootElement;
            CheckProperties(root, ["version", "trust", "integrations"]);
            if (root.GetProperty("version").ValueKind != JsonValueKind.Number ||
                !root.GetProperty("version").TryGetInt32(out var version) || version != Version || ReadString(root.GetProperty("trust")) != Trust)
                throw new JsonException("Manifest version or trust is invalid.");
            var rows = root.GetProperty("integrations");
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > MaximumEntries)
                throw new JsonException("Manifest entries are invalid.");
            var entries = new List<PortableInventoryEntry>();
            foreach (var row in rows.EnumerateArray())
            {
                CheckProperties(row, ["id", "executablePath", "sha256", "capabilities", "policyReferences", "source"]);
                var entry = new PortableInventoryEntry(ReadString(row.GetProperty("id")),
                    ReadString(row.GetProperty("executablePath")), ReadString(row.GetProperty("sha256")),
                    ReadCapabilities(row.GetProperty("capabilities")), ReadStrings(row.GetProperty("policyReferences")),
                    ReadString(row.GetProperty("source")));
                ValidateEntry(entry);
                if (entries.Any(item => item.Id == entry.Id)) throw new JsonException("Manifest IDs are duplicated.");
                entries.Add(entry);
            }
            return new Document(Version, Trust, entries);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or FormatException)
        {
            throw new JsonException("Manifest contains invalid JSON text or values.", exception);
        }
    }

    private static List<string> ReadStrings(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 16)
            throw new JsonException("Manifest string list is invalid.");
        var values = value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String
            ? item.GetString()! : throw new JsonException("Manifest list item must be a string.")).ToList();
        if (values.Distinct(StringComparer.Ordinal).Count() != values.Count) throw new JsonException("Manifest list has duplicates.");
        return values;
    }

    private static List<PortableCapability> ReadCapabilities(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 16)
            throw new JsonException("Manifest capability list is invalid.");
        var values = new List<PortableCapability>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Enum.TryParse<PortableCapability>(
                    ToEnumName(item.GetString()), ignoreCase: false, out var capability) || !Enum.IsDefined(capability))
                throw new JsonException("Manifest capability descriptor is unsupported.");
            values.Add(capability);
        }
        if (values.Distinct().Count() != values.Count) throw new JsonException("Manifest capability list has duplicates.");
        return values;
    }

    private static string ToEnumName(string? value) => value switch
    {
        "github_repository_metadata" => nameof(PortableCapability.GithubRepositoryMetadata),
        "dotnet_sdk_inventory" => nameof(PortableCapability.DotnetSdkInventory),
        "github_cli_help_inventory" => nameof(PortableCapability.GithubCliHelpInventory),
        "dotnet_sdk_version" => nameof(PortableCapability.DotnetSdkVersion),
        "git_recent_first_parent_commits" => nameof(PortableCapability.GitRecentFirstParentCommits),
        "git_recent_first_parent_metadata" => nameof(PortableCapability.GitRecentFirstParentMetadata),
        _ => string.Empty
    };

    private static void ValidateDocument(Document document)
    {
        if (document.Version != Version || document.Trust != Trust || document.Integrations.Count > MaximumEntries ||
            document.Integrations.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != document.Integrations.Count)
            throw new JsonException("Manifest is invalid.");
        foreach (var entry in document.Integrations) ValidateEntry(entry);
    }

    private static void ValidateEntry(PortableInventoryEntry entry)
    {
        if (entry.Id is null || entry.ExecutablePath is null || entry.Sha256 is null || entry.Source is null ||
            !ValidId(entry.Id) || !IsCanonicalAbsolutePath(entry.ExecutablePath) ||
            entry.ExecutablePath.Length > 32768 || entry.Sha256.Length != 64 || !entry.Sha256.All(Uri.IsHexDigit))
            throw new JsonException("Manifest executable identity is invalid.");
        if (entry.Capabilities is null || entry.Capabilities.Count > 16 ||
            entry.Capabilities.Any(kind => !Enum.IsDefined(kind)) ||
            entry.Capabilities.Distinct().Count() != entry.Capabilities.Count)
            throw new JsonException("Manifest capability descriptors are invalid.");
        if (entry.PolicyReferences is null ||
            entry.PolicyReferences.Count > 16 || entry.PolicyReferences.Any(reference => !ValidReference(reference)) ||
            entry.PolicyReferences.Distinct(StringComparer.Ordinal).Count() != entry.PolicyReferences.Count)
            throw new JsonException("Manifest policy references are invalid.");
        if (!Sources.Contains(entry.Source, StringComparer.Ordinal))
            throw new JsonException("Manifest provenance is invalid.");
    }

    private static bool ValidId(string value) => value.Length is > 0 and <= 64 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    private static bool ValidReference(string value) => value.Length is > 0 and <= 128 &&
        value is not ("." or "..") &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':');

    private static bool IsCanonicalAbsolutePath(string value)
    {
        try
        {
            return Path.IsPathFullyQualified(value) && string.Equals(Path.GetFullPath(value), value,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
        catch (PathTooLongException) { return false; }
    }

    private static string ReadString(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString() ?? throw new JsonException("Manifest string is null.")
        : throw new JsonException("Manifest field must be a string.");

    private static void CheckProperties(JsonElement element, string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new JsonException("Manifest object is invalid.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw new JsonException("Manifest has unknown or duplicate properties.");
        if (seen.Count != allowed.Length) throw new JsonException("Manifest fields are missing.");
    }

    private static async Task<byte[]> ReadBoundedAsync(string path)
    {
        await using var stream = OpenSnapshot(path);
        if (stream.Length > MaximumBytes) throw new JsonException("Manifest exceeds size limit.");
        var bytes = new byte[MaximumBytes + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false);
        if (count is 0 or > MaximumBytes) throw new JsonException("Manifest is empty or exceeds size limit.");
        return bytes.AsSpan(0, count).ToArray();
    }

    private static FileStream OpenSnapshot(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            // Preserve genuine missing-file semantics before an identity-checked
            // regular-file open. The nonblocking no-follow open rejects FIFOs and
            // links (including dangling links) without waiting or treating them as missing.
            _ = File.GetAttributes(path);
            return LinuxRegularFile.OpenRead(path);
        }

        return new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static async Task<FileStream> AcquireLockAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 50) { await Task.Delay(100); }
        }
    }

    private static async Task WriteAsync(string path, byte[] bytes, bool preserveCurrent)
    {
        if (bytes.Length is 0 or > MaximumBytes) throw new JsonException("Manifest exceeds size limit.");
        var stage = path + ".stage-" + Guid.NewGuid().ToString("N");
        var ownsStage = false;
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, Options = FileOptions.Asynchronous };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(stage, options))
            {
                ownsStage = true;
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
                stream.Flush(flushToDisk: true);
            }
            if (preserveCurrent && File.Exists(path)) File.Replace(stage, path, path + ".previous.json");
            else File.Move(stage, path, overwrite: !preserveCurrent);
            ownsStage = false;
        }
        finally
        {
            if (ownsStage) try { File.Delete(stage); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
