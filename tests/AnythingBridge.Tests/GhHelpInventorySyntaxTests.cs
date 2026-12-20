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
        check(unknown.NeedsReview && unknown.Commands.Single().Name == "view",
            "unknown command sections require review and contribute no commands");

        VerifyNestedReview(check);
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
              matchedInventory.All(entry => !entry.NeedsReview) &&
              matchedInventory[2].Arguments.Single() == new GhHelpArgument("repository", false) &&
              matchedInventory[2].Flags.Single().ValueType == "string",
            "captured parent and nested child agree and retain the child's explicit syntax");
        check(matchedInventory[1].Commands.Any(command => command.Name == "topic") &&
              matched.Diagnostics.Single().Code == "manual_review_required" &&
              matched.ReviewOnly && !matched.GrantsExecution,
            "a listed but uncaptured child remains inventory only and grants no execution");

        var changedParent = GhHelpInventory.Parse("repo", changedRepoHelp);
        var mismatch = Review("gh version fixture-B", root, changedParent, child);
        check(!changedParent.NeedsReview && mismatch.Inventory![1] == changedParent &&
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
              duplicatedLink.Diagnostics.Any(issue => issue.Code == "help_parent_ambiguous"),
            "a duplicated command name cannot establish an unambiguous child link");

        var competingParents = Review("gh version fixture-A", root, parent, changedParent, child);
        check(competingParents.Inventory![3].NeedsReview &&
              competingParents.Diagnostics.Any(issue => issue.Code == "help_parent_ambiguous" &&
                  issue.Field == "inventory[3].path"),
            "multiple captures for the same parent cannot silently select one parent");

        var localized = Review("gh version fixture-A", root, GhHelpInventory.Parse("repo", localizedRepoHelp), child);
        check(localized.Inventory![1].NeedsReview && localized.Inventory[2].NeedsReview &&
              localized.Diagnostics.Any(issue => issue.Code == "help_parent_ambiguous"),
            "unrecognized parent syntax does not resolve the advertised child");

        var unknownType = GhHelpInventory.Parse("repo view", viewHelp.Replace("string", "widget"));
        var uncertain = Review("gh version fixture-A", root, parent, unknownType);
        check(uncertain.Inventory![2].NeedsReview && uncertain.Inventory[2].Flags.Single().ValueType is null &&
              uncertain.Diagnostics.Single().Code == "manual_review_required" && !uncertain.GrantsExecution,
            "a valid parent link neither resolves an uncertain flag type nor grants execution");
    }
}
