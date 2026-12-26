using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Text.Json;

namespace AnythingBridge;

internal sealed class HttpClientGrantStore(string directory, TimeProvider clock)
{
    private const int MaximumBytes = 8192;
    private const int MaximumClients = 16;
    private const string FileName = "http-clients.json";
    private const string LockName = ".http-clients.lock";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // The existing inventory directory may already use a shared inherited ACL.
    // Keep it and the legacy manual grant file untouched.
    internal static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnythingBridge.HttpGrants");

    internal Task<bool> AllowsAsync(byte[] digest, CancellationToken cancellationToken) =>
        OperatingSystem.IsWindows()
            ? AllowsWindowsAsync(digest, cancellationToken)
            : Task.FromResult(false);

    [SupportedOSPlatform("windows")]
    private async Task<bool> AllowsWindowsAsync(byte[] digest, CancellationToken cancellationToken)
    {
        try
        {
            EnsureNoReparseDirectoryChain(FullDirectory, allowFinalMissing: false);
            var attributes = TryGetAttributes(LivePath);
            if (!HasPrivateDirectoryAcl(FullDirectory) || attributes is null ||
                (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                !HasPrivateFileAcl(LivePath))
                return false;
            return await new HttpClientGrants(LivePath, clock).AllowsAsync(digest, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static TimeSpan MaximumLifetime { get; } = TimeSpan.FromDays(30);

    internal static bool IsValidClientId(string? id) =>
        id is { Length: > 0 and <= 64 } && id.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    internal async Task<bool> ProvisionAsync(string clientId, byte[] tokenDigest, DateTimeOffset expiresUtc)
    {
        var now = clock.GetUtcNow();
        if (!IsValidClientId(clientId) || tokenDigest.Length != 32 || expiresUtc.Offset != TimeSpan.Zero ||
            expiresUtc <= now || expiresUtc > now.Add(MaximumLifetime))
            throw new ArgumentException("Invalid client grant.");

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Owner-only grant storage is currently verified only on Windows.");

        return await ProvisionWindowsAsync(clientId, tokenDigest, expiresUtc);
    }

    [SupportedOSPlatform("windows")]
    private async Task<bool> ProvisionWindowsAsync(string clientId, byte[] tokenDigest, DateTimeOffset expiresUtc)
    {
        EnsurePrivateDirectory();
        await using var gate = await AcquireLockAsync();
        var clients = await ReadCurrentAsync();
        var tokenDigestText = Convert.ToHexString(tokenDigest);
        if (clients.Count >= MaximumClients ||
            clients.Any(client => client.Id == clientId ||
                string.Equals(client.TokenDigest, tokenDigestText, StringComparison.OrdinalIgnoreCase)))
            return false;

        clients.Add(new Client(clientId, tokenDigestText, expiresUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
        await WriteAtomicallyAsync(clients);
        return true;
    }

    internal async Task<bool> RevokeAsync(string clientId)
    {
        if (!IsValidClientId(clientId))
            throw new ArgumentException("Invalid client ID.");

        if (!Directory.Exists(Path.GetFullPath(directory)))
            return false;

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Owner-only grant storage is currently verified only on Windows.");

        return await RevokeWindowsAsync(clientId);
    }

    [SupportedOSPlatform("windows")]
    private async Task<bool> RevokeWindowsAsync(string clientId)
    {
        EnsurePrivateDirectory();
        await using var gate = await AcquireLockAsync();
        var clients = await ReadCurrentAsync();
        var removed = clients.RemoveAll(client => client.Id == clientId);
        if (removed == 0)
            return false;

        await WriteAtomicallyAsync(clients);
        return true;
    }

    private string FullDirectory => Path.GetFullPath(directory);
    private string LivePath => Path.Combine(FullDirectory, FileName);

    [SupportedOSPlatform("windows")]
    private void EnsurePrivateDirectory()
    {
        var fullDirectory = FullDirectory;
        EnsureNoReparseDirectoryChain(fullDirectory, allowFinalMissing: true);

        var directoryAttributes = TryGetAttributes(fullDirectory);
        if (directoryAttributes is null)
        {
            try
            {
                FileSystemAclExtensions.CreateDirectory(CreatePrivateDirectorySecurity(), fullDirectory);
            }
            catch (IOException) when (Directory.Exists(fullDirectory))
            {
                // A concurrent creator is acceptable only if the resulting ACL verifies below.
            }
        }

        directoryAttributes = TryGetAttributes(fullDirectory);
        if (directoryAttributes is null ||
            (directoryAttributes.Value & FileAttributes.Directory) == 0 ||
            (directoryAttributes.Value & FileAttributes.ReparsePoint) != 0 ||
            !HasPrivateDirectoryAcl(fullDirectory))
            throw new UnauthorizedAccessException("Grant directory is not an owner-only, non-symlink directory.");
    }

    [SupportedOSPlatform("windows")]
    private async Task<FileStream> AcquireLockAsync()
    {
        var path = Path.Combine(FullDirectory, LockName);
        for (var attempt = 0; attempt <= 50; attempt++)
        {
            var attributes = TryGetAttributes(path);
            if (attributes is not null)
            {
                if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || !HasPrivateFileAcl(path))
                    throw new UnauthorizedAccessException("Grant lock is not an owner-only regular file.");
            }

            try
            {
                if (attributes is null)
                {
                    var created = FileSystemAclExtensions.Create(
                        new FileInfo(path),
                        FileMode.CreateNew,
                        FileSystemRights.FullControl,
                        FileShare.None,
                        4096,
                        FileOptions.WriteThrough,
                        CreatePrivateFileSecurity());
                    if (!HasPrivateFileAcl(path))
                    {
                        await created.DisposeAsync();
                        throw new UnauthorizedAccessException("Grant lock ACL could not be verified.");
                    }
                    return created;
                }

                return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 50)
            {
                await Task.Delay(100);
            }
        }

        throw new IOException("Could not acquire the local grant lock.");
    }

    [SupportedOSPlatform("windows")]
    private async Task<List<Client>> ReadCurrentAsync()
    {
        var attributes = TryGetAttributes(LivePath);
        if (attributes is null)
            return [];
        if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || !HasPrivateFileAcl(LivePath))
            throw new UnauthorizedAccessException("Grant file is not an owner-only regular file.");

        await using var stream = new FileStream(LivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaximumBytes)
            throw new JsonException("Grant file exceeds the size limit.");

        var bytes = new byte[MaximumBytes + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false);
        if (count > MaximumBytes)
            throw new JsonException("Grant file exceeds the size limit.");

        using var document = JsonDocument.Parse(bytes.AsMemory(0, count), new JsonDocumentOptions { MaxDepth = 5 });
        var root = document.RootElement;
        if (!HasExactKeys(root, "version", "clients") ||
            root.GetProperty("version").ValueKind != JsonValueKind.Number ||
            !root.GetProperty("version").TryGetInt32(out var version) || version != 1)
            throw new JsonException("Invalid grant file.");

        var clientValues = root.GetProperty("clients");
        if (clientValues.ValueKind != JsonValueKind.Array || clientValues.GetArrayLength() > MaximumClients)
            throw new JsonException("Invalid grant file.");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var digests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clients = new List<Client>(clientValues.GetArrayLength());
        foreach (var value in clientValues.EnumerateArray())
        {
            if (!HasExactKeys(value, "id", "tokenDigest", "expiresUtc"))
                throw new JsonException("Invalid grant file.");
            var id = ReadString(value.GetProperty("id"));
            var digest = ReadString(value.GetProperty("tokenDigest"));
            var expiryValue = value.GetProperty("expiresUtc");
            if (!IsValidClientId(id) || !ids.Add(id!) ||
                digest is not { Length: 64 } || !digest.All(Uri.IsHexDigit) || !digests.Add(digest) ||
                expiryValue.ValueKind != JsonValueKind.String ||
                !expiryValue.TryGetDateTimeOffset(out var expiry) || expiry.Offset != TimeSpan.Zero)
                throw new JsonException("Invalid grant file.");

            var expiryText = expiryValue.GetString()!;
            if (!expiryText.EndsWith('Z') && !expiryText.EndsWith("+00:00", StringComparison.Ordinal))
                throw new JsonException("Invalid grant file.");
            clients.Add(new Client(id!, digest, expiryText));
        }

        return clients;
    }

    [SupportedOSPlatform("windows")]
    private async Task WriteAtomicallyAsync(List<Client> clients)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Catalog(1, clients), JsonOptions);
        if (bytes.Length > MaximumBytes)
            throw new JsonException("Grant file exceeds the size limit.");

        var temporary = Path.Combine(FullDirectory, $".http-clients-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = FileSystemAclExtensions.Create(
                new FileInfo(temporary),
                FileMode.CreateNew,
                FileSystemRights.FullControl,
                FileShare.None,
                4096,
                FileOptions.WriteThrough,
                CreatePrivateFileSecurity()))
            {
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
                stream.Flush(flushToDisk: true);
            }

            if (!HasPrivateFileAcl(temporary))
                throw new UnauthorizedAccessException("Temporary grant file ACL could not be verified.");
            var liveAttributes = TryGetAttributes(LivePath);
            if (liveAttributes is not null &&
                ((liveAttributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || !HasPrivateFileAcl(LivePath)))
                throw new UnauthorizedAccessException("Existing grant file is not an owner-only regular file.");

            File.Move(temporary, LivePath, overwrite: true);
            if (!HasPrivateFileAcl(LivePath))
                throw new UnauthorizedAccessException("Published grant file ACL could not be verified.");
        }
        finally
        {
            if (TryGetAttributes(temporary) is not null)
                File.Delete(temporary);
        }
    }

    internal static void EnsureNoReparseDirectoryChain(string path, bool allowFinalMissing)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath) ?? throw new IOException("Grant path is not rooted.");
        var segments = fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var index = 0; index < segments.Length; index++)
        {
            current = Path.Combine(current, segments[index]);
            var attributes = TryGetAttributes(current);
            if (attributes is null)
            {
                if (allowFinalMissing && index == segments.Length - 1)
                    return;
                throw new DirectoryNotFoundException("Grant directory parent is missing.");
            }
            if ((attributes.Value & FileAttributes.ReparsePoint) != 0 ||
                (attributes.Value & FileAttributes.Directory) == 0)
                throw new IOException("Grant path contains a symlink or non-directory component.");
        }
    }

    internal static FileAttributes? TryGetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    internal static DirectorySecurity CreatePrivateDirectorySecurity()
    {
        var user = CurrentUserSid();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(user);
        security.AddAccessRule(new FileSystemAccessRule(
            user,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    internal static FileSecurity CreatePrivateFileSecurity()
    {
        var user = CurrentUserSid();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(user);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier CurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new UnauthorizedAccessException("Current Windows account has no SID.");
    }

    [SupportedOSPlatform("windows")]
    internal static bool HasPrivateDirectoryAcl(string path)
    {
        var expectedUser = CurrentUserSid();
        var security = FileSystemAclExtensions.GetAccessControl(
            new DirectoryInfo(path), AccessControlSections.Owner | AccessControlSections.Access);
        if (!security.AreAccessRulesProtected || security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            !owner.Equals(expectedUser))
            return false;
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, targetType: typeof(SecurityIdentifier));
        return rules.Count == 1 && rules[0] is FileSystemAccessRule rule &&
            rule.IdentityReference.Equals(expectedUser) && rule.AccessControlType == AccessControlType.Allow &&
            rule.FileSystemRights == FileSystemRights.FullControl &&
            rule.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) &&
            rule.PropagationFlags == PropagationFlags.None;
    }

    [SupportedOSPlatform("windows")]
    internal static bool HasPrivateFileAcl(string path) => IsPrivateFileSecurity(
        FileSystemAclExtensions.GetAccessControl(new FileInfo(path), AccessControlSections.Owner | AccessControlSections.Access));

    [SupportedOSPlatform("windows")]
    internal static bool HasPrivateFileAcl(FileStream stream) => IsPrivateFileSecurity(
        FileSystemAclExtensions.GetAccessControl(stream));

    [SupportedOSPlatform("windows")]
    private static bool IsPrivateFileSecurity(FileSecurity security)
    {
        var expectedUser = CurrentUserSid();
        if (!security.AreAccessRulesProtected || security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            !owner.Equals(expectedUser))
            return false;
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, targetType: typeof(SecurityIdentifier));
        return rules.Count == 1 && rules[0] is FileSystemAccessRule rule &&
            rule.IdentityReference.Equals(expectedUser) && rule.AccessControlType == AccessControlType.Allow &&
            rule.FileSystemRights == FileSystemRights.FullControl &&
            rule.InheritanceFlags == InheritanceFlags.None && rule.PropagationFlags == PropagationFlags.None;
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

    private sealed record Catalog(int version, List<Client> clients);
    private sealed record Client(string Id, string TokenDigest, string ExpiresUtc);
}
