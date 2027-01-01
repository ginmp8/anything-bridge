using AnythingBridge;

namespace AnythingBridge.Tests;

/// <summary>Callable fixture checks for the bounded SDK inventory parser.</summary>
internal static class DotnetSdkInventoryTests
{
    internal static void Run(Action<bool, string> check)
    {
        const string fixture = """
10.0.100 [C:\Program Files\dotnet\sdk]
8.0.408 [/usr/share/dotnet/sdk]
""";
        var inventory = DotnetSdkInventory.ParseListSdks(fixture);
        check(inventory.Version == 1 && inventory.Source == "dotnet --list-sdks" && inventory.Sdks.Count == 2,
            "recognized SDK inventory creates the version 1 manifest");
        check(inventory.Sdks[0].Version == "10.0.100" && inventory.Sdks[0].BasePath == "C:\\Program Files\\dotnet\\sdk",
            "SDK entries are sorted deterministically and preserve their base path");
        check(inventory.ToJson() == DotnetSdkInventory.ParseListSdks(fixture).ToJson(),
            "manifest serialization is deterministic");

        Reject("not sdk output", "unrecognized output rejected");
        Reject("10.0.100 [relative/sdk]", "relative SDK path rejected");
        Reject("10.0.100 [/sdk]\n10.0.100 [/other]", "duplicate SDK version rejected");
        Reject(new string('x', DotnetSdkInventory.MaximumOutputLength + 1), "oversized output rejected");
        Reject(string.Join('\n', Enumerable.Range(0, DotnetSdkInventory.MaximumSdkCount + 1)
            .Select(index => $"10.0.{index} [/sdk/{index}]")), "excessive SDK count rejected");

        void Reject(string output, string description)
        {
            try
            {
                _ = DotnetSdkInventory.ParseListSdks(output);
                check(false, description);
            }
            catch (FormatException)
            {
                check(true, description);
            }
        }
    }
}
