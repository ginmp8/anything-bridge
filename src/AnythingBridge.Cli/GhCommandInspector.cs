using System.Diagnostics;
using System.Text;

namespace AnythingBridge;

public sealed record GhCommandReviewProvenance(
    string ExecutablePath,
    string ExecutableSha256,
    DateTimeOffset CapturedAtUtc);

/// <summary>Review-only output from bounded `gh version` and `gh --help` inspection commands.</summary>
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

/// <summary>Review of one explicitly selected built-in root subtree.</summary>
public sealed record GhCommandTreeReview(string SelectedRoot, string Scope, GhCommandReview Review);

/// <summary>
/// Runs gh version and bounded help requests. Captured help never creates execution permissions
/// or a repository metadata grant.
/// </summary>
public static class GhCommandInspector
{
    public const int CurrentSchemaVersion = 3;
    public const int MaximumInventoryEntries = 128;
    public const int MaximumCommandDepth = 8;
    private static readonly TimeSpan ExecutionTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ExecutableRevalidationTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InspectionTimeout = TimeSpan.FromSeconds(60);
    private const int MaximumOutputCharacters = 64 * 1024;
    private const int MaximumDiagnostics = 512;

    public static Task<GhCommandReview> InspectAsync(
        GhExecutableIdentity executable,
        CancellationToken cancellationToken = default) =>
        InspectAsync(executable, static process => process.Start(), null, cancellationToken);

    public static async Task<GhCommandTreeReview> InspectRootAsync(
        GhExecutableIdentity executable, string root, CancellationToken cancellationToken = default) =>
        await InspectRootAsync(executable, root, static process => process.Start(), null, cancellationToken);

