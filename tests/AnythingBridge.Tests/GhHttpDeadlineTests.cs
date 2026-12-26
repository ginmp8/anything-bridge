using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnythingBridge;
using static AnythingBridge.Tests.GhHttpBackendTests;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class GhHttpDeadlineTests
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        // The actual gh backend has a fixed 20-second deadline. Its inert
        // parent/descendant have a separate 60-second safety lifetime.
        using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = overall.Token;
        var fixtureRoot = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(root, "gh-timeout-" + Guid.NewGuid().ToString("N"))));
        var profileDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "gh-config"));
        var hostsPath = Path.Combine(profileDirectory, "hosts.yml");
        const string hosts = "github.com:\n  user: timeout-fixture\n";
        await File.WriteAllTextAsync(hostsPath, hosts, new UTF8Encoding(false), token);
        var profile = TrustedGhProfile.TryCreate("timeout-fixture", profileDirectory).Value
            ?? throw new InvalidOperationException("Could not create synthetic profile.");
        var ghDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "inert-gh"));
        var ghPath = Path.Combine(ghDirectory, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        await File.WriteAllBytesAsync(ghPath, "inert gh identity; do not execute\n"u8.ToArray(), token);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(ghPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var executable = GhExecutableIdentity.TryCreate(await GhDiscovery.InspectAsync(ghPath, token)).Value
            ?? throw new InvalidOperationException("Could not pin inert gh identity.");
        var runtimePin = await ResolveRuntimeHostPinAsync();
        var assembly = typeof(GhHttpDeadlineTests).Assembly.Location;
        if (!Path.IsPathFullyQualified(assembly) || !File.Exists(assembly))
            throw new InvalidOperationException("The test assembly is unavailable.");

        const string metadataClient = "timeout-fixture-client";
        var policy = new RepositoryMetadataPolicy();
        var repo = GitHubRepositoryScope.TryCreate("acme", "widgets").Value
            ?? throw new InvalidOperationException("Could not create repository scope.");
        var client = ClientIdentity.TryCreate(metadataClient).Value
            ?? throw new InvalidOperationException("Could not create internal client identity.");
        policy.GrantRepositoryMetadata(client, repo, executable);

        var treeNonce = Guid.NewGuid().ToString("N");
        var pipeBase = "ab" + treeNonce[..16];
        var parentPipeName = OperatingSystem.IsWindows() ? pipeBase + "p" : Path.Combine("/tmp", pipeBase + "p");
        var childPipeName = OperatingSystem.IsWindows() ? pipeBase + "c" : Path.Combine("/tmp", pipeBase + "c");
        await using var parentPipe = new NamedPipeServerStream(parentPipeName,
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PrivatePipeOptions);
        await using var childPipe = new NamedPipeServerStream(childPipeName,
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PrivatePipeOptions);

        var starts = 0;
        var invalidStartInfo = 0;
        bool StartInert(Process process)
        {
            if (!HasExactGhStartInfo(process.StartInfo, executable, profile) ||
                !runtimePin.MatchesCurrentAsync(token).GetAwaiter().GetResult())
            {
                Interlocked.Increment(ref invalidStartInfo);
                return false;
            }
            string[] args = Interlocked.Increment(ref starts) switch
            {
                1 => ["--gh-http-metadata-fixture", MarkerA],
                2 => ["--process-tree-parent-fixture", treeNonce, parentPipeName, childPipeName],
                3 => ["--gh-http-metadata-fixture", MarkerB],
                _ => []
            };
            if (args.Length == 0)
                return false;
            var startInfo = DotnetSdkHostProbe.CreateStartInfo(runtimePin);
            startInfo.ArgumentList.Clear();
            startInfo.ArgumentList.Add(assembly);
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);
            process.StartInfo = startInfo;
            return process.Start();
        }

        var dispatcher = new RepositoryMetadataDispatcher(policy, executable,
            new GhRepositoryMetadataBackend(profile, StartInert));
        var bearerA = new string('A', 64);
        var bearerB = new string('B', 64);
        var digestA = ScopedHttp.TokenDigest(bearerA)!;
        var digestB = ScopedHttp.TokenDigest(bearerB)!;
        Task<bool> AuthorizeAsync(byte[] digest, CancellationToken _) => Task.FromResult(
            CryptographicOperations.FixedTimeEquals(digest, digestA) ||
            CryptographicOperations.FixedTimeEquals(digest, digestB));
        var dispatches = 0;
        var timedOut = new TaskCompletionSource<(RepositoryMetadataResult Result, bool RequestCancelled)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> DispatchAsync(TextWriter output, CancellationToken cancellation)
        {
            var call = Interlocked.Increment(ref dispatches);
            var result = await dispatcher.DispatchAsync(metadataClient, "acme", "widgets", cancellation);
            if (call == 2)
                timedOut.TrySetResult((result, cancellation.IsCancellationRequested));
            if (result.Failure is not null || result.Metadata is null)
                return 1;
            await output.WriteAsync(JsonSerializer.Serialize(result.Metadata));
            return 0;
        }

        var port = GetFreePort();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Deliberately exercise the legacy unkeyed HTTP route; keyed recovery
        // and interrupted receipt state are tested separately.
        var server = ScopedHttp.RunAsync(port, AuthorizeAsync, DispatchAsync, token,
            afterStarted: () => { started.TrySetResult(true); return Task.CompletedTask; });
        using var http = CreateClient();
        Task<(int Status, string Body)>? requestA = null;
        var endpointsClosed = false;
        try
        {
            await started.Task.WaitAsync(token);
            check(await profile.IsActiveAccountAsync(token) &&
                  await File.ReadAllTextAsync(hostsPath, token) == hosts,
                "synthetic profile passes the credential-free production account check");
            var control = await CallAsync(http, port, bearerA, 1, null, token);
            check(IsMetadataSuccess(control, 1, MarkerA) &&
                  Volatile.Read(ref dispatches) == 1 && Volatile.Read(ref starts) == 1,
                "A completes an inert real-backend positive control before the deadline case");

            var timer = Stopwatch.StartNew();
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(15));
            var parentConnect = parentPipe.WaitForConnectionAsync(startup.Token);
            var childConnect = childPipe.WaitForConnectionAsync(startup.Token);
            requestA = CallAsync(http, port, bearerA, 2, null, token);
            await Task.WhenAll(parentConnect, childConnect).WaitAsync(startup.Token);
            var parentReady = await ReadExpectedByteAsync(parentPipe, ParentReady, startup.Token);
            var childReady = await ReadExpectedByteAsync(childPipe, ChildReady, startup.Token);
            if (!parentReady || !childReady || timedOut.Task.IsCompleted || requestA.IsCompleted)
                throw new InvalidOperationException("Both timed fixture endpoints must be live before concurrent probes.");
            check(true, "real backend starts parent and descendant with separate readiness signals");

            var busyB = await CallAsync(http, port, bearerB, 3, null, token);
            check(IsToolError(busyB, 3, BusyError) && !timedOut.Task.IsCompleted &&
                  Volatile.Read(ref dispatches) == 2 && Volatile.Read(ref starts) == 2,
                "distinct authorized B gets exact busy error while A holds the execution gate");
            var sameClient = await CallAsync(http, port, bearerA, 4, null, token);
            check(sameClient.Status == 429 && !timedOut.Task.IsCompleted &&
                  Volatile.Read(ref dispatches) == 2,
                "overlapping same-token POST gets 429 without dispatch");

            // Do not cancel A; the production backend's own timer must return
            // TimedOut. Observe strict pipe EOF before any cleanup/release.
            using var proof = CancellationTokenSource.CreateLinkedTokenSource(token);
            proof.CancelAfter(TimeSpan.FromSeconds(30));
            var parentEof = VerifyEofAsync(parentPipe, proof.Token);
            var childEof = VerifyEofAsync(childPipe, proof.Token);
            var observed = await timedOut.Task.WaitAsync(proof.Token);
            var eof = await Task.WhenAll(parentEof, childEof).WaitAsync(proof.Token);
            endpointsClosed = eof[0] && eof[1];
            check(observed.Result.Failure?.Code == RepositoryMetadataFailureCode.TimedOut &&
                  observed.Result.Metadata is null && observed.Result.Authorization.Allowed &&
                  !observed.RequestCancelled && !token.IsCancellationRequested &&
                  timer.Elapsed >= TimeSpan.FromSeconds(19) && timer.Elapsed < TimeSpan.FromSeconds(45),
                "actual backend 20-second deadline reports TimedOut rather than client cancellation");
            check(endpointsClosed, "both fixture pipes reach strict EOF before any cleanup");

            var responseA = await requestA.WaitAsync(proof.Token);
            var noPartial = !responseA.Body.Contains("tree-cancel-output:" + treeNonce, StringComparison.Ordinal) &&
                            !responseA.Body.Contains("tree-cancel-error:" + treeNonce, StringComparison.Ordinal);
            check(IsToolError(responseA, 2, FailedError) && noPartial,
                "timed-out HTTP response is generic failure with no partial stdout/stderr");
            var responseB = await CallAsync(http, port, bearerB, 5, null, proof.Token);
            check(IsMetadataSuccess(responseB, 5, MarkerB) &&
                  !responseB.Body.Contains(treeNonce, StringComparison.Ordinal) &&
                  Volatile.Read(ref dispatches) == 3 && Volatile.Read(ref starts) == 3 &&
                  Volatile.Read(ref invalidStartInfo) == 0,
                "distinct authorized B completes its own metadata after timeout using the same backend");
        }
        finally
        {
            await overall.CancelAsync();
            if (!endpointsClosed)
                await Task.WhenAll(ReleaseFixturePipeAsync(parentPipe), ReleaseFixturePipeAsync(childPipe));
            if (requestA is not null)
            {
                try { await requestA.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or TimeoutException) { }
            }
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
