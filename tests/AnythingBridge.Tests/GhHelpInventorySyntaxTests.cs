using AnythingBridge;

internal static class GhHelpInventorySyntaxTests
{
    internal static void Run(Action<bool, string> check)
    {
        const string help = """
            USAGE
              gh repo <command> [flags]

            AVAILABLE COMMANDS
              view: View a repository

            FLAGS
              -b, --branch string  Select a branch

            INHERITED FLAGS
              -B, --browser  Open the browser
            """;
        var valid = GhHelpInventory.Parse("repo", help);
        check(!valid.NeedsReview && valid.Commands.Single().Name == "view" &&
              valid.Flags.Count == 2 && valid.Flags.Last().Inherited,
            "short flag names are case-sensitive across sections");
        var conflict = GhHelpInventory.Parse("repo", help.Replace("-B,", "-b,"));
        check(conflict.NeedsReview && conflict.Flags.Count == 2,
            "ambiguous short names retain both long flags for review");
        foreach (var marker in new[] { "[flags]", "<command>", "<subcommand>" })
            check(GhHelpInventory.Parse("repo", $"USAGE\n  gh repo {marker} {marker}").NeedsReview,
                $"repeated {marker} requires review");

        var unknown = GhHelpInventory.Parse("repo", help + "\nCUSTOM COMMANDS\n  extra: Unrecognized");
        check(unknown.NeedsReview && unknown.Commands.Single().Name == "view" &&
              unknown.Diagnostics.Any(issue => issue.Code == "help_section_unrecognized"),
            "unknown command sections require review and contribute no commands");

        var plugins = GhHelpInventory.Parse("", LoadTreeFixture("gh-root-help.txt"));
        check(plugins.Commands.Select(command => command.Name).SequenceEqual(["alpha", "repo"]) &&
              plugins.Diagnostics.Any(issue => issue.Code == "help_aliases_not_expanded") &&
              plugins.Diagnostics.Any(issue => issue.Code == "help_plugin_commands_not_expanded"),
            "aliases and extension entries are reported and excluded from command traversal");

        var typedArguments = GhHelpInventory.Parse("issue create", """
            Create an issue.

            USAGE
              gh issue create <title> [<body>] [flags]

            ARGUMENTS
              <title> string  Issue title
              <body> string  Markdown body

            FLAGS
              --repo string  Repository name
            """);
        check(typedArguments.Arguments.SequenceEqual([
                  new GhHelpArgument("title", true, "string", "Issue title"),
                  new GhHelpArgument("body", false, "string", "Markdown body")]) &&
              typedArguments.Flags.Single().Description == "Repository name" && !typedArguments.NeedsReview,
            "recognized help syntax retains required arguments, types and descriptions");

        var unsafeCommand = GhHelpInventory.Parse("repo", "USAGE\n  gh repo <command>\n\nAVAILABLE COMMANDS\n  bad;name: Unsafe name");
        check(unsafeCommand.NeedsReview && unsafeCommand.Commands.Count == 0 &&
              unsafeCommand.Diagnostics.Any(issue => issue.Code == "help_command_syntax_ambiguous"),
            "malformed command names are reviewed and never become subprocess path tokens");
        var oversizedName = new string('a', 129);
        var oversizedCommand = GhHelpInventory.Parse("", $"USAGE\n  gh <command>\n\nCORE COMMANDS\n  {oversizedName}: Oversized name");
        check(oversizedCommand.NeedsReview && oversizedCommand.Commands.Count == 0 &&
              oversizedCommand.Diagnostics.Any(issue => issue.Code == "help_command_syntax_ambiguous"),
            "oversized command names are rejected before they can enter argv");

        VerifyNestedReview(check);
        VerifyCapturedGitHubCliHelp(check);
    }

