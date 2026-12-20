using System.Net;
using System.Security.Cryptography;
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
    internal static Task RunAsync(int port, byte[] tokenDigest,
        Func<TextWriter, CancellationToken, Task<int>> read, CancellationToken cancellationToken = default) =>
        RunAsync(port, (candidate, _) => Task.FromResult(CryptographicOperations.FixedTimeEquals(candidate, tokenDigest)),
            read, cancellationToken);

    internal static async Task RunAsync(int port, Func<byte[], CancellationToken, Task<bool>> authorize,
        Func<TextWriter, CancellationToken, Task<int>> read, CancellationToken cancellationToken = default)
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
        // Bound authenticated POST processing separately from the single backend read.
        const int maxActivePosts = 2;
        var activePosts = new List<byte[]>(maxActivePosts);
        using var dispatchSlot = new SemaphoreSlim(1, 1);
        var tool = ScopedStdio.CreateTool(async (output, token) =>
        {
            if (accessor.HttpContext?.Items[requestGrant] is not byte[] digest || !await authorize(digest, token))
                return 1;
            token.ThrowIfCancellationRequested();
            return await read(output, token);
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
        await app.WaitForShutdownAsync(cancellationToken);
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
