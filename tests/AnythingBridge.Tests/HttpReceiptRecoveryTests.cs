using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class HttpReceiptRecoveryTests
{
    private const string OperationHeader = "Anything-Bridge-Operation-Id";
    private const string Denied = "The configured GitHub repository metadata operation was denied or failed.";
    private const int JsonRpcId = 7;
    private static readonly string FakeTokenA = new('A', 64);
    private static readonly string FakeTokenB = new('B', 64);
    private static readonly byte[] FakeDigestA = ScopedHttp.TokenDigest(FakeTokenA)!;
    private static readonly byte[] FakeDigestB = ScopedHttp.TokenDigest(FakeTokenB)!;

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        var fixtureRoot = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "http-receipt-fixtures")));
        var journalDirectory = Path.Combine(fixtureRoot, "journal");
        var markerPath = Path.Combine(fixtureRoot, "dispatch-markers.txt");
        var completedOperation = Guid.NewGuid();
        var interruptedOperation = Guid.NewGuid();
        var newOperation = Guid.NewGuid();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var pin = await ResolveRuntimeHostPinAsync();

        var stagePort = GetFreePort();
        var stageReadyPath = Path.Combine(fixtureRoot, "stage.ready");
        var stage = await StartFixtureProcessAsync(pin, "--http-receipt-stage-fixture",
            journalDirectory, markerPath, stageReadyPath, stagePort.ToString());
        try
        {
            await WaitForReadyAsync(stage, stageReadyPath, token);
            using var http = CreateClient();

            var completed = await CallAsync(http, stagePort, FakeTokenA, JsonRpcId,
                [completedOperation.ToString("N")], token);
            check(IsToolSuccess(completed, JsonRpcId, "stage-completed"),
                "a completed operation succeeds through the production HTTP endpoint");

            using var pendingDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            pendingDeadline.CancelAfter(TimeSpan.FromSeconds(15));
            var abandonedRequest = CallAsync(http, stagePort, FakeTokenA, JsonRpcId,
                [interruptedOperation.ToString("N")], pendingDeadline.Token);

            await stage.WaitForExitAsync(pendingDeadline.Token);
            var abandonedReturnedSuccess = false;
            try
            {
                var abandoned = await abandonedRequest.WaitAsync(pendingDeadline.Token);
                abandonedReturnedSuccess = TryGetToolText(abandoned, JsonRpcId, out var isError, out _) && !isError;
            }
            catch (HttpRequestException) when (!pendingDeadline.IsCancellationRequested) { }
            catch (IOException) when (!pendingDeadline.IsCancellationRequested) { }

            check(stage.ExitCode == 0, "the controlled staging process actually exits after pending dispatch");
            check(!abandonedReturnedSuccess, "the abandoned HTTP request receives no successful MCP result");
            check(ReadMarkers(markerPath).SequenceEqual(["stage-completed", "stage-pending"]),
                "staging process records one completed and one in-flight dispatch before exit");
        }
        finally
        {
            await StopOwnedProcessAsync(stage);
        }

        var recoveryPort = GetFreePort();
        var recoveryReadyPath = Path.Combine(fixtureRoot, "recovery.ready");
        var recovery = await StartFixtureProcessAsync(pin, "--http-receipt-recovery-fixture",
            journalDirectory, markerPath, recoveryReadyPath, recoveryPort.ToString());
        try
        {
            await WaitForReadyAsync(recovery, recoveryReadyPath, token);
            using var http = CreateClient();

            foreach (var (operation, bearer) in new[]
            {
                (completedOperation, FakeTokenA),
                (completedOperation, FakeTokenB),
                (interruptedOperation, FakeTokenA),
                (interruptedOperation, FakeTokenB)
            })
            {
                var reply = await CallAsync(http, recoveryPort, bearer, JsonRpcId,
                    [operation.ToString("N")], token);
                check(GetToolError(reply, JsonRpcId) == Denied,
                    "reopened HTTP server gives the same generic error for old keys from either client");
            }
            check(ReadMarkers(markerPath).SequenceEqual(["stage-completed", "stage-pending"]),
                "old completed and interrupted keys do not dispatch after reopening");

            var legacy = await CallAsync(http, recoveryPort, FakeTokenA, JsonRpcId, null, token);
            check(IsToolSuccess(legacy, JsonRpcId, "recovery-legacy"),
                "a legacy request without an operation header still works");

            var invalidArguments = await CallAsync(http, recoveryPort, FakeTokenB, JsonRpcId,
                [newOperation.ToString("N")], token, new Dictionary<string, object> { ["unexpected"] = true });
            check(GetToolError(invalidArguments, JsonRpcId) ==
                  "This tool takes no arguments. The repository is fixed by the local operator." &&
                  ReadMarkers(markerPath).SequenceEqual(["stage-completed", "stage-pending", "recovery-legacy"]),
                "keyed argument denial precedes durable admission and backend dispatch");

            // Intentionally reuse the same JSON-RPC ID; the distinct explicit
            // operation key, not that reused protocol ID, defines admission.
            var fresh = await CallAsync(http, recoveryPort, FakeTokenB, JsonRpcId,
                [newOperation.ToString("N").ToUpperInvariant()], token);
            check(IsToolSuccess(fresh, JsonRpcId, "recovery-new"),
                "a new authorized client B operation dispatches with a reused JSON-RPC ID");

            var duplicate = await CallAsync(http, recoveryPort, FakeTokenB.ToLowerInvariant(), JsonRpcId,
                [newOperation.ToString("N")], token);
            check(GetToolError(duplicate, JsonRpcId) == Denied,
                "equivalent credential and operation hex encodings cannot redispatch a completed key");

            foreach (var values in new[]
            {
                new[] { "not-an-N-guid" },
                new[] { "" },
                new[] { Guid.Empty.ToString("N") },
                new[] { newOperation.ToString("D") },
                new[] { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") }
            })
            {
                var invalid = await CallAsync(http, recoveryPort, FakeTokenB, JsonRpcId, values, token);
                check(invalid.Status == 400,
                    "malformed, empty, zero, non-N and duplicate operation headers receive HTTP 400");
            }

            var unauthorized = await CallAsync(http, recoveryPort, new string('D', 64), JsonRpcId,
                ["invalid"], token);
            check(unauthorized.Status == 401, "authentication precedes malformed receipt-header reporting");

            using (var nonPost = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{recoveryPort}/mcp"))
            {
                nonPost.Headers.Authorization = new("Bearer", FakeTokenA);
                nonPost.Headers.TryAddWithoutValidation(OperationHeader, Guid.NewGuid().ToString("N"));
                using var response = await http.SendAsync(nonPost, token);
                check((int)response.StatusCode == 400, "a receipt header on a non-POST request is rejected");
            }

            check(ReadMarkers(markerPath).SequenceEqual(
                    ["stage-completed", "stage-pending", "recovery-legacy", "recovery-new"]),
                "only legacy and the new unique operation dispatch after recovery");
        }
        finally
        {
            await StopOwnedProcessAsync(recovery);
        }

        await VerifyCliInitializationAsync(check, pin, Path.Combine(fixtureRoot, "cli-storage"), token);
        await VerifyUnkeyedAndCapacityAsync(check, Path.Combine(fixtureRoot, "capacity"), token);
        await VerifyFailedReceiptAsync(check, Path.Combine(fixtureRoot, "failed"), token);
    }

    internal static async Task<int?> TryRunFixtureAsync(string[] args)
    {
        if (args is ["--http-receipt-stage-fixture", var stageDirectory, var stageMarker,
                var stageReady, var stagePortText] && int.TryParse(stagePortText, out var stagePort))
        {
            HttpReceiptStorage.Initialize(stageDirectory);
            using var receipts = HttpReceiptStorage.Open(stageDirectory);
            var dispatches = 0;

            async Task<int> ReadAsync(TextWriter output, CancellationToken _)
            {
                var dispatch = Interlocked.Increment(ref dispatches);
                if (dispatch == 1)
                {
                    AppendMarker(stageMarker, "stage-completed");
                    await output.WriteAsync("""{"marker":"stage-completed"}""");
                    return 0;
                }
                if (dispatch == 2)
                {
                    AppendMarker(stageMarker, "stage-pending");
                    Environment.Exit(0);
                    return 99;
                }
                return 98;
            }

            await ScopedHttp.RunAsync(stagePort, AuthorizeAsync, ReadAsync,
                CancellationToken.None, receipts, () => WriteReadySignalAsync(stageReady));
            return 80;
        }

        if (args is ["--http-receipt-recovery-fixture", var recoveryDirectory, var recoveryMarker,
                var recoveryReady, var recoveryPortText] && int.TryParse(recoveryPortText, out var recoveryPort))
        {
            using var receipts = HttpReceiptStorage.Open(recoveryDirectory);
            var dispatches = 0;

            async Task<int> ReadAsync(TextWriter output, CancellationToken _)
            {
                var dispatch = Interlocked.Increment(ref dispatches);
                var marker = dispatch switch
                {
                    1 => "recovery-legacy",
                    2 => "recovery-new",
                    _ => "unexpected-dispatch"
                };
                AppendMarker(recoveryMarker, marker);
                await output.WriteAsync(JsonSerializer.Serialize(new { marker }));
                return 0;
            }

            await ScopedHttp.RunAsync(recoveryPort, AuthorizeAsync, ReadAsync,
                CancellationToken.None, receipts, () => WriteReadySignalAsync(recoveryReady));
            return 81;
        }

        return null;
    }

    internal static async Task VerifyGrantRotationAsync(Action<bool, string> check, string testRoot)
    {
        var fixtureRoot = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "http-receipt-grant-rotation")));
        var grantsPath = Path.Combine(fixtureRoot, "http-clients.json");
        var journalDirectory = Path.Combine(fixtureRoot, "journal");
        var oldToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var newToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var oldDigest = ScopedHttp.TokenDigest(oldToken)!;
        var newDigest = ScopedHttp.TokenDigest(newToken)!;
        var firstOperation = Guid.NewGuid().ToString("N");
        var newOperation = Guid.NewGuid().ToString("N");

        async Task WriteGrantAsync(byte[] digest)
        {
            // The same logical grant ID is retained while its credential changes.
            // This is a synthetic operator-owned inventory; no real tokens are used.
            var temporary = grantsPath + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new
            {
                version = 1,
                clients = new[] { new
                {
                    id = "rotating-client",
                    tokenDigest = Convert.ToHexString(digest),
                    expiresUtc = DateTimeOffset.UtcNow.AddMinutes(10)
                } }
            }));
            File.Move(temporary, grantsPath, overwrite: true);
        }

        await WriteGrantAsync(oldDigest);
        HttpReceiptStorage.Initialize(journalDirectory);
        using (var receipts = HttpReceiptStorage.Open(journalDirectory))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            var token = deadline.Token;
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var port = GetFreePort();
            var dispatches = 0;
            async Task<int> ReadAsync(TextWriter output, CancellationToken _)
            {
                var marker = Interlocked.Increment(ref dispatches) switch
                {
                    1 => "old-credential-keyed",
                    2 => "legacy-before-rotation",
                    3 => "new-credential-keyed",
                    4 => "legacy-after-rotation",
                    _ => "unexpected-extra-dispatch"
                };
                await output.WriteAsync(JsonSerializer.Serialize(new { marker }));
                return 0;
            }

            var grants = new HttpClientGrants(grantsPath, TimeProvider.System);
            var server = ScopedHttp.RunAsync(port, grants.AllowsAsync, ReadAsync, token, receipts,
                () => { started.TrySetResult(true); return Task.CompletedTask; });
            try
            {
                await started.Task.WaitAsync(token);
                using var http = CreateClient();
                var oldKeyed = await CallAsync(http, port, oldToken, JsonRpcId, [firstOperation], token);
                check(IsToolSuccess(oldKeyed, JsonRpcId, "old-credential-keyed") &&
                      Volatile.Read(ref dispatches) == 1, "the original grant completes a keyed receipt");
                var legacyBefore = await CallAsync(http, port, oldToken, JsonRpcId, null, token);
                check(IsToolSuccess(legacyBefore, JsonRpcId, "legacy-before-rotation") &&
                      Volatile.Read(ref dispatches) == 2, "legacy unkeyed calls work before rotation");

                await WriteGrantAsync(newDigest);
                // Use a never-admitted operation for the revoked credential too: denial
                // must arise before the receipt/backend rather than from duplicate detection.
                var revoked = await CallAsync(http, port, oldToken, JsonRpcId, [newOperation], token);
                check(revoked.Status == 401 && Volatile.Read(ref dispatches) == 2,
                    "a revoked credential is rejected at HTTP authentication after rotation");

                var replay = await CallAsync(http, port, newToken, JsonRpcId, [firstOperation], token);
                check(GetToolError(replay, JsonRpcId) == Denied && Volatile.Read(ref dispatches) == 2,
                    "the rotated credential cannot replay an operation ID admitted under its predecessor");

                var fresh = await CallAsync(http, port, newToken, JsonRpcId, [newOperation], token);
                check(IsToolSuccess(fresh, JsonRpcId, "new-credential-keyed") &&
                      Volatile.Read(ref dispatches) == 3, "the rotated credential admits a fresh key once");
                var duplicate = await CallAsync(http, port, newToken, JsonRpcId, [newOperation], token);
                check(GetToolError(duplicate, JsonRpcId) == Denied && Volatile.Read(ref dispatches) == 3,
                    "the rotated credential cannot redispatch its own completed operation");
                var legacyAfter = await CallAsync(http, port, newToken, JsonRpcId, null, token);
                check(IsToolSuccess(legacyAfter, JsonRpcId, "legacy-after-rotation") &&
                      Volatile.Read(ref dispatches) == 4, "legacy unkeyed calls work after rotation");
            }
            finally
            {
                await deadline.CancelAsync();
                await server.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        var journalBytes = await File.ReadAllBytesAsync(Path.Combine(journalDirectory, "execution-receipts.bin"));
        // Version 1's fixed layout: the two keyed calls consume four records in total.
        // Revoked/duplicate and legacy requests must not consume the lifetime capacity.
        const int headerLength = 40;
        const int recordLength = 80;
        const int clientOffset = 16;
        var expectedLength = headerLength + 4 * recordLength;
        check(journalBytes.Length == expectedLength, "only two keyed operations consume journal capacity");
        if (journalBytes.Length == expectedLength)
        {
            var oldClient = new Guid(journalBytes.AsSpan(headerLength + clientOffset, 16));
            var newClient = new Guid(journalBytes.AsSpan(headerLength + 2 * recordLength + clientOffset, 16));
            using var reopened = HttpReceiptStorage.Open(journalDirectory);
            var firstId = Guid.ParseExact(firstOperation, "N");
            var newId = Guid.ParseExact(newOperation, "N");
            check(oldClient != Guid.Empty && newClient != Guid.Empty && oldClient != newClient &&
                  reopened.GetState(oldClient, firstId) == ExecutionReceiptState.Completed &&
                  reopened.GetState(newClient, newId) == ExecutionReceiptState.Completed &&
                  reopened.GetState(oldClient, newId) is null && reopened.GetState(newClient, firstId) is null,
                "credential rotation produces distinct durable principals without transferring receipts");
        }

        bool HasCredentialMaterial(string tokenText, byte[] digest) =>
            journalBytes.AsSpan().IndexOf(Convert.FromHexString(tokenText)) >= 0 ||
            journalBytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(tokenText)) >= 0 ||
            journalBytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(tokenText.ToLowerInvariant())) >= 0 ||
            journalBytes.AsSpan().IndexOf(digest) >= 0 ||
            journalBytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Convert.ToHexString(digest))) >= 0 ||
            journalBytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Convert.ToHexString(digest).ToLowerInvariant())) >= 0;
        check(!HasCredentialMaterial(oldToken, oldDigest) && !HasCredentialMaterial(newToken, newDigest),
            "the receipt journal contains neither synthetic raw tokens nor direct credential digests");
    }

    private static async Task VerifyCliInitializationAsync(Action<bool, string> check, DotnetSdkHostPin pin,
        string directory, CancellationToken parentToken)
    {
        async Task<DotnetSdkProcessCapture> InvokeAsync(bool confirm)
        {
            var info = DotnetSdkHostProbe.CreateStartInfo(pin);
            info.ArgumentList.Clear();
            info.ArgumentList.Add(typeof(BridgeCommand).Assembly.Location);
            info.ArgumentList.Add("init-http-receipts");
            info.ArgumentList.Add(directory);
            if (confirm)
                info.ArgumentList.Add("--confirm");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            return await new DotnetSdkProcessRunner().RunAsync(pin, info, deadline.Token);
        }

        var denied = await InvokeAsync(confirm: false);
        check(denied.FailureCode is null && denied.ExitCode == 2 && !Directory.Exists(directory),
            "real receipt initialization CLI requires explicit confirmation");

        var initialized = await InvokeAsync(confirm: true);
        check(initialized.FailureCode is null && initialized.ExitCode == 0 &&
              initialized.StandardOutput.Contains("HTTP receipt storage initialized.", StringComparison.Ordinal),
            "real receipt initialization CLI creates protected new storage");
        var path = Path.Combine(directory, "execution-receipts.bin");
        var before = File.ReadAllBytes(path);
        using (var opened = HttpReceiptStorage.Open(directory))
        {
            check(opened.GetState(Guid.NewGuid(), Guid.NewGuid()) is null,
                "CLI-initialized journal reopens as existing empty storage");
        }
        var duplicate = await InvokeAsync(confirm: true);
        check(duplicate.FailureCode is null && duplicate.ExitCode == 2 &&
              before.SequenceEqual(File.ReadAllBytes(path)),
            "repeated CLI initialization fails without replacing existing receipt state");
    }

    private static async Task VerifyUnkeyedAndCapacityAsync(
        Action<bool, string> check, string fullDirectory, CancellationToken parentToken)
    {
        await VerifyAdmissionAsync(check, receipts: null, expectedStatus: 503, parentToken);

        HttpReceiptStorage.Initialize(fullDirectory);
        using var receipts = HttpReceiptStorage.Open(fullDirectory);
        var fixtureClient = Guid.NewGuid();
        for (var i = 0; i < 64; i++)
        {
            var key = Guid.NewGuid();
            if (!receipts.TryBegin(fixtureClient, key) || !receipts.TryComplete(fixtureClient, key))
                throw new InvalidOperationException("Could not fill the disposable receipt journal.");
        }

        await VerifyAdmissionAsync(check, receipts, expectedStatus: 200, parentToken);
    }

    private static async Task VerifyAdmissionAsync(Action<bool, string> check,
        ExecutionReceiptJournal? receipts, int expectedStatus, CancellationToken parentToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var port = GetFreePort();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatches = 0;

        async Task<int> ReadAsync(TextWriter output, CancellationToken _)
        {
            var dispatch = Interlocked.Increment(ref dispatches);
            var marker = dispatch == 1 ? "legacy" : "unexpected-dispatch";
            await output.WriteAsync(JsonSerializer.Serialize(new { marker }));
            return 0;
        }

        var server = ScopedHttp.RunAsync(port, AuthorizeAsync, ReadAsync, token, receipts,
            () => { started.TrySetResult(true); return Task.CompletedTask; });

        try
        {
            await started.Task.WaitAsync(token);
            using var http = CreateClient();
            var keyed = await CallAsync(http, port, FakeTokenB, JsonRpcId,
                [Guid.NewGuid().ToString("N")], token);
            check(keyed.Status == expectedStatus &&
                  (expectedStatus != 200 || GetToolError(keyed, JsonRpcId) == Denied) &&
                  Volatile.Read(ref dispatches) == 0,
                receipts is null
                    ? "HTTP 503 without configured receipts fails closed before dispatch"
                    : "full lifetime journal denies a fresh key without dispatch or unkeyed fallback");

            var legacy = await CallAsync(http, port, FakeTokenA, JsonRpcId, null, token);
            check(IsToolSuccess(legacy, JsonRpcId, "legacy") && Volatile.Read(ref dispatches) == 1,
                "legacy call remains available regardless of opt-in journal capacity");
        }
        finally
        {
            deadline.Cancel();
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task VerifyFailedReceiptAsync(Action<bool, string> check,
        string directory, CancellationToken parentToken)
    {
        HttpReceiptStorage.Initialize(directory);
        using var receipts = HttpReceiptStorage.Open(directory);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var port = GetFreePort();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatches = 0;

        async Task<int> ReadAsync(TextWriter output, CancellationToken _)
        {
            var dispatch = Interlocked.Increment(ref dispatches);
            if (dispatch == 1)
            {
                await output.WriteAsync("partial-private-fixture");
                return 1;
            }
            if (dispatch == 2)
            {
                await output.WriteAsync("not-json-fixture");
                return 0;
            }
            await output.WriteAsync("""{"marker":"after-failure"}""");
            return 0;
        }

        var server = ScopedHttp.RunAsync(port, AuthorizeAsync, ReadAsync, token, receipts,
            () => { started.TrySetResult(true); return Task.CompletedTask; });
        try
        {
            await started.Task.WaitAsync(token);
            using var http = CreateClient();
            var failed = Guid.NewGuid().ToString("N");
            var result = await CallAsync(http, port, FakeTokenA, JsonRpcId, [failed], token);
            check(GetToolError(result, JsonRpcId) == Denied &&
                  !result.Body.Contains("partial-private-fixture", StringComparison.Ordinal),
                "failed keyed backend returns generic denial without partial output");
            var duplicate = await CallAsync(http, port, FakeTokenB, JsonRpcId, [failed], token);
            check(GetToolError(duplicate, JsonRpcId) == Denied && Volatile.Read(ref dispatches) == 1,
                "a failed receipt remains reserved without cross-client redispatch");

            var invalid = Guid.NewGuid().ToString("N");
            var malformedOutput = await CallAsync(http, port, FakeTokenA, JsonRpcId, [invalid], token);
            check(GetToolError(malformedOutput, JsonRpcId) == Denied &&
                  !malformedOutput.Body.Contains("not-json-fixture", StringComparison.Ordinal),
                "invalid backend JSON cannot yield successful receipt output");
            var invalidRetry = await CallAsync(http, port, FakeTokenA, JsonRpcId, [invalid], token);
            check(GetToolError(invalidRetry, JsonRpcId) == Denied && Volatile.Read(ref dispatches) == 2,
                "invalid output receipt cannot redispatch the backend");

            var next = await CallAsync(http, port, FakeTokenB, JsonRpcId, [Guid.NewGuid().ToString("N")], token);
            check(IsToolSuccess(next, JsonRpcId, "after-failure") && Volatile.Read(ref dispatches) == 3,
                "a new valid keyed operation succeeds after prior failures");
        }
        finally
        {
            deadline.Cancel();
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static Task<bool> AuthorizeAsync(byte[] digest, CancellationToken _) =>
        Task.FromResult(CryptographicOperations.FixedTimeEquals(digest, FakeDigestA) ||
            CryptographicOperations.FixedTimeEquals(digest, FakeDigestB));

    internal static HttpClient CreateClient() =>
        new(new HttpClientHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };

    internal static async Task<(int Status, string Body)> CallAsync(HttpClient http,
        int port, string bearer, int requestId, IReadOnlyList<string>? values, CancellationToken token,
        Dictionary<string, object>? arguments = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp");
        request.Headers.Authorization = new("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
        if (values is not null && !request.Headers.TryAddWithoutValidation(OperationHeader, values))
            throw new InvalidOperationException("Could not add the operation header fixture.");

        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = requestId,
            method = "tools/call",
            @params = new { name = "github_repository_metadata", arguments = arguments ?? new Dictionary<string, object>() }
        }), Encoding.UTF8, "application/json");

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, token);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(token));
    }

    private static bool IsToolSuccess((int Status, string Body) response, int requestId, string expectedMarker)
    {
        if (!TryGetToolText(response, requestId, out var isError, out var text) || isError)
            return false;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.EnumerateObject().Count() == 1 &&
            document.RootElement.TryGetProperty("marker", out var marker) && marker.GetString() == expectedMarker;
    }

    private static string? GetToolError((int Status, string Body) response, int requestId) =>
        TryGetToolText(response, requestId, out var isError, out var text) && isError ? text : null;

    internal static bool TryGetToolText((int Status, string Body) response, int requestId, out bool isError, out string text)
    {
        isError = false;
        text = string.Empty;
        if (response.Status != 200 || FindResponse(response.Body, requestId) is not { } message ||
            !message.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            return false;

        if (result.TryGetProperty("isError", out var errorFlag))
        {
            if (errorFlag.ValueKind == JsonValueKind.True)
                isError = true;
            else if (errorFlag.ValueKind is not (JsonValueKind.False or JsonValueKind.Null))
                return false;
        }

        if (isError && result.TryGetProperty("structuredContent", out var structured) &&
            structured.ValueKind != JsonValueKind.Null)
            return false;
        if (!result.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array || content.GetArrayLength() != 1)
            return false;

        var block = content[0];
        if (block.ValueKind != JsonValueKind.Object ||
            !block.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
            type.GetString() != "text" || !block.TryGetProperty("text", out var textElement) ||
            textElement.ValueKind != JsonValueKind.String)
            return false;

        text = textElement.GetString()!;
        return true;
    }

    private static JsonElement? FindResponse(string body, int requestId)
    {
        var trimmed = body.Trim();
        IEnumerable<string> messages = trimmed.StartsWith("{", StringComparison.Ordinal)
            ? [trimmed]
            : trimmed.Split('\n').Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                .Select(line => line["data:".Length..].Trim()).Where(line => line.Length != 0);
        JsonElement? match = null;
        foreach (var payload in messages)
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
                !id.TryGetInt32(out var actualId) || actualId != requestId)
                continue;
            if (match.HasValue || !root.TryGetProperty("jsonrpc", out var version) ||
                version.ValueKind != JsonValueKind.String || version.GetString() != "2.0")
                throw new InvalidDataException("Invalid or duplicate JSON-RPC response in receipt fixture.");
            match = root.Clone();
        }
        return match;
    }

    private static async Task<Process> StartFixtureProcessAsync(DotnetSdkHostPin pin, params string[] fixtureArguments)
    {
        if (!await pin.MatchesCurrentAsync(CancellationToken.None))
            throw new InvalidOperationException("The pinned fixture host changed.");
        var startInfo = DotnetSdkHostProbe.CreateStartInfo(pin);
        startInfo.ArgumentList.Clear();
        startInfo.ArgumentList.Add(typeof(HttpReceiptRecoveryTests).Assembly.Location);
        foreach (var argument in fixtureArguments)
            startInfo.ArgumentList.Add(argument);
        startInfo.RedirectStandardInput = false;
        startInfo.RedirectStandardOutput = false;
        startInfo.RedirectStandardError = false;
        // Inherited diagnostics do not permit ProcessStartInfo stream encodings.
        startInfo.StandardOutputEncoding = null;
        startInfo.StandardErrorEncoding = null;
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Could not start the owned HTTP receipt fixture process.");
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    private static async Task WaitForReadyAsync(Process process, string readyPath, CancellationToken token)
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler onExit = (_, _) => exited.TrySetResult(true);
        process.Exited += onExit;

        using var watcher = new FileSystemWatcher(Path.GetDirectoryName(readyPath)!, Path.GetFileName(readyPath))
        { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
        FileSystemEventHandler onFile = (_, _) =>
        {
            if (File.Exists(readyPath))
                ready.TrySetResult(true);
        };
        RenamedEventHandler onRename = (_, _) =>
        {
            if (File.Exists(readyPath))
                ready.TrySetResult(true);
        };
        watcher.Created += onFile;
        watcher.Changed += onFile;
        watcher.Renamed += onRename;
        watcher.EnableRaisingEvents = true;

        try
        {
            if (File.Exists(readyPath))
                return;
            if (process.HasExited)
                exited.TrySetResult(true);
            var winner = await Task.WhenAny(ready.Task, exited.Task).WaitAsync(token);
            if (File.Exists(readyPath))
                return;
            if (winner == exited.Task)
                throw new InvalidOperationException($"HTTP receipt fixture exited before readiness (code {process.ExitCode}).");
            await ready.Task.WaitAsync(token);
        }
        finally
        {
            process.Exited -= onExit;
        }
    }

    private static async Task StopOwnedProcessAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: false); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(deadline.Token);
        }
        finally
        {
            process.Dispose();
        }
    }

    private static Task WriteReadySignalAsync(string readyPath)
    {
        using (var stream = new FileStream(readyPath + ".tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(Encoding.ASCII.GetBytes("ready"));
            stream.Flush(flushToDisk: true);
        }
        File.Move(readyPath + ".tmp", readyPath);
        return Task.CompletedTask;
    }

    private static void AppendMarker(string markerPath, string marker)
    {
        using var stream = new FileStream(markerPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(Encoding.ASCII.GetBytes(marker + Environment.NewLine));
        stream.Flush(flushToDisk: true);
    }

    private static string[] ReadMarkers(string markerPath) =>
        File.Exists(markerPath) ? File.ReadAllLines(markerPath, Encoding.ASCII) : [];

    internal static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static async Task<DotnetSdkHostPin> ResolveRuntimeHostPinAsync()
    {
        var runtimeDirectory = ResolvePhysicalPath(RuntimeEnvironment.GetRuntimeDirectory());
        var dotnetRoot = new DirectoryInfo(runtimeDirectory).Parent?.Parent?.Parent
            ?? throw new InvalidOperationException("Could not derive the active dotnet root.");
        var hostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var hostPath = ResolvePhysicalPath(Path.Combine(dotnetRoot.FullName, hostName));
        await using var stream = new FileStream(hostPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
        return await DotnetSdkHostPin.TryCreateAsync(hostPath, digest)
            ?? throw new InvalidOperationException("The active runtime dotnet host could not be pinned.");
    }

    internal static string CreatePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return Path.GetFullPath(path);
    }

    internal static string ResolvePhysicalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new IOException("Fixture path is not absolute.");
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath) ?? throw new IOException("Fixture path is not rooted.");
        var current = root;
        foreach (var segment in fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(current, segment);
            var attributes = File.GetAttributes(candidate);
            if ((attributes & FileAttributes.ReparsePoint) == 0)
            {
                current = candidate;
                continue;
            }
            FileSystemInfo link = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(candidate) : new FileInfo(candidate);
            current = Path.GetFullPath(link.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                ?? throw new IOException("Fixture path link could not be resolved."));
        }
        return Path.GetFullPath(current);
    }
}