    internal static async Task<GhCommandTreeReview> InspectRootAsync(
        GhExecutableIdentity executable, string root, Func<Process, bool> processStarter,
        Action<int>? beforeValidation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(processStarter);
        GhCommandTreeReview Result(GhCommandReview review) => new(root, "selected-root-subtree", review);
        if (!GhHelpInventory.IsCommandName(root))
            return Result(Failure("root_invalid"));

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(InspectionTimeout);
        InspectionLocation location;
        try { location = InspectionLocation.Create(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return Result(Failure("isolation_unavailable")); }
        using var ownedLocation = location;
        GhCommandReview Failed(string failure) => Failure(
            failure == "cancelled" && budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                ? "timed_out" : failure);

        var version = await RunVersionAsync(executable, location.Path, 0, processStarter, beforeValidation, budget.Token);
        if (version.Failure is not null) return Result(Failed(version.Failure));
        var help = await RunHelpAsync(executable, location.Path, 1, processStarter, beforeValidation, budget.Token);
        if (help.Failure is not null) return Result(Failed(help.Failure));
        var rootInventory = GhHelpInventory.Parse("", help.Output!);
        if (!GhHelpInventory.IsUnambiguousBuiltInRoot(help.Output!, root, rootInventory))
            return Result(Failure("root_not_recognized"));

        var rootCapture = await RunFixedHelpAsync(executable, location.Path, root, 2, processStarter,
            beforeValidation, budget.Token);
        if (rootCapture.Failure is not null) return Result(Failed(rootCapture.Failure));
        var inventory = new List<GhHelpInventory> { GhHelpInventory.Parse(root, rootCapture.Output!) };
        var pending = new Queue<(string Path, int Depth)>();
        var known = new HashSet<string>(StringComparer.Ordinal) { root };
        var diagnostics = new List<ValidationIssue>();
        var step = 3;
        void QueueChildren(GhHelpInventory parent, int depth)
        {
            if (!parent.PathMatches || !parent.CommandTreeComplete || parent.Commands.Count == 0) return;
            if (depth >= MaximumCommandDepth)
            {
                diagnostics.Add(new("help_depth_limit", $"inventory[{inventory.Count - 1}].path", "Nested command help exceeds the depth limit."));
                return;
            }
            // Preserve the existing priority for reviewed repository metadata inside this subtree.
            var commands = parent.Path == "repo"
                ? parent.Commands.OrderBy(command => command.Name == "view" ? 0 : 1)
                : parent.Commands.AsEnumerable();
            foreach (var command in commands)
            {
                if (!IsCommandName(command.Name)) continue;
                var path = $"{parent.Path} {command.Name}";
                if (!known.Add(path)) continue;
                if (known.Count > MaximumInventoryEntries)
                {
                    known.Remove(path);
                    if (diagnostics.All(issue => issue.Code != "help_inventory_truncated"))
                        diagnostics.Add(new("help_inventory_truncated", "inventory", "Nested command help exceeds the inventory entry limit."));
                    continue;
                }
                pending.Enqueue((path, depth + 1));
            }
        }
        QueueChildren(inventory[0], 1);
        while (pending.TryDequeue(out var item))
        {
            if (budget.IsCancellationRequested)
                return Result(Failed(cancellationToken.IsCancellationRequested ? "cancelled" : "timed_out"));
            var captured = await RunFixedHelpAsync(executable, location.Path, item.Path, step++, processStarter,
                beforeValidation, budget.Token);
            if (captured.Failure is not null) return Result(Failed(captured.Failure));
            var child = GhHelpInventory.Parse(item.Path, captured.Output!);
            inventory.Add(child);
            QueueChildren(child, item.Depth);
        }
        if (cancellationToken.IsCancellationRequested) return Result(Failed("cancelled"));
        if (budget.IsCancellationRequested) return Result(Failed("timed_out"));
        var review = CreateReview(executable, version.Output!, rootCapture.Output!, inventory, diagnostics);
        return Result(review);
    }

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

        using var inspectionBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        inspectionBudget.CancelAfter(InspectionTimeout);
        var inspectionToken = inspectionBudget.Token;
        InspectionLocation location;
        try
        {
            location = InspectionLocation.Create();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Failure("isolation_unavailable");
        }
        using var ownedLocation = location;
        GhCommandReview Failed(string failure) => Failure(
            failure == "cancelled" && inspectionBudget.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                ? "timed_out"
                : failure);

        var version = await RunVersionAsync(executable, location.Path, 0, processStarter, beforeValidation, inspectionToken);
        if (version.Failure is not null)
            return Failed(version.Failure);

        var help = await RunHelpAsync(executable, location.Path, 1, processStarter, beforeValidation, inspectionToken);
        if (help.Failure is not null)
            return Failed(help.Failure);

        var inventory = new List<GhHelpInventory> { GhHelpInventory.Parse("", help.Output!) };
        var discoveryDiagnostics = new List<ValidationIssue>();
        var pending = new Queue<(string Path, int Depth)>();
        var knownPaths = new HashSet<string>(StringComparer.Ordinal) { "" };
        var discoveryLimitReported = false;
        var stepIndex = 2;

        void QueueChildren(GhHelpInventory parent, int depth)
        {
            if (!parent.PathMatches || !parent.CommandTreeComplete || parent.Commands.Count == 0)
                return;
            if (depth >= MaximumCommandDepth)
            {
                discoveryDiagnostics.Add(new("help_depth_limit", $"inventory[{inventory.Count - 1}].path",
                    "Nested command help exceeds the depth limit."));
                return;
            }

            foreach (var command in parent.Commands)
            {
                if (!GhHelpInventory.IsCommandName(command.Name))
                    continue;
                var path = parent.Path.Length == 0 ? command.Name : $"{parent.Path} {command.Name}";
                if (knownPaths.Contains(path))
                    continue;
                if (knownPaths.Count >= MaximumInventoryEntries)
                {
                    if (!discoveryLimitReported)
                    {
                        discoveryDiagnostics.Add(new("help_inventory_truncated", "inventory",
                            "Nested command help exceeds the inventory entry limit."));
                        discoveryLimitReported = true;
                    }
                    return;
                }

                knownPaths.Add(path);
                pending.Enqueue((path, depth + 1));
            }
        }

        // Keep the already-supported repository metadata help reachable even when a
        // new gh release advertises more commands than the bounded inventory can hold.
        // A preferred child is still inspected only if recognized built-in help lists it.
        foreach (var preferred in new[] { "repo", "repo view" })
        {
            var separator = preferred.LastIndexOf(' ');
            var parentPath = separator < 0 ? "" : preferred[..separator];
            var name = preferred[(separator + 1)..];
            var parent = inventory.FirstOrDefault(entry => entry.Path == parentPath);
            if (parent is null || !parent.PathMatches || !parent.CommandTreeComplete ||
                !parent.Commands.Any(command => command.Name == name))
                continue;
            var captured = await RunFixedHelpAsync(executable, location.Path, preferred, stepIndex++, processStarter,
                beforeValidation, inspectionToken);
            if (captured.Failure is not null)
                return Failed(captured.Failure);
            knownPaths.Add(preferred);
            inventory.Add(GhHelpInventory.Parse(preferred, captured.Output!));
        }

        foreach (var entry in inventory)
            QueueChildren(entry, entry.Path.Length == 0 ? 0 : entry.Path.Split(' ').Length);
        while (pending.TryDequeue(out var item))
        {
            if (inspectionToken.IsCancellationRequested)
                return Failed(cancellationToken.IsCancellationRequested ? "cancelled" : "timed_out");

            // Only strict command names parsed from recognized built-in sections reach this fixed --help path.
            var target = await RunFixedHelpAsync(executable, location.Path, item.Path, stepIndex++, processStarter,
                beforeValidation, inspectionToken);
            if (target.Failure is not null)
                return Failed(target.Failure);
            var child = GhHelpInventory.Parse(item.Path, target.Output!);
            inventory.Add(child);
            QueueChildren(child, item.Depth);
        }

        if (cancellationToken.IsCancellationRequested)
            return Failed("cancelled");
        if (inspectionBudget.IsCancellationRequested)
            return Failed("timed_out");
        return CreateReview(executable, version.Output!, help.Output!, inventory, discoveryDiagnostics);
    }

