using System.Diagnostics;
using System.Text;

namespace AnythingBridge;

public sealed record GhCommandReviewProvenance(
    string ExecutablePath,
    string ExecutableSha256,
    DateTimeOffset CapturedAtUtc);

/// <summary>Review-only output from fixed `gh version` and `gh help` inspection commands.</summary>
public sealed record GhCommandReview(
    int SchemaVersion,
    bool ReviewOnly,
    bool GrantsExecution,
    GhCommandReviewProvenance? Provenance,
    string? VersionOutput,
    string? HelpText,
    IReadOnlyList<ValidationIssue> Diagnostics,
    string? Failure,
    IReadOnlyList<GhHelpInventory>? Inventory = null);

/// <summary>
/// Runs only fixed gh version and help commands. Captured help is not parsed into executable
/// permissions and never creates a repository metadata grant.
/// </summary>
public static class GhCommandInspector
{
    private static readonly TimeSpan ExecutionTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ExecutableRevalidationTimeout = TimeSpan.FromSeconds(10);
    private const int MaximumOutputCharacters = 64 * 1024;

    public static Task<GhCommandReview> InspectAsync(
        GhExecutableIdentity executable,
        CancellationToken cancellationToken = default) =>
        InspectAsync(executable, static process => process.Start(), null, cancellationToken);

    // Per-invocation test-only seams. The public path has no custom start or
    // mutation callback and always uses the fixed commands below.
    internal static async Task<GhCommandReview> InspectAsync(
        GhExecutableIdentity executable,
        Func<Process, bool> processStarter,
        Action<int>? beforeValidation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentNullException.ThrowIfNull(processStarter);

        var version = await RunVersionAsync(executable, 0, processStarter, beforeValidation, cancellationToken);
        if (version.Failure is not null)
            return Failure(version.Failure);

        var help = await RunHelpAsync(executable, 1, processStarter, beforeValidation, cancellationToken);
        if (help.Failure is not null)
            return Failure(help.Failure);

        var inventory = new List<GhHelpInventory> { GhHelpInventory.Parse("", help.Output!) };
        var stepIndex = 2;
        foreach (var path in new[] { "repo", "repo view" })
        {
            // Never execute a name taken from help, an alias, an extension or the caller.
            var target = await RunFixedHelpAsync(executable, path, stepIndex++, processStarter, beforeValidation, cancellationToken);
            if (target.Failure is not null)
                return Failure(target.Failure);
            inventory.Add(GhHelpInventory.Parse(path, target.Output!));
        }

        if (cancellationToken.IsCancellationRequested)
            return Failure("cancelled");
        return CreateReview(executable, version.Output!, help.Output!, inventory);
    }

    internal static ProcessStartInfo CreateVersionStartInfo(GhExecutableIdentity executable)
    {
        var startInfo = CreateBaseStartInfo(executable);
        startInfo.ArgumentList.Add("version");
        return startInfo;
    }

    internal static ProcessStartInfo CreateHelpStartInfo(GhExecutableIdentity executable)
    {
        var startInfo = CreateBaseStartInfo(executable);
        startInfo.ArgumentList.Add("help");
        return startInfo;
    }

