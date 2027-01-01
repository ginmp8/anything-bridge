using System.Security.Cryptography;
using System.Text.Json;

namespace AnythingBridge;

internal sealed record NotificationAdapterManifest(
    int Version,
    string Status,
    string Adapter,
    string Platform,
    string ApplicationPackage,
    string ApplicationPackageVersion,
    string ServerName,
    string Vendor,
    string ServerVersion,
    string SpecificationVersion,
    string BackendPath,
    string BackendSha256,
    string BusPolicy,
    string Service,
    string ObjectPath,
    string Interface,
    string[] Methods,
    string SpecificationSource,
    string ReviewEvidence);

internal static class NotificationAdapterManifestStore
{
    internal const int Version = 1;
    internal const string Adapter = "xfce4-notifyd.read-only";
    internal const string BackendPath = "/usr/bin/gdbus";
    internal const string BusPolicy = "session-unix-path-no-autoactivation";
    internal const string Service = "org.freedesktop.Notifications";
    internal const string ObjectPath = "/org/freedesktop/Notifications";
    internal const string Interface = "org.freedesktop.Notifications";
    internal const string SpecificationSource =
        "https://specifications.freedesktop.org/notification/1.2/protocol.html";
    internal const string ReviewEvidence =
        "Debian xfce4-notifyd 0.9.7-2; isolated dbus-run-session and xvfb-run; read-only server information and capabilities";
    internal const int MaximumBytes = 16 * 1024;

