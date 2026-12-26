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

        const string parameterFixture = """{"openapi":"3.1.0","info":{"title":"fixture","version":"1"},"paths":{"/items/{id}":{"parameters":[{"name":"id","in":"path","schema":{"type":"string","format":"uuid","description":"identifier","enum":["one"]}},{"name":"tenant","in":"query","required":false,"schema":{"type":"string"}}],"get":{"operationId":"getItem","summary":"Read item","parameters":[{"name":"id","in":"path","required":true,"schema":{"type":"string"}},{"name":"page","in":"query","required":false,"schema":{"type":"integer","format":"int32","enum":[1,2]}},{"name":"sort","in":"query","required":false,"schema":{"type":"string"}},{"name":"sort","in":"query","required":true,"schema":{"type":"string"}},{"name":"authorization","in":"header","required":true,"schema":{"type":"string"}},{"name":"unmodeledRequired","in":"query","required":"true","schema":{"type":"boolean"}}],"responses":{"200":{"description":"Item"}}}}}}""";
        var parameters = OpenApiReadOnlyCatalog.Parse(parameterFixture);
        Check(parameters.IsValid && parameters.ParameterMetadata is not null,
            "simple path and query declarations produce catalog-level parameter metadata");
        Check(parameters.Operations[0] == new OpenApiReadOnlyOperation("/items/{id}", "getItem", "Read item"),
            "parameter metadata does not change the three-field operation record");
        var parameterProjection = parameters.ParameterMetadata!["getItem"];
        Check(parameterProjection.PathItem.Parameters.SequenceEqual([
                new OpenApiReadOnlyParameter("id", "path", "string", null),
                new OpenApiReadOnlyParameter("tenant", "query", "string", false)]) &&
              parameterProjection.Operation.Parameters.SequenceEqual([
                new OpenApiReadOnlyParameter("id", "path", "string", true),
                new OpenApiReadOnlyParameter("page", "query", "integer", false)]),
            "path-item and operation scopes retain explicit scalar fields without inferring path required");
        Check(parameterProjection.Operation.AmbiguousCount == 2 && parameterProjection.Operation.OmittedCount == 2,
            "duplicate declarations are reported as ambiguous and headers or unmodeled required values as omitted");
        Check(parameters.Trust == "inventory-only" && parameters.NeedsReview,
            "parameter metadata preserves review-only trust and grants no authority");

        using (var parameterOutput = new StringWriter())
        {
            var exitCode = BridgeCommand.RunOfflineInventoryAsync("openapi", new StringReader(parameterFixture), parameterOutput, TextWriter.Null)
                .GetAwaiter().GetResult();
            Check(exitCode == 0, "offline CLI accepts simple parameter metadata");
            using var parameterDocument = JsonDocument.Parse(parameterOutput.ToString());
            var parameterResult = parameterDocument.RootElement;
            var parameterOperations = parameterResult.GetProperty("operations");
            var parameterJson = parameterResult.GetProperty("parameterMetadata").GetProperty("getItem");
            var operationJson = parameterOperations[0];
            var pathItemJson = parameterJson.GetProperty("pathItem");
            var operationScopeJson = parameterJson.GetProperty("operation");
            var projectedParameters = pathItemJson.GetProperty("parameters").EnumerateArray()
                .Concat(operationScopeJson.GetProperty("parameters").EnumerateArray()).ToArray();
            Check(operationJson.EnumerateObject().Count() == 3 &&
                  !operationJson.TryGetProperty("parameters", out _),
                "parameter projection stays at catalog level and leaves operation JSON at three keys");
            Check(projectedParameters.Length == 4 && projectedParameters.All(parameter => parameter.EnumerateObject().Count() == 4) &&
                  projectedParameters.All(parameter => !parameter.TryGetProperty("format", out _) && !parameter.TryGetProperty("enum", out _)) &&
                  !parameterOutput.ToString().Contains("authorization", StringComparison.Ordinal),
                "projection exposes only name, location, scalar type and required while omitting headers and schema extras");
            Check(operationScopeJson.GetProperty("ambiguousCount").GetInt32() == 2 &&
                  operationScopeJson.GetProperty("omittedCount").GetInt32() == 2 &&
                  parameterResult.GetProperty("trust").GetString() == "inventory-only" &&
                  parameterResult.GetProperty("needsReview").GetBoolean(),
                "CLI reports parameter ambiguity and omission without changing inventory-only review status");
        }

        const string malformedLatePathParameters = """{"openapi":"3.1.0","paths":{"/items":{"get":{"operationId":"listItems","summary":"List items"},"parameters":[null]}}}""";
        var malformedParameters = OpenApiReadOnlyCatalog.Parse(malformedLatePathParameters);
        Check(!malformedParameters.IsValid && malformedParameters.Errors.SequenceEqual(["unsupported path parameters"]) &&
              malformedParameters.Operations.Count == 0 && malformedParameters.ParameterMetadata is null,
            "malformed path-item parameters after GET are rejected without exposing a partial inventory");

        const string headerOnlyFixture = """{"openapi":"3.1.0","info":{"title":"fixture","version":"1"},"paths":{"/headers":{"get":{"operationId":"headersOnly","summary":"Read headers fixture","parameters":[{"name":"x-trace","in":"header","required":false,"schema":{"type":"string"}}],"responses":{"200":{"description":"Fixture"}}}}}}""";
        var headersOnly = OpenApiReadOnlyCatalog.Parse(headerOnlyFixture);
        Check(headersOnly.IsValid && headersOnly.ParameterMetadata is not null &&
              headersOnly.ParameterMetadata["headersOnly"].Operation.Parameters.Count == 0 &&
              headersOnly.ParameterMetadata["headersOnly"].Operation.OmittedCount == 1,
            "header-only declarations are visible as omitted without projecting header details");

        const string noParameterFixture = """{"openapi":"3.1.0","info":{"title":"fixture","version":"1"},"paths":{"/items":{"get":{"operationId":"listItems","summary":"List items","responses":{"200":{"description":"Items"}}}}}}""";
        using (var noParameterOutput = new StringWriter())
        {
            var exitCode = BridgeCommand.RunOfflineInventoryAsync("openapi", new StringReader(noParameterFixture), noParameterOutput, TextWriter.Null)
                .GetAwaiter().GetResult();
            Check(exitCode == 0, "offline CLI accepts a GET operation without parameter metadata");
            using var noParameterDocument = JsonDocument.Parse(noParameterOutput.ToString());
            Check(!noParameterDocument.RootElement.TryGetProperty("parameterMetadata", out _),
                "catalog JSON omits the optional projection when no parameter metadata exists");
        }
        return count;
    }
}
