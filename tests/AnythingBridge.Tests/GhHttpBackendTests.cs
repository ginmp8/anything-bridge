using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnythingBridge;
using static AnythingBridge.Tests.HttpReceiptRecoveryTests;

namespace AnythingBridge.Tests;

internal static class GhHttpBackendTests
{
    internal const byte ParentReady = (byte)'P';
    internal const byte ChildReady = (byte)'C';
    private const byte Release = (byte)'X';
    internal const string BusyError = "Another repository metadata request is already running.";
    internal const string FailedError =
        "The configured GitHub repository metadata operation was denied or failed.";
    internal const string MarkerA = "http-control-a";
    internal const string MarkerB = "http-recovery-b";
    internal static readonly PipeOptions PrivatePipeOptions =
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = overall.Token;
        var fixtureRoot = ResolvePhysicalPath(CreatePrivateDirectory(
            Path.Combine(root, "gh-http-" + Guid.NewGuid().ToString("N"))));
        var profileDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "gh-config"));
        var hostsPath = Path.Combine(profileDirectory, "hosts.yml");
        const string syntheticHosts = "github.com:\n  user: fixture-account\n";
        await File.WriteAllTextAsync(hostsPath, syntheticHosts, new UTF8Encoding(false), token);

        var profile = TrustedGhProfile.TryCreate("fixture-account", profileDirectory).Value
            ?? throw new InvalidOperationException("Could not construct the synthetic GitHub profile.");
        var ghDirectory = CreatePrivateDirectory(Path.Combine(fixtureRoot, "inert-gh"));
        var ghPath = Path.Combine(ghDirectory, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        await File.WriteAllBytesAsync(ghPath, "inert test bytes; never execute this file\n"u8.ToArray(), token);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(ghPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var executable = GhExecutableIdentity.TryCreate(await GhDiscovery.InspectAsync(ghPath, token)).Value
            ?? throw new InvalidOperationException("Could not pin the inert gh fixture.");
        var runtimePin = await ResolveRuntimeHostPinAsync();
        var assembly = typeof(GhHttpBackendTests).Assembly.Location;
        if (!Path.IsPathFullyQualified(assembly) || !File.Exists(assembly))
            throw new InvalidOperationException("The test assembly is unavailable.");

        // As in the CLI callback, the metadata request has a fixed internal policy
        // identity. A and B are distinct HTTP credentials; the HTTP layer does
        // not map bearer tokens to arbitrary metadata client IDs or repositories.
        const string metadataClient = "http-fixture-client";
        var policy = new RepositoryMetadataPolicy();
        var repository = GitHubRepositoryScope.TryCreate("acme", "widgets").Value
            ?? throw new InvalidOperationException("Could not construct the repository scope.");
        var client = ClientIdentity.TryCreate(metadataClient).Value
            ?? throw new InvalidOperationException("Could not construct the internal client.");
        policy.GrantRepositoryMetadata(client, repository, executable);

        var treeNonce = Guid.NewGuid().ToString("N");
        var pipeBase = "ab" + treeNonce[..16];
        var parentPipeName = OperatingSystem.IsWindows() ? pipeBase + "p" : Path.Combine("/tmp", pipeBase + "p");
        var childPipeName = OperatingSystem.IsWindows() ? pipeBase + "c" : Path.Combine("/tmp", pipeBase + "c");
        await using var parentPipe = new NamedPipeServerStream(
            parentPipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PrivatePipeOptions);
        await using var childPipe = new NamedPipeServerStream(
            childPipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PrivatePipeOptions);

        var receiptDirectory = Path.Combine(fixtureRoot, "receipts");
        HttpReceiptStorage.Initialize(receiptDirectory);
        var receipts = HttpReceiptStorage.Open(receiptDirectory);
        using var receiptScope = receipts;
        var startCount = 0;
        var invalidStartInfoCount = 0;
        var dispatchCount = 0;
        var cancelResult = new TaskCompletionSource<RepositoryMetadataResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        bool StartInertFixture(Process process)
        {
            if (!HasExactGhStartInfo(process.StartInfo, executable, profile) ||
                !runtimePin.MatchesCurrentAsync(token).GetAwaiter().GetResult())
            {
                Interlocked.Increment(ref invalidStartInfoCount);
                return false;
            }
            var invocation = Interlocked.Increment(ref startCount);
            string[] args = invocation switch
            {
                1 => ["--gh-http-metadata-fixture", MarkerA],
                2 => ["--process-tree-parent-fixture", treeNonce, parentPipeName, childPipeName],
                3 => ["--gh-http-metadata-fixture", MarkerB],
                _ => []
            };
            if (args.Length == 0)
                return false;
            // Validate the production gh invocation first. Only this test-only
            // seam substitutes a pinned host running the inert test assembly;
            // the actual backend handles start, capture, cancellation and parse.
            var fixtureStart = DotnetSdkHostProbe.CreateStartInfo(runtimePin);
            fixtureStart.ArgumentList.Clear();
            fixtureStart.ArgumentList.Add(assembly);
            foreach (var arg in args)
                fixtureStart.ArgumentList.Add(arg);
            process.StartInfo = fixtureStart;
            return process.Start();
        }

        var backend = new GhRepositoryMetadataBackend(profile, StartInertFixture);
        var dispatcher = new RepositoryMetadataDispatcher(policy, executable, backend);
        var tokenA = new string('A', 64);
        var tokenB = new string('B', 64);
        var digestA = ScopedHttp.TokenDigest(tokenA)!;
        var digestB = ScopedHttp.TokenDigest(tokenB)!;
        Task<bool> AuthorizeAsync(byte[] digest, CancellationToken _) => Task.FromResult(
            CryptographicOperations.FixedTimeEquals(digest, digestA) ||
            CryptographicOperations.FixedTimeEquals(digest, digestB));

        async Task<int> DispatchAsync(TextWriter output, CancellationToken dispatchToken)
        {
            var invocation = Interlocked.Increment(ref dispatchCount);
            var result = await dispatcher.DispatchAsync(metadataClient, "acme", "widgets", dispatchToken);
            if (invocation == 2)
                cancelResult.TrySetResult(result);
            if (result.Failure is not null || result.Metadata is null)
                return 1;
            await output.WriteAsync(JsonSerializer.Serialize(result.Metadata));
            return 0;
        }

        var port = GetFreePort();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = ScopedHttp.RunAsync(port, AuthorizeAsync, DispatchAsync, token, receipts,
            () => { started.TrySetResult(true); return Task.CompletedTask; });
        using var http = CreateClient();
        using var clientCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var operationA = Guid.NewGuid().ToString("N");
        var operationInterrupted = Guid.NewGuid().ToString("N");
        var operationB = Guid.NewGuid().ToString("N");
        Task<(int Status, string Body)>? disconnected = null;
        var treeEndpointsClosed = false;
        try
        {
            await started.Task.WaitAsync(token);
            check(await profile.IsActiveAccountAsync(token) &&
                  await File.ReadAllTextAsync(hostsPath, token) == syntheticHosts,
                "the synthetic credential-free hosts.yml passes the production profile check");

            var control = await CallAsync(http, port, tokenA, 1, [operationA], token);
            check(IsMetadataSuccess(control, 1, MarkerA) &&
                  Volatile.Read(ref dispatchCount) == 1 && Volatile.Read(ref startCount) == 1,
                "real HTTP, dispatcher, policy and gh backend complete A's positive metadata control");

            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(15));
            var parentConnection = parentPipe.WaitForConnectionAsync(startup.Token);
            var childConnection = childPipe.WaitForConnectionAsync(startup.Token);
            disconnected = CallAsync(http, port, tokenA, 2, [operationInterrupted], clientCancellation.Token);
            await Task.WhenAll(parentConnection, childConnection).WaitAsync(startup.Token);
            var parentReady = await ReadExpectedByteAsync(parentPipe, ParentReady, startup.Token);
            var childReady = await ReadExpectedByteAsync(childPipe, ChildReady, startup.Token);
            if (!parentReady || !childReady || cancelResult.Task.IsCompleted || disconnected.IsCompleted)
                throw new InvalidOperationException("Both live fixture endpoints must be ready before cancellation.");
            check(true, "the real backend has both parent and child live before client disconnect");

            // Deadline is shorter than the 20-second backend timer and the
            // independent 60-second fixture safety lifetime.
            using var proof = CancellationTokenSource.CreateLinkedTokenSource(token);
            proof.CancelAfter(TimeSpan.FromSeconds(5));
            var parentEof = VerifyEofAsync(parentPipe, proof.Token);
            var childEof = VerifyEofAsync(childPipe, proof.Token);
            await clientCancellation.CancelAsync();
            await Task.WhenAll(cancelResult.Task, parentEof, childEof).WaitAsync(proof.Token);
            var cancelled = await cancelResult.Task;
            treeEndpointsClosed = await parentEof && await childEof;
            check(cancelled.Failure?.Code == RepositoryMetadataFailureCode.Cancelled &&
                  cancelled.Metadata is null && cancelled.Authorization.Allowed, "production dispatcher reports request cancellation with no metadata");
            check(treeEndpointsClosed,
                "parent and descendant fixture pipe EOF occurs before any release or cleanup");

            var noSuccessfulReply = false;
            try
            {
                var response = await disconnected.WaitAsync(proof.Token);
                var noPartial = !response.Body.Contains("tree-cancel-output:" + treeNonce, StringComparison.Ordinal) &&
                                !response.Body.Contains("tree-cancel-error:" + treeNonce, StringComparison.Ordinal);
                noSuccessfulReply = noPartial && (response.Status != 200 ||
                    (TryGetToolText(response, 2, out var isError, out var text) && isError && text == FailedError));
            }
            catch (OperationCanceledException) when (clientCancellation.IsCancellationRequested &&
                                                       !proof.IsCancellationRequested && !token.IsCancellationRequested)
            {
                noSuccessfulReply = true;
            }
            catch (HttpRequestException) when (clientCancellation.IsCancellationRequested &&
                                                  !proof.IsCancellationRequested && !token.IsCancellationRequested)
            {
                noSuccessfulReply = true;
            }
            catch (IOException) when (clientCancellation.IsCancellationRequested &&
                                         !proof.IsCancellationRequested && !token.IsCancellationRequested)
            {
                noSuccessfulReply = true;
            }
            check(noSuccessfulReply, "the disconnected request returns no success or partial stdout/stderr");

            // The interrupted invocation may still be unwinding middleware. A
            // same-credential 429 or exact MCP busy result cannot dispatch and
            // does not consume a receipt. Retry only these known admission denials.
            // Use the existing recovery deadline rather than burning a fixed number
            // of immediate loopback requests while the server is unwinding.
            using var recoveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            recoveryDeadline.CancelAfter(TimeSpan.FromSeconds(10));
            var recoveryToken = recoveryDeadline.Token;
            var requestId = 3;
            var duplicateDenied = false;
            while (true)
            {
                recoveryToken.ThrowIfCancellationRequested();
                var id = requestId++;
                var reply = await CallAsync(http, port, tokenA, id, [operationInterrupted], recoveryToken);
                if (reply.Status == 429 || IsToolError(reply, id, BusyError))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(25), recoveryToken);
                    continue;
                }
                duplicateDenied = IsToolError(reply, id, FailedError);
                break;
            }
            check(duplicateDenied && Volatile.Read(ref dispatchCount) == 2 &&
                  Volatile.Read(ref startCount) == 2,
                "the cancelled operation key is denied without another backend dispatch");

            var recovered = false;
            while (true)
            {
                recoveryToken.ThrowIfCancellationRequested();
                var id = requestId++;
                var reply = await CallAsync(http, port, tokenB, id, [operationB], recoveryToken);
                if (IsToolError(reply, id, BusyError))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(25), recoveryToken);
                    continue;
                }
                recovered = IsMetadataSuccess(reply, id, MarkerB) &&
                    !reply.Body.Contains(MarkerA, StringComparison.Ordinal) &&
                    !reply.Body.Contains(treeNonce, StringComparison.Ordinal);
                break;
            }
            check(recovered && Volatile.Read(ref dispatchCount) == 3 && Volatile.Read(ref startCount) == 3,
                "the distinct authorized HTTP client completes its own fresh metadata control");
            check(Volatile.Read(ref invalidStartInfoCount) == 0 && Volatile.Read(ref startCount) == 3,
                "all three starts matched pinned gh identity, fixed argv and credential-free environment");
        }
        finally
        {
            await clientCancellation.CancelAsync();
            if (!treeEndpointsClosed)
                await Task.WhenAll(ReleaseFixturePipeAsync(parentPipe), ReleaseFixturePipeAsync(childPipe));
            if (disconnected is not null)
            {
                try { await disconnected.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or TimeoutException) { }
            }
            await overall.CancelAsync();
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // Confirm the actual HTTP receipt state, not just denial of a duplicate.
        receipts.Dispose();
        var journal = await File.ReadAllBytesAsync(Path.Combine(receiptDirectory, "execution-receipts.bin"));
        const int headerLength = 40, recordLength = 80, clientOffset = 16;
        check(journal.Length == headerLength + 6 * recordLength,
            "only the three admitted operations consume six journal records");
        if (journal.Length == headerLength + 6 * recordLength)
        {
            var principalA = new Guid(journal.AsSpan(headerLength + clientOffset, 16));
            var principalB = new Guid(journal.AsSpan(headerLength + 4 * recordLength + clientOffset, 16));
            using var reopened = HttpReceiptStorage.Open(receiptDirectory);
            check(principalA != Guid.Empty && principalB != Guid.Empty && principalA != principalB &&
                  reopened.GetState(principalA, Guid.ParseExact(operationA, "N")) == ExecutionReceiptState.Completed &&
                  reopened.GetState(principalA, Guid.ParseExact(operationInterrupted, "N")) == ExecutionReceiptState.Interrupted &&
                  reopened.GetState(principalB, Guid.ParseExact(operationB, "N")) == ExecutionReceiptState.Completed,
                "production HTTP persists the cancelled operation as interrupted and both controls as completed");
        }
    }

    internal static int RunMetadataFixture(string marker)
    {
        if (marker is not (MarkerA or MarkerB))
            return 2;
        Console.Out.WriteLine(JsonSerializer.Serialize(new
        {
            name = "widgets", description = marker, url = "https://github.com/acme/widgets",
            visibility = "PUBLIC", isPrivate = false, defaultBranchRef = new { name = "main" }
        }));
        return 0;
    }

    internal static bool HasExactGhStartInfo(ProcessStartInfo info, GhExecutableIdentity executable,
        TrustedGhProfile profile)
    {
        string[] expectedArgs = ["repo", "view", "github.com/acme/widgets", "--json",
            "name,description,url,visibility,isPrivate,defaultBranchRef"];
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var expectedEnv = new Dictionary<string, string?>(comparer)
        {
            ["GH_CONFIG_DIR"] = profile.ConfigDirectory, ["GH_HOST"] = "github.com",
            ["GH_PROMPT_DISABLED"] = "1", ["GH_NO_UPDATE_NOTIFIER"] = "1", ["GIT_TERMINAL_PROMPT"] = "0"
        };
        if (OperatingSystem.IsWindows())
        {
            var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windowsDirectory))
                expectedEnv["SystemRoot"] = windowsDirectory;
        }
        return comparer.Equals(info.FileName, executable.ExecutablePath) &&
               comparer.Equals(info.WorkingDirectory, Path.GetTempPath()) &&
               !info.UseShellExecute && info.CreateNoWindow && !info.RedirectStandardInput &&
               info.RedirectStandardOutput && info.RedirectStandardError &&
               info.StandardOutputEncoding?.CodePage == Encoding.UTF8.CodePage &&
               info.StandardErrorEncoding?.CodePage == Encoding.UTF8.CodePage &&
               info.ArgumentList.SequenceEqual(expectedArgs) && info.Environment.Count == expectedEnv.Count &&
               expectedEnv.All(pair => info.Environment.TryGetValue(pair.Key, out var value) &&
                   string.Equals(value, pair.Value, StringComparison.Ordinal));
    }

    internal static bool IsMetadataSuccess((int Status, string Body) reply, int id, string marker)
    {
        if (!TryGetToolText(reply, id, out var isError, out var text) || isError)
            return false;
        using var parsed = JsonDocument.Parse(text);
        var metadata = parsed.RootElement;
        return metadata.ValueKind == JsonValueKind.Object &&
               metadata.GetProperty("Name").GetString() == "widgets" &&
               metadata.GetProperty("Url").GetString() == "https://github.com/acme/widgets" &&
               metadata.GetProperty("Description").GetString() == marker &&
               metadata.GetProperty("Visibility").GetString() == "PUBLIC" &&
               !metadata.GetProperty("IsPrivate").GetBoolean() &&
               metadata.GetProperty("DefaultBranch").GetString() == "main";
    }

    internal static bool IsToolError((int Status, string Body) reply, int id, string expected) =>
        TryGetToolText(reply, id, out var isError, out var text) && isError && text == expected;

    internal static async Task<bool> ReadExpectedByteAsync(Stream stream, byte expected, CancellationToken token)
    {
        var buffer = new byte[1];
        return await stream.ReadAsync(buffer.AsMemory(), token) == 1 && buffer[0] == expected;
    }

    internal static async Task<bool> VerifyEofAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[1];
        return await stream.ReadAsync(buffer.AsMemory(), token) == 0;
    }

    internal static async Task ReleaseFixturePipeAsync(NamedPipeServerStream pipe)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            if (pipe.IsConnected)
            {
                await pipe.WriteAsync(new byte[] { Release }.AsMemory(), cleanup.Token);
                await pipe.FlushAsync(cleanup.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or
                                   ObjectDisposedException or InvalidOperationException) { }
    }
}
