using System.Text.Json;
using System.Reflection;
using System.Security.Cryptography;
using AnythingBridge;

if (args.Length > 0 && args[0] == "mcp-reference")
    return await McpReferenceImport.RunAsync(args, Console.Out, Console.Error,
        input: Console.In, inputIsRedirected: Console.IsInputRedirected);

if (args.Length > 0 && args[0] == "serve-stdio-generated")
{
    if (args is not ["serve-stdio-generated", var cli, var integrationId, var catalogPath, var grantsPath, "--confirm"] ||
        !GeneratedMcpContract.TryCreate(cli, out var contract) || contract is null ||
        !GeneratedMcpStdio.IsValidConfiguration(cli, integrationId, catalogPath, grantsPath))
    {
        Console.Error.WriteLine("Usage: anything serve-stdio-generated <gh|dotnet|dotnet-version|git|git-metadata> <integration-id> <absolute-catalog-file> <absolute-scoped-grants-file> --confirm");
        return 2;
    }

    var digest = GeneratedMcpStdioLauncher.TryTakeTokenDigest();
    if (digest is null)
    {
        Console.Error.WriteLine("The generated stdio launcher requires a valid scoped credential.");
        return 2;
    }

    try
    {
        await GeneratedMcpStdio.RunAsync(contract, integrationId, catalogPath, grantsPath, digest,
            new ScopedIntegrationDispatcher());
        return 0;
    }
    catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or
        JsonException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
    {
        Console.Error.WriteLine("The generated stdio server could not run.");
        return 1;
    }
    finally
    {
        CryptographicOperations.ZeroMemory(digest);
    }
}

if (args.Length > 0 && args[0] == "serve-stdio-openapi")
{
    if (args is not ["serve-stdio-openapi", var contractPath, var grantPath, "--confirm"] ||
        !ReviewedOpenApiMcp.IsValidConfiguration(contractPath, grantPath, out _, out _))
    {
        Console.Error.WriteLine("Usage: anything serve-stdio-openapi <absolute-reviewed-contract-file> <absolute-openapi-grant-file> --confirm");
        return 2;
    }

    try
    {
        await ReviewedOpenApiMcp.RunAsync(contractPath, grantPath);
        return 0;
    }
    catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or
        JsonException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
    {
        Console.Error.WriteLine("The reviewed OpenAPI stdio server could not run.");
        return 1;
    }
}

if (args.Length > 0 && args[0] == "serve-stdio-mcp-reference")
{
    if (args is not ["serve-stdio-mcp-reference", var manifestPath, var grantPath, "--confirm"] ||
        !McpReferenceProxy.IsValidConfiguration(manifestPath, grantPath, out _, out _))
    {
        Console.Error.WriteLine("Usage: anything serve-stdio-mcp-reference <absolute-imported-manifest-file> <absolute-client-grant-file> --confirm");
        return 2;
    }

    var digest = GeneratedMcpStdioLauncher.TryTakeTokenDigest();
    if (digest is null)
    {
        Console.Error.WriteLine("The MCP reference stdio adapter requires a configured local client grant credential.");
        return 2;
    }
    try
    {
        await McpReferenceProxy.RunAsync(manifestPath, grantPath, digest);
        return 0;
    }
    catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or
        JsonException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
    {
        Console.Error.WriteLine("The MCP reference stdio adapter could not run.");
        return 1;
    }
    finally
    {
        CryptographicOperations.ZeroMemory(digest);
    }
}

if (args.Length > 0 && args[0] == "serve-stdio")
{
    if (args is not ["serve-stdio", var sha, var account, var owner, var repository, "--confirm"] ||
        sha.Length != 64 || !sha.All(Uri.IsHexDigit) ||
        !TrustedGhProfile.TryCreate(account).IsValid ||
        !GitHubRepositoryScope.TryCreate(owner, repository).IsValid)
    {
        Console.Error.WriteLine("Usage: anything serve-stdio <registered-gh-sha256> <account> <owner> <repository> --confirm");
        return 2;
    }

    await ScopedStdio.RunAsync((output, token) =>
        BridgeCommand.RunRepositoryMetadataAsync(sha, account, owner, repository, output, token));
    return 0;
}

if (args.Length > 0 && args[0] is "init-http-receipts" or "init-scoped-http-receipts")
{
    if (args is not [_, var directory, "--confirm"])
    {
        Console.Error.WriteLine("Usage: anything init-http-receipts|init-scoped-http-receipts <absolute-directory> --confirm");
        return 2;
    }

    try
    {
        HttpReceiptStorage.Initialize(directory, scoped: args[0] == "init-scoped-http-receipts");
        Console.WriteLine("HTTP receipt storage initialized.");
        return 0;
    }
    catch (Exception exception) when (
        exception is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or
            System.Security.SecurityException or NotSupportedException or InvalidOperationException)
    {
        Console.Error.WriteLine("HTTP receipt storage could not be initialized.");
        return 2;
    }
}

if (args.Length > 0 && args[0] is "http-receipt-status" or "scoped-http-receipt-status")
{
    var command = args[0];
    if (args is not [_, var directory])
    {
        Console.Error.WriteLine($"Usage: anything {command} <absolute-directory>");
        return 2;
    }

    try
    {
        var scoped = command == "scoped-http-receipt-status";
        var snapshot = HttpReceiptStorage.InspectCapacity(directory, scoped);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            mode = scoped ? "scoped-http" : "http",
            capacity = snapshot.Capacity,
            occupied = snapshot.Occupied,
            remaining = snapshot.Remaining,
            pending = snapshot.Pending,
            completed = snapshot.Completed,
            interrupted = snapshot.Interrupted
        }));
        return 0;
    }
    catch (Exception exception) when (exception is ArgumentException or IOException or InvalidDataException or
        UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or
        InvalidOperationException)
    {
        Console.Error.WriteLine("HTTP receipt capacity inspection failed.");
        return 2;
    }
}

