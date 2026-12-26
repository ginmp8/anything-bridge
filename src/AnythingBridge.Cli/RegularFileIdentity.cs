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
