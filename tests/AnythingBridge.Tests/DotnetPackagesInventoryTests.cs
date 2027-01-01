using System.Text.Json;

namespace AnythingBridge.Tests;

internal static class DotnetPackagesInventoryTests
{
    public static Task RunAsync(Action<bool, string> check)
    {
        const string capture = """{"version":1,"parameters":"--include-transitive","projects":[{"path":"C:\\repo\\app.csproj","frameworks":[{"framework":"net10.0","topLevelPackages":[{"id":"Direct.Pkg","requestedVersion":"[1.0, 2.0)","resolvedVersion":"1.5.0","autoReferenced":true}],"transitivePackages":[{"id":"Transit.Pkg","resolvedVersion":"2.1.0"}]}]}]}""";
        var parsed = DotnetPackagesInventory.Parse(capture);
        check(parsed.Version == 1 && parsed.Projects.Single().Frameworks.Single().Packages.Count == 2,
            "package inventory parses version 1 direct and transitive entries");
        check(parsed.Interpretation.Contains("do not establish absence, completeness, or vulnerability status", StringComparison.Ordinal),
            "package inventory labels capture limits without inferring omissions");
        var direct = parsed.Projects.Single().Frameworks.Single().Packages[0];
        check(direct.Id == "Direct.Pkg" && direct.Kind == "direct" && direct.RequestedVersion == "[1.0, 2.0)" &&
              direct.ResolvedVersion == "1.5.0" && direct.AutoReferenced == true,
            "package inventory preserves direct requested, resolved, and implicit-reference identity");
        var transitive = parsed.Projects.Single().Frameworks.Single().Packages.Single(p => p.Kind == "transitive");
        check(transitive.RequestedVersion is null && transitive.AutoReferenced is null,
            "package inventory leaves direct-only fields unset for transitive rows");
        check(parsed.ToJson() == DotnetPackagesInventory.Parse(capture).ToJson(),
            "package inventory output is deterministic");
        var output = new StringWriter();
        var error = new StringWriter();
        foreach (var bad in new[]
        {
            "{}", capture.Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal),
            capture.Replace("--include-transitive", "--include-transitive --outdated", StringComparison.Ordinal),
            capture.Replace("\"version\":1", "\"version\":1,\"version\":1", StringComparison.Ordinal),
            capture.Replace("\"id\":\"Transit.Pkg\"", "\"id\":\"Direct.Pkg\"", StringComparison.Ordinal),
            capture.Replace("\"topLevelPackages\":", "\"topLevelPackages\":null,\"topLevelPackagesDuplicate\":", StringComparison.Ordinal)
        })
        {
            var rejected = false;
            try { _ = DotnetPackagesInventory.Parse(bad); } catch (FormatException) { rejected = true; }
            check(rejected, "package inventory rejects malformed, unsupported, duplicate, or ambiguous metadata");
        }

        foreach (var bad in new[]
        {
            capture.Replace("\"version\":1", "\"version\":\"1\"", StringComparison.Ordinal),
            capture.Replace("\"version\":1", "\"version\":null", StringComparison.Ordinal),
            capture.Replace("\"version\":1", "\"version\":{}", StringComparison.Ordinal),
            capture.Replace("\"version\":1", "\"version\":1.5", StringComparison.Ordinal),
            capture.Replace("\"projects\":[", "\"projects\":{}", StringComparison.Ordinal),
            capture.Replace("\"frameworks\":[", "\"frameworks\":\"net10.0\"", StringComparison.Ordinal),
            capture.Replace("\"parameters\":\"--include-transitive\"", "\"parameters\":null", StringComparison.Ordinal),
            capture.Replace("\"path\":\"C:\\\\repo\\\\app.csproj\"", "\"path\":{}", StringComparison.Ordinal),
            capture.Replace("\"framework\":\"net10.0\"", "\"framework\":[]", StringComparison.Ordinal),
            capture.Replace("\"topLevelPackages\":[", "\"topLevelPackages\":[null,", StringComparison.Ordinal),
            capture.Replace("\"transitivePackages\":[", "\"transitivePackages\":true", StringComparison.Ordinal),
            capture.Replace("\"id\":\"Direct.Pkg\"", "\"id\":42", StringComparison.Ordinal),
            capture.Replace("\"requestedVersion\":\"[1.0, 2.0)\"", "\"requestedVersion\":false", StringComparison.Ordinal),
            capture.Replace("\"resolvedVersion\":\"1.5.0\"", "\"resolvedVersion\":{}", StringComparison.Ordinal),
            capture.Replace("\"autoReferenced\":true", "\"autoReferenced\":\"true\"", StringComparison.Ordinal),
            "{" + new string(' ', 30) // malformed JSON after ordinary whitespace
        })
        {
            output.GetStringBuilder().Clear(); error.GetStringBuilder().Clear();
            var code = BridgeCommand.RunOfflineInventoryAsync("dotnet-packages", new StringReader(bad), output, error).GetAwaiter().GetResult();
            check(code == 2 && output.ToString().Length == 0,
                "text-only offline dispatcher rejects invalid field types and malformed JSON with exit 2");
        }

