using System.Security.Cryptography;
using System.Text;
using AnythingBridge;
using ModelContextProtocol.Client;

if (args is ["--dotnet-runtime-inventory-tests-only"])
{
    var runtimeChecks = 0;
    await AnythingBridge.Tests.DotnetRuntimeInventoryTests.RunAsync((condition, description) =>
    {
        if (!condition) throw new InvalidOperationException("Failed: " + description);
        runtimeChecks++;
    });
    Console.WriteLine($"All {runtimeChecks} .NET runtime inventory checks passed.");
    return 0;
}

if (args is ["--git-status-inventory-tests-only"])
{
    var gitStatusChecks = 0;
    await AnythingBridge.Tests.GitStatusInventoryTests.RunAsync((condition, description) =>
    {
        if (!condition) throw new InvalidOperationException("Failed: " + description);
        gitStatusChecks++;
    });
    Console.WriteLine($"All {gitStatusChecks} Git status inventory checks passed.");
    return 0;
}

if (args is ["--git-log-inventory-tests-only"])
{
    var gitLogChecks = 0;
    await AnythingBridge.Tests.GitLogInventoryTests.RunAsync((condition, description) =>
    {
        if (!condition) throw new InvalidOperationException("Failed: " + description);
        gitLogChecks++;
    });
    Console.WriteLine($"All {gitLogChecks} Git log inventory checks passed.");
    return 0;
}

if (args is ["--git-numstat-inventory-tests-only"])
{
    var numstatChecks = 0;
    await AnythingBridge.Tests.GitNumstatInventoryTests.RunAsync((condition, description) =>
    {
        if (!condition) throw new InvalidOperationException("Failed: " + description);
        numstatChecks++;
    });
    Console.WriteLine($"All {numstatChecks} Git numstat inventory checks passed.");
    return 0;
}

if (args is ["--dotnet-packages-inventory-tests-only"])
{
    var packageChecks = 0;
    await AnythingBridge.Tests.DotnetPackagesInventoryTests.RunAsync((condition, description) =>
    {
        if (!condition) throw new InvalidOperationException("Failed: " + description);
        packageChecks++;
    });
    Console.WriteLine($"All {packageChecks} .NET package inventory checks passed.");
    return 0;
}

if (args is ["--dotnet-trx-inventory-tests-only"])
{
    var trxChecks = 0;
    await AnythingBridge.Tests.DotnetTrxInventoryTests.RunAsync((condition, description) =>
    {
        if (!condition) throw new InvalidOperationException("Failed: " + description);
        trxChecks++;
    });
    Console.WriteLine($"All {trxChecks} .NET test receipt inventory checks passed.");
    return 0;
}

if (args is ["--inventory-help-tests-only"])
{
    var inventoryHelpChecks = 0;
    await AnythingBridge.Tests.InventoryHelpTests.RunAsync((condition, description) =>
    {
        inventoryHelpChecks++;
        if (!condition) throw new InvalidOperationException("Failed: " + description);
    });
    Console.WriteLine($"All {inventoryHelpChecks} inventory help checks passed.");
    return 0;
}

if (args is ["--help"])
{
    Console.WriteLine("Temporary home: " + Environment.GetEnvironmentVariable("HOME"));
    Console.WriteLine("Temporary XDG data: " + Environment.GetEnvironmentVariable("XDG_DATA_HOME"));
    Console.WriteLine("Dotnet root: " + Environment.GetEnvironmentVariable("DOTNET_ROOT"));
    Console.WriteLine("Usage: AnythingBridge.Tests [<input>]");
    Console.WriteLine();
    Console.WriteLine("Commands:");
    Console.WriteLine("  report  Render a report");
    Console.WriteLine();
    Console.WriteLine("Arguments:");
    Console.WriteLine("  <input> <path>  Input file");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  -v, --verbose  Show details");
    Console.WriteLine("  --count <integer>  Maximum rows");
    Console.WriteLine("  --color MODE  Select output color");
    return 0;
}

if (args is ["report", "--help"])
{
    Console.WriteLine("Usage: AnythingBridge.Tests report <format>");
    Console.WriteLine();
    Console.WriteLine("Arguments:");
    Console.WriteLine("  <format> <enum>  Output format");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  -?, -h, --help  Show help");
    Console.WriteLine();
    Console.WriteLine("  --format MODE  Select format");
    return 0;
}

if (args is ["stderr", "--help"])
{
    Console.Error.WriteLine("Usage: AnythingBridge.Tests stderr");
    return 0;
}

if (args is ["--version"])
{
    Console.WriteLine("1.2.3");
    return 0;
}

if (args is ["overflow", "--help"])
{
    Console.Write(new string('x', 70_000));
    return 0;
}

if (args is ["slow", "--help"])
{
    await Task.Delay(TimeSpan.FromMinutes(1));
    return 0;
}

if (args is ["--real-gh-inspection-e2e", var ghExecutable, var ghSha256])
{
    // Explicit opt-in real help/version probe; never touches the user's registry or GH config.
    if (!Path.IsPathFullyQualified(ghExecutable) || ghSha256.Length != 64 || ghSha256.Any(ch => !Uri.IsHexDigit(ch)))
        return 2;
    using var ghDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
    var ghIdentity = GhExecutableIdentity.TryCreate(await GhDiscovery.InspectAsync(ghExecutable, ghDeadline.Token));
    if (!ghIdentity.IsValid || !string.Equals(ghIdentity.Value!.Sha256, ghSha256, StringComparison.OrdinalIgnoreCase))
        return 2;
    var ghReview = await GhCommandInspector.InspectAsync(ghIdentity.Value, ghDeadline.Token);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
    {
        ghReview.SchemaVersion, ghReview.ReviewOnly, ghReview.GrantsExecution, ghReview.Failure,
        Version = ghReview.VersionOutput?.Split('\n')[0], Entries = ghReview.Inventory?.Count ?? 0,
        DiagnosticCodes = ghReview.Diagnostics.Select(item => item.Code).Distinct().Order().ToArray(),
        RepoViewPresent = ghReview.Inventory?.Any(item => item.Path == "repo view") == true
    }));
    return ghReview.Failure is null && ghReview.ReviewOnly && !ghReview.GrantsExecution &&
           ghReview.Inventory?.Any(item => item.Path == "repo view") == true ? 0 : 1;
}

if (args is ["--real-gh-inspection-root-e2e", var selectedGhExecutable, var selectedGhSha256, var selectedGhRoot])
{
    // Explicit opt-in selected-root help/version probe; never touches registry or user GH config.
    if (!Path.IsPathFullyQualified(selectedGhExecutable) || selectedGhSha256.Length != 64 || selectedGhSha256.Any(ch => !Uri.IsHexDigit(ch)))
        return 2;
    using var ghDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
    var ghIdentity = GhExecutableIdentity.TryCreate(await GhDiscovery.InspectAsync(selectedGhExecutable, ghDeadline.Token));
    if (!ghIdentity.IsValid || !string.Equals(ghIdentity.Value!.Sha256, selectedGhSha256, StringComparison.OrdinalIgnoreCase))
        return 2;
    var ghReview = await GhCommandInspector.InspectRootAsync(ghIdentity.Value, selectedGhRoot, ghDeadline.Token);
    var entries = ghReview.Review.Inventory ?? Array.Empty<GhHelpInventory>();
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
    {
        ghReview.Scope, ghReview.SelectedRoot, ghReview.Review.SchemaVersion, ghReview.Review.ReviewOnly,
        ghReview.Review.GrantsExecution, ghReview.Review.Failure,
        Version = ghReview.Review.VersionOutput?.Split('\n')[0], Entries = entries.Count,
        Paths = entries.Select(item => item.Path).ToArray(),
        DiagnosticCodes = ghReview.Review.Diagnostics.Select(item => item.Code).Distinct().Order().ToArray()
    }));
    return ghReview.Review.Failure is null && ghReview.Review.ReviewOnly && !ghReview.Review.GrantsExecution &&
           entries.Count > 0 && entries[0].Path == selectedGhRoot &&
           entries.All(item => item.Path == selectedGhRoot || item.Path.StartsWith(selectedGhRoot + " ", StringComparison.Ordinal)) ? 0 : 1;
}