    internal static ProcessStartInfo CreateVersionStartInfo(GhExecutableIdentity executable, string inspectionDirectory)
    {
        var startInfo = CreateBaseStartInfo(executable, inspectionDirectory);
        startInfo.ArgumentList.Add("version");
        return startInfo;
    }

    internal static ProcessStartInfo CreateHelpStartInfo(GhExecutableIdentity executable, string inspectionDirectory)
    {
        var startInfo = CreateBaseStartInfo(executable, inspectionDirectory);
        startInfo.ArgumentList.Add("help");
        return startInfo;
    }

    internal static GhCommandReview CreateReview(
        GhExecutableIdentity executable,
        string versionOutput,
        string helpText, IReadOnlyList<GhHelpInventory>? inventory = null,
        IReadOnlyList<ValidationIssue>? discoveryDiagnostics = null)
    {
        var capturedInventory = (inventory ?? [GhHelpInventory.Parse("", helpText)]).ToArray();
        var reviewedInventory = capturedInventory.ToArray();
        var diagnostics = new List<ValidationIssue>
        {
            new("manual_review_required", "helpText",
                "The inventory describes help, not permissions. Unrecognized syntax requires review.")
        };
        void AddDiagnostic(ValidationIssue issue)
        {
            if (diagnostics.Count < MaximumDiagnostics)
                diagnostics.Add(issue);
            else if (diagnostics.All(existing => existing.Code != "help_diagnostics_truncated"))
                diagnostics.Add(new("help_diagnostics_truncated", "diagnostics", "Additional diagnostics were omitted."));
        }

        for (var i = 0; i < capturedInventory.Length; i++)
            foreach (var issue in capturedInventory[i].Diagnostics)
                AddDiagnostic(issue with { Field = $"inventory[{i}].{issue.Field}" });
        if (discoveryDiagnostics is not null)
            foreach (var issue in discoveryDiagnostics)
                AddDiagnostic(issue);

        // Captured parent syntax establishes links; alias and plugin notices do not expand into help paths.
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
                AddDiagnostic(new("help_parent_not_captured", field, "The parent help was not captured."));
            else if (parents.Skip(1).Any() || !parent.PathMatches || !parent.CommandTreeComplete)
                AddDiagnostic(new("help_parent_ambiguous", field, "The parent help cannot establish an unambiguous child link."));
            else if (!parent.Commands.Any(command => command.Name == childName))
                AddDiagnostic(new("help_child_not_listed", field, "The captured parent help does not list this child."));
            else if (!entry.PathMatches)
                AddDiagnostic(new("help_child_path_mismatch", field, "The captured child usage does not match its command path."));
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
            if (!parent.PathMatches || !parent.CommandTreeComplete || parentEntries.Skip(1).Any())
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
        foreach (var child in orderedAdvertisedChildren)
            reviewedInventory[child.ParentIndex] = reviewedInventory[child.ParentIndex] with { NeedsReview = true };
        foreach (var child in orderedAdvertisedChildren.Take(32))
        {
            AddDiagnostic(new(
                "help_child_help_not_captured",
                $"inventory[{child.ParentIndex}].commands[{child.CommandIndex}].name",
                $"The captured parent advertises child help that was not captured: '{child.Path}'."));
        }
        if (orderedAdvertisedChildren.Length > 32)
            AddDiagnostic(new("help_child_diagnostics_truncated", "inventory",
                "Additional child help diagnostics were omitted."));

        return new(
            CurrentSchemaVersion,
            ReviewOnly: true,
            GrantsExecution: false,
            new GhCommandReviewProvenance(executable.ExecutablePath, executable.Sha256, DateTimeOffset.UtcNow),
            versionOutput,
            helpText,
            diagnostics,
            Failure: null,
            reviewedInventory);
    }