        var actual = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "dotnet-packages-v1.json"));
        var captured = DotnetPackagesInventory.Parse(actual);
        check(captured.Projects.Count > 0 && captured.Projects.SelectMany(p => p.Frameworks)
              .SelectMany(f => f.Packages).Any(p => p.Kind == "direct") &&
              captured.Projects.SelectMany(p => p.Frameworks).SelectMany(f => f.Packages).Any(p => p.Kind == "transitive"),
            "package inventory accepts the captured v1 shape with a neutral synthetic project label");

        output.GetStringBuilder().Clear(); error.GetStringBuilder().Clear();
        var cliCode = BridgeCommand.RunOfflineInventoryAsync("dotnet-packages", new StringReader(actual), output, error).GetAwaiter().GetResult();
        check(cliCode == 0 && error.ToString().Length == 0 &&
              JsonDocument.Parse(output.ToString()).RootElement.GetProperty("projects").GetArrayLength() > 0,
            "text-only offline dispatcher accepts supplied package capture");
        output.GetStringBuilder().Clear(); error.GetStringBuilder().Clear();
        var invalidCode = BridgeCommand.RunOfflineInventoryAsync("dotnet-packages", new StringReader("{}"), output, error).GetAwaiter().GetResult();
        check(invalidCode == 2 && output.ToString().Length == 0, "text-only offline dispatcher rejects malformed package capture with exit 2");
        check(BridgeCommand.RunAsync(["inventory", "dotnet-packages"], new StringReader(capture), true, output, error).GetAwaiter().GetResult() == 0,
            "normal offline inventory dispatcher accepts package captures");
        check(BridgeCommand.RunAsync(["inventory", "dotnet-packages"], new ThrowingReader(), true, TextWriter.Null, error).GetAwaiter().GetResult() == 1,
            "package inventory reports input I/O failure");
        check(BridgeCommand.RunAsync(["inventory", "dotnet-packages"], new StringReader(capture), true, new ThrowingWriter(), error).GetAwaiter().GetResult() == 1,
            "package inventory reports output I/O failure");

        var tooLarge = new string(' ', DotnetPackagesInventory.MaximumInputBytes + 1);
        var sizeCode = BridgeCommand.RunOfflineInventoryAsync("dotnet-packages", new StringReader(tooLarge), output, error).GetAwaiter().GetResult();
        check(sizeCode == 2 && error.ToString().Contains("size limit", StringComparison.Ordinal),
            "package inventory dispatcher rejects input above the strict limit");

        var max = capture + new string(' ', DotnetPackagesInventory.MaximumInputBytes - System.Text.Encoding.UTF8.GetByteCount(capture));
        check(System.Text.Encoding.UTF8.GetByteCount(max) == DotnetPackagesInventory.MaximumInputBytes &&
              DotnetPackagesInventory.Parse(max).Version == 1,
            "package inventory accepts valid JSON at the exact byte limit");
        string UnicodeSizedJson(int byteCount)
        {
            var fullPath = new string('é', 4088);
            var prefix = "{\"version\":1,\"parameters\":\"--include-transitive\",\"projects\":[" +
                string.Join(',', Enumerable.Range(0, 127).Select(i => "{\"path\":\"" + i + fullPath + "\",\"frameworks\":[{\"framework\":\"net10.0\"}]}")) +
                ",{\"path\":\"last";
            const string suffix = "\",\"frameworks\":[{\"framework\":\"net10.0\"}]}]}";
            for (var chars = 0; chars <= 4090; chars++)
            {
                foreach (var ascii in new[] { "", "a" })
                {
                    var candidate = prefix + new string('é', chars) + ascii + suffix;
                    if (System.Text.Encoding.UTF8.GetByteCount(candidate) == byteCount) return candidate;
                }
            }
            throw new InvalidOperationException("Could not construct exact multibyte JSON size.");
        }
        var unicodeExact = UnicodeSizedJson(DotnetPackagesInventory.MaximumInputBytes);
        check(unicodeExact.Length < DotnetPackagesInventory.MaximumInputBytes &&
              System.Text.Encoding.UTF8.GetByteCount(unicodeExact) == DotnetPackagesInventory.MaximumInputBytes &&
              DotnetPackagesInventory.Parse(unicodeExact).Version == 1,
            "package inventory accepts valid multibyte JSON at exact byte limit");
        var multibyteOver = UnicodeSizedJson(DotnetPackagesInventory.MaximumInputBytes + 1);
        var multibyteRejected = false;
        try { _ = DotnetPackagesInventory.Parse(multibyteOver); } catch (FormatException) { multibyteRejected = true; }
        check(multibyteOver.Length < DotnetPackagesInventory.MaximumInputBytes &&
              System.Text.Encoding.UTF8.GetByteCount(multibyteOver) == DotnetPackagesInventory.MaximumInputBytes + 1 && multibyteRejected,
            "package inventory rejects valid multibyte JSON one byte above limit");

        string ProjectsJson(int count) => "{\"version\":1,\"parameters\":\"--include-transitive\",\"projects\":[" +
            string.Join(',', Enumerable.Range(0, count).Select(i => "{\"path\":\"p" + i + "\",\"frameworks\":[{\"framework\":\"net10.0\"}]}")) + "]}";
        check(DotnetPackagesInventory.Parse(ProjectsJson(DotnetPackagesInventory.MaximumProjects)).Projects.Count == DotnetPackagesInventory.MaximumProjects,
            "package inventory accepts 128 projects");
        Reject(ProjectsJson(DotnetPackagesInventory.MaximumProjects + 1), "package inventory rejects 129 projects");
        Reject("{\"version\":1,\"parameters\":\"--include-transitive\",\"projects\":[]}", "package inventory rejects zero projects");
        string FrameworksJson(int count) => "{\"version\":1,\"parameters\":\"--include-transitive\",\"projects\":[{\"path\":\"p\",\"frameworks\":[" +
            string.Join(',', Enumerable.Range(0, count).Select(i => "{\"framework\":\"net" + i + "\"}")) + "]}]}";
        check(DotnetPackagesInventory.Parse(FrameworksJson(DotnetPackagesInventory.MaximumFrameworksPerProject)).Projects.Single().Frameworks.Count ==
              DotnetPackagesInventory.MaximumFrameworksPerProject, "package inventory accepts 64 frameworks");
        Reject(FrameworksJson(DotnetPackagesInventory.MaximumFrameworksPerProject + 1), "package inventory rejects 65 frameworks");
        Reject("{\"version\":1,\"parameters\":\"--include-transitive\",\"projects\":[{\"path\":\"p\",\"frameworks\":[]}]}",
            "package inventory rejects zero frameworks");
        Reject(capture.Replace("Transit.Pkg", "direct.pkg", StringComparison.Ordinal), "package inventory rejects case-only duplicate IDs");

        string PackageRows(int count) => string.Join(',', Enumerable.Range(0, count)
            .Select(i => "{\"id\":\"P" + i + "\",\"resolvedVersion\":\"1.0\"}"));
        var tooManyPackages = "{\"version\":1,\"parameters\":\"--include-transitive\",\"projects\":[{\"path\":\"p\",\"frameworks\":[{\"framework\":\"net10.0\",\"transitivePackages\":[" +
                              PackageRows(DotnetPackagesInventory.MaximumPackages + 1) + "]}]}]}";
        var packageLimitRejected = false;
        try { _ = DotnetPackagesInventory.Parse(tooManyPackages); } catch (FormatException) { packageLimitRejected = true; }
        check(packageLimitRejected, "package inventory rejects a capture above the package count limit");
        var exactPackages = "{\"version\":1,\"parameters\":\"--include-transitive\",\"projects\":[{\"path\":\"p\",\"frameworks\":[{\"framework\":\"net10.0\",\"transitivePackages\":[" +
                            PackageRows(DotnetPackagesInventory.MaximumPackages) + "]}]}]}";
        check(DotnetPackagesInventory.Parse(exactPackages).Projects.Single().Frameworks.Single().Packages.Count ==
              DotnetPackagesInventory.MaximumPackages,
            "package inventory accepts the exact package count limit");
        return Task.CompletedTask;

        void Reject(string input, string description)
        {
            var rejected = false;
            try { _ = DotnetPackagesInventory.Parse(input); } catch (FormatException) { rejected = true; }
            check(rejected, description);
        }
    }

    private sealed class ThrowingReader : StringReader
    {
        public ThrowingReader() : base("") { }
        public override int Read(Span<char> buffer) => throw new IOException("synthetic input failure");
    }

    private sealed class ThrowingWriter : StringWriter
    {
        public override Task WriteLineAsync(string? value) => throw new IOException("synthetic output failure");
    }
}
