using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AnythingBridge;

internal static class ReviewedOpenApiCommands
{
    internal const string Usage =
        "Usage: openapi review <absolute-spec-file> <operation-id> <pinned-loopback-origin> <allowed-fields-csv> <absolute-contract-file> --confirm | " +
        "openapi grant <absolute-contract-file> <absolute-grant-file> <expiry-utc-Z> --confirm | " +
        "openapi revoke <absolute-grant-file> --confirm | openapi call <absolute-contract-file> <absolute-grant-file> < JSON-on-stdin";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static async Task<int> RunAsync(
        string[] args,
        TextReader input,
        bool inputIsRedirected,
        TextWriter output,
        TextWriter error,
        TimeProvider? clock = null,
        CancellationToken cancellationToken = default)
    {
        clock ??= TimeProvider.System;
        try
        {
            if (args is ["review", var reviewSpecPath, var operationId, var origin, var fieldsText, var reviewContractPath, "--confirm"])
            {
                if (!TryDistinctPaths(reviewSpecPath, true, reviewContractPath, false,
                        out var canonicalSpec, out var canonicalContract) || !TryParseFields(fieldsText, out var fields))
                    return await UsageErrorAsync(error);
                var bytes = await OpenApiLocalFiles.ReadBoundedAsync(canonicalSpec,
                    OpenApiReadOnlyCatalog.MaximumDocumentBytes, cancellationToken);
                if (!ReviewedOpenApiContractStore.TryReview(canonicalSpec, bytes, operationId, origin, fields,
                        clock.GetUtcNow(), out var contract) || contract is null)
                    return await FailureAsync(error, 2);
                await OpenApiLocalFiles.WriteAtomicAsync(canonicalContract,
                    ReviewedOpenApiContractStore.Serialize(contract), overwrite: true, cancellationToken);
                await output.WriteLineAsync(JsonSerializer.Serialize(contract, JsonOptions));
                return 0;
            }

            if (args is ["grant", var grantContractPath, var newGrantPath, var expiryText, "--confirm"])
            {
                if (!TryDistinctPaths(grantContractPath, true, newGrantPath, false,
                        out var canonicalContract, out var canonicalGrant) || !TryUtcExpiry(expiryText, out var expiry))
                    return await UsageErrorAsync(error);
                var contract = await ReviewedOpenApiContractStore.ReadCurrentAsync(canonicalContract, cancellationToken);
                if (contract is null) return await FailureAsync(error, 2);
                await OpenApiExecutionGrants.CreateAsync(canonicalGrant, contract, expiry,
                    clock.GetUtcNow(), cancellationToken);
                await output.WriteLineAsync("Reviewed OpenAPI operation granted.");
                return 0;
            }

            if (args is ["revoke", var revokeGrantPath, "--confirm"])
            {
                if (!OpenApiLocalFiles.TryGetCanonicalPath(revokeGrantPath, mustExist: true, out var canonicalGrant) ||
                    !await OpenApiExecutionGrants.RevokeAsync(canonicalGrant, clock.GetUtcNow(), cancellationToken))
                    return await FailureAsync(error, 2);
                await output.WriteLineAsync("Reviewed OpenAPI grant revoked.");
                return 0;
            }

            if (args is ["call", var callContractPath, var callGrantPath] && inputIsRedirected)
            {
                if (!TryDistinctPaths(callContractPath, true, callGrantPath, true,
                        out var canonicalContract, out var canonicalGrant))
                    return await FailureAsync(error, 2);
                var chars = new char[ReviewedOpenApiContractStore.MaximumInputBytes + 1];
                var count = await input.ReadBlockAsync(chars.AsMemory(), cancellationToken);
                if (count is 0 or > ReviewedOpenApiContractStore.MaximumInputBytes)
                    return await FailureAsync(error, 2);
                var text = new string(chars, 0, count);
                var bytes = Encoding.UTF8.GetBytes(text);
                if (bytes.Length > ReviewedOpenApiContractStore.MaximumInputBytes)
                    return await FailureAsync(error, 2);
                var result = await ReviewedOpenApiExecutor.ExecuteAsync(
                    canonicalContract, canonicalGrant, bytes, clock, cancellationToken);
                if (!result.Success) return await FailureAsync(error, 1);
                await output.WriteLineAsync(result.Data.GetRawText());
                return 0;
            }

            return await UsageErrorAsync(error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (OpenApiLocalFiles.IsExpectedFailure(exception) ||
                                          exception is JsonException or InvalidDataException or
                                              System.Security.SecurityException)
        {
            return await FailureAsync(error, 1);
        }
    }

    private static bool TryDistinctPaths(
        string first,
        bool mustExistFirst,
        string second,
        bool mustExistSecond,
        out string canonicalFirst,
        out string canonicalSecond)
    {
        canonicalFirst = string.Empty;
        canonicalSecond = string.Empty;
        if (!OpenApiLocalFiles.TryGetCanonicalPath(first, mustExistFirst, out var pathA) ||
            !OpenApiLocalFiles.TryGetCanonicalPath(second, mustExistSecond, out var pathB)) return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(pathA, pathB, comparison)) return false;
        canonicalFirst = pathA;
        canonicalSecond = pathB;
        return true;
    }

    private static bool TryUtcExpiry(string value, out DateTimeOffset expiry)
    {
        expiry = default;
        return value.EndsWith('Z') && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                   DateTimeStyles.RoundtripKind, out expiry) && expiry.Offset == TimeSpan.Zero;
    }

    private static bool TryParseFields(string value, out IReadOnlyList<string> fields)
    {
        var parsed = value.Split(',', StringSplitOptions.None);
        fields = parsed;
        return parsed.Length is > 0 and <= 32 && parsed.All(field =>
            field.Length is > 0 and <= 64 && field.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.'));
    }

    private static async Task<int> UsageErrorAsync(TextWriter error)
    {
        await error.WriteLineAsync(Usage);
        return 2;
    }

    private static async Task<int> FailureAsync(TextWriter error, int exitCode)
    {
        await error.WriteLineAsync("The reviewed OpenAPI operation was denied or failed.");
        return exitCode;
    }
}
