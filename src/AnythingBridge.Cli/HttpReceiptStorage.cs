using System.Security.AccessControl;

namespace AnythingBridge;

internal static class HttpReceiptStorage
{
    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static ReceiptCapacitySnapshot InspectCapacity(string directory, bool scoped = false)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows() &&
            !(OperatingSystem.IsMacOS() && MacOsRegularFile.IsSupportedArchitecture))
            throw new PlatformNotSupportedException("Read-only receipt inspection is supported only on Linux, Windows, and supported macOS architectures.");
        var fullDirectory = ValidateLocalAbsoluteDirectory(directory);
        ValidateParentAndLeaf(fullDirectory, allowLeafMissing: false);
        ValidateProtectedDirectory(fullDirectory);
        EnsureSeparateJournal(fullDirectory, scoped);
        var path = Path.Combine(fullDirectory, ExecutionReceiptJournal.FileName(scoped));
        if (OperatingSystem.IsWindows())
        {
            if (!WindowsRegularFile.TryGetIdentity(path, out var windowsIdentity) ||
                !HttpClientGrantStore.HasPrivateFileAcl(path))
                throw new UnauthorizedAccessException("Receipt journal is not a private regular file.");

            // The no-share handle prevents writes, deletion, and replacement. Validate
            // the identity and ACL on that same handle and parse it directly; no query
            // opens the locked journal by path.
            using var windowsStream = WindowsRegularFile.OpenReadExclusive(path, windowsIdentity);
            if (!HttpClientGrantStore.HasPrivateFileAcl(windowsStream))
                throw new UnauthorizedAccessException("Locked receipt journal ACL is not private.");
            var windowsSnapshot = ExecutionReceiptJournal.InspectReadOnly(windowsStream, scoped);
            ValidateParentAndLeaf(fullDirectory, allowLeafMissing: false);
            ValidateProtectedDirectory(fullDirectory);
            EnsureSeparateJournal(fullDirectory, scoped);
            return windowsSnapshot;
        }

        if (OperatingSystem.IsLinux())
        {
            if (!LinuxRegularFile.TryGetIdentity(path, out var identity) ||
                (identity.Mode & 0xfff) != (ushort)PrivateFileMode)
                throw new UnauthorizedAccessException("Receipt journal is not a private regular file.");

            using var stream = LinuxRegularFile.OpenReadExclusiveNonBlocking(path, identity);
            if (!LinuxRegularFile.MatchesPath(path, identity))
                throw new IOException("Receipt journal identity changed during inspection.");
            var snapshot = ExecutionReceiptJournal.InspectReadOnly(stream, scoped);
            ValidateParentAndLeaf(fullDirectory, allowLeafMissing: false);
            ValidateProtectedDirectory(fullDirectory);
            EnsureSeparateJournal(fullDirectory, scoped);
            if (!LinuxRegularFile.MatchesPath(path, identity))
                throw new IOException("Receipt journal identity changed during inspection.");
            return snapshot;
        }

        if (!MacOsRegularFile.TryGetIdentity(path, out var macIdentity) ||
            (macIdentity.Mode & 0x0fff) != (ushort)PrivateFileMode)
            throw new UnauthorizedAccessException("Receipt journal is not a private regular file.");

        using var macStream = MacOsRegularFile.OpenReadExclusiveNonBlocking(path, macIdentity);
        if (!MacOsRegularFile.TryGetHandleIdentity(macStream, macIdentity) ||
            !MacOsRegularFile.MatchesPath(path, macIdentity))
            throw new IOException("Receipt journal identity changed during inspection.");
        var macSnapshot = ExecutionReceiptJournal.InspectReadOnly(macStream, scoped);
        ValidateParentAndLeaf(fullDirectory, allowLeafMissing: false);
        ValidateProtectedDirectory(fullDirectory);
        EnsureSeparateJournal(fullDirectory, scoped);
        if (!MacOsRegularFile.TryGetHandleIdentity(macStream, macIdentity) ||
            !MacOsRegularFile.MatchesPath(path, macIdentity))
            throw new IOException("Receipt journal identity changed during inspection.");
        return macSnapshot;
    }

    /// <summary>Explicit initialization: only the final directory and a new journal.</summary>
    internal static void Initialize(string directory, bool scoped = false)
    {
        var fullDirectory = ValidateLocalAbsoluteDirectory(directory);
        ValidateParentAndLeaf(fullDirectory, allowLeafMissing: true);
        if (HttpClientGrantStore.TryGetAttributes(fullDirectory) is null)
        {
            if (OperatingSystem.IsWindows())
                FileSystemAclExtensions.CreateDirectory(
                    HttpClientGrantStore.CreatePrivateDirectorySecurity(), fullDirectory);
            else
                Directory.CreateDirectory(fullDirectory, PrivateDirectoryMode);
        }

        ValidateParentAndLeaf(fullDirectory, allowLeafMissing: false);
        ValidateProtectedDirectory(fullDirectory);
        EnsureSeparateJournal(fullDirectory, scoped);
        // Never overwrite or repair existing state. The protected directory limits
        // access while the newly created file is closed and its ACL is verified.
        using (ExecutionReceiptJournal.CreateNew(fullDirectory, scoped))
        {
        }

        if (OperatingSystem.IsWindows())
        {
            ValidateParentAndLeaf(fullDirectory, allowLeafMissing: false);
            ValidateProtectedDirectory(fullDirectory);
            var journalPath = Path.Combine(fullDirectory, ExecutionReceiptJournal.FileName(scoped));
            EnsureRegularFile(journalPath);
            FileSystemAclExtensions.SetAccessControl(new FileInfo(journalPath),
                HttpClientGrantStore.CreatePrivateFileSecurity());
        }

        using var verified = Open(fullDirectory, scoped);
    }

    /// <summary>Opens existing protected state only; never initializes missing state.</summary>
    internal static ExecutionReceiptJournal Open(string directory, bool scoped = false)
    {
        var fullDirectory = ValidateLocalAbsoluteDirectory(directory);
        ValidateParentAndLeaf(fullDirectory, allowLeafMissing: false);
        ValidateProtectedDirectory(fullDirectory);
        EnsureSeparateJournal(fullDirectory, scoped);
        var journalPath = Path.Combine(fullDirectory, ExecutionReceiptJournal.FileName(scoped));
        EnsureRegularFile(journalPath);
        if (OperatingSystem.IsWindows())
        {
            if (!HttpClientGrantStore.HasPrivateFileAcl(journalPath))
                throw new UnauthorizedAccessException("Receipt journal ACL is not private.");
        }
        else if (File.GetUnixFileMode(journalPath) != PrivateFileMode)
            throw new UnauthorizedAccessException("Receipt journal must be owner-only (0600).");

        return ExecutionReceiptJournal.Open(fullDirectory, scoped);
    }

    private static void EnsureSeparateJournal(string directory, bool scoped)
    {
        if (HttpClientGrantStore.TryGetAttributes(Path.Combine(directory, ExecutionReceiptJournal.FileName(!scoped))) is not null)
            throw new InvalidDataException("A receipt directory must contain only its own journal mode.");
    }

    private static string ValidateLocalAbsoluteDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Receipt directory must be an absolute local path.", nameof(directory));

        var fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var root = Path.GetPathRoot(fullDirectory)
            ?? throw new ArgumentException("Receipt directory is not rooted.", nameof(directory));
        if (string.Equals(fullDirectory, Path.TrimEndingDirectorySeparator(root),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("A volume root cannot be used for receipt storage.", nameof(directory));

        if (OperatingSystem.IsWindows())
        {
            if (fullDirectory.StartsWith(@"\\", StringComparison.Ordinal) ||
                root.Length != 3 || root[1] != ':' || root[2] != Path.DirectorySeparatorChar ||
                new DriveInfo(root).DriveType != DriveType.Fixed)
                throw new ArgumentException("Receipt storage must be on a local fixed drive.", nameof(directory));
        }
        else
        {
            // Reject recognized network and unidentifiable volumes. This is not
            // proof against all remote filesystem implementations or sync software.
            var volume = DriveInfo.GetDrives()
                .Where(drive => IsAtOrBelow(fullDirectory, drive.RootDirectory.FullName))
                .OrderByDescending(drive => drive.RootDirectory.FullName.Length)
                .FirstOrDefault();
            if (volume is null ||
                volume.DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory)
                throw new ArgumentException("Receipt storage must be on a recognized local filesystem.", nameof(directory));
        }

        return fullDirectory;
    }

    private static bool IsAtOrBelow(string path, string root)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (string.Equals(path, normalizedRoot, StringComparison.Ordinal))
            return true;
        var prefix = Path.EndsInDirectorySeparator(normalizedRoot)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static void ValidateParentAndLeaf(string fullDirectory, bool allowLeafMissing)
    {
        var parent = Path.GetDirectoryName(fullDirectory)
            ?? throw new ArgumentException("Receipt directory must have an existing parent.");

        HttpClientGrantStore.EnsureNoReparseDirectoryChain(parent, allowFinalMissing: false);
        var parentAttributes = HttpClientGrantStore.TryGetAttributes(parent);
        if (parentAttributes is null ||
            (parentAttributes.Value & FileAttributes.Directory) == 0 ||
            (parentAttributes.Value & FileAttributes.ReparsePoint) != 0)
            throw new DirectoryNotFoundException("Receipt directory parent is not an ordinary directory.");

        HttpClientGrantStore.EnsureNoReparseDirectoryChain(fullDirectory, allowLeafMissing);
        var leafAttributes = HttpClientGrantStore.TryGetAttributes(fullDirectory);
        if (leafAttributes is null)
        {
            if (!allowLeafMissing)
                throw new DirectoryNotFoundException("Receipt directory does not exist.");
            return;
        }

        if ((leafAttributes.Value & FileAttributes.Directory) == 0 ||
            (leafAttributes.Value & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Receipt path is not an ordinary directory.");
    }

    private static void ValidateProtectedDirectory(string fullDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!HttpClientGrantStore.HasPrivateDirectoryAcl(fullDirectory))
                throw new UnauthorizedAccessException("Receipt directory ACL is not private.");
        }
        else if (File.GetUnixFileMode(fullDirectory) != PrivateDirectoryMode)
            throw new UnauthorizedAccessException("Receipt directory must be owner-only (0700).");
    }

    private static void EnsureRegularFile(string path)
    {
        var attributes = HttpClientGrantStore.TryGetAttributes(path);
        if (attributes is null ||
            (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new UnauthorizedAccessException("Receipt journal is not an existing regular file.");
    }
}
