using System.Text.Json;
using AnythingBridge;

internal static class RegistryRecoveryTests
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        var executableName = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        var previous = new Integration("gh", Path.Combine(root, "previous", executableName), new string('a', 64));
        var replacement = new Integration("gh", Path.Combine(root, "replacement", executableName), new string('b', 64));
        var legacy = Path.Combine(root, "legacy-registry");
        Directory.CreateDirectory(legacy);
        await File.WriteAllTextAsync(
            Path.Combine(legacy, "registry.json"),
            JsonSerializer.Serialize(new
            {
                version = 1,
                source = "unrecognized-legacy-source",
                trust = "authorized",
                integrations = new[] { previous }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        using (var exported = JsonDocument.Parse(await Registry.ExportAsync(legacy)))
        {
            var catalog = exported.RootElement;
            check(catalog.GetProperty("version").GetInt32() == 2 &&
                  catalog.GetProperty("source").GetString() == "legacy" &&
                  catalog.GetProperty("trust").GetString() == "inventory-only",
                "legacy export normalizes provenance while advancing to version 2");
        }

        var roundTrip = Path.Combine(root, "legacy-roundtrip");
        await Registry.ImportAsync(roundTrip, Path.Combine(legacy, "registry.json"));
        using (var imported = JsonDocument.Parse(await Registry.ExportAsync(roundTrip)))
        {
            var catalog = imported.RootElement;
            check((await Registry.LoadAsync(roundTrip)).SequenceEqual([previous]) &&
                  catalog.GetProperty("source").GetString() == "import" &&
                  catalog.GetProperty("trust").GetString() == "inventory-only",
                "legacy manifest imports as inventory only");
        }

        var recoverable = Path.Combine(root, "recoverable-registry");
        Directory.CreateDirectory(recoverable);
        await File.WriteAllTextAsync(
            Path.Combine(recoverable, "registry.json"),
            JsonSerializer.Serialize(new { version = 1, integrations = new[] { previous } },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await Registry.SaveAsync(recoverable, replacement);
        check((await Registry.LoadAsync(recoverable)).SequenceEqual([replacement]),
            "saving over a valid version 1 catalog advances the live catalog");

        await Registry.RestoreAsync(recoverable);
        check((await Registry.LoadAsync(recoverable)).SequenceEqual([previous]),
            "restore reads a version 1 backup and recovers its inventory");
        using (var restored = JsonDocument.Parse(await Registry.ExportAsync(recoverable)))
        {
            check(restored.RootElement.GetProperty("version").GetInt32() == 2 &&
                  restored.RootElement.GetProperty("source").GetString() == "restore" &&
                  restored.RootElement.GetProperty("trust").GetString() == "inventory-only",
                "restoration writes a current-schema inventory catalog");
        }

        await Registry.RestoreAsync(recoverable);
        check((await Registry.LoadAsync(recoverable)).SequenceEqual([previous]),
            "repeated restore keeps the durable backup available");
        await File.WriteAllTextAsync(Path.Combine(recoverable, "registry.json"), "corrupt live catalog");
        await Registry.RestoreAsync(recoverable);
        check((await Registry.LoadAsync(recoverable)).SequenceEqual([previous]),
            "durable backup restores inventory after live catalog corruption");
    }
}