    internal static GhCommandReview CreateReview(
        GhExecutableIdentity executable,
        string versionOutput,
        string helpText, IReadOnlyList<GhHelpInventory>? inventory = null)
    {
        var capturedInventory = (inventory ?? [GhHelpInventory.Parse("", helpText)]).ToArray();
        var reviewedInventory = capturedInventory.ToArray();
        var diagnostics = new List<ValidationIssue>
        {
            new("manual_review_required", "helpText",
                "The inventory describes help, not permissions. Unrecognized syntax requires review.")
        };

        // Compare only captured documents. An advertised child is not a request to inspect it.
        var capturedByPath = capturedInventory.ToLookup(entry => entry.Path, StringComparer.Ordinal);
        for (var i = 0; i < reviewedInventory.Length; i++)
        {
            var entry = reviewedInventory[i];
            if (entry.Path.Length == 0)
                continue;

            var separator = entry.Path.LastIndexOf(' ');
            var parentPath = separator < 0 ? "" : entry.Path[..separator];
            var childName = entry.Path[(separator + 1)..];
            var parents = capturedByPath[parentPath];
            var field = $"inventory[{i}].path";
            var parent = parents.FirstOrDefault();
            if (parent is null)
                diagnostics.Add(new("help_parent_not_captured", field, "The parent help was not captured."));
            else if (parents.Skip(1).Any() || parent.NeedsReview)
                diagnostics.Add(new("help_parent_ambiguous", field, "The parent help cannot establish an unambiguous child link."));
            else if (!parent.Commands.Any(command => command.Name == childName))
                diagnostics.Add(new("help_child_not_listed", field, "The captured parent help does not list this child."));
            else
                continue;

            reviewedInventory[i] = entry with { NeedsReview = true };
        }

        var advertisedChildren = new List<(string Path, int ParentIndex, int CommandIndex)>();
        var seenChildPaths = new HashSet<string>(StringComparer.Ordinal);
        for (var parentIndex = 0; parentIndex < capturedInventory.Length; parentIndex++)
        {
            var parent = capturedInventory[parentIndex];
            var parentEntries = capturedByPath[parent.Path];
            if (parent.NeedsReview || reviewedInventory[parentIndex].NeedsReview || parentEntries.Skip(1).Any())
                continue;

            var commandsByName = parent.Commands.ToLookup(command => command.Name, StringComparer.Ordinal);
            for (var commandIndex = 0; commandIndex < parent.Commands.Count; commandIndex++)
            {
                var commandName = parent.Commands[commandIndex].Name;
                if (!IsCommandName(commandName) || commandsByName[commandName].Skip(1).Any())
                    continue;

                var childPath = parent.Path.Length == 0 ? commandName : $"{parent.Path} {commandName}";
                if (capturedByPath.Contains(childPath) || !seenChildPaths.Add(childPath))
                    continue;

                advertisedChildren.Add((childPath, parentIndex, commandIndex));
            }
        }

        var orderedAdvertisedChildren = advertisedChildren
            .OrderBy(child => child.Path, StringComparer.Ordinal)
            .ToArray();
        foreach (var child in orderedAdvertisedChildren.Take(32))
        {
            diagnostics.Add(new(
                "help_child_help_not_captured",
                $"inventory[{child.ParentIndex}].commands[{child.CommandIndex}].name",
                $"The captured parent advertises child help that was not captured: '{child.Path}'."));
        }
        if (orderedAdvertisedChildren.Length > 32)
            diagnostics.Add(new("help_child_diagnostics_truncated", "inventory",
                "Additional child help diagnostics were omitted."));

        return new(
            2,
            ReviewOnly: true,
            GrantsExecution: false,
            new GhCommandReviewProvenance(executable.ExecutablePath, executable.Sha256, DateTimeOffset.UtcNow),
            versionOutput,
            helpText,
            diagnostics,
            Failure: null,
            reviewedInventory);
    }

    private static bool IsCommandName(string name)
    {
        if (name.Length == 0 || name[0] is < 'a' or > 'z')
            return false;

        for (var i = 1; i < name.Length; i++)
        {
            var character = name[i];
            if (!(character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
                return false;
        }

        return true;
    }

    private static ProcessStartInfo CreateBaseStartInfo(GhExecutableIdentity executable)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable.ExecutablePath,
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        startInfo.Environment.Clear();
        if (OperatingSystem.IsWindows())
        {
            var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windowsDirectory))
                startInfo.Environment["SystemRoot"] = windowsDirectory;
        }

