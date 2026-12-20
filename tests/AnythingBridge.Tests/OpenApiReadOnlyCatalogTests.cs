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
        Check(parsed.Trust == "inventory-only" && parsed.NeedsReview, "inventory requires review and grants no authority");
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
