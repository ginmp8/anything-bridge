using System.Text.RegularExpressions;

namespace AnythingBridge;

public sealed record GhHelpCommand(string Name, string Description);
public sealed record GhHelpArgument(string Name, bool Required, string? Type = null, string? Description = null);
public sealed record GhHelpFlag(string Name, string? ShortName, string? ValueType, string Description, bool Inherited);

/// <summary>Conservative interpretation of help text, never an executable command schema.</summary>
public sealed record GhHelpInventory(
    string Path,
    string? Description,
    string? Usage,
    IReadOnlyList<GhHelpCommand> Commands,
    IReadOnlyList<GhHelpArgument> Arguments,
    IReadOnlyList<GhHelpFlag> Flags,
    bool NeedsReview)
{
    private static readonly Regex Command = new(@"^([a-z][a-z0-9-]{0,127}):\s+(.+)$", RegexOptions.NonBacktracking);
    private static readonly Regex Flag = new(@"^(?:(-[a-zA-Z0-9]),\s+)?(--[a-zA-Z0-9][a-zA-Z0-9-]{0,127})(?: (\S{1,64}))? {2,}(.+)$", RegexOptions.NonBacktracking);
    private static readonly Regex Positional = new(@"^(?:<([a-zA-Z0-9_-]+)>|\[<([a-zA-Z0-9_-]+)>\])$", RegexOptions.NonBacktracking);
    private static readonly Regex ArgumentDescription = new(@"^<([a-zA-Z0-9_-]+)>(?: ([a-zA-Z][a-zA-Z0-9_-]*))? {2,}(.+)$", RegexOptions.NonBacktracking);
    private static readonly HashSet<string> KnownTypes = new(StringComparer.Ordinal)
    {
        "string", "int", "uint", "float", "duration", "strings", "stringArray", "stringSlice", "expression", "fields"
    };
    private static readonly HashSet<string> CommandSections = new(StringComparer.Ordinal)
    {
        "CORE COMMANDS", "GITHUB ACTIONS COMMANDS", "ADDITIONAL COMMANDS", "GENERAL COMMANDS", "TARGETED COMMANDS",
        "AVAILABLE COMMANDS", "SUBCOMMANDS"
    };
    private static readonly HashSet<string> OtherSections = new(StringComparer.Ordinal)
    {
        "USAGE", "ARGUMENTS", "FLAGS", "INHERITED FLAGS", "GLOBAL FLAGS", "ALIAS COMMANDS", "ALIASES",
        "AVAILABLE EXTENSIONS", "EXTENSIONS", "PLUGIN COMMANDS", "EXAMPLES", "LEARN MORE", "SEE ALSO",
        "HELP TOPICS", "JSON FIELDS", "EXIT CODES", "ENVIRONMENT", "DESCRIPTION"
    };

    public IReadOnlyList<ValidationIssue> Diagnostics { get; init; } = Array.Empty<ValidationIssue>();
    internal bool CommandTreeComplete { get; init; } = true;
    internal bool PathMatches { get; init; }

    internal static GhHelpInventory Parse(string path, string help)
    {
        var commands = new Dictionary<string, GhHelpCommand>(StringComparer.Ordinal);
        var flags = new Dictionary<string, GhHelpFlag>(StringComparer.Ordinal);
        var shortNames = new HashSet<string>(StringComparer.Ordinal);
        var arguments = new List<GhHelpArgument>();
        var diagnostics = new List<ValidationIssue>();
        var section = "";
        var needsReview = false;
        var commandTreeComplete = true;
        var pathMatches = false;
        string? description = null;
        string? usage = null;

        void Issue(string code, string field, string message, bool incompleteCommandTree = false)
        {
            needsReview = true;
            commandTreeComplete &= !incompleteCommandTree;
            if (diagnostics.Any(issue => issue.Code == code && issue.Field == field))
                return;
            if (diagnostics.Count < 32)
                diagnostics.Add(new(code, field, message));
            else if (diagnostics.All(issue => issue.Code != "help_diagnostics_truncated"))
                diagnostics.Add(new("help_diagnostics_truncated", "help", "Additional help diagnostics were omitted."));
        }

        foreach (var raw in help.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (IsSectionHeading(raw, line))
            {
                section = line;
                if (!CommandSections.Contains(section) && !OtherSections.Contains(section))
                    Issue("help_section_unrecognized", "section", "Help contains an unsupported section.", incompleteCommandTree: true);
                continue;
            }

            if (section.Length == 0)
                description ??= line;
            else if (section == "USAGE")
            {
                if (usage is not null)
                {
                    Issue("help_usage_ambiguous", "usage", "Help contains more than one usage line.");
                    pathMatches = false;
                    continue;
                }

                usage = line;
                var prefix = path.Length == 0 ? "gh" : $"gh {path}";
                if (!line.Equals(prefix, StringComparison.Ordinal) && !line.StartsWith(prefix + " ", StringComparison.Ordinal))
                {
                    Issue("help_path_mismatch", "usage", "Usage does not match the requested command path.");
                    continue;
                }

                pathMatches = true;
                var markers = new HashSet<string>(StringComparer.Ordinal);
                foreach (var token in line[prefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token is "[flags]" or "<command>" or "<subcommand>")
                    {
                        if (!markers.Add(token))
                            Issue("help_usage_ambiguous", "usage", "Usage repeats a command or flag marker.");
                        continue;
                    }

                    var positional = Positional.Match(token);
                    if (!positional.Success)
                    {
                        Issue("help_usage_ambiguous", "usage", "Usage contains unsupported positional syntax.");
                        continue;
                    }

                    var required = positional.Groups[1].Success;
                    var argument = positional.Groups[required ? 1 : 2].Value;
                    if (arguments.Any(item => item.Name == argument))
                        Issue("help_argument_duplicate", "arguments", "Usage repeats a positional argument.");
                    else
                        arguments.Add(new(argument, required));
                }
            }
            else if (CommandSections.Contains(section))
            {
                var match = Command.Match(line);
                if (!match.Success || !commands.TryAdd(match.Groups[1].Value,
                        new(match.Groups[1].Value, match.Groups[2].Value)))
                    Issue("help_command_syntax_ambiguous", "commands", "A command entry is malformed or duplicated.", incompleteCommandTree: true);
            }
            else if (section is "ALIAS COMMANDS" or "ALIASES")
                Issue("help_aliases_not_expanded", "commands", "Alias entries are not expanded or inspected.");
            else if (section is "AVAILABLE EXTENSIONS" or "EXTENSIONS" or "PLUGIN COMMANDS")
                Issue("help_plugin_commands_not_expanded", "commands", "Extension and plugin entries are not inspected.");
            else if (section == "ARGUMENTS")
            {
                var match = ArgumentDescription.Match(line);
                if (!match.Success)
                {
                    Issue("help_arguments_unstructured", "arguments", "Argument prose does not identify typed argument descriptions.");
                    continue;
                }

                var index = arguments.FindIndex(argument => argument.Name == match.Groups[1].Value);
                if (index < 0)
                {
                    Issue("help_argument_not_in_usage", "arguments", "An argument description has no matching usage argument.");
                    continue;
                }

                var type = match.Groups[2].Success ? match.Groups[2].Value : null;
                if (type is not null && !KnownTypes.Contains(type))
                {
                    Issue("help_argument_type_unrecognized", "arguments", "An argument type is not recognized.");
                    type = null;
                }
                arguments[index] = arguments[index] with { Type = type, Description = match.Groups[3].Value };
            }
            else if (section is "FLAGS" or "INHERITED FLAGS" or "GLOBAL FLAGS")
            {
                var match = Flag.Match(line);
                if (!match.Success)
                {
                    Issue("help_flag_syntax_ambiguous", "flags", "A flag entry has unsupported syntax.");
                    continue;
                }

                var name = match.Groups[2].Value;
                var shortName = match.Groups[1].Success ? match.Groups[1].Value : null;
                var valueType = match.Groups[3].Success ? match.Groups[3].Value : "boolean";
                var known = valueType == "boolean" || KnownTypes.Contains(valueType);
                if (!known)
                    Issue("help_flag_type_unrecognized", "flags", "A flag value type is not recognized.");
                if (shortName is not null && !shortNames.Add(shortName))
                    Issue("help_flag_short_name_ambiguous", "flags", "A short flag name is duplicated.");
                if (!flags.TryAdd(name, new(name, shortName, known ? valueType : null,
                        match.Groups[4].Value, section != "FLAGS")))
                    Issue("help_flag_duplicate", "flags", "A long flag name is duplicated.");
            }
        }

        if (usage is null)
            Issue("help_usage_missing", "usage", "Help has no recognized usage line.");
        return new(path, description, usage, commands.Values.ToArray(), arguments, flags.Values.ToArray(), needsReview)
        {
            Diagnostics = diagnostics,
            CommandTreeComplete = commandTreeComplete,
            PathMatches = pathMatches
        };
    }

    internal static bool IsCommandName(string name)
    {
        if (name.Length is 0 or > 128 || name[0] is < 'a' or > 'z')
            return false;
        for (var i = 1; i < name.Length; i++)
        {
            var character = name[i];
            if (!(character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
                return false;
        }
        return true;
    }

    internal static bool IsUnambiguousBuiltInRoot(string help, string root, GhHelpInventory inventory)
    {
        if (!inventory.PathMatches || !inventory.CommandTreeComplete ||
            inventory.Commands.Count(command => command.Name == root) != 1)
            return false;
        var section = "";
        foreach (var raw in help.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (IsSectionHeading(raw, line)) { section = line; continue; }
            if (section is not ("ALIAS COMMANDS" or "ALIASES" or "AVAILABLE EXTENSIONS" or "EXTENSIONS" or "PLUGIN COMMANDS"))
                continue;
            var colon = line.IndexOf(':');
            var candidate = colon > 0 ? line[..colon] : line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (candidate == root) return false;
        }
        return true;
    }

    private static bool IsSectionHeading(string raw, string line) =>
        !char.IsWhiteSpace(raw[0]) && line.Length > 0 && line.Any(char.IsLetter) &&
        line.All(character => char.IsUpper(character) || character is ' ' or '-');
}
