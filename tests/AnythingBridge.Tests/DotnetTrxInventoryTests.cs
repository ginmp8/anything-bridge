using System.Text;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class DotnetTrxInventoryTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        const string ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        string Trx(string summary) => $"<TestRun xmlns=\"{ns}\"><ResultSummary outcome=\"Completed\">{summary}</ResultSummary></TestRun>";
        const string counters = "<Counters total=\"3\" executed=\"3\" passed=\"2\" failed=\"1\" error=\"0\" timeout=\"0\" aborted=\"0\" inconclusive=\"0\" passedButRunAborted=\"0\" notRunnable=\"0\" notExecuted=\"0\" disconnected=\"0\" warning=\"0\" completed=\"3\" inProgress=\"0\" pending=\"0\" />";
        const string minimal = "<Counters total='3' executed='2' passed='1' failed='1'/>";
        string Nested(int levels) => Trx(minimal + string.Concat(Enumerable.Repeat("<x>", levels)) +
            string.Concat(Enumerable.Repeat("</x>", levels)));
        var accepted = new List<string>();
        foreach (var (reason, xml) in new Dictionary<string, string>
        {
            ["private outcome"] = Trx(minimal).Replace("Completed", "secret/path"),
            ["executed exceeds total"] = Trx(minimal.Replace("total='3'", "total='1'")),
            ["passed plus failed exceeds executed"] = Trx(minimal.Replace("passed='1'", "passed='2'")),
            ["over-Int32 total"] = Trx(minimal.Replace("total='3'", "total='2147483648'")),
            ["optional count exceeds total"] = Trx(minimal.Replace("/>", " error='4'/>")),
            ["not executed exceeds remainder"] = Trx(minimal.Replace("/>", " notExecuted='2'/>")),
            ["nested summary"] = Trx(minimal + "<ResultSummary/>"),
            ["nested counters"] = Trx(minimal + "<x><Counters/></x>"),
            ["counter content"] = Trx(minimal.Replace("/>", ">secret</Counters>")),
            ["65 levels"] = Nested(63),
            ["UTF-8 size"] = Trx(minimal + new string('é', 524288))
        })
        {
            try { DotnetTrxInventory.Parse(xml); accepted.Add(reason); }
            catch (FormatException) { }
        }
        check(accepted.Count == 0, "unexpectedly accepted: " + string.Join(", ", accepted));
        check(DotnetTrxInventory.Parse(Nested(62)).Counters.Total == 3, "64 levels accepted");
        var maxCounters = DotnetTrxInventory.Parse(Trx("<Counters total='2147483647' executed='2147483647' passed='2147483647' failed='0'/>"));
        check(maxCounters.Counters.Total == int.MaxValue && maxCounters.Counters.Executed == int.MaxValue &&
              maxCounters.Counters.Passed == int.MaxValue && maxCounters.Counters.Failed == 0,
            "Int32.MaxValue counters are accepted within declared constraints");
        var mixed = DotnetTrxInventory.Parse(Trx(counters));
        check(mixed.Outcome == "Completed" && mixed.Counters.Total == 3 && mixed.Counters.Passed == 2 && mixed.Counters.Failed == 1,
            "declared summary outcome and mixed counters are preserved");
        var json = mixed.ToJson();
        check(!json.Contains("secret", StringComparison.OrdinalIgnoreCase) && !json.Contains("Tests/", StringComparison.Ordinal) &&
              !json.Contains("StackTrace", StringComparison.OrdinalIgnoreCase), "receipt output omits names, paths, and trace content");

        var zero = DotnetTrxInventory.Parse(Trx("<Counters total=\"0\" executed=\"0\" passed=\"0\" failed=\"0\" />"));
        check(zero.Counters.Total == 0 && zero.Counters.Passed == 0 && zero.Interpretation.Contains("not proof", StringComparison.Ordinal),
            "declared zero counters are retained without claiming successful tests");
        var namespacePrefix = $"<x:TestRun xmlns:x=\"{ns}\"><x:ResultSummary outcome=\"NotExecuted\"><x:Counters total=\"0\" executed=\"0\" passed=\"0\" failed=\"0\" /></x:ResultSummary></x:TestRun>";
        check(DotnetTrxInventory.Parse(namespacePrefix).Outcome == "NotExecuted", "valid prefixed TRX and no-tests outcome are accepted");

        var badCases = new (string Description, string Xml)[]
        {
            ("unclosed root", "<TestRun>"),
            ("negative counter", Trx(minimal.Replace("total='3'", "total='-1'"))),
            ("non-numeric counter", Trx(minimal.Replace("total='3'", "total='x'"))),
            ("duplicate counter attribute", Trx(minimal.Replace("total='3'", "total='3' total='3'"))),
            ("unknown counter attribute", Trx(minimal.Replace("/>", " unknown='1'/>"))),
            ("duplicate counters", Trx(counters + counters)),
            ("duplicate root", Trx(counters) + Trx(counters)),
            ("benign DOCTYPE", "<!DOCTYPE TestRun>" + Trx(minimal)),
            ("external entity DOCTYPE",
                "<!DOCTYPE TestRun [<!ENTITY x SYSTEM 'file:///etc/passwd'>]><TestRun xmlns=\"" + ns + "\"><ResultSummary outcome=\"&x;\"><Counters total=\"0\" /></ResultSummary></TestRun>"),
            ("unsupported namespace",
                "<TestRun xmlns=\"urn:unsupported\"><ResultSummary outcome=\"Completed\"><Counters total=\"0\" /></ResultSummary></TestRun>"),
            ("duplicate ResultSummary summarySeen only",
                Trx(minimal).Replace("</ResultSummary></TestRun>",
                    "</ResultSummary><ResultSummary outcome=\"Completed\"/></TestRun>", StringComparison.Ordinal)),
            ("Counters under non-summary parent",
                $"<TestRun xmlns=\"{ns}\"><ResultSummary outcome=\"Completed\"/><Other>{minimal}</Other></TestRun>")
        };
        foreach (var (description, bad) in badCases)
        {
            try
            {
                _ = DotnetTrxInventory.Parse(bad);
                check(false, "malformed or unsafe TRX is rejected: " + description);
            }
            catch (FormatException)
            {
                check(true, "malformed or unsafe TRX is rejected: " + description);
            }
        }

        var baseXml = Trx(minimal);
        const string trxSuffix = "</TestRun>";
        string PadCharacters(int length) =>
            baseXml[..^trxSuffix.Length] + new string(' ', length - baseXml.Length) + trxSuffix;
        string PadUtf8Bytes(int extraBytes)
        {
            var payload = baseXml[..^trxSuffix.Length];
            var target = DotnetTrxInventory.MaximumInputCharacters - Encoding.UTF8.GetByteCount(payload + trxSuffix) + extraBytes;
            return payload + new string('é', target / 2) + (target % 2 == 1 ? " " : string.Empty) + trxSuffix;
        }

        var charBoundaryAccept = PadCharacters(DotnetTrxInventory.MaximumInputCharacters);
        check(charBoundaryAccept.Length == DotnetTrxInventory.MaximumInputCharacters &&
              DotnetTrxInventory.Parse(charBoundaryAccept).Outcome == "Completed",
            "exact MaximumInputCharacters boundary is accepted");
        var charBoundaryReject = PadCharacters(DotnetTrxInventory.MaximumInputCharacters + 1);
        var charBoundaryRejected = false;
        try { _ = DotnetTrxInventory.Parse(charBoundaryReject); }
        catch (FormatException) { charBoundaryRejected = true; }
        check(charBoundaryReject.Length == DotnetTrxInventory.MaximumInputCharacters + 1 && charBoundaryRejected,
            "character count one above MaximumInputCharacters is rejected");
        var utf8BoundaryAccept = PadUtf8Bytes(0);
        check(Encoding.UTF8.GetByteCount(utf8BoundaryAccept) == DotnetTrxInventory.MaximumInputCharacters &&
              utf8BoundaryAccept.Length <= DotnetTrxInventory.MaximumInputCharacters &&
              DotnetTrxInventory.Parse(utf8BoundaryAccept).Outcome == "Completed",
            "exact UTF-8 byte boundary is accepted");
        var utf8BoundaryReject = PadUtf8Bytes(1);
        var utf8BoundaryRejected = false;
        try { _ = DotnetTrxInventory.Parse(utf8BoundaryReject); }
        catch (FormatException) { utf8BoundaryRejected = true; }
        check(Encoding.UTF8.GetByteCount(utf8BoundaryReject) == DotnetTrxInventory.MaximumInputCharacters + 1 &&
              utf8BoundaryReject.Length < DotnetTrxInventory.MaximumInputCharacters && utf8BoundaryRejected,
            "UTF-8 byte count one above MaximumInputCharacters is rejected");

        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await BridgeCommand.RunAsync(["inventory", "dotnet-trx"], new StringReader(Trx(minimal +
            "<Output><Message>secret</Message><StackTrace>Tests/private</StackTrace></Output>" +
            "<ResultFiles><ResultFile path='secret'/></ResultFiles>").Replace("<ResultSummary",
                "<Results><UnitTestResult testName='secret'/></Results><ResultSummary")), true, output, error);
        check(code == 0 && error.ToString().Length == 0 && System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse(output.ToString()),
            System.Text.Json.Nodes.JsonNode.Parse("""{"outcome":"Completed","counters":{"total":3,"executed":2,"passed":1,"failed":1}}""")),
            "stdin route emits summary JSON for a supplied receipt");
        using var badOutput = new StringWriter();
        using var badError = new StringWriter();
        code = await BridgeCommand.RunAsync(["inventory", "dotnet-trx"], new StringReader("<bad"), true, badOutput, badError);
        check(code == 2 && badOutput.ToString().Length == 0 && badError.ToString() == "Invalid .NET test receipt inventory input." + Environment.NewLine,
            "invalid receipt produces generic failure and no partial JSON");

        foreach (var (capture, redirected) in new[]
        {
            (Trx(minimal), false),
            (Trx(minimal).Replace("Completed", "secret/path"), true)
        })
        {
            using var rejected = new StringWriter();
            using var diagnostic = new StringWriter();
            code = await BridgeCommand.RunAsync(["inventory", "dotnet-trx"], new StringReader(capture),
                redirected, rejected, diagnostic);
            check(code == 2 && rejected.ToString().Length == 0 && diagnostic.ToString().Length > 0 &&
                !diagnostic.ToString().Contains("secret", StringComparison.Ordinal), "reject unsafe or missing stdin without disclosure");
        }

        using var oversizedOutput = new StringWriter();
        using var oversizedError = new StringWriter();
        code = await BridgeCommand.RunAsync(["inventory", "dotnet-trx"],
            new StringReader(PadCharacters(DotnetTrxInventory.MaximumInputCharacters + 1)),
            true, oversizedOutput, oversizedError);
        check(code == 2 && oversizedOutput.ToString().Length == 0 &&
              oversizedError.ToString() == "Test receipt inventory input exceeds the size limit." + Environment.NewLine,
            "oversized receipt reports the exact configured size diagnostic without output");

        using var boundaryOutput = new StringWriter();
        using var boundaryError = new StringWriter();
        code = await BridgeCommand.RunAsync(["inventory", "dotnet-trx"], new StringReader(charBoundaryAccept),
            true, boundaryOutput, boundaryError);
        check(code == 0 && boundaryError.ToString().Length == 0 &&
              System.Text.Json.Nodes.JsonNode.DeepEquals(
                  System.Text.Json.Nodes.JsonNode.Parse(boundaryOutput.ToString()),
                  System.Text.Json.Nodes.JsonNode.Parse("""{"outcome":"Completed","counters":{"total":3,"executed":2,"passed":1,"failed":1}}""")),
            "exact MaximumInputCharacters receipt is accepted through stdin");

        using var helpOutput = new StringWriter();
        using var helpError = new StringWriter();
        check(await BridgeCommand.RunAsync(["inventory", "dotnet-trx", "--help"], new StringReader(""), true, helpOutput, helpError) == 0 &&
              helpOutput.ToString().Contains("dotnet-trx", StringComparison.Ordinal), "new route has scoped help");
    }
}
