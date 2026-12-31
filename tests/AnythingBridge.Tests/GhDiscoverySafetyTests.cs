using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using AnythingBridge;
using Microsoft.Win32.SafeHandles;

namespace AnythingBridge.Tests;

internal static class GhDiscoverySafetyTests
{
    private const string Account = "fixture-account";
    private const string ClientId = "discovery-safety-client";
    private const uint FsctlSetReparsePoint = 0x000900A4;
    private const uint IoReparseTagMountPoint = 0xA0000003;

    private static void CheckConfigDirectories(Action<bool, string> check)
    {
        var root = OperatingSystem.IsWindows() ? @"C:\fixture" : "/fixture";
        var xdg = Path.Combine(root, "custom");
        check(TrustedGhProfile.ResolveConfigDirectory(false, root, xdg) == Path.Combine(xdg, "gh"),
            "Unix uses XDG_CONFIG_HOME/gh when set.");
        check(TrustedGhProfile.ResolveConfigDirectory(false, root, "") == Path.Combine(root, ".config", "gh"),
            "Unix falls back to HOME/.config/gh for empty XDG_CONFIG_HOME.");
        check(TrustedGhProfile.ResolveConfigDirectory(true, root, xdg) == Path.Combine(root, "GitHub CLI"),
            "Windows uses AppData/GitHub CLI regardless of XDG_CONFIG_HOME.");
        check(TrustedGhProfile.ResolveConfigDirectory(false, root, "relative") is null &&
              TrustedGhProfile.ResolveConfigDirectory(false, "", null) is null &&
              TrustedGhProfile.ResolveConfigDirectory(true, "relative", null) is null,
            "Profile resolution rejects relative or missing configuration roots.");
    }

