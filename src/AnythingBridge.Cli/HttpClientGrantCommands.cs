using System.Globalization;
using System.Security.Cryptography;

namespace AnythingBridge;

internal static class HttpClientGrantCommands
{
    private static readonly string[] UtcExpiryFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"
    ];

    private const string Usage =
        "Usage: anything http-client provision <client-id> <expiry-utc> --confirm | http-client revoke <client-id> --confirm. Provision reads one 64-hex token from redirected stdin; expiry must be UTC Z within 30 days.";

    internal static async Task<int> RunAsync(
        string[] args,
        TextReader input,
        bool inputIsRedirected,
        string directory,
        TimeProvider clock,
        TextWriter output,
        TextWriter error)
    {
        if (args is ["http-client", "provision", var clientId, var expiryText, "--confirm"])
        {
            if (!HttpClientGrantStore.IsValidClientId(clientId) ||
                !TryParseExpiryUtc(expiryText, clock.GetUtcNow(), out var expiresUtc))
            {
                await error.WriteLineAsync("Client ID or UTC expiry is invalid.");
                return 2;
            }

            if (!inputIsRedirected)
            {
                await error.WriteLineAsync("Provisioning requires a token on redirected standard input.");
                return 2;
            }

            var digest = await ReadTokenDigestAsync(input);
            if (digest is null)
            {
                await error.WriteLineAsync("Standard input must contain one 64-character hexadecimal token.");
                return 2;
            }

            try
            {
                var store = new HttpClientGrantStore(directory, clock);
                if (!await store.ProvisionAsync(clientId, digest, expiresUtc))
                {
                    await error.WriteLineAsync("Grant was not changed; client ID, digest, or client limit conflicts with existing grants.");
                    return 1;
                }

                await output.WriteLineAsync("Client grant provisioned.");
                return 0;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(digest);
            }
        }

        if (args is ["http-client", "revoke", var revokeClientId, "--confirm"])
        {
            if (!HttpClientGrantStore.IsValidClientId(revokeClientId))
            {
                await error.WriteLineAsync("Client ID is invalid.");
                return 2;
            }

            if (!await new HttpClientGrantStore(directory, clock).RevokeAsync(revokeClientId))
            {
                await error.WriteLineAsync("No matching client grant was found.");
                return 1;
            }

            await output.WriteLineAsync("Client grant revoked.");
            return 0;
        }

        await error.WriteLineAsync(Usage);
        return 2;
    }

    private static bool TryParseExpiryUtc(string text, DateTimeOffset now, out DateTimeOffset expiry)
    {
        expiry = default;
        if (text.Length is < 20 or > 28 || !text.EndsWith('Z') ||
            !DateTimeOffset.TryParseExact(
                text,
                UtcExpiryFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out expiry))
            return false;

        return expiry.Offset == TimeSpan.Zero && expiry > now && expiry <= now.Add(HttpClientGrantStore.MaximumLifetime);
    }

    internal static async Task<byte[]?> ReadTokenDigestAsync(TextReader input)
    {
        var characters = new char[67];
        byte[]? tokenBytes = null;
        try
        {
            var count = await input.ReadBlockAsync(characters.AsMemory());
            if (count > 66)
                return null;

            var tokenLength = count;
            if (count == 65 && characters[64] == '\n')
                tokenLength = 64;
            else if (count == 66 && characters[64] == '\r' && characters[65] == '\n')
                tokenLength = 64;
            if (tokenLength != 64)
                return null;

            tokenBytes = new byte[32];
            for (var index = 0; index < tokenBytes.Length; index++)
            {
                var high = HexValue(characters[index * 2]);
                var low = HexValue(characters[index * 2 + 1]);
                if (high < 0 || low < 0)
                    return null;
                tokenBytes[index] = (byte)((high << 4) | low);
            }

            return SHA256.HashData(tokenBytes);
        }
        finally
        {
            Array.Clear(characters);
            if (tokenBytes is not null)
                CryptographicOperations.ZeroMemory(tokenBytes);
        }
    }

    private static int HexValue(char value) => value switch
    {
        >= '0' and <= '9' => value - '0',
        >= 'a' and <= 'f' => value - 'a' + 10,
        >= 'A' and <= 'F' => value - 'A' + 10,
        _ => -1
    };
}
