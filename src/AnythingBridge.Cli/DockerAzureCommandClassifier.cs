using System.Text.Json;

namespace AnythingBridge;

internal static class DockerAzureCommandClassifier
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length < 3 || args[0] != "command-schema" || args[1] != "classify" ||
            args[2] is not ("docker" or "az"))
        {
            await error.WriteLineAsync("Usage: anything command-schema classify <docker|az> <command-shape...>");
            return 2;
        }

        var family = args[2];
        // Match argv elements, not joined text: an ambiguous single token must never
        // become a recognized two-token command. Classification is not authorization.
        (string Classification, bool Accepted, string Resource, string Access, string Identity, string Effects) known =
            (family, args[3..]) switch
        {
            ("docker", ["--version"]) => ("read_only", true, "Docker client version", "local CLI installation", "none", "no_intended_mutation"),
            ("docker", ["version"]) => ("read_only", true, "Docker client and server version metadata", "Docker daemon read access", "verified daemon/context", "no_intended_mutation"),
            ("docker", ["info"]) => ("read_only", true, "Docker daemon configuration and inventory metadata", "Docker daemon read access", "verified daemon/context", "no_intended_mutation"),
            ("docker", ["ps"]) => ("read_only", true, "running container metadata", "Docker daemon read access", "verified daemon/context", "no_intended_mutation"),
            ("docker", ["images"]) => ("read_only", true, "local image metadata", "Docker daemon read access", "verified daemon/context", "no_intended_mutation"),
            ("az", ["version"]) => ("read_only", true, "Azure CLI version metadata", "local CLI installation", "none", "no_intended_mutation"),
            ("az", ["account", "show"]) => ("read_only_identity", true, "current Azure account metadata; output may contain identity details", "existing Azure CLI sign-in", "verified account and subscription", "no_intended_mutation"),
            ("az", ["group", "list"]) => ("read_only_cloud", true, "resource group metadata", "existing Azure CLI sign-in and subscription read access", "verified account and subscription", "no_intended_mutation"),
            ("az", ["vm", "list"]) => ("read_only_cloud", true, "virtual machine metadata", "existing Azure CLI sign-in and subscription read access", "verified account and subscription", "no_intended_mutation"),
            ("docker", ["run"]) => ("write", false, "container lifecycle", "not supported", "none", "possible_mutation"),
            ("docker", ["run", "--privileged"]) => ("privileged", false, "host and container privilege boundary", "not supported", "none", "privileged"),
            ("docker", ["system", "prune"]) or ("docker", ["volume", "rm"]) => ("destructive", false, "daemon-managed resources", "not supported", "none", "destructive"),
            ("docker", ["login"]) => ("credential_sensitive", false, "authentication and credential storage", "not supported", "none", "credential_sensitive"),
            ("az", ["group", "create"]) or ("az", ["account", "set"]) => ("write", false, "cloud or account configuration", "not supported", "none", "possible_mutation"),
            ("az", ["group", "delete"]) or ("az", ["vm", "delete"]) => ("destructive", false, "cloud resources", "not supported", "none", "destructive"),
            ("az", ["login"]) or ("az", ["account", "get-access-token"]) => ("credential_sensitive", false, "authentication and credentials", "not supported", "none", "credential_sensitive"),
            _ => ("unsupported_fail_closed", false, "none; command shape is outside the fixed catalog", "none; no command may be executed from this result", "none", "not_assessed")
        };

        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            family,
            classification = known.Classification,
            accepted = known.Accepted,
            sideEffects = known.Effects,
            runtimeEffectsVerified = false,
            resourceRequirements = known.Resource,
            accessRequirements = known.Access,
            identityRequirements = known.Identity,
            grantsExecution = false,
            grants = "none; classification never grants or dispatches execution"
        }, JsonOptions));
        return known.Accepted ? 0 : 2;
    }
}

