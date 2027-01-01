using System.Security;

namespace AnythingBridge;

/// <summary>
/// Consumes only the credential explicitly supplied to this opt-in local stdio
/// launcher. The raw value is never accepted on argv, returned, persisted,
/// printed, or passed to the adapter's subprocess environment.
/// </summary>
internal static class GeneratedMcpStdioLauncher
{
    internal const string TokenEnvironmentVariable = "ANYTHING_BRIDGE_STDIO_TOKEN";

    internal static byte[]? TryTakeTokenDigest()
    {
        try
        {
            var token = Environment.GetEnvironmentVariable(TokenEnvironmentVariable);
            // Clear before constructing any adapter or starting the SDK server.
            // Existing adapters also construct their own scrubbed environments.
            Environment.SetEnvironmentVariable(TokenEnvironmentVariable, null);
            if (Environment.GetEnvironmentVariable(TokenEnvironmentVariable) is not null)
                return null;
            return ScopedHttp.TokenDigest(token);
        }
        catch (Exception exception) when (exception is ArgumentException or SecurityException or InvalidOperationException)
        {
            return null;
        }
    }
}
