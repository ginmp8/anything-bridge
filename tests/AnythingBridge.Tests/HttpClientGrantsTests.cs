using System.Text.Json;
using AnythingBridge;

internal static class HttpClientGrantsTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        var file = Path.Combine(root, "grant-validation.json");
        var now = DateTimeOffset.UnixEpoch;
        var grants = new HttpClientGrants(file, new Clock(now));
        var digest = Enumerable.Repeat((byte)0xab, 32).ToArray();
        var first = new { id = "a", tokenDigest = Convert.ToHexString(digest), expiresUtc = now.AddTicks(1).ToString("O") };
        var second = first with { id = "b", tokenDigest = Convert.ToHexString(new byte[32]) };

        async Task<bool> AllowsAsync(params object[] clients)
        {
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { version = 1, clients }));
            return await grants.AllowsAsync(digest, default);
        }

        check(await AllowsAsync(first), "grant valid one tick before expiry");
        check(!await AllowsAsync(first with { expiresUtc = now.ToString("O") }), "grant denied at expiry");
        check(!await AllowsAsync(first with { expiresUtc = now.AddTicks(-1).ToString("O") }), "expired grant denied");
        check(await AllowsAsync(first with { expiresUtc = "1970-01-02T00:00:00Z" }), "explicit UTC accepted");
        check(!await AllowsAsync(first with { expiresUtc = "1970-01-02T00:00:00" }), "implicit local expiry denied");
        check(!await AllowsAsync(first, second with { id = first.id }), "duplicate ID with different digest denied");
        check(!await AllowsAsync(first, second with { tokenDigest = first.tokenDigest.ToLowerInvariant() }),
            "duplicate digest under different IDs denied regardless of hex case");
        check(await AllowsAsync(first, second), "distinct clients accepted");
        check(!await AllowsAsync(second), "removed grant denied on next read");
        check(!await grants.AllowsAsync(Enumerable.Repeat((byte)1, 32).ToArray(), default), "unknown digest denied");
    }
}
