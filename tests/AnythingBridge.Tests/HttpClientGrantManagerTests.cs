using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Text.Json;
using AnythingBridge;

internal static class HttpClientGrantManagerTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows())
        {
            check(true, "owner-only HTTP grant provisioning is skipped outside Windows");
            return;
        }

        var now = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var clock = new Clock(now);
        var directory = Path.Combine(root, "operator-http-grants-fixture");
        var firstToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var secondToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var firstDigest = SHA256.HashData(Convert.FromHexString(firstToken));
        var secondDigest = SHA256.HashData(Convert.FromHexString(secondToken));
        var expiry = now.AddDays(1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

        async Task<int> CommandAsync(string[] args, string tokenText = "", bool redirected = true,
            TextWriter? outputWriter = null, TextWriter? errorWriter = null)
        {
            return await HttpClientGrantCommands.RunAsync(
                args,
                new StringReader(tokenText),
                redirected,
                directory,
                clock,
                outputWriter ?? TextWriter.Null,
                errorWriter ?? TextWriter.Null);
        }

        var unconfirmed = await CommandAsync(["http-client", "provision", "fixture-a", expiry], firstToken);
        check(unconfirmed == 2 && !Directory.Exists(directory), "provision requires explicit --confirm and does not write");

        var invalidUtc = await CommandAsync(
            ["http-client", "provision", "fixture-a", now.AddDays(31).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), "--confirm"], firstToken);
        var offsetExpiry = await CommandAsync(
            ["http-client", "provision", "fixture-a", now.AddDays(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture), "--confirm"], firstToken);
        var invalidId = await CommandAsync(["http-client", "provision", "bad/id", expiry, "--confirm"], firstToken);
        check(invalidUtc == 2 && offsetExpiry == 2 && invalidId == 2 && !Directory.Exists(directory),
            "invalid ID, non-Z expiry, and expiry outside the UTC lifetime bound do not write");

        var noRedirect = await CommandAsync(["http-client", "provision", "fixture-a", expiry, "--confirm"], firstToken, redirected: false);
        check(noRedirect == 2 && !Directory.Exists(directory), "provision refuses non-redirected token input");
        var oversizedInput = await CommandAsync(["http-client", "provision", "fixture-a", expiry, "--confirm"], firstToken + "\nx");
        check(oversizedInput == 2 && !Directory.Exists(directory), "oversized redirected token input is rejected before writing");

        using var provisionOutput = new StringWriter();
        using var provisionError = new StringWriter();
        var provisioned = await CommandAsync(
            ["http-client", "provision", "fixture-a", expiry, "--confirm"], firstToken + "\r\n", outputWriter: provisionOutput, errorWriter: provisionError);
        var grantFile = Path.Combine(directory, "http-clients.json");
        var contents = await File.ReadAllTextAsync(grantFile);
        using var document = JsonDocument.Parse(contents);
        var client = document.RootElement.GetProperty("clients")[0];
        check(provisioned == 0 && document.RootElement.GetProperty("version").GetInt32() == 1 &&
            document.RootElement.GetProperty("clients").GetArrayLength() == 1 &&
            client.GetProperty("id").GetString() == "fixture-a" &&
            client.GetProperty("tokenDigest").GetString() == Convert.ToHexString(firstDigest) &&
            client.GetProperty("expiresUtc").GetString() == now.AddDays(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            "provision writes the existing version-1 digest-only schema");
        check(!contents.Contains(firstToken, StringComparison.Ordinal) &&
            !provisionOutput.ToString().Contains(firstToken, StringComparison.Ordinal) &&
            !provisionError.ToString().Contains(firstToken, StringComparison.Ordinal),
            "provision never writes or echoes the plaintext token");

        using var replayOutput = new StringWriter();
        using var replayError = new StringWriter();
        var replayed = await CommandAsync(
            ["http-client", "provision", "fixture-replay", expiry, "--confirm"], firstToken,
            outputWriter: replayOutput, errorWriter: replayError);
        var afterReplay = await File.ReadAllTextAsync(grantFile);
        check(replayed == 1 && afterReplay == contents &&
            !replayOutput.ToString().Contains(firstToken, StringComparison.Ordinal) &&
            !replayError.ToString().Contains(firstToken, StringComparison.Ordinal),
            "replayed fixture token is rejected without changing grants or exposing plaintext");

        var validator = new HttpClientGrants(grantFile, clock);
        check(await validator.AllowsAsync(firstDigest, default), "provisioned fixture token reaches the existing grant validator");
        var unconfirmedRevoke = await CommandAsync(["http-client", "revoke", "fixture-a"]);
        check(unconfirmedRevoke == 2 && await validator.AllowsAsync(firstDigest, default),
            "revoke requires explicit --confirm and does not change grants");

        var duplicateId = await CommandAsync(["http-client", "provision", "fixture-a", expiry, "--confirm"], secondToken);
        var secondExpiry = now.AddDays(2).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var secondProvision = await CommandAsync(["http-client", "provision", "fixture-b", secondExpiry, "--confirm"], secondToken);
        check(duplicateId == 1 && secondProvision == 0, "duplicate client ID is rejected and a distinct client can be provisioned");

        var directorySecurity = FileSystemAclExtensions.GetAccessControl(
            new DirectoryInfo(directory), AccessControlSections.Owner | AccessControlSections.Access);
        var fileSecurity = FileSystemAclExtensions.GetAccessControl(
            new FileInfo(grantFile), AccessControlSections.Owner | AccessControlSections.Access);
        check(IsOwnerOnly(directorySecurity, directory: true) && IsOwnerOnly(fileSecurity, directory: false),
            "fixture grant directory and file have verified owner-only ACLs");

        using var revokeOutput = new StringWriter();
        var store = new HttpClientGrantStore(directory, clock);
        var revoked = await VerifyRunningServerAsync(
            store, firstToken, secondToken,
            () => CommandAsync(["http-client", "revoke", "fixture-a", "--confirm"], outputWriter: revokeOutput),
            check);
        check(revoked == 0 && !await validator.AllowsAsync(firstDigest, default) &&
            await validator.AllowsAsync(secondDigest, default) &&
            revokeOutput.ToString().Contains("revoked", StringComparison.Ordinal),
            "confirmed revocation removes only the selected client grant");

        await File.WriteAllTextAsync(grantFile, "invalid JSON");
        var invalidBefore = await File.ReadAllBytesAsync(grantFile);
        try
        {
            await new HttpClientGrantStore(directory, clock).ProvisionAsync("fixture-c", firstDigest, now.AddDays(1));
            check(false, "corrupt fixture grants should reject provisioning");
        }
        catch (JsonException)
        {
            check(true, "corrupt fixture grants reject provisioning");
        }
        check((await File.ReadAllBytesAsync(grantFile)).SequenceEqual(invalidBefore),
            "failed provisioning preserves the invalid file without partial replacement");
        check(!Directory.GetFiles(directory, ".http-clients-*.tmp").Any(), "atomic fixture update leaves no temporary grant files");

        CryptographicOperations.ZeroMemory(firstDigest);
        CryptographicOperations.ZeroMemory(secondDigest);
    }

    private static async Task<int> VerifyRunningServerAsync(
        HttpClientGrantStore store, string first, string second, Func<Task<int>> revoke, Action<bool, string> check)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var dispatches = 0;
        var server = ScopedHttp.RunAsync(port, store.AllowsAsync, async (output, _) =>
        {
            Interlocked.Increment(ref dispatches);
            await output.WriteLineAsync("""{"repository":"fixture/approved"}""");
            return 0;
        }, deadline.Token);

        async Task<(int Status, string Body)> CallAsync(string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp");
            request.Headers.Authorization = new("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
            request.Content = new StringContent("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"github_repository_metadata","arguments":{}}}
                """, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, deadline.Token);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(deadline.Token));
        }

        try
        {
            var a = await CallAsync(first);
            var b = await CallAsync(second);
            check(a.Status == 200 && b.Status == 200 && dispatches == 2 &&
                a.Body.Contains("fixture/approved") && b.Body.Contains("fixture/approved"),
                "two managed clients reach the pinned HTTP fixture independently");
            var result = await revoke();
            check(result == 0 && (await CallAsync(first)).Status == 401 && dispatches == 2,
                "CLI revoke denies the selected client on the same running server");
            var remains = await CallAsync(second);
            check(remains.Status == 200 && remains.Body.Contains("fixture/approved") && dispatches == 3,
                "the other managed client retains only the pinned HTTP fixture");
            return result;
        }
        finally
        {
            await deadline.CancelAsync();
            await server;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool IsOwnerOnly(FileSystemSecurity security, bool directory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User;
        if (user is null || !security.AreAccessRulesProtected ||
            security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !owner.Equals(user))
            return false;
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, targetType: typeof(SecurityIdentifier));
        if (rules.Count != 1 || rules[0] is not FileSystemAccessRule rule)
            return false;
        return rule.IdentityReference.Equals(user) && rule.AccessControlType == AccessControlType.Allow &&
            rule.FileSystemRights == FileSystemRights.FullControl &&
            rule.InheritanceFlags == (directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None) &&
            rule.PropagationFlags == PropagationFlags.None;
    }
}
