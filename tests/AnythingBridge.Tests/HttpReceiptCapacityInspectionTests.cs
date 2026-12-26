using AnythingBridge;
using System.Diagnostics;
using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AnythingBridge.Tests;

internal static class HttpReceiptCapacityInspectionTests
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows() &&
            !(OperatingSystem.IsMacOS() && MacOsRegularFile.IsSupportedArchitecture))
        {
            check(Throws(() => HttpReceiptStorage.InspectCapacity(Path.Combine(root, "unsupported-capacity"))),
                "Capacity inspection fails closed on unsupported platforms.");
            return;
        }

        // Resolve OS-managed fixture aliases only; production still refuses symlink ancestry.
        root = HttpReceiptRecoveryTests.ResolvePhysicalPath(root);
        var directory = Path.Combine(root, "receipt-capacity-inspection");
        HttpReceiptStorage.Initialize(directory);
        var client = Guid.NewGuid();
        var pending = Guid.NewGuid();
        var completed = Guid.NewGuid();
        var interrupted = Guid.NewGuid();
        using (var journal = HttpReceiptStorage.Open(directory))
        {
            foreach (var id in new[] { pending, completed, interrupted })
                check(journal.TryBegin(client, id), "Inspection fixture admits each synthetic receipt.");
            check(journal.TryComplete(client, completed), "Inspection fixture completes a synthetic receipt.");
            check(journal.TryInterrupt(client, interrupted), "Inspection fixture interrupts a synthetic receipt.");
        }

        var path = Path.Combine(directory, ExecutionReceiptJournal.FileName(false));
        var before = File.ReadAllBytes(path);
        var snapshot = HttpReceiptStorage.InspectCapacity(directory);
        check(snapshot is { Capacity: 64, Occupied: 3, Remaining: 61, Pending: 1, Completed: 1, Interrupted: 1 },
            "Inspection reports aggregate receipt capacity and states.");
        check(before.SequenceEqual(File.ReadAllBytes(path)), "Inspection leaves a pending journal byte-for-byte unchanged.");
        var cli = await RunCliAsync("http-receipt-status", directory);
        using var json = JsonDocument.Parse(cli.Output);
        var metadata = json.RootElement;
        check(cli.ExitCode == 0 && metadata.GetProperty("occupied").GetInt32() == 3 &&
              metadata.GetProperty("schemaVersion").GetInt32() == 1 && metadata.GetProperty("mode").GetString() == "http" &&
              metadata.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal).SetEquals(
                  ["schemaVersion", "mode", "capacity", "occupied", "remaining", "pending", "completed", "interrupted"]) &&
              before.SequenceEqual(File.ReadAllBytes(path)) &&
              !cli.Output.Contains(pending.ToString(), StringComparison.Ordinal) &&
              !cli.Output.Contains(client.ToString(), StringComparison.Ordinal) &&
              !cli.Output.Contains(directory, StringComparison.Ordinal),
            "CLI returns counts only without identifiers or paths.");
        check((await RunCliAsync("http-receipt-status")).ExitCode == 2 &&
              (await RunCliAsync("scoped-http-receipt-status", "relative-path")).ExitCode == 2,
            "CLI rejects missing and non-absolute arguments.");

        using (HttpReceiptStorage.Open(directory))
        {
            check(Throws(() => HttpReceiptStorage.InspectCapacity(directory)),
                "Inspection refuses an owned active writer.");
            var locked = await RunCliAsync("http-receipt-status", directory);
            check(locked.ExitCode == 2 && locked.Output.Length == 0 && !locked.Error.Contains(directory, StringComparison.Ordinal),
                "A distinct actual CLI process refuses the active writer, without disclosing the path.");
        }

        var wrongMode = Path.Combine(root, "receipt-capacity-wrong-mode");
        HttpReceiptStorage.Initialize(wrongMode, scoped: true);
        check(Throws(() => HttpReceiptStorage.InspectCapacity(wrongMode)), "Inspection refuses the wrong journal mode.");
        check(Throws(() => HttpReceiptStorage.InspectCapacity(Path.Combine(root, "receipt-capacity-missing"))),
            "Inspection refuses a missing journal.");

        var corruptDirectory = Path.Combine(root, "receipt-capacity-corrupt");
        HttpReceiptStorage.Initialize(corruptDirectory);
        var corruptPath = Path.Combine(corruptDirectory, ExecutionReceiptJournal.FileName(false));
        var corrupt = File.ReadAllBytes(corruptPath);
        corrupt[4] ^= 0x20;
        File.WriteAllBytes(corruptPath, corrupt);
        check(Throws(() => HttpReceiptStorage.InspectCapacity(corruptDirectory)), "Inspection refuses a malformed journal.");
        var malformed = await RunCliAsync("http-receipt-status", corruptDirectory);
        check(malformed.ExitCode == 2 && malformed.Output.Length == 0 &&
              malformed.Error.Trim() == "HTTP receipt capacity inspection failed.", "Malformed CLI inspection fails generically without data.");

        var wrongSizeDirectory = Path.Combine(root, "receipt-capacity-wrong-size");
        HttpReceiptStorage.Initialize(wrongSizeDirectory);
        var wrongSizePath = Path.Combine(wrongSizeDirectory, ExecutionReceiptJournal.FileName(false));
        using (var file = new FileStream(wrongSizePath, FileMode.Append, FileAccess.Write, FileShare.None))
            file.WriteByte(0x42);
        check(Throws(() => HttpReceiptStorage.InspectCapacity(wrongSizeDirectory)),
            "Inspection refuses a journal with a corrupt record size.");

        var fullDirectory = Path.Combine(root, "receipt-capacity-full");
        HttpReceiptStorage.Initialize(fullDirectory);
        using (var journal = HttpReceiptStorage.Open(fullDirectory))
            for (var index = 0; index < 64; index++)
                check(journal.TryBegin(client, Guid.NewGuid()), "Full-capacity fixture admits an available synthetic key.");
        check(HttpReceiptStorage.InspectCapacity(fullDirectory) is
            { Occupied: 64, Remaining: 0, Pending: 64, Completed: 0, Interrupted: 0 },
            "Inspection reports a full journal without recovering pending receipts.");

        var scopedDirectory = Path.Combine(root, "receipt-capacity-scoped");
        HttpReceiptStorage.Initialize(scopedDirectory, scoped: true);
        check(HttpReceiptStorage.InspectCapacity(scopedDirectory, scoped: true) is
            { Occupied: 0, Remaining: 64, Pending: 0, Completed: 0, Interrupted: 0 },
            "Inspection reports an empty scoped journal.");
        var scopedCli = await RunCliAsync("scoped-http-receipt-status", scopedDirectory);
        using var scopedJson = JsonDocument.Parse(scopedCli.Output);
        check(scopedCli.ExitCode == 0 && scopedJson.RootElement.GetProperty("mode").GetString() == "scoped-http" &&
              scopedJson.RootElement.GetProperty("remaining").GetInt32() == 64,
            "Distinct scoped inspection CLI returns the correct empty mode and capacity.");
        var wrongCli = await RunCliAsync("http-receipt-status", scopedDirectory);
        check(wrongCli.ExitCode == 2 && wrongCli.Output.Length == 0, "Legacy CLI refuses a scoped journal.");
        var permissionDirectory = Path.Combine(root, "receipt-capacity-insecure-mode");
        HttpReceiptStorage.Initialize(permissionDirectory);
        var permissionPath = Path.Combine(permissionDirectory, ExecutionReceiptJournal.FileName(false));
        if (OperatingSystem.IsWindows())
        {
            var insecureAcl = FileSystemAclExtensions.GetAccessControl(new FileInfo(permissionPath));
            insecureAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.Read, AccessControlType.Allow));
            FileSystemAclExtensions.SetAccessControl(new FileInfo(permissionPath), insecureAcl);
        }
        else
            File.SetUnixFileMode(permissionPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        check(Throws(() => HttpReceiptStorage.InspectCapacity(permissionDirectory)), "Inspection refuses a non-private journal ACL or mode.");
        var mixedDirectory = Path.Combine(root, "receipt-capacity-mixed-mode");
        HttpReceiptStorage.Initialize(mixedDirectory);
        File.Copy(Path.Combine(scopedDirectory, ExecutionReceiptJournal.FileName(true)), Path.Combine(mixedDirectory, ExecutionReceiptJournal.FileName(true)));
        check(Throws(() => HttpReceiptStorage.InspectCapacity(mixedDirectory)), "Inspection refuses a mixed-mode directory.");

        string specialPath;
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var specialDirectory = Path.Combine(root, "receipt-capacity-special");
            HttpReceiptStorage.Initialize(specialDirectory);
            specialPath = Path.Combine(specialDirectory, ExecutionReceiptJournal.FileName(false));
            File.Delete(specialPath);
            check(Mkfifo(specialPath, Convert.ToUInt32("600", 8)) == 0 &&
                  (await RunCliAsync("http-receipt-status", specialDirectory)).ExitCode == 2,
                "Inspection refuses a FIFO journal.");
        }
        else
        {
            var deviceDirectory = Path.Combine(root, "receipt-capacity-device");
            HttpReceiptStorage.Initialize(deviceDirectory);
            specialPath = Path.Combine(deviceDirectory, ExecutionReceiptJournal.FileName(false));
            File.Delete(specialPath);
            Directory.CreateDirectory(specialPath);
            check(Throws(() => HttpReceiptStorage.InspectCapacity(deviceDirectory)),
                "Inspection refuses a directory in place of a regular journal file.");
        }

        var symlinkDirectory = Path.Combine(root, "receipt-capacity-symlink");
        HttpReceiptStorage.Initialize(symlinkDirectory);
        var symlinkPath = Path.Combine(symlinkDirectory, ExecutionReceiptJournal.FileName(false));
        File.Delete(symlinkPath);
        try
        {
            File.CreateSymbolicLink(symlinkPath, specialPath);
            check(Throws(() => HttpReceiptStorage.InspectCapacity(symlinkDirectory)), "Inspection refuses a symlink journal.");
        }
        catch (Exception exception) when (OperatingSystem.IsWindows() && exception is IOException or UnauthorizedAccessException or
                                          PlatformNotSupportedException or System.Security.SecurityException)
        {
            Console.WriteLine("Symlink inspection fixture skipped: this Windows host does not permit creating symlinks.");
        }
    }

    private static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or System.Security.SecurityException or NotSupportedException)
        { return true; }
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunCliAsync(params string[] arguments)
    {
        var pin = await HttpReceiptRecoveryTests.ResolveRuntimeHostPinAsync();
        if (!await pin.MatchesCurrentAsync(CancellationToken.None)) throw new InvalidOperationException("Fixture host changed.");
        var start = DotnetSdkHostProbe.CreateStartInfo(pin);
        start.ArgumentList.Clear();
        start.ArgumentList.Add(typeof(HttpReceiptStorage).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start owned receipt CLI fixture.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: false);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int Mkfifo(string path, uint mode);
}
