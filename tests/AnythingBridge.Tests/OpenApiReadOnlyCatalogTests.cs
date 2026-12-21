using System.Text.Json;
using AnythingBridge;

namespace AnythingBridge.Tests;

/// <summary>Deterministic fixture checks. Call Run() from the repository's executable test harness when integrating.</summary>
public static class OpenApiReadOnlyCatalogTests
{
    public static int Run()
    {
        var count = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("OpenAPI catalog check failed: " + message);
            count++;
        }

        const string fixture = """{"openapi":"3.1.0","info":{"title":"fixture","version":"1"},"paths":{"/items/{id}":{"get":{"operationId":"getItem","summary":"Read item","parameters":[{"name":"id","in":"path","required":true,"schema":{"type":"string"}}],"responses":{"200":{"description":"Item"}}},"post":{"operationId":"ignored"}}}}""";
        var parsed = OpenApiReadOnlyCatalog.Parse(fixture);
        Check(parsed.IsValid && parsed.Operations.Count == 1, "only GET metadata is inventoried");
        Check(parsed.Operations[0] == new OpenApiReadOnlyOperation("/items/{id}", "getItem", "Read item"), "fixture metadata is deterministic");
        Check(parsed.OmittedNonGetOperationCount == 1, "POST declaration is counted without inventorying its metadata");
        Check(parsed.Trust == "inventory-only" && parsed.NeedsReview, "inventory requires review and grants no authority");
        Check(OpenApiReadOnlyCatalog.Parse("not json").OmittedNonGetOperationCount == 0, "invalid results report no omitted operations");

        const string getOnlyFixture = """{"openapi":"3.1.0","info":{"title":"fixture","version":"1"},"paths":{"/items/{id}":{"get":{"operationId":"getItem","summary":"Read item","parameters":[{"name":"id","in":"path","required":true,"schema":{"type":"string"}}],"responses":{"200":{"description":"Item"}}}}}}""";
        const string allMethodsFixture = """{"openapi":"3.1.0","info":{"title":"fixture","version":"1","post":{"patch":null}},"paths":{"/items/{id}":{"get":{"operationId":"getItem","summary":"Read item","parameters":[{"name":"id","in":"path","required":true,"schema":{"type":"string"}}],"responses":{"200":{"description":"Item"}}},"put":null,"post":false,"delete":[],"options":"unvalidated","head":42,"patch":{},"trace":{"operationId":"hidden","summary":"Hidden"}},"/other":{"put":null,"parameters":[],"summary":"path metadata","description":"not an operation"}}}""";
        var getOnly = OpenApiReadOnlyCatalog.Parse(getOnlyFixture);
        var allMethods = OpenApiReadOnlyCatalog.Parse(allMethodsFixture);
        Check(getOnly.IsValid && allMethods.IsValid && allMethods.OmittedNonGetOperationCount == 8,
            "all recognized non-GET declarations are counted across path items while other metadata is ignored");
        Check(allMethods.Operations.SequenceEqual(getOnly.Operations) && allMethods.Operations.Count == 1,
            "non-GET operation bodies are skipped and the GET inventory is unchanged");

        using (var cliOutput = new StringWriter())
        {
            var exitCode = BridgeCommand.RunOfflineInventoryAsync("openapi", new StringReader(allMethodsFixture), cliOutput, TextWriter.Null)
                .GetAwaiter().GetResult();
            Check(exitCode == 0, "offline OpenAPI inventory accepts skipped non-GET bodies");
            using var cliDocument = JsonDocument.Parse(cliOutput.ToString());
            var cliResult = cliDocument.RootElement;
            var cliOperations = cliResult.GetProperty("operations");
            Check(cliResult.GetProperty("omittedNonGetOperationCount").GetInt32() == 8,
                "CLI JSON exposes the additive camel-case omitted count");
            Check(cliResult.GetProperty("trust").GetString() == "inventory-only" && cliResult.GetProperty("needsReview").GetBoolean(),
                "CLI JSON retains inventory-only trust and review status");
            Check(cliOperations.GetArrayLength() == 1 &&
                  cliOperations[0].EnumerateObject().Count() == 3 &&
                  cliOperations[0].GetProperty("path").GetString() == "/items/{id}" &&
                  cliOperations[0].GetProperty("operationId").GetString() == "getItem" &&
                  cliOperations[0].GetProperty("summary").GetString() == "Read item",
                "CLI JSON keeps the original GET-only operation shape without non-GET details");
        }
        Check(!OpenApiReadOnlyCatalog.Parse("not json").IsValid, "malformed JSON rejected");
        Check(!OpenApiReadOnlyCatalog.Parse("{} ").IsValid, "missing OpenAPI version rejected");
        Check(!OpenApiReadOnlyCatalog.Parse(fixture.Replace("3.1.0", "2.0.0", StringComparison.Ordinal)).IsValid, "Swagger rejected");
        Check(!OpenApiReadOnlyCatalog.Parse(fixture.Replace("\"openapi\":\"3.1.0\"", "\"openapi\":\"3.1.0\",\"servers\":[{\"url\":\"https://example.invalid\"}]", StringComparison.Ordinal)).IsValid,
            "server declarations rejected without contacting them");
        Check(!OpenApiReadOnlyCatalog.Parse(fixture.Replace("\"type\":\"string\"", "\"$ref\":\"https://example.invalid/schema\"", StringComparison.Ordinal)).IsValid,
            "external references rejected");
        Check(!OpenApiReadOnlyCatalog.Parse(fixture.Replace("\"type\":\"string\"", "\"type\":\"object\"", StringComparison.Ordinal)).IsValid,
            "unsupported object schema rejected");
        Check(!OpenApiReadOnlyCatalog.Parse(fixture.Replace("\"operationId\":\"getItem\"", "\"operationId\":\"\"", StringComparison.Ordinal)).IsValid,
            "empty operation identifiers rejected");
        Check(!OpenApiReadOnlyCatalog.Parse(fixture.Replace("\"get\":{", "\"get\":{\"security\":[],", StringComparison.Ordinal)).IsValid,
            "unmodeled security metadata rejected");
        Check(!OpenApiReadOnlyCatalog.Parse(new string(' ', OpenApiReadOnlyCatalog.MaximumDocumentBytes + 1)).IsValid,
            "oversized document rejected before parsing");
        return count;
    }
}
