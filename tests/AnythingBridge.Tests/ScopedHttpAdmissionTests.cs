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