if (args.Length > 0 && args[0] == "serve-http-scoped")
{
    if (args.Length < 5 || args[0] != "serve-http-scoped" || args[^1] != "--confirm" ||
        !int.TryParse(args[1], out var port) ||
        !ScopedIntegrationHttp.IsValidConfiguration(port, args[2], args[3]))
    {
        Console.Error.WriteLine("Usage: anything serve-http-scoped <port> <absolute-catalog-file> <absolute-scoped-grants-file> [--receipt-directory <absolute-initialized-directory>] --confirm");
        return 2;
    }

    string? receiptDirectory = null;
    if (args.Length == 5)
    {
        if (args[4] != "--confirm")
        {
            Console.Error.WriteLine("Usage: anything serve-http-scoped <port> <absolute-catalog-file> <absolute-scoped-grants-file> [--receipt-directory <absolute-initialized-directory>] --confirm");
            return 2;
        }
    }
    else if (args.Length == 7 && args[4] == "--receipt-directory" && args[6] == "--confirm" &&
             Path.IsPathFullyQualified(args[5]))
    {
        receiptDirectory = args[5];
    }
    else
    {
        Console.Error.WriteLine("Usage: anything serve-http-scoped <port> <absolute-catalog-file> <absolute-scoped-grants-file> [--receipt-directory <absolute-initialized-directory>] --confirm");
        return 2;
    }

    // This entry point never consults the legacy global/token/grant/receipt environment
    // variables. Only the two explicitly selected operator files confer scoped access.
    ExecutionReceiptJournal? scopedReceipts = null;
    if (receiptDirectory is not null)
    {
        try { scopedReceipts = HttpReceiptStorage.Open(receiptDirectory, scoped: true); }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or
                System.Security.SecurityException or NotSupportedException or InvalidOperationException)
        {
            Console.Error.WriteLine("Configured scoped HTTP receipt storage is unavailable or invalid.");
            return 2;
        }
    }
    using (scopedReceipts)
        await ScopedIntegrationHttp.RunAsync(port, args[2], args[3],
            new ScopedIntegrationDispatcher(), receipts: scopedReceipts);
    return 0;
}

if (args.Length > 0 && args[0] == "serve-http")
{
    if (args is not ["serve-http", var portText, var sha, var account, var owner, var repository, "--confirm"] ||
        !int.TryParse(portText, out var port) || port is < 1024 or > 65535 ||
        sha.Length != 64 || !sha.All(Uri.IsHexDigit) ||
        !TrustedGhProfile.TryCreate(account).IsValid ||
        !GitHubRepositoryScope.TryCreate(owner, repository).IsValid)
    {
        Console.Error.WriteLine("Usage: anything serve-http <port> <registered-gh-sha256> <account> <owner> <repository> --confirm");
        return 2;
    }

    Task<int> ReadAsync(TextWriter output, CancellationToken token) =>
        BridgeCommand.RunRepositoryMetadataAsync(sha, account, owner, repository, output, token);

    var grantMode = Environment.GetEnvironmentVariable("ANYTHING_BRIDGE_HTTP_USE_GRANTS");
    byte[]? digest = null;

    if (grantMode is "1" or "managed")
    {
        if (Environment.GetEnvironmentVariable("ANYTHING_BRIDGE_HTTP_TOKEN") is not null)
        {
            Console.Error.WriteLine("Choose either the local grants file or a single token, not both.");
            return 2;
        }
        if (grantMode == "managed" && !OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Managed grant storage is available only on Windows.");
            return 2;
        }
    }
    else
    {
        digest = ScopedHttp.TokenDigest(Environment.GetEnvironmentVariable("ANYTHING_BRIDGE_HTTP_TOKEN"));
        if (digest is null)
        {
            Console.Error.WriteLine("An operator-provisioned 64-hex-character bearer token is required.");
            return 2;
        }
    }

    ExecutionReceiptJournal? receipts = null;
    var receiptDirectory = Environment.GetEnvironmentVariable("ANYTHING_BRIDGE_HTTP_RECEIPT_DIRECTORY");
    if (receiptDirectory is not null)
    {
        try
        {
            receipts = HttpReceiptStorage.Open(receiptDirectory);
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or
                System.Security.SecurityException or NotSupportedException or InvalidOperationException)
        {
            Console.Error.WriteLine("Configured HTTP receipt storage is unavailable or invalid.");
            return 2;
        }
    }

    using (receipts)
    {
        if (grantMode is "1" or "managed")
        {
            if (grantMode == "managed")
            {
                var store = new HttpClientGrantStore(HttpClientGrantStore.DefaultDirectory, TimeProvider.System);
                await ScopedHttp.RunAsync(port, store.AllowsAsync, ReadAsync, receipts: receipts);
            }
            else
            {
                var grants = new HttpClientGrants(
                    Path.Combine(Registry.DefaultDirectory, "http-clients.json"), TimeProvider.System);
                await ScopedHttp.RunAsync(port, grants.AllowsAsync, ReadAsync, receipts: receipts);
            }
        }
        else
        {
            await ScopedHttp.RunAsync(port, digest!, ReadAsync, receipts: receipts);
        }
    }
    return 0;
}

