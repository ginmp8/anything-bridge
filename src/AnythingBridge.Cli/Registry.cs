using System.Text.Json;

namespace AnythingBridge;

public static class Registry
{
    private const int SchemaVersion = 1;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private sealed record Catalog(int Version, List<Integration> Integrations);

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnythingBridge");

    public static async Task<IReadOnlyList<Integration>> LoadAsync(string directory)
    {
        var path = Path.Combine(directory, "registry.json");
        if (!File.Exists(path))
            return [];

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var catalog = await JsonSerializer.DeserializeAsync<Catalog>(stream, Options)
            ?? throw new JsonException("Registry is empty.");
        if (catalog.Version != SchemaVersion || catalog.Integrations is null ||
            catalog.Integrations.Any(i => i is null || i.Name != "gh" ||
                string.IsNullOrWhiteSpace(i.ExecutablePath) || string.IsNullOrWhiteSpace(i.Sha256)) ||
            catalog.Integrations.Count > 1)
            throw new JsonException("Invalid or unsupported registry.");
        return catalog.Integrations;
    }

    public static async Task SaveAsync(string directory, Integration integration)
    {
        if (integration.Name != "gh" || !Path.IsPathFullyQualified(integration.ExecutablePath) ||
            integration.Sha256.Length != 64 || !integration.Sha256.All(Uri.IsHexDigit))
            throw new ArgumentException("Invalid integration.", nameof(integration));

        Directory.CreateDirectory(directory);
        await using var fileLock = await AcquireLockAsync(Path.Combine(directory, ".registry.lock"));
        var entries = (await LoadAsync(directory)).Where(i => i.Name != integration.Name).ToList();
        entries.Add(integration);
        var temporary = Path.Combine(directory, $".registry-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, new Catalog(SchemaVersion, entries), Options);
                await stream.FlushAsync();
            }
            File.Move(temporary, Path.Combine(directory, "registry.json"), true);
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
