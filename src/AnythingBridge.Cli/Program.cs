using System.Text.Json;
using AnythingBridge;

return await BridgeCommand.RunAsync(args, Console.Out, Console.Error);

namespace AnythingBridge
{
    public static class BridgeCommand
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
        {
            WriteIndented = true
        };

        public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
        {
            if (args.Length == 1 && args[0] is "--help" or "-h")
            {
                await output.WriteLineAsync("Usage: anything discover gh | register gh | list");
                return 0;
            }

            try
            {
                if (args is ["discover", "gh"] or ["register", "gh"])
                {
                    var integration = await GhDiscovery.FindAsync(Environment.GetEnvironmentVariable("PATH"));
                    if (integration is null)
                    {
                        await error.WriteLineAsync("GitHub CLI was not found on PATH.");
                        return 1;
                    }

                    if (args[0] == "register")
                    {
                        await Registry.SaveAsync(Registry.DefaultDirectory, integration);
                    }

                    await output.WriteLineAsync(JsonSerializer.Serialize(integration, JsonOptions));
                    return 0;
                }

                if (args is ["list"])
                {
                    var integrations = await Registry.LoadAsync(Registry.DefaultDirectory);
                    await output.WriteLineAsync(JsonSerializer.Serialize(integrations, JsonOptions));
                    return 0;
                }

                await error.WriteLineAsync("Usage: anything discover gh | register gh | list");
                return 2;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
            {
                await error.WriteLineAsync("Operation failed: " + ex.Message);
                return 1;
            }
        }
    }
}
