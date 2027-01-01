using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class DockerAzureCommandClassifierTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        foreach (var (family, command) in new[]
        {
            ("docker", "version"), ("docker", "info"), ("docker", "ps"), ("docker", "images"),
            ("az", "version"), ("az", "account show"), ("az", "group list"), ("az", "vm list")
        })
        {
            var tokens = command.Split(' ');
            var output = new StringWriter();
            var result = await DockerAzureCommandClassifier.RunAsync(
                ["command-schema", "classify", family, .. tokens], output, TextWriter.Null);
            check(result == 0 && output.ToString().Contains("\"accepted\": true", StringComparison.Ordinal) &&
                  output.ToString().Contains("never grants or dispatches", StringComparison.Ordinal),
                $"allowlisted {family} command shape is classification only");
        }

        foreach (var (family, tokens) in new[]
        {
            ("docker", new[] { "ps", "--all" }), ("docker", new[] { "run", "--privileged", "image" }),
            ("docker", new[] { "run", "-v", "/:/host", "image" }), ("docker", new[] { "rm", "--force", "x" }),
            ("docker", new[] { "login", "--password", "secret" }), ("docker", new[] { "PS" }),
            ("az", new[] { "group", "list", "--subscription", "account-secret" }),
            ("az", new[] { "vm", "delete", "--yes" }), ("az", new[] { "login", "--username", "user" }),
            ("az", new[] { "account", "show", "--output", "json" }), ("az", new[] { "GROUP", "list" }),
            ("az", new[] { "account show" }), ("az", new[] { "group list" }),
            ("az", new[] { "vm list" }), ("docker", new[] { " ps" }),
            ("docker", new[] { "ps", "" })
        })
        {
            var output = new StringWriter();
            var result = await DockerAzureCommandClassifier.RunAsync(
                ["command-schema", "classify", family, .. tokens], output, TextWriter.Null);
            check(result == 2 && output.ToString().Contains("unsupported_fail_closed", StringComparison.Ordinal) &&
                  !output.ToString().Contains("secret", StringComparison.OrdinalIgnoreCase) &&
                  !output.ToString().Contains("account-secret", StringComparison.Ordinal),
                $"unsupported {family} input fails closed without echoing details");
        }

        foreach (var (family, tokens, expected) in new[]
        {
            ("docker", new[] { "run" }, "write"),
            ("docker", new[] { "run", "--privileged" }, "privileged"),
            ("docker", new[] { "system", "prune" }, "destructive"),
            ("docker", new[] { "login" }, "credential_sensitive"),
            ("az", new[] { "group", "create" }, "write"),
            ("az", new[] { "group", "delete" }, "destructive"),
            ("az", new[] { "account", "set" }, "write"),
            ("az", new[] { "account", "get-access-token" }, "credential_sensitive")
        })
        {
            var output = new StringWriter();
            var result = await BridgeCommand.RunAsync(["command-schema", "classify", family, .. tokens], output, TextWriter.Null);
            using var json = System.Text.Json.JsonDocument.Parse(output.ToString());
            check(result == 2 && json.RootElement.GetProperty("classification").GetString() == expected &&
                  !json.RootElement.GetProperty("accepted").GetBoolean() &&
                  !json.RootElement.GetProperty("grantsExecution").GetBoolean(),
                $"recognized {family} {expected} shape is explicitly denied at CLI boundary");
        }

        var malformed = await DockerAzureCommandClassifier.RunAsync(
            ["command-schema", "classify", "docker"], TextWriter.Null, TextWriter.Null);
        var wrongFamily = await DockerAzureCommandClassifier.RunAsync(
            ["command-schema", "classify", "podman", "ps"], TextWriter.Null, TextWriter.Null);
        check(malformed == 2 && wrongFamily == 2, "invalid classifier route is rejected");
    }
}