    private static void VerifyCapturedGitHubCliHelp(Action<bool, string> check)
    {
        var rootHelp = LoadFixture("gh-root-help.txt");
        var repoHelp = LoadFixture("gh-repo-help.txt");
        var viewHelp = LoadFixture("gh-repo-view-help.txt");
        var root = GhHelpInventory.Parse("", rootHelp);
        var repo = GhHelpInventory.Parse("repo", repoHelp);
        var view = GhHelpInventory.Parse("repo view", viewHelp);

        check(root.NeedsReview && root.Diagnostics.Any(issue => issue.Code == "help_aliases_not_expanded") &&
              root.Commands.Any(command => command.Name == "repo") &&
              repo.Commands.Any(command => command.Name == "view") && repo.NeedsReview,
            "GitHub CLI 2.103.3 captures built-in repo and view commands while preserving alias and unstructured ARGUMENTS review");

        check(view.Usage == "gh repo view [<repository>] [flags]" &&
              view.Arguments.SequenceEqual([new GhHelpArgument("repository", false)]) &&
              !view.NeedsReview &&
              view.Flags.Any(flag => flag.Name == "--branch" && flag.ShortName == "-b" && flag.ValueType == "string") &&
              view.Flags.Any(flag => flag.Name == "--jq" && flag.ShortName == "-q" && flag.ValueType == "expression") &&
              view.Flags.Any(flag => flag.Name == "--json" && flag.ValueType == "fields") &&
              view.Flags.Any(flag => flag.Name == "--template" && flag.ShortName == "-t" && flag.ValueType == "string") &&
              view.Flags.Any(flag => flag.Name == "--web" && flag.ShortName == "-w" && flag.ValueType == "boolean") &&
              view.Flags.Any(flag => flag.Name == "--help" && flag.Inherited),
            "GitHub CLI 2.103.3 view help retains its optional repository argument and explicit value flags");

        var executable = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "inert-help-fixture",
            OperatingSystem.IsWindows() ? "gh.exe" : "gh"));
        var identity = GhExecutableIdentity.TryCreate(
            new Integration("gh", executable, new string('0', 64))).Value!;
        const string capturedVersion = "gh version 2.103.3 (2026-10-26)";
        var review = GhCommandInspector.CreateReview(identity, capturedVersion, rootHelp, [root, repo, view]);
        var inventory = review.Inventory!;

        check(review.SchemaVersion == 3 && review.VersionOutput == capturedVersion &&
              inventory.Select(entry => entry.Path).SequenceEqual(["", "repo", "repo view"]) &&
              inventory[0].Commands.Any(command => command.Name == "repo") &&
              inventory[1].Commands.Any(command => command.Name == "view") &&
              inventory[1].NeedsReview && !inventory[2].NeedsReview &&
              review.Diagnostics.Any(issue => issue.Code == "help_arguments_unstructured") &&
              review.ReviewOnly && !review.GrantsExecution,
            "schema-versioned captured help marks unstructured arguments and retains verified child paths");
    }

    private static string LoadFixture(string fileName)
    {
        var resourceName = $"AnythingBridge.Tests.GhHelp.2.103.3.{fileName}";
        using var stream = typeof(GhHelpInventorySyntaxTests).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded GitHub CLI help fixture: {resourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string LoadTreeFixture(string fileName)
    {
        var resourceName = $"AnythingBridge.Tests.GhHelp.command-tree.{fileName}";
        using var stream = typeof(GhHelpInventorySyntaxTests).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing GitHub CLI command-tree fixture: {resourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void VerifyNestedReview(Action<bool, string> check)
    {
        const string rootHelp = """
            USAGE
              gh <command> [flags]

            CORE COMMANDS
              repo: Work with repositories
            """;
        const string repoHelp = """
            USAGE
              gh repo <command> [flags]

            AVAILABLE COMMANDS
              view: View a repository
              topic: An advertised command with no captured help
            """;
        const string viewHelp = """
            USAGE
              gh repo view [<repository>] [flags]

            FLAGS
              --branch string  Select a branch
            """;
        const string topicHelp = """
            USAGE
              gh repo topic [flags]

            FLAGS
              --format string  Select a format
            """;
        const string changedRepoHelp = """
            USAGE
              gh repo <command> [flags]

            AVAILABLE COMMANDS
              edit: Edit a repository
            """;
        const string localizedRepoHelp = """
            UTILISATION
              gh repo <command>

            COMMANDES
              view: Voir un dépôt
            """;

        var executable = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "inert-help-fixture",
            OperatingSystem.IsWindows() ? "gh.exe" : "gh"));
        var identity = GhExecutableIdentity.TryCreate(new Integration("gh", executable, new string('0', 64))).Value!;
        var root = GhHelpInventory.Parse("", rootHelp);
        var parent = GhHelpInventory.Parse("repo", repoHelp);
        var child = GhHelpInventory.Parse("repo view", viewHelp);
        GhCommandReview Review(string version, params GhHelpInventory[] entries) =>
            GhCommandInspector.CreateReview(identity, version, rootHelp, entries);

        var matched = Review("gh version fixture-A", root, parent, child);
        var matchedInventory = matched.Inventory!;
        check(matchedInventory.Select(entry => entry.Path).SequenceEqual(["", "repo", "repo view"]) &&
              !matchedInventory[0].NeedsReview && matchedInventory[1].NeedsReview &&
              !matchedInventory[2].NeedsReview &&
              matchedInventory[2].Arguments.Single() == new GhHelpArgument("repository", false) &&
              matchedInventory[2].Flags.Single().ValueType == "string",
            "captured parent and nested child agree and retain the child's explicit syntax");
        var missingTopic = matched.Diagnostics.Single(issue => issue.Code == "help_child_help_not_captured");
        check(matchedInventory[1].Commands.Any(command => command.Name == "topic") &&
              matched.Diagnostics.Any(issue => issue.Code == "manual_review_required") &&
              missingTopic.Field == "inventory[1].commands[1].name" &&
              missingTopic.Message.Contains("repo topic", StringComparison.Ordinal) &&
              matchedInventory[2] == child &&
              matched.ReviewOnly && !matched.GrantsExecution,
            "a listed but uncaptured nested child is reported without changing the captured view or granting execution");

        var capturedTopic = GhHelpInventory.Parse("repo topic", topicHelp);
        var fullyCaptured = Review("gh version fixture-A", root, parent, child, capturedTopic);
        check(fullyCaptured.Inventory!.Select(entry => entry.Path)
                  .SequenceEqual(["", "repo", "repo view", "repo topic"]) &&
              fullyCaptured.Inventory![2] == child &&
              fullyCaptured.Diagnostics.Any(issue => issue.Code == "manual_review_required") &&
              fullyCaptured.Diagnostics.All(issue => issue.Code != "help_child_help_not_captured"),
            "capturing the advertised nested child removes the notice and leaves the view unchanged");

        var changedParent = GhHelpInventory.Parse("repo", changedRepoHelp);
        var mismatch = Review("gh version fixture-B", root, changedParent, child);
        check(!changedParent.NeedsReview && mismatch.Inventory![1].NeedsReview &&
              mismatch.Inventory[1].Commands.SequenceEqual(changedParent.Commands) &&
              mismatch.Inventory[2].NeedsReview && mismatch.Inventory[2].Arguments.SequenceEqual(child.Arguments) &&
              mismatch.VersionOutput == "gh version fixture-B" &&
              mismatch.Diagnostics.Any(issue => issue.Code == "help_child_not_listed" &&
                  issue.Field == "inventory[2].path"),
            "a child missing from that version's parent is retained with an unresolved link");

        var orphan = Review("gh version fixture-A", root, child);
        check(orphan.Inventory![1].NeedsReview &&
              orphan.Diagnostics.Any(issue => issue.Code == "help_parent_not_captured"),
            "a captured child without a captured parent needs review");

        var duplicatedCommand = GhHelpInventory.Parse("repo", repoHelp + "\n  view: A duplicate command");
        var duplicatedLink = Review("gh version fixture-A", root, duplicatedCommand, child);
        check(duplicatedCommand.NeedsReview && duplicatedLink.Inventory![2].NeedsReview &&
              duplicatedLink.Diagnostics.Any(issue => issue.Code == "help_parent_ambiguous") &&
              duplicatedLink.Diagnostics.All(issue => issue.Code != "help_child_help_not_captured"),
            "a duplicated parent command makes its advertised-child evidence uncertain");

        var competingParents = Review("gh version fixture-A", root, parent, changedParent, child);
        check(competingParents.Inventory![3].NeedsReview &&
              competingParents.Diagnostics.Any(issue => issue.Code == "help_parent_ambiguous" &&
                  issue.Field == "inventory[3].path") &&
              competingParents.Diagnostics.All(issue => issue.Code != "help_child_help_not_captured"),
            "multiple captures for the same parent cannot establish an advertised-child link");

        var localized = Review("gh version fixture-A", root, GhHelpInventory.Parse("repo", localizedRepoHelp), child);
        check(localized.Inventory![1].NeedsReview && localized.Inventory[2].NeedsReview &&
              localized.Diagnostics.Any(issue => issue.Code == "help_section_unrecognized") &&
              localized.Diagnostics.Any(issue => issue.Code == "help_parent_ambiguous") &&
              localized.Diagnostics.All(issue => issue.Code != "help_child_help_not_captured"),
            "unrecognized parent syntax does not resolve or advertise an inferred child link");

        var manyCommandsHelp = """
            USAGE
              gh repo <command> [flags]

            AVAILABLE COMMANDS
            """ + Environment.NewLine + string.Join(Environment.NewLine,
                Enumerable.Range(0, 40).Select(index => $"  child{index:D2}: Synthetic command {index}"));
        var manyCommandsParent = GhHelpInventory.Parse("repo", manyCommandsHelp);
        var bounded = Review("gh version fixture-A", root, manyCommandsParent);
        var childDiagnostics = bounded.Diagnostics
            .Where(issue => issue.Code == "help_child_help_not_captured").ToArray();
        var repeatedBounded = Review("gh version fixture-A", root, manyCommandsParent);
        var repeatedChildDiagnostics = repeatedBounded.Diagnostics
            .Where(issue => issue.Code == "help_child_help_not_captured").ToArray();
        var expectedChildPaths = Enumerable.Range(0, 32)
            .Select(index => $"repo child{index:D2}").ToArray();
        var truncation = bounded.Diagnostics.Single(issue =>
            issue.Code == "help_child_diagnostics_truncated" && issue.Field == "inventory");
        check(childDiagnostics.Length == expectedChildPaths.Length &&
              childDiagnostics.Select((issue, index) =>
                  issue.Message.Contains(expectedChildPaths[index], StringComparison.Ordinal)).All(found => found) &&
              childDiagnostics.Select(issue => (issue.Code, issue.Field, issue.Message)).SequenceEqual(
                  repeatedChildDiagnostics.Select(issue => (issue.Code, issue.Field, issue.Message))) &&
              truncation.Message.Length <= 256 &&
              bounded.Diagnostics.Count(issue => issue.Code == "help_child_diagnostics_truncated" &&
                  issue.Field == "inventory") == 1,
            "many advertised children produce a stable ordinal list capped at 32 with one bounded truncation notice");

        var unknownType = GhHelpInventory.Parse("repo view", viewHelp.Replace("string", "widget"));
        var uncertain = Review("gh version fixture-A", root, parent, unknownType);
        check(uncertain.Inventory![2].NeedsReview && uncertain.Inventory[2].Flags.Single().ValueType is null &&
              uncertain.Inventory[2].Diagnostics.Any(issue => issue.Code == "help_flag_type_unrecognized") &&
              uncertain.Diagnostics.Any(issue => issue.Code == "manual_review_required") &&
              uncertain.Diagnostics.Any(issue => issue.Code == "help_child_help_not_captured" &&
                  issue.Message.Contains("repo topic", StringComparison.Ordinal)) && !uncertain.GrantsExecution,
            "an uncertain child flag retains manual review and does not grant execution");
    }
}
