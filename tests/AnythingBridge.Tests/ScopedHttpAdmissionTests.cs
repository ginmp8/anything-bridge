using System.Net;
using System.Net.Sockets;
using System.Text;
using AnythingBridge;

internal static class ScopedHttpAdmissionTests
{
    internal static async Task RunAsync()
    {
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

    private static async Task VerifyRevocationBeforeDispatchAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var revokedClientToken = new string('C', 64);
        var validClientToken = new string('D', 64);
        var revokedClientDigest = ScopedHttp.TokenDigest(revokedClientToken)!;
        var validClientDigest = ScopedHttp.TokenDigest(validClientToken)!;
        var revokedClientActive = 1;
        var authorizationCalls = 0;
        var backendCalls = 0;
        var openingAuthorizationPassed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchRecheckEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispatchRecheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<bool> AuthorizeAsync(byte[] digest, CancellationToken cancellation)
        {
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
            var staleRequest = CallAsync(revokedClientToken);
            await dispatchRecheckEntered.Task.WaitAsync(token);
            if (!openingAuthorizationPassed.Task.IsCompletedSuccessfully || Volatile.Read(ref authorizationCalls) != 2)
                throw new Exception("The revoked client must pass opening authorization before dispatch rechecks it.");

            Interlocked.Exchange(ref revokedClientActive, 0);
            releaseDispatchRecheck.TrySetResult();
            var stale = await staleRequest;
            if (stale.Status != 200 || !stale.Body.Contains("denied or failed", StringComparison.Ordinal) ||
                Volatile.Read(ref backendCalls) != 0)
                throw new Exception("Revocation before the dispatch recheck resolves must prevent backend execution.");

            var valid = await CallAsync(validClientToken);
            if (valid.Status != 200 || !valid.Body.Contains("fixture-valid", StringComparison.Ordinal) ||
                Volatile.Read(ref backendCalls) != 1)
                throw new Exception("A distinct still-valid client should execute the backend after revocation.");

            var revoked = await CallAsync(revokedClientToken);
            if (revoked.Status != 401 || Volatile.Read(ref backendCalls) != 1 ||
                Volatile.Read(ref authorizationCalls) != 3)
                throw new Exception("A revoked client must remain denied without another backend call.");
        }
        finally
        {
            releaseDispatchRecheck.TrySetResult();
            await deadline.CancelAsync();
            await server;
        }
    }
}
