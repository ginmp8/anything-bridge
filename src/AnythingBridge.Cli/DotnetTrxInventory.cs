using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace AnythingBridge;

public sealed record DotnetTrxCounters(IReadOnlyDictionary<string, int> Declared)
{
    public int Total => Declared.GetValueOrDefault("total");
    public int Executed => Declared.GetValueOrDefault("executed");
    public int Passed => Declared.GetValueOrDefault("passed");
    public int Failed => Declared.GetValueOrDefault("failed");
}

/// <summary>A bounded summary-only projection of an explicitly supplied TRX document.</summary>
public sealed record DotnetTrxInventory(string Outcome, DotnetTrxCounters Counters, string Interpretation)
{
    public const int MaximumInputCharacters = 1_048_576;
    public const int MaximumDepth = 64;
    private const string TrxNamespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
    private static readonly HashSet<string> CounterNames = new(StringComparer.Ordinal)
    {
        "total", "executed", "passed", "failed", "error", "timeout", "aborted", "inconclusive",
        "passedButRunAborted", "notRunnable", "notExecuted", "disconnected", "warning", "completed",
        "inProgress", "pending"
    };

    public static DotnetTrxInventory Parse(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        if (xml.Length > MaximumInputCharacters || Encoding.UTF8.GetByteCount(xml) > MaximumInputCharacters)
            throw Bad();

        string? outcome = null;
        IReadOnlyDictionary<string, int>? declared = null;
        var summarySeen = false;
        var countersSeen = false;
        var elementStack = new Stack<(string Name, string Namespace)>();
        try
        {
            using var text = new StringReader(xml);
            using var reader = XmlReader.Create(text, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaximumInputCharacters,
                MaxCharactersFromEntities = 0,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                ConformanceLevel = ConformanceLevel.Document
            });
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.Depth >= MaximumDepth) throw Bad();
                if (elementStack.TryPeek(out var parent) && parent.Name == "Counters" &&
                    reader.NodeType is not (XmlNodeType.EndElement or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace))
                    throw Bad();
                if (reader.NodeType == XmlNodeType.EndElement)
                {
                    if (elementStack.Count == 0) throw Bad();
                    elementStack.Pop();
                    continue;
                }
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.Depth != elementStack.Count) throw Bad();
                if (reader.Depth == 0 && (reader.LocalName != "TestRun" || reader.NamespaceURI != TrxNamespace))
                    throw Bad();
                if (reader.LocalName == "ResultSummary")
                {
                    if (reader.Depth != 1 || reader.NamespaceURI != TrxNamespace || summarySeen) throw Bad();
                    summarySeen = true;
                    outcome = reader.GetAttribute("outcome");
                    if (outcome is not ("Completed" or "Passed" or "Failed" or "Error" or "Timeout" or
                        "Aborted" or "Inconclusive" or "PassedButRunAborted" or "NotRunnable" or "NotExecuted" or
                        "Disconnected" or "Warning" or "InProgress" or "Pending")) throw Bad();
                }
                if (reader.LocalName == "Counters")
                {
                    if (reader.Depth != 2 || !summarySeen || countersSeen || reader.NamespaceURI != TrxNamespace ||
                        elementStack.Count < 2 || elementStack.Peek().Name != "ResultSummary" ||
                        elementStack.Peek().Namespace != TrxNamespace) throw Bad();
                    countersSeen = true;
                    var values = new SortedDictionary<string, int>(StringComparer.Ordinal);
                    if (reader.HasAttributes)
                    {
                        while (reader.MoveToNextAttribute())
                        {
                            if (reader.NamespaceURI == "http://www.w3.org/2000/xmlns/") continue;
                            if (reader.NamespaceURI.Length != 0 || !CounterNames.Contains(reader.LocalName) ||
                                !int.TryParse(reader.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 0 ||
                                !values.TryAdd(reader.LocalName, value)) throw Bad();
                        }
                        reader.MoveToElement();
                    }
                    if (!values.ContainsKey("total") || !values.ContainsKey("executed") ||
                        !values.ContainsKey("passed") || !values.ContainsKey("failed")) throw Bad();
                    var total = values["total"];
                    var executed = values["executed"];
                    if (values.Values.Any(value => value > total) ||
                        values["passed"] > executed - values["failed"] ||
                        values.GetValueOrDefault("notExecuted") > total - executed) throw Bad();
                    declared = values;
                }
                if (!reader.IsEmptyElement) elementStack.Push((reader.LocalName, reader.NamespaceURI));
            }
        }
        catch (FormatException) { throw; }
        catch (XmlException) { throw Bad(); }
        catch (ArgumentException) { throw Bad(); }

        if (!summarySeen || !countersSeen || outcome is null || declared is null) throw Bad();
        return new(outcome, new(declared),
            "Declared TRX summary metadata only; counters are not proof of passed tests, execution, completeness, or identity.");
    }

    public string ToJson() => JsonSerializer.Serialize(new { Outcome, Counters = Counters.Declared },
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });

    private static FormatException Bad() => new("Invalid .NET test receipt inventory input.");
}