        startInfo.Environment["GH_PROMPT_DISABLED"] = "1";
        startInfo.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        startInfo.Environment["NO_COLOR"] = "1";
        return startInfo;
    }

    private static Task<InspectionCapture> RunVersionAsync(
        GhExecutableIdentity executable, int stepIndex, Func<Process, bool> processStarter,
        Action<int>? beforeValidation, CancellationToken cancellationToken)
    {
        var process = new Process { StartInfo = CreateVersionStartInfo(executable) };
        return StartAndCaptureAsync(process, executable, stepIndex, processStarter, beforeValidation, cancellationToken);
    }

    private static Task<InspectionCapture> RunHelpAsync(
        GhExecutableIdentity executable, int stepIndex, Func<Process, bool> processStarter,
        Action<int>? beforeValidation, CancellationToken cancellationToken)
    {
        var process = new Process { StartInfo = CreateHelpStartInfo(executable) };
        return StartAndCaptureAsync(process, executable, stepIndex, processStarter, beforeValidation, cancellationToken);
    }

    private static Task<InspectionCapture> RunFixedHelpAsync(
        GhExecutableIdentity executable, string path, int stepIndex, Func<Process, bool> processStarter,
        Action<int>? beforeValidation, CancellationToken cancellationToken)
    {
        var startInfo = CreateBaseStartInfo(executable);
        startInfo.ArgumentList.Add("repo");
        if (path == "repo view")
            startInfo.ArgumentList.Add("view");
        startInfo.ArgumentList.Add("--help");
        return StartAndCaptureAsync(new Process { StartInfo = startInfo }, executable, stepIndex,
            processStarter, beforeValidation, cancellationToken);
    }

    private static async Task<InspectionCapture> StartAndCaptureAsync(
        Process process, GhExecutableIdentity executable, int stepIndex,
        Func<Process, bool> processStarter, Action<int>? beforeValidation,
        CancellationToken cancellationToken)
    {
        using (process)
        {
            // Verify the original pin afresh for *each* fixed subprocess,
            // including the first. A successful earlier capture never
            // authorizes starting a replaced executable. The deadline remains
            // cooperative, and this is not an atomic pathname-to-process pin.
            using (var revalidation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                revalidation.CancelAfter(ExecutableRevalidationTimeout);
                var validationToken = revalidation.Token;
                try
                {
                    validationToken.ThrowIfCancellationRequested();
                    beforeValidation?.Invoke(stepIndex);
                    validationToken.ThrowIfCancellationRequested();
                    var current = await GhDiscovery.InspectAsync(executable.ExecutablePath, validationToken);
                    validationToken.ThrowIfCancellationRequested();
                    var currentIdentity = GhExecutableIdentity.TryCreate(current);
                    if (!currentIdentity.IsValid || !executable.Matches(currentIdentity.Value))
                        return InspectionCapture.Failed(current is null ? "executable_unavailable" : "executable_changed");
                    validationToken.ThrowIfCancellationRequested();
                    if (!processStarter(process))
                        return InspectionCapture.Failed("command_failed");
                }
                catch (OperationCanceledException)
                {
                    return InspectionCapture.Failed(cancellationToken.IsCancellationRequested ? "cancelled" :
                        revalidation.IsCancellationRequested ? "timed_out" : "command_failed");
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
                                                  IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    return InspectionCapture.Failed("executable_unavailable");
                }
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ExecutionTimeout);
            var stdout = ReadBoundedAsync(process.StandardOutput, process, timeout.Token);
            var stderr = ReadBoundedAsync(process.StandardError, process, timeout.Token);
            try
            {
                await Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdout, stderr);
            }
            catch (OutputLimitException)
            {
                TryKill(process);
                await WaitForExitAfterStopAsync(process);
                return InspectionCapture.Failed("output_limit_exceeded");
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                await WaitForExitAfterStopAsync(process);
                return InspectionCapture.Failed(cancellationToken.IsCancellationRequested ? "cancelled" : "timed_out");
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
            {
                TryKill(process);
                await WaitForExitAfterStopAsync(process);
                return InspectionCapture.Failed("command_failed");
            }

            if (cancellationToken.IsCancellationRequested)
                return InspectionCapture.Failed("cancelled");
            return process.ExitCode == 0
                ? InspectionCapture.Succeeded(await stdout)
                : InspectionCapture.Failed("command_failed");
        }
    }

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader,
        Process process,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var buffer = new char[2048];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
                return output.ToString();

            if (output.Length + read > MaximumOutputCharacters)
            {
                TryKill(process);
                throw new OutputLimitException();
            }

            output.Append(buffer, 0, read);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
                                          NotSupportedException or ObjectDisposedException)
        {
            // The process may exit while cancellation or output-limit handling is stopping it.
        }
    }

    private static async Task WaitForExitAfterStopAsync(Process process)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
                                          ObjectDisposedException or OperationCanceledException)
        {
            // Do not let cleanup block the caller if the child does not exit promptly.
        }
    }

    private static GhCommandReview Failure(string failure) =>
        new(
            2,
            ReviewOnly: true,
            GrantsExecution: false,
            Provenance: null,
            VersionOutput: null,
            HelpText: null,
            Diagnostics: Array.Empty<ValidationIssue>(),
            Failure: failure);

    private sealed record InspectionCapture(string? Output, string? Failure)
    {
        public static InspectionCapture Succeeded(string output) => new(output, null);
        public static InspectionCapture Failed(string failure) => new(null, failure);
    }

    private sealed class OutputLimitException : Exception;
}
