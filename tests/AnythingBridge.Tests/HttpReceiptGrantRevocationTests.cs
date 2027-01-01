using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using AnythingBridge;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;
using static AnythingBridge.Tests.GhHttpBackendTests;

namespace AnythingBridge.Tests;

internal static class HttpReceiptGrantRevocationTests
{
    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var root = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(testRoot, "http-receipt-revocation-" + Guid.NewGuid().ToString("N"))));
        var grantsPath = Path.Combine(root, "http-clients.json");
        var journalDirectory = Path.Combine(root, "journal");
        var tokenA = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tokenB = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tokenC = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var digestB = ScopedHttp.TokenDigest(tokenB)!;
        var operationA = Guid.NewGuid().ToString("N");
        var operationB = Guid.NewGuid().ToString("N");
        var busyOperation = Guid.NewGuid().ToString("N");

        await WriteGrantsAsync(grantsPath, ("client-a", tokenA), ("client-b", tokenB), ("client-c", tokenC));
        var grants = new HttpClientGrants(grantsPath, TimeProvider.System);
        HttpReceiptStorage.Initialize(journalDirectory);
        using var receipts = HttpReceiptStorage.Open(journalDirectory);

        var backendEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBackend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bOpeningAuthorizationPassed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBOpeningAuthorization = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bRecheckDenied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bAuthorizations = 0;
        var dispatches = 0;

        async Task<bool> AuthorizeAsync(byte[] digest, CancellationToken cancellation)
        {
            // Every decision is from the production grant reader. Only the
            // first B opening-auth decision is deliberately held at a private
            // test barrier, before the real gate (not a backend waiting queue).
            var allowed = await grants.AllowsAsync(digest, cancellation);
            if (!CryptographicOperations.FixedTimeEquals(digest, digestB))
                return allowed;
            var call = Interlocked.Increment(ref bAuthorizations);
            if (call == 1 && allowed)
            {
                bOpeningAuthorizationPassed.TrySetResult(true);
                await releaseBOpeningAuthorization.Task.WaitAsync(cancellation);
            }
            else if (call == 2)
                bRecheckDenied.TrySetResult(!allowed);
            return allowed;
        }

        async Task<int> ReadAsync(TextWriter output, CancellationToken cancellation)
        {
            var invocation = Interlocked.Increment(ref dispatches);
            if (invocation == 1)
            {
                backendEntered.TrySetResult(true);
                await releaseBackend.Task.WaitAsync(cancellation);
                await output.WriteAsync(JsonSerializer.Serialize(new { marker = "client-a" }));
                return 0;
            }
            await output.WriteAsync(JsonSerializer.Serialize(new
            {
                marker = invocation == 2 ? "client-c" : "unexpected-dispatch"
            }));
            return 0;
        }

        var port = GetFreePort();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = ScopedHttp.RunAsync(port, AuthorizeAsync, ReadAsync, token, receipts,
            () => { started.TrySetResult(true); return Task.CompletedTask; });
        using var http = CreateClient();
        Task<(int Status, string Body)>? requestA = null;
        Task<(int Status, string Body)>? requestB = null;
        try
        {
            await started.Task.WaitAsync(token);
            requestA = CallAsync(http, port, tokenA, 1, [operationA], token);
            await backendEntered.Task.WaitAsync(token);
            requestB = CallAsync(http, port, tokenB, 2, [operationB], token);
            await bOpeningAuthorizationPassed.Task.WaitAsync(token);
            check(!requestA.IsCompleted && !requestB.IsCompleted && Volatile.Read(ref dispatches) == 1,
                "B passes opening grant authorization while A holds the backend gate");

            var sameClient = await CallAsync(http, port, tokenA, 3, [Guid.NewGuid().ToString("N")], token);
            check(sameClient.Status == (int)HttpStatusCode.TooManyRequests && Volatile.Read(ref dispatches) == 1,
                "a second POST for A is rejected by the real same-client limit");
            var busy = await CallAsync(http, port, tokenC, 4, [busyOperation], token);
            check(IsToolError(busy, 4, BusyError) && Volatile.Read(ref dispatches) == 1,
                "a distinct authorized C receives the exact busy result without dispatch");

            // A is still active, and B is held after its opening authorization.
            await WriteGrantsAsync(grantsPath, ("client-a", tokenA), ("client-c", tokenC));
            check(!await grants.AllowsAsync(digestB, token) && !requestA.IsCompleted &&
                  !requestB.IsCompleted && !releaseBackend.Task.IsCompleted,
                "B is revoked in the real grant inventory while A is occupied");
            releaseBackend.TrySetResult(true);
            var completedA = await requestA.WaitAsync(token);
            check(IsMarkerSuccess(completedA, 1, "client-a") && Volatile.Read(ref dispatches) == 1,
                "A completes normally despite revocation of B");

            // Let the original opening check resolve to its captured valid
            // value. The second production authorization must now read false.
            releaseBOpeningAuthorization.TrySetResult(true);
            var deniedB = await requestB.WaitAsync(token);
            check(IsToolError(deniedB, 2, FailedError) &&
                  bRecheckDenied.Task.IsCompletedSuccessfully && await bRecheckDenied.Task &&
                  Volatile.Read(ref bAuthorizations) == 2 && Volatile.Read(ref dispatches) == 1,
                "the separate dispatch recheck reads revoked B and denies before receipt admission");
            var revoked = await CallAsync(http, port, tokenB, 5, [Guid.NewGuid().ToString("N")], token);
            check(revoked.Status == (int)HttpStatusCode.Unauthorized &&
                  Volatile.Read(ref bAuthorizations) == 3 && Volatile.Read(ref dispatches) == 1,
                "subsequent B HTTP authentication is rejected");

            var reused = await CallAsync(http, port, tokenC, 6, [operationB], token);
            check(IsMarkerSuccess(reused, 6, "client-c") && Volatile.Read(ref dispatches) == 2,
                "C can execute the operation ID not admitted for revoked B");
            var duplicate = await CallAsync(http, port, tokenC, 7, [operationB], token);
            check(IsToolError(duplicate, 7, FailedError) && Volatile.Read(ref dispatches) == 2,
                "C's newly admitted operation cannot dispatch twice");
        }
        finally
        {
            releaseBackend.TrySetResult(true);
            releaseBOpeningAuthorization.TrySetResult(true);
            await deadline.CancelAsync();
            await DrainAsync(requestA);
            await DrainAsync(requestB);
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        }
        receipts.Dispose();

        var journal = await File.ReadAllBytesAsync(Path.Combine(journalDirectory, "execution-receipts.bin"));
        const int header = 40, record = 80, clientOffset = 16, operationOffset = 32;
        check(journal.Length == header + 4 * record,
            "only A and C consume receipt records; busy and revoked requests consume none");
        if (journal.Length == header + 4 * record)
        {
            var principalA = new Guid(journal.AsSpan(header + clientOffset, 16));
            var principalC = new Guid(journal.AsSpan(header + 2 * record + clientOffset, 16));
            var idA = Guid.ParseExact(operationA, "N");
            var idB = Guid.ParseExact(operationB, "N");
            using var reopened = HttpReceiptStorage.Open(journalDirectory);
            check(principalA != Guid.Empty && principalC != Guid.Empty && principalA != principalC &&
                  new Guid(journal.AsSpan(header + operationOffset, 16)) == idA &&
                  new Guid(journal.AsSpan(header + 2 * record + operationOffset, 16)) == idB &&
                  reopened.GetState(principalA, idA) == ExecutionReceiptState.Completed &&
                  reopened.GetState(principalA, idB) is null &&
                  reopened.GetState(principalC, idB) == ExecutionReceiptState.Completed,
                "the reopened journal binds only A and C's two completed operations to distinct principals");
        }
    }

    private static async Task WriteGrantsAsync(string path, params (string Id, string Token)[] clients)
    {
        var expiry = DateTimeOffset.UtcNow.AddMinutes(10);
        var entries = clients.Select(client => new
        {
            id = client.Id, tokenDigest = Convert.ToHexString(ScopedHttp.TokenDigest(client.Token)!),
            expiresUtc = expiry
        });
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new { version = 1, clients = entries }));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temporary, path, overwrite: true);
    }

    private static bool IsMarkerSuccess((int Status, string Body) reply, int id, string marker)
    {
        if (!TryGetToolText(reply, id, out var isError, out var text) || isError)
            return false;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.EnumerateObject().Count() == 1 &&
            document.RootElement.GetProperty("marker").GetString() == marker;
    }

    private static async Task DrainAsync(Task<(int Status, string Body)>? request)
    {
        if (request is null)
            return;
        try { await request.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or TimeoutException) { }
    }
}
