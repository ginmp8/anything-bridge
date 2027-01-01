using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnythingBridge;
using static AnythingBridge.Tests.GhHttpBackendTests;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class GhHttpOutputLimitTests
{
    private const int OutputLimitCharacters = 256 * 1024;
    private const byte Ready = (byte)'P';
    private const byte Release = (byte)'X';

    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var fixtureRoot = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(root, "gh-output-cap-" + Guid.NewGuid().ToString("N"))));
        var profileDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "gh-config"));
        const string hosts = "github.com:\n  user: fixture-account\n";
        await File.WriteAllTextAsync(Path.Combine(profileDirectory, "hosts.yml"), hosts, new UTF8Encoding(false), token);
        var profile = TrustedGhProfile.TryCreate("fixture-account", profileDirectory).Value
            ?? throw new InvalidOperationException("Synthetic gh profile was invalid.");
        var ghDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "inert-gh"));
        var ghPath = Path.Combine(ghDirectory, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        await File.WriteAllBytesAsync(ghPath, "inert test bytes; never execute\n"u8.ToArray(), token);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(ghPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var executable = GhExecutableIdentity.TryCreate(await GhDiscovery.InspectAsync(ghPath, token)).Value
            ?? throw new InvalidOperationException("Could not pin inert gh test identity.");
        var runtimePin = await ResolveRuntimeHostPinAsync();
        var assembly = typeof(GhHttpOutputLimitTests).Assembly.Location;
        if (!Path.IsPathFullyQualified(assembly) || !File.Exists(assembly))
            throw new InvalidOperationException("Test assembly path is unavailable.");

        var nonce = Guid.NewGuid().ToString("N");
        var stdoutPipeName = PipeName(nonce, "o");
        var stderrPipeName = PipeName(nonce, "e");
        await using var stdoutPipe = new NamedPipeServerStream(stdoutPipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PrivatePipeOptions);
        await using var stderrPipe = new NamedPipeServerStream(stderrPipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PrivatePipeOptions);

        const string metadataClient = "http-output-limit-test";
        var repo = GitHubRepositoryScope.TryCreate("acme", "widgets").Value
            ?? throw new InvalidOperationException("Could not create fixed repository scope.");
        var client = ClientIdentity.TryCreate(metadataClient).Value
            ?? throw new InvalidOperationException("Could not create fixed client identity.");
        var policy = new RepositoryMetadataPolicy();
        policy.GrantRepositoryMetadata(client, repo, executable);

        var starts = 0;
        var dispatches = 0;
        var invalidStartInfo = 0;
        var stdoutResult = new TaskCompletionSource<(RepositoryMetadataResult Result, bool RequestCancelled)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrResult = new TaskCompletionSource<(RepositoryMetadataResult Result, bool RequestCancelled)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bool StartFixture(Process process)
        {
            if (!HasExactGhStartInfo(process.StartInfo, executable, profile) ||
                !runtimePin.MatchesCurrentAsync(token).GetAwaiter().GetResult())
            {
                Interlocked.Increment(ref invalidStartInfo);
                return false;
            }
            string[] args = Interlocked.Increment(ref starts) switch
            {
                1 => ["--gh-http-output-fixture", "stdout", stdoutPipeName],
                2 => ["--gh-http-metadata-fixture", MarkerB],
                3 => ["--gh-http-output-fixture", "stderr", stderrPipeName],
                4 => ["--gh-http-metadata-fixture", MarkerA],
                _ => []
            };
            if (args.Length == 0)
                return false;
            // Verify the real gh StartInfo before substituting only this
            // hash-pinned .NET host and the inert test assembly.
            var startInfo = DotnetSdkHostProbe.CreateStartInfo(runtimePin);
            startInfo.ArgumentList.Clear();
            startInfo.ArgumentList.Add(assembly);
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);
            process.StartInfo = startInfo;
            return process.Start();
        }

        var dispatcher = new RepositoryMetadataDispatcher(policy, executable,
            new GhRepositoryMetadataBackend(profile, StartFixture));
        var bearerA = new string('A', 64);
        var bearerB = new string('B', 64);
        var digestA = ScopedHttp.TokenDigest(bearerA)!;
        var digestB = ScopedHttp.TokenDigest(bearerB)!;
        Task<bool> AuthorizeAsync(byte[] digest, CancellationToken _) => Task.FromResult(
            CryptographicOperations.FixedTimeEquals(digest, digestA) ||
            CryptographicOperations.FixedTimeEquals(digest, digestB));
        async Task<int> ReadAsync(TextWriter output, CancellationToken cancellation)
        {
            var invocation = Interlocked.Increment(ref dispatches);
            var result = await dispatcher.DispatchAsync(metadataClient, "acme", "widgets", cancellation);
            if (invocation == 1)
                stdoutResult.TrySetResult((result, cancellation.IsCancellationRequested));
            if (invocation == 3)
                stderrResult.TrySetResult((result, cancellation.IsCancellationRequested));
            if (result.Failure is not null || result.Metadata is null)
                return 1;
            await output.WriteAsync(JsonSerializer.Serialize(result.Metadata));
            return 0;
        }

        var receiptDirectory = Path.Combine(fixtureRoot, "receipts");
        HttpReceiptStorage.Initialize(receiptDirectory);
        using var receipts = HttpReceiptStorage.Open(receiptDirectory);
        var port = GetFreePort();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = ScopedHttp.RunAsync(port, AuthorizeAsync, ReadAsync, token, receipts,
            () => { started.TrySetResult(true); return Task.CompletedTask; });
        using var http = CreateClient();
        var operationStdout = Guid.NewGuid().ToString("N");
        var recoveryStdout = Guid.NewGuid().ToString("N");
        var operationStderr = Guid.NewGuid().ToString("N");
        var recoveryStderr = Guid.NewGuid().ToString("N");

        async Task VerifyCapAsync(string stream, NamedPipeServerStream pipe, string pipeName,
            int requestId, int expectedBefore, string operationA, string operationB,
            string positiveMarker,
            TaskCompletionSource<(RepositoryMetadataResult Result, bool RequestCancelled)> observedFailure)
        {
            using var stageDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            stageDeadline.CancelAfter(TimeSpan.FromSeconds(25));
            var ct = stageDeadline.Token;
            var connected = pipe.WaitForConnectionAsync(ct);
            Task<(int Status, string Body)>? first = null;
            var endpointClosed = false;
            try
            {
                first = CallAsync(http, port, bearerA, requestId, [operationA], ct);
                await connected.WaitAsync(ct);
                if (!await ReadExpectedByteAsync(pipe, Ready, ct) ||
                    first.IsCompleted || observedFailure.Task.IsCompleted)
                    throw new InvalidOperationException("The cap fixture must be held live at the boundary.");
                check(Volatile.Read(ref dispatches) == expectedBefore + 1 &&
                      Volatile.Read(ref starts) == expectedBefore + 1,
                    $"production backend holds the {stream} fixture after exactly 256 Ki characters");

                // B's distinct credential reaches the existing immediate busy
                // gate, not a queue, while A is held exactly at the cap.
                var busy = await CallAsync(http, port, bearerB, requestId + 1, [operationB], ct);
                check(IsToolError(busy, requestId + 1, BusyError) &&
                      !observedFailure.Task.IsCompleted && Volatile.Read(ref dispatches) == expectedBefore + 1,
                    $"concurrent B gets exact busy denial during {stream} capture");

                var eofTask = VerifyEofAsync(pipe, ct);
                await pipe.WriteAsync(new byte[] { Release }.AsMemory(), ct);
                await pipe.FlushAsync(ct);
                var actual = await observedFailure.Task.WaitAsync(ct);
                endpointClosed = await eofTask.WaitAsync(ct);
                check(actual.Result.Failure?.Code == RepositoryMetadataFailureCode.OutputLimitExceeded &&
                      actual.Result.Metadata is null && actual.Result.Authorization.Allowed &&
                      !actual.RequestCancelled && !ct.IsCancellationRequested,
                    $"production backend reports OutputLimitExceeded for {stream}, not deadline or cancellation");
                check(endpointClosed, $"the overflowing {stream} fixture pipe reaches strict EOF before cleanup");

                var failed = await first.WaitAsync(ct);
                check(IsToolError(failed, requestId, FailedError) &&
                      !failed.Body.Contains(AtLimitMarker(pipeName), StringComparison.Ordinal) &&
                      !failed.Body.Contains(OverflowMarker(pipeName), StringComparison.Ordinal),
                    $"{stream} overflow returns only generic denial, without partial or overflow output");

                // Busy denial must not reserve the key. The same key now
                // admits one positive operation by B, not a replay of A.
                var recovery = await CallAsync(http, port, bearerB, requestId + 2, [operationB], ct);
                check(IsMetadataSuccess(recovery, requestId + 2, positiveMarker) &&
                      !recovery.Body.Contains(AtLimitMarker(pipeName), StringComparison.Ordinal) &&
                      !recovery.Body.Contains(OverflowMarker(pipeName), StringComparison.Ordinal) &&
                      Volatile.Read(ref dispatches) == expectedBefore + 2,
                    $"B reuses its previously busy key successfully after {stream} limit failure");
                var duplicate = await CallAsync(http, port, bearerA, requestId + 3, [operationA], ct);
                check(IsToolError(duplicate, requestId + 3, FailedError) &&
                      Volatile.Read(ref dispatches) == expectedBefore + 2,
                    $"the interrupted {stream} operation cannot dispatch again");
            }
            finally
            {
                await stageDeadline.CancelAsync();
                if (!endpointClosed)
                    await ReleaseFixturePipeAsync(pipe);
                if (first is not null)
                {
                    try { await first.WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or TimeoutException) { }
                }
            }
        }

        try
        {
            await started.Task.WaitAsync(token);
            await VerifyCapAsync("stdout", stdoutPipe, stdoutPipeName, 1, 0,
                operationStdout, recoveryStdout, MarkerB, stdoutResult);
            await VerifyCapAsync("stderr", stderrPipe, stderrPipeName, 5, 2,
                operationStderr, recoveryStderr, MarkerA, stderrResult);
            check(Volatile.Read(ref starts) == 4 && Volatile.Read(ref dispatches) == 4 &&
                  Volatile.Read(ref invalidStartInfo) == 0,
                "both overflow cases and both positive controls are the only production starts");
        }
        finally
        {
            await deadline.CancelAsync();
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        }
        receipts.Dispose();
        var journal = await File.ReadAllBytesAsync(Path.Combine(receiptDirectory, "execution-receipts.bin"));
        const int header = 40, record = 80, clientOffset = 16;
        check(journal.Length == header + 8 * record, "four admitted operations reserve exactly eight receipt records");
        if (journal.Length == header + 8 * record)
        {
            var principalA = new Guid(journal.AsSpan(header + clientOffset, 16));
            var principalB = new Guid(journal.AsSpan(header + 2 * record + clientOffset, 16));
            using var reopened = HttpReceiptStorage.Open(receiptDirectory);
            check(principalA != Guid.Empty && principalB != Guid.Empty && principalA != principalB &&
                  reopened.GetState(principalA, Guid.ParseExact(operationStdout, "N")) == ExecutionReceiptState.Interrupted &&
                  reopened.GetState(principalA, Guid.ParseExact(operationStderr, "N")) == ExecutionReceiptState.Interrupted &&
                  reopened.GetState(principalB, Guid.ParseExact(recoveryStdout, "N")) == ExecutionReceiptState.Completed &&
                  reopened.GetState(principalB, Guid.ParseExact(recoveryStderr, "N")) == ExecutionReceiptState.Completed,
                "reopened receipts retain both failed caps as interrupted and both controls as completed");
        }
    }

    internal static async Task<int> RunOutputFixtureAsync(string stream, string pipeName)
    {
        if (stream is not ("stdout" or "stderr") || string.IsNullOrWhiteSpace(pipeName))
            return 2;
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PrivatePipeOptions);
        await pipe.ConnectAsync(safety.Token);
        var marker = AtLimitMarker(pipeName);
        var writer = stream == "stdout" ? Console.Out : Console.Error;
        await writer.WriteAsync(marker + new string(stream == "stdout" ? 'o' : 'e', OutputLimitCharacters - marker.Length));
        await writer.FlushAsync();
        await pipe.WriteAsync(new byte[] { Ready }.AsMemory(), safety.Token);
        await pipe.FlushAsync(safety.Token);
        var release = new byte[1];
        if (await pipe.ReadAsync(release.AsMemory(), safety.Token) != 1 || release[0] != Release)
            return 3;
        await writer.WriteAsync(OverflowMarker(pipeName));
        await writer.FlushAsync();
        // Hold the fixture alive until the bounded capture stops it or
        // independent safety expiry/failure cleanup. No normal success exit.
        return await pipe.ReadAsync(release.AsMemory(), safety.Token) == 1 && release[0] == Release ? 0 : 4;
    }

    private static string AtLimitMarker(string pipeName) => "limit-private:" + pipeName + ":";
    private static string OverflowMarker(string pipeName) => "limit-overflow:" + pipeName + ":";
    private static string PipeName(string nonce, string suffix) => OperatingSystem.IsWindows()
        ? "ab" + nonce[..16] + suffix : Path.Combine("/tmp", "ab" + nonce[..16] + suffix);
}