if (args is ["--gh-inspection-tests-only"])
{
    var inspectionRoot = Path.Combine(Path.GetTempPath(), "anythingbridge-gh-fixture-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(inspectionRoot);
    var ghChecks = 0;
    try
    {
        await AnythingBridge.Tests.GhCommandInspectorIntegrationTests.RunAsync((condition, description) =>
        {
            if (!condition) throw new InvalidOperationException("Failed: " + description);
            ghChecks++;
        }, inspectionRoot);
        Console.WriteLine($"All {ghChecks} gh inspection integration checks passed.");
        return 0;
    }
    finally { Directory.Delete(inspectionRoot, recursive: true); }
}

if (args.Length >= 2 && args[0] == "--gh-command-inspector-output-fixture")
    return AnythingBridge.Tests.GhCommandInspectorIntegrationTests.RunOutputFixture(args[1], args[2..]);

if (args is ["--gh-http-output-fixture", var outputFixtureStream, var outputFixturePipe])
    return await AnythingBridge.Tests.GhHttpOutputLimitTests.RunOutputFixtureAsync(outputFixtureStream, outputFixturePipe);

if (args is ["--generated-mcp-stdio-fixture", var generatedCli, var generatedId,
    var generatedCatalog, var generatedGrants, var generatedFixtureRoot])
    return await AnythingBridge.Tests.GeneratedMcpStdioTests.RunChildAsync(
        generatedCli, generatedId, generatedCatalog, generatedGrants, generatedFixtureRoot);

if (args is ["--legacy-mcp-stdio-fixture", var legacyMode, var legacyValue, var legacyHash, var legacyFixtureRoot])
    return await AnythingBridge.Tests.LegacyMcpStdioFrameTests.RunChildAsync(
        legacyMode, legacyValue, legacyHash, legacyFixtureRoot);

if (args is ["--gh-http-metadata-fixture", var ghMarker])
    return AnythingBridge.Tests.GhHttpBackendTests.RunMetadataFixture(ghMarker);

if (args is ["--process-tree-parent-fixture", var treeNonce, var treeParentPipe, var treeChildPipe])
    return await AnythingBridge.Tests.ProcessTreeCancellationTests.RunParentFixtureAsync(
        treeNonce, treeParentPipe, treeChildPipe);

if (args is ["--process-tree-leaf-fixture", var treeLeafPipe])
    return await AnythingBridge.Tests.ProcessTreeCancellationTests.RunLeafFixtureAsync(treeLeafPipe);

if (args is ["--process-tree-control-fixture", var treeControlNonce])
    return AnythingBridge.Tests.ProcessTreeCancellationTests.RunControlFixture(treeControlNonce);

if (args is ["--process-tree-file-parent-fixture", var fileTreeNonce, var treeDirectory])
    return await AnythingBridge.Tests.ProcessWaitBoundedTests.RunParentFixtureAsync(
        fileTreeNonce, treeDirectory);

if (args is ["--process-tree-detached-parent-fixture", var detachedNonce, var detachedDirectory])
    return await AnythingBridge.Tests.ProcessWaitBoundedTests.RunDetachedParentFixtureAsync(
        detachedNonce, detachedDirectory);

if (args is ["--process-tree-file-leaf-fixture", var leafTreeDirectory])
    return await AnythingBridge.Tests.ProcessWaitBoundedTests.RunLeafFixtureAsync(leafTreeDirectory);

if (args is ["--process-tree-environment-fixture", var scopedKey, var ambientKey])
    return AnythingBridge.Tests.ProcessWaitBoundedTests.RunEnvironmentFixture(scopedKey, ambientKey);

if (args is ["--notification-fixture-child", var notificationFixtureRoot])
    return await AnythingBridge.Tests.NotificationAdapterTests.RunLiveFixtureChildAsync(notificationFixtureRoot);

if (args.Length >= 1 && args[0] == "--process-tree-argv-fixture")
{
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(args.Skip(1).ToArray()));
    return 0;
}

if (args is ["--dotnet-process-tree-tests-only"])
{
    var count = 0;
    await AnythingBridge.Tests.ProcessWaitBoundedTests.RunAsync((condition, description) =>
    {
        count++;
        if (!condition) throw new InvalidOperationException("Failed: " + description);
        Console.WriteLine("PASS: " + description);
    });
    Console.WriteLine($"All {count} dotnet process-tree checks passed.");
    return 0;
}

if (args is ["--process-tree-tests-only"])
{
    var processTreeChecks = 0;
    await AnythingBridge.Tests.ProcessTreeCancellationTests.RunAsync(CheckProcessTreeOnly);
    await AnythingBridge.Tests.ProcessWaitBoundedTests.RunAsync(CheckProcessTreeOnly);
    Console.WriteLine($"All {processTreeChecks} process-tree checks passed.");
    return 0;

    void CheckProcessTreeOnly(bool condition, string description)
    {
        processTreeChecks++;
        if (!condition)
            throw new Exception("Failed: " + description);
    }
}

if (args is ["--notification-adapter-tests-only"])
{
    var notificationTestRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-notification-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(notificationTestRoot);
    var notificationChecks = 0;
    try
    {
        await AnythingBridge.Tests.NotificationAdapterTests.RunAsync(CheckNotificationOnly, notificationTestRoot);
        Console.WriteLine($"All {notificationChecks} notification adapter checks passed.");
        return 0;
    }
    finally
    {
        Directory.Delete(notificationTestRoot, recursive: true);
    }

    void CheckNotificationOnly(bool condition, string description)
    {
        notificationChecks++;
        if (!condition)
            throw new Exception("Failed: " + description);
    }
}

if (args is ["--scoped-read-file-tests-only", var kind])
{
    var scopedReadRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-scoped-read-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(scopedReadRoot);
    var scopedReadChecks = 0;
    try
    {
        await AnythingBridge.Tests.ScopedReadRegularFileTests.RunAsync(CheckScopedRead, scopedReadRoot, kind);
        Console.WriteLine($"All {scopedReadChecks} scoped regular-file checks passed.");
        return 0;
    }
    finally { Directory.Delete(scopedReadRoot, recursive: true); }

    void CheckScopedRead(bool condition, string description)
    {
        scopedReadChecks++;
        if (!condition) throw new Exception("Failed: " + description);
    }
}

if (args is ["--receipt-capacity-inspection-tests-only"])
{
    var capacityRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-receipt-inspection-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(capacityRoot);
    var capacityChecks = 0;
    try
    {
        await AnythingBridge.Tests.HttpReceiptCapacityInspectionTests.RunAsync((condition, description) =>
        {
            if (!condition) throw new InvalidOperationException("Failed: " + description);
            capacityChecks++;
        }, capacityRoot);
        Console.WriteLine($"All {capacityChecks} receipt capacity inspection checks passed.");
        return 0;
    }
    finally { Directory.Delete(capacityRoot, recursive: true); }
}

if (args is ["--scoped-post-admission-retry-tests-only"])
{
    var postAdmissionChecks = 0;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await AnythingBridge.Tests.ScopedIntegrationHttpTests.RunPostAdmissionRetryChecksAsync(
        (condition, description) =>
        {
            if (!condition) throw new InvalidOperationException("Failed: " + description);
            postAdmissionChecks++;
        }, timeout.Token);
    Console.WriteLine($"All {postAdmissionChecks} scoped post-admission retry checks passed.");
    return 0;
}

if (args is ["--scoped-integration-http-tests-only"])
{
    var scopeRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-scoped-http-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(scopeRoot);
    var scopedHttpFixtureChecks = 0;
    try
    {
        await AnythingBridge.Tests.ScopedIntegrationHttpTests.RunAsync((condition, description) =>
        {
            scopedHttpFixtureChecks++;
            if (!condition) throw new Exception("Failed: " + description);
        }, scopeRoot);
        Console.WriteLine($"All {scopedHttpFixtureChecks} scoped integration HTTP checks passed.");
        return 0;
    }
    finally { Directory.Delete(scopeRoot, recursive: true); }
}

if (args is ["--command-schema-tests-only"])
{
    var commandSchemaRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-command-schema-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(commandSchemaRoot);
    var commandSchemaChecks = 0;
    try
    {
        await AnythingBridge.Tests.CommandSchemaInventoryTests.RunAsync(CheckOnly, commandSchemaRoot);
        Console.WriteLine($"All {commandSchemaChecks} command schema checks passed.");
        return 0;
    }
    finally
    {
        Directory.Delete(commandSchemaRoot, recursive: true);
    }

    void CheckOnly(bool condition, string description)
    {
        commandSchemaChecks++;
        if (!condition)
            throw new Exception("Failed: " + description);
    }
}

if (args is ["--docker-azure-classifier-tests-only"])
{
    var classifierChecks = 0;
    await AnythingBridge.Tests.DockerAzureCommandClassifierTests.RunAsync((condition, description) =>
    {
        classifierChecks++;
        if (!condition) throw new Exception("Failed: " + description);
    });
    Console.WriteLine($"All {classifierChecks} Docker/Azure classifier checks passed.");
    return 0;
}

