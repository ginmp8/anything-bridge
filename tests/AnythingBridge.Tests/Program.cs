using System.Security.Cryptography;
using System.Text;
using AnythingBridge;

var root = Path.Combine(Path.GetTempPath(), "anything-bridge-tests-" + Guid.NewGuid().ToString("N"));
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
    var found = await GhDiscovery.FindAsync(Path.Combine(root, "missing") + Path.PathSeparator + bin);
    Check(found is not null && found.ExecutablePath == executable, "discover gh");
    Check(found!.Sha256 == Convert.ToHexString(SHA256.HashData(contents)).ToLowerInvariant(), "fingerprint");

    if (!OperatingSystem.IsWindows())
    {
        File.SetUnixFileMode(executable, UnixFileMode.UserRead);
        Check(await GhDiscovery.FindAsync(bin) is null, "non-executable ignored");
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

    var output = new StringWriter();
    var error = new StringWriter();
    Check(await BridgeCommand.RunAsync(["serve"], output, error) == 2, "unsupported command rejected");
    Console.WriteLine("All checks passed.");
    return 0;
}
finally
{
    Directory.Delete(root, true);
}

static void Check(bool condition, string description)
{
    if (!condition)
        throw new Exception("Failed: " + description);
}
