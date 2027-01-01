using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;

namespace AnythingBridge;

internal static class ScopedHttp
{
    private const string OperationIdHeader = "Anything-Bridge-Operation-Id";
    private static readonly byte[] ReceiptClientDomain = "AnythingBridge.ExecutionReceipt.Client.v1\0"u8.ToArray();
    internal static Task RunAsync(int port, byte[] tokenDigest,
        Func<TextWriter, CancellationToken, Task<int>> read, CancellationToken cancellationToken = default,
        ExecutionReceiptJournal? receipts = null, Func<Task>? afterStarted = null) =>
        RunAsync(port, (candidate, _) => Task.FromResult(CryptographicOperations.FixedTimeEquals(candidate, tokenDigest)),
            read, cancellationToken, receipts, afterStarted);

    internal static async Task RunAsync(int port, Func<byte[], CancellationToken, Task<bool>> authorize,
        Func<TextWriter, CancellationToken, Task<int>> read, CancellationToken cancellationToken = default,
        ExecutionReceiptJournal? receipts = null, Func<Task>? afterStarted = null)
    {
        var builder = WebApplication.CreateSlimBuilder(Array.Empty<string>());
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = 65536;
            options.Limits.MaxRequestHeadersTotalSize = 16384;
        });

        builder.Services.AddHttpContextAccessor();
        var accessor = new HttpContextAccessor();
        var requestGrant = new object();
        var receiptOperationGrant = new object();
        // Bound authenticated POST processing separately from the single backend read.
        const int maxActivePosts = 2;
        var activePosts = new List<byte[]>(maxActivePosts);
        using var dispatchSlot = new SemaphoreSlim(1, 1);
        var tool = ScopedStdio.CreateTool(async (output, token) =>
        {
            var context = accessor.HttpContext;
            if (context is null || context.Items[requestGrant] is not byte[] digest ||
                !await authorize(digest, token))
                return 1;

            token.ThrowIfCancellationRequested();
            // Legacy unkeyed requests retain the existing behavior.
            if (context.Items[receiptOperationGrant] is not Guid operationId)
                return await read(output, token);
            if (receipts is null)
                return 1;

            Guid clientId;
            try
            {
                // Derive identity only after the existing authorization recheck;
                // never accept a client identity supplied by a request header.
                clientId = DeriveReceiptClientId(digest);
                if (!receipts.TryBegin(clientId, operationId))
                    return 1;
            }
            catch (Exception exception) when (IsReceiptFailure(exception))
            {
                // No durable admission, no backend invocation.
                return 1;
            }

            try
            {
                token.ThrowIfCancellationRequested();
                using var captured = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
                var result = await read(captured, token);
                token.ThrowIfCancellationRequested();

                if (result != 0)
                {
                    TryInterruptBestEffort(receipts, clientId, operationId);
                    return 1;
                }

                var resultText = captured.ToString();
                // Match ScopedStdio's result construction: invalid JSON must not
                // be recorded as completed or returned as a successful tool result.
                using var document = JsonDocument.Parse(resultText);
                token.ThrowIfCancellationRequested();
                if (!receipts.TryComplete(clientId, operationId))
                {
                    TryInterruptBestEffort(receipts, clientId, operationId);
                    return 1;
                }

                token.ThrowIfCancellationRequested();
                await output.WriteAsync(resultText);
                return 0;
            }
            catch (OperationCanceledException)
            {
                TryInterruptBestEffort(receipts, clientId, operationId);
                throw;
            }
            catch (Exception exception) when (IsReceiptFailure(exception))
            {
                TryInterruptBestEffort(receipts, clientId, operationId);
                return 1;
            }
            catch
            {
                // Preserve the SDK's normal unexpected-failure behavior, but
                // never leave an admitted operation eligible for automatic replay.
                TryInterruptBestEffort(receipts, clientId, operationId);
                throw;
            }
        }, dispatchSlot);
        builder.Services.AddMcpServer(options =>
        {
            options.ServerInfo = new() { Name = "Anything Bridge", Version = "0.1.0" };
            options.ToolCollection = new() { tool };
        }).WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless);

        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (context.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer) ||
                request.Host.Host != "127.0.0.1" || request.Host.Port != port ||
                request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var supplied = request.Headers.Authorization;
            if (supplied.Count != 1 || supplied[0] is not { } header ||
                !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
                TokenDigest(header[7..]) is not byte[] candidate ||
                !await authorize(candidate, context.RequestAborted))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                return;
            }

            context.Items[requestGrant] = candidate;
            if (request.Headers.TryGetValue(OperationIdHeader, out var operationIdValues))
            {
                if (!HttpMethods.IsPost(request.Method) || operationIdValues.Count != 1 ||
                    operationIdValues[0] is not { } text || text.Length != 32 ||
                    !Guid.TryParseExact(text, "N", out var operationId) || operationId == Guid.Empty ||
                    !string.Equals(text, operationId.ToString("N"), StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                if (receipts is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }
                context.Items[receiptOperationGrant] = operationId;
            }

            if (!HttpMethods.IsPost(request.Method))
            {
                await next(context);
                return;
            }

            lock (activePosts)
            {
                if (activePosts.Count >= maxActivePosts ||
                    activePosts.Any(active => CryptographicOperations.FixedTimeEquals(active, candidate)))
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return;
                }
                activePosts.Add(candidate);
            }

            try
            {
                await next(context);
            }
            finally
            {
                lock (activePosts)
                    activePosts.Remove(candidate);
            }
        });
        app.MapMcp("/mcp");
        await app.StartAsync(cancellationToken);
        if (afterStarted is not null)
            await afterStarted();
        await app.WaitForShutdownAsync(cancellationToken);
    }

    private static Guid DeriveReceiptClientId(byte[] tokenDigest)
    {
        if (tokenDigest.Length != 32)
            throw new ArgumentException("Authenticated token digest must be SHA-256.", nameof(tokenDigest));

        Span<byte> input = stackalloc byte[ReceiptClientDomain.Length + tokenDigest.Length + 1];
        Span<byte> hash = stackalloc byte[32];
        ReceiptClientDomain.AsSpan().CopyTo(input);
        tokenDigest.AsSpan().CopyTo(input[ReceiptClientDomain.Length..]);
        try
        {
            // Deterministic fallback discriminator handles the vanishingly
            // unlikely zero GUID case without persisting the credential digest.
            for (var discriminator = 0; discriminator < 2; discriminator++)
            {
                input[^1] = (byte)discriminator;
                SHA256.HashData(input, hash);
                var clientId = new Guid(hash[..16]);
                if (clientId != Guid.Empty)
                    return clientId;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
            CryptographicOperations.ZeroMemory(input);
        }
        throw new CryptographicException("Could not derive a nonempty receipt client ID.");
    }

    private static bool IsReceiptFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or JsonException or CryptographicException or System.Security.SecurityException;

    private static void TryInterruptBestEffort(ExecutionReceiptJournal receipts, Guid clientId, Guid operationId)
    {
        try { _ = receipts.TryInterrupt(clientId, operationId); }
        catch (Exception exception) when (IsReceiptFailure(exception))
        {
            // Failed or poisoned storage cannot be treated as a successful result.
        }
    }

    internal static byte[]? TokenDigest(string? token)
    {
        // Require 256 bits generated out of band and represented as 64 hex characters.
        if (token is not { Length: 64 } || !token.All(Uri.IsHexDigit))
            return null;
        var bytes = Convert.FromHexString(token);
        try { return SHA256.HashData(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

}
