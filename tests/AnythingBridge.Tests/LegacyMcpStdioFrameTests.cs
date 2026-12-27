using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AnythingBridge;
using ModelContextProtocol.Client;

namespace AnythingBridge.Tests;

internal static class LegacyMcpStdioFrameTests
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        // Resolve OS-managed temporary-directory aliases only in test setup.
        root = HttpReceiptRecoveryTests.ResolvePhysicalPath(root);
        var dotnetDirectory = Path.Combine(root, "inert-dotnet-host");
        Directory.CreateDirectory(dotnetDirectory);
        var dotnetDescriptor = Path.Combine(dotnetDirectory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        await File.WriteAllBytesAsync(dotnetDescriptor, Encoding.UTF8.GetBytes("inert pinned host fixture"), ct);
        var dotnetHash = await HashAsync(dotnetDescriptor, ct);
        var dotnetPin = await DotnetSdkHostPin.TryCreateAsync(dotnetDescriptor, dotnetHash, ct);
        check(dotnetPin is not null, "legacy stdio probe pins its inert dotnet fixture through DotnetSdkHostPin.TryCreateAsync");
        if (dotnetPin is not null)
            await VerifyChildAsync("dotnet", dotnetDescriptor, dotnetHash, root, check, ct);

        await VerifyChildAsync("scoped", "-", "-", root, check, ct);

        var gitPath = GitExecutablePin.DefaultHostPath();
        if (gitPath is null || !File.Exists(gitPath) || OperatingSystem.IsMacOS())
        {
            Console.WriteLine("Legacy Git stdio subprocess probe skipped: supported default Git host unavailable.");
            return;
        }
        var gitHash = await HashAsync(gitPath, ct);
        var gitPin = await GitExecutablePin.TryCreateDefaultHostAsync(gitHash, ct);
        check(gitPin is not null, "legacy stdio probe pins the supported local default Git host");
        if (gitPin is null) return;
        var gitRoot = Path.Combine(root, "empty-owned-git-root");
        Directory.CreateDirectory(gitRoot);
        // No tool call is sent: the owned empty directory is never read by the backend.
        // Do not invoke git init, which could honor the operator's ambient Git configuration.
        await VerifyChildAsync("git", gitPath, gitHash, gitRoot, check, ct);
    }

    internal static async Task<int> RunChildAsync(string mode, string value, string hash, string root)
    {
        switch (mode)
        {
            case "scoped":
                await ScopedStdio.RunAsync(async (writer, _) =>
                {
                    await File.AppendAllTextAsync(Path.Combine(root, "scoped-dispatch.txt"), "called\n");
                    await writer.WriteLineAsync("{}");
                    return 0;
                });
                return 0;
            case "dotnet":
                var dotnet = await DotnetSdkHostPin.TryCreateAsync(value, hash);
                if (dotnet is null) return 31;
                await DotnetSdkProbeMcp.RunAsync(dotnet);
                return 0;
            case "git":
                var git = await GitExecutablePin.TryCreateDefaultHostAsync(hash);
                if (git is null || !string.Equals(git.ExecutablePath, value,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return 32;
                await GitHeadProbeMcp.RunAsync(git, root);
                return 0;
            default: return 30;
        }
    }

    private static async Task VerifyChildAsync(string mode, string value, string hash, string root,
        Action<bool, string> check, CancellationToken ct)
    {
        var start = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
            start.ArgumentList.Add(typeof(LegacyMcpStdioFrameTests).Assembly.Location);
        start.ArgumentList.Add("--legacy-mcp-stdio-fixture");
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(value);
        start.ArgumentList.Add(hash);
        start.ArgumentList.Add(root);
        start.Environment.Clear();
        foreach (var (key, entry) in StdioClientTransportOptions.GetDefaultEnvironmentVariables())
            start.Environment[key] = entry;
        start.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(
            System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start owned MCP stdio fixture child.");
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"frame-probe\",\"version\":\"1\"}}}");
            await process.StandardInput.FlushAsync(ct);
            var initialize = await ReadLineBoundedAsync(process, ct);
            await process.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
            await process.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}");
            await process.StandardInput.FlushAsync(ct);
            var ping = await ReadLineBoundedAsync(process, ct);
            var control = HasSuccess(initialize, 1) && HasSuccess(ping, 2);

            var oversized = "{\"jsonrpc\":\"2.0\",\"id\":99,\"method\":\"ping\",\"params\":{\"padding\":\"" +
                            new string('x', BoundedMcpStdioInputStream.MaximumFrameBytes) + "\"}}\n";
            await process.StandardInput.WriteAsync(oversized.AsMemory(), ct);
            await process.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":100,\"method\":\"ping\"}");
            await process.StandardInput.FlushAsync(ct);
            // Demand actual EOF while stdin remains open, not a timeout or unrelated line.
            var reply = await ReadLineBoundedAsync(process, ct);
            if (reply is not null)
                process.StandardInput.Close();
            await process.WaitForExitAsync(ct);
            if (reply is null)
                process.StandardInput.Close();
            var outTail = await process.StandardOutput.ReadToEndAsync(ct);
            var err = await stderr;
            var outputClean = string.IsNullOrWhiteSpace(outTail) && !HasId(err, 99) && !HasId(err, 100);
            var noDispatch = mode != "scoped" || !File.Exists(Path.Combine(root, "scoped-dispatch.txt"));
            check(control, $"{mode} legacy stdio subprocess returns initialize and ping control replies");
            check(reply is null && outputClean, $"{mode} legacy stdio subprocess drops oversized id 99 and trailing id 100 before stdin close");
            check(noDispatch && process.ExitCode == 0, $"{mode} legacy stdio subprocess has no backend effect and exits normally after rejected input");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static async Task<string?> ReadLineBoundedAsync(Process process, CancellationToken ct)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(TimeSpan.FromSeconds(5));
        return await process.StandardOutput.ReadLineAsync(bounded.Token);
    }

    private static bool HasSuccess(string? line, int id)
    {
        if (line is null) return false;
        using var json = System.Text.Json.JsonDocument.Parse(line);
        return json.RootElement.TryGetProperty("id", out var responseId) &&
               responseId.TryGetInt32(out var actual) && actual == id &&
               json.RootElement.TryGetProperty("result", out _);
    }

    private static bool HasId(string? line, int id) =>
        line?.Contains($"\"id\":{id}", StringComparison.Ordinal) == true;

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

}
