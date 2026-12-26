using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AnythingBridge;

internal static class ScopedHttpAdmissionTests
{
    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _now;
        }

        internal void SetUtcNow(DateTimeOffset value)
        {
            lock (_gate)
                _now = value;
        }
    }

    internal static async Task RunAsync()
    {
        await VerifyExpiryBeforeDispatchAsync();
        await VerifyRevocationBeforeDispatchAsync();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var first = new string('A', 64);
        var second = new string('B', 64);
        var allowed = new[] { first, second }.Select(ScopedHttp.TokenDigest).ToArray();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var server = ScopedHttp.RunAsync(port,
            (digest, _) => Task.FromResult(allowed.Any(value => digest.SequenceEqual(value!))),
            async (writer, cancellation) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellation);
                await writer.WriteAsync("{}");
                return 0;
            }, token);

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        async Task<(int Status, string Body)> CallAsync(string bearer)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp");
            request.Headers.Authorization = new("Bearer", bearer);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
            request.Content = new StringContent("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"github_repository_metadata","arguments":{}}}
                """, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, token);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }

        try
        {
            var pending = CallAsync(first);
            await entered.Task.WaitAsync(token);
            if ((await CallAsync(first.ToLowerInvariant())).Status != 429)
                throw new Exception("Equivalent bearer encodings must share the same slot.");
            var busy = await CallAsync(second);
            if (busy.Status != 200 || !busy.Body.Contains("already running"))
                throw new Exception("A distinct client should reach the single backend gate.");

            if ((await CallAsync(new string('D', 64))).Status != 401)
                throw new Exception("Authentication must precede admission.");

            release.TrySetResult();
            if ((await pending).Status != 200 || (await CallAsync(first)).Status != 200 || calls != 2)
                throw new Exception("Admission did not recover or excess reads dispatched.");
        }
        finally
        {
            release.TrySetResult();
            await deadline.CancelAsync();
            await server;
        }
    }

    internal static async Task VerifyInFlightCancellationAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var clientAToken = new string('A', 64);
        var clientBToken = new string('B', 64);
        var clientADigest = ScopedHttp.TokenDigest(clientAToken)!;
        var clientBDigest = ScopedHttp.TokenDigest(clientBToken)!;
        var calls = 0;
        var clientAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientACancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBackend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string controlMarker = "fixture-control-a";
        const string canceledMarker = "fixture-canceled-a";
        const string recoveryMarker = "fixture-client-b";
        const string busyError = "Another repository metadata request is already running.";

        Task<bool> AuthorizeAsync(byte[] digest, CancellationToken _) =>
            Task.FromResult(digest.SequenceEqual(clientADigest) || digest.SequenceEqual(clientBDigest));

        async Task<int> ReadAsync(TextWriter output, CancellationToken cancellation)
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                await output.WriteAsync(JsonSerializer.Serialize(new { client = controlMarker }));
                return 0;
            }

            if (call == 2)
            {
                clientAStarted.TrySetResult();
                try
                {
                    await releaseBackend.Task.WaitAsync(cancellation);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    clientACancellationObserved.TrySetResult();
                    throw;
                }

                // This branch is only reachable during cleanup of a failed fixture.
                await output.WriteAsync(JsonSerializer.Serialize(new { client = canceledMarker }));
                return 0;
            }

            if (call == 3)
            {
                await output.WriteAsync(JsonSerializer.Serialize(new { client = recoveryMarker }));
                return 0;
            }

            throw new Exception("Unexpected extra backend dispatch.");
        }

        var server = ScopedHttp.RunAsync(port, AuthorizeAsync, ReadAsync, token);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        async Task<(int Status, string Body)> CallAsync(string bearer, int id, CancellationToken requestCancellation)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp");
            request.Headers.Authorization = new("Bearer", bearer);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
            request.Content = new StringContent(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id,
                method = "tools/call",
                @params = new { name = "github_repository_metadata", arguments = new Dictionary<string, object>() }
            }), Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, requestCancellation);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(requestCancellation));
        }

        using var clientCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<(int Status, string Body)>? disconnectedRequest = null;
        try
        {
            var control = await CallAsync(clientAToken, 1, token);
            if (!IsExpectedToolResult(control, 1, expectedError: false, controlMarker) ||
                Volatile.Read(ref calls) != 1)
                throw new Exception("The positive-control request must complete with client A's own result.");

            disconnectedRequest = CallAsync(clientAToken, 2, clientCancellation.Token);
            await clientAStarted.Task.WaitAsync(token);
            if (Volatile.Read(ref calls) != 2)
                throw new Exception("Client A must reach the backend before cancellation.");

            var busy = await CallAsync(clientBToken, 3, token);
            if (!IsExpectedToolResult(busy, 3, expectedError: true, busyError) ||
                Volatile.Read(ref calls) != 2)
                throw new Exception("Client B must encounter the existing busy error while A is running.");

            clientCancellation.Cancel();
            try
            {
                var response = await disconnectedRequest.WaitAsync(token);
                var message = FindResponse(response.Body, 2);
                if (response.Body.Contains(controlMarker, StringComparison.Ordinal) ||
                    response.Body.Contains(canceledMarker, StringComparison.Ordinal) ||
                    response.Body.Contains(recoveryMarker, StringComparison.Ordinal) ||
                    (message is { } completed && completed.TryGetProperty("result", out var completedResult) &&
                        (completedResult.ValueKind != JsonValueKind.Object ||
                            !completedResult.TryGetProperty("isError", out var flag) ||
                            flag.ValueKind != JsonValueKind.True)))
                    throw new Exception("A disconnected request must not produce a successful backend result.");
            }
            catch (OperationCanceledException) when (clientCancellation.IsCancellationRequested && !token.IsCancellationRequested)
            {
            }
            catch (HttpRequestException) when (clientCancellation.IsCancellationRequested && !token.IsCancellationRequested)
            {
            }

            await clientACancellationObserved.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref calls) != 2 || releaseBackend.Task.IsCompleted)
                throw new Exception("Client A must observe cancellation without normal completion or another dispatch.");

            // The backend observes cancellation before its caller releases the dispatch slot.
            // Retry only the existing busy error while that caller unwinds, bounded by the fixture deadline.
            var recoveryId = 4;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var response = await CallAsync(clientBToken, recoveryId, token);
                if (IsExpectedToolResult(response, recoveryId, expectedError: true, busyError))
                {
                    if (Volatile.Read(ref calls) != 2)
                        throw new Exception("A busy-gate response must not dispatch another backend operation.");
                    recoveryId++;
                    await Task.Yield();
                    continue;
                }

                if (!IsExpectedToolResult(response, recoveryId, expectedError: false, recoveryMarker) ||
                    Volatile.Read(ref calls) != 3)
                    throw new Exception("Client B must receive solely its own result after A's cancellation.");
                break;
            }
        }
        finally
        {
            clientCancellation.Cancel();
            releaseBackend.TrySetResult();
            await deadline.CancelAsync();
            if (disconnectedRequest is not null)
            {
                try { await disconnectedRequest; }
                catch (OperationCanceledException) { }
                catch (HttpRequestException) { }
            }
            await server;
        }
    }

    private static JsonElement? FindResponse(string body, int requestId)
    {
        string trimmed = body.Trim();
        var messages = trimmed.StartsWith("{", StringComparison.Ordinal)
            ? new[] { trimmed }
            : trimmed.Split('\n')
                .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                .Select(line => line["data:".Length..].Trim())
                .Where(line => line.Length != 0);

        JsonElement? matchingResponse = null;
        foreach (var message in messages)
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
                !id.TryGetInt32(out var actualId) || actualId != requestId)
                continue;
            if (matchingResponse.HasValue ||
                !root.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String ||
                version.GetString() != "2.0")
                throw new Exception("Invalid or duplicate JSON-RPC response for the fixture request.");
            matchingResponse = root.Clone();
        }
        return matchingResponse;
    }

    private static bool IsExpectedToolResult(
        (int Status, string Body) response, int requestId, bool expectedError, string expected)
    {
        if (response.Status != 200 || FindResponse(response.Body, requestId) is not { } message ||
            !message.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            return false;

        var hasErrorFlag = result.TryGetProperty("isError", out var errorFlag);
        if (expectedError
                ? !hasErrorFlag || errorFlag.ValueKind != JsonValueKind.True
                : hasErrorFlag && errorFlag.ValueKind is not (JsonValueKind.False or JsonValueKind.Null))
            return false;

        if (!result.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array || content.GetArrayLength() != 1)
            return false;

        var block = content[0];
        if (block.ValueKind != JsonValueKind.Object ||
            !block.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
            type.GetString() != "text" || !block.TryGetProperty("text", out var text) ||
            text.ValueKind != JsonValueKind.String)
            return false;

        var hasStructuredContent = result.TryGetProperty("structuredContent", out var structured);
        if (expectedError)
            return (!hasStructuredContent || structured.ValueKind == JsonValueKind.Null) && text.GetString() == expected;

        using var textDocument = JsonDocument.Parse(text.GetString()!);
        return hasStructuredContent && HasClientMarker(structured, expected) &&
            HasClientMarker(textDocument.RootElement, expected);
    }

    private static bool HasClientMarker(JsonElement value, string marker) =>
        value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == 1 &&
        value.TryGetProperty("client", out var client) && client.ValueKind == JsonValueKind.String &&
        client.GetString() == marker;

    private static async Task VerifyExpiryBeforeDispatchAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var root = Path.Combine(Path.GetTempPath(), "anything-bridge-expiry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "synthetic-grants.json");
        var expiringToken = new string('F', 64);
        var validToken = new string('E', 64);
        var expiringDigest = ScopedHttp.TokenDigest(expiringToken)!;
        var now = new DateTimeOffset(2040, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var expiry = now.AddMinutes(1);
        var clock = new MutableClock(now);
        var grants = new HttpClientGrants(file, clock);
        var clients = new[]
        {
            new
            {
                id = "fixture-expiring",
                tokenDigest = Convert.ToHexString(expiringDigest),
                expiresUtc = expiry.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            },
            new
            {
                id = "fixture-valid",
                tokenDigest = Convert.ToHexString(ScopedHttp.TokenDigest(validToken)!),
                expiresUtc = now.AddHours(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            }
        };
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(
            new { version = 1, clients }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), token);

        var expiringAuthorizations = 0;
        var expiryRecheckEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseExpiryRecheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backendCalls = 0;
        async Task<bool> AuthorizeAsync(byte[] digest, CancellationToken cancellation)
        {
            if (digest.SequenceEqual(expiringDigest) && Interlocked.Increment(ref expiringAuthorizations) == 2)
            {
                expiryRecheckEntered.TrySetResult();
                await releaseExpiryRecheck.Task.WaitAsync(cancellation);
            }
            return await grants.AllowsAsync(digest, cancellation);
        }

        async Task<int> ReadAsync(TextWriter output, CancellationToken _)
        {
            Interlocked.Increment(ref backendCalls);
            await output.WriteAsync("""{"client":"fixture-valid"}""");
            return 0;
        }

        var server = ScopedHttp.RunAsync(port, AuthorizeAsync, ReadAsync, token);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        async Task<(int Status, string Body)> CallAsync(string bearer)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp");
            request.Headers.Authorization = new("Bearer", bearer);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
            request.Content = new StringContent("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"github_repository_metadata","arguments":{}}}
                """, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, token);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }

        Task<(int Status, string Body)>? expiringRequest = null;
        try
        {
            expiringRequest = CallAsync(expiringToken);
            await expiryRecheckEntered.Task.WaitAsync(token);
            if (Volatile.Read(ref backendCalls) != 0)
                throw new Exception("A grant must not reach the backend before its dispatch recheck.");

            clock.SetUtcNow(expiry);
            releaseExpiryRecheck.TrySetResult();
            var expired = await expiringRequest;
            if (expired.Status != 200 || !expired.Body.Contains("denied or failed", StringComparison.Ordinal) ||
                Volatile.Read(ref backendCalls) != 0 ||
                Volatile.Read(ref expiringAuthorizations) != 2)
                throw new Exception("A grant expiring between admission and dispatch must be denied without backend execution.");

            var valid = await CallAsync(validToken);
            if (valid.Status != 200 || !valid.Body.Contains("fixture-valid", StringComparison.Ordinal) ||
                Volatile.Read(ref backendCalls) != 1)
                throw new Exception("A distinct unexpired grant must remain usable after another grant expires.");
        }
        finally
        {
            releaseExpiryRecheck.TrySetResult();
            await deadline.CancelAsync();
            if (expiringRequest is not null)
            {
                try { await expiringRequest; }
                catch (OperationCanceledException) { }
                catch (HttpRequestException) { }
            }
            await server;
            File.Delete(file);
            Directory.Delete(root);
        }
    }

    private static async Task VerifyRevocationBeforeDispatchAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var canceledClientToken = new string('E', 64);
        var revokedClientToken = new string('C', 64);
        var validClientToken = new string('D', 64);
        var canceledClientDigest = ScopedHttp.TokenDigest(canceledClientToken)!;
        var revokedClientDigest = ScopedHttp.TokenDigest(revokedClientToken)!;
        var validClientDigest = ScopedHttp.TokenDigest(validClientToken)!;
        var revokedClientActive = 1;
        var authorizationCalls = 0;
        var backendCalls = 0;
        var canceledAuthorizationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceledAuthorizationObservedAbort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCanceledAuthorization = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openingAuthorizationPassed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchRecheckEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispatchRecheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<bool> AuthorizeAsync(byte[] digest, CancellationToken cancellation)
        {
            if (digest.SequenceEqual(canceledClientDigest))
            {
                canceledAuthorizationEntered.TrySetResult();
                try
                {
                    await releaseCanceledAuthorization.Task.WaitAsync(cancellation);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    canceledAuthorizationObservedAbort.TrySetResult();
                    return false;
                }
                return false;
            }

            if (digest.SequenceEqual(revokedClientDigest))
            {
                var call = Interlocked.Increment(ref authorizationCalls);
                if (call == 1)
                    openingAuthorizationPassed.TrySetResult();
                else if (call == 2)
                {
                    dispatchRecheckEntered.TrySetResult();
                    await releaseDispatchRecheck.Task.WaitAsync(cancellation);
                }
                return Volatile.Read(ref revokedClientActive) != 0;
            }

            return digest.SequenceEqual(validClientDigest);
        }

        async Task<int> ReadAsync(TextWriter output, CancellationToken _)
        {
            Interlocked.Increment(ref backendCalls);
            await output.WriteAsync("""{"client":"fixture-valid"}""");
            return 0;
        }

        var server = ScopedHttp.RunAsync(port, AuthorizeAsync, ReadAsync, token);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        async Task<(int Status, string Body)> CallAsync(string bearer, CancellationToken requestCancellation)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp");
            request.Headers.Authorization = new("Bearer", bearer);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
            request.Content = new StringContent("""
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"github_repository_metadata","arguments":{}}}
                """, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, requestCancellation);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(requestCancellation));
        }

        using var canceledRequestDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<(int Status, string Body)>? canceledRequest = null;
        try
        {
            canceledRequest = CallAsync(canceledClientToken, canceledRequestDeadline.Token);
            await canceledAuthorizationEntered.Task.WaitAsync(token);
            canceledRequestDeadline.Cancel();
            try
            {
                _ = await canceledRequest.WaitAsync(token);
            }
            catch (OperationCanceledException) when (canceledRequestDeadline.IsCancellationRequested)
            {
            }
            catch (HttpRequestException) when (canceledRequestDeadline.IsCancellationRequested)
            {
            }
            await canceledAuthorizationObservedAbort.Task.WaitAsync(token);
            if (Volatile.Read(ref backendCalls) != 0)
                throw new Exception("A canceled client must not reach backend dispatch.");

            var validAfterCancellation = await CallAsync(validClientToken, token);
            if (validAfterCancellation.Status != 200 ||
                !validAfterCancellation.Body.Contains("fixture-valid", StringComparison.Ordinal) ||
                Volatile.Read(ref backendCalls) != 1)
                throw new Exception("A distinct valid client should dispatch after another client's cancellation.");

            var staleRequest = CallAsync(revokedClientToken, token);
            await dispatchRecheckEntered.Task.WaitAsync(token);
            if (!openingAuthorizationPassed.Task.IsCompletedSuccessfully || Volatile.Read(ref authorizationCalls) != 2)
                throw new Exception("The revoked client must pass opening authorization before dispatch rechecks it.");

            Interlocked.Exchange(ref revokedClientActive, 0);
            releaseDispatchRecheck.TrySetResult();
            var stale = await staleRequest;
            if (stale.Status != 200 || !stale.Body.Contains("denied or failed", StringComparison.Ordinal) ||
                Volatile.Read(ref backendCalls) != 1)
                throw new Exception("Revocation before the dispatch recheck resolves must prevent backend execution.");

            var valid = await CallAsync(validClientToken, token);
            if (valid.Status != 200 || !valid.Body.Contains("fixture-valid", StringComparison.Ordinal) ||
                Volatile.Read(ref backendCalls) != 2)
                throw new Exception("A distinct still-valid client should execute the backend after revocation.");

            var revoked = await CallAsync(revokedClientToken, token);
            if (revoked.Status != 401 || Volatile.Read(ref backendCalls) != 2 ||
                Volatile.Read(ref authorizationCalls) != 3)
                throw new Exception("A revoked client must remain denied without another backend call.");
        }
        finally
        {
            canceledRequestDeadline.Cancel();
            releaseCanceledAuthorization.TrySetResult();
            releaseDispatchRecheck.TrySetResult();
            await deadline.CancelAsync();
            if (canceledRequest is not null)
            {
                try { await canceledRequest; }
                catch (OperationCanceledException) { }
                catch (HttpRequestException) { }
            }
            await server;
        }
    }
}