if (args is ["--reviewed-mcp-tests-only"])
{
    var reviewedMcpRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-reviewed-mcp-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(reviewedMcpRoot);
    var reviewedMcpChecks = 0;
    try
    {
        await AnythingBridge.Tests.ReviewedMcpConversionTests.RunAsync(CheckOnly, reviewedMcpRoot);
        Console.WriteLine($"All {reviewedMcpChecks} reviewed MCP conversion checks passed.");
        return 0;
    }
    finally
    {
        Directory.Delete(reviewedMcpRoot, recursive: true);
    }

    void CheckOnly(bool condition, string description)
    {
        reviewedMcpChecks++;
        if (!condition)
            throw new Exception("Failed: " + description);
    }
}

if (args is ["--generated-mcp-stdio-tests-only"])
{
    var generatedRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-generated-mcp-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(generatedRoot);
    var generatedChecks = 0;
    try
    {
        await AnythingBridge.Tests.GeneratedMcpStdioTests.RunAsync((condition, description) =>
        {
            generatedChecks++;
            if (!condition) throw new Exception("Failed: " + description);
        }, generatedRoot);
        Console.WriteLine($"All {generatedChecks} generated MCP stdio checks passed.");
        return 0;
    }
    finally
    {
        Directory.Delete(generatedRoot, recursive: true);
    }
}

if (args is ["--legacy-mcp-stdio-tests-only"])
{
    var legacyRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-legacy-mcp-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(legacyRoot);
    var legacyChecks = 0;
    try
    {
        await AnythingBridge.Tests.LegacyMcpStdioFrameTests.RunAsync((condition, description) =>
        {
            legacyChecks++;
            if (!condition) throw new Exception("Failed: " + description);
        }, legacyRoot);
        Console.WriteLine($"All {legacyChecks} legacy MCP stdio checks passed.");
        return 0;
    }
    finally { Directory.Delete(legacyRoot, recursive: true); }
}

if (args is ["--reviewed-openapi-tests-only"])
{
    var reviewedOpenApiRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-reviewed-openapi-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(reviewedOpenApiRoot);
    var reviewedOpenApiChecks = 0;
    try
    {
        await AnythingBridge.Tests.ReviewedOpenApiTests.RunAsync(CheckOnly, reviewedOpenApiRoot);
        Console.WriteLine($"All {reviewedOpenApiChecks} reviewed OpenAPI checks passed.");
        return 0;
    }
    finally
    {
        Directory.Delete(reviewedOpenApiRoot, recursive: true);
    }

    void CheckOnly(bool condition, string description)
    {
        reviewedOpenApiChecks++;
        if (!condition)
            throw new Exception("Failed: " + description);
    }
}

if (args is ["--reviewed-openapi-contract-tests-only"])
{
    var contractRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-openapi-contract-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(contractRoot);
    var openApiContractChecks = 0;
    try
    {
        await AnythingBridge.Tests.ReviewedOpenApiTests.RunContractOnlyAsync((condition, description) =>
        {
            openApiContractChecks++;
            if (!condition) throw new Exception("Failed: " + description);
        }, contractRoot);
        Console.WriteLine($"All {openApiContractChecks} reviewed OpenAPI contract checks passed.");
        return 0;
    }
    finally { Directory.Delete(contractRoot, recursive: true); }
}

if (args is ["--reviewed-skill-generator-tests-only"])
{
    var skillRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-reviewed-skill-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(skillRoot);
    var skillChecks = 0;
    try
    {
        await AnythingBridge.Tests.ReviewedSkillGeneratorTests.RunAsync(CheckSkill, skillRoot);
        Console.WriteLine($"All {skillChecks} reviewed Skill generator checks passed.");
        return 0;
    }
    finally
    {
        Directory.Delete(skillRoot, recursive: true);
    }

    void CheckSkill(bool condition, string description)
    {
        skillChecks++;
        if (!condition)
            throw new Exception("Failed: " + description);
    }
}

if (args is ["--mcp-reference-import-tests-only"])
{
    var referenceRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-mcp-reference-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(referenceRoot);
    var referenceChecks = 0;
    try
    {
        await AnythingBridge.Tests.McpReferenceImportTests.RunAsync(CheckOnly, referenceRoot);
        Console.WriteLine($"All {referenceChecks} local MCP reference checks passed.");
        return 0;
    }
    finally
    {
        Directory.Delete(referenceRoot, recursive: true);
    }

    void CheckOnly(bool condition, string description)
    {
        referenceChecks++;
        if (!condition)
            throw new Exception("Failed: " + description);
    }
}

if (args is ["--capability-planner-tests-only"])
{
    var plannerRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-capability-plan-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(plannerRoot);
    var plannerChecks = 0;
    try
    {
        await AnythingBridge.Tests.CapabilityPlannerTests.RunAsync(CheckPlannerOnly, plannerRoot);
        Console.WriteLine($"All {plannerChecks} capability planner checks passed.");
        return 0;
    }
    finally
    {
        Directory.Delete(plannerRoot, recursive: true);
    }

    void CheckPlannerOnly(bool condition, string description)
    {
        plannerChecks++;
        if (!condition)
            throw new Exception("Failed: " + description);
    }
}

var httpReceiptFixtureExitCode = await AnythingBridge.Tests.HttpReceiptRecoveryTests.TryRunFixtureAsync(args);
if (httpReceiptFixtureExitCode is not null)
    return httpReceiptFixtureExitCode.Value;

var scopedHttpCrashFixtureExitCode = await AnythingBridge.Tests.ScopedIntegrationHttpTests.TryRunCrashFixtureAsync(args);
if (scopedHttpCrashFixtureExitCode is not null)
    return scopedHttpCrashFixtureExitCode.Value;

var receiptFixtureExitCode = AnythingBridge.Tests.ExecutionReceiptJournalTests.TryRunFixture(args);
if (receiptFixtureExitCode is not null)
    return receiptFixtureExitCode.Value;

if (args is ["--registry-write-fixture", var directory, var readyPath, var releasePath,
        var executablePath, var sha256])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    await File.WriteAllTextAsync(readyPath, "ready", deadline.Token);
    while (!File.Exists(releasePath))
        await Task.Delay(20, deadline.Token);
    await Registry.SaveAsync(directory, new Integration("gh", executablePath, sha256));
    return 0;
}

if (args is ["--portable-inventory-register-fixture", var inventoryPath, var inventoryId,
        var inventoryExecutable, var inventoryHash])
{
    await PortableInventoryManifest.RegisterAsync(inventoryPath, new PortableInventoryEntry(inventoryId,
        inventoryExecutable, inventoryHash, [PortableCapability.GithubCliHelpInventory], [], "local-registration"));
    return 0;
}

if (args is ["--registry-save-stage-fixture", var stageDirectory, var stageReadyPath, var stageReleasePath,
        var stageExecutablePath, var stageSha256])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    await Registry.SaveAsync(
        stageDirectory,
        new Integration("gh", stageExecutablePath, stageSha256),
        pendingPath => RegistryRecoveryTests.PauseAfterStageAsync(
            pendingPath, stageReadyPath, stageReleasePath, deadline.Token));
    return 0;
}

if (args is ["--registry-direct-save-fixture", var directDirectory, var directReadyPath,
        var directExecutablePath, var directSha256])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var lockContended = false;
    try
    {
        using var unexpected = new FileStream(Path.Combine(directDirectory, ".registry.lock"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }
    catch (IOException) { lockContended = true; }
    if (!lockContended) return 3;
    var write = Registry.SaveAsync(directDirectory, new Integration("gh", directExecutablePath, directSha256));
    await RegistryRecoveryTests.WriteSignalAsync(directReadyPath, "lock-contended", deadline.Token);
    await write.WaitAsync(deadline.Token);
    return 0;
}

if (args is ["--registry-export-fixture", var exportDirectory, var exportPath])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await File.WriteAllTextAsync(exportPath, await Registry.ExportAsync(exportDirectory), deadline.Token);
    return 0;
}

if (args is ["--registry-restore-fixture", var restoreDirectory])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await Registry.RestoreExactAsync(restoreDirectory).WaitAsync(deadline.Token);
    return 0;
}

if (args is ["--stdio-fixture"])
{
    var dispatchCount = 0;
    await ScopedStdio.RunAsync(async (output, _) =>
    {
        if (++dispatchCount > 1)
            return 1;
        await output.WriteLineAsync("""{"dispatchCount":1,"repository":"fixture/approved"}""");
        return 0;
    });
    return 0;
}

if (args is ["--registry-stage-fixture", var stagingDirectory])
{
    // The fixture helper returns only after its pending stage and lock are closed.
    var pendingName = await RegistryRecoveryTests.StageOrphanedGenerationAsync(stagingDirectory);
    Console.WriteLine(pendingName);
    return 0;
}

