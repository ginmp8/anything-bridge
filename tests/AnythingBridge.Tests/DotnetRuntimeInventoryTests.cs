using AnythingBridge;

namespace AnythingBridge.Tests;

internal static class DotnetRuntimeInventoryTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        const string fixture = """
Microsoft.AspNetCore.App 10.0.16 [/usr/share/dotnet/shared/Microsoft.AspNetCore.App]
Microsoft.NETCore.App 10.0.16 [/usr/share/dotnet/shared/Microsoft.NETCore.App]
Microsoft.NETCore.App 11.0.0-preview.2.24128.4 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]
""";
        var inventory = DotnetRuntimeInventory.ParseListRuntimes(fixture);
        check(inventory.Version == 1 && inventory.Source == "dotnet --list-runtimes" && inventory.Runtimes.Count == 3,
            "recognized runtime inventory creates the version 1 manifest");
        check(inventory.Runtimes.Count(entry => entry.Version == "10.0.16") == 2,
            "same runtime version across framework names is valid");
        check(inventory.Runtimes.Any(entry => entry.Version == "11.0.0-preview.2.24128.4" &&
                                              entry.RuntimePath == "C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App"),
            "prerelease version and Windows absolute path are preserved");
        check(inventory.ToJson() == DotnetRuntimeInventory.ParseListRuntimes(fixture).ToJson(),
            "runtime manifest serialization is deterministic");

        Reject("Microsoft.NETCore.App 10.0.16 [relative/path]", "relative runtime path rejected");
        Reject("Microsoft.NETCore.App 01.0.0 [/runtime]", "non-semantic runtime version rejected");
        Reject("Microsoft.NETCore.App 1.0.0-01 [/runtime]", "non-semantic numeric prerelease identifier rejected");
        Reject("Microsoft.NETCore.App 10.0.16 [/one]\nMicrosoft.NETCore.App 10.0.16 [/two]", "duplicate framework and version rejected");
        Reject("Microsoft.NETCore.App 10.0.16 [/runtime]\ninvalid", "malformed runtime line rejects whole input");
        Reject("Microsoft.NETCore.App 10.0.16 [/runtime\u0001]", "control character in runtime path rejected");
        Reject($"Microsoft.NETCore.App 10.0.16 [/{new string('x', 1024)}]", "overlong runtime path rejected");
        Reject(new string('x', DotnetRuntimeInventory.MaximumOutputLength + 1), "oversized runtime output rejected");
        Reject(string.Join('\n', Enumerable.Range(0, DotnetRuntimeInventory.MaximumRuntimeCount + 1)
            .Select(index => $"Microsoft.NETCore.App 10.0.{index} [/runtime/{index}]")), "excessive runtime count rejected");
        check(DotnetRuntimeInventory.ParseListRuntimes("").Runtimes.Count == 0, "empty runtime inventory is valid");

        using var output = new StringWriter();
        using var error = new StringWriter();
        check(await BridgeCommand.RunAsync(["inventory", "dotnet-runtimes"], new StringReader(fixture), true, output, error) == 0 &&
              output.ToString().Contains("dotnet --list-runtimes", StringComparison.Ordinal) && error.ToString().Length == 0,
            "CLI dispatcher produces runtime inventory from supplied input");
        check(await BridgeCommand.RunAsync(["inventory", "dotnet-runtimes"],
                  new StringReader(new string('x', DotnetRuntimeInventory.MaximumOutputLength + 1)), true, TextWriter.Null, error) == 2,
            "offline runtime dispatcher enforces the input bound");
        check(await BridgeCommand.RunAsync(["inventory", "dotnet-sdks"], new StringReader("10.0.100 [/sdk]"), true, TextWriter.Null, TextWriter.Null) == 0,
            "existing SDK inventory dispatcher behavior remains available");
        check(await BridgeCommand.RunAsync(["inventory", "dotnet-runtimes"], new StringReader(fixture), false, TextWriter.Null, error) == 2,
            "runtime inventory requires supplied redirected input");

        void Reject(string input, string description)
        {
            try
            {
                _ = DotnetRuntimeInventory.ParseListRuntimes(input);
                check(false, description);
            }
            catch (FormatException)
            {
                check(true, description);
            }
        }
    }
}
