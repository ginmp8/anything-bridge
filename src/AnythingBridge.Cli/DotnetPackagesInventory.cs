using System.Text.Json;

namespace AnythingBridge;

public sealed record DotnetPackageEntry(string Id, string Kind, string? RequestedVersion,
    string ResolvedVersion, bool? AutoReferenced);
public sealed record DotnetPackageFramework(string Framework, IReadOnlyList<DotnetPackageEntry> Packages);
public sealed record DotnetPackageProject(string Path, IReadOnlyList<DotnetPackageFramework> Frameworks);
public sealed record DotnetPackagesInventory(int Version, string Capture, string Interpretation,
    IReadOnlyList<DotnetPackageProject> Projects)
{
    public const int MaximumInputBytes = 1_048_576;
    public const int MaximumProjects = 128;
    public const int MaximumFrameworksPerProject = 64;
    public const int MaximumPackages = 10_000;

    public static DotnetPackagesInventory Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaximumInputBytes)
            throw new FormatException("Package inventory input exceeds the size limit.");
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            Object(root, "version", "parameters", "projects");
            if (Int(root, "version") != 1) throw Bad("Unsupported report version.");
            if (String(root, "parameters") != "--include-transitive")
                throw Bad("Only unfiltered reports captured with --include-transitive are supported.");
            var projectsElement = Property(root, "projects");
            if (projectsElement.ValueKind != JsonValueKind.Array || projectsElement.GetArrayLength() is < 1 or > MaximumProjects)
                throw Bad("Invalid project collection.");
            var projects = new List<DotnetPackageProject>();
            var projectPaths = new HashSet<string>(StringComparer.Ordinal);
            var totalPackages = 0;
            foreach (var p in projectsElement.EnumerateArray())
            {
                Object(p, "path", "frameworks");
                var path = NonEmptyString(p, "path", 4096); // Opaque reported label; never resolved or opened.
                if (!projectPaths.Add(path)) throw Bad("Duplicate project label.");
                var fs = Property(p, "frameworks");
                if (fs.ValueKind != JsonValueKind.Array || fs.GetArrayLength() is < 1 or > MaximumFrameworksPerProject)
                    throw Bad("Invalid framework collection.");
                var frameworks = new List<DotnetPackageFramework>();
                var frameworkNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var f in fs.EnumerateArray())
                {
                    ObjectOptional(f, ["framework", "topLevelPackages", "transitivePackages"], ["framework"]);
                    var framework = NonEmptyString(f, "framework", 256);
                    if (!frameworkNames.Add(framework)) throw Bad("Duplicate framework.");
                    var packages = new List<DotnetPackageEntry>();
                    var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var category in new[] { (Name: "topLevelPackages", Kind: "direct"), (Name: "transitivePackages", Kind: "transitive") })
                    {
                        if (!TryProperty(f, category.Name, out var rows)) continue;
                        if (rows.ValueKind != JsonValueKind.Array) throw Bad("Package category must be an array.");
                        foreach (var row in rows.EnumerateArray())
                        {
                            if (++totalPackages > MaximumPackages) throw Bad("Too many packages.");
                            ObjectOptional(row, ["id", "requestedVersion", "resolvedVersion", "autoReferenced"],
                                category.Kind == "direct" ? ["id", "requestedVersion", "resolvedVersion"] : ["id", "resolvedVersion"]);
                            var id = NonEmptyString(row, "id", 256);
                            var resolved = NonEmptyString(row, "resolvedVersion", 256);
                            string? requested = TryProperty(row, "requestedVersion", out var rv) ? NonEmpty(rv, 256) : null;
                            bool? implicitReference = null;
                            if (TryProperty(row, "autoReferenced", out var ar))
                            {
                                if (ar.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Bad("Invalid autoReferenced value.");
                                implicitReference = ar.GetBoolean();
                            }
                            if (category.Kind == "transitive" && (requested is not null || implicitReference is not null))
                                throw Bad("Transitive package contains direct-only metadata.");
                            if (!ids.Add(id)) throw Bad("Duplicate or ambiguous package identity.");
                            packages.Add(new(id, category.Kind, requested, resolved, implicitReference));
                        }
                    }
                    frameworks.Add(new(framework, packages.OrderBy(x => x.Kind, StringComparer.Ordinal)
                        .ThenBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Id, StringComparer.Ordinal).ToArray()));
                }
                projects.Add(new(path, frameworks.OrderBy(x => x.Framework, StringComparer.Ordinal).ToArray()));
            }
            return new(1, "dotnet package list --include-transitive --format json --output-version 1 (supplied capture)",
                "Reported rows only; omissions do not establish absence, completeness, or vulnerability status.",
                projects.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray());
        }
        catch (JsonException) { throw Bad("Malformed JSON capture."); }
    }

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });

    private static FormatException Bad(string message) => new(message);
    private static JsonElement Property(JsonElement e, string name) => e.GetProperty(name);
    private static bool TryProperty(JsonElement e, string name, out JsonElement value) => e.TryGetProperty(name, out value);
    private static int Int(JsonElement e, string name)
    {
        var value = Property(e, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)
            ? n : throw Bad("Invalid integer field.");
    }
    private static string String(JsonElement e, string name) => NonEmpty(Property(e, name), 128);
    private static string NonEmptyString(JsonElement e, string name, int max) => NonEmpty(Property(e, name), max);
    private static string NonEmpty(JsonElement e, int max) => e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 and var len } s && len <= max
        ? s : throw Bad("Invalid string field.");
    private static void Object(JsonElement e, params string[] exact) => ObjectOptional(e, exact, exact);
    private static void ObjectOptional(JsonElement e, string[] allowed, string[] required)
    {
        if (e.ValueKind != JsonValueKind.Object) throw Bad("Expected an object.");
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in e.EnumerateObject())
            if (!found.Add(item.Name) || !allowed.Contains(item.Name, StringComparer.Ordinal)) throw Bad("Duplicate or unsupported field.");
        if (required.Any(key => !found.Contains(key))) throw Bad("Required field is missing.");
    }
}
