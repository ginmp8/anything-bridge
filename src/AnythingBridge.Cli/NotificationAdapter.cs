using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AnythingBridge;

internal static class NotificationAdapter
{
    internal const string Usage =
        "notification manifest pin <absolute-manifest-file> --confirm | notification manifest revoke <absolute-manifest-file> --confirm | notification get-server-information <absolute-manifest-file> --confirm | notification get-capabilities <absolute-manifest-file> --confirm";
    internal const int MaximumStandardOutputCharacters = 16 * 1024;
    internal const int MaximumStandardErrorCharacters = 4 * 1024;
    internal static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ProcessCleanupTimeout = TimeSpan.FromSeconds(2);
    private const long MaximumExecutableBytes = 128L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] CapabilityNames =
    [
        "action-icons", "actions", "body", "body-hyperlinks", "body-images", "body-markup", "icon-multi",
        "icon-static", "persistence", "sound", "x-canonical-private-icon-only"
    ];

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        if (args is ["notification", "--help"] or ["notification", "-h"])
        {
            await output.WriteLineAsync("Usage: anything " + Usage);
            return 0;
        }
        if (!OperatingSystem.IsLinux())
            return await FailAsync(error, "unsupported_platform", 2);

        try
        {
            if (args is ["notification", "manifest", "pin", var pinPath, "--confirm"])
            {
                var hash = await FingerprintExecutableAsync(NotificationAdapterManifestStore.BackendPath);
                if (hash is null)
                    throw new NotificationAdapterException("gdbus_unavailable");
                await NotificationAdapterManifestStore.CreateAsync(pinPath, hash);
                await output.WriteLineAsync(NotificationAdapterManifestStore.Serialize(
                    NotificationAdapterManifestStore.Create(hash)));
                return 0;
            }
            if (args is ["notification", "manifest", "revoke", var revokePath, "--confirm"])
            {
                await NotificationAdapterManifestStore.RevokeAsync(revokePath);
                await output.WriteLineAsync(JsonSerializer.Serialize(new { status = "revoked" }, JsonOptions));
                return 0;
            }
            if (args is ["notification", "get-server-information", var informationPath, "--confirm"])
            {
                var manifest = await NotificationAdapterManifestStore.ReadAsync(informationPath);
                if (manifest.Status == "revoked")
                    throw new NotificationAdapterException("manifest_revoked");
                var information = await GetServerInformationAsync(informationPath, manifest);
                await output.WriteLineAsync(JsonSerializer.Serialize(information, JsonOptions));
                return 0;
            }
            if (args is ["notification", "get-capabilities", var capabilitiesPath, "--confirm"])
            {
                var manifest = await NotificationAdapterManifestStore.ReadAsync(capabilitiesPath);
                if (manifest.Status == "revoked")
                    throw new NotificationAdapterException("manifest_revoked");
                var capabilities = await GetCapabilitiesAsync(capabilitiesPath, manifest);
                await output.WriteLineAsync(JsonSerializer.Serialize(capabilities, JsonOptions));
                return 0;
            }

            return await FailAsync(error, "invalid_arguments", 2, includeUsage: true);
        }
        catch (NotificationAdapterException exception)
        {
            return await FailAsync(error, exception.Code, exception.Code == "unsupported_platform" ? 2 : 1);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                                          ArgumentException or InvalidOperationException or NotSupportedException or
                                          System.Security.SecurityException or OperationCanceledException)
        {
            return await FailAsync(error, "operation_failed", 1);
        }
    }

    internal static async Task<string?> FingerprintExecutableAsync(
        string executablePath, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsLinux() || executablePath != NotificationAdapterManifestStore.BackendPath ||
            !LinuxRegularFile.IsRegularPath(executablePath))
            return null;

        try
        {
            if ((File.GetUnixFileMode(executablePath) &
                    (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                return null;
            var file = new FileInfo(executablePath);
            file.Refresh();
            var length = file.Length;
            if (!file.Exists || length is <= 0 or > MaximumExecutableBytes)
                return null;
            await using var stream = LinuxRegularFile.OpenRead(executablePath);
            if (stream.Length != length)
                return null;
            var digest = await SHA256.HashDataAsync(stream, cancellationToken);
            file.Refresh();
            if (!file.Exists || file.Length != length || !LinuxRegularFile.IsRegularPath(executablePath))
                return null;
            return Convert.ToHexString(digest).ToLowerInvariant();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
                                          NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static bool TryParseLocalSessionAddress(string? value, out string address)
    {
        address = string.Empty;
        const string prefix = "unix:path=";
        if (value is null || value.Length is 0 or > 4096 || !value.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var suffix = value[prefix.Length..];
        var comma = suffix.IndexOf(',');
        var path = comma < 0 ? suffix : suffix[..comma];
        if (comma >= 0)
        {
            var attributes = suffix[comma..];
            if (attributes.Length != 38 || !attributes.StartsWith(",guid=", StringComparison.Ordinal) ||
                !attributes.AsSpan(6).ToString().All(Uri.IsHexDigit))
                return false;
        }
        if (!Path.IsPathFullyQualified(path) || path.Contains('\0') || path.Length > 2048 || path.Contains('%') ||
            path.Contains("//", StringComparison.Ordinal) ||
            path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => segment is "." or "..") ||
            path.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '/' or '.' or '_' or '-')) ||
            !IsSessionSocketPath(path))
            return false;
        address = prefix + path;
        return true;
    }

    internal static bool TryParseOwner(string output, out string owner)
    {
        owner = string.Empty;
        if (!TryParseStringTuple(output, 1, out var values))
            return false;
        var candidate = values[0];
        if (candidate.Length is < 4 or > 128 || candidate[0] != ':' ||
            candidate.Skip(1).Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.')) ||
            candidate.Count(character => character == '.') == 0)
            return false;
        owner = candidate;
        return true;
    }

    internal static bool TryParseServerInformation(string output, out NotificationServerInformation? information)
    {
        information = null;
        if (!TryParseStringTuple(output, 4, out var values))
            return false;
        information = new(values[0], values[1], values[2], values[3]);
        return true;
    }

    internal static bool TryParseCapabilities(string output, out NotificationCapabilities? capabilities)
    {
        capabilities = null;
        var parser = new VariantStringParser(output);
        if (!parser.TryReadCapabilities(out var values) || !parser.AtEnd || values.Length > 128 ||
            values.Distinct(StringComparer.Ordinal).Count() != values.Length ||
            values.Any(value => !IsCapability(value)) ||
            values.Contains("icon-multi", StringComparer.Ordinal) && values.Contains("icon-static", StringComparer.Ordinal))
            return false;
        capabilities = new(values);
        return true;
    }

    internal static ProcessStartInfo CreateStartInfo(string busAddress, string destination, string objectPath,
        string method, string[] methodArguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = NotificationAdapterManifestStore.BackendPath,
            WorkingDirectory = "/usr/bin",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("call");
        startInfo.ArgumentList.Add("--address");
        startInfo.ArgumentList.Add(busAddress);
        startInfo.ArgumentList.Add("--timeout");
        startInfo.ArgumentList.Add("2");
        startInfo.ArgumentList.Add("--dest");
        startInfo.ArgumentList.Add(destination);
        startInfo.ArgumentList.Add("--object-path");
        startInfo.ArgumentList.Add(objectPath);
        startInfo.ArgumentList.Add("--method");
        startInfo.ArgumentList.Add(method);
        foreach (var argument in methodArguments)
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment.Clear();
        startInfo.Environment["DBUS_SESSION_BUS_ADDRESS"] = busAddress;
        startInfo.Environment["LC_ALL"] = "C";
        return startInfo;
    }

    private static async Task<NotificationServerInformation> GetServerInformationAsync(
        string manifestPath, NotificationAdapterManifest manifest)
    {
        using var deadline = new CancellationTokenSource(OperationTimeout);
        var busAddress = ResolveSessionAddress();
        var ownerResult = await CallAsync(manifestPath, manifest, busAddress, "org.freedesktop.DBus",
            "/org/freedesktop/DBus", "org.freedesktop.DBus.GetNameOwner", [NotificationAdapterManifestStore.Service],
            deadline.Token);
        if (ownerResult.FailureCode is not null || ownerResult.ExitCode != 0)
            throw new NotificationAdapterException("service_unavailable");
        if (!TryParseOwner(ownerResult.StandardOutput, out var owner))
            throw new NotificationAdapterException("malformed_bus_response");

        var result = await CallAsync(manifestPath, manifest, busAddress, owner, NotificationAdapterManifestStore.ObjectPath,
            NotificationAdapterManifestStore.Interface + ".GetServerInformation", [], deadline.Token);
        if (result.FailureCode is not null || result.ExitCode != 0 ||
            !TryParseServerInformation(result.StandardOutput, out var information) || information is null)
            throw new NotificationAdapterException("malformed_backend_response");
        ValidateServerInformation(manifest, information);
        return information;
    }

    private static async Task<NotificationCapabilities> GetCapabilitiesAsync(
        string manifestPath, NotificationAdapterManifest manifest)
    {
        using var deadline = new CancellationTokenSource(OperationTimeout);
        var busAddress = ResolveSessionAddress();
        var ownerResult = await CallAsync(manifestPath, manifest, busAddress, "org.freedesktop.DBus",
            "/org/freedesktop/DBus", "org.freedesktop.DBus.GetNameOwner", [NotificationAdapterManifestStore.Service],
            deadline.Token);
        if (ownerResult.FailureCode is not null || ownerResult.ExitCode != 0)
            throw new NotificationAdapterException("service_unavailable");
        if (!TryParseOwner(ownerResult.StandardOutput, out var owner))
            throw new NotificationAdapterException("malformed_bus_response");

        var identityResult = await CallAsync(manifestPath, manifest, busAddress, owner,
            NotificationAdapterManifestStore.ObjectPath,
            NotificationAdapterManifestStore.Interface + ".GetServerInformation", [], deadline.Token);
        if (identityResult.FailureCode is not null || identityResult.ExitCode != 0 ||
            !TryParseServerInformation(identityResult.StandardOutput, out var information) || information is null)
            throw new NotificationAdapterException("malformed_backend_response");
        ValidateServerInformation(manifest, information);

        var result = await CallAsync(manifestPath, manifest, busAddress, owner, NotificationAdapterManifestStore.ObjectPath,
            NotificationAdapterManifestStore.Interface + ".GetCapabilities", [], deadline.Token);
        if (result.FailureCode is not null || result.ExitCode != 0 ||
            !TryParseCapabilities(result.StandardOutput, out var capabilities) || capabilities is null)
            throw new NotificationAdapterException("malformed_backend_response");
        return capabilities;
    }

    private static async Task<NotificationProcessCapture> CallAsync(string manifestPath,
        NotificationAdapterManifest manifest,
        string busAddress, string destination, string objectPath, string method, string[] methodArguments,
        CancellationToken cancellationToken)
    {
        await EnsureManifestCurrentAsync(manifestPath, manifest.BackendSha256);
        if (!FixedTimeHexEquals(await FingerprintExecutableAsync(NotificationAdapterManifestStore.BackendPath,
                cancellationToken), manifest.BackendSha256))
            throw new NotificationAdapterException("gdbus_pin_mismatch");
        var startInfo = CreateStartInfo(busAddress, destination, objectPath, method, methodArguments);
        var capture = await RunProcessAsync(startInfo, cancellationToken);
        if (capture.FailureCode is not null)
            throw new NotificationAdapterException(capture.FailureCode);
        await EnsureManifestCurrentAsync(manifestPath, manifest.BackendSha256);
        if (!FixedTimeHexEquals(await FingerprintExecutableAsync(NotificationAdapterManifestStore.BackendPath,
                cancellationToken), manifest.BackendSha256))
            throw new NotificationAdapterException("gdbus_pin_mismatch");
        return capture;
    }

    private static async Task EnsureManifestCurrentAsync(string path, string expectedSha256)
    {
        var current = await NotificationAdapterManifestStore.ReadAsync(path);
        if (current.Status == "revoked")
            throw new NotificationAdapterException("manifest_revoked");
        if (!FixedTimeHexEquals(current.BackendSha256, expectedSha256))
            throw new NotificationAdapterException("manifest_changed");
    }

    private static async Task<NotificationProcessCapture> RunProcessAsync(
        ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return Failed("gdbus_unavailable");
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
                                          IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Failed("gdbus_unavailable");
        }

        process.StandardInput.Close();
        var standardOutput = ReadBoundedAsync(process.StandardOutput, process, MaximumStandardOutputCharacters,
            capture: true, cancellationToken);
        var standardError = ReadBoundedAsync(process.StandardError, process, MaximumStandardErrorCharacters,
            capture: false, cancellationToken);
        try
        {
            await ProcessTreeStopper.WaitForCompletionAsync(cancellationToken,
                process.WaitForExitAsync(cancellationToken), standardOutput, standardError);
            return new(process.ExitCode, await standardOutput, null);
        }
        catch (NotificationOutputLimitException)
        {
            ProcessTreeStopper.TryKill(process);
            await WaitForExitAfterStopAsync(process);
            return Failed("output_limit_exceeded");
        }
        catch (OperationCanceledException)
        {
            ProcessTreeStopper.TryKill(process);
            await WaitForExitAfterStopAsync(process);
            return Failed("operation_timed_out");
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            ProcessTreeStopper.TryKill(process);
            await WaitForExitAfterStopAsync(process);
            return Failed("gdbus_failed");
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, Process process, int maximumCharacters,
        bool capture, CancellationToken cancellationToken)
    {
        var output = capture ? new StringBuilder() : null;
        var total = 0;
        var buffer = new char[1024];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
                return output?.ToString() ?? string.Empty;
            total += read;
            if (total > maximumCharacters)
            {
                ProcessTreeStopper.TryKill(process);
                throw new NotificationOutputLimitException();
            }
            output?.Append(buffer, 0, read);
        }
    }

    private static void ValidateServerInformation(NotificationAdapterManifest manifest,
        NotificationServerInformation information)
    {
        if (information.Name != manifest.ServerName || information.Vendor != manifest.Vendor ||
            information.Version != manifest.ServerVersion || information.SpecificationVersion != manifest.SpecificationVersion)
            throw new NotificationAdapterException("unsupported_notification_server");
    }

    private static string ResolveSessionAddress()
    {
        var configured = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        if (configured is null && IsStandardRuntimeDirectory(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")) &&
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { } runtimeDirectory)
            configured = "unix:path=" + Path.Combine(runtimeDirectory, "bus");
        if (!TryParseLocalSessionAddress(configured, out var address))
            throw new NotificationAdapterException("local_session_bus_unavailable");
        return address;
    }

    private static bool IsSessionSocketPath(string path)
    {
        const string privateBusPrefix = "/tmp/dbus-";
        if (path.StartsWith(privateBusPrefix, StringComparison.Ordinal) && path.Length > privateBusPrefix.Length &&
            path.Length <= privateBusPrefix.Length + 64 &&
            path[privateBusPrefix.Length..].All(char.IsAsciiLetterOrDigit))
            return true;

        var runtimeDirectory = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return IsStandardRuntimeDirectory(runtimeDirectory) &&
            string.Equals(path, Path.Combine(runtimeDirectory!, "bus"), StringComparison.Ordinal);
    }

    private static bool IsStandardRuntimeDirectory(string? path)
    {
        if (path is null || path.Length > 128 || !Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal))
            return false;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 3 && segments[0] == "run" && segments[1] == "user" &&
            segments[2].Length is > 0 and <= 10 && segments[2].All(char.IsAsciiDigit);
    }

    private static bool TryParseStringTuple(string output, int count, out string[] values)
    {
        var parser = new VariantStringParser(output);
        return parser.TryReadStringTuple(count, out values) && parser.AtEnd;
    }

    private static bool IsCapability(string value) => value.Length is > 0 and <= 128 &&
        (CapabilityNames.Contains(value, StringComparer.Ordinal) || value.StartsWith("x-vendor-", StringComparison.Ordinal)) &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

    internal static bool FixedTimeHexEquals(string? left, string right)
    {
        if (left is null)
            return false;
        try
        {
            var leftBytes = Convert.FromHexString(left);
            var rightBytes = Convert.FromHexString(right);
            return leftBytes.Length == rightBytes.Length && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static async Task WaitForExitAfterStopAsync(Process process)
    {
        using var cleanup = new CancellationTokenSource(ProcessCleanupTimeout);
        try { await process.WaitForExitAsync(cleanup.Token); }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
                                          ObjectDisposedException or OperationCanceledException) { }
    }

    private static async Task<int> FailAsync(TextWriter error, string code, int exitCode, bool includeUsage = false)
    {
        await error.WriteLineAsync("notification_" + code);
        if (includeUsage)
            await error.WriteLineAsync("Usage: anything " + Usage);
        return exitCode;
    }

    private static NotificationProcessCapture Failed(string code) => new(-1, string.Empty, code);

    private sealed class VariantStringParser(string input)
    {
        private readonly string _input = input;
        private int _index;
        internal bool AtEnd
        {
            get
            {
                SkipWhitespace();
                return _index == _input.Length;
            }
        }

        internal bool TryReadStringTuple(int count, out string[] values)
        {
            values = [];
            SkipWhitespace();
            if (!Consume('('))
                return false;
            var parsed = new List<string>(count);
            while (parsed.Count < count)
            {
                SkipWhitespace();
                if (!TryReadQuotedString(out var value))
                    return false;
                parsed.Add(value);
                SkipWhitespace();
                if (parsed.Count == count)
                    break;
                if (!Consume(','))
                    return false;
            }
            SkipWhitespace();
            if (Consume(','))
            {
                SkipWhitespace();
                if (_index >= _input.Length || _input[_index] != ')')
                    return false;
            }
            if (!Consume(')'))
                return false;
            values = parsed.ToArray();
            return true;
        }

        internal bool TryReadCapabilities(out string[] values)
        {
            values = [];
            SkipWhitespace();
            if (!Consume('('))
                return false;
            SkipWhitespace();
            if (!Consume('['))
                return false;
            var parsed = new List<string>();
            SkipWhitespace();
            if (!Consume(']'))
            {
                while (true)
                {
                    SkipWhitespace();
                    if (!TryReadQuotedString(out var value))
                        return false;
                    parsed.Add(value);
                    SkipWhitespace();
                    if (Consume(']'))
                        break;
                    if (!Consume(','))
                        return false;
                }
            }
            SkipWhitespace();
            if (!Consume(','))
                return false;
            SkipWhitespace();
            if (!Consume(')'))
                return false;
            values = parsed.ToArray();
            return true;
        }

        private bool TryReadQuotedString(out string value)
        {
            value = string.Empty;
            if (!Consume('\''))
                return false;
            var start = _index;
            while (_index < _input.Length && _input[_index] != '\'')
            {
                if (_input[_index] == '\\' || char.IsControl(_input[_index]))
                    return false;
                _index++;
            }
            if (_index >= _input.Length)
                return false;
            value = _input[start.._index];
            _index++;
            return true;
        }

        private bool Consume(char expected)
        {
            if (_index >= _input.Length || _input[_index] != expected)
                return false;
            _index++;
            return true;
        }

        private void SkipWhitespace()
        {
            while (_index < _input.Length && char.IsWhiteSpace(_input[_index]))
                _index++;
        }
    }

    private sealed class NotificationOutputLimitException : Exception { }
}

internal sealed record NotificationServerInformation(string Name, string Vendor, string Version,
    string SpecificationVersion);
internal sealed record NotificationCapabilities(string[] Capabilities);
internal sealed record NotificationProcessCapture(int ExitCode, string StandardOutput, string? FailureCode);