if (args is ["--git-metadata-tests-only"])
{
    var gitMetadataChecks = 0;
    await AnythingBridge.Tests.GeneratedMcpContractTests.RunAsync((condition, description) =>
    {
        gitMetadataChecks++;
        if (!condition) throw new Exception("Failed: " + description);
    });
    await AnythingBridge.Tests.GitHeadProbeTests.RunAsync((condition, description) =>
    {
        gitMetadataChecks++;
        if (!condition) throw new Exception("Failed: " + description);
    });
    Console.WriteLine($"Git probe checks completed: {gitMetadataChecks}.");
    return 0;
}

if (args is ["--git-head-e2e"])
{
    var focusedChecks = 0;
    void FocusedCheck(bool condition, string description)
    {
        focusedChecks++;
        if (!condition)
            throw new Exception("Failed: " + description);
    }

    await AnythingBridge.Tests.GitHeadProbeTests.RunAsync(FocusedCheck, requireWindowsHosts: true);
    Console.WriteLine($"Git HEAD focused checks completed: {focusedChecks}.");
    return 0;
}

if (args is ["--dotnet-sdk-e2e"])
{
    var focusedChecks = 0;
    void FocusedCheck(bool condition, string description)
    {
        focusedChecks++;
        if (!condition)
            throw new Exception("Failed: " + description);
    }

    await AnythingBridge.Tests.DotnetSdkHostProbeTests.RunAsync(FocusedCheck, requireInstalledHost: true);
    Console.WriteLine($".NET SDK inventory focused checks completed: {focusedChecks}.");
    return 0;
}

