using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AnythingBridge;

/// <summary>Windows no-follow identity checks for passive executable reads.</summary>
internal static class WindowsRegularFile
{
    private const uint GenericRead = 0x80000000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint FileShareNone = 0;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint FileAttributeDevice = 0x00000040;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileTypeDisk = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    internal readonly record struct Identity(uint VolumeSerialNumber, ulong FileIndex, long Length, uint Attributes);

    internal static bool TryGetIdentity(string path, out Identity identity)
    {
        identity = default;
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path) || IsNetworkOrDevicePath(path))
            return false;

        try
        {
            using var handle = CreateFileW(
                NativePath(path), FileReadAttributes, FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);
            return TryGetHandleIdentity(handle, out identity);
        }
        catch (EntryPointNotFoundException) { return false; }
        catch (DllNotFoundException) { return false; }
    }

    internal static FileStream OpenRead(string path, Identity expected)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path) || IsNetworkOrDevicePath(path))
            throw new IOException("Executable path is unavailable for a regular-file read.");

        var flags = FileFlagOpenReparsePoint | FileFlagOverlapped | FileFlagSequentialScan;
        var handle = CreateFileW(NativePath(path), GenericRead, FileShareRead,
            IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new IOException("Cannot open executable as a regular file.");
        }

        try
        {
            if (!TryGetHandleIdentity(handle, out var actual) || actual != expected)
                throw new IOException("Opened executable identity changed.");
            return new FileStream(handle, FileAccess.Read, 64 * 1024, isAsync: true);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Opens a receipt without sharing so the validated file cannot be replaced while read.</summary>
    internal static FileStream OpenReadExclusive(string path, Identity expected)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path) || IsNetworkOrDevicePath(path))
            throw new IOException("Receipt path is unavailable for a regular-file read.");

        var handle = CreateFileW(NativePath(path), GenericRead, FileShareNone,
            IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint | FileFlagSequentialScan, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new IOException("Cannot open receipt as an exclusively locked regular file.");
        }

        try
        {
            if (!TryGetHandleIdentity(handle, out var actual) || actual != expected)
                throw new IOException("Opened receipt identity changed.");
            return new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static bool MatchesPath(string path, Identity expected) =>
        TryGetIdentity(path, out var actual) && actual == expected;

    internal static bool TryGetHandleIdentity(Stream stream, Identity expected) =>
        stream is FileStream file && TryGetHandleIdentity(file.SafeFileHandle, out var actual) && actual == expected;

    private static bool TryGetHandleIdentity(SafeFileHandle handle, out Identity identity)
    {
        identity = default;
        if (handle.IsInvalid || handle.IsClosed || GetFileType(handle) != FileTypeDisk ||
            !GetFileInformationByHandle(handle, out var information) ||
            (information.FileAttributes & (FileAttributeDevice | FileAttributeDirectory | FileAttributeReparsePoint)) != 0)
            return false;

        var length = ((ulong)information.FileSizeHigh << 32) | information.FileSizeLow;
        if (length > long.MaxValue)
            return false;

        identity = new Identity(information.VolumeSerialNumber,
            ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow,
            (long)length, information.FileAttributes);
        return true;
    }

    private static string NativePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith("\\\\?\\", StringComparison.Ordinal)
            ? fullPath
            : "\\\\?\\" + fullPath;
    }

    internal static bool IsNetworkOrDevicePath(string path)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        if (path.StartsWith("\\\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return true;

        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
            return true;
        try
        {
            return new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return true;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle handle,
        out ByHandleFileInformation information);
}

/// <summary>macOS no-follow identity checks for passive executable reads.</summary>
internal static class MacOsRegularFile
{
    private const int OpenReadOnly = 0x00000000;
    private const int OpenNonBlocking = 0x00000004;
    private const int OpenNoFollow = 0x00000100;
    private const int OpenCloseOnExec = 0x01000000;
    private const ushort FileTypeMask = 0xF000;
    private const ushort RegularFile = 0x8000;
    // Darwin <sys/file.h>: LOCK_EX (2) | LOCK_NB (4). Hosted tests verify
    // contention against the existing FileShare.None writer.
    private const int LockExclusiveNonBlocking = 2 | 4;

    // Apple LP64 struct stat: dev/mode/nlink/inode/uid/gid/rdev at 0..28,
    // four 16-byte timespecs at 32..96, size at 96, and reserved tail to 144.
    // Keep the full native size so lstat/fstat cannot overwrite a short buffer.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct Stat64
    {
        [FieldOffset(0)] public int Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort LinkCount;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(16)] public uint UserId;
        [FieldOffset(20)] public uint GroupId;
        [FieldOffset(24)] public int SpecialDevice;
        [FieldOffset(32)] public long AccessTimeSeconds;
        [FieldOffset(40)] public long AccessTimeNanoseconds;
        [FieldOffset(48)] public long ModificationTimeSeconds;
        [FieldOffset(56)] public long ModificationTimeNanoseconds;
        [FieldOffset(64)] public long ChangeTimeSeconds;
        [FieldOffset(72)] public long ChangeTimeNanoseconds;
        [FieldOffset(80)] public long BirthTimeSeconds;
        [FieldOffset(88)] public long BirthTimeNanoseconds;
        [FieldOffset(96)] public long Length;
        [FieldOffset(104)] public long Blocks;
        [FieldOffset(112)] public int BlockSize;
        [FieldOffset(116)] public uint Flags;
        [FieldOffset(120)] public uint Generation;
        [FieldOffset(124)] public int Spare;
        [FieldOffset(128)] public long Reserved0;
        [FieldOffset(136)] public long Reserved1;
    }

    internal readonly record struct Identity(
        int Device,
        ulong Inode,
        long Length,
        ushort Mode,
        long ModificationTimeSeconds,
        long ModificationTimeNanoseconds,
        long ChangeTimeSeconds,
        long ChangeTimeNanoseconds);

    internal static bool IsSupportedArchitecture =>
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    internal static bool TryGetIdentity(string path, out Identity identity)
    {
        identity = default;
        if (!OperatingSystem.IsMacOS() || !IsSupportedArchitecture)
            return false;

        try
        {
            return LstatNative(path, out var result) == 0 && TryCreateIdentity(result, out identity);
        }
        catch (Exception exception) when (IsNativeApiUnavailable(exception))
        {
            return false;
        }
    }

    internal static FileStream OpenRead(string path, Identity expected)
    {
        if (!OperatingSystem.IsMacOS() || !IsSupportedArchitecture)
            throw new IOException("macOS regular-file identity is unavailable on this architecture.");

        SafeFileHandle? handle = null;
        try
        {
            var descriptor = OpenNative(path, OpenReadOnly | OpenNonBlocking | OpenNoFollow | OpenCloseOnExec);
            if (descriptor < 0)
                throw new IOException("Cannot open executable as a regular file.");

            handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
            if (!TryGetHandleIdentity(descriptor, out var actual) || actual != expected)
                throw new IOException("Opened executable identity changed.");

            var stream = new FileStream(handle, FileAccess.Read);
            handle = null;
            return stream;
        }
        catch (Exception exception) when (IsNativeApiUnavailable(exception))
        {
            handle?.Dispose();
            throw new IOException("macOS regular-file identity APIs are unavailable.", exception);
        }
        catch
        {
            handle?.Dispose();
            throw;
        }
    }

    /// <summary>Opens the journal and takes the same nonblocking exclusive flock as its writer.</summary>
    internal static FileStream OpenReadExclusiveNonBlocking(string path, Identity expected)
    {
        if (!OperatingSystem.IsMacOS() || !IsSupportedArchitecture)
            throw new IOException("macOS regular-file identity is unavailable on this architecture.");

        SafeFileHandle? handle = null;
        try
        {
            var descriptor = OpenNative(path, OpenReadOnly | OpenNonBlocking | OpenNoFollow | OpenCloseOnExec);
            if (descriptor < 0)
                throw new IOException("Cannot open receipt as a regular file.");

            handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
            if (!TryGetHandleIdentity(descriptor, out var actual) || actual != expected ||
                FlockNative(descriptor, LockExclusiveNonBlocking) != 0)
                throw new IOException("Receipt is locked or its identity changed.");

            var stream = new FileStream(handle, FileAccess.Read);
            handle = null;
            return stream;
        }
        catch (Exception exception) when (IsNativeApiUnavailable(exception))
        {
            handle?.Dispose();
            throw new IOException("macOS receipt inspection APIs are unavailable.", exception);
        }
        catch
        {
            handle?.Dispose();
            throw;
        }
    }

    internal static bool MatchesPath(string path, Identity expected) =>
        TryGetIdentity(path, out var actual) && actual == expected;

    internal static bool TryGetHandleIdentity(Stream stream, Identity expected) =>
        stream is FileStream file && TryGetHandleIdentity(file.SafeFileHandle.DangerousGetHandle().ToInt32(), out var actual) && actual == expected;

    private static bool TryGetHandleIdentity(int descriptor, out Identity identity)
    {
        identity = default;
        return FstatNative(descriptor, out var result) == 0 && TryCreateIdentity(result, out identity);
    }

    private static bool TryCreateIdentity(Stat64 result, out Identity identity)
    {
        identity = default;
        if ((result.Mode & FileTypeMask) != RegularFile || result.Length < 0)
            return false;

        identity = new Identity(
            result.Device,
            result.Inode,
            result.Length,
            result.Mode,
            result.ModificationTimeSeconds,
            result.ModificationTimeNanoseconds,
            result.ChangeTimeSeconds,
            result.ChangeTimeNanoseconds);
        return true;
    }

    private static int LstatNative(string path, out Stat64 result) =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? LstatArm64(path, out result)
            : LstatX64(path, out result);

    private static int FstatNative(int descriptor, out Stat64 result) =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? FstatArm64(descriptor, out result)
            : FstatX64(descriptor, out result);

    private static bool IsNativeApiUnavailable(Exception exception) =>
        exception is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException;

    [DllImport("libSystem.B.dylib", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LstatArm64(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out Stat64 result);

    [DllImport("libSystem.B.dylib", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int LstatX64(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out Stat64 result);

    [DllImport("libSystem.B.dylib", EntryPoint = "fstat", SetLastError = true)]
    private static extern int FstatArm64(int descriptor, out Stat64 result);

    [DllImport("libSystem.B.dylib", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int FstatX64(int descriptor, out Stat64 result);

    [DllImport("libSystem.B.dylib", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags);

    [DllImport("libSystem.B.dylib", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockNative(int descriptor, int operation);
}
