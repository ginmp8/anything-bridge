using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class NotificationAdapterTests
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        var sample = NotificationAdapterManifestStore.Create(new string('a', 64));
        var manifestBytes = Encoding.UTF8.GetBytes(NotificationAdapterManifestStore.Serialize(sample));
        check(NotificationAdapterManifestStore.TryParse(manifestBytes, out var parsed) && parsed is not null &&
              parsed.Version == sample.Version && parsed.Status == sample.Status &&
              parsed.BackendSha256 == sample.BackendSha256 && parsed.Methods.SequenceEqual(sample.Methods),
            "notification manifest is versioned and strict");
        check(!NotificationAdapterManifestStore.TryParse(
                Encoding.UTF8.GetBytes(NotificationAdapterManifestStore.Serialize(sample with { Version = 2 })), out _),
            "notification manifest rejects unsupported version");
        check(!NotificationAdapterManifestStore.TryParse(
                Encoding.UTF8.GetBytes(NotificationAdapterManifestStore.Serialize(sample with { Methods = ["Notify"] })), out _),
            "notification manifest rejects unreviewed methods");
        var manifestText = Encoding.UTF8.GetString(manifestBytes);
        var duplicateProperty = manifestText.Replace(
            "\"version\": 1,", "\"version\": 1,\n  \"version\": 1,", StringComparison.Ordinal);
        check(!NotificationAdapterManifestStore.TryParse(Encoding.UTF8.GetBytes(duplicateProperty), out _),
            "notification manifest rejects duplicate JSON properties");
        var surrogateValue = manifestText.Replace(
            "\"status\": \"active\"", "\"status\": \"\\uD800\"", StringComparison.Ordinal);
        check(surrogateValue != manifestText && !NotificationAdapterManifestStore.TryParse(
                Encoding.UTF8.GetBytes(surrogateValue), out _),
            "notification manifest rejects escaped lone surrogate in a string value without throwing");
        var surrogateName = manifestText.Replace(
            "\"version\": 1,", "\"version\": 1,\n  \"\\uD800\": true,", StringComparison.Ordinal);
        check(surrogateName != manifestText && !NotificationAdapterManifestStore.TryParse(
                Encoding.UTF8.GetBytes(surrogateName), out _),
            "notification manifest rejects escaped lone surrogate in a property name without throwing");
        check(NotificationAdapterManifestStore.TryParse(
                Encoding.UTF8.GetBytes(NotificationAdapterManifestStore.Serialize(sample with { Status = "revoked" })), out var revoked) &&
              revoked?.Status == "revoked", "notification manifest revocation is represented explicitly");

        check(NotificationAdapter.TryParseServerInformation(
                "('Xfce Notify Daemon', 'Xfce', '0.9.7', '1.2')", out var information) &&
              information == new NotificationServerInformation("Xfce Notify Daemon", "Xfce", "0.9.7", "1.2"),
            "notification server information has a strict four-string shape");
        check(!NotificationAdapter.TryParseServerInformation("('Xfce Notify Daemon', 'Xfce', '0.9.7')", out _) &&
              !NotificationAdapter.TryParseServerInformation("('Xfce', 'Xfce', '0.9.7', '1.2'); Notify", out _),
            "notification server information rejects truncated and trailing output");
        check(NotificationAdapter.TryParseCapabilities("(['actions', 'body', 'x-vendor-feature'],)", out var capabilities) &&
              capabilities?.Capabilities.SequenceEqual(["actions", "body", "x-vendor-feature"]) == true,
            "notification capabilities accept specification and vendor capability names");
        check(NotificationAdapter.TryParseCapabilities(
                "(['body', 'x-canonical-private-icon-only'],)", out var xfceCapabilities) &&
              xfceCapabilities?.Capabilities.SequenceEqual(["body", "x-canonical-private-icon-only"]) == true,
            "notification capabilities accept the observed xfce4-notifyd extension");
        check(!NotificationAdapter.TryParseCapabilities("(['body', 'body'],)", out _) &&
              !NotificationAdapter.TryParseCapabilities("(['icon-multi', 'icon-static'],)", out _) &&
              !NotificationAdapter.TryParseCapabilities("(['future-capability'],)", out _) &&
              !NotificationAdapter.TryParseCapabilities("(['body'", out _),
            "notification capabilities reject duplicates, invalid names and malformed output");
        check(NotificationAdapter.TryParseOwner("(':1.42',)\n", out var owner) && owner == ":1.42" &&
              !NotificationAdapter.TryParseOwner("('org.freedesktop.Notifications',)", out _),
            "notification bus owner must be a D-Bus unique name");

        if (OperatingSystem.IsLinux())
        {
            var surrogateRoot = Path.Combine(root, "notification-surrogate");
            Directory.CreateDirectory(surrogateRoot);
            foreach (var (name, contents) in new[] { ("value", surrogateValue), ("property", surrogateName) })
            {
                var invalidManifestPath = Path.Combine(surrogateRoot, name + ".json");
                await File.WriteAllTextAsync(invalidManifestPath, contents, new UTF8Encoding(false));
                var invalidCode = false;
                try { _ = await NotificationAdapterManifestStore.ReadAsync(invalidManifestPath); }
                catch (NotificationAdapterException exception)
                {
                    invalidCode = exception.Code == "manifest_invalid";
                }
                check(invalidCode, "notification manifest read reports manifest_invalid for escaped lone surrogate " + name);
            }
            check(NotificationAdapter.TryParseLocalSessionAddress(
                    "unix:path=/tmp/dbus-test42,guid=0123456789abcdef0123456789abcdef", out var bus) &&
                  bus == "unix:path=/tmp/dbus-test42", "notification adapter accepts a local path session bus");
            check(!NotificationAdapter.TryParseLocalSessionAddress("tcp:host=127.0.0.1,port=1234", out _) &&
                  !NotificationAdapter.TryParseLocalSessionAddress("unix:abstract=notification", out _) &&
                  !NotificationAdapter.TryParseLocalSessionAddress("unix:path=/tmp/custom-bus", out _) &&
                  !NotificationAdapter.TryParseLocalSessionAddress("unix:path=/run/dbus/system_bus_socket", out _) &&
                  !NotificationAdapter.TryParseLocalSessionAddress("unix:path=/tmp/../bus", out _) &&
                  !NotificationAdapter.TryParseLocalSessionAddress("unix:path=/tmp/dbus;--method=Notify", out _),
                "notification adapter rejects remote, abstract and malformed bus routes");
        }

        var startInfo = NotificationAdapter.CreateStartInfo("unix:path=/tmp/dbus-fixture", ":1.42",
            NotificationAdapterManifestStore.ObjectPath, "org.freedesktop.Notifications.GetCapabilities", []);
        check(startInfo.FileName == "/usr/bin/gdbus" && !startInfo.UseShellExecute &&
              startInfo.ArgumentList.SequenceEqual(["call", "--address", "unix:path=/tmp/dbus-fixture", "--timeout", "2",
                  "--dest", ":1.42", "--object-path", "/org/freedesktop/Notifications", "--method",
                  "org.freedesktop.Notifications.GetCapabilities"]) &&
              startInfo.Environment.Keys.Order(StringComparer.Ordinal).SequenceEqual(
                  ["DBUS_SESSION_BUS_ADDRESS", "LC_ALL"], StringComparer.Ordinal),
            "notification gdbus invocation is fixed, argument-list based and environment isolated");

        using var output = new StringWriter();
        using var error = new StringWriter();
        check(await BridgeCommand.RunAsync(["notification", "Notify", "--confirm"], output, error) == 2 &&
              output.ToString().Length == 0 && error.ToString().Contains(OperatingSystem.IsLinux()
                  ? "notification_invalid_arguments" : "notification_unsupported_platform", StringComparison.Ordinal),
            "notification CLI rejects unapproved methods");
        check(await BridgeCommand.RunAsync(["notification", "get-capabilities", "/tmp/manifest"],
                  TextWriter.Null, TextWriter.Null) == 2 &&
              await BridgeCommand.RunAsync(["notification", "manifest", "pin", "/tmp/manifest"],
                  TextWriter.Null, TextWriter.Null) == 2,
            "notification CLI requires exact arguments and confirmation");
        check(await BridgeCommand.RunAsync(
                  ["notification", "get-capabilities", Path.Combine(root, "missing-manifest.json"), "--confirm"],
                  TextWriter.Null, TextWriter.Null) == (OperatingSystem.IsLinux() ? 1 : 2),
            "notification CLI fails closed when its manifest is missing or the platform is unsupported");
        check(await NotificationAdapter.FingerprintExecutableAsync("/usr/bin/missing-notification-gdbus") is null,
            "notification adapter fails closed on a missing backend runtime");

        if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/gdbus"))
        {
            var manifestPath = Path.Combine(root, "notification-pinned.json");
            output.GetStringBuilder().Clear();
            error.GetStringBuilder().Clear();
            var pinResult = await BridgeCommand.RunAsync(
                ["notification", "manifest", "pin", manifestPath, "--confirm"], output, error);
            var pinned = await NotificationAdapterManifestStore.ReadAsync(manifestPath);
            var currentHash = await NotificationAdapter.FingerprintExecutableAsync("/usr/bin/gdbus");
            check(pinResult == 0 && error.ToString().Length == 0 && pinned.Status == "active" &&
                  currentHash == pinned.BackendSha256 && output.ToString().Contains("\"version\": 1", StringComparison.Ordinal),
                "notification manifest pins the fixed local gdbus executable and emits JSON");
            check(await BridgeCommand.RunAsync(["notification", "manifest", "pin", manifestPath, "--confirm"],
                      TextWriter.Null, TextWriter.Null) == 1,
                "notification manifest pin does not overwrite an existing file");
            var repeatPath = Path.Combine(root, "notification-pinned-repeat.json");
            check(await BridgeCommand.RunAsync(
                      ["notification", "manifest", "pin", repeatPath, "--confirm"], TextWriter.Null, TextWriter.Null) == 0 &&
                  await File.ReadAllTextAsync(repeatPath) == await File.ReadAllTextAsync(manifestPath),
                "notification manifest output is repeatable for the same backend fingerprint");

            var skillPath = Path.Combine(root, "notification-SKILL.md");
            var previousBusAddress = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
            (int Code, string Output) generated;
            try
            {
                Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", "not-a-session-bus");
                generated = await GenerateNotificationSkillAsync(manifestPath);
            }
            finally
            {
                Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", previousBusAddress);
            }
            var repeated = await GenerateNotificationSkillAsync(manifestPath);
            check(generated.Code == 0 && repeated.Code == 0 && generated.Output == repeated.Output &&
                  generated.Output.StartsWith("---\nname: notification-xfce4-notifyd\n", StringComparison.Ordinal) &&
                  generated.Output.EndsWith('\n') && !generated.Output.Contains('\r') &&
                  generated.Output.Contains("get-server-information <absolute-reviewed-manifest-file> --confirm", StringComparison.Ordinal) &&
                  generated.Output.Contains("get-capabilities <absolute-reviewed-manifest-file> --confirm", StringComparison.Ordinal) &&
                  generated.Output.Contains("explicitly consents", StringComparison.Ordinal) &&
                  !generated.Output.Contains(manifestPath, StringComparison.Ordinal) &&
                  !generated.Output.Contains(pinned.BackendSha256, StringComparison.Ordinal),
                "notification Skill generation is deterministic portable UTF-8 LF and omits manifest path and backend pin");
            await File.WriteAllTextAsync(skillPath, generated.Output, new UTF8Encoding(false));
            previousBusAddress = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
            try
            {
                Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", "not-a-session-bus");
                check((await CheckNotificationSkillAsync(manifestPath, skillPath)).Code == 0,
                    "notification generation and drift check require no D-Bus session access");
            }
            finally
            {
                Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", previousBusAddress);
            }
            await File.AppendAllTextAsync(skillPath, "edited\n", new UTF8Encoding(false));
            check((await CheckNotificationSkillAsync(manifestPath, skillPath)).Code == 1,
                "notification drift check rejects edited output");
            await File.WriteAllTextAsync(skillPath, generated.Output, new UTF8Encoding(false));
            await File.WriteAllTextAsync(skillPath, new string('x', 65_537), new UTF8Encoding(false));
            check((await CheckNotificationSkillAsync(manifestPath, skillPath)).Code != 0,
                "notification drift check rejects an oversized Skill file");
            await File.WriteAllTextAsync(skillPath, generated.Output, new UTF8Encoding(false));
            var stalePath = Path.Combine(root, "notification-stale-pin.json");
            await File.WriteAllTextAsync(stalePath, NotificationAdapterManifestStore.Serialize(
                NotificationAdapterManifestStore.Create(new string('0', 64))));
            check((await GenerateNotificationSkillAsync(stalePath)).Code != 0,
                "notification Skill generation rejects a stale runtime fingerprint");
            var revokedSkillManifest = Path.Combine(root, "notification-revoked-skill.json");
            await File.WriteAllTextAsync(revokedSkillManifest, NotificationAdapterManifestStore.Serialize(
                NotificationAdapterManifestStore.Create(currentHash!, "revoked")));
            check((await GenerateNotificationSkillAsync(revokedSkillManifest)).Code != 0,
                "notification Skill generation rejects a revoked manifest");
            check((await GenerateNotificationSkillAsync(Path.Combine(root, "notification-absent.json"))).Code != 0,
                "notification Skill generation rejects a missing manifest");
            var malformedPath = Path.Combine(root, "notification-malformed.json");
            await File.WriteAllTextAsync(malformedPath, "{}");
            check((await GenerateNotificationSkillAsync(malformedPath)).Code != 0,
                "notification Skill generation rejects a malformed manifest");
            var oversizedPath = Path.Combine(root, "notification-oversized.json");
            await File.WriteAllTextAsync(oversizedPath, new string('x', NotificationAdapterManifestStore.MaximumBytes + 1));
            check((await GenerateNotificationSkillAsync(oversizedPath)).Code != 0,
                "notification Skill generation rejects an oversized manifest");
            if (!OperatingSystem.IsWindows())
            {
                var linkedPath = Path.Combine(root, "notification-linked.json");
                File.CreateSymbolicLink(linkedPath, manifestPath);
                check((await GenerateNotificationSkillAsync(linkedPath)).Code != 0 &&
                      (await CheckNotificationSkillAsync(manifestPath, linkedPath)).Code != 0,
                    "notification Skill generation and check reject symbolic links");
            }

            var wrongPinPath = Path.Combine(root, "notification-wrong-pin.json");
            await File.WriteAllTextAsync(wrongPinPath,
                NotificationAdapterManifestStore.Serialize(NotificationAdapterManifestStore.Create(new string('0', 64))));
            var oldAddress = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
            try
            {
                Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", "unix:path=/tmp/dbus-fixture");
                error.GetStringBuilder().Clear();
                check(await BridgeCommand.RunAsync(
                          ["notification", "get-capabilities", wrongPinPath, "--confirm"], TextWriter.Null, error) == 1 &&
                      error.ToString().Contains("notification_gdbus_pin_mismatch", StringComparison.Ordinal),
                    "notification call rejects a wrong executable fingerprint before launching gdbus");
            }
            finally
            {
                Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", oldAddress);
            }

            var revokePath = Path.Combine(root, "notification-revoke-command.json");
            await File.WriteAllTextAsync(revokePath,
                NotificationAdapterManifestStore.Serialize(NotificationAdapterManifestStore.Create(currentHash!)));
            error.GetStringBuilder().Clear();
            check(await BridgeCommand.RunAsync(
                      ["notification", "manifest", "revoke", revokePath, "--confirm"], TextWriter.Null, error) == 0 &&
                  (await NotificationAdapterManifestStore.ReadAsync(revokePath)).Status == "revoked",
                "notification CLI revokes an active manifest explicitly");
            error.GetStringBuilder().Clear();
            check(await BridgeCommand.RunAsync(
                      ["notification", "get-capabilities", revokePath, "--confirm"], TextWriter.Null, error) == 1 &&
                  error.ToString().Contains("notification_manifest_revoked", StringComparison.Ordinal),
                "notification adapter rejects a revoked manifest without contacting the bus");
        }
        else if (OperatingSystem.IsLinux())
        {
            Console.WriteLine("SKIP notification executable pin checks: /usr/bin/gdbus is not installed.");
        }

        await RunLiveFixtureAsync(check, root);
    }

    internal static async Task<int> RunLiveFixtureChildAsync(string fixtureRoot)
    {
        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("notification_fixture_unsupported_platform");
            return 1;
        }
        if (!NotificationAdapter.TryParseLocalSessionAddress(
                Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"), out _))
        {
            Console.Error.WriteLine("notification_fixture_invalid_session_bus");
            return 1;
        }

        var result = 1;
        try
        {
            var activation = await RunGdbusFixtureCallAsync(NotificationAdapterManifestStore.Service,
                NotificationAdapterManifestStore.ObjectPath,
                NotificationAdapterManifestStore.Interface + ".GetServerInformation", []);
            if (activation is null)
            {
                Console.Error.WriteLine("notification_fixture_activation_failed");
                return 1;
            }

            var manifestPath = Path.Combine(fixtureRoot, "real-notification-manifest.json");
            using var output = new StringWriter();
            using var error = new StringWriter();
            if (await BridgeCommand.RunAsync(
                    ["notification", "manifest", "pin", manifestPath, "--confirm"], output, error) != 0)
            {
                Console.Error.WriteLine("notification_fixture_manifest_pin_failed");
                return 1;
            }
            output.GetStringBuilder().Clear();
            if (await BridgeCommand.RunAsync(
                    ["notification", "get-server-information", manifestPath, "--confirm"], output, error) != 0 ||
                !TryCheckInformation(output.ToString()))
            {
                Console.Error.WriteLine("notification_fixture_server_information_failed:" + SafeErrorCode(error));
                return 1;
            }
            output.GetStringBuilder().Clear();
            result = await BridgeCommand.RunAsync(
                ["notification", "get-capabilities", manifestPath, "--confirm"], output, error) == 0 &&
                TryCheckCapabilities(output.ToString()) ? 0 : 1;
            if (result != 0)
                Console.Error.WriteLine("notification_fixture_capabilities_failed:" + SafeErrorCode(error));

            if (result != 0) return result;
            var skillPath = Path.Combine(fixtureRoot, "notification-SKILL.md");
            output.GetStringBuilder().Clear();
            if (await BridgeCommand.RunAsync(["generate", "skill", "notification", manifestPath], output, error) != 0)
                return FixtureFail("notification_fixture_skill_generation_failed");
            var skill = output.ToString();
            await File.WriteAllTextAsync(skillPath, skill, new UTF8Encoding(false));
            if (!skill.Contains("anything notification get-server-information <absolute-reviewed-manifest-file> --confirm", StringComparison.Ordinal) ||
                !skill.Contains("anything notification get-capabilities <absolute-reviewed-manifest-file> --confirm", StringComparison.Ordinal) ||
                await BridgeCommand.RunAsync(["generate", "skill", "check-notification", manifestPath, skillPath],
                    TextWriter.Null, error) != 0)
                return FixtureFail("notification_fixture_skill_contract_failed");
            output.GetStringBuilder().Clear();
            if (await BridgeCommand.RunAsync(["notification", "get-server-information", manifestPath, "--confirm"], output, error) != 0 ||
                !TryCheckInformation(output.ToString()))
                return FixtureFail("notification_fixture_skill_information_failed");
            output.GetStringBuilder().Clear();
            if (await BridgeCommand.RunAsync(["notification", "get-capabilities", manifestPath, "--confirm"], output, error) != 0 ||
                !TryCheckCapabilities(output.ToString()))
                return FixtureFail("notification_fixture_skill_capabilities_failed");
            if (await BridgeCommand.RunAsync(["notification", "manifest", "revoke", manifestPath, "--confirm"],
                    TextWriter.Null, error) != 0 ||
                await BridgeCommand.RunAsync(["generate", "skill", "notification", manifestPath],
                    TextWriter.Null, error) == 0 ||
                await BridgeCommand.RunAsync(["generate", "skill", "check-notification", manifestPath, skillPath],
                    TextWriter.Null, error) == 0)
                return FixtureFail("notification_fixture_skill_revoke_failed");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                                          ArgumentException or InvalidOperationException or NotSupportedException or
                                          System.Security.SecurityException)
        {
            result = 1;
        }
        return result;

        int FixtureFail(string stage)
        {
            Console.Error.WriteLine(stage);
            return 1;
        }
    }

    private static async Task<(int Code, string Output)> GenerateNotificationSkillAsync(string manifestPath)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await BridgeCommand.RunAsync(["generate", "skill", "notification", manifestPath],
            TextReader.Null, false, output, error);
        return (code, output.ToString());
    }

    private static async Task<(int Code, string Output)> CheckNotificationSkillAsync(string manifestPath, string skillPath)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await BridgeCommand.RunAsync(["generate", "skill", "check-notification", manifestPath, skillPath],
            TextReader.Null, false, output, error);
        return (code, output.ToString());
    }

    private static async Task RunLiveFixtureAsync(Action<bool, string> check, string root)
    {
        if (!OperatingSystem.IsLinux())
        {
            Console.WriteLine("SKIP notification live fixture: Linux is required.");
            return;
        }

        var missing = new List<string>();
        if (!File.Exists("/usr/bin/gdbus")) missing.Add("/usr/bin/gdbus");
        if (FindExecutable("dbus-run-session") is null) missing.Add("dbus-run-session");
        if (FindExecutable("xvfb-run") is null) missing.Add("xvfb-run");
        if (!File.Exists("/usr/share/dbus-1/services/org.xfce.xfce4-notifyd.Notifications.service"))
            missing.Add("xfce4-notifyd 0.9.7-2 D-Bus activation service");
        if (missing.Count != 0)
        {
            Console.WriteLine("SKIP notification live fixture: missing " + string.Join(", ", missing) + ".");
            return;
        }

        var fixtureRoot = Path.Combine(root, "notification-live-fixture");
        var home = Path.Combine(fixtureRoot, "home");
        var runtime = Path.Combine(fixtureRoot, "runtime");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(runtime);
        Directory.CreateDirectory(Path.Combine(fixtureRoot, "config"));
        Directory.CreateDirectory(Path.Combine(fixtureRoot, "cache"));
        Directory.CreateDirectory(Path.Combine(fixtureRoot, "data"));
        File.SetUnixFileMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var dotnet = Environment.ProcessPath;
        if (dotnet is null)
        {
            check(false, "notification live fixture can locate the .NET host");
            return;
        }
        var runtimeHost = Path.GetFileNameWithoutExtension(dotnet).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? dotnet : FindExecutable("dotnet");
        var runtimeHostTarget = runtimeHost is null ? null :
            new FileInfo(runtimeHost).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? runtimeHost;
        var runtimeRoot = runtimeHostTarget is null ? null : Path.GetDirectoryName(runtimeHostTarget);
        if (runtimeRoot is null)
        {
            check(false, "notification live fixture can locate the .NET runtime root");
            return;
        }
        var startInfo = new ProcessStartInfo
        {
            FileName = FindExecutable("xvfb-run")!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        var childArguments = new List<string> { "-a", FindExecutable("dbus-run-session")!, "--", dotnet };
        if (Path.GetFileNameWithoutExtension(dotnet).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            childArguments.Add(Assembly.GetExecutingAssembly().Location);
        childArguments.Add("--notification-fixture-child");
        childArguments.Add(fixtureRoot);
        foreach (var argument in childArguments)
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment.Clear();
        startInfo.Environment["PATH"] = "/usr/bin:/bin";
        startInfo.Environment["HOME"] = home;
        startInfo.Environment["XDG_RUNTIME_DIR"] = runtime;
        startInfo.Environment["XDG_CONFIG_HOME"] = Path.Combine(fixtureRoot, "config");
        startInfo.Environment["XDG_CACHE_HOME"] = Path.Combine(fixtureRoot, "cache");
        startInfo.Environment["XDG_DATA_HOME"] = Path.Combine(fixtureRoot, "data");
        startInfo.Environment["XDG_CURRENT_DESKTOP"] = "XFCE";
        startInfo.Environment["LC_ALL"] = "C";
        startInfo.Environment["DOTNET_ROOT"] = runtimeRoot;
        startInfo.Environment["DOTNET_CLI_HOME"] = home;
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                check(false, "real xfce4-notifyd fixture starts under private D-Bus and Xvfb");
                return;
            }
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(stdout, stderr);
            var fixtureStage = stderr.Result.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => line.StartsWith("notification_fixture_", StringComparison.Ordinal) &&
                                        line.Length <= 128 && line.All(character =>
                                            char.IsAsciiLetterOrDigit(character) || character is '_' or ':'));
            check(process.ExitCode == 0,
                "real xfce4-notifyd returns server information and capabilities on an isolated session bus" +
                (fixtureStage is null ? " (fixture exit " + process.ExitCode + ")" : " (" + fixtureStage + ")"));
        }
        catch (OperationCanceledException)
        {
            ProcessTreeStopper.TryKill(process);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await process.WaitForExitAsync(cleanup.Token); }
            catch (OperationCanceledException) { }
            check(false, "real xfce4-notifyd fixture completes within its 60-second bound");
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
                                          IOException or UnauthorizedAccessException)
        {
            ProcessTreeStopper.TryKill(process);
            check(false, "real xfce4-notifyd fixture starts and exits cleanly");
        }
    }

    private static async Task<string?> RunGdbusFixtureCallAsync(
        string destination, string objectPath, string method, string[] methodArguments)
    {
        var address = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        if (!NotificationAdapter.TryParseLocalSessionAddress(address, out var localAddress))
            return null;
        var startInfo = new ProcessStartInfo
        {
            FileName = "/usr/bin/gdbus",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var arguments = new[] { "call", "--address", localAddress, "--timeout", "5", "--dest", destination,
            "--object-path", objectPath, "--method", method }.Concat(methodArguments);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment.Clear();
        startInfo.Environment["DBUS_SESSION_BUS_ADDRESS"] = localAddress;
        startInfo.Environment["LC_ALL"] = "C";
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            return null;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(output, error);
            var captured = output.Result;
            return process.ExitCode == 0 && captured.Length <= NotificationAdapter.MaximumStandardOutputCharacters &&
                   error.Result.Length <= NotificationAdapter.MaximumStandardErrorCharacters ? captured : null;
        }
        catch (OperationCanceledException)
        {
            ProcessTreeStopper.TryKill(process);
            return null;
        }
    }

    private static bool TryCheckInformation(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.GetProperty("name").GetString() == "Xfce Notify Daemon" &&
                   root.GetProperty("vendor").GetString() == "Xfce" &&
                   root.GetProperty("version").GetString() == "0.9.7" &&
                   root.GetProperty("specificationVersion").GetString() == "1.2";
        }
        catch (JsonException) { return false; }
    }

    private static bool TryCheckCapabilities(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var capabilities = document.RootElement.GetProperty("capabilities");
            return capabilities.ValueKind == JsonValueKind.Array && capabilities.GetArrayLength() > 0 &&
                   capabilities.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String);
        }
        catch (JsonException) { return false; }
    }

    private static string SafeErrorCode(StringWriter error)
    {
        var value = error.ToString().Trim();
        return value.Length is > 0 and <= 80 && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character == '_') ? value : "notification_unknown_error";
    }

    private static string? FindExecutable(string name)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var path = Path.Combine(directory, name);
            if (File.Exists(path))
                return path;
        }
        return null;
    }

}
