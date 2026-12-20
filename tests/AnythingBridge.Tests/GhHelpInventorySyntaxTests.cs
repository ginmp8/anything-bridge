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
    }
}