    internal static async Task RunAsync(Action<bool, string> check, string testRoot)
    {
        CheckConfigDirectories(check);

        if (OperatingSystem.IsLinux() &&
            RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            var unsupportedRoot = CreatePrivateDirectory(Path.Combine(testRoot, "unsupported-native-discovery"));
            var unsupportedPath = Path.Combine(unsupportedRoot, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
            await File.WriteAllTextAsync(unsupportedPath, "inert unsupported-platform fixture\n");
            SetExecutableMode(unsupportedPath);
            check(await GhDiscovery.InspectAsync(unsupportedPath) is null,
                "Linux executable inspection fails closed without a supported native identity check");
            Console.WriteLine("Executable discovery checks skipped: Linux native identity is unavailable on this architecture.");
            return;
        }

        if (OperatingSystem.IsMacOS() && !MacOsRegularFile.IsSupportedArchitecture)
        {
            var unsupportedRoot = CreatePrivateDirectory(Path.Combine(testRoot, "unsupported-native-discovery"));
            var unsupportedPath = Path.Combine(unsupportedRoot, "gh");
            await File.WriteAllTextAsync(unsupportedPath, "inert unsupported-platform fixture\n");
            SetExecutableMode(unsupportedPath);
            check(await GhDiscovery.InspectAsync(unsupportedPath) is null,
                "macOS executable inspection fails closed without a supported native identity ABI");
            Console.WriteLine("Executable discovery checks not run: macOS native identity supports x64/arm64 only.");
            return;
        }

        var root = CreatePrivateDirectory(Path.Combine(testRoot, "gh-discovery-safety-" + Guid.NewGuid().ToString("N")));
        var tools = CreatePrivateDirectory(Path.Combine(root, "tools"));
        var executableName = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        var executablePath = Path.Combine(tools, executableName);
        var fixtureBytes = Encoding.ASCII.GetBytes("synthetic inert gh discovery fixture\n");
        await File.WriteAllBytesAsync(executablePath, fixtureBytes);
        SetExecutableMode(executablePath);

        if (OperatingSystem.IsLinux() && !LinuxRegularFile.TryGetIdentity(executablePath, out _))
        {
            check(await GhDiscovery.InspectAsync(executablePath) is null,
                "Linux without required statx support fails closed for executable inspection");
            Console.WriteLine("Executable discovery checks skipped: required Linux statx support is unavailable.");
            return;
        }

        if (OperatingSystem.IsMacOS() && !MacOsRegularFile.TryGetIdentity(executablePath, out _))
        {
            check(await GhDiscovery.InspectAsync(executablePath) is null,
                "macOS without required lstat/fstat symbols fails closed for executable inspection");
            check(false, "supported macOS runner must expose the required inode64 ABI for an inert regular file");
            return;
        }

        var discovered = await GhDiscovery.FindAsync(tools);
        if (OperatingSystem.IsMacOS())
            check(discovered is not null, "macOS fingerprints an inert regular executable using native identity");
        check(await GhDiscovery.InspectAsync(Path.Combine(tools, "not-present", executableName)) is null,
            "inspection reports missing executable paths as unavailable inventory");

        var oversizedPath = Path.Combine(tools, "oversized", executableName);
        Directory.CreateDirectory(Path.GetDirectoryName(oversizedPath)!);
        await using (var oversized = new FileStream(oversizedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            oversized.SetLength(GhDiscovery.MaximumExecutableBytes + 1);
        check(await GhDiscovery.InspectAsync(oversizedPath) is null,
            "inspection rejects an executable larger than the byte limit");

        var tooDeep = Path.Combine(
            Path.GetPathRoot(root)!,
            string.Join(Path.DirectorySeparatorChar,
                Enumerable.Repeat("segment", GhDiscovery.MaximumPathSegments + 1)),
            executableName);
        check(await GhDiscovery.InspectAsync(tooDeep) is null,
            "inspection rejects paths with too many components before probing them");
        check(await GhDiscovery.InspectAsync(Path.GetPathRoot(root) + new string('x', GhDiscovery.MaximumPathLength)) is null,
            "inspection rejects an oversized absolute path before filesystem access");

        using (var cancellation = new CancellationTokenSource())
        {
            var cancelDuringReadPath = Path.Combine(tools, "cancel-during-read", executableName);
            Directory.CreateDirectory(Path.GetDirectoryName(cancelDuringReadPath)!);
            await using (var large = new FileStream(cancelDuringReadPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                large.SetLength(GhDiscovery.MaximumExecutableBytes);
            SetExecutableMode(cancelDuringReadPath);

            var inspection = GhDiscovery.InspectAsync(cancelDuringReadPath, cancellation.Token);
            var wasStillReading = !inspection.IsCompleted;
            await cancellation.CancelAsync();
            var callerCancellationObserved = false;
            try
            {
                await inspection;
            }
            catch (OperationCanceledException exception) when (exception.CancellationToken == cancellation.Token)
            {
                callerCancellationObserved = true;
            }

            check(wasStillReading && callerCancellationObserved,
                "caller cancellation interrupts asynchronous hashing and preserves its token");

            check(await GhDiscovery.InspectWithTimeoutForTestsAsync(
                      cancelDuringReadPath, TimeSpan.FromMilliseconds(1)) is null,
                "the cooperative discovery deadline bounds a long asynchronous hash");
        }

        if (OperatingSystem.IsWindows())
            check(await GhDiscovery.InspectAsync(@"\\invalid-host\never-read\gh.exe") is null,
                "a UNC executable path is rejected before filesystem access");

        var alias = Path.Combine(root, "tools-alias");
        if (TryCreateDirectoryLink(alias, tools))
        {
            Integration? throughAlias;
            try
            {
                throughAlias = await GhDiscovery.FindAsync(alias);
            }
            finally
            {
                RemoveOwnedDirectoryLink(alias);
            }
            check(throughAlias is not null && discovered is not null &&
                  throughAlias.ExecutablePath == discovered.ExecutablePath &&
                  throughAlias.Sha256 == discovered.Sha256,
                "a PATH directory link resolves to the target executable's physical identity");
            check(new DirectoryInfo(alias).LinkTarget is null && !Directory.Exists(alias) &&
                  File.Exists(executablePath),
                "removing the alias fixture preserves the original target executable");
        }
        else
        {
            Console.WriteLine("Directory-link discovery checks skipped because this host does not permit creating links.");
        }

        var loop = Path.Combine(root, "loop");
        if (TryCreateDirectoryLink(loop, loop))
        {
            // Remove the fixture link itself, never recursively walk a cyclic Windows junction.
            // Capture the discovery result separately so teardown cannot replace an assertion failure.
            bool cycleRejected;
            try
            {
                cycleRejected = await GhDiscovery.FindAsync(loop) is null;
                if (!cycleRejected)
                    Console.Error.WriteLine("Discovery unexpectedly accepted the cyclic fixture before teardown.");
            }
            finally
            {
                RemoveOwnedDirectoryLink(loop);
            }
            check(cycleRejected, "a cyclic PATH directory link is rejected without escaping discovery");
            check(new DirectoryInfo(loop).LinkTarget is null && !Directory.Exists(loop) && !File.Exists(loop),
                "cyclic fixture link was removed before recursive scratch cleanup");
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
        {
            await VerifyParentLinkDriftAsync(root, check);
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows() ||
            (OperatingSystem.IsMacOS() && MacOsRegularFile.IsSupportedArchitecture))
        {
            await VerifyFinalOpenObjectDriftAsync(root, check);
        }
        else
        {
            Console.WriteLine("Executable identity drift checks not run: no supported native identity helper is available.");
        }
        await VerifyFifoReplacementIsNonblockingAsync(root, check);
    }

    private static async Task VerifyFinalOpenObjectDriftAsync(string root, Action<bool, string> check)
    {
        var scenario = CreatePrivateDirectory(Path.Combine(root, "final-open-object-drift"));
        var executablePath = Path.Combine(scenario, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        var replacementPath = Path.Combine(scenario, "replacement");
        await File.WriteAllBytesAsync(executablePath, Encoding.ASCII.GetBytes("version-one-0000\n"));
        await File.WriteAllBytesAsync(replacementPath, Encoding.ASCII.GetBytes("version-two-0000\n"));
        SetExecutableMode(executablePath);
        SetExecutableMode(replacementPath);

        var replacement = await GhDiscovery.InspectWithTimeoutForTestsAsync(
            executablePath,
            TimeSpan.FromSeconds(2),
            beforeFinalOpen: () =>
            {
                File.Delete(executablePath);
                File.Move(replacementPath, executablePath);
            });
        check(replacement is null,
            "inspection rejects a same-size regular-file replacement between metadata check and final open");

        var linkTargetPath = Path.Combine(scenario, "link-target");
        await File.WriteAllBytesAsync(executablePath, Encoding.ASCII.GetBytes("version-one-0000\n"));
        await File.WriteAllBytesAsync(linkTargetPath, Encoding.ASCII.GetBytes("version-two-0000\n"));
        SetExecutableMode(executablePath);
        SetExecutableMode(linkTargetPath);
        var linked = false;
        var throughFinalLink = await GhDiscovery.InspectWithTimeoutForTestsAsync(
            executablePath,
            TimeSpan.FromSeconds(2),
            beforeFinalOpen: () =>
            {
                File.Delete(executablePath);
                linked = TryCreateFileLink(executablePath, linkTargetPath);
            });
        if (linked)
        {
            var rejected = throughFinalLink is null;
            File.Delete(executablePath);
            check(rejected, "inspection rejects a final symlink introduced after metadata validation");
        }
        else
        {
            Console.WriteLine("Final symlink drift check skipped because this host does not permit creating file links.");
        }
    }

    private static async Task VerifyFifoReplacementIsNonblockingAsync(string root, Action<bool, string> check)
    {
        var linuxSupported = OperatingSystem.IsLinux() &&
                             RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;
        var macOsSupported = OperatingSystem.IsMacOS() && MacOsRegularFile.IsSupportedArchitecture;
        if (!linuxSupported && !macOsSupported)
        {
            Console.WriteLine("FIFO replacement check not run: this platform has no supported nonblocking peer-release path.");
            return;
        }

        var scenario = CreatePrivateDirectory(Path.Combine(root, "final-open-fifo-drift"));
        var executablePath = Path.Combine(scenario, "gh");
        await File.WriteAllBytesAsync(executablePath, Encoding.ASCII.GetBytes("inert regular executable\n"));
        SetExecutableMode(executablePath);

        var finalOpenReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inspection = Task.Run(async () => await GhDiscovery.InspectWithTimeoutForTestsAsync(
            executablePath,
            TimeSpan.FromSeconds(3),
            beforeFinalOpen: () =>
            {
                File.Delete(executablePath);
                var created = macOsSupported
                    ? MkfifoMacOs(executablePath, 0x180)
                    : Mkfifo(executablePath, 0x180);
                if (created != 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                finalOpenReached.TrySetResult();
            }));
        await finalOpenReached.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var returnedWithoutPeer = await Task.WhenAny(inspection, Task.Delay(TimeSpan.FromSeconds(1))) == inspection;
        if (linuxSupported)
        {
            var peer = Task.Run(() => OpenFifoReadWritePeer(executablePath));
            await peer.WaitAsync(TimeSpan.FromSeconds(2));
        }
        else if (!returnedWithoutPeer)
        {
            // Darwin's nonblocking write-only FIFO open returns immediately. If
            // discovery unexpectedly used a blocking read open, this pairs with
            // that pending reader and releases it before the bounded wait below.
            var peer = Task.Run(() => OpenDarwinFifoWritePeer(executablePath));
            await peer.WaitAsync(TimeSpan.FromSeconds(2));
        }
        var result = await inspection.WaitAsync(TimeSpan.FromSeconds(2));
        check(returnedWithoutPeer && result is null,
            "inspection rejects a FIFO introduced after metadata validation without waiting for a peer");
    }

    private static async Task VerifyParentLinkDriftAsync(string root, Action<bool, string> check)
    {
        var scenario = CreatePrivateDirectory(Path.Combine(root, "prestart-parent-link"));
        var profileDirectory = CreatePrivateDirectory(Path.Combine(scenario, "profile"));
        await File.WriteAllTextAsync(Path.Combine(profileDirectory, "hosts.yml"),
            "github.com:\n  user: " + Account + "\n", new UTF8Encoding(false));
        var profile = TrustedGhProfile.TryCreate(Account, profileDirectory).Value
            ?? throw new InvalidOperationException("Could not create the synthetic GitHub profile.");

        var executableName = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        var pinnedDirectory = CreatePrivateDirectory(Path.Combine(scenario, "pinned-directory"));
        var alternateDirectory = CreatePrivateDirectory(Path.Combine(scenario, "alternate-directory"));
        var executablePath = Path.Combine(pinnedDirectory, executableName);
        var alternatePath = Path.Combine(alternateDirectory, executableName);
        var contents = Encoding.ASCII.GetBytes("same inert bytes through a different parent link\n");
        await File.WriteAllBytesAsync(executablePath, contents);
        await File.WriteAllBytesAsync(alternatePath, contents);
        SetExecutableMode(executablePath);
        SetExecutableMode(alternatePath);

        var integration = await GhDiscovery.InspectAsync(executablePath)
            ?? throw new InvalidOperationException("Could not inspect the inert pre-start fixture.");
        var executable = GhExecutableIdentity.TryCreate(integration).Value
            ?? throw new InvalidOperationException("Could not pin the inert pre-start fixture.");
        var client = ClientIdentity.TryCreate(ClientId).Value!;
        var repository = GitHubRepositoryScope.TryCreate("fixture-owner", "fixture-repository").Value!;
        var policy = new RepositoryMetadataPolicy();
        policy.GrantRepositoryMetadata(client, repository, executable);

        var movedDirectory = Path.Combine(scenario, "pinned-directory-moved");
        var linkCreated = false;
        var starterCalls = 0;
        var backend = new GhRepositoryMetadataBackend(profile, _ =>
        {
            Interlocked.Increment(ref starterCalls);
            return false;
        }, beforeFinalValidation: () =>
        {
            Directory.Move(pinnedDirectory, movedDirectory);
            if (TryCreateDirectoryLink(pinnedDirectory, alternateDirectory))
                linkCreated = true;
            else
                Directory.Move(movedDirectory, pinnedDirectory);
        });
        var dispatcher = new RepositoryMetadataDispatcher(policy, executable, backend);
        try
        {
            var result = await dispatcher.DispatchAsync(ClientId, "fixture-owner", "fixture-repository");
            if (!linkCreated)
            {
                Console.WriteLine("Parent-link drift check skipped because this host does not permit creating links.");
                return;
            }

            check(result.Failure?.Code == RepositoryMetadataFailureCode.ExecutableChanged &&
                  result.Authorization.Allowed && starterCalls == 0,
                "final pre-start validation detects a parent link redirected to an identical-byte executable");
        }
        finally
        {
            if (linkCreated)
                RemoveOwnedDirectoryLink(pinnedDirectory);
        }
        check(new DirectoryInfo(pinnedDirectory).LinkTarget is null && !Directory.Exists(pinnedDirectory) &&
              File.Exists(alternatePath) && File.Exists(Path.Combine(movedDirectory, executableName)),
            "removing the drift fixture preserves both inert target executables");
    }

    private static string CreatePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static void SetExecutableMode(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // Only call after this fixture successfully created the link. Never walk its target.
    private static void RemoveOwnedDirectoryLink(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.Delete(path, recursive: false);
        else
            File.Delete(path);
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                CreateJunction(linkPath, targetPath);
            else
                Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception exception) when (IsLinkCreationFailure(exception))
        {
            return false;
        }
    }

    private static bool TryCreateFileLink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception exception) when (IsLinkCreationFailure(exception))
        {
            return false;
        }
    }

    private static void OpenFifoReadWritePeer(string path)
    {
        // Linux permits a nonblocking read/write descriptor for an owned FIFO,
        // which releases the legacy blocking-open path during the RED check.
        var descriptor = Open(path, 0x2 | 0x800 | 0x80000);
        if (descriptor < 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (Close(descriptor) != 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static void OpenDarwinFifoWritePeer(string path)
    {
        // O_NONBLOCK makes this open bounded; it can pair with a blocked
        // O_RDONLY open or return immediately when discovery already finished.
        var descriptor = OpenMacOs(path, 0x00000001 | 0x00000004 | 0x01000000);
        if (descriptor >= 0 && CloseMacOs(descriptor) != 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static bool IsLinkCreationFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or NotSupportedException or Win32Exception;

    private static void CreateJunction(string linkPath, string targetPath)
    {
        Directory.CreateDirectory(linkPath);
        try
        {
            var fullTarget = Path.GetFullPath(targetPath);
            var ntTarget = fullTarget.StartsWith("\\\\", StringComparison.Ordinal)
                ? "\\??\\UNC\\" + fullTarget[2..]
                : "\\??\\" + fullTarget;
            var substitute = Encoding.Unicode.GetBytes(ntTarget);
            var print = Encoding.Unicode.GetBytes(fullTarget);
            var pathBufferLength = substitute.Length + sizeof(char) + print.Length + sizeof(char);
            var dataLength = 8 + pathBufferLength;
            var reparseData = new byte[8 + dataLength];
            BinaryPrimitives.WriteUInt32LittleEndian(reparseData.AsSpan(0, 4), IoReparseTagMountPoint);
            BinaryPrimitives.WriteUInt16LittleEndian(reparseData.AsSpan(4, 2), checked((ushort)dataLength));
            BinaryPrimitives.WriteUInt16LittleEndian(reparseData.AsSpan(8, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(reparseData.AsSpan(10, 2), checked((ushort)substitute.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(reparseData.AsSpan(12, 2), checked((ushort)(substitute.Length + sizeof(char))));
            BinaryPrimitives.WriteUInt16LittleEndian(reparseData.AsSpan(14, 2), checked((ushort)print.Length));
            substitute.CopyTo(reparseData, 16);
            print.CopyTo(reparseData, 16 + substitute.Length + sizeof(char));

            using var handle = CreateFileW(linkPath, 0x40000000,
                FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, 3,
                0x02000000 | 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!DeviceIoControl(handle, FsctlSetReparsePoint, reparseData, (uint)reparseData.Length,
                    IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch
        {
            try { Directory.Delete(linkPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        [In] byte[] inputBuffer,
        uint inputBufferSize,
        IntPtr outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int Mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int descriptor);

    [DllImport("libSystem.B.dylib", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MkfifoMacOs([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libSystem.B.dylib", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenMacOs([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libSystem.B.dylib", EntryPoint = "close", SetLastError = true)]
    private static extern int CloseMacOs(int descriptor);
}