if (args.Length > 0 && args[0] == "serve-dotnet-sdk-inventory")
{
    if (args is not ["serve-dotnet-sdk-inventory", var sha256, "--confirm"] ||
        sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
    {
        Console.Error.WriteLine(BridgeCommand.DotnetSdkUsage);
        return 2;
    }

    var hostPath = DotnetSdkHostPin.DefaultHost();
    if (hostPath is null || await DotnetSdkHostPin.TryCreateAsync(hostPath, sha256) is not { } pin)
    {
        Console.Error.WriteLine("The standard local .NET host is unavailable or its SHA-256 does not match.");
        return 2;
    }

    await DotnetSdkProbeMcp.RunAsync(pin);
    return 0;
}

if (args.Length > 0 && args[0] == "serve-git-head")
{
    if (args is not ["serve-git-head", var sha256, var repositoryRoot, "--confirm"] ||
        sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
    {
        Console.Error.WriteLine(BridgeCommand.GitHeadUsage);
        return 2;
    }

    if (!GitRepositoryRoot.TryValidate(repositoryRoot, out var canonicalRoot))
    {
        Console.Error.WriteLine("The repository root is not an approved normal local repository.");
        return 2;
    }

    var pin = await GitExecutablePin.TryCreateDefaultWindowsAsync(sha256);
    if (pin is null)
    {
        Console.Error.WriteLine("The standard Windows Git host is unavailable or its SHA-256 does not match.");
        return 2;
    }

    await GitHeadProbeMcp.RunAsync(pin, canonicalRoot);
    return 0;
}

return await BridgeCommand.RunAsync(args, Console.Out, Console.Error);

namespace AnythingBridge
{
    public static class BridgeCommand
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
        {
            WriteIndented = true
        };
        private const string LocalOperatorClient = "local-operator";
        private const string RepositoryMetadataUsage =
            "Usage: anything repo-view <registered-gh-sha256> <account> <owner> <repository> --confirm";
        private const string GhInspectionUsage = "Usage: anything inspect-gh <registered-gh-sha256> --confirm";
        private const string GhTreeInspectionUsage = "Usage: anything inspect-gh-tree <registered-gh-sha256> <root> --confirm";
        private const string HttpClientGrantUsage =
            "Usage: anything http-client provision <client-id> <expiry-utc> --confirm | http-client revoke <client-id> --confirm. Provision reads one 64-hex token from redirected stdin; expiry must be UTC Z within 30 days.";
        internal const string DotnetSdkUsage = "Usage: anything serve-dotnet-sdk-inventory <sha256> --confirm";
        internal const string GitHeadUsage = "Usage: anything serve-git-head <git-sha256> <repository-root> --confirm";
        private const string InventoryUsage = "Usage: anything inventory --help | <openapi|dotnet-sdks|dotnet-runtimes|dotnet-packages|dotnet-trx|git-status|git-log|git-numstat|github-metadata-descriptor> [--help]";

        private static readonly IReadOnlyDictionary<string, string> InventoryHelp = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["openapi"] = "Reads UTF-8 JSON for OpenAPI 3.0.x or 3.1.x from stdin (maximum 1 MiB); inventories supported GET metadata, at most 256 operations and 64 projected parameters per scope.",
            ["dotnet-sdks"] = "Reads text captured from `dotnet --list-sdks` (maximum 16,384 characters and 64 entries); each non-empty line is `<version> [<absolute-base-path>]`.",
            ["dotnet-runtimes"] = "Reads text captured from `dotnet --list-runtimes` (maximum 16,384 characters and 64 entries); each non-empty line is `<framework> <version> [<absolute-runtime-path>]`.",
            ["dotnet-packages"] = "Reads JSON captured from `dotnet package list --include-transitive --format json --output-version 1` (maximum 1 MiB; 128 projects, 64 frameworks per project, 10,000 packages). Only the unfiltered version 1 report is accepted.",
            ["dotnet-trx"] = "Reads explicitly supplied raw TRX XML from stdin (maximum 1 MiB UTF-8 and 64 XML levels); emits only ResultSummary outcome and declared Counters. Does not run .NET or expose test names, paths, messages, traces, or attachments.",
            ["git-status"] = "Reads raw bytes from `git status --porcelain=v1 -z` (maximum 1 MiB, 4,096 records, 16 KiB per UTF-8 path). Requires redirected stdin; text input is not accepted.",
            ["git-log"] = "Reads raw bytes from `git log --no-color --no-decorate --encoding=UTF-8 -z --format='tformat:%H%x00%P%x00%ct%x00%s'` (maximum 1 MiB, 4,096 records, 2 parents, 16 KiB per UTF-8 subject). Requires redirected stdin; text input is not accepted.",
            ["git-numstat"] = "Reads raw bytes from `git diff --numstat -z` (maximum 1 MiB, 4,096 records, 16 KiB per UTF-8 path). Requires redirected stdin; text input is not accepted. Binary counts are null; paired paths preserve old and new names without identifying rename versus copy.",
            ["github-metadata-descriptor"] = "Writes the fixed passive GitHub metadata descriptor. Takes no input and reads no files."
        };

        private static async Task<int> RunInventoryHelpAsync(string[] args, TextWriter output)
        {
            if (args is ["inventory", "--help"])
            {
                await output.WriteLineAsync("Usage: anything inventory <kind> [--help]");
                await output.WriteLineAsync("Kinds: openapi, dotnet-sdks, dotnet-runtimes, dotnet-packages, dotnet-trx, git-status, git-log, git-numstat, github-metadata-descriptor");
                await output.WriteLineAsync("Input modes: OpenAPI and .NET captures use text stdin; Git status, log, and numstat use raw byte stdin. The descriptor takes no input.");
                return 0;
            }

            if (args.Length == 3 && args[0] == "inventory" && args[2] == "--help" && InventoryHelp.TryGetValue(args[1], out var details))
            {
                await output.WriteLineAsync($"Usage: anything inventory {args[1]}" + (args[1] == "github-metadata-descriptor" ? "" : " < capture on stdin"));
                await output.WriteLineAsync(details);
                await output.WriteLineAsync("This offline inventory only parses supplied capture data or emits a fixed descriptor; it never runs the captured tool or grants execution.");
                return 0;
            }

            return -1;
        }

        internal static async Task<int> RunOfflineGitLogAsync(Stream input, TextWriter output, TextWriter error)
        {
            var buffer = new byte[GitLogInventory.MaximumInputBytes + 1];
            var count = 0;
            try
            {
                while (count < buffer.Length)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(count, buffer.Length - count));
                    if (read == 0) break;
                    count += read;
                }
            }
            catch (IOException)
            {
                await error.WriteLineAsync("Git log inventory input could not be read.");
                return 1;
            }
            if (count > GitLogInventory.MaximumInputBytes)
            {
                await error.WriteLineAsync("Git log inventory input exceeds the size limit.");
                return 2;
            }
            string json;
            try { json = GitLogInventory.ParseTformatZ(buffer.AsSpan(0, count)).ToJson(); }
            catch (FormatException)
            {
                await error.WriteLineAsync("Invalid Git log inventory input.");
                return 2;
            }
            try { await output.WriteLineAsync(json); }
            catch (IOException)
            {
                await error.WriteLineAsync("Git log inventory output could not be written.");
                return 1;
            }
            return 0;
        }

        internal static async Task<int> RunOfflineGitNumstatAsync(Stream input, TextWriter output, TextWriter error)
        {
            byte[] bytes;
            try
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[8192];
                while (true)
                {
                    var read = await input.ReadAsync(chunk);
                    if (read == 0) break;
                    if (buffer.Length + read > GitNumstatInventory.MaximumInputBytes)
                    {
                        await error.WriteLineAsync("Git numstat inventory input exceeds the size limit.");
                        return 2;
                    }
                    buffer.Write(chunk, 0, read);
                }
                bytes = buffer.ToArray();
            }
            catch (IOException)
            {
                await error.WriteLineAsync("Git numstat inventory input could not be read.");
                return 1;
            }

            try
            {
                await output.WriteLineAsync(GitNumstatInventory.ParseNumstatZ(bytes).ToJson());
                return 0;
            }
            catch (FormatException)
            {
                await error.WriteLineAsync("Invalid Git numstat inventory input.");
                return 2;
            }
            catch (IOException)
            {
                await error.WriteLineAsync("Git numstat inventory output could not be written.");
                return 1;
            }
        }

        internal static async Task<int> RunOfflineGitStatusAsync(Stream input, TextWriter output, TextWriter error)
        {
            var buffer = new byte[GitStatusInventory.MaximumInputBytes + 1];
            var count = 0;
            try
            {
                while (count < buffer.Length)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(count, buffer.Length - count));
                    if (read == 0) break;
                    count += read;
                }
            }
            catch (IOException)
            {
                await error.WriteLineAsync("Git status inventory input could not be read.");
                return 1;
            }

            if (count > GitStatusInventory.MaximumInputBytes)
            {
                await error.WriteLineAsync("Git status inventory input exceeds the size limit.");
                return 2;
            }

            string json;
            try
            {
                json = GitStatusInventory.ParsePorcelainV1Z(buffer.AsSpan(0, count)).ToJson();
            }
            catch (FormatException)
            {
                await error.WriteLineAsync("Invalid Git status inventory input.");
                return 2;
            }

            try
            {
                await output.WriteLineAsync(json);
            }
            catch (IOException)
            {
                await error.WriteLineAsync("Git status inventory output could not be written.");
                return 1;
            }

            return 0;
        }

        internal static async Task<int> RunOfflineInventoryAsync(string kind, TextReader input, TextWriter output, TextWriter error)
        {
            if (kind is "git-status" or "git-log" or "git-numstat")
            {
                await error.WriteLineAsync(kind == "git-status"
                    ? "Git status inventory requires raw byte input; text input is not accepted."
                    : kind == "git-log" ? "Git log inventory requires raw byte input; text input is not accepted."
                    : "Git numstat inventory requires raw byte input; text input is not accepted.");
                return 2;
            }

            if (kind is "dotnet-packages" or "dotnet-trx")
            {
                var isTrx = kind == "dotnet-trx";
                var label = isTrx ? "Test receipt" : "Package";
                var limit = isTrx ? DotnetTrxInventory.MaximumInputCharacters : DotnetPackagesInventory.MaximumInputBytes;
                var buffer = new char[limit + 1];
                var count = 0;
                try
                {
                    while (count < buffer.Length)
                    {
                        var read = await input.ReadAsync(buffer.AsMemory(count, buffer.Length - count));
                        if (read == 0) break;
                        count += read;
                    }
                }
                catch (IOException)
                {
                    await error.WriteLineAsync($"{label} inventory input could not be read.");
                    return 1;
                }
                if (count > limit)
                {
                    await error.WriteLineAsync($"{label} inventory input exceeds the size limit.");
                    return 2;
                }
                try
                {
                    var capture = new string(buffer, 0, count);
                    await output.WriteLineAsync(isTrx
                        ? DotnetTrxInventory.Parse(capture).ToJson()
                        : DotnetPackagesInventory.Parse(capture).ToJson());
                    return 0;
                }
                catch (FormatException)
                {
                    await error.WriteLineAsync(isTrx
                        ? "Invalid .NET test receipt inventory input."
                        : "Invalid .NET package inventory input.");
                    return 2;
                }
                catch (IOException)
                {
                    await error.WriteLineAsync($"{label} inventory output could not be written.");
                    return 1;
                }
            }

            if (kind is not ("openapi" or "dotnet-sdks" or "dotnet-runtimes"))
            {
                await error.WriteLineAsync(InventoryUsage);
                return 2;
            }

            try
            {
                // Do not use ReadToEnd: the caller controls the stream length.
                var limit = kind switch
                {
                    "openapi" => OpenApiReadOnlyCatalog.MaximumDocumentBytes,
                    "dotnet-runtimes" => DotnetRuntimeInventory.MaximumOutputLength,
                    _ => DotnetSdkInventory.MaximumOutputLength
                };
                var buffer = new char[limit + 1];
                var count = await input.ReadBlockAsync(buffer.AsMemory());
                if (count > limit)
                {
                    await error.WriteLineAsync("Inventory input exceeds the size limit.");
                    return 2;
                }

                var text = new string(buffer, 0, count);
                if (kind == "dotnet-sdks")
                {
                    await output.WriteLineAsync(DotnetSdkInventory.ParseListSdks(text).ToJson());
                    return 0;
                }

                if (kind == "dotnet-runtimes")
                {
                    await output.WriteLineAsync(DotnetRuntimeInventory.ParseListRuntimes(text).ToJson());
                    return 0;
                }

                var catalog = OpenApiReadOnlyCatalog.Parse(text);
                if (!catalog.IsValid)
                {
                    foreach (var diagnostic in catalog.Errors)
                        await error.WriteLineAsync(diagnostic);
                    return 2;
                }

                await output.WriteLineAsync(JsonSerializer.Serialize(catalog, JsonOptions));
                return 0;
            }
            catch (FormatException)
            {
                await error.WriteLineAsync(kind == "dotnet-runtimes"
                    ? "Invalid runtime inventory input."
                    : "Invalid SDK inventory input.");
                return 2;
            }
            catch (IOException)
            {
                await error.WriteLineAsync("Inventory input could not be read.");
                return 1;
            }
        }

        // The public CLI selects the operator's standard registry. The internal
        // directory parameter lets fixtures exercise the same command parser on
        // a disposable registry without touching the operator's real files.
        internal static async Task<int> RunManifestAsync(
            string[] args, string directory, TextWriter output, TextWriter error)
        {
            try
            {
                if (args is ["manifest", "export"])
                {
                    await output.WriteLineAsync(await Registry.ExportAsync(directory));
                    return 0;
                }
                if (args is ["manifest", "import", var path, "--confirm"])
                {
                    await Registry.ImportAsync(directory, path);
                    return 0;
                }
                if (args is ["manifest", "restore", "--confirm"])
                {
                    await Registry.RestoreAsync(directory);
                    return 0;
                }
                if (args is ["manifest", "restore-exact", "--confirm"])
                {
                    await Registry.RestoreExactAsync(directory);
                    return 0;
                }

                await error.WriteLineAsync("Usage: anything manifest export | manifest import <file> --confirm | manifest restore --confirm | manifest restore-exact --confirm");
                return 2;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                await error.WriteLineAsync("Operation failed.");
                return 1;
            }
        }

        internal static Task<int> RunPortableInventoryManifestAsync(
            string[] args, TextWriter output, TextWriter error) =>
            PortableInventoryManifestCommands.RunAsync(args, output, error);

        public static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error) =>
            args is ["inventory", "git-status" or "git-log" or "git-numstat"]
                ? RunAsync(args, Console.OpenStandardInput(), Console.IsInputRedirected, output, error)
                : RunAsync(args, Console.In, Console.IsInputRedirected, output, error);

        // Text-only offline inventory dispatch. Git formats require raw bytes and
        // is rejected here instead of decoding/re-encoding input lossily.
        internal static Task<int> RunAsync(
            string[] args,
            TextReader input,
            bool inputIsRedirected,
            TextWriter output,
            TextWriter error) =>
            RunAsync(args, input, inputIsRedirected, rawInput: null, output, error);

        // Byte-stream offline inventory dispatch for Git formats so invalid UTF-8
        // and exact byte framing reach the parser without text conversion.
        internal static async Task<int> RunAsync(
            string[] args,
            Stream input,
            bool inputIsRedirected,
            TextWriter output,
            TextWriter error)
        {
            if (args is not ["inventory", "git-status" or "git-log" or "git-numstat"])
            {
                await error.WriteLineAsync(InventoryUsage);
                return 2;
            }

            return await RunAsync(args, TextReader.Null, inputIsRedirected, input, output, error);
        }

        private static async Task<int> RunAsync(
            string[] args,
            TextReader input,
            bool inputIsRedirected,
            Stream? rawInput,
            TextWriter output,
            TextWriter error)
        {
            if (args.Length > 0 && args[0] == "inventory" && args.Length > 1 && args[^1] == "--help")
            {
                var helpResult = await RunInventoryHelpAsync(args, output);
                if (helpResult >= 0) return helpResult;
                await error.WriteLineAsync(InventoryUsage);
                return 2;
            }

            if (args is ["inventory", "openapi" or "dotnet-sdks" or "dotnet-runtimes" or "dotnet-packages" or "dotnet-trx" or "git-status" or "git-log" or "git-numstat"])
            {
                if (!inputIsRedirected)
                {
                    await error.WriteLineAsync("Supply inventory data on standard input.");
                    return 2;
                }

                if (args[1] is "git-status" or "git-log" or "git-numstat")
                {
                    if (rawInput is null)
                    {
                        await error.WriteLineAsync(args[1] == "git-status"
                            ? "Git status inventory requires raw byte input; text input is not accepted."
                            : args[1] == "git-log" ? "Git log inventory requires raw byte input; text input is not accepted."
                            : "Git numstat inventory requires raw byte input; text input is not accepted.");
                        return 2;
                    }

                    return args[1] switch
                    {
                        "git-status" => await RunOfflineGitStatusAsync(rawInput, output, error),
                        "git-log" => await RunOfflineGitLogAsync(rawInput, output, error),
                        _ => await RunOfflineGitNumstatAsync(rawInput, output, error)
                    };
                }

                return await RunOfflineInventoryAsync(args[1], input, output, error);
            }

            if (args.Length > 0 && args[0] == "mcp-reference")
                return await McpReferenceImport.RunAsync(args, output, error,
                    input: input, inputIsRedirected: inputIsRedirected);

            if (args is ["--version"])
            {
                var commit = typeof(BridgeCommand).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                    .SingleOrDefault(attribute => attribute.Key == "AnythingBridgeBuildCommit")?.Value;
                if (commit is null || !System.Text.RegularExpressions.Regex.IsMatch(commit, @"\A[0-9a-f]{40}\z")) commit = null;
                await output.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    product = "anything-bridge",
                    releaseStatus = "unreleased",
                    buildCommit = commit
                }, JsonOptions));
                return 0;
            }
            if (args.Length == 1 && args[0] is "--help" or "-h")
            {
                await output.WriteLineAsync(
                    "Usage: anything --version | discover gh | register gh | list | unregister gh --confirm | manifest export | manifest import <file> --confirm | manifest restore --confirm | manifest restore-exact --confirm | " + PortableInventoryManifestCommands.Usage + " | " + CommandSchemaCommands.Usage + " | " + RepositoryMetadataUsage + " | " + GhInspectionUsage + " | " + GhTreeInspectionUsage + " | " + HttpClientGrantUsage + " | " + InventoryUsage + " | " + ReviewedOpenApiCommands.Usage + " | " + ReviewedSkillCommands.Usage + " | " + DotnetSdkUsage + " | " + GitHeadUsage + " | " + NotificationAdapter.Usage + " | init-http-receipts <absolute-directory> --confirm | init-scoped-http-receipts <absolute-directory> --confirm | http-receipt-status <absolute-directory> | scoped-http-receipt-status <absolute-directory> | " + ScopedIntegrationCatalogCommands.Usage + " | " + CapabilityPlanner.Usage + " | " + McpReferenceImport.Usage + " | serve-http-scoped <port> <absolute-catalog-file> <absolute-scoped-grants-file> [--receipt-directory <absolute-initialized-directory>] --confirm | generate mcp <gh|dotnet|dotnet-version|git-metadata> | generate mcp git <absolute-schema-registry-file> <schema-id> | serve-stdio-generated <gh|dotnet|dotnet-version|git|git-metadata> <integration-id> <absolute-catalog-file> <absolute-scoped-grants-file> --confirm | serve-stdio-openapi <absolute-reviewed-contract-file> <absolute-openapi-grant-file> --confirm | serve-stdio-mcp-reference <absolute-imported-manifest-file> <absolute-client-grant-file> --confirm");
                return 0;
            }

            try
            {
                if (args.Length > 0 && args[0] == "gateway-catalog")
                    return await ScopedIntegrationCatalogCommands.RunAsync(args, output, error);
                if (args.Length > 0 && args[0] == "plan")
                    return await CapabilityPlanner.RunAsync(args, output, error);
                if (args.Length > 0 && args[0] == "auto")
                    return await CapabilityPlanner.RunAsync(args, output, error);

                if (args.Length > 0 && args[0] == "inventory-manifest")
                    return await PortableInventoryManifestCommands.RunAsync(args, output, error);

                if (args.Length > 0 && args[0] == "command-schema")
                    return await CommandSchemaCommands.RunAsync(args, output, error);

                if (args.Length > 0 && args[0] == "http-client")
                    return await HttpClientGrantCommands.RunAsync(
                        args, input, inputIsRedirected, HttpClientGrantStore.DefaultDirectory, TimeProvider.System, output, error);

                if (args.Length > 0 && args[0] == "openapi")
                    return await ReviewedOpenApiCommands.RunAsync(
                        args[1..], input, inputIsRedirected, output, error);

                if (args.Length > 0 && args[0] == "notification")
                    return await NotificationAdapter.RunAsync(args, output, error);

                if (args.Length > 1 && args[0] == "generate" && args[1] == "skill")
                    return await ReviewedSkillCommands.RunAsync(args[2..], output, error);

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

                if (args is ["generate", "mcp", "git", var registryPath, var schemaId])
                {
                    if (!Path.IsPathFullyQualified(registryPath))
                    {
                        await error.WriteLineAsync("Usage: anything generate mcp git <absolute-schema-registry-file> <schema-id>");
                        return 2;
                    }

                    try
                    {
                        var record = await CommandSchemaRegistry.InspectAsync(registryPath, schemaId);
                        if (!GeneratedMcpContract.TryCreateReviewedSchema("git", record, out var gitContract) ||
                            gitContract is null)
                        {
                            await error.WriteLineAsync("The reviewed Git schema is unavailable or unsupported.");
                            return 2;
                        }

                        await output.WriteLineAsync(gitContract.ToJson());
                        return 0;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                        JsonException or ArgumentException or InvalidOperationException or NotSupportedException or
                        System.Security.SecurityException)
                    {
                        await error.WriteLineAsync("The reviewed Git schema is unavailable or unsupported.");
                        return 2;
                    }
                }

                if (args is ["generate", "mcp", var cli])
                {
                    if (string.Equals(cli, "git", StringComparison.Ordinal) ||
                        !GeneratedMcpContract.TryCreate(cli, out var contract) || contract is null)
                    {
                        await error.WriteLineAsync("Usage: anything generate mcp <gh|dotnet|dotnet-version|git-metadata> | generate mcp git <absolute-schema-registry-file> <schema-id>");
                        return 2;
                    }

                    await output.WriteLineAsync(contract.ToJson());
                    return 0;
                }

                if (args is ["inventory", "github-metadata-descriptor"])
                {
                    await output.WriteLineAsync(ToolDescriptorInventory.CreateDefault().ToJson());
                    return 0;
                }

                if (args is ["list"])
                {
                    var integrations = await Registry.LoadAsync(Registry.DefaultDirectory);
                    await output.WriteLineAsync(JsonSerializer.Serialize(integrations, JsonOptions));
                    return 0;
                }

                if (args.Length > 0 && args[0] == "manifest")
                    return await RunManifestAsync(args, Registry.DefaultDirectory, output, error);

                if (args is ["unregister", "gh", "--confirm"])
                {
                    await Registry.UnregisterAsync(Registry.DefaultDirectory);
                    return 0;
                }

                if (args.Length > 0 && args[0] == "repo-view")
                {
                    if (args.Length != 6 || args[5] != "--confirm")
                    {
                        await error.WriteLineAsync(RepositoryMetadataUsage);
                        return 2;
                    }

                    return await RunRepositoryMetadataAsync(args[1], args[2], args[3], args[4], output);
                }

                if (args.Length > 0 && args[0] == "inspect-gh")
                {
                    if (args.Length != 3 || args[2] != "--confirm")
                    {
                        await error.WriteLineAsync(GhInspectionUsage);
                        return 2;
                    }

                    return await RunGhInspectionAsync(args[1], output);
                }

                if (args.Length > 0 && args[0] == "inspect-gh-tree")
                {
                    if (args.Length != 4 || args[3] != "--confirm")
                    {
                        await error.WriteLineAsync(GhTreeInspectionUsage);
                        return 2;
                    }

                    return await RunGhTreeInspectionAsync(args[1], args[2], output);
                }

                await error.WriteLineAsync(
                    "Usage: anything discover gh | register gh | list | unregister gh --confirm | manifest export | manifest import <file> --confirm | manifest restore --confirm | manifest restore-exact --confirm | " + PortableInventoryManifestCommands.Usage + " | " + CommandSchemaCommands.Usage + " | " + RepositoryMetadataUsage + " | " + GhInspectionUsage + " | " + GhTreeInspectionUsage + " | " + HttpClientGrantUsage + " | " + InventoryUsage + " | " + ReviewedOpenApiCommands.Usage + " | " + DotnetSdkUsage + " | " + GitHeadUsage + " | " + NotificationAdapter.Usage + " | init-http-receipts <absolute-directory> --confirm | init-scoped-http-receipts <absolute-directory> --confirm | http-receipt-status <absolute-directory> | scoped-http-receipt-status <absolute-directory> | " + ScopedIntegrationCatalogCommands.Usage + " | " + CapabilityPlanner.Usage + " | " + McpReferenceImport.Usage + " | serve-http-scoped <port> <absolute-catalog-file> <absolute-scoped-grants-file> [--receipt-directory <absolute-initialized-directory>] --confirm | generate mcp <gh|dotnet|dotnet-version|git-metadata> | generate mcp git <absolute-schema-registry-file> <schema-id> | serve-stdio-generated <gh|dotnet|dotnet-version|git|git-metadata> <integration-id> <absolute-catalog-file> <absolute-scoped-grants-file> --confirm | serve-stdio-openapi <absolute-reviewed-contract-file> <absolute-openapi-grant-file> --confirm");
                return 2;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                await error.WriteLineAsync("Operation failed.");
                return 1;
            }
        }

        internal static Task<int> RunRepositoryMetadataAsync(
            string expectedSha256, string account, string owner, string repository,
            TextWriter output, CancellationToken cancellationToken = default) =>
            RunRepositoryMetadataAsync(expectedSha256, account, owner, repository, output,
                Registry.DefaultDirectory, null, null, null, cancellationToken);

        // Internal fixture overload: the public command never accepts a
        // caller-supplied registry/profile path or backend.
        internal static async Task<int> RunRepositoryMetadataAsync(
            string expectedSha256, string account, string owner, string repository,
            TextWriter output, string registryDirectory, string? profileConfigDirectory,
            IGitHubRepositoryMetadataBackend? metadataBackend, Action<CancellationToken>? afterRegistryBoundedRead,
            CancellationToken cancellationToken = default)
        {
            var validation = RepositoryMetadataRequest.TryCreate(LocalOperatorClient, owner, repository);
            if (!validation.IsValid)
            {
                await WriteRepositoryMetadataResponseAsync(
                    output,
                    new LocalRepositoryMetadataResponse(
                        RepositoryMetadataDispatcher.OperationName,
                        TrustedGhProfile.GitHubHost,
                        null,
                        null,
                        null,
                        "validation_failed",
                        null,
                        validation.Issues));
                return 2;
            }

            if (expectedSha256.Length != 64 || expectedSha256.Any(character => !Uri.IsHexDigit(character)))
            {
                await WriteRepositoryMetadataResponseAsync(
                    output,
                    FailedResponse(validation.Value!.Repository.FullName, "executable_pin_invalid"));
                return 2;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var profileValidation = profileConfigDirectory is null
                    ? TrustedGhProfile.TryCreate(account)
                    : TrustedGhProfile.TryCreate(account, profileConfigDirectory);
                cancellationToken.ThrowIfCancellationRequested();
                if (!profileValidation.IsValid)
                {
                    await WriteRepositoryMetadataResponseAsync(
                        output,
                        FailedResponse(validation.Value!.Repository.FullName, "credential_profile_mismatch"));
                    return 1;
                }

                var integrations = await Registry.LoadAsync(
                    registryDirectory, cancellationToken, afterRegistryBoundedRead);
                cancellationToken.ThrowIfCancellationRequested();
                var registeredGh = integrations.SingleOrDefault(integration => integration.Name == "gh");
                var registeredIdentity = GhExecutableIdentity.TryCreate(registeredGh);
                if (!registeredIdentity.IsValid ||
                    !string.Equals(registeredIdentity.Value!.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    await WriteRepositoryMetadataResponseAsync(
                        output,
                        FailedResponse(validation.Value!.Repository.FullName, "executable_pin_mismatch"));
                    return 1;
                }

                var current = await GhDiscovery.InspectAsync(registeredIdentity.Value.ExecutablePath, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var currentIdentity = GhExecutableIdentity.TryCreate(current);
                if (!currentIdentity.IsValid || !registeredIdentity.Value.Matches(currentIdentity.Value))
                {
                    await WriteRepositoryMetadataResponseAsync(
                        output,
                        FailedResponse(validation.Value!.Repository.FullName, "executable_changed"));
                    return 1;
                }

                var profile = profileValidation.Value!;
                var activeAccount = await profile.IsActiveAccountAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!activeAccount)
                {
                    await WriteRepositoryMetadataResponseAsync(
                        output,
                        FailedResponse(validation.Value!.Repository.FullName, "credential_profile_mismatch"));
                    return 1;
                }

                cancellationToken.ThrowIfCancellationRequested();
                var policy = new RepositoryMetadataPolicy();
                var grant = policy.GrantRepositoryMetadata(
                    validation.Value!.Client,
                    validation.Value.Repository,
                    currentIdentity.Value!);
                var dispatcher = metadataBackend is null
                    ? new RepositoryMetadataDispatcher(policy, currentIdentity.Value!, profile)
                    : new RepositoryMetadataDispatcher(policy, currentIdentity.Value!, metadataBackend);
                try
                {
                    var result = await dispatcher.DispatchAsync(validation.Value, cancellationToken);
                    var response = new LocalRepositoryMetadataResponse(
                        RepositoryMetadataDispatcher.OperationName,
                        TrustedGhProfile.GitHubHost,
                        profile.Account,
                        validation.Value.Repository.FullName,
                        currentIdentity.Value!.Sha256,
                        result.Failure?.Code.ToString(),
                        result,
                        result.ValidationIssues);
                    await WriteRepositoryMetadataResponseAsync(output, response);
                    return result.Failure is null ? 0 : 1;
                }
                finally
                {
                    policy.Revoke(grant);
                }
            }
            catch (OperationCanceledException)
            {
                await WriteRepositoryMetadataResponseAsync(output,
                    FailedResponse(validation.Value!.Repository.FullName,
                        cancellationToken.IsCancellationRequested ? "cancelled" : "operation_failed"));
                return 1;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                                              ArgumentException or NotSupportedException or InvalidOperationException or
                                              System.Security.SecurityException)
            {
                await WriteRepositoryMetadataResponseAsync(
                    output,
                    FailedResponse(validation.Value!.Repository.FullName, "operation_failed"));
                return 1;
            }
        }

        private static LocalRepositoryMetadataResponse FailedResponse(string repository, string failure) =>
            new(
                RepositoryMetadataDispatcher.OperationName,
                TrustedGhProfile.GitHubHost,
                null,
                repository,
                null,
                failure,
                null,
                Array.Empty<ValidationIssue>());

        private static async Task WriteRepositoryMetadataResponseAsync(
            TextWriter output,
            LocalRepositoryMetadataResponse response) =>
            await output.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions));

        private static async Task<int> RunGhInspectionAsync(string expectedSha256, TextWriter output)
        {
            if (expectedSha256.Length != 64 || expectedSha256.Any(character => !Uri.IsHexDigit(character)))
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(
                    GhCommandReviewFailure("executable_pin_invalid"), JsonOptions));
                return 2;
            }

            try
            {
                var integrations = await Registry.LoadAsync(Registry.DefaultDirectory);
                var registeredGh = integrations.SingleOrDefault(integration => integration.Name == "gh");
                var registeredIdentity = GhExecutableIdentity.TryCreate(registeredGh);
                if (!registeredIdentity.IsValid ||
                    !string.Equals(registeredIdentity.Value!.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    await output.WriteLineAsync(JsonSerializer.Serialize(
                        GhCommandReviewFailure("executable_pin_mismatch"), JsonOptions));
                    return 1;
                }

                var review = await GhCommandInspector.InspectAsync(registeredIdentity.Value!);
                await output.WriteLineAsync(JsonSerializer.Serialize(review, JsonOptions));
                return review.Failure is null ? 0 : 1;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                                              ArgumentException or NotSupportedException or InvalidOperationException or
                                              System.Security.SecurityException)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(
                    GhCommandReviewFailure("inspection_failed"), JsonOptions));
                return 1;
            }
        }

        private static async Task<int> RunGhTreeInspectionAsync(string expectedSha256, string root, TextWriter output)
        {
            if (!GhHelpInventory.IsCommandName(root))
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(new GhCommandTreeReview("", "selected-root-subtree", GhCommandReviewFailure("root_invalid")), JsonOptions));
                return 2;
            }
            GhCommandTreeReview Wrap(string failure) => new(root, "selected-root-subtree", GhCommandReviewFailure(failure));
            if (expectedSha256.Length != 64 || expectedSha256.Any(character => !Uri.IsHexDigit(character)))
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(Wrap("executable_pin_invalid"), JsonOptions));
                return 2;
            }
            try
            {
                var integrations = await Registry.LoadAsync(Registry.DefaultDirectory);
                var registeredGh = integrations.SingleOrDefault(integration => integration.Name == "gh");
                var identity = GhExecutableIdentity.TryCreate(registeredGh);
                if (!identity.IsValid || !string.Equals(identity.Value!.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    await output.WriteLineAsync(JsonSerializer.Serialize(Wrap("executable_pin_mismatch"), JsonOptions));
                    return 1;
                }
                var review = await GhCommandInspector.InspectRootAsync(identity.Value!, root);
                await output.WriteLineAsync(JsonSerializer.Serialize(review, JsonOptions));
                return review.Review.Failure is null ? 0 : 1;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                                              ArgumentException or NotSupportedException or InvalidOperationException or
                                              System.Security.SecurityException)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(Wrap("inspection_failed"), JsonOptions));
                return 1;
            }
        }

        private static GhCommandReview GhCommandReviewFailure(string failure) =>
            new(
                SchemaVersion: GhCommandInspector.CurrentSchemaVersion,
                ReviewOnly: true,
                GrantsExecution: false,
                Provenance: null,
                VersionOutput: null,
                HelpText: null,
                Diagnostics: Array.Empty<ValidationIssue>(),
                Failure: failure);
    }

    public sealed record LocalRepositoryMetadataResponse(
        string Operation,
        string Host,
        string? Account,
        string? Repository,
        string? ExecutableSha256,
        string? Failure,
        RepositoryMetadataResult? Result,
        IReadOnlyList<ValidationIssue> ValidationIssues);
}
