namespace AnythingBridge.Tests;

internal static class OwnedGitFixtureCleanup
{
    // Git for Windows stores loose objects as read-only files. Clear that
    // attribute only on regular files owned by this fixture; never follow links.
    internal static void Delete(string root)
    {
        if (OperatingSystem.IsWindows())
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            };
            foreach (var path in Directory.EnumerateFiles(root, "*", options))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReadOnly) != 0 &&
                    (attributes & FileAttributes.ReparsePoint) == 0)
                    File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }

        Directory.Delete(root, recursive: true);
    }
}