    private static bool IsCommandName(string name) => GhHelpInventory.IsCommandName(name);

    private static ProcessStartInfo CreateBaseStartInfo(GhExecutableIdentity executable, string inspectionDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable.ExecutablePath,
            WorkingDirectory = inspectionDirectory,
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
        startInfo.Environment["GH_CONFIG_DIR"] = Path.Combine(inspectionDirectory, "gh-config");
        startInfo.Environment["HOME"] = inspectionDirectory;
        startInfo.Environment["XDG_CONFIG_HOME"] = Path.Combine(inspectionDirectory, "xdg-config");
        if (OperatingSystem.IsWindows())
        {
            startInfo.Environment["USERPROFILE"] = inspectionDirectory;
            startInfo.Environment["APPDATA"] = System.IO.Path.Combine(inspectionDirectory, "appdata");
            startInfo.Environment["LOCALAPPDATA"] = System.IO.Path.Combine(inspectionDirectory, "localappdata");
        }
        return startInfo;
    }

    private static Task<InspectionCapture> RunVersionAsync(
        GhExecutableIdentity executable, string inspectionDirectory, int stepIndex, Func<Process, bool> processStarter,
        Action<int>? beforeValidation, CancellationToken cancellationToken)
    {
        var process = new Process { StartInfo = CreateVersionStartInfo(executable, inspectionDirectory) };
        return StartAndCaptureAsync(process, executable, stepIndex, processStarter, beforeValidation, cancellationToken);
    }

    private static Task<InspectionCapture> RunHelpAsync(
        GhExecutableIdentity executable, string inspectionDirectory, int stepIndex, Func<Process, bool> processStarter,
        Action<int>? beforeValidation, CancellationToken cancellationToken)
    {
        var process = new Process { StartInfo = CreateHelpStartInfo(executable, inspectionDirectory) };
        return StartAndCaptureAsync(process, executable, stepIndex, processStarter, beforeValidation, cancellationToken);
    }

