using System.Security;
using System.Security.Cryptography;
using System.Text.Json;

namespace AnythingBridge;

/// <summary>A non-secret reference to one exact scoped integration generation.</summary>
internal sealed record ScopedIntegrationBinding(string Id, Guid Generation, string ScopeFingerprint);

/// <summary>Reads an operator-owned, separately maintained integration-grant file.</summary>
internal sealed class ScopedIntegrationGrants(string file, TimeProvider clock)
{
    private const int MaxBytes = 32 * 1024;
    private const int MaxClients = 16;
    private const int MaxScopesPerClient = 16;
    private const int MaxTotalScopes = 64;

    /// <summary>
    /// Returns null for an invalid/unavailable document, invalid digest or
    /// missing/expired client. Empty means authenticated but no scopes.
    /// No token or token digest is returned.
    /// </summary>
    internal async Task<IReadOnlyList<ScopedIntegrationBinding>?> MatchAsync(
        byte[] digest, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (digest is not { Length: 32 } || clock is null)
            return null;

        var expectedDigest = (byte[])digest.Clone();
        var data = new byte[MaxBytes + 1];
        try
        {
            // Path checks are best effort; protect the operator-owned local
            // file and parent directories from untrusted writers.
            if (!TryGetSafeLocalPath(file, out var fullPath) || ContainsReparsePoint(fullPath))
                return null;
            cancellationToken.ThrowIfCancellationRequested();
            await using var stream = OperatingSystem.IsLinux()
                ? LinuxRegularFile.OpenRead(fullPath)
                : new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, bufferSize: 4096,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > MaxBytes)
                return null;
            var count = await stream.ReadAtLeastAsync(data, data.Length, false, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (count > MaxBytes || ContainsReparsePoint(fullPath))
                return null;
            var match = Validate(data.AsMemory(0, count), expectedDigest, clock);
            cancellationToken.ThrowIfCancellationRequested();
            return match;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or
                                   JsonException or FormatException or ArgumentException or NotSupportedException or
                                   InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expectedDigest);
            CryptographicOperations.ZeroMemory(data);
        }
    }

    private static IReadOnlyList<ScopedIntegrationBinding>? Validate(
        ReadOnlyMemory<byte> data, byte[] expectedDigest, TimeProvider clock)
    {
        using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (!HasExactKeys(root, "version", "clients") ||
            root.GetProperty("version").ValueKind != JsonValueKind.Number ||
            !root.GetProperty("version").TryGetInt32(out var version) || version != 1)
            return null;
        var clients = root.GetProperty("clients");
        if (clients.ValueKind != JsonValueKind.Array || clients.GetArrayLength() > MaxClients)
            return null;

        var clientIds = new HashSet<string>(StringComparer.Ordinal);
        var tokenDigests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<ScopedIntegrationBinding>? matchedBindings = null;
        DateTimeOffset matchedExpiry = default;
        var totalScopes = 0;
        foreach (var client in clients.EnumerateArray())
        {
            if (!HasExactKeys(client, "id", "tokenDigest", "expiresUtc", "scopes"))
                return null;
            var id = ReadString(client.GetProperty("id"));
            var tokenDigest = ReadString(client.GetProperty("tokenDigest"));
            var expiresJson = client.GetProperty("expiresUtc");
            var scopes = client.GetProperty("scopes");
            if (!IsClientId(id) || !clientIds.Add(id!) ||
                tokenDigest is not { Length: 64 } || !tokenDigest.All(Uri.IsHexDigit) ||
                !tokenDigests.Add(tokenDigest) ||
                expiresJson.ValueKind != JsonValueKind.String ||
                !expiresJson.TryGetDateTimeOffset(out var expiresUtc) || expiresUtc.Offset != TimeSpan.Zero ||
                !HasExplicitUtcSuffix(expiresJson.GetString()) ||
                scopes.ValueKind != JsonValueKind.Array || scopes.GetArrayLength() > MaxScopesPerClient)
                return null;
            totalScopes += scopes.GetArrayLength();
            if (totalScopes > MaxTotalScopes)
                return null;

            var scopeIds = new HashSet<string>(StringComparer.Ordinal);
            var bindings = new List<ScopedIntegrationBinding>(scopes.GetArrayLength());
            foreach (var scope in scopes.EnumerateArray())
            {
                if (!HasExactKeys(scope, "id", "generation", "scopeFingerprint"))
                    return null;
                var scopeId = ReadString(scope.GetProperty("id"));
                var generationText = ReadString(scope.GetProperty("generation"));
                var fingerprint = ReadString(scope.GetProperty("scopeFingerprint"));
                if (!IsIntegrationId(scopeId) || !scopeIds.Add(scopeId!) ||
                    generationText is not { Length: 32 } ||
                    !Guid.TryParseExact(generationText, "N", out var generation) || generation == Guid.Empty ||
                    fingerprint is not { Length: 64 } || !fingerprint.All(Uri.IsHexDigit))
                    return null;
                bindings.Add(new ScopedIntegrationBinding(scopeId!, generation, fingerprint.ToLowerInvariant()));
            }
            if (FixedTimeDigestMatches(tokenDigest, expectedDigest))
            {
                matchedBindings = bindings;
                matchedExpiry = expiresUtc;
            }
        }

        // Validate the whole document before returning any authority, and
        // evaluate expiry after parsing rather than at the start of the read.
        return matchedBindings is null || clock.GetUtcNow() >= matchedExpiry
            ? null : Array.AsReadOnly(matchedBindings.ToArray());
    }

    private static bool FixedTimeDigestMatches(string tokenDigest, byte[] expectedDigest)
    {
        var candidate = Convert.FromHexString(tokenDigest);
        try { return CryptographicOperations.FixedTimeEquals(candidate, expectedDigest); }
        finally { CryptographicOperations.ZeroMemory(candidate); }
    }

    private static bool IsClientId(string? value) =>
        value is { Length: > 0 and <= 64 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static bool IsIntegrationId(string? value) =>
        value is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static bool HasExplicitUtcSuffix(string? value) =>
        value is not null && (value.EndsWith("Z", StringComparison.Ordinal) ||
                               value.EndsWith("+00:00", StringComparison.Ordinal));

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

    private static bool TryGetSafeLocalPath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return false;
        if ((OperatingSystem.IsWindows() && path.StartsWith(@"\\", StringComparison.Ordinal)) ||
            path.StartsWith("//", StringComparison.Ordinal))
            return false;
        fullPath = Path.GetFullPath(path);
        if (!string.Equals(path, fullPath, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return false;
        if (OperatingSystem.IsWindows())
        {
            var drive = Path.GetPathRoot(fullPath);
            if (drive is null || new DriveInfo(drive).DriveType != DriveType.Fixed)
                return false;
        }
        return true;
    }

    private static bool ContainsReparsePoint(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
            return true;
        var current = root;
        foreach (var part in path[root.Length..].Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return true;
        }
        return false;
    }
}

/// <summary>
/// Re-loads independent grant and catalog files on every list/call. They are
/// not one atomic snapshot. Call ReauthorizeAsync just before actual dispatch.
/// </summary>
internal sealed class ScopedIntegrationPolicy(string catalogPath, string grantsPath, TimeProvider clock)
{
    private readonly ScopedIntegrationGrants _grants = new(grantsPath, clock);

    internal async Task<bool> AuthenticateAsync(byte[] digest, CancellationToken cancellationToken = default) =>
        await _grants.MatchAsync(digest, cancellationToken) is not null;

    internal async Task<IReadOnlyList<ScopedIntegration>> ListAuthorizedAsync(
        byte[] digest, CancellationToken cancellationToken = default)
    {
        var catalog = await ReadCatalogAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var bindings = await _grants.MatchAsync(digest, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (catalog is null || bindings is null || bindings.Count == 0)
            return Array.Empty<ScopedIntegration>();

        var result = new List<ScopedIntegration>();
        foreach (var integration in catalog)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (integration.Enabled && HasExactBinding(bindings, integration))
                result.Add(integration);
        }
        return Array.AsReadOnly(result.ToArray());
    }

    internal async Task<ScopedIntegration?> AuthorizeAsync(byte[] digest, string integrationId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ScopedIntegrationGrants.IsIntegrationId(integrationId))
            return null;
        var catalog = await ReadCatalogAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var bindings = await _grants.MatchAsync(digest, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (catalog is null || bindings is null || bindings.Count == 0)
            return null;
        foreach (var integration in catalog)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (StringComparer.Ordinal.Equals(integration.Id, integrationId) &&
                integration.Enabled && HasExactBinding(bindings, integration))
                return integration;
        }
        return null;
    }

    /// <summary>Re-loads both files and admits only the exact descriptor previously selected.</summary>
    internal async Task<ScopedIntegration?> ReauthorizeAsync(byte[] digest, ScopedIntegration prior,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (prior is null || !prior.Enabled || !ScopedIntegrationGrants.IsIntegrationId(prior.Id))
            return null;
        var current = await AuthorizeAsync(digest, prior.Id, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return current is not null && current.Enabled &&
               StringComparer.Ordinal.Equals(current.Id, prior.Id) &&
               current.Generation == prior.Generation &&
               StringComparer.Ordinal.Equals(current.ScopeFingerprint, prior.ScopeFingerprint)
            ? current : null;
    }

    private async Task<IReadOnlyList<ScopedIntegration>?> ReadCatalogAsync(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return string.IsNullOrWhiteSpace(catalogPath) ? null :
                await ScopedIntegrationCatalog.ReadAsync(catalogPath, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or
                                   JsonException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static bool HasExactBinding(IReadOnlyList<ScopedIntegrationBinding> bindings, ScopedIntegration integration)
    {
        foreach (var binding in bindings)
            if (StringComparer.Ordinal.Equals(binding.Id, integration.Id) &&
                binding.Generation == integration.Generation &&
                StringComparer.Ordinal.Equals(binding.ScopeFingerprint, integration.ScopeFingerprint))
                return true;
        return false;
    }
}
