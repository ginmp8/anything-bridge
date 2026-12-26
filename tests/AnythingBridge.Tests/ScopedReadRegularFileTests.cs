using System.Diagnostics;
using System.Text.Json;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class ScopedReadRegularFileTests
{
    private static readonly string[] Kinds = ["catalog", "schema", "scoped-grant", "http-grant"];

    internal static async Task RunAsync(Action<bool, string> check, string testRoot, string? only = null)
    {
        if (!OperatingSystem.IsLinux()) return;
        if (only is not null && !Kinds.Contains(only, StringComparer.Ordinal))
            throw new ArgumentException("Unknown regular-file fixture.");
        foreach (var kind in Kinds.Where(k => only is null || k == only))
        {
            var root = Path.Combine(testRoot, "regular-read-" + kind);
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var path = Path.Combine(root, "valid.json");
            var digest = Enumerable.Repeat((byte)0xab, 32).ToArray();
            var client = new { id = "fixture", tokenDigest = Convert.ToHexString(digest), expiresUtc = "2100-01-01T00:00:00Z" };
            var contents = kind switch
            {
                "catalog" => "{\"version\":1,\"integrations\":[]}",
                "schema" => "{\"registryVersion\":1,\"trust\":\"inventory-only\",\"schemas\":[]}",
                "scoped-grant" => JsonSerializer.Serialize(new { version = 1, clients = new[] { new { client.id, client.tokenDigest, client.expiresUtc, scopes = Array.Empty<object>() } } }),
                "http-grant" => JsonSerializer.Serialize(new { version = 1, clients = new[] { client } }),
                _ => throw new InvalidOperationException()
            };
            await File.WriteAllTextAsync(path, contents);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            async Task<bool> Accepted(string candidate)
            {
                try
                {
                    return kind switch
                    {
                        "catalog" => await ScopedIntegrationCatalog.ReadAsync(candidate) is { Count: 0 },
                        "schema" => await CommandSchemaRegistry.ListAsync(candidate) is { Count: 0 },
                        "scoped-grant" => await new ScopedIntegrationGrants(candidate, TimeProvider.System).MatchAsync(digest) is { Count: 0 },
                        "http-grant" => await new HttpClientGrants(candidate, TimeProvider.System).AllowsAsync(digest, default),
                        _ => false
                    };
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
            }
            check(await Accepted(path), kind + " accepts real regular control");
            check(await Accepted(Path.Combine(root, "absent.json")) == (kind == "schema"), kind + " preserves missing behavior");
            var malformed = Path.Combine(root, "malformed.json");
            await File.WriteAllTextAsync(malformed, "{");
            check(!await Accepted(malformed), kind + " rejects malformed control");
            var fifo = Path.Combine(root, "inert.fifo");
            var create = new ProcessStartInfo("/usr/bin/mkfifo") { UseShellExecute = false };
            create.ArgumentList.Add(fifo);
            using (var process = Process.Start(create) ?? throw new InvalidOperationException("Cannot create inert FIFO."))
            {
                await process.WaitForExitAsync();
                check(process.ExitCode == 0, kind + " inert FIFO created");
            }
            // A regression must fail promptly rather than await a writer. The
            // task is isolated behind a bounded timeout; focused tests may also
            // run under an outer process deadline as a fail-safe.
            var fifoAccepted = await Task.Run(() => Accepted(fifo)).WaitAsync(TimeSpan.FromSeconds(3));
            check(!fifoAccepted, kind + " rejects FIFO without waiting for a writer");
            var link = Path.Combine(root, "linked.json");
            File.CreateSymbolicLink(link, path);
            check(!await Accepted(link), kind + " rejects a symbolic link to otherwise valid data");
            var dangling = Path.Combine(root, "dangling.json");
            File.CreateSymbolicLink(dangling, Path.Combine(root, "nonexistent.json"));
            check(!await Accepted(dangling), kind + " rejects dangling link without treating it as missing");
            check(await File.ReadAllTextAsync(path) == contents && new FileInfo(link).LinkTarget is not null && new FileInfo(dangling).LinkTarget is not null,
                kind + " preserves fixture bytes and links");
        }
    }
}
