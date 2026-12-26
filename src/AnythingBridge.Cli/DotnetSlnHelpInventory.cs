using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AnythingBridge;

internal enum DotnetSlnHelpInventoryError
{
    None,
    MalformedCapture,
    UnsupportedCapture,
    AmbiguousSyntax
}

internal sealed record DotnetSlnHelpCommand(
    string Name,
    string Syntax,
    bool Discovered,
    bool Authorized);

/// <summary>A version-specific passive projection of captured dotnet sln help.</summary>
internal sealed record DotnetSlnHelpInventory(
    int SchemaVersion,
    string Authority,
    bool Authorization,
    string ObservedSdkVersion,
    string EffectiveSdkVersion,
    string VersionCapturedAtUtc,
    string HelpCapturedAtUtc,
    string Locale,
    string VersionCommand,
    string SourceCommand,
    string SourceUrl,
    string Usage,
    bool NeedsReview,
    IReadOnlyList<string> ReviewReasons,
    IReadOnlyList<DotnetSlnHelpCommand> Commands,
    IReadOnlyList<string> AuthorizedCommands)
{
    internal const string InventoryOnlyAuthority = "inventory-only";
    internal const string CapturedSdkVersion = "10.0.201";
    internal const string SourceUrlValue =
        "https://github.com/dotnet/sdk/blob/v10.0.201/src/Cli/dotnet/Commands/Solution/SolutionCommandDefinition.cs";

    private const int MaximumCaptureCharacters = 4096;
    private const string CapturedLocale = "en-US";
    private const string CapturedVersionCommand = "dotnet --version";
    private const string CapturedHelpCommand = "dotnet sln --help";
    private const string CapturedDescription = ".NET modify solution file command";
    private const string CapturedUsage = "dotnet solution [<SLN_FILE>] [command] [options]";
    private const string RedactedDefaultDirectory = "<redacted-current-directory>";
    private static readonly Regex SdkVersionText = new(
        @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly string[] ExpectedCommandSyntax =
    [
        "add <PROJECT_PATH>",
        "list",
        "remove <PROJECT_PATH>",
        "migrate"
    ];

    private static readonly string[] ReviewReasonsForCurrentCapture =
    [
        "help_usage_uses_canonical_solution_name_for_sln_alias",
        "root_help_does_not_expand_subcommand_options_or_argument_types"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    /// <summary>Projects only the reviewed 10.0.201 capture; effective version is caller-supplied data.</summary>
    internal static bool TryCreate(
        string? captureJson,
        string? effectiveSdkVersion,
        out DotnetSlnHelpInventory? inventory,
        out DotnetSlnHelpInventoryError error)
    {
        inventory = null;
        error = DotnetSlnHelpInventoryError.None;
        if (string.IsNullOrEmpty(captureJson) || captureJson.Length > MaximumCaptureCharacters ||
            string.IsNullOrWhiteSpace(effectiveSdkVersion) || effectiveSdkVersion.Length > 64 ||
            !SdkVersionText.IsMatch(effectiveSdkVersion))
        {
            error = DotnetSlnHelpInventoryError.MalformedCapture;
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(captureJson, new JsonDocumentOptions { MaxDepth = 5 });
            var root = document.RootElement;
            if (!HasExactKeys(root,
                    "snapshotVersion", "observedSdkVersion", "locale", "versionCommand",
                    "versionCapturedAtUtc", "versionExitCode", "versionStderr", "helpCommand",
                    "helpCapturedAtUtc", "helpExitCode", "helpStderr", "description", "usage",
                    "solutionArgument", "options", "commands"))
            {
                error = DotnetSlnHelpInventoryError.MalformedCapture;
                return false;
            }

            var snapshotVersionElement = root.GetProperty("snapshotVersion");
            if (snapshotVersionElement.ValueKind != JsonValueKind.Number)
            {
                error = DotnetSlnHelpInventoryError.MalformedCapture;
                return false;
            }

            if (!snapshotVersionElement.TryGetInt32(out var snapshotVersion) || snapshotVersion != 1 ||
                ReadString(root.GetProperty("observedSdkVersion")) != CapturedSdkVersion ||
                ReadString(root.GetProperty("locale")) != CapturedLocale ||
                ReadString(root.GetProperty("versionCommand")) != CapturedVersionCommand ||
                ReadString(root.GetProperty("helpCommand")) != CapturedHelpCommand ||
                !TryReadTimestamp(root.GetProperty("versionCapturedAtUtc")) ||
                !TryReadTimestamp(root.GetProperty("helpCapturedAtUtc")) ||
                !IsSuccessfulCommand(root.GetProperty("versionExitCode"), root.GetProperty("versionStderr")) ||
                !IsSuccessfulCommand(root.GetProperty("helpExitCode"), root.GetProperty("helpStderr")) ||
                ReadString(root.GetProperty("description")) != CapturedDescription)
            {
                error = DotnetSlnHelpInventoryError.UnsupportedCapture;
                return false;
            }

            if (ReadString(root.GetProperty("usage")) != CapturedUsage ||
                !HasExpectedSolutionArgument(root.GetProperty("solutionArgument")) ||
                !HasExpectedOptions(root.GetProperty("options")) ||
                !TryReadCommands(root.GetProperty("commands"), out var commands))
            {
                error = DotnetSlnHelpInventoryError.AmbiguousSyntax;
                return false;
            }

            var reasons = ReviewReasonsForCurrentCapture.ToList();
            if (!string.Equals(effectiveSdkVersion, CapturedSdkVersion, StringComparison.Ordinal))
                reasons.Add("effective_sdk_version_differs_from_capture");

            inventory = new DotnetSlnHelpInventory(
                1,
                InventoryOnlyAuthority,
                false,
                CapturedSdkVersion,
                effectiveSdkVersion,
                ReadString(root.GetProperty("versionCapturedAtUtc"))!,
                ReadString(root.GetProperty("helpCapturedAtUtc"))!,
                CapturedLocale,
                CapturedVersionCommand,
                CapturedHelpCommand,
                SourceUrlValue,
                CapturedUsage,
                reasons.Count > 0,
                Array.AsReadOnly(reasons.ToArray()),
                Array.AsReadOnly(commands.ToArray()),
                Array.AsReadOnly(Array.Empty<string>()));
            return true;
        }
        catch (JsonException)
        {
            error = DotnetSlnHelpInventoryError.MalformedCapture;
            return false;
        }
    }

    internal string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    private static bool TryReadCommands(JsonElement element, out List<DotnetSlnHelpCommand> commands)
    {
        commands = [];
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != ExpectedCommandSyntax.Length)
            return false;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in element.EnumerateArray())
        {
            var syntax = ReadString(item);
            if (syntax is null || !seen.Add(syntax))
                return false;

            var index = Array.IndexOf(ExpectedCommandSyntax, syntax);
            if (index < 0)
                return false;
            var separator = syntax.IndexOf(' ');
            var name = separator < 0 ? syntax : syntax[..separator];
            commands.Add(new(name, syntax, Discovered: true, Authorized: false));
        }

        return commands.Select(command => command.Syntax)
            .SequenceEqual(ExpectedCommandSyntax, StringComparer.Ordinal);
    }

    private static bool HasExpectedSolutionArgument(JsonElement element) =>
        HasExactKeys(element, "token", "optional", "default") &&
        ReadString(element.GetProperty("token")) == "<SLN_FILE>" &&
        element.GetProperty("optional").ValueKind == JsonValueKind.True &&
        ReadString(element.GetProperty("default")) == RedactedDefaultDirectory;

    private static bool HasExpectedOptions(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array &&
        element.GetArrayLength() == 1 &&
        ReadString(element[0]) == "-?, -h, --help";

    private static bool IsSuccessfulCommand(JsonElement exitCode, JsonElement stderr) =>
        exitCode.ValueKind == JsonValueKind.Number &&
        exitCode.TryGetInt32(out var value) && value == 0 &&
        ReadString(stderr) == string.Empty;

    private static bool TryReadTimestamp(JsonElement element)
    {
        if (ReadString(element) is not { } value ||
            !(value.EndsWith("Z", StringComparison.Ordinal) ||
              value.EndsWith("+00:00", StringComparison.Ordinal)))
            return false;

        return DateTimeOffset.TryParse(
                   value,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.RoundtripKind,
                   out var timestamp) &&
               timestamp.Offset == TimeSpan.Zero;
    }

    private static string? ReadString(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            return element.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool HasExactKeys(JsonElement element, params string[] keys)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        var remaining = new HashSet<string>(keys, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            string name;
            try
            {
                name = property.Name;
            }
            catch (InvalidOperationException)
            {
                return false;
            }

            if (!remaining.Remove(name))
                return false;
        }
        return remaining.Count == 0;
    }
}