if (args is ["--gh-discovery-safety"])
{
    var focusedRoot = Path.Combine(Path.GetTempPath(), "anything-bridge-gh-discovery-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(focusedRoot);
    var focusedChecks = 0;
    void FocusedCheck(bool condition, string description)
    {
        focusedChecks++;
        if (!condition)
            throw new Exception("Failed: " + description);
    }

    try
    {
        await AnythingBridge.Tests.GhDiscoverySafetyTests.RunAsync(FocusedCheck, focusedRoot);
        Console.WriteLine($"Executable discovery safety checks completed: {focusedChecks}.");
    }
    finally
    {
        Directory.Delete(focusedRoot, recursive: true);
    }
    return 0;
}


var root = Path.Combine(Path.GetTempPath(), "anything-bridge-tests-" + Guid.NewGuid().ToString("N"));
var checks = 0;
var versionOutput = new StringWriter();
Check(await BridgeCommand.RunAsync(["--version"], versionOutput, TextWriter.Null) == 0,
    "build identity is available without installation or configuration");
using (var versionJson = System.Text.Json.JsonDocument.Parse(versionOutput.ToString()))
{
    var value = versionJson.RootElement;
    Check(value.GetProperty("product").GetString() == "anything-bridge" &&
          value.GetProperty("releaseStatus").GetString() == "unreleased" &&
          (value.GetProperty("buildCommit").ValueKind == System.Text.Json.JsonValueKind.Null ||
           System.Text.RegularExpressions.Regex.IsMatch(value.GetProperty("buildCommit").GetString()!, "^[0-9a-f]{40}$")),
        "identity reports an unreleased build with only a recognized commit or unknown");
}
Check(await BridgeCommand.RunAsync(["--version", "extra"], TextWriter.Null, TextWriter.Null) != 0,
    "build identity rejects extra arguments");
Directory.CreateDirectory(root);
try
{
    var bin = Path.Combine(root, "bin");
    Directory.CreateDirectory(bin);
    var executable = Path.Combine(bin, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
    var contents = Encoding.UTF8.GetBytes("not an executable; discovery must not run this");
    await File.WriteAllBytesAsync(executable, contents);
    if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);

    Check(await GhDiscovery.FindAsync(null) is null, "empty PATH");
    Check(await GhDiscovery.FindAsync("relative-path") is null, "relative PATH is ignored");
    Check(await GhDiscovery.FindAsync(new string('x', GhDiscovery.MaximumPathLength + 1)) is null, "oversized PATH rejected");
    var overEntryLimit = string.Join(
        Path.PathSeparator,
        Enumerable.Range(0, GhDiscovery.MaximumPathEntries)
            .Select(index => Path.Combine(root, "missing-" + index))
            .Append(bin));
    Check(await GhDiscovery.FindAsync(overEntryLimit) is null, "PATH entry count is bounded");
    var expectedExecutablePath = (await GhDiscovery.InspectAsync(executable))?.ExecutablePath;
    var found = await GhDiscovery.FindAsync(Path.Combine(root, "missing") + Path.PathSeparator + bin);
    Check(found is not null && found.ExecutablePath == expectedExecutablePath, "discover gh without launching it");
    Check(found!.Sha256 == Convert.ToHexString(SHA256.HashData(contents)).ToLowerInvariant(), "SHA-256 inventory fingerprint");

    var identityValidation = GhExecutableIdentity.TryCreate(found);
    Check(identityValidation.IsValid, "valid executable identity accepted");
    var identity = identityValidation.Value!;
    Check(!GhExecutableIdentity.TryCreate(new Integration("gh", Path.Combine(bin, "other.exe"), found.Sha256)).IsValid,
        "pinned gh identity requires the gh executable name");
    Check(!GhExecutableIdentity.TryCreate(new Integration("gh", executable, "not-a-hash")).IsValid,
        "malformed executable fingerprint rejected");
    Check(!GhExecutableIdentity.TryCreate(new Integration("other", executable, found.Sha256)).IsValid,
        "non-gh executable identity rejected");

    if (!OperatingSystem.IsWindows())
    {
        File.SetUnixFileMode(executable, UnixFileMode.UserRead);
        Check(await GhDiscovery.FindAsync(bin) is null, "non-executable ignored");
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    var linkBin = Path.Combine(root, "link-bin");
    Directory.CreateDirectory(linkBin);
    var link = Path.Combine(linkBin, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
    try
    {
        File.CreateSymbolicLink(link, executable);
        var linked = await GhDiscovery.FindAsync(linkBin);
        Check(linked is not null && linked.ExecutablePath == expectedExecutablePath, "executable symlink resolves to its target");
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    {
        Console.WriteLine("Symlink check skipped because this host does not permit creating test symlinks.");
    }

    await AnythingBridge.Tests.GhDiscoverySafetyTests.RunAsync(Check, root);

    var registry = Path.Combine(root, "registry");
    Check((await Registry.LoadAsync(registry)).Count == 0, "missing registry");
    await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Registry.SaveAsync(registry, found)));
    var entries = await Registry.LoadAsync(registry);
    Check(entries.Count == 1 && entries[0] == found, "concurrent registration and persistence");
    var legacy = Path.Combine(root, "legacy");
    Directory.CreateDirectory(legacy);
    var v1 = System.Text.Json.JsonSerializer.Serialize(new { version = 1, integrations = new[] { found } },
        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
    await File.WriteAllTextAsync(Path.Combine(legacy, "registry.json"), v1);
    Check((await Registry.LoadAsync(legacy)).Single() == found &&
          (await Registry.ExportAsync(legacy)).Contains("\"version\": 2", StringComparison.Ordinal),
        "version 1 remains readable and exports as version 2");
    foreach (var unconfirmed in new[] { new[] { "manifest", "restore" }, new[] { "manifest", "restore-exact" }, new[] { "unregister", "gh" }, new[] { "manifest", "import", "not-read" } })
        Check(await BridgeCommand.RunAsync(unconfirmed, TextWriter.Null, TextWriter.Null) == 2,
            "manifest mutation requires explicit operator confirmation");

    var export = Path.Combine(root, "manifest.json");
    await File.WriteAllTextAsync(export, await Registry.ExportAsync(registry));
    await Registry.UnregisterAsync(registry);
    Check((await Registry.LoadAsync(registry)).Count == 0, "unregister clears local inventory");
    await Registry.RestoreAsync(registry);
    Check((await Registry.LoadAsync(registry)).Single() == found, "rollback restores previous inventory");
    var imported = Path.Combine(root, "imported");
    await Registry.ImportAsync(imported, export);
    Check((await Registry.LoadAsync(imported)).Single() == found &&
          (await Registry.ExportAsync(imported)).Contains("\"trust\": \"inventory-only\"", StringComparison.Ordinal),
        "import round-trips identity without delegating execution authority");

    await File.WriteAllTextAsync(Path.Combine(registry, "registry.json"), "broken");
    await Registry.RestoreAsync(registry);
    Check((await Registry.LoadAsync(registry)).Single() == found, "explicit recovery keeps the known-good backup");
    await File.WriteAllTextAsync(export, new string(' ', 32769));
    try
    {
        await Registry.ImportAsync(imported, export);
        throw new Exception("oversized import was accepted");
    }
    catch (System.Text.Json.JsonException)
    {
        Check((await Registry.LoadAsync(imported)).Single() == found, "oversized import leaves live inventory untouched");
    }

    await File.WriteAllTextAsync(export, """{"version":2,"trust":"authorized","source":"import","integrations":[]}""");
    try
    {
        await Registry.ImportAsync(imported, export);
        throw new Exception("manifest declared its own trust");
    }
    catch (System.Text.Json.JsonException)
    {
        Check((await Registry.LoadAsync(imported)).Single() == found, "manifest cannot declare execution trust");
    }

    var catalog = Path.Combine(registry, "registry.json");
    await File.WriteAllTextAsync(catalog, """{"version":99,"integrations":[]}""");
    try
    {
        await Registry.SaveAsync(registry, found);
        throw new Exception("unsupported registry was overwritten");
    }
    catch (System.Text.Json.JsonException)
    {
        Check((await File.ReadAllTextAsync(catalog)).Contains("99", StringComparison.Ordinal), "invalid registry preserved");
    }

    try
    {
        await Registry.SaveAsync(registry, new Integration("gh", executable, "bad"));
        throw new Exception("malformed fingerprint was registered");
    }
    catch (ArgumentException)
    {
        Check(true, "malformed fingerprint not registered");
    }

    var clientResult = ClientIdentity.TryCreate("desktop-client");
    var repositoryResult = GitHubRepositoryScope.TryCreate("Acme", "Widgets");
    Check(clientResult.IsValid && repositoryResult.IsValid, "valid client and repository scope accepted");
    Check(repositoryResult.Value!.FullName == "acme/widgets", "repository scope canonicalized");
    Check(!RepositoryMetadataRequest.TryCreate("client/other", "acme", "widgets").IsValid,
        "invalid client identifier rejected");
    Check(!RepositoryMetadataRequest.TryCreate("client", "--repo", "widgets").IsValid,
        "option-like owner rejected");
    Check(!RepositoryMetadataRequest.TryCreate("client", "acme", "../widgets").IsValid,
        "repository traversal rejected");
    Check(!RepositoryMetadataRequest.TryCreate("client", "acme", new string('r', 101)).IsValid,
        "oversized repository name rejected");

    var profileDirectory = Path.Combine(root, "trusted-gh-profile");
    Directory.CreateDirectory(profileDirectory);
    await File.WriteAllTextAsync(Path.Combine(profileDirectory, "hosts.yml"),
        "github.com:\r\n  user: trusted-account\r\n  git_protocol: https\r\n");
    var profileValidation = TrustedGhProfile.TryCreate("trusted-account", profileDirectory);
    Check(profileValidation.IsValid && await profileValidation.Value!.IsActiveAccountAsync(),
        "trusted profile requires the matching active github.com account");
    Check(!TrustedGhProfile.HasActiveGithubAccount("github.com:\n  user: another-account\n", "trusted-account"),
        "profile account mismatch is denied");
    Check(TrustedGhProfile.HasActiveGithubAccount(
        "github.com:\n    users:\n        trusted-account:\n    user: trusted-account\n", "trusted-account"),
        "GitHub CLI four-space profile accepts only the direct active account");
    Check(!TrustedGhProfile.HasActiveGithubAccount(
        "github.com:\n    users:\n        user: trusted-account\n    user: another-account\n", "trusted-account"),
        "nested user mapping cannot satisfy the active account pin");
    Check(!TrustedGhProfile.HasActiveGithubAccount("github.com:\n  user: trusted-account\n  user: another-account\n", "trusted-account"),
        "duplicate active account entries are denied");
    Check(!TrustedGhProfile.HasActiveGithubAccount("github.example:\n  user: trusted-account\n", "trusted-account"),
        "enterprise host profile cannot satisfy the github.com account pin");

    var trustedProfile = profileValidation.Value!;
    var startInfo = GhRepositoryMetadataBackend.CreateStartInfo(identity, repositoryResult.Value!, trustedProfile);
    Check(startInfo.ArgumentList.SequenceEqual(
            ["repo", "view", "github.com/acme/widgets", "--json", "name,description,url,visibility,isPrivate,defaultBranchRef"]),
        "metadata request pins the host and uses only the fixed gh argument vector");
    Check(startInfo.Environment["GH_HOST"] == "github.com" &&
          startInfo.Environment["GH_CONFIG_DIR"] == trustedProfile.ConfigDirectory &&
          startInfo.Environment.Keys.All(key => key is "GH_CONFIG_DIR" or "GH_HOST" or "GH_PROMPT_DISABLED" or
              "GH_NO_UPDATE_NOTIFIER" or "GIT_TERMINAL_PROMPT" or "SystemRoot"),
        "metadata process receives only the trusted profile and fixed non-secret environment");

    var inspectorDirectory = Path.Combine(Path.GetTempPath(), $"anythingbridge-inspector-startinfo-{Guid.NewGuid():N}");
    Directory.CreateDirectory(inspectorDirectory);
    var versionStartInfo = GhCommandInspector.CreateVersionStartInfo(identity, inspectorDirectory);
    var helpStartInfo = GhCommandInspector.CreateHelpStartInfo(identity, inspectorDirectory);
    Check(versionStartInfo.ArgumentList.SequenceEqual(["version"]) && helpStartInfo.ArgumentList.SequenceEqual(["help"]),
        "review-only inspection exposes only gh version and help operations");
    var inspectorEnvironment = versionStartInfo.Environment;
    Check(inspectorEnvironment["GH_CONFIG_DIR"] == Path.Combine(inspectorDirectory, "gh-config") &&
          inspectorEnvironment["HOME"] == inspectorDirectory &&
          inspectorEnvironment["XDG_CONFIG_HOME"] == Path.Combine(inspectorDirectory, "xdg-config") &&
          (!OperatingSystem.IsWindows() || inspectorEnvironment["USERPROFILE"] == inspectorDirectory) &&
          inspectorEnvironment.Keys.All(key => key is "GH_CONFIG_DIR" or "HOME" or "XDG_CONFIG_HOME" or "USERPROFILE" or "APPDATA" or "LOCALAPPDATA" or
              "GH_PROMPT_DISABLED" or "GH_NO_UPDATE_NOTIFIER" or "NO_COLOR" or "SystemRoot") &&
          versionStartInfo.WorkingDirectory == inspectorDirectory && helpStartInfo.WorkingDirectory == inspectorDirectory,
        "inspection pins gh config, home, XDG config and working paths to one synthetic isolated location");
    Directory.Delete(inspectorDirectory);
    var reviewFixture = GhCommandInspector.CreateReview(identity, "gh version fixture", "Usage: gh <command>");
    Check(reviewFixture.ReviewOnly && !reviewFixture.GrantsExecution &&
          reviewFixture.SchemaVersion == GhCommandInspector.CurrentSchemaVersion &&
          reviewFixture.Provenance?.ExecutableSha256 == identity.Sha256 &&
          reviewFixture.Diagnostics.Any(issue => issue.Code == "manual_review_required"),
        "typed help inspection includes executable provenance and remains review-only");

    var helpInventory = GhHelpInventory.Parse("repo view", """
        View a repository.

        USAGE
          gh repo view <owner> [<repository>] [flags]

        TARGETED COMMANDS
          inspect: Describe the repository

        ALIAS COMMANDS
          x: An alias that must be ignored

        FLAGS
          -b, --branch string   Select a branch
              --mystery widget  Unknown flag type
              --web             Open the browser
        """);
    Check(helpInventory.Arguments.Select(a => (a.Name, a.Required)).SequenceEqual([("owner", true), ("repository", false)]) &&
          helpInventory.Commands.Single().Name == "inspect" && helpInventory.Flags.Count == 3 &&
          helpInventory.Flags.Single(f => f.Name == "--branch").ValueType == "string" &&
          helpInventory.Flags.Single(f => f.Name == "--web").ValueType == "boolean" &&
          helpInventory.Flags.Single(f => f.Name == "--mystery").ValueType is null &&
          helpInventory.NeedsReview, "help inventory parses only explicit syntax and ignores aliases");
    Check(GhHelpInventory.Parse("repo", "UTILISATION\n  gh repo [OPTIONS]").NeedsReview &&
          GhHelpInventory.Parse("repo", "USAGE\n  gh repo (foo|bar)").NeedsReview,
        "unrecognized locale or ambiguous usage stays in review");
    Check(GhHelpInventory.Parse("repo view", "USAGE\n  gh repo view [flags]\n\nFLAGS\n  --jq expression  Filter results")
          .Flags.Single().ValueType == "expression",
        "known flag syntax is interpreted without enabling the operation");
    const string validMetadataJson = """{"name":"widgets","url":"https://github.com/acme/widgets","visibility":"PUBLIC","isPrivate":false,"description":null,"defaultBranchRef":{"name":"main"}}""";
    var parsedMetadata = GhRepositoryMetadataBackend.ParseMetadata(validMetadataJson, repositoryResult.Value!);
    Check(parsedMetadata is not null && parsedMetadata.Url == "https://github.com/acme/widgets",
        "response provenance accepts the requested repository on github.com");
    Check(GhRepositoryMetadataBackend.ParseMetadata(
            validMetadataJson.Replace("https://github.com/", "https://github.com.attacker.invalid/", StringComparison.Ordinal),
            repositoryResult.Value!) is null,
        "response provenance rejects a lookalike GitHub host");
    Check(GhRepositoryMetadataBackend.ParseMetadata(
            validMetadataJson.Replace("https://github.com/", "http://github.com/", StringComparison.Ordinal),
            repositoryResult.Value!) is null,
        "response provenance requires HTTPS");
    Check(GhRepositoryMetadataBackend.ParseMetadata(
            validMetadataJson.Replace("https://github.com/acme/widgets", "https://github.com/another/widgets", StringComparison.Ordinal),
            repositoryResult.Value!) is null,
        "response provenance rejects a repository outside the requested scope");

    var policy = new RepositoryMetadataPolicy();
    var backend = new RecordingMetadataBackend();
    var dispatcher = new RepositoryMetadataDispatcher(policy, identity, backend);
    var mismatchedProfile = TrustedGhProfile.TryCreate("another-account", profileDirectory).Value!;
    var profileDenyPolicy = new RepositoryMetadataPolicy();
    var profileDenyGrant = profileDenyPolicy.GrantRepositoryMetadata(
        clientResult.Value!, repositoryResult.Value!, identity);
    var profileDenyDispatcher = new RepositoryMetadataDispatcher(profileDenyPolicy, identity, mismatchedProfile);
    var profileDenied = await profileDenyDispatcher.DispatchAsync("desktop-client", "acme", "widgets");
    Check(profileDenied.Failure?.Code == RepositoryMetadataFailureCode.CredentialProfileMismatch &&
          profileDenied.Authorization.Allowed,
        "trusted account mismatch denies before the production backend can start gh");
    Check(profileDenyPolicy.Revoke(profileDenyGrant), "profile denial grant is revoked after the fixture operation");

    var invalidRequest = await dispatcher.DispatchAsync("desktop-client", "--repo", "widgets");
    Check(invalidRequest.Failure?.Code == RepositoryMetadataFailureCode.ValidationFailed &&
          invalidRequest.ValidationIssues.Any(issue => issue.Field == "owner") && backend.CallCount == 0,
        "dispatch returns structured validation errors before authorization");
    var deniedByDefault = await dispatcher.DispatchAsync("desktop-client", "acme", "widgets");
    Check(deniedByDefault.Failure?.Code == RepositoryMetadataFailureCode.Unauthorized && backend.CallCount == 0,
        "inventory and request do not authorize dispatch");

    var explicitGrant = policy.GrantRepositoryMetadata(clientResult.Value!, repositoryResult.Value!, identity);
    var wrongClient = await dispatcher.DispatchAsync("other-client", "acme", "widgets");
    Check(wrongClient.Authorization.Reason == RepositoryMetadataAuthorizationReason.NoMatchingGrant && backend.CallCount == 0,
        "grant is scoped to the client");
    var wrongOwner = await dispatcher.DispatchAsync("desktop-client", "another-owner", "widgets");
    Check(wrongOwner.Authorization.Reason == RepositoryMetadataAuthorizationReason.NoMatchingGrant && backend.CallCount == 0,
        "grant is scoped to the exact owner");
    var wrongRepository = await dispatcher.DispatchAsync("desktop-client", "acme", "another-repository");
    Check(wrongRepository.Authorization.Reason == RepositoryMetadataAuthorizationReason.NoMatchingGrant && backend.CallCount == 0,
        "grant is scoped to the exact repository");

    var changedExecutable = GhExecutableIdentity.TryCreate(new Integration("gh", executable, new string('0', 64))).Value!;
    var changedExecutableDispatcher = new RepositoryMetadataDispatcher(policy, changedExecutable, backend);
    var wrongExecutable = await changedExecutableDispatcher.DispatchAsync("desktop-client", "acme", "widgets");
    Check(wrongExecutable.Authorization.Reason == RepositoryMetadataAuthorizationReason.NoMatchingGrant && backend.CallCount == 0,
        "grant is scoped to the inventoried executable identity");

    var authorized = await dispatcher.DispatchAsync("desktop-client", "ACME", "WIDGETS");
    Check(authorized.Failure is null && authorized.Metadata?.Name == "widgets" && backend.CallCount == 1,
        "explicit grant dispatches the fixed metadata operation");
    Check(authorized.Authorization.Allowed && backend.LastRepository?.FullName == "acme/widgets",
        "dispatch uses the validated exact repository scope");

    Check(policy.Revoke(explicitGrant), "grant revocation succeeds");
    var revoked = await dispatcher.DispatchAsync("desktop-client", "acme", "widgets");
    Check(revoked.Authorization.Reason == RepositoryMetadataAuthorizationReason.GrantRevoked && backend.CallCount == 1,
        "revocation is rechecked at dispatch");
    Check(!policy.Revoke(explicitGrant), "revoked grant cannot be revoked twice");

    var queuedGrant = policy.GrantRepositoryMetadata(clientResult.Value!, repositoryResult.Value!, identity);
    backend.BeforeDispatch = () =>
    {
        policy.Revoke(queuedGrant);
        backend.BeforeDispatch = null;
    };
    var revokedBeforeProcessStart = await dispatcher.DispatchAsync("desktop-client", "acme", "widgets");
    Check(revokedBeforeProcessStart.Authorization.Reason == RepositoryMetadataAuthorizationReason.GrantRevoked &&
          revokedBeforeProcessStart.Failure?.Code == RepositoryMetadataFailureCode.Unauthorized && backend.CallCount == 1,
        "revocation between authorization and process start prevents dispatch");

    var replacementPolicy = new RepositoryMetadataPolicy();
    var replacementGrant = replacementPolicy.GrantRepositoryMetadata(clientResult.Value!, repositoryResult.Value!, identity);
    var replacementStarterCalls = 0;
    string? replacementStartedPath = null;
    string? replacementProfilePath = null;
    string[]? replacementArguments = null;
    var replacementBackend = new GhRepositoryMetadataBackend(trustedProfile, process =>
    {
        replacementStarterCalls++;
        replacementStartedPath = process.StartInfo.FileName;
        replacementProfilePath = process.StartInfo.Environment["GH_CONFIG_DIR"];
        replacementArguments = process.StartInfo.ArgumentList.ToArray();
        return false;
    });
    var replacementDispatcher = new RepositoryMetadataDispatcher(replacementPolicy, identity, replacementBackend);
    var originalIdentityControl = await replacementDispatcher.DispatchAsync("desktop-client", "acme", "widgets");
    Check(originalIdentityControl.Failure?.Code == RepositoryMetadataFailureCode.CommandFailed,
        "production backend reaches the inert no-start control");
    Check(originalIdentityControl.Authorization.Allowed &&
          originalIdentityControl.Authorization.Reason == RepositoryMetadataAuthorizationReason.Authorized &&
          originalIdentityControl.Authorization.Grant == replacementGrant,
        "no-start control retains the explicit grant");
    Check(replacementStarterCalls == 1, "no-start control invokes the starter exactly once");
    Check(replacementStartedPath == identity.ExecutablePath,
        "no-start control executes only the pinned physical executable path");
    Check(replacementProfilePath == trustedProfile.ConfigDirectory,
        "no-start control preserves the trusted profile");
    Check(replacementArguments?.SequenceEqual(
              ["repo", "view", "github.com/acme/widgets", "--json", "name,description,url,visibility,isPrivate,defaultBranchRef"]) == true,
        "no-start control passes only the fixed repository metadata arguments");

    // The fixture is deliberately read/execute-only during discovery. Replace it as a new file.
    File.Delete(executable);
    await File.WriteAllBytesAsync(executable, Encoding.UTF8.GetBytes("replacement binary contents"));
    if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    var replacedExecutable = await GhDiscovery.InspectAsync(executable);
    var replacedIdentity = GhExecutableIdentity.TryCreate(replacedExecutable);
    Check(replacedIdentity.IsValid && !identity.Matches(replacedIdentity.Value),
        "executable replacement changes the inventory fingerprint");
    var staleIdentityDispatch = await replacementDispatcher.DispatchAsync("desktop-client", "acme", "widgets");
    Check(staleIdentityDispatch.Failure?.Code == RepositoryMetadataFailureCode.ExecutableChanged &&
          staleIdentityDispatch.Authorization.Allowed &&
          staleIdentityDispatch.Authorization.Reason == RepositoryMetadataAuthorizationReason.Authorized &&
          staleIdentityDispatch.Authorization.Grant == replacementGrant && replacementStarterCalls == 1,
        "production backend rejects the replaced executable while the original grant remains valid and does not call the starter again");
    await AnythingBridge.Tests.PreStartDispatchAdversarialTests.RunAsync(Check, root);
    await AnythingBridge.Tests.RepositoryMetadataPreflightCancellationTests.RunAsync(Check, root);

    var output = new StringWriter();
    var error = new StringWriter();
    Check(await BridgeCommand.RunAsync(["serve"], output, error) == 2, "unsupported CLI command rejected");
    output.GetStringBuilder().Clear();
    error.GetStringBuilder().Clear();
    Check(await BridgeCommand.RunAsync(["repo-view", "bad-pin", "trusted-account", "acme", "widgets", "--confirm"], output, error) == 2,
        "local metadata action rejects an unpinned executable");
    Check(output.ToString().Contains("executable_pin_invalid", StringComparison.Ordinal) &&
          !output.ToString().Contains("bad-pin", StringComparison.Ordinal) && error.ToString().Length == 0,
        "pin denial is structured and does not echo caller input");
    output.GetStringBuilder().Clear();
    error.GetStringBuilder().Clear();
    Check(await BridgeCommand.RunAsync(["repo-view", new string('a', 64), "trusted-account", "acme", "widgets"], output, error) == 2 &&
          output.ToString().Length == 0 && error.ToString().Contains("--confirm", StringComparison.Ordinal),
        "metadata action requires a separate explicit opt-in flag");
    output.GetStringBuilder().Clear();
    error.GetStringBuilder().Clear();
    Check(await BridgeCommand.RunAsync(["inspect-gh", "bad-pin", "--confirm"], output, error) == 2,
        "review-only inspection requires a pinned executable");
    Check(output.ToString().Contains("reviewOnly", StringComparison.Ordinal) &&
          output.ToString().Contains("false", StringComparison.Ordinal) &&
          output.ToString().Contains("executable_pin_invalid", StringComparison.Ordinal) &&
          !output.ToString().Contains("bad-pin", StringComparison.Ordinal),
        "inspection denial is typed, review-only, and does not echo caller input");
    output.GetStringBuilder().Clear();
    error.GetStringBuilder().Clear();
    Check(await BridgeCommand.RunAsync(["inspect-gh-tree", "bad-pin", "repo", "--confirm"], output, error) == 2 &&
          output.ToString().Contains("selectedRoot", StringComparison.Ordinal) &&
          output.ToString().Contains("repo", StringComparison.Ordinal) &&
          output.ToString().Contains("selected-root-subtree", StringComparison.Ordinal) &&
          output.ToString().Contains("executable_pin_invalid", StringComparison.Ordinal),
        "selected-root CLI reports explicit scope and rejects an invalid pin before inspection");
    output.GetStringBuilder().Clear();
    Check(await BridgeCommand.RunAsync(["inspect-gh-tree", new string('a', 64), "repo/view", "--confirm"], output, error) == 2 &&
          output.ToString().Contains("root_invalid", StringComparison.Ordinal) &&
          !output.ToString().Contains("repo/view", StringComparison.Ordinal),
        "invalid root is rejected before registry inspection and not echoed");
    using var stdioDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var testAssembly = System.Reflection.Assembly.GetExecutingAssembly().Location;
    await using (var client = await McpClient.CreateAsync(new StdioClientTransport(new()
    {
        Command = Environment.ProcessPath ?? throw new InvalidOperationException("Test executable not found."),
        Arguments = Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? [testAssembly, "--stdio-fixture"] : ["--stdio-fixture"],
        InheritEnvironmentVariables = false,
        EnvironmentVariables = new Dictionary<string, string?>
        {
            // Reuse this test process's runtime even when it is not installed globally.
            ["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(
                System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."))
        }
    }), cancellationToken: stdioDeadline.Token))
    {
        var tools = await client.ListToolsAsync(cancellationToken: stdioDeadline.Token);
        Check(tools.Count == 1 && tools[0].Name == ScopedStdio.ToolName, "stdio lists only the fixed tool");
        var rejected = await client.CallToolAsync(ScopedStdio.ToolName,
            new Dictionary<string, object?> { ["repository"] = "other" },
            cancellationToken: stdioDeadline.Token);
        Check(rejected.IsError == true, "stdio disallows request-time scope changes");
        var accepted = await client.CallToolAsync(ScopedStdio.ToolName, cancellationToken: stdioDeadline.Token);
        Check(accepted.IsError != true && accepted.StructuredContent?.GetProperty("dispatchCount").GetInt32() == 1,
            "stdio calls fixed scope and denied request never dispatches");
        var unavailable = await client.CallToolAsync(ScopedStdio.ToolName, cancellationToken: stdioDeadline.Token);
        Check(unavailable.IsError == true && unavailable.StructuredContent is null,
            "stdio turns a denied backend response into a redacted tool error");
    }

    await AnythingBridge.Tests.InventoryHelpTests.RunAsync(Check);

    var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    listener.Start();
    var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    using var httpDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var httpCalls = 0;
    var server = ScopedHttp.RunAsync(port, ScopedHttp.TokenDigest(secret)!, async (writer, _) =>
    {
        Interlocked.Increment(ref httpCalls);
        await writer.WriteLineAsync("""{"repository":"fixture/approved"}""");
        return 0;
    }, httpDeadline.Token);
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
    var url = new Uri($"http://127.0.0.1:{port}/mcp");
    async Task<int> StatusAsync(string? auth, string? host = null, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        if (auth is not null)
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", auth);
        request.Headers.Host = host;
        if (origin is not null)
            request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, httpDeadline.Token);
        return (int)response.StatusCode;
    }
    try
    {
        Check(await StatusAsync(null) == 401, "loopback HTTP rejects missing tokens");
        Check(await StatusAsync(new string('0', 64)) == 401, "loopback HTTP rejects wrong tokens");
        Check(await StatusAsync(secret, $"localhost:{port}") == 403, "loopback HTTP requires the bound Host");
        Check(await StatusAsync(secret, origin: "http://example.invalid") == 403, "loopback HTTP rejects browser Origin");
        Check(httpCalls == 0, "HTTP denials do not dispatch the backend");
    }
    finally
    {
        await httpDeadline.CancelAsync();
        await server;
    }


    var grantsFile = Path.Combine(root, "http-clients.json");
    var first = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var second = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var expired = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var firstDigest = Convert.ToHexString(ScopedHttp.TokenDigest(first)!);
    var secondDigest = Convert.ToHexString(ScopedHttp.TokenDigest(second)!);
    var expiredDigest = Convert.ToHexString(ScopedHttp.TokenDigest(expired)!);
    var now = DateTimeOffset.UtcNow;
    string Entry(string id, string digest, DateTimeOffset end) =>
        System.Text.Json.JsonSerializer.Serialize(new { id, tokenDigest = digest, expiresUtc = end });
    async Task GrantsAsync(params string[] entries)
    {
        var temporary = grantsFile + ".tmp";
        await File.WriteAllTextAsync(temporary, $$"""{"version":1,"clients":[{{string.Join(",", entries)}}]}""");
        File.Move(temporary, grantsFile, true);
    }
    var validator = new HttpClientGrants(grantsFile, TimeProvider.System);
    Check(!await validator.AllowsAsync(ScopedHttp.TokenDigest(first)!, default), "missing HTTP grants deny by default");
    var a = Entry("client-a", firstDigest, now.AddMinutes(5));
    var b = Entry("client-b", secondDigest, now.AddMinutes(5));
    var e = Entry("expired", expiredDigest, now.AddMinutes(-1));
    await GrantsAsync(a, b, e);

    using var grantedDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var grantedCalls = 0;
    var grantServer = ScopedHttp.RunAsync(port, validator.AllowsAsync, async (writer, _) =>
    {
        Interlocked.Increment(ref grantedCalls);
        await writer.WriteLineAsync("""{"repository":"fixture/approved"}""");
        return 0;
    }, grantedDeadline.Token);
    async Task<(int Status, string Body)> CallHttpAsync(string bearer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
        request.Content = new StringContent("""
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"github_repository_metadata","arguments":{}}}
            """, Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, grantedDeadline.Token);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(grantedDeadline.Token));
    }
    try
    {
        var allowedA = await CallHttpAsync(first);
        var allowedB = await CallHttpAsync(second);
        Check(allowedA.Status == 200 && allowedB.Status == 200 && grantedCalls == 2 &&
            allowedA.Body.Contains("fixture/approved") && allowedB.Body.Contains("fixture/approved"),
            "two distinct credentials independently reach the pinned HTTP tool");
        Check((await CallHttpAsync(expired)).Status == 401 && grantedCalls == 2,
            "expired client cannot dispatch");
        await GrantsAsync(b);
        Check((await CallHttpAsync(first)).Status == 401 && grantedCalls == 2,
            "revoked client is rejected on the running server");
        Check((await CallHttpAsync(second)).Status == 200 && grantedCalls == 3,
            "revoking one client does not revoke another");
        await GrantsAsync(b, b);
        Check((await CallHttpAsync(second)).Status == 401 && grantedCalls == 3,
            "duplicate grants fail closed");
        await File.WriteAllTextAsync(grantsFile, "bad JSON");
        Check((await CallHttpAsync(second)).Status == 401 && grantedCalls == 3,
            "malformed grants fail closed");
    }
    finally
    {
        await grantedDeadline.CancelAsync();
        await grantServer;
    }

    GhHelpInventorySyntaxTests.Run(Check);
    await AnythingBridge.Tests.GhCommandInspectorIntegrationTests.RunAsync(Check, root);
    await HttpClientGrantsTests.RunAsync(root, Check);
    await HttpClientGrantManagerTests.RunAsync(root, Check);

    await ScopedHttpAdmissionTests.RunAsync();
    Check(true, "bounded authenticated HTTP admission and recovery");
    await ScopedHttpAdmissionTests.VerifyInFlightCancellationAsync();
    Check(true, "in-flight HTTP backend cancellation and client isolation");
    await AnythingBridge.Tests.ProcessTreeCancellationTests.RunAsync(Check);
    await AnythingBridge.Tests.ProcessWaitBoundedTests.RunAsync(Check);
    await AnythingBridge.Tests.ExecutionReceiptJournalTests.RunAsync(Check, root);
    await AnythingBridge.Tests.HttpReceiptRecoveryTests.RunAsync(Check, root);
    await AnythingBridge.Tests.HttpReceiptCapacityInspectionTests.RunAsync(Check, root);
    await AnythingBridge.Tests.HttpReceiptRecoveryTests.VerifyGrantRotationAsync(Check, root);
    await AnythingBridge.Tests.GhHttpBackendTests.RunAsync(Check, root);
    await AnythingBridge.Tests.HttpReceiptGrantRevocationTests.RunAsync(Check, root);
    await AnythingBridge.Tests.StreamableHttpSdkIntegrationTests.RunAsync(Check, root);
    await AnythingBridge.Tests.ScopedIntegrationCatalogTests.RunAsync(Check, root);
    await AnythingBridge.Tests.ScopedReadRegularFileTests.RunAsync(Check, root);
    await AnythingBridge.Tests.CapabilityPlannerTests.RunAsync(Check, root);
    await AnythingBridge.Tests.ScopedIntegrationCatalogCommandTests.RunAsync(Check, root);
    await AnythingBridge.Tests.ScopedIntegrationHttpTests.RunAsync(Check, root);
    await AnythingBridge.Tests.GeneratedMcpContractTests.RunAsync(Check);
    await AnythingBridge.Tests.GeneratedMcpStdioTests.RunAsync(Check, root);
    await AnythingBridge.Tests.LegacyMcpStdioFrameTests.RunAsync(Check, root);
    await AnythingBridge.Tests.ReviewedMcpConversionTests.RunAsync(Check, root);
    await AnythingBridge.Tests.GhHttpDeadlineTests.RunAsync(Check, root);
    await AnythingBridge.Tests.GhHttpOutputLimitTests.RunAsync(Check, root);

    AnythingBridge.Tests.DotnetSdkInventoryTests.Run(Check);
    await AnythingBridge.Tests.DotnetRuntimeInventoryTests.RunAsync(Check);
    await AnythingBridge.Tests.DotnetPackagesInventoryTests.RunAsync(Check);
    await AnythingBridge.Tests.DotnetTrxInventoryTests.RunAsync(Check);
    await AnythingBridge.Tests.DotnetSdkHostProbeTests.RunAsync(Check);
    await AnythingBridge.Tests.GitHeadProbeTests.RunAsync(Check);
    await AnythingBridge.Tests.GitStatusInventoryTests.RunAsync(Check);
    await AnythingBridge.Tests.GitLogInventoryTests.RunAsync(Check);
    await AnythingBridge.Tests.GitNumstatInventoryTests.RunAsync(Check);
    await AnythingBridge.Tests.NotificationAdapterTests.RunAsync(Check, root);
    await AnythingBridge.Tests.ReviewedOpenApiTests.RunAsync(Check, root);
    await AnythingBridge.Tests.McpReferenceImportTests.RunAsync(Check, root);
    await AnythingBridge.Tests.ReviewedSkillGeneratorTests.RunAsync(Check, Path.Combine(root, "reviewed-skill-generator"), runIntegration: false);
    checks += AnythingBridge.Tests.OpenApiReadOnlyCatalogTests.Run();
    using (var inventoryOutput = new StringWriter())
    {
        Check(await BridgeCommand.RunOfflineInventoryAsync("dotnet-sdks", new StringReader("10.0.100 [/sdk]"), inventoryOutput, TextWriter.Null) == 0 &&
              inventoryOutput.ToString().Contains("dotnet --list-sdks", StringComparison.Ordinal), "offline SDK inventory produces a manifest");
        Check(await BridgeCommand.RunOfflineInventoryAsync("dotnet-sdks",
                  new StringReader(new string('x', DotnetSdkInventory.MaximumOutputLength + 1)), TextWriter.Null, TextWriter.Null) == 2,
            "offline inventory reads a bounded input");
        Check(await BridgeCommand.RunOfflineInventoryAsync("openapi", new StringReader("""{"openapi":"3.1.0","paths":{"/item":{"servers":[],"get":{"operationId":"read","summary":"Read"}}}}"""),
                  TextWriter.Null, TextWriter.Null) == 2, "offline inventory rejects path-level server declarations");
    }

    await RegistryRecoveryTests.RunAsync(Check, root);
    await AnythingBridge.Tests.RegistryManifestStrictTests.RunAsync(Check, root);
    await AnythingBridge.Tests.PortableInventoryManifestTests.RunAsync(Check, root);

    ToolDescriptorInventoryTests.Run(Check);
    SyntheticCliExampleInventoryTests.Run(Check);
    DotnetSlnHelpInventoryTests.Run(Check);
    await AnythingBridge.Tests.CommandSchemaInventoryTests.RunAsync(Check, root);
    await AnythingBridge.Tests.DockerAzureCommandClassifierTests.RunAsync(Check);
    using (var descriptorOutput = new StringWriter())
    {
        Check(await BridgeCommand.RunAsync(["inventory", "github-metadata-descriptor"], descriptorOutput, TextWriter.Null) == 0 &&
              ToolDescriptorInventory.TryParse(descriptorOutput.ToString(), out var exportedDescriptor) &&
              exportedDescriptor?.Authority == ToolDescriptorInventory.InventoryOnlyAuthority,
            "CLI exports the fixed passive descriptor without executing it");
    }

    Console.WriteLine($"All {checks} checks passed.");
    return 0;
}
finally
{
    Directory.Delete(root, true);
}

void Check(bool condition, string description)
{
    checks++;
    if (!condition)
        throw new Exception("Failed: " + description);
}

sealed class RecordingMetadataBackend : IGitHubRepositoryMetadataBackend
{
    public int CallCount { get; private set; }
    public GitHubRepositoryScope? LastRepository { get; private set; }
    public Action? BeforeDispatch { get; set; }

    public Task<RepositoryMetadataBackendResult> FetchAsync(
        RepositoryMetadataRequest request,
        GhExecutableIdentity executable,
        RepositoryMetadataPolicy policy,
        CancellationToken cancellationToken)
    {
        BeforeDispatch?.Invoke();
        var authorization = policy.AuthorizeAtDispatch(request, executable, () => CallCount++);
        if (!authorization.Allowed)
        {
            return Task.FromResult(RepositoryMetadataBackendResult.Failed(
                RepositoryMetadataFailureCode.Unauthorized,
                authorization));
        }

        LastRepository = request.Repository;
        return Task.FromResult(RepositoryMetadataBackendResult.Success(
            new GitHubRepositoryMetadata(request.Repository.Repository, $"https://github.com/{request.Repository.FullName}", "PUBLIC", false, null, "main"),
            authorization));
    }
}
