using System.Text.RegularExpressions;

namespace AnythingBridge;

public sealed record GhHelpCommand(string Name, string Description);
public sealed record GhHelpArgument(string Name, bool Required);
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
    private static readonly Regex Command = new(@"^([a-z][a-z0-9-]*):\s+(.+)$", RegexOptions.NonBacktracking);
    private static readonly Regex Flag = new(@"^(?:(-[a-zA-Z0-9]),\s+)?(--[a-zA-Z0-9][a-zA-Z0-9-]*)(?: ([a-z][a-zA-Z0-9]*))? {2,}(.+)$", RegexOptions.NonBacktracking);
    private static readonly Regex Positional = new(@"^(?:<([a-zA-Z0-9_-]+)>|\[<([a-zA-Z0-9_-]+)>\])$", RegexOptions.NonBacktracking);
    private static readonly HashSet<string> KnownTypes = new(StringComparer.Ordinal)
    {
        "string", "int", "uint", "float", "duration", "strings", "stringArray", "stringSlice", "expression", "fields"
    };
    private static readonly HashSet<string> CommandSections = new(StringComparer.Ordinal)
    {
        "CORE COMMANDS", "GITHUB ACTIONS COMMANDS", "ADDITIONAL COMMANDS", "GENERAL COMMANDS", "TARGETED COMMANDS",
        "AVAILABLE COMMANDS", "SUBCOMMANDS"
    };

    internal static GhHelpInventory Parse(string path, string help)
    {
        var commands = new Dictionary<string, GhHelpCommand>(StringComparer.Ordinal);
        var flags = new Dictionary<string, GhHelpFlag>(StringComparer.Ordinal);
        var shortNames = new HashSet<string>(StringComparer.Ordinal);
        var arguments = new List<GhHelpArgument>();
        var section = "";
        var needsReview = false;
        string? description = null;
        string? usage = null;
        foreach (var raw in help.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (!char.IsWhiteSpace(raw[0]) && line.All(c => c is >= 'A' and <= 'Z' or ' ' or '-'))
            {
                section = line;
                if (!CommandSections.Contains(section) &&
                    section is not ("USAGE" or "FLAGS" or "INHERITED FLAGS" or "GLOBAL FLAGS" or
                        "ALIAS COMMANDS" or "ALIASES" or "EXAMPLES" or "LEARN MORE" or "SEE ALSO" or
                        "HELP TOPICS" or "JSON FIELDS" or "EXIT CODES" or "ENVIRONMENT"))
                    needsReview = true;
                continue;
            }

            if (section.Length == 0)
                description ??= line;
            else if (section == "USAGE")
            {
                if (usage is not null)
                {
                    needsReview = true;
                    continue;
                }

                usage = line;
                var prefix = path.Length == 0 ? "gh" : $"gh {path}";
                if (!line.Equals(prefix, StringComparison.Ordinal) && !line.StartsWith(prefix + " ", StringComparison.Ordinal))
                {
                    needsReview = true;
                    continue;
                }

                var markers = new HashSet<string>(StringComparer.Ordinal);
                foreach (var token in line[prefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token is "[flags]" or "<command>" or "<subcommand>")
                    {
                        needsReview |= !markers.Add(token);
                        continue;
                    }
                    var positional = Positional.Match(token);
                    if (!positional.Success)
                    {
                        needsReview = true;
                        continue;
                    }
                    var required = positional.Groups[1].Success;
                    var argument = positional.Groups[required ? 1 : 2].Value;
                    if (arguments.Any(a => a.Name == argument))
                        needsReview = true;
                    else
                        arguments.Add(new(argument, required));
                }
            }
            else if (CommandSections.Contains(section))
            {
                var match = Command.Match(line);
                needsReview |= !match.Success ||
                    !commands.TryAdd(match.Groups[1].Value, new(match.Groups[1].Value, match.Groups[2].Value));
            }
            else if (section is "FLAGS" or "INHERITED FLAGS" or "GLOBAL FLAGS")
            {
                var match = Flag.Match(line);
                if (!match.Success)
                {
                    needsReview = true;
                    continue;
                }

                var name = match.Groups[2].Value;
                var shortName = match.Groups[1].Success ? match.Groups[1].Value : null;
                if (shortName is not null && !shortNames.Add(shortName))
                    needsReview = true;
                var valueType = match.Groups[3].Success ? match.Groups[3].Value : "boolean";
                var known = valueType == "boolean" || KnownTypes.Contains(valueType);
                needsReview |= !known;
                needsReview |= !flags.TryAdd(name, new(
                    name, shortName,
                    known ? valueType : null, match.Groups[4].Value, section != "FLAGS"));
            }
        }

        return new(path, description, usage, commands.Values.ToArray(), arguments, flags.Values.ToArray(),
            needsReview || usage is null);
    }
}
