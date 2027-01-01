using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using AnythingBridge;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class StreamableHttpSdkIntegrationTests
{
    private const string InvalidArgumentsError =
        "This tool takes no arguments. The repository is fixed by the local operator.";
    private const string BusyError = "Another repository metadata request is already running.";

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        var root = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "streamable-http-sdk-" + Guid.NewGuid().ToString("N"))));
        var grantsPath = Path.Combine(root, "http-clients.json");
        var tokenA = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tokenB = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var digestA = ScopedHttp.TokenDigest(tokenA)!;
        var digestB = ScopedHttp.TokenDigest(tokenB)!;
        await WriteGrantsAsync(grantsPath, ("sdk-client-a", tokenA), ("sdk-client-b", tokenB));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var grants = new HttpClientGrants(grantsPath, TimeProvider.System);
        var backendEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBackend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdNextDispatch = 0;
        var dispatches = 0;
        async Task<int> ReadAsync(TextWriter output, CancellationToken cancellation)
        {
            var invocation = Interlocked.Increment(ref dispatches);
            if (Interlocked.Exchange(ref holdNextDispatch, 0) == 1)
            {
                backendEntered.TrySetResult(true);
                await releaseBackend.Task.WaitAsync(cancellation);
            }

            // Markers identify deterministic dispatch order, not a mapping of
            // bearer credentials to arbitrary caller identities or repositories.
            await output.WriteAsync(JsonSerializer.Serialize(new { marker = $"dispatch-{invocation:D2}" }));
            return 0;
        }

        var port = GetFreePort();
        var endpoint = new Uri($"http://127.0.0.1:{port}/mcp");
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = ScopedHttp.RunAsync(port, grants.AllowsAsync, ReadAsync, token,
            afterStarted: () => { started.TrySetResult(true); return Task.CompletedTask; });
        using var handlerA = new RecordingHandler(endpoint, digestA);
        using var handlerB = new RecordingHandler(endpoint, digestB);
        using var httpA = new HttpClient(handlerA, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var httpB = new HttpClient(handlerB, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            await started.Task.WaitAsync(token);
            {
                await using var transportA = new HttpClientTransport(CreateTransportOptions(endpoint, tokenA), httpA);
                await using var clientA = await McpClient.CreateAsync(transportA, cancellationToken: token);
                await using var transportB = new HttpClientTransport(CreateTransportOptions(endpoint, tokenB), httpB);
                await using var clientB = await McpClient.CreateAsync(transportB, cancellationToken: token);
                Task<CallToolResult>? heldA = null;
                try
                {
                    check(clientA.ServerInfo is { Name: "Anything Bridge", Version: "0.1.0" } &&
                          clientB.ServerInfo is { Name: "Anything Bridge", Version: "0.1.0" } &&
                          handlerA.ResponseCount > 0 && handlerB.ResponseCount > 0,
                        "both independent official SDK clients negotiate the real Anything Bridge server");
                    var toolsA = await clientA.ListToolsAsync(cancellationToken: token);
                    var toolsB = await clientB.ListToolsAsync(cancellationToken: token);
                    check(HasFixedReadOnlyTool(toolsA) && HasFixedReadOnlyTool(toolsB) &&
                          Volatile.Read(ref dispatches) == 0,
                        "both SDK clients list exactly the existing argument-free read-only tool without dispatch");

                    var firstA = await clientA.CallToolAsync(ScopedStdio.ToolName, cancellationToken: token);
                    check(IsMarker(firstA, "dispatch-01") && Volatile.Read(ref dispatches) == 1,
                        "SDK client A receives its first synthetic marker through the real endpoint");
                    var firstB = await clientB.CallToolAsync(ScopedStdio.ToolName, cancellationToken: token);
                    check(IsMarker(firstB, "dispatch-02") && Volatile.Read(ref dispatches) == 2,
                        "independent SDK client B receives a distinct synthetic marker through the same endpoint");

                    var beforeInvalid = handlerA.StatusCount(HttpStatusCode.OK);
                    var invalid = await clientA.CallToolAsync(ScopedStdio.ToolName,
                        new Dictionary<string, object?> { ["unexpected"] = true }, cancellationToken: token);
                    check(IsToolError(invalid, InvalidArgumentsError) && Volatile.Read(ref dispatches) == 2 &&
                          handlerA.StatusCount(HttpStatusCode.OK) == beforeInvalid + 1,
                        "SDK unexpected arguments reach real HTTP and return exact denial without dispatch");

                    Interlocked.Exchange(ref holdNextDispatch, 1);
                    heldA = clientA.CallToolAsync(ScopedStdio.ToolName, cancellationToken: token).AsTask();
                    await backendEntered.Task.WaitAsync(token);
                    check(!heldA.IsCompleted && Volatile.Read(ref dispatches) == 3,
                        "A is held live inside the inert backend callback");

                    var beforeBusy = handlerB.StatusCount(HttpStatusCode.OK);
                    var busyB = await clientB.CallToolAsync(ScopedStdio.ToolName, cancellationToken: token);
                    check(IsToolError(busyB, BusyError) && Volatile.Read(ref dispatches) == 3 &&
                          handlerB.StatusCount(HttpStatusCode.OK) == beforeBusy + 1 && !heldA.IsCompleted,
                        "B receives the exact existing busy result while A holds the backend gate");

                    var sameClientDenied = await IsActualStatusAsync(
                        () => clientA.CallToolAsync(ScopedStdio.ToolName, cancellationToken: token).AsTask(),
                        handlerA, HttpStatusCode.TooManyRequests);
                    check(sameClientDenied && Volatile.Read(ref dispatches) == 3 && !heldA.IsCompleted,
                        "a concurrent POST through the same SDK client gets actual HTTP 429 without dispatch");

                    releaseBackend.TrySetResult(true);
                    var completedA = await heldA.WaitAsync(token);
                    check(IsMarker(completedA, "dispatch-03") && Volatile.Read(ref dispatches) == 3,
                        "releasing A completes only its held synthetic dispatch");

                    // Both existing SDK client objects remain alive; the
                    // production grant-file reader reopens the replaced file.
                    await WriteGrantsAsync(grantsPath, ("sdk-client-b", tokenB));
                    var aListDenied = await IsActualStatusAsync(
                        () => clientA.ListToolsAsync(cancellationToken: token).AsTask(),
                        handlerA, HttpStatusCode.Unauthorized);
                    var aCallDenied = await IsActualStatusAsync(
                        () => clientA.CallToolAsync(ScopedStdio.ToolName, cancellationToken: token).AsTask(),
                        handlerA, HttpStatusCode.Unauthorized);
                    check(aListDenied && aCallDenied && Volatile.Read(ref dispatches) == 3 &&
                          handlerA.BearerChallengeCount == 2,
                        "revoked A's existing SDK client gets real HTTP 401 for list and call without dispatch");

                    var stillAuthorizedTools = await clientB.ListToolsAsync(cancellationToken: token);
                    var stillAuthorizedB = await CallAfterPostAdmissionAsync(clientB, token,
                        expectedDispatches: 3, () => Volatile.Read(ref dispatches));
                    check(HasFixedReadOnlyTool(stillAuthorizedTools) && IsMarker(stillAuthorizedB, "dispatch-04") &&
                          Volatile.Read(ref dispatches) == 4 && handlerB.StatusCount(HttpStatusCode.Unauthorized) == 0,
                        "B retains its tool and completes exactly one fresh dispatch after A is revoked");
                }
                finally
                {
                    // Release before either SDK client is disposed, including
                    // assertion failures while A is held in the server.
                    releaseBackend.TrySetResult(true);
                    if (heldA is not null)
                    {
                        try { await heldA.WaitAsync(TimeSpan.FromSeconds(5)); }
                        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or TimeoutException) { }
                    }
                }
            }

            check(handlerA.HasOnlyExpectedWireProfile && handlerB.HasOnlyExpectedWireProfile,
                "both actual SDK transports used loopback POST, their own bearer, and no Origin/cookie/session headers");
        }
        finally
        {
            releaseBackend.TrySetResult(true);
            await deadline.CancelAsync();
            await server.WaitAsync(TimeSpan.FromSeconds(5));
            CryptographicOperations.ZeroMemory(digestA);
            CryptographicOperations.ZeroMemory(digestB);
        }
    }

    private static HttpClientTransportOptions CreateTransportOptions(Uri endpoint, string token) => new()
    {
        Endpoint = endpoint,
        TransportMode = HttpTransportMode.StreamableHttp,
        EnableStandaloneGetStream = false,
        OAuth = null,
        AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token }
    };

    private static bool HasFixedReadOnlyTool(IList<McpClientTool> tools)
    {
        if (tools.Count != 1)
            return false;
        var tool = tools[0].ProtocolTool;
        var schema = tool.InputSchema;
        return tool.Name == ScopedStdio.ToolName &&
               tool.Description == "Read metadata for the one GitHub.com repository selected by the local operator." &&
               schema.ValueKind == JsonValueKind.Object && schema.EnumerateObject().Count() == 2 &&
               schema.TryGetProperty("type", out var type) && type.GetString() == "object" &&
               schema.TryGetProperty("properties", out var properties) &&
               properties.ValueKind == JsonValueKind.Object && !properties.EnumerateObject().Any() &&
               !schema.TryGetProperty("required", out _) &&
               tool.Annotations is { ReadOnlyHint: true, DestructiveHint: false, IdempotentHint: true, OpenWorldHint: true } &&
               tool.OutputSchema is null;
    }

    private static bool ExactMarker(JsonElement element, string marker) =>
        element.ValueKind == JsonValueKind.Object && element.EnumerateObject().Count() == 1 &&
        element.TryGetProperty("marker", out var value) &&
        value.ValueKind == JsonValueKind.String && value.GetString() == marker;

    private static bool IsMarker(CallToolResult result, string marker)
    {
        var text = SingleText(result);
        if (result.IsError is true || text is null ||
            result.StructuredContent is not { } structured || !ExactMarker(structured, marker))
            return false;
        using var document = JsonDocument.Parse(text);
        return ExactMarker(document.RootElement, marker);
    }

    private static bool IsToolError(CallToolResult result, string expected) =>
        result.IsError is true && result.StructuredContent is null && SingleText(result) == expected;

    private static string? SingleText(CallToolResult result) =>
        result.Content is { Count: 1 } content && content[0] is TextContentBlock text ? text.Text : null;

    private static async Task<bool> IsActualStatusAsync(Func<Task> request, RecordingHandler handler, HttpStatusCode expected)
    {
        var before = handler.StatusCount(expected);
        try { await request(); }
        catch (HttpRequestException exception)
        {
            return exception.StatusCode == expected && handler.StatusCount(expected) == before + 1;
        }
        return false;
    }

    private static async Task<CallToolResult> CallAfterPostAdmissionAsync(McpClient client,
        CancellationToken token, int expectedDispatches, Func<int> dispatchCount)
    {
        var wait = Stopwatch.StartNew();
        while (true)
        {
            try { return await client.CallToolAsync(ScopedStdio.ToolName, cancellationToken: token); }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.TooManyRequests &&
                wait.Elapsed < TimeSpan.FromSeconds(3))
            {
                if (dispatchCount() != expectedDispatches)
                    throw new InvalidOperationException("HTTP 429 followed an unexpected synthetic dispatch.", error);
                await Task.Delay(25, token);
            }
        }
    }

    private static async Task WriteGrantsAsync(string path, params (string Id, string Token)[] clients)
    {
        var expiry = DateTime.UtcNow.AddMinutes(10).ToString("O", CultureInfo.InvariantCulture);
        var entries = clients.Select(client => new
        {
            id = client.Id,
            tokenDigest = Convert.ToHexString(ScopedHttp.TokenDigest(client.Token)!),
            expiresUtc = expiry
        }).ToArray();
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new { version = 1, clients = entries }));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temporary, path, overwrite: true);
    }

    private sealed class RecordingHandler : DelegatingHandler
    {
        private readonly Uri _endpoint;
        private readonly byte[] _expectedDigest;
        private readonly ConcurrentDictionary<HttpStatusCode, int> _statuses = new();
        private int _exactEndpoint = 1;
        private int _exactBearer = 1;
        private int _postOnly = 1;
        private int _noOriginOrCookie = 1;
        private int _noSessionRequest = 1;
        private int _noSessionResponse = 1;
        private int _responseCount;
        private int _bearerChallengeCount;

        internal RecordingHandler(Uri endpoint, byte[] expectedDigest) : base(new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false
        })
        {
            _endpoint = endpoint;
            _expectedDigest = (byte[])expectedDigest.Clone();
        }

        internal int StatusCount(HttpStatusCode status) => _statuses.TryGetValue(status, out var count) ? count : 0;
        internal int ResponseCount => Volatile.Read(ref _responseCount);
        internal int BearerChallengeCount => Volatile.Read(ref _bearerChallengeCount);
        internal bool HasOnlyExpectedWireProfile =>
            Volatile.Read(ref _exactEndpoint) == 1 && Volatile.Read(ref _exactBearer) == 1 &&
            Volatile.Read(ref _postOnly) == 1 && Volatile.Read(ref _noOriginOrCookie) == 1 &&
            Volatile.Read(ref _noSessionRequest) == 1 && Volatile.Read(ref _noSessionResponse) == 1 &&
            ResponseCount > 0;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri != _endpoint || !_endpoint.IsLoopback)
            {
                Interlocked.Exchange(ref _exactEndpoint, 0);
                throw new InvalidOperationException("The SDK fixture attempted an unexpected endpoint.");
            }
            if (request.Method != HttpMethod.Post)
                Interlocked.Exchange(ref _postOnly, 0);
            var authorization = request.Headers.Authorization;
            var actualDigest = string.Equals(authorization?.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
                ? ScopedHttp.TokenDigest(authorization?.Parameter) : null;
            try
            {
                if (actualDigest is null || !CryptographicOperations.FixedTimeEquals(actualDigest, _expectedDigest))
                {
                    Interlocked.Exchange(ref _exactBearer, 0);
                    throw new InvalidOperationException("The SDK fixture attempted an unexpected credential.");
                }
            }
            finally
            {
                if (actualDigest is not null)
                    CryptographicOperations.ZeroMemory(actualDigest);
            }
            if (request.Headers.Contains("Origin") || request.Headers.Contains("Cookie"))
                Interlocked.Exchange(ref _noOriginOrCookie, 0);
            if (request.Headers.Contains("Mcp-Session-Id"))
                Interlocked.Exchange(ref _noSessionRequest, 0);

            // Observe the actual HTTP response; never synthesize or replace
            // one, and do not inspect/store request or response bodies.
            var response = await base.SendAsync(request, token).ConfigureAwait(false);
            if (response.Headers.Contains("Mcp-Session-Id"))
                Interlocked.Exchange(ref _noSessionResponse, 0);
            if (response.StatusCode == HttpStatusCode.Unauthorized &&
                response.Headers.WwwAuthenticate.Any(value => string.Equals(value.Scheme, "Bearer",
                    StringComparison.OrdinalIgnoreCase)))
                Interlocked.Increment(ref _bearerChallengeCount);
            _statuses.AddOrUpdate(response.StatusCode, 1, static (_, count) => count + 1);
            Interlocked.Increment(ref _responseCount);
            return response;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                CryptographicOperations.ZeroMemory(_expectedDigest);
            base.Dispose(disposing);
        }
    }
}