    private static Task<InspectionCapture> RunFixedHelpAsync(
        GhExecutableIdentity executable, string inspectionDirectory, string path, int stepIndex, Func<Process, bool> processStarter,
        Action<int>? beforeValidation, CancellationToken cancellationToken)
    {
        var components = path.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (path.Length > MaximumCommandDepth * 129 || components.Length is 0 or > MaximumCommandDepth ||
            components.Any(component => !IsCommandName(component)))
            return Task.FromResult(InspectionCapture.Failed("invalid_help_path"));

        var startInfo = CreateBaseStartInfo(executable, inspectionDirectory);
        foreach (var component in components)
            startInfo.ArgumentList.Add(component);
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
                await ProcessTreeStopper.WaitForCompletionAsync(timeout.Token, process.WaitForExitAsync(timeout.Token), stdout, stderr);
            }
            catch (OutputLimitException)
            {
                ProcessTreeStopper.TryKill(process);
                await WaitForExitAfterStopAsync(process);
                return InspectionCapture.Failed("output_limit_exceeded");
            }
            catch (OperationCanceledException)
            {
                ProcessTreeStopper.TryKill(process);
                await WaitForExitAfterStopAsync(process);
                return InspectionCapture.Failed(cancellationToken.IsCancellationRequested ? "cancelled" : "timed_out");
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
            {
                ProcessTreeStopper.TryKill(process);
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
                ProcessTreeStopper.TryKill(process);
                throw new OutputLimitException();
            }

            output.Append(buffer, 0, read);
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

    private sealed class InspectionLocation : IDisposable
    {
        private readonly string _marker;
        private readonly string _ownershipToken;
        public string Path { get; }

        private InspectionLocation(string path, string marker, string ownershipToken) =>
            (Path, _marker, _ownershipToken) = (path, marker, ownershipToken);

        public static InspectionLocation Create()
        {
            var directory = Directory.CreateTempSubdirectory("anythingbridge-gh-inspect-");
            var path = directory.FullName;
            try
            {
                if (OperatingSystem.IsWindows())
                    FileSystemAclExtensions.SetAccessControl(directory, HttpClientGrantStore.CreatePrivateDirectorySecurity());
                else
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var token = Guid.NewGuid().ToString("N");
                var marker = System.IO.Path.Combine(path, ".anythingbridge-owner");
                using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(Encoding.ASCII.GetBytes(token));
                return new(path, marker, token);
            }
            catch
            {
                // Allocation was atomic. Before any child starts, only remove the empty owned directory.
                try { Directory.Delete(path, recursive: false); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }

        public void Dispose()
        {
            try
            {
                if (!Directory.Exists(Path) || (File.GetAttributes(Path) & FileAttributes.ReparsePoint) != 0 ||
                    !File.Exists(_marker) || (File.GetAttributes(_marker) & FileAttributes.ReparsePoint) != 0 ||
                    new FileInfo(_marker).Length != _ownershipToken.Length)
                    return;
                // Bound and attest the cleanup marker, do not follow a final link or read an arbitrary file.
                using (var marker = OperatingSystem.IsLinux() ? LinuxRegularFile.OpenRead(_marker)
                    : OperatingSystem.IsWindows() && WindowsRegularFile.TryGetIdentity(_marker, out var identity)
                        ? WindowsRegularFile.OpenRead(_marker, identity)
                        : !OperatingSystem.IsWindows() ? new FileStream(_marker, FileMode.Open, FileAccess.Read, FileShare.Read)
                        : throw new IOException("Inspection ownership marker is not a regular file."))
                {
                    if (marker.Length != _ownershipToken.Length) return;
                    Span<byte> bytes = stackalloc byte[32];
                    marker.ReadExactly(bytes);
                    if (!bytes.SequenceEqual(Encoding.ASCII.GetBytes(_ownershipToken))) return;
                }
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Never mask the inspection result or broaden cleanup after an ownership or deletion failure.
            }
        }
    }
}