    private static readonly string[] Methods = ["GetServerInformation", "GetCapabilities"];
    private static readonly string[] Properties =
    [
        "version", "status", "adapter", "platform", "applicationPackage", "applicationPackageVersion",
        "serverName", "vendor", "serverVersion", "specificationVersion", "backendPath", "backendSha256",
        "busPolicy", "service", "objectPath", "interface", "methods", "specificationSource", "reviewEvidence"
    ];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 4 };

    internal static NotificationAdapterManifest Create(string sha256, string status = "active") => new(
        Version, status, Adapter, "linux", "xfce4-notifyd", "0.9.7-2", "Xfce Notify Daemon", "Xfce", "0.9.7", "1.2",
        BackendPath, sha256, BusPolicy, Service, ObjectPath, Interface, [.. Methods], SpecificationSource, ReviewEvidence);

    internal static string Serialize(NotificationAdapterManifest manifest) =>
        JsonSerializer.Serialize(manifest, JsonOptions);

    internal static async Task<NotificationAdapterManifest> ReadAsync(string path)
    {
        if (!TryCanonicalPath(path, out var fullPath) || !LinuxRegularFile.IsRegularPath(fullPath))
            throw new NotificationAdapterException("manifest_unavailable");

        try
        {
            await using var stream = LinuxRegularFile.OpenRead(fullPath);
            if (stream.Length is <= 0 or > MaximumBytes)
                throw new NotificationAdapterException("manifest_invalid");
            var bytes = new byte[(int)stream.Length];
            var read = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: true);
            if (read != bytes.Length || stream.ReadByte() != -1 || !TryParse(bytes, out var manifest))
                throw new NotificationAdapterException("manifest_invalid");
            return manifest!;
        }
        catch (NotificationAdapterException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                                          ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            throw new NotificationAdapterException("manifest_unavailable");
        }
    }

    internal static async Task CreateAsync(string path, string sha256)
    {
        var manifest = Create(sha256);
        if (!TryParse(JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions), out _))
            throw new NotificationAdapterException("manifest_invalid");
        await WriteAsync(path, manifest, createOnly: true);
    }

    internal static async Task RevokeAsync(string path)
    {
        var manifest = await ReadAsync(path);
        if (manifest.Status == "revoked")
            return;
        await WriteAsync(path, manifest with { Status = "revoked" }, createOnly: false);
    }

    internal static bool TryParse(ReadOnlySpan<byte> bytes, out NotificationAdapterManifest? manifest)
    {
        manifest = null;
        try
        {
            using var json = JsonDocument.Parse(bytes.ToArray(), DocumentOptions);
            var root = json.RootElement;
            if (!HasExactProperties(root, Properties) ||
                !TryInt(root, "version", out var version) || version != Version ||
                !TryString(root, "status", out var status) || status is not ("active" or "revoked") ||
                !TryString(root, "adapter", out var adapter) || adapter != Adapter ||
                !TryString(root, "platform", out var platform) || platform != "linux" ||
                !TryString(root, "applicationPackage", out var package) || package != "xfce4-notifyd" ||
                !TryString(root, "applicationPackageVersion", out var packageVersion) || packageVersion != "0.9.7-2" ||
                !TryString(root, "serverName", out var serverName) || serverName != "Xfce Notify Daemon" ||
                !TryString(root, "vendor", out var vendor) || vendor != "Xfce" ||
                !TryString(root, "serverVersion", out var serverVersion) || serverVersion != "0.9.7" ||
                !TryString(root, "specificationVersion", out var specVersion) || specVersion != "1.2" ||
                !TryString(root, "backendPath", out var backendPath) || backendPath != BackendPath ||
                !TryString(root, "backendSha256", out var digest) || !IsDigest(digest) ||
                !TryString(root, "busPolicy", out var busPolicy) || busPolicy != BusPolicy ||
                !TryString(root, "service", out var service) || service != Service ||
                !TryString(root, "objectPath", out var objectPath) || objectPath != ObjectPath ||
                !TryString(root, "interface", out var @interface) || @interface != Interface ||
                !TryMethods(root, out var methods) ||
                !TryString(root, "specificationSource", out var specSource) || specSource != SpecificationSource ||
                !TryString(root, "reviewEvidence", out var evidence) || evidence != ReviewEvidence)
                return false;

            manifest = new(version, status, adapter, platform, package, packageVersion, serverName, vendor,
                serverVersion, specVersion, backendPath, digest, busPolicy, service, objectPath, @interface,
                methods, specSource, evidence);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or
                                          ArgumentException or FormatException)
        {
            return false;
        }
    }

    private static async Task WriteAsync(string path, NotificationAdapterManifest manifest, bool createOnly)
    {
        if (!TryCanonicalPath(path, out var fullPath) || !TrySafeExistingDirectory(Path.GetDirectoryName(fullPath)!))
            throw new NotificationAdapterException("manifest_path_invalid");
        if (createOnly && (File.Exists(fullPath) || Directory.Exists(fullPath) || LinuxRegularFile.IsRegularPath(fullPath)))
            throw new NotificationAdapterException("manifest_already_exists");
        if (!createOnly && !LinuxRegularFile.IsRegularPath(fullPath))
            throw new NotificationAdapterException("manifest_unavailable");

        var temporary = Path.Combine(Path.GetDirectoryName(fullPath)!, ".notification-manifest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
            if (bytes.Length > MaximumBytes)
                throw new NotificationAdapterException("manifest_invalid");
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                if (!OperatingSystem.IsLinux())
                    throw new NotificationAdapterException("unsupported_platform");
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, fullPath, overwrite: !createOnly);
        }
        catch (NotificationAdapterException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
                                          NotSupportedException or System.Security.SecurityException)
        {
            throw new NotificationAdapterException("manifest_write_failed");
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool TryMethods(JsonElement root, out string[] methods)
    {
        methods = [];
        var element = root.GetProperty("methods");
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != Methods.Length)
            return false;
        methods = element.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String
            ? item.GetString() ?? string.Empty : string.Empty).ToArray();
        return methods.SequenceEqual(Methods, StringComparer.Ordinal);
    }

    private static bool TryCanonicalPath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (path is null || path.Length is 0 or > 32_768 || path.Contains('\0') || !Path.IsPathFullyQualified(path))
            return false;
        try
        {
            fullPath = Path.GetFullPath(path);
            return string.Equals(fullPath, path, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool TrySafeExistingDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return false;
            var full = Path.GetFullPath(path);
            var current = Path.GetPathRoot(full)!;
            foreach (var segment in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
                                          NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool HasExactProperties(JsonElement element, IReadOnlyCollection<string> expected)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!names.Add(property.Name) || !expected.Contains(property.Name, StringComparer.Ordinal))
                return false;
        return names.Count == expected.Count;
    }

    private static bool TryString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        var element = root.GetProperty(name);
        if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } text)
            return false;
        value = text;
        return true;
    }

    private static bool TryInt(JsonElement root, string name, out int value)
    {
        value = 0;
        var element = root.GetProperty(name);
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
    }

    private static bool IsDigest(string value) => value.Length == 64 && value == value.ToLowerInvariant() &&
        value.All(Uri.IsHexDigit);
}

internal sealed class NotificationAdapterException(string code) : Exception(code)
{
    internal string Code { get; } = code;
}
