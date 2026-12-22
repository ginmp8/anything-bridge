using System.Text.Json;
using AnythingBridge;

internal static class DotnetSlnHelpInventoryTests
{
    private const string CaptureJson = """
        {
          "snapshotVersion": 1,
          "observedSdkVersion": "10.0.201",
          "locale": "en-US",
          "versionCommand": "dotnet --version",
          "versionCapturedAtUtc": "2026-12-21T17:26:35.4103718+00:00",
          "versionExitCode": 0,
          "versionStderr": "",
          "helpCommand": "dotnet sln --help",
          "helpCapturedAtUtc": "2026-12-21T17:26:35.6137449+00:00",
          "helpExitCode": 0,
          "helpStderr": "",
          "description": ".NET modify solution file command",
          "usage": "dotnet solution [<SLN_FILE>] [command] [options]",
          "solutionArgument": {
            "token": "<SLN_FILE>",
            "optional": true,
            "default": "<redacted-current-directory>"
          },
          "options": [
            "-?, -h, --help"
          ],
          "commands": [
            "add <PROJECT_PATH>",
            "list",
            "remove <PROJECT_PATH>",
            "migrate"
          ]
        }
        """;

    internal static void Run(Action<bool, string> check)
    {
        check(DotnetSlnHelpInventory.TryCreate(
                CaptureJson,
                "10.0.201",
                out var current,
                out var currentError) &&
              currentError == DotnetSlnHelpInventoryError.None &&
              current is { ObservedSdkVersion: "10.0.201", EffectiveSdkVersion: "10.0.201" } &&
              current.VersionCapturedAtUtc == "2026-12-21T17:26:35.4103718+00:00" &&
              current.HelpCapturedAtUtc == "2026-12-21T17:26:35.6137449+00:00" &&
              current.Locale == "en-US" &&
              current.VersionCommand == "dotnet --version" &&
              current.SourceCommand == "dotnet sln --help" &&
              current.SourceUrl == "https://github.com/dotnet/sdk/blob/v10.0.201/src/Cli/dotnet/Commands/Solution/SolutionCommandDefinition.cs" &&
              current.Usage == "dotnet solution [<SLN_FILE>] [command] [options]" &&
              current.Commands.Select(command => command.Syntax)
                  .SequenceEqual(["add <PROJECT_PATH>", "list", "remove <PROJECT_PATH>", "migrate"]),
            "genuine .NET solution help snapshot projects the observed version and command syntax");

        check(current is { Authority: DotnetSlnHelpInventory.InventoryOnlyAuthority, Authorization: false,
                  NeedsReview: true } &&
              current.AuthorizedCommands.Count == 0 &&
              current.Commands.All(command => command.Discovered && !command.Authorized) &&
              current.ReviewReasons.Contains("help_usage_uses_canonical_solution_name_for_sln_alias") &&
              current.ReviewReasons.Contains("root_help_does_not_expand_subcommand_options_or_argument_types"),
            "projection distinguishes discovered commands from all unauthorized review-only syntax");

        using (var projected = JsonDocument.Parse(current!.ToJson()))
        {
            var root = projected.RootElement;
            check(root.GetProperty("authorization").ValueKind == JsonValueKind.False &&
                  root.GetProperty("authorizedCommands").GetArrayLength() == 0 &&
                  !root.TryGetProperty("executable", out _) && !root.TryGetProperty("argv", out _),
                "serialized inventory contains no authority, executable, or argv mapping");
        }

        var ambiguousCapture = CaptureJson.Replace(
            "remove <PROJECT_PATH>", "remove <PROJECT_PATH> [options]", StringComparison.Ordinal);
        check(!DotnetSlnHelpInventory.TryCreate(
                ambiguousCapture,
                "10.0.201",
                out var ambiguous,
                out var ambiguousError) &&
              ambiguous is null && ambiguousError == DotnetSlnHelpInventoryError.AmbiguousSyntax,
            "ambiguous command syntax fails closed");

        check(DotnetSlnHelpInventory.TryCreate(
                CaptureJson,
                "10.0.202",
                out var stale,
                out var staleError) &&
              staleError == DotnetSlnHelpInventoryError.None &&
              stale is { ObservedSdkVersion: "10.0.201", EffectiveSdkVersion: "10.0.202", NeedsReview: true } &&
              stale.ReviewReasons.Contains("effective_sdk_version_differs_from_capture"),
            "stale effective SDK version preserves capture version and requires review");

        check(!DotnetSlnHelpInventory.TryCreate(
                "not JSON",
                "10.0.201",
                out var malformed,
                out var malformedError) &&
              malformed is null && malformedError == DotnetSlnHelpInventoryError.MalformedCapture,
            "malformed capture is rejected without authority");

        var invalidEncodedCapture = CaptureJson.Replace(
            "\"description\": \".NET modify solution file command\"",
            "\"description\": \"\\uD800\"",
            StringComparison.Ordinal);
        check(!DotnetSlnHelpInventory.TryCreate(
                invalidEncodedCapture,
                "10.0.201",
                out var invalidEncoded,
                out var invalidEncodedError) &&
              invalidEncoded is null && invalidEncodedError == DotnetSlnHelpInventoryError.UnsupportedCapture,
            "invalid decoded capture string fails closed without echoing its contents");

        var duplicateKeyCapture = CaptureJson.Replace(
            "\"locale\": \"en-US\",",
            "\"locale\": \"en-US\",\n  \"locale\": \"en-US\",",
            StringComparison.Ordinal);
        check(!DotnetSlnHelpInventory.TryCreate(
                duplicateKeyCapture,
                "10.0.201",
                out _,
                out var duplicateKeyError) &&
              duplicateKeyError == DotnetSlnHelpInventoryError.MalformedCapture,
            "duplicate capture metadata key is rejected");

        var unsupportedVersionCapture = CaptureJson.Replace(
            "\"observedSdkVersion\": \"10.0.201\"",
            "\"observedSdkVersion\": \"10.0.202\"",
            StringComparison.Ordinal);
        check(!DotnetSlnHelpInventory.TryCreate(
                unsupportedVersionCapture,
                "10.0.202",
                out _,
                out var unsupportedVersionError) &&
              unsupportedVersionError == DotnetSlnHelpInventoryError.UnsupportedCapture,
            "unreviewed observed SDK version is rejected");

        foreach (var snapshotVersionToken in new[] { "\"1\"", "null", "true" })
        {
            var wrongVersionTypeCapture = CaptureJson.Replace(
                "\"snapshotVersion\": 1",
                "\"snapshotVersion\": " + snapshotVersionToken,
                StringComparison.Ordinal);
            check(!DotnetSlnHelpInventory.TryCreate(
                    wrongVersionTypeCapture,
                    "10.0.201",
                    out var wrongVersionType,
                    out var wrongVersionTypeError) &&
                  wrongVersionType is null && wrongVersionTypeError == DotnetSlnHelpInventoryError.MalformedCapture,
                "non-numeric snapshot version is rejected without throwing");
        }

        foreach (var invalidEffectiveVersion in new[]
                 {
                     "C:\\temp\\10.0.202",
                     "../10.0.202",
                     "10.0.202\n",
                     "10.0.202-",
                     "10.0.202-a..b"
                 })
        {
            check(!DotnetSlnHelpInventory.TryCreate(
                    CaptureJson,
                    invalidEffectiveVersion,
                    out var invalidEffective,
                    out var invalidEffectiveError) &&
                  invalidEffective is null && invalidEffectiveError == DotnetSlnHelpInventoryError.MalformedCapture,
                "invalid effective SDK version text is rejected without echoing it");
        }

        var nonUtcCapture = CaptureJson.Replace("+00:00", "-03:00", StringComparison.Ordinal);
        check(!DotnetSlnHelpInventory.TryCreate(
                nonUtcCapture,
                "10.0.201",
                out var nonUtc,
                out var nonUtcError) &&
              nonUtc is null && nonUtcError == DotnetSlnHelpInventoryError.UnsupportedCapture,
            "non-UTC capture timestamps are rejected");

        var timezoneLessCapture = CaptureJson.Replace("+00:00", string.Empty, StringComparison.Ordinal);
        check(!DotnetSlnHelpInventory.TryCreate(
                timezoneLessCapture,
                "10.0.201",
                out var timezoneLess,
                out var timezoneLessError) &&
              timezoneLess is null && timezoneLessError == DotnetSlnHelpInventoryError.UnsupportedCapture,
            "timestamps without explicit UTC offsets are rejected");
    }
}
