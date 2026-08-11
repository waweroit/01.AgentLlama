using System.Text.Json;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Application.Tools;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class ApiGroundingHardeningTests
{
    [Fact]
    public void ConcreteApiEvidence_RejectsDiscoveryOnlyNuGetMetadata()
    {
        var result = """
            {
              "packageId": "Contoso.SensorSdk",
              "version": "1.2.3",
              "note": "Best-effort metadata only. For exact API, create temp project, add package, restore/build, then inspect assemblies.",
              "versions": ["1.2.3"]
            }
            """;

        Assert.False(ConcreteApiEvidencePolicy.IsConcreteApiEvidence(
            "local__inspect_nu_get_package_api",
            """{"packageId":"Contoso.SensorSdk","version":"1.2.3"}""",
            result));
        Assert.True(ConcreteApiEvidencePolicy.IsDiscoveryOnlyPackageMetadata(result));
    }

    [Fact]
    public void ConcreteApiEvidence_AcceptsSuccessfulExactAssemblyInspection()
    {
        var result = """
            {
              "isManaged": true,
              "assembly": { "name": "Contoso.SensorSdk", "version": "1.2.3.0" },
              "inspection": { "totalMatchingTypes": 1 },
              "types": [
                {
                  "fullName": "Contoso.SensorReader",
                  "kind": "Class",
                  "members": [
                    { "memberKind": "Method", "name": "Read", "signature": "float Read()" }
                  ]
                }
              ]
            }
            """;

        Assert.True(ConcreteApiEvidencePolicy.IsConcreteApiEvidence(
            "local__inspect_dot_net_assembly_public_api",
            """{"assemblyPath":"C:\\Users\\tester\\.nuget\\packages\\contoso.sensorsdk\\1.2.3\\ref\\net10.0\\Contoso.SensorSdk.dll"}""",
            result));
    }

    [Fact]
    public void RecoveryApiGrounding_RejectsWebPlusBestEffortPackageMetadata()
    {
        var policy = new DependencyResearchPolicy();
        var state = NewState();
        var step = NewStep(PlanStepKind.ApiGrounding) with
        {
            Objective = RecoverySegmentPolicy.RequiredWebGroundingMarker
                        + ". Verify the real installed assembly API before implementation.",
            SuccessCriteriaJson = "[\"Official source opened\",\"Exact assembly API inspected\"]"
        };
        var web = new RollingToolOutcome(
            "tool-web",
            step.Id,
            "local__web_open_url",
            "Completed",
            true,
            true,
            "Official example: using Contoso.SensorSdk; var reader = new SensorReader();",
            null,
            EvidenceTrustLevel.Observed);
        var metadata = new RollingToolOutcome(
            "tool-metadata",
            step.Id,
            "local__inspect_nu_get_package_api",
            "Completed",
            true,
            true,
            "Best-effort metadata only. For exact API, create temp project, add package, restore/build, then inspect assemblies. versions: 1.2.3",
            null,
            EvidenceTrustLevel.Verified);

        var error = policy.GetCompletionValidationError(state, step, [web, metadata]);

        Assert.NotNull(error);
        Assert.Contains("exact inspection", error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("error CS0246: The type or namespace name 'UpdateVisitor' could not be found", "UpdateVisitor", null)]
    [InlineData("error CS1061: 'Computer' does not contain a definition for 'Initialize'", "Initialize", "Computer")]
    [InlineData("error CS0117: 'HardwareType' does not contain a definition for 'CPU'", "CPU", "HardwareType")]
    public void ApiFailureFactExtractor_ExtractsCompilerRejectedSymbols(
        string compilerOutput,
        string expectedSymbol,
        string? expectedDeclaringType)
    {
        var fact = Assert.Single(ApiFailureFactExtractor.Extract(compilerOutput));

        Assert.Equal(expectedSymbol, fact.Symbol);
        Assert.Equal(expectedDeclaringType, fact.DeclaringType);
    }

    [Fact]
    public void ApiFailureFactExtractor_RejectsPositiveClaimWithoutExactRestoringEvidence()
    {
        var failed = new RollingToolOutcome(
            "tool-build",
            "step-build",
            "local__dotnet_build",
            "Failed",
            false,
            false,
            null,
            "error CS0246: The type or namespace name 'UpdateVisitor' could not be found",
            EvidenceTrustLevel.Verified);
        var web = new RollingToolOutcome(
            "tool-web",
            "step-api",
            "local__web_open_url",
            "Completed",
            true,
            true,
            "Example application source contains a local UpdateVisitor helper.",
            null,
            EvidenceTrustLevel.Observed);

        var error = ApiFailureFactExtractor.FindUnsupportedPositiveClaim(
            "Confirmed API usage requires UpdateVisitor and the implementation will use it.",
            [failed, web],
            [web]);

        Assert.NotNull(error);
        Assert.Contains("UpdateVisitor", error);
        Assert.Contains("exact assembly inspection", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NuGetAssemblyResolver_ResolvesCompileAndRuntimeAssembliesFromProjectAssets()
    {
        var json = """
            {
              "targets": {
                "net10.0/win-x64": {
                  "Contoso.SensorSdk/1.2.3": {
                    "type": "package",
                    "compile": {
                      "ref/net10.0/Contoso.SensorSdk.dll": {}
                    },
                    "runtimeTargets": {
                      "runtimes/win-x64/lib/net10.0/Contoso.SensorSdk.dll": {
                        "rid": "win-x64",
                        "assetType": "runtime"
                      }
                    }
                  }
                }
              },
              "packageFolders": {
                "C:\\Users\\tester\\.nuget\\packages\\": {}
              }
            }
            """;

        var resolved = NuGetAssemblyResolver.Resolve(json);

        Assert.Equal(2, resolved.Count);
        Assert.Contains(resolved, item => item.FullPath.EndsWith(
            @"contoso.sensorsdk\1.2.3\ref\net10.0\Contoso.SensorSdk.dll",
            StringComparison.OrdinalIgnoreCase));
        Assert.Contains(resolved, item => item.FullPath.EndsWith(
            @"contoso.sensorsdk\1.2.3\runtimes\win-x64\lib\net10.0\Contoso.SensorSdk.dll",
            StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NuGetAssemblyResolver_PrioritizesDirectPackageBeforeTransitiveRuntimeAssets()
    {
        var json = """
            {
              "targets": {
                "net10.0": {
                  "OpenHardwareMonitorLib/1.0.9513": {
                    "type": "package",
                    "compile": {
                      "lib/netstandard2.0/OpenHardwareMonitorLib.dll": {}
                    }
                  },
                  "Mono.Posix.NETStandard/1.0.0": {
                    "type": "package",
                    "runtimeTargets": {
                      "runtimes/win-x64/lib/netstandard2.0/Mono.Posix.NETStandard.dll": {
                        "rid": "win-x64",
                        "assetType": "runtime"
                      }
                    }
                  }
                }
              },
              "project": {
                "frameworks": {
                  "net10.0": {
                    "dependencies": {
                      "OpenHardwareMonitorLib": {
                        "target": "Package",
                        "version": "[1.0.9513, )"
                      }
                    }
                  }
                }
              },
              "packageFolders": {
                "C:\\Users\\tester\\.nuget\\packages\\": {}
              }
            }
            """;

        var resolved = NuGetAssemblyResolver.Resolve(json);

        Assert.Equal("OpenHardwareMonitorLib", resolved[0].PackageId);
        Assert.EndsWith("OpenHardwareMonitorLib.dll", resolved[0].FullPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ArtifactDetector_RecordsApiProbeWithoutReplacingCanonicalProjectType()
    {
        var descriptor = NewTool("local__create_dot_net_project", false);
        var result = new McpToolResult(
            descriptor.StableName,
            @"Created C:\Temp\ApiProbe\ApiProbe.csproj targeting net10.0",
            @"Created C:\Temp\ApiProbe\ApiProbe.csproj targeting net10.0",
            false,
            10);

        var artifacts = DotNetProjectArtifactDetector.Detect(
            "task-1",
            descriptor,
            """{"directory":"C:\\Temp\\ApiProbe","name":"ApiProbe"}""",
            result,
            "tool-1",
            PlanStepKind.ApiGrounding,
            @"C:\Work");

        Assert.Contains(artifacts, artifact => artifact.ArtifactType == "ApiProbeProject");
        Assert.DoesNotContain(artifacts, artifact => artifact.ArtifactType == "DotNetProject");
    }

    [Fact]
    public void ArtifactDetector_StoresResolvedAssemblyCandidatesFromProjectAssetsRead()
    {
        var descriptor = NewTool("local__read_text_file", true);
        var assets = """
            {
              "targets": {
                "net10.0": {
                  "Contoso.SensorSdk/1.2.3": {
                    "type": "package",
                    "compile": { "ref/net10.0/Contoso.SensorSdk.dll": {} }
                  }
                }
              },
              "packageFolders": { "C:\\Users\\tester\\.nuget\\packages\\": {} }
            }
            """;
        var result = new McpToolResult(descriptor.StableName, assets, assets, false, 1);

        var artifact = Assert.Single(DotNetProjectArtifactDetector.Detect(
            "task-1",
            descriptor,
            """{"path":"C:\\Work\\App\\obj\\project.assets.json"}""",
            result,
            "tool-assets",
            PlanStepKind.ApiGrounding,
            @"C:\Work"),
            item => item.ArtifactType == "AssemblyResolution");
        using var metadata = JsonDocument.Parse(artifact.MetadataJson);
        var paths = metadata.RootElement.GetProperty("assemblyPaths").EnumerateArray()
            .Select(item => item.GetString())
            .ToArray();

        Assert.Contains(paths, path => path!.EndsWith(
            @"contoso.sensorsdk\1.2.3\ref\net10.0\Contoso.SensorSdk.dll",
            StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PlanningService_RejectsImplementationImmediatelyAfterAddingExternalDependency()
    {
        var service = new PlanningService();
        var draft = new PlanDraft(
            "Create application",
            [
                new PlanStepDraft("Add package", "Add and restore the package", ["Package restored"], PlanStepKind.AddDependency),
                new PlanStepDraft("Implement", "Use the package API", ["Source created"], PlanStepKind.Implement)
            ]);

        var error = Assert.Throws<InvalidDataException>(() => service.PreparePlanDraft(
            draft,
            1,
            null,
            PlanningMode.FullPlan,
            10));

        Assert.Contains("ApiGrounding", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("before Implement", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PlanningService_AllowsImplementationAfterInstalledApiGrounding()
    {
        var service = new PlanningService();
        var draft = new PlanDraft(
            "Create application",
            [
                new PlanStepDraft("Add package", "Add and restore the package", ["Package restored"], PlanStepKind.AddDependency),
                new PlanStepDraft("Inspect API", "Inspect the installed assembly public API", ["Public members verified"], PlanStepKind.ApiGrounding),
                new PlanStepDraft("Implement", "Use the verified package API", ["Source created"], PlanStepKind.Implement)
            ]);

        var prepared = service.PreparePlanDraft(
            draft,
            1,
            null,
            PlanningMode.FullPlan,
            10);

        Assert.Equal(3, prepared.Steps.Count);
        Assert.Equal(PlanStepKind.ApiGrounding, prepared.Steps[1].Kind);
    }

    [Fact]
    public void StepScope_RejectsRepeatedPackageMetadataPersistedAcrossRecoverySteps()
    {
        var step = NewStep(PlanStepKind.ApiGrounding);
        var projectState = NewProjectState() with
        {
            PackageApiMetadata =
            [
                new PackageApiMetadataArtifactState(
                    "Contoso.SensorSdk",
                    "1.2.3",
                    true,
                    ["tool-old"])
            ]
        };

        var violation = StepScopePolicy.GetViolation(
            NewState(),
            step,
            NewTool("local__inspect_nu_get_package_api", true),
            """{"packageId":"Contoso.SensorSdk","version":"1.2.3"}""",
            [],
            null,
            projectState);

        Assert.NotNull(violation);
        Assert.Contains("already been persisted", violation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("discovery-only", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StepScope_StopsGuessingAssemblyPathsAfterRepeatedFailures()
    {
        var projectState = NewProjectState() with
        {
            ResolvedAssemblyPaths =
            [
                @"C:\Users\tester\.nuget\packages\contoso.sensorsdk\1.2.3\ref\net10.0\Contoso.SensorSdk.dll"
            ]
        };
        var failedAttempts = new[]
        {
            new ToolAttemptSummary(
                "tool-failed-1",
                "step-1",
                "local__inspect_dot_net_assembly_public_api",
                """{"assemblyPath":"C:\\Wrong\\One.dll"}""",
                "Failed",
                "Path not found: C:\\Wrong\\One.dll"),
            new ToolAttemptSummary(
                "tool-failed-2",
                "step-1",
                "local__inspect_dot_net_assembly_public_api",
                """{"assemblyPath":"C:\\Wrong\\Two.dll"}""",
                "Failed",
                "An error occurred invoking inspect_dot_net_assembly_public_api; file does not exist")
        };

        var violation = StepScopePolicy.GetViolation(
            NewState(),
            NewStep(PlanStepKind.ApiGrounding),
            NewTool("local__inspect_dot_net_assembly_public_api", true),
            """{"assemblyPath":"C:\\Wrong\\Three.dll"}""",
            failedAttempts,
            null,
            projectState);

        Assert.NotNull(violation);
        Assert.Contains("Stop guessing", violation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Contoso.SensorSdk.dll", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StepScope_AllowsDeterministicallyResolvedAssemblyAfterFailedGuesses()
    {
        const string resolvedPath = @"C:\Users\tester\.nuget\packages\contoso.sensorsdk\1.2.3\ref\net10.0\Contoso.SensorSdk.dll";
        var projectState = NewProjectState() with { ResolvedAssemblyPaths = [resolvedPath] };
        var failedAttempts = new[]
        {
            new ToolAttemptSummary("tool-failed-1", "step-1", "local__inspect_dot_net_assembly_public_api", "{}", "Failed", "Path not found"),
            new ToolAttemptSummary("tool-failed-2", "step-1", "local__inspect_dot_net_assembly_metadata", "{}", "Failed", "File does not exist")
        };

        var violation = StepScopePolicy.GetViolation(
            NewState(),
            NewStep(PlanStepKind.ApiGrounding),
            NewTool("local__inspect_dot_net_assembly_public_api", true),
            JsonSerializer.Serialize(new { assemblyPath = resolvedPath }),
            failedAttempts,
            null,
            projectState);

        Assert.Null(violation);
    }

    [Fact]
    public void StepScope_RejectsAlternateProductionProjectAfterCanonicalProjectExists()
    {
        var projectState = NewProjectState();
        var violation = StepScopePolicy.GetViolation(
            NewState(),
            NewStep(PlanStepKind.Build),
            NewTool("local__dotnet_build", false),
            """{"targetPath":"C:\\Other\\App\\App.csproj"}""",
            [],
            null,
            projectState);

        Assert.NotNull(violation);
        Assert.Contains(@"C:\Work\App", violation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("alternate production project", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToolSelector_DoesNotExposeProjectReferenceSearchAsAssemblyResolver()
    {
        var selector = new ToolSelector();
        var tools = new[]
        {
            NewTool("local__inspect_dot_net_assembly_public_api", true),
            NewTool("local__inspect_nu_get_package_api", true),
            NewTool("local__read_text_file", true),
            NewTool("local__find_project_references", true),
            NewTool("local__web_open_url", true)
        };

        var selected = selector.SelectRelevantTools(
            NewState(),
            NewStep(PlanStepKind.ApiGrounding),
            tools);

        Assert.Contains(selected, tool => tool.StableName == "local__inspect_dot_net_assembly_public_api");
        Assert.Contains(selected, tool => tool.StableName == "local__read_text_file");
        Assert.DoesNotContain(selected, tool => tool.StableName == "local__find_project_references");
        Assert.Equal(9, selector.DetermineToolSchemaBudget(NewState(), NewStep(PlanStepKind.ApiGrounding)));
    }

    private static DotNetProjectArtifactState NewProjectState()
        => new(
            @"C:\Work\App",
            @"C:\Work\App\App.csproj",
            "App",
            "net10.0",
            @"C:\Work\App\Program.cs",
            [],
            [],
            [],
            [],
            new NestedProjectArtifactState(false, [], null),
            null,
            []);

    private static ActiveTaskState NewState()
    {
        var task = new TaskRun(
            "task-1",
            "test",
            "Create a .NET application using a real external sensor API.",
            "Create a .NET application using a real external sensor API.",
            @"C:\Work",
            TaskRunStatus.Running,
            DateTimeOffset.UtcNow);
        var plan = new Plan("plan-1", task.Id, 1, "goal", "Active", DateTimeOffset.UtcNow);
        return new ActiveTaskState(task, plan, [], "session-1", 1, []);
    }

    private static PlanStep NewStep(PlanStepKind kind)
        => new(
            "step-1",
            "plan-1",
            1,
            kind.ToString(),
            "Perform the required operation.",
            "[\"Operation succeeds\"]",
            PlanStepStatus.Running,
            StepKind: kind);

    private static McpToolDescriptor NewTool(string stableName, bool isReadOnly)
        => new("local", stableName, stableName, stableName, "{}", isReadOnly, isReadOnly);
}
