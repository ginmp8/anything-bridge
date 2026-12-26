using System.Security.Cryptography;
using System.Text.Json;

namespace AnythingBridge;

/// <summary>Reads an operator-owned inventory of HTTP token digests, never raw tokens or command scopes.</summary>
internal sealed class HttpClientGrants(string file, TimeProvider clock)
{
    private const int MaxBytes = 8192;
    private const int MaxClients = 16;

    internal async Task<bool> AllowsAsync(byte[] digest, CancellationToken cancellationToken)
    {
        if (digest.Length != 32)
            return false;
        try
        {
            await using var stream = OperatingSystem.IsLinux()
                ? LinuxRegularFile.OpenRead(file)
                : new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var data = new byte[MaxBytes + 1];
            var count = await stream.ReadAtLeastAsync(data, data.Length, false, cancellationToken);
            return count <= MaxBytes && Validate(data.AsMemory(0, count), digest, clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static bool Validate(ReadOnlyMemory<byte> data, byte[] digest, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 5 });
        if (!HasExactKeys(doc.RootElement, "version", "clients") ||
            doc.RootElement.GetProperty("version").ValueKind != JsonValueKind.Number ||
            !doc.RootElement.GetProperty("version").TryGetInt32(out var version) || version != 1)
            return false;
        var clients = doc.RootElement.GetProperty("clients");
        if (clients.ValueKind != JsonValueKind.Array || clients.GetArrayLength() > MaxClients)
            return false;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var digests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allowed = false;
        foreach (var client in clients.EnumerateArray())
        {
            if (!HasExactKeys(client, "id", "tokenDigest", "expiresUtc"))
                return false;
            var id = ReadString(client.GetProperty("id"));
            var hashed = ReadString(client.GetProperty("tokenDigest"));
            var expires = client.GetProperty("expiresUtc");
            if (id is not { Length: > 0 and <= 64 } || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                !ids.Add(id) || hashed is not { Length: 64 } || !hashed.All(Uri.IsHexDigit) ||
                !digests.Add(hashed) || expires.ValueKind != JsonValueKind.String ||
                !expires.TryGetDateTimeOffset(out var end) || end.Offset != TimeSpan.Zero)
                return false;
            // Offsetless timestamps inherit the host time zone, which may happen to be UTC.
            var timestamp = expires.GetString()!;
            if (!timestamp.EndsWith('Z') && !timestamp.EndsWith("+00:00", StringComparison.Ordinal))
                return false;
            var matches = CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hashed), digest);
            allowed |= matches && now < end;
        }
        return allowed;
    }

    private static string? ReadString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool HasExactKeys(JsonElement value, params string[] keys)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return false;
        var remaining = new HashSet<string>(keys, StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!remaining.Remove(property.Name))
                return false;
        return remaining.Count == 0;
    }
}
